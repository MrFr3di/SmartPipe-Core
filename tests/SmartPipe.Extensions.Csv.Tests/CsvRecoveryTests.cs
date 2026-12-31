using Microsoft.Extensions.Logging;
using SmartPipe.Core;
using SmartPipe.Extensions.Csv.Internal;

namespace SmartPipe.Extensions.Csv.Tests;

public sealed class CsvRecoveryTests
{
    [Theory]
    [InlineData("bad,not-a-number")]
    [InlineData("bad,123,extra")]
    [InlineData("bad")]
    [InlineData("ba\"d,2")]
    [InlineData("\"bad\"x,2")]
    public async Task SkipAndLog_RejectsBadStructWithoutFabricatingDefault(string rejected)
    {
        var log = new RecordingLogger();
        var input = new StringReader($"Name,Age\r\nfirst,1\r\n{rejected}\r\nzero,0\r\n");
        await using var source = Create(input, log);
        var values = new List<Row>();
        await foreach (var item in source.ReadEnvelopesAsync(TestContext.Current.CancellationToken))
            values.Add(item.Payload);

        Assert.Collection(values,
            row => Assert.Equal(("first", 1), (row.Name, row.Age)),
            row => Assert.Equal(("zero", 0), (row.Name, row.Age)));
        var warning = Assert.Single(log.Warnings);
        Assert.Contains("record 3", warning);
        Assert.DoesNotContain("private-source", warning);
        Assert.DoesNotContain("bad", warning);
    }

    [Fact]
    public async Task SkipAndLog_ReportsBadFieldsOnceAndResumesAtNextLogicalRow()
    {
        var reports = new List<InvalidRecordInfo>();
        var input = new StringReader("Name,Age\nba\"d,3\n\"ok\nrow\",1\n\"bad\"x,2\nlast,4");
        await using var source = Create(input, new RecordingLogger(), new CsvSourceOptions
        {
            InvalidRecordBehavior = CsvInvalidRecordBehavior.SkipAndLog,
            OnInvalidRecord = reports.Add,
            BufferSize = 2,
        });
        var names = new List<string?>();
        await foreach (var item in source.ReadEnvelopesAsync(TestContext.Current.CancellationToken))
            names.Add(item.Payload.Name);

        Assert.Equal(["ok\nrow", "last"], names);
        Assert.Equal([
            new InvalidRecordInfo(2, 1, 1, InvalidRecordReason.InvalidFormat),
            new InvalidRecordInfo(4, 3, 2, InvalidRecordReason.InvalidFormat)
        ], reports);
    }

    [Theory]
    [InlineData("Na\"me,Age\nok,1\n", CsvInvalidRecordBehavior.SkipAndLog)]
    [InlineData("Name,Age\nba\"d,1\nok,2\n", CsvInvalidRecordBehavior.Throw)]
    public async Task BadData_IsTerminalForHeadersAndThrowMode(string text, CsvInvalidRecordBehavior behavior)
    {
        var log = new RecordingLogger();
        await using var source = Create(new StringReader(text), log, new CsvSourceOptions
        {
            InvalidRecordBehavior = behavior,
        });
        await using var reader = source.ReadEnvelopesAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator();
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.MoveNextAsync().AsTask());
        Assert.Empty(log.Warnings);
    }

    [Fact]
    public async Task Throw_PreservesConversionErrorForValueTypes()
    {
        var log = new RecordingLogger();
        await using var source = Create(new StringReader("Name,Age\nfirst,abc\n"), log,
            new CsvSourceOptions());
        await using var reader = source.ReadEnvelopesAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator();
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => reader.MoveNextAsync().AsTask());
        Assert.IsAssignableFrom<CsvHelper.CsvHelperException>(failure.InnerException);
        Assert.Empty(log.Warnings);
    }

    [Fact]
    public async Task Throw_RejectsOversizedOpenQuoteBeforeRequestingMoreData()
    {
        var input = new DamagedReader("Name,Age\n\"oversized");
        await using var source = Create(input, new RecordingLogger(), new CsvSourceOptions
        {
            MaxFieldSizeCharacters = 5,
            InvalidRecordBehavior = CsvInvalidRecordBehavior.Throw,
        });
        await using var reader = source.ReadEnvelopesAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => reader.MoveNextAsync().AsTask());
        Assert.Equal(1, input.ReadCalls);
        Assert.Contains("record 2 failed during limit", error.Message);
    }

    [Fact]
    public async Task SkipAndLog_DoesNotRecoverFromReaderFaultInsideARecord()
    {
        var log = new RecordingLogger();
        var input = new DamagedReader();
        await using var source = Create(input, log);
        await using var reader = source.ReadEnvelopesAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("first", reader.Current.Payload.Name);
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => reader.MoveNextAsync().AsTask());
        Assert.Same(input.Failure, failure);
        Assert.Equal(2, input.ReadCalls);
        Assert.Empty(log.Warnings);
    }

    [Fact]
    public async Task SkipAndLog_ResumesAfterBoundedMultilineRow()
    {
        var log = new RecordingLogger();
        var input = new StringReader("Name,Age\nfirst,1\n\"too long\nname\",2\nnext,3\n");
        await using var source = Create(input, log, new CsvSourceOptions
        {
            InvalidRecordBehavior = CsvInvalidRecordBehavior.SkipAndLog,
            MaxFieldSizeCharacters = 6,
        });
        var names = new List<string?>();
        await foreach (var item in source.ReadEnvelopesAsync(TestContext.Current.CancellationToken))
            names.Add(item.Payload.Name);
        Assert.Equal(["first", "next"], names);
        Assert.Contains("record 3", Assert.Single(log.Warnings));
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    [InlineData("\r")]
    public async Task SkipAndLog_ReportsOriginalOrdinalsAcrossMixedFailures(string ending)
    {
        var log = new RecordingLogger();
        var input = new StringReader(string.Join(ending,
            "Name,Age", "too-long,1", "good,2", "bad,3,extra", "one,4",
            "bad,no", "too-long,6", "too-long,7", "last,0"));
        await using var source = Create(input, log, new CsvSourceOptions
        {
            InvalidRecordBehavior = CsvInvalidRecordBehavior.SkipAndLog,
            MaxFieldSizeCharacters = 6,
        });
        var names = new List<string?>();
        await foreach (var item in source.ReadEnvelopesAsync(TestContext.Current.CancellationToken))
            names.Add(item.Payload.Name);

        Assert.Equal(["good", "one", "last"], names);
        Assert.Collection(log.Warnings,
            warning => Assert.Contains("record 2", warning),
            warning => Assert.Contains("record 4", warning),
            warning => Assert.Contains("record 6", warning),
            warning => Assert.Contains("record 7", warning),
            warning => Assert.Contains("record 8", warning));
    }

    [Fact]
    public async Task SkipAndLog_HonorsDisabledColumnDetectionAndHeaderlessInput()
    {
        var log = new RecordingLogger();
        var input = new StringReader("too-long,1\r\ngood,2\r\nthird,3,extra\r\nlast,0");
        await using var source = Create(input, log, new CsvSourceOptions
        {
            InvalidRecordBehavior = CsvInvalidRecordBehavior.SkipAndLog,
            MaxFieldSizeCharacters = 6,
            HasHeaderRecord = false,
            DetectColumnCountChanges = false,
        });
        var names = new List<string?>();
        await foreach (var item in source.ReadEnvelopesAsync(TestContext.Current.CancellationToken))
            names.Add(item.Payload.Name);

        Assert.Equal(["good", "third", "last"], names);
        Assert.Contains("record 1", Assert.Single(log.Warnings));
    }

    [Fact]
    public async Task BareCarriageReturn_OnlyTerminatesOutsideQuotes()
    {
        var input = new StringReader("Name,Age\r\"a\rb\r\nc\",42\r\"next\",7\r");
        var log = new RecordingLogger();
        await using var source = Create(input, log);
        var names = new List<string?>();
        await foreach (var item in source.ReadEnvelopesAsync(TestContext.Current.CancellationToken))
            names.Add(item.Payload.Name);

        Assert.Equal(["a\rb\r\nc", "next"], names);
        Assert.Empty(log.Warnings);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Recovery_ReportsDistinctRowsAndStopsOnFirstExcess(bool limitByCount)
    {
        var reports = new List<InvalidRecordInfo>();
        var input = new StringReader("Name,Age\nfirst,1\nwrong,x\n\"too long\nname\",2\nnext,3\n");
        await using var source = Create(input, new RecordingLogger(), new CsvSourceOptions
        {
            InvalidRecordBehavior = CsvInvalidRecordBehavior.SkipAndLog,
            MaxFieldSizeCharacters = 6,
            MaxInvalidRecords = limitByCount ? 1 : null,
            MaxInvalidRatio = limitByCount ? null : 0.5,
            OnInvalidRecord = reports.Add
        });
        var rows = new List<Row>();
        var error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var row in source.ReadEnvelopesAsync(TestContext.Current.CancellationToken))
                rows.Add(row.Payload);
        });
        Assert.Equal("first", Assert.Single(rows).Name);
        Assert.DoesNotContain("wrong", error.Message);
        Assert.Equal([
            new InvalidRecordInfo(3, 2, 1, InvalidRecordReason.Mapping),
            new InvalidRecordInfo(4, 3, 2, InvalidRecordReason.Limit)
        ], reports);
    }

    [Fact]
    public async Task Recovery_CallbackFailureIsTerminal()
    {
        var failure = new FormatException("callback failure");
        await using var source = Create(new StringReader("Name,Age\nbad,x\nok,1\n"), new RecordingLogger(),
            new CsvSourceOptions
            {
                InvalidRecordBehavior = CsvInvalidRecordBehavior.SkipAndLog,
                OnInvalidRecord = _ => throw failure
            });
        await using var cursor = source.ReadEnvelopesAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator();
        Assert.Same(failure, await Assert.ThrowsAsync<FormatException>(() => cursor.MoveNextAsync().AsTask()));
    }

    [Fact]
    public void Recovery_RejectsConflictingConfiguration()
    {
        Assert.Throws<ArgumentException>(() => CsvSourceOptionsSnapshot.Create(
            new CsvSourceOptions { MaxInvalidRecords = 1 }, loggerAvailable: true));
        Assert.Throws<ArgumentOutOfRangeException>(() => CsvSourceOptionsSnapshot.Create(
            new CsvSourceOptions { MaxInvalidRatio = double.PositiveInfinity }, loggerAvailable: true));
    }

    private static StrictCsvFileSource<Row> Create(TextReader input, RecordingLogger log, CsvSourceOptions? options = null) =>
        new("private-source.csv",
            CsvSourceOptionsSnapshot.Create(options ?? new CsvSourceOptions
            {
                InvalidRecordBehavior = CsvInvalidRecordBehavior.SkipAndLog,
            }, loggerAvailable: true), CsvMapRegistration<Row>.Auto, log, CancellationToken.None,
            readerFactory: (_, _, _) => ValueTask.FromResult(input));

    public struct Row
    {
        public string? Name { get; set; }
        public int Age { get; set; }
    }

    private sealed class DamagedReader(string input = "Name,Age\nfirst,1\npartial") : StringReader(input)
    {
        public InvalidDataException Failure { get; } = new("Damaged input stream");
        public int ReadCalls { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
            => ++ReadCalls == 2 ? ValueTask.FromException<int>(Failure) : base.ReadAsync(buffer, cancellationToken);
    }

    private sealed class RecordingLogger : ILogger<StrictCsvFileSource<Row>>
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Assert.Null(exception);
            Warnings.Add(formatter(state, exception));
        }
    }
}
