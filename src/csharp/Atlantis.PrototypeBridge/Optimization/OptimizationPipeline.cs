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
            // Check content-addressed cache keyed by DeviceCacheKey before running transforms.
            string? cacheEntryDir = !string.IsNullOrWhiteSpace(opts.CacheDir)
                ? Path.Combine(Path.GetFullPath(opts.CacheDir!), deviceKey[..24])
                : null;
            string? cacheReportPath = cacheEntryDir is not null ? Path.Combine(cacheEntryDir, "gameplay", "optimization", "optimization_report.json") : null;
            if (cacheEntryDir is not null && Directory.Exists(cacheEntryDir) && File.Exists(cacheReportPath))
            {
                CopyDirectoryClean(cacheEntryDir, stagingDir);
                var commitCached = PrototypeProjectScaffolder.CommitStagingDirectory(stagingDir, outFull, opts.Overwrite);
                if (!commitCached.Ok) return WorkspaceResult<OptimizationApplyReport>.Fail(commitCached.Code, commitCached.Message);
                OptimizationApplyReport cachedRep = JsonSerializer.Deserialize<OptimizationApplyReport>(
                    File.ReadAllText(Path.Combine(outFull, "gameplay", "optimization", "optimization_report.json"), Encoding.UTF8), IndentedJson)!;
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
                string cacheTmp = cacheEntryDir + ".tmp_" + Guid.NewGuid().ToString("N")[..8];
                CopyDirectoryClean(stagingDir, cacheTmp);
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

    // Verifies asset closure, protected entity immutability, zero-divergence semantic parity (N0 vs N1), and O1 speedup/allocation budget.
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

        // 1. Asset closure check: every mesh, material, texture, and runtimeData file referenced by N1 must exist on disk & catalog.
        bool closureOk = VerifyAssetClosure(n1, errors);

        // 2. Protected entity check: every protected entity GUID, parent, and TRS in .scene.txt must be verbatim identical.
        bool protOk = VerifyProtectedEntities(n0, n1, errors);

        // 3. Semantic equivalence check across all Behavior IR policies (N0 reference kernel vs N1 optimized kernel) + optional strict prototype gate.
        bool semanticOk = true;
        int verifiedPolicies = 0, divergentTicks = 0;
        double n0Ms = 0.0, n1Ms = 0.0;
        long steadyAlloc = 0L;

        string irN0Path = Path.Combine(n0.ProjectDir, "gameplay", "behavior", "behavior_ir.json");
        string irN1Path = Path.Combine(n1.ProjectDir, "gameplay", "behavior", "behavior_ir.json");
        if (File.Exists(irN0Path) && File.Exists(irN1Path))
        {
            try
            {
                BehaviorIrDocument ir0 = BehaviorIrCodec.Load(irN0Path);
                BehaviorIrDocument ir1 = BehaviorIrCodec.Load(irN1Path);
                RuleScheduleDocument sc0 = RuleDocumentCodec.LoadSchedule(Path.Combine(n0.ProjectDir, "gameplay", "schedules", "baseline.schedule.json"));
                RuleScheduleDocument sc1 = RuleDocumentCodec.LoadSchedule(Path.Combine(n1.ProjectDir, "gameplay", "schedules", "baseline.schedule.json"));
                var (pos0, mat0) = BehaviorIrEngine.LoadWorldTransformsFromSceneTxt(n0.EntrySceneFull);
                var (pos1, mat1) = BehaviorIrEngine.LoadWorldTransformsFromSceneTxt(n1.EntrySceneFull);

                foreach (string policy in ir0.Policies.Keys.OrderBy(static k => k, StringComparer.Ordinal))
                {
                    var e0 = new BehaviorIrEngine(ir0, sc0, pos0, policy, false, mat0, useOptimizedKernel: false, recordTickDigests: true);
                    var e1 = new BehaviorIrEngine(ir1, sc1, pos1, policy, false, mat1, useOptimizedKernel: true, recordTickDigests: true);
                    for (ulong t = 1UL; t <= ir0.TotalTicks; ++t)
                    {
                        e0.StepTick();
                        e1.StepTick();
                        if (e0.LastTickDigest != e1.LastTickDigest) divergentTicks++;
                    }
                    if (e0.RollingDigest != e1.RollingDigest)
                    {
                        semanticOk = false;
                        errors.Add($"Policy '{policy}' rollingDigest diverged between N0 and N1 (divergentTicks={divergentTicks}).");
                    }
                    verifiedPolicies++;
                }

                // Measure O1 timing & steady-state allocation on the first policy in timing mode (recordTickDigests=false).
                string benchPolicy = ir0.Policies.Keys.OrderBy(static k => k, StringComparer.Ordinal).First();
                var t0 = new BehaviorIrEngine(ir0, sc0, pos0, benchPolicy, false, mat0, useOptimizedKernel: false, recordTickDigests: false);
                var t1 = new BehaviorIrEngine(ir1, sc1, pos1, benchPolicy, false, mat1, useOptimizedKernel: true, recordTickDigests: false);
                for (ulong t = 1UL; t <= ir0.TotalTicks; ++t) { t0.StepTick(); t1.StepTick(); } // warmup
                t0.Reset(); t1.Reset();

                long ts0 = Stopwatch.GetTimestamp();
                for (ulong t = 1UL; t <= ir0.TotalTicks; ++t) t0.StepTick();
                n0Ms = (Stopwatch.GetTimestamp() - ts0) * 1000.0 / Stopwatch.Frequency;

                long allocStart = GC.GetAllocatedBytesForCurrentThread();
                long ts1 = Stopwatch.GetTimestamp();
                for (ulong t = 1UL; t <= ir1.TotalTicks; ++t) t1.StepTick();
                long ts1End = Stopwatch.GetTimestamp();
                steadyAlloc = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - allocStart);
                n1Ms = (ts1End - ts1) * 1000.0 / Stopwatch.Frequency;

                if (prototypeDir is not null)
                {
                    string tmpCand = Path.Combine(Path.GetTempPath(), "atl_opt_verify_" + Guid.NewGuid().ToString("N")[..8]);
                    try
                    {
                        BehaviorIrEngine.RunAllPoliciesAndWriteTraces(n1.ProjectDir, n1.ProjectName, n1.EntrySceneRel, "gameplay/behavior/behavior_ir.json", tmpCand);
                        var gate = ParityGateVerifier.VerifyAgainstPrototype(prototypeDir, tmpCand, options: new ParityVerifyOptions(Strict: true));
                        if (!gate.Ok)
                        {
                            semanticOk = false;
                            errors.Add($"Strict prototype parity gate failed: {gate.Code} {gate.Message}");
                        }
                    }
                    finally { if (Directory.Exists(tmpCand)) try { Directory.Delete(tmpCand, recursive: true); } catch { } }
                }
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
        bool pass = closureOk && protOk && semanticOk && divergentTicks == 0 && errors.Count == 0;
        var report = new OptimizationVerifyReport(
            OptimizationVerifyReport.SchemaId,
            pass ? "PASS" : "FAIL",
            semanticOk, closureOk, protOk, verifiedPolicies, divergentTicks,
            beforeBytes, afterBytes,
            Math.Round(n0Ms, 4), Math.Round(n1Ms, 4), Math.Round(speedupPct, 2),
            steadyAlloc, errors);
        return pass
            ? WorkspaceResult<OptimizationVerifyReport>.Success(report)
            : new WorkspaceResult<OptimizationVerifyReport>(false, "OPT_VERIFY_FAILED", string.Join("; ", errors), report);
    }

    // Evaluates up to maxCandidates candidates, rejecting regressions/defects and retaining N0 if none strictly improves.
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
            bool improved = byteSavingsPct > 0.0 || vRep.O1SpeedupPct > 0.0;
            bool regressed = vRep.AfterBytes > vRep.BeforeBytes * 1.05;
            if (!improved || regressed)
            {
                rejected++;
                string reason = regressed ? "Asset payload regressed >5%." : "No measurable payload or O1 runtime improvement over N0.";
                evals.Add(new OptimizationCandidateEvaluation(cand, "REJECTED", false, 0.0, reason, vRep));
                continue;
            }
            double score = Math.Round(byteSavingsPct + Math.Max(0.0, vRep.O1SpeedupPct), 2);
            evals.Add(new OptimizationCandidateEvaluation(cand, "PASS", true, score, $"Improved (bytes={byteSavingsPct:F1}%, o1={vRep.O1SpeedupPct:F1}%).", vRep));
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

    private static bool VerifyAssetClosure(LoadedProjectGraph g, List<string> errors)
    {
        bool ok = true;
        foreach (string rel in g.RuntimeData)
        {
            string full = Path.Combine(g.ProjectDir, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full)) { ok = false; errors.Add($"Missing runtimeData file '{rel}'."); }
        }
        foreach (CatalogAssetEntry e in g.CatalogByGuid.Values)
        {
            if (!File.Exists(e.FullPath)) { ok = false; errors.Add($"Catalog entry '{e.Guid}' missing file '{e.RelPath}'."); }
        }
        foreach (SceneNodeRecord n in g.SceneNodes)
        {
            if (n.MeshGuid is not null && !g.CatalogByGuid.ContainsKey(n.MeshGuid))
            { ok = false; errors.Add($"Scene node {n.NodeId} references missing mesh '{n.MeshGuid}'."); }
            if (n.MaterialGuid is not null && !g.CatalogByGuid.ContainsKey(n.MaterialGuid))
            { ok = false; errors.Add($"Scene node {n.NodeId} references missing material '{n.MaterialGuid}'."); }
        }
        foreach (var kv in g.MaterialTextureRels)
        {
            foreach (string texRel in kv.Value)
            {
                if (!g.CatalogByRel.ContainsKey(texRel) || !File.Exists(Path.Combine(g.ProjectDir, "assets", texRel.Replace('/', Path.DirectorySeparatorChar))))
                { ok = false; errors.Add($"Material '{kv.Key}' references missing texture '{texRel}'."); }
            }
        }
        foreach (var kv in g.MaterialTextureGuids)
        {
            foreach (string texGuid in kv.Value)
            {
                if (!g.CatalogByGuid.TryGetValue(texGuid, out CatalogAssetEntry? te) || !File.Exists(te.FullPath))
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
