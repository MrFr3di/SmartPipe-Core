# SmartPipe 2.3.0 public API removal ledger

The owner approved the one-time 2.3.0 versioning exception and the use of
published 2.2.1 packages as the compatibility comparator. The inventory below
matches the removals recorded by PublicApiAnalyzers. The compatibility matrix
records replacements and source, binary, configuration, and behavioral effects.
[Compatibility matrix](../../reference/compatibility/2.2.1-to-2.3.0.md)

## SmartPipe.Core

```text
SmartPipe.Core.AdaptiveParallelismOptions.Cooldown.get -> System.TimeSpan
SmartPipe.Core.AdaptiveParallelismOptions.Cooldown.init -> void
SmartPipe.Core.AdaptiveParallelismOptions.SampleInterval.get -> System.TimeSpan
SmartPipe.Core.AdaptiveParallelismOptions.SampleInterval.init -> void
SmartPipe.Core.CircuitBreaker.AllowRequest() -> bool
SmartPipe.Core.CircuitBreaker.RecordFailure() -> void
SmartPipe.Core.CircuitBreaker.RecordSuccess() -> void
SmartPipe.Core.CircuitBreaker.TryAcquireHalfOpenProbe(out SmartPipe.Core.CircuitBreakerProbe probe) -> bool
SmartPipe.Core.CircuitBreakerProbe
SmartPipe.Core.CircuitBreakerProbe.CircuitBreakerProbe() -> void
SmartPipe.Core.CircuitBreakerProbe.Dispose() -> void
SmartPipe.Core.PipelineOrderingMode
SmartPipe.Core.PipelineOrderingMode.PreserveInputOrder = 1 -> SmartPipe.Core.PipelineOrderingMode
SmartPipe.Core.PipelineOrderingMode.Unordered = 0 -> SmartPipe.Core.PipelineOrderingMode
SmartPipe.Core.PipelineOutputMode
SmartPipe.Core.PipelineOutputMode.EmitAll = 0 -> SmartPipe.Core.PipelineOutputMode
SmartPipe.Core.PipelineOutputMode.FailuresOnlyWhenSinkAttached = 1 -> SmartPipe.Core.PipelineOutputMode
SmartPipe.Core.PipelineOutputMode.SuppressAll = 3 -> SmartPipe.Core.PipelineOutputMode
SmartPipe.Core.PipelineOutputMode.SuppressWhenSinkAttached = 2 -> SmartPipe.Core.PipelineOutputMode
SmartPipe.Core.PipelineRuntimeOptions.MaxDegreeOfParallelism.get -> int
SmartPipe.Core.PipelineRuntimeOptions.MaxDegreeOfParallelism.init -> void
SmartPipe.Core.PipelineRuntimeOptions.OrderingMode.get -> SmartPipe.Core.PipelineOrderingMode
SmartPipe.Core.PipelineRuntimeOptions.OrderingMode.init -> void
SmartPipe.Core.PipelineRuntimeOptions.OutputMode.get -> SmartPipe.Core.PipelineOutputMode
SmartPipe.Core.PipelineRuntimeOptions.OutputMode.init -> void
SmartPipe.Core.SmartPipeMetrics.ExportPrometheus() -> string!
```

## SmartPipe.Extensions.Logging

```text
SmartPipe.Extensions.Sinks.LoggerSinkPayloadMode.UnsafeRaw = 2 -> SmartPipe.Extensions.Sinks.LoggerSinkPayloadMode
```

## Package Validation

CP0001 covers `CircuitBreakerProbe`, `PipelineOrderingMode`, and
`PipelineOutputMode`. CP0002 covers the removed accessors, circuit breaker
methods, `SmartPipeMetrics.ExportPrometheus`, and the numeric `UnsafeRaw`
enum entry. A deleted type's member signatures are listed above and reported
under the containing type in Package Validation. The project suppression files
name each accepted baseline diagnostic explicitly.

## Retained compatibility

The constructor and clock compatibility paths, metrics facade, 13 physical
facade identities and 23 type forwarders remain supported. The conditional
Dapper, EF Core, CSV, Mapster, and JSON entries stay available because the
replacement paths differ in connection ownership, tracking, format policy, or
mapping. The per-slice evidence records those differences. Core's legacy fluent
builder continues to use the canonical runtime.
