# Runtime Contracts

SmartPipe.Core is a typed, in-process, envelope-aware pipeline runtime.

It does not provide durable queues, exactly-once delivery, local-first storage,
distributed orchestration, hidden source replay, or cross-process coordination.

## Execution Model

Runtime flow:

```text
IPipelineSource<TInput>
  -> bounded input channel of ProcessingEnvelope<TInput>
  -> one or more typed workers
  -> StageExecutor
  -> optional IPipelineSink<TOutput>
  -> PipelineOutputEmitter
  -> PipelineRun<TOutput>.Outputs
```

The stage chain inside one envelope is sequential. `MaxConcurrency > 1` permits
multiple envelopes to be processed at the same time. Cross-envelope output order
is not guaranteed.

## Adaptive Admission

Adaptive parallelism is opt-in. It is an admission-control layer for parallel
envelope processing: it changes the active concurrent envelope admission limit,
not the sequential stage chain inside one envelope.

`MaxConcurrency` remains the hard cap. The adaptive limit can move within the
configured min/max bounds based on completion latency and interval failure
ratio. Completion samples are accumulated until `EvaluationInterval` elapses,
then processed and failed counts are snapshotted and reset together. Failure
pressure can reduce concurrency only when the interval processed count reaches
`MinimumFailureSamples` and `failed / processed` is at least
`FailurePressureThreshold`. `AdjustmentCooldown` can block a limit change, but
the evaluated window is still reset and not carried into the next interval.
`EvaluationInterval` values much smaller than `AdjustmentCooldown` can drop
several windows of latency or failure signal between concurrency changes. The
current model is completion-based and does not run a background sampling loop.
Retry attempts remain observable through metrics and events, but they do not
affect adaptive admission decisions.

## Factory And Instance Lifetimes

Instance pipelines use concrete components and are single-use:

```csharp
PipelineBuilder
    .From(source)
    .Transform(stage)
    .To(sink);
```

Factory pipelines are reusable definitions. `FromFactory`, `TransformFactory`,
and `ToFactory` create fresh runtime-owned components per start:

```csharp
PipelineBuilder
    .FromFactory(_ => new Source())
    .TransformFactory(_ => new Stage())
    .ToFactory(_ => new Sink());
```

Factory APIs are strict. `TransformFactory` and `ToFactory` require a pipeline
created with `.FromFactory(...)`; use `.Transform(instance)` and `.To(instance)`
for instance pipelines.

This single-use rule applies to every legacy instance registration and instance
observer, including components that advertise the old `Reusable` or
`SingletonExternal` lifetime. Repeated legacy runs must use an all-factory chain.
The sole internal adapter converts those registrations to generic component
descriptors and calls `StartDeferred`; there is no separate legacy activation or
executor lifecycle. A second/concurrent instance start fails before activation.

Legacy `Run`, `To`, and `ToFactory` remain non-blocking with respect to component
initialization. Startup faults are observed through `Completion`. An unexpected
user `OperationCanceledException` without a requested cancellation is Faulted;
only requested cancellation produces Cancelled or Aborted state.

### Canonical Definition Foundations

The 2.2 canonical model uses exact `PipelineKey` and `PipelineStageKey` values.
They preserve input text, compare ordinally with case sensitivity, and reject an
uninitialized default value at API boundaries. `PipelineActivationContext`
binds one definition key to a non-empty run identifier and optional external
services and time provider; Core owns neither dependency and creates no scope.

New component descriptors keep ownership explicit. `RuntimeOwned` and
`ScopeOwned` are lazy per-run factories and are initialized by Core. Only
`RuntimeOwned` components are disposed by Core. `Borrowed` captures an exact
externally owned instance, defaults to no initialization, is never disposed by
Core, and is reserved for single-use definitions.

Definition options are defensively materialized after validation. If activation
receives an explicit `TimeProvider`, its adapter wins; otherwise an explicitly
configured `PipelineRuntimeOptions.Clock` is preserved; otherwise the system
clock singleton is used. A run must use that one resolved clock throughout.

`PipelineDefinitionBuilder.From` requires an explicit key and retains only typed
component descriptors. Fluent calls branch immutable copied state; `Build()` and
terminal `To()` run the same pure structural validator and never invoke factories.
The resulting generic definition exposes copied read-only stage metadata and a
defensive runtime-options materialization. Compilation repeats validation and is
cached with `LazyThreadSafetyMode.ExecutionAndPublication`; it creates no runtime
resource.

A canonical definition is reusable only when its source, stages, and optional
sink are all per-run descriptors and it contains neither an observer instance nor
dead-letter options. Observer instances and every object retained by
`StageDeadLetterOptions<T>` are borrowed. In particular, Core never disposes the
dead-letter stream, serializer, or redactor, and the definition is single-use even
if a caller believes those objects support concurrent access.

## Channels

Runtime input, output, and buffered observer channels are bounded and created by
typed runtime factories with `AllowSynchronousContinuations = false`.

`PipelineRun<T>.Outputs` is intended for one consumer. It is configured as a
single-reader channel. Users who need fan-out must do it explicitly.

`InputFullMode = Wait` and `OutputFullMode = Wait` apply backpressure. Lossy
bounded modes may drop work and should be used only when that is acceptable to
the caller. Input and output drop callbacks record `smartpipe.items.dropped`
and `smartpipe.output.items.dropped` and emit best-effort `InputDroppedEvent`
or `OutputDroppedEvent`.

Default `OutputPolicy` is `SuppressSuccessWhenSinkAttached`.

This is the safe default for sink-backed pipelines because successful outputs are not written to `PipelineRun<T>.Outputs` unless the caller explicitly opts into `EmitAll`.

Use `EmitAll` only when the caller actively consumes `PipelineRun<T>.Outputs`.

## Lifecycle

`PipelineRunState` transitions:

```text
Created -> Running
Running -> Draining -> Completed
Running -> Cancelled
Running -> Aborted
Running -> Faulted
Completed/Cancelled/Aborted/Faulted -> Disposed
```

`DrainAsync` stops source reading and waits for already accepted work to
complete. It cancels the source-read token so a cooperative source blocked
inside `MoveNextAsync` can stop promptly, but it does not cancel the processing
token for work that was already accepted. A drain timeout throws
`TimeoutException` and does not mark the run as cancelled.

`TryDrainAsync` is the structured non-throwing drain API. It returns
`PipelineDrainResult` with `Completed`, `TimedOutStillRunning`,
`CancelledByCaller`, `Faulted`, or `AlreadyCompleted`. Argument validation is
not a run outcome: both drain methods throw `ArgumentOutOfRangeException` for a
negative timeout other than `Timeout.InfiniteTimeSpan`, or a timeout above
4294967294 milliseconds, before the drain request is applied.
A timeout raised by a source during activation or execution is a run fault.
`TryDrainAsync` returns `Faulted` with that original exception, including
when the drain started before activation finished. `DrainAsync` rethrows it.
`TimedOutStillRunning` means the drain wait reached its own deadline.
A late abort preserves a published activation fault.
After `Completion` finishes successfully, a drain request remains idempotent even when a
factory-owned scope has already disposed the completed runtime: `TryDrainAsync`
returns `AlreadyCompleted`, and `DrainAsync` completes without throwing.

`CancelAsync` cancels source and in-flight processing. It records cancellation
intent and requests cooperative cancellation. The terminal state is not final
until runtime finalization publishes one outcome.

`AbortAsync` performs immediate cancellation and records abort intent. It is
the immediate stop path, distinct from graceful drain. Abort intent has
precedence over cancellation intent when no processing or mandatory cleanup
fault exists.

After a run starts, `RunAsync` owns source, stage, sink, and observer cleanup.
Runtime finalization processes work first, attempts cleanup for every owned
component, determines the terminal outcome, publishes state, completes the
output channel, sends one terminal pipeline event, and then completes/disposes
observer dispatch. `PipelineRun<T>.Completion` is the same execution task used
by the runtime, so state, output completion, terminal event, and completion
derive from one finalization pass.

Terminal precedence is:

```text
processing or mandatory cleanup fault > abort request > cancellation request > completion
```

After state and output completion are published, terminal observer delivery and
observer teardown failures are diagnostics only. They do not change the
published state, output-channel completion, or `PipelineRun<T>.Completion`
outcome.

For buffered observer dispatch, `FlushOnCompletion = false` affects completion
only. Disposal still stops and awaits the buffered worker before returning.
Buffered callbacks have a cancellation lifetime separate from the queue worker.
Cancel, Abort, run disposal, and activation-token cancellation signal callbacks
immediately, including when reliable writes are blocked by observer backpressure.
A terminal processing fault signals callbacks before bounded failure notifications
and the final flush. Recoverable stage failures do not cancel callbacks. Callback cancellation
does not stop the queue worker or turn expected cancellation into ObserverFailedEvent;
remaining observers and flush barriers are still processed. With flush enabled,
terminal events are offered in queue order with the cancelled callback token.
Observers that reject that token may skip delivery; observers that accept terminal
events still receive them. Cancellation cannot guarantee observer execution.

Normal completion and graceful Drain do not cancel callbacks before delivery.
Dispatcher disposal signals worker/callback cancellation before joining any
in-progress CompleteAsync, then joins the worker even if cancellation callbacks
throw. Concurrent disposal callers await the same teardown. Callbacks must cooperate
with cancellation; Core cannot bound an observer that ignores its token.

Cleanup attempts are best-effort but complete: one cleanup failure does not
skip later owned resources. If processing and cleanup both fail, the processing
exception remains primary and cleanup errors are reported after it. If cleanup
is the only failure, the run faults during finalization.

Source-enumerator cleanup follows the same error ordering: a read/processing
exception remains first, followed by an enumerator disposal failure. Cleanup
failure after requested cancellation faults the run and retains both causes.

Parallel source faults stop input and request cancellation of ordinary workers,
including pending bounded-output writes. All ordinary workers are joined before
component disposal and public completion. Independent worker and stop-callback
errors remain observable after the source error. Graceful drain still waits for
accepted work without cancelling its processing token. An ordinary operation
that ignores cancellation can delay shutdown; cancellation does not forcibly
terminate user code.

Late timed-out stage attempts and timed attempts abandoned by caller cancellation
are part of runtime cleanup. Cancelling an asynchronous wait does not end its
underlying execution. The runtime retains the attempt and its linked CTS until
execution and observation finish. The runtime tracks
detached attempts and waits up to `TimeoutPolicy.LateAttemptFinalizationTimeout`
before disposing the owning stage. If a non-cooperative transformer continues
past that timeout, the runtime reports a cleanup failure instead of forcibly
stopping user code in-process. A stage with a still-running late attempt is not
disposed during that failed finalization pass. A later `DisposeAsync` waits for
all registered attempt observation, including Borrowed/ScopeOwned stages, before
returning. It disposes only runtime-owned deferred stages. Unexpected cancellation-origin task faults and structured
stage failures are reported once through finalization, or through deferred
disposal if they arrive after Completion is published. Expected requested
cancellation is not an additional cleanup failure. Timeout-origin late faults
remain represented by the previously returned timeout outcome.

`DisposeAsync` is idempotent. Concurrent callers await one shared disposal
task. For a started run, external disposal requests cancellation, waits for the
run task to finish its owned cleanup, and then disposes executor-level
primitives. If the runtime was never started, disposal performs component
cleanup itself.

### Definition Activation Ownership

The generic 2.2 definition model creates a fresh activated graph per run. Its
activation order is source, stages in definition order, then the optional sink.
Each component follows one sequence: factory, ownership-ledger append, optional
initialization. The ledger append happens before initialization so a component
whose initialization fails can still be cleaned up.

Only `RuntimeOwned` leases carry a cleanup callback. `ScopeOwned` and borrowed
instances remain owned by their provider or caller and are never disposed by
Core. Normal graph disposal and partial-activation rollback use the same cached,
reverse-order cleanup task; concurrent callers neither duplicate callbacks nor
short-circuit after a cleanup failure.

Validation and pre-cancellation happen before a non-reusable definition is
atomically claimed. Failures after the claim consume it permanently. A clean
rollback preserves the original exception; rollback failures are reported as
ordered cleanup errors on `PipelineActivationException`, whose `InnerException`
remains the original activation or cancellation exception.

### Definition Startup Readiness

`PipelineDefinition<TInput,TOutput>.StartAsync` returns a runtime-created run
only after all components are initialized, executor state is `Running`, and the
started event has completed inline dispatch or buffered acceptance. The output
reader and lifecycle task are created once before activation and are reused by
the attached executor; there is no bridge channel or proxy execution path.

The overload without an activation context generates a non-empty run identifier,
supplies no services, and leaves `TimeProvider` implicit. An explicitly configured
`PipelineRuntimeOptions.Clock` therefore wins over the system default. An explicit
activation-context `TimeProvider` wins over that runtime clock, and the resolved
clock is shared by startup, events, metrics, retries, and timeouts.

A deferred run can be cancelled, aborted, drained, disposed, or have its outputs
observed before readiness. Cancellation and abort cancel activation; disposal
waits for rollback; drain waits for executor attachment within its timeout or
propagates startup failure. A drain that times out before attachment still
applies once the executor attaches. Canonical startup failure is returned only after the owned completion
has observed cleanup. A run returned successfully is `Running` or terminal,
never `NotStarted`.

Runtime-created `PipelineRun<TOutput>` handles expose their exact `PipelineKey`
and `Guid RunId`. The shipped public constructor creates compatibility handles
with a default key, empty run identifier, and zero input/output capacities because
that constructor has no runtime channel configuration. Runtime-created handles
expose the effective positive `InputCapacity` and `OutputCapacity` used by their
actual channels, including Core's materialized output default. `WithLifetime`
propagates identity and capacities
while replacing, not composing, completion and disposal. Every handle invokes
its disposal delegate at most once; concurrent calls share one task and cached
exception, and no user cleanup executes while the cache lock is held.

## Failure Handling

`StageExecutor` owns retry, timeout, circuit-breaker checks, dead-letter writes,
and terminal failure action decisions.

Thrown transformer exceptions are stage failures. By default they become
permanent `StageException` errors. `StageFailureOptions.ExceptionClassifier`
can map thrown exceptions to a custom `SmartPipeError`, including transient
errors for retry. Runtime-generated timeout results remain transient through
the timeout result path; thrown `TimeoutException` and `HttpRequestException`
remain permanent unless a classifier says otherwise. Pipeline cancellation
`OperationCanceledException` bypasses the classifier and remains cancellation.

`RetryPolicy.OnRetry` is invoked after the retry delay completes and before the
next retry attempt starts. It is not invoked when the retry delay is cancelled.

`PipelineRuntimeOptions.RetryBudget` optionally shares a token bucket across all
stages and envelopes in one run. Each run starts with `Capacity` tokens; initial
attempts are free. Retries reserve a token before delay and consume it immediately
before transformer invocation. Cancellation, expired admission deadlines and
callback failures before invocation refund the reservation exactly once. Refill
is lazy and uses the resolved clock. Available plus reserved tokens never exceed
capacity; time spent at that ceiling cannot accumulate future refill credit.
Zero refill gives a finite retry allowance. A budget denial preserves the original
stage error, emits `RetryExhausted` once and applies `OnRetryExhausted`.

`RetryPolicy.Jitter` defaults to `None`. `Full` draws one delay in the tick range
`[0, GetDelay(attempt).Ticks)` and reuses it for scheduling and waiting; zero delay
is possible. `GetDelay` itself remains deterministic and the existing constructor
signature is unchanged.

`PipelineRuntimeOptions.TimedAttemptAdmission` optionally bounds active and
detached finite-timed executions together. Admission precedes `StageStarted`,
the retry callback and transformer invocation. `Reject` applies permanent failure
policy with category `TimedAttemptAdmission`, without a breaker sample or another
retry loop. `Wait` respects caller cancellation and the remaining whole-stage
deadline, rechecked after admission. Untimed work consumes no timed slot.
In the opt-in flow a retry callback runs after delay and successful timed/breaker
admission. A timed slot remains owned until actual result/fault observation and
attempt CTS disposal, including after bounded finalization expires. Borrowed and
scope-owned components retain their external disposal rights. Without a stage
deadline, waiting at capacity can be indefinite for noncooperative code; explicit
run disposal likewise waits for actual late observation.
If the callback throws, the run faults with that exception.

Timeout policy snapshots validate before component activation. Undefined retry
modes and negative durations other than the exact `Timeout.InfiniteTimeSpan`
sentinel are rejected. Finite durations, including `StageTimeout`, must be at
most 4,294,967,294 milliseconds, the supported timer wait budget. Zero is valid;
nullable attempt/stage budgets may also be absent. Invalid values fail before
any user component factory runs.

`TimeoutPolicy.AttemptTimeout` limits one attempt. `StageTimeout` is measured
with the runtime monotonic clock and includes attempt execution, cancellation
grace, retry delay, and the next attempt budget. When `Clock` is a
`TimeProviderPipelineClock`, runtime retry delays and timeout waits use the
underlying `TimeProvider`; custom `IPipelineClock` implementations keep the
compatibility fallback. `RetryMode` controls overlap after an attempt timeout:

- `CooperativeOnly` is the default. The runtime cancels the attempt, waits
  `CancellationGracePeriod`, and retries only if the timed-out attempt has
  completed. `CancellationGracePeriod = Timeout.InfiniteTimeSpan` waits until
  the attempt completes or caller cancellation interrupts the wait; zero
  detaches immediately if the attempt is still running.
- `DetachWithoutRetry` returns the timeout result, observes the late task, and
  does not retry.
- `DetachAndRetryIdempotent` detaches the late task and permits retry overlap;
  use it only for idempotent transformers that are safe to run concurrently for
  the same item.

Circuit-breaker rejection is a terminal failure for the current item. It is not
retried into the open breaker.

For sink-backed pipelines, a success output means both transform processing and
the sink write completed successfully. The runtime writes the sink first and
emits `PipelineResult.Success` only after the sink write returns successfully.
If reporting a write failure throws a distinct critical observer exception,
the write error is first in the resulting `AggregateException` and the
notification error follows it. A repeated instance of the write error or
cancellation of the notification with the requested dispatch token preserves
the original exception alone. No write is replayed by this error handling.
A failed sink may already have produced an external side effect.

`StageResult.Filtered()` is a non-failure terminal state: it does not call the
sink, does not increment failed metrics, and does not write dead-letter records.
It emits `ItemFilteredEvent`, records `smartpipe.items.filtered`, and can appear
as `PipelineResultKind.Filtered` when output policy emits all terminal states.

Dead-letter records use `DeadLetterEnvelope<T>` and preserve original payload,
pipeline id, run id, trace id, stage id/name, metadata, error, attempt, and
failure timestamp.

### Sharing a provider limit across runs

Two runs can each admit one timed attempt and still make two concurrent
calls to the same provider. To limit local operations across runs, the
application can pass the same `SemaphoreSlim(1, 1)` to both transformers.
Acquire it inside the transformer, before the protected operation.

```csharp
await sharedLimit.WaitAsync(cancellationToken).ConfigureAwait(false);
try
{
    cancellationToken.ThrowIfCancellationRequested();
    var value = await provider.ExecuteAsync(envelope.Payload, cancellationToken)
        .ConfigureAwait(false);
    return StageResult<int>.Success(value);
}
finally
{
    sharedLimit.Release();
}
```

Only a successful acquisition owns a permit. The attempt timeout includes
the admission wait. Keep the permit until the local operation finishes,
including reading and disposing any response, reader or connection.
A timeout on a proxy task can leave the underlying call running. If Core
detaches the transformer, the permit must stay held until local
completion of the protected operation. Client completion alone
cannot establish that remote work stopped.

Bound the waiter population separately. The semaphore has no FIFO
guarantee. Stop all runs and await disposal of each before disposing the
shared limiter, even if a run faults. Completion alone can precede
detached work. Choose one retry owner and reconcile uncertain writes
before retrying a non-idempotent operation.

## Envelope and execution correlation

`PipelineRun.PipelineKey` and `PipelineRun.RunId` identify the execution and
match the activation context for a canonical run. Runtime observer events and
the `Pipeline.Run` activity use those execution values. The `Transform`
activity uses the processed envelope's correlation values as SmartPipe tags.
`Activity.TraceId` is the W3C activity identifier.

An envelope can carry identifiers assigned by the source or caller. Runtime
normalization fills blank `PipelineId` and `RunId`, and an explicitly configured
pipeline ID overrides the envelope's `PipelineId`. A supplied `RunId` and
`TraceId` are preserved through transformation and retries. The default
`ProcessingEnvelope<T>.Create(payload)` creates a run string for each item
and draws its trace number from a counter for that closed payload type.
Enumerable and HTTP sources use their own scopes. A trace number can be zero
and can repeat across sources, payload types, or replays.

Channel merge carries the original items, so it can return two envelopes with
the same `(PipelineId, RunId, TraceId)`. Replaying an explicit dead-letter
record likewise preserves its identifiers. `DeduplicationFilter` uses the
`ulong` key supplied by the caller and can report Bloom filter false positives.
Give it keys from a domain where repeats represent duplicates. PostgreSQL
`LISTEN` faults on connection loss. Applications that need durable notification
replay supply a data source and an identity key for that purpose.

## Observability

Runtime activities use the `SmartPipe.Core` `ActivitySource`. The runtime emits
`Pipeline.Run` and `Transform` activities with tags such as
`smartpipe.pipeline_id`, `smartpipe.run_id`, `smartpipe.parallelism`,
`smartpipe.stage_id`, and `smartpipe.trace_id`. `run_id` and `trace_id` are
debugging/tracing identifiers and must not be used as metric dimensions by
default.

Runtime instruments use the `SmartPipe.Core` `Meter`. Current instruments
are `smartpipe.items.processed`, `smartpipe.items.failed`,
`smartpipe.items.filtered`, `smartpipe.items.dropped`,
`smartpipe.output.items.dropped`, `smartpipe.observer.events.dropped`,
`smartpipe.items.retried`, `smartpipe.items.deadlettered`,
`smartpipe.items.duplicates_filtered`, `smartpipe.stage.duration`, and
`smartpipe.sink.duration`.

Concurrency and lifecycle tests must be deterministic. They should use explicit
coordination primitives such as `TaskCompletionSource`, bounded channels,
barriers, fake clocks, or blocked source/sink components. Timeouts are guards,
not synchronization.

Failure coverage should exercise source initialization/read failures,
transformer default/throw/timeout paths, retry cancellation, circuit-breaker
open and rejection paths, dead-letter write failures, sink initialization/write
failures, observer failures, absent or slow output readers, cancellation during
output writes, drain during source reads, and disposal during in-flight work.

## Scope Boundary

Core contains the runtime and typed abstractions. Integration components belong
in `SmartPipe.Extensions`.

## Adaptive failure samples

Adaptive admission records one sample for each admitted envelope that finishes
processing, including sink/output handling. Its failure flag is independent of
the control-flow FailureAction: terminal stage failures count for EmitFailureResult,
DeadLetter, Skip, StopPipeline and FaultPipeline, including exhausted retries and
breaker rejection. Filtered and stage-skipped terminal results are not failures.
Retries that ultimately succeed contribute one successful envelope sample; retry
attempts are not separate adaptive samples. Unexpected processing/sink/output
exceptions count as failures. An OperationCanceledException with the processing
token cancelled is shutdown and contributes no sample; the admission lease is
still released. Adaptive-disabled and sequential behavior remains unchanged.

## Circuit breaker sampling

`CircuitBreakerOptions.SamplingMode` and `CircuitBreakerPolicy.SamplingMode`
default to `Exact`, including legacy constructors and compatibility-threshold
stage policies. Exact sampling retains individual samples and includes samples
whose age equals `SamplingDuration`. Age is measured at outcome registration.
For ordered timestamps the ring can discard a fully expired history in constant
time. For partial expiry it uses cumulative failures and a binary search when
multiple entries expire together. Storage scales with peak live samples.
After full expiry or reset, rings larger than 4,096 entries are released.
Cleanup is lazy. Idle time alone does not release memory. A later burst
may allocate and copy samples as the ring grows again.

The default clock uses `TimeProvider.System.GetTimestamp()`. With a supplied
`TimeProvider`, elapsed time follows its timestamp frequency. Use a monotonic
provider. The legacy `IClock` overload reads `UtcNow.Ticks` for both the break
and sampling durations. UTC corrections affect both deadlines. After a
backward step Exact preserves arrival order and removes only an expired
prefix. An expired sample behind a newer timestamp may therefore remain
until the front expires. Avoid this adapter when monotonic timing is required.

Opt-in `Bucketed` sampling uses `SamplingBucketCount` (default 64, valid 2..4096)
plus one boundary slot. Width is `ceil(window ticks / bucket count)`, at least one
tick. Sample backing storage is bounded by that count, independent of throughput;
this bound does not cover component, pipeline or total process memory. Buckets
use the resolved monotonic clock and lazy cleanup, with no timer or background
task. A custom clock must not move backwards in this mode.

The oldest partially overlapping bucket is retained. Samples can therefore stay
for less than one additional bucket width. This is a **time** uncertainty, not a
failure-ratio bound of `1 / bucket count`: a concentrated failure burst can change
the ratio substantially and open the breaker earlier than Exact. Applications
requiring exact threshold decisions should keep the default. Both modes count each
reported outcome once. The EWMA in `cb_ewma_failure_rate` is diagnostic only.
`Reset()` closes the breaker, clears the window and EWMA and invalidates
outstanding probes. `Isolate()` invalidates probes and denies new admissions
until reset, retaining history subject to normal expiry. An outcome from a
stale half-open generation neither samples nor votes. A late closed permit
still contributes at report time, even across reset or isolation. It can
open a currently closed breaker, but cannot vote in recovery or end isolation.

While closed, the breaker evaluates the ratio after every outcome once the
window contains at least `MinimumThroughput` attempts. A successful attempt can
therefore open the breaker and still produce a successful result. The attempt
that changed the state emits `CircuitBreakerOpenedEvent`. Only a successful
recovery transition emits `CircuitBreakerClosedEvent`. Both execution paths
release the permit before notifying observers.

A half-open permit and its copies share one outcome and one slot. If disposal
wins the race, a later report is ignored. If reporting starts first, disposal
defers release until the report finishes. The limit applies to active probes,
including probes that are still reporting. The first caller at or after
`BreakDuration` can start a new generation. The generation closes on
`floor(MaxHalfOpenRequests / 2) + 1` successful probe reports, accumulated
across slot reuse. The first failure before closure reopens it. Closing
resets EWMA and retains the sampling window. Cancelled probes disposed
without reporting release their slot without voting. A reported probe
holds its slot until disposal while its generation is active.

## Output and observer allocation gates

The runtime checks output policy before constructing a terminal output record.
A suppressed success still invokes the sink, and sink failures propagate through
the usual failure policy. Metrics and activities remain independent of output
and observer interest. Domain events are constructed only when observers were
registered at startup. Removing a failing observer does not change that interest
flag or bypass dispatcher failure, flush, completion and disposal behavior.
