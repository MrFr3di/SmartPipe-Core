using BenchmarkDotNet.Running;
using SmartPipe.Benchmarks;

if (args is ["--runtime-output-profile", var outputProfilePath])
{
    await RuntimeOutputProfile.WriteAsync(outputProfilePath);
    return;
}

if (args is ["--runtime-sink-profile", var sinkProfilePath])
{
    await RuntimeSinkProfile.WriteAsync(sinkProfilePath);
    return;
}

if (args is ["--circuit-qualification", var qualificationPath])
{
    CircuitQualificationReport.Write(qualificationPath);
    return;
}

if (args is ["--runtime-resilience-tail-review", var resilienceTailPath])
{
    await RuntimeResilienceControlBenchmarks.WriteDiagnosticsAsync(resilienceTailPath, warmupRuns: 100, repetitions: 9);
    return;
}

if (args is ["--runtime-io-tail-review", var tailReviewPath])
{
    await RuntimeIoTailReviewReport.WriteAsync(tailReviewPath);
    return;
}

if (args is ["--runtime-io-focused-latency", var focusedLatencyPath])
{
    await RuntimeIoFocusedLatencyReport.WriteAsync(focusedLatencyPath);
    return;
}

if (args is ["--circuit-sampling-latency", var samplingLatencyPath])
{
    await CircuitBreakerSamplingLatencyReport.WriteAsync(samplingLatencyPath);
    return;
}

if (args is ["--circuit-sampling-bucket-diagnostics", var bucketMemoryPath])
{
    await CircuitBreakerSamplingDiagnostics.WriteAsync(bucketMemoryPath, bucketed: true);
    return;
}

if (args is ["--circuit-sampling-bucket-latency", var bucketLatencyPath])
{
    await CircuitBreakerSamplingLatencyReport.WriteAsync(bucketLatencyPath, bucketed: true);
    return;
}

if (args is ["--circuit-window-prototype-memory", var prototypePath])
{
    await CircuitBreakerWindowPrototypeBenchmarks.WriteMemoryDiagnosticsAsync(prototypePath);
    return;
}

if (args is ["--runtime-policy-controls"])
{
    foreach (var scenario in Enum.GetValues<RuntimeIoPolicyControl>())
        await new RuntimeIoPolicyControlBenchmarks { Scenario = scenario }.ProcessMixedItems();
    Console.WriteLine("Verified all six mixed policy, observer, telemetry and lineage controls.");
    return;
}

if (args is ["--runtime-resilience-diagnostics", var resiliencePath])
{
    await SmartPipe.Benchmarks.RuntimeResilienceControlBenchmarks.WriteDiagnosticsAsync(resiliencePath);
    return;
}

if (args is ["--runtime-io-latency", var latencyPath])
{
    await RuntimeIoLatencyReport.WriteAsync(latencyPath);
    return;
}

if (args is ["--circuit-sampling-diagnostics", var diagnosticsPath])
{
    await CircuitBreakerSamplingDiagnostics.WriteAsync(diagnosticsPath);
    return;
}

BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
