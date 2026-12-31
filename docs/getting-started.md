# Getting started

Use the .NET 10 SDK for this console application. The example runs on
SmartPipe.Core 2.3.1 (stable) and 2.4.0 (development). If you already have
a project, [choose an integration](#choose-the-integration-package) or
[check your upgrade path](reference/compatibility/README.md).

## Delegate Pipeline

Create a project with the stable package.

```bash
dotnet new console -n SmartPipeDemo -f net10.0
cd SmartPipeDemo
dotnet package add SmartPipe.Core --version 2.3.1
```

Replace the contents of `Program.cs` with this example.

```csharp
using SmartPipe.Core;

await using var run = PipelineBuilder
    .From(PipelineSource.FromAsyncEnumerable(Enumerable.Range(1, 3).ToAsyncEnumerable()))
    .Transform(PipelineTransformer.FromFunc<int, int>(
        static (value, _) => ValueTask.FromResult(value * 2)))
    .WithRuntimeOptions(new PipelineRuntimeOptions { MaxConcurrency = 1 })
    .Run();

await foreach (var result in run.ReadResultsAsync())
{
    if (result.IsSuccess)
        Console.WriteLine(result.Value);
    else if (result.IsFailure)
        Console.Error.WriteLine($"Failed item {result.TraceId}");
}

await run.Completion;
```

Run `dotnet run`. The console prints one doubled value per line.

```text
2
4
6
```

`Run()` starts the pipeline without a sink. One worker preserves input order.
Read results while the pipeline is active, then await completion to observe
run failures. `await using` releases the run when the scope ends.
See [bounded output](recipes/bounded-output.md) for sink-backed pipelines.

Before choosing packages, see the [cookbook](recipes/cookbook.md) for
when to use a pipeline, a channel or an async loop.

## Choose the integration package

Use `SmartPipe.Core` for the runtime. Add the package that owns each
capability you use. Keep SmartPipe package versions aligned. For example,
to read JSON files in the application above, run
`dotnet package add SmartPipe.Extensions.Json --version 2.3.1`.

### Data sources and destinations

| Task and guide | Package |
| --- | --- |
| [Merge or connect channels](channels.md) | `SmartPipe.Extensions.Channels` |
| [Read JSON, write NDJSON or replay dead letters](https://github.com/MrFr3di/SmartPipe-Core/blob/main/src/SmartPipe.Extensions.Json/README.md) | `SmartPipe.Extensions.Json` |
| [Read or write bounded CSV records](https://github.com/MrFr3di/SmartPipe-Core/blob/main/src/SmartPipe.Extensions.Csv/README.md) | `SmartPipe.Extensions.Csv` |
| [Send HTTP requests and stream responses](https://github.com/MrFr3di/SmartPipe-Core/blob/main/src/SmartPipe.Extensions.Http/README.md) | `SmartPipe.Extensions.Http` |
| [Use generated JSON codecs with HTTP](https://github.com/MrFr3di/SmartPipe-Core/blob/main/src/SmartPipe.Extensions.Http.Json/README.md) | `SmartPipe.Extensions.Http.Json` |
| [Execute explicit SQL](https://github.com/MrFr3di/SmartPipe-Core/blob/main/src/SmartPipe.Extensions.Dapper/README.md) | `SmartPipe.Extensions.Dapper` |
| [Stream Entity Framework Core queries](https://github.com/MrFr3di/SmartPipe-Core/blob/main/src/SmartPipe.Extensions.EntityFrameworkCore/README.md) | `SmartPipe.Extensions.EntityFrameworkCore` |
| [Use PostgreSQL binary COPY or LISTEN/NOTIFY](postgresql.md) | `SmartPipe.Extensions.PostgreSql` |

### Processing and testing

| Task and guide | Package |
| --- | --- |
| [Filter, map or batch values](transforms.md) | `SmartPipe.Extensions.Transforms` |
| [Validate with attributes](data-annotations.md) | `SmartPipe.Extensions.DataAnnotations` |
| [Map objects with Mapster](https://github.com/MrFr3di/SmartPipe-Core/blob/main/src/SmartPipe.Extensions.Mapster/README.md) | `SmartPipe.Extensions.Mapster` |
| [Apply a Polly resilience pipeline](https://github.com/MrFr3di/SmartPipe-Core/blob/main/src/SmartPipe.Extensions.Polly/README.md) | `SmartPipe.Extensions.Polly` |
| [Test pipeline components](recipes/testing-pipelines.md) | `SmartPipe.Testing` |

### Hosting and diagnostics

| Task and guide | Package |
| --- | --- |
| [Register pipelines and scopes](dependency-injection.md) | `SmartPipe.Extensions.DependencyInjection` |
| [Run pipelines under Generic Host](hosting.md) | `SmartPipe.Extensions.Hosting` |
| [Report liveness or readiness](health-checks.md) | `SmartPipe.Extensions.HealthChecks` |
| [Write to a logger](logging.md) | `SmartPipe.Extensions.Logging` |
| [Export metrics and traces](opentelemetry.md) | `SmartPipe.Extensions.OpenTelemetry` |

### Compatibility bundle

`SmartPipe.Extensions` brings in Core and the bundled integrations.
PostgreSQL and Testing are separate packages. See the [package reference](reference/packages.md)
for dependencies and the [AOT guide](aot-compatibility.md) before trimming an application.

## Work with the 2.4.0 development API

Use matching 2.4.0 builds for all SmartPipe packages in the application.
For short pipelines, [compose keyed delegates](transforms.md) and use
[`ForEachAsync`](recipes/bounded-output.md#consume-results-with-automatic-cleanup)
to read results while the pipeline runs. For a file picker, follow the
[native stream example](recipes/native-streams.md). See the
[API lookup guide](reference/api-overview.md) to match examples to your installed version.

[Run a compiled example](recipes/compiled-examples.md) for a bounded
transformation or map a task to its package consumer. The
[testing guide](recipes/testing-pipelines.md) shows how to check writes,
cancellation and final metrics without a live provider.

## Component Pipeline

For larger applications, supply your own source, stages and sink. The
`OrdersSource`, stage and sink types below stand for application code.

```csharp
await using var run = PipelineBuilder
    .From(new OrdersSource())
    .WithPipelineId("orders")
    .Transform(new ValidateOrderStage())
    .Transform(new OrderDtoStage())
    .To(new OrderSink());

await foreach (var output in run.Outputs.ReadAllAsync())
{
    if (!output.Result.IsSuccess)
        Console.Error.WriteLine(output.Result.Kind);
}

await run.Completion;
```

Instance pipelines are single-use. If the same definition must start multiple
runs, build it with factories from source through sink:

```csharp
var builder = PipelineBuilder
    .FromFactory(_ => new OrdersSource())
    .TransformFactory(_ => new ValidateOrderStage())
    .TransformFactory(_ => new OrderDtoStage());

for (var i = 0; i < 2; i++)
{
    await using var run = builder.ToFactory(_ => new OrderSink());
    await foreach (var result in run.ReadResultsAsync())
    {
        if (result.IsFailure)
            Console.Error.WriteLine($"Failed item {result.TraceId}");
    }

    await run.Completion;
}
```

Do not call `TransformFactory` or `ToFactory` on a pipeline that started with
`.From(source)`. Use `.Transform(instance)` and `.To(instance)` there.

## Runtime Options

Pass options to `WithRuntimeOptions` before calling `Run` or `To`.

```csharp
var options = new PipelineRuntimeOptions
{
    MaxConcurrency = 4,
    InputCapacity = 1024,
    OutputCapacity = 1024,
    OutputPolicy = PipelineOutputPolicy.SuppressSuccessWhenSinkAttached,
    ObserverDispatch = ObserverDispatchOptions.Inline,
};
```

Use `MaxConcurrency` for concurrent envelope processing. Per-envelope stages
remain sequential; cross-envelope output order is not guaranteed.

## Extensions

For existing applications, check the [package ownership guide](package-ownership.md)
before changing references. The [2.2.0 migration](migration/2.2.0-integration-packages.md)
covers removed HTTP and Polly adapters and forwarded types.

### SmartPipe.Extensions.Json

Use the [JSON package guide](https://github.com/MrFr3di/SmartPipe-Core/blob/main/src/SmartPipe.Extensions.Json/README.md)
for files and dead letters. For 2.4.0 stream ownership and cancellation,
see [native app streams](recipes/native-streams.md).

### SmartPipe.Extensions.PostgreSql

The [PostgreSQL guide](postgresql.md) covers the application-owned
`NpgsqlDataSource`, COPY batches and notification overflow.

### SmartPipe.Extensions

The [facade guide](https://github.com/MrFr3di/SmartPipe-Core/blob/main/src/SmartPipe.Extensions/README.md)
lists retained types. When moving a query or a mapper to its owning package,
check [EF Core context ownership](https://github.com/MrFr3di/SmartPipe-Core/blob/main/src/SmartPipe.Extensions.EntityFrameworkCore/README.md)
and [Mapster trimming limits](https://github.com/MrFr3di/SmartPipe-Core/blob/main/src/SmartPipe.Extensions.Mapster/README.md).
