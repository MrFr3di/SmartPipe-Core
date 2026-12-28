#nullable enable

using System.Collections;

namespace SmartPipe.Core;

/// <summary>
/// Immutable lineage view with amortized O(1) append.
/// </summary>
/// <remarks>
/// The first entry needs no spare slots. Longer views share a backing array and expose only
/// their own prefix. A slot past that prefix is claimed once. Later appends from an older
/// view copy the prefix into a new array, preserving every published view.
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

        if (current is Single single)
            return single.Append(next);

        var count = current.Count;
        if (count == 0)
            return new Single(next);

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

    private sealed class Single(LineageEntry entry) : IReadOnlyList<LineageEntry>
    {
        public int Count => 1;

        public LineageEntry this[int index] => index == 0
            ? entry
            : throw new ArgumentOutOfRangeException(nameof(index));

        public IEnumerator<LineageEntry> GetEnumerator()
        {
            yield return entry;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        internal LineageTrail Append(LineageEntry next)
        {
            var items = new LineageEntry[InitialCapacity];
            items[0] = entry;
            items[1] = next;
            return new LineageTrail(items, 2);
        }
    }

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
