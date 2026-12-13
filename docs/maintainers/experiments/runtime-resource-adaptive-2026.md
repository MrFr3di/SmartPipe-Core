# SmartPipe SPX-26 R2 — practical, proven-method implementation plan

Date: 2026-12-12. This document replaces R1 as the entire active scope. R1 is retained in [immutable history](https://github.com/MrFr3di/SmartPipe-Core/blob/1a54a3e6ba2132015c549b63184d52eead321911/docs/maintainers/experiments/runtime-resource-adaptive-2026.md), NOT an implementation backlog. Owner feedback rejects speculative research breadth: implement established useful methods, not an independent mathematical research program.

Branch: experiment/runtime-resource-adaptive-2026. Stable baseline: [2.3.0 main](https://github.com/MrFr3di/SmartPipe-Core/commit/10f86e3b79479b96e381ab29b8ec10346ac64fbd). No production source modified by this revision. No release commitment. Do not edit main, release workflows, versions, package graph or published artifacts. Maintain .NET 10, existing defaults, one executor, existing public API/ownership/lifecycle/NativeAOT contracts. No new dependency or public API without a demonstrated necessary use case and separate review.

## 1. Selected proven methods, concrete benefit and limits

| Established method | Concrete application | Decision |
| --- | --- | --- |
| Weighted semaphore / bounded backpressure, see [Microsoft ConcurrencyLimiter](https://learn.microsoft.com/en-us/dotnet/api/system.threading.ratelimiting.concurrencylimiteroptions) and [System.IO.Pipelines flow control](https://learn.microsoft.com/en-us/dotnet/standard/io/pipelines) | Prevent a count-bounded queue retaining an unexpectedly large estimated payload | Implement narrow opt-in input budget. BCL comparator; no new Core dependency by default. |
| Exact lease ownership and conservation, ordinary mutual exclusion and checked arithmetic | Return permits once; retain ownership until work actually completes; cancellation is not completion | Preserve and verify existing timed-attempt admission; reuse established patterns, no new universal resource ledger. |
| Fixed concurrency limiter / bulkhead (application-owned shared semaphore/ConcurrencyLimiter), [Microsoft HTTP guidance](https://learn.microsoft.com/en-us/dotnet/core/extensions/httpclient-factory-troubleshooting) | Prevent several pipelines overloading the same DB/API | Runnable shared-limiter example first; reuse library API, not a bespoke scheduler. Only add integration if existing composition demonstrably inadequate. |
| Synchronous ValueTask path, lazy initialization, equivalent monotone early exit | Remove avoidable allocations/dispatch work at profiled hotspots | One measured optimization at a time; no fusion or changed observable behavior without evidence. |
| Mathlab [TOM-005](https://github.com/definitely-stable/Mathlab/blob/f42aa108a2f9e15dadebf5c45fa4923cc435742b/docs/research/TOM-005-SEVEN-THEOREM-AUDIT.md) A/B and exact fail-fast ordering D | A/B only for comparing independent complete configurations with valid bounds; D only for explicitly independent pure validation checks | Use A/B offline if helpful; do not reorder arbitrary pipeline stages. D not an implementation milestone absent a concrete workload. |
| Mathlab APP-GIO [#931](https://github.com/definitely-stable/Mathlab/pull/931) methodology | Equivalent early exit, lazy allocation, identical-storage ablation | Use only the established generic technique after local profiling and proof of equivalence; draft algorithm itself not imported. |
| Mathlab TOM/UCT negative examples | Equal totals do not establish equal identities; approximate sketches cannot authorize exact resource release | Exact identity-based tests; no sketches for correctness. |

Mathematical correctness of an established method is not evidence that a specific SmartPipe implementation is correct or faster. No claim of scientific novelty. Do not use any unpublished/open theorem as a prerequisite or product guarantee. No Mathlab runtime dependency, Rust FFI or direct source copying.

## 2. Execution sequence

### SPX-00 — isolated qualification (first)
- Inspect workflow/contract rules; establish exact-head Linux/Windows validation using pinned actions, read-only permissions, no secrets or publish. Existing automatic CI filters main/integration/2.3.0 do not cover the experiment. Keep stable workflows and gates intact. Verify current baseline build/test, docs and relevant repository checks; record actual results. If CI cannot run, STOP before runtime changes.
- Published 2.3.0 baseline remains immutable; verify package/manifest evidence where accessible. No package changes.
- Exit: actual exact-head branch CI, record commands and relevant job IDs; no production delta.

### SPX-01 — small practical baseline (not a research program)
- Compare published 2.3.0 with same-source branch, direct bounded Channels and TPL Dataflow where semantic equivalence is achievable. Use existing benchmarks before creating new harnesses. Three workloads: cheap transforms, variable-size payloads with slow sink, HTTP/DB-like latency with cancellation/retries. Include fixed seed, correct result/attempt counts and separate offered/completed/dropped work. Equal semantics and effective capacities, otherwise label incomparable. Record throughput, p95/p99, allocations, peak measured heap/RSS, actual attempts and drain time. Use repeated paired runs on controlled hardware for performance conclusions; shared CI is correctness, not a tight timing gate.
- No broad competitor catalog, .NET 11 migration, new simulation engine or exhaustive matrix. .NET 11 runtime-only check optional if needed for compatibility, not a blocker.
- Exit: baseline evidence and prioritized concrete bottleneck list. No assertion of universal superiority.

### SPX-02 — weighted input backpressure (primary feature)
- Existing runtime input is bounded by item count; e.g., 128 items of 1 MiB each represent 128 MiB of payload before other costs. Add opt-in positive estimated weight limit for the input queue. Keep item cap independently. A deterministic estimator evaluates once per item; reject invalid/oversized weights explicitly, never infinite wait. Scope first to parallel lossless Wait path; unsupported modes explicitly reject configuration or defer; sequential bypass unchanged and documented. No memory cap claim for source-prefetch, one materialized pending producer item, active stages, expansion, outputs, observers, detached attempts, native/user/provider allocations or RSS.
- Prefer existing implementation patterns, ordinary lock/checked counters, single producer wait, FIFO. Compare BCL ConcurrencyLimiter in tests; Core currently has only Microsoft.Extensions.Logging.Abstractions external production dependency. Do not add a generic multi-resource scheduler. Do not add bounded bypass, dynamic resizing, priority, arbitrary weights for every resource or a second queue unless genuinely needed.
- Invariant: 0 <= reserved queued/reservation weight <= B; check w <= B-used before addition. Reservation transfer to queued envelope once on successful enqueue, release once on dequeue, failure/cancellation/abandonment. Explicit ownership handoff for racing writer/reader. Account any reserved but not enqueued weight conservatively. Source enumeration can hold materialized payload outside budget. Validate drain/cancel/fault races and all existing semantics; no double release or lost wakeup, bounded waiter count, no callbacks under lock. Independent small state oracle and regression tests, no separate theorem/Lean program.
- Measure 128 variable-size items, slow consumer, compare count-only with same workload. Verify peak queued weight bound and measured memory effect, no lost accepted work or steady-state new allocations with feature disabled. Proposed promotion target >=25% peak measured memory reduction in predefined heavy-tail workload, no credible >5% regression in matched primary goodput/p99 (targets, not claims). If no benefit, stop; do not extend budget to outputs/observers/whole-process.
- Exit: tests, exact-head CI, independently reviewed scope and opt-in compatibility; no publish.

### SPX-03 — existing resilience and shared resource limits
- 2.3.0 already implements retry budget, jitter, TimedAttemptAdmission and detached lease transfer in StageExecutor. Do not reimplement. Add practical sample using existing options and application-owned SemaphoreSlim or ConcurrencyLimiter across two pipelines targeting one HTTP/DB resource; release only after actual awaited underlying operation, not a timeout of the waiter. Use provider connection pool limits and one retry owner. No hidden retries for writes, no durability/idempotency guarantees.
- Verify with deterministic local fake provider: active physical requests never exceed cap even after timeout; cancellation, failure, late completion and shutdown; no unbounded waiters introduced, no disposal while work is live. Compare existing per-run limit to shared fixed limiter. Only if a reproducible integration gap remains, propose a small adapter in owning leaf, no global Core singleton or vector optimizer.
- Exit: runnable example, test, docs and actual CI. No public API unless necessary and reviewed.

### SPX-04 — targeted performance and adaptive correctness
- Inspect actual profile from SPX-01/02; only fix measured hotspots, using established allocation elimination, synchronous ValueTask completion, lazy initialization, cached delegates and simple equivalent dispatch. Preserve retry, lineage, observer, failure and cancellation semantics. No stage reordering, new executor, graph topology, pooling caller-visible data or dynamic code generation. Use equivalent direct oracle, paired benchmark, retain NativeAOT.
- Existing adaptive controller is completion-based; docs explicitly say cooldown can discard evaluated windows and retries are not decision inputs. Do not call documented behavior a defect without a reproducible bad workload. Verify current behavior and document operational guidance. If a concrete regression warrants it, compare existing fixed/adaptive settings and a narrowly scoped conventional AIMD/gradient adjustment; only implement improvement after actual evidence. No new statistical controller, confidence sequences or RL. Keep defaults.
- Exit: at least one independently qualified useful change or STOP with reason. Target >=15% allocation reduction OR >=10% throughput increase in predeclared profiled cohort, no credible >5% matched primary regression; inconclusive = HOLD.

### SPX-05 — practical acceptance
- Two real runnable examples (variable payload import and shared HTTP/DB resource). Clear user-facing capacity scope, output drain, actual timeout/cancellation, retry/idempotency and ownership semantics. No new AI/graph package.
- Run applicable full exact-head checks, compatibility, package-specific AOT/trim, Linux/Windows; soak selected workloads with slow downstream and repeated cancellation; archive evidence, no hidden skips. Compare to baseline. Review each slice; promote only minimal demonstrated changes through a separate reviewed branch under VERSIONING.md. Do not merge this whole branch or publish.
 
## 3. Removed from active scope (not deferred mandatory phases)
 
- Frontier C3/GF5 tensor, rational optimization certificates, multi-dimensional knapsack solver, certified planner, multi-resource price controller, GIO/ASET hypotheses and graph analytics.
- Komlos, Beck–Fiala, 3SUM/APSP, Gittins, network calculus capacity advisor, entropy diagnostics, confidence sequences and learning-augmented/RL algorithms.
- General stage-local topology, arbitrary DAG, full retained-work memory cap, output/observer budget, new packages, Mathlab integration and native FFI.
 
These may remain mathematical research in Mathlab. They do not address a proven required SmartPipe use case in this plan. No speculative experiment required to complete SPX-26. If future user demand or profiling identifies a specific deficiency, require a separate scoped decision; do not automatically reopen R1.

## 4. SPX-00 acceptance — 2026-12-13

Exact accepted infrastructure head: [d73844adae800550de1c09ecea759d26606e7683](https://github.com/MrFr3di/SmartPipe-Core/commit/d73844adae800550de1c09ecea759d26606e7683), [push CI 49034916130](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/49034916130) completed SUCCESS. 15 successful jobs, one intentionally skipped duplicate PostgreSQL matrix (actual PostgreSQL 17.11 and 18.6 separate jobs succeeded). Linux producer 150827397741, Windows replay 150831680398, exact head/scope 150827353729, documentation 150827397615, Windows baseline 150827397630, PostgreSQL package consumers 150831680369, both health concurrency jobs succeeded. Current-mode release-only/PR-only steps were not required and were skipped as designed. No CodeQL or Dependency Review on experimental push. Main stable release unchanged. Available original release artifact 16620638226, experiment package artifact 16643182743, Windows report 16643807057, PostgreSQL consumers 16643136734, docs preview 16642516703. Availability and job conclusions verified; ZIP contents not independently downloaded/rehashed in this pass. ACCEPT SPX-00.

## 5. SPX-01 practical baseline — implemented harness, pending measured qualification

Existing RuntimeIoAllocationBenchmarks and RuntimeResilienceControlBenchmarks provide detailed historical runtime/resilience coverage, not a 2.3.0 matched engine or variable-size payload comparison. Reuse existing BenchmarkDotNet project/entrypoint; add only SpxPracticalBaseline.cs and an opt-in diagnostic invocation. No production change, dependency change, new package, framework, or scheduler. Dataflow is part of the .NET 10 shared framework (Microsoft Learn Dataflow overview). Compare one-stage sink-backed semantic subset, not the entire SmartPipe feature set.

| Workload | Offered/accepted/committed | Workers | Input capacity | Work |
| --- | ---: | ---: | ---: | --- |
| cheap | 10000 | 4 | 128 | Value +1, verified sink |
| payload16 | 512 | 4 | 16 | Every fourth payload 1 MiB, others 1 KiB; lazy allocation and fill; 2 ms simulated sink delay |
| payload128 | 512 | 4 | 128 | Exactly the same input/work as payload16 |
| io | 250 | 4 | 128 | 2 ms simulated provider per attempt, transient first-attempt failure for IDs divisible by 5, one retry after 1 ms, exactly 300 attempts |

Methods: SmartPipe source, SmartPipe.Core exact NuGet [2.3.0] in a separately restored project with the identical harness source and Logging.Abstractions [10.0.12], direct bounded Channels, TPL Dataflow ActionBlock. Source project retains locked restore; isolated published restore uses official NuGet source and new isolated cache, generates and replays its lock, records downloaded nupkg SHA256, actual Core assembly SHA256 and harness hashes. Both use SDK 10.0.404. No publication. No network used by simulated workload. Bare Channels and Dataflow do not include full SmartPipe lifecycle, diagnostics, lineage, failure reporting, or policy semantics: matched workload only. Dataflow capacity includes executing items, hence input capacity + 4; same maximum accepted unfinished count, not the same instantaneous input queue guarantee. No universal superiority claim.

Every successful run verifies ID, transformed value, payload length and endpoint bytes, one commit per ID, exact offered/accepted/completed counts, per-ID attempt count, active attempts zero at end and <=4, logical outstanding bytes zero after completion, and loose capacity+workers+one pending item payload upper bound. SmartPipe checks actual metrics and terminal state; any unexpected output fails. Deterministic input rule rather than RNG; no timing-sensitive failure injection. Cancellation is a separate SmartPipe source/published cooperative blocked-provider control, no performance ratio, no retries, zero commits/active attempts after Cancelled. Accepted count from source resumption is exact on successful lossless runs, conservative observation on cancelled runs, not a runtime accepted metric.

Each timing process warms up once then runs one measured invocation; three fresh processes per method/workload in rotated order (48 timing reports); no concurrent benchmark methods. Whole-invocation elapsed, CPU, allocations, per-item source emission to successful sink completion ticks, nearest-rank p95/p99, source-exhaustion-to-completion/disposal time, offered-to-commit logical outstanding payload (includes materialized pending producer and active work; not exact queue bytes or physical memory). Eight separate memory-only fresh process runs sample managed heap estimate (GC.GetTotalMemory(false)) and working set (RSS approximation) about every 10 ms; sampling can miss peaks, includes process overhead, not memory caps or exact retained heap. Timing from memory runs is not used in performance comparisons. One cold memory diagnostic per pair is screening only. No timing threshold on hosted CI. Dedicated-host repeated paired runs required for promotion. Existing historical BDN results are not current measurements.

CI appends one diagnostics job to existing branch-only workflow. Raw JSON, environment, independent coverage/accounting/percentile recomputation, lock and SHA files, summary uploaded as spx-practical-baseline. Expected 48 timing + 8 memory + 2 cancellation reports. Build and all existing validation gates still required. No SPX-02 implementation until actual data is reviewed. If hosted results are noisy, use actual payload evidence for motivation and obtain controlled hardware data before claiming a performance advantage. If compilation/restore/run fails, diagnose rather than changing workload expectations or weakening gates.

Run locally after existing locked Release build:
```bash
dotnet run --project benchmarks/SmartPipe.Benchmarks/SmartPipe.Benchmarks.csproj -c Release --no-build -- --spx-baseline source payload128 timing artifacts/spx-baseline/local.json
```
Other engine labels channels/dataflow use source benchmark executable; published label is reserved for the isolated package build in workflow. Local memory and timing runs are separate. No .NET SDK or GitHub network available in assistant local container; hosted validation is the executable qualification.

## 6. CURRENT_STATE

Stable main base: 10f86e3b79479b96e381ab29b8ec10346ac64fbd.
Current milestone: SPX-26 R2 practical implementation.
Last accepted slice: SPX-00, exact head d73844adae800550de1c09ecea759d26606e7683, CI 49034916130 SUCCESS.
Current slice: SPX-01 harness implementation; exact-head results pending at commit creation.
Open PR: no experimental PR at last verified state.
Last CI: SPX-00 SUCCESS; SPX-01 must qualify its actual new head.
Acceptance: SPX-01 HOLD until hosted results and baseline evidence are checked. No measured improvement asserted.
Known blockers: actual comparative data and controlled-host performance qualification pending.
Next allowed action: verify SPX-01 exact-head CI and evidence, repair if needed, then select SPX-02 based on actual workload.
Last updated from repository: 2026-12-13.
