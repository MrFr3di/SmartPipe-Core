# OpenTelemetry

`SmartPipe.Extensions.OpenTelemetry` registers the diagnostics sources that
`SmartPipe.Core` already emits into the standard OpenTelemetry builder. Core
remains the single owner of telemetry emission; this package never creates a
second telemetry pipeline, never selects an exporter, and never rewrites metric
or activity names.

## Installation

```bash
dotnet package add SmartPipe.Extensions.OpenTelemetry
```

## Registration

This example uses the OpenTelemetry 1.20.0 SDK and OTLP exporter.
Install them in the application and keep their versions aligned with
the adapter's `OpenTelemetry.Api.ProviderBuilderExtensions` dependency.
Review [attribute limits in OpenTelemetry 1.20](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.20.0/RELEASENOTES.md#1200)
if the application configures custom limits.

```text
dotnet package add OpenTelemetry.Extensions.Hosting --version 1.20.0
dotnet package add OpenTelemetry.Exporter.OpenTelemetryProtocol --version 1.20.0
```

```csharp
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using SmartPipe.Extensions.OpenTelemetry;

var services = new ServiceCollection();

services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics.AddOtlpExporter())   // application-owned exporter
    .WithTracing(tracing => tracing.AddOtlpExporter())
    .AddSmartPipeInstrumentation();
```

`AddSmartPipeInstrumentation(this IOpenTelemetryBuilder)`:

- null-checks the builder and returns the same instance;
- registers `SmartPipeDiagnostics.MeterName` with the meter provider builder
  and `SmartPipeDiagnostics.ActivitySourceName` with the tracer provider
  builder;
- does not build a provider, start background work, create `Meter` or
  `ActivitySource` instances, select exporters, or configure resource, sampler,
  view, processor, or reader settings.

The package depends only on `SmartPipe.Core` and
`OpenTelemetry.Api.ProviderBuilderExtensions`. Exporters (OTLP, Console,
Prometheus, vendor), the OpenTelemetry SDK, and its hosting integration remain
application-owned. The Prometheus exporter currently ships as a prerelease in
OpenTelemetry .NET; it stays an optional, application-owned interoperability
path outside this package's compatibility promise. SmartPipe does not promise
support for any specific backend or vendor.

## Prometheus scraping

In an ASP.NET Core host, reference `OpenTelemetry.Extensions.Hosting` and a
compatible `OpenTelemetry.Exporter.Prometheus.AspNetCore` package. Register the
exporter and map the endpoint in the host.

```csharp
using OpenTelemetry.Metrics;
using SmartPipe.Extensions.OpenTelemetry;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics.AddPrometheusExporter())
    .AddSmartPipeInstrumentation();

var app = builder.Build();
app.MapPrometheusScrapingEndpoint();
app.Run();
```

Configure Prometheus to scrape the application's `/metrics` endpoint. For a
local diagnostic snapshot, use `PipelineRun.Metrics.ToDiagnosticText()`.

## Automatic instrumentation

Manual SDK registration, as shown above, is the supported path. OpenTelemetry
.NET auto-instrumentation environment variables may observe the same
`SmartPipe.Core` sources, but they remain an optional, experimental
application concern. They are not part of this package's API, its
compatibility promise, or its NativeAOT contract, and no profiler or startup
hook dependency is added.

## Idempotency and failure contract

Repeated successful calls on the same `IServiceCollection` produce one logical
SmartPipe registration for metrics and one for tracing. Different service
collections are independent. There is no static global registration state;
idempotency is detected from a marker descriptor stored in the current
`IServiceCollection`.

OpenTelemetry builder configuration is not a transaction SmartPipe can roll
back. If an OpenTelemetry or third-party configuration callback throws,
application composition fails. Retrying the same partially-mutated
`IServiceCollection` after such a failure is not supported, and no fake
rollback is performed.

## Collected signals

The registered meter exposes the frozen 2.2.0 instrument set:

- `smartpipe.items.processed`, `.failed`, `.filtered`, `.dropped` (unit `items`)
- `smartpipe.output.items.dropped` (unit `items`)
- `smartpipe.observer.events.dropped` (unit `events`)
- `smartpipe.items.retried`, `.deadlettered`, `.duplicates_filtered`
  (unit `items`)
- `smartpipe.stage.duration`, `smartpipe.sink.duration` (unit `ms`)

The registered activity source emits `Pipeline.Run` and `Transform` activities
with the existing operation names, status mapping, and tag set. Measurements
from runs with a stable pipeline identity (definition-based, DI-registered, or
hosted pipelines, and legacy builders with `WithPipelineId`) carry exactly one
tag, `smartpipe.pipeline_id`, so each pipeline in a process is exported as its
own series. Legacy runs with a generated identity stay zero-tag. The allowed
low-cardinality dimension ceiling and the high-cardinality prohibitions are
defined in [Observability](observability.md). Run/trace identifiers remain
activity-only data and never become metric dimensions.

## Deployability

The package is trim- and NativeAOT-compatible by contract and adds no
reflection-based runtime behavior. NativeAOT support is bounded by what the
application's own OpenTelemetry package closure supports.
