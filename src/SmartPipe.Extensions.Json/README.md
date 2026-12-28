# SmartPipe.Extensions.Json

System.Text.Json-based sources, sinks, transforms, and dead-letter persistence
for SmartPipe.Core.

## Installation

```bash
dotnet package add SmartPipe.Extensions.Json
```

## Package graph

`SmartPipe.Extensions.Json` depends on `SmartPipe.Core` and
`Microsoft.Extensions.Logging.Abstractions`. It does not bring in Dapper,
Entity Framework Core, Mapster, CsvHelper, HTTP resilience, hosting,
health-check, or Newtonsoft.Json dependencies.

## Reading from a stream

Use an asynchronous factory for a file picker, archive entry or decompressor.
For example, given a selected MAUI file and generated JSON metadata:

```csharp
var definition = JsonPipelineDefinitionBuilder.FromJsonStream(
    new PipelineKey("orders"),
    async ct =>
    {
        ct.ThrowIfCancellationRequested();
        return await selectedFile.OpenReadAsync();
    },
    AppJsonContext.Default.Order,
    AppJsonContext.Default.ListOrder,
    new JsonFileSourceOptions { Format = JsonFileFormat.Ndjson }).Build();

await using var run = await definition.StartAsync(cancellationToken);
await foreach (var result in run.ReadResultsAsync())
    HandleResult(result);

await run.Completion;
```

Return a fresh readable stream positioned at the first byte on each call.
The source opens it lazily and disposes it when enumeration ends, including
on errors or cancellation. Keep any parent archive alive until then.
Choose `Ndjson`, `BatchJsonLines` or `Array` explicitly. These paths support
non-seekable input. File-based auto detection still requires seeking.
Record size, document size and invalid record policies match the corresponding
explicit file formats.

## Writing NDJSON to a stream

```csharp
var export = source.ToNdjsonStream(
    openOutputAsync, AppJsonContext.Default.Order);
```

Supply a `Func<CancellationToken, ValueTask<Stream>>` returning a new,
writable destination per run. The sink owns and closes it. It stages one
non-null value at a time, writes compact UTF-8 with a single LF terminator
and flushes each record. Custom converters must not emit literal line
breaks. The sink cannot undo a partial write and never retries during
disposal. Use `ToJsonFile` for JSON arrays, batch lines or file append.

## Replay NDJSON dead letters from a stream

Generate metadata for `DeadLetterEnvelope<Order>` on your JSON context.
Provide a fresh readable stream for each run. A forward-only stream is
supported with explicit NDJSON framing.

```csharp
var replay = JsonPipelineDefinitionBuilder.FromJsonDeadLetterStream(
        new PipelineKey("replay"),
        openRead,
        ImportContext.Default.DeadLetterEnvelopeOrder,
        new DeadLetterSourceOptions { Format = JsonFileFormat.Ndjson })
    .Build();

var metrics = await replay.ForEachAsync((result, token) =>
{
    if (!result.IsSuccess)
        throw new InvalidDataException($"Replay failed for {result.TraceId}");
    return ReconcileAsync(result.Value!, result.TraceId, token);
}, cancellationToken);
```

The same source is available through `JsonPipelineComponents.DeadLetterStreamSource`.
Replay preserves trace identity and metadata. A null envelope is invalid.
Read the full envelope for correlation via `run.Outputs` if needed. The
application decides when to retry a side effect. The source disposes the
stream even on early exit. A second cleanup error is reported alongside
the original processing error.

## Components

- `JsonFileSource<T>`
- `JsonFileSink<T>`
- `JsonTransform<TInput,TOutput>`
- `DeadLetterSource<T>`
- `DeadLetterSink<T>`
- `JsonPipelineComponents`, `JsonPipelineDefinitionBuilder`, and
  `JsonPipelineDefinitionBuilderExtensions`

The related `JsonLinesDeadLetterSerializer<T>` remains part of
`SmartPipe.Core`.

## JSON backend

The package uses `System.Text.Json` from the .NET 10 shared framework, so an
additional `System.Text.Json` NuGet dependency is neither required nor pinned.
Newtonsoft.Json is not a dependency and is not selected at runtime.

Line-framed input uses the internal, bounded UTF-8 reader linked from
`src/Shared/JsonFraming/Utf8LineRecordReader.cs`. The reader is BCL-only and
knows only about LF/CRLF boundaries, BOM bytes, and the configured record-size
limit. JSON validation, path diagnostics, and invalid-record policy remain in
this package; the framer is not a public API or a separate package.

The framer, the internal source-generated metadata snapshot, and the
unframed-input limit stream live under `src/Shared` as compile-linked internal
source. `SmartPipe.Extensions.Http.Json` links the same files, so the HTTP
NDJSON and array readers enforce the same framing and limits. The package gains
no public helper and no friend-assembly coupling from this. Physical CSV/RFC
framing stays separate.

## Trimming and NativeAOT

Reflection-based constructors are annotated for trimming and NativeAOT risk.
For trimmed or NativeAOT applications, use the overloads that accept
source-generated `JsonTypeInfo<T>` metadata.

## File formats

Options-based sources and sinks select `Array`, `Ndjson`, or
`BatchJsonLines`. Sources can also use `Auto`; collection-valued payloads must
choose an explicit format because a leading array is ambiguous. Existing sink
constructors preserve the SmartPipe 2.1.1 default: append one array per flushed
line.

Cancelling enumeration between items stops delivery of buffered JSON values,
including values in the same batch and dead-letter records in a root array.
Dispose the enumerator when stopping early so its file can be released.

Reads are strict by default. `MaxDepth` defaults to 64 for reflection and
source-generated paths. Explicitly line-framed records (`Ndjson`,
`BatchJsonLines`) have a separate 16 MiB per-record limit
(`MaxRecordSizeBytes`); root arrays and auto-detected legacy top-level value
sequences use a 256 MiB unframed input limit (`MaxUnframedInputSizeBytes`).
`SkipAndLog` requires a logger and is supported only when the source is reading
independently line-framed records. `JsonFileSource<T>` defaults to `Auto` and
also accepts explicit `Ndjson` or `BatchJsonLines`; dead-letter `Auto` recovery
depends on whether it detects a framed stream rather than a root array.

With `SkipAndLog`, a malformed or unconvertible line produces one warning
and no payload. For example, an integer NDJSON stream containing `1`,
`invalid`, `0` and `2` on separate lines yields `1, 0, 2`. A null element
inside a decoded batch is skipped individually. Its warning identifies
the containing record. Record indexes start at one and exclude blank lines.
JSON and dead-letter skip warnings omit file paths and parser exceptions.
Use a logger scope with a non-sensitive source identifier for correlation.
Strict reads still throw contextual exceptions. Treat those details as
potentially sensitive.

Append mode preserves existing bytes. If a non-empty destination has no final
LF, the sink inserts one before the next record; an existing partial row is not
rewritten, and its later replay behavior is determined by the source format and
invalid-record policy.

Injected append streams must be readable, seekable, and writable and are
validated during initialization before any record is written. Boundary checks
restore the incoming position, then writes append at the stream end. Success
leaves the position at the new end; successful rollback restores the old end.
Injected streams remain open on sink disposal, while path-owned streams are
disposed.

`DeadLetterSink<T>` serializes through Core's `IDeadLetterSerializer<T>`.
Append destinations must also be writable. Failed writes roll back to
the pre-record checkpoint; if rollback itself fails, the error reports that the
destination may contain a partial record.

Concurrent or reentrant disposal calls share the same asynchronous completion,
so the underlying stream is finalized once and every caller observes the same
result.

## Migration from SmartPipe.Extensions

The public namespaces remain unchanged. `SmartPipe.Extensions` 2.2.0 retains
type forwarders and a transitive dependency on this package so retained 2.x
source and binary consumers continue to resolve the moved types. New
applications should reference `SmartPipe.Extensions.Json` directly.

The forwarding dependency is the supported compatibility contract for the 2.x
line; no bridge-removal release is promised.

### NDJSON with item metadata only

Use `JsonPipelineDefinitionBuilder.FromNdjsonStream(key, openRead, itemTypeInfo)`
for one value per line. This overload never probes the stream or resolves
`List<T>` metadata. It honors the same record-size, depth and recovery limits.
Pass `PipelineStream.WithOwnership(openRead, StreamOwnership.Borrowed)` to
keep an application-owned stream open. Supply a separate cursor for each run.

### Limit record recovery

With `SkipAndLog` and a logger, configure `MaxInvalidRecords` (nonnegative),
`MaxInvalidRatio` (a fraction in [0, 1]) or both. Each enumeration starts
fresh. Equality is allowed. A higher cumulative count or fraction stops
the source with `InvalidDataException`. A malformed first record has a
fraction of one. Use the count limit alone if an initial burst is acceptable.

`OnInvalidRecord` reports the first reason for each rejected logical
record, including the record that breaches a limit. A batch line containing
multiple null elements counts once. Valid siblings can still be emitted.
The callback receives no input bytes, paths or exceptions. It runs on the
reader, may be shared across runs and stops reading if it throws. The same
limits apply to framed dead-letter replay. Limits never reverse earlier writes.

### Export dead letters

Pass `JsonPipelineComponents.DeadLetterStreamSink(openWrite, envelopeTypeInfo)`
to `To` on a builder carrying prepared `DeadLetterEnvelope<T>` values.
Use a fresh destination and generated metadata. Redact sensitive values
before emission. The sink writes one object and LF, then flushes. An I/O
failure can leave a partial record and is never retried. Reconcile or
replace the destination before replay.

For a stage's failure policy, use
`StageDeadLetterOptions<T>.FromSerializer(stream, serializer, redactor)`.
That stream belongs to the caller. Writes are serialized within one run.
Coordinate concurrent runs separately.
