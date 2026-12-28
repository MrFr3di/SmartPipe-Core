using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using OpenTelemetry;
using OpenTelemetry.Trace;
using Polly;
using Polly.Retry;
using SmartPipe.Consumer.PostgreSql;
using SmartPipe.Core;
using SmartPipe.Extensions;
using SmartPipe.Extensions.Csv;
using SmartPipe.Extensions.Dapper;
using SmartPipe.Extensions.DependencyInjection;
using SmartPipe.Extensions.HealthChecks;
using SmartPipe.Extensions.Hosting;
using SmartPipe.Extensions.Http.Json;
using SmartPipe.Extensions.Json;
using SmartPipe.Extensions.OpenTelemetry;
using SmartPipe.Extensions.Polly;
using SmartPipe.Extensions.PostgreSql;
using SmartPipe.Extensions.Selectors;
using SmartPipe.Extensions.Transforms;
using static SmartPipe.Consumer.PostgreSql.ConsumerCheck;

namespace SmartPipe.Consumer.SystemValidation;

internal sealed class Workloads(NpgsqlDataSource database, string schema, DirectoryInfo directory)
{
    public async Task RunAsync(int round)
    {
        await CheckAsync(round, "W1", CpuAsync);
        await CheckAsync(round, "W2", StreamingAsync);
        await CheckAsync(round, "W2-stream", StreamingWithRecoveryAsync);
        await CheckAsync(round, "W3", IngestAsync);
        await CheckAsync(round, "W3-csv", CsvToPostgreSqlAsync);
        await CheckAsync(round, "W4", HttpAsync);
        await CheckAsync(round, "W5", HostedAsync);
        await CheckAsync(round, "W6", RecoveryAsync);
    }

    private async Task CheckAsync(int round, string name, Func<Task<Counts>> run)
    {
        var result = await run();
        // With a pool size of two, even a single leaked lease prevents this pair.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using (var first = await database.OpenConnectionAsync(timeout.Token))
        await using (var second = await database.OpenConnectionAsync(timeout.Token))
            Require(first.ProcessID != second.ProcessID, "Pool did not return two distinct connections.");
        Require(result.Drops == 0, $"{name} has unaccounted logical inputs.");
        using var process = Process.GetCurrentProcess();
        var gc = GC.GetGCMemoryInfo();
        Console.WriteLine($"SYSTEM {round} {name} {result} poolSlotsRecovered=2 " +
            $"peakWorkingSet={process.PeakWorkingSet64} gcIndex={gc.Index} gcGeneration={gc.Generation} " +
            $"heapAfterGc={gc.HeapSizeBytes - gc.FragmentedBytes}");
    }

    private static async Task<Counts> CpuAsync()
    {
        const int count = 2048;
        var definition = FromNumbers("cpu", count)
            .WithLineageMode(LineageMode.Minimal)
            .WithRuntimeOptions(new PipelineRuntimeOptions { MaxConcurrency = 4, InputCapacity = 8, OutputCapacity = 4 })
            .Transform(new PipelineStageKey("square"), Stage<int>(value => StageResult<int>.Success(value * value)))
            .Build();
        await using var run = await definition.StartAsync();
        var seen = new HashSet<int>();
        await foreach (var output in run.Outputs.ReadAllAsync())
        {
            Require(output.Result.IsSuccess && output.Envelope is { Lineage.Count: > 0 }, "Missing CPU lineage.");
            var id = output.Envelope!.Metadata.GetString("input");
            Require(int.TryParse(id, out var number) && number * number == output.Result.Value, "Incorrect metadata.");
            Require(seen.Add(output.Result.Value), "Repeated square.");
        }
        await run.Completion;
        Require(seen.SetEquals(Enumerable.Range(1, count).Select(i => i * i)), "CPU results diverged.");
        Require(run.Metrics.ItemsDropped == 0 && run.Metrics.ItemsRetried == 0, "Unexpected CPU drop or retry.");
        return new Counts(count, seen.Count);
    }

    private async Task<Counts> StreamingAsync()
    {
        var csv = Path.Combine(directory.FullName, "items.csv");
        var json = Path.Combine(directory.FullName, "items.ndjson");
        await File.WriteAllTextAsync(csv, "Id,Name\r\n1,\"Α,β\"\r\n-1,reject\r\n2,\"line\r\nbreak\"\r\n");
        var definition = CsvPipelineDefinitionBuilder
            .FromCsvFile<Row>(new PipelineKey("streaming"), csv, new CsvSourceOptions())
            .WithRuntimeOptions(new PipelineRuntimeOptions { InputCapacity = 1, OutputCapacity = 1, OutputPolicy = PipelineOutputPolicy.EmitAll })
            .Transform(new PipelineStageKey("validate"), Stage<Row>(row =>
                row.Id > 0 ? StageResult<Row>.Success(row) : StageResult<Row>.Filtered()))
            .ToJsonFile(json, Codecs.Default.Row, Codecs.Default.ListRow,
                new JsonFileSinkOptions { Format = JsonFileFormat.Ndjson, OpenMode = JsonFileOpenMode.Create, FlushInterval = 1 });
        var successes = 0;
        await using (var run = await definition.StartAsync())
        {
            await foreach (var output in run.Outputs.ReadAllAsync())
                if (output.Result.IsSuccess)
                    successes++;
            await run.Completion;
            Require(successes == 2 && run.Metrics.ItemsFiltered == 1 && run.Metrics.ItemsDropped == 0
                && run.Metrics.ItemsFailed == 0, "Incorrect ETL accounting.");
        }

        var rows = File.ReadLines(json).Select(line => JsonSerializer.Deserialize(line, Codecs.Default.Row));
        Require(rows.SequenceEqual([new Row(1, "Α,β"), new Row(2, "line\r\nbreak")]), "NDJSON payload changed.");
        return new Counts(3, successes, Filtered: 1);
    }

    private static async Task<Counts> StreamingWithRecoveryAsync()
    {
        var input = new ChunkedInput("Id,Name\r\n1,Καφές\r\n2,extra,column\r\n-1,reject\r\n3,\"hello\r\nworld\""u8.ToArray());
        var destination = new MemoryStream();
        var rejected = new List<InvalidRecordInfo>();
        var definition = CsvPipelineDefinitionBuilder.FromCsvStream<Row>(
                new PipelineKey("stream-etl"), _ => ValueTask.FromResult<Stream>(input),
                new CsvSourceOptions
                {
                    InvalidRecordBehavior = CsvInvalidRecordBehavior.SkipAndLog,
                    MaxInvalidRecords = 1,
                    OnInvalidRecord = rejected.Add,
                },
                loggerFactory: NullLoggerFactory.Instance)
            .WithRuntimeOptions(new PipelineRuntimeOptions
            {
                MaxConcurrency = 2, InputCapacity = 1, OutputCapacity = 1, OutputPolicy = PipelineOutputPolicy.EmitAll,
            })
            .Where(new("positive"), row => row.Id > 0)
            .ToNdjsonStream(_ => ValueTask.FromResult<Stream>(destination), Codecs.Default.Row);

        var seen = new List<Row>();
        var filtered = 0;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var metrics = await definition.ForEachAsync((result, _) =>
        {
            if (result.Kind == PipelineResultKind.Filtered)
                filtered++;
            else if (result.IsSuccess)
                seen.Add(result.Value!);
            else
                throw new InvalidOperationException("Unexpected ETL result.");
            return ValueTask.CompletedTask;
        }, limit.Token);
        Require(!input.CanRead && !destination.CanWrite, "An owned ETL stream survived disposal.");
        var payloads = System.Text.Encoding.UTF8.GetString(destination.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize(line, Codecs.Default.Row)!).OrderBy(row => row.Id);
        Row[] expected = [new(1, "Καφές"), new(3, "hello\r\nworld")];
        Require(seen.OrderBy(item => item.Id).SequenceEqual(expected) && payloads.SequenceEqual(expected)
            && filtered == 1 && metrics.ItemsFiltered == 1 && metrics.ItemsProcessed == 2
            && metrics.ItemsFailed == 0 && metrics.ItemsDropped == 0 && metrics.OutputItemsDropped == 0,
            "Stream recovery, filtering or NDJSON output changed.");
        Require(rejected is [{ RecordIndex: 3, DataRecordCount: 2, InvalidRecordCount: 1 }],
            "The malformed CSV row was not reported exactly once.");
        return new Counts(4, seen.Count, Filtered: filtered, SkippedAtSource: rejected.Count);
    }

    private async Task<Counts> CsvToPostgreSqlAsync()
    {
        await using (var setup = await database.OpenConnectionAsync())
            await ConsumerSql.ExecuteAsync(setup, $"TRUNCATE {schema}.items");

        var input = new ChunkedInput("Id,Name\r\n1,a\r\n-1,reject\r\n2,b\r\n3,c"u8.ToArray());
        var clean = CsvPipelineDefinitionBuilder.FromCsvStream<Row>(
                new PipelineKey("csv"), _ => ValueTask.FromResult<Stream>(input), new CsvSourceOptions())
            .Where(new("positive"), row => row.Id > 0)
            .Select(new("id"), row => row.Id)
            .WithRuntimeOptions(new PipelineRuntimeOptions { InputCapacity = 1, OutputCapacity = 1 })
            .Build();
        // Both runs apply backpressure. Each COPY is a separate commit boundary.
        var copy = TransformPipeline.FromAsyncEnumerable(new PipelineKey("csv-copy"),
                () => clean.ReadValuesAsync().BatchAsync(2))
            .WithRuntimeOptions(new PipelineRuntimeOptions { InputCapacity = 1, OutputCapacity = 1 })
            .ToPostgreSqlBinaryCopy(database, $"COPY {schema}.items (id) FROM STDIN (FORMAT BINARY)",
                async (importer, id, ct) => await importer.WriteAsync(id, NpgsqlDbType.Integer, ct),
                new PostgreSqlBinaryCopySinkOptions { OperationName = "copy-csv", MaxRowsPerBatch = 2 });
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var metrics = await copy.ConsumeAsync(limit.Token);
        Require(!input.CanRead && metrics.ItemsProcessed == 2 && metrics.ItemsFailed == 0
            && metrics.ItemsRetried == 0 && metrics.ItemsDropped == 0, "CSV batch count or ownership changed.");
        await using var app = await database.OpenConnectionAsync(limit.Token);
        var committed = await ConsumerSql.CountAsync(app, $"SELECT count(*) FROM {schema}.items WHERE id IN (1,2,3)");
        Require(committed == 3 && await ConsumerSql.CountAsync(app, $"SELECT count(*) FROM {schema}.items") == committed,
            "Unexpected CSV rows after COPY or missing final partial batch.");
        return new Counts(4, checked((int)committed), Filtered: 1);
    }

    private async Task<Counts> IngestAsync()
    {
        // Leave both pool slots available for the streaming reader and the COPY writer.
        await using (var setup = await database.OpenConnectionAsync())
            await ConsumerSql.ExecuteAsync(setup, $"TRUNCATE {schema}.items");

        var query = DapperPipelineDefinitionBuilder.FromQuery<int>(
                new PipelineKey("query"), database, "SELECT generate_series(1,5) AS id ORDER BY id",
                new DapperQueryOptions { OperationName = "read-ids" }, rowMapper: reader => reader.GetInt32(0))
            .WithRuntimeOptions(new PipelineRuntimeOptions { OutputCapacity = 1 })
            .Build();
        var inputs = 0;
        var copy = TransformPipeline.FromAsyncEnumerable(new PipelineKey("copy"),
                () => ReadIds().BatchBySizeAsync(maxItems: 3, maxSize: 2 * sizeof(int),
                    sizeSelector: static _ => sizeof(int), maxDelay: TimeSpan.FromMinutes(1)))
            .WithRuntimeOptions(new PipelineRuntimeOptions { OutputPolicy = PipelineOutputPolicy.EmitAll, OutputCapacity = 1 })
            .ToPostgreSqlBinaryCopy(database, $"COPY {schema}.items (id) FROM STDIN (FORMAT BINARY)",
                async (importer, id, ct) => await importer.WriteAsync(id, NpgsqlDbType.Integer, ct),
                new PostgreSqlBinaryCopySinkOptions { OperationName = "write-ids", MaxRowsPerBatch = 2 });
        var committed = await PipelineDrain.ReadAllAsync(copy);
        Require(inputs == 5 && committed.Select(batch => batch.Count).SequenceEqual([2, 2, 1])
            && committed.SelectMany(batch => batch).SequenceEqual([10, 20, 30, 40, 50]), "Unexpected batch payloads.");
        await using var app = await database.OpenConnectionAsync();
        Require(await ConsumerSql.CountAsync(app, $"SELECT count(*) FROM {schema}.items") == 5
            && await ConsumerSql.CountAsync(app, $"SELECT count(*) FROM {schema}.items WHERE id IN (10,20,30,40,50)") == 5,
            "Missing committed rows.");
        return new Counts(inputs, committed.Sum(batch => batch.Count));

        async IAsyncEnumerable<int> ReadIds([EnumeratorCancellation] CancellationToken ct = default)
        {
            await using var run = await query.StartAsync(ct);
            await foreach (var result in run.ReadResultsAsync(ct))
            {
                Require(result.IsSuccess && result.Value == ++inputs, "Unexpected query results.");
                yield return result.Value * 10;
            }
            await run.Completion;
        }
    }

    private async Task<Counts> HttpAsync()
    {
        await using var app = await database.OpenConnectionAsync();
        await ConsumerSql.ExecuteAsync(app, $"TRUNCATE {schema}.items");
        var handler = new Feed();
        using var client = new HttpClient(handler) { BaseAddress = new UriBuilder(Uri.UriSchemeHttps, "example.test").Uri };
        var attempts = new Dictionary<int, int>();
        var retry = new ResiliencePipelineBuilder<StageResult<int>>()
            .AddRetry(new RetryStrategyOptions<StageResult<int>>
            {
                MaxRetryAttempts = 1,
                Delay = TimeSpan.Zero,
                ShouldHandle = new PredicateBuilder<StageResult<int>>().Handle<TimeoutException>(),
            }).Build();

        var definition = HttpJsonPipelineDefinitionBuilderExtensions.FromHttpNdjson(
                new PipelineKey("http"), client,
                (_, _) => ValueTask.FromResult(new HttpRequestMessage(HttpMethod.Get, "items")),
                Codecs.Default.Int32, new HttpNdjsonOptions { NullItemPolicy = HttpJsonNullItemPolicy.Skip })
            .WithRuntimeOptions(new PipelineRuntimeOptions { OutputPolicy = PipelineOutputPolicy.EmitAll, MaxConcurrency = 1 })
            .Transform(new PipelineStageKey("retry"), PollyPipelineComponents.Decorate<int, int>(
                (_, _) => ValueTask.FromResult<IPipelineTransformer<int, int>>(new Map<int>(id =>
                {
                    if (attempts.TryAdd(id, 1))
                        throw new TimeoutException("transient mapping error");
                    attempts[id]++;
                    return StageResult<int>.Success(id);
                })), retry, PollyInnerTransformOwnership.Owned, new PollyTransformDecoratorOptions { OperationKey = "mapping" }),
                new StageFailureOptions { Retry = null })
            .ToCommand(database, $"INSERT INTO {schema}.items(id) VALUES (@Id)",
                new DapperSinkOptions { OperationName = "insert" }, parameterFactory: envelope => new { Id = envelope.Payload });
        var rows = await PipelineDrain.ReadAllAsync(definition);
        Require(handler.Calls == 1 && handler.ResponsesDisposed == 1 && rows.SequenceEqual([1, 2, 3]) && attempts.Values.All(n => n == 2),
            "The retry boundary included transport or repeated mapping.");
        Require(await ConsumerSql.CountAsync(app, $"SELECT count(*) FROM {schema}.items") == 3
            && await ConsumerSql.CountAsync(app, $"SELECT count(*) FROM {schema}.items WHERE id IN (1,2,3)") == 3,
            "Expected three committed inserts.");
        return new Counts(4, rows.Count, Retries: attempts.Values.Sum() - rows.Count, SkippedAtSource: 1);
    }

    private static async Task<Counts> HostedAsync()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exported = new List<Activity>();
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddOpenTelemetry().WithTracing(t => t.AddInMemoryExporter(exported)).AddSmartPipeInstrumentation();
        var disposals = 0;
        var processed = 0;
        builder.Services.AddScoped<IPipelineSource<int>>(_ => new NumberSource(FeedAsync(), () =>
        {
            Require(exited.Task.IsCompleted, "Scope disposed while the iterator was active.");
            Interlocked.Increment(ref disposals);
        }));
        var definition = PipelineDefinitionBuilder.From(new PipelineKey("hosted"),
                PipelineComponent.ScopeOwned<IPipelineSource<int>>((context, _) =>
                    ValueTask.FromResult(context.Services!.GetRequiredService<IPipelineSource<int>>())))
            .Transform(new PipelineStageKey("count"), Stage<int>(item =>
            {
                Interlocked.Increment(ref processed);
                return StageResult<int>.Success(item);
            }))
            .Build();
        var registration = builder.Services.AddSmartPipe().AddPipeline(definition);
        registration.AddLiveness().AddReadiness();
        registration.RunAsHostedService();
        using var host = builder.Build();
        var health = host.Services.GetRequiredService<HealthCheckService>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var key = SmartPipeHealthCheckNames.Readiness(registration.Key);
        var initial = await health.CheckHealthAsync(timeout.Token);
        Require(initial.Entries[key].Status == HealthStatus.Unhealthy, "Premature readiness.");
        await host.StartAsync(timeout.Token);
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            var running = await health.CheckHealthAsync(timeout.Token);
            Require(running.Entries[key].Status == HealthStatus.Healthy, "Running source was not ready.");
        }
        finally
        {
            release.TrySetResult();
            await host.StopAsync(timeout.Token);
        }

        await exited.Task.WaitAsync(timeout.Token);
        var stopped = await health.CheckHealthAsync(timeout.Token);
        Require(stopped.Entries[key].Status == HealthStatus.Unhealthy, "Stopped source still reported ready.");
        Require(disposals == 1 && processed == 1, "The hosted scope must process and dispose exactly once.");
        Require(host.Services.GetRequiredService<TracerProvider>().ForceFlush(), "Tracing did not flush.");
        Require(exported.Count(span => span.OperationName == "Pipeline.Run") == 1, "Missing or duplicated hosted span.");
        return new Counts(1, processed);

        async IAsyncEnumerable<int> FeedAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            try
            {
                yield return 1;
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            finally
            {
                exited.TrySetResult();
            }
        }
    }

    private async Task<Counts> RecoveryAsync()
    {
        var file = Path.Combine(directory.FullName, "failure.jsonl");
        ulong trace = 0;
        var failures = 0;
        await using (var stream = File.Create(file))
        {
            var definition = FromNumbers("failed", 1)
                .Transform(new PipelineStageKey("fail"), Stage<int>(_ =>
                    StageResult<int>.Failure(new SmartPipeError("invalid", ErrorType.Permanent))),
                    new StageFailureOptions { OnPermanentFailure = FailureAction.DeadLetter, Retry = null },
                    new StageDeadLetterOptions<int>(stream, new JsonLinesDeadLetterSerializer<int>()))
                .Build();
            await using var run = await definition.StartAsync();
            await foreach (var result in run.Outputs.ReadAllAsync().Select(output => output.Result))
            {
                Require(!result.IsSuccess, "Failed input emitted a success.");
                failures++;
                trace = result.TraceId;
            }
            await run.Completion;
            Require(failures == 1 && run.Metrics.ItemsDeadLettered == 1 && trace != 0, "Missing dead letter.");
        }

        var replay = PipelineDefinitionBuilder.From(new PipelineKey("replay"),
                PipelineComponent.RuntimeOwned<IPipelineSource<int>>((_, _) =>
                    ValueTask.FromResult<IPipelineSource<int>>(new DeadLetterSource<int>(file))))
            .Transform(new PipelineStageKey("recover"), Stage<int>(value => StageResult<int>.Success(value + 1)))
            .Build();
        await using var recovered = await replay.StartAsync();
        var results = 0;
        await foreach (var output in recovered.Outputs.ReadAllAsync())
        {
            Require(output.Result.IsSuccess && output.Result.Value == 2 && output.Envelope?.TraceId == trace
                && output.Envelope.Metadata.GetString("input") == "1",
                "Replay lost correlation or payload.");
            results++;
        }
        await recovered.Completion;
        Require(results == 1, "Replay count mismatch.");

        // The same persisted file must also be readable through the generated, non-seekable API.
        var input = new ChunkedInput(await File.ReadAllBytesAsync(file));
        var streamed = JsonPipelineDefinitionBuilder.FromJsonDeadLetterStream(
                new PipelineKey("stream-replay"), _ => ValueTask.FromResult<Stream>(input),
                Codecs.Default.DeadLetterEnvelopeInt32, new DeadLetterSourceOptions { Format = JsonFileFormat.Ndjson })
            .Select(new("recover"), value => value + 1)
            .Build();
        await using var replayRun = await streamed.StartAsync();
        var item = await replayRun.Outputs.ReadAllAsync().SingleAsync();
        await replayRun.Completion;
        Require(item.Result.IsSuccess && item.Result.Value == 2 && item.Envelope?.TraceId == trace
            && item.Envelope.Metadata.GetString("input") == "1" && !input.CanRead,
            "Stream replay lost correlation, metadata or ownership.");
        return new Counts(1, results, Errors: failures);
    }

    private static PipelineDefinitionBuilder<int> FromNumbers(string name, int count) =>
        PipelineDefinitionBuilder.From(new PipelineKey(name), PipelineComponent.RuntimeOwned<IPipelineSource<int>>(
            (_, _) => ValueTask.FromResult<IPipelineSource<int>>(new NumberSource(Numbers(count)))));

    private static async IAsyncEnumerable<int> Numbers(int count)
    {
        await Task.Yield();
        for (var i = 1; i <= count; i++)
            yield return i;
    }

    private static PipelineComponent<IPipelineTransformer<T, T>> Stage<T>(Func<T, StageResult<T>> map) =>
        PipelineComponent.RuntimeOwned<IPipelineTransformer<T, T>>(
            (_, _) => ValueTask.FromResult<IPipelineTransformer<T, T>>(new Map<T>(map)));
}
