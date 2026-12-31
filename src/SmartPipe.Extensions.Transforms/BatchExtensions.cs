using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace SmartPipe.Extensions.Transforms;

/// <summary>Groups source values before admission to a pipeline.</summary>
public static class BatchExtensions
{
    /// <summary>Produces nonempty read-only batches in source order, including a final short batch on normal completion.</summary>
    /// <param name="source">A sequence supporting cooperative cancellation.</param>
    /// <param name="maxItems">Maximum number of items per batch.</param>
    /// <param name="maxDelay">Optional maximum collection interval from the first item, at least one millisecond.</param>
    /// <param name="timeProvider">Clock and timer provider for the collection interval.</param>
    /// <remarks>Cancellation or a source failure discards unissued items. A timed batch can leave one
    /// read pending. Disposal cancels and joins that read before releasing the enumerator.
    /// The delay excludes downstream backpressure. Membership is fixed, payloads are not cloned.</remarks>
    public static IAsyncEnumerable<IReadOnlyList<T>> BatchAsync<T>(
        this IAsyncEnumerable<T> source,
        int maxItems,
        TimeSpan? maxDelay = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ValidateBounds(maxItems, maxDelay);
        return maxDelay is null || maxItems == 1
            ? ReadByCount(source, maxItems)
            : ReadBounded(source, maxItems, long.MaxValue, null, maxDelay.Value, timeProvider ?? TimeProvider.System);
    }

    /// <summary>Groups values in order by item count, total size and an optional collection interval.</summary>
    /// <param name="source">A sequence supporting cooperative cancellation.</param>
    /// <param name="maxItems">Maximum number of items per batch, including zero-sized items.</param>
    /// <param name="maxSize">Maximum sum of sizes per batch, in the units returned by the selector.</param>
    /// <param name="sizeSelector">Measures each item once. For example, return its encoded size in bytes.</param>
    /// <param name="maxDelay">Optional interval starting with the first item of a batch, at least one millisecond.</param>
    /// <param name="timeProvider">Clock and timer provider for the collection interval.</param>
    /// <remarks>A full batch is emitted immediately. An item that would exceed the remaining size starts
    /// the following batch. The source may have one unissued item or one pending read. Only normal completion
    /// publishes a partial tail. The size limit excludes object overhead and any buffering in the source.</remarks>
    /// <exception cref="InvalidDataException">An item has a negative size or exceeds the entire batch limit.</exception>
    public static IAsyncEnumerable<IReadOnlyList<T>> BatchBySizeAsync<T>(
        this IAsyncEnumerable<T> source,
        int maxItems,
        long maxSize,
        Func<T, long> sizeSelector,
        TimeSpan? maxDelay = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(sizeSelector);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSize);
        ValidateBounds(maxItems, maxDelay);
        var clock = maxDelay is null || maxItems == 1 ? null : timeProvider ?? TimeProvider.System;
        return ReadBounded(source, maxItems, maxSize, sizeSelector, maxDelay.GetValueOrDefault(), clock);
    }

    private static void ValidateBounds(int maxItems, TimeSpan? maxDelay)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxItems);
        if (maxDelay is { } delay &&
            (delay < TimeSpan.FromMilliseconds(1) || delay > TimeSpan.FromMilliseconds(uint.MaxValue - 1L)))
            throw new ArgumentOutOfRangeException(nameof(maxDelay));
    }

    // The common count-only path needs no clock, lookahead or per-enumeration timer state.
    private static async IAsyncEnumerable<IReadOnlyList<T>> ReadByCount<T>(
        IAsyncEnumerable<T> source, int maxItems, [EnumeratorCancellation] CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var reader = source.GetAsyncEnumerator(ct);
        Exception? primary = null;
        try
        {
            var capacity = Math.Min(16, maxItems);
            while (true)
            {
                IReadOnlyList<T> batch;
                int count;
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (!await reader.MoveNextAsync().ConfigureAwait(false))
                    {
                        ct.ThrowIfCancellationRequested();
                        break;
                    }
                    ct.ThrowIfCancellationRequested();
                    count = 1;
                    if (maxItems == 1)
                    {
                        batch = [reader.Current];
                    }
                    else
                    {
                        var items = new T[capacity];
                        items[0] = reader.Current;
                        while (count < maxItems)
                        {
                            // Current can execute source code and trigger cancellation.
                            ct.ThrowIfCancellationRequested();
                            if (!await reader.MoveNextAsync().ConfigureAwait(false))
                                break;
                            ct.ThrowIfCancellationRequested();
                            if (count == items.Length)
                                Array.Resize(ref items, (int)Math.Min(maxItems, (long)count * 2));
                            items[count++] = reader.Current;
                        }
                        if (count < items.Length)
                            Array.Resize(ref items, count);
                        batch = Array.AsReadOnly(items);
                    }
                    ct.ThrowIfCancellationRequested();
                }
                catch (Exception failure)
                {
                    primary = failure;
                    throw;
                }

                yield return batch;
                if (count < maxItems)
                    yield break;
                capacity = maxItems;
            }
        }
        finally
        {
            await CloseAsync(reader, null, null, primary).ConfigureAwait(false);
        }
    }

    private static async IAsyncEnumerable<IReadOnlyList<T>> ReadBounded<T>(
        IAsyncEnumerable<T> source, int maxItems, long maxSize, Func<T, long>? sizeSelector,
        TimeSpan maxDelay, TimeProvider? clock, [EnumeratorCancellation] CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var lifetime = clock is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reader = source.GetAsyncEnumerator(lifetime?.Token ?? ct);
        var window = new BatchWindow<T>(reader, maxItems, maxSize, sizeSelector, maxDelay, clock);
        Exception? primary = null;
        try
        {
            while (!window.Finished)
            {
                IReadOnlyList<T>? batch;
                try
                {
                    batch = await window.ReadAsync(ct).ConfigureAwait(false);
                }
                catch (Exception failure)
                {
                    primary = failure;
                    throw;
                }
                if (batch is null)
                    break;
                yield return batch;
            }
        }
        finally
        {
            await CloseAsync(reader, window.Pending, lifetime, primary).ConfigureAwait(false);
        }
    }

    private sealed class BatchWindow<T>(
        IAsyncEnumerator<T> reader, int maxItems, long maxSize, Func<T, long>? sizeSelector,
        TimeSpan maxDelay, TimeProvider? clock)
    {
        private int _capacity;
        private (T Item, long Size)? _carry;
        public Task<bool>? Pending { get; private set; }
        public bool Finished { get; private set; }

        public async ValueTask<IReadOnlyList<T>?> ReadAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (_carry is null)
            {
                var first = Pending is null ? reader.MoveNextAsync() : new ValueTask<bool>(Pending);
                Pending = null;
                var hasFirst = await first.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!hasFirst)
                    return null;
            }

            var started = clock?.GetTimestamp() ?? 0;
            var (item, size) = _carry ?? Measure(reader.Current);
            _carry = null;
            var remainingSize = maxSize - size;
            if (maxItems == 1 || remainingSize == 0)
            {
                // A full first item needs no lookahead or buffer based on the previous group.
                ct.ThrowIfCancellationRequested();
                return [item];
            }
            var items = new T[_capacity == 0 ? Math.Min(maxItems, 16) : _capacity];
            items[0] = item;
            var count = 1;
            CancellationTokenSource? timer = null;
            try
            {
                Task? deadline = null;
                while (count < maxItems && remainingSize > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    if (clock is not null && clock.GetElapsedTime(started) >= maxDelay)
                        break;

                    var next = reader.MoveNextAsync();
                    if (clock is not null && !next.IsCompleted)
                    {
                        Pending = next.AsTask();
                        if (deadline is null)
                        {
                            var remainingTime = maxDelay - clock.GetElapsedTime(started);
                            if (remainingTime <= TimeSpan.Zero)
                                break;
                            timer = new CancellationTokenSource();
                            // System timers truncate fractional milliseconds.
                            var delay = TimeSpan.FromMilliseconds(Math.Ceiling(remainingTime.TotalMilliseconds));
                            deadline = Task.Delay(delay, clock, timer.Token);
                        }
                        if (await Task.WhenAny(Pending, deadline).ConfigureAwait(false) == deadline)
                            break;

                        next = new ValueTask<bool>(Pending);
                        Pending = null;
                    }

                    if (!await next.ConfigureAwait(false))
                    {
                        Finished = true;
                        break;
                    }
                    ct.ThrowIfCancellationRequested();
                    if (clock is not null && clock.GetElapsedTime(started) >= maxDelay)
                    {
                        // A synchronous read may also cross the deadline. Preserve Current.
                        Pending = Task.FromResult(true);
                        break;
                    }

                    var measured = Measure(reader.Current);
                    if (measured.Size > remainingSize)
                    {
                        _carry = measured;
                        break;
                    }
                    remainingSize -= measured.Size;
                    if (count == items.Length)
                        Array.Resize(ref items, (int)Math.Min(maxItems, (long)count * 2));
                    items[count++] = measured.Item;
                }
            }
            finally
            {
                timer?.Cancel();
                timer?.Dispose();
            }

            _capacity = count;
            if (count < items.Length)
                Array.Resize(ref items, count);
            ct.ThrowIfCancellationRequested();
            return Array.AsReadOnly(items);
        }

        private (T Item, long Size) Measure(T item)
        {
            var size = sizeSelector?.Invoke(item) ?? 0;
            if (size < 0 || size > maxSize)
                throw new InvalidDataException("A batch item size must be between zero and maxSize.");
            return (item, size);
        }
    }

    private static async ValueTask CloseAsync<T>(
        IAsyncEnumerator<T> reader, Task<bool>? pending, CancellationTokenSource? lifetime, Exception? primary)
    {
        List<Exception>? failures = null;
        if (pending is not null && lifetime is not null)
        {
            try
            {
                if (!pending.IsCompleted)
                    await lifetime.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                (failures ??= []).Add(failure);
            }

            try
            {
                await pending.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                // Early exit cancels the owned read. Always join it before disposal.
            }
            catch (Exception failure)
            {
                (failures ??= []).Insert(0, failure);
            }
        }

        try
        {
            await reader.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            (failures ??= []).Add(failure);
        }

        if (failures is null)
            return;
        if (primary is not null)
            failures.Insert(0, primary);
        if (failures.Count == 1)
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        throw new AggregateException("Batch enumeration and cleanup failed.", failures);
    }
}
