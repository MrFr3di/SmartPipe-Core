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

## 6. SPX-01 hosted evidence and corrected comparison — 2026-12-13

Exact diagnostic head d4b74bc2805d200d2bb8f86f161679ed13eb1428, [CI 49085780563](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/49085780563): 16 successful jobs, one intentionally skipped duplicate PostgreSQL matrix. Original [diagnostic job 150990811256](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/49085780563/job/150990811256) reports verification of 48 timing, 8 memory, 2 cancellation reports. Artifact 16664890132, 526821 bytes, upload digest a151216830209f79251f27eefd9c5c25024dc4adb2a8af56206b39788aa753cd, actual retention 7 days. Read the original job log summary; ZIP not independently downloaded/rehashed. SPX-01 baseline collection accepted for screening and within-engine queue-size comparison. Controlled-host promotion gate remains open.

Timing medians, source / published / Channels / Dataflow, respectively:

| Workload | Items/s | p99 (ms) |
| --- | --- | --- |
| cheap | 152597 / 153845 / 1708964 / 1403213 | 2.164 / 2.341 / 0.101 / 0.110 |
| payload16 | 467.74 / 468.35 / 1858.57 / 1864.28 | 46.532 / 46.738 / 13.447 / 13.240 |
| payload128 | 462.84 / 463.46 / 1874.56 / 1861.80 | 290.636 / 292.342 / 73.858 / 73.330 |
| io | 1428.58 / 1433.97 / 1454.62 / 1457.58 | 94.844 / 96.026 / 95.194 / 94.175 |

Source peak outstanding payload bytes 6306816 vs 35752960 (capacity16 vs capacity128); sampled heap 15193816 vs 72706872; sampled working set 66891776 vs 123727872. Published independently exhibits the same logical outstanding bytes. Lowering count capacity reduces outstanding payload by 82.4%, with no observed throughput penalty in this specific workload. Memory estimates are single sampled runs, not exact retained heap or a general memory guarantee. GO for narrow internal weighted input primitive.

Important independent source-review correction: SinkExecutor<TOutput> uses SemaphoreSlim(1,1) and awaits each sink write under that gate. Original direct Channels/Dataflow workloads allowed four concurrent sink writes, so their payload throughput/p99 are NOT semantically equivalent to SmartPipe. Cheap and io also have different sink admission semantics even with synchronous sink. Do not rank engine overhead from these comparisons. Correct the harness by matching a single physical sink writer for the direct methods and independently asserting peakConcurrentSinkWrites == 1 for every successful timing/memory report. Preserve original evidence; repeat all workloads. Do not change runtime sink ownership or expose concurrent sink writes as part of this experiment.

## 7. SPX-02A — internal weighted queue qualification

Implement internal WeightedInputQueue<T> only, no runtime wiring or public API in this slice. Reuse a single bounded BCL Channel<Entry>, not a second queue or replacement executor. Entry is a value record containing payload and positive long weight. One producer in flight, multiple consumers, Wait semantics only. Reject nonpositive and oversized weight immediately; overlapping producer calls reject explicitly. Under one ordinary Lock, check weight <= limit - reserved, TryWrite and add weight; TryRead and subtract the exact stored weight under the same lock. No observer/estimator callbacks under the gate, no synchronous channel continuations. A single lazily allocated asynchronous change signal covers count/weight pressure, read and completion; a cancelled writer clears its registration. Close wakes pending writes; accepted entries remain readable. After closing and joining consumers, DiscardRemaining releases accounting for abandoned entries without disposing caller payload. Limit is on queued weight only; no source prefetch, materialized pending producer, active work, outputs, observers, detached attempts or heap/RSS bound. Cancellation may lose a race to successful enqueue; a successful write is accepted and a failed/cancelled write consumes no weight. Long.MaxValue handled by subtraction, not unchecked addition before comparison.

Qualification: 14 test cases covering independent count/weight limit, invalid configuration/weight, overflow boundary, pre-cancelled and blocked cancellation, concurrent writer rejection, close and fault/abandonment, 128 cancel/dequeue races, 2000 unique IDs with four readers, three deterministic FIFO/count/weight reference-model configurations. CI explicitly invokes WeightedInputQueueTests with minimum 14 and retains all existing Linux/Windows checks. Corrected baseline verifies sink serialization in the C# ledger and Python evidence gate. Actual test/measurement results pending on new head; no claims of runtime benefit or full feature completion.

Next SPX-02B only after accepted 02A tests and corrected comparison: determine typed estimator registration/snapshot contract, integrate once in existing producer/worker parallel Wait path (disabled path unchanged), define explicit unsupported settings and oversize/fault semantics, ensure supervisor cleanup and exact dequeue release. Add runtime integration tests and weighted-vs-count-only workload (fixed count cap, predeclared weight budget, same serialized sink and offered workload), validate benefit on controlled host before promotion. No API/package changes in 02A.

## 8. SPX-02A acceptance and corrected baseline — 2026-12-13

Exact head e133aa0b00729cb63e8726dfe89a16efa49e6e5e, [CI 49133769386](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/49133769386) SUCCESS: 16 successful jobs, one intentionally skipped duplicate PostgreSQL matrix. [Diagnostics job 151142774791](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/49133769386/job/151142774791) passed the mandatory WeightedInputQueueTests minimum-14 gate and verified 48 timing, 8 memory, 2 cancellation reports with matched serialized sink writes. Artifact 16684741508, 528400 bytes, upload digest bceee320159210ddf5d769c873e23dc840a8b5c93447862ede8a954492c1c28a; original job log and artifact metadata verified, not independent ZIP download/rehash.

Corrected median throughput (items/s):

| Workload | Source | Published 2.3.0 | Channels | Dataflow |
| --- | ---: | ---: | ---: | ---: |
| cheap | 252425.81 | 248483.63 | 390606.69 | 429048.29 |
| payload16 | 468.58 | 472.20 | 464.64 | 465.26 |
| payload128 | 451.39 | 474.96 | 449.16 | 454.58 |
| io | 1444.83 | 1443.05 | 1463.07 | 1460.55 |

Source count16/count128 logical outstanding bytes again 6306816/35752960; source sampled managed heap 15167320/72681480, working set 66752512/122908672. These are screening observations on hosted infrastructure, not independent controlled hardware conclusions. The fourfold payload throughput difference in the original harness disappears after matching sink serialization. ACCEPT SPX-02A; GO for internal runtime integration. Do not infer universal speedup or promote from this evidence alone.

## 9. SPX-02B — internal runtime integration and matched A/B

Keep the public API frozen while qualifying the actual opt-in path. An internal immutable InputWeightBudget<TInput> contains a positive long limit and synchronous Func<TInput,long> estimator. The definition options snapshot preserves this reference; typed compiler rejects a mismatched input type before factories run. Estimator delegate is caller-owned, deterministic and safe for concurrent definition reuse. It is called once per offered envelope, outside all queue locks; an item can be offered but not accepted when cancellation wins. Invalid or oversized weight faults the run, as does a non-cancellation estimator exception. Fixed parallel concurrency (MaxConcurrency > 1), InputFullMode.Wait only; adaptive, sequential and dropping combinations explicitly reject. Existing behavior when unconfigured is unchanged.

The existing TypedPipelineExecutor selects the ordinary Channel or one WeightedInputQueue per run. Separate opt-in producer/worker loops retain the original count-only per-item loops verbatim; no additional per-item allocation, delegate call or conditional in those original loops. Both paths use the same PipelineProcessingSupervisor, stage executor, output, sink, retry and component lifetime logic. Weight is released on dequeue (including before any stage/retry); a successful enqueue owns the stored weight even when cancellation races. Close admission on producer completion/error; after supervisor joins all consumers, discard abandoned weighted entries without processing/disposal, observe any queue completion exception, and clear the queue reference. InputQueueDepth reports actual weighted item count while active and zero after cleanup. Weight is not a bound on all live payloads or process memory. No new public API or external package; a separate API review is required before exposing the feature.

20 integration test cases explicitly gated, in addition to the prior 14 queue cases and existing full Linux/Windows validation. Configuration errors and type mismatch before activation; independent count/weight pressure, exactly-once estimator, graceful drain, cancel/abort while weight-blocked, worker and source fault, StopPipeline, invalid/oversized weights, estimator exception, concurrent reusable definition starts, retry does not reestimate. Tests use deterministic gates rather than sleep-based pressure assertions. No assertion of passing until exact-head CI.

For a matched A/B screening comparison the same source executable, workload payload128, count cap 128, four workers, one serialized sink writer, 512 deterministic payloads and same accounting are used. The weighted arm sets a 4 MiB queued payload budget using actual byte-array length. The unweighted arm is unchanged; retain capacity16 as a practical control because a smaller fixed count cap may suffice on a regular payload distribution. Weighted reports must match source arm spec and assembly SHA, complete all identities and attempts, and preserve the conservative outstanding-payload upper bound of 9 MiB = 4 MiB queued + 4 active workers at 1 MiB maximum + 1 materialized pending producer item. This is a diagnostic logical payload bound, NOT a heap/RSS guarantee. No timing threshold on shared CI. Three fresh timing processes per weighted arm, adjacent to source runs with alternating order, plus one separate memory run; 51 timing, 9 memory, 2 cancellation reports in total. The shared harness still builds unchanged against published 2.3.0; only the source-only partial harness accesses the internal experimental option. Raw outputs and coverage/percentile checks remain mandatory.

Next: review 02B exact-head CI and actual A/B evidence. If logical correctness and screening pass, qualify controlled-host paired runs, more varied payload distributions (including small-item bursts) and disabled-path allocation checks before deciding whether weighted mode offers a useful advantage over fixed count16. A separate public API review and contract tests are required before promotion. Do not claim a memory reduction or publish packages before evidence and review.

## 10. SPX-02B diagnostic evidence — 2026-12-13

Exact head a35ba3076621272fa8c2db4ff67e9cd1cea325c1, [run 49139542048](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/49139542048), [diagnostic job 151161053399](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/49139542048/job/151161053399) SUCCESS. Both mandatory test invocations report Passed (minimum 14 queue and 20 runtime cases); 51 timing, 9 memory and 2 cancellation reports validated. Artifact 16687271423, 552638 bytes, upload digest b5e3006d9572186e79200ff2e86ae007967253b70e7665592043ea3029f4623c. Original job log and artifact metadata verified, not independent ZIP download/rehash.

| Metric | Count128 | Count16 | Weighted128/4 MiB |
| --- | ---: | ---: | ---: |
| Throughput median items/s | 453.1213 | 445.5281 | 449.1464 |
| p99 median microseconds | 296221.808 | 49898.642 | 45960.412 |
| Allocated bytes median | 135529672 | 135589256 | 135683448 |
| Timing median peak outstanding bytes | 35752960 | 6306816 | 5258240 |
| Memory-run peak outstanding bytes | 35752960 | 6306816 | 6305792 |
| Sampled heap bytes | 72666240 | 15214824 | 16293616 |
| Sampled working set bytes | 122073088 | 66494464 | 68784128 |

The weighted arm meets the 9 MiB logical bound and reduces heap versus count128 in this screening run; count16 achieves comparable throughput, outstanding bytes and lower sampled heap. Therefore weighted mode is NOT yet justified relative to tuned count-only. Cheap disabled source/published median allocated bytes 13628192/13598128 (about +0.22%, or +3.01 bytes/item in the complete diagnostic invocation); throughput 249003.98/253777.48 items/s and p99 642.793/565.121 microseconds. These are shared-runner observations, not proof of allocation-free disabled behavior or of a latency regression.

Final exact-head acceptance: run 49139542048 completed SUCCESS (16 successful jobs, one intentionally skipped duplicate PostgreSQL matrix, zero failures). Linux producer job 151161053447, Windows replay job 151165863126, and PostgreSQL package consumers job 151165863152 succeeded. Windows replay verified the producer artifact, current package graph, metadata, ownership, correctness/concurrency and warning gates. Producer packages artifact 16687791620 (1180525 bytes), Windows reports 16689040622 (68544 bytes), PostgreSQL consumer reports 16686763677 (6067 bytes); all unexpired at verification. These are CI results and artifact metadata, not an independent ZIP audit. ACCEPT SPX-02B for internal integration and hosted screening; GO for SPX-02C benchmark-only qualification. Controlled-host promotion gate remains open.

## 11. SPX-02C — discrimination and controlled-host qualification harness

Prepare in a separate staging ref based on the exact SPX-02B head; activate only after full SPX-02B CI succeeds. Reuse existing shared harness and source-only weighted entrypoint, no runtime, public API, package or dependency edits. Predeclared profiles:

| Profile | Items | Large items | Ordering / source behavior |
| --- | ---: | ---: | --- |
| payload | 512 | 128 | Every fourth item 1 MiB |
| clustered | 512 | 128 | Four groups: 32 large followed by 96 small |
| paged | 512 | 32 | Sixteen pages: two large then 30 small; 40 ms simulated fetch delay between pages |

All other payloads 1 KiB; four workers and serialized 2 ms sink, same identities and data integrity checks. No RNG. The clustered profile preserves the original histogram while varying order. The paged profile models a small-item-dominated batched producer; pauses are deliberately synthetic, not calibrated provider claims. Whole-run throughput includes source pauses, per-item latency starts after item materialization (excludes time before emission). Four controls: count4, count16, count128 and weighted count128/4 MiB. Count4 is the strict worst-case equivalent queued byte cap because individual payload <=1 MiB. All arms retain FIFO input admission and same processing semantics. The additional profiles do not run direct Channels/Dataflow with unmatched source pauses.

The cross-platform standard-library Python runner run-spx-qualification.py uses fresh sequential processes, rotates/reverses order, verifies exact spec, Core DLL identity, counts, per-ID attempt evidence, latency percentiles, elapsed/throughput relation, sink concurrency, separate memory measurement, and conservative outstanding bounds (9 MiB for count4 and weighted). Positive fixture and nine negative mutations for independent verifier. Reports raw JSON, execution order, environment and source/published DLL/harness hashes, min/median/max and within-round weighted/control ratios. Separate cheap source/published timing cohort screens disabled-path allocations and performance. Hosted screening: 3 timing, 1 memory repetition per payload arm plus 3 cheap source/published timing pairs = 54 reports, additional to 62 existing baseline reports. Controlled-host defaults 7 timing, 3 memory = 134 reports, fresh processes, no concurrent runs. Local default builds the checked-out source with locked restore and identical shared harness against exact 2.3.0 in a separate temp directory and package cache, records package hash/lock. Existing DLL override records operator/CI-supplied provenance. No automatic PASS on performance; host label is not evidence of dedicated hardware.

Local preparatory validation (not a runtime benchmark): copied the exact runner Git blob 3b7775dcb73535dc115b6dd471c6937b27c6e460, confirmed its Git hash, passed Python compilation and positive fixture/nine negative mutation self-test. A synthetic orchestration test substituted fabricated reports for subprocess output, exercised both 54-report and 134-report matrices, checked all raw files, 26 summary groups, 18 ratio cohorts and unit ratios for equal inputs. This tests the runner logic only. No local .NET SDK, no real new profile measurements, and no controlled-host evidence yet.

On a quiet dedicated host (pinned SDK, stable power mode, close unrelated workloads, record CPU/OS/GC), from clean exact checkout:
```bash
python benchmarks/SmartPipe.Benchmarks/run-spx-qualification.py --output artifacts/spx-qualification-local --host-label dedicated-local
```
Output directory must not already exist. Verify raw evidence/paired variability, do not aggregate host runs as though matched. If weighted cannot show >=25% peak measured memory reduction versus count128 with no credible >5% regression in matched primary goodput/p99, STOP or repair. Additionally require a concrete use case where the equivalent-bound count4 or practical count16 loses useful throughput or fails the required byte budget while weighted maintains the bound and goodput; otherwise prefer simpler count-only guidance. Memory observations are sampled, not exact retained heap. Disabled path compare same-build-harness source/published allocation and timing, inspect any credible regression; do not infer per-item allocation freedom solely from a noisy complete-invocation metric. If controlled-host evidence is unavailable or inconclusive, HOLD; do not expose public API. Separate API review and contract tests remain required.

## 12. SPX-02C hosted screening evidence and decision — 2026-12-13

Exact head 79da5cb05ef8e6f1d8a910f39718de0febab2068, [CI 49147801756](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/49147801756), [diagnostic job 151187512371](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/49147801756/job/151187512371) SUCCESS. Both specialized test invocations Passed; 62 original and 54 additional reports verified, positive fixture and nine negative mutations passed. Artifact 16690396804, 860147 bytes, upload digest 4a567acee67acff237d2ce7e5ad3b54b77d8331cd52f7927e6f3ad6d9c634531. Verified original log and metadata, not independent ZIP download/rehash.

| Profile | Arm | Median items/s | Median p99 us | Sampled heap bytes | Sampled working set bytes | Memory-run peak outstanding payload bytes |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| regular | count4 | 454.172 | 22085.713 | 6822792 | 60534784 | 3151872 |
| regular | count16 | 457.715 | 49095.168 | 15195400 | 66580480 | 6306816 |
| regular | count128 | 455.080 | 297389.105 | 72654040 | 123633664 | 35752960 |
| regular | weighted | 452.398 | 46161.556 | 15201856 | 65437696 | 6305792 |
| clustered | count4 | 458.300 | 20960.901 | 34781104 | 88281088 | 9437184 |
| clustered | count16 | 460.601 | 48164.653 | 70153296 | 132055040 | 22020096 |
| clustered | count128 | 459.172 | 294300.198 | 72568440 | 123682816 | 38895616 |
| clustered | weighted | 458.554 | 228097.988 | 19189088 | 75972608 | 9437184 |
| paged | count4 | 352.205 | 21134.602 | 5126680 | 59871232 | 2104320 |
| paged | count16 | 461.023 | 47997.504 | 4995488 | 58261504 | 2116608 |
| paged | count128 | 459.417 | 294100.458 | 18275992 | 73318400 | 8516608 |
| paged | weighted | 459.945 | 145384.227 | 9405760 | 62578688 | 4258816 |

Hosted screening finds a real workload-dependent tradeoff. Against count128, weighted sampled heap falls approximately 79.1%, 73.6%, 48.5% for regular, clustered, paged, with median throughput within 1% and lower median p99 in all three. Against count4 (same conservative worst-case bound), paged weighted throughput is approximately 30.6% higher, but its p99 is 6.88 times higher. Against count16, paged throughput is comparable and weighted p99 is 3.03 times higher with larger sampled heap; clustered count16 exceeds the common 9 MiB logical outstanding bound (21 MiB observed versus weighted 9 MiB), while weighted p99 is 4.74 times higher than count16. Count4 is preferable for regular when small queue meets the requirements. Weighted is a strict-budget option for mixed sizes and source stalls, not a universal latency or memory optimization versus tuned count-only. Source prefetch and active/late work remain outside queue weight. Do not equate synthetic client-side payload with process RSS.

Disabled cheap path: median source/published paired throughput ratio 1.02448 (range 1.00065–1.02491), allocation ratio 1.00183 (0.99868–1.00383), p99 ratio 0.98808 (0.94976–0.99177). No evident substantial regression in this screening cohort; not proof of no per-item allocations or controlled-hardware noninferiority. Full paired ratio artifact available but only rounded group medians and disabled ratios independently read from log. Do not infer confidence intervals or make promotion decisions from one cold memory observation.

Final exact-head acceptance (2026-12-14): CI 49147801756 completed SUCCESS, 16 successful jobs, zero failures, one intentionally skipped duplicate PostgreSQL matrix. Linux producer 151187512579, Windows replay 151192133977, PostgreSQL package consumers 151192133907 all succeeded. Producer package artifact 16691071195 (1180576 bytes), Windows report 16691133765 (68477 bytes), PostgreSQL consumer report 16690637436 (6061 bytes) unexpired at verification. Artifact metadata and job results verified; no independent ZIP audit. ACCEPT SPX-02C hosted qualification; GO for independent SPX-03A. Decision: Weighted public API and promotion HOLD until dedicated-host run and separate API review; retain current internal experimental code and predeclared runner. Do not add more speculative benchmark profiles or tune thresholds after seeing results. No dependency or package changes. Independent SPX-03 sample/tests can be staged while the promotion gate remains open; activate only after exact-head full SPX-02C success. This scheduling refinement does not accept or promote weighted mode, and any eventual stable delivery of SPX-03 must be separable from unpromoted weighted changes.

## 13. SPX-03A — application-owned shared physical limit (qualification)

Existing TimedAttemptAdmission is per run, includes finite-timed active and detached attempts, and is not a cross-run or provider-resource bound. The stage executor transfers detached timed leases to the observation registry. Explicit disposal waits for late observation; a finite finalization timeout may fault public Completion before physical work ends. No new Core scheduler or global limiter required for the demonstrated use case.

Implement executable public-API example in SharedResourceLimiterTests using one application-owned SemaphoreSlim(1,1), two independently started definitions, finite timed admission of one per run, one controlled fake provider and unique request IDs. Compare without shared gate (two overlapping physical calls) and with shared gate (one). Use deterministic signals rather than sleep-based pressure assertions. Additional tests: bounded finalization timeout detaches noncooperative first request, public Completion faults but shared permit remains held and explicit DisposeAsync waits; second run waits until actual first request completes; cancel or attempt timeout while waiting never releases another run's permit or starts a provider operation; late success and late fault both release only after actual completion; provider fault releases and second run succeeds. The test explicitly disables retry and uses infinite cooperative cancellation grace for waiting timeout, so cancellation of the waiter is observed before terminal completion. Assert physical active/peak, per-ID calls, terminal outputs, gate count and deferred runtime-owned transformer disposal where applicable. Seven new test cases explicitly gated, keep all prior tests and stable checks. No real network, no production changes and no performance claims. Provider deliberately ignores cancellation after start only for deterministic test. The sample uses existing public pipeline API; test clock is a test seam.

See [shared resource recipe](shared-resource-limiter.md). This is an application composition example, not a promise of bounding server-side work after client cancellation, and not a general resource framework. Waiters are limited here by finite per-run worker and timed-attempt admission bounds, a fixed finite set of two pipelines, and no retry overlap. Use appropriate provider pool limits and bounded resource admission at the application boundary for other callers. Share the same limiter across all relevant calls; do not dispose it until all runs and detached attempts have joined. If the provider never completes, explicit disposal may never complete. Do not use a timeout of the waiter as evidence of actual completion.

## 14. SPX-03A acceptance — 2026-12-14

Exact head e9de805258e56455f22e5f12e14ad69efb7a0bad, [CI 49159323784](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/49159323784) completed SUCCESS, 16 successful jobs, one planned duplicate PostgreSQL matrix skip, zero failures. Original [diagnostic job 151224295002](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/49159323784/job/151224295002) reports Passed, total 14 queue, 20 runtime, 7 shared resource cases, 62 baseline and 54 qualification reports verified. Artifact 16695182808, 922298 bytes, upload digest bd12cf0ef363efd7b3efe4465838aab2bf2b504dc4c4b25cfdd052cf1157facf. Linux producer 151224295145, Windows replay 151228338309, PostgreSQL consumers 151228338345 SUCCESS; package artifact 16695706941 (1180471 bytes), Windows reports 16695538763 (68463 bytes), PostgreSQL results 16696031032 (6063 bytes) unexpired at verification. Original log and metadata verified, not independent ZIP rehash. ACCEPT SPX-03A. No demonstrated integration gap requiring new public API or adapter. The example uses client-local operations and does not guarantee remote completion. GO for SPX-04; weighted promotion still HOLD.

## 15. SPX-04A — focused runtime cost attribution

Latest accepted diagnostic log cheap source/published median allocated bytes 13521136/13425144 for 10000 completed items (1352.11/1342.51 bytes per item, whole invocation). Median throughput 307716.925/312975.331 and median p99 459.870/455.113 us. Within-round source/published allocation ratio median 1.01011 (range 1.00403–1.01393), throughput 0.99570 (0.95392–1.00121), p99 1.02279 (1.00697–1.06852). Shared host screening only; not a controlled regression finding. Do not mix ratios of group medians and median of paired ratios. Earlier run's cheap throughput differs materially, reinforcing the need for same-host paired comparison.

Source audit: TypedPipelineStage creates a new immutable typed envelope for each successful stage; normalizer can return existing envelope when correlation already matches; default ProcessingEnvelope.Create assigns a new GUID string per item whereas explicit correlation overload does not. StageExecutor already has a synchronous default fast path; SinkExecutor serializes physical sink writes; LineageTrail already uses shared immutable-prefix storage with amortized append; metrics recorder caches the tag. These are concrete candidate cost boundaries, not measured hot spots. Do not pool published envelopes, change correlation or lineage semantics, remove metrics or rewrite async state machines on source inspection alone.

Implement one focused report, reusing RuntimeIoAllocationBenchmarks with an internal opt-in explicit correlation source (historical benchmark default remains unchanged). The primary full-run cohort is par1-explicit, one stage/four workers/synchronous transformer/serialized sink/lineage off/no observers, integer payload. Controls: sequential 1/4/16 stages, parallel four stages, async transform, output-only, inline observer, sequential default versus explicit source correlation. Distinct from the earlier Item-record SPX-01 workload; do not compare absolute numbers as if identical. Each of nine cohorts has three warmups and three measured repetitions, alternating order across rounds; capture whole-invocation process allocations, elapsed, p99, including per-ID latency arrays and lifetime setup/disposal. Verify the existing benchmark count/checksum/terminal state and observer counts and all per-ID latency slots (positive finite values, together with exact completed count). No new production paths. No BDN/dependency updates. No speed claim from instrumented shared-runner timing.

Five synchronous microprobes (default/explicit envelope creation, actual internal TypedPipelineStage with Off/Full lineage from same prebuilt input, actual SmartPipeMetricsRecorder.RecordProcessed). Warm three and measure three 10000-operation loops per probe. Current-thread allocated bytes only, require synchronous ValueTask completion and unchanged thread, validate checksum and typed stage identity/metadata/lineage or metric accounting. Do not add these costs as though they partition a full pipeline, infer sampled allocation stack attribution, or subtract independent probes as exact causal effects. They are direct component measurements, not a sampling profiler. CI verifies 15 microprobe rows and 27 runtime rows, configuration, numerical validity and actual Core/benchmark DLL SHA256; preserve all 41 specialized tests and 116 prior reports. Archive raw rows, log medians. No automatic perf acceptance; source-only diagnostics.

Local reproduction from pinned SDK and clean exact checkout:
```bash
dotnet restore benchmarks/SmartPipe.Benchmarks/SmartPipe.Benchmarks.csproj --locked-mode
dotnet build benchmarks/SmartPipe.Benchmarks/SmartPipe.Benchmarks.csproj -c Release --no-restore -warnaserror
dotnet benchmarks/SmartPipe.Benchmarks/bin/Release/net10.0/SmartPipe.Benchmarks.dll --spx-runtime-cost artifacts/spx-runtime-cost.json
```

Next decision: use measured component and matched cohort costs to select one behavior-preserving optimization; if no sufficiently large avoidable cost, STOP rather than broaden experiments. SPX-04 production change requires same workload, baseline/candidate builds, controlled-host paired evidence, relevant regression controls and exact-head CI. Original >=15% allocation or >=10% throughput target and no credible >5% regression remain unchanged. No controlled host available in this preparation; no claims of runtime optimization or new C# measurement before CI.

## 16. SPX-04A diagnostic acceptance — 2026-12-14

Exact head 37085ddc7d0468d56b13368edc720a1d43a347c5, [CI 49197026057](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/49197026057) completed SUCCESS: 16 successful jobs, one planned duplicate PostgreSQL matrix skip, zero failures. Original [diagnostic job 151345393771](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/49197026057/job/151345393771) reports three specialized test invocations Passed; 62 baseline, 54 qualification, 15 microprobe and 27 runtime cost rows verified. Diagnostic artifact 16710957910, 928071 bytes, upload digest 62dcdab92681ae906bb49d3be20ca15e95e6056043a99a8dcfc853e6e3ee3f9e; metadata/log verified, not independent ZIP rehash. Linux producer 151345393882, Windows replay 151349148839, PostgreSQL consumer 151349148981 SUCCESS.

| Probe | Median B/op |
| --- | ---: |
| source-default | 168 |
| source-explicit | 80 |
| stage-lineage-off | 80 |
| stage-lineage-full | 296 |
| record-processed | 0 |

| Cohort | Median B/item | Median items/s | Median p99 us |
| --- | ---: | ---: | ---: |
| seq1-explicit | 209.96 | 1362732.01 | 1.15 |
| seq4-explicit | 450.41 | 631851.64 | 2.09 |
| seq16-explicit | 1412.17 | 192706.45 | 6.58 |
| par1-explicit | 1307.48 | 332907.21 | 3656.36 |
| par4-explicit | 1542.37 | 335115.03 | 3478.12 |
| par1-async | 2745.96 | 247930.40 | 4403.50 |
| seq1-output | 298.36 | 528164.36 | 90.85 |
| seq1-observer | 442.06 | 597346.59 | 2.07 |
| seq1-default | 377.96 | 542055.37 | 1.49 |

ACCEPT SPX-04A diagnostic evidence, not performance promotion. The parallel cohort allocates 1097.52 B/item more than sequential under these measurement conditions. This is not a causal partition: queueing, different scheduling, sink gate contention, normalization and async machinery are candidate boundaries; p99 includes queue wait. The measured gap warrants focused stack attribution before changing runtime. StageExecutor already has a synchronous default fast path; PipelineResult is already a readonly record struct. No evidence that removing a gate or pooling envelope instances is safe or useful.

## 17. SPX-04B.1 — focused allocation and sampled-thread profiling

Reuse the two exact SPX-04A cohorts (1 stage, explicit source correlation, synchronous transform, serialized sink, lineage Off, no observers; concurrency 1 versus 4). Run three warmups plus 64 verified 10000-item invocations per process by default, with the same per-ID latency slots and run correctness checks. Measurement event markers delimit the repeated invocation interval; startup, JIT, per-run setup, validation and latency arrays remain visible in trace and must not be misattributed to production. No change to historical benchmarks or production.

Use pinned diagnostic-only dotnet-trace 10.0.750501, official NuGet source, separate gc-verbose and dotnet-sampled-thread-time,dotnet-common profiles. The latter is sampled thread time, not exact CPU time; allocation ticks are sampled, not total allocation accounting. Collect four raw nettrace files in fresh processes, corresponding child JSON with exact cohort, counts, hashes, environment and elapsed diagnostic interval, trace hashes, tool version, dotnet info and inclusive/exclusive topN for sampled-thread traces. The Python verifier rejects mislabeled and incomplete child reports; positive and eight negative mutations. Raw allocation-stack review and phase filtering are manual, not claimed by a nonempty trace. No quantitative speed gate on profiled workloads. Existing 41 specialized tests, 116 baseline/qualification reports, 42 cost rows and all release-boundary checks remain required.

Local reproduction after locked Release build (PowerShell; fresh output directory):
```powershell
dotnet tool install dotnet-trace --tool-path .spx-tools --version 10.0.750501 --source https://api.nuget.org/v3/index.json
python benchmarks/SmartPipe.Benchmarks/run-spx-runtime-profile.py --trace-tool .spx-tools/dotnet-trace.exe --dll benchmarks/SmartPipe.Benchmarks/bin/Release/net10.0/SmartPipe.Benchmarks.dll --output artifacts/spx-runtime-profile-local
```
Use an ignored or external tool directory; do not commit tools or traces. Linux tool path has no .exe suffix. Inspect nettrace with a compatible EventPipe viewer (e.g. PerfView on Windows), verify measurement markers, sampled allocations and dropped-event indications before drawing conclusions. If traces do not resolve a sufficiently large avoidable cost, HOLD or STOP, not a speculative runtime rewrite. SPX-04B.2 may implement one targeted equivalent change only after stack evidence and predeclared paired unprofiled benchmark; retain >=15% allocation or >=10% throughput target and no credible >5% regression. Weighted public API remains HOLD.

## 18. SPX-04B.1 diagnostic evidence review — 2026-12-14

Exact head 355c6e23d8aafaca20d3d54a5c054a05dcb24ac7, [CI 49355883976](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/49355883976), [diagnostic job 151889596890](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/49355883976/job/151889596890) SUCCESS. At initial preparation time Windows package replay was outstanding. Full workflow subsequently completed SUCCESS: 16 successful jobs, one planned duplicate PostgreSQL matrix skip, zero failures; Windows replay 151896925125 SUCCESS. ACCEPT SPX-04B.1 diagnostic evidence (not performance promotion). Original artifact 16791539724 independently downloaded, ZIP CRC checked, SHA256 4fe93b8297db945fb1dd4df6ab3cad79f10c46730363a7cd5d1aa02dea9ecdfb matched GitHub digest. All four raw trace sizes, trace hashes and child-report hashes matched manifest. Four reports each verify 640000 items; same Core and benchmark DLL hashes. Original 62 baseline, 54 qualification, 15 microprobe and 27 runtime rows verified by CI. Sequential 209.96 B/item and 1248423.86 items/s; parallel 1295.45 B/item and 431484.57 items/s. Allocation gap reproduces (1085.49 B/item), throughput varies across hosted runners.

Original sampled-thread topN includes parallel Task.RunContinuations 22.54% inclusive, SemaphoreSlim.WaitUntilCountOrTimeoutAsync 22.02%, AsyncMethodBuilderCore.Start 16.98%, StageExecutor.ExecuteDefaultAsync 3.46%. These are overlapping whole-trace thread-time samples including blocked and idle threads, not CPU utilization, allocation attribution or a proof that a particular gate is removable. Raw allocation traces contain marker metadata, but marker-event decoding, sampled allocation stacks and event loss remain to be verified. No production modification justified yet.

## 19. SPX-04B.1b — marker-filtered allocation stack attribution

Use the existing locked transitive BenchmarkDotNet dependency Microsoft.Diagnostics.Tracing.TraceEvent 3.1.21; no package or lock-file changes. Add an offline benchmark CLI that converts raw EventPipe to temporary ETLX, verifies exactly one ordered start/end marker pair from the same PID, collects GCAllocationTick events only in that process and interval [start,end), retains complete leaf-to-root stacks and sampled object type, groups and sums interval weights, records out-of-window and foreign ticks, missing stacks and reader-reported event loss. Fail on missing marker pair, no usable stacks, nonpositive weights, reported lost events, changed raw input or preexisting report. Zero reader-reported event loss is not proof of no lost events. Unknown symbols and missing stack weight remain visible; GCAllocationTick weights estimate allocation intervals, not exact per-object bytes or a causal partition. Python verifier recomputes raw/child hashes, checks group uniqueness and arithmetic, prints overlapping stack signals (semaphore, sink, worker, producer, state-machine box, envelope, benchmark) and preserves top groups. No automatic perf acceptance; manual attribution review required.

Reproduce on fresh diagnostic profiles or replay independently verified original ZIP after extraction (do not overwrite existing reports):
```bash
dll=benchmarks/SmartPipe.Benchmarks/bin/Release/net10.0/SmartPipe.Benchmarks.dll
root=artifacts/spx-baseline/runtime-profile
for cohort in seq1-explicit par1-explicit; do
  dotnet "$dll" --spx-allocation-stacks "$root/$cohort-allocations.nettrace" "$root/$cohort-allocations-stacks.json"
done
python benchmarks/SmartPipe.Benchmarks/verify-spx-allocation-stacks.py --profile-dir "$root"
```

The CI analyzes newly collected traces, not a dependency on an expiring older artifact. Original artifact can be replayed with the same CLI separately. Acceptance requires exact-head CI and actual decoded stack evidence, including manual review of missing/unknown stacks and signal overlap. If insufficient, HOLD or STOP. SPX-04B.2 remains gated on a specific avoidable cost and a predeclared paired unprofiled benchmark; same performance targets and semantic gates. No production edits or public API promotion.

## 20. SPX-04B.1b symbol-quality correction

Source review against locked TraceEvent v3.1.21 shows TraceCodeAddress.FullMethodName returns an empty string for invalid MethodIndex, not only null. Normalize null, empty or whitespace names to the explicit (unknown) frame; preserve the frame position. Keep the verifier's nonempty-frame invariant, report unknown-frame and fully unresolved stack weights separately from missing stacks, reject an interval with no symbol-resolved stacks. Add a mixed-symbol positive fixture and two negative mutations (all stacks unresolved, malformed empty frame). No change to measured cohorts, production code, dependencies or performance gates. The original 5c9c4e3 analyzer was activated after predecessor acceptance; this correction is staged while its exact-head CI 49392695536 runs. It is a same-slice diagnostic correction, not authorization to optimize runtime.

## 21. SPX-04B.1b original evidence and provisional SPX-04B.2a protocol — 2026-12-15

Original exact-head 5c9c4e3ee38a263dc1660b3a32dcb3c51daa23dd [CI 49392695536](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/49392695536) SUCCESS, 16 successful jobs, one planned skip; diagnostic job 152020999415, Windows replay 152031015182. Original artifact 16808833381 independently downloaded: 3127850 bytes, SHA256 a6492bb2b9e6c03798e3264d865de022f76dabb883a85a836da9bb0ee9e0ba30, all 150 ZIP entries CRC verified, four trace and child hashes and sizes verified. Raw allocation groups recomputed: seq1 1240 ticks / 134641688 interval bytes / 38 groups; par1 7674 ticks / 820514928 interval bytes / 175 groups. Both no missing stacks, no empty/unknown frames observed, reader reported zero lost events. Unprofiled 209.96 vs 1300.70 B/item. Parallel sampled object type interval weights: ProcessEnvelopeAsync state-machine box 27.68%, ProcessEnvelopeWithAdaptiveAdmissionAsync box 16.13%, SinkExecutor.WriteAsync box 11.26%, SemaphoreSlim wait box 10.13%, CancellationPromise 7.99%, TaskNode 5.74%, envelope 10.47%. These are sample-weight estimates, not exact allocation bytes. The sink/semaphore inclusive signal is 88.32% and overlaps other signals. No conclusion that the gate is unnecessary.

Correction 124ab997b27fd686157487b480f3126070971dd2 activated by exact-base fast-forward after original CI success. Corrected CI 49448885484 in progress at preparation. Do not activate production candidate before corrected CI and review. Provisional candidate: eliminate non-adaptive projection wrapper by letting internal PipelineWorker consume the existing processing outcome directly. Keep the adaptive acquisition, failure recording, lease lifetime, stop handling, weighted queue, sink serialization, cancellation and ownership unchanged. Audit all worker construction sites and tests before implementation; do not introduce a second executor. The projected 16.13% sampled weight is close to the 15% gate; no assumed win. One candidate only; do not combine with sink gate, stage iteration, pooling or correlation changes.

Predeclare unprofiled paired screening using existing unchanged SpxRuntimeCostReport workload, nine cohorts, three warmups and three measured invocations per process. Seven alternating AB/BA process pairs minimum, separate clean worktrees with exact HEADs and locked Release builds, identical benchmark sources and build inputs checked, distinct Core binary hashes, runtime environment checked, report hashes archived. Primary par1-explicit; all other eight cohorts are controls. Candidate/baseline median of paired medians: primary B/item <=0.85 or throughput >=1.10; all nine cohort median ratios B/item and p99 <=1.05, throughput >=0.95. Breach or insufficient improvement HOLD, pass is REVIEW_REQUIRED only. Retain raw ratios (min/max, all rounds) and review noise, host isolation and correctness; median alone does not establish confidence. No traced timing, no automatic promotion. Host label is operator declaration, not proof of isolation. Build provenance relies on clean worktrees and operator locked build, not binary reproducibility attestation. Local dedicated host recommended; hosted screening separately labeled. Same harness may be used for A/A by a future separately declared protocol, not this distinct-Core runner.

Run the new runner after building both worktrees using pinned SDK and locked dependencies:
```bash
python benchmarks/SmartPipe.Benchmarks/run-spx-runtime-ab.py --baseline-root /path/to/baseline --candidate-root /path/to/candidate --baseline-head FULL_BASE_SHA --candidate-head FULL_CANDIDATE_SHA --host-label dedicated-local --output /outside/worktrees/spx-runtime-ab
```
Positive benefit, no-benefit, regression and five negative fixtures added. No production change or controlled-host result in this slice.

## 22. SPX-04B.2a protocol CI recovery — 2026-12-15

Corrected analyzer 124ab997b27fd686157487b480f3126070971dd2, CI 49448885484 SUCCESS (16 successful jobs, one planned skip). Original diagnostic job 152217127141 reported 1243 sequential and 7688 parallel allocation ticks; one parallel missing stack (0.0127285% interval weight), zero unknown frames and both reports verified. SPX-04B.1b diagnostic ACCEPT, not performance promotion.

Protocol commit 625090e8ad54c840d501d71466cac8ba99f6d13e, CI 49512745136 FAILURE. Original diagnostic job 152431535429 SUCCESS: paired screening positive benefit, no-benefit, regression and five negative fixtures passed; both allocation-stack reports verified. Unprofiled sequential 209.96 B/item and parallel 1296.62 B/item. Original producer job 152431535516 passed locked restore, formatting, build, correctness/concurrency/stress, integrations, package checks and vulnerability scan, but failed Docs link check: exactly one HTTP 404 in 404 checked inputs, historical manual run 47990024853 in docs/maintainers/2.3.0/CURRENT_STATE.md. Direct GitHub API GET for that run also returned 404 on 2026-12-15. Windows replay and PostgreSQL consumers were skipped downstream. Do not classify the full run as accepted. Preserve the historical run ID and recorded result as text with availability qualification and retain the existing relative candidate-validation link. Do not modify stable gates, allowlists, retry policy, package versions or production code. This correction is confined to the experimental branch; main remains unchanged.

Candidate 1c3764a17884bb2fa7640a45acbafd69a0199a28 remains unactivated. Rebase its isolated change onto the corrected protocol, pin the corrected baseline for hosted A/B and keep NuGet cache outside both clean worktrees (the repository does not ignore .nuget/). Retain strict git cleanliness and the original seven-pair thresholds. Require full corrected protocol CI SUCCESS before candidate activation.

## 23. SPX-04B.2b rebase and clean-worktree correction — 2026-12-15

Re-stage the same runtime candidate from 1c3764a17884bb2fa7640a45acbafd69a0199a28 on corrected protocol eb0278393c6631f032a7f5adc6a6a41e6268bfdf. Preserve all three production files and six regression cases byte-for-byte; no additional runtime optimization. Original candidate was not activated. The corrected protocol is the exact baseline for paired screening. Its production sources, benchmark workload, SDK, package graph and lock files are unchanged from 625090e8ad54c840d501d71466cac8ba99f6d13e.

In the experimental diagnostic job set NUGET_PACKAGES via GITHUB_ENV before setup-dotnet to an external RUNNER_TEMP directory. The old workspace .nuget/packages location is not covered by repository .gitignore and could violate the runner's strict cleanliness gate. Both source builds use the same external cache and locked dependencies; the published comparator retains its independent cache. Do not ignore arbitrary dirty files or relax the clean-worktree oracle. Keep separate builds, exact HEAD/hash checks, seven alternating process pairs and all original benefit/regression thresholds. The original candidate source and tests remain uncompiled on this HEAD. Do not activate until corrected protocol's full CI succeeds.

## 24. SPX-04B.2c hosted evidence decision and dedicated-host protocol — 2026-12-17

Baseline eb0278393c6631f032a7f5adc6a6a41e6268bfdf, CI 49571853460 SUCCESS, 16 successful jobs and one planned skip. Candidate 584bd7613265d654466400f64639f1d427975c62, CI 49711070850 SUCCESS, 16 successful jobs and one planned skip, diagnostic job 153131536825, Windows replay 153136132252. Correctness PASS, hosted performance HOLD. Original artifact 16959796733: 2564462 bytes, SHA256 f10d9daeb617e1ffe70fe0787e9791d9537426123a94f61cd525d12935049964. Independent local Python replay verified CRC all 180 entries, all 14 report hashes, 378 runtime rows, 210 micro rows and all 189 paired ratios; four trace/child hashes, two stack report hashes, allocation group sums. Baseline artifact 16896231406 SHA256 87f97c1f0687dd852c57d7ef6b332553956f5e6bb2c436d278ae91b30ce987f0 independently verified. Original profile parallel 7704 ticks / 823371856 interval bytes; candidate 6473 ticks / 692332616 interval bytes, one missing stack, zero reader-reported loss. Adaptive projection box sampled type absent in candidate; baseline 16.152% weight. Profiled interval weight is not exact allocated bytes. Candidate separate unprofiled par1 1082.78 B/item.

Median paired ratios (allocation, throughput, p99): par1-explicit 0.8418316396192799, 1.0477053028482708, 0.7856207173223779. Allocation target achieved in all seven pairs (ratio range 0.828185464185736..0.8444189161426132). seq1-explicit 1.0, 0.8534772527097226, 1.0630252100840336; both timing guards breached. Sequential allocation unchanged does not prove timing equivalence: moved outcome type and resulting JIT/code layout could matter, as could hosted noise. seq1-output pair 0 p99 ratio 261.76 (4.026 to 1053.853 us), retained, no post-hoc outlier deletion. No additional runtime change or promotion. Do not select a favorable rerun to erase original HOLD.

Next qualification: freeze the exact original baseline and candidate HEADs above. On a dedicated quiet host with pinned global.json SDK, locked Release builds and external NuGet cache, record CPU/OS, power configuration, runtime environment and any background load; no debugger, profiler, concurrent builds or workload. Predeclare eleven A/A pairs on the same baseline binary, then eleven A/B pairs using the original baseline and candidate clean worktrees, alternating role order within each phase; retain all reports, no automatic retries, no dropping pairs, identical existing nine cohorts and thresholds. Run using the updated runner from a separate tools checkout (or this commit), not a changed benchmark worktree. A/A symmetric median band [0.95,1.05] on all 27 metrics is a conservative host calibration screen; any breach means HOLD, even if A/B passes. A/A within band does not prove low variance or absence of bias: inspect full ratios, extremes, timing guards, and original hosted anomaly. A/A is not an excuse to widen A/B gates. If dedicated A/B still breaches guards or measurements are inconclusive, HOLD; investigate sequential JIT/codegen or STOP, no second optimization. If both screens pass, manual review of all evidence and prior hosted failure is still required. Separate host run is not yet executed.

Example (PowerShell; set paths to existing clean, locked Release-built worktrees; outputs outside them):
```powershell
$base = "eb0278393c6631f032a7f5adc6a6a41e6268bfdf"
$cand = "584bd7613265d654466400f64639f1d427975c62"
# $runner = absolute path to the updated run-spx-runtime-ab.py
# $baselineRoot and $candidateRoot = exact clean worktree directories
# $outputRoot = fresh directory outside both worktrees
python $runner --aa --baseline-root $baselineRoot --candidate-root $baselineRoot --baseline-head $base --candidate-head $base --host-label dedicated-local-aa --pairs 11 --output "$outputRoot/aa"
python $runner --baseline-root $baselineRoot --candidate-root $candidateRoot --baseline-head $base --candidate-head $cand --host-label dedicated-local-ab --pairs 11 --output "$outputRoot/ab"
```

Add explicit same-root/same-HEAD/same-binary A/A mode, symmetric noise summaries and three synthetic fixtures. A/B benefit and regression logic remains byte-identical. Add offline ZIP replay tool that verifies exact artifact digest, HEADs, pair/report coverage, binary hashes, environment and the complete summary from raw JSON; compatible with original summary without mode. CI adds replay of its freshly generated A/B output as an independent report-integrity check. Future hosted runs are diagnostics only and cannot replace original HOLD. No production files or package graph changes.

## 25. SPX-04B.2c second hosted screen and dedicated launcher — 2026-12-17

Evidence-only successor 9903fd1e8b854283a8c34d1458e8cdfb8a45f072, CI 50081134597 diagnostic job 154402018773 SUCCESS. Full CI still running at preparation. Original artifact 17129592155, 2890668 bytes, SHA256 d4e4c7ba1b14b8a3a4ce4dae685cbb4e2edba1065c5ca216a10588567f1792ed, 181 ZIP entries, CRC verified. Both original hosted ZIPs replayed locally from raw JSON: 28 report hashes, 756 runtime rows, 420 micro rows, 378 paired ratios; new replay.json matches all 189 new ratios and verdict. Four raw trace/child hashes and both stack report hashes per ZIP verified, group totals recomputed. New parallel profile 6451 ticks / 689908016 interval bytes, no missing stacks and no sampled adaptive projection box. New hosted candidate is a different diagnostic HEAD with unchanged production sources; not a substitute for exact frozen dedicated A/B.

New paired median ratios: par1-explicit allocations 0.8383852003500754, throughput 1.1770255370607483, p99 0.6759959787897802. All seven allocation ratios <=0.85 (range 0.8358095732293047..0.8497958634331616); both hosted screens meet the primary allocation target in all fourteen pairs. seq1-explicit throughput 0.9414639138332438, p99 1.029233870967742; throughput guard breached again. The new result is HOLD; do not combine or replace the original HOLD with the new run. Repeated sequential timing concern motivates dedicated-host evidence, not a change to thresholds.

Add run-spx-dedicated-qualification.py as a cross-platform launcher, no runtime changes. It creates fresh detached worktrees of the original baseline and candidate, pins SDK 10.0.404 and existing oracle sources from 9903fd1e8b854283a8c34d1458e8cdfb8a45f072, restores locked packages into an external cache, builds Release with warnings as errors, shuts down build servers, captures operator declaration and host metadata, runs the fixed eleven A/A then eleven A/B pairs without retries, checks binary identities across phases, replays both phase ZIPs, and preserves raw logs and a single evidence bundle plus SHA256. A/A HOLD does not suppress the planned A/B; combined decision remains HOLD. Operator declaration and host metadata are not proof of isolation. Any command failure stops the sequence and preserves partial files; do not rerun selectively. No automatic promotion.

Example on Windows (Python 3.11+, Git, pinned SDK installed; existing clone must contain all frozen commits; close other workloads):
```powershell
python benchmarks/SmartPipe.Benchmarks/run-spx-dedicated-qualification.py --repo . --output C:/SPX-Lab/qualification-01 --host-note "CPU and power mode: RECORD; background workload: RECORD; dedicated quiet host: RECORD"
```
Replace the declaration with actual conditions. Output must be a new directory outside the clone. Return spx-dedicated-evidence.zip and spx-dedicated-evidence.sha256 for independent replay; keep worktrees and logs. A local digest is transport integrity, not independent provenance. The launcher is staged pending predecessor CI and has not run on the dedicated host. New self-tests cover combined decision, invalid phases and archive/no-overwrite behavior.

## 26. CURRENT_STATE

Stable main base: 10f86e3b79479b96e381ab29b8ec10346ac64fbd.
Current milestone: SPX-26 R2 practical implementation.
Last accepted slice: SPX-04B.2a, eb0278393c6631f032a7f5adc6a6a41e6268bfdf, CI 49571853460 SUCCESS.
Current slice: SPX-04B.2c dedicated qualification launcher staged.
Open PR: no experimental PR created.
Last CI: 50081134597 diagnostic SUCCESS, full workflow in progress at preparation.
Acceptance: candidate correctness PASS; allocation benefit reproduced; both hosted performance screens HOLD; dedicated host evidence missing; weighted public API HOLD.
Known blockers: repeated sequential throughput guard breach, full infrastructure CI, dedicated-host A/A and A/B, manual qualification.
Next allowed action: review full CI; activate launcher-only successor after SUCCESS; run frozen dedicated-host phases and audit bundle, or HOLD/STOP. No second runtime optimization.
Last updated from repository: 2026-12-17.
