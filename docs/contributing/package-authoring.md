# Package authoring

SmartPipe package projects are driven by the repository's central package
management (CPM), package graph, ownership manifest, and consumer scenarios.
Keep those four contracts synchronized in the same change.

## Add a dependency

Add the exact version once to `Directory.Packages.props` using a
`PackageVersion` item. Project files use only `PackageReference
Include="..."`; do not add a local `Version`, `VersionOverride`, range, or
floating version. Transitive pinning is disabled, so a direct reference must be
declared when the package is part of a package's supported contract.

For an approved .NET servicing update, change only the named CPM entries with
the pinned SDK from `global.json`, regenerate every tracked lock file with
normal restore, keep the generated locks as UTF-8 without BOM using LF line
endings, and finish with locked restore. Do not hand-edit lock files or upgrade
unrelated analyzers, test infrastructure, coverage tools, or third-party
packages.

Run `verify-central-packages --mode current` and restore with locked mode after
changing the manifest. Release mode treats unused versions and inventory drift
as errors.

## Add or activate a package

Use the scaffolder to produce a dry-run before writing files:

```powershell
dotnet run --project eng\SmartPipe.RepositoryChecks\SmartPipe.RepositoryChecks.csproj -c Release --no-restore -- scaffold-package --repository-root . --package-id SmartPipe.Extensions.Example --dry-run
```

An entry in `eng/package-graph.json` is required before a package is published.
The graph lifecycle enum is `planned`, `active`, or
`compatibility-facade`. `planned` represents future package work; `active`
represents a normal package in the current release inventory; and
`compatibility-facade` is the explicit special lifecycle for the broad 2.x
compatibility package. Publication is release evidence, not a fourth lifecycle
value. `baselineVersion` is null for a package's first release and names the
comparison baseline only when an earlier package version exists.

Every package project must be represented exactly once in the graph and marked
with `SmartPipePackage=true`. Keep package-specific description, tags, README,
icon, repository metadata, XML documentation, symbols, Source Link, and API
baselines in the package project or its template. Common properties come from
`Directory.Build.props` and `eng/SmartPipe.Package.props`.
README source paths use MSBuild path semantics on every supported operating
system and must resolve to a file inside the repository. Every non-planned release package README must
state the package's owned capability and include a current installation example. For the
.NET 10 release line, use the noun-first CLI form `dotnet package add <PACKAGE_ID>`.
Package READMEs are packed into NuGet and therefore keep installation commands
version-agnostic; release- or migration-specific documents may pin
`--version <RELEASE_VERSION>` when reproducing a particular release. Keep
compatibility/migration links next to packages whose public surface moved from the broad
facade. The root README is the package README for `SmartPipe.Core`.

## Dependency and ownership rules

Declare SmartPipe edges in both current and release dependency policies. The
graph validator rejects unknown IDs, self edges, forbidden layer direction,
cycles, and expired temporary allowances. A temporary allowance must include an
owner epic, reason, evidence, and an expiry before the release version; it is
not a compatibility shortcut.

The ownership manifest is the source of truth for moved public types. Add an
explicit forwarding record when a type remains reachable from a compatibility
facade. Do not add runtime forwarding or aliases to make a graph violation
pass.

## Consumer scenarios

Add a scenario to `eng/consumer-scenarios.json` and keep its shape synchronized
with `eng/consumer-scenarios.schema.json`. Use the scenario kind that matches
the claim: direct compile/run, metadata, binary compatibility, trim, or AOT.
The package IDs in a direct scenario must be explicit. Register future release
coverage in the top-level `requiredAtRelease` list; release validation fails if
one of those IDs has no scenario. Scenario workspaces restore from an isolated
NuGet configuration that maps `SmartPipe.*` to the local package directory and
maps each external package ID explicitly to nuget.org.
When `templatePath` names a `.csproj`, that exact top-level project is run;
`.cs` templates still use the sole top-level project in their directory. A
shared template directory may contain multiple projects when each project
explicitly lists the source files it compiles. PostgreSQL consumer projects
explicitly link `Scenarios/_shared/PostgreSqlConsumerSupport.cs`; the runner
copies that one file into the isolated workspace beside the selected scenario.

Contained paths reject reparse points in every existing component below the
supplied repository root before reading or copying; missing paths retain their
existing caller-specific validation.

## Verification

From a clean Release build, run the repository checks in this order:

```powershell
dotnet restore SmartPipe.Core.slnx --locked-mode
dotnet build SmartPipe.Core.slnx -c Release --no-restore
dotnet test --project tests\SmartPipe.RepositoryChecks.Tests\SmartPipe.RepositoryChecks.Tests.csproj -c Release --no-build -- --filter-trait Category=PackageInfrastructure
dotnet test --project tests\SmartPipe.RepositoryChecks.Tests\SmartPipe.RepositoryChecks.Tests.csproj -c Release --no-build -- --filter-trait Category=Mutation
dotnet run --project eng\SmartPipe.RepositoryChecks\SmartPipe.RepositoryChecks.csproj -c Release --no-build -- verify-lock-files --repository-root .
dotnet run --project eng\SmartPipe.RepositoryChecks\SmartPipe.RepositoryChecks.csproj -c Release --no-build -- verify-central-packages --repository-root . --mode current
dotnet run --project eng\SmartPipe.RepositoryChecks\SmartPipe.RepositoryChecks.csproj -c Release --no-build -- verify-package-projects --repository-root .
dotnet run --project eng\SmartPipe.RepositoryChecks\SmartPipe.RepositoryChecks.csproj -c Release --no-build -- verify --profile sp220-05 --format github --failures-only
dotnet run --project eng\SmartPipe.RepositoryChecks\SmartPipe.RepositoryChecks.csproj -c Release --no-build -- pack-packages --mode current --configuration Release --package-version 2.3.0-rc.1 --output artifacts\packages --manifest artifacts\packages\manifest.json
dotnet run --project eng\SmartPipe.RepositoryChecks\SmartPipe.RepositoryChecks.csproj -c Release --no-build -- verify-package-graph --repository-root . --mode current --package-version 2.3.0-rc.1 --packages artifacts\packages
dotnet run --project eng\SmartPipe.RepositoryChecks\SmartPipe.RepositoryChecks.csproj -c Release --no-build -- verify-package-metadata --repository-root . --mode current --package-version 2.3.0-rc.1 --packages artifacts\packages
dotnet run --project eng\SmartPipe.RepositoryChecks\SmartPipe.RepositoryChecks.csproj -c Release --no-build -- verify-package-ownership --mode current --baseline eng\baselines\2.1.2 --package-version 2.3.0-rc.1 --packages artifacts\packages
dotnet run --project eng\SmartPipe.RepositoryChecks\SmartPipe.RepositoryChecks.csproj -c Release --no-build -- verify-release-version --mode current --tag v2.3.0-rc.1 --packages artifacts\packages
dotnet run --project eng\SmartPipe.RepositoryChecks\SmartPipe.RepositoryChecks.csproj -c Release --no-build -- run-consumers --repository-root . --set current --package-directory artifacts\packages --package-version 2.3.0-rc.1
```

`run-consumers` runs at most two scenarios concurrently by default, with at most
one NativeAOT scenario active. Use `--max-parallelism 1` for serial execution on
memory-constrained machines, or another positive integer to change the overall
limit. Each scenario keeps its own workspace, NuGet cache, and logs; results stay
in manifest order. A failure stops scheduling new work, cancels active siblings,
and waits for their process cleanup before reporting the initiating failure.

Run the graph and all validators again with `--mode release` before a release.
Release mode must have no unexpected violations: planned package work,
registered allowances, and explicitly listed future scenarios are the only
accepted unfinished items. Do not use `--no-restore` until the locked restore
has passed for the current sources.

## Task verification

For an in-progress epic, use the active ExecPlan context commands from the
repository root. `agent-context` requires the canonical epic, task, and JSON
format; `verify-task` defaults to text and also accepts `jsonl`, `github`, and
`--failures-only`; `evidence` emits compact JSON. Unknown tasks, malformed
markers, unsafe allowlists, missing tracked sections, and out-of-scope dirty
paths fail closed. The profile is offline and reuses existing atomic checks;
baseline acquisition remains an explicit separate command. These commands are
local-only and are not invoked by CI; the reusable workflow uses the exact
`verify --profile sp220-05 --format github --failures-only` gate instead.

Evidence is an exact local snapshot containing sorted changed paths, the
active-plan hash, a file-content fingerprint, and each check's exit
code/counters. Do not describe it as CI, PR, merge, or release approval.
