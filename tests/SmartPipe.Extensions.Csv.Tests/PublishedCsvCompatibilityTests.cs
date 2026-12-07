using System.Globalization;
using SmartPipe.Core;
using SmartPipe.Extensions.Selectors;

namespace SmartPipe.Extensions.Csv.Tests;

public sealed class PublishedCsvCompatibilityTests
{
    [Fact]
    public async Task PublishedLegacyFile_ReadsThroughLegacyAndStrictSources()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(AppContext.BaseDirectory, "PersistedFormats", "records.csv");
        var culture = CultureInfo.GetCultureInfo("fr-FR");
        await using var legacy = new CsvFileSource<PublishedRow>(path, ";", culture);
        await legacy.InitializeAsync(ct);
        var original = new List<(int, string?, decimal, PublishedState)>();
        await foreach (var item in legacy.ReadEnvelopesAsync(ct))
            original.Add(Projection(item.Payload));

        var key = new PipelineKey("published-csv");
        var definition = PipelineDefinitionBuilder.From(key, CsvPipelineComponents.FileSource<PublishedRow>(
            path, new CsvSourceOptions { Delimiter = ';', Culture = culture })).Build();
        await using var run = await definition.StartAsync(new PipelineActivationContext(key, Guid.NewGuid()), ct);
        var strict = new List<(int, string?, decimal, PublishedState)>();
        await foreach (var output in run.Outputs.ReadAllAsync(ct))
            strict.Add(Projection(Assert.IsType<ProcessingEnvelope<PublishedRow>>(output.Envelope).Payload));
        await run.Completion;

        Assert.Equal([(1, "café;\"quoted\"\nsecond", 2.5m, PublishedState.Accepted), (2, "", 0m, PublishedState.Pending)], strict);
        Assert.Equal(original, strict);
    }

    private static (int, string?, decimal, PublishedState) Projection(PublishedRow row) =>
        (row.Id, row.Name, row.Score, row.State);

    public sealed class PublishedRow
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public decimal Score { get; set; }
        public PublishedState State { get; set; }
    }

    public enum PublishedState { Pending, Accepted }
}
