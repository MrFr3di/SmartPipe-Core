# Transforms

`SmartPipe.Extensions.Transforms` contains `CompositeTransform<T>`,
`ConditionalTransform<T>`, `CompressionTransform`, `FilterTransform<T>`, and the
reflection-free `RuleValidationTransform<T>`.

`CompositeTransform<T>` must initialize successfully before transformation. It
initializes once, rolls partial initialization back in reverse order, short-circuits
terminal results, and disposes acquired children once in reverse order. Filter
predicates receive the caller token; `&`, `|`, and `!` short-circuit. Rules freeze
on initialization or first execution. Compression supports Brotli and GZip and
observes cancellation before work.

## Composing a reusable pipeline

The typed delegates and source batching examples below require the
[2.4.0 development packages](releases/2.4.0.md#reusable-transforms-and-batches).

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

### Start small and grow the pipeline

Use `FromSingle(new("sample"), () => 42)` for one item per activation and
`FromEnumerable(new("rows"), () => rows)` for synchronous input. These
are methods on `TransformPipeline`. Choose an asynchronous source for I/O.
Use `WhereNotNull(new("present"))` for nullable references or nullable value
types. It narrows the output type and reports a filtered result for null.
`Tap` and `TapAsync` run an action and forward the payload on success.
The callback is an ordinary stage and can fail. A retry or a second run
can repeat application side effects.

To batch after processing, connect two definitions using
`first.ReadValuesAsync().BatchAsync(100)` as the second source. Each run
has its own capacity, cancellation and trace identity. Only successful
payloads cross this boundary. See the [complete example](recipes/compiled-examples.md)
and [strict result operations](recipes/bounded-output.md#choose-a-terminal-operation).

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

The [PostgreSQL example](https://github.com/MrFr3di/SmartPipe-Core/blob/integration/2.4.0/tests/Consumers/Scenarios/postgresql-dapper-composition/StreamingBatches.cs)
writes batches through Dapper and streams the committed rows into binary COPY.
Each sink has its own commit boundary. For native applications, check the
[provider-specific AOT requirements](aot-compatibility.md) before choosing a sink.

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
