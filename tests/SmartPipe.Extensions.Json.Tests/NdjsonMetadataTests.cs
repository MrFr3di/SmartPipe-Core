using System.Text.Json;
using System.Text.Json.Serialization;
using SmartPipe.Core;
using SmartPipe.Extensions.Json;

namespace SmartPipe.Extensions.Tests;

public sealed class NdjsonMetadataTests
{
    [Fact]
    public async Task SingleTypeMetadataAndBorrowedStreams_RoundTripWithoutListContract()
    {
        Assert.Null(ItemOnlyContext.Default.GetTypeInfo(typeof(List<DefinitionItem>)));
        await using var input = new MemoryStream("{\"Id\":42}\r\n"u8.ToArray());
        await using var output = new MemoryStream();
        var definition = JsonPipelineDefinitionBuilder.FromNdjsonStream(new("import"),
                PipelineStream.WithOwnership(_ => ValueTask.FromResult<Stream>(input), StreamOwnership.Borrowed),
                ItemOnlyContext.Default.DefinitionItem)
            .ToNdjsonStream(PipelineStream.WithOwnership(_ => ValueTask.FromResult<Stream>(output),
                StreamOwnership.Borrowed), ItemOnlyContext.Default.DefinitionItem);

        var metrics = await definition.ConsumeAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, metrics.ItemsProcessed);
        Assert.True(input.CanRead);
        Assert.True(output.CanWrite);
        Assert.Equal("{\"Id\":42}\n"u8.ToArray(), output.ToArray());
    }

    [Fact]
    public async Task OversizedRecord_FailsAtConfiguredLimitAndReleasesOwnedInput()
    {
        var input = new MemoryStream("{\"Id\":1}\n"u8.ToArray());
        var definition = JsonPipelineDefinitionBuilder.FromNdjsonStream(new("small"),
            _ => ValueTask.FromResult<Stream>(input), ItemOnlyContext.Default.DefinitionItem,
            new JsonFileSourceOptions { MaxRecordSizeBytes = 7 }).Build();
        await Assert.ThrowsAsync<JsonException>(() => definition.CountAsync(TestContext.Current.CancellationToken));
        Assert.False(input.CanRead);
    }

    [Theory]
    [InlineData(JsonFileFormat.Array)]
    [InlineData(JsonFileFormat.BatchJsonLines)]
    public void ConflictingFormat_IsRejectedBeforeActivation(JsonFileFormat format)
    {
        Assert.Throws<ArgumentException>(() => JsonPipelineComponents.NdjsonStreamSource(
            _ => throw new InvalidOperationException(), ItemOnlyContext.Default.DefinitionItem,
            new JsonFileSourceOptions { Format = format }));
    }
}

[JsonSerializable(typeof(DefinitionItem))]
internal sealed partial class ItemOnlyContext : JsonSerializerContext;
