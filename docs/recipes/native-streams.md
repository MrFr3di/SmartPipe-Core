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
[JsonSerializable(typeof(List<ConsumerModel>))]
internal sealed partial class ConsumerJsonContext : JsonSerializerContext;

internal static class StreamImport
{
    internal static Task<SmartPipeMetricsSnapshot> ReadAsync(
        Func<CancellationToken, ValueTask<Stream>> openRead,
        Func<ConsumerModel, CancellationToken, ValueTask> accept,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accept);
        var definition = JsonPipelineDefinitionBuilder.FromJsonStream(
                new PipelineKey("local-import"), openRead,
                ConsumerJsonContext.Default.ConsumerModel,
                ConsumerJsonContext.Default.ListConsumerModel,
                new JsonFileSourceOptions
                {
                    Format = JsonFileFormat.Ndjson,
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

The [compiled consumer](https://github.com/MrFr3di/SmartPipe-Core/blob/main/tests/Consumers/Scenarios/json-direct/StreamImport.cs)
runs with reflection-based JSON serialization disabled. The generated list
metadata is part of the factory contract, even for one object per line.
The record limit applies to encoded bytes. The channel limit applies to
queued results. Memory also includes active deserialization and application
state retained by `accept`.

## Connect it to a screen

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
