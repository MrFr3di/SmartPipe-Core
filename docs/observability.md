# Observability

SmartPipe.Core exposes in-process diagnostics through immutable metric
snapshots and .NET `Meter` instruments. These signals are observational. They
describe the current run state, but they are not synchronization primitives and
do not provide durable delivery, exactly-once processing, or external exporter
configuration by themselves.

## Metrics recorder

`SmartPipeMetricsRecorder` owns mutable metric state. It updates counters and
current-state values through `Interlocked` and `Volatile` operations, so callers
do not mutate public counter fields directly.

The compatibility `SmartPipeMetrics` facade now exposes read-only properties and
mutation methods such as `RecordProcessed`, `RecordFailed`, `RecordRetry`,
`RecordFiltered`, `RecordItemDropped`, `RecordOutputDropped`,
`RecordObserverEventDropped`, `RecordDeadLetter`, `UpdateQueueDepths`,
`UpdateQueueSize`, and `UpdateSmoothing`.

## Snapshots

`SmartPipeMetrics.CaptureSnapshot()` and
`SmartPipeMetricsRecorder.CaptureSnapshot()` return an immutable
`SmartPipeMetricsSnapshot`.

Snapshot fields include:

- `ItemsProcessed`
- `ItemsFailed`
- `ItemsFiltered`
- `ItemsDropped`
- `OutputItemsDropped`
- `ObserverEventsDropped`
- `ItemsRetried` counts retry executions started by this run. A scheduled retry
  cancelled during backoff or rejected before invocation contributes zero.
  The same rule applies to `smartpipe.items.retried`. Use `RetryScheduledEvent`
  to observe planned retries.
- `ItemsDeadLettered`
- `InputQueueDepth`
- `OutputQueueDepth`
- `LastStageLatencyMs`
- `LastActivityAtUtc`
- `LastProcessedAtUtc`

Compatibility export fields such as `duplicates_filtered`, `retries`,
`items_dropped`, `output_items_dropped`, `observer_events_dropped`,
`avg_latency_ms`, `smooth_latency_ms`, `smooth_throughput`, `queue_size`, and
`pool_hit_rate` remain available through `Export()`, `ExportJson()`, and
`ToDiagnosticText()`.

`ToDiagnosticText()` produces a diagnostic snapshot for logs and support dumps.
Use it to replace `ExportPrometheus()` when migrating to 2.3.0. To configure
Prometheus scraping, register an OpenTelemetry exporter in the application
host. [OpenTelemetry exporter setup](opentelemetry.md#prometheus-scraping)

Snapshots are point-in-time samples. Under concurrent updates, individual values
may come from adjacent moments, so snapshots are suitable for reporting and
health checks, not for coordinating pipeline lifecycle.

Queue depths are sampled from the runtime channel readers when those readers can
report counts. They are observational, point-in-time values; a depth of zero can
mean that the channel is empty or that no countable channel is active for the
current execution path.

## Meter instruments

Stable diagnostic source names are published as constants on
`SmartPipeDiagnostics`:

- `SmartPipeDiagnostics.MeterName` — meter name for all SmartPipe runtime
  metrics.
- `SmartPipeDiagnostics.ActivitySourceName` — activity source name for all
  SmartPipe runtime activities.

Meter name:

```text
SmartPipe.Core
```

ActivitySource name:

```text
SmartPipe.Core
```

`SmartPipeMeter.Name` remains as an alias of `SmartPipeDiagnostics.MeterName`.
External tooling that needs the exact source names (for example an
OpenTelemetry `AddMeter`/`AddSource` registration) must use these constants
instead of hard-coded strings.

Starting with 2.3.0, Core sets `ActivityStatusCode.Error` without a status
description on failed or cancelled run activities and failed transform
activities. The original exception and structured failure details are available
through the caller-facing run, output and dead-letter contracts. Activity tags
still carry the documented pipeline and item identifiers.

The `Pipeline.Run` status follows the terminal run state after observer flush
and component cleanup. A cleanup exception that faults the run produces
`Error` even if all transforms succeeded. A handled item failure may still
leave the run `Completed` with status `Ok`.

Current instruments:

- `smartpipe.items.processed` counter, unit `items`
- `smartpipe.items.failed` counter, unit `items`
- `smartpipe.items.filtered` counter, unit `items`
- `smartpipe.items.dropped` counter, unit `items`
- `smartpipe.output.items.dropped` counter, unit `items`
- `smartpipe.observer.events.dropped` counter, unit `events`
- `smartpipe.items.retried` counter, unit `items`
- `smartpipe.items.deadlettered` counter, unit `items`
- `smartpipe.items.duplicates_filtered` counter, unit `items`
- `smartpipe.stage.duration` histogram, unit `ms`
- `smartpipe.sink.duration` histogram, unit `ms`

Allowed low-cardinality metric dimensions are `pipeline_id`, `stage_id`,
`outcome`, and `error_type`.

Runs started from a `PipelineDefinition` (including DI-registered and hosted
pipelines) and legacy builders with an explicit `WithPipelineId` tag every
measurement with `smartpipe.pipeline_id`, so several pipelines in one process
produce separate series. Legacy builders without an explicit id generate a
unique id per run; their measurements stay untagged to avoid unbounded
cardinality.

The pipeline id is a metric dimension, so it must name a stable logical
pipeline. Do not derive it per run, per message, per tenant, or from user data:
every distinct value creates new time series. SmartPipe does not hash or
truncate ids. When an OpenTelemetry SDK cardinality limit is exceeded, further
series are aggregated into an overflow series; totals stay correct but the
per-pipeline breakdown is lost.

Meter measurements must not include high-cardinality dimensions such as
`run_id`, `trace_id`, `exception_message`, `payload_value`, or `raw_payload`.

`run_id` and `trace_id` may appear on Activity tags for debugging and tracing,
but they must not be used as metric dimensions by default.
