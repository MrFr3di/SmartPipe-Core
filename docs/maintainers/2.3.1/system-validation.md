# SP231-08 integrated system validation

The [packaged consumer](../../../tests/Consumers/Scenarios/postgresql-system-validation/Program.cs)
uses 12 direct SmartPipe packages, the existing PostgreSQL consumer
support and a fresh schema and temporary directory per process.
No runtime package depends on the test application or acquires new
dependencies. All six workloads run once in the PostgreSQL consumer
category. Additional rounds are opt-in.

| Workload | Assertions in one round |
| --- | --- |
| W1 · CPU | Four workers, eight input slots and four output slots. Match 2,048 unique squares to source metadata and require lineage. Ignore output order. |
| W2 · Streaming | Parse quoted Unicode and multiline CSV. Filter one invalid business ID. Read two JSON lines back and compare the complete payloads. Both queues have capacity one. |
| W3 · Database | Read five integers through Dapper, map and explicitly form batches of 2, 2 and 1 in application code. Verify PostgreSQL COPY acknowledgements and query all five keys on a separate connection. |
| W4 · HTTP | A controlled HTTP handler returns three NDJSON values. Polly retries the mapping step once per item. Require one HTTP request, six mapping attempts and three unique SQL inserts without conflict suppression. |
| W5 · Hosting | A scoped source emits one item and pauses. Check readiness before, during and after hosting. Require iterator exit before disposal, one processed item, one disposal and one exported run span. |
| W6 · Recovery | Send one permanent failure to a JSON Lines dead-letter stream. Close it and explicitly replay through a second definition. Require a single corrected result with the original trace ID and metadata. |

After each workload the application acquires both connections from a
two-slot pool at once and checks for distinct backend IDs. A five-second
deadline bounds each check. Successful runs drop the schema before
printing the consumer success marker.

## Reproduction

Build and pack the solution using the repository checks. Supply an
isolated PostgreSQL database through the existing
`SMARTPIPE_POSTGRES_CONNECTION_STRING` environment variable. Use a user
with schema creation rights. Set `PACKAGES` and `VERSION` to the matching
producer directory and package version. From the repository root run

```bash
SMARTPIPE_VALIDATION_REPETITIONS=100 dotnet run --project eng/SmartPipe.RepositoryChecks \
  -c Release --no-build -- run-consumers --set current \
  --scenario postgresql-system-validation \
  --package-directory "$PACKAGES" --package-version "$VERSION"
```

Look for lines starting with `SYSTEM` in the scenario's stdout log under
`artifacts/consumers/postgresql-system-validation/`. Each line contains
counts, pool recovery, process peak working set and managed heap size.
The unaccounted count is inputs minus results and filtered items.
A recovered W6 error also has a result. Retries are additional attempts.
The consumer reads GC.GetGCMemoryInfo without forcing collection.
The heap column subtracts fragmented bytes from heap size at the last
collection. Zero index means no sample. Repeated indices are the same
sample. A young-generation collection cannot determine the size of the
live set across all generations.

The process peak includes the runtime and preceding workloads. This short
run checks repeated cleanup and gross retention. It cannot rule out a
slow leak, establish remote request cancellation, or determine the outcome
of a lost database commit acknowledgement. See the [fault tests](streaming-integrity.md)
for cancellation, provider loss and transaction boundaries.

## Local evidence on 2026-12-19

SDK 10.0.404, Linux, PostgreSQL 18.6, disposable local packages
`2.3.1-rc.8`. The [600 observations](system-validation.csv) cover 100
rounds in a single process. Across the six workloads, 206,100 logical
inputs produced 206,000 results and 100 filtered records. All 300 Polly
retries preceded SQL writes. Each of the 100 deliberate permanent
errors produced one dead letter and one successful explicit replay.
No unaccounted items or pool acquisition failures occurred.

Peak observed working set was 120,238,080 bytes. The last collection
indices at the end of rounds 80, 90 and 100 were 19, 21 and 24. Heap
observations were 2,196,280, 2,232,992 and 2,466,640 bytes. Those three
collections covered generation zero. This increase merits observation
during longer runs. It cannot establish a leak.

An earlier diagnostic run at c472952 used forced collections. The
corresponding observations were 1,635,864, 1,631,576 and 1,631,816
bytes. The final consumer avoids forcing collections so the two series
must be evaluated independently.
