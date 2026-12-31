# Bounded Output

Use bounded output when a caller reads `PipelineRun<T>.Outputs` and wants the
output stream to apply backpressure. The typed runtime uses automatic output
capacity when `OutputCapacity = null`: the nullable public option is preserved
for compatibility, and the runtime uses the bounded default capacity for typed
runs with or without a sink.

The output channel is single-reader by contract. Callers that need fan-out
must implement it explicitly (for example by reading outputs and re-publishing
through their own dispatcher).

Default `OutputPolicy` is `SuppressSuccessWhenSinkAttached`.

The sink still receives successful items. The default policy omits their
success results from the output channel. Failures, filtered items and
skipped items can still block a run without a reader. For a sink
with no output reader, use [the sink-only policy](#sink-only-pipeline).

Use `EmitAll` only when the caller actively consumes `PipelineRun<T>.Outputs`.

For **2.3.1**, start with [reading outputs during a run](#consume-outputs-while-the-run-is-active)
or [running with a sink only](#sink-only-pipeline). The definition inspection,
flow warnings and convenience terminal methods in this guide target
[2.4.0](../releases/2.4.0.md).

## Inspect a definition before starting

`definition.EffectiveOutputCapacity` includes the automatic channel capacity.
`definition.EmitsOutput(PipelineResultKind.Failure)` checks the configured
policy before channel drops. `definition.CanBlockOnOutput` indicates that
at least one result kind can fill a channel configured to wait. It cannot
detect whether a consumer is attached. Lossy modes can still emit results
when this property is false. These checks do not activate any components.

### Check the intended reader before activation

Call `GetFlowWarnings` on a typed definition. Pass `true` only if a reader
will consume results **while the run is active**. Reading after waiting for
completion can leave a writer blocked. For a service that only waits for
completion, check the configuration before opening any connections.

```csharp
var warnings = definition.GetFlowWarnings(willReadOutputs: false);
foreach (var warning in warnings)
    Console.Error.WriteLine($"{warning.Code} {warning.Message}");

if (warnings.Any(w => w.Code == "SPF001"))
    throw new InvalidOperationException("This service requires a concurrent output reader.");
```

| Stable code | Risk | Action |
|---|---|---|
| `SPF001` | Emission is enabled, the channel waits when full and no concurrent reader is planned. | Drain results during the run. For sink-only work, explicitly suppress all outputs if appropriate. |
| `SPF002` | With multiple workers, a full input channel can discard items before processing. | Set `InputFullMode` to `BoundedChannelFullMode.Wait` for backpressure. |
| `SPF003` | A full output channel can discard results even after a successful sink write. | Use `Wait` with a reader. Check `OutputItemsDropped` before reconciling missing results. |
| `SPF004` | No sink is attached and the output policy suppresses successes. | If successes are needed, attach a sink or emit successes. |
| `SPF005` | A best-effort observer queue can drop events, even when a Wait timeout expires. | Use buffered reliable delivery for flush-on-completion requirements. |
| `SPF006` | The global Ignore setting overrides a critical observer or explicit fault policy. | Select `UseRegistrationPolicy` to honor each registration. |

`UsesInputChannel` is false with a single worker. This path reads directly
from the source, so configuring input drops has no effect on delivery.

Use codes for automated checks. The explanatory text can change. Warnings are
advisory and contain no application values. The check cannot observe actual
readers, predict the number of items or guarantee delivery. Policy suppression
and channel drops are separate decisions.

## Consume results with automatic cleanup

```csharp
var metrics = await definition.ForEachAsync(async (result, token) =>
{
    if (result.IsSuccess)
        await SaveAsync(result.Value, token);
    else if (result.IsFailure)
        Console.Error.WriteLine($"Failed item {result.TraceId}");
}, cancellationToken);
```

This owns one run and calls the handler sequentially in channel order.
Parallel workers may finish items out of input order. The handler receives the
caller token. It must cooperate with cancellation. A slow handler can
stall a Wait channel or cause drops with a drop mode. An exception in
the handler aborts pending work and is reported first if shutdown also
fails. For explicit drain, abort, envelope metadata or per-run services,
keep a `PipelineRun` and consume it directly.

## Consume Outputs While The Run Is Active

When output emission is active and `OutputFullMode` is `Wait`, the runtime
writes to an attached sink before it publishes a success output. If nobody
reads the output stream, the pipeline can block after a sink write succeeds and
before the next item reaches the sink.

```csharp
await using var run = PipelineBuilder
    .From(source)
    .Transform(parseStage)
    .WithRuntimeOptions(new PipelineRuntimeOptions
    {
        OutputPolicy = PipelineOutputPolicy.EmitAll,
        OutputCapacity = 256,
        OutputFullMode = BoundedChannelFullMode.Wait,
    })
    .To(sink);

await foreach (var output in run.Outputs.ReadAllAsync())
{
    if (output.Result.IsFailure)
        LogFailure(output.Result.Error);
    else if (output.Result.IsSuccess)
        Use(output.Envelope);
}

await run.Completion;
```

## Output Consumer Pipeline

For a pipeline where the caller owns the output stream, keep automatic capacity
or configure a capacity explicitly:

```csharp
await using var run = PipelineBuilder
    .From(source)
    .Transform(parseStage)
    .Run();

await foreach (var output in run.Outputs.ReadAllAsync())
{
    if (output.Result.IsSuccess)
        Use(output.Envelope);
}

await run.Completion;
```

In automatic mode, this output-only run uses bounded output backpressure.

## Sink-Only Pipeline

When the sink is the only destination and you intentionally discard **all**
item results, including failures, choose this policy explicitly. Handle
item failures through your stage policy or an observer. Run-level faults
still propagate through completion.

```csharp
await using var run = PipelineBuilder
    .From(source)
    .Transform(parseStage)
    .WithRuntimeOptions(new PipelineRuntimeOptions
    {
        OutputPolicy = PipelineOutputPolicy.SuppressAllWhenSinkAttached,
    })
    .To(sink);

await run.Completion;
```

The default suppresses only successes. With a sink, failures, filtered and
skipped results can still fill the channel. To handle just the failures,
use the following pattern.

```csharp
await using var run = PipelineBuilder
    .From(source)
    .Transform(parseStage)
    .WithRuntimeOptions(new PipelineRuntimeOptions
    {
        OutputPolicy = PipelineOutputPolicy.EmitFailuresOnlyWhenSinkAttached,
    })
    .To(sink);

await foreach (var result in run.ReadResultsAsync())
    LogFailure(result.Error);

await run.Completion;
```

## Slow Output Reader

`PipelineOutputPolicy.EmitAll` intentionally preserves output backpressure. If
the output reader is slow and `OutputFullMode = Wait`, the run can wait after a
sink write succeeds and before processing the next item:

```csharp
await using var run = PipelineBuilder
    .From(source)
    .Transform(parseStage)
    .WithRuntimeOptions(new PipelineRuntimeOptions
    {
        OutputCapacity = 16,
        OutputFullMode = BoundedChannelFullMode.Wait,
        OutputPolicy = PipelineOutputPolicy.EmitAll,
    })
    .To(sink);

await foreach (var output in run.Outputs.ReadAllAsync())
{
    await SlowStoreAsync(output);
}

await run.Completion;
```

Use this mode when output retention/backpressure is intentional. For a
sink-only pipeline without a reader, see the [sink-only policy](#sink-only-pipeline).

If a lossy `OutputFullMode` is selected, dropped output results increment
`smartpipe.output.items.dropped` and emit a best-effort `OutputDroppedEvent`.
Use `Wait` when output loss is not acceptable.

## Rules

- With sink-attached runs, either read `PipelineRun<T>.Outputs` or configure an
  output policy that suppresses enough results for the workload.
- For sink-backed pipelines, `PipelineResult.Success` means the sink write has
  completed successfully.
- Prefer `OutputFullMode.Wait` when losing outputs is not acceptable.
- Do not configure bounded output just to limit sink concurrency; sink work is
  controlled by the pipeline and stage design, not by ignoring outputs.
- Core does not contain connectors. Connector-specific backpressure belongs in
  application code, SmartPipe.Extensions, or future extension packages.

## Choose a terminal operation

| Operation on a definition | Result |
| --- | --- |
| `ForEachAsync(handler, token)` | Observe every emitted result, including item failures, and return final metrics. |
| `ReadValuesAsync(token)` | Start on enumeration and yield successful payloads in emission order. Early disposal aborts pending work and joins cleanup. |
| `ToListAsync(maxItems, token)` | Collect successes up to a nonnegative limit. The next success fails the operation without returning a partial list. |
| `CountAsync(token)` | Count successes in a checked 64-bit counter. |
| `ConsumeAsync(token)` | Drain a sink-backed run and return final metrics. |

The last four operations reject lossy active channels and suppressed failure
results before activation. Value readers require success emission as well.
They omit filtered and skipped items. A failed result raises
`PipelineItemException` with its trace ID and structured error. Treat the
error and inner exception as sensitive. Runtime faults still propagate.
Concurrent workers can emit in a different order than the source.
The collection limit bounds retained results, not provider prefetch, work
already in flight or external side effects. These checks cover Core channels
only. A provider can have its own drop or recovery policy.

## Inspect configuration before executing

`definition.Describe(willReadOutputs: true, requireOrderedResults: true)`
returns a resource-free description with stage keys, names, timeouts, retry
and breaker settings, channel capacities, output policies and warnings.
Calling it never invokes a factory or retry predicate. Keys and names come
from the application. Review them before sharing a description.

The description includes the `GetFlowWarnings` checks plus the following
advisories. These do not change runtime behavior.

| Code | Condition | Action |
| --- | --- | --- |
| `SPF007` | Multiple workers share a serialized sink. | Measure write latency before increasing concurrency. |
| `SPF008` | The caller requested ordered results with parallel workers. | Use one worker for source order. |
| `SPF010` | The shortest first retry cannot fit even if the first attempt takes zero time. | Inspect stages marked `RetryBlockedByTimeout`. Review the delay, attempt timeout and overall deadline. |

The retry check allows zero delay for full jitter. It uses the runtime's
minimum retry budget. Absence of a warning does not guarantee a retry.
External HTTP handlers, database policies, side effects, AOT compatibility
and provider batch limits require separate checks.
