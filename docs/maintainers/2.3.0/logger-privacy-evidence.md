# S01 LoggerSink payload privacy evidence

The one-argument `LoggerSink<T>` constructor now uses the same payload policy
as default `LoggerSinkOptions<T>`. It emits event 1000 with a trace identifier
and no payload fields. The old enum value `2` is rejected at construction.

The candidate test assertions failed three times against the original code.
They cover the default event, the OpenTelemetry export and the old enum value.
All 17 test cases passed after the change, including the structured state,
caller scope capture, formatter bounds, disabled log level and exception path.

BenchmarkDotNet 0.15.8 measured both versions on Debian 13 with .NET SDK
10.0.404 and .NET 10.0.15. The same benchmark code used a no-op logger, one
launch, three warmup iterations and five measurements targeting 200 ms.

| Path | Information | Managed bytes per write, before → after | Mean ns per write, before → after |
| --- | --- | ---: | ---: |
| One-argument constructor | Disabled | 88 → 0 | 34.06 → 0.55 |
| One-argument constructor | Enabled | 88 → 0 | 34.66 → 7.91 |
| Explicit `None` | Disabled | 0 → 0 | 0.97 → 0.63 |
| Explicit `None` | Enabled | 0 → 0 | 8.29 → 8.15 |
| Explicit `Formatted` | Disabled | 0 → 0 | 0.98 → 0.55 |
| Explicit `Formatted` | Enabled | 0 → 0 | 12.36 → 11.68 |

These measurements cover sink-side writes with a no-op provider and a formatter
that returns a constant string. Provider and application formatter costs vary.

The first package comparison against published 2.2.0 reported one API break
for `LoggerSinkPayloadMode.UnsafeRaw` (`CP0002`). The project suppression
records only that baseline member comparison. The shipped Public API record
retains the original entry and the unshipped API record marks its removal.
Package Validation passed with that suppression against the published 2.2.1
comparator. The packed `logging-direct` consumer restored with NuGet Audit,
repeated locked restore, published for Linux NativeAOT and ran successfully.
