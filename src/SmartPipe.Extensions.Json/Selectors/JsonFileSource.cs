using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using SmartPipe.Core;
using SmartPipe.Extensions.Json;
using SmartPipe.Shared;
using SmartPipe.Shared.JsonFraming;

namespace SmartPipe.Extensions.Selectors;

/// <summary>Streams JSON arrays, NDJSON, or batch JSON Lines from a file.</summary>
/// <typeparam name="T">Item type to deserialize.</typeparam>
public class JsonFileSource<T> : IPipelineSource<T>
{
    private readonly string _path;
    private readonly JsonFileSourceOptions _options;
    private readonly ILogger<JsonFileSource<T>>? _logger;
    private readonly Func<CancellationToken, ValueTask<Stream>> _openStream;
    private readonly Func<Stream, bool, CancellationToken, IAsyncEnumerable<T?>>? _deserializeItems;
    private readonly Func<Stream, CancellationToken, IAsyncEnumerable<List<T>?>>? _deserializeBatches;
    private readonly Func<byte[], T?> _deserializeItemRecord;
    private readonly Func<byte[], List<T>?>? _deserializeBatchRecord;

    /// <summary>Create an auto-detecting source.</summary>
    [RequiresUnreferencedCode("Reflection-based JSON file reading is not trimming-safe. Use a JsonTypeInfo constructor.")]
    [RequiresDynamicCode("Reflection-based JSON file reading may require runtime code generation. Use a JsonTypeInfo constructor for NativeAOT.")]
    public JsonFileSource(string path)
        : this(path, new JsonFileSourceOptions())
    {
    }

    /// <summary>Create a source with explicit framing options.</summary>
    [RequiresUnreferencedCode("Reflection-based JSON file reading is not trimming-safe. Use a JsonTypeInfo constructor.")]
    [RequiresDynamicCode("Reflection-based JSON file reading may require runtime code generation. Use a JsonTypeInfo constructor for NativeAOT.")]
    public JsonFileSource(
        string path,
        JsonFileSourceOptions options)
        : this(path, options, serializerOptions: null, logger: null)
    {
    }

    /// <summary>Create a source with explicit framing options and logging.</summary>
    [RequiresUnreferencedCode("Reflection-based JSON file reading is not trimming-safe. Use a JsonTypeInfo constructor.")]
    [RequiresDynamicCode("Reflection-based JSON file reading may require runtime code generation. Use a JsonTypeInfo constructor for NativeAOT.")]
    public JsonFileSource(
        string path,
        JsonFileSourceOptions options,
        ILogger<JsonFileSource<T>> logger)
        : this(path, options, serializerOptions: null, logger)
    {
    }

    /// <summary>Create a source with explicit framing and serializer options.</summary>
    [RequiresUnreferencedCode("JsonSerializerOptions-based JSON reading may require reflection metadata.")]
    [RequiresDynamicCode("JsonSerializerOptions-based JSON reading may require runtime code generation.")]
    public JsonFileSource(
        string path,
        JsonFileSourceOptions options,
        JsonSerializerOptions? serializerOptions,
        ILogger<JsonFileSource<T>>? logger)
    {
        _path = ValidatePath(path);
        _openStream = _ => ValueTask.FromResult<Stream>(OpenFile(_path));
        _options = JsonInputOptionsValidator.Validate(options, logger);
        _logger = logger;
        var frozenOptions = FreezeOptions(serializerOptions, _options.MaxDepth);
        _deserializeItems = (stream, topLevelValues, token) =>
            WrapJsonErrors(
                JsonSerializer.DeserializeAsyncEnumerable<T>(stream, topLevelValues, frozenOptions, token),
                _path,
                "document");
        _deserializeBatches = (stream, token) =>
            WrapJsonErrors(
                JsonSerializer.DeserializeAsyncEnumerable<List<T>>(stream, topLevelValues: true, frozenOptions, token),
                _path,
                "document");
        _deserializeItemRecord = bytes => JsonSerializer.Deserialize<T>(bytes, frozenOptions);
        _deserializeBatchRecord = bytes => JsonSerializer.Deserialize<List<T>>(bytes, frozenOptions);
    }

    /// <summary>Create an auto-detecting source using source-generated metadata.</summary>
    public JsonFileSource(
        string path,
        JsonTypeInfo<List<T>> listTypeInfo,
        JsonTypeInfo<T> itemTypeInfo)
        : this(path, itemTypeInfo, listTypeInfo, new JsonFileSourceOptions())
    {
    }

    /// <summary>Create a source using source-generated metadata and explicit framing.</summary>
    public JsonFileSource(
        string path,
        JsonTypeInfo<T> itemTypeInfo,
        JsonTypeInfo<List<T>> listTypeInfo,
        JsonFileSourceOptions options)
        : this(path, itemTypeInfo, listTypeInfo, options, logger: null)
    {
    }

    /// <summary>Create a source using source-generated metadata, explicit framing, and logging.</summary>
    public JsonFileSource(
        string path,
        JsonTypeInfo<T> itemTypeInfo,
        JsonTypeInfo<List<T>> listTypeInfo,
        JsonFileSourceOptions options,
        ILogger<JsonFileSource<T>>? logger)
    {
        _path = ValidatePath(path);
        _openStream = _ => ValueTask.FromResult<Stream>(OpenFile(_path));
        ArgumentNullException.ThrowIfNull(itemTypeInfo);
        ArgumentNullException.ThrowIfNull(listTypeInfo);
        _options = JsonInputOptionsValidator.Validate(options, logger);
        _logger = logger;
        var frozenTypeInfo = JsonMetadataSnapshot.ForFile(
            itemTypeInfo,
            listTypeInfo,
            _options.MaxDepth);
        _deserializeItems = (stream, topLevelValues, token) =>
            WrapJsonErrors(
                JsonSerializer.DeserializeAsyncEnumerable(stream, frozenTypeInfo.Item, topLevelValues, token),
                _path,
                "document");
        _deserializeBatches = (stream, token) =>
            WrapJsonErrors(
                JsonSerializer.DeserializeAsyncEnumerable(stream, frozenTypeInfo.Batch, topLevelValues: true, token),
                _path,
                "document");
        _deserializeItemRecord = bytes => JsonSerializer.Deserialize(bytes, frozenTypeInfo.Item);
        _deserializeBatchRecord = bytes => JsonSerializer.Deserialize(bytes, frozenTypeInfo.Batch);
    }

    [RequiresUnreferencedCode("Reflection-based JSON file reading is not trimming-safe.")]
    [RequiresDynamicCode("Reflection-based JSON file reading may require runtime code generation.")]
    internal JsonFileSource(string path, Stream stream, JsonFileSourceOptions options)
        : this(path, options)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _openStream = _ => ValueTask.FromResult(stream);
    }

    internal JsonFileSource(
        Func<CancellationToken, ValueTask<Stream>> openStream,
        JsonTypeInfo<T> itemTypeInfo,
        JsonTypeInfo<List<T>> batchTypeInfo,
        JsonFileSourceOptions options,
        ILogger<JsonFileSource<T>>? logger)
        : this("JSON stream", itemTypeInfo, batchTypeInfo, options, logger)
    {
        _openStream = openStream;
    }

    internal JsonFileSource(
        Func<CancellationToken, ValueTask<Stream>> openStream,
        JsonTypeInfo<T> frozenItemTypeInfo,
        JsonFileSourceOptions options,
        ILogger<JsonFileSource<T>>? logger)
    {
        if (options.Format != JsonFileFormat.Ndjson)
            throw new ArgumentException("Item-only metadata requires NDJSON.", nameof(options));
        _path = "NDJSON stream";
        _openStream = openStream;
        _options = options;
        _logger = logger;
        _deserializeItemRecord = bytes => JsonSerializer.Deserialize(bytes, frozenItemTypeInfo);
    }

    /// <inheritdoc />
    public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

    /// <inheritdoc />
    public IAsyncEnumerable<ProcessingEnvelope<T>> ReadEnvelopesAsync(CancellationToken ct = default) =>
        OwnedJsonInput.ReadAsync(_openStream, ReadStreamAsync, ct);

    private async IAsyncEnumerable<ProcessingEnvelope<T>> ReadStreamAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var recovery = _options.InvalidRecordBehavior == InvalidJsonRecordBehavior.SkipAndLog
            ? new InvalidRecordTracker(_options.MaxInvalidRecords, _options.MaxInvalidRatio, _options.OnInvalidRecord)
            : null;
        var format = _options.Format;
        var autoDetected = format == JsonFileFormat.Auto;
        var autoDetectedArray = false;
        if (format == JsonFileFormat.Auto)
        {
            var probe = await JsonStreamProbe.ProbeAsync(stream, ct).ConfigureAwait(false);
            stream.Position = probe.ContentStartOffset;
            if (probe.FirstSignificantByte == null)
                yield break;

            if (probe.FirstSignificantByte == (byte)'[')
            {
                if (IsAmbiguousCollectionType())
                    throw new JsonException("Auto format is ambiguous for collection-valued T. Specify Array, Ndjson, or BatchJsonLines explicitly.");
                format = JsonFileFormat.BatchJsonLines;
                autoDetectedArray = true;
            }
            else
            {
                format = JsonFileFormat.Ndjson;
            }
        }

        if (format == JsonFileFormat.BatchJsonLines)
        {
            if (_deserializeBatches is null || _deserializeBatchRecord is null)
                throw new InvalidOperationException("Batch JSON requires collection metadata.");
            if (!autoDetectedArray)
            {
                await foreach (var (index, batch) in ReadFramedRecordsAsync(_deserializeBatchRecord, stream, recovery)
                    .WithCancellation(ct).ConfigureAwait(false))
                {
                    foreach (var item in batch)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (item is null)
                        {
                            HandleInvalidNull(index, recovery);
                            continue;
                        }
                        yield return ProcessingEnvelope<T>.Create(item);
                    }
                }
                yield break;
            }

            using var limitedStream = JsonUnframedInputLimit.Create(
                stream,
                _options.MaxUnframedInputSizeBytes,
                _path);
            var recordIndex = 0L;
            await foreach (var batch in _deserializeBatches(limitedStream, ct).ConfigureAwait(false))
            {
                recordIndex++;
                if (batch == null)
                {
                    HandleInvalidNull(recordIndex, recovery);
                    continue;
                }

                foreach (var item in batch)
                {
                    ct.ThrowIfCancellationRequested();
                    if (item is null)
                    {
                        HandleInvalidNull(recordIndex, recovery);
                        continue;
                    }
                    yield return ProcessingEnvelope<T>.Create(item);
                }
            }
            yield break;
        }

        var topLevelValues = format == JsonFileFormat.Ndjson;
        if (format == JsonFileFormat.Ndjson && !autoDetected)
        {
            await foreach (var (_, item) in ReadFramedRecordsAsync(_deserializeItemRecord, stream, recovery)
                .WithCancellation(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                yield return ProcessingEnvelope<T>.Create(item);
            }
            yield break;
        }

        if (_deserializeItems is null)
            throw new InvalidOperationException("Unframed JSON requires document metadata.");
        using var limitedItemStream = JsonUnframedInputLimit.Create(stream, _options.MaxUnframedInputSizeBytes, _path);
        Stream itemStream = limitedItemStream;
        var itemIndex = 0L;
        await foreach (var item in _deserializeItems(itemStream, topLevelValues, ct).ConfigureAwait(false))
        {
            itemIndex++;
            ct.ThrowIfCancellationRequested();
            if (item is null)
            {
                HandleInvalidNull(itemIndex, recovery);
                continue;
            }
            yield return ProcessingEnvelope<T>.Create(item);
        }
    }

    private async IAsyncEnumerable<(long Index, TRecord Value)> ReadFramedRecordsAsync<TRecord>(
        Func<byte[], TRecord?> deserialize,
        Stream stream,
        InvalidRecordTracker? recovery,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var recordIndex = 0L;
        await foreach (var record in Utf8LineRecordReader.ReadAsync(
            stream,
            _options.MaxRecordSizeBytes,
            ct).ConfigureAwait(false))
        {
            recordIndex++;
            if (record.TooLarge)
            {
                if (_options.InvalidRecordBehavior == InvalidJsonRecordBehavior.Throw)
                    throw new JsonException($"JSON record {recordIndex} in '{_path}' exceeds the {_options.MaxRecordSizeBytes}-byte limit.");
                recovery!.Reject(recordIndex, InvalidRecordReason.Limit);
                _logger!.LogWarning("Skipping oversized JSON record {RecordIndex}.", recordIndex);
                continue;
            }

            TRecord? value;
            try
            {
                JsonRecordValidator.Validate(record.Bytes, _options.MaxDepth, _path, recordIndex);
                value = deserialize(record.Bytes);
            }
            catch (JsonException) when (_options.InvalidRecordBehavior == InvalidJsonRecordBehavior.SkipAndLog)
            {
                // A failed read has no value. default(TRecord) can itself be a valid payload.
                recovery!.Reject(recordIndex, InvalidRecordReason.InvalidFormat);
                _logger!.LogWarning("Skipping invalid JSON record {RecordIndex}.", recordIndex);
                continue;
            }
            catch (JsonException ex) when (!ex.Message.Contains(_path, StringComparison.Ordinal))
            {
                throw new JsonException($"Invalid JSON record {recordIndex} in '{_path}': {ex.Message}", ex);
            }

            if (value is null)
            {
                HandleInvalidNull(recordIndex, recovery);
                continue;
            }
            yield return (recordIndex, value);
        }
    }

    private static FileStream OpenFile(string path) => new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private void HandleInvalidNull(long recordIndex, InvalidRecordTracker? recovery)
    {
        if (_options.InvalidRecordBehavior == InvalidJsonRecordBehavior.Throw)
            throw new JsonException($"JSON record {recordIndex} in '{_path}' deserialized to null.");
        recovery!.Reject(recordIndex, InvalidRecordReason.NullValue);
        _logger!.LogWarning("Skipping null JSON record {RecordIndex}.", recordIndex);
    }

    private static bool IsAmbiguousCollectionType()
    {
        var type = typeof(T);
        return type != typeof(string) && type != typeof(byte[]) && typeof(IEnumerable).IsAssignableFrom(type);
    }

    private static string ValidatePath(string? path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Path cannot be empty or whitespace.", nameof(path));
        return path;
    }

    [RequiresUnreferencedCode("JsonSerializerOptions reflection metadata is not trimming-safe.")]
    [RequiresDynamicCode("JsonSerializerOptions reflection metadata may require runtime code generation.")]
    private static JsonSerializerOptions FreezeOptions(JsonSerializerOptions? options, int maxDepth)
    {
        var clone = options == null ? new JsonSerializerOptions() : new JsonSerializerOptions(options);
        clone.MaxDepth = maxDepth;
        clone.MakeReadOnly(populateMissingResolver: true);
        return clone;
    }

    private static async IAsyncEnumerable<TValue?> WrapJsonErrors<TValue>(
        IAsyncEnumerable<TValue?> values,
        string path,
        string scope,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await using var enumerator = values.GetAsyncEnumerator(ct);
        while (true)
        {
            bool hasValue;
            try
            {
                hasValue = await enumerator.MoveNextAsync().ConfigureAwait(false);
            }
            catch (JsonException exception)
            {
                throw new JsonException($"Invalid JSON {scope} in '{path}': {exception.Message}", exception);
            }
            if (!hasValue)
                yield break;
            yield return enumerator.Current;
        }
    }
}
