# SmartPipe documentation

Build typed streaming pipelines in a .NET 10 application. Start with the guide
that matches the packages installed in your project.

In the downloadable preview, use the version link above any article to open
the corresponding page in the other version. A link marked **home** opens
that version's index when a matching page is unavailable. Search stays
within the selected version.

| Version | Start here | Upgrading |
| --- | --- | --- |
| **2.3.1 · previous release** | [Run a Core pipeline](getting-started.md#delegate-pipeline) · [Release notes](releases/2.3.1.md) | [From 2.3.0](migration/2.3.1-integration-packages.md) |
| **2.4.0 · current reference** | [Run the compiled examples](recipes/compiled-examples.md) · [What's new](releases/2.4.0.md) | [From 2.3.1](migration/2.4.0-integration-packages.md) |

![An asynchronous source feeds typed stages, an optional sink and a result reader.](images/pipeline.svg)

## New to SmartPipe

1. [Install Core and run a console application](getting-started.md). The example doubles three numbers and reads the results as they arrive.
2. [Choose a package](getting-started.md#choose-the-integration-package) for your data source, transformation or destination.
3. [Decide who reads the output](recipes/bounded-output.md). A full queue can hold up completion even when a sink has already written an item.

## How-to guides

Use the [cookbook](recipes/cookbook.md) to compare SmartPipe with Channels
and TPL Dataflow, select an API and find a working example. For a service,
[choose a starting configuration and review the deployment checklist](recipes/production.md).

| Task | Guide | Related contract |
| --- | --- | --- |
| Filter values and group them into batches | [Transforms](transforms.md) | [Batch example](recipes/compiled-examples.md#try-a-bounded-transformation) |
| Read a picker stream or replace a local file | [UI integration](recipes/native-ui.md) · [Stream handling](recipes/native-streams.md) | [AOT and trimming](aot-compatibility.md) |
| Retry a stage or retain failed records | [Retry and dead letters](recipes/retry-timeout-deadletter.md) | [Resilience](resilience.md) |
| Finish work when the host stops | [Graceful shutdown](recipes/graceful-shutdown.md) | [Run lifecycle](runtime-contracts.md) |
| Reproduce a fault or a blocked write | [Testing pipelines](recipes/testing-pipelines.md) | [Troubleshooting](recipes/troubleshooting.md) |

## Integrations

- **Data** · [Channels](channels.md), [PostgreSQL](postgresql.md), [CSV, JSON, HTTP, Dapper and EF Core](getting-started.md#data-sources-and-destinations)
- **Application services** · [Dependency injection](dependency-injection.md), [Hosting](hosting.md), [Health checks](health-checks.md), [Data annotations](data-annotations.md)
- **Diagnostics** · [Logging](logging.md), [Observers](observers.md), [Metrics and traces](observability.md), [OpenTelemetry](opentelemetry.md)

## Reference

- [Configuration](configuration.md) covers runtime settings. [Runtime contracts](runtime-contracts.md) explain ownership, backpressure and failure precedence.
- [Architecture](architecture.md) and [pipeline definitions](architecture/pipeline-definition-model.md) explain how a definition becomes a running pipeline.
- [Package reference](reference/packages.md) lists dependencies and AOT contracts. Use [package ownership](package-ownership.md) to trace a forwarded type.
- [API lookup](reference/api-overview.md) explains how to verify signatures for an installed version. For coding agents, use [API selection](reference/api-selection.md) and [review common mistakes](reference/anti-patterns.md).
- [Package catalog](reference/packages.json) · [Runnable examples](reference/examples.json) · [Warning codes](reference/diagnostics.json) · [Migration map](reference/migration-map.json)

## Upgrading

The [version table](reference/compatibility/README.md) pairs each release with
its migration steps and compatibility matrix. For applications still using the
original facade, start with the [2.1.2 → 2.2.0 package split](reference/compatibility/2.1.2-to-2.2.0.md).

## Contributing

- [Contribution policy](../CONTRIBUTING.md) · [Local validation](contributing.md) · [Package authoring](contributing/package-authoring.md)
- [Support](../SUPPORT.md) · [Report a vulnerability](../SECURITY.md) · [Version policy](../VERSIONING.md)

## Maintainer and release material

See the [architecture decisions](adr/README.md) and [maintainer index](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/maintainers/README.md)
for release evidence and historical records, including the [2.2 archive](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/maintainers/2.2.0/README.md).
