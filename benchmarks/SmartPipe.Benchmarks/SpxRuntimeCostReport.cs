using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using SmartPipe.Core;

namespace SmartPipe.Benchmarks;

// Diagnostic attribution, not an additive model of the runtime and not a
// performance acceptance gate. Microprobes must complete on the calling thread.
internal static class SpxRuntimeCostReport
{
    private const int Operations = 10_000;
    private const int Repetitions = 3;
    private const int Warmups = 3;
    private const long ExpectedChecksum = (long)Operations * (Operations + 1) / 2;

    public static async Task WriteAsync(string path)
    {
        if (File.Exists(path))
            throw new InvalidOperationException("Cost report already exists.");

        var micro = new List<MicroRow>();
        var input = ProcessingEnvelope<int>.Create(0, "spx-cost", "run", 1);
        var stage = new TypedPipelineStage<int, int>(new IncrementTransformer(), 0);
        MeasureMicro("source-default", i =>
        {
            var envelope = ProcessingEnvelope<int>.Create(i);
            if (envelope.Payload != i || envelope.TraceId == 0 || envelope.RunId.Length != 32)
                throw new InvalidOperationException("Default source correlation mismatch.");
            return envelope.Payload + 1L;
        }, micro);
        MeasureMicro("source-explicit", i =>
        {
            var envelope = ProcessingEnvelope<int>.Create(i, "spx-cost", "run", (ulong)i + 1);
            if (envelope.Payload != i || envelope.TraceId != (ulong)i + 1 || envelope.RunId != "run")
                throw new InvalidOperationException("Explicit source correlation mismatch.");
            return envelope.Payload + 1L;
        }, micro);
        MeasureMicro("stage-lineage-off", i => ExecuteStage(stage, input, LineageMode.Off) + i, micro);
        MeasureMicro("stage-lineage-full", i => ExecuteStage(stage, input, LineageMode.Full) + i, micro);
        var metrics = new SmartPipeMetricsRecorder(SystemPipelineClock.Instance, "spx-cost");
        MeasureMicro("record-processed", i =>
        {
            metrics.RecordProcessed(1);
            return i + 1L;
        }, micro);
        if (metrics.ItemsProcessed != (Warmups + Repetitions) * Operations || metrics.AvgLatencyMs != 1)
            throw new InvalidOperationException("Metrics probe accounting mismatch.");

        var cohorts = new[]
        {
            new Cohort("seq1-explicit", 1, 1, true, false, 0, true),
            new Cohort("seq4-explicit", 4, 1, true, false, 0, true),
            new Cohort("seq16-explicit", 16, 1, true, false, 0, true),
            new Cohort("par1-explicit", 1, 4, true, false, 0, true),
            new Cohort("par4-explicit", 4, 4, true, false, 0, true),
            new Cohort("par1-async", 1, 4, true, true, 0, true),
            new Cohort("seq1-output", 1, 1, false, false, 0, true),
            new Cohort("seq1-observer", 1, 1, true, false, 1, true),
            new Cohort("seq1-default", 1, 1, true, false, 0, false),
        };
        var runtime = new List<RuntimeRow>();
        foreach (var cohort in cohorts)
        {
            var benchmark = new RuntimeIoAllocationBenchmarks
            {
                Stages = cohort.Stages,
                Concurrency = cohort.Concurrency,
                HasSink = cohort.HasSink,
                AsyncTransform = cohort.AsyncTransform,
                Observers = cohort.Observers,
                ExplicitCorrelation = cohort.ExplicitCorrelation,
            };
            for (var warmup = 0; warmup < Warmups; warmup++)
                ValidateIdentities(await benchmark.RunOnceAsync(instrument: true).ConfigureAwait(false));
        }

        // Alternate the order across rounds to reduce fixed-order bias.
        for (var repetition = 0; repetition < Repetitions; repetition++)
        {
            foreach (var cohort in repetition % 2 == 0 ? cohorts : cohorts.Reverse())
            {
                var benchmark = new RuntimeIoAllocationBenchmarks
                {
                    Stages = cohort.Stages,
                    Concurrency = cohort.Concurrency,
                    HasSink = cohort.HasSink,
                    AsyncTransform = cohort.AsyncTransform,
                    Observers = cohort.Observers,
                    ExplicitCorrelation = cohort.ExplicitCorrelation,
                };
                var before = GC.GetTotalAllocatedBytes(precise: true);
                var start = Stopwatch.GetTimestamp();
                var latencies = await benchmark.RunOnceAsync(instrument: true).ConfigureAwait(false);
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
                // All per-ID slots must be written, in addition to the existing
                // benchmark's count/checksum/terminal state and observer checks.
                ValidateIdentities(latencies);
                Array.Sort(latencies!);
                if (allocated < 0 || !double.IsFinite(elapsed) || elapsed <= 0)
                    throw new InvalidOperationException("Invalid runtime cost measurement.");
                runtime.Add(new RuntimeRow(cohort, repetition, Operations, allocated,
                    elapsed, latencies![(int)Math.Ceiling(Operations * 0.99) - 1]));
            }
        }

        if (micro.Count != 5 * Repetitions || runtime.Count != cohorts.Length * Repetitions)
            throw new InvalidOperationException("Incomplete runtime cost matrix.");
        var data = new
        {
            framework = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            processors = Environment.ProcessorCount,
            stopwatchFrequency = Stopwatch.Frequency,
            coreSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(ProcessingEnvelope<int>).Assembly.Location))).ToLowerInvariant(),
            benchmarkSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(SpxRuntimeCostReport).Assembly.Location))).ToLowerInvariant(),
            operations = Operations,
            repetitions = Repetitions,
            warmups = Warmups,
            measurement = "Micro: current-thread allocations and elapsed time, synchronous completion required. Runtime: process-wide allocations and elapsed time, including per-ID latency arrays, setup and disposal. Not additive or a performance acceptance.",
            micro,
            runtime,
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(data,
            new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase })).ConfigureAwait(false);

        foreach (var group in micro.GroupBy(x => x.Name))
            Console.WriteLine($"SPX-04A micro {group.Key}: median {Median(group.Select(x => (double)x.AllocatedBytes / Operations)):F2} B/op");
        foreach (var group in runtime.GroupBy(x => x.Cohort.Name))
            Console.WriteLine($"SPX-04A runtime {group.Key}: median {Median(group.Select(x => (double)x.AllocatedBytes / Operations)):F2} B/item, "
                + $"{Median(group.Select(x => Operations * 1000d / x.ElapsedMs)):F2} items/s, "
                + $"p99 {Median(group.Select(x => x.P99Microseconds)):F2} us");
        Console.WriteLine("Verified 15 synchronous microprobe rows and 27 runtime cost rows; diagnostic only.");
    }

    private static long ExecuteStage(TypedPipelineStage<int, int> stage, ProcessingEnvelope<int> input, LineageMode mode)
    {
        var pending = stage.ExecuteAsync(input, mode, SystemPipelineClock.Instance, CancellationToken.None);
        if (!pending.IsCompletedSuccessfully)
            throw new InvalidOperationException("Synchronous probe suspended or failed.");
        var result = pending.GetAwaiter().GetResult();
        if (!result.IsSuccess || result.Envelope is not ProcessingEnvelope<int> next ||
            next.Payload != 1 || next.PipelineId != input.PipelineId || next.RunId != input.RunId ||
            next.TraceId != input.TraceId || next.CreatedAtUtc != input.CreatedAtUtc ||
            !ReferenceEquals(next.Metadata, input.Metadata) || next.Attempt != 0 ||
            next.Lineage.Count != (mode == LineageMode.Off ? 0 : 1) ||
            input.Lineage.Count != 0)
            throw new InvalidOperationException("Stage probe output mismatch.");
        return next.Payload;
    }

    private static void MeasureMicro(string name, Func<int, long> operation, List<MicroRow> rows)
    {
        for (var repetition = -Warmups; repetition < Repetitions; repetition++)
        {
            long checksum = 0;
            var thread = Environment.CurrentManagedThreadId;
            var before = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            for (var i = 0; i < Operations; i++)
                checksum += operation(i);
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (thread != Environment.CurrentManagedThreadId || checksum != ExpectedChecksum ||
                allocated < 0 || !double.IsFinite(elapsed) || elapsed <= 0)
                throw new InvalidOperationException("Invalid synchronous microprobe.");
            if (repetition >= 0)
                rows.Add(new MicroRow(name, repetition, Operations, checksum, allocated, elapsed));
        }
    }

    private static void ValidateIdentities(double[]? latencies)
    {
        if (latencies is null || latencies.Length != Operations ||
            latencies.Any(value => !double.IsFinite(value) || value <= 0))
            throw new InvalidOperationException("Runtime benchmark missing per-ID latency evidence.");
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted[sorted.Length / 2];
    }

    private sealed record MicroRow(string Name, int Repetition, int Operations, long Checksum, long AllocatedBytes, double ElapsedMs);
    private sealed record Cohort(string Name, int Stages, int Concurrency, bool HasSink, bool AsyncTransform, int Observers, bool ExplicitCorrelation);
    private sealed record RuntimeRow(Cohort Cohort, int Repetition, int Operations, long AllocatedBytes, double ElapsedMs, double P99Microseconds);

    private sealed class IncrementTransformer : IPipelineTransformer<int, int>
    {
        public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask<StageResult<int>> TransformAsync(ProcessingEnvelope<int> envelope, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult(StageResult<int>.Success(envelope.Payload + 1));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
