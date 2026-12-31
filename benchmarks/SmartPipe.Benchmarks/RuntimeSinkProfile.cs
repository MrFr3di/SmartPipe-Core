using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using SmartPipe.Core;

namespace SmartPipe.Benchmarks;

/// <summary>Measures delivery to a serialized sink. Instrumentation is separate from throughput runs.</summary>
internal static class RuntimeSinkProfile
{
    private const int Count = 10_000;
    private const int Repetitions = 7;

    public static async Task WriteAsync(string path)
    {
        var rows = new List<object>();
        foreach (var concurrency in new[] { 1, 4, 16 })
            foreach (var suspendWrite in new[] { false, true })
            {
                var workload = new Workload(concurrency, suspendWrite);
                for (var warmup = 0; warmup < 4; warmup++)
                    await workload.RunAsync(instrument: true).ConfigureAwait(false);
                await workload.RunAsync(instrument: false).ConfigureAwait(false);
                var baseline = GC.GetTotalMemory(forceFullCollection: true);
                var samples = new List<object>(Repetitions);
                for (var i = 0; i < Repetitions; i++)
                {
                    var before = GC.GetTotalAllocatedBytes(precise: true);
                    var start = Stopwatch.GetTimestamp();
                    await workload.RunAsync(instrument: false).ConfigureAwait(false);
                    var elapsed = Stopwatch.GetElapsedTime(start);
                    var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
                    await workload.RunAsync(instrument: true).ConfigureAwait(false);
                    samples.Add(new
                    {
                        itemsPerSecond = Count / elapsed.TotalSeconds,
                        bytesPerItem = allocated / (double)Count,
                        sourceToSinkUs = Percentiles(workload.Delivery),
                        transformToSinkUs = Percentiles(workload.Admission),
                    });
                }

                rows.Add(new
                {
                    concurrency,
                    suspendWrite,
                    retainedManagedBytesDelta = GC.GetTotalMemory(forceFullCollection: true) - baseline,
                    samples,
                });
            }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            framework = RuntimeInformation.FrameworkDescription,
            core = typeof(PipelineKey).Assembly.GetName().Version?.ToString(),
            processors = Environment.ProcessorCount,
            count = Count,
            repetitions = Repetitions,
            rows,
        }, new JsonSerializerOptions { WriteIndented = true })).ConfigureAwait(false);
    }

    private static object Percentiles(long[] durations)
    {
        Array.Sort(durations);
        if (durations[0] < 0)
            throw new InvalidOperationException("Missing or negative latency sample.");
        return new
        {
            p95 = durations[Count * 95 / 100 - 1] * (1_000_000d / Stopwatch.Frequency),
            p99 = durations[Count * 99 / 100 - 1] * (1_000_000d / Stopwatch.Frequency),
        };
    }

    private sealed class Workload
    {
        private readonly PipelineDefinition<int, int> _definition;
        private readonly bool _suspendWrite;
        private readonly bool[] _seen = new bool[Count];
        private bool _instrument;
        private int _writing;
        private int _written;

        public long[] Delivery { get; } = new long[Count];
        public long[] Admission { get; } = new long[Count];

        public Workload(int concurrency, bool suspendWrite)
        {
            _suspendWrite = suspendWrite;
            _definition = PipelineDefinitionBuilder.From(new PipelineKey("sink-profile"),
                    PipelineComponent.RuntimeOwned<IPipelineSource<int>>((_, _) =>
                        ValueTask.FromResult(PipelineSource.FromAsyncEnumerable(Items()))))
                .WithRuntimeOptions(new PipelineRuntimeOptions { MaxConcurrency = concurrency })
                .Transform(new PipelineStageKey("map"),
                    PipelineComponent.RuntimeOwned<IPipelineTransformer<int, int>>((_, _) =>
                        ValueTask.FromResult(PipelineTransformer.FromFunc<int, int>(Map))))
                .To(PipelineComponent.RuntimeOwned<IPipelineSink<int>>((_, _) =>
                    ValueTask.FromResult(PipelineSink.FromFunc<int>(WriteAsync))));
        }

        public async Task RunAsync(bool instrument)
        {
            _instrument = instrument;
            _written = 0;
            Array.Clear(_seen);
            await using var run = await _definition.StartAsync().ConfigureAwait(false);
            await foreach (var _ in run.Outputs.ReadAllAsync().ConfigureAwait(false))
                throw new InvalidOperationException("Unexpected result from sink-backed workload.");
            await run.Completion.ConfigureAwait(false);
            if (_written != Count || _writing != 0 || run.State != PipelineRunState.Completed
                || run.Metrics.ItemsProcessed != Count)
                throw new InvalidOperationException("Incomplete sink workload.");
        }

        private async IAsyncEnumerable<int> Items([EnumeratorCancellation] CancellationToken ct = default)
        {
            for (var item = 0; item < Count; item++)
            {
                ct.ThrowIfCancellationRequested();
                if (_instrument)
                    Delivery[item] = Stopwatch.GetTimestamp();
                yield return item;
            }
            await Task.CompletedTask.ConfigureAwait(false);
        }

        private ValueTask<int> Map(int item, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (_instrument)
                Admission[item] = Stopwatch.GetTimestamp();
            return ValueTask.FromResult(item);
        }

        private async ValueTask WriteAsync(int item, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (_instrument)
            {
                var now = Stopwatch.GetTimestamp();
                Delivery[item] = now - Delivery[item];
                Admission[item] = now - Admission[item];
            }

            if (Interlocked.Exchange(ref _writing, 1) != 0 || _seen[item])
                throw new InvalidOperationException("Concurrent or duplicate sink write.");
            _seen[item] = true;
            if (_suspendWrite)
                await Task.Yield();
            _written++;
            Volatile.Write(ref _writing, 0);
        }
    }
}
