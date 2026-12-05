using System.Text;
using Microsoft.Extensions.Configuration;
using SmartPipe.Core;

namespace SmartPipe.Extensions.Hosting.Tests;

public sealed class RuntimeConfigurationMigrationTests
{
    [Fact]
    public void StrictBinding_AcceptsMigratedJsonAndProgrammaticOptions()
    {
        const string json = """
            {
              "SmartPipe": {
                "MaxConcurrency": 4,
                "OutputPolicy": "EmitFailuresOnlyWhenSinkAttached",
                "AdaptiveParallelism": {
                  "EvaluationInterval": "00:00:02",
                  "AdjustmentCooldown": "00:00:03"
                }
              }
            }
            """;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var bound = BindStrict(new ConfigurationBuilder().AddJsonStream(stream).Build());
        var programmatic = new PipelineRuntimeOptions
        {
            MaxConcurrency = 4,
            OutputPolicy = PipelineOutputPolicy.EmitFailuresOnlyWhenSinkAttached,
            AdaptiveParallelism = new AdaptiveParallelismOptions
            {
                EvaluationInterval = TimeSpan.FromSeconds(2),
                AdjustmentCooldown = TimeSpan.FromSeconds(3),
            },
        };

        Assert.Equal(programmatic.MaxConcurrency, bound.MaxConcurrency);
        Assert.Equal(programmatic.OutputPolicy, bound.OutputPolicy);
        Assert.Equal(programmatic.AdaptiveParallelism.EvaluationInterval, bound.AdaptiveParallelism.EvaluationInterval);
        Assert.Equal(programmatic.AdaptiveParallelism.AdjustmentCooldown, bound.AdaptiveParallelism.AdjustmentCooldown);
    }

    [Fact]
    public void StrictBinding_AcceptsMigratedEnvironmentKeysAndNumericPolicy()
    {
        var prefix = $"SMARTPIPE_MIGRATION_{Guid.NewGuid():N}_";
        var keys = new Dictionary<string, string>
        {
            [prefix + "SmartPipe__MaxConcurrency"] = "4",
            [prefix + "SmartPipe__OutputPolicy"] = "4",
            [prefix + "SmartPipe__AdaptiveParallelism__EvaluationInterval"] = "00:00:02",
            [prefix + "SmartPipe__AdaptiveParallelism__AdjustmentCooldown"] = "00:00:03",
        };

        try
        {
            foreach (var (key, value) in keys)
                Environment.SetEnvironmentVariable(key, value);

            var bound = BindStrict(new ConfigurationBuilder().AddEnvironmentVariables(prefix).Build());
            Assert.Equal(4, bound.MaxConcurrency);
            Assert.Equal(PipelineOutputPolicy.EmitFailuresOnlyWhenSinkAttached, bound.OutputPolicy);
            Assert.Equal(TimeSpan.FromSeconds(2), bound.AdaptiveParallelism.EvaluationInterval);
            Assert.Equal(TimeSpan.FromSeconds(3), bound.AdaptiveParallelism.AdjustmentCooldown);
        }
        finally
        {
            foreach (var key in keys.Keys)
                Environment.SetEnvironmentVariable(key, null);
        }
    }

    [Theory]
    [InlineData("MaxDegreeOfParallelism", "8")]
    [InlineData("AdaptiveParallelism:SampleInterval", "00:00:08")]
    [InlineData("AdaptiveParallelism:Cooldown", "00:00:08")]
    [InlineData("OrderingMode", "PreserveInputOrder")]
    [InlineData("OutputMode", "FailuresOnlyWhenSinkAttached")]
    public void StrictBinding_RejectsLegacyKeysEvenWhenTheReplacementExists(string key, string value)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SmartPipe:MaxConcurrency"] = "4",
            ["SmartPipe:OutputPolicy"] = "EmitFailuresOnlyWhenSinkAttached",
            ["SmartPipe:AdaptiveParallelism:EvaluationInterval"] = "00:00:02",
            ["SmartPipe:AdaptiveParallelism:AdjustmentCooldown"] = "00:00:03",
            [$"SmartPipe:{key}"] = value,
        }).Build();

        var exception = Assert.Throws<InvalidOperationException>(() => BindStrict(configuration));
        Assert.Contains(key.Split(':')[^1], exception.ToString(), StringComparison.Ordinal);
    }

    private static PipelineRuntimeOptions BindStrict(IConfiguration configuration) => configuration
        .GetSection("SmartPipe")
        .Get<PipelineRuntimeOptions>(options => options.ErrorOnUnknownConfiguration = true)
        ?? throw new InvalidOperationException("Missing SmartPipe options.");
}
