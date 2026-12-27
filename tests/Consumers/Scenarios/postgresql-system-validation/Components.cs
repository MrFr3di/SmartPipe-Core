using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Serialization;
using SmartPipe.Consumer.PostgreSql;
using SmartPipe.Core;

namespace SmartPipe.Consumer.SystemValidation;

internal sealed class NumberSource(IAsyncEnumerable<int> values, Action? disposed = null) : IPipelineSource<int>
{
    public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

    public async IAsyncEnumerable<ProcessingEnvelope<int>> ReadEnvelopesAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var value in values.WithCancellation(ct))
        {
            var id = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            yield return ProcessingEnvelope<int>.Create(value) with { Metadata = MetadataBag.Empty.Set("input", id) };
        }
    }

    public ValueTask DisposeAsync()
    {
        disposed?.Invoke();
        return ValueTask.CompletedTask;
    }
}

internal sealed class Map<T>(Func<T, StageResult<T>> map) : IPipelineTransformer<T, T>
{
    public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
    public ValueTask<StageResult<T>> TransformAsync(ProcessingEnvelope<T> envelope, CancellationToken ct = default) =>
        ValueTask.FromResult(map(envelope.Payload));
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class Feed : HttpMessageHandler
{
    public int Calls { get; private set; }
    public int ResponsesDisposed { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls++;
        return Task.FromResult(new HttpResponseMessage
        {
            Content = new TrackedContent(this),
        });
    }

    private sealed class TrackedContent(Feed owner) : StringContent("1\r\nnull\n2\n3", Encoding.UTF8, "application/x-ndjson")
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                owner.ResponsesDisposed++;
            base.Dispose(disposing);
        }
    }
}

internal sealed class ChunkedInput(byte[] bytes) : MemoryStream(bytes, writable: false)
{
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        base.ReadAsync(buffer[..Math.Min(3, buffer.Length)], cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(3, count));
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
}

internal sealed record Counts(int Inputs, int Results, int Filtered = 0, int Retries = 0, int Errors = 0, int SkippedAtSource = 0)
{
    // W6 counts a recovered error as a result. Retries are additional attempts on the same input.
    public int Drops => Inputs - SkippedAtSource - Results - Filtered;
}

[JsonSerializable(typeof(Row))]
[JsonSerializable(typeof(List<Row>))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(DeadLetterEnvelope<int>))]
internal sealed partial class Codecs : JsonSerializerContext;
