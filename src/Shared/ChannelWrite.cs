using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace SmartPipe.Shared;

// Single-use awaitable for private framework channels. Await the channel's own
// operation directly so queued bursts don't schedule an extra continuation per
// item. GetResult joins cancellation and returns the lease even on a fault.
internal readonly struct ChannelWrite : ICriticalNotifyCompletion
{
    private readonly ValueTask _operation;
    private readonly WriteCancellation? _cancellation;

    internal ChannelWrite(ValueTask operation) : this(operation, null) { }

    private ChannelWrite(ValueTask operation, WriteCancellation? cancellation)
    {
        _operation = operation;
        _cancellation = cancellation;
    }

    internal static ChannelWrite Start<T>(ChannelWriter<T> writer, T item, CancellationToken token)
    {
        if (!token.CanBeCanceled)
            return new(writer.WriteAsync(item, token));
        if (token.IsCancellationRequested)
            return new(ValueTask.FromCanceled(token));
        if (writer.TryWrite(item))
            return default;
        return StartBlocked(writer, item, token);
    }

    private static ChannelWrite StartBlocked<T>(ChannelWriter<T> writer, T item, CancellationToken token)
    {
        // On .NET 10 a cancellation during WriteAsync registration can leave
        // a cancelled item readable when space returns. Forward cancellation
        // only after the channel has registered its operation. WaitToWriteAsync
        // alone cannot meet a WaitToReadAsync consumer at zero capacity.
        if (token.IsCancellationRequested)
            return new(ValueTask.FromCanceled(token));
        var cancellation = WriteCancellation.Rent();
        try
        {
            var pending = writer.WriteAsync(item, cancellation.Token);
            if (!pending.IsCompleted)
                cancellation.Link(token);
            return new(pending, cancellation);
        }
        catch
        {
            cancellation.Dispose();
            throw;
        }
    }

    internal ChannelWrite GetAwaiter() => this;
    internal bool IsCompleted => _operation.IsCompleted;

    public void OnCompleted(Action continuation) =>
        _operation.ConfigureAwait(false).GetAwaiter().OnCompleted(continuation);

    public void UnsafeOnCompleted(Action continuation) =>
        _operation.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(continuation);

    internal void GetResult()
    {
        if (_cancellation is null)
        {
            _operation.GetAwaiter().GetResult();
            return;
        }

        var succeeded = false;
        try
        {
            _operation.GetAwaiter().GetResult();
            succeeded = true;
        }
        catch (OperationCanceledException error) when (
            _cancellation.Caller.IsCancellationRequested && error.CancellationToken == _cancellation.Token)
        {
            throw new OperationCanceledException(error.Message, error, _cancellation.Caller);
        }
        finally
        {
            _cancellation.Release(succeeded);
        }
    }

    // Public ValueTask callers can abandon their await. Own the cleanup here.
    internal ValueTask AsValueTask() => _cancellation is null ? _operation : CompleteAsync(this);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask CompleteAsync(ChannelWrite write) => await write;

    private sealed class WriteCancellation : CancellationTokenSource
    {
        // Bound the idle burst per thread across all item types. No caller,
        // payload or live registration may travel to the next write.
        private const int MaxIdlePerThread = 16;
        [ThreadStatic] private static Stack<WriteCancellation>? s_idle;
        private CancellationTokenRegistration _link;
        internal CancellationToken Caller { get; private set; }

        internal static WriteCancellation Rent() =>
            s_idle is { Count: > 0 } cache ? cache.Pop() : new WriteCancellation();

        internal void Link(CancellationToken caller)
        {
            Caller = caller;
            _link = caller.UnsafeRegister(static state => ((WriteCancellation)state!).Cancel(), this);
        }

        internal void Release(bool succeeded)
        {
            // Only the private channel can have registered a callback. Join
            // any active cancellation before considering this source for reuse.
            _link.Dispose();
            _link = default;
            Caller = default;
            if (succeeded && TryReset() && (s_idle ??= new()).Count < MaxIdlePerThread)
                s_idle.Push(this);
            else
                Dispose();
        }
    }
}
