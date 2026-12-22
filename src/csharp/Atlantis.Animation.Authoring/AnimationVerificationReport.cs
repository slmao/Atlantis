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

public sealed record AnimBatchCharacterVerification(
    string CharacterId,
    string EntityGuid,
    string ControllerId,
    string? OverrideMapId,
    bool Ok,
    int TickCount,
    string FinalStateName,
    int DuplicateEventCount,
    float OutOfMaskMaxDelta,
    int OverlayCompletedCount,
    int OverlayInterruptedCount,
    IReadOnlyList<AnimDiagnostic> Diagnostics,
    IReadOnlyList<AnimReportJumpTarget> JumpTargets);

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
    int MaxRecordedTicks = 300);

// Windowless clean-room batch validator, packager, simulator, and layer auditor (Spec 0285 A6 R2).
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

        if (!string.IsNullOrWhiteSpace(options.OutputPackageDirectory))
        {
            AnimationPackageBuildResult pkg = AnimationControllerCompiler.BuildPackage(
                options.OutputPackageDirectory!, controllers, libraries, overrides, bindings, clipMetadata);
            pkgDir = Path.GetFullPath(pkg.OutputDirectory);
            manifestPath = pkg.ManifestPath ?? string.Empty;
            topDiagnostics.AddRange(pkg.Errors);
            foreach (AnimDiagnostic err in pkg.Errors)
            {
                topJumps.Add(new AnimReportJumpTarget(
                    controllers.FirstOrDefault()?.DocumentId ?? string.Empty,
                    err.ObjectId ?? string.Empty,
                    Reason: $"{err.Code}: {err.Message}"));
            }
        }

        var ctrlById = controllers.ToDictionary(static c => c.DocumentId, StringComparer.Ordinal);
        var ovById = (overrides ?? Array.Empty<AnimatorOverrideMapDocument>())
            .ToDictionary(static o => o.OverrideId, StringComparer.Ordinal);
        SkeletonDescriptorDoc? defaultSkeleton = libraries.FirstOrDefault(static l => l.Skeleton.Bones.Count > 0)?.Skeleton;

        // Verify each binding (or each controller directly when no explicit bindings are present).
        var workItems = new List<(string CharId, string EntityGuid, string ControllerId, string? OverrideId)>();
        if (bindings is { Count: > 0 })
        {
            foreach (AnimatorBindingDocument b in bindings)
                workItems.Add((b.BindingId, b.EntityGuid, b.ControllerId, b.OverrideMapId));
        }
        else
        {
            foreach (AnimationControllerDocument c in controllers)
                workItems.Add((c.DocumentId, string.Empty, c.DocumentId, null));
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
                    false, 0, string.Empty, 0, 0f, 0, 0, diags, jumps));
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
                    false, 0, string.Empty, 0, 0f, 0, 0, diags, jumps));
                continue;
            }

            AnimSimResult sim = AnimationControllerSimulator.Simulate(ctrl, script, null, libraries, ov);
            diags.AddRange(sim.Diagnostics);

            // Detect duplicate events in any single tick and capture bounded playtest frames.
            int dupEvents = 0;
            int cap = Math.Max(1, options.MaxRecordedTicks);
            int startIdx = sim.Ticks.Count > cap ? sim.Ticks.Count - cap : 0;
            for (int t = 0; t < sim.Ticks.Count; ++t)
            {
                AnimSimTickSnapshot snap = sim.Ticks[t];
                if (snap.FiredEvents.Count > 1)
                {
                    var seenIds = new HashSet<int>();
                    foreach (AnimSimFiredEvent fe in snap.FiredEvents)
                    {
                        if (!seenIds.Add(fe.EventId))
                        {
                            dupEvents++;
                            if (options.RequireZeroDuplicateEvents)
                            {
                                var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, snap.ActiveStateId, "events",
                                    Tick: snap.Tick, Message: $"Duplicate eventId {fe.EventId} emitted on tick {snap.Tick}.");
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
                        snap.FiredEvents.Count,
                        snap.EvaluatedEdges));
                }
            }

            string finalState = sim.Ticks.Count > 0 ? sim.Ticks[^1].ActiveStateName : string.Empty;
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

            float outMaskDelta = 0.0f;
            int ovCompleted = 0;
            int ovInterrupted = 0;
            if (ctrl.BoneMasks.Count > 0 && defaultSkeleton is not null)
            {
                AnimSimLayerAuditReport audit = AnimationControllerSimulator.AuditLayerAndSockets(ctrl, script, defaultSkeleton, null, libraries);
                outMaskDelta = audit.OutOfMaskMaxDelta;
                ovCompleted = audit.OverlayCompletedCount;
                ovInterrupted = audit.OverlayInterruptedCount;
                if (options.RequireZeroOutOfMaskDelta && outMaskDelta > 1e-6f)
                {
                    var d = new AnimDiagnostic(AnimErrorCode.ValidationFailed, ctrl.BoneMasks[0].Id, "outOfMaskMaxDelta",
                        Expected: "0", Actual: outMaskDelta.ToString("G", CultureInfo.InvariantCulture),
                        Message: $"Out-of-mask bone delta {outMaskDelta:G} exceeded 0.");
                    diags.Add(d);
                    jumps.Add(new AnimReportJumpTarget(ctrl.DocumentId, ctrl.BoneMasks[0].Id, EntityGuid: item.EntityGuid, Reason: d.Message));
                }
            }

            charResults.Add(new AnimBatchCharacterVerification(
                item.CharId, item.EntityGuid, ctrl.DocumentId, item.OverrideId,
                diags.Count == 0, sim.Ticks.Count, finalState, dupEvents, outMaskDelta, ovCompleted, ovInterrupted, diags, jumps));
            topDiagnostics.AddRange(diags);
            topJumps.AddRange(jumps);
        }

        return new AnimVerificationReport
        {
            Ok = topDiagnostics.Count == 0 && charResults.All(static c => c.Ok),
            PackageDirectory = pkgDir,
            ManifestPath = manifestPath,
            Characters = charResults,
            Diagnostics = topDiagnostics,
            JumpTargets = topJumps,
            RecordedTicks = recordedTicks,
        };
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

        return Run(controllers, libraries, script, overrides, bindings, clipMeta, options);
    }
}
