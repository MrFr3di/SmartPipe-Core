using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using SmartPipe.RepositoryChecks.Serialization;

namespace SmartPipe.RepositoryChecks.Tests.Packaging;

[Trait("Category", "PackageInfrastructure")]
public sealed class ManifestSchemaParityTests
{
    [Fact]
    public void ConsumerManifest_RequiredPropertiesMatchExecutableModelInputs()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "eng/consumer-scenarios.json")));
        using var schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "eng/consumer-scenarios.schema.json")));
        var required = schema.RootElement.GetProperty("required").EnumerateArray().Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal);
        Assert.All(new[] { "schemaVersion", "requiredAtRelease", "scenarios" }, property => Assert.Contains(property, required));
        AssertSchemaMatches(
            schema.RootElement.GetProperty("$defs").GetProperty("scenario"),
            RepositoryChecksJsonContext.Default.ConsumerScenario,
            manifest.RootElement.GetProperty("scenarios"));
    }

    [Fact]
    public void PackageGraphSchema_RequiresEveryCanonicalGraphProperty()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "eng/package-graph.json")));
        using var schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "eng/package-graph.schema.json")));
        AssertSchemaMatches(
            schema.RootElement.GetProperty("$defs").GetProperty("package"),
            RepositoryChecksJsonContext.Default.PackageNode,
            manifest.RootElement.GetProperty("packages"));
    }

    private static void AssertSchemaMatches(JsonElement definition, JsonTypeInfo model, JsonElement entries)
    {
        var known = definition.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var required = definition.GetProperty("required").EnumerateArray().Select(p => p.GetString()!).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(known, model.Properties.Select(p => p.Name).ToHashSet(StringComparer.Ordinal));
        Assert.Equal(required, model.Properties.Where(p => p.IsRequired).Select(p => p.Name).ToHashSet(StringComparer.Ordinal));
        Assert.NotEmpty(entries.EnumerateArray());
        Assert.All(entries.EnumerateArray(), entry =>
        {
            var actual = entry.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            Assert.Subset(known, actual);
            Assert.Subset(actual, required);
        });
    }
}
