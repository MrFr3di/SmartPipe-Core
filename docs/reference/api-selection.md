# Choose an API for generated code

Start with the application's target framework, resolved SmartPipe versions,
input shape and delivery requirements. In a .NET 10 project run
`dotnet package list --include-transitive`. Check the lock file or
`obj/project.assets.json` for the target you will build. The examples on
this branch include **2.4.0 development** APIs. A version prefix alone
does not establish availability on NuGet.

## Select the smallest working path

| Application requirement | Start here | Check before writing code |
| --- | --- | --- |
| Run a source and delegate once | [Core quick start](../getting-started.md#delegate-pipeline) | Works with 2.3.1. With bounded output, read while running. |
| Start the same definition again | [Per-run factories](../architecture/pipeline-definition-model.md#build-a-reusable-definition) | Check `IsReusable` and all observer, stream and dead-letter lifetimes. |
| Inspect item errors or retain trace IDs | [Run and result handlers](../recipes/bounded-output.md#consume-results-with-automatic-cleanup) | Use the run's `Outputs` for envelopes. A value-only stream drops envelope context. |
| Filter, group and map typed values | [Transforms examples](../recipes/compiled-examples.md) | Named delegate stages and source batching require 2.4.0. |
| Process a user-picked file | [Native import](../recipes/native-ui.md) | In 2.4.0 use the JSON package, a fresh stream factory and generated metadata. |
| Save to a sink and observe completion | [Output policy](../configuration.md#output-policy-and-migration) | The sink and the output reader are separate. Check policy, drops and retry safety. |

For terminal helpers, match the application's failure contract to the
[cookbook](../recipes/cookbook.md#pick-an-api). Strict value operations
reject lossy active channels. A run can still fail after individual writes
have succeeded.

## Resolve a symbol and verify its version

In a matching checkout these queries locate the package and a tested
consumer for the NDJSON factory. The first query uses a type name because
`entryPoints` lists types. The second matches a call site.

```bash
jq '.packages[] | select(.entryPoints | index("SmartPipe.Extensions.Json.JsonPipelineDefinitionBuilder")) |
    {id, apiFiles, aotContract}' docs/reference/packages.json
jq '.packageConsumers[] | select(.find == ".FromNdjsonStream(") |
    {scenario, packages, source, mode}' docs/reference/examples.json
```

Check overloads and generic constraints in the installed assembly. For the
same source revision, read both API manifests and apply `*REMOVED*` entries.
The generated site's `reference/api-index.json` already merges them. If a
type belongs to the compatibility facade, check [ownership](../package-ownership.md)
before changing package references. See [API lookup](api-overview.md) for
diagnostic-only AOT scenarios.

## Use the versioned indexes

- [examples.json](examples.json) lists file apps with their commands and
  expected output, plus registered package consumers with their source,
  package IDs and execution mode. Paths start at the repository root.
  File apps build the local projects. Consumers test packages and may need
  external prerequisites such as PostgreSQL.
- [migration-map.json](migration-map.json) lists transitions in ascending
  order. Start at the installed version, stop at the target, and read
  each linked matrix. The map highlights selected HTTP, Polly and circuit
  breaker migrations. Review each change manually. Some entries list
  alternatives and others list methods that work together. The 2.3.0
  entry also covers runtime options. Converting an enum by its previous
  integer can silently change delivery.
- [configuration.schema.json](configuration.schema.json) validates a
  [portable runtime settings profile](../configuration.md#validate-a-json-section).
  Validate the inner object, bind strictly and build the actual definition.
- [diagnostics.json](diagnostics.json) explains each preflight code.
  Use [Describe](../recipes/bounded-output.md#inspect-configuration-before-executing)
  with the intended reader and ordering requirements. Recheck assumptions
  when swapping a source, sink or provider.

For older versions without these indexes, use the installed package's
XML documentation and the corresponding release tag. Keep all indexes
from one revision and verify the result in your application.

## Review the generated change

Build the actual application, run a small successful input, then exercise
one failed item, a slow reader and cancellation. Verify the destination
and the final run outcome separately. For a trimmed or native target,
publish and run the application on that target. Include the tested package
versions, command and observed result when reporting the change. Review
[common mistakes](anti-patterns.md) before trusting generated code.
