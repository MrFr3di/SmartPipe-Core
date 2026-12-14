using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

namespace SmartPipe.Benchmarks;

// Offline diagnostics only. TraceEvent is already locked as a transitive
// BenchmarkDotNet dependency. GC allocation ticks are interval-weighted samples,
// not a census of objects or a causal decomposition of GC allocated bytes.
internal static class SpxAllocationStacks
{
    private const string MarkerProvider = "SmartPipe-SPX-Profile";

    public static void Write(string tracePath, string reportPath)
    {
        if (File.Exists(reportPath))
            throw new IOException("Stack report already exists.");

        var traceHash = Hash(tracePath);
        var etlxPath = Path.Combine(Path.GetTempPath(), $"spx-{Guid.NewGuid():N}.etlx");
        try
        {
            TraceLog.CreateFromEventPipeDataFile(tracePath, etlxPath);
            using var log = new TraceLog(etlxPath);
            var markers = new List<(int Id, int Pid, double Time)>();
            foreach (var e in log.Events)
            {
                if (e.ProviderName == MarkerProvider && (int)e.ID is 1 or 2)
                    markers.Add(((int)e.ID, e.ProcessID, e.TimeStampRelativeMSec));
            }

            if (markers.Count != 2 || markers[0].Id != 1 || markers[1].Id != 2 ||
                markers[0].Pid <= 0 || markers[0].Pid != markers[1].Pid ||
                !double.IsFinite(markers[0].Time) || !double.IsFinite(markers[1].Time) ||
                markers[0].Time >= markers[1].Time)
                throw new InvalidDataException("Expected one ordered measurement marker pair from one process.");

            var start = markers[0].Time;
            var end = markers[1].Time;
            var pid = markers[0].Pid;
            var groups = new Dictionary<(string Type, string Stack), Bucket>();
            var before = 0;
            var after = 0;
            var foreign = 0;
            long totalWeight = 0;
            long missingStackWeight = 0;
            var ticks = 0;
            var missingStacks = 0;
            foreach (var e in log.Events)
            {
                if (e is not GCAllocationTickTraceData tick)
                    continue;
                if (tick.ProcessID != pid)
                {
                    foreign++;
                    continue;
                }
                if (tick.TimeStampRelativeMSec < start)
                {
                    before++;
                    continue;
                }
                if (tick.TimeStampRelativeMSec >= end)
                {
                    after++;
                    continue;
                }

                var weight = tick.Version >= 2 ? tick.AllocationAmount64 : tick.AllocationAmount;
                if (weight <= 0)
                    throw new InvalidDataException("Nonpositive allocation interval weight.");
                var frames = new List<string>();
                for (var stack = tick.CallStack(); stack is not null; stack = stack.Caller)
                {
                    if (frames.Count >= 4096)
                        throw new InvalidDataException("Unreasonable call stack depth.");
                    var name = stack.CodeAddress.FullMethodName;
                    frames.Add(string.IsNullOrWhiteSpace(name) ? "(unknown)" : name);
                }
                if (frames.Count == 0)
                {
                    missingStacks++;
                    missingStackWeight = checked(missingStackWeight + weight);
                }

                // Preserve the complete leaf-to-root stack and sampled object type.
                // The weight represents the interval, not bytes allocated by this type.
                var type = string.IsNullOrEmpty(tick.TypeName) ? "(unknown)" : tick.TypeName;
                var key = (type, JsonSerializer.Serialize(frames));
                if (!groups.TryGetValue(key, out var bucket))
                {
                    bucket = new Bucket(type, frames.ToArray());
                    groups.Add(key, bucket);
                }
                bucket.Ticks++;
                bucket.IntervalWeightBytes = checked(bucket.IntervalWeightBytes + weight);
                ticks++;
                totalWeight = checked(totalWeight + weight);
            }

            if (ticks == 0 || missingStacks == ticks || totalWeight == 0)
                throw new InvalidDataException("No usable measurement-window allocation stacks.");
            if (log.EventsLost != 0)
                throw new InvalidDataException($"TraceEvent reported {log.EventsLost} lost events.");
            if (Hash(tracePath) != traceHash)
                throw new InvalidDataException("Input trace changed during analysis.");

            var report = new
            {
                measurement = "Sampled GC allocation interval weights, not exact allocation bytes by type or stack",
                traceSha256 = traceHash,
                readerVersion = typeof(TraceLog).Assembly.GetName().Version?.ToString(),
                processId = pid,
                startMs = start,
                endMs = end,
                eventsLostReportedByReader = log.EventsLost,
                beforeTicks = before,
                afterTicks = after,
                foreignTicks = foreign,
                ticks,
                intervalWeightBytes = totalWeight,
                missingStacks,
                missingStackWeightBytes = missingStackWeight,
                groups = groups.Values.OrderByDescending(g => g.IntervalWeightBytes)
                    .ThenBy(g => g.Type, StringComparer.Ordinal)
                    .ThenBy(g => JsonSerializer.Serialize(g.Stack), StringComparer.Ordinal)
                    .Select(g => new { type = g.Type, stack = g.Stack, ticks = g.Ticks, intervalWeightBytes = g.IntervalWeightBytes }),
            };
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
            using var output = new FileStream(reportPath, FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(output, report, new JsonSerializerOptions { WriteIndented = true });
            Console.WriteLine($"Verified allocation window: {ticks} ticks, {groups.Count} distinct type/stack groups, {missingStacks} missing stacks.");
        }
        finally
        {
            File.Delete(etlxPath);
        }
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private sealed class Bucket(string type, string[] stack)
    {
        public string Type { get; } = type;
        public string[] Stack { get; } = stack;
        public int Ticks { get; set; }
        public long IntervalWeightBytes { get; set; }
    }
}
