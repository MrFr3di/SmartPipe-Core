using BenchmarkDotNet.Attributes;
using SmartPipe.Core;

namespace SmartPipe.Benchmarks;

[MemoryDiagnoser]
[BenchmarkCategory("Core")]
public class PermitAndDeduplicationBenchmarks
{
    private const int Items = 100_000;
    private const int Batch = 512;
    private readonly ManualTime _time = new();
    private CircuitBreaker _halfOpen = null!;
    private CircuitBreaker _closed = null!;
    private DeduplicationFilter _filter = null!;
    private ulong _next;

    [GlobalSetup]
    public void Setup()
    {
        _halfOpen = new CircuitBreaker(new CircuitBreakerOptions { MinimumThroughput = 1 }, _time);
        using var permit = _halfOpen.AcquirePermit();
        permit.RecordFailure();
        _time.Advance();
        using var probe = _halfOpen.AcquirePermit();
        if (!probe.IsAllowed || _halfOpen.State != CircuitState.HalfOpen)
            throw new InvalidOperationException("Expected a half-open breaker.");

        _closed = new CircuitBreaker(new CircuitBreakerOptions
        {
            SamplingMode = CircuitBreakerSamplingMode.Bucketed,
        }, _time);
        _filter = CreateTtlFilter();
    }

    [Benchmark]
    public bool AcquireAndReleaseProbe()
    {
        using var permit = _halfOpen.AcquirePermit();
        return permit.IsAllowed;
    }

    [Benchmark]
    public void ReportClosedSuccess()
    {
        using var permit = _closed.AcquirePermit();
        permit.RecordSuccess();
    }

    [Benchmark]
    public DeduplicationFilter CreateTtlFilter() => new(Items, 0.001, TimeSpan.FromSeconds(30), _time);

    [Benchmark(OperationsPerInvoke = Batch)]
    public void TtlRingRollover()
    {
        for (var i = 0; i < Batch; i++)
            _filter.ContainsAndAdd(++_next);
    }

    [Benchmark(OperationsPerInvoke = Batch)]
    public void TtlExpiryBurst()
    {
        _time.Advance();
        TtlRingRollover();
    }

    [Benchmark(OperationsPerInvoke = 4 * Batch)]
    public void TtlConcurrentWriters()
    {
        var start = _next;
        _next += 4 * Batch;
        Parallel.For(0, 4, worker =>
        {
            var id = start + (ulong)(worker * Batch);
            for (var i = 0; i < Batch; i++)
                _filter.ContainsAndAdd(++id);
        });
    }

    private sealed class ManualTime : TimeProvider
    {
        private long _seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => _seconds;
        public void Advance() => _seconds += 31;
    }
}
