# SP231-02 · CircuitBreaker qualification

## Findings

The permit API and Exact default remain unchanged. The
[runtime contract](../../runtime-contracts.md) defines admission, voting,
reset, isolation, expiry boundaries and the legacy UTC adapter.

- In both modes 32 concurrent contenders compete for four probes over 32
  rounds. Cancellation returns capacity without a vote. Recovery requires
  a majority. Late probes cannot affect the replacement generation. Late
  closed outcomes still count at registration, even across reset.
- [Qualification tests](../../../tests/SmartPipe.Core.Tests/Resilience/CircuitQualificationTests.cs)
  compare totals and failures after each of 40,000 deterministic operations.
  Exact filters a timestamped history. The separate Bucketed reference
  groups by exclusive bucket end for 2, 7, 64 and 4,096 buckets.
- Both read and write reproducers failed on the original Bucketed code.
  A clock callback reset the window at tick 5, but the interrupted operation
  anchored the new origin there. At tick 20 the sample at 6 disappeared
  prematurely. The new origin is 6 and the bucket ends at 11. The fix
  checks reset generation after clock callbacks, before publishing time.
- Exact previously made 50,000 elapsed comparisons to drop 49,999 samples
  from 65,536. The regression test allows 32 for this sorted prefix and
  four for full expiry. Cumulative failure counts preserve the fresh suffix.
  Regressing UTC timestamps fall back to FIFO traversal until empty.
  Two more tests caught a regression in the initial optimization. When a
  clock callback reads statistics and expires samples, the outer write
  must still count. Only reset invalidates that write.
  Both modes reuse the transition lock when already held.

## Local measurements

Each cell gives baseline → candidate, using the median of nine runs per
build. Rates are millions of permit cycles per second. Contention is the
process-wide lock contention count during steady load, including worker
coordination. Idle and prefix show p99 of the slowest call in each wave
in microseconds, so a single expensive cleanup is visible.

| Mode | Callers | Steady | Burst | Slow | Contention | Idle µs | Prefix µs |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Exact | 1 | 7.64 → 7.91 | 6.35 → 7.13 | 7.26 → 7.40 | 0 → 0 | 435.0 → 5.7 | 438.9 → 2.9 |
| Exact | 2 | 4.78 → 4.04 | 4.02 → 3.71 | 4.48 → 3.85 | 9 → 10 | 557.3 → 7.7 | 549.6 → 3.3 |
| Exact | 4 | 4.05 → 4.49 | 3.55 → 4.05 | 3.34 → 4.25 | 149 → 109 | 688.1 → 28.3 | 522.5 → 5.9 |
| Exact | 8 | 4.48 → 4.65 | 4.46 → 4.88 | 4.83 → 4.74 | 30 → 29 | 632.8 → 33.9 | 631.6 → 25.3 |
| Exact | 16 | 5.24 → 4.76 | 4.80 → 4.48 | 5.27 → 4.83 | 24 → 35 | 685.2 → 137.5 | 773.2 → 31.1 |
| Exact | 32 | 5.11 → 4.55 | 4.74 → 4.92 | 4.65 → 4.36 | 31 → 50 | 813.0 → 135.3 | 824.3 → 42.6 |
| Exact | 64 | 4.65 → 4.46 | 4.75 → 3.78 | 4.77 → 3.76 | 75 → 80 | 1167.0 → 249.8 | 1108.4 → 147.9 |
| Bucketed | 1 | 7.39 → 7.86 | 7.46 → 7.96 | 7.40 → 7.84 | 0 → 0 | 9.0 → 5.0 | 3.1 → 3.9 |
| Bucketed | 2 | 3.53 → 3.60 | 3.64 → 3.83 | 3.43 → 3.73 | 9 → 12 | 5.5 → 4.3 | 4.2 → 4.4 |
| Bucketed | 4 | 4.09 → 4.42 | 4.16 → 3.99 | 3.28 → 4.30 | 42 → 47 | 5.7 → 4.9 | 3.9 → 4.0 |
| Bucketed | 8 | 4.54 → 4.71 | 4.43 → 4.88 | 4.91 → 4.52 | 18 → 26 | 15.7 → 22.3 | 5.0 → 15.5 |
| Bucketed | 16 | 4.63 → 4.15 | 4.58 → 4.28 | 4.67 → 4.66 | 24 → 32 | 38.6 → 27.8 | 19.3 → 26.2 |
| Bucketed | 32 | 4.48 → 4.19 | 4.36 → 4.32 | 4.34 → 3.80 | 48 → 47 | 42.1 → 74.1 | 39.7 → 54.4 |
| Bucketed | 64 | 4.24 → 3.74 | 4.17 → 3.80 | 4.21 → 3.80 | 87 → 80 | 79.4 → 91.6 | 115.0 → 97.2 |

Exact reduced both expiry tails at every caller count. Throughput was mixed.
At two callers, Exact after slowdown fell from 4.91 to 3.46 million cycles/s
in the first three pairs. Including six additional pairs, the median fell
from 4.48 to 3.85 million cycles/s. At 64 callers both burst and slow rates
fell by about 21% in Exact. At four callers all three Exact rates increased.
Recheck on dedicated hardware for workloads sensitive to sustained throughput.
These short runs under a two-CPU quota cannot establish a production SLO.

The Exact array retained 2,097,152 bytes after burst and slowdown. After
full expiry and one new wave it retained 64–1,024 bytes instead of
2,097,152. Partial expiry preserves capacity. The candidate must regrow
after a full clear of more than 4,096 slots. Bucketed used 1,560 bytes
throughout. These are backing arrays only. In a separate forced-GC probe
with one million samples, the managed heap delta after expiry was
16,777,552 → 288 bytes for Exact. Heap deltas include object headers and
measurement noise. Idle time alone triggers no cleanup.

## Reproduction

[Raw CSV and JSON checksums](../../../benchmarks/SmartPipe.Benchmarks/results/sp231-02/SHA256SUMS)
cover 18 CSV files and four separate heap probes. Verify with
`sha256sum -c SHA256SUMS` in the results directory. The baseline
(`before02`) uses `4b7d6a5` with the same CircuitBreaker and window sources
as v2.3.0. Copy the candidate benchmark Program.cs and
CircuitQualificationReport.cs into that checkout for comparison.
Run each build separately, alternating baseline and candidate in order
B1, C1, C2, B2, B3, C3 and so on through pair 9. Use a fresh output name per run.

```bash
export DOTNET_PROCESSOR_COUNT=2 DOTNET_TieredCompilation=0
project=benchmarks/SmartPipe.Benchmarks
dotnet build "$project" -c Release
dll="$project/bin/Release/net10.0/SmartPipe.Benchmarks.dll"
dotnet "$dll" --circuit-qualification tuned02-1.csv
dotnet "$dll" --circuit-sampling-diagnostics tuned02-diagnostics.json
dotnet "$dll" --circuit-sampling-bucket-diagnostics tuned02-bucket-diagnostics.json
```

Measured on Debian 13, AMD EPYC 9V74, SDK 10.0.404, .NET 10.0.15,
two CPUs of quota. The [harness](../../../benchmarks/SmartPipe.Benchmarks/CircuitQualificationReport.cs)
uses one shared breaker with opening disabled by the minimum throughput,
one failure per 16 operations in rate phases and a 65,536-tick window.
Each warmed rate phase runs 131,072 operations. Synthetic time advances
16, 1 and 64 ticks per call in successive phases. Throughput includes
clock advancement and synchronization. Individual call latency covers
acquisition, outcome and disposal including lock waits and scheduling.

Each of 128 waves starts with 32,768 samples. Idle advances 1,000 windows.
Prefix advances half a window, adds 128 fresh successes and advances
another half plus one bucket width and one tick. Each caller then records
once. Setup and ratio assertions are outside timing. CSV p99 uses nearest
rank over calls. Wave p99 uses the 128 maxima and is zero for rate phases.

## Local verification

The Release build with warnings as errors passed. The focused set passed
132 tests. The full Linux run with PostgreSQL 18.6 passed 3,774 tests with
zero skips in 65 seconds. An earlier concurrent run was stopped after
SmartPipe.Extensions.Tests stalled while other checks were running. The
xUnit wait stack did not identify a specific test. The same assembly passed
in 5.5 seconds on the isolated rerun. The cause remains unresolved.
