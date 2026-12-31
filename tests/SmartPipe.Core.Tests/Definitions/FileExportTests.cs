namespace SmartPipe.Core.Tests.Definitions;

public sealed class FileExportTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("smartpipe-export-");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Target => Path.Combine(_directory.FullName, "data.csv");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplacesOnlyAfterSuccessAndAllowsSinkToDisposeView(bool existing)
    {
        if (existing)
            await File.WriteAllTextAsync(Target, "before", Token);
        await PipelineStream.ReplaceFileAsync(Target, async (stream, token) =>
        {
            await stream.WriteAsync("after"u8.ToArray(), token);
            await stream.DisposeAsync();
            if (existing)
                Assert.Equal("before", await File.ReadAllTextAsync(Target, token));
            else
                Assert.False(File.Exists(Target));
        }, Token);
        Assert.Equal("after", await File.ReadAllTextAsync(Target, Token));
        Assert.Single(_directory.GetFiles());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FaultOrCancellation_LeavesOldFileAndRemovesStagingFile(bool cancel)
    {
        await File.WriteAllTextAsync(Target, "stable", Token);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var failure = new IOException();
        var error = await Record.ExceptionAsync(() => PipelineStream.ReplaceFileAsync(Target, async (stream, token) =>
        {
            await stream.WriteAsync("partial"u8.ToArray(), token);
            if (cancel)
                await cts.CancelAsync();
            else
                throw failure;
        }, cts.Token));
        if (cancel)
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        else
            Assert.Same(failure, error);
        Assert.Equal("stable", await File.ReadAllTextAsync(Target, Token));
        Assert.Single(_directory.GetFiles());
    }

    [Fact]
    public async Task ReplacementFailure_PreservesDestinationDirectoryAndRemovesStagingFile()
    {
        Directory.CreateDirectory(Target);
        var error = await Record.ExceptionAsync(() =>
            PipelineStream.ReplaceFileAsync(Target, (_, _) => Task.CompletedTask, Token));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.True(Directory.Exists(Target));
        Assert.Empty(_directory.GetFiles());
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
