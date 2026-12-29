#nullable enable

using System.Threading.Channels;
using SmartPipe.Shared;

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

    public ChannelWrite WriteSuccessAsync(ProcessingEnvelope<TOutput> envelope, CancellationToken ct)
    {
        if (!ShouldEmit(PipelineResultKind.Success))
            return default;

        var result = PipelineResult<TOutput>.Success(envelope.Payload, envelope.TraceId);
        return ChannelWrite.Start(_writer, new PipelineOutput<TOutput>(envelope, result), ct);
    }

    public ChannelWrite WriteAsync(PipelineOutput<TOutput> output, CancellationToken ct) =>
        ShouldEmit(output.Result) ? ChannelWrite.Start(_writer, output, ct) : default;

    public bool ShouldEmit(PipelineResult<TOutput> result)
        => ShouldEmit(_options.OutputPolicy, _hasSink, result.IsSuccess, result.IsFailure);

    public bool ShouldEmit(PipelineResultKind kind)
        => ShouldEmit(_options.OutputPolicy, _hasSink, kind);

    internal static bool ShouldEmit(PipelineOutputPolicy policy, bool hasSink, PipelineResultKind kind) =>
        ShouldEmit(policy, hasSink, kind == PipelineResultKind.Success, kind == PipelineResultKind.Failure);

    private static bool ShouldEmit(PipelineOutputPolicy policy, bool hasSink, bool isSuccess, bool isFailure) =>
        policy switch
        {
            PipelineOutputPolicy.EmitAll => true,
            PipelineOutputPolicy.EmitFailuresOnly => isFailure,
            PipelineOutputPolicy.SuppressSuccessWhenSinkAttached => !hasSink || !isSuccess,
            PipelineOutputPolicy.SuppressAllWhenSinkAttached => !hasSink,
            PipelineOutputPolicy.EmitFailuresOnlyWhenSinkAttached => !hasSink || isFailure,
            PipelineOutputPolicy.SuppressAll => false,
            _ => throw new InvalidOperationException($"Unsupported output policy '{policy}'."),
        };
}
