using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;

namespace SmartPipe.Core.Tests.Definitions;

public sealed class ProgressTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PeriodicSnapshots_StopWithFinalReportWithoutConsumingOutputs()
    {
        var clock = new FakeTimeProvider();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outputs = Channel.CreateUnbounded<PipelineOutput<int>>();
        outputs.Writer.TryWrite(new PipelineOutput<int>(null, PipelineResult<int>.Success(1, 1)));
        await using var run = new PipelineRun<int>(outputs.Reader, completion.Task, () => PipelineRunState.Running);
        var reports = new Reports();
        var progress = run.ReportProgressAsync(reports, TimeSpan.FromSeconds(1), clock, Token);
        clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.False(reports.Items.Reader.TryRead(out _));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(run.Metrics, await reports.ReadAsync());
        completion.SetResult();
        await progress.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(run.Metrics, await reports.ReadAsync());
        clock.Advance(TimeSpan.FromHours(1));
        Assert.False(reports.Items.Reader.TryRead(out _));
        Assert.True(outputs.Reader.TryRead(out _));
    }

    [Fact]
    public async Task CancellingProgress_LeavesRunActive()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var run = new PipelineRun<int>(Channel.CreateUnbounded<PipelineOutput<int>>().Reader,
            completion.Task, () => PipelineRunState.Running);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var task = run.ReportProgressAsync(new Reports(), TimeSpan.FromMinutes(1), cancellationToken: cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.False(run.Completion.IsCompleted);
        completion.SetResult();
    }

    [Fact]
    public async Task CompletedRun_ReportsFinalSnapshotEvenAfterFailure()
    {
        var failure = new IOException();
        await using var run = new PipelineRun<int>(Channel.CreateUnbounded<PipelineOutput<int>>().Reader,
            Task.FromException(failure), () => PipelineRunState.Faulted);
        var reports = new Reports();
        await run.ReportProgressAsync(reports, TimeSpan.FromSeconds(1), cancellationToken: Token);
        Assert.Equal(run.Metrics, await reports.ReadAsync());
        Assert.False(reports.Items.Reader.TryRead(out _));
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => run.Completion));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            run.ReportProgressAsync(reports, TimeSpan.Zero, cancellationToken: Token));
    }

    private sealed class Reports : IProgress<SmartPipeMetricsSnapshot>
    {
        public Channel<SmartPipeMetricsSnapshot> Items { get; } = Channel.CreateUnbounded<SmartPipeMetricsSnapshot>();
        public void Report(SmartPipeMetricsSnapshot value) => Items.Writer.TryWrite(value);
        public Task<SmartPipeMetricsSnapshot> ReadAsync() =>
            Items.Reader.ReadAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Token);
    }
}
