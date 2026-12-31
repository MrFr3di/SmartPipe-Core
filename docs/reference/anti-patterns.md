# Review generated SmartPipe code

Use this checklist when reviewing a patch or explaining a failing example.
Each row gives a way to expose the mistake.

## Data flow and lifetime

| Look for | What can go wrong | Repair and test |
| --- | --- | --- |
| `await run.Completion` before reading emitted results | A full Wait channel blocks the writer. | [Drain concurrently](../recipes/bounded-output.md) and try three inputs with capacity one. |
| Two loops over `Outputs` and `ReadResultsAsync()` | They read the same single-reader stream. | Use one consumer and explicitly distribute work. Count distinct trace IDs. |
| A sink without a reader | Default success suppression still allows failures, skipped and filtered items through. | [Choose a sink policy](../recipes/bounded-output.md#sink-only-pipeline) and feed more rejected items than the output capacity. |
| `CountAsync` followed by `ToListAsync` | Each helper starts a separate run. A single-use definition rejects reuse. A reusable one can repeat writes. | Count in the original loop or inspect final metrics. Assert the number of source opens. |
| Returning the same stream from every factory | The first run can close it or advance its cursor. | [Open per run](../recipes/native-streams.md#keep-an-application-owned-stream-open). Cancel and reopen, then check the first record. |
| Unbounded `Task.Run` or fire-and-forget work in a stage | The stage reports completion before work finishes and releases capacity early. | Await the actual operation and test shutdown with an active write. |

## Recovery and deployment

| Look for | What can go wrong | Repair and test |
| --- | --- | --- |
| Retrying an entire import on timeout | An earlier attempt may already have committed. Provider and stage retries can multiply. | Assign one retry owner. Simulate a lost acknowledgement and reconcile by a stable business key. |
| Treating `Completion` as proof that all inputs were saved | Filtering, skips, drops and handled failures are separate outcomes. | Compare input, output and committed counts using the [production checklist](../recipes/production.md). |
| Inferring packages from a namespace or copying a 2.4.0 example into 2.3.1 | A symbol can be forwarded, moved or absent. | [Resolve the owning package and version](api-selection.md#resolve-a-symbol-and-verify-its-version), then compile a minimal application. |
| Mapping retired option numbers directly to a new enum | Old `OutputMode = 3` suppressed every output. New `OutputPolicy = 3` only suppresses outputs with a sink. | Review the [migration table](../configuration.md#output-policy-and-migration). Test with and without a sink. |
| Enabling JSON reflection to silence a trimming warning | The deployed app may lack the metadata it needs. | Use generated `JsonTypeInfo` for the concrete shape. Test the [native path](../recipes/native-ui.md) with reflection disabled. |
| Logging complete errors or dead-letter records | Messages, payloads and metadata can contain secrets. | Export a safe code and correlation ID. Inject a sentinel value and check logs and traces for it. |

For a stalled or partially completed job, begin with the
[symptom guide](../recipes/troubleshooting.md). Do not replay a failed
job until you know which writes reached the destination.
