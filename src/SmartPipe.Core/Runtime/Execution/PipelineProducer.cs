#nullable enable

using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using SmartPipe.Shared;

namespace SmartPipe.Core;

internal sealed class PipelineProducer<TInput>
{
    private readonly IPipelineSource<TInput> _source;
    private readonly Func<bool> _shouldStopAccepting;
    private readonly Action _recordAccepted;

    public PipelineProducer(
        IPipelineSource<TInput> source,
        Func<bool> shouldStopAccepting,
        Action recordAccepted)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _shouldStopAccepting = shouldStopAccepting
            ?? throw new ArgumentNullException(nameof(shouldStopAccepting));
        _recordAccepted = recordAccepted ?? throw new ArgumentNullException(nameof(recordAccepted));
    }

    public async Task ProduceAsync(
        ChannelWriter<ProcessingEnvelope<TInput>> writer,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(writer);

        var enumerator = _source
            .ReadEnvelopesAsync(ct)
            .GetAsyncEnumerator(ct);
        ExceptionDispatchInfo? primary = null;
        try
        {
            while (!_shouldStopAccepting() && await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                await ChannelWrite.Start(writer, enumerator.Current, ct);
                _recordAccepted();
            }
        }
        catch (Exception ex)
        {
            primary = ExceptionDispatchInfo.Capture(ex);
        }

        var cleanupErrors = await RuntimeCleanup.CollectAsync([
            () => enumerator.DisposeAsync(),
        ]).ConfigureAwait(false);
        RuntimeCleanup.ThrowCombined(primary, cleanupErrors);
    }
}
