using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Atlantis.Experiment.Authoring;
using Atlantis.WebExport.Authoring;

namespace Atlantis.Editor.Model.ExperimentReview;

// Strictly Avalonia-free workspace review orchestrator delegating 100% of validation and mutations to ExperimentWorkspace & WebExporter (Spec 0349 R2).
public sealed class ExperimentReviewWorkspaceModel
{
    private ExperimentWorkspace? _workspace;

    public string? WorkspaceRoot => _workspace?.WorkspaceRoot;
    public bool IsOpen => _workspace is not null && Status is not null;
    public WorkspaceStatus? Status { get; private set; }
    public ActiveVersionPointer? Active => Status?.Active;
    public IReadOnlyList<LedgerEntry> LedgerEntries { get; private set; } = Array.Empty<LedgerEntry>();
    public IReadOnlyList<ExperimentCandidateView> Candidates { get; private set; } = Array.Empty<ExperimentCandidateView>();

    public string? SelectedCandidateId { get; private set; }
    public ExperimentCandidateView? SelectedCandidate =>
        SelectedCandidateId is null
            ? null
            : Candidates.FirstOrDefault(c => string.Equals(c.Manifest.CandidateId, SelectedCandidateId, StringComparison.Ordinal));
    public int? InspectedHistoricalVersion { get; private set; }
    public bool IsInspectingReadOnlySnapshot =>
        (InspectedHistoricalVersion.HasValue && (Active is null || InspectedHistoricalVersion.Value != Active.ActiveVersion))
        || SelectedCandidate is { IsStale: true };
    public string? SelectedEntityGuid { get; private set; }

    public WebObjectMapDocument? ActiveObjectMap { get; private set; }
    public WebObjectMapDocument? InspectedObjectMap { get; private set; }
    public WebDiffOverlayDocument? SelectedDiffOverlay { get; private set; }
    public ExperimentProtectionOverlayModel? ProtectionOverlay { get; private set; }
    public WorkspaceDiagnosticsReport? Diagnostics { get; private set; }
    public PlaytestTriageReport? SelectedPlaytestTriage { get; private set; }

    public string LastActionCode { get; private set; } = "OK";
    public string LastActionMessage { get; private set; } = "No experiment workspace open.";
    public bool LastActionOk { get; private set; } = true;

    public event Action? StateChanged;

    public ExperimentReviewActionResult InitWorkspaceFromProject(string sourceProjectDir, string workspaceDir)
    {
        var init = ExperimentWorkspace.Init(sourceProjectDir, workspaceDir);
        if (!init.Ok) return RecordFailure(init.Code, init.Message, init.FieldPath, init.ConflictEntity);
        return OpenWorkspace(workspaceDir);
    }

    public ExperimentReviewActionResult OpenWorkspace(string workspaceDir)
    {
        if (string.IsNullOrWhiteSpace(workspaceDir))
            return RecordFailure("EX_INVALID_ARGS", "Workspace directory path is required.");

        var ws = new ExperimentWorkspace(workspaceDir);
        var st = ws.GetStatus();
        if (!st.Ok) return RecordFailure(st.Code, st.Message, st.FieldPath, st.ConflictEntity);

        _workspace = ws;
        SelectedCandidateId = null;
        InspectedHistoricalVersion = null;
        SelectedEntityGuid = null;
        return RefreshInternal($"Opened workspace v{st.Data!.Active.ActiveVersion:D4}.");
    }

    public ExperimentReviewActionResult Refresh()
    {
        if (_workspace is null)
            return RecordFailure("EX_WORKSPACE_UNINITIALIZED", "Open or initialize an experiment workspace first.");
        return RefreshInternal("Workspace refreshed.");
    }

    public ExperimentReviewActionResult SelectCandidate(string? candidateId)
    {
        if (_workspace is null || Active is null)
            return RecordFailure("EX_WORKSPACE_UNINITIALIZED", "No workspace open.");

        SelectedCandidateId = string.IsNullOrWhiteSpace(candidateId) ? null : candidateId;
        InspectedHistoricalVersion = null;
        return RebuildInspection(SelectedCandidateId is null
            ? $"Inspecting active v{Active.ActiveVersion:D4}."
            : $"Inspecting candidate {SelectedCandidateId}.");
    }

    public ExperimentReviewActionResult SelectHistoricalVersion(int? version)
    {
        if (_workspace is null || Active is null)
            return RecordFailure("EX_WORKSPACE_UNINITIALIZED", "No workspace open.");

        SelectedCandidateId = null;
        InspectedHistoricalVersion = version;
        return RebuildInspection(version.HasValue
            ? $"Inspecting historical v{version.Value:D4} against active v{Active.ActiveVersion:D4}."
            : $"Inspecting active v{Active.ActiveVersion:D4}.");
    }

    public void SelectEntity(string? entityGuid)
    {
        SelectedEntityGuid = string.IsNullOrWhiteSpace(entityGuid) ? null : entityGuid.ToLowerInvariant();
        StateChanged?.Invoke();
    }

    public WebObjectMapNode? GetSelectedEntityNode()
    {
        if (InspectedObjectMap is null || string.IsNullOrWhiteSpace(SelectedEntityGuid)) return null;
        return InspectedObjectMap.Nodes.FirstOrDefault(
            n => string.Equals(n.EntityGuid, SelectedEntityGuid, StringComparison.OrdinalIgnoreCase));
    }

    public ExperimentReviewActionResult VerifyCandidate(string candidateId, string oracleDllPath)
    {
        if (_workspace is null)
            return RecordFailure("EX_WORKSPACE_UNINITIALIZED", "No workspace open.");
        if (string.IsNullOrWhiteSpace(oracleDllPath) || !File.Exists(oracleDllPath))
            return RecordFailure("EX_INVALID_ARGS", $"TidefrontOracle DLL not found at '{oracleDllPath}'.", "oracleDllPath");

        var res = _workspace.VerifyCandidateWithOracle(candidateId, oracleDllPath);
        if (!res.Ok)
        {
            RefreshInternal(res.Message, overrideOk: false, overrideCode: res.Code);
            return new ExperimentReviewActionResult(false, res.Code, res.Message, Active?.ActiveVersion, candidateId, res.FieldPath, res.ConflictEntity);
        }

        SelectedCandidateId = candidateId;
        InspectedHistoricalVersion = null;
        return RefreshInternal($"Verified {candidateId}: {res.Data!.Verdict} ({res.Data.Detail}).");
    }

    public ExperimentReviewActionResult AcceptCandidate(string candidateId, string? requestKey = null)
    {
        if (_workspace is null || Active is null)
            return RecordFailure("EX_WORKSPACE_UNINITIALIZED", "No workspace open.");

        string key = string.IsNullOrWhiteSpace(requestKey) ? $"editor-accept-{candidateId}-v{Active.ActiveVersion}" : requestKey;
        var res = _workspace.AcceptCandidate(candidateId, Active.ActiveVersion, key);
        if (!res.Ok) return RecordFailure(res.Code, res.Message, res.FieldPath, res.ConflictEntity, candidateId);

        SelectedCandidateId = null;
        InspectedHistoricalVersion = null;
        return RefreshInternal($"Accepted {candidateId} -> v{res.Data!.ActiveVersion:D4} ({res.Data.ReceiptId}).");
    }

    public ExperimentReviewActionResult RollbackToVersion(int targetVersion, string? requestKey = null)
    {
        if (_workspace is null || Active is null)
            return RecordFailure("EX_WORKSPACE_UNINITIALIZED", "No workspace open.");

        string key = string.IsNullOrWhiteSpace(requestKey) ? $"editor-rollback-to-v{targetVersion}-from-v{Active.ActiveVersion}" : requestKey;
        var res = _workspace.RollbackTo(targetVersion, Active.ActiveVersion, key);
        if (!res.Ok) return RecordFailure(res.Code, res.Message, res.FieldPath, res.ConflictEntity);

        SelectedCandidateId = null;
        InspectedHistoricalVersion = null;
        return RefreshInternal($"Rolled back to v{targetVersion:D4} as monotonic v{res.Data!.ActiveVersion:D4}.");
    }

    public ExperimentReviewActionResult ProposeWritableEntityEdit(
        string entityGuid,
        float[]? position = null,
        float[]? rotation = null,
        float[]? scale = null,
        int? expectedSourceVersion = null,
        string? expectedSourceDigest = null)
    {
        if (_workspace is null || Active is null)
            return RecordFailure("EX_WORKSPACE_UNINITIALIZED", "No workspace open.");
        if (ValidateEditableSnapshotContext(expectedSourceVersion, expectedSourceDigest) is { } ctxErr)
            return ctxErr;

        var patch = new ScenePatchRequest(Active.ActiveVersion, new[] { new SceneEntityEdit(entityGuid, position, rotation, scale) });
        var res = _workspace.ProposeScenePatch(patch);
        if (!res.Ok) return RecordFailure(res.Code, res.Message, res.FieldPath, res.ConflictEntity);

        SelectedCandidateId = res.Data!.CandidateId;
        InspectedHistoricalVersion = null;
        SelectedEntityGuid = entityGuid.ToLowerInvariant();
        var refRes = RefreshInternal($"Proposed candidate {res.Data.CandidateId} (PENDING).");
        return refRes with { CandidateId = res.Data.CandidateId };
    }

    // Explicit desktop owner override bypassing protection locks while recording human actor provenance and invalidating stale candidates.
    public ExperimentReviewActionResult CommitHumanTransformEdit(
        string entityGuid,
        float[]? position = null,
        float[]? rotation = null,
        float[]? scale = null,
        string? requestKey = null,
        int? expectedSourceVersion = null,
        string? expectedSourceDigest = null)
    {
        if (_workspace is null || Active is null)
            return RecordFailure("EX_WORKSPACE_UNINITIALIZED", "No workspace open.");
        if (ValidateEditableSnapshotContext(expectedSourceVersion, expectedSourceDigest) is { } ctxErr)
            return ctxErr;

        string key = string.IsNullOrWhiteSpace(requestKey) ? $"editor-human-v{Active.ActiveVersion}-{Guid.NewGuid():N}"[..36] : requestKey;
        var scenePatch = new ScenePatchRequest(Active.ActiveVersion, new[] { new SceneEntityEdit(entityGuid, position, rotation, scale) });
        var res = _workspace.ApplyHumanEdit(Active.ActiveVersion, key, sceneEdits: scenePatch);
        if (!res.Ok) return RecordFailure(res.Code, res.Message, res.FieldPath, res.ConflictEntity);

        SelectedCandidateId = null;
        InspectedHistoricalVersion = null;
        SelectedEntityGuid = entityGuid.ToLowerInvariant();
        return RefreshInternal($"Committed owner edit -> v{res.Data!.ActiveVersion:D4} ({res.Data.ReceiptId}).");
    }

    // Refuses transform writes while inspecting a historical version, stale candidate, or mismatched source version/digest (B02).
    private ExperimentReviewActionResult? ValidateEditableSnapshotContext(int? expectedSourceVersion, string? expectedSourceDigest)
    {
        if (Active is null) return RecordFailure("EX_WORKSPACE_UNINITIALIZED", "No workspace open.");
        if (InspectedHistoricalVersion.HasValue && InspectedHistoricalVersion.Value != Active.ActiveVersion)
            return RecordFailure("EX_STALE_BASE_VERSION",
                $"Historical snapshot v{InspectedHistoricalVersion.Value:D4} is read-only; switch to active v{Active.ActiveVersion:D4} before editing.",
                "baseVersion");
        if (SelectedCandidate is { IsStale: true } stale)
            return RecordFailure("EX_STALE_BASE_VERSION",
                $"Stale candidate '{stale.Manifest.CandidateId}' (base v{stale.Manifest.BaseVersion:D4}) is read-only; switch to active v{Active.ActiveVersion:D4} before editing.",
                "baseVersion");
        if (expectedSourceVersion.HasValue && expectedSourceVersion.Value != Active.ActiveVersion)
            return RecordFailure("EX_STALE_BASE_VERSION",
                $"Source version v{expectedSourceVersion.Value:D4} does not match active v{Active.ActiveVersion:D4}.",
                "baseVersion");
        if (!string.IsNullOrWhiteSpace(expectedSourceDigest)
            && !string.Equals(expectedSourceDigest, Active.ContentDigest, StringComparison.Ordinal))
            return RecordFailure("EX_STALE_BASE_VERSION",
                $"Source digest does not match active v{Active.ActiveVersion:D4} ({Active.ContentDigest[..10]}).",
                "baseDigest");
        return null;
    }

    public WorkspaceResult<WebExportReport> ExportWebBundle(
        string outDir,
        int? version = null,
        string? candidateId = null,
        string threeModuleBase = "./vendor/three/")
    {
        if (_workspace is null)
            return WorkspaceResult<WebExportReport>.Fail("EX_WORKSPACE_UNINITIALIZED", "No workspace open.");

        var res = WebExporter.ExportFromWorkspace(_workspace, new WebExportOptions(outDir, version, candidateId, null, threeModuleBase));
        LastActionOk = res.Ok;
        LastActionCode = res.Code;
        LastActionMessage = res.Ok ? $"Exported Web review bundle to '{res.Data!.OutputDir}'." : $"{res.Code}: {res.Message}";
        StateChanged?.Invoke();
        return res;
    }

    public ExperimentReviewActionResult ImportWebIntentFile(string intentPath, bool asHuman = false, string? requestKey = null)
    {
        if (_workspace is null || Active is null)
            return RecordFailure("EX_WORKSPACE_UNINITIALIZED", "No workspace open.");

        var loaded = WebIntentImporter.LoadIntentFile(intentPath);
        if (!loaded.Ok) return RecordFailure(loaded.Code, loaded.Message, loaded.FieldPath, loaded.ConflictEntity);

        if (asHuman)
        {
            string key = string.IsNullOrWhiteSpace(requestKey) ? $"editor-web-human-v{Active.ActiveVersion}-{Guid.NewGuid():N}"[..36] : requestKey;
            var hum = WebIntentImporter.ApplyIntentAsHuman(_workspace, loaded.Data!, Active.ActiveVersion, key);
            if (!hum.Ok) return RecordFailure(hum.Code, hum.Message, hum.FieldPath, hum.ConflictEntity);
            SelectedCandidateId = null;
            InspectedHistoricalVersion = null;
            return RefreshInternal($"Imported web intent as owner edit -> v{hum.Data!.ActiveVersion:D4}.");
        }

        var prop = WebIntentImporter.ProposeFromIntent(_workspace, loaded.Data!);
        if (!prop.Ok) return RecordFailure(prop.Code, prop.Message, prop.FieldPath, prop.ConflictEntity);
        SelectedCandidateId = prop.Data!.CandidateId;
        InspectedHistoricalVersion = null;
        var refRes = RefreshInternal($"Imported web intent as candidate {prop.Data.CandidateId} (PENDING).");
        return refRes with { CandidateId = prop.Data.CandidateId };
    }

    public ExperimentReviewActionResult RunPlaytest(PlaytestSpec? spec = null, string? candidateId = null, string? tracePath = null)
    {
        if (_workspace is null || Active is null)
            return RecordFailure("EX_WORKSPACE_UNINITIALIZED", "No workspace open.");

        string? targetCand = candidateId ?? SelectedCandidateId;
        var res = _workspace.EvaluatePlaytest(targetCand, spec, tracePath);
        if (!res.Ok) return RecordFailure(res.Code, res.Message, res.FieldPath, res.ConflictEntity, targetCand);

        PlaytestTriageReport triage = res.Data!;
        SelectedPlaytestTriage = triage;
        if (targetCand is not null) SelectedCandidateId = targetCand;
        InspectedHistoricalVersion = null;
        string summary = $"Playtest {triage.Verdict} (score={triage.Score}, status={triage.TriageStatus}, anomalies={triage.Anomalies.Count}).";
        return RebuildInspection(summary, overrideOk: triage.Verdict == "PASS", overrideCode: triage.Verdict == "PASS" ? "OK" : "PT_ANOMALIES_FOUND", preserveTriage: true);
    }

    public ExperimentReviewActionResult RunAutoRepair(string candidateId, PlaytestSpec? spec = null)
    {
        if (_workspace is null || Active is null)
            return RecordFailure("EX_WORKSPACE_UNINITIALIZED", "No workspace open.");

        var rep = _workspace.ProposeAutoRepairCandidate(candidateId, spec);
        if (!rep.Ok) return RecordFailure(rep.Code, rep.Message, rep.FieldPath, rep.ConflictEntity, candidateId);

        string repairedId = rep.Data!.CandidateId;
        SelectedCandidateId = repairedId;
        InspectedHistoricalVersion = null;
        var recheck = _workspace.EvaluatePlaytest(repairedId, spec);
        SelectedPlaytestTriage = recheck.Ok ? recheck.Data : null;
        var refRes = RefreshInternal($"Auto-repaired {candidateId} -> {repairedId} ({recheck.Data?.TriageStatus ?? "PENDING"}).");
        return refRes with { CandidateId = repairedId };
    }

    public static string? TryDiscoverDefaultOracleDll(string? hintDir = null)
    {
        foreach (string? seed in new[] { hintDir, AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(seed)) continue;
            DirectoryInfo? cur = Directory.Exists(seed) ? new DirectoryInfo(seed) : null;
            for (int depth = 0; cur is not null && depth < 8; depth++, cur = cur.Parent)
            {
                foreach (string rel in new[]
                {
                    Path.Combine("tests", "csharp", "TidefrontOracle", "bin", "Release", "net10.0", "TidefrontOracle.dll"),
                    Path.Combine("tests", "csharp", "TidefrontOracle", "bin", "Debug", "net10.0", "TidefrontOracle.dll"),
                    Path.Combine("csharp", "Release", "TidefrontOracle", "TidefrontOracle.dll"),
                    Path.Combine("csharp", "Debug", "TidefrontOracle", "TidefrontOracle.dll"),
                    Path.Combine("build", "csharp", "Release", "TidefrontOracle", "TidefrontOracle.dll"),
                })
                {
                    string p = Path.Combine(cur.FullName, rel);
                    if (File.Exists(p)) return p;
                }
            }
        }
        return null;
    }

    private ExperimentReviewActionResult RefreshInternal(string okMessage, bool overrideOk = true, string overrideCode = "OK")
    {
        if (_workspace is null)
            return RecordFailure("EX_WORKSPACE_UNINITIALIZED", "No workspace open.");

        var st = _workspace.GetStatus();
        if (!st.Ok) return RecordFailure(st.Code, st.Message, st.FieldPath, st.ConflictEntity);
        var cands = _workspace.ListCandidates();
        if (!cands.Ok) return RecordFailure(cands.Code, cands.Message, cands.FieldPath, cands.ConflictEntity);
        var ledger = _workspace.ListLedgerEntries();
        if (!ledger.Ok) return RecordFailure(ledger.Code, ledger.Message, ledger.FieldPath, ledger.ConflictEntity);

        Status = st.Data!;
        LedgerEntries = ledger.Data!;
        int activeVer = Status.Active.ActiveVersion;
        Candidates = cands.Data!
            .Select(cm =>
            {
                bool stale = cm.BaseVersion != activeVer || !string.Equals(cm.BaseDigest, Status.Active.ContentDigest, StringComparison.Ordinal);
                bool passed = string.Equals(cm.VerificationStatus, "PASS", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(cm.VerificationStatus, "VERIFIED_PASS", StringComparison.OrdinalIgnoreCase);
                bool canAccept = !stale && passed;
                return new ExperimentCandidateView(cm, stale, canAccept);
            })
            .ToList();

        if (SelectedCandidateId is not null && SelectedCandidate is null)
            SelectedCandidateId = null;

        var activeInspect = WebExporter.InspectWorkspaceSnapshot(_workspace);
        if (!activeInspect.Ok) return RecordFailure(activeInspect.Code, activeInspect.Message);
        ActiveObjectMap = activeInspect.Data!.ObjectMap;

        var res = RebuildInspection(okMessage, overrideOk, overrideCode);
        return res;
    }

    private ExperimentReviewActionResult RebuildInspection(string okMessage, bool overrideOk = true, string overrideCode = "OK", bool preserveTriage = false)
    {
        if (_workspace is null || Active is null || ActiveObjectMap is null)
            return RecordFailure("EX_WORKSPACE_UNINITIALIZED", "No workspace open.");

        WebSnapshotInspection targetInspect;
        WebObjectMapDocument baselineMap = ActiveObjectMap;

        if (SelectedCandidate is { } selCand)
        {
            var ci = WebExporter.InspectWorkspaceSnapshot(_workspace, candidateId: selCand.Manifest.CandidateId, compareBaseVersion: selCand.Manifest.BaseVersion);
            if (!ci.Ok) return RecordFailure(ci.Code, ci.Message, ci.FieldPath, ci.ConflictEntity, selCand.Manifest.CandidateId);
            targetInspect = ci.Data!;
            if (selCand.Manifest.BaseVersion != Active.ActiveVersion)
            {
                var bi = WebExporter.InspectWorkspaceSnapshot(_workspace, version: selCand.Manifest.BaseVersion);
                if (bi.Ok) baselineMap = bi.Data!.ObjectMap;
            }
            if (!preserveTriage)
                SelectedPlaytestTriage = _workspace.LoadCachedPlaytestTriage(selCand.Manifest.CandidateId);
        }
        else if (InspectedHistoricalVersion.HasValue)
        {
            var hi = WebExporter.InspectWorkspaceSnapshot(_workspace, version: InspectedHistoricalVersion.Value, compareBaseVersion: Active.ActiveVersion);
            if (!hi.Ok) return RecordFailure(hi.Code, hi.Message, hi.FieldPath, hi.ConflictEntity);
            targetInspect = hi.Data!;
            if (!preserveTriage) SelectedPlaytestTriage = null;
        }
        else
        {
            var ai = WebExporter.InspectWorkspaceSnapshot(_workspace);
            if (!ai.Ok) return RecordFailure(ai.Code, ai.Message);
            targetInspect = ai.Data!;
            if (!preserveTriage) SelectedPlaytestTriage = null;
        }

        InspectedObjectMap = targetInspect.ObjectMap;
        SelectedDiffOverlay = targetInspect.DiffOverlay;
        ProtectionOverlay = BuildProtectionOverlay(InspectedObjectMap, baselineMap, SelectedDiffOverlay, SelectedPlaytestTriage, targetInspect.LockedCount, targetInspect.WritableCount);
        var diagRes = _workspace.DiagnoseWorkspace(
            sinceVersion: SelectedCandidate is { IsStale: true } stale ? stale.Manifest.BaseVersion : null,
            candidateId: SelectedCandidateId);
        Diagnostics = diagRes.Ok ? diagRes.Data : null;

        if (SelectedEntityGuid is not null && GetSelectedEntityNode() is null)
            SelectedEntityGuid = null;
        if (SelectedEntityGuid is null && InspectedObjectMap.Nodes.Count > 0)
        {
            SelectedEntityGuid = InspectedObjectMap.Nodes
                .FirstOrDefault(static n => n.ProtectionMode == "writable")?.EntityGuid
                ?? InspectedObjectMap.Nodes[0].EntityGuid;
        }

        LastActionOk = overrideOk;
        LastActionCode = overrideCode;
        LastActionMessage = okMessage;
        StateChanged?.Invoke();
        return new ExperimentReviewActionResult(overrideOk, overrideCode, okMessage, Active.ActiveVersion, SelectedCandidateId);
    }

    private static ExperimentProtectionOverlayModel BuildProtectionOverlay(
        WebObjectMapDocument targetMap,
        WebObjectMapDocument baselineMap,
        WebDiffOverlayDocument? diff,
        PlaytestTriageReport? triage,
        int lockedCount,
        int writableCount)
    {
        var changedGuids = diff is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : diff.ChangedEntities.Select(static e => e.EntityGuid).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var anomalyGuids = triage is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : triage.Anomalies.Where(static a => !string.IsNullOrWhiteSpace(a.EntityGuid)).Select(static a => a.EntityGuid!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var baseByGuid = baselineMap.Nodes.ToDictionary(static n => n.EntityGuid, StringComparer.OrdinalIgnoreCase);
        var targetByGuid = targetMap.Nodes.ToDictionary(static n => n.EntityGuid, StringComparer.OrdinalIgnoreCase);

        float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
        float minZ = float.PositiveInfinity, maxZ = float.NegativeInfinity;
        var markers = new List<ExperimentEntityOverlayMarker>(targetMap.Nodes.Count);

        foreach (WebObjectMapNode n in targetMap.Nodes)
        {
            float wx = n.WorldMatrix16[12];
            float wy = n.WorldMatrix16[13];
            float wz = n.WorldMatrix16[14];
            minX = MathF.Min(minX, wx);
            maxX = MathF.Max(maxX, wx);
            minZ = MathF.Min(minZ, wz);
            maxZ = MathF.Max(maxZ, wz);

            bool changed = changedGuids.Contains(n.EntityGuid);
            float? gx = null, gy = null, gz = null;
            if (changed && baseByGuid.TryGetValue(n.EntityGuid, out WebObjectMapNode? bn))
            {
                gx = bn.WorldMatrix16[12];
                gy = bn.WorldMatrix16[13];
                gz = bn.WorldMatrix16[14];
                minX = MathF.Min(minX, gx.Value);
                maxX = MathF.Max(maxX, gx.Value);
                minZ = MathF.Min(minZ, gz.Value);
                maxZ = MathF.Max(maxZ, gz.Value);
            }

            markers.Add(new ExperimentEntityOverlayMarker(
                n.EntityGuid, n.NodeId, n.Label, n.ProtectionMode, changed,
                wx, wy, wz, gx, gy, gz, n.Locks, n.AllowedFields, anomalyGuids.Contains(n.EntityGuid)));
        }

        if (!float.IsFinite(minX)) { minX = -10f; maxX = 10f; minZ = -10f; maxZ = 10f; }
        if (MathF.Abs(maxX - minX) < 1f) { minX -= 5f; maxX += 5f; }
        if (MathF.Abs(maxZ - minZ) < 1f) { minZ -= 5f; maxZ += 5f; }

        var edges = new List<ExperimentOverlayEdge>();
        foreach (WebObjectMapNode n in targetMap.Nodes)
        {
            if (string.IsNullOrWhiteSpace(n.ParentEntityGuid) || !targetByGuid.TryGetValue(n.ParentEntityGuid, out WebObjectMapNode? parent))
                continue;
            edges.Add(new ExperimentOverlayEdge(
                parent.EntityGuid, n.EntityGuid,
                parent.WorldMatrix16[12], parent.WorldMatrix16[14],
                n.WorldMatrix16[12], n.WorldMatrix16[14],
                parent.ProtectionMode == "locked" || n.ProtectionMode == "locked"));
        }

        return new ExperimentProtectionOverlayModel(
            minX, maxX, minZ, maxZ, lockedCount, writableCount, changedGuids.Count, markers, edges, triage?.Anomalies.Count ?? 0);
    }

    private ExperimentReviewActionResult RecordFailure(
        string code,
        string message,
        string? fieldPath = null,
        string? conflictEntity = null,
        string? candidateId = null)
    {
        LastActionOk = false;
        LastActionCode = code;
        LastActionMessage = $"{code}: {message}";
        StateChanged?.Invoke();
        return new ExperimentReviewActionResult(false, code, message, Active?.ActiveVersion, candidateId, fieldPath, conflictEntity);
    }
}
