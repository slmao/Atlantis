using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Atlantis.Animation.Authoring;

public enum AnimParamKind
{
    Bool = 0,
    Int = 1,
    Float = 2,
    Trigger = 3,
}

public enum AnimConditionOp
{
    IsTrue = 0,
    IsFalse = 1,
    Equals = 2,
    NotEquals = 3,
    Greater = 4,
    Less = 5,
    GreaterOrEqual = 6,
    LessOrEqual = 7,
    Triggered = 8,
}

public enum AnimLockTargetKind
{
    State = 0,
    Transition = 1,
    EventTrack = 2,
    BoneMask = 3,
    Socket = 4,
}

public enum AnimMotionKind
{
    SingleClip = 0,
    Blend1D = 1,
}

public enum AnimEventSourceMode
{
    SharedPhaseTrack = 0,
    DominantChildOnly = 1,
}

public sealed class AnimBlend1DChildDoc
{
    public string Id { get; set; } = string.Empty;
    public string ClipId { get; set; } = string.Empty;
    public string ClipRef { get; set; } = string.Empty;
    public float Threshold { get; set; }
    public float TimeScale { get; set; } = 1.0f;
    public float PhaseOffset { get; set; }

    public AnimBlend1DChildDoc Clone() => new()
    {
        Id = Id, ClipId = ClipId, ClipRef = ClipRef,
        Threshold = Threshold, TimeScale = TimeScale, PhaseOffset = PhaseOffset,
    };
}

public sealed class AnimParameterDoc
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public AnimParamKind Kind { get; set; }
    public string Unit { get; set; } = string.Empty;
    public bool DefaultBool { get; set; }
    public int DefaultInt { get; set; }
    public float DefaultFloat { get; set; }

    public AnimParameterDoc Clone() => new()
    {
        Id = Id, Name = Name, Kind = Kind, Unit = Unit,
        DefaultBool = DefaultBool, DefaultInt = DefaultInt, DefaultFloat = DefaultFloat,
    };
}

public sealed class AnimStateEventDoc
{
    public string Id { get; set; } = string.Empty;
    public float NormalizedTime { get; set; }
    public int EventId { get; set; }
    public int Payload { get; set; }
    public string TrackName { get; set; } = "default";

    public AnimStateEventDoc Clone() => new()
    {
        Id = Id, NormalizedTime = NormalizedTime, EventId = EventId, Payload = Payload, TrackName = TrackName,
    };
}

public sealed class AnimStateDoc
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ClipRef { get; set; } = string.Empty;
    public string ClipId { get; set; } = string.Empty;
    public bool Loop { get; set; } = true;
    public float Speed { get; set; } = 1.0f;
    public AnimMotionKind MotionKind { get; set; } = AnimMotionKind.SingleClip;
    public string BlendParameterId { get; set; } = string.Empty;
    public bool SyncNormalizedPhase { get; set; } = true;
    public AnimEventSourceMode EventSourceMode { get; set; } = AnimEventSourceMode.SharedPhaseTrack;
    public bool CancelsOverlay { get; set; }
    public List<AnimBlend1DChildDoc> BlendChildren { get; set; } = new();
    public List<AnimStateEventDoc> Events { get; set; } = new();

    public AnimStateDoc Clone() => new()
    {
        Id = Id, Name = Name, ClipRef = ClipRef, ClipId = ClipId, Loop = Loop, Speed = Speed,
        MotionKind = MotionKind, BlendParameterId = BlendParameterId,
        SyncNormalizedPhase = SyncNormalizedPhase, EventSourceMode = EventSourceMode,
        CancelsOverlay = CancelsOverlay,
        BlendChildren = BlendChildren.Select(static c => c.Clone()).ToList(),
        Events = Events.Select(static e => e.Clone()).ToList(),
    };
}

// Spec 0282 A5 R3: versioned weighted bone mask, bone socket, and single UpperBody overlay slot definitions.
public sealed class AnimBoneMaskDoc
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string RootBone { get; set; } = string.Empty;
    public bool IncludeSubtree { get; set; } = true;
    public List<string> ExcludeBones { get; set; } = new();
    public float DefaultWeight { get; set; } = 1.0f;
    public Dictionary<string, float> BoneWeightOverrides { get; set; } = new(StringComparer.Ordinal);

    public AnimBoneMaskDoc Clone() => new()
    {
        Id = Id, Name = Name, RootBone = RootBone, IncludeSubtree = IncludeSubtree,
        ExcludeBones = new List<string>(ExcludeBones),
        DefaultWeight = DefaultWeight,
        BoneWeightOverrides = new Dictionary<string, float>(BoneWeightOverrides, StringComparer.Ordinal),
    };
}

public sealed class AnimBoneSocketDoc
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string BoneName { get; set; } = string.Empty;
    public float[] LocalPosition { get; set; } = { 0.0f, 0.0f, 0.0f };
    public float[] LocalRotationXyzw { get; set; } = { 0.0f, 0.0f, 0.0f, 1.0f };
    public float[] LocalScale { get; set; } = { 1.0f, 1.0f, 1.0f };
    public string PreviewPropName { get; set; } = string.Empty;

    public AnimBoneSocketDoc Clone() => new()
    {
        Id = Id, Name = Name, BoneName = BoneName,
        LocalPosition = (float[])LocalPosition.Clone(),
        LocalRotationXyzw = (float[])LocalRotationXyzw.Clone(),
        LocalScale = (float[])LocalScale.Clone(),
        PreviewPropName = PreviewPropName,
    };
}

public sealed class AnimOverlaySlotDoc
{
    public string Name { get; set; } = "UpperBody";
    public string MaskId { get; set; } = string.Empty;
    public float DefaultBlendInSeconds { get; set; } = 0.08f;
    public float DefaultBlendOutSeconds { get; set; } = 0.12f;
    public int DefaultPriority { get; set; }

    public AnimOverlaySlotDoc Clone() => new()
    {
        Name = Name, MaskId = MaskId,
        DefaultBlendInSeconds = DefaultBlendInSeconds,
        DefaultBlendOutSeconds = DefaultBlendOutSeconds,
        DefaultPriority = DefaultPriority,
    };
}

public sealed class AnimConditionDoc
{
    public string ParamId { get; set; } = string.Empty;
    public AnimConditionOp Op { get; set; }
    public float ThresholdFloat { get; set; }
    public int ThresholdInt { get; set; }

    public AnimConditionDoc Clone() => new()
    {
        ParamId = ParamId, Op = Op, ThresholdFloat = ThresholdFloat, ThresholdInt = ThresholdInt,
    };
}

public sealed class AnimTransitionDoc
{
    public const string AnyStateId = "__any__";

    public string Id { get; set; } = string.Empty;
    public string FromStateId { get; set; } = string.Empty;
    public string ToStateId { get; set; } = string.Empty;
    public float BlendDurationSeconds { get; set; }
    public bool HasExitTime { get; set; }
    public float ExitTimeNormalized { get; set; } = 1.0f;
    public int Priority { get; set; }
    public bool CanTransitionToSelf { get; set; }
    public List<AnimConditionDoc> Conditions { get; set; } = new();

    public bool IsAnyState => string.Equals(FromStateId, AnyStateId, StringComparison.Ordinal);

    public AnimTransitionDoc Clone() => new()
    {
        Id = Id, FromStateId = FromStateId, ToStateId = ToStateId,
        BlendDurationSeconds = BlendDurationSeconds, HasExitTime = HasExitTime,
        ExitTimeNormalized = ExitTimeNormalized, Priority = Priority,
        CanTransitionToSelf = CanTransitionToSelf,
        Conditions = Conditions.Select(static c => c.Clone()).ToList(),
    };
}

public sealed class AnimLockEntry
{
    public AnimLockTargetKind TargetKind { get; set; }
    public string TargetId { get; set; } = string.Empty;
    public string? TrackName { get; set; }
    public string Owner { get; set; } = "Human";
    public string Reason { get; set; } = string.Empty;

    public AnimLockEntry Clone() => new()
    {
        TargetKind = TargetKind, TargetId = TargetId, TrackName = TrackName, Owner = Owner, Reason = Reason,
    };
}

public sealed class AnimNodeLayout
{
    public string StateId { get; set; } = string.Empty;
    public float X { get; set; }
    public float Y { get; set; }

    public AnimNodeLayout Clone() => new() { StateId = StateId, X = X, Y = Y };
}

// Versioned animation controller document separating runtime semantics from editor layout (Spec 0271 R7, ADR 0308).
public sealed class AnimationControllerDocument
{
    public const string CurrentSchemaVersion = "atlantis.anim_controller/1";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public string SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string DocumentId { get; set; } = string.Empty;
    public string SkeletonSignature { get; set; } = string.Empty;
    public ulong Revision { get; set; } = 1UL;
    public string DefaultStateId { get; set; } = string.Empty;
    public List<AnimParameterDoc> Parameters { get; set; } = new();
    public List<AnimStateDoc> States { get; set; } = new();
    public List<AnimTransitionDoc> Transitions { get; set; } = new();
    public List<AnimBoneMaskDoc> BoneMasks { get; set; } = new();
    public List<AnimBoneSocketDoc> Sockets { get; set; } = new();
    public AnimOverlaySlotDoc? OverlaySlot { get; set; }
    public List<AnimLockEntry> Locks { get; set; } = new();
    public List<AnimNodeLayout> Layout { get; set; } = new();

    public AnimationControllerDocument Clone() => new()
    {
        SchemaVersion = SchemaVersion,
        DocumentId = DocumentId,
        SkeletonSignature = SkeletonSignature,
        Revision = Revision,
        DefaultStateId = DefaultStateId,
        Parameters = Parameters.Select(static p => p.Clone()).ToList(),
        States = States.Select(static s => s.Clone()).ToList(),
        Transitions = Transitions.Select(static t => t.Clone()).ToList(),
        BoneMasks = BoneMasks.Select(static m => m.Clone()).ToList(),
        Sockets = Sockets.Select(static s => s.Clone()).ToList(),
        OverlaySlot = OverlaySlot?.Clone(),
        Locks = Locks.Select(static l => l.Clone()).ToList(),
        Layout = Layout.Select(static l => l.Clone()).ToList(),
    };

    public string Serialize() => JsonSerializer.Serialize(this, JsonOptions);

    public static AnimationControllerDocument Deserialize(string json)
    {
        AnimationControllerDocument? doc = JsonSerializer.Deserialize<AnimationControllerDocument>(json, JsonOptions);
        if (doc is null) throw new InvalidOperationException("Failed to deserialize AnimationControllerDocument.");
        doc.Parameters ??= new();
        doc.States ??= new();
        doc.Transitions ??= new();
        doc.BoneMasks ??= new();
        doc.Sockets ??= new();
        doc.Locks ??= new();
        doc.Layout ??= new();
        return doc;
    }

    // Layout- and revision-invariant SHA-256 digest of runtime semantics (Spec 0271 R7).
    public string ComputeSemanticHash()
    {
        var semantic = new
        {
            SchemaVersion,
            SkeletonSignature,
            DefaultStateId,
            Parameters,
            States,
            Transitions,
            BoneMasks,
            Sockets,
            OverlaySlot,
        };
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(semantic, JsonOptions));
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    public static List<AnimDiagnostic> Validate(AnimationControllerDocument doc)
    {
        var diags = new List<AnimDiagnostic>();
        if (!string.Equals(doc.SchemaVersion, CurrentSchemaVersion, StringComparison.Ordinal))
        {
            diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, doc.DocumentId, "schemaVersion",
                Expected: CurrentSchemaVersion, Actual: doc.SchemaVersion,
                Suggestion: $"Set schemaVersion to '{CurrentSchemaVersion}'.",
                Message: $"Unsupported schema version '{doc.SchemaVersion}'."));
        }

        var paramById = new Dictionary<string, AnimParameterDoc>(StringComparer.Ordinal);
        var paramNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (AnimParameterDoc p in doc.Parameters)
        {
            if (string.IsNullOrWhiteSpace(p.Id) || !paramById.TryAdd(p.Id, p))
                diags.Add(new AnimDiagnostic(AnimErrorCode.DuplicateId, p.Id, "id", Message: $"Invalid or duplicate parameter id '{p.Id}'."));
            if (string.IsNullOrWhiteSpace(p.Name) || !paramNames.Add(p.Name))
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, p.Id, "name", Message: $"Invalid or duplicate parameter name '{p.Name}'."));
            if (p.Kind == AnimParamKind.Float && !float.IsFinite(p.DefaultFloat))
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, p.Id, "defaultFloat", Expected: "finite float", Actual: p.DefaultFloat.ToString(), Message: "Float default must be finite."));
        }

        var stateById = new Dictionary<string, AnimStateDoc>(StringComparer.Ordinal);
        var stateNames = new HashSet<string>(StringComparer.Ordinal);
        var eventIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (AnimStateDoc s in doc.States)
        {
            if (string.IsNullOrWhiteSpace(s.Id) || !stateById.TryAdd(s.Id, s))
                diags.Add(new AnimDiagnostic(AnimErrorCode.DuplicateId, s.Id, "id", Message: $"Invalid or duplicate state id '{s.Id}'."));
            if (string.IsNullOrWhiteSpace(s.Name) || !stateNames.Add(s.Name))
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, s.Id, "name", Message: $"Invalid or duplicate state name '{s.Name}'."));
            if (s.MotionKind == AnimMotionKind.Blend1D)
            {
                if (string.IsNullOrWhiteSpace(s.BlendParameterId) || !paramById.TryGetValue(s.BlendParameterId, out AnimParameterDoc? bp) || bp.Kind != AnimParamKind.Float)
                    diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, s.Id, "blendParameterId", Expected: "existing Float parameter id", Actual: s.BlendParameterId, Suggestion: "Bind a Float parameter (e.g., Speed) to the Blend1D state.", Message: $"Blend1D state '{s.Name}' requires a Float blendParameterId."));
                if (s.BlendChildren is null || s.BlendChildren.Count < 2)
                {
                    diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, s.Id, "blendChildren", Expected: ">= 2 children", Actual: (s.BlendChildren?.Count ?? 0).ToString(), Suggestion: "Add at least 2 clips (e.g., Walk and Run) with distinct thresholds.", Message: $"Blend1D state '{s.Name}' requires at least 2 children."));
                }
                else
                {
                    var childIds = new HashSet<string>(StringComparer.Ordinal);
                    var thresholds = new List<float>(s.BlendChildren.Count);
                    foreach (AnimBlend1DChildDoc ch in s.BlendChildren)
                    {
                        if (string.IsNullOrWhiteSpace(ch.Id) || !childIds.Add(ch.Id))
                            diags.Add(new AnimDiagnostic(AnimErrorCode.DuplicateId, ch.Id, "id", Message: $"Invalid or duplicate blend child id '{ch.Id}' in state '{s.Id}'."));
                        if (string.IsNullOrWhiteSpace(ch.ClipRef) && string.IsNullOrWhiteSpace(ch.ClipId))
                            diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, ch.Id, "clipRef", Suggestion: "Assign a clipId or clipRef to this blend child.", Message: $"Blend1D child '{ch.Id}' is missing clipId/clipRef."));
                        if (!float.IsFinite(ch.Threshold))
                            diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, ch.Id, "threshold", Expected: "finite float", Actual: ch.Threshold.ToString(), Message: $"Blend1D child '{ch.Id}' threshold must be finite."));
                        else
                            thresholds.Add(ch.Threshold);
                        if (!float.IsFinite(ch.TimeScale) || ch.TimeScale <= 0.0f)
                            diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, ch.Id, "timeScale", Expected: "> 0", Actual: ch.TimeScale.ToString(), Message: $"Blend1D child '{ch.Id}' timeScale must be > 0."));
                        if (!float.IsFinite(ch.PhaseOffset))
                            diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, ch.Id, "phaseOffset", Expected: "finite float", Actual: ch.PhaseOffset.ToString(), Message: $"Blend1D child '{ch.Id}' phaseOffset must be finite."));
                    }
                    thresholds.Sort();
                    for (int k = 1; k < thresholds.Count; ++k)
                    {
                        if (MathF.Abs(thresholds[k] - thresholds[k - 1]) <= 1e-6f)
                            diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, s.Id, "blendChildren.threshold", Actual: thresholds[k].ToString(), Suggestion: "Ensure every Blend1D child has a distinct threshold.", Message: $"Duplicate Blend1D threshold {thresholds[k]} in state '{s.Name}'."));
                    }
                }
            }
            else if (string.IsNullOrWhiteSpace(s.ClipRef) && string.IsNullOrWhiteSpace(s.ClipId))
            {
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, s.Id, "clipRef", Suggestion: "Assign a valid clipId or clipRef.", Message: $"State '{s.Id}' is missing clipId/clipRef."));
            }
            if (!float.IsFinite(s.Speed) || s.Speed < 0.0f)
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, s.Id, "speed", Expected: ">= 0", Actual: s.Speed.ToString(), Message: $"State '{s.Id}' has invalid speed."));

            foreach (AnimStateEventDoc ev in s.Events)
            {
                if (string.IsNullOrWhiteSpace(ev.Id) || !eventIds.Add(ev.Id))
                    diags.Add(new AnimDiagnostic(AnimErrorCode.DuplicateId, ev.Id, "id", Message: $"Invalid or duplicate event id '{ev.Id}'."));
                if (!float.IsFinite(ev.NormalizedTime) || ev.NormalizedTime < 0.0f || ev.NormalizedTime > 1.0f)
                    diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, ev.Id, "normalizedTime", Expected: "[0, 1]", Actual: ev.NormalizedTime.ToString(), Message: $"Event '{ev.Id}' normalizedTime out of range."));
            }
        }

        if (doc.States.Count == 0)
        {
            diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, doc.DocumentId, "states", Suggestion: "Add at least one state.", Message: "Controller must contain at least one state."));
        }
        else if (string.IsNullOrWhiteSpace(doc.DefaultStateId) || !stateById.ContainsKey(doc.DefaultStateId))
        {
            diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, doc.DocumentId, "defaultStateId",
                Expected: "existing state id", Actual: doc.DefaultStateId,
                Suggestion: $"Set defaultStateId to '{doc.States[0].Id}'.",
                Message: $"Default state '{doc.DefaultStateId}' does not exist."));
        }

        var transIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (AnimTransitionDoc t in doc.Transitions)
        {
            if (string.IsNullOrWhiteSpace(t.Id) || !transIds.Add(t.Id))
                diags.Add(new AnimDiagnostic(AnimErrorCode.DuplicateId, t.Id, "id", Message: $"Invalid or duplicate transition id '{t.Id}'."));
            if (!t.IsAnyState && !stateById.ContainsKey(t.FromStateId))
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, t.Id, "fromStateId", Expected: "existing state id or __any__", Actual: t.FromStateId, Message: $"Transition '{t.Id}' has unknown fromStateId '{t.FromStateId}'."));
            if (!stateById.ContainsKey(t.ToStateId))
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, t.Id, "toStateId", Expected: "existing state id", Actual: t.ToStateId, Message: $"Transition '{t.Id}' has unknown toStateId '{t.ToStateId}'."));
            if (!float.IsFinite(t.BlendDurationSeconds) || t.BlendDurationSeconds < 0.0f)
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, t.Id, "blendDurationSeconds", Expected: ">= 0 s", Actual: t.BlendDurationSeconds.ToString(), Message: $"Transition '{t.Id}' blendDurationSeconds must be finite and >= 0."));
            if (!float.IsFinite(t.ExitTimeNormalized) || t.ExitTimeNormalized < 0.0f || t.ExitTimeNormalized > 1.0f)
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, t.Id, "exitTimeNormalized", Expected: "[0, 1]", Actual: t.ExitTimeNormalized.ToString(), Message: $"Transition '{t.Id}' exitTimeNormalized must be in [0, 1]."));

            foreach (AnimConditionDoc c in t.Conditions)
            {
                if (!paramById.TryGetValue(c.ParamId, out AnimParameterDoc? p))
                {
                    diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, t.Id, "conditions", Expected: "existing parameter id", Actual: c.ParamId, Message: $"Condition references unknown parameter '{c.ParamId}'."));
                    continue;
                }
                if (!IsOpCompatible(p.Kind, c.Op))
                    diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, t.Id, "conditions", Expected: $"valid op for {p.Kind}", Actual: c.Op.ToString(), Message: $"Operator {c.Op} is incompatible with {p.Kind} parameter '{p.Name}'."));
                if (p.Kind == AnimParamKind.Float && !float.IsFinite(c.ThresholdFloat))
                    diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, t.Id, "conditions", Expected: "finite float", Actual: c.ThresholdFloat.ToString(), Message: "Condition float threshold must be finite."));
            }
        }

        var maskIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (AnimBoneMaskDoc m in doc.BoneMasks)
        {
            if (string.IsNullOrWhiteSpace(m.Id) || !maskIds.Add(m.Id))
                diags.Add(new AnimDiagnostic(AnimErrorCode.DuplicateId, m.Id, "id", Message: $"Invalid or duplicate bone mask id '{m.Id}'."));
            if (string.IsNullOrWhiteSpace(m.Name))
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, m.Id, "name", Message: $"Bone mask '{m.Id}' name is required."));
            if (!float.IsFinite(m.DefaultWeight) || m.DefaultWeight < 0.0f || m.DefaultWeight > 1.0f)
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, m.Id, "defaultWeight", Expected: "[0, 1]", Actual: m.DefaultWeight.ToString(), Message: $"Bone mask '{m.Id}' defaultWeight must be in [0, 1]."));
            foreach ((string b, float w) in m.BoneWeightOverrides)
            {
                if (!float.IsFinite(w) || w < 0.0f || w > 1.0f)
                    diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, m.Id, $"boneWeightOverrides.{b}", Expected: "[0, 1]", Actual: w.ToString(), Message: $"Bone mask '{m.Id}' override weight for '{b}' must be in [0, 1]."));
            }
        }

        var sockIds = new HashSet<string>(StringComparer.Ordinal);
        var sockNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (AnimBoneSocketDoc sk in doc.Sockets)
        {
            if (string.IsNullOrWhiteSpace(sk.Id) || !sockIds.Add(sk.Id))
                diags.Add(new AnimDiagnostic(AnimErrorCode.DuplicateId, sk.Id, "id", Message: $"Invalid or duplicate socket id '{sk.Id}'."));
            if (string.IsNullOrWhiteSpace(sk.Name) || !sockNames.Add(sk.Name))
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, sk.Id, "name", Message: $"Invalid or duplicate socket name '{sk.Name}'."));
            if (string.IsNullOrWhiteSpace(sk.BoneName))
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, sk.Id, "boneName", Message: $"Socket '{sk.Name}' requires a boneName."));
            if (sk.LocalPosition is null || sk.LocalPosition.Length != 3 || !sk.LocalPosition.All(float.IsFinite))
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, sk.Id, "localPosition", Message: $"Socket '{sk.Name}' localPosition must have 3 finite floats."));
            if (sk.LocalRotationXyzw is null || sk.LocalRotationXyzw.Length != 4 || !sk.LocalRotationXyzw.All(float.IsFinite))
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, sk.Id, "localRotationXyzw", Message: $"Socket '{sk.Name}' localRotationXyzw must have 4 finite floats."));
            if (sk.LocalScale is null || sk.LocalScale.Length != 3 || !sk.LocalScale.All(float.IsFinite))
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, sk.Id, "localScale", Message: $"Socket '{sk.Name}' localScale must have 3 finite floats."));
        }

        if (doc.OverlaySlot is { } slot)
        {
            if (string.IsNullOrWhiteSpace(slot.Name))
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, doc.DocumentId, "overlaySlot.name", Message: "OverlaySlot name is required."));
            if (!string.IsNullOrWhiteSpace(slot.MaskId) && !maskIds.Contains(slot.MaskId))
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, doc.DocumentId, "overlaySlot.maskId", Expected: "existing bone mask id", Actual: slot.MaskId, Message: $"OverlaySlot references unknown maskId '{slot.MaskId}'."));
            if (!float.IsFinite(slot.DefaultBlendInSeconds) || slot.DefaultBlendInSeconds < 0.0f)
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, doc.DocumentId, "overlaySlot.defaultBlendInSeconds", Expected: ">= 0", Actual: slot.DefaultBlendInSeconds.ToString(), Message: "OverlaySlot defaultBlendInSeconds must be >= 0."));
            if (!float.IsFinite(slot.DefaultBlendOutSeconds) || slot.DefaultBlendOutSeconds < 0.0f)
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, doc.DocumentId, "overlaySlot.defaultBlendOutSeconds", Expected: ">= 0", Actual: slot.DefaultBlendOutSeconds.ToString(), Message: "OverlaySlot defaultBlendOutSeconds must be >= 0."));
        }

        return diags;
    }

    public static bool IsOpCompatible(AnimParamKind kind, AnimConditionOp op) => kind switch
    {
        AnimParamKind.Bool => op is AnimConditionOp.IsTrue or AnimConditionOp.IsFalse,
        AnimParamKind.Trigger => op == AnimConditionOp.Triggered,
        AnimParamKind.Int => op is AnimConditionOp.Equals or AnimConditionOp.NotEquals
            or AnimConditionOp.Greater or AnimConditionOp.Less
            or AnimConditionOp.GreaterOrEqual or AnimConditionOp.LessOrEqual,
        AnimParamKind.Float => op is AnimConditionOp.Greater or AnimConditionOp.Less
            or AnimConditionOp.GreaterOrEqual or AnimConditionOp.LessOrEqual,
        _ => false,
    };
}
