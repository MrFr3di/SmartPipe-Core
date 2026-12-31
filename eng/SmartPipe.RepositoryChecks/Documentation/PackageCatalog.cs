using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;
using SmartPipe.RepositoryChecks.Consumers;
using SmartPipe.RepositoryChecks.PackageGraph;

namespace SmartPipe.RepositoryChecks.Documentation;

internal sealed record PackageCatalogEntry(
    string Id,
    string Purpose,
    string Lifecycle,
    string AotContract,
    string[] Dependencies,
    string[] EntryPoints,
    string[] ApiFiles,
    string Readme,
    string Scenario,
    string ExampleProject,
    string Example,
    ConsumerMode ExampleMode,
    string? ExpectedDiagnostic = null);

internal sealed record PackageCatalog(
    int SchemaVersion,
    string TargetFramework,
    string VersionSource,
    PackageCatalogEntry[] Packages);

[JsonSourceGenerationOptions(
    AllowDuplicateProperties = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(PackageCatalog))]
internal partial class PackageCatalogJsonContext : JsonSerializerContext;

internal static class PackageCatalogVerifier
{
    internal const string CatalogPath = "docs/reference/packages.json";

    public static async Task VerifyAsync(
        string root,
        PackageGraphDocument graph,
        ICollection<DocumentationViolation> violations,
        CancellationToken ct)
    {
        try
        {
            var bytes = await File.ReadAllBytesAsync(Path.Combine(root, CatalogPath), ct).ConfigureAwait(false);
            var catalog = JsonSerializer.Deserialize(bytes, PackageCatalogJsonContext.Default.PackageCatalog)
                ?? throw new JsonException();
            var scenarios = await new ConsumerScenarioLoader()
                .LoadAsync(root, "eng/consumer-scenarios.json", graph, ct).ConfigureAwait(false);
            Validate(root, graph, scenarios, catalog, violations);
        }
        catch (JsonException)
        {
            violations.Add(new("SPDOC020", CatalogPath, "catalog must be valid JSON matching the package catalog schema"));
        }
        catch (IOException)
        {
            violations.Add(new("SPDOC020", CatalogPath, "catalog or a required source file is missing or unreadable"));
        }
        catch (XmlException)
        {
            violations.Add(new("SPDOC020", CatalogPath, "consumer project must be valid XML"));
        }
    }

    internal static void Validate(
        string root,
        PackageGraphDocument graph,
        ConsumerScenarioDocument scenarios,
        PackageCatalog catalog,
        ICollection<DocumentationViolation> violations)
    {
        void Report(string rule) => violations.Add(new("SPDOC020", CatalogPath, rule));

        if (catalog.SchemaVersion != 1 || catalog.TargetFramework != "net10.0"
            || catalog.VersionSource != "eng/SmartPipe.Versions.props" || !File.Exists(Path.Combine(root, catalog.VersionSource)))
            Report("catalog schema, target framework or version source is incorrect");

        var published = graph.Packages.Where(p => p.Lifecycle != PackageLifecycle.Planned)
            .ToDictionary(p => p.Id, StringComparer.Ordinal);
        foreach (var entry in catalog.Packages)
        {
            if (entry is null || !published.Remove(entry.Id, out var package))
            {
                Report("each active or facade package must occur exactly once without extra entries");
                continue;
            }

            var dependencies = package.CurrentDependencies.RequiredSmartPipePackages
                .Concat(package.CurrentDependencies.AllowedSmartPipePackages).Distinct(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(entry.Purpose)
                || entry.Readme != DocumentationVerificationService.PackageReadmePath(package)
                || entry.Lifecycle != DocumentationVerificationService.Lifecycle(package.Lifecycle)
                || entry.AotContract != DocumentationVerificationService.AotContract(package.AotContract)
                || !entry.Dependencies.SequenceEqual(dependencies, StringComparer.Ordinal))
                Report($"package facts or README for {entry.Id} disagree with the package reference");

            var project = Path.GetDirectoryName(package.ProjectPath)!.Replace('\\', '/');
            string[] manifests = [$"{project}/PublicAPI.Shipped.txt", $"{project}/PublicAPI.Unshipped.txt"];
            if (!entry.ApiFiles.SequenceEqual(manifests, StringComparer.Ordinal))
                Report($"incorrect API manifest paths for {entry.Id}");

            // Resolve files from validated project and scenario paths, never from arbitrary catalog paths.
            var types = manifests.SelectMany(file => File.ReadLines(Path.Combine(root, file)))
                .Where(line => line.StartsWith("SmartPipe.", StringComparison.Ordinal)
                    && !line.Contains(" -> ", StringComparison.Ordinal))
                .ToHashSet(StringComparer.Ordinal);
            if (entry.EntryPoints.Length == 0 || !entry.EntryPoints.All(types.Contains)
                || entry.EntryPoints.Distinct(StringComparer.Ordinal).Count() != entry.EntryPoints.Length)
                Report($"entry points for {entry.Id} must be unique public types in its API manifests");

            var scenario = scenarios.Scenarios.FirstOrDefault(s => s.Id == entry.Scenario);
            if (scenario is null || !package.ConsumerScenarios.Contains(entry.Scenario)
                || !scenario.PackageIds.Contains(entry.Id) || scenario.Mode == ConsumerMode.BinaryCompatibility
                || entry.ExampleMode != scenario.Mode
                || entry.ExpectedDiagnostic != scenario.ExpectedPublishDiagnostic?.Code
                || entry.ExampleProject != scenario.TemplatePath
                || !entry.Example.EndsWith(".cs", StringComparison.Ordinal)
                || entry.Example.Contains('\\')
                || Path.GetDirectoryName(entry.Example)?.Replace('\\', '/') != Path.GetDirectoryName(scenario.TemplatePath)?.Replace('\\', '/')
                || !File.Exists(Path.Combine(root, entry.Example))
                || !IncludesSource(Path.Combine(root, scenario.TemplatePath), Path.GetFileName(entry.Example)))
                Report($"example for {entry.Id} must be a C# source in its registered consumer scenario");
        }

        foreach (var package in published.Keys)
            Report($"missing package {package}");
    }

    // The HTTP applications share a directory and explicitly list their own sources.
    private static bool IncludesSource(string project, string file)
    {
        var xml = XDocument.Load(project);
        var compile = xml.Descendants("Compile");
        if (compile.Any(item => (string?)item.Attribute("Remove") == file))
            return false;
        return !xml.Descendants("EnableDefaultCompileItems").Any(value =>
                value.Value.Trim().Equals("false", StringComparison.OrdinalIgnoreCase))
            || compile.Any(item => (string?)item.Attribute("Include") == file);
    }
}
