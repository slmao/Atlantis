using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Atlantis.Vfx.Authoring;

public sealed record VfxPackageDiagnostic(
    string Code,
    string Severity,
    string Message,
    string? DocumentId = null,
    string? FilePath = null,
    string? Field = null,
    string? Hint = null);

public sealed record VfxPackageEffectEntry(
    string DocumentId,
    string RelativeAvfxPath,
    string? CatalogGuid,
    int AvfxBytes,
    string AvfxSha256,
    string SemanticHash,
    int EmitterCount,
    int PeakLiveParticles,
    double EstimatedPeakOverdraw,
    int GpuComputeEmitterCount,
    int CustomMeshEmitterCount,
    bool DesktopBudgetPass,
    bool MobileBudgetPass,
    IReadOnlyList<string> CustomMeshGuids,
    IReadOnlyList<uint> TextureSlots);

public sealed record VfxPackageManifest(
    string Schema,
    uint AvfxVersion,
    string TargetTier,
    string DependencyDigest,
    IReadOnlyList<VfxPackageEffectEntry> Effects);

public sealed record VfxEffectDependencyEntry(
    string DocumentId,
    string RelativeAvfxPath,
    string AvfxSha256,
    string SemanticHash,
    bool UsesProceduralOnly,
    IReadOnlyList<string> CustomMeshGuids,
    IReadOnlyList<uint> TextureSlots);

public sealed record VfxMeshDependencyEntry(
    string Guid,
    string CatalogPath,
    string? CookedArtifactPath,
    IReadOnlyList<string> ReferencedBy);

public sealed record VfxTextureSlotDependencyEntry(
    uint SlotIndex,
    IReadOnlyList<string> ReferencedBy);

public sealed record VfxDependenciesManifest(
    string Schema,
    string TargetTier,
    string DependencyDigest,
    int EffectCount,
    int MeshDependencyCount,
    int TextureSlotDependencyCount,
    string? CatalogPath,
    IReadOnlyList<VfxEffectDependencyEntry> Effects,
    IReadOnlyList<VfxMeshDependencyEntry> MeshDependencies,
    IReadOnlyList<VfxTextureSlotDependencyEntry> TextureSlotDependencies);

public sealed record VfxDirectoryValidationResult(
    bool Ok,
    string DirectoryPath,
    string TargetTier,
    string? CatalogPath,
    int TotalAssets,
    int PassedAssets,
    int FailedAssets,
    IReadOnlyList<VfxPackageDiagnostic> Errors,
    IReadOnlyList<VfxPackageDiagnostic> Warnings);

public sealed record VfxPackageBuildResult(
    bool Ok,
    string OutputDirectory,
    string TargetTier,
    string? ManifestPath,
    string? DependenciesManifestPath,
    string? DependencyDigest,
    VfxPackageManifest? Manifest,
    VfxDependenciesManifest? Dependencies,
    IReadOnlyList<VfxPackageDiagnostic> Errors,
    IReadOnlyList<VfxPackageDiagnostic> Warnings);

public sealed record VfxReleaseCheckEffectResult(
    string DocumentId,
    string RelativeAvfxPath,
    bool Ok,
    int AvfxBytes,
    string AvfxSha256,
    bool DesktopBudgetPass,
    bool MobileBudgetPass,
    int GpuComputeEmitterCount,
    IReadOnlyList<string> Errors);

public sealed record VfxReleaseCheckReport(
    string Schema,
    bool Ok,
    string Mode,
    string TargetTier,
    string TargetDirectory,
    string? DependencyDigest,
    int TotalEffects,
    int VerifiedEffects,
    int MeshDependencyCount,
    int TextureSlotDependencyCount,
    IReadOnlyList<VfxPackageDiagnostic> Errors,
    IReadOnlyList<VfxPackageDiagnostic> Warnings,
    IReadOnlyList<VfxReleaseCheckEffectResult> Effects);

// Deterministic project-level VFX packager, dependency manifest emitter, and standalone isolated-package release checker
// (Spec 0310 R1-R2 / ADR 0344 D1). Zero NuGet dependencies.
public static class VfxPackageBuilder
{
    public const string PackageManifestSchema = "atlantis.vfx_package/1";
    public const string DependenciesSchema = "atlantis.vfx_dependencies/1";
    public const string ReleaseCheckSchema = "atlantis.vfx_release_check/1";
    public const string PackageManifestFileName = "vfx_package.manifest.json";
    public const string DependenciesManifestFileName = "vfx_dependencies.json";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private static readonly HashSet<string> ExcludedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "cooked", "build", "bin", "obj", ".git", "dist",
    };

    private sealed record CompiledProjectEffect(
        string SourceFilePath,
        VfxPackageEffectEntry Entry,
        byte[] AvfxBytes,
        bool UsesProceduralOnly);

    private sealed record AnalysisOutcome(
        string RootDirectory,
        string TargetTier,
        string? SourceCatalogPath,
        int TotalFiles,
        int PassedFiles,
        int FailedFiles,
        List<CompiledProjectEffect> CompiledEffects,
        VfxPackageManifest? Manifest,
        VfxDependenciesManifest? Dependencies,
        List<VfxPackageDiagnostic> Errors,
        List<VfxPackageDiagnostic> Warnings);

    public static string NormalizeTier(string? targetTier)
    {
        string norm = string.IsNullOrWhiteSpace(targetTier) ? "desktop" : targetTier.Trim().ToLowerInvariant();
        if (norm is not ("desktop" or "mobile"))
        {
            throw new ArgumentException($"Unsupported target tier '{targetTier}'. Expected 'desktop' or 'mobile'.", nameof(targetTier));
        }
        return norm;
    }

    public static bool IsSafeRelativePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return false;
        if (relativePath.Contains('\\') || relativePath.Contains(':') || relativePath.StartsWith('/')) return false;
        string[] segments = relativePath.Split('/');
        foreach (string seg in segments)
        {
            if (string.IsNullOrEmpty(seg) || seg == "." || seg == "..") return false;
        }
        return true;
    }

    public static string MakeSafeAvfxFileName(string documentId)
    {
        string safe = string.Concat(documentId.Select(static c =>
            (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c is '_' or '-' ? c : '_'));
        if (string.IsNullOrWhiteSpace(safe)) safe = "vfx_effect";
        return $"{safe}.avfx";
    }

    public static IReadOnlyList<string> DiscoverProjectVfxFiles(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return Array.Empty<string>();
        }

        string fullRoot = Path.GetFullPath(directoryPath);
        string assetsSubdir = Path.Combine(fullRoot, "assets");
        string scanRoot = fullRoot;
        if (Directory.Exists(assetsSubdir))
        {
            List<string> inAssets = CollectVfxFilesRecursive(assetsSubdir, assetsSubdir);
            if (inAssets.Count > 0)
            {
                return inAssets;
            }
        }
        return CollectVfxFilesRecursive(scanRoot, scanRoot);
    }

    // Supports both source catalog lines ("asset: guid=... type=... path=...") and cooked catalog lines
    // ("record: guid=... asset_id=... type=... source=... artifact=...").
    public static IReadOnlyList<VfxCatalogAssetEntry> LoadCatalogEntries(string? catalogPath)
    {
        if (string.IsNullOrWhiteSpace(catalogPath) || !File.Exists(catalogPath))
        {
            return Array.Empty<VfxCatalogAssetEntry>();
        }

        var entries = new List<VfxCatalogAssetEntry>();
        foreach (string rawLine in File.ReadLines(catalogPath, Encoding.UTF8))
        {
            string line = rawLine.Trim();
            string? body = null;
            if (line.StartsWith("asset:", StringComparison.OrdinalIgnoreCase))
            {
                body = line["asset:".Length..].Trim();
            }
            else if (line.StartsWith("record:", StringComparison.OrdinalIgnoreCase))
            {
                body = line["record:".Length..].Trim();
            }
            if (body is null) continue;

            string? guid = null;
            string? type = null;
            string? path = null;
            foreach (string token in body.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = token.IndexOf('=');
                if (eq <= 0 || eq + 1 >= token.Length) continue;
                string key = token[..eq];
                string val = token[(eq + 1)..];
                if (key.Equals("guid", StringComparison.OrdinalIgnoreCase)) guid = val;
                else if (key.Equals("type", StringComparison.OrdinalIgnoreCase)) type = val;
                else if (key.Equals("artifact", StringComparison.OrdinalIgnoreCase)) path = val;
                else if (key.Equals("path", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(path)) path = val;
            }

            if (string.IsNullOrWhiteSpace(guid) || string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(path))
                continue;
            if (!VfxBinaryCompiler.TryParseCanonicalGuidBytes(guid, out _))
                continue;

            string display = Path.GetFileNameWithoutExtension(path);
            if (display.EndsWith(".mesh", StringComparison.OrdinalIgnoreCase))
            {
                display = display[..^".mesh".Length];
            }
            entries.Add(new VfxCatalogAssetEntry(guid.ToLowerInvariant(), type.ToLowerInvariant(), path.Replace('\\', '/'), display));
        }

        return entries
            .OrderBy(static e => e.Path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static e => e.Guid, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static string ComputeDependencyDigest(IEnumerable<VfxPackageEffectEntry> effects)
    {
        var sb = new StringBuilder(512);
        sb.Append("vfx_deps_v1\n");
        sb.Append("avfx=").Append(VfxBinaryCompiler.AvfxSchemaVersion).Append('\n');
        foreach (VfxPackageEffectEntry e in effects.OrderBy(static x => x.DocumentId, StringComparer.Ordinal))
        {
            string meshes = string.Join(",", e.CustomMeshGuids.OrderBy(static g => g, StringComparer.OrdinalIgnoreCase));
            string texSlots = string.Join(",", e.TextureSlots.OrderBy(static s => s));
            sb.Append("effect=").Append(e.DocumentId)
              .Append('|').Append(e.RelativeAvfxPath)
              .Append('|').Append(e.AvfxSha256.ToLowerInvariant())
              .Append('|').Append(e.SemanticHash.ToLowerInvariant())
              .Append("|meshes=").Append(meshes)
              .Append("|texSlots=").Append(texSlots)
              .Append('\n');
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    public static bool VerifyAvfxBinaryHeader(byte[] bytes, out string? error)
    {
        if (bytes.Length < 32)
        {
            error = $"Truncated .avfx binary ({bytes.Length} B < 32 B header).";
            return false;
        }
        if (bytes[0] != (byte)'A' || bytes[1] != (byte)'V' || bytes[2] != (byte)'F' || bytes[3] != (byte)'X')
        {
            error = "Invalid .avfx magic header (expected 'AVFX').";
            return false;
        }
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4));
        if (version != VfxBinaryCompiler.AvfxSchemaVersion)
        {
            error = $"Unsupported .avfx schema version {version} (expected {VfxBinaryCompiler.AvfxSchemaVersion}).";
            return false;
        }
        uint tickHz = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8, 4));
        if (tickHz != 60u)
        {
            error = $"Invalid .avfx tickHz {tickHz} (V1 requires 60 Hz).";
            return false;
        }
        uint emitterCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(20, 4));
        if (emitterCount == 0u || emitterCount > VfxBinaryCompiler.MaxEmitters)
        {
            error = $"Invalid .avfx emitterCount {emitterCount} (expected 1..{VfxBinaryCompiler.MaxEmitters}).";
            return false;
        }
        error = null;
        return true;
    }

    public static VfxDirectoryValidationResult ValidateDirectory(
        string directoryPath,
        string? catalogPath = null,
        string? cookedCatalogPath = null,
        uint maxTick = 72u,
        string targetTier = "desktop")
    {
        AnalysisOutcome outcome = AnalyzeDirectory(directoryPath, catalogPath, cookedCatalogPath, maxTick, targetTier);
        bool ok = outcome.Errors.Count == 0 && outcome.TotalFiles > 0;
        return new VfxDirectoryValidationResult(
            ok,
            outcome.RootDirectory,
            outcome.TargetTier,
            outcome.SourceCatalogPath,
            outcome.TotalFiles,
            outcome.PassedFiles,
            outcome.FailedFiles,
            outcome.Errors,
            outcome.Warnings);
    }

    public static VfxPackageBuildResult BuildPackage(
        string directoryPath,
        string outputDirectory,
        string? catalogPath = null,
        string? cookedCatalogPath = null,
        uint maxTick = 72u,
        string targetTier = "desktop")
    {
        string fullOutDir = Path.GetFullPath(outputDirectory);
        AnalysisOutcome outcome = AnalyzeDirectory(directoryPath, catalogPath, cookedCatalogPath, maxTick, targetTier);
        if (outcome.Errors.Count > 0 || outcome.Manifest is null || outcome.Dependencies is null)
        {
            return new VfxPackageBuildResult(
                Ok: false,
                OutputDirectory: fullOutDir,
                TargetTier: outcome.TargetTier,
                ManifestPath: null,
                DependenciesManifestPath: null,
                DependencyDigest: null,
                Manifest: null,
                Dependencies: null,
                Errors: outcome.Errors,
                Warnings: outcome.Warnings);
        }

        Directory.CreateDirectory(fullOutDir);
        foreach (string staleAvfx in Directory.GetFiles(fullOutDir, "*.avfx", SearchOption.TopDirectoryOnly))
        {
            File.Delete(staleAvfx);
        }
        string manifestPath = Path.Combine(fullOutDir, PackageManifestFileName);
        string depsPath = Path.Combine(fullOutDir, DependenciesManifestFileName);

        foreach (CompiledProjectEffect compiled in outcome.CompiledEffects)
        {
            string dstAvfx = Path.Combine(fullOutDir, compiled.Entry.RelativeAvfxPath);
            WriteBytesAtomic(dstAvfx, compiled.AvfxBytes);
        }

        WriteTextAtomic(depsPath, JsonSerializer.Serialize(outcome.Dependencies, IndentedJsonOptions));
        WriteTextAtomic(manifestPath, JsonSerializer.Serialize(outcome.Manifest, IndentedJsonOptions));

        return new VfxPackageBuildResult(
            Ok: true,
            OutputDirectory: fullOutDir,
            TargetTier: outcome.TargetTier,
            ManifestPath: manifestPath,
            DependenciesManifestPath: depsPath,
            DependencyDigest: outcome.Manifest.DependencyDigest,
            Manifest: outcome.Manifest,
            Dependencies: outcome.Dependencies,
            Errors: outcome.Errors,
            Warnings: outcome.Warnings);
    }

    public static VfxReleaseCheckReport VerifyDirectoryRelease(
        string directoryPath,
        string? catalogPath = null,
        string? cookedCatalogPath = null,
        uint maxTick = 72u,
        string targetTier = "desktop")
    {
        AnalysisOutcome outcome = AnalyzeDirectory(directoryPath, catalogPath, cookedCatalogPath, maxTick, targetTier);
        var effectResults = outcome.CompiledEffects
            .Select(static c => new VfxReleaseCheckEffectResult(
                c.Entry.DocumentId,
                c.Entry.RelativeAvfxPath,
                Ok: true,
                c.Entry.AvfxBytes,
                c.Entry.AvfxSha256,
                c.Entry.DesktopBudgetPass,
                c.Entry.MobileBudgetPass,
                c.Entry.GpuComputeEmitterCount,
                Array.Empty<string>()))
            .ToArray();

        bool ok = outcome.Errors.Count == 0 && outcome.TotalFiles > 0;
        return new VfxReleaseCheckReport(
            ReleaseCheckSchema,
            ok,
            Mode: "directory",
            outcome.TargetTier,
            outcome.RootDirectory,
            outcome.Manifest?.DependencyDigest,
            outcome.TotalFiles,
            outcome.PassedFiles,
            outcome.Dependencies?.MeshDependencyCount ?? 0,
            outcome.Dependencies?.TextureSlotDependencyCount ?? 0,
            outcome.Errors,
            outcome.Warnings,
            effectResults);
    }

    public static VfxReleaseCheckReport VerifyIsolatedPackage(
        string packageDirectory,
        string targetTier = "desktop",
        string? cookedCatalogPath = null)
    {
        string normalizedTier = NormalizeTier(targetTier);
        bool enforceMobile = normalizedTier == "mobile";
        string fullPkgDir = Path.GetFullPath(packageDirectory);
        var errors = new List<VfxPackageDiagnostic>();
        var warnings = new List<VfxPackageDiagnostic>();
        var effectResults = new List<VfxReleaseCheckEffectResult>();

        if (!Directory.Exists(fullPkgDir))
        {
            errors.Add(new("PackageDirectoryMissing", "error", $"VFX package directory not found: '{fullPkgDir}'.",
                FilePath: fullPkgDir, Hint: "Run 'atlantis_project build' or 'Atlantis.Vfx.Cli package' first."));
            return new VfxReleaseCheckReport(
                ReleaseCheckSchema, false, "isolated_package", normalizedTier, fullPkgDir, null, 0, 0, 0, 0, errors, warnings, effectResults);
        }

        // 1. Enforce zero leaked authoring sources or authoring/CLI binaries inside the isolated VFX package.
        foreach (string file in Directory.GetFiles(fullPkgDir, "*", SearchOption.AllDirectories)
                     .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
        {
            string name = Path.GetFileName(file);
            if (name.EndsWith(".vfx.json", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("Atlantis.Vfx.Authoring", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("Atlantis.Vfx.Cli", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add(new(
                    "ForbiddenSourceOrAuthoringLeak",
                    "error",
                    $"Forbidden authoring file '{name}' found inside published VFX package.",
                    FilePath: file,
                    Hint: "Remove authoring sources and Atlantis.Vfx.Authoring/Cli binaries from cooked/vfx_package."));
            }
        }

        string manifestPath = Path.Combine(fullPkgDir, PackageManifestFileName);
        string depsPath = Path.Combine(fullPkgDir, DependenciesManifestFileName);
        if (!File.Exists(manifestPath))
        {
            errors.Add(new("MissingPackageManifest", "error", $"Missing '{PackageManifestFileName}' in '{fullPkgDir}'.",
                FilePath: manifestPath));
        }
        if (!File.Exists(depsPath))
        {
            errors.Add(new("MissingDependenciesManifest", "error", $"Missing '{DependenciesManifestFileName}' in '{fullPkgDir}'.",
                FilePath: depsPath));
        }
        if (!File.Exists(manifestPath) || !File.Exists(depsPath))
        {
            return new VfxReleaseCheckReport(
                ReleaseCheckSchema, false, "isolated_package", normalizedTier, fullPkgDir, null, 0, 0, 0, 0, errors, warnings, effectResults);
        }

        VfxPackageManifest? manifest;
        VfxDependenciesManifest? deps;
        try
        {
            manifest = JsonSerializer.Deserialize<VfxPackageManifest>(File.ReadAllText(manifestPath, Encoding.UTF8), IndentedJsonOptions);
        }
        catch (Exception ex)
        {
            errors.Add(new("InvalidPackageManifest", "error", $"Failed to parse '{PackageManifestFileName}': {ex.Message}", FilePath: manifestPath));
            return new VfxReleaseCheckReport(
                ReleaseCheckSchema, false, "isolated_package", normalizedTier, fullPkgDir, null, 0, 0, 0, 0, errors, warnings, effectResults);
        }
        try
        {
            deps = JsonSerializer.Deserialize<VfxDependenciesManifest>(File.ReadAllText(depsPath, Encoding.UTF8), IndentedJsonOptions);
        }
        catch (Exception ex)
        {
            errors.Add(new("InvalidDependenciesManifest", "error", $"Failed to parse '{DependenciesManifestFileName}': {ex.Message}", FilePath: depsPath));
            return new VfxReleaseCheckReport(
                ReleaseCheckSchema, false, "isolated_package", normalizedTier, fullPkgDir, null, 0, 0, 0, 0, errors, warnings, effectResults);
        }

        if (manifest is null || manifest.Schema != PackageManifestSchema || manifest.AvfxVersion != VfxBinaryCompiler.AvfxSchemaVersion ||
            manifest.Effects is null || manifest.Effects.Count == 0)
        {
            errors.Add(new("InvalidPackageManifest", "error",
                $"Package manifest must use schema '{PackageManifestSchema}', avfxVersion {VfxBinaryCompiler.AvfxSchemaVersion}, and contain >= 1 effect.",
                FilePath: manifestPath));
            return new VfxReleaseCheckReport(
                ReleaseCheckSchema, false, "isolated_package", normalizedTier, fullPkgDir, manifest?.DependencyDigest, 0, 0, 0, 0, errors, warnings, effectResults);
        }
        if (deps is null || deps.Schema != DependenciesSchema || deps.Effects is null || deps.MeshDependencies is null || deps.TextureSlotDependencies is null)
        {
            errors.Add(new("InvalidDependenciesManifest", "error",
                $"Dependencies manifest must use schema '{DependenciesSchema}' with valid dependency arrays.",
                FilePath: depsPath));
            return new VfxReleaseCheckReport(
                ReleaseCheckSchema, false, "isolated_package", normalizedTier, fullPkgDir, manifest.DependencyDigest, manifest.Effects.Count, 0, 0, 0, errors, warnings, effectResults);
        }

        // 2. Verify canonical dependencyDigest parity and manifest/dependencies cross-consistency.
        string expectedDigest = ComputeDependencyDigest(manifest.Effects);
        if (!string.Equals(manifest.DependencyDigest, expectedDigest, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add(new("DependencyDigestMismatch", "error",
                $"Package manifest dependencyDigest '{manifest.DependencyDigest}' does not match recomputed digest '{expectedDigest}'.",
                FilePath: manifestPath, Hint: "Rebuild the VFX package via 'Atlantis.Vfx.Cli package'."));
        }
        if (!string.Equals(deps.DependencyDigest, expectedDigest, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add(new("DependencyDigestMismatch", "error",
                $"Dependencies manifest dependencyDigest '{deps.DependencyDigest}' does not match recomputed digest '{expectedDigest}'.",
                FilePath: depsPath, Hint: "Rebuild the VFX package via 'Atlantis.Vfx.Cli package'."));
        }
        if (deps.EffectCount != manifest.Effects.Count || deps.Effects.Count != manifest.Effects.Count)
        {
            errors.Add(new("DependencyManifestMismatch", "error",
                $"Dependencies manifest effectCount ({deps.EffectCount}/{deps.Effects.Count}) does not match package manifest ({manifest.Effects.Count}).",
                FilePath: depsPath));
        }

        var depById = new Dictionary<string, VfxEffectDependencyEntry>(StringComparer.Ordinal);
        foreach (VfxEffectDependencyEntry d in deps.Effects)
        {
            if (!depById.TryAdd(d.DocumentId, d))
            {
                errors.Add(new("DuplicateDocumentId", "error",
                    $"Duplicate effect '{d.DocumentId}' in '{DependenciesManifestFileName}'.",
                    DocumentId: d.DocumentId, FilePath: depsPath));
            }
        }
        var declaredMeshDepGuids = new HashSet<string>(deps.MeshDependencies.Select(static m => m.Guid), StringComparer.OrdinalIgnoreCase);

        // 3. Verify each effect's compiled .avfx v5 binary, SHA-256, dependency parity, and tier budget.
        var seenDocIds = new HashSet<string>(StringComparer.Ordinal);
        var requiredMeshGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int verifiedCount = 0;

        foreach (VfxPackageEffectEntry eff in manifest.Effects)
        {
            var effErrors = new List<string>();
            if (!seenDocIds.Add(eff.DocumentId))
            {
                string msg = $"Duplicate effect ID '{eff.DocumentId}' in package manifest.";
                effErrors.Add(msg);
                errors.Add(new("DuplicateDocumentId", "error", msg, DocumentId: eff.DocumentId, FilePath: manifestPath));
            }

            if (!depById.TryGetValue(eff.DocumentId, out VfxEffectDependencyEntry? depEntry))
            {
                string msg = $"Effect '{eff.DocumentId}' is missing from '{DependenciesManifestFileName}'.";
                effErrors.Add(msg);
                errors.Add(new("DependencyManifestMismatch", "error", msg, DocumentId: eff.DocumentId, FilePath: depsPath));
            }
            else
            {
                bool meshesMatch = eff.CustomMeshGuids.OrderBy(static x => x, StringComparer.OrdinalIgnoreCase)
                    .SequenceEqual(depEntry.CustomMeshGuids.OrderBy(static x => x, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
                bool slotsMatch = eff.TextureSlots.OrderBy(static x => x)
                    .SequenceEqual(depEntry.TextureSlots.OrderBy(static x => x));
                if (!string.Equals(eff.AvfxSha256, depEntry.AvfxSha256, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(eff.SemanticHash, depEntry.SemanticHash, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(eff.RelativeAvfxPath, depEntry.RelativeAvfxPath, StringComparison.Ordinal) ||
                    !meshesMatch || !slotsMatch)
                {
                    string msg = $"Dependency manifest entry for '{eff.DocumentId}' does not match package manifest.";
                    effErrors.Add(msg);
                    errors.Add(new("DependencyManifestMismatch", "error", msg, DocumentId: eff.DocumentId, FilePath: depsPath));
                }
            }

            foreach (string meshGuid in eff.CustomMeshGuids)
            {
                requiredMeshGuids.Add(meshGuid);
                if (!declaredMeshDepGuids.Contains(meshGuid))
                {
                    string msg = $"Effect '{eff.DocumentId}' requires mesh GUID '{meshGuid}' not declared in meshDependencies.";
                    effErrors.Add(msg);
                    errors.Add(new("DependencyManifestMismatch", "error", msg, DocumentId: eff.DocumentId, FilePath: depsPath));
                }
            }

            if (!IsSafeRelativePath(eff.RelativeAvfxPath) || !eff.RelativeAvfxPath.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase))
            {
                string msg = $"Unsafe or invalid relativeAvfxPath '{eff.RelativeAvfxPath}' for effect '{eff.DocumentId}'.";
                effErrors.Add(msg);
                errors.Add(new("InvalidAvfxPath", "error", msg, DocumentId: eff.DocumentId, FilePath: manifestPath));
            }
            else
            {
                string avfxPath = Path.Combine(fullPkgDir, eff.RelativeAvfxPath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(avfxPath))
                {
                    string msg = $"Compiled artifact '{eff.RelativeAvfxPath}' for effect '{eff.DocumentId}' is missing.";
                    effErrors.Add(msg);
                    errors.Add(new("MissingAvfxArtifact", "error", msg, DocumentId: eff.DocumentId, FilePath: avfxPath));
                }
                else
                {
                    byte[] bytes = File.ReadAllBytes(avfxPath);
                    if (bytes.Length != eff.AvfxBytes)
                    {
                        string msg = $"Artifact '{eff.RelativeAvfxPath}' size mismatch: actual {bytes.Length} B != declared {eff.AvfxBytes} B.";
                        effErrors.Add(msg);
                        errors.Add(new("AvfxHashMismatch", "error", msg, DocumentId: eff.DocumentId, FilePath: avfxPath));
                    }
                    if (!VerifyAvfxBinaryHeader(bytes, out string? headerErr))
                    {
                        string msg = $"Artifact '{eff.RelativeAvfxPath}' failed .avfx v5 header check: {headerErr}";
                        effErrors.Add(msg);
                        errors.Add(new("InvalidAvfxBinary", "error", msg, DocumentId: eff.DocumentId, FilePath: avfxPath));
                    }
                    string actualSha = Convert.ToHexStringLower(SHA256.HashData(bytes));
                    if (!string.Equals(actualSha, eff.AvfxSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        string msg = $"Artifact '{eff.RelativeAvfxPath}' SHA-256 mismatch (actual {actualSha}, expected {eff.AvfxSha256}).";
                        effErrors.Add(msg);
                        errors.Add(new("AvfxHashMismatch", "error", msg, DocumentId: eff.DocumentId, FilePath: avfxPath,
                            Hint: "Re-package VFX assets; .avfx artifact was modified after packaging."));
                    }
                }
            }

            if (!eff.DesktopBudgetPass)
            {
                string msg = $"Effect '{eff.DocumentId}' exceeds desktop VFX budget (peak={eff.PeakLiveParticles}, overdraw={eff.EstimatedPeakOverdraw:0.00}x).";
                effErrors.Add(msg);
                errors.Add(new("DesktopBudgetExceeded", "error", msg, DocumentId: eff.DocumentId, FilePath: manifestPath));
            }
            if (enforceMobile && (!eff.MobileBudgetPass || eff.GpuComputeEmitterCount > 0))
            {
                string msg = $"Effect '{eff.DocumentId}' fails mobile publish gate (peak={eff.PeakLiveParticles}, overdraw={eff.EstimatedPeakOverdraw:0.00}x, gpuEmitters={eff.GpuComputeEmitterCount}).";
                effErrors.Add(msg);
                errors.Add(new("MobileBudgetExceeded", "error", msg, DocumentId: eff.DocumentId, FilePath: manifestPath,
                    Hint: "Reduce peak particles <= 256, overdraw <= 4.0x, and use CpuDeterministic tier for mobile publish."));
            }

            bool effOk = effErrors.Count == 0;
            if (effOk) verifiedCount++;
            effectResults.Add(new VfxReleaseCheckEffectResult(
                eff.DocumentId,
                eff.RelativeAvfxPath,
                effOk,
                eff.AvfxBytes,
                eff.AvfxSha256,
                eff.DesktopBudgetPass,
                eff.MobileBudgetPass,
                eff.GpuComputeEmitterCount,
                effErrors));
        }

        // 4. Verify isolated cooked StaticMesh dependencies when cooked catalog is provided or adjacent (../asset_catalog.txt).
        string? resolvedCookedCatalog = null;
        if (!string.IsNullOrWhiteSpace(cookedCatalogPath))
        {
            string fullCooked = Path.GetFullPath(cookedCatalogPath);
            if (!File.Exists(fullCooked))
            {
                errors.Add(new("MissingCookedCatalog", "error",
                    $"Specified cooked asset catalog not found: '{fullCooked}'.", FilePath: fullCooked));
            }
            else
            {
                resolvedCookedCatalog = fullCooked;
            }
        }
        else
        {
            string? parentDir = Directory.GetParent(fullPkgDir)?.FullName;
            if (!string.IsNullOrEmpty(parentDir))
            {
                string siblingCatalog = Path.Combine(parentDir, "asset_catalog.txt");
                if (File.Exists(siblingCatalog))
                {
                    resolvedCookedCatalog = siblingCatalog;
                }
            }
        }

        if (requiredMeshGuids.Count > 0)
        {
            if (resolvedCookedCatalog is null)
            {
                warnings.Add(new("CookedCatalogNotProvided", "warning",
                    $"Package references {requiredMeshGuids.Count} StaticMesh GUID(s), but no cooked asset_catalog.txt was provided or found adjacent to '{fullPkgDir}'.",
                    Hint: "Pass --cooked-catalog <cooked/asset_catalog.txt> to verify cooked .amesh files on disk."));
            }
            else
            {
                string cookedDir = Path.GetDirectoryName(resolvedCookedCatalog) ?? fullPkgDir;
                var cookedMeshes = LoadCatalogEntries(resolvedCookedCatalog)
                    .Where(static e => e.Type is "mesh" or "static_mesh")
                    .ToDictionary(static e => e.Guid, static e => e, StringComparer.OrdinalIgnoreCase);

                foreach (string guid in requiredMeshGuids.OrderBy(static g => g, StringComparer.OrdinalIgnoreCase))
                {
                    if (!cookedMeshes.TryGetValue(guid, out VfxCatalogAssetEntry? cookedEntry))
                    {
                        errors.Add(new("MissingCookedMeshDependency", "error",
                            $"Required VFX StaticMesh GUID '{guid}' is missing from cooked catalog '{resolvedCookedCatalog}'.",
                            Field: "customMeshAssetGuid", FilePath: resolvedCookedCatalog,
                            Hint: "Declare the StaticMesh in assets/asset_catalog.txt and re-cook project assets."));
                        continue;
                    }
                    string cookedMeshFile = Path.Combine(cookedDir, cookedEntry.Path.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(cookedMeshFile))
                    {
                        errors.Add(new("MissingCookedMeshDependency", "error",
                            $"Cooked StaticMesh artifact '{cookedEntry.Path}' for GUID '{guid}' is missing on disk at '{cookedMeshFile}'.",
                            Field: "customMeshAssetGuid", FilePath: cookedMeshFile,
                            Hint: "Re-cook project assets so the published bundle contains all referenced .amesh artifacts."));
                    }
                }
            }
        }

        bool ok = errors.Count == 0 && manifest.Effects.Count > 0 && verifiedCount == manifest.Effects.Count;
        return new VfxReleaseCheckReport(
            ReleaseCheckSchema,
            ok,
            Mode: "isolated_package",
            normalizedTier,
            fullPkgDir,
            expectedDigest,
            manifest.Effects.Count,
            verifiedCount,
            deps.MeshDependencies.Count,
            deps.TextureSlotDependencies.Count,
            errors,
            warnings,
            effectResults);
    }

    public static string SerializeCompact<T>(T value) => JsonSerializer.Serialize(value, CompactJsonOptions);
    public static string SerializeIndented<T>(T value) => JsonSerializer.Serialize(value, IndentedJsonOptions);

    private static AnalysisOutcome AnalyzeDirectory(
        string directoryPath,
        string? catalogPath,
        string? cookedCatalogPath,
        uint maxTick,
        string targetTier)
    {
        string normalizedTier = NormalizeTier(targetTier);
        bool enforceMobile = normalizedTier == "mobile";
        string fullDir = Path.GetFullPath(directoryPath);
        var errors = new List<VfxPackageDiagnostic>();
        var warnings = new List<VfxPackageDiagnostic>();
        var compiled = new List<CompiledProjectEffect>();

        if (!Directory.Exists(fullDir))
        {
            errors.Add(new("VfxDirectoryNotFound", "error", $"VFX directory not found: '{fullDir}'.", FilePath: fullDir));
            return new AnalysisOutcome(fullDir, normalizedTier, null, 0, 0, 0, compiled, null, null, errors, warnings);
        }

        string? resolvedCatalog = ResolveSourceCatalogPath(fullDir, catalogPath, cookedCatalogPath);
        IReadOnlyList<VfxCatalogAssetEntry> sourceCatalogEntries = LoadCatalogEntries(resolvedCatalog);
        var sourceMeshes = sourceCatalogEntries
            .Where(static e => e.Type is "mesh" or "static_mesh")
            .ToDictionary(static e => e.Guid, static e => e, StringComparer.OrdinalIgnoreCase);
        var sourceVfxByPath = sourceCatalogEntries
            .Where(static e => e.Type == "vfx")
            .ToDictionary(static e => e.Path, static e => e.Guid, StringComparer.OrdinalIgnoreCase);

        Dictionary<string, VfxCatalogAssetEntry>? cookedMeshes = null;
        string? cookedCatalogDir = null;
        if (!string.IsNullOrWhiteSpace(cookedCatalogPath))
        {
            string fullCooked = Path.GetFullPath(cookedCatalogPath);
            if (!File.Exists(fullCooked))
            {
                errors.Add(new("MissingCookedCatalog", "error",
                    $"Specified cooked catalog not found: '{fullCooked}'.", FilePath: fullCooked));
            }
            else
            {
                cookedCatalogDir = Path.GetDirectoryName(fullCooked) ?? fullDir;
                cookedMeshes = LoadCatalogEntries(fullCooked)
                    .Where(static e => e.Type is "mesh" or "static_mesh")
                    .ToDictionary(static e => e.Guid, static e => e, StringComparer.OrdinalIgnoreCase);
            }
        }

        IReadOnlyList<string> files = DiscoverProjectVfxFiles(fullDir);
        if (files.Count == 0)
        {
            errors.Add(new("NoVfxAssetsFound", "error", $"No *.vfx.json files found under '{fullDir}'.", FilePath: fullDir));
            return new AnalysisOutcome(fullDir, normalizedTier, resolvedCatalog, 0, 0, 0, compiled, null, null, errors, warnings);
        }

        var seenDocIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var seenAvfxNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int[] keyframes = [0, 6, 10, 18, 26, 36, 44, 54, (int)Math.Min(maxTick, 72u)];
        int passedFiles = 0;
        int failedFiles = 0;

        foreach (string file in files)
        {
            string fullFile = Path.GetFullPath(file);
            int errorBaseline = errors.Count;
            try
            {
                string json = File.ReadAllText(fullFile, Encoding.UTF8);
                VfxEffectDocument doc = VfxEffectDocument.Deserialize(json);

                if (seenDocIds.TryGetValue(doc.Id, out string? priorFile))
                {
                    errors.Add(new("DuplicateDocumentId", "error",
                        $"Duplicate VFX document ID '{doc.Id}' in '{fullFile}' (already defined in '{priorFile}').",
                        DocumentId: doc.Id, FilePath: fullFile, Field: "id",
                        Hint: "Assign each .vfx.json asset a unique document id."));
                }
                else
                {
                    seenDocIds[doc.Id] = fullFile;
                }

                string avfxFileName = MakeSafeAvfxFileName(doc.Id);
                if (seenAvfxNames.TryGetValue(avfxFileName, out string? priorOwner) &&
                    !string.Equals(priorOwner, doc.Id, StringComparison.Ordinal))
                {
                    errors.Add(new("DuplicateAvfxOutputName", "error",
                        $"VFX document '{doc.Id}' maps to '{avfxFileName}', colliding with '{priorOwner}'.",
                        DocumentId: doc.Id, FilePath: fullFile, Field: "id"));
                }
                else
                {
                    seenAvfxNames[avfxFileName] = doc.Id;
                }

                VfxCompileResult compile = VfxBinaryCompiler.Compile(doc);
                foreach (VfxDiagnostic d in compile.Diagnostics)
                {
                    var pkgDiag = new VfxPackageDiagnostic(
                        d.Code,
                        d.Severity == VfxDiagnosticSeverity.Error ? "error" : "warning",
                        d.Message,
                        doc.Id,
                        fullFile,
                        d.Field,
                        d.Hint);
                    if (d.Severity == VfxDiagnosticSeverity.Error) errors.Add(pkgDiag);
                    else if (d.Severity == VfxDiagnosticSeverity.Warning) warnings.Add(pkgDiag);
                }

                if (!compile.IsOk || compile.AvfxBytes is null || compile.AvfxBytes.Length == 0)
                {
                    failedFiles++;
                    continue;
                }

                // Determinism & finite particle verification across 60 Hz keyframes.
                VfxSimulationSummary sim1 = VfxCpuSimulator.Simulate(doc, maxTick, keyframes);
                VfxSimulationSummary sim2 = VfxCpuSimulator.Simulate(doc, maxTick, keyframes);
                if (!AreSimulationsDeterministic(sim1, sim2))
                {
                    errors.Add(new("NonDeterministicSimulation", "error",
                        $"VFX '{doc.Id}' diverged across two identical 60 Hz deterministic simulation passes.",
                        DocumentId: doc.Id, FilePath: fullFile));
                }

                foreach (VfxTickSnapshot snap in sim1.KeyframeSnapshots.Values)
                {
                    bool nonFinite = false;
                    foreach (VfxSimulatedParticle p in snap.Particles)
                    {
                        if (!float.IsFinite(p.Position.X) || !float.IsFinite(p.Position.Y) || !float.IsFinite(p.Position.Z) ||
                            !float.IsFinite(p.Width) || !float.IsFinite(p.Height) || !float.IsFinite(p.Alpha))
                        {
                            errors.Add(new("NonFiniteParticle", "error",
                                $"VFX '{doc.Id}' produced non-finite particle state at tick {snap.Tick}.",
                                DocumentId: doc.Id, FilePath: fullFile));
                            nonFinite = true;
                            break;
                        }
                    }
                    if (nonFinite) break;
                }

                // Extract StaticMesh GUID and texture-slot dependencies.
                var effectMeshGuids = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                var effectTexSlots = new SortedSet<uint>();
                bool usesProceduralOnly = true;
                foreach (VfxEmitterModel em in doc.Emitters)
                {
                    if (em.ProceduralShape == VfxProceduralKind.Texture)
                    {
                        usesProceduralOnly = false;
                        effectTexSlots.Add(em.TextureSlotIndex);
                    }
                    if (!string.IsNullOrWhiteSpace(em.CustomMeshAssetGuid) &&
                        VfxBinaryCompiler.TryParseCanonicalGuidBytes(em.CustomMeshAssetGuid, out byte[] guidBytes) &&
                        guidBytes.Any(static b => b != 0))
                    {
                        string guidNorm = em.CustomMeshAssetGuid.Trim().ToLowerInvariant();
                        effectMeshGuids.Add(guidNorm);
                        if (!sourceMeshes.ContainsKey(guidNorm))
                        {
                            errors.Add(new("UnresolvedCustomMeshGuid", "error",
                                $"Emitter '{em.Id}' in '{doc.Id}' references customMeshAssetGuid '{guidNorm}' not found in catalog.",
                                DocumentId: doc.Id, FilePath: fullFile, Field: "customMeshAssetGuid",
                                Hint: "Declare the StaticMesh in assets/asset_catalog.txt or choose a valid catalog mesh."));
                        }
                        if (cookedMeshes is not null && cookedCatalogDir is not null)
                        {
                            if (!cookedMeshes.TryGetValue(guidNorm, out VfxCatalogAssetEntry? cookedMesh))
                            {
                                errors.Add(new("MissingCookedMeshDependency", "error",
                                    $"Emitter '{em.Id}' in '{doc.Id}' references customMeshAssetGuid '{guidNorm}' absent from cooked catalog.",
                                    DocumentId: doc.Id, FilePath: fullFile, Field: "customMeshAssetGuid",
                                    Hint: "Ensure project assets are cooked before packaging VFX."));
                            }
                            else
                            {
                                string cookedMeshFile = Path.Combine(cookedCatalogDir, cookedMesh.Path.Replace('/', Path.DirectorySeparatorChar));
                                if (!File.Exists(cookedMeshFile))
                                {
                                    errors.Add(new("MissingCookedMeshDependency", "error",
                                        $"Cooked StaticMesh artifact '{cookedMesh.Path}' for GUID '{guidNorm}' is missing on disk.",
                                        DocumentId: doc.Id, FilePath: cookedMeshFile, Field: "customMeshAssetGuid"));
                                }
                            }
                        }
                    }
                }

                (double overdraw, int gpuCount, int customMeshCount, bool desktopPass, bool mobilePass) =
                    VfxBatchVerifier.EvaluateBudget(doc, sim1);
                if (!desktopPass)
                {
                    errors.Add(new("DesktopBudgetExceeded", "error",
                        $"VFX '{doc.Id}' exceeds desktop budget (peak={sim1.PeakLiveParticles}, overdraw={overdraw:0.00}x).",
                        DocumentId: doc.Id, FilePath: fullFile,
                        Hint: "Keep peak live particles <= 65536 and estimated overdraw <= 24.0x."));
                }
                if (enforceMobile && (!mobilePass || gpuCount > 0))
                {
                    errors.Add(new("MobileBudgetExceeded", "error",
                        $"VFX '{doc.Id}' exceeds mobile budget (peak={sim1.PeakLiveParticles}, overdraw={overdraw:0.00}x, gpuEmitters={gpuCount}).",
                        DocumentId: doc.Id, FilePath: fullFile,
                        Hint: "Reduce peak particles <= 256, overdraw <= 4.0x, and set simulationTier to cpu_deterministic."));
                }

                string? catalogGuid = FindVfxCatalogGuid(fullDir, fullFile, sourceVfxByPath);
                string avfxSha = Convert.ToHexStringLower(SHA256.HashData(compile.AvfxBytes));
                string semanticHash = compile.SemanticHash ?? doc.ComputeSemanticHash();
                var entry = new VfxPackageEffectEntry(
                    doc.Id,
                    avfxFileName,
                    catalogGuid,
                    compile.AvfxBytes.Length,
                    avfxSha,
                    semanticHash,
                    doc.Emitters.Count,
                    sim1.PeakLiveParticles,
                    overdraw,
                    gpuCount,
                    customMeshCount,
                    desktopPass,
                    mobilePass,
                    effectMeshGuids.ToArray(),
                    effectTexSlots.ToArray());

                if (errors.Count == errorBaseline)
                {
                    passedFiles++;
                    compiled.Add(new CompiledProjectEffect(fullFile, entry, compile.AvfxBytes, usesProceduralOnly));
                }
                else
                {
                    failedFiles++;
                }
            }
            catch (Exception ex)
            {
                failedFiles++;
                errors.Add(new("ParseOrCompileException", "error",
                    $"Failed to process '{fullFile}': {ex.Message}", FilePath: fullFile));
            }
        }

        if (errors.Count > 0 || compiled.Count == 0)
        {
            return new AnalysisOutcome(fullDir, normalizedTier, resolvedCatalog, files.Count, passedFiles, failedFiles, compiled, null, null, errors, warnings);
        }

        var orderedCompiled = compiled.OrderBy(static c => c.Entry.DocumentId, StringComparer.Ordinal).ToList();
        var orderedEntries = orderedCompiled.Select(static c => c.Entry).ToArray();
        string digest = ComputeDependencyDigest(orderedEntries);

        var meshRefs = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
        var texSlotRefs = new Dictionary<uint, SortedSet<string>>();
        var effectDeps = new List<VfxEffectDependencyEntry>(orderedCompiled.Count);

        foreach (CompiledProjectEffect c in orderedCompiled)
        {
            effectDeps.Add(new VfxEffectDependencyEntry(
                c.Entry.DocumentId,
                c.Entry.RelativeAvfxPath,
                c.Entry.AvfxSha256,
                c.Entry.SemanticHash,
                c.UsesProceduralOnly,
                c.Entry.CustomMeshGuids,
                c.Entry.TextureSlots));
            foreach (string g in c.Entry.CustomMeshGuids)
            {
                if (!meshRefs.TryGetValue(g, out SortedSet<string>? set))
                {
                    set = new SortedSet<string>(StringComparer.Ordinal);
                    meshRefs[g] = set;
                }
                set.Add(c.Entry.DocumentId);
            }
            foreach (uint slot in c.Entry.TextureSlots)
            {
                if (!texSlotRefs.TryGetValue(slot, out SortedSet<string>? set))
                {
                    set = new SortedSet<string>(StringComparer.Ordinal);
                    texSlotRefs[slot] = set;
                }
                set.Add(c.Entry.DocumentId);
            }
        }

        var meshDeps = meshRefs
            .OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new VfxMeshDependencyEntry(
                kv.Key,
                sourceMeshes.TryGetValue(kv.Key, out VfxCatalogAssetEntry? src) ? src.Path : string.Empty,
                cookedMeshes is not null && cookedMeshes.TryGetValue(kv.Key, out VfxCatalogAssetEntry? cooked) ? cooked.Path : null,
                kv.Value.ToArray()))
            .ToArray();

        var texDeps = texSlotRefs
            .OrderBy(static kv => kv.Key)
            .Select(kv => new VfxTextureSlotDependencyEntry(kv.Key, kv.Value.ToArray()))
            .ToArray();

        string? relCatalog = resolvedCatalog is not null && resolvedCatalog.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase)
            ? Path.GetRelativePath(fullDir, resolvedCatalog).Replace('\\', '/')
            : (resolvedCatalog is not null ? Path.GetFileName(resolvedCatalog) : null);

        var manifest = new VfxPackageManifest(
            PackageManifestSchema,
            VfxBinaryCompiler.AvfxSchemaVersion,
            normalizedTier,
            digest,
            orderedEntries);

        var depsManifest = new VfxDependenciesManifest(
            DependenciesSchema,
            normalizedTier,
            digest,
            orderedEntries.Length,
            meshDeps.Length,
            texDeps.Length,
            relCatalog,
            effectDeps,
            meshDeps,
            texDeps);

        return new AnalysisOutcome(
            fullDir, normalizedTier, resolvedCatalog, files.Count, passedFiles, failedFiles,
            orderedCompiled, manifest, depsManifest, errors, warnings);
    }

    private static List<string> CollectVfxFilesRecursive(string rootDir, string currentDir)
    {
        var collected = new List<string>();
        CollectVfxFilesInto(currentDir, collected);
        collected.Sort((a, b) =>
        {
            string ra = Path.GetRelativePath(rootDir, a).Replace('\\', '/');
            string rb = Path.GetRelativePath(rootDir, b).Replace('\\', '/');
            return StringComparer.OrdinalIgnoreCase.Compare(ra, rb);
        });
        return collected;
    }

    private static void CollectVfxFilesInto(string dir, List<string> dst)
    {
        foreach (string file in Directory.GetFiles(dir, "*.vfx.json", SearchOption.TopDirectoryOnly))
        {
            dst.Add(file);
        }
        foreach (string sub in Directory.GetDirectories(dir))
        {
            string name = Path.GetFileName(sub);
            if (ExcludedDirectoryNames.Contains(name)) continue;
            CollectVfxFilesInto(sub, dst);
        }
    }

    private static string? ResolveSourceCatalogPath(string fullDir, string? explicitCatalog, string? cookedCatalogPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitCatalog))
        {
            return Path.GetFullPath(explicitCatalog);
        }
        string inAssets = Path.Combine(fullDir, "assets", "asset_catalog.txt");
        if (File.Exists(inAssets)) return inAssets;
        string direct = Path.Combine(fullDir, "asset_catalog.txt");
        if (File.Exists(direct)) return direct;
        if (!string.IsNullOrWhiteSpace(cookedCatalogPath) && File.Exists(cookedCatalogPath))
        {
            return Path.GetFullPath(cookedCatalogPath);
        }
        return VfxCatalogAssetBrowser.FindDefaultCatalogPath(fullDir);
    }

    private static string? FindVfxCatalogGuid(string projectRoot, string fullFile, Dictionary<string, string> vfxByPath)
    {
        if (vfxByPath.Count == 0) return null;
        string assetsDir = Path.Combine(projectRoot, "assets");
        if (Directory.Exists(assetsDir) && fullFile.StartsWith(assetsDir, StringComparison.OrdinalIgnoreCase))
        {
            string rel = Path.GetRelativePath(assetsDir, fullFile).Replace('\\', '/');
            if (vfxByPath.TryGetValue(rel, out string? guid)) return guid;
        }
        string relRoot = Path.GetRelativePath(projectRoot, fullFile).Replace('\\', '/');
        if (vfxByPath.TryGetValue(relRoot, out string? guid2)) return guid2;
        return null;
    }

    private static bool AreSimulationsDeterministic(VfxSimulationSummary sim1, VfxSimulationSummary sim2)
    {
        if (sim1.PeakLiveParticles != sim2.PeakLiveParticles ||
            sim1.TotalCumulativeParticleTicks != sim2.TotalCumulativeParticleTicks ||
            sim1.KeyframeSnapshots.Count != sim2.KeyframeSnapshots.Count)
        {
            return false;
        }
        foreach ((int tick, VfxTickSnapshot snap1) in sim1.KeyframeSnapshots)
        {
            if (!sim2.KeyframeSnapshots.TryGetValue(tick, out VfxTickSnapshot? snap2) ||
                snap1.TotalLive != snap2.TotalLive ||
                snap1.EmitterTrajectoryHashes.Count != snap2.EmitterTrajectoryHashes.Count)
            {
                return false;
            }
            foreach ((string emId, ulong hash1) in snap1.EmitterTrajectoryHashes)
            {
                if (!snap2.EmitterTrajectoryHashes.TryGetValue(emId, out ulong hash2) || hash1 != hash2)
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static void WriteBytesAtomic(string targetPath, byte[] bytes)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = targetPath + $".tmp.{Guid.NewGuid():N}";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, targetPath, overwrite: true);
    }

    private static void WriteTextAtomic(string targetPath, string content)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = targetPath + $".tmp.{Guid.NewGuid():N}";
        File.WriteAllText(tmp, content, Utf8NoBom);
        File.Move(tmp, targetPath, overwrite: true);
    }
}
