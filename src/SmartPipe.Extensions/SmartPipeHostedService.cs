using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmartPipe.Core;

namespace SmartPipe.Extensions;

/// <summary>
/// Hosted service for running typed SmartPipe pipelines.
/// </summary>
/// <typeparam name="TInput">Pipeline input type.</typeparam>
/// <typeparam name="TOutput">Pipeline output type.</typeparam>
public class SmartPipeHostedService<TInput, TOutput> : BackgroundService
{
    private readonly ISmartPipeFactory<TInput, TOutput> _typedFactory;
    private readonly ILogger<SmartPipeHostedService<TInput, TOutput>> _logger;
    private readonly SmartPipeHostedServiceOptions _options;
    private readonly IHostApplicationLifetime? _applicationLifetime;
    private readonly TaskCompletionSource<PipelineRun<TOutput>?> _activation =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _drainStarted;

    /// <summary>
    /// Initializes a new instance of <see cref="SmartPipeHostedService{TInput, TOutput}"/>.
    /// </summary>
    /// <param name="typedFactory">Factory used to create a fresh typed runtime for the hosted run.</param>
    /// <param name="logger">Logger for diagnostic information.</param>
    public SmartPipeHostedService(
        ISmartPipeFactory<TInput, TOutput> typedFactory,
        ILogger<SmartPipeHostedService<TInput, TOutput>> logger)
        : this(
            typedFactory,
            logger,
            Options.Create(new SmartPipeHostedServiceOptions()),
            applicationLifetime: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of <see cref="SmartPipeHostedService{TInput, TOutput}"/>.
    /// </summary>
    /// <param name="typedFactory">Factory used to create a fresh typed runtime for the hosted run.</param>
    /// <param name="logger">Logger for diagnostic information.</param>
    /// <param name="options">Hosted service lifecycle options.</param>
    /// <param name="applicationLifetime">Optional host application lifetime used for StopApplication behavior.</param>
    public SmartPipeHostedService(
        ISmartPipeFactory<TInput, TOutput> typedFactory,
        ILogger<SmartPipeHostedService<TInput, TOutput>> logger,
        IOptions<SmartPipeHostedServiceOptions> options,
        IHostApplicationLifetime? applicationLifetime = null)
    {
        _typedFactory = typedFactory ?? throw new ArgumentNullException(nameof(typedFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _options.Validate();
        _applicationLifetime = applicationLifetime;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _logger.LogInformation(
            "Typed SmartPipe pipeline starting for {TInput} -> {TOutput}",
            typeof(TInput).Name,
            typeof(TOutput).Name);

        PipelineRun<TOutput>? run = null;
        try
        {
            var activated = await _typedFactory.StartAsync(ct).ConfigureAwait(false);
            if (!_activation.TrySetResult(activated))
            {
                // The host stopped waiting before the factory returned.
                await activated.DisposeAsync().ConfigureAwait(false);
                return;
            }

            run = activated;
            await run.Completion.ConfigureAwait(false);
            _logger.LogInformation("Typed SmartPipe pipeline completed normally");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogInformation("Typed SmartPipe pipeline cancelled, draining...");
            if (run is not null)
                await DrainPipelineAsync(run, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Typed SmartPipe pipeline faulted due to unhandled exception");
            HandlePipelineFault(ex);
        }
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken ct)
    {
        _logger.LogInformation("Typed SmartPipe pipeline stopping, draining...");

        List<Exception> errors = [];
        var skipDrain = ct.IsCancellationRequested;
        if (ExecuteTask is not { } execution)
        {
            await base.StopAsync(ct).ConfigureAwait(false);
            return;
        }

        if (skipDrain)
            Interlocked.Exchange(ref _drainStarted, 1);
        Task? pendingStop = null;
        if (!_activation.Task.IsCompleted)
        {
            // Cancel pending activation first. A factory may need that signal to return.
            // Waiting only for base.StopAsync would deadlock a run that needs draining.
            // An expired host token still signals shutdown, but must not wait
            // indefinitely for a factory that has not returned its run yet.
            pendingStop = base.StopAsync(ct);
            await Task.WhenAny(_activation.Task, execution, pendingStop).ConfigureAwait(false);
        }

        // Close the handoff even if activation failed or the host deadline elapsed.
        _activation.TrySetResult(null);
        var run = await _activation.Task.ConfigureAwait(false);
        if (skipDrain)
        {
            _logger.LogWarning("Typed SmartPipe pipeline graceful drain skipped because host cancellation was already requested");
        }
        else if (run is not null)
        {
            await CollectStopExceptionAsync(errors, () => DrainPipelineAsync(run, ct)).ConfigureAwait(false);
        }

        // The deadline can also expire during drain. Disposal below may be
        // required for the execution task to finish.
        await CollectStopExceptionAsync(errors, () => pendingStop ?? base.StopAsync(ct)).ConfigureAwait(false);
        CollectExecuteTaskExceptions(errors);
        if (run is not null)
            await CollectStopExceptionAsync(errors, () => run.DisposeAsync().AsTask()).ConfigureAwait(false);
        ThrowIfStopFailed(errors);
    }

    private async Task DrainPipelineAsync(PipelineRun<TOutput> run, CancellationToken stoppingToken)
    {
        if (Interlocked.Exchange(ref _drainStarted, 1) != 0)
            return;

        using var timeoutCts = new CancellationTokenSource(_options.DrainTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken,
            timeoutCts.Token);
        try
        {
            await run.DrainAsync(_options.DrainTimeout, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                ex,
                "Typed SmartPipe pipeline drain aborted by host cancellation");
        }
        catch (OperationCanceledException ex) when (timeoutCts.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Typed SmartPipe pipeline drain timed out after {Timeout}", _options.DrainTimeout);
        }
        catch (TimeoutException ex)
        {
            _logger.LogWarning(ex, "Typed SmartPipe pipeline drain timed out after {Timeout}", _options.DrainTimeout);
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogInformation(
                ex,
                "Typed SmartPipe pipeline drain observed pipeline cancellation");
        }
    }

    private static async Task CollectStopExceptionAsync(
        List<Exception> errors,
        Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            errors.Add(ex);
        }
    }

    private void CollectExecuteTaskExceptions(List<Exception> errors)
    {
        var executeTask = ExecuteTask;
        if (executeTask?.IsFaulted != true || executeTask.Exception is null)
            return;

        foreach (var exception in executeTask.Exception.InnerExceptions)
        {
            var alreadyRecorded = false;
            foreach (var existing in errors)
            {
                if (ReferenceEquals(existing, exception))
                {
                    alreadyRecorded = true;
                    break;
                }
            }

            if (!alreadyRecorded)
                errors.Add(exception);
        }
    }

    private static void ThrowIfStopFailed(IReadOnlyList<Exception> errors)
    {
        if (errors.Count == 0)
            return;

        if (errors.Count == 1)
            ExceptionDispatchInfo.Capture(errors[0]).Throw();

        throw new AggregateException(errors);
    }

    private void HandlePipelineFault(Exception exception)
    {
        switch (_options.FailureBehavior)
        {
            case SmartPipeHostedFailureBehavior.StopApplication:
                if (_applicationLifetime is not null)
                {
                    _applicationLifetime.StopApplication();
                    return;
                }

                throw new InvalidOperationException(
                    "Hosted SmartPipe pipeline faulted and no IHostApplicationLifetime was available to stop the host.",
                    exception);
            case SmartPipeHostedFailureBehavior.Rethrow:
                ExceptionDispatchInfo.Capture(exception).Throw();
                return;
            case SmartPipeHostedFailureBehavior.MarkUnhealthyAndKeepHostAlive:
            case SmartPipeHostedFailureBehavior.Ignore:
                return;
            default:
                throw new ArgumentOutOfRangeException(
                    nameof(SmartPipeHostedServiceOptions.FailureBehavior),
                    _options.FailureBehavior,
                    "Hosted service failure behavior is invalid.");
        }
    }
}
