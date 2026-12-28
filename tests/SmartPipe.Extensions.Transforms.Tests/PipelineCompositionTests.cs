using System.Runtime.CompilerServices;
using SmartPipe.Core;

namespace SmartPipe.Extensions.Transforms.Tests;

public sealed class PipelineCompositionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly PipelineRuntimeOptions Bounds = new() { OutputCapacity = 1, InputCapacity = 1 };

    [Fact]
    public async Task FilterThenBatch_RepeatedRunsEmitOneTailEach()
    {
        var first = TransformPipeline.FromEnumerable(new("source"), () => Enumerable.Range(1, 10))
            .Where(new("odd"), i => i % 2 == 1)
            .Select(new("scale"), i => i * 2)
            .WithRuntimeOptions(Bounds).Build();
        var second = TransformPipeline.FromAsyncEnumerable(new("totals"), () => first.ReadValuesAsync().BatchAsync(2))
            .Select(new("sum"), batch => batch.Sum())
            .WithRuntimeOptions(Bounds).Build();
        Assert.Equal([8, 24, 18], await second.ToListAsync(3, Token));
        Assert.Equal(3, await second.CountAsync(Token));
    }

    [Fact]
    public async Task UpstreamFailure_PreservesExceptionAndDoesNotFlushPartialBatch()
    {
        var failure = new FormatException("input");
        var first = TransformPipeline.FromEnumerable(new("input"), () => Enumerable.Range(1, 10))
            .Select(new("parse"), i => i == 4 ? throw failure : i)
            .WithRuntimeOptions(Bounds).Build();
        var writes = new List<int>();
        var second = TransformPipeline.FromAsyncEnumerable(new("load"),
                () => first.ReadValuesAsync().BatchBySizeAsync(2, 10, static n => n))
            .WithRuntimeOptions(Bounds)
            .ToDelegate((batch, _) =>
            {
                writes.Add(batch.Sum());
                return ValueTask.CompletedTask;
            });
        var error = await Assert.ThrowsAsync<PipelineItemException>(() => second.ConsumeAsync(Token));
        Assert.Same(failure, error.InnerException);
        Assert.Equal([3], writes);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task DownstreamFailure_ClosesInfiniteUpstreamEvenWithLookahead(int workers)
    {
        var closed = 0;
        var failure = new IOException();
        var first = TransformPipeline.FromAsyncEnumerable(new("source"), () => Infinite())
            .WithRuntimeOptions(new PipelineRuntimeOptions { InputCapacity = 1, OutputCapacity = 1, MaxConcurrency = workers }).Build();
        var second = TransformPipeline.FromAsyncEnumerable(new("sink"),
                () => first.ReadValuesAsync().BatchAsync(3, TimeSpan.FromMinutes(1)))
            .WithRuntimeOptions(new PipelineRuntimeOptions { InputCapacity = 1, OutputCapacity = 1, MaxConcurrency = workers })
            .ToDelegate((_, _) => throw failure);
        var error = await Assert.ThrowsAsync<IOException>(() =>
            second.ConsumeAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token));
        Assert.Same(failure, error);
        Assert.Equal(1, closed);

        async IAsyncEnumerable<int> Infinite([EnumeratorCancellation] CancellationToken token = default)
        {
            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    await Task.Yield();
                    yield return 1;
                }
            }
            finally
            {
                Interlocked.Increment(ref closed);
            }
        }
    }
}
