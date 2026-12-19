using SmartPipe.Core;

namespace SmartPipe.Core.Tests.Resilience;

[Trait("Category", "CorrectnessRegression")]
public sealed class CircuitQualificationTests
{
    private sealed class Clock : TimeProvider, IClock, ICircuitBreakerTimeSource
    {
        internal long Now;
        internal Action? OnRead;
        internal Action? OnElapsed;
        internal int Comparisons;
        public DateTime UtcNow { get; set; } = DateTime.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => UtcNow;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp()
        {
            Interlocked.Exchange(ref OnRead, null)?.Invoke();
            return Now;
        }

        TimeSpan ICircuitBreakerTimeSource.GetElapsedTime(long start, long end)
        {
            Comparisons++;
            Interlocked.Exchange(ref OnElapsed, null)?.Invoke();
            return TimeSpan.FromTicks(end - start);
        }
    }

    [Theory]
    [InlineData(CircuitBreakerSamplingMode.Exact)]
    [InlineData(CircuitBreakerSamplingMode.Bucketed)]
    public async Task CancelledProbe_ReturnsCapacityWithoutVoting(CircuitBreakerSamplingMode mode)
    {
        var clock = new Clock();
        var breaker = new CircuitBreaker(new CircuitBreakerOptions
        {
            MinimumThroughput = 1,
            MaxHalfOpenRequests = 1,
            BreakDuration = TimeSpan.FromTicks(5),
            SamplingMode = mode,
        }, clock);
        using var trigger = breaker.AcquirePermit();
        trigger.RecordFailure();
        clock.Now = 4;
        Assert.False(breaker.AcquirePermit().IsAllowed);
        clock.Now++;
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task AttemptAsync()
        {
            using var permit = breaker.AcquirePermit();
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellation.Token);
            permit.RecordSuccess();
        }

        var task = AttemptAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(breaker.AcquirePermit().IsAllowed);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(CircuitState.HalfOpen, breaker.State);
        Assert.Equal(1, breaker.GetCurrentFailureRatio());
        using var replacement = breaker.AcquirePermit();
        Assert.True(replacement.IsAllowed);
        replacement.RecordSuccess();
        Assert.Equal(CircuitState.Closed, breaker.State);
        Assert.Equal(0.5, breaker.GetCurrentFailureRatio());
    }

    [Fact]
    public void LegacyRollback_PreservesArrivalOrderWhenOnlyAnExpiredPrefixCanBeRemoved()
    {
        var clock = new Clock();
        var window = new ExactCircuitBreakerSamplingWindow(TimeSpan.FromTicks(10),
            new ClockCircuitBreakerTimeSource(clock));
        foreach (var offset in new[] { 0, 1, 10, 2 })
        {
            clock.UtcNow = DateTime.UnixEpoch.AddTicks(offset);
            window.AddSample(offset != 2);
        }
        // The last arrival would expire before the still-live sample at tick 10.
        clock.UtcNow = DateTime.UnixEpoch.AddTicks(13);
        Assert.Equal(new CircuitWindowStatistics(2, 1), window.ExpireAndGetStatistics());
        clock.UtcNow = DateTime.UnixEpoch.AddTicks(21);
        Assert.Equal(default, window.ExpireAndGetStatistics());
    }

    [Fact]
    public void Exact_WrappedRingGrowsAndExpiresAcrossThePhysicalBoundary()
    {
        var clock = new Clock();
        var window = new ExactCircuitBreakerSamplingWindow(TimeSpan.FromTicks(3), clock);
        for (var i = 0; i < 10; i++)
        {
            clock.Now = i;
            window.AddSample(i % 2 == 0);
        }
        // The live suffix is 6, 7, 8, 9. Grow while the head is in the middle.
        Assert.Equal(new CircuitWindowStatistics(5, 3), window.AddSample(false));
        clock.Now = 12;
        Assert.Equal(new CircuitWindowStatistics(2, 2), window.ExpireAndGetStatistics());
        clock.Now++;
        Assert.Equal(default, window.ExpireAndGetStatistics());
    }

    [Theory]
    [InlineData(CircuitBreakerSamplingMode.Exact)]
    [InlineData(CircuitBreakerSamplingMode.Bucketed)]
    public void ResetDuringElapsedRead_CannotExpireReplacementSamples(CircuitBreakerSamplingMode mode)
    {
        var clock = new Clock();
        ICircuitBreakerSamplingWindow window = mode == CircuitBreakerSamplingMode.Exact
            ? new ExactCircuitBreakerSamplingWindow(TimeSpan.FromTicks(10), clock)
            : new BucketedCircuitBreakerSamplingWindow(TimeSpan.FromTicks(10), 2, clock);
        window.AddSample(true);
        clock.Now = 100;
        clock.OnElapsed = () =>
        {
            window.Reset();
            window.AddSample(false);
        };
        Assert.Equal(new CircuitWindowStatistics(1, 1), window.ExpireAndGetStatistics());
        clock.Now++;
        Assert.Equal(new CircuitWindowStatistics(2, 1), window.AddSample(true));
    }

    [Theory]
    [InlineData(2, 101)]
    [InlineData(7, 97)]
    [InlineData(64, 4096)]
    [InlineData(4096, 31)]
    public void EachOperationMatchesIndependentHistories(int count, int duration)
    {
        var clock = new Clock();
        var span = TimeSpan.FromTicks(duration);
        var exact = new ExactCircuitBreakerSamplingWindow(span, clock);
        var bucketed = new BucketedCircuitBreakerSamplingWindow(span, count, clock);
        var samples = new List<(long Timestamp, bool Success)>();
        // Absolute end (exclusive) -> outcomes. No circular slots or production expiry cursor.
        var buckets = new Dictionary<long, List<bool>>();
        long? origin = null;
        var width = (long)decimal.Ceiling((decimal)duration / count);
        var random = new Random(23102);
        for (var i = 0; i < 10_000; i++)
        {
            if (i % 997 == 0)
            {
                exact.Reset();
                bucketed.Reset();
                samples.Clear();
                buckets.Clear();
                origin = null;
                Assert.Equal(default, exact.GetStatistics());
                Assert.Equal(default, bucketed.GetStatistics());
                continue;
            }

            clock.Now += random.Next(32) switch
            {
                0 => duration,
                1 => duration + 1,
                2 => width - 1,
                3 => width,
                4 => i % 2 == 0 ? 0 : duration * 5000L,
                _ => i % 2,
            };
            origin ??= clock.Now;
            var cutoff = clock.Now - duration;
            samples.RemoveAll(sample => sample.Timestamp < cutoff);
            foreach (var end in buckets.Keys.Where(end => end <= cutoff).ToArray())
                buckets.Remove(end);

            var read = random.Next(5) == 0;
            var success = random.Next(3) != 0;
            if (!read)
            {
                samples.Add((clock.Now, success));
                var end = origin.Value + ((clock.Now - origin.Value) / width + 1) * width;
                if (!buckets.TryGetValue(end, out var outcomes))
                    buckets[end] = outcomes = [];
                outcomes.Add(success);
            }
            var expectedExact = new CircuitWindowStatistics(samples.Count, samples.Count(x => !x.Success));
            var expectedBucketed = new CircuitWindowStatistics(
                buckets.Values.Sum(group => group.Count), buckets.Values.Sum(group => group.Count(x => !x)));
            Assert.Equal(expectedExact, read ? exact.ExpireAndGetStatistics() : exact.AddSample(success));
            Assert.Equal(expectedBucketed, read ? bucketed.ExpireAndGetStatistics() : bucketed.AddSample(success));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReentrantReset_DoesNotAnchorTheNextBucketWindow(bool write)
    {
        var clock = new Clock();
        var window = new BucketedCircuitBreakerSamplingWindow(TimeSpan.FromTicks(10), 2, clock);
        window.AddSample(true);
        clock.Now = 5;
        clock.OnRead = window.Reset;
        Assert.Equal(default, write ? window.AddSample(true) : window.ExpireAndGetStatistics());
        clock.Now = 6;
        window.AddSample(false); // New origin. Bucket [6, 11) overlaps the window at 20.
        clock.Now = 20;
        Assert.Equal(new CircuitWindowStatistics(1, 1), window.ExpireAndGetStatistics());
        clock.Now++;
        Assert.Equal(default, window.ExpireAndGetStatistics());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Exact_ReentrantCleanupWithoutResetKeepsIncomingOutcome(bool duringTimestamp)
    {
        var clock = new Clock();
        var window = new ExactCircuitBreakerSamplingWindow(TimeSpan.FromTicks(10), clock);
        window.AddSample(true);
        clock.Now = 11;
        void Observe() => window.ExpireAndGetStatistics();
        if (duringTimestamp) clock.OnRead = Observe;
        else clock.OnElapsed = Observe;
        Assert.Equal(new CircuitWindowStatistics(1, 1), window.AddSample(false));
        Assert.Equal(new CircuitWindowStatistics(1, 1), window.GetStatistics());
    }

    [Fact]
    public void Exact_BulkExpiryKeepsFreshSuffixAndReleasesPeakStorageAfterIdle()
    {
        var clock = new Clock();
        var window = new ExactCircuitBreakerSamplingWindow(TimeSpan.FromTicks(100_000), clock);
        for (var i = 0; i < 65_536; i++)
        {
            clock.Now++;
            window.AddSample(i % 3 == 0);
        }
        var peak = window.RetainedStorageBytes;
        clock.Now = 150_000;
        clock.Comparisons = 0;
        var actual = window.ExpireAndGetStatistics();
        Assert.Equal(15_537, actual.Total);
        Assert.Equal(Enumerable.Range(50_000, 15_537).Count(n => (n - 1) % 3 != 0), actual.Failures);
        Assert.InRange(clock.Comparisons, 1, 32);
        clock.Now += 200_000;
        clock.Comparisons = 0;
        Assert.Equal(default, window.ExpireAndGetStatistics());
        Assert.InRange(clock.Comparisons, 1, 4);
        Assert.True(window.RetainedStorageBytes < peak);
    }

    [Fact]
    public void ClockAdapters_OnlyLegacyUsesUtcForBreakAndExpiry()
    {
        var time = new Clock();
        var span = TimeSpan.FromSeconds(1);
        var legacy = new CircuitBreaker(1, span, 1, span, 1, clock: time);
        var monotonic = new CircuitBreaker(new CircuitBreakerOptions
        {
            SamplingDuration = span,
            MinimumThroughput = 1,
            BreakDuration = span,
        }, time);
        foreach (var breaker in new[] { legacy, monotonic })
        {
            using var trigger = breaker.AcquirePermit();
            trigger.RecordFailure();
        }
        time.UtcNow -= span;
        time.Now = span.Ticks + 1;
        Assert.False(legacy.AcquirePermit().IsAllowed);
        Assert.Equal(1, legacy.GetCurrentFailureRatio());
        using var probe = monotonic.AcquirePermit();
        Assert.True(probe.IsAllowed);
        Assert.Equal(0, monotonic.GetCurrentFailureRatio());
        time.UtcNow += span + span;
        using var delayed = legacy.AcquirePermit();
        Assert.True(delayed.IsAllowed);
        Assert.Equal(1, legacy.GetCurrentFailureRatio());
        time.UtcNow = time.UtcNow.AddTicks(1);
        Assert.Equal(0, legacy.GetCurrentFailureRatio());
    }

    [Theory]
    [InlineData(CircuitBreakerSamplingMode.Exact)]
    [InlineData(CircuitBreakerSamplingMode.Bucketed)]
    [Trait("Category", "ConcurrencyRegression")]
    public async Task ProbeRace_OneCloseAndNoCapacityLeakAcrossGenerations(CircuitBreakerSamplingMode mode)
    {
        var clock = new Clock();
        var breaker = new CircuitBreaker(new CircuitBreakerOptions
        {
            MinimumThroughput = 1,
            MaxHalfOpenRequests = 4,
            BreakDuration = TimeSpan.FromTicks(1),
            SamplingMode = mode,
        }, clock);
        for (var round = 0; round < 32; round++)
        {
            breaker.Reset();
            using var trigger = breaker.AcquirePermit();
            trigger.RecordFailure();
            clock.Now++;
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = Enumerable.Range(0, 32).Select(async _ =>
            {
                await start.Task;
                return breaker.AcquirePermit();
            }).ToArray();
            start.SetResult();
            var probes = (await Task.WhenAll(calls)).Where(p => p.IsAllowed).ToArray();
            Assert.Equal(4, probes.Length);
            Assert.False(breaker.AcquirePermit().IsAllowed);
            probes[0].Dispose(); // Cancel before reporting, then refill exactly one slot.
            probes[0].RecordFailure();
            using var replacement = breaker.AcquirePermit();
            Assert.True(replacement.IsAllowed);
            Assert.False(breaker.AcquirePermit().IsAllowed);

            var report = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var votes = probes.Skip(1).Select(async permit =>
            {
                using (permit)
                {
                    await report.Task;
                    return permit.RecordOutcome(true);
                }
            }).ToArray();
            report.SetResult();
            Assert.Single(await Task.WhenAll(votes), result => result == CircuitBreakerTransition.Closed);
            replacement.RecordFailure();
            Assert.Equal(CircuitState.Closed, breaker.State);
            Assert.Equal(0.25, breaker.GetCurrentFailureRatio());
        }
    }

    [Theory]
    [InlineData(CircuitBreakerSamplingMode.Exact)]
    [InlineData(CircuitBreakerSamplingMode.Bucketed)]
    public void IsolationInvalidatesProbesButLateClosedOutcomeStillCounts(CircuitBreakerSamplingMode mode)
    {
        var clock = new Clock();
        var breaker = new CircuitBreaker(new CircuitBreakerOptions
        {
            MinimumThroughput = 1,
            MaxHalfOpenRequests = 1,
            BreakDuration = TimeSpan.FromTicks(1),
            SamplingMode = mode,
        }, clock);
        using var pending = breaker.AcquirePermit();
        using var late = breaker.AcquirePermit();
        using var trigger = breaker.AcquirePermit();
        trigger.RecordFailure();
        clock.Now++;
        using var probe = breaker.AcquirePermit();
        breaker.Isolate();
        probe.RecordSuccess();
        Assert.Equal(1, breaker.GetCurrentFailureRatio());
        late.RecordSuccess();
        Assert.Equal(0.5, breaker.GetCurrentFailureRatio());
        Assert.Equal(CircuitState.Isolated, breaker.State);
        breaker.Reset();
        pending.RecordFailure();
        Assert.Equal(CircuitState.Open, breaker.State);
        clock.Now++;
        using var current = breaker.AcquirePermit();
        probe.Dispose();
        Assert.False(breaker.AcquirePermit().IsAllowed);
        current.RecordSuccess();
        Assert.Equal(CircuitState.Closed, breaker.State);
    }
}
