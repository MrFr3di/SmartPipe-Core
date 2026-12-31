using SmartPipe.Core;

var definition = PipelineDefinitionBuilder
    .From(
        new PipelineKey("consumer-core-nativeaot"),
        PipelineComponent.RuntimeOwned<IPipelineSource<int>>(CreateSource))
    .Transform(
        new PipelineStageKey("increment"),
        PipelineComponent.RuntimeOwned<IPipelineTransformer<int, int>>(CreateTransformer))
    .Build();

if (definition.GetFlowWarnings(willReadOutputs: false) is not [{ Code: "SPF001", Message.Length: > 0 }]
    || definition.GetFlowWarnings(willReadOutputs: true).Count != 0)
    return 1;

var description = definition.Describe(willReadOutputs: true);
if (description.Stages is not [{ Key: "increment", MaxRetries: 0 }] || description.Warnings.Count != 0)
    return 1;

await using var run = await definition.StartAsync();
var value = 0;
await foreach (var output in run.Outputs.ReadAllAsync())
{
    if (output.Result.IsSuccess)
        value = output.Result.Value;
}

await run.Completion;
if (value != 42)
    return 1;

Console.WriteLine("CONSUMER_OK core-nativeaot");
return 0;

static ValueTask<IPipelineSource<int>> CreateSource(
    PipelineActivationContext context,
    CancellationToken cancellationToken) =>
    ValueTask.FromResult<IPipelineSource<int>>(
        PipelineSource.FromAsyncEnumerable(Values()));

static ValueTask<IPipelineTransformer<int, int>> CreateTransformer(
    PipelineActivationContext context,
    CancellationToken cancellationToken) =>
    ValueTask.FromResult<IPipelineTransformer<int, int>>(
        PipelineTransformer.FromFunc<int, int>(
            static (value, _) => ValueTask.FromResult(value + 1)));

static async IAsyncEnumerable<int> Values()
{
    yield return 41;
    await Task.CompletedTask;
}
