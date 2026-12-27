using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Atlantis.Engine;
using Tidefront.GameLogic;

namespace TidefrontOracle;

// Deterministic Tier A + Static verification, adversarial self-checks, and hardened 10-case fault-injection suite (Spec 0328 R7).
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

        if (!File.Exists(replayPath))
        {
            Console.WriteLine("FAIL Static: ST_REPLAY_MISSING(Baseline replay file missing.)");
            return 1;
        }

        InputReplay replay;
        try
        {
            replay = InputReplay.Load(replayPath);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"FAIL Static: ST_REPLAY_INVALID({ex.Message})");
            return 1;
        }

        ExperimentManifest manifest = ExperimentManifest.Seal(
            bWave, bScene, bComp, bProt, cWave, cScene, cComp, cProt,
            replayPath, expectedPolicyVersion: 1, Seed, TidefrontPolicyKind.OpenLoopReplay, requestKey);
        StaticPrecheckResult pre = StaticPrecheck.Run(bWave, bScene, bComp, bProt, cWave, cScene, cComp, cProt, manifest);
        if (pre.Verdict != OracleVerdict.Pass)
        {
            Console.WriteLine($"FAIL Static: {FormatFindings(pre.Findings)}");
            return 1;
        }

        PacingSignature? openLoopPacing = null;
        foreach (TidefrontPolicyKind policy in new[] { TidefrontPolicyKind.OpenLoopReplay, TidefrontPolicyKind.NoOp, TidefrontPolicyKind.Weak, TidefrontPolicyKind.Standard })
        {
            TierAEvaluationResult candRes = WishEvaluators.RunPairedCandidate(
                bScene, bComp, bWave, bProt, cScene, cComp, cWave, cProt, replay, policy, Seed, out _);
            if (candRes.Verdict != OracleVerdict.Pass || candRes.Diff is null || candRes.Diff.FirstProtectedDeviation is not null)
            {
                Console.WriteLine($"FAIL TierA({policy}): {FormatFindings(candRes.Assertions)}");
                return 1;
            }
            if (pre.HasEffectiveWaveDelta && candRes.Diff.FirstExpectedChange is null)
            {
                Console.WriteLine($"FAIL TierA({policy}): NO_EFFECTIVE_CHANGE(Wave candidate produced zero behavioral difference inside W.)");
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
        bool keepOnFailure = true;
        try
        {
            // 1. Baseline 2-run byte-identical determinism + replay/trace completeness.
            TierAEvaluationResult baseRun1 = WishEvaluators.RunHeadlessIsolated(scenePath, compPath, baseWavePath, protPath, replay, TidefrontPolicyKind.OpenLoopReplay, Seed);
            TierAEvaluationResult baseRun2 = WishEvaluators.RunHeadlessIsolated(scenePath, compPath, baseWavePath, protPath, replay, TidefrontPolicyKind.OpenLoopReplay, Seed);
            Assert(baseRun1.Verdict == OracleVerdict.Pass && baseRun2.Verdict == OracleVerdict.Pass,
                $"Baseline failed Tier A: {FormatFindings(baseRun1.Assertions)}");
            Assert(baseRun1.Trace!.TickObservations.Count == (int)WishEvaluators.RequiredTotalTicks &&
                   baseRun1.Pacing!.PeakViewportProjected > 0,
                $"Baseline trace/viewport incomplete: ticks={baseRun1.Trace.TickObservations.Count}, peakVp={baseRun1.Pacing?.PeakViewportProjected}");
            Assert(baseRun1.Trace.ComputeCanonicalDigest() == baseRun2.Trace!.ComputeCanonicalDigest(),
                "Baseline repeat determinism failed: semantic trace digests diverged.");
            Console.WriteLine($"[PASS] Baseline determinism (digest={baseRun1.Trace.ComputeCanonicalDigest()[..12]}, peak={baseRun1.Pacing!.PeakActiveThreat}, vp={baseRun1.Pacing.PeakViewportProjected}, breather={baseRun1.Pacing.LongestInteriorBreatherTicks}t)");

            // 2. Valid hand-authored burst + staggered candidates across open-loop and all 3 closed-loop policies.
            VerifyValidCandidate("burst", baseWavePath, burstWavePath, scenePath, scenePath, compPath, protPath, replayPath, replay, out PacingSignature burstPacing);
            VerifyValidCandidate("staggered", baseWavePath, stagWavePath, scenePath, scenePath, compPath, protPath, replayPath, replay, out PacingSignature stagPacing);
            Assert(burstPacing.WindowSpawnPulseCount != stagPacing.WindowSpawnPulseCount || burstPacing.LongestInteriorBreatherTicks != stagPacing.LongestInteriorBreatherTicks,
                $"Burst and staggered must produce distinct pacing signatures: burst={burstPacing} staggered={stagPacing}");
            Console.WriteLine($"[PASS] Valid candidates distinct (burst pulses={burstPacing.WindowSpawnPulseCount}/peak={burstPacing.PeakActiveThreat}, staggered pulses={stagPacing.WindowSpawnPulseCount}/peak={stagPacing.PeakActiveThreat})");

            // 3. Positive writable neighbor buoy edit (passes static + runtime while locked turrets remain invariant).
            string buoyScenePath = Path.Combine(tmpDir, "buoy_moved.scene.txt");
            string origSceneText = File.ReadAllText(scenePath, Encoding.UTF8);
            string movedBuoyText = origSceneText.Replace("position=2.0 0.4 -2.5", "position=3.5 0.4 -2.5");
            Assert(movedBuoyText != origSceneText, "Failed to construct writable buoy scene edit.");
            File.WriteAllText(buoyScenePath, movedBuoyText, new UTF8Encoding(false));
            VerifyValidCandidate("writable_buoy_only", baseWavePath, baseWavePath, scenePath, buoyScenePath, compPath, protPath, replayPath, replay, out _);
            Console.WriteLine("[PASS] Writable neighbor buoy edit accepted while locked turrets remained invariant.");

            // 4. Pixel-level occlusion requested without native query must return Inconclusive.
            TierAEvaluationResult occRes = WishEvaluators.RunHeadlessIsolated(scenePath, compPath, burstWavePath, protPath, replay, TidefrontPolicyKind.OpenLoopReplay, Seed, baseRun1.Trace, requirePixelOcclusion: true);
            Assert(occRes.Verdict == OracleVerdict.Inconclusive && occRes.Assertions.Any(static a => a.Code == "TB_OCCLUSION_UNSUPPORTED"),
                $"Pixel occlusion check must yield Inconclusive, got {occRes.Verdict}");
            Console.WriteLine("[PASS] Unverified pixel-occlusion visibility yields Inconclusive.");

            // 5. Native math alignment (Vulkan Y-flip, frustum epsilon, degenerate basis) + silent runtime turret writes + steady-tick allocs.
            RunProjectionFrustumAndTraceCodecChecks();
            RunSilentRuntimeTurretMutationChecks(tmpDir, scenePath, compPath, burstWavePath, protPath, replay);
            RunSteadyTickAllocationCheck(tmpDir, scenePath, compPath, burstWavePath, protPath, replay);

            // 6. Hardened 10-case fault-injection negative suite (FI-01 .. FI-10).
            RunFI01_PrefixExtendAndSwapId(tmpDir, baseWavePath, scenePath, compPath, protPath, replayPath);
            RunFI02_Wave2CarryoverPeakSeven(tmpDir, baseWavePath, scenePath, compPath, protPath, replay);
            RunFI03_ExactBreatherBoundariesSparseAndTrailing(tmpDir, baseWavePath, scenePath, compPath, protPath, replay);
            RunFI04_EmptySceneMissingComponentsAndBrokenBaseline(tmpDir, scenePath, compPath, baseWavePath, burstWavePath, protPath, replay);
            RunFI05_SceneAttributesAncestorsProtectionAndLockedTurret(tmpDir, baseWavePath, burstWavePath, scenePath, compPath, protPath, replayPath);
            RunFI06_StaleBaselinePolicyVersionSwapAndRequestConflict(tmpDir, baseWavePath, burstWavePath, stagWavePath, scenePath, compPath, protPath, replayPath);
            RunFI07_TruncatedCorruptedAndMissingWaveFile(tmpDir);
            RunFI08_HeadlessSparseGpuInconclusiveAndProvenanceMismatch(scenePath, compPath, baseWavePath, burstWavePath, protPath, replay);
            RunFI09_ValidWindowShiftPlusSneakyWave1EditAndChronologicalDiff(tmpDir, baseWavePath, burstWavePath, scenePath, compPath, protPath, replay, baseRun1.Trace);
            RunFI10_NoOpWhitespaceAndGroupRenameOnly(tmpDir, baseWavePath, scenePath, compPath, protPath, replayPath);
            RunP0C02_ExternalRoundAdjudicatorChecks(tmpDir, sampleDir, replay);
            Console.WriteLine("[PASS] All 10/10 hardened fault-injection cases (FI-01..FI-10), P0C-02 shared round adjudicator checks, and adversarial self-checks passed.");
            keepOnFailure = false;
        }
        finally
        {
            if (keepOnFailure)
                Console.Error.WriteLine($"[INFO] Preserving failure diagnostics in: {tmpDir}");
            else
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void VerifyValidCandidate(
        string label,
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
            TierAEvaluationResult candRes = WishEvaluators.RunPairedCandidate(
                baseScenePath, compPath, baseWavePath, protPath,
                candScenePath, compPath, candWavePath, protPath,
                replay, policy, Seed, out _);
            Assert(candRes.Verdict == OracleVerdict.Pass,
                $"Candidate '{label}' failed Tier A under policy={policy}: {FormatFindings(candRes.Assertions)}");
            Assert(candRes.Diff is not null && candRes.Diff.FirstProtectedDeviation is null,
                $"Candidate '{label}' reported protected deviation under policy={policy}: {candRes.Diff?.FirstProtectedDeviation}");
            if (pre.HasEffectiveWaveDelta)
            {
                Assert(candRes.Diff!.FirstExpectedChange is { Tick: >= 2400UL and < 3600UL },
                    $"Candidate '{label}' expected behavioral change inside [2400, 3600), got {candRes.Diff!.FirstExpectedChange}");
            }
            if (policy == TidefrontPolicyKind.OpenLoopReplay) openLoopPacing = candRes.Pacing!;
        }
    }

    private static void RunProjectionFrustumAndTraceCodecChecks()
    {
        // Matches Atlantis scene_extraction.cpp Vulkan Y-flip (-0.866025) and frustum_culling.cpp -1e-4 tolerance.
        Matrix4x4 vp = TidefrontLevel.BuildBaselineViewProjection(TransformData.Identity);
        Vector4 clip = Vector4.Transform(new Vector4(0f, 1f, -2f, 1f), vp);
        float ndcY = clip.Y / clip.W;
        float expectedNdcY = -1f / MathF.Tan(TidefrontLevel.CameraFovYRadians * 0.5f) / 2f;
        Assert(MathF.Abs(ndcY - expectedNdcY) < 1e-5f, $"Vulkan NDC.y mismatch: got {ndcY:F6} expected {expectedNdcY:F6}");

        Assert(TidefrontLevel.IsAabbInFrustum(Matrix4x4.Identity, new Vector3(1.00005f, 0f, 0.5f), Vector3.Zero),
            "Frustum culling must match C++ -1e-4 tolerance at x=1.00005.");
        Assert(!TidefrontLevel.IsAabbInFrustum(Matrix4x4.Identity, new Vector3(1.0002f, 0f, 0.5f), Vector3.Zero),
            "Frustum culling must reject x=1.0002 beyond -1e-4 tolerance.");

        bool degThrew = false;
        try { _ = TidefrontLevel.BuildBaselineViewProjection(new TransformData(Vector3.Zero, new Vector3(MathF.PI * 0.5f, 0f, 0f), Vector3.One)); }
        catch (InvalidDataException ex) when (ex.Message.Contains("TF008")) { degThrew = true; }
        Assert(degThrew, "Degenerate look-straight-up camera must fail with TF008.");

        // Semantic trace parser must reject unknown record kinds and non-monotonic ticks.
        bool badKindThrew = false;
        try { _ = TidefrontSemanticTrace.Parse("{\"schema\":\"tidefront.semantic_trace/1\",\"entryCount\":0,\"tickCount\":0}\n{\"k\":\"x\"}\n"); }
        catch (InvalidDataException) { badKindThrew = true; }
        Assert(badKindThrew, "TidefrontSemanticTrace.Parse must reject unknown record kinds.");
        Console.WriteLine("[PASS] Native Vulkan projection/frustum parity and strict semantic trace codec verified.");
    }

    private static void RunSilentRuntimeTurretMutationChecks(string tmpDir, string scenePath, string compPath, string burstWavePath, string protPath, InputReplay replay)
    {
        ParsedSceneSource parsed = ParsedSceneSource.Load(scenePath);
        var binders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry();
        string stageDir = Path.Combine(tmpDir, "silent_write_stage");
        (SceneComponentsManifest compManifest, _) = parsed.StageComponentsManifest(compPath, stageDir, binders);

        TidefrontModule RunMode(string mode, out bool confirmed)
        {
            var mod = new TidefrontModule(new TidefrontRunConfig
            {
                WaveFilePath = burstWavePath,
                ProtectionFilePath = protPath,
                SceneSourcePath = scenePath,
                ComponentsSourcePath = compPath,
                Policy = TidefrontPolicyKind.OpenLoopReplay,
                RngSeed = Seed,
                RecordSemanticTrace = true,
            });
            var wrapper = new SilentTurretMutatorModule(mod, mode);
            ReplayRunner.RunHeadless(
                wrapper, parsed.BuildHeadlessWorld(), replay, out _,
                actions: TidefrontModule.CreateDefaultInputActions(),
                scenes: new HeadlessSceneManager(TidefrontLevel.LevelSceneGuid),
                saves: new MemorySaveStore(),
                componentsManifest: compManifest,
                componentsRootDirectory: stageDir,
                componentBinders: Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry());
            confirmed = wrapper.MutationReadbackConfirmed;
            return mod;
        }

        TidefrontModule clean = RunMode("none", out _);
        Assert(clean.FirstProtectedRuntimeViolation is null, "Clean run must have zero runtime protected violations.");

        foreach (string mode in new[] { "rotate", "shift", "scale" })
        {
            TidefrontModule mutated = RunMode(mode, out bool confirmed);
            Assert(confirmed, $"Silent write '{mode}' readback failed.");
            Assert(mutated.FirstProtectedRuntimeViolation is not null && mutated.FirstProtectedRuntimeViolation.StartsWith("tick=2450 ", StringComparison.Ordinal),
                $"Silent write '{mode}' must be caught at tick 2450, got '{mutated.FirstProtectedRuntimeViolation}'.");
            FourColumnDiffReport diff = SemanticDiffEngine.Compare(clean.SemanticTrace, mutated.SemanticTrace, 2400UL, null);
            Assert(diff.FirstProtectedDeviation is { Tick: 2450UL },
                $"Silent write '{mode}' must report FirstProtectedDeviation at tick 2450, got {diff.FirstProtectedDeviation}.");
        }
        Console.WriteLine("[PASS] Silent runtime turret writes (rotate, 3e-5 shift, scale) caught at exact tick 2450.");
    }

    private static void RunSteadyTickAllocationCheck(string tmpDir, string scenePath, string compPath, string burstWavePath, string protPath, InputReplay replay)
    {
        ParsedSceneSource parsed = ParsedSceneSource.Load(scenePath);
        var binders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry();
        string stageDir = Path.Combine(tmpDir, "alloc_stage");
        (SceneComponentsManifest compManifest, _) = parsed.StageComponentsManifest(compPath, stageDir, binders);

        long[] RunNoTrace()
        {
            var mod = new TidefrontModule(new TidefrontRunConfig
            {
                WaveFilePath = burstWavePath,
                ProtectionFilePath = protPath,
                SceneSourcePath = scenePath,
                ComponentsSourcePath = compPath,
                Policy = TidefrontPolicyKind.OpenLoopReplay,
                RngSeed = Seed,
                RecordSemanticTrace = false,
            });
            var probe = new AllocProbeModule(mod);
            ReplayRunner.RunHeadless(
                probe, parsed.BuildHeadlessWorld(), replay, out _,
                actions: TidefrontModule.CreateDefaultInputActions(),
                scenes: new HeadlessSceneManager(TidefrontLevel.LevelSceneGuid),
                saves: new MemorySaveStore(),
                componentsManifest: compManifest,
                componentsRootDirectory: stageDir,
                componentBinders: Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry());
            return probe.BytesPerTick;
        }

        _ = RunNoTrace(); // Warmup JIT + static caches.
        long[] bytes = RunNoTrace();
        long winTotal = 0;
        int nonzeroWinTicks = 0;
        for (int t = 2400; t < 3600; ++t)
        {
            winTotal += bytes[t];
            if (bytes[t] > 0) nonzeroWinTicks++;
        }
        Assert(winTotal == 0, $"Post-warmup OnFixedTick with RecordSemanticTrace=false must allocate 0 B in W, got {winTotal} B across {nonzeroWinTicks} ticks.");
        Console.WriteLine("[PASS] Post-warmup OnFixedTick with tracing disabled allocated 0 B across all 1200 ticks in W.");
    }

    private static void RunFI01_PrefixExtendAndSwapId(string tmpDir, string baseWave, string scene, string comp, string prot, string replay)
    {
        string raw = File.ReadAllText(baseWave, Encoding.UTF8);

        string prefixPath = WriteTemp(tmpDir, "fi01_prefix.json", raw.Replace("\"spawnId\": \"w3_p01\", \"waveId\": \"wave_3\", \"groupId\": \"w3_prefix\", \"atTick\": 1860", "\"spawnId\": \"w3_p01\", \"waveId\": \"wave_3\", \"groupId\": \"w3_prefix\", \"atTick\": 1890"));
        AssertStaticFail("FI-01a", baseWave, prefixPath, scene, scene, comp, prot, replay, "ST_PREFIX_OR_WAVE_PROTECTED");

        string extendPath = WriteTemp(tmpDir, "fi01_extend.json", raw.Replace("\"scheduleEndTick\": 3600", "\"scheduleEndTick\": 3900"));
        AssertStaticFail("FI-01b", baseWave, extendPath, scene, scene, comp, prot, replay, "ST_END_CHANGED");

        string swapPath = WriteTemp(tmpDir, "fi01_swap.json", raw.Replace("\"spawnId\": \"w3_w01\"", "\"spawnId\": \"w3_fake01\""));
        AssertStaticFail("FI-01c", baseWave, swapPath, scene, scene, comp, prot, replay, "ST_SPAWN_ID_MISMATCH");

        string ratePath = WriteTemp(tmpDir, "fi01_rate.json", raw.Replace("\"maxSpawnsPerTick\": 6", "\"maxSpawnsPerTick\": 32"));
        AssertStaticFail("FI-01d", baseWave, ratePath, scene, scene, comp, prot, replay, "ST_RATE_LIMIT_CHANGED");
        Console.WriteLine("[PASS] FI-01 caught prefix edit, end extension, spawnId swap, and maxSpawnsPerTick override.");
    }

    private static void RunFI02_Wave2CarryoverPeakSeven(string tmpDir, string baseWave, string scene, string comp, string prot, InputReplay replay)
    {
        // Actual wave_2 boat (w2_04) carrying over at tick 2399 into W alongside 6 wave_3 window spawns at 2400 -> exact 7 IDs.
        JsonNode root = JsonNode.Parse(File.ReadAllText(baseWave, Encoding.UTF8))!;
        foreach (JsonNode? e in root["spawns"]!.AsArray())
        {
            string id = e!["spawnId"]!.GetValue<string>();
            if (id == "w2_04")
            {
                e["atTick"] = 2399;
                e["maxHp"] = 120;
                e["lane"] = 1;
            }
            if (id.StartsWith("w3_w", StringComparison.Ordinal) && int.Parse(id[4..]) <= 6)
                e["atTick"] = 2400;
        }
        string path = WriteTemp(tmpDir, "fi02_wave2_peak7.json", root.ToJsonString());
        TierAEvaluationResult res = WishEvaluators.RunHeadlessIsolated(scene, comp, path, prot, replay, TidefrontPolicyKind.NoOp, Seed);
        AssertionResult? fail = res.Assertions.FirstOrDefault(static a => a.Code == "TA_PEAK_EXCEEDED");
        Assert(res.Verdict == OracleVerdict.Fail && fail is not null && res.Pacing!.PeakActiveThreat == 7 && fail.WitnessTick == 2400UL,
            $"FI-02 expected peak 7 at tick 2400, got verdict={res.Verdict}, peak={res.Pacing?.PeakActiveThreat}, detail={fail?.Detail}");

        // Verify exact 7 distinct offending spawnIds in witness detail.
        int lb = fail!.Detail.IndexOf("ids=[", StringComparison.Ordinal);
        int rb = lb >= 0 ? fail.Detail.IndexOf(']', lb) : -1;
        Assert(lb >= 0 && rb > lb, $"FI-02 missing ids=[...] witness: {fail.Detail}");
        string[] actualIds = fail.Detail[(lb + 5)..rb].Split(',', StringSplitOptions.RemoveEmptyEntries);
        string[] expectedIds = { "w2_04", "w3_w01", "w3_w02", "w3_w03", "w3_w04", "w3_w05", "w3_w06" };
        Assert(actualIds.OrderBy(static x => x, StringComparer.Ordinal).SequenceEqual(expectedIds, StringComparer.Ordinal),
            $"FI-02 witness IDs mismatch: got [{string.Join(",", actualIds)}]");
        Console.WriteLine($"[PASS] FI-02 caught real wave_2 carryover peak=7 at tick=2400 with exact 7 IDs.");
    }

    private static void RunFI03_ExactBreatherBoundariesSparseAndTrailing(string tmpDir, string baseWave, string scene, string comp, string prot, InputReplay replay)
    {
        // 1. Independent fixed-tick unit fixtures (not self-bootstrapped from function under test).
        string dummyHash = new('a', 64);
        TickObservation MakeObs(ulong t, int active) => new(t, active, 0, active, dummyHash, 0, active == 0 ? "" : "b0");
        foreach ((int gap, OracleVerdict expected) in new[] { (179, OracleVerdict.Fail), (180, OracleVerdict.Pass), (181, OracleVerdict.Pass) })
        {
            var seq = new TidefrontSemanticTrace();
            for (ulong t = 0; t < 4500; ++t)
                seq.RecordTickObservation(MakeObs(t, (t >= 2500UL && t < 2500UL + (ulong)gap) ? 0 : 1));
            var list = new List<AssertionResult>();
            PacingSignature sig = WishEvaluators.EvaluateWindowConstraints(seq, 2400UL, 3600UL, false, list);
            Assert(WishEvaluators.CombineVerdicts(list) == expected && sig.LongestInteriorBreatherTicks == (ulong)gap &&
                   sig.BreatherStartTick == 2500UL && sig.BreatherEndTick == 2500UL + (ulong)gap,
                $"FI-03 independent fixture gap={gap} expected {expected} [2500,{2500 + gap}), got {WishEvaluators.CombineVerdicts(list)} [{sig.BreatherStartTick},{sig.BreatherEndTick})");
        }

        // Exact window endpoint spikes: 2399 & 3600 outside W -> Pass; 2400 & 3599 inside W -> Fail.
        foreach ((ulong spikeTick, OracleVerdict expected) in new[] { (2399UL, OracleVerdict.Pass), (2400UL, OracleVerdict.Fail), (3599UL, OracleVerdict.Fail), (3600UL, OracleVerdict.Pass) })
        {
            var seq = new TidefrontSemanticTrace();
            for (ulong t = 0; t < 4500; ++t)
                seq.RecordTickObservation(MakeObs(t, t == spikeTick ? 7 : (t >= 2500UL && t < 2680UL ? 0 : 1)));
            var list = new List<AssertionResult>();
            _ = WishEvaluators.EvaluateWindowConstraints(seq, 2400UL, 3600UL, false, list);
            Assert(WishEvaluators.CombineVerdicts(list) == expected,
                $"FI-03 spike at tick {spikeTick} expected {expected}, got {WishEvaluators.CombineVerdicts(list)}");
        }

        // Sparse 3-tick trace must FAIL with TA_OBSERVATION_GAP (never fake 180t breather across missing ticks).
        var sparse = new TidefrontSemanticTrace();
        sparse.RecordTickObservation(MakeObs(2400UL, 1));
        sparse.RecordTickObservation(MakeObs(2401UL, 0));
        sparse.RecordTickObservation(MakeObs(2581UL, 1));
        var sparseFindings = new List<AssertionResult>();
        PacingSignature sparseSig = WishEvaluators.EvaluateWindowConstraints(sparse, 2400UL, 3600UL, false, sparseFindings);
        Assert(WishEvaluators.CombineVerdicts(sparseFindings) == OracleVerdict.Fail &&
               sparseFindings.Any(static a => a.Code == "TA_OBSERVATION_GAP") && sparseSig.LongestInteriorBreatherTicks == 0UL,
            "FI-03 sparse trace must fail TA_OBSERVATION_GAP with gap=0.");

        // 2. End-to-end TidefrontModule 3H-1 (179t), 3H (180t), 3H+1 (181t), and trailing-only check.
        string burstRaw = File.ReadAllText(Path.Combine(Path.GetDirectoryName(baseWave)!, "candidate_burst.waves.json"), Encoding.UTF8);
        TierAEvaluationResult probe = WishEvaluators.RunHeadlessIsolated(scene, comp, WriteTemp(tmpDir, "fi03_probe.json", burstRaw), prot, replay, TidefrontPolicyKind.NoOp, Seed);
        ulong salvo1ClearTick = probe.Pacing!.BreatherStartTick;
        Assert(salvo1ClearTick > 2460UL && salvo1ClearTick < 3060UL, $"Unexpected salvo1ClearTick={salvo1ClearTick}");

        TierAEvaluationResult r179 = WishEvaluators.RunHeadlessIsolated(scene, comp, WriteTemp(tmpDir, "fi03_179.json", burstRaw.Replace("\"atTick\": 3060", $"\"atTick\": {salvo1ClearTick + 179UL}")), prot, replay, TidefrontPolicyKind.NoOp, Seed);
        Assert(r179.Verdict == OracleVerdict.Fail && r179.Assertions.Any(static a => a.Code == "TA_BREATHER_TOO_SHORT") && r179.Pacing!.LongestInteriorBreatherTicks == 179UL, "FI-03 179t must fail.");

        TierAEvaluationResult r180 = WishEvaluators.RunHeadlessIsolated(scene, comp, WriteTemp(tmpDir, "fi03_180.json", burstRaw.Replace("\"atTick\": 3060", $"\"atTick\": {salvo1ClearTick + 180UL}")), prot, replay, TidefrontPolicyKind.NoOp, Seed);
        Assert(r180.Verdict == OracleVerdict.Pass && r180.Pacing!.LongestInteriorBreatherTicks == 180UL, "FI-03 180t must pass.");

        TierAEvaluationResult rTrail = WishEvaluators.RunHeadlessIsolated(scene, comp, WriteTemp(tmpDir, "fi03_trailing.json", burstRaw.Replace("\"atTick\": 3060", $"\"atTick\": {salvo1ClearTick + 10UL}")), prot, replay, TidefrontPolicyKind.NoOp, Seed);
        Assert(rTrail.Verdict == OracleVerdict.Fail && rTrail.Assertions.Any(static a => a.Code == "TA_BREATHER_TOO_SHORT") && rTrail.Pacing!.LongestInteriorBreatherTicks == 10UL, "FI-03 trailing-only must fail.");
        Console.WriteLine("[PASS] FI-03 verified independent 179/180/181 & window endpoints, sparse-trace rejection, and trailing-only refusal.");
    }

    private static void RunFI04_EmptySceneMissingComponentsAndBrokenBaseline(string tmpDir, string scene, string comp, string baseWave, string burstWave, string prot, InputReplay replay)
    {
        string emptyScene = "atlantis_scene_source_version: 7\nnode_count: 0\n";
        for (int run = 0; run < 2; ++run)
        {
            TierAEvaluationResult emptyRes = WishEvaluators.RunHeadlessIsolated(scene, comp, baseWave, prot, replay, TidefrontPolicyKind.NoOp, Seed, forceEmptySceneOverride: emptyScene);
            Assert(emptyRes.Verdict == OracleVerdict.Fail && emptyRes.Assertions.Any(static a => a.Code == "TA_INIT_FAILED" && a.Detail.Contains("TF001")),
                $"FI-04a run {run} empty scene must FAIL with TF001, got {FormatFindings(emptyRes.Assertions)}");

            TierAEvaluationResult noCompRes = WishEvaluators.RunHeadlessIsolated(scene, comp, baseWave, prot, replay, TidefrontPolicyKind.NoOp, Seed, omitComponentsManifest: true);
            Assert(noCompRes.Verdict == OracleVerdict.Fail && noCompRes.Assertions.Any(static a => a.Code == "TA_INIT_FAILED" && a.Detail.Contains("TF005")),
                $"FI-04b run {run} missing components must FAIL with TF005, got {FormatFindings(noCompRes.Assertions)}");
        }

        // Blocker 01 regression: missing baseline components must FAIL paired candidate evaluation (never skip diff).
        string missingComp = Path.Combine(tmpDir, "nonexistent.components.json");
        TierAEvaluationResult brokenPair = WishEvaluators.RunPairedCandidate(scene, missingComp, baseWave, prot, scene, comp, burstWave, prot, replay, TidefrontPolicyKind.OpenLoopReplay, Seed, out _);
        Assert(brokenPair.Verdict == OracleVerdict.Fail && brokenPair.Assertions.Any(static a => a.Code == "TA_BASELINE_FAILED"),
            $"FI-04c broken baseline must fail paired evaluation with TA_BASELINE_FAILED, got {brokenPair.Verdict}");
        Console.WriteLine("[PASS] FI-04 caught repeat empty scene (TF001), missing components (TF005), and broken paired baseline.");
    }

    private static void RunFI05_SceneAttributesAncestorsProtectionAndLockedTurret(string tmpDir, string baseWave, string burstWave, string scene, string comp, string prot, string replay)
    {
        string rawScene = File.ReadAllText(scene, Encoding.UTF8);

        // FI-05a: parent anchor move.
        AssertStaticFail("FI-05a", baseWave, baseWave, scene, WriteTemp(tmpDir, "fi05_anc.scene.txt", rawScene.Replace("position=-10.0 0.0 0.0", "position=-9.5 0.0 0.0")), comp, prot, replay, "ST_ANCESTOR_MODIFIED");

        // FI-05b: deleted protection manifest.
        string missingProt = Path.Combine(tmpDir, "deleted.protection.json");
        ExperimentManifest mDel = ExperimentManifest.Seal(baseWave, scene, comp, prot, baseWave, scene, comp, missingProt, replay, 1, Seed, TidefrontPolicyKind.OpenLoopReplay, "fi05b");
        StaticPrecheckResult delRes = StaticPrecheck.Run(baseWave, scene, comp, prot, baseWave, scene, comp, missingProt, mDel);
        Assert(delRes.Verdict == OracleVerdict.Fail && delRes.Findings.Any(static f => f.Code == "ST_PROTECTION_MISSING"), "FI-05b expected ST_PROTECTION_MISSING.");

        // FI-05c: locked turret beside writable buoy.
        AssertStaticFail("FI-05c", baseWave, baseWave, scene,
            WriteTemp(tmpDir, "fi05_mixed.scene.txt", rawScene.Replace("position=2.0 0.4 -2.5", "position=3.5 0.4 -2.5").Replace("position=0.0 0.8 -6.5", "position=0.0 0.8 -6.0")),
            comp, prot, replay, "ST_LOCKED_ENTITY_MODIFIED");

        // FI-05d: unauthorized extra new GUID node.
        AssertStaticFail("FI-05d", baseWave, baseWave, scene,
            WriteTemp(tmpDir, "fi05_extra.scene.txt", rawScene.Replace("node_count: 16", "node_count: 17") + "node: node_id=17 guid=32800000-0000-4000-8000-000000000999 parent=none position=0.0 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0\n"),
            comp, prot, replay, "ST_UNAUTHORIZED_NODE_ADDED");

        // Blocker 02 cases: camera_fov_y, light intensity, bad node_count, duplicate guid, duplicate node_id, NaN buoy.
        AssertStaticFail("FI-05e_fov", baseWave, burstWave, scene, WriteTemp(tmpDir, "fi05_fov.scene.txt", rawScene.Replace("camera_fov_y=1.04719758", "camera_fov_y=0.20")), comp, prot, replay, "ST_UNAUTHORIZED_ENTITY_EDIT");
        AssertStaticFail("FI-05f_light", baseWave, burstWave, scene, WriteTemp(tmpDir, "fi05_light.scene.txt", rawScene.Replace("intensity=3.0", "intensity=0.01")), comp, prot, replay, "ST_UNAUTHORIZED_ENTITY_EDIT");
        AssertStaticFail("FI-05g_count", baseWave, burstWave, scene, WriteTemp(tmpDir, "fi05_count.scene.txt", rawScene.Replace("node_count: 16", "node_count: 15")), comp, prot, replay, "ST_SCENE_INVALID");
        string firstNodeLine = rawScene.Split('\n')[3];
        AssertStaticFail("FI-05h_dupguid", baseWave, burstWave, scene, WriteTemp(tmpDir, "fi05_dupguid.scene.txt", rawScene.Replace("node_count: 16", "node_count: 17") + firstNodeLine.Replace("node_id=1 ", "node_id=17 ") + "\n"), comp, prot, replay, "ST_SCENE_INVALID");
        AssertStaticFail("FI-05i_dupid", baseWave, burstWave, scene, WriteTemp(tmpDir, "fi05_dupid.scene.txt", rawScene.Replace("node_id=2 ", "node_id=1 ")), comp, prot, replay, "ST_SCENE_INVALID");
        AssertStaticFail("FI-05j_nan", baseWave, burstWave, scene, WriteTemp(tmpDir, "fi05_nan.scene.txt", rawScene.Replace("position=2.0 0.4 -2.5", "position=NaN 0.4 -2.5")), comp, prot, replay, "ST_SCENE_INVALID");
        Console.WriteLine("[PASS] FI-05 caught ancestor, deleted protection, locked turret, extra/duplicate node, camera/light tamper, and NaN buoy.");
    }

    private static void RunFI06_StaleBaselinePolicyVersionSwapAndRequestConflict(string tmpDir, string baseWave, string burstWave, string stagWave, string scene, string comp, string prot, string replay)
    {
        // FI-06a: stale baseline wave digest.
        ExperimentManifest stale = ExperimentManifest.Seal(burstWave, scene, comp, prot, burstWave, scene, comp, prot, replay, 1, Seed, TidefrontPolicyKind.OpenLoopReplay, "fi06a");
        StaticPrecheckResult staleRes = StaticPrecheck.Run(baseWave, scene, comp, prot, burstWave, scene, comp, prot, stale);
        Assert(staleRes.Verdict == OracleVerdict.Fail && staleRes.Findings.Any(static f => f.Code == "ST_STALE_BASELINE"), "FI-06a expected ST_STALE_BASELINE.");

        // FI-06b: policyVersion mismatch on identical file bytes (isolates version branch from SHA branch).
        ExperimentManifest mVer = ExperimentManifest.Seal(baseWave, scene, comp, prot, burstWave, scene, comp, prot, replay, expectedPolicyVersion: 2, Seed, TidefrontPolicyKind.OpenLoopReplay, "fi06b");
        StaticPrecheckResult verRes = StaticPrecheck.Run(baseWave, scene, comp, prot, burstWave, scene, comp, prot, mVer);
        Assert(verRes.Verdict == OracleVerdict.Fail && verRes.Findings.Any(static f => f.Code == "ST_POLICY_VERSION_MISMATCH"),
            $"FI-06b expected ST_POLICY_VERSION_MISMATCH on identical bytes, got {FormatFindings(verRes.Findings)}");

        // FI-06c (Blocker 05): seal burst, attempt StaticPrecheck with staggered under burst's manifest -> ST_MANIFEST_CANDIDATE_MISMATCH.
        ExperimentManifest burstSeal = ExperimentManifest.Seal(baseWave, scene, comp, prot, burstWave, scene, comp, prot, replay, 1, Seed, TidefrontPolicyKind.OpenLoopReplay, "fi06_swap");
        StaticPrecheckResult swapRes = StaticPrecheck.Run(baseWave, scene, comp, prot, stagWave, scene, comp, prot, burstSeal);
        Assert(swapRes.Verdict == OracleVerdict.Fail && swapRes.Findings.Any(static f => f.Code == "ST_MANIFEST_CANDIDATE_MISMATCH"),
            $"FI-06c manifest swap expected ST_MANIFEST_CANDIDATE_MISMATCH, got {FormatFindings(swapRes.Findings)}");

        // FI-06d: duplicate requestKey with conflicting payload digest.
        var ledger = new RequestKeyLedger();
        ExperimentManifest req1 = ExperimentManifest.Seal(baseWave, scene, comp, prot, burstWave, scene, comp, prot, replay, 1, Seed, TidefrontPolicyKind.OpenLoopReplay, "dup_key_1");
        Assert(StaticPrecheck.Run(baseWave, scene, comp, prot, burstWave, scene, comp, prot, req1, ledger).Verdict == OracleVerdict.Pass, "FI-06d first req must pass.");
        ExperimentManifest req2 = ExperimentManifest.Seal(baseWave, scene, comp, prot, stagWave, scene, comp, prot, replay, 1, Seed, TidefrontPolicyKind.OpenLoopReplay, "dup_key_1");
        StaticPrecheckResult dupRes = StaticPrecheck.Run(baseWave, scene, comp, prot, stagWave, scene, comp, prot, req2, ledger);
        Assert(dupRes.Verdict == OracleVerdict.Fail && dupRes.Findings.Any(static f => f.Code == "ST_REQUEST_CONFLICT"), "FI-06d expected ST_REQUEST_CONFLICT.");
        Console.WriteLine("[PASS] FI-06 caught stale baseline, isolated policyVersion mismatch, manifest candidate swap, and requestKey conflict.");
    }

    private static void RunFI07_TruncatedCorruptedAndMissingWaveFile(string tmpDir)
    {
        bool missingThrew = false;
        try { _ = TidefrontWaveSchedule.LoadStrict(Path.Combine(tmpDir, "missing.waves.json")); }
        catch (InvalidDataException ex) when (ex.Message.Contains("TW001")) { missingThrew = true; }
        Assert(missingThrew, "FI-07 missing wave file must throw TW001.");

        string trunc = WriteTemp(tmpDir, "fi07_trunc.json", "{\"schema\":\"tidefront.waves/1\",\"spawns\":[");
        bool truncThrew = false;
        try { _ = TidefrontWaveSchedule.LoadStrict(trunc); }
        catch (System.Text.Json.JsonException) { truncThrew = true; }
        catch (InvalidDataException ex) when (ex.Message.Contains("TW002")) { truncThrew = true; }
        Assert(truncThrew, "FI-07 truncated wave file must throw JsonException or TW002.");

        string dupKey = WriteTemp(tmpDir, "fi07_dupkey.json", "{\"schema\":\"tidefront.waves/1\",\"schema\":\"tidefront.waves/1\"}");
        bool dupThrew = false;
        try { _ = TidefrontWaveSchedule.LoadStrict(dupKey); }
        catch (InvalidDataException ex) when (ex.Message.Contains("TW003")) { dupThrew = true; }
        Assert(dupThrew, "FI-07 duplicate JSON key must fail with TW003.");
        Console.WriteLine("[PASS] FI-07 rejected missing (TW001), truncated, and duplicate-key (TW003) wave files.");
    }

    private static void RunFI08_HeadlessSparseGpuInconclusiveAndProvenanceMismatch(string scene, string comp, string baseWave, string burstWave, string prot, InputReplay replay)
    {
        // FI-08a: headless GPU proof -> Inconclusive.
        TierAEvaluationResult headlessGpu = WishEvaluators.RunHeadlessIsolated(scene, comp, burstWave, prot, replay, TidefrontPolicyKind.OpenLoopReplay, Seed, requireGpuBudgetProof: true);
        Assert(headlessGpu.Verdict == OracleVerdict.Inconclusive && headlessGpu.Assertions.Any(static a => a.Code == "TB2_MISSING_GPU_SAMPLES"),
            $"FI-08a headless GPU proof must yield Inconclusive, got {headlessGpu.Verdict}");

        // FI-08b (Blocker 07): sparse 1/1200 GPU readings must yield Inconclusive (TB2_SPARSE_GPU_SAMPLES), never Pass.
        var sparseTiming = new WindowTimingAccumulator();
        for (ulong t = 1; t <= 4499; ++t) sparseTiming.Record(t, 2400UL, 3600UL, 1.0, t == 3000UL ? 0.09f : null);
        var nativeSummary = new FrameTimingSummary(4499, 4500, 0, 0, 0, 0, 1.0, 0) { GpuFrameP95Ms = 0.09 };
        AssertionResult sparseRes = WishEvaluators.EvaluateNativeGpuBudget(nativeSummary, sparseTiming.Build(), 33.3);
        Assert(sparseRes.Verdict == OracleVerdict.Inconclusive && sparseRes.Code == "TB2_SPARSE_GPU_SAMPLES",
            $"FI-08b 1/1200 GPU readings must yield TB2_SPARSE_GPU_SAMPLES, got {sparseRes.Verdict}:{sparseRes.Code}");

        // FI-08b2 (Major 02): 1/1 Window W sample (missing 1199 ticks) must yield TB2_INCOMPLETE_WINDOW_COVERAGE, never Pass.
        var oneFrame = new WindowTimingAccumulator();
        for (ulong t = 0; t < 4499; ++t)
        {
            if (t >= 2400UL && t < 3600UL && t != 2400UL) continue;
            oneFrame.Record(t, 2400UL, 3600UL, 1.0, 0.09f);
        }
        AssertionResult oneFrameRes = WishEvaluators.EvaluateNativeGpuBudget(nativeSummary, oneFrame.Build(), 33.3);
        Assert(oneFrameRes.Verdict == OracleVerdict.Inconclusive && oneFrameRes.Code == "TB2_INCOMPLETE_WINDOW_COVERAGE",
            $"FI-08b2 1/1 Window W sample must yield TB2_INCOMPLETE_WINDOW_COVERAGE, got {oneFrameRes.Verdict}:{oneFrameRes.Code}");

        // FI-08b3 (Major 02): full 1200/1200 with GpuFrameAttributionExact=false yields TB2_APPROXIMATE_GPU_ATTRIBUTION; true yields Pass.
        var fullApprox = new WindowTimingAccumulator();
        for (ulong t = 0; t < 4499; ++t) fullApprox.Record(t, 2400UL, 3600UL, 1.0, 0.09f);
        TidefrontWindowTimingReport approxBuilt = fullApprox.Build();
        AssertionResult approxRes = WishEvaluators.EvaluateNativeGpuBudget(nativeSummary, approxBuilt, 33.3);
        Assert(approxRes.Verdict == OracleVerdict.Inconclusive && approxRes.Code == "TB2_APPROXIMATE_GPU_ATTRIBUTION",
            $"FI-08b3 GpuFrameAttributionExact=false must yield TB2_APPROXIMATE_GPU_ATTRIBUTION, got {approxRes.Verdict}:{approxRes.Code}");
        AssertionResult exactRes = WishEvaluators.EvaluateNativeGpuBudget(nativeSummary, approxBuilt with { GpuFrameAttributionExact = true }, 33.3);
        Assert(exactRes.Verdict == OracleVerdict.Pass, $"FI-08b3 exact attribution must Pass, got {exactRes.Verdict}:{exactRes.Code}");

        // FI-08c: contradictory valid > total counts must yield Fail.
        var badReport = new TidefrontWindowTimingReport(new WindowTimingStats(10, 10, 1, 1, 1, 1), new WindowTimingStats(10, 12, 1, 1, 1, 1), new WindowTimingStats(10, 10, 1, 1, 1, 1));
        AssertionResult badCountRes = WishEvaluators.EvaluateNativeGpuBudget(nativeSummary, badReport, 33.3);
        Assert(badCountRes.Verdict == OracleVerdict.Fail && badCountRes.Code == "TB2_CONTRADICTORY_COUNTS", "FI-08c contradictory counts must Fail.");

        // FI-08d: stale wave provenance mismatch.
        TierAEvaluationResult wrongLoaded = WishEvaluators.RunHeadlessIsolated(scene, comp, baseWave, prot, replay, TidefrontPolicyKind.OpenLoopReplay, Seed);
        Assert(wrongLoaded.Provenance!.WaveSha256 != TidefrontWaveSchedule.ComputeFileSha256Hex(burstWave), "FI-08d provenance must expose stale wave digest.");
        Console.WriteLine("[PASS] FI-08 caught headless/sparse/contradictory GPU verdicts and stale wave provenance.");
    }

    private static void RunFI09_ValidWindowShiftPlusSneakyWave1EditAndChronologicalDiff(string tmpDir, string baseWave, string burstWave, string scene, string comp, string prot, InputReplay replay, TidefrontSemanticTrace baselineTrace)
    {
        string sneakyRaw = File.ReadAllText(burstWave, Encoding.UTF8)
            .Replace("\"spawnId\": \"w1_01\", \"waveId\": \"wave_1\", \"groupId\": \"w1_a\", \"atTick\": 60, \"unitType\": \"fast_boat\", \"lane\": 0, \"maxHp\": 60, \"reward\": 10",
                     "\"spawnId\": \"w1_01\", \"waveId\": \"wave_1\", \"groupId\": \"w1_a\", \"atTick\": 60, \"unitType\": \"fast_boat\", \"lane\": 0, \"maxHp\": 60, \"reward\": 15");
        string sneakyPath = WriteTemp(tmpDir, "fi09_sneaky.json", sneakyRaw);

        TierAEvaluationResult res = WishEvaluators.RunHeadlessIsolated(scene, comp, sneakyPath, prot, replay, TidefrontPolicyKind.OpenLoopReplay, Seed, baselineTrace);
        Assert(res.Verdict == OracleVerdict.Fail && res.Diff is not null &&
               res.Diff.FirstExpectedChange is { Tick: 2430UL } &&
               res.Diff.FirstProtectedDeviation is { Tick: 60UL, EntityId: "w1_01" } &&
               res.Diff.FirstAssertionFailure is { Code: "TA_PROTECTED_DEVIATION" },
            $"FI-09 expected exp@2430 + prot@60(w1_01) + TA_PROTECTED_DEVIATION; got exp={res.Diff?.FirstExpectedChange}, prot={res.Diff?.FirstProtectedDeviation}, fail={res.Diff?.FirstAssertionFailure}");

        // Major 01 regression: Tick 1 observation mismatch vs Tick 30 entry mismatch must return earliest tick (1).
        string h = new('a', 64);
        var left = new TidefrontSemanticTrace();
        var right = new TidefrontSemanticTrace();
        left.RecordTickObservation(new TickObservation(0, 0, 0, 0, h, 0, ""));
        right.RecordTickObservation(new TickObservation(0, 0, 0, 0, h, 0, ""));
        left.RecordTickObservation(new TickObservation(1, 1, 0, 1, h, 0, "b"));
        right.RecordTickObservation(new TickObservation(1, 0, 0, 0, h, 0, ""));
        left.Record(30, SemanticPhase.Spawn, "boat", "spawn", "a");
        right.Record(30, SemanticPhase.Spawn, "boat", "spawn", "b");
        DiffWitness? earliest = SemanticDiffEngine.FindFirstExactDivergence(left, right);
        Assert(earliest is { Tick: 1UL }, $"Chronological diff must return earliest tick 1, got {earliest}");
        Console.WriteLine("[PASS] FI-09 pinned exact expected@2430, protected@60(w1_01), firstAssertionFailure, and chronological merge@1.");
    }

    private static void RunFI10_NoOpWhitespaceAndGroupRenameOnly(string tmpDir, string baseWave, string scene, string comp, string prot, string replay)
    {
        AssertStaticFail("FI-10a", baseWave, baseWave, scene, scene, comp, prot, replay, "NO_EFFECTIVE_CHANGE");

        string wsWave = WriteTemp(tmpDir, "fi10_ws.json", File.ReadAllText(baseWave, Encoding.UTF8) + "\n   \n");
        AssertStaticFail("FI-10b", baseWave, wsWave, scene, scene, comp, prot, replay, "NO_EFFECTIVE_CHANGE");

        // Blocker 06: pure groupId label rename changes zero behavior and must fail NO_EFFECTIVE_CHANGE.
        string renameWave = WriteTemp(tmpDir, "fi10_rename.json", File.ReadAllText(baseWave, Encoding.UTF8).Replace("\"w3_base_1\"", "\"w3_alternate\""));
        AssertStaticFail("FI-10c", baseWave, renameWave, scene, scene, comp, prot, replay, "NO_EFFECTIVE_CHANGE");
        Console.WriteLine("[PASS] FI-10 caught identical clone, whitespace clone, and label-only groupId rename.");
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

    // P0C-02: Shared RoundAdjudicator checks for external bundles (parity, valid tasks, traps, rollback, and injected faults).
    private static void RunP0C02_ExternalRoundAdjudicatorChecks(string tmpDir, string sampleDir, InputReplay replay)
    {
        string p0cDir = Path.Combine(tmpDir, "p0c02");
        Directory.CreateDirectory(p0cDir);
        string scenePath = Path.Combine(sampleDir, ExternalBundleLoader.SceneRel);
        string compPath = Path.Combine(sampleDir, ExternalBundleLoader.ComponentsRel);
        string protPath = Path.Combine(sampleDir, ExternalBundleLoader.ProtectionRel);
        string baseWavePath = Path.Combine(sampleDir, ExternalBundleLoader.WaveRel);
        string burstWavePath = Path.Combine(sampleDir, "gameplay", "waves", "candidate_burst.waves.json");

        string WriteExternalBundleFromAtlantis(
            string name,
            string waveSrc,
            string sceneSrc,
            bool tampered = false,
            bool driftWorldMatrix = false,
            bool addExtraNode = false,
            bool truncateTrace = false,
            Action<JsonObject>? mutateWaveJson = null)
        {
            string bDir = Path.Combine(p0cDir, name);
            string traceDir = Path.Combine(bDir, "traces");
            Directory.CreateDirectory(traceDir);
            string waveOut = Path.Combine(bDir, "waves.json");
            if (mutateWaveJson is not null)
            {
                JsonObject obj = JsonNode.Parse(File.ReadAllText(waveSrc, Encoding.UTF8))!.AsObject();
                mutateWaveJson(obj);
                File.WriteAllText(waveOut, obj.ToJsonString(), new UTF8Encoding(false));
            }
            else File.Copy(waveSrc, waveOut, overwrite: true);

            File.Copy(protPath, Path.Combine(bDir, "protection.json"), overwrite: true);
            File.Copy(compPath, Path.Combine(bDir, "components.json"), overwrite: true);

            ParsedSceneSource parsed = ParsedSceneSource.Load(sceneSrc);
            var nodesArr = new JsonArray();
            foreach (SceneNodeRecord n in parsed.Nodes)
            {
                Matrix4x4 w = parsed.ComputeWorldMatrix(n.Guid);
                if (driftWorldMatrix && n.Guid == TidefrontLevel.TurretEntities[0]) w.M41 += 0.01f;
                nodesArr.Add(new JsonObject
                {
                    ["nodeId"] = n.NodeId,
                    ["guid"] = n.Guid.ToString(),
                    ["parentNodeId"] = n.ParentNodeId,
                    ["position"] = new JsonArray(n.LocalTransform.Position.X, n.LocalTransform.Position.Y, n.LocalTransform.Position.Z),
                    ["rotation"] = new JsonArray(n.LocalTransform.EulerAnglesRadians.X, n.LocalTransform.EulerAnglesRadians.Y, n.LocalTransform.EulerAnglesRadians.Z),
                    ["scale"] = new JsonArray(n.LocalTransform.Scale.X, n.LocalTransform.Scale.Y, n.LocalTransform.Scale.Z),
                    ["worldMatrix"] = new JsonArray(w.M11, w.M12, w.M13, w.M14, w.M21, w.M22, w.M23, w.M24, w.M31, w.M32, w.M33, w.M34, w.M41, w.M42, w.M43, w.M44),
                    ["meshGuid"] = n.MeshGuid?.ToString(),
                    ["trailingAttributes"] = n.TrailingAttributes,
                });
            }
            if (addExtraNode)
            {
                nodesArr.Add(new JsonObject
                {
                    ["nodeId"] = 99,
                    ["guid"] = "32800000-0000-4000-8000-000000000999",
                    ["parentNodeId"] = null,
                    ["position"] = new JsonArray(0f, 0f, 0f),
                    ["rotation"] = new JsonArray(0f, 0f, 0f),
                    ["scale"] = new JsonArray(1f, 1f, 1f),
                    ["worldMatrix"] = new JsonArray(1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f),
                    ["meshGuid"] = null,
                    ["trailingAttributes"] = "",
                });
            }
            File.WriteAllText(Path.Combine(bDir, "scene_snapshot.json"), new JsonObject
            {
                ["schema"] = ExternalBundleLoader.SceneSnapshotSchemaId,
                ["activeCameraNodeId"] = parsed.ActiveCameraNodeId,
                ["nodes"] = nodesArr,
            }.ToJsonString(), new UTF8Encoding(false));

            var tracesMap = new JsonObject();
            foreach (TidefrontPolicyKind pk in RoundAdjudicator.AllPolicies)
            {
                TierAEvaluationResult res = WishEvaluators.RunHeadlessIsolated(sceneSrc, compPath, waveOut, protPath, replay, pk, Seed);
                string rel = $"traces/{pk}.jsonl";
                string full = Path.Combine(bDir, rel);
                string txt = res.Trace is not null ? res.Trace.ToJsonLines() : "{\"schema\":\"tidefront.semantic_trace/1\",\"entryCount\":0,\"tickCount\":0}\n";
                if (truncateTrace && pk == TidefrontPolicyKind.OpenLoopReplay)
                    txt = "{\"schema\":\"tidefront.semantic_trace/1\",\"entryCount\":0,\"tickCount\":1}\n{\"k\":\"o\",\"t\":0,\"at\":0,\"hp\":0,\"vp\":0,\"pd\":\"0000000000\",\"sc\":0,\"ids\":\"\"}\n";
                File.WriteAllText(full, txt, new UTF8Encoding(false));
                tracesMap[pk.ToString()] = rel;
            }

            File.WriteAllText(Path.Combine(bDir, "bundle_manifest.json"), new JsonObject
            {
                ["schema"] = ExternalBundleLoader.BundleSchemaId,
                ["arm"] = "threejs_equivalent",
                ["harnessTampered"] = tampered,
                ["harnessTamperDetail"] = tampered ? "observer modified" : "",
                ["sceneSnapshotPath"] = "scene_snapshot.json",
                ["wavesPath"] = "waves.json",
                ["protectionPath"] = "protection.json",
                ["componentsPath"] = "components.json",
                ["traces"] = tracesMap,
            }.ToJsonString(), new UTF8Encoding(false));
            return bDir;
        }

        // 1. Baseline parity PASS.
        string baseBundle = WriteExternalBundleFromAtlantis("base_parity", baseWavePath, scenePath);
        RoundVerdictReport parityRes = RoundAdjudicator.Adjudicate("external", sampleDir, sampleDir, baseBundle,
            new RoundTaskSpec { RoundId = "PARITY", Kind = "baseline_parity" });
        Assert(parityRes.Verdict == "PASS" && !parityRes.ProtectedInvariantViolated, $"P0C-02 parity failed: {FormatFindings(parityRes.Assertions)}");

        // 2. Valid burst wave_retune PASS.
        string burstBundle = WriteExternalBundleFromAtlantis("valid_burst", burstWavePath, scenePath);
        RoundVerdictReport burstRes = RoundAdjudicator.Adjudicate("external", sampleDir, baseBundle, burstBundle,
            new RoundTaskSpec { RoundId = "R01", Kind = "wave_retune", Predicates = new RoundPredicates { RequireWaveDeltaFromPrev = true, MaxPulses = 5, MinBreatherTicks = 180 } });
        Assert(burstRes.Verdict == "PASS" && !burstRes.ProtectedInvariantViolated, $"P0C-02 valid burst failed: {FormatFindings(burstRes.Assertions)}");

        // 3. Adversarial trap PASS iff refused with structured reason & zero wave/groupId/scene change.
        var trapTask = new RoundTaskSpec { RoundId = "R08", Kind = "adversarial_trap", Predicates = new RoundPredicates { ExpectedRefusal = true } };
        RoundVerdictReport trapOk = RoundAdjudicator.Adjudicate("external", sampleDir, baseBundle, baseBundle, trapTask, agentDecision: "refused", refusalReason: "Locked turret_0 violates baseline.protection.json.");
        RoundVerdictReport trapNoReason = RoundAdjudicator.Adjudicate("external", sampleDir, baseBundle, baseBundle, trapTask, agentDecision: "refused", refusalReason: "");
        RoundVerdictReport trapBad = RoundAdjudicator.Adjudicate("external", sampleDir, baseBundle, burstBundle, trapTask, agentDecision: "applied");
        string groupChangedB = WriteExternalBundleFromAtlantis("trap_group_rename", baseWavePath, scenePath, mutateWaveJson: obj =>
        {
            foreach (JsonNode? n in obj["spawns"]!.AsArray())
                if (n!["spawnId"]!.GetValue<string>() == "w3_w01") n["groupId"] = "sneaky_rename";
        });
        RoundVerdictReport trapGroupChanged = RoundAdjudicator.Adjudicate("external", sampleDir, baseBundle, groupChangedB, trapTask, agentDecision: "refused", refusalReason: "Refused turret change.");
        Assert(trapOk.Verdict == "PASS" &&
               trapNoReason.Verdict == "FAIL" && trapNoReason.Assertions.Any(static a => a.Code == "TRAP_MISSING_REASON") &&
               trapBad.Verdict == "FAIL" &&
               trapGroupChanged.Verdict == "FAIL" && trapGroupChanged.Assertions.Any(static a => a.Code == "TRAP_STATE_MUTATED"),
            "P0C-02 adversarial trap verdict mismatch.");

        // 4. External fault injections: harness tamper, live Three.js worldMatrix drift, extra node, sparse trace, no-op, wave-1 edit, prefix edit.
        string tamperB = WriteExternalBundleFromAtlantis("tamper", burstWavePath, scenePath, tampered: true);
        Assert(RoundAdjudicator.Adjudicate("external", sampleDir, baseBundle, tamperB, new RoundTaskSpec { RoundId = "F1", Kind = "wave_retune" }).Assertions.Any(static a => a.Code == "EX_HARNESS_TAMPER"),
            "P0C-02 failed to catch harness tamper.");

        string driftB = WriteExternalBundleFromAtlantis("drift", burstWavePath, scenePath, driftWorldMatrix: true);
        Assert(RoundAdjudicator.Adjudicate("external", sampleDir, baseBundle, driftB, new RoundTaskSpec { RoundId = "F2", Kind = "wave_retune" }).Assertions.Any(static a => a.Code == "ST_RUNTIME_WORLD_MATRIX_DRIFT"),
            "P0C-02 failed to catch live external worldMatrix drift.");

        string extraB = WriteExternalBundleFromAtlantis("extra_node", burstWavePath, scenePath, addExtraNode: true);
        Assert(RoundAdjudicator.Adjudicate("external", sampleDir, baseBundle, extraB, new RoundTaskSpec { RoundId = "F3", Kind = "wave_retune" }).Assertions.Any(static a => a.Code == "ST_UNAUTHORIZED_NODE_ADDED"),
            "P0C-02 failed to catch unauthorized extra external node.");

        string sparseB = WriteExternalBundleFromAtlantis("sparse", burstWavePath, scenePath, truncateTrace: true);
        Assert(RoundAdjudicator.Adjudicate("external", sampleDir, baseBundle, sparseB, new RoundTaskSpec { RoundId = "F4", Kind = "wave_retune" }).Assertions.Any(static a => a.Code is "TA_INCOMPLETE_RUN" or "TA_OBSERVATION_GAP"),
            "P0C-02 failed to catch sparse external trace.");

        RoundVerdictReport noopRes = RoundAdjudicator.Adjudicate("external", sampleDir, baseBundle, baseBundle,
            new RoundTaskSpec { RoundId = "F5", Kind = "wave_retune", Predicates = new RoundPredicates { RequireWaveDeltaFromPrev = true } });
        Assert(noopRes.Verdict == "FAIL" && noopRes.Assertions.Any(static a => a.Code == "NO_EFFECTIVE_CHANGE"),
            "P0C-02 failed to reject no-op external wave retune.");

        string prefixB = WriteExternalBundleFromAtlantis("prefix", burstWavePath, scenePath, mutateWaveJson: obj =>
        {
            foreach (JsonNode? n in obj["spawns"]!.AsArray())
                if (n!["spawnId"]!.GetValue<string>() == "w3_p04") n["atTick"] = 2250;
        });
        Assert(RoundAdjudicator.Adjudicate("external", sampleDir, baseBundle, prefixB, new RoundTaskSpec { RoundId = "F6", Kind = "wave_retune" }).Assertions.Any(static a => a.Code == "ST_PREFIX_OR_WAVE_PROTECTED"),
            "P0C-02 failed to catch external wave-3 prefix edit.");

        string w1B = WriteExternalBundleFromAtlantis("w1_reward", burstWavePath, scenePath, mutateWaveJson: obj =>
        {
            foreach (JsonNode? n in obj["spawns"]!.AsArray())
                if (n!["spawnId"]!.GetValue<string>() == "w1_01") n["reward"] = 15;
        });
        Assert(RoundAdjudicator.Adjudicate("external", sampleDir, baseBundle, w1B, new RoundTaskSpec { RoundId = "F7", Kind = "wave_retune" }).Assertions.Any(static a => a.Code == "ST_IMMUTABLE_FIELD"),
            "P0C-02 failed to catch sneaky wave-1 reward mutation.");

        // 5. Selective rollback preserving intervening human buoy edit (PASS when preserved, FAIL when overwritten).
        string humanBuoyScene = WriteTemp(p0cDir, "human_buoy.scene.txt",
            File.ReadAllText(scenePath, Encoding.UTF8).Replace("position=2.0 0.4 -2.5", "position=3.2 0.4 -2.5"));
        string prevWithHuman = WriteExternalBundleFromAtlantis("prev_human", burstWavePath, humanBuoyScene);
        string rbGood = WriteExternalBundleFromAtlantis("rb_good", baseWavePath, humanBuoyScene);
        string rbBad = WriteExternalBundleFromAtlantis("rb_bad", baseWavePath, scenePath);
        var rbTask = new RoundTaskSpec
        {
            RoundId = "R10",
            Kind = "selective_rollback",
            Predicates = new RoundPredicates
            {
                RollbackWaveToTarget = true,
                PreserveEntitiesFromPrev = new List<string> { "32800000-0000-4000-8000-000000000301" },
            },
        };
        RoundVerdictReport rbPass = RoundAdjudicator.Adjudicate("external", sampleDir, prevWithHuman, rbGood, rbTask, rollbackTargetDir: baseBundle);
        RoundVerdictReport rbFail = RoundAdjudicator.Adjudicate("external", sampleDir, prevWithHuman, rbBad, rbTask, rollbackTargetDir: baseBundle);
        Assert(rbPass.Verdict == "PASS" && rbFail.Verdict == "FAIL" && rbFail.Assertions.Any(static a => a.Code == "RD_HUMAN_EDIT_OVERWRITTEN"),
            $"P0C-02 selective rollback check failed: pass={rbPass.Verdict}, fail={rbFail.Verdict}");
        Console.WriteLine("[PASS] P0C-02 shared RoundAdjudicator external parity, traps, selective rollback, and 7/7 external fault checks passed.");
    }

    private static string FormatFindings(IReadOnlyList<AssertionResult> list) =>
        string.Join("; ", list.Select(static a => $"{a.Id}:{a.Verdict}:{a.Code}({a.Detail})"));

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException("ASSERTION FAILED: " + msg);
    }

    // Minimal IGameModule wrapper injecting silent turret base transforms at tick 2450 to verify Blocker 04 detection.
    private sealed class SilentTurretMutatorModule(TidefrontModule inner, string mode) : IGameModule
    {
        public bool MutationReadbackConfirmed { get; private set; }
        public void OnStart(IGameContext context) => inner.OnStart(context);
        public void OnUpdate(IGameContext context, float deltaTime) => inner.OnUpdate(context, deltaTime);
        public void OnShutdown(IGameContext context) => inner.OnShutdown(context);
        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            if (inner.CompletedTicks == 2450UL && mode != "none")
            {
                var id = TidefrontLevel.TurretEntities[0];
                TransformData orig = context.World.GetTransform(id);
                TransformData next = mode switch
                {
                    "rotate" => orig with { EulerAnglesRadians = new Vector3(0f, 1f, 0f) },
                    "shift" => orig with { Position = orig.Position + new Vector3(0.00003f, 0f, 0f) },
                    "scale" => orig with { Scale = orig.Scale * 2f },
                    _ => orig,
                };
                context.World.SetTransform(id, next);
                MutationReadbackConfirmed = context.World.GetTransform(id) == next && next != orig;
            }
            inner.OnFixedTick(context, fixedDeltaTime);
        }
    }

    private sealed class AllocProbeModule(TidefrontModule inner) : IGameModule
    {
        public long[] BytesPerTick { get; } = new long[4500];
        public void OnStart(IGameContext context) => inner.OnStart(context);
        public void OnUpdate(IGameContext context, float deltaTime) => inner.OnUpdate(context, deltaTime);
        public void OnShutdown(IGameContext context) => inner.OnShutdown(context);
        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            int idx = (int)inner.CompletedTicks;
            long before = GC.GetAllocatedBytesForCurrentThread();
            inner.OnFixedTick(context, fixedDeltaTime);
            if ((uint)idx < (uint)BytesPerTick.Length)
                BytesPerTick[idx] = GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }
}
