using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using SmartPipe.Core;
using static SmartPipe.Core.Tests.Engine.RetryAdmissionRegressionTests;

namespace SmartPipe.Core.Tests.Engine;

[Trait("Category", "CorrectnessRegression")]
[Trait("Category", "ConcurrencyRegression")]
public sealed class ResilienceAdmissionQualificationTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Attempt = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Stage = TimeSpan.FromMinutes(1);

    [Theory]
    [InlineData(CircuitBreakerSamplingMode.Exact, false)]
    [InlineData(CircuitBreakerSamplingMode.Bucketed, false)]
    [InlineData(CircuitBreakerSamplingMode.Exact, true)]
    [InlineData(CircuitBreakerSamplingMode.Bucketed, true)]
    public async Task R01_BreakerOpensDuringBackoff_OnlyAdmittedProbeCommits(CircuitBreakerSamplingMode mode, bool atBoundary)
    {
        await using var scenario = new Scenario(mode, threshold: 2, recover: true);
        await scenario.WaitForRetry();
        // Open either at delay start or one tick later. The same retry then
        // arrives exactly at the break deadline or one tick before it.
        var offset = atBoundary ? TimeSpan.Zero : TimeSpan.FromTicks(1);
        scenario.Clock.Advance(offset);
        using var concurrent = scenario.Breaker.AcquirePermit();
        Assert.True(concurrent.IsAllowed);
        concurrent.RecordFailure();
        Assert.Equal(CircuitState.Open, scenario.Breaker.State);
        scenario.Clock.Advance(Delay - offset);
        await scenario.Run.Completion.WaitAsync(Limit);

        Assert.True(scenario.Run.Outputs.TryRead(out var result));
        Assert.Equal(atBoundary, result.Result.IsSuccess);
        if (atBoundary)
        {
            Assert.Empty(scenario.Events.OfType<CircuitBreakerRejectedEvent>());
            Assert.Single(scenario.Events.OfType<CircuitBreakerClosedEvent>());
            Assert.Empty(scenario.Events.OfType<RetryExhaustedEvent>());
            Assert.Equal(CircuitState.Closed, scenario.Breaker.State);
            scenario.Verify(starts: 2, retries: 1, samples: 3, failures: 2);
        }
        else
        {
            Assert.Single(scenario.Events.OfType<CircuitBreakerRejectedEvent>());
            Assert.Single(scenario.Events.OfType<RetryExhaustedEvent>());
            Assert.Equal("CircuitBreaker", result.Result.Error?.Category);
            Assert.Equal(CircuitState.Open, scenario.Breaker.State);
            scenario.Verify(starts: 1, retries: 0, samples: 2, failures: 2);
        }
    }

    [Theory]
    [InlineData(CircuitBreakerSamplingMode.Exact)]
    [InlineData(CircuitBreakerSamplingMode.Bucketed)]
    public async Task R02_CallerCancelsRetryWaitingForTimedSlot(CircuitBreakerSamplingMode mode)
    {
        using var stop = new CancellationTokenSource();
        await using var scenario = new Scenario(mode, ct: stop.Token);
        await scenario.WaitForRetry();
        using (var holder = await scenario.Timed.AcquireAsync(null, stop.Token))
        {
            Assert.NotNull(holder);
            scenario.Clock.Advance(Delay);
            await scenario.Clock.WaitForTimerAsync(Stage - Delay);
            Assert.False(scenario.Budget.TryReserve(out _));
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scenario.Run.Completion.WaitAsync(Limit));
            Assert.Equal(PipelineRunState.Cancelled, scenario.Run.State);
            Assert.Equal(0, scenario.Slots);
        }
        scenario.Verify(1, 0, 1, 1);
    }

    [Theory]
    [InlineData(CircuitBreakerSamplingMode.Exact)]
    [InlineData(CircuitBreakerSamplingMode.Bucketed)]
    public async Task R03_HalfOpenTimeout_ReopensOnceDespiteLateSuccess(CircuitBreakerSamplingMode mode)
    {
        await using var scenario = new Scenario(mode, threshold: 1, prime: true, detach: true);
        await scenario.Clock.WaitForTimerAsync(Attempt);
        Assert.Equal(CircuitState.HalfOpen, scenario.Breaker.State);
        Assert.False(scenario.Breaker.AcquirePermit().IsAllowed);
        scenario.Clock.Advance(Attempt);
        var output = await scenario.Run.Outputs.ReadAsync().AsTask().WaitAsync(Limit);
        Assert.False(output.Result.IsSuccess);
        Assert.Equal(CircuitState.Open, scenario.Breaker.State);
        Assert.Equal(0, scenario.Slots);
        scenario.Release.TrySetResult();
        await scenario.Run.Completion.WaitAsync(Limit);
        Assert.Single(scenario.Events.OfType<CircuitBreakerOpenedEvent>());
        Assert.Empty(scenario.Events.OfType<RetryScheduledEvent>());
        scenario.Verify(1, 0, 2, 2);

        scenario.Clock.Advance(Delay);
        using var next = scenario.Breaker.AcquirePermit();
        Assert.True(next.IsAllowed);
        Assert.False(scenario.Breaker.AcquirePermit().IsAllowed);
        next.RecordSuccess();
        Assert.Equal(CircuitState.Closed, scenario.Breaker.State);
    }

    [Theory]
    [InlineData(CircuitBreakerSamplingMode.Exact)]
    [InlineData(CircuitBreakerSamplingMode.Bucketed)]
    public async Task R04_DetachedAttempt_HoldsSlotUntilObservedBeforeRetry(CircuitBreakerSamplingMode mode)
    {
        await using var scenario = new Scenario(mode, detach: true);
        await scenario.Clock.WaitForTimerAsync(Attempt);
        scenario.Clock.Advance(Attempt);
        await scenario.WaitForRetry();
        scenario.Clock.Advance(Delay);
        await scenario.Clock.WaitForTimerAsync(Stage - Attempt - Delay);
        Assert.Equal(0, scenario.Slots);
        Assert.False(scenario.Budget.TryReserve(out _));
        Assert.Single(scenario.Events.OfType<StageStartedEvent>());
        Assert.Empty(scenario.Events.OfType<RetryAttemptedEvent>());
        Assert.Equal(new CircuitWindowStatistics(1, 1), scenario.Statistics);
        scenario.Release.TrySetResult();
        await scenario.Run.Completion.WaitAsync(Limit);
        Assert.True(scenario.Run.Outputs.TryRead(out var output));
        Assert.True(output.Result.IsSuccess);
        Assert.False(scenario.Run.Outputs.TryRead(out _));
        scenario.Verify(2, 1, 2, 1);
    }

    [Theory]
    [InlineData(CircuitBreakerSamplingMode.Exact)]
    [InlineData(CircuitBreakerSamplingMode.Bucketed)]
    public async Task R04_DetachedAttempt_RejectRefundsRetryWithoutSecondSample(CircuitBreakerSamplingMode mode)
    {
        await using var scenario = new Scenario(mode, detach: true, admission: TimedAttemptAdmissionMode.Reject);
        await scenario.Clock.WaitForTimerAsync(Attempt);
        scenario.Clock.Advance(Attempt);
        await scenario.WaitForRetry();
        scenario.Clock.Advance(Delay);
        var output = await scenario.Run.Outputs.ReadAsync().AsTask().WaitAsync(Limit);
        Assert.Equal("TimedAttemptAdmission", output.Result.Error?.Category);
        Assert.Equal(0, scenario.Slots);
        Assert.False(scenario.Run.Completion.IsCompleted);
        scenario.Release.TrySetResult();
        await scenario.Run.Completion.WaitAsync(Limit);
        Assert.Empty(scenario.Events.OfType<RetryExhaustedEvent>());
        Assert.Single(scenario.Events.OfType<RetryScheduledEvent>());
        scenario.Verify(1, 0, 1, 1);
    }

    [Theory]
    [InlineData(CircuitBreakerSamplingMode.Exact)]
    [InlineData(CircuitBreakerSamplingMode.Bucketed)]
    public async Task R05_BudgetDenial_ExhaustsOnceWithLastAttemptError(CircuitBreakerSamplingMode mode)
    {
        await using var scenario = new Scenario(mode, permanent: FailureAction.Skip);
        await scenario.WaitForRetry();
        scenario.Clock.Advance(Delay);
        await scenario.Run.Completion.WaitAsync(Limit);
        var exhausted = Assert.Single(scenario.Events.OfType<RetryExhaustedEvent>());
        Assert.Equal(scenario.LastError, exhausted.Error);
        Assert.Equal(1, exhausted.Attempt);
        Assert.Single(scenario.Events.OfType<RetryScheduledEvent>());
        Assert.True(scenario.Run.Outputs.TryRead(out var output));
        Assert.Equal(scenario.LastError, output.Result.Error);
        Assert.False(scenario.Run.Outputs.TryRead(out _));
        scenario.Verify(2, 1, 2, 2);
    }

    [Theory]
    [InlineData(CircuitBreakerSamplingMode.Exact, false)]
    [InlineData(CircuitBreakerSamplingMode.Bucketed, false)]
    [InlineData(CircuitBreakerSamplingMode.Exact, true)]
    [InlineData(CircuitBreakerSamplingMode.Bucketed, true)]
    public async Task R06_R07_AbortOrSourceFault_RefundsTwoSleepingRetries(CircuitBreakerSamplingMode mode, bool fault)
    {
        var source = new FaultSource();
        await using var scenario = new Scenario(mode, source: fault ? source : new Source(2), capacity: 2);
        await scenario.WaitForRetry(2);
        Assert.Equal(1, scenario.Slots);
        if (fault)
        {
            source.Fail.SetResult();
            var error = await Assert.ThrowsAsync<IOException>(() => scenario.Run.Completion.WaitAsync(Limit));
            Assert.Same(source.Failure, error);
            Assert.Equal(PipelineRunState.Faulted, scenario.Run.State);
        }
        else
        {
            await scenario.Run.AbortAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scenario.Run.Completion.WaitAsync(Limit));
            Assert.Equal(PipelineRunState.Aborted, scenario.Run.State);
        }
        scenario.Clock.Advance(Stage);
        Assert.Empty(scenario.Events.OfType<RetryExhaustedEvent>());
        Assert.False(scenario.Run.Outputs.TryRead(out _));
        scenario.Verify(2, 0, 2, 2);
    }

    [Theory]
    [InlineData(CircuitBreakerSamplingMode.Exact, false)]
    [InlineData(CircuitBreakerSamplingMode.Bucketed, false)]
    [InlineData(CircuitBreakerSamplingMode.Exact, true)]
    [InlineData(CircuitBreakerSamplingMode.Bucketed, true)]
    public async Task R08_BlockedOutput_HoldsAdaptiveLeaseUntilWriteOrShutdown(CircuitBreakerSamplingMode mode, bool abort)
    {
        var channel = new FullOutput();
        await using var scenario = new Scenario(mode, output: channel);
        await scenario.WaitForRetry();
        scenario.Clock.Advance(Delay);
        await channel.Pending.WaitAsync(Limit);
        Assert.Equal(1, scenario.InFlight);
        Assert.Equal(3, scenario.Executor.CurrentAdaptiveConcurrency);
        Assert.Equal(1, scenario.Slots);
        Assert.Single(scenario.Events.OfType<RetryExhaustedEvent>());
        if (abort)
        {
            await scenario.Run.AbortAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scenario.Run.Completion.WaitAsync(Limit));
        }
        else
        {
            Assert.True(channel.Reader.TryRead(out var seed));
            Assert.True(seed.Result.IsSuccess);
            await scenario.Run.Completion.WaitAsync(Limit);
            Assert.True(channel.Reader.TryRead(out var result));
            Assert.Equal(scenario.LastError, result.Result.Error);
        }
        Assert.Equal(abort ? 3 : 2, scenario.Executor.CurrentAdaptiveConcurrency);
        Assert.Equal((0L, 0L), scenario.AdaptiveSamples);
        Assert.Equal(0, scenario.InFlight);
        scenario.Verify(2, 1, 2, 2);
    }

    [Theory]
    [InlineData(CircuitBreakerSamplingMode.Exact, false)]
    [InlineData(CircuitBreakerSamplingMode.Bucketed, false)]
    [InlineData(CircuitBreakerSamplingMode.Exact, true)]
    [InlineData(CircuitBreakerSamplingMode.Bucketed, true)]
    public async Task R08_OneAdaptiveSamplePerEnvelopeDespiteTwoBreakerOutcomes(CircuitBreakerSamplingMode mode, bool recover)
    {
        var channel = new FullOutput();
        await using var scenario = new Scenario(mode, output: channel, recover: recover, accumulate: true);
        await scenario.WaitForRetry();
        scenario.Clock.Advance(Delay);
        await channel.Pending.WaitAsync(Limit);
        Assert.Equal((0L, 0L), scenario.AdaptiveSamples);
        Assert.Equal(1, scenario.InFlight);
        Assert.True(channel.Reader.TryRead(out _));
        await scenario.Run.Completion.WaitAsync(Limit);
        Assert.True(channel.Reader.TryRead(out var output));
        Assert.Equal(recover, output.Result.IsSuccess);
        Assert.Equal((1L, recover ? 0L : 1L), scenario.AdaptiveSamples);
        Assert.Equal(0, scenario.InFlight);
        scenario.Verify(2, 1, 2, recover ? 1 : 2);
    }

    private sealed class FullOutput : Channel<PipelineOutput<int>>
    {
        public Task Pending { get; }

        public FullOutput()
        {
            var inner = Channel.CreateBounded<PipelineOutput<int>>(1);
            var seed = ProcessingEnvelope<int>.Create(-1);
            Assert.True(inner.Writer.TryWrite(new PipelineOutput<int>(seed, PipelineResult<int>.Success(-1, seed.TraceId))));
            var writer = new TypedPipelineOwnershipRegressionTests.PendingWriteObserver(inner.Writer);
            Reader = inner.Reader;
            Writer = writer;
            Pending = writer.PendingWrite.Task;
        }
    }

    private sealed class FaultSource : IPipelineSource<int>
    {
        public TaskCompletionSource Fail { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IOException Failure { get; } = new("source failed during retry delay");
        public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public async IAsyncEnumerable<ProcessingEnvelope<int>> ReadEnvelopesAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return ProcessingEnvelope<int>.Create(0);
            yield return ProcessingEnvelope<int>.Create(1);
            await Fail.Task.WaitAsync(ct);
            throw Failure;
        }
    }

    private sealed class Scenario : IAsyncDisposable
    {
        private readonly Events _observer = new();
        private readonly Transformer _transformer;
        private readonly int _capacity;
        private int _callbacks;
        public AdmissionTestTimeProvider Clock { get; } = new();
        public TypedPipelineExecutor<int, int> Executor { get; }
        public PipelineRun<int> Run { get; }
        public CircuitBreaker Breaker { get; }
        public RunRetryBudget Budget { get; }
        public TimedAttemptAdmissionLimiter Timed { get; }
        public IEnumerable<PipelineEvent> Events => _observer.Recorded;
        public TaskCompletionSource Release => _transformer.Release;
        public SmartPipeError LastError => _transformer.LastError;

        // Test-only inspection of run-owned resources. A ratio alone cannot
        // distinguish one failure from two, or a spent token from a leaked lease.
        private static T Field<T>(object instance, string name) =>
            (T)instance.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(instance)!;

        public int Slots => Field<SemaphoreSlim>(Timed, "_slots").CurrentCount;
        public CircuitWindowStatistics Statistics => Field<ICircuitBreakerSamplingWindow>(Breaker, "_samplingWindow").GetStatistics();
        private AdaptiveParallelismRuntimeState Adaptive => Field<AdaptiveParallelismRuntimeState>(Executor, "_adaptiveParallelism");
        public (long Processed, long Failed) AdaptiveSamples =>
            (Field<long>(Adaptive, "_intervalProcessed"), Field<long>(Adaptive, "_intervalFailed"));
        public int InFlight => Field<AdaptiveConcurrencyLimiter>(Adaptive, "_limiter").InFlight;

        public Scenario(CircuitBreakerSamplingMode mode, int threshold = 100, bool prime = false,
            bool detach = false, CancellationToken ct = default, IPipelineSource<int>? source = null,
            int capacity = 1, FullOutput? output = null, bool recover = false, bool accumulate = false,
            TimedAttemptAdmissionMode admission = TimedAttemptAdmissionMode.Wait,
            FailureAction permanent = FailureAction.EmitFailureResult)
        {
            _capacity = capacity;
            _transformer = new Transformer(detach, recover);
            var stage = new TypedPipelineStage<int, int>(_transformer, 0, new StageFailureOptions
            {
                CircuitBreaker = new CircuitBreakerPolicy
                {
                    EvaluationMode = CircuitBreakerEvaluationMode.FailureRatio,
                    FailureRatio = 1,
                    MinimumThroughput = threshold,
                    SamplingMode = mode,
                    SamplingDuration = TimeSpan.FromMinutes(5),
                    BreakDuration = Delay,
                    MaxHalfOpenRequests = 1,
                },
                Timeout = new TimeoutPolicy
                {
                    AttemptTimeout = Attempt,
                    StageTimeout = Stage,
                    RetryMode = TimeoutRetryMode.DetachAndRetryIdempotent,
                    LateAttemptFinalizationTimeout = Timeout.InfiniteTimeSpan,
                },
                Retry = new RetryPolicy(3, Delay, onRetry: (_, _, _) => Interlocked.Increment(ref _callbacks)),
                OnRetryExhausted = FailureAction.EmitFailureResult,
                OnPermanentFailure = permanent,
            });
            var graph = new ActivatedPipelineGraph<int, int>
            {
                Source = source ?? new Source(1),
                Stages = [stage],
                Observers = [new PipelineObserverRegistration(_observer, ObserverReliability.Reliable)],
                Lifetime = new PipelineActivationLedger(),
            };
            var options = new PipelineRuntimeOptions
            {
                Clock = new TimeProviderPipelineClock(Clock),
                MaxConcurrency = 4,
                RetryBudget = new RetryBudgetOptions(capacity, 0),
                TimedAttemptAdmission = new TimedAttemptAdmissionOptions(1, admission),
                OutputPolicy = PipelineOutputPolicy.EmitAll,
                AdaptiveParallelism = new AdaptiveParallelismOptions
                {
                    Enabled = output is not null,
                    MinConcurrency = 1,
                    InitialConcurrency = 3,
                    MaxConcurrency = 4,
                    TargetLatency = TimeSpan.FromSeconds(10),
                    EvaluationInterval = accumulate ? Stage : TimeSpan.FromTicks(1),
                    AdjustmentCooldown = TimeSpan.FromTicks(1),
                    MinimumFailureSamples = 1,
                    MinSmoothingFactor = 1,
                },
            };
            Executor = new TypedPipelineExecutor<int, int>(new PipelineKey("admission"), Guid.NewGuid(), graph,
                options, LineageMode.Off, false, output ?? Channel.CreateBounded<PipelineOutput<int>>(4), ct,
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            Breaker = Assert.Single(Field<Dictionary<string, CircuitBreaker>>(Executor, "_breakers").Values);
            Budget = Field<RunRetryBudget>(Field<StageExecutor>(Executor, "_stageExecutor"), "_retryBudget");
            Timed = Field<TimedAttemptAdmissionLimiter>(Executor, "_timedAdmission");
            if (prime)
            {
                using var permit = Breaker.AcquirePermit();
                permit.RecordFailure();
                Clock.Advance(Delay);
            }
            Run = Executor.Start();
        }

        public async Task WaitForRetry(int count = 1)
        {
            for (var i = 0; i < count; i++) await Clock.WaitForTimerAsync(Delay);
            Assert.Equal(count, Events.OfType<RetryScheduledEvent>().Count());
            Assert.Equal(count, Field<int>(Budget, "_reserved"));
            Assert.False(Budget.TryReserve(out _));
        }

        public void Verify(int starts, int retries, int samples, int failures)
        {
            Assert.Equal(starts, _transformer.Calls);
            Assert.Equal(starts, Events.OfType<StageStartedEvent>().Count());
            Assert.Equal(retries, Events.OfType<RetryAttemptedEvent>().Count());
            Assert.Equal(retries, Run.Metrics.ItemsRetried);
            Assert.Equal(retries, Events.OfType<StageStartedEvent>().Count(e => e.Attempt == 1));
            Assert.Equal(retries, _callbacks);
            Assert.Equal(new CircuitWindowStatistics(samples, failures), Statistics);
            Assert.Equal(1, Slots);
            Assert.Equal(0, Field<int>(Budget, "_reserved"));
            var available = new List<RetryBudgetLease>();
            for (var i = 0; i < _capacity - retries; i++)
            {
                Assert.True(Budget.TryReserve(out var lease));
                available.Add(lease!);
            }
            Assert.False(Budget.TryReserve(out _));
            foreach (var lease in available) lease.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            Release.TrySetResult();
            await Executor.DisposeAsync().AsTask().WaitAsync(Limit);
        }
    }

    private sealed class Transformer(bool detach, bool recover) : IPipelineTransformer<int, int>
    {
        public int Calls;
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SmartPipeError LastError { get; } = new("last attempt", ErrorType.Transient);
        public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public async ValueTask<StageResult<int>> TransformAsync(ProcessingEnvelope<int> envelope, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            if (detach || (recover && envelope.Attempt > 0))
            {
                if (envelope.Attempt == 0) await Release.Task;
                return StageResult<int>.Success(envelope.Payload);
            }
            return StageResult<int>.Failure(envelope.Attempt == 0
                ? new SmartPipeError("first attempt", ErrorType.Transient) : LastError);
        }
    }
}
