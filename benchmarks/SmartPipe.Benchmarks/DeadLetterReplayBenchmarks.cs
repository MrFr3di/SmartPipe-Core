using System.Text.Json;
using System.Text.Json.Serialization;
using BenchmarkDotNet.Attributes;
using SmartPipe.Core;
using SmartPipe.Extensions;
using SmartPipe.Extensions.Selectors;

namespace SmartPipe.Benchmarks;

/// <summary>Reads a fixed, warm NDJSON file with source-generated envelope metadata.</summary>
[MemoryDiagnoser]
[BenchmarkCategory("Streaming")]
public class DeadLetterReplayBenchmarks
{
    private const int Rows = 1024;
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"smartpipe-replay-{Guid.NewGuid():N}.ndjson");
    private readonly DeadLetterSourceOptions _options = new() { Format = JsonFileFormat.Ndjson };

    [GlobalSetup]
    public void Setup()
    {
        using var output = File.Create(_path);
        for (var index = 1; index <= Rows; index++)
        {
            var envelope = new DeadLetterEnvelope<int>
            {
                SchemaVersion = 1,
                PipelineId = "import",
                RunId = "previous",
                TraceId = (ulong)index,
                StageId = "stage",
                StageName = "stage",
                OriginalPayload = index,
                Attempt = 1,
                Error = new SmartPipeError("rejected", ErrorType.Permanent),
                Metadata = MetadataBag.Empty,
                FailedAtUtc = DateTimeOffset.UnixEpoch,
            };
            JsonSerializer.Serialize(output, envelope, ReplayJsonContext.Default.DeadLetterEnvelopeInt32);
            output.WriteByte((byte)'\n');
        }
    }

    [GlobalCleanup]
    public void Cleanup() => File.Delete(_path);

    [Benchmark]
    public async Task<int> ReadTypedRecords()
    {
        await using var source = new DeadLetterSource<int>(_path,
            ReplayJsonContext.Default.DeadLetterEnvelopeInt32, _options);
        await source.InitializeAsync();
        var count = 0;
        await foreach (var item in source.ReadEnvelopesAsync())
        {
            count++;
            if (item.Payload != count || item.TraceId != (ulong)count)
                throw new InvalidDataException("Replay lost the original value or identity.");
        }
        return count == Rows ? count : throw new InvalidDataException("Incomplete replay.");
    }
}

[JsonSerializable(typeof(DeadLetterEnvelope<int>))]
internal sealed partial class ReplayJsonContext : JsonSerializerContext;
