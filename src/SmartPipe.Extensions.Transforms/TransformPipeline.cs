using SmartPipe.Core;

namespace SmartPipe.Extensions.Transforms;

/// <summary>Composes reusable typed definitions from asynchronous sequences and delegates.</summary>
/// <remarks>Factories are called once per activation. Captured state remains application-owned
/// and must support the configured concurrency and any simultaneous runs.</remarks>
public static partial class TransformPipeline
{
    /// <summary>Starts a reusable definition with a fresh async sequence for each run.</summary>
    public static PipelineDefinitionBuilder<T> FromAsyncEnumerable<T>(
        PipelineKey pipelineKey,
        Func<IAsyncEnumerable<T>> sourceFactory)
    {
        ArgumentNullException.ThrowIfNull(sourceFactory);
        return PipelineDefinitionBuilder.From(
            pipelineKey,
            PipelineComponent.RuntimeOwned<IPipelineSource<T>>((context, token) =>
            {
                token.ThrowIfCancellationRequested();
                var items = sourceFactory() ?? throw new InvalidOperationException("The source factory returned null.");
                return ValueTask.FromResult(PipelineSource.FromAsyncEnumerable(
                    items, context.PipelineKey.Value, context.RunId.ToString("N")));
            }));
    }

    /// <summary>Awaits a fresh sequence factory once per run during activation.</summary>
    /// <remarks>The factory receives the activation token. Acquire disposable resources inside
    /// the iterator so that enumeration owns their lifetime, including early cancellation.</remarks>
    public static PipelineDefinitionBuilder<T> FromAsyncEnumerable<T>(
        PipelineKey pipelineKey,
        Func<CancellationToken, ValueTask<IAsyncEnumerable<T>>> sourceFactory)
    {
        ArgumentNullException.ThrowIfNull(sourceFactory);
        return PipelineDefinitionBuilder.From(
            pipelineKey,
            PipelineComponent.RuntimeOwned<IPipelineSource<T>>(async (context, token) =>
            {
                token.ThrowIfCancellationRequested();
                var items = await sourceFactory(token).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The source factory returned null.");
                token.ThrowIfCancellationRequested();
                return PipelineSource.FromAsyncEnumerable(
                    items, context.PipelineKey.Value, context.RunId.ToString("N"));
            }));
    }

    /// <summary>Builds a definition with a delegate sink for successful items.</summary>
    /// <remarks>Writes are serialized within a run. The caller owns captured resources and
    /// must handle concurrent runs. The configured output policy still applies.</remarks>
    public static PipelineDefinition<T, T> ToDelegate<T>(
        this PipelineDefinitionBuilder<T> builder,
        Func<T, CancellationToken, ValueTask> write)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.To(CreateSink(write));
    }

    /// <summary>Builds a definition with a delegate sink for successful transformed items.</summary>
    /// <remarks>Writes are serialized within a run. The caller owns captured resources and
    /// must handle concurrent runs. The configured output policy still applies.</remarks>
    public static PipelineDefinition<TInput, T> ToDelegate<TInput, T>(
        this PipelineDefinitionBuilder<TInput, T> builder,
        Func<T, CancellationToken, ValueTask> write)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.To(CreateSink(write));
    }

    private static PipelineComponent<IPipelineSink<T>> CreateSink<T>(
        Func<T, CancellationToken, ValueTask> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        return PipelineComponent.RuntimeOwned<IPipelineSink<T>>(
            (_, _) => ValueTask.FromResult(PipelineSink.FromFunc(write)));
    }

    /// <summary>Marks nonmatching items as filtered using a synchronous predicate.</summary>
    public static PipelineDefinitionBuilder<T, T> Where<T>(
        this PipelineDefinitionBuilder<T> builder,
        PipelineStageKey stageKey,
        Func<T, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(predicate);
        return builder.Transform(stageKey, PipelineComponent.RuntimeOwned<IPipelineTransformer<T, T>>(
            (_, _) => ValueTask.FromResult<IPipelineTransformer<T, T>>(
                new FilterTransform<T>(predicate))));
    }

    /// <summary>Marks nonmatching items as filtered using a synchronous predicate.</summary>
    public static PipelineDefinitionBuilder<TInput, T> Where<TInput, T>(
        this PipelineDefinitionBuilder<TInput, T> builder,
        PipelineStageKey stageKey,
        Func<T, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(predicate);
        return builder.Transform(stageKey, PipelineComponent.RuntimeOwned<IPipelineTransformer<T, T>>(
            (_, _) => ValueTask.FromResult<IPipelineTransformer<T, T>>(
                new FilterTransform<T>(predicate))));
    }

    /// <summary>Marks nonmatching items as filtered using a token-aware predicate.</summary>
    public static PipelineDefinitionBuilder<T, T> WhereAsync<T>(
        this PipelineDefinitionBuilder<T> builder,
        PipelineStageKey stageKey,
        Func<T, CancellationToken, ValueTask<bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(predicate);
        return builder.Transform(stageKey, PipelineComponent.RuntimeOwned<IPipelineTransformer<T, T>>(
            (_, _) => ValueTask.FromResult<IPipelineTransformer<T, T>>(
                new FilterTransform<T>(predicate))));
    }

    /// <summary>Marks nonmatching items as filtered using a token-aware predicate.</summary>
    public static PipelineDefinitionBuilder<TInput, T> WhereAsync<TInput, T>(
        this PipelineDefinitionBuilder<TInput, T> builder,
        PipelineStageKey stageKey,
        Func<T, CancellationToken, ValueTask<bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(predicate);
        return builder.Transform(stageKey, PipelineComponent.RuntimeOwned<IPipelineTransformer<T, T>>(
            (_, _) => ValueTask.FromResult<IPipelineTransformer<T, T>>(
                new FilterTransform<T>(predicate))));
    }

    /// <summary>Maps each payload using a synchronous selector.</summary>
    public static PipelineDefinitionBuilder<T, TResult> Select<T, TResult>(
        this PipelineDefinitionBuilder<T> builder,
        PipelineStageKey stageKey,
        Func<T, TResult> selector)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(selector);
        return builder.Transform(stageKey, PipelineComponent.RuntimeOwned<IPipelineTransformer<T, TResult>>(
            (_, _) => ValueTask.FromResult<IPipelineTransformer<T, TResult>>(
                PipelineTransformer.FromFunc<T, TResult>((item, _) => ValueTask.FromResult(selector(item))))));
    }

    /// <summary>Maps each payload using a synchronous selector.</summary>
    public static PipelineDefinitionBuilder<TInput, TResult> Select<TInput, T, TResult>(
        this PipelineDefinitionBuilder<TInput, T> builder,
        PipelineStageKey stageKey,
        Func<T, TResult> selector)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(selector);
        return builder.Transform(stageKey, PipelineComponent.RuntimeOwned<IPipelineTransformer<T, TResult>>(
            (_, _) => ValueTask.FromResult<IPipelineTransformer<T, TResult>>(
                PipelineTransformer.FromFunc<T, TResult>((item, _) => ValueTask.FromResult(selector(item))))));
    }

    /// <summary>Maps each payload using a token-aware selector.</summary>
    public static PipelineDefinitionBuilder<T, TResult> SelectAsync<T, TResult>(
        this PipelineDefinitionBuilder<T> builder,
        PipelineStageKey stageKey,
        Func<T, CancellationToken, ValueTask<TResult>> selector)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(selector);
        return builder.Transform(stageKey, PipelineComponent.RuntimeOwned<IPipelineTransformer<T, TResult>>(
            (_, _) => ValueTask.FromResult<IPipelineTransformer<T, TResult>>(
                PipelineTransformer.FromFunc<T, TResult>(selector))));
    }

    /// <summary>Maps each payload using a token-aware selector.</summary>
    public static PipelineDefinitionBuilder<TInput, TResult> SelectAsync<TInput, T, TResult>(
        this PipelineDefinitionBuilder<TInput, T> builder,
        PipelineStageKey stageKey,
        Func<T, CancellationToken, ValueTask<TResult>> selector)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(selector);
        return builder.Transform(stageKey, PipelineComponent.RuntimeOwned<IPipelineTransformer<T, TResult>>(
            (_, _) => ValueTask.FromResult<IPipelineTransformer<T, TResult>>(
                PipelineTransformer.FromFunc<T, TResult>(selector))));
    }
}
