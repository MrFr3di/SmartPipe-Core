using System.Diagnostics;
using Npgsql;
using SmartPipe.Consumer.PostgreSql;
using static SmartPipe.Consumer.PostgreSql.ConsumerCheck;

namespace SmartPipe.Consumer.SystemValidation;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        var duration = args switch
        {
            [] => TimeSpan.Zero,
            ["--soak-minutes", var minutes] when int.TryParse(minutes, out var value) && value is >= 1 and <= 60
                => TimeSpan.FromMinutes(value),
            _ => throw new ArgumentException("Expected --soak-minutes followed by 1 through 60.", nameof(args)),
        };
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
        var validation = new Workloads(database, schema, directory);
        try
        {
            await using (var setup = await database.OpenConnectionAsync())
                await ConsumerSql.ExecuteAsync(setup, $"CREATE SCHEMA {schema}; CREATE TABLE {schema}.items (id integer primary key)");

            await RunRoundsAsync(validation, repetitions, duration);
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

        Console.WriteLine("CONSUMER_OK postgresql-system-validation");
    }

    private static async Task RunRoundsAsync(Workloads validation, int repetitions, TimeSpan duration)
    {
        var clock = Stopwatch.StartNew();
        var next = TimeSpan.Zero;
        var round = 0;
        do
        {
            await validation.RunAsync(++round);
            if (duration > TimeSpan.Zero && clock.Elapsed >= next)
            {
                Sample(round, clock.Elapsed);
                next = clock.Elapsed + TimeSpan.FromSeconds(30);
            }
        }
        while (duration == TimeSpan.Zero ? round < repetitions : clock.Elapsed < duration);

        if (duration > TimeSpan.Zero)
            Sample(round, clock.Elapsed);
    }

    private static void Sample(int round, TimeSpan elapsed)
    {
        using var process = Process.GetCurrentProcess();
        var gc = GC.GetGCMemoryInfo();
        var generations = gc.GenerationInfo;
        Console.WriteLine($"SOAK {round} {(long)elapsed.TotalMilliseconds} {process.WorkingSet64} " +
            $"{process.HandleCount} {process.Threads.Count} {Timer.ActiveCount} {ThreadPool.PendingWorkItemCount} " +
            $"{GC.CollectionCount(0)} {GC.CollectionCount(1)} {GC.CollectionCount(2)} " +
            $"{gc.HeapSizeBytes - gc.FragmentedBytes} {generations[0].SizeAfterBytes} " +
            $"{generations[1].SizeAfterBytes} {generations[2].SizeAfterBytes} " +
            $"{generations[3].SizeAfterBytes} {generations[4].SizeAfterBytes}");
    }
}
