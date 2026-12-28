namespace SmartPipe.Core;

/// <summary>Controls who is responsible for closing a stream returned by a factory.</summary>
public enum StreamOwnership
{
    /// <summary>The component disposes the stream after use.</summary>
    Owned,
    /// <summary>The application keeps the stream open and disposes it after all use.</summary>
    Borrowed
}

/// <summary>Adapts stream factories for pipeline sources and sinks.</summary>
public static class PipelineStream
{
    /// <summary>Applies an explicit ownership policy without changing the stream's position.</summary>
    /// <remarks>A borrowed stream still receives all reads, writes and explicit flushes.
    /// The caller must prevent overlapping use, keep it alive and manage framing or repositioning.
    /// The adapter performs no I/O when the component disposes its view.</remarks>
    public static Func<CancellationToken, ValueTask<Stream>> WithOwnership(
        Func<CancellationToken, ValueTask<Stream>> openStream, StreamOwnership ownership)
    {
        ArgumentNullException.ThrowIfNull(openStream);
        return ownership switch
        {
            StreamOwnership.Owned => openStream,
            StreamOwnership.Borrowed => async token =>
            {
                token.ThrowIfCancellationRequested();
                var stream = await openStream(token).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The borrowed stream factory returned null.");
                return new BorrowedStream(stream);
            },
            _ => throw new ArgumentOutOfRangeException(nameof(ownership))
        };
    }

    private sealed class BorrowedStream(Stream stream) : Stream
    {
        private Stream? _stream = stream;
        private Stream Inner => _stream ?? throw new ObjectDisposedException(nameof(BorrowedStream));
        public override bool CanRead => _stream?.CanRead == true;
        public override bool CanSeek => _stream?.CanSeek == true;
        public override bool CanWrite => _stream?.CanWrite == true;
        public override long Length => Inner.Length;
        public override long Position { get => Inner.Position; set => Inner.Position = value; }
        public override long Seek(long offset, SeekOrigin origin) => Inner.Seek(offset, origin);
        public override void SetLength(long value) => Inner.SetLength(value);
        public override void Flush() => Inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => Inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => Inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => Inner.Read(buffer);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Inner.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => Inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => Inner.Write(buffer);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Inner.WriteAsync(buffer, offset, count, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            Inner.WriteAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            _stream = null;
            base.Dispose(disposing);
        }
    }
}
