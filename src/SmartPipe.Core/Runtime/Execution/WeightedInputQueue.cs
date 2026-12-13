#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;

namespace SmartPipe.Core;

/// <summary>
/// Lossless input queue with independent count and weight limits. Exactly one
/// producer may have a write in progress; multiple consumers are supported.
/// The weight represents queued items only, not active processing or heap size.
/// </summary>
internal sealed class WeightedInputQueue<T>
{
    private readonly Lock _gate = new();
    private readonly Channel<Entry> _channel;
    private readonly long _limit;
    private long _reserved;
    private TaskCompletionSource? _changed;
    private bool _completed;
    private Exception? _completionError;
    private int _writing;

    public WeightedInputQueue(int capacity, long limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        _limit = limit;
        _channel = Channel.CreateBounded<Entry>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = true,
            SingleReader = false,
            AllowSynchronousContinuations = false,
        });
    }

    public long ReservedWeight
    {
        get
        {
            lock (_gate)
                return _reserved;
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
                return _channel.Reader.Count;
        }
    }

    public Task Completion => _channel.Reader.Completion;

    public async ValueTask WriteAsync(T item, long weight, CancellationToken ct = default)
    {
        if (weight <= 0 || weight > _limit)
            throw new ArgumentOutOfRangeException(nameof(weight), weight, "Weight must be positive and no greater than the queue limit.");

        ct.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _writing, 1, 0) != 0)
            throw new InvalidOperationException("Only one input producer may write at a time.");

        try
        {
            while (true)
            {
                Task changed;
                lock (_gate)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_completed)
                        throw new ChannelClosedException(_completionError);

                    // The same gate protects TryRead and TryComplete. No reader
                    // can remove an entry before its weight is accounted for.
                    // Subtraction avoids overflow even for a long.MaxValue limit.
                    if (weight <= _limit - _reserved && _channel.Writer.TryWrite(new Entry(item, weight)))
                    {
                        _reserved += weight;
                        return;
                    }

                    _changed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    changed = _changed.Task;
                }

                await changed.WaitAsync(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_gate)
            {
                // A cancelled writer must not retain a ghost wait registration.
                _changed = null;
                Volatile.Write(ref _writing, 0);
            }
        }
    }

    public bool TryRead([MaybeNullWhen(false)] out T item)
    {
        lock (_gate)
        {
            if (!_channel.Reader.TryRead(out var entry))
            {
                item = default;
                return false;
            }

            _reserved -= entry.Weight;
            item = entry.Item;
            SignalChange();
            return true;
        }
    }

    public ValueTask<bool> WaitToReadAsync(CancellationToken ct = default) =>
        _channel.Reader.WaitToReadAsync(ct);

    public bool TryComplete(Exception? error = null)
    {
        lock (_gate)
        {
            if (_completed)
                return false;

            _completed = true;
            _completionError = error;
            var completed = _channel.Writer.TryComplete(error);
            SignalChange();
            return completed;
        }
    }

    // Only after closing the writer and joining all consumers. Release the
    // accounting for abandoned input without processing or disposing payloads.
    public void DiscardRemaining()
    {
        lock (_gate)
        {
            if (!_completed)
                throw new InvalidOperationException("Close the input before discarding remaining items.");

            while (_channel.Reader.TryRead(out var entry))
                _reserved -= entry.Weight;
        }
    }

    private void SignalChange()
    {
        var changed = _changed;
        _changed = null;
        changed?.TrySetResult();
    }

    private readonly record struct Entry(T Item, long Weight);
}
