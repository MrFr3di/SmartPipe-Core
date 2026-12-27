using System.Text.Json;
using SmartPipe.Core;
using SmartPipe.Extensions.Json;

namespace SmartPipe.Extensions.Tests;

public sealed class JsonStreamSourceTests
{
    [Theory]
    [InlineData(JsonFileFormat.Ndjson, "{\"Id\":1}\r\n{\"Id\":2}")]
    [InlineData(JsonFileFormat.Array, "[{\"Id\":1},{\"Id\":2}]")]
    [InlineData(JsonFileFormat.BatchJsonLines, "[{\"Id\":1}]\n[{\"Id\":2}]")]
    public async Task NonSeekableSource_OpensAndDisposesOncePerRun(JsonFileFormat format, string data)
    {
        var streams = new List<SequentialInput>();
        var definition = JsonPipelineDefinitionBuilder.FromJsonStream(
            new PipelineKey("stream"),
            token =>
            {
                token.ThrowIfCancellationRequested();
                var stream = new SequentialInput(data);
                streams.Add(stream);
                return ValueTask.FromResult<Stream>(stream);
            },
            DefinitionJsonContext.Default.DefinitionItem,
            DefinitionJsonContext.Default.ListDefinitionItem,
            new JsonFileSourceOptions { Format = format }).Build();

        Assert.Empty(streams);
        for (var i = 1; i <= 2; i++)
        {
            await using var run = await definition.StartAsync(TestContext.Current.CancellationToken);
            var ids = new List<int>();
            await foreach (var result in run.ReadResultsAsync())
            {
                Assert.True(result.IsSuccess);
                ids.Add(result.Value!.Id);
            }

            await run.Completion;
            Assert.Equal(new[] { 1, 2 }, ids);
            Assert.Equal(i, streams.Count);
            Assert.Equal(1, streams[^1].Disposals);
        }
    }

    [Fact]
    public void AutoFormat_IsRejectedBeforeOpening()
    {
        Assert.Throws<ArgumentException>(() => JsonPipelineComponents.StreamSource(
            _ => throw new InvalidOperationException(),
            DefinitionJsonContext.Default.DefinitionItem,
            DefinitionJsonContext.Default.ListDefinitionItem,
            new JsonFileSourceOptions { Format = JsonFileFormat.Auto }));
    }

    [Theory]
    [InlineData(JsonFileFormat.Ndjson)]
    [InlineData(JsonFileFormat.Array)]
    [InlineData(JsonFileFormat.BatchJsonLines)]
    public async Task InvalidInputAndDisposeFailure_PreserveBothErrorsInOrder(JsonFileFormat format)
    {
        var stream = new FailingDisposeStream("{invalid");
        await using var source = Create(stream, format);
        await using var reader = source.ReadEnvelopesAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator();
        var error = await Assert.ThrowsAsync<AggregateException>(() => reader.MoveNextAsync().AsTask());
        Assert.Collection(error.InnerExceptions,
            failure => Assert.IsAssignableFrom<JsonException>(failure),
            failure => Assert.Same(stream.Failure, failure));
        Assert.Equal(1, stream.Disposals);
    }

    [Fact]
    public async Task EarlyExit_ReportsTheOriginalCleanupFailureOnce()
    {
        var stream = new FailingDisposeStream("{\"Id\":1}\n{\"Id\":2}");
        await using var source = Create(stream, JsonFileFormat.Ndjson);
        var reader = source.ReadEnvelopesAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        Assert.Same(stream.Failure, await Assert.ThrowsAsync<IOException>(() => reader.DisposeAsync().AsTask()));
        await reader.DisposeAsync();
        Assert.Equal(1, stream.Disposals);
    }

    private static Selectors.JsonFileSource<DefinitionItem> Create(Stream stream, JsonFileFormat format) =>
        new(_ => ValueTask.FromResult(stream), DefinitionJsonContext.Default.DefinitionItem,
            DefinitionJsonContext.Default.ListDefinitionItem, new JsonFileSourceOptions { Format = format },
            logger: null);

    private sealed class FailingDisposeStream(string data) : MemoryStream(System.Text.Encoding.UTF8.GetBytes(data))
    {
        public int Disposals { get; private set; }
        public IOException Failure { get; } = new("input cleanup failed");

        public override ValueTask DisposeAsync()
        {
            Disposals++;
            Dispose();
            return ValueTask.FromException(Failure);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Enumeration_DisposesOnCancellationDuringOpenOrEarlyExit(bool cancel)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var stream = new SequentialInput("{\"Id\":1}\n{\"Id\":2}");
        await using var source = new Selectors.JsonFileSource<DefinitionItem>(
            token =>
            {
                Assert.Equal(cts.Token, token);
                if (cancel)
                    cts.Cancel();
                return ValueTask.FromResult<Stream>(stream);
            },
            DefinitionJsonContext.Default.DefinitionItem,
            DefinitionJsonContext.Default.ListDefinitionItem,
            new JsonFileSourceOptions { Format = JsonFileFormat.Ndjson },
            logger: null);
        await using (var reader = source.ReadEnvelopesAsync(cts.Token).GetAsyncEnumerator())
        {
            if (cancel)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.MoveNextAsync().AsTask());
            else
                Assert.True(await reader.MoveNextAsync());
        }

        Assert.Equal(1, stream.Disposals);
    }

    private sealed class SequentialInput(string data) : MemoryStream(System.Text.Encoding.UTF8.GetBytes(data))
    {
        public int Disposals { get; private set; }
        public override bool CanSeek => false;
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Disposals++;
            base.Dispose(disposing);
        }
    }
}
