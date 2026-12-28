using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace SmartPipe.Core;

/// <summary>A failure result observed by a strict pipeline consumer.</summary>
/// <remarks>Inspect the structured error locally. It may contain sensitive application data.</remarks>
public sealed class PipelineItemException : Exception
{
    internal PipelineItemException(ulong traceId, SmartPipeError error)
        : base("A pipeline item failed during result consumption.", error.InnerException)
    {
        TraceId = traceId;
        Error = error;
    }

    /// <summary>Gets the source-scoped trace identifier.</summary>
    public ulong TraceId { get; }

    /// <summary>Gets the original failure result.</summary>
    public SmartPipeError Error { get; }
}

public sealed partial class PipelineDefinition<TInput, TOutput>
{
    /// <summary>Collects at most <paramref name="maxItems"/> successful values in emission order.</summary>
    /// <remarks>Filtered and skipped results are omitted. An additional success aborts the run
    /// and throws rather than returning a truncated list. Item failures throw <see cref="PipelineItemException"/>.
    /// Previously committed side effects remain visible.</remarks>
    public async Task<List<TOutput>> ToListAsync(int maxItems, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxItems);
        ValidateConsumption(requireValues: true);
        var items = new List<TOutput>();
        await ForEachAsync((result, _) =>
        {
            ThrowIfFailed(result);
            if (result.IsSuccess)
            {
                if (items.Count == maxItems)
                    throw new InvalidOperationException("The number of successful values exceeded maxItems.");
                items.Add(result.Value!);
            }
            return ValueTask.CompletedTask;
        }, cancellationToken).ConfigureAwait(false);
        return items;
    }

    /// <summary>Counts successful values without collecting them. Item failures throw <see cref="PipelineItemException"/>.</summary>
    public async Task<long> CountAsync(CancellationToken cancellationToken = default)
    {
        ValidateConsumption(requireValues: true);
        long count = 0;
        await ForEachAsync((result, _) =>
        {
            ThrowIfFailed(result);
            if (result.IsSuccess)
                count = checked(count + 1);
            return ValueTask.CompletedTask;
        }, cancellationToken).ConfigureAwait(false);
        return count;
    }

    /// <summary>Runs a sink-backed definition, drains emitted results and returns final metrics.</summary>
    /// <remarks>Requires failure emission. Item failures throw <see cref="PipelineItemException"/>.
    /// Completed writes cannot be rolled back by the consumer.</remarks>
    public Task<SmartPipeMetricsSnapshot> ConsumeAsync(CancellationToken cancellationToken = default)
    {
        ValidateConsumption(requireValues: false);
        return ForEachAsync(static (result, _) =>
        {
            ThrowIfFailed(result);
            return ValueTask.CompletedTask;
        }, cancellationToken);
    }

    /// <summary>Lazily starts a run for each enumeration and streams successful payloads in emission order.</summary>
    /// <remarks>Filtered and skipped results are omitted. A failure result throws <see cref="PipelineItemException"/>.
    /// Requires successful and failed results to be emitted and channels to use Wait.
    /// Disposing the enumerator early aborts outstanding work and joins the run.
    /// Use a reusable definition for multiple enumerations. Use StartAsync for envelope metadata.</remarks>
    public async IAsyncEnumerable<TOutput> ReadValuesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ValidateConsumption(requireValues: true);
        var run = await StartAsync(cancellationToken).ConfigureAwait(false);
        Exception? primary = null;
        var finished = false;
        var itemFailed = false;
        try
        {
            while (true)
            {
                try
                {
                    if (!await run.Outputs.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        finished = true;
                        break;
                    }
                }
                catch (Exception error)
                {
                    primary = error;
                    break;
                }

                while (run.Outputs.TryRead(out var output))
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        primary = new OperationCanceledException(cancellationToken);
                        yield break;
                    }
                    var result = output.Result;
                    if (result.IsFailure)
                    {
                        itemFailed = true;
                        primary = new PipelineItemException(result.TraceId, result.Error!.Value);
                        yield break;
                    }
                    if (result.IsSuccess)
                        yield return result.Value!;
                }
            }
        }
        finally
        {
            await FinishConsumptionAsync(run, primary, itemFailed,
                earlyExit: !finished && primary is null).ConfigureAwait(false);
        }
    }

    private void ValidateConsumption(bool requireValues)
    {
        if (!requireValues && !HasSink)
            throw new InvalidOperationException("ConsumeAsync requires a sink. Use ForEachAsync to process results.");
        if (!EmitsOutput(PipelineResultKind.Failure) || (requireValues && !EmitsOutput(PipelineResultKind.Success)))
            throw new InvalidOperationException("The output policy suppresses required results. Use EmitAll or ForEachAsync.");
        if ((UsesInputChannel && RuntimeOptions.InputFullMode != BoundedChannelFullMode.Wait)
            || RuntimeOptions.OutputFullMode != BoundedChannelFullMode.Wait)
            throw new InvalidOperationException("Strict consumption requires Wait mode on active channels. Use ForEachAsync for lossy delivery.");
    }

    private static void ThrowIfFailed(PipelineResult<TOutput> result)
    {
        if (result.IsFailure)
            throw new PipelineItemException(result.TraceId, result.Error!.Value);
    }
}
