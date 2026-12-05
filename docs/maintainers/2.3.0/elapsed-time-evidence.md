# S07 elapsed time and constructor inventory

`DeduplicationFilter` now samples a monotonic timestamp for TTL cleanup and
insertion. An entry remains live at the exact TTL boundary. The next elapsed
tick allows cleanup. The 512-entry cleanup limit, ring capacity, counting Bloom
filter, and early eviction on capacity pressure still apply.

Baseline commit `2ee25a6` reproduced both wall-clock failures. A forward UTC
step expired a fresh entry, and a backward step kept the entry past its TTL.
The no-step case characterized the old inclusive boundary. The candidate runs
these three cases alongside the bounded cleanup, shared-bit, zero-key, and ring
eviction regressions. Time access stays inside the TTL path and adds no
per-item objects.

The public `CircuitBreaker` constructor with an optional `IClock` uses
`IClock.UtcNow.Ticks` for elapsed decisions when the caller provides a clock.
`TimeProviderClock` is also publicly constructible. Moving those consumers to
timestamp-based time without an adapter would change how their custom UTC
steps affect the breaker. The constructor tests exercise that compatibility
contract separately from the six `TimeProvider`-first overloads and the
options-based constructor. The legacy constructor family and the two public
clock types remain available in 2.3.0. New code can use
`CircuitBreaker(CircuitBreakerOptions, TimeProvider)` for elapsed-time control.
The pipeline clock compatibility types remain available independently.
