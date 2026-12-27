using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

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

        string sceneRel = "assets/scenes/tidefront_level.scene.txt";
        string compRel = "gameplay/scenes/32800000-0000-4000-8000-000000000001.components.json";
        string waveRel = "gameplay/waves/baseline.waves.json";
        string protRel = "gameplay/protection/baseline.protection.json";
        string replayRel = "replays/tidefront_baseline.atlantis-replay.jsonl";

        WaveDocument waves = WavePatchValidator.LoadWaves(Path.Combine(src, waveRel));
        ProtectionDocument prot = WavePatchValidator.LoadProtection(Path.Combine(src, protRel));

        string v1Dir = Path.Combine(dst, "versions", "v0001");
        WorkspaceIO.CopyProjectTree(src, v1Dir);
        SnapshotDigest digest = ComputeSnapshotDigest(v1Dir, waveRel, sceneRel, compRel, protRel, waves.HandlerRegistryVersion, prot.PolicyVersion);
        WorkspaceIO.WriteJsonAtomic(Path.Combine(v1Dir, "snapshot_digest.json"), digest);

        var manifest = new WorkspaceManifest(
            WorkspaceManifest.SchemaId, "Tidefront", src, prot.SceneGuid,
            sceneRel, compRel, waveRel, protRel, replayRel,
            waves.HandlerRegistryVersion, prot.PolicyVersion);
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
        if (!File.Exists(Path.Combine(_root, ManifestFile)) || !File.Exists(Path.Combine(_root, ActiveFile)))
            return WorkspaceResult<WorkspaceStatus>.Fail("EX_WORKSPACE_UNINITIALIZED", $"Workspace '{_root}' is not initialized.");

        TryRecoverOrphanStagingDirs();
        ActiveVersionPointer active = LoadActive();
        int versions = Directory.GetDirectories(Path.Combine(_root, "versions"), "v*").Count(static d => !d.EndsWith(".staging", StringComparison.OrdinalIgnoreCase));
        int cands = Directory.Exists(Path.Combine(_root, "candidates")) ? Directory.GetDirectories(Path.Combine(_root, "candidates")).Length : 0;
        int ledgerCount = LoadLedger().Count;
        return WorkspaceResult<WorkspaceStatus>.Success(new WorkspaceStatus(_root, active, versions, cands, ledgerCount));
    }

    public WorkspaceResult<ScopeDescription> DescribeScope()
    {
        WorkspaceManifest m = LoadManifest();
        ActiveVersionPointer active = LoadActive();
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

        WorkspaceManifest m = LoadManifest();
        ActiveVersionPointer active = LoadActive();
        if (baseVersion != active.ActiveVersion)
            return WorkspaceResult<CandidateManifest>.Fail("EX_STALE_BASE_VERSION",
                $"Proposal baseVersion={baseVersion} does not match activeVersion={active.ActiveVersion}.", "baseVersion");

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

    // Records an oracle verification receipt bound to the candidate's current on-disk content digest.
    public WorkspaceResult<VerificationReceipt> RecordVerification(string candidateId, string verdict, int oracleExitCode, string detail)
    {
        string candDir = Path.Combine(_root, "candidates", candidateId);
        string cmPath = Path.Combine(candDir, "candidate_manifest.json");
        if (!File.Exists(cmPath))
            return WorkspaceResult<VerificationReceipt>.Fail("EX_CANDIDATE_NOT_FOUND", $"Candidate '{candidateId}' not found.");

        WorkspaceManifest m = LoadManifest();
        CandidateManifest cm = WorkspaceIO.ReadJsonShared<CandidateManifest>(cmPath);
        SnapshotDigest actual = ComputeSnapshotDigest(candDir, m.WaveRelativePath, m.SceneRelativePath, m.ComponentsRelativePath, m.ProtectionRelativePath, m.HandlerRegistryVersion, m.PolicyVersion);
        if (actual.ContentDigest != cm.CandidateDigest)
            return WorkspaceResult<VerificationReceipt>.Fail("EX_UNVERIFIED_OR_TAMPERED", "Candidate files modified before verification receipt could be sealed.");

        var receipt = new VerificationReceipt(candidateId, cm.BaseDigest, cm.CandidateDigest, verdict.ToUpperInvariant(), oracleExitCode, detail);
        WorkspaceIO.WriteJsonAtomic(Path.Combine(candDir, "verification_receipt.json"), receipt);
        WorkspaceIO.WriteJsonAtomic(cmPath, cm with { VerificationStatus = receipt.Verdict });
        return WorkspaceResult<VerificationReceipt>.Success(receipt);
    }

    // Executes TidefrontOracle against the isolated candidate and seals a digest-bound verification receipt.
    public WorkspaceResult<VerificationReceipt> VerifyCandidateWithOracle(string candidateId, string oracleDllPath)
    {
        string candDir = Path.Combine(_root, "candidates", candidateId);
        if (!File.Exists(Path.Combine(candDir, "candidate_manifest.json")))
            return WorkspaceResult<VerificationReceipt>.Fail("EX_CANDIDATE_NOT_FOUND", $"Candidate '{candidateId}' not found.");
        if (!File.Exists(oracleDllPath))
            return WorkspaceResult<VerificationReceipt>.Fail("EX_ORACLE_NOT_FOUND", $"TidefrontOracle DLL not found at '{oracleDllPath}'.");

        WorkspaceManifest m = LoadManifest();
        CandidateManifest cm = WorkspaceIO.ReadJsonShared<CandidateManifest>(Path.Combine(candDir, "candidate_manifest.json"));
        string baseDir = Path.Combine(_root, "versions", $"v{cm.BaseVersion:D4}");

        int rc = RunChild("dotnet", new[]
        {
            oracleDllPath, "verify-candidate",
            "--baseline-dir", baseDir,
            "--candidate-dir", candDir,
            "--request-key", candidateId,
        }, Path.GetDirectoryName(oracleDllPath)!, clearSdkRoot: false, out string output);

        string verdict = rc == 0 ? "PASS" : "FAIL";
        return RecordVerification(candidateId, verdict, rc, output.Trim());
    }

    public WorkspaceResult<ActiveVersionPointer> AcceptCandidate(string candidateId, int expectedVersion, string requestKey)
    {
        if (string.IsNullOrWhiteSpace(requestKey))
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_REQUEST_KEY_REQUIRED", "requestKey is required for accept.");

        using FileStream _ = AcquireWriteLock();
        CleanupIncompleteStagingDirs();
        WorkspaceManifest m = LoadManifest();
        ActiveVersionPointer active = LoadActive();
        List<LedgerEntry> ledger = LoadLedger();

        string candDir = Path.Combine(_root, "candidates", candidateId);
        string cmPath = Path.Combine(candDir, "candidate_manifest.json");
        if (!File.Exists(cmPath))
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_CANDIDATE_NOT_FOUND", $"Candidate '{candidateId}' not found.");
        CandidateManifest cm = WorkspaceIO.ReadJsonShared<CandidateManifest>(cmPath);

        // Durable requestKey idempotency check before version checks so crash retries return exact prior receipt.
        LedgerEntry? prior = ledger.FirstOrDefault(e => string.Equals(e.RequestKey, requestKey, StringComparison.Ordinal));
        if (prior is not null)
        {
            if (!string.Equals(prior.PayloadDigest, cm.CandidateDigest, StringComparison.Ordinal))
                return WorkspaceResult<ActiveVersionPointer>.Fail("EX_REQUEST_CONFLICT",
                    $"Duplicate requestKey '{requestKey}' with conflicting payload digest.");
            return WorkspaceResult<ActiveVersionPointer>.Success(LoadVersionPointerFromDisk(prior.Version, prior.ReceiptId), "Idempotent replay.");
        }

        if (active.ActiveVersion != expectedVersion || cm.BaseVersion != active.ActiveVersion || cm.BaseDigest != active.ContentDigest)
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_STALE_BASE_VERSION",
                $"Stale base version: active=v{active.ActiveVersion} ({active.ContentDigest[..10]}), expected=v{expectedVersion}, candBase=v{cm.BaseVersion}.");

        string recPath = Path.Combine(candDir, "verification_receipt.json");
        if (!File.Exists(recPath))
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_UNVERIFIED_OR_TAMPERED", "Candidate has no verification_receipt.json.");
        VerificationReceipt receipt = WorkspaceIO.ReadJsonShared<VerificationReceipt>(recPath);
        SnapshotDigest rehashed = ComputeSnapshotDigest(candDir, m.WaveRelativePath, m.SceneRelativePath, m.ComponentsRelativePath, m.ProtectionRelativePath, m.HandlerRegistryVersion, m.PolicyVersion);
        if (receipt.Verdict != "PASS" || receipt.CandidateDigest != cm.CandidateDigest || rehashed.ContentDigest != cm.CandidateDigest)
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_UNVERIFIED_OR_TAMPERED",
                $"Candidate failed verification or was tampered post-verify (verdict={receipt.Verdict}, digestMatch={rehashed.ContentDigest == cm.CandidateDigest}).");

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

        using FileStream _ = AcquireWriteLock();
        CleanupIncompleteStagingDirs();
        WorkspaceManifest m = LoadManifest();
        ActiveVersionPointer active = LoadActive();
        List<LedgerEntry> ledger = LoadLedger();

        LedgerEntry? prior = ledger.FirstOrDefault(e => string.Equals(e.RequestKey, requestKey, StringComparison.Ordinal));
        int sourceVersion = prior is not null ? prior.SourceVersion : expectedVersion;
        if (prior is null && active.ActiveVersion != expectedVersion)
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_STALE_BASE_VERSION",
                $"Expected activeVersion={expectedVersion}, found {active.ActiveVersion}.");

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
                return WorkspaceResult<ActiveVersionPointer>.Success(LoadVersionPointerFromDisk(prior.Version, prior.ReceiptId), "Idempotent replay.");
            }

            return CommitNewVersionLocked(m, active, ledger, tmpStage, digest, requestKey, "human_edit", "human", active.ActiveVersion, touched);
        }
        finally
        {
            try { if (Directory.Exists(tmpStage)) Directory.Delete(tmpStage, recursive: true); } catch { }
        }
    }

    // Creates a monotonic vN+1 matching targetVersion, refusing if intervening human edits overlap rollback scope.
    public WorkspaceResult<ActiveVersionPointer> RollbackTo(int targetVersion, int expectedVersion, string requestKey)
    {
        if (string.IsNullOrWhiteSpace(requestKey))
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_REQUEST_KEY_REQUIRED", "requestKey is required.");

        using FileStream _ = AcquireWriteLock();
        CleanupIncompleteStagingDirs();
        WorkspaceManifest m = LoadManifest();
        ActiveVersionPointer active = LoadActive();
        List<LedgerEntry> ledger = LoadLedger();

        string targetDir = Path.Combine(_root, "versions", $"v{targetVersion:D4}");
        if (targetVersion < 1 || targetVersion >= active.ActiveVersion || !Directory.Exists(targetDir))
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_INVALID_ROLLBACK_TARGET",
                $"Target version v{targetVersion:D4} invalid for activeVersion=v{active.ActiveVersion:D4}.");

        SnapshotDigest targetDigest = WorkspaceIO.ReadJsonShared<SnapshotDigest>(Path.Combine(targetDir, "snapshot_digest.json"));
        LedgerEntry? prior = ledger.FirstOrDefault(e => string.Equals(e.RequestKey, requestKey, StringComparison.Ordinal));
        if (prior is not null)
        {
            if (prior.PayloadDigest != targetDigest.ContentDigest)
                return WorkspaceResult<ActiveVersionPointer>.Fail("EX_REQUEST_CONFLICT", $"Duplicate requestKey '{requestKey}' with conflicting rollback target.");
            return WorkspaceResult<ActiveVersionPointer>.Success(LoadVersionPointerFromDisk(prior.Version, prior.ReceiptId));
        }

        if (active.ActiveVersion != expectedVersion)
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_STALE_BASE_VERSION",
                $"Expected activeVersion={expectedVersion}, found {active.ActiveVersion}.");
        if (targetDigest.HandlerRegistryVersion != m.HandlerRegistryVersion)
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_HANDLER_INCOMPATIBLE", "Target snapshot handler version mismatch.");

        // Refuse rollback if any intervening human commit touched targets that differ from targetVersion.
        var humanConflicts = ledger
            .Where(e => e.Version > targetVersion && e.Version <= active.ActiveVersion && e.Actor == "human")
            .SelectMany(static e => e.TouchedTargets)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (humanConflicts.Count > 0)
        {
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_ROLLBACK_CONFLICT",
                $"Rollback to v{targetVersion:D4} would overwrite intervening human edits: [{string.Join(", ", humanConflicts)}].");
        }

        var rolledTargets = ledger
            .Where(e => e.Version > targetVersion && e.Version <= active.ActiveVersion)
            .SelectMany(static e => e.TouchedTargets)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return CommitNewVersionLocked(m, active, ledger, targetDir, targetDigest, requestKey, "rollback", "agent", targetVersion, rolledTargets);
    }

    // Publishes the active snapshot via atlantis_project publish --target windows and verifies digests & closure.
    public WorkspaceResult<PublishActiveReport> PublishActiveWindows(string outDir, string sdkRoot, bool runReplayCheck = true)
    {
        WorkspaceManifest m = LoadManifest();
        ActiveVersionPointer active = LoadActive();
        string activeDir = ResolveActiveDir(active);
        string projectCli = Path.Combine(sdkRoot, "bin", "atlantis_project.exe");
        if (!File.Exists(projectCli))
            return WorkspaceResult<PublishActiveReport>.Fail("EX_SDK_INVALID", $"atlantis_project.exe missing at '{projectCli}'.");

        string tmpBuild = Path.Combine(Path.GetTempPath(), $"atlantis_ex_pub_{Guid.NewGuid():N}");
        string projCopy = Path.Combine(tmpBuild, "ProjectSnapshot");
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
                string exe = Path.Combine(absOut, $"{m.ProjectName}.exe");
                string replay = Path.Combine(activeDir, m.ReplayRelativePath);
                string provOut = Path.Combine(tmpBuild, "pub_prov.json");
                int runRc = RunChild(exe, new[]
                {
                    "--replay", replay, "--present-mode", "immediate",
                    "--save-dir", Path.Combine(tmpBuild, "saves"),
                    "--provenance-out", provOut,
                }, absOut, clearSdkRoot: true, out string runLog);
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
        string sourceSnapshotDir,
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

        WorkspaceIO.CopyProjectTree(sourceSnapshotDir, stageDir);
        WorkspaceIO.WriteJsonAtomic(Path.Combine(stageDir, "snapshot_digest.json"), digest);
        Directory.Move(stageDir, finalDir);

        string receiptId = $"rcpt_{verName}_{Guid.NewGuid():N}"[..20];
        var nextActive = new ActiveVersionPointer(
            nextVer, $"versions/{verName}", digest.ContentDigest,
            digest.WaveSha256, digest.SceneSha256, digest.ComponentsSha256, digest.ProtectionSha256,
            receiptId, "ACCEPTED_PENDING_NEXT_MATCH");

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

    private void TryRecoverOrphanStagingDirs()
    {
        string versionsDir = Path.Combine(_root, "versions");
        if (!Directory.Exists(versionsDir) || Directory.GetDirectories(versionsDir, "*.staging").Length == 0) return;
        try
        {
            using var _ = new FileStream(Path.Combine(_root, LockFile), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            CleanupIncompleteStagingDirs();
        }
        catch (IOException)
        {
            // Another writer currently holds workspace.lock; leave its active staging untouched.
        }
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

    private ActiveVersionPointer LoadVersionPointerFromDisk(int version, string receiptId)
    {
        string rel = $"versions/v{version:D4}";
        SnapshotDigest d = WorkspaceIO.ReadJsonShared<SnapshotDigest>(Path.Combine(_root, rel, "snapshot_digest.json"));
        return new ActiveVersionPointer(version, rel, d.ContentDigest, d.WaveSha256, d.SceneSha256, d.ComponentsSha256, d.ProtectionSha256, receiptId, "ACCEPTED_PENDING_NEXT_MATCH");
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
