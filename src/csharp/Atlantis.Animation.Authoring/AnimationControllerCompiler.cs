using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Atlantis.Animation.Authoring;

public sealed class AnimationCompileResult
{
    public bool Ok => Errors.Count == 0 && Compiled is not null;
    public CompiledAnimationController? Compiled { get; init; }
    public IReadOnlyList<AnimDiagnostic> Errors { get; init; } = Array.Empty<AnimDiagnostic>();
    public IReadOnlyList<AnimDiagnostic> Warnings { get; init; } = Array.Empty<AnimDiagnostic>();
    public IReadOnlyList<string> RequiredClipIds { get; init; } = Array.Empty<string>();
}

public sealed class AnimationPackageBuildResult
{
    public bool Ok => Errors.Count == 0 && Manifest is not null;
    public string OutputDirectory { get; init; } = string.Empty;
    public string ManifestPath { get; init; } = string.Empty;
    public AnimationPackageManifest? Manifest { get; init; }
    public string DependenciesManifestPath { get; init; } = string.Empty;
    public string DependencyDigest { get; init; } = string.Empty;
    public AnimDependencyManifest? Dependencies { get; init; }
    public IReadOnlyList<AnimDiagnostic> Errors { get; init; } = Array.Empty<AnimDiagnostic>();
    public IReadOnlyList<AnimDiagnostic> Warnings { get; init; } = Array.Empty<AnimDiagnostic>();
}

// Managed headless compiler, override resolver, binding checker, and standalone packager (Spec 0277 A3 R1 / ADR 0314).
public static class AnimationControllerCompiler
{
    // Exact runtime transition evaluation order: AnyState first, then Priority ascending, then definition index.
    public static IReadOnlyList<(AnimTransitionDoc Transition, int DefinitionIndex, bool IsAnyState)> GetOrderedTransitionsForState(
        AnimationControllerDocument doc, string stateId)
    {
        var anyList = new List<(AnimTransitionDoc T, int Idx)>();
        var stateList = new List<(AnimTransitionDoc T, int Idx)>();
        for (int i = 0; i < doc.Transitions.Count; ++i)
        {
            AnimTransitionDoc t = doc.Transitions[i];
            if (t.IsAnyState) anyList.Add((t, i));
            else if (string.Equals(t.FromStateId, stateId, StringComparison.Ordinal)) stateList.Add((t, i));
        }

        static int Compare((AnimTransitionDoc T, int Idx) a, (AnimTransitionDoc T, int Idx) b)
        {
            int c = a.T.Priority.CompareTo(b.T.Priority);
            return c != 0 ? c : a.Idx.CompareTo(b.Idx);
        }

        anyList.Sort(Compare);
        stateList.Sort(Compare);

        var ordered = new List<(AnimTransitionDoc, int, bool)>(anyList.Count + stateList.Count);
        foreach (var (t, idx) in anyList) ordered.Add((t, idx, true));
        foreach (var (t, idx) in stateList) ordered.Add((t, idx, false));
        return ordered;
    }

    public static AnimationCompileResult Compile(
        AnimationControllerDocument controller,
        IReadOnlyList<AnimationLibraryDocument>? libraries = null,
        AnimatorOverrideMapDocument? overrideMap = null,
        IReadOnlyList<AnimationClipMetadataDocument>? clipMetadata = null)
    {
        var errors = new List<AnimDiagnostic>(AnimationControllerDocument.Validate(controller));
        var warnings = new List<AnimDiagnostic>();

        if (overrideMap is not null)
        {
            if (!string.Equals(overrideMap.SchemaVersion, AnimatorOverrideMapDocument.CurrentSchemaVersion, StringComparison.Ordinal))
                errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, overrideMap.OverrideId, "schemaVersion", Expected: AnimatorOverrideMapDocument.CurrentSchemaVersion, Actual: overrideMap.SchemaVersion, Message: "Unsupported override map schema."));
            if (!string.IsNullOrEmpty(overrideMap.BaseControllerId) && !string.Equals(overrideMap.BaseControllerId, controller.DocumentId, StringComparison.Ordinal))
                errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, overrideMap.OverrideId, "baseControllerId", Expected: controller.DocumentId, Actual: overrideMap.BaseControllerId, Message: $"Override '{overrideMap.OverrideId}' targets '{overrideMap.BaseControllerId}', not '{controller.DocumentId}'."));
            if (!string.IsNullOrEmpty(controller.SkeletonSignature) && !string.IsNullOrEmpty(overrideMap.SkeletonSignature) &&
                !string.Equals(controller.SkeletonSignature, overrideMap.SkeletonSignature, StringComparison.Ordinal))
            {
                errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, overrideMap.OverrideId, "skeletonSignature", Expected: controller.SkeletonSignature, Actual: overrideMap.SkeletonSignature, Suggestion: "V1 override maps require the same skeletonSignature.", Message: "Override map skeletonSignature does not match controller."));
            }
        }

        // Graph reachability & shadowed-transition advisory warnings.
        AnalyzeGraphWarnings(controller, warnings);

        // Build clip lookup if libraries were provided (preserving SourceGuid alongside ClipId per Spec 0303 R2).
        Dictionary<string, (string SourceGuid, AnimationLibraryClipDoc Clip)>? clipById = null;
        Dictionary<string, List<(string SourceGuid, AnimationLibraryClipDoc Clip)>>? clipsByName = null;
        if (libraries is not null && libraries.Count > 0)
        {
            clipById = new(StringComparer.Ordinal);
            clipsByName = new(StringComparer.Ordinal);
            foreach (AnimationLibraryDocument lib in libraries)
            {
                foreach (AnimationLibraryClipDoc c in lib.Clips)
                {
                    if (!string.IsNullOrEmpty(c.ClipId)) clipById.TryAdd(c.ClipId, (lib.SourceGuid, c));
                    if (!clipsByName.TryGetValue(c.Name, out var list)) clipsByName[c.Name] = list = new();
                    list.Add((lib.SourceGuid, c));
                }
            }
        }
        var clipBindingsByKey = new Dictionary<string, CompiledClipBindingDef>(StringComparer.Ordinal);
        void RecordClipBinding(string srcGuid, AnimationLibraryClipDoc resolved, string ownerObjId)
        {
            bool skinnedController = !string.IsNullOrEmpty(controller.SkeletonSignature);
            if (skinnedController && string.Equals(resolved.TargetKind, "rigid", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, ownerObjId, "targetKind",
                    Expected: "skinned", Actual: resolved.TargetKind,
                    Suggestion: "Bind a skeletal ('skinned') clip rather than a scene-node ('rigid') clip to a skinned controller.",
                    Message: $"Clip '{resolved.Name}' ('{resolved.ClipId}') has rigid targetKind on skinned controller '{controller.DocumentId}'."));
            }
            if (skinnedController && !string.IsNullOrWhiteSpace(resolved.ArtifactPath) && resolved.ChannelCount == 0u)
            {
                errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, ownerObjId, "channelCount",
                    Expected: "> 0", Actual: "0",
                    Suggestion: "Reimport clip with valid skeletal bone channels.",
                    Message: $"Skinned clip '{resolved.Name}' ('{resolved.ClipId}') from '{resolved.ArtifactPath}' has zero skeletal channels."));
            }
            string k = AnimationProjectIndex.ClipIdentityKey(srcGuid, resolved.ClipId);
            if (!string.IsNullOrEmpty(k) && !clipBindingsByKey.ContainsKey(k))
            {
                clipBindingsByKey[k] = new CompiledClipBindingDef
                {
                    SourceGuid = srcGuid,
                    ClipId = resolved.ClipId,
                    ClipName = resolved.Name,
                    SkeletonSignature = resolved.SkeletonSignature,
                    ArtifactPath = resolved.ArtifactPath,
                    TargetKind = resolved.TargetKind,
                    ContentHash = resolved.ContentHash,
                };
            }
        }

        var metaByClipId = new Dictionary<string, AnimationClipMetadataDocument>(StringComparer.Ordinal);
        if (clipMetadata is not null)
        {
            foreach (AnimationClipMetadataDocument m in clipMetadata)
            {
                if (!string.IsNullOrEmpty(m.ClipId)) metaByClipId[m.ClipId] = m;
            }
        }

        var compiledParams = new List<CompiledParamDef>(controller.Parameters.Count);
        var paramIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < controller.Parameters.Count; ++i)
        {
            AnimParameterDoc p = controller.Parameters[i];
            paramIndexById[p.Id] = i;
            compiledParams.Add(new CompiledParamDef
            {
                Name = p.Name,
                Kind = ToCamelKind(p.Kind),
                DefaultBool = p.DefaultBool,
                DefaultInt = p.DefaultInt,
                DefaultFloat = p.DefaultFloat,
            });
        }

        var compiledStates = new List<CompiledStateDef>(controller.States.Count);
        var stateIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
        var requiredClipIds = new HashSet<string>(StringComparer.Ordinal);
        int defaultStateIndex = -1;

        for (int i = 0; i < controller.States.Count; ++i)
        {
            AnimStateDoc s = controller.States[i];
            stateIndexById[s.Id] = i;
            if (string.Equals(s.Id, controller.DefaultStateId, StringComparison.Ordinal)) defaultStateIndex = i;

            if (s.MotionKind == AnimMotionKind.Blend1D)
            {
                var compiledChildren = new List<CompiledBlend1DChildDef>(s.BlendChildren.Count);
                foreach (AnimBlend1DChildDoc ch in s.BlendChildren.OrderBy(static c => c.Threshold))
                {
                    string chClipId = ch.ClipId;
                    string chClipName = ch.ClipRef;
                    if (overrideMap is not null)
                    {
                        AnimClipOverrideEntry? chOv = overrideMap.Entries.Find(e =>
                            (!string.IsNullOrEmpty(e.SourceClipId) && !string.IsNullOrEmpty(ch.ClipId) && string.Equals(e.SourceClipId, ch.ClipId, StringComparison.Ordinal)));
                        if (chOv is not null)
                        {
                            if (!string.IsNullOrEmpty(chOv.TargetClipId)) chClipId = chOv.TargetClipId;
                            if (!string.IsNullOrEmpty(chOv.TargetClipRef)) chClipName = chOv.TargetClipRef;
                        }
                    }

                    string chSourceGuid = string.Empty;
                    if (clipById is not null && clipsByName is not null)
                    {
                        AnimationLibraryClipDoc? resolved = null;
                        if (!string.IsNullOrWhiteSpace(chClipId))
                        {
                            if (!clipById.TryGetValue(chClipId, out var pair))
                                errors.Add(new AnimDiagnostic(AnimErrorCode.ObjectNotFound, ch.Id, "clipId", Actual: chClipId, Message: $"Blend1D child '{ch.Id}' in '{s.Name}' references missing ClipId '{chClipId}'."));
                            else
                            {
                                chSourceGuid = pair.SourceGuid;
                                resolved = pair.Clip;
                            }
                        }
                        else if (!string.IsNullOrWhiteSpace(chClipName))
                        {
                            if (!clipsByName.TryGetValue(chClipName, out var matches) || matches.Count == 0)
                                errors.Add(new AnimDiagnostic(AnimErrorCode.ObjectNotFound, ch.Id, "clipRef", Actual: chClipName, Message: $"Blend1D child '{ch.Id}' in '{s.Name}' references missing clipRef '{chClipName}'."));
                            else if (matches.Count > 1)
                                errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, ch.Id, "clipRef", Actual: chClipName, Message: $"Blend1D child '{ch.Id}' clipRef '{chClipName}' is ambiguous."));
                            else
                            {
                                chSourceGuid = matches[0].SourceGuid;
                                resolved = matches[0].Clip;
                            }
                        }
                        if (resolved is not null)
                        {
                            if (!string.IsNullOrEmpty(controller.SkeletonSignature) && !string.IsNullOrEmpty(resolved.SkeletonSignature) &&
                                !string.Equals(controller.SkeletonSignature, resolved.SkeletonSignature, StringComparison.Ordinal))
                            {
                                errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, ch.Id, "skeletonSignature",
                                    Expected: controller.SkeletonSignature, Actual: resolved.SkeletonSignature,
                                    Message: $"Blend1D child '{ch.Id}' clip '{resolved.Name}' has incompatible skeleton '{resolved.SkeletonSignature}'."));
                            }
                            RecordClipBinding(chSourceGuid, resolved, ch.Id);
                            chClipId = resolved.ClipId;
                            chClipName = resolved.Name;
                        }
                    }
                    if (string.IsNullOrWhiteSpace(chClipName)) chClipName = chClipId;
                    if (!string.IsNullOrWhiteSpace(chClipId)) requiredClipIds.Add(chClipId);

                    var chEvents = new List<CompiledEventDef>();
                    if (!string.IsNullOrEmpty(chClipId) && metaByClipId.TryGetValue(chClipId, out AnimationClipMetadataDocument? chMeta) &&
                        chMeta.SourceDurationSeconds > 1e-6f)
                    {
                        foreach (AnimClipEventDoc cev in chMeta.Events)
                        {
                            if (cev.TimeSeconds < 0.0f || cev.TimeSeconds > chMeta.SourceDurationSeconds + 1e-5f) continue;
                            chEvents.Add(new CompiledEventDef
                            {
                                NormalizedTime = AnimationClipMetadataDocument.SecondsToNormalized(cev.TimeSeconds, 0.0f, chMeta.SourceDurationSeconds),
                                EventId = cev.EventId, Payload = cev.Payload,
                            });
                        }
                    }
                    compiledChildren.Add(new CompiledBlend1DChildDef
                    {
                        SourceGuid = chSourceGuid, ClipId = chClipId, ClipName = chClipName, Threshold = ch.Threshold,
                        TimeScale = ch.TimeScale, PhaseOffset = ch.PhaseOffset, Events = chEvents,
                    });
                }

                var sharedEvents = s.Events.Select(static ev => new CompiledEventDef
                {
                    NormalizedTime = ev.NormalizedTime, EventId = ev.EventId, Payload = ev.Payload,
                }).ToList();

                int bParamIdx = paramIndexById.TryGetValue(s.BlendParameterId, out int pi) ? pi : -1;
                compiledStates.Add(new CompiledStateDef
                {
                    Id = s.Id, Name = s.Name,
                    SourceGuid = compiledChildren.Count > 0 ? compiledChildren[0].SourceGuid : string.Empty,
                    ClipId = compiledChildren.Count > 0 ? compiledChildren[0].ClipId : string.Empty,
                    ClipName = compiledChildren.Count > 0 ? compiledChildren[0].ClipName : string.Empty,
                    Loop = s.Loop, Speed = s.Speed,
                    MotionKind = "blend1D",
                    BlendParamIndex = bParamIdx,
                    SyncNormalizedPhase = s.SyncNormalizedPhase,
                    EventSourceMode = s.EventSourceMode == AnimEventSourceMode.DominantChildOnly ? "dominantChildOnly" : "sharedPhaseTrack",
                    CancelsOverlay = s.CancelsOverlay,
                    BlendChildren = compiledChildren,
                    Events = sharedEvents,
                });
                continue;
            }

            string effectiveClipId = s.ClipId;
            string effectiveClipName = s.ClipRef;
            if (overrideMap is not null)
            {
                AnimClipOverrideEntry? ov = overrideMap.Entries.Find(e =>
                    (!string.IsNullOrEmpty(e.StateId) && string.Equals(e.StateId, s.Id, StringComparison.Ordinal)) ||
                    (!string.IsNullOrEmpty(e.SourceClipId) && !string.IsNullOrEmpty(s.ClipId) && string.Equals(e.SourceClipId, s.ClipId, StringComparison.Ordinal)));
                if (ov is not null)
                {
                    if (!string.IsNullOrEmpty(ov.TargetClipId)) effectiveClipId = ov.TargetClipId;
                    if (!string.IsNullOrEmpty(ov.TargetClipRef)) effectiveClipName = ov.TargetClipRef;
                }
            }

            string effectiveSourceGuid = string.Empty;
            if (clipById is not null && clipsByName is not null)
            {
                AnimationLibraryClipDoc? resolvedClip = null;
                if (!string.IsNullOrWhiteSpace(effectiveClipId))
                {
                    if (!clipById.TryGetValue(effectiveClipId, out var pair))
                    {
                        errors.Add(new AnimDiagnostic(AnimErrorCode.ObjectNotFound, s.Id, "clipId", Actual: effectiveClipId,
                            Suggestion: "Assign an existing ClipId from a compatible AnimationLibrary.",
                            Message: $"State '{s.Name}' references missing ClipId '{effectiveClipId}'."));
                    }
                    else
                    {
                        effectiveSourceGuid = pair.SourceGuid;
                        resolvedClip = pair.Clip;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(effectiveClipName))
                {
                    if (!clipsByName.TryGetValue(effectiveClipName, out var matches) || matches.Count == 0)
                    {
                        errors.Add(new AnimDiagnostic(AnimErrorCode.ObjectNotFound, s.Id, "clipRef", Actual: effectiveClipName,
                            Suggestion: "Assign a valid clipId or clipRef from available libraries.",
                            Message: $"State '{s.Name}' references missing clipRef '{effectiveClipName}'."));
                    }
                    else if (matches.Count > 1)
                    {
                        errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, s.Id, "clipRef", Actual: effectiveClipName,
                            Suggestion: "Specify explicit clipId to disambiguate duplicate clip names.",
                            Message: $"State '{s.Name}' clipRef '{effectiveClipName}' is ambiguous ({matches.Count} matches)."));
                    }
                    else
                    {
                        effectiveSourceGuid = matches[0].SourceGuid;
                        resolvedClip = matches[0].Clip;
                    }
                }

                if (resolvedClip is not null)
                {
                    if (!string.IsNullOrEmpty(controller.SkeletonSignature) && !string.IsNullOrEmpty(resolvedClip.SkeletonSignature) &&
                        !string.Equals(controller.SkeletonSignature, resolvedClip.SkeletonSignature, StringComparison.Ordinal))
                    {
                        errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, s.Id, "skeletonSignature",
                            Expected: controller.SkeletonSignature, Actual: resolvedClip.SkeletonSignature,
                            Suggestion: "Use a clip compatible with the controller's skeletonSignature.",
                            Message: $"State '{s.Name}' clip '{resolvedClip.Name}' has incompatible skeleton '{resolvedClip.SkeletonSignature}'."));
                    }
                    RecordClipBinding(effectiveSourceGuid, resolvedClip, s.Id);
                    effectiveClipId = resolvedClip.ClipId;
                    effectiveClipName = resolvedClip.Name;
                }
            }

            if (string.IsNullOrWhiteSpace(effectiveClipName)) effectiveClipName = effectiveClipId;
            if (!string.IsNullOrWhiteSpace(effectiveClipId)) requiredClipIds.Add(effectiveClipId);

            var events = new List<CompiledEventDef>();
            foreach (AnimStateEventDoc ev in s.Events)
                events.Add(new CompiledEventDef { NormalizedTime = ev.NormalizedTime, EventId = ev.EventId, Payload = ev.Payload });

            // Merge authored A2 clip-level event tracks (converted to normalized time) if clip metadata was provided.
            if (!string.IsNullOrEmpty(effectiveClipId) && metaByClipId.TryGetValue(effectiveClipId, out AnimationClipMetadataDocument? meta) &&
                meta.SourceDurationSeconds > 1e-6f)
            {
                foreach (AnimClipEventDoc cev in meta.Events)
                {
                    if (cev.TimeSeconds < 0.0f || cev.TimeSeconds > meta.SourceDurationSeconds + 1e-5f) continue;
                    events.Add(new CompiledEventDef
                    {
                        NormalizedTime = AnimationClipMetadataDocument.SecondsToNormalized(cev.TimeSeconds, 0.0f, meta.SourceDurationSeconds),
                        EventId = cev.EventId,
                        Payload = cev.Payload,
                    });
                }
            }

            compiledStates.Add(new CompiledStateDef
            {
                Id = s.Id,
                Name = s.Name,
                SourceGuid = effectiveSourceGuid,
                ClipId = effectiveClipId,
                ClipName = effectiveClipName,
                Loop = s.Loop,
                Speed = s.Speed,
                CancelsOverlay = s.CancelsOverlay,
                Events = events,
            });
        }

        // Spec 0282 A5 R3: validate and compile bone masks, sockets, and overlay slot against skeleton when available.
        SkeletonDescriptorDoc? skeleton = FindMatchingSkeleton(controller.SkeletonSignature, libraries);
        var compiledMasks = new List<CompiledBoneMaskDef>(controller.BoneMasks.Count);
        var maskNameById = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (AnimBoneMaskDoc m in controller.BoneMasks)
        {
            maskNameById[m.Id] = m.Name;
            var resolvedWeights = new List<float>();
            if (skeleton is not null && skeleton.Bones.Count > 0)
            {
                if (!string.IsNullOrWhiteSpace(m.RootBone) &&
                    !skeleton.Bones.Any(b => string.Equals(b.Name, m.RootBone, StringComparison.Ordinal)))
                {
                    errors.Add(new AnimDiagnostic(AnimErrorCode.ObjectNotFound, m.Id, "rootBone",
                        Actual: m.RootBone, Suggestion: "Pick an existing bone from the character skeleton.",
                        Message: $"BoneMask '{m.Name}' references missing root bone '{m.RootBone}'."));
                }
                foreach (string ex in m.ExcludeBones)
                {
                    if (!skeleton.Bones.Any(b => string.Equals(b.Name, ex, StringComparison.Ordinal)))
                    {
                        warnings.Add(new AnimDiagnostic(AnimErrorCode.ObjectNotFound, m.Id, "excludeBones",
                            Actual: ex, Message: $"BoneMask '{m.Name}' exclude bone '{ex}' not found in skeleton."));
                    }
                }
                resolvedWeights.AddRange(ResolveBoneMaskWeights(skeleton, m));
            }
            compiledMasks.Add(new CompiledBoneMaskDef
            {
                Id = m.Id, Name = m.Name, RootBone = m.RootBone, IncludeSubtree = m.IncludeSubtree,
                DefaultWeight = m.DefaultWeight,
                ExcludeBones = new List<string>(m.ExcludeBones),
                BoneWeightOverrides = new Dictionary<string, float>(m.BoneWeightOverrides, StringComparer.Ordinal),
                JointWeights = resolvedWeights,
            });
        }

        var compiledSockets = new List<CompiledSocketDef>(controller.Sockets.Count);
        foreach (AnimBoneSocketDoc sk in controller.Sockets)
        {
            int jIdx = -1;
            if (skeleton is not null && skeleton.Bones.Count > 0)
            {
                jIdx = skeleton.Bones.FindIndex(b => string.Equals(b.Name, sk.BoneName, StringComparison.Ordinal));
                if (jIdx < 0)
                {
                    errors.Add(new AnimDiagnostic(AnimErrorCode.ObjectNotFound, sk.Id, "boneName",
                        Actual: sk.BoneName, Suggestion: "Select a valid bone name from the skeleton tree.",
                        Message: $"Socket '{sk.Name}' references missing bone '{sk.BoneName}'."));
                }
            }
            compiledSockets.Add(new CompiledSocketDef
            {
                Id = sk.Id, Name = sk.Name, BoneName = sk.BoneName, JointIndex = jIdx,
                LocalPosition = (float[])sk.LocalPosition.Clone(),
                LocalRotationXyzw = (float[])sk.LocalRotationXyzw.Clone(),
                LocalScale = (float[])sk.LocalScale.Clone(),
            });
        }

        CompiledOverlaySlotDef? compiledSlot = null;
        if (controller.OverlaySlot is { } slot)
        {
            string mName = !string.IsNullOrEmpty(slot.MaskId) && maskNameById.TryGetValue(slot.MaskId, out string? resolvedName)
                ? resolvedName : string.Empty;
            compiledSlot = new CompiledOverlaySlotDef
            {
                Name = slot.Name, MaskName = mName,
                DefaultBlendInSeconds = slot.DefaultBlendInSeconds,
                DefaultBlendOutSeconds = slot.DefaultBlendOutSeconds,
                DefaultPriority = slot.DefaultPriority,
            };
        }

        if (errors.Count > 0)
        {
            return new AnimationCompileResult { Errors = errors, Warnings = warnings };
        }

        var compiledTransitions = new List<CompiledTransitionDef>(controller.Transitions.Count);
        foreach (AnimTransitionDoc t in controller.Transitions)
        {
            int fromIdx = t.IsAnyState ? -1 : stateIndexById[t.FromStateId];
            int toIdx = stateIndexById[t.ToStateId];
            var conds = new List<CompiledConditionDef>(t.Conditions.Count);
            foreach (AnimConditionDoc c in t.Conditions)
            {
                conds.Add(new CompiledConditionDef
                {
                    ParamIndex = paramIndexById[c.ParamId],
                    Op = ToCamelOp(c.Op),
                    ThresholdFloat = c.ThresholdFloat,
                    ThresholdInt = c.ThresholdInt,
                });
            }
            compiledTransitions.Add(new CompiledTransitionDef
            {
                FromStateIndex = fromIdx,
                ToStateIndex = toIdx,
                BlendDurationSeconds = t.BlendDurationSeconds,
                HasExitTime = t.HasExitTime,
                ExitTimeNormalized = t.ExitTimeNormalized,
                Priority = t.Priority,
                CanTransitionToSelf = t.CanTransitionToSelf,
                Conditions = conds,
            });
        }

        var compiled = new CompiledAnimationController
        {
            ControllerId = controller.DocumentId,
            OverrideId = overrideMap?.OverrideId ?? string.Empty,
            SkeletonSignature = controller.SkeletonSignature,
            SemanticHash = controller.ComputeSemanticHash(),
            DefaultStateIndex = defaultStateIndex,
            Parameters = compiledParams,
            States = compiledStates,
            Transitions = compiledTransitions,
            BoneMasks = compiledMasks,
            Sockets = compiledSockets,
            OverlaySlot = compiledSlot,
            ClipBindings = clipBindingsByKey.Values
                .OrderBy(static b => b.SourceGuid, StringComparer.Ordinal)
                .ThenBy(static b => b.ClipId, StringComparer.Ordinal)
                .ToList(),
        };

        return new AnimationCompileResult
        {
            Compiled = compiled,
            Errors = errors,
            Warnings = warnings,
            RequiredClipIds = requiredClipIds.OrderBy(static id => id, StringComparer.Ordinal).ToArray(),
        };
    }

    public static IReadOnlyList<AnimDiagnostic> ValidateBinding(
        AnimatorBindingDocument binding,
        AnimationControllerDocument? controller,
        IReadOnlyList<AnimationLibraryDocument> libraries,
        AnimatorOverrideMapDocument? overrideMap = null,
        IReadOnlyList<AnimationClipMetadataDocument>? clipMetadata = null)
    {
        var diags = new List<AnimDiagnostic>();
        string objId = string.IsNullOrWhiteSpace(binding.EntityGuid) ? binding.BindingId : binding.EntityGuid;

        if (!string.Equals(binding.SchemaVersion, AnimatorBindingDocument.CurrentSchemaVersion, StringComparison.Ordinal))
            diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, objId, "schemaVersion", Expected: AnimatorBindingDocument.CurrentSchemaVersion, Actual: binding.SchemaVersion, Message: "Unsupported binding schema."));
        if (string.IsNullOrWhiteSpace(binding.EntityGuid))
            diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, objId, "entityGuid", Message: $"Binding '{binding.BindingId}' is missing root entityGuid."));
        if (binding.PartEntityGuids.Count == 0)
            diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, objId, "partEntityGuids", Suggestion: "Bind at least one skinned renderable part entity.", Message: $"Binding '{binding.BindingId}' ({objId}) has no bound partEntityGuids."));
        if (controller is null)
        {
            diags.Add(new AnimDiagnostic(AnimErrorCode.ObjectNotFound, objId, "controllerId", Actual: binding.ControllerId, Suggestion: "Assign an existing controller document.", Message: $"Binding '{binding.BindingId}' ({objId}) references missing controller '{binding.ControllerId}'."));
            return diags;
        }
        if (!string.IsNullOrWhiteSpace(binding.OverrideMapId) && overrideMap is null)
        {
            diags.Add(new AnimDiagnostic(AnimErrorCode.ObjectNotFound, objId, "overrideMapId", Actual: binding.OverrideMapId, Suggestion: "Provide the referenced AnimatorOverrideMapDocument or clear overrideMapId.", Message: $"Binding '{binding.BindingId}' ({objId}) references missing overrideMap '{binding.OverrideMapId}'."));
            return diags;
        }
        if (!string.IsNullOrEmpty(binding.SkeletonSignature) && !string.IsNullOrEmpty(controller.SkeletonSignature) &&
            !string.Equals(binding.SkeletonSignature, controller.SkeletonSignature, StringComparison.Ordinal))
        {
            diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, objId, "skeletonSignature", Expected: controller.SkeletonSignature, Actual: binding.SkeletonSignature, Suggestion: "Bind a controller matching the character skeletonSignature.", Message: $"Entity '{objId}' skeleton '{binding.SkeletonSignature}' is incompatible with controller '{controller.DocumentId}'."));
        }

        // Validate default parameter overrides against declared parameter names & types.
        var paramByName = controller.Parameters.ToDictionary(static p => p.Name, StringComparer.Ordinal);
        foreach (string k in binding.DefaultBoolOverrides.Keys)
        {
            if (!paramByName.TryGetValue(k, out AnimParameterDoc? p) || p.Kind != AnimParamKind.Bool)
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, objId, $"defaultBoolOverrides.{k}", Message: $"Entity '{objId}' default bool override '{k}' does not match a Bool parameter."));
        }
        foreach (string k in binding.DefaultIntOverrides.Keys)
        {
            if (!paramByName.TryGetValue(k, out AnimParameterDoc? p) || p.Kind != AnimParamKind.Int)
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, objId, $"defaultIntOverrides.{k}", Message: $"Entity '{objId}' default int override '{k}' does not match an Int parameter."));
        }
        foreach ((string k, float v) in binding.DefaultFloatOverrides)
        {
            if (!paramByName.TryGetValue(k, out AnimParameterDoc? p) || p.Kind != AnimParamKind.Float || !float.IsFinite(v))
                diags.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, objId, $"defaultFloatOverrides.{k}", Message: $"Entity '{objId}' default float override '{k}' is invalid."));
        }

        AnimationCompileResult compiled = Compile(controller, libraries, overrideMap, clipMetadata);
        diags.AddRange(compiled.Errors);
        return diags;
    }

    public static AnimationPackageBuildResult BuildPackage(
        string outputDirectory,
        IReadOnlyList<AnimationControllerDocument> controllers,
        IReadOnlyList<AnimationLibraryDocument> libraries,
        IReadOnlyList<AnimatorOverrideMapDocument>? overrides = null,
        IReadOnlyList<AnimatorBindingDocument>? bindings = null,
        IReadOnlyList<AnimationClipMetadataDocument>? clipMetadata = null)
    {
        var errors = new List<AnimDiagnostic>();
        var warnings = new List<AnimDiagnostic>();

        var controllerById = new Dictionary<string, AnimationControllerDocument>(StringComparer.Ordinal);
        foreach (AnimationControllerDocument c in controllers)
        {
            if (string.IsNullOrWhiteSpace(c.DocumentId))
            {
                errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, string.Empty, "documentId", Message: "Controller DocumentId is required for packaging."));
                continue;
            }
            if (!controllerById.TryAdd(c.DocumentId, c))
                errors.Add(new AnimDiagnostic(AnimErrorCode.DuplicateId, c.DocumentId, "documentId", Actual: c.DocumentId, Message: $"Duplicate controller DocumentId '{c.DocumentId}' in package input."));
        }

        var overrideById = new Dictionary<string, AnimatorOverrideMapDocument>(StringComparer.Ordinal);
        if (overrides is not null)
        {
            foreach (AnimatorOverrideMapDocument o in overrides)
            {
                if (string.IsNullOrWhiteSpace(o.OverrideId))
                {
                    errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, string.Empty, "overrideId", Message: "Override OverrideId is required for packaging."));
                    continue;
                }
                if (!overrideById.TryAdd(o.OverrideId, o))
                    errors.Add(new AnimDiagnostic(AnimErrorCode.DuplicateId, o.OverrideId, "overrideId", Actual: o.OverrideId, Message: $"Duplicate override OverrideId '{o.OverrideId}' in package input."));
            }
        }

        // Collect all distinct logical (ControllerId, OverrideId) targets before allocating paths.
        var logicalTargets = new List<(AnimationControllerDocument Controller, AnimatorOverrideMapDocument? Override)>();
        var seenLogicalKeys = new HashSet<(string ControllerId, string OverrideId)>();
        foreach (AnimationControllerDocument c in controllerById.Values)
        {
            if (seenLogicalKeys.Add((c.DocumentId, string.Empty)))
                logicalTargets.Add((c, null));
        }
        foreach (AnimatorOverrideMapDocument ov in overrideById.Values)
        {
            if (!controllerById.TryGetValue(ov.BaseControllerId, out AnimationControllerDocument? baseCtrl))
            {
                errors.Add(new AnimDiagnostic(AnimErrorCode.ObjectNotFound, ov.OverrideId, "baseControllerId", Actual: ov.BaseControllerId, Message: $"Override '{ov.OverrideId}' references missing controller '{ov.BaseControllerId}'."));
                continue;
            }
            if (seenLogicalKeys.Add((baseCtrl.DocumentId, ov.OverrideId)))
                logicalTargets.Add((baseCtrl, ov));
        }

        // Two-pass order-independent, case-insensitively collision-free path allocation keyed by (ControllerId, OverrideId).
        var slugCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (ctrl, ov) in logicalTargets)
        {
            string slug = BuildArtifactSlug(ctrl.DocumentId, ov?.OverrideId);
            slugCounts.TryGetValue(slug, out int cnt);
            slugCounts[slug] = cnt + 1;
        }

        var pathByLogicalKey = new Dictionary<(string ControllerId, string OverrideId), string>();
        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (ctrl, ov) in logicalTargets)
        {
            string cid = ctrl.DocumentId;
            string oid = ov?.OverrideId ?? string.Empty;
            string slug = BuildArtifactSlug(cid, ov?.OverrideId);
            bool needsHash = slugCounts[slug] > 1 || IsReservedWindowsFileName(slug);
            string relPath;
            if (!needsHash)
            {
                relPath = $"compiled/{slug}.animcompiled.json";
            }
            else
            {
                string hash = ComputeLogicalKeyHashHex(cid, oid);
                relPath = $"compiled/{slug}_{hash[..8]}.animcompiled.json";
                if (usedPaths.Contains(relPath))
                    relPath = $"compiled/{slug}_{hash[..16]}.animcompiled.json";
                if (usedPaths.Contains(relPath))
                    relPath = $"compiled/{slug}_{hash}.animcompiled.json";
            }
            usedPaths.Add(relPath);
            pathByLogicalKey[(cid, oid)] = relPath;
        }

        var compiledOutputs = new List<(string RelPath, CompiledAnimationController Compiled, PackagedControllerEntry Entry)>();
        var compiledByLogicalKey = new Dictionary<(string ControllerId, string OverrideId), (string RelPath, CompiledAnimationController Compiled)>();
        foreach (var (ctrl, ov) in logicalTargets)
        {
            var key = (ctrl.DocumentId, ov?.OverrideId ?? string.Empty);
            string relPath = pathByLogicalKey[key];
            AnimationCompileResult res = Compile(ctrl, libraries, ov, clipMetadata);
            errors.AddRange(res.Errors);
            warnings.AddRange(res.Warnings);
            if (res.Compiled is not null)
            {
                compiledByLogicalKey[key] = (relPath, res.Compiled);
                compiledOutputs.Add((relPath, res.Compiled, new PackagedControllerEntry
                {
                    ControllerId = ctrl.DocumentId,
                    OverrideId = ov?.OverrideId ?? string.Empty,
                    ArtifactRelativePath = relPath,
                    SkeletonSignature = res.Compiled.SkeletonSignature,
                    SemanticHash = res.Compiled.SemanticHash,
                    RequiredClipIds = res.RequiredClipIds.ToList(),
                }));
            }
        }

        var bindingEntries = new List<PackagedBindingEntry>();
        var seenBindingIds = new HashSet<string>(StringComparer.Ordinal);
        var partDriverByEntity = new Dictionary<string, string>(StringComparer.Ordinal);
        if (bindings is not null)
        {
            foreach (AnimatorBindingDocument b in bindings)
            {
                if (!string.IsNullOrWhiteSpace(b.BindingId) && !seenBindingIds.Add(b.BindingId))
                {
                    errors.Add(new AnimDiagnostic(AnimErrorCode.DuplicateId, b.BindingId, "bindingId", Actual: b.BindingId, Message: $"Duplicate bindingId '{b.BindingId}' in package input."));
                    continue;
                }
                foreach (string partGuid in b.PartEntityGuids)
                {
                    if (string.IsNullOrWhiteSpace(partGuid)) continue;
                    string ownerLabel = string.IsNullOrWhiteSpace(b.BindingId) ? b.EntityGuid : b.BindingId;
                    if (partDriverByEntity.TryGetValue(partGuid, out string? prevDriver) &&
                        !string.Equals(prevDriver, ownerLabel, StringComparison.Ordinal))
                    {
                        errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, partGuid, "partEntityGuids",
                            Expected: $"single driver ({prevDriver})", Actual: ownerLabel,
                            Suggestion: "Ensure each multi-part entity is owned by exactly one character driver binding.",
                            Message: $"Multi-part entity '{partGuid}' is claimed by multiple drivers: '{prevDriver}' and '{ownerLabel}'."));
                    }
                    else
                    {
                        partDriverByEntity[partGuid] = ownerLabel;
                    }
                }
                controllerById.TryGetValue(b.ControllerId, out AnimationControllerDocument? ctrl);
                AnimatorOverrideMapDocument? ov = string.IsNullOrWhiteSpace(b.OverrideMapId) ? null : (overrideById.TryGetValue(b.OverrideMapId, out var o) ? o : null);
                IReadOnlyList<AnimDiagnostic> bErrors = ValidateBinding(b, ctrl, libraries, ov, clipMetadata);
                errors.AddRange(bErrors);
                if (bErrors.Count == 0 && ctrl is not null)
                {
                    var key = (ctrl.DocumentId, ov?.OverrideId ?? string.Empty);
                    if (!pathByLogicalKey.TryGetValue(key, out string? relPath))
                    {
                        errors.Add(new AnimDiagnostic(AnimErrorCode.ObjectNotFound, b.BindingId, "artifactRelativePath",
                            Message: $"Binding '{b.BindingId}' resolved to unpackaged target ('{key.Item1}', '{key.Item2}')."));
                        continue;
                    }
                    bindingEntries.Add(new PackagedBindingEntry
                    {
                        BindingId = b.BindingId,
                        EntityGuid = b.EntityGuid,
                        ControllerId = b.ControllerId,
                        OverrideMapId = b.OverrideMapId,
                        ArtifactRelativePath = relPath,
                        SkeletonSignature = b.SkeletonSignature,
                        PartEntityGuids = new List<string>(b.PartEntityGuids),
                        DefaultBoolOverrides = new Dictionary<string, bool>(b.DefaultBoolOverrides, StringComparer.Ordinal),
                        DefaultIntOverrides = new Dictionary<string, int>(b.DefaultIntOverrides, StringComparer.Ordinal),
                        DefaultFloatOverrides = new Dictionary<string, float>(b.DefaultFloatOverrides, StringComparer.Ordinal),
                    });
                }
            }
        }

        // Pre-publish identity verification: unique paths and exact manifest <-> artifact identity.
        var verifiedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (relPath, compiled, entry) in compiledOutputs)
        {
            if (!verifiedPaths.Add(relPath))
                errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, entry.ControllerId, "artifactRelativePath", Actual: relPath, Message: $"Duplicate packaged artifact path '{relPath}'."));
            if (!string.Equals(compiled.ControllerId, entry.ControllerId, StringComparison.Ordinal) ||
                !string.Equals(compiled.OverrideId, entry.OverrideId, StringComparison.Ordinal))
            {
                errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, entry.ControllerId, "identity",
                    Expected: $"{entry.ControllerId}/{entry.OverrideId}", Actual: $"{compiled.ControllerId}/{compiled.OverrideId}",
                    Message: $"Compiled artifact identity mismatch for '{relPath}'."));
            }
        }
        foreach (PackagedBindingEntry be in bindingEntries)
        {
            var key = (be.ControllerId, be.OverrideMapId ?? string.Empty);
            if (!compiledByLogicalKey.TryGetValue(key, out var target) ||
                !string.Equals(target.RelPath, be.ArtifactRelativePath, StringComparison.Ordinal) ||
                !string.Equals(target.Compiled.ControllerId, be.ControllerId, StringComparison.Ordinal) ||
                !string.Equals(target.Compiled.OverrideId, be.OverrideMapId ?? string.Empty, StringComparison.Ordinal))
            {
                errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, be.BindingId, "artifactRelativePath",
                    Actual: be.ArtifactRelativePath, Message: $"Binding '{be.BindingId}' does not match compiled artifact identity for '{be.ControllerId}'."));
            }
        }

        if (errors.Count > 0)
        {
            return new AnimationPackageBuildResult { OutputDirectory = outputDirectory, Errors = errors, Warnings = warnings };
        }

        Directory.CreateDirectory(outputDirectory);
        Directory.CreateDirectory(Path.Combine(outputDirectory, "compiled"));
        var utf8 = new UTF8Encoding(false);
        foreach (var (relPath, compiled, _) in compiledOutputs)
        {
            string full = Path.Combine(outputDirectory, relPath.Replace('/', Path.DirectorySeparatorChar));
            string tmp = full + ".tmp." + Guid.NewGuid().ToString("N");
            File.WriteAllText(tmp, compiled.Serialize(), utf8);
            File.Move(tmp, full, overwrite: true);
        }

        var manifest = new AnimationPackageManifest
        {
            Controllers = compiledOutputs.Select(static x => x.Entry).ToList(),
            Bindings = bindingEntries,
        };
        string manifestPath = Path.Combine(outputDirectory, "anim_package.manifest.json");
        string tmpManifest = manifestPath + ".tmp." + Guid.NewGuid().ToString("N");
        File.WriteAllText(tmpManifest, manifest.Serialize(), utf8);
        File.Move(tmpManifest, manifestPath, overwrite: true);

        AnimDependencyManifest deps = BuildDependencyManifest(
            compiledOutputs.Select(static x => (x.RelPath, x.Compiled)).ToArray(),
            libraries,
            bindingEntries,
            clipMetadata);
        string depsPath = Path.Combine(outputDirectory, AnimDependencyManifest.DefaultFileName);
        string tmpDeps = depsPath + ".tmp." + Guid.NewGuid().ToString("N");
        File.WriteAllText(tmpDeps, deps.Serialize(), utf8);
        File.Move(tmpDeps, depsPath, overwrite: true);

        return new AnimationPackageBuildResult
        {
            OutputDirectory = outputDirectory,
            ManifestPath = manifestPath,
            Manifest = manifest,
            DependenciesManifestPath = depsPath,
            DependencyDigest = deps.DependencyDigest,
            Dependencies = deps,
            Errors = errors,
            Warnings = warnings,
        };
    }

    // Deterministic dependency manifest and digest shared across BuildPackage, BatchVerifier, and Studio (Spec 0305 / ADR 0339).
    public static AnimDependencyManifest BuildDependencyManifest(
        IReadOnlyList<(string RelPath, CompiledAnimationController Compiled)> compiledArtifacts,
        IReadOnlyList<AnimationLibraryDocument>? libraries = null,
        IReadOnlyList<PackagedBindingEntry>? bindings = null,
        IReadOnlyList<AnimationClipMetadataDocument>? clipMetadata = null)
    {
        var durationByKey = new Dictionary<string, float>(StringComparer.Ordinal);
        if (libraries is not null)
        {
            foreach (AnimationLibraryDocument lib in libraries)
            {
                foreach (AnimationLibraryClipDoc c in lib.Clips)
                {
                    if (c.DurationSeconds <= 0.0f) continue;
                    string k = AnimationProjectIndex.ClipIdentityKey(lib.SourceGuid, c.ClipId);
                    if (!string.IsNullOrEmpty(k)) durationByKey.TryAdd(k, c.DurationSeconds);
                    if (!string.IsNullOrEmpty(c.ClipId)) durationByKey.TryAdd(c.ClipId, c.DurationSeconds);
                }
            }
        }

        var depControllers = new List<AnimDependencyControllerEntry>(compiledArtifacts.Count);
        var clipsByKey = new Dictionary<string, AnimDependencyClipEntry>(StringComparer.Ordinal);
        var referencedClipIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (relPath, compiled) in compiledArtifacts)
        {
            depControllers.Add(new AnimDependencyControllerEntry
            {
                ControllerId = compiled.ControllerId,
                OverrideId = compiled.OverrideId,
                ArtifactRelativePath = relPath,
                SkeletonSignature = compiled.SkeletonSignature,
                SemanticHash = compiled.SemanticHash,
            });
            foreach (CompiledClipBindingDef cb in compiled.ClipBindings)
            {
                string key = AnimationProjectIndex.ClipIdentityKey(cb.SourceGuid, cb.ClipId);
                if (!string.IsNullOrEmpty(cb.ClipId)) referencedClipIds.Add(cb.ClipId);
                if (string.IsNullOrEmpty(key) || clipsByKey.ContainsKey(key)) continue;
                float dur = durationByKey.TryGetValue(key, out float d1)
                    ? d1
                    : (!string.IsNullOrEmpty(cb.ClipId) && durationByKey.TryGetValue(cb.ClipId, out float d2) ? d2 : 0.0f);
                clipsByKey[key] = new AnimDependencyClipEntry
                {
                    SourceGuid = cb.SourceGuid,
                    ClipId = cb.ClipId,
                    ClipName = cb.ClipName,
                    SkeletonSignature = cb.SkeletonSignature,
                    ArtifactPath = cb.ArtifactPath,
                    TargetKind = cb.TargetKind,
                    ContentHash = cb.ContentHash,
                    DurationSeconds = dur,
                };
            }
            foreach (CompiledStateDef st in compiled.States)
            {
                if (!string.IsNullOrEmpty(st.ClipId)) referencedClipIds.Add(st.ClipId);
                foreach (CompiledBlend1DChildDef ch in st.BlendChildren)
                    if (!string.IsNullOrEmpty(ch.ClipId)) referencedClipIds.Add(ch.ClipId);
            }
        }

        var controllerSkelSigs = new HashSet<string>(StringComparer.Ordinal);
        bool anyOverlaySlot = false;
        foreach (var (_, compiled) in compiledArtifacts)
        {
            if (!string.IsNullOrEmpty(compiled.SkeletonSignature)) controllerSkelSigs.Add(compiled.SkeletonSignature);
            if (compiled.OverlaySlot is not null) anyOverlaySlot = true;
        }
        if (anyOverlaySlot && libraries is not null)
        {
            foreach (AnimationLibraryDocument lib in libraries)
            {
                if (controllerSkelSigs.Count > 0 && !string.IsNullOrEmpty(lib.Skeleton.Signature) &&
                    !controllerSkelSigs.Contains(lib.Skeleton.Signature))
                    continue;
                foreach (AnimationLibraryClipDoc c in lib.Clips)
                {
                    string key = AnimationProjectIndex.ClipIdentityKey(lib.SourceGuid, c.ClipId);
                    if (string.IsNullOrEmpty(key) || clipsByKey.ContainsKey(key)) continue;
                    if (!string.IsNullOrEmpty(c.ClipId)) referencedClipIds.Add(c.ClipId);
                    clipsByKey[key] = new AnimDependencyClipEntry
                    {
                        SourceGuid = lib.SourceGuid,
                        ClipId = c.ClipId,
                        ClipName = c.Name,
                        SkeletonSignature = c.SkeletonSignature,
                        ArtifactPath = c.ArtifactPath,
                        TargetKind = c.TargetKind,
                        ContentHash = c.ContentHash,
                        DurationSeconds = c.DurationSeconds,
                    };
                }
            }
        }

        var depBindings = new List<AnimDependencyBindingEntry>();
        if (bindings is not null)
        {
            foreach (PackagedBindingEntry b in bindings)
            {
                depBindings.Add(new AnimDependencyBindingEntry
                {
                    BindingId = b.BindingId,
                    EntityGuid = b.EntityGuid,
                    ControllerId = b.ControllerId,
                    OverrideMapId = b.OverrideMapId,
                    SkeletonSignature = b.SkeletonSignature,
                    PartEntityGuids = new List<string>(b.PartEntityGuids),
                });
            }
        }

        var depMeta = new List<AnimDependencyMetadataEntry>();
        if (clipMetadata is not null)
        {
            foreach (AnimationClipMetadataDocument m in clipMetadata)
            {
                if (referencedClipIds.Count > 0 && !string.IsNullOrEmpty(m.ClipId) && !referencedClipIds.Contains(m.ClipId))
                    continue;
                depMeta.Add(new AnimDependencyMetadataEntry
                {
                    SourceGuid = m.SourceGuid,
                    ClipId = m.ClipId,
                    SemanticHash = m.ComputeSemanticHash(),
                });
            }
        }

        var deps = new AnimDependencyManifest
        {
            Controllers = depControllers
                .OrderBy(static c => c.ControllerId, StringComparer.Ordinal)
                .ThenBy(static c => c.OverrideId, StringComparer.Ordinal)
                .ToList(),
            Bindings = depBindings
                .OrderBy(static b => b.BindingId, StringComparer.Ordinal)
                .ThenBy(static b => b.EntityGuid, StringComparer.Ordinal)
                .ToList(),
            RequiredClips = clipsByKey.Values
                .OrderBy(static c => c.SourceGuid, StringComparer.Ordinal)
                .ThenBy(static c => c.ClipId, StringComparer.Ordinal)
                .ThenBy(static c => c.ClipName, StringComparer.Ordinal)
                .ToList(),
            ClipMetadata = depMeta
                .OrderBy(static m => m.SourceGuid, StringComparer.Ordinal)
                .ThenBy(static m => m.ClipId, StringComparer.Ordinal)
                .ToList(),
        };
        deps.DependencyDigest = deps.ComputeDigest();
        return deps;
    }

    public static string ComputeControllerDependencyDigest(
        AnimationControllerDocument controller,
        IReadOnlyList<AnimationLibraryDocument>? libraries = null,
        AnimatorOverrideMapDocument? overrideMap = null,
        IReadOnlyList<AnimationClipMetadataDocument>? clipMetadata = null,
        AnimatorBindingDocument? binding = null)
    {
        AnimationCompileResult comp = Compile(controller, libraries, overrideMap, clipMetadata);
        if (comp.Compiled is null) return string.Empty;
        PackagedBindingEntry[]? bArr = binding is null
            ? null
            : new[]
            {
                new PackagedBindingEntry
                {
                    BindingId = binding.BindingId,
                    EntityGuid = binding.EntityGuid,
                    ControllerId = binding.ControllerId,
                    OverrideMapId = binding.OverrideMapId,
                    SkeletonSignature = binding.SkeletonSignature,
                    PartEntityGuids = new List<string>(binding.PartEntityGuids),
                },
            };
        return BuildDependencyManifest(new[] { (string.Empty, comp.Compiled) }, libraries, bArr, clipMetadata).DependencyDigest;
    }

    // Generates an editable discrete Idle -> Walk -> Run locomotion controller template with clean layout (Spec 0277 A3 R1).
    public static AnimationControllerDocument CreateLocomotionTemplate(
        string documentId,
        string skeletonSignature,
        AnimationLibraryClipDoc idleClip,
        AnimationLibraryClipDoc walkClip,
        AnimationLibraryClipDoc runClip)
    {
        return new AnimationControllerDocument
        {
            DocumentId = documentId,
            SkeletonSignature = skeletonSignature,
            DefaultStateId = "st_idle",
            Parameters =
            {
                new AnimParameterDoc { Id = "p_speed", Name = "Speed", Kind = AnimParamKind.Float, Unit = "m/s", DefaultFloat = 0.0f },
                new AnimParameterDoc { Id = "p_grounded", Name = "Grounded", Kind = AnimParamKind.Bool, DefaultBool = true },
            },
            States =
            {
                new AnimStateDoc { Id = "st_idle", Name = "Idle", ClipId = idleClip.ClipId, ClipRef = idleClip.Name, Loop = true, Speed = 1.0f },
                new AnimStateDoc { Id = "st_walk", Name = "Walk", ClipId = walkClip.ClipId, ClipRef = walkClip.Name, Loop = true, Speed = 1.0f },
                new AnimStateDoc { Id = "st_run", Name = "Run", ClipId = runClip.ClipId, ClipRef = runClip.Name, Loop = true, Speed = 1.0f },
            },
            Transitions =
            {
                new AnimTransitionDoc
                {
                    Id = "tr_idle_walk", FromStateId = "st_idle", ToStateId = "st_walk", BlendDurationSeconds = 0.12f, Priority = 10,
                    Conditions =
                    {
                        new AnimConditionDoc { ParamId = "p_grounded", Op = AnimConditionOp.IsTrue },
                        new AnimConditionDoc { ParamId = "p_speed", Op = AnimConditionOp.Greater, ThresholdFloat = 0.10f },
                    },
                },
                new AnimTransitionDoc
                {
                    Id = "tr_walk_idle", FromStateId = "st_walk", ToStateId = "st_idle", BlendDurationSeconds = 0.15f, Priority = 10,
                    Conditions = { new AnimConditionDoc { ParamId = "p_speed", Op = AnimConditionOp.Less, ThresholdFloat = 0.05f } },
                },
                new AnimTransitionDoc
                {
                    Id = "tr_walk_run", FromStateId = "st_walk", ToStateId = "st_run", BlendDurationSeconds = 0.12f, Priority = 10,
                    Conditions = { new AnimConditionDoc { ParamId = "p_speed", Op = AnimConditionOp.GreaterOrEqual, ThresholdFloat = 3.0f } },
                },
                new AnimTransitionDoc
                {
                    Id = "tr_run_walk", FromStateId = "st_run", ToStateId = "st_walk", BlendDurationSeconds = 0.15f, Priority = 10,
                    Conditions = { new AnimConditionDoc { ParamId = "p_speed", Op = AnimConditionOp.Less, ThresholdFloat = 2.6f } },
                },
            },
            Layout =
            {
                new AnimNodeLayout { StateId = "st_idle", X = 120f, Y = 160f },
                new AnimNodeLayout { StateId = "st_walk", X = 360f, Y = 160f },
                new AnimNodeLayout { StateId = "st_run", X = 600f, Y = 160f },
            },
        };
    }

    // Generates an editable continuous Idle <-> Move (1D BlendTree Walk@1.5 / Run@4.5) template with hysteresis & shared footsteps (Spec 0279 A4 R3).
    public static AnimationControllerDocument CreateContinuousLocomotionTemplate(
        string documentId,
        string skeletonSignature,
        AnimationLibraryClipDoc idleClip,
        AnimationLibraryClipDoc walkClip,
        AnimationLibraryClipDoc runClip)
    {
        return new AnimationControllerDocument
        {
            DocumentId = documentId,
            SkeletonSignature = skeletonSignature,
            DefaultStateId = "st_idle",
            Parameters =
            {
                new AnimParameterDoc { Id = "p_speed", Name = "Speed", Kind = AnimParamKind.Float, Unit = "m/s", DefaultFloat = 0.0f },
                new AnimParameterDoc { Id = "p_grounded", Name = "Grounded", Kind = AnimParamKind.Bool, DefaultBool = true },
            },
            States =
            {
                new AnimStateDoc { Id = "st_idle", Name = "Idle", ClipId = idleClip.ClipId, ClipRef = idleClip.Name, Loop = true, Speed = 1.0f },
                new AnimStateDoc
                {
                    Id = "st_move", Name = "Move", Loop = true, Speed = 1.0f,
                    MotionKind = AnimMotionKind.Blend1D,
                    BlendParameterId = "p_speed",
                    SyncNormalizedPhase = true,
                    EventSourceMode = AnimEventSourceMode.SharedPhaseTrack,
                    BlendChildren =
                    {
                        new AnimBlend1DChildDoc { Id = "bc_walk", ClipId = walkClip.ClipId, ClipRef = walkClip.Name, Threshold = 1.5f, TimeScale = 1.0f },
                        new AnimBlend1DChildDoc { Id = "bc_run", ClipId = runClip.ClipId, ClipRef = runClip.Name, Threshold = 4.5f, TimeScale = 1.0f },
                    },
                    Events =
                    {
                        new AnimStateEventDoc { Id = "ev_foot_l", NormalizedTime = 0.25f, EventId = 1, Payload = 0, TrackName = "footsteps" },
                        new AnimStateEventDoc { Id = "ev_foot_r", NormalizedTime = 0.75f, EventId = 2, Payload = 1, TrackName = "footsteps" },
                    },
                },
            },
            Transitions =
            {
                new AnimTransitionDoc
                {
                    Id = "tr_idle_move", FromStateId = "st_idle", ToStateId = "st_move", BlendDurationSeconds = 0.12f, Priority = 10,
                    Conditions =
                    {
                        new AnimConditionDoc { ParamId = "p_grounded", Op = AnimConditionOp.IsTrue },
                        new AnimConditionDoc { ParamId = "p_speed", Op = AnimConditionOp.Greater, ThresholdFloat = 0.10f },
                    },
                },
                new AnimTransitionDoc
                {
                    Id = "tr_move_idle", FromStateId = "st_move", ToStateId = "st_idle", BlendDurationSeconds = 0.15f, Priority = 10,
                    Conditions =
                    {
                        new AnimConditionDoc { ParamId = "p_grounded", Op = AnimConditionOp.IsTrue },
                        new AnimConditionDoc { ParamId = "p_speed", Op = AnimConditionOp.Less, ThresholdFloat = 0.05f },
                    },
                },
            },
            Layout =
            {
                new AnimNodeLayout { StateId = "st_idle", X = 140f, Y = 160f },
                new AnimNodeLayout { StateId = "st_move", X = 420f, Y = 160f },
            },
        };
    }

    // Spec 0282 A5: canonical skeleton subtree weight resolver matching C++ buildSubtreeBoneMask bit-for-bit.
    public static float[] ResolveBoneMaskWeights(SkeletonDescriptorDoc skeleton, AnimBoneMaskDoc mask)
    {
        int n = skeleton.Bones.Count;
        var weights = new float[n];
        if (n == 0) return weights;
        float defW = float.IsFinite(mask.DefaultWeight) ? Math.Clamp(mask.DefaultWeight, 0.0f, 1.0f) : 0.0f;
        int rootIdx = skeleton.Bones.FindIndex(b => string.Equals(b.Name, mask.RootBone, StringComparison.Ordinal));
        var excluded = new bool[n];
        for (int i = 0; i < n; ++i)
        {
            if (mask.ExcludeBones.Contains(skeleton.Bones[i].Name, StringComparer.Ordinal))
                excluded[i] = true;
        }
        if (rootIdx >= 0 && defW > 0.0f)
        {
            if (!mask.IncludeSubtree)
            {
                if (!excluded[rootIdx]) weights[rootIdx] = defW;
            }
            else
            {
                for (int i = 0; i < n; ++i)
                {
                    int cur = i;
                    bool hitEx = false, hitRoot = false;
                    for (int hops = 0; hops < n && cur >= 0 && cur < n; ++hops)
                    {
                        if (excluded[cur]) { hitEx = true; break; }
                        if (cur == rootIdx) { hitRoot = true; break; }
                        cur = skeleton.Bones[cur].ParentIndex;
                    }
                    if (hitRoot && !hitEx) weights[i] = defW;
                }
            }
        }
        foreach ((string bone, float ov) in mask.BoneWeightOverrides)
        {
            int idx = skeleton.Bones.FindIndex(b => string.Equals(b.Name, bone, StringComparison.Ordinal));
            if (idx >= 0 && float.IsFinite(ov)) weights[idx] = Math.Clamp(ov, 0.0f, 1.0f);
        }
        return weights;
    }

    // Spec 0282 A5: full V1 locomotion + UpperBody mask + Hit interrupt + RightHand socket template.
    public static AnimationControllerDocument CreateFullV1LocomotionTemplate(
        string documentId,
        string skeletonSignature,
        AnimationLibraryClipDoc idleClip,
        AnimationLibraryClipDoc walkClip,
        AnimationLibraryClipDoc runClip,
        AnimationLibraryClipDoc hitClip,
        string upperBodyRootBone = "Spine",
        string handBone = "RightHand")
    {
        AnimationControllerDocument doc = CreateContinuousLocomotionTemplate(documentId, skeletonSignature, idleClip, walkClip, runClip);
        doc.Parameters.Add(new AnimParameterDoc { Id = "p_hit", Name = "Hit", Kind = AnimParamKind.Trigger });
        doc.States.Add(new AnimStateDoc
        {
            Id = "st_hit", Name = "Hit", ClipId = hitClip.ClipId, ClipRef = hitClip.Name, Loop = false, Speed = 1.0f, CancelsOverlay = true,
        });
        doc.Transitions.Add(new AnimTransitionDoc
        {
            Id = "tr_any_hit", FromStateId = AnimTransitionDoc.AnyStateId, ToStateId = "st_hit",
            BlendDurationSeconds = 0.04f, Priority = 0, CanTransitionToSelf = false,
            Conditions = { new AnimConditionDoc { ParamId = "p_hit", Op = AnimConditionOp.Triggered } },
        });
        doc.Transitions.Add(new AnimTransitionDoc
        {
            Id = "tr_hit_move", FromStateId = "st_hit", ToStateId = "st_move",
            BlendDurationSeconds = 0.10f, HasExitTime = true, ExitTimeNormalized = 0.9f, Priority = 10,
            Conditions =
            {
                new AnimConditionDoc { ParamId = "p_grounded", Op = AnimConditionOp.IsTrue },
                new AnimConditionDoc { ParamId = "p_speed", Op = AnimConditionOp.Greater, ThresholdFloat = 0.10f },
            },
        });
        doc.Transitions.Add(new AnimTransitionDoc
        {
            Id = "tr_hit_idle", FromStateId = "st_hit", ToStateId = "st_idle",
            BlendDurationSeconds = 0.10f, HasExitTime = true, ExitTimeNormalized = 0.9f, Priority = 20,
            Conditions = { new AnimConditionDoc { ParamId = "p_grounded", Op = AnimConditionOp.IsTrue } },
        });
        doc.BoneMasks.Add(new AnimBoneMaskDoc
        {
            Id = "mask_upper_body", Name = "UpperBodyMask", RootBone = upperBodyRootBone, IncludeSubtree = true, DefaultWeight = 1.0f,
        });
        doc.Sockets.Add(new AnimBoneSocketDoc
        {
            Id = "sock_right_hand", Name = "RightHandSocket", BoneName = handBone,
            LocalPosition = new[] { 0.0f, 0.0f, 0.1f }, PreviewPropName = "Prop_Item",
        });
        doc.OverlaySlot = new AnimOverlaySlotDoc
        {
            Name = "UpperBody", MaskId = "mask_upper_body", DefaultBlendInSeconds = 0.08f, DefaultBlendOutSeconds = 0.12f, DefaultPriority = 0,
        };
        doc.Layout.Add(new AnimNodeLayout { StateId = "st_hit", X = 280f, Y = 340f });
        return doc;
    }

    internal static SkeletonDescriptorDoc? FindMatchingSkeleton(string skeletonSig, IReadOnlyList<AnimationLibraryDocument>? libraries)
    {
        if (libraries is null || libraries.Count == 0) return null;
        foreach (AnimationLibraryDocument lib in libraries)
        {
            if (lib.Skeleton.Bones.Count == 0) continue;
            if (string.IsNullOrEmpty(skeletonSig) || string.Equals(lib.Skeleton.Signature, skeletonSig, StringComparison.Ordinal))
                return lib.Skeleton;
        }
        return null;
    }

    private static void AnalyzeGraphWarnings(AnimationControllerDocument doc, List<AnimDiagnostic> warnings)
    {
        if (doc.States.Count == 0) return;
        var reachable = new HashSet<string>(StringComparer.Ordinal);
        var q = new Queue<string>();
        if (!string.IsNullOrWhiteSpace(doc.DefaultStateId))
        {
            reachable.Add(doc.DefaultStateId);
            q.Enqueue(doc.DefaultStateId);
        }
        foreach (AnimTransitionDoc t in doc.Transitions)
        {
            if (t.IsAnyState && reachable.Add(t.ToStateId)) q.Enqueue(t.ToStateId);
        }
        while (q.Count > 0)
        {
            string cur = q.Dequeue();
            foreach (AnimTransitionDoc t in doc.Transitions)
            {
                if (string.Equals(t.FromStateId, cur, StringComparison.Ordinal) && reachable.Add(t.ToStateId))
                    q.Enqueue(t.ToStateId);
            }
        }
        foreach (AnimStateDoc s in doc.States)
        {
            if (!reachable.Contains(s.Id))
            {
                warnings.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, s.Id, "unreachable",
                    Suggestion: "Add a transition into this state or remove unused state.",
                    Message: $"State '{s.Name}' ({s.Id}) is unreachable from default state '{doc.DefaultStateId}'."));
            }
        }

        // Shadowed transition warning: an earlier unconditional no-exit-time edge from the same state shadows later edges.
        foreach (AnimStateDoc s in doc.States)
        {
            var ordered = GetOrderedTransitionsForState(doc, s.Id);
            string? unconditionalShadowId = null;
            foreach (var (t, _, isAny) in ordered)
            {
                if (isAny) continue;
                if (unconditionalShadowId is not null)
                {
                    warnings.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, t.Id, "shadowed",
                        Actual: unconditionalShadowId,
                        Suggestion: $"Add a condition to '{unconditionalShadowId}' or give '{t.Id}' a lower priority value.",
                        Message: $"Transition '{t.Id}' is shadowed by earlier unconditional transition '{unconditionalShadowId}'."));
                }
                else if (!t.HasExitTime && t.Conditions.Count == 0)
                {
                    unconditionalShadowId = t.Id;
                }
            }
        }
    }

    private static string ToCamelKind(AnimParamKind k) => k switch
    {
        AnimParamKind.Bool => "bool",
        AnimParamKind.Int => "int",
        AnimParamKind.Float => "float",
        AnimParamKind.Trigger => "trigger",
        _ => "float",
    };

    private static string ToCamelOp(AnimConditionOp op) => op switch
    {
        AnimConditionOp.IsTrue => "isTrue",
        AnimConditionOp.IsFalse => "isFalse",
        AnimConditionOp.Equals => "equals",
        AnimConditionOp.NotEquals => "notEquals",
        AnimConditionOp.Greater => "greater",
        AnimConditionOp.Less => "less",
        AnimConditionOp.GreaterOrEqual => "greaterOrEqual",
        AnimConditionOp.LessOrEqual => "lessOrEqual",
        AnimConditionOp.Triggered => "triggered",
        _ => "isTrue",
    };

    private static string BuildArtifactSlug(string controllerId, string? overrideId) =>
        string.IsNullOrEmpty(overrideId)
            ? SanitizeFileName(controllerId)
            : $"{SanitizeFileName(controllerId)}__{SanitizeFileName(overrideId)}";

    private static string ComputeLogicalKeyHashHex(string controllerId, string overrideId)
    {
        byte[] bytes = Encoding.UTF8.GetBytes($"{controllerId.Length}:{controllerId}|{overrideId.Length}:{overrideId}");
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static bool IsReservedWindowsFileName(string name)
    {
        string upper = name.ToUpperInvariant();
        if (upper is "CON" or "PRN" or "AUX" or "NUL") return true;
        if (upper.Length == 4 && (upper.StartsWith("COM", StringComparison.Ordinal) || upper.StartsWith("LPT", StringComparison.Ordinal)) &&
            upper[3] is >= '1' and <= '9')
            return true;
        return false;
    }

    private static string SanitizeFileName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_');
        return sb.Length == 0 ? "controller" : sb.ToString();
    }
}
