# Run the examples against packages

Choose a task in [recipes.json](../reference/recipes.json). Each example
belongs to an executable application in the repository. Open its `source`
file and search for the `find` text. Use the `scenario` ID to look up
the package references and execution mode in
[compatibility.json](../reference/compatibility.json).

## Try a bounded transformation

In a .NET 10 console project referencing the 2.4.0 development version of
`SmartPipe.Extensions.Transforms`, put the following in `Program.cs`.
The package brings in Core.

```csharp
using SmartPipe.Core;
using SmartPipe.Extensions.Transforms;

using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var input = TransformPipeline.FromEnumerable<int?>(new("rows"), static () => [1, null, 2, 3])
    .WhereNotNull(new("present"))
    .Build();

var totals = TransformPipeline.FromAsyncEnumerable(new("batches"),
        () => input.ReadValuesAsync().BatchAsync(2))
    .Select(new("sum"), static batch => batch.Sum())
    .Build();

Console.WriteLine(string.Join(", ", await totals.ToListAsync(2, limit.Token)));
```

The two sums are `3, 3`. One batch contains 1 and 2, the other contains
the last value 3. The second run has its own identity and reads successful
values from the first. Keep envelopes when downstream work needs per-item
trace IDs. See [output and cancellation](bounded-output.md) for what happens
on a failure, an early return or an exceeded collection limit.

## Verify the package consumer

Use a clean checkout with the pinned SDK and an existing set of locally
packed archives under `artifacts/packages`. Supply the exact package
version from those files in `PACKAGE_VERSION`. The consumer harness
creates an isolated project from the registered template, checks package
dependencies and runs the assertions. The `transforms-direct` scenario
requires the platform's [Native AOT build tools](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#prerequisites).
For a managed example with Channels, Transforms and Logging, use
`--scenario channel-logging-composition` instead.

```bash
dotnet run --project eng/SmartPipe.RepositoryChecks/SmartPipe.RepositoryChecks.csproj \
  --configuration Release -- run-consumers --set current \
  --scenario transforms-direct --package-directory artifacts/packages \
  --package-version "$PACKAGE_VERSION"
```

Use `json-nativeaot` with the platform's .NET Native AOT prerequisites to
exercise stream import, cancellation, reopening and file replacement.
The JSON sample disables reflection-based serialization. Test the actual
file picker, UI dispatch and process lifecycle on the target device.

The `postgresql-system-validation` project also tests CSV filtering,
binary COPY, HTTP ingestion, hosting and dead-letter replay. Set
`SMARTPIPE_POSTGRES_CONNECTION_STRING` to an isolated test database where
the account can create and drop a schema. Each COPY batch can commit
independently. A later failure can leave earlier batches committed.
