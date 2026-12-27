using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Atlantis.Engine;
using Tidefront.GameLogic;

namespace TidefrontOracle;

public sealed record PacingSignature(
    int PeakActiveThreat,
    int PeakViewportProjected,
    ulong FirstPeakTick,
    ulong LongestInteriorBreatherTicks,
    ulong BreatherStartTick,
    ulong BreatherEndTick,
    int TailCarryoverAtEndTick,
    int WindowSpawnPulseCount);

public sealed record TierAEvaluationResult(
    OracleVerdict Verdict,
    IReadOnlyList<AssertionResult> Assertions,
    TidefrontSemanticTrace? Trace,
    TidefrontProvenanceRecord? Provenance,
    PacingSignature? Pacing,
    FourColumnDiffReport? Diff,
    FrameTimingSummary HeadlessTiming);

// Executes isolated Tier A headless replays and enforces strict completeness, spawn reconciliation, and Wish rules.
public static class WishEvaluators
{
    public const ulong RequiredTotalTicks = TidefrontLevel.DefaultScheduleEndTick + TidefrontLevel.DefaultTailObservationTicks;
    public const double MinGpuSampleCoverageRatio = 0.90;

    public static TierAEvaluationResult RunHeadlessIsolated(
        string sceneSourcePath,
        string componentsSidecarPath,
        string waveFilePath,
        string protectionFilePath,
        InputReplay replay,
        TidefrontPolicyKind policy,
        ulong rngSeed,
        TidefrontSemanticTrace? baselineTrace = null,
        bool requirePixelOcclusion = false,
        bool requireGpuBudgetProof = false,
        string? forceEmptySceneOverride = null,
        bool omitComponentsManifest = false)
    {
        var assertions = new List<AssertionResult>();
        if (!ValidateReplayPreconditions(replay, policy, assertions))
            return new TierAEvaluationResult(OracleVerdict.Fail, assertions, null, null, null, null, default);

        ParsedSceneSource parsedScene;
        try
        {
            parsedScene = forceEmptySceneOverride is not null
                ? ParsedSceneSource.Parse(forceEmptySceneOverride)
                : ParsedSceneSource.Load(sceneSourcePath);
        }
        catch (Exception ex)
        {
            assertions.Add(new AssertionResult("tierA.scene_parse", "TierA", OracleVerdict.Fail, "TA_SCENE_INVALID", ex.Message));
            return new TierAEvaluationResult(OracleVerdict.Fail, assertions, null, null, null, null, default);
        }

        HeadlessWorldView world = parsedScene.BuildHeadlessWorld();
        string tmpDir = Path.Combine(Path.GetTempPath(), "atlantis_tf_tierA_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            var binders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry();
            SceneComponentsManifest? compManifest = null;
            string? compRoot = null;
            if (!omitComponentsManifest && File.Exists(componentsSidecarPath) && parsedScene.Nodes.Count > 0)
            {
                (compManifest, _) = parsedScene.StageComponentsManifest(componentsSidecarPath, tmpDir, binders);
                compRoot = tmpDir;
            }

            var module = new TidefrontModule(new TidefrontRunConfig
            {
                WaveFilePath = waveFilePath,
                ProtectionFilePath = protectionFilePath,
                SceneSourcePath = sceneSourcePath,
                ComponentsSourcePath = componentsSidecarPath,
                HostModeLabel = "headless",
                Policy = policy,
                RngSeed = rngSeed,
                RecordSemanticTrace = true,
            });

            FrameTimingSummary timing;
            try
            {
                ReplayRunner.RunHeadless(
                    module,
                    world,
                    replay,
                    out timing,
                    actions: TidefrontModule.CreateDefaultInputActions(),
                    scenes: new HeadlessSceneManager(TidefrontLevel.LevelSceneGuid),
                    saves: new MemorySaveStore(),
                    componentsManifest: compManifest,
                    componentsRootDirectory: compRoot,
                    componentBinders: Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry());
            }
            catch (Exception ex)
            {
                string code = ex is InvalidDataException ? "TA_INIT_FAILED" : "TA_EXEC_FAILED";
                assertions.Add(new AssertionResult("tierA.init_or_exec", "TierA", OracleVerdict.Fail, code, ex.Message));
                return new TierAEvaluationResult(OracleVerdict.Fail, assertions, null, null, null, null, default);
            }

            TidefrontWaveSchedule sched = module.LoadedSchedule!;
            ulong endTick = TidefrontLevel.DefaultScheduleEndTick;
            ulong winStart = endTick - TidefrontLevel.DefaultWindowLengthTicks;
            ulong expectedTicks = endTick + TidefrontLevel.DefaultTailObservationTicks;

            if (module.CompletedTicks != expectedTicks)
            {
                assertions.Add(new AssertionResult("tierA.run_length", "TierA", OracleVerdict.Fail, "TA_INCOMPLETE_RUN",
                    $"CompletedTicks={module.CompletedTicks} != required {expectedTicks}."));
            }
            if (module.FirstProtectedRuntimeViolation is not null)
            {
                assertions.Add(new AssertionResult("tierA.protected_runtime_self", "TierA", OracleVerdict.Fail,
                    "TA_PROTECTED_RUNTIME_VIOLATION", module.FirstProtectedRuntimeViolation));
            }

            ReconcileScheduledSpawns(sched, module.SemanticTrace, assertions);
            PacingSignature pacing = EvaluateWindowConstraints(module.SemanticTrace, winStart, endTick, requirePixelOcclusion, assertions);
            if (sched.Spawns.Any(s => s.AtTick >= winStart && s.AtTick < endTick) && pacing.PeakViewportProjected <= 0)
            {
                assertions.Add(new AssertionResult("tierA.viewport_sanity", "TierA", OracleVerdict.Fail, "TA_VIEWPORT_COUNT_ZERO",
                    "Window spawns occurred but peak viewportProjectedCount remained 0."));
            }

            // Headless runs can never satisfy native GPU budgets; must yield Inconclusive, never Pass.
            if (requireGpuBudgetProof)
                assertions.Add(EvaluateNativeGpuBudget(timing, windowTiming: null, limitMs: 16.6));

            FourColumnDiffReport? diff = null;
            if (baselineTrace is not null)
            {
                FourColumnDiffReport preliminary = SemanticDiffEngine.Compare(baselineTrace, module.SemanticTrace, winStart, null, null, endTick);
                if (preliminary.FirstProtectedDeviation is { } dev)
                {
                    assertions.Add(new AssertionResult("tierA.protected_runtime", "TierA", OracleVerdict.Fail,
                        "TA_PROTECTED_DEVIATION", dev.Summary, dev.Tick));
                }
                AssertionResult? firstFail = assertions.FirstOrDefault(static a => a.Verdict == OracleVerdict.Fail);
                diff = preliminary with { FirstAssertionFailure = firstFail };
            }

            OracleVerdict overall = CombineVerdicts(assertions);
            return new TierAEvaluationResult(overall, assertions, module.SemanticTrace, module.Provenance, pacing, diff, timing);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    // Paired candidate evaluation refusing to proceed when baseline failed or produced an incomplete trace.
    public static TierAEvaluationResult RunPairedCandidate(
        string baseScenePath,
        string baseCompPath,
        string baseWavePath,
        string baseProtPath,
        string candScenePath,
        string candCompPath,
        string candWavePath,
        string candProtPath,
        InputReplay replay,
        TidefrontPolicyKind policy,
        ulong rngSeed,
        out TierAEvaluationResult baselineResult)
    {
        baselineResult = RunHeadlessIsolated(baseScenePath, baseCompPath, baseWavePath, baseProtPath, replay, policy, rngSeed);
        if (baselineResult.Verdict != OracleVerdict.Pass || baselineResult.Trace is null ||
            baselineResult.Trace.TickObservations.Count < (int)RequiredTotalTicks)
        {
            var fail = new List<AssertionResult>(baselineResult.Assertions)
            {
                new AssertionResult("tierA.baseline", "TierA", OracleVerdict.Fail, "TA_BASELINE_FAILED",
                    $"Baseline run failed or produced incomplete trace ({baselineResult.Trace?.TickObservations.Count ?? 0}/{RequiredTotalTicks})."),
            };
            return new TierAEvaluationResult(OracleVerdict.Fail, fail, null, null, null, null, default);
        }

        return RunHeadlessIsolated(candScenePath, candCompPath, candWavePath, candProtPath, replay, policy, rngSeed, baselineResult.Trace);
    }

    public static bool ValidateReplayPreconditions(InputReplay replay, TidefrontPolicyKind policy, List<AssertionResult> assertions)
    {
        bool ok = true;
        if (replay.SceneGuid != TidefrontLevel.LevelSceneGuid)
        {
            assertions.Add(new AssertionResult("tierA.replay_scene", "TierA", OracleVerdict.Fail, "TA_REPLAY_SCENE_MISMATCH",
                $"Replay sceneGuid {replay.SceneGuid} != expected {TidefrontLevel.LevelSceneGuid}."));
            ok = false;
        }
        if (MathF.Abs(replay.FixedDeltaTime - TidefrontLevel.FixedDeltaTime) > 1e-6f)
        {
            assertions.Add(new AssertionResult("tierA.replay_dt", "TierA", OracleVerdict.Fail, "TA_REPLAY_DT_MISMATCH",
                $"Replay fixedDeltaTime {replay.FixedDeltaTime:G9} != expected {TidefrontLevel.FixedDeltaTime:G9} (60 Hz)."));
            ok = false;
        }
        if (replay.TickCount < RequiredTotalTicks)
        {
            assertions.Add(new AssertionResult("tierA.replay_length", "TierA", OracleVerdict.Fail, "TA_REPLAY_TOO_SHORT",
                $"Replay tickCount={replay.TickCount} < required E_obs={RequiredTotalTicks}."));
            ok = false;
        }
        if (policy == TidefrontPolicyKind.OpenLoopReplay && replay.Events.Count == 0)
        {
            assertions.Add(new AssertionResult("tierA.replay_inputs", "TierA", OracleVerdict.Fail, "TA_REPLAY_EMPTY_INPUTS",
                "Open-loop baseline replay must contain player input events."));
            ok = false;
        }
        return ok;
    }

    // Reconciles every scheduled spawn entry 1:1 against actual runtime spawn trace events.
    public static void ReconcileScheduledSpawns(
        TidefrontWaveSchedule schedule,
        TidefrontSemanticTrace trace,
        List<AssertionResult> assertions)
    {
        var actual = trace.Entries.Where(static e => e.EventKind == "spawn").ToList();
        if (actual.Count != schedule.Spawns.Count)
        {
            var actualSet = actual.Select(static e => e.LogicalEntityId).ToHashSet(StringComparer.Ordinal);
            string missing = string.Join(",", schedule.Spawns.Where(s => !actualSet.Contains(s.SpawnId)).Select(static s => s.SpawnId));
            assertions.Add(new AssertionResult("tierA.spawn_reconcile", "TierA", OracleVerdict.Fail, "TA_SPAWN_MISMATCH",
                $"Actual spawn count {actual.Count} != scheduled {schedule.Spawns.Count}; missing=[{missing}]."));
            return;
        }
        for (int i = 0; i < schedule.Spawns.Count; ++i)
        {
            TidefrontSpawnEntry exp = schedule.Spawns[i];
            SemanticTraceEntry act = actual[i];
            if (act.LogicalEntityId != exp.SpawnId || act.Tick != exp.AtTick)
            {
                assertions.Add(new AssertionResult("tierA.spawn_reconcile", "TierA", OracleVerdict.Fail, "TA_SPAWN_MISMATCH",
                    $"Spawn[{i}] mismatch: scheduled ({exp.SpawnId}@{exp.AtTick}) vs actual ({act.LogicalEntityId}@{act.Tick}).", exp.AtTick));
                return;
            }
        }
    }

    public static PacingSignature EvaluateWindowConstraints(
        TidefrontSemanticTrace trace,
        ulong winStart,
        ulong winEnd,
        bool requirePixelOcclusion,
        List<AssertionResult> assertions)
    {
        int peakActive = 0, peakViewport = 0, tailCarryover = 0;
        ulong firstPeakTick = winStart;
        ulong? firstConcurrencyFailTick = null;
        string firstConcurrencyIds = string.Empty;
        bool sawThreatInWindow = false;

        // Enforce contiguous per-tick coverage across [winStart, winEnd] before accepting breather/peak metrics.
        ulong expectedTick = winStart;
        bool sawWinStart = false;
        bool sawWinEnd = false;
        bool hasObservationGap = false;
        ulong? firstGapTick = null;

        bool inZeroRun = false;
        ulong curZeroStart = 0;
        ulong bestGap = 0, bestStart = 0, bestEnd = 0;

        foreach (TickObservation o in trace.TickObservations)
        {
            if (o.Tick < winStart || o.Tick > winEnd) continue;

            if (o.Tick != expectedTick)
            {
                if (!hasObservationGap) firstGapTick = expectedTick;
                hasObservationGap = true;
                inZeroRun = false;
            }
            if (o.Tick == winStart) sawWinStart = true;
            if (o.Tick == winEnd)
            {
                sawWinEnd = true;
                tailCarryover = o.ActiveThreatCount;
            }
            expectedTick = o.Tick + 1UL;

            if (o.Tick >= winEnd) continue;

            if (o.ActiveThreatCount > peakActive)
            {
                peakActive = o.ActiveThreatCount;
                firstPeakTick = o.Tick;
            }
            if (o.ViewportProjectedCount > peakViewport) peakViewport = o.ViewportProjectedCount;

            if ((o.ActiveThreatCount > TidefrontLevel.DefaultMaxConcurrent ||
                 o.ViewportProjectedCount > TidefrontLevel.DefaultMaxConcurrent) && firstConcurrencyFailTick is null)
            {
                firstConcurrencyFailTick = o.Tick;
                firstConcurrencyIds = o.ActiveSpawnIdsCsv;
            }

            bool hasThreat = o.ActiveThreatCount > 0 || o.ActiveHostileProjectiles > 0;
            if (hasThreat)
            {
                if (!hasObservationGap && sawThreatInWindow && inZeroRun)
                {
                    ulong len = o.Tick - curZeroStart;
                    if (len > bestGap)
                    {
                        bestGap = len;
                        bestStart = curZeroStart;
                        bestEnd = o.Tick;
                    }
                }
                sawThreatInWindow = true;
                inZeroRun = false;
            }
            else if (!hasObservationGap && sawThreatInWindow && !inZeroRun)
            {
                inZeroRun = true;
                curZeroStart = o.Tick;
            }
        }

        if (!sawWinStart || !sawWinEnd || hasObservationGap)
        {
            bestGap = 0;
            assertions.Add(new AssertionResult("tierA.observation_coverage", "TierA", OracleVerdict.Fail, "TA_OBSERVATION_GAP",
                $"Incomplete or non-contiguous tick observations in [{winStart}, {winEnd}] (firstMissingTick={firstGapTick ?? winStart}, sawStart={sawWinStart}, sawEnd={sawWinEnd}).",
                firstGapTick ?? winStart));
        }

        if (firstConcurrencyFailTick.HasValue)
        {
            assertions.Add(new AssertionResult("wish.max_concurrent", "TierA", OracleVerdict.Fail, "TA_PEAK_EXCEEDED",
                $"Peak concurrent={peakActive} (viewport={peakViewport}) exceeded limit {TidefrontLevel.DefaultMaxConcurrent} at tick {firstConcurrencyFailTick.Value}; ids=[{firstConcurrencyIds}].",
                firstConcurrencyFailTick.Value));
        }
        else
        {
            assertions.Add(new AssertionResult("wish.max_concurrent", "TierA", OracleVerdict.Pass, "OK",
                $"Peak active={peakActive}, unoccluded viewport={peakViewport} <= {TidefrontLevel.DefaultMaxConcurrent}."));
        }

        if (requirePixelOcclusion)
        {
            assertions.Add(new AssertionResult("wish.pixel_occlusion", "TierB1", OracleVerdict.Inconclusive,
                "TB_OCCLUSION_UNSUPPORTED", "Pixel-level occlusion visibility requires a native occlusion query not yet present."));
        }

        if (bestGap < TidefrontLevel.DefaultBreatherMinTicks)
        {
            assertions.Add(new AssertionResult("wish.interior_breather", "TierA", OracleVerdict.Fail, "TA_BREATHER_TOO_SHORT",
                $"Longest interior breather={bestGap} ticks [{bestStart}, {bestEnd}) < required {TidefrontLevel.DefaultBreatherMinTicks} ticks (trailing clear excluded).",
                bestStart));
        }
        else
        {
            assertions.Add(new AssertionResult("wish.interior_breather", "TierA", OracleVerdict.Pass, "OK",
                $"Interior breather={bestGap} ticks [{bestStart}, {bestEnd}) >= {TidefrontLevel.DefaultBreatherMinTicks}."));
        }

        var distinctSpawnTicks = new HashSet<ulong>();
        foreach (SemanticTraceEntry e in trace.Entries)
            if (e.EventKind == "spawn" && e.Tick >= winStart && e.Tick < winEnd) distinctSpawnTicks.Add(e.Tick);

        return new PacingSignature(peakActive, peakViewport, firstPeakTick, bestGap, bestStart, bestEnd, tailCarryover, distinctSpawnTicks.Count);
    }

    // Strict Tier B2 GPU budget gate: enforces planned Window W/Whole coverage, GPU ratio, and exact frame attribution (Major 02).
    public static AssertionResult EvaluateNativeGpuBudget(
        in FrameTimingSummary summary,
        TidefrontWindowTimingReport? windowTiming,
        double limitMs)
    {
        if (!double.IsFinite(limitMs) || limitMs <= 0.0)
            return new AssertionResult("tierB2.gpu_budget", "TierB2", OracleVerdict.Fail, "TB2_INVALID_LIMIT", $"Invalid GPU limit {limitMs}.");
        if (!double.IsFinite(summary.NativeFrameMs) || summary.NativeFrameMs <= 0.0 ||
            !summary.GpuFrameP95Ms.HasValue || !double.IsFinite(summary.GpuFrameP95Ms.Value))
        {
            return new AssertionResult("tierB2.gpu_budget", "TierB2", OracleVerdict.Inconclusive, "TB2_MISSING_GPU_SAMPLES",
                $"Native GPU evidence absent (NativeFrameMs={summary.NativeFrameMs:F2}, GpuFrameP95Ms={summary.GpuFrameP95Ms?.ToString("F2") ?? "null"}); headless FrameP95Ms={summary.FrameP95Ms:F2} cannot satisfy GPU gates.");
        }
        if (windowTiming is null || windowTiming.WindowW.SampleCount <= 0)
        {
            return new AssertionResult("tierB2.gpu_budget", "TierB2", OracleVerdict.Inconclusive, "TB2_MISSING_WINDOW_SAMPLES",
                "Window W timing sample breakdown unavailable.");
        }
        WindowTimingStats w = windowTiming.WindowW;
        if (w.ValidGpuSampleCount < 0 || w.ValidGpuSampleCount > w.SampleCount ||
            windowTiming.Whole.SampleCount < w.SampleCount)
        {
            return new AssertionResult("tierB2.gpu_budget", "TierB2", OracleVerdict.Fail, "TB2_CONTRADICTORY_COUNTS",
                $"Contradictory timing counts: W.valid={w.ValidGpuSampleCount}, W.total={w.SampleCount}, Whole.total={windowTiming.Whole.SampleCount}.");
        }
        int minPlannedWindowSamples = (int)Math.Ceiling(TidefrontLevel.DefaultWindowLengthTicks * MinGpuSampleCoverageRatio);
        int minPlannedWholeSamples = (int)Math.Ceiling(RequiredTotalTicks * MinGpuSampleCoverageRatio);
        if (w.SampleCount < minPlannedWindowSamples || windowTiming.Whole.SampleCount < minPlannedWholeSamples)
        {
            return new AssertionResult("tierB2.gpu_budget", "TierB2", OracleVerdict.Inconclusive, "TB2_INCOMPLETE_WINDOW_COVERAGE",
                $"Planned tick coverage incomplete: W={w.SampleCount}/{TidefrontLevel.DefaultWindowLengthTicks} (min {minPlannedWindowSamples}), Whole={windowTiming.Whole.SampleCount}/{RequiredTotalTicks} (min {minPlannedWholeSamples}).");
        }
        if (w.ValidGpuSampleCount == 0 || !w.GpuP95Ms.HasValue || !double.IsFinite(w.GpuP95Ms.Value))
        {
            return new AssertionResult("tierB2.gpu_budget", "TierB2", OracleVerdict.Inconclusive, "TB2_MISSING_WINDOW_SAMPLES",
                $"Window W GPU P95 unavailable (valid={w.ValidGpuSampleCount}/{w.SampleCount}).");
        }
        double coverage = (double)w.ValidGpuSampleCount / w.SampleCount;
        if (coverage < MinGpuSampleCoverageRatio)
        {
            return new AssertionResult("tierB2.gpu_budget", "TierB2", OracleVerdict.Inconclusive, "TB2_SPARSE_GPU_SAMPLES",
                $"Window W GPU coverage {w.ValidGpuSampleCount}/{w.SampleCount} ({coverage:P1}) < required {MinGpuSampleCoverageRatio:P0}.");
        }
        double winGpu95 = w.GpuP95Ms.Value;
        if (winGpu95 > limitMs)
        {
            return new AssertionResult("tierB2.gpu_budget", "TierB2", OracleVerdict.Fail, "TB2_GPU_BUDGET_EXCEEDED",
                $"Window W GPU P95={winGpu95:F2}ms exceeded {limitMs:F2}ms.");
        }
        if (!windowTiming.GpuFrameAttributionExact)
        {
            return new AssertionResult("tierB2.gpu_budget", "TierB2", OracleVerdict.Inconclusive, "TB2_APPROXIMATE_GPU_ATTRIBUTION",
                $"Approx Window W GPU P95={winGpu95:F2}ms <= {limitMs:F2}ms (coverage={w.ValidGpuSampleCount}/{w.SampleCount}, Whole={summary.GpuFrameP95Ms.Value:F2}ms), but GpuFrameAttributionExact=false prevents hard Pass.");
        }
        return new AssertionResult("tierB2.gpu_budget", "TierB2", OracleVerdict.Pass, "OK",
            $"Window W GPU P95={winGpu95:F2}ms <= {limitMs:F2}ms (coverage={w.ValidGpuSampleCount}/{w.SampleCount}, Whole={summary.GpuFrameP95Ms.Value:F2}ms).");
    }

    public static OracleVerdict CombineVerdicts(IReadOnlyList<AssertionResult> assertions)
    {
        bool anyInconclusive = false;
        foreach (AssertionResult a in assertions)
        {
            if (a.Verdict == OracleVerdict.Fail) return OracleVerdict.Fail;
            if (a.Verdict == OracleVerdict.Inconclusive) anyInconclusive = true;
        }
        return anyInconclusive ? OracleVerdict.Inconclusive : OracleVerdict.Pass;
    }
}
