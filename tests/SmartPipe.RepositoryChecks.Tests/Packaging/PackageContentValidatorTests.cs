using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using SmartPipe.RepositoryChecks.NuGet;
using SmartPipe.RepositoryChecks.PackageGraph;
using SmartPipe.RepositoryChecks.Packaging;
using SmartPipe.RepositoryChecks.Tests.NuGet;

namespace SmartPipe.RepositoryChecks.Tests.Packaging;

public sealed class PackageContentValidatorTests
{
    [Theory]
    [InlineData("identity", "SPMETA001")]
    [InlineData("description", "SPMETA002")]
    [InlineData("authors", "SPMETA003")]
    [InlineData("repository", "SPMETA004")]
    [InlineData("readme", "SPMETA005")]
    [InlineData("release-notes", "SPMETA006")]
    [InlineData("stale-release-notes", "SPMETA006")]
    [InlineData("prefix-only-release-notes", "SPMETA006")]
    [InlineData("subversion-release-notes", "SPMETA006")]
    [InlineData("required-content", "SPMETA007")]
    [InlineData("source-content", "SPMETA008")]
    [InlineData("unexpected-tfm", "SPMETA009")]
    [InlineData("missing-symbols", "SPMETA010")]
    public async Task MetadataMutationProducesStableDiagnostic(string mutation, string code)
    {
        var metadata = Metadata();
        var mode = PackageGraphMode.Current;
        var symbolPath = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.snupkg");
        metadata = mutation switch
        {
            "identity" => metadata with { Snapshot = metadata.Snapshot with { Id = "Wrong" } },
            "description" => metadata with { Description = "short" },
            "authors" => metadata with { Authors = "Other" },
            "repository" => metadata with { RepositoryCommit = "bad" },
            "readme" => metadata with { Readme = "other.md" },
            "release-notes" => metadata with { ReleaseNotes = null },
            "stale-release-notes" => metadata with { ReleaseNotes = "SmartPipe 2.1.2 historical notes." },
            "prefix-only-release-notes" => metadata with { ReleaseNotes = "SmartPipe 2.2.00 servicing notes." },
            "subversion-release-notes" => metadata with { ReleaseNotes = "SmartPipe 2.2.0.1 servicing notes." },
            "source-content" => WithFiles(metadata, "src/Foo.cs"),
            "unexpected-tfm" => WithFiles(metadata, "lib/net9.0/SmartPipe.Core.dll"),
            _ => metadata,
        };
        if (mutation is "release-notes" or "stale-release-notes" or "prefix-only-release-notes" or "subversion-release-notes") mode = PackageGraphMode.Release;
        var errors = await new PackageContentValidator().ValidateAsync(Node(), "2.2.0", metadata, symbolPath, mode, TestContext.Current.CancellationToken);
        Assert.Contains(errors, x => x.Code == code);
    }

    [Fact]
    public async Task ReleaseNotes_AcceptPrereleaseSuffixWithMatchingStableCore()
    {
        var metadata = Metadata() with { ReleaseNotes = "SmartPipe 2.2.0-rc.1 servicing notes." };
        var symbolsPath = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.snupkg");

        var violations = await new PackageContentValidator().ValidateAsync(
            Node(), "2.2.0", metadata, symbolsPath, PackageGraphMode.Release, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(violations, violation => violation.Code == "SPMETA006");
    }

    [Theory]
    [InlineData("2.4.0-rc.1", "main", "2.4.0", false)]
    [InlineData("2.4.0", "ffffffffffffffffffffffffffffffffffffffff", "2.4.0", false)]
    [InlineData("2.4.0-rc.1", null, "2.3.1", false)]
    [InlineData("2.4.0-rc.1", null, "2.4.0", true)]
    [InlineData("2.4.0", null, "2.4.0", true)]
    public async Task ReleaseNotes_240LinksToPackagedRevision(string version, string? revision, string page, bool valid)
    {
        var metadata = Metadata();
        var link = $"{metadata.RepositoryUrl}/blob/{revision ?? metadata.RepositoryCommit}/docs/releases/{page}.md";
        metadata = metadata with
        {
            Snapshot = metadata.Snapshot with { Version = version },
            ReleaseNotes = $"SmartPipe.Core 2.4.0 — Streaming updates. {link}"
        };
        var symbolsPath = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.snupkg");
        var violations = await new PackageContentValidator().ValidateAsync(
            Node(), version, metadata, symbolsPath, PackageGraphMode.Release, TestContext.Current.CancellationToken);

        Assert.Equal(valid, violations.All(violation => violation.Code != "SPMETA006"));
    }

    [Fact]
    public async Task SymbolNuspecIdentityIsParsedStructurally()
    {
        using var symbols = SyntheticNuGetPackage.Create(packageId: "symbols", version: "1.0.0", nuspecPath: "SmartPipe.Core.nuspec",
            nuspec: Nuspec("Wrong.Id", "2.2.0", "0000000000000000000000000000000000000000") + "<!-- <id>SmartPipe.Core</id> -->",
            entries: [("lib/net10.0/SmartPipe.Core.pdb", Encoding.UTF8.GetBytes("not-portable"))]);
        var errors = await new PackageContentValidator().ValidateAsync(Node(), "2.2.0", Metadata(), symbols.Path, PackageGraphMode.Current, TestContext.Current.CancellationToken);
        Assert.Contains(errors, x => x.Code == "SPMETA011");
    }

    [Theory]
    [InlineData(null, "SPMETA013")]
    [InlineData("{", "SPMETA013")]
    [InlineData("{}", "SPMETA013")]
    [InlineData("""{"documents":[]}""", "SPMETA013")]
    [InlineData("""{"documents":{}}""", "SPMETA013")]
    [InlineData("""{"documents":{"/_/*":null}}""", "SPMETA013")]
    [InlineData("""{"documents":{"/_/*":"relative/path"}}""", "SPMETA013")]
    [InlineData("""{"documents":{"/home/example/*":"https://example.org/repo/*"}}""", "SPMETA014")]
    [InlineData("""{"documents":{"C:/Users/example/*":"https://example.org/repo/*","/_/*":"https://example.org/repo/0000000000000000000000000000000000000000/*"}}""", "SPMETA014")]
    [InlineData("""{"documents":{"C:\\Users\\example\\*":"https://example.org/repo/*"}}""", "SPMETA014")]
    [InlineData("""{"documents":{"/home/example/*":"https://example.org/repo/*"},"documents":{"/_/*":"https://example.org/repo/0000000000000000000000000000000000000000/*"}}""", "SPMETA013")]
    [InlineData("""{"documents":{"/_/*":"https://example.org/a/*","/_/*":"https://example.org/b/*"}}""", "SPMETA013")]
    [InlineData("""{"documents":{"/_/*":"https://raw.githubusercontent.com/MrFr3di/SmartPipe-Core/main/*"}}""", "SPMETA021")]
    [InlineData("""{"documents":{"/_/*":"https://raw.githubusercontent.com/MrFr3di/SmartPipe-Core/1111111111111111111111111111111111111111/*"}}""", "SPMETA021")]
    public async Task InvalidSourceLinkProducesStableDiagnostic(string? sourceLink, string code)
    {
        var pdb = CreatePortablePdb(new BlobContentId(Guid.NewGuid(), 1), sourceLink);
        using var symbols = SyntheticNuGetPackage.Create(
            packageId: "symbols",
            version: "1.0.0",
            nuspecPath: "SmartPipe.Core.nuspec",
            nuspec: Nuspec("SmartPipe.Core", "2.2.0", "0000000000000000000000000000000000000000"),
            entries: [("lib/net10.0/SmartPipe.Core.pdb", pdb)]);

        var errors = await new PackageContentValidator().ValidateAsync(
            Node(), "2.2.0", Metadata(), symbols.Path, PackageGraphMode.Current, TestContext.Current.CancellationToken);

        Assert.Contains(errors, x => x.Code == code);
        Assert.DoesNotContain(errors, x => x.Path?.Contains("example", StringComparison.Ordinal) == true
            || x.Rule.Contains("example", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReleaseSourceLinkRequiresTheOfficialRepositoryEvenWhenTheRevisionMatches()
    {
        var metadata = Metadata();
        var pdb = CreatePortablePdb(new BlobContentId(Guid.NewGuid(), 1),
            ValidSourceLink.Replace("MrFr3di/", "another-owner/", StringComparison.Ordinal));
        using var symbols = SyntheticNuGetPackage.Create(version: "2.2.0",
            nuspec: Nuspec("SmartPipe.Core", "2.2.0", metadata.RepositoryCommit),
            entries: [("lib/net10.0/SmartPipe.Core.pdb", pdb)]);
        var validator = new PackageContentValidator();

        var local = await validator.ValidateAsync(Node(), "2.2.0", metadata, symbols.Path, PackageGraphMode.Current, TestContext.Current.CancellationToken);
        var release = await validator.ValidateAsync(Node(), "2.2.0", metadata, symbols.Path, PackageGraphMode.Release, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(local, x => x.Code == "SPMETA021");
        Assert.Contains(release, x => x.Code == "SPMETA021");
    }

    [Theory]
    [InlineData("matching", null)]
    [InlineData("guid", "SPMETA019")]
    [InlineData("stamp", "SPMETA019")]
    [InlineData("age", "SPMETA015")]
    [InlineData("duplicate", "SPMETA015")]
    [InlineData("nonportable", "SPMETA015")]
    [InlineData("checksum", "SPMETA020")]
    [InlineData("missing-checksum", "SPMETA015")]
    [InlineData("duplicate-checksum", "SPMETA015")]
    [InlineData("unknown-algorithm", "SPMETA015")]
    public async Task SymbolsMustMatchTheAssemblyDebugDirectory(string mutation, string? expectedCode)
    {
        var id = new BlobContentId(Guid.NewGuid(), 0x81234567);
        var debug = new DebugDirectoryBuilder();
        debug.AddReproducibleEntry();
        debug.AddCodeViewEntry("SmartPipe.Core.pdb", id,
            portablePdbVersion: mutation == "nonportable" ? (ushort)0 : (ushort)0x0100,
            age: mutation == "age" ? 2 : 1);
        if (mutation == "duplicate")
            debug.AddCodeViewEntry("SmartPipe.Core.pdb", id, 0x0100);
        // The compiler computes the deterministic checksum before writing the PDB ID.
        var checksum = SHA256.HashData(CreatePortablePdb(default));
        if (mutation == "checksum")
            checksum[0] ^= 1;
        if (mutation != "missing-checksum")
            debug.AddPdbChecksumEntry(mutation == "unknown-algorithm" ? "unknown" : "SHA256", [.. checksum]);
        if (mutation == "duplicate-checksum")
            debug.AddPdbChecksumEntry("SHA256", [.. checksum]);
        var assembly = SyntheticNuGetPackage.CreateManagedAssembly("SmartPipe.Core", new Version(2, 2, 0), debugDirectory: debug);
        const string dllPath = "lib/net10.0/SmartPipe.Core.dll";
        using var package = SyntheticNuGetPackage.Create(version: "2.2.0", entries: [(dllPath, assembly)]);
        var metadata = WithFiles(Metadata() with { PackagePath = package.Path },
            dllPath, "lib/net10.0/SmartPipe.Core.xml", "SmartPipe.Core.nuspec", "README.md", "icon.png", "_rels/.rels", "[Content_Types].xml");

        var pdbId = mutation switch
        {
            "guid" => new BlobContentId(Guid.NewGuid(), id.Stamp),
            "stamp" => new BlobContentId(id.Guid, id.Stamp + 1),
            _ => id,
        };
        using var symbols = SyntheticNuGetPackage.Create(version: "2.2.0",
            nuspec: Nuspec("SmartPipe.Core", "2.2.0", metadata.RepositoryCommit),
            entries: [("lib/net10.0/SmartPipe.Core.pdb", CreatePortablePdb(pdbId))]);

        var errors = await new PackageContentValidator().ValidateAsync(
            Node(), "2.2.0", metadata, symbols.Path, PackageGraphMode.Release, TestContext.Current.CancellationToken);

        if (expectedCode is null)
            Assert.Empty(errors);
        else
            Assert.Equal(expectedCode, Assert.Single(errors).Code);
    }

    private const string ValidSourceLink = """{"documents":{"/_/*":"https://raw.githubusercontent.com/MrFr3di/SmartPipe-Core/0000000000000000000000000000000000000000/*"}}""";

    private static byte[] CreatePortablePdb(BlobContentId id, string? sourceLink = ValidSourceLink)
    {
        var module = new MetadataBuilder();
        var handle = module.AddModule(0, module.GetOrAddString("SmartPipe.Core.dll"), default, default, default);
        var metadata = new MetadataBuilder();
        if (sourceLink is not null)
        {
            var kind = metadata.GetOrAddGuid(new Guid("CC110556-A091-4D38-9FEC-25AB9A351A6A"));
            metadata.AddCustomDebugInformation(handle, kind, metadata.GetOrAddBlob(Encoding.UTF8.GetBytes(sourceLink)));
        }
        var pdb = new PortablePdbBuilder(metadata, module.GetRowCounts(), default, _ => id);
        var blob = new BlobBuilder();
        pdb.Serialize(blob);
        return blob.ToArray();
    }

    private static PackageMetadata Metadata() => new(
        "unused.nupkg",
        new NuGetPackageSnapshot
        {
            Id = "SmartPipe.Core",
            Version = "2.2.0",
            Assets = new PackageAssetSnapshot { PackageId = "SmartPipe.Core", Version = "2.2.0", Files = [], Assemblies = [] },
            Dependencies = new PackageDependencySnapshot { PackageId = "SmartPipe.Core", Version = "2.2.0", Groups = [] },
        },
        "A package-specific description for SmartPipe Core.", "SmartPipe", "Copyright SmartPipe 2026", "MIT",
        "https://github.com/MrFr3di/SmartPipe-Core", "git", "0000000000000000000000000000000000000000",
        "README.md", "icon.png", "smartpipe core", "SmartPipe 2.2.0 servicing notes.");

    private static PackageMetadata WithFiles(PackageMetadata metadata, params string[] files) => metadata with
    {
        Snapshot = metadata.Snapshot with { Assets = metadata.Snapshot.Assets with { Files = files.Select(path => new PackageFileSnapshot { Path = path, UncompressedLength = 1, Sha256 = new string('0', 64), Category = "other" }).ToArray() } },
    };

    private static PackageNode Node()
    {
        var policy = new DependencyPolicy { RequiredSmartPipePackages = [], AllowedSmartPipePackages = [], AllowedExternalPackages = [], ForbiddenPackagePatterns = [] };
        return new() { Id = "SmartPipe.Core", ProjectPath = "src/SmartPipe.Core/SmartPipe.Core.csproj", Lifecycle = PackageLifecycle.Active, ActivationEpic = "existing", ScaffoldKind = null, PublishOrder = 1, BaselineVersion = "2.1.2", AotContract = PackageAotContract.Full, CurrentDependencies = policy, ReleaseDependencies = policy, TemporaryAllowances = [], ConsumerScenarios = [] };
    }

    private static string Nuspec(string id, string version, string commit) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata>
        <id>{id}</id><version>{version}</version><authors>SmartPipe</authors><description>symbols</description>
        <repository type="git" url="https://github.com/MrFr3di/SmartPipe-Core" commit="{commit}" />
        </metadata></package>
        """;
}
