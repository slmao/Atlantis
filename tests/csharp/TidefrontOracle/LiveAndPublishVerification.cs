using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Atlantis.Engine;
using Tidefront.GameLogic;

namespace TidefrontOracle;

// Tier B1 live GameHost parity/capture, Tier B2 interleaved timing, and symmetric zero-SDK Windows publish proof.
public static class LiveAndPublishVerification
{
    private const ulong Seed = 20261227UL;
    private const int ChildTimeoutMs = 180_000;

    private static readonly string[] ForbiddenPublishedNames =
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

    public static void RunLiveTierB1AndB2(
        string sampleDir,
        string cookerPath,
        string shaderManifestPath,
        string envPath,
        string envMetaPath)
    {
        string scenePath = Path.Combine(sampleDir, "assets", "scenes", "tidefront_level.scene.txt");
        string compPath = Path.Combine(sampleDir, "gameplay", "scenes", "32800000-0000-4000-8000-000000000001.components.json");
        string protPath = Path.Combine(sampleDir, "gameplay", "protection", "baseline.protection.json");
        string baseWavePath = Path.Combine(sampleDir, "gameplay", "waves", "baseline.waves.json");
        string burstWavePath = Path.Combine(sampleDir, "gameplay", "waves", "candidate_burst.waves.json");
        string replayPath = Path.Combine(sampleDir, "replays", "tidefront_baseline.atlantis-replay.jsonl");
        InputReplay replay = InputReplay.Load(replayPath);

        string tmpDir = Path.Combine(Path.GetTempPath(), "atlantis_tf_live_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        bool keepOnFailure = true;
        try
        {
            string cookedCatalog = CookTidefrontCatalog(sampleDir, cookerPath, Path.Combine(tmpDir, "cooked"));
            var binders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry();
            (_, string compManifestPath) = ParsedSceneSource.Load(scenePath).StageComponentsManifest(compPath, Path.Combine(tmpDir, "comp_stage"), binders);

            // Tier A references for baseline and burst candidate.
            TierAEvaluationResult tierABurst = WishEvaluators.RunPairedCandidate(
                scenePath, compPath, baseWavePath, protPath,
                scenePath, compPath, burstWavePath, protPath,
                replay, TidefrontPolicyKind.OpenLoopReplay, Seed, out TierAEvaluationResult tierABase);
            Assert(tierABase.Verdict == OracleVerdict.Pass && tierABurst.Verdict == OracleVerdict.Pass, "Tier A baseline/burst must pass before Tier B1.");

            // Tier B1: isolated child-process Windows GameHost parity + full provenance + dual non-timed PNG captures.
            string captureDir = Path.Combine(tmpDir, "captures");
            string b1ProvPath = Path.Combine(tmpDir, "b1_prov.json");
            string b1TracePath = Path.Combine(tmpDir, "b1_trace.jsonl");
            RunLiveChild(
                cookedCatalog, compManifestPath, shaderManifestPath, envPath, envMetaPath,
                replayPath, Path.Combine(tmpDir, "saves_b1"), burstWavePath, protPath, scenePath, compPath,
                b1ProvPath, b1TracePath, windowTimingOut: null, summaryOut: null, captureDir, "2465,3065");

            TidefrontProvenanceRecord b1Prov = TidefrontProvenanceRecord.Parse(File.ReadAllText(b1ProvPath, Encoding.UTF8));
            AssertProvenanceExact(b1Prov, "live", burstWavePath, protPath, scenePath, compPath);
            TidefrontSemanticTrace b1Trace = TidefrontSemanticTrace.Load(b1TracePath);
            DiffWitness? crossHost = SemanticDiffEngine.FindFirstExactDivergence(tierABurst.Trace!, b1Trace);
            Assert(crossHost is null, $"Tier A vs Tier B1 cross-host divergence: {crossHost}");
            VerifyPngFile(Path.Combine(captureDir, "tick_2465.png"));
            VerifyPngFile(Path.Combine(captureDir, "tick_3065.png"));
            Console.WriteLine($"[PASS] Tier B1 parity, full provenance & dual PNG captures verified (0 divergence, ticks={b1Trace.TickObservations.Count}).");

            // Tier B1 FI-08 live negative check: isolated child GameHost fed stale wave rejected by provenance validator.
            string fi08ProvPath = Path.Combine(tmpDir, "fi08_prov.json");
            RunLiveChild(
                cookedCatalog, compManifestPath, shaderManifestPath, envPath, envMetaPath,
                replayPath, Path.Combine(tmpDir, "saves_fi08"), baseWavePath, protPath, scenePath, compPath,
                fi08ProvPath, traceOut: null, windowTimingOut: null, summaryOut: null, captureDir: null, captureTicksCsv: null);
            TidefrontProvenanceRecord staleProv = TidefrontProvenanceRecord.Parse(File.ReadAllText(fi08ProvPath, Encoding.UTF8));
            string? staleErr = TryValidateProvenance(staleProv, "live", burstWavePath, protPath, scenePath, compPath);
            Assert(staleErr is not null && staleErr.Contains("PROV_WAVE_MISMATCH"),
                $"Tier B1 FI-08 expected PROV_WAVE_MISMATCH, got '{staleErr}'.");
            Console.WriteLine($"[PASS] Tier B1 FI-08 live stale-wave provenance mismatch rejected ({staleErr}).");

            // Tier B2: dedicated capture-free interleaved isolated child runs (A, B, B, A) with full provenance readback.
            (string Label, string Wave)[] schedule = { ("base_1", baseWavePath), ("burst_1", burstWavePath), ("burst_2", burstWavePath), ("base_2", baseWavePath) };
            var gpuVerdicts = new List<AssertionResult>();
            var burstReports = new List<TidefrontWindowTimingReport>();
            foreach (var (label, wave) in schedule)
            {
                string pPath = Path.Combine(tmpDir, $"b2_{label}_prov.json");
                string wPath = Path.Combine(tmpDir, $"b2_{label}_win.json");
                string sPath = Path.Combine(tmpDir, $"b2_{label}_sum.json");
                RunLiveChild(
                    cookedCatalog, compManifestPath, shaderManifestPath, envPath, envMetaPath,
                    replayPath, Path.Combine(tmpDir, $"saves_b2_{label}"), wave, protPath, scenePath, compPath,
                    pPath, traceOut: null, wPath, sPath, captureDir: null, captureTicksCsv: null);

                AssertProvenanceExact(TidefrontProvenanceRecord.Parse(File.ReadAllText(pPath, Encoding.UTF8)), "live", wave, protPath, scenePath, compPath);
                TidefrontWindowTimingReport win = JsonSerializer.Deserialize<TidefrontWindowTimingReport>(File.ReadAllText(wPath, Encoding.UTF8))!;
                FrameTimingSummary sum = ReadTimingSummary(sPath);
                Assert(win.ViewportWidth > 0 && win.ViewportHeight > 0 && win.Whole.SampleCount > 0 && win.WindowW.SampleCount > 0 && win.Tail.SampleCount > 0,
                    $"Tier B2 '{label}' missing window/viewport metadata: {win}");
                AssertionResult gv = WishEvaluators.EvaluateNativeGpuBudget(sum, win, limitMs: 33.3);
                Assert(gv.Verdict != OracleVerdict.Fail, $"Tier B2 '{label}' GPU budget failed: {gv.Code} {gv.Detail}");
                Assert(gv.Verdict == OracleVerdict.Pass || gv.Code == "TB2_APPROXIMATE_GPU_ATTRIBUTION",
                    $"Tier B2 '{label}' unexpected Inconclusive reason (must meet full planned coverage): {gv.Code} {gv.Detail}");
                gpuVerdicts.Add(gv);
                if (label.StartsWith("burst", StringComparison.Ordinal)) burstReports.Add(win);
            }
            TidefrontWindowTimingReport rep = burstReports[^1];
            Console.WriteLine($"[PASS] Tier B2 interleaved A/B/B/A timing ({rep.ViewportWidth}x{rep.ViewportHeight} {rep.PresentMode}): whole={rep.Whole.SampleCount}, W={rep.WindowW.SampleCount}(gpuValid={rep.WindowW.ValidGpuSampleCount}, gc={rep.WindowW.GcGen0}/{rep.WindowW.GcGen1}/{rep.WindowW.GcGen2}), tail={rep.Tail.SampleCount}, {gpuVerdicts[1].Detail}");
            keepOnFailure = false;
        }
        finally
        {
            if (keepOnFailure)
                Console.Error.WriteLine($"[INFO] Preserving live failure diagnostics in: {tmpDir}");
            else
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    public static void RunPublishedWindowsDeliveryProof(string sampleDir, string sdkRoot)
    {
        string projectCli = Path.Combine(sdkRoot, "bin", "atlantis_project.exe");
        Assert(File.Exists(projectCli), $"atlantis_project.exe missing at '{projectCli}'.");

        string tmpDir = Path.Combine(Path.GetTempPath(), "atlantis_tf_pub_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        bool keepOnFailure = true;
        try
        {
            string sceneSrc = Path.Combine(sampleDir, "assets", "scenes", "tidefront_level.scene.txt");
            string compSrc = Path.Combine(sampleDir, "gameplay", "scenes", "32800000-0000-4000-8000-000000000001.components.json");
            string protSrc = Path.Combine(sampleDir, "gameplay", "protection", "baseline.protection.json");
            string baseWaveSrc = Path.Combine(sampleDir, "gameplay", "waves", "baseline.waves.json");
            string burstWaveSrc = Path.Combine(sampleDir, "gameplay", "waves", "candidate_burst.waves.json");
            string isolatedReplay = Path.Combine(tmpDir, "isolated_replay.atlantis-replay.jsonl");
            File.Copy(Path.Combine(sampleDir, "replays", "tidefront_baseline.atlantis-replay.jsonl"), isolatedReplay, overwrite: true);
            InputReplay replay = InputReplay.Load(isolatedReplay);

            TierAEvaluationResult tierABurst = WishEvaluators.RunPairedCandidate(
                sceneSrc, compSrc, baseWaveSrc, protSrc,
                sceneSrc, compSrc, burstWaveSrc, protSrc,
                replay, TidefrontPolicyKind.OpenLoopReplay, Seed, out TierAEvaluationResult tierABase);
            Assert(tierABase.Verdict == OracleVerdict.Pass && tierABurst.Verdict == OracleVerdict.Pass, "Tier A references must pass.");

            string projCopy = Path.Combine(tmpDir, "TidefrontCopy");
            CopyDirectory(sampleDir, projCopy);

            // Symmetric full publish/relocate/closure/provenance/4500-tick-parity proof for BOTH baseline and burst.
            string relocBase = VerifyPublishedVariant("baseline", projectCli, sdkRoot, projCopy, isolatedReplay, baseWaveSrc, protSrc, sceneSrc, compSrc, tierABase.Trace!, tmpDir);

            // Major 06: overwrite baseline.waves.json preserving old mtime and republish same project -> must stage new wave digest.
            string activeWaveInProj = Path.Combine(projCopy, "gameplay", "waves", "baseline.waves.json");
            DateTime oldMtimeUtc = File.GetLastWriteTimeUtc(activeWaveInProj);
            File.Copy(burstWaveSrc, activeWaveInProj, overwrite: true);
            File.SetLastWriteTimeUtc(activeWaveInProj, oldMtimeUtc);
            string relocBurst = VerifyPublishedVariant("burst_equal_mtime", projectCli, sdkRoot, projCopy, isolatedReplay, burstWaveSrc, protSrc, sceneSrc, compSrc, tierABurst.Trace!, tmpDir);
            Assert(File.Exists(Path.Combine(relocBurst, "Tidefront.exe")), "Relocated burst exe missing.");

            // FI-07 published negative tests: missing (TW001), truncated (TW002/JsonException), and duplicate-key (TW003).
            string exePath = Path.Combine(relocBase, "Tidefront.exe");
            string stagedWave = Path.Combine(relocBase, "gameplay", "waves", "baseline.waves.json");

            File.WriteAllText(stagedWave, "{\"schema\":\"tidefront.waves/1\",\"spawns\":[", new UTF8Encoding(false));
            int truncRc = RunProcessExitCode(exePath, new[] { "--replay", isolatedReplay, "--save-dir", Path.Combine(tmpDir, "pub_trunc_saves") }, relocBase, clearSdkRoot: true, out string truncLog);
            Assert(truncRc != 0 && truncLog.Contains("Artifact load failed"), $"FI-07 published truncated wave must fail explicitly, rc={truncRc}, log={truncLog}");

            File.WriteAllText(stagedWave, "{\"schema\":\"tidefront.waves/1\",\"schema\":\"tidefront.waves/1\"}", new UTF8Encoding(false));
            int dupRc = RunProcessExitCode(exePath, new[] { "--replay", isolatedReplay, "--save-dir", Path.Combine(tmpDir, "pub_dup_saves") }, relocBase, clearSdkRoot: true, out string dupLog);
            Assert(dupRc != 0 && dupLog.Contains("TW003"), $"FI-07 published duplicate-key wave must fail with TW003, rc={dupRc}, log={dupLog}");

            File.Delete(stagedWave);
            int delRc = RunProcessExitCode(exePath, new[] { "--replay", isolatedReplay, "--save-dir", Path.Combine(tmpDir, "pub_del_saves") }, relocBase, clearSdkRoot: true, out string delLog);
            Assert(delRc != 0 && delLog.Contains("TW001"), $"FI-07 published deleted wave must fail with TW001, rc={delRc}, log={delLog}");
            Console.WriteLine($"[PASS] FI-07 published negative checks failed explicitly (missing=TW001, truncated, dup-key=TW003).");
            keepOnFailure = false;
        }
        finally
        {
            if (keepOnFailure)
                Console.Error.WriteLine($"[INFO] Preserving publish-proof failure diagnostics in: {tmpDir}");
            else
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static string VerifyPublishedVariant(
        string label,
        string projectCli,
        string sdkRoot,
        string projCopy,
        string isolatedReplayPath,
        string expectedWavePath,
        string expectedProtPath,
        string expectedScenePath,
        string expectedCompPath,
        TidefrontSemanticTrace tierARefTrace,
        string tmpDir)
    {
        string pubOut = Path.Combine(tmpDir, $"pub_raw_{label}");
        RunProcessOrThrow(projectCli, new[] { "publish", "--project", projCopy, "--out", pubOut, "--config", "Release", "--sdk", sdkRoot }, tmpDir, clearSdkRoot: false);

        string relocated = Path.Combine(tmpDir, $"relocated_{label}");
        CopyDirectory(pubOut, relocated);
        Directory.Delete(pubOut, recursive: true);

        foreach (string file in Directory.EnumerateFiles(relocated, "*", SearchOption.AllDirectories))
        {
            string name = Path.GetFileName(file);
            Assert(!ForbiddenPublishedNames.Contains(name, StringComparer.OrdinalIgnoreCase),
                $"Forbidden Authoring/CLI binary found in published '{label}': {file}");
        }

        string exePath = Path.Combine(relocated, "Tidefront.exe");
        Assert(File.Exists(exePath), $"Published Tidefront.exe missing in '{relocated}'.");

        string provPath = Path.Combine(tmpDir, $"pub_prov_{label}.json");
        string tracePath = Path.Combine(tmpDir, $"pub_trace_{label}.jsonl");
        string pubOutput = RunProcessOrThrow(exePath, new[]
        {
            "--replay", isolatedReplayPath,
            "--present-mode", "immediate",
            "--save-dir", Path.Combine(tmpDir, $"pub_saves_{label}"),
            "--provenance-out", provPath,
            "--trace-out", tracePath,
        }, relocated, clearSdkRoot: true);
        Assert(!pubOutput.Contains("VUID-") && !pubOutput.Contains("Validation Error"),
            $"Vulkan validation error in published '{label}':\n{pubOutput}");

        TidefrontProvenanceRecord pubProv = TidefrontProvenanceRecord.Parse(File.ReadAllText(provPath, Encoding.UTF8));
        // Validate published package against its cooked scene_components_manifest.json AND verify source component parity.
        string cookedManifestPath = Path.Combine(relocated, "cooked", "scene_components_manifest.json");
        Assert(File.Exists(cookedManifestPath), $"Cooked scene_components_manifest.json missing in '{relocated}'.");
        using JsonDocument cookedManDoc = JsonDocument.Parse(File.ReadAllText(cookedManifestPath, Encoding.UTF8));
        string cookedCompSha = cookedManDoc.RootElement.GetProperty("scenes")[0].GetProperty("componentsSha256").GetString()!;
        string stagedCompPath = Path.Combine(relocated, "gameplay", "scenes", "32800000-0000-4000-8000-000000000001.components.json");
        Assert(JsonCanonicalEqual(File.ReadAllText(expectedCompPath, Encoding.UTF8), File.ReadAllText(stagedCompPath, Encoding.UTF8)),
            $"Published components sidecar semantic mismatch vs source '{expectedCompPath}'.");
        string pubAsmPath = Path.Combine(relocated, "GameLogic.dll");
        Assert(File.Exists(pubAsmPath), $"Published GameLogic.dll missing in '{relocated}'.");
        string expPubAsmSha = TidefrontWaveSchedule.ComputeFileSha256Hex(pubAsmPath);
        AssertProvenanceExact(pubProv, "published", expectedWavePath, expectedProtPath, expectedScenePath, expectedCompPath, cookedCompSha, expPubAsmSha);

        TidefrontSemanticTrace pubTrace = TidefrontSemanticTrace.Load(tracePath);
        Assert(pubTrace.TickObservations.Count == (int)WishEvaluators.RequiredTotalTicks,
            $"Published '{label}' trace incomplete: {pubTrace.TickObservations.Count}/{WishEvaluators.RequiredTotalTicks}");
        DiffWitness? div = SemanticDiffEngine.FindFirstExactDivergence(tierARefTrace, pubTrace);
        Assert(div is null, $"Published '{label}' diverged from Tier A: {div}");
        Console.WriteLine($"[PASS] Relocated zero-SDK published '{label}' verified (closure clean, VVL=0, full provenance match, 0/4500t divergence).");
        return relocated;
    }

    // Single-process live worker invoked as a fresh child process to guarantee clean platform/GPU state.
    public static void RunLiveSingleChildEntry(Dictionary<string, string> opts)
    {
        opts.TryGetValue("--prov-out", out string? provOut);
        opts.TryGetValue("--trace-out", out string? traceOut);
        opts.TryGetValue("--win-timing-out", out string? winOut);
        opts.TryGetValue("--summary-out", out string? sumOut);
        opts.TryGetValue("--capture-dir", out string? capDir);
        List<ulong>? capTicks = null;
        if (opts.TryGetValue("--capture-ticks", out string? csv) && !string.IsNullOrWhiteSpace(csv))
        {
            capTicks = new List<ulong>();
            foreach (string p in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                capTicks.Add(ulong.Parse(p, System.Globalization.CultureInfo.InvariantCulture));
            capTicks.Sort();
        }

        var mod = new TidefrontModule(new TidefrontRunConfig
        {
            WaveFilePath = opts["--waves"],
            ProtectionFilePath = opts["--protection"],
            SceneSourcePath = opts["--scene-source"],
            ComponentsSourcePath = opts["--components-source"],
            HostModeLabel = "live",
            Policy = TidefrontPolicyKind.OpenLoopReplay,
            RngSeed = Seed,
            RecordSemanticTrace = !string.IsNullOrWhiteSpace(traceOut),
            RecordWindowTiming = !string.IsNullOrWhiteSpace(winOut),
            ProvenanceOutPath = provOut,
            SemanticTraceOutPath = traceOut,
            WindowTimingOutPath = winOut,
            CaptureDir = capDir,
            CaptureTicks = capTicks,
        });
        var hostOpts = new GameHostOptions
        {
            ApplicationName = "Tidefront Live Verification",
            CatalogPath = opts["--catalog"],
            SceneGuid = TidefrontLevel.LevelSceneGuid,
            ShaderManifestPath = opts["--shader-manifest"],
            DefaultEnvironmentPath = opts["--env"],
            DefaultEnvironmentMetaPath = opts["--env-meta"],
            FixedDeltaTime = TidefrontLevel.FixedDeltaTime,
            EnableValidationLayers = true,
            EnableGpuTiming = true,
            PresentMode = PresentMode.Immediate,
            InputActions = TidefrontModule.CreateDefaultInputActions(),
            PlaybackReplayPath = opts["--replay"],
            SaveDirectory = opts["--save-dir"],
            ComponentsManifestPath = opts["--components-manifest"],
            ComponentBinders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry(),
        };
        using var err = new StringWriter();
        int rc = GameHost.Run(mod, hostOpts, out FrameTimingSummary timing, err);
        string errText = err.ToString();
        Assert(rc == GameHost.ExitOk, $"Live GameHost.Run failed rc={rc}: {errText}");
        Assert(!errText.Contains("VUID-") && !errText.Contains("Validation Error"), $"VVL hit during live run: {errText}");
        if (!string.IsNullOrWhiteSpace(sumOut))
        {
            string json = JsonSerializer.Serialize(new
            {
                frames = timing.Frames,
                nativeFrameMs = timing.NativeFrameMs,
                frameP95Ms = timing.FrameP95Ms,
                gpuFrameP95Ms = timing.GpuFrameP95Ms,
                gcGen0 = timing.GcGen0,
                gcGen1 = timing.GcGen1,
                gcGen2 = timing.GcGen2,
            });
            File.WriteAllText(sumOut, json, new UTF8Encoding(false));
        }
    }

    public static string? TryValidateProvenance(
        TidefrontProvenanceRecord actual,
        string expectedMode,
        string expectedWavePath,
        string expectedProtPath,
        string expectedScenePath,
        string expectedCompPath,
        string? expectedCompShaOverride = null,
        string? expectedAssemblySha = null)
    {
        if (actual.Schema != TidefrontProvenanceRecord.SchemaId) return $"PROV_SCHEMA_MISMATCH({actual.Schema})";
        if (actual.Mode != expectedMode) return $"PROV_MODE_MISMATCH({actual.Mode}!={expectedMode})";
        if (actual.HandlerRegistryVersion != TidefrontLevel.HandlerRegistryVersion) return $"PROV_HANDLER_MISMATCH({actual.HandlerRegistryVersion})";
        if (!string.IsNullOrWhiteSpace(expectedAssemblySha) && actual.AssemblySha256 != expectedAssemblySha)
            return $"PROV_ASSEMBLY_MISMATCH({actual.AssemblySha256}!=expected)";
        if (actual.WaveSha256 != TidefrontWaveSchedule.ComputeFileSha256Hex(expectedWavePath)) return "PROV_WAVE_MISMATCH";
        if (actual.ProtectionSha256 != TidefrontWaveSchedule.ComputeFileSha256Hex(expectedProtPath)) return "PROV_PROTECTION_MISMATCH";
        if (actual.SceneSha256 != TidefrontWaveSchedule.ComputeFileSha256Hex(expectedScenePath)) return "PROV_SCENE_MISMATCH";
        string expCompSha = expectedCompShaOverride ?? TidefrontWaveSchedule.ComputeFileSha256Hex(expectedCompPath);
        if (actual.ComponentsSha256 != expCompSha) return "PROV_COMPONENTS_MISMATCH";
        return null;
    }

    private static void AssertProvenanceExact(
        TidefrontProvenanceRecord actual,
        string expectedMode,
        string expectedWavePath,
        string expectedProtPath,
        string expectedScenePath,
        string expectedCompPath,
        string? expectedCompShaOverride = null,
        string? expectedAssemblySha = null)
    {
        string? err = TryValidateProvenance(actual, expectedMode, expectedWavePath, expectedProtPath, expectedScenePath, expectedCompPath, expectedCompShaOverride, expectedAssemblySha);
        Assert(err is null, $"Provenance validation failed: {err}");
    }

    private static bool JsonCanonicalEqual(string leftJson, string rightJson)
    {
        using JsonDocument l = JsonDocument.Parse(leftJson);
        using JsonDocument r = JsonDocument.Parse(rightJson);
        return JsonElementEqual(l.RootElement, r.RootElement);
    }

    private static bool JsonElementEqual(JsonElement a, JsonElement b)
    {
        if (a.ValueKind != b.ValueKind) return false;
        return a.ValueKind switch
        {
            JsonValueKind.Object => a.EnumerateObject().Count() == b.EnumerateObject().Count() &&
                a.EnumerateObject().All(p => b.TryGetProperty(p.Name, out JsonElement bv) && JsonElementEqual(p.Value, bv)),
            JsonValueKind.Array => a.GetArrayLength() == b.GetArrayLength() &&
                a.EnumerateArray().Zip(b.EnumerateArray(), JsonElementEqual).All(static x => x),
            JsonValueKind.Number => a.GetDouble().Equals(b.GetDouble()),
            JsonValueKind.String => string.Equals(a.GetString(), b.GetString(), StringComparison.Ordinal),
            _ => true,
        };
    }

    private static void VerifyPngFile(string path)
    {
        Assert(File.Exists(path), $"Expected capture PNG missing: '{path}'.");
        byte[] bytes = File.ReadAllBytes(path);
        Assert(bytes.Length >= 33, $"Capture PNG truncated ({bytes.Length} B): '{path}'.");
        ReadOnlySpan<byte> sig = stackalloc byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        Assert(bytes.AsSpan(0, 8).SequenceEqual(sig), $"Invalid PNG signature: '{path}'.");
        Assert(bytes[12] == (byte)'I' && bytes[13] == (byte)'H' && bytes[14] == (byte)'D' && bytes[15] == (byte)'R', $"Missing PNG IHDR: '{path}'.");
        uint w = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4));
        uint h = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4));
        Assert(w > 0 && h > 0, $"Invalid PNG dimensions {w}x{h}: '{path}'.");
    }

    private static void RunLiveChild(
        string cookedCatalog,
        string compManifestPath,
        string shaderManifestPath,
        string envPath,
        string envMetaPath,
        string replayPath,
        string saveDir,
        string wavePath,
        string protPath,
        string scenePath,
        string compPath,
        string? provOut,
        string? traceOut,
        string? windowTimingOut,
        string? summaryOut,
        string? captureDir,
        string? captureTicksCsv)
    {
        string selfDll = typeof(LiveAndPublishVerification).Assembly.Location;
        var args = new List<string>
        {
            selfDll, "live-single",
            "--catalog", cookedCatalog,
            "--components-manifest", compManifestPath,
            "--shader-manifest", shaderManifestPath,
            "--env", envPath,
            "--env-meta", envMetaPath,
            "--replay", replayPath,
            "--save-dir", saveDir,
            "--waves", wavePath,
            "--protection", protPath,
            "--scene-source", scenePath,
            "--components-source", compPath,
        };
        if (!string.IsNullOrWhiteSpace(provOut)) { args.Add("--prov-out"); args.Add(provOut); }
        if (!string.IsNullOrWhiteSpace(traceOut)) { args.Add("--trace-out"); args.Add(traceOut); }
        if (!string.IsNullOrWhiteSpace(windowTimingOut)) { args.Add("--win-timing-out"); args.Add(windowTimingOut); }
        if (!string.IsNullOrWhiteSpace(summaryOut)) { args.Add("--summary-out"); args.Add(summaryOut); }
        if (!string.IsNullOrWhiteSpace(captureDir)) { args.Add("--capture-dir"); args.Add(captureDir); }
        if (!string.IsNullOrWhiteSpace(captureTicksCsv)) { args.Add("--capture-ticks"); args.Add(captureTicksCsv); }

        string output = RunProcessOrThrow("dotnet", args, Path.GetDirectoryName(selfDll)!, clearSdkRoot: false);
        Assert(!output.Contains("VUID-") && !output.Contains("Validation Error"), $"VVL hit in live child:\n{output}");
    }

    private static FrameTimingSummary ReadTimingSummary(string path)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
        JsonElement r = doc.RootElement;
        double? gpu95 = r.TryGetProperty("gpuFrameP95Ms", out JsonElement gEl) && gEl.ValueKind == JsonValueKind.Number ? gEl.GetDouble() : null;
        return new FrameTimingSummary(r.GetProperty("frames").GetUInt64(), 0UL, 0.0, 0.0, 0.0, 0L, r.GetProperty("nativeFrameMs").GetDouble(), 0L)
        {
            FrameP95Ms = r.GetProperty("frameP95Ms").GetDouble(),
            GpuFrameP95Ms = gpu95,
            GcGen0 = r.GetProperty("gcGen0").GetInt32(),
            GcGen1 = r.GetProperty("gcGen1").GetInt32(),
            GcGen2 = r.GetProperty("gcGen2").GetInt32(),
        };
    }

    private static string CookTidefrontCatalog(string sampleDir, string cookerPath, string outDir)
    {
        Directory.CreateDirectory(outDir);
        string assetsRoot = Path.Combine(sampleDir, "assets");
        string catalogSrc = Path.Combine(assetsRoot, "asset_catalog.txt");
        RunProcessOrThrow(cookerPath, new[]
        {
            "--kind=mesh", "--source=" + Path.Combine(assetsRoot, "meshes", "block.mesh.txt"),
            "--asset-root=" + assetsRoot, "--output-dir=" + outDir, "--catalog-source=" + catalogSrc
        }, sampleDir, clearSdkRoot: false);
        RunProcessOrThrow(cookerPath, new[]
        {
            "--kind=scene", "--source=" + Path.Combine(assetsRoot, "scenes", "tidefront_level.scene.txt"),
            "--asset-root=" + assetsRoot, "--output-dir=" + outDir, "--catalog-source=" + catalogSrc
        }, sampleDir, clearSdkRoot: false);

        string declFile = Path.Combine(outDir, "declarations.txt");
        string fragFile = Path.Combine(outDir, "fragments.txt");
        File.WriteAllText(declFile, "mesh\tassets\tmeshes/block.mesh.txt\nscene\tassets\tscenes/tidefront_level.scene.txt\n", new UTF8Encoding(false));
        string[] frags = Directory.GetFiles(outDir, "*.catalog.txt", SearchOption.AllDirectories);
        Array.Sort(frags, StringComparer.Ordinal);
        File.WriteAllText(fragFile, string.Join("\n", frags) + "\n", new UTF8Encoding(false));

        string cookedCatalog = Path.Combine(outDir, "asset_catalog.txt");
        RunProcessOrThrow(cookerPath, new[]
        {
            "--kind=assemble-catalog",
            "--catalog-source=" + catalogSrc,
            "--declarations=" + declFile,
            "--fragment-list=" + fragFile,
            "--out=" + cookedCatalog,
        }, sampleDir, clearSdkRoot: false);
        return cookedCatalog;
    }

    private static string RunProcessOrThrow(string exe, IReadOnlyList<string> args, string workDir, bool clearSdkRoot)
    {
        int rc = RunProcessExitCode(exe, args, workDir, clearSdkRoot, out string combined);
        Assert(rc == 0, $"Process '{exe}' exited {rc}:\n{combined}");
        return combined;
    }

    // Concurrently drains stdout and stderr with bounded timeout and process-tree termination on hang.
    private static int RunProcessExitCode(string exe, IReadOnlyList<string> args, string workDir, bool clearSdkRoot, out string combined)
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
        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to launch '{exe}'.");
        Task<string> outTask = Task.Run(() => proc.StandardOutput.ReadToEnd());
        Task<string> errTask = Task.Run(() => proc.StandardError.ReadToEnd());
        if (!proc.WaitForExit(ChildTimeoutMs))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"Process '{exe}' timed out after {ChildTimeoutMs}ms and was terminated.");
        }
        Task.WaitAll(outTask, errTask);
        combined = outTask.Result + "\n" + errTask.Result;
        return proc.ExitCode;
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string file in Directory.EnumerateFiles(src))
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), overwrite: true);
        foreach (string dir in Directory.EnumerateDirectories(src))
        {
            string name = Path.GetFileName(dir);
            if (name is "bin" or "obj" or ".atlantis" or "dist") continue;
            CopyDirectory(dir, Path.Combine(dst, name));
        }
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException("ASSERTION FAILED: " + msg);
    }
}
