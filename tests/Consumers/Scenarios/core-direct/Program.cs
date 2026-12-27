using SmartPipe.Core;

var key = new PipelineKey("consumer-core-direct");
var definition = PipelineDefinitionBuilder
    .From(key, PipelineComponent.RuntimeOwned<IPipelineSource<int>>(CreateSource))
    .Transform(
        new PipelineStageKey("double"),
        PipelineComponent.RuntimeOwned<IPipelineTransformer<int, int>>(CreateTransformer))
    .WithRuntimeOptions(new PipelineRuntimeOptions { OutputCapacity = 1 })
    .Build();

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
await using var run = await definition.StartAsync(deadline.Token);
var values = new List<int>();
await foreach (var result in run.ReadResultsAsync())
{
    if (!result.IsSuccess)
        throw new InvalidOperationException($"Unexpected result {result.Kind}");

    values.Add(result.Value);
}

await run.Completion;

static ValueTask<IPipelineSource<int>> CreateSource(
    PipelineActivationContext context,
    CancellationToken cancellationToken) =>
    ValueTask.FromResult<IPipelineSource<int>>(PipelineSource.FromAsyncEnumerable(Values()));

static ValueTask<IPipelineTransformer<int, int>> CreateTransformer(
    PipelineActivationContext context,
    CancellationToken cancellationToken) =>
    ValueTask.FromResult<IPipelineTransformer<int, int>>(
        PipelineTransformer.FromFunc<int, int>(
            static (value, _) => ValueTask.FromResult(value * 2)));

static async IAsyncEnumerable<int> Values()
{
    yield return 1;
    yield return 2;
    yield return 3;
    await Task.CompletedTask;
}

// Consumer assertions
if (definition.GetFlowWarnings(willReadOutputs: false) is not [{ Code: "SPF001" }]
    || definition.GetFlowWarnings(willReadOutputs: true).Count != 0)
    return 1;

if (run.PipelineKey != key || run.RunId == Guid.Empty || !values.SequenceEqual([2, 4, 6]))
    return 1;

Console.WriteLine("CONSUMER_OK core-direct");
return 0;
