# SP231-04 · Streaming and data integrity

Baseline `14f08ab` passed [CI](https://github.com/MrFr3di/SmartPipe-Core/actions/runs/49213999174).
This checkpoint extends C09–C11. The only production change is cancellation
between buffered JSON items. Package boundaries, channel policies, public API
and persisted formats stay unchanged.

## 04-A · Accounting

[StreamingAccountingTests](../../../tests/SmartPipe.Core.Tests/Engine/StreamingAccountingTests.cs)
assign unique trace IDs to 32 source items and hold two workers before
filling the eight-slot input. The output holds two results. Wait drains
concurrently. Each lossy mode finishes before the consumer reads.
DropWrite, DropOldest and DropNewest each lose 22 inputs and eight outputs.
The test compares sorted IDs including multiplicity at each boundary.

- Source IDs equal initial starts plus input drops.
- Initial starts equal delivered results plus output drops under EmitAll.
- Retry IDs correspond to transient failures and second invocations.
- Success IDs match sink starts, attempted writes and completed writes.
  A dropped output does not undo a write.
- Filtered items and permanent failures bypass the sink. Inline observer
  events and metrics are checked separately from logical results.

The existing Channels merge suite covers per-reader order, repeated
correlation, pending-write cancellation and concurrent input failures.
The unique IDs above are a fixture property, not a global trace constraint.

## 04-B and 04-E · JSON, CSV and HTTP

**FIX.** Cancellation between the first and second buffered items failed
on both public HTTP JSON readers, five file format cases and two dead-letter
array paths. A read already in memory can yield several items without
another cancellable I/O operation. The shared line reader now checks the
token on resumption. Array, batch and replay paths check before delivery.
The tests require the original cancellation token. Both existing framed
dead-letter paths also pass.

**TEST.** Seed 23104 generates 193 NDJSON records at 63, 64 and 65 bytes
with 1, 7 and 8,192 byte reads. Record size includes padding. Returned
bytes omit framing whitespace. The oracle compares decoded values with
the generated strings. Oversized records drain to the next boundary.
The CSV corpus contains 96 quoted rows at 255, 256 and 257 UTF-16 code
units including terminators, with 1, 7 and 255 character reads. The
unrestricted bridge must agree with direct CsvHelper parsing. A separate
bounded pass checks rejection and recovery. Both corpora include Unicode,
CRLF, LF and a final record without LF. CSV includes multiline fields
and doubled quotes.

Existing tests retain malformed-record policies, early disposal, CSV
partial-write rollback, cancellation during body reads and response
ownership. Polly composition counts sends across handler, decorator and
Core retries. A handler retry can reuse a request key. Applications remain
responsible for stable business keys across independently created requests.

## 04-C and 04-D · Database boundaries

**TEST.** The [packed Dapper scenario](../../../tests/Consumers/Scenarios/postgresql-dapper-composition/Program.cs)
uses a deferred unique constraint. Two inserts commit, two more succeed
before PostgreSQL rejects their commit, and a final batch must never run.
A nontransactional sequence counts four executions after disposal. The
application connection sees only the first two rows. The primary error
is SQLSTATE 23505 and only the committed batch emits success.

The [COPY test](../../../tests/SmartPipe.Extensions.PostgreSql.Tests/Integration/PostgreSqlBinaryCopySinkIntegrationTests.cs)
cancels a competing checkout from a single-slot pool and terminates only
the fixture's COPY backend after writing the last row, before completion.
A separate connection verifies the first batch survives. The writer is
called once per submitted row and the pool supports a fresh query.

The existing SQLite and PostgreSQL consumers cover streaming queries,
context creation and disposal per run and application-owned connections.
Existing COPY tests cover early break, cancellation and memory bounds.
Notification tests cover bursts, termination and disposal. A server
rejection and a pre-completion disconnect do not simulate loss of an
acknowledgement after a successful commit. An application must reconcile
an ambiguous outcome before retrying a non-idempotent write.
See the [subsequent disconnect tests](production-hardening.md) for controlled loss of the acknowledgement.

## Reproduction

Use the repository SDK, locked restore and Release build. Run the solution
with `SMARTPIPE_POSTGRES_CONNECTION_STRING` pointing to an isolated test
database. The PostgreSQL fixture needs permission to terminate its own
test sessions. Run the repository's `run-consumers` command with
`--set current --category postgresql` and the matching package directory
and version, as in the PostgreSQL workflow. The solution alone does not
exercise the packed Dapper scenario.

## Local evidence

SDK 10.0.404 on Linux, locked restore, Release build with warnings as errors,
PostgreSQL 18.6. All 3,822 solution tests passed without skips. The four
channel cases also passed five separate runs. Local verification version
`2.3.1-rc.4` passed package graph, metadata, ownership (157 types) and
version checks across 20 packages. The Dapper and EF Core packaged
composition scenarios both passed. This version string was used only
for local verification.
