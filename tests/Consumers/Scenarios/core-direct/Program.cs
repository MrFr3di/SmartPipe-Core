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

var originalOutput = Console.Out;
using var output = new StringWriter();
try
{
    Console.SetOut(output);
    await RunQuickStartAsync();
}
finally
{
    Console.SetOut(originalOutput);
}

if (output.ToString() != $"2{Environment.NewLine}4{Environment.NewLine}6{Environment.NewLine}")
    return 1;

Console.WriteLine("CONSUMER_OK core-direct");
return 0;

static async Task RunQuickStartAsync()
{
    var input = Enumerable.Range(1, 3).ToAsyncEnumerable();
    var twice = PipelineTransformer.FromFunc<int, int>(
        static (value, _) => ValueTask.FromResult(value * 2));

    await using var run = PipelineBuilder
        .From(PipelineSource.FromAsyncEnumerable(input))
        .Transform(twice)
        .WithRuntimeOptions(new PipelineRuntimeOptions { MaxConcurrency = 1 })
        .Run();

    await foreach (var result in run.ReadResultsAsync())
    {
        if (result.IsSuccess)
            Console.WriteLine(result.Value);
        else if (result.IsFailure)
            Console.Error.WriteLine($"Failed item {result.TraceId}");
    }

    await run.Completion;
}
