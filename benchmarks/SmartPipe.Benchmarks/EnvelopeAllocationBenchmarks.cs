using BenchmarkDotNet.Attributes;
using SmartPipe.Core;

namespace SmartPipe.Benchmarks;

/// <summary>Isolates immutable view allocation from stage clocks and per-item channel scheduling.</summary>
[MemoryDiagnoser]
[BenchmarkCategory("Core")]
public class EnvelopeAllocationBenchmarks
{
    private static readonly LineageEntry Entry = new("map", "map", "int", "int",
        DateTimeOffset.UnixEpoch, null, StageOutcome.Succeeded);

    [Benchmark]
    public ProcessingEnvelope<int> Envelope() => ProcessingEnvelope<int>.Create(1, "pipeline", "run", 1);

    [Benchmark]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(4)]
    [Arguments(16)]
    public IReadOnlyList<LineageEntry> AppendLineage(int stages)
    {
        IReadOnlyList<LineageEntry> trail = Array.Empty<LineageEntry>();
        for (var i = 0; i < stages; i++)
            trail = LineageTrail.Append(trail, Entry);
        return trail;
    }
}
