using Microsoft.Extensions.Logging.Abstractions;
using SmartPipe.Core;
using SmartPipe.Extensions.Sinks;

var logger = NullLogger<LoggerSink<int>>.Instance;
var envelope = ProcessingEnvelope<int>.Create(42);
await new LoggerSink<int>(logger).WriteAsync(envelope);
await new LoggerSink<int>(logger, new() { PayloadMode = LoggerSinkPayloadMode.None }).WriteAsync(envelope);

Console.WriteLine("CONSUMER_OK logging-direct");
