# SmartPipe.Extensions.Logging

Logging sinks for SmartPipe.Core.

## Installation

```bash
dotnet package add SmartPipe.Extensions.Logging
```

Starting with SmartPipe 2.3.0, `LoggerSink<T>(ILogger<LoggerSink<T>>)` emits
`SmartPipeItem` (1000) at Information level, with the envelope trace identifier
and no payload fields.

Use the options constructor to set an explicit payload projection.

```csharp
var sink = new LoggerSink<Order>(
    logger,
    new LoggerSinkOptions<Order>
    {
        PayloadMode = LoggerSinkPayloadMode.Formatted,
        Formatter = order => order.Status.ToString(),
    });
```

`Formatted` truncates the projection to `MaximumFormattedPayloadLength`
UTF-16 code units, preserves complete surrogate pairs at the boundary, and
calls the formatter only when Information logging is enabled. Choose values
that the application can safely disclose. Set `IncludeTraceId` to `false` to
omit the trace identifier.

SmartPipe 2.3.0 removes `UnsafeRaw` and rejects its former value `2`. Consumers
of the old event or `@Value` field must migrate to the new event and any explicit
`FormattedPayload` projection they adopt.
