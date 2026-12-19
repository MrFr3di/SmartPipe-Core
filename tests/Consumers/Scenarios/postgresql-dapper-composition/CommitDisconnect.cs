using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Npgsql;
using NpgsqlTypes;
using SmartPipe.Core;
using SmartPipe.Extensions.Dapper;
using SmartPipe.Extensions.PostgreSql;
using static SmartPipe.Consumer.PostgreSql.ConsumerCheck;

namespace SmartPipe.Consumer.PostgreSql;

// Only for the disposable, loopback PostgreSQL service. The application connection
// bypasses the relay and checks durable effects independently of the failed run.
internal static class CommitDisconnect
{
    private enum Boundary { BeforeCommit, AfterCommit, AfterCopy }

    public static async Task VerifyIfEnabledAsync(string connectionString, NpgsqlConnection application, string schema)
    {
        if (Environment.GetEnvironmentVariable("SMARTPIPE_TEST_COMMIT_DISCONNECT") != "1")
            return;

        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        Require(settings.Host == IPAddress.Loopback.ToString() && settings.SslMode is SslMode.Disable or SslMode.Prefer,
            "Disconnect qualification requires the disposable loopback test server.");
        var endpoint = new IPEndPoint(IPAddress.Loopback, settings.Port);
        await ConsumerSql.ExecuteAsync(application, $"""
            CREATE SEQUENCE {schema}.disconnect_attempts;
            CREATE TABLE {schema}.disconnect_rows (
                id integer NOT NULL,
                attempt bigint DEFAULT nextval('{schema}.disconnect_attempts')
            );
            """);
        var executions = 0;
        foreach (var boundary in Enum.GetValues<Boundary>())
        {
            await ConsumerSql.ExecuteAsync(application, $"TRUNCATE {schema}.disconnect_rows");
            await FailWriteAsync(settings, endpoint, schema, boundary);
            executions++;
            var expected = boundary == Boundary.BeforeCommit ? 0 : 1;
            Require(await ConsumerSql.CountAsync(application, $"SELECT count(*) FROM {schema}.disconnect_rows") == expected,
                $"Unexpected durable effect at {boundary}.");
            Require(await ConsumerSql.CountAsync(application, $"SELECT last_value FROM {schema}.disconnect_attempts") == executions,
                $"Expected only one provider execution at {boundary}.");
            Console.WriteLine($"DISCONNECT {boundary} durable={expected} attempts=1");
        }
    }

    private static async Task FailWriteAsync(NpgsqlConnectionStringBuilder settings, IPEndPoint endpoint,
        string schema, Boundary boundary)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        settings.Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        settings.SslMode = SslMode.Disable;
        settings.GssEncryptionMode = GssEncryptionMode.Disable;
        settings.Pooling = false;
        await using var target = NpgsqlDataSource.Create(settings.ConnectionString);
        var source = BatchDefinitions.FromBatches<int>(new PipelineKey("disconnect"), [[42]])
            .WithRuntimeOptions(new PipelineRuntimeOptions { OutputPolicy = PipelineOutputPolicy.EmitAll });
        var definition = boundary == Boundary.AfterCopy
            ? source.ToPostgreSqlBinaryCopy(target, $"COPY {schema}.disconnect_rows (id) FROM STDIN (FORMAT BINARY)",
                async (importer, id, token) => await importer.WriteAsync(id, NpgsqlDbType.Integer, token),
                new PostgreSqlBinaryCopySinkOptions { OperationName = "disconnect-copy", MaxRowsPerBatch = 1 })
            : source.ToBatchCommand(target, $"INSERT INTO {schema}.disconnect_rows(id) VALUES (@Id)",
                new DapperBatchSinkOptions
                {
                    OperationName = "disconnect-command",
                    TransactionMode = DapperBatchTransactionMode.PerBatch,
                    MaxBatchItems = 1,
                }, item => new { Id = item });

        var relay = DisconnectAsync(listener, endpoint, boundary, ct);
        try
        {
            await using var run = await definition.StartAsync(ct);
            await relay.WaitAsync(ct);
            try
            {
                await run.Completion.WaitAsync(ct);
                throw new InvalidOperationException($"Reported success without acknowledgement at {boundary}.");
            }
            catch (Exception failure)
            {
                var primary = failure is AggregateException aggregate ? aggregate.InnerExceptions[0] : failure;
                if (primary is not NpgsqlException { InnerException: IOException })
                    throw;
            }

            Require(run.State == PipelineRunState.Faulted && run.Metrics.ItemsRetried == 0 && !run.Outputs.TryRead(out _),
                $"Disconnect at {boundary} must fault without replay or success output.");
        }
        finally
        {
            await timeout.CancelAsync();
            await relay.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static async Task DisconnectAsync(TcpListener listener, IPEndPoint endpoint, Boundary boundary, CancellationToken ct)
    {
        using var client = await listener.AcceptTcpClientAsync(ct);
        listener.Stop();
        using var server = new TcpClient();
        await server.ConnectAsync(endpoint, ct);
        using var forwarding = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var requests = client.GetStream().CopyToAsync(server.GetStream(), forwarding.Token);
        try
        {
            await WithholdResponseAsync(server.GetStream(), client.GetStream(), boundary, ct);
        }
        finally
        {
            await forwarding.CancelAsync();
            try
            {
                await requests;
            }
            catch (OperationCanceledException) when (forwarding.IsCancellationRequested)
            {
                // Cancellation joins the pending read before either socket is closed.
            }
        }
    }

    private static async Task WithholdResponseAsync(Stream server, Stream client, Boundary boundary, CancellationToken ct)
    {
        var tag = boundary switch
        {
            Boundary.BeforeCommit => "INSERT 0 1",
            Boundary.AfterCommit => "COMMIT",
            Boundary.AfterCopy => "COPY 1",
            _ => throw new ArgumentOutOfRangeException(nameof(boundary)),
        };
        var expected = Encoding.ASCII.GetBytes(tag + "\0");
        var header = new byte[5];
        var withholding = false;
        while (true)
        {
            await server.ReadExactlyAsync(header, ct);
            var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
            Require(length is >= 4 and <= 65536, "Unexpected test server frame length.");
            var payload = new byte[length - 4];
            await server.ReadExactlyAsync(payload, ct);
            // CommandComplete and ReadyForQuery can arrive together or in separate TCP reads.
            if (header[0] == 'C' && payload.AsSpan().SequenceEqual(expected))
                withholding = true;
            if (withholding)
            {
                if (header[0] != 'Z')
                    continue;
                var state = boundary == Boundary.BeforeCommit ? 'T' : 'I';
                Require(payload.Length == 1 && payload[0] == state, "Unexpected server transaction state.");
                return;
            }

            await client.WriteAsync(header, ct);
            await client.WriteAsync(payload, ct);
        }
    }
}
