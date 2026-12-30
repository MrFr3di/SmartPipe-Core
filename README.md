# SmartPipe.Core

**Typed, bounded, in-process streaming pipelines for .NET 10.**

[![NuGet](https://img.shields.io/nuget/v/SmartPipe.Core)](https://www.nuget.org/packages/SmartPipe.Core)
[![NuGet downloads](https://img.shields.io/nuget/dt/SmartPipe.Core)](https://www.nuget.org/packages/SmartPipe.Core)
[![CI](https://github.com/MrFr3di/SmartPipe-Core/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/MrFr3di/SmartPipe-Core/actions/workflows/ci.yml)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)](#compatibility)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](https://github.com/MrFr3di/SmartPipe-Core/blob/main/LICENSE)

SmartPipe.Core runs explicit `source -> transform -> sink` pipelines inside your
process. It combines bounded channels, typed envelopes, explicit component
ownership, retry/timeout/circuit-breaker stage handling, observer events,
metrics, tracing, dead-letter records, graceful drain/cancel/abort semantics,
and a modular integration package ecosystem.

SmartPipe is not a distributed workflow engine, broker, durable queue, or
exactly-once delivery system. The runtime stays in-process and leaves durable
storage, replay after process loss, distributed coordination, and application
idempotency to the caller.

**[Run the stable example](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/getting-started.md#delegate-pipeline)** ·
[Choose a package](#package-ecosystem) · [Common tasks](#common-tasks) ·
[Troubleshooting](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/recipes/troubleshooting.md) ·
[Upgrade guides](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/reference/compatibility/README.md) · [Documentation](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/index.md)

## Highlights

- **Typed runtime model.** Sources produce `ProcessingEnvelope<T>`, transforms
  return `StageResult<T>`, sinks consume typed envelopes, and
  `PipelineRun<T>` exposes completion, state, metrics, controls, and outputs.
- **Bounded backpressure.** Input, output, and buffered-observer channels are
  bounded; wait and lossy modes are explicit and observable.
- **Explicit ownership and lifetime.** Runtime-owned, scope-owned, and borrowed
  components have different initialization and disposal contracts.
- **Reusable definitions without hidden activation.** Canonical definitions
  validate and snapshot structure without invoking factories; reusable
  definitions create fresh per-run components.
- **Failure policy in the runtime.** Retry, timeout, circuit breaker,
  dead-letter routing, and terminal failure actions are stage-level contracts.
- **Graceful lifecycle.** Drain, cancel, abort, terminal-state publication, and
  cleanup are coordinated through one run lifecycle.
- **Built-in diagnostics.** Core emits stable .NET metrics and activities;
  exporter selection remains application-owned.
- **Modular integrations.** JSON, CSV, Dapper, EF Core, Mapster, HTTP, Polly,
  DI, Hosting, HealthChecks, OpenTelemetry, PostgreSQL, and other capabilities
  live in narrow packages.
- **Compatibility is explicit.** The compatibility facade uses documented
  type forwarding/wrappers for retained 2.1.2 identities and documented
  removals where migration and recompilation are required.
- **AOT claims are scoped.** Core and several leaves have positive trim/AOT
  contracts; reflection-heavy integrations are annotated or deliberately make
  no blanket claim.

## Install

The commands below install the latest stable versions. The [first pipeline](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/getting-started.md)
runs on 2.3.1. Examples marked **2.4.0 development** need matching builds of all
referenced SmartPipe packages.

Install the runtime with the .NET 10 SDK.

```bash
dotnet package add SmartPipe.Core
```

Add only the integration packages your application needs:

```bash
dotnet package add SmartPipe.Extensions.Json
dotnet package add SmartPipe.Extensions.DependencyInjection
dotnet package add SmartPipe.Extensions.Hosting
```

Existing applications that intentionally want the broad compatibility
bundle can reference:

```bash
dotnet package add SmartPipe.Extensions
```

New applications should prefer the narrow leaf packages.

## Quick start

### Filter and map a sequence

The 2.4.0 development API below requires a matching build of
`SmartPipe.Extensions.Transforms`. The install commands above select stable packages.
For a Core-only example compatible with 2.3.1, see the next section.

```csharp
using SmartPipe.Core;
using SmartPipe.Extensions.Transforms;

var pipeline = TransformPipeline.FromEnumerable(
        new PipelineKey("even-squares"),
        static () => Enumerable.Range(1, 6))
    .Where(new("even"), static n => n % 2 == 0)
    .Select(new("square"), static n => n * n)
    .WithRuntimeOptions(new PipelineRuntimeOptions { OutputCapacity = 1 })
    .Build();

using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var metrics = await pipeline.ForEachAsync((result, _) =>
{
    if (result.IsSuccess)
        Console.WriteLine(result.Value);
    else if (result.IsFailure)
        Console.Error.WriteLine($"Failed item {result.TraceId}");
    return ValueTask.CompletedTask;
}, limit.Token);

Console.WriteLine($"Filtered {metrics.ItemsFiltered}");
```

This prints `4`, `16`, `36` and `Filtered 3`. `ForEachAsync` starts the
run, drains emitted results sequentially, observes completion and releases
the run. Use `ToDelegate` for a sink that receives successful payloads.
The default sink policy suppresses success results, so a separate result
handler can still receive failures and filtered items.

For a bounded collection, use `await pipeline.ToListAsync(3, limit.Token)`
instead of the handler. For streaming values, enumerate
`pipeline.ReadValuesAsync(limit.Token)`. Both raise `PipelineItemException`
on an emitted failure and omit filtered and skipped items. Each call starts
a separate run. Use `pipeline.Describe(willReadOutputs: true)` to check stage
settings and flow warnings without opening resources.

### Build a canonical reusable definition

With no sink, read results while the pipeline runs. Waiting for completion
first can block when the bounded output fills. This example doubles three
values with room for just one pending result.

```csharp
using SmartPipe.Core;

var key = new PipelineKey("consumer-core-direct");
var definition = PipelineDefinitionBuilder
    .From(key, PipelineComponent.RuntimeOwned<IPipelineSource<int>>(CreateSource))
    .Transform(
        new PipelineStageKey("double"),
        PipelineComponent.RuntimeOwned<IPipelineTransformer<int, int>>(CreateTransformer))
    .WithRuntimeOptions(new PipelineRuntimeOptions { OutputCapacity = 1 })
    .Build();

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
await using var run = await definition.StartAsync(deadline.Token);
var values = new List<int>();
await foreach (var result in run.ReadResultsAsync())
{
    if (!result.IsSuccess)
        throw new InvalidOperationException($"Unexpected result {result.Kind}");

    values.Add(result.Value);
}

await run.Completion;

static ValueTask<IPipelineSource<int>> CreateSource(
    PipelineActivationContext context,
    CancellationToken cancellationToken) =>
    ValueTask.FromResult<IPipelineSource<int>>(PipelineSource.FromAsyncEnumerable(Values()));

static ValueTask<IPipelineTransformer<int, int>> CreateTransformer(
    PipelineActivationContext context,
    CancellationToken cancellationToken) =>
    ValueTask.FromResult<IPipelineTransformer<int, int>>(
        PipelineTransformer.FromFunc<int, int>(
            static (value, _) => ValueTask.FromResult(value * 2)));

static async IAsyncEnumerable<int> Values()
{
    yield return 1;
    yield return 2;
    yield return 3;
    await Task.CompletedTask;
}
```

A definition is reusable only when its source, stages, and optional sink are
per-run descriptors and it retains no borrowed observer/dead-letter state.
Borrowed component instances remain caller-owned and make the definition
single-use.

### Register with DI and the Generic Host

```csharp
using SmartPipe.Extensions.DependencyInjection;
using SmartPipe.Extensions.Hosting;

var smartPipe = services.AddSmartPipe();

smartPipe
    .AddPipeline(definition)
    .RunAsHostedService(options =>
    {
        options.Order = 0;
        options.DrainTimeout = TimeSpan.FromSeconds(30);
    });
```

Each accepted DI run gets one async scope. Hosted pipelines are started in
deterministic order and stopped in reverse order.

## Common tasks

| I want to… | Start here |
| --- | --- |
| Compose stages and reuse a pipeline | [Definitions and activation](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/architecture/pipeline-definition-model.md) |
| Filter values and group them into batches | [Transforms](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/transforms.md) · [Compiled example](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/recipes/compiled-examples.md) |
| Read a stream or safely replace a local file | [Native app streams](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/recipes/native-streams.md) |
| Consume results without blocking completion | [Bounded output](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/recipes/bounded-output.md) |
| Recover from a failed stage | [Retry, timeout and dead letters](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/recipes/retry-timeout-deadletter.md) |
| Start and stop a background pipeline | [Hosting](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/hosting.md) · [Graceful shutdown](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/recipes/graceful-shutdown.md) |
| Investigate missing items or slow writes | [Troubleshooting](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/recipes/troubleshooting.md) · [Metrics](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/observability.md) |
| Reproduce cancellation or failure in a test | [Testing pipelines](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/recipes/testing-pipelines.md) |

## How it works

```mermaid
flowchart LR
    S["IPipelineSource<TInput>"] --> I["Bounded input channel"]
    I --> W["Pipeline worker(s)"]
    W --> X["Sequential typed stage chain"]
    X --> K{"Sink attached?"}
    K -->|yes| N["IPipelineSink<TOutput>"]
    K -->|no| P["Output emitter"]
    N --> P
    P --> O["PipelineRun<T>.Outputs<br/>policy-gated"]
    X -. events .-> E["Observers"]
    X -. metrics / activities .-> D[".NET diagnostics"]
    X -. failure policy .-> F["retry / timeout / circuit breaker / dead-letter"]
```

The stage chain for one envelope is sequential. `MaxConcurrency > 1` allows
multiple envelopes to be processed concurrently, so cross-envelope output order
is not guaranteed.

## Runtime contracts

| Contract | Behavior |
| --- | --- |
| Execution boundary | In-process only |
| Input/output queues | Bounded |
| Default sink-backed output | `SuppressSuccessWhenSinkAttached` |
| Output readers | One reader by contract; user code owns fan-out |
| Instance pipelines | Single-use |
| All-factory definitions | Reusable when no borrowed retained state exists |
| `DrainAsync` | Stops source intake and waits for accepted work |
| `CancelAsync` | Cooperative cancellation of source and in-flight processing |
| `AbortAsync` | Immediate-stop intent with abort precedence over ordinary cancellation |
| Cleanup | Best-effort complete; owned resources are attempted even after an earlier cleanup failure |
| Exactly-once | Not provided |
| Durable queue / crash replay | Not provided by Core |

See [Runtime contracts](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/runtime-contracts.md) for the full lifecycle,
ownership, failure-precedence, observer, and channel semantics.

## Package ecosystem

[Choose by task](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/getting-started.md#choose-the-integration-package) for provider-specific guides,
or check [direct dependencies](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/reference/packages.md) and [AOT requirements](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/aot-compatibility.md).

| Package | Responsibility | AOT / trimming contract |
| --- | --- | --- |
| `SmartPipe.Core` | Runtime, typed definitions, diagnostics | full |
| `SmartPipe.Extensions.Channels` | Read, write and merge channels | full |
| `SmartPipe.Extensions.Transforms` | Sequence factories, batching and delegate stages | full |
| `SmartPipe.Extensions.Logging` | Logging sinks | full |
| `SmartPipe.Extensions.Json` | JSON files and streams, transforms, dead-letter persistence | source-generated `JsonTypeInfo` path |
| `SmartPipe.Extensions.Csv` | Strict bounded CSV files and streams | verified, no blanket claim |
| `SmartPipe.Extensions.Dapper` | Explicit-SQL Dapper integration | explicit-SQL scoped contract |
| `SmartPipe.Extensions.EntityFrameworkCore` | Provider-neutral EF Core query sources | no blanket claim |
| `SmartPipe.Extensions.Mapster` | Mapster transforms | no blanket claim; runtime mapping is reflection/dynamic-code sensitive |
| `SmartPipe.Extensions.Polly` | Polly transform decorator | verified |
| `SmartPipe.Extensions.Http` | Streaming HTTP transport | full transport contract |
| `SmartPipe.Extensions.Http.Json` | Source-generated HTTP JSON codecs | full `JsonTypeInfo` path |
| `SmartPipe.Extensions.DependencyInjection` | Keyed DI registration and run factories | full |
| `SmartPipe.Extensions.OpenTelemetry` | Exporter-neutral diagnostics registration | verified |
| `SmartPipe.Extensions.Hosting` | Generic Host orchestration | full |
| `SmartPipe.Extensions.HealthChecks` | Pipeline liveness/readiness | full |
| `SmartPipe.Extensions.DataAnnotations` | DataAnnotations validation | reflection boundary annotated |
| `SmartPipe.Extensions.PostgreSql` | Binary COPY and LISTEN/NOTIFY | verified slim/static path |
| `SmartPipe.Testing` | Test helpers | test-only, not a runtime AOT claim |
| `SmartPipe.Extensions` | Broad compatibility facade/bundle | no blanket claim |

`SmartPipe.Extensions` has 17 direct SmartPipe dependencies and 18 SmartPipe
IDs in its closure including the facade itself. The optional PostgreSQL package
and test-only `SmartPipe.Testing` stay outside the bundle.

Leaf packages must not depend back on the broad facade.

## Version compatibility

The 2.4.0 development packages target .NET 10. For an application on
2.3.1, review the [upgrade guide](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/migration/2.4.0-integration-packages.md)
and [compatibility matrix](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/reference/compatibility/2.3.1-to-2.4.0.md).
Check skipped-record counts when importing CSV or JSON. Applications using
the CSV mapper or the facade should keep CsvHelper on 33.1.0.
If writers frequently block, measure [throughput and delivery latency](https://github.com/MrFr3di/SmartPipe-Core/blob/main/benchmarks/SmartPipe.Benchmarks/Streaming-results.md#bounded-output-under-pressure)
with your own queue sizes. See the [shutdown guidance](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/migration/2.4.0-integration-packages.md#legacy-host-shutdown)
if you use the legacy hosted service.

The [2.3.1 matrix](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/reference/compatibility/2.3.0-to-2.3.1.md)
covers the latest stable patch, including retry accounting and error handling.
The [2.3.0 compatibility matrix](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/reference/compatibility/2.2.1-to-2.3.0.md) covers API, configuration, logging, and tracing changes since 2.2.1.
It also lists [tested package combinations](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/reference/compatibility/2.2.1-to-2.3.0.md#package-combinations).

### Compatibility with 2.1.2

The immutable 2.1.2 facade baseline contains 42 relevant public identities.

| 2.2 treatment | Count |
| --- | ---: |
| Preserved through type forwarding | 23 |
| Retained physically in the compatibility facade | 13 |
| Intentionally removed | 6 |

The six deliberate removals are:

- `HttpSelector<T>`
- `HttpClientFactorySelector<T>`
- `HttpSink<T>`
- `HttpClientFactorySink<T>`
- `HttpSelectorStreamingMode`
- `PollyResilienceTransform<T>`

Consumers using those identities must migrate and recompile. Retained binary
compatibility is validated separately from source compatibility; namespace
preservation alone is not treated as binary evidence.

See the [2.1.2 → 2.2.0 migration guide](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/migration/2.2.0-integration-packages.md),
[compatibility matrix](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/reference/compatibility/2.1.2-to-2.2.0.md),
and [ADR-0004](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/adr/0004-smartpipe-2.2-breaking-migration.md).

## Lifecycle model

```text
Created -> Running
Running -> Draining -> Completed
Running -> Cancelled
Running -> Aborted
Running -> Faulted
Completed / Cancelled / Aborted / Faulted -> Disposed
```

Terminal precedence is:

```text
processing or mandatory cleanup fault
    > abort request
    > cancellation request
    > completion
```

Runtime-created components are disposed by the runtime. Borrowed components,
borrowed observers, and objects retained by dead-letter options remain
caller-owned.

## Compatibility

| Area | Support |
| --- | --- |
| Runtime target | `net10.0` |
| Repository SDK | exact SDK pinned by `global.json` |
| Core NativeAOT / trimming | positive package contract |
| Integration NativeAOT / trimming | package-specific; see package table and [AOT guide](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/aot-compatibility.md) |
| Input model | typed async sources over bounded runtime channels |
| DI / Hosting | optional leaf packages |
| Persistence | application/integration responsibility; Core is not a durable queue |
| Distributed coordination | out of scope |
| Compatibility baseline | published 2.3.1 packages for 2.4.0, immutable 2.1.2 assets for historical facade checks |

## Repository map

```text
src/                         Core, integration leaves, compatibility facade, Testing
tests/                       unit, lifecycle, integration and repository-contract tests
tests/Consumers/             packed-package source/binary/trim/NativeAOT consumers
benchmarks/                  BenchmarkDotNet release/performance evidence
docs/                        runtime, architecture, migration and subsystem guides
docs/adr/                    architecture decisions
docs/maintainers/            governance, release plans, evidence and readiness
docs/reference/               package, API and compatibility reference
eng/                         package graph, ownership, consumers, release validators
eng/baselines/2.1.2/         immutable compatibility baseline
CONTRIBUTING.md              contribution workflow
SUPPORT.md                   release-line support policy
VERSIONING.md                versioning and compatibility policy
SECURITY.md                  vulnerability reporting
```

### For coding agents

Use the [package and API catalog](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/reference/packages.json)
from the same revision as the target application. It maps each package to
its public entry points, signature files, NativeAOT contract and a tested
consumer example. Match the application's installed version before using
features shown on the development branch.

Start at [llms.txt](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/llms.txt).
The [recipe index](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/reference/recipes.json)
maps tasks to executable examples. The
[flow warning index](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/reference/diagnostics.json)
maps each warning code to its cause and a corrective action.

- [Selecting packages and checking API signatures](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/reference/api-overview.md)
- [Native app streams and cancellation](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/recipes/native-streams.md)
- [Runtime contracts](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/runtime-contracts.md)
- [Package authoring](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/contributing/package-authoring.md)

## Building from source

The repository uses the exact .NET SDK pinned in `global.json` and Microsoft
Testing Platform.

```bash
dotnet restore SmartPipe.Core.slnx --locked-mode
dotnet format SmartPipe.Core.slnx --verify-no-changes --no-restore
dotnet build SmartPipe.Core.slnx -c Release --no-restore -warnaserror
```

Run the tests for the affected projects while iterating. For example:

```bash
dotnet test --project tests/SmartPipe.Core.Tests/SmartPipe.Core.Tests.csproj -c Release --no-build
dotnet test --project tests/SmartPipe.Extensions.Tests/SmartPipe.Extensions.Tests.csproj -c Release --no-build
```

Repository/package changes also use `eng/SmartPipe.RepositoryChecks` and
packed-package consumer validation. See [CONTRIBUTING.md](https://github.com/MrFr3di/SmartPipe-Core/blob/main/CONTRIBUTING.md).

## Documentation

- [Documentation home](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/index.md) · [Getting started](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/getting-started.md) · [API lookup](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/reference/api-overview.md)
- [Runtime contracts](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/runtime-contracts.md) · [Configuration](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/configuration.md) · [Architecture](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/architecture.md)
- [Release notes, migrations and compatibility by version](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/reference/compatibility/README.md) · [Changelog](https://github.com/MrFr3di/SmartPipe-Core/blob/main/CHANGELOG.md)
- [Versioning](https://github.com/MrFr3di/SmartPipe-Core/blob/main/VERSIONING.md) · [Support](https://github.com/MrFr3di/SmartPipe-Core/blob/main/SUPPORT.md) · [Security](https://github.com/MrFr3di/SmartPipe-Core/blob/main/SECURITY.md)

## Contributing

Issues and pull requests are welcome. See [CONTRIBUTING.md](https://github.com/MrFr3di/SmartPipe-Core/blob/main/CONTRIBUTING.md).

Changes to Core lifecycle, public API, package boundaries, type forwarding,
compatibility ownership, release workflows, security boundaries, or scoped
AOT/trimming claims require proportional review and evidence.

## Security

Do not publish exploit details in a normal issue. Follow
[SECURITY.md](https://github.com/MrFr3di/SmartPipe-Core/blob/main/SECURITY.md) and use the repository's private security reporting
path when available.

## License

[MIT](https://github.com/MrFr3di/SmartPipe-Core/blob/main/LICENSE)
