using SmartPipe.Core;

namespace SmartPipe.Extensions.Transforms.Tests;

public sealed class DelegatePipelineTests
{
    [Fact]
    public async Task AsyncFactoryAndSink_ActivatePerRunAndOnlyWriteSuccesses()
    {
        var factories = 0;
        var writes = new List<string>();
        var definition = TransformPipeline.FromAsyncEnumerable<int>(new("delegates"), async ct =>
            {
                ct.ThrowIfCancellationRequested();
                await Task.Yield();
                return Enumerable.Range(++factories, 3).ToAsyncEnumerable();
            })
            .Where(new("odd"), x => x % 2 != 0)
            .Select(new("name"), x => $"item-{x}")
            .WithRuntimeOptions(new PipelineRuntimeOptions { OutputCapacity = 1 })
            .ToDelegate(async (item, token) =>
            {
                token.ThrowIfCancellationRequested();
                await Task.Yield();
                writes.Add(item);
            });

        Assert.True(definition.IsReusable);
        Assert.True(definition.HasSink);
        Assert.Equal(0, factories);
        var results = new List<PipelineResultKind>();
        for (var i = 0; i < 2; i++)
        {
            var metrics = await definition.ForEachAsync((result, _) =>
            {
                results.Add(result.Kind);
                return ValueTask.CompletedTask;
            }, TestContext.Current.CancellationToken);
            Assert.Equal(3, metrics.ItemsProcessed + metrics.ItemsFiltered);
        }
        Assert.Equal(2, factories);
        Assert.Equal(["item-1", "item-3", "item-3"], writes);
        Assert.Equal(3, results.Count);
        Assert.All(results, kind => Assert.Equal(PipelineResultKind.Filtered, kind));
    }

    [Fact]
    public async Task DirectSink_EmitsSuccessOnlyWhenConfiguredAndSerializesWritesWithinARun()
    {
        var active = 0;
        var writes = new List<int>();
        var read = new List<int>();
        var definition = TransformPipeline.FromAsyncEnumerable(new("write"),
                () => Enumerable.Range(1, 100).ToAsyncEnumerable())
            .WithRuntimeOptions(new PipelineRuntimeOptions
            {
                InputCapacity = 1,
                OutputCapacity = 1,
                OutputPolicy = PipelineOutputPolicy.EmitAll,
                MaxConcurrency = 4,
            })
            .ToDelegate(async (item, _) =>
            {
                Assert.Equal(1, Interlocked.Increment(ref active));
                await Task.Yield();
                writes.Add(item);
                Interlocked.Decrement(ref active);
            });
        var metrics = await definition.ForEachAsync((result, _) =>
        {
            read.Add(result.Value);
            return ValueTask.CompletedTask;
        }, TestContext.Current.CancellationToken);
        Assert.Equal(100, metrics.ItemsProcessed);
        Assert.Equal(Enumerable.Range(1, 100), writes.Order());
        Assert.Equal(Enumerable.Range(1, 100), read.Order());
    }

    [Fact]
    public async Task SinkFault_IsNotRetriedOrReplacedByChannelTermination()
    {
        var failure = new IOException("sink");
        var calls = 0;
        var definition = TransformPipeline.FromAsyncEnumerable(new("single-attempt"),
                () => Enumerable.Range(0, 5).ToAsyncEnumerable())
            .ToDelegate((_, _) =>
            {
                calls++;
                return ValueTask.FromException(failure);
            });
        var observed = await Assert.ThrowsAsync<IOException>(() =>
            definition.ForEachAsync((_, _) => ValueTask.CompletedTask, TestContext.Current.CancellationToken));
        Assert.Same(failure, observed);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task FactoryCancellationDuringActivation_DoesNotEnumerate()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var definition = TransformPipeline.FromAsyncEnumerable<int>(new("startup"), async token =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Enumerable.Empty<int>().ToAsyncEnumerable();
        }).Build();
        var completion = definition.ForEachAsync((_, _) => throw new InvalidOperationException(), cts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            completion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task NullFactoryResult_FailsActivation()
    {
        var definition = TransformPipeline.FromAsyncEnumerable<int>(new("missing"),
            _ => ValueTask.FromResult<IAsyncEnumerable<int>>(null!)).Build();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            definition.ForEachAsync((_, _) => ValueTask.CompletedTask, TestContext.Current.CancellationToken));
        Assert.Contains("factory", error.Message);
    }

    [Fact]
    public void NullDelegates_AreRejectedDuringComposition()
    {
        var source = TransformPipeline.FromAsyncEnumerable(new("validate"), () => Enumerable.Range(1, 1).ToAsyncEnumerable());
        Assert.Throws<ArgumentNullException>(() => source.ToDelegate(null!));
        Assert.Throws<ArgumentNullException>(() => source.Select(new("copy"), x => x).ToDelegate(null!));
        Assert.Throws<ArgumentNullException>(() => TransformPipeline.FromAsyncEnumerable<int>(
            new("null"), (Func<CancellationToken, ValueTask<IAsyncEnumerable<int>>>)null!));
    }
}
