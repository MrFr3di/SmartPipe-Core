# API overview

This page is an orientation map, not a hand-maintained signature reference.
Exact public signatures come from the source/XML documentation and the
`PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt` baselines validated by
the repository.

When writing code with an assistant, [choose an API for the installed version](api-selection.md)
and [review the generated patch](anti-patterns.md). The [example catalog](examples.json)
distinguishes local file apps from packaged consumers.

## Find the package and API for an application

Use [packages.json](packages.json) from the same commit or tag as the
application's packages. The files referenced by the catalog are relative to
the repository root. Check the installed version in the application lock
file. The repository version prefix can refer to an unpublished build.
For an older release without a catalog, inspect the package XML documentation
and public API manifests at that release tag.

1. Match the task against `purpose`. Choose an active leaf package unless
   the application needs the compatibility facade. `dependencies` contains
   direct SmartPipe edges. References to provider libraries are in the
   corresponding package project.
2. Find an exact type in `entryPoints`. Read both `apiFiles` for the
   signature and nullability. A namespace may differ from the package ID.
   The packed reference assembly and its XML documentation are authoritative
   for an installed version.
3. Check `aotContract` against the [AOT guide](../aot-compatibility.md).
   Follow the registered `example` and `exampleProject` for required
   imports and generated metadata. `scenario` identifies that project in
   `eng/consumer-scenarios.json`. The `exampleMode` describes how CI runs it.
   An `expectedDiagnostic` such as IL2026 identifies a deliberately guarded
   code path. Keep the warning visible and review its trimming requirements.
4. Check [output consumption](../recipes/bounded-output.md), cancellation
   and ownership before generating application code. Compile the application
   against its actual target framework and package versions.

For example, from a source checkout, a developer or coding agent can locate
the HTTP JSON reader and its consumer with this query.

```bash
jq '.packages[] | select(.id == "SmartPipe.Extensions.Http.Json") |
    {entryPoints, apiFiles, exampleProject, example, exampleMode, aotContract}' docs/reference/packages.json
```

The schema version is 1. `verify-docs` checks the catalog against the graph,
API declarations and consumer scenarios. Only types declared in a package's
own API manifests are listed as entry points.

## Use the offline reference

The [catalog schema](packages.schema.json) describes the version 1 document.
Use [recipes.json](recipes.json) to locate [compiled applications](../recipes/compiled-examples.md),
[diagnostics.json](diagnostics.json) to resolve stable flow warning codes
and [compatibility.json](compatibility.json) to see the configured consumer
checks. A listed check describes CI coverage. Consult the run for its result.
The extra .NET 11 checks apply only to marked managed applications.

Start with `docs/llms.txt` from the same checkout. The DocFX preview also
contains `llms-full.txt` with selected application guides and
`reference/api-index.json` with signatures grouped by owning package.
Removed signatures are excluded. Check nullability and generic constraints
against the installed reference assembly before generating code.

The combined documentation preview includes `versions.json` at its root.
Read the selected version's `root` relative to that file, then open
`reference/api-index.json` under that directory. Check `versionPrefix`
before using any signature. Each version also has its own search index
and `xrefmap.yml`. The development guides, configuration schema and
`llms-full.txt` apply to 2.4.0 only.

To refresh the indexes, run `python3 eng/generate_consumer_docs.py --write`.
Run `python3 eng/generate_consumer_docs.py --check` to verify them. After a
DocFX build, `python3 eng/generate_consumer_docs.py --site` assembles the
offline files in `docs/_site`.

## Core pipeline model

The primary abstractions are:

- `IPipelineSource<T>` — produces typed `ProcessingEnvelope<T>` values;
- `IPipelineTransformer<TInput,TOutput>` — converts one envelope into a
  `StageResult<TOutput>`;
- `IPipelineSink<T>` — consumes typed envelopes;
- `PipelineBuilder` — single-use instance composition;
- `PipelineDefinitionBuilder` / `PipelineDefinition<,>` — definition-first
  composition with explicit component descriptors;
- `PipelineRun<T>` — running execution, state, completion, controls, metrics,
  and output access.

For lifecycle, ownership, output, cancellation, and failure precedence, use the
[Runtime contracts](../runtime-contracts.md).

## Failure and resilience

Core owns stage-level policy primitives such as retry, timeout, circuit breaker,
dead-letter routing, and terminal failure actions. Integration packages may
adapt external resilience libraries, but they do not replace Core lifecycle
semantics.

See [Resilience](../resilience.md).

## Adapters and helpers

Core includes typed adapters for async-enumerable sources, delegate transforms,
and delegate sinks. Integration-specific factories/builders live in their
owning packages.

## Integration surface

Use the narrow owning package for new code:

- JSON, CSV, Dapper, EF Core, Mapster;
- HTTP and HTTP JSON;
- Polly;
- Channels, Transforms, DataAnnotations, Logging;
- DependencyInjection, Hosting, HealthChecks, OpenTelemetry;
- PostgreSQL;
- Testing helpers.

See the [package reference](packages.md) and package-specific READMEs for exact
entry points, ownership, and AOT/trimming claims.

## Compatibility API

The [2.3.0 migration guide](../migration/2.3.0-integration-packages.md)
covers `OutputPolicy`, runtime settings, circuit breaker permits, logging and
diagnostic metrics. See the [compatibility matrix](compatibility/2.2.1-to-2.3.0.md)
for changes that require recompiling consumers.

`SmartPipe.Extensions` is a compatibility facade/bundle. Some 2.1.2 public
identities remain facade-owned, some are metadata-forwarded to leaf packages,
and six are intentionally removed.

See the [compatibility reference](compatibility/README.md) and
[2.2 migration guide](../migration/2.2.0-integration-packages.md).

## Generated API documentation

The documentation workflow already projects package XML documentation into
generated DocFX API pages under the site's `api/` section. Those generated pages
are a browsing surface, not a separate compatibility authority: source,
`PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt`, package validation, and
executable consumers remain the contracts used for release acceptance.
