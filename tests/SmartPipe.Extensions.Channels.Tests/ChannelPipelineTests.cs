using System.Threading.Channels;
using SmartPipe.Core;

namespace SmartPipe.Extensions.Channels.Tests;

public sealed class ChannelPipelineTests
{
    [Fact]
    public async Task BorrowedEndpoints_ApplyBackpressureWithoutCompletingWriter()
    {
        var input = Channel.CreateUnbounded<int>();
        var output = Channel.CreateBounded<int>(1);
        var activations = 0;
        var definition = ChannelPipeline.FromChannel(new("channel"), () =>
        {
            activations++;
            return input.Reader;
        }).ToChannel(output.Writer);
        Assert.Equal(0, activations);
        input.Writer.TryWrite(1);
        input.Writer.TryWrite(2);
        input.Writer.Complete();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        await using var run = await definition.StartAsync(limit.Token);
        Assert.True(await output.Reader.WaitToReadAsync(limit.Token));
        Assert.False(run.Completion.IsCompleted);
        Assert.Equal(1, await output.Reader.ReadAsync(limit.Token));
        Assert.Equal(2, await output.Reader.ReadAsync(limit.Token));
        await run.Completion.WaitAsync(limit.Token);
        Assert.Equal(1, activations);
        Assert.True(output.Writer.TryWrite(3));
    }

    [Fact]
    public async Task ClosedWriter_FaultsRunAfterTransform()
    {
        var input = Channel.CreateUnbounded<int>();
        var output = Channel.CreateBounded<string>(1);
        input.Writer.TryWrite(1);
        input.Writer.Complete();
        output.Writer.Complete();
        var definition = ChannelPipeline.FromChannel(new("channel"), () => input.Reader)
            .Transform(new("text"), PipelineComponent.RuntimeOwned<IPipelineTransformer<int, string>>(
                (_, _) => ValueTask.FromResult(PipelineTransformer.FromFunc<int, string>(
                    (n, _) => ValueTask.FromResult(n.ToString())))))
            .ToChannel(output.Writer);
        await using var run = await definition.StartAsync(TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<ChannelClosedException>(() => run.Completion);
    }

    [Fact]
    public async Task AbortingBlockedRead_DoesNotCloseInput()
    {
        var input = Channel.CreateBounded<int>(1);
        var definition = ChannelPipeline.FromChannel(new("channel"), () => input.Reader).Build();
        await using var run = await definition.StartAsync(TestContext.Current.CancellationToken);
        await run.AbortAsync(TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.True(input.Writer.TryWrite(3));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task CancellationDuringWriteHandoff_DoesNotLeaveAnItemForTheNextReader(int capacity)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var input = Channel.CreateBounded<int>(1);
        var output = Channel.CreateBounded<int>(capacity);
        Assert.True(input.Writer.TryWrite(7));
        if (capacity > 0)
            Assert.True(output.Writer.TryWrite(1));
        var writer = new CancelDuringHandoffWriter(output.Writer, stop);
        var definition = ChannelPipeline.FromChannel(new("channel"), () => input.Reader).ToChannel(writer);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            definition.ConsumeAsync(stop.Token).WaitAsync(limit.Token));

        Assert.False(limit.IsCancellationRequested);
        Assert.True(writer.RegisteredBeforeCancellation);
        if (capacity > 0)
            Assert.Equal(1, await output.Reader.ReadAsync(limit.Token));
        Assert.False(output.Reader.TryRead(out _));
        var next = output.Reader.ReadAsync(limit.Token);
        Assert.True(output.Writer.TryWrite(42));
        Assert.Equal(42, await next);
        Assert.True(input.Writer.TryWrite(8));
    }

    [Fact]
    public async Task RendezvousWriter_CanMeetAReaderWaitingForAnItem()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var input = Channel.CreateBounded<int>(1);
        var output = Channel.CreateBounded<int>(0);
        Assert.True(input.Writer.TryWrite(42));
        input.Writer.Complete();
        var definition = ChannelPipeline.FromChannel(new("channel"), () => input.Reader).ToChannel(output.Writer);

        var ready = output.Reader.WaitToReadAsync(limit.Token);
        var work = definition.ConsumeAsync(limit.Token);
        Assert.True(await ready);
        Assert.True(output.Reader.TryRead(out var value));
        Assert.Equal(42, value);
        await work.WaitAsync(limit.Token);
        Assert.True(output.Writer.TryComplete());
    }

    [Theory]
    [InlineData(BoundedChannelFullMode.DropWrite, 42, 10, 20)]
    [InlineData(BoundedChannelFullMode.DropNewest, 20, 10, 42)]
    [InlineData(BoundedChannelFullMode.DropOldest, 10, 20, 42)]
    public async Task BorrowedWriter_AppliesDropPolicyExactlyOnce(
        BoundedChannelFullMode mode, int dropped, int first, int second)
    {
        var drops = new List<int>();
        var output = Channel.CreateBounded<int>(new BoundedChannelOptions(2) { FullMode = mode }, drops.Add);
        Assert.True(output.Writer.TryWrite(10));
        Assert.True(output.Writer.TryWrite(20));
        var input = Channel.CreateBounded<int>(1);
        Assert.True(input.Writer.TryWrite(42));
        input.Writer.Complete();
        var definition = ChannelPipeline.FromChannel(new("channel"), () => input.Reader).ToChannel(output.Writer);

        await definition.ConsumeAsync(TestContext.Current.CancellationToken);

        Assert.Equal([dropped], drops);
        Assert.True(output.Writer.TryComplete());
        Assert.Equal([first, second], await output.Reader.ReadAllAsync(TestContext.Current.CancellationToken)
            .ToArrayAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task BorrowedWriter_CancellationOnlyAffectsThePendingWrite()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var input = Channel.CreateBounded<int>(2);
        Assert.True(input.Writer.TryWrite(1));
        Assert.True(input.Writer.TryWrite(2));
        input.Writer.Complete();
        var writer = new RetainingWriter();
        var definition = ChannelPipeline.FromChannel(new("channel"), () => input.Reader).ToChannel(writer);

        var run = definition.ConsumeAsync(stop.Token);
        var pending = await writer.Pending.Task.WaitAsync(limit.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(limit.Token));

        Assert.True(pending.IsCancellationRequested);
        Assert.True(writer.Completed.CanBeCanceled);
        Assert.False(writer.Completed.IsCancellationRequested);
        Assert.NotEqual(writer.Completed, pending);
    }

    [Fact]
    public async Task WriterFaultAndThrowingCancellationCallback_KeepWriteFailureFirst()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var input = Channel.CreateBounded<int>(1);
        Assert.True(input.Writer.TryWrite(7));
        var writer = new FailingWriter(stop);
        var definition = ChannelPipeline.FromChannel(new("channel"), () => input.Reader).ToChannel(writer);

        var failure = await Assert.ThrowsAsync<AggregateException>(() =>
            definition.ConsumeAsync(stop.Token).WaitAsync(limit.Token));

        Assert.Collection(failure.Flatten().InnerExceptions,
            primary => Assert.Same(writer.WriteFailure, primary),
            secondary => Assert.Same(writer.CallbackFailure, secondary));
    }

    [Fact]
    public async Task InlineWriteCompletion_JoinsTheRestOfTheCancellationCallback()
    {
        using var stop = new CancellationTokenSource();
        var writer = new FailingWriter();
        var pending = BorrowedChannelWrite.WriteAsync(writer, 7, stop.Token).AsTask();
        Assert.False(pending.IsCompleted);

        await Task.Run(stop.Cancel, TestContext.Current.CancellationToken);

        var failure = await Assert.ThrowsAsync<AggregateException>(() =>
            pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Collection(failure.Flatten().InnerExceptions,
            primary => Assert.Same(writer.WriteFailure, primary),
            secondary => Assert.Same(writer.CallbackFailure, secondary));
    }

    private sealed class RetainingWriter : ChannelWriter<int>
    {
        public CancellationToken Completed { get; private set; }
        public TaskCompletionSource<CancellationToken> Pending { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool TryWrite(int item) => false;
        public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public override ValueTask WriteAsync(int item, CancellationToken cancellationToken = default)
        {
            if (item == 1)
            {
                Completed = cancellationToken;
                return ValueTask.CompletedTask;
            }

            Pending.SetResult(cancellationToken);
            return new ValueTask(Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        }
    }

    private sealed class FailingWriter(CancellationTokenSource? stop = null) : ChannelWriter<int>
    {
        public IOException WriteFailure { get; } = new("write");
        public InvalidOperationException CallbackFailure { get; } = new("callback");
        public override bool TryWrite(int item) => false;
        public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public override ValueTask WriteAsync(int item, CancellationToken cancellationToken = default)
        {
            // Deliberately allow an inline continuation before the callback throws.
            var pending = new TaskCompletionSource();
            cancellationToken.Register(() =>
            {
                pending.TrySetException(WriteFailure);
                throw CallbackFailure;
            });
            stop?.Cancel();
            return new ValueTask(pending.Task);
        }
    }

    private sealed class CancelDuringHandoffWriter(ChannelWriter<int> inner, CancellationTokenSource stop) : ChannelWriter<int>
    {
        public bool RegisteredBeforeCancellation { get; private set; }
        public override bool TryWrite(int item) => inner.TryWrite(item);
        public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default) =>
            inner.WaitToWriteAsync(cancellationToken);

        public override ValueTask WriteAsync(int item, CancellationToken cancellationToken = default)
        {
            // Force caller cancellation between entering WriteAsync and registering the blocked write.
            stop.Cancel();
            var pending = inner.WriteAsync(item, cancellationToken);
            RegisteredBeforeCancellation = !pending.IsCompleted && !cancellationToken.IsCancellationRequested;
            return pending;
        }
    }
}
