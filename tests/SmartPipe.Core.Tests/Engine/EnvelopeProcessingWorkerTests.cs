using System.Threading.Channels;
using SmartPipe.Core;

namespace SmartPipe.Core.Tests.Engine;

[Trait("Category", "CorrectnessRegression")]
[Trait("Category", "ConcurrencyRegression")]
public sealed class EnvelopeProcessingWorkerTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task SuspendedStopDrainsAcceptedItemsAndSkipDoesNotRequestAnotherStop()
    {
        var channel = Channel.CreateBounded<ProcessingEnvelope<int>>(3);
        var release = new TaskCompletionSource<FailureAction?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<int>();
        var stops = 0;
        var failures = new List<Exception>();
        var worker = new PipelineWorker<int>(
            (envelope, _) =>
            {
                calls.Add(envelope.Payload);
                return envelope.Payload == 1
                    ? new ValueTask<FailureAction?>(release.Task)
                    : ValueTask.FromResult<FailureAction?>(envelope.Payload == 2 ? FailureAction.Skip : null);
            },
            () =>
            {
                stops++;
                channel.Writer.TryComplete();
            });

        for (var item = 1; item <= 3; item++)
            Assert.True(channel.Writer.TryWrite(ProcessingEnvelope<int>.Create(item)));

        var work = worker.RunAsync(channel.Reader, channel.Writer, failures.Add, CancellationToken.None);
        try
        {
            Assert.False(work.IsCompleted);
            Assert.Equal(0, stops);
        }
        finally
        {
            release.TrySetResult(FailureAction.StopPipeline);
        }

        await work.WaitAsync(Watchdog);
        Assert.Equal(new[] { 1, 2, 3 }, calls);
        Assert.Equal(1, stops);
        Assert.Empty(failures);
        Assert.True(channel.Reader.Completion.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuspendedFailureClosesInputAndPropagatesOnceWithoutStop(bool cancelled)
    {
        var channel = Channel.CreateBounded<ProcessingEnvelope<int>>(1);
        var release = new TaskCompletionSource<FailureAction?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failures = new List<Exception>();
        var stops = 0;
        var worker = new PipelineWorker<int>((_, _) => new ValueTask<FailureAction?>(release.Task), () => stops++);
        Assert.True(channel.Writer.TryWrite(ProcessingEnvelope<int>.Create(1)));
        var work = worker.RunAsync(channel.Reader, channel.Writer, failures.Add, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        if (cancelled)
        {
            cancellation.Cancel();
            release.SetCanceled(cancellation.Token);
            var observed = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.WaitAsync(Watchdog));
            Assert.Equal(cancellation.Token, observed.CancellationToken);
            Assert.Same(observed, Assert.Single(failures));
            var readerError = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => channel.Reader.Completion.WaitAsync(Watchdog));
            Assert.Equal(cancellation.Token, readerError.CancellationToken);
        }
        else
        {
            var error = new InvalidOperationException("worker fault");
            release.SetException(error);
            Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => work.WaitAsync(Watchdog)));
            Assert.Same(error, Assert.Single(failures));
            Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(
                () => channel.Reader.Completion.WaitAsync(Watchdog)));
        }

        Assert.False(channel.Writer.TryWrite(ProcessingEnvelope<int>.Create(2)));
        Assert.Equal(0, stops);
    }
}
