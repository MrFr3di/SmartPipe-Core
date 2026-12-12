# S11B envelope correlation contract

The [runtime contract](../../runtime-contracts.md#envelope-and-execution-correlation)
describes the execution GUID, envelope correlation values, and W3C activity
identifier. The package source inventory gives these scopes and boundaries.

| Package or path | Scope in the current implementation | 2.3.0 decision |
| --- | --- | --- |
| Core default envelopes | One generated GUID string per record, a counter per closed payload type, system UTC creation time. Explicit envelopes can include zero and repeat any ID. | KEEP the factory and runtime override semantics. |
| Core enumerable adapter | The asynchronous adapter has a source-instance counter and accepts caller-supplied pipeline/run strings. The short factory overload uses `pipeline` and `run`. | KEEP the existing source contract. |
| Channels | Generic merge forwards items in each reader's order, preserving duplicate IDs. | KEEP grouping and replay policy with consumers. |
| HTTP and HTTP JSON | HTTP uses a per-enumeration trace counter and activation-derived pipeline/run values. The JSON codec reads or writes payloads. | Apply S11A to HTTP formatting only. |
| Dapper and EF Core | Modern query sources call the default factory with each payload. Legacy sources also use default envelope generation. | DEFER a run-scoped migration. Existing timestamps and IDs are visible to sinks and consumers. |
| PostgreSQL | COPY uses the default factory. LISTEN uses it both in the normal loop and while draining accepted notifications after a fault. A lost connection faults the run. | DEFER both migrations. Future coverage needs normal and fault-drain parity, and a fresh run after disconnect. |
| CSV and JSON files | CSV and all supported JSON framing paths use the default factory. Strict CSV activation currently discards the context parameter. | DEFER scope changes. A shared run string would change records visible to direct file readers and runtime consumers. |
| JSON dead-letter | Explicit records carry prior IDs and metadata. Compatibility replay generates fallback identifiers when the stored fields are absent. | KEEP replay behavior and persisted context. |
| Core deduplication | The filter tests the caller's `ulong` and uses bounded approximate membership. It has no awareness of runs or sources. | KEEP the key and scope choice with the caller. |
| Logging, OpenTelemetry, DI, Hosting, HealthChecks | Logging and tracing can consume item correlation. Runtime events and run management use execution identity. Metrics retain bounded dimensions. | KEEP the distinct identity fields. |
| Transforms, Mapster, Polly, DataAnnotations, Testing, facade | Stages process or observe envelopes supplied to them. Validation helper envelopes are local to the operation. The facade forwards types and retains legacy composition APIs. | KEEP these consumers independent of source generation. |

Core regression coverage distinguishes two closed generic counters, a wrap
through zero, explicit input values, concurrent executions, and the assigned
run IDs in observer events. Channel merge and JSON dead-letter tests intentionally
pass two items with the same full correlation tuple and verify delivery of
both. Existing retry and tracing tests cover propagation and the exported tags.

S11C would change observable per-item values because the affected sources
currently generate a separate run string for each item. There is no accepted
replacement identity for a merged or replayed item, and the allocation result
from HTTP does not measure the cost and effects of migrating those sources.
Defer the changes until a source-specific compatibility and performance case
supports the new semantics.
