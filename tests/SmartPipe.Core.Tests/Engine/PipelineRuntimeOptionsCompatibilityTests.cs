using SmartPipe.Core;

namespace SmartPipe.Core.Tests.Engine;

public sealed class PipelineRuntimeOptionsCompatibilityTests
{
    [Theory]
    [InlineData(PipelineOutputPolicy.EmitAll, 0)]
    [InlineData(PipelineOutputPolicy.EmitFailuresOnly, 1)]
    [InlineData(PipelineOutputPolicy.SuppressSuccessWhenSinkAttached, 2)]
    [InlineData(PipelineOutputPolicy.SuppressAllWhenSinkAttached, 3)]
    [InlineData(PipelineOutputPolicy.EmitFailuresOnlyWhenSinkAttached, 4)]
    [InlineData(PipelineOutputPolicy.SuppressAll, 5)]
    public void OutputPolicy_KeepsItsConfigurationValueAndPassesValidation(PipelineOutputPolicy policy, int value)
    {
        Assert.Equal(value, (int)policy);
        var options = new PipelineRuntimeOptions { OutputPolicy = policy };
        options.Validate();
    }

    [Fact]
    public void DefaultOutputPolicy_PassesValidation() => new PipelineRuntimeOptions().Validate();

    [Fact]
    public void LegacyOutputMode_IsAbsentFromTheRuntimeOptionsApi()
    {
        var optionsType = typeof(PipelineRuntimeOptions);
        Assert.Null(optionsType.GetProperty("OutputMode"));
        Assert.Null(optionsType.Assembly.GetType("SmartPipe.Core.PipelineOutputMode"));
    }

    [Fact]
    public void RemovedRuntimeAliases_AreAbsentFromTheApi()
    {
        var runtime = typeof(PipelineRuntimeOptions);
        Assert.Null(runtime.GetProperty("MaxDegreeOfParallelism"));
        Assert.Null(runtime.GetProperty("OrderingMode"));
        Assert.Null(runtime.Assembly.GetType("SmartPipe.Core.PipelineOrderingMode"));
        Assert.Null(typeof(AdaptiveParallelismOptions).GetProperty("SampleInterval"));
        Assert.Null(typeof(AdaptiveParallelismOptions).GetProperty("Cooldown"));
    }
}
