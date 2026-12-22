using System;
using System.Collections.Generic;
using System.Linq;

namespace Atlantis.Animation.Authoring;

public enum ClipReimportStatus
{
    Matched = 0,
    Reordered = 1,
    Added = 2,
    Missing = 3,
    Ambiguous = 4,
    IncompatibleSkeleton = 5,
}

public sealed record ClipReimportDiffEntry(
    ClipReimportStatus Status,
    string ClipId,
    string SourceKey,
    string Name,
    int PreviousIndex,
    int CurrentIndex,
    string Detail);

public sealed class ReimportDiffReport
{
    public bool SkeletonCompatible { get; init; } = true;
    public bool BlocksPublish { get; init; }
    public IReadOnlyList<ClipReimportDiffEntry> Entries { get; init; } = Array.Empty<ClipReimportDiffEntry>();
    public IReadOnlyList<SkeletonRemapDiagnostic> SkeletonDiagnostics { get; init; } = Array.Empty<SkeletonRemapDiagnostic>();
}

public sealed class ReimportApplyResult
{
    public AnimationLibraryDocument UpdatedLibrary { get; init; } = new();
    public ReimportDiffReport Diff { get; init; } = new();
    public bool CanPublish => !Diff.BlocksPublish;
}

public sealed record CompatibleClipEntry(
    string SourceGuid,
    string ClipId,
    string Name,
    float DurationSeconds,
    string SkeletonSignature,
    string TargetKind,
    bool IsReadOnlyLegacyView);

public sealed class CompatibleClipQueryResult
{
    public string TargetSkeletonSignature { get; init; } = string.Empty;
    public IReadOnlyList<CompatibleClipEntry> CompatibleClips { get; init; } = Array.Empty<CompatibleClipEntry>();
    public IReadOnlyList<AnimDiagnostic> IncompatibilityDiagnostics { get; init; } = Array.Empty<AnimDiagnostic>();
}

public sealed record StateClipResolution(
    string StateId,
    string StateName,
    string ClipId,
    string ClipName,
    string SourceGuid,
    bool ResolvedByClipId);

public sealed class CharacterDependencyReport
{
    public string CharacterId { get; init; } = string.Empty;
    public string SkeletonSignature { get; init; } = string.Empty;
    public bool CanPublish => Blockers.Count == 0;
    public IReadOnlyList<StateClipResolution> ResolvedStates { get; init; } = Array.Empty<StateClipResolution>();
    public IReadOnlyList<AnimDiagnostic> Blockers { get; init; } = Array.Empty<AnimDiagnostic>();
}

// Shared animation library query, dependency inspection, and reimport reconciliation service (Spec 0273 R5-R6 / ADR 0310).
public static class AnimationLibraryService
{
    public static CompatibleClipQueryResult QueryCompatibleClips(
        IReadOnlyList<AnimationLibraryDocument> libraries,
        string targetSkeletonSignature)
    {
        var compatible = new List<CompatibleClipEntry>();
        var diagnostics = new List<AnimDiagnostic>();

        foreach (AnimationLibraryDocument lib in libraries)
        {
            foreach (AnimationLibraryClipDoc clip in lib.Clips)
            {
                bool matches = string.IsNullOrEmpty(targetSkeletonSignature) ||
                               string.Equals(clip.SkeletonSignature, targetSkeletonSignature, StringComparison.Ordinal);
                if (matches)
                {
                    compatible.Add(new CompatibleClipEntry(
                        lib.SourceGuid, clip.ClipId, clip.Name, clip.DurationSeconds,
                        clip.SkeletonSignature, clip.TargetKind, lib.IsReadOnlyLegacyView));
                }
                else
                {
                    diagnostics.Add(new AnimDiagnostic(
                        AnimErrorCode.ValidationFailed,
                        ObjectId: clip.ClipId,
                        Field: "skeletonSignature",
                        Expected: targetSkeletonSignature,
                        Actual: clip.SkeletonSignature,
                        Suggestion: "Append or retarget clip onto matching character skeleton before binding.",
                        Message: $"Clip '{clip.Name}' ({clip.ClipId}) targets skeleton '{clip.SkeletonSignature}', incompatible with '{targetSkeletonSignature}'."));
                }
            }
        }

        compatible.Sort(static (a, b) =>
        {
            int c = string.CompareOrdinal(a.Name, b.Name);
            return c != 0 ? c : string.CompareOrdinal(a.ClipId, b.ClipId);
        });

        return new CompatibleClipQueryResult
        {
            TargetSkeletonSignature = targetSkeletonSignature,
            CompatibleClips = compatible,
            IncompatibilityDiagnostics = diagnostics,
        };
    }

    public static CharacterDependencyReport QueryCharacterDependencies(
        AnimationControllerDocument controller,
        IReadOnlyList<AnimationLibraryDocument> libraries,
        string characterId)
    {
        var clipById = new Dictionary<string, (AnimationLibraryDocument Lib, AnimationLibraryClipDoc Clip)>(StringComparer.Ordinal);
        var clipsByName = new Dictionary<string, List<(AnimationLibraryDocument Lib, AnimationLibraryClipDoc Clip)>>(StringComparer.Ordinal);
        foreach (AnimationLibraryDocument lib in libraries)
        {
            foreach (AnimationLibraryClipDoc clip in lib.Clips)
            {
                if (!string.IsNullOrEmpty(clip.ClipId)) clipById.TryAdd(clip.ClipId, (lib, clip));
                if (!clipsByName.TryGetValue(clip.Name, out var list))
                {
                    list = new List<(AnimationLibraryDocument, AnimationLibraryClipDoc)>();
                    clipsByName[clip.Name] = list;
                }
                list.Add((lib, clip));
            }
        }

        var resolved = new List<StateClipResolution>();
        var blockers = new List<AnimDiagnostic>();

        foreach (AnimStateDoc state in controller.States)
        {
            if (!string.IsNullOrWhiteSpace(state.ClipId))
            {
                if (!clipById.TryGetValue(state.ClipId, out var found))
                {
                    blockers.Add(new AnimDiagnostic(
                        AnimErrorCode.ObjectNotFound,
                        ObjectId: state.Id,
                        Field: "clipId",
                        Actual: state.ClipId,
                        Suggestion: "Remap state.clipId to an existing clip in the character's AnimationLibrary before publishing.",
                        Message: $"State '{state.Name}' references missing ClipId '{state.ClipId}'."));
                    continue;
                }
                if (!IsSkeletonCompatible(controller.SkeletonSignature, found.Clip.SkeletonSignature))
                {
                    blockers.Add(new AnimDiagnostic(
                        AnimErrorCode.ValidationFailed,
                        ObjectId: state.Id,
                        Field: "skeletonSignature",
                        Expected: controller.SkeletonSignature,
                        Actual: found.Clip.SkeletonSignature,
                        Suggestion: "Bind a clip matching the controller's skeletonSignature.",
                        Message: $"State '{state.Name}' clip '{found.Clip.Name}' skeleton '{found.Clip.SkeletonSignature}' does not match controller '{controller.SkeletonSignature}'."));
                    continue;
                }
                resolved.Add(new StateClipResolution(state.Id, state.Name, found.Clip.ClipId, found.Clip.Name, found.Lib.SourceGuid, ResolvedByClipId: true));
                continue;
            }

            if (string.IsNullOrWhiteSpace(state.ClipRef) || !clipsByName.TryGetValue(state.ClipRef, out var matches) || matches.Count == 0)
            {
                blockers.Add(new AnimDiagnostic(
                    AnimErrorCode.ObjectNotFound,
                    ObjectId: state.Id,
                    Field: "clipRef",
                    Actual: state.ClipRef,
                    Suggestion: "Bind state.clipId or fix state.clipRef to match an imported clip.",
                    Message: $"State '{state.Name}' clipRef '{state.ClipRef}' was not found in available libraries."));
                continue;
            }
            if (matches.Count > 1)
            {
                blockers.Add(new AnimDiagnostic(
                    AnimErrorCode.ValidationFailed,
                    ObjectId: state.Id,
                    Field: "clipRef",
                    Actual: state.ClipRef,
                    Suggestion: "Set explicit state.clipId to disambiguate duplicate clip names.",
                    Message: $"State '{state.Name}' clipRef '{state.ClipRef}' matches {matches.Count} clips; explicit ClipId is required."));
                continue;
            }

            var single = matches[0];
            if (!IsSkeletonCompatible(controller.SkeletonSignature, single.Clip.SkeletonSignature))
            {
                blockers.Add(new AnimDiagnostic(
                    AnimErrorCode.ValidationFailed,
                    ObjectId: state.Id,
                    Field: "skeletonSignature",
                    Expected: controller.SkeletonSignature,
                    Actual: single.Clip.SkeletonSignature,
                    Suggestion: "Bind a clip matching the controller's skeletonSignature.",
                    Message: $"State '{state.Name}' clip '{single.Clip.Name}' is incompatible with skeleton '{controller.SkeletonSignature}'."));
                continue;
            }
            resolved.Add(new StateClipResolution(state.Id, state.Name, single.Clip.ClipId, single.Clip.Name, single.Lib.SourceGuid, ResolvedByClipId: false));
        }

        return new CharacterDependencyReport
        {
            CharacterId = characterId,
            SkeletonSignature = controller.SkeletonSignature,
            ResolvedStates = resolved,
            Blockers = blockers,
        };
    }

    public static ReimportDiffReport ComputeReimportDiff(
        AnimationLibraryDocument previous,
        AnimationLibraryDocument incoming)
    {
        return ApplyReimportMapping(previous, incoming, manualClipOverrides: null).Diff;
    }

    // Reconciles persistent ClipIds via sourceKey -> unique name + compatible skeleton -> explicit manual overrides (previousClipId -> incomingSourceKey).
    public static ReimportApplyResult ApplyReimportMapping(
        AnimationLibraryDocument previous,
        AnimationLibraryDocument incoming,
        IReadOnlyDictionary<string, string>? manualClipOverrides = null)
    {
        AnimationLibraryDocument updated = incoming.Clone();
        var entries = new List<ClipReimportDiffEntry>();
        IReadOnlyList<SkeletonRemapDiagnostic> skelDiags = Array.Empty<SkeletonRemapDiagnostic>();
        bool skeletonCompatible = true;
        bool blocksPublish = false;

        if (previous.Skeleton.Bones.Count > 0 && updated.Skeleton.Bones.Count > 0)
        {
            SkeletonRemapResult remap = AnimationLibraryDocument.ComputeSkeletonRemap(updated.Skeleton, previous.Skeleton);
            skeletonCompatible = remap.Compatible;
            skelDiags = remap.Diagnostics;
            if (!remap.Compatible) blocksPublish = true;
        }

        var prevBySourceKey = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var prevByName = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var prevByClipId = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < previous.Clips.Count; ++i)
        {
            AnimationLibraryClipDoc pc = previous.Clips[i];
            if (!prevBySourceKey.TryGetValue(pc.SourceKey, out var skList)) prevBySourceKey[pc.SourceKey] = skList = new();
            skList.Add(i);
            if (!prevByName.TryGetValue(pc.Name, out var nList)) prevByName[pc.Name] = nList = new();
            nList.Add(i);
            prevByClipId[pc.ClipId] = i;
        }

        var incomingNameCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (AnimationLibraryClipDoc ic in updated.Clips)
        {
            incomingNameCounts.TryGetValue(ic.Name, out int c);
            incomingNameCounts[ic.Name] = c + 1;
        }

        bool[] prevMatched = new bool[previous.Clips.Count];
        int[] incomingToPrev = Enumerable.Repeat(-1, updated.Clips.Count).ToArray();
        var usedIds = new HashSet<string>(StringComparer.Ordinal);

        // Pass 0: explicit user/agent manual overrides (previousClipId -> incomingSourceKey).
        if (manualClipOverrides is not null)
        {
            foreach ((string prevClipId, string incomingSourceKey) in manualClipOverrides)
            {
                if (!prevByClipId.TryGetValue(prevClipId, out int p) || prevMatched[p]) continue;
                int incIdx = updated.Clips.FindIndex(c => string.Equals(c.SourceKey, incomingSourceKey, StringComparison.Ordinal));
                if (incIdx < 0 || incomingToPrev[incIdx] >= 0) continue;
                AnimationLibraryClipDoc inc = updated.Clips[incIdx];
                if (!IsSkeletonCompatible(previous.Clips[p].SkeletonSignature, inc.SkeletonSignature))
                {
                    entries.Add(new ClipReimportDiffEntry(ClipReimportStatus.IncompatibleSkeleton, prevClipId, inc.SourceKey, inc.Name,
                        (int)previous.Clips[p].SourceClipIndex, (int)inc.SourceClipIndex, "Manual override target has incompatible skeleton signature."));
                    blocksPublish = true;
                    continue;
                }
                incomingToPrev[incIdx] = p;
                prevMatched[p] = true;
                inc.ClipId = prevClipId;
                usedIds.Add(prevClipId);
                bool moved = previous.Clips[p].SourceClipIndex != inc.SourceClipIndex;
                entries.Add(new ClipReimportDiffEntry(moved ? ClipReimportStatus.Reordered : ClipReimportStatus.Matched,
                    prevClipId, inc.SourceKey, inc.Name, (int)previous.Clips[p].SourceClipIndex, (int)inc.SourceClipIndex,
                    "Mapped via explicit manual override."));
            }
        }

        // Pass 1: exact unique sourceKey match.
        for (int i = 0; i < updated.Clips.Count; ++i)
        {
            if (incomingToPrev[i] >= 0) continue;
            AnimationLibraryClipDoc inc = updated.Clips[i];
            if (prevBySourceKey.TryGetValue(inc.SourceKey, out var list) && list.Count == 1 && !prevMatched[list[0]])
            {
                int p = list[0];
                if (!IsSkeletonCompatible(previous.Clips[p].SkeletonSignature, inc.SkeletonSignature))
                {
                    entries.Add(new ClipReimportDiffEntry(ClipReimportStatus.IncompatibleSkeleton, previous.Clips[p].ClipId, inc.SourceKey, inc.Name,
                        (int)previous.Clips[p].SourceClipIndex, (int)inc.SourceClipIndex, "Skeleton signature changed across reimport."));
                    blocksPublish = true;
                    prevMatched[p] = true;
                    continue;
                }
                incomingToPrev[i] = p;
                prevMatched[p] = true;
                inc.ClipId = previous.Clips[p].ClipId;
                usedIds.Add(inc.ClipId);
                bool moved = previous.Clips[p].SourceClipIndex != inc.SourceClipIndex;
                entries.Add(new ClipReimportDiffEntry(moved ? ClipReimportStatus.Reordered : ClipReimportStatus.Matched,
                    inc.ClipId, inc.SourceKey, inc.Name, (int)previous.Clips[p].SourceClipIndex, (int)inc.SourceClipIndex,
                    moved ? "Clip order changed; persistent ClipId preserved." : "Matched by sourceKey."));
            }
        }

        // Pass 2: unique name + compatible skeletonSignature (never array index).
        for (int i = 0; i < updated.Clips.Count; ++i)
        {
            if (incomingToPrev[i] >= 0) continue;
            AnimationLibraryClipDoc inc = updated.Clips[i];
            if (prevByName.TryGetValue(inc.Name, out var list))
            {
                List<int> candidates = list.Where(p => !prevMatched[p]).ToList();
                if (candidates.Count == 1 && incomingNameCounts[inc.Name] == 1)
                {
                    int p = candidates[0];
                    if (!IsSkeletonCompatible(previous.Clips[p].SkeletonSignature, inc.SkeletonSignature))
                    {
                        entries.Add(new ClipReimportDiffEntry(ClipReimportStatus.IncompatibleSkeleton, previous.Clips[p].ClipId, inc.SourceKey, inc.Name,
                            (int)previous.Clips[p].SourceClipIndex, (int)inc.SourceClipIndex, "Skeleton signature incompatible for name match."));
                        blocksPublish = true;
                        prevMatched[p] = true;
                        continue;
                    }
                    incomingToPrev[i] = p;
                    prevMatched[p] = true;
                    inc.ClipId = previous.Clips[p].ClipId;
                    usedIds.Add(inc.ClipId);
                    bool moved = previous.Clips[p].SourceClipIndex != inc.SourceClipIndex;
                    entries.Add(new ClipReimportDiffEntry(moved ? ClipReimportStatus.Reordered : ClipReimportStatus.Matched,
                        inc.ClipId, inc.SourceKey, inc.Name, (int)previous.Clips[p].SourceClipIndex, (int)inc.SourceClipIndex,
                        "Matched by unique name + compatible skeleton."));
                    continue;
                }
                if (candidates.Count > 1 || (candidates.Count == 1 && incomingNameCounts[inc.Name] > 1))
                {
                    entries.Add(new ClipReimportDiffEntry(ClipReimportStatus.Ambiguous, string.Empty, inc.SourceKey, inc.Name,
                        -1, (int)inc.SourceClipIndex, "Duplicate clip name requires explicit mapping; array order is never guessed."));
                    blocksPublish = true;
                    continue;
                }
            }

            if (string.IsNullOrEmpty(inc.ClipId) || usedIds.Contains(inc.ClipId))
            {
                for (int suffix = 0; ; ++suffix)
                {
                    string key = suffix == 0 ? inc.SourceKey : $"{inc.SourceKey}#{suffix}";
                    string candidate = AnimationLibraryDocument.MintPersistentClipId(updated.SourceGuid, key);
                    if (!usedIds.Contains(candidate))
                    {
                        inc.ClipId = candidate;
                        break;
                    }
                }
            }
            usedIds.Add(inc.ClipId);
            entries.Add(new ClipReimportDiffEntry(ClipReimportStatus.Added, inc.ClipId, inc.SourceKey, inc.Name, -1, (int)inc.SourceClipIndex, "New clip added."));
        }

        for (int p = 0; p < previous.Clips.Count; ++p)
        {
            if (!prevMatched[p])
            {
                entries.Add(new ClipReimportDiffEntry(ClipReimportStatus.Missing, previous.Clips[p].ClipId, previous.Clips[p].SourceKey,
                    previous.Clips[p].Name, (int)previous.Clips[p].SourceClipIndex, -1, "Previously imported clip missing from incoming source."));
                blocksPublish = true;
            }
        }

        return new ReimportApplyResult
        {
            UpdatedLibrary = updated,
            Diff = new ReimportDiffReport
            {
                SkeletonCompatible = skeletonCompatible,
                BlocksPublish = blocksPublish,
                Entries = entries,
                SkeletonDiagnostics = skelDiags,
            },
        };
    }

    private static bool IsSkeletonCompatible(string expectedSig, string actualSig) =>
        string.IsNullOrEmpty(expectedSig) || string.IsNullOrEmpty(actualSig) ||
        string.Equals(expectedSig, actualSig, StringComparison.Ordinal);
}
