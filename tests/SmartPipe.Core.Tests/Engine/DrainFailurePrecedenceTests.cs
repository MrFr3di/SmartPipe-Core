using System.Runtime.CompilerServices;
using SmartPipe.Core;

namespace SmartPipe.Core.Tests.Engine;

[Trait("Category", "CorrectnessRegression")]
[Trait("Category", "ConcurrencyRegression")]
public sealed class DrainFailurePrecedenceTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(true, 1)]
    [InlineData(true, 4)]
    [InlineData(false, 1)]
    [InlineData(false, 4)]
    public async Task ProviderTimeoutDuringDrain_IsRunFaultAndPreservesCause(bool duringActivation, int workers)
    {
        var source = new GatedSource(duringActivation);
        await using var run = PipelineBuilder.From(source)
            .Transform(PipelineTransformer.FromFunc<int, int>(static (value, _) => ValueTask.FromResult(value)))
            .WithRuntimeOptions(new PipelineRuntimeOptions { MaxConcurrency = workers })
            .Run();
        try
        {
            await source.Entered.Task.WaitAsync(Watchdog);
            var structured = run.TryDrainAsync(TimeSpan.FromMinutes(1)).AsTask();
            var throwing = run.DrainAsync(Timeout.InfiniteTimeSpan).AsTask();
            Assert.False(structured.IsCompleted);
            Assert.False(throwing.IsCompleted);
            source.Release.TrySetResult();

            Assert.Same(source.Failure, await Assert.ThrowsAsync<TimeoutException>(() => run.Completion.WaitAsync(Watchdog)));
            Assert.Equal(PipelineRunState.Faulted, run.State);
            await run.AbortAsync();
            Assert.Equal(PipelineRunState.Faulted, run.State);
            var result = await structured.WaitAsync(Watchdog);
            Assert.Equal(PipelineDrainStatus.Faulted, result.Status);
            Assert.Equal(PipelineRunState.Faulted, result.State);
            Assert.Same(source.Failure, result.Exception);
            Assert.Same(source.Failure, await Assert.ThrowsAsync<TimeoutException>(() => throwing.WaitAsync(Watchdog)));
            var late = await run.TryDrainAsync(TimeSpan.Zero);
            Assert.Equal(PipelineDrainStatus.Faulted, late.Status);
            Assert.Same(source.Failure, late.Exception);
        }
        finally
        {
            source.Release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingDrainWithAbortAndDisposal_PreservesSourceFault(bool duringActivation)
    {
        var source = new GatedSource(duringActivation);
        await using var run = PipelineBuilder.From(source)
            .Transform(PipelineTransformer.FromFunc<int, int>(static (value, _) => ValueTask.FromResult(value)))
            .Run();
        try
        {
            await source.Entered.Task.WaitAsync(Watchdog);
            var drain = run.TryDrainAsync(Timeout.InfiniteTimeSpan).AsTask();
            var abort = run.AbortAsync().AsTask();
            var dispose = Task.WhenAll(run.DisposeAsync().AsTask(), run.DisposeAsync().AsTask());
            Assert.False(dispose.IsCompleted);
            Assert.Equal(0, source.DisposeCount);
            source.Release.TrySetResult();

            await Task.WhenAll(abort, dispose).WaitAsync(Watchdog);
            Assert.Same(source.Failure, await Assert.ThrowsAsync<TimeoutException>(() => run.Completion.WaitAsync(Watchdog)));
            Assert.Equal(PipelineRunState.Faulted, run.State);
            var result = await drain.WaitAsync(Watchdog);
            Assert.Equal(PipelineDrainStatus.Faulted, result.Status);
            Assert.Same(source.Failure, result.Exception);
            Assert.Equal(1, source.DisposeCount);
        }
        finally
        {
            source.Release.TrySetResult();
        }
    }

    private sealed class GatedSource(bool duringActivation) : IPipelineSource<int>
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TimeoutException Failure { get; } = new("provider deadline");

        public ValueTask InitializeAsync(CancellationToken ct = default) =>
            duringActivation ? FailAsync() : ValueTask.CompletedTask;

        public async IAsyncEnumerable<ProcessingEnvelope<int>> ReadEnvelopesAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await FailAsync();
            yield break;
        }

        private async ValueTask FailAsync()
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(Watchdog);
            throw Failure;
        }

        private int _disposeCount;
        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            return ValueTask.CompletedTask;
        }
    }
}
