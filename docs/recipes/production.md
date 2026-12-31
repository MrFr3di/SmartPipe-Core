# Configure and operate a pipeline

Start with the [configuration defaults](../configuration.md). Capture a
baseline with the real input sizes, destination and failure policy. The
values below are starting points for an experiment, not throughput targets.

## Choose a starting configuration

| Workload | Settings to try | Verify first |
| --- | --- | --- |
| Ordered stream | One worker, output capacity 32, Wait | One worker bypasses the input queue. Keep one active reader. |
| Independent network requests | Four workers, input and output capacity 64, Wait | The provider permits four concurrent requests and out-of-order results are acceptable. |
| Large batches | One worker, output capacity 1, Wait | Limit batch size at the source. One queued batch can retain many large records. |
| Sink with a failure reader | `EmitFailuresOnlyWhenSinkAttached` | Consume failures throughout the run. Count filtered and skipped records separately. |
| Sink with no reader | `SuppressAllWhenSinkAttached` | Account for item failures elsewhere. Run faults still need to be observed. |

For the network case, pass these options to `WithRuntimeOptions` before
building or starting the pipeline. Both full modes default to Wait.

```csharp
var options = new PipelineRuntimeOptions
{
    MaxConcurrency = 4,
    InputCapacity = 64,
    OutputCapacity = 64
};
```

Worker count limits concurrent item processing. It does not enforce a
requests-per-second quota or bound all detached timed attempts.
With a sink, the default policy still emits failures, filtered and skipped
results. A slow reader can block subsequent writes even when successes are
suppressed. [Choose a result policy](bounded-output.md#sink-only-pipeline)
before increasing capacities. If a drop mode is intentional, test which
records can be lost and how you will detect them.

## Measure before increasing concurrency

1. **Establish a baseline.** Fix the input, warm up the process, then measure
   successful items per second, p95 and p99 end-to-end latency, allocations
   per item, peak memory and memory retained after drain. Record attempted
   and committed writes separately.
2. **Change one variable.** Compare one, two and four workers with the same
   queue sizes and input. Record retries, terminal failures, drops, connection
   pool waits and sink write latency. Repeat runs to see normal variation.
3. **Isolate the bottleneck.** Compare the real destination with a recording
   sink and a fast reader, then slow the reader separately. One run serializes
   sink writes. Extra workers can increase queueing without increasing writes
   per second. A larger queue absorbs a burst but cannot fix sustained overload.
4. **Check memory under pressure.** For example, 64 queued results retaining
   256 KiB each account for about 16 MiB of payload alone. Add input buffers,
   active workers, provider prefetch, observer queues and late attempts.
   Channel capacities count items. They do not enforce a byte budget.
5. **Keep the smallest configuration that meets the service objective.**
   Repeat with a burst, a dependency timeout and a shutdown. Check that work
   drains, memory settles and the destination has the expected records.

Use [metrics and tracing](../observability.md) to correlate slowdowns.
Run [the repository benchmarks](https://github.com/MrFr3di/SmartPipe-Core/tree/main/benchmarks)
on comparable hardware if you need to isolate library costs.

## Before deployment

- [ ] **Version and platform.** Verify the [package set](../reference/packages.md),
  target runtime and [AOT contract](../aot-compatibility.md) on the actual device or host.
- [ ] **Admission.** Confirm ordering, queue capacities and reader ownership.
  On 2.4.0, inspect [`Describe` and the flow warnings](bounded-output.md#inspect-configuration-before-executing)
  before activation. A clean description cannot prove an external provider will keep up.
- [ ] **Failures.** Simulate a bad record, exhausted retries, a failed sink write
  and a timeout near commit. Make replay idempotent and avoid multiplicative
  retries across the pipeline, provider and HTTP handler.
- [ ] **Privacy.** Restrict and rotate dead-letter storage. Check telemetry for
  payloads, credentials and high-cardinality dimensions.
- [ ] **Shutdown.** Exercise [graceful drain and cancellation](graceful-shutdown.md)
  with a full queue. Verify disposal of owned resources and continued usability
  of borrowed resources.
- [ ] **Recovery.** Restart with a checkpoint, reconcile committed effects,
  replay only the intended records and verify the resulting counts.

For an unexpected count or stalled completion, use the [symptom guide](troubleshooting.md).
