#nullable enable

using System;
using System.Collections;
using System.Threading;

namespace SmartPipe.Core;

/// <summary>
/// Bloom-style filter for deduplication. False positives are possible; false negatives are not expected
/// for items that are still tracked by the filter.
/// </summary>
/// <remarks>
/// Non-TTL mode behaves like a standard non-deleting Bloom filter. TTL mode uses per-bit counters so
/// expiry of one item does not clear bits still held by another tracked item. Expiry uses elapsed
/// time. An entry is eligible for cleanup only when its age exceeds the TTL.
/// Each ContainsAndAdd call scans at most 512 ring positions before testing membership.
/// An expired entry may still produce a duplicate result until the backlog drains.
/// Idle time alone does not clear bits. A duplicate hit does not refresh its timestamp. TTL mode uses a bounded
/// ring sized from expected items; if unique IDs exceed that capacity inside the TTL window, older
/// entries may be evicted before TTL expiry. Public methods synchronize access to the internal bitset
/// and TTL counters.
/// </remarks>
public class DeduplicationFilter
{
    private const long MaxTtlEntryCount = 10_000_000;
    private const int MaxCleanupEntriesPerAdd = 512;

    private readonly BitArray? _bits;
    private readonly int[]? _ttlBitCounts;
    private readonly int _hashCount,
        _size;
    private long _itemsSeen;
    private readonly Lock _bitsLock = new(); // Serializes membership, ring eviction and cleanup.

    // TTL support: tracks when items were added, cleaned up on ContainsAndAdd
    private readonly TtlEntry[]? _ttlEntries;
    private readonly TimeSpan _ttl;
    private readonly TimeProvider _timeProvider;
    private long _ttlIndex; // Ring buffer index for TTL entries
    private long _ttlCleanupSequence = 1;

    /// <summary>Total items seen (incremented on every ContainsAndAdd call).</summary>
    public long ItemsSeen => Interlocked.Read(ref _itemsSeen);

    /// <summary>Create filter for expected items and false positive rate.</summary>
    /// <param name="expectedItems">Expected number of unique items (default: 1,000,000).</param>
    /// <param name="falsePositiveRate">Desired false positive rate (default: 0.001 = 0.1%).</param>
    /// <param name="ttl">Optional time-to-live. If set, elements are automatically removed after TTL expires.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when expectedItems is not positive, falsePositiveRate is outside (0, 1),
    /// or ttl is not positive.
    /// </exception>
    public DeduplicationFilter(
        long expectedItems = 1_000_000,
        double falsePositiveRate = 0.001,
        TimeSpan? ttl = null
    )
        : this(expectedItems, falsePositiveRate, ttl, TimeProvider.System)
    {
    }

    internal DeduplicationFilter(
        long expectedItems,
        double falsePositiveRate,
        TimeSpan? ttl,
        TimeProvider timeProvider
    )
    {
        if (expectedItems <= 0)
            throw new ArgumentOutOfRangeException(nameof(expectedItems), expectedItems, "Expected items must be greater than zero.");

        if (ttl.HasValue && ttl.Value <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(ttl), ttl, "TTL must be greater than zero.");

        if (double.IsNaN(falsePositiveRate) || falsePositiveRate <= 0 || falsePositiveRate >= 1)
            throw new ArgumentOutOfRangeException(
                nameof(falsePositiveRate),
                falsePositiveRate,
                "False positive rate must be greater than zero and less than one.");

        double bitSize = -expectedItems * Math.Log(falsePositiveRate) / (Math.Log(2) * Math.Log(2));
        if (!double.IsFinite(bitSize) || bitSize > int.MaxValue)
            throw new ArgumentOutOfRangeException(
                nameof(expectedItems),
                expectedItems,
                "Expected items and false positive rate require more bits than this filter supports.");

        _size = Math.Max(1024, (int)Math.Ceiling(bitSize));
        _hashCount = Math.Max(1, (int)(_size / (double)expectedItems * Math.Log(2)));
        _ttl = ttl.GetValueOrDefault();
        _timeProvider = timeProvider;

        if (!ttl.HasValue)
        {
            _bits = new BitArray(_size);
        }
        else
        {
            _ttlBitCounts = new int[_size];
            // Allocate ring buffer for TTL tracking (1 entry per expected item)
            _ttlEntries = new TtlEntry[(int)Math.Min(expectedItems, MaxTtlEntryCount)];
        }
    }

    /// <summary>Check if traceId was seen. If not, add it and return false.</summary>
    /// <param name="traceId">Trace ID to check.</param>
    /// <returns>True if the ID was already seen (possible duplicate).</returns>
    public bool ContainsAndAdd(ulong traceId)
    {
        Interlocked.Increment(ref _itemsSeen); // Count every call — atomic, outside lock

        lock (_bitsLock)
        {
            long timestamp = 0;
            if (_ttlEntries is { } entries)
            {
                timestamp = _timeProvider.GetTimestamp();
                CleanupExpired(entries, timestamp);
            }

            bool allSet = true;
            int h1 = Hash1(traceId),
                h2 = Hash2(traceId);
            for (int i = 0; i < _hashCount; i++)
            {
                int index = (int)((h1 + (long)i * h2) % _size);
                if (index < 0)
                    index += _size;
                if (!IsSet(index))
                {
                    allSet = false;
                }
            }

            if (!allSet)
                AddBits(h1, h2);

            // Track new entry for TTL
            if (_ttlEntries != null && !allSet)
            {
                long idx = ++_ttlIndex;
                var slot = GetTtlSlot(idx);
                var existing = _ttlEntries[slot];
                if (existing.Sequence != 0)
                    RemoveTtlEntry(slot, existing);

                _ttlEntries[slot] = new TtlEntry(traceId, timestamp, idx);
            }

            return allSet;
        }
    }

    /// <summary>Removes expired entries from the filter.</summary>
    private void CleanupExpired(TtlEntry[] entries, long timestamp)
    {
        long currentIndex = _ttlIndex;

        var cleanupEnd = Math.Min(currentIndex, _ttlCleanupSequence + MaxCleanupEntriesPerAdd - 1);
        for (long sequence = _ttlCleanupSequence; sequence <= cleanupEnd; sequence++)
        {
            var slot = GetTtlSlot(sequence);
            var entry = entries[slot];
            if (entry.Sequence != sequence)
            {
                _ttlCleanupSequence = sequence + 1;
                continue;
            }

            if (_timeProvider.GetElapsedTime(entry.AddedAtTimestamp, timestamp) <= _ttl)
                break;

            RemoveTtlEntry(slot, entry);
            _ttlCleanupSequence = sequence + 1;
        }
    }

    // Sequences start at one. Zero marks an empty slot even for trace ID or timestamp zero.
    private readonly record struct TtlEntry(ulong TraceId, long AddedAtTimestamp, long Sequence);

    private bool IsSet(int index)
    {
        return _ttlBitCounts is null ? _bits![index] : _ttlBitCounts[index] > 0;
    }

    private void AddBits(int h1, int h2)
    {
        for (int i = 0; i < _hashCount; i++)
        {
            int index = (int)((h1 + (long)i * h2) % _size);
            if (index < 0)
                index += _size;

            if (_ttlBitCounts is null)
            {
                _bits![index] = true;
            }
            else
            {
                _ttlBitCounts[index]++;
            }
        }
    }

    private int GetTtlSlot(long sequence) => (int)(sequence % _ttlEntries!.Length);

    private void RemoveTtlEntry(int slot, TtlEntry entry)
    {
        if (_ttlEntries is null)
            return;

        int h1 = Hash1(entry.TraceId),
            h2 = Hash2(entry.TraceId);
        for (int j = 0; j < _hashCount; j++)
        {
            int index = (int)((h1 + (long)j * h2) % _size);
            if (index < 0)
                index += _size;
            _ttlBitCounts![index]--;
        }

        _ttlEntries[slot] = default;
    }

    private static int Hash1(ulong x)
    {
        ulong h = 14695981039346656037;
        for (int i = 0; i < 8; i++)
        {
            h ^= (byte)(x >> (i * 8));
            h *= 1099511628211;
        }
        return (int)h;
    }

    private static int Hash2(ulong x)
    {
        x ^= x >> 33;
        x *= 0xFF51AFD7ED558CCD;
        x ^= x >> 33;
        x *= 0xC4CEB9FE1A85EC53;
        x ^= x >> 33;
        return (int)x;
    }
}
