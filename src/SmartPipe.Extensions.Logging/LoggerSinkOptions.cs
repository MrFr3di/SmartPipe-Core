using System;

namespace SmartPipe.Extensions.Sinks;

/// <summary>Controls the payload exposure of <see cref="LoggerSink{T}"/>.</summary>
public sealed record LoggerSinkOptions<T>
{
    /// <summary>Gets the payload logging mode.</summary>
    public LoggerSinkPayloadMode PayloadMode { get; init; } = LoggerSinkPayloadMode.None;

    /// <summary>Gets whether the event includes the envelope trace identifier.</summary>
    public bool IncludeTraceId { get; init; } = true;

    /// <summary>Gets the formatter used when <see cref="PayloadMode"/> is formatted.</summary>
    public Func<T, string?>? Formatter { get; init; }

    /// <summary>Gets the maximum UTF-16 length of the logged projection. Truncation preserves surrogate pairs.</summary>
    public int MaximumFormattedPayloadLength { get; init; } = 1024;
}

/// <summary>Payload exposure modes for the logger sink.</summary>
public enum LoggerSinkPayloadMode
{
    /// <summary>Do not log the payload.</summary>
    None = 0,

    /// <summary>Log only the bounded string returned by the configured formatter.</summary>
    Formatted = 1,
}
