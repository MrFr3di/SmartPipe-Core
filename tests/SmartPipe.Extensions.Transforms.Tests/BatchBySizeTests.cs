using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;

namespace SmartPipe.Extensions.Transforms.Tests;

public sealed class BatchBySizeTests
{
    [Theory]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    [InlineData(512, 1)]
    public async Task SingleItemBatches_AreIndependentReadOnlySnapshots(int itemLimit, int weight)
    {
        var items = Enumerable.Range(1, 9).Select(i => new object()).ToArray();
        var measured = 0;
        var batches = await items.ToAsyncEnumerable()
            .BatchBySizeAsync(itemLimit, 1, _ => { measured++; return weight; })
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(items.Length, measured);
        Assert.Equal(items.Length, batches.Count);
        for (var index = 0; index < items.Length; index++)
        {
            var batch = batches[index];
            Assert.Same(items[index], Assert.Single(batch));
            Assert.Throws<NotSupportedException>(() => ((IList<object>)batch)[0] = new object());
        }
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(512, 1)]
    public async Task SingleItemBatch_CancellationDuringMeasurementDiscardsTheItem(int itemLimit, int weight)
    {
        using var cancel = new CancellationTokenSource();
        var input = new[] { "only" }.ToAsyncEnumerable();
        await using var reader = input.BatchBySizeAsync(itemLimit, 1, _ =>
        {
            cancel.Cancel();
            return weight;
        }).GetAsyncEnumerator(cancel.Token);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.MoveNextAsync().AsTask());
        Assert.Equal(cancel.Token, error.CancellationToken);
    }

    [Fact]
    public async Task WholeSizeItem_BetweenFullBatchesPreservesLookaheadAndTail()
    {
        int[] input = [1, 2, 1, 4, 3, 4, 1, 2, 1, 2];
        var measured = new List<int>();
        var groups = await input.ToAsyncEnumerable()
            .BatchBySizeAsync(32, 4, item => { measured.Add(item); return item; })
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(input, measured);
        Assert.Equal([3, 1, 1, 1, 3, 1], groups.Select(batch => batch.Count));
        Assert.Equal(input, groups.SelectMany(batch => batch));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeededSizes_PreserveMembershipAndMeasureEachItemOnce(bool timed)
    {
        var random = new Random(2401);
        var clock = new FakeTimeProvider();
        var ct = TestContext.Current.CancellationToken;
        for (var trial = 0; trial < 80; trial++)
        {
            var limit = random.Next(1, 200);
            var count = random.Next(1, 32);
            var sizes = Enumerable.Range(0, random.Next(140)).Select(_ => random.Next(limit + 1)).ToArray();
            var measured = new List<int>();
            var batches = await Enumerable.Range(0, sizes.Length).ToAsyncEnumerable()
                .BatchBySizeAsync(count, limit, id =>
                {
                    measured.Add(id);
                    return sizes[id];
                }, timed ? TimeSpan.FromSeconds(5) : null, clock).ToListAsync(ct);
            Assert.Equal(Enumerable.Range(0, sizes.Length), measured);
            Assert.Equal(measured, batches.SelectMany(batch => batch));
            foreach (var batch in batches)
            {
                Assert.InRange(batch.Count, 1, count);
                var size = batch.Sum(id => sizes[id]);
                Assert.InRange(size, 0, limit);
                var next = batch[^1] + 1;
                if (next < sizes.Length && batch.Count < count && size < limit)
                    Assert.True(size + sizes[next] > limit);
                Assert.Throws<NotSupportedException>(() => ((IList<int>)batch)[0] = 100);
            }
        }
    }

    [Fact]
    public async Task LimitsNearLongMaxValue_DoNotOverflowOrPreallocateTheMaximumCount()
    {
        long[] sizes = [long.MaxValue - 1, 1, 4, long.MaxValue - 2, 0, 3];
        var batches = await sizes.ToAsyncEnumerable()
            .BatchBySizeAsync(int.MaxValue, long.MaxValue, value => value)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Collection(batches, first => Assert.Equal(sizes[..2], first),
            second => Assert.Equal([4L], second),
            third => Assert.Equal(sizes[3..5], third),
            last => Assert.Equal([3L], last));
    }

    [Fact]
    public async Task ExactLimit_DoesNotRequestAnotherItemUntilConsumerResumes()
    {
        var reads = 0;
        async IAsyncEnumerable<int> Read()
        {
            for (var n = 0; n < 4; n++)
            {
                reads++;
                yield return 2;
            }
            await Task.CompletedTask;
        }

        await using var items = Read().BatchBySizeAsync(10, 4, n => n)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Assert.True(await items.MoveNextAsync());
        Assert.Equal(2, reads);
        Assert.Equal([2, 2], items.Current);
        Assert.True(await items.MoveNextAsync());
        Assert.Equal(4, reads);
        Assert.False(await items.MoveNextAsync());
    }

    [Fact]
    public async Task SizeRemainder_StartsANewDeadlineAndSurvivesBackpressure()
    {
        var clock = new FakeTimeProvider();
        var interval = TimeSpan.FromSeconds(2);
        var ct = TestContext.Current.CancellationToken;
        var source = Channel.CreateUnbounded<int>();
        source.Writer.TryWrite(3);
        source.Writer.TryWrite(4);
        var calls = 0;
        await using var reader = source.Reader.ReadAllAsync(ct)
            .BatchBySizeAsync(4, 5, n => { calls++; return n; }, interval, clock)
            .GetAsyncEnumerator(ct);
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal([3], reader.Current);
        clock.Advance(TimeSpan.FromMinutes(5));
        var second = reader.MoveNextAsync().AsTask();
        clock.Advance(interval - TimeSpan.FromMilliseconds(1));
        Assert.False(second.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(await second.WaitAsync(ct));
        Assert.Equal([4], reader.Current);
        source.Writer.TryWrite(5);
        source.Writer.TryComplete();
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal([5], reader.Current);
        Assert.False(await reader.MoveNextAsync());
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(5)]
    public async Task InvalidSize_DoesNotFlushPendingItemsOrEchoInput(int invalidSize)
    {
        var source = new[] { "safe", "confidential" }.ToAsyncEnumerable();
        await using var reader = source.BatchBySizeAsync(10, 4, item => item == "safe" ? 1 : invalidSize)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => reader.MoveNextAsync().AsTask());
        Assert.DoesNotContain("confidential", error.Message);
    }

    [Fact]
    public async Task CancellationWhileItemIsCarried_DiscardsItAndReleasesEnumerator()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var disposed = false;
        async IAsyncEnumerable<int> Read([EnumeratorCancellation] CancellationToken ct)
        {
            try
            {
                yield return 2;
                yield return 3;
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            finally
            {
                disposed = true;
            }
        }

        await using var reader = Read(cts.Token).BatchBySizeAsync(3, 4, n => n).GetAsyncEnumerator(cts.Token);
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal([2], reader.Current);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.MoveNextAsync().AsTask());
        Assert.True(disposed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SelectorAndDisposeFailure_KeepBothOriginalErrorsAndNeverEmitThePartialBatch(bool timed)
    {
        var selection = new FormatException("selector");
        var cleanup = new IOException("dispose");
        var measurements = 0;
        var source = Values().BatchBySizeAsync(4, 8, item =>
        {
            measurements++;
            return item == 1 ? 1 : throw selection;
        }, timed ? TimeSpan.FromMinutes(1) : null);

        await using var reader = source.GetAsyncEnumerator(TestContext.Current.CancellationToken);
        var failure = await Assert.ThrowsAsync<AggregateException>(() => reader.MoveNextAsync().AsTask());
        Assert.Equal([selection, cleanup], failure.InnerExceptions);
        Assert.Equal(2, measurements);

        async IAsyncEnumerable<int> Values()
        {
            try
            {
                yield return 1;
                yield return 2;
            }
            finally
            {
                await Task.Yield();
                throw cleanup;
            }
        }
    }

    [Fact]
    public async Task CancellationInsideSelector_DoesNotPublishAFullBatch()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var measured = 0;
        var source = Enumerable.Range(1, 3).ToAsyncEnumerable().BatchBySizeAsync(3, 2, _ =>
        {
            if (++measured == 2)
                cts.Cancel();
            return 1;
        });
        await using var reader = source.GetAsyncEnumerator(cts.Token);
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.MoveNextAsync().AsTask());
        Assert.Equal(cts.Token, cancelled.CancellationToken);
        Assert.Equal(2, measured);
    }

    [Fact]
    public void InvalidConfiguration_FailsBeforeEnumeration()
    {
        var input = AsyncEnumerable.Empty<int>();
        Assert.Throws<ArgumentNullException>(() => input.BatchBySizeAsync(1, 1, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => input.BatchBySizeAsync(0, 1, n => n));
        Assert.Throws<ArgumentOutOfRangeException>(() => input.BatchBySizeAsync(1, 0, n => n));
        Assert.Throws<ArgumentOutOfRangeException>(() => input.BatchBySizeAsync(1, 1, n => n, TimeSpan.Zero));
    }
}
