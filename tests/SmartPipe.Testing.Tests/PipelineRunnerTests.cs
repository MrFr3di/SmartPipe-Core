using SmartPipe.Core;

namespace SmartPipe.Testing.Tests;

public sealed class PipelineRunnerTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task RunAsync_ReportsOnlyEmittedResultsAlongsideFinalMetrics()
    {
        using var limit = new CancellationTokenSource(Deadline);
        await using var sink = new RecordingSink<int>(1);
        var observer = new RecordingObserver(32);
        var definition = From([1, 0, -1])
            .WithObserver(observer)
            .WithRuntimeOptions(new PipelineRuntimeOptions { OutputCapacity = 1, OutputPolicy = PipelineOutputPolicy.EmitAll })
            .Transform(new("classify"), PipelineComponent.RuntimeOwned<IPipelineTransformer<int, int>>(
                static (_, _) => ValueTask.FromResult<IPipelineTransformer<int, int>>(new Classifier())))
            .To(PipelineComponent.Borrowed<IPipelineSink<int>>(sink));

        var run = await TestPipelineRunner.RunAsync(definition, 3, limit.Token);

        Assert.Equal([PipelineResultKind.Success, PipelineResultKind.Filtered, PipelineResultKind.Failure],
            run.Results.Select(item => item.Kind));
        Assert.Equal(1, run.SuccessCount);
        Assert.Equal(1, run.FilteredCount);
        Assert.Equal(1, run.FailureCount);
        Assert.Equal(0, run.SkippedCount);
        Assert.Equal(1, run.Metrics.ItemsProcessed);
        Assert.Equal(1, run.Metrics.ItemsFiltered);
        Assert.Equal(1, run.Metrics.ItemsFailed);
        Assert.Equal(0, run.Metrics.OutputItemsDropped);
        Assert.Equal(1, Assert.Single(sink.Snapshot()).Payload);
        Assert.Equal(run.Results[0].TraceId, Assert.Single(sink.Snapshot()).TraceId);
        Assert.Single(observer.Snapshot().OfType<PipelineCompletedEvent>());
        Assert.Equal(0, observer.OverflowCount);
        Assert.Throws<NotSupportedException>(() => ((IList<PipelineResult<int>>)run.Results).Clear());
    }

    [Fact]
    public async Task RunAsync_ZeroLimitSupportsSuppressedSuccesses()
    {
        using var limit = new CancellationTokenSource(Deadline);
        await using var sink = new RecordingSink<int>(2);
        var definition = From([1, 2]).To(PipelineComponent.Borrowed<IPipelineSink<int>>(sink));
        var run = await TestPipelineRunner.RunAsync(definition, 0, limit.Token);

        Assert.Empty(run.Results);
        Assert.Equal(0, run.SuccessCount);
        Assert.Equal(2, run.Metrics.ItemsProcessed);
        Assert.Equal([1, 2], sink.Snapshot().Select(item => item.Payload));
    }

    [Fact]
    public async Task RunAsync_LimitAbortsAndJoinsTheSourceEvenWithBoundedOutput()
    {
        using var limit = new CancellationTokenSource(Deadline);
        var disposed = false;
        var definition = From(Items())
            .WithRuntimeOptions(new PipelineRuntimeOptions { OutputCapacity = 1, InputCapacity = 1, MaxConcurrency = 2 })
            .Build();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => TestPipelineRunner.RunAsync(definition, 2, limit.Token).WaitAsync(limit.Token));
        Assert.Contains("maxResults", error.Message);
        Assert.True(disposed);

        IEnumerable<int> Items()
        {
            try
            {
                for (var i = 0; i < 10_000; i++)
                    yield return i;
            }
            finally
            {
                disposed = true;
            }
        }
    }

    [Fact]
    public async Task RunAsync_PropagatesRuntimeFaultWithNoSuccessfulReport()
    {
        using var limit = new CancellationTokenSource(Deadline);
        var error = new IOException("provider fault");
        await using var sink = new FailingSink<int>(error, successfulWrites: 1);
        var definition = From([1, 2]).To(PipelineComponent.Borrowed<IPipelineSink<int>>(sink));

        Assert.Same(error, await Assert.ThrowsAsync<IOException>(() => TestPipelineRunner.RunAsync(definition, 4, limit.Token)));
        Assert.Equal(2, sink.Attempts);
    }

    [Fact]
    public async Task RunAsync_CancellationDuringBlockedWriteJoinsTheRun()
    {
        using var limit = new CancellationTokenSource(Deadline);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        await using var source = new ControlledSource<int>(1);
        await using var sink = new BlockingSink<int>();
        var definition = PipelineDefinitionBuilder.From(new("blocked"), PipelineComponent.Borrowed<IPipelineSource<int>>(source))
            .To(PipelineComponent.Borrowed<IPipelineSink<int>>(sink));
        var run = TestPipelineRunner.RunAsync(definition, 2, cancel.Token);
        await source.WriteAsync(42, limit.Token);
        Assert.Equal(42, (await sink.FirstWrite.WaitAsync(limit.Token)).Payload);
        Assert.False(run.IsCompleted);

        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(limit.Token));
        Assert.True(run.IsCanceled);
        Assert.True(source.TryComplete());
    }

    [Fact]
    public async Task RunAsync_RejectsInvalidInputsBeforeActivation()
    {
        var activated = 0;
        var definition = PipelineDefinitionBuilder.From(new("test"),
            PipelineComponent.RuntimeOwned<IPipelineSource<int>>((_, _) =>
            {
                activated++;
                return ValueTask.FromResult(PipelineSource.FromAsyncEnumerable(Array.Empty<int>().ToAsyncEnumerable()));
            })).Build();
        await Assert.ThrowsAsync<ArgumentNullException>(() => TestPipelineRunner.RunAsync<int, int>(null!, 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => TestPipelineRunner.RunAsync(definition, -1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TestPipelineRunner.RunAsync(definition, 1, new(true)));
        Assert.Equal(0, activated);
    }

    private static PipelineDefinitionBuilder<int> From(IEnumerable<int> items) =>
        PipelineDefinitionBuilder.From(new("test"), PipelineComponent.RuntimeOwned<IPipelineSource<int>>(
            (_, _) => ValueTask.FromResult(PipelineSource.FromAsyncEnumerable(items.ToAsyncEnumerable()))));

    private sealed class Classifier : IPipelineTransformer<int, int>
    {
        public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public ValueTask<StageResult<int>> TransformAsync(ProcessingEnvelope<int> envelope, CancellationToken ct = default) =>
            ValueTask.FromResult(envelope.Payload switch
            {
                > 0 => StageResult<int>.Success(envelope.Payload),
                0 => StageResult<int>.Filtered(),
                _ => StageResult<int>.Failure(new SmartPipeError("rejected", ErrorType.Permanent))
            });
    }
}
