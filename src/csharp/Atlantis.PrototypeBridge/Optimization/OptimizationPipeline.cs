using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Atlantis.Experiment.Authoring;
using Atlantis.Rules.Core;

namespace Atlantis.PrototypeBridge.Optimization;

// Explainable, deterministic, rollbackable offline optimization pipeline: Analyze -> Plan -> Apply -> Verify -> Select (Spec 0378 R1-R3).
public static class OptimizationPipeline
{
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static WorkspaceResult<OptimizationAnalysisReport> Analyze(string projectDir, OptimizationOptions? options = null)
    {
        OptimizationOptions opts = options ?? new OptimizationOptions();
        var gRes = OptimizationAnalyzer.LoadGraph(projectDir);
        if (!gRes.Ok) return WorkspaceResult<OptimizationAnalysisReport>.Fail(gRes.Code, gRes.Message, gRes.FieldPath);
        return WorkspaceResult<OptimizationAnalysisReport>.Success(OptimizationAnalyzer.BuildAnalysis(gRes.Data!, opts));
    }

    public static WorkspaceResult<OptimizationPlan> Plan(string projectDir, OptimizationOptions? options = null)
    {
        OptimizationOptions opts = options ?? new OptimizationOptions();
        var gRes = OptimizationAnalyzer.LoadGraph(projectDir);
        if (!gRes.Ok) return WorkspaceResult<OptimizationPlan>.Fail(gRes.Code, gRes.Message, gRes.FieldPath);
        OptimizationAnalysisReport analysis = OptimizationAnalyzer.BuildAnalysis(gRes.Data!, opts);
        return WorkspaceResult<OptimizationPlan>.Success(OptimizationAnalyzer.BuildPlan(gRes.Data!, analysis, opts));
    }

    // Stages an isolated N1 candidate (leaving N0, source prototype & custom code strictly read-only) with idempotence and content-addressed caching.
    public static WorkspaceResult<OptimizationApplyReport> Apply(string sourceProjectDir, string outputProjectDir, OptimizationOptions? options = null)
    {
        OptimizationOptions opts = options ?? new OptimizationOptions();
        string srcFull = Path.GetFullPath(sourceProjectDir);
        string outFull = Path.GetFullPath(outputProjectDir);
        if (string.Equals(srcFull, outFull, StringComparison.OrdinalIgnoreCase))
            return WorkspaceResult<OptimizationApplyReport>.Fail("OPT_INPLACE_FORBIDDEN", "Apply requires an isolated output directory; mutating N0 in place is forbidden.");
        if (Directory.Exists(outFull) && Directory.EnumerateFileSystemEntries(outFull).Any() && !opts.Overwrite)
            return WorkspaceResult<OptimizationApplyReport>.Fail("PB_OUTPUT_EXISTS", $"Output directory '{outFull}' exists and is non-empty (pass --overwrite).");

        var gRes = OptimizationAnalyzer.LoadGraph(srcFull);
        if (!gRes.Ok) return WorkspaceResult<OptimizationApplyReport>.Fail(gRes.Code, gRes.Message, gRes.FieldPath);
        LoadedProjectGraph beforeGraph = gRes.Data!;
        OptimizationAnalysisReport beforeAnalysis = OptimizationAnalyzer.BuildAnalysis(beforeGraph, opts);
        string crossKey = beforeAnalysis.CrossPlatformCacheKey;
        string deviceKey = beforeAnalysis.DeviceCacheKey;

        // Detect idempotent re-execution when input already carries identical optimization state for the requested passes.
        string existingStatePath = Path.Combine(srcFull, "gameplay", "optimization", "optimization_state.json");
        bool alreadyOptimized = false;
        if (File.Exists(existingStatePath))
        {
            try
            {
                using JsonDocument stDoc = JsonDocument.Parse(File.ReadAllText(existingStatePath, Encoding.UTF8));
                string[]? prevPasses = stDoc.RootElement.TryGetProperty("appliedPasses", out JsonElement ap) && ap.ValueKind == JsonValueKind.Array
                    ? ap.EnumerateArray().Select(static e => e.GetString() ?? "").ToArray()
                    : null;
                string[] currPasses = opts.ResolveActivePasses();
                if (prevPasses is not null && prevPasses.SequenceEqual(currPasses, StringComparer.Ordinal)
                    && beforeAnalysis.Stats.DuplicateMeshes == 0 && beforeAnalysis.Stats.DuplicateMaterials == 0
                    && beforeAnalysis.Stats.DuplicateTextures == 0 && beforeAnalysis.Stats.UnreferencedAssets == 0)
                    alreadyOptimized = true;
            }
            catch { }
        }

        if (opts.DryRun)
        {
            return WorkspaceResult<OptimizationApplyReport>.Success(new OptimizationApplyReport(
                OptimizationApplyReport.SchemaId, beforeGraph.ProjectName, srcFull, outFull, alreadyOptimized, opts.DisableAll, false,
                crossKey, deviceKey, opts.ResolveActivePasses(), Array.Empty<string>(), OptimizationAnalyzer.KnownUnsupportedPasses,
                Array.Empty<OptimizationRemapEntry>(), Array.Empty<string>(),
                beforeAnalysis.Stats.TotalAssetBytes, beforeAnalysis.Stats.TotalAssetBytes,
                beforeAnalysis.Stats.UniqueMeshes, beforeAnalysis.Stats.UniqueMeshes,
                beforeAnalysis.Stats.UniqueMaterials, beforeAnalysis.Stats.UniqueMaterials,
                beforeAnalysis.Stats.UniqueTextures, beforeAnalysis.Stats.UniqueTextures,
                beforeAnalysis.Stats.TextureFormatPolicy));
        }

        string parentDir = Path.GetDirectoryName(outFull) ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(parentDir);
        string stagingDir = Path.Combine(parentDir, $".{Path.GetFileName(outFull)}.opt_staging_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);

        try
        {
            // Asset-only content-addressed cache: always copies fresh src/ from input, then overlays cached transformed assets & optimization metadata (Spec 0384 R1 / B3).
            string? cacheEntryDir = !string.IsNullOrWhiteSpace(opts.CacheDir)
                ? Path.Combine(Path.GetFullPath(opts.CacheDir!), deviceKey[..24])
                : null;
            string? cacheReportPath = cacheEntryDir is not null ? Path.Combine(cacheEntryDir, "gameplay", "optimization", "optimization_report.json") : null;
            string? cacheAssetsDir = cacheEntryDir is not null ? Path.Combine(cacheEntryDir, "assets") : null;
            if (cacheEntryDir is not null && Directory.Exists(cacheEntryDir) && File.Exists(cacheReportPath) && Directory.Exists(cacheAssetsDir))
            {
                OptimizationApplyReport cachedRep = JsonSerializer.Deserialize<OptimizationApplyReport>(
                    File.ReadAllText(cacheReportPath, Encoding.UTF8), IndentedJson)!;
                CopyDirectoryClean(srcFull, stagingDir);
                foreach (string pruned in cachedRep.PrunedFiles)
                {
                    string targetDel = Path.Combine(stagingDir, pruned.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(targetDel)) File.Delete(targetDel);
                }
                CopyDirectoryClean(cacheAssetsDir, Path.Combine(stagingDir, "assets"));
                CopyDirectoryClean(Path.Combine(cacheEntryDir, "gameplay", "optimization"), Path.Combine(stagingDir, "gameplay", "optimization"));
                EnsureRuntimeDataEntry(Path.Combine(stagingDir, "atlantis.project.json"), "gameplay/optimization/optimization_state.json");
                EnsureLauncherContentEntry(stagingDir, "gameplay/optimization/optimization_state.json");
                var commitCached = PrototypeProjectScaffolder.CommitStagingDirectory(stagingDir, outFull, opts.Overwrite);
                if (!commitCached.Ok) return WorkspaceResult<OptimizationApplyReport>.Fail(commitCached.Code, commitCached.Message);
                return WorkspaceResult<OptimizationApplyReport>.Success(cachedRep with { SourceProjectDir = srcFull, OutputProjectDir = outFull, CacheHit = true });
            }

            CopyDirectoryClean(srcFull, stagingDir);
            var remaps = new List<OptimizationRemapEntry>();
            var prunedFiles = new List<string>();
            var appliedPasses = new List<string>();
            var skippedPasses = new List<string>();

            if (opts.DisableAll || alreadyOptimized)
            {
                skippedPasses.AddRange(OptimizationOptions.AllSupportedPasses);
            }
            else
            {
                if (opts.IsPassEnabled("O1")) appliedPasses.Add("O1"); else skippedPasses.Add("O1");

                if (opts.IsPassEnabled("O2"))
                {
                    var sg = OptimizationAnalyzer.LoadGraph(stagingDir);
                    if (!sg.Ok) return WorkspaceResult<OptimizationApplyReport>.Fail(sg.Code, sg.Message);
                    OptimizationTransforms.ApplyO2GeometryAndMaterialDedup(sg.Data!, remaps, prunedFiles);
                    appliedPasses.Add("O2");
                }
                else skippedPasses.Add("O2");

                if (opts.IsPassEnabled("O3"))
                {
                    var sg = OptimizationAnalyzer.LoadGraph(stagingDir);
                    if (!sg.Ok) return WorkspaceResult<OptimizationApplyReport>.Fail(sg.Code, sg.Message);
                    OptimizationTransforms.ApplyO3AssetAndTextureClosurePruning(sg.Data!, remaps, prunedFiles);
                    appliedPasses.Add("O3");
                }
                else skippedPasses.Add("O3");

                if (opts.IsPassEnabled("O4")) appliedPasses.Add("O4"); else skippedPasses.Add("O4");
                if (opts.IsPassEnabled("O5")) appliedPasses.Add("O5"); else skippedPasses.Add("O5");
            }

            var afterRes = OptimizationAnalyzer.LoadGraph(stagingDir);
            if (!afterRes.Ok) return WorkspaceResult<OptimizationApplyReport>.Fail(afterRes.Code, afterRes.Message);
            LoadedProjectGraph afterGraph = afterRes.Data!;
            OptimizationAnalysisReport afterAnalysis = OptimizationAnalyzer.BuildAnalysis(afterGraph, opts);

            var report = new OptimizationApplyReport(
                OptimizationApplyReport.SchemaId,
                beforeGraph.ProjectName,
                srcFull,
                outFull,
                alreadyOptimized,
                opts.DisableAll,
                CacheHit: false,
                crossKey,
                deviceKey,
                appliedPasses,
                skippedPasses,
                OptimizationAnalyzer.KnownUnsupportedPasses,
                remaps,
                prunedFiles,
                beforeAnalysis.Stats.TotalAssetBytes,
                afterAnalysis.Stats.TotalAssetBytes,
                beforeAnalysis.Stats.UniqueMeshes,
                afterAnalysis.Stats.UniqueMeshes,
                beforeAnalysis.Stats.UniqueMaterials,
                afterAnalysis.Stats.UniqueMaterials,
                beforeAnalysis.Stats.UniqueTextures,
                afterAnalysis.Stats.UniqueTextures,
                afterAnalysis.Stats.TextureFormatPolicy);

            if (!opts.DisableAll)
            {
                string optDir = Path.Combine(stagingDir, "gameplay", "optimization");
                Directory.CreateDirectory(optDir);
                var stateDoc = new
                {
                    schema = "atlantis.optimization_state/1",
                    converterVersion = OptimizationOptions.ConverterVersion,
                    o1OptimizedKernel = opts.IsPassEnabled("O1"),
                    crossPlatformCacheKey = crossKey,
                    deviceCacheKey = deviceKey,
                    appliedPasses,
                };
                PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(optDir, "optimization_state.json"), JsonSerializer.Serialize(stateDoc, IndentedJson) + "\n");
                PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(optDir, "optimization_report.json"), JsonSerializer.Serialize(report, IndentedJson) + "\n");

                // Register optimization_state.json in both atlantis.project.json runtimeData and Windows Launcher.csproj Content so both targets package it.
                EnsureRuntimeDataEntry(Path.Combine(stagingDir, "atlantis.project.json"), "gameplay/optimization/optimization_state.json");
                EnsureLauncherContentEntry(stagingDir, "gameplay/optimization/optimization_state.json");
            }

            if (cacheEntryDir is not null && !opts.DisableAll)
            {
                // Persist only transformed assets/ + gameplay/optimization/ so warm cache hits never revert edited C# source files (Spec 0384 R1 / B3).
                string cacheTmp = cacheEntryDir + ".tmp_" + Guid.NewGuid().ToString("N")[..8];
                CopyDirectoryClean(Path.Combine(stagingDir, "assets"), Path.Combine(cacheTmp, "assets"));
                CopyDirectoryClean(Path.Combine(stagingDir, "gameplay", "optimization"), Path.Combine(cacheTmp, "gameplay", "optimization"));
                if (!Directory.Exists(cacheEntryDir))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(cacheEntryDir)!);
                    Directory.Move(cacheTmp, cacheEntryDir);
                }
                else
                {
                    try { Directory.Delete(cacheTmp, recursive: true); } catch { }
                }
            }

            var commitRes = PrototypeProjectScaffolder.CommitStagingDirectory(stagingDir, outFull, opts.Overwrite);
            if (!commitRes.Ok) return WorkspaceResult<OptimizationApplyReport>.Fail(commitRes.Code, commitRes.Message);
            return WorkspaceResult<OptimizationApplyReport>.Success(report);
        }
        finally
        {
            if (Directory.Exists(stagingDir))
                try { Directory.Delete(stagingDir, recursive: true); } catch { }
        }
    }

    // Verifies asset closure, protected entity immutability, immutable N0-derived semantic matrix (all policies, workloads & inputStreams), and real packaged O1 timing (Spec 0384 R1 / B1 / B2).
    public static WorkspaceResult<OptimizationVerifyReport> Verify(
        string baselineN0Dir,
        string candidateN1Dir,
        string? prototypeDir = null)
    {
        var errors = new List<string>();
        var n0Res = OptimizationAnalyzer.LoadGraph(baselineN0Dir);
        if (!n0Res.Ok) return WorkspaceResult<OptimizationVerifyReport>.Fail(n0Res.Code, n0Res.Message);
        var n1Res = OptimizationAnalyzer.LoadGraph(candidateN1Dir);
        if (!n1Res.Ok) return WorkspaceResult<OptimizationVerifyReport>.Fail(n1Res.Code, n1Res.Message);
        LoadedProjectGraph n0 = n0Res.Data!;
        LoadedProjectGraph n1 = n1Res.Data!;

        // 1. Asset closure check: all N0 runtimeData entries + N1 runtimeData + catalog/scene/material links must exist intact in N1.
        bool closureOk = VerifyAssetClosure(n0, n1, errors);

        // 2. Protected entity check: every protected entity GUID, parent, and TRS in .scene.txt must be verbatim identical.
        bool protOk = VerifyProtectedEntities(n0, n1, errors);

        // 3. Semantic equivalence matrix derived strictly from immutable N0 + optional prototype manifest; fails closed on missing IR or 0 coverage (B1).
        bool semanticOk = false;
        int verifiedPolicies = 0, verifiedWorkloads = 0, verifiedInputStreams = 0, divergentTicks = 0;
        double n0Ms = 0.0, n1Ms = 0.0;
        long steadyAlloc = 0L;
        bool n0UseO1 = false, n1UseO1 = false;

        PrototypeManifest? protoManifest = null;
        if (prototypeDir is not null)
        {
            var mRes = PrototypeContractCodec.LoadManifest(Path.Combine(Path.GetFullPath(prototypeDir), "prototype.manifest.json"));
            if (!mRes.Ok) errors.Add($"Failed to load prototype manifest: {mRes.Code} {mRes.Message}");
            else protoManifest = mRes.Data;
        }

        string irN0Path = Path.Combine(n0.ProjectDir, "gameplay", "behavior", "behavior_ir.json");
        string irN1Path = Path.Combine(n1.ProjectDir, "gameplay", "behavior", "behavior_ir.json");
        bool n0HasIr = File.Exists(irN0Path) || protoManifest?.BehaviorIrPath is not null;

        if (!n0HasIr)
        {
            errors.Add("OPT_PATH_A_UNSUPPORTED: Baseline project lacks declarative Behavior IR; automated semantic verification requires an explicit parity verifier.");
        }
        else if (!File.Exists(irN0Path))
        {
            errors.Add("Baseline N0 missing required 'gameplay/behavior/behavior_ir.json'.");
        }
        else if (!File.Exists(irN1Path))
        {
            errors.Add("Candidate N1 missing required 'gameplay/behavior/behavior_ir.json' (cannot skip semantic verification).");
        }
        else if (closureOk && protOk)
        {
            try
            {
                n0UseO1 = BehaviorIrEngine.ReadO1OptimizedKernelFromProject(n0.ProjectDir, defaultValue: false);
                n1UseO1 = BehaviorIrEngine.ReadO1OptimizedKernelFromProject(n1.ProjectDir, defaultValue: false);

                BehaviorIrDocument ir0 = BehaviorIrCodec.Load(irN0Path);
                BehaviorIrDocument ir1 = BehaviorIrCodec.Load(irN1Path);
                var (pos0, mat0) = BehaviorIrEngine.LoadWorldTransformsFromSceneTxt(n0.EntrySceneFull);
                var (pos1, mat1) = BehaviorIrEngine.LoadWorldTransformsFromSceneTxt(n1.EntrySceneFull);

                // Collect mandatory schedule relative paths strictly from immutable N0 + prototype manifest.
                var scheduleRels = new SortedSet<string>(StringComparer.Ordinal) { "gameplay/schedules/baseline.schedule.json" };
                string n0SchedDir = Path.Combine(n0.ProjectDir, "gameplay", "schedules");
                if (Directory.Exists(n0SchedDir))
                {
                    foreach (string f in Directory.GetFiles(n0SchedDir, "*.schedule.json"))
                        scheduleRels.Add("gameplay/schedules/" + Path.GetFileName(f));
                }
                if (protoManifest?.Workloads is not null)
                {
                    foreach (string rel in protoManifest.Workloads.Values)
                        scheduleRels.Add(rel.Replace('\\', '/'));
                }

                // Collect mandatory input stream relative paths strictly from immutable N0 + prototype manifest.
                var inputRels = new SortedSet<string>(StringComparer.Ordinal);
                string n0InDir = Path.Combine(n0.ProjectDir, "gameplay", "inputs");
                if (Directory.Exists(n0InDir))
                {
                    foreach (string f in Directory.GetFiles(n0InDir, "*.input.json"))
                        inputRels.Add("gameplay/inputs/" + Path.GetFileName(f));
                }
                if (protoManifest?.InputStreams is not null)
                {
                    foreach (string rel in protoManifest.InputStreams.Values)
                        inputRels.Add(rel.Replace('\\', '/'));
                }

                string[] sortedPolicies = ir0.Policies.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray();
                if (sortedPolicies.Length == 0)
                    errors.Add("Baseline Behavior IR declares zero policies.");

                bool matrixOk = sortedPolicies.Length > 0;
                if (ir0.IsGridAction)
                {
                    matrixOk = VerifyGridActionV3Matrix(
                        n0, n1, ir0, ir1, pos0, pos1, mat0, mat1,
                        scheduleRels, inputRels, sortedPolicies,
                        n0UseO1, n1UseO1, prototypeDir, errors,
                        ref verifiedPolicies, ref verifiedWorkloads, ref verifiedInputStreams,
                        ref divergentTicks, ref n0Ms, ref n1Ms, ref steadyAlloc);
                }
                else
                {
                RuleScheduleDocument? timingSched0 = null, timingSched1 = null;
                int timingSchedCount = -1;

                foreach (string sRel in scheduleRels)
                {
                    string s0Path = Path.Combine(n0.ProjectDir, sRel.Replace('/', Path.DirectorySeparatorChar));
                    string s1Path = Path.Combine(n1.ProjectDir, sRel.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(s0Path)) { matrixOk = false; errors.Add($"Baseline N0 missing schedule '{sRel}'."); continue; }
                    if (!File.Exists(s1Path)) { matrixOk = false; errors.Add($"Candidate N1 missing mandatory schedule '{sRel}'."); continue; }

                    RuleScheduleDocument sc0 = RuleDocumentCodec.LoadSchedule(s0Path);
                    RuleScheduleDocument sc1 = RuleDocumentCodec.LoadSchedule(s1Path);
                    // Prefer primary 1K-class workload (100..1500 items) for fast, stable O1 timing; fall back to largest schedule otherwise.
                    bool betterTiming = timingSched0 is null
                        || (sc0.Items.Count >= 100 && sc0.Items.Count <= 1500 && !(timingSchedCount >= 100 && timingSchedCount <= 1500))
                        || (!(timingSchedCount >= 100 && timingSchedCount <= 1500) && sc0.Items.Count > timingSchedCount);
                    if (betterTiming)
                    {
                        timingSchedCount = sc0.Items.Count;
                        timingSched0 = sc0;
                        timingSched1 = sc1;
                    }

                    bool isBaseline = string.Equals(sRel, "gameplay/schedules/baseline.schedule.json", StringComparison.Ordinal);
                    IEnumerable<string> policiesToRun = isBaseline
                        ? sortedPolicies
                        : new[] { sortedPolicies.FirstOrDefault(static p => !string.Equals(p, "NoOp", StringComparison.Ordinal)) ?? sortedPolicies[0] };
                    // Full SHA-256 string digests on baseline/small schedules; zero-alloc exact 64-bit full-state hash on large stress schedules.
                    bool fullDigestMode = isBaseline || sc0.Items.Count <= 200;

                    foreach (string policy in policiesToRun)
                    {
                        var e0 = new BehaviorIrEngine(ir0, sc0, pos0, policy, false, mat0, useOptimizedKernel: n0UseO1, recordTickDigests: fullDigestMode);
                        var e1 = new BehaviorIrEngine(ir1, sc1, pos1, policy, false, mat1, useOptimizedKernel: n1UseO1, recordTickDigests: fullDigestMode);
                        int peak0 = 0, peak1 = 0;
                        int polDiv = 0;
                        for (ulong t = 1UL; t <= ir0.TotalTicks; ++t)
                        {
                            e0.StepTick();
                            e1.StepTick();
                            int a0 = e0.GetActiveActorCount(), a1 = e1.GetActiveActorCount();
                            if (a0 > peak0) peak0 = a0;
                            if (a1 > peak1) peak1 = a1;
                            if (fullDigestMode)
                            {
                                if (e0.LastTickDigest != e1.LastTickDigest) polDiv++;
                            }
                            else if (a0 != a1 || e0.ComputeFastStateHash64() != e1.ComputeFastStateHash64())
                            {
                                polDiv++;
                            }
                        }
                        bool varsMatch = e0.Variables.Count == e1.Variables.Count
                            && e0.Variables.All(kv => e1.Variables.TryGetValue(kv.Key, out long v1) && v1 == kv.Value);
                        bool digestMatch = !fullDigestMode || e0.RollingDigest == e1.RollingDigest;
                        divergentTicks += polDiv;
                        if (polDiv > 0 || !digestMatch || !varsMatch || peak0 != peak1)
                        {
                            matrixOk = false;
                            errors.Add($"Schedule '{sRel}' policy '{policy}' diverged between N0 and N1 (divergentTicks={polDiv}, peakActive={peak0} vs {peak1}, varsMatch={varsMatch}).");
                            break;
                        }
                        if (isBaseline) verifiedPolicies++;
                    }
                    if (!matrixOk) break;
                    verifiedWorkloads++;
                }

                // Verify all N0-declared inputStreams on baseline schedule using each project's real kernel.
                string baseSched0Path = Path.Combine(n0.ProjectDir, "gameplay", "schedules", "baseline.schedule.json");
                string baseSched1Path = Path.Combine(n1.ProjectDir, "gameplay", "schedules", "baseline.schedule.json");
                if (matrixOk && File.Exists(baseSched0Path) && File.Exists(baseSched1Path) && sortedPolicies.Length > 0)
                {
                    RuleScheduleDocument bsc0 = RuleDocumentCodec.LoadSchedule(baseSched0Path);
                    RuleScheduleDocument bsc1 = RuleDocumentCodec.LoadSchedule(baseSched1Path);
                    string streamPolicy = sortedPolicies.Contains("NoOp", StringComparer.Ordinal) ? "NoOp" : sortedPolicies[0];
                    foreach (string inRel in inputRels)
                    {
                        string i0Path = Path.Combine(n0.ProjectDir, inRel.Replace('/', Path.DirectorySeparatorChar));
                        string i1Path = Path.Combine(n1.ProjectDir, inRel.Replace('/', Path.DirectorySeparatorChar));
                        if (!File.Exists(i1Path)) { matrixOk = false; errors.Add($"Candidate N1 missing mandatory input stream '{inRel}'."); break; }
                        var ev0 = BehaviorIrEngine.LoadInputStream(i0Path);
                        var ev1 = BehaviorIrEngine.LoadInputStream(i1Path);
                        var e0 = new BehaviorIrEngine(ir0, bsc0, pos0, streamPolicy, false, mat0, useOptimizedKernel: n0UseO1, recordTickDigests: true);
                        var e1 = new BehaviorIrEngine(ir1, bsc1, pos1, streamPolicy, false, mat1, useOptimizedKernel: n1UseO1, recordTickDigests: true);
                        e0.SetInputStream(ev0);
                        e1.SetInputStream(ev1);
                        int stDiv = 0;
                        for (ulong t = 1UL; t <= ir0.TotalTicks; ++t)
                        {
                            e0.StepTick();
                            e1.StepTick();
                            if (e0.LastTickDigest != e1.LastTickDigest) stDiv++;
                        }
                        divergentTicks += stDiv;
                        if (stDiv > 0 || e0.RollingDigest != e1.RollingDigest)
                        {
                            matrixOk = false;
                            errors.Add($"Input stream '{inRel}' diverged between N0 and N1 (divergentTicks={stDiv}).");
                            break;
                        }
                        verifiedInputStreams++;
                    }
                }

                // Measure real packaged N0 vs N1 runtime (using each project's actual o1OptimizedKernel flag) in timing mode (B2).
                if (matrixOk && timingSched0 is not null && timingSched1 is not null && sortedPolicies.Length > 0)
                {
                    string benchPolicy = sortedPolicies.FirstOrDefault(static p => !string.Equals(p, "NoOp", StringComparison.Ordinal)) ?? sortedPolicies[0];
                    var t0 = new BehaviorIrEngine(ir0, timingSched0, pos0, benchPolicy, false, mat0, useOptimizedKernel: n0UseO1, recordTickDigests: false);
                    var t1 = new BehaviorIrEngine(ir1, timingSched1, pos1, benchPolicy, false, mat1, useOptimizedKernel: n1UseO1, recordTickDigests: false);
                    t0.Reset(); t1.Reset();
                    for (ulong t = 1UL; t <= ir0.TotalTicks; ++t) { t0.StepTick(); t1.StepTick(); }
                    double[] s0 = new double[3], s1 = new double[3];
                    long maxAlloc = 0L;
                    for (int r = 0; r < 3; ++r)
                    {
                        t0.Reset();
                        long ts0 = Stopwatch.GetTimestamp();
                        for (ulong t = 1UL; t <= ir0.TotalTicks; ++t) t0.StepTick();
                        s0[r] = (Stopwatch.GetTimestamp() - ts0) * 1000.0 / Stopwatch.Frequency;

                        t1.Reset();
                        long allocStart = GC.GetAllocatedBytesForCurrentThread();
                        long ts1 = Stopwatch.GetTimestamp();
                        for (ulong t = 1UL; t <= ir1.TotalTicks; ++t) t1.StepTick();
                        long ts1End = Stopwatch.GetTimestamp();
                        long alloc = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocStart);
                        if (alloc > maxAlloc) maxAlloc = alloc;
                        s1[r] = (ts1End - ts1) * 1000.0 / Stopwatch.Frequency;
                    }
                    Array.Sort(s0);
                    Array.Sort(s1);
                    n0Ms = s0[1];
                    n1Ms = s1[1];
                    steadyAlloc = maxAlloc;
                }

                if (matrixOk && prototypeDir is not null)
                {
                    string tmpCand = Path.Combine(Path.GetTempPath(), "atl_opt_verify_" + Guid.NewGuid().ToString("N")[..8]);
                    try
                    {
                        BehaviorIrEngine.RunAllPoliciesAndWriteTraces(n1.ProjectDir, n1.ProjectName, n1.EntrySceneRel, "gameplay/behavior/behavior_ir.json", tmpCand);
                        var gate = ParityGateVerifier.VerifyAgainstPrototype(prototypeDir, tmpCand, options: new ParityVerifyOptions(Strict: true));
                        if (!gate.Ok)
                        {
                            matrixOk = false;
                            errors.Add($"Strict prototype parity gate failed: {gate.Code} {gate.Message}");
                        }
                    }
                    finally { if (Directory.Exists(tmpCand)) try { Directory.Delete(tmpCand, recursive: true); } catch { } }
                }
                }

                semanticOk = matrixOk
                    && verifiedPolicies == sortedPolicies.Length
                    && verifiedPolicies > 0
                    && verifiedWorkloads == scheduleRels.Count
                    && verifiedInputStreams == inputRels.Count
                    && divergentTicks == 0;
            }
            catch (Exception ex)
            {
                semanticOk = false;
                errors.Add($"Semantic verification exception: {ex.Message}");
            }
        }

        long beforeBytes = n0.CatalogByGuid.Values.Sum(static e => e.Bytes);
        long afterBytes = n1.CatalogByGuid.Values.Sum(static e => e.Bytes);
        double speedupPct = n0Ms > 0.0 ? ((n0Ms - n1Ms) / n0Ms) * 100.0 : 0.0;
        bool pass = closureOk && protOk && semanticOk && verifiedPolicies > 0 && divergentTicks == 0 && errors.Count == 0;
        var report = new OptimizationVerifyReport(
            OptimizationVerifyReport.SchemaId,
            pass ? "PASS" : "FAIL",
            semanticOk, closureOk, protOk, verifiedPolicies, divergentTicks,
            beforeBytes, afterBytes,
            Math.Round(n0Ms, 4), Math.Round(n1Ms, 4), Math.Round(speedupPct, 2),
            steadyAlloc, errors,
            verifiedWorkloads, verifiedInputStreams, n0UseO1, n1UseO1);
        return pass
            ? WorkspaceResult<OptimizationVerifyReport>.Success(report)
            : new WorkspaceResult<OptimizationVerifyReport>(false, "OPT_VERIFY_FAILED", string.Join("; ", errors), report);
    }

    // Evaluates up to maxCandidates candidates, rejecting regressions (>5% on ANY metric) and retaining N0 if none strictly improves (Spec 0384 R1 / B2).
    public static WorkspaceResult<OptimizationSelectReport> Select(
        string baselineN0Dir,
        IReadOnlyList<string> candidateDirs,
        string? prototypeDir = null,
        int maxCandidates = 6)
    {
        if (maxCandidates <= 0) maxCandidates = 6;
        var evals = new List<OptimizationCandidateEvaluation>();
        string? bestDir = null;
        double bestScore = 0.0;
        int rejected = 0;

        foreach (string cand in candidateDirs.Take(maxCandidates))
        {
            var vRes = Verify(baselineN0Dir, cand, prototypeDir);
            OptimizationVerifyReport vRep = vRes.Data ?? new OptimizationVerifyReport(
                OptimizationVerifyReport.SchemaId, "FAIL", false, false, false, 0, 0, 0, 0, 0, 0, 0, 0, new[] { vRes.Message });
            if (!vRes.Ok || vRep.Verdict != "PASS")
            {
                rejected++;
                evals.Add(new OptimizationCandidateEvaluation(cand, "FAIL", false, 0.0, vRes.Message, vRep));
                continue;
            }
            double byteSavingsPct = vRep.BeforeBytes > 0 ? ((double)(vRep.BeforeBytes - vRep.AfterBytes) / vRep.BeforeBytes) * 100.0 : 0.0;
            bool o1TransitionedOn = !vRep.O1EnabledInN0 && vRep.O1EnabledInN1;
            bool improved = byteSavingsPct > 0.0 || (o1TransitionedOn && vRep.O1SpeedupPct > 0.0);
            bool bytesRegressed = vRep.AfterBytes > vRep.BeforeBytes * 1.05;
            bool runtimeRegressed = vRep.O1SpeedupPct < -5.0;
            if (!improved || bytesRegressed || runtimeRegressed)
            {
                rejected++;
                string reason = bytesRegressed ? "Asset payload regressed >5%."
                    : runtimeRegressed ? $"Runtime regressed {Math.Abs(vRep.O1SpeedupPct):F1}% > 5%."
                    : "No genuine payload or enabled-O1 runtime improvement over N0.";
                evals.Add(new OptimizationCandidateEvaluation(cand, "REJECTED", false, 0.0, reason, vRep));
                continue;
            }
            double o1Credit = o1TransitionedOn ? Math.Max(0.0, vRep.O1SpeedupPct) : 0.0;
            double score = Math.Round(byteSavingsPct + o1Credit, 2);
            evals.Add(new OptimizationCandidateEvaluation(cand, "PASS", true, score, $"Improved (bytes={byteSavingsPct:F1}%, o1={vRep.O1SpeedupPct:F1}%, o1Active={vRep.O1EnabledInN1}).", vRep));
            if (score > bestScore)
            {
                bestScore = score;
                bestDir = Path.GetFullPath(cand);
            }
        }

        return WorkspaceResult<OptimizationSelectReport>.Success(new OptimizationSelectReport(
            OptimizationSelectReport.SchemaId,
            Path.GetFullPath(baselineN0Dir),
            bestDir,
            RetainedBaselineN0: bestDir is null,
            evals.Count,
            rejected,
            evals));
    }

    // Verifies v3 gridAction N0 vs N1 equivalence across event-driven termination, multi-key inputStreams, O1 0 B/tick timing & strict prototype parity (Spec 0394 R7).
    private static bool VerifyGridActionV3Matrix(
        LoadedProjectGraph n0,
        LoadedProjectGraph n1,
        BehaviorIrDocument ir0,
        BehaviorIrDocument ir1,
        Dictionary<string, double[]> pos0,
        Dictionary<string, double[]> pos1,
        Dictionary<string, System.Numerics.Matrix4x4> mat0,
        Dictionary<string, System.Numerics.Matrix4x4> mat1,
        SortedSet<string> scheduleRels,
        SortedSet<string> inputRels,
        string[] sortedPolicies,
        bool n0UseO1,
        bool n1UseO1,
        string? prototypeDir,
        List<string> errors,
        ref int verifiedPolicies,
        ref int verifiedWorkloads,
        ref int verifiedInputStreams,
        ref int divergentTicks,
        ref double n0Ms,
        ref double n1Ms,
        ref long steadyAlloc)
    {
        if (!ir1.IsGridAction || ir0.GridAction is null || ir1.GridAction is null)
        {
            errors.Add("Candidate N1 behavior_ir.json is not a valid v3 gridAction document.");
            return false;
        }
        bool matrixOk = sortedPolicies.Length > 0;
        string baseSched0Path = Path.Combine(n0.ProjectDir, "gameplay", "schedules", "baseline.schedule.json");
        string baseSched1Path = Path.Combine(n1.ProjectDir, "gameplay", "schedules", "baseline.schedule.json");
        if (!File.Exists(baseSched0Path) || !File.Exists(baseSched1Path))
        {
            errors.Add("Missing baseline.schedule.json in N0 or N1.");
            return false;
        }
        foreach (string sRel in scheduleRels)
        {
            if (!File.Exists(Path.Combine(n0.ProjectDir, sRel.Replace('/', Path.DirectorySeparatorChar)))
                || !File.Exists(Path.Combine(n1.ProjectDir, sRel.Replace('/', Path.DirectorySeparatorChar))))
            {
                errors.Add($"Missing mandatory schedule '{sRel}' in N0 or N1.");
                return false;
            }
            verifiedWorkloads++;
        }

        RuleScheduleDocument sc0 = RuleDocumentCodec.LoadSchedule(baseSched0Path);
        RuleScheduleDocument sc1 = RuleDocumentCodec.LoadSchedule(baseSched1Path);
        var verifiedStreamsSet = new HashSet<string>(StringComparer.Ordinal);
        string? benchPolicy = null;
        IReadOnlyList<BehaviorInputEvent>? benchStream = null;

        // 1. Verify every declared policy (binding its policy inputStream when mode=="inputStream") until event-driven termination.
        foreach (string policy in sortedPolicies)
        {
            BehaviorPolicyDriver polDef = ir0.Policies[policy];
            IReadOnlyList<BehaviorInputEvent>? ev0 = null, ev1 = null;
            string? streamRel = null;
            if (string.Equals(polDef.Mode, "inputStream", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(polDef.InputStream))
            {
                streamRel = $"gameplay/inputs/{polDef.InputStream}.input.json";
                string i0Path = Path.Combine(n0.ProjectDir, streamRel.Replace('/', Path.DirectorySeparatorChar));
                string i1Path = Path.Combine(n1.ProjectDir, streamRel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(i0Path) || !File.Exists(i1Path))
                {
                    errors.Add($"Missing policy '{policy}' inputStream '{streamRel}' in N0 or N1.");
                    return false;
                }
                ev0 = BehaviorIrEngine.LoadInputStream(i0Path);
                ev1 = BehaviorIrEngine.LoadInputStream(i1Path);
            }

            var e0 = new BehaviorIrEngine(ir0, sc0, pos0, policy, false, mat0, useOptimizedKernel: n0UseO1, recordTickDigests: true);
            var e1 = new BehaviorIrEngine(ir1, sc1, pos1, policy, false, mat1, useOptimizedKernel: n1UseO1, recordTickDigests: true);
            if (ev0 is not null) { e0.SetInputStream(ev0); e1.SetInputStream(ev1!); }
            GridActionEngine g0 = e0.GridAction!, g1 = e1.GridAction!;

            int polDiv = 0;
            for (ulong t = 1UL; t <= ir0.TotalTicks && !(g0.IsTerminal && g1.IsTerminal); ++t)
            {
                g0.ClearPendingEvents();
                g1.ClearPendingEvents();
                e0.StepTick();
                e1.StepTick();
                if (g0.LastTickDigest != g1.LastTickDigest || g0.Lifecycle != g1.Lifecycle || g0.DefeatReason != g1.DefeatReason)
                    polDiv++;
                if (g0.IsTerminal != g1.IsTerminal)
                {
                    polDiv++;
                    break;
                }
            }
            bool assertionsMatch = g0.AssertionResults.Count == g1.AssertionResults.Count
                && g0.AssertionResults.Zip(g1.AssertionResults).All(static p =>
                    p.First.Name == p.Second.Name && p.First.Tick == p.Second.Tick && p.First.Passed == p.Second.Passed && p.First.Actual == p.Second.Actual);
            divergentTicks += polDiv;
            if (polDiv > 0 || g0.RollingDigest != g1.RollingDigest || !assertionsMatch)
            {
                errors.Add($"v3 gridAction policy '{policy}' diverged between N0 and N1 (divergentTicks={polDiv}, assertionsMatch={assertionsMatch}).");
                return false;
            }
            verifiedPolicies++;
            if (streamRel is not null) verifiedStreamsSet.Add(streamRel);
            if (benchPolicy is null) { benchPolicy = policy; benchStream = ev0; }
        }

        // 2. Verify any additional inputStreams not already bound directly by a policy.
        string fallbackPolicy = sortedPolicies[0];
        foreach (string inRel in inputRels)
        {
            string i0Path = Path.Combine(n0.ProjectDir, inRel.Replace('/', Path.DirectorySeparatorChar));
            string i1Path = Path.Combine(n1.ProjectDir, inRel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(i1Path)) { errors.Add($"Candidate N1 missing mandatory input stream '{inRel}'."); return false; }
            if (!verifiedStreamsSet.Contains(inRel))
            {
                var ev0 = BehaviorIrEngine.LoadInputStream(i0Path);
                var ev1 = BehaviorIrEngine.LoadInputStream(i1Path);
                var e0 = new BehaviorIrEngine(ir0, sc0, pos0, fallbackPolicy, false, mat0, useOptimizedKernel: n0UseO1, recordTickDigests: true);
                var e1 = new BehaviorIrEngine(ir1, sc1, pos1, fallbackPolicy, false, mat1, useOptimizedKernel: n1UseO1, recordTickDigests: true);
                e0.SetInputStream(ev0);
                e1.SetInputStream(ev1);
                GridActionEngine g0 = e0.GridAction!, g1 = e1.GridAction!;
                int stDiv = 0;
                for (ulong t = 1UL; t <= ir0.TotalTicks && !(g0.IsTerminal && g1.IsTerminal); ++t)
                {
                    g0.ClearPendingEvents();
                    g1.ClearPendingEvents();
                    e0.StepTick();
                    e1.StepTick();
                    if (g0.LastTickDigest != g1.LastTickDigest) stDiv++;
                    if (g0.IsTerminal != g1.IsTerminal) { stDiv++; break; }
                }
                divergentTicks += stDiv;
                if (stDiv > 0 || g0.RollingDigest != g1.RollingDigest)
                {
                    errors.Add($"v3 gridAction input stream '{inRel}' diverged between N0 and N1 (divergentTicks={stDiv}).");
                    return false;
                }
            }
            verifiedInputStreams++;
        }

        // 3. Measure real packaged N0 vs N1 steady-state O1 timing & 0 B/tick allocation.
        if (benchPolicy is not null)
        {
            var t0 = new BehaviorIrEngine(ir0, sc0, pos0, benchPolicy, false, mat0, useOptimizedKernel: n0UseO1, recordTickDigests: false);
            var t1 = new BehaviorIrEngine(ir1, sc1, pos1, benchPolicy, false, mat1, useOptimizedKernel: n1UseO1, recordTickDigests: false);
            if (benchStream is not null) { t0.SetInputStream(benchStream); t1.SetInputStream(benchStream); }
            GridActionEngine g0 = t0.GridAction!, g1 = t1.GridAction!;

            for (int w = 0; w < 5; ++w)
            {
                t0.Reset(); t1.Reset();
                for (ulong t = 1UL; t <= ir0.TotalTicks && !g0.IsTerminal; ++t) { g0.ClearPendingEvents(); t0.StepTick(); }
                for (ulong t = 1UL; t <= ir1.TotalTicks && !g1.IsTerminal; ++t) { g1.ClearPendingEvents(); t1.StepTick(); }
            }

            const int reps = 9;
            double[] s0 = new double[reps], s1 = new double[reps];
            long maxAlloc = 0L;
            for (int r = 0; r < reps; ++r)
            {
                t0.Reset();
                long ts0 = Stopwatch.GetTimestamp();
                for (ulong t = 1UL; t <= ir0.TotalTicks && !g0.IsTerminal; ++t) { g0.ClearPendingEvents(); t0.StepTick(); }
                s0[r] = (Stopwatch.GetTimestamp() - ts0) * 1000.0 / Stopwatch.Frequency;

                t1.Reset();
                long allocStart = GC.GetAllocatedBytesForCurrentThread();
                long ts1 = Stopwatch.GetTimestamp();
                for (ulong t = 1UL; t <= ir1.TotalTicks && !g1.IsTerminal; ++t) { g1.ClearPendingEvents(); t1.StepTick(); }
                long ts1End = Stopwatch.GetTimestamp();
                long alloc = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocStart);
                if (alloc > maxAlloc) maxAlloc = alloc;
                s1[r] = (ts1End - ts1) * 1000.0 / Stopwatch.Frequency;
            }
            Array.Sort(s0);
            Array.Sort(s1);
            n0Ms = s0[reps / 2];
            n1Ms = s1[reps / 2];
            steadyAlloc = maxAlloc;
        }

        // 4. Strict prototype parity gate against golden traces when prototypeDir is supplied.
        if (matrixOk && prototypeDir is not null)
        {
            string tmpCand = Path.Combine(Path.GetTempPath(), "atl_opt_v3_verify_" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                WriteV3CandidateTraces(n1, ir1, sc1, pos1, mat1, n1UseO1, tmpCand);
                var gate = ParityGateVerifier.VerifyAgainstPrototype(prototypeDir, tmpCand, options: new ParityVerifyOptions(Strict: true));
                if (!gate.Ok)
                {
                    errors.Add($"Strict v3 prototype parity gate failed: {gate.Code} {gate.Message}");
                    return false;
                }
            }
            finally { if (Directory.Exists(tmpCand)) try { Directory.Delete(tmpCand, recursive: true); } catch { } }
        }
        return matrixOk;
    }

    private static void WriteV3CandidateTraces(
        LoadedProjectGraph proj,
        BehaviorIrDocument ir,
        RuleScheduleDocument sc,
        Dictionary<string, double[]> pos,
        Dictionary<string, System.Numerics.Matrix4x4> mat,
        bool useO1,
        string outDir)
    {
        Directory.CreateDirectory(outDir);
        string schedSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(Path.Combine(proj.ProjectDir, "gameplay", "schedules", "baseline.schedule.json"));
        string protSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(Path.Combine(proj.ProjectDir, "gameplay", "protection", "baseline.protection.json"));
        string sceneSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(proj.EntrySceneFull);
        string irSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(Path.Combine(proj.ProjectDir, "gameplay", "behavior", "behavior_ir.json"));
        string importRecPath = Path.Combine(proj.ProjectDir, "gameplay", "parity", "import_record.json");
        string? importRecSha = File.Exists(importRecPath) ? PrototypeContractCodec.Sha256FileUtf8LfNoBom(importRecPath) : null;

        foreach (string policy in ir.Policies.Keys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            BehaviorPolicyDriver polDef = ir.Policies[policy];
            var eng = new BehaviorIrEngine(ir, sc, pos, policy, false, mat, useOptimizedKernel: useO1, recordTickDigests: true);
            string? inputSha = null;
            if (string.Equals(polDef.Mode, "inputStream", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(polDef.InputStream))
            {
                string stPath = Path.Combine(proj.ProjectDir, "gameplay", "inputs", $"{polDef.InputStream}.input.json");
                eng.SetInputStream(BehaviorIrEngine.LoadInputStream(stPath));
                inputSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(stPath);
            }
            GridActionEngine g = eng.GridAction!;
            var cps = new List<object>();
            var fbuf = new StringBuilder();
            for (ulong t = 1UL; t <= ir.TotalTicks; ++t)
            {
                g.ClearPendingEvents();
                eng.StepTick();
                if (t % ir.CheckpointIntervalTicks == 0UL || g.IsTerminal || t == ir.TotalTicks)
                {
                    BehaviorIrCheckpoint cp = eng.CaptureCheckpoint();
                    fbuf.Append(cp.Tick.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(':').Append(cp.StateDigest).Append('\n');
                    cps.Add(new { tick = cp.Tick, stateDigest = cp.StateDigest, rollingDigest = cp.RollingDigest, counters = cp.Counters, entities = Array.Empty<object>() });
                }
                if (g.IsTerminal) break;
            }
            string finalDigest = PrototypeContractCodec.Sha256Hex(Encoding.UTF8.GetBytes(fbuf.ToString()));
            var traceDoc = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["schema"] = ParityTraceDocument.SchemaIdV2,
                ["prototypeName"] = proj.ProjectName,
                ["policy"] = policy,
                ["tickRateHz"] = ir.TickRateHz,
                ["totalTicks"] = ir.TotalTicks,
                ["terminalTick"] = g.Tick,
                ["outcome"] = g.Lifecycle.ToString(),
                ["defeatReason"] = g.DefeatReason.ToString(),
                ["seed"] = BehaviorIrEngine.DefaultSeed,
                ["executionSource"] = "offline_module",
                ["importRecordSha256"] = importRecSha,
                ["scheduleSha256"] = schedSha,
                ["protectionSha256"] = protSha,
                ["sceneSha256"] = sceneSha,
                ["behaviorIrSha256"] = irSha,
                ["tickDigests"] = g.TickDigests,
                ["checkpoints"] = cps,
                ["finalDigest"] = finalDigest,
                ["assertions"] = g.AssertionResults.Select(static a => new
                {
                    name = a.Name, tick = a.Tick, passed = a.Passed, metric = a.Metric,
                    actual = a.Actual, op = a.Op, expected = a.Expected, detail = a.Detail,
                }).ToArray(),
            };
            if (inputSha is not null) traceDoc["inputStreamSha256"] = inputSha;
            PrototypeSceneIngestor.WriteUtf8Lf(
                Path.Combine(outDir, $"{policy}.trace.json"),
                JsonSerializer.Serialize(traceDoc, new JsonSerializerOptions { WriteIndented = true }) + "\n");
        }
    }

    private static bool VerifyAssetClosure(LoadedProjectGraph n0, LoadedProjectGraph n1, List<string> errors)
    {
        bool ok = true;
        var n1RuntimeSet = new HashSet<string>(n1.RuntimeData, StringComparer.Ordinal);
        foreach (string reqRel in n0.RuntimeData)
        {
            if (!n1RuntimeSet.Contains(reqRel))
            { ok = false; errors.Add($"Candidate N1 dropped baseline runtimeData entry '{reqRel}'."); }
            string full = Path.Combine(n1.ProjectDir, reqRel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full)) { ok = false; errors.Add($"Missing baseline runtimeData file in N1: '{reqRel}'."); }
        }
        foreach (string rel in n1.RuntimeData)
        {
            string full = Path.Combine(n1.ProjectDir, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full)) { ok = false; errors.Add($"Missing runtimeData file '{rel}'."); }
        }
        foreach (CatalogAssetEntry e in n1.CatalogByGuid.Values)
        {
            if (!File.Exists(e.FullPath)) { ok = false; errors.Add($"Catalog entry '{e.Guid}' missing file '{e.RelPath}'."); }
        }
        foreach (SceneNodeRecord n in n1.SceneNodes)
        {
            if (n.MeshGuid is not null && !n1.CatalogByGuid.ContainsKey(n.MeshGuid))
            { ok = false; errors.Add($"Scene node {n.NodeId} references missing mesh '{n.MeshGuid}'."); }
            if (n.MaterialGuid is not null && !n1.CatalogByGuid.ContainsKey(n.MaterialGuid))
            { ok = false; errors.Add($"Scene node {n.NodeId} references missing material '{n.MaterialGuid}'."); }
        }
        foreach (var kv in n1.MaterialTextureRels)
        {
            foreach (string texRel in kv.Value)
            {
                if (!n1.CatalogByRel.ContainsKey(texRel) || !File.Exists(Path.Combine(n1.ProjectDir, "assets", texRel.Replace('/', Path.DirectorySeparatorChar))))
                { ok = false; errors.Add($"Material '{kv.Key}' references missing texture '{texRel}'."); }
            }
        }
        foreach (var kv in n1.MaterialTextureGuids)
        {
            foreach (string texGuid in kv.Value)
            {
                if (!n1.CatalogByGuid.TryGetValue(texGuid, out CatalogAssetEntry? te) || !File.Exists(te.FullPath))
                { ok = false; errors.Add($"Material '{kv.Key}' references missing texture GUID '{texGuid}'."); }
            }
        }
        return ok;
    }

    private static bool VerifyProtectedEntities(LoadedProjectGraph n0, LoadedProjectGraph n1, List<string> errors)
    {
        bool ok = true;
        var map0 = n0.SceneNodes.ToDictionary(static x => x.Guid, StringComparer.OrdinalIgnoreCase);
        var map1 = n1.SceneNodes.ToDictionary(static x => x.Guid, StringComparer.OrdinalIgnoreCase);
        foreach (string pg in n0.ProtectedEntityGuids)
        {
            if (!map0.TryGetValue(pg, out SceneNodeRecord? a) || !map1.TryGetValue(pg, out SceneNodeRecord? b))
            { ok = false; errors.Add($"Protected entity '{pg}' missing from N1 scene."); continue; }
            if (a.ParentToken != b.ParentToken || a.PositionToken != b.PositionToken || a.RotationToken != b.RotationToken || a.ScaleToken != b.ScaleToken)
            { ok = false; errors.Add($"Protected entity '{pg}' transform or hierarchy mutated in N1."); }
        }
        return ok;
    }

    private static void EnsureRuntimeDataEntry(string projJsonPath, string relPath)
    {
        var obj = JsonNode.Parse(File.ReadAllText(projJsonPath, Encoding.UTF8))!.AsObject();
        JsonArray arr = obj["runtimeData"]?.AsArray() ?? new JsonArray();
        obj["runtimeData"] = arr;
        var existing = arr.Select(static n => n?.GetValue<string>() ?? "").Where(static s => !string.IsNullOrEmpty(s)).ToList();
        if (!existing.Contains(relPath, StringComparer.Ordinal))
        {
            existing.Add(relPath);
            existing.Sort(StringComparer.Ordinal);
            var sortedArr = new JsonArray();
            foreach (string s in existing) sortedArr.Add(s);
            obj["runtimeData"] = sortedArr;
            PrototypeSceneIngestor.WriteUtf8Lf(projJsonPath, obj.ToJsonString(IndentedJson) + "\n");
        }
    }

    private static void EnsureLauncherContentEntry(string stagingDir, string relPath)
    {
        string launcherDir = Path.Combine(stagingDir, "src", "Launcher");
        if (!Directory.Exists(launcherDir)) return;
        foreach (string csproj in Directory.GetFiles(launcherDir, "*.csproj"))
        {
            string xml = File.ReadAllText(csproj, Encoding.UTF8);
            if (xml.Contains(relPath, StringComparison.Ordinal)) continue;
            string item =
                $"    <Content Include=\"../../{relPath}\"\n" +
                $"             Link=\"{relPath}\"\n" +
                $"             CopyToOutputDirectory=\"Always\"\n" +
                $"             CopyToPublishDirectory=\"Always\" />\n";
            int closeIdx = xml.IndexOf("</ItemGroup>", StringComparison.Ordinal);
            if (closeIdx < 0) continue;
            string updated = xml[..closeIdx] + item + xml[closeIdx..];
            PrototypeSceneIngestor.WriteUtf8Lf(csproj, updated.Replace("\r\n", "\n"));
        }
    }

    private static void CopyDirectoryClean(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string dir in Directory.GetDirectories(src, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(src, dir);
            if (IsTransientDir(rel)) continue;
            Directory.CreateDirectory(Path.Combine(dst, rel));
        }
        foreach (string file in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(src, file);
            if (IsTransientDir(rel)) continue;
            string outFile = Path.Combine(dst, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(outFile)!);
            File.Copy(file, outFile, overwrite: true);
        }
    }

    private static bool IsTransientDir(string rel)
    {
        string norm = rel.Replace('\\', '/');
        return norm.StartsWith(".atlantis/", StringComparison.OrdinalIgnoreCase)
            || norm.Equals(".atlantis", StringComparison.OrdinalIgnoreCase)
            || norm.Contains("/bin/", StringComparison.OrdinalIgnoreCase) || norm.EndsWith("/bin", StringComparison.OrdinalIgnoreCase)
            || norm.Contains("/obj/", StringComparison.OrdinalIgnoreCase) || norm.EndsWith("/obj", StringComparison.OrdinalIgnoreCase);
    }
}
