using Microsoft.Extensions.Logging;
using SmartPipe.Extensions.Sinks;

namespace SmartPipe.Consumer.ChannelLogging;

internal sealed class Capture(string payload) : ILogger<LoggerSink<string>>
{
    internal int Writes { get; private set; }
    internal bool ContainsPayload { get; private set; }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Information;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter)
    {
        Writes++;
        ContainsPayload |= formatter(state, exception).Contains(payload, StringComparison.Ordinal)
            || state is IEnumerable<KeyValuePair<string, object?>> fields
            && fields.Any(field => Equals(field.Value, payload));
    }
}
