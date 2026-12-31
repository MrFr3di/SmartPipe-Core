using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using SmartPipe.Core;
using SmartPipe.Shared;
using SmartPipe.Shared.JsonFraming;

namespace SmartPipe.Extensions;

internal sealed class DeadLetterRecordReader<T>(JsonTypeInfo<DeadLetterEnvelope<T>>? metadata = null)
{
    public async IAsyncEnumerable<DeadLetterEnvelope<T>> ReadFramedAsync(
        Stream stream,
        IDeadLetterSerializer<T> serializer,
        DeadLetterSourceOptions options,
        ILogger? logger,
        string path,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var recovery = options.InvalidRecordBehavior == InvalidJsonRecordBehavior.SkipAndLog
            ? new InvalidRecordTracker(options.MaxInvalidRecords, options.MaxInvalidRatio, options.OnInvalidRecord)
            : null;
        var recordIndex = 0L;
        await foreach (var record in Utf8LineRecordReader.ReadAsync(stream, options.MaxRecordSizeBytes, ct).ConfigureAwait(false))
        {
            recordIndex++;
            JsonException? invalid = null;
            DeadLetterEnvelope<T>? envelope = null;

            if (record.TooLarge)
            {
                invalid = new JsonException($"JSON record {recordIndex} in '{path}' exceeds the {options.MaxRecordSizeBytes}-byte limit.");
            }
            else
            {
                using var recordStream = metadata is null ? new MemoryStream(record.Bytes, writable: false) : null;
                IAsyncEnumerator<DeadLetterEnvelope<T>>? enumerator = null;
                Exception? primaryFailure = null;
                try
                {
                    JsonRecordValidator.ValidateObject(record.Bytes, options.MaxDepth, path, recordIndex);
                    if (metadata is not null)
                    {
                        // This is already a single, fully framed JSON object. No stream probe
                        // or async sequence is needed to deserialize generated metadata.
                        envelope = JsonSerializer.Deserialize(record.Bytes, metadata);
                    }
                    else
                    {
                        enumerator = serializer.ReadAsync(recordStream!, ct).GetAsyncEnumerator(ct);
                        envelope = await EnsureSingleEnvelopeAsync(enumerator, recordIndex, path, ct).ConfigureAwait(false);
                    }

                    if (envelope is null)
                        throw new JsonException($"Dead-letter record {recordIndex} in '{path}' produced a null envelope.");
                    if (envelope.OriginalPayload is null)
                        throw new JsonException($"Dead-letter record {recordIndex} in '{path}' has a null OriginalPayload.");
                }
                catch (Exception exception)
                {
                    primaryFailure = exception;
                    if (exception is not JsonException json)
                        throw;
                    invalid = json;
                }
                finally
                {
                    // A serializer may itself throw JsonException on disposal. A failed
                    // cleanup is not recoverable by skipping a malformed input record.
                    if (enumerator is not null)
                        await SharedAsyncDisposeState.DisposeAfterReadAsync(enumerator, primaryFailure).ConfigureAwait(false);
                }
            }

            ct.ThrowIfCancellationRequested();
            if (invalid is not null)
            {
                if (options.InvalidRecordBehavior == InvalidJsonRecordBehavior.Throw)
                    throw invalid;
                recovery!.Reject(recordIndex, record.TooLarge ? InvalidRecordReason.Limit : InvalidRecordReason.InvalidFormat);
                logger!.LogWarning("Skipping invalid dead-letter record {RecordIndex}.", recordIndex);
                continue;
            }

            yield return envelope!;
        }
    }

    private static async ValueTask<DeadLetterEnvelope<T>> EnsureSingleEnvelopeAsync(
        IAsyncEnumerator<DeadLetterEnvelope<T>> enumerator,
        long recordIndex,
        string path,
        CancellationToken ct)
    {
        if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
            throw new JsonException($"Dead-letter record {recordIndex} in '{path}' produced no envelopes.");
        ct.ThrowIfCancellationRequested();
        var envelope = enumerator.Current;
        if (await enumerator.MoveNextAsync().ConfigureAwait(false))
            throw new JsonException($"Dead-letter record {recordIndex} in '{path}' produced more than one envelope.");
        return envelope;
    }
}
