# S12 metrics export and compatibility

`SmartPipeMetrics.ExportPrometheus()` previously returned the same text as
`ToDiagnosticText()`. The compatibility facade remains in place for
`PipelineRun.Metrics`, DI, and health-check consumers. Its snapshot, `Export()`,
`ExportJson()`, and `ToDiagnosticText()` continue to be callable. Meter
instrument names, units, and tag cardinality stay under the existing
OpenTelemetry contract.

The 28 Core metrics tests and all 27 OpenTelemetry SDK tests passed. Package
Validation ran against the published 2.2.1 package and the repository's 2.2.0
comparison. The only new suppressed diagnostic is CP0002 for
`SmartPipeMetrics.ExportPrometheus`.

A local ASP.NET Core smoke application compiled the documentation example
with `OpenTelemetry.Extensions.Hosting` 1.19.1 and
`OpenTelemetry.Exporter.Prometheus.AspNetCore` 1.19.1-beta.1. After recording
one processed item, a GET to `/metrics` returned the Prometheus 0.0.4 content
type and `smartpipe_items_processed_items_total` with value `1`. The exporter
packages were used only by the smoke application.
