using System.Globalization;
using CsvHelper;
using SmartPipe.Extensions.Csv.Internal;

namespace SmartPipe.Extensions.Csv.Tests;

public sealed class CsvRecordReaderTests
{
    [Fact]
    public async Task CancellationDuringRead_JoinsParserBeforeReportingCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        using var reader = new PendingReader();
        var read = CsvRecordReader.ReadAsync(reader, cancellation.Token).AsTask();
        Assert.True(reader.Started);
        cancellation.Cancel();
        Assert.False(read.IsCompleted);
        reader.Result.SetResult(true);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => read.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Fact]
    public async Task AlreadyCancelled_DoesNotStartParser()
    {
        using var reader = new PendingReader();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CsvRecordReader.ReadAsync(reader, new CancellationToken(true)).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(reader.Started);
    }

    private sealed class PendingReader() : CsvReader(TextReader.Null, CultureInfo.InvariantCulture)
    {
        public bool Started { get; private set; }
        public TaskCompletionSource<bool> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task<bool> ReadAsync()
        {
            Started = true;
            return Result.Task;
        }
    }
}
