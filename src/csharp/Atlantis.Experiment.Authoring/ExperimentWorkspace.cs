using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using Atlantis.Rules.Core;

namespace Atlantis.Experiment.Authoring;

// Single-writer offline immutable snapshot workspace shared by Atlantis.Experiment.Cli and Atlantis.Mcp.
public sealed class ExperimentWorkspace
{
    private const string ManifestFile = "workspace_manifest.json";
    private const string ActiveFile = "active_version.json";
    private const string LedgerFile = "ledger.jsonl";
    private const string LockFile = "workspace.lock";

    private static readonly string[] ForbiddenPublishedBinaries =
    {
        "Atlantis.Ui.Authoring.dll",
        "Atlantis.Ui.Cli.dll",
        "Atlantis.Animation.Authoring.dll",
        "Atlantis.Animation.Cli.dll",
        "Atlantis.Vfx.Authoring.dll",
        "Atlantis.Vfx.Cli.dll",
        "Atlantis.Experiment.Authoring.dll",
        "Atlantis.Experiment.Cli.dll",
        "Atlantis.WebExport.Authoring.dll",
        "Atlantis.PrototypeBridge.dll",
    };

    private readonly string _root;

    public ExperimentWorkspace(string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot)) throw new ArgumentException("workspaceRoot is required.", nameof(workspaceRoot));
        _root = Path.GetFullPath(workspaceRoot);
    }

    public string WorkspaceRoot => _root;

    public static WorkspaceResult<WorkspaceStatus> Init(string sourceProjectDir, string workspaceDir)
    {
        string src = Path.GetFullPath(sourceProjectDir);
        string dst = Path.GetFullPath(workspaceDir);
        if (!File.Exists(Path.Combine(src, "atlantis.project.json")))
            return WorkspaceResult<WorkspaceStatus>.Fail("EX_INVALID_SOURCE", $"atlantis.project.json not found in '{src}'.");
        if (Directory.Exists(dst) && Directory.EnumerateFileSystemEntries(dst).Any())
            return WorkspaceResult<WorkspaceStatus>.Fail("EX_WORKSPACE_NOT_EMPTY", $"Workspace directory '{dst}' already exists and is non-empty.");

        Directory.CreateDirectory(dst);
        Directory.CreateDirectory(Path.Combine(dst, "versions"));
        Directory.CreateDirectory(Path.Combine(dst, "candidates"));

        // Auto-discover project name, entry scene, protection, schedule/wave, components, and optional replay (Spec 0351 R2).
        string projectName = Path.GetFileName(src);
        string? entryScene = null;
        using (JsonDocument projDoc = JsonDocument.Parse(WorkspaceIO.ReadTextShared(Path.Combine(src, "atlantis.project.json"))))
        {
            if (projDoc.RootElement.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nameEl.GetString()))
                projectName = nameEl.GetString()!;
            if (projDoc.RootElement.TryGetProperty("entryScene", out JsonElement sceneEl) && sceneEl.ValueKind == JsonValueKind.String)
                entryScene = sceneEl.GetString()?.Replace('\\', '/');
        }

        string sceneRel = entryScene ?? DiscoverFirstRelative(src, "assets/scenes", "*.scene.txt") ?? "assets/scenes/tidefront_level.scene.txt";
        string protRel = DiscoverFirstRelative(src, "gameplay/protection", "baseline.protection.json")
            ?? DiscoverFirstRelative(src, "gameplay/protection", "*.protection.json")
            ?? "gameplay/protection/baseline.protection.json";
        string waveRel = DiscoverFirstRelative(src, "gameplay/waves", "baseline.waves.json")
            ?? DiscoverFirstRelative(src, "gameplay/schedules", "baseline.schedule.json")
            ?? DiscoverFirstRelative(src, "gameplay/waves", "*.waves.json")
            ?? DiscoverFirstRelative(src, "gameplay/schedules", "*.schedule.json")
            ?? "gameplay/waves/baseline.waves.json";

        if (!File.Exists(Path.Combine(src, sceneRel)))
            return WorkspaceResult<WorkspaceStatus>.Fail("EX_INVALID_SOURCE", $"Entry scene '{sceneRel}' not found in '{src}'.");
        if (!File.Exists(Path.Combine(src, protRel)))
            return WorkspaceResult<WorkspaceStatus>.Fail("EX_INVALID_SOURCE", $"Protection policy '{protRel}' not found in '{src}'.");
        if (!File.Exists(Path.Combine(src, waveRel)))
            return WorkspaceResult<WorkspaceStatus>.Fail("EX_INVALID_SOURCE", $"Schedule/wave data '{waveRel}' not found in '{src}'.");

        WaveDocument waves;
        ProtectionDocument prot;
        try
        {
            waves = WavePatchValidator.LoadWaves(Path.Combine(src, waveRel));
            prot = WavePatchValidator.LoadProtection(Path.Combine(src, protRel));
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or FormatException)
        {
            return WorkspaceResult<WorkspaceStatus>.Fail("EX_INVALID_RULES_DOC", ex.Message);
        }

        string compRel = $"gameplay/scenes/{prot.SceneGuid}.components.json";
        if (!File.Exists(Path.Combine(src, compRel)))
            compRel = DiscoverFirstRelative(src, "gameplay/scenes", "*.components.json") ?? compRel;
        if (!File.Exists(Path.Combine(src, compRel)))
            return WorkspaceResult<WorkspaceStatus>.Fail("EX_INVALID_SOURCE", $"Components sidecar '{compRel}' not found in '{src}'.");

        string replayRel = DiscoverFirstRelative(src, "replays", "*.atlantis-replay.jsonl") ?? "";

        string v1Dir = Path.Combine(dst, "versions", "v0001");
        WorkspaceIO.CopyProjectTree(src, v1Dir);
        string[] dataRelPaths = { waveRel, sceneRel, compRel, protRel };
        var (frozenTemplate, templateDigest) = WorkspaceIO.CaptureFrozenTemplateFiles(v1Dir, dataRelPaths);
        SnapshotDigest digest = ComputeSnapshotDigest(v1Dir, waveRel, sceneRel, compRel, protRel, waves.HandlerRegistryVersion, prot.PolicyVersion);
        WorkspaceIO.WriteJsonAtomic(Path.Combine(v1Dir, "snapshot_digest.json"), digest);

        var manifest = new WorkspaceManifest(
            WorkspaceManifest.SchemaId, projectName, src, prot.SceneGuid,
            sceneRel, compRel, waveRel, protRel, replayRel,
            waves.HandlerRegistryVersion, prot.PolicyVersion,
            frozenTemplate, templateDigest);
        WorkspaceIO.WriteJsonAtomic(Path.Combine(dst, ManifestFile), manifest);

        string receiptId = "rcpt_v0001_init";
        var active = new ActiveVersionPointer(
            1, "versions/v0001", digest.ContentDigest,
            digest.WaveSha256, digest.SceneSha256, digest.ComponentsSha256, digest.ProtectionSha256,
            receiptId, "ACTIVE_VERIFIED");
        WorkspaceIO.WriteJsonAtomic(Path.Combine(dst, ActiveFile), active);

        var initEntry = new LedgerEntry(1, "init", digest.ContentDigest, 1, "init", "system", receiptId, 0, Array.Empty<string>());
        WorkspaceIO.WriteTextAtomic(Path.Combine(dst, LedgerFile), JsonSerializer.Serialize(initEntry, WorkspaceIO.CompactJsonOpts) + "\n");

        return new ExperimentWorkspace(dst).GetStatus();
    }

    public WorkspaceResult<WorkspaceStatus> GetStatus()
    {
        var open = OpenAndVerifyWorkspace();
        if (!open.Ok) return WorkspaceResult<WorkspaceStatus>.Fail(open.Code, open.Message, open.FieldPath);

        var (_, active, ledger) = open.Data;
        int versions = Directory.GetDirectories(Path.Combine(_root, "versions"), "v*").Count(static d => !d.EndsWith(".staging", StringComparison.OrdinalIgnoreCase));
        int cands = Directory.Exists(Path.Combine(_root, "candidates")) ? Directory.GetDirectories(Path.Combine(_root, "candidates")).Length : 0;
        return WorkspaceResult<WorkspaceStatus>.Success(new WorkspaceStatus(_root, active, versions, cands, ledger.Count));
    }

    // Resolves a read-only snapshot directory and sealed provenance for active version, historical version, or candidate export.
    public WorkspaceResult<WorkspaceSnapshotContext> ResolveSnapshotForExport(int? version = null, string? candidateId = null)
    {
        if (version.HasValue && !string.IsNullOrWhiteSpace(candidateId))
            return WorkspaceResult<WorkspaceSnapshotContext>.Fail("EX_INVALID_ARGS", "Specify at most one of --version or --candidate.");

        var open = OpenAndVerifyWorkspace();
        if (!open.Ok) return WorkspaceResult<WorkspaceSnapshotContext>.Fail(open.Code, open.Message, open.FieldPath);
        var (m, active, ledger) = open.Data;

        if (!string.IsNullOrWhiteSpace(candidateId))
        {
            string candDir = Path.Combine(_root, "candidates", candidateId);
            string cmPath = Path.Combine(candDir, "candidate_manifest.json");
            if (!File.Exists(cmPath))
                return WorkspaceResult<WorkspaceSnapshotContext>.Fail("EX_CANDIDATE_NOT_FOUND", $"Candidate '{candidateId}' not found.");
            CandidateManifest cm = WorkspaceIO.ReadJsonShared<CandidateManifest>(cmPath);
            return WorkspaceResult<WorkspaceSnapshotContext>.Success(new WorkspaceSnapshotContext(
                "workspace_candidate", candDir, m, cm.BaseVersion, cm.CandidateId, cm.CandidateDigest,
                cm.WaveSha256, cm.SceneSha256, cm.ComponentsSha256, cm.ProtectionSha256));
        }

        if (version.HasValue)
        {
            string vDir = Path.Combine(_root, "versions", $"v{version.Value:D4}");
            string sdPath = Path.Combine(vDir, "snapshot_digest.json");
            if (version.Value < 1 || !File.Exists(sdPath))
                return WorkspaceResult<WorkspaceSnapshotContext>.Fail("EX_VERSION_NOT_FOUND", $"Version v{version.Value:D4} not found.");
            LedgerEntry? verEntry = ledger.FirstOrDefault(e => e.Version == version.Value);
            if (verEntry is null)
                return WorkspaceResult<WorkspaceSnapshotContext>.Fail("EX_ACTIVE_CORRUPTED", $"Version v{version.Value:D4} has no matching ledger record.");
            var verified = VerifyCommittedVersionOnDisk(m, version.Value, verEntry.PayloadDigest);
            if (!verified.Ok)
                return WorkspaceResult<WorkspaceSnapshotContext>.Fail(verified.Code, verified.Message, verified.FieldPath);
            SnapshotDigest sd = verified.Data!;
            return WorkspaceResult<WorkspaceSnapshotContext>.Success(new WorkspaceSnapshotContext(
                "workspace_version", vDir, m, version.Value, null, sd.ContentDigest,
                sd.WaveSha256, sd.SceneSha256, sd.ComponentsSha256, sd.ProtectionSha256));
        }

        return WorkspaceResult<WorkspaceSnapshotContext>.Success(new WorkspaceSnapshotContext(
            "workspace_active", ResolveActiveDir(active), m, active.ActiveVersion, null, active.ContentDigest,
            active.WaveSha256, active.SceneSha256, active.ComponentsSha256, active.ProtectionSha256));
    }

    // Lists all materialized candidate manifests sorted deterministically by candidateId for headless review UIs.
    public WorkspaceResult<IReadOnlyList<CandidateManifest>> ListCandidates()
    {
        var open = OpenAndVerifyWorkspace();
        if (!open.Ok) return WorkspaceResult<IReadOnlyList<CandidateManifest>>.Fail(open.Code, open.Message, open.FieldPath);

        string candsRoot = Path.Combine(_root, "candidates");
        if (!Directory.Exists(candsRoot))
            return WorkspaceResult<IReadOnlyList<CandidateManifest>>.Success(Array.Empty<CandidateManifest>());

        var list = new List<CandidateManifest>();
        foreach (string dir in Directory.GetDirectories(candsRoot).OrderBy(static d => d, StringComparer.Ordinal))
        {
            string cmPath = Path.Combine(dir, "candidate_manifest.json");
            if (File.Exists(cmPath))
                list.Add(WorkspaceIO.ReadJsonShared<CandidateManifest>(cmPath));
        }
        return WorkspaceResult<IReadOnlyList<CandidateManifest>>.Success(list);
    }

    // Returns chronological ledger entries (init, accept, human_edit, rollback) for workspace history display.
    public WorkspaceResult<IReadOnlyList<LedgerEntry>> ListLedgerEntries()
    {
        var open = OpenAndVerifyWorkspace();
        if (!open.Ok) return WorkspaceResult<IReadOnlyList<LedgerEntry>>.Fail(open.Code, open.Message, open.FieldPath);
        return WorkspaceResult<IReadOnlyList<LedgerEntry>>.Success(open.Data.Ledger);
    }

    // Computes pre-flight schedule pulse/breather occupancy and optional stale-base rebase diff (Spec 0351 R3).
    public WorkspaceResult<WorkspaceDiagnosticsReport> DiagnoseWorkspace(int? sinceVersion = null, string? candidateId = null)
    {
        var open = OpenAndVerifyWorkspace();
        if (!open.Ok) return WorkspaceResult<WorkspaceDiagnosticsReport>.Fail(open.Code, open.Message, open.FieldPath);
        var (_, active, ledger) = open.Data;

        var resolved = ResolveSnapshotForExport(candidateId: candidateId);
        if (!resolved.Ok)
            return WorkspaceResult<WorkspaceDiagnosticsReport>.Fail(resolved.Code, resolved.Message, resolved.FieldPath);

        WorkspaceSnapshotContext ctx = resolved.Data!;
        ProtectionDocument prot = WavePatchValidator.LoadProtection(Path.Combine(ctx.SnapshotDir, ctx.Manifest.ProtectionRelativePath));
        WaveDocument waves = WavePatchValidator.LoadWaves(Path.Combine(ctx.SnapshotDir, ctx.Manifest.WaveRelativePath));
        RuleScheduleAnalysis analysis = RuleScheduleAnalyzer.Analyze(waves.ToRuleSchedule(), prot.ToRuleProtection().EditableWindow);

        int? rebaseFrom = sinceVersion;
        if (!rebaseFrom.HasValue && candidateId is not null && ctx.BaseVersion < active.ActiveVersion)
            rebaseFrom = ctx.BaseVersion;

        RuleRebaseSummary? rebaseDiff = null;
        if (rebaseFrom.HasValue)
        {
            if (rebaseFrom.Value < 1 || rebaseFrom.Value > active.ActiveVersion)
                return WorkspaceResult<WorkspaceDiagnosticsReport>.Fail("EX_VERSION_NOT_FOUND",
                    $"sinceVersion={rebaseFrom.Value} outside [1, {active.ActiveVersion}].", "sinceVersion");
            rebaseDiff = BuildRebaseSummary(ctx.Manifest, ledger, rebaseFrom.Value, active.ActiveVersion);
        }

        return WorkspaceResult<WorkspaceDiagnosticsReport>.Success(new WorkspaceDiagnosticsReport(
            active.ActiveVersion, ctx.SourceKind, ctx.CandidateId, analysis, rebaseDiff));
    }

    // Runs deterministic playtest triage and persists candidates/cand_<id>/playtest_triage.json without mutating digests (Spec 0353 R1-R2).
    public WorkspaceResult<PlaytestTriageReport> EvaluatePlaytest(
        string? candidateId = null,
        PlaytestSpec? spec = null,
        string? traceReportPath = null)
    {
        var open = OpenAndVerifyWorkspace();
        if (!open.Ok) return WorkspaceResult<PlaytestTriageReport>.Fail(open.Code, open.Message, open.FieldPath);
        ActiveVersionPointer active = open.Data.Active;

        var resolved = ResolveSnapshotForExport(candidateId: candidateId);
        if (!resolved.Ok)
            return WorkspaceResult<PlaytestTriageReport>.Fail(resolved.Code, resolved.Message, resolved.FieldPath);

        WorkspaceSnapshotContext ctx = resolved.Data!;
        IReadOnlyDictionary<string, System.Numerics.Vector3>? expectedLocked = BuildExpectedLockedWorldPositions(ctx, active);
        var eval = PlaytestTriageEngine.Evaluate(ctx, active.ActiveVersion, active.ContentDigest, spec, traceReportPath, expectedLocked);
        if (!eval.Ok) return eval;

        PlaytestTriageReport report = eval.Data!;
        if (!string.IsNullOrWhiteSpace(candidateId))
        {
            string triagePath = Path.Combine(_root, "candidates", candidateId, "playtest_triage.json");
            WorkspaceIO.WriteJsonAtomic(triagePath, report);
        }
        return WorkspaceResult<PlaytestTriageReport>.Success(report);
    }

    // Reads a candidate's cached playtest_triage.json if present without re-running evaluation.
    public PlaytestTriageReport? LoadCachedPlaytestTriage(string candidateId)
    {
        string triagePath = Path.Combine(_root, "candidates", candidateId, "playtest_triage.json");
        return File.Exists(triagePath) ? WorkspaceIO.ReadJsonShared<PlaytestTriageReport>(triagePath) : null;
    }

    // Synthesizes a new isolated PENDING candidate repairing localized playtest anomalies strictly through ProposeCombinedPatch (Spec 0353 R3).
    public WorkspaceResult<CandidateManifest> ProposeAutoRepairCandidate(string sourceCandidateId, PlaytestSpec? spec = null)
    {
        var open = OpenAndVerifyWorkspace();
        if (!open.Ok) return WorkspaceResult<CandidateManifest>.Fail(open.Code, open.Message, open.FieldPath);
        var (_, active, ledger) = open.Data;

        var resolved = ResolveSnapshotForExport(candidateId: sourceCandidateId);
        if (!resolved.Ok)
            return WorkspaceResult<CandidateManifest>.Fail(resolved.Code, resolved.Message, resolved.FieldPath);

        WorkspaceSnapshotContext ctx = resolved.Data!;
        if (ctx.BaseVersion != active.ActiveVersion)
        {
            string hint = BuildCompactRebaseHint(ledger, ctx.BaseVersion, active.ActiveVersion);
            return WorkspaceResult<CandidateManifest>.Fail("EX_STALE_BASE_VERSION",
                $"Cannot auto-repair stale candidate '{sourceCandidateId}' (base v{ctx.BaseVersion} != active v{active.ActiveVersion}).{hint}", "baseVersion");
        }

        // Never overwrite source candidate's cached playtest_triage.json during auto-repair; honor cached runtime failures (M06).
        PlaytestTriageReport? cachedSource = LoadCachedPlaytestTriage(sourceCandidateId);
        bool hasUnresolvedRuntimeFailure = cachedSource is not null
            && string.Equals(cachedSource.ContentDigest, ctx.ContentDigest, StringComparison.Ordinal)
            && cachedSource.Anomalies.Any(static a => a.Category == "runtime_trace" && a.Severity == "error");

        IReadOnlyDictionary<string, System.Numerics.Vector3>? expectedLocked = BuildExpectedLockedWorldPositions(ctx, active);
        var eval = PlaytestTriageEngine.Evaluate(ctx, active.ActiveVersion, active.ContentDigest, spec, expectedLockedWorldPos: expectedLocked);
        if (!eval.Ok)
            return WorkspaceResult<CandidateManifest>.Fail(eval.Code, eval.Message, eval.FieldPath);

        PlaytestTriageReport report = eval.Data!;
        if (report.Verdict == "PASS")
        {
            if (hasUnresolvedRuntimeFailure)
                return WorkspaceResult<CandidateManifest>.Fail("EX_REPAIR_INFEASIBLE",
                    $"Candidate '{sourceCandidateId}' has an unresolved runtime trace failure that cannot be auto-repaired without a new passing trace.");
            return WorkspaceResult<CandidateManifest>.Fail("NO_EFFECTIVE_CHANGE", $"Candidate '{sourceCandidateId}' already passes playtest spec.");
        }

        ProtectionDocument prot = WavePatchValidator.LoadProtection(Path.Combine(ctx.SnapshotDir, ctx.Manifest.ProtectionRelativePath));
        WaveDocument waves = WavePatchValidator.LoadWaves(Path.Combine(ctx.SnapshotDir, ctx.Manifest.WaveRelativePath));
        SceneSourceDocument scene = SceneSourceDocument.Load(Path.Combine(ctx.SnapshotDir, ctx.Manifest.SceneRelativePath));
        PlaytestSpec effectiveSpec = spec ?? PlaytestSpec.CreateDefault(prot, waves);

        var synth = PlaytestTriageEngine.SynthesizeBoundedRepair(waves, scene, prot, effectiveSpec, report.Anomalies);
        if (!synth.Ok)
            return WorkspaceResult<CandidateManifest>.Fail(synth.Code, synth.Message, synth.FieldPath, synth.ConflictTick, synth.ConflictEntity);

        // Merge any non-anomalous edits already present on sourceCandidateId field-by-field so repair preserves untouched TRS fields (M07).
        string activeDir = ResolveActiveDir(active);
        WaveDocument activeWaves = WavePatchValidator.LoadWaves(Path.Combine(activeDir, ctx.Manifest.WaveRelativePath));
        SceneSourceDocument activeScene = SceneSourceDocument.Load(Path.Combine(activeDir, ctx.Manifest.SceneRelativePath));

        var finalMovesById = new Dictionary<string, WavePatchMove>(StringComparer.Ordinal);
        var activeWaveMap = activeWaves.Spawns.ToDictionary(static s => s.SpawnId, StringComparer.Ordinal);
        foreach (WaveSpawnItem cs in waves.Spawns)
        {
            if (activeWaveMap.TryGetValue(cs.SpawnId, out WaveSpawnItem? asw) && (asw.AtTick != cs.AtTick || asw.GroupId != cs.GroupId))
                finalMovesById[cs.SpawnId] = new WavePatchMove(cs.SpawnId, cs.AtTick, cs.GroupId);
        }
        foreach (WavePatchMove mv in synth.Data!.WaveMoves)
        {
            if (activeWaveMap.TryGetValue(mv.SpawnId, out WaveSpawnItem? asw)
                && asw.AtTick == mv.AtTick
                && string.Equals(asw.GroupId, string.IsNullOrWhiteSpace(mv.GroupId) ? asw.GroupId : mv.GroupId, StringComparison.Ordinal))
                finalMovesById.Remove(mv.SpawnId);
            else
                finalMovesById[mv.SpawnId] = mv;
        }

        var finalEditsByGuid = new Dictionary<string, SceneEntityEdit>(StringComparer.OrdinalIgnoreCase);
        foreach (SceneNodeView cn in scene.Nodes)
        {
            if (!activeScene.TryGetByGuid(cn.Guid, out SceneNodeView? an) || an is null) continue;
            float[]? dPos = SceneSourceDocument.VecEqual(an.Position, cn.Position) ? null : cn.Position;
            float[]? dRot = SceneSourceDocument.VecEqual(an.Rotation, cn.Rotation) ? null : cn.Rotation;
            float[]? dScl = SceneSourceDocument.VecEqual(an.Scale, cn.Scale) ? null : cn.Scale;
            if (dPos is not null || dRot is not null || dScl is not null)
            {
                string g = cn.Guid.ToString().ToLowerInvariant();
                finalEditsByGuid[g] = new SceneEntityEdit(g, dPos, dRot, dScl);
            }
        }
        foreach (SceneEntityEdit ed in synth.Data.SceneEdits)
        {
            string g = ed.EntityGuid.ToLowerInvariant();
            if (!activeScene.TryGetByGuid(Atlantis.Gameplay.EntityGuid.Parse(g), out SceneNodeView? an) || an is null)
            {
                finalEditsByGuid[g] = ed;
                continue;
            }
            finalEditsByGuid.TryGetValue(g, out SceneEntityEdit? priorEdit);
            float[] mergedPos = ed.Position ?? priorEdit?.Position ?? an.Position;
            float[] mergedRot = ed.Rotation ?? priorEdit?.Rotation ?? an.Rotation;
            float[] mergedScl = ed.Scale ?? priorEdit?.Scale ?? an.Scale;
            float[]? dPos = SceneSourceDocument.VecEqual(an.Position, mergedPos) ? null : mergedPos;
            float[]? dRot = SceneSourceDocument.VecEqual(an.Rotation, mergedRot) ? null : mergedRot;
            float[]? dScl = SceneSourceDocument.VecEqual(an.Scale, mergedScl) ? null : mergedScl;
            if (dPos is null && dRot is null && dScl is null)
                finalEditsByGuid.Remove(g);
            else
                finalEditsByGuid[g] = new SceneEntityEdit(g, dPos, dRot, dScl);
        }

        WavePatchRequest? waveReq = finalMovesById.Count > 0
            ? new WavePatchRequest(active.ActiveVersion, prot.EditableWindow.WaveId, finalMovesById.Values.OrderBy(static m => m.SpawnId, StringComparer.Ordinal).ToList())
            : null;
        ScenePatchRequest? sceneReq = finalEditsByGuid.Count > 0
            ? new ScenePatchRequest(active.ActiveVersion, finalEditsByGuid.Values.OrderBy(static e => e.EntityGuid, StringComparer.OrdinalIgnoreCase).ToList())
            : null;

        return ProposeCombinedPatch(active.ActiveVersion, waveReq, sceneReq);
    }

    public WorkspaceResult<ScopeDescription> DescribeScope()
    {
        var open = OpenAndVerifyWorkspace();
        if (!open.Ok) return WorkspaceResult<ScopeDescription>.Fail(open.Code, open.Message, open.FieldPath);
        var (m, active, _) = open.Data;

        string vDir = ResolveActiveDir(active);
        ProtectionDocument prot = WavePatchValidator.LoadProtection(Path.Combine(vDir, m.ProtectionRelativePath));
        WaveDocument waves = WavePatchValidator.LoadWaves(Path.Combine(vDir, m.WaveRelativePath));

        List<string> winIds = waves.Spawns
            .Where(s => s.WaveId == prot.EditableWindow.WaveId && s.AtTick >= prot.EditableWindow.StartTick && s.AtTick < prot.EditableWindow.EndTick)
            .Select(static s => s.SpawnId)
            .ToList();

        return WorkspaceResult<ScopeDescription>.Success(new ScopeDescription(
            active.ActiveVersion,
            active.ContentDigest,
            prot.EditableWindow.WaveId,
            prot.EditableWindow.StartTick,
            prot.EditableWindow.EndTick,
            prot.ProtectedWaveIds,
            prot.ProtectedEntities.Select(static p => $"{p.Label}:{p.EntityGuid}").ToList(),
            prot.WritableEntities.Select(static w => $"{w.Label}:{w.EntityGuid}").ToList(),
            winIds));
    }

    public WorkspaceResult<CandidateManifest> ProposeWavePatch(WavePatchRequest request) =>
        ProposeCombinedPatch(request.BaseVersion, request, null);

    public WorkspaceResult<CandidateManifest> ProposeScenePatch(ScenePatchRequest request) =>
        ProposeCombinedPatch(request.BaseVersion, null, request);

    public WorkspaceResult<CandidateManifest> ProposeCombinedPatch(int baseVersion, WavePatchRequest? waveReq, ScenePatchRequest? sceneReq)
    {
        if (waveReq is null && sceneReq is null)
            return WorkspaceResult<CandidateManifest>.Fail("NO_EFFECTIVE_CHANGE", "At least one wave or scene patch is required.");
        if (waveReq is not null && waveReq.BaseVersion != baseVersion)
            return WorkspaceResult<CandidateManifest>.Fail("EX_STALE_BASE_VERSION",
                $"Nested wavePatch.baseVersion={waveReq.BaseVersion} conflicts with combined baseVersion={baseVersion}.", "wavePatch.baseVersion");
        if (sceneReq is not null && sceneReq.BaseVersion != baseVersion)
            return WorkspaceResult<CandidateManifest>.Fail("EX_STALE_BASE_VERSION",
                $"Nested scenePatch.baseVersion={sceneReq.BaseVersion} conflicts with combined baseVersion={baseVersion}.", "scenePatch.baseVersion");

        var open = OpenAndVerifyWorkspace();
        if (!open.Ok) return WorkspaceResult<CandidateManifest>.Fail(open.Code, open.Message, open.FieldPath);
        var (m, active, ledger) = open.Data;
        if (baseVersion != active.ActiveVersion)
        {
            string hint = BuildCompactRebaseHint(ledger, baseVersion, active.ActiveVersion);
            return WorkspaceResult<CandidateManifest>.Fail("EX_STALE_BASE_VERSION",
                $"Proposal baseVersion={baseVersion} does not match activeVersion={active.ActiveVersion}.{hint}", "baseVersion");
        }

        string baseDir = ResolveActiveDir(active);
        ProtectionDocument prot = WavePatchValidator.LoadProtection(Path.Combine(baseDir, m.ProtectionRelativePath));
        WaveDocument waves = WavePatchValidator.LoadWaves(Path.Combine(baseDir, m.WaveRelativePath));
        SceneSourceDocument scene = SceneSourceDocument.Load(Path.Combine(baseDir, m.SceneRelativePath));

        string? nextWaveJson = null;
        string? nextSceneText = null;
        var touched = new List<string>();
        var summaries = new List<string>();

        if (waveReq is not null)
        {
            var wr = WavePatchValidator.ApplyWavePatch(waves, prot, waveReq);
            if (!wr.Ok) return WorkspaceResult<CandidateManifest>.Fail(wr.Code, wr.Message, wr.FieldPath, wr.ConflictTick, wr.ConflictEntity);
            nextWaveJson = wr.Data.CanonicalJson;
            touched.AddRange(wr.Data.TouchedTargets);
            summaries.Add(wr.Data.Summary);
        }

        if (sceneReq is not null)
        {
            var sr = ScenePatchValidator.ApplyScenePatch(scene, prot, sceneReq);
            if (!sr.Ok) return WorkspaceResult<CandidateManifest>.Fail(sr.Code, sr.Message, sr.FieldPath, sr.ConflictTick, sr.ConflictEntity);
            nextSceneText = sr.Data.SceneText;
            touched.AddRange(sr.Data.TouchedTargets);
            summaries.Add(sr.Data.Summary);
        }

        // Materialize candidate inside isolated directory without mutating versions/ or read-only source.
        string candId = $"cand_{Guid.NewGuid():N}"[..17];
        string candDir = Path.Combine(_root, "candidates", candId);
        WorkspaceIO.CopyProjectTree(baseDir, candDir);
        if (nextWaveJson is not null) WorkspaceIO.WriteTextAtomic(Path.Combine(candDir, m.WaveRelativePath), nextWaveJson);
        if (nextSceneText is not null) WorkspaceIO.WriteTextAtomic(Path.Combine(candDir, m.SceneRelativePath), nextSceneText);

        SnapshotDigest candDigest = ComputeSnapshotDigest(candDir, m.WaveRelativePath, m.SceneRelativePath, m.ComponentsRelativePath, m.ProtectionRelativePath, waves.HandlerRegistryVersion, prot.PolicyVersion);
        var candManifest = new CandidateManifest(
            candId, active.ActiveVersion, active.ContentDigest, candDigest.ContentDigest,
            candDigest.WaveSha256, candDigest.SceneSha256, candDigest.ComponentsSha256, candDigest.ProtectionSha256,
            touched, string.Join(" + ", summaries), "PENDING");
        WorkspaceIO.WriteJsonAtomic(Path.Combine(candDir, "candidate_manifest.json"), candManifest);
        return WorkspaceResult<CandidateManifest>.Success(candManifest, "Candidate proposed.");
    }

    // Records an oracle verification receipt bound to the candidate's data digest AND frozen template closure.
    public WorkspaceResult<VerificationReceipt> RecordVerification(string candidateId, string verdict, int oracleExitCode, string detail, string oracleSha256 = "manual")
    {
        var open = OpenAndVerifyWorkspace();
        if (!open.Ok) return WorkspaceResult<VerificationReceipt>.Fail(open.Code, open.Message, open.FieldPath);
        var (m, _, ledger) = open.Data;

        string candDir = Path.Combine(_root, "candidates", candidateId);
        string cmPath = Path.Combine(candDir, "candidate_manifest.json");
        if (!File.Exists(cmPath))
            return WorkspaceResult<VerificationReceipt>.Fail("EX_CANDIDATE_NOT_FOUND", $"Candidate '{candidateId}' not found.");

        CandidateManifest cm = WorkspaceIO.ReadJsonShared<CandidateManifest>(cmPath);
        LedgerEntry? baseEntry = ledger.FirstOrDefault(e => e.Version == cm.BaseVersion);
        if (baseEntry is null || !string.Equals(baseEntry.PayloadDigest, cm.BaseDigest, StringComparison.Ordinal))
            return WorkspaceResult<VerificationReceipt>.Fail("EX_ACTIVE_CORRUPTED", $"Candidate base v{cm.BaseVersion:D4} does not match ledger.");
        var baseCheck = VerifyCommittedVersionOnDisk(m, cm.BaseVersion, cm.BaseDigest);
        if (!baseCheck.Ok) return WorkspaceResult<VerificationReceipt>.Fail(baseCheck.Code, baseCheck.Message, baseCheck.FieldPath);

        if (!WorkspaceIO.VerifyFrozenTemplateFiles(candDir, m.FrozenTemplateFiles, DataRelPaths(m), out string? tplErr))
            return WorkspaceResult<VerificationReceipt>.Fail("EX_UNVERIFIED_OR_TAMPERED", $"Candidate project template tampered: {tplErr}");

        SnapshotDigest actual = ComputeSnapshotDigest(candDir, m.WaveRelativePath, m.SceneRelativePath, m.ComponentsRelativePath, m.ProtectionRelativePath, m.HandlerRegistryVersion, m.PolicyVersion);
        if (actual.ContentDigest != cm.CandidateDigest)
            return WorkspaceResult<VerificationReceipt>.Fail("EX_UNVERIFIED_OR_TAMPERED", "Candidate files modified before verification receipt could be sealed.");

        var receipt = new VerificationReceipt(candidateId, cm.BaseDigest, cm.CandidateDigest, verdict.ToUpperInvariant(), oracleExitCode, detail, oracleSha256);
        WorkspaceIO.WriteJsonAtomic(Path.Combine(candDir, "verification_receipt.json"), receipt);
        WorkspaceIO.WriteJsonAtomic(cmPath, cm with { VerificationStatus = receipt.Verdict });
        return WorkspaceResult<VerificationReceipt>.Success(receipt);
    }

    // Executes TidefrontOracle against the isolated candidate and seals a digest-bound verification receipt.
    public WorkspaceResult<VerificationReceipt> VerifyCandidateWithOracle(string candidateId, string oracleDllPath)
    {
        var open = OpenAndVerifyWorkspace();
        if (!open.Ok) return WorkspaceResult<VerificationReceipt>.Fail(open.Code, open.Message, open.FieldPath);
        var (m, _, ledger) = open.Data;

        string candDir = Path.Combine(_root, "candidates", candidateId);
        if (!File.Exists(Path.Combine(candDir, "candidate_manifest.json")))
            return WorkspaceResult<VerificationReceipt>.Fail("EX_CANDIDATE_NOT_FOUND", $"Candidate '{candidateId}' not found.");
        if (!File.Exists(oracleDllPath))
            return WorkspaceResult<VerificationReceipt>.Fail("EX_ORACLE_NOT_FOUND", $"TidefrontOracle DLL not found at '{oracleDllPath}'.");

        CandidateManifest cm = WorkspaceIO.ReadJsonShared<CandidateManifest>(Path.Combine(candDir, "candidate_manifest.json"));
        LedgerEntry? baseEntry = ledger.FirstOrDefault(e => e.Version == cm.BaseVersion);
        if (baseEntry is null || !string.Equals(baseEntry.PayloadDigest, cm.BaseDigest, StringComparison.Ordinal))
            return WorkspaceResult<VerificationReceipt>.Fail("EX_ACTIVE_CORRUPTED",
                $"Candidate base v{cm.BaseVersion:D4} digest does not match ledger record.");

        var baseCheckBefore = VerifyCommittedVersionOnDisk(m, cm.BaseVersion, cm.BaseDigest);
        if (!baseCheckBefore.Ok)
            return WorkspaceResult<VerificationReceipt>.Fail(baseCheckBefore.Code, baseCheckBefore.Message, baseCheckBefore.FieldPath);

        string baseDir = Path.Combine(_root, "versions", $"v{cm.BaseVersion:D4}");
        string oracleSha = WorkspaceIO.Sha256File(oracleDllPath);

        int rc = RunChild("dotnet", new[]
        {
            oracleDllPath, "verify-candidate",
            "--baseline-dir", baseDir,
            "--candidate-dir", candDir,
            "--request-key", candidateId,
        }, Path.GetDirectoryName(oracleDllPath)!, clearSdkRoot: false, out string output);

        // Re-verify baseline snapshot after Oracle exits to reject concurrent mid-verify drift.
        var baseCheckAfter = VerifyCommittedVersionOnDisk(m, cm.BaseVersion, cm.BaseDigest);
        if (!baseCheckAfter.Ok)
            return WorkspaceResult<VerificationReceipt>.Fail(baseCheckAfter.Code, baseCheckAfter.Message, baseCheckAfter.FieldPath);

        string verdict = rc == 0 ? "PASS" : "FAIL";
        return RecordVerification(candidateId, verdict, rc, output.Trim(), oracleSha);
    }

    public WorkspaceResult<ActiveVersionPointer> AcceptCandidate(string candidateId, int expectedVersion, string requestKey)
    {
        if (string.IsNullOrWhiteSpace(requestKey))
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_REQUEST_KEY_REQUIRED", "requestKey is required for accept.");

        using FileStream _ = AcquireWriteLock();
        var rec = RecoverAndVerifyLocked();
        if (!rec.Ok) return WorkspaceResult<ActiveVersionPointer>.Fail(rec.Code, rec.Message, rec.FieldPath);
        var (m, active, ledger) = rec.Data;

        string candDir = Path.Combine(_root, "candidates", candidateId);
        string cmPath = Path.Combine(candDir, "candidate_manifest.json");
        if (!File.Exists(cmPath))
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_CANDIDATE_NOT_FOUND", $"Candidate '{candidateId}' not found.");
        CandidateManifest cm = WorkspaceIO.ReadJsonShared<CandidateManifest>(cmPath);

        // Durable requestKey idempotency check after crash recovery ensures active_version.json is consistent.
        LedgerEntry? prior = ledger.FirstOrDefault(e => string.Equals(e.RequestKey, requestKey, StringComparison.Ordinal));
        if (prior is not null)
        {
            if (!string.Equals(prior.PayloadDigest, cm.CandidateDigest, StringComparison.Ordinal))
                return WorkspaceResult<ActiveVersionPointer>.Fail("EX_REQUEST_CONFLICT",
                    $"Duplicate requestKey '{requestKey}' with conflicting payload digest.");
            var priorCheck = VerifyCommittedVersionOnDisk(m, prior.Version, prior.PayloadDigest);
            if (!priorCheck.Ok) return WorkspaceResult<ActiveVersionPointer>.Fail(priorCheck.Code, priorCheck.Message, priorCheck.FieldPath);
            return WorkspaceResult<ActiveVersionPointer>.Success(LoadVersionPointerFromDisk(prior.Version, prior.ReceiptId), "Idempotent replay.");
        }

        if (active.ActiveVersion != expectedVersion || cm.BaseVersion != active.ActiveVersion || cm.BaseDigest != active.ContentDigest)
        {
            string hint = BuildCompactRebaseHint(ledger, cm.BaseVersion, active.ActiveVersion);
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_STALE_BASE_VERSION",
                $"Stale base version: active=v{active.ActiveVersion} ({active.ContentDigest[..10]}), expected=v{expectedVersion}, candBase=v{cm.BaseVersion}.{hint}");
        }

        string recPath = Path.Combine(candDir, "verification_receipt.json");
        if (!File.Exists(recPath))
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_UNVERIFIED_OR_TAMPERED", "Candidate has no verification_receipt.json.");
        VerificationReceipt receipt = WorkspaceIO.ReadJsonShared<VerificationReceipt>(recPath);
        if (!WorkspaceIO.VerifyFrozenTemplateFiles(candDir, m.FrozenTemplateFiles, DataRelPaths(m), out string? tplErr))
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_UNVERIFIED_OR_TAMPERED", $"Candidate frozen project files tampered post-verify: {tplErr}");

        SnapshotDigest rehashed = ComputeSnapshotDigest(candDir, m.WaveRelativePath, m.SceneRelativePath, m.ComponentsRelativePath, m.ProtectionRelativePath, m.HandlerRegistryVersion, m.PolicyVersion);
        if (!string.Equals(receipt.CandidateId, candidateId, StringComparison.Ordinal) ||
            !string.Equals(receipt.BaseDigest, cm.BaseDigest, StringComparison.Ordinal) ||
            !string.Equals(receipt.CandidateDigest, cm.CandidateDigest, StringComparison.Ordinal) ||
            receipt.Verdict != "PASS" ||
            receipt.OracleExitCode != 0 ||
            string.IsNullOrWhiteSpace(receipt.OracleSha256) ||
            rehashed.ContentDigest != cm.CandidateDigest)
        {
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_UNVERIFIED_OR_TAMPERED",
                $"Candidate failed verification or was tampered post-verify (verdict={receipt.Verdict}, exit={receipt.OracleExitCode}, digestMatch={rehashed.ContentDigest == cm.CandidateDigest}).");
        }

        return CommitNewVersionLocked(m, active, ledger, candDir, rehashed, requestKey, "accept", "agent", cm.BaseVersion, cm.TouchedTargets);
    }

    // Trusted owner path for authorized human edits (never exposed via MCP); bumps active version and invalidates stale proposals.
    public WorkspaceResult<ActiveVersionPointer> ApplyHumanEdit(
        int expectedVersion,
        string requestKey,
        ScenePatchRequest? sceneEdits = null,
        WavePatchRequest? waveMoves = null)
    {
        if (string.IsNullOrWhiteSpace(requestKey))
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_REQUEST_KEY_REQUIRED", "requestKey is required.");
        if (sceneEdits is null && waveMoves is null)
            return WorkspaceResult<ActiveVersionPointer>.Fail("NO_EFFECTIVE_CHANGE", "Human edit requires sceneEdits or waveMoves.");
        if (sceneEdits is not null && sceneEdits.BaseVersion != expectedVersion)
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_STALE_BASE_VERSION",
                $"Nested scenePatch.baseVersion={sceneEdits.BaseVersion} conflicts with expectedVersion={expectedVersion}.", "scenePatch.baseVersion");
        if (waveMoves is not null && waveMoves.BaseVersion != expectedVersion)
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_STALE_BASE_VERSION",
                $"Nested wavePatch.baseVersion={waveMoves.BaseVersion} conflicts with expectedVersion={expectedVersion}.", "wavePatch.baseVersion");

        using FileStream _ = AcquireWriteLock();
        var rec = RecoverAndVerifyLocked();
        if (!rec.Ok) return WorkspaceResult<ActiveVersionPointer>.Fail(rec.Code, rec.Message, rec.FieldPath);
        var (m, active, ledger) = rec.Data;

        LedgerEntry? prior = ledger.FirstOrDefault(e => string.Equals(e.RequestKey, requestKey, StringComparison.Ordinal));
        int sourceVersion = prior is not null ? prior.SourceVersion : expectedVersion;
        if (prior is null && active.ActiveVersion != expectedVersion)
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_STALE_BASE_VERSION",
                $"Expected activeVersion={expectedVersion}, found {active.ActiveVersion}.");

        if (sourceVersion != active.ActiveVersion)
        {
            LedgerEntry? srcEntry = ledger.FirstOrDefault(e => e.Version == sourceVersion);
            if (srcEntry is null)
                return WorkspaceResult<ActiveVersionPointer>.Fail("EX_ACTIVE_CORRUPTED", $"Source version v{sourceVersion:D4} missing from ledger.");
            var srcCheck = VerifyCommittedVersionOnDisk(m, sourceVersion, srcEntry.PayloadDigest);
            if (!srcCheck.Ok) return WorkspaceResult<ActiveVersionPointer>.Fail(srcCheck.Code, srcCheck.Message, srcCheck.FieldPath);
        }

        string baseDir = Path.Combine(_root, "versions", $"v{sourceVersion:D4}");
        if (!Directory.Exists(baseDir))
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_STALE_BASE_VERSION", $"Base version v{sourceVersion:D4} missing.");
        ProtectionDocument prot = WavePatchValidator.LoadProtection(Path.Combine(baseDir, m.ProtectionRelativePath));
        WaveDocument waves = WavePatchValidator.LoadWaves(Path.Combine(baseDir, m.WaveRelativePath));
        SceneSourceDocument scene = SceneSourceDocument.Load(Path.Combine(baseDir, m.SceneRelativePath));

        string tmpStage = Path.Combine(_root, "versions", $"human_{Guid.NewGuid():N}.staging");
        WorkspaceIO.CopyProjectTree(baseDir, tmpStage);
        try
        {
            var touched = new List<string>();
            if (sceneEdits is not null)
            {
                var sr = ScenePatchValidator.ApplyScenePatch(scene, prot, sceneEdits, allowProtectedForHuman: true);
                if (!sr.Ok) return WorkspaceResult<ActiveVersionPointer>.Fail(sr.Code, sr.Message, sr.FieldPath, sr.ConflictTick, sr.ConflictEntity);
                WorkspaceIO.WriteTextAtomic(Path.Combine(tmpStage, m.SceneRelativePath), sr.Data.SceneText);
                touched.AddRange(sr.Data.TouchedTargets);
            }
            if (waveMoves is not null)
            {
                var wr = WavePatchValidator.ApplyWavePatch(waves, prot, waveMoves, allowProtectedForHuman: true);
                if (!wr.Ok) return WorkspaceResult<ActiveVersionPointer>.Fail(wr.Code, wr.Message, wr.FieldPath, wr.ConflictTick, wr.ConflictEntity);
                WorkspaceIO.WriteTextAtomic(Path.Combine(tmpStage, m.WaveRelativePath), wr.Data.CanonicalJson);
                touched.AddRange(wr.Data.TouchedTargets);
            }

            SnapshotDigest digest = ComputeSnapshotDigest(tmpStage, m.WaveRelativePath, m.SceneRelativePath, m.ComponentsRelativePath, m.ProtectionRelativePath, waves.HandlerRegistryVersion, prot.PolicyVersion);
            if (prior is not null)
            {
                if (prior.PayloadDigest != digest.ContentDigest)
                    return WorkspaceResult<ActiveVersionPointer>.Fail("EX_REQUEST_CONFLICT", $"Duplicate requestKey '{requestKey}' with different content.");
                var priorCheck = VerifyCommittedVersionOnDisk(m, prior.Version, prior.PayloadDigest);
                if (!priorCheck.Ok) return WorkspaceResult<ActiveVersionPointer>.Fail(priorCheck.Code, priorCheck.Message, priorCheck.FieldPath);
                return WorkspaceResult<ActiveVersionPointer>.Success(LoadVersionPointerFromDisk(prior.Version, prior.ReceiptId), "Idempotent replay.");
            }

            return CommitNewVersionLocked(m, active, ledger, tmpStage, digest, requestKey, "human_edit", "human", active.ActiveVersion, touched);
        }
        finally
        {
            try { if (Directory.Exists(tmpStage)) Directory.Delete(tmpStage, recursive: true); } catch { }
        }
    }

    // Creates a monotonic vN+1 matching targetVersion, refusing only if actual rollback diff overlaps intervening human edits.
    public WorkspaceResult<ActiveVersionPointer> RollbackTo(int targetVersion, int expectedVersion, string requestKey)
    {
        if (string.IsNullOrWhiteSpace(requestKey))
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_REQUEST_KEY_REQUIRED", "requestKey is required.");

        using FileStream _ = AcquireWriteLock();
        var rec = RecoverAndVerifyLocked();
        if (!rec.Ok) return WorkspaceResult<ActiveVersionPointer>.Fail(rec.Code, rec.Message, rec.FieldPath);
        var (m, active, ledger) = rec.Data;

        string targetDir = Path.Combine(_root, "versions", $"v{targetVersion:D4}");
        if (targetVersion < 1 || targetVersion >= active.ActiveVersion || !Directory.Exists(targetDir))
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_INVALID_ROLLBACK_TARGET",
                $"Target version v{targetVersion:D4} invalid for activeVersion=v{active.ActiveVersion:D4}.");

        LedgerEntry? targetEntry = ledger.FirstOrDefault(e => e.Version == targetVersion);
        if (targetEntry is null)
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_TARGET_CORRUPTED", $"Rollback target v{targetVersion:D4} missing from ledger.");
        var targetCheck = VerifyCommittedVersionOnDisk(m, targetVersion, targetEntry.PayloadDigest);
        if (!targetCheck.Ok)
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_TARGET_CORRUPTED",
                $"Rollback target v{targetVersion:D4} failed on-disk integrity check: {targetCheck.Message}");
        SnapshotDigest targetDigest = targetCheck.Data!;

        LedgerEntry? prior = ledger.FirstOrDefault(e => string.Equals(e.RequestKey, requestKey, StringComparison.Ordinal));
        if (prior is not null)
        {
            if (prior.PayloadDigest != targetDigest.ContentDigest)
                return WorkspaceResult<ActiveVersionPointer>.Fail("EX_REQUEST_CONFLICT", $"Duplicate requestKey '{requestKey}' with conflicting rollback target.");
            var priorCheck = VerifyCommittedVersionOnDisk(m, prior.Version, prior.PayloadDigest);
            if (!priorCheck.Ok) return WorkspaceResult<ActiveVersionPointer>.Fail(priorCheck.Code, priorCheck.Message, priorCheck.FieldPath);
            return WorkspaceResult<ActiveVersionPointer>.Success(LoadVersionPointerFromDisk(prior.Version, prior.ReceiptId));
        }

        if (active.ActiveVersion != expectedVersion)
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_STALE_BASE_VERSION",
                $"Expected activeVersion={expectedVersion}, found {active.ActiveVersion}.");
        if (targetDigest.HandlerRegistryVersion != m.HandlerRegistryVersion)
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_HANDLER_INCOMPATIBLE", "Target snapshot handler version mismatch.");

        // Compute actual target diff between active and targetVersion so restored/non-overlapping human edits are not false-rejected.
        HashSet<string> actualDiffTargets = ComputeActualDiffTargets(ResolveActiveDir(active), targetDir, m);
        var humanConflicts = ledger
            .Where(e => e.Version > targetVersion && e.Version <= active.ActiveVersion && e.Actor == "human")
            .SelectMany(static e => e.TouchedTargets)
            .Where(t => actualDiffTargets.Contains(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (humanConflicts.Count > 0)
        {
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_ROLLBACK_CONFLICT",
                $"Rollback to v{targetVersion:D4} would overwrite intervening human edits: [{string.Join(", ", humanConflicts)}].");
        }

        return CommitNewVersionLocked(m, active, ledger, targetDir, targetDigest, requestKey, "rollback", "agent", targetVersion, actualDiffTargets.ToList());
    }

    // Publishes the active snapshot via atlantis_project publish --target windows and runs relocated zero-SDK verification.
    public WorkspaceResult<PublishActiveReport> PublishActiveWindows(string outDir, string sdkRoot, bool runReplayCheck = true)
    {
        var open = OpenAndVerifyWorkspace();
        if (!open.Ok) return WorkspaceResult<PublishActiveReport>.Fail(open.Code, open.Message, open.FieldPath);
        var (m, active, _) = open.Data;
        string activeDir = ResolveActiveDir(active);

        string projectCli = Path.Combine(sdkRoot, "bin", "atlantis_project.exe");
        if (!File.Exists(projectCli))
            return WorkspaceResult<PublishActiveReport>.Fail("EX_SDK_INVALID", $"atlantis_project.exe missing at '{projectCli}'.");

        string tmpBuild = Path.Combine(Path.GetTempPath(), $"atlantis_ex_pub_{Guid.NewGuid():N}");
        string projCopy = Path.Combine(tmpBuild, "ProjectSnapshot");
        string relocRunDir = Path.Combine(tmpBuild, "RelocatedRun");
        Directory.CreateDirectory(tmpBuild);
        try
        {
            WorkspaceIO.CopyProjectTree(activeDir, projCopy);
            string absOut = Path.GetFullPath(outDir);
            int pubRc = RunChild(projectCli, new[] { "publish", "--project", projCopy, "--out", absOut, "--config", "Release", "--sdk", sdkRoot },
                tmpBuild, clearSdkRoot: false, out string pubLog);
            if (pubRc != 0)
                return WorkspaceResult<PublishActiveReport>.Fail("EX_PUBLISH_FAILED", $"atlantis_project publish failed (rc={pubRc}): {pubLog}");

            foreach (string file in Directory.EnumerateFiles(absOut, "*", SearchOption.AllDirectories))
            {
                string name = Path.GetFileName(file);
                if (ForbiddenPublishedBinaries.Contains(name, StringComparer.OrdinalIgnoreCase))
                    return WorkspaceResult<PublishActiveReport>.Fail("EX_FORBIDDEN_BINARY", $"Forbidden Authoring/CLI binary shipped: {name}");
            }

            bool provVerified = false;
            if (runReplayCheck)
            {
                // Relocate published output into an independent directory with isolated replay copy before executing.
                WorkspaceIO.CopyProjectTree(absOut, relocRunDir);
                string isolatedReplay = Path.Combine(tmpBuild, "isolated_replay.jsonl");
                File.Copy(Path.Combine(activeDir, m.ReplayRelativePath), isolatedReplay, overwrite: true);
                string exe = Path.Combine(relocRunDir, $"{m.ProjectName}.exe");
                string provOut = Path.Combine(tmpBuild, "pub_prov.json");
                int runRc = RunChild(exe, new[]
                {
                    "--replay", isolatedReplay, "--present-mode", "immediate",
                    "--save-dir", Path.Combine(tmpBuild, "saves"),
                    "--provenance-out", provOut,
                }, relocRunDir, clearSdkRoot: true, out string runLog);
                if (runRc != 0 || runLog.Contains("VUID-") || runLog.Contains("Validation Error"))
                    return WorkspaceResult<PublishActiveReport>.Fail("EX_PUBLISHED_RUN_FAILED", $"Published run failed (rc={runRc}): {runLog}");

                using JsonDocument pdoc = JsonDocument.Parse(WorkspaceIO.ReadTextShared(provOut));
                JsonElement r = pdoc.RootElement;
                string actualWave = r.GetProperty("waveSha256").GetString()!;
                string actualScene = r.GetProperty("sceneSha256").GetString()!;
                string actualProt = r.GetProperty("protectionSha256").GetString()!;
                if (actualWave != active.WaveSha256 || actualScene != active.SceneSha256 || actualProt != active.ProtectionSha256)
                    return WorkspaceResult<PublishActiveReport>.Fail("EX_PROVENANCE_MISMATCH",
                        $"Published provenance mismatch (wave={actualWave[..10]} vs active={active.WaveSha256[..10]}).");
                provVerified = true;
            }

            return WorkspaceResult<PublishActiveReport>.Success(new PublishActiveReport(
                active.ActiveVersion, Path.GetFullPath(outDir), active.WaveSha256, active.SceneSha256, active.ProtectionSha256,
                ClosureClean: true, ProvenanceVerified: provVerified));
        }
        finally
        {
            try { Directory.Delete(tmpBuild, recursive: true); } catch { }
        }
    }

    private WorkspaceResult<ActiveVersionPointer> CommitNewVersionLocked(
        WorkspaceManifest m,
        ActiveVersionPointer active,
        List<LedgerEntry> ledger,
        string sourceDataDir,
        SnapshotDigest digest,
        string requestKey,
        string kind,
        string actor,
        int sourceVersion,
        IReadOnlyList<string> touchedTargets)
    {
        int nextVer = active.ActiveVersion + 1;
        string verName = $"v{nextVer:D4}";
        string stageDir = Path.Combine(_root, "versions", verName + ".staging");
        string finalDir = Path.Combine(_root, "versions", verName);
        if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true);
        if (Directory.Exists(finalDir))
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_VERSION_COLLISION", $"Version directory '{verName}' already exists.");

        // Always rebuild staging from immutable v0001 template and overlay only the 4 approved data files (Blocker 03).
        string v1Dir = Path.Combine(_root, "versions", "v0001");
        if (!WorkspaceIO.VerifyFrozenTemplateFiles(v1Dir, m.FrozenTemplateFiles, DataRelPaths(m), out string? tplErr))
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_TEMPLATE_CORRUPTED", $"Immutable v0001 template corrupted: {tplErr}");

        WorkspaceIO.CopyProjectTree(v1Dir, stageDir);
        foreach (string rel in DataRelPaths(m))
        {
            string dstFile = Path.Combine(stageDir, rel);
            string? parent = Path.GetDirectoryName(dstFile);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.Copy(Path.Combine(sourceDataDir, rel), dstFile, overwrite: true);
        }

        SnapshotDigest stagedDigest = ComputeSnapshotDigest(stageDir, m.WaveRelativePath, m.SceneRelativePath, m.ComponentsRelativePath, m.ProtectionRelativePath, m.HandlerRegistryVersion, m.PolicyVersion);
        string? stgErr = null;
        if (stagedDigest.ContentDigest != digest.ContentDigest ||
            !WorkspaceIO.VerifyFrozenTemplateFiles(stageDir, m.FrozenTemplateFiles, DataRelPaths(m), out stgErr))
        {
            try { Directory.Delete(stageDir, recursive: true); } catch { }
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_STAGING_INTEGRITY_FAILED", $"Staged version integrity failure: {stgErr ?? "digest mismatch"}.");
        }

        WorkspaceIO.WriteJsonAtomic(Path.Combine(stageDir, "snapshot_digest.json"), digest);
        Directory.Move(stageDir, finalDir);

        string receiptId = $"rcpt_{verName}_{Guid.NewGuid():N}"[..20];
        var nextActive = new ActiveVersionPointer(
            nextVer, $"versions/{verName}", digest.ContentDigest,
            digest.WaveSha256, digest.SceneSha256, digest.ComponentsSha256, digest.ProtectionSha256,
            receiptId, "ACCEPTED_PENDING_NEXT_MATCH");

        // Unique durable commit point is ledger.jsonl; RecoverLocked rolls active_version.json forward if interrupted after this write.
        var entry = new LedgerEntry(ledger.Count + 1, requestKey, digest.ContentDigest, nextVer, kind, actor, receiptId, sourceVersion, touchedTargets);
        AppendLedgerLocked(entry);
        WorkspaceIO.WriteJsonAtomic(Path.Combine(_root, ActiveFile), nextActive);
        return WorkspaceResult<ActiveVersionPointer>.Success(nextActive, $"Committed {verName} ({kind}).");
    }

    private FileStream AcquireWriteLock()
    {
        string lockPath = Path.Combine(_root, LockFile);
        for (int attempt = 0; attempt < 50; ++attempt)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 49)
            {
                Thread.Sleep(20);
            }
        }
        throw new IOException($"Unable to acquire exclusive workspace lock '{lockPath}'.");
    }

    private WorkspaceResult<(WorkspaceManifest Manifest, ActiveVersionPointer Active, List<LedgerEntry> Ledger)> OpenAndVerifyWorkspace()
    {
        if (!File.Exists(Path.Combine(_root, ManifestFile)) || !File.Exists(Path.Combine(_root, ActiveFile)))
            return WorkspaceResult<(WorkspaceManifest, ActiveVersionPointer, List<LedgerEntry>)>.Fail(
                "EX_WORKSPACE_UNINITIALIZED", $"Workspace '{_root}' is not initialized.");

        using FileStream _ = AcquireWriteLock();
        return RecoverAndVerifyLocked();
    }

    // Unified crash recovery and integrity verification inside workspace.lock (B01 + M01); never deletes active-referenced dirs.
    private WorkspaceResult<(WorkspaceManifest Manifest, ActiveVersionPointer Active, List<LedgerEntry> Ledger)> RecoverAndVerifyLocked()
    {
        if (!File.Exists(Path.Combine(_root, ManifestFile)) || !File.Exists(Path.Combine(_root, ActiveFile)))
            return WorkspaceResult<(WorkspaceManifest, ActiveVersionPointer, List<LedgerEntry>)>.Fail(
                "EX_WORKSPACE_UNINITIALIZED", $"Workspace '{_root}' is not initialized.");

        WorkspaceManifest m = LoadManifest();
        CleanupIncompleteStagingDirs();
        List<LedgerEntry> ledger = LoadLedger();
        ActiveVersionPointer active = LoadActive();
        if (ledger.Count == 0)
            return WorkspaceResult<(WorkspaceManifest, ActiveVersionPointer, List<LedgerEntry>)>.Fail(
                "EX_ACTIVE_CORRUPTED", "Workspace ledger.jsonl is missing or empty.");

        LedgerEntry maxCommitted = ledger.OrderByDescending(static e => e.Version).First();
        if (active.ActiveVersion > maxCommitted.Version)
            return WorkspaceResult<(WorkspaceManifest, ActiveVersionPointer, List<LedgerEntry>)>.Fail(
                "EX_ACTIVE_CORRUPTED",
                $"Active pointer v{active.ActiveVersion:D4} is ahead of ledger head v{maxCommitted.Version:D4}; preserving on-disk snapshot for manual recovery.");

        // Roll active_version.json forward only after verifying the committed snapshot on disk matches its ledger digest.
        if (maxCommitted.Version > active.ActiveVersion)
        {
            var headCheck = VerifyCommittedVersionOnDisk(m, maxCommitted.Version, maxCommitted.PayloadDigest);
            if (!headCheck.Ok)
                return WorkspaceResult<(WorkspaceManifest, ActiveVersionPointer, List<LedgerEntry>)>.Fail(
                    "EX_ACTIVE_CORRUPTED",
                    $"Committed ledger head v{maxCommitted.Version:D4} failed integrity check during roll-forward: {headCheck.Message}");

            active = LoadVersionPointerFromDisk(maxCommitted.Version, maxCommitted.ReceiptId,
                maxCommitted.Kind == "init" ? "ACTIVE_VERIFIED" : "ACCEPTED_PENDING_NEXT_MATCH");
            WorkspaceIO.WriteJsonAtomic(Path.Combine(_root, ActiveFile), active);
        }

        LedgerEntry? activeEntry = ledger.FirstOrDefault(e => e.Version == active.ActiveVersion);
        if (activeEntry is null || !string.Equals(active.ContentDigest, activeEntry.PayloadDigest, StringComparison.Ordinal))
            return WorkspaceResult<(WorkspaceManifest, ActiveVersionPointer, List<LedgerEntry>)>.Fail(
                "EX_ACTIVE_CORRUPTED",
                $"Active pointer v{active.ActiveVersion:D4} does not align with ledger record.");

        var activeCheck = VerifyCommittedVersionOnDisk(m, active.ActiveVersion, activeEntry.PayloadDigest, active);
        if (!activeCheck.Ok)
            return WorkspaceResult<(WorkspaceManifest, ActiveVersionPointer, List<LedgerEntry>)>.Fail(
                activeCheck.Code, activeCheck.Message, activeCheck.FieldPath);

        // Quarantine uncommitted crash-orphan vNNNN directories above both active and ledger head without deleting active targets.
        string versionsDir = Path.Combine(_root, "versions");
        if (Directory.Exists(versionsDir))
        {
            foreach (string dir in Directory.GetDirectories(versionsDir, "v*"))
            {
                string name = Path.GetFileName(dir);
                if (name.Length == 5 && name[0] == 'v' && int.TryParse(name[1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ver))
                {
                    if (ver > maxCommitted.Version && ver != active.ActiveVersion)
                    {
                        string quarantineRoot = Path.Combine(_root, "quarantine");
                        Directory.CreateDirectory(quarantineRoot);
                        string dst = Path.Combine(quarantineRoot, $"orphan_{name}_{Guid.NewGuid():N}");
                        try { Directory.Move(dir, dst); } catch { }
                    }
                }
            }
        }

        return WorkspaceResult<(WorkspaceManifest, ActiveVersionPointer, List<LedgerEntry>)>.Success((m, active, ledger));
    }

    // Rehashes all 4 data files and frozen template closure on disk against snapshot_digest.json, ledger, and optional active pointer.
    private WorkspaceResult<SnapshotDigest> VerifyCommittedVersionOnDisk(
        WorkspaceManifest m,
        int version,
        string expectedContentDigest,
        ActiveVersionPointer? activePointer = null)
    {
        string rel = $"versions/v{version:D4}";
        string vDir = Path.Combine(_root, rel);
        string sdPath = Path.Combine(vDir, "snapshot_digest.json");
        if (!Directory.Exists(vDir) || !File.Exists(sdPath))
            return WorkspaceResult<SnapshotDigest>.Fail("EX_ACTIVE_CORRUPTED", $"Committed snapshot '{rel}' or snapshot_digest.json is missing.");

        foreach (string dataRel in DataRelPaths(m))
        {
            if (!File.Exists(Path.Combine(vDir, dataRel)))
                return WorkspaceResult<SnapshotDigest>.Fail("EX_ACTIVE_CORRUPTED", $"Committed snapshot '{rel}' is missing required file '{dataRel}'.");
        }

        SnapshotDigest stored = WorkspaceIO.ReadJsonShared<SnapshotDigest>(sdPath);
        if (!string.Equals(stored.ContentDigest, expectedContentDigest, StringComparison.Ordinal))
            return WorkspaceResult<SnapshotDigest>.Fail("EX_ACTIVE_CORRUPTED",
                $"Snapshot '{rel}' manifest digest mismatch ({stored.ContentDigest} != {expectedContentDigest}).");
        if (stored.HandlerRegistryVersion != m.HandlerRegistryVersion || stored.PolicyVersion != m.PolicyVersion)
            return WorkspaceResult<SnapshotDigest>.Fail("EX_ACTIVE_CORRUPTED",
                $"Snapshot '{rel}' handler/policy version mismatch.");

        if (activePointer is not null)
        {
            string normDir = activePointer.VersionDir.Replace('\\', '/');
            if (!string.Equals(normDir, rel, StringComparison.Ordinal)
                || !string.Equals(activePointer.ContentDigest, stored.ContentDigest, StringComparison.Ordinal)
                || !string.Equals(activePointer.WaveSha256, stored.WaveSha256, StringComparison.Ordinal)
                || !string.Equals(activePointer.SceneSha256, stored.SceneSha256, StringComparison.Ordinal)
                || !string.Equals(activePointer.ComponentsSha256, stored.ComponentsSha256, StringComparison.Ordinal)
                || !string.Equals(activePointer.ProtectionSha256, stored.ProtectionSha256, StringComparison.Ordinal))
            {
                return WorkspaceResult<SnapshotDigest>.Fail("EX_ACTIVE_CORRUPTED",
                    $"Active pointer metadata diverges from '{rel}/snapshot_digest.json'.");
            }
        }

        if (!WorkspaceIO.VerifyFrozenTemplateFiles(vDir, m.FrozenTemplateFiles, DataRelPaths(m), out string? tplErr))
            return WorkspaceResult<SnapshotDigest>.Fail("EX_ACTIVE_CORRUPTED", $"Snapshot '{rel}' frozen template drifted on disk: {tplErr}");

        SnapshotDigest actual = ComputeSnapshotDigest(vDir, m.WaveRelativePath, m.SceneRelativePath, m.ComponentsRelativePath, m.ProtectionRelativePath, stored.HandlerRegistryVersion, stored.PolicyVersion);
        if (!string.Equals(actual.ContentDigest, expectedContentDigest, StringComparison.Ordinal)
            || !string.Equals(actual.WaveSha256, stored.WaveSha256, StringComparison.Ordinal)
            || !string.Equals(actual.SceneSha256, stored.SceneSha256, StringComparison.Ordinal)
            || !string.Equals(actual.ComponentsSha256, stored.ComponentsSha256, StringComparison.Ordinal)
            || !string.Equals(actual.ProtectionSha256, stored.ProtectionSha256, StringComparison.Ordinal))
        {
            return WorkspaceResult<SnapshotDigest>.Fail("EX_ACTIVE_CORRUPTED",
                $"Snapshot '{rel}' on-disk data drifted from sealed digest ({actual.ContentDigest[..12]} != {expectedContentDigest[..12]}).");
        }

        return WorkspaceResult<SnapshotDigest>.Success(stored);
    }

    private static string[] DataRelPaths(WorkspaceManifest m) =>
        new[] { m.WaveRelativePath, m.SceneRelativePath, m.ComponentsRelativePath, m.ProtectionRelativePath };

    private static HashSet<string> ComputeActualDiffTargets(string leftDir, string rightDir, WorkspaceManifest m)
    {
        var diff = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        WaveDocument lw = WavePatchValidator.LoadWaves(Path.Combine(leftDir, m.WaveRelativePath));
        WaveDocument rw = WavePatchValidator.LoadWaves(Path.Combine(rightDir, m.WaveRelativePath));
        var rById = rw.Spawns.ToDictionary(static s => s.SpawnId, StringComparer.Ordinal);
        foreach (WaveSpawnItem ls in lw.Spawns)
        {
            if (!rById.TryGetValue(ls.SpawnId, out WaveSpawnItem? rs) ||
                ls.AtTick != rs.AtTick ||
                !string.Equals(ls.GroupId, rs.GroupId, StringComparison.Ordinal))
            {
                diff.Add($"spawn:{ls.SpawnId}");
            }
        }
        SceneSourceDocument lsc = SceneSourceDocument.Load(Path.Combine(leftDir, m.SceneRelativePath));
        SceneSourceDocument rsc = SceneSourceDocument.Load(Path.Combine(rightDir, m.SceneRelativePath));
        foreach (SceneNodeView ln in lsc.Nodes)
        {
            if (!rsc.TryGetByGuid(ln.Guid, out SceneNodeView? rn) ||
                !FloatArrayEqual(ln.Position, rn!.Position) ||
                !FloatArrayEqual(ln.Rotation, rn.Rotation) ||
                !FloatArrayEqual(ln.Scale, rn.Scale))
            {
                diff.Add($"entity:{ln.Guid}");
            }
        }
        return diff;
    }

    private static bool FloatArrayEqual(float[] a, float[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; ++i)
            if (MathF.Abs(a[i] - b[i]) > 1e-6f) return false;
        return true;
    }

    private void CleanupIncompleteStagingDirs()
    {
        string versionsDir = Path.Combine(_root, "versions");
        if (!Directory.Exists(versionsDir)) return;
        foreach (string dir in Directory.GetDirectories(versionsDir, "*.staging"))
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static string? DiscoverFirstRelative(string root, string subDir, string pattern)
    {
        string full = Path.Combine(root, subDir);
        if (!Directory.Exists(full)) return null;
        string? first = Directory.EnumerateFiles(full, pattern).OrderBy(static p => p, StringComparer.Ordinal).FirstOrDefault();
        return first is null ? null : Path.GetRelativePath(root, first).Replace('\\', '/');
    }

    private RuleRebaseSummary BuildRebaseSummary(WorkspaceManifest m, IReadOnlyList<LedgerEntry> ledger, int fromVersion, int toVersion)
    {
        List<RuleRebaseLedgerNote> notes = ledger
            .Where(e => e.Version > fromVersion && e.Version <= toVersion)
            .OrderBy(static e => e.Version)
            .Select(static e => new RuleRebaseLedgerNote(e.Version, e.Kind, e.Actor, e.ReceiptId, e.TouchedTargets))
            .ToList();

        var entityDeltas = new List<RuleEntityDelta>();
        var scheduleDeltas = new List<RuleScheduleDelta>();
        string fromDir = Path.Combine(_root, "versions", $"v{fromVersion:D4}");
        string toDir = Path.Combine(_root, "versions", $"v{toVersion:D4}");

        if (fromVersion != toVersion && Directory.Exists(fromDir) && Directory.Exists(toDir))
        {
            SceneSourceDocument fromScene = SceneSourceDocument.Load(Path.Combine(fromDir, m.SceneRelativePath));
            SceneSourceDocument toScene = SceneSourceDocument.Load(Path.Combine(toDir, m.SceneRelativePath));
            foreach (SceneNodeView tn in toScene.Nodes.OrderBy(static n => n.NodeId))
            {
                if (!fromScene.TryGetByGuid(tn.Guid, out SceneNodeView? fn) || fn is null) continue;
                if (SceneSourceDocument.VecEqual(fn.Position, tn.Position)
                    && SceneSourceDocument.VecEqual(fn.Rotation, tn.Rotation)
                    && SceneSourceDocument.VecEqual(fn.Scale, tn.Scale))
                    continue;
                entityDeltas.Add(new RuleEntityDelta(
                    tn.Guid.ToString().ToLowerInvariant(),
                    fn.Position, tn.Position, fn.Rotation, tn.Rotation, fn.Scale, tn.Scale));
            }

            WaveDocument fromWaves = WavePatchValidator.LoadWaves(Path.Combine(fromDir, m.WaveRelativePath));
            WaveDocument toWaves = WavePatchValidator.LoadWaves(Path.Combine(toDir, m.WaveRelativePath));
            var fromById = fromWaves.Spawns.ToDictionary(static s => s.SpawnId, StringComparer.Ordinal);
            foreach (WaveSpawnItem ts in toWaves.Spawns.OrderBy(static s => s.SpawnId, StringComparer.Ordinal))
            {
                if (fromById.TryGetValue(ts.SpawnId, out WaveSpawnItem? fs)
                    && (fs.AtTick != ts.AtTick || !string.Equals(fs.GroupId, ts.GroupId, StringComparison.Ordinal)))
                {
                    scheduleDeltas.Add(new RuleScheduleDelta(ts.SpawnId, fs.AtTick, ts.AtTick, fs.GroupId, ts.GroupId));
                }
            }
        }

        string compact = notes.Count == 0
            ? $"No changes between v{fromVersion} and v{toVersion}."
            : $"v{fromVersion}->v{toVersion}: {notes.Count} commit(s) ({string.Join(", ", notes.Select(static n => $"v{n.Version} {n.Kind}/{n.Actor}"))}); {entityDeltas.Count} entity delta(s), {scheduleDeltas.Count} schedule move(s).";

        return new RuleRebaseSummary(fromVersion, toVersion, notes, entityDeltas, scheduleDeltas, compact);
    }

    // Resolves authoritative locked-entity world positions from the candidate's base version (preserving owner human_edit overrides).
    private IReadOnlyDictionary<string, System.Numerics.Vector3>? BuildExpectedLockedWorldPositions(
        WorkspaceSnapshotContext ctx,
        ActiveVersionPointer active)
    {
        if (ctx.CandidateId is not null)
        {
            string baseDir = Path.Combine(_root, "versions", $"v{ctx.BaseVersion:D4}");
            string baseScenePath = Path.Combine(baseDir, ctx.Manifest.SceneRelativePath);
            if (File.Exists(baseScenePath))
                return PlaytestTriageEngine.ComputeWorldPositions(SceneSourceDocument.Load(baseScenePath));
            return null;
        }

        List<LedgerEntry> ledger = LoadLedger();
        bool hasHumanSceneEdit = ledger.Any(e =>
            e.Kind == "human_edit" && e.Version <= active.ActiveVersion
            && e.TouchedTargets.Any(static t => t.StartsWith("entity:", StringComparison.Ordinal)));
        return hasHumanSceneEdit
            ? PlaytestTriageEngine.ComputeWorldPositions(SceneSourceDocument.Load(Path.Combine(ctx.SnapshotDir, ctx.Manifest.SceneRelativePath)))
            : null;
    }

    private static string BuildCompactRebaseHint(IReadOnlyList<LedgerEntry> ledger, int fromVersion, int activeVersion)
    {
        if (fromVersion < 1 || fromVersion >= activeVersion) return "";
        List<LedgerEntry> intervening = ledger.Where(e => e.Version > fromVersion && e.Version <= activeVersion).OrderBy(static e => e.Version).ToList();
        if (intervening.Count == 0) return "";
        string summary = string.Join("; ", intervening.Select(static e =>
            $"v{e.Version} {e.Kind}({e.Actor}) [{string.Join(",", e.TouchedTargets.Take(4))}{(e.TouchedTargets.Count > 4 ? ",..." : "")}]"));
        return $" Intervening changes: {summary}. Call diagnose --since {fromVersion} for full rebase diff.";
    }

    private WorkspaceManifest LoadManifest() => WorkspaceIO.ReadJsonShared<WorkspaceManifest>(Path.Combine(_root, ManifestFile));

    private ActiveVersionPointer LoadActive() => WorkspaceIO.ReadJsonShared<ActiveVersionPointer>(Path.Combine(_root, ActiveFile));

    private string ResolveActiveDir(ActiveVersionPointer active) => Path.Combine(_root, active.VersionDir);

    private List<LedgerEntry> LoadLedger()
    {
        string path = Path.Combine(_root, LedgerFile);
        var list = new List<LedgerEntry>();
        if (!File.Exists(path)) return list;
        foreach (string line in WorkspaceIO.ReadTextShared(path).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            LedgerEntry? e = JsonSerializer.Deserialize<LedgerEntry>(line, WorkspaceIO.CompactJsonOpts);
            if (e is not null) list.Add(e);
        }
        return list;
    }

    private void AppendLedgerLocked(LedgerEntry entry)
    {
        string path = Path.Combine(_root, LedgerFile);
        string existing = File.Exists(path) ? WorkspaceIO.ReadTextShared(path) : string.Empty;
        WorkspaceIO.WriteTextAtomic(path, existing + JsonSerializer.Serialize(entry, WorkspaceIO.CompactJsonOpts) + "\n");
    }

    private ActiveVersionPointer LoadVersionPointerFromDisk(int version, string receiptId, string status = "ACCEPTED_PENDING_NEXT_MATCH")
    {
        string rel = $"versions/v{version:D4}";
        SnapshotDigest d = WorkspaceIO.ReadJsonShared<SnapshotDigest>(Path.Combine(_root, rel, "snapshot_digest.json"));
        return new ActiveVersionPointer(version, rel, d.ContentDigest, d.WaveSha256, d.SceneSha256, d.ComponentsSha256, d.ProtectionSha256, receiptId, status);
    }

    private static SnapshotDigest ComputeSnapshotDigest(
        string dir, string waveRel, string sceneRel, string compRel, string protRel, int handlerVersion, int policyVersion)
    {
        string wSha = WorkspaceIO.Sha256File(Path.Combine(dir, waveRel));
        string sSha = WorkspaceIO.Sha256File(Path.Combine(dir, sceneRel));
        string cSha = WorkspaceIO.Sha256File(Path.Combine(dir, compRel));
        string pSha = WorkspaceIO.Sha256File(Path.Combine(dir, protRel));
        return new SnapshotDigest(WorkspaceIO.CombineContentDigest(wSha, sSha, cSha, pSha), wSha, sSha, cSha, pSha, handlerVersion, policyVersion);
    }

    private static int RunChild(string exe, IReadOnlyList<string> args, string workDir, bool clearSdkRoot, out string combined)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        if (clearSdkRoot) psi.Environment.Remove("ATLANTIS_SDK_ROOT");
        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{exe}'.");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        combined = stdout + "\n" + stderr;
        return proc.ExitCode;
    }
}
