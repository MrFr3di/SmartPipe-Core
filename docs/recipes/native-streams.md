# Import a picked file in a native .NET application

The 2.4.0 stream APIs accept a factory, so a picker can return a forward-only
stream without exposing a filesystem path. The example uses
`SmartPipe.Extensions.Json` and its Core dependency. It reads one JSON
object per line. The application owns the picker, the cancellation source
and the callback. SmartPipe owns each stream returned by the factory.

## Read incrementally with generated metadata

```csharp
using System.Text.Json.Serialization;
using SmartPipe.Core;
using SmartPipe.Extensions;
using SmartPipe.Extensions.Json;

internal sealed record ConsumerModel(int Value);

[JsonSerializable(typeof(ConsumerModel))]
internal sealed partial class ConsumerJsonContext : JsonSerializerContext;

internal static class StreamImport
{
    internal static Task<SmartPipeMetricsSnapshot> ReadAsync(
        Func<CancellationToken, ValueTask<Stream>> openRead,
        Func<ConsumerModel, CancellationToken, ValueTask> accept,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accept);
        var definition = JsonPipelineDefinitionBuilder.FromNdjsonStream(
                new PipelineKey("local-import"), openRead,
                ConsumerJsonContext.Default.ConsumerModel,
                new JsonFileSourceOptions
                {
                    MaxRecordSizeBytes = 64 * 1024,
                })
            .WithRuntimeOptions(new PipelineRuntimeOptions { OutputCapacity = 8 })
            .Build();

        return definition.ForEachAsync((result, token) =>
        {
            if (!result.IsSuccess || result.Value is null)
                throw new InvalidDataException($"Unexpected import result {result.Kind}");
            return accept(result.Value, token);
        }, cancellationToken);
    }
}
```

The [compiled consumer](https://github.com/MrFr3di/SmartPipe-Core/blob/integration/2.4.0/tests/Consumers/Scenarios/json-direct/StreamImport.cs)
runs with reflection-based JSON serialization disabled. For NDJSON, only the item
metadata is required. Use `FromJsonStream` with both metadata types for arrays
or batch records.
The record limit applies to encoded bytes. The channel limit applies to
queued results. Memory also includes active deserialization and application
state retained by `accept`.

## Connect it to a screen

See [WPF, WinUI, Avalonia and .NET MAUI integration](native-ui.md) for a
runnable cancellation example, dispatcher choices and a device checklist.

1. Ask the user to select a file on the UI thread. Handle picker cancellation
   before starting the pipeline.
2. Keep any platform permission or security-scoped access alive until
   `ReadAsync` finishes. Supply a fresh readable stream for each invocation.
   If a platform API only opens a stream once, create a new import per selection.
3. Link a cancellation token to the screen or operation lifetime. Pass it
   through the factory and callback. If the screen closes, cancel and await
   the task before releasing the parent resource. A blocked provider must
   cooperate with cancellation.
4. Save records incrementally. Await each write. Marshal occasional progress
   updates to the UI dispatcher and avoid retaining every row in the view.
   The callback has no UI-thread affinity. CPU-heavy callbacks need an
   application-selected worker context.
5. Refresh the screen from final metrics. A cancellation or failure can leave
   earlier rows committed. Use stable row identities or a staging transaction
   before offering a retry.

## Export and recover

For a writable picker destination, use `ToNdjsonStream` with generated item
metadata. The sink writes from the current position. It cannot rewind or
repair a partial write on a forward-only stream. Where supported, write to
a temporary destination and replace the old version only after success.

For dead letters, use `FromJsonDeadLetterStream` with generated
`JsonTypeInfo<DeadLetterEnvelope<T>>` and explicit NDJSON framing. Replay
is an application decision. Reconcile already committed rows first.

## Validate on the target device

Enable `JsonSerializerIsReflectionEnabledByDefault=false` for this path.
Run the trimmed or NativeAOT app on the target platform with a split UTF-8
sequence, a record at the byte limit, a cancelled read and a slow consumer.
An OS-specific picker, database driver or UI toolkit may have separate
platform and linker requirements. See [package AOT contracts](../aot-compatibility.md)
before choosing a provider. The CSV object mapper uses reflection and dynamic code.

## Keep an application-owned stream open

A factory normally hands ownership to the runtime. To keep a parent stream
open for later use, wrap the factory before passing it to a CSV, JSON or
dead-letter component.

```csharp
var borrowed = PipelineStream.WithOwnership(openRead, StreamOwnership.Borrowed);
```

All reads, writes and explicit flushes still reach the original stream.
Keep it alive for the entire operation and close it yourself. A parser can
read ahead, so the final position need not match the last delivered item.
Avoid sharing one cursor across overlapping runs.

## Sample progress from a running pipeline

When using `StartAsync`, create a `Progress<SmartPipeMetricsSnapshot>` on
the UI thread and pass it to `run.ReportProgressAsync(progress, interval,
cancellationToken: token)`. Start the monitor alongside the output reader.
It samples metrics independently of emission policy, sends a final snapshot
when the run ends and never takes items from the reader. A completed run can
still have buffered results. Keep draining outputs and await `run.Completion`
for the actual outcome. Cancelling just the monitor leaves the run active.
Observe the monitor task too. UI notifications already queued by `Progress<T>`
can arrive after cancellation, so ignore updates for a closed screen.

## Replace a local file after success

For a path in a trusted, application-controlled directory, stage an export
beside its destination. Here `builder` emits `ConsumerModel` values.

```csharp
await PipelineStream.ReplaceFileAsync(path, async (stream, token) =>
{
    var export = builder.ToNdjsonStream(
        _ => ValueTask.FromResult(stream), ConsumerJsonContext.Default.ConsumerModel);
    await export.ConsumeAsync(token);
}, cancellationToken);
```

Await all work inside the callback. Throw on a failed business check before
returning. Failed writes, cancellation observed before the final move or a
failed close prevent publication. The move uses the file system's replacement
semantics. The new file has its own permissions. Coordinate other writers and
account for leftover temporary files after a process crash. This technique
requires a real path and cannot provide a transactional picker or cloud upload.
