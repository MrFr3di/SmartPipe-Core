# SmartPipe.Extensions.Transforms

Composable transforms for SmartPipe.Core without the broad extensions facade.

## Installation

```bash
dotnet package add SmartPipe.Extensions.Transforms
```

- `CompositeTransform<T>` owns and sequences child transforms with deterministic rollback and disposal.
- `ConditionalTransform<T>` applies an owned child only when its predicate matches.
- `CompressionTransform` compresses byte arrays with Brotli or GZip.
- `FilterTransform<T>` supports synchronous, legacy task-based, and token-aware predicates.
- `RuleValidationTransform<T>` freezes reflection-free application rules before execution.

Legacy task predicates cannot cancel predicate work because their delegate has no cancellation token. Use the token-aware `Func<T, CancellationToken, ValueTask<bool>>` constructor when cancellation must reach the predicate.

## Composing a reusable pipeline

```csharp
using SmartPipe.Core;
using SmartPipe.Extensions.Transforms;

var definition = TransformPipeline.FromAsyncEnumerable(
        new PipelineKey("orders"),
        static () => Enumerable.Range(1, 5).ToAsyncEnumerable())
    .Where(new("even"), static id => id % 2 == 0)
    .Select(new("format"), static id => $"Order {id}")
    .Build();

await using var run = await definition.StartAsync();
await foreach (var result in run.ReadResultsAsync())
{
    if (result.IsSuccess)
        Console.WriteLine(result.Value);
    else if (result.IsFailure)
        Console.Error.WriteLine($"Failed item {result.TraceId}");
}
await run.Completion;
```

The source factory runs once per activation. Return a fresh sequence and
observe the enumeration token. Each delegate stage requires a unique key.
A rejected predicate produces a filtered result. Use `WhereAsync` and
`SelectAsync` for callbacks that take a cancellation token and return
a `ValueTask`. The delegates use the default stage failure policy. Use
`Transform` for stage-specific retry, timeout or dead-letter policies.
Captured application state must support the configured concurrency.

### Asynchronous activation and sinks

When configuration must be fetched before reading, pass a factory of type
`Func<CancellationToken, ValueTask<IAsyncEnumerable<T>>>`. The factory runs
during activation with its cancellation token. Acquire disposable resources
inside the iterator and use `await using` so an early stop releases them.
For example, given `LoadIdsAsync` returning `Task<int[]>` and a
`ValueTask SaveAsync(int id, CancellationToken token)` method,

```csharp
var import = TransformPipeline.FromAsyncEnumerable<int>(
        new PipelineKey("import-ids"),
        async token => (await LoadIdsAsync(token)).ToAsyncEnumerable())
    .Where(new("positive"), static id => id > 0)
    .ToDelegate(SaveAsync);

var metrics = await import.ForEachAsync((result, _) =>
{
    if (result.IsFailure)
        Console.Error.WriteLine($"Failed item {result.TraceId}");
    return ValueTask.CompletedTask;
}, cancellationToken);
```

`ToDelegate` receives successful payloads serially within a run. Concurrent
runs can invoke the same delegate concurrently. The application owns the
captured state. A sink exception faults the run. Core does not retry the
write. `ForEachAsync` consumes the results allowed by the output policy
and returns final metrics. If its callback fails, the run aborts and any
completed external side effects remain visible.

## Batching before admission

```csharp
var batches = TransformPipeline.FromAsyncEnumerable(
    new PipelineKey("import"),
    () => ReadOrdersAsync().BatchAsync(500, TimeSpan.FromSeconds(2)));
```

The builder accepts sinks for `IReadOnlyList<Order>`, including Dapper
batch commands and PostgreSQL binary COPY. Set provider limits accordingly.
Each batch is one input, with one trace identity and one logical outcome.
Keep row identifiers in your data for reconciliation. The `maxItems` limit
counts items. Use `BatchBySizeAsync` for an additional cumulative size limit.

- Omit the interval to batch without a timer. Normal completion emits a
  nonempty tail once. Membership is read-only and the original objects
  remain shared.
- The interval starts at the first item of a batch. An item observed at
  or after the deadline starts the next batch. Slow consumers can
  delay delivery. The timed path allows one outstanding source read.
  Early disposal cancels and joins that read, so sources must cooperate.
- Cancellation and source faults do not flush a partial batch. Drain stops
  the source and finishes batches already accepted by Core. Rows still
  being collected are outside that boundary. For a required final batch,
  complete the upstream sequence normally and keep consuming outputs.
- Checkpoint only after confirmed writes. A successful batch cannot make
  an external operation exactly once.

### Limit a batch by total size

```csharp
using System.Text;

var batches = lines.BatchBySizeAsync(
    maxItems: 500,
    maxSize: 64 * 1024,
    sizeSelector: static line => (long)Encoding.UTF8.GetByteCount(line) + 1,
    maxDelay: TimeSpan.FromSeconds(2));
```

Here each string represents an already formatted UTF-8 line plus one LF
byte. Choose units that include framing and escaping for your protocol.
The size selector runs once per measured item. A batch closes immediately
at either limit. If another item would exceed the remaining size, it
starts the next batch without a second measurement. That next collection
interval begins when the consumer asks for the batch. At most one extra
item or outstanding read is held. An item larger than the whole limit or
a negative measurement raises `InvalidDataException`. Zero-size items
still count toward `maxItems`. This budget excludes object overhead,
source buffering and other in-flight batches.

## Synchronous inputs and side effects

Use `FromSingle(key, () => item)` or `FromEnumerable(key, () => items)`
for synchronous producers. Each run invokes the factory once. Acquire fresh
enumerables for concurrent runs. For blocking I/O use an asynchronous source.

`WhereNotNull(new("present"))` filters nulls and narrows nullable values and
references in one stage. `Tap` and `TapAsync` observe and forward the same
payload. A thrown exception uses the stage failure policy. Side effects can
overlap across workers and cannot be undone. Pass asynchronous callbacks to
`TapAsync` so their completion and exceptions are observed.

For collections, use .NET 10 LINQ before admission. Each child then gets
its own trace identity. For example, given an `IAsyncEnumerable<object?>`
factory named `ReadAsync`,

```csharp
var import = TransformPipeline.FromAsyncEnumerable(
    new PipelineKey("ids"),
    () => ReadAsync().OfType<int[]>().SelectMany(static ids => ids));
```

## Batch after a transform

Use the first definition as a lazy stream of successful values. The second
pipeline owns the enumeration and applies backpressure to the first.

```csharp
var clean = TransformPipeline.FromEnumerable<int?>(
        new PipelineKey("ids"), static () => [1, null, 2, 3])
    .WhereNotNull(new("present"))
    .Build();

var totals = TransformPipeline.FromAsyncEnumerable(
        new PipelineKey("batches"), () => clean.ReadValuesAsync().BatchAsync(2))
    .Select(new("sum"), static batch => batch.Sum())
    .Build();

var values = await totals.ToListAsync(maxItems: 2); // 3, 3
```

These are two runs. The second has new trace IDs, metadata, lineage and
metrics. Carry row identifiers in the payload if they must survive grouping.
Both runs must support reuse to repeat the operation. A failure result in
the first run faults the source of the second. An unfinished batch is
discarded. An early stop in the second run stops the first and joins its
cleanup. Already accepted batches can have committed external side effects.
