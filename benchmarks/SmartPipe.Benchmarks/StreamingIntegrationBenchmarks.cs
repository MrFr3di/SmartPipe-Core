using System.Text;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using SmartPipe.Core;
using SmartPipe.Extensions;
using SmartPipe.Extensions.Csv;
using SmartPipe.Extensions.Json;

namespace SmartPipe.Benchmarks;

/// <summary>Compares source and sink overhead without external disk or network variation.</summary>
[MemoryDiagnoser]
[BenchmarkCategory("Streaming")]
public class StreamingIntegrationBenchmarks
{
    private const int Rows = 1024;
    private static readonly PipelineKey Key = new("stream-benchmark");
    private PipelineDefinition<JsonBenchmarkItem, JsonBenchmarkItem> _csv = null!;
    private PipelineDefinition<JsonBenchmarkItem, JsonBenchmarkItem> _json = null!;
    private PipelineComponent<IPipelineSink<JsonBenchmarkItem>> _sink = null!;
    private ProcessingEnvelope<JsonBenchmarkItem> _envelope = null!;

    [Params(32, 1024)]
    public int PayloadLength { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var item = new JsonBenchmarkItem(42, new string('x', PayloadLength));
        var metadata = BenchmarkJsonContext.Default.JsonBenchmarkItem;
        var csvBytes = Encoding.UTF8.GetBytes("Value,Payload\r\n" +
            string.Concat(Enumerable.Repeat($"42,{item.Payload}\r\n", Rows)));
        var jsonBytes = Encoding.UTF8.GetBytes(
            string.Concat(Enumerable.Repeat(JsonSerializer.Serialize(item, metadata) + "\n", Rows)));
        _envelope = ProcessingEnvelope<JsonBenchmarkItem>.Create(item);
        _sink = JsonPipelineComponents.NdjsonStreamSink(_ => ValueTask.FromResult(Stream.Null), metadata);
        _csv = CsvPipelineDefinitionBuilder.FromCsvStream<JsonBenchmarkItem>(
            Key, _ => ValueTask.FromResult<Stream>(new MemoryStream(csvBytes, writable: false)),
            new CsvSourceOptions()).To(_sink);
        _json = JsonPipelineDefinitionBuilder.FromJsonStream(
            Key, _ => ValueTask.FromResult<Stream>(new MemoryStream(jsonBytes, writable: false)),
            metadata, BenchmarkJsonContext.Default.ListJsonBenchmarkItem,
            new JsonFileSourceOptions { Format = JsonFileFormat.Ndjson }).To(_sink);
    }

    [Benchmark]
    public Task CsvToNdjson() => RunAsync(_csv);

    [Benchmark]
    public Task NdjsonToNdjson() => RunAsync(_json);

    [Benchmark]
    public async Task NdjsonSink()
    {
        var context = new PipelineActivationContext(Key, Guid.NewGuid());
        await using var sink = await _sink.Activator(context, CancellationToken.None);
        await sink.InitializeAsync();
        for (var index = 0; index < Rows; index++)
            await sink.WriteAsync(_envelope);
    }

    private static async Task RunAsync(PipelineDefinition<JsonBenchmarkItem, JsonBenchmarkItem> definition)
    {
        await using var run = await definition.StartAsync();
        await using var results = run.ReadResultsAsync().GetAsyncEnumerator();
        if (await results.MoveNextAsync())
            throw new InvalidOperationException($"Unexpected sink result {results.Current.Kind}.");

        await run.Completion;
        if (run.Metrics.ItemsProcessed != Rows)
            throw new InvalidOperationException("The benchmark did not process every input row.");
    }
}
