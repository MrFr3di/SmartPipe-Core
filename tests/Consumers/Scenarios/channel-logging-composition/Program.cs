using System.Threading.Channels;
using SmartPipe.Consumer.ChannelLogging;
using SmartPipe.Core;
using SmartPipe.Extensions;
using SmartPipe.Extensions.Sinks;
using SmartPipe.Extensions.Transforms;

const string Payload = "private-order-42";
using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
var input = Channel.CreateBounded<string?>(2);
await input.Writer.WriteAsync(null, limit.Token);
await input.Writer.WriteAsync(Payload, limit.Token);
input.Writer.Complete();

var logger = new Capture(Payload);
var accepted = new List<string>();
var pipeline = ChannelPipeline.FromChannel(new("orders"), () => input.Reader)
    .WhereNotNull(new("present"))
    .Tap(new("count"), accepted.Add)
    .WithRuntimeOptions(new PipelineRuntimeOptions { InputCapacity = 1, OutputCapacity = 1 })
    .To(PipelineComponent.RuntimeOwned<IPipelineSink<string>>(
        (_, _) => ValueTask.FromResult<IPipelineSink<string>>(new LoggerSink<string>(logger))));

var metrics = await pipeline.ConsumeAsync(limit.Token);
if (metrics.ItemsProcessed != 1 || metrics.ItemsFiltered != 1 || metrics.ItemsFailed != 0 ||
    metrics.ItemsDropped != 0 || metrics.OutputItemsDropped != 0 || accepted is not [Payload] ||
    logger.Writes != 1 || logger.ContainsPayload)
    return 1;

Console.WriteLine("CONSUMER_OK channel-logging-composition");
return 0;
