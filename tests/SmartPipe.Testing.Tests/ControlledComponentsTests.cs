using System.Threading.Channels;
using SmartPipe.Core;

namespace SmartPipe.Testing.Tests;

public sealed class ControlledComponentsTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task ControlledSource_PreservesIdentityAndBackpressureUntilRead()
    {
        using var limit = new CancellationTokenSource(Deadline);
        await using var source = new ControlledSource<int>(1);
        var item = ProcessingEnvelope<int>.Create(42) with { Metadata = MetadataBag.Empty.Set("test", "one") };
        await source.WriteEnvelopeAsync(item, limit.Token);
        var blocked = source.WriteAsync(43, limit.Token).AsTask();
        Assert.False(blocked.IsCompleted);
        await using var reader = source.ReadEnvelopesAsync(limit.Token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        Assert.Same(item, reader.Current);
        await blocked.WaitAsync(limit.Token);
        Assert.True(source.TryComplete());
        Assert.False(source.TryComplete(new IOException()));
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(43, reader.Current.Payload);
        Assert.False(await reader.MoveNextAsync());
    }

    [Fact]
    public async Task ControlledSource_FaultFollowsAcceptedItemsAndSurvivesDisposal()
    {
        using var limit = new CancellationTokenSource(Deadline);
        var error = new IOException();
        var source = new ControlledSource<int>(1);
        await source.WriteAsync(5, limit.Token);
        Assert.True(source.TryComplete(error));
        await source.DisposeAsync();
        await using var reader = source.ReadEnvelopesAsync(limit.Token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(5, reader.Current.Payload);
        Assert.Same(error, await Assert.ThrowsAsync<IOException>(() => reader.MoveNextAsync().AsTask()));
    }

    [Fact]
    public async Task ControlledSource_DisposalUnblocksWriterAndCancellationDoesNotAcceptPendingWrite()
    {
        using var limit = new CancellationTokenSource(Deadline);
        using var cancel = new CancellationTokenSource();
        var source = new ControlledSource<int>(1);
        await source.WriteAsync(1, limit.Token);
        var pending = source.WriteAsync(2, cancel.Token).AsTask();
        cancel.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(limit.Token));
        Assert.Equal(cancel.Token, error.CancellationToken);
        var blocked = source.WriteAsync(3, limit.Token).AsTask();
        Assert.False(blocked.IsCompleted);
        await source.DisposeAsync();
        await Assert.ThrowsAsync<ChannelClosedException>(() => blocked.WaitAsync(limit.Token));
        Assert.Equal(1, Assert.Single(await SourceReader.ReadEnvelopesAsync(source, 1, limit.Token)).Payload);
    }

    [Fact]
    public async Task RecordingSink_SnapshotsDoNotChangeAndOverflowFailsTheWrite()
    {
        await using var sink = new RecordingSink<int>(2);
        var first = ProcessingEnvelope<int>.Create(42);
        await sink.WriteAsync(first);
        var snapshot = sink.Snapshot();
        await sink.WriteAsync(ProcessingEnvelope<int>.Create(43));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await sink.WriteAsync(first));
        Assert.Same(first, Assert.Single(snapshot));
        Assert.Equal([42, 43], sink.Snapshot().Select(item => item.Payload));
        Assert.Throws<NotSupportedException>(() => ((IList<ProcessingEnvelope<int>>)snapshot).Clear());
    }

    [Fact]
    public async Task RecordingObserver_ReportsConcurrentOverflowWithoutAffectingDispatch()
    {
        var observer = new RecordingObserver(maxEvents: 8);
        var first = new PipelineStartedEvent("test", "first", DateTimeOffset.UnixEpoch);
        await observer.OnEventAsync(first);
        var before = observer.Snapshot();
        await Parallel.ForAsync(1, 200, (i, ct) =>
            observer.OnEventAsync(first with { RunId = $"run-{i}" }, ct));

        Assert.Same(first, Assert.Single(before));
        var snapshot = observer.Snapshot();
        Assert.Equal(8, snapshot.Count);
        Assert.Equal(8, snapshot.Distinct().Count());
        Assert.Equal(192, observer.OverflowCount);
    }

    [Fact]
    public async Task BlockingSink_WaitsForReleaseAndAllowsSubsequentWrites()
    {
        using var limit = new CancellationTokenSource(Deadline);
        await using var sink = new BlockingSink<int>();
        var first = ProcessingEnvelope<int>.Create(1);
        var write = sink.WriteAsync(first, limit.Token).AsTask();
        Assert.Same(first, await sink.FirstWrite.WaitAsync(limit.Token));
        Assert.False(write.IsCompleted);
        sink.Release();
        sink.Release();
        await write.WaitAsync(limit.Token);
        await sink.WriteAsync(ProcessingEnvelope<int>.Create(2), limit.Token);
        Assert.Same(first, await sink.FirstWrite);
    }

    [Fact]
    public async Task BlockingSink_WriteCancellationDoesNotOpenTheGateAndDisposeUnblocksWaiters()
    {
        using var limit = new CancellationTokenSource(Deadline);
        using var cancel = new CancellationTokenSource();
        var sink = new BlockingSink<int>();
        var item = ProcessingEnvelope<int>.Create(42);
        var write = sink.WriteAsync(item, cancel.Token).AsTask();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(limit.Token));
        var pending = sink.WriteAsync(item, limit.Token).AsTask();
        Assert.False(pending.IsCompleted);
        await sink.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(limit.Token));
        var unused = new BlockingSink<int>();
        await unused.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => unused.FirstWrite.WaitAsync(limit.Token));
    }

    [Fact]
    public async Task FailingSource_IsLazyAndFailsAfterItsPrefix()
    {
        var error = new IOException("source");
        var calls = 0;
        await using var source = new FailingSource<int>(Prefix(), error);
        await using var reader = source.ReadEnvelopesAsync().GetAsyncEnumerator();
        Assert.Equal(0, calls);
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(7, reader.Current.Payload);
        Assert.Equal(1, calls);
        Assert.Same(error, await Assert.ThrowsAsync<IOException>(() => reader.MoveNextAsync().AsTask()));

        IEnumerable<int> Prefix()
        {
            calls++;
            yield return 7;
        }
    }

    [Fact]
    public async Task FailingSink_CountsAttemptsAndPreservesTheSuppliedError()
    {
        var error = new IOException("sink");
        await using var sink = new FailingSink<int>(error, successfulWrites: 1);
        var item = ProcessingEnvelope<int>.Create(42);
        await sink.WriteAsync(item);
        for (var i = 0; i < 2; i++)
            Assert.Same(error, await Assert.ThrowsAsync<IOException>(async () => await sink.WriteAsync(item)));
        Assert.Equal(3, sink.Attempts);
    }

    [Fact]
    public async Task PreCancellation_DoesNotChangeRecordedState()
    {
        var cancelled = new CancellationToken(canceled: true);
        var item = ProcessingEnvelope<int>.Create(1);
        await using var sink = new RecordingSink<int>(1);
        await using var failing = new FailingSink<int>(new IOException());
        await using var blocking = new BlockingSink<int>();
        await using var source = new FailingSource<int>([], new IOException());
        var observer = new RecordingObserver(1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await sink.WriteAsync(item, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await failing.WriteAsync(item, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await blocking.WriteAsync(item, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await observer.OnEventAsync(new PipelineStartedEvent("test", "first", DateTimeOffset.UnixEpoch), cancelled));
        await using var reader = source.ReadEnvelopesAsync(cancelled).GetAsyncEnumerator();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.MoveNextAsync().AsTask());
        Assert.Empty(sink.Snapshot());
        Assert.Empty(observer.Snapshot());
        Assert.Equal(0, failing.Attempts);
        Assert.False(blocking.FirstWrite.IsCompleted);
    }

    [Fact]
    public void Constructors_RejectInvalidBoundsAndNullDependencies()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RecordingSink<int>(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RecordingObserver(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ControlledSource<int>(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FailingSink<int>(new IOException(), -1));
        Assert.Throws<ArgumentNullException>(() => new FailingSink<int>(null!));
        Assert.Throws<ArgumentNullException>(() => new FailingSource<int>([], null!));
        Assert.Throws<ArgumentNullException>(() => new FailingSource<int>(null!, new IOException()));
    }
}
