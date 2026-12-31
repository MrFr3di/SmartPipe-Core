# SmartPipe.Extensions.Channels

Channel sources, sinks and merge primitives for SmartPipe.Core.

## Installation

```bash
dotnet package add SmartPipe.Extensions.Channels
```

## Connect an existing channel

`ChannelPipeline.FromChannel(new("forward"), () => input.Reader).ToChannel(output.Writer)`
builds a definition over borrowed endpoints. Complete the input writer when
production ends. Read the output channel concurrently with the run and drain
any emitted pipeline results too. The application completes the output writer
after all producers have stopped. Sharing a reader distributes items between
consumers. Sharing a writer requires a channel configured for multiple writers.

Use bounded channels with `FullMode = BoundedChannelFullMode.Wait` for
backpressure. A channel configured to drop items can accept a write without
delivering the corresponding value. A closed writer faults the run.
Cancelling a blocked send to a standard .NET channel leaves no pending item
for the next reader. Earlier successful writes stay accepted.

## Merge readers

Use `ChannelMerge.MergeMany(readers, new BoundedChannelOptions(0), token)`
for a direct handoff to a consumer. Drain the returned reader with
`ReadAllAsync(token)` while the pumps run. Each input keeps its own order.
Cancel the token when abandoning the merged reader so blocked pumps can exit.
