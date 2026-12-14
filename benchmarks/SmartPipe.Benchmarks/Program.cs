using BenchmarkDotNet.Running;
using SmartPipe.Benchmarks;

if (args is ["--spx-allocation-stacks", var tracePath, var stackReportPath])
{
    SpxAllocationStacks.Write(tracePath, stackReportPath);
    return;
}

if (args is ["--spx-runtime-profile", var profileCohort, var profileRepetitions, var profilePath])
{
    if (!int.TryParse(profileRepetitions, out var repetitions))
        throw new ArgumentException("Profile repetitions must be an integer.");
    await SpxRuntimeProfile.WriteAsync(profileCohort, repetitions, profilePath);
    return;
}

if (args is ["--spx-runtime-cost", var costPath])
{
    await SpxRuntimeCostReport.WriteAsync(costPath);
    return;
}

if (args is ["--spx-weighted-qualification", var qualificationScenario, var qualificationMode, var qualificationPath])
{
    await SpxPracticalBaseline.WriteWeightedQualificationAsync(qualificationScenario, qualificationMode, qualificationPath);
    return;
}

if (args is ["--spx-weighted-baseline", var weightedMode, var weightedPath])
{
    await SpxPracticalBaseline.WriteWeightedAsync(weightedMode, weightedPath);
    return;
}

if (args is ["--spx-baseline", var engine, var scenarioName, var measurementMode, var reportPath])
{
    await SpxPracticalBaseline.WriteAsync(engine, scenarioName, measurementMode, reportPath);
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

if (args.Length == 2 && args[0] == "--runtime-io-latency")
{
    await RuntimeIoLatencyReport.WriteAsync(args[1]);
    return;
}

if (args.Length == 2 && args[0] == "--circuit-sampling-diagnostics")
{
    await CircuitBreakerSamplingDiagnostics.WriteAsync(args[1]);
    return;
}

BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
