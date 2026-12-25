using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

// Read-only runtime metadata for one compiled .avfx entry inside atlantis.vfx_package/1 (Spec 0312 R1 / ADR 0346 D1).
public sealed class VfxPackageEffectMetadata
{
    public string DocumentId { get; init; } = string.Empty;
    public string RelativeAvfxPath { get; init; } = string.Empty;
    public string? CatalogGuid { get; init; }
    public int AvfxBytes { get; init; }
    public string AvfxSha256 { get; init; } = string.Empty;
    public string SemanticHash { get; init; } = string.Empty;
    public int EmitterCount { get; init; }
    public int PeakLiveParticles { get; init; }
    public double EstimatedPeakOverdraw { get; init; }
    public int GpuComputeEmitterCount { get; init; }
    public int CustomMeshEmitterCount { get; init; }
    public bool DesktopBudgetPass { get; init; }
    public bool MobileBudgetPass { get; init; }
    public IReadOnlyList<string> CustomMeshGuids { get; init; } = Array.Empty<string>();
    public IReadOnlyList<uint> TextureSlots { get; init; } = Array.Empty<uint>();
}

// Parsed read-only atlantis.vfx_package/1 manifest catalog loaded without Authoring assembly references (Spec 0312 R1, Spec 0314 R1).
public sealed class VfxPackageCatalog
{
    private readonly Dictionary<string, VfxPackageEffectMetadata> _byId;
    private readonly Dictionary<AssetGuid, VfxPackageEffectMetadata> _byGuid;

    internal VfxPackageCatalog(
        string packageDirectory,
        string targetTier,
        string dependencyDigest,
        IReadOnlyList<VfxPackageEffectMetadata> effects,
        Dictionary<string, VfxPackageEffectMetadata> byId,
        Dictionary<AssetGuid, VfxPackageEffectMetadata> byGuid)
    {
        PackageDirectory = packageDirectory;
        TargetTier = targetTier;
        DependencyDigest = dependencyDigest;
        Effects = effects;
        _byId = byId;
        _byGuid = byGuid;
    }

    public string PackageDirectory { get; }
    public string TargetTier { get; }
    public string DependencyDigest { get; }
    public IReadOnlyList<VfxPackageEffectMetadata> Effects { get; }

    public bool TryGetEffect(string documentId, out VfxPackageEffectMetadata? entry) =>
        _byId.TryGetValue(documentId, out entry);

    public bool TryGetEffect(AssetGuid effectGuid, out VfxPackageEffectMetadata? entry)
    {
        if (effectGuid.IsNil)
        {
            entry = null;
            return false;
        }
        return _byGuid.TryGetValue(effectGuid, out entry);
    }
}

// Owns registered native/headless VfxProgramHandles for a loaded atlantis.vfx_package/1 bundle (Spec 0312 R1 / ADR 0346 D1, Spec 0314 R1).
public sealed class LoadedVfxPackage : IDisposable
{
    private readonly IVfxView _vfx;
    private readonly Dictionary<string, VfxProgramHandle> _programs;
    private readonly Dictionary<AssetGuid, VfxProgramHandle> _programsByGuid;
    private bool _disposed;

    internal LoadedVfxPackage(
        IVfxView vfx,
        VfxPackageCatalog catalog,
        Dictionary<string, VfxProgramHandle> programs,
        Dictionary<AssetGuid, VfxProgramHandle> programsByGuid)
    {
        _vfx = vfx;
        Catalog = catalog;
        _programs = programs;
        _programsByGuid = programsByGuid;
    }

    public VfxPackageCatalog Catalog { get; }
    public string PackageDirectory => Catalog.PackageDirectory;
    public string DependencyDigest => Catalog.DependencyDigest;
    public int EffectCount => _programs.Count;
    public bool IsDisposed => _disposed;
    public IReadOnlyCollection<string> RegisteredEffectIds => _programs.Keys;

    public bool TryGetProgram(string documentId, out VfxProgramHandle handle)
    {
        if (_disposed || string.IsNullOrEmpty(documentId))
        {
            handle = VfxProgramHandle.Invalid;
            return false;
        }
        return _programs.TryGetValue(documentId, out handle);
    }

    public bool TryGetProgram(AssetGuid effectGuid, out VfxProgramHandle handle)
    {
        if (_disposed || effectGuid.IsNil)
        {
            handle = VfxProgramHandle.Invalid;
            return false;
        }
        return _programsByGuid.TryGetValue(effectGuid, out handle);
    }

    public VfxProgramHandle GetProgram(string documentId)
    {
        if (TryGetProgram(documentId, out VfxProgramHandle handle))
            return handle;
        throw new KeyNotFoundException($"VFX effect '{documentId}' is not registered in package '{PackageDirectory}'.");
    }

    // Steady-state zero-allocation one-shot trigger by documentId.
    public VfxInstanceHandle PlayOneShot(
        string documentId,
        Vector3 position,
        Vector3 normal,
        float scale = 1.0f,
        uint? seed = null)
    {
        if (!TryGetProgram(documentId, out VfxProgramHandle program))
            return VfxInstanceHandle.Invalid;
        return _vfx.PlayOneShot(program, position, normal, scale, seed);
    }

    // Steady-state zero-allocation one-shot trigger by AssetGuid (catalog GUID or DeriveEffectGuid(documentId)).
    public VfxInstanceHandle PlayOneShot(
        AssetGuid effectGuid,
        Vector3 position,
        Vector3 normal,
        float scale = 1.0f,
        uint? seed = null)
    {
        if (!TryGetProgram(effectGuid, out VfxProgramHandle program))
            return VfxInstanceHandle.Invalid;
        return _vfx.PlayOneShot(program, position, normal, scale, seed);
    }

    // Steady-state zero-allocation looping trigger by documentId.
    public VfxInstanceHandle PlayLooping(
        string documentId,
        Vector3 position,
        Vector3 normal,
        float scale = 1.0f,
        uint? seed = null)
    {
        if (!TryGetProgram(documentId, out VfxProgramHandle program))
            return VfxInstanceHandle.Invalid;
        return _vfx.PlayLooping(program, position, normal, scale, seed);
    }

    // Steady-state zero-allocation looping trigger by AssetGuid.
    public VfxInstanceHandle PlayLooping(
        AssetGuid effectGuid,
        Vector3 position,
        Vector3 normal,
        float scale = 1.0f,
        uint? seed = null)
    {
        if (!TryGetProgram(effectGuid, out VfxProgramHandle program))
            return VfxInstanceHandle.Invalid;
        return _vfx.PlayLooping(program, position, normal, scale, seed);
    }

    // Starts a looping effect and immediately attaches it to a live entity transform.
    public VfxInstanceHandle PlayAttachedLooping(
        string documentId,
        EntityGuid entity,
        Vector3 localOffset = default,
        float scale = 1.0f,
        bool followRotation = true,
        bool autoDrainOnDestroy = true,
        uint? seed = null)
    {
        if (!TryGetProgram(documentId, out VfxProgramHandle program))
            return VfxInstanceHandle.Invalid;
        return PlayAttachedCore(program, entity, localOffset, scale, looping: true, followRotation, autoDrainOnDestroy, seed);
    }

    // Starts a looping or one-shot effect by AssetGuid and immediately attaches it to a live entity transform.
    public VfxInstanceHandle PlayAttached(
        AssetGuid effectGuid,
        EntityGuid entity,
        Vector3 localOffset = default,
        float scale = 1.0f,
        bool looping = true,
        bool followRotation = true,
        bool autoDrainOnDestroy = true,
        uint? seed = null)
    {
        if (!TryGetProgram(effectGuid, out VfxProgramHandle program))
            return VfxInstanceHandle.Invalid;
        return PlayAttachedCore(program, entity, localOffset, scale, looping, followRotation, autoDrainOnDestroy, seed);
    }

    private VfxInstanceHandle PlayAttachedCore(
        VfxProgramHandle program,
        EntityGuid entity,
        Vector3 localOffset,
        float scale,
        bool looping,
        bool followRotation,
        bool autoDrainOnDestroy,
        uint? seed)
    {
        VfxInstanceHandle inst = looping
            ? _vfx.PlayLooping(program, localOffset, Vector3.UnitY, scale, seed)
            : _vfx.PlayOneShot(program, localOffset, Vector3.UnitY, scale, seed);
        if (inst.IsValid)
        {
            _vfx.AttachToEntity(inst, entity, localOffset, scale, followRotation, autoDrainOnDestroy);
        }
        return inst;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (VfxProgramHandle handle in _programs.Values)
        {
            if (handle.IsValid)
            {
                _vfx.ReleaseProgram(handle);
            }
        }
        _programs.Clear();
        _programsByGuid.Clear();
    }
}

// Pure-runtime, zero-authoring loader for compiled atlantis.vfx_package/1 bundles (Spec 0312 R1 / ADR 0346 D1).
// Mirrors AnimationGraphLoader (ADR 0314): zero Atlantis.Vfx.Authoring reference, zero NuGet, zero P/Invoke.
public static class VfxPackageLoader
{
    public const string PackageSchemaVersion = "atlantis.vfx_package/1";
    public const string PackageManifestFileName = "vfx_package.manifest.json";
    public const uint ExpectedAvfxVersion = 5u;
    private const uint MaxEmitters = 32u;
    private const string EffectGuidPrefix = "atlantis.vfx.effect.guid/1:";

    // Deterministic RFC-4122 v5 UUID derived from a VFX documentId (Spec 0314 R1 / ADR 0348 D2).
    // Matches Atlantis.Vfx.Authoring.VfxEffectDocument.DeriveEffectGuidString byte-for-byte.
    public static AssetGuid DeriveEffectGuid(string documentId)
    {
        if (string.IsNullOrWhiteSpace(documentId))
            throw new ArgumentException("VFX documentId must be non-empty.", nameof(documentId));
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(EffectGuidPrefix + documentId.Trim()));
        Span<byte> bytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(bytes);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new AssetGuid(new Guid(bytes, bigEndian: true));
    }

    public static VfxPackageCatalog LoadManifest(string packageDirectory)
    {
        if (string.IsNullOrWhiteSpace(packageDirectory))
            throw new ArgumentException("Package directory must be non-empty.", nameof(packageDirectory));

        string fullDir = Path.GetFullPath(packageDirectory);
        string manifestPath = Path.Combine(fullDir, PackageManifestFileName);
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException($"VFX package manifest not found: '{manifestPath}'.", manifestPath);

        string json = File.ReadAllText(manifestPath, Encoding.UTF8);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"VFX package manifest '{manifestPath}' must be a JSON object.");

        string schema = ReadRequiredString(root, "schema", manifestPath);
        if (!string.Equals(schema, PackageSchemaVersion, StringComparison.Ordinal))
            throw new InvalidDataException($"Unsupported VFX package manifest schema '{schema}' (expected '{PackageSchemaVersion}').");

        if (!root.TryGetProperty("avfxVersion", out JsonElement verEl) || !verEl.TryGetUInt32(out uint avfxVersion) ||
            avfxVersion != ExpectedAvfxVersion)
        {
            throw new InvalidDataException($"Unsupported VFX package avfxVersion in '{manifestPath}' (expected {ExpectedAvfxVersion}).");
        }

        string targetTier = root.TryGetProperty("targetTier", out JsonElement tierEl) && tierEl.ValueKind == JsonValueKind.String
            ? (tierEl.GetString() ?? "desktop")
            : "desktop";
        string dependencyDigest = ReadRequiredString(root, "dependencyDigest", manifestPath);

        if (!root.TryGetProperty("effects", out JsonElement effectsEl) || effectsEl.ValueKind != JsonValueKind.Array ||
            effectsEl.GetArrayLength() == 0)
        {
            throw new InvalidDataException($"VFX package manifest '{manifestPath}' must declare at least one effect.");
        }

        var effects = new List<VfxPackageEffectMetadata>(effectsEl.GetArrayLength());
        var byId = new Dictionary<string, VfxPackageEffectMetadata>(StringComparer.Ordinal);
        var byGuid = new Dictionary<AssetGuid, VfxPackageEffectMetadata>();
        foreach (JsonElement e in effectsEl.EnumerateArray())
        {
            string docId = ReadRequiredString(e, "documentId", manifestPath);
            string relPath = ReadRequiredString(e, "relativeAvfxPath", manifestPath);
            // Validate path containment up front so directory traversal fails immediately at manifest load time.
            _ = ResolvePackageArtifactPath(fullDir, relPath);
            if (!relPath.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"VFX artifact path '{relPath}' for '{docId}' must end with '.avfx'.");

            int avfxBytes = e.TryGetProperty("avfxBytes", out JsonElement bEl) && bEl.TryGetInt32(out int bVal) && bVal >= 32
                ? bVal
                : throw new InvalidDataException($"Invalid avfxBytes for effect '{docId}' in '{manifestPath}'.");
            string avfxSha = ReadRequiredString(e, "avfxSha256", manifestPath);
            string semanticHash = e.TryGetProperty("semanticHash", out JsonElement shEl) && shEl.ValueKind == JsonValueKind.String
                ? (shEl.GetString() ?? string.Empty)
                : string.Empty;
            string? catalogGuid = e.TryGetProperty("catalogGuid", out JsonElement cgEl) && cgEl.ValueKind == JsonValueKind.String
                ? cgEl.GetString()
                : null;

            var meshGuids = new List<string>();
            if (e.TryGetProperty("customMeshGuids", out JsonElement mgEl) && mgEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in mgEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } g)
                        meshGuids.Add(g);
                }
            }
            var texSlots = new List<uint>();
            if (e.TryGetProperty("textureSlots", out JsonElement tsEl) && tsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in tsEl.EnumerateArray())
                {
                    if (item.TryGetUInt32(out uint slot)) texSlots.Add(slot);
                }
            }

            var meta = new VfxPackageEffectMetadata
            {
                DocumentId = docId,
                RelativeAvfxPath = relPath,
                CatalogGuid = catalogGuid,
                AvfxBytes = avfxBytes,
                AvfxSha256 = avfxSha,
                SemanticHash = semanticHash,
                EmitterCount = e.TryGetProperty("emitterCount", out JsonElement ecEl) && ecEl.TryGetInt32(out int ec) ? ec : 0,
                PeakLiveParticles = e.TryGetProperty("peakLiveParticles", out JsonElement pkEl) && pkEl.TryGetInt32(out int pk) ? pk : 0,
                EstimatedPeakOverdraw = e.TryGetProperty("estimatedPeakOverdraw", out JsonElement odEl) && odEl.TryGetDouble(out double od) ? od : 0.0,
                GpuComputeEmitterCount = e.TryGetProperty("gpuComputeEmitterCount", out JsonElement gpEl) && gpEl.TryGetInt32(out int gp) ? gp : 0,
                CustomMeshEmitterCount = e.TryGetProperty("customMeshEmitterCount", out JsonElement cmEl) && cmEl.TryGetInt32(out int cm) ? cm : 0,
                DesktopBudgetPass = !e.TryGetProperty("desktopBudgetPass", out JsonElement dpEl) || dpEl.GetBoolean(),
                MobileBudgetPass = e.TryGetProperty("mobileBudgetPass", out JsonElement mpEl) && mpEl.GetBoolean(),
                CustomMeshGuids = meshGuids.ToArray(),
                TextureSlots = texSlots.ToArray(),
            };

            if (!byId.TryAdd(docId, meta))
                throw new InvalidDataException($"Duplicate VFX documentId '{docId}' in '{manifestPath}'.");
            byGuid[DeriveEffectGuid(docId)] = meta;
            if (!string.IsNullOrWhiteSpace(catalogGuid) && AssetGuid.TryParse(catalogGuid, out AssetGuid explicitGuid) && !explicitGuid.IsNil)
                byGuid[explicitGuid] = meta;
            effects.Add(meta);
        }

        return new VfxPackageCatalog(fullDir, targetTier, dependencyDigest, effects.ToArray(), byId, byGuid);
    }

    public static byte[] ReadEffectAvfxBytes(
        string packageDirectory,
        VfxPackageEffectMetadata effect,
        bool verifySha256 = true)
    {
        ArgumentNullException.ThrowIfNull(effect);
        string fullPath = ResolvePackageArtifactPath(packageDirectory, effect.RelativeAvfxPath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Compiled VFX artifact '{effect.RelativeAvfxPath}' not found for '{effect.DocumentId}'.", fullPath);

        byte[] bytes = File.ReadAllBytes(fullPath);
        if (bytes.Length != effect.AvfxBytes)
        {
            throw new InvalidDataException(
                $"VFX artifact '{effect.RelativeAvfxPath}' size mismatch for '{effect.DocumentId}': actual {bytes.Length} B != declared {effect.AvfxBytes} B.");
        }
        VerifyAvfxBinaryHeader(bytes, effect.DocumentId, effect.RelativeAvfxPath);

        if (verifySha256)
        {
            string actualSha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!string.Equals(actualSha, effect.AvfxSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"VFX artifact '{effect.RelativeAvfxPath}' SHA-256 mismatch for '{effect.DocumentId}': actual '{actualSha}', expected '{effect.AvfxSha256}'.");
            }
        }
        return bytes;
    }

    public static LoadedVfxPackage LoadAndRegister(
        IVfxView vfx,
        string packageDirectory,
        bool verifySha256 = true)
    {
        ArgumentNullException.ThrowIfNull(vfx);
        VfxPackageCatalog catalog = LoadManifest(packageDirectory);
        var registered = new Dictionary<string, VfxProgramHandle>(catalog.Effects.Count, StringComparer.Ordinal);
        var registeredByGuid = new Dictionary<AssetGuid, VfxProgramHandle>(catalog.Effects.Count * 2);
        try
        {
            foreach (VfxPackageEffectMetadata effect in catalog.Effects)
            {
                byte[] avfxBytes = ReadEffectAvfxBytes(catalog.PackageDirectory, effect, verifySha256);
                VfxProgramHandle handle = vfx.RegisterProgramAvfx(avfxBytes);
                if (!handle.IsValid)
                {
                    throw new InvalidOperationException(
                        $"Failed to register VFX program '{effect.DocumentId}' from '{effect.RelativeAvfxPath}'.");
                }
                registered[effect.DocumentId] = handle;
                registeredByGuid[DeriveEffectGuid(effect.DocumentId)] = handle;
                if (!string.IsNullOrWhiteSpace(effect.CatalogGuid) &&
                    AssetGuid.TryParse(effect.CatalogGuid, out AssetGuid explicitGuid) && !explicitGuid.IsNil)
                {
                    registeredByGuid[explicitGuid] = handle;
                }
            }
            return new LoadedVfxPackage(vfx, catalog, registered, registeredByGuid);
        }
        catch
        {
            foreach (VfxProgramHandle prior in registered.Values)
            {
                if (prior.IsValid)
                {
                    vfx.ReleaseProgram(prior);
                }
            }
            throw;
        }
    }

    // Skips cleanly when running against EmptyVfxView or when no vfx_package.manifest.json exists,
    // while still throwing on corrupt or tampered packages if a manifest is present on a live/headless IVfxView.
    public static bool TryLoadAndRegister(
        IVfxView? vfx,
        string? packageDirectory,
        out LoadedVfxPackage? package,
        bool verifySha256 = true)
    {
        package = null;
        if (vfx is null or EmptyVfxView || string.IsNullOrWhiteSpace(packageDirectory))
            return false;

        string manifestPath = Path.Combine(Path.GetFullPath(packageDirectory), PackageManifestFileName);
        if (!File.Exists(manifestPath))
            return false;

        package = LoadAndRegister(vfx, packageDirectory, verifySha256);
        return true;
    }

    public static string? TryFindPackageDirectory(params string?[] candidateRoots)
    {
        foreach (string? candidate in candidateRoots)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            string full = Path.GetFullPath(candidate);
            if (HasManifest(full)) return full;
            string cooked = Path.Combine(full, "cooked", "vfx_package");
            if (HasManifest(cooked)) return cooked;
            string devCooked = Path.Combine(full, ".atlantis", "cooked", "vfx_package");
            if (HasManifest(devCooked)) return devCooked;
            string assetsPkg = Path.Combine(full, "assets", "vfx_package");
            if (HasManifest(assetsPkg)) return assetsPkg;
        }
        return null;
    }

    private static bool HasManifest(string dir) =>
        Directory.Exists(dir) && File.Exists(Path.Combine(dir, PackageManifestFileName));

    private static string ResolvePackageArtifactPath(string packageDirectory, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath) ||
            relativePath.Contains('\\') || relativePath.Contains(':'))
        {
            throw new InvalidDataException($"Invalid VFX package artifact relative path '{relativePath}'.");
        }
        string rootFull = Path.GetFullPath(packageDirectory);
        string rootPrefix = rootFull.EndsWith(Path.DirectorySeparatorChar) ? rootFull : rootFull + Path.DirectorySeparatorChar;
        string targetFull = Path.GetFullPath(Path.Combine(rootFull, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!targetFull.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"VFX package artifact path '{relativePath}' escapes package directory.");
        return targetFull;
    }

    private static void VerifyAvfxBinaryHeader(byte[] bytes, string documentId, string relativePath)
    {
        if (bytes.Length < 32 || bytes[0] != (byte)'A' || bytes[1] != (byte)'V' ||
            bytes[2] != (byte)'F' || bytes[3] != (byte)'X')
        {
            throw new InvalidDataException($"Invalid .avfx magic header in '{relativePath}' for '{documentId}'.");
        }
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4));
        if (version != ExpectedAvfxVersion)
        {
            throw new InvalidDataException(
                $"Unsupported .avfx version {version} in '{relativePath}' for '{documentId}' (expected {ExpectedAvfxVersion}).");
        }
        uint tickHz = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8, 4));
        if (tickHz != 60u)
        {
            throw new InvalidDataException(
                $"Invalid .avfx tickHz {tickHz} in '{relativePath}' for '{documentId}' (expected 60).");
        }
        uint emitterCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(20, 4));
        if (emitterCount == 0u || emitterCount > MaxEmitters)
        {
            throw new InvalidDataException(
                $"Invalid .avfx emitterCount {emitterCount} in '{relativePath}' for '{documentId}'.");
        }
    }

    private static string ReadRequiredString(JsonElement obj, string prop, string manifestPath)
    {
        if (!obj.TryGetProperty(prop, out JsonElement el) || el.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(el.GetString()))
        {
            throw new InvalidDataException($"Missing required string '{prop}' in '{manifestPath}'.");
        }
        return el.GetString()!;
    }
}
