using System.Text;
using System.Text.Json.Serialization;
using SmartPipe.Core;
using SmartPipe.Extensions.Csv;
using SmartPipe.Extensions.Json;

namespace SmartPipe.Extensions.Tests;

public sealed class StreamOutputTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ForwardOnlyOutput_OpensOncePerRunAndPreservesFraming(bool csv)
    {
        var streams = new List<Output>();
        var definition = Create(csv, _ =>
        {
            var stream = new Output();
            streams.Add(stream);
            return ValueTask.FromResult<Stream>(stream);
        });
        Assert.Empty(streams);
        for (var i = 1; i <= 2; i++)
        {
            await using var run = await definition.StartAsync(TestContext.Current.CancellationToken);
            await run.Completion;
            Assert.Equal(i, streams.Count);
            var output = streams[^1];
            Assert.Equal(1, output.Disposals);
            Assert.Equal(csv ? "\"A,B\",1\r\n" : "{\"Name\":\"A,B\",\"Id\":1}\n",
                Encoding.UTF8.GetString(output.ToArray()));
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task FailedOutput_DoesNotReplayOrFlushDuringCleanup(bool csv, bool failFlush)
    {
        var stream = new Output { FailWrite = !failFlush, FailFlush = failFlush };
        var definition = Create(csv, _ => ValueTask.FromResult<Stream>(stream));
        await using var run = await definition.StartAsync(TestContext.Current.CancellationToken);
        var failure = await Assert.ThrowsAsync<IOException>(() => run.Completion);
        Assert.Same(stream.Failure, failure);
        Assert.Equal(1, stream.Writes);
        Assert.Equal(failFlush ? 1 : 0, stream.Flushes);
        Assert.Equal(1, stream.Disposals);
        Assert.False(run.Outputs.TryRead(out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelDuringOpen_DisposesWithoutWriting(bool csv)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var stream = new Output();
        var definition = Create(csv, _ =>
        {
            cts.Cancel();
            return ValueTask.FromResult<Stream>(stream);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => definition.StartAsync(cts.Token));
        Assert.Equal(0, stream.Writes);
        Assert.Equal(0, stream.Flushes);
        Assert.Equal(1, stream.Disposals);
    }

    [Fact]
    public void CsvStream_RejectsAppendBeforeActivation()
    {
        Assert.Throws<ArgumentException>(() => CsvPipelineComponents.StreamSink<StreamRow>(
            _ => throw new InvalidOperationException(),
            new CsvSinkOptions { OpenMode = CsvFileOpenMode.Append }));
    }

    private static PipelineDefinition<StreamRow, StreamRow> Create(
        bool csv, Func<CancellationToken, ValueTask<Stream>> openStream)
    {
        var source = CsvPipelineDefinitionBuilder.FromCsvStream<StreamRow>(
            new PipelineKey("stream-export"),
            _ => ValueTask.FromResult<Stream>(new MemoryStream("Name,Id\r\n\"A,B\",1\r\n"u8.ToArray())),
            new CsvSourceOptions());
        return csv
            ? source.ToCsvStream(openStream, new CsvSinkOptions { HasHeaderRecord = false })
            : source.ToNdjsonStream(openStream, StreamOutputContext.Default.StreamRow);
    }

    private sealed class Output : Stream
    {
        private readonly MemoryStream _bytes = new();

        public byte[] ToArray() => _bytes.ToArray();
        public override bool CanWrite => _bytes.CanWrite;
        public override void Flush() => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override bool CanSeek => false;
        public override bool CanRead => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public bool FailWrite { get; init; }
        public bool FailFlush { get; init; }
        public IOException Failure { get; } = new("Output failed");
        public int Writes { get; private set; }
        public int Flushes { get; private set; }
        public int Disposals { get; private set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Writes++;
            if (!FailWrite)
                return _bytes.WriteAsync(buffer, cancellationToken);

            _bytes.WriteByte(buffer.Span[0]);
            return ValueTask.FromException(Failure);
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            Flushes++;
            return FailFlush ? Task.FromException(Failure) : Task.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Disposals++;
                _bytes.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

internal sealed record StreamRow(string Name, int Id);

[JsonSerializable(typeof(StreamRow))]
internal sealed partial class StreamOutputContext : JsonSerializerContext;
