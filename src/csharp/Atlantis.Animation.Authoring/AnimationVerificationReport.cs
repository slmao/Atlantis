using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Atlantis.Animation.Authoring;

// Spec 0305 R1 / ADR 0339 D1: explicit four-tier animation verification evidence model.
public enum AnimVerificationTier
{
    LogicSimulation = 0,
    PackageReplay = 1,
    AssetPose = 2,
    IsolatedPublish = 3,
}

public sealed record AnimVerificationDivergence(
    ulong Tick,
    string CharacterId,
    string EntityGuid,
    string Field,
    string Expected,
    string Actual,
    string Message);

// Spec 0285 A6 R2 / ADR 0322: shared report-to-Editor jump coordinate across CLI, MCP, and Editor.
public sealed record AnimReportJumpTarget(
    string DocumentId,
    string ObjectId,
    ulong? Tick = null,
    string? TransitionId = null,
    string? EntityGuid = null,
    string Reason = "");

public sealed record AnimPackageReplayTick(
    ulong Tick,
    string ActiveStateName,
    float NormalizedTime,
    IReadOnlyList<int> FiredEventIds,
    bool OverlayActive,
    float OverlayWeight,
    string OverlayLastReason,
    IReadOnlyList<string>? OverlayEndedReasons = null);

public sealed class AnimPackageReplayResult
{
    public bool Ok => string.IsNullOrEmpty(ErrorMessage) && Ticks.Count > 0;
    public string ErrorMessage { get; init; } = string.Empty;
    public bool SyntheticFallbackUsed { get; init; }
    public IReadOnlyList<AnimPackageReplayTick> Ticks { get; init; } = Array.Empty<AnimPackageReplayTick>();
}

// Runtime package replay adapter (implemented by host CLI / tests using Atlantis.Engine so Engine never depends on Authoring).
public interface IAnimPackageReplayRunner
{
    AnimPackageReplayResult Replay(
        string packageDirectory,
        string characterId,
        string entityGuid,
        string controllerId,
        string? overrideMapId,
        bool hasBinding,
        AnimationInputScript script,
        IReadOnlyList<AnimationLibraryDocument> libraries);

    AnimPackageReplayResult Replay(
        string packageDirectory,
        string characterId,
        string entityGuid,
        string controllerId,
        string? overrideMapId,
        bool hasBinding,
        AnimationInputScript script,
        IReadOnlyList<AnimationLibraryDocument> libraries,
        bool allowSyntheticFallback) =>
        Replay(packageDirectory, characterId, entityGuid, controllerId, overrideMapId, hasBinding, script, libraries);
}

public sealed record AnimBatchCharacterVerification(
    string CharacterId,
    string EntityGuid,
    string ControllerId,
    string? OverrideMapId,
    bool Ok,
    int TickCount,
    string FinalStateName,
    int DuplicateEventCount,
    float? OutOfMaskMaxDelta,
    int OverlayCompletedCount,
    int OverlayInterruptedCount,
    IReadOnlyList<AnimDiagnostic> Diagnostics,
    IReadOnlyList<AnimReportJumpTarget> JumpTargets,
    AnimPoseAuditStatus PoseAuditStatus = AnimPoseAuditStatus.NotMeasured,
    string? WorstOutOfMaskBone = null,
    ulong? WorstOutOfMaskTick = null,
    bool PackageReplayed = false,
    string ControllerSemanticHash = "",
    ulong? ControllerRevision = null,
    string DependencyDigest = "",
    bool SyntheticClipFallbackUsed = false,
    AnimVerificationTier AchievedTier = AnimVerificationTier.LogicSimulation);

public sealed record AnimVerificationPlaytestTick(
    ulong Tick,
    string EntityGuid,
    string ActiveStateId,
    string ActiveStateName,
    float NormalizedTime,
    string? TransitionTakenId,
    float OverlayWeight,
    string OverlayLastReason,
    int FiredEventCount,
    IReadOnlyList<AnimSimEdgeEval> EvaluatedEdges);

// Versioned headless verification report (atlantis.anim_verification_report/1) consumed by CLI, MCP, and Editor.
public sealed class AnimVerificationReport
{
    public const string SchemaId = "atlantis.anim_verification_report/1";

    public string Schema { get; init; } = SchemaId;
    public bool Ok { get; init; }
    public AnimVerificationTier RequestedTier { get; init; } = AnimVerificationTier.LogicSimulation;
    public AnimVerificationTier AchievedTier { get; init; } = AnimVerificationTier.LogicSimulation;
    public bool ReleaseCheckPassed { get; init; }
    public string ScriptId { get; init; } = string.Empty;
    public string ScriptSchemaVersion { get; init; } = string.Empty;
    public float FixedDeltaSeconds { get; init; }
    public string DependencyDigest { get; init; } = string.Empty;
    public AnimVerificationDivergence? FirstDivergence { get; init; }
    public string PackageDirectory { get; init; } = string.Empty;
    public string ManifestPath { get; init; } = string.Empty;
    public List<AnimBatchCharacterVerification> Characters { get; init; } = new();
    public List<AnimDiagnostic> Diagnostics { get; init; } = new();
    public List<AnimReportJumpTarget> JumpTargets { get; init; } = new();
    public List<AnimVerificationPlaytestTick> RecordedTicks { get; init; } = new();

    public string Serialize() => JsonSerializer.Serialize(this, AnimationControllerDocument.JsonOptions);

    public static AnimVerificationReport Deserialize(string json)
    {
        AnimVerificationReport? doc = JsonSerializer.Deserialize<AnimVerificationReport>(json, AnimationControllerDocument.JsonOptions);
        if (doc is null || !string.Equals(doc.Schema, SchemaId, StringComparison.Ordinal))
            throw new FormatException($"Invalid verification report schema '{doc?.Schema}'.");
        return doc;
    }
}

public sealed record AnimBatchVerifyOptions(
    string? OutputPackageDirectory = null,
    string? ExpectedFinalState = null,
    bool RequireZeroDuplicateEvents = true,
    bool RequireZeroOutOfMaskDelta = true,
    int MaxRecordedTicks = 300,
    IAnimPackageReplayRunner? PackageReplayRunner = null,
    IAnimPoseEvaluator? PoseEvaluator = null,
    bool RequirePackageReplay = false,
    AnimVerificationTier? VerificationTier = null,
    bool AllowUnmeasuredPose = false,
    string? CookedDirOverride = null);

// Windowless clean-room batch validator, packager, package-replayer, simulator, and pose/socket auditor (Spec 0285 A6 R2).
public static class AnimationBatchVerifier
{
    public static AnimVerificationReport Run(
        IReadOnlyList<AnimationControllerDocument> controllers,
        IReadOnlyList<AnimationLibraryDocument> libraries,
        AnimationInputScript script,
        IReadOnlyList<AnimatorOverrideMapDocument>? overrides = null,
        IReadOnlyList<AnimatorBindingDocument>? bindings = null,
        IReadOnlyList<AnimationClipMetadataDocument>? clipMetadata = null,
        AnimBatchVerifyOptions? options = null)
    {
        options ??= new AnimBatchVerifyOptions();
        AnimVerificationTier requestedTier = options.VerificationTier
            ?? (options.RequirePackageReplay || options.PackageReplayRunner is not null
                ? AnimVerificationTier.PackageReplay
                : AnimVerificationTier.LogicSimulation);
        bool strictAssetTier = requestedTier >= AnimVerificationTier.AssetPose;
        bool requireReplay = options.RequirePackageReplay || requestedTier >= AnimVerificationTier.PackageReplay;
        bool allowUnmeasuredPose = !strictAssetTier && (options.AllowUnmeasuredPose || options.VerificationTier == AnimVerificationTier.LogicSimulation);
        bool allowSyntheticFallback = !strictAssetTier;

        var topDiagnostics = new List<AnimDiagnostic>();
        var topJumps = new List<AnimReportJumpTarget>();
        var charResults = new List<AnimBatchCharacterVerification>();
        var recordedTicks = new List<AnimVerificationPlaytestTick>();
        string pkgDir = string.Empty;
        string manifestPath = string.Empty;
        string dependencyDigest = string.Empty;
        AnimVerificationDivergence? firstDivergence = null;

        var ctrlById = new Dictionary<string, AnimationControllerDocument>(StringComparer.Ordinal);
        foreach (AnimationControllerDocument c in controllers)
        {
            if (string.IsNullOrWhiteSpace(c.DocumentId))
            {
                topDiagnostics.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, string.Empty, "documentId",
                    Message: "Controller DocumentId is required."));
                continue;
            }
            if (!ctrlById.TryAdd(c.DocumentId, c))
            {
                topDiagnostics.Add(new AnimDiagnostic(AnimErrorCode.DuplicateId, c.DocumentId, "documentId",
                    Actual: c.DocumentId, Message: $"Duplicate controller DocumentId '{c.DocumentId}'."));
            }
        }

        var ovById = new Dictionary<string, AnimatorOverrideMapDocument>(StringComparer.Ordinal);
        if (overrides is not null)
        {
            foreach (AnimatorOverrideMapDocument o in overrides)
            {
                if (string.IsNullOrWhiteSpace(o.OverrideId))
                {
                    topDiagnostics.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, string.Empty, "overrideId",
                        Message: "Override OverrideId is required."));
                    continue;
                }
                if (!ovById.TryAdd(o.OverrideId, o))
                {
                    topDiagnostics.Add(new AnimDiagnostic(AnimErrorCode.DuplicateId, o.OverrideId, "overrideId",
                        Actual: o.OverrideId, Message: $"Duplicate override OverrideId '{o.OverrideId}'."));
                }
            }
        }

        // Verify each binding (preserving default overrides), or each controller directly when no bindings are present.
        var workItems = new List<(string CharId, string EntityGuid, string ControllerId, string? OverrideId, AnimatorBindingDocument? Binding)>();
        if (bindings is { Count: > 0 })
        {
            foreach (AnimatorBindingDocument b in bindings)
                workItems.Add((b.BindingId, b.EntityGuid, b.ControllerId, b.OverrideMapId, b));
        }
        else
        {
            foreach (AnimationControllerDocument c in controllers)
                workItems.Add((c.DocumentId, string.Empty, c.DocumentId, null, null));
        }

        if (workItems.Count == 0)
        {
            var d = new AnimDiagnostic(AnimErrorCode.DocumentNotFound, string.Empty, "characters",
                Expected: ">= 1", Actual: "0", Message: "No animation controllers or bindings found to verify.");
            topDiagnostics.Add(d);
            topJumps.Add(new AnimReportJumpTarget(string.Empty, string.Empty, Reason: d.Message));
            return new AnimVerificationReport
            {
                Ok = false,
                RequestedTier = requestedTier,
                AchievedTier = AnimVerificationTier.LogicSimulation,
                ScriptId = script.ScriptId,
                ScriptSchemaVersion = script.SchemaVersion,
                FixedDeltaSeconds = script.FixedDeltaSeconds,
                Diagnostics = topDiagnostics,
                JumpTargets = topJumps,
            };
        }

        if (strictAssetTier)
        {
            string primaryCtrlId = controllers.FirstOrDefault()?.DocumentId ?? string.Empty;
            if (libraries is null || libraries.Count == 0)
            {
                var d = new AnimDiagnostic(AnimErrorCode.ObjectNotFound, primaryCtrlId, "libraries",
                    Expected: ">= 1 *.animlib.json", Actual: "0",
                    Suggestion: "Import or restore the character *.animlib.json library before running asset-pose/release verification.",
                    Message: $"Tier '{requestedTier}' requires at least one AnimationLibraryDocument (*.animlib.json).");
                topDiagnostics.Add(d);
                topJumps.Add(new AnimReportJumpTarget(primaryCtrlId, primaryCtrlId, Reason: d.Message));
            }
            if (bindings is null || bindings.Count == 0)
            {
                var d = new AnimDiagnostic(AnimErrorCode.ObjectNotFound, primaryCtrlId, "bindings",
                    Expected: ">= 1 *.animbinding.json", Actual: "0",
                    Suggestion: "Add a *.animbinding.json binding each character root entity and partEntityGuids to its controller.",
                    Message: $"Tier '{requestedTier}' requires at least one AnimatorBindingDocument (*.animbinding.json).");
                topDiagnostics.Add(d);
                topJumps.Add(new AnimReportJumpTarget(primaryCtrlId, primaryCtrlId, Reason: d.Message));
            }
            if (options.PoseEvaluator is null)
            {
                var d = new AnimDiagnostic(AnimErrorCode.ObjectNotFound, primaryCtrlId, "aanimTracks",
                    Expected: "real .aanim clip tracks", Actual: "none",
                    Suggestion: "Cook or restore the required *.aanim clip track artifacts (or supply --pose-assets) for asset-pose/release verification.",
                    Message: $"Tier '{requestedTier}' requires real .aanim clip tracks / IAnimPoseEvaluator, but none were found.");
                topDiagnostics.Add(d);
                topJumps.Add(new AnimReportJumpTarget(primaryCtrlId, primaryCtrlId, Reason: d.Message));
            }
        }

        if (requireReplay && options.PackageReplayRunner is null)
        {
            var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, string.Empty, "packageReplayRunner",
                Suggestion: "Run via Atlantis.Animation.Cli or supply an IAnimPackageReplayRunner.",
                Message: "Package replay is required, but no IAnimPackageReplayRunner was supplied.");
            topDiagnostics.Add(d);
            topJumps.Add(new AnimReportJumpTarget(string.Empty, string.Empty, Reason: d.Message));
        }

        bool explicitPkg = !string.IsNullOrWhiteSpace(options.OutputPackageDirectory);
        bool needsPkg = explicitPkg || options.PackageReplayRunner is not null || requestedTier >= AnimVerificationTier.PackageReplay;
        string? tempPkgDir = null;
        string? effectivePkgDir = null;
        bool packageReady = false;

        try
        {
            if (needsPkg)
            {
                if (explicitPkg)
                {
                    effectivePkgDir = options.OutputPackageDirectory!;
                }
                else
                {
                    tempPkgDir = Path.Combine(Path.GetTempPath(), "atlantis_anim_verify_" + Guid.NewGuid().ToString("N")[..12]);
                    effectivePkgDir = tempPkgDir;
                }

                AnimationPackageBuildResult pkg = AnimationControllerCompiler.BuildPackage(
                    effectivePkgDir, controllers, libraries ?? Array.Empty<AnimationLibraryDocument>(), overrides, bindings, clipMetadata);
                if (explicitPkg)
                {
                    pkgDir = Path.GetFullPath(pkg.OutputDirectory);
                    manifestPath = pkg.ManifestPath ?? string.Empty;
                }
                dependencyDigest = pkg.DependencyDigest;
                packageReady = pkg.Ok;
                topDiagnostics.AddRange(pkg.Errors);
                foreach (AnimDiagnostic err in pkg.Errors)
                {
                    topJumps.Add(new AnimReportJumpTarget(
                        controllers.FirstOrDefault()?.DocumentId ?? string.Empty,
                        err.ObjectId ?? string.Empty,
                        Reason: $"{err.Code}: {err.Message}"));
                }
            }

            var compiledForDigest = new List<(string RelPath, CompiledAnimationController Compiled)>();
            foreach (var item in workItems)
            {
                var diags = new List<AnimDiagnostic>();
                var jumps = new List<AnimReportJumpTarget>();
                if (!ctrlById.TryGetValue(item.ControllerId, out AnimationControllerDocument? ctrl))
                {
                    var d = new AnimDiagnostic(AnimErrorCode.DocumentNotFound, item.CharId, "controllerId",
                        Message: $"Controller '{item.ControllerId}' not found for '{item.CharId}'.");
                    diags.Add(d);
                    jumps.Add(new AnimReportJumpTarget(item.ControllerId, item.CharId, EntityGuid: item.EntityGuid, Reason: d.Message));
                    charResults.Add(new AnimBatchCharacterVerification(item.CharId, item.EntityGuid, item.ControllerId, item.OverrideId,
                        false, 0, string.Empty, 0, null, 0, 0, diags, jumps));
                    topDiagnostics.AddRange(diags);
                    topJumps.AddRange(jumps);
                    continue;
                }

                string ctrlSemanticHash = ctrl.ComputeSemanticHash();
                AnimatorOverrideMapDocument? ov = null;
                if (!string.IsNullOrWhiteSpace(item.OverrideId) && !ovById.TryGetValue(item.OverrideId!, out ov))
                {
                    var d = new AnimDiagnostic(AnimErrorCode.DocumentNotFound, item.OverrideId, "overrideMapId",
                        Message: $"Override map '{item.OverrideId}' not found.");
                    diags.Add(d);
                    jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, item.OverrideId!, EntityGuid: item.EntityGuid, Reason: d.Message));
                }

                AnimationCompileResult comp = AnimationControllerCompiler.Compile(ctrl, libraries, ov, clipMetadata);
                if (!comp.Ok || comp.Compiled is null)
                {
                    diags.AddRange(comp.Errors);
                    foreach (AnimDiagnostic err in comp.Errors)
                        jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, err.ObjectId ?? ctrl.DefaultStateId, EntityGuid: item.EntityGuid, Reason: $"{err.Code}: {err.Message}"));
                    charResults.Add(new AnimBatchCharacterVerification(item.CharId, item.EntityGuid, ctrl.DocumentId, item.OverrideId,
                        false, 0, string.Empty, 0, null, 0, 0, diags, jumps,
                        ControllerSemanticHash: ctrlSemanticHash, ControllerRevision: ctrl.Revision));
                    topDiagnostics.AddRange(diags);
                    topJumps.AddRange(jumps);
                    continue;
                }

                compiledForDigest.Add((string.Empty, comp.Compiled));
                string charDepDigest = AnimationControllerCompiler.ComputeControllerDependencyDigest(ctrl, libraries, ov, clipMetadata);

                if (strictAssetTier)
                {
                    ValidateStrictAssetDependencies(ctrl, comp, item.CharId, item.EntityGuid, libraries, options.PoseEvaluator, script, diags, jumps);
                }

                // Pass both clipMetadata and full binding defaults so simulation matches the emitted package.
                AnimSimResult sim = AnimationControllerSimulator.Simulate(ctrl, script, null, libraries, ov, clipMetadata, item.Binding);
                diags.AddRange(sim.Diagnostics);
                foreach (AnimDiagnostic sd in sim.Diagnostics)
                {
                    jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, sd.ObjectId ?? ctrl.DefaultStateId, sd.Tick,
                        EntityGuid: item.EntityGuid, Reason: $"{sd.Code}: {sd.Message}"));
                }
                if (sim.Ticks.Count == 0 && sim.Diagnostics.Count == 0)
                {
                    var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, item.CharId, "ticks",
                        Expected: ">= 1", Actual: "0", Message: $"Simulation produced zero ticks for '{item.CharId}'.");
                    diags.Add(d);
                    jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, ctrl.DefaultStateId, EntityGuid: item.EntityGuid, Reason: d.Message));
                }

                // Replay the actual emitted standalone package via Engine when a runner is provided.
                bool packageReplayed = false;
                bool syntheticFallbackUsed = false;
                bool replayParityOk = true;
                AnimPackageReplayResult? replay = null;
                if (options.PackageReplayRunner is not null && packageReady && effectivePkgDir is not null)
                {
                    replay = options.PackageReplayRunner.Replay(
                        effectivePkgDir, item.CharId, item.EntityGuid, ctrl.DocumentId, item.OverrideId,
                        item.Binding is not null, script, libraries ?? Array.Empty<AnimationLibraryDocument>(), allowSyntheticFallback);
                    syntheticFallbackUsed = replay.SyntheticFallbackUsed;
                    if (!replay.Ok)
                    {
                        replayParityOk = false;
                        var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, item.CharId, "packageReplay",
                            Suggestion: strictAssetTier ? "Ensure every referenced clip exists in *.animlib.json with valid SkeletonSignature and no unsupported script actions are used." : null,
                            Message: $"Package replay failed for '{item.CharId}': {replay.ErrorMessage}");
                        diags.Add(d);
                        jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, ctrl.DefaultStateId, EntityGuid: item.EntityGuid, Reason: d.Message));
                    }
                    else
                    {
                        packageReplayed = true;
                        AnimVerificationDivergence? div = VerifyReplayParity(ctrl, item.CharId, item.EntityGuid, sim, replay, diags, jumps);
                        if (div is not null)
                        {
                            replayParityOk = false;
                            firstDivergence ??= div;
                        }
                    }
                }

                // Detect duplicate events in any single tick and capture bounded playtest frames.
                int dupEvents = 0;
                int cap = Math.Max(1, options.MaxRecordedTicks);
                int startIdx = sim.Ticks.Count > cap ? sim.Ticks.Count - cap : 0;
                for (int t = 0; t < sim.Ticks.Count; ++t)
                {
                    AnimSimTickSnapshot snap = sim.Ticks[t];
                    IReadOnlyList<int> tickEventIds = (replay is { Ok: true } && t < replay.Ticks.Count)
                        ? replay.Ticks[t].FiredEventIds
                        : snap.FiredEvents.Select(static e => e.EventId).ToArray();
                    if (tickEventIds.Count > 1)
                    {
                        var seenIds = new HashSet<int>();
                        foreach (int eventId in tickEventIds)
                        {
                            if (!seenIds.Add(eventId))
                            {
                                dupEvents++;
                                if (options.RequireZeroDuplicateEvents)
                                {
                                    var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, snap.ActiveStateId, "events",
                                        Tick: snap.Tick, Message: $"Duplicate eventId {eventId} emitted on tick {snap.Tick}.");
                                    diags.Add(d);
                                    jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, snap.ActiveStateId, snap.Tick, EntityGuid: item.EntityGuid, Reason: d.Message));
                                }
                            }
                        }
                    }
                    if (t >= startIdx)
                    {
                        recordedTicks.Add(new AnimVerificationPlaytestTick(
                            snap.Tick,
                            string.IsNullOrEmpty(item.EntityGuid) ? item.CharId : item.EntityGuid,
                            snap.ActiveStateId,
                            snap.ActiveStateName,
                            snap.NormalizedTime,
                            snap.TransitionTakenId,
                            snap.OverlaySlot?.Weight ?? 0.0f,
                            snap.OverlaySlot?.LastReason ?? "None",
                            tickEventIds.Count,
                            snap.EvaluatedEdges));
                    }
                }

                string finalState = replay is { Ok: true } && replay.Ticks.Count > 0
                    ? replay.Ticks[^1].ActiveStateName
                    : (sim.Ticks.Count > 0 ? sim.Ticks[^1].ActiveStateName : string.Empty);
                if (!string.IsNullOrWhiteSpace(options.ExpectedFinalState) &&
                    !string.Equals(finalState, options.ExpectedFinalState, StringComparison.Ordinal))
                {
                    ulong lastTick = sim.Ticks.Count > 0 ? sim.Ticks[^1].Tick : 0UL;
                    string? missedTr = sim.Ticks.Count > 0
                        ? sim.Ticks[^1].EvaluatedEdges.FirstOrDefault(static e => !e.Won)?.TransitionId
                        : null;
                    var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, missedTr ?? (sim.Ticks.Count > 0 ? sim.Ticks[^1].ActiveStateId : ctrl.DefaultStateId),
                        "finalState", Tick: lastTick, Expected: options.ExpectedFinalState, Actual: finalState,
                        Message: $"Expected final state '{options.ExpectedFinalState}' at tick {lastTick}, got '{finalState}'.");
                    diags.Add(d);
                    jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, d.ObjectId ?? ctrl.DefaultStateId, lastTick, missedTr, item.EntityGuid, d.Message));
                }

                float? outMaskDelta = null;
                AnimPoseAuditStatus poseStatus = AnimPoseAuditStatus.NotMeasured;
                string? worstBone = null;
                ulong? worstTick = null;
                int ovCompleted = 0;
                int ovInterrupted = 0;
                bool isPureLogicTier = options.VerificationTier == AnimVerificationTier.LogicSimulation;
                bool needsPoseAudit = (!isPureLogicTier && (ctrl.BoneMasks.Count > 0 || ctrl.Sockets.Count > 0)) ||
                                      (strictAssetTier && options.PoseEvaluator is not null) ||
                                      (isPureLogicTier && options.PoseEvaluator is not null && libraries is { Count: > 0 });
                if (needsPoseAudit)
                {
                    string targetSig = !string.IsNullOrEmpty(item.Binding?.SkeletonSignature)
                        ? item.Binding!.SkeletonSignature
                        : ctrl.SkeletonSignature;
                    SkeletonDescriptorDoc? charSkeleton = AnimationControllerCompiler.FindMatchingSkeleton(targetSig, libraries);
                    AnimSimLayerAuditReport audit = AnimationControllerSimulator.AuditLayerAndSockets(
                        ctrl, script, charSkeleton, null, libraries, ov, clipMetadata, item.Binding, options.PoseEvaluator);
                    diags.AddRange(audit.Diagnostics);
                    foreach (AnimDiagnostic ad in audit.Diagnostics)
                    {
                        jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, ad.ObjectId ?? ctrl.DocumentId, ad.Tick,
                            EntityGuid: item.EntityGuid, Reason: $"{ad.Code}: {ad.Message}"));
                    }

                    poseStatus = audit.PoseAuditStatus;
                    outMaskDelta = audit.OutOfMaskMaxDelta;
                    worstBone = audit.WorstOutOfMaskBone;
                    worstTick = audit.WorstOutOfMaskTick;
                    ovCompleted = audit.OverlayCompletedCount;
                    ovInterrupted = audit.OverlayInterruptedCount;

                    string auditTargetObj = ctrl.BoneMasks.Count > 0
                        ? ctrl.BoneMasks[0].Id
                        : (ctrl.Sockets.Count > 0 ? ctrl.Sockets[0].Id : ctrl.DocumentId);

                    // Gate 1 (AllowUnmeasuredPose): governs only missing pose evidence, never waives a measured leak (Spec 0305 R1 / ADR 0339 D1).
                    if (!allowUnmeasuredPose && options.RequireZeroOutOfMaskDelta && poseStatus != AnimPoseAuditStatus.Measured)
                    {
                        var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, auditTargetObj, "poseAuditStatus",
                            Expected: nameof(AnimPoseAuditStatus.Measured), Actual: nameof(AnimPoseAuditStatus.NotMeasured),
                            Suggestion: "Supply matching *.aanim clip tracks and *.animlib.json skeleton data (or pass --allow-unmeasured-pose for non-release logic checks).",
                            Message: $"Layer/socket pose audit for '{item.CharId}' was NotMeasured: {audit.UnmeasuredReason ?? "missing pose evaluator or clip track data."}");
                        diags.Add(d);
                        jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, auditTargetObj, EntityGuid: item.EntityGuid, Reason: d.Message));
                    }
                    else if (strictAssetTier && poseStatus != AnimPoseAuditStatus.Measured)
                    {
                        var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, auditTargetObj, "poseAuditStatus",
                            Expected: nameof(AnimPoseAuditStatus.Measured), Actual: nameof(AnimPoseAuditStatus.NotMeasured),
                            Suggestion: "Ensure every sampled clip has real .aanim pose tracks matching the character skeleton.",
                            Message: $"Tier '{requestedTier}' pose audit for '{item.CharId}' was NotMeasured: {audit.UnmeasuredReason ?? "missing pose evaluator or clip track data."}");
                        diags.Add(d);
                        jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, auditTargetObj, EntityGuid: item.EntityGuid, Reason: d.Message));
                    }

                    // Gate 2 (RequireZeroOutOfMaskDelta): always enforces zero leak whenever pose IS measured, even if AllowUnmeasuredPose is true.
                    if (ctrl.BoneMasks.Count > 0 && options.RequireZeroOutOfMaskDelta &&
                        poseStatus == AnimPoseAuditStatus.Measured && outMaskDelta is > 1e-6f)
                    {
                        var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, ctrl.BoneMasks[0].Id, "outOfMaskMaxDelta",
                            Tick: worstTick, Expected: "0", Actual: outMaskDelta.Value.ToString("G", CultureInfo.InvariantCulture),
                            Message: $"Out-of-mask bone '{worstBone}' delta {outMaskDelta.Value:G} exceeded 0 at tick {worstTick}.");
                        diags.Add(d);
                        jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, ctrl.BoneMasks[0].Id, worstTick, EntityGuid: item.EntityGuid, Reason: d.Message));
                    }
                }

                AnimVerificationTier charAchieved = AnimVerificationTier.LogicSimulation;
                if (packageReplayed && replayParityOk && !syntheticFallbackUsed)
                {
                    charAchieved = AnimVerificationTier.PackageReplay;
                    if (poseStatus == AnimPoseAuditStatus.Measured && diags.Count == 0 && (libraries is { Count: > 0 }))
                    {
                        charAchieved = requestedTier == AnimVerificationTier.IsolatedPublish && topDiagnostics.Count == 0
                            ? AnimVerificationTier.IsolatedPublish
                            : AnimVerificationTier.AssetPose;
                    }
                }
                else if (packageReplayed && replayParityOk)
                {
                    charAchieved = AnimVerificationTier.PackageReplay;
                }

                charResults.Add(new AnimBatchCharacterVerification(
                    item.CharId, item.EntityGuid, ctrl.DocumentId, item.OverrideId,
                    diags.Count == 0, sim.Ticks.Count, finalState, dupEvents, outMaskDelta, ovCompleted, ovInterrupted,
                    diags, jumps, poseStatus, worstBone, worstTick, packageReplayed,
                    ctrlSemanticHash, ctrl.Revision, charDepDigest, syntheticFallbackUsed, charAchieved));
                topDiagnostics.AddRange(diags);
                topJumps.AddRange(jumps);
            }

            if (string.IsNullOrEmpty(dependencyDigest) && compiledForDigest.Count > 0)
            {
                dependencyDigest = AnimationControllerCompiler.BuildDependencyManifest(
                    compiledForDigest, libraries, null, clipMetadata).DependencyDigest;
            }

            bool allOk = topDiagnostics.Count == 0 && charResults.Count > 0 && charResults.All(static c => c.Ok);
            AnimVerificationTier overallAchieved = charResults.Count == 0
                ? AnimVerificationTier.LogicSimulation
                : charResults.Min(static c => c.AchievedTier);
            bool releasePassed = allOk &&
                overallAchieved >= (requestedTier >= AnimVerificationTier.AssetPose ? requestedTier : AnimVerificationTier.AssetPose) &&
                charResults.All(static c => !c.SyntheticClipFallbackUsed);

            return new AnimVerificationReport
            {
                Ok = allOk,
                RequestedTier = requestedTier,
                AchievedTier = overallAchieved,
                ReleaseCheckPassed = releasePassed,
                ScriptId = script.ScriptId,
                ScriptSchemaVersion = script.SchemaVersion,
                FixedDeltaSeconds = script.FixedDeltaSeconds,
                DependencyDigest = dependencyDigest,
                FirstDivergence = firstDivergence,
                PackageDirectory = pkgDir,
                ManifestPath = manifestPath,
                Characters = charResults,
                Diagnostics = topDiagnostics,
                JumpTargets = topJumps,
                RecordedTicks = recordedTicks,
            };
        }
        finally
        {
            if (tempPkgDir is not null && Directory.Exists(tempPkgDir))
            {
                try { Directory.Delete(tempPkgDir, recursive: true); } catch { }
            }
        }
    }

    public static AnimVerificationReport RunOnDirectory(
        string inputDirectory,
        AnimationInputScript script,
        AnimBatchVerifyOptions? options = null)
    {
        AnimationProjectSnapshot snapshot = AnimationProjectIndex.Load(
            inputDirectory,
            string.IsNullOrWhiteSpace(options?.CookedDirOverride)
                ? null
                : new AnimationProjectIndexOptions { CookedDirOverride = options.CookedDirOverride });
        if (snapshot.HasBlockingErrors)
        {
            return new AnimVerificationReport
            {
                Ok = false,
                RequestedTier = options?.VerificationTier ?? AnimVerificationTier.LogicSimulation,
                AchievedTier = AnimVerificationTier.LogicSimulation,
                ScriptId = script.ScriptId,
                ScriptSchemaVersion = script.SchemaVersion,
                FixedDeltaSeconds = script.FixedDeltaSeconds,
                Diagnostics = snapshot.Errors.Concat(snapshot.Warnings).ToList(),
            };
        }

        options ??= new AnimBatchVerifyOptions();
        if (options.PoseEvaluator is null)
        {
            AnimationAssetPoseEvaluator? discovered = AnimationProjectIndex.CreatePoseEvaluator(snapshot);
            if (discovered is not null) options = options with { PoseEvaluator = discovered };
        }

        AnimVerificationReport report = Run(
            snapshot.ControllerDocuments,
            snapshot.LibraryDocuments,
            script,
            snapshot.OverrideDocuments,
            snapshot.BindingDocuments,
            snapshot.ClipMetadataDocuments,
            options);
        if (snapshot.Warnings.Count > 0)
            report.Diagnostics.AddRange(snapshot.Warnings);
        return report;
    }

    private static void ValidateStrictAssetDependencies(
        AnimationControllerDocument ctrl,
        AnimationCompileResult comp,
        string characterId,
        string entityGuid,
        IReadOnlyList<AnimationLibraryDocument>? libraries,
        IAnimPoseEvaluator? poseEvaluator,
        AnimationInputScript script,
        List<AnimDiagnostic> diags,
        List<AnimReportJumpTarget> jumps)
    {
        CompiledAnimationController compiled = comp.Compiled!;
        SkeletonDescriptorDoc? skeleton = AnimationControllerCompiler.FindMatchingSkeleton(ctrl.SkeletonSignature, libraries);
        if (skeleton is null || skeleton.Bones.Count == 0)
        {
            var d = new AnimDiagnostic(AnimErrorCode.ObjectNotFound, ctrl.DocumentId, "skeletonSignature",
                Expected: string.IsNullOrEmpty(ctrl.SkeletonSignature) ? "non-empty skeleton" : ctrl.SkeletonSignature,
                Actual: "missing",
                Suggestion: "Provide a *.animlib.json containing the matching skeleton descriptor.",
                Message: $"Controller '{ctrl.DocumentId}' ({characterId}) has no matching skeleton in *.animlib.json.");
            diags.Add(d);
            jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, ctrl.DocumentId, EntityGuid: entityGuid, Reason: d.Message));
        }

        foreach (AnimDiagnostic warn in comp.Warnings)
        {
            if (string.Equals(warn.Field, "excludeBones", StringComparison.Ordinal))
            {
                var d = new AnimDiagnostic(AnimErrorCode.ObjectNotFound, warn.ObjectId ?? ctrl.DocumentId, warn.Field,
                    Actual: warn.Actual,
                    Suggestion: "Remove or update the missing exclude bone on the bone mask to match the skeleton.",
                    Message: warn.Message);
                diags.Add(d);
                jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, warn.ObjectId ?? ctrl.DocumentId, EntityGuid: entityGuid, Reason: d.Message));
            }
        }

        if (skeleton is { Bones.Count: > 0 })
        {
            var boneNames = new HashSet<string>(skeleton.Bones.Select(static b => b.Name), StringComparer.Ordinal);
            foreach (AnimBoneMaskDoc mask in ctrl.BoneMasks)
            {
                foreach (string ovBone in mask.BoneWeightOverrides.Keys)
                {
                    if (!boneNames.Contains(ovBone))
                    {
                        var d = new AnimDiagnostic(AnimErrorCode.ObjectNotFound, mask.Id, "boneWeightOverrides",
                            Actual: ovBone,
                            Suggestion: "Remove or update the missing bone override key on the bone mask to match the skeleton.",
                            Message: $"BoneMask '{mask.Name}' ({mask.Id}) override bone '{ovBone}' not found in skeleton.");
                        diags.Add(d);
                        jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, mask.Id, EntityGuid: entityGuid, Reason: d.Message));
                    }
                }
            }
        }

        if (poseEvaluator is not AnimationAssetPoseEvaluator assetEval)
            return;

        foreach (CompiledStateDef st in compiled.States)
        {
            if (string.Equals(st.MotionKind, "blend1D", StringComparison.OrdinalIgnoreCase))
            {
                foreach (CompiledBlend1DChildDef ch in st.BlendChildren)
                {
                    if (!assetEval.TryGetClip(ch.ClipId, ch.ClipName, out _, ch.SourceGuid))
                    {
                        var d = new AnimDiagnostic(AnimErrorCode.ObjectNotFound, st.Id, "aanimTrack",
                            Actual: string.IsNullOrEmpty(ch.ClipId) ? ch.ClipName : ch.ClipId,
                            Suggestion: $"Restore or cook the .aanim track for Blend1D child '{ch.ClipName}' ({ch.ClipId}).",
                            Message: $"State '{st.Name}' ({st.Id}) Blend1D child '{ch.ClipName}' ({ch.ClipId}) is missing .aanim pose track data.");
                        diags.Add(d);
                        jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, st.Id, EntityGuid: entityGuid, Reason: d.Message));
                    }
                }
            }
            else if (!assetEval.TryGetClip(st.ClipId, st.ClipName, out _, st.SourceGuid))
            {
                var d = new AnimDiagnostic(AnimErrorCode.ObjectNotFound, st.Id, "aanimTrack",
                    Actual: string.IsNullOrEmpty(st.ClipId) ? st.ClipName : st.ClipId,
                    Suggestion: $"Restore or cook the .aanim track for state '{st.Name}' clip '{st.ClipName}' ({st.ClipId}).",
                    Message: $"State '{st.Name}' ({st.Id}) clip '{st.ClipName}' ({st.ClipId}) is missing .aanim pose track data.");
                diags.Add(d);
                jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, st.Id, EntityGuid: entityGuid, Reason: d.Message));
            }
        }

        foreach (AnimInputEvent ev in script.Events)
        {
            if (ev.Action == AnimInputActionKind.PlaySlot && !string.IsNullOrWhiteSpace(ev.TargetName) &&
                !assetEval.TryGetClip(ev.TargetName, ev.TargetName, out _, null))
            {
                var d = new AnimDiagnostic(AnimErrorCode.ObjectNotFound, ev.TargetName, "aanimTrack",
                    Tick: ev.Tick, Actual: ev.TargetName,
                    Suggestion: $"Restore or cook the .aanim track for overlay clip '{ev.TargetName}'.",
                    Message: $"Overlay PlaySlot clip '{ev.TargetName}' at tick {ev.Tick} is missing .aanim pose track data.");
                diags.Add(d);
                jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, ctrl.OverlaySlot?.MaskId ?? ctrl.DocumentId, ev.Tick, EntityGuid: entityGuid, Reason: d.Message));
            }
        }
    }

    private static AnimVerificationDivergence? VerifyReplayParity(
        AnimationControllerDocument ctrl,
        string characterId,
        string entityGuid,
        AnimSimResult sim,
        AnimPackageReplayResult replay,
        List<AnimDiagnostic> diags,
        List<AnimReportJumpTarget> jumps)
    {
        if (replay.Ticks.Count != sim.Ticks.Count)
        {
            string msg = $"Package replay tick count ({replay.Ticks.Count}) differed from simulator ({sim.Ticks.Count}).";
            var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, ctrl.DocumentId, "packageReplay.tickCount",
                Expected: sim.Ticks.Count.ToString(CultureInfo.InvariantCulture),
                Actual: replay.Ticks.Count.ToString(CultureInfo.InvariantCulture),
                Message: msg);
            diags.Add(d);
            jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, ctrl.DefaultStateId, EntityGuid: entityGuid, Reason: msg));
            return new AnimVerificationDivergence(0UL, characterId, entityGuid, "packageReplay.tickCount",
                sim.Ticks.Count.ToString(CultureInfo.InvariantCulture), replay.Ticks.Count.ToString(CultureInfo.InvariantCulture), msg);
        }

        for (int i = 0; i < sim.Ticks.Count; ++i)
        {
            AnimSimTickSnapshot s = sim.Ticks[i];
            AnimPackageReplayTick r = replay.Ticks[i];

            if (!string.Equals(r.ActiveStateName, s.ActiveStateName, StringComparison.Ordinal))
            {
                string msg = $"Package replay state '{r.ActiveStateName}' diverged from simulator '{s.ActiveStateName}' at tick {s.Tick}.";
                RecordDivergence(ctrl, entityGuid, s, "packageReplay.state", s.ActiveStateName, r.ActiveStateName, msg, diags, jumps);
                return new AnimVerificationDivergence(s.Tick, characterId, entityGuid, "packageReplay.state", s.ActiveStateName, r.ActiveStateName, msg);
            }
            if (MathF.Abs(r.NormalizedTime - s.NormalizedTime) > 1e-4f)
            {
                string exp = s.NormalizedTime.ToString("G", CultureInfo.InvariantCulture);
                string act = r.NormalizedTime.ToString("G", CultureInfo.InvariantCulture);
                string msg = $"Package replay normalizedTime {r.NormalizedTime:G} diverged from simulator {s.NormalizedTime:G} at tick {s.Tick}.";
                RecordDivergence(ctrl, entityGuid, s, "packageReplay.normalizedTime", exp, act, msg, diags, jumps);
                return new AnimVerificationDivergence(s.Tick, characterId, entityGuid, "packageReplay.normalizedTime", exp, act, msg);
            }

            int[] simEvents = s.FiredEvents.Select(static e => e.EventId).ToArray();
            if (!r.FiredEventIds.SequenceEqual(simEvents))
            {
                string exp = string.Join(",", simEvents);
                string act = string.Join(",", r.FiredEventIds);
                string msg = $"Package replay events [{act}] diverged from simulator [{exp}] at tick {s.Tick}.";
                RecordDivergence(ctrl, entityGuid, s, "packageReplay.events", exp, act, msg, diags, jumps);
                return new AnimVerificationDivergence(s.Tick, characterId, entityGuid, "packageReplay.events", exp, act, msg);
            }

            bool simOvActive = s.OverlaySlot?.Active ?? false;
            float simOvWeight = s.OverlaySlot?.Weight ?? 0.0f;
            string simOvReason = s.OverlaySlot?.LastReason ?? "None";
            if (r.OverlayActive != simOvActive || MathF.Abs(r.OverlayWeight - simOvWeight) > 1e-4f ||
                !string.Equals(r.OverlayLastReason, simOvReason, StringComparison.Ordinal))
            {
                string exp = $"{simOvActive}/{simOvWeight:0.###}/{simOvReason}";
                string act = $"{r.OverlayActive}/{r.OverlayWeight:0.###}/{r.OverlayLastReason}";
                string msg = $"Package replay overlay ({r.OverlayActive}, w={r.OverlayWeight:0.###}, reason={r.OverlayLastReason}) diverged from simulator ({simOvActive}, w={simOvWeight:0.###}, reason={simOvReason}) at tick {s.Tick}.";
                RecordDivergence(ctrl, entityGuid, s, "packageReplay.overlay", exp, act, msg, diags, jumps);
                return new AnimVerificationDivergence(s.Tick, characterId, entityGuid, "packageReplay.overlay", exp, act, msg);
            }
        }
        return null;
    }

    private static void RecordDivergence(
        AnimationControllerDocument ctrl,
        string entityGuid,
        AnimSimTickSnapshot snap,
        string field,
        string expected,
        string actual,
        string message,
        List<AnimDiagnostic> diags,
        List<AnimReportJumpTarget> jumps)
    {
        var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, snap.ActiveStateId, field,
            Tick: snap.Tick, Expected: expected, Actual: actual, Message: message);
        diags.Add(d);
        jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, snap.ActiveStateId, snap.Tick, snap.TransitionTakenId, entityGuid, message));
    }
}
