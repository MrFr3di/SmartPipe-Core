# S06 circuit breaker permit ownership

The baseline test commit `667490b` exposed duplicate half-open votes from a
copied permit, parallel duplicate votes, reports after disposal, conflicting
outcomes, and a late closed failure opening a newer half-open generation.
The result from a closed attempt still belongs to the sampling window, including
when it finishes after `Reset()`. Only an admitted probe can vote in half-open.

A half-open permit shares its terminal outcome and slot with its copies. The
lease uses atomic state changes to select one reporter and release each slot
once. The sampling lock covers both window updates and transitions. Clock
callbacks can reenter the breaker, so probe completion rechecks the snapshot
before publishing a transition. Reset and isolation use
the same transition lock. Closed admission keeps the existing value-type path
with no shared lease. Callers must report a closed permit's outcome once.

Both stage execution paths record the outcome before releasing the slot.
Outcome recording identifies the transition as opened, closed or unchanged, so the responsible
attempt emits the corresponding event after releasing the permit. The
runtime regression waits for the opening event before advancing simulated time
and verifies half-open recovery with and without attempt admission.

The suite covers exact and bucketed sampling, default and denied permits,
duplicate and conflicting results, old generations, reset, abandoned probes,
capacity, and concurrent outcome versus disposal. The closed-admission
regression measures zero managed bytes allocated on the current thread by the
warmed permit loop. No throughput improvement is claimed.

Package Validation ran with the published 2.2.1 baseline and with the current
repository baseline 2.2.0. The approved exceptions cover CP0001 for
`CircuitBreakerProbe` and CP0002 for `AllowRequest`, breaker-level
`RecordSuccess` and `RecordFailure`, and `TryAcquireHalfOpenProbe`. The
[compatibility matrix](../../reference/compatibility/2.2.1-to-2.3.0.md) maps
each removed API to the permit migration.
