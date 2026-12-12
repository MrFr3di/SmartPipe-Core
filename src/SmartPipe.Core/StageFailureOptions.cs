#nullable enable

namespace SmartPipe.Core;

/// <summary>Action applied when a stage reaches a terminal failure.</summary>
public enum FailureAction
{
    /// <summary>Emit a failed processing result and continue according to pipeline policy.</summary>
    EmitFailureResult,

    /// <summary>Route the item to a configured dead-letter sink.</summary>
    DeadLetter,

    /// <summary>Skip the item and continue processing later items.</summary>
    Skip,

    /// <summary>Stop accepting new work and complete the pipeline gracefully.</summary>
    StopPipeline,

    /// <summary>Fault the pipeline run.</summary>
    FaultPipeline,
}

/// <summary>Evaluation model used by a stage circuit breaker.</summary>
public enum CircuitBreakerEvaluationMode
{
    /// <summary>Use the existing compatibility threshold behavior.</summary>
    CompatibilityThreshold,

    /// <summary>Use failure-ratio evaluation over a sampling window.</summary>
    FailureRatio,
}

/// <summary>Controls how timed-out stage attempts interact with retry.</summary>
public enum TimeoutRetryMode
{
    /// <summary>Cancel the attempt and retry only after it completes cooperatively.</summary>
    CooperativeOnly,

    /// <summary>Detach and observe the late attempt without scheduling a retry.</summary>
    DetachWithoutRetry,

    /// <summary>Detach and retry while the timed-out attempt may still be running.</summary>
    DetachAndRetryIdempotent,
}

/// <summary>Configures timeout behavior for a pipeline stage.</summary>
public sealed class TimeoutPolicy
{
    private static readonly TimeSpan MaxTimerTimeout = TimeSpan.FromMilliseconds(uint.MaxValue - 1L);

    /// <summary>Gets the timeout for one attempt.</summary>
    public TimeSpan? AttemptTimeout { get; init; }

    /// <summary>Gets the timeout for the whole stage, including retries.</summary>
    public TimeSpan? StageTimeout { get; init; }

    /// <summary>Gets the retry mode used after an attempt timeout.</summary>
    public TimeoutRetryMode RetryMode { get; init; } = TimeoutRetryMode.CooperativeOnly;

    /// <summary>Gets the grace period for cooperative cancellation before detaching a timed-out attempt.</summary>
    public TimeSpan CancellationGracePeriod { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets how long runtime finalization waits for detached late attempts.</summary>
    public TimeSpan LateAttemptFinalizationTimeout { get; init; } = TimeSpan.FromSeconds(30);

    internal void Validate()
    {
        ValidateDuration(AttemptTimeout, nameof(AttemptTimeout));
        ValidateDuration(StageTimeout, nameof(StageTimeout));
        ValidateDuration(CancellationGracePeriod, nameof(CancellationGracePeriod));
        ValidateDuration(LateAttemptFinalizationTimeout, nameof(LateAttemptFinalizationTimeout));
        if (!Enum.IsDefined(RetryMode))
            throw new ArgumentOutOfRangeException(nameof(RetryMode), RetryMode, "Timeout retry mode is invalid.");
    }

    private static void ValidateDuration(TimeSpan? duration, string parameterName)
    {
        if (duration is null || duration == System.Threading.Timeout.InfiniteTimeSpan)
            return;

        if (duration < TimeSpan.Zero || duration > MaxTimerTimeout)
            throw new ArgumentOutOfRangeException(parameterName, duration,
                "Timeout must be infinite or between zero and 4,294,967,294 milliseconds.");
    }
}

/// <summary>Configures circuit-breaker behavior for a pipeline stage.</summary>
public sealed class CircuitBreakerPolicy
{
    /// <summary>Gets the minimum attempt count for the compatibility policy’s 50% failure ratio.</summary>
    public int FailureThreshold { get; init; } = 5;

    /// <summary>Gets the cooldown duration before probing recovery.</summary>
    public TimeSpan BreakDuration { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets the circuit breaker evaluation mode.</summary>
    public CircuitBreakerEvaluationMode EvaluationMode { get; init; } =
        CircuitBreakerEvaluationMode.CompatibilityThreshold;

    /// <summary>Gets the failure ratio threshold for ratio mode.</summary>
    public double FailureRatio { get; init; } = 0.1;

    /// <summary>Gets the sampling window for ratio mode.</summary>
    public TimeSpan SamplingDuration { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets the minimum number of samples required before ratio evaluation can open the breaker.</summary>
    public int MinimumThroughput { get; init; } = 100;

    /// <summary>Gets the maximum number of concurrent half-open probes in ratio mode.</summary>
    public int MaxHalfOpenRequests { get; init; } = 1;

    /// <summary>Gets the sampling representation. Exact is the default in both evaluation modes.</summary>
    public CircuitBreakerSamplingMode SamplingMode { get; init; } = CircuitBreakerSamplingMode.Exact;

    /// <summary>Gets the bucket count, between 2 and 4096, for bounded sampling.</summary>
    public int SamplingBucketCount { get; init; } = 64;


    internal void Validate()
    {
        ValidateSampling(SamplingMode, SamplingBucketCount);

        if (FailureThreshold <= 0)
            throw new ArgumentOutOfRangeException(nameof(FailureThreshold), FailureThreshold, "Failure threshold must be greater than zero.");

        if (BreakDuration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(BreakDuration), BreakDuration, "Break duration must be greater than zero.");

        if (!Enum.IsDefined(EvaluationMode))
            throw new ArgumentOutOfRangeException(nameof(EvaluationMode), EvaluationMode, "Circuit breaker evaluation mode is invalid.");

        if (FailureRatio <= 0 || FailureRatio > 1 || double.IsNaN(FailureRatio))
            throw new ArgumentOutOfRangeException(nameof(FailureRatio), FailureRatio, "Failure ratio must be greater than zero and less than or equal to one.");

        if (SamplingDuration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(SamplingDuration), SamplingDuration, "Sampling duration must be greater than zero.");

        if (MinimumThroughput <= 0)
            throw new ArgumentOutOfRangeException(nameof(MinimumThroughput), MinimumThroughput, "Minimum throughput must be greater than zero.");

        if (MaxHalfOpenRequests <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxHalfOpenRequests), MaxHalfOpenRequests, "Maximum half-open requests must be greater than zero.");
    }
    private static void ValidateSampling(CircuitBreakerSamplingMode samplingMode, int samplingBucketCount)
    {
        if (!Enum.IsDefined(samplingMode)) throw new ArgumentOutOfRangeException(nameof(samplingMode));
        if (samplingBucketCount is < 2 or > 4096) throw new ArgumentOutOfRangeException(nameof(samplingBucketCount));
    }

}

/// <summary>Configures retry, timeout, circuit breaker, and terminal failure behavior for a stage.</summary>
public sealed class StageFailureOptions
{
    /// <summary>Gets default stage failure options.</summary>
    public static StageFailureOptions Default { get; } = new();

    /// <summary>Gets retry behavior for transient stage failures.</summary>
    public RetryPolicy? Retry { get; init; }

    /// <summary>Gets timeout behavior for the stage.</summary>
    public TimeoutPolicy? Timeout { get; init; }

    /// <summary>Gets circuit-breaker behavior for the stage.</summary>
    public CircuitBreakerPolicy? CircuitBreaker { get; init; }

    /// <summary>Gets a classifier for exceptions thrown by the stage transformer.</summary>
    public Func<Exception, SmartPipeError>? ExceptionClassifier { get; init; }

    /// <summary>Gets the action for permanent failures.</summary>
    public FailureAction OnPermanentFailure { get; init; } = FailureAction.EmitFailureResult;

    /// <summary>Gets the action for retry exhaustion.</summary>
    public FailureAction OnRetryExhausted { get; init; } = FailureAction.EmitFailureResult;
}
