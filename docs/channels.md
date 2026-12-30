# Channels

Install `SmartPipe.Extensions.Channels` for `ChannelMerge` and `ChannelPipeline`.
The broad `SmartPipe.Extensions` package forwards `ChannelMerge` for 2.x compatibility.

`Merge` accepts either the shipped pair of readers or an unconfigured
`IReadOnlyList` of readers. Use `MergeMany` when configuring bounded output options
or cancellation. Each input preserves its own order. Arrival order between inputs
can vary. With `FullMode = BoundedChannelFullMode.Wait`, a full output blocks
the pumps. With `new BoundedChannelOptions(0)`, every send waits for a reader.
Consume the output with `ReadAllAsync` while the pumps run. Waiting for
`Completion` first can leave the sender waiting indefinitely.

Zero readers return an already-completing reader. For nonempty input, reader/null
validation precedes bounded output-option validation and snapshotting.
Caller cancellation stops pending reads and writes, completes the output with
cancellation, and the lowest-index observed input failure wins when inputs fail
concurrently. If cancellation callbacks also fail, the primary input failure is
retained first and callback failures follow it in an `AggregateException`. Abandoning
a bounded output reader without cancelling remains caller responsibility.

## Connect an existing reader or writer

The `ChannelPipeline` examples below require
[2.4.0](releases/2.4.0.md#reusable-transforms-and-batches).

Use `ChannelPipeline` in the `SmartPipe.Extensions` namespace from the
Channels package. The application owns the endpoints. Close the input
when production ends, drain the destination while the pipeline runs, then
complete the writer when all producers have stopped. A closed destination
faults a pending write. An external channel can discard a value under a
drop policy even if a write succeeds. A cancelled pending send to a
standard .NET channel leaves no item for a later reader. A send that
already succeeded stays accepted even if the run is subsequently cancelled.
Custom writers must observe the supplied token and finish their pending writes.

```csharp
using System.Threading.Channels;
using SmartPipe.Extensions;

using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
var input = Channel.CreateBounded<int>(1);
var output = Channel.CreateBounded<int>(1);
await input.Writer.WriteAsync(42, limit.Token);
input.Writer.Complete();
var definition = ChannelPipeline.FromChannel(new("forward"), () => input.Reader)
    .ToChannel(output.Writer);
var run = definition.ConsumeAsync(limit.Token);
var value = await output.Reader.ReadAsync(limit.Token);
await run;
output.Writer.Complete();
Console.WriteLine(value);
```

This example has one producer and one value. A shared reader distributes
items among readers. A shared writer must support multiple writers.
[Compiled examples](recipes/compiled-examples.md) include a bounded channel
connected to filters and a logger that keeps payloads out of log fields.
