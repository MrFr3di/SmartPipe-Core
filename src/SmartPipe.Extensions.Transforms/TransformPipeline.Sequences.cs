using SmartPipe.Core;

namespace SmartPipe.Extensions.Transforms;

public static partial class TransformPipeline
{
    /// <summary>Creates one payload per activation. The factory owns any captured resources.</summary>
    public static PipelineDefinitionBuilder<T> FromSingle<T>(PipelineKey pipelineKey, Func<T> itemFactory)
    {
        ArgumentNullException.ThrowIfNull(itemFactory);
        return FromEnumerable<T>(pipelineKey, () => [itemFactory()]);
    }

    /// <summary>Enumerates a fresh synchronous sequence incrementally on each run.</summary>
    /// <remarks>Enumeration is synchronous. Use an asynchronous source for blocking I/O.</remarks>
    public static PipelineDefinitionBuilder<T> FromEnumerable<T>(PipelineKey pipelineKey, Func<IEnumerable<T>> sourceFactory)
    {
        ArgumentNullException.ThrowIfNull(sourceFactory);
        return FromAsyncEnumerable(pipelineKey, () =>
            (sourceFactory() ?? throw new InvalidOperationException("The source factory returned null.")).ToAsyncEnumerable());
    }

    /// <summary>Runs a synchronous action as a stage and forwards the same payload. For asynchronous work use TapAsync.</summary>
    public static PipelineDefinitionBuilder<T, T> Tap<T>(
        this PipelineDefinitionBuilder<T> builder, PipelineStageKey stageKey, Action<T> action) =>
        builder.Select(stageKey, Observe(action));

    /// <summary>Runs a synchronous action as a stage and forwards the same payload. For asynchronous work use TapAsync.</summary>
    public static PipelineDefinitionBuilder<TInput, T> Tap<TInput, T>(
        this PipelineDefinitionBuilder<TInput, T> builder, PipelineStageKey stageKey, Action<T> action) =>
        builder.Select(stageKey, Observe(action));

    /// <summary>Awaits an action as a stage and forwards the same payload on success.</summary>
    public static PipelineDefinitionBuilder<T, T> TapAsync<T>(
        this PipelineDefinitionBuilder<T> builder, PipelineStageKey stageKey, Func<T, CancellationToken, ValueTask> action) =>
        builder.SelectAsync(stageKey, ObserveAsync(action));

    /// <summary>Awaits an action as a stage and forwards the same payload on success.</summary>
    public static PipelineDefinitionBuilder<TInput, T> TapAsync<TInput, T>(
        this PipelineDefinitionBuilder<TInput, T> builder, PipelineStageKey stageKey, Func<T, CancellationToken, ValueTask> action) =>
        builder.SelectAsync(stageKey, ObserveAsync(action));

    /// <summary>Filters null references and passes non-null values to the next stage.</summary>
    public static PipelineDefinitionBuilder<T?, T> WhereNotNull<T>(
        this PipelineDefinitionBuilder<T?> builder, PipelineStageKey stageKey) where T : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Transform(stageKey, NonNull<T?, T>(static item => item!));
    }

    /// <summary>Filters null references and passes non-null values to the next stage.</summary>
    public static PipelineDefinitionBuilder<TInput, T> WhereNotNull<TInput, T>(
        this PipelineDefinitionBuilder<TInput, T?> builder, PipelineStageKey stageKey) where T : class
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Transform(stageKey, NonNull<T?, T>(static item => item!));
    }

    /// <summary>Filters empty nullable values and unwraps present values.</summary>
    public static PipelineDefinitionBuilder<T?, T> WhereNotNull<T>(
        this PipelineDefinitionBuilder<T?> builder, PipelineStageKey stageKey) where T : struct
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Transform(stageKey, NonNull<T?, T>(static item => item.GetValueOrDefault()));
    }

    /// <summary>Filters empty nullable values and unwraps present values.</summary>
    public static PipelineDefinitionBuilder<TInput, T> WhereNotNull<TInput, T>(
        this PipelineDefinitionBuilder<TInput, T?> builder, PipelineStageKey stageKey) where T : struct
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Transform(stageKey, NonNull<T?, T>(static item => item.GetValueOrDefault()));
    }

    private static Func<T, T> Observe<T>(Action<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return item =>
        {
            action(item);
            return item;
        };
    }

    private static Func<T, CancellationToken, ValueTask<T>> ObserveAsync<T>(Func<T, CancellationToken, ValueTask> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return async (item, token) =>
        {
            await action(item, token).ConfigureAwait(false);
            return item;
        };
    }

    private static PipelineComponent<IPipelineTransformer<TIn, T>> NonNull<TIn, T>(Func<TIn, T> unwrap) =>
        PipelineComponent.RuntimeOwned<IPipelineTransformer<TIn, T>>(
            (_, _) => ValueTask.FromResult<IPipelineTransformer<TIn, T>>(new NonNullTransform<TIn, T>(unwrap)));

    private sealed class NonNullTransform<TIn, T>(Func<TIn, T> unwrap) : IPipelineTransformer<TIn, T>
    {
        public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public ValueTask<StageResult<T>> TransformAsync(ProcessingEnvelope<TIn> envelope, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult(envelope.Payload is null
                ? StageResult<T>.Filtered()
                : StageResult<T>.Success(unwrap(envelope.Payload)));
        }
    }
}
