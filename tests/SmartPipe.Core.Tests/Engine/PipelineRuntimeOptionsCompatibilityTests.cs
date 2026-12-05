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

#pragma warning disable CS0618 // Characterize the published aliases before removal.
    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(4, 1, 4)]
    [InlineData(1, 4, 4)]
    [InlineData(4, 4, 4)]
    [InlineData(4, 8, null)]
    public void ConcurrencyAlias_ResolvesDefaultsAndRejectsConflicts(int canonical, int legacy, int? expected)
    {
        var options = new PipelineRuntimeOptions { MaxConcurrency = canonical, MaxDegreeOfParallelism = legacy };
        if (expected is null)
        {
            Assert.Throws<InvalidOperationException>(options.Validate);
            return;
        }

        options.Validate();
        Assert.Equal(expected, options.EffectiveMaxConcurrency);
    }

    [Fact]
    public void AdaptiveTimingAliases_ShareTheLastAssignedValue()
    {
        var options = new AdaptiveParallelismOptions
        {
            EvaluationInterval = TimeSpan.FromSeconds(2),
            SampleInterval = TimeSpan.FromSeconds(3),
            Cooldown = TimeSpan.FromSeconds(4),
            AdjustmentCooldown = TimeSpan.FromSeconds(5),
        };

        Assert.Equal(TimeSpan.FromSeconds(3), options.EvaluationInterval);
        Assert.Equal(TimeSpan.FromSeconds(5), options.Cooldown);
    }
#pragma warning restore CS0618
}
