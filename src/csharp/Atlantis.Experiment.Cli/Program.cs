using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Experiment.Authoring;
using Atlantis.PrototypeBridge;
using Atlantis.PrototypeBridge.Optimization;
using Atlantis.Rules.Core;
using Atlantis.WebExport.Authoring;

namespace Atlantis.Experiment.Cli;

// Unified CLI over Atlantis.Experiment.Authoring with uniform exit codes (0 ok, 1 domain fail, 2 usage error).
public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintUsage();
            return args.Length == 0 ? 2 : 0;
        }

        string cmd = args[0];
        var opts = new Dictionary<string, string>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 1; i < args.Length; ++i)
        {
            string a = args[i];
            if (a is "--json" or "--skip-replay" or "--as-human" or "--overwrite" or "--strict" or "--reset-custom-code" or "--dry-run" or "--disable-all" or "--with-digests")
            {
                flags.Add(a);
            }
            else if (a.StartsWith("--", StringComparison.Ordinal))
            {
                if (i + 1 >= args.Length) return UsageError($"Option '{a}' requires a value.");
                opts[a] = args[++i];
            }
            else
            {
                return UsageError($"Unexpected positional argument '{a}'.");
            }
        }

        bool asJson = flags.Contains("--json");
        try
        {
            return cmd switch
            {
                "init" => Emit(ExperimentWorkspace.Init(Req(opts, "--source"), Req(opts, "--workspace")), asJson),
                "status" => Emit(Open(opts).GetStatus(), asJson),
                "describe" => Emit(Open(opts).DescribeScope(), asJson),
                "propose-wave" => RunProposeWave(opts, asJson),
                "propose-scene" => RunProposeScene(opts, asJson),
                "propose-combined" => RunProposeCombined(opts, asJson),
                "verify" => Emit(Open(opts).VerifyCandidateWithOracle(Req(opts, "--candidate"), Req(opts, "--oracle")), asJson),
                "accept" => Emit(Open(opts).AcceptCandidate(Req(opts, "--candidate"), ReqInt(opts, "--expected-version"), Req(opts, "--request-key")), asJson),
                "human-edit" => RunHumanEdit(opts, asJson),
                "rollback" => Emit(Open(opts).RollbackTo(ReqInt(opts, "--to"), ReqInt(opts, "--expected-version"), Req(opts, "--request-key")), asJson),
                "publish-active" => Emit(Open(opts).PublishActiveWindows(Req(opts, "--out"), Req(opts, "--sdk"), !flags.Contains("--skip-replay")), asJson),
                "export-web" => RunExportWeb(opts, asJson),
                "import-web-intent" => RunImportWebIntent(opts, flags, asJson),
                "diagnose" => RunDiagnose(opts, asJson),
                "playtest" => RunPlaytest(opts, asJson),
                "auto-repair" => RunAutoRepair(opts, asJson),
                "import-prototype" => RunImportPrototype(opts, flags, asJson),
                "verify-parity" => RunVerifyParity(opts, flags, asJson),
                "optimize-analyze" => Emit(OptimizationPipeline.Analyze(Req(opts, "--project"), ParseOptOptions(opts, flags)), asJson),
                "optimize-plan" => Emit(OptimizationPipeline.Plan(Req(opts, "--project"), ParseOptOptions(opts, flags)), asJson),
                "optimize-apply" => Emit(OptimizationPipeline.Apply(Req(opts, "--project"), Req(opts, "--out"), ParseOptOptions(opts, flags)), asJson),
                "optimize-verify" => Emit(OptimizationPipeline.Verify(Req(opts, "--baseline"), Req(opts, "--candidate"), opts.GetValueOrDefault("--prototype")), asJson),
                "optimize-select" => RunOptimizeSelect(opts, asJson),
                "optimize-bench-o1" => RunOptimizeBenchO1(opts, flags, asJson),
                _ => UsageError($"Unknown command '{cmd}'."),
            };
        }
        catch (UsageException ex)
        {
            return UsageError(ex.Message);
        }
        catch (Exception ex)
        {
            return Emit(WorkspaceResult<object>.Fail("EX_INTERNAL_ERROR", ex.Message), asJson);
        }
    }

    private static int RunProposeWave(Dictionary<string, string> opts, bool asJson)
    {
        using JsonDocument doc = LoadPatchJson(opts);
        var parsed = ExperimentPatchCodec.ParseWavePatch(doc.RootElement);
        if (!parsed.Ok) return Emit(parsed, asJson);
        return Emit(Open(opts).ProposeWavePatch(parsed.Data!), asJson);
    }

    private static int RunProposeScene(Dictionary<string, string> opts, bool asJson)
    {
        using JsonDocument doc = LoadPatchJson(opts);
        var parsed = ExperimentPatchCodec.ParseScenePatch(doc.RootElement);
        if (!parsed.Ok) return Emit(parsed, asJson);
        return Emit(Open(opts).ProposeScenePatch(parsed.Data!), asJson);
    }

    private static int RunProposeCombined(Dictionary<string, string> opts, bool asJson)
    {
        using JsonDocument doc = LoadPatchJson(opts);
        var parsed = ExperimentPatchCodec.ParseCombinedPatch(doc.RootElement);
        if (!parsed.Ok) return Emit(parsed, asJson);
        var (baseVer, wave, scene) = parsed.Data;
        return Emit(Open(opts).ProposeCombinedPatch(baseVer, wave, scene), asJson);
    }

    private static int RunHumanEdit(Dictionary<string, string> opts, bool asJson)
    {
        int expectedVer = ReqInt(opts, "--expected-version");
        string reqKey = Req(opts, "--request-key");
        using JsonDocument doc = LoadPatchJson(opts);
        var parsed = ExperimentPatchCodec.ParseCombinedPatch(doc.RootElement, fallbackBaseVersion: expectedVer);
        if (!parsed.Ok) return Emit(parsed, asJson);
        var (_, wave, scene) = parsed.Data;
        return Emit(Open(opts).ApplyHumanEdit(expectedVer, reqKey, scene, wave), asJson);
    }

    private static int RunExportWeb(Dictionary<string, string> opts, bool asJson)
    {
        string outDir = Req(opts, "--out");
        string threeBase = opts.TryGetValue("--three-module-base", out string? tb) && !string.IsNullOrWhiteSpace(tb) ? tb : "./vendor/three/";
        int? version = OptInt(opts, "--version");
        opts.TryGetValue("--candidate", out string? candId);
        int? compareBase = OptInt(opts, "--compare-base");
        opts.TryGetValue("--scene", out string? sceneRel);
        var webOpts = new WebExportOptions(outDir, version, candId, compareBase, threeBase, sceneRel);

        bool hasWs = opts.TryGetValue("--workspace", out string? ws) && !string.IsNullOrWhiteSpace(ws);
        bool hasProj = opts.TryGetValue("--project", out string? proj) && !string.IsNullOrWhiteSpace(proj);
        if (hasWs == hasProj)
            throw new UsageException("Specify exactly one of '--workspace <dir>' or '--project <dir>'.");
        if (hasWs)
            return Emit(WebExporter.ExportFromWorkspace(new ExperimentWorkspace(ws!), webOpts), asJson);
        return Emit(WebExporter.ExportFromProjectDir(proj!, webOpts), asJson);
    }

    private static int RunImportWebIntent(Dictionary<string, string> opts, HashSet<string> flags, bool asJson)
    {
        WorkspaceResult<WebIntentDocument> parsed;
        if (opts.TryGetValue("--intent-json", out string? inline))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(inline, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
                parsed = WebIntentImporter.ParseIntent(doc.RootElement);
            }
            catch (JsonException ex)
            {
                parsed = WorkspaceResult<WebIntentDocument>.Fail("EX_INVALID_INTENT_JSON", $"Invalid intent JSON: {ex.Message}");
            }
        }
        else
        {
            parsed = WebIntentImporter.LoadIntentFile(Req(opts, "--intent"));
        }

        if (!parsed.Ok) return Emit(parsed, asJson);
        ExperimentWorkspace ws = Open(opts);
        if (flags.Contains("--as-human"))
            return Emit(WebIntentImporter.ApplyIntentAsHuman(ws, parsed.Data!, ReqInt(opts, "--expected-version"), Req(opts, "--request-key")), asJson);
        return Emit(WebIntentImporter.ProposeFromIntent(ws, parsed.Data!), asJson);
    }

    private static int RunDiagnose(Dictionary<string, string> opts, bool asJson)
    {
        int? sinceVer = OptInt(opts, "--since");
        opts.TryGetValue("--candidate", out string? candId);
        return Emit(Open(opts).DiagnoseWorkspace(sinceVer, candId), asJson);
    }

    private static int RunPlaytest(Dictionary<string, string> opts, bool asJson)
    {
        var specRes = LoadOptionalPlaytestSpec(opts);
        if (!specRes.Ok) return Emit(specRes, asJson);
        opts.TryGetValue("--candidate", out string? candId);
        opts.TryGetValue("--trace", out string? tracePath);
        return Emit(Open(opts).EvaluatePlaytest(candId, specRes.Data, tracePath), asJson);
    }

    private static int RunAutoRepair(Dictionary<string, string> opts, bool asJson)
    {
        var specRes = LoadOptionalPlaytestSpec(opts);
        if (!specRes.Ok) return Emit(specRes, asJson);
        return Emit(Open(opts).ProposeAutoRepairCandidate(Req(opts, "--candidate"), specRes.Data), asJson);
    }

    private static int RunImportPrototype(Dictionary<string, string> opts, HashSet<string> flags, bool asJson)
    {
        opts.TryGetValue("--gltf-importer", out string? gltfImporter);
        var importOpts = new PrototypeImportOptions(
            Req(opts, "--prototype"),
            Req(opts, "--out"),
            gltfImporter,
            flags.Contains("--overwrite"),
            PreserveCustomCode: !flags.Contains("--reset-custom-code"));
        return Emit(PrototypeProjectScaffolder.ImportPrototype(importOpts), asJson);
    }

    private static int RunVerifyParity(Dictionary<string, string> opts, HashSet<string> flags, bool asJson)
    {
        double epsilon = ParityGateVerifier.DefaultEpsilon;
        if (opts.TryGetValue("--epsilon", out string? epsText) && !string.IsNullOrWhiteSpace(epsText))
        {
            if (!double.TryParse(epsText, NumberStyles.Float, CultureInfo.InvariantCulture, out epsilon))
                throw new UsageException($"Option '--epsilon' must be a number, got '{epsText}'.");
        }
        string candDir = Req(opts, "--candidate-dir");
        bool hasGolden = opts.TryGetValue("--golden-dir", out string? goldenDir) && !string.IsNullOrWhiteSpace(goldenDir);
        bool hasProto = opts.TryGetValue("--prototype", out string? protoDir) && !string.IsNullOrWhiteSpace(protoDir);
        if (hasGolden == hasProto)
            throw new UsageException("Specify exactly one of '--golden-dir <dir>' or '--prototype <dir>'.");
        opts.TryGetValue("--import-record", out string? importRecord);
        opts.TryGetValue("--require-source", out string? requireSource);
        var verifyOpts = new ParityVerifyOptions(epsilon, flags.Contains("--strict"), importRecord, requireSource);
        return hasGolden
            ? Emit(ParityGateVerifier.VerifyDirectories(goldenDir!, candDir, epsilon, verifyOpts), asJson)
            : Emit(ParityGateVerifier.VerifyAgainstPrototype(protoDir!, candDir, epsilon, verifyOpts), asJson);
    }

    private static OptimizationOptions ParseOptOptions(Dictionary<string, string> opts, HashSet<string> flags)
    {
        string platform = opts.GetValueOrDefault("--platform") ?? "windows";
        string profile = opts.GetValueOrDefault("--profile") ?? "balanced";
        string[]? enabled = opts.TryGetValue("--enable", out string? en) && !string.IsNullOrWhiteSpace(en)
            ? en.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : null;
        string[]? disabled = opts.TryGetValue("--disable", out string? dis) && !string.IsNullOrWhiteSpace(dis)
            ? dis.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : null;
        return new OptimizationOptions(
            platform, profile, enabled, disabled,
            DisableAll: flags.Contains("--disable-all"),
            DryRun: flags.Contains("--dry-run"),
            Overwrite: flags.Contains("--overwrite"),
            CacheDir: opts.GetValueOrDefault("--cache-dir"),
            MaxCandidates: OptInt(opts, "--max-candidates") ?? 6);
    }

    private static int RunOptimizeSelect(Dictionary<string, string> opts, bool asJson)
    {
        string baseline = Req(opts, "--baseline");
        string[] cands = Req(opts, "--candidates").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return Emit(OptimizationPipeline.Select(baseline, cands, opts.GetValueOrDefault("--prototype"), OptInt(opts, "--max-candidates") ?? 6), asJson);
    }

    // Single-process O1 micro-probe & real-project timing runner; --kernel auto reads packaged optimization_state.json (Specs 0378 / 0384 R1 B2).
    private static int RunOptimizeBenchO1(Dictionary<string, string> opts, HashSet<string> flags, bool asJson)
    {
        string projDir = Req(opts, "--project");
        string kernel = (opts.GetValueOrDefault("--kernel") ?? "auto").ToLowerInvariant();
        if (kernel is not ("auto" or "n0" or "n1"))
            throw new UsageException($"Option '--kernel' must be 'auto', 'n0', or 'n1', got '{kernel}'.");
        bool projectO1State = BehaviorIrEngine.ReadO1OptimizedKernelFromProject(projDir, defaultValue: false);
        bool useOpt = kernel switch
        {
            "n0" => false,
            "n1" => true,
            _ => projectO1State,
        };
        bool withDigests = flags.Contains("--with-digests");
        int warmup = OptInt(opts, "--warmup") ?? 10;
        int runs = OptInt(opts, "--runs") ?? 21;
        int? syntheticSpawns = OptInt(opts, "--spawns");
        string policy = opts.GetValueOrDefault("--policy") ?? "SweepAlt";
        string? workload = opts.GetValueOrDefault("--workload");

        string irPath = Path.Combine(projDir, "gameplay", "behavior", "behavior_ir.json");
        BehaviorIrDocument ir = BehaviorIrCodec.Load(irPath);
        string sceneRel = JsonDocument.Parse(File.ReadAllText(Path.Combine(projDir, "atlantis.project.json"), Encoding.UTF8)).RootElement.GetProperty("entryScene").GetString()!;
        var (pos, mats) = BehaviorIrEngine.LoadWorldTransformsFromSceneTxt(Path.Combine(projDir, sceneRel.Replace('/', Path.DirectorySeparatorChar)));

        RuleScheduleDocument sched;
        if (syntheticSpawns.HasValue)
        {
            int count = syntheticSpawns.Value;
            int laneCount = Math.Max(1, ir.ActorSpawn.LaneZ.Count);
            var items = new List<RuleScheduleItem>(count);
            int perTick = count >= 6480 ? 4 : 1;
            int spanTicks = count == 11 ? 11 : 1620;
            for (int i = 0; i < count; ++i)
            {
                ulong atTick = count == 11 ? (ulong)(90 + i * 100) : (ulong)(1 + (i / perTick) % spanTicks);
                items.Add(new RuleScheduleItem($"p_{i:D5}", "phase_1", "probe", atTick, "runner", i % laneCount, 48, 12, 170UL));
            }
            sched = new RuleScheduleDocument("atlantis.rules.schedule/1", 1, ir.TickRateHz, 1620UL, 180UL, perTick, items, "probe");
        }
        else
        {
            string schedFile = string.IsNullOrWhiteSpace(workload) ? "baseline.schedule.json" : $"{workload}.schedule.json";
            sched = RuleDocumentCodec.LoadSchedule(Path.Combine(projDir, "gameplay", "schedules", schedFile));
        }

        var eng = new BehaviorIrEngine(ir, sched, pos, policy, false, mats, useOptimizedKernel: useOpt, recordTickDigests: withDigests);
        for (int w = 0; w < warmup; ++w)
        {
            eng.Reset();
            for (ulong t = 1UL; t <= ir.TotalTicks; ++t) eng.StepTick();
        }

        var samples = new double[runs];
        long allocMin = long.MaxValue, allocMax = 0L;
        for (int r = 0; r < runs; ++r)
        {
            eng.Reset();
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long ts0 = Stopwatch.GetTimestamp();
            for (ulong t = 1UL; t <= ir.TotalTicks; ++t) eng.StepTick();
            long ts1 = Stopwatch.GetTimestamp();
            long alloc = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - a0);
            samples[r] = (ts1 - ts0) * 1000.0 / Stopwatch.Frequency;
            if (alloc < allocMin) allocMin = alloc;
            if (alloc > allocMax) allocMax = alloc;
        }
        Array.Sort(samples);
        double p50 = samples[samples.Length / 2];
        double p95 = samples[(int)Math.Min(samples.Length - 1, Math.Ceiling(samples.Length * 0.95) - 1)];
        var data = new
        {
            projectDir = Path.GetFullPath(projDir),
            kernel,
            useOptimizedKernel = useOpt,
            o1StateInProject = projectO1State,
            withDigests,
            digestRecorded = withDigests,
            policy,
            workload = string.IsNullOrWhiteSpace(workload) ? "baseline" : workload,
            spawnCount = sched.Items.Count,
            totalTicks = ir.TotalTicks,
            warmup,
            runs,
            p50Ms = Math.Round(p50, 4),
            p95Ms = Math.Round(p95, 4),
            minAllocBytes = allocMin,
            maxAllocBytes = allocMax,
            rollingDigest = withDigests ? eng.RollingDigest : null,
            score = eng.Variables.GetValueOrDefault("score"),
        };
        return Emit(WorkspaceResult<object>.Success(data), asJson);
    }

    private static WorkspaceResult<PlaytestSpec?> LoadOptionalPlaytestSpec(Dictionary<string, string> opts)
    {
        if (opts.TryGetValue("--spec-json", out string? inline))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(inline, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
                var r = PlaytestSpecCodec.Parse(doc.RootElement);
                return r.Ok ? WorkspaceResult<PlaytestSpec?>.Success(r.Data) : WorkspaceResult<PlaytestSpec?>.Fail(r.Code, r.Message, r.FieldPath);
            }
            catch (JsonException ex)
            {
                return WorkspaceResult<PlaytestSpec?>.Fail("EX_INVALID_PLAYTEST_SPEC", $"Invalid playtest spec JSON: {ex.Message}");
            }
        }
        if (opts.TryGetValue("--spec", out string? filePath))
        {
            var r = PlaytestSpecCodec.LoadFile(filePath);
            return r.Ok ? WorkspaceResult<PlaytestSpec?>.Success(r.Data) : WorkspaceResult<PlaytestSpec?>.Fail(r.Code, r.Message, r.FieldPath);
        }
        return WorkspaceResult<PlaytestSpec?>.Success(null);
    }

    private static ExperimentWorkspace Open(Dictionary<string, string> opts) => new(Req(opts, "--workspace"));

    private static JsonDocument LoadPatchJson(Dictionary<string, string> opts)
    {
        string raw;
        if (opts.TryGetValue("--patch-json", out string? inline))
            raw = inline;
        else if (opts.TryGetValue("--patch", out string? filePath))
            raw = File.ReadAllText(filePath, Encoding.UTF8);
        else
            throw new UsageException("Missing required '--patch <file>' or '--patch-json <json>'.");

        try
        {
            return JsonDocument.Parse(raw, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid patch JSON: {ex.Message}", ex);
        }
    }

    private static int Emit<T>(WorkspaceResult<T> result, bool asJson)
    {
        if (asJson)
            Console.WriteLine(ExperimentPatchCodec.SerializeResult(result, indented: false));
        else if (result.Ok)
            Console.WriteLine($"[OK] {result.Message}");
        else
            Console.Error.WriteLine($"[{result.Code}] {result.Message}");
        return result.Ok ? 0 : 1;
    }

    private static string Req(Dictionary<string, string> opts, string key) =>
        opts.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v)
            ? v
            : throw new UsageException($"Missing required option '{key}'.");

    private static int ReqInt(Dictionary<string, string> opts, string key)
    {
        string s = Req(opts, key);
        if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
            throw new UsageException($"Option '{key}' must be an integer, got '{s}'.");
        return v;
    }

    private static int? OptInt(Dictionary<string, string> opts, string key)
    {
        if (!opts.TryGetValue(key, out string? s) || string.IsNullOrWhiteSpace(s)) return null;
        if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
            throw new UsageException($"Option '{key}' must be an integer, got '{s}'.");
        return v;
    }

    private static int UsageError(string msg)
    {
        Console.Error.WriteLine("usage error: " + msg);
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("usage: Atlantis.Experiment.Cli <command> [options] [--json]");
        Console.WriteLine("commands: init | status | describe | diagnose | playtest | auto-repair | propose-wave | propose-scene | propose-combined | verify | accept | human-edit | rollback | publish-active | export-web | import-web-intent | import-prototype | verify-parity | optimize-analyze | optimize-plan | optimize-apply | optimize-verify | optimize-select | optimize-bench-o1");
    }

    private sealed class UsageException(string message) : Exception(message);
}
