using System.Reflection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using SmartPipe.Core;
using SmartPipe.Extensions.Sinks;

namespace SmartPipe.Extensions.Logging.Tests;

public sealed class LoggerSinkContractTests
{
    [Theory]
    [InlineData("🙂", 1, "")]
    [InlineData("a🙂b", 2, "a")]
    [InlineData("a🙂b", 3, "a🙂")]
    public async Task TruncationPreservesSurrogatePairs(string value, int limit, string expected)
    {
        var logger = new CapturingLogger<LoggerSink<string>>();
        var sink = new LoggerSink<string>(logger, new()
        {
            PayloadMode = LoggerSinkPayloadMode.Formatted,
            MaximumFormattedPayloadLength = limit,
            Formatter = static text => text,
        });
        await sink.WriteAsync(ProcessingEnvelope<string>.Create(value), TestContext.Current.CancellationToken);
        Assert.Equal(expected, Assert.Single(logger.Entries).Properties["FormattedPayload"]);
    }

    [Fact]
    public async Task DefaultConstructorKeepsItsSignatureAndOmitsPayload()
    {
        var constructor = typeof(LoggerSink<string>).GetConstructor(
            [typeof(ILogger<LoggerSink<string>>)]);
        Assert.NotNull(constructor);
        Assert.Null(constructor!.GetCustomAttribute<ObsoleteAttribute>());

        var logger = new CapturingLogger<LoggerSink<string>>();
        var sink = new LoggerSink<string>(logger);
        await sink.WriteAsync(ProcessingEnvelope<string>.Create("raw payload", "pipeline", "run", 42), TestContext.Current.CancellationToken);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Equal(1000, entry.EventId.Id);
        Assert.Equal("SmartPipeItem", entry.EventId.Name);
        Assert.Equal((ulong)42, entry.Properties["TraceId"]);
        Assert.Equal(
            "Processed item [TraceId: {TraceId}] successfully.",
            entry.Properties["{OriginalFormat}"]);
        Assert.DoesNotContain("raw payload", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(entry.Properties, pair => pair.Value is "raw payload");
    }

    [Fact]
    public async Task SafeDefaultDoesNotCaptureRawPayloadAndPreservesTraceIdEventContract()
    {
        var logger = new CapturingLogger<LoggerSink<string>>();
        var sink = new LoggerSink<string>(logger, new LoggerSinkOptions<string>());
        await sink.WriteAsync(ProcessingEnvelope<string>.Create("secret payload", "pipeline", "run", 42), TestContext.Current.CancellationToken);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Equal(1000, entry.EventId.Id);
        Assert.Equal("SmartPipeItem", entry.EventId.Name);
        Assert.Equal((ulong)42, entry.Properties["TraceId"]);
        Assert.DoesNotContain("Value", entry.Properties.Keys);
        Assert.DoesNotContain("@Value", entry.Properties.Keys);
        Assert.DoesNotContain("secret payload", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoneWithTraceDisabledDoesNotInspectPayload()
    {
        var logger = new CapturingLogger<LoggerSink<ThrowingPayload>>();
        var sink = new LoggerSink<ThrowingPayload>(logger, new() { IncludeTraceId = false });

        await sink.WriteAsync(ProcessingEnvelope<ThrowingPayload>.Create(new()), TestContext.Current.CancellationToken);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(1000, entry.EventId.Id);
        Assert.Equal("SmartPipeItemWithoutTrace", entry.EventId.Name);
        Assert.Equal("{OriginalFormat}", Assert.Single(entry.Properties).Key);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultLoggingOmitsPayloadFromOpenTelemetryRecord(bool useExplicitOptions)
    {
        const string payload = "SP230_LOG_PAYLOAD_CANARY";
        var records = new List<LogRecord>();
        using var factory = LoggerFactory.Create(builder => builder.AddOpenTelemetry(options =>
        {
            options.IncludeFormattedMessage = true;
            options.IncludeScopes = true;
            options.ParseStateValues = true;
            options.AddInMemoryExporter(records);
        }));
        var logger = factory.CreateLogger<LoggerSink<string>>();
        var sink = useExplicitOptions ? new LoggerSink<string>(logger, new()) : new LoggerSink<string>(logger);
        using var scope = logger.BeginScope("test scope");

        await sink.WriteAsync(ProcessingEnvelope<string>.Create(payload, "pipeline", "run", 42), TestContext.Current.CancellationToken);

        var record = Assert.Single(records);
        Assert.Equal(1000, record.EventId.Id);
        Assert.Equal("SmartPipeItem", record.EventId.Name);
        Assert.DoesNotContain(payload, record.Body ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(payload, record.FormattedMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(record.Attributes!, pair => pair.Key is "Value" or "@Value" || pair.Value is payload);
        var scopes = new List<object?>();
        record.ForEachScope(static (loggedScope, captured) => captured.Add(loggedScope.Scope), scopes);
        Assert.Equal("test scope", Assert.Single(scopes));
    }

    [Fact]
    public async Task FormattedPayloadIsBoundedBeforeItIsLogged()
    {
        var formatterCalls = 0;
        var logger = new CapturingLogger<LoggerSink<string>>();
        var sink = new LoggerSink<string>(
            logger,
            new LoggerSinkOptions<string>
            {
                PayloadMode = LoggerSinkPayloadMode.Formatted,
                Formatter = payload =>
                {
                    formatterCalls++;
                    return payload;
                },
                MaximumFormattedPayloadLength = 5,
            });

        await sink.WriteAsync(ProcessingEnvelope<string>.Create("secret payload", "pipeline", "run", 42), TestContext.Current.CancellationToken);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(1, formatterCalls);
        Assert.Equal("secre", entry.Properties["FormattedPayload"]);
        Assert.DoesNotContain("Value", entry.Properties.Keys);
        Assert.DoesNotContain("@Value", entry.Properties.Keys);
        Assert.DoesNotContain("secret payload", entry.Message, StringComparison.Ordinal);
        Assert.Equal((ulong)42, entry.Properties["TraceId"]);
    }

    [Fact]
    public async Task FormattedSafeModeDoesNotExposeRawPayloadThroughStateOrMessage()
    {
        const string rawPayload = "secret payload";
        var logger = new CapturingLogger<LoggerSink<string>>();
        var sink = new LoggerSink<string>(
            logger,
            new LoggerSinkOptions<string>
            {
                PayloadMode = LoggerSinkPayloadMode.Formatted,
                Formatter = _ => "redacted",
            });

        await sink.WriteAsync(
            ProcessingEnvelope<string>.Create(rawPayload, "pipeline", "run", 42),
            TestContext.Current.CancellationToken);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal("redacted", entry.Properties["FormattedPayload"]);
        Assert.DoesNotContain("Value", entry.Properties.Keys);
        Assert.DoesNotContain("@Value", entry.Properties.Keys);
        Assert.DoesNotContain(rawPayload, entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(
            rawPayload,
            string.Join('|', entry.Properties.Values.Select(static value => value?.ToString() ?? string.Empty)),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task FormattedSafeModeWithoutTraceIdOmitsTraceMetadataAndPreservesEventMetadata()
    {
        var logger = new CapturingLogger<LoggerSink<string>>();
        var sink = new LoggerSink<string>(
            logger,
            new LoggerSinkOptions<string>
            {
                PayloadMode = LoggerSinkPayloadMode.Formatted,
                IncludeTraceId = false,
                Formatter = _ => "redacted",
            });

        await sink.WriteAsync(
            ProcessingEnvelope<string>.Create("secret payload", "pipeline", "run", 42),
            TestContext.Current.CancellationToken);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Equal(1000, entry.EventId.Id);
        Assert.Equal("SmartPipeItemFormattedWithoutTrace", entry.EventId.Name);
        Assert.DoesNotContain("TraceId", entry.Properties.Keys);
        Assert.Equal("redacted", entry.Properties["FormattedPayload"]);
        Assert.DoesNotContain("Value", entry.Properties.Keys);
        Assert.DoesNotContain("@Value", entry.Properties.Keys);
    }

    [Fact]
    public async Task FormatterIsNotInvokedWhenInformationIsDisabled()
    {
        var formatterCalls = 0;
        var logger = new CapturingLogger<LoggerSink<string>>(LogLevel.Warning);
        var sink = new LoggerSink<string>(
            logger,
            new LoggerSinkOptions<string>
            {
                PayloadMode = LoggerSinkPayloadMode.Formatted,
                Formatter = _ =>
                {
                    formatterCalls++;
                    return "formatted";
                },
            });

        await sink.WriteAsync(ProcessingEnvelope<string>.Create("secret payload"), TestContext.Current.CancellationToken);

        Assert.Equal(0, formatterCalls);
        Assert.Empty(logger.Entries);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(99)]
    public void ConstructorsRejectRemovedAndUndefinedModes(int mode)
    {
        var logger = new CapturingLogger<LoggerSink<string>>();
        Assert.Throws<ArgumentOutOfRangeException>(() => new LoggerSink<string>(
            logger,
            new LoggerSinkOptions<string> { PayloadMode = (LoggerSinkPayloadMode)mode }));
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public void ConstructorsRejectNullAndInvalidOptionsAtTheBoundary()
    {
        var logger = new CapturingLogger<LoggerSink<string>>();

        Assert.Throws<ArgumentNullException>(() => new LoggerSink<string>(null!));
        Assert.Throws<ArgumentNullException>(() => new LoggerSink<string>(logger, null!));
        Assert.Throws<ArgumentException>(() => new LoggerSink<string>(
            logger,
            new LoggerSinkOptions<string> { PayloadMode = LoggerSinkPayloadMode.Formatted }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LoggerSink<string>(
            logger,
            new LoggerSinkOptions<string> { MaximumFormattedPayloadLength = 0 }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("exact")]
    public async Task FormattedPayloadRetainsNullEmptyAndLengthBoundary(string? formatted)
    {
        var logger = new CapturingLogger<LoggerSink<string>>();
        var sink = new LoggerSink<string>(logger, new()
        {
            PayloadMode = LoggerSinkPayloadMode.Formatted,
            Formatter = _ => formatted,
            MaximumFormattedPayloadLength = 5,
        });

        await sink.WriteAsync(ProcessingEnvelope<string>.Create("input"), TestContext.Current.CancellationToken);

        Assert.Equal(formatted, Assert.Single(logger.Entries).Properties["FormattedPayload"]);
    }

    [Fact]
    public async Task FormatterFailurePropagatesWithoutLoggingSuccess()
    {
        var logger = new CapturingLogger<LoggerSink<string>>();
        var failure = new InvalidOperationException("formatter failure");
        var sink = new LoggerSink<string>(logger, new()
        {
            PayloadMode = LoggerSinkPayloadMode.Formatted,
            Formatter = _ => throw failure,
        });

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await sink.WriteAsync(ProcessingEnvelope<string>.Create("input"), TestContext.Current.CancellationToken));

        Assert.Same(failure, thrown);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public void FormattedPayloadLengthAcceptsRevisedUpperBoundAndRejectsValuesAboveIt()
    {
        const int revisedMaximum = 64 * 1024;
        var logger = new CapturingLogger<LoggerSink<string>>();

        var sink = new LoggerSink<string>(
            logger,
            new LoggerSinkOptions<string>
            {
                PayloadMode = LoggerSinkPayloadMode.Formatted,
                Formatter = _ => "redacted",
                MaximumFormattedPayloadLength = revisedMaximum,
            });

        Assert.NotNull(sink);
        Assert.Throws<ArgumentOutOfRangeException>(() => new LoggerSink<string>(
            logger,
            new LoggerSinkOptions<string>
            {
                PayloadMode = LoggerSinkPayloadMode.Formatted,
                Formatter = _ => "redacted",
                MaximumFormattedPayloadLength = revisedMaximum + 1,
            }));
    }

    private sealed class ThrowingPayload
    {
        public override string ToString() => throw new InvalidOperationException("Payload must not be formatted.");
    }

    private sealed class CapturingLogger<T>(LogLevel minimumLevel = LogLevel.Trace) : ILogger<T>
    {
        internal List<Entry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= minimumLevel;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var properties = state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
                : new Dictionary<string, object?>();

            Entries.Add(new Entry(
                logLevel,
                eventId,
                formatter(state, exception),
                properties));
        }

        internal sealed record Entry(
            LogLevel Level,
            EventId EventId,
            string Message,
            IReadOnlyDictionary<string, object?> Properties);
    }
}
