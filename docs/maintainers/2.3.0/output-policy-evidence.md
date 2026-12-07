# S04 output policy evidence

Commit `bc88aa8` preserves the old Core characterization suite, including the
mixed configuration that passed validation and applied the explicit
`SuppressSuccessWhenSinkAttached` behavior. The migration table maps legacy
names and integers to their exact policy equivalents.

The candidate has one emission policy with six cases. The early kind gate and
typed result path agree for all 48 policy, sink and result combinations.
The tests also exercise sink write completion, bounded output, cancellation,
drain and filtered terminal results. All 1,560 Core tests passed in Release.

ApiCompat reported `CP0001` for the legacy enum and `CP0002` for each accessor
of the removed runtime option. The Core suppression file records those three
baseline comparisons. Public API records mark the removed enum, four members
and property accessors, and declare the two new policy members.
Package Validation passed against both 2.2.0 and the approved 2.2.1 baseline.
The packed candidate compiled and ran a consumer setting
`OutputPolicy = PipelineOutputPolicy.EmitFailuresOnlyWhenSinkAttached`. A
separate compiled 2.2.1 consumer using `OutputMode` ran against 2.2.1 and
reported the expected `MissingMethodException` for `set_OutputMode` when only
its Core assembly was replaced with the candidate.

## Runtime policy controls

BenchmarkDotNet 0.15.8 measured the same six `RuntimeIoPolicyControlBenchmarks`
cases on Debian 13 with SDK 10.0.404. Each run used one launch, three warmup
iterations and five measured iterations targeting 200 ms. Each case validates
the output, sink, metric and observer counts before it records a measurement.

| Case | Managed KB per item, before → after | Mean µs per item, before → after |
| --- | ---: | ---: |
| Emit all | 1.99 → 1.99 | 2.87 → 5.12 |
| Emit failures | 1.95 → 1.95 | 6.32 → 3.51 |
| Buffered reliable | 2.31 → 2.30 | 27.61 → 6.24 |
| Buffered best effort | 2.29 → 2.30 | 18.38 → 5.23 |
| Telemetry | 3.11 → 3.11 | 13.35 → 7.94 |
| Full lineage | 2.27 → 2.27 | 19.04 → 3.89 |

Run-to-run latency varies substantially in the shared environment. The
comparison supports the policy and allocation checks. Throughput needs a
controlled repeat before drawing a conclusion.

The hosted fixture checks a minimum of 49 cases for this class. It covers the
48 canonical combinations and one default result check after the compatibility
branch and its redundant cases are removed.
