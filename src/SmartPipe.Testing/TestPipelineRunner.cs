using SmartPipe.Core;

namespace SmartPipe.Testing;

/// <summary>Executes a definition once and collects a bounded number of emitted results.</summary>
public static class TestPipelineRunner
{
    /// <summary>Drains emitted results in channel order, joins the run and returns its final metrics.</summary>
    /// <remarks>Item failures are data. Runtime faults, cancellation and limit violations propagate.
    /// The output policy and channel drop modes still apply. Supply a deadline for open-ended tests.</remarks>
    public static async Task<PipelineTestResult<TOutput>> RunAsync<TInput, TOutput>(
        PipelineDefinition<TInput, TOutput> definition,
        int maxResults,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentOutOfRangeException.ThrowIfNegative(maxResults);
        cancellationToken.ThrowIfCancellationRequested();
        var results = new List<PipelineResult<TOutput>>();
        var metrics = await definition.ForEachAsync((result, _) =>
        {
            if (results.Count == maxResults)
                throw new InvalidOperationException("The pipeline emitted more than maxResults results.");
            results.Add(result);
            return ValueTask.CompletedTask;
        }, cancellationToken).ConfigureAwait(false);
        return new PipelineTestResult<TOutput>(results.AsReadOnly(), metrics);
    }
}

/// <summary>Read-only results emitted by a single run, plus final runtime counters.</summary>
/// <remarks>Emission counts reflect only the results read by the test. Compare with
/// <see cref="Metrics"/> when outputs can be suppressed or dropped.</remarks>
public sealed class PipelineTestResult<T>
{
    internal PipelineTestResult(IReadOnlyList<PipelineResult<T>> results, SmartPipeMetricsSnapshot metrics)
    {
        Results = results;
        Metrics = metrics;
        foreach (var result in results)
        {
            switch (result.Kind)
            {
                case PipelineResultKind.Success: SuccessCount++; break;
                case PipelineResultKind.Failure: FailureCount++; break;
                case PipelineResultKind.Filtered: FilteredCount++; break;
                case PipelineResultKind.Skipped: SkippedCount++; break;
            }
        }
    }

    /// <summary>Gets the emitted results in consumption order.</summary>
    public IReadOnlyList<PipelineResult<T>> Results { get; }

    /// <summary>Gets final metrics after completion and disposal.</summary>
    public SmartPipeMetricsSnapshot Metrics { get; }

    /// <summary>Gets the number of emitted successful results.</summary>
    public int SuccessCount { get; }

    /// <summary>Gets the number of emitted failure results.</summary>
    public int FailureCount { get; }

    /// <summary>Gets the number of emitted filtered results.</summary>
    public int FilteredCount { get; }

    /// <summary>Gets the number of emitted skipped results.</summary>
    public int SkippedCount { get; }
}
