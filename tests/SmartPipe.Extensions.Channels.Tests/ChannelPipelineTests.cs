using System.Threading.Channels;
using SmartPipe.Core;

namespace SmartPipe.Extensions.Channels.Tests;

public sealed class ChannelPipelineTests
{
    [Fact]
    public async Task BorrowedEndpoints_ApplyBackpressureWithoutCompletingWriter()
    {
        var input = Channel.CreateUnbounded<int>();
        var output = Channel.CreateBounded<int>(1);
        var activations = 0;
        var definition = ChannelPipeline.FromChannel(new("channel"), () =>
        {
            activations++;
            return input.Reader;
        }).ToChannel(output.Writer);
        Assert.Equal(0, activations);
        input.Writer.TryWrite(1);
        input.Writer.TryWrite(2);
        input.Writer.Complete();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        await using var run = await definition.StartAsync(limit.Token);
        Assert.True(await output.Reader.WaitToReadAsync(limit.Token));
        Assert.False(run.Completion.IsCompleted);
        Assert.Equal(1, await output.Reader.ReadAsync(limit.Token));
        Assert.Equal(2, await output.Reader.ReadAsync(limit.Token));
        await run.Completion.WaitAsync(limit.Token);
        Assert.Equal(1, activations);
        Assert.True(output.Writer.TryWrite(3));
    }

    [Fact]
    public async Task ClosedWriter_FaultsRunAfterTransform()
    {
        var input = Channel.CreateUnbounded<int>();
        var output = Channel.CreateBounded<string>(1);
        input.Writer.TryWrite(1);
        input.Writer.Complete();
        output.Writer.Complete();
        var definition = ChannelPipeline.FromChannel(new("channel"), () => input.Reader)
            .Transform(new("text"), PipelineComponent.RuntimeOwned<IPipelineTransformer<int, string>>(
                (_, _) => ValueTask.FromResult(PipelineTransformer.FromFunc<int, string>(
                    (n, _) => ValueTask.FromResult(n.ToString())))))
            .ToChannel(output.Writer);
        await using var run = await definition.StartAsync(TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<ChannelClosedException>(() => run.Completion);
    }

    [Fact]
    public async Task AbortingBlockedRead_DoesNotCloseInput()
    {
        var input = Channel.CreateBounded<int>(1);
        var definition = ChannelPipeline.FromChannel(new("channel"), () => input.Reader).Build();
        await using var run = await definition.StartAsync(TestContext.Current.CancellationToken);
        await run.AbortAsync(TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.True(input.Writer.TryWrite(3));
    }
}
