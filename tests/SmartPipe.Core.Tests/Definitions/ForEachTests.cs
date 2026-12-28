using System.Runtime.CompilerServices;

namespace SmartPipe.Core.Tests.Definitions;

public sealed class ForEachTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BoundedOutputs_AreConsumedSequentiallyAndCompletionIsObserved()
    {
        var definition = Create(() => PipelineSource.FromAsyncEnumerable(Enumerable.Range(1, 200).ToAsyncEnumerable()));
        var active = 0;
        var seen = new List<int>();
        var metrics = await definition.ForEachAsync(async (result, token) =>
        {
            Assert.Equal(Token, token);
            Assert.Equal(1, ++active);
            await Task.Yield();
            seen.Add(result.Value);
            active--;
        }, Token).WaitAsync(TimeSpan.FromSeconds(15), Token);

        Assert.Equal(Enumerable.Range(1, 200), seen);
        Assert.Equal(200, metrics.ItemsProcessed);
        Assert.Equal(0, metrics.OutputItemsDropped);
        Assert.Equal(0, metrics.OutputQueueDepth);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task HandlerFailure_AbortsAnActiveSourceAndKeepsTheOriginalError(int concurrency)
    {
        var source = new TestSource();
        var error = new IOException("handler");
        var calls = 0;
        var task = Create(() => source, concurrency).ForEachAsync(async (_, _) =>
        {
            ++calls;
            await source.Backpressured.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            throw error;
        }, Token);

        var fault = await Assert.ThrowsAsync<IOException>(() => task.WaitAsync(TimeSpan.FromSeconds(15), Token));
        Assert.Same(error, fault);
        Assert.Equal(1, calls);
        Assert.Equal(1, source.Disposals);
        Assert.True(source.IteratorClosed);
    }

    [Fact]
    public async Task HandlerAndCleanupFailure_BothAreVisibleExactlyOnce()
    {
        var cleanup = new FormatException("cleanup");
        var source = new TestSource { CleanupFailure = cleanup };
        var error = new IOException("handler");
        var task = Create(() => source).ForEachAsync((_, _) => throw error, Token);
        var fault = await Assert.ThrowsAsync<AggregateException>(() => task.WaitAsync(TimeSpan.FromSeconds(15), Token));
        Assert.Same(error, fault.InnerExceptions[0]);
        Assert.Single(fault.Flatten().InnerExceptions, e => ReferenceEquals(e, cleanup));
        Assert.Equal(1, source.Disposals);
    }

    [Fact]
    public async Task SourceAndDisposalFailures_AreNotDuplicatedAcrossThreeTerminationSurfaces()
    {
        var failure = new FormatException("read");
        var cleanup = new IOException("dispose");
        var source = new TestSource { ReadFailure = failure, CleanupFailure = cleanup };
        var task = Create(() => source).ForEachAsync((_, _) => ValueTask.CompletedTask, Token);
        var fault = await Assert.ThrowsAsync<AggregateException>(() => task.WaitAsync(TimeSpan.FromSeconds(15), Token));
        Assert.Equal([failure, cleanup], fault.Flatten().InnerExceptions);
        Assert.Equal(1, source.Disposals);
    }

    [Fact]
    public async Task SourceFailure_ReportsCompletionIncludingUnrequestedCancellation()
    {
        var failure = new OperationCanceledException("source fault", Token);
        var source = new TestSource { ReadFailure = failure };
        var task = Create(() => source).ForEachAsync((_, _) => ValueTask.CompletedTask, Token);
        var fault = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(15), Token));
        Assert.Same(failure, fault);
        Assert.Equal(1, source.Disposals);
    }

    [Fact]
    public async Task CallerCancellation_DoesNotDeliverBufferedItems()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var source = new TestSource();
        var seen = 0;
        var task = Create(() => source).ForEachAsync(async (_, token) =>
        {
            Assert.Equal(cts.Token, token);
            seen++;
            await source.Backpressured.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            await cts.CancelAsync();
        }, cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(15), Token));
        Assert.Equal(1, seen);
        Assert.True(source.IteratorClosed);
        Assert.Equal(1, source.Disposals);
    }

    [Fact]
    public async Task NullCallbackAndPreCancellation_PreventActivation()
    {
        var activations = 0;
        var definition = Create(() => { activations++; return new TestSource(); });
        await Assert.ThrowsAsync<ArgumentNullException>(() => definition.ForEachAsync(null!, Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            definition.ForEachAsync((_, _) => ValueTask.CompletedTask, new CancellationToken(canceled: true)));
        Assert.Equal(0, activations);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Values_EarlyExitJoinsAndDisposesBackpressuredRun(int concurrency)
    {
        var source = new TestSource();
        var starts = 0;
        var values = Create(() => { starts++; return source; }, concurrency).ReadValuesAsync(Token);
        Assert.Equal(0, starts);
        await foreach (var item in values.WithCancellation(Token))
        {
            Assert.True(item > 0);
            await source.Backpressured.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            break;
        }

        Assert.Equal(1, starts);
        Assert.True(source.IteratorClosed);
        Assert.Equal(1, source.Disposals);
    }

    [Fact]
    public async Task Values_CancellationStopsBufferedDelivery()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var source = new TestSource();
        await using var cursor = Create(() => source).ReadValuesAsync().GetAsyncEnumerator(cts.Token);
        Assert.True(await cursor.MoveNextAsync());
        await source.Backpressured.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cursor.MoveNextAsync().AsTask());
        Assert.Equal(1, source.Disposals);
    }

    [Fact]
    public async Task Values_SourceAndCleanupFailureAreReportedOnce()
    {
        var failure = new FormatException();
        var cleanup = new IOException();
        var source = new TestSource { ReadFailure = failure, CleanupFailure = cleanup };
        var error = await Assert.ThrowsAsync<AggregateException>(() =>
            Create(() => source).ReadValuesAsync(Token).ToListAsync(Token).AsTask());
        Assert.Equal([failure, cleanup], error.Flatten().InnerExceptions);
        Assert.Equal(1, source.Disposals);
    }

    [Fact]
    public async Task Values_EarlyExitPreservesCleanupFailure()
    {
        var failure = new IOException();
        var source = new TestSource { CleanupFailure = failure };
        var error = await Record.ExceptionAsync(async () =>
        {
            await foreach (var value in Create(() => source).ReadValuesAsync(Token))
                break;
        });
        Assert.NotNull(error);
        Assert.Contains(failure, new AggregateException(error).Flatten().InnerExceptions);
        Assert.Equal(1, source.Disposals);
    }

    private static PipelineDefinition<int, int> Create(Func<IPipelineSource<int>> source, int concurrency = 1) =>
        PipelineDefinitionBuilder.From(new PipelineKey("results"), PipelineComponent.RuntimeOwned<IPipelineSource<int>>(
                (_, _) => ValueTask.FromResult(source())))
            .WithRuntimeOptions(new PipelineRuntimeOptions { InputCapacity = 1, OutputCapacity = 1, MaxConcurrency = concurrency })
            .Build();

    private sealed class TestSource : IPipelineSource<int>
    {
        public Exception? ReadFailure { get; init; }
        public Exception? CleanupFailure { get; init; }
        public int Disposals { get; private set; }
        public bool IteratorClosed { get; private set; }
        public TaskCompletionSource Backpressured { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

        public async IAsyncEnumerable<ProcessingEnvelope<int>> ReadEnvelopesAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            try
            {
                for (var i = 1; ; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Yield();
                    if (ReadFailure is not null)
                        throw ReadFailure;
                    // In the sequential path one result is being handled and the next fills the channel.
                    if (i == 3)
                        Backpressured.TrySetResult();
                    yield return ProcessingEnvelope<int>.Create(i, "results", "run", (ulong)i);
                }
            }
            finally
            {
                IteratorClosed = true;
            }
        }

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return CleanupFailure is null ? ValueTask.CompletedTask : ValueTask.FromException(CleanupFailure);
        }
    }
}
