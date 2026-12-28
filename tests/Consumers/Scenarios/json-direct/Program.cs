using JsonDirectConsumer;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using System.Text.Json.Serialization;
using SmartPipe.Core;
using SmartPipe.Extensions;
using SmartPipe.Extensions.Json;

var inputPath = Path.Combine(Path.GetTempPath(), $"smartpipe-json-direct-{Guid.NewGuid():N}-input.json");
var outputPath = Path.Combine(Path.GetTempPath(), $"smartpipe-json-direct-{Guid.NewGuid():N}-output.jsonl");
try
{
    await File.WriteAllTextAsync(inputPath, "[{\"Value\":42}]\n");
    var key = new PipelineKey("json-direct");
    var definition = JsonPipelineDefinitionBuilder
        .FromJsonFile(
            key,
            inputPath,
            ConsumerJsonContext.Default.ConsumerModel,
            ConsumerJsonContext.Default.ListConsumerModel,
            new JsonFileSourceOptions { Format = JsonFileFormat.Array })
        .TransformJson(
            new PipelineStageKey("json-round-trip"),
            ConsumerJsonContext.Default.ConsumerModel,
            ConsumerJsonContext.Default.ConsumerModel)
        .ToJsonFile(
            outputPath,
            ConsumerJsonContext.Default.ConsumerModel,
            ConsumerJsonContext.Default.ListConsumerModel,
            new JsonFileSinkOptions
            {
                Format = JsonFileFormat.BatchJsonLines,
                OpenMode = JsonFileOpenMode.Create,
                FlushInterval = 1,
            });

    await using var run = await definition.StartAsync();
    await run.Completion;
    var output = await File.ReadAllTextAsync(outputPath);
    if (!output.Contains("42", StringComparison.Ordinal)) return 1;
}
finally
{
    File.Delete(inputPath);
    File.Delete(outputPath);
}

var destination = new MemoryStream();
var streamDefinition = JsonPipelineDefinitionBuilder.FromJsonStream(
    new PipelineKey("json-stream"),
    static _ => ValueTask.FromResult<Stream>(new MemoryStream("{\"Value\":42}\n"u8.ToArray())),
    ConsumerJsonContext.Default.ConsumerModel,
    ConsumerJsonContext.Default.ListConsumerModel,
    new JsonFileSourceOptions { Format = JsonFileFormat.Ndjson })
    .WithRuntimeOptions(new PipelineRuntimeOptions { OutputPolicy = PipelineOutputPolicy.EmitAll })
    .ToNdjsonStream(_ => ValueTask.FromResult<Stream>(destination), ConsumerJsonContext.Default.ConsumerModel);

await using var streamRun = await streamDefinition.StartAsync();
var count = 0;
await foreach (var result in streamRun.ReadResultsAsync())
{
    if (!result.IsSuccess || result.Value?.Value != 42) return 1;
    count++;
}

await streamRun.Completion;
if (destination.CanWrite || !destination.ToArray().AsSpan().SequenceEqual("{\"Value\":42}\n"u8)) return 1;
if (count != 1) return 1;

// An invalid record must not become a default value. A real zero must survive.
var invalidCount = 0L;
var recovery = JsonPipelineDefinitionBuilder.FromJsonStream(
    new PipelineKey("json-recovery"),
    static _ => ValueTask.FromResult<Stream>(new MemoryStream("1\ninvalid\n0\n2\n"u8.ToArray())),
    ConsumerJsonContext.Default.Int32,
    ConsumerJsonContext.Default.ListInt32,
    new JsonFileSourceOptions
    {
        Format = JsonFileFormat.Ndjson,
        InvalidRecordBehavior = InvalidJsonRecordBehavior.SkipAndLog,
        MaxInvalidRecords = 1,
        OnInvalidRecord = info => invalidCount = info.InvalidRecordCount,
    },
    NullLoggerFactory.Instance).Build();

await using var replay = await recovery.StartAsync();
var recovered = new List<int>();
await foreach (var result in replay.ReadResultsAsync())
{
    if (!result.IsSuccess) return 1;
    recovered.Add(result.Value);
}
await replay.Completion;
if (invalidCount != 1 || !recovered.SequenceEqual([1, 0, 2])) return 1;

// Exercise the actual persisted envelope and replay metadata with reflection disabled.
var failed = new DeadLetterEnvelope<ConsumerModel>
{
    SchemaVersion = 1,
    PipelineId = "import",
    RunId = "original-run",
    TraceId = 901,
    StageId = "store",
    StageName = "store",
    OriginalPayload = new ConsumerModel(42),
    Metadata = MetadataBag.Empty.Set("partition", "batch-7"),
    Error = new SmartPipeError("not stored", ErrorType.Permanent),
    Attempt = 2,
    FailedAtUtc = DateTimeOffset.UnixEpoch,
};
var envelopeInfo = ConsumerJsonContext.Default.DeadLetterEnvelopeConsumerModel;
await using var exported = new MemoryStream();
var deadLetterWrite = PipelineDefinitionBuilder.From(new PipelineKey("export"),
        PipelineComponent.RuntimeOwned<IPipelineSource<DeadLetterEnvelope<ConsumerModel>>>(
            (_, _) => ValueTask.FromResult(PipelineSource.FromAsyncEnumerable(new[] { failed }.ToAsyncEnumerable()))))
    .To(JsonPipelineComponents.DeadLetterStreamSink(
        PipelineStream.WithOwnership(_ => ValueTask.FromResult<Stream>(exported), StreamOwnership.Borrowed),
        envelopeInfo));
await deadLetterWrite.ConsumeAsync();
var bytes = exported.ToArray();
if (!exported.CanWrite || bytes.Length == 0 || bytes[^1] != '\n') return 1;
var stageOptions = StageDeadLetterOptions<ConsumerModel>.FromSerializer(
    exported, new JsonLinesDeadLetterSerializer<ConsumerModel>(envelopeInfo));
if (stageOptions.Stream != exported) return 1;
var deadLetters = JsonPipelineDefinitionBuilder.FromJsonDeadLetterStream(
    new PipelineKey("json-dead-letter-stream"),
    _ => ValueTask.FromResult<Stream>(new MemoryStream(bytes, writable: false)),
    envelopeInfo,
    new DeadLetterSourceOptions { Format = JsonFileFormat.Ndjson }).Build();
await using var replayRun = await deadLetters.StartAsync();
var replayed = 0;
await foreach (var result in replayRun.ReadResultsAsync())
{
    if (!result.IsSuccess || result.Value?.Value != 42 || result.TraceId != 901) return 1;
    replayed++;
}
await replayRun.Completion;
if (replayed != 1) return 1;

// Closing a screen cancels its import. A second import must own a fresh stream.
var cancelledInput = new MemoryStream("{\"Value\":1}\n{\"Value\":2}"u8.ToArray());
using (var screen = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
{
    var callbacks = 0;
    try
    {
        await StreamImport.ReadAsync(_ => ValueTask.FromResult<Stream>(cancelledInput), (_, token) =>
        {
            callbacks++;
            screen.Cancel();
            token.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }, screen.Token);
        return 1;
    }
    catch (OperationCanceledException) when (screen.IsCancellationRequested)
    {
        if (callbacks != 1 || cancelledInput.CanRead) return 1;
    }
}

var picked = new MemoryStream("{\"Value\":7}\n{\"Value\":9}"u8.ToArray());
var sum = 0;
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var imported = await StreamImport.ReadAsync(
    _ => ValueTask.FromResult<Stream>(picked),
    (row, token) =>
    {
        token.ThrowIfCancellationRequested();
        sum += row.Value;
        return ValueTask.CompletedTask;
    }, timeout.Token);
if (sum != 16 || imported.ItemsProcessed != 2 || picked.CanRead) return 1;

try
{
    await File.WriteAllTextAsync(outputPath, "old");
    await PipelineStream.ReplaceFileAsync(outputPath, async (target, token) =>
    {
        var export = JsonPipelineDefinitionBuilder.FromNdjsonStream(
                new PipelineKey("replace"),
                _ => ValueTask.FromResult<Stream>(new MemoryStream("{\"Value\":16}"u8.ToArray())),
                ConsumerJsonContext.Default.ConsumerModel)
            .ToNdjsonStream(_ => ValueTask.FromResult(target), ConsumerJsonContext.Default.ConsumerModel);
        await export.ConsumeAsync(token);
    }, timeout.Token);
    if (await File.ReadAllTextAsync(outputPath) != "{\"Value\":16}\n") return 1;
}
finally
{
    File.Delete(outputPath);
}

Console.WriteLine("CONSUMER_OK json-direct");
return 0;

namespace JsonDirectConsumer
{
    internal sealed record ConsumerModel(int Value);

    [JsonSerializable(typeof(int))]
    [JsonSerializable(typeof(List<int>))]
    [JsonSerializable(typeof(ConsumerModel))]
    [JsonSerializable(typeof(List<ConsumerModel>))]
    [JsonSerializable(typeof(DeadLetterEnvelope<ConsumerModel>))]
    internal sealed partial class ConsumerJsonContext : JsonSerializerContext;
}
