using System.Collections.Concurrent;
using System.Reflection;
using FluentAssertions;
using SmartPipe.Core;

namespace SmartPipe.Core.Tests.Resilience;

[Trait("Category", "CorrectnessRegression")]
public class CircuitBreakerTests
{
    [Fact]
    public void CircuitBreaker_OptionsConstructor_ValidatesNull()
    {
        var act = () => new CircuitBreaker((CircuitBreakerOptions)null!, TimeProvider.System);

        act.Should().Throw<ArgumentNullException>().WithParameterName("options");
    }

    [Fact]
    public void CircuitBreaker_OptionsConstructor_ValidatesTimeProviderNull()
    {
        var act = () => new CircuitBreaker(new CircuitBreakerOptions(), null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("timeProvider");
    }

    [Fact]
    public void CircuitBreaker_BareNull_ResolvesToPublishedTimeProviderConstructor()
    {
        var act = () => new CircuitBreaker(null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("timeProvider");
    }

    [Fact]
    public void CircuitBreaker_OptionsDefaults_MatchLegacyDefaults()
    {
        var options = new CircuitBreakerOptions();

        options.FailureRatio.Should().Be(0.5);
        options.SamplingDuration.Should().BeNull();
        options.MinimumThroughput.Should().Be(10);
        options.BreakDuration.Should().BeNull();
        options.MaxHalfOpenRequests.Should().Be(3);
    }

    [Fact]
    public void CircuitBreaker_OptionsConstructor_HasSingleNewPublicShape()
    {
        var overloads = typeof(CircuitBreaker).GetConstructors()
            .Where(constructor => constructor.GetParameters().FirstOrDefault()?.ParameterType == typeof(CircuitBreakerOptions));

        overloads.Should().ContainSingle();
        overloads.Single().GetParameters().Should().HaveCount(2);
    }

    [Fact]
    public void CircuitBreaker_PublishedTimeProviderConstructors_RemainAvailable()
    {
        var parameterTypes = typeof(CircuitBreaker).GetConstructors()
            .Select(constructor => constructor.GetParameters().Select(parameter => parameter.ParameterType).ToArray())
            .ToArray();

        parameterTypes.Any(types => types.SequenceEqual(new[] { typeof(TimeProvider) })).Should().BeTrue();
        parameterTypes.Any(types => types.SequenceEqual(new[] { typeof(TimeProvider), typeof(double) })).Should().BeTrue();
        parameterTypes.Any(types => types.SequenceEqual(new[] { typeof(TimeProvider), typeof(double), typeof(TimeSpan?) })).Should().BeTrue();
        parameterTypes.Any(types => types.SequenceEqual(new[] { typeof(TimeProvider), typeof(double), typeof(TimeSpan?), typeof(int) })).Should().BeTrue();
        parameterTypes.Any(types => types.SequenceEqual(new[] { typeof(TimeProvider), typeof(double), typeof(TimeSpan?), typeof(int), typeof(TimeSpan?) })).Should().BeTrue();
        parameterTypes.Any(types => types.SequenceEqual(new[] { typeof(TimeProvider), typeof(double), typeof(TimeSpan?), typeof(int), typeof(TimeSpan?), typeof(int) })).Should().BeTrue();
    }

    [Fact]
    public void CircuitBreaker_PublishedTimeProviderConstructor_UsesMonotonicElapsedTime()
    {
        var timeProvider = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var breaker = new CircuitBreaker(timeProvider, 0.5, null, 1, TimeSpan.FromSeconds(10), 1);
        breaker.RecordClosedFailure();

        timeProvider.JumpUtc(TimeSpan.FromDays(-1));
        timeProvider.AdvanceTimestamp(TimeSpan.FromSeconds(11));

        breaker.AcquirePermit().IsAllowed.Should().BeTrue();
    }

    [Fact]
    public void CircuitBreaker_DefaultTimeSource_UsesMonotonicTimestamp()
    {
        var breaker = new CircuitBreaker();
        var field = typeof(CircuitBreaker).GetField("_time", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var source = field.GetValue(breaker).Should().BeOfType<TimeProviderCircuitBreakerTimeSource>().Subject;
        var providerField = typeof(TimeProviderCircuitBreakerTimeSource)
            .GetField("_timeProvider", BindingFlags.Instance | BindingFlags.NonPublic)!;

        providerField.GetValue(source).Should().BeSameAs(TimeProvider.System);
    }

    [Fact]
    public void CircuitBreaker_LegacyClockConstructor_RemainsCompatible()
    {
        var clock = new MutableManualClock(new DateTime(2026, 7, 12, 10, 0, 0, DateTimeKind.Utc));
        var breaker = new CircuitBreaker(minimumThroughput: 1, breakDuration: TimeSpan.FromSeconds(10), clock: clock);
        breaker.RecordClosedFailure();

        clock.Advance(TimeSpan.FromSeconds(11));

        breaker.AcquirePermit().IsAllowed.Should().BeTrue();
    }

    [Fact]
    public void CircuitBreaker_SystemUtcJumpBackward_DoesNotExtendBreakDuration()
    {
        var timeProvider = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var breaker = CreateTimeProviderBreaker(timeProvider);
        breaker.RecordClosedFailure();

        timeProvider.JumpUtc(TimeSpan.FromDays(-1));
        timeProvider.AdvanceTimestamp(TimeSpan.FromSeconds(11));

        breaker.AcquirePermit().IsAllowed.Should().BeTrue();
    }

    [Fact]
    public void CircuitBreaker_SystemUtcJumpForward_DoesNotPrematurelyHalfOpen()
    {
        var timeProvider = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var breaker = CreateTimeProviderBreaker(timeProvider);
        breaker.RecordClosedFailure();

        timeProvider.JumpUtc(TimeSpan.FromDays(1));

        breaker.AcquirePermit().IsAllowed.Should().BeFalse();
    }

    private static CircuitBreaker CreateTimeProviderBreaker(TimeProvider timeProvider) =>
        new(new CircuitBreakerOptions
        {
            MinimumThroughput = 1,
            BreakDuration = TimeSpan.FromSeconds(10),
            MaxHalfOpenRequests = 1,
        }, timeProvider);

    [Fact]
    public void InitialState_ShouldBeClosed()
    {
        var cb = new CircuitBreaker();
        cb.State.Should().Be(CircuitState.Closed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-0.1)]
    [InlineData(1.1)]
    [InlineData(double.NaN)]
    public void Constructor_ShouldThrowArgumentOutOfRangeException_WhenFailureRatioIsInvalid(
        double failureRatio)
    {
        var act = () => new CircuitBreaker(failureRatio: failureRatio);

        act.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("failureRatio");
    }

    [Theory]
    [MemberData(nameof(InvalidSamplingDurations))]
    public void Constructor_ShouldThrowArgumentOutOfRangeException_WhenSamplingDurationIsInvalid(
        TimeSpan samplingDuration)
    {
        var act = () => new CircuitBreaker(samplingDuration: samplingDuration);

        act.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("samplingDuration");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_ShouldThrowArgumentOutOfRangeException_WhenMinimumThroughputIsInvalid(
        int minimumThroughput)
    {
        var act = () => new CircuitBreaker(minimumThroughput: minimumThroughput);

        act.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("minimumThroughput");
    }

    [Theory]
    [MemberData(nameof(InvalidBreakDurations))]
    public void Constructor_ShouldThrowArgumentOutOfRangeException_WhenBreakDurationIsInvalid(
        TimeSpan breakDuration)
    {
        var act = () => new CircuitBreaker(breakDuration: breakDuration);

        act.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("breakDuration");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_ShouldThrowArgumentOutOfRangeException_WhenMaxHalfOpenRequestsIsInvalid(
        int maxHalfOpenRequests)
    {
        var act = () => new CircuitBreaker(maxHalfOpenRequests: maxHalfOpenRequests);

        act.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("maxHalfOpenRequests");
    }

    [Fact]
    public void AcquirePermit_WhenClosed_ShouldReturnTrue()
    {
        var cb = new CircuitBreaker();
        using var permit = cb.AcquirePermit();
        permit.IsAllowed.Should().BeTrue();
    }

    [Fact]
    public void BelowMinimumThroughput_ShouldNotOpen()
    {
        var cb = new CircuitBreaker(minimumThroughput: 10, failureRatio: 0.5);
        for (int i = 0; i < 5; i++) cb.RecordClosedFailure();
        cb.State.Should().Be(CircuitState.Closed);
    }

    [Fact]
    public void AboveThreshold_ShouldOpen()
    {
        var cb = new CircuitBreaker(minimumThroughput: 5, failureRatio: 0.5);
        for (int i = 0; i < 5; i++) cb.RecordClosedFailure();
        cb.RecordClosedSuccess();
        cb.State.Should().Be(CircuitState.Open);
    }

    [Fact]
    public void AcquirePermit_WhenHalfOpen_HoldsSlotsUntilDisposed()
    {
        var clock = new MutableManualClock(new DateTime(2026, 6, 22, 10, 0, 0, DateTimeKind.Utc));
        var cb = new CircuitBreaker(failureRatio: 0.5, minimumThroughput: 5, breakDuration: TimeSpan.FromMilliseconds(10), maxHalfOpenRequests: 2, clock: clock);
        for (int i = 0; i < 5; i++) cb.RecordClosedFailure();
        clock.Advance(TimeSpan.FromMilliseconds(15));
        using var first = cb.AcquirePermit();
        first.IsAllowed.Should().BeTrue();
        using var second = cb.AcquirePermit();
        second.IsAllowed.Should().BeTrue();
        cb.AcquirePermit().IsAllowed.Should().BeFalse();

        first.Dispose();
        using var replacement = cb.AcquirePermit();
        replacement.IsAllowed.Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "ConcurrencyRegression")]
    public void CircuitBreaker_HalfOpen_AllowsUpToMaxConcurrentProbes()
    {
        var clock = new MutableManualClock(new DateTime(2026, 6, 22, 10, 0, 0, DateTimeKind.Utc));
        var cb = new CircuitBreaker(
            failureRatio: 0.5,
            minimumThroughput: 5,
            breakDuration: TimeSpan.FromMilliseconds(10),
            maxHalfOpenRequests: 2,
            clock: clock);
        for (var i = 0; i < 5; i++)
            cb.RecordClosedFailure();
        clock.Advance(TimeSpan.FromMilliseconds(15));

        using var first = cb.AcquirePermit();
        first.IsAllowed.Should().BeTrue();
        using var second = cb.AcquirePermit();
        second.IsAllowed.Should().BeTrue();
        cb.AcquirePermit().IsAllowed.Should().BeFalse();
    }

    [Fact]
    public void CircuitBreaker_HalfOpen_ProbeCompletionReleasesSlot()
    {
        var clock = new MutableManualClock(new DateTime(2026, 6, 22, 10, 0, 0, DateTimeKind.Utc));
        var cb = new CircuitBreaker(
            failureRatio: 0.5,
            minimumThroughput: 5,
            breakDuration: TimeSpan.FromMilliseconds(10),
            maxHalfOpenRequests: 1,
            clock: clock);
        for (var i = 0; i < 5; i++)
            cb.RecordClosedFailure();
        clock.Advance(TimeSpan.FromMilliseconds(15));

        using var firstProbe = cb.AcquirePermit();
        firstProbe.IsAllowed.Should().BeTrue();
        cb.AcquirePermit().IsAllowed.Should().BeFalse();

        firstProbe.Dispose();

        using var replacement = cb.AcquirePermit();
        replacement.IsAllowed.Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "ConcurrencyRegression")]
    public void AcquirePermit_StaleHalfOpenPermitAfterReset_ShouldNotAffectClosedState()
    {
        var clock = new MutableManualClock(new DateTime(2026, 6, 22, 10, 0, 0, DateTimeKind.Utc));
        var cb = new CircuitBreaker(
            failureRatio: 0.5,
            minimumThroughput: 1,
            breakDuration: TimeSpan.FromSeconds(10),
            maxHalfOpenRequests: 1,
            clock: clock);

        cb.RecordClosedFailure();
        clock.Advance(TimeSpan.FromSeconds(11));
        var stalePermit = cb.AcquirePermit();
        stalePermit.IsAllowed.Should().BeTrue();
        cb.State.Should().Be(CircuitState.HalfOpen);

        cb.Reset();

        stalePermit.RecordFailure();
        stalePermit.Dispose();

        cb.State.Should().Be(CircuitState.Closed);
        using var closedPermit = cb.AcquirePermit();
        closedPermit.IsAllowed.Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "ConcurrencyRegression")]
    public void AcquirePermit_OldPermitCannotCloseNewHalfOpenGeneration()
    {
        var clock = new MutableManualClock(new DateTime(2026, 6, 22, 10, 0, 0, DateTimeKind.Utc));
        var cb = new CircuitBreaker(
            failureRatio: 0.5,
            minimumThroughput: 1,
            breakDuration: TimeSpan.FromSeconds(10),
            maxHalfOpenRequests: 1,
            clock: clock);

        cb.RecordClosedFailure();
        clock.Advance(TimeSpan.FromSeconds(11));
        var stalePermit = cb.AcquirePermit();
        stalePermit.IsAllowed.Should().BeTrue();

        cb.Reset();
        cb.RecordClosedFailure();
        clock.Advance(TimeSpan.FromSeconds(11));
        var currentPermit = cb.AcquirePermit();
        currentPermit.IsAllowed.Should().BeTrue();
        cb.State.Should().Be(CircuitState.HalfOpen);

        stalePermit.RecordSuccess();

        cb.State.Should().Be(CircuitState.HalfOpen);

        currentPermit.RecordFailure();
        cb.State.Should().Be(CircuitState.Open);

        stalePermit.Dispose();
        currentPermit.Dispose();
    }

    [Fact]
    [Trait("Category", "ConcurrencyRegression")]
    public void CircuitBreakerPermit_CopyDispose_DoesNotReleaseAnotherActiveProbeSlot()
    {
        var clock = new MutableManualClock(new DateTime(2026, 6, 22, 10, 0, 0, DateTimeKind.Utc));
        var cb = new CircuitBreaker(
            failureRatio: 0.5,
            minimumThroughput: 1,
            breakDuration: TimeSpan.FromSeconds(10),
            maxHalfOpenRequests: 2,
            clock: clock);

        cb.RecordClosedFailure();
        cb.State.Should().Be(CircuitState.Open);

        clock.Advance(TimeSpan.FromSeconds(11));

        using var firstProbe = cb.AcquirePermit();
        firstProbe.IsAllowed.Should().BeTrue();
        using var secondProbe = cb.AcquirePermit();
        secondProbe.IsAllowed.Should().BeTrue();
        cb.AcquirePermit().IsAllowed.Should().BeFalse();

        var firstCopy = firstProbe;

        firstProbe.Dispose();
        firstCopy.Dispose();

        using var thirdProbe = cb.AcquirePermit();
        thirdProbe.IsAllowed.Should().BeTrue(
            "disposing the first probe should release exactly one replacement slot");
        cb.AcquirePermit().IsAllowed.Should().BeFalse(
            "disposing a copy of the first probe must not release the second probe's active slot");

        thirdProbe.Dispose();
        secondProbe.Dispose();
    }

    [Fact]
    [Trait("Category", "ConcurrencyRegression")]
    public void CircuitBreakerPermit_DoubleDispose_DoesNotReleaseAnotherActiveProbeSlot()
    {
        var clock = new MutableManualClock(new DateTime(2026, 6, 22, 10, 0, 0, DateTimeKind.Utc));
        var cb = new CircuitBreaker(
            failureRatio: 0.5,
            minimumThroughput: 1,
            breakDuration: TimeSpan.FromSeconds(10),
            maxHalfOpenRequests: 2,
            clock: clock);

        cb.RecordClosedFailure();
        cb.State.Should().Be(CircuitState.Open);

        clock.Advance(TimeSpan.FromSeconds(11));

        using var firstProbe = cb.AcquirePermit();
        firstProbe.IsAllowed.Should().BeTrue();
        using var secondProbe = cb.AcquirePermit();
        secondProbe.IsAllowed.Should().BeTrue();
        cb.AcquirePermit().IsAllowed.Should().BeFalse();

        firstProbe.Dispose();
        firstProbe.Dispose();

        using var thirdProbe = cb.AcquirePermit();
        thirdProbe.IsAllowed.Should().BeTrue(
            "disposing the first probe should release exactly one replacement slot");
        cb.AcquirePermit().IsAllowed.Should().BeFalse(
            "disposing a probe twice must not release another active probe's slot");

        thirdProbe.Dispose();
        secondProbe.Dispose();
    }

    [Fact]
    public void CircuitBreakerPermit_DefaultDispose_IsNoOp()
    {
        var probe = default(CircuitBreakerPermit);

        var act = () => probe.Dispose();

        act.Should().NotThrow();
    }

    [Fact]
    public void CircuitBreaker_HalfOpen_FailureReopensBreaker()
    {
        var clock = new MutableManualClock(new DateTime(2026, 6, 22, 10, 0, 0, DateTimeKind.Utc));
        var cb = new CircuitBreaker(
            failureRatio: 0.5,
            minimumThroughput: 5,
            breakDuration: TimeSpan.FromMilliseconds(10),
            maxHalfOpenRequests: 1,
            clock: clock);
        for (var i = 0; i < 5; i++)
            cb.RecordClosedFailure();
        clock.Advance(TimeSpan.FromMilliseconds(15));

        using var probe = cb.AcquirePermit();
        probe.IsAllowed.Should().BeTrue();
        probe.RecordFailure();
        probe.Dispose();

        cb.State.Should().Be(CircuitState.Open);
        cb.AcquirePermit().IsAllowed.Should().BeFalse();
    }

    [Fact]
    public void CircuitBreaker_HalfOpen_SuccessThresholdClosesBreaker()
    {
        var clock = new MutableManualClock(new DateTime(2026, 6, 22, 10, 0, 0, DateTimeKind.Utc));
        var cb = new CircuitBreaker(failureRatio: 0.5, minimumThroughput: 5, breakDuration: TimeSpan.FromMilliseconds(10), maxHalfOpenRequests: 3, clock: clock);
        for (int i = 0; i < 5; i++) cb.RecordClosedFailure();
        clock.Advance(TimeSpan.FromMilliseconds(15));

        using var firstProbe = cb.AcquirePermit();
        firstProbe.IsAllowed.Should().BeTrue();
        firstProbe.RecordSuccess();
        firstProbe.Dispose();

        using var secondProbe = cb.AcquirePermit();
        secondProbe.IsAllowed.Should().BeTrue();
        secondProbe.RecordSuccess();
        secondProbe.Dispose();

        cb.State.Should().Be(CircuitState.Closed);
    }

    [Fact]
    [Trait("Category", "ConcurrencyRegression")]
    public async Task AcquirePermit_ConcurrentExpiredOpen_AllowsAtMostConfiguredProbes()
    {
        var clock = new MutableManualClock(new DateTime(2026, 6, 22, 10, 0, 0, DateTimeKind.Utc));
        var cb = new CircuitBreaker(
            failureRatio: 0.5,
            samplingDuration: TimeSpan.FromMinutes(1),
            minimumThroughput: 1,
            breakDuration: TimeSpan.FromSeconds(10),
            maxHalfOpenRequests: 2,
            clock: clock);

        cb.RecordClosedFailure();
        cb.State.Should().Be(CircuitState.Open);

        clock.Advance(TimeSpan.FromSeconds(11));

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 64)
            .Select(_ => Task.Run(async () =>
            {
                await gate.Task.ConfigureAwait(false);
                return cb.AcquirePermit();
            }))
            .ToArray();

        gate.SetResult();

        var results = await Task.WhenAll(attempts).WaitAsync(TimeSpan.FromSeconds(5));
        var granted = results.Where(result => result.IsAllowed).ToArray();

        granted.Should().HaveCount(2);
        cb.State.Should().Be(CircuitState.HalfOpen);

        foreach (var result in granted)
            result.Dispose();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [Trait("Category", "ConcurrencyRegression")]
    public async Task AcquirePermit_RacingExpiredOpenTransition_FillsAvailableSlotsExactly(int capacity)
    {
        var clock = new GatedManualClock(new DateTime(2026, 6, 22, 10, 0, 0, DateTimeKind.Utc));
        var cb = new CircuitBreaker(
            failureRatio: 0.5,
            samplingDuration: TimeSpan.FromMinutes(1),
            minimumThroughput: 1,
            breakDuration: TimeSpan.FromSeconds(10),
            maxHalfOpenRequests: capacity,
            clock: clock);

        cb.RecordClosedFailure();
        cb.State.Should().Be(CircuitState.Open);

        clock.Advance(TimeSpan.FromSeconds(11));
        // Each attempt's first clock read is the open-to-half-open transition timestamp.
        clock.GateReadsAfterPassThrough(passThroughReads: 0, gatedReads: 2);

        var firstAttempt = Task.Run(() =>
        {
            return cb.AcquirePermit();
        });
        var secondAttempt = Task.Run(() =>
        {
            return cb.AcquirePermit();
        });

        clock.WaitForGatedReads(2).Should().BeTrue();
        clock.ReleaseNextGatedRead();

        var winner = await Task.WhenAny(firstAttempt, secondAttempt).WaitAsync(TimeSpan.FromSeconds(5));
        var winnerResult = await winner;
        winnerResult.IsAllowed.Should().BeTrue();

        clock.ReleaseNextGatedRead();

        var results = await Task.WhenAll(firstAttempt, secondAttempt).WaitAsync(TimeSpan.FromSeconds(5));

        results.Count(result => result.IsAllowed).Should().Be(capacity);

        foreach (var result in results.Where(result => result.IsAllowed))
            result.Dispose();
    }

    [Fact]
    public void AcquirePermit_WhenBreakDurationHasNotElapsed_ReturnsFalseAndStaysOpen()
    {
        var clock = new MutableManualClock(new DateTime(2026, 6, 22, 10, 0, 0, DateTimeKind.Utc));
        var cb = new CircuitBreaker(
            failureRatio: 0.5,
            minimumThroughput: 1,
            breakDuration: TimeSpan.FromSeconds(10),
            maxHalfOpenRequests: 1,
            clock: clock);

        cb.RecordClosedFailure();
        cb.State.Should().Be(CircuitState.Open);

        clock.Advance(TimeSpan.FromSeconds(9));

        cb.AcquirePermit().IsAllowed.Should().BeFalse();
        cb.State.Should().Be(CircuitState.Open);
    }

    [Fact]
    [Trait("Category", "ConcurrencyRegression")]
    public async Task AcquirePermit_ConcurrentExpiredOpenWithHeldSlots_AllowsAtMostConfiguredHalfOpenRequests()
    {
        var clock = new MutableManualClock(new DateTime(2026, 6, 22, 10, 0, 0, DateTimeKind.Utc));
        var cb = new CircuitBreaker(
            failureRatio: 0.5,
            minimumThroughput: 1,
            breakDuration: TimeSpan.FromSeconds(10),
            maxHalfOpenRequests: 2,
            clock: clock);

        cb.RecordClosedFailure();
        cb.State.Should().Be(CircuitState.Open);

        clock.Advance(TimeSpan.FromSeconds(11));

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 64)
            .Select(_ => Task.Run(async () =>
            {
                await gate.Task.ConfigureAwait(false);
                return cb.AcquirePermit();
            }))
            .ToArray();

        gate.SetResult();

        var results = await Task.WhenAll(attempts).WaitAsync(TimeSpan.FromSeconds(5));

        results.Count(permit => permit.IsAllowed).Should().Be(2);
        foreach (var permit in results)
            permit.Dispose();
        cb.State.Should().Be(CircuitState.HalfOpen);
    }

    [Fact]
    public void AcquirePermit_DoesNotResetCountersAfterHalfOpenInitialized()
    {
        var clock = new MutableManualClock(new DateTime(2026, 6, 22, 10, 0, 0, DateTimeKind.Utc));
        var cb = new CircuitBreaker(
            failureRatio: 0.5,
            minimumThroughput: 1,
            breakDuration: TimeSpan.FromSeconds(10),
            maxHalfOpenRequests: 1,
            clock: clock);

        cb.RecordClosedFailure();
        clock.Advance(TimeSpan.FromSeconds(11));

        using var firstProbe = cb.AcquirePermit();
        firstProbe.IsAllowed.Should().BeTrue();
        cb.AcquirePermit().IsAllowed.Should().BeFalse();

        firstProbe.Dispose();
    }

    [Fact]
    public void Isolate_ShouldBlockAll()
    {
        var cb = new CircuitBreaker();
        cb.Isolate();
        cb.State.Should().Be(CircuitState.Isolated);
        cb.AcquirePermit().IsAllowed.Should().BeFalse();
    }

    [Fact]
    public void Isolate_ShouldRemainAbsorbingUntilReset()
    {
        var clock = new MutableManualClock(new DateTime(2026, 6, 22, 10, 0, 0, DateTimeKind.Utc));
        var cb = new CircuitBreaker(
            minimumThroughput: 1,
            breakDuration: TimeSpan.FromSeconds(1),
            clock: clock);

        cb.RecordClosedFailure();
        cb.State.Should().Be(CircuitState.Open);

        cb.Isolate();
        clock.Advance(TimeSpan.FromSeconds(2));

        cb.AcquirePermit().IsAllowed.Should().BeFalse();
        cb.RecordClosedSuccess();
        cb.RecordClosedFailure();
        cb.State.Should().Be(CircuitState.Isolated);

        cb.Reset();
        cb.State.Should().Be(CircuitState.Closed);
    }

    [Fact]
    public void TimeProviderConstructor_UsesMonotonicElapsedForBreakDuration()
    {
        var timeProvider = new ManualTimeProvider(
            new DateTimeOffset(2026, 6, 22, 10, 0, 0, TimeSpan.Zero));
        var cb = new CircuitBreaker(new CircuitBreakerOptions
        {
            FailureRatio = 0.5,
            MinimumThroughput = 1,
            BreakDuration = TimeSpan.FromSeconds(10),
            MaxHalfOpenRequests = 1,
        }, timeProvider);

        cb.RecordClosedFailure();
        cb.State.Should().Be(CircuitState.Open);

        timeProvider.JumpUtc(TimeSpan.FromMinutes(1));

        cb.AcquirePermit().IsAllowed.Should().BeFalse(
            "wall-clock jumps must not satisfy break duration");
        cb.State.Should().Be(CircuitState.Open);

        timeProvider.AdvanceTimestamp(TimeSpan.FromSeconds(11));

        cb.AcquirePermit().IsAllowed.Should().BeTrue();
        cb.State.Should().Be(CircuitState.HalfOpen);
    }

    [Fact]
    public void TimeProviderConstructor_UsesMonotonicElapsedForSamplingWindow()
    {
        var timeProvider = new ManualTimeProvider(
            new DateTimeOffset(2026, 6, 22, 10, 0, 0, TimeSpan.Zero));
        var cb = new CircuitBreaker(new CircuitBreakerOptions
        {
            FailureRatio = 0.5,
            SamplingDuration = TimeSpan.FromSeconds(10),
            MinimumThroughput = 2,
            BreakDuration = TimeSpan.FromMinutes(1),
            MaxHalfOpenRequests = 1,
        }, timeProvider);

        cb.RecordClosedFailure();
        cb.State.Should().Be(CircuitState.Closed);

        timeProvider.AdvanceTimestamp(TimeSpan.FromSeconds(20));
        timeProvider.JumpUtc(TimeSpan.FromHours(-1));
        cb.RecordClosedSuccess();

        cb.State.Should().Be(CircuitState.Closed);
        cb.GetCurrentFailureRatio().Should().Be(0);
    }

    [Fact]
    public void Reset_ShouldClearAndClose()
    {
        var cb = new CircuitBreaker(minimumThroughput: 5);
        for (int i = 0; i < 5; i++) cb.RecordClosedFailure();
        cb.State.Should().Be(CircuitState.Open);
        cb.Reset();
        cb.State.Should().Be(CircuitState.Closed);
        using var closedPermit = cb.AcquirePermit();
        closedPermit.IsAllowed.Should().BeTrue();
    }

    [Fact]
    public void GetMetrics_ShouldReturnDictionary()
    {
        var cb = new CircuitBreaker();
        var metrics = cb.GetMetrics();
        metrics.Should().ContainKey("cb_state");
        metrics.Should().ContainKey("cb_failure_ratio");
        metrics.Should().ContainKey("cb_ewma_failure_rate");
    }

    [Fact]
    [Trait("Category", "ConcurrencyRegression")]
    public void CircuitBreaker_RatioMode_CleanupWindow_ShouldNotReorderSamples()
    {
        var clock = new ManualClock(DateTime.UnixEpoch);
        var window = new ExactCircuitBreakerSamplingWindow(TimeSpan.FromSeconds(60), new ClockCircuitBreakerTimeSource(clock));
        window.AddSample(true);
        clock.UtcNow = clock.UtcNow.AddSeconds(5);
        window.AddSample(false);
        window.ExpireAndGetStatistics().Should().Be(new CircuitWindowStatistics(2, 1));
        clock.UtcNow = clock.UtcNow.AddSeconds(56);
        window.ExpireAndGetStatistics().Should().Be(new CircuitWindowStatistics(1, 1));
    }

    [Fact]
    public void CircuitBreaker_RatioMode_ShouldRemoveExpiredSamples()
    {
        var clock = new ManualClock(DateTime.UnixEpoch);
        var window = new ExactCircuitBreakerSamplingWindow(TimeSpan.FromSeconds(60), new ClockCircuitBreakerTimeSource(clock));
        window.AddSample(false);
        clock.UtcNow = clock.UtcNow.AddSeconds(115);
        window.AddSample(true);
        clock.UtcNow = clock.UtcNow.AddSeconds(5);
        window.ExpireAndGetStatistics().Should().Be(new CircuitWindowStatistics(1, 0));
    }

    [Fact]
    public void CircuitBreaker_RatioMode_ShouldNotKeepExpiredSamplesBehindNewerItems()
    {
        var clock = new ManualClock(DateTime.UnixEpoch);
        var window = new ExactCircuitBreakerSamplingWindow(TimeSpan.FromSeconds(60), new ClockCircuitBreakerTimeSource(clock));
        window.AddSample(false);
        clock.UtcNow = clock.UtcNow.AddSeconds(60);
        window.AddSample(false);
        clock.UtcNow = clock.UtcNow.AddSeconds(110);
        window.AddSample(true);
        clock.UtcNow = clock.UtcNow.AddSeconds(5);
        window.AddSample(true);
        clock.UtcNow = clock.UtcNow.AddSeconds(5);
        window.ExpireAndGetStatistics().Should().Be(new CircuitWindowStatistics(2, 0));
    }

    [Fact]
    [Trait("Category", "ConcurrencyRegression")]
    public void CircuitBreaker_CleanupWindow_InterleavedExpiredHead_DoesNotRemoveFreshSample()
    {
        var time = new ReentrantCleanupTimeSource(0);
        var window = new ExactCircuitBreakerSamplingWindow(TimeSpan.FromTicks(60), time);
        window.AddSample(false);
        time.Now = 115;
        window.AddSample(true);
        time.Now = 120;
        time.Attach(() => window.ExpireAndGetStatistics());
        window.ExpireAndGetStatistics().Should().Be(new CircuitWindowStatistics(1, 0));
    }

    [Fact]
    [Trait("Category", "ConcurrencyRegression")]
    public async Task StressTest_CleanupWindow_RaceCondition()
    {
        var time = new AdvancingTimeProvider();
        var breaker = new CircuitBreaker(new CircuitBreakerOptions
        {
            FailureRatio = 1,
            MinimumThroughput = int.MaxValue,
            SamplingDuration = TimeSpan.FromTicks(100),
        }, time);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 15).Select(worker => Task.Run(async () =>
        {
            await start.Task;
            for (var index = 0; index < 2000; index++)
            {
                if (worker < 10) { time.Advance(); breaker.RecordClosedFailure(); }
                else breaker.GetCurrentFailureRatio().Should().BeOneOf(0d, 1d);
            }
        })).ToArray();
        start.SetResult();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15));
        time.Advance(101);
        breaker.GetCurrentFailureRatio().Should().Be(0);
    }

    private sealed class AdvancingTimeProvider : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        public void Advance(long ticks = 1) => Interlocked.Add(ref _timestamp, ticks);
    }

    public static IEnumerable<object[]> InvalidSamplingDurations()
    {
        yield return [TimeSpan.Zero];
        yield return [TimeSpan.FromTicks(-1)];
    }

    public static IEnumerable<object[]> InvalidBreakDurations()
    {
        yield return [TimeSpan.Zero];
        yield return [TimeSpan.FromTicks(-1)];
    }

    private sealed class ManualClock : IClock
    {
        public ManualClock(DateTime utcNow)
        {
            UtcNow = utcNow;
        }

        public DateTime UtcNow { get; set; }
    }

    private sealed class MutableManualClock : IClock
    {
        private long _ticks;

        public MutableManualClock(DateTime utcNow)
        {
            _ticks = utcNow.Ticks;
        }

        public DateTime UtcNow => new(Interlocked.Read(ref _ticks), DateTimeKind.Utc);

        public void Advance(TimeSpan duration)
        {
            Interlocked.Add(ref _ticks, duration.Ticks);
        }
    }

    private sealed class GatedManualClock : IClock
    {
        private readonly ConcurrentQueue<TaskCompletionSource> _gatedReads = new();
        private long _ticks;
        private int _arrivedGatedReads;
        private int _arrivedPassThroughReads;
        private int _remainingGatedReads;
        private int _remainingPassThroughReads = -1;
        private int _passThroughReadTarget;
        private TaskCompletionSource _passThroughReadsReleased =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public GatedManualClock(DateTime utcNow)
        {
            _ticks = utcNow.Ticks;
            _passThroughReadsReleased.SetResult();
        }

        public DateTime UtcNow
        {
            get
            {
                if (Interlocked.Decrement(ref _remainingPassThroughReads) >= 0)
                {
                    if (Interlocked.Increment(ref _arrivedPassThroughReads) == Volatile.Read(ref _passThroughReadTarget))
                        _passThroughReadsReleased.SetResult();

                    _passThroughReadsReleased.Task.GetAwaiter().GetResult();
                    return CurrentUtcNow;
                }

                if (Interlocked.Decrement(ref _remainingGatedReads) >= 0)
                {
                    var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _gatedReads.Enqueue(read);
                    Interlocked.Increment(ref _arrivedGatedReads);
                    read.Task.GetAwaiter().GetResult();
                }

                return CurrentUtcNow;
            }
        }

        public void Advance(TimeSpan duration)
        {
            Interlocked.Add(ref _ticks, duration.Ticks);
        }

        public void GateReadsAfterPassThrough(int passThroughReads, int gatedReads)
        {
            _passThroughReadsReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Exchange(ref _passThroughReadTarget, passThroughReads);
            Interlocked.Exchange(ref _arrivedPassThroughReads, 0);
            Interlocked.Exchange(ref _arrivedGatedReads, 0);
            Interlocked.Exchange(ref _remainingPassThroughReads, passThroughReads);
            Interlocked.Exchange(ref _remainingGatedReads, gatedReads);

            if (passThroughReads == 0)
                _passThroughReadsReleased.SetResult();
        }

        public void ReleaseNextGatedRead()
        {
            _gatedReads.TryDequeue(out var read).Should().BeTrue();
            read!.SetResult();
        }

        public bool WaitForGatedReads(int count)
        {
            return SpinWait.SpinUntil(
                () => Volatile.Read(ref _arrivedGatedReads) >= count,
                TimeSpan.FromSeconds(5));
        }

        private DateTime CurrentUtcNow => new(Interlocked.Read(ref _ticks), DateTimeKind.Utc);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _timestamp;
        private DateTimeOffset _utcNow;

        public ManualTimeProvider(DateTimeOffset utcNow)
        {
            _utcNow = utcNow;
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);

        public void JumpUtc(TimeSpan duration)
        {
            _utcNow += duration;
        }

        public void AdvanceTimestamp(TimeSpan duration)
        {
            Interlocked.Add(ref _timestamp, duration.Ticks);
        }
    }

    private sealed class ReentrantCleanupTimeSource(long now) : ICircuitBreakerTimeSource
    {
        private Action? _cleanup;
        private int _reentered;
        public long Now { get; set; } = now;
        public DateTime UtcNow => new(Now, DateTimeKind.Utc);
        public long GetTimestamp() => Now;
        public TimeSpan GetElapsedTime(long startingTimestamp, long endingTimestamp)
        {
            if (_cleanup is not null && Interlocked.Exchange(ref _reentered, 1) == 0) _cleanup();
            return TimeSpan.FromTicks(endingTimestamp - startingTimestamp);
        }
        public void Attach(Action cleanup) => _cleanup = cleanup;
    }
}
