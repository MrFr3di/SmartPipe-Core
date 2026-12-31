using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SmartPipe.Core;
using SmartPipe.Extensions.Sinks;

namespace SmartPipe.Extensions.Tests;

public sealed class NdjsonStreamSinkTests
{
    [Fact]
    public async Task RepeatedWrites_ReuseSmallBuffersAndReleaseOversizedBuffers()
    {
        var stream = new RecordingStream();
        await using var sink = Create(stream);
        var ct = TestContext.Current.CancellationToken;
        await sink.InitializeAsync(ct);
        var records = new[] { "a\n\rb", "b", new string('x', 128 * 1024), "last", "µ" };
        foreach (var value in records)
            await sink.WriteAsync(ProcessingEnvelope<string>.Create(value), ct);

        Assert.Equal(records.Length, stream.Flushes);
        Assert.Equal(records.Length, stream.Buffers.Count);
        Assert.Same(stream.Buffers[0], stream.Buffers[1]);
        Assert.NotSame(stream.Buffers[2], stream.Buffers[3]);
        Assert.Same(stream.Buffers[3], stream.Buffers[4]);
        Assert.Equal(string.Concat(records.Select(value =>
            JsonSerializer.Serialize(value, NdjsonSinkContext.Default.String) + "\n")),
            Encoding.UTF8.GetString(stream.ToArray()));
    }

    [Theory]
    [InlineData("multiline")]
    [InlineData("partial")]
    [InlineData("cancel")]
    public async Task RejectedBeforeIo_DoesNotAffectTheNextRecord(string rejected)
    {
        var stream = new RecordingStream();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var converter = new FaultConverter(cts);
        var metadata = new NdjsonSinkContext(new JsonSerializerOptions { Converters = { converter } });
        await using var sink = new NdjsonStreamSink<string>(_ => ValueTask.FromResult<Stream>(stream), metadata.String);
        await sink.InitializeAsync(cts.Token);
        await sink.WriteAsync(ProcessingEnvelope<string>.Create("before"), cts.Token);
        Task WriteAsync() => sink.WriteAsync(ProcessingEnvelope<string>.Create(rejected), cts.Token).AsTask();
        if (rejected == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(WriteAsync);
        else if (rejected == "partial")
            Assert.Same(converter.Failure, await Assert.ThrowsAsync<InvalidOperationException>(WriteAsync));
        else
            await Assert.ThrowsAsync<JsonException>(WriteAsync);
        await sink.WriteAsync(ProcessingEnvelope<string>.Create("after"), TestContext.Current.CancellationToken);
        Assert.Equal("\"before\"\n\"after\"\n", Encoding.UTF8.GetString(stream.ToArray()));
        Assert.Equal(2, stream.Flushes);
    }

    [Fact]
    public async Task FailedWrite_PoisonsTheSinkWithoutASecondIoAttempt()
    {
        var stream = new RecordingStream { FailWrite = true };
        var sink = Create(stream);
        var ct = TestContext.Current.CancellationToken;
        await sink.InitializeAsync(ct);
        var item = ProcessingEnvelope<string>.Create("text");
        await Assert.ThrowsAsync<IOException>(() => sink.WriteAsync(item, ct).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => sink.WriteAsync(item, ct).AsTask());
        await sink.DisposeAsync();
        await sink.DisposeAsync();
        Assert.Single(stream.Buffers);
        Assert.Equal(0, stream.Flushes);
        Assert.Equal(1, stream.Disposals);
    }

    private static NdjsonStreamSink<string> Create(RecordingStream stream) =>
        new(_ => ValueTask.FromResult<Stream>(stream), NdjsonSinkContext.Default.String);

    private sealed class RecordingStream : MemoryStream
    {
        public List<byte[]> Buffers { get; } = [];
        public int Flushes { get; private set; }
        public int Disposals { get; private set; }
        public bool FailWrite { get; init; }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            // The caller must keep these bytes intact until the asynchronous write returns.
            await Task.Yield();
            Assert.True(MemoryMarshal.TryGetArray(buffer, out var segment));
            Buffers.Add(segment.Array!);
            if (FailWrite)
                throw new IOException("simulated failure");
            await base.WriteAsync(buffer, cancellationToken);
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            Flushes++;
            return base.FlushAsync(cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Disposals++;
            base.Dispose(disposing);
        }
    }

    private sealed class FaultConverter(CancellationTokenSource cts) : JsonConverter<string>
    {
        public InvalidOperationException Failure { get; } = new("converter failed");

        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        {
            switch (value)
            {
                case "multiline":
                    writer.WriteRawValue("[1,\n2]");
                    break;
                case "partial":
                    writer.WriteStartArray();
                    writer.WriteStringValue("must not escape");
                    writer.Flush();
                    throw Failure;
                case "cancel":
                    writer.WriteStringValue("cancelled");
                    cts.Cancel();
                    break;
                default:
                    writer.WriteStringValue(value);
                    break;
            }
        }
    }
}

[JsonSerializable(typeof(string))]
internal sealed partial class NdjsonSinkContext : JsonSerializerContext;
