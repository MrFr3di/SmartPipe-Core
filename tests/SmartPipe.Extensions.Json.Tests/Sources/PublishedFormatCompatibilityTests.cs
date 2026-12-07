using System.Text.Json;
using System.Text.Json.Serialization;
using SmartPipe.Core;
using SmartPipe.Extensions.Selectors;
using Xunit;

namespace SmartPipe.Extensions.Tests.Sources;

public sealed class PublishedFormatCompatibilityTests
{
    [Theory]
    [InlineData(JsonFileFormat.Array)]
    [InlineData(JsonFileFormat.Ndjson)]
    [InlineData(JsonFileFormat.BatchJsonLines)]
    public async Task PublishedFiles_ReadWithReflectionAndGeneratedMetadata(JsonFileFormat format)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "PersistedFormats", $"{format}.json");
        var framing = new JsonFileSourceOptions { Format = format };
        var serializerOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter<PublishedFixtureState>(JsonNamingPolicy.CamelCase) },
        };
        var metadata = new PublishedFileJsonContext(new JsonSerializerOptions(serializerOptions));

        var reflection = await ReadAsync(new JsonFileSource<PublishedFixtureRow>(path, framing, serializerOptions, logger: null));
        var generated = await ReadAsync(new JsonFileSource<PublishedFixtureRow>(path, metadata.PublishedFixtureRow, metadata.ListPublishedFixtureRow, framing));

        Assert.Collection(generated,
            first => Assert.Equal((1, "café;\"quoted\"\nsecond", 2.5m, PublishedFixtureState.Accepted), Projection(first.Payload)),
            second => Assert.Equal((2, null, 0m, PublishedFixtureState.Pending), Projection(second.Payload)));
        Assert.Equal(reflection.Select(x => Projection(x.Payload)), generated.Select(x => Projection(x.Payload)));
    }

    [Fact]
    public async Task PublishedDeadLetter_ReplaysWithOriginalMetadataAndZeroTrace()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "PersistedFormats", "dead-letter.ndjson");
        var source = new DeadLetterSource<PublishedFixtureRow>(path, PublishedFileJsonContext.Default.PublishedFixtureRow);

        var replay = Assert.Single(await ReadAsync(source));

        Assert.Equal((1, "café;\"quoted\"\nsecond", 2.5m, PublishedFixtureState.Accepted), Projection(replay.Payload));
        Assert.Equal("fixture", replay.PipelineId);
        Assert.Equal("historical-run", replay.RunId);
        Assert.Equal(0UL, replay.TraceId);
        Assert.Equal("fixture-value", replay.Metadata.GetString("fixture-key"));
        Assert.Equal(new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero), replay.CreatedAtUtc);
    }

    private static (int, string?, decimal, PublishedFixtureState) Projection(PublishedFixtureRow row) =>
        (row.Id, row.Name, row.Score, row.State);

    private static async Task<List<ProcessingEnvelope<PublishedFixtureRow>>> ReadAsync(IPipelineSource<PublishedFixtureRow> source)
    {
        await using var owned = source;
        var ct = TestContext.Current.CancellationToken;
        var outputs = new List<ProcessingEnvelope<PublishedFixtureRow>>();
        await source.InitializeAsync(ct);
        await foreach (var item in source.ReadEnvelopesAsync(ct))
            outputs.Add(item);
        return outputs;
    }
}

internal sealed class PublishedFixtureRow
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public decimal Score { get; set; }
    public PublishedFixtureState State { get; set; }
}

internal enum PublishedFixtureState { Pending, Accepted }

[JsonSerializable(typeof(PublishedFixtureRow))]
[JsonSerializable(typeof(List<PublishedFixtureRow>))]
internal sealed partial class PublishedFileJsonContext : JsonSerializerContext;
