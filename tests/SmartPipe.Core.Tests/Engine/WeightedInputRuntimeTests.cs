using System.Runtime.CompilerServices;
using System.Threading.Channels;
using SmartPipe.Core;

namespace SmartPipe.Core.Tests.Engine;

public sealed class WeightedInputRuntimeTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(1, BoundedChannelFullMode.Wait, false)]
    [InlineData(2, BoundedChannelFullMode.DropWrite, false)]
    [InlineData(2, BoundedChannelFullMode.DropOldest, false)]
    [InlineData(2, BoundedChannelFullMode.DropNewest, false)]
    [InlineData(2, BoundedChannelFullMode.Wait, true)]
    public void UnsupportedOptionsAreRejected(int workers, BoundedChannelFullMode mode, bool adaptive)
    {
        var options = new PipelineRuntimeOptions
        {
            MaxConcurrency = workers,
            InputFullMode = mode,
            AdaptiveParallelism = new AdaptiveParallelismOptions { Enabled = adaptive, MaxConcurrency = 2 },
            InputWeightBudget = new InputWeightBudget<int>(6, static _ => 3),
        };
        Assert.Throws<InvalidOperationException>(() => PipelineRuntimeOptionsSnapshot.Create(options));
    }

    [Fact]
    public void InvalidConfigurationAndMismatchedInputTypeAreRejectedBeforeActivation()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new InputWeightBudget<int>(0, static _ => 1));
        Assert.Throws<ArgumentNullException>(() => new InputWeightBudget<int>(1, null!));

        var factoryCalls = 0;
        var builder = PipelineDefinitionBuilder.From(new PipelineKey("weighted-invalid"),
                PipelineComponent.RuntimeOwned<IPipelineSource<int>>((_, _) =>
                {
                    factoryCalls++;
                    return ValueTask.FromResult<IPipelineSource<int>>(new ProbeSource(1));
                }))
            .WithRuntimeOptions(new PipelineRuntimeOptions
            {
                MaxConcurrency = 2,
                InputWeightBudget = new InputWeightBudget<string>(6, static _ => 3),
            });
        Assert.Throws<InvalidOperationException>(() => builder.Build());
        Assert.Equal(0, factoryCalls);
    }

    [Theory]
    [InlineData(16, 6, 5, 2)]
    [InlineData(1, 100, 4, 1)]
    public async Task CountAndWeightIndependentlyBoundInputAndEstimatorRunsOnce(int capacity, long budget, int offered, int queued)
    {
        var source = new ProbeSource(20);
        var stage = new GateTransformer();
        var probe = new EstimatorProbe(20, offered);
        var definition = CreateDefinition(source, stage, Options(probe.Estimate, capacity, budget));
        await using var run = await definition.StartAsync().WaitAsync(Watchdog);

        await Task.WhenAll(stage.BothEntered.Task, probe.PressureReached.Task).WaitAsync(Watchdog);
        Assert.Equal(offered, source.Emitted);
        Assert.Equal(queued, run.Metrics.InputQueueDepth);

        stage.Release.TrySetResult();
        await run.Completion.WaitAsync(Watchdog);
        var values = await ReadSuccessesAsync(run);
        Assert.Equal(Enumerable.Range(1, 20), values.Order());
        Assert.All(probe.Calls.Skip(1), calls => Assert.Equal(1, calls));
        Assert.Equal(20L, run.Metrics.ItemsProcessed);
        Assert.Equal(0L, run.Metrics.ItemsDropped);
        Assert.Equal(0, run.Metrics.InputQueueDepth);
        Assert.Equal(1, source.DisposeCount);
        Assert.Equal(1, stage.DisposeCount);
        Assert.Equal(PipelineRunState.Completed, run.State);
    }

    [Fact]
    public async Task GracefulDrainCancelsPendingAdmissionAndCompletesAcceptedIdentities()
    {
        var source = new ProbeSource(20);
        var stage = new GateTransformer();
        var probe = new EstimatorProbe(20, 5);
        var definition = CreateDefinition(source, stage, Options(probe.Estimate));
        await using var run = await definition.StartAsync().WaitAsync(Watchdog);
        await Task.WhenAll(stage.BothEntered.Task, probe.PressureReached.Task).WaitAsync(Watchdog);

        var drain = run.TryDrainAsync(Watchdog).AsTask();
        await source.EnumerationFinished.Task.WaitAsync(Watchdog);
        Assert.False(run.Completion.IsCompleted);
        stage.Release.TrySetResult();
        var result = await drain.WaitAsync(Watchdog);
        await run.Completion.WaitAsync(Watchdog);
        Assert.Equal(PipelineDrainStatus.Completed, result.Status);
        Assert.Equal(new[] { 1, 2, 3, 4 }, (await ReadSuccessesAsync(run)).Order());
        Assert.Equal(5, source.Emitted);
        Assert.Equal(5, probe.Calls.Sum());
        Assert.Equal(4L, run.Metrics.ItemsProcessed);
        Assert.Equal(0L, run.Metrics.ItemsDropped);
        Assert.Equal(0, run.Metrics.InputQueueDepth);
        Assert.Equal(1, source.DisposeCount);
        Assert.Equal(1, stage.DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelOrAbortWhileWeightBlockedJoinsWorkersAndDisposesOnce(bool abort)
    {
        var source = new ProbeSource(20);
        var stage = new GateTransformer();
        var probe = new EstimatorProbe(20, 5);
        var definition = CreateDefinition(source, stage, Options(probe.Estimate));
        await using var run = await definition.StartAsync().WaitAsync(Watchdog);
        await Task.WhenAll(stage.BothEntered.Task, probe.PressureReached.Task).WaitAsync(Watchdog);

        if (abort)
            await run.AbortAsync();
        else
            await run.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.Completion.WaitAsync(Watchdog));
        Assert.Equal(abort ? PipelineRunState.Aborted : PipelineRunState.Cancelled, run.State);
        Assert.Equal(0, stage.Active);
        Assert.Equal(0L, run.Metrics.ItemsProcessed);
        Assert.Equal(0, run.Metrics.InputQueueDepth);
        Assert.Equal(1, source.DisposeCount);
        Assert.Equal(1, stage.DisposeCount);
    }

    [Fact]
    public async Task WorkerFaultUnblocksWeightWaitAndDoesNotLeaveLiveWork()
    {
        var source = new ProbeSource(20);
        var stage = new GateTransformer(fault: true);
        var probe = new EstimatorProbe(20, 5);
        var definition = CreateDefinition(source, stage, Options(probe.Estimate),
            new StageFailureOptions { OnPermanentFailure = FailureAction.FaultPipeline });
        await using var run = await definition.StartAsync().WaitAsync(Watchdog);
        await Task.WhenAll(stage.BothEntered.Task, probe.PressureReached.Task).WaitAsync(Watchdog);
        stage.Release.TrySetResult();

        var error = await Record.ExceptionAsync(() => run.Completion.WaitAsync(Watchdog));
        Assert.NotNull(error);
        Assert.IsNotType<TimeoutException>(error);
        Assert.Equal(PipelineRunState.Faulted, run.State);
        Assert.Equal(0, stage.Active);
        Assert.Equal(0, run.Metrics.InputQueueDepth);
        Assert.Equal(1, source.DisposeCount);
        Assert.Equal(1, stage.DisposeCount);
    }

    [Fact]
    public async Task StopPipelineDrainsPreviouslyAcceptedItemsWithoutAdmittingPendingItem()
    {
        var source = new ProbeSource(20);
        var stage = new GateTransformer(fault: true);
        var probe = new EstimatorProbe(20, 5);
        var definition = CreateDefinition(source, stage, Options(probe.Estimate),
            new StageFailureOptions { OnPermanentFailure = FailureAction.StopPipeline });
        await using var run = await definition.StartAsync().WaitAsync(Watchdog);
        await Task.WhenAll(stage.BothEntered.Task, probe.PressureReached.Task).WaitAsync(Watchdog);
        stage.Release.TrySetResult();

        await run.Completion.WaitAsync(Watchdog);
        Assert.Equal(PipelineRunState.Completed, run.State);
        Assert.Equal(5, source.Emitted);
        Assert.Equal(4, stage.Entered);
        Assert.Equal(0, stage.Active);
        Assert.Equal(0, run.Metrics.InputQueueDepth);
        Assert.Equal(1, source.DisposeCount);
        Assert.Equal(1, stage.DisposeCount);
    }

    [Fact]
    public async Task SourceFaultAfterAcceptedWritesCancelsWorkersAndPreservesPrimaryError()
    {
        var source = new ProbeSource(4, failAfterRead: true);
        var stage = new GateTransformer();
        var definition = CreateDefinition(source, stage, Options(static _ => 3));
        await using var run = await definition.StartAsync().WaitAsync(Watchdog);

        var error = await Record.ExceptionAsync(() => run.Completion.WaitAsync(Watchdog));
        Assert.NotNull(error);
        Assert.Contains("weighted source fault", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(PipelineRunState.Faulted, run.State);
        Assert.Equal(4, source.Emitted);
        Assert.Equal(0, stage.Active);
        Assert.Equal(0, run.Metrics.InputQueueDepth);
        Assert.Equal(1, source.DisposeCount);
        Assert.Equal(1, stage.DisposeCount);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(7L)]
    public async Task InvalidWeightFaultsRunWithoutStartingRejectedItem(long weight)
    {
        var source = new ProbeSource(1);
        var stage = new GateTransformer();
        var estimateCalls = 0;
        var definition = CreateDefinition(source, stage, Options(_ =>
        {
            Interlocked.Increment(ref estimateCalls);
            return weight;
        }));
        await using var run = await definition.StartAsync().WaitAsync(Watchdog);

        var error = await Record.ExceptionAsync(() => run.Completion.WaitAsync(Watchdog));
        Assert.NotNull(error);
        Assert.Contains("Weight must be positive", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(PipelineRunState.Faulted, run.State);
        Assert.Equal(1, estimateCalls);
        Assert.Equal(0, stage.Entered);
        Assert.Equal(0, run.Metrics.InputQueueDepth);
        Assert.Equal(1, source.DisposeCount);
        Assert.Equal(1, stage.DisposeCount);
    }

    [Fact]
    public async Task EstimatorExceptionFaultsAndCleansUpSource()
    {
        var source = new ProbeSource(1);
        var stage = new GateTransformer();
        var definition = CreateDefinition(source, stage, Options(static _ => throw new InvalidOperationException("estimator failed")));
        await using var run = await definition.StartAsync().WaitAsync(Watchdog);
        var error = await Record.ExceptionAsync(() => run.Completion.WaitAsync(Watchdog));
        Assert.NotNull(error);
        Assert.Contains("estimator failed", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(PipelineRunState.Faulted, run.State);
        Assert.Equal(0, stage.Entered);
        Assert.Equal(1, source.DisposeCount);
        Assert.Equal(1, stage.DisposeCount);
    }

    [Fact]
    public async Task ReusableDefinitionCreatesSeparateQueueForEachConcurrentRun()
    {
        var calls = 0;
        var definition = PipelineDefinitionBuilder.From(new PipelineKey("weighted-reuse"),
                PipelineComponent.RuntimeOwned<IPipelineSource<int>>((_, _) =>
                    ValueTask.FromResult<IPipelineSource<int>>(new ProbeSource(20))))
            .WithRuntimeOptions(Options(_ =>
            {
                Interlocked.Increment(ref calls);
                return 3;
            }))
            .Build();

        Assert.True(definition.IsReusable);
        var runs = await Task.WhenAll(definition.StartAsync(), definition.StartAsync()).WaitAsync(Watchdog);
        await using var first = runs[0];
        await using var second = runs[1];
        await Task.WhenAll(first.Completion, second.Completion).WaitAsync(Watchdog);
        Assert.Equal(Enumerable.Range(1, 20), (await ReadSuccessesAsync(first)).Order());
        Assert.Equal(Enumerable.Range(1, 20), (await ReadSuccessesAsync(second)).Order());
        Assert.Equal(40, calls);
        Assert.NotEqual(first.RunId, second.RunId);
        Assert.Equal(0, first.Metrics.InputQueueDepth);
        Assert.Equal(0, second.Metrics.InputQueueDepth);
    }

    [Fact]
    public async Task RetryDoesNotReestimateInputWeight()
    {
        var source = new ProbeSource(20);
        var probe = new EstimatorProbe(20, 20);
        var attempts = 0;
        var definition = PipelineDefinitionBuilder.From(new PipelineKey("weighted-retry"),
                PipelineComponent.RuntimeOwned<IPipelineSource<int>>((_, _) =>
                    ValueTask.FromResult<IPipelineSource<int>>(source)))
            .WithRuntimeOptions(Options(probe.Estimate))
            .Transform(new PipelineStageKey("retry"),
                PipelineComponent.RuntimeOwned<IPipelineTransformer<int, int>>((_, _) =>
                    ValueTask.FromResult<IPipelineTransformer<int, int>>(new RetryTransformer(() => Interlocked.Increment(ref attempts)))),
                new StageFailureOptions { Retry = new RetryPolicy(1, TimeSpan.FromMilliseconds(1)) })
            .Build();
        await using var run = await definition.StartAsync().WaitAsync(Watchdog);
        await run.Completion.WaitAsync(Watchdog);
        Assert.Equal(Enumerable.Range(1, 20), (await ReadSuccessesAsync(run)).Order());
        Assert.Equal(40, attempts);
        Assert.Equal(20L, run.Metrics.ItemsRetried);
        Assert.All(probe.Calls.Skip(1), count => Assert.Equal(1, count));
    }

    private static PipelineRuntimeOptions Options(Func<int, long> estimate, int capacity = 16, long budget = 6) =>
        new()
        {
            MaxConcurrency = 2,
            InputCapacity = capacity,
            OutputCapacity = 64,
            OutputPolicy = PipelineOutputPolicy.EmitAll,
            InputWeightBudget = new InputWeightBudget<int>(budget, estimate),
        };

    private static PipelineDefinition<int, int> CreateDefinition(
        ProbeSource source, GateTransformer stage, PipelineRuntimeOptions options, StageFailureOptions? failure = null) =>
        PipelineDefinitionBuilder.From(new PipelineKey("weighted-runtime"),
                PipelineComponent.RuntimeOwned<IPipelineSource<int>>((_, _) =>
                    ValueTask.FromResult<IPipelineSource<int>>(source)))
            .WithRuntimeOptions(options)
            .Transform(new PipelineStageKey("stage"),
                PipelineComponent.RuntimeOwned<IPipelineTransformer<int, int>>((_, _) =>
                    ValueTask.FromResult<IPipelineTransformer<int, int>>(stage)), failure)
            .Build();

    private static async Task<int[]> ReadSuccessesAsync(PipelineRun<int> run)
    {
        var results = new List<int>();
        await foreach (var output in run.Outputs.ReadAllAsync())
        {
            Assert.True(output.Result.IsSuccess);
            Assert.NotNull(output.Envelope);
            results.Add(output.Envelope.Payload);
        }
        return results.ToArray();
    }

    private sealed class EstimatorProbe(int count, int threshold)
    {
        private int _calls;
        internal int[] Calls { get; } = new int[count + 1];
        internal TaskCompletionSource PressureReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal long Estimate(int item)
        {
            Interlocked.Increment(ref Calls[item]);
            if (Interlocked.Increment(ref _calls) == threshold)
                PressureReached.TrySetResult();
            return 3;
        }
    }

    private sealed class ProbeSource(int count, bool failAfterRead = false) : IPipelineSource<int>
    {
        internal int Emitted, DisposeCount;
        internal TaskCompletionSource EnumerationFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public async IAsyncEnumerable<ProcessingEnvelope<int>> ReadEnvelopesAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            try
            {
                for (var item = 1; item <= count; item++)
                {
                    ct.ThrowIfCancellationRequested();
                    Interlocked.Increment(ref Emitted);
                    yield return ProcessingEnvelope<int>.Create(item, "weighted-runtime", "run", (ulong)item);
                }
                if (failAfterRead)
                    throw new InvalidOperationException("weighted source fault");
                await Task.CompletedTask.ConfigureAwait(false);
            }
            finally
            {
                EnumerationFinished.TrySetResult();
            }
        }
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref DisposeCount);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class GateTransformer(bool fault = false) : IPipelineTransformer<int, int>
    {
        internal int Entered, Active, DisposeCount;
        internal TaskCompletionSource BothEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public async ValueTask<StageResult<int>> TransformAsync(ProcessingEnvelope<int> envelope, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Active);
            if (Interlocked.Increment(ref Entered) == 2)
                BothEntered.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(ct).ConfigureAwait(false);
                return fault
                    ? StageResult<int>.Failure(new SmartPipeError("weighted worker fault", ErrorType.Permanent))
                    : StageResult<int>.Success(envelope.Payload);
            }
            finally
            {
                Interlocked.Decrement(ref Active);
            }
        }
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref DisposeCount);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RetryTransformer(Action recordAttempt) : IPipelineTransformer<int, int>
    {
        public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask<StageResult<int>> TransformAsync(ProcessingEnvelope<int> envelope, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            recordAttempt();
            return ValueTask.FromResult(envelope.Attempt == 0
                ? StageResult<int>.Failure(new SmartPipeError("retry once", ErrorType.Transient))
                : StageResult<int>.Success(envelope.Payload));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
