using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Atlantis.Animation.Authoring;
using Atlantis.Engine;
using Atlantis.Gameplay;

namespace Atlantis.Animation.Cli;

// Standalone runtime package replayer using Atlantis.Engine without making Engine depend on Authoring (B01 / Spec 0305).
internal sealed class EnginePackageReplayRunner : IAnimPackageReplayRunner
{
    private static readonly AssetGuid ReplayScene = AssetGuid.Parse("28500000-0000-4000-8000-000000000099");
    private static readonly EntityGuid FallbackEntity = EntityGuid.Parse("28500000-0000-4000-8000-000000000001");

    public AnimPackageReplayResult Replay(
        string packageDirectory,
        string characterId,
        string entityGuid,
        string controllerId,
        string? overrideMapId,
        bool hasBinding,
        AnimationInputScript script,
        IReadOnlyList<AnimationLibraryDocument> libraries) =>
        Replay(packageDirectory, characterId, entityGuid, controllerId, overrideMapId, hasBinding, script, libraries, allowSyntheticFallback: true);

    public AnimPackageReplayResult Replay(
        string packageDirectory,
        string characterId,
        string entityGuid,
        string controllerId,
        string? overrideMapId,
        bool hasBinding,
        AnimationInputScript script,
        IReadOnlyList<AnimationLibraryDocument> libraries,
        bool allowSyntheticFallback)
    {
        try
        {
            LoadedAnimationPackageBinding? loadedBinding = null;
            AnimationGraph graph;
            EntityGuid targetEntity;
            string skeletonSig = string.Empty;

            if (hasBinding)
            {
                string lookup = !string.IsNullOrWhiteSpace(characterId) ? characterId : entityGuid;
                loadedBinding = AnimationGraphLoader.LoadPackageBinding(packageDirectory, lookup);
                graph = loadedBinding.Graph;
                targetEntity = loadedBinding.EntityGuid;
                skeletonSig = loadedBinding.SkeletonSignature;
            }
            else
            {
                graph = AnimationGraphLoader.LoadPackageController(packageDirectory, controllerId, overrideMapId);
                targetEntity = !string.IsNullOrWhiteSpace(entityGuid) && EntityGuid.TryParse(entityGuid, out EntityGuid parsed)
                    ? parsed : FallbackEntity;
            }

            var anims = new HeadlessAnimationView();
            if (!SeedClipsAndSkeleton(anims, targetEntity, graph, script, libraries, skeletonSig,
                    allowSyntheticFallback, out bool syntheticFallbackUsed, out string? seedError))
            {
                return new AnimPackageReplayResult { ErrorMessage = seedError ?? "Missing animation clip library entries.", SyntheticFallbackUsed = syntheticFallbackUsed };
            }

            return ExecuteGraphReplay(graph, loadedBinding, targetEntity, anims, script, syntheticFallbackUsed);
        }
        catch (Exception ex)
        {
            return new AnimPackageReplayResult { ErrorMessage = ex.Message };
        }
    }

    // Verifies a standalone published anim_package directory with zero access to source project files (Spec 0305 R2 / ADR 0339 D2).
    public AnimVerificationReport ReplayIsolatedPackage(
        string packageDirectory,
        AnimationInputScript? script = null,
        string? expectedFinalState = null)
    {
        string fullDir = Path.GetFullPath(packageDirectory);
        string manifestPath = Path.Combine(fullDir, "anim_package.manifest.json");
        string depsPath = Path.Combine(fullDir, AnimDependencyManifest.DefaultFileName);
        script ??= CreateDefaultReleaseScript();

        var topDiags = new List<AnimDiagnostic>();
        var topJumps = new List<AnimReportJumpTarget>();
        var chars = new List<AnimBatchCharacterVerification>();
        var recorded = new List<AnimVerificationPlaytestTick>();
        string depDigest = string.Empty;

        var scriptErrors = script.Validate();
        topDiags.AddRange(scriptErrors);

        if (!File.Exists(manifestPath))
        {
            var d = new AnimDiagnostic(AnimErrorCode.DocumentNotFound, fullDir, "manifestPath",
                Suggestion: "Build the animation package before running isolated release verification.",
                Message: $"Standalone animation package manifest not found: '{manifestPath}'.");
            topDiags.Add(d);
            topJumps.Add(new AnimReportJumpTarget(string.Empty, fullDir, Reason: d.Message));
            return BuildIsolatedReport(false, fullDir, manifestPath, depDigest, script, chars, topDiags, topJumps, recorded);
        }

        AnimationPackageManifest manifest;
        try
        {
            manifest = AnimationPackageManifest.Deserialize(File.ReadAllText(manifestPath, Encoding.UTF8));
        }
        catch (Exception ex)
        {
            var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, manifestPath, "manifest",
                Message: $"Failed to deserialize anim_package.manifest.json: {ex.Message}");
            topDiags.Add(d);
            topJumps.Add(new AnimReportJumpTarget(string.Empty, manifestPath, Reason: d.Message));
            return BuildIsolatedReport(false, fullDir, manifestPath, depDigest, script, chars, topDiags, topJumps, recorded);
        }

        AnimDependencyManifest? deps = null;
        if (!File.Exists(depsPath))
        {
            var d = new AnimDiagnostic(AnimErrorCode.DocumentNotFound, fullDir, "dependenciesManifest",
                Suggestion: "Re-package using Atlantis.Animation.Cli package so anim_dependencies.json is emitted.",
                Message: $"Standalone dependency manifest '{AnimDependencyManifest.DefaultFileName}' not found in '{fullDir}'.");
            topDiags.Add(d);
            topJumps.Add(new AnimReportJumpTarget(string.Empty, fullDir, Reason: d.Message));
        }
        else
        {
            try
            {
                deps = AnimDependencyManifest.Deserialize(File.ReadAllText(depsPath, Encoding.UTF8));
                depDigest = deps.DependencyDigest;
                string recomputed = deps.ComputeDigest();
                if (!string.Equals(recomputed, deps.DependencyDigest, StringComparison.Ordinal))
                {
                    var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, depsPath, "dependencyDigest",
                        Expected: recomputed, Actual: deps.DependencyDigest,
                        Suggestion: "Re-package animation assets; anim_dependencies.json digest does not match its entries.",
                        Message: $"Dependency manifest digest mismatch in '{depsPath}'.");
                    topDiags.Add(d);
                    topJumps.Add(new AnimReportJumpTarget(string.Empty, depsPath, Reason: d.Message));
                }
            }
            catch (Exception ex)
            {
                var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, depsPath, "dependenciesManifest",
                    Message: $"Failed to deserialize {AnimDependencyManifest.DefaultFileName}: {ex.Message}");
                topDiags.Add(d);
                topJumps.Add(new AnimReportJumpTarget(string.Empty, depsPath, Reason: d.Message));
            }
        }

        // Verify every packaged controller artifact exists and loads via pure Atlantis.Engine.AnimationGraphLoader.
        var semanticHashByKey = new Dictionary<(string Cid, string Ov), string>();
        foreach (PackagedControllerEntry ce in manifest.Controllers)
        {
            semanticHashByKey[(ce.ControllerId, ce.OverrideId)] = ce.SemanticHash;
            try
            {
                _ = AnimationGraphLoader.LoadPackageController(fullDir, ce.ControllerId, ce.OverrideId);
            }
            catch (Exception ex)
            {
                var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, ce.ControllerId, "artifactRelativePath",
                    Actual: ce.ArtifactRelativePath,
                    Suggestion: "Ensure all compiled controller JSON files are copied intact into the isolated package.",
                    Message: $"Failed to load compiled controller '{ce.ControllerId}': {ex.Message}");
                topDiags.Add(d);
                topJumps.Add(new AnimReportJumpTarget(ce.ControllerId, ce.ControllerId, Reason: d.Message));
            }
        }

        if (manifest.Bindings.Count == 0 && manifest.Controllers.Count == 0)
        {
            var d = new AnimDiagnostic(AnimErrorCode.DocumentNotFound, fullDir, "characters",
                Expected: ">= 1", Actual: "0",
                Message: $"Animation package '{fullDir}' contains zero controllers or bindings.");
            topDiags.Add(d);
            topJumps.Add(new AnimReportJumpTarget(string.Empty, fullDir, Reason: d.Message));
            return BuildIsolatedReport(false, fullDir, manifestPath, depDigest, script, chars, topDiags, topJumps, recorded);
        }

        // Build synthetic-free library view from anim_dependencies.json clip entries alone.
        var packagedClips = deps?.RequiredClips ?? new List<AnimDependencyClipEntry>();
        var items = new List<(string CharId, string EntityGuid, string ControllerId, string? OverrideId, bool HasBinding)>();
        if (manifest.Bindings.Count > 0)
        {
            foreach (PackagedBindingEntry b in manifest.Bindings)
                items.Add((b.BindingId, b.EntityGuid, b.ControllerId, b.OverrideMapId, true));
        }
        else
        {
            foreach (PackagedControllerEntry c in manifest.Controllers)
                items.Add((c.ControllerId, string.Empty, c.ControllerId, string.IsNullOrEmpty(c.OverrideId) ? null : c.OverrideId, false));
        }

        foreach (var item in items)
        {
            var diags = new List<AnimDiagnostic>();
            var jumps = new List<AnimReportJumpTarget>();
            semanticHashByKey.TryGetValue((item.ControllerId, item.OverrideId ?? string.Empty), out string? semHash);
            semHash ??= string.Empty;

            if (scriptErrors.Count > 0)
            {
                chars.Add(new AnimBatchCharacterVerification(item.CharId, item.EntityGuid, item.ControllerId, item.OverrideId,
                    false, 0, string.Empty, 0, null, 0, 0, diags, jumps,
                    ControllerSemanticHash: semHash, DependencyDigest: depDigest));
                continue;
            }

            try
            {
                LoadedAnimationPackageBinding? loadedBinding = null;
                AnimationGraph graph;
                EntityGuid targetEntity;
                if (item.HasBinding)
                {
                    loadedBinding = AnimationGraphLoader.LoadPackageBinding(fullDir, !string.IsNullOrWhiteSpace(item.CharId) ? item.CharId : item.EntityGuid);
                    graph = loadedBinding.Graph;
                    targetEntity = loadedBinding.EntityGuid;
                }
                else
                {
                    graph = AnimationGraphLoader.LoadPackageController(fullDir, item.ControllerId, item.OverrideId);
                    targetEntity = FallbackEntity;
                }

                var anims = new HeadlessAnimationView();
                bool seeded = SeedClipsFromDependencyManifest(anims, targetEntity, graph, script, packagedClips, out bool synthUsed, out string? seedErr);
                if (!seeded)
                {
                    var d = new AnimDiagnostic(AnimErrorCode.ObjectNotFound, item.CharId, "requiredClips",
                        Suggestion: "Rebuild the animation package from valid *.animlib.json libraries so anim_dependencies.json lists all required clips.",
                        Message: seedErr ?? $"Missing required clips in anim_dependencies.json for '{item.CharId}'.");
                    diags.Add(d);
                    jumps.Add(new AnimReportJumpTarget(item.ControllerId, item.CharId, EntityGuid: item.EntityGuid, Reason: d.Message));
                    chars.Add(new AnimBatchCharacterVerification(item.CharId, item.EntityGuid, item.ControllerId, item.OverrideId,
                        false, 0, string.Empty, 0, null, 0, 0, diags, jumps,
                        ControllerSemanticHash: semHash, DependencyDigest: depDigest, SyntheticClipFallbackUsed: synthUsed));
                    topDiags.AddRange(diags);
                    topJumps.AddRange(jumps);
                    continue;
                }

                AnimPackageReplayResult replay = ExecuteGraphReplay(graph, loadedBinding, targetEntity, anims, script, synthUsed);
                if (!replay.Ok)
                {
                    var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, item.CharId, "isolatedReplay",
                        Message: $"Isolated package replay failed for '{item.CharId}': {replay.ErrorMessage}");
                    diags.Add(d);
                    jumps.Add(new AnimReportJumpTarget(item.ControllerId, item.CharId, EntityGuid: item.EntityGuid, Reason: d.Message));
                }

                int dupEvents = 0;
                foreach (AnimPackageReplayTick rt in replay.Ticks)
                {
                    if (rt.FiredEventIds.Count > 1)
                    {
                        var seen = new HashSet<int>();
                        foreach (int eid in rt.FiredEventIds)
                        {
                            if (!seen.Add(eid))
                            {
                                dupEvents++;
                                var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, item.CharId, "events",
                                    Tick: rt.Tick, Message: $"Duplicate eventId {eid} emitted on tick {rt.Tick} during isolated replay.");
                                diags.Add(d);
                                jumps.Add(new AnimReportJumpTarget(item.ControllerId, item.CharId, rt.Tick, EntityGuid: item.EntityGuid, Reason: d.Message));
                            }
                        }
                    }
                    recorded.Add(new AnimVerificationPlaytestTick(
                        rt.Tick, string.IsNullOrEmpty(item.EntityGuid) ? item.CharId : item.EntityGuid,
                        rt.ActiveStateName, rt.ActiveStateName, rt.NormalizedTime, null,
                        rt.OverlayWeight, rt.OverlayLastReason, rt.FiredEventIds.Count, Array.Empty<AnimSimEdgeEval>()));
                }

                string finalState = replay.Ticks.Count > 0 ? replay.Ticks[^1].ActiveStateName : string.Empty;
                if (!string.IsNullOrWhiteSpace(expectedFinalState) &&
                    !string.Equals(finalState, expectedFinalState, StringComparison.Ordinal))
                {
                    ulong lastTick = replay.Ticks.Count > 0 ? replay.Ticks[^1].Tick : 0UL;
                    var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, item.CharId, "finalState",
                        Tick: lastTick, Expected: expectedFinalState, Actual: finalState,
                        Message: $"Expected isolated replay final state '{expectedFinalState}', got '{finalState}'.");
                    diags.Add(d);
                    jumps.Add(new AnimReportJumpTarget(item.ControllerId, item.CharId, lastTick, EntityGuid: item.EntityGuid, Reason: d.Message));
                }

                bool charOk = diags.Count == 0 && replay.Ok && topDiags.Count == 0;
                chars.Add(new AnimBatchCharacterVerification(
                    item.CharId, item.EntityGuid, item.ControllerId, item.OverrideId,
                    diags.Count == 0 && replay.Ok, replay.Ticks.Count, finalState, dupEvents, null, 0, 0,
                    diags, jumps, AnimPoseAuditStatus.NotMeasured, null, null, replay.Ok,
                    semHash, null, depDigest, synthUsed,
                    charOk ? AnimVerificationTier.IsolatedPublish : AnimVerificationTier.LogicSimulation));
                topDiags.AddRange(diags);
                topJumps.AddRange(jumps);
            }
            catch (Exception ex)
            {
                var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, item.CharId, "isolatedReplay",
                    Message: $"Isolated package replay threw for '{item.CharId}': {ex.Message}");
                diags.Add(d);
                jumps.Add(new AnimReportJumpTarget(item.ControllerId, item.CharId, EntityGuid: item.EntityGuid, Reason: d.Message));
                chars.Add(new AnimBatchCharacterVerification(item.CharId, item.EntityGuid, item.ControllerId, item.OverrideId,
                    false, 0, string.Empty, 0, null, 0, 0, diags, jumps,
                    ControllerSemanticHash: semHash, DependencyDigest: depDigest));
                topDiags.AddRange(diags);
                topJumps.AddRange(jumps);
            }
        }

        bool allOk = topDiags.Count == 0 && chars.Count > 0 && chars.All(static c => c.Ok);
        return BuildIsolatedReport(allOk, fullDir, manifestPath, depDigest, script, chars, topDiags, topJumps, recorded);
    }

    public static AnimationInputScript CreateDefaultReleaseScript(ulong tickCount = 30UL) => new()
    {
        ScriptId = "release-default-smoke",
        FixedDeltaSeconds = 1.0f / 60.0f,
        TickCount = tickCount,
    };

    private static AnimVerificationReport BuildIsolatedReport(
        bool ok,
        string fullDir,
        string manifestPath,
        string depDigest,
        AnimationInputScript script,
        List<AnimBatchCharacterVerification> chars,
        List<AnimDiagnostic> diags,
        List<AnimReportJumpTarget> jumps,
        List<AnimVerificationPlaytestTick> recorded) => new()
        {
            Ok = ok,
            RequestedTier = AnimVerificationTier.IsolatedPublish,
            AchievedTier = ok ? AnimVerificationTier.IsolatedPublish : AnimVerificationTier.LogicSimulation,
            ReleaseCheckPassed = ok,
            ScriptId = script.ScriptId,
            ScriptSchemaVersion = script.SchemaVersion,
            FixedDeltaSeconds = script.FixedDeltaSeconds,
            DependencyDigest = depDigest,
            PackageDirectory = fullDir,
            ManifestPath = File.Exists(manifestPath) ? manifestPath : string.Empty,
            Characters = chars,
            Diagnostics = diags,
            JumpTargets = jumps,
            RecordedTicks = recorded,
        };

    private static AnimPackageReplayResult ExecuteGraphReplay(
        AnimationGraph graph,
        LoadedAnimationPackageBinding? loadedBinding,
        EntityGuid targetEntity,
        HeadlessAnimationView anims,
        AnimationInputScript script,
        bool syntheticFallbackUsed)
    {
        var world = new HeadlessWorldView();
        world.SeedEntity(targetEntity, TransformData.Identity, active: true);

        var host = new AnimatorHost();
        var tickEndedReasons = new List<string>();
        host.OnOverlayEnded += e =>
        {
            if (e.Entity == targetEntity) tickEndedReasons.Add(e.Reason.ToString());
        };

        var ticks = new List<AnimPackageReplayTick>((int)Math.Min(script.TickCount, 100_000UL));
        int evIdx = 0;
        string? actionError = null;

        var mod = new ReplayModule(
            onStart: _ =>
            {
                if (loadedBinding is not null)
                    loadedBinding.AttachAndApplyDefaults(host, targetEntity);
                else
                    host.Attach(targetEntity, graph);

                foreach ((string k, bool v) in script.InitialBools)
                    if (graph.TryGetParameter(k, out AnimationParamId pid) && pid.Kind == AnimationParamKind.Bool)
                        host.SetBool(targetEntity, pid, v);
                foreach ((string k, int v) in script.InitialInts)
                    if (graph.TryGetParameter(k, out AnimationParamId pid) && pid.Kind == AnimationParamKind.Int)
                        host.SetInt(targetEntity, pid, v);
                foreach ((string k, float v) in script.InitialFloats)
                    if (graph.TryGetParameter(k, out AnimationParamId pid) && pid.Kind == AnimationParamKind.Float)
                        host.SetFloat(targetEntity, pid, v);
            },
            onFixed: (ctx, dt) =>
            {
                if (actionError is not null) return;
                ulong tick = ctx.TickCount;
                tickEndedReasons.Clear();

                while (evIdx < script.Events.Count && script.Events[evIdx].Tick == tick)
                {
                    AnimInputEvent ev = script.Events[evIdx++];
                    if (!TryApplyInputEvent(host, graph, targetEntity, ev, out string? err))
                    {
                        actionError = err;
                        return;
                    }
                }

                host.Step(ctx, dt);

                var firedIds = new List<int>();
                foreach (AnimationEvent ae in ctx.Events.Read<AnimationEvent>())
                    if (ae.Entity == targetEntity) firedIds.Add(ae.EventId);

                string stateName = string.Empty;
                float normTime = 0.0f;
                if (host.TryGetState(targetEntity, out AnimatorSnapshot snap) &&
                    snap.StateIndex >= 0 && snap.StateIndex < graph.States.Count)
                {
                    stateName = graph.States[snap.StateIndex].Name;
                    normTime = snap.NormalizedTime;
                }

                host.TryGetOverlayStatus(targetEntity, out AnimationOverlayStatus ov);
                ticks.Add(new AnimPackageReplayTick(
                    tick,
                    stateName,
                    normTime,
                    firedIds,
                    ov.Active,
                    ov.Weight,
                    ov.LastCompletionReason.ToString(),
                    tickEndedReasons.Count > 0 ? tickEndedReasons.ToArray() : null));
            });

        ReplayRunner.RunHeadless(
            mod,
            world,
            new InputReplay(ReplayScene, script.FixedDeltaSeconds, script.TickCount, Array.Empty<InputReplayEvent>()),
            animations: anims);

        if (actionError is not null)
            return new AnimPackageReplayResult { ErrorMessage = actionError, SyntheticFallbackUsed = syntheticFallbackUsed };
        return new AnimPackageReplayResult { Ticks = ticks, SyntheticFallbackUsed = syntheticFallbackUsed };
    }

    private static bool SeedClipsAndSkeleton(
        HeadlessAnimationView anims,
        EntityGuid entity,
        AnimationGraph graph,
        AnimationInputScript script,
        IReadOnlyList<AnimationLibraryDocument> libraries,
        string skeletonSig,
        bool allowSyntheticFallback,
        out bool syntheticFallbackUsed,
        out string? error)
    {
        syntheticFallbackUsed = false;
        error = null;

        SkeletonDescriptorDoc? skeleton = null;
        if (!string.IsNullOrEmpty(skeletonSig))
        {
            foreach (AnimationLibraryDocument lib in libraries)
            {
                if (lib.Skeleton.Bones.Count > 0 && string.Equals(lib.Skeleton.Signature, skeletonSig, StringComparison.Ordinal))
                {
                    skeleton = lib.Skeleton;
                    break;
                }
            }
        }
        if (skeleton is null)
        {
            foreach (AnimationLibraryDocument lib in libraries)
            {
                if (lib.Skeleton.Bones.Count > 0)
                {
                    skeleton = lib.Skeleton;
                    break;
                }
            }
        }

        uint jointCount = 0u;
        if (skeleton is { Bones.Count: > 0 })
        {
            jointCount = (uint)skeleton.Bones.Count;
            var joints = new AnimationJointInfo[skeleton.Bones.Count];
            for (int i = 0; i < skeleton.Bones.Count; ++i)
                joints[i] = new AnimationJointInfo(skeleton.Bones[i].Name, skeleton.Bones[i].ParentIndex);
            anims.RegisterJoints(entity, joints);
        }

        var registeredIds = new HashSet<string>(StringComparer.Ordinal);
        var registeredClipIdsOnly = new HashSet<string>(StringComparer.Ordinal);
        var registeredNames = new HashSet<string>(StringComparer.Ordinal);
        void RegisterLibClips(AnimationLibraryDocument lib)
        {
            foreach (AnimationLibraryClipDoc c in lib.Clips)
            {
                string idKey = AnimationProjectIndex.ClipIdentityKey(lib.SourceGuid, c.ClipId);
                bool added = !string.IsNullOrEmpty(idKey)
                    ? registeredIds.Add(idKey)
                    : (!string.IsNullOrEmpty(c.Name) && registeredNames.Add(c.Name));
                if (!added || string.IsNullOrEmpty(c.Name)) continue;
                if (!string.IsNullOrEmpty(c.ClipId)) registeredClipIdsOnly.Add(c.ClipId);
                registeredNames.Add(c.Name);
                anims.RegisterClip(entity, new AnimationClipInfo(
                    c.Name,
                    c.DurationSeconds > 0f ? c.DurationSeconds : 1.0f,
                    !string.Equals(c.TargetKind, "rigid", StringComparison.OrdinalIgnoreCase),
                    jointCount,
                    c.ClipId,
                    lib.SourceGuid));
            }
        }
        if (!string.IsNullOrEmpty(skeletonSig))
        {
            foreach (AnimationLibraryDocument lib in libraries)
                if (string.Equals(lib.Skeleton.Signature, skeletonSig, StringComparison.Ordinal))
                    RegisterLibClips(lib);
        }
        foreach (AnimationLibraryDocument lib in libraries) RegisterLibClips(lib);

        return EnsureRequiredClipsOrFallback(
            anims, entity, graph, script, jointCount,
            registeredIds, registeredClipIdsOnly, registeredNames,
            allowSyntheticFallback, out syntheticFallbackUsed, out error);
    }

    private static bool SeedClipsFromDependencyManifest(
        HeadlessAnimationView anims,
        EntityGuid entity,
        AnimationGraph graph,
        AnimationInputScript script,
        IReadOnlyList<AnimDependencyClipEntry> requiredClips,
        out bool syntheticFallbackUsed,
        out string? error)
    {
        var registeredIds = new HashSet<string>(StringComparer.Ordinal);
        var registeredClipIdsOnly = new HashSet<string>(StringComparer.Ordinal);
        var registeredNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (AnimDependencyClipEntry c in requiredClips)
        {
            string idKey = AnimationProjectIndex.ClipIdentityKey(c.SourceGuid, c.ClipId);
            bool added = !string.IsNullOrEmpty(idKey)
                ? registeredIds.Add(idKey)
                : (!string.IsNullOrEmpty(c.ClipName) && registeredNames.Add(c.ClipName));
            if (!added || string.IsNullOrEmpty(c.ClipName)) continue;
            if (!string.IsNullOrEmpty(c.ClipId)) registeredClipIdsOnly.Add(c.ClipId);
            registeredNames.Add(c.ClipName);
            anims.RegisterClip(entity, new AnimationClipInfo(
                c.ClipName,
                c.DurationSeconds > 0f ? c.DurationSeconds : 1.0f,
                !string.Equals(c.TargetKind, "rigid", StringComparison.OrdinalIgnoreCase),
                0u,
                c.ClipId,
                c.SourceGuid));
        }
        return EnsureRequiredClipsOrFallback(
            anims, entity, graph, script, 0u,
            registeredIds, registeredClipIdsOnly, registeredNames,
            allowSyntheticFallback: false, out syntheticFallbackUsed, out error);
    }

    private static bool EnsureRequiredClipsOrFallback(
        HeadlessAnimationView anims,
        EntityGuid entity,
        AnimationGraph graph,
        AnimationInputScript script,
        uint jointCount,
        HashSet<string> registeredIds,
        HashSet<string> registeredClipIdsOnly,
        HashSet<string> registeredNames,
        bool allowSyntheticFallback,
        out bool syntheticFallbackUsed,
        out string? error)
    {
        bool synthUsed = false;
        string? errMsg = null;

        bool IsRegistered(string sourceGuid, string clipId, string clipName)
        {
            if (!string.IsNullOrEmpty(sourceGuid) && !string.IsNullOrEmpty(clipId) &&
                registeredIds.Contains(AnimationProjectIndex.ClipIdentityKey(sourceGuid, clipId)))
                return true;
            if (!string.IsNullOrEmpty(clipId) && registeredClipIdsOnly.Contains(clipId))
                return true;
            return !string.IsNullOrEmpty(clipName) && registeredNames.Contains(clipName);
        }

        bool EnsureClip(string sourceGuid, string clipId, string clipName, string context)
        {
            if (string.IsNullOrEmpty(clipName) && string.IsNullOrEmpty(clipId)) return true;
            if (IsRegistered(sourceGuid, clipId, clipName)) return true;
            if (!allowSyntheticFallback)
            {
                string label = string.IsNullOrEmpty(clipId) ? clipName : $"{clipName} ({clipId})";
                errMsg = $"Missing library clip '{label}' for {context}; synthetic 1.0s clip fallback is forbidden at this verification tier.";
                return false;
            }
            string name = string.IsNullOrEmpty(clipName) ? clipId : clipName;
            string idKey = AnimationProjectIndex.ClipIdentityKey(sourceGuid, clipId);
            if (!string.IsNullOrEmpty(idKey)) registeredIds.Add(idKey);
            if (!string.IsNullOrEmpty(clipId)) registeredClipIdsOnly.Add(clipId);
            registeredNames.Add(name);
            anims.RegisterClip(entity, new AnimationClipInfo(name, 1.0f, true, jointCount, clipId, sourceGuid));
            synthUsed = true;
            return true;
        }

        bool ok = true;
        foreach (AnimationStateDef st in graph.States)
        {
            if (st.MotionKind == AnimationMotionKind.Blend1D && st.Blend1D is not null)
            {
                foreach (AnimationBlend1DChild ch in st.Blend1D.Children)
                {
                    if (!EnsureClip(ch.SourceGuid, ch.ClipId, ch.ClipName, $"Blend1D state '{st.Name}'"))
                    {
                        ok = false;
                        break;
                    }
                }
                if (!ok) break;
            }
            else if (!EnsureClip(st.SourceGuid, st.ClipId, st.ClipName, $"state '{st.Name}'"))
            {
                ok = false;
                break;
            }
        }
        if (ok)
        {
            foreach (AnimInputEvent ev in script.Events)
            {
                if (ev.Action == AnimInputActionKind.PlaySlot && !string.IsNullOrEmpty(ev.TargetName) &&
                    !EnsureClip(string.Empty, string.Empty, ev.TargetName, $"PlaySlot at tick {ev.Tick}"))
                {
                    ok = false;
                    break;
                }
            }
        }
        syntheticFallbackUsed = synthUsed;
        error = errMsg;
        return ok;
    }

    private static bool TryApplyInputEvent(AnimatorHost host, AnimationGraph graph, EntityGuid entity, AnimInputEvent ev, out string? error)
    {
        error = null;
        switch (ev.Action)
        {
            case AnimInputActionKind.SetBool:
                if (graph.TryGetParameter(ev.TargetName, out AnimationParamId pb) && pb.Kind == AnimationParamKind.Bool)
                    host.SetBool(entity, pb, ev.BoolValue);
                return true;
            case AnimInputActionKind.SetInt:
                if (graph.TryGetParameter(ev.TargetName, out AnimationParamId pi) && pi.Kind == AnimationParamKind.Int)
                    host.SetInt(entity, pi, ev.IntValue);
                return true;
            case AnimInputActionKind.SetFloat:
                if (graph.TryGetParameter(ev.TargetName, out AnimationParamId pf) && pf.Kind == AnimationParamKind.Float)
                    host.SetFloat(entity, pf, ev.FloatValue);
                return true;
            case AnimInputActionKind.SetTrigger:
                if (graph.TryGetParameter(ev.TargetName, out AnimationParamId pt) && pt.Kind == AnimationParamKind.Trigger)
                    host.SetTrigger(entity, pt);
                return true;
            case AnimInputActionKind.ResetTrigger:
                if (graph.TryGetParameter(ev.TargetName, out AnimationParamId pr) && pr.Kind == AnimationParamKind.Trigger)
                    host.ResetTrigger(entity, pr);
                return true;
            case AnimInputActionKind.ForceState:
                if (graph.TryGetState(ev.TargetName, out AnimationStateId sid))
                    host.ForceState(entity, sid);
                return true;
            case AnimInputActionKind.PlaySlot:
                host.TryPlayOverlaySlot(entity, new AnimationOverlayPlayRequest(
                    ev.TargetName, ev.BlendInSeconds, ev.BlendOutSeconds, ev.Priority, MaskName: ev.MaskName), out _, out _);
                return true;
            case AnimInputActionKind.CancelSlot:
                host.CancelOverlaySlot(entity, ev.BlendOutSeconds >= 0.0f ? ev.BlendOutSeconds : 0.0f);
                return true;
            case AnimInputActionKind.SetActive:
            default:
                error = $"script.action: Unsupported input script action '{ev.Action}' at tick {ev.Tick} in package replay.";
                return false;
        }
    }

    private sealed class ReplayModule : IGameModule
    {
        private readonly Action<IGameContext> _onStart;
        private readonly Action<IGameContext, float> _onFixed;

        public ReplayModule(Action<IGameContext> onStart, Action<IGameContext, float> onFixed)
        {
            _onStart = onStart;
            _onFixed = onFixed;
        }

        public void OnStart(IGameContext context) => _onStart(context);
        public void OnFixedTick(IGameContext context, float fixedDeltaTime) => _onFixed(context, fixedDeltaTime);
        public void OnUpdate(IGameContext context, float deltaTime) { }
        public void OnShutdown(IGameContext context) { }
    }
}
