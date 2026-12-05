# SmartPipe 2.3.0 implementation status

Checked on 5 December 2026 at 13:04 UTC+05:00.

- Remote `main` and the implementation base both resolve to `693b04e5f2a7e63344eaa092b29c398478cf41e7`. The source snapshot contains 40 shipped and unshipped Public API files. `eng/SmartPipe.Versions.props` sets the version prefix to `2.2.1` and the package validation baseline to `2.2.0`.
- The scheduled CodeQL run succeeded on the checked main commit. The GitHub CI workflow query returned no runs for that SHA. [CodeQL run 46435131229](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/46435131229)
- Open PRs at the check were #164–166, #174–177, #179, and #185–191.

## S00 initial release baseline inventory

- NuGet V3 returned all 20 `.nupkg` files in `eng/package-graph.json` for `2.2.1`. Their nuspec IDs and version matched the graph, and each package declared the checked `main` SHA. The local inventory captured SHA-256 for each downloaded archive. `dotnet nuget verify --all` verified all 20 NuGet repository signatures.
- The packed nuspec check found 39 internal dependency edges and zero discrepancies against the release dependency rules. A fresh consumer cache resolved all 20 packages to `2.2.1`. Locked restore, Release build and the `core-direct` program passed using the downloaded archives.
- The `v2.2.1` Git tag was absent from `git ls-remote`. GitHub returned 404 for the release, publish run `38451891640` and its artifact listing. The original producer payload could not be compared with the published packages.
- All 20 symbol-server requests encountered an HTTP 403 from the environment proxy. The `.snupkg` publication and PDB equivalence are unverified.
- The repository check runner timed out waiting for its process host. The baseline restore and packed dependency results above came from independent local checks.

S00 is pending the baseline decision and explicit owner approval of the 2.3.0 SemVer exception. The verified published package set is evidence for that decision. The producer artifact and symbol checks remain open.

## S03 MetadataBag allocation

The first compatible slice is on local branch `perf/2.3.0-metadata-bag-set`. Implementation commit `e56cc9a419bc142d1124d4612d81a945dacbc613` adds a private ownership path for `MetadataBag.Set` and adds no public API changes. All 1,595 Core tests passed in Release. The seven allocation benchmarks and local package checks passed. Hosted CI for this branch is pending. [Allocation evidence](allocations-evidence.md)

S11A HTTP correlation is the next independent allocation slice in the plan.
