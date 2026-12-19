# Resilience

SmartPipe resilience is stage-local and typed-runtime owned.

## Retry

Attach retry to a transform stage with `StageFailureOptions`:

```csharp
.Transform(
    stage,
    new StageFailureOptions
    {
        Retry = new RetryPolicy(maxRetries: 3, delay: TimeSpan.FromMilliseconds(100)),
        OnRetryExhausted = FailureAction.EmitFailureResult,
    })
```

Retries apply to transient stage failures. Retry delay observes cancellation and
stage timeout budget. `RetryPolicy.OnRetry` runs after the retry delay and
before the next attempt starts. If the callback throws, the runtime faults the
run instead of silently continuing with another attempt.

Transformer exceptions are converted to `SmartPipeError` with category
`StageException` and `ErrorType.Permanent` by default, then routed through the
same retry, dead-letter, and failure action policy as returned
`StageResult.Failure(...)`. Runtime-generated timeout results remain transient.
Thrown `TimeoutException` and `HttpRequestException` are permanent by default.
Use `StageFailureOptions.ExceptionClassifier` to classify thrown exceptions as
transient when a stage has domain-specific retry rules.

`OperationCanceledException` caused by pipeline cancellation remains
cancellation and bypasses the classifier. A user-thrown
`OperationCanceledException` when the pipeline token is not cancelled follows
the normal exception-classifier path.

## Timeout

`TimeoutPolicy.AttemptTimeout` limits one attempt. `StageTimeout` limits the
whole stage including retries and retry delays.

## Circuit Breaker

`CircuitBreakerPolicy` can use threshold-compatible or failure-ratio evaluation.
The runtime checks the breaker before a stage attempt and records success or
failure after attempts.

In `FailureRatio` mode, `MinimumThroughput` counts real attempt outcomes
in the sampling window. The ratio is evaluated after each outcome in the
closed state. For example, with a minimum of 10 and a ratio of 0.9, nine
failures followed by a success open the breaker on the tenth attempt.
The caller still receives that success. EWMA remains a diagnostic metric.

In `CompatibilityThreshold` mode, `FailureThreshold` sets the minimum attempt
count. The ratio is 50%, the window is `BreakDuration`, and the concurrent
probe limit is three. See [sampling and recovery](runtime-contracts.md#circuit-breaker-sampling).

If the breaker is open, the item is rejected quickly and deterministically. The
runtime does not retry an item into an already-open breaker.

Half-open capacity limits concurrently held permits in one generation.
Dispose a cancelled probe without reporting an outcome. A failed probe
reopens the breaker. A majority of `MaxHalfOpenRequests` successful reports
closes it and emits `CircuitBreakerClosedEvent`. Reports from old probe
generations are ignored. `Isolate()` blocks new calls until `Reset()`.
Reset clears history but outstanding closed requests can still add new
samples. See [sampling and recovery](runtime-contracts.md#circuit-breaker-sampling).

Use `CircuitBreaker.AcquirePermit()` to check admission and report an attempt.
Dispose the permit so the half-open slot can be reused. Report exactly one
outcome from the permitted attempt.

```csharp
using var permit = breaker.AcquirePermit();
if (!permit.IsAllowed)
    return;

try
{
    await ExecuteRequestAsync(cancellationToken);
}
catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
{
    throw;
}
catch
{
    permit.RecordFailure();
    throw;
}

permit.RecordSuccess();
```

Half-open permit copies share one outcome and one probe slot. Disposal closes
that permit to further reports, and a report from a completed generation is
ignored. An outcome from a request admitted while closed can arrive later and
contribute to the sampling window without voting on the half-open generation.
Callers must report closed outcomes once because those permits carry no shared
lease state.

SmartPipe 2.3.0 removes `AllowRequest`, breaker-level `RecordSuccess` and
`RecordFailure`, and the separate `TryAcquireHalfOpenProbe` API. Existing probe
callers should check `IsAllowed` and dispose the returned permit.

Default `CircuitBreaker` constructors use `TimeProvider.System` monotonic
timestamps for sampling and break durations. New code that needs configurable
or test time should use the options-based overload:

```csharp
var breaker = new CircuitBreaker(
    new CircuitBreakerOptions
    {
        FailureRatio = 0.5,
        MinimumThroughput = 10,
        BreakDuration = TimeSpan.FromSeconds(30),
    },
    timeProvider);
```

The legacy constructor reads a supplied `IClock` through `UtcNow.Ticks`,
including when the clock wraps a `TimeProvider`. Forward wall-clock steps
can shorten breaks and expire samples early. Backward steps can delay
recovery and expiry. Passing `null` selects the monotonic system provider. `CircuitBreakerOptions` plus an explicit, non-null `TimeProvider` is
the preferred API for new callers. The six `TimeProvider`-first constructor overloads published in
2.1.1 remain available as binary-compatibility entry points and delegate to the
same monotonic provider-backed implementation.

## Dead Letter

Use `FailureAction.DeadLetter` with `StageDeadLetterOptions<T>`:

```csharp
.Transform(
    stage,
    new StageFailureOptions { OnPermanentFailure = FailureAction.DeadLetter },
    new StageDeadLetterOptions<Order>(stream, serializer, redactor))
```

Dead-letter persistence writes `DeadLetterEnvelope<T>`, not a result-only shape.
The envelope preserves original payload and replay context.

`DeadLetterSink<T>` writes newline-delimited JSON records. Path-backed sinks open
the file with append semantics and use a seekable `FileStream`. Before each
record write, the sink checkpoints the file length, writes UTF-8 bytes directly,
and flushes by default through `FlushEachWrite = true`. If an in-process write
throws, a seekable stream is truncated back to the checkpoint before retry.
Injected streams must be readable, seekable, and writable; initialization fails
before the first record when those append capabilities are unavailable. The
boundary check restores the injected stream's incoming position, then each
write starts at the current end. Success leaves the position at the new end;
successful rollback restores the old end. Injected streams remain open when the
sink is disposed, while path-owned streams are disposed. This is not
crash-atomic persistence; durability after process or machine failure depends
on the configured stream, file system, and storage.

Dead-letter writes make at most four attempts. The retry backoff before attempts
2, 3, and 4 is 100ms, 200ms, and 400ms. After attempts are exhausted, the
default `DeadLetterWriteFailureMode.Throw` raises `DeadLetterWriteException`.
Use `DeadLetterWriteFailureMode.LogAndDrop` only when dropping the failed
dead-letter record is an explicit policy choice.

`DeadLetterSource<T>` reads these envelopes and yields typed
`ProcessingEnvelope<T>` values for explicit replay.

## Failure Actions

- `EmitFailureResult`
- `DeadLetter`
- `Skip`
- `StopPipeline`
- `FaultPipeline`

`StageResult.Filtered()` is normal control flow, not a failure action. Filtered
items do not retry, do not write dead-letter records, do not call sinks, and do
not increment failed metrics.

## Failure Coverage

Release hardening covers source initialization/read failures, blocked source
reads during drain, transformer default results, thrown and timed-out
transformers, cancelled retry delay, circuit-breaker open and rejection paths,
dead-letter write failures, sink initialization/write failures, inline and
buffered observer failures, absent or slow output readers, cancellation during
output writes, drain during source read, and disposal during in-flight stages.

These scenarios belong in runtime and resilience tests, not in a separate
fault-injection matrix document.
