#nullable enable

namespace SmartPipe.Core;

internal sealed class SinkExecutor<TOutput> : IDisposable
{
    private readonly Func<ValueTask> _stopCallbacksOnFaultAsync;
    public bool HasObservers { private get; init; } = true;
    private readonly IPipelineSink<TOutput>? _sink;
    private readonly string _pipelineId;
    private readonly string _runId;
    private readonly IPipelineClock _clock;
    private readonly Func<PipelineEvent, CancellationToken, ValueTask> _emitAsync;
    private readonly Action<double>? _recordSinkDuration;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public SinkExecutor(
        IPipelineSink<TOutput>? sink,
        string pipelineId,
        string runId,
        IPipelineClock clock,
        Func<PipelineEvent, CancellationToken, ValueTask> emitAsync,
        Action<double>? recordSinkDuration = null,
        Func<ValueTask>? stopCallbacksOnFaultAsync = null)
    {
        _stopCallbacksOnFaultAsync = stopCallbacksOnFaultAsync ?? (() => ValueTask.CompletedTask);
        _sink = sink;
        _pipelineId = pipelineId ?? throw new ArgumentNullException(nameof(pipelineId));
        _runId = runId ?? throw new ArgumentNullException(nameof(runId));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _emitAsync = emitAsync ?? throw new ArgumentNullException(nameof(emitAsync));
        _recordSinkDuration = recordSinkDuration;
    }

    public bool HasSink => _sink is not null;

    public async ValueTask WriteAsync(
        ProcessingEnvelope<TOutput> outputEnvelope,
        CancellationToken ct)
    {
        if (_sink is null)
            return;

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (HasObservers)
                await _emitAsync(
                        new SinkWriteStartedEvent(
                            _pipelineId,
                            _runId,
                            outputEnvelope.TraceId,
                            outputEnvelope.Attempt,
                            _clock.GetUtcNow()
                        ),
                        ct
                    )
                    .ConfigureAwait(false);

            try
            {
                var started = _clock.GetTimestamp();
                await _sink.WriteAsync(outputEnvelope, ct).ConfigureAwait(false);
                var elapsed = _clock.GetElapsedTime(started, _clock.GetTimestamp());
                _recordSinkDuration?.Invoke(Math.Max(0, elapsed.TotalMilliseconds));
            }
            catch (Exception ex)
            {
                try
                {
                    await _stopCallbacksOnFaultAsync().ConfigureAwait(false);
                    if (HasObservers)
                        await _emitAsync(
                                new SinkWriteFailedEvent(
                                    _pipelineId,
                                    _runId,
                                    outputEnvelope.TraceId,
                                    outputEnvelope.Attempt,
                                    _clock.GetUtcNow(),
                                    ex
                                ),
                                ct
                            )
                            .ConfigureAwait(false);
                }
                catch (OperationCanceledException cancelled) when (
                    ct.IsCancellationRequested && cancelled.CancellationToken == ct)
                {
                    // A cancelled notification must not replace the write failure.
                }
                catch (Exception notificationError)
                {
                    if (!ReferenceEquals(ex, notificationError))
                        throw new AggregateException(ex, notificationError);
                }

                throw;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public void Dispose()
    {
        _writeGate.Dispose();
    }
}
