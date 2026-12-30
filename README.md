# SmartPipe.Core

[![NuGet version](https://img.shields.io/nuget/v/SmartPipe.Core)](https://www.nuget.org/packages/SmartPipe.Core)
[![CI on main](https://github.com/MrFr3di/SmartPipe-Core/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/MrFr3di/SmartPipe-Core/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](https://github.com/MrFr3di/SmartPipe-Core/blob/main/LICENSE)

**Typed, in-process streaming pipelines for .NET 10.**

SmartPipe lets you connect an asynchronous source to a chain of typed
transformations. Process items as they arrive, then read the results with
`await foreach` or send them to a sink. Control concurrency and backpressure
across the pipeline, and configure retries and timeouts for each stage.

[Quick start](#quick-start) · [Packages](#package-ecosystem) · [Documentation](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/index.md) · [Upgrading](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/reference/compatibility/README.md)

## Install

Create a console app with the .NET 10 SDK. In an existing project, run just the last command.

```bash
dotnet new console -n SmartPipeDemo -f net10.0
cd SmartPipeDemo
dotnet package add SmartPipe.Core
```

## Quick start

Replace `Program.cs` with this pipeline. It doubles each number as it arrives.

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

For repeated runs, [build a reusable definition](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/architecture/pipeline-definition-model.md#typed-definitions)
with fresh components for each run.

## Package ecosystem

The quick start uses only `SmartPipe.Core`. Add the integrations your
application needs and keep all SmartPipe packages on the same version.

| Task | Packages and guides |
| --- | --- |
| Read or write data | [JSON, CSV, HTTP and SQL](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/getting-started.md#choose-the-integration-package) · [PostgreSQL](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/postgresql.md) |
| Process a stream | [Transforms](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/transforms.md) · [Channels](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/channels.md) |
| Run a background service | [Dependency injection](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/dependency-injection.md) · [Hosting](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/hosting.md) · [Health checks](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/health-checks.md) |
| Diagnose a slow pipeline | [Backpressure](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/recipes/bounded-output.md) · [Metrics](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/observability.md) · [OpenTelemetry](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/opentelemetry.md) |
| Handle failures | [Retries and dead letters](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/recipes/retry-timeout-deadletter.md) · [Testing](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/recipes/testing-pipelines.md) |

## Documentation

- [Package reference](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/reference/packages.md) lists dependencies and [Native AOT and trimming support](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/aot-compatibility.md) for each integration.
- [Runtime contracts](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/runtime-contracts.md) cover ownership, shutdown and failure handling. Your application owns durable storage, replay and idempotency.
- [Changelog](https://github.com/MrFr3di/SmartPipe-Core/blob/main/CHANGELOG.md) tracks releases. The quick start works on stable 2.3.1 and development builds of 2.4.0.
- [API lookup](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/reference/api-overview.md) explains how to check signatures against your installed version. For coding agents, start with `docs/llms.txt` in the 2.4.0 checkout.

[Contributing](https://github.com/MrFr3di/SmartPipe-Core/blob/main/CONTRIBUTING.md) · [Support](https://github.com/MrFr3di/SmartPipe-Core/blob/main/SUPPORT.md) · [Versioning](https://github.com/MrFr3di/SmartPipe-Core/blob/main/VERSIONING.md) · [Report a vulnerability privately](https://github.com/MrFr3di/SmartPipe-Core/blob/main/SECURITY.md)
