using System.Text.Json;
using System.Threading.Channels;

namespace SmartPipe.Core.Tests.Definitions;

public sealed class DescriptionTests
{
    [Fact]
    public void Description_IsResourceFreeAndNeverActivatesUserCode()
    {
        var definition = Create(new PipelineRuntimeOptions
        {
            MaxConcurrency = 3,
            InputCapacity = 8,
            OutputCapacity = 5,
            OutputFullMode = BoundedChannelFullMode.DropWrite,
        }, new StageFailureOptions
        {
            ExceptionClassifier = _ => throw new InvalidOperationException("private"),
            Retry = new RetryPolicy(2, retryOn: _ => throw new InvalidOperationException("private")),
            Timeout = new TimeoutPolicy { StageTimeout = TimeSpan.FromSeconds(1) },
            CircuitBreaker = new CircuitBreakerPolicy()
        });
        var description = definition.Describe(willReadOutputs: true, requireOrderedResults: true);
        Assert.Equal("orders", description.Key);
        Assert.Equal(8, description.InputCapacity);
        Assert.Equal(5, description.OutputCapacity);
        Assert.True(description.HasSink);
        Assert.Equal(3, description.MaxConcurrency);
        var stage = Assert.Single(description.Stages);
        Assert.Equal("map", stage.Key);
        Assert.Equal(2, stage.MaxRetries);
        Assert.Equal(TimeSpan.FromSeconds(1), stage.StageTimeout);
        Assert.Equal(CircuitBreakerSamplingMode.Exact, stage.CircuitBreaker?.SamplingMode);
        Assert.True(stage.RetryBlockedByTimeout);
        Assert.Equal(["SPF003", "SPF007", "SPF008", "SPF010"], description.Warnings.Select(w => w.Code));
        Assert.DoesNotContain("private", JsonSerializer.Serialize(description));
        Assert.Equal("SPF003", Assert.Single(definition.GetFlowWarnings(true)).Code);
        Assert.Throws<NotSupportedException>(() => ((IList<PipelineStageDescription>)description.Stages).Clear());
    }

    [Theory]
    [InlineData(105, 0, RetryJitterMode.None, true)]
    [InlineData(106, 0, RetryJitterMode.None, false)]
    [InlineData(150, 51, RetryJitterMode.None, true)]
    [InlineData(150, 50, RetryJitterMode.None, false)]
    [InlineData(50, 20, RetryJitterMode.Full, false)]
    [InlineData(50, 51, RetryJitterMode.Full, true)]
    [InlineData(-1, 200, RetryJitterMode.None, false)]
    public void RetryWarning_RequiresEvenTheShortestDelayToExceedBudget(int stageMs, int attemptMs,
        RetryJitterMode jitter, bool expected)
    {
        var definition = Create(new PipelineRuntimeOptions(), new StageFailureOptions
        {
            Retry = new RetryPolicy(delay: TimeSpan.FromMilliseconds(100)) { Jitter = jitter },
            Timeout = new TimeoutPolicy
            {
                StageTimeout = TimeSpan.FromMilliseconds(stageMs),
                AttemptTimeout = attemptMs == 0 ? null : TimeSpan.FromMilliseconds(attemptMs)
            }
        });
        var description = definition.Describe(willReadOutputs: true);
        Assert.Null(description.InputCapacity);
        Assert.Equal(expected, description.Warnings.Any(w => w.Code == "SPF010"));
        Assert.Equal(expected, description.Stages[0].RetryBlockedByTimeout);
    }

    private static PipelineDefinition<int, int> Create(PipelineRuntimeOptions options, StageFailureOptions failure) =>
        PipelineDefinitionBuilder.From(new PipelineKey("orders"),
                PipelineComponent.RuntimeOwned<IPipelineSource<int>>((_, _) => throw new InvalidOperationException()))
            .WithRuntimeOptions(options)
            .Transform(new("map"), PipelineComponent.RuntimeOwned<IPipelineTransformer<int, int>>(
                (_, _) => throw new InvalidOperationException()), failure)
            .To(PipelineComponent.RuntimeOwned<IPipelineSink<int>>((_, _) => throw new InvalidOperationException()));
}
