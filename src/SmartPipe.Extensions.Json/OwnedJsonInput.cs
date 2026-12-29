using System.Runtime.CompilerServices;

namespace SmartPipe.Extensions;

internal static class OwnedJsonInput
{
    // Both delegates are lazy. Never open an input for a pre-cancelled enumeration.
    public static async IAsyncEnumerable<T> ReadAsync<T>(
        Func<CancellationToken, ValueTask<Stream>> openStream,
        Func<Stream, CancellationToken, IAsyncEnumerable<T>> read,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var stream = await openStream(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The JSON stream factory returned null.");
        Exception? primaryFailure = null;
        try
        {
            IAsyncEnumerator<T> items;
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!stream.CanRead)
                    throw new NotSupportedException("JSON input requires a readable stream.");
                items = read(stream, ct).GetAsyncEnumerator(ct);
            }
            catch (Exception failure)
            {
                primaryFailure = failure;
                throw;
            }

            await using (items.ConfigureAwait(false))
            {
                while (true)
                {
                    try
                    {
                        var hasItem = await items.MoveNextAsync().ConfigureAwait(false);
                        // A rejection callback may cancel while consuming the final unterminated record.
                        ct.ThrowIfCancellationRequested();
                        if (!hasItem)
                            break;
                    }
                    catch (Exception failure)
                    {
                        primaryFailure = failure;
                        throw;
                    }

                    yield return items.Current;
                }
            }
        }
        finally
        {
            await SharedAsyncDisposeState.DisposeAfterReadAsync(stream, primaryFailure).ConfigureAwait(false);
        }
    }
}
