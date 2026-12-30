#nullable enable

using System.Threading.Channels;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartPipe.Core;
using SmartPipe.Extensions;

namespace SmartPipe.Extensions.Tests.Hosting;

public sealed class SmartPipeHostedServiceTests
{
    [Fact]
    public async Task StopAsync_DuringActivation_DrainsLateRunAndDisposesOnce()
    {
        var run = new ControlledRun();
        run.OnDrain = (_, _) =>
        {
            run.Completion.TrySetResult();
            return ValueTask.CompletedTask;
        };
        var factory = new ControlledFactory(run);
        var activation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Activation = activation.Task;
        using var service = new TestHostedService(factory);
        await service.StartAndWaitAsync();

        var stop = service.StopAsync(CancellationToken.None);
        activation.SetResult();
        try
        {
            await stop.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            run.Completion.TrySetResult();
        }

        run.DrainCalls.Should().Be(1);
        run.DisposeCalls.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopAsync_HostDeadlineDuringActivation_DisposesLateRunWithoutDrain(bool expiredAtEntry)
    {
        var run = new ControlledRun();
        var activation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new TestHostedService(new ControlledFactory(run) { Activation = activation.Task });
        using var deadline = new CancellationTokenSource();
        await service.StartAndWaitAsync();

        if (expiredAtEntry)
            await deadline.CancelAsync();
        var stop = service.StopAsync(deadline.Token);
        try
        {
            if (!expiredAtEntry)
                await deadline.CancelAsync();
            await stop.WaitAsync(TimeSpan.FromSeconds(5));
            run.DisposeCalls.Should().Be(0);
        }
        finally
        {
            activation.SetResult();
            if (!stop.IsCompleted)
                run.Completion.TrySetResult();
        }
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));

        run.DrainCalls.Should().Be(0);
        run.DisposeCalls.Should().Be(1);
    }

    [Fact]
    public async Task StopAsync_HostDeadlineDuringDrain_DisposesRunThatNeedsDisposalToComplete()
    {
        using var deadline = new CancellationTokenSource();
        var run = new ControlledRun();
        run.OnDrain = (_, token) =>
        {
            deadline.Cancel();
            return ValueTask.FromCanceled(token);
        };
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run.OnDispose = async () =>
        {
            disposing.TrySetResult();
            await release.Task;
            run.Completion.TrySetResult();
        };
        using var service = new TestHostedService(new ControlledFactory(run));
        await service.StartAndWaitAsync();

        try
        {
            var stop = service.StopAsync(deadline.Token);
            await disposing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            stop.IsCompleted.Should().BeFalse();
            release.SetResult();
            await stop.WaitAsync(TimeSpan.FromSeconds(5));
            run.Completion.Task.IsCompletedSuccessfully.Should().BeTrue();
            await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
            run.DrainCalls.Should().Be(1);
            run.DisposeCalls.Should().Be(1);
        }
        finally
        {
            release.TrySetResult();
            run.Completion.TrySetResult();
        }
    }

    [Fact]
    public async Task StopAsync_CancelsFactoryWaitingForShutdown()
    {
        var run = new ControlledRun();
        using var service = new TestHostedService(new ControlledFactory(run) { WaitForCancellation = true });
        await service.StartAndWaitAsync();

        await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        run.DrainCalls.Should().Be(0);
        run.DisposeCalls.Should().Be(0);
    }

    [Fact]
    public async Task StopAsync_AttemptsDrainBaseStopAndDisposeIndependently()
    {
        var drainException = new InvalidOperationException("drain failed");
        var baseStopException = new InvalidOperationException("base stop failed");
        var disposeException = new InvalidOperationException("dispose failed");
        var run = new ControlledRun
        {
            OnDrain = (_, _) => ValueTask.FromException(drainException),
            OnDispose = () => ValueTask.FromException(disposeException),
        };
        using var service = new TestHostedService(
            new ControlledFactory(run),
            new SmartPipeHostedServiceOptions
            {
                FailureBehavior = SmartPipeHostedFailureBehavior.Rethrow,
            });

        await service.StartAndWaitAsync();
        run.Completion.SetException(baseStopException);

        var act = async () => await service.StopAsync(CancellationToken.None);

        var aggregate = await act.Should().ThrowAsync<AggregateException>();
        aggregate.Which.InnerExceptions.Should().Equal(
            drainException,
            baseStopException,
            disposeException);
        run.DrainCalls.Should().Be(1);
        run.DisposeCalls.Should().Be(1);
    }

    [Fact]
    public async Task StopAsync_WhenHostTokenAlreadyCancelled_SkipsDrainAndStillDisposes()
    {
        var run = new ControlledRun();
        using var service = new TestHostedService(new ControlledFactory(run));
        using var cts = new CancellationTokenSource();

        await service.StartAndWaitAsync();
        run.Completion.SetResult();
        await cts.CancelAsync();

        await service.StopAsync(cts.Token);

        run.DrainCalls.Should().Be(0);
        run.DisposeCalls.Should().Be(1);
    }

    [Fact]
    public async Task StopAsync_WhenHostTokenIsActive_DrainTokenLinksHostCancellation()
    {
        var run = new ControlledRun();
        using var hostCts = new CancellationTokenSource();
        var drainObservedCancellation = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        run.OnDrain = async (timeout, ct) =>
        {
            timeout.Should().Be(TimeSpan.FromMilliseconds(123));
            ct.CanBeCanceled.Should().BeTrue();
            await hostCts.CancelAsync();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                drainObservedCancellation.TrySetResult();
                throw;
            }
        };
        using var service = new TestHostedService(
            new ControlledFactory(run),
            new SmartPipeHostedServiceOptions { DrainTimeout = TimeSpan.FromMilliseconds(123) });

        await service.StartAndWaitAsync();
        run.Completion.SetResult();

        await service.StopAsync(hostCts.Token);

        await drainObservedCancellation.Task.WaitAsync(TimeSpan.FromSeconds(5));
        run.DrainCalls.Should().Be(1);
        run.DisposeCalls.Should().Be(1);
    }

    private sealed class TestHostedService(
        ISmartPipeFactory<int, int> factory,
        SmartPipeHostedServiceOptions? options = null)
        : SmartPipeHostedService<int, int>(
            factory,
            NullLogger<SmartPipeHostedService<int, int>>.Instance,
            Options.Create(options ?? new SmartPipeHostedServiceOptions()))
    {
        private readonly TaskCompletionSource _suspended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task StartAndWaitAsync()
        {
            await StartAsync(CancellationToken.None);
            await _suspended.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        protected override Task ExecuteAsync(CancellationToken ct)
        {
            // The first incomplete await is either our gated factory or run.Completion.
            // Signalling inside the factory would race publication of the active run.
            var execution = base.ExecuteAsync(ct);
            _suspended.TrySetResult();
            return execution;
        }
    }

    private sealed class ControlledFactory : ISmartPipeFactory<int, int>
    {
        private readonly ControlledRun _run;

        public ControlledFactory(ControlledRun run)
        {
            _run = run;
        }

        public PipelineRun<int> Start(CancellationToken ct = default) => _run.ToPipelineRun();

        public bool WaitForCancellation { get; init; }

        public Task Activation { get; set; } = Task.CompletedTask;

        public async Task<PipelineRun<int>> StartAsync(CancellationToken ct = default)
        {
            if (WaitForCancellation)
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);

            var run = _run.ToPipelineRun();
            await Activation;
            return run;
        }
    }

    private sealed class ControlledRun
    {
        private readonly Channel<PipelineOutput<int>> _outputs = Channel.CreateUnbounded<PipelineOutput<int>>();

        public TaskCompletionSource Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Func<TimeSpan, CancellationToken, ValueTask>? OnDrain { get; set; }

        public Func<ValueTask>? OnDispose { get; set; }

        public int DrainCalls { get; private set; }

        public int DisposeCalls { get; private set; }

        public PipelineRun<int> ToPipelineRun()
        {
            return new PipelineRun<int>(
                _outputs.Reader,
                Completion.Task,
                GetState,
                drain: DrainAsync,
                dispose: DisposeAsync);
        }

        private PipelineRunState GetState()
        {
            if (Completion.Task.IsFaulted)
                return PipelineRunState.Faulted;

            if (Completion.Task.IsCanceled)
                return PipelineRunState.Cancelled;

            return Completion.Task.IsCompleted
                ? PipelineRunState.Completed
                : PipelineRunState.Running;
        }

        private async ValueTask DrainAsync(TimeSpan timeout, CancellationToken ct)
        {
            DrainCalls++;
            if (OnDrain is not null)
                await OnDrain(timeout, ct).ConfigureAwait(false);
        }

        private async ValueTask DisposeAsync()
        {
            DisposeCalls++;
            if (OnDispose is not null)
                await OnDispose().ConfigureAwait(false);
        }
    }
}
