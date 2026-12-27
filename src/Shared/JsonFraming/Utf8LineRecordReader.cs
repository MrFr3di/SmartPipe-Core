using System.Buffers;
using System.Runtime.CompilerServices;

namespace SmartPipe.Shared.JsonFraming;

internal readonly record struct Utf8LineRecord(byte[] Bytes, bool TooLarge);

internal static class Utf8LineRecordReader
{
    private const int BlockSize = 8192;

    public static IAsyncEnumerable<Utf8LineRecord> ReadAsync(
        Stream stream,
        int maxRecordSizeBytes,
        CancellationToken ct) => ReadAsync(stream, maxRecordSizeBytes, ct, null);

    // File and dead-letter consumers drain the complete record before applying their policy.
    // HTTP Throw can stop once the byte limit and nonblank content are both certain.
    public static async IAsyncEnumerable<Utf8LineRecord> ReadAsync(
        Stream stream,
        int maxRecordSizeBytes,
        [EnumeratorCancellation] CancellationToken ct,
        Func<Exception>? earlyOversizeExceptionFactory,
        ArrayPool<byte>? pool = null)
    {
        var readBuffer = new byte[BlockSize];
        using var line = new LineBuffer(maxRecordSizeBytes, earlyOversizeExceptionFactory, pool ?? ArrayPool<byte>.Shared);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = await stream.ReadAsync(readBuffer, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (read == 0)
                break;

            var offset = 0;
            while (offset < read)
            {
                var lf = readBuffer.AsSpan(offset, read - offset).IndexOf((byte)'\n');
                if (lf < 0)
                {
                    line.Append(readBuffer.AsSpan(offset, read - offset));
                    break;
                }

                var completed = line.Finish(readBuffer.AsSpan(offset, lf), eof: false);
                offset += lf + 1;
                if (completed.HasValue)
                {
                    yield return completed.Value;
                    ct.ThrowIfCancellationRequested();
                }
            }
        }

        if (line.Finish(default, eof: true) is { } final)
            yield return final;
    }

    // Only records spanning reads need staging. Never lend pooled memory to an enumerator.
    private sealed class LineBuffer(int limit, Func<Exception>? earlyOversizeExceptionFactory, ArrayPool<byte> pool)
        : IDisposable
    {
        private readonly PooledRecordBuffer<byte> _buffer = new(limit, BlockSize, pool);
        private readonly int _limit = limit;
        private int _remaining = limit;
        private int _bomMatched; // -1 after the first prefix is resolved, including a blank first line.
        private bool _pendingCr;
        private bool _nonblank;
        private int _contentLength;

        public void Append(ReadOnlySpan<byte> fragment)
        {
            if (_pendingCr)
                Consume("\r"u8, complete: false);
            _pendingCr = fragment[^1] == '\r';
            Consume(_pendingCr ? fragment[..^1] : fragment, complete: false);
        }

        public Utf8LineRecord? Finish(ReadOnlySpan<byte> fragment, bool eof)
        {
            // Only a CR immediately before LF is a terminator. A bare CR at EOF counts.
            if (_pendingCr && (eof || !fragment.IsEmpty))
                Consume("\r"u8, complete: false);
            _pendingCr = false;
            if (!eof && fragment.EndsWith("\r"u8))
                fragment = fragment[..^1];

            var result = Consume(fragment, complete: true);
            ReleaseBlocks();
            _remaining = _limit;
            _nonblank = false;
            return result;
        }

        private Utf8LineRecord? Consume(ReadOnlySpan<byte> bytes, bool complete)
        {
            // Charge raw bytes before inspecting the BOM or trimming horizontal whitespace.
            // Saturate on overflow so even a stream with no LF has bounded state.
            _remaining = bytes.Length > _remaining ? -1 : _remaining - bytes.Length;
            if (_remaining < 0)
                ReleaseBlocks();

            if (_bomMatched >= 0)
            {
                ReadOnlySpan<byte> bom = "\uFEFF"u8;
                while (_bomMatched < bom.Length && !bytes.IsEmpty && bytes[0] == bom[_bomMatched])
                {
                    _bomMatched++;
                    bytes = bytes[1..];
                }
                if (_bomMatched < bom.Length && bytes.IsEmpty && !complete)
                    return null;
                if (_bomMatched is 1 or 2)
                {
                    // A partial or mismatched prefix is payload. Leave validation to the parser.
                    _nonblank = true;
                    if (_remaining >= 0)
                        Retain(bom[.._bomMatched]);
                }
                _bomMatched = -1;
            }

            if (!_nonblank)
            {
                bytes = bytes.TrimStart(" \t\r"u8);
                if (bytes.IsEmpty)
                    return null;
                _nonblank = true;
            }

            if (_remaining < 0)
            {
                if (earlyOversizeExceptionFactory is not null)
                    throw earlyOversizeExceptionFactory();
                return complete ? new Utf8LineRecord([], true) : null;
            }

            if (complete && _buffer.Length == 0)
                return new Utf8LineRecord(bytes.TrimEnd(" \t\r"u8).ToArray(), false);

            Retain(bytes);
            if (!complete)
                return null;

            var owned = new byte[_contentLength];
            _buffer.CopyPrefixTo(owned);
            return new Utf8LineRecord(owned, false);
        }

        private void Retain(ReadOnlySpan<byte> bytes)
        {
            var content = bytes.TrimEnd(" \t\r"u8);
            if (!content.IsEmpty)
                _contentLength = _buffer.Length + content.Length;
            _buffer.Append(bytes);
        }

        private void ReleaseBlocks()
        {
            _buffer.Clear();
            _contentLength = 0;
        }

        public void Dispose() => ReleaseBlocks();
    }
}
