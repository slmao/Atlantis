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

public sealed record VfxPackageTextureEntry(
    uint SlotIndex,
    string RelativeTexturePath,
    string Format,
    int TextureBytes,
    string TextureSha256,
    int Width,
    int Height,
    bool NearestFilter,
    string? SourcePath,
    string? CatalogGuid,
    IReadOnlyList<string> ReferencedBy);

public sealed record VfxPackageManifest(
    string Schema,
    uint AvfxVersion,
    string TargetTier,
    string DependencyDigest,
    IReadOnlyList<VfxPackageEffectEntry> Effects,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<VfxPackageTextureEntry>? Textures = null);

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
    IReadOnlyList<string> ReferencedBy,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? RelativeTexturePath = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Format = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? TextureSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? Width = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? Height = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? NearestFilter = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? SourcePath = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? CatalogGuid = null);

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

    private sealed record StagedProjectTexture(
        VfxPackageTextureEntry Entry,
        byte[] Bytes);

    private sealed record AnalysisOutcome(
        string RootDirectory,
        string TargetTier,
        string? SourceCatalogPath,
        int TotalFiles,
        int PassedFiles,
        int FailedFiles,
        List<CompiledProjectEffect> CompiledEffects,
        List<StagedProjectTexture> StagedTextures,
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

    public static string ComputeDependencyDigest(
        IEnumerable<VfxPackageEffectEntry> effects,
        IEnumerable<VfxPackageTextureEntry>? textures = null)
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
        if (textures is not null)
        {
            foreach (VfxPackageTextureEntry t in textures.OrderBy(static x => x.SlotIndex))
            {
                sb.Append("tex=").Append(t.SlotIndex)
                  .Append('|').Append(t.RelativeTexturePath)
                  .Append('|').Append(t.TextureSha256.ToLowerInvariant())
                  .Append('|').Append(t.Width).Append('x').Append(t.Height)
                  .Append("|nearest=").Append(t.NearestFilter ? '1' : '0')
                  .Append('\n');
            }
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
        string texturesOutDir = Path.Combine(fullOutDir, "textures");
        if (Directory.Exists(texturesOutDir))
        {
            foreach (string staleTex in Directory.GetFiles(texturesOutDir, "*", SearchOption.TopDirectoryOnly))
            {
                File.Delete(staleTex);
            }
        }
        string manifestPath = Path.Combine(fullOutDir, PackageManifestFileName);
        string depsPath = Path.Combine(fullOutDir, DependenciesManifestFileName);

        foreach (CompiledProjectEffect compiled in outcome.CompiledEffects)
        {
            string dstAvfx = Path.Combine(fullOutDir, compiled.Entry.RelativeAvfxPath);
            WriteBytesAtomic(dstAvfx, compiled.AvfxBytes);
        }
        foreach (StagedProjectTexture stagedTex in outcome.StagedTextures)
        {
            string dstTex = Path.Combine(fullOutDir, stagedTex.Entry.RelativeTexturePath.Replace('/', Path.DirectorySeparatorChar));
            WriteBytesAtomic(dstTex, stagedTex.Bytes);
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
        IReadOnlyList<VfxPackageTextureEntry> manifestTextures = manifest.Textures ?? Array.Empty<VfxPackageTextureEntry>();
        string expectedDigest = ComputeDependencyDigest(manifest.Effects, manifestTextures);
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
        var depTexBySlot = deps.TextureSlotDependencies
            .GroupBy(static t => t.SlotIndex)
            .ToDictionary(static g => g.Key, static g => g.First());

        // 2b. Verify all staged texture artifacts (path containment, size, SHA-256, PNG/.atex decode, tier budgets).
        var seenTexSlots = new HashSet<uint>();
        long totalStagedTexVramBytes = 0L;
        if (manifestTextures.Count > VfxTextureCodec.MaxPackageTextureSlots)
        {
            errors.Add(new("TooManyPackageTextures", "error",
                $"Package declares {manifestTextures.Count} staged textures, exceeding limit {VfxTextureCodec.MaxPackageTextureSlots}.",
                FilePath: manifestPath));
        }
        foreach (VfxPackageTextureEntry tex in manifestTextures)
        {
            if (tex.SlotIndex == 0u || tex.SlotIndex > VfxTextureCodec.MaxPackageTextureSlots)
            {
                errors.Add(new("InvalidTextureSlot", "error",
                    $"Staged texture '{tex.RelativeTexturePath}' uses invalid slotIndex {tex.SlotIndex} (expected 1..{VfxTextureCodec.MaxPackageTextureSlots}).",
                    FilePath: manifestPath));
            }
            else if (!seenTexSlots.Add(tex.SlotIndex))
            {
                errors.Add(new("DuplicateTextureSlot", "error",
                    $"Duplicate staged texture slotIndex {tex.SlotIndex} in '{PackageManifestFileName}'.",
                    FilePath: manifestPath));
            }

            if (depTexBySlot.TryGetValue(tex.SlotIndex, out VfxTextureSlotDependencyEntry? depTex))
            {
                if (!string.IsNullOrWhiteSpace(depTex.TextureSha256) &&
                    !string.Equals(depTex.TextureSha256, tex.TextureSha256, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add(new("DependencyManifestMismatch", "error",
                        $"Dependencies manifest SHA-256 for texture slot {tex.SlotIndex} does not match package manifest.",
                        FilePath: depsPath));
                }
            }
            else
            {
                errors.Add(new("DependencyManifestMismatch", "error",
                    $"Staged texture slot {tex.SlotIndex} ('{tex.RelativeTexturePath}') is missing from '{DependenciesManifestFileName}'.",
                    FilePath: depsPath));
            }

            if (!IsSafeRelativePath(tex.RelativeTexturePath) || !VfxTextureCodec.IsSupportedTextureFileName(tex.RelativeTexturePath))
            {
                errors.Add(new("InvalidTexturePath", "error",
                    $"Unsafe or invalid relativeTexturePath '{tex.RelativeTexturePath}' for slot {tex.SlotIndex}.",
                    FilePath: manifestPath));
                continue;
            }

            string texFilePath = Path.GetFullPath(Path.Combine(fullPkgDir, tex.RelativeTexturePath.Replace('/', Path.DirectorySeparatorChar)));
            string pkgPrefix = fullPkgDir.EndsWith(Path.DirectorySeparatorChar) ? fullPkgDir : fullPkgDir + Path.DirectorySeparatorChar;
            if (!texFilePath.StartsWith(pkgPrefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                errors.Add(new("InvalidTexturePath", "error",
                    $"Staged texture path '{tex.RelativeTexturePath}' escapes package directory.",
                    FilePath: manifestPath));
                continue;
            }
            if (!File.Exists(texFilePath))
            {
                errors.Add(new("MissingStagedTexture", "error",
                    $"Staged texture artifact '{tex.RelativeTexturePath}' (slot {tex.SlotIndex}) is missing.",
                    FilePath: texFilePath, Hint: "Rebuild the VFX package via 'Atlantis.Vfx.Cli package'."));
                continue;
            }

            byte[] texBytes = File.ReadAllBytes(texFilePath);
            if (texBytes.Length != tex.TextureBytes)
            {
                errors.Add(new("TextureHashMismatch", "error",
                    $"Staged texture '{tex.RelativeTexturePath}' size mismatch: actual {texBytes.Length} B != declared {tex.TextureBytes} B.",
                    FilePath: texFilePath));
            }
            string actualTexSha = Convert.ToHexStringLower(SHA256.HashData(texBytes));
            if (!string.Equals(actualTexSha, tex.TextureSha256, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add(new("TextureHashMismatch", "error",
                    $"Staged texture '{tex.RelativeTexturePath}' SHA-256 mismatch (actual {actualTexSha}, expected {tex.TextureSha256}).",
                    FilePath: texFilePath, Hint: "Re-package VFX assets; staged texture was modified after packaging."));
            }

            if (!VfxTextureCodec.TryDecodeRgba8(texBytes, tex.RelativeTexturePath, out VfxTextureInfo? texInfo, out _, out string? decErrCode, out string? decErrMsg) ||
                texInfo is null)
            {
                errors.Add(new(decErrCode ?? "InvalidStagedTexture", "error",
                    $"Staged texture '{tex.RelativeTexturePath}' failed decode: {decErrMsg}",
                    FilePath: texFilePath));
                continue;
            }
            if (texInfo.Width != tex.Width || texInfo.Height != tex.Height)
            {
                errors.Add(new("TextureMetadataMismatch", "error",
                    $"Staged texture '{tex.RelativeTexturePath}' dimensions {texInfo.Width}x{texInfo.Height} != manifest {tex.Width}x{tex.Height}.",
                    FilePath: texFilePath));
            }
            if (texInfo.Width > VfxTextureCodec.MaxTextureDimension || texInfo.Height > VfxTextureCodec.MaxTextureDimension)
            {
                errors.Add(new("TextureDimensionExceeded", "error",
                    $"Staged texture '{tex.RelativeTexturePath}' ({texInfo.Width}x{texInfo.Height}) exceeds max dimension {VfxTextureCodec.MaxTextureDimension}.",
                    FilePath: texFilePath));
            }
            if (enforceMobile && (texInfo.Width > VfxTextureCodec.MobileMaxTextureDimension || texInfo.Height > VfxTextureCodec.MobileMaxTextureDimension))
            {
                errors.Add(new("MobileTextureBudgetExceeded", "error",
                    $"Staged texture '{tex.RelativeTexturePath}' ({texInfo.Width}x{texInfo.Height}) exceeds mobile max dimension {VfxTextureCodec.MobileMaxTextureDimension}.",
                    FilePath: texFilePath, Hint: "Resize VFX textures to <= 1024x1024 for mobile publish."));
            }
            totalStagedTexVramBytes += (long)texInfo.Width * texInfo.Height * 4L;
        }
        if (totalStagedTexVramBytes > VfxTextureCodec.DesktopMaxPackageTextureVramBytes)
        {
            errors.Add(new("TextureBudgetExceeded", "error",
                $"Total staged VFX texture RGBA8 footprint ({totalStagedTexVramBytes / (1024.0 * 1024.0):0.00} MiB) exceeds desktop budget ({VfxTextureCodec.DesktopMaxPackageTextureVramBytes / (1024 * 1024)} MiB).",
                FilePath: manifestPath));
        }
        if (enforceMobile && totalStagedTexVramBytes > VfxTextureCodec.MobileMaxPackageTextureVramBytes)
        {
            errors.Add(new("MobileTextureBudgetExceeded", "error",
                $"Total staged VFX texture RGBA8 footprint ({totalStagedTexVramBytes / (1024.0 * 1024.0):0.00} MiB) exceeds mobile budget ({VfxTextureCodec.MobileMaxPackageTextureVramBytes / (1024 * 1024)} MiB).",
                FilePath: manifestPath));
        }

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

    private sealed record ResolvedEmitterTexture(
        string Key,
        string Sha256,
        bool NearestFilter,
        string Format,
        int Width,
        int Height,
        byte[] Bytes,
        string? SourcePath,
        string? CatalogGuid);

    private sealed record ParsedVfxInput(
        string FullFile,
        VfxEffectDocument Doc,
        string AvfxFileName,
        int ErrorBaseline);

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
        var stagedTextures = new List<StagedProjectTexture>();

        if (!Directory.Exists(fullDir))
        {
            errors.Add(new("VfxDirectoryNotFound", "error", $"VFX directory not found: '{fullDir}'.", FilePath: fullDir));
            return new AnalysisOutcome(fullDir, normalizedTier, null, 0, 0, 0, compiled, stagedTextures, null, null, errors, warnings);
        }

        string projectRootForTextures = InferProjectRoot(fullDir);
        string? resolvedCatalog = ResolveSourceCatalogPath(fullDir, catalogPath, cookedCatalogPath);
        string? sourceCatalogDir = resolvedCatalog is not null ? Path.GetDirectoryName(resolvedCatalog) : null;
        IReadOnlyList<VfxCatalogAssetEntry> sourceCatalogEntries = LoadCatalogEntries(resolvedCatalog);
        var sourceMeshes = sourceCatalogEntries
            .Where(static e => e.Type is "mesh" or "static_mesh")
            .ToDictionary(static e => e.Guid, static e => e, StringComparer.OrdinalIgnoreCase);
        var sourceTextures = sourceCatalogEntries
            .Where(static e => e.Type is "texture" or "texture2d")
            .ToDictionary(static e => e.Guid, static e => e, StringComparer.OrdinalIgnoreCase);
        var sourceVfxByPath = sourceCatalogEntries
            .Where(static e => e.Type == "vfx")
            .ToDictionary(static e => e.Path, static e => e.Guid, StringComparer.OrdinalIgnoreCase);

        Dictionary<string, VfxCatalogAssetEntry>? cookedMeshes = null;
        Dictionary<string, VfxCatalogAssetEntry>? cookedTextures = null;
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
                IReadOnlyList<VfxCatalogAssetEntry> cookedEntries = LoadCatalogEntries(fullCooked);
                cookedMeshes = cookedEntries
                    .Where(static e => e.Type is "mesh" or "static_mesh")
                    .ToDictionary(static e => e.Guid, static e => e, StringComparer.OrdinalIgnoreCase);
                cookedTextures = cookedEntries
                    .Where(static e => e.Type is "texture" or "texture2d")
                    .ToDictionary(static e => e.Guid, static e => e, StringComparer.OrdinalIgnoreCase);
            }
        }

        IReadOnlyList<string> files = DiscoverProjectVfxFiles(fullDir);
        if (files.Count == 0)
        {
            errors.Add(new("NoVfxAssetsFound", "error", $"No *.vfx.json files found under '{fullDir}'.", FilePath: fullDir));
            return new AnalysisOutcome(fullDir, normalizedTier, resolvedCatalog, 0, 0, 0, compiled, stagedTextures, null, null, errors, warnings);
        }

        var seenDocIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var seenAvfxNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var parsedInputs = new List<ParsedVfxInput>(files.Count);
        var reservedManualSlots = new HashSet<uint>();
        var resolvedTexPool = new Dictionary<string, ResolvedEmitterTexture>(StringComparer.Ordinal);
        var emitterTexKeyByDocAndEmitter = new Dictionary<(string DocId, string EmitterId), string>();
        var texRefDocsByKey = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        int failedFiles = 0;

        // Pass 1: Deserialize documents, validate document-level uniqueness, and resolve/validate all referenced textures.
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

                foreach (VfxEmitterModel em in doc.Emitters)
                {
                    bool hasPath = !string.IsNullOrWhiteSpace(em.TextureAssetPath);
                    bool hasGuid = !string.IsNullOrWhiteSpace(em.TextureAssetGuid);
                    if (!hasPath && !hasGuid)
                    {
                        if (em.TextureSlotIndex > 0u && em.TextureSlotIndex <= VfxTextureCodec.MaxPackageTextureSlots)
                        {
                            reservedManualSlots.Add(em.TextureSlotIndex);
                        }
                        continue;
                    }
                    if (hasPath && hasGuid)
                    {
                        // VfxBinaryCompiler.Validate reports AmbiguousTextureBinding in Pass 2.
                        continue;
                    }

                    string? resolvedFile = null;
                    string? sourceRelDisplay = null;
                    string? boundGuid = null;
                    string fieldName = hasGuid ? "textureAssetGuid" : "textureAssetPath";

                    if (hasPath)
                    {
                        string normPath = em.TextureAssetPath!.Trim();
                        if (!IsSafeRelativePath(normPath) || !VfxTextureCodec.IsSupportedTextureFileName(normPath))
                        {
                            // VfxBinaryCompiler.Validate reports InvalidTextureAssetPath in Pass 2.
                            continue;
                        }
                        sourceRelDisplay = normPath;
                        resolvedFile = ResolveProjectTexturePath(fullDir, projectRootForTextures, normPath);
                        if (resolvedFile is null)
                        {
                            errors.Add(new("MissingTextureAsset", "error",
                                $"Emitter '{em.Id}' in '{doc.Id}' references textureAssetPath '{normPath}' which does not exist inside project root.",
                                DocumentId: doc.Id, FilePath: fullFile, Field: fieldName,
                                Hint: "Place the .png or .atex texture under assets/vfx/textures/ (or assets/textures/) and update textureAssetPath."));
                            continue;
                        }
                    }
                    else
                    {
                        string guidNorm = em.TextureAssetGuid!.Trim().ToLowerInvariant();
                        if (!VfxBinaryCompiler.TryParseCanonicalGuidBytes(guidNorm, out byte[] gb) || !gb.Any(static b => b != 0))
                        {
                            // VfxBinaryCompiler.Validate reports InvalidTextureAssetGuid in Pass 2.
                            continue;
                        }
                        boundGuid = guidNorm;
                        if (!sourceTextures.TryGetValue(guidNorm, out VfxCatalogAssetEntry? srcTex))
                        {
                            errors.Add(new("UnresolvedTextureGuid", "error",
                                $"Emitter '{em.Id}' in '{doc.Id}' references textureAssetGuid '{guidNorm}' not found in catalog as type=texture.",
                                DocumentId: doc.Id, FilePath: fullFile, Field: fieldName,
                                Hint: "Declare the texture in assets/asset_catalog.txt (type=texture) or bind via textureAssetPath."));
                            continue;
                        }
                        sourceRelDisplay = srcTex.Path;
                        if (cookedTextures is not null && cookedCatalogDir is not null)
                        {
                            if (!cookedTextures.TryGetValue(guidNorm, out VfxCatalogAssetEntry? cookedTex))
                            {
                                errors.Add(new("MissingCookedTextureDependency", "error",
                                    $"Emitter '{em.Id}' in '{doc.Id}' references textureAssetGuid '{guidNorm}' absent from cooked catalog.",
                                    DocumentId: doc.Id, FilePath: fullFile, Field: fieldName,
                                    Hint: "Ensure project texture assets are cooked before packaging VFX."));
                                continue;
                            }
                            string cookedTexFile = Path.Combine(cookedCatalogDir, cookedTex.Path.Replace('/', Path.DirectorySeparatorChar));
                            if (!File.Exists(cookedTexFile))
                            {
                                errors.Add(new("MissingCookedTextureDependency", "error",
                                    $"Cooked texture artifact '{cookedTex.Path}' for GUID '{guidNorm}' is missing on disk.",
                                    DocumentId: doc.Id, FilePath: cookedTexFile, Field: fieldName));
                                continue;
                            }
                            resolvedFile = Path.GetFullPath(cookedTexFile);
                        }
                        else
                        {
                            resolvedFile = ResolveCatalogTextureFilePath(sourceCatalogDir, fullDir, projectRootForTextures, srcTex.Path);
                            if (resolvedFile is null)
                            {
                                errors.Add(new("MissingTextureAsset", "error",
                                    $"Catalog texture '{srcTex.Path}' for GUID '{guidNorm}' does not exist on disk.",
                                    DocumentId: doc.Id, FilePath: fullFile, Field: fieldName));
                                continue;
                            }
                        }
                    }

                    byte[] texBytes = File.ReadAllBytes(resolvedFile);
                    if (!VfxTextureCodec.TryInspect(texBytes, resolvedFile, out VfxTextureInfo? texInfo, out string? texErrCode, out string? texErrMsg) ||
                        texInfo is null)
                    {
                        errors.Add(new(texErrCode ?? "InvalidTextureAsset", "error",
                            $"Emitter '{em.Id}' in '{doc.Id}' texture '{sourceRelDisplay}' failed validation: {texErrMsg}",
                            DocumentId: doc.Id, FilePath: resolvedFile, Field: fieldName,
                            Hint: texErrCode == "UnsupportedAtexDataLayout"
                                ? "Cook VFX texture with uncompressed RGBA8 layout or reference an 8-bit .png via textureAssetPath."
                                : "Provide a valid non-interlaced 8-bit PNG or schema v3 RGBA8 .atex file."));
                        continue;
                    }

                    if (texInfo.Width > VfxTextureCodec.MaxTextureDimension || texInfo.Height > VfxTextureCodec.MaxTextureDimension)
                    {
                        errors.Add(new("TextureDimensionExceeded", "error",
                            $"Emitter '{em.Id}' in '{doc.Id}' texture '{sourceRelDisplay}' ({texInfo.Width}x{texInfo.Height}) exceeds max dimension {VfxTextureCodec.MaxTextureDimension}.",
                            DocumentId: doc.Id, FilePath: resolvedFile, Field: fieldName,
                            Hint: "Resize VFX textures to <= 2048x2048 (<= 1024x1024 for mobile)."));
                        continue;
                    }
                    if (enforceMobile && (texInfo.Width > VfxTextureCodec.MobileMaxTextureDimension || texInfo.Height > VfxTextureCodec.MobileMaxTextureDimension))
                    {
                        errors.Add(new("MobileTextureBudgetExceeded", "error",
                            $"Emitter '{em.Id}' in '{doc.Id}' texture '{sourceRelDisplay}' ({texInfo.Width}x{texInfo.Height}) exceeds mobile max dimension {VfxTextureCodec.MobileMaxTextureDimension}.",
                            DocumentId: doc.Id, FilePath: resolvedFile, Field: fieldName,
                            Hint: "Resize VFX texture atlases to <= 1024x1024 for mobile publish."));
                        continue;
                    }
                    if ((em.FlipbookCols > 1 || em.FlipbookRows > 1) &&
                        (texInfo.Width % em.FlipbookCols != 0 || texInfo.Height % em.FlipbookRows != 0))
                    {
                        warnings.Add(new("FlipbookAtlasNotDivisible", "warning",
                            $"Emitter '{em.Id}' in '{doc.Id}' texture '{sourceRelDisplay}' ({texInfo.Width}x{texInfo.Height}) is not evenly divisible by flipbook grid {em.FlipbookCols}x{em.FlipbookRows}.",
                            DocumentId: doc.Id, FilePath: resolvedFile, Field: "flipbookCols",
                            Hint: "Align atlas pixel dimensions to multiples of flipbookCols and flipbookRows to prevent UV seam bleeding."));
                    }

                    string sha256 = Convert.ToHexStringLower(SHA256.HashData(texBytes));
                    string dedupKey = $"{sha256}|{(em.TextureNearestFilter ? '1' : '0')}";
                    if (!resolvedTexPool.ContainsKey(dedupKey))
                    {
                        resolvedTexPool[dedupKey] = new ResolvedEmitterTexture(
                            dedupKey,
                            sha256,
                            em.TextureNearestFilter,
                            texInfo.Format,
                            texInfo.Width,
                            texInfo.Height,
                            texBytes,
                            sourceRelDisplay,
                            boundGuid);
                    }
                    emitterTexKeyByDocAndEmitter[(doc.Id, em.Id)] = dedupKey;
                    if (!texRefDocsByKey.TryGetValue(dedupKey, out SortedSet<string>? refSet))
                    {
                        refSet = new SortedSet<string>(StringComparer.Ordinal);
                        texRefDocsByKey[dedupKey] = refSet;
                    }
                    refSet.Add(doc.Id);
                }

                parsedInputs.Add(new ParsedVfxInput(fullFile, doc, avfxFileName, errorBaseline));
            }
            catch (Exception ex)
            {
                failedFiles++;
                errors.Add(new("ParseOrCompileException", "error",
                    $"Failed to process '{fullFile}': {ex.Message}", FilePath: fullFile));
            }
        }

        // Assign deterministic canonical logical slot indices (1..63) to deduplicated textures, skipping manual raw slots.
        var slotByTexKey = new Dictionary<string, uint>(StringComparer.Ordinal);
        long totalStagedTexVramBytes = 0L;
        uint nextAutoSlot = 1u;
        foreach (ResolvedEmitterTexture tex in resolvedTexPool.Values
                     .OrderBy(static t => t.Sha256, StringComparer.Ordinal)
                     .ThenBy(static t => t.NearestFilter ? 1 : 0))
        {
            while (nextAutoSlot <= VfxTextureCodec.MaxPackageTextureSlots && reservedManualSlots.Contains(nextAutoSlot))
            {
                nextAutoSlot++;
            }
            if (nextAutoSlot > VfxTextureCodec.MaxPackageTextureSlots)
            {
                errors.Add(new("TooManyPackageTextures", "error",
                    $"VFX package requires more than {VfxTextureCodec.MaxPackageTextureSlots} unique texture slots.",
                    FilePath: fullDir, Hint: "Consolidate VFX sprite sheets into texture atlases (<= 63 unique texture slots per package)."));
                break;
            }

            uint assignedSlot = nextAutoSlot++;
            slotByTexKey[tex.Key] = assignedSlot;
            totalStagedTexVramBytes += (long)tex.Width * tex.Height * 4L;
            string ext = tex.Format == "atex" ? ".atex" : ".png";
            string relTexPath = $"textures/tex_{assignedSlot:D2}_{tex.Sha256[..8]}{ext}";
            string[] refDocs = texRefDocsByKey.TryGetValue(tex.Key, out SortedSet<string>? set)
                ? set.ToArray()
                : Array.Empty<string>();
            var texEntry = new VfxPackageTextureEntry(
                assignedSlot,
                relTexPath,
                tex.Format,
                tex.Bytes.Length,
                tex.Sha256,
                tex.Width,
                tex.Height,
                tex.NearestFilter,
                tex.SourcePath,
                tex.CatalogGuid,
                refDocs);
            stagedTextures.Add(new StagedProjectTexture(texEntry, tex.Bytes));
        }

        if (totalStagedTexVramBytes > VfxTextureCodec.DesktopMaxPackageTextureVramBytes)
        {
            errors.Add(new("TextureBudgetExceeded", "error",
                $"Total VFX package RGBA8 texture footprint ({totalStagedTexVramBytes / (1024.0 * 1024.0):0.00} MiB) exceeds desktop budget ({VfxTextureCodec.DesktopMaxPackageTextureVramBytes / (1024 * 1024)} MiB).",
                FilePath: fullDir));
        }
        if (enforceMobile && totalStagedTexVramBytes > VfxTextureCodec.MobileMaxPackageTextureVramBytes)
        {
            errors.Add(new("MobileTextureBudgetExceeded", "error",
                $"Total VFX package RGBA8 texture footprint ({totalStagedTexVramBytes / (1024.0 * 1024.0):0.00} MiB) exceeds mobile budget ({VfxTextureCodec.MobileMaxPackageTextureVramBytes / (1024 * 1024)} MiB).",
                FilePath: fullDir, Hint: "Downscale mobile VFX atlases so combined RGBA8 memory stays <= 16 MiB."));
        }

        // Pass 2: Compile cloned documents with assigned logical texture slots, verify determinism/finiteness/budgets & mesh deps.
        int[] keyframes = [0, 6, 10, 18, 26, 36, 44, 54, (int)Math.Min(maxTick, 72u)];
        int passedFiles = 0;

        foreach (ParsedVfxInput input in parsedInputs)
        {
            string fullFile = input.FullFile;
            VfxEffectDocument doc = input.Doc;
            string avfxFileName = input.AvfxFileName;
            int errorBaseline = input.ErrorBaseline;
            try
            {
                VfxEffectDocument compileDoc = doc.Clone();
                foreach (VfxEmitterModel em in compileDoc.Emitters)
                {
                    if (emitterTexKeyByDocAndEmitter.TryGetValue((doc.Id, em.Id), out string? key) &&
                        slotByTexKey.TryGetValue(key, out uint assignedSlot))
                    {
                        em.TextureSlotIndex = assignedSlot;
                    }
                }

                VfxCompileResult compile = VfxBinaryCompiler.Compile(compileDoc);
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
                VfxSimulationSummary sim1 = VfxCpuSimulator.Simulate(compileDoc, maxTick, keyframes);
                VfxSimulationSummary sim2 = VfxCpuSimulator.Simulate(compileDoc, maxTick, keyframes);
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
                foreach (VfxEmitterModel em in compileDoc.Emitters)
                {
                    bool hasTexBinding = !string.IsNullOrWhiteSpace(em.TextureAssetPath) || !string.IsNullOrWhiteSpace(em.TextureAssetGuid);
                    if (em.ProceduralShape == VfxProceduralKind.Texture || hasTexBinding)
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
                    VfxBatchVerifier.EvaluateBudget(compileDoc, sim1);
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
                string semanticHash = doc.ComputeSemanticHash();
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
            return new AnalysisOutcome(fullDir, normalizedTier, resolvedCatalog, files.Count, passedFiles, failedFiles, compiled, stagedTextures, null, null, errors, warnings);
        }

        var orderedCompiled = compiled.OrderBy(static c => c.Entry.DocumentId, StringComparer.Ordinal).ToList();
        var orderedEntries = orderedCompiled.Select(static c => c.Entry).ToArray();
        var orderedTexEntries = stagedTextures
            .OrderBy(static t => t.Entry.SlotIndex)
            .Select(static t => t.Entry)
            .ToArray();
        var stagedTexBySlot = orderedTexEntries.ToDictionary(static t => t.SlotIndex);
        string digest = ComputeDependencyDigest(orderedEntries, orderedTexEntries);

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
            .Select(kv =>
            {
                if (stagedTexBySlot.TryGetValue(kv.Key, out VfxPackageTextureEntry? staged))
                {
                    return new VfxTextureSlotDependencyEntry(
                        kv.Key,
                        kv.Value.ToArray(),
                        staged.RelativeTexturePath,
                        staged.Format,
                        staged.TextureSha256,
                        staged.Width,
                        staged.Height,
                        staged.NearestFilter,
                        staged.SourcePath,
                        staged.CatalogGuid);
                }
                return new VfxTextureSlotDependencyEntry(kv.Key, kv.Value.ToArray());
            })
            .ToArray();

        string? relCatalog = resolvedCatalog is not null && resolvedCatalog.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase)
            ? Path.GetRelativePath(fullDir, resolvedCatalog).Replace('\\', '/')
            : (resolvedCatalog is not null ? Path.GetFileName(resolvedCatalog) : null);

        var manifest = new VfxPackageManifest(
            PackageManifestSchema,
            VfxBinaryCompiler.AvfxSchemaVersion,
            normalizedTier,
            digest,
            orderedEntries,
            orderedTexEntries.Length > 0 ? orderedTexEntries : null);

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
            orderedCompiled, stagedTextures, manifest, depsManifest, errors, warnings);
    }

    private static string InferProjectRoot(string fullDir)
    {
        var dirInfo = new DirectoryInfo(fullDir);
        if (dirInfo.Name.Equals("vfx", StringComparison.OrdinalIgnoreCase) &&
            dirInfo.Parent is { } parent &&
            parent.Name.Equals("assets", StringComparison.OrdinalIgnoreCase) &&
            parent.Parent is { } grandParent)
        {
            return grandParent.FullName;
        }
        if (dirInfo.Name.Equals("assets", StringComparison.OrdinalIgnoreCase) && dirInfo.Parent is { } p)
        {
            return p.FullName;
        }
        return fullDir;
    }

    private static string? ResolveProjectTexturePath(string scanDir, string projectRoot, string safeRelativePath)
    {
        string osRel = safeRelativePath.Replace('/', Path.DirectorySeparatorChar);
        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string[] roots =
        [
            scanDir,
            projectRoot,
            Path.Combine(projectRoot, "assets"),
        ];
        foreach (string root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            string fullRoot = Path.GetFullPath(root);
            string prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
            string candidate = Path.GetFullPath(Path.Combine(fullRoot, osRel));
            if (candidate.StartsWith(prefix, cmp) && File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    private static string? ResolveCatalogTextureFilePath(string? catalogDir, string scanDir, string projectRoot, string catalogPath)
    {
        string osRel = catalogPath.Replace('/', Path.DirectorySeparatorChar);
        if (!string.IsNullOrWhiteSpace(catalogDir))
        {
            string inCat = Path.GetFullPath(Path.Combine(catalogDir, osRel));
            if (File.Exists(inCat)) return inCat;
        }
        return ResolveProjectTexturePath(scanDir, projectRoot, catalogPath.Replace('\\', '/'));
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
