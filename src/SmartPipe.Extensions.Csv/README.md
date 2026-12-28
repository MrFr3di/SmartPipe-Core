# SmartPipe.Extensions.Csv

Strict, bounded CSV sources and sinks for files and streams for SmartPipe.Core, backed by CsvHelper 33.1.0.

## Installation

```bash
dotnet package add SmartPipe.Extensions.Csv
```

## CsvHelper compatibility

Keep CsvHelper 33.1.0 when using SmartPipe CSV or the compatibility facade.
An application override to 34.1.0 can compile and then fail with
`TypeLoadException` when `FromCsvFile` loads `CsvHelper.Configuration.ClassMap<T>`.
Check direct references and central package pins if this occurs.

## Strict file profile

`CsvPipelineDefinitionBuilder.FromCsvFile` and `ToCsvFile` use a fixed RFC4180-style profile with a single-character delimiter, quoted multiline fields, explicit character limits, strict decoding, and file-only ownership. Definitions do no I/O; each run receives fresh runtime-owned components and a fresh CsvHelper mapping context. `SkipAndLog` requires an explicit borrowed `ILoggerFactory` and never logs row, header, field, or payload text.

The source bounds logical records, fields, and columns before CsvHelper maps them.
A skipped oversized multiline record counts as one logical record. After
recovery the next row is checked against the configured column profile.
An invalid conversion yields no item, including for value types. Recovery occurs only after a proven record boundary; invalid encoding, header failure, ambiguous quoted EOF, I/O, and cancellation remain terminal. Activation and enumeration cancellation stay linked for the full enumeration lifetime.

The strict file component owns its internal CsvReader/CsvWriter wrapper, bounded bridge or record writer, and file reader/stream. Those wrappers are kept open for component cleanup, which releases each owned resource once (using atomic exchange where cleanup paths can converge), attempts every release, and keeps a primary operation failure ahead of cleanup failures. File sinks require a path for rollback.

The sink stages one character-bounded record, supports create or append, validates append encoding and header semantics, preserves an existing BOM exactly once (including BOM-only files), and rolls a failed record back to its file checkpoint. It does not promise whole-file atomicity or concurrent same-file writers.

## Reading a stream

Use `CsvPipelineDefinitionBuilder.FromCsvStream<T>` or
`CsvPipelineComponents.StreamSource<T>` with a factory returning a fresh
readable stream for each run. The source takes ownership, reads from the
current position and awaits `DisposeAsync` on completion, failure or early exit. Keep any
parent archive open until the run completes.

```csharp
var definition = CsvPipelineDefinitionBuilder.FromCsvStream<Person>(
    new PipelineKey("people"),
    ct =>
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult<Stream>(entry.Open());
    },
    new CsvSourceOptions()).Build();

await using var run = await definition.StartAsync(cancellationToken);
await foreach (var result in run.ReadResultsAsync())
    HandleResult(result);

await run.Completion;
```

The source reads up to four bytes for BOM detection and replays the
remaining prefix without seeking. File and stream input share record limits,
malformed-record policies and CsvHelper trimming restrictions.

## Writing to a stream

```csharp
var export = source.ToCsvStream(openOutputAsync, new CsvSinkOptions());
```

Supply a `Func<CancellationToken, ValueTask<Stream>>` returning a fresh,
writable destination. The sink owns it and writes at its current position
without truncation. Use Create mode. Header, BOM, formula handling, size
limits and flush interval follow the file profile. For custom mapping use
`source.To(CsvPipelineComponents.StreamSink(openOutputAsync, options, map))`.

A partial write cannot be undone. On a write or flush failure the sink
stops accepting records and closes the stream without replaying the record.
The underlying stream may flush its own buffers when closed.

## Mapping and compatibility

Use `CsvMapRegistration<T>.Auto`, `From<TMap>()`, or `FromFactory(...)`. A map factory creates a fresh map per activated run; caller-owned mutable maps are not retained.

The legacy `CsvFileSource<T>`, `CsvFileSink<T>`, and `CsvTransform<TInput,TOutput>` types remain valid in this leaf assembly and are exposed from `SmartPipe.Extensions` through type forwarding, which retains its direct CsvHelper dependency while those forwarders exist. New code should reference this package directly.

## Trimming and NativeAOT

CsvHelper object mapping uses reflection, expression trees, and compiled delegates. This package intentionally does not advertise blanket NativeAOT compatibility; heed the RUC/RDC diagnostics on executable mapping entry points.

For a stream managed by the application, pass
`PipelineStream.WithOwnership(openStream, StreamOwnership.Borrowed)` to
`FromCsvStream` or `ToCsvStream`. The caller owns final disposal and
positioning. The component still reads ahead or explicitly flushes writes.

## Limit recoverable imports

With `SkipAndLog` and an application logger, set `MaxInvalidRecords` to a
nonnegative count, `MaxInvalidRatio` to a fraction in [0, 1], or both.
The first logical record that exceeds either limit stops the source with
`InvalidDataException`. Equality is accepted. The ratio applies from the
first data row, so a bad first row exceeds any fraction below one. The
CSV header counts in record ordinals but never in the fraction.

`OnInvalidRecord` receives the ordinal, examined and rejected counts and a
bounded reason, including the record that breaches a limit. The callback
runs synchronously and may be shared across runs. Throwing stops import.
Limits reset per enumeration. Input failures and unsafe framing remain
terminal. Earlier writes may already be committed.
