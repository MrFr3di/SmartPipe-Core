using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using SmartPipe.Core;
using SmartPipe.Extensions;
using SmartPipe.Extensions.Sinks;
using SmartPipe.Extensions.Transforms;

using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
var input = Channel.CreateBounded<string?>(2);
await input.Writer.WriteAsync(null, limit.Token);
await input.Writer.WriteAsync("private-order-42", limit.Token);
input.Writer.Complete();

var logger = new Capture();
var accepted = new List<string>();
var pipeline = ChannelPipeline.FromChannel(new("orders"), () => input.Reader)
    .WhereNotNull(new("present"))
    .Tap(new("count"), accepted.Add)
    .WithRuntimeOptions(new PipelineRuntimeOptions { InputCapacity = 1, OutputCapacity = 1 })
    .To(PipelineComponent.RuntimeOwned<IPipelineSink<string>>(
        (_, _) => ValueTask.FromResult<IPipelineSink<string>>(new LoggerSink<string>(logger))));

var metrics = await pipeline.ConsumeAsync(limit.Token);
if (metrics.ItemsProcessed != 1 || metrics.ItemsFiltered != 1 || metrics.ItemsFailed != 0 ||
    metrics.ItemsDropped != 0 || metrics.OutputItemsDropped != 0 || accepted is not ["private-order-42"] ||
    logger.Writes != 1 || logger.ContainsPayload)
    return 1;

Console.WriteLine("CONSUMER_OK channel-logging-composition");
return 0;

internal sealed class Capture : ILogger<LoggerSink<string>>
{
    internal int Writes { get; private set; }
    internal bool ContainsPayload { get; private set; }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Information;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter)
    {
        Writes++;
        ContainsPayload |= formatter(state, exception).Contains("private-order-42", StringComparison.Ordinal)
            || state is IEnumerable<KeyValuePair<string, object?>> fields
            && fields.Any(field => Equals(field.Value, "private-order-42"));
    }
}
