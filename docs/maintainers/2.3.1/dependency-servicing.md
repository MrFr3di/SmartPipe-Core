# SP231-05 dependency review

Reviewed on 2026-12-18 against the NuGet net10.0 dependency groups and
upstream action tags. Keep central versions in Directory.Packages.props.
Regenerate the locks together, then restore in locked mode.

| Scope | Decision | Evidence |
| --- | --- | --- |
| #174–177, #179, #189–190 | Take 10.0.16 together | Microsoft.Extensions including HealthChecks, EF Core, SQLite and test providers stay on 10.x. |
| Npgsql family | Take 10.0.4 | The PostgreSQL EF provider requires EF Core and Relational >= 10.0.15 and < 11, and Npgsql >= 10.0.4. Align the packed consumer providers too. |
| #187 | Defer SQLite 11 | A new major needs its own native provider and deployment review. |
| #186 | Keep OpenTelemetry 1.19.1 | Both OpenTelemetry.Api 1.21.0 and 1.22.0 require DiagnosticSource 11.0.0 on net10.0. Review consumer closure, trimming and AOT separately. |
| #185 | Defer setup-dotnet 6 | Review runner and SDK selection separately from servicing. |
| #165, #166, #191 | Take download-artifact 8.0.2, upload-artifact 7.0.2 and dependency-review-action 5.0.1 | Keep artifact selection, validation and publisher permissions unchanged. |
| #164 | Supersede 4.38.3 with CodeQL Action 4.39.7 | Both the previous pin and the proposed update fall in the affected range of GHSA-r4rr-x8p7-qv2x. |

The [CodeQL advisory](https://github.com/github/codeql-action/security/advisories/GHSA-r4rr-x8p7-qv2x)
concerns credentials passed via specific inputs. The workflow supplies
neither registries nor external-repository-token. Keep action references
pinned to commit SHAs and check them in the workflow contract tests.

The [Npgsql changes](https://github.com/npgsql/npgsql/compare/v10.0.3...v10.0.4)
include connection negotiation and sub-millisecond timeout handling.
Applications requiring TLS should configure their provider SSL policy
explicitly. The local PostgreSQL tests do not qualify Kerberos or SSPI.

## Local verification

- Compared 41 changed solution lock files. The 44 distinct version deltas
  are 43 updates from 10.0.12 to 10.0.16 and Npgsql from 10.0.3 to 10.0.4.
  No package ID changes. EF and telemetry provider references used only
  in generated consumers are checked separately.
- SDK 10.0.404, locked restore, Release build and 3,822 passing tests
  with PostgreSQL 18.6, zero skipped.
- NuGet.org vulnerability scan of direct and transitive solution packages
  returned no advisories at review time.
- Local 2.3.1-rc.5 pack, graph, metadata, ownership (157 types) and
  release version checks passed for all 20 packages. The Dapper, EF Core
  and OpenTelemetry PostgreSQL composition consumers passed against
  those packages. The local suffix identifies disposable test packages.
- Hosted release validation still governs the full consumer and AOT
  matrix. This review does not authorize publication.

## Runtime I/O sample before and after servicing

The raw file `benchmarks/SmartPipe.Benchmarks/results/sp231-05/runtime-io.csv`
records 72 workloads per build. Use the Release benchmark DLL with
`--runtime-io-latency <out.json>`, Debian 13, .NET 10.0.15,
`DOTNET_PROCESSOR_COUNT=2` and `DOTNET_TieredCompilation=0`. Use the same
RuntimeIo harness on v2.3.0 (stable), 68426bd (before) and the dependency
set in 3f5dab7 (after). Order was stable, before, before, stable, stable,
before, then three after runs. A third after run that overlapped the
repository checks was replaced with an isolated run.

Each process records three p99 values per workload, each from 10,000
items timed from emission to sink write or output read. For each workload
divide its median of nine p99 values by the matching stable median.
The table reports the median of those ratios across the 24 workloads
at each concurrency. Values above one mean higher latency.

| Concurrency | Before / stable | After / stable |
| --- | ---: | ---: |
| 1 | 1.016 | 1.052 |
| 8 | 0.977 | 1.096 |
| 32 | 0.983 | 1.095 |

Investigate the increase on a controlled host with interleaved runs
before drawing conclusions. For example, the synchronous 16-stage,
one-observer output reader at concurrency one had a stable p99 range
of 35–33,035 microseconds and an after range of 42–8,452. The median
ratio of 18.86 in that case is sensitive to scheduling. This sample
does not establish performance parity or justify a runtime optimization.
SP231-07 still needs throughput, contention and memory measurements.

## Dependabot refresh on 2026-12-19

#218 and #219 propose the same EF Core 10.0.16 versions already selected.
#215 uses OpenTelemetry 1.22.0 and #217 uses SQLite 11.0.1. The major
dependency decisions above still apply. Keep CsvHelper at 33.1.0 until
#216 (34.1.0) has separate parser, dialect and compatibility qualification.
