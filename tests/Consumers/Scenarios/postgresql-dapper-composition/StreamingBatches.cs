using System.Runtime.CompilerServices;
using Npgsql;
using SmartPipe.Core;
using SmartPipe.Extensions.Dapper;
using SmartPipe.Extensions.PostgreSql;
using SmartPipe.Extensions.Transforms;
using static SmartPipe.Consumer.PostgreSql.ConsumerCheck;

namespace SmartPipe.Consumer.PostgreSql;

internal static class StreamingBatches
{
    public static async Task VerifyAsync(NpgsqlDataSource dataSource, NpgsqlConnection application)
    {
        await ConsumerSql.ExecuteAsync(application, $"""
            CREATE TABLE {ConsumerSql.Schema}.batched (id integer PRIMARY KEY, name text NOT NULL);
            CREATE TABLE {ConsumerSql.Schema}.copied (LIKE {ConsumerSql.Schema}.batched INCLUDING ALL);
            """);

        var rows = Enumerable.Range(1, 5).Select(id => new Row(id, $"row-{id}")).ToArray();
        var options = new PipelineRuntimeOptions
        {
            InputCapacity = 1,
            OutputCapacity = 1,
            OutputPolicy = PipelineOutputPolicy.EmitAll,
        };
        var insert = TransformPipeline.FromAsyncEnumerable(
                new PipelineKey("batch-insert"), () => rows.ToAsyncEnumerable().BatchAsync(2))
            .WithRuntimeOptions(options)
            .ToBatchCommand(
                dataSource,
                $"INSERT INTO {ConsumerSql.Schema}.batched (id, name) VALUES (@Id, @Name)",
                new DapperBatchSinkOptions
                {
                    OperationName = "batch-insert",
                    TransactionMode = DapperBatchTransactionMode.PerBatch,
                    MaxBatchItems = 2,
                },
                row => new { row.Id, row.Name });

        VerifyBatches(await PipelineDrain.ReadAllAsync(insert), rows, "Dapper");

        // Stream the committed rows into COPY without materializing the intermediate table.
        var copy = TransformPipeline.FromAsyncEnumerable(
                new PipelineKey("batch-copy"),
                () => ReadRowsAsync().BatchAsync(2, TimeSpan.FromMinutes(1)))
            .WithRuntimeOptions(options)
            .ToPostgreSqlBinaryCopy(
                dataSource,
                $"COPY {ConsumerSql.Schema}.copied (id, name) FROM STDIN (FORMAT BINARY)",
                CopyCallbacks.WriteRowAsync,
                new PostgreSqlBinaryCopySinkOptions { OperationName = "batch-copy", MaxRowsPerBatch = 2 });

        VerifyBatches(await PipelineDrain.ReadAllAsync(copy), rows, "COPY");
        var persisted = await ConsumerSql.ReadRowsAsync(application, $"SELECT id, name FROM {ConsumerSql.Schema}.copied ORDER BY id");
        Require(persisted.SequenceEqual(rows), "COPY changed, lost or duplicated committed rows.");

        // Force the last row of the second COPY to collide with an existing key.
        await ConsumerSql.ExecuteAsync(application, $"""
            TRUNCATE {ConsumerSql.Schema}.copied;
            INSERT INTO {ConsumerSql.Schema}.copied VALUES (4, 'existing');
            """);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using (var run = await copy.StartAsync(limit.Token))
        {
            var first = await run.Outputs.ReadAsync(limit.Token);
            Require(first.Result.IsSuccess && first.Result.Value!.SequenceEqual(rows.Take(2)),
                "COPY did not acknowledge the first committed batch.");
            try
            {
                await run.Completion.WaitAsync(limit.Token);
                throw new InvalidOperationException("COPY reported a duplicate key as committed.");
            }
            catch (Exception failure)
            {
                var primary = failure is AggregateException aggregate ? aggregate.InnerExceptions[0] : failure;
                if (primary is not PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
                    throw;
            }

            Require(run.State == PipelineRunState.Faulted && run.Metrics.ItemsRetried == 0
                && !run.Outputs.TryRead(out _), "Failed COPY was retried or acknowledged.");
        }

        var remaining = await ConsumerSql.ReadRowsAsync(application, $"SELECT id, name FROM {ConsumerSql.Schema}.copied ORDER BY id");
        Require(remaining.SequenceEqual([rows[0], rows[1], new Row(4, "existing")]),
            "COPY changed an earlier commit, persisted part of a failed batch or flushed the tail.");

        async IAsyncEnumerable<Row> ReadRowsAsync([EnumeratorCancellation] CancellationToken token = default)
        {
            await using var command = application.CreateCommand();
            command.CommandText = $"SELECT id, name FROM {ConsumerSql.Schema}.batched ORDER BY id";
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                yield return new Row(reader.GetInt32(0), reader.GetString(1));
        }
    }

    private static void VerifyBatches(List<IReadOnlyList<Row>> batches, Row[] rows, string provider)
    {
        Require(batches is [{ Count: 2 }, { Count: 2 }, { Count: 1 }]
            && batches.SelectMany(batch => batch).SequenceEqual(rows),
            $"{provider} returned unexpected batch boundaries or rows.");
    }
}
