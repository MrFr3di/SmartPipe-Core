using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using SmartPipe.Core;

namespace SmartPipe.Benchmarks;

// Profile the existing cost cohorts, not a new executor. Traced timings are not
// performance evidence. Mark warmup/measurement boundaries for stack analysis.
internal static class SpxRuntimeProfile
{
    private const int Warmups = 3;

    public static async Task WriteAsync(string cohort, int repetitions, string path)
    {
        if (repetitions is < 1 or > 256)
            throw new ArgumentOutOfRangeException(nameof(repetitions));
        var concurrency = cohort switch
        {
            "seq1-explicit" => 1,
            "par1-explicit" => 4,
            _ => throw new ArgumentException("Unknown profile cohort.", nameof(cohort)),
        };
        if (File.Exists(path))
            throw new IOException("Profile report already exists.");

        var benchmark = new RuntimeIoAllocationBenchmarks
        {
            Stages = 1,
            Concurrency = concurrency,
            HasSink = true,
            AsyncTransform = false,
            Observers = 0,
            ExplicitCorrelation = true,
        };
        for (var index = 0; index < Warmups; index++)
            Validate(await benchmark.RunOnceAsync(instrument: true).ConfigureAwait(false));

        var started = Stopwatch.GetTimestamp();
        ProfileEvents.Log.MeasurementStarted();
        for (var index = 0; index < repetitions; index++)
            Validate(await benchmark.RunOnceAsync(instrument: true).ConfigureAwait(false));
        ProfileEvents.Log.MeasurementFinished();
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (!double.IsFinite(elapsed) || elapsed <= 0)
            throw new InvalidOperationException("Invalid elapsed diagnostic interval.");

        var report = new
        {
            cohort,
            concurrency,
            stages = 1,
            hasSink = true,
            asyncTransform = false,
            observers = 0,
            explicitCorrelation = true,
            warmups = Warmups,
            repetitions,
            itemsPerRun = RuntimeIoAllocationBenchmarks.ItemCount,
            verifiedItems = (long)repetitions * RuntimeIoAllocationBenchmarks.ItemCount,
            elapsedMs = elapsed,
            framework = RuntimeInformation.FrameworkDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            processors = Environment.ProcessorCount,
            coreSha256 = Hash(typeof(ProcessingEnvelope<int>).Assembly.Location),
            benchmarkSha256 = Hash(typeof(SpxRuntimeProfile).Assembly.Location),
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        await JsonSerializer.SerializeAsync(stream, report, new JsonSerializerOptions { WriteIndented = true })
            .ConfigureAwait(false);
    }

    private static void Validate(double[]? latencies)
    {
        // RunOnceAsync verifies counts, checksum and terminal state. The per-ID
        // slots also reject missing IDs; exact count plus coverage excludes duplicates.
        if (latencies is null || latencies.Length != RuntimeIoAllocationBenchmarks.ItemCount ||
            latencies.Any(value => !double.IsFinite(value) || value <= 0))
            throw new InvalidOperationException("Incomplete profile workload identities.");
    }

    private static string Hash(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    [EventSource(Name = "SmartPipe-SPX-Profile")]
    private sealed class ProfileEvents : EventSource
    {
        public static readonly ProfileEvents Log = new();

        [Event(1, Level = EventLevel.Informational)]
        public void MeasurementStarted() => WriteEvent(1);

        [Event(2, Level = EventLevel.Informational)]
        public void MeasurementFinished() => WriteEvent(2);
    }
}
