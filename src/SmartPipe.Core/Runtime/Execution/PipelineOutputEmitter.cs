#nullable enable

using System.Threading.Channels;

namespace SmartPipe.Core;

internal sealed class PipelineOutputEmitter<TOutput>
{
    private readonly ChannelWriter<PipelineOutput<TOutput>> _writer;
    private readonly PipelineRuntimeOptions _options;
    private readonly bool _hasSink;

    public PipelineOutputEmitter(
        ChannelWriter<PipelineOutput<TOutput>> writer,
        PipelineRuntimeOptions options,
        bool hasSink)
    {
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _hasSink = hasSink;
    }

    public async ValueTask WriteAsync(
        PipelineOutput<TOutput> output,
        CancellationToken ct)
    {
        if (ShouldEmit(output.Result))
            await _writer.WriteAsync(output, ct).ConfigureAwait(false);
    }

    public bool ShouldEmit(PipelineResult<TOutput> result)
        => ShouldEmit(result.IsSuccess, result.IsFailure);

    public bool ShouldEmit(PipelineResultKind kind)
        => ShouldEmit(kind == PipelineResultKind.Success, kind == PipelineResultKind.Failure);

    private bool ShouldEmit(bool isSuccess, bool isFailure) =>
        _options.OutputPolicy switch
        {
            PipelineOutputPolicy.EmitAll => true,
            PipelineOutputPolicy.EmitFailuresOnly => isFailure,
            PipelineOutputPolicy.SuppressSuccessWhenSinkAttached => !_hasSink || !isSuccess,
            PipelineOutputPolicy.SuppressAllWhenSinkAttached => !_hasSink,
            PipelineOutputPolicy.EmitFailuresOnlyWhenSinkAttached => !_hasSink || isFailure,
            PipelineOutputPolicy.SuppressAll => false,
            _ => throw new InvalidOperationException(
                $"Unsupported output policy '{_options.OutputPolicy}'."),
        };
}
