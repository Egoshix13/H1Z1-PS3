using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LoginServer.Compatibility;

/// <summary>
/// Loads the immutable target contract and refuses to boot over drifted packaged assets.
/// This is deliberately independent of game state: it runs before the first table is decoded.
/// </summary>
public static partial class CompatibilityBootstrap
{
    private const string TargetManifestFile = "target-manifest.json";
    private const string EvidenceCatalogFile = "evidence-catalog.json";
    private const string FeatureCatalogFile = "feature-catalog.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    public static CompatibilitySnapshot LoadAndVerify(string baseDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);

        string root = Path.GetFullPath(baseDirectory);
        string compatibilityDirectory = Path.Combine(root, "Compatibility");

        byte[] manifestBytes = ReadRequired(compatibilityDirectory, TargetManifestFile);
        byte[] evidenceBytes = ReadRequired(compatibilityDirectory, EvidenceCatalogFile);
        byte[] featureBytes = ReadRequired(compatibilityDirectory, FeatureCatalogFile);

        TargetManifest manifest = Deserialize<TargetManifest>(manifestBytes, TargetManifestFile);
        EvidenceCatalog evidence = Deserialize<EvidenceCatalog>(evidenceBytes, EvidenceCatalogFile);
        FeatureCatalog features = Deserialize<FeatureCatalog>(featureBytes, FeatureCatalogFile);

        ValidateManifest(manifest);
        ValidateEvidence(evidence);
        ValidateFeatures(features, evidence);

        IReadOnlyList<VerifiedAsset> verifiedAssets = VerifyPackagedAssets(root, manifest.ServerAssets);
        byte[] manifestIdentity = NormalizeUtf8Lf(manifestBytes, TargetManifestFile);
        byte[] evidenceIdentity = NormalizeUtf8Lf(evidenceBytes, EvidenceCatalogFile);
        byte[] featureIdentity = NormalizeUtf8Lf(featureBytes, FeatureCatalogFile);
        string manifestSha256 = Sha256(manifestIdentity);
        string evidenceSha256 = Sha256(evidenceIdentity);
        string featureSha256 = Sha256(featureIdentity);
        string contractSha256 = HashContract(manifestIdentity, evidenceIdentity, featureIdentity);
        BuildIdentity build = BuildIdentity.Read();

        return new CompatibilitySnapshot(
            root,
            manifest,
            evidence,
            features,
            verifiedAssets,
            manifestSha256,
            evidenceSha256,
            featureSha256,
            contractSha256,
            build);
    }

    private static byte[] ReadRequired(string directory, string fileName)
    {
        string path = Path.Combine(directory, fileName);
        if (!File.Exists(path))
        {
            throw new InvalidDataException($"required compatibility file is missing: {path}");
        }

        return File.ReadAllBytes(path);
    }

    private static T Deserialize<T>(byte[] bytes, string fileName)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(bytes, JsonOptions)
                ?? throw new InvalidDataException($"{fileName} contains JSON null");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                $"{fileName} is not valid compatibility JSON: {exception.Message}", exception);
        }
    }

    private static void ValidateManifest(TargetManifest manifest)
    {
        if (manifest.SchemaVersion != 1)
        {
            throw new InvalidDataException(
                $"target manifest schema {manifest.SchemaVersion} is unsupported (expected 1)");
        }

        RequireToken(manifest.TargetId, "targetId");
        RequireText(manifest.Title, "title");
        RequireText(manifest.Client.Build, "client.build");
        RequireToken(manifest.Client.Protocol, "client.protocol");
        RequireToken(manifest.Client.LoginUdp, "client.loginUdp");
        RequireRelativePath(manifest.Client.Executable.Path, "client.executable.path");
        RequireHashMode(manifest.Client.Executable, "client.executable");
        if (manifest.Client.Executable.HashMode != "binary")
        {
            throw new InvalidDataException("client.executable.hashMode must be binary");
        }
        RequireSha256(manifest.Client.Executable.Sha256, "client.executable.sha256");
        if (manifest.Client.Executable.Length <= 0)
        {
            throw new InvalidDataException("client.executable.length must be positive");
        }

        RequireToken(manifest.Scope.Map, "scope.map");
        RequireText(manifest.Scope.Season, "scope.season");
        RequireToken(manifest.Scope.CertificationPlaylist, "scope.certificationPlaylist");

        if (manifest.ServerAssets.Count == 0)
        {
            throw new InvalidDataException("target manifest must name at least one server asset");
        }

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (AssetIdentity asset in manifest.ServerAssets)
        {
            RequireRelativePath(asset.Path, "serverAssets[].path");
            RequireHashMode(asset, $"server asset {asset.Path}");
            RequireSha256(asset.Sha256, $"server asset {asset.Path} sha256");
            if (asset.Length <= 0)
            {
                throw new InvalidDataException($"server asset {asset.Path} length must be positive");
            }

            if (!paths.Add(NormalizeRelativePath(asset.Path)))
            {
                throw new InvalidDataException($"duplicate server asset path: {asset.Path}");
            }
        }
    }

    private static void ValidateEvidence(EvidenceCatalog catalog)
    {
        if (catalog.SchemaVersion != 1)
        {
            throw new InvalidDataException(
                $"evidence catalog schema {catalog.SchemaVersion} is unsupported (expected 1)");
        }

        if (catalog.Entries.Count == 0)
        {
            throw new InvalidDataException("evidence catalog is empty");
        }

        string[] allowedConfidence =
        [
            "authoritative",
            "capture-proven",
            "click-proven",
            "implementation-proven",
            "derived",
            "provisional"
        ];

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (EvidenceEntry entry in catalog.Entries)
        {
            RequireToken(entry.Id, "evidence id");
            RequireToken(entry.Kind, $"evidence {entry.Id} kind");
            RequireToken(entry.Confidence, $"evidence {entry.Id} confidence");
            RequireText(entry.Locator, $"evidence {entry.Id} locator");
            RequireText(entry.Claim, $"evidence {entry.Id} claim");

            if (!ids.Add(entry.Id))
            {
                throw new InvalidDataException($"duplicate evidence id: {entry.Id}");
            }

            if (!allowedConfidence.Contains(entry.Confidence, StringComparer.Ordinal))
            {
                throw new InvalidDataException(
                    $"evidence {entry.Id} has unknown confidence '{entry.Confidence}'");
            }
        }
    }

    private static void ValidateFeatures(FeatureCatalog catalog, EvidenceCatalog evidence)
    {
        if (catalog.SchemaVersion != 1)
        {
            throw new InvalidDataException(
                $"feature catalog schema {catalog.SchemaVersion} is unsupported (expected 1)");
        }

        if (catalog.Features.Count == 0)
        {
            throw new InvalidDataException("feature catalog is empty");
        }

        string[] allowedStatus =
        ["verified", "partial", "provisional", "missing", "planned", "out-of-scope"];
        var evidenceIds = evidence.Entries.Select(static item => item.Id)
            .ToHashSet(StringComparer.Ordinal);
        var featureIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (FeatureEntry feature in catalog.Features)
        {
            RequireToken(feature.Id, "feature id");
            RequireToken(feature.Area, $"feature {feature.Id} area");
            RequireToken(feature.Status, $"feature {feature.Id} status");
            RequireText(feature.Notes, $"feature {feature.Id} notes");

            if (!featureIds.Add(feature.Id))
            {
                throw new InvalidDataException($"duplicate feature id: {feature.Id}");
            }

            if (!allowedStatus.Contains(feature.Status, StringComparer.Ordinal))
            {
                throw new InvalidDataException(
                    $"feature {feature.Id} has unknown status '{feature.Status}'");
            }

            if (feature.TargetCritical && feature.Status == "out-of-scope")
            {
                throw new InvalidDataException(
                    $"feature {feature.Id} cannot be target-critical and out-of-scope");
            }

            foreach (string evidenceId in feature.Evidence)
            {
                if (!evidenceIds.Contains(evidenceId))
                {
                    throw new InvalidDataException(
                        $"feature {feature.Id} refers to unknown evidence {evidenceId}");
                }
            }

            if (feature.Status == "verified")
            {
                if (!feature.ClientProof)
                {
                    throw new InvalidDataException(
                        $"verified feature {feature.Id} has no real-client proof");
                }

                if (feature.Evidence.Count == 0 || feature.AutomatedTests.Count == 0)
                {
                    throw new InvalidDataException(
                        $"verified feature {feature.Id} needs evidence and an automated test");
                }
            }
        }

        foreach (FeatureEntry feature in catalog.Features)
        {
            foreach (string dependency in feature.Dependencies)
            {
                if (!featureIds.Contains(dependency))
                {
                    throw new InvalidDataException(
                        $"feature {feature.Id} depends on unknown feature {dependency}");
                }

                if (dependency == feature.Id)
                {
                    throw new InvalidDataException($"feature {feature.Id} depends on itself");
                }
            }
        }
    }

    private static IReadOnlyList<VerifiedAsset> VerifyPackagedAssets(
        string root,
        IReadOnlyList<AssetIdentity> assets)
    {
        var verified = new List<VerifiedAsset>(assets.Count);
        string rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        foreach (AssetIdentity asset in assets)
        {
            string relative = NormalizeRelativePath(asset.Path);
            string fullPath = Path.GetFullPath(Path.Combine(root, relative));
            if (!fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"server asset escapes the output root: {asset.Path}");
            }

            if (!File.Exists(fullPath))
            {
                throw new InvalidDataException($"required server asset is missing: {fullPath}");
            }

            byte[] rawBytes = File.ReadAllBytes(fullPath);
            byte[] identityBytes = asset.HashMode switch
            {
                "binary" => rawBytes,
                "text-lf" => NormalizeUtf8Lf(rawBytes, asset.Path),
                _ => throw new InvalidDataException(
                    $"server asset {asset.Path} has unsupported hash mode {asset.HashMode}")
            };
            if (identityBytes.LongLength != asset.Length)
            {
                throw new InvalidDataException(
                    $"server asset identity length drift: {asset.Path}; expected {asset.Length}, "
                        + $"got {identityBytes.LongLength} after {asset.HashMode} normalization "
                        + $"({rawBytes.LongLength} raw bytes)");
            }

            string actualSha256 = Sha256(identityBytes);
            if (!actualSha256.Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"server asset identity hash drift: {asset.Path}; expected {asset.Sha256}, "
                        + $"got {actualSha256} using {asset.HashMode}");
            }

            verified.Add(new VerifiedAsset(
                asset.Path,
                rawBytes.LongLength,
                identityBytes.LongLength,
                asset.HashMode,
                actualSha256));
        }

        return verified;
    }

    private static void RequireRelativePath(string value, string name)
    {
        RequireText(value, name);
        string normalized = NormalizeRelativePath(value);
        if (Path.IsPathRooted(normalized)
            || normalized.Split(Path.DirectorySeparatorChar).Contains("..", StringComparer.Ordinal))
        {
            throw new InvalidDataException($"{name} must be a safe relative path");
        }
    }

    private static string NormalizeRelativePath(string value) =>
        value.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);

    private static void RequireSha256(string value, string name)
    {
        if (!Sha256Regex().IsMatch(value))
        {
            throw new InvalidDataException($"{name} must be 64 lowercase hexadecimal characters");
        }
    }

    private static void RequireHashMode(AssetIdentity asset, string name)
    {
        if (asset.HashMode is not ("binary" or "text-lf"))
        {
            throw new InvalidDataException(
                $"{name}.hashMode must be binary or text-lf, got '{asset.HashMode}'");
        }

        if (asset.HashMode == "text-lf"
            && !asset.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"{name}.hashMode text-lf is restricted to parsed JSON assets");
        }
    }

    private static void RequireToken(string value, string name)
    {
        RequireText(value, name);
        if (!TokenRegex().IsMatch(value))
        {
            throw new InvalidDataException($"{name} contains unsupported characters: '{value}'");
        }
    }

    private static void RequireText(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidDataException($"{name} is required");
        }
    }

    private static string Sha256(byte[] bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static string Sha256File(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static byte[] NormalizeUtf8Lf(byte[] bytes, string name)
    {
        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException($"{name} is not valid UTF-8", exception);
        }

        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }

        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        return Encoding.UTF8.GetBytes(normalized);
    }

    private static string HashContract(params byte[][] documents)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> lengthBytes = stackalloc byte[sizeof(int)];
        foreach (byte[] document in documents)
        {
            BinaryPrimitives.WriteInt32LittleEndian(lengthBytes, document.Length);
            hash.AppendData(lengthBytes);
            hash.AppendData(document);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Regex();
}

public sealed class CompatibilitySnapshot
{
    internal CompatibilitySnapshot(
        string baseDirectory,
        TargetManifest manifest,
        EvidenceCatalog evidence,
        FeatureCatalog features,
        IReadOnlyList<VerifiedAsset> verifiedAssets,
        string manifestSha256,
        string evidenceSha256,
        string featureSha256,
        string contractSha256,
        BuildIdentity build)
    {
        BaseDirectory = baseDirectory;
        Manifest = manifest;
        Evidence = evidence;
        Features = features;
        VerifiedAssets = verifiedAssets;
        ManifestSha256 = manifestSha256;
        EvidenceSha256 = evidenceSha256;
        FeatureSha256 = featureSha256;
        ContractSha256 = contractSha256;
        Build = build;
    }

    public string BaseDirectory { get; }
    public TargetManifest Manifest { get; }
    public EvidenceCatalog Evidence { get; }
    public FeatureCatalog Features { get; }
    public IReadOnlyList<VerifiedAsset> VerifiedAssets { get; }
    public string ManifestSha256 { get; }
    public string EvidenceSha256 { get; }
    public string FeatureSha256 { get; }
    public string ContractSha256 { get; }
    public BuildIdentity Build { get; }

    public int UnresolvedCriticalFeatures => Features.Features.Count(
        static feature => feature.TargetCritical && feature.Status != "verified");

    public void PrintSummary()
    {
        string status = UnresolvedCriticalFeatures == 0 ? "CERTIFIABLE" : "NOT CERTIFIED";
        Console.WriteLine(
            $"[COMPAT] target={Manifest.TargetId} contract={ContractSha256[..12]} "
                + $"protocol={Manifest.Client.Protocol} playlist={Manifest.Scope.CertificationPlaylist}");
        Console.WriteLine(
            $"[COMPAT] assets={VerifiedAssets.Count}/{Manifest.ServerAssets.Count} verified; "
                + $"features={Features.Features.Count}; critical-unresolved={UnresolvedCriticalFeatures}; "
                + status);
        Console.WriteLine(
            $"[BUILD] artifact={Build.ArtifactSha256[..12]} revision={Build.Revision} "
                + $"version={Build.InformationalVersion}");
    }

    public void PrintDetailedReport()
    {
        Console.WriteLine($"[COMPAT] manifest sha256  {ManifestSha256}");
        Console.WriteLine($"[COMPAT] evidence sha256  {EvidenceSha256}");
        Console.WriteLine($"[COMPAT] features sha256  {FeatureSha256}");
        Console.WriteLine($"[COMPAT] contract sha256  {ContractSha256}");
        Console.WriteLine(
            $"[COMPAT] client {Manifest.Client.Executable.Path} "
                + $"{Manifest.Client.Executable.Length} bytes "
                + $"sha256={Manifest.Client.Executable.Sha256}");

        foreach (IGrouping<string, FeatureEntry> group in Features.Features
                     .OrderBy(static item => item.Status, StringComparer.Ordinal)
                     .ThenBy(static item => item.Id, StringComparer.Ordinal)
                     .GroupBy(static item => item.Status))
        {
            Console.WriteLine($"[COMPAT] {group.Key}: {group.Count()}");
            foreach (FeatureEntry feature in group)
            {
                Console.WriteLine(
                    $"[COMPAT]   {(feature.TargetCritical ? "CRITICAL" : "supporting"),-10} "
                        + $"{feature.Id} — {feature.Notes}");
            }
        }
    }

    public bool VerifyClient(string clientRoot, TextWriter output)
    {
        try
        {
            string root = Path.GetFullPath(clientRoot);
            string executablePath = Path.GetFullPath(Path.Combine(
                root,
                Manifest.Client.Executable.Path.Replace('/', Path.DirectorySeparatorChar)));

            if (!File.Exists(executablePath))
            {
                output.WriteLine($"[COMPAT] CLIENT FAIL — missing {executablePath}");
                return false;
            }

            var info = new FileInfo(executablePath);
            string sha256 = CompatibilityBootstrap.Sha256File(executablePath);
            bool lengthMatches = info.Length == Manifest.Client.Executable.Length;
            bool hashMatches = sha256.Equals(
                Manifest.Client.Executable.Sha256,
                StringComparison.OrdinalIgnoreCase);

            output.WriteLine(
                $"[COMPAT] client={executablePath} length={info.Length} sha256={sha256}");
            output.WriteLine(
                lengthMatches && hashMatches
                    ? $"[COMPAT] CLIENT PASS — exact {Manifest.Client.Build} target"
                    : $"[COMPAT] CLIENT FAIL — expected length "
                        + $"{Manifest.Client.Executable.Length}, sha256 "
                        + Manifest.Client.Executable.Sha256);
            return lengthMatches && hashMatches;
        }
        catch (Exception exception)
        {
            output.WriteLine($"[COMPAT] CLIENT FAIL — {exception.Message}");
            return false;
        }
    }
}

public sealed record VerifiedAsset(
    string Path,
    long RawLength,
    long IdentityLength,
    string HashMode,
    string Sha256);

public sealed record BuildIdentity(
    string ArtifactPath,
    string ArtifactSha256,
    string Revision,
    string InformationalVersion)
{
    internal static BuildIdentity Read()
    {
        Assembly assembly = Assembly.GetExecutingAssembly();
#pragma warning disable IL3000 // Empty by design in a single-file publish; ProcessPath is the bundle.
        string artifactPath = assembly.Location;
#pragma warning restore IL3000
        if (string.IsNullOrWhiteSpace(artifactPath))
        {
            artifactPath = Environment.ProcessPath ?? string.Empty;
        }

        string artifactSha256 = File.Exists(artifactPath)
            ? CompatibilityBootstrap.Sha256File(artifactPath)
            : new string('0', 64);
        string informationalVersion = assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "unknown";
        string revision = ResolveRevision(informationalVersion);

        return new BuildIdentity(artifactPath, artifactSha256, revision, informationalVersion);
    }

    private static string ResolveRevision(string informationalVersion)
    {
        if (Environment.GetEnvironmentVariable("H1Z1_SERVER_REVISION")?.Trim()
            is { Length: > 0 } supplied)
        {
            return supplied;
        }

        int separator = informationalVersion.LastIndexOf('+');
        if (separator >= 0 && separator + 1 < informationalVersion.Length)
        {
            string candidate = informationalVersion[(separator + 1)..];
            if (candidate.Length >= 7 && candidate.All(Uri.IsHexDigit))
            {
                return candidate[..Math.Min(candidate.Length, 12)];
            }
        }

        return "unversioned";
    }
}

public sealed class TargetManifest
{
    public int SchemaVersion { get; init; }
    public string TargetId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public ClientTarget Client { get; init; } = new();
    public TargetScope Scope { get; init; } = new();
    public List<AssetIdentity> ServerAssets { get; init; } = [];
}

public sealed class ClientTarget
{
    public string Build { get; init; } = string.Empty;
    public string Protocol { get; init; } = string.Empty;
    public string LoginUdp { get; init; } = string.Empty;
    public AssetIdentity Executable { get; init; } = new();
}

public sealed class TargetScope
{
    public string Product { get; init; } = string.Empty;
    public string Map { get; init; } = string.Empty;
    public string Season { get; init; } = string.Empty;
    public string CertificationPlaylist { get; init; } = string.Empty;
    public List<string> PlannedPlaylists { get; init; } = [];
    public List<string> ExcludedSystems { get; init; } = [];
}

public sealed class AssetIdentity
{
    public string Path { get; init; } = string.Empty;
    public long Length { get; init; }
    public string HashMode { get; init; } = string.Empty;
    public string Sha256 { get; init; } = string.Empty;
}

public sealed class EvidenceCatalog
{
    public int SchemaVersion { get; init; }
    public List<EvidenceEntry> Entries { get; init; } = [];
}

public sealed class EvidenceEntry
{
    public string Id { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public string Confidence { get; init; } = string.Empty;
    public string Locator { get; init; } = string.Empty;
    public string Claim { get; init; } = string.Empty;
}

public sealed class FeatureCatalog
{
    public int SchemaVersion { get; init; }
    public List<FeatureEntry> Features { get; init; } = [];
}

public sealed class FeatureEntry
{
    public string Id { get; init; } = string.Empty;
    public string Area { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public bool TargetCritical { get; init; }
    public bool ClientProof { get; init; }
    public List<string> Dependencies { get; init; } = [];
    public List<string> Evidence { get; init; } = [];
    public List<string> AutomatedTests { get; init; } = [];
    public string Notes { get; init; } = string.Empty;
}
