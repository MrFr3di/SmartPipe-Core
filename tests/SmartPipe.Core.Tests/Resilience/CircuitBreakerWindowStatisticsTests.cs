using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using SmartPipe.Core;

namespace SmartPipe.Core.Tests.Resilience;

[Trait("Category", "CorrectnessRegression")]
public sealed class CircuitBreakerWindowStatisticsTests
{
    [Fact]
    public void FailureRatio_TracksExpiryAndResetIncrementally()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 9, 30, 10, 0, 0, TimeSpan.Zero));
        var breaker = new CircuitBreaker(
            new CircuitBreakerOptions
            {
                FailureRatio = 0.9,
                SamplingDuration = TimeSpan.FromSeconds(10),
                MinimumThroughput = 100,
            },
            time);

        breaker.RecordClosedFailure();
        breaker.RecordClosedFailure();
        breaker.RecordClosedSuccess();
        breaker.GetCurrentFailureRatio().Should().BeApproximately(2d / 3d, 1e-9);

        time.Advance(TimeSpan.FromSeconds(11));
        breaker.RecordClosedSuccess();
        breaker.GetCurrentFailureRatio().Should().Be(0);

        breaker.RecordClosedFailure();
        breaker.GetCurrentFailureRatio().Should().Be(0.5);

        breaker.Reset();
        breaker.GetCurrentFailureRatio().Should().Be(0);
        breaker.RecordClosedFailure();
        breaker.GetCurrentFailureRatio().Should().Be(1);
    }

    [Fact]
    public void SlidingWindow_OpensOnlyWhenRatioWithinWindowReachesThreshold()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 9, 30, 10, 0, 0, TimeSpan.Zero));
        var breaker = new CircuitBreaker(
            new CircuitBreakerOptions
            {
                FailureRatio = 0.5,
                SamplingDuration = TimeSpan.FromSeconds(10),
                MinimumThroughput = 6,
            },
            time);

        breaker.RecordClosedFailure();
        breaker.RecordClosedFailure();
        time.Advance(TimeSpan.FromSeconds(11));
        for (var index = 0; index < 4; index++)
            breaker.RecordClosedSuccess();

        breaker.RecordClosedFailure();
        breaker.RecordClosedFailure();
        breaker.State.Should().Be(CircuitState.Closed, "expired failures must no longer count");

        breaker.RecordClosedFailure();
        breaker.State.Should().Be(CircuitState.Closed, "three failures out of seven are below 50%");
        breaker.RecordClosedFailure();
        breaker.State.Should().Be(CircuitState.Open, "four failures out of eight reach 50%");
    }

    [Fact]
    [Trait("Category", "ConcurrencyRegression")]
    public async Task ConcurrentRecords_KeepWindowInTimestampOrder()
    {
        var time = new GatedFirstReadTimeSource(firstTimestamp: 100, laterTimestamp: 200);
        var breaker = new CircuitBreaker(
            failureRatio: 0.9,
            samplingDuration: TimeSpan.FromTicks(1_000),
            minimumThroughput: 100,
            breakDuration: TimeSpan.FromSeconds(30),
            maxHalfOpenRequests: 1,
            time);

        var first = Task.Run(breaker.RecordClosedFailure);
        await time.FirstReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = Task.Run(breaker.RecordClosedSuccess);

        // The later sample cannot be stamped and enqueued ahead of the earlier, still-pending one.
        await Task.Delay(50);
        second.IsCompleted.Should().BeFalse();

        time.ReleaseFirstRead();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

        breaker.GetCurrentFailureRatio().Should().Be(0.5);
        time.Now = 1200;
        breaker.GetCurrentFailureRatio().Should().Be(0, "the earlier failure expires and the later success remains at the inclusive boundary");
    }

    [Fact]
    public void LargeExpiredPrefix_PreservesFreshMixedSamplesAndInclusiveBoundary()
    {
        var time = new FakeTimeProvider();
        var breaker = new CircuitBreaker(new CircuitBreakerOptions
        {
            FailureRatio = 1,
            SamplingDuration = TimeSpan.FromSeconds(30),
            MinimumThroughput = int.MaxValue,
        }, time);
        for (var i = 0; i < 100_000; i++) breaker.RecordClosedSuccess();
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(0, breaker.GetCurrentFailureRatio());
        time.Advance(TimeSpan.FromTicks(1));
        for (var i = 0; i < 11; i++) breaker.RecordClosedFailure();
        for (var i = 0; i < 26; i++) breaker.RecordClosedSuccess();
        Assert.Equal(11d / 37, breaker.GetCurrentFailureRatio(), precision: 12);
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(11d / 37, breaker.GetCurrentFailureRatio(), precision: 12);
        time.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(0, breaker.GetCurrentFailureRatio());
        breaker.Reset();
        Assert.Equal(0, breaker.GetCurrentFailureRatio());
    }

    private sealed class GatedFirstReadTimeSource(long firstTimestamp, long laterTimestamp) : ICircuitBreakerTimeSource
    {
        private readonly ManualResetEventSlim _release = new(false);
        private int _reads;

        public TaskCompletionSource FirstReadStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long Now { get; set; } = laterTimestamp;

        public DateTime UtcNow => new(Now, DateTimeKind.Utc);

        public long GetTimestamp()
        {
            if (Interlocked.Increment(ref _reads) != 1)
                return Now;

            FirstReadStarted.TrySetResult();
            _release.Wait(TimeSpan.FromSeconds(10));
            return firstTimestamp;
        }

        public TimeSpan GetElapsedTime(long startingTimestamp, long endingTimestamp) =>
            TimeSpan.FromTicks(endingTimestamp - startingTimestamp);

        public void ReleaseFirstRead() => _release.Set();
    }
}
