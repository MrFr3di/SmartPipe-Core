using Microsoft.Extensions.Time.Testing;
using SmartPipe.Core;

namespace SmartPipe.Core.Tests.Resilience;

[Trait("Category", "CorrectnessRegression")]
public sealed class CircuitBreakerPermitTests
{
    private static readonly TimeSpan BreakDuration = TimeSpan.FromSeconds(1);

    [Theory]
    [InlineData(CircuitBreakerSamplingMode.Exact)]
    [InlineData(CircuitBreakerSamplingMode.Bucketed)]
    [Trait("Category", "ConcurrencyRegression")]
    public void SuccessfulProbe_CannotUndoReentrantIsolation(CircuitBreakerSamplingMode mode)
    {
        var time = new CallbackTime();
        var breaker = new CircuitBreaker(new CircuitBreakerOptions
        {
            MinimumThroughput = 1,
            MaxHalfOpenRequests = 1,
            SamplingMode = mode,
            BreakDuration = BreakDuration,
        }, time);
        Open(breaker);
        time.Now = BreakDuration.Ticks;
        using var probe = breaker.AcquirePermit();
        Assert.True(probe.IsAllowed);
        time.NextRead = breaker.Isolate;
        probe.RecordSuccess();
        Assert.Equal(CircuitState.Isolated, breaker.State);
        Assert.False(breaker.AcquirePermit().IsAllowed);
    }

    [Theory]
    [InlineData(CircuitBreakerSamplingMode.Exact)]
    [InlineData(CircuitBreakerSamplingMode.Bucketed)]
    [Trait("Category", "ConcurrencyRegression")]
    public void ReentrantReset_DiscardsProbeSampleAndTrend(CircuitBreakerSamplingMode mode)
    {
        var time = new CallbackTime();
        var breaker = new CircuitBreaker(new CircuitBreakerOptions
        {
            MinimumThroughput = 1,
            SamplingMode = mode,
            BreakDuration = BreakDuration,
        }, time);
        Open(breaker);
        time.Now = BreakDuration.Ticks;
        using var probe = breaker.AcquirePermit();
        time.NextRead = breaker.Reset;
        probe.RecordFailure();
        Assert.Equal(CircuitState.Closed, breaker.State);
        Assert.Equal(0, breaker.GetCurrentFailureRatio());
        Assert.Equal(0d, breaker.GetMetrics()["cb_ewma_failure_rate"]);
    }

    [Fact]
    [Trait("Category", "ConcurrencyRegression")]
    public void DisposeDuringReport_ReleasesSlotOnlyAfterOutcomeIsRecorded()
    {
        var time = new CallbackTime();
        var breaker = new CircuitBreaker(new CircuitBreakerOptions
        {
            MinimumThroughput = 1,
            BreakDuration = BreakDuration,
            MaxHalfOpenRequests = 2,
        }, time);
        Open(breaker);
        time.Now = BreakDuration.Ticks;
        using var held = breaker.AcquirePermit();
        using var probe = breaker.AcquirePermit();
        time.NextRead = () =>
        {
            probe.Dispose();
            Assert.False(breaker.AcquirePermit().IsAllowed);
        };
        probe.RecordSuccess();
        using var replacement = breaker.AcquirePermit();
        Assert.True(replacement.IsAllowed);
        Assert.False(breaker.AcquirePermit().IsAllowed);
    }

    [Fact]
    [Trait("Category", "ConcurrencyRegression")]
    public void RacingTransition_UsesRemainingProbeCapacity()
    {
        var time = new CallbackTime();
        var breaker = new CircuitBreaker(new CircuitBreakerOptions
        {
            MinimumThroughput = 1,
            MaxHalfOpenRequests = 2,
            BreakDuration = BreakDuration,
        }, time);
        Open(breaker);
        time.Now = BreakDuration.Ticks;
        CircuitBreakerPermit first = default;
        // Interleave a competing acquisition between the open snapshot and the time check.
        time.NextRead = () => first = breaker.AcquirePermit();
        using var second = breaker.AcquirePermit();
        using var winner = first;
        Assert.True(winner.IsAllowed);
        Assert.True(second.IsAllowed);
        Assert.False(breaker.AcquirePermit().IsAllowed);
    }

    private sealed class CallbackTime : TimeProvider
    {
        public long Now;
        public Action? NextRead;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            Interlocked.Exchange(ref NextRead, null)?.Invoke();
            return Now;
        }
    }

    [Theory]
    [InlineData(CircuitBreakerSamplingMode.Exact)]
    [InlineData(CircuitBreakerSamplingMode.Bucketed)]
    public void MinimumThroughput_CountsActualAttemptsAndChecksSuccess(CircuitBreakerSamplingMode mode)
    {
        var breaker = new CircuitBreaker(new CircuitBreakerOptions
        {
            SamplingMode = mode,
            MinimumThroughput = 10,
            FailureRatio = 0.5,
        }, new FakeTimeProvider());
        for (var i = 0; i < 9; i++)
        {
            using var permit = breaker.AcquirePermit();
            Assert.True(permit.IsAllowed);
            permit.RecordFailure();
            Assert.Equal(CircuitState.Closed, breaker.State);
        }

        using var success = breaker.AcquirePermit();
        success.RecordSuccess();
        Assert.Equal(0.9, breaker.GetCurrentFailureRatio());
        Assert.Equal(CircuitState.Open, breaker.State);
    }

    [Fact]
    public void CopiedHalfOpenPermit_RecordsOnlyOneSuccess()
    {
        var breaker = OpenBreaker(out var time);
        time.Advance(BreakDuration);
        using var first = breaker.AcquirePermit();
        Assert.True(first.IsAllowed);

        first.RecordSuccess();
        var copy = first;
        copy.RecordSuccess();
        Assert.Equal(CircuitState.HalfOpen, breaker.State);

        using var second = breaker.AcquirePermit();
        Assert.True(second.IsAllowed);
        second.RecordSuccess();
        Assert.Equal(CircuitState.Closed, breaker.State);
    }

    [Fact]
    public void HalfOpenPermit_IgnoresFailureAfterRecordingSuccess()
    {
        var breaker = OpenBreaker(out var time);
        time.Advance(BreakDuration);
        using var permit = breaker.AcquirePermit();
        Assert.True(permit.IsAllowed);

        permit.RecordSuccess();
        var ratio = breaker.GetCurrentFailureRatio();
        permit.RecordFailure();

        Assert.Equal(CircuitState.HalfOpen, breaker.State);
        Assert.Equal(ratio, breaker.GetCurrentFailureRatio());
    }

    [Fact]
    public void HalfOpenPermit_IgnoresSuccessAndDuplicateFailureAfterRecordingFailure()
    {
        var breaker = OpenBreaker(out var time);
        time.Advance(BreakDuration);
        using var permit = breaker.AcquirePermit();
        Assert.True(permit.IsAllowed);

        permit.RecordFailure();
        var initial = breaker.GetMetrics();
        permit.RecordFailure();
        permit.RecordSuccess();

        Assert.Equal(CircuitState.Open, breaker.State);
        Assert.Equal(initial["cb_failure_ratio"], breaker.GetCurrentFailureRatio());
        Assert.Equal(initial["cb_ewma_failure_rate"], breaker.GetMetrics()["cb_ewma_failure_rate"]);
    }

    [Fact]
    public void ClosedAdmission_DoesNotAllocateAPermitLease()
    {
        var breaker = CreateBreaker(new FakeTimeProvider());
        AcquireAndRelease(breaker);

        var before = GC.GetAllocatedBytesForCurrentThread();
        AcquireAndRelease(breaker);
        var after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, after - before);

        static void AcquireAndRelease(CircuitBreaker breaker)
        {
            for (var index = 0; index < 512; index++)
            {
                using var permit = breaker.AcquirePermit();
                if (!permit.IsAllowed)
                    throw new InvalidOperationException("Closed circuit unexpectedly denied an attempt.");
            }
        }
    }

    [Fact]
    public void HalfOpenPermit_IgnoresReportsAfterDisposalAndReleasesCapacity()
    {
        var breaker = OpenBreaker(out var time, maxHalfOpenRequests: 1);
        time.Advance(BreakDuration);
        var permit = breaker.AcquirePermit();
        Assert.True(permit.IsAllowed);
        Assert.False(breaker.AcquirePermit().IsAllowed);

        permit.Dispose();
        var copy = permit;
        copy.RecordSuccess();
        copy.RecordFailure();

        Assert.Equal(CircuitState.HalfOpen, breaker.State);
        using var replacement = breaker.AcquirePermit();
        Assert.True(replacement.IsAllowed);
    }

    [Fact]
    [Trait("Category", "ConcurrencyRegression")]
    public async Task ConcurrentOutcomeAndDispose_RecordsAtMostOneVoteAndReleasesCapacity()
    {
        var breaker = OpenBreaker(out var time);
        time.Advance(BreakDuration);
        var permit = breaker.AcquirePermit();
        Assert.True(permit.IsAllowed);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reporter = Task.Run(async () =>
        {
            await start.Task;
            permit.RecordSuccess();
            permit.RecordSuccess();
        });
        var disposer = Task.Run(async () =>
        {
            await start.Task;
            permit.Dispose();
        });

        start.SetResult();
        await Task.WhenAll(reporter, disposer).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(CircuitState.HalfOpen, breaker.State);
        using var first = breaker.AcquirePermit();
        using var second = breaker.AcquirePermit();
        using var third = breaker.AcquirePermit();
        Assert.True(first.IsAllowed && second.IsAllowed && third.IsAllowed);
    }

    [Fact]
    public void LateClosedFailure_DoesNotReopenHalfOpenGeneration()
    {
        var time = new FakeTimeProvider();
        var breaker = CreateBreaker(time);
        using var late = breaker.AcquirePermit();
        Open(breaker);
        time.Advance(BreakDuration);
        using var probe = breaker.AcquirePermit();
        Assert.True(probe.IsAllowed);

        late.RecordFailure();

        Assert.Equal(CircuitState.HalfOpen, breaker.State);
    }

    [Fact]
    public void StaleHalfOpenPermit_DoesNotSampleAfterReset()
    {
        var breaker = OpenBreaker(out var time);
        time.Advance(BreakDuration);
        using var permit = breaker.AcquirePermit();
        Assert.True(permit.IsAllowed);

        breaker.Reset();
        permit.RecordFailure();

        Assert.Equal(CircuitState.Closed, breaker.State);
        Assert.Equal(0, breaker.GetCurrentFailureRatio());
    }

    [Fact]
    public void ClosedOutcomeAfterReset_StillContributesToSampling()
    {
        var breaker = CreateBreaker(new FakeTimeProvider(), minimumThroughput: 2);
        using var pending = breaker.AcquirePermit();
        Assert.True(pending.IsAllowed);

        breaker.Reset();
        pending.RecordSuccess();
        Open(breaker);

        Assert.Equal(0.5, breaker.GetCurrentFailureRatio());
    }

    [Fact]
    public void DefaultAndDeniedPermits_RejectOutcomeReports()
    {
        var breaker = CreateBreaker(new FakeTimeProvider());
        breaker.Isolate();
        using var denied = breaker.AcquirePermit();
        using var empty = default(CircuitBreakerPermit);
        Assert.False(denied.IsAllowed);
        Assert.False(empty.IsAllowed);

        denied.RecordFailure();
        denied.RecordSuccess();
        empty.RecordFailure();
        empty.RecordSuccess();

        Assert.Equal(CircuitState.Isolated, breaker.State);
        Assert.Equal(0, breaker.GetCurrentFailureRatio());
    }

    private static CircuitBreaker OpenBreaker(out FakeTimeProvider time, int maxHalfOpenRequests = 3)
    {
        time = new FakeTimeProvider();
        var breaker = CreateBreaker(time, maxHalfOpenRequests: maxHalfOpenRequests);
        Open(breaker);
        return breaker;
    }

    private static CircuitBreaker CreateBreaker(FakeTimeProvider time, int minimumThroughput = 1, int maxHalfOpenRequests = 3) =>
        new(new CircuitBreakerOptions
        {
            FailureRatio = 0.5,
            MinimumThroughput = minimumThroughput,
            BreakDuration = BreakDuration,
            MaxHalfOpenRequests = maxHalfOpenRequests,
        }, time);

    private static void Open(CircuitBreaker breaker)
    {
        using var trigger = breaker.AcquirePermit();
        Assert.True(trigger.IsAllowed);
        trigger.RecordFailure();
        Assert.Equal(CircuitState.Open, breaker.State);
    }
}
