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

    public ValueTask WriteSuccessAsync(ProcessingEnvelope<TOutput> envelope, CancellationToken ct)
    {
        if (!ShouldEmit(PipelineResultKind.Success))
            return ValueTask.CompletedTask;

        var result = PipelineResult<TOutput>.Success(envelope.Payload, envelope.TraceId);
        return _writer.WriteAsync(new PipelineOutput<TOutput>(envelope, result), ct);
    }

    public async ValueTask WriteAsync(
        PipelineOutput<TOutput> output,
        CancellationToken ct)
    {
        if (ShouldEmit(output.Result))
            await _writer.WriteAsync(output, ct).ConfigureAwait(false);
    }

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
