using BenchmarkDotNet.Attributes;
using SmartPipe.Core;

namespace SmartPipe.Benchmarks;

[MemoryDiagnoser]
[BenchmarkCategory("Core")]
public class MetadataBagBenchmarks
{
    private readonly MetadataBag[] _bags = new MetadataBag[65];

    [GlobalSetup]
    public void Setup()
    {
        foreach (var size in new[] { 0, 1, 3, 8, 64 })
        {
            var items = new Dictionary<string, string>(size, StringComparer.Ordinal);
            for (var index = 0; index < size; index++)
                items.Add($"key-{index}", "value");

            _bags[size] = new MetadataBag(items);
        }
    }

    [Benchmark]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(3)]
    [Arguments(8)]
    [Arguments(64)]
    public MetadataBag SetNew(int size) => _bags[size].Set("new-key", "updated");

    [Benchmark]
    [Arguments(1)]
    [Arguments(3)]
    [Arguments(8)]
    [Arguments(64)]
    public MetadataBag SetExisting(int size) => _bags[size].Set("key-0", "updated");

    [Benchmark]
    [Arguments(1)]
    [Arguments(8)]
    [Arguments(64)]
    public IReadOnlyDictionary<string, string> SetAndRead(int size) =>
        _bags[size].Set("new-key", "updated").Items;
}
