using System.Buffers;

namespace SmartPipe.Shared;

// One reader owns the staging buffer. Only records split across reads need
// rentals. The caller publishes an owned copy and releases all blocks before
// advancing to another record, including on failure, cancellation or EOF.
internal sealed class PooledRecordBuffer<T>(int limit, int blockSize, ArrayPool<T> pool)
    where T : unmanaged
{
    private readonly List<T[]> _blocks = [];
    private int _lastUsed;

    public int Length { get; private set; }

    public void Append(ReadOnlySpan<T> value)
    {
        if (value.Length > limit - Length)
            throw new InvalidOperationException("The framed record exceeds the staging limit.");

        while (!value.IsEmpty)
        {
            if (_blocks.Count == 0 || _lastUsed == _blocks[^1].Length)
            {
                _blocks.Add(pool.Rent(Math.Min(blockSize, limit - Length)));
                _lastUsed = 0;
            }

            var destination = _blocks[^1].AsSpan(_lastUsed);
            var count = Math.Min(value.Length, destination.Length);
            value[..count].CopyTo(destination);
            _lastUsed += count;
            Length += count;
            value = value[count..];
        }
    }

    // NDJSON may omit trailing whitespace from the owned copy.
    public void CopyPrefixTo(Span<T> destination)
    {
        if (destination.Length > Length)
            throw new ArgumentException("Cannot copy beyond the staged record.", nameof(destination));

        foreach (var block in _blocks)
        {
            var count = Math.Min(destination.Length, block.Length);
            block.AsSpan(0, count).CopyTo(destination);
            destination = destination[count..];
            if (destination.IsEmpty)
                break;
        }
    }

    public void Clear()
    {
        if (Length == 0)
            return;

        foreach (var block in _blocks)
        {
            var count = Math.Min(Length, block.Length);
            block.AsSpan(0, count).Clear();
            pool.Return(block);
            Length -= count;
        }
        _blocks.Clear();
        _lastUsed = 0;
    }
}
