using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using SmartPipe.Core;
using static SmartPipe.Benchmarks.CircuitBreakerSamplingBenchmarks;

namespace SmartPipe.Benchmarks;

internal static class CircuitQualificationReport
{
    private const int Window = 65_536;
    private const int Batch = 131_072;
    private const int Waves = 128;
    private const int Prefix = 32_768;

    internal static void Write(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var output = new StreamWriter(path);
        Console.WriteLine($"{RuntimeInformation.FrameworkDescription}, {RuntimeInformation.OSDescription}, " +
            $"{Environment.ProcessorCount} logical processors, stopwatch {Stopwatch.Frequency} Hz");
        output.WriteLine("mode,callers,phase,operations,ops_per_second,p50_ns,p99_ns,max_ns,process_contentions,storage_bytes,wave_p99_ns");
        foreach (var callers in new[] { 1, 2, 4, 8, 16, 32, 64 })
            foreach (var mode in Enum.GetValues<CircuitBreakerSamplingMode>())
                Measure(output, callers, mode);
    }

    private static void Measure(StreamWriter output, int callers, CircuitBreakerSamplingMode mode)
    {
        var clock = new SamplingTimeProvider();
        var breaker = new CircuitBreaker(new CircuitBreakerOptions
        {
            MinimumThroughput = int.MaxValue,
            SamplingDuration = TimeSpan.FromTicks(Window),
            SamplingMode = mode,
        }, clock);
        // Read storage outside timed operations. No hooks in the production hot path.
        var window = typeof(CircuitBreaker).GetField("_samplingWindow", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(breaker);
        var latencies = new long[Batch];
        var peaks = new long[Waves];
        int step = 16, count = Batch / callers, offset = 0;
        using var start = new Barrier(callers);
        using var workers = new ContentionWorkers(callers, worker =>
        {
            var first = offset + worker * count;
            start.SignalAndWait();
            for (var i = 0; i < count; i++)
            {
                if (step != 0) clock.Advance(step);
                var began = Stopwatch.GetTimestamp();
                Record(breaker, i + worker);
                latencies[first + i] = Stopwatch.GetTimestamp() - began;
            }
        });

        workers.Run();
        foreach (var (phase, ticks) in new[] { ("steady", 16), ("burst", 1), ("slow", 64) })
        {
            step = ticks;
            var contention = Monitor.LockContentionCount;
            var before = Stopwatch.GetTimestamp();
            workers.Run();
            Report(phase, Batch, Stopwatch.GetTimestamp() - before, Monitor.LockContentionCount - contention);
        }

        // Recreate each cliff independently. General request p99 hides infrequent expiry.
        step = 0;
        count = 1;
        foreach (var partial in new[] { false, true })
        {
            long elapsed = 0, contentions = 0;
            for (var wave = 0; wave < Waves; wave++)
            {
                PrepareWave(clock, breaker, partial);
                offset = wave * callers;
                var contention = Monitor.LockContentionCount;
                var before = Stopwatch.GetTimestamp();
                workers.Run();
                elapsed += Stopwatch.GetTimestamp() - before;
                contentions += Monitor.LockContentionCount - contention;
                peaks[wave] = latencies.AsSpan(offset, callers).MaxValueForWave();
                VerifyWave(breaker.GetCurrentFailureRatio(), callers, partial);
            }
            Report(partial ? "prefix" : "idle", callers * Waves, elapsed, contentions);
        }

        void Report(string phase, int operations, long elapsed, long contentions)
        {
            var bytes = window switch
            {
                ExactCircuitBreakerSamplingWindow exact => exact.RetainedStorageBytes,
                BucketedCircuitBreakerSamplingWindow buckets => buckets.RetainedStorageBytes,
                _ => throw new InvalidOperationException(),
            };
            Array.Sort(latencies, 0, operations);
            Array.Sort(peaks);
            static long Ns(long ticks) => (long)Math.Round(ticks * 1e9 / Stopwatch.Frequency);
            var rate = (long)(operations * (double)Stopwatch.Frequency / elapsed);
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{mode},{callers},{phase},{operations},{rate},{Ns(latencies[(operations - 1) / 2])},{Ns(latencies[(int)Math.Ceiling(operations * 0.99) - 1])},{Ns(latencies[operations - 1])},{contentions},{bytes},{Ns(peaks[(int)Math.Ceiling(Waves * 0.99) - 1])}"));
            output.Flush();
        }
    }

    private static void PrepareWave(SamplingTimeProvider clock, CircuitBreaker breaker, bool partial)
    {
        breaker.Reset();
        for (var i = 0; i < Prefix; i++)
        {
            clock.Advance(1);
            Record(breaker, i);
        }
        if (partial)
        {
            clock.Advance(Window / 2);
            for (var i = 0; i < 128; i++) Record(breaker, 1);
            clock.Advance(Window / 2 + Window / 64 + 1);
        }
        else
            clock.Advance(1000L * Window);
    }

    private static void VerifyWave(double actual, int callers, bool partial)
    {
        var expected = (double)((callers + 15) / 16) / (callers + (partial ? 128 : 0));
        // Allow one rounding step in either direction. A single wrong outcome
        // changes the ratio by much more, even in the largest wave.
        if (!double.IsFinite(actual) || actual < Math.BitDecrement(expected) || actual > Math.BitIncrement(expected))
            throw new InvalidOperationException("Unexpected retained outcomes after expiry.");
    }

    private static long MaxValueForWave(this Span<long> values)
    {
        long peak = 0;
        foreach (var value in values) peak = Math.Max(peak, value);
        return peak;
    }

    private static void Record(CircuitBreaker breaker, int sequence)
    {
        using var permit = breaker.AcquirePermit();
        if (!permit.IsAllowed) throw new InvalidOperationException("Unexpected rejection.");
        if (sequence % 16 == 0) permit.RecordFailure();
        else permit.RecordSuccess();
    }
}
