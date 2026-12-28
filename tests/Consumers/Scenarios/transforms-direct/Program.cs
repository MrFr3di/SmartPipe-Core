using SmartPipe.Core;
using SmartPipe.Extensions.Transforms;

var transform = new RuleValidationTransform<int>().Require(static value => value == 42, "unexpected value");
await transform.InitializeAsync();
var result = await transform.TransformAsync(ProcessingEnvelope<int>.Create(42));
if (!result.IsSuccess || result.Value != 42)
    return 1;

var definition = TransformPipeline.FromAsyncEnumerable(
        new PipelineKey("totals"),
        static () => Enumerable.Range(1, 5).ToAsyncEnumerable()
            .BatchAsync(2, TimeSpan.FromMinutes(1)))
    .Where(new("nonempty"), static batch => batch.Count > 0)
    .Select(new("sum"), static batch => batch.Sum())
    .WithRuntimeOptions(new PipelineRuntimeOptions { OutputCapacity = 1 })
    .Build();

if (!definition.CanBlockOnOutput || definition.EffectiveOutputCapacity != 1
    || !definition.EmitsOutput(PipelineResultKind.Success))
    return 1;

using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
await using var run = await definition.StartAsync(limit.Token);
var totals = new List<int>();
await foreach (var output in run.ReadResultsAsync(limit.Token))
{
    if (!output.IsSuccess)
        return 1;
    totals.Add(output.Value);
}
await run.Completion;
if (!totals.SequenceEqual([3, 7, 5]))
    return 1;

var sizes = new List<int>();
var bounded = TransformPipeline.FromAsyncEnumerable<IReadOnlyList<int>>(
        new PipelineKey("bounded"),
        static token =>
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Enumerable.Range(1, 5).ToAsyncEnumerable()
                .BatchBySizeAsync(maxItems: 3, maxSize: 5, sizeSelector: static n => n));
        })
    .Select(new("weight"), static batch => batch.Sum())
    .ToDelegate((weight, _) =>
    {
        sizes.Add(weight);
        return ValueTask.CompletedTask;
    });
var metrics = await bounded.ForEachAsync(
    static (_, _) => throw new InvalidOperationException("Unexpected output"), limit.Token);
if (metrics.ItemsProcessed != 4 || !sizes.SequenceEqual([3, 3, 4, 5]))
    return 1;

var tapped = new List<int>();
var input = TransformPipeline.FromEnumerable<int?>(new("rows"), static () => [1, null, 2, 3])
    .WhereNotNull(new("present"))
    .Tap(new("observe"), tapped.Add)
    .Build();
var batches = TransformPipeline.FromAsyncEnumerable(new("batches"), () => input.ReadValuesAsync().BatchAsync(2))
    .Select(new("sum"), static batch => batch.Sum())
    .Build();
if (!(await batches.ToListAsync(2, limit.Token)).SequenceEqual([3, 3]) || !tapped.SequenceEqual([1, 2, 3]))
    return 1;

Console.WriteLine("CONSUMER_OK transforms-direct");
return 0;
