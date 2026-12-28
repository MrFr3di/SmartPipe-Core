#nullable enable

using System.Collections.ObjectModel;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;

namespace SmartPipe.Core;

/// <summary>Immutable typed pipeline definition.</summary>
public sealed partial class PipelineDefinition<TInput, TOutput>
{
    private readonly PipelineDefinitionState<TInput, TOutput> _state;
    private readonly PipelineComponent<IPipelineSink<TOutput>>? _sink;
    private readonly Lazy<PipelineExecutionPlan<TInput, TOutput>> _executionPlan;
    private readonly PipelineStartClaim _startClaim;

    internal PipelineDefinition(
        PipelineDefinitionState<TInput, TOutput> state,
        PipelineComponent<IPipelineSink<TOutput>>? sink,
        PipelineStartClaim? startClaim = null)
    {
        ArgumentNullException.ThrowIfNull(state);

        _state = state;
        _sink = sink;
        _startClaim = startClaim ?? new PipelineStartClaim();
        Key = state.Key;
        Stages = CreateMetadata(state.Stages);
        RuntimeOptions = state.RuntimeOptions.Materialize();
        LineageMode = state.LineageMode;
        HasSink = sink is not null;
        IsReusable = PipelineDefinitionCompiler.IsReusable(state, sink);
        _executionPlan = new(
            () => PipelineDefinitionCompiler.Compile(_state, _sink),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Gets the explicit definition key.</summary>
    public PipelineKey Key { get; }

    /// <summary>Gets immutable, resource-free stage metadata.</summary>
    public IReadOnlyList<PipelineStageMetadata> Stages { get; }

    /// <summary>Gets a defensive copy of the runtime options snapshot.</summary>
    public PipelineRuntimeOptions RuntimeOptions { get; }

    /// <summary>Gets the lineage capture mode.</summary>
    public LineageMode LineageMode { get; }

    /// <summary>Gets whether the definition has a terminal sink.</summary>
    public bool HasSink { get; }

    /// <summary>Gets whether the definition can safely activate more than once.</summary>
    public bool IsReusable { get; }

    /// <summary>Gets whether this definition queues input between the source and workers.</summary>
    /// <remarks>A single worker processes items directly from the source.</remarks>
    public bool UsesInputChannel => _state.RuntimeOptions.MaxConcurrency > 1;

    /// <summary>Gets the output channel capacity including the runtime default.</summary>
    public int EffectiveOutputCapacity => TypedPipelineExecutor<TInput, TOutput>.GetEffectiveOutputCapacity(RuntimeOptions);

    /// <summary>Gets whether a full output channel can stall this run until a reader consumes results.</summary>
    /// <remarks>This is a configuration check. It cannot determine whether a reader is attached.
    /// Even a sink-backed pipeline can emit failures while suppressing successes.</remarks>
    public bool CanBlockOnOutput =>
        _state.RuntimeOptions.OutputFullMode == BoundedChannelFullMode.Wait && CanEmitOutput;

    private bool CanEmitOutput =>
        EmitsOutput(PipelineResultKind.Success) || EmitsOutput(PipelineResultKind.Failure)
        || EmitsOutput(PipelineResultKind.Filtered) || EmitsOutput(PipelineResultKind.Skipped);

    /// <summary>Checks channel, result and observer policies without activating components or logging.</summary>
    /// <param name="willReadOutputs">True if the application will drain outputs during execution.</param>
    /// <returns>Advisory warnings. An empty list does not guarantee delivery or completion.</returns>
    public IReadOnlyList<PipelineFlowWarning> GetFlowWarnings(bool willReadOutputs)
    {
        List<PipelineFlowWarning>? warnings = null;
        if (!willReadOutputs && CanBlockOnOutput)
            (warnings ??= []).Add(PipelineFlowWarning.UnreadOutput);
        if (UsesInputChannel && _state.RuntimeOptions.InputFullMode != BoundedChannelFullMode.Wait)
            (warnings ??= []).Add(PipelineFlowWarning.LossyInput);
        if (_state.RuntimeOptions.OutputFullMode != BoundedChannelFullMode.Wait && CanEmitOutput)
            (warnings ??= []).Add(PipelineFlowWarning.LossyOutput);
        if (!HasSink && !EmitsOutput(PipelineResultKind.Success))
            (warnings ??= []).Add(PipelineFlowWarning.SuppressedSuccess);

        var dispatch = _state.RuntimeOptions.ObserverDispatch;
        if (_state.Observers.Length > 0 && dispatch.Mode == ObserverDispatchMode.BufferedBestEffort)
            (warnings ??= []).Add(PipelineFlowWarning.LossyObserver);
        if (dispatch.FailureMode == ObserverFailureMode.Ignore
            && Array.Exists(_state.Observers, static registration =>
                ObserverRegistrationState.ShouldFaultPipeline(ObserverFailureMode.UseRegistrationPolicy, registration)))
            (warnings ??= []).Add(PipelineFlowWarning.IgnoredObserverFailure);

        return warnings is null ? Array.Empty<PipelineFlowWarning>() : warnings.AsReadOnly();
    }

    /// <summary>Checks whether the output policy permits a result kind, before channel drops.</summary>
    public bool EmitsOutput(PipelineResultKind kind)
    {
        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));
        return PipelineOutputEmitter<TOutput>.ShouldEmit(_state.RuntimeOptions.OutputPolicy, HasSink, kind);
    }

    internal static PipelineDefinition<TInput, TOutput> Create(
        PipelineDefinitionState<TInput, TOutput> state,
        PipelineComponent<IPipelineSink<TOutput>>? sink,
        PipelineStartClaim? startClaim = null)
    {
        PipelineDefinitionCompiler.Validate(state, sink);
        return new(state, sink, startClaim);
    }

    internal PipelineExecutionPlan<TInput, TOutput> GetExecutionPlan() =>
        _executionPlan.Value;

    internal async ValueTask<ActivatedPipelineGraph<TInput, TOutput>> ActivateAsync(
        PipelineActivationContext context,
        CancellationToken cancellationToken)
    {
        var plan = PrepareActivation(context, cancellationToken);
        return await PipelineActivator.ActivateAsync(plan, context, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Starts one run, processes its emitted results sequentially and returns final metrics.</summary>
    /// <param name="onResult">Called once per result read from the output channel, including
    /// failures and filtered results when emitted. The delegate receives the caller's token.</param>
    /// <param name="cancellationToken">Cancels activation, execution and result consumption.</param>
    /// <returns>Metrics after completion and disposal of the owned run.</returns>
    /// <remarks>The output policy and channel drop modes still apply. A slow handler applies
    /// backpressure in Wait mode. A handler failure aborts pending work and is reported first
    /// if termination also fails. Already completed sink writes cannot be undone.</remarks>
    public async Task<SmartPipeMetricsSnapshot> ForEachAsync(
        Func<PipelineResult<TOutput>, CancellationToken, ValueTask> onResult,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onResult);
        var run = await StartAsync(cancellationToken).ConfigureAwait(false);
        Exception? primary = null;
        var inHandler = false;
        try
        {
            await foreach (var output in run.Outputs.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                inHandler = true;
                await onResult(output.Result, cancellationToken).ConfigureAwait(false);
                inHandler = false;
            }
        }
        catch (Exception error)
        {
            primary = error;
        }

        await FinishConsumptionAsync(run, primary, inHandler, earlyExit: false).ConfigureAwait(false);
        return run.Metrics;
    }

    private static async ValueTask FinishConsumptionAsync(
        PipelineRun<TOutput> run, Exception? primary, bool inHandler, bool earlyExit)
    {
        List<Exception>? secondary = null;
        if ((primary is not null || earlyExit) && run.State is PipelineRunState.Running or PipelineRunState.Draining)
        {
            // A full Wait channel cannot finish once its only reader leaves.
            try { await run.AbortAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception abortError) { (secondary ??= []).Add(abortError); }
        }

        try { await run.Completion.ConfigureAwait(false); }
        catch (Exception error)
        {
            // Completion owns terminal errors, including any wrapped by the channel.
            if (!inHandler && !(earlyExit && run.Completion.IsCanceled))
                primary = error;
            else if (!run.Completion.IsCanceled && !ReferenceEquals(error, primary))
                (secondary ??= []).Add(error);
        }

        try { await run.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error)
        {
            // Some cleanup failures are reported by both Completion and DisposeAsync.
            AddDistinctCleanupError(error, primary, ref secondary);
        }

        RuntimeCleanup.ThrowCombined(primary is null ? null : ExceptionDispatchInfo.Capture(primary),
            (IReadOnlyList<Exception>?)secondary ?? []);
    }

    private static void AddDistinctCleanupError(Exception error, Exception? primary, ref List<Exception>? secondary)
    {
        if (Contains(primary, error) || secondary?.Exists(prior => Contains(prior, error)) == true)
            return;
        if (error is AggregateException aggregate && aggregate.InnerExceptions.Count > 0)
        {
            foreach (var inner in aggregate.InnerExceptions)
                AddDistinctCleanupError(inner, primary, ref secondary);
            return;
        }
        (secondary ??= []).Add(error);

        static bool Contains(Exception? prior, Exception candidate) =>
            ReferenceEquals(prior, candidate)
            || prior is AggregateException group && group.InnerExceptions.Any(inner => Contains(inner, candidate));
    }

#pragma warning disable RS0026 // The final SP220-02 contract freezes both optional-token overloads.
    /// <summary>Starts a run using a generated run identifier and no activation services.</summary>
    /// <param name="cancellationToken">Cancellation token linked to startup and the run.</param>
    /// <returns>The ready runtime-created run.</returns>
    public Task<PipelineRun<TOutput>> StartAsync(
        CancellationToken cancellationToken = default) =>
        StartAsync(
            new PipelineActivationContext(Key, Guid.NewGuid()),
            cancellationToken);

    /// <summary>Starts a run with an explicit activation context.</summary>
    /// <param name="context">Per-run identity and borrowed activation dependencies.</param>
    /// <param name="cancellationToken">Cancellation token linked to startup and the run.</param>
    /// <returns>The run after initialization, Running state, and started-event acceptance.</returns>
    public async Task<PipelineRun<TOutput>> StartAsync(
        PipelineActivationContext context,
        CancellationToken cancellationToken = default)
    {
        var operation = StartDeferred(context, cancellationToken);
        try
        {
            await operation.Ready.ConfigureAwait(false);
            return operation.Run;
        }
        catch (Exception readyError)
        {
            var failure = ExceptionDispatchInfo.Capture(readyError);
            try
            {
                await operation.Completion.ConfigureAwait(false);
            }
            catch (Exception completionError)
            {
                failure = ExceptionDispatchInfo.Capture(completionError);
            }

            try
            {
                await operation.Run.DisposeAsync().ConfigureAwait(false);
            }
            catch when (operation.Completion.IsFaulted || operation.Completion.IsCanceled)
            {
                // The owned completion already carries activation/runtime cleanup failures.
            }

            failure.Throw();
            throw;
        }
    }
#pragma warning restore RS0026

    internal PipelineStartOperation<TOutput> StartDeferred(
        PipelineActivationContext context,
        CancellationToken cancellationToken)
    {
        var plan = PrepareActivation(context, cancellationToken);
        return PipelineStartOperation<TOutput>.Start(plan, context, cancellationToken);
    }

    private PipelineExecutionPlan<TInput, TOutput> PrepareActivation(
        PipelineActivationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.PipelineKey != Key)
        {
            throw new ArgumentException(
                $"Activation context key '{context.PipelineKey}' does not match definition key '{Key}'.",
                nameof(context));
        }

        if (context.RunId == Guid.Empty)
            throw new ArgumentException("RunId must not be empty.", nameof(context));

        cancellationToken.ThrowIfCancellationRequested();
        var plan = GetExecutionPlan();
        if (plan.RequiresServices && context.Services is null)
        {
            throw new InvalidOperationException(
                $"Pipeline '{Key}' requires activation services.");
        }

        if (!plan.IsReusable && !_startClaim.TryClaim())
        {
            throw new InvalidOperationException(
                $"Pipeline definition '{Key}' is single-use and has already been activated.");
        }

        return plan;
    }

    private static ReadOnlyCollection<PipelineStageMetadata> CreateMetadata(
        IPipelineStageDescriptor[] stages)
    {
        var metadata = new PipelineStageMetadata[stages.Length];
        for (var index = 0; index < stages.Length; index++)
            metadata[index] = stages[index].Metadata;

        return Array.AsReadOnly(metadata);
    }
}

internal sealed class PipelineStartClaim
{
    private int _claimed;

    public bool TryClaim() => Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;
}
