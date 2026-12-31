using System.Threading.Channels;

namespace SmartPipe.Core.Tests.Definitions;

public sealed class FlowWarningTests
{
    [Theory]
    [InlineData(PipelineOutputPolicy.EmitAll, false, false, "SPF001")]
    [InlineData(PipelineOutputPolicy.EmitAll, false, true, "")]
    [InlineData(PipelineOutputPolicy.SuppressSuccessWhenSinkAttached, true, false, "SPF001")]
    [InlineData(PipelineOutputPolicy.SuppressSuccessWhenSinkAttached, true, true, "")]
    [InlineData(PipelineOutputPolicy.EmitFailuresOnlyWhenSinkAttached, false, true, "")]
    [InlineData(PipelineOutputPolicy.EmitFailuresOnlyWhenSinkAttached, true, false, "SPF001")]
    [InlineData(PipelineOutputPolicy.SuppressAllWhenSinkAttached, true, false, "")]
    [InlineData(PipelineOutputPolicy.SuppressAllWhenSinkAttached, false, false, "SPF001")]
    [InlineData(PipelineOutputPolicy.EmitFailuresOnly, false, false, "SPF001,SPF004")]
    [InlineData(PipelineOutputPolicy.EmitFailuresOnly, false, true, "SPF004")]
    [InlineData(PipelineOutputPolicy.SuppressAll, false, false, "SPF004")]
    [InlineData(PipelineOutputPolicy.SuppressAll, true, false, "")]
    public void ReaderIntentAndSinkDetermineWarnings(
        PipelineOutputPolicy policy, bool sink, bool read, string expected)
    {
        var definition = Create(new PipelineRuntimeOptions { OutputPolicy = policy }, sink);
        var warnings = definition.GetFlowWarnings(read);
        Assert.Equal(expected, string.Join(",", warnings.Select(w => w.Code)));
        Assert.All(warnings, warning =>
        {
            Assert.False(string.IsNullOrWhiteSpace(warning.Message));
            Assert.DoesNotContain("private-key", warning.Message);
        });
    }

    [Theory]
    [InlineData(BoundedChannelFullMode.DropNewest)]
    [InlineData(BoundedChannelFullMode.DropOldest)]
    [InlineData(BoundedChannelFullMode.DropWrite)]
    public void DropRisksAreIndependentAndExcludeSuppressedChannels(BoundedChannelFullMode mode)
    {
        var both = Create(new PipelineRuntimeOptions { MaxConcurrency = 2, InputFullMode = mode, OutputFullMode = mode }, true);
        Assert.Equal(["SPF002", "SPF003"], both.GetFlowWarnings(true).Select(w => w.Code));
        Assert.Equal(["SPF002", "SPF003"], both.GetFlowWarnings(false).Select(w => w.Code));

        var inputOnly = Create(new PipelineRuntimeOptions
        {
            MaxConcurrency = 2,
            InputFullMode = mode,
            OutputFullMode = mode,
            OutputPolicy = PipelineOutputPolicy.SuppressAll,
        }, true);
        Assert.Equal("SPF002", Assert.Single(inputOnly.GetFlowWarnings(false)).Code);

        Assert.True(both.UsesInputChannel);
        var outputOnly = Create(new PipelineRuntimeOptions { InputFullMode = mode, OutputFullMode = mode }, false);
        Assert.False(outputOnly.UsesInputChannel);
        Assert.Equal("SPF003", Assert.Single(outputOnly.GetFlowWarnings(true)).Code);
    }

    [Fact]
    public async Task SingleWorkerBypassesLossyInputChannel()
    {
        var definition = PipelineDefinitionBuilder.From(new PipelineKey("serial"),
                PipelineComponent.RuntimeOwned<IPipelineSource<int>>((_, _) => ValueTask.FromResult(
                    PipelineSource.FromAsyncEnumerable(Enumerable.Range(1, 200).ToAsyncEnumerable()))))
            .WithRuntimeOptions(new PipelineRuntimeOptions
            {
                MaxConcurrency = 1,
                InputCapacity = 1,
                InputFullMode = BoundedChannelFullMode.DropWrite,
                OutputCapacity = 1,
            }).Build();
        Assert.False(definition.UsesInputChannel);
        Assert.Empty(definition.GetFlowWarnings(true));
        var seen = 0;
        var metrics = await definition.ForEachAsync((result, _) =>
        {
            Assert.Equal(++seen, result.Value);
            return ValueTask.CompletedTask;
        }, TestContext.Current.CancellationToken);
        Assert.Equal(200, seen);
        Assert.Equal(0, metrics.ItemsDropped);
    }

    [Theory]
    [InlineData(ObserverDispatchMode.Inline, ObserverFailureMode.Ignore, ObserverReliability.Critical, "SPF006")]
    [InlineData(ObserverDispatchMode.BufferedBestEffort, ObserverFailureMode.Ignore, ObserverReliability.BestEffort, "SPF005")]
    [InlineData(ObserverDispatchMode.BufferedBestEffort, ObserverFailureMode.Ignore, ObserverReliability.Critical, "SPF005,SPF006")]
    [InlineData(ObserverDispatchMode.BufferedReliable, ObserverFailureMode.UseRegistrationPolicy, ObserverReliability.Critical, "")]
    [InlineData(ObserverDispatchMode.BufferedReliable, ObserverFailureMode.Ignore, ObserverReliability.BestEffort, "")]
    public void ObserverRisks_RequireAnObserverAndRespectWaitTimeoutAndReliability(
        ObserverDispatchMode mode, ObserverFailureMode failure, ObserverReliability reliability, string expected)
    {
        var builder = PipelineDefinitionBuilder.From(new PipelineKey("private-key"),
            PipelineComponent.RuntimeOwned<IPipelineSource<int>>((_, _) => throw new InvalidOperationException()))
            .WithRuntimeOptions(new PipelineRuntimeOptions
            {
                ObserverDispatch = new ObserverDispatchOptions { Mode = mode, FailureMode = failure },
            });

        Assert.Empty(builder.Build().GetFlowWarnings(true));
        var definition = builder.WithObserver(new ActivationObserver(), reliability)
            .WithObserver(new ActivationObserver(), reliability).Build();
        Assert.Equal(expected, string.Join(",", definition.GetFlowWarnings(true).Select(w => w.Code)));
    }

    [Fact]
    public void ExplicitFaultPolicyOverriddenByIgnore_ProducesOneAdvisoryEvenForBestEffortRegistrations()
    {
        var definition = PipelineDefinitionBuilder.From(new PipelineKey("private-key"),
            PipelineComponent.RuntimeOwned<IPipelineSource<int>>((_, _) => throw new InvalidOperationException()))
            .WithRuntimeOptions(new PipelineRuntimeOptions
            {
                ObserverDispatch = new ObserverDispatchOptions { FailureMode = ObserverFailureMode.Ignore },
            })
            .WithObserver(new ActivationObserver(), failurePolicy: ObserverFailurePolicy.FaultPipeline)
            .Build();
        Assert.Equal("SPF006", Assert.Single(definition.GetFlowWarnings(true)).Code);
    }

    private static PipelineDefinition<int, int> Create(PipelineRuntimeOptions options, bool sink)
    {
        var builder = PipelineDefinitionBuilder.From(new PipelineKey("private-key"),
            PipelineComponent.RuntimeOwned<IPipelineSource<int>>((_, _) => throw new InvalidOperationException()))
            .WithRuntimeOptions(options);
        return sink
            ? builder.To(PipelineComponent.RuntimeOwned<IPipelineSink<int>>((_, _) => throw new InvalidOperationException()))
            : builder.Build();
    }
}
