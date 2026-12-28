using System.Text;
using SmartPipe.Core;
using SmartPipe.Extensions.Csv.Internal;

namespace SmartPipe.Extensions.Csv.Tests;

public sealed class CsvStreamSourceTests
{
    [Theory]
    [InlineData(65001, false)]
    [InlineData(65001, true)]
    [InlineData(1200, true)]
    [InlineData(1201, true)]
    [InlineData(12000, true)]
    [InlineData(12001, true)]
    public async Task StreamSource_PreservesPrefixAndMultilineFields(int codePage, bool bom)
    {
        var encoding = Encoding.GetEncoding(codePage);
        var bytes = encoding.GetBytes("Name,Age\r\n\"Ира\r\n李\",31\r\n");
        if (bom)
            bytes = [.. encoding.GetPreamble(), .. bytes];

        var opened = new List<SequentialInput>();
        var definition = CsvPipelineDefinitionBuilder.FromCsvStream<Person>(
            new PipelineKey("csv-stream"),
            token =>
            {
                token.ThrowIfCancellationRequested();
                var stream = new SequentialInput(bytes);
                opened.Add(stream);
                return ValueTask.FromResult<Stream>(stream);
            },
            new CsvSourceOptions()).Build();

        Assert.Empty(opened);
        for (var i = 1; i <= 2; i++)
        {
            await using var run = await definition.StartAsync(TestContext.Current.CancellationToken);
            var results = new List<Person>();
            await foreach (var result in run.ReadResultsAsync())
            {
                Assert.True(result.IsSuccess);
                results.Add(result.Value!);
            }

            await run.Completion;
            Assert.Equal(new Person("Ира\r\n李", 31), Assert.Single(results));
            Assert.Equal(i, opened.Count);
            Assert.Equal(1, opened[^1].Disposals);
        }
    }

    [Fact]
    public async Task Probe_CancellationDuringShortReadStopsBeforeRequestingMoreBytes()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var input = new AsyncInput("Name,Age"u8.ToArray()) { CancelOnRead = cts };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CsvStrictEncoding.ProbeAsync(input, Encoding.UTF8, true, cts.Token).AsTask());
        Assert.Equal(1, input.Reads);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task StreamSource_AwaitsAsyncDisposalWithOrWithoutPrefix(bool prefix, bool stopEarly)
    {
        var encoding = prefix ? Encoding.UTF8 : Encoding.UTF32;
        var input = new AsyncInput([.. encoding.GetPreamble(), .. encoding.GetBytes("Name,Age\r\nAna,25\r\nLee,42\r\n")]);
        var ct = TestContext.Current.CancellationToken;
        var definition = CsvPipelineDefinitionBuilder.FromCsvStream<Person>(new("async-csv"),
            _ => ValueTask.FromResult<Stream>(input), new())
            .WithRuntimeOptions(new PipelineRuntimeOptions { OutputCapacity = 1 })
            .Build();
        var rows = 0;
        var stop = new InvalidOperationException("stop");
        var task = definition.ForEachAsync((_, _) =>
        {
            rows++;
            if (stopEarly)
                throw stop;
            return ValueTask.CompletedTask;
        }, ct);
        if (stopEarly)
            Assert.Same(stop, await Assert.ThrowsAsync<InvalidOperationException>(() => task));
        else
            await task;
        Assert.Equal(stopEarly ? 1 : 2, rows);
        Assert.Equal(1, input.AsyncDisposals);
        Assert.False(input.CanRead);
    }

    [Fact]
    public async Task StreamSource_ReadAndAsyncDisposalFailuresKeepTheReadErrorFirst()
    {
        var read = new IOException("read");
        var dispose = new IOException("dispose");
        var input = new AsyncInput("Name,Age\n"u8.ToArray()) { ReadFailure = read, DisposeFailure = dispose };
        var ct = TestContext.Current.CancellationToken;
        var definition = CsvPipelineDefinitionBuilder.FromCsvStream<Person>(new("csv-fault"),
            _ => ValueTask.FromResult<Stream>(input), new()).Build();
        var error = await Assert.ThrowsAsync<AggregateException>(() =>
            definition.ForEachAsync((_, _) => ValueTask.CompletedTask, ct));
        Assert.Collection(error.InnerExceptions, first => Assert.Same(read, first), last => Assert.Same(dispose, last));
        Assert.Equal(1, input.AsyncDisposals);
    }

    private sealed class AsyncInput(byte[] bytes) : MemoryStream(bytes)
    {
        public CancellationTokenSource? CancelOnRead { get; init; }
        public IOException? ReadFailure { get; init; }
        public IOException? DisposeFailure { get; init; }
        public int Reads { get; private set; }
        public int AsyncDisposals { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (++Reads > 1 && ReadFailure is not null)
                return ValueTask.FromException<int>(ReadFailure);
            CancelOnRead?.Cancel();
            return base.ReadAsync(CancelOnRead is null ? buffer : buffer[..1], CancellationToken.None);
        }

        protected override void Dispose(bool disposing) => throw new NotSupportedException("Async disposal required.");

        public override async ValueTask DisposeAsync()
        {
            await Task.Yield();
            AsyncDisposals++;
            base.Dispose(true);
            if (DisposeFailure is not null)
                throw DisposeFailure;
        }
    }

    [Fact]
    public async Task StreamSource_FailedProbeDisposesStream()
    {
        var input = new SequentialInput([]) { FailRead = true };
        var definition = CsvPipelineDefinitionBuilder.FromCsvStream<Person>(
            new PipelineKey("failed-probe"),
            _ => ValueTask.FromResult<Stream>(input),
            new CsvSourceOptions()).Build();

        await Assert.ThrowsAsync<IOException>(() => definition.StartAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, input.Disposals);
    }

    private sealed record Person(string Name, int Age);

    private sealed class SequentialInput(byte[] bytes) : MemoryStream(bytes)
    {
        public bool FailRead { get; init; }
        public int Disposals { get; private set; }
        public override bool CanSeek => false;
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => FailRead
                ? ValueTask.FromException<int>(new IOException("Probe failed"))
                : base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Disposals++;
            base.Dispose(disposing);
        }
    }
}
