# Import files in WPF, WinUI, Avalonia and .NET MAUI

This 2.4.0 recipe uses `SmartPipe.Extensions.Json` to read NDJSON one record
at a time. The app supplies the picker, screen lifetime and destination.
SmartPipe does not require a UI package. A native user interface and a
Native AOT build are separate choices.

## Run the cancellation example

With the SDK in `global.json`, run this command from the 2.4.0 checkout.

```bash
dotnet run --file examples/native/Import.cs -c Release
```

```text
Cancelled after 1 row. Previous export preserved.
Published 2 rows.
```

The [complete application](https://github.com/MrFr3di/SmartPipe-Core/blob/integration/2.4.0/examples/native/Import.cs)
uses two in-memory rows as a repeatable picker fixture. It creates a private
temporary directory, cancels after staging the first row and checks that the
previous export is untouched and the input stream has closed. A second run
opens a fresh stream, verifies the new file and removes its temporary files.
The callback counts staged rows. Only successful completion of
`ReplaceFileAsync` confirms publication.

## Connect a picker

1. Invoke the picker on the UI thread. If the user dismisses it, return
   before creating the pipeline. Request access only to the selected item.
2. Keep the handle and any security-scoped access alive until the operation
   finishes. Pass a factory returning a **fresh** readable stream. The JSON
   source closes each returned stream. Do not retain a shared cursor for retry.
3. For an app-controlled local path, pass the path to `ReadingImport.RunAsync`
   from the example. For a provider-owned destination, use the
   [stream export contract](native-streams.md#export-and-recover). A cloud
   or picker stream may expose a partial write on cancellation.
4. Keep a single active import per destination. Disable the start command
   during execution or serialize competing requests in the application.

For example, the following .NET MAUI fragment adapts a selected
[`FileResult`](https://learn.microsoft.com/en-us/dotnet/maui/platform-integration/storage/file-picker?view=net-maui-10.0).
The platform may supply a content URI instead of a normal file path.

```csharp
var selection = await FilePicker.Default.PickAsync();
if (selection is null)
    return;

async ValueTask<Stream> OpenRead(CancellationToken token)
{
    token.ThrowIfCancellationRequested();
    var stream = await selection.OpenReadAsync();
    if (!token.IsCancellationRequested)
        return stream;

    await stream.DisposeAsync();
    throw new OperationCanceledException(token);
}
```

An open operation without a token may finish after the view closes. Dispose
the stream if cancellation wins before handoff. If the provider allows
only one open, ask the user to select again for the next run.

## Report progress without a queue of UI callbacks

Use one counter per operation. The following fragment calls the example's
`ReadingImport` helper. `lifetime` is the screen's cancellation token,
`path` is an application-owned local destination and `OpenRead` is the
factory above.

```csharp
long staged = 0;
using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
Task import = ReadingImport.RunAsync(
    OpenRead, path, count => Interlocked.Exchange(ref staged, count), stop.Token);

// A UI timer can read Interlocked.Read(ref staged) while the task is active.
await import;
```

The example shows the operation body. The screen owner must keep the active
task and cancellation source accessible to the stop command until the task
settles. Sample the count on a UI timer, for example every 150 ms. Update
only if it changed. Stop the timer in `finally` and check that the view still
owns this operation before rendering the final state. A count of staged
rows is useful without a total. A stream may be non-seekable or read ahead,
so a byte position can be misleading as a percentage.

| Host | UI update | Closing or navigating away |
| --- | --- | --- |
| [WPF](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/threading-model) | Use a `DispatcherTimer` or await `Dispatcher.InvokeAsync` for an occasional update. | In a cancellable `Closing` handler, defer close, request cancellation, asynchronously join once and guard the final close against reentry. |
| [WinUI 3](https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.dispatching.dispatcherqueue.tryenqueue) | Use the window's `DispatcherQueue`. If `TryEnqueue` returns false, drop the stale UI update. | Start shutdown before the dispatcher exits. The operation must be able to finish even if no UI update is accepted. |
| [Avalonia](https://docs.avaloniaui.net/docs/app-development/threading) | Use `Dispatcher.UIThread.InvokeAsync` for UI access. Keep observable collection updates on that thread. | Cancel when the view detaches if it owns the work. A reattached view gets a new operation identity. |
| [.NET MAUI](https://learn.microsoft.com/en-us/dotnet/maui/platform-integration/appmodel/main-thread?view=net-maui-10.0) | Use the view dispatcher or await `MainThread.InvokeOnMainThreadAsync`. | Decide whether disappearing ends the operation. For work that survives navigation, keep the task and permission handle in an application service. |

Do not call `.Wait()` or `.Result` on a UI thread. If a dialog is closing,
call `Cancel()` on the operation source, then await the tracked task before
releasing permissions. Treat `OperationCanceledException` as expected only
when the operation's token was cancelled. Surface other failures. If the UI
cannot defer closing, let the operation owner finish cleanup independently.
The UI dispatcher must never be required for a pipeline to release resources.

For an explicit `PipelineRun`, [sample runtime metrics](native-streams.md#sample-progress-from-a-running-pipeline)
alongside the result reader. Cancelling the monitor only stops progress
reporting. For graceful completion of accepted work, use [drain](graceful-shutdown.md).

## Bound memory and test the deployed application

- The sample uses a 64 KiB encoded record limit and eight queued results.
  Decoded strings, active work, provider buffers and application caches
  consume additional memory. Process large inputs incrementally and keep
  only a bounded preview in the view.
- Generated JSON metadata covers the exact record type. Keep reflection
  disabled for the smoke test. Check the [AOT guide](../aot-compatibility.md)
  before adding a mapper or provider.
- Test invalid UTF-8, an oversized line, a blocked read, a slow destination
  and cancellation between records. Verify the old local file survives a
  failed export. After a successful replacement the new file has its own
  permissions. Check available disk space and coordinate external writers.
- Run the actual packaged app on the target device. Test picker dismissal,
  permission loss, backgrounding, closing during a write and rapid restart.
  A headless test exercises stream handling and cancellation only.

For a separate Linux x64 Native AOT smoke test, use a disposable checkout
with the [native toolchain](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#prerequisites).
The executable should print the same two lines.

```bash
dotnet publish examples/native/Import.cs -c Release -r linux-x64 -p:PublishAot=true -o artifacts/native-import
./artifacts/native-import/Import
```
