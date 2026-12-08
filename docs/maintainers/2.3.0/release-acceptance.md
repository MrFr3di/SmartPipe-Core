# SmartPipe 2.3.0 candidate validation

The package comparator is the complete, signed published 2.2.1 set. The owner
accepted the missing original producer artifact. The published baseline record
contains the 20 NuGet and 20 symbol hashes and the producer recovery result.
[Published baseline](published-2.2.1-baseline.md)

## Local candidate evidence

.NET SDK 10.0.404 restored in locked mode and built the full solution in
Release with warnings as errors. The local `2.3.0-rc.1` pack produced 20 package
pairs and a manifest with SHA-256 for each archive. The graph and packaging
checks validate package versions, internal dependency minima, ownership, symbol
content, and package metadata. The ownership ledger lists the three intended
Core type removals explicitly. See the [API removal ledger](api-removal-ledger.md)
for the symbol inventory and exact Package Validation exceptions.

| Packed consumer | Local result |
| --- | --- |
| All 2.2.1 with the old output option | Fresh restore, locked restore, build and run succeeded. |
| 2.3.0 RC facade, HTTP JSON and Core diamond | Fresh and locked restores, build and run succeeded. |
| 2.2.1 facade with RC Core and Logging | Fresh and locked restores, build and run succeeded for the migrated output and metrics APIs and forwarded logger identity. This is coverage for that explicit graph and workload. |
| RC facade with a direct pin to 2.2.1 Core | NuGet rejected the downgrade with NU1605. |
| RC diamond built for `net10.0`, run on Microsoft.NETCore.App 11.0.0 | Executed with major roll-forward in the separate runtime lane. |

Core passed 1,583 tests on the first assembled candidate. The documentation
contract and DocFX with warnings as errors passed. The retained consumer,
trimming, NativeAOT, PostgreSQL and Windows checks continue through hosted CI.

## Hosted evidence and release decision

The CI release-validation workflow takes the explicit RC version, produces a
manifest and immutable artifact on Linux, and verifies that artifact on Windows.
Acceptance requires the exact integration commit and its applicable hosted
CI, CodeQL, dependency review, documentation, and packed consumer results.
The producer artifact belongs to its exact recorded commit and version.
Integration preparation does not include NuGet publication, tagging, or the
final merge to `main`.
