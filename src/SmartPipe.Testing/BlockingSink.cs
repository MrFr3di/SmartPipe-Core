using SmartPipe.Core;

namespace SmartPipe.Testing;

/// <summary>Pauses writes until the test opens a one-way gate, or the write is cancelled.</summary>
public sealed class BlockingSink<T> : IPipelineSink<T>
{
    private readonly TaskCompletionSource<ProcessingEnvelope<T>> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes with the first envelope to enter the sink, before the write completes.</summary>
    /// <remarks>Use WaitAsync with a test deadline. Disposal cancels a pending first-write signal.</remarks>
    public Task<ProcessingEnvelope<T>> FirstWrite => _first.Task;

    /// <summary>Allows pending and future writes to complete. Repeated calls are harmless.</summary>
    public void Release() => _release.TrySetResult();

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
        _first.TrySetResult(envelope);
        return new ValueTask(_release.Task.WaitAsync(ct));
    }

    /// <summary>Cancels pending signals and blocked writes.</summary>
    public ValueTask DisposeAsync()
    {
        _first.TrySetCanceled();
        _release.TrySetCanceled();
        return ValueTask.CompletedTask;
    }
}
