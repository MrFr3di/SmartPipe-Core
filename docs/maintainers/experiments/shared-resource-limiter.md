# Shared physical resource admission — SPX-03A application recipe

Status: experimental qualification example; no new SmartPipe API. The executable example is [SharedResourceLimiterTests](../../../tests/SmartPipe.Core.Tests/Engine/SharedResourceLimiterTests.cs). The test uses a deterministic fake provider so it can observe exact overlap without a network or timing assumptions. See [runtime contracts](../../runtime-contracts.md) for existing timed attempt and disposal semantics.

## Choose the boundary

Use per-run MaxConcurrency, bounded input and TimedAttemptAdmission for pipeline-local pressure. They do not coordinate different runs. For two pipelines using the same HTTP service or database, create a single application-owned SemaphoreSlim with a positive count and maximum count equal to the intended shared local operation limit. Give both transformers the same object. Scope it to the real resource, not globally across unrelated providers.

The critical section must surround the **actual awaited operation**, not merely the caller's wait. In a transformer with a shared limiter and a provider operation that owns all necessary local resources until it returns, the pattern is:

```csharp
await sharedLimit.WaitAsync(cancellationToken).ConfigureAwait(false);
try
{
    cancellationToken.ThrowIfCancellationRequested();
    // Await the operation itself, including resource consumption and cleanup.
    return StageResult<int>.Success(
        await provider.ExecuteAsync(envelope.Payload, cancellationToken)
            .ConfigureAwait(false));
}
finally
{
    sharedLimit.Release();
}
```

This is the core of ResourceTransformer in the executable example. Acquisition is outside the try/finally: a failed or cancelled acquisition owns no permit. Do not release based on a timeout of a proxy wait (for example Task.WaitAsync wrapping a still-running provider task). If SmartPipe detaches a timed-out transformer task, its finally block still executes only when the actual awaited provider operation finishes.

For real HTTP/DB operations, include reading/disposing response streams or readers and releasing the connection in the protected lifetime, not just receiving headers or obtaining a reader. Do not claim that completion of a client task establishes termination of remote server-side work. A remote service may continue work after client cancellation or a lost response. Use server-side admission and provider connection-pool settings when that is the required bound.

## Own the lifetime and retries

Application owns the shared limiter. Transformer disposal must not dispose it. Stop accepting new work, drain or cancel runs according to application policy, and await each run's DisposeAsync before disposing the shared limiter. Handle failure from each run and attempt to join all runs; do not treat public Completion alone as a join of detached work. An uncooperative provider that never completes can delay disposal indefinitely. Do not force disposal under live calls.

The sample deliberately uses a single physical permit, two runs, one finite-timed attempt slot per run, one request per run and no retries. This is a finite waiter population. SemaphoreSlim alone does not bound the number of callers or promise FIFO fairness. Keep the application caller population and per-run worker/attempt admission bounded; do not allow arbitrary detached overlapping retries to accumulate waiters. Use cancellation/stage deadline as appropriate. The attempt timeout in this composition includes shared admission wait, because admission is inside the transformer.

Choose one retry owner. Do not silently retry non-idempotent writes after ambiguous completion. This sample provides no durability, exactly-once, remote cancellation or transaction guarantee. Use provider-specific idempotency/transaction policies where needed.

## Run the executable example

From a clean checkout using the pinned SDK:

```bash
dotnet restore SmartPipe.Core.slnx --locked-mode
dotnet build SmartPipe.Core.slnx -c Release --no-restore -warnaserror
dotnet test --project tests/SmartPipe.Core.Tests/SmartPipe.Core.Tests.csproj -c Release --no-build --filter-class SmartPipe.Core.Tests.Engine.SharedResourceLimiterTests --minimum-expected-tests 7
```

The tests compare local per-run-only admission with a shared physical permit, then cover a detached timed-out call with late success or late fault, cancelled waiter, attempt timeout during shared admission, provider fault and deferred disposal. The fake provider's late completion is explicitly released by the test. Actual hosted results must be recorded before acceptance.
