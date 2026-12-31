using System.Runtime.CompilerServices;
using SmartPipe.Core;

namespace SmartPipe.Testing;

/// <summary>Enumerates a finite sequence of payloads and then raises the supplied exception.</summary>
public sealed class FailingSource<T> : IPipelineSource<T>
{
    private readonly IEnumerable<T> _prefix;
    private readonly Exception _error;

    /// <summary>Creates a source whose prefix is read lazily on each enumeration.</summary>
    public FailingSource(IEnumerable<T> prefix, Exception error)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentNullException.ThrowIfNull(error);
        _prefix = prefix;
        _error = error;
    }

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
        ct.ThrowIfCancellationRequested();
        using (var items = _prefix.GetEnumerator())
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (!items.MoveNext())
                    break;
                yield return ProcessingEnvelope<T>.Create(items.Current);
            }
        }

        ct.ThrowIfCancellationRequested();
        await ValueTask.FromException(_error).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Accepts a configured number of writes and then fails every subsequent write.</summary>
public sealed class FailingSink<T> : IPipelineSink<T>
{
    private readonly Exception _error;
    private readonly int _successLimit;
    private long _attempts;

    /// <summary>Creates a sink. The first write fails by default.</summary>
    public FailingSink(Exception error, int successfulWrites = 0)
    {
        ArgumentNullException.ThrowIfNull(error);
        ArgumentOutOfRangeException.ThrowIfNegative(successfulWrites);
        _error = error;
        _successLimit = successfulWrites;
    }

    /// <summary>Gets the count of valid, non-pre-cancelled attempts, including failed writes.</summary>
    public long Attempts => Interlocked.Read(ref _attempts);

    /// <inheritdoc />
    public ValueTask InitializeAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask WriteAsync(ProcessingEnvelope<T> envelope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ct.ThrowIfCancellationRequested();
        return Interlocked.Increment(ref _attempts) > _successLimit
            ? ValueTask.FromException(_error)
            : ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
