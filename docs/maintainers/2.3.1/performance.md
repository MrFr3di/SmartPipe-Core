# SP231-07 performance and experiment review

Reviewed 2026-12-19. No additional runtime optimization qualifies for
2.3.1. Use the existing count-based channel, worker and adaptive controller.

## Experiment inventory

The fifteen remote refs under `experiment/` share the 2.3.0 baseline.
Thirteen are reachable from 9903fd1, including two names at that tip.
The other two were compared separately. Each row lists tip commits in
the order of the names. The staging names below omit `-staging`.

| Refs | Commits | Decision |
| --- | --- | --- |
| runtime-resource-adaptive-2026, spx04b2c-qualification | 9903fd1, 9903fd1 | Retain the qualification results. No branch merge. |
| spx01-baseline | 356d843 | Preserve serialized sink behavior in comparisons. Its benchmark correction applies to the experimental harness only. |
| spx02a, spx02c-qualification | e133aa0, 79da5cb | Defer weighted admission. Paged p99 was 6.88 times count-4 despite better throughput. Queue weight excludes active calls, detached operations and source prefetch. A new admission contract needs a separate design. |
| spx03a-shared-resource | e9de805 | Adopt the [shared limit recipe](../../runtime-contracts.md#sharing-a-provider-limit-across-runs) and seven SharedResourceLimiterTests with a controlled provider. |
| spx04a-runtime-cost, spx04b1-profile, spx04b1b-allocation, spx04b1b-symbol | 37085dd, 355c6e2, 5c9c4e3, 124ab99 | Keep EventPipe and stack attribution in the experiment. Sampled allocation weight cannot establish a production speedup. |
| spx04b2a-paired, spx04b2a-link-recovery | 625090e, eb02783 | Use the corrected baseline for replay. The historical link correction is already covered by SP231-04. |
| spx04b2b-wrapper, spx04b2b-wrapper-recovery | 1c3764a, 584bd76 | Identical production sources. Adapt three worker cases to FailureAction and the current channel. Check writer closure, exception identity and cancellation tokens after suspension. Leave the wrapper optimization on hold. |
| spx04b2c-dedicated | 2c7174b | Launcher, workflow and notes only. Run 50081134597 succeeded for the experiment headed by 9903fd1. No dedicated-host qualification is claimed for the launcher. |

## Independent replay

Use `benchmarks/SmartPipe.Benchmarks/verify-spx-runtime-ab-evidence.py`
and its adjacent runner from 2c7174b with baseline
`eb0278393c6631f032a7f5adc6a6a41e6268bfdf`. The two JSON files named by
artifact ID under `benchmarks/SmartPipe.Benchmarks/results/sp231-07/`
are the replay output. Both archives passed SHA-256, CRC, report hash
and paired ratio checks. Each includes seven pairs, 378 runtime rows
and 210 microbenchmark rows. Preserve both results.

| Run / artifact | Candidate | ZIP SHA-256 |
| --- | --- | --- |
| 49711070850 / 16959796733 | 584bd7613265d654466400f64639f1d427975c62 | f10d9daeb617e1ffe70fe0787e9791d9537426123a94f61cd525d12935049964 |
| 50081134597 / 17129592155 | 9903fd1e8b854283a8c34d1458e8cdfb8a45f072 | d4e4c7ba1b14b8a3a4ce4dae685cbb4e2edba1065c5ca216a10588567f1792ed |

Parallel explicit-correlation allocations fell 15.8% and 16.2%.
Sequential explicit-correlation throughput fell 14.7% and 5.9%,
breaching the predeclared 5% guard twice. The first p99 also rose
6.3%. Both verdicts remain HOLD. Reconsider only after the frozen
dedicated-host calibration and paired protocol.

## Local interleaved comparison

The same results directory contains `runtime-io.csv` and `pipeline.csv`.
Compare v2.3.0 and the candidate at e676639 in Release, SDK 10.0.404,
.NET 10.0.15, Debian 13, concurrent workstation GC, two logical
processors, DOTNET_PROCESSOR_COUNT=2 and DOTNET_TieredCompilation=0.
Run stable, candidate, candidate, stable, stable, candidate. For each
build invoke the benchmark DLL in separate processes with these arguments.

```text
--runtime-io-latency <unique-json-path>
--filter '*RuntimePipelineBenchmarks.TypedPipeline*' --inProcess --warmupCount 3 --iterationCount 5 --invocationCount 16 --unrollFactor 1 --threading --artifacts <unique-directory>
```

Medians of three process means per 10,000 items follow. Allocation and
lock contention are per invocation. Conversion from rounded MiB to
bytes per item is approximate.

| Workers | Time ms, stable → candidate | B/item | Contentions |
| ---: | ---: | ---: | ---: |
| 1 | 16.85 → 15.84 | 498 → 498 | 0 → 0 |
| 4 | 31.18 → 26.50 | 1,459 → 1,450 | 24.9 → 19.3 |
| 16 | 30.57 → 31.06 | 1,397 → 1,462 | 13.4 → 6.7 |

Using [the same p99 aggregation](dependency-servicing.md#runtime-io-sample-before-and-after-servicing),
the median ratios across 24 workloads at concurrency 1, 8 and 32
were 0.983, 1.044 and 1.029. The earlier uniform rise did not repeat.
Individual workload ratios still ranged from 0.305 to 27.611.
Allocation at 16 workers and scheduling-sensitive tails warrant
follow-up. Three noisy process pairs cannot prove parity. Retain the
[Exact expiry and storage findings](circuit-qualification.md) including
the high-concurrency throughput risk. These measurements do not
override the separate experimental guards.

## Local test evidence

The ten worker and shared-limit cases passed five consecutive focused
runs. The full Release suite passed 3,836 tests with PostgreSQL 18.6
and zero skips. The workflow now requires at least ten cases in the
focused run. No experimental workflow, API or production code was copied.
