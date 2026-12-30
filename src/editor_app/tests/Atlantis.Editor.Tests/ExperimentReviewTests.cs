using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Atlantis.Editor.ExperimentReview;
using Atlantis.Editor.Model.ExperimentReview;
using Atlantis.Experiment.Authoring;
using Atlantis.WebExport.Authoring;

namespace Atlantis.Editor.Tests;

// Spec 0349 (P1-B): headless Experiment Review Studio verification suite (ER-01..ER-08) covering protection overlays,
// candidate diffing, Verify -> Accept, owner human edit staleness, EX_ROLLBACK_CONFLICT, Web intent loop, and CLI/UI parse parity.
public static partial class Program
{
    private const string ErTurret0Guid = "32800000-0000-4000-8000-000000000201";
    private const string ErTurretAnchorGuid = "32800000-0000-4000-8000-000000000105";
    private const string ErBuoyNorthGuid = "32800000-0000-4000-8000-000000000301";
    private const string ErBuoySouthGuid = "32800000-0000-4000-8000-000000000302";

    private static void ExperimentReviewChecks(string repo, string? explicitOracleDll = null)
    {
        string sampleDir = Path.Combine(repo, "examples", "csharp", "Tidefront");
        string tmpRoot = Path.Combine(Path.GetTempPath(), $"atlantis_er_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpRoot);
        try
        {
            string wsDir = Path.Combine(tmpRoot, "ws");
            var model = new ExperimentReviewWorkspaceModel();

            // ER-01: Init/open workspace, active v1 ledger projection, and 16-node protection overlay (5 locked, 2 writable).
            ExperimentReviewActionResult init = model.InitWorkspaceFromProject(sampleDir, wsDir);
            Check(init.Ok && model.IsOpen && model.Active?.ActiveVersion == 1, $"ER-01 init opens v1 ({init.Message})");
            Check(model.LedgerEntries.Count == 1 && model.LedgerEntries[0].Kind == "init", "ER-01 ledger has init v1 entry");
            Check(model.ProtectionOverlay is not null
                && model.ProtectionOverlay.Markers.Count == 16
                && model.ProtectionOverlay.LockedCount == 5
                && model.ProtectionOverlay.WritableCount == 2
                && model.ProtectionOverlay.ChangedCount == 0
                && model.ProtectionOverlay.Edges.Count > 0,
                $"ER-01 protection overlay counts 16/5/2/0, got {model.ProtectionOverlay?.Markers.Count}/{model.ProtectionOverlay?.LockedCount}/{model.ProtectionOverlay?.WritableCount}/{model.ProtectionOverlay?.ChangedCount}");

            // ER-02: Combined AI candidate -> SelectCandidate builds live diff_overlay + ghost vector without disk export.
            var rawWs = new ExperimentWorkspace(wsDir);
            var propRes = rawWs.ProposeCombinedPatch(
                1,
                new WavePatchRequest(1, "wave_3", new[]
                {
                    new WavePatchMove("w3_w01", 2460, "w3_b1"), new WavePatchMove("w3_w02", 2460, "w3_b1"),
                    new WavePatchMove("w3_w03", 2460, "w3_b1"), new WavePatchMove("w3_w04", 2460, "w3_b1"),
                    new WavePatchMove("w3_w05", 2460, "w3_b1"), new WavePatchMove("w3_w06", 2460, "w3_b1"),
                    new WavePatchMove("w3_w07", 3060, "w3_b2"), new WavePatchMove("w3_w08", 3060, "w3_b2"),
                    new WavePatchMove("w3_w09", 3060, "w3_b2"), new WavePatchMove("w3_w10", 3060, "w3_b2"),
                    new WavePatchMove("w3_w11", 3060, "w3_b2"), new WavePatchMove("w3_w12", 3060, "w3_b2"),
                }),
                new ScenePatchRequest(1, new[] { new SceneEntityEdit(ErBuoyNorthGuid, Position: new[] { 3.5f, 0.4f, -2.5f }) }));
            Check(propRes.Ok, "ER-02 combined candidate proposed");
            string candId = propRes.Data!.CandidateId;

            Check(model.Refresh().Ok && model.Candidates.Count == 1 && !model.Candidates[0].IsStale && !model.Candidates[0].CanAccept,
                "ER-02 refresh shows 1 PENDING non-stale candidate with CanAccept=false");
            Check(model.SelectCandidate(candId).Ok, "ER-02 SelectCandidate succeeds");
            Check(model.SelectedDiffOverlay is not null
                && model.SelectedDiffOverlay.ChangedEntities.Count == 1
                && model.SelectedDiffOverlay.ChangedEntities[0].EntityGuid == ErBuoyNorthGuid
                && model.SelectedDiffOverlay.WaveDiff is { MovedSpawns.Count: 12 },
                "ER-02 live diff overlay captures buoy TRS delta and 12 moved spawns");
            ExperimentEntityOverlayMarker buoyMarker = model.ProtectionOverlay!.Markers.Single(m => m.EntityGuid == ErBuoyNorthGuid);
            Check(buoyMarker.IsChanged && buoyMarker.GhostWorldX.HasValue && MathF.Abs(buoyMarker.WorldX - 3.5f) < 1e-4f,
                "ER-02 protection overlay marks buoy_north changed with baseline ghost position");

            // ER-03: Unverified Accept blocked (EX_UNVERIFIED_OR_TAMPERED); Verify -> VERIFIED_PASS -> one-click Accept -> v2.
            ExperimentReviewActionResult unvAcc = model.AcceptCandidate(candId, "er03-unverified");
            Check(!unvAcc.Ok && unvAcc.Code == "EX_UNVERIFIED_OR_TAMPERED" && model.Active!.ActiveVersion == 1,
                $"ER-03 unverified accept refused with EX_UNVERIFIED_OR_TAMPERED, got {unvAcc.Code}");

            string? oracleDll = explicitOracleDll ?? ExperimentReviewWorkspaceModel.TryDiscoverDefaultOracleDll(repo);
            if (!string.IsNullOrWhiteSpace(oracleDll) && File.Exists(oracleDll))
            {
                ExperimentReviewActionResult ver = model.VerifyCandidate(candId, oracleDll);
                Check(ver.Ok && model.Candidates.Single(c => c.Manifest.CandidateId == candId).CanAccept,
                    $"ER-03 TidefrontOracle verifies candidate -> CanAccept=true ({ver.Message})");
            }
            else
            {
                Check(rawWs.RecordVerification(candId, "PASS", 0, "headless-stub", "stub-sha").Ok && model.Refresh().Ok,
                    "ER-03 verification recorded cleanly");
            }
            ExperimentReviewActionResult accV2 = model.AcceptCandidate(candId, "er03-accept-v2");
            Check(accV2.Ok && model.Active!.ActiveVersion == 2 && model.LedgerEntries.Count == 2,
                $"ER-03 AcceptCandidate commits v2 ({accV2.Message})");

            // ER-04: Propose second candidate at v2, then owner CommitHumanTransformEdit on locked turret_0 -> v3 marks v2 candidate STALE.
            ExperimentReviewActionResult prop2 = model.ProposeWritableEntityEdit(ErBuoySouthGuid, position: new[] { 4.2f, 0.4f, 2.6f });
            Check(prop2.Ok && !string.IsNullOrWhiteSpace(prop2.CandidateId), $"ER-04 writable buoy proposal created ({prop2.Message})");
            string staleCandId = prop2.CandidateId!;

            // Hostile propose on locked turret_0 & ancestor refused cleanly.
            ExperimentReviewActionResult badLock = model.ProposeWritableEntityEdit(ErTurret0Guid, position: new[] { 1.0f, 0.8f, -6.0f });
            Check(!badLock.Ok && badLock.Code == "EX_LOCKED_ENTITY", $"ER-04 locked propose refused: {badLock.Code}");
            ExperimentReviewActionResult badAnc = model.ProposeWritableEntityEdit(ErTurretAnchorGuid, position: new[] { -9.5f, 0.0f, 0.0f });
            Check(!badAnc.Ok && badAnc.Code == "EX_LOCKED_ANCESTOR", $"ER-04 locked ancestor propose refused: {badAnc.Code}");

            ExperimentReviewActionResult humV3 = model.CommitHumanTransformEdit(ErTurret0Guid, position: new[] { 0.0f, 0.8f, -6.25f }, requestKey: "er04-human-v3");
            Check(humV3.Ok && model.Active!.ActiveVersion == 3 && model.LedgerEntries[^1].Actor == "human",
                $"ER-04 owner CommitHumanTransformEdit commits v3 ({humV3.Message})");
            ExperimentCandidateView staleView = model.Candidates.Single(c => c.Manifest.CandidateId == staleCandId);
            Check(staleView.IsStale && !staleView.CanAccept, "ER-04 older v2 candidate immediately marked STALE after v3 human edit");

            // ER-05: Overlapping human edit on buoy_north -> RollbackToVersion(1) refused with EX_ROLLBACK_CONFLICT; clean rollback v3->v2 succeeds.
            ExperimentReviewActionResult rbClean = model.RollbackToVersion(1, "er05-rb-conflict-check");
            // v3 human edit touched turret_0, v1->v2 touched wave_3+buoy_north, so rollback v3->v1 conflicts on turret_0!
            Check(!rbClean.Ok && rbClean.Code == "EX_ROLLBACK_CONFLICT" && model.Active!.ActiveVersion == 3,
                $"ER-05 RollbackToVersion(1) across v3 human turret edit refused with EX_ROLLBACK_CONFLICT, got {rbClean.Code}");

            // Clean non-overlapping rollback: commit a v4 buoy_south edit, then roll back to v3 (no human edit between v3 and v4).
            ExperimentReviewActionResult pV4 = model.ProposeWritableEntityEdit(ErBuoySouthGuid, position: new[] { 4.4f, 0.4f, 2.7f });
            Check(pV4.Ok && pV4.CandidateId is not null, "ER-05 v3 buoy_south proposal created");
            if (!string.IsNullOrWhiteSpace(oracleDll) && File.Exists(oracleDll))
                Check(model.VerifyCandidate(pV4.CandidateId!, oracleDll).Ok, "ER-05 v4 candidate verified");
            else
                Check(rawWs.RecordVerification(pV4.CandidateId!, "PASS", 0, "stub", "stub-sha").Ok && model.Refresh().Ok, "ER-05 v4 verified");
            Check(model.AcceptCandidate(pV4.CandidateId!, "er05-accept-v4").Ok && model.Active!.ActiveVersion == 4, "ER-05 v4 accepted");
            ExperimentReviewActionResult rbV5 = model.RollbackToVersion(3, "er05-rb-v3");
            Check(rbV5.Ok && model.Active!.ActiveVersion == 5, $"ER-05 non-overlapping rollback v4->v3 commits monotonic v5 ({rbV5.Message})");

            // ER-06: One-click ExportWebBundle -> round-trip ImportWebIntentFile (propose PENDING, locked refusal, stale refusal, owner asHuman).
            string webOut = Path.Combine(tmpRoot, "web_export");
            var expRes = model.ExportWebBundle(webOut);
            Check(expRes.Ok && File.Exists(expRes.Data!.GltfPath) && File.Exists(expRes.Data.ObjectMapPath),
                $"ER-06 ExportWebBundle succeeded ({expRes.Message})");

            using JsonDocument omDoc = JsonDocument.Parse(File.ReadAllText(expRes.Data!.ObjectMapPath));
            JsonElement prov = omDoc.RootElement.GetProperty("provenance");
            string intentPath = Path.Combine(tmpRoot, "intent_valid.json");
            File.WriteAllText(intentPath, JsonSerializer.Serialize(new
            {
                schema = WebIntentDocument.SchemaId,
                baseVersion = 5,
                baseDigest = prov.GetProperty("contentDigest").GetString(),
                sceneSha256 = prov.GetProperty("sceneSha256").GetString(),
                protectionSha256 = prov.GetProperty("protectionSha256").GetString(),
                actor = "editor_web_reviewer",
                selectedEntityGuids = new[] { ErBuoyNorthGuid },
                edits = new[] { new { entityGuid = ErBuoyNorthGuid, position = new[] { 3.9f, 0.4f, -2.2f } } },
                notes = "ER-06 browser intent round-trip",
            }));
            ExperimentReviewActionResult impProp = model.ImportWebIntentFile(intentPath, asHuman: false);
            Check(impProp.Ok && impProp.CandidateId is not null && model.Active!.ActiveVersion == 5,
                $"ER-06 ImportWebIntentFile propose-only creates PENDING candidate without advancing v5 ({impProp.Message})");

            string lockedIntentPath = Path.Combine(tmpRoot, "intent_locked.json");
            File.WriteAllText(lockedIntentPath, JsonSerializer.Serialize(new
            {
                schema = WebIntentDocument.SchemaId,
                baseVersion = 5,
                baseDigest = prov.GetProperty("contentDigest").GetString(),
                sceneSha256 = prov.GetProperty("sceneSha256").GetString(),
                protectionSha256 = prov.GetProperty("protectionSha256").GetString(),
                actor = "editor_web_reviewer",
                selectedEntityGuids = new[] { ErTurret0Guid },
                edits = new[] { new { entityGuid = ErTurret0Guid, position = new[] { 1.0f, 0.8f, -6.25f } } },
                notes = "hostile locked intent",
            }));
            ExperimentReviewActionResult impLocked = model.ImportWebIntentFile(lockedIntentPath, asHuman: false);
            Check(!impLocked.Ok && impLocked.Code == "EX_LOCKED_ENTITY", $"ER-06 locked web intent refused: {impLocked.Code}");

            ExperimentReviewActionResult impHuman = model.ImportWebIntentFile(intentPath, asHuman: true, requestKey: "er06-web-human-v6");
            Check(impHuman.Ok && model.Active!.ActiveVersion == 6, $"ER-06 owner asHuman web intent commits v6 ({impHuman.Message})");

            ExperimentReviewActionResult impStale = model.ImportWebIntentFile(intentPath, asHuman: false);
            Check(!impStale.Ok && impStale.Code == "EX_STALE_BASE_VERSION", $"ER-06 stale v5 web intent refused after v6 commit: {impStale.Code}");

            // ER-07: CLI flag parsing for --experiment-review / --experiment-review-smoke and zero-Avalonia model invariant.
            var parsedLaunch = Atlantis.Editor.Program.ParseArgs(new[] { "--experiment-review", wsDir });
            Check(parsedLaunch.Error is null && parsedLaunch.ExperimentReviewMode && !parsedLaunch.ExperimentReviewSmoke
                && string.Equals(parsedLaunch.ExperimentReviewWorkspace, Path.GetFullPath(wsDir), StringComparison.OrdinalIgnoreCase),
                "ER-07 ParseArgs handles --experiment-review <workspace>");
            var parsedSmoke = Atlantis.Editor.Program.ParseArgs(new[] { "--experiment-review-smoke", wsDir });
            Check(parsedSmoke.Error is null && parsedSmoke.ExperimentReviewMode && parsedSmoke.ExperimentReviewSmoke,
                "ER-07 ParseArgs handles --experiment-review-smoke <workspace>");
            Check(typeof(ExperimentReviewWindow).IsSubclassOf(typeof(Avalonia.Controls.Window))
                && typeof(ExperimentProtectionMapPanel).IsSubclassOf(typeof(Avalonia.Controls.Control))
                && typeof(ExperimentReviewInspectorPanel).IsSubclassOf(typeof(Avalonia.Controls.UserControl)),
                "ER-07 ExperimentReview Avalonia control types inherit Window/Control/UserControl");

            // RC-08 (Spec 0351 R3/R4): ExperimentReviewWorkspaceModel opens second slice SignalOutpost with pulse/rebase diagnostics.
            string outpostDir = Path.Combine(repo, "examples", "csharp", "SignalOutpost");
            string outpostWsDir = Path.Combine(tmpRoot, "outpost_ws");
            var outpostModel = new ExperimentReviewWorkspaceModel();
            ExperimentReviewActionResult soInit = outpostModel.InitWorkspaceFromProject(outpostDir, outpostWsDir);
            Check(soInit.Ok && outpostModel.ProtectionOverlay is { Markers.Count: 10, LockedCount: 4, WritableCount: 2 },
                $"RC-08 ExperimentReview opens SignalOutpost (10 nodes / 4 locked / 2 writable): {soInit.Message}");
            Check(outpostModel.Diagnostics is not null
                && outpostModel.Diagnostics.ScheduleAnalysis.GroupId == "phase_2"
                && outpostModel.Diagnostics.ScheduleAnalysis.PeakConcurrentActive == 4
                && outpostModel.Diagnostics.ScheduleAnalysis.PulseCount == 3,
                "RC-08 ExperimentReview surfaces SignalOutpost phase_2 pulse/peak diagnostics");

            var soProp = outpostModel.ProposeWritableEntityEdit("35100000-0000-4000-8000-000000000301", position: new[] { -3.4f, 0.5f, 4.4f });
            Check(soProp.Ok && soProp.CandidateId is not null, "RC-08 SignalOutpost sensor_pod_alpha proposal created");
            var soHum = outpostModel.CommitHumanTransformEdit("35100000-0000-4000-8000-000000000302", position: new[] { 5.1f, 0.5f, 4.9f }, requestKey: "rc08-human-v2");
            Check(soHum.Ok && outpostModel.Active!.ActiveVersion == 2, "RC-08 SignalOutpost owner edit commits v2");
            Check(outpostModel.SelectCandidate(soProp.CandidateId).Ok
                && outpostModel.IsInspectingReadOnlySnapshot
                && outpostModel.Diagnostics?.RebaseDiff is { FromVersion: 1, ToVersion: 2, ChangedEntities.Count: 1 },
                "RC-08 selecting stale SignalOutpost candidate marks view read-only and populates Diagnostics.RebaseDiff");

            // B02: Historical version & stale candidate views are strictly read-only; partial edits on active preserve untouched fields.
            var staleEditAttempt = outpostModel.ProposeWritableEntityEdit("35100000-0000-4000-8000-000000000301", position: new[] { -3.0f, 0.5f, 4.0f });
            Check(!staleEditAttempt.Ok && staleEditAttempt.Code == "EX_STALE_BASE_VERSION",
                $"B02 stale candidate edit must fail EX_STALE_BASE_VERSION, got {staleEditAttempt.Code}");

            string b02WsDir = Path.Combine(tmpRoot, "b02_history_ws");
            var b02Model = new ExperimentReviewWorkspaceModel();
            Check(b02Model.InitWorkspaceFromProject(sampleDir, b02WsDir).Ok, "B02 init Tidefront workspace");
            b02Model.SelectEntity(ErBuoyNorthGuid);
            Check(b02Model.CommitHumanTransformEdit(ErBuoyNorthGuid, position: new[] { 5f, 0.4f, -2.5f }, scale: new[] { 2f, 2f, 2f }, requestKey: "b02-v2").Ok
                && b02Model.Active!.ActiveVersion == 2, "B02 commit active v2 with X=5, scale=2");
            Check(b02Model.SelectHistoricalVersion(1).Ok && b02Model.IsInspectingReadOnlySnapshot, "B02 select historical v1 marks read-only");
            var histTrs = b02Model.GetSelectedEntityNode()!.LocalTrs;
            var histCommit = b02Model.CommitHumanTransformEdit(ErBuoyNorthGuid, histTrs.Position, new[] { 0f, 1.1f, 0f }, histTrs.Scale, requestKey: "b02-stale-hist");
            Check(!histCommit.Ok && histCommit.Code == "EX_STALE_BASE_VERSION" && b02Model.Active!.ActiveVersion == 2,
                $"B02 historical v1 commit refused with EX_STALE_BASE_VERSION, got {histCommit.Code}");
            Check(b02Model.SelectHistoricalVersion(null).Ok && !b02Model.IsInspectingReadOnlySnapshot, "B02 switch back to active v2");
            var wrongVerCommit = b02Model.CommitHumanTransformEdit(ErBuoyNorthGuid, rotation: new[] { 0f, 1.1f, 0f }, expectedSourceVersion: 1);
            Check(!wrongVerCommit.Ok && wrongVerCommit.Code == "EX_STALE_BASE_VERSION", "B02 mismatched expectedSourceVersion refused");
            var rotOnlyCommit = b02Model.CommitHumanTransformEdit(ErBuoyNorthGuid, rotation: new[] { 0f, 1.1f, 0f }, requestKey: "b02-v3-rot", expectedSourceVersion: 2, expectedSourceDigest: b02Model.Active!.ContentDigest);
            Check(rotOnlyCommit.Ok && b02Model.Active!.ActiveVersion == 3, $"B02 active rotation-only commit succeeds ({rotOnlyCommit.Message})");
            var v3Trs = b02Model.GetSelectedEntityNode()!.LocalTrs;
            Check(MathF.Abs(v3Trs.Position[0] - 5f) < 1e-4f && MathF.Abs(v3Trs.RotationEulerYxz[1] - 1.1f) < 1e-4f && MathF.Abs(v3Trs.Scale[0] - 2f) < 1e-4f,
                $"B02 v3 preserves X=5 & scale=2 while updating rotY=1.1, got X={v3Trs.Position[0]} rotY={v3Trs.RotationEulerYxz[1]} scl={v3Trs.Scale[0]}");

            // PT-08 (Spec 0353 R4/R5): ExperimentReviewWorkspaceModel runs playtest triage, flags HasAnomaly on ProtectionOverlay, and executes propose-only RunAutoRepair.
            Check(outpostModel.SelectCandidate(null).Ok, "PT-08 return to active v2 before proposing new candidate");
            var soBadProp = outpostModel.ProposeWritableEntityEdit("35100000-0000-4000-8000-000000000301", position: new[] { 0.4f, 1.5f, -4.0f });
            Check(soBadProp.Ok && soBadProp.CandidateId is not null, "PT-08 SignalOutpost clearance-violating candidate proposed at v2");
            string soBadCandId = soBadProp.CandidateId!;

            ExperimentReviewActionResult ptFail = outpostModel.RunPlaytest(candidateId: soBadCandId);
            Check(!ptFail.Ok && ptFail.Code == "PT_ANOMALIES_FOUND"
                && outpostModel.SelectedPlaytestTriage is { Verdict: "FAIL", TriageStatus: "NEEDS_REPAIR" }
                && outpostModel.ProtectionOverlay is { AnomalyCount: 1 }
                && outpostModel.ProtectionOverlay.Markers.Single(static m => m.EntityGuid == "35100000-0000-4000-8000-000000000301").HasAnomaly,
                "PT-08 RunPlaytest localizes clearance anomaly and marks HasAnomaly on ProtectionOverlay");

            ExperimentReviewActionResult ptRepair = outpostModel.RunAutoRepair(soBadCandId);
            Check(ptRepair.Ok && ptRepair.CandidateId is not null && ptRepair.CandidateId != soBadCandId
                && outpostModel.Active!.ActiveVersion == 2
                && outpostModel.SelectedPlaytestTriage is { Verdict: "PASS", TriageStatus: "READY_FOR_REVIEW", Score: 100 }
                && outpostModel.ProtectionOverlay is { AnomalyCount: 0 },
                $"PT-08 RunAutoRepair creates passing repaired PENDING candidate without advancing v2 ({ptRepair.Message})");
        }
        finally
        {
            try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, recursive: true); } catch { }
        }
    }
}
