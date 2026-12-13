using System.Threading.Channels;
using SmartPipe.Core;

namespace SmartPipe.Core.Tests.Engine;

public class WeightedInputQueueTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task WeightLimitBlocksBeforeCountLimit()
    {
        var queue = new WeightedInputQueue<int>(8, 10);
        await queue.WriteAsync(1, 7);
        var pending = queue.WriteAsync(2, 4).AsTask();
        Assert.False(pending.IsCompleted);
        Assert.Equal(7L, queue.ReservedWeight);
        Assert.Equal(1, queue.Count);

        Assert.True(queue.TryRead(out var first));
        Assert.Equal(1, first);
        await pending.WaitAsync(Watchdog);
        Assert.Equal(4L, queue.ReservedWeight);
        Assert.True(queue.TryRead(out var second));
        Assert.Equal(2, second);
        Assert.Equal(0L, queue.ReservedWeight);
        Assert.True(queue.TryComplete());
        await queue.Completion.WaitAsync(Watchdog);
    }

    [Fact]
    public async Task CountLimitBlocksEvenWhenWeightFits()
    {
        var queue = new WeightedInputQueue<int>(1, 100);
        await queue.WriteAsync(1, 1);
        var pending = queue.WriteAsync(2, 1).AsTask();
        Assert.False(pending.IsCompleted);
        Assert.Equal(1L, queue.ReservedWeight);
        Assert.True(queue.TryRead(out var first));
        Assert.Equal(1, first);
        await pending.WaitAsync(Watchdog);
        Assert.True(queue.TryRead(out var second));
        Assert.Equal(2, second);
        Assert.Equal(0L, queue.ReservedWeight);
    }

    [Fact]
    public async Task RejectsInvalidAndOversizedWeightsWithoutChangingQueue()
    {
        var queue = new WeightedInputQueue<int>(2, 5);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => queue.WriteAsync(1, 0).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => queue.WriteAsync(1, -1).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => queue.WriteAsync(1, 6).AsTask());
        Assert.Equal(0L, queue.ReservedWeight);
        Assert.Equal(0, queue.Count);
        await queue.WriteAsync(2, 5);
        Assert.True(queue.TryRead(out var item));
        Assert.Equal(2, item);
    }

    [Fact]
    public async Task LongMaxValueDoesNotOverflow()
    {
        var queue = new WeightedInputQueue<int>(2, long.MaxValue);
        await queue.WriteAsync(1, long.MaxValue - 1);
        await queue.WriteAsync(2, 1);
        Assert.Equal(long.MaxValue, queue.ReservedWeight);
        var pending = queue.WriteAsync(3, 2).AsTask();
        Assert.False(pending.IsCompleted);
        Assert.True(queue.TryRead(out var first));
        Assert.Equal(1, first);
        await pending.WaitAsync(Watchdog);
        Assert.Equal(3L, queue.ReservedWeight);
        Assert.True(queue.TryRead(out var second));
        Assert.True(queue.TryRead(out var third));
        Assert.Equal(2, second);
        Assert.Equal(3, third);
        Assert.Equal(0L, queue.ReservedWeight);
    }

    [Fact]
    public async Task CancellingBlockedWriterDoesNotReserveOrPoisonNextWrite()
    {
        var queue = new WeightedInputQueue<int>(2, 3);
        await queue.WriteAsync(1, 3);
        using var stop = new CancellationTokenSource();
        var pending = queue.WriteAsync(2, 1, stop.Token).AsTask();
        Assert.False(pending.IsCompleted);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Watchdog));
        Assert.Equal(3L, queue.ReservedWeight);
        Assert.True(queue.TryRead(out var item));
        Assert.Equal(1, item);
        await queue.WriteAsync(3, 2).AsTask().WaitAsync(Watchdog);
        Assert.True(queue.TryRead(out item));
        Assert.Equal(3, item);
        Assert.Equal(0L, queue.ReservedWeight);
    }

    [Fact]
    public async Task ClosingWakesBlockedWriterAndPreservesAcceptedItem()
    {
        var queue = new WeightedInputQueue<int>(2, 2);
        await queue.WriteAsync(1, 2);
        var pending = queue.WriteAsync(2, 1).AsTask();
        Assert.False(pending.IsCompleted);
        Assert.True(queue.TryComplete());
        Assert.False(queue.TryComplete());
        await Assert.ThrowsAsync<ChannelClosedException>(() => pending.WaitAsync(Watchdog));
        Assert.True(await queue.WaitToReadAsync());
        Assert.True(queue.TryRead(out var item));
        Assert.Equal(1, item);
        Assert.False(await queue.WaitToReadAsync());
        Assert.Equal(0L, queue.ReservedWeight);
        await queue.Completion.WaitAsync(Watchdog);
    }

    [Fact]
    public async Task FaultAndDiscardReleaseAllQueuedWeight()
    {
        var queue = new WeightedInputQueue<int>(3, 10);
        await queue.WriteAsync(1, 2);
        await queue.WriteAsync(1, 3);
        var pending = queue.WriteAsync(2, 6).AsTask();
        var error = new InvalidOperationException("source failed");
        Assert.True(queue.TryComplete(error));
        var closed = await Assert.ThrowsAsync<ChannelClosedException>(() => pending.WaitAsync(Watchdog));
        Assert.Same(error, closed.InnerException);
        queue.DiscardRemaining();
        queue.DiscardRemaining();
        Assert.Equal(0L, queue.ReservedWeight);
        Assert.Equal(0, queue.Count);
        var completionError = await Assert.ThrowsAsync<InvalidOperationException>(() => queue.Completion.WaitAsync(Watchdog));
        Assert.Same(error, completionError);
    }

    [Fact]
    public async Task ConcurrentProducerIsRejectedWithoutAffectingFirstWriter()
    {
        var queue = new WeightedInputQueue<int>(1, 1);
        await queue.WriteAsync(1, 1);
        var pending = queue.WriteAsync(2, 1).AsTask();
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.WriteAsync(3, 1).AsTask());
        Assert.True(queue.TryRead(out var first));
        Assert.Equal(1, first);
        await pending.WaitAsync(Watchdog);
        Assert.True(queue.TryRead(out var second));
        Assert.Equal(2, second);
        Assert.Equal(0L, queue.ReservedWeight);
    }

    [Fact]
    public async Task PreCancelledWriteAndInvalidCapacityDoNotConsumeWeight()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new WeightedInputQueue<int>(0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WeightedInputQueue<int>(1, 0));
        var queue = new WeightedInputQueue<int>(2, 4);
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queue.WriteAsync(1, 2, stop.Token).AsTask());
        Assert.Equal(0L, queue.ReservedWeight);
        Assert.Equal(0, queue.Count);
        await queue.WriteAsync(2, 4);
        Assert.True(queue.TryRead(out var item));
        Assert.Equal(2, item);
    }

    [Fact]
    public async Task CancellationRacingDequeueConservesEveryAcceptedItem()
    {
        for (var iteration = 0; iteration < 128; iteration++)
        {
            var queue = new WeightedInputQueue<int>(1, 1);
            await queue.WriteAsync(1, 1);
            using var stop = new CancellationTokenSource();
            var pending = queue.WriteAsync(2, 1, stop.Token).AsTask();
            Assert.False(pending.IsCompleted);

            var cancel = Task.Run(() => stop.Cancel());
            var read = Task.Run(() =>
            {
                Assert.True(queue.TryRead(out var first));
                Assert.Equal(1, first);
            });
            await Task.WhenAll(cancel, read).WaitAsync(Watchdog);

            var accepted = false;
            try
            {
                await pending.WaitAsync(Watchdog);
                accepted = true;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            Assert.Equal(accepted ? 1L : 0L, queue.ReservedWeight);
            Assert.Equal(accepted, queue.TryRead(out var second));
            if (accepted)
                Assert.Equal(2, second);
            Assert.True(queue.TryComplete());
            Assert.Equal(0L, queue.ReservedWeight);
            await queue.Completion.WaitAsync(Watchdog);
        }
    }

    [Fact]
    public async Task MultiReaderStressPreservesIdentitiesAndWeight()
    {
        const int count = 2000;
        var queue = new WeightedInputQueue<int>(11, 23);
        var seen = new int[count];
        using var stop = new CancellationTokenSource(Watchdog);
        var ct = stop.Token;
        var consumers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            while (await queue.WaitToReadAsync(ct))
            {
                while (queue.TryRead(out var item))
                {
                    Assert.InRange(item, 0, count - 1);
                    Assert.Equal(1, Interlocked.Increment(ref seen[item]));
                    Assert.InRange(queue.ReservedWeight, 0L, 23L);
                }
            }
        }, ct)).ToArray();

        try
        {
            for (var i = 0; i < count; i++)
            {
                await queue.WriteAsync(i, i % 7 + 1, ct);
                Assert.InRange(queue.ReservedWeight, 0L, 23L);
                Assert.InRange(queue.Count, 0, 11);
            }
        }
        finally
        {
            queue.TryComplete();
            await Task.WhenAll(consumers).WaitAsync(Watchdog);
        }
        Assert.All(seen, value => Assert.Equal(1, value));
        Assert.Equal(0L, queue.ReservedWeight);
        Assert.Equal(0, queue.Count);
        await queue.Completion.WaitAsync(Watchdog);
    }

    [Theory]
    [InlineData(1, 3)]
    [InlineData(4, 7)]
    [InlineData(7, 11)]
    public async Task DeterministicQueueOracleMatchesCountWeightAndFifo(int capacity, int budget)
    {
        var queue = new WeightedInputQueue<int>(capacity, budget);
        var expected = new Queue<(int Id, long Weight)>();
        var random = new Random(2602);
        long weight = 0;

        void ReadOne()
        {
            var next = expected.Dequeue();
            Assert.True(queue.TryRead(out var item));
            Assert.Equal(next.Id, item);
            weight -= next.Weight;
        }

        for (var id = 0; id < 500; id++)
        {
            if (expected.Count != 0 && random.Next(3) == 0)
                ReadOne();

            var nextWeight = random.Next(1, budget + 1);
            var pending = queue.WriteAsync(id, nextWeight).AsTask();
            var fits = expected.Count < capacity && nextWeight <= budget - weight;
            Assert.Equal(fits, pending.IsCompletedSuccessfully);
            while (expected.Count == capacity || nextWeight > budget - weight)
                ReadOne();

            await pending.WaitAsync(Watchdog);
            expected.Enqueue((id, nextWeight));
            weight += nextWeight;
            Assert.Equal(weight, queue.ReservedWeight);
            Assert.Equal(expected.Count, queue.Count);
        }

        Assert.True(queue.TryComplete());
        while (expected.Count != 0)
            ReadOne();
        Assert.Equal(0L, queue.ReservedWeight);
        Assert.Equal(0, queue.Count);
        await queue.Completion.WaitAsync(Watchdog);
    }
}
