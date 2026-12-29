using System.Threading.Channels;
using SmartPipe.Extensions;

var first = Channel.CreateUnbounded<int>();
var second = Channel.CreateUnbounded<int>();
await first.Writer.WriteAsync(20);
await second.Writer.WriteAsync(22);
first.Writer.Complete();
second.Writer.Complete();

var values = new List<int>();
await foreach (var value in ChannelMerge.Merge(first.Reader, second.Reader).ReadAllAsync())
    values.Add(value);

if (values.Sum() != 42)
    return 1;

var input = Channel.CreateBounded<int>(1);
var output = Channel.CreateBounded<int>(1);
input.Writer.TryWrite(42);
input.Writer.Complete();
var definition = ChannelPipeline.FromChannel(new("forward"), () => input.Reader)
    .ToChannel(output.Writer);
using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
await definition.ForEachAsync(static (_, _) => throw new InvalidOperationException(), limit.Token);
if (!output.Reader.TryRead(out var answer) || answer != 42 || !output.Writer.TryComplete())
    return 1;

var left = Channel.CreateBounded<int>(2);
var right = Channel.CreateBounded<int>(1);
left.Writer.TryWrite(1);
left.Writer.TryWrite(2);
right.Writer.TryWrite(3);
left.Writer.Complete();
right.Writer.Complete();
var merged = ChannelMerge.MergeMany([left.Reader, right.Reader], new BoundedChannelOptions(0), limit.Token);
var items = await merged.ReadAllAsync(limit.Token).ToArrayAsync(limit.Token);
if (items.Length != 3 || !items.Where(item => item < 3).SequenceEqual([1, 2]) || !items.Contains(3))
    return 1;

// Wait for a pending send without accepting it. After cancellation the same
// destination must still be usable and must have no outstanding send.
using var stop = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
var source = Channel.CreateBounded<int>(1);
var destination = Channel.CreateBounded<int>(0);
source.Writer.TryWrite(7);
source.Writer.Complete();
var pending = ChannelPipeline.FromChannel(new("cancel"), () => source.Reader)
    .ToChannel(destination.Writer).ConsumeAsync(stop.Token);
if (!await destination.Reader.WaitToReadAsync(limit.Token))
    return 1;
await stop.CancelAsync();
try
{
    await pending.WaitAsync(limit.Token);
    return 1;
}
catch (OperationCanceledException) when (!limit.IsCancellationRequested)
{
    if (destination.Reader.TryRead(out _))
        return 1;
}

var next = destination.Reader.ReadAsync(limit.Token);
if (!destination.Writer.TryWrite(42) || await next != 42 || !destination.Writer.TryComplete())
    return 1;

Console.WriteLine("CONSUMER_OK channels-direct");
return 0;
