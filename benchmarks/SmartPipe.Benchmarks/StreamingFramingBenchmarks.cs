using System.Text;
using BenchmarkDotNet.Attributes;
using SmartPipe.Extensions.Csv.Internal;
using SmartPipe.Shared.JsonFraming;

namespace SmartPipe.Benchmarks;

/// <summary>Frames about 256 KiB per invocation, excluding I/O, mapping and JSON deserialization.</summary>
[MemoryDiagnoser]
[BenchmarkCategory("Streaming")]
public class StreamingFramingBenchmarks
{
    private const int Limit = 128 * 1024;
    private byte[] _json = [];
    private string _csv = string.Empty;
    private int _count;
    private int _csvLength;
    private int _jsonLength;

    [Params(32, 1024, 65536)]
    public int PayloadLength { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _count = 256 * 1024 / PayloadLength;
        var payload = new string('x', PayloadLength);
        var csv = $"7,\"{payload}\r\n\"\"quoted\"\"\",9\r\n";
        var json = $"{{\"id\":7,\"text\":\"{payload}\"}}";
        _csvLength = csv.Length;
        _jsonLength = Encoding.UTF8.GetByteCount(json);
        _csv = string.Concat(Enumerable.Repeat(csv, _count));
        _json = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(json + "\r\n", _count)));
    }

    [Benchmark]
    public async Task<int> Csv()
    {
        using var input = new StringReader(_csv);
        var reader = new CsvLogicalRecordFramer(input, ',', '"', Limit, Limit, 3, default);
        var count = 0;
        while (await reader.ReadAsync() is { } row)
        {
            if (row.ColumnCount != 3 || row.Text.Length != _csvLength)
                throw new InvalidDataException("Incorrect CSV boundary.");
            count++;
        }

        return count == _count ? count : throw new InvalidDataException("Incorrect CSV count.");
    }

    [Benchmark]
    public async Task<int> Ndjson()
    {
        using var input = new MemoryStream(_json, writable: false);
        var count = 0;
        await foreach (var row in Utf8LineRecordReader.ReadAsync(input, Limit, default))
        {
            if (row.TooLarge || row.Bytes.Length != _jsonLength)
                throw new InvalidDataException("Incorrect NDJSON boundary.");
            count++;
        }

        return count == _count ? count : throw new InvalidDataException("Incorrect NDJSON count.");
    }
}
