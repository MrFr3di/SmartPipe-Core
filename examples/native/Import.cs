#:project ../../src/SmartPipe.Extensions.Json/SmartPipe.Extensions.Json.csproj
#:property JsonSerializerIsReflectionEnabledByDefault=false

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SmartPipe.Core;
using SmartPipe.Examples.Native;
using SmartPipe.Extensions;
using SmartPipe.Extensions.Json;

// The picker returns a new readable stream for every attempt.
var directory = Directory.CreateTempSubdirectory("smartpipe-import-");
try
{
    var destination = Path.Combine(directory.FullName, "readings.ndjson");
    await File.WriteAllTextAsync(destination, "previous export");
    const string input = "{\"Value\":4}\n{\"Value\":9}\n";
    var opened = new List<MemoryStream>();
    ValueTask<Stream> OpenRead(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(input), writable: false);
        opened.Add(stream);
        return ValueTask.FromResult<Stream>(stream);
    }

    // Simulate closing a view after one staged row, without sleeping or racing a timer.
    using var close = new CancellationTokenSource();
    long staged = 0;
    try
    {
        await ReadingImport.RunAsync(OpenRead, destination, count =>
        {
            Interlocked.Exchange(ref staged, count);
            close.Cancel();
        }, close.Token);
        throw new InvalidOperationException("The cancelled import completed.");
    }
    catch (OperationCanceledException) when (close.IsCancellationRequested)
    {
        if (staged != 1 || opened.Single().CanRead ||
            await File.ReadAllTextAsync(destination) != "previous export")
            throw new InvalidOperationException("Cancellation did not preserve the previous export.");
        Console.WriteLine("Cancelled after 1 row. Previous export preserved.");
    }

    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await ReadingImport.RunAsync(OpenRead, destination, count => Interlocked.Exchange(ref staged, count), limit.Token);
    if (staged != 2 || opened.Count != 2 || opened.Any(s => s.CanRead) ||
        await File.ReadAllTextAsync(destination) != input || directory.EnumerateFiles().Count() != 1)
        throw new InvalidOperationException("Unexpected file contents or unclosed resource.");
    Console.WriteLine("Published 2 rows.");
}
finally
{
    directory.Delete(recursive: true);
}

namespace SmartPipe.Examples.Native
{
    internal static class ReadingImport
    {
        internal static Task RunAsync(
            Func<CancellationToken, ValueTask<Stream>> openRead,
            string destination,
            Action<long> recordStagedCount,
            CancellationToken cancellationToken)
        {
            var metadata = ReadingContext.Default.Reading;
            var pipeline = JsonPipelineDefinitionBuilder.FromNdjsonStream(
                    new PipelineKey("readings"), openRead, metadata,
                    new JsonFileSourceOptions { MaxRecordSizeBytes = 64 * 1024 })
                .WithRuntimeOptions(new PipelineRuntimeOptions { OutputCapacity = 8 })
                .Build();

            return PipelineStream.ReplaceFileAsync(destination, async (target, token) =>
            {
                long staged = 0;
                byte[] newline = [(byte)'\n'];
                await foreach (var row in pipeline.ReadValuesAsync(token).ConfigureAwait(false))
                {
                    await JsonSerializer.SerializeAsync(target, row, metadata, token).ConfigureAwait(false);
                    await target.WriteAsync(newline, token).ConfigureAwait(false);
                    recordStagedCount(++staged);
                }
            }, cancellationToken);
        }
    }

    internal sealed record Reading(int Value);

    [JsonSerializable(typeof(Reading))]
    internal sealed partial class ReadingContext : JsonSerializerContext;
}
