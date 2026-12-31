#nullable enable
using Microsoft.Extensions.Logging;
using Moq;
using SmartPipe.Extensions;
using SmartPipe.Extensions.Selectors;
using Xunit;

namespace SmartPipe.Extensions.Tests.Sources;

public sealed class JsonFileSourceRecoveryTests
{
    [Fact]
    public async Task OversizedMiddleRow_SkipAndLog_ContinuesAndLogsExactlyOnce()
    {
        var path = await WriteTempAsync("1\n12345\n2\n");
        try
        {
            var logger = new Mock<ILogger<JsonFileSource<int>>>();
            var source = new JsonFileSource<int>(path, new JsonFileSourceOptions
            {
                Format = JsonFileFormat.Ndjson,
                MaxRecordSizeBytes = 2,
                InvalidRecordBehavior = InvalidJsonRecordBehavior.SkipAndLog,
            }, logger.Object);
            var values = new List<int>();
            await foreach (var envelope in source.ReadEnvelopesAsync())
                values.Add(envelope.Payload);

            Assert.Equal([1, 2], values);
            Assert.Single(logger.Invocations);
            Assert.Contains("record 2", logger.Invocations[0].Arguments[2]!.ToString(),
                StringComparison.OrdinalIgnoreCase);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Cancellation_DoesNotLogInvalidRecord()
    {
        var path = await WriteTempAsync("not-json\n");
        try
        {
            var logger = new Mock<ILogger<JsonFileSource<int>>>();
            var source = new JsonFileSource<int>(path, new JsonFileSourceOptions
            {
                Format = JsonFileFormat.Ndjson,
                InvalidRecordBehavior = InvalidJsonRecordBehavior.SkipAndLog,
            }, logger.Object);
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await foreach (var _ in source.ReadEnvelopesAsync(cts.Token)) { }
            });
            Assert.Empty(logger.Invocations);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("bad-json")]
    [InlineData("\"private-data\"")]
    [InlineData("null")]
    public async Task SkipAndLog_DoesNotManufactureAValueTypeDefault(string invalid)
    {
        var path = await WriteTempAsync($"1\n{invalid}\n0\n2\n");
        try
        {
            var logger = new Mock<ILogger<JsonFileSource<int>>>();
            var source = new JsonFileSource<int>(path, new JsonFileSourceOptions
            {
                Format = JsonFileFormat.Ndjson,
                InvalidRecordBehavior = InvalidJsonRecordBehavior.SkipAndLog,
            }, logger.Object);
            var values = new List<int>();
            await foreach (var item in source.ReadEnvelopesAsync())
                values.Add(item.Payload);

            Assert.Equal([1, 0, 2], values);
            var warning = Assert.Single(logger.Invocations);
            Assert.Null(warning.Arguments[3]);
            Assert.Equal("Skipping invalid JSON record 2.", warning.Arguments[2]!.ToString());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task BatchNullAfterSkippedRecord_ReportsOriginalRecordIndex()
    {
        var path = await WriteTempAsync("[\"one\"]\ninvalid\n[null,\"three\"]\n");
        try
        {
            var logger = new Mock<ILogger<JsonFileSource<string>>>();
            var source = new JsonFileSource<string>(path, new JsonFileSourceOptions
            {
                Format = JsonFileFormat.BatchJsonLines,
                InvalidRecordBehavior = InvalidJsonRecordBehavior.SkipAndLog,
            }, logger.Object);
            var values = new List<string>();
            await foreach (var item in source.ReadEnvelopesAsync())
                values.Add(item.Payload);

            Assert.Equal(["one", "three"], values);
            Assert.Contains("record 3", logger.Invocations[^1].Arguments[2]!.ToString());
            Assert.Equal(2, logger.Invocations.Count);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task StrictFailure_PreservesRecordContextAndDoesNotLog()
    {
        var path = await WriteTempAsync("1\n\n\"wrong-type\"\n2\n");
        try
        {
            var logger = new Mock<ILogger<JsonFileSource<int>>>();
            var source = new JsonFileSource<int>(path, new JsonFileSourceOptions
            {
                Format = JsonFileFormat.Ndjson,
            }, logger.Object);
            await using var reader = source.ReadEnvelopesAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator();
            Assert.True(await reader.MoveNextAsync());
            Assert.Equal(1, reader.Current.Payload);
            var failure = await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => reader.MoveNextAsync().AsTask());
            Assert.Contains("record 2", failure.Message);
            Assert.Contains(path, failure.Message);
            Assert.IsAssignableFrom<System.Text.Json.JsonException>(failure.InnerException);
            Assert.Empty(logger.Invocations);
        }
        finally { File.Delete(path); }
    }

    private static async Task<string> WriteTempAsync(string contents)
    {
        var path = Path.Combine(Path.GetTempPath(), $"smartpipe-json-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, contents);
        return path;
    }
}
