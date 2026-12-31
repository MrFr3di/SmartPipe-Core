using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using SmartPipe.Core;
using SmartPipe.Extensions.Json;

namespace SmartPipe.Extensions.Tests;

public sealed class RecordRecoveryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false, "invalid")]
    [InlineData(false, "invalid\n")]
    [InlineData(true, "invalid")]
    [InlineData(true, "invalid\n")]
    public async Task CancellationFromLastRejectedRecord_IsObservedWithOrWithoutLineEnding(bool replay, string data)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(data));
        var reports = new List<InvalidRecordInfo>();
        void Reject(InvalidRecordInfo record)
        {
            reports.Add(record);
            cancel.Cancel();
        }

        await using IPipelineSource<DefinitionItem> source = replay
            ? new Selectors.DeadLetterSource<DefinitionItem>(_ => ValueTask.FromResult<Stream>(stream),
                DefinitionJsonContext.Default.DeadLetterEnvelopeDefinitionItem, new DeadLetterSourceOptions
                {
                    Format = JsonFileFormat.Ndjson,
                    InvalidRecordBehavior = InvalidJsonRecordBehavior.SkipAndLog,
                    OnInvalidRecord = Reject
                }, NullLogger<Selectors.DeadLetterSource<DefinitionItem>>.Instance)
            : new Selectors.JsonFileSource<DefinitionItem>(_ => ValueTask.FromResult<Stream>(stream),
                ItemOnlyContext.Default.DefinitionItem, new JsonFileSourceOptions
                {
                    Format = JsonFileFormat.Ndjson,
                    InvalidRecordBehavior = InvalidJsonRecordBehavior.SkipAndLog,
                    OnInvalidRecord = Reject
                }, NullLogger<Selectors.JsonFileSource<DefinitionItem>>.Instance);
        await using var cursor = source.ReadEnvelopesAsync(cancel.Token).GetAsyncEnumerator();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cursor.MoveNextAsync().AsTask());
        Assert.Equal(cancel.Token, error.CancellationToken);
        Assert.Equal(1, Assert.Single(reports).RecordIndex);
        Assert.False(stream.CanRead);
    }

    [Fact]
    public async Task ReusableSource_ResetsCountersAndChecksRatiosAtRecordBoundaries()
    {
        var reports = new List<InvalidRecordInfo>();
        var definition = JsonPipelineDefinitionBuilder.FromNdjsonStream(new("import"),
            _ => ValueTask.FromResult<Stream>(new MemoryStream("{\"Id\":1}\n{\nsecret-data\n{\"Id\":2}"u8.ToArray())),
            ItemOnlyContext.Default.DefinitionItem,
            new JsonFileSourceOptions
            {
                InvalidRecordBehavior = InvalidJsonRecordBehavior.SkipAndLog,
                MaxInvalidRatio = 0.5,
                MaxRecordSizeBytes = 8,
                OnInvalidRecord = reports.Add,
            }, NullLoggerFactory.Instance).Build();
        for (var i = 0; i < 2; i++)
        {
            reports.Clear();
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => definition.CountAsync(Token));
            Assert.DoesNotContain("secret-data", error.Message);
            Assert.Equal([
                new InvalidRecordInfo(2, 2, 1, InvalidRecordReason.InvalidFormat),
                new InvalidRecordInfo(3, 3, 2, InvalidRecordReason.Limit)
            ], reports);
        }
    }

    [Fact]
    public async Task BatchWithMultipleNulls_CountsAsOneInvalidRecordAndPreservesValidChildren()
    {
        var reports = new List<InvalidRecordInfo>();
        var definition = JsonPipelineDefinitionBuilder.FromJsonStream(new("batch"),
            _ => ValueTask.FromResult<Stream>(new MemoryStream("[null,{\"Id\":3},null]\n[{\"Id\":4}]"u8.ToArray())),
            DefinitionJsonContext.Default.DefinitionItem, DefinitionJsonContext.Default.ListDefinitionItem,
            new JsonFileSourceOptions
            {
                Format = JsonFileFormat.BatchJsonLines,
                InvalidRecordBehavior = InvalidJsonRecordBehavior.SkipAndLog,
                MaxInvalidRecords = 1,
                OnInvalidRecord = reports.Add
            }, NullLoggerFactory.Instance).Build();
        Assert.Equal([3, 4], (await definition.ToListAsync(2, Token)).Select(x => x.Id));
        Assert.Equal(new InvalidRecordInfo(1, 1, 1, InvalidRecordReason.NullValue), Assert.Single(reports));
    }

    [Fact]
    public async Task DeadLetter_ZeroToleranceRejectsFirstInvalidEnvelope()
    {
        var reports = new List<InvalidRecordInfo>();
        var definition = JsonPipelineDefinitionBuilder.FromJsonDeadLetterStream(new("retry"),
            _ => ValueTask.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes("invalid\n"))),
            DefinitionJsonContext.Default.DeadLetterEnvelopeDefinitionItem,
            new DeadLetterSourceOptions
            {
                Format = JsonFileFormat.Ndjson,
                InvalidRecordBehavior = InvalidJsonRecordBehavior.SkipAndLog,
                MaxInvalidRecords = 0,
                OnInvalidRecord = reports.Add
            }, NullLoggerFactory.Instance).Build();
        await Assert.ThrowsAsync<InvalidDataException>(() => definition.CountAsync(Token));
        Assert.Equal(new InvalidRecordInfo(1, 1, 1, InvalidRecordReason.InvalidFormat), Assert.Single(reports));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(-0.1)]
    [InlineData(1.1)]
    public void InvalidRatios_RejectBeforeActivation(double ratio)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => JsonPipelineComponents.NdjsonStreamSource(
            _ => throw new InvalidOperationException(), ItemOnlyContext.Default.DefinitionItem,
            new JsonFileSourceOptions
            {
                InvalidRecordBehavior = InvalidJsonRecordBehavior.SkipAndLog,
                MaxInvalidRatio = ratio
            }, NullLoggerFactory.Instance));
    }
}
