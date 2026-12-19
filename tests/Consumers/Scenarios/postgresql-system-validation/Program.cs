using Npgsql;
using SmartPipe.Consumer.PostgreSql;
using static SmartPipe.Consumer.PostgreSql.ConsumerCheck;

namespace SmartPipe.Consumer.SystemValidation;

internal static class Program
{
    private static async Task Main()
    {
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

            for (var round = 1; round <= repetitions; round++)
            {
                await validation.RunAsync(round);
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

        Console.WriteLine("CONSUMER_OK postgresql-system-validation");
    }
}
