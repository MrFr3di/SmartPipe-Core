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

Console.WriteLine("CONSUMER_OK channels-direct");
return 0;
