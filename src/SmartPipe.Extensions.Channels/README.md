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
