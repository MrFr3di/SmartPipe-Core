# Streaming and runtime measurements for 2.4.0

The most repeatable change in Core was lower allocation. A sequential
10,000-item run saved about 640,000 bytes in the original comparison
and a further 640,000 in the single-entry comparison. Elapsed time and high-concurrency
sink latency varied substantially between runs. Keep the serialized sink
contract and measure queueing with the intended sink and worker count.

## Comparisons

The [assembly hashes](results/streaming-2.4.0/assemblies.csv) distinguish
the builds in each experiment. Each pair used the same workload source.

| Group | A | B |
|---|---|---|
| values | Core from [v2.3.1](https://github.com/MrFr3di/SmartPipe-Core/tree/8f38152c62ef4e489bc711775c1e32c7a116c843) | 2.4.0 metadata and lineage changes |
| pipelines, sink profile | Same 2.3.1 Core | 2.4.0 including success output and worker loop changes |
| batch | Initial 2.4.0 batch implementation | Dedicated count path and revised timed collection |
| stream | Initial 2.4.0 stream APIs | Bounded framing and reusable NDJSON writer buffers |
| replay | 2.4.0 before typed replay optimization | Deserialize the typed envelope from the UTF-8 frame |

The last three experiments compare development builds. They measure the
cost of the changes within 2.4.0. Stream measurements include the runtime
changes present in each build.

The Linux x64 guest ran Debian 13 on AMD EPYC 9V74 with a two-CPU quota,
.NET 10.0.16, SDK 10.0.405, concurrent workstation GC,
`DOTNET_PROCESSOR_COUNT=2` and `DOTNET_TieredCompilation=0`.
BenchmarkDotNet 0.15.8 ran in process with three warmups per case.
The [process medians](results/streaming-2.4.0/benchmarks.csv) record
the number of included iterations after outlier handling. The tables
use medians across launches. We alternated launch order, with three
launches per build and four for pipelines.

## Core

| Operation | A bytes | B bytes |
|---|---:|---:|
| Create envelope | 80 | 80 |
| Append one lineage entry | 120 | 88 |
| Append 16 entries | 904 | 808 |
| Replace one of eight metadata keys | 560 | 472 |
| Replace and read the view, eight keys | 560 | 512 |
| Sequential pipeline, 10,000 items | 4,981,326 | 4,341,272 |
| Four workers, 10,000 items | 13,600,923 | 12,176,426 |

The process medians showed a 9.5% increase in sequential time and a
40.4% decrease with four workers. To check for scheduling effects we
also ran [41 pairs per scenario](results/streaming-2.4.0/pipeline-pairs.csv)
in one process. Separate assembly load contexts held A and B. After
six warmup pairs, each side ran three calls per round, alternating
which side went first. Each row gives the elapsed time and total
allocated bytes per call. Ratios below use B time divided by A time
within each pair, with inclusive quartiles. A ratio below one favors B.

| Scenario | Median ratio | Middle 50% | Pairs faster in B |
|---|---:|---:|---:|
| Sequential | 0.954 | 0.823–1.025 | 27/41 |
| Successful stage | 0.949 | 0.771–1.099 | 25/41 |
| Four workers | 0.958 | 0.898–1.057 | 25/41 |
| Sixteen workers | 0.927 | 0.856–0.965 | 35/41 |
| Emit all with reader | 0.944 | 0.878–1.051 | 26/41 |
| Inline observer | 0.858 | 0.784–1.000 | 30/41 |

These paired timings do not support a general throughput claim.
Allocation per sequential run fell by 640,000 bytes in the paired
medians as well.

## Sink contention

The [sink profile](results/streaming-2.4.0/sink.csv) recorded 28 samples
per configuration per build across four processes. A separate instrumented
pass measured time from source emission to entry into the sink callback.
Each pass checked 10,000 unique serialized writes and completion. The
reported p99 is the median of per-pass percentiles.

| Workers | Write | A → B bytes/item | A → B source-to-sink p99, µs |
|---:|---|---:|---:|
| 1 | synchronous | 489.6 → 425.7 | 2.2 → 2.1 |
| 1 | yield once | 1,049.3 → 913.4 | 3.6 → 3.0 |
| 4 | synchronous | 1,437.6 → 1,294.0 | 23,086 → 10,593 |
| 4 | yield once | 1,718.4 → 1,579.6 | 20,937 → 10,724 |
| 16 | synchronous | 1,507.0 → 1,395.5 | 10,001 → 9,674 |
| 16 | yield once | 1,715.9 → 1,577.7 | 14,310 → 15,812 |

With 16 workers the yielding sink had a higher p99. Extra workers
can queue behind a serialized writer. Retained managed memory deltas
include the measurement objects and are recorded once per configuration.

A [second series](results/streaming-2.4.0/sink-recheck.csv) alternated
the order of ten process pairs. Each row holds medians of seven samples
per side. At 16 workers with a yielding sink, B had a lower source-to-sink
p99 in eight pairs (median B/A 0.867, middle 50% 0.733–0.947).
With synchronous writes the split was five of ten (median B/A 1.006).
The transform-to-sink p99 in that synchronous case increased from
136 to 155 µs across process medians. Absolute timings shifted substantially
between series. These results warrant measuring the deployed workload.

## Streaming

Each pipeline maps 1,024 rows from memory to `Stream.Null`. The replay
case reads 1,024 typed records from a warm local file and checks payload
and trace identity. The framing-only cases in the CSV measure approximately
256 KiB per invocation and exclude mapping. The batch source supplies
16,387 integers and verifies batch boundaries and the final tail.

| Operation | A → B median ms | A → B allocated bytes per invocation |
|---|---:|---:|
| CSV to NDJSON, 32-character payload | 7.20 → 4.59 | 1,362,707 → 756,484 |
| CSV to NDJSON, 1,024 characters | 76.92 → 13.56 | 9,911,436 → 4,825,535 |
| NDJSON to NDJSON, 32 characters | 4.65 → 3.91 | 1,057,167 → 590,911 |
| NDJSON to NDJSON, 1,024 characters | 22.40 → 5.24 | 8,586,367 → 3,643,154 |
| Typed dead-letter replay | 11.36 → 8.52 | 2,792,298 → 1,858,969 |
| Count only, one item per batch | 4.86 → 3.94 | 918,152 → 917,952 |
| Count only, 512 items | 0.88 → 1.00 | 71,902 → 71,609 |
| Count and time, 512 items | 2.72 → 2.61 | 136,060 → 71,816 |

Timed batches use a one-minute limit with immediate reads. This exercises
collection overhead. A slow external source or destination can dominate
end-to-end time. At 512 items the count-only path had a higher process
median and little change in allocation.

After adding a cancellation check before each count-only read, we ran
[61 alternating pairs](results/streaming-2.4.0/batch-pairs.csv) against the
original 2.4.0 implementation based on `Chunk`. Both implementations ran
in the same process on the same input. Each side ran three calls at batch
size one and eight calls otherwise, after three warmup pairs. Allocation
uses the current thread for this synchronously completing source. Median
B/A elapsed time for count-only batches of 1, 32 and 512 was 0.565,
0.972 and 1.016 respectively. At 512 items with the timer enabled, the
ratio was 1.010 and allocation fell from 135,952 to 71,744 bytes.

## Single entries and one-item batches

The follow-up comparison starts from [2.4.0 RC3](https://github.com/MrFr3di/SmartPipe-Core/tree/202e587af2ca0b327fcdb53637239d54de0ef5b7)
(A). B includes the application helpers through `2da1aeb`, a compact
first lineage entry and read-only single-item batches. Both builds use
the same benchmark sources, including the weighted batch cases. The
`compact` group in the assembly hashes identifies these binaries. These
are incremental savings relative to RC3.

| Operation | Median allocated bytes A → B | Median paired time B/A | Middle 50% |
|---|---:|---:|---:|
| Append one entry | 88 → 24 | 0.609 | 0.571–0.695 |
| Append two entries | 120 → 112 | 0.872 | 0.814–0.921 |
| Append four entries | 184 → 176 | 0.888 | 0.831–0.936 |
| Append 16 entries | 808 → 800 | 0.958 | 0.929–0.985 |
| Sequential pipeline, 10,000 items | 4,341,408 → 3,701,336 | 0.996 | 0.927–1.052 |
| Count limit 1 | 917,952 → 393,568 | 0.798 | 0.741–0.888 |
| Count limit 32 | 90,696 → 90,696 | 0.983 | 0.922–1.029 |
| Count limit 512 | 71,592 → 71,592 | 0.993 | 0.952–1.027 |
| Count limit 512, one item fills the size limit | 918,216 → 393,744 | 0.824 | 0.808–0.856 |

The [process medians](results/streaming-2.4.0/compact-profiles.csv) use
the same machine settings as above. Each build had three launches, with
seven measurement iterations targeting 190 ms per case. A ran before B.
Separate launches showed substantial variation, including a 20% higher
median time for the successful stage and a 13% increase with 16 workers.
In [41 interleaved pairs](results/streaming-2.4.0/compact-pairs.csv) their
median time ratios were 1.004 and 1.005 respectively. Use the allocation
results for sizing. Throughput needs measurement in the application.

Each pair used separate assembly load contexts after six warmup pairs,
alternating which build ran first. Lineage rows time 80,000 invocations
per side. The table divides those allocation counts by 80,000. Remaining
rows report per-call time and process-wide allocated bytes, averaged over
three calls for pipelines, four calls for single-item batches and eight
for larger batches. Each batch workload consumed 16,387 items and checked
boundaries and counts. A singleton avoids allocating a backing array.
When a second lineage entry is appended, the new view allocates a shared
array and the first view stays immutable.

## Blocked channel writes

`ChannelWriteBenchmarks` starts with a full capacity-one channel. One producer
queues 1, 4 or 16 writes before each drain. Each invocation verifies 1,024
blocked sends, the order of every value and the final item. Both paths use
a cancellable token. The benchmark leaves the token active so it measures
the cost of protecting a successful handoff. Separate regression tests
exercise cancellation.

| Pending sends | Framework ns/write | SmartPipe internal ns/write | Framework B/write | SmartPipe internal B/write |
|---:|---:|---:|---:|---:|
| 1 | 267.26 | 357.60 | 105.11 | 105.12 |
| 4 | 245.71 | 355.34 | 105.41 | 105.41 |
| 16 | 250.04 | 355.88 | 106.63 | 106.63 |

These are medians of [three in-process launches](results/streaming-2.4.0/channel-writes.csv)
on .NET 10.0.16 with the processor and GC settings above. Each launch used
three warmups and nine requested measurement iterations of 120 ms each.
The framework path starts a direct `WriteAsync`. The internal path forwards
cancellation after the write has registered, then releases the registration
when the write finishes. The guard added about 90–110 ns per blocked send
in this workload. Allocation stayed within 0.01 byte per write after warmup.
The measurements exclude ready writes, application-provided writers and
end-to-end processing time.

## Bounded output under pressure

The cancellation guard has a measurable cost when writers repeatedly block.
With four workers, capacity one and a synchronous handler, throughput fell
in all ten pairs. The median paired difference was −8.3%. Source-to-handler
p99 rose in nine pairs. Increasing capacity let the producer run further ahead
and could substantially increase queueing time. Size the queues against both
throughput and the application's delivery deadline.

[RC6](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/52483606713)
(`544ecfc`) and [RC7](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/52596774914)
(`b91282a`) used the same [profile](RuntimeOutputProfile.cs) compiled against
each run's Core and Transforms packages. Each launch used the CPU, SDK,
runtime and GC settings above with affinity to CPUs 0 and 1. Ten pairs
alternated which build ran first. Within a process the case order rotated
over two warmups and five measured rounds.

Each round ran two passes of 16,384 integers from a sequence factory through
a single `Select` and a sequential `ForEachAsync` handler. Both queues used
the listed capacity and Wait mode. A single worker bypassed the input queue.
A yield interval of 8 suspended the reader every eighth result. Zero kept
the handler synchronous. Every pass checked for missing, failed, dropped
and duplicate results.

The first pass measured elapsed time through cleanup and process-wide
managed allocations. The second timed each item from source yield and map
entry to handler entry using the nearest rank for each percentile. The
[process medians](results/streaming-2.4.0/output-pairs.csv) include source
p50, p95, p99, p99.9 and map p99. The table shows medians across launches.
The throughput ratio is the median of RC7 divided by RC6 **within each pair**.
A ratio below one means RC7 processed fewer items per second.

| Workers | Capacity | Yield every | RC6 items/s | RC7 items/s | Ratio | RC6 B/item | RC7 B/item | RC6 source p99 µs | RC7 source p99 µs |
|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 1 | 0 | 516,134 | 506,630 | 0.982 | 501.6 | 528.0 | 4.4 | 4.7 |
| 1 | 1 | 8 | 517,866 | 491,965 | 0.955 | 515.1 | 523.4 | 4.6 | 4.8 |
| 1 | 64 | 0 | 660,289 | 686,799 | 1.074 | 402.6 | 401.6 | 14.8 | 12.0 |
| 1 | 1024 | 0 | 596,059 | 591,950 | 0.966 | 421.5 | 422.0 | 847.9 | 708.4 |
| 4 | 1 | 0 | 364,836 | 335,936 | 0.917 | 862.5 | 908.5 | 15.5 | 21.1 |
| 4 | 1 | 8 | 356,566 | 337,857 | 0.956 | 899.7 | 951.0 | 18.7 | 21.1 |
| 4 | 64 | 0 | 896,792 | 862,937 | 0.957 | 400.5 | 405.6 | 145.5 | 149.3 |
| 4 | 1024 | 0 | 975,739 | 963,710 | 1.003 | 373.5 | 373.8 | 1,861.5 | 1,910.1 |
| 16 | 1 | 0 | 228,563 | 231,384 | 0.999 | 1,304.0 | 1,323.2 | 33.7 | 34.3 |
| 16 | 1 | 8 | 240,158 | 239,262 | 0.989 | 1,270.8 | 1,323.0 | 34.2 | 37.2 |
| 16 | 64 | 0 | 827,523 | 793,010 | 0.961 | 434.2 | 453.4 | 135.4 | 129.6 |
| 16 | 1024 | 0 | 979,780 | 937,648 | 0.980 | 378.3 | 380.1 | 1,920.5 | 1,891.4 |

For four workers and capacity one, the middle half of the synchronous
throughput ratios ranged from 0.907 to 0.953. At capacity 1,024 that range
was 0.983 to 1.043. These measurements cover a cheap map with a single
reader on two CPUs. They do not predict I/O latency or the cost of
application-supplied channel writers.

A separate eight-round experiment rotated four local builds. At four workers,
capacity one and a synchronous handler, replacing the producer's blocked write
with a `WaitToWriteAsync` loop yielded 0.836 of control throughput. Removing
the initial `TryWrite` from private sends yielded 0.933. Combining both yielded
0.813. Skipping the fast path helped at 16 workers with capacity one but
also reduced throughput at four workers with capacity 64. We kept the RC7
guard and the existing queue defaults.

## Integrated run

The packaged `postgresql-system-validation` consumer ran for five minutes
against PostgreSQL 17 with `2.4.0-dev.8`. All 1,451 rounds completed
the seven cases (W1–W6 with file and stream variants of W2), including
expected filtering, skips and retries. All 10,157 checks recorded zero
drops and recovered both pool slots. The [11 samples](results/streaming-2.4.0/soak.csv)
recorded 235 handles, zero pending thread-pool items and a final working
set of 151,695,360 bytes. The process reported 163 generation 2 collections.
This short run cannot establish a memory bound for a long-lived service.

The five-minute repeat with `2.4.0-dev.13` on PostgreSQL 18.6 added W3-csv,
which filters CSV rows before batching them for binary COPY. All 1,392
rounds matched the eight expected sets of counters. The 11,136 checks
recorded 2,881,440 inputs, 2,874,480 results, 4,176 filtered rows,
2,784 source skips and zero drops. The 4,176 retries in W4 and the
1,392 failures replayed in W6 are counted separately. Both pool slots
were available after each check. The [11 process samples](results/streaming-2.4.0/soak-pg18.csv)
show 235 handles and zero pending thread-pool items. The final working
set was 165,302,272 bytes. The workloads differed and shared the CPU
with other checks, so the round counts cannot establish a throughput change.

## Run the workloads

From the repository root, use a Release build and the same SDK and
environment on both sides. The commands below run the current sources.
For the values and pipelines groups use nine measurement iterations
with targets of 180 ms and 260 ms respectively.

```bash
dotnet build benchmarks/SmartPipe.Benchmarks -c Release
bench=benchmarks/SmartPipe.Benchmarks/bin/Release/net10.0/SmartPipe.Benchmarks.dll
export DOTNET_PROCESSOR_COUNT=2 DOTNET_TieredCompilation=0
dotnet "$bench" --filter '*ChannelWriteBenchmarks*' --inProcess \
  --warmupCount 3 --iterationCount 9 --iterationTime 120
dotnet "$bench" --filter '*Streaming*Benchmarks*' '*DeadLetterReplayBenchmarks*' '*SourceBatchBenchmarks*' \
  --inProcess --job short --warmupCount 3 --iterationCount 7 --iterationTime 250 --exporters json
dotnet "$bench" --filter '*EnvelopeAllocationBenchmarks.AppendLineage*' '*SourceBatchBenchmarks.*' \
  '*RuntimePipelineBenchmarks.TypedPipeline*' '*RuntimePipelineBenchmarks.StageExecutor_SuccessPath*' \
  '*RuntimePipelineBenchmarks.OutputPolicy_EmitAll_WithReader*' --inProcess --job short \
  --warmupCount 3 --iterationCount 7 --iterationTime 190 --exporters json
dotnet "$bench" --runtime-sink-profile artifacts/sink-profile.json
dotnet "$bench" --runtime-output-profile artifacts/output-profile.csv
```
