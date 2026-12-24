using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Atlantis.Animation.Authoring;

public sealed class AnimClipOverrideEntry
{
    public string StateId { get; set; } = string.Empty;
    public string SourceClipId { get; set; } = string.Empty;
    public string TargetClipId { get; set; } = string.Empty;
    public string TargetClipRef { get; set; } = string.Empty;

    public AnimClipOverrideEntry Clone() => new()
    {
        StateId = StateId, SourceClipId = SourceClipId, TargetClipId = TargetClipId, TargetClipRef = TargetClipRef,
    };
}

// Same-skeleton clip override table (atlantis.anim_override/1) preserving normalized exit times (Spec 0277 A3 R1).
public sealed class AnimatorOverrideMapDocument
{
    public const string CurrentSchemaVersion = "atlantis.anim_override/1";

    public static readonly JsonSerializerOptions JsonOptions = AnimationControllerDocument.JsonOptions;

    public string SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string OverrideId { get; set; } = string.Empty;
    public string BaseControllerId { get; set; } = string.Empty;
    public string SkeletonSignature { get; set; } = string.Empty;
    public List<AnimClipOverrideEntry> Entries { get; set; } = new();

    public AnimatorOverrideMapDocument Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        OverrideId = OverrideId,
        BaseControllerId = BaseControllerId,
        SkeletonSignature = SkeletonSignature,
        Entries = Entries.Select(static e => e.Clone()).ToList(),
    };

    public string Serialize() => JsonSerializer.Serialize(this, JsonOptions);

    public static AnimatorOverrideMapDocument Deserialize(string json)
    {
        AnimatorOverrideMapDocument? doc = JsonSerializer.Deserialize<AnimatorOverrideMapDocument>(json, JsonOptions);
        if (doc is null) throw new InvalidOperationException("Failed to deserialize AnimatorOverrideMapDocument.");
        doc.Entries ??= new();
        return doc;
    }
}

// Scene/character animation binding document (atlantis.anim_binding/1) linking root entity, controller, parts, override, and default params (Spec 0277 A3 R1).
public sealed class AnimatorBindingDocument
{
    public const string CurrentSchemaVersion = "atlantis.anim_binding/1";

    public static readonly JsonSerializerOptions JsonOptions = AnimationControllerDocument.JsonOptions;

    public string SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string BindingId { get; set; } = string.Empty;
    public string EntityGuid { get; set; } = string.Empty;
    public string ControllerId { get; set; } = string.Empty;
    public string SkeletonSignature { get; set; } = string.Empty;
    public List<string> PartEntityGuids { get; set; } = new();
    public string OverrideMapId { get; set; } = string.Empty;
    public Dictionary<string, bool> DefaultBoolOverrides { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> DefaultIntOverrides { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, float> DefaultFloatOverrides { get; set; } = new(StringComparer.Ordinal);

    public AnimatorBindingDocument Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        BindingId = BindingId,
        EntityGuid = EntityGuid,
        ControllerId = ControllerId,
        SkeletonSignature = SkeletonSignature,
        PartEntityGuids = new List<string>(PartEntityGuids),
        OverrideMapId = OverrideMapId,
        DefaultBoolOverrides = new Dictionary<string, bool>(DefaultBoolOverrides, StringComparer.Ordinal),
        DefaultIntOverrides = new Dictionary<string, int>(DefaultIntOverrides, StringComparer.Ordinal),
        DefaultFloatOverrides = new Dictionary<string, float>(DefaultFloatOverrides, StringComparer.Ordinal),
    };

    public string Serialize() => JsonSerializer.Serialize(this, JsonOptions);

    public static AnimatorBindingDocument Deserialize(string json)
    {
        AnimatorBindingDocument? doc = JsonSerializer.Deserialize<AnimatorBindingDocument>(json, JsonOptions);
        if (doc is null) throw new InvalidOperationException("Failed to deserialize AnimatorBindingDocument.");
        doc.PartEntityGuids ??= new();
        doc.DefaultBoolOverrides ??= new(StringComparer.Ordinal);
        doc.DefaultIntOverrides ??= new(StringComparer.Ordinal);
        doc.DefaultFloatOverrides ??= new(StringComparer.Ordinal);
        return doc;
    }
}

public sealed class CompiledParamDef
{
    public string Name { get; set; } = string.Empty;
    public string Kind { get; set; } = "float";  // "bool", "int", "float", "trigger"
    public bool DefaultBool { get; set; }
    public int DefaultInt { get; set; }
    public float DefaultFloat { get; set; }
}

public sealed class CompiledEventDef
{
    public float NormalizedTime { get; set; }
    public int EventId { get; set; }
    public int Payload { get; set; }
}

public sealed class CompiledBlend1DChildDef
{
    public string SourceGuid { get; set; } = string.Empty;
    public string ClipId { get; set; } = string.Empty;
    public string ClipName { get; set; } = string.Empty;
    public float Threshold { get; set; }
    public float TimeScale { get; set; } = 1.0f;
    public float PhaseOffset { get; set; }
    public List<CompiledEventDef> Events { get; set; } = new();
}

public sealed class CompiledStateDef
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string SourceGuid { get; set; } = string.Empty;
    public string ClipId { get; set; } = string.Empty;
    public string ClipName { get; set; } = string.Empty;
    public bool Loop { get; set; } = true;
    public float Speed { get; set; } = 1.0f;
    public string MotionKind { get; set; } = "singleClip";
    public int BlendParamIndex { get; set; } = -1;
    public bool SyncNormalizedPhase { get; set; } = true;
    public string EventSourceMode { get; set; } = "sharedPhaseTrack";
    public bool CancelsOverlay { get; set; }
    public List<CompiledBlend1DChildDef> BlendChildren { get; set; } = new();
    public List<CompiledEventDef> Events { get; set; } = new();
}

public sealed class CompiledBoneMaskDef
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string RootBone { get; set; } = string.Empty;
    public bool IncludeSubtree { get; set; } = true;
    public float DefaultWeight { get; set; } = 1.0f;
    public List<string> ExcludeBones { get; set; } = new();
    public Dictionary<string, float> BoneWeightOverrides { get; set; } = new(StringComparer.Ordinal);
    public List<float> JointWeights { get; set; } = new();
}

public sealed class CompiledSocketDef
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string BoneName { get; set; } = string.Empty;
    public int JointIndex { get; set; } = -1;
    public float[] LocalPosition { get; set; } = { 0.0f, 0.0f, 0.0f };
    public float[] LocalRotationXyzw { get; set; } = { 0.0f, 0.0f, 0.0f, 1.0f };
    public float[] LocalScale { get; set; } = { 1.0f, 1.0f, 1.0f };
}

public sealed class CompiledOverlaySlotDef
{
    public string Name { get; set; } = "UpperBody";
    public string MaskName { get; set; } = string.Empty;
    public float DefaultBlendInSeconds { get; set; } = 0.08f;
    public float DefaultBlendOutSeconds { get; set; } = 0.12f;
    public int DefaultPriority { get; set; }
}

public sealed class CompiledConditionDef
{
    public int ParamIndex { get; set; }
    public string Op { get; set; } = "isTrue";
    public float ThresholdFloat { get; set; }
    public int ThresholdInt { get; set; }
}

public sealed class CompiledTransitionDef
{
    public int FromStateIndex { get; set; }  // -1 for AnyState
    public int ToStateIndex { get; set; }
    public float BlendDurationSeconds { get; set; }
    public bool HasExitTime { get; set; }
    public float ExitTimeNormalized { get; set; } = 1.0f;
    public int Priority { get; set; }
    public bool CanTransitionToSelf { get; set; }
    public List<CompiledConditionDef> Conditions { get; set; } = new();
}

public sealed class CompiledClipBindingDef
{
    public string SourceGuid { get; set; } = string.Empty;
    public string ClipId { get; set; } = string.Empty;
    public string ClipName { get; set; } = string.Empty;
    public string SkeletonSignature { get; set; } = string.Empty;
    public string ArtifactPath { get; set; } = string.Empty;
    public string TargetKind { get; set; } = "skinned";
    public string ContentHash { get; set; } = string.Empty;
}

// Runtime-ready compiled controller artifact (atlantis.anim_compiled/1) consumed by Atlantis.Engine with zero Authoring ref (ADR 0314).
public sealed class CompiledAnimationController
{
    public const string CurrentSchemaVersion = "atlantis.anim_compiled/1";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public string SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string ControllerId { get; set; } = string.Empty;
    public string OverrideId { get; set; } = string.Empty;
    public string SkeletonSignature { get; set; } = string.Empty;
    public string SemanticHash { get; set; } = string.Empty;
    public int DefaultStateIndex { get; set; }
    public List<CompiledParamDef> Parameters { get; set; } = new();
    public List<CompiledStateDef> States { get; set; } = new();
    public List<CompiledTransitionDef> Transitions { get; set; } = new();
    public List<CompiledBoneMaskDef> BoneMasks { get; set; } = new();
    public List<CompiledSocketDef> Sockets { get; set; } = new();
    public CompiledOverlaySlotDef? OverlaySlot { get; set; }
    public List<CompiledClipBindingDef> ClipBindings { get; set; } = new();

    public string Serialize() => JsonSerializer.Serialize(this, JsonOptions);
}

public sealed class PackagedControllerEntry
{
    public string ControllerId { get; set; } = string.Empty;
    public string OverrideId { get; set; } = string.Empty;
    public string ArtifactRelativePath { get; set; } = string.Empty;
    public string SkeletonSignature { get; set; } = string.Empty;
    public string SemanticHash { get; set; } = string.Empty;
    public List<string> RequiredClipIds { get; set; } = new();
}

public sealed class PackagedBindingEntry
{
    public string BindingId { get; set; } = string.Empty;
    public string EntityGuid { get; set; } = string.Empty;
    public string ControllerId { get; set; } = string.Empty;
    public string OverrideMapId { get; set; } = string.Empty;
    public string ArtifactRelativePath { get; set; } = string.Empty;
    public string SkeletonSignature { get; set; } = string.Empty;
    public List<string> PartEntityGuids { get; set; } = new();
    public Dictionary<string, bool> DefaultBoolOverrides { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> DefaultIntOverrides { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, float> DefaultFloatOverrides { get; set; } = new(StringComparer.Ordinal);
}

// Standalone runtime package manifest (atlantis.anim_package/1) requiring no Editor or source GLB (Spec 0277 A3 R1).
public sealed class AnimationPackageManifest
{
    public const string CurrentSchemaVersion = "atlantis.anim_package/1";

    public string SchemaVersion { get; set; } = CurrentSchemaVersion;
    public List<PackagedControllerEntry> Controllers { get; set; } = new();
    public List<PackagedBindingEntry> Bindings { get; set; } = new();

    public string Serialize() => JsonSerializer.Serialize(this, CompiledAnimationController.JsonOptions);

    public static AnimationPackageManifest Deserialize(string json)
    {
        AnimationPackageManifest? m = JsonSerializer.Deserialize<AnimationPackageManifest>(json, CompiledAnimationController.JsonOptions);
        if (m is null) throw new InvalidOperationException("Failed to deserialize AnimationPackageManifest.");
        m.Controllers ??= new();
        m.Bindings ??= new();
        return m;
    }
}

public sealed class AnimDependencyControllerEntry
{
    public string ControllerId { get; set; } = string.Empty;
    public string OverrideId { get; set; } = string.Empty;
    public string ArtifactRelativePath { get; set; } = string.Empty;
    public string SkeletonSignature { get; set; } = string.Empty;
    public string SemanticHash { get; set; } = string.Empty;
}

public sealed class AnimDependencyBindingEntry
{
    public string BindingId { get; set; } = string.Empty;
    public string EntityGuid { get; set; } = string.Empty;
    public string ControllerId { get; set; } = string.Empty;
    public string OverrideMapId { get; set; } = string.Empty;
    public string SkeletonSignature { get; set; } = string.Empty;
    public List<string> PartEntityGuids { get; set; } = new();
}

public sealed class AnimDependencyClipEntry
{
    public string SourceGuid { get; set; } = string.Empty;
    public string ClipId { get; set; } = string.Empty;
    public string ClipName { get; set; } = string.Empty;
    public string SkeletonSignature { get; set; } = string.Empty;
    public string ArtifactPath { get; set; } = string.Empty;
    public string TargetKind { get; set; } = "skinned";
    public string ContentHash { get; set; } = string.Empty;
    public float DurationSeconds { get; set; }
}

public sealed class AnimDependencyMetadataEntry
{
    public string SourceGuid { get; set; } = string.Empty;
    public string ClipId { get; set; } = string.Empty;
    public string SemanticHash { get; set; } = string.Empty;
}

// Tool-layer dependency & provenance manifest emitted beside anim_package.manifest.json (Spec 0305 / ADR 0339).
public sealed class AnimDependencyManifest
{
    public const string CurrentSchemaVersion = "atlantis.anim_dependencies/1";
    public const string DefaultFileName = "anim_dependencies.json";

    public string SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string DependencyDigest { get; set; } = string.Empty;
    public List<AnimDependencyControllerEntry> Controllers { get; set; } = new();
    public List<AnimDependencyBindingEntry> Bindings { get; set; } = new();
    public List<AnimDependencyClipEntry> RequiredClips { get; set; } = new();
    public List<AnimDependencyMetadataEntry> ClipMetadata { get; set; } = new();

    public string ComputeDigest()
    {
        var sb = new StringBuilder(512);
        sb.Append(CurrentSchemaVersion).Append('\n');
        foreach (AnimDependencyControllerEntry c in Controllers
                     .OrderBy(static x => x.ControllerId, StringComparer.Ordinal)
                     .ThenBy(static x => x.OverrideId, StringComparer.Ordinal))
        {
            sb.Append("C|").Append(c.ControllerId).Append('|').Append(c.OverrideId)
              .Append('|').Append(c.SkeletonSignature).Append('|').Append(c.SemanticHash).Append('\n');
        }
        foreach (AnimDependencyBindingEntry b in Bindings
                     .OrderBy(static x => x.BindingId, StringComparer.Ordinal)
                     .ThenBy(static x => x.EntityGuid, StringComparer.Ordinal))
        {
            sb.Append("B|").Append(b.BindingId).Append('|').Append(b.EntityGuid)
              .Append('|').Append(b.ControllerId).Append('|').Append(b.OverrideMapId)
              .Append('|').Append(b.SkeletonSignature).Append('|')
              .Append(string.Join(",", b.PartEntityGuids.OrderBy(static p => p, StringComparer.Ordinal)))
              .Append('\n');
        }
        foreach (AnimDependencyClipEntry cl in RequiredClips
                     .OrderBy(static x => x.SourceGuid, StringComparer.Ordinal)
                     .ThenBy(static x => x.ClipId, StringComparer.Ordinal)
                     .ThenBy(static x => x.ClipName, StringComparer.Ordinal))
        {
            sb.Append("L|").Append(cl.SourceGuid).Append('|').Append(cl.ClipId)
              .Append('|').Append(cl.ClipName).Append('|').Append(cl.SkeletonSignature)
              .Append('|').Append(cl.ArtifactPath).Append('|').Append(cl.TargetKind)
              .Append('|').Append(cl.ContentHash).Append('|')
              .Append(cl.DurationSeconds.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
        }
        foreach (AnimDependencyMetadataEntry m in ClipMetadata
                     .OrderBy(static x => x.SourceGuid, StringComparer.Ordinal)
                     .ThenBy(static x => x.ClipId, StringComparer.Ordinal))
        {
            sb.Append("M|").Append(m.SourceGuid).Append('|').Append(m.ClipId)
              .Append('|').Append(m.SemanticHash).Append('\n');
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    public string Serialize() => JsonSerializer.Serialize(this, CompiledAnimationController.JsonOptions);

    public static AnimDependencyManifest Deserialize(string json)
    {
        AnimDependencyManifest? m = JsonSerializer.Deserialize<AnimDependencyManifest>(json, CompiledAnimationController.JsonOptions);
        if (m is null || !string.Equals(m.SchemaVersion, CurrentSchemaVersion, StringComparison.Ordinal))
            throw new FormatException($"Invalid animation dependency manifest schema '{m?.SchemaVersion}'.");
        m.Controllers ??= new();
        m.Bindings ??= new();
        m.RequiredClips ??= new();
        m.ClipMetadata ??= new();
        return m;
    }
}
