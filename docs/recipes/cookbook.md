# SmartPipe cookbook

Start with the [Core console example](../getting-started.md#delegate-pipeline)
for **2.3.1** or [run the source examples](compiled-examples.md) for
**2.4.0 development**. Keep the packages in an application on one version.
The named delegate stages, source batching and terminal helpers below are
2.4.0 features.

## Choose a processing model

| When you need | Start with | What you control |
| --- | --- | --- |
| A simple pull-based loop | `IAsyncEnumerable<T>` and `await foreach` | Enumeration, cancellation and cleanup |
| A queue between tasks | `System.Threading.Channels` | Writers, readers, full modes and completion |
| A graph with branches, joins or feedback | TPL Dataflow | Block links, scheduling and completion propagation |
| A typed sequence of stages with shared lifecycle, retries and diagnostics | SmartPipe | Sources, stage policy, concurrency, sinks and result handling |

These models compose. For example, connect an existing channel to a
[SmartPipe run](../channels.md#connect-an-existing-reader-or-writer) while
the producer keeps ownership of the writer. For recovery across process
restarts, store checkpoints and side effects outside the in-process pipeline.

## Pick an API

| Goal | Entry point | Important constraint |
| --- | --- | --- |
| Run existing source and stage instances once | [`PipelineBuilder.From`](../getting-started.md#component-pipeline) | Do not reuse instance-backed runs. |
| Build a definition once and start it many times | [`PipelineDefinitionBuilder.From`](../architecture/pipeline-definition-model.md#build-a-reusable-definition) | Use per-run factories throughout and check `IsReusable`. |
| Express a filter or mapping with delegates | [`TransformPipeline`](../transforms.md) | Give each stage a distinct key. |
| Preserve envelopes, inspect state or request drain | [`StartAsync` and `Outputs`](bounded-output.md#consume-outputs-while-the-run-is-active) | One reader drains the output during execution. |
| Observe individual failures and final metrics | [`ForEachAsync`](bounded-output.md#consume-results-with-automatic-cleanup) | The handler sees only emitted results and runs sequentially. |
| Stream successful values or count them | [`ReadValuesAsync` or `CountAsync`](bounded-output.md#choose-a-terminal-operation) | An emitted failure throws. Filtered and skipped items are omitted. |
| Materialize a small, bounded result | [`ToListAsync(maxItems)`](bounded-output.md#choose-a-terminal-operation) | The next success beyond the limit fails the operation. |
| Finish a sink-backed definition and get metrics | [`ConsumeAsync`](bounded-output.md#choose-a-terminal-operation) | Requires a sink and visible failures. |

Each terminal helper starts its own run. Calling `CountAsync` and then
`ToListAsync` on a reusable definition reads the source twice and can
repeat side effects. Count while reading or inspect metrics from the
same run when side effects matter.

## Choose a package by task

Install the package in the middle column alongside `SmartPipe.Core`.
For a complete list, including dependency and trimming requirements, use
the [package selector](../getting-started.md#choose-the-integration-package).

| Task | Package | Recipe |
| --- | --- | --- |
| Stream a picked file in a native app | `SmartPipe.Extensions.Json` | [Open one stream per run](native-streams.md) and [handle cancellation on window close](native-ui.md) |
| Validate CSV and export NDJSON | `SmartPipe.Extensions.Csv` + `SmartPipe.Extensions.Json` | [Run the streaming workload](compiled-examples.md#verify-the-package-consumer) and reconcile rejected rows before replacing the output. |
| Map and group a sequence | `SmartPipe.Extensions.Transforms` | [Filter nulls and total each batch](compiled-examples.md#try-a-bounded-transformation). The final partial batch is observable on natural completion. |
| Load PostgreSQL | `SmartPipe.Extensions.PostgreSql` | [Write COPY batches](../postgresql.md). Reconcile earlier commits before replay. |
| Process HTTP responses | `SmartPipe.Extensions.Http` or `SmartPipe.Extensions.Http.Json` | [Choose transport or JSON](../getting-started.md#data-sources-and-destinations). Set one owner for retries across the stage and HTTP handler. |
| Run a background worker | `SmartPipe.Extensions.Hosting` | [Register a hosted run](../hosting.md), then [drain it](graceful-shutdown.md) under a deadline. |
| Reproduce slow writes or cancellation | `SmartPipe.Testing` | [Drive a bounded run with controlled sources and sinks](testing-pipelines.md#test-a-bounded-run). |

## Handle failures at the right boundary

| Observation | Response |
| --- | --- |
| A value was filtered or skipped | Count it separately. The stage can intentionally produce no value. |
| A stage reports an item failure | Inspect `IsFailure` and the trace ID. Choose [retry, dead letter or escalation](retry-timeout-deadletter.md) according to the stage policy. |
| A strict terminal helper throws `PipelineItemException` | Use its trace ID to locate the failed item. Protect the original error and payload. Previously written items may already be committed. |
| The source, sink or mandatory cleanup faults | Observe `Completion` or the terminal helper. Check the destination before retrying. An interrupted write can have an unknown outcome. |
| Shutdown is requested | [Drain accepted items](graceful-shutdown.md) with the reader still active. Define when to cancel and how to reconcile partial work. |

A run can complete after reporting item failures. For a job that must
process every input, compare input, filtering, failure, drop and committed
write counts in addition to observing completion. See the [production checklist](production.md) and [troubleshooting guide](troubleshooting.md).
