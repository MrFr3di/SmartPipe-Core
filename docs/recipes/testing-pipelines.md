# Testing Pipelines

Prefer small typed pipeline tests that use real sources, transformers, sinks,
and observers. Avoid sleeping for timing-sensitive behavior when a clock or
channel signal can make the test deterministic.

## Source helper package

Test projects can reference `SmartPipe.Testing` to create a fresh
`PipelineActivationContext` and collect source envelopes without a test
framework or provider dependency:

```csharp
var activation = TestActivation.Create("orders-test");
await using IPipelineSource<int> source = CreateSource(activation);
await source.InitializeAsync(cancellationToken);
var envelopes = await SourceReader.ReadEnvelopesAsync(source, 32, cancellationToken);
Assert.Equal(expectedTraceId, envelopes[0].TraceId);
```

Choose a finite `maxItems` for the scenario. The helper checks one pull beyond
the limit to distinguish an exact-length stream from overflow, so pass a token
when the source can wait there. The caller owns source initialization and
disposal; the helper disposes its enumerator. If reading and enumerator cleanup
both fail, it reports both in that order.

## Test a bounded run

```csharp
using SmartPipe.Core;
using SmartPipe.Testing;

using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
await using var input = new ControlledSource<int>(capacity: 1);
await using var sink = new RecordingSink<int>(maxItems: 1);
var observer = new RecordingObserver(maxEvents: 32);
var definition = PipelineDefinitionBuilder.From(new("orders"), PipelineComponent.Borrowed<IPipelineSource<int>>(input))
    .WithObserver(observer)
    .WithRuntimeOptions(new PipelineRuntimeOptions { OutputCapacity = 1, OutputPolicy = PipelineOutputPolicy.EmitAll })
    .To(PipelineComponent.Borrowed<IPipelineSink<int>>(sink));

await input.WriteAsync(42, limit.Token);
input.TryComplete();
var report = await TestPipelineRunner.RunAsync(definition, maxResults: 1, limit.Token);
if (report.SuccessCount != 1 || sink.Snapshot().Single().Payload != 42 || observer.OverflowCount != 0)
    throw new InvalidOperationException("Unexpected delivery.");
```

The runner drains the configured outputs and joins the run. The first
emitted result beyond the bound aborts it. Runtime faults and cancellation
propagate. A stage failure emitted as data stays in `report.Results`.
An output policy may hide successes. Compare `report.Metrics` and
`sink.Snapshot()` with the emitted counts.

| Test task | Helper |
| --- | --- |
| Supply data or fail after queued input | `ControlledSource<T>.WriteAsync`, `WriteEnvelopeAsync` and `TryComplete(error)` |
| Observe sink backpressure | Await `BlockingSink<T>.FirstWrite.WaitAsync(token)` and call `Release()` |
| Fail after a finite input prefix | `new FailingSource<int>([1, 2], error)` |
| Fail writes after one success | `new FailingSink<int>(error, successfulWrites: 1)` |
| Assert the original envelopes | `RecordingSink<T>.Snapshot()` returns the accepted envelopes. Extra writes fail. |
| Inspect delivered events | `RecordingObserver.Snapshot()` retains a bounded prefix. Check `OverflowCount` and runtime observer drops. |

Start the reader before writing more than the source capacity. Supply a
test deadline to both sides. Snapshots keep references to the original
payloads and exceptions, which may contain sensitive data. Use new helpers
per test and dispose borrowed components after the run.

## Cancel a blocked write

Use the sink signal to control the order of events. A separate deadline
bounds the test if a regression prevents the first write.

```csharp
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
await using var source = new ControlledSource<int>(1);
await using var blocked = new BlockingSink<int>();
var pipeline = PipelineDefinitionBuilder.From(new("cancel"), PipelineComponent.Borrowed<IPipelineSource<int>>(source))
    .To(PipelineComponent.Borrowed<IPipelineSink<int>>(blocked));
var running = TestPipelineRunner.RunAsync(pipeline, maxResults: 1, cancel.Token);
await source.WriteAsync(42, deadline.Token);
var entered = await blocked.FirstWrite.WaitAsync(deadline.Token);
cancel.Cancel();
try
{
    await running.WaitAsync(deadline.Token);
    throw new InvalidOperationException("Expected cancellation.");
}
catch (OperationCanceledException) when (running.IsCanceled && !deadline.IsCancellationRequested)
{
    // The test observed the requested cancellation before its deadline.
}
```

For retry scheduling use a controllable `TimeProvider` through the Core
clock contract. A write gate synchronizes work independently of virtual
time. Assert both the output and completion task when directly using
`StartAsync`. Keep provider-specific tests in the integration project.
