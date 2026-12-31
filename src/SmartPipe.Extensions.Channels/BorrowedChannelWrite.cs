using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;

namespace SmartPipe.Extensions;

// A custom writer may retain its token, resume inline, or throw from a callback.
// Use a fresh source for each blocked send and join the writer and its callbacks.
internal static class BorrowedChannelWrite
{
    internal static ValueTask WriteAsync<T>(ChannelWriter<T> writer, T item, CancellationToken token)
    {
        if (!token.CanBeCanceled)
            return writer.WriteAsync(item, token);
        if (token.IsCancellationRequested)
            return ValueTask.FromCanceled(token);
        if (writer.TryWrite(item))
            return ValueTask.CompletedTask;
        return WriteBlockedAsync(writer, item, token);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask WriteBlockedAsync<T>(
        ChannelWriter<T> writer, T item, CancellationToken token)
    {
        // As for ChannelWrite.Start, link cancellation only after WriteAsync
        // has returned so cancellation cannot interrupt channel registration.
        token.ThrowIfCancellationRequested();
        using var stop = new WriteCancellation();
        var pending = writer.WriteAsync(item, stop.Token);
        var registration = pending.IsCompleted
            ? default
            : token.UnsafeRegister(static state => ((WriteCancellation)state!).Request(), stop);
        Exception? failure = null;
        try
        {
            await pending.ConfigureAwait(false);
        }
        catch (OperationCanceledException canceled) when (
            token.IsCancellationRequested && canceled.CancellationToken == stop.Token)
        {
            failure = new OperationCanceledException(canceled.Message, canceled, token);
        }
        catch (Exception error)
        {
            failure = error;
        }
        finally
        {
            await registration.DisposeAsync().ConfigureAwait(false);
        }

        var callbackFailure = stop.Callback is { } callback ? await callback.ConfigureAwait(false) : null;
        if (failure is not null && callbackFailure is not null)
            throw new AggregateException(failure, callbackFailure);
        if ((failure ?? callbackFailure) is { } errorToThrow)
            ExceptionDispatchInfo.Throw(errorToThrow);
    }

    private sealed class WriteCancellation : CancellationTokenSource
    {
        internal Task<AggregateException?>? Callback { get; private set; }

        internal void Request()
        {
            // A writer may resume us inline inside Cancel, where disposing our own
            // registration cannot wait for the rest of the callback. Publish a join
            // point before cancellation so even a later callback failure is preserved.
            var completion = new TaskCompletionSource<AggregateException?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Callback = completion.Task;
            try
            {
                Cancel();
                completion.SetResult(null);
            }
            catch (AggregateException error)
            {
                completion.SetResult(error);
            }
        }
    }
}
