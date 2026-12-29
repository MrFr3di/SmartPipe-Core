using System.Threading.Channels;
using SmartPipe.Core;

namespace SmartPipe.Extensions;

/// <summary>Connects typed pipelines to application-owned channels.</summary>
public static class ChannelPipeline
{
    /// <summary>Obtains a reader once per run and consumes it until completion or cancellation.</summary>
    /// <remarks>Sharing one reader between runs distributes items across readers.
    /// The caller owns the channel and must complete its writer to end the source normally.</remarks>
    public static PipelineDefinitionBuilder<T> FromChannel<T>(
        PipelineKey pipelineKey,
        Func<ChannelReader<T>> readerFactory)
    {
        ArgumentNullException.ThrowIfNull(readerFactory);
        return PipelineDefinitionBuilder.From(
            pipelineKey,
            PipelineComponent.RuntimeOwned<IPipelineSource<T>>((context, token) =>
            {
                token.ThrowIfCancellationRequested();
                var reader = readerFactory() ?? throw new InvalidOperationException("The channel reader factory returned null.");
                return ValueTask.FromResult(PipelineSource.FromAsyncEnumerable(
                    reader.ReadAllAsync(), context.PipelineKey.Value, context.RunId.ToString("N")));
            }));
    }

    /// <summary>Writes successful items using the channel's full mode. The caller completes the writer.</summary>
    public static PipelineDefinition<T, T> ToChannel<T>(
        this PipelineDefinitionBuilder<T> builder,
        ChannelWriter<T> writer)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.To(CreateSink(writer));
    }

    /// <summary>Writes successful transformed items using the channel's full mode. The caller completes the writer.</summary>
    public static PipelineDefinition<TInput, T> ToChannel<TInput, T>(
        this PipelineDefinitionBuilder<TInput, T> builder,
        ChannelWriter<T> writer)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.To(CreateSink(writer));
    }

    private static PipelineComponent<IPipelineSink<T>> CreateSink<T>(ChannelWriter<T> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        return PipelineComponent.RuntimeOwned<IPipelineSink<T>>(
            (_, _) => ValueTask.FromResult(PipelineSink.FromFunc<T>(
                (item, token) => BorrowedChannelWrite.WriteAsync(writer, item, token))));
    }
}
