# Configuration

This document lists the typed runtime configuration surface.

Default `OutputPolicy` is `SuppressSuccessWhenSinkAttached`.

The sink still writes successful items. With the default policy, failures,
filtered items and skipped items can fill the output channel. Read results
while the run is active or explicitly choose a [sink-only policy](recipes/bounded-output.md#sink-only-pipeline).

Use `EmitAll` only when the caller actively consumes `PipelineRun<T>.Outputs`.

## Validate a JSON section

Use [configuration.schema.json](reference/configuration.schema.json) with a
JSON Schema 2020-12 validator on the **value** of the `SmartPipe` section.
This example is the section itself.

```json
{
  "MaxConcurrency": 4,
  "InputFullMode": "Wait",
  "OutputCapacity": 64,
  "OutputPolicy": "EmitAll",
  "ObserverDispatch": { "Mode": "BufferedReliable", "FlushOnCompletion": true }
}
```

The 2.4.0 portable profile uses exact property names, named enums, numeric
limits and durations from zero up to but excluding one day in
`hh:mm:ss[.fffffff]` form. Omit optional budgets or admission controls to
leave them disabled. Supply `Clock` in code. The schema covers JSON field
shapes and selected cross-field rules. It cannot evaluate machine-specific
worker limits or compare a configured minimum to an effective maximum.

Use [strict binding](#runtime-option-migration) after applying environment
overrides and build the real pipeline. Check [the migration map](reference/migration-map.json)
before translating older options.

## Runtime Options

See [starting configurations and measurement](recipes/production.md#choose-a-starting-configuration)
for ordered, parallel and sink-only workloads.

`PipelineRuntimeOptions` controls runtime behavior:

| Option | Default | Notes |
|---|---|---|
| `MaxConcurrency` | `1` | Preferred typed-only concurrency setting. |
| `InputCapacity` | `1024` | Bounded input queue capacity. |
| `InputFullMode` | `Wait` | Input queue full-mode behavior. |
| `OutputCapacity` | `null` | Automatic bounded default when null. |
| `OutputFullMode` | `Wait` | Output queue full-mode behavior. |
| `OutputPolicy` | `SuppressSuccessWhenSinkAttached` | Typed output policy. |
| `ObserverDispatch` | `Inline` | Inline or bounded buffered observer dispatch. |
| `AdaptiveParallelism` | `disabled` | Opt-in adaptive admission control for parallel envelope processing; requires `InputFullMode = Wait`. |
| `Clock` | `SystemPipelineClock.Instance` | Timestamps, monotonic durations, and timeout budgets. `TimeProviderPipelineClock` also drives runtime retry delay and timeout waits through its provider. |

All runtime channels are bounded. `BoundedChannelFullMode.Wait` is the safe
default because it applies backpressure instead of dropping accepted work.
When lossy input, output, or observer full modes are configured, the runtime
records drop metrics and emits best-effort drop events.

## Adaptive Parallelism

Adaptive parallelism is disabled by default. Enable it with
`PipelineRuntimeOptions.AdaptiveParallelism.Enabled = true`.

Adaptive parallelism applies only when the effective `MaxConcurrency` is greater
than `1`, and it requires `InputFullMode = BoundedChannelFullMode.Wait` so input
backpressure remains lossless. Runtime `MaxConcurrency` remains the hard cap.
`AdaptiveParallelism.MaxConcurrency` is an additional adaptive cap, so the
effective adaptive maximum is:

```text
min(runtime effective MaxConcurrency, AdaptiveParallelism.MaxConcurrency)
```

Adaptive admission changes how many envelopes are admitted to processing at the
same time. The stage chain inside one envelope remains sequential. With parallel
processing, cross-envelope output order is still not guaranteed.

The controller reacts to per-envelope completion latency, interval failure
ratio, target latency, dead zone, adjustment cooldown, and configured min/max
concurrency bounds. `EvaluationInterval` controls how often completion samples
are evaluated. `AdjustmentCooldown` is the minimum elapsed time between
adaptive limit changes. The current
model is completion-based: the runtime records each envelope completion and
does not run a background sampling loop or periodic timer.
Retry attempts remain observable through retry metrics and events, but retry
counts are not adaptive admission signals.

When `EvaluationInterval` elapses, interval counters reset regardless of the
controller decision. If `AdjustmentCooldown` blocks an adjustment, samples from
that evaluation window are not carried into the next window.
`EvaluationInterval` values much smaller than `AdjustmentCooldown` can drop
several windows of latency or failure signal between concurrency changes.

| Option | Default | Notes |
|---|---:|---|
| `Enabled` | `false` | Enables adaptive admission. |
| `MinConcurrency` | `1` | Lower bound for adaptive admission limit. |
| `MaxConcurrency` | `Environment.ProcessorCount` | Adaptive upper bound, still capped by runtime `MaxConcurrency`. |
| `InitialConcurrency` | `1` | Initial adaptive admission limit. |
| `TargetLatency` | `100 ms` | Desired per-envelope processing latency. |
| `DeadZone` | `5 ms` | Latency band around target where no limit change is made. |
| `EvaluationInterval` | `1 second` | Completion-sample interval used for adaptive decisions. |
| `AdjustmentCooldown` | `1 second` | Minimum elapsed time between adaptive limit changes. |
| `MaxAdjustmentStep` | `1` | Maximum limit change per controller decision. |
| `FailurePressureThreshold` | `0.10` | Interval failure ratio threshold that prevents growth and reduces concurrency. |
| `MinimumFailureSamples` | `10` | Minimum processed samples before interval failure ratio can reduce concurrency. |
| `MinSmoothingFactor` | `0.2` | Lower bound for latency smoothing factor. |

```csharp
var options = new PipelineRuntimeOptions
{
    MaxConcurrency = 8,
    InputFullMode = BoundedChannelFullMode.Wait,
    AdaptiveParallelism = new AdaptiveParallelismOptions
    {
        Enabled = true,
        MinConcurrency = 1,
        MaxConcurrency = 8,
        InitialConcurrency = 2,
        TargetLatency = TimeSpan.FromMilliseconds(100),
        DeadZone = TimeSpan.FromMilliseconds(10),
        EvaluationInterval = TimeSpan.FromSeconds(1),
        AdjustmentCooldown = TimeSpan.FromSeconds(1),
        MaxAdjustmentStep = 1,
        FailurePressureThreshold = 0.10,
        MinimumFailureSamples = 10,
        MinSmoothingFactor = 0.2,
    },
};
```

## Output Policy

`PipelineOutputPolicy` values:

- `EmitAll`
- `EmitFailuresOnly`
- `SuppressSuccessWhenSinkAttached`
- `SuppressAllWhenSinkAttached`
- `EmitFailuresOnlyWhenSinkAttached`
- `SuppressAll`

The default `SuppressSuccessWhenSinkAttached` prevents sink-backed runs from
blocking on unconsumed success outputs. Set `EmitAll` explicitly when a
sink-backed run also needs a consumer for every successful output.

Output policy only controls `PipelineRun<T>.Outputs`. Sink writes, observers,
retry, circuit breaker, and dead-letter behavior are independent.

For sink-backed pipelines, success output is emitted only after the sink write
succeeds. If the sink throws, no success output is published for that item.

### Output policy and migration

| `OutputPolicy` | Without a sink | With a sink |
| --- | --- | --- |
| `EmitAll` (0) | All results | All results |
| `EmitFailuresOnly` (1) | Failures | Failures |
| `SuppressSuccessWhenSinkAttached` (2) | All results | Failures, filtered and skipped |
| `SuppressAllWhenSinkAttached` (3) | All results | No results |
| `EmitFailuresOnlyWhenSinkAttached` (4) | All results | Failures |
| `SuppressAll` (5) | No results | No results |

SmartPipe 2.3.0 removes `PipelineOutputMode` and `PipelineRuntimeOptions.OutputMode`.
Migrate initializers and configuration keys to `OutputPolicy` and translate the
previous enum names or numbers using this table.

| Former `OutputMode` | Equivalent `OutputPolicy` |
| --- | --- |
| `EmitAll` (0) | `EmitAll` (0) |
| `FailuresOnlyWhenSinkAttached` (1) | `EmitFailuresOnlyWhenSinkAttached` (4) |
| `SuppressWhenSinkAttached` (2) | `SuppressAllWhenSinkAttached` (3) |
| `SuppressAll` (3) | `SuppressAll` (5) |

When 2.2.x accepted a configuration containing both settings, `OutputPolicy`
controlled emission. Keep that value and remove the old `OutputMode` key to
preserve the effective behavior.

### Runtime option migration

| Former setting | SmartPipe 2.3.0 setting |
| --- | --- |
| `MaxDegreeOfParallelism` | `MaxConcurrency` |
| `AdaptiveParallelism.SampleInterval` | `AdaptiveParallelism.EvaluationInterval` |
| `AdaptiveParallelism.Cooldown` | `AdaptiveParallelism.AdjustmentCooldown` |
| `OrderingMode = Unordered` | Remove the key. |
| `OrderingMode = PreserveInputOrder` | Use `MaxConcurrency = 1` for sequential processing of items in the order the source supplies them. |

When migrating a configuration with both a former key and its replacement,
preserve the effective value. In 2.2.1, `MaxConcurrency = 1` with
`MaxDegreeOfParallelism = 4` used four workers. Set `MaxConcurrency = 4`
before deleting the old key. Two distinct non-default limits were invalid.

In applications that use `Microsoft.Extensions.Configuration`, strict binding detects retired
or misspelled keys in the SmartPipe section.

```csharp
var options = configuration.GetSection("SmartPipe")
    .Get<PipelineRuntimeOptions>(binding => binding.ErrorOnUnknownConfiguration = true)
    ?? new PipelineRuntimeOptions();
```

The same property names apply to JSON and environment variables. For example,
`SmartPipe__AdaptiveParallelism__AdjustmentCooldown=00:00:03` sets a three-second
adjustment cooldown when the application enables its environment provider.

With permissive binding, an ignored `OutputMode = SuppressAll` leaves the
default policy in effect. A run without a sink then emits every result and
can stall when its bounded output channel fills. Set `OutputPolicy = SuppressAll`
to keep output disabled.

## Stage Failure Options

`StageFailureOptions` is configured per transform stage:

| Option | Default |
|---|---|
| `Retry` | `null` |
| `Timeout` | `null` |
| `CircuitBreaker` | `null` |
| `OnPermanentFailure` | `EmitFailureResult` |
| `OnRetryExhausted` | `EmitFailureResult` |

`RetryPolicy` retries transient stage failures according to `MaxRetries` and
backoff settings. `OnRetry` runs after the retry delay and before the next
attempt starts; callback failures fault the run. `TimeoutPolicy` can set
per-attempt and whole-stage budgets. `CircuitBreakerPolicy` supports
threshold-compatible and failure-ratio modes.

Open-breaker rejection is terminal for the current item and is not retried back
into the open breaker.

`MaxHalfOpenRequests` is a concurrent half-open probe limit. Runtime half-open
probe slots are released when the probe attempt completes.

## Observers

`ObserverDispatchOptions.Inline` is the default. Buffered modes use bounded
channels and can fault, ignore, or remove observers according to
`ObserverFailureMode` and registration policy.

| Observer option | Default | Notes |
|---|---|---|
| `Mode` | `Inline` | `BufferedReliable` requires `FullMode = Wait` and `FlushOnCompletion = true`. |
| `FullMode` | `Wait` | Lossy drop modes are allowed only for `BufferedBestEffort` with `FlushOnCompletion = false`. |
| `FlushOnCompletion` | `true` | Completion flush is guaranteed only for non-lossy observer queues. |
| `BestEffortWriteTimeout` | `100 ms` | Maximum wait before `BufferedBestEffort` counts a `Wait`-mode observer event as dropped. |
| `EmitDroppedObserverEvents` | `true` | Tries to publish `ObserverEventDroppedEvent`; `smartpipe.observer.events.dropped` is the reliable pressure signal. |

## Health Checks

Runtime clock settings create run and activity timestamps. Health-check
`TimeProvider` settings define the instant used for policy evaluation, including
stale activity and initial activity grace decisions. Production hosts should
normally use system UTC for both clocks. Custom providers are intended for
deterministic tests and controlled hosts.

## Metrics

`SmartPipeMetricsRecorder` owns mutable metric state and
`SmartPipeMetricsSnapshot` is immutable. Use `CaptureSnapshot()` for reporting.
The runtime also publishes `Meter` instruments under `SmartPipe.Core`.

Drop observability uses `smartpipe.items.dropped`,
`smartpipe.output.items.dropped`, and `smartpipe.observer.events.dropped`.

## Hosted Service

`SmartPipeHostedServiceOptions` controls hosted lifecycle behavior:

| Option | Default | Notes |
|---|---|---|
| `FailureBehavior` | `StopApplication` | Requests host shutdown on pipeline fault. `Rethrow`, `MarkUnhealthyAndKeepHostAlive`, and `Ignore` are explicit alternatives. |
| `DrainTimeout` | `30 seconds` | Timeout passed to `PipelineRun<T>.DrainAsync` during `StopAsync`. |

If `StopApplication` is selected but no `IHostApplicationLifetime` is
available, the hosted service rethrows instead of silently completing.

## DI

`SmartPipe.Extensions` registers immutable definitions and per-run factories:

```csharp
services.AddSmartPipe<TInput, TOutput>(
    "pipeline-id",
    builder => builder
        .UseSource<TSource>()
        .UseStage<TStage>()
        .UseSink<TSink>());
```

`ISmartPipeFactory<TInput,TOutput>.Start()` creates a fresh DI scope and a
fresh runtime.
