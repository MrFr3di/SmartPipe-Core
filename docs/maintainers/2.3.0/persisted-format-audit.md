# S10 retained integrations and historical data formats

| Legacy entry point | Canonical route | 2.3.0 decision |
| --- | --- | --- |
| `EfCoreSelector<T>(DbContext, ILogger?)`, `WithQuery`, `WithTracking` | `EfCorePipelineComponents.QuerySource<TContext,TResult>` for lambda-based queries and `CompiledQuerySource` for a provider-supported compiled delegate. Configure the tracking mode in the options. | KEEP the legacy selector. An injected context can carry already-tracked entities, a shared provider transaction, and tenant-specific state. The canonical factory supplies a context the run owns and disposes. Current SQLite tests cover ordering, tracking, identity resolution and lifecycle, with no cross-provider or borrowed-transaction parity claim. |
| `CsvFileSource<T>` and `CsvFileSink<T>` | `CsvPipelineComponents.FileSource` and `FileSink` with explicit single-character delimiter, culture, encoding, and map registration. | KEEP the legacy types. The strict reader has bounded framing, column/header validation, and different malformed-row controls. The strict sink's append and spreadsheet-cell controls influence what bytes it writes. |
| `CsvTransform<TInput,TOutput>` | A typed transform over a deliberate field mapping. | KEEP. A strict file source/sink does not reproduce an in-memory CsvHelper round trip with separate read/write configuration and legacy error mapping. |
| `MapsterTransform<TInput,TOutput>(TypeAdapterConfig?)` | `MapsterPipelineComponents.Transform<TInput,TOutput>` with an explicit composition callback, or `PipelineTransformer.FromFunc` with a handwritten or generated mapping for a trimming-sensitive path. | KEEP. The canonical component compiles from a private config at composition and ignores global config. Legacy mapping reads its config at item time and converts specific runtime mapping exceptions to `StageResult.Failure` with category `Mapping`. |
| Reflection and `JsonSerializerOptions` overloads for `JsonFileSource<T>` and `JsonFileSink<T>` | Supply generated item and batch metadata with the intended naming, converter, and null policy. | KEEP. Verified generated metadata reads the captured formats. Existing JIT consumers can supply runtime options and converter instances, and metadata migration is an application composition change. |
| Reflection dead-letter sink and replay constructors | Keep legacy JSON fixtures readable and provide explicit `JsonTypeInfo` or a custom serializer for the application path. | KEEP. Modern replay reads the historical metadata and correlation tuple. The compatibility reader still accepts persisted records missing fields for which it has explicit defaults. |

The JSON sink supports `Array` in create mode and the two framed modes
`Ndjson` and `BatchJsonLines`. Array and batch use list metadata where needed;
NDJSON uses item metadata. Generated file sources accept explicit layout or
automatic detection. Dead-letter replay accepts its own NDJSON and array
layouts and rejects batch JSON lines. The existing packed compatibility call
sites for `null`, `default`, and named arguments remain part of CI.

## Published fixture provenance

Each fixture below was written independently by the published 2.1.2, 2.2.0,
and 2.2.1 package sets, using exact versions of `SmartPipe.Extensions` and
`SmartPipe.Extensions.Json` and their restored closure on .NET SDK 10.0.404.
All three runs produced identical bytes for each fixture. One copy is stored in
`tests/Fixtures/PersistedFormats`. The CSV keeps the emitted CRLF record
boundaries, including an LF inside a quoted field.

| Fixture | Writer and selected options | SHA-256 |
| --- | --- | --- |
| `Array.json` | `JsonFileSink`, create, array, flush interval 2 | `370647aec5702e3c61da0c53a5bac943de63b920aec7b60c10117bcf6099dbe8` |
| `Ndjson.json` | `JsonFileSink`, create, NDJSON, flush interval 2 | `16e86794f3c1464566bd1e1b9308c1c2a80f7ddb29f507b7f96ad073e9db87dd` |
| `BatchJsonLines.json` | `JsonFileSink`, create, batch JSON lines, flush interval 2 | `929263f76408f427a8927393826e96b4bd898c633b38db6585155169fd825545` |
| `dead-letter.ndjson` | `JsonLinesDeadLetterSerializer`, schema 1 with trace zero and a metadata entry | `3195718692400f1db1ca3d6464da0012bcfb4b5e3a9ad836eb7a7d8659cba193` |
| `records.csv` | Legacy `CsvFileSink`, semicolon delimiter and `fr-FR` culture | `e9f18d8bbcd627e9ca381da2851de506d54c02eeb55f7c5be155a0d58afb041b` |

The file rows contain a non-ASCII string, embedded quotes and line break, a
decimal, an enum, and a null. JSON writers use camel-case names, omit null
properties, and serialize the enum as a camel-case string. The candidate
tests compare decoded values with reflection and generated JSON metadata,
read the CSV through legacy and strict APIs, and verify exact dead-letter
correlation and metadata. The test matrix passed 259 JSON, 59 CSV, 48 EF Core,
and 21 Mapster tests. It establishes compatibility for the captured data and
keeps the existing trimming and NativeAOT claims scoped to their tested paths.
