using System.Threading.Channels;

namespace SmartPipe.Core;

public sealed partial class PipelineDefinition<TInput, TOutput>
{
    /// <summary>Inspects configuration without activating components or invoking user code.</summary>
    /// <param name="willReadOutputs">Whether the application plans to drain results during execution.</param>
    /// <param name="requireOrderedResults">Whether the application expects source order to be preserved.</param>
    /// <remarks>The result includes application-defined identifiers. Review them before export.
    /// External provider behavior and policies inside callbacks cannot be inferred.</remarks>
    public PipelineDescription Describe(bool willReadOutputs = false, bool requireOrderedResults = false)
    {
        var stages = new PipelineStageDescription[Stages.Count];
        var retryBlocked = false;
        for (var i = 0; i < stages.Length; i++)
        {
            var stage = Stages[i];
            var policy = stage.FailureOptions;
            var blocked = false;
            if (policy.Retry is { } retry && policy.Timeout?.StageTimeout is { } timeout
                && timeout != Timeout.InfiniteTimeSpan)
            {
                var minimumDelay = retry.Jitter == RetryJitterMode.Full ? TimeSpan.Zero : retry.GetDelay(1);
                blocked = !TypedPipelineExecutor<TInput, TOutput>.RetryFitsBudget(
                    timeout, minimumDelay, policy.Timeout.AttemptTimeout);
            }
            stages[i] = new PipelineStageDescription(stage, blocked);
            retryBlocked |= blocked;
        }

        var warnings = new List<PipelineFlowWarning>(GetFlowWarnings(willReadOutputs));
        if (UsesInputChannel && HasSink)
            warnings.Add(PipelineFlowWarning.SerializedSink);
        if (UsesInputChannel && requireOrderedResults)
            warnings.Add(PipelineFlowWarning.Unordered);
        if (retryBlocked)
            warnings.Add(PipelineFlowWarning.RetryBlocked);

        return new PipelineDescription(Key.Value, HasSink, IsReusable, LineageMode, RuntimeOptions,
            EffectiveOutputCapacity, Array.AsReadOnly(stages), warnings.AsReadOnly());
    }
}

/// <summary>Resource-free description of one definition. Keys and names are application supplied.</summary>
public sealed class PipelineDescription
{
    internal PipelineDescription(string key, bool hasSink, bool isReusable, LineageMode lineageMode,
        PipelineRuntimeOptions options, int capacity, IReadOnlyList<PipelineStageDescription> stages,
        IReadOnlyList<PipelineFlowWarning> warnings)
    {
        Key = key;
        HasSink = hasSink;
        IsReusable = isReusable;
        LineageMode = lineageMode;
        MaxConcurrency = options.MaxConcurrency;
        AdaptiveParallelism = options.AdaptiveParallelism.Enabled;
        InputCapacity = MaxConcurrency > 1 ? options.InputCapacity : null;
        InputFullMode = MaxConcurrency > 1 ? options.InputFullMode : null;
        OutputCapacity = capacity;
        OutputFullMode = options.OutputFullMode;
        OutputPolicy = options.OutputPolicy;
        ObserverMode = options.ObserverDispatch.Mode;
        RetryBudget = options.RetryBudget;
        TimedAttemptAdmission = options.TimedAttemptAdmission;
        Stages = stages;
        Warnings = warnings;
    }

    /// <summary>Gets the definition key.</summary>
    public string Key { get; }
    /// <summary>Gets whether the run has a serialized sink.</summary>
    public bool HasSink { get; }
    /// <summary>Gets whether the definition permits multiple runs.</summary>
    public bool IsReusable { get; }
    /// <summary>Gets the lineage policy.</summary>
    public LineageMode LineageMode { get; }
    /// <summary>Gets the configured worker limit.</summary>
    public int MaxConcurrency { get; }
    /// <summary>Gets whether adaptive concurrency is enabled.</summary>
    public bool AdaptiveParallelism { get; }
    /// <summary>Gets the input capacity, or null for direct consumption.</summary>
    public int? InputCapacity { get; }
    /// <summary>Gets the input full mode, or null for direct consumption.</summary>
    public BoundedChannelFullMode? InputFullMode { get; }
    /// <summary>Gets the effective output capacity.</summary>
    public int OutputCapacity { get; }
    /// <summary>Gets the output full mode.</summary>
    public BoundedChannelFullMode OutputFullMode { get; }
    /// <summary>Gets the result emission policy.</summary>
    public PipelineOutputPolicy OutputPolicy { get; }
    /// <summary>Gets the observer dispatch mode.</summary>
    public ObserverDispatchMode ObserverMode { get; }
    /// <summary>Gets the optional per-run retry budget.</summary>
    public RetryBudgetOptions? RetryBudget { get; }
    /// <summary>Gets the optional admission limit for timed attempts.</summary>
    public TimedAttemptAdmissionOptions? TimedAttemptAdmission { get; }
    /// <summary>Gets stages in execution order.</summary>
    public IReadOnlyList<PipelineStageDescription> Stages { get; }
    /// <summary>Gets advisory configuration warnings.</summary>
    public IReadOnlyList<PipelineFlowWarning> Warnings { get; }
}

/// <summary>Stage configuration without callbacks, component instances or reflection objects.</summary>
public sealed class PipelineStageDescription
{
    internal PipelineStageDescription(PipelineStageMetadata stage, bool retryBlocked)
    {
        Key = stage.Key.Value;
        Name = stage.Name;
        var options = stage.FailureOptions;
        MaxRetries = options.Retry?.MaxRetries ?? 0;
        RetryDelay = options.Retry?.Delay;
        MaxRetryDelay = options.Retry?.MaxDelay;
        Backoff = options.Retry?.Strategy;
        Jitter = options.Retry?.Jitter;
        AttemptTimeout = options.Timeout?.AttemptTimeout;
        StageTimeout = options.Timeout?.StageTimeout;
        TimeoutRetryMode = options.Timeout?.RetryMode;
        RetryBlockedByTimeout = retryBlocked;
        CircuitBreaker = options.CircuitBreaker;
        OnPermanentFailure = options.OnPermanentFailure;
        OnRetryExhausted = options.OnRetryExhausted;
    }

    /// <summary>Gets the unique stage key.</summary>
    public string Key { get; }
    /// <summary>Gets the activity name.</summary>
    public string Name { get; }
    /// <summary>Gets the maximum retry count, or zero when disabled.</summary>
    public int MaxRetries { get; }
    /// <summary>Gets the base retry delay.</summary>
    public TimeSpan? RetryDelay { get; }
    /// <summary>Gets the upper bound on the retry delay.</summary>
    public TimeSpan? MaxRetryDelay { get; }
    /// <summary>Gets the backoff strategy.</summary>
    public BackoffStrategy? Backoff { get; }
    /// <summary>Gets the retry randomization policy.</summary>
    public RetryJitterMode? Jitter { get; }
    /// <summary>Gets the configured attempt timeout.</summary>
    public TimeSpan? AttemptTimeout { get; }
    /// <summary>Gets the configured deadline for the whole stage.</summary>
    public TimeSpan? StageTimeout { get; }
    /// <summary>Gets the timeout retry mode.</summary>
    public TimeoutRetryMode? TimeoutRetryMode { get; }
    /// <summary>Gets whether even the shortest first retry cannot fit the full stage deadline.</summary>
    public bool RetryBlockedByTimeout { get; }
    /// <summary>Gets the configured breaker policy.</summary>
    public CircuitBreakerPolicy? CircuitBreaker { get; }
    /// <summary>Gets the permanent failure action.</summary>
    public FailureAction OnPermanentFailure { get; }
    /// <summary>Gets the action after retries are exhausted.</summary>
    public FailureAction OnRetryExhausted { get; }
}
