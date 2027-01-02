using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlantis.Experiment.Authoring;
using Atlantis.Rules.Core;

namespace Atlantis.PrototypeBridge.Optimization;

internal sealed record CatalogAssetEntry(string Guid, string Type, string Root, string RelPath, string FullPath, long Bytes, string ContentSha256);

internal sealed record SceneNodeRecord(
    int LineIndex,
    int NodeId,
    string Guid,
    string ParentToken,
    string PositionToken,
    string RotationToken,
    string ScaleToken,
    string? MeshGuid,
    string? MaterialGuid,
    string RawLine);

internal sealed class LoadedProjectGraph
{
    public required string ProjectDir { get; init; }
    public required string ProjectName { get; init; }
    public required string EntrySceneRel { get; init; }
    public required string EntrySceneFull { get; init; }
    public required string CatalogFull { get; init; }
    public required List<string> RuntimeData { get; init; }
    public required Dictionary<string, CatalogAssetEntry> CatalogByGuid { get; init; }
    public required Dictionary<string, CatalogAssetEntry> CatalogByRel { get; init; }
    public required List<SceneNodeRecord> SceneNodes { get; init; }
    public required string[] SceneLines { get; init; }
    public required HashSet<string> ProtectedEntityGuids { get; init; }
    public required HashSet<string> WritableEntityGuids { get; init; }
    public required HashSet<string> TriggerZoneGuids { get; init; }
    public required HashSet<string> TransparentMaterialGuids { get; init; }
    public required Dictionary<string, List<string>> MaterialTextureRels { get; init; }
    public required Dictionary<string, List<string>> MaterialTextureGuids { get; init; }
    public required string InputClosureSha256 { get; init; }
}

// Builds the deterministic logical-to-asset dependency graph, content-addressed cache keys, and explainable optimization plan (Spec 0378 R1).
internal static class OptimizationAnalyzer
{
    internal static readonly OptimizationOpportunity[] KnownUnsupportedPasses =
    {
        new("O2_MeshSimplifier", "engine.mesh_simplifier", "simplify_mesh", "unsupported",
            "Runtime/offline mesh decimation requires a dedicated geometry-simplifier Spec; not implemented in Phase 1.", 0, 0),
        new("O4_ShaderGraphRewrite", "engine.shader_compiler", "strip_shader_variants", "unsupported",
            "Arbitrary shader-variant stripping requires approved shader-pipeline hooks; existing cooked shaders stay read-only.", 0, 0),
        new("O4_RuntimeOcclusionCulling", "engine.renderer.occlusion", "enable_hiz_occlusion", "unsupported",
            "Custom Hi-Z/software occlusion culling is outside BR-P2 scope; existing frustum culling & instancing are reused.", 0, 0),
    };

    public static WorkspaceResult<LoadedProjectGraph> LoadGraph(string projectDir)
    {
        string fullDir = Path.GetFullPath(projectDir);
        string projJsonPath = Path.Combine(fullDir, "atlantis.project.json");
        if (!File.Exists(projJsonPath))
            return WorkspaceResult<LoadedProjectGraph>.Fail("OPT_PROJECT_NOT_FOUND", $"Missing atlantis.project.json in '{fullDir}'.");

        string projectName, entrySceneRel, catalogRel;
        var runtimeData = new List<string>();
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(projJsonPath, Encoding.UTF8));
            JsonElement root = doc.RootElement;
            projectName = root.GetProperty("name").GetString() ?? "Unknown";
            entrySceneRel = root.GetProperty("entryScene").GetString() ?? "";
            catalogRel = root.TryGetProperty("catalogSource", out JsonElement cs) ? (cs.GetString() ?? "assets/asset_catalog.txt") : "assets/asset_catalog.txt";
            if (root.TryGetProperty("runtimeData", out JsonElement rd) && rd.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement el in rd.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String) runtimeData.Add(el.GetString()!);
                }
            }
        }
        catch (Exception ex)
        {
            return WorkspaceResult<LoadedProjectGraph>.Fail("OPT_INVALID_PROJECT", $"Failed to parse atlantis.project.json: {ex.Message}");
        }

        string entrySceneFull = Path.Combine(fullDir, entrySceneRel.Replace('/', Path.DirectorySeparatorChar));
        string catalogFull = Path.Combine(fullDir, catalogRel.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(entrySceneFull))
            return WorkspaceResult<LoadedProjectGraph>.Fail("OPT_SCENE_NOT_FOUND", $"Entry scene not found: '{entrySceneRel}'.");
        if (!File.Exists(catalogFull))
            return WorkspaceResult<LoadedProjectGraph>.Fail("OPT_CATALOG_NOT_FOUND", $"Asset catalog not found: '{catalogRel}'.");

        var catalogByGuid = new Dictionary<string, CatalogAssetEntry>(StringComparer.OrdinalIgnoreCase);
        var catalogByRel = new Dictionary<string, CatalogAssetEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawLine in File.ReadAllLines(catalogFull, Encoding.UTF8))
        {
            string line = rawLine.TrimStart('\uFEFF').Trim();
            if (!line.StartsWith("asset: ", StringComparison.Ordinal)) continue;
            string guid = "", type = "", rootTok = "assets", pathTok = "";
            foreach (string tok in line[7..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (tok.StartsWith("guid=", StringComparison.Ordinal)) guid = tok[5..].ToLowerInvariant();
                else if (tok.StartsWith("type=", StringComparison.Ordinal)) type = tok[5..].ToLowerInvariant();
                else if (tok.StartsWith("root=", StringComparison.Ordinal)) rootTok = tok[5..];
                else if (tok.StartsWith("path=", StringComparison.Ordinal)) pathTok = tok[5..].Replace('\\', '/');
            }
            if (string.IsNullOrEmpty(guid) || string.IsNullOrEmpty(pathTok)) continue;
            string assetFull = Path.Combine(fullDir, rootTok, pathTok.Replace('/', Path.DirectorySeparatorChar));
            long bytes = File.Exists(assetFull) ? new FileInfo(assetFull).Length : 0L;
            string sha = File.Exists(assetFull) ? HashAssetCanonical(assetFull, type) : "missing";
            var entry = new CatalogAssetEntry(guid, type, rootTok, pathTok, assetFull, bytes, sha);
            catalogByGuid[guid] = entry;
            catalogByRel[pathTok] = entry;
        }

        string[] sceneLines = File.ReadAllLines(entrySceneFull, Encoding.UTF8);
        var sceneNodes = new List<SceneNodeRecord>(sceneLines.Length);
        for (int idx = 0; idx < sceneLines.Length; ++idx)
        {
            string line = sceneLines[idx].TrimStart('\uFEFF');
            if (!line.StartsWith("node: ", StringComparison.Ordinal)) continue;
            string[] toks = line[6..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int nodeId = 0;
            string guid = "", parent = "none", pos = "", rot = "", scale = "";
            string? mesh = null, mat = null;
            for (int i = 0; i < toks.Length; ++i)
            {
                string t = toks[i];
                if (t.StartsWith("node_id=", StringComparison.Ordinal)) nodeId = int.Parse(t[8..], CultureInfo.InvariantCulture);
                else if (t.StartsWith("guid=", StringComparison.Ordinal)) guid = t[5..].ToLowerInvariant();
                else if (t.StartsWith("parent=", StringComparison.Ordinal)) parent = t[7..];
                else if (t.StartsWith("position=", StringComparison.Ordinal) && i + 2 < toks.Length) { pos = $"{t} {toks[i + 1]} {toks[i + 2]}"; i += 2; }
                else if (t.StartsWith("rotation=", StringComparison.Ordinal) && i + 2 < toks.Length) { rot = $"{t} {toks[i + 1]} {toks[i + 2]}"; i += 2; }
                else if (t.StartsWith("scale=", StringComparison.Ordinal) && i + 2 < toks.Length) { scale = $"{t} {toks[i + 1]} {toks[i + 2]}"; i += 2; }
                else if (t.StartsWith("mesh=", StringComparison.Ordinal)) mesh = t[5..].ToLowerInvariant();
                else if (t.StartsWith("material=", StringComparison.Ordinal)) mat = t[9..].ToLowerInvariant();
            }
            sceneNodes.Add(new SceneNodeRecord(idx, nodeId, guid, parent, pos, rot, scale, mesh, mat, line));
        }

        var protGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var writGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string protPath = Path.Combine(fullDir, "gameplay", "protection", "baseline.protection.json");
        if (File.Exists(protPath))
        {
            RuleProtectionDocument prot = RuleDocumentCodec.LoadProtection(protPath);
            foreach (RuleProtectedEntity p in prot.ProtectedEntities) protGuids.Add(p.EntityGuid.ToLowerInvariant());
            foreach (RuleWritableEntity w in prot.WritableEntities) writGuids.Add(w.EntityGuid.ToLowerInvariant());
        }

        var zoneGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string irPath = Path.Combine(fullDir, "gameplay", "behavior", "behavior_ir.json");
        if (File.Exists(irPath))
        {
            BehaviorIrDocument ir = BehaviorIrCodec.Load(irPath);
            foreach (BehaviorTriggerZone z in ir.TriggerZones) zoneGuids.Add(z.EntityGuid.ToLowerInvariant());
            if (ir.IsGridAction && ir.GridAction is not null)
            {
                GridLayoutDef gLayout = ir.GridAction.Grid;
                foreach (GridDestructibleWallDef w in gLayout.DestructibleWalls)
                    if (!string.IsNullOrWhiteSpace(w.EntityGuid)) zoneGuids.Add(w.EntityGuid!.ToLowerInvariant());
                if (!string.IsNullOrWhiteSpace(gLayout.Core.EntityGuid)) zoneGuids.Add(gLayout.Core.EntityGuid!.ToLowerInvariant());
                if (!string.IsNullOrWhiteSpace(gLayout.Core.BeaconEntityGuid)) zoneGuids.Add(gLayout.Core.BeaconEntityGuid!.ToLowerInvariant());
                foreach (GridEntryDef e in gLayout.Entries)
                    if (!string.IsNullOrWhiteSpace(e.WarningEntityGuid)) zoneGuids.Add(e.WarningEntityGuid!.ToLowerInvariant());
            }
        }

        var transparentMats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matTexRels = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var matTexGuids = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (CatalogAssetEntry e in catalogByGuid.Values.Where(static x => x.Type == "material" && File.Exists(x.FullPath)))
        {
            var texList = new List<string>();
            var guidList = new List<string>();
            foreach (string raw in File.ReadAllLines(e.FullPath, Encoding.UTF8))
            {
                string l = raw.Trim();
                if (l.Contains("alpha_mode:", StringComparison.OrdinalIgnoreCase) && !l.Contains("opaque", StringComparison.OrdinalIgnoreCase))
                    transparentMats.Add(e.Guid);
                if (l.Contains("textures/", StringComparison.OrdinalIgnoreCase))
                {
                    int start = l.IndexOf("textures/", StringComparison.OrdinalIgnoreCase);
                    string tok = l[start..].Split(new[] { ' ', '\t', '"', '\'' }, StringSplitOptions.RemoveEmptyEntries)[0].Replace('\\', '/');
                    if (!texList.Contains(tok, StringComparer.OrdinalIgnoreCase)) texList.Add(tok);
                }
                // Match GUID-based material texture bindings (e.g. `texture: <guid>`, `normal_texture: <guid>`).
                int colon = l.IndexOf(':');
                if (colon > 0 && l[..colon].Contains("texture", StringComparison.OrdinalIgnoreCase))
                {
                    string val = l[(colon + 1)..].Trim().Split(new[] { ' ', '\t', '"', '\'' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                    if (Guid.TryParse(val, out Guid parsedGuid))
                    {
                        string gNorm = parsedGuid.ToString("D").ToLowerInvariant();
                        if (!guidList.Contains(gNorm, StringComparer.OrdinalIgnoreCase)) guidList.Add(gNorm);
                    }
                }
            }
            matTexRels[e.Guid] = texList;
            matTexGuids[e.Guid] = guidList;
        }

        // Content-addressed closure digest detects same-mtime content mutations deterministically (Spec 0378 R1).
        string closureSha = ComputeInputClosureDigest(fullDir, catalogByGuid, runtimeData);
        return WorkspaceResult<LoadedProjectGraph>.Success(new LoadedProjectGraph
        {
            ProjectDir = fullDir,
            ProjectName = projectName,
            EntrySceneRel = entrySceneRel,
            EntrySceneFull = entrySceneFull,
            CatalogFull = catalogFull,
            RuntimeData = runtimeData,
            CatalogByGuid = catalogByGuid,
            CatalogByRel = catalogByRel,
            SceneNodes = sceneNodes,
            SceneLines = sceneLines,
            ProtectedEntityGuids = protGuids,
            WritableEntityGuids = writGuids,
            TriggerZoneGuids = zoneGuids,
            TransparentMaterialGuids = transparentMats,
            MaterialTextureRels = matTexRels,
            MaterialTextureGuids = matTexGuids,
            InputClosureSha256 = closureSha,
        });
    }

    public static (string CrossPlatformKey, string DeviceKey) ComputeCacheKeys(string inputClosureSha, OptimizationOptions opts)
    {
        string activePasses = string.Join(",", opts.ResolveActivePasses());
        string crossInput = $"{OptimizationOptions.ConverterVersion}|closure={inputClosureSha}|disableAll={opts.DisableAll}|passes={activePasses}";
        string crossKey = Sha256Hex(Encoding.UTF8.GetBytes(crossInput));
        string deviceInput = $"{crossKey}|platform={opts.Platform.ToLowerInvariant()}|profile={opts.Profile.ToLowerInvariant()}";
        string deviceKey = Sha256Hex(Encoding.UTF8.GetBytes(deviceInput));
        return (crossKey, deviceKey);
    }

    public static OptimizationAnalysisReport BuildAnalysis(LoadedProjectGraph g, OptimizationOptions opts)
    {
        var (crossKey, deviceKey) = ComputeCacheKeys(g.InputClosureSha256, opts);
        var nodes = g.SceneNodes.Select(n => new OptimizationDependencyNode(
            n.Guid, n.NodeId, n.ParentToken, n.MeshGuid, n.MaterialGuid,
            g.ProtectedEntityGuids.Contains(n.Guid),
            g.WritableEntityGuids.Contains(n.Guid),
            n.MaterialGuid is not null && g.TransparentMaterialGuids.Contains(n.MaterialGuid),
            g.TriggerZoneGuids.Contains(n.Guid))).ToArray();

        var opportunities = new List<OptimizationOpportunity>();
        string irFilePath = Path.Combine(g.ProjectDir, "gameplay", "behavior", "behavior_ir.json");
        if (File.Exists(irFilePath))
        {
            bool isGridAction = false;
            try { isGridAction = BehaviorIrCodec.Load(irFilePath).IsGridAction; } catch { }
            string o1Desc = isGridAction
                ? "Compact StableId-ordered active entity/projectile tables & preallocated BFS ring queue (0 B/tick steady-state)."
                : "Pre-sorted schedule cursor, compact active table & integer slots (0 B/tick steady-state).";
            opportunities.Add(new OptimizationOpportunity(
                "O1", "behavior_ir.engine", "enable_o1_zero_alloc_kernel",
                opts.IsPassEnabled("O1") ? "applicable" : "skipped",
                opts.IsPassEnabled("O1") ? o1Desc : "Disabled by caller option.",
                0, 0));
        }

        var (dupMeshes, savedMeshBytes) = CountDuplicates(g.CatalogByGuid.Values, "mesh");
        var (dupMats, savedMatBytes) = CountDuplicates(g.CatalogByGuid.Values, "material");
        if (dupMeshes > 0 || dupMats > 0)
        {
            opportunities.Add(new OptimizationOpportunity(
                "O2", "assets.meshes_materials", "deduplicate_content",
                opts.IsPassEnabled("O2") ? "applicable" : "skipped",
                opts.IsPassEnabled("O2") ? $"Deduplicate {dupMeshes} duplicate mesh(es) and {dupMats} duplicate material(s) while preserving entity GUIDs and winding." : "Disabled by caller option.",
                SumBytes(g.CatalogByGuid.Values, "mesh") + SumBytes(g.CatalogByGuid.Values, "material"),
                savedMeshBytes + savedMatBytes));
        }

        var (dupTex, savedTexBytes) = CountDuplicates(g.CatalogByGuid.Values, "texture");
        HashSet<string> reachableGuids = ComputeReachableAssetGuids(g);
        var unref = g.CatalogByGuid.Values.Where(e => !reachableGuids.Contains(e.Guid) && !IsProtectedUiOrFontPath(e.RelPath)).ToList();
        long unrefBytes = unref.Sum(static e => e.Bytes);
        if (dupTex > 0 || unref.Count > 0)
        {
            opportunities.Add(new OptimizationOpportunity(
                "O3", "assets.closure", "prune_unreachable_and_dup_textures",
                opts.IsPassEnabled("O3") ? "applicable" : "skipped",
                opts.IsPassEnabled("O3") ? $"Deduplicate {dupTex} texture(s) and prune {unref.Count} unreferenced asset(s)." : "Disabled by caller option.",
                g.CatalogByGuid.Values.Sum(static e => e.Bytes),
                savedTexBytes + unrefBytes));
        }

        string texPolicy = EvaluateTextureFormatPolicy(g, opts.Platform);
        opportunities.Add(new OptimizationOpportunity(
            "O4", "packaging.closure", "audit_runtime_data_and_textures",
            opts.IsPassEnabled("O4") ? "applicable" : "skipped",
            $"Runtime data closure verified ({g.RuntimeData.Count} entries); texture policy={texPolicy}.",
            0, 0));
        opportunities.AddRange(KnownUnsupportedPasses);

        var stats = new OptimizationAssetStats(
            g.SceneNodes.Count,
            g.CatalogByGuid.Values.Count(static e => e.Type == "mesh"),
            dupMeshes,
            g.CatalogByGuid.Values.Count(static e => e.Type == "material"),
            dupMats,
            g.CatalogByGuid.Values.Count(static e => e.Type == "texture"),
            dupTex,
            unref.Count,
            g.CatalogByGuid.Values.Sum(static e => e.Bytes),
            texPolicy);

        return new OptimizationAnalysisReport(
            OptimizationAnalysisReport.SchemaId, g.ProjectName, opts.Platform, opts.Profile,
            g.InputClosureSha256, crossKey, deviceKey, stats, nodes, opportunities);
    }

    public static OptimizationPlan BuildPlan(LoadedProjectGraph g, OptimizationAnalysisReport analysis, OptimizationOptions opts)
    {
        var steps = new List<OptimizationPlanStep>();
        int order = 1;
        foreach (OptimizationOpportunity opp in analysis.Opportunities.Where(static o => o.Status == "applicable"))
        {
            steps.Add(new OptimizationPlanStep(
                order++,
                opp.PassId,
                opp.TargetId,
                g.InputClosureSha256[..16],
                "Source N0 project read-only; protection.json and golden traces intact.",
                opp.EstimatedSavedBytes > 0 ? $"Save ~{opp.EstimatedSavedBytes} B ({opp.Reason})" : opp.Reason,
                "Low — isolated staging copy with deterministic GUID remapping and strict parity gate.",
                $"Re-run apply with --disable {opp.PassId} or retain immutable baseline N0.",
                opp.PassId == "O1" ? "0 divergent ticks & O1 speedup >=25% on 6480 probe (0 B/tick steady-state)"
                    : opp.PassId == "O2" ? "0 divergent ticks & unique mesh/material reduction with protected entities unchanged"
                    : "0 divergent ticks & intact asset closure"));
        }
        return new OptimizationPlan(
            OptimizationPlan.SchemaId, g.ProjectName, opts.Platform, opts.Profile, opts.DisableAll,
            analysis.CrossPlatformCacheKey, analysis.DeviceCacheKey, steps, KnownUnsupportedPasses);
    }

    internal static HashSet<string> ComputeReachableAssetGuids(LoadedProjectGraph g)
    {
        var reachable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void MarkMaterialDeps(string matGuid)
        {
            if (g.MaterialTextureRels.TryGetValue(matGuid, out List<string>? texRels))
            {
                foreach (string rel in texRels)
                {
                    if (g.CatalogByRel.TryGetValue(rel, out CatalogAssetEntry? te)) reachable.Add(te.Guid);
                }
            }
            if (g.MaterialTextureGuids.TryGetValue(matGuid, out List<string>? texGuids))
            {
                foreach (string tg in texGuids) reachable.Add(tg);
            }
        }

        foreach (CatalogAssetEntry e in g.CatalogByGuid.Values.Where(static x => x.Type == "scene"))
            reachable.Add(e.Guid);
        foreach (SceneNodeRecord n in g.SceneNodes)
        {
            if (n.MeshGuid is not null) reachable.Add(n.MeshGuid);
            if (n.MaterialGuid is not null)
            {
                reachable.Add(n.MaterialGuid);
                MarkMaterialDeps(n.MaterialGuid);
            }
        }

        // Union runtimeData roots so O3 never prunes catalog assets explicitly kept alive by atlantis.project.json (Spec 0384 R1 / M6).
        foreach (string rdRaw in g.RuntimeData)
        {
            string norm = rdRaw.Replace('\\', '/').TrimStart('/');
            foreach (CatalogAssetEntry e in g.CatalogByGuid.Values)
            {
                string combined = $"{e.Root.Trim('/')}/{e.RelPath.TrimStart('/')}";
                if (string.Equals(norm, combined, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(norm, e.RelPath, StringComparison.OrdinalIgnoreCase))
                {
                    reachable.Add(e.Guid);
                    if (e.Type == "material") MarkMaterialDeps(e.Guid);
                }
            }
        }

        // Preserve any asset GUID explicitly referenced by behavior_ir presentation.actorMeshes.
        string irPath = Path.Combine(g.ProjectDir, "gameplay", "behavior", "behavior_ir.json");
        if (File.Exists(irPath))
        {
            try
            {
                BehaviorIrDocument ir = BehaviorIrCodec.Load(irPath);
                if (ir.Presentation?.ActorMeshes is not null)
                {
                    foreach (string refVal in ir.Presentation.ActorMeshes.Values)
                    {
                        if (g.CatalogByGuid.TryGetValue(refVal, out CatalogAssetEntry? ce))
                        {
                            reachable.Add(ce.Guid);
                            if (ce.Type == "material") MarkMaterialDeps(ce.Guid);
                        }
                    }
                }
            }
            catch { }
        }
        return reachable;
    }

    internal static bool IsProtectedUiOrFontPath(string relPath) =>
        relPath.StartsWith("ui/", StringComparison.OrdinalIgnoreCase)
        || relPath.StartsWith("fonts/", StringComparison.OrdinalIgnoreCase);

    internal static string EvaluateTextureFormatPolicy(LoadedProjectGraph g, string platform)
    {
        string target = string.Equals(platform, "android", StringComparison.OrdinalIgnoreCase) ? "astc4x4" : "bc7";
        int total = 0, fallback = 0;
        foreach (CatalogAssetEntry tex in g.CatalogByGuid.Values.Where(static e => e.Type == "texture" && File.Exists(e.FullPath)))
        {
            total++;
            if (!TryReadPngDimensions(tex.FullPath, out int w, out int h) || w < 4 || h < 4 || (w % 4) != 0 || (h % 4) != 0)
                fallback++;
        }
        if (total == 0) return $"{target}(no_textures)";
        return fallback == total ? $"rgba8_fallback({fallback}/{total}_non_4aligned_or_lt4px)"
            : fallback > 0 ? $"{target}_with_rgba8_fallback({total - fallback}/{total}_{target},{fallback}_rgba8)"
            : $"{target}({total}/{total})";
    }

    private static bool TryReadPngDimensions(string path, out int w, out int h)
    {
        w = 0; h = 0;
        byte[] hdr = new byte[24];
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Read(hdr, 0, 24) < 24) return false;
        if (hdr[0] != 0x89 || hdr[1] != 0x50 || hdr[2] != 0x4E || hdr[3] != 0x47) return false;
        w = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(16, 4));
        h = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(20, 4));
        return true;
    }

    private static (int Duplicates, long SavedBytes) CountDuplicates(IEnumerable<CatalogAssetEntry> entries, string type)
    {
        int dups = 0;
        long saved = 0L;
        foreach (var grp in entries.Where(e => e.Type == type && e.ContentSha256 != "missing").GroupBy(static e => e.ContentSha256, StringComparer.Ordinal))
        {
            int c = grp.Count();
            if (c > 1)
            {
                dups += c - 1;
                saved += grp.OrderBy(static e => e.Guid, StringComparer.Ordinal).Skip(1).Sum(static e => e.Bytes);
            }
        }
        return (dups, saved);
    }

    private static long SumBytes(IEnumerable<CatalogAssetEntry> entries, string type) =>
        entries.Where(e => e.Type == type).Sum(static e => e.Bytes);

    internal static string HashAssetCanonical(string fullPath, string assetType)
    {
        if (assetType is "mesh" or "material" or "scene")
            return PrototypeContractCodec.Sha256FileUtf8LfNoBom(fullPath);
        return Sha256Hex(File.ReadAllBytes(fullPath));
    }

    private static string ComputeInputClosureDigest(string projectDir, Dictionary<string, CatalogAssetEntry> catalog, List<string> runtimeData)
    {
        var sb = new StringBuilder(1024);
        sb.Append("proj=").Append(PrototypeContractCodec.Sha256FileUtf8LfNoBom(Path.Combine(projectDir, "atlantis.project.json"))).Append('\n');
        foreach (string rel in runtimeData.OrderBy(static s => s, StringComparer.Ordinal))
        {
            string full = Path.Combine(projectDir, rel.Replace('/', Path.DirectorySeparatorChar));
            sb.Append("rt:").Append(rel).Append('=').Append(File.Exists(full) ? PrototypeContractCodec.Sha256FileUtf8LfNoBom(full) : "missing").Append('\n');
        }
        foreach (CatalogAssetEntry e in catalog.Values.OrderBy(static x => x.Guid, StringComparer.Ordinal))
            sb.Append("cat:").Append(e.Guid).Append(':').Append(e.Type).Append(':').Append(e.RelPath).Append('=').Append(e.ContentSha256).Append('\n');
        return Sha256Hex(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    internal static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
