# SmartPipe.Extensions.OpenTelemetry

Exporter-neutral OpenTelemetry registration for SmartPipe pipeline diagnostics.

## Installation

```bash
dotnet package add SmartPipe.Extensions.OpenTelemetry
```

`SmartPipe.Core` owns its telemetry emission through the .NET diagnostics APIs:

- a `Meter` named `SmartPipe.Core` (see `SmartPipeDiagnostics.MeterName`);
- an `ActivitySource` named `SmartPipe.Core` (see `SmartPipeDiagnostics.ActivitySourceName`).

This package does **not** emit telemetry itself. It registers those existing
sources into the standard OpenTelemetry builder so the application decides how
signals are collected and exported.

## Usage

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
    .WithMetrics(metrics => metrics.AddOtlpExporter())
    .WithTracing(tracing => tracing.AddOtlpExporter())
    .AddSmartPipeInstrumentation();
```

These packages remain application-owned: `SmartPipe.Extensions.OpenTelemetry`
itself depends only on `SmartPipe.Core` and
`OpenTelemetry.Api.ProviderBuilderExtensions`.

`AddSmartPipeInstrumentation` is the only public API. It:

- null-checks the builder and returns the exact same builder instance;
- registers `AddMeter(SmartPipeDiagnostics.MeterName)` for metrics;
- registers `AddSource(SmartPipeDiagnostics.ActivitySourceName)` for tracing;
- does not build providers, does not start background work, does not create
  additional `Meter`/`ActivitySource` instances;
- does not select an exporter or configure resources, samplers, views,
  processors, or readers.

Repeated successful calls on the same `IServiceCollection` produce one logical
SmartPipe registration for metrics and one for tracing. Different service
collections remain independent. Retrying on the same collection after an
OpenTelemetry configuration callback threw is not supported.

## Emission vs registration vs export

| Concern | Owner |
|---|---|
| Emitting metrics and activities | `SmartPipe.Core` |
| Registering SmartPipe sources with OpenTelemetry | `SmartPipe.Extensions.OpenTelemetry` |
| Selecting and configuring exporters (OTLP, Console, Prometheus, vendor) | Application |

The production dependency surface is `SmartPipe.Core` and
`OpenTelemetry.Api.ProviderBuilderExtensions` only. No exporter, SDK hosting
integration, or instrumentation package is referenced by this package; an
application can change its exporter without rebuilding SmartPipe packages.

## Exporters

Any application-owned composition is valid: no exporter, OTLP, Console,
Prometheus, or a vendor exporter. OTLP is the recommended neutral production
example. For Prometheus scraping, use a compatible
`OpenTelemetry.Exporter.Prometheus.AspNetCore` in the host and map its scraping
endpoint. [Prometheus setup](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/opentelemetry.md#prometheus-scraping)

OpenTelemetry .NET automatic instrumentation environment variables may
interoperate with the same sources, but they remain an optional, experimental
application concern; they are not part of this package's API or its
compatibility promise, and no profiler or startup hook dependency is added.
