using SmartPipe.Core;
using SmartPipe.Extensions;
using SmartPipe.Extensions.Json;

namespace JsonDirectConsumer;

internal static class StreamImport
{
    internal static Task<SmartPipeMetricsSnapshot> ReadAsync(
        Func<CancellationToken, ValueTask<Stream>> openRead,
        Func<ConsumerModel, CancellationToken, ValueTask> accept,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accept);
        var definition = JsonPipelineDefinitionBuilder.FromNdjsonStream(
                new PipelineKey("local-import"), openRead,
                ConsumerJsonContext.Default.ConsumerModel,
                new JsonFileSourceOptions
                {
                    MaxRecordSizeBytes = 64 * 1024,
                })
            .WithRuntimeOptions(new PipelineRuntimeOptions { OutputCapacity = 8 })
            .Build();

        return definition.ForEachAsync((result, token) =>
        {
            if (!result.IsSuccess || result.Value is null)
                throw new InvalidDataException($"Unexpected import result {result.Kind}");
            return accept(result.Value, token);
        }, cancellationToken);
    }
}
