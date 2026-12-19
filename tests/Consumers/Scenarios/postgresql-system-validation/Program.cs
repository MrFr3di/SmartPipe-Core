using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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
using static SmartPipe.Consumer.PostgreSql.ConsumerCheck;

const string Scenario = "postgresql-system-validation";
var connection = new NpgsqlConnectionStringBuilder(ConsumerEnvironment.RequireConnectionString())
{
    MaxPoolSize = 2,
    MinPoolSize = 0,
    Pooling = true,
};
await using var database = NpgsqlDataSource.Create(connection.ConnectionString);
var schema = $"sp_validation_{Guid.NewGuid():N}";
var repetitions = int.Parse(Environment.GetEnvironmentVariable("SMARTPIPE_VALIDATION_REPETITIONS") ?? "1",
    System.Globalization.CultureInfo.InvariantCulture);
Require(repetitions is >= 1 and <= 100, "Select between 1 and 100 validation rounds.");
var completed = false;
var directory = Directory.CreateTempSubdirectory("smartpipe-system-");
try
{
    await using (var setup = await database.OpenConnectionAsync())
        await ConsumerSql.ExecuteAsync(setup, $"CREATE SCHEMA {schema}; CREATE TABLE {schema}.items (id integer primary key)");

    for (var round = 1; round <= repetitions; round++)
    {
        await CheckAsync("W1", CpuAsync);
        await CheckAsync("W2", StreamingAsync);
        await CheckAsync("W3", IngestAsync);
        await CheckAsync("W4", HttpAsync);
        await CheckAsync("W5", HostedAsync);
        await CheckAsync("W6", RecoveryAsync);

        async Task CheckAsync(string name, Func<Task<Counts>> run)
        {
            var result = await run();
            // With a pool size of two, even a single leaked lease prevents this pair.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using (var first = await database.OpenConnectionAsync(timeout.Token))
            await using (var second = await database.OpenConnectionAsync(timeout.Token))
                Require(first.ProcessID != second.ProcessID, "Pool did not return two distinct connections.");
            Require(result.Drops == 0, $"{name} has unaccounted logical inputs.");
            using var process = Process.GetCurrentProcess();
            Console.WriteLine($"SYSTEM {round} {name} {result} poolSlotsRecovered=2 " +
                $"peakWorkingSet={process.PeakWorkingSet64} retainedManaged={GC.GetTotalMemory(forceFullCollection: repetitions > 1)}");
        }
    }
    completed = true;
}
finally
{
    try
    {
        if (completed)
        {
            await using var cleanup = await database.OpenConnectionAsync();
            await ConsumerSql.ExecuteAsync(cleanup, $"DROP SCHEMA {schema} CASCADE");
        }
        else
        {
            // The helper preserves the original workload failure on cleanup errors.
            await ConsumerSql.DropSchemaAsync(database, schema);
        }
    }
    finally
    {
        directory.Delete(recursive: true);
    }
}

Console.WriteLine($"CONSUMER_OK {Scenario}");

static async Task<Counts> CpuAsync()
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

async Task<Counts> StreamingAsync()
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

async Task<Counts> IngestAsync()
{
    await using var app = await database.OpenConnectionAsync();
    await ConsumerSql.ExecuteAsync(app, $"TRUNCATE {schema}.items");
    var query = DapperPipelineDefinitionBuilder.FromQuery<int>(
        new PipelineKey("query"), database, "SELECT generate_series(1,5) AS id ORDER BY id",
        new DapperQueryOptions { OperationName = "read-ids" }, rowMapper: reader => reader.GetInt32(0))
        .Build();
    var ids = await PipelineDrain.ReadAllAsync(query);
    Require(ids.SequenceEqual([1, 2, 3, 4, 5]), "Unexpected query results.");
    var batches = ids.Select(i => i * 10).Chunk(2).Cast<IReadOnlyList<int>>().ToList();
    var copy = BatchDefinitions.FromBatches<int>(new PipelineKey("copy"), batches)
        .WithRuntimeOptions(new PipelineRuntimeOptions { OutputPolicy = PipelineOutputPolicy.EmitAll })
        .ToPostgreSqlBinaryCopy(database, $"COPY {schema}.items (id) FROM STDIN (FORMAT BINARY)",
            async (importer, id, ct) => await importer.WriteAsync(id, NpgsqlDbType.Integer, ct),
            new PostgreSqlBinaryCopySinkOptions { OperationName = "write-ids", MaxRowsPerBatch = 2 });
    var committed = await PipelineDrain.ReadAllAsync(copy);
    Require(committed.Select(batch => batch.Count).SequenceEqual([2, 2, 1]), "Unexpected batch boundaries.");
    Require(await ConsumerSql.CountAsync(app, $"SELECT count(*) FROM {schema}.items") == 5
        && await ConsumerSql.CountAsync(app, $"SELECT count(*) FROM {schema}.items WHERE id IN (10,20,30,40,50)") == 5,
        "Missing committed rows.");
    return new Counts(ids.Count, committed.Sum(batch => batch.Count));
}

async Task<Counts> HttpAsync()
{
    await using var app = await database.OpenConnectionAsync();
    await ConsumerSql.ExecuteAsync(app, $"TRUNCATE {schema}.items");
    var handler = new Feed();
    using var client = new HttpClient(handler);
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
            (_, _) => ValueTask.FromResult(new HttpRequestMessage(HttpMethod.Get, "https://example.test/items")),
            Codecs.Default.Int32)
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
    Require(handler.Calls == 1 && rows.SequenceEqual([1, 2, 3]) && attempts.Values.All(n => n == 2),
        "The retry boundary included transport or repeated mapping.");
    Require(await ConsumerSql.CountAsync(app, $"SELECT count(*) FROM {schema}.items") == 3
        && await ConsumerSql.CountAsync(app, $"SELECT count(*) FROM {schema}.items WHERE id IN (1,2,3)") == 3,
        "Expected three committed inserts.");
    return new Counts(3, rows.Count, Retries: attempts.Values.Sum() - rows.Count);
}

static async Task<Counts> HostedAsync()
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

async Task<Counts> RecoveryAsync()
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
        await foreach (var output in run.Outputs.ReadAllAsync())
        {
            Require(!output.Result.IsSuccess, "Failed input emitted a success.");
            failures++;
            trace = output.Result.TraceId;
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
    return new Counts(1, results, Errors: failures);
}

static PipelineDefinitionBuilder<int> FromNumbers(string name, int count) =>
    PipelineDefinitionBuilder.From(new PipelineKey(name), PipelineComponent.RuntimeOwned<IPipelineSource<int>>(
        (_, _) => ValueTask.FromResult<IPipelineSource<int>>(new NumberSource(Numbers(count)))));

static async IAsyncEnumerable<int> Numbers(int count)
{
    await Task.Yield();
    for (var i = 1; i <= count; i++)
        yield return i;
}

static PipelineComponent<IPipelineTransformer<T, T>> Stage<T>(Func<T, StageResult<T>> map) =>
    PipelineComponent.RuntimeOwned<IPipelineTransformer<T, T>>(
        (_, _) => ValueTask.FromResult<IPipelineTransformer<T, T>>(new Map<T>(map)));

sealed class NumberSource(IAsyncEnumerable<int> values, Action? disposed = null) : IPipelineSource<int>
{
    public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

    public async IAsyncEnumerable<ProcessingEnvelope<int>> ReadEnvelopesAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var value in values.WithCancellation(ct))
        {
            var id = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            yield return ProcessingEnvelope<int>.Create(value) with { Metadata = MetadataBag.Empty.Set("input", id) };
        }
    }

    public ValueTask DisposeAsync()
    {
        disposed?.Invoke();
        return ValueTask.CompletedTask;
    }
}

sealed class Map<T>(Func<T, StageResult<T>> map) : IPipelineTransformer<T, T>
{
    public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
    public ValueTask<StageResult<T>> TransformAsync(ProcessingEnvelope<T> envelope, CancellationToken ct = default) =>
        ValueTask.FromResult(map(envelope.Payload));
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

sealed class Feed : HttpMessageHandler
{
    public int Calls { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Calls++;
        return Task.FromResult(new HttpResponseMessage
        {
            Content = new StringContent("1\r\n2\n3", Encoding.UTF8, "application/x-ndjson"),
        });
    }
}

sealed record Counts(int Inputs, int Results, int Filtered = 0, int Retries = 0, int Errors = 0)
{
    // W6 counts a recovered error as a result. Retries are additional attempts on the same input.
    public int Drops => Inputs - Results - Filtered;
}

[JsonSerializable(typeof(Row))]
[JsonSerializable(typeof(List<Row>))]
[JsonSerializable(typeof(int))]
internal sealed partial class Codecs : JsonSerializerContext;
