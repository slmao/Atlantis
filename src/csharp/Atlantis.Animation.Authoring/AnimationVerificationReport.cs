using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Atlantis.Animation.Authoring;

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
    bool PackageReplayed = false);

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
    bool RequirePackageReplay = false);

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
        var topDiagnostics = new List<AnimDiagnostic>();
        var topJumps = new List<AnimReportJumpTarget>();
        var charResults = new List<AnimBatchCharacterVerification>();
        var recordedTicks = new List<AnimVerificationPlaytestTick>();
        string pkgDir = string.Empty;
        string manifestPath = string.Empty;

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
                Diagnostics = topDiagnostics,
                JumpTargets = topJumps,
            };
        }

        if (options.RequirePackageReplay && options.PackageReplayRunner is null)
        {
            var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, string.Empty, "packageReplayRunner",
                Message: "Package replay is required, but no IAnimPackageReplayRunner was supplied.");
            topDiagnostics.Add(d);
            topJumps.Add(new AnimReportJumpTarget(string.Empty, string.Empty, Reason: d.Message));
        }

        bool explicitPkg = !string.IsNullOrWhiteSpace(options.OutputPackageDirectory);
        bool needsPkg = explicitPkg || options.PackageReplayRunner is not null;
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
                    effectivePkgDir, controllers, libraries, overrides, bindings, clipMetadata);
                if (explicitPkg)
                {
                    pkgDir = Path.GetFullPath(pkg.OutputDirectory);
                    manifestPath = pkg.ManifestPath ?? string.Empty;
                }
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

                AnimatorOverrideMapDocument? ov = null;
                if (!string.IsNullOrWhiteSpace(item.OverrideId) && !ovById.TryGetValue(item.OverrideId!, out ov))
                {
                    var d = new AnimDiagnostic(AnimErrorCode.DocumentNotFound, item.OverrideId, "overrideMapId",
                        Message: $"Override map '{item.OverrideId}' not found.");
                    diags.Add(d);
                    jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, item.OverrideId!, EntityGuid: item.EntityGuid, Reason: d.Message));
                }

                AnimationCompileResult comp = AnimationControllerCompiler.Compile(ctrl, libraries, ov, clipMetadata);
                if (!comp.Ok)
                {
                    diags.AddRange(comp.Errors);
                    foreach (AnimDiagnostic err in comp.Errors)
                        jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, err.ObjectId ?? ctrl.DefaultStateId, EntityGuid: item.EntityGuid, Reason: $"{err.Code}: {err.Message}"));
                    charResults.Add(new AnimBatchCharacterVerification(item.CharId, item.EntityGuid, ctrl.DocumentId, item.OverrideId,
                        false, 0, string.Empty, 0, null, 0, 0, diags, jumps));
                    topDiagnostics.AddRange(diags);
                    topJumps.AddRange(jumps);
                    continue;
                }

                // Pass both clipMetadata and full binding defaults so simulation matches the emitted package.
                AnimSimResult sim = AnimationControllerSimulator.Simulate(ctrl, script, null, libraries, ov, clipMetadata, item.Binding);
                diags.AddRange(sim.Diagnostics);
                if (sim.Ticks.Count == 0)
                {
                    var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, item.CharId, "ticks",
                        Expected: ">= 1", Actual: "0", Message: $"Simulation produced zero ticks for '{item.CharId}'.");
                    diags.Add(d);
                    jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, ctrl.DefaultStateId, EntityGuid: item.EntityGuid, Reason: d.Message));
                }

                // Replay the actual emitted standalone package via Engine when a runner is provided.
                bool packageReplayed = false;
                AnimPackageReplayResult? replay = null;
                if (options.PackageReplayRunner is not null && packageReady && effectivePkgDir is not null)
                {
                    replay = options.PackageReplayRunner.Replay(
                        effectivePkgDir, item.CharId, item.EntityGuid, ctrl.DocumentId, item.OverrideId,
                        item.Binding is not null, script, libraries);
                    if (!replay.Ok)
                    {
                        var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, item.CharId, "packageReplay",
                            Message: $"Package replay failed for '{item.CharId}': {replay.ErrorMessage}");
                        diags.Add(d);
                        jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, ctrl.DefaultStateId, EntityGuid: item.EntityGuid, Reason: d.Message));
                    }
                    else
                    {
                        packageReplayed = true;
                        VerifyReplayParity(ctrl, item.EntityGuid, sim, replay, diags, jumps);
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
                if (ctrl.BoneMasks.Count > 0 || ctrl.Sockets.Count > 0)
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

                    string auditTargetObj = ctrl.BoneMasks.Count > 0 ? ctrl.BoneMasks[0].Id : ctrl.Sockets[0].Id;
                    if (options.RequireZeroOutOfMaskDelta && poseStatus != AnimPoseAuditStatus.Measured)
                    {
                        var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, auditTargetObj, "poseAuditStatus",
                            Expected: nameof(AnimPoseAuditStatus.Measured), Actual: nameof(AnimPoseAuditStatus.NotMeasured),
                            Message: $"Layer/socket pose audit for '{item.CharId}' was NotMeasured: {audit.UnmeasuredReason ?? "missing pose evaluator or clip track data."}");
                        diags.Add(d);
                        jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, auditTargetObj, EntityGuid: item.EntityGuid, Reason: d.Message));
                    }
                    else if (ctrl.BoneMasks.Count > 0 && options.RequireZeroOutOfMaskDelta && outMaskDelta is > 1e-6f)
                    {
                        var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, ctrl.BoneMasks[0].Id, "outOfMaskMaxDelta",
                            Tick: worstTick, Expected: "0", Actual: outMaskDelta.Value.ToString("G", CultureInfo.InvariantCulture),
                            Message: $"Out-of-mask bone '{worstBone}' delta {outMaskDelta.Value:G} exceeded 0 at tick {worstTick}.");
                        diags.Add(d);
                        jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, ctrl.BoneMasks[0].Id, worstTick, EntityGuid: item.EntityGuid, Reason: d.Message));
                    }
                }

                charResults.Add(new AnimBatchCharacterVerification(
                    item.CharId, item.EntityGuid, ctrl.DocumentId, item.OverrideId,
                    diags.Count == 0, sim.Ticks.Count, finalState, dupEvents, outMaskDelta, ovCompleted, ovInterrupted,
                    diags, jumps, poseStatus, worstBone, worstTick, packageReplayed));
                topDiagnostics.AddRange(diags);
                topJumps.AddRange(jumps);
            }

            return new AnimVerificationReport
            {
                Ok = topDiagnostics.Count == 0 && charResults.Count > 0 && charResults.All(static c => c.Ok),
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
        if (!Directory.Exists(inputDirectory))
            throw new DirectoryNotFoundException($"Animation input directory not found: {inputDirectory}");

        var controllers = new List<AnimationControllerDocument>();
        var libraries = new List<AnimationLibraryDocument>();
        var overrides = new List<AnimatorOverrideMapDocument>();
        var bindings = new List<AnimatorBindingDocument>();
        var clipMeta = new List<AnimationClipMetadataDocument>();

        foreach (string file in Directory.GetFiles(inputDirectory, "*.json", SearchOption.AllDirectories)
                     .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
        {
            string name = Path.GetFileName(file);
            if (name.EndsWith(".animcontroller.json", StringComparison.OrdinalIgnoreCase))
                controllers.Add(AnimationControllerDocument.Deserialize(File.ReadAllText(file, Encoding.UTF8)));
            else if (name.EndsWith(".animlib.json", StringComparison.OrdinalIgnoreCase))
                libraries.Add(AnimationLibraryDocument.Deserialize(File.ReadAllText(file, Encoding.UTF8)));
            else if (name.EndsWith(".animoverride.json", StringComparison.OrdinalIgnoreCase))
                overrides.Add(AnimatorOverrideMapDocument.Deserialize(File.ReadAllText(file, Encoding.UTF8)));
            else if (name.EndsWith(".animbinding.json", StringComparison.OrdinalIgnoreCase))
                bindings.Add(AnimatorBindingDocument.Deserialize(File.ReadAllText(file, Encoding.UTF8)));
            else if (name.EndsWith(".animclip.json", StringComparison.OrdinalIgnoreCase))
                clipMeta.Add(AnimationClipMetadataDocument.Deserialize(File.ReadAllText(file, Encoding.UTF8)));
        }

        options ??= new AnimBatchVerifyOptions();
        if (options.PoseEvaluator is null)
        {
            AnimationAssetPoseEvaluator? discovered = AnimationAssetPoseEvaluator.FromDirectory(inputDirectory, libraries);
            if (discovered is not null) options = options with { PoseEvaluator = discovered };
        }

        return Run(controllers, libraries, script, overrides, bindings, clipMeta, options);
    }

    private static void VerifyReplayParity(
        AnimationControllerDocument ctrl,
        string entityGuid,
        AnimSimResult sim,
        AnimPackageReplayResult replay,
        List<AnimDiagnostic> diags,
        List<AnimReportJumpTarget> jumps)
    {
        if (replay.Ticks.Count != sim.Ticks.Count)
        {
            var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, ctrl.DocumentId, "packageReplay.tickCount",
                Expected: sim.Ticks.Count.ToString(CultureInfo.InvariantCulture),
                Actual: replay.Ticks.Count.ToString(CultureInfo.InvariantCulture),
                Message: $"Package replay tick count ({replay.Ticks.Count}) differed from simulator ({sim.Ticks.Count}).");
            diags.Add(d);
            jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, ctrl.DefaultStateId, EntityGuid: entityGuid, Reason: d.Message));
            return;
        }

        for (int i = 0; i < sim.Ticks.Count; ++i)
        {
            AnimSimTickSnapshot s = sim.Ticks[i];
            AnimPackageReplayTick r = replay.Ticks[i];

            if (!string.Equals(r.ActiveStateName, s.ActiveStateName, StringComparison.Ordinal))
            {
                RecordDivergence(ctrl, entityGuid, s, "packageReplay.state", s.ActiveStateName, r.ActiveStateName,
                    $"Package replay state '{r.ActiveStateName}' diverged from simulator '{s.ActiveStateName}' at tick {s.Tick}.", diags, jumps);
                return;
            }
            if (MathF.Abs(r.NormalizedTime - s.NormalizedTime) > 1e-4f)
            {
                RecordDivergence(ctrl, entityGuid, s, "packageReplay.normalizedTime",
                    s.NormalizedTime.ToString("G", CultureInfo.InvariantCulture),
                    r.NormalizedTime.ToString("G", CultureInfo.InvariantCulture),
                    $"Package replay normalizedTime {r.NormalizedTime:G} diverged from simulator {s.NormalizedTime:G} at tick {s.Tick}.", diags, jumps);
                return;
            }

            int[] simEvents = s.FiredEvents.Select(static e => e.EventId).ToArray();
            if (!r.FiredEventIds.SequenceEqual(simEvents))
            {
                RecordDivergence(ctrl, entityGuid, s, "packageReplay.events",
                    string.Join(",", simEvents), string.Join(",", r.FiredEventIds),
                    $"Package replay events [{string.Join(",", r.FiredEventIds)}] diverged from simulator [{string.Join(",", simEvents)}] at tick {s.Tick}.", diags, jumps);
                return;
            }

            bool simOvActive = s.OverlaySlot?.Active ?? false;
            float simOvWeight = s.OverlaySlot?.Weight ?? 0.0f;
            string simOvReason = s.OverlaySlot?.LastReason ?? "None";
            if (r.OverlayActive != simOvActive || MathF.Abs(r.OverlayWeight - simOvWeight) > 1e-4f ||
                !string.Equals(r.OverlayLastReason, simOvReason, StringComparison.Ordinal))
            {
                RecordDivergence(ctrl, entityGuid, s, "packageReplay.overlay",
                    $"{simOvActive}/{simOvWeight:0.###}/{simOvReason}",
                    $"{r.OverlayActive}/{r.OverlayWeight:0.###}/{r.OverlayLastReason}",
                    $"Package replay overlay ({r.OverlayActive}, w={r.OverlayWeight:0.###}, reason={r.OverlayLastReason}) diverged from simulator ({simOvActive}, w={simOvWeight:0.###}, reason={simOvReason}) at tick {s.Tick}.", diags, jumps);
                return;
            }
        }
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
