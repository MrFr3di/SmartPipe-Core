# S02 tracing privacy evidence

Core emits Activity error status without a status description when a transform
returns a failure, throws, or when a run faults or cancels. Tests check the
exported status, tags and event values with the OpenTelemetry in-memory
exporter. They also check that the source exception reaches `Completion` and
the stage exception and message reach the output error. Four assertions failed
on the original code because the exporter received an error description.
All 27 OpenTelemetry tests and all 1,587 Core tests passed after the change.

## Automatic diagnostics inventory

| Surface | Shipped diagnostic values or channel | Review scope |
| --- | --- | --- |
| Core activities | Pipeline, run, trace and stage identifiers, capacities, concurrency and status. | The S02 export tests cover failure descriptions, including a canary in an inner exception. Callers should choose identifiers suitable for telemetry. |
| Core meter and health snapshots | Counters, histograms, classifications and projected run/queue state. | The meter tag contract constrains keys. Keep caller-selected identifiers suitable for metrics and health surfaces. |
| LoggerSink | Event and optional trace ID, with caller projection in `Formatted` mode. | S01 tests cover structured state, scopes and exported logs. `Formatted` accepts the application-projected value. |
| Hosted pipelines | The canonical orchestrator and compatibility hosted service pass exceptions to `ILogger`. | Providers can export the exception and its message. Core Activity sanitization applies to a different export path. |
| JSON and dead-letter logging | Path and record metadata. Some calls pass parsing or I/O exceptions. | Providers can expose paths and exception details. Stored dead-letter messages and explicit replay remain caller-facing contracts. |
| PostgreSQL notification logging | Operation labels, classified failures and counts. | `PostgreSqlNotificationSource` uses bounded classifications for automatic logging. Review other provider and application diagnostic exporters separately. |
| HTTP transport | Response/status details are available to callers through HTTP failure objects. | HTTP client instrumentation and user providers can produce their own URI, headers and exception telemetry. |

The canary evidence covers SmartPipe's Core Activity export and the logging sink
paths tested in S01. Hosted and JSON exception logging require their own provider
policy and export tests before extending the privacy claim to those surfaces.
