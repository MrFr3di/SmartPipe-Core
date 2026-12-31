using System.Threading.Channels;

namespace SmartPipe.Core.Tests.Definitions;

public sealed class OutputInspectionTests
{
    [Theory]
    [InlineData(PipelineOutputPolicy.EmitAll, true, true, true)]
    [InlineData(PipelineOutputPolicy.EmitFailuresOnly, false, true, false)]
    [InlineData(PipelineOutputPolicy.SuppressSuccessWhenSinkAttached, false, true, true)]
    [InlineData(PipelineOutputPolicy.SuppressAllWhenSinkAttached, false, false, false)]
    [InlineData(PipelineOutputPolicy.EmitFailuresOnlyWhenSinkAttached, false, true, false)]
    [InlineData(PipelineOutputPolicy.SuppressAll, false, false, false)]
    public void Inspection_DoesNotActivateFactories(
        PipelineOutputPolicy policy, bool success, bool failure, bool other)
    {
        var builder = PipelineDefinitionBuilder.From(new PipelineKey("inspect"),
            PipelineComponent.RuntimeOwned<IPipelineSource<int>>((_, _) => throw new InvalidOperationException()))
            .WithRuntimeOptions(new PipelineRuntimeOptions { OutputPolicy = policy });
        var definition = builder.To(PipelineComponent.RuntimeOwned<IPipelineSink<int>>(
            (_, _) => throw new InvalidOperationException()));

        Assert.Equal(1024, definition.EffectiveOutputCapacity);
        Assert.Equal(success, definition.EmitsOutput(PipelineResultKind.Success));
        Assert.Equal(failure, definition.EmitsOutput(PipelineResultKind.Failure));
        Assert.Equal(other, definition.EmitsOutput(PipelineResultKind.Filtered));
        Assert.Equal(other, definition.EmitsOutput(PipelineResultKind.Skipped));
        Assert.Equal(success || failure || other, definition.CanBlockOnOutput);
        Assert.Throws<ArgumentOutOfRangeException>(() => definition.EmitsOutput((PipelineResultKind)99));

        var withoutSink = builder.Build();
        Assert.Equal(policy != PipelineOutputPolicy.SuppressAll, withoutSink.CanBlockOnOutput);
        Assert.Equal(policy is not (PipelineOutputPolicy.SuppressAll or PipelineOutputPolicy.EmitFailuresOnly),
            withoutSink.EmitsOutput(PipelineResultKind.Success));
    }

    [Fact]
    public async Task LossyOutput_AllowsEmissionWithoutWaitingForAReader()
    {
        var definition = PipelineDefinitionBuilder.From(new PipelineKey("drop"),
            PipelineComponent.RuntimeOwned<IPipelineSource<int>>((_, _) => ValueTask.FromResult(
                PipelineSource.FromAsyncEnumerable(Enumerable.Range(1, 3).ToAsyncEnumerable()))))
            .WithRuntimeOptions(new PipelineRuntimeOptions
            {
                OutputCapacity = 1,
                OutputFullMode = BoundedChannelFullMode.DropOldest,
            }).Build();
        Assert.False(definition.CanBlockOnOutput);
        Assert.True(definition.EmitsOutput(PipelineResultKind.Success));
        await using var run = await definition.StartAsync(TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(definition.EffectiveOutputCapacity, run.OutputCapacity);
        Assert.Equal(2, run.Metrics.OutputItemsDropped);
    }
}
