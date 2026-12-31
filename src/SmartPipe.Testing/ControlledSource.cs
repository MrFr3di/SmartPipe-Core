using System.Runtime.CompilerServices;
using System.Threading.Channels;
using SmartPipe.Core;
using SmartPipe.Shared;

namespace SmartPipe.Testing;

/// <summary>Feeds one test run from a bounded queue controlled by the test.</summary>
/// <remarks>Writes wait for capacity. Complete the source or cancel the run to end
/// enumeration. Dispose a borrowed source to release any remaining writers.</remarks>
public sealed class ControlledSource<T> : IPipelineSource<T>
{
    private readonly Channel<ProcessingEnvelope<T>> _channel;

    /// <summary>Creates an empty source with a positive item capacity.</summary>
    public ControlledSource(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _channel = Channel.CreateBounded<ProcessingEnvelope<T>>(capacity);
    }

    /// <summary>Enqueues a payload with a new envelope.</summary>
    public ValueTask WriteAsync(T value, CancellationToken cancellationToken = default) =>
        WriteEnvelopeAsync(ProcessingEnvelope<T>.Create(value), cancellationToken);

    /// <summary>Enqueues an existing envelope without changing its identity or metadata.</summary>
    public ValueTask WriteEnvelopeAsync(ProcessingEnvelope<T> envelope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        return ChannelWrite.Start(_channel.Writer, envelope, cancellationToken).AsValueTask();
    }

    /// <summary>Ends the source after the queued items, optionally with an error. Only the first completion succeeds.</summary>
    public bool TryComplete(Exception? error = null) => _channel.Writer.TryComplete(error);

    /// <inheritdoc />
    public ValueTask InitializeAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ProcessingEnvelope<T>> ReadEnvelopesAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        while (await _channel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (_channel.Reader.TryRead(out var envelope))
                yield return envelope;
        }
    }

    /// <summary>Completes the writer and releases pending writes without replacing an earlier error.</summary>
    public ValueTask DisposeAsync()
    {
        TryComplete();
        return ValueTask.CompletedTask;
    }
}
