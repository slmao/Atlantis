using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Engine;
using Atlantis.Gameplay;
using Tidefront.GameLogic;

namespace TidefrontOracle;

// Tier B1 live GameHost parity/capture, Tier B2 clean interleaved timing, and zero-SDK Windows publish proof.
public static class LiveAndPublishVerification
{
    private const ulong Seed = 20261227UL;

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
        try
        {
            string cookedCatalog = CookTidefrontCatalog(sampleDir, cookerPath, Path.Combine(tmpDir, "cooked"));
            var binders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry();
            (_, string compManifestPath) = ParsedSceneSource.Load(scenePath).StageComponentsManifest(compPath, Path.Combine(tmpDir, "comp_stage"), binders);

            // Tier A references for baseline and burst candidate.
            TierAEvaluationResult tierABase = WishEvaluators.RunHeadlessIsolated(scenePath, compPath, baseWavePath, protPath, replay, TidefrontPolicyKind.OpenLoopReplay, Seed);
            TierAEvaluationResult tierABurst = WishEvaluators.RunHeadlessIsolated(scenePath, compPath, burstWavePath, protPath, replay, TidefrontPolicyKind.OpenLoopReplay, Seed, tierABase.Trace);
            Assert(tierABase.Verdict == OracleVerdict.Pass && tierABurst.Verdict == OracleVerdict.Pass, "Tier A baseline/burst must pass before Tier B1.");

            // Tier B1: isolated child-process Windows GameHost parity + provenance + dedicated non-timed capture.
            string captureDir = Path.Combine(tmpDir, "captures");
            string b1ProvPath = Path.Combine(tmpDir, "b1_prov.json");
            string b1TracePath = Path.Combine(tmpDir, "b1_trace.jsonl");
            RunLiveChild(
                cookedCatalog, compManifestPath, shaderManifestPath, envPath, envMetaPath,
                replayPath, Path.Combine(tmpDir, "saves_b1"), burstWavePath, protPath, scenePath, compPath,
                b1ProvPath, b1TracePath, windowTimingOut: null, summaryOut: null, captureDir, "2465,3065");

            TidefrontProvenanceRecord b1Prov = TidefrontProvenanceRecord.Parse(File.ReadAllText(b1ProvPath, Encoding.UTF8));
            Assert(b1Prov.WaveSha256 == TidefrontWaveSchedule.ComputeFileSha256Hex(burstWavePath),
                "Tier B1 provenance wave SHA mismatch.");
            Assert(b1Prov.ProtectionSha256 == TidefrontWaveSchedule.ComputeFileSha256Hex(protPath),
                "Tier B1 provenance protection SHA mismatch.");
            TidefrontSemanticTrace b1Trace = TidefrontSemanticTrace.Load(b1TracePath);
            DiffWitness? crossHost = SemanticDiffEngine.FindFirstExactDivergence(tierABurst.Trace!, b1Trace);
            Assert(crossHost is null, $"Tier A vs Tier B1 cross-host divergence: {crossHost}");
            Assert(File.Exists(Path.Combine(captureDir, "tick_2465.png")) && new FileInfo(Path.Combine(captureDir, "tick_2465.png")).Length > 100,
                "Tier B1 dedicated capture tick_2465.png missing or empty.");
            Console.WriteLine($"[PASS] Tier B1 parity & provenance verified (0 cross-host divergence, capture PNG written, ticks={b1Trace.TickObservations.Count}).");

            // Tier B1 FI-08 live negative check: isolated child GameHost deliberately fed stale wave fails provenance match.
            string fi08ProvPath = Path.Combine(tmpDir, "fi08_prov.json");
            RunLiveChild(
                cookedCatalog, compManifestPath, shaderManifestPath, envPath, envMetaPath,
                replayPath, Path.Combine(tmpDir, "saves_fi08"), baseWavePath, protPath, scenePath, compPath,
                fi08ProvPath, traceOut: null, windowTimingOut: null, summaryOut: null, captureDir: null, captureTicksCsv: null);
            TidefrontProvenanceRecord staleProv = TidefrontProvenanceRecord.Parse(File.ReadAllText(fi08ProvPath, Encoding.UTF8));
            Assert(staleProv.WaveSha256 != TidefrontWaveSchedule.ComputeFileSha256Hex(burstWavePath),
                "Tier B1 FI-08 stale wave provenance check failed to detect mismatch.");
            Console.WriteLine("[PASS] Tier B1 FI-08 live stale-wave provenance mismatch detected.");

            // Tier B2: dedicated capture-free interleaved isolated child timing runs (baseline, burst).
            string b2BaseWinPath = Path.Combine(tmpDir, "b2_base_win.json");
            string b2BaseSumPath = Path.Combine(tmpDir, "b2_base_sum.json");
            RunLiveChild(
                cookedCatalog, compManifestPath, shaderManifestPath, envPath, envMetaPath,
                replayPath, Path.Combine(tmpDir, "saves_b2_base"), baseWavePath, protPath, scenePath, compPath,
                provOut: null, traceOut: null, b2BaseWinPath, b2BaseSumPath, captureDir: null, captureTicksCsv: null);

            string b2BurstWinPath = Path.Combine(tmpDir, "b2_burst_win.json");
            string b2BurstSumPath = Path.Combine(tmpDir, "b2_burst_sum.json");
            RunLiveChild(
                cookedCatalog, compManifestPath, shaderManifestPath, envPath, envMetaPath,
                replayPath, Path.Combine(tmpDir, "saves_b2_burst"), burstWavePath, protPath, scenePath, compPath,
                provOut: null, traceOut: null, b2BurstWinPath, b2BurstSumPath, captureDir: null, captureTicksCsv: null);

            TidefrontWindowTimingReport baseWin = JsonSerializer.Deserialize<TidefrontWindowTimingReport>(File.ReadAllText(b2BaseWinPath, Encoding.UTF8))!;
            TidefrontWindowTimingReport burstWin = JsonSerializer.Deserialize<TidefrontWindowTimingReport>(File.ReadAllText(b2BurstWinPath, Encoding.UTF8))!;
            FrameTimingSummary burstSummary = ReadTimingSummary(b2BurstSumPath);
            Assert(baseWin.Whole.SampleCount > 0 && baseWin.WindowW.SampleCount > 0 && baseWin.Tail.SampleCount > 0,
                $"Tier B2 baseline missing window samples: {baseWin}");
            Assert(burstWin.Whole.SampleCount > 0 && burstWin.WindowW.SampleCount > 0 && burstWin.Tail.SampleCount > 0,
                $"Tier B2 burst missing window samples: {burstWin}");
            AssertionResult gpuVerdict = WishEvaluators.EvaluateNativeGpuBudget(burstSummary, burstWin, limitMs: 33.3);
            Assert(gpuVerdict.Verdict is OracleVerdict.Pass or OracleVerdict.Inconclusive,
                $"Tier B2 burst GPU budget failed: {gpuVerdict.Detail}");
            Console.WriteLine($"[PASS] Tier B2 clean interleaved timing: whole={burstWin.Whole.SampleCount}, W={burstWin.WindowW.SampleCount}, tail={burstWin.Tail.SampleCount}, gpuVerdict={gpuVerdict.Verdict} ({gpuVerdict.Detail})");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    public static void RunPublishedWindowsDeliveryProof(string sampleDir, string sdkRoot)
    {
        string projectCli = Path.Combine(sdkRoot, "bin", "atlantis_project.exe");
        Assert(File.Exists(projectCli), $"atlantis_project.exe missing at '{projectCli}'.");

        string tmpDir = Path.Combine(Path.GetTempPath(), "atlantis_tf_pub_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string projCopy = Path.Combine(tmpDir, "TidefrontCopy");
            CopyDirectory(sampleDir, projCopy);

            // Publish baseline and relocate outside repo/SDK, clearing ATLANTIS_SDK_ROOT.
            string pubOut = Path.Combine(tmpDir, "published_baseline");
            RunProcessOrThrow(projectCli, new[] { "publish", "--project", projCopy, "--out", pubOut, "--config", "Release", "--sdk", sdkRoot }, tmpDir, clearSdkRoot: false);

            string relocated = Path.Combine(tmpDir, "relocated_zero_sdk");
            CopyDirectory(pubOut, relocated);
            Directory.Delete(pubOut, recursive: true);

            // Verify zero forbidden Authoring/CLI assemblies in published package closure.
            foreach (string file in Directory.EnumerateFiles(relocated, "*", SearchOption.AllDirectories))
            {
                string name = Path.GetFileName(file);
                Assert(!ForbiddenPublishedNames.Contains(name, StringComparer.OrdinalIgnoreCase),
                    $"Forbidden Authoring/CLI binary found in published package: {file}");
            }

            string replayPath = Path.Combine(sampleDir, "replays", "tidefront_baseline.atlantis-replay.jsonl");
            string exePath = Path.Combine(relocated, "Tidefront.exe");
            Assert(File.Exists(exePath), $"Published Tidefront.exe missing in '{relocated}'.");

            string provPath = Path.Combine(tmpDir, "pub_provenance.json");
            string tracePath = Path.Combine(tmpDir, "pub_trace.jsonl");
            string pubOutput = RunProcessOrThrow(exePath, new[]
            {
                "--replay", replayPath,
                "--present-mode", "immediate",
                "--save-dir", Path.Combine(tmpDir, "pub_saves"),
                "--provenance-out", provPath,
                "--trace-out", tracePath,
            }, relocated, clearSdkRoot: true);
            Assert(!pubOutput.Contains("VUID-") && !pubOutput.Contains("Validation Error"),
                $"Vulkan validation error in published Tidefront run:\n{pubOutput}");

            TidefrontProvenanceRecord pubProv = TidefrontProvenanceRecord.Parse(File.ReadAllText(provPath, Encoding.UTF8));
            string expectedWaveSha = TidefrontWaveSchedule.ComputeFileSha256Hex(Path.Combine(sampleDir, "gameplay", "waves", "baseline.waves.json"));
            Assert(pubProv.Mode == "published" && pubProv.WaveSha256 == expectedWaveSha,
                $"Published provenance mismatch: mode={pubProv.Mode}, waveSha={pubProv.WaveSha256}");

            // Confirm relocated published trace matches Tier A headless trace identically.
            TierAEvaluationResult tierABase = WishEvaluators.RunHeadlessIsolated(
                Path.Combine(sampleDir, "assets", "scenes", "tidefront_level.scene.txt"),
                Path.Combine(sampleDir, "gameplay", "scenes", "32800000-0000-4000-8000-000000000001.components.json"),
                Path.Combine(sampleDir, "gameplay", "waves", "baseline.waves.json"),
                Path.Combine(sampleDir, "gameplay", "protection", "baseline.protection.json"),
                InputReplay.Load(replayPath), TidefrontPolicyKind.OpenLoopReplay, Seed);
            TidefrontSemanticTrace pubTrace = TidefrontSemanticTrace.Load(tracePath);
            DiffWitness? div = SemanticDiffEngine.FindFirstExactDivergence(tierABase.Trace!, pubTrace);
            Assert(div is null, $"Published Windows player diverged from Tier A: {div}");
            Console.WriteLine($"[PASS] Relocated zero-SDK Windows publish verified (VVL=0, provenance match, 0 divergence vs Tier A).");

            // Publish burst candidate by replacing active baseline.waves.json in the copy and verify digest updates.
            string burstSrc = Path.Combine(sampleDir, "gameplay", "waves", "candidate_burst.waves.json");
            File.Copy(burstSrc, Path.Combine(projCopy, "gameplay", "waves", "baseline.waves.json"), overwrite: true);
            string pubBurst = Path.Combine(tmpDir, "relocated_burst");
            RunProcessOrThrow(projectCli, new[] { "publish", "--project", projCopy, "--out", pubBurst, "--config", "Release", "--sdk", sdkRoot }, tmpDir, clearSdkRoot: false);
            string burstProvPath = Path.Combine(tmpDir, "pub_burst_prov.json");
            string burstOut = RunProcessOrThrow(Path.Combine(pubBurst, "Tidefront.exe"), new[]
            {
                "--replay", replayPath, "--present-mode", "immediate", "--save-dir", Path.Combine(tmpDir, "pub_burst_saves"), "--provenance-out", burstProvPath
            }, pubBurst, clearSdkRoot: true);
            Assert(!burstOut.Contains("VUID-") && !burstOut.Contains("Validation Error"), $"VVL hit on published burst:\n{burstOut}");
            TidefrontProvenanceRecord burstProv = TidefrontProvenanceRecord.Parse(File.ReadAllText(burstProvPath, Encoding.UTF8));
            Assert(burstProv.WaveSha256 == TidefrontWaveSchedule.ComputeFileSha256Hex(burstSrc),
                "Published burst candidate did not stage updated wave digest.");
            Console.WriteLine("[PASS] Relocated zero-SDK burst candidate publish updated provenance digest cleanly.");

            // FI-07 live packaged negative test: delete wave file in relocated package -> explicit non-zero failure.
            string stagedWave = Path.Combine(relocated, "gameplay", "waves", "baseline.waves.json");
            File.Delete(stagedWave);
            int delExit = RunProcessExitCode(exePath, new[] { "--replay", replayPath, "--save-dir", Path.Combine(tmpDir, "pub_del_saves") }, relocated, clearSdkRoot: true, out string delLog);
            Assert(delExit != 0 && delLog.Contains("TW001"),
                $"FI-07 deleted wave file in published package must fail explicitly with TW001, got exit={delExit}, log={delLog}");
            Console.WriteLine($"[PASS] FI-07 published deleted-wave negative test failed explicitly (exit={delExit}).");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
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
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        combined = stdout + "\n" + stderr;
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
