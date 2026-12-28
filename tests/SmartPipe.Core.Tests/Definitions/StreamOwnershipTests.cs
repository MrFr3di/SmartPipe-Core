namespace SmartPipe.Core.Tests.Definitions;

public sealed class StreamOwnershipTests
{
    [Theory]
    [InlineData(StreamOwnership.Borrowed)]
    [InlineData(StreamOwnership.Owned)]
    public async Task Lifetime_IsExplicitForEachFactoryResult(StreamOwnership ownership)
    {
        await using var target = new MemoryStream();
        var opens = 0;
        var open = PipelineStream.WithOwnership(_ =>
        {
            opens++;
            return ValueTask.FromResult<Stream>(target);
        }, ownership);
        Assert.Equal(0, opens);
        var token = TestContext.Current.CancellationToken;
        var view = await open(token);
        Assert.Equal(1, opens);
        await view.WriteAsync(new byte[] { 1, 2 }, token);
        await view.FlushAsync(token);
        Assert.Equal(2, view.Length);
        view.Position = 0;
        var data = new byte[2];
        Assert.Equal(2, await view.ReadAsync(data, token));
        Assert.Equal(new byte[] { 1, 2 }, data);
        await view.DisposeAsync();
        view.Dispose();
        Assert.False(view.CanRead);
        Assert.Equal(ownership == StreamOwnership.Borrowed, target.CanRead);
        Assert.Throws<ObjectDisposedException>(() => view.ReadByte());
    }

    [Fact]
    public void InvalidOwnership_FailsBeforeOpening()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PipelineStream.WithOwnership(_ => throw new InvalidOperationException(), (StreamOwnership)100));
    }
}
