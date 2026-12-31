# Versioning and compatibility

SmartPipe uses synchronized package versions. `eng/SmartPipe.Versions.props`
is the single source of truth for the current stable version prefix and the
previous published stable baseline. `Directory.Build.props`, central package
management, package validation and release tooling consume those properties.

`eng/package-graph.json` is the source of truth for package lifecycle,
dependency policy, publish order and package-scoped AOT contracts. Its
`releaseVersion` value is the symbolic policy `repository`; package baseline
entries use `previous-stable` or `null` instead of duplicating version
numbers.

For a stable release, the requested package version must equal
`SmartPipeVersionPrefix`. For a prerelease such as `2.4.0-rc.1`, its stable
SemVer core `2.4.0` must equal `SmartPipeVersionPrefix`, while the full
prerelease value is the package version used for that release.

## Compatibility is multi-dimensional

Do not infer compatibility from the package number alone. SmartPipe reviews and
validates compatibility across separate dimensions:

| Dimension | Meaning | Primary evidence |
| --- | --- | --- |
| Source | Existing source still compiles against the new package set | source consumers and build tests |
| Binary | Previously compiled assemblies still bind and run | unchanged old-binary consumers, forwarder/assembly identity checks |
| API | Public signatures remain compatible or a break is explicitly accepted | PublicAPI baselines and package validation |
| Behavioral | Existing API keeps its documented semantics | correctness, lifecycle, integration, and regression tests |
| Package graph | Package IDs, dependency ownership, and lifecycle remain valid | `eng/package-graph.json` and repository checks |
| AOT / trimming | A package keeps only the claim it actually validates | package-specific trim/NativeAOT consumers |
| Release provenance | Published artifacts originate from the accepted source and immutable producer artifact | release validation and artifact provenance checks |

A change can be source-compatible and still be binary-incompatible. Namespace
preservation is not proof of binary compatibility.

## 2.1.2 → 2.2.0

The 2.2 release intentionally contains documented breaking changes from the
2.1.2 compatibility baseline. 2.2.0 is an already-established transition
release and is not renumbered by the stricter versioning policy below.

For the 2.2 transition:

- 23 relevant facade identities are preserved through type forwarding;
- 13 remain physically in the compatibility facade;
- 6 are intentionally removed and require migration/recompilation.

See the
[compatibility matrix](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/reference/compatibility/2.1.2-to-2.2.0.md)
and [migration guide](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/migration/2.2.0-integration-packages.md).

## Package version policy

All publishable SmartPipe packages in one release use the same package version.
A package may have a different lifecycle or dependency surface, but it does not
choose an independent version inside a release train.

For releases after the established 2.2.0 transition, use Semantic Versioning
2.0.0:

- PATCH for backward-compatible fixes, for example `2.2.0 -> 2.2.1`;
- MINOR for backward-compatible features, for example `2.3.x -> 2.4.0`;
- MAJOR for incompatible public-contract changes, for example `2.x -> 3.0.0`;
- prereleases use canonical suffixes such as `-alpha.1`, `-beta.1`, or
  `-rc.1`.

Build metadata is not part of a publishable SmartPipe package identity and is
rejected by the release workflow.

The runtime I/O work has an explicit release-owner exception for 2.2.1:
the backward-compatible, opt-in retry budget, retry jitter, timed-attempt
admission and bounded sampling APIs belong to 2.2.1. Existing
defaults and constructor signatures remain unchanged. This exception does not
change the policy for future features or the immutable 2.2.0 validation baseline.

Do not introduce:

- floating SmartPipe package versions;
- per-project version overrides that bypass repository versioning;
- package dependency versions that disagree with the release artifact manifest;
- a release whose requested stable SemVer core disagrees with `SmartPipeVersionPrefix`;
- a release tag whose source commit is not the exact accepted release commit;
- reuse or movement of an already-published package version or release tag.

### SmartPipe 2.3.0 transition

The release owner approved a one-time exception for the `2.2.x` to `2.3.0`
transition on 5 December 2026. SmartPipe 2.3.0 may contain the intentional
breaking changes recorded in its compatibility matrix. That MINOR transition
carries no SemVer minor compatibility guarantee. The standard version rules
above apply to subsequent releases.

Each accepted break requires a documented migration, the applicable source,
binary, behavioral and configuration impacts, and candidate validation against
the published 2.2.1 packages. Keep Public API analyzers and Package Validation
enabled. Scope any necessary compatibility suppression to the accepted change.
Release notes and packaged READMEs must alert consumers to the affected upgrade
paths and document which mixed-version package graphs have passed validation.

See the [2.3.0 compatibility matrix](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/reference/compatibility/2.2.1-to-2.3.0.md)
and the [published 2.2.1 baseline decision](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/maintainers/2.3.0/published-2.2.1-baseline.md).

## Compatibility facade

`SmartPipe.Extensions` is a compatibility facade/bundle, not the preferred
dependency for new applications.

A moved public type may be kept through a real metadata type forwarder when the
implementation assembly owns the type and binary binding can be proven. A
wrapper is used only when the compatibility contract explicitly requires one.
An intentionally removed type is not restored simply to silence API
compatibility tooling.

Narrow integration leaves must not depend back on the facade.

## Baselines

Compatibility baselines are immutable evidence. A failing compatibility check is
resolved by fixing the implementation or by accepting/documenting a real
breaking change. Do not regenerate a baseline to make the candidate pass.

The 2.1.2 baseline under `eng/baselines/2.1.2/` remains immutable comparison
material for the 2.2 migration and does not by itself define support status.
For 2.3.0, `SmartPipePreviousStableVersion` selects the published 2.2.1
packages for Package Validation across all 20 packages.

For 2.3.1 the previous stable comparator was 2.3.0 for all 20 packages.
For 2.4.0 the previous stable comparator is 2.3.1 for all 20 packages.
The 2.3.0 breaking-change exception has expired. Preserve the original
[release evidence](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/maintainers/2.3.1/evidence.md) before advancing the
version pair or starting the next compatibility audit.

## Changelog and release notes

`CHANGELOG.md` is the curated repository-level user-facing release history.
The exact dated section for the requested version is the source of truth for the
GitHub Release body.

During development a section may be marked `Development`. A publishable
release requires a dated heading:

```text
## [X.Y.Z] - YYYY-MM-DD
```

The release workflow extracts only that section into `RELEASE_NOTES.md`. It
refuses a missing, duplicate, empty or development-only section.

Package-level `PackageReleaseNotes` remain package-specific summaries rendered
by NuGet. They complement rather than duplicate the repository-level changelog.

## Release procedure

SmartPipe release publication is explicit and main-driven. Pushing or creating a
`v*` tag is not a publication trigger.

1. Complete the release integration branch and exact-head validation.
2. Merge the reviewed release branch into `main`. The accepted main commit
   contains the synchronized version values and the dated changelog section.
3. Dispatch `.github/workflows/publish-nuget.yml` from that exact `main`
   commit with `version=<version>` and `publish_nuget=false`.
4. Inspect the complete dry-run evidence. The dry run performs release-mode
   producer/replay validation but creates no NuGet publication, tag or GitHub
   Release.
5. Close required owner/admin configuration gates and dispatch the same workflow
   with `publish_nuget=true`.
6. The workflow produces one immutable package artifact, replays that exact
   artifact on Windows and PostgreSQL, revalidates it in the publisher, obtains
   a short-lived NuGet credential through Trusted Publishing, and publishes the
   manifest-listed package set.
7. Only after NuGet publication succeeds does the final job create
   `v<version>` on the exact workflow SHA and publish the GitHub Release using
   the extracted `RELEASE_NOTES.md`.

Normal publication rejects duplicate identities. Recovery is failed-job-only,
payload-equivalence checked, never rebuilds the same version, and never moves an
existing tag.

## Release governance

SmartPipe currently has one human maintainer. Human approval count is therefore
not an independent security boundary and is not required by repository policy.
The release boundary is instead composed of:

- reviewable pull requests;
- exact-head CI and security checks;
- protected branch/tag history;
- immutable package artifacts and hash/provenance validation;
- an explicit `publish_nuget=true` dispatch from `main`;
- the `nuget-production` environment and NuGet Trusted Publishing policy.

See
[the 2.2 branch/review policy](https://github.com/MrFr3di/SmartPipe-Core/blob/main/docs/maintainers/governance/2.2.0-branch-and-review-policy.md)
for the concrete SP220 release train.

## Release documentation

For every release-facing compatibility change, keep these layers consistent:

1. machine-readable package/ownership/API contracts;
2. executable source/binary/trim/AOT consumers;
3. migration guidance and compatibility matrix;
4. package-specific release notes;
5. repository changelog and GitHub Release notes;
6. exact-head hosted evidence.

Support lifecycle is documented separately in
[SUPPORT.md](https://github.com/MrFr3di/SmartPipe-Core/blob/main/SUPPORT.md).
