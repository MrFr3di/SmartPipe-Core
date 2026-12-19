using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using SmartPipe.Core;
using SmartPipe.Extensions.DependencyInjection;

namespace SmartPipe.Extensions.Hosting.Tests.Integration;

[Trait("Category", "HostingLifecycle")]
[Trait("Category", "ConcurrencyRegression")]
public sealed class CombinedShutdownTests
{
    private static readonly TimeSpan Attempt = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Break = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Drain = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Retry = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FinalizeLate = TimeSpan.FromMinutes(2);

    [Fact]
    public async Task Stop_WithFullQueuesLateAttemptRetryAndProbe_JoinsBeforeScopeDisposal()
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var clock = new TestClock();
        var load = new Load();
        var key = new PipelineKey("combined-stop");
        var definition = PipelineDefinitionBuilder.From(key,
                PipelineComponent.ScopeOwned<IPipelineSource<int>>((context, _) =>
                    ValueTask.FromResult<IPipelineSource<int>>(context.Services!.GetRequiredService<Load>())))
            .WithRuntimeOptions(new PipelineRuntimeOptions
            {
                MaxConcurrency = 5,
                InputCapacity = 1,
                OutputCapacity = 1,
                OutputPolicy = PipelineOutputPolicy.EmitAll,
                RetryBudget = new RetryBudgetOptions(1, 0),
                TimedAttemptAdmission = new TimedAttemptAdmissionOptions(2, TimedAttemptAdmissionMode.Wait),
            })
            .Transform(new PipelineStageKey("timed"),
                PipelineComponent.Borrowed<IPipelineTransformer<int, int>>(load),
                new StageFailureOptions
                {
                    Retry = new RetryPolicy(1, Retry, Retry, retryOn: error => error.Category == "retry"),
                    Timeout = new TimeoutPolicy
                    {
                        AttemptTimeout = Attempt,
                        RetryMode = TimeoutRetryMode.DetachWithoutRetry,
                        LateAttemptFinalizationTimeout = FinalizeLate,
                    },
                })
            .Transform(new PipelineStageKey("breaker"),
                PipelineComponent.Borrowed<IPipelineTransformer<int, int>>(new Probe(load)),
                new StageFailureOptions
                {
                    CircuitBreaker = new CircuitBreakerPolicy
                    {
                        EvaluationMode = CircuitBreakerEvaluationMode.FailureRatio,
                        SamplingDuration = TimeSpan.FromMinutes(5),
                        MinimumThroughput = 3,
                        FailureRatio = 0.3,
                        BreakDuration = Break,
                        MaxHalfOpenRequests = 1,
                    },
                })
            .WithObserver(load)
            .To(PipelineComponent.Borrowed<IPipelineSink<int>>(load));
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddScoped(_ => load);
        builder.Services.AddSmartPipe().AddPipeline(definition)
            .RunAsHostedService(options => options.DrainTimeout = Drain);
        using var host = builder.Build();
        var observations = host.Services.GetRequiredService<ISmartPipeRunObservationSource>();
        try
        {
            await host.StartAsync(ct);
            // The first worker must finish publishing before any failure can occupy the output slot.
            while (Assert.Single(observations.Capture(key).ActiveRuns).Metrics.ItemsProcessed == 0)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Yield();
            }
            load.AllowSecond.TrySetResult();
            await clock.Armed(Attempt).WaitAsync(ct);
            clock.Advance(Attempt);
            await load.TimedOut.Task.WaitAsync(ct);
            await clock.Armed(Retry).WaitAsync(ct);
            await load.Opened.Task.WaitAsync(ct);
            clock.Advance(Break + TimeSpan.FromTicks(1));
            load.AllowProbe.TrySetResult();
            await load.Full.Task.WaitAsync(ct);

            var active = Assert.Single(observations.Capture(key).ActiveRuns);
            Assert.Equal(1, active.Metrics.InputQueueDepth);
            Assert.Equal(1, active.Metrics.OutputQueueDepth);
            Assert.Equal(1, active.Metrics.ItemsProcessed);
            Assert.Equal(1, load.RetriesScheduled);
            Assert.Equal(0, active.Metrics.ItemsRetried);
            Assert.False(load.ReleaseLate.Task.IsCompleted);

            var stop = host.StopAsync(ct);
            await clock.Armed(Drain).WaitAsync(ct);
            clock.Advance(Drain);
            await clock.Armed(FinalizeLate).WaitAsync(ct);
            Assert.False(stop.IsCompleted);
            Assert.True(load.SinkCancelled);
            Assert.True(load.ProbeCancelled);
            Assert.Equal(0, load.Disposals);
            load.ReleaseLate.TrySetResult();
            await stop.WaitAsync(ct);

            var snapshot = observations.Capture(key);
            Assert.Empty(snapshot.ActiveRuns);
            var terminal = Assert.IsType<SmartPipeTerminalRunObservation>(snapshot.LatestTerminal);
            Assert.Equal(SmartPipeRunObservationOutcome.Aborted, terminal.Outcome);
            Assert.Equal(1, terminal.Metrics.ItemsProcessed);
            Assert.Equal(0, terminal.Metrics.ItemsDropped);
            Assert.Equal(0, terminal.Metrics.OutputItemsDropped);
            Assert.Equal(0, terminal.Metrics.ItemsRetried);
            Assert.Equal([1, 2], load.Writes);
            Assert.Equal([1, 2, 3, 4, 5, 6], load.Attempts.Order());
            Assert.Equal(7, load.Accepted);
            Assert.True(load.LateExitedBeforeDisposal);
            Assert.Equal(1, load.Disposals);
        }
        finally
        {
            load.ReleaseLate.TrySetResult();
            load.AllowProbe.TrySetResult();
            load.AllowSecond.TrySetResult();
        }
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class TestClock : FakeTimeProvider
    {
        private readonly ConcurrentDictionary<TimeSpan, TaskCompletionSource> _armed = new();
        public Task Armed(TimeSpan delay) => _armed.GetOrAdd(delay, _ => Signal()).Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _armed.GetOrAdd(dueTime, _ => Signal()).TrySetResult();
            return timer;
        }
    }

    private sealed class Load : IPipelineSource<int>, IPipelineTransformer<int, int>, IPipelineSink<int>, IPipelineObserver
    {
        internal readonly TaskCompletionSource AllowSecond = Signal();
        private readonly TaskCompletionSource _sinkHeld = Signal();
        private bool _lateExited;
        internal readonly TaskCompletionSource TimedOut = Signal();
        internal readonly TaskCompletionSource Opened = Signal();
        internal readonly TaskCompletionSource AllowProbe = Signal();
        internal readonly TaskCompletionSource ProbeHeld = Signal();
        internal readonly TaskCompletionSource Full = Signal();
        internal readonly TaskCompletionSource ReleaseLate = Signal();
        internal readonly ConcurrentQueue<int> Attempts = new();
        internal readonly ConcurrentQueue<int> Writes = new();
        internal int Disposals;
        internal int Accepted;
        internal int RetriesScheduled;
        internal bool LateExitedBeforeDisposal;
        internal bool SinkCancelled;
        internal bool ProbeCancelled;

        public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync()
        {
            LateExitedBeforeDisposal = _lateExited;
            Interlocked.Increment(ref Disposals);
            return ValueTask.CompletedTask;
        }

        public async IAsyncEnumerable<ProcessingEnvelope<int>> ReadEnvelopesAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            // Five occupied workers (2–6), one queued item (7), one pending write (8).
            for (var id = 1; id <= 8; id++)
            {
                switch (id)
                {
                    case 2: await AllowSecond.Task.WaitAsync(ct); break;
                    case 3: await _sinkHeld.Task.WaitAsync(ct); break;
                    case 4: await TimedOut.Task.WaitAsync(ct); break;
                    case 6: await AllowProbe.Task.WaitAsync(ct); break;
                    case 7: await ProbeHeld.Task.WaitAsync(ct); break;
                    case 8: Full.TrySetResult(); break;
                }
                yield return ProcessingEnvelope<int>.Create(id);
                Accepted++;
            }
        }

        public async ValueTask<StageResult<int>> TransformAsync(ProcessingEnvelope<int> envelope, CancellationToken ct = default)
        {
            Attempts.Enqueue(envelope.Payload);
            if (envelope.Payload == 3)
            {
                // Deliberately ignore timeout cancellation until the host is finalizing.
                await ReleaseLate.Task;
                _lateExited = true;
            }
            if (envelope.Payload == 4)
                return StageResult<int>.Failure(new SmartPipeError("busy", ErrorType.Transient, "retry"));
            return StageResult<int>.Success(envelope.Payload);
        }

        public async ValueTask WriteAsync(ProcessingEnvelope<int> envelope, CancellationToken ct = default)
        {
            Writes.Enqueue(envelope.Payload);
            if (envelope.Payload != 1)
            {
                _sinkHeld.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                finally { SinkCancelled = ct.IsCancellationRequested; }
            }
        }

        public ValueTask OnEventAsync(PipelineEvent pipelineEvent, CancellationToken ct = default)
        {
            switch (pipelineEvent)
            {
                case StageFailedEvent { StageId: "timed", Error.Category: "Timeout" }:
                    TimedOut.TrySetResult();
                    break;
                case RetryScheduledEvent: Interlocked.Increment(ref RetriesScheduled); break;
                case CircuitBreakerOpenedEvent: Opened.TrySetResult(); break;
            }
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Probe(Load load) : IPipelineTransformer<int, int>
    {
        public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public async ValueTask<StageResult<int>> TransformAsync(ProcessingEnvelope<int> envelope, CancellationToken ct = default)
        {
            if (envelope.Payload == 5)
                return StageResult<int>.Failure(new SmartPipeError("open", ErrorType.Permanent));
            if (envelope.Payload == 6)
            {
                load.ProbeHeld.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                finally { load.ProbeCancelled = ct.IsCancellationRequested; }
            }
            return StageResult<int>.Success(envelope.Payload);
        }
    }
}
