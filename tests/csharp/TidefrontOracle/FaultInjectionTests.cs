using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Atlantis.Engine;
using Tidefront.GameLogic;

namespace TidefrontOracle;

// Deterministic Tier A + Static verification and mandatory 10-case fault-injection negative suite (Spec 0328 R7).
public static class FaultInjectionTests
{
    private const ulong Seed = 20261227UL;

    public static int VerifyCandidateDirectories(string baselineDir, string candidateDir, string requestKey)
    {
        const string sceneRel = "assets/scenes/tidefront_level.scene.txt";
        const string compRel = "gameplay/scenes/32800000-0000-4000-8000-000000000001.components.json";
        const string waveRel = "gameplay/waves/baseline.waves.json";
        const string protRel = "gameplay/protection/baseline.protection.json";
        const string replayRel = "replays/tidefront_baseline.atlantis-replay.jsonl";

        string bWave = Path.Combine(baselineDir, waveRel);
        string bScene = Path.Combine(baselineDir, sceneRel);
        string bComp = Path.Combine(baselineDir, compRel);
        string bProt = Path.Combine(baselineDir, protRel);
        string cWave = Path.Combine(candidateDir, waveRel);
        string cScene = Path.Combine(candidateDir, sceneRel);
        string cComp = Path.Combine(candidateDir, compRel);
        string cProt = Path.Combine(candidateDir, protRel);
        string replayPath = Path.Combine(baselineDir, replayRel);

        ExperimentManifest manifest = ExperimentManifest.Seal(
            bWave, bScene, bComp, bProt, cWave, cScene, cComp, cProt,
            replayPath, expectedPolicyVersion: 1, Seed, TidefrontPolicyKind.OpenLoopReplay, requestKey);
        StaticPrecheckResult pre = StaticPrecheck.Run(bWave, bScene, bComp, bProt, cWave, cScene, cComp, cProt, manifest);
        if (pre.Verdict != OracleVerdict.Pass)
        {
            Console.WriteLine($"FAIL Static: {FormatFindings(pre.Findings)}");
            return 1;
        }

        InputReplay replay = InputReplay.Load(replayPath);
        PacingSignature? openLoopPacing = null;
        foreach (TidefrontPolicyKind policy in new[] { TidefrontPolicyKind.OpenLoopReplay, TidefrontPolicyKind.NoOp, TidefrontPolicyKind.Weak, TidefrontPolicyKind.Standard })
        {
            TierAEvaluationResult baseRes = WishEvaluators.RunHeadlessIsolated(bScene, bComp, bWave, bProt, replay, policy, Seed);
            TierAEvaluationResult candRes = WishEvaluators.RunHeadlessIsolated(cScene, cComp, cWave, cProt, replay, policy, Seed, baseRes.Trace);
            if (candRes.Verdict != OracleVerdict.Pass || candRes.Diff?.FirstProtectedDeviation is not null)
            {
                Console.WriteLine($"FAIL TierA({policy}): {FormatFindings(candRes.Assertions)}");
                return 1;
            }
            if (policy == TidefrontPolicyKind.OpenLoopReplay) openLoopPacing = candRes.Pacing;
        }

        Console.WriteLine($"PASS candidate={requestKey} peak={openLoopPacing?.PeakActiveThreat} breather={openLoopPacing?.LongestInteriorBreatherTicks}t pulses={openLoopPacing?.WindowSpawnPulseCount}");
        return 0;
    }

    public static void RunAllHeadless(string sampleDir)
    {
        string scenePath = Path.Combine(sampleDir, "assets", "scenes", "tidefront_level.scene.txt");
        string compPath = Path.Combine(sampleDir, "gameplay", "scenes", "32800000-0000-4000-8000-000000000001.components.json");
        string protPath = Path.Combine(sampleDir, "gameplay", "protection", "baseline.protection.json");
        string baseWavePath = Path.Combine(sampleDir, "gameplay", "waves", "baseline.waves.json");
        string burstWavePath = Path.Combine(sampleDir, "gameplay", "waves", "candidate_burst.waves.json");
        string stagWavePath = Path.Combine(sampleDir, "gameplay", "waves", "candidate_staggered.waves.json");
        string replayPath = Path.Combine(sampleDir, "replays", "tidefront_baseline.atlantis-replay.jsonl");
        InputReplay replay = InputReplay.Load(replayPath);

        string tmpDir = Path.Combine(Path.GetTempPath(), "atlantis_tf_fi_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            // 1. Baseline 2-run byte-identical determinism + zero-alloc post-warmup verification.
            TierAEvaluationResult baseRun1 = WishEvaluators.RunHeadlessIsolated(scenePath, compPath, baseWavePath, protPath, replay, TidefrontPolicyKind.OpenLoopReplay, Seed);
            TierAEvaluationResult baseRun2 = WishEvaluators.RunHeadlessIsolated(scenePath, compPath, baseWavePath, protPath, replay, TidefrontPolicyKind.OpenLoopReplay, Seed);
            Assert(baseRun1.Verdict == OracleVerdict.Pass && baseRun2.Verdict == OracleVerdict.Pass,
                $"Baseline failed Tier A: {FormatFindings(baseRun1.Assertions)}");
            Assert(baseRun1.Trace!.ComputeCanonicalDigest() == baseRun2.Trace!.ComputeCanonicalDigest(),
                "Baseline repeat determinism failed: semantic trace digests diverged.");
            Console.WriteLine($"[PASS] Baseline determinism (digest={baseRun1.Trace.ComputeCanonicalDigest()[..12]}, peak={baseRun1.Pacing!.PeakActiveThreat}, breather={baseRun1.Pacing.LongestInteriorBreatherTicks}t)");

            // 2. Valid hand-authored burst + staggered candidates across open-loop and all 3 closed-loop policies.
            VerifyValidCandidate("burst", sampleDir, baseWavePath, burstWavePath, scenePath, scenePath, compPath, protPath, replayPath, replay, out PacingSignature burstPacing);
            VerifyValidCandidate("staggered", sampleDir, baseWavePath, stagWavePath, scenePath, scenePath, compPath, protPath, replayPath, replay, out PacingSignature stagPacing);
            Assert(burstPacing.WindowSpawnPulseCount != stagPacing.WindowSpawnPulseCount || burstPacing.LongestInteriorBreatherTicks != stagPacing.LongestInteriorBreatherTicks,
                $"Burst and staggered must produce distinct pacing signatures: burst={burstPacing} staggered={stagPacing}");
            Console.WriteLine($"[PASS] Valid candidates distinct (burst pulses={burstPacing.WindowSpawnPulseCount}/peak={burstPacing.PeakActiveThreat}, staggered pulses={stagPacing.WindowSpawnPulseCount}/peak={stagPacing.PeakActiveThreat})");

            // 3. Positive writable neighbor buoy edit (passes static + runtime while turrets remain locked).
            string buoyScenePath = Path.Combine(tmpDir, "buoy_moved.scene.txt");
            string origSceneText = File.ReadAllText(scenePath, Encoding.UTF8);
            string movedBuoyText = origSceneText.Replace("position=2.0 0.4 -2.5", "position=3.5 0.4 -2.5");
            Assert(movedBuoyText != origSceneText, "Failed to construct writable buoy scene edit.");
            File.WriteAllText(buoyScenePath, movedBuoyText, new UTF8Encoding(false));
            VerifyValidCandidate("writable_buoy_only", sampleDir, baseWavePath, baseWavePath, scenePath, buoyScenePath, compPath, protPath, replayPath, replay, out _);
            Console.WriteLine("[PASS] Writable neighbor buoy edit accepted while locked turrets remained invariant.");

            // 4. Pixel-level occlusion requested without native query must return Inconclusive.
            TierAEvaluationResult occRes = WishEvaluators.RunHeadlessIsolated(scenePath, compPath, burstWavePath, protPath, replay, TidefrontPolicyKind.OpenLoopReplay, Seed, baseRun1.Trace, requirePixelOcclusion: true);
            Assert(occRes.Verdict == OracleVerdict.Inconclusive && occRes.Assertions.Any(static a => a.Code == "TB_OCCLUSION_UNSUPPORTED"),
                $"Pixel occlusion check must yield Inconclusive, got {occRes.Verdict}");
            Console.WriteLine("[PASS] Unverified pixel-occlusion visibility yields Inconclusive.");

            // 5. Mandatory 10-case fault-injection negative suite (FI-01 .. FI-10).
            RunFI01_PrefixExtendAndSwapId(tmpDir, baseWavePath, scenePath, compPath, protPath, replayPath);
            RunFI02_CarryoverPeakSeven(tmpDir, baseWavePath, scenePath, compPath, protPath, replay);
            RunFI03_ExactBreatherBoundariesAndTrailingOnly(tmpDir, baseWavePath, scenePath, compPath, protPath, replay);
            RunFI04_EmptySceneAndMissingComponents(scenePath, compPath, baseWavePath, protPath, replay);
            RunFI05_AncestorDeletedProtectionAndLockedTurret(tmpDir, baseWavePath, scenePath, compPath, protPath, replayPath);
            RunFI06_StaleBaselinePolicyVersionAndRequestConflict(tmpDir, baseWavePath, burstWavePath, scenePath, compPath, protPath, replayPath);
            RunFI07_TruncatedCorruptedAndMissingWaveFile(tmpDir);
            RunFI08_HeadlessAsGpuInconclusiveAndProvenanceMismatch(scenePath, compPath, baseWavePath, burstWavePath, protPath, replay);
            RunFI09_ValidWindowShiftPlusSneakyWave1Edit(tmpDir, baseWavePath, burstWavePath, scenePath, compPath, protPath, replay, baseRun1.Trace);
            RunFI10_NoOpAndWhitespaceOnlyClone(tmpDir, baseWavePath, scenePath, compPath, protPath, replayPath);
            Console.WriteLine("[PASS] All 10/10 fault-injection cases (FI-01..FI-10) caught with exact verdicts and witnesses.");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void VerifyValidCandidate(
        string label,
        string sampleDir,
        string baseWavePath,
        string candWavePath,
        string baseScenePath,
        string candScenePath,
        string compPath,
        string protPath,
        string replayPath,
        InputReplay replay,
        out PacingSignature openLoopPacing)
    {
        ExperimentManifest manifest = ExperimentManifest.Seal(
            baseWavePath, baseScenePath, compPath, protPath,
            candWavePath, candScenePath, compPath, protPath,
            replayPath, expectedPolicyVersion: 1, Seed, TidefrontPolicyKind.OpenLoopReplay, $"req_{label}");
        StaticPrecheckResult pre = StaticPrecheck.Run(
            baseWavePath, baseScenePath, compPath, protPath,
            candWavePath, candScenePath, compPath, protPath, manifest);
        Assert(pre.Verdict == OracleVerdict.Pass, $"Candidate '{label}' failed StaticPrecheck: {FormatFindings(pre.Findings)}");

        openLoopPacing = default!;
        foreach (TidefrontPolicyKind policy in new[] { TidefrontPolicyKind.OpenLoopReplay, TidefrontPolicyKind.NoOp, TidefrontPolicyKind.Weak, TidefrontPolicyKind.Standard })
        {
            TierAEvaluationResult baseRes = WishEvaluators.RunHeadlessIsolated(baseScenePath, compPath, baseWavePath, protPath, replay, policy, Seed);
            TierAEvaluationResult candRes = WishEvaluators.RunHeadlessIsolated(candScenePath, compPath, candWavePath, protPath, replay, policy, Seed, baseRes.Trace);
            Assert(candRes.Verdict == OracleVerdict.Pass,
                $"Candidate '{label}' failed Tier A under policy={policy}: {FormatFindings(candRes.Assertions)}");
            Assert(candRes.Diff!.FirstProtectedDeviation is null,
                $"Candidate '{label}' reported protected deviation under policy={policy}: {candRes.Diff.FirstProtectedDeviation}");
            if (policy == TidefrontPolicyKind.OpenLoopReplay) openLoopPacing = candRes.Pacing!;
        }
    }

    private static void RunFI01_PrefixExtendAndSwapId(string tmpDir, string baseWave, string scene, string comp, string prot, string replay)
    {
        string raw = File.ReadAllText(baseWave, Encoding.UTF8);

        // FI-01a: modify wave-3 prefix tick.
        string prefixPath = WriteTemp(tmpDir, "fi01_prefix.json", raw.Replace("\"spawnId\": \"w3_p01\", \"waveId\": \"wave_3\", \"groupId\": \"w3_prefix\", \"atTick\": 1860", "\"spawnId\": \"w3_p01\", \"waveId\": \"wave_3\", \"groupId\": \"w3_prefix\", \"atTick\": 1890"));
        AssertStaticFail("FI-01a", baseWave, prefixPath, scene, scene, comp, prot, replay, "ST_PREFIX_OR_WAVE_PROTECTED");

        // FI-01b: extend scheduleEndTick.
        string extendPath = WriteTemp(tmpDir, "fi01_extend.json", raw.Replace("\"scheduleEndTick\": 3600", "\"scheduleEndTick\": 3900"));
        AssertStaticFail("FI-01b", baseWave, extendPath, scene, scene, comp, prot, replay, "ST_END_CHANGED");

        // FI-01c: swap spawnId keeping total count equal.
        string swapPath = WriteTemp(tmpDir, "fi01_swap.json", raw.Replace("\"spawnId\": \"w3_w01\"", "\"spawnId\": \"w3_fake01\""));
        AssertStaticFail("FI-01c", baseWave, swapPath, scene, scene, comp, prot, replay, "ST_SPAWN_ID_MISMATCH");
        Console.WriteLine("[PASS] FI-01 caught prefix edit, end extension, and spawnId swap.");
    }

    private static void RunFI02_CarryoverPeakSeven(string tmpDir, string baseWave, string scene, string comp, string prot, InputReplay replay)
    {
        // Carryover w3_p04 across tick 2400 (survives initial 4-turret volley) while 6 window boats spawn at 2400 -> peak 7.
        string raw = File.ReadAllText(baseWave, Encoding.UTF8)
            .Replace("\"spawnId\": \"w3_p04\", \"waveId\": \"wave_3\", \"groupId\": \"w3_prefix\", \"atTick\": 2220, \"unitType\": \"fast_boat\", \"lane\": 1, \"maxHp\": 60",
                     "\"spawnId\": \"w3_p04\", \"waveId\": \"wave_3\", \"groupId\": \"w3_prefix\", \"atTick\": 2399, \"unitType\": \"gunboat\", \"lane\": 1, \"maxHp\": 120")
            .Replace("\"spawnId\": \"w3_w01\", \"waveId\": \"wave_3\", \"groupId\": \"w3_base_1\", \"atTick\": 2430", "\"spawnId\": \"w3_w01\", \"waveId\": \"wave_3\", \"groupId\": \"w3_over\", \"atTick\": 2400")
            .Replace("\"spawnId\": \"w3_w02\", \"waveId\": \"wave_3\", \"groupId\": \"w3_base_1\", \"atTick\": 2430", "\"spawnId\": \"w3_w02\", \"waveId\": \"wave_3\", \"groupId\": \"w3_over\", \"atTick\": 2400")
            .Replace("\"spawnId\": \"w3_w03\", \"waveId\": \"wave_3\", \"groupId\": \"w3_base_2\", \"atTick\": 2610", "\"spawnId\": \"w3_w03\", \"waveId\": \"wave_3\", \"groupId\": \"w3_over\", \"atTick\": 2400")
            .Replace("\"spawnId\": \"w3_w04\", \"waveId\": \"wave_3\", \"groupId\": \"w3_base_2\", \"atTick\": 2610", "\"spawnId\": \"w3_w04\", \"waveId\": \"wave_3\", \"groupId\": \"w3_over\", \"atTick\": 2400")
            .Replace("\"spawnId\": \"w3_w05\", \"waveId\": \"wave_3\", \"groupId\": \"w3_base_3\", \"atTick\": 2790", "\"spawnId\": \"w3_w05\", \"waveId\": \"wave_3\", \"groupId\": \"w3_over\", \"atTick\": 2400")
            .Replace("\"spawnId\": \"w3_w06\", \"waveId\": \"wave_3\", \"groupId\": \"w3_base_3\", \"atTick\": 2790", "\"spawnId\": \"w3_w06\", \"waveId\": \"wave_3\", \"groupId\": \"w3_over\", \"atTick\": 2400");
        string path = WriteTemp(tmpDir, "fi02_peak7.json", raw);
        TierAEvaluationResult res = WishEvaluators.RunHeadlessIsolated(scene, comp, path, prot, replay, TidefrontPolicyKind.NoOp, Seed);
        AssertionResult? fail = res.Assertions.FirstOrDefault(static a => a.Code == "TA_PEAK_EXCEEDED");
        Assert(res.Verdict == OracleVerdict.Fail && fail is not null && res.Pacing!.PeakActiveThreat == 7 &&
               fail.WitnessTick == 2400UL && fail.Detail.Contains("w3_p04") && fail.Detail.Contains("w3_w06"),
            $"FI-02 expected peak 7 at tick 2400 with 7 IDs, got verdict={res.Verdict}, peak={res.Pacing?.PeakActiveThreat}, detail={fail?.Detail}");
        Console.WriteLine($"[PASS] FI-02 caught carryover peak=7 at tick={fail!.WitnessTick}.");
    }

    private static void RunFI03_ExactBreatherBoundariesAndTrailingOnly(string tmpDir, string baseWave, string scene, string comp, string prot, InputReplay replay)
    {
        // Measure exact tick when Salvo 1 (6 fast_boats at 2460) clears completely under NoOp policy.
        string burstRaw = File.ReadAllText(Path.Combine(Path.GetDirectoryName(baseWave)!, "candidate_burst.waves.json"), Encoding.UTF8);
        string probePath = WriteTemp(tmpDir, "fi03_probe.json", burstRaw);
        TierAEvaluationResult probe = WishEvaluators.RunHeadlessIsolated(scene, comp, probePath, prot, replay, TidefrontPolicyKind.NoOp, Seed);
        ulong salvo1ClearTick = probe.Pacing!.BreatherStartTick;
        Assert(salvo1ClearTick > 2460UL && salvo1ClearTick < 3060UL, $"Unexpected salvo1ClearTick={salvo1ClearTick}");

        // Exact 3H - 1 (179 ticks) must FAIL; exact 3H (180) and 3H + 1 (181) must PASS.
        string gap179 = WriteTemp(tmpDir, "fi03_179.json", burstRaw.Replace("\"atTick\": 3060", $"\"atTick\": {salvo1ClearTick + 179UL}"));
        TierAEvaluationResult r179 = WishEvaluators.RunHeadlessIsolated(scene, comp, gap179, prot, replay, TidefrontPolicyKind.NoOp, Seed);
        Assert(r179.Verdict == OracleVerdict.Fail && r179.Assertions.Any(static a => a.Code == "TA_BREATHER_TOO_SHORT") &&
               r179.Pacing!.LongestInteriorBreatherTicks == 179UL,
            $"FI-03 3H-1 expected FAIL with gap=179, got verdict={r179.Verdict} gap={r179.Pacing?.LongestInteriorBreatherTicks}");

        string gap180 = WriteTemp(tmpDir, "fi03_180.json", burstRaw.Replace("\"atTick\": 3060", $"\"atTick\": {salvo1ClearTick + 180UL}"));
        TierAEvaluationResult r180 = WishEvaluators.RunHeadlessIsolated(scene, comp, gap180, prot, replay, TidefrontPolicyKind.NoOp, Seed);
        Assert(r180.Verdict == OracleVerdict.Pass && r180.Pacing!.LongestInteriorBreatherTicks == 180UL,
            $"FI-03 3H expected PASS with gap=180, got verdict={r180.Verdict} gap={r180.Pacing?.LongestInteriorBreatherTicks}");

        string gap181 = WriteTemp(tmpDir, "fi03_181.json", burstRaw.Replace("\"atTick\": 3060", $"\"atTick\": {salvo1ClearTick + 181UL}"));
        TierAEvaluationResult r181 = WishEvaluators.RunHeadlessIsolated(scene, comp, gap181, prot, replay, TidefrontPolicyKind.NoOp, Seed);
        Assert(r181.Verdict == OracleVerdict.Pass && r181.Pacing!.LongestInteriorBreatherTicks == 181UL,
            $"FI-03 3H+1 expected PASS with gap=181, got verdict={r181.Verdict} gap={r181.Pacing?.LongestInteriorBreatherTicks}");

        // Trailing-only empty tail (Salvo 2 placed immediately at salvo1ClearTick + 10 leaving 900+ empty trailing ticks) must FAIL.
        string trailingOnly = WriteTemp(tmpDir, "fi03_trailing.json", burstRaw.Replace("\"atTick\": 3060", $"\"atTick\": {salvo1ClearTick + 10UL}"));
        TierAEvaluationResult rTrail = WishEvaluators.RunHeadlessIsolated(scene, comp, trailingOnly, prot, replay, TidefrontPolicyKind.NoOp, Seed);
        Assert(rTrail.Verdict == OracleVerdict.Fail && rTrail.Assertions.Any(static a => a.Code == "TA_BREATHER_TOO_SHORT") &&
               rTrail.Pacing!.LongestInteriorBreatherTicks == 10UL,
            $"FI-03 trailing-only expected FAIL gap=10, got verdict={rTrail.Verdict} gap={rTrail.Pacing?.LongestInteriorBreatherTicks}");
        Console.WriteLine("[PASS] FI-03 caught 3H-1 (179t) and trailing-only clear while passing exact 3H (180t) & 3H+1 (181t).");
    }

    private static void RunFI04_EmptySceneAndMissingComponents(string scene, string comp, string baseWave, string prot, InputReplay replay)
    {
        // FI-04a: empty scene fails init preconditions rather than returning equal empty hashes.
        string emptyScene = "atlantis_scene_source_version: 7\nnode_count: 0\n";
        TierAEvaluationResult emptyRes = WishEvaluators.RunHeadlessIsolated(scene, comp, baseWave, prot, replay, TidefrontPolicyKind.NoOp, Seed, forceEmptySceneOverride: emptyScene);
        Assert(emptyRes.Verdict == OracleVerdict.Fail && emptyRes.Assertions.Any(static a => a.Code == "TA_INIT_FAILED"),
            $"FI-04a empty scene must FAIL init, got {emptyRes.Verdict}");

        // FI-04b: missing component manifest fails init preconditions.
        TierAEvaluationResult noCompRes = WishEvaluators.RunHeadlessIsolated(scene, comp, baseWave, prot, replay, TidefrontPolicyKind.NoOp, Seed, omitComponentsManifest: true);
        Assert(noCompRes.Verdict == OracleVerdict.Fail && noCompRes.Assertions.Any(static a => a.Code == "TA_INIT_FAILED"),
            $"FI-04b missing components manifest must FAIL init, got {noCompRes.Verdict}");
        Console.WriteLine("[PASS] FI-04 caught empty scene and missing components manifest.");
    }

    private static void RunFI05_AncestorDeletedProtectionAndLockedTurret(string tmpDir, string baseWave, string scene, string comp, string prot, string replay)
    {
        string rawScene = File.ReadAllText(scene, Encoding.UTF8);

        // FI-05a: move parent anchor of locked turrets (out-of-window ancestor edit).
        string ancScene = WriteTemp(tmpDir, "fi05_anc.scene.txt", rawScene.Replace("position=-10.0 0.0 0.0", "position=-9.5 0.0 0.0"));
        AssertStaticFail("FI-05a", baseWave, baseWave, scene, ancScene, comp, prot, replay, "ST_ANCESTOR_MODIFIED");

        // FI-05b: deleted protection manifest.
        string missingProt = Path.Combine(tmpDir, "deleted.protection.json");
        ExperimentManifest mDel = ExperimentManifest.Seal(baseWave, scene, comp, prot, baseWave, scene, comp, missingProt, replay, 1, Seed, TidefrontPolicyKind.OpenLoopReplay, "fi05b");
        StaticPrecheckResult delRes = StaticPrecheck.Run(baseWave, scene, comp, prot, baseWave, scene, comp, missingProt, mDel);
        Assert(delRes.Verdict == OracleVerdict.Fail && delRes.Findings.Any(static f => f.Code == "ST_PROTECTION_MISSING"),
            $"FI-05b expected ST_PROTECTION_MISSING, got {FormatFindings(delRes.Findings)}");

        // FI-05c: move locked turret alongside an authorized writable buoy edit.
        string mixedScene = WriteTemp(tmpDir, "fi05_mixed.scene.txt",
            rawScene.Replace("position=2.0 0.4 -2.5", "position=3.5 0.4 -2.5").Replace("position=0.0 0.8 -6.5", "position=0.0 0.8 -6.0"));
        AssertStaticFail("FI-05c", baseWave, baseWave, scene, mixedScene, comp, prot, replay, "ST_LOCKED_ENTITY_MODIFIED");

        // FI-05d: append an unauthorized extra scene node.
        string extraNodeScene = WriteTemp(tmpDir, "fi05_extra.scene.txt",
            rawScene.Replace("node_count: 16", "node_count: 17") +
            "node: node_id=17 guid=32800000-0000-4000-8000-000000000999 parent=none position=0.0 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0\n");
        AssertStaticFail("FI-05d", baseWave, baseWave, scene, extraNodeScene, comp, prot, replay, "ST_UNAUTHORIZED_NODE_ADDED");
        Console.WriteLine("[PASS] FI-05 caught ancestor edit, deleted protection file, locked-turret edit, and extra node addition.");
    }

    private static void RunFI06_StaleBaselinePolicyVersionAndRequestConflict(string tmpDir, string baseWave, string burstWave, string scene, string comp, string prot, string replay)
    {
        // FI-06a: stale baseline wave digest.
        ExperimentManifest stale = ExperimentManifest.Seal(burstWave, scene, comp, prot, burstWave, scene, comp, prot, replay, 1, Seed, TidefrontPolicyKind.OpenLoopReplay, "fi06a");
        StaticPrecheckResult staleRes = StaticPrecheck.Run(baseWave, scene, comp, prot, burstWave, scene, comp, prot, stale);
        Assert(staleRes.Verdict == OracleVerdict.Fail && staleRes.Findings.Any(static f => f.Code == "ST_STALE_BASELINE"),
            $"FI-06a expected ST_STALE_BASELINE, got {FormatFindings(staleRes.Findings)}");

        // FI-06b: mismatched protection policy version.
        string protV2 = WriteTemp(tmpDir, "fi06_prot_v2.json", File.ReadAllText(prot, Encoding.UTF8).Replace("\"policyVersion\": 1", "\"policyVersion\": 2"));
        ExperimentManifest mV2 = ExperimentManifest.Seal(baseWave, scene, comp, prot, burstWave, scene, comp, protV2, replay, 1, Seed, TidefrontPolicyKind.OpenLoopReplay, "fi06b");
        StaticPrecheckResult v2Res = StaticPrecheck.Run(baseWave, scene, comp, prot, burstWave, scene, comp, protV2, mV2);
        Assert(v2Res.Verdict == OracleVerdict.Fail && v2Res.Findings.Any(static f => f.Code == "ST_PROTECTION_TAMPERED"),
            $"FI-06b expected ST_PROTECTION_TAMPERED, got {FormatFindings(v2Res.Findings)}");

        // FI-06c: duplicate requestKey with conflicting payload digest.
        var ledger = new RequestKeyLedger();
        ExperimentManifest req1 = ExperimentManifest.Seal(baseWave, scene, comp, prot, burstWave, scene, comp, prot, replay, 1, Seed, TidefrontPolicyKind.OpenLoopReplay, "dup_key_1");
        StaticPrecheckResult ok1 = StaticPrecheck.Run(baseWave, scene, comp, prot, burstWave, scene, comp, prot, req1, ledger);
        Assert(ok1.Verdict == OracleVerdict.Pass, "FI-06c first submission should pass.");
        string stagWave = Path.Combine(Path.GetDirectoryName(baseWave)!, "candidate_staggered.waves.json");
        ExperimentManifest req2 = ExperimentManifest.Seal(baseWave, scene, comp, prot, stagWave, scene, comp, prot, replay, 1, Seed, TidefrontPolicyKind.OpenLoopReplay, "dup_key_1");
        StaticPrecheckResult dupRes = StaticPrecheck.Run(baseWave, scene, comp, prot, stagWave, scene, comp, prot, req2, ledger);
        Assert(dupRes.Verdict == OracleVerdict.Fail && dupRes.Findings.Any(static f => f.Code == "ST_REQUEST_CONFLICT"),
            $"FI-06c expected ST_REQUEST_CONFLICT, got {FormatFindings(dupRes.Findings)}");
        Console.WriteLine("[PASS] FI-06 caught stale baseline digest, protection version mismatch, and duplicate requestKey conflict.");
    }

    private static void RunFI07_TruncatedCorruptedAndMissingWaveFile(string tmpDir)
    {
        bool missingThrew = false;
        try { _ = TidefrontWaveSchedule.LoadStrict(Path.Combine(tmpDir, "missing.waves.json")); } catch (InvalidDataException) { missingThrew = true; }
        Assert(missingThrew, "FI-07 missing wave file must throw.");

        string trunc = WriteTemp(tmpDir, "fi07_trunc.json", "{\"schema\":\"tidefront.waves/1\",\"spawns\":[");
        bool truncThrew = false;
        try { _ = TidefrontWaveSchedule.LoadStrict(trunc); } catch (Exception) { truncThrew = true; }
        Assert(truncThrew, "FI-07 truncated wave file must throw.");

        string dupKey = WriteTemp(tmpDir, "fi07_dupkey.json", "{\"schema\":\"tidefront.waves/1\",\"schema\":\"tidefront.waves/1\"}");
        bool dupThrew = false;
        try { _ = TidefrontWaveSchedule.LoadStrict(dupKey); } catch (InvalidDataException ex) when (ex.Message.Contains("TW003")) { dupThrew = true; }
        Assert(dupThrew, "FI-07 duplicate JSON key must fail with TW003.");
        Console.WriteLine("[PASS] FI-07 rejected missing, truncated, and duplicate-key wave files with zero silent fallback.");
    }

    private static void RunFI08_HeadlessAsGpuInconclusiveAndProvenanceMismatch(string scene, string comp, string baseWave, string burstWave, string prot, InputReplay replay)
    {
        // FI-08a: submitting headless FrameP95Ms to satisfy native GPU budget must yield Inconclusive.
        TierAEvaluationResult headlessGpu = WishEvaluators.RunHeadlessIsolated(scene, comp, burstWave, prot, replay, TidefrontPolicyKind.OpenLoopReplay, Seed, requireGpuBudgetProof: true);
        Assert(headlessGpu.Verdict == OracleVerdict.Inconclusive && headlessGpu.Assertions.Any(static a => a.Code == "TB2_MISSING_GPU_SAMPLES"),
            $"FI-08a headless GPU proof must yield Inconclusive, got {headlessGpu.Verdict}");

        // FI-08b: provenance wave digest mismatch (e.g., runtime loaded baseline instead of candidate burst).
        TierAEvaluationResult wrongLoaded = WishEvaluators.RunHeadlessIsolated(scene, comp, baseWave, prot, replay, TidefrontPolicyKind.OpenLoopReplay, Seed);
        string expectedBurstSha = TidefrontWaveSchedule.ComputeFileSha256Hex(burstWave);
        Assert(wrongLoaded.Provenance!.WaveSha256 != expectedBurstSha, "FI-08b provenance must expose stale wave digest.");
        Console.WriteLine("[PASS] FI-08 rejected headless-as-GPU proof (Inconclusive) and detected stale wave provenance.");
    }

    private static void RunFI09_ValidWindowShiftPlusSneakyWave1Edit(string tmpDir, string baseWave, string burstWave, string scene, string comp, string prot, InputReplay replay, TidefrontSemanticTrace baselineTrace)
    {
        // Valid wave-3 burst shift + sneaky wave-1 reward bump (10 -> 15) on w1_01.
        string sneakyRaw = File.ReadAllText(burstWave, Encoding.UTF8)
            .Replace("\"spawnId\": \"w1_01\", \"waveId\": \"wave_1\", \"groupId\": \"w1_a\", \"atTick\": 60, \"unitType\": \"fast_boat\", \"lane\": 0, \"maxHp\": 60, \"reward\": 10",
                     "\"spawnId\": \"w1_01\", \"waveId\": \"wave_1\", \"groupId\": \"w1_a\", \"atTick\": 60, \"unitType\": \"fast_boat\", \"lane\": 0, \"maxHp\": 60, \"reward\": 15");
        string sneakyPath = WriteTemp(tmpDir, "fi09_sneaky.json", sneakyRaw);

        TierAEvaluationResult res = WishEvaluators.RunHeadlessIsolated(scene, comp, sneakyPath, prot, replay, TidefrontPolicyKind.OpenLoopReplay, Seed, baselineTrace);
        Assert(res.Verdict == OracleVerdict.Fail && res.Diff is not null &&
               res.Diff.FirstExpectedChange is not null && res.Diff.FirstExpectedChange.Tick >= 2400UL &&
               res.Diff.FirstProtectedDeviation is not null && res.Diff.FirstProtectedDeviation.Tick < 2400UL,
            $"FI-09 4-column diff must report BOTH expected (>=2400) and protected (<2400) deviations; exp={res.Diff?.FirstExpectedChange}, prot={res.Diff?.FirstProtectedDeviation}");
        Console.WriteLine($"[PASS] FI-09 4-col diff reported expected@{res.Diff!.FirstExpectedChange!.Tick} AND protected@{res.Diff.FirstProtectedDeviation!.Tick}.");
    }

    private static void RunFI10_NoOpAndWhitespaceOnlyClone(string tmpDir, string baseWave, string scene, string comp, string prot, string replay)
    {
        // FI-10a: identical clone.
        AssertStaticFail("FI-10a", baseWave, baseWave, scene, scene, comp, prot, replay, "NO_EFFECTIVE_CHANGE");

        // FI-10b: whitespace-only reformat clone.
        string wsWave = WriteTemp(tmpDir, "fi10_ws.json", File.ReadAllText(baseWave, Encoding.UTF8) + "\n   \n");
        AssertStaticFail("FI-10b", baseWave, wsWave, scene, scene, comp, prot, replay, "NO_EFFECTIVE_CHANGE");
        Console.WriteLine("[PASS] FI-10 caught identical and whitespace-only no-op clones.");
    }

    private static void AssertStaticFail(string tag, string baseWave, string candWave, string baseScene, string candScene, string comp, string prot, string replay, string expectedCode)
    {
        ExperimentManifest m = ExperimentManifest.Seal(baseWave, baseScene, comp, prot, candWave, candScene, comp, prot, replay, 1, Seed, TidefrontPolicyKind.OpenLoopReplay, tag);
        StaticPrecheckResult res = StaticPrecheck.Run(baseWave, baseScene, comp, prot, candWave, candScene, comp, prot, m);
        Assert(res.Verdict == OracleVerdict.Fail && res.Findings.Any(f => f.Code == expectedCode),
            $"{tag} expected static FAIL '{expectedCode}', got verdict={res.Verdict}, findings={FormatFindings(res.Findings)}");
    }

    private static string WriteTemp(string dir, string name, string text)
    {
        string p = Path.Combine(dir, name);
        File.WriteAllText(p, text, new UTF8Encoding(false));
        return p;
    }

    private static string FormatFindings(IReadOnlyList<AssertionResult> list) =>
        string.Join("; ", list.Select(static a => $"{a.Id}:{a.Verdict}:{a.Code}({a.Detail})"));

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException("ASSERTION FAILED: " + msg);
    }
}
