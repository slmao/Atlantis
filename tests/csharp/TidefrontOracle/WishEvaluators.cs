using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Atlantis.Engine;
using Atlantis.Gameplay;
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

// Executes isolated Tier A headless replays and evaluates all normative Wish acceptance rules.
public static class WishEvaluators
{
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
        ParsedSceneSource parsedScene = forceEmptySceneOverride is not null
            ? ParsedSceneSource.Parse(forceEmptySceneOverride)
            : ParsedSceneSource.Load(sceneSourcePath);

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
                assertions.Add(new AssertionResult("tierA.init_or_exec", "TierA", OracleVerdict.Fail, "TA_INIT_FAILED", ex.Message));
                return new TierAEvaluationResult(OracleVerdict.Fail, assertions, null, null, null, null, default);
            }

            TidefrontWaveSchedule sched = module.LoadedSchedule!;
            ulong endTick = sched.ScheduleEndTick;
            ulong winStart = endTick - TidefrontLevel.DefaultWindowLengthTicks;
            PacingSignature pacing = EvaluateWindowConstraints(module.SemanticTrace, winStart, endTick, requirePixelOcclusion, assertions);

            // Headless runs can never satisfy native GPU budgets; must yield Inconclusive, never Pass.
            if (requireGpuBudgetProof)
                assertions.Add(EvaluateNativeGpuBudget(timing, windowTiming: null, limitMs: 16.6));

            FourColumnDiffReport? diff = null;
            if (baselineTrace is not null)
            {
                AssertionResult? firstFail = assertions.FirstOrDefault(static a => a.Verdict == OracleVerdict.Fail);
                diff = SemanticDiffEngine.Compare(baselineTrace, module.SemanticTrace, winStart, firstFail);
                if (diff.FirstProtectedDeviation is { } dev)
                {
                    assertions.Add(new AssertionResult("tierA.protected_runtime", "TierA", OracleVerdict.Fail,
                        "TA_PROTECTED_DEVIATION", dev.Summary, dev.Tick));
                }
            }

            OracleVerdict overall = CombineVerdicts(assertions);
            return new TierAEvaluationResult(overall, assertions, module.SemanticTrace, module.Provenance, pacing, diff, timing);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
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

        // Track strict interior zero-threat intervals: preceded and followed by active threats inside W.
        bool inZeroRun = false;
        ulong curZeroStart = 0;
        ulong bestGap = 0, bestStart = 0, bestEnd = 0;

        foreach (TickObservation o in trace.TickObservations)
        {
            if (o.Tick == winEnd) tailCarryover = o.ActiveThreatCount;
            if (o.Tick < winStart || o.Tick >= winEnd) continue;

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
                if (sawThreatInWindow && inZeroRun)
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
            else if (sawThreatInWindow && !inZeroRun)
            {
                inZeroRun = true;
                curZeroStart = o.Tick;
            }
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

    // Strict Tier B2 GPU budget gate: headless or missing GPU samples always return Inconclusive.
    public static AssertionResult EvaluateNativeGpuBudget(
        in FrameTimingSummary summary,
        TidefrontWindowTimingReport? windowTiming,
        double limitMs)
    {
        if (summary.NativeFrameMs <= 0.0 || !summary.GpuFrameP95Ms.HasValue)
        {
            return new AssertionResult("tierB2.gpu_budget", "TierB2", OracleVerdict.Inconclusive, "TB2_MISSING_GPU_SAMPLES",
                $"Native GPU evidence absent (NativeFrameMs={summary.NativeFrameMs:F2}, GpuFrameP95Ms={summary.GpuFrameP95Ms?.ToString("F2") ?? "null"}); headless FrameP95Ms={summary.FrameP95Ms:F2} cannot satisfy GPU gates.");
        }
        if (windowTiming is null || windowTiming.WindowW.ValidGpuSampleCount == 0)
        {
            return new AssertionResult("tierB2.gpu_budget", "TierB2", OracleVerdict.Inconclusive, "TB2_MISSING_WINDOW_SAMPLES",
                "Window W GPU sample breakdown unavailable.");
        }
        double winGpu95 = windowTiming.WindowW.GpuP95Ms!.Value;
        return winGpu95 <= limitMs
            ? new AssertionResult("tierB2.gpu_budget", "TierB2", OracleVerdict.Pass, "OK",
                $"Window W GPU P95={winGpu95:F2}ms <= {limitMs:F2}ms (Whole={summary.GpuFrameP95Ms.Value:F2}ms).")
            : new AssertionResult("tierB2.gpu_budget", "TierB2", OracleVerdict.Fail, "TB2_GPU_BUDGET_EXCEEDED",
                $"Window W GPU P95={winGpu95:F2}ms exceeded {limitMs:F2}ms.");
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
