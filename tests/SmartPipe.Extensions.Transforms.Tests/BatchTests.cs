using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using SmartPipe.Core;

namespace SmartPipe.Extensions.Transforms.Tests;

public sealed class BatchTests
{
    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(0, 3)]
    [InlineData(1, 3)]
    [InlineData(6, 3)]
    [InlineData(7, 3)]
    [InlineData(4, 1)]
    public async Task SizeAndNaturalCompletion_PreserveMembership(int count, int size)
    {
        foreach (var delay in new TimeSpan?[] { null, Delay })
        {
            var values = Enumerable.Range(1, count);
            var batches = await values.ToAsyncEnumerable().BatchAsync(size, delay)
                .ToListAsync(TestContext.Current.CancellationToken);
            Assert.Equal((count + size - 1) / size, batches.Count);
            Assert.Equal(values, batches.SelectMany(batch => batch));
            foreach (var batch in batches)
            {
                Assert.InRange(batch.Count, 1, size);
                Assert.Throws<NotSupportedException>(() => ((IList<int>)batch)[0] = 100);
            }
        }
    }

    [Fact]
    public async Task PreCancelledEnumeration_DoesNotStartTheSource()
    {
        var started = false;
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        async IAsyncEnumerable<int> Source()
        {
            started = true;
            await Task.Yield();
            yield return 7;
        }

        await using var reader = Source().BatchAsync(8).GetAsyncEnumerator(cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.MoveNextAsync().AsTask());
        Assert.False(started);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public async Task CancellationAsReadCompletes_DoesNotPublishAFullOrPartialBatch(int size, bool timed)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var disposed = false;
        async IAsyncEnumerable<int> Source([EnumeratorCancellation] CancellationToken ct = default)
        {
            try
            {
                if (size != 1)
                    yield return 1;
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
                cts.Cancel();
                yield return 2;
            }
            finally
            {
                disposed = true;
            }
        }

        await using var reader = Source(TestContext.Current.CancellationToken).BatchAsync(size, timed ? Delay : null)
            .GetAsyncEnumerator(cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.MoveNextAsync().AsTask());
        Assert.True(disposed);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task CancellationWhileAccessingCurrent_DoesNotStartAnotherRead(int cancelAt, bool timed)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var source = new CancelOnCurrent(cts, cancelAt);
        await using var reader = source.BatchAsync(4, timed ? Delay : null, new FakeTimeProvider())
            .GetAsyncEnumerator(cts.Token);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.MoveNextAsync().AsTask());
        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.Equal(cancelAt, source.Reads);
        Assert.Equal(1, source.Disposals);
    }

    private sealed class CancelOnCurrent(CancellationTokenSource cts, int cancelAt) : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        public int Reads { get; private set; }
        public int Disposals { get; private set; }
        public int Current
        {
            get
            {
                if (Reads == cancelAt)
                    cts.Cancel();
                return Reads;
            }
        }

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;
        public ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(++Reads <= 4);

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceAndDisposeFailures_KeepTheReadErrorFirst(bool timed)
    {
        var source = new DualFaultSource();
        await using var reader = source.BatchAsync(3, timed ? Delay : null)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<AggregateException>(() => reader.MoveNextAsync().AsTask());
        Assert.Collection(error.InnerExceptions,
            failure => Assert.Same(source.ReadFailure, failure),
            failure => Assert.Same(source.DisposeFailure, failure));
        Assert.Equal(1, source.Disposals);
    }

    private sealed class DualFaultSource : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        private bool _yielded;
        public int Current => 1;
        public int Disposals { get; private set; }
        public IOException ReadFailure { get; } = new("read failed");
        public InvalidOperationException DisposeFailure { get; } = new("dispose failed");
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;

        public ValueTask<bool> MoveNextAsync()
        {
            if (_yielded)
                return ValueTask.FromException<bool>(ReadFailure);
            _yielded = true;
            return ValueTask.FromResult(true);
        }

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return ValueTask.FromException(DisposeFailure);
        }
    }

    [Fact]
    public async Task Deadline_EmitsWithoutWaitingForNextItem_AndReusesPendingRead()
    {
        var clock = new FakeTimeProvider();
        var input = Channel.CreateUnbounded<int>();
        input.Writer.TryWrite(1);
        await using var reader = input.Reader.ReadAllAsync(TestContext.Current.CancellationToken).BatchAsync(3, Delay, clock)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);
        var first = reader.MoveNextAsync().AsTask();
        clock.Advance(Delay - TimeSpan.FromMilliseconds(1));
        Assert.False(first.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(await first.WaitAsync(TestContext.Current.CancellationToken));
        Assert.Equal([1], reader.Current);

        input.Writer.TryWrite(2);
        input.Writer.TryWrite(3);
        input.Writer.TryComplete();
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal([2, 3], reader.Current);
        Assert.False(await reader.MoveNextAsync());
    }

    [Fact]
    public async Task ItemAtDeadline_StartsNextBatchEvenWhenReadCompletesSynchronously()
    {
        var clock = new FakeTimeProvider();
        async IAsyncEnumerable<int> Source()
        {
            yield return 1;
            clock.Advance(Delay);
            yield return 2;
            await Task.CompletedTask;
        }

        var batches = await Source().BatchAsync(4, Delay, clock).ToListAsync(TestContext.Current.CancellationToken);
        Assert.Collection(batches, first => Assert.Equal([1], first), last => Assert.Equal([2], last));
    }

    [Fact]
    public async Task CancellationWhileWaiting_DoesNotEmitPartialBatch()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var input = Channel.CreateUnbounded<int>();
        input.Writer.TryWrite(1);
        await using var reader = input.Reader.ReadAllAsync(cts.Token).BatchAsync(3, Delay, new FakeTimeProvider())
            .GetAsyncEnumerator(cts.Token);
        var next = reader.MoveNextAsync().AsTask();
        Assert.False(next.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
    }

    [Fact]
    public async Task EarlyExit_CancelsAndJoinsTheOutstandingRead()
    {
        var clock = new FakeTimeProvider();
        var closed = false;
        async IAsyncEnumerable<int> Source([EnumeratorCancellation] CancellationToken ct = default)
        {
            try
            {
                yield return 7;
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            finally
            {
                closed = true;
            }
        }

        await using (var reader = Source(TestContext.Current.CancellationToken).BatchAsync(2, Delay, clock)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken))
        {
            var first = reader.MoveNextAsync().AsTask();
            clock.Advance(Delay);
            Assert.True(await first.WaitAsync(TestContext.Current.CancellationToken));
            Assert.False(closed);
        }
        Assert.True(closed);
    }

    [Fact]
    public async Task SourceTimeout_PropagatesWithoutPublishingPartialBatch()
    {
        var input = Channel.CreateUnbounded<int>();
        input.Writer.TryWrite(1);
        await using var reader = input.Reader.ReadAllAsync(TestContext.Current.CancellationToken).BatchAsync(3, Delay, new FakeTimeProvider())
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);
        var first = reader.MoveNextAsync().AsTask();
        var failure = new TimeoutException("provider");
        input.Writer.TryComplete(failure);
        Assert.Same(failure, await Assert.ThrowsAsync<TimeoutException>(() => first));
    }

    [Fact]
    public async Task Drain_FinishesAdmittedBatchWithoutPublishingUnadmittedTail()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var collectingTail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<int> Source([EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return 1;
            yield return 2;
            yield return 3;
            collectingTail.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }

        var definition = TransformPipeline.FromAsyncEnumerable(
            new PipelineKey("batch-drain"), () => Source().BatchAsync(2, Delay, new FakeTimeProvider()))
            .WithRuntimeOptions(new PipelineRuntimeOptions { InputCapacity = 1, OutputCapacity = 1 })
            .Build();
        await using var run = await definition.StartAsync(limit.Token);
        await collectingTail.Task.WaitAsync(limit.Token);
        var first = await run.Outputs.ReadAsync(limit.Token);
        Assert.Equal([1, 2], first.Result.Value);
        await run.DrainAsync(TimeSpan.FromSeconds(10), limit.Token);
        await run.Completion;
        Assert.False(run.Outputs.TryRead(out _));
    }

    [Fact]
    public void InvalidBounds_FailBeforeEnumeration()
    {
        var input = AsyncEnumerable.Empty<int>();
        Assert.Throws<ArgumentOutOfRangeException>(() => input.BatchAsync(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => input.BatchAsync(1, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => input.BatchAsync(2, TimeSpan.MaxValue));
    }
}
