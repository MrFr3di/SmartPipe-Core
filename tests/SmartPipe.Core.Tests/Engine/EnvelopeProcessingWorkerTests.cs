using System.Threading.Channels;
using SmartPipe.Core;

namespace SmartPipe.Core.Tests.Engine;

[Trait("Category", "CorrectnessRegression")]
[Trait("Category", "ConcurrencyRegression")]
public sealed class EnvelopeProcessingWorkerTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuspendedOutcomeRequestsStopOnlyForStopPipelineAndDrainsAcceptedItems(bool weighted)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<EnvelopeProcessingOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<int>();
        var stops = 0;
        var failures = new List<Exception>();
        var worker = new PipelineWorker<int>(
            (envelope, _) =>
            {
                calls.Add(envelope.Payload);
                if (envelope.Payload == 1)
                {
                    entered.TrySetResult();
                    return new ValueTask<EnvelopeProcessingOutcome>(release.Task);
                }

                return ValueTask.FromResult(new EnvelopeProcessingOutcome(
                    envelope.Payload == 2 ? FailureAction.Skip : null,
                    Failed: envelope.Payload == 2));
            },
            () => stops++);

        var work = await StartWorkerAsync(worker, weighted, failures.Add, 3);
        try
        {
            await entered.Task.WaitAsync(Watchdog);
            Assert.False(work.IsCompleted);
            Assert.Equal(0, stops);
        }
        finally
        {
            release.TrySetResult(new EnvelopeProcessingOutcome(FailureAction.StopPipeline, Failed: true));
        }

        await work.WaitAsync(Watchdog);
        Assert.Equal(new[] { 1, 2, 3 }, calls);
        Assert.Equal(1, stops);
        Assert.Empty(failures);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FaultedOutcomePreservesOriginalExceptionAndDoesNotRequestStop(bool weighted)
    {
        var error = new InvalidOperationException("worker outcome fault");
        var failures = new List<Exception>();
        var stops = 0;
        var worker = new PipelineWorker<int>(
            (_, _) => ValueTask.FromException<EnvelopeProcessingOutcome>(error),
            () => stops++);

        var work = await StartWorkerAsync(worker, weighted, failures.Add, 1);
        var observed = await Assert.ThrowsAsync<InvalidOperationException>(() => work.WaitAsync(Watchdog));
        Assert.Same(error, observed);
        Assert.Same(error, Assert.Single(failures));
        Assert.Equal(0, stops);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledOutcomePreservesCancellationAndDoesNotRequestStop(bool weighted)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var failures = new List<Exception>();
        var stops = 0;
        var worker = new PipelineWorker<int>(
            (_, _) => ValueTask.FromCanceled<EnvelopeProcessingOutcome>(cancellation.Token),
            () => stops++);

        var work = await StartWorkerAsync(worker, weighted, failures.Add, 1);
        var observed = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.WaitAsync(Watchdog));
        Assert.Equal(cancellation.Token, observed.CancellationToken);
        Assert.IsAssignableFrom<OperationCanceledException>(Assert.Single(failures));
        Assert.Equal(0, stops);
    }

    private static async Task<Task> StartWorkerAsync(
        PipelineWorker<int> worker,
        bool weighted,
        Action<Exception> recordFailure,
        int count)
    {
        if (weighted)
        {
            var queue = new WeightedInputQueue<ProcessingEnvelope<int>>(count, count);
            for (var index = 1; index <= count; index++)
                await queue.WriteAsync(ProcessingEnvelope<int>.Create(index), 1);
            Assert.True(queue.TryComplete());
            return worker.RunWeightedAsync(queue, recordFailure, CancellationToken.None);
        }

        var channel = Channel.CreateBounded<ProcessingEnvelope<int>>(count);
        for (var index = 1; index <= count; index++)
            Assert.True(channel.Writer.TryWrite(ProcessingEnvelope<int>.Create(index)));
        Assert.True(channel.Writer.TryComplete());
        return worker.RunAsync(channel.Reader, channel.Writer, recordFailure, CancellationToken.None);
    }
}
