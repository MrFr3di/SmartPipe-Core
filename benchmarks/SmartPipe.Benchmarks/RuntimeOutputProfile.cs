using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using SmartPipe.Core;
using SmartPipe.Extensions.Transforms;

namespace SmartPipe.Benchmarks;

/// <summary>Measures a bounded pipeline through entry to its result handler.</summary>
internal static class RuntimeOutputProfile
{
    private const int Count = 16_384;
    private const int Warmups = 2;
    private const int Repetitions = 5;

    public static async Task WriteAsync(string path)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var core = typeof(PipelineKey).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        var rows = new List<string>
        {
            "core,runtime,workers,capacity,yieldEvery,round,items,elapsedMs,bytes,sourceP50Us,sourceP95Us,sourceP99Us,sourceP999Us,mapP99Us"
        };
        var cases = new List<Workload>();
        foreach (var workers in new[] { 1, 4, 16 })
        {
            foreach (var capacity in new[] { 1, 64, 1024 })
                cases.Add(new Workload(workers, capacity, yieldEvery: 0));
            cases.Add(new Workload(workers, capacity: 1, yieldEvery: 8));
        }

        for (var round = -Warmups; round < Repetitions; round++)
        {
            for (var i = 0; i < cases.Count; i++)
            {
                var test = cases[(i + round + Warmups) % cases.Count];
                var before = GC.GetTotalAllocatedBytes(precise: true);
                var start = Stopwatch.GetTimestamp();
                await test.RunAsync(instrument: false, deadline.Token).ConfigureAwait(false);
                var elapsed = Stopwatch.GetElapsedTime(start);
                var bytes = GC.GetTotalAllocatedBytes(precise: true) - before;

                // Collect a complete distribution without charging timestamps or sorting to throughput.
                await test.RunAsync(instrument: true, deadline.Token).ConfigureAwait(false);
                if (round < 0)
                    continue;

                Array.Sort(test.Delivery);
                Array.Sort(test.Output);
                rows.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{core},{Environment.Version},{test.Workers},{test.Capacity},{test.YieldEvery},{round},{Count},{elapsed.TotalMilliseconds:F4},{bytes}," +
                    $"{Us(test.Delivery, 500):F3},{Us(test.Delivery, 950):F3},{Us(test.Delivery, 990):F3},{Us(test.Delivery, 999):F3},{Us(test.Output, 990):F3}"));
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await File.WriteAllLinesAsync(path, rows, deadline.Token).ConfigureAwait(false);
    }

    private static double Us(long[] sorted, int perThousand) =>
        sorted[(sorted.Length * perThousand + 999) / 1000 - 1] * (1_000_000d / Stopwatch.Frequency);

    private sealed class Workload
    {
        private readonly PipelineDefinition<int, int> _definition;
        private readonly bool[] _seen = new bool[Count];
        private bool _instrument;
        private int _received;

        public int Workers { get; }
        public int Capacity { get; }
        public int YieldEvery { get; }
        public long[] Delivery { get; } = new long[Count];
        public long[] Output { get; } = new long[Count];

        public Workload(int workers, int capacity, int yieldEvery)
        {
            Workers = workers;
            Capacity = capacity;
            YieldEvery = yieldEvery;
            _definition = TransformPipeline.FromEnumerable(new("output-profile"), Items)
                .Select(new("map"), Map)
                .WithRuntimeOptions(new PipelineRuntimeOptions
                {
                    MaxConcurrency = workers,
                    InputCapacity = capacity,
                    OutputCapacity = capacity,
                })
                .Build();
        }

        public async Task RunAsync(bool instrument, CancellationToken token)
        {
            _instrument = instrument;
            _received = 0;
            Array.Clear(_seen);
            var metrics = await _definition.ForEachAsync(Receive, token).ConfigureAwait(false);
            if (_received != Count || metrics.ItemsProcessed != Count || metrics.ItemsFailed != 0
                || metrics.ItemsDropped != 0 || metrics.OutputItemsDropped != 0)
                throw new InvalidDataException("Incomplete bounded output workload.");
        }

        private IEnumerable<int> Items()
        {
            for (var item = 0; item < Count; item++)
            {
                if (_instrument)
                    Delivery[item] = Stopwatch.GetTimestamp();
                yield return item;
            }
        }

        private int Map(int item)
        {
            if (_instrument)
                Output[item] = Stopwatch.GetTimestamp();
            return item + 1;
        }

        private ValueTask Receive(PipelineResult<int> result, CancellationToken token)
        {
            var now = _instrument ? Stopwatch.GetTimestamp() : 0;
            var item = result.Value - 1;
            if (!result.IsSuccess || (uint)item >= Count || _seen[item])
                throw new InvalidDataException("Invalid or duplicate output.");
            _seen[item] = true;
            if (_instrument)
            {
                if (Delivery[item] > Output[item] || Output[item] > now)
                    throw new InvalidDataException("Inconsistent output timestamps.");
                Delivery[item] = now - Delivery[item];
                Output[item] = now - Output[item];
            }
            _received++;
            return YieldEvery != 0 && _received % YieldEvery == 0 ? SuspendAsync() : ValueTask.CompletedTask;
        }

        private static async ValueTask SuspendAsync() => await Task.Yield();
    }
}
