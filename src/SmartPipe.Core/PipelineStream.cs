using System.Runtime.ExceptionServices;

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
            StreamOwnership.Borrowed => OpenBorrowedAsync,
            _ => throw new ArgumentOutOfRangeException(nameof(ownership))
        };

        async ValueTask<Stream> OpenBorrowedAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var stream = await openStream(token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The borrowed stream factory returned null.");
            return new BorrowedStream(stream);
        }
    }

    /// <summary>Writes a temporary file beside the destination and replaces it after successful completion.</summary>
    /// <remarks>Use a trusted directory and coordinate other writers externally. The callback
    /// may close the supplied view and must await all work. Throw to reject a partial export.
    /// The last cancellation check precedes the move. Replacement uses the file system's rename
    /// semantics and the new file's permissions. It provides no crash durability guarantee.</remarks>
    public static async Task ReplaceFileAsync(
        string destinationPath,
        Func<Stream, CancellationToken, Task> writeAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentNullException.ThrowIfNull(writeAsync);
        cancellationToken.ThrowIfCancellationRequested();
        var destination = Path.GetFullPath(destinationPath);
        if (string.IsNullOrEmpty(Path.GetFileName(destination)))
            throw new ArgumentException("Expected a file destination.", nameof(destinationPath));

        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".smartpipe-{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Share = FileShare.None,
            Access = FileAccess.Write,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        // Only delete a file whose exclusive creation succeeded.
        var stream = new FileStream(temporary, options);
        ExceptionDispatchInfo? failure = null;
        List<Exception>? cleanup = null;
        try
        {
            using var view = new BorrowedStream(stream);
            await writeAsync(view, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failure = ExceptionDispatchInfo.Capture(error);
        }

        try { await stream.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { (cleanup ??= []).Add(error); }

        if (failure is null && cleanup is null)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporary, destination, overwrite: true);
                return;
            }
            catch (Exception error)
            {
                failure = ExceptionDispatchInfo.Capture(error);
            }
        }

        try { File.Delete(temporary); }
        catch (Exception error) { (cleanup ??= []).Add(error); }
        RuntimeCleanup.ThrowCombined(failure, (IReadOnlyList<Exception>?)cleanup ?? []);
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
