using Microsoft.Extensions.Logging.Abstractions;
using SmartPipe.ConsumerScenarios;
using SmartPipe.Core;
using SmartPipe.Extensions.Csv;

var input = Path.Combine(Path.GetTempPath(), $"smartpipe-csv-direct-{Guid.NewGuid():N}-in.csv");
var output = Path.Combine(Path.GetTempPath(), $"smartpipe-csv-direct-{Guid.NewGuid():N}-out.csv");
try
{
    await File.WriteAllTextAsync(input, "Name,Age\r\nAda,42\r\n");
    var definition = CsvPipelineDefinitionBuilder
        .FromCsvFile<Person>(new PipelineKey("csv-direct"), input, new CsvSourceOptions())
        .ToCsvFile(output, new CsvSinkOptions());
    await using var run = await definition.StartAsync();
    await run.Completion;
    if (!(await File.ReadAllTextAsync(output, CancellationToken.None)).Contains("Ada,42", StringComparison.Ordinal)) return 1;
}
finally
{
    File.Delete(input);
    File.Delete(output);
}

var destination = new MemoryStream();
var streamDefinition = CsvPipelineDefinitionBuilder.FromCsvStream<Person>(
    new PipelineKey("csv-stream"),
    static _ => ValueTask.FromResult<Stream>(new MemoryStream("Name,Age\r\nAda,42\r\n"u8.ToArray())),
    new CsvSourceOptions())
    .WithRuntimeOptions(new PipelineRuntimeOptions { OutputPolicy = PipelineOutputPolicy.EmitAll })
    .ToCsvStream(_ => ValueTask.FromResult<Stream>(destination), new CsvSinkOptions());

await using var streamRun = await streamDefinition.StartAsync();
var rows = new List<Person>();
await foreach (var result in streamRun.ReadResultsAsync())
{
    if (!result.IsSuccess) return 1;
    rows.Add(result.Value!);
}
await streamRun.Completion;
if (destination.CanWrite || !destination.ToArray().AsSpan().SequenceEqual("Name,Age\r\nAda,42\r\n"u8)) return 1;
if (rows is not [{ Name: "Ada", Age: 42 }]) return 1;

var recovery = CsvPipelineDefinitionBuilder.FromCsvStream<Person>(
    new PipelineKey("csv-recovery"),
    static _ => ValueTask.FromResult<Stream>(new MemoryStream(
        "Name,Age\rAda,42\r\"too long\r\nvalue\",4\rbad,abc\rbad,1,extra\rLin,0"u8.ToArray())),
    new CsvSourceOptions
    {
        InvalidRecordBehavior = CsvInvalidRecordBehavior.SkipAndLog,
        MaxFieldSizeCharacters = 6,
    },
    loggerFactory: NullLoggerFactory.Instance).Build();
await using var recoveryRun = await recovery.StartAsync();
var recovered = new List<Person>();
await foreach (var result in recoveryRun.ReadResultsAsync())
{
    if (!result.IsSuccess) return 1;
    recovered.Add(result.Value!);
}
await recoveryRun.Completion;
if (recovered is not [{ Name: "Ada", Age: 42 }, { Name: "Lin", Age: 0 }]) return 1;

await Console.Out.WriteLineAsync("CONSUMER_OK csv-direct");
return 0;

namespace SmartPipe.ConsumerScenarios
{
    internal sealed record Person(string Name, int Age);
}
