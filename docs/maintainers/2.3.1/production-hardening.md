# SmartPipe 2.3.1 production hardening

## Drain and shutdown

Four cases failed on integration commit
`66997752c66e0136dc5855ca1c251971e4d7ac38` with one and four workers.
A gated source threw its own timeout during activation or reading.
The pending structured drain threw during activation or reported a wait
deadline for an already faulted run. A separate assertion reproduced a
late abort overwriting the activation fault. The regression checks exception
identity for completion, both drain APIs and a subsequent zero-time drain.
Two further cases overlap abort and repeated disposal with pending drain.

The executor checks whether the exception came from the run task. Checking
only the terminal state could misclassify a real wait timeout if the run
faulted before the waiting continuation resumed. The activation path
publishes the startup failure before signaling failed attachment.

## Transport boundaries

The PostgreSQL consumer job enables `SMARTPIPE_TEST_COMMIT_DISCONNECT=1`
on its disposable loopback service. To reproduce locally use that setting
with the existing `postgresql-dapper-composition` consumer and a disposable
non-TLS service at 127.0.0.1. A test relay withholds the server response
through ReadyForQuery and closes the socket. An independent connection
checks durable rows and a non-transactional sequence counts attempts.

| Response withheld | Server state | Rows | Provider attempts |
| --- | --- | ---: | ---: |
| INSERT before COMMIT | In transaction | 0 | 1 |
| COMMIT | Idle | 1 | 1 |
| COPY in autocommit | Idle | 1 | 1 |

All three faulted without success output or automatic retry on PostgreSQL
18.6 with rc.9. Applications should reconcile by business key before
replaying a write when the acknowledgement is missing.

Eight Kestrel tests use one HTTP/1.1 connection or one HTTP/2 stream.
Cancellation and transport failure follow one complete record and part of
another. Two compressed bodies fit the wire budget but exceed the decoded
limit with automatic gzip or Brotli decompression. Each case then requires
a successful request through the same client. SDK tracing also checks that
replacing the provider leaves the disposed exporter's history unchanged.

## Thirty-minute run

The [samples](soak.csv) come from one Linux process using the packages from
[rc.9 validation](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/50456015955)
before the drain fixes. Run the built [system consumer](system-validation.md)
with `--soak-minutes 30` and the disposable PostgreSQL connection. Default
CI retains the short run. Each round executes W1 through W6.

All 88,038 workload records matched their expected counts over 14,673 rounds.
There were 30,241,053 inputs, 30,226,380 results, 14,673 filtered items,
44,019 retries, 14,673 expected W6 errors and zero drops. Both pool slots
were recoverable after every workload.

Across 61 snapshots, handles stayed at 233, active timers at two and queued
thread-pool work at zero. Threads ranged from 16 to 31. Comparing the first
ten periodic samples after startup with the last ten, median working set
went from 158,552,064 to 119,302,144 bytes and median GC heap less
fragmentation went from 4,393,272 to 3,031,012 bytes. Generation sizes
describe the last observed GC. These snapshots cannot exclude transient
peaks or slower leaks.

## Exact at 64 callers

[Paired observations](exact64.csv) compare the immutable 2.3.0 Core DLL
and a local Release build with the drain fixes. The same qualification
report and contention workers were compiled against 2.3.0 for both runs.
On Debian 13 with .NET 10.0.15, two logical processors and tiered compilation
disabled, nine pairs alternated order. Exclude the first pair because
repository checks overlapped it. Medians for pairs 2–9 follow.

| Measurement | 2.3.0 | Candidate |
| --- | ---: | ---: |
| Steady cycles/s | 4,155,834 | 4,978,123 |
| Burst cycles/s | 4,296,307 | 4,663,930 |
| Slow phase cycles/s | 4,826,496 | 4,670,339 |
| Idle wave p99 (µs) | 3,170 | 426 |
| Prefix wave p99 (µs) | 1,987 | 72 |
| Storage after idle (bytes) | 2,097,152 | 1,024 |

The expiry benefit repeated. Burst throughput varied in direction compared
with the [earlier measurements](circuit-qualification.md), and the slow
phase still merits monitoring. Keep the existing sampling implementation
and default. This oversubscribed host cannot predict throughput on 64 cores.
