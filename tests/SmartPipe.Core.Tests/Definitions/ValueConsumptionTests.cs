using System.Threading.Channels;

namespace SmartPipe.Core.Tests.Definitions;

public sealed class ValueConsumptionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task StrictTerminals_ConsumeOnlySuccessfulValuesAndRespectLimit()
    {
        var definition = Create(() => Enumerable.Range(1, 25).ToAsyncEnumerable()).Build();
        Assert.Equal(Enumerable.Range(1, 25), await definition.ToListAsync(25, Token));
        Assert.Equal(25L, await definition.CountAsync(Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => definition.ToListAsync(24, Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => definition.ToListAsync(-1, Token));
        Assert.Empty(await Create(() => AsyncEnumerable.Empty<int>()).Build().ToListAsync(0, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => definition.ConsumeAsync(Token));
    }

    [Fact]
    public async Task ConsumeAsync_ObservesSinkFailuresAndReturnsFinalMetrics()
    {
        var written = new List<int>();
        var definition = Create(() => Enumerable.Range(1, 10).ToAsyncEnumerable())
            .To(PipelineComponent.RuntimeOwned<IPipelineSink<int>>((_, _) =>
                ValueTask.FromResult(PipelineSink.FromFunc<int>((item, _) =>
                {
                    written.Add(item);
                    return ValueTask.CompletedTask;
                }))));
        await Assert.ThrowsAsync<InvalidOperationException>(() => definition.CountAsync(Token));
        Assert.Empty(written);
        var metrics = await definition.ConsumeAsync(Token);
        Assert.Equal(10, metrics.ItemsProcessed);
        Assert.Equal(Enumerable.Range(1, 10), written);
        var failure = new IOException();
        var failing = Create(() => Enumerable.Range(1, 10).ToAsyncEnumerable())
            .To(PipelineComponent.RuntimeOwned<IPipelineSink<int>>((_, _) =>
                ValueTask.FromResult(PipelineSink.FromFunc<int>((_, _) => throw failure))));
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => failing.ConsumeAsync(Token)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ItemFailure_DoesNotReturnPartialSuccess(int terminal)
    {
        var failure = new FormatException("private details");
        var builder = Create(() => Enumerable.Range(1, 5).ToAsyncEnumerable())
            .Transform(new("map"), PipelineComponent.RuntimeOwned<IPipelineTransformer<int, int>>(
                (_, _) => ValueTask.FromResult(PipelineTransformer.FromFunc<int, int>(
                    (n, _) => n == 2 ? throw failure : ValueTask.FromResult(n)))));
        var definition = builder.Build();
        Task Run() => terminal switch
        {
            0 => definition.ToListAsync(10, Token),
            1 => definition.CountAsync(Token),
            2 => definition.ReadValuesAsync(Token).ToListAsync(Token).AsTask(),
            _ => builder.To(PipelineComponent.RuntimeOwned<IPipelineSink<int>>(
                (_, _) => ValueTask.FromResult(PipelineSink.FromFunc<int>((_, _) => ValueTask.CompletedTask))))
                .ConsumeAsync(Token)
        };
        var error = await Assert.ThrowsAsync<PipelineItemException>(Run);
        Assert.Equal(2UL, error.TraceId);
        Assert.Same(failure, error.InnerException);
        Assert.Same(failure, error.Error.InnerException);
        Assert.DoesNotContain("private details", error.Message);
    }

    [Theory]
    [InlineData(1, BoundedChannelFullMode.Wait, BoundedChannelFullMode.Wait, PipelineOutputPolicy.SuppressAll)]
    [InlineData(1, BoundedChannelFullMode.Wait, BoundedChannelFullMode.Wait, PipelineOutputPolicy.EmitFailuresOnly)]
    [InlineData(1, BoundedChannelFullMode.Wait, BoundedChannelFullMode.DropNewest, PipelineOutputPolicy.EmitAll)]
    [InlineData(2, BoundedChannelFullMode.DropOldest, BoundedChannelFullMode.Wait, PipelineOutputPolicy.EmitAll)]
    public async Task UnsafePolicies_RejectBeforeActivation(int workers, BoundedChannelFullMode input,
        BoundedChannelFullMode output, PipelineOutputPolicy policy)
    {
        var starts = 0;
        var definition = Create(() =>
        {
            starts++;
            return AsyncEnumerable.Empty<int>();
        }).WithRuntimeOptions(new PipelineRuntimeOptions
        {
            MaxConcurrency = workers,
            InputFullMode = input,
            OutputFullMode = output,
            OutputPolicy = policy
        }).Build();
        await Assert.ThrowsAsync<InvalidOperationException>(() => definition.ToListAsync(3, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => definition.CountAsync(Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => definition.ReadValuesAsync(Token).ToListAsync(Token).AsTask());
        Assert.Equal(0, starts);
    }

    private static PipelineDefinitionBuilder<int> Create(Func<IAsyncEnumerable<int>> items) =>
        PipelineDefinitionBuilder.From(new PipelineKey("source"),
                PipelineComponent.RuntimeOwned<IPipelineSource<int>>((_, _) =>
                    ValueTask.FromResult(PipelineSource.FromAsyncEnumerable(items()))))
            .WithRuntimeOptions(new PipelineRuntimeOptions { OutputCapacity = 1 });
}
