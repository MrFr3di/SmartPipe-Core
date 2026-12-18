# SP231-06 diagnostics and algorithm contracts

## Diagnostic boundaries

- HttpTracePrivacyTests sends an Authorization canary to an in-process
  handler that deliberately embeds it in a transport exception. The run
  exposes the original message to the caller. A listener scoped to the
  SmartPipe source and parent trace verifies the failed run and checks
  activity names, status descriptions, tags and events for the canary.
  Application logging, HTTP handler instrumentation and third-party
  exporters configured independently are outside this guarantee.
- SmartPipeTracingSdkIntegrationTests covers the actual in-memory SDK
  export for stage, source and cleanup failures, parent propagation
  and allowed tags. SmartPipeMetricsSdkIntegrationTests checks the
  instrument set and series count across runs sharing a stable pipeline
  ID. Keep IDs bounded. Never derive them from request or user IDs.
- LoggerSinkContractTests covers default payload omission, explicit
  formatting, trace correlation and the exported log record.
  DapperCommandSinkTests checks parameter omission on success and
  failure. Operation names remain application-supplied values.

## Algorithm review

| Component | Evidence and decision |
| --- | --- |
| HyperLogLog | Keep the precision-dependent asymptotic RSE. Compare overlapping, repeated inputs against one pass at precisions 4, 12 and 16. Verify that mutations after merge do not change the result. Document synchronization by the caller. |
| Cuckoo filter | Retain the CoNEXT 2014 citation and rollback implementation. Document the false-negative risk from removing an absent value with a matching fingerprint. |
| Deduplication | Keep the existing incremental TTL and approximate membership contract. |
| Reservoir sampling | ReservoirSamplerTests and PropertyBasedTests cover capacity and snapshots. They do not establish statistical uniformity. For item n beyond capacity k the replacement probability k/n times 1/k selects each slot with probability 1/n. Avoid a random pass threshold in CI. |
| Jump hash | JumpHashTests compares with the Lamping–Veach reference. Preserve existing mappings. |
| Exponential histogram | The advanced and final suites cover numeric boundaries. Clarify that atomic counter reads do not give a single snapshot during writes. |
| Object pool | Existing tests cover exhaustion, discard after reset failure, overflow and concurrent rentals. Document exclusive ownership and retained capacity. |

No algorithm, runtime logging policy or public signature change.
