using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using SmartPipe.Core;

namespace SmartPipe.Core.Tests.Engine;

[Trait("Category", "CorrectnessRegression")]
public sealed class StreamingAccountingTests
{
    [Theory]
    [InlineData(BoundedChannelFullMode.Wait)]
    [InlineData(BoundedChannelFullMode.DropWrite)]
    [InlineData(BoundedChannelFullMode.DropOldest)]
    [InlineData(BoundedChannelFullMode.DropNewest)]
    public async Task BoundedRun_AccountsForEveryTraceAndAttempt(BoundedChannelFullMode mode)
    {
        var stage = new Stage();
        var source = new Source(stage.Busy.Task);
        var sink = new Sink();
        var observer = new RetryAdmissionRegressionTests.Events();
        await using var run = PipelineBuilder.From(source)
            .Transform(stage, new StageFailureOptions { Retry = new RetryPolicy(1, TimeSpan.FromTicks(1)) })
            .WithRuntimeOptions(new PipelineRuntimeOptions
            {
                MaxConcurrency = 2,
                InputCapacity = 8,
                OutputCapacity = 2,
                InputFullMode = mode,
                OutputFullMode = mode,
                OutputPolicy = PipelineOutputPolicy.EmitAll,
            })
            .WithObserver(observer)
            .To(sink);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var outputs = new List<PipelineOutput<int>>();
        try
        {
            await stage.Busy.Task.WaitAsync(limit.Token);
            if (mode != BoundedChannelFullMode.Wait)
                await source.Done.Task.WaitAsync(limit.Token);
            Assert.Equal(2, stage.Active);
            stage.Release.SetResult();
            if (mode != BoundedChannelFullMode.Wait)
                await run.Completion.WaitAsync(limit.Token);
            await foreach (var output in run.Outputs.ReadAllAsync(limit.Token))
                outputs.Add(output);
            await run.Completion.WaitAsync(limit.Token);
        }
        finally { stage.Release.TrySetResult(); }

        var events = observer.Recorded.ToArray();
        ulong[] Ids<T>() where T : PipelineEvent => events.OfType<T>().Select(e => e.TraceId).Order().ToArray();
        var inputDrops = Ids<InputDroppedEvent>();
        var outputDrops = Ids<OutputDroppedEvent>();
        var started = stage.Calls.Where(c => c.Attempt == 0).Select(c => c.Id).Order().ToArray();
        var retries = started.Where(id => id % 4 == 0).ToArray();
        var filtered = started.Where(id => id % 4 == 1).ToArray();
        var failed = started.Where(id => id % 4 == 2).ToArray();
        var success = started.Where(id => id % 4 is 0 or 3).ToArray();
        Assert.Equal(0, stage.Active);
        Assert.Equal(32, source.Sent.Count);
        Assert.Equal(source.Sent.Order(), started.Concat(inputDrops).Order());
        Assert.Equal(started, outputs.Select(o => o.Result.TraceId).Concat(outputDrops).Order());
        Assert.Equal(mode == BoundedChannelFullMode.Wait ? 0 : 22, inputDrops.Length);
        Assert.Equal(mode == BoundedChannelFullMode.Wait ? 0 : 8, outputDrops.Length);
        Assert.Equal(retries, Ids<RetryAttemptedEvent>());
        Assert.Equal(retries, Ids<RetryScheduledEvent>());
        Assert.Equal(failed.Concat(retries).Order(), Ids<StageFailedEvent>());
        Assert.Equal(filtered, Ids<ItemFilteredEvent>());
        Assert.Equal(success, Ids<StageSucceededEvent>());
        Assert.Equal(success, Ids<SinkWriteStartedEvent>());
        Assert.Equal(success, sink.Began.Order());
        Assert.Equal(success, sink.Completed.Order());
        Assert.Equal(started.Select(id => (id, 0)).Concat(retries.Select(id => (id, 1))).Order(), stage.Calls.Order());
        Assert.Equal(stage.Calls.Order(), events.OfType<StageStartedEvent>().Select(e => (e.TraceId, e.Attempt)).Order());
        foreach (var output in outputs)
        {
            var expected = (output.Result.TraceId % 4) switch
            {
                1 => PipelineResultKind.Filtered,
                2 => PipelineResultKind.Failure,
                _ => PipelineResultKind.Success,
            };
            Assert.Equal(expected, output.Result.Kind);
        }
        Assert.Equal(inputDrops.Length, run.Metrics.ItemsDropped);
        Assert.Equal(outputDrops.Length, run.Metrics.OutputItemsDropped);
        Assert.Equal(retries.Length, run.Metrics.ItemsRetried);
        Assert.Equal(filtered.Length, run.Metrics.ItemsFiltered);
        Assert.Equal(failed.Length, run.Metrics.ItemsFailed);
        Assert.Equal(success.Length, run.Metrics.ItemsProcessed);
        Assert.Equal(0, run.Metrics.ObserverEventsDropped);
    }

    private sealed class Source(Task busy) : IPipelineSource<int>
    {
        public List<ulong> Sent { get; } = [];
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public async IAsyncEnumerable<ProcessingEnvelope<int>> ReadEnvelopesAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            for (var id = 1; id <= 32; id++)
            {
                if (id == 3) await busy.WaitAsync(ct);
                Sent.Add((ulong)id);
                yield return ProcessingEnvelope<int>.Create(id, "accounting", "run", (ulong)id);
            }
            Done.SetResult();
        }
    }

    private sealed class Stage : IPipelineTransformer<int, int>
    {
        public ConcurrentQueue<(ulong Id, int Attempt)> Calls { get; } = new();
        public TaskCompletionSource Busy { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Active;
        public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public async ValueTask<StageResult<int>> TransformAsync(ProcessingEnvelope<int> item, CancellationToken ct = default)
        {
            Calls.Enqueue((item.TraceId, item.Attempt));
            if (Interlocked.Increment(ref Active) == 2) Busy.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(ct);
                return (item.Payload % 4) switch
                {
                    0 when item.Attempt == 0 => StageResult<int>.Failure(new SmartPipeError("retry", ErrorType.Transient)),
                    1 => StageResult<int>.Filtered(),
                    2 => StageResult<int>.Failure(new SmartPipeError("invalid", ErrorType.Permanent)),
                    _ => StageResult<int>.Success(item.Payload),
                };
            }
            finally { Interlocked.Decrement(ref Active); }
        }
    }

    private sealed class Sink : IPipelineSink<int>
    {
        public ConcurrentQueue<ulong> Began { get; } = new();
        public ConcurrentQueue<ulong> Completed { get; } = new();
        public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public async ValueTask WriteAsync(ProcessingEnvelope<int> item, CancellationToken ct = default)
        {
            Began.Enqueue(item.TraceId);
            await Task.Yield();
            Completed.Enqueue(item.TraceId);
        }
    }
}
