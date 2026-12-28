using SmartPipe.Core;

namespace SmartPipe.Testing;

/// <summary>Collects at most the specified number of original envelopes for assertions.</summary>
/// <remarks>Each successful write consumes one slot. Overflow fails the write.
/// Snapshots remain available after the run. Use a fresh sink for each test.</remarks>
public sealed class RecordingSink<T> : IPipelineSink<T>
{
    private readonly BoundedRecording<ProcessingEnvelope<T>> _items;

    /// <summary>Creates a sink with a positive recording limit.</summary>
    public RecordingSink(int maxItems)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxItems, 1);
        _items = new(maxItems);
    }

    /// <summary>Returns a read-only copy in write order. Payloads are retained by reference.</summary>
    public IReadOnlyList<ProcessingEnvelope<T>> Snapshot() => _items.Snapshot();

    /// <inheritdoc />
    public ValueTask InitializeAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask WriteAsync(ProcessingEnvelope<T> envelope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ct.ThrowIfCancellationRequested();
        if (!_items.TryRecord(envelope))
            throw new InvalidOperationException("The recording sink exceeded its item limit.");
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Records the first delivered events and counts subsequent events without faulting the run.</summary>
/// <remarks>May retain original exceptions and application data. For tests only.
/// Events dropped before dispatch are visible only through the runtime's own counters.</remarks>
public sealed class RecordingObserver : IPipelineObserver
{
    private readonly BoundedRecording<PipelineEvent> _events;
    private long _overflowCount;

    /// <summary>Creates an observer with a positive recording limit.</summary>
    public RecordingObserver(int maxEvents)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEvents, 1);
        _events = new(maxEvents);
    }

    /// <summary>Gets the number of delivered events beyond the recording limit.</summary>
    public long OverflowCount => Interlocked.Read(ref _overflowCount);

    /// <summary>Returns a read-only copy of the events in recording order.</summary>
    public IReadOnlyList<PipelineEvent> Snapshot() => _events.Snapshot();

    /// <inheritdoc />
    public ValueTask OnEventAsync(PipelineEvent pipelineEvent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pipelineEvent);
        ct.ThrowIfCancellationRequested();
        if (!_events.TryRecord(pipelineEvent))
            Interlocked.Increment(ref _overflowCount);
        return ValueTask.CompletedTask;
    }
}

internal sealed class BoundedRecording<T>
{
    private readonly Lock _gate = new();
    private readonly List<T> _items = [];
    private readonly int _limit;

    internal BoundedRecording(int maxItems) => _limit = maxItems;

    internal bool TryRecord(T item)
    {
        lock (_gate)
        {
            if (_items.Count == _limit)
                return false;

            _items.Add(item);
            return true;
        }
    }

    internal IReadOnlyList<T> Snapshot()
    {
        lock (_gate)
            return Array.AsReadOnly(_items.ToArray());
    }
}
