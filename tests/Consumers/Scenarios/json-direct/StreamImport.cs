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
        var definition = JsonPipelineDefinitionBuilder.FromJsonStream(
                new PipelineKey("local-import"), openRead,
                ConsumerJsonContext.Default.ConsumerModel,
                ConsumerJsonContext.Default.ListConsumerModel,
                new JsonFileSourceOptions
                {
                    Format = JsonFileFormat.Ndjson,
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
