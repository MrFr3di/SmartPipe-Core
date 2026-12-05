# S09 legacy facade migration audit

The 13 identities below are physically exported by `SmartPipe.Extensions`.
The [historical matrix](../../reference/compatibility/2.1.2-to-2.2.0.md) records
their full names and assembly ownership. The nine `obsolete-wrapper` assignment
patterns in `eng/package-ownership.json` cover those identities. A source
migration can use the canonical packages with the changes listed here.

| Legacy identity | Canonical composition | Behavior to account for |
| --- | --- | --- |
| `ISmartPipeDefinition<TInput,TOutput>` | `PipelineDefinition<TInput,TOutput>` and `PipelineKey` | The old interface exposes `PipelineId`. Registration and lookup use a typed definition and key. |
| `SmartPipeDefinition<TInput,TOutput>` | `PipelineDefinitionBuilder` and `AddPipeline(definition)` | Build and validate the graph before registration. Activation owns the per-run resources. |
| `SmartPipeDefinitionBuilder<TInput,TOutput>` | `PipelineDefinitionBuilder` and keyed DI component descriptors | Choose source, stages, sink, and runtime options explicitly. The legacy builder selects one stage and a sink by service type. |
| `ISmartPipeFactory<TInput,TOutput>` | `ISmartPipeRunFactory<TInput,TOutput>.StartAsync` | The old synchronous `Start` can return before source initialization. The canonical factory exposes asynchronous readiness and cancellation. |
| `SmartPipeFactory<TInput,TOutput>` | `ISmartPipeFactoryProvider.GetFactory` for the registered key | Replace direct construction with keyed factory resolution. Scope disposal follows each canonical run. |
| `SmartPipeHostedService<TInput,TOutput>` | `RunAsHostedService` on the keyed registration | Replace both direct constructors, including the `IOptions` constructor, with host registration and explicit stop/drain policy. |
| `SmartPipeHostedServiceOptions` | `SmartPipeHostedPipelineOptions` | Copy drain and fault policy. Select startup, stop, and completion behavior consciously when switching to the orchestrator. |
| `SmartPipeHostedFailureBehavior` | `SmartPipeHostedPipelineFailureBehavior` | The four fault modes have corresponding names. Host lifecycle and how health observes the fault follow the canonical run registry. |
| `ISmartPipeRunHealthMonitor<TInput,TOutput>` | `ISmartPipeRunObservationSource` and `ISmartPipeRunRegistry` | Replace the single current-run snapshot with keyed active and terminal observations. |
| `SmartPipeRunHealthMonitor<TInput,TOutput>` | Built-in registry and observation store fed through canonical registration | Custom `Track` calls and direct construction need redesign. The canonical observer follows registered runs. |
| `SmartPipeHealthSnapshot` | `SmartPipeRunSnapshot` and keyed pipeline observations | Map timestamps, state, limits, and metrics into the new health selection contract. The record type and constructor differ. |
| `SmartPipeHealthCheckOptions` | `SmartPipeReadinessOptions` and `SmartPipeLivenessOptions` | Compose queue pressure, freshness, and startup requirements into the relevant checks. Validate their result and status mapping. |
| `SmartPipeServiceCollectionExtensions` | `AddSmartPipe().AddPipeline(...)` followed by `RunAsHostedService`, `AddReadiness`, or `AddLiveness` | Replace the three legacy registrations together. Validate the keyed registration, readiness and stop behavior. |

The canonical registrations cover scoped disposal, multiple pipelines, startup
readiness, host shutdown, and health evaluation. The canonical DI, Hosting,
and HealthChecks suites passed 68, 103, and 119 tests respectively. Immediate synchronous startup
and user-driven registration of the legacy current-run monitor remain distinct
contracts. Keep the 13 identities together for 2.3.0. Preserve the 23 forwarders
and the convenience bundle. Continue exercising the historical binaries as
compiled.

## Direct dependency inventory

The verified 2.2.1 facade nuspec has 17 SmartPipe edges and the eight external
edges below. Each external also occurs in the nuspec of at least one package
in the existing facade closure.

| Direct edge | Why it is present | Matching published leaf |
| --- | --- | --- |
| `CsvHelper` 33.1.0 | `CsvTransform` forwards a public `Action<CsvConfiguration>` constructor parameter. | CSV |
| `Dapper` 2.1.89 | The forwarded selector and sink implementations depend on Dapper for execution and mapping. | Dapper |
| `Mapster` 10.0.13 | The forwarded `MapsterTransform` exposes `TypeAdapterConfig` publicly. | Mapster |
| `Microsoft.EntityFrameworkCore` 10.0.12 | The forwarded `EfCoreSelector` accepts `DbContext`. | EntityFrameworkCore |
| `Microsoft.Extensions.Diagnostics.HealthChecks` 10.0.12 | The physical facade exposes `IHealthChecksBuilder` and performs health registration. | HealthChecks |
| `Microsoft.Extensions.Hosting.Abstractions` 10.0.12 | The legacy hosted service derives from `BackgroundService`. | Hosting |
| `Microsoft.Extensions.Logging.Abstractions` 10.0.12 | Facade hosting and health composition resolve loggers, and forwarded constructor signatures expose logger types. | Core, Logging and other leaves |
| `Microsoft.Extensions.Options` 10.0.12 | `IOptions<>` appears in the physical hosted service constructor and is used by the legacy health registration. | HealthChecks |

The direct Dapper pin is a candidate for a future isolated graph experiment
because its forwarded code lives in the leaf assembly. All eight dependencies
currently resolve through the bundle closure. Removing a direct requirement
would at least change the facade's nuspec and its dependency priority in mixed
restores. Keep the direct edges until a separately packed comparison verifies
historical source and binary consumers as well as a mixed graph.
