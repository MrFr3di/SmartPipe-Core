# SmartPipe.Core

[![NuGet version](https://img.shields.io/nuget/v/SmartPipe.Core)](https://www.nuget.org/packages/SmartPipe.Core)
[![NuGet downloads](https://img.shields.io/nuget/dt/SmartPipe.Core)](https://www.nuget.org/packages/SmartPipe.Core)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![CI on main](https://github.com/MrFr3di/SmartPipe-Core/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/MrFr3di/SmartPipe-Core/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](https://github.com/MrFr3di/SmartPipe-Core/blob/main/LICENSE)

**Typed, in-process streaming pipelines for .NET 10.**

Connect an asynchronous source to a chain of typed transformations. Read
results with `await foreach`, write to a sink, or do both. Use SmartPipe for
background jobs, API ingestion, database imports and native app data flows.

![SmartPipe connects a source to typed stages, an optional sink and an output reader.](https://raw.githubusercontent.com/MrFr3di/SmartPipe-Core/integration/2.4.0/docs/images/pipeline.svg)

- **Flow control** · Bound queues, apply backpressure and tune worker concurrency.
- **Resilience** · Configure retries, timeouts and circuit breakers per stage.
- **Operations** · Track runs with metrics and traces, then drain work on shutdown.

[Install](#install) · [Quick start](#quick-start) · [Packages](#package-ecosystem) · [Stable docs](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/index.md) · [2.4.0 preview](https://github.com/MrFr3di/SmartPipe-Core/blob/integration/2.4.0/docs/index.md)

## Install

Create a console app with the .NET 10 SDK. In an existing project, run just the last command.

```bash
dotnet new console -n SmartPipeDemo -f net10.0
cd SmartPipeDemo
dotnet package add SmartPipe.Core
```

## Quick start

This example works with stable 2.3.1 and the 2.4.0 preview. Replace `Program.cs` with the following code.

```csharp
using SmartPipe.Core;

var input = Enumerable.Range(1, 3).ToAsyncEnumerable();
var twice = PipelineTransformer.FromFunc<int, int>(
    static (value, _) => ValueTask.FromResult(value * 2));

await using var run = PipelineBuilder
    .From(PipelineSource.FromAsyncEnumerable(input))
    .Transform(twice)
    .WithRuntimeOptions(new PipelineRuntimeOptions { MaxConcurrency = 1 })
    .Run();

await foreach (var result in run.ReadResultsAsync())
{
    if (result.IsSuccess)
        Console.WriteLine(result.Value);
    else if (result.IsFailure)
        Console.Error.WriteLine($"Failed item {result.TraceId}");
}

await run.Completion;
```

Use `dotnet run` to print **2**, **4** and **6** on separate lines.
One worker preserves input order.

> **Read results before awaiting completion.** A full output queue can block the
> pipeline until the reader makes room.

### Filter and map in 2.4.0

With the **development build** of `SmartPipe.Extensions.Transforms`, the same
pipeline model supports named delegate stages and automatic cleanup. This
example prints `4`, `16` and `36`.

```csharp
using SmartPipe.Core;
using SmartPipe.Extensions.Transforms;

var pipeline = TransformPipeline.FromEnumerable(
        new PipelineKey("even-squares"), static () => Enumerable.Range(1, 6))
    .Where(new("even"), static n => n % 2 == 0)
    .Select(new("square"), static n => n * n)
    .Build();

using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
await foreach (var square in pipeline.ReadValuesAsync(limit.Token))
    Console.WriteLine(square);
```

[Run the 2.4.0 examples from source](https://github.com/MrFr3di/SmartPipe-Core/blob/integration/2.4.0/docs/recipes/compiled-examples.md) · [Build a reusable definition](https://github.com/MrFr3di/SmartPipe-Core/blob/integration/2.4.0/docs/architecture/pipeline-definition-model.md#build-a-reusable-definition)

## Package ecosystem

Start with `SmartPipe.Core`. Add only the integrations you use and keep all
SmartPipe packages on the same version. The guides below follow `main`.

| Task | Packages and guides |
| --- | --- |
| Read or write data | [JSON, CSV, HTTP and SQL](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/getting-started.md#choose-the-integration-package) · [PostgreSQL](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/postgresql.md) |
| Process a stream | [Transforms](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/transforms.md) · [Channels](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/channels.md) |
| Run a background service | [Dependency injection](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/dependency-injection.md) · [Hosting](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/hosting.md) · [Health checks](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/health-checks.md) |
| Diagnose a slow pipeline | [Backpressure](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/recipes/bounded-output.md) · [Metrics](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/observability.md) · [OpenTelemetry](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/opentelemetry.md) |
| Handle failures | [Retries and dead letters](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/recipes/retry-timeout-deadletter.md) · [Testing](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/recipes/testing-pipelines.md) |

## Documentation

**2.4.0 preview** · [Native UI](https://github.com/MrFr3di/SmartPipe-Core/blob/integration/2.4.0/docs/recipes/native-ui.md) · [Cookbook and API selection](https://github.com/MrFr3di/SmartPipe-Core/blob/integration/2.4.0/docs/recipes/cookbook.md) · [Production checklist](https://github.com/MrFr3di/SmartPipe-Core/blob/integration/2.4.0/docs/recipes/production.md) · [Upgrade from 2.3.1](https://github.com/MrFr3di/SmartPipe-Core/blob/integration/2.4.0/docs/migration/2.4.0-integration-packages.md)

- [Package reference](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/reference/packages.md) lists dependencies and [Native AOT and trimming support](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/aot-compatibility.md) for each integration.
- [Runtime contracts](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/runtime-contracts.md) cover ownership, shutdown and failure handling. Your application owns durable storage, replay and idempotency.
- [Changelog](https://github.com/MrFr3di/SmartPipe-Core/blob/main/CHANGELOG.md) and [upgrade guides](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/reference/compatibility/README.md) cover published releases.
- [API lookup](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/reference/api-overview.md) explains how to check signatures against your installed version. For coding agents, see [API selection](https://github.com/MrFr3di/SmartPipe-Core/blob/integration/2.4.0/docs/reference/api-selection.md) and [llms.txt](https://github.com/MrFr3di/SmartPipe-Core/blob/integration/2.4.0/docs/llms.txt) in the 2.4.0 checkout.

[Contributing](https://github.com/MrFr3di/SmartPipe-Core/blob/main/CONTRIBUTING.md) · [Support](https://github.com/MrFr3di/SmartPipe-Core/blob/main/SUPPORT.md) · [Versioning](https://github.com/MrFr3di/SmartPipe-Core/blob/main/VERSIONING.md) · [Report a vulnerability privately](https://github.com/MrFr3di/SmartPipe-Core/blob/main/SECURITY.md)
