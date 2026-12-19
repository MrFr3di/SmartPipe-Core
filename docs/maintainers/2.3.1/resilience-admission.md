# SP231-03 · Resilience and admission

The [qualification suite](../../../tests/SmartPipe.Core.Tests/Engine/ResilienceAdmissionQualificationTests.cs)
runs the same 13 cases with Exact and Bucketed. It exercises the real
typed executor, Core retry, a run-local budget with zero refill, a single
timed slot and a stage breaker with one half-open slot. R08 also enables
adaptive admission. See the [runtime contracts](../../runtime-contracts.md)
and [SP231-02 sampling evidence](circuit-qualification.md).

| ID | Controlled interleaving | Required observation |
| --- | --- | --- |
| R01 | A second failure opens the breaker during reserved backoff. | One tick before recovery the retry is rejected and refunded. At the exact deadline the probe starts, spends one token and closes the breaker on success. |
| R02 | Hold the timed slot after the first failure. Cancel the caller once the retry is waiting. | The pending reservation returns. The holder keeps its slot. No retry callback, start, metric or extra breaker sample appears. |
| R03 | Prime an open breaker and time out its only half-open probe. Complete the detached body successfully later. | One reopen, no retry and no late success vote. The next generation admits exactly one probe and recovers. |
| R04 | Delay the first body beyond timeout and retry backoff. | Wait starts the retry only after late observation. Reject emits a permanent admission error and refunds the retry. Neither path samples the late result. |
| R05 | Allow three retries in policy but fund only one. Make the first two attempts fail with different errors. | One exhaustion event and one output carry the second error. The exhausted policy emits even though the permanent policy would skip. |
| R06 | Abort with two reservations sleeping in backoff. | Both tokens return. No retry starts after the clock advances. Completion records Aborted. |
| R07 | Fault a parallel source at the same barrier. | Both reservations return. The original source exception reaches completion and the run records Faulted. |
| R08 | Fill a bounded output channel before a two-attempt envelope can publish. | The timed slot is free and the adaptive lease remains held until publication or abort. A failed envelope reduces the limit from three to two. Abort leaves it at three. |

## Counting and ordering

The assertions compare transformer calls, stage starts, retry callbacks,
retry events and `ItemsRetried`. They inspect the raw window totals and
failure counts because a ratio cannot detect duplicated identical outcomes.
Every case checks the reservation count, reacquires exactly the unspent
budget and verifies timed capacity after cleanup. Private fields are read
only in test code. No runtime instrumentation is required.

R08 uses a second pair of cases with an evaluation interval longer than the
run. The interval stays empty while the write is pending, then contains
exactly one envelope. Recovery contributes zero failures and exhaustion
contributes one. Both cases have two breaker samples. The adaptive limit
test uses a latency target above the simulated duration to isolate failure
pressure.

The clock drives deadlines and delays. Timer registration and pending
channel writes are explicit barriers. Wall-clock timeouts only bound test
waits. Samples remain inside the five-minute history for these cases.
Exact and Bucketed have separate expiry models in SP231-02. This matrix
does not require equal ratios at an approximate window boundary.

## Reproduction

After a Release build with the repository SDK, run the focused set with

```bash
dotnet test --project tests/SmartPipe.Core.Tests -c Release --no-build -- \
  --filter-class 'SmartPipe.Core.Tests.Engine.ResilienceAdmissionQualificationTests' \
  --minimum-expected-tests 26
```

These cases qualify the listed interleavings. They do not measure throughput
or establish fairness under arbitrary scheduling.

## Local evidence

On Linux with SDK 10.0.404, three separate runs at each
`DOTNET_PROCESSOR_COUNT` setting of 2, 4 and 8 passed all 26 tests
(234 case executions, zero skips). These settings vary the runtime's
reported processor count within one environment.
The locked restore and Release build with warnings as errors succeeded.
The full solution passed 3,800 tests with no skips using PostgreSQL 18.6.
