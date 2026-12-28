using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using SmartPipe.Core;

namespace SmartPipe.Extensions.Sinks;

// The runtime serializes writes and joins them before disposing this per-run sink.
internal sealed class NdjsonStreamSink<T>(
    Func<CancellationToken, ValueTask<Stream>> openStream,
    JsonTypeInfo<T> metadata,
    Func<T, bool>? isValidEnvelope = null) : IPipelineSink<T>
{
    // Keep an ordinary working buffer per activation. A single large item must not
    // keep its high-water allocation alive for the rest of a long-running stream.
    private const int MaxRetainedCapacity = 64 * 1024;
    private ArrayBufferWriter<byte>? _buffer;
    private Utf8JsonWriter? _writer;
    private Stream? _stream;
    private bool _failed;
    private long _envelopeIndex;

    public async ValueTask InitializeAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_stream is not null)
            return;

        var stream = await openStream(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The NDJSON stream factory returned null.");
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!stream.CanWrite)
                throw new NotSupportedException("NDJSON output requires a writable stream.");
            _stream = stream;
        }
        catch (Exception primary)
        {
            try
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanup)
            {
                throw new AggregateException(primary, cleanup);
            }
            throw;
        }
    }

    public async ValueTask WriteAsync(ProcessingEnvelope<T> envelope, CancellationToken ct = default)
    {
        var stream = _stream ?? throw new InvalidOperationException("The NDJSON sink is not initialized.");
        if (_failed)
            throw new InvalidOperationException("The previous NDJSON write may have left a partial record.");

        ct.ThrowIfCancellationRequested();
        if (isValidEnvelope is not null && !isValidEnvelope(envelope.Payload))
            throw new JsonException("Dead-letter output requires an envelope and an original payload.");
        if (envelope.Payload is null)
            return;

        var buffer = _buffer ??= new ArrayBufferWriter<byte>();
        var writer = _writer ??= new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Encoder = metadata.Options.Encoder,
            MaxDepth = metadata.Options.MaxDepth,
        });
        var startedIo = false;
        try
        {
            JsonSerializer.Serialize(writer, envelope.Payload, metadata);
            writer.Flush();
            // Custom converters can emit raw multiline JSON even with indentation disabled.
            if (buffer.WrittenSpan.ContainsAny((byte)'\r', (byte)'\n'))
                throw new JsonException("NDJSON records cannot contain literal line breaks.");
            if (isValidEnvelope is not null)
                JsonRecordValidator.ValidateObject(buffer.WrittenSpan, metadata.Options.MaxDepth, "dead-letter output", ++_envelopeIndex);
            buffer.Write("\n"u8);
            ct.ThrowIfCancellationRequested();
            startedIo = true;
            await stream.WriteAsync(buffer.WrittenMemory, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            _failed = startedIo;
            ReleaseWriter();
            throw;
        }

        if (buffer.Capacity > MaxRetainedCapacity)
            ReleaseWriter();
        else
        {
            writer.Reset();
            buffer.Clear();
        }
    }

    public ValueTask DisposeAsync()
    {
        var stream = Interlocked.Exchange(ref _stream, null);
        if (stream is null)
            return ValueTask.CompletedTask;
        ReleaseWriter();
        return stream.DisposeAsync();
    }

    private void ReleaseWriter()
    {
        _writer?.Dispose();
        _writer = null;
        _buffer = null;
    }
}
