using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using System.Threading.Tasks.Dataflow;
using SmartPipe.Core;

namespace SmartPipe.Benchmarks;

// Diagnostic workload, not a BenchmarkDotNet timing gate. Also compiled unchanged
// against the published package in an isolated project.
internal static partial class SpxPracticalBaseline
{
    private const int Workers = 4;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(60);

    internal static async Task WriteAsync(string engine, string scenario, string mode, string path,
        PipelineRuntimeOptions? runtimeOptions = null, long? inputWeightLimit = null)
    {
        if (engine == "weighted")
        {
            if (runtimeOptions is null || inputWeightLimit is null
                || scenario is not ("payload128" or "clustered128" or "paged128") || mode == "cancel")
                throw new ArgumentException("Weighted diagnostic requires source-only configuration and a supported capacity-128 payload profile.");
        }
        else if (engine is not ("source" or "published" or "channels" or "dataflow")
            || runtimeOptions is not null || inputWeightLimit is not null)
        {
            throw new ArgumentException("Unknown engine or unexpected experimental options.", nameof(engine));
        }
        if (mode is not ("timing" or "memory" or "cancel"))
            throw new ArgumentException("Unknown mode.", nameof(mode));
        if ((engine is "channels" or "dataflow") && scenario is not ("cheap" or "payload16" or "payload128" or "io"))
            throw new ArgumentException("Additional qualification profiles require the SmartPipe source implementation.", nameof(scenario));
        var spec = scenario switch
        {
            "cheap" => new Spec(10_000, 128, false, false),
            "payload4" => new Spec(512, 4, true, false),
            "payload16" => new Spec(512, 16, true, false),
            "payload128" => new Spec(512, 128, true, false),
            "clustered4" => new Spec(512, 4, true, false, "clustered"),
            "clustered16" => new Spec(512, 16, true, false, "clustered"),
            "clustered128" => new Spec(512, 128, true, false, "clustered"),
            "paged4" => new Spec(512, 4, true, false, "paged", 40),
            "paged16" => new Spec(512, 16, true, false, "paged", 40),
            "paged128" => new Spec(512, 128, true, false, "paged", 40),
            "io" => new Spec(250, 128, false, true),
            _ => throw new ArgumentException("Unknown scenario.", nameof(scenario)),
        };

        object result;
        if (mode == "cancel")
        {
            if (engine is not ("source" or "published") || scenario != "io")
                throw new ArgumentException("Cancellation control requires SmartPipe and the I/O workload.");
            result = await CancellationControlAsync(spec).ConfigureAwait(false);
        }
        else
        {
            // Warmup and measurement share the process. Memory sampling is a separate
            // invocation and is never used for timing comparisons.
            if (mode == "timing")
                await MeasureAsync(engine, spec, sampleMemory: false, runtimeOptions, inputWeightLimit).ConfigureAwait(false);
            result = await MeasureAsync(engine, spec, sampleMemory: mode == "memory", runtimeOptions, inputWeightLimit).ConfigureAwait(false);
        }

        var assembly = typeof(PipelineRuntimeOptions).Assembly;
        var report = new
        {
            engine,
            scenario,
            mode,
            workers = Workers,
            spec,
            inputWeightLimit,
            framework = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            processors = Environment.ProcessorCount,
            serverGc = System.Runtime.GCSettings.IsServerGC,
            stopwatchFrequency = Stopwatch.Frequency,
            coreAssemblyVersion = assembly.GetName().Version?.ToString(),
            coreAssemblySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assembly.Location))),
            result,
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true })).ConfigureAwait(false);
    }

    private static async Task<object> MeasureAsync(string engine, Spec spec, bool sampleMemory,
        PipelineRuntimeOptions? runtimeOptions, long? inputWeightLimit)
    {
        using var ledger = new Ledger(spec);
        using var deadline = new CancellationTokenSource(Watchdog);
        using var process = Process.GetCurrentProcess();
        using var stopSampling = new CancellationTokenSource();
        var sampler = new MemorySampler();
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var cpuBefore = process.TotalProcessorTime;
        var start = Stopwatch.GetTimestamp();
        var sampling = sampleMemory ? sampler.RunAsync(stopSampling.Token) : Task.CompletedTask;
        try
        {
            if (engine == "channels")
                await ChannelsAsync(ledger, deadline.Token).ConfigureAwait(false);
            else if (engine == "dataflow")
                await DataflowAsync(ledger, deadline.Token).ConfigureAwait(false);
            else
                await SmartPipeAsync(ledger, deadline.Token, runtimeOptions).ConfigureAwait(false);
        }
        finally
        {
            await stopSampling.CancelAsync().ConfigureAwait(false);
            await sampling.ConfigureAwait(false);
        }
        var end = Stopwatch.GetTimestamp();
        var cpuMs = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds;
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        ledger.Verify();
        if (inputWeightLimit is { } limit && ledger.PeakOutstandingBytes > limit + (Workers + 1L) * 1_048_576)
            throw new InvalidOperationException("Weighted outstanding payload exceeded queue plus active and pending allowance.");
        var sorted = ledger.LatencyTicks.Order().ToArray();
        var elapsed = Stopwatch.GetElapsedTime(start, end).TotalSeconds;
        return new
        {
            offered = ledger.Offered,
            accepted = ledger.Accepted,
            completed = ledger.Completed,
            dropped = 0,
            failed = 0,
            attempts = ledger.Attempts.Sum(),
            attemptsById = ledger.Attempts,
            retries = ledger.Attempts.Sum() - spec.Count,
            peakActiveAttempts = ledger.PeakActive,
            peakConcurrentSinkWrites = ledger.PeakSinkWrites,
            peakOutstandingPayloadBytes = ledger.PeakOutstandingBytes,
            elapsedSeconds = elapsed,
            completedPerSecond = spec.Count / elapsed,
            p95Microseconds = ToMicroseconds(sorted[(int)Math.Ceiling(sorted.Length * 0.95) - 1]),
            p99Microseconds = ToMicroseconds(sorted[(int)Math.Ceiling(sorted.Length * 0.99) - 1]),
            latencyTicks = ledger.LatencyTicks,
            drainAfterSourceExhaustedMs = Stopwatch.GetElapsedTime(ledger.SourceExhausted, end).TotalMilliseconds,
            allocatedBytes = allocated,
            cpuMs,
            sampledManagedHeapBytes = sampleMemory ? (long?)sampler.PeakHeap : null,
            sampledWorkingSetBytes = sampleMemory ? (long?)sampler.PeakRss : null,
            memorySamples = sampler.Samples,
        };
    }

    private static double ToMicroseconds(long ticks) => ticks * (1_000_000d / Stopwatch.Frequency);

    private static async Task SmartPipeAsync(Ledger ledger, CancellationToken ct, PipelineRuntimeOptions? runtimeOptions)
    {
        await using var run = await StartSmartPipeAsync(ledger, cancellationControl: false, runtimeOptions).ConfigureAwait(false);
        await foreach (var output in run.Outputs.ReadAllAsync(ct).ConfigureAwait(false))
            throw new InvalidOperationException($"Unexpected output from sink-backed success workload: {output.Result.IsSuccess}.");
        await run.Completion.WaitAsync(ct).ConfigureAwait(false);
        var metrics = run.Metrics;
        if (run.State != PipelineRunState.Completed || metrics.ItemsProcessed != ledger.Spec.Count
            || metrics.ItemsFailed != 0 || metrics.ItemsDropped != 0 || metrics.OutputItemsDropped != 0
            || metrics.ItemsRetried != ledger.Attempts.Sum() - ledger.Spec.Count)
            throw new InvalidOperationException("SmartPipe terminal metrics mismatch.");
    }

    private static async Task<PipelineRun<Item>> StartSmartPipeAsync(Ledger ledger, bool cancellationControl,
        PipelineRuntimeOptions? runtimeOptions = null)
    {
        var definition = PipelineDefinitionBuilder.From(new PipelineKey("spx-baseline"),
            PipelineComponent.RuntimeOwned<IPipelineSource<Item>>((_, _) =>
                ValueTask.FromResult<IPipelineSource<Item>>(new Source(ledger))))
            .WithLineageMode(LineageMode.Off)
            .WithRuntimeOptions(runtimeOptions ?? new PipelineRuntimeOptions
            {
                MaxConcurrency = Workers,
                InputCapacity = ledger.Spec.Capacity,
                InputFullMode = BoundedChannelFullMode.Wait,
                OutputPolicy = PipelineOutputPolicy.SuppressSuccessWhenSinkAttached,
            })
            .Transform(new PipelineStageKey("work"),
                PipelineComponent.RuntimeOwned<IPipelineTransformer<Item, Item>>((_, _) =>
                    ValueTask.FromResult<IPipelineTransformer<Item, Item>>(new Transformer(ledger, cancellationControl))),
                new StageFailureOptions
                {
                    Retry = ledger.Spec.Io ? new RetryPolicy(1, RetryDelay) : null,
                })
            .To(PipelineComponent.RuntimeOwned<IPipelineSink<Item>>((_, _) =>
                ValueTask.FromResult<IPipelineSink<Item>>(new Sink(ledger))));
        return await definition.StartAsync().ConfigureAwait(false);
    }

    private static async Task<object> CancellationControlAsync(Spec spec)
    {
        using var ledger = new Ledger(spec);
        await using var run = await StartSmartPipeAsync(ledger, cancellationControl: true).ConfigureAwait(false);
        await ledger.AttemptEntered.Task.WaitAsync(Watchdog).ConfigureAwait(false);
        var started = Stopwatch.GetTimestamp();
        await run.CancelAsync().ConfigureAwait(false);
        try
        {
            await run.Completion.WaitAsync(Watchdog).ConfigureAwait(false);
            throw new InvalidOperationException("Cancellation unexpectedly completed normally.");
        }
        catch (OperationCanceledException) when (run.State == PipelineRunState.Cancelled)
        {
        }
        if (ledger.Active != 0 || ledger.Completed != 0 || ledger.PeakActive is < 1 or > Workers
            || run.Metrics.ItemsRetried != 0)
            throw new InvalidOperationException("Cooperative cancellation left active, committed, or retried work.");
        return new
        {
            state = run.State.ToString(),
            offered = ledger.Offered,
            accepted = ledger.Accepted,
            completed = ledger.Completed,
            attempts = ledger.Attempts.Sum(),
            activeAfterCompletion = ledger.Active,
            peakActiveAttempts = ledger.PeakActive,
            cancelToCompletionMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
        };
    }

    private static async Task ChannelsAsync(Ledger ledger, CancellationToken deadline)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline);
        var ct = stop.Token;
        var channel = Channel.CreateBounded<Item>(new BoundedChannelOptions(ledger.Spec.Capacity)
        {
            SingleWriter = true,
            SingleReader = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });

        async Task ConsumeAsync()
        {
            try
            {
                await foreach (var item in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                    await ExecuteDirectAsync(ledger, item, ct).ConfigureAwait(false);
            }
            catch
            {
                await stop.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }

        async Task ProduceAsync()
        {
            try
            {
                for (var i = 0; i < ledger.Spec.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    await channel.Writer.WriteAsync(ledger.Offer(i), ct).ConfigureAwait(false);
                    ledger.MarkAccepted();
                }
                ledger.MarkExhausted();
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        }

        var consumers = Enumerable.Range(0, Workers).Select(_ => Task.Run(ConsumeAsync)).ToArray();
        await Task.WhenAll(consumers.Append(ProduceAsync())).ConfigureAwait(false);
    }

    private static async Task DataflowAsync(Ledger ledger, CancellationToken ct)
    {
        // ActionBlock capacity includes executing messages. Match the upper bound
        // on accepted unfinished items, not the exact instantaneous queue depth.
        var block = new ActionBlock<Item>(item => ExecuteDirectAsync(ledger, item, ct).AsTask(),
            new ExecutionDataflowBlockOptions
            {
                MaxDegreeOfParallelism = Workers,
                BoundedCapacity = ledger.Spec.Capacity + Workers,
                EnsureOrdered = false,
                CancellationToken = ct,
            });
        try
        {
            for (var i = 0; i < ledger.Spec.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!await block.SendAsync(ledger.Offer(i), ct).ConfigureAwait(false))
                    throw new InvalidOperationException("Dataflow declined an item.");
                ledger.MarkAccepted();
            }
            ledger.MarkExhausted();
        }
        finally
        {
            block.Complete();
            await block.Completion.ConfigureAwait(false);
        }
    }

    private static async ValueTask ExecuteDirectAsync(Ledger ledger, Item item, CancellationToken ct)
    {
        var result = await ledger.AttemptAsync(item, cancellationControl: false, ct).ConfigureAwait(false);
        if (!result.IsSuccess && result.Error?.Type == ErrorType.Transient && ledger.Spec.Io)
        {
            await Task.Delay(RetryDelay, ct).ConfigureAwait(false);
            result = await ledger.AttemptAsync(item, cancellationControl: false, ct).ConfigureAwait(false);
        }
        if (!result.IsSuccess || result.Value is not { } value)
            throw new InvalidOperationException("Direct workload failed unexpectedly.");
        await ledger.CommitDirectAsync(value, ct).ConfigureAwait(false);
    }

    private sealed record Spec(int Count, int Capacity, bool Payload, bool Io,
        string Pattern = "regular", int PagePauseMs = 0)
    {
        // Regular and clustered have the same size histogram, but different order.
        // Paged models a small-item-dominated source with a fetch delay between pages.
        public int Size(int id)
        {
            if (!Payload)
                return 0;
            var large = Pattern switch
            {
                "regular" => id % 4 == 0,
                "clustered" => id % 128 < 32,
                "paged" => id % 32 < 2,
                _ => throw new InvalidOperationException("Unknown payload pattern."),
            };
            return large ? 1_048_576 : 1024;
        }
    }

    private sealed record Item(int Id, int Value, byte[] Payload);

    private sealed class Ledger(Spec spec) : IDisposable
    {
        private readonly SemaphoreSlim _directSinkGate = new(1, 1);
        private int _activeSinkWrites;
        private readonly long[] _starts = new long[spec.Count];
        private readonly int[] _seen = new int[spec.Count];
        private long _outstandingBytes;
        internal Spec Spec { get; } = spec;
        internal int Offered, Accepted, Completed, Active, PeakActive, PeakSinkWrites;
        internal long PeakOutstandingBytes, SourceExhausted;
        internal int[] Attempts { get; } = new int[spec.Count];
        internal long[] LatencyTicks { get; } = new long[spec.Count];
        internal TaskCompletionSource AttemptEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Item Offer(int id)
        {
            var bytes = Spec.Size(id) == 0 ? Array.Empty<byte>() : new byte[Spec.Size(id)];
            Array.Fill(bytes, (byte)(id % 251));
            var item = new Item(id, id, bytes);
            _starts[id] = Stopwatch.GetTimestamp();
            Interlocked.Increment(ref Offered);
            RaisePeak(ref PeakOutstandingBytes, Interlocked.Add(ref _outstandingBytes, bytes.Length));
            return item;
        }

        internal void MarkAccepted() => Interlocked.Increment(ref Accepted);

        internal void MarkExhausted() => SourceExhausted = Stopwatch.GetTimestamp();

        internal async ValueTask<StageResult<Item>> AttemptAsync(Item item, bool cancellationControl, CancellationToken ct)
        {
            var attempt = Interlocked.Increment(ref Attempts[item.Id]);
            var active = Interlocked.Increment(ref Active);
            RaisePeak(ref PeakActive, active);
            try
            {
                ct.ThrowIfCancellationRequested();
                if (cancellationControl)
                {
                    AttemptEntered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                }
                if (Spec.Io)
                    await Task.Delay(2, ct).ConfigureAwait(false);
                if (Spec.Io && item.Id % 5 == 0 && attempt == 1)
                    return StageResult<Item>.Failure(new SmartPipeError("Synthetic transient fault", ErrorType.Transient));
                return StageResult<Item>.Success(item with { Value = item.Value + 1 });
            }
            finally
            {
                Interlocked.Decrement(ref Active);
            }
        }

        // Match SmartPipe's existing SinkExecutor single-writer contract in
        // the minimal baselines. Do not remove the runtime's own sink gate.
        internal async ValueTask CommitDirectAsync(Item item, CancellationToken ct)
        {
            await _directSinkGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await CommitAsync(item, ct).ConfigureAwait(false);
            }
            finally
            {
                _directSinkGate.Release();
            }
        }

        internal async ValueTask CommitAsync(Item item, CancellationToken ct)
        {
            var active = Interlocked.Increment(ref _activeSinkWrites);
            RaisePeak(ref PeakSinkWrites, active);
            try
            {
                if (Spec.Payload)
                    await Task.Delay(2, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var id = item.Id;
                if ((uint)id >= (uint)Spec.Count || item.Value != id + 1 || item.Payload.Length != Spec.Size(id)
                    || (item.Payload.Length != 0 && (item.Payload[0] != (byte)(id % 251) || item.Payload[^1] != (byte)(id % 251)))
                    || Interlocked.Exchange(ref _seen[id], 1) != 0)
                    throw new InvalidOperationException("Incorrect or duplicate committed item.");
                LatencyTicks[id] = Stopwatch.GetTimestamp() - _starts[id];
                Interlocked.Increment(ref Completed);
                Interlocked.Add(ref _outstandingBytes, -item.Payload.Length);
            }
            finally
            {
                Interlocked.Decrement(ref _activeSinkWrites);
            }
        }

        public void Dispose() => _directSinkGate.Dispose();

        internal void Verify()
        {
            if (Offered != Spec.Count || Accepted != Spec.Count || Completed != Spec.Count || Active != 0
                || PeakActive > Workers || PeakSinkWrites != 1 || _activeSinkWrites != 0
                || _outstandingBytes != 0 || SourceExhausted == 0
                || PeakOutstandingBytes > (long)(Spec.Capacity + Workers + 1) * (Spec.Payload ? 1_048_576 : 0))
                throw new InvalidOperationException("Accounting or capacity invariant failed.");
            for (var i = 0; i < Spec.Count; i++)
                if (_seen[i] != 1 || Attempts[i] != (Spec.Io && i % 5 == 0 ? 2 : 1) || LatencyTicks[i] < 0)
                    throw new InvalidOperationException($"Per-item invariant failed: {i}.");
        }

        private static void RaisePeak(ref int peak, int value)
        {
            int old;
            do { old = Volatile.Read(ref peak); }
            while (value > old && Interlocked.CompareExchange(ref peak, value, old) != old);
        }

        private static void RaisePeak(ref long peak, long value)
        {
            long old;
            do { old = Volatile.Read(ref peak); }
            while (value > old && Interlocked.CompareExchange(ref peak, value, old) != old);
        }
    }

    private sealed class Source(Ledger ledger) : IPipelineSource<Item>
    {
        public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public async IAsyncEnumerable<ProcessingEnvelope<Item>> ReadEnvelopesAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            for (var i = 0; i < ledger.Spec.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (ledger.Spec.PagePauseMs > 0 && i > 0 && i % 32 == 0)
                    await Task.Delay(ledger.Spec.PagePauseMs, ct).ConfigureAwait(false);
                yield return ProcessingEnvelope<Item>.Create(ledger.Offer(i), "spx-baseline", "run", (ulong)i + 1);
                // The producer resumes only after the previous lossless write.
                ledger.MarkAccepted();
            }
            ledger.MarkExhausted();
            await Task.CompletedTask.ConfigureAwait(false);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Transformer(Ledger ledger, bool cancellationControl) : IPipelineTransformer<Item, Item>
    {
        public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask<StageResult<Item>> TransformAsync(ProcessingEnvelope<Item> envelope, CancellationToken ct = default)
            => ledger.AttemptAsync(envelope.Payload, cancellationControl, ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Sink(Ledger ledger) : IPipelineSink<Item>
    {
        public ValueTask InitializeAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask WriteAsync(ProcessingEnvelope<Item> envelope, CancellationToken ct = default)
            => ledger.CommitAsync(envelope.Payload, ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MemorySampler
    {
        internal long PeakHeap, PeakRss;
        internal int Samples;

        internal async Task RunAsync(CancellationToken ct)
        {
            using var process = Process.GetCurrentProcess();
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    process.Refresh();
                    PeakHeap = Math.Max(PeakHeap, GC.GetTotalMemory(forceFullCollection: false));
                    PeakRss = Math.Max(PeakRss, process.WorkingSet64);
                    Samples++;
                    await Task.Delay(10, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
        }
    }
}
