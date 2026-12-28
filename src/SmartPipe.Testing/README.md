# SmartPipe.Testing

Framework-neutral helpers for tests that use `SmartPipe.Core`. The package depends only on Core and is intended for test projects.

## Installation

```bash
dotnet package add SmartPipe.Testing
```

`TestActivation.Create("orders")` creates a fresh context with the exact key and a new run ID. `SourceReader.ReadEnvelopesAsync(source, maxItems, token)` collects envelopes in order, preserving their identity and metadata. It throws when the source yields an item beyond the explicit maximum.

Initialize and dispose the source in the test. The reader disposes only the enumerator; pass a cancellation token if the source may wait for another item at the limit.

## Exercise a pipeline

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
