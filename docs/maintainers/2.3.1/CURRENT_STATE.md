# SmartPipe 2.3.1 release gate

Published 2026-12-20. [SmartPipe 2.3.1](https://github.com/MrFr3di/SmartPipe-Core/releases/tag/v2.3.1)
is immutable at `8f38152c62ef4e489bc711775c1e32c7a116c843`.
[Archived evidence](../../../evidence/2.3.1/index.json) records the package
digests, job identifiers and original Actions ZIPs. Earlier checkpoints
below describe decisions at the time of each review.

- SP231-00 A–B. [Release evidence](evidence.md) for immutable
  [v2.3.0](https://github.com/MrFr3di/SmartPipe-Core/releases/tag/v2.3.0)
  at `10f86e3b79479b96e381ab29b8ec10346ac64fbd` is preserved separately.
- SP231-00 C. After verifying the three archives, 42 assets and 20 NuGet
  payloads, advanced the repository pair to 2.3.1 / 2.3.0. All 20 package
  graph entries select previous-stable. Only comparisons with 2.2.1 may
  load its Core and Logging transition suppressions. The immutable
  `eng/baselines/2.1.2` remains the legacy ownership and forwarding reference.
- SP231-00 D–E. Target `integration/2.3.1` for slices. Require the exact
  integration commit to pass CI, documentation, CodeQL and release validation
  before merging to main. Apply the [release procedure](../../../VERSIONING.md)
  to the accepted main SHA. Require a dated changelog, successful dry run,
  explicit publication and the [archive handoff](evidence.md) for each release.
  No one-time MINOR exception applies to this patch.
- SP231-01. [Contract audit and decisions](contract-audit.md) cover C01–C17
  and F01–F07 at the baseline. The follow-up below supersedes the
  original decisions for F01 and F07.

## Baseline verification before runtime changes

SDK 10.0.404, Linux, locked restore, Release build with warnings as errors,
PostgreSQL 18.6. The regular suite passed 3,745 tests with zero skips.
The isolated F01 probe failed as documented and is kept as a patch outside
the regular suite. Workflow structural and release validation tests passed.

Local verification version `2.3.1-rc.1` only. Pack, graph, metadata,
ownership (157 types) and release version checks passed for 20 package
pairs. These results do not constitute a hosted 2.3.1 release run.

## Runtime follow-up

F01 now has an integrated regression test for sequential and parallel runs.
F07 is part of the Linux and Windows Hosting matrix. It exposed F08, a
counter increment before retry execution. The runtime now counts attempts
at execution start. See the [follow-up evidence](contract-audit.md#follow-up-verification).
Release validation and publication are separate decisions.

At `dbf7b7f`, the local suite passed 3,754 tests without skips on Linux
with PostgreSQL 18.6. F07 passed 12 additional isolated runs and both
Hosting jobs in run `49086003459` (Windows `150991481674`, Ubuntu
`150991481767`). The overall run failed the documentation link check when
the DOI resolver returned 403. The audit retains the bibliographic
identifier. The run itself returned HTTP 404 on 2026-12-20.

## SP231-02

[CircuitBreaker qualification](circuit-qualification.md) extends C08 with
generation races, independent sampling models and paired measurements.
The Bucketed clock callback fix and Exact bulk expiry optimization retain
the permit API and default mode. No production throughput guarantee follows
from the local measurements.

## SP231-03

[Resilience and admission](resilience-admission.md) extends C04–C09 with
R01–R08. Both sampling modes exercise cancellation, source faults, breaker
recovery, retry accounting, detached attempts and output pressure. No
runtime or public API change was needed.

## SP231-04

[Streaming and data integrity](streaming-integrity.md) covers C09–C11.
The JSON cancellation regression was reproduced before the fix. Channel,
CSV, Dapper and PostgreSQL changes are test-only. The integration branch
starts at the qualified SP231-03 commit `14f08ab`. The SP231-02 throughput
trade-off remains open for performance qualification.

[PR #213](https://github.com/MrFr3di/SmartPipe-Core/pull/213) merged at
`ed11aea86013bd56fc722780bf0c7ec9f44836f8` after CI 50230072595 and
50230068524 passed on `b0edeb8`. Post-merge runs on the identical tree
all passed (CI 50232027515, Documentation 50232027534 and CodeQL 50232027538).

## SP231-05

[Dependency servicing](dependency-servicing.md) records the consolidated
.NET 10 and Npgsql update, CI security fixes, deferred major dependencies
and local package checks. The release gate remains closed.

[PR #214](https://github.com/MrFr3di/SmartPipe-Core/pull/214) passed CI
50232063253 and 50232099195 on `072017d` and merged into integration at
`58dfff4ca6665e964f969c2e7b0401223ce9bba8`. Post-merge checks passed in CI
50451049614, CodeQL 50451049540 and Documentation 50451049539.

## SP231-06

[Diagnostics and algorithms](diagnostics-algorithms.md) adds an HTTP
trace privacy check and HyperLogLog merge checks. All 3,826 local
Release tests passed on Linux with PostgreSQL 18.6, zero skipped.
Only comments changed in production sources.

## SP231-07

[Performance and experiment review](performance.md) records the fifteen
experiment refs as of 2026-12-19, both hosted replays and local comparisons.
Retain the production worker and count-based queue. Carry forward only
the application recipe and lifetime regressions. No publication.

## SP231-08

[System validation](system-validation.md) covers W1–W6 in the packaged
PostgreSQL consumer category. Local Release build, 3,836 tests without
skips, 20 package checks, 157 ownership entries and 100 rounds passed.
The package version used for this local run is disposable. Keep the
changelog in development and stop before publication.

## SP231-09 and follow-up qualification

Integration commit `66997752c66e0136dc5855ca1c251971e4d7ac38` passed
CI run `50455993459`
and rc.9 validation run `50456015955`.
[Production hardening](production-hardening.md) adds drain fault corrections,
transport tests, provider replacement and a thirty-minute workload report.
Integration commit `96b205fbaddb4254cd3cda64f2e1dee35d719714` passed
CI run `50518279379` and rc.10 validation `50518295454`. All 40 archives
matched the manifest. Locked consumers passed on Linux (63), Windows (63)
and PostgreSQL (8).

## Final validation follow-up

The initial main dry run `50529405261` passed on the second attempt using
the original producer artifact. A subsequent check against its Core package
reproduced a stalled metrics update after a NaN sample. PR #225 supersedes
that dry run. The updated dry run `50606790325` passed. Publication run
`50637706080` stopped before the first push on both attempts because the
publisher lacked the pinned SDK. PR #226 added per-job SDK setup and a
NuGet CLI check. The owner authorized a fresh cycle after confirming all
20 package IDs and their symbols were absent and the tag did not exist.

## Accepted release

CI `50644225487`, dry run `50644272198` and publication `50647514852`
used the same accepted SHA. The publishing run completed on attempt one.
The three ZIPs passed SHA-256 and CRC checks. All 42 assets matched
the producer bytes. All 20 NuGet payloads matched after excluding the
repository signature. The public Core package completed the two-call NaN
regression probe. The previous comparator stays unchanged in this receipt.
