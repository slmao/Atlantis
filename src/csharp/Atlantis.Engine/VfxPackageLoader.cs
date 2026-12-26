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

// Read-only runtime metadata for one staged texture entry inside atlantis.vfx_package/1 (Spec 0316 R3 / ADR 0350 D1-D2).
public sealed class VfxPackageTextureMetadata
{
    public uint SlotIndex { get; init; }
    public string RelativeTexturePath { get; init; } = string.Empty;
    public string Format { get; init; } = "png";
    public int TextureBytes { get; init; }
    public string TextureSha256 { get; init; } = string.Empty;
    public int Width { get; init; }
    public int Height { get; init; }
    public bool NearestFilter { get; init; }
    public string? CatalogGuid { get; init; }
}

// Parsed read-only atlantis.vfx_package/1 manifest catalog loaded without Authoring assembly references (Spec 0312 R1, Spec 0314 R1, Spec 0316 R3).
public sealed class VfxPackageCatalog
{
    private readonly Dictionary<string, VfxPackageEffectMetadata> _byId;
    private readonly Dictionary<AssetGuid, VfxPackageEffectMetadata> _byGuid;
    private readonly Dictionary<uint, VfxPackageTextureMetadata> _texturesBySlot;

    internal VfxPackageCatalog(
        string packageDirectory,
        string targetTier,
        string dependencyDigest,
        IReadOnlyList<VfxPackageEffectMetadata> effects,
        Dictionary<string, VfxPackageEffectMetadata> byId,
        Dictionary<AssetGuid, VfxPackageEffectMetadata> byGuid,
        IReadOnlyList<VfxPackageTextureMetadata> textures,
        Dictionary<uint, VfxPackageTextureMetadata> texturesBySlot)
    {
        PackageDirectory = packageDirectory;
        TargetTier = targetTier;
        DependencyDigest = dependencyDigest;
        Effects = effects;
        _byId = byId;
        _byGuid = byGuid;
        Textures = textures;
        _texturesBySlot = texturesBySlot;
    }

    public string PackageDirectory { get; }
    public string TargetTier { get; }
    public string DependencyDigest { get; }
    public IReadOnlyList<VfxPackageEffectMetadata> Effects { get; }
    public IReadOnlyList<VfxPackageTextureMetadata> Textures { get; }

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

    public bool TryGetTexture(uint slotIndex, out VfxPackageTextureMetadata? entry) =>
        _texturesBySlot.TryGetValue(slotIndex, out entry);
}

// Owns registered native/headless VfxProgramHandles & uploaded VfxTextureHandles for a loaded atlantis.vfx_package/1 bundle
// (Spec 0312 R1 / ADR 0346 D1, Spec 0314 R1, Spec 0316 R3 / ADR 0350 D2).
public sealed class LoadedVfxPackage : IDisposable
{
    private readonly IVfxView _vfx;
    private readonly Dictionary<string, VfxProgramHandle> _programs;
    private readonly Dictionary<AssetGuid, VfxProgramHandle> _programsByGuid;
    private readonly Dictionary<uint, VfxTextureHandle> _textures;
    private bool _disposed;

    internal LoadedVfxPackage(
        IVfxView vfx,
        VfxPackageCatalog catalog,
        Dictionary<string, VfxProgramHandle> programs,
        Dictionary<AssetGuid, VfxProgramHandle> programsByGuid,
        Dictionary<uint, VfxTextureHandle> textures)
    {
        _vfx = vfx;
        Catalog = catalog;
        _programs = programs;
        _programsByGuid = programsByGuid;
        _textures = textures;
    }

    public VfxPackageCatalog Catalog { get; }
    public string PackageDirectory => Catalog.PackageDirectory;
    public string DependencyDigest => Catalog.DependencyDigest;
    public int EffectCount => _programs.Count;
    public int TextureCount => _textures.Count;
    public bool IsDisposed => _disposed;
    public IReadOnlyCollection<string> RegisteredEffectIds => _programs.Keys;

    public bool TryGetTexture(uint slotIndex, out VfxTextureHandle handle)
    {
        if (_disposed || slotIndex == 0u)
        {
            handle = VfxTextureHandle.White;
            return false;
        }
        return _textures.TryGetValue(slotIndex, out handle);
    }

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
        foreach (VfxTextureHandle texHandle in _textures.Values)
        {
            if (texHandle.IsValid)
            {
                _vfx.ReleaseTexture(texHandle);
            }
        }
        _textures.Clear();
    }
}

// Pure-runtime, zero-authoring loader for compiled atlantis.vfx_package/1 bundles (Spec 0312 R1 / ADR 0346 D1).
// Mirrors AnimationGraphLoader (ADR 0314): zero Atlantis.Vfx.Authoring reference, zero NuGet, zero P/Invoke.
public static class VfxPackageLoader
{
    public const string PackageSchemaVersion = "atlantis.vfx_package/1";
    public const string PackageManifestFileName = "vfx_package.manifest.json";
    public const uint ExpectedAvfxVersion = 5u;
    private const uint MaxParameters = 64u;
    private const uint MaxEmitters = 32u;
    private const uint MaxPackageTextureSlots = 63u;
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

        // Optional additive staged textures array (Spec 0316 R3 / ADR 0350 D1-D2). Missing array defaults cleanly to empty.
        var textures = new List<VfxPackageTextureMetadata>();
        var texturesBySlot = new Dictionary<uint, VfxPackageTextureMetadata>();
        if (root.TryGetProperty("textures", out JsonElement texturesEl) && texturesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement t in texturesEl.EnumerateArray())
            {
                if (!t.TryGetProperty("slotIndex", out JsonElement slotEl) || !slotEl.TryGetUInt32(out uint slotIndex) ||
                    slotIndex == 0u || slotIndex > MaxPackageTextureSlots)
                {
                    throw new InvalidDataException($"Invalid VFX texture slotIndex in '{manifestPath}' (expected 1..{MaxPackageTextureSlots}).");
                }
                string relTexPath = ReadRequiredString(t, "relativeTexturePath", manifestPath);
                _ = ResolvePackageArtifactPath(fullDir, relTexPath);
                if (!relTexPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) &&
                    !relTexPath.EndsWith(".atex", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"VFX texture artifact path '{relTexPath}' must end with '.png' or '.atex'.");
                }
                int texBytes = t.TryGetProperty("textureBytes", out JsonElement tbEl) && tbEl.TryGetInt32(out int tbVal) && tbVal >= 33
                    ? tbVal
                    : throw new InvalidDataException($"Invalid textureBytes for slot {slotIndex} in '{manifestPath}'.");
                string texSha = ReadRequiredString(t, "textureSha256", manifestPath);
                int width = t.TryGetProperty("width", out JsonElement wEl) && wEl.TryGetInt32(out int wVal) &&
                            wVal > 0 && wVal <= VfxTextureDecoder.MaxTextureDimension
                    ? wVal
                    : throw new InvalidDataException($"Invalid texture width for slot {slotIndex} in '{manifestPath}'.");
                int height = t.TryGetProperty("height", out JsonElement hEl) && hEl.TryGetInt32(out int hVal) &&
                             hVal > 0 && hVal <= VfxTextureDecoder.MaxTextureDimension
                    ? hVal
                    : throw new InvalidDataException($"Invalid texture height for slot {slotIndex} in '{manifestPath}'.");
                string format = t.TryGetProperty("format", out JsonElement fmtEl) && fmtEl.ValueKind == JsonValueKind.String
                    ? (fmtEl.GetString() ?? "png")
                    : (relTexPath.EndsWith(".atex", StringComparison.OrdinalIgnoreCase) ? "atex" : "png");
                bool nearestFilter = t.TryGetProperty("nearestFilter", out JsonElement nfEl) && nfEl.ValueKind == JsonValueKind.True;
                string? texCatalogGuid = t.TryGetProperty("catalogGuid", out JsonElement tcgEl) && tcgEl.ValueKind == JsonValueKind.String
                    ? tcgEl.GetString()
                    : null;

                var texMeta = new VfxPackageTextureMetadata
                {
                    SlotIndex = slotIndex,
                    RelativeTexturePath = relTexPath,
                    Format = format,
                    TextureBytes = texBytes,
                    TextureSha256 = texSha,
                    Width = width,
                    Height = height,
                    NearestFilter = nearestFilter,
                    CatalogGuid = texCatalogGuid,
                };
                if (!texturesBySlot.TryAdd(slotIndex, texMeta))
                    throw new InvalidDataException($"Duplicate VFX texture slotIndex {slotIndex} in '{manifestPath}'.");
                textures.Add(texMeta);
            }
        }

        return new VfxPackageCatalog(fullDir, targetTier, dependencyDigest, effects.ToArray(), byId, byGuid, textures.ToArray(), texturesBySlot);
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

    // Walks the exact .avfx v5 binary layout and patches each emitter's 4-byte LE textureSlotIndex from logical slot (1..63)
    // to the runtime generational VfxTextureHandle.Value in memory (Spec 0316 R3 / ADR 0350 D2). Zero .avfx format bump, zero C++ change.
    public static byte[] RebindAvfxTextureSlots(
        ReadOnlySpan<byte> avfxBytes,
        IReadOnlyDictionary<uint, VfxTextureHandle> slotToHandle,
        string documentId = "")
    {
        ArgumentNullException.ThrowIfNull(slotToHandle);
        if (avfxBytes.Length < 32 || avfxBytes[0] != (byte)'A' || avfxBytes[1] != (byte)'V' ||
            avfxBytes[2] != (byte)'F' || avfxBytes[3] != (byte)'X')
        {
            throw new InvalidDataException($"Invalid .avfx magic header while rebinding textures for '{documentId}'.");
        }
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(avfxBytes.Slice(4, 4));
        if (version != ExpectedAvfxVersion)
        {
            throw new InvalidDataException($"Unsupported .avfx version {version} while rebinding textures for '{documentId}' (expected {ExpectedAvfxVersion}).");
        }
        uint paramCount = BinaryPrimitives.ReadUInt32LittleEndian(avfxBytes.Slice(16, 4));
        uint emitterCount = BinaryPrimitives.ReadUInt32LittleEndian(avfxBytes.Slice(20, 4));
        if (paramCount > MaxParameters || emitterCount == 0u || emitterCount > MaxEmitters)
        {
            throw new InvalidDataException($"Invalid .avfx counts (params={paramCount}, emitters={emitterCount}) in '{documentId}'.");
        }

        byte[] output = avfxBytes.ToArray();
        int pos = 32;

        static void SkipUtf8String(ReadOnlySpan<byte> buf, ref int offset, string label)
        {
            if (offset + 4 > buf.Length)
                throw new InvalidDataException($"Truncated .avfx string length at {label}.");
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(offset, 4));
            offset += 4;
            if (len > 4096u || offset + (int)len > buf.Length)
                throw new InvalidDataException($"Invalid .avfx string length {len} at {label}.");
            offset += (int)len;
        }

        // Program ID + BoundsMin[3] + BoundsMax[3] (24 B).
        SkipUtf8String(avfxBytes, ref pos, "program.id");
        if (pos + 24 > avfxBytes.Length)
            throw new InvalidDataException($"Truncated .avfx program bounds in '{documentId}'.");
        pos += 24;

        // Parameters: string id + 28 B fixed payload (u8 type + 3 pad + f32[4] default + f32 min + f32 max).
        for (uint p = 0u; p < paramCount; ++p)
        {
            SkipUtf8String(avfxBytes, ref pos, $"parameter[{p}].id");
            if (pos + 28 > avfxBytes.Length)
                throw new InvalidDataException($"Truncated .avfx parameter[{p}] payload in '{documentId}'.");
            pos += 28;
        }

        // Emitters: string id + 480 B prefix -> u32 textureSlotIndex (4 B) -> 16 B tail -> F2 (32 B) -> F3 (16 B + subCount*20 B) -> F4 (64 B) -> F5 (24 B).
        const int PrefixBeforeTextureSlotBytes = 480;
        const int AfterTextureSlotToF3HeaderBytes = 16 + 32; // 4x u32/f32 tail (16 B) + F2 block (32 B)
        const int F3HeaderBytes = 16;
        const int F3RuleBytes = 20;
        const int F4AndF5Bytes = 64 + 24;

        for (uint e = 0u; e < emitterCount; ++e)
        {
            SkipUtf8String(avfxBytes, ref pos, $"emitter[{e}].id");
            if (pos + PrefixBeforeTextureSlotBytes + 4 + AfterTextureSlotToF3HeaderBytes + F3HeaderBytes > avfxBytes.Length)
                throw new InvalidDataException($"Truncated .avfx emitter[{e}] body in '{documentId}'.");

            int texSlotOffset = pos + PrefixBeforeTextureSlotBytes;
            uint logicalSlot = BinaryPrimitives.ReadUInt32LittleEndian(avfxBytes.Slice(texSlotOffset, 4));
            if (logicalSlot != 0u && slotToHandle.TryGetValue(logicalSlot, out VfxTextureHandle liveHandle) && liveHandle.IsValid)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(texSlotOffset, 4), liveHandle.Value);
            }

            int f3HeaderOffset = texSlotOffset + 4 + AfterTextureSlotToF3HeaderBytes;
            byte subEmitterCount = avfxBytes[f3HeaderOffset + 1];
            int afterF3Offset = f3HeaderOffset + F3HeaderBytes + (subEmitterCount * F3RuleBytes);
            if (afterF3Offset + F4AndF5Bytes > avfxBytes.Length)
                throw new InvalidDataException($"Truncated .avfx emitter[{e}] F3/F4/F5 extension block in '{documentId}'.");
            pos = afterF3Offset + F4AndF5Bytes;
        }

        if (pos != avfxBytes.Length)
        {
            throw new InvalidDataException(
                $"Trailing .avfx bytes detected while rebinding textures for '{documentId}' (parsed {pos} B != {avfxBytes.Length} B).");
        }

        return output;
    }

    public static LoadedVfxPackage LoadAndRegister(
        IVfxView vfx,
        string packageDirectory,
        bool verifySha256 = true)
    {
        ArgumentNullException.ThrowIfNull(vfx);
        VfxPackageCatalog catalog = LoadManifest(packageDirectory);
        var uploadedTextures = new Dictionary<uint, VfxTextureHandle>(catalog.Textures.Count);
        var registered = new Dictionary<string, VfxProgramHandle>(catalog.Effects.Count, StringComparer.Ordinal);
        var registeredByGuid = new Dictionary<AssetGuid, VfxProgramHandle>(catalog.Effects.Count * 2);
        try
        {
            // 1. Verify, decode (.png or .atex v3 RGBA8), and upload all staged package textures.
            foreach (VfxPackageTextureMetadata tex in catalog.Textures)
            {
                string fullTexPath = ResolvePackageArtifactPath(catalog.PackageDirectory, tex.RelativeTexturePath);
                if (!File.Exists(fullTexPath))
                {
                    throw new FileNotFoundException(
                        $"Staged VFX texture '{tex.RelativeTexturePath}' (slot {tex.SlotIndex}) not found.", fullTexPath);
                }

                byte[] texBytes = File.ReadAllBytes(fullTexPath);
                if (texBytes.Length != tex.TextureBytes)
                {
                    throw new InvalidDataException(
                        $"VFX texture '{tex.RelativeTexturePath}' size mismatch: actual {texBytes.Length} B != declared {tex.TextureBytes} B.");
                }
                if (verifySha256)
                {
                    string actualTexSha = Convert.ToHexStringLower(SHA256.HashData(texBytes));
                    if (!string.Equals(actualTexSha, tex.TextureSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            $"VFX texture '{tex.RelativeTexturePath}' SHA-256 mismatch: actual '{actualTexSha}', expected '{tex.TextureSha256}'.");
                    }
                }

                if (!VfxTextureDecoder.TryDecodeRgba8(texBytes, tex.RelativeTexturePath, out int w, out int h, out byte[] rgba, out string? decErr))
                {
                    throw new InvalidDataException(decErr ?? $"Failed to decode VFX texture '{tex.RelativeTexturePath}'.");
                }
                if (w != tex.Width || h != tex.Height)
                {
                    throw new InvalidDataException(
                        $"VFX texture '{tex.RelativeTexturePath}' decoded dimensions {w}x{h} != manifest {tex.Width}x{tex.Height}.");
                }

                VfxTextureHandle texHandle = vfx.UploadTextureRgba8((uint)w, (uint)h, rgba, tex.NearestFilter);
                if (!texHandle.IsValid)
                {
                    throw new InvalidOperationException(
                        $"Failed to upload VFX texture '{tex.RelativeTexturePath}' (slot {tex.SlotIndex}, {w}x{h}) to runtime VFX host.");
                }
                uploadedTextures[tex.SlotIndex] = texHandle;
            }

            // 2. Verify each .avfx v5 binary, rebind logical texture slots -> generational VfxTextureHandles in memory, and register.
            foreach (VfxPackageEffectMetadata effect in catalog.Effects)
            {
                byte[] avfxBytes = ReadEffectAvfxBytes(catalog.PackageDirectory, effect, verifySha256);
                byte[] bytesToRegister = uploadedTextures.Count > 0
                    ? RebindAvfxTextureSlots(avfxBytes, uploadedTextures, effect.DocumentId)
                    : avfxBytes;
                VfxProgramHandle handle = vfx.RegisterProgramAvfx(bytesToRegister);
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
            return new LoadedVfxPackage(vfx, catalog, registered, registeredByGuid, uploadedTextures);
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
            foreach (VfxTextureHandle priorTex in uploadedTextures.Values)
            {
                if (priorTex.IsValid)
                {
                    vfx.ReleaseTexture(priorTex);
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
