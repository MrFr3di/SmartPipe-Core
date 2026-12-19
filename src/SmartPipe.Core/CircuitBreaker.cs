#nullable enable

using System;
using System.Threading;

namespace SmartPipe.Core;

/// <summary>Circuit breaker state machine states.</summary>
public enum CircuitState
{
    /// <summary>Normal operation, requests pass through.</summary>
    Closed,

    /// <summary>Circuit is open, requests are blocked.</summary>
    Open,

    /// <summary>Testing if the circuit can be closed.</summary>
    HalfOpen,

    /// <summary>Manually isolated, requests are blocked.</summary>
    Isolated,
}

internal interface ICircuitBreakerTimeSource
{
    DateTime UtcNow { get; }

    long GetTimestamp();

    TimeSpan GetElapsedTime(long startingTimestamp, long endingTimestamp);
}

internal sealed class ClockCircuitBreakerTimeSource : ICircuitBreakerTimeSource
{
    private readonly IClock _clock;

    public ClockCircuitBreakerTimeSource(IClock clock)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public DateTime UtcNow => _clock.UtcNow;

    public long GetTimestamp() => _clock.UtcNow.Ticks;

    public TimeSpan GetElapsedTime(long startingTimestamp, long endingTimestamp) =>
        TimeSpan.FromTicks(endingTimestamp - startingTimestamp);
}

internal sealed class TimeProviderCircuitBreakerTimeSource : ICircuitBreakerTimeSource
{
    private readonly TimeProvider _timeProvider;

    public TimeProviderCircuitBreakerTimeSource(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public DateTime UtcNow => _timeProvider.GetUtcNow().UtcDateTime;

    public long GetTimestamp() => _timeProvider.GetTimestamp();

    public TimeSpan GetElapsedTime(long startingTimestamp, long endingTimestamp) =>
        _timeProvider.GetElapsedTime(startingTimestamp, endingTimestamp);
}

/// <summary>Selects the circuit breaker sampling history representation.</summary>
public enum CircuitBreakerSamplingMode
{
    /// <summary>Retains individual samples with exact inclusive window expiry.</summary>
    Exact = 0,
    /// <summary>Retains bounded time buckets, including the oldest partially overlapping bucket.</summary>
    Bucketed = 1,
}

/// <summary>Configuration for a <see cref="CircuitBreaker" />.</summary>
public sealed record CircuitBreakerOptions
{
    /// <summary>Gets the failure ratio threshold.</summary>
    public double FailureRatio { get; init; } = 0.5;

    /// <summary>Gets the sliding sampling window, or the default when null.</summary>
    public TimeSpan? SamplingDuration { get; init; }

    /// <summary>Gets the minimum request count before ratio evaluation.</summary>
    public int MinimumThroughput { get; init; } = 10;

    /// <summary>Gets the open-state duration, or the default when null.</summary>
    public TimeSpan? BreakDuration { get; init; }

    /// <summary>Gets the maximum number of concurrent half-open probes.</summary>
    public int MaxHalfOpenRequests { get; init; } = 3;

    /// <summary>Gets the sampling representation. Exact is the default.</summary>
    public CircuitBreakerSamplingMode SamplingMode { get; init; } = CircuitBreakerSamplingMode.Exact;

    /// <summary>Gets the bucket count, between 2 and 4096. Bucketed mode allocates one additional boundary slot.</summary>
    public int SamplingBucketCount { get; init; } = 64;

}

/// <summary>
/// Thread-safe circuit breaker that evaluates real attempt outcomes in a sliding window.
/// </summary>
/// <remarks>EWMA is reported independently as a diagnostic trend.</remarks>
public class CircuitBreaker
{
    private sealed record BreakerStateSnapshot(
        CircuitState State,
        long OpenedAtTimestamp,
        int HalfOpenGeneration,
        HalfOpenProbeState? Probes = null);

    private readonly double _failureRatio;
    private readonly TimeSpan _samplingDuration;
    private readonly int _minimumThroughput;
    private readonly TimeSpan _breakDuration;
    private readonly int _maxHalfOpenRequests;
    private readonly ICircuitBreakerTimeSource _time;

    private BreakerStateSnapshot _snapshot = new(CircuitState.Closed, OpenedAtTimestamp: 0, HalfOpenGeneration: 0);

    // The diagnostic EWMA never contributes extra samples.
    private double _ewmaFailureRate;
    private readonly ICircuitBreakerSamplingWindow _samplingWindow;

    /// <summary>Gets the current circuit state.</summary>
    public CircuitState State => Volatile.Read(ref _snapshot).State;

    /// <summary>Creates a new circuit breaker with specified thresholds.</summary>
    /// <param name="failureRatio">Failure ratio threshold (0.0-1.0).</param>
    public CircuitBreaker(double failureRatio)
        : this(
            failureRatio,
            samplingDuration: null,
            minimumThroughput: 10,
            breakDuration: null,
            maxHalfOpenRequests: 3,
            new TimeProviderCircuitBreakerTimeSource(TimeProvider.System))
    {
    }

    /// <summary>Creates a new circuit breaker with specified thresholds.</summary>
    /// <param name="failureRatio">Failure ratio threshold (0.0-1.0).</param>
    /// <param name="samplingDuration">Window for sliding window evaluation.</param>
    public CircuitBreaker(double failureRatio, TimeSpan? samplingDuration)
        : this(
            failureRatio,
            samplingDuration,
            minimumThroughput: 10,
            breakDuration: null,
            maxHalfOpenRequests: 3,
            new TimeProviderCircuitBreakerTimeSource(TimeProvider.System))
    {
    }

    /// <summary>Creates a new circuit breaker with specified thresholds.</summary>
    /// <param name="failureRatio">Failure ratio threshold (0.0-1.0).</param>
    /// <param name="samplingDuration">Window for sliding window evaluation.</param>
    /// <param name="minimumThroughput">Minimum requests before evaluating ratio.</param>
    public CircuitBreaker(double failureRatio, TimeSpan? samplingDuration, int minimumThroughput)
        : this(
            failureRatio,
            samplingDuration,
            minimumThroughput,
            breakDuration: null,
            maxHalfOpenRequests: 3,
            new TimeProviderCircuitBreakerTimeSource(TimeProvider.System))
    {
    }

    /// <summary>Creates a new circuit breaker with specified thresholds.</summary>
    /// <param name="failureRatio">Failure ratio threshold (0.0-1.0).</param>
    /// <param name="samplingDuration">Window for sliding window evaluation.</param>
    /// <param name="minimumThroughput">Minimum requests before evaluating ratio.</param>
    /// <param name="breakDuration">Duration to stay open before half-open.</param>
    public CircuitBreaker(
        double failureRatio,
        TimeSpan? samplingDuration,
        int minimumThroughput,
        TimeSpan? breakDuration)
        : this(
            failureRatio,
            samplingDuration,
            minimumThroughput,
            breakDuration,
            maxHalfOpenRequests: 3,
            new TimeProviderCircuitBreakerTimeSource(TimeProvider.System))
    {
    }

    /// <summary>Creates a new circuit breaker with specified thresholds.</summary>
    /// <param name="failureRatio">Failure ratio threshold (0.0-1.0).</param>
    /// <param name="samplingDuration">Window for sliding window evaluation.</param>
    /// <param name="minimumThroughput">Minimum requests before evaluating ratio.</param>
    /// <param name="breakDuration">Duration to stay open before half-open.</param>
    /// <param name="maxHalfOpenRequests">Max requests in half-open state.</param>
    public CircuitBreaker(
        double failureRatio,
        TimeSpan? samplingDuration,
        int minimumThroughput,
        TimeSpan? breakDuration,
        int maxHalfOpenRequests)
        : this(
            failureRatio,
            samplingDuration,
            minimumThroughput,
            breakDuration,
            maxHalfOpenRequests,
            new TimeProviderCircuitBreakerTimeSource(TimeProvider.System))
    {
    }

    /// <summary>Creates a new circuit breaker with specified thresholds.</summary>
    /// <param name="failureRatio">Failure ratio threshold (0.0-1.0).</param>
    /// <param name="samplingDuration">Window for sliding window evaluation.</param>
    /// <param name="minimumThroughput">Minimum requests before evaluating ratio.</param>
    /// <param name="breakDuration">Duration to stay open before half-open.</param>
    /// <param name="maxHalfOpenRequests">Max requests in half-open state.</param>
    /// <param name="clock">
    /// A supplied legacy clock measures both sampling and break durations using UTC ticks.
    /// Wall-clock adjustments affect expiry and recovery. Null selects the monotonic timestamps of
    /// <see cref="TimeProvider.System" />. Prefer <see cref="CircuitBreaker(CircuitBreakerOptions, TimeProvider)" />.
    /// </param>
#pragma warning disable RS0027 // Existing 2.1.0 optional constructor preserved for source compatibility.
    public CircuitBreaker(
        double failureRatio = 0.5,
        TimeSpan? samplingDuration = null,
        int minimumThroughput = 10,
        TimeSpan? breakDuration = null,
        int maxHalfOpenRequests = 3,
        IClock? clock = null
    )
        : this(
            failureRatio,
            samplingDuration,
            minimumThroughput,
            breakDuration,
            maxHalfOpenRequests,
            clock is null
                ? new TimeProviderCircuitBreakerTimeSource(TimeProvider.System)
                : new ClockCircuitBreakerTimeSource(clock))
    {
    }
#pragma warning restore RS0027

    /// <summary>Creates a new circuit breaker from options and a time provider.</summary>
    /// <param name="options">Circuit breaker configuration.</param>
    /// <param name="timeProvider">Time provider used for monotonic elapsed time.</param>
#pragma warning disable RS0027 // Intentional single options-based overload approved before release.
    public CircuitBreaker(CircuitBreakerOptions options, TimeProvider timeProvider)
        : this(
            options ?? throw new ArgumentNullException(nameof(options)),
            new TimeProviderCircuitBreakerTimeSource(timeProvider ?? throw new ArgumentNullException(nameof(timeProvider))))
    {
    }
#pragma warning restore RS0027

    /// <summary>Creates a compatibility circuit breaker backed by the supplied time provider.</summary>
    public CircuitBreaker(TimeProvider timeProvider)
        : this(new CircuitBreakerOptions(), timeProvider)
    {
    }

    /// <summary>Creates a compatibility circuit breaker backed by the supplied time provider.</summary>
    public CircuitBreaker(TimeProvider timeProvider, double failureRatio)
        : this(new CircuitBreakerOptions { FailureRatio = failureRatio }, timeProvider)
    {
    }

    /// <summary>Creates a compatibility circuit breaker backed by the supplied time provider.</summary>
    public CircuitBreaker(TimeProvider timeProvider, double failureRatio, TimeSpan? samplingDuration)
        : this(new CircuitBreakerOptions { FailureRatio = failureRatio, SamplingDuration = samplingDuration }, timeProvider)
    {
    }

    /// <summary>Creates a compatibility circuit breaker backed by the supplied time provider.</summary>
    public CircuitBreaker(TimeProvider timeProvider, double failureRatio, TimeSpan? samplingDuration, int minimumThroughput)
        : this(new CircuitBreakerOptions
        {
            FailureRatio = failureRatio,
            SamplingDuration = samplingDuration,
            MinimumThroughput = minimumThroughput,
        }, timeProvider)
    {
    }

    /// <summary>Creates a compatibility circuit breaker backed by the supplied time provider.</summary>
    public CircuitBreaker(
        TimeProvider timeProvider,
        double failureRatio,
        TimeSpan? samplingDuration,
        int minimumThroughput,
        TimeSpan? breakDuration)
        : this(new CircuitBreakerOptions
        {
            FailureRatio = failureRatio,
            SamplingDuration = samplingDuration,
            MinimumThroughput = minimumThroughput,
            BreakDuration = breakDuration,
        }, timeProvider)
    {
    }

    /// <summary>Creates a compatibility circuit breaker backed by the supplied time provider.</summary>
    public CircuitBreaker(
        TimeProvider timeProvider,
        double failureRatio,
        TimeSpan? samplingDuration,
        int minimumThroughput,
        TimeSpan? breakDuration,
        int maxHalfOpenRequests)
        : this(new CircuitBreakerOptions
        {
            FailureRatio = failureRatio,
            SamplingDuration = samplingDuration,
            MinimumThroughput = minimumThroughput,
            BreakDuration = breakDuration,
            MaxHalfOpenRequests = maxHalfOpenRequests,
        }, timeProvider)
    {
    }

    internal static CircuitBreaker CreateForTimeSource(CircuitBreakerOptions options, ICircuitBreakerTimeSource timeSource) =>
        new(options, timeSource);

    private CircuitBreaker(CircuitBreakerOptions options, ICircuitBreakerTimeSource timeSource)
        : this(options.FailureRatio, options.SamplingDuration, options.MinimumThroughput,
            options.BreakDuration, options.MaxHalfOpenRequests, timeSource,
            (options.SamplingMode, options.SamplingBucketCount))
    {
    }

    internal CircuitBreaker(
        double failureRatio,
        TimeSpan? samplingDuration,
        int minimumThroughput,
        TimeSpan? breakDuration,
        int maxHalfOpenRequests,
        ICircuitBreakerTimeSource timeSource)
        : this(failureRatio, samplingDuration, minimumThroughput, breakDuration,
            maxHalfOpenRequests, timeSource, (CircuitBreakerSamplingMode.Exact, 64))
    {
    }

    private CircuitBreaker(
        double failureRatio,
        TimeSpan? samplingDuration,
        int minimumThroughput,
        TimeSpan? breakDuration,
        int maxHalfOpenRequests,
        ICircuitBreakerTimeSource timeSource,
        (CircuitBreakerSamplingMode Mode, int BucketCount) sampling)
    {
        if (double.IsNaN(failureRatio) || failureRatio <= 0 || failureRatio > 1)
            throw new ArgumentOutOfRangeException(
                nameof(failureRatio),
                failureRatio,
                "Failure ratio must be greater than zero and less than or equal to one.");

        var resolvedSamplingDuration = samplingDuration ?? TimeSpan.FromSeconds(30);
        if (resolvedSamplingDuration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(samplingDuration),
                resolvedSamplingDuration,
                "Sampling duration must be greater than zero.");

        if (minimumThroughput <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(minimumThroughput),
                minimumThroughput,
                "Minimum throughput must be greater than zero.");

        var resolvedBreakDuration = breakDuration ?? TimeSpan.FromSeconds(30);
        if (resolvedBreakDuration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(breakDuration),
                resolvedBreakDuration,
                "Break duration must be greater than zero.");

        if (maxHalfOpenRequests <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(maxHalfOpenRequests),
                maxHalfOpenRequests,
                "Max half-open requests must be greater than zero.");

        _failureRatio = failureRatio;
        _samplingDuration = resolvedSamplingDuration;
        _minimumThroughput = minimumThroughput;
        _breakDuration = resolvedBreakDuration;
        _maxHalfOpenRequests = maxHalfOpenRequests;
        _time = timeSource ?? throw new ArgumentNullException(nameof(timeSource));
        _samplingWindow = CreateSamplingWindow(_samplingDuration, _time, sampling.Mode, sampling.BucketCount);
    }

    private static ICircuitBreakerSamplingWindow CreateSamplingWindow(TimeSpan samplingDuration,
        ICircuitBreakerTimeSource timeSource, CircuitBreakerSamplingMode samplingMode, int samplingBucketCount)
    {
        if (!Enum.IsDefined(samplingMode))
            throw new ArgumentOutOfRangeException(nameof(samplingMode));
        if (samplingBucketCount is < 2 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(samplingBucketCount));
        return samplingMode == CircuitBreakerSamplingMode.Exact
            ? new ExactCircuitBreakerSamplingWindow(samplingDuration, timeSource)
            : new BucketedCircuitBreakerSamplingWindow(samplingDuration, samplingBucketCount, timeSource);
    }

    /// <summary>Acquires a correlated circuit breaker permit for one request attempt.</summary>
    /// <returns>A permit that reports whether the request is allowed.</returns>
    /// <remarks>
    /// Record one outcome through the returned permit and dispose it after the attempt.
    /// Half-open permits share an outcome and a lease across copies. A late outcome
    /// from a closed permit contributes to sampling without voting on a half-open probe.
    /// </remarks>
    public CircuitBreakerPermit AcquirePermit()
    {
        while (true)
        {
            var snapshot = Volatile.Read(ref _snapshot);
            switch (snapshot.State)
            {
                case CircuitState.Closed:
                    return CircuitBreakerPermit.Allowed(this, generation: 0, probes: null);
                case CircuitState.Open:
                    if (_time.GetElapsedTime(snapshot.OpenedAtTimestamp, _time.GetTimestamp()) < _breakDuration)
                        return default;

                    // A competing caller may already have started recovery. Always
                    // admit against the current generation, including its remaining slots.
                    lock (_samplingWindow.Gate)
                    {
                        if (ReferenceEquals(snapshot, _snapshot))
                        {
                            Volatile.Write(ref _snapshot, snapshot with
                            {
                                State = CircuitState.HalfOpen,
                                HalfOpenGeneration = snapshot.HalfOpenGeneration + 1,
                                Probes = new HalfOpenProbeState(),
                            });
                        }
                    }
                    continue;
                case CircuitState.HalfOpen when snapshot.Probes is { } probes:
                    if (!probes.TryEnter(_maxHalfOpenRequests))
                        return default;

                    if (ReferenceEquals(snapshot, Volatile.Read(ref _snapshot)))
                        return CircuitBreakerPermit.Allowed(this, snapshot.HalfOpenGeneration, probes);

                    probes.Exit();
                    continue;
                default:
                    return default;
            }
        }
    }

    internal bool RecordClosedSuccess() => RecordClosedOutcome(isSuccess: true);

    internal bool RecordClosedFailure() => RecordClosedOutcome(isSuccess: false);

    internal bool RecordClosedOutcome(bool isSuccess)
    {
        lock (_samplingWindow.Gate)
        {
            var snapshot = _snapshot;
            var statistics = RecordSample(isSuccess);
            return snapshot.State == CircuitState.Closed
                && statistics.Total >= _minimumThroughput
                && (double)statistics.Failures / statistics.Total >= _failureRatio
                && TryOpen(snapshot);
        }
    }

    internal bool RecordHalfOpenOutcome(int generation, bool isSuccess)
    {
        // Validate the generation and commit its sample against the same transition boundary.
        lock (_samplingWindow.Gate)
        {
            var snapshot = Volatile.Read(ref _snapshot);
            if (snapshot.State != CircuitState.HalfOpen || snapshot.HalfOpenGeneration != generation
                || snapshot.Probes is not { } probes)
            {
                return false;
            }

            RecordSample(isSuccess);
            // Custom clocks can reenter Isolate/Reset while the lock is held.
            if (!ReferenceEquals(snapshot, _snapshot))
                return false;

            if (!isSuccess)
                return TryOpen(snapshot);

            if (probes.RecordSuccess() < _maxHalfOpenRequests / 2 + 1)
                return false;

            Interlocked.Exchange(ref _ewmaFailureRate, 0.0);
            Volatile.Write(ref _snapshot, snapshot with
            {
                State = CircuitState.Closed,
                OpenedAtTimestamp = 0,
                HalfOpenGeneration = generation + 1,
                Probes = null,
            });
            return true;
        }
    }

    private CircuitWindowStatistics RecordSample(bool isSuccess)
    {
        var statistics = _samplingWindow.AddSample(isSuccess);
        if (statistics.Total == 0) // Reset during the clock read discarded this sample.
            return statistics;

        var current = _ewmaFailureRate;
        var alpha = current > 0.1 ? 0.5 : 0.2;
        Volatile.Write(ref _ewmaFailureRate, (isSuccess ? 0 : alpha) + (1 - alpha) * current);
        return statistics;
    }

    // Called with the sampling gate held. The clock may reenter before publication.
    private bool TryOpen(BreakerStateSnapshot expected)
    {
        var timestamp = _time.GetTimestamp();
        if (!ReferenceEquals(expected, _snapshot))
            return false;

        Volatile.Write(ref _snapshot, expected with
        {
            State = CircuitState.Open,
            OpenedAtTimestamp = timestamp,
            Probes = null,
        });
        return true;
    }

    /// <summary>Denies new requests until reset and invalidates half-open probes without clearing history.</summary>
    public void Isolate()
    {
        lock (_samplingWindow.Gate)
            Volatile.Write(ref _snapshot, _snapshot with { State = CircuitState.Isolated, Probes = null });
    }

    /// <summary>Closes the circuit, clears history and invalidates outstanding half-open probes.</summary>
    /// <remarks>Previously admitted closed requests can still report outcomes into the new window.</remarks>
    public void Reset()
    {
        lock (_samplingWindow.Gate)
        {
            _samplingWindow.Reset();
            Interlocked.Exchange(ref _ewmaFailureRate, 0.0);
            Volatile.Write(ref _snapshot, _snapshot with
            {
                State = CircuitState.Closed,
                OpenedAtTimestamp = 0,
                HalfOpenGeneration = _snapshot.HalfOpenGeneration + 1,
                Probes = null,
            });
        }
    }

    /// <summary>Calculates the current failure ratio from the sliding window.</summary>
    /// <returns>Failure ratio in range [0.0, 1.0].</returns>
    public double GetCurrentFailureRatio()
    {
        var statistics = _samplingWindow.ExpireAndGetStatistics();
        if (statistics.Total == 0)
            return 0;

        return (double)statistics.Failures / statistics.Total;
    }

    /// <summary>Export metrics for dashboard integration.</summary>
    /// <returns>Dictionary of circuit breaker metrics.</returns>
    private static readonly string[] _metricKeys =
    [
        "cb_state",
        "cb_failure_ratio",
        "cb_ewma_failure_rate",
        "cb_half_open_attempts",
    ];

    /// <summary>Export metrics for dashboard integration. Returns a dictionary with circuit breaker state, failure ratio, EWMA rate, and half-open attempts.</summary>
    /// <returns>Dictionary of circuit breaker metrics keyed by metric name.</returns>
    public Dictionary<string, object> GetMetrics()
    {
        var dict = new Dictionary<string, object>(4); // Exact capacity
        dict[_metricKeys[0]] = State.ToString();
        dict[_metricKeys[1]] = GetCurrentFailureRatio();
        dict[_metricKeys[2]] = Volatile.Read(ref _ewmaFailureRate);
        dict[_metricKeys[3]] = Volatile.Read(ref _snapshot).Probes?.Attempts ?? 0;
        return dict;
    }
}

internal enum CircuitBreakerTransition
{
    None,
    Opened,
    Closed,
}

/// <summary>Correlated permit for one circuit breaker request attempt.</summary>
/// <remarks>
/// Record one outcome for an allowed attempt, then dispose the permit. Copies of
/// a half-open permit accept at most one outcome before disposal and release the
/// probe slot once. Closed permits have no shared lease, so callers must report
/// their outcome once even if they copy the permit.
/// </remarks>
public readonly struct CircuitBreakerPermit : IDisposable
{
    private readonly CircuitBreaker? _owner;
    private readonly int _generation;
    private readonly LeaseState? _lease;

    private CircuitBreakerPermit(
        CircuitBreaker owner,
        int generation,
        HalfOpenProbeState? probes)
    {
        _owner = owner;
        _generation = generation;
        _lease = probes is null ? null : new LeaseState(probes);
        IsAllowed = true;
    }

    /// <summary>Gets whether the request is allowed through the circuit.</summary>
    public bool IsAllowed { get; }

    internal static CircuitBreakerPermit Allowed(
        CircuitBreaker owner,
        int generation,
        HalfOpenProbeState? probes) =>
        new(owner, generation, probes);

    /// <summary>Records successful completion for this permit.</summary>
    public void RecordSuccess() => RecordOutcome(isSuccess: true);

    /// <summary>Records failed completion for this permit.</summary>
    public void RecordFailure() => RecordOutcome(isSuccess: false);

    internal CircuitBreakerTransition RecordOutcome(bool isSuccess)
    {
        if (_owner is null)
            return CircuitBreakerTransition.None;

        if (_lease is null)
            return _owner.RecordClosedOutcome(isSuccess)
                ? CircuitBreakerTransition.Opened
                : CircuitBreakerTransition.None;

        if (!_lease.Report(_owner, _generation, isSuccess))
            return CircuitBreakerTransition.None;

        return isSuccess ? CircuitBreakerTransition.Closed : CircuitBreakerTransition.Opened;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _lease?.Release();
    }

    private sealed class LeaseState
    {
        private readonly HalfOpenProbeState _probes;
        private const int Active = 0, Reporting = 1, Reported = 2, Released = 3;
        private int _state;

        internal LeaseState(HalfOpenProbeState probes) => _probes = probes;

        internal bool Report(CircuitBreaker owner, int generation, bool isSuccess)
        {
            if (Interlocked.CompareExchange(ref _state, Reporting, Active) != Active)
                return false;

            try
            {
                return owner.RecordHalfOpenOutcome(generation, isSuccess);
            }
            finally
            {
                // A concurrent Dispose delegates release to the in-flight reporter.
                if (Interlocked.CompareExchange(ref _state, Reported, Reporting) == Released)
                    _probes.Exit();
            }
        }

        internal void Release()
        {
            if (Interlocked.Exchange(ref _state, Released) is Active or Reported)
                _probes.Exit();
        }
    }
}

/// <summary>Probe accounting for exactly one half-open generation of a circuit breaker.</summary>
internal sealed class HalfOpenProbeState
{
    private int _active;
    private int _attempts;
    private int _successes;

    internal int Attempts => Volatile.Read(ref _attempts);

    internal bool TryEnter(int maxActive)
    {
        var current = Volatile.Read(ref _active);
        while (true)
        {
            if (current >= maxActive)
                return false;

            var observed = Interlocked.CompareExchange(ref _active, current + 1, current);
            if (observed == current)
                break;

            current = observed;
        }

        Interlocked.Increment(ref _attempts);
        return true;
    }

    internal void Exit()
    {
        var current = Volatile.Read(ref _active);
        while (current > 0)
        {
            var observed = Interlocked.CompareExchange(ref _active, current - 1, current);
            if (observed == current)
                return;

            current = observed;
        }
    }

    internal int RecordSuccess() => Interlocked.Increment(ref _successes);
}
