using System.Text.Json;
using SmartPipe.RepositoryChecks.Consumers;
using SmartPipe.RepositoryChecks.Documentation;
using SmartPipe.RepositoryChecks.PackageGraph;

namespace SmartPipe.RepositoryChecks.Tests.Documentation;

public sealed class PackageCatalogTests
{
    [Fact]
    public async Task CatalogCoversPublishedPackagesOnly_AndRejectsCrossPackageDrift()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        var ct = TestContext.Current.CancellationToken;
        var graph = await new PackageGraphLoader().LoadAsync(root, "eng/package-graph.json", ct);
        var scenarios = await new ConsumerScenarioLoader().LoadAsync(root, "eng/consumer-scenarios.json", graph, ct);
        var bytes = await File.ReadAllBytesAsync(Path.Combine(root, PackageCatalogVerifier.CatalogPath), ct);
        var catalog = JsonSerializer.Deserialize(bytes, PackageCatalogJsonContext.Default.PackageCatalog)!;
        var issues = new List<DocumentationViolation>();
        PackageCatalogVerifier.Validate(root, graph, scenarios, catalog, issues);
        Assert.Empty(issues);

        // The two HTTP projects share a directory but compile different entry points.
        var http = catalog.Packages.Single(entry => entry.Id == "SmartPipe.Extensions.Http");
        var httpJson = catalog.Packages.Single(entry => entry.Id == "SmartPipe.Extensions.Http.Json");
        var wrongConsumer = catalog with
        {
            Packages = catalog.Packages.Select(entry =>
                entry == http ? entry with { Example = httpJson.Example } : entry).ToArray(),
        };
        PackageCatalogVerifier.Validate(root, graph, scenarios, wrongConsumer, issues);
        Assert.Contains(http.Id, Assert.Single(issues).Rule);
        issues.Clear();

        var guarded = catalog.Packages.First(entry => entry.ExpectedDiagnostic is not null);
        var missingDiagnostic = catalog with
        {
            Packages = catalog.Packages.Select(entry =>
                entry == guarded ? entry with { ExpectedDiagnostic = null } : entry).ToArray(),
        };
        PackageCatalogVerifier.Validate(root, graph, scenarios, missingDiagnostic, issues);
        Assert.Contains(guarded.Id, Assert.Single(issues).Rule);
        issues.Clear();

        var first = catalog.Packages[0];
        var second = catalog.Packages[1];
        var modified = catalog with
        {
            Packages = [
                first with
                {
                    AotContract = "invented",
                    EntryPoints = ["SmartPipe.Unknown"],
                    ApiFiles = second.ApiFiles,
                    Example = second.Example,
                },
                first,
                .. catalog.Packages.Skip(2),
            ],
        };
        PackageCatalogVerifier.Validate(root, graph, scenarios, modified, issues);
        Assert.All(issues, issue => Assert.Equal("SPDOC020", issue.Code));
        foreach (var detail in new[] { "package facts", "entry points", "manifest paths", "example", "exactly once", "missing package" })
            Assert.Contains(issues, issue => issue.Rule.Contains(detail, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"schemaVersion":1,"schemaVersion":2,"versionSource":"file","targetFramework":"net10.0","packages":[]}""")]
    [InlineData("""{"schemaVersion":1,"versionSource":"file","targetFramework":"net10.0","packages":null}""")]
    [InlineData("""{"schemaVersion":1,"versionSource":"file","targetFramework":"net10.0","packages":[],"extra":0}""")]
    [InlineData("""{"schemaVersion":1}""")]
    public void CatalogRejectsAmbiguousOrIncompleteJson(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, PackageCatalogJsonContext.Default.PackageCatalog));
}
