# Graceful shutdown

Use the typed `PipelineRun<T>` lifecycle methods to choose how much work the
runtime should finish before stopping.

## Graceful drain

`DrainAsync` is the graceful path. It stops accepting new source items at the
next source boundary, waits for already accepted work, and throws
`TimeoutException` if the supplied timeout elapses.

This example deliberately discards per-item results. Use it when the sink
and your failure policy account for every outcome. If the application needs
item failures, [drain the results concurrently](bounded-output.md#sink-only-pipeline)
from startup through shutdown. The default policy can still emit failures.

```csharp
await using var run = PipelineBuilder
    .From(source)
    .Transform(stage)
    .WithRuntimeOptions(new PipelineRuntimeOptions
    {
        OutputPolicy = PipelineOutputPolicy.SuppressAllWhenSinkAttached
    })
    .To(sink);

// When the application requests shutdown:
var drain = await run.TryDrainAsync(TimeSpan.FromSeconds(30), shutdownToken);
if (drain.Status is PipelineDrainStatus.TimedOutStillRunning
    or PipelineDrainStatus.CancelledByCaller)
    await run.CancelAsync();

await run.Completion;
```

`TryDrainAsync` reports a status instead of throwing on a drain timeout.
The example escalates a cancelled wait or a timeout to cooperative cancellation.
`Completion` still reports cancellation or a run fault. The drain timeout
does not bound the time a non-cooperative component can take to stop.

Drain cancels the source-read token. Cooperative sources blocked inside
`MoveNextAsync` can stop promptly; non-cooperative awaits may still need to
return on their own. Use `CancelAsync` or `AbortAsync` when shutdown must
interrupt stages, sinks, processing, or output readers too.

Drain is safe to request after `Completion`, including for factory-created runs
whose scope has already been disposed. `TryDrainAsync` reports
`AlreadyCompleted`; `DrainAsync` is an idempotent no-op.

## Cooperative cancellation

`CancelAsync` requests cooperative cancellation. The run state becomes
`Cancelled`, the linked runtime token is cancelled, and the output channel is
completed with `OperationCanceledException`.

```csharp
await run.CancelAsync();

try
{
    await run.Completion;
}
catch (OperationCanceledException)
{
    // Expected during cooperative shutdown.
}
```

## Immediate abort

`AbortAsync` is the fastest stop path. It marks the run as `Aborted` and
completes outputs with `OperationCanceledException`. Use it when graceful drain
or cooperative cancellation is not appropriate.

```csharp
await run.AbortAsync();
```

## Dispose

`DisposeAsync` is idempotent. Disposing a running typed run cancels the runtime
and disposes runtime-owned source, transformer, sink, and observer components
once. Prefer an explicit drain or cancel first when the caller needs to observe
the shutdown reason.
