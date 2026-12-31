using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using SmartPipe.RepositoryChecks.Infrastructure;
using SmartPipe.RepositoryChecks.NuGet;
using SmartPipe.RepositoryChecks.PackageGraph;

namespace SmartPipe.RepositoryChecks.Packaging;

internal sealed record PackageMetadataViolation(string Code, string PackageId, string Rule, string? Path = null);
internal sealed record PackageMetadataReport
{
    public required string Mode { get; init; }
    public required int Packages { get; init; }
    public required IReadOnlyList<PackageMetadataViolation> Violations { get; init; }
    public bool Success => Violations.Count == 0;
}

internal sealed class PackageContentValidator
{
    private readonly record struct SymbolReference(BlobContentId Id, PdbChecksumDebugDirectoryData Checksum);

    private const string RepositoryPath = "MrFr3di/SmartPipe-Core";
    private static readonly Guid SourceLinkKind = new("CC110556-A091-4D38-9FEC-25AB9A351A6A");
    private readonly NuGetPackageReaderOptions _options = new();

    public async Task<IReadOnlyList<PackageMetadataViolation>> ValidateAsync(
        PackageNode node,
        string version,
        PackageMetadata metadata,
        string snupkgPath,
        PackageGraphMode mode,
        CancellationToken ct)
    {
        var errors = new List<PackageMetadataViolation>();
        void Add(string code, string rule, string? path = null) =>
            errors.Add(new(code, node.Id, rule, path));

        ValidateMetadata(node, version, metadata, mode, Add);

        var files = metadata.Snapshot.Assets.Files
            .Select(static asset => asset.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        ValidateRequiredContent(node.Id, files, Add);
        ValidatePackageContent(node.Id, files, Add);

        var dllPath = $"lib/net10.0/{node.Id}.dll";
        var symbols = await ValidatePeAsync(metadata, dllPath, Add, ct).ConfigureAwait(false);
        await ValidateSymbolsAsync(
            node,
            version,
            snupkgPath,
            metadata.RepositoryCommit,
            mode,
            symbols,
            Add,
            ct).ConfigureAwait(false);
        return errors;
    }

    private static void ValidateMetadata(
        PackageNode node,
        string version,
        PackageMetadata metadata,
        PackageGraphMode mode,
        Action<string, string, string?> add)
    {
        if (metadata.Snapshot.Id != node.Id || metadata.Snapshot.Version != version)
            add("SPMETA001", $"identity must be {node.Id} {version}", null);
        if (metadata.Description.Length < 20
            || metadata.Description.Equals("Package Description", StringComparison.OrdinalIgnoreCase))
            add("SPMETA002", "description must be non-empty and package-specific", null);
        if (metadata.Authors != "SmartPipe"
            || metadata.Copyright.Length == 0
            || metadata.LicenseExpression != "MIT")
            add("SPMETA003", "authors/copyright/license metadata is invalid", null);
        if (metadata.RepositoryUrl != "https://github.com/" + RepositoryPath
            || metadata.RepositoryType != "git"
            || !IsCommit(metadata.RepositoryCommit))
            add("SPMETA004", "repository URL/type/40-hex commit is required", null);
        if (metadata.Readme != "README.md" || metadata.Icon != "icon.png" || metadata.Tags.Length == 0)
            add("SPMETA005", "readme/icon/tags metadata is invalid", null);
        if (mode == PackageGraphMode.Release)
        {
            var releaseCore = version.Split('-')[0];
            if (string.IsNullOrWhiteSpace(metadata.ReleaseNotes)
                || !ContainsExactReleaseCore(metadata.ReleaseNotes, releaseCore))
            {
                add("SPMETA006", $"release notes must be non-empty and name the current release core {releaseCore}", null);
            }
            else if (releaseCore == "2.4.0")
            {
                var link = $"{metadata.RepositoryUrl}/blob/{metadata.RepositoryCommit}/docs/releases/{releaseCore}.md";
                if (!metadata.ReleaseNotes.EndsWith(" " + link, StringComparison.Ordinal))
                    add("SPMETA006", $"release notes must end with the packaged revision's guide {link}", null);
            }
        }
    }

    private static bool ContainsExactReleaseCore(string notes, string versionCore)
    {
        var next = 0;
        while ((next = notes.IndexOf(versionCore, next, StringComparison.Ordinal)) >= 0)
        {
            var after = next + versionCore.Length;
            var boundedLeft = next == 0 || (!char.IsAsciiLetterOrDigit(notes[next - 1]) && notes[next - 1] != '.');
            var boundedRight = after == notes.Length || (!char.IsAsciiLetterOrDigit(notes[after]) && notes[after] != '.');
            if (boundedLeft && boundedRight)
                return true;

            next = after;
        }

        return false;
    }

    private static void ValidateRequiredContent(
        string packageId,
        IReadOnlySet<string> files,
        Action<string, string, string?> add)
    {
        var requiredFiles = new[]
        {
            "README.md",
            "icon.png",
            $"{packageId}.nuspec",
            $"lib/net10.0/{packageId}.dll",
            $"lib/net10.0/{packageId}.xml",
            "_rels/.rels",
            "[Content_Types].xml",
        };

        foreach (var required in requiredFiles.Where(required => !files.Contains(required)))
            add("SPMETA007", "required package content is missing", required);
    }

    private static void ValidatePackageContent(
        string packageId,
        IEnumerable<string> files,
        Action<string, string, string?> add)
    {
        foreach (var file in files)
        {
            var lower = file.ToLowerInvariant();
            if (IsForbiddenPackageContent(lower))
                add("SPMETA008", "forbidden source/test/obj/lock/local-path content", file);
            if (IsUnexpectedTargetPath(lower))
                add("SPMETA009", "unexpected TFM or RID", file);
            if (!IsAllowedPackagePath(packageId, file))
                add("SPMETA017", "package file is outside the exact content allowlist", file);
        }
    }

    private static bool IsForbiddenPackageContent(string path) =>
        path.EndsWith(".cs")
        || path.Contains("/obj/")
        || path.Contains("/tests/")
        || path.EndsWith(".tests.dll")
        || path.EndsWith(".test.dll")
        || path.EndsWith("packages.lock.json")
        || path.Contains(":\\");

    private static bool IsUnexpectedTargetPath(string path) =>
        (path.StartsWith("lib/") || path.StartsWith("runtimes/"))
        && !path.StartsWith("lib/net10.0/");

    private async Task<SymbolReference?> ValidatePeAsync(
        PackageMetadata metadata, string dllPath, Action<string, string, string?> add, CancellationToken ct)
    {
        var file = metadata.Snapshot.Assets.Files.SingleOrDefault(x => x.Path.Equals(dllPath, StringComparison.OrdinalIgnoreCase));
        if (file is null) return null;
        await using var stream = new FileStream(metadata.PackagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.RandomAccess);
        await NuGetArchiveSafetyReader.PreflightAsync(stream, _options, ct).ConfigureAwait(false);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var entry = NuGetArchiveSafetyReader.ValidateEntries(archive, _options).Single(x => x.Path.Equals(dllPath, StringComparison.OrdinalIgnoreCase));
        var bytes = await NuGetArchiveSafetyReader.ReadEntryAsync(entry, ct).ConfigureAwait(false);
        try
        {
            using var pe = new PEReader(new MemoryStream(bytes, false));
            var debug = pe.ReadDebugDirectory();
            var codeViews = debug.Where(x => x.Type == DebugDirectoryEntryType.CodeView).ToArray();
            var checksums = debug.Where(x => x.Type == DebugDirectoryEntryType.PdbChecksum).ToArray();
            if (!debug.Any(x => x.Type == DebugDirectoryEntryType.Reproducible)
                || codeViews.Length != 1 || !codeViews[0].IsPortableCodeView || checksums.Length != 1)
            {
                add("SPMETA015", "assembly requires a reproducible entry, one portable CodeView entry and one PDB checksum", dllPath);
                return null;
            }

            var codeView = pe.ReadCodeViewDebugDirectoryData(codeViews[0]);
            if (codeView.Age != 1)
            {
                add("SPMETA015", "portable CodeView age must be one", dllPath);
                return null;
            }

            var checksum = pe.ReadPdbChecksumDebugDirectoryData(checksums[0]);
            if (checksum.AlgorithmName is not ("SHA256" or "SHA384" or "SHA512"))
            {
                add("SPMETA015", "assembly has an unsupported PDB checksum algorithm", dllPath);
                return null;
            }

            // A portable PDB ID spans the CodeView payload and its PE debug directory entry.
            return new SymbolReference(new BlobContentId(codeView.Guid, codeViews[0].Stamp), checksum);
        }
        catch (BadImageFormatException)
        {
            add("SPMETA015", "assembly PE debug directory is invalid", dllPath);
            return null;
        }
    }

    private async Task ValidateSymbolsAsync(
        PackageNode node, string version, string snupkgPath, string commit, PackageGraphMode mode, SymbolReference? symbols,
        Action<string, string, string?> add, CancellationToken ct)
    {
        if (!File.Exists(snupkgPath)) { add("SPMETA010", "matching .snupkg is required", snupkgPath); return; }
        await using var stream = new FileStream(snupkgPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.RandomAccess);
        await NuGetArchiveSafetyReader.PreflightAsync(stream, _options, ct).ConfigureAwait(false);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var entries = NuGetArchiveSafetyReader.ValidateEntries(archive, _options);
        foreach (var entry in entries)
            if (!IsAllowedSymbolPath(node.Id, entry.Path)) add("SPMETA018", "symbol package file is outside the exact content allowlist", entry.Path);
        var nuspec = entries.SingleOrDefault(x => !x.Path.Contains('/') && x.Path.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
        if (nuspec is null) { add("SPMETA011", "symbol package requires one root nuspec", snupkgPath); return; }
        var nuspecBytes = await NuGetArchiveSafetyReader.ReadEntryAsync(nuspec, ct).ConfigureAwait(false);
        var symbolIdentity = await NuspecPackageReader.ReadAsync(nuspecBytes, ct).ConfigureAwait(false);
        var symbolCommit = ReadRepositoryCommit(nuspecBytes);
        if (!symbolIdentity.Id.Equals(node.Id, StringComparison.Ordinal) || !symbolIdentity.Version.Equals(version, StringComparison.Ordinal) || !symbolCommit.Equals(commit, StringComparison.Ordinal))
            add("SPMETA011", "symbol package identity/repository commit must match", nuspec.Path);
        var pdbPath = $"lib/net10.0/{node.Id}.pdb";
        var pdbEntry = entries.SingleOrDefault(x => x.Path.Equals(pdbPath, StringComparison.OrdinalIgnoreCase));
        if (pdbEntry is null) { add("SPMETA012", "matching portable PDB is required", pdbPath); return; }
        var bytes = await NuGetArchiveSafetyReader.ReadEntryAsync(pdbEntry, ct).ConfigureAwait(false);
        try
        {
            using var provider = MetadataReaderProvider.FromPortablePdbStream(new MemoryStream(bytes, false));
            var reader = provider.GetMetadataReader();
            if (reader.DebugMetadataHeader is not { } header)
            {
                add("SPMETA012", "portable PDB header is missing", pdbPath);
                return;
            }
            if (symbols is { } expected)
            {
                if (new BlobContentId(header.Id) != expected.Id)
                    add("SPMETA019", "portable PDB ID must match the assembly CodeView GUID and stamp", pdbPath);
                else if (!MatchesPdbChecksum(bytes, header, expected.Checksum))
                    add("SPMETA020", "portable PDB checksum must match the assembly debug directory", pdbPath);
            }

            ValidateSourceLink(reader, commit, mode, pdbPath, add);
        }
        catch (BadImageFormatException) { add("SPMETA012", "PDB must use portable format", pdbPath); }
    }

    private static void ValidateSourceLink(
        MetadataReader reader, string commit, PackageGraphMode mode, string pdbPath, Action<string, string, string?> add)
    {
        void InvalidMapping() => add("SPMETA013", "portable PDB must map the repository root in Source Link JSON", pdbPath);
        var links = reader.GetCustomDebugInformation(MetadataTokens.EntityHandle(0x00000001))
            .Where(handle => reader.GetGuid(reader.GetCustomDebugInformation(handle).Kind) == SourceLinkKind)
            .Take(2).ToArray();
        if (links.Length != 1)
        {
            InvalidMapping();
            return;
        }

        try
        {
            using var json = JsonDocument.Parse(reader.GetBlobBytes(reader.GetCustomDebugInformation(links[0]).Value),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("documents", out var documents)
                || documents.ValueKind != JsonValueKind.Object)
            {
                InvalidMapping();
                return;
            }

            var foundRoot = false;
            foreach (var mapping in documents.EnumerateObject())
            {
                if (IsLocalAbsoluteSourceRoot(mapping.Name))
                {
                    add("SPMETA014", "Source Link must not expose local absolute roots", pdbPath);
                    return;
                }
                if (mapping.Value.ValueKind != JsonValueKind.String
                    || !Uri.TryCreate(mapping.Value.GetString(), UriKind.Absolute, out var url)
                    || url.Scheme != Uri.UriSchemeHttps)
                {
                    InvalidMapping();
                    return;
                }

                // SmartPipe.Package.props maps the checkout root to /_/. Other roots can be submodules.
                if (!mapping.NameEquals("/_/*")) continue;
                foundRoot = true;
                // Local builds can point at a fork. Release symbols must resolve to the official source.
                var matchesSource = mode == PackageGraphMode.Release
                    ? url.OriginalString.Equals($"https://raw.githubusercontent.com/{RepositoryPath}/{commit}/*", StringComparison.OrdinalIgnoreCase)
                    : url.AbsolutePath.EndsWith($"/{commit}/*", StringComparison.OrdinalIgnoreCase);
                if (!matchesSource)
                    add("SPMETA021", "Source Link must point to the package repository commit", pdbPath);
            }
            if (!foundRoot) InvalidMapping();
        }
        catch (JsonException)
        {
            InvalidMapping();
        }
    }

    private static bool MatchesPdbChecksum(byte[] bytes, DebugMetadataHeader header, PdbChecksumDebugDirectoryData expected)
    {
        // Deterministic builds hash the portable PDB while its ID is still zero.
        // Keep the buffer intact for the metadata reader and avoid copying the whole PDB.
        using var hash = IncrementalHash.CreateHash(new HashAlgorithmName(expected.AlgorithmName));
        hash.AppendData(bytes.AsSpan(0, header.IdStartOffset));
        hash.AppendData(new byte[header.Id.Length]);
        hash.AppendData(bytes.AsSpan(header.IdStartOffset + header.Id.Length));
        return expected.Checksum.AsSpan().SequenceEqual(hash.GetHashAndReset());
    }

    private static bool IsCommit(string value) => value.Length == 40 && value.All(c => char.IsAsciiHexDigit(c));
    internal static bool IsAllowedPackagePath(string packageId, string path) =>
        path.Equals("README.md", StringComparison.OrdinalIgnoreCase)
        || path.Equals("icon.png", StringComparison.OrdinalIgnoreCase)
        || path.Equals($"{packageId}.nuspec", StringComparison.OrdinalIgnoreCase)
        || path.Equals($"lib/net10.0/{packageId}.dll", StringComparison.OrdinalIgnoreCase)
        || path.Equals($"lib/net10.0/{packageId}.xml", StringComparison.OrdinalIgnoreCase)
        || path.Equals("_rels/.rels", StringComparison.OrdinalIgnoreCase)
        || path.Equals("[Content_Types].xml", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("package/services/metadata/core-properties/", StringComparison.OrdinalIgnoreCase) && path.EndsWith(".psmdcp", StringComparison.OrdinalIgnoreCase);
    private static bool IsAllowedSymbolPath(string packageId, string path) =>
        path.Equals($"{packageId}.nuspec", StringComparison.OrdinalIgnoreCase)
        || path.Equals($"lib/net10.0/{packageId}.pdb", StringComparison.OrdinalIgnoreCase)
        || path.Equals("_rels/.rels", StringComparison.OrdinalIgnoreCase)
        || path.Equals("[Content_Types].xml", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("package/services/metadata/core-properties/", StringComparison.OrdinalIgnoreCase) && path.EndsWith(".psmdcp", StringComparison.OrdinalIgnoreCase);
    private static string ReadRepositoryCommit(byte[] nuspec)
    {
        var settings = new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = nuspec.Length };
        using var reader = System.Xml.XmlReader.Create(new MemoryStream(nuspec, false), settings);
        var document = System.Xml.Linq.XDocument.Load(reader, System.Xml.Linq.LoadOptions.None);
        var root = document.Root ?? throw new InvalidDataException("symbol nuspec root missing");
        var ns = root.Name.Namespace;
        var repositories = root.Element(ns + "metadata")?.Elements(ns + "repository").ToArray() ?? [];
        return repositories.Length == 1 && (string?)repositories[0].Attribute("commit") is { Length: > 0 } value
            ? value : throw new InvalidDataException("symbol nuspec repository commit missing or duplicate");
    }
    private static bool IsLocalAbsoluteSourceRoot(string value) =>
        // The package can be checked on a different OS from the producer.
        value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '\\' or '/'
        || value.StartsWith('\\')
        || value.StartsWith("/", StringComparison.Ordinal)
           && !value.Equals("/_/*", StringComparison.Ordinal);
}
