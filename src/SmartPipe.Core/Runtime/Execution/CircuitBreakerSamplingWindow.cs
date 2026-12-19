#nullable enable

namespace SmartPipe.Core;

internal readonly record struct CircuitWindowStatistics(long Total, long Failures);

internal interface ICircuitBreakerSamplingWindow
{
    // Share the transition lock so a clock callback never inverts the lock order.
    Lock Gate { get; }
    CircuitWindowStatistics AddSample(bool isSuccess);
    CircuitWindowStatistics ExpireAndGetStatistics();
    CircuitWindowStatistics GetStatistics();
    void Reset();
}

internal sealed class ExactCircuitBreakerSamplingWindow(TimeSpan samplingDuration, ICircuitBreakerTimeSource timeSource)
    : ICircuitBreakerSamplingWindow
{
    // Prefix counts make removing a range independent of its number of failures.
    // Differences are bounded by the array length, even if the sequence wraps.
    private readonly record struct Sample(long Timestamp, long FailuresBefore);
    private Sample[] _samples = [];
    private int _head, _count, _version, _resetVersion;
    private long _failureSequence;
    private bool _ordered = true;
    public Lock Gate { get; } = new();

    public CircuitWindowStatistics AddSample(bool isSuccess)
    {
        // The breaker already holds this gate across sampling and state publication.
        if (Gate.IsHeldByCurrentThread) return AddUnderLock(isSuccess);
        lock (Gate) return AddUnderLock(isSuccess);
    }

    private CircuitWindowStatistics AddUnderLock(bool isSuccess)
    {
        var generation = _resetVersion;
        var now = timeSource.GetTimestamp();
        if (generation != _resetVersion) return default;
        // A nested observation can finish cleanup itself. Only a reset
        // invalidates the outcome being registered by the outer operation.
        Expire(now, _version);
        if (generation != _resetVersion) return default;

        if (_count == _samples.Length)
            Grow();
        if (_count != 0 && now < At(_count - 1).Timestamp)
            _ordered = false;
        _samples[Index(_count)] = new Sample(now, _failureSequence);
        _count++;
        _version++;
        if (!isSuccess) _failureSequence = unchecked(_failureSequence + 1);
        return Statistics();
    }

    private int Index(int offset)
    {
        var index = (uint)_head + (uint)offset;
        return (int)(index < _samples.Length ? index : index - (uint)_samples.Length);
    }

    private Sample At(int offset) => _samples[Index(offset)];

    private void Grow()
    {
        var capacity = _samples.Length == 0 ? 4 : (int)Math.Min(Array.MaxLength, 2L * _samples.Length);
        if (capacity <= _count) throw new OutOfMemoryException();
        var next = new Sample[capacity];
        var first = _count - _head; // Growth only occurs when the ring is full.
        Array.Copy(_samples, _head, next, 0, first);
        Array.Copy(_samples, 0, next, first, _head);
        _samples = next;
        _head = 0;
    }

    public CircuitWindowStatistics ExpireAndGetStatistics()
    {
        lock (Gate)
        {
            var version = _version;
            var now = timeSource.GetTimestamp();
            if (_version == version) Expire(now, version);
            return Statistics();
        }
    }

    private bool Expired(int offset, long now) =>
        timeSource.GetElapsedTime(At(offset).Timestamp, now) > samplingDuration;

    private void Expire(long now, int version)
    {
        if (_count == 0 || !Expired(0, now)) return;
        if (_version != version) return;

        // The usual steady-state case expires just one sample. Only search
        // for the cutoff when a second sample is also expired.
        var expired = 1;
        if (_count > 1 && Expired(1, now))
        {
            if (_version != version) return;
            expired = 2;
            if (!_ordered)
            {
                // A legacy UTC clock can regress. Preserve FIFO prefix semantics.
                while (expired < _count && Expired(expired, now))
                {
                    if (_version != version) return;
                    expired++;
                }
            }
            else if (expired < _count)
            {
                var lastExpired = Expired(_count - 1, now);
                if (_version != version) return;
                var high = _count - 1;
                if (lastExpired) expired = _count;
                while (expired < high)
                {
                    var mid = expired + (high - expired) / 2;
                    if (Expired(mid, now)) expired = mid + 1;
                    else high = mid;
                    if (_version != version) return;
                }
            }
        }
        if (_version != version) return;
        _version++;
        if (expired == _count)
            Clear();
        else
        {
            _head = Index(expired);
            _count -= expired;
        }
    }

    private CircuitWindowStatistics Statistics() => _count == 0
        ? default
        : new(_count, unchecked(_failureSequence - _samples[_head].FailuresBefore));

    public CircuitWindowStatistics GetStatistics()
    {
        lock (Gate) return Statistics();
    }

    internal long RetainedStorageBytes
    {
        get { lock (Gate) return (long)_samples.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<Sample>(); }
    }

    private void Clear()
    {
        _head = _count = 0;
        _failureSequence = 0;
        _ordered = true;
        // Keep small reusable rings, release peak-sized buffers after a long idle.
        if (_samples.Length > 4096) _samples = [];
    }

    public void Reset()
    {
        lock (Gate)
        {
            _resetVersion++;
            _version++;
            Clear();
        }
    }
}

internal sealed class BucketedCircuitBreakerSamplingWindow : ICircuitBreakerSamplingWindow
{
    private struct Bucket
    {
        public long Sequence, Total, Failures;
    }

    private readonly Bucket[] _buckets;
    public Lock Gate { get; } = new();
    private int _resetVersion;
    private readonly long _durationTicks, _widthTicks;
    private readonly ICircuitBreakerTimeSource _time;
    private bool _initialized;
    private long _origin, _lastElapsed, _nextToExpire, _total, _failures;

    public BucketedCircuitBreakerSamplingWindow(TimeSpan samplingDuration, int bucketCount, ICircuitBreakerTimeSource timeSource)
    {
        if (samplingDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(samplingDuration));
        if (bucketCount is < 2 or > 4096) throw new ArgumentOutOfRangeException(nameof(bucketCount));
        _time = timeSource ?? throw new ArgumentNullException(nameof(timeSource));
        _durationTicks = samplingDuration.Ticks;
        // Division and remainder avoid overflow at TimeSpan.MaxValue.
        _widthTicks = _durationTicks / bucketCount + (_durationTicks % bucketCount == 0 ? 0 : 1);
        _buckets = new Bucket[bucketCount + 1];
    }

    internal int StorageSlotCount => _buckets.Length;
    internal long RetainedStorageBytes => (long)_buckets.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<Bucket>();

    public CircuitWindowStatistics AddSample(bool isSuccess)
    {
        // The breaker already holds this gate across sampling and state publication.
        if (Gate.IsHeldByCurrentThread) return AddUnderLock(isSuccess);
        lock (Gate) return AddUnderLock(isSuccess);
    }

    private CircuitWindowStatistics AddUnderLock(bool isSuccess)
    {
        if (!TryReadElapsed(out var elapsed))
            return default;
        Expire(elapsed);
        var sequence = elapsed / _widthTicks;
        ref var bucket = ref _buckets[(int)(sequence % _buckets.Length)];
        if (bucket.Sequence != sequence)
        {
            _total -= bucket.Total;
            _failures -= bucket.Failures;
            bucket = new Bucket { Sequence = sequence };
        }
        var total = checked(_total + 1);
        var bucketTotal = checked(bucket.Total + 1);
        var failures = checked(_failures + (isSuccess ? 0 : 1));
        var bucketFailures = checked(bucket.Failures + (isSuccess ? 0 : 1));
        _total = total;
        _failures = failures;
        bucket.Total = bucketTotal;
        bucket.Failures = bucketFailures;
        return new CircuitWindowStatistics(_total, _failures);
    }

    public CircuitWindowStatistics ExpireAndGetStatistics()
    {
        lock (Gate)
        {
            if (TryReadElapsed(out var elapsed)) Expire(elapsed);
            return new CircuitWindowStatistics(_total, _failures);
        }
    }

    public CircuitWindowStatistics GetStatistics()
    {
        lock (Gate) return new CircuitWindowStatistics(_total, _failures);
    }

    private bool TryReadElapsed(out long elapsed)
    {
        // Either clock operation can reset the window while the lock is held.
        // Never publish the old origin or elapsed time into the new generation.
        var version = _resetVersion;
        elapsed = 0;
        var now = _time.GetTimestamp();
        if (version != _resetVersion) return false;
        if (!_initialized)
        {
            _origin = now;
            _initialized = true;
            return true;
        }
        elapsed = _time.GetElapsedTime(_origin, now).Ticks;
        if (version != _resetVersion) return false;
        if (elapsed < _lastElapsed) throw new InvalidOperationException("Bucketed sampling requires a monotonic time source.");
        _lastElapsed = elapsed;
        return true;
    }

    private void Expire(long elapsed)
    {
        // Keep the oldest partially overlapping bucket. Its temporal overhang
        // is less than one bucket width; its failure ratio contribution is unbounded.
        var oldestKept = elapsed >= _durationTicks ? (elapsed - _durationTicks) / _widthTicks : 0;
        if (oldestKept - _nextToExpire >= _buckets.Length)
        {
            Array.Clear(_buckets);
            _total = _failures = 0;
        }
        else
        {
            for (var sequence = _nextToExpire; sequence < oldestKept; sequence++)
            {
                ref var bucket = ref _buckets[(int)(sequence % _buckets.Length)];
                if (bucket.Sequence != sequence) continue;
                _total -= bucket.Total;
                _failures -= bucket.Failures;
                bucket = default;
            }
        }
        _nextToExpire = oldestKept;
    }

    public void Reset()
    {
        lock (Gate)
        {
            Array.Clear(_buckets);
            _resetVersion++;
            _initialized = false;
            _origin = _lastElapsed = _nextToExpire = _total = _failures = 0;
        }
    }
}
