using BenchmarkDotNet.Attributes;
using SmartPipe.Extensions.Transforms;

namespace SmartPipe.Benchmarks;

/// <summary>Isolates collection and publication of read-only batches before pipeline admission.</summary>
[MemoryDiagnoser]
[BenchmarkCategory("Streaming")]
public class SourceBatchBenchmarks
{
    private const int Count = 16_387;
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private readonly IAsyncEnumerable<int> _input = Enumerable.Range(1, Count).ToAsyncEnumerable();

    [Params(1, 32, 512)]
    public int BatchSize { get; set; }

    [Benchmark]
    public Task<int> CountOnly() => ConsumeAsync(_input.BatchAsync(BatchSize));

    [Benchmark]
    public Task<int> CountAndTime() => ConsumeAsync(_input.BatchAsync(BatchSize, Interval));

    private async Task<int> ConsumeAsync(IAsyncEnumerable<IReadOnlyList<int>> input)
    {
        var count = 0;
        var batches = 0;
        await foreach (var group in input)
        {
            if (group.Count is 0 || group.Count > BatchSize ||
                group[0] != count + 1 || group[^1] != count + group.Count)
                throw new InvalidDataException("Invalid batch boundary.");
            count += group.Count;
            batches++;
        }

        if (count != Count || batches != (Count + BatchSize - 1) / BatchSize)
            throw new InvalidDataException("Missing batch or tail.");
        return count;
    }
}
