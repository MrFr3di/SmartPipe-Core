#nullable enable

using System.Collections;

namespace SmartPipe.Core;

/// <summary>
/// Immutable lineage view with amortized O(1) append.
/// </summary>
/// <remarks>
/// Views share one backing array. A view exposes only its own prefix, and a slot past that prefix is
/// written at most once by the first view that claims it; any later append from an older view copies
/// the prefix into a new array. Every published view therefore stays immutable while a linear stage
/// chain appends without re-copying its whole history per stage.
/// </remarks>
internal sealed class LineageTrail : IReadOnlyList<LineageEntry>
{
    private const int InitialCapacity = 4;

    private readonly LineageEntry[] _items;
    private readonly int _count;

    private LineageTrail(LineageEntry[] items, int count)
    {
        _items = items;
        _count = count;
    }

    public int Count => _count;

    public LineageEntry this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_count)
                throw new ArgumentOutOfRangeException(nameof(index));

            return _items[index];
        }
    }

    public static IReadOnlyList<LineageEntry> Append(IReadOnlyList<LineageEntry> current, LineageEntry next)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(next);

        if (current is LineageTrail trail)
            return trail.Append(next);

        var count = current.Count;
        var items = new LineageEntry[Math.Max(InitialCapacity, count * 2)];
        for (var index = 0; index < count; index++)
            items[index] = current[index];

        items[count] = next;
        return new LineageTrail(items, count + 1);
    }

    public IEnumerator<LineageEntry> GetEnumerator()
    {
        for (var index = 0; index < _count; index++)
            yield return _items[index];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private LineageTrail Append(LineageEntry next)
    {
        // A published entry is never null. Claiming the next slot also publishes the entry
        // atomically, so a branch from this same prefix must take a private copy.
        if (_count < _items.Length && Interlocked.CompareExchange(ref _items[_count], next, null) is null)
            return new LineageTrail(_items, _count + 1);

        var items = new LineageEntry[Math.Max(InitialCapacity, _count * 2)];
        Array.Copy(_items, items, _count);
        items[_count] = next;
        return new LineageTrail(items, _count + 1);
    }
}
