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

## 4. CURRENT_STATE

Last verified prior plan HEAD: 1a54a3e6ba2132015c549b63184d52eead321911.
Stable main base: 10f86e3b79479b96e381ab29b8ec10346ac64fbd.
Current milestone: SPX-26 R2 practical implementation.
Current slice: plan-only revision, SPX-00 pending.
Open PR: no experimental PR at last verified state.
Last CI: stable main CI 48980338851 success; no exact-head experimental CI verified.
Acceptance: plan narrowed; no implementation, tests, benchmark or performance claims accepted.
Known blockers: experimental automatic CI absent; independent baseline measurements absent.
Next allowed action: SPX-00.
Last updated from repository: 2026-12-12.
