# SP231-01 contract audit

Reviewed 2026-12-13 against tag `v2.3.0`. [R](../../runtime-contracts.md)
denotes the normative Runtime Contracts section named in a row. File stems
refer to the package under `src` and its matching test project under `tests`.
Core execution files live in `Runtime/Execution` unless noted. [H](evidence.md)
is the hosted 2.3.0 package evidence. L is the local Release suite described
in [CURRENT_STATE](CURRENT_STATE.md). H establishes package and host coverage,
not execution of individual unit tests. PASS is scoped to the listed behavior.

| ID | Owner | Normative source and obligation | Implementation at tag | Existing coverage | Remaining risk | Evidence | Decision |
|---|---|---|---|---|---|---|---|
| C01 | Core definitions | R Canonical Definition Foundations, isolate compiled options | Runtime/Definitions/PipelineRuntimeOptionsSnapshot.cs Create, lines 21–42 and nested snapshots | PipelineDefinitionImmutabilityTests, PipelineDefinitionConcurrencyTests | User factories may capture mutable state outside the snapshot | PASS L | NO CHANGE |
| C02 | Core activation | R Definition Activation Ownership, unwind initialized and partially initialized components in reverse order | Runtime/Activation/PipelineActivator.cs ActivateAsync, PipelineActivationLedger.cs CompleteCleanupAsync | PipelineActivationRollbackTests including SinkInitializeFailure and RollbackDisposeFailures, PipelineActivationCancellationTests | External factory side effects before returning a lease | PASS L | NO CHANGE |
| C03 | Core lifetime | R Lifecycle, dispose owned components once after use | PipelineComponentLifetimeManager.cs DisposeCoreAsync and DisposeDeferredStagesAsync, TypedPipelineRuntime.cs DisposeCoreAsync | PipelineComponentLifetimeManagerTests, PipelineRunDisposeConcurrencyTests, TypedPipelineOwnershipRegressionTests | Uncooperative user code can outlive a wait | PASS L | NO CHANGE |
| C04 | Core termination | R Lifecycle, fault before abort before cancellation before completion | TypedPipelineRuntime.cs DetermineTerminalOutcome 1188–1237 and CompletePublicRun, PipelineLifecycleController.cs | PipelineLifecycleControllerTests, TypedPipelineDrainTests, TypedPipelineOwnershipRegressionTests.EnumeratorCleanup_AfterCancellation_FaultsWithBothCauses | Precedence applies to errors delivered to the arbiter. See C10 for earlier error loss | PASS L | NO CHANGE |
| C05 | Core workers | R Lifecycle, join independent workers and preserve the producer error | PipelineProcessingSupervisor.cs ReportWorkerFailure and JoinAsync 46–78, TypedPipelineRuntime.cs worker launch around 1482 | PipelineProcessingSupervisorTests.ProducerPrimary_IsPreservedAndAllIndependentWorkersAreJoined and Join_FiltersOnlyRequestedWorkerTokenCancellation | No latency guarantee for a blocked user delegate | PASS L | NO CHANGE |
| C06 | Core retry | R Failure Handling, refund an unused reservation and commit at attempt start | RunRetryBudget.cs TryReserve and Complete, StageAttemptAdmission.cs MarkExecutionStarted and Dispose | RetryReservationOwnershipTests covering cancellation, breaker rejection, deadline and pre-start faults, RunRetryBudgetTests | Combined contention with late attempts belongs to F07 | PASS L | NO CHANGE |
| C07 | Core timeouts | R Lifecycle, late work retains admission until observation | TypedPipelineRuntime.cs HandleTimedOutStageExecutionAsync and RegisterLateStageAttempt, LateStageAttemptRegistry.cs | LateAttemptAdmissionOwnershipTests, TypedPipelineTimedOwnershipRegressionTests, LateStageAttemptRegistryTests | A nonterminating stage can retain capacity | PASS L | NO CHANGE |
| C08 | Core breaker | R Circuit breaker sampling, one vote and release per admitted probe | CircuitBreaker.cs AcquirePermit and permit disposal, CircuitBreakerSamplingWindow.cs | CircuitBreakerPermitTests.ConcurrentOutcomeAndDispose_RecordsAtMostOneVoteAndReleasesCapacity, CircuitBreakerSamplingOracleTests | Scheduling fairness is outside the permit contract | PASS L | NO CHANGE |
| C09 | Core channels | R Channels, bounded wait, cancellation and drop accounting | PipelineProducer.cs, PipelineOutputEmitter.cs, TypedPipelineRuntime.cs 1605–1610 and WriteTerminalAsync | RuntimeOptionsPassTests input/output drop and bounded output stress, TypedPipelineOwnershipRegressionTests.ProducerFault_UnblocksBoundedOutputWithoutConsumer | Combined pressure during shutdown lacks a single qualification trace, F07 | PASS L | NO CHANGE |
| C10 | Core sink | R Failure Handling and Output and observer allocation gates, propagate write failure and publish success only after write | TypedPipelineRuntime.cs ProcessEnvelopeAsync 1605–1610, SinkExecutor.cs WriteAsync catch, failure event before rethrow | ModernPipelineRuntimeTests single failures, IntegrationReviewRegressionTests.SinkFailure_WithFullReliableQueue_StopsCallbackBeforeFailureNotification | A critical inline failure observer replaces the sink error. External effects may already exist | FAIL F01 RED | FIX |
| C11 | Json input | [JSON README](../../../src/SmartPipe.Extensions.Json/README.md), distinguish framed lines and unframed JSON, enforce limits | Selectors/JsonFileSource.cs ReadEnvelopesAsync and ReadFramedRecordsAsync 147–260, JsonStreamProbe.cs ProbeAsync | JsonStreamProbeTests, JsonUnframedInputLimitStreamTests, JsonFileRoundTripTests | Independent CSV and HTTP formats need their own fixtures if changed | PASS L, H | NO CHANGE |
| C12 | DependencyInjection run factory | [Run Scope And Lifetime](../../dependency-injection.md), one accepted start per scope, inner disposal before scope | SmartPipeRunFactory.cs 40–87 and ScopedPipelineRunLifetime 147–297 | FactoryScopeTests, ScopedPipelineRunLifetimeTests | External providers control their own disposal failures | PASS L, H | NO CHANGE |
| C13 | Hosting orchestrator | [Hosting](../../hosting.md), reverse shutdown including startup overlap | Internal/SmartPipeHostedOrchestrator.cs StopAsync 113 and stop loop around 393 | SmartPipeHostedOrchestratorStopTests, GenericHostIntegrationTests | F07 needs contended shutdown with active observers | PASS L, H | NO CHANGE |
| C14 | HealthChecks readiness | [Health checks](../../health-checks.md), distinguish active, stale and terminal observations | Evaluation/SmartPipeReadinessPolicy.cs Evaluate and run requirement selection, SmartPipePipelineHealthChecks.cs | HealthChecksInvariantTests, HealthChecksRiskMatrixTests, RuntimeObservationConcurrencyTests in DI | No claim of atomic sampling across separate pipelines | PASS L, H | NO CHANGE |
| C15 | Core tracing and Logging | [Observability](../../observability.md) and [Logging](../../logging.md), omit raw descriptions and default payloads | TypedPipelineRuntime.cs SetStatus 208, 235 and 1157, LoggerSink.cs WriteAsync | SmartPipeActivityTests, SmartPipeTracingSdkIntegrationTests, LoggerSinkContractTests | User formatters and exporters control their own fields | PASS L, H | NO CHANGE |
| C16 | Package validation | [Versioning](../../../VERSIONING.md), previous stable APIs plus independent legacy identities | eng/SmartPipe.Package.props PackageValidationBaselineVersion, eng/package-graph.json, eng/package-ownership.json | Package Validation, verify-package-ownership and mixed consumers in [2.3.0 validation](../2.3.0/release-acceptance.md) | No blanket guarantee for arbitrary version mixtures | PASS H and local pack | NO CHANGE |
| C17 | Release engineering | [Versioning](../../../VERSIONING.md) Release procedure, immutable producer and signed publication | .github/workflows/publish-nuget.yml validation, publish and github-release, eng/compare-nuget-package-payload.ps1 | Hosted run, workflow_contract_tests.py, 42 asset checks and 20 payload comparisons | Actions expiration required independent preservation, F02 | GAP at tag, PASS for archived 2.3.0 | DOCS |

## Findings and change gate

- **F01 — FAIL, FIX next.** To reproduce on the pre-fix commit `e29347e`, apply `git apply docs/maintainers/2.3.1/F01.patch`.
  Run `dotnet test --project tests/SmartPipe.Core.Tests -c Release -- --filter-method '*SinkFault_RemainsPrimary_WhenFailureObserverThrows'`.
  The isolated run built cleanly and failed 1/1 with exit 2. Expected
  `sink boom`, actual `secondary observer failure`. The observer throws only
  on SinkWriteFailedEvent. The awaited notification can throw before the
  original rethrow. The passing full-queue test uses a recording observer.
  Keep the sink exception first, retain the secondary failure and test no
  second write or success emission before accepting a fix. Reverse the probe
  with `git apply -R docs/maintainers/2.3.1/F01.patch` after reproduction.
- **F02 — GAP, DOCS and tooling delivered in SP231-00.** Producer archives
  expire separately from the immutable release. See the [retention procedure](evidence.md).
- **F03 — FAIL, DOCS.** HyperLogLogEstimator.Estimate used a single 1.6%
  figure for precision 4–16. With m = 2^p the asymptotic relative standard
  error is approximately 1.04 / sqrt(m), about 1.63% at p = 12. The small
  count branch uses linear counting. No statistical guarantee or algorithm change.
- **F04 — FAIL, DOCS.** CuckooFilter cited NSDI 2025. The paper is
  [Fan et al., CoNEXT 2014](https://www.cs.cmu.edu/~dga/papers/cuckoo-conext2014.pdf), DOI `10.1145/2674005.2674994`.
- **F05 — GAP, DOCS.** DeduplicationFilter.CleanupExpired scans up to 512
  positions per call before lookup. For 513 expired occupied positions and
  no intervening calls, the last can still cause a duplicate hit on the first
  call. Equality at TTL is retained. The XML remarks now distinguish
  eligibility, backlog and capacity eviction. No change to counters or clocks.
- **F06 — PASS for alignment, DEFER upgrades.** Directory.Packages.props
  aligns EF Core, SQLite and the main Microsoft.Extensions packages on
  10.0.12, Npgsql on 10.0.3 and OpenTelemetry on 1.19.1. TimeProvider.Testing
  follows its own 10.7.0 line. Locked restore passed. The lock delta contains
  only SmartPipe project constraints. Review EF provider and SQLite servicing
  together (#189, #190), separately from the SQLite major change (#187).
  Check the full telemetry group including OTLP before #186. No dependency
  defect was reproduced. Do not mix external upgrades into this baseline.
- **F07 — GAP, TEST next.** Existing bounded-channel, reservation, timeout,
  breaker and host tests cover the parts independently. Require a deterministic
  combined run with full input and output queues, a held sink, outstanding
  late attempt, retry reservation and half-open probe during host stop.
  Use barriers and a fake clock. Account for accepted, dropped, completed
  and cancelled work, ensure no extra write, join all workers, release
  leases and dispose the scope once. Run on Linux and Windows before
  claiming combined qualification. No production change without a failing case.

## Follow-up verification

These observations supersede the corresponding baseline decisions above.

- **F01 / C10 — FIX.** The original probe failed with the observer message.
  `SinkExecutor.WriteAsync` now preserves the sink exception first and a
  distinct notification exception second. The integrated
  `SinkFault_RemainsPrimary_WhenFailureObserverThrows` checks both object
  identities, one write, no successful output and a faulted run for one
  and two workers. `SinkFailure_CancelledOrRethrownNotification_PreservesSingleCause`
  covers cancellation and rethrow of the same error.
- **F07 / C03, C05–C10, C12–C13 — TEST.** Hosting's
  `Integration/CombinedShutdownTests.cs` uses five workers and capacity-one
  queues. Item 1 completes. Item 2 holds the sink. Item 3 times out and
  stays detached. Item 4 reserves the only retry token. Item 5 opens the
  breaker and item 6 holds the half-open probe. Item 7 fills the input
  queue. Item 8 cannot enter. Advancing the injected clock through the
  drain timeout cancels the sink and probe. Scope disposal must wait for
  the late attempt. Expected totals are seven accepted, one processed,
  six unfinished at abort, zero drops and no repeated write. Dedicated
  C06–C08 tests still check internal lease counts. The host test checks
  externally visible outcomes and lifetime ordering.
- **F08 / C06, C15 — FAIL → FIX.** The first F07 run reported
  `ItemsRetried = 1` while the retry was still waiting. The XML contract
  in `SmartPipeMetrics.cs` says attempts made. `EmitRetryScheduledAsync`
  incremented the counter before waiting. `StageExecutor` now carries a
  stage-local retry flag through admission to
  `TypedPipelineRuntime.MarkExecutionStarted`. This avoids counting incoming
  envelope attempt numbers. `RetryMetrics_CountOnlyStartedInvocations` covers
  successful retry and callback failure on both execution paths. F07 verifies
  cancellation during backoff.
