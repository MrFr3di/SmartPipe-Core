using System.Runtime.CompilerServices;
using SmartPipe.Core;

namespace SmartPipe.Core.Tests.Engine;

// Executable example: application-owned resource limit across two definitions.
// No experimental weighted API, Core internals or provider-specific dependency
// in the transformer itself. The test clock is only a deterministic test seam.
[Trait("Category", "CorrectnessRegression")]
[Trait("Category", "ConcurrencyRegression")]
public sealed class SharedResourceLimiterTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PerRunAdmissionVersusSharedPhysicalLimit(bool shared)
    {
        using var limit = new SemaphoreSlim(1, 1);
        var provider = new ControlledProvider();
        var firstStage = new ResourceTransformer(provider, shared ? limit : null);
        var secondStage = new ResourceTransformer(provider, shared ? limit : null);
        PipelineRun<int>? first = null;
        PipelineRun<int>? second = null;
        try
        {
            first = await StartAsync(0, firstStage);
            await provider.Entered(0).WaitAsync(Deadline);
            second = await StartAsync(1, secondStage);

            if (shared)
            {
                await secondStage.Waiting.Task.WaitAsync(Deadline);
                Assert.False(provider.Entered(1).IsCompleted);
                Assert.Equal(1, provider.Active);
                Assert.Equal(0, limit.CurrentCount);
            }
            else
            {
                await provider.Entered(1).WaitAsync(Deadline);
                Assert.Equal(2, provider.Active);
            }

            provider.Release(0);
            await provider.Entered(1).WaitAsync(Deadline);
            provider.Release(1);
            await Task.WhenAll(first.Completion, second.Completion).WaitAsync(Deadline);
            await AssertSuccessAsync(first, 0);
            await AssertSuccessAsync(second, 1);
            Assert.Equal(shared ? 1 : 2, provider.PeakActive);
            Assert.Equal(0, provider.Active);
            Assert.Equal(1, provider.Calls(0));
            Assert.Equal(1, provider.Calls(1));
            Assert.Equal(1, limit.CurrentCount);
        }
        finally
        {
            provider.ReleaseAll();
            await DisposeRunsAsync(first, second);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetachedTimeoutKeepsSharedPermitUntilPhysicalCompletion(bool lateFault)
    {
        using var limit = new SemaphoreSlim(1, 1);
        var provider = new ControlledProvider(faultFirst: lateFault);
        var clock = new AdmissionTestTimeProvider();
        var firstStage = new ResourceTransformer(provider, limit);
        var secondStage = new ResourceTransformer(provider, limit);
        PipelineRun<int>? first = null;
        PipelineRun<int>? second = null;
        try
        {
            first = await StartAsync(0, firstStage, clock, detach: true);
            await provider.Entered(0).WaitAsync(Deadline);
            await clock.WaitForTimerAsync(TimeSpan.FromSeconds(1));
            clock.Advance(TimeSpan.FromSeconds(1));
            var error = await Assert.ThrowsAsync<TimeoutException>(() => first.Completion.WaitAsync(Deadline));
            Assert.Contains("Late stage attempt", error.Message, StringComparison.Ordinal);
            Assert.Equal(PipelineRunState.Faulted, first.State);
            var timeoutOutput = await first.Outputs.ReadAsync().AsTask().WaitAsync(Deadline);
            Assert.False(timeoutOutput.Result.IsSuccess);
            Assert.False(first.Outputs.TryRead(out _));
            Assert.Equal(1, provider.Active);
            Assert.Equal(0, limit.CurrentCount);

            var disposal = first.DisposeAsync().AsTask();
            Assert.False(disposal.IsCompleted);
            Assert.Equal(0, firstStage.Disposals);
            second = await StartAsync(1, secondStage);
            await secondStage.Waiting.Task.WaitAsync(Deadline);
            Assert.False(provider.Entered(1).IsCompleted);

            provider.Release(0);
            await provider.Entered(1).WaitAsync(Deadline);
            await disposal.WaitAsync(Deadline);
            Assert.Equal(1, firstStage.Disposals);
            Assert.Equal(1, provider.Active);
            Assert.Equal(0, limit.CurrentCount);
            provider.Release(1);
            await second.Completion.WaitAsync(Deadline);
            await AssertSuccessAsync(second, 1);
            Assert.Equal(1, provider.PeakActive);
            Assert.Equal(0, provider.Active);
            Assert.Equal(1, provider.Calls(0));
            Assert.Equal(1, provider.Calls(1));
            Assert.Equal(1, limit.CurrentCount);
        }
        finally
        {
            provider.ReleaseAll();
            await DisposeRunsAsync(first, second);
        }
    }

    [Fact]
    public async Task CancellationWhileWaitingDoesNotReleaseAnotherRunsPermit()
    {
        using var limit = new SemaphoreSlim(1, 1);
        var provider = new ControlledProvider();
        var firstStage = new ResourceTransformer(provider, limit);
        var secondStage = new ResourceTransformer(provider, limit);
        PipelineRun<int>? first = null;
        PipelineRun<int>? second = null;
        try
        {
            first = await StartAsync(0, firstStage);
            await provider.Entered(0).WaitAsync(Deadline);
            second = await StartAsync(1, secondStage);
            await secondStage.Waiting.Task.WaitAsync(Deadline);

            await second.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.Completion.WaitAsync(Deadline));
            Assert.Equal(PipelineRunState.Cancelled, second.State);
            Assert.Equal(0, provider.Calls(1));
            Assert.Equal(1, provider.Active);
            Assert.Equal(0, limit.CurrentCount);

            provider.Release(0);
            await first.Completion.WaitAsync(Deadline);
            await AssertSuccessAsync(first, 0);
            Assert.Equal(1, provider.PeakActive);
            Assert.Equal(0, provider.Active);
            Assert.Equal(1, limit.CurrentCount);
        }
        finally
        {
            provider.ReleaseAll();
            await DisposeRunsAsync(first, second);
        }
    }

    [Fact]
    public async Task AttemptTimeoutWhileWaitingDoesNotStartProviderOrReleaseForeignPermit()
    {
        using var limit = new SemaphoreSlim(1, 1);
        var provider = new ControlledProvider();
        var clock = new AdmissionTestTimeProvider();
        var secondStage = new ResourceTransformer(provider, limit);
        PipelineRun<int>? first = null;
        PipelineRun<int>? second = null;
        try
        {
            first = await StartAsync(0, new ResourceTransformer(provider, limit));
            await provider.Entered(0).WaitAsync(Deadline);
            second = await StartAsync(1, secondStage, clock,
                attemptTimeout: TimeSpan.FromSeconds(1));
            await secondStage.Waiting.Task.WaitAsync(Deadline);
            await clock.WaitForTimerAsync(TimeSpan.FromSeconds(1));
            clock.Advance(TimeSpan.FromSeconds(1));

            await second.Completion.WaitAsync(Deadline);
            Assert.Equal(PipelineRunState.Completed, second.State);
            var failure = await second.Outputs.ReadAsync().AsTask().WaitAsync(Deadline);
            Assert.False(failure.Result.IsSuccess);
            Assert.False(second.Outputs.TryRead(out _));
            Assert.Equal(0, provider.Calls(1));
            Assert.Equal(1, provider.Active);
            Assert.Equal(0, limit.CurrentCount);
            Assert.Equal(1, secondStage.Disposals);

            provider.Release(0);
            await first.Completion.WaitAsync(Deadline);
            await AssertSuccessAsync(first, 0);
            Assert.Equal(1, provider.PeakActive);
            Assert.Equal(0, provider.Active);
            Assert.Equal(1, limit.CurrentCount);
        }
        finally
        {
            provider.ReleaseAll();
            await DisposeRunsAsync(first, second);
        }
    }

    [Fact]
    public async Task ProviderFaultReleasesPermitAndWaitingRunCompletes()
    {
        using var limit = new SemaphoreSlim(1, 1);
        var provider = new ControlledProvider(faultFirst: true);
        PipelineRun<int>? first = null;
        PipelineRun<int>? second = null;
        var secondStage = new ResourceTransformer(provider, limit);
        try
        {
            first = await StartAsync(0, new ResourceTransformer(provider, limit));
            await provider.Entered(0).WaitAsync(Deadline);
            second = await StartAsync(1, secondStage);
            await secondStage.Waiting.Task.WaitAsync(Deadline);
            provider.Release(0);
            await provider.Entered(1).WaitAsync(Deadline);
            provider.Release(1);
            await Task.WhenAll(first.Completion, second.Completion).WaitAsync(Deadline);
            var failure = await first.Outputs.ReadAsync().AsTask().WaitAsync(Deadline);
            Assert.False(failure.Result.IsSuccess);
            Assert.False(first.Outputs.TryRead(out _));
            await AssertSuccessAsync(second, 1);
            Assert.Equal(1, provider.PeakActive);
            Assert.Equal(0, provider.Active);
            Assert.Equal(1, provider.Calls(0));
            Assert.Equal(1, provider.Calls(1));
            Assert.Equal(1, limit.CurrentCount);
        }
        finally
        {
            provider.ReleaseAll();
            await DisposeRunsAsync(first, second);
        }
    }

    private static Task<PipelineRun<int>> StartAsync(int id, ResourceTransformer stage,
        TimeProvider? clock = null, bool detach = false, TimeSpan? attemptTimeout = null) =>
        PipelineDefinitionBuilder.From(new PipelineKey($"shared-resource-{id}"),
                PipelineComponent.RuntimeOwned<IPipelineSource<int>>((_, _) =>
                    ValueTask.FromResult<IPipelineSource<int>>(new SingleRequest(id))))
            .WithRuntimeOptions(new PipelineRuntimeOptions
            {
                MaxConcurrency = 1,
                OutputPolicy = PipelineOutputPolicy.EmitAll,
                Clock = new TimeProviderPipelineClock(clock ?? TimeProvider.System),
                TimedAttemptAdmission = new TimedAttemptAdmissionOptions(1, TimedAttemptAdmissionMode.Wait),
            })
            .Transform(new PipelineStageKey("request"),
                PipelineComponent.RuntimeOwned<IPipelineTransformer<int, int>>((_, _) =>
                    ValueTask.FromResult<IPipelineTransformer<int, int>>(stage)),
                new StageFailureOptions
                {
                    Retry = null,
                    OnPermanentFailure = FailureAction.EmitFailureResult,
                    OnRetryExhausted = FailureAction.EmitFailureResult,
                    Timeout = new TimeoutPolicy
                    {
                        AttemptTimeout = attemptTimeout ?? (detach ? TimeSpan.FromSeconds(1) : TimeSpan.FromMinutes(1)),
                        CancellationGracePeriod = Timeout.InfiniteTimeSpan,
                        RetryMode = detach ? TimeoutRetryMode.DetachWithoutRetry : TimeoutRetryMode.CooperativeOnly,
                        LateAttemptFinalizationTimeout = detach ? TimeSpan.Zero : Timeout.InfiniteTimeSpan,
                    },
                })
            .Build().StartAsync().WaitAsync(Deadline);

    private static async Task AssertSuccessAsync(PipelineRun<int> run, int id)
    {
        Assert.Equal(PipelineRunState.Completed, run.State);
        var output = await run.Outputs.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.True(output.Result.IsSuccess);
        Assert.Equal(id, output.Result.Value);
        Assert.False(run.Outputs.TryRead(out _));
    }

    private static async Task DisposeRunsAsync(PipelineRun<int>? first, PipelineRun<int>? second)
    {
        await Task.WhenAll(first?.DisposeAsync().AsTask() ?? Task.CompletedTask,
            second?.DisposeAsync().AsTask() ?? Task.CompletedTask).WaitAsync(Deadline);
    }

    private sealed class SingleRequest(int id) : IPipelineSource<int>
    {
        public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public async IAsyncEnumerable<ProcessingEnvelope<int>> ReadEnvelopesAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            yield return ProcessingEnvelope<int>.Create(id);
            await Task.CompletedTask.ConfigureAwait(false);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ResourceTransformer(ControlledProvider provider, SemaphoreSlim? limit) : IPipelineTransformer<int, int>
    {
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Disposals;

        public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

        public async ValueTask<StageResult<int>> TransformAsync(ProcessingEnvelope<int> envelope,
            CancellationToken ct = default)
        {
            if (limit is null)
                return StageResult<int>.Success(await provider.ExecuteAsync(envelope.Payload, ct).ConfigureAwait(false));

            var admission = limit.WaitAsync(ct);
            if (!admission.IsCompleted)
                Waiting.TrySetResult();
            await admission.ConfigureAwait(false);
            // Do not put acquisition in this try: failed/cancelled acquisition
            // owns no permit. Await the actual physical operation, not a proxy
            // Task.WaitAsync that can return before the operation finishes.
            try
            {
                ct.ThrowIfCancellationRequested();
                return StageResult<int>.Success(await provider.ExecuteAsync(envelope.Payload, ct).ConfigureAwait(false));
            }
            finally
            {
                limit.Release();
            }
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            // The application, not either transformer, owns the shared limiter.
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ControlledProvider(bool faultFirst = false)
    {
        private readonly TaskCompletionSource[] _entered = [NewGate(), NewGate()];
        private readonly TaskCompletionSource[] _release = [NewGate(), NewGate()];
        private readonly int[] _calls = new int[2];
        private int _active, _peak;

        public int Active => Volatile.Read(ref _active);
        public int PeakActive => Volatile.Read(ref _peak);
        public int Calls(int id) => Volatile.Read(ref _calls[id]);
        public Task Entered(int id) => _entered[id].Task;
        public void Release(int id) => _release[id].TrySetResult();
        public void ReleaseAll()
        {
            Release(0);
            Release(1);
        }

        public async Task<int> ExecuteAsync(int id, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _calls[id]);
            var active = Interlocked.Increment(ref _active);
            int previous;
            do { previous = Volatile.Read(ref _peak); }
            while (active > previous && Interlocked.CompareExchange(ref _peak, active, previous) != previous);
            _entered[id].TrySetResult();
            try
            {
                // Deliberately noncooperative after start, like a provider that
                // cannot stop an already submitted request. Test owns this gate.
                await _release[id].Task.ConfigureAwait(false);
                if (faultFirst && id == 0)
                    throw new InvalidOperationException("Simulated provider fault.");
                return id;
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
