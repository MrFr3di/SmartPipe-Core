using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SmartPipe.Core;
using SmartPipe.Extensions.Json;

namespace SmartPipe.Extensions.Tests;

public sealed class DeadLetterStreamSourceTests
{
    private static readonly PipelineKey Key = new("recover");
    private static readonly DeadLetterSourceOptions Options = new() { Format = JsonFileFormat.Ndjson };
    private static readonly DateTimeOffset FailureTime = DateTimeOffset.UnixEpoch.AddDays(5);

    [Fact]
    public async Task ReusableDefinition_OpensFreshForwardOnlyInputAndPreservesTraceIds()
    {
        var streams = new List<ForwardOnlyInput>();
        var definition = JsonPipelineDefinitionBuilder.FromJsonDeadLetterStream(Key,
            ct =>
            {
                ct.ThrowIfCancellationRequested();
                var input = new ForwardOnlyInput($"\uFEFF{Serialize(7)}\r\n\n{Serialize(8)}");
                streams.Add(input);
                return ValueTask.FromResult<Stream>(input);
            },
            DefinitionJsonContext.Default.DeadLetterEnvelopeDefinitionItem,
            Options).Build();
        Assert.Empty(streams);
        for (var runNumber = 1; runNumber <= 2; runNumber++)
        {
            await using var run = await definition.StartAsync(TestContext.Current.CancellationToken);
            var results = new List<(int, ulong)>();
            await foreach (var result in run.ReadResultsAsync())
            {
                Assert.True(result.IsSuccess);
                results.Add((result.Value!.Id, result.TraceId));
            }
            await run.Completion;
            Assert.Equal([(7, 107UL), (8, 108UL)], results);
            Assert.Equal(runNumber, streams.Count);
            Assert.Equal(1, streams[^1].Disposals);
        }
    }

    [Fact]
    public async Task EarlyStop_PreservesCorrelationAndReleasesInputWithoutReadingTheTail()
    {
        var stream = new ForwardOnlyInput($"{Serialize(5)}\n{Serialize(9)}");
        await using var source = CreateSource(_ => ValueTask.FromResult<Stream>(stream));
        await source.InitializeAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, stream.BytesRead);
        await using (var items = source.ReadEnvelopesAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator())
        {
            Assert.True(await items.MoveNextAsync());
            var item = items.Current;
            Assert.Equal(5, item.Payload.Id);
            Assert.Equal("origin", item.PipelineId);
            Assert.Equal("import-1", item.RunId);
            Assert.Equal(105UL, item.TraceId);
            Assert.Equal(FailureTime, item.CreatedAtUtc);
            Assert.Equal("partition-a", item.Metadata.GetString("partition"));
            Assert.Equal(0, item.Attempt);
        }
        Assert.Equal(1, stream.Disposals);
        Assert.Equal(Encoding.UTF8.GetByteCount(Serialize(5) + "\n"), stream.BytesRead);
    }

    [Fact]
    public async Task SkipAndLog_ResumesAtNextBoundaryWithoutEchoingTheRecord()
    {
        var good = Serialize(0);
        var max = Encoding.UTF8.GetByteCount(good);
        var stream = new ForwardOnlyInput(
            $"{good}\r\n{{private\n{new string('x', max + 1)}\n[]\n{good}");
        var logger = new RecordingLoggerFactory();
        await using var source = CreateSource(_ => ValueTask.FromResult<Stream>(stream),
            Options with { InvalidRecordBehavior = InvalidJsonRecordBehavior.SkipAndLog, MaxRecordSizeBytes = max },
            logger);
        var values = new List<int>();
        await foreach (var item in source.ReadEnvelopesAsync(TestContext.Current.CancellationToken))
            values.Add(item.Payload.Id);
        Assert.Equal([0, 0], values);
        Assert.Equal([
            "Skipping invalid dead-letter record 2.",
            "Skipping invalid dead-letter record 3.",
            "Skipping invalid dead-letter record 4.",
        ], logger.Warnings);
        Assert.Equal(1, stream.Disposals);
    }

    [Fact]
    public async Task StrictFailure_PreservesParsingAndCleanupFailures()
    {
        var stream = new ForwardOnlyInput("{broken") { FailClose = true };
        await using var source = CreateSource(_ => ValueTask.FromResult<Stream>(stream));
        await using var reader = source.ReadEnvelopesAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator();
        var error = await Assert.ThrowsAsync<AggregateException>(() => reader.MoveNextAsync().AsTask());
        Assert.Collection(error.InnerExceptions,
            primary => Assert.IsAssignableFrom<JsonException>(primary),
            cleanup => Assert.Same(stream.Failure, cleanup));
        Assert.Equal(1, stream.Disposals);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationBeforeOrDuringOpen_PreventsReads(bool duringOpen)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var input = new ForwardOnlyInput(Serialize(8));
        var opens = 0;
        await using var source = CreateSource(token =>
        {
            Assert.Equal(cts.Token, token);
            opens++;
            cts.Cancel();
            return ValueTask.FromResult<Stream>(input);
        });
        if (!duringOpen)
            cts.Cancel();
        await using var items = source.ReadEnvelopesAsync(cts.Token).GetAsyncEnumerator();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => items.MoveNextAsync().AsTask());
        Assert.Equal(duringOpen ? 1 : 0, opens);
        Assert.Equal(opens, input.Disposals);
        Assert.Equal(0, input.BytesRead);
    }

    [Theory]
    [InlineData(JsonFileFormat.Auto)]
    [InlineData(JsonFileFormat.Array)]
    [InlineData(JsonFileFormat.BatchJsonLines)]
    public void UnsupportedFormats_AreRejectedDuringComposition(JsonFileFormat format)
    {
        Assert.Throws<ArgumentException>(() => JsonPipelineComponents.DeadLetterStreamSource(
            _ => throw new InvalidOperationException(),
            DefinitionJsonContext.Default.DeadLetterEnvelopeDefinitionItem, Options with { Format = format }));
    }

    [Fact]
    public void RecoveryRequiresLoggerDuringComposition()
    {
        Assert.Throws<ArgumentException>(() => JsonPipelineComponents.DeadLetterStreamSource(
            _ => throw new InvalidOperationException(),
            DefinitionJsonContext.Default.DeadLetterEnvelopeDefinitionItem,
            Options with { InvalidRecordBehavior = InvalidJsonRecordBehavior.SkipAndLog }));
    }

    [Fact]
    public async Task DeadLetterStreamSink_WritesReplayableRecordsWithGeneratedMetadata()
    {
        var metadata = DefinitionJsonContext.Default.DeadLetterEnvelopeDefinitionItem;
        var items = new[] { Serialize(7), Serialize(8) }
            .Select(record => JsonSerializer.Deserialize(record, metadata)!).ToAsyncEnumerable();
        await using var target = new MemoryStream();
        var factory = PipelineStream.WithOwnership(_ => ValueTask.FromResult<Stream>(target), StreamOwnership.Borrowed);
        var definition = PipelineDefinitionBuilder.From(Key,
                PipelineComponent.RuntimeOwned<IPipelineSource<DeadLetterEnvelope<DefinitionItem>>>(
                    (_, _) => ValueTask.FromResult(PipelineSource.FromAsyncEnumerable(items))))
            .To(JsonPipelineComponents.DeadLetterStreamSink(factory, metadata));
        await definition.ConsumeAsync(TestContext.Current.CancellationToken);
        Assert.True(target.CanRead);
        Assert.Equal(Serialize(7) + "\n" + Serialize(8) + "\n", Encoding.UTF8.GetString(target.ToArray()));
        target.Position = 0;
        var replay = JsonPipelineDefinitionBuilder.FromJsonDeadLetterStream(Key, factory, metadata, Options).Build();
        Assert.Equal([7, 8], (await replay.ToListAsync(2, TestContext.Current.CancellationToken)).Select(item => item.Id));
        Assert.True(target.CanRead);
    }

    [Fact]
    public async Task DeadLetterStreamSink_RejectsUnreadablePayloadBeforeWriting()
    {
        var metadata = DefinitionJsonContext.Default.DeadLetterEnvelopeDefinitionItem;
        var item = JsonSerializer.Deserialize(Serialize(1), metadata)! with { OriginalPayload = null! };
        var target = new MemoryStream();
        var definition = PipelineDefinitionBuilder.From(Key,
                PipelineComponent.RuntimeOwned<IPipelineSource<DeadLetterEnvelope<DefinitionItem>>>(
                    (_, _) => ValueTask.FromResult(PipelineSource.FromAsyncEnumerable(new[] { item }.ToAsyncEnumerable()))))
            .To(JsonPipelineComponents.DeadLetterStreamSink(_ => ValueTask.FromResult<Stream>(target), metadata));
        await Assert.ThrowsAsync<JsonException>(() => definition.ConsumeAsync(TestContext.Current.CancellationToken));
        Assert.Empty(target.ToArray());
        Assert.False(target.CanWrite);
    }

    private static IPipelineSource<DefinitionItem> CreateSource(
        Func<CancellationToken, ValueTask<Stream>> factory,
        DeadLetterSourceOptions? options = null, ILoggerFactory? loggerFactory = null) =>
        new Selectors.DeadLetterSource<DefinitionItem>(factory,
            DefinitionJsonContext.Default.DeadLetterEnvelopeDefinitionItem, options ?? Options,
            loggerFactory?.CreateLogger<Selectors.DeadLetterSource<DefinitionItem>>());

    private static string Serialize(int id) => JsonSerializer.Serialize(new DeadLetterEnvelope<DefinitionItem>
    {
        SchemaVersion = 1,
        OriginalPayload = new(id),
        PipelineId = "origin",
        RunId = "import-1",
        TraceId = (ulong)(id + 100),
        StageId = "stage",
        StageName = "stage",
        Attempt = 2,
        Metadata = MetadataBag.Empty.Set("partition", "partition-a"),
        Error = new SmartPipeError("not accepted", ErrorType.Permanent),
        FailedAtUtc = FailureTime,
    }, DefinitionJsonContext.Default.DeadLetterEnvelopeDefinitionItem);

    private sealed class ForwardOnlyInput(string data) : MemoryStream(Encoding.UTF8.GetBytes(data))
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public bool FailClose { get; init; }
        public IOException Failure { get; } = new("failed to release input");
        public int Disposals { get; private set; }
        public int BytesRead { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = await base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
            BytesRead += count;
            return count;
        }

        public override ValueTask DisposeAsync()
        {
            Dispose();
            Disposals++;
            return FailClose ? ValueTask.FromException(Failure) : ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingLoggerFactory : ILoggerFactory, ILogger
    {
        public List<string> Warnings { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();
        public void Dispose() => throw new InvalidOperationException("The logger factory is borrowed.");
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Assert.Null(exception);
            Assert.Equal(LogLevel.Warning, logLevel);
            Warnings.Add(formatter(state, exception));
        }
    }
}
