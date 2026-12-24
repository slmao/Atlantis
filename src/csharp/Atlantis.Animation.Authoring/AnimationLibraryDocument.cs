using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Atlantis.Animation.Authoring;

public sealed class SkeletonBoneDoc
{
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public int ParentIndex { get; set; } = -1;
    public float[] BindTranslation { get; set; } = { 0.0f, 0.0f, 0.0f };
    public float[] BindRotation { get; set; } = { 0.0f, 0.0f, 0.0f, 1.0f };
    public float[] BindScale { get; set; } = { 1.0f, 1.0f, 1.0f };

    public SkeletonBoneDoc Clone() => new()
    {
        Name = Name,
        Path = Path,
        ParentIndex = ParentIndex,
        BindTranslation = (float[])BindTranslation.Clone(),
        BindRotation = (float[])BindRotation.Clone(),
        BindScale = (float[])BindScale.Clone(),
    };
}

public sealed class SkeletonDescriptorDoc
{
    public string SkeletonId { get; set; } = string.Empty;
    public string Signature { get; set; } = string.Empty;
    public List<SkeletonBoneDoc> Bones { get; set; } = new();

    public SkeletonDescriptorDoc Clone() => new()
    {
        SkeletonId = SkeletonId,
        Signature = Signature,
        Bones = Bones.Select(static b => b.Clone()).ToList(),
    };
}

public sealed class AnimationLibraryPartDoc
{
    public string MeshAssetGuid { get; set; } = string.Empty;
    public string BaseName { get; set; } = string.Empty;
    public uint PaletteShareGroup { get; set; }
    public bool Compatible { get; set; } = true;
    public List<int> JointRemap { get; set; } = new();
    public string Diagnostic { get; set; } = string.Empty;

    public AnimationLibraryPartDoc Clone() => new()
    {
        MeshAssetGuid = MeshAssetGuid,
        BaseName = BaseName,
        PaletteShareGroup = PaletteShareGroup,
        Compatible = Compatible,
        JointRemap = new List<int>(JointRemap),
        Diagnostic = Diagnostic,
    };
}

public sealed class AnimationLibraryClipDoc
{
    public string ClipId { get; set; } = string.Empty;
    public string SourceKey { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public float DurationSeconds { get; set; }
    public string SkeletonSignature { get; set; } = string.Empty;
    public bool LoopDefault { get; set; } = true;
    public uint ChannelCount { get; set; }
    public string TargetKind { get; set; } = "skinned";
    public uint SourceClipIndex { get; set; }
    public string ArtifactPath { get; set; } = string.Empty;
    public string ContentHash { get; set; } = string.Empty;

    public AnimationLibraryClipDoc Clone() => new()
    {
        ClipId = ClipId,
        SourceKey = SourceKey,
        Name = Name,
        DurationSeconds = DurationSeconds,
        SkeletonSignature = SkeletonSignature,
        LoopDefault = LoopDefault,
        ChannelCount = ChannelCount,
        TargetKind = TargetKind,
        SourceClipIndex = SourceClipIndex,
        ArtifactPath = ArtifactPath,
        ContentHash = ContentHash,
    };
}

public sealed class AnimationImportDiagnosticDoc
{
    public string Code { get; set; } = string.Empty;
    public string Severity { get; set; } = "warning";
    public string NodePath { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string Suggestion { get; set; } = string.Empty;

    public AnimationImportDiagnosticDoc Clone() => new()
    {
        Code = Code,
        Severity = Severity,
        NodePath = NodePath,
        Message = Message,
        Suggestion = Suggestion,
    };
}

public enum SkeletonRemapStatus
{
    Compatible = 0,
    EmptySkeleton = 1,
    MissingBone = 2,
    ParentMismatch = 3,
    BindPoseMismatch = 4,
}

public sealed record SkeletonRemapDiagnostic(SkeletonRemapStatus Status, string BonePath, string Message);

public sealed class SkeletonRemapResult
{
    public bool Compatible { get; init; }
    public int[] SourceToTarget { get; init; } = Array.Empty<int>();
    public int[] TargetToSource { get; init; } = Array.Empty<int>();
    public IReadOnlyList<SkeletonRemapDiagnostic> Diagnostics { get; init; } = Array.Empty<SkeletonRemapDiagnostic>();
}

// Persistent animation library sidecar (atlantis.anim_library/1) with bit-identical C++ signature parity (Spec 0273 / ADR 0310).
public sealed class AnimationLibraryDocument
{
    public const string CurrentSchemaVersion = "atlantis.anim_library/1";
    public const float BindTranslationTolerance = 1e-3f;
    public const float BindScaleTolerance = 1e-3f;
    public const float BindRotationDotMin = 0.9995f;

    private const ulong FnvOffsetBasis = 0xcbf29ce484222325UL;
    private const ulong FnvPrime = 0x100000001b3UL;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public string SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string SourceGuid { get; set; } = string.Empty;
    public SkeletonDescriptorDoc Skeleton { get; set; } = new();
    public List<AnimationLibraryPartDoc> Parts { get; set; } = new();
    public List<AnimationLibraryClipDoc> Clips { get; set; } = new();
    public List<AnimationImportDiagnosticDoc> Diagnostics { get; set; } = new();

    // True when synthesized in-memory for legacy glTF / .aanim assets without touching disk (Spec 0273 R5).
    [JsonIgnore]
    public bool IsReadOnlyLegacyView { get; set; }

    public AnimationLibraryDocument Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        SourceGuid = SourceGuid,
        Skeleton = Skeleton.Clone(),
        Parts = Parts.Select(static p => p.Clone()).ToList(),
        Clips = Clips.Select(static c => c.Clone()).ToList(),
        Diagnostics = Diagnostics.Select(static d => d.Clone()).ToList(),
        IsReadOnlyLegacyView = IsReadOnlyLegacyView,
    };

    public string Serialize() => JsonSerializer.Serialize(this, JsonOptions);

    public static AnimationLibraryDocument Deserialize(string json)
    {
        AnimationLibraryDocument? doc = JsonSerializer.Deserialize<AnimationLibraryDocument>(json, JsonOptions);
        if (doc is null) throw new InvalidOperationException("Failed to deserialize AnimationLibraryDocument.");
        if (!string.Equals(doc.SchemaVersion, CurrentSchemaVersion, StringComparison.Ordinal))
            throw new InvalidOperationException($"Unsupported animation library schemaVersion '{doc.SchemaVersion}'.");
        doc.Skeleton ??= new();
        doc.Skeleton.Bones ??= new();
        doc.Parts ??= new();
        doc.Clips ??= new();
        doc.Diagnostics ??= new();
        return doc;
    }

    public static SkeletonDescriptorDoc BuildSkeletonDescriptor(string skeletonId, IReadOnlyList<SkeletonBoneDoc> bones)
    {
        var desc = new SkeletonDescriptorDoc
        {
            SkeletonId = skeletonId,
            Bones = bones.Select(static b =>
            {
                SkeletonBoneDoc c = b.Clone();
                c.BindRotation = CanonicalQuat(c.BindRotation);
                return c;
            }).ToList(),
        };
        AssignCanonicalPaths(desc.Bones);
        desc.Signature = ComputeSkeletonSignature(desc.Bones);
        return desc;
    }

    // Matches C++ atlantis::asset_system::computeSkeletonSignature bit-for-bit.
    public static string ComputeSkeletonSignature(IReadOnlyList<SkeletonBoneDoc> bones)
    {
        if (bones.Count == 0) return string.Empty;
        var copy = bones.Select(static b => b.Clone()).ToList();
        if (copy.Any(static b => string.IsNullOrEmpty(b.Path)))
            AssignCanonicalPaths(copy);

        var lines = new List<string>(copy.Count);
        foreach (SkeletonBoneDoc b in copy)
        {
            float[] q = CanonicalQuat(b.BindRotation);
            float[] t = b.BindTranslation.Length >= 3 ? b.BindTranslation : new[] { 0.0f, 0.0f, 0.0f };
            float[] s = b.BindScale.Length >= 3 ? b.BindScale : new[] { 1.0f, 1.0f, 1.0f };
            string pPath = (b.ParentIndex >= 0 && b.ParentIndex < copy.Count)
                ? copy[b.ParentIndex].Path
                : ParentPathOf(b.Path);
            lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"{b.Path}|{pPath}|{QuantizeMilli(t[0])},{QuantizeMilli(t[1])},{QuantizeMilli(t[2])}|{QuantizeMilli(q[0])},{QuantizeMilli(q[1])},{QuantizeMilli(q[2])},{QuantizeMilli(q[3])}|{QuantizeMilli(s[0])},{QuantizeMilli(s[1])},{QuantizeMilli(s[2])}"));
        }
        lines.Sort(StringComparer.Ordinal);

        ulong h = FnvOffsetBasis;
        FnvAppend(ref h, "atlantis.skel/1\n");
        foreach (string line in lines)
        {
            FnvAppend(ref h, line);
            FnvAppend(ref h, "\n");
        }
        return $"skel_{h:x16}";
    }

    // Matches C++ atlantis::asset_system::mintPersistentClipId bit-for-bit.
    public static string MintPersistentClipId(string sourceGuid, string sourceKey)
    {
        ulong h = FnvOffsetBasis;
        FnvAppend(ref h, "atlantis.clip/1\n");
        FnvAppend(ref h, sourceGuid);
        FnvAppend(ref h, "\n");
        FnvAppend(ref h, sourceKey);
        FnvAppend(ref h, "\n");
        return $"clip_{h:x16}";
    }

    public static SkeletonRemapResult ComputeSkeletonRemap(SkeletonDescriptorDoc source, SkeletonDescriptorDoc target)
    {
        var diags = new List<SkeletonRemapDiagnostic>();
        if (source.Bones.Count == 0 || target.Bones.Count == 0)
        {
            diags.Add(new SkeletonRemapDiagnostic(SkeletonRemapStatus.EmptySkeleton, string.Empty, "Source or target skeleton has zero bones."));
            return new SkeletonRemapResult { Compatible = false, Diagnostics = diags };
        }

        int[] s2t = Enumerable.Repeat(-1, source.Bones.Count).ToArray();
        int[] t2s = Enumerable.Repeat(-1, target.Bones.Count).ToArray();
        bool[] targetSeen = new bool[target.Bones.Count];
        var targetByPath = new Dictionary<string, int>(target.Bones.Count, StringComparer.Ordinal);
        for (int t = 0; t < target.Bones.Count; ++t) targetByPath[target.Bones[t].Path] = t;

        bool ok = true;
        for (int s = 0; s < source.Bones.Count; ++s)
        {
            SkeletonBoneDoc sb = source.Bones[s];
            if (!targetByPath.TryGetValue(sb.Path, out int t))
            {
                ok = false;
                diags.Add(new SkeletonRemapDiagnostic(SkeletonRemapStatus.MissingBone, sb.Path, $"Bone path '{sb.Path}' not found in target skeleton."));
                continue;
            }
            targetSeen[t] = true;
            SkeletonBoneDoc tb = target.Bones[t];
            string sParent = (sb.ParentIndex >= 0 && sb.ParentIndex < source.Bones.Count) ? source.Bones[sb.ParentIndex].Path : string.Empty;
            string tParent = (tb.ParentIndex >= 0 && tb.ParentIndex < target.Bones.Count) ? target.Bones[tb.ParentIndex].Path : string.Empty;
            if (!string.Equals(sParent, tParent, StringComparison.Ordinal))
            {
                ok = false;
                diags.Add(new SkeletonRemapDiagnostic(SkeletonRemapStatus.ParentMismatch, sb.Path, $"Parent mismatch on '{sb.Path}': source '{sParent}' vs target '{tParent}'."));
                continue;
            }
            if (!BindPosesCompatible(sb, tb))
            {
                ok = false;
                diags.Add(new SkeletonRemapDiagnostic(SkeletonRemapStatus.BindPoseMismatch, sb.Path, $"Reference bind TRS mismatch on '{sb.Path}'."));
                continue;
            }
            s2t[s] = t;
            t2s[t] = s;
        }

        for (int t = 0; t < target.Bones.Count; ++t)
        {
            if (!targetSeen[t])
            {
                ok = false;
                diags.Add(new SkeletonRemapDiagnostic(SkeletonRemapStatus.MissingBone, target.Bones[t].Path, $"Target bone path '{target.Bones[t].Path}' missing in source skeleton."));
            }
        }

        return new SkeletonRemapResult { Compatible = ok, SourceToTarget = s2t, TargetToSource = t2s, Diagnostics = diags };
    }

    // Read-only in-memory adapter for legacy glTF / .aanim assets; never writes files on disk (Spec 0273 R5).
    public static AnimationLibraryDocument BuildReadOnlyLegacyView(
        string sourceName,
        SkeletonDescriptorDoc? skeleton,
        IReadOnlyList<(string Name, float DurationSeconds, uint ChannelCount, string TargetKind)> legacyClips)
    {
        string sourceGuid = $"legacy:{sourceName}";
        SkeletonDescriptorDoc skel = skeleton is not null ? skeleton.Clone() : new SkeletonDescriptorDoc { SkeletonId = sourceName };
        if (skel.Bones.Count > 0 && string.IsNullOrEmpty(skel.Signature))
        {
            AssignCanonicalPaths(skel.Bones);
            skel.Signature = ComputeSkeletonSignature(skel.Bones);
        }

        var doc = new AnimationLibraryDocument
        {
            SchemaVersion = CurrentSchemaVersion,
            SourceGuid = sourceGuid,
            Skeleton = skel,
            IsReadOnlyLegacyView = true,
        };

        var seenKeys = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < legacyClips.Count; ++i)
        {
            var c = legacyClips[i];
            string baseKey = string.IsNullOrWhiteSpace(c.Name) ? $"clip_{i}" : c.Name;
            seenKeys.TryGetValue(baseKey, out int occ);
            seenKeys[baseKey] = occ + 1;
            string sourceKey = occ == 0 ? baseKey : $"{baseKey}#{occ}";
            doc.Clips.Add(new AnimationLibraryClipDoc
            {
                ClipId = MintPersistentClipId(sourceGuid, sourceKey),
                SourceKey = sourceKey,
                Name = baseKey,
                DurationSeconds = c.DurationSeconds,
                SkeletonSignature = string.Equals(c.TargetKind, "skinned", StringComparison.Ordinal) ? skel.Signature : string.Empty,
                LoopDefault = true,
                ChannelCount = c.ChannelCount,
                TargetKind = string.IsNullOrEmpty(c.TargetKind) ? "skinned" : c.TargetKind,
                SourceClipIndex = (uint)i,
            });
        }

        doc.Diagnostics.Add(new AnimationImportDiagnosticDoc
        {
            Code = "LegacyReadOnlyView",
            Severity = "info",
            NodePath = sourceName,
            Message = "Synthesized read-only AnimationLibrary view from legacy animation asset without modifying files on disk.",
            Suggestion = "Re-import with gltf_importer to persist an atlantis.anim_library/1 sidecar.",
        });
        return doc;
    }

    private static void AssignCanonicalPaths(List<SkeletonBoneDoc> bones)
    {
        int n = bones.Count;
        bool[] done = new bool[n];
        var pathCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        void Resolve(int i)
        {
            if (done[i]) return;
            done[i] = true;
            string baseName = string.IsNullOrEmpty(bones[i].Name) ? $"joint_{i}" : bones[i].Name;
            int p = bones[i].ParentIndex;
            string raw;
            if (p >= 0 && p < n && p != i)
            {
                Resolve(p);
                raw = $"{bones[p].Path}/{baseName}";
            }
            else
            {
                raw = baseName;
            }
            pathCounts.TryGetValue(raw, out int count);
            pathCounts[raw] = count + 1;
            bones[i].Path = count == 0 ? raw : $"{raw}#{count}";
        }

        for (int i = 0; i < n; ++i) Resolve(i);
    }

    private static float[] CanonicalQuat(float[]? qIn)
    {
        if (qIn is null || qIn.Length < 4) return new[] { 0.0f, 0.0f, 0.0f, 1.0f };
        float[] q = { qIn[0], qIn[1], qIn[2], qIn[3] };
        float len = MathF.Sqrt(q[0] * q[0] + q[1] * q[1] + q[2] * q[2] + q[3] * q[3]);
        if (len <= 1e-8f || !float.IsFinite(len)) return new[] { 0.0f, 0.0f, 0.0f, 1.0f };
        float inv = 1.0f / len;
        for (int k = 0; k < 4; ++k) q[k] *= inv;
        for (int k = 0; k < 4; ++k)
        {
            if (MathF.Abs(q[k]) > 1e-6f)
            {
                if (q[k] < 0.0f)
                {
                    for (int m = 0; m < 4; ++m) q[m] = -q[m];
                }
                break;
            }
        }
        return q;
    }

    private static long QuantizeMilli(float v)
    {
        if (!float.IsFinite(v) || MathF.Abs(v) < 0.0005f) return 0L;
        return (long)Math.Round((double)v * 1000.0, MidpointRounding.AwayFromZero);
    }

    private static string ParentPathOf(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }

    private static bool BindPosesCompatible(SkeletonBoneDoc a, SkeletonBoneDoc b)
    {
        for (int k = 0; k < 3; ++k)
        {
            if (MathF.Abs(a.BindTranslation[k] - b.BindTranslation[k]) > BindTranslationTolerance) return false;
            if (MathF.Abs(a.BindScale[k] - b.BindScale[k]) > BindScaleTolerance) return false;
        }
        float[] qa = CanonicalQuat(a.BindRotation);
        float[] qb = CanonicalQuat(b.BindRotation);
        float dot = MathF.Abs(qa[0] * qb[0] + qa[1] * qb[1] + qa[2] * qb[2] + qa[3] * qb[3]);
        return dot >= BindRotationDotMin;
    }

    private static void FnvAppend(ref ulong h, string s)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(s);
        foreach (byte b in bytes)
        {
            h ^= b;
            h *= FnvPrime;
        }
    }
}
