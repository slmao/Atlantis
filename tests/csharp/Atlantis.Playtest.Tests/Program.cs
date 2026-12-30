using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Experiment.Authoring;
using Atlantis.Rules.Core;

namespace Atlantis.Playtest.Tests;

// Spec 0353 / ADR 0387 (P2-A) Tier 1 deterministic playtest critique, anomaly localization, trace ingestion, and bounded auto-repair suite (PT-01..PT-07).
public static class Program
{
    private const string TfTurret0Guid = "32800000-0000-4000-8000-000000000201";
    private const string TfBuoyNorthGuid = "32800000-0000-4000-8000-000000000301";
    private const string TfBuoySouthGuid = "32800000-0000-4000-8000-000000000302";

    private const string SoBeaconGuid = "35100000-0000-4000-8000-000000000201";
    private const string SoPodAlphaGuid = "35100000-0000-4000-8000-000000000301";
    private const string SoPodBetaGuid = "35100000-0000-4000-8000-000000000302";

    public static int Main(string[] args)
    {
        string? tidefrontDir = null, outpostDir = null, cliDll = null, oracleDll = null;
        for (int i = 0; i + 1 < args.Length; i += 2)
        {
            if (args[i] == "--tidefront-dir") tidefrontDir = args[i + 1];
            else if (args[i] == "--outpost-dir") outpostDir = args[i + 1];
            else if (args[i] == "--cli-dll") cliDll = args[i + 1];
            else if (args[i] == "--oracle-dll") oracleDll = args[i + 1];
        }
        if (string.IsNullOrWhiteSpace(tidefrontDir) || string.IsNullOrWhiteSpace(outpostDir))
        {
            Console.Error.WriteLine("usage: Atlantis.Playtest.Tests --tidefront-dir <dir> --outpost-dir <dir> [--cli-dll <dll>] [--oracle-dll <dll>]");
            return 2;
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), $"atlantis_pt_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        int passed = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException("FAILED: " + label);
            passed++;
        }

        try
        {
            // PT-01: Strict atlantis.playtest_spec/1 parsing + byte-identical playtest_triage.json without digest/template drift.
            using (JsonDocument badUnk = JsonDocument.Parse("""{"schema":"atlantis.playtest_spec/1","bogusField":123}"""))
            {
                var r = PlaytestSpecCodec.Parse(badUnk.RootElement);
                Check(!r.Ok && r.Code == "EX_UNKNOWN_PATCH_FIELD", "PT-01 rejects unknown root spec field");
            }
            using (JsonDocument badSchema = JsonDocument.Parse("""{"schema":"atlantis.playtest_spec/99"}"""))
            {
                var r = PlaytestSpecCodec.Parse(badSchema.RootElement);
                Check(!r.Ok && r.Code == "EX_INVALID_PLAYTEST_SPEC", "PT-01 rejects wrong schema version");
            }
            using (JsonDocument badBounds = JsonDocument.Parse("""{"schema":"atlantis.playtest_spec/1","minPulses":5,"maxPulses":2}"""))
            {
                var r = PlaytestSpecCodec.Parse(badBounds.RootElement);
                Check(!r.Ok && r.Code == "EX_INVALID_PLAYTEST_SPEC", "PT-01 rejects minPulses > maxPulses");
            }
            using (JsonDocument badGuid = JsonDocument.Parse("""{"schema":"atlantis.playtest_spec/1","entityBounds":[{"entityGuid":"not-a-guid","minPosition":[0,0,0]}]}"""))
            {
                var r = PlaytestSpecCodec.Parse(badGuid.RootElement);
                Check(!r.Ok && r.Code == "EX_INVALID_PLAYTEST_SPEC", "PT-01 rejects invalid entityBounds GUID");
            }
            using (JsonDocument badNeg = JsonDocument.Parse("""{"schema":"atlantis.playtest_spec/1","minDistanceFromLocked":-1.0}"""))
            {
                var r = PlaytestSpecCodec.Parse(badNeg.RootElement);
                Check(!r.Ok && r.Code == "EX_INVALID_PLAYTEST_SPEC", "PT-01 rejects negative minDistanceFromLocked");
            }

            string tfWsDir = Path.Combine(tempRoot, "tf_ws");
            Check(ExperimentWorkspace.Init(tidefrontDir, tfWsDir).Ok, "PT-01 Tidefront workspace init succeeds");
            var tfWs = new ExperimentWorkspace(tfWsDir);

            // Active baseline passes default playtest spec cleanly.
            var tfBaseEval = tfWs.EvaluatePlaytest();
            Check(tfBaseEval.Ok && tfBaseEval.Data!.Verdict == "PASS" && tfBaseEval.Data.TriageStatus == "READY_FOR_REVIEW" && tfBaseEval.Data.Score == 100,
                $"PT-01 Tidefront active v1 passes default playtest spec (verdict={tfBaseEval.Data?.Verdict}, anomalies={tfBaseEval.Data?.Anomalies.Count})");

            // Propose a benign candidate and verify repeated EvaluatePlaytest produces byte-identical playtest_triage.json without changing digest.
            var benignProp = tfWs.ProposeScenePatch(new ScenePatchRequest(1, new[] { new SceneEntityEdit(TfBuoyNorthGuid, Position: new[] { 3.25f, 0.4f, -2.5f }) }));
            Check(benignProp.Ok, "PT-01 benign candidate proposed");
            string benignCandId = benignProp.Data!.CandidateId;
            string digestBefore = tfWs.ResolveSnapshotForExport(candidateId: benignCandId).Data!.ContentDigest;

            var ptRun1 = tfWs.EvaluatePlaytest(benignCandId);
            Check(ptRun1.Ok && ptRun1.Data!.Verdict == "PASS", "PT-01 first candidate playtest passes");
            string triageFile = Path.Combine(tfWsDir, "candidates", benignCandId, "playtest_triage.json");
            Check(File.Exists(triageFile), "PT-01 playtest_triage.json persisted under candidate dir");
            byte[] bytes1 = File.ReadAllBytes(triageFile);

            var ptRun2 = tfWs.EvaluatePlaytest(benignCandId);
            Check(ptRun2.Ok, "PT-01 second candidate playtest succeeds");
            byte[] bytes2 = File.ReadAllBytes(triageFile);
            Check(bytes1.SequenceEqual(bytes2), "PT-01 repeated playtest_triage.json is byte-identical");
            string digestAfter = tfWs.ResolveSnapshotForExport(candidateId: benignCandId).Data!.ContentDigest;
            Check(digestBefore == digestAfter, "PT-01 playtest_triage.json does not alter candidate snapshot digest");
            Check(tfWs.LoadCachedPlaytestTriage(benignCandId)?.Verdict == "PASS", "PT-01 LoadCachedPlaytestTriage round-trips cleanly");

            // PT-02: Schedule anomaly localization on Tidefront and SignalOutpost (including phase_1 carryover spike).
            // Tidefront: jam 12 spawns into two overlapping ticks 2460 & 2520 -> peak=12 (>6), 1 merged pulse (<2).
            var tfBrokenSched = tfWs.ProposeWavePatch(new WavePatchRequest(1, "wave_3", new[]
            {
                new WavePatchMove("w3_w01", 2460, "jam_a"), new WavePatchMove("w3_w02", 2460, "jam_a"),
                new WavePatchMove("w3_w03", 2460, "jam_a"), new WavePatchMove("w3_w04", 2460, "jam_a"),
                new WavePatchMove("w3_w05", 2460, "jam_a"), new WavePatchMove("w3_w06", 2460, "jam_a"),
                new WavePatchMove("w3_w07", 2520, "jam_b"), new WavePatchMove("w3_w08", 2520, "jam_b"),
                new WavePatchMove("w3_w09", 2520, "jam_b"), new WavePatchMove("w3_w10", 2520, "jam_b"),
                new WavePatchMove("w3_w11", 2520, "jam_b"), new WavePatchMove("w3_w12", 2520, "jam_b"),
            }));
            Check(tfBrokenSched.Ok, "PT-02 Tidefront jammed schedule candidate proposed");
            var tfJamEval = tfWs.EvaluatePlaytest(tfBrokenSched.Data!.CandidateId);
            Check(tfJamEval.Ok && tfJamEval.Data!.Verdict == "FAIL" && tfJamEval.Data.TriageStatus == "NEEDS_REPAIR",
                "PT-02 Tidefront jammed schedule flagged FAIL/NEEDS_REPAIR");
            Check(tfJamEval.Data!.Anomalies.Any(static a => a.Code == "PT_PEAK_EXCEEDED" && a.AtTick == 2520 && a.ItemIds.Count == 12),
                "PT-02 localized PT_PEAK_EXCEEDED at tick 2520 with all 12 active items");
            Check(tfJamEval.Data.Anomalies.Any(static a => a.Code == "PT_PULSE_COUNT"),
                "PT-02 localized PT_PULSE_COUNT for collapsed 1-pulse window");

            // Tidefront tight breather: 2 pulses separated by only 10 ticks (< minInteriorBreatherTicks=40).
            var tfTightBreather = tfWs.ProposeWavePatch(new WavePatchRequest(1, "wave_3", new[]
            {
                new WavePatchMove("w3_w01", 2460, "b1"), new WavePatchMove("w3_w02", 2460, "b1"),
                new WavePatchMove("w3_w03", 2460, "b1"), new WavePatchMove("w3_w04", 2460, "b1"),
                new WavePatchMove("w3_w05", 2460, "b1"), new WavePatchMove("w3_w06", 2460, "b1"),
                new WavePatchMove("w3_w07", 2650, "b2"), new WavePatchMove("w3_w08", 2650, "b2"),
                new WavePatchMove("w3_w09", 2650, "b2"), new WavePatchMove("w3_w10", 2650, "b2"),
                new WavePatchMove("w3_w11", 2650, "b2"), new WavePatchMove("w3_w12", 2650, "b2"),
            }));
            Check(tfTightBreather.Ok, "PT-02 Tidefront tight-breather candidate proposed");
            var tfBrEval = tfWs.EvaluatePlaytest(tfTightBreather.Data!.CandidateId);
            Check(tfBrEval.Ok && tfBrEval.Data!.Anomalies.Any(static a => a.Code == "PT_BREATHER_TOO_SHORT" && a.AtTick == 2640),
                "PT-02 localized PT_BREATHER_TOO_SHORT at tick 2640 (10t < 40t)");

            // SignalOutpost: move p2_s01..p2_s04 onto tick 1220 colliding with phase_1 carryover p1_s02 [1140, 1240) -> peak=5@1220!
            string soWsDir = Path.Combine(tempRoot, "so_ws");
            Check(ExperimentWorkspace.Init(outpostDir, soWsDir).Ok, "PT-02 SignalOutpost workspace init succeeds");
            var soWs = new ExperimentWorkspace(soWsDir);
            Check(soWs.EvaluatePlaytest().Data!.Verdict == "PASS", "PT-02 SignalOutpost active v1 passes default playtest spec");

            var soCarryBroken = soWs.ProposeWavePatch(new WavePatchRequest(1, "phase_2", new[]
            {
                new WavePatchMove("p2_s01", 1220, "p2_carry_hit"),
                new WavePatchMove("p2_s02", 1220, "p2_carry_hit"),
                new WavePatchMove("p2_s03", 1220, "p2_carry_hit"),
                new WavePatchMove("p2_s04", 1220, "p2_carry_hit"),
            }));
            Check(soCarryBroken.Ok, "PT-02 SignalOutpost carryover-collision candidate proposed");
            var soCarryEval = soWs.EvaluatePlaytest(soCarryBroken.Data!.CandidateId);
            Check(soCarryEval.Ok && soCarryEval.Data!.Verdict == "FAIL"
                && soCarryEval.Data.Anomalies.Any(static a => a.Code == "PT_PEAK_EXCEEDED" && a.AtTick == 1220 && a.ItemIds.Contains("p1_s02")),
                "PT-02 SignalOutpost localized phase_1 carryover spike PT_PEAK_EXCEEDED@1220 including p1_s02");

            // PT-03: Spatial anomalies (PT_ENTITY_OUT_OF_BOUNDS + PT_LOCKED_CLEARANCE_VIOLATION) on both games.
            // Tidefront: push buoy_north to [-9.5, 0.8, -6.5] (0.5m from locked turret_0 at [-10, 0.8, -6.5]) AND outside X>=-6 bound.
            var tfSpatialCand = tfWs.ProposeScenePatch(new ScenePatchRequest(1, new[]
            {
                new SceneEntityEdit(TfBuoyNorthGuid, Position: new[] { -9.5f, 0.8f, -6.5f }),
            }));
            Check(tfSpatialCand.Ok, "PT-03 Tidefront spatial anomaly candidate proposed");
            var tfSpatialSpec = new PlaytestSpec(
                PlaytestSpec.SchemaId,
                MinPulses: 2, MaxPulses: 6, MinPeakConcurrent: 2, MaxPeakConcurrent: 6,
                MinInteriorBreatherTicks: 40, MaxItemsPerTick: 6, MinDistanceFromLocked: 1.5f,
                EntityBounds: new[] { new PlaytestEntityBoundsRule(TfBuoyNorthGuid, new[] { -6.0f, 0.0f, -8.0f }, new[] { 8.0f, 2.0f, 8.0f }) });
            var tfSpEval = tfWs.EvaluatePlaytest(tfSpatialCand.Data!.CandidateId, tfSpatialSpec);
            Check(tfSpEval.Ok && tfSpEval.Data!.Verdict == "FAIL"
                && tfSpEval.Data.Anomalies.Any(static a => a.Code == "PT_ENTITY_OUT_OF_BOUNDS" && a.EntityGuid == TfBuoyNorthGuid)
                && tfSpEval.Data.Anomalies.Any(static a => a.Code == "PT_LOCKED_CLEARANCE_VIOLATION" && a.EntityGuid == TfBuoyNorthGuid),
                "PT-03 Tidefront localized both PT_ENTITY_OUT_OF_BOUNDS and PT_LOCKED_CLEARANCE_VIOLATION on buoy_north");

            // SignalOutpost: move sensor_pod_alpha to [0.4, 1.5, -4.0] (0.4m from locked beacon_core at [0, 1.5, -4.0]).
            var soSpatialCand = soWs.ProposeScenePatch(new ScenePatchRequest(1, new[]
            {
                new SceneEntityEdit(SoPodAlphaGuid, Position: new[] { 0.4f, 1.5f, -4.0f }),
            }));
            Check(soSpatialCand.Ok, "PT-03 SignalOutpost spatial clearance candidate proposed");
            var soSpEval = soWs.EvaluatePlaytest(soSpatialCand.Data!.CandidateId);
            Check(soSpEval.Ok && soSpEval.Data!.Verdict == "FAIL"
                && soSpEval.Data.Anomalies.Any(static a => a.Code == "PT_LOCKED_CLEARANCE_VIOLATION" && a.EntityGuid == SoPodAlphaGuid),
                "PT-03 SignalOutpost localized PT_LOCKED_CLEARANCE_VIOLATION on sensor_pod_alpha");

            // PT-04: Runtime atlantis.playtest_trace/1 ingestion maps failed assertions with exact tick & rule name.
            string traceFile = Path.Combine(tempRoot, "sample_playtest_trace.json");
            File.WriteAllText(traceFile, """
            {
              "schema": "atlantis.playtest_trace/1",
              "applicationName": "Tidefront",
              "sceneGuid": "32800000-0000-4000-8000-000000000001",
              "fixedTicks": 3600,
              "exitCode": 1,
              "allAssertionsPassed": false,
              "failedAssertionCount": 1,
              "eventsCount": 0,
              "assertionsCount": 2,
              "metricsCount": 0,
              "entries": [
                { "tick": 120, "elapsedSeconds": 2.0, "kind": "Assertion", "name": "core_hp_positive", "passed": true, "detail": "ok" },
                { "tick": 2520, "elapsedSeconds": 42.0, "kind": "Assertion", "name": "wave3_burst_survivable", "passed": false, "detail": "hull dropped below 0" }
              ]
            }
            """, Encoding.UTF8);
            var traceEval = tfWs.EvaluatePlaytest(benignCandId, traceReportPath: traceFile);
            Check(traceEval.Ok && traceEval.Data!.Verdict == "FAIL"
                && traceEval.Data.RuntimeTraceSummary is { ApplicationName: "Tidefront", FixedTicks: 3600, TotalAssertions: 2, FailedAssertions: 1, ExitCode: 1 }
                && traceEval.Data.Anomalies.Any(static a => a.Code == "PT_RUNTIME_ASSERTION_FAILED" && a.AtTick == 2520 && a.Message.Contains("wave3_burst_survivable", StringComparison.Ordinal)),
                "PT-04 runtime trace ingestion maps failed assertion to PT_RUNTIME_ASSERTION_FAILED@2520");

            string badTraceFile = Path.Combine(tempRoot, "bad_trace.json");
            File.WriteAllText(badTraceFile, """{"schema":"wrong.trace/1"}""", Encoding.UTF8);
            var badTraceRes = tfWs.EvaluatePlaytest(benignCandId, traceReportPath: badTraceFile);
            Check(!badTraceRes.Ok && badTraceRes.Code == "EX_INVALID_TRACE", "PT-04 rejects unknown trace schema with EX_INVALID_TRACE");

            // PT-05: Closed-loop ProposeAutoRepairCandidate repairs broken combined candidate (schedule + spatial) -> passes re-playtest -> TidefrontOracle verify -> accept v2.
            var brokenCombined = tfWs.ProposeCombinedPatch(
                1,
                new WavePatchRequest(1, "wave_3", new[]
                {
                    new WavePatchMove("w3_w01", 2460, "bad_1"), new WavePatchMove("w3_w02", 2460, "bad_1"),
                    new WavePatchMove("w3_w03", 2460, "bad_1"), new WavePatchMove("w3_w04", 2460, "bad_1"),
                    new WavePatchMove("w3_w05", 2460, "bad_1"), new WavePatchMove("w3_w06", 2460, "bad_1"),
                    new WavePatchMove("w3_w07", 2520, "bad_2"), new WavePatchMove("w3_w08", 2520, "bad_2"),
                    new WavePatchMove("w3_w09", 2520, "bad_2"), new WavePatchMove("w3_w10", 2520, "bad_2"),
                    new WavePatchMove("w3_w11", 2520, "bad_2"), new WavePatchMove("w3_w12", 2520, "bad_2"),
                }),
                new ScenePatchRequest(1, new[]
                {
                    new SceneEntityEdit(TfBuoyNorthGuid, Position: new[] { 22.0f, 0.4f, -2.5f }),
                }));
            Check(brokenCombined.Ok, "PT-05 broken combined Tidefront candidate proposed");
            string brokenCandId = brokenCombined.Data!.CandidateId;
            string brokenDigestBefore = tfWs.ResolveSnapshotForExport(candidateId: brokenCandId).Data!.ContentDigest;

            var repairSpec = new PlaytestSpec(
                PlaytestSpec.SchemaId,
                MinPulses: 2, MaxPulses: 4, MinPeakConcurrent: 2, MaxPeakConcurrent: 6,
                MinInteriorBreatherTicks: 90, MaxItemsPerTick: 6, MinDistanceFromLocked: 1.5f,
                EntityBounds: new[] { new PlaytestEntityBoundsRule(TfBuoyNorthGuid, new[] { -6.0f, 0.0f, -8.0f }, new[] { 6.0f, 2.0f, 8.0f }) });

            var preRepairEval = tfWs.EvaluatePlaytest(brokenCandId, repairSpec);
            Check(preRepairEval.Ok && preRepairEval.Data!.Verdict == "FAIL"
                && preRepairEval.Data.SuggestedRepair is not null
                && preRepairEval.Data.SuggestedRepair.WaveMoves.Count == 12
                && preRepairEval.Data.SuggestedRepair.SceneEdits.Count == 1,
                "PT-05 pre-repair evaluation localizes schedule+spatial defects and synthesizes suggestedRepair");

            var repaired = tfWs.ProposeAutoRepairCandidate(brokenCandId, repairSpec);
            Check(repaired.Ok && repaired.Data!.CandidateId != brokenCandId && repaired.Data.VerificationStatus == "PENDING",
                $"PT-05 ProposeAutoRepairCandidate created new isolated PENDING candidate ({repaired.Message})");
            string repairedCandId = repaired.Data!.CandidateId;

            // Source broken candidate untouched, active version still v1!
            Check(tfWs.ResolveSnapshotForExport(candidateId: brokenCandId).Data!.ContentDigest == brokenDigestBefore,
                "PT-05 broken source candidate remains untouched");
            Check(tfWs.GetStatus().Data!.Active.ActiveVersion == 1, "PT-05 ProposeAutoRepairCandidate never advances active version");

            var postRepairEval = tfWs.EvaluatePlaytest(repairedCandId, repairSpec);
            Check(postRepairEval.Ok && postRepairEval.Data!.Verdict == "PASS"
                && postRepairEval.Data.TriageStatus == "READY_FOR_REVIEW" && postRepairEval.Data.Score == 100
                && postRepairEval.Data.Anomalies.Count == 0,
                $"PT-05 repaired candidate passes re-playtest with score=100 (anomalies={postRepairEval.Data?.Anomalies.Count})");

            // Verify repaired Tidefront candidate through real TidefrontOracle -> Accept v2!
            if (!string.IsNullOrWhiteSpace(oracleDll) && File.Exists(oracleDll))
            {
                var ver = tfWs.VerifyCandidateWithOracle(repairedCandId, oracleDll);
                Check(ver.Ok && ver.Data!.Verdict == "PASS", $"PT-05 TidefrontOracle verified repaired candidate ({ver.Data?.Detail})");
            }
            else
            {
                Check(tfWs.RecordVerification(repairedCandId, "PASS", 0, "offline-stub", "stub-sha").Ok, "PT-05 verification recorded");
            }
            var accV2 = tfWs.AcceptCandidate(repairedCandId, 1, "pt05-accept-repaired-v2");
            Check(accV2.Ok && accV2.Data!.ActiveVersion == 2, $"PT-05 repaired candidate accepted cleanly as v2 ({accV2.Message})");

            // Also prove carryover-aware SignalOutpost auto-repair (schedule carryover + spatial clearance).
            var soBrokenComb = soWs.ProposeCombinedPatch(
                1,
                new WavePatchRequest(1, "phase_2", new[]
                {
                    new WavePatchMove("p2_s01", 1220, "bad_c"), new WavePatchMove("p2_s02", 1220, "bad_c"),
                    new WavePatchMove("p2_s03", 1220, "bad_c"), new WavePatchMove("p2_s04", 1220, "bad_c"),
                }),
                new ScenePatchRequest(1, new[] { new SceneEntityEdit(SoPodAlphaGuid, Position: new[] { 0.4f, 1.5f, -4.0f }) }));
            Check(soBrokenComb.Ok, "PT-05 SignalOutpost broken combined candidate proposed");
            var soRepaired = soWs.ProposeAutoRepairCandidate(soBrokenComb.Data!.CandidateId);
            Check(soRepaired.Ok && soRepaired.Data!.VerificationStatus == "PENDING", $"PT-05 SignalOutpost auto-repair succeeded ({soRepaired.Message})");
            var soPostEval = soWs.EvaluatePlaytest(soRepaired.Data!.CandidateId);
            Check(soPostEval.Ok && soPostEval.Data!.Verdict == "PASS" && soPostEval.Data.ScheduleAnalysis.PeakConcurrentActive <= 4,
                $"PT-05 SignalOutpost repaired candidate avoids phase_1 carryover spike and passes re-playtest (peak={soPostEval.Data?.ScheduleAnalysis.PeakConcurrentActive})");

            // PT-06: Refusal guards (stale candidate, passing candidate, infeasible spec) + locked entities/waves untouched.
            var staleRepair = tfWs.ProposeAutoRepairCandidate(brokenCandId, repairSpec);
            Check(!staleRepair.Ok && staleRepair.Code == "EX_STALE_BASE_VERSION"
                && staleRepair.Message.Contains("Intervening changes:", StringComparison.Ordinal),
                $"PT-06 stale candidate auto-repair refused with EX_STALE_BASE_VERSION + rebase hint: {staleRepair.Message}");

            var passPropV2 = tfWs.ProposeScenePatch(new ScenePatchRequest(2, new[] { new SceneEntityEdit(TfBuoySouthGuid, Position: new[] { 4.2f, 0.4f, 2.5f }) }));
            Check(passPropV2.Ok, "PT-06 passing v2 candidate proposed");
            var noOpRepair = tfWs.ProposeAutoRepairCandidate(passPropV2.Data!.CandidateId);
            Check(!noOpRepair.Ok && noOpRepair.Code == "NO_EFFECTIVE_CHANGE",
                $"PT-06 already-passing candidate auto-repair refused with NO_EFFECTIVE_CHANGE (got {noOpRepair.Code})");

            var infeasibleSpec = new PlaytestSpec(
                PlaytestSpec.SchemaId,
                MinPulses: 2, MaxPulses: 6, MaxPeakConcurrent: 1, MinInteriorBreatherTicks: 200, MaxItemsPerTick: 1);
            var brokenV2 = tfWs.ProposeWavePatch(new WavePatchRequest(2, "wave_3", new[]
            {
                new WavePatchMove("w3_w07", 2500, "v2_bad"), new WavePatchMove("w3_w08", 2500, "v2_bad"),
                new WavePatchMove("w3_w09", 2500, "v2_bad"), new WavePatchMove("w3_w10", 2500, "v2_bad"),
                new WavePatchMove("w3_w11", 2500, "v2_bad"), new WavePatchMove("w3_w12", 2500, "v2_bad"),
            }));
            Check(brokenV2.Ok, "PT-06 v2 broken candidate proposed for infeasibility check");
            var infeasRes = tfWs.ProposeAutoRepairCandidate(brokenV2.Data!.CandidateId, infeasibleSpec);
            Check(!infeasRes.Ok && infeasRes.Code == "EX_REPAIR_INFEASIBLE",
                $"PT-06 over-constrained spec refused with EX_REPAIR_INFEASIBLE (got {infeasRes.Code})");

            // Confirm locked turret_0 and protected wave_1/wave_2/prefix unchanged in accepted v2 vs v1 baseline.
            WorkspaceSnapshotContext v1Ctx = tfWs.ResolveSnapshotForExport(version: 1).Data!;
            WorkspaceSnapshotContext v2Ctx = tfWs.ResolveSnapshotForExport(version: 2).Data!;
            SceneSourceDocument v1Scene = SceneSourceDocument.Load(Path.Combine(v1Ctx.SnapshotDir, v1Ctx.Manifest.SceneRelativePath));
            SceneSourceDocument v2Scene = SceneSourceDocument.Load(Path.Combine(v2Ctx.SnapshotDir, v2Ctx.Manifest.SceneRelativePath));
            Check(v1Scene.TryGetByGuid(Atlantis.Gameplay.EntityGuid.Parse(TfTurret0Guid), out var t0Base)
                && v2Scene.TryGetByGuid(Atlantis.Gameplay.EntityGuid.Parse(TfTurret0Guid), out var t0)
                && SceneSourceDocument.VecEqual(t0Base!.Position, t0!.Position)
                && t0Base.ParentNodeId == t0.ParentNodeId,
                "PT-06 locked turret_0 transform bit-identical after auto-repair accept");
            WaveDocument v2Waves = WavePatchValidator.LoadWaves(Path.Combine(v2Ctx.SnapshotDir, v2Ctx.Manifest.WaveRelativePath));
            Check(v2Waves.Spawns.Single(static s => s.SpawnId == "w3_p01").AtTick == 1860
                && v2Waves.Spawns.Single(static s => s.SpawnId == "w1_01").AtTick == 60,
                "PT-06 protected wave_1 and wave_3 prefix spawns untouched");

            // PT-07: CLI playtest & auto-repair JSON parity.
            if (!string.IsNullOrWhiteSpace(cliDll) && File.Exists(cliDll))
            {
                string specFile = Path.Combine(tempRoot, "pt07_spec.json");
                File.WriteAllText(specFile, JsonSerializer.Serialize(new
                {
                    schema = PlaytestSpec.SchemaId,
                    minPulses = 3,
                    maxPulses = 4,
                    minPeakConcurrent = 2,
                    maxPeakConcurrent = 4,
                    minInteriorBreatherTicks = 60,
                    maxItemsPerTick = 4,
                    minDistanceFromLocked = 1.5,
                }), Encoding.UTF8);

                var (rcPlay, outPlay) = RunCli(cliDll, "playtest", "--workspace", tfWsDir, "--candidate", brokenV2.Data.CandidateId, "--spec", specFile, "--json");
                Check(rcPlay == 0, $"PT-07 CLI playtest exits 0 (rc={rcPlay})");
                using (JsonDocument pDoc = JsonDocument.Parse(outPlay))
                {
                    JsonElement d = pDoc.RootElement.GetProperty("data");
                    Check(d.GetProperty("schema").GetString() == PlaytestTriageReport.SchemaId
                        && d.GetProperty("candidateId").GetString() == brokenV2.Data.CandidateId
                        && d.GetProperty("verdict").GetString() == "FAIL"
                        && d.GetProperty("triageStatus").GetString() == "NEEDS_REPAIR",
                        "PT-07 CLI playtest JSON matches PlaytestTriageReport");
                }

                var (rcRep, outRep) = RunCli(cliDll, "auto-repair", "--workspace", tfWsDir, "--candidate", brokenV2.Data.CandidateId, "--spec", specFile, "--json");
                Check(rcRep == 0, $"PT-07 CLI auto-repair exits 0 (rc={rcRep})");
                using (JsonDocument rDoc = JsonDocument.Parse(outRep))
                {
                    JsonElement d = rDoc.RootElement.GetProperty("data");
                    string cliRepCand = d.GetProperty("candidateId").GetString()!;
                    Check(cliRepCand != brokenV2.Data.CandidateId && d.GetProperty("verificationStatus").GetString() == "PENDING",
                        "PT-07 CLI auto-repair creates new isolated PENDING candidate");
                    var verifyCliRep = tfWs.EvaluatePlaytest(cliRepCand, PlaytestSpecCodec.LoadFile(specFile).Data);
                    Check(verifyCliRep.Ok && verifyCliRep.Data!.Verdict == "PASS",
                        "PT-07 CLI auto-repaired candidate passes re-playtest");
                }
            }

            // M06: Failed runtime trace cache must never be overwritten by auto-repair; missing 'passed' or non-existent entityBounds cannot PASS.
            string m06WsDir = Path.Combine(tempRoot, "m06_ws");
            Check(ExperimentWorkspace.Init(tidefrontDir, m06WsDir).Ok, "M06 init Tidefront workspace");
            var m06Ws = new ExperimentWorkspace(m06WsDir);
            var m06CandRes = m06Ws.ProposeScenePatch(new ScenePatchRequest(1, new[]
            {
                new SceneEntityEdit(TfBuoyNorthGuid, Position: new[] { 3.25f, 0.4f, -2.5f }, Rotation: new[] { 0f, 1.1f, 0f }, Scale: new[] { 2f, 2f, 2f }),
            }));
            Check(m06CandRes.Ok, "M06 candidate proposed with custom position, rotation, and scale");
            string m06CandId = m06CandRes.Data!.CandidateId;

            string m06Trace = Path.Combine(tempRoot, "m06_trace.json");
            File.WriteAllText(m06Trace, """
            {
              "schema": "atlantis.playtest_trace/1",
              "applicationName": "Tidefront",
              "sceneGuid": "32800000-0000-4000-8000-000000000001",
              "fixedTicks": 3600,
              "exitCode": 1,
              "allAssertionsPassed": false,
              "failedAssertionCount": 1,
              "eventsCount": 0,
              "assertionsCount": 1,
              "metricsCount": 0,
              "entries": [{ "tick": 120, "elapsedSeconds": 2.0, "kind": "Assertion", "name": "core_hp_positive", "passed": false, "detail": "hp=0" }]
            }
            """, Encoding.UTF8);
            var m06TraceEval = m06Ws.EvaluatePlaytest(m06CandId, traceReportPath: m06Trace);
            Check(m06TraceEval.Ok && m06TraceEval.Data!.Verdict == "FAIL", "M06 failed runtime trace recorded");
            var m06AutoRep = m06Ws.ProposeAutoRepairCandidate(m06CandId);
            Check(!m06AutoRep.Ok && m06AutoRep.Code == "EX_REPAIR_INFEASIBLE", $"M06 auto-repair on runtime failure expected EX_REPAIR_INFEASIBLE, got {m06AutoRep.Code}");
            var m06CachedAfter = m06Ws.LoadCachedPlaytestTriage(m06CandId);
            Check(m06CachedAfter is { Verdict: "FAIL", TriageStatus: "NEEDS_REPAIR" }
                && m06CachedAfter.RuntimeTraceSummary is { FailedAssertions: 1, ExitCode: 1 }
                && m06CachedAfter.Anomalies.Any(static a => a.Code == "PT_RUNTIME_ASSERTION_FAILED"),
                "M06 auto-repair preserved source candidate's failed playtest_triage.json cache untouched");

            string m06MissingPassedTrace = Path.Combine(tempRoot, "m06_missing_passed.json");
            File.WriteAllText(m06MissingPassedTrace, """
            {
              "schema": "atlantis.playtest_trace/1",
              "applicationName": "Tidefront",
              "fixedTicks": 3600,
              "exitCode": 1,
              "allAssertionsPassed": false,
              "failedAssertionCount": 1,
              "assertionsCount": 1,
              "entries": [{ "tick": 120, "kind": "Assertion", "name": "core_hp_positive", "detail": "hp=0" }]
            }
            """, Encoding.UTF8);
            var m06MissingRes = m06Ws.EvaluatePlaytest(m06CandId, traceReportPath: m06MissingPassedTrace);
            Check(!m06MissingRes.Ok && m06MissingRes.Code == "EX_INVALID_TRACE",
                $"M06 trace missing boolean 'passed' rejected with EX_INVALID_TRACE, got {m06MissingRes.Code}");

            var m06GhostSpec = new PlaytestSpec(PlaytestSpec.SchemaId,
                EntityBounds: new[] { new PlaytestEntityBoundsRule("32800000-0000-4000-8000-000000000999", MaxPosition: new[] { 3f, 1f, 1f }) });
            var m06GhostRes = m06Ws.EvaluatePlaytest(m06CandId, m06GhostSpec);
            Check(m06GhostRes.Ok && m06GhostRes.Data!.Verdict == "FAIL"
                && m06GhostRes.Data.Anomalies.Any(static a => a.Code == "PT_UNKNOWN_ENTITY_RULE"),
                "M06 non-existent entityBounds GUID emits PT_UNKNOWN_ENTITY_RULE instead of PASS");

            // M07: Position-only auto-repair preserves untouched rotation & scale (including when repaired position equals active).
            foreach (float maxX in new[] { 3.0f, 2.0f })
            {
                var m07Spec = new PlaytestSpec(PlaytestSpec.SchemaId,
                    EntityBounds: new[] { new PlaytestEntityBoundsRule(TfBuoyNorthGuid, MaxPosition: new[] { maxX, 1f, 1f }) });
                var m07Rep = m06Ws.ProposeAutoRepairCandidate(m06CandId, m07Spec);
                Check(m07Rep.Ok, $"M07 auto-repair maxX={maxX} succeeded ({m07Rep.Message})");
                string repScenePath = Path.Combine(m06WsDir, "candidates", m07Rep.Data!.CandidateId, "assets", "scenes", "tidefront_level.scene.txt");
                SceneSourceDocument repScene = SceneSourceDocument.Load(repScenePath);
                Check(repScene.TryGetByGuid(Atlantis.Gameplay.EntityGuid.Parse(TfBuoyNorthGuid), out SceneNodeView? bn) && bn is not null
                    && MathF.Abs(bn.Position[0] - maxX) < 1e-4f
                    && MathF.Abs(bn.Rotation[1] - 1.1f) < 1e-4f
                    && MathF.Abs(bn.Scale[0] - 2f) < 1e-4f && MathF.Abs(bn.Scale[1] - 2f) < 1e-4f && MathF.Abs(bn.Scale[2] - 2f) < 1e-4f,
                    $"M07 repaired buoy (maxX={maxX}) preserves rotation=[0,1.1,0] & scale=[2,2,2]");
                Check(m06Ws.EvaluatePlaytest(m07Rep.Data.CandidateId, m07Spec).Data!.Verdict == "PASS", $"M07 re-playtest maxX={maxX} PASS");
            }

            // M12: Parent-hierarchy world-to-local auto-repair (translated parent AND rotated + non-uniformly scaled parent).
            foreach (bool withRotScale in new[] { false, true })
            {
                string m12Src = Path.Combine(tempRoot, withRotScale ? "m12_rot_src" : "m12_tr_src");
                CopyDirFiltered(outpostDir, m12Src);
                string scPath = Path.Combine(m12Src, "assets", "scenes", "outpost_level.scene.txt");
                string scTxt = File.ReadAllText(scPath).Replace(SoPodAlphaGuid + " parent=none", SoPodAlphaGuid + " parent=4", StringComparison.Ordinal);
                if (withRotScale)
                {
                    // Mutate parent node 4 (relay_tower_root) rotation & non-uniform scale BEFORE init so baseline has rotated+scaled parent.
                    string[] lines = scTxt.Split('\n');
                    for (int li = 0; li < lines.Length; ++li)
                    {
                        if (lines[li].Contains("node_id=4 ", StringComparison.Ordinal))
                        {
                            lines[li] = lines[li]
                                .Replace("rotation=0.0 0.0 0.0", "rotation=0.0 1.5707964 0.0", StringComparison.Ordinal)
                                .Replace("scale=1.0 1.0 1.0", "scale=2.0 1.0 0.5", StringComparison.Ordinal);
                        }
                    }
                    scTxt = string.Join('\n', lines);
                }
                File.WriteAllText(scPath, scTxt, new UTF8Encoding(false));
                string m12WsDir = Path.Combine(tempRoot, withRotScale ? "m12_rot_ws" : "m12_tr_ws");
                Check(ExperimentWorkspace.Init(m12Src, m12WsDir).Ok, $"M12 init parent workspace (rotScale={withRotScale})");
                var m12Ws = new ExperimentWorkspace(m12WsDir);
                var m12Cand = m12Ws.ProposeScenePatch(new ScenePatchRequest(1, new[] { new SceneEntityEdit(SoPodAlphaGuid, Position: new[] { -4.5f, 0.5f, 6.0f }) }));
                Check(m12Cand.Ok, $"M12 out-of-bounds child candidate proposed (rotScale={withRotScale})");
                var m12Spec = new PlaytestSpec(PlaytestSpec.SchemaId,
                    EntityBounds: new[] { new PlaytestEntityBoundsRule(SoPodAlphaGuid, new[] { -10f, 0f, -0.5f }, new[] { 10f, 1f, 0f }) });
                var m12Before = m12Ws.EvaluatePlaytest(m12Cand.Data!.CandidateId, m12Spec);
                Check(m12Before.Ok && m12Before.Data!.Verdict == "FAIL", $"M12 pre-repair detects world-space out-of-bounds (rotScale={withRotScale})");
                var m12Rep = m12Ws.ProposeAutoRepairCandidate(m12Cand.Data.CandidateId, m12Spec);
                Check(m12Rep.Ok, $"M12 auto-repair succeeded (rotScale={withRotScale}): {m12Rep.Message}");
                var m12After = m12Ws.EvaluatePlaytest(m12Rep.Data!.CandidateId, m12Spec);
                Check(m12After.Ok && m12After.Data!.Verdict == "PASS", $"M12 repaired child passes world-space bounds (rotScale={withRotScale})");
            }

            Console.WriteLine($"[PASS] Atlantis.Playtest.Tests (PT-01..PT-07 + M06/M07/M12): {passed} checks passed, 0 failed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] Atlantis.Playtest.Tests after {passed} checks: {ex}");
            return 1;
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void CopyDirFiltered(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string f in Directory.EnumerateFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
        foreach (string d in Directory.EnumerateDirectories(src))
        {
            string name = Path.GetFileName(d);
            if (name is "bin" or "obj" or ".atlantis" or "dist") continue;
            CopyDirFiltered(d, Path.Combine(dst, name));
        }
    }

    private static (int ExitCode, string Stdout) RunCli(string cliDll, params string[] cliArgs)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(cliDll);
        foreach (string a in cliArgs) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string stdout = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        return (p.ExitCode, stdout);
    }
}
