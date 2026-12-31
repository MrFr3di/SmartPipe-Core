# Troubleshooting a pipeline

Start with the symptom and the metrics for **one run**. Record the package
version and the affected stage. Keep payloads, credentials and connection
strings out of diagnostic reports.

| Symptom | First check | Next step |
| --- | --- | --- |
| Completion never arrives | Is a reader draining emitted results? | [Unblock output](#completion-stalls) |
| The sink wrote data but the reader saw nothing | Which results does the output policy emit? | [Reconcile results](#results-are-missing) |
| More workers make little difference | Do workers queue behind the same sink? | [Check ordering and throughput](#throughput-or-order-changed) |
| Retries stop early | Does the next attempt fit the deadline? | [Review retry limits](#retries-stop-early) |
| Events disappear or observer faults go unnoticed | How are events buffered and faults handled? | [Check observer settings](#observer-events-are-missing) |
| Shutdown stalls or leaves partial output | Did the source stop and did the destination finish writing? | [Check shutdown](#shutdown-or-export-was-interrupted) |
| A method or type is missing | Does the installed package own it in this version? | [Check package versions](#a-type-or-method-is-missing) |

## Completion stalls

With a bounded channel in Wait mode, a writer can fill the queue and wait
for the reader. If that reader first awaits completion, neither can advance.
Read results during the run, then await completion. Use a single reader.
Even with a sink, failures can still be emitted.

See the [working example](../getting-started.md#delegate-pipeline) and
[output policies](bounded-output.md). In 2.4.0, check `SPF001` before activation.

## Results are missing

1. Check `ItemsDropped` and the input full mode. A single worker bypasses
   the input channel. With parallel workers a lossy input can discard items
   before processing.
2. Check filtered and failed results separately. A retry can add attempts
   without producing another logical result.
3. Check `OutputPolicy` and `OutputItemsDropped`. The default policy suppresses
   successes when a sink is attached. A lossy output can discard an emitted
   result after the sink has already written the item.

Reconcile committed writes before replaying data. In 2.4.0, see `SPF002`,
`SPF003` and `SPF004` in the [flow warning table](bounded-output.md#check-the-intended-reader-before-activation).
For the precise counters, see [observability](../observability.md).

## Throughput or order changed

Measure how long the sink takes to write and how long items wait for a
reader. A run serializes sink writes. Increasing concurrency can leave more
items waiting and change output order. Use one worker when source order
matters. In 2.4.0, review `SPF007` and `SPF008` with
[configuration inspection](bounded-output.md#inspect-configuration-before-executing).

## Retries stop early

Compare the retry delay and attempt limits with the remaining overall
deadline. Check the retry budget and circuit state separately. In 2.4.0,
`SPF010` identifies stages where even the shortest first delay cannot fit.
See [resilience policies](../resilience.md) and
[dead-letter handling](retry-timeout-deadletter.md) before resubmitting work.

## Observer events are missing

Check queue capacity, timeout and delivery policy. Best-effort dispatch can
drop events. Review whether the global fault setting overrides the observer's
registration. In 2.4.0, `SPF005` and `SPF006` flag these risks.
See [observer delivery](../observers.md) and [logging](../logging.md).

## Shutdown or export was interrupted

Keep draining outputs during graceful shutdown. Make sure source reads and
destination writes observe cancellation. A completed write can survive an
abort. Check the destination before retrying an export. For a local file,
2.4.0 supports [staged replacement](native-streams.md#replace-a-local-file-after-success).

See [shutdown modes](graceful-shutdown.md) and the
[legacy hosted service guidance](../migration/2.4.0-integration-packages.md#legacy-host-shutdown).

## A type or method is missing

Run `dotnet package list --include-transitive` in the application directory.
Check the resolved versions against the [API lookup guide](../reference/api-overview.md)
and [migration table](../reference/compatibility/README.md). For a CSV
`TypeLoadException`, check [CsvHelper compatibility](../migration/2.4.0-integration-packages.md#csvhelper-compatibility).
For failures after trimming, check [the package's AOT contract](../aot-compatibility.md).
