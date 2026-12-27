using SmartPipe.Core;

namespace SmartPipe.Extensions.Transforms.Tests;

public sealed class TransformPipelineTests
{
    [Fact]
    public async Task ReusableDefinition_ActivatesLazilyAndPreservesFilteredResults()
    {
        var calls = 0;
        var source = TransformPipeline.FromAsyncEnumerable(new PipelineKey("numbers"), () =>
        {
            calls++;
            return Enumerable.Range(1, 4).ToAsyncEnumerable();
        });
        var definition = source
            .Where(new("even"), n => n % 2 == 0)
            .Select(new("double"), n => n * 2)
            .WhereAsync(new("positive"), (n, token) => ValueTask.FromResult(n > 0 && token.CanBeCanceled))
            .SelectAsync(new("text"), (n, _) => ValueTask.FromResult(n.ToString()))
            .WithRuntimeOptions(new PipelineRuntimeOptions { OutputCapacity = 1 })
            .Build();

        Assert.Equal(0, calls);
        Assert.True(definition.IsReusable);
        Assert.Empty(source.Build().Stages);
        Assert.Equal(["even", "double", "positive", "text"], definition.Stages.Select(stage => stage.Key.Value));
        for (var i = 1; i <= 2; i++)
        {
            await using var run = await definition.StartAsync(TestContext.Current.CancellationToken);
            var outputs = await run.ReadResultsAsync(TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);
            await run.Completion;
            Assert.Equal(i, calls);
            Assert.Equal(2, outputs.Count(result => result.Kind == PipelineResultKind.Filtered));
            Assert.Equal(["4", "8"], outputs.Where(result => result.IsSuccess).Select(result => result.Value));
        }
    }

    [Fact]
    public async Task SelectorException_UsesCoreFailurePolicy()
    {
        var definition = TransformPipeline.FromAsyncEnumerable(
                new PipelineKey("failure"), () => Enumerable.Range(0, 2).ToAsyncEnumerable())
            .Select(new("inverse"), n => 10 / n)
            .Build();
        await using var run = await definition.StartAsync(TestContext.Current.CancellationToken);
        var results = await run.ReadResultsAsync(TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);
        await run.Completion;
        Assert.True(results[0].IsFailure);
        Assert.Equal(10, results[1].Value);
    }
}
