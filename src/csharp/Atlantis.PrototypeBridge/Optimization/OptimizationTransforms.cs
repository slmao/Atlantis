using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Atlantis.PrototypeBridge.Optimization;

// Deterministic, lossless O2 geometry/material deduplication and O3 reachability closure pruning operating strictly on staging copies (Spec 0378 R2).
internal static class OptimizationTransforms
{
    public static void ApplyO2GeometryAndMaterialDedup(
        LoadedProjectGraph graph,
        List<OptimizationRemapEntry> remaps,
        List<string> prunedFiles)
    {
        var meshRemap = BuildCanonicalRemap(graph.CatalogByGuid.Values, "mesh");
        var matRemap = BuildCanonicalRemap(graph.CatalogByGuid.Values, "material");
        if (meshRemap.Count == 0 && matRemap.Count == 0) return;

        // Rewrite mesh=/material= references in .scene.txt while leaving all entity GUIDs, parent IDs, TRS, and cameras verbatim.
        string[] lines = (string[])graph.SceneLines.Clone();
        bool sceneChanged = false;
        for (int i = 0; i < lines.Length; ++i)
        {
            string line = lines[i];
            if (!line.StartsWith("node: ", StringComparison.Ordinal)) continue;
            string updated = RewriteSceneLineRefs(line, meshRemap, matRemap);
            if (!string.Equals(updated, line, StringComparison.Ordinal))
            {
                lines[i] = updated;
                sceneChanged = true;
            }
        }
        if (sceneChanged)
            PrototypeSceneIngestor.WriteUtf8Lf(graph.EntrySceneFull, string.Join("\n", lines) + "\n");

        foreach (var kv in meshRemap.OrderBy(static x => x.Key, StringComparer.Ordinal))
        {
            CatalogAssetEntry src = graph.CatalogByGuid[kv.Key];
            CatalogAssetEntry dst = graph.CatalogByGuid[kv.Value];
            remaps.Add(new OptimizationRemapEntry("O2", "mesh", src.Guid, dst.Guid, src.RelPath, dst.RelPath, src.Bytes, "Identical canonical mesh content hash."));
            DeleteAssetFileIfPresent(src, prunedFiles);
            graph.CatalogByGuid.Remove(src.Guid);
            graph.CatalogByRel.Remove(src.RelPath);
        }
        foreach (var kv in matRemap.OrderBy(static x => x.Key, StringComparer.Ordinal))
        {
            CatalogAssetEntry src = graph.CatalogByGuid[kv.Key];
            CatalogAssetEntry dst = graph.CatalogByGuid[kv.Value];
            remaps.Add(new OptimizationRemapEntry("O2", "material", src.Guid, dst.Guid, src.RelPath, dst.RelPath, src.Bytes, "Identical canonical material content hash."));
            DeleteAssetFileIfPresent(src, prunedFiles);
            graph.CatalogByGuid.Remove(src.Guid);
            graph.CatalogByRel.Remove(src.RelPath);
        }

        RewriteAssetCatalog(graph.CatalogFull, graph.CatalogByGuid.Values);
    }

    public static void ApplyO3AssetAndTextureClosurePruning(
        LoadedProjectGraph graph,
        List<OptimizationRemapEntry> remaps,
        List<string> prunedFiles)
    {
        // Step 1: Deduplicate identical non-UI/non-font textures by exact file SHA-256 and rewrite .material.txt texture paths.
        var eligibleTex = graph.CatalogByGuid.Values.Where(static e => e.Type == "texture" && !OptimizationAnalyzer.IsProtectedUiOrFontPath(e.RelPath)).ToList();
        var texRemap = BuildCanonicalRemap(eligibleTex, "texture");
        if (texRemap.Count > 0)
        {
            var pathRemap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in texRemap)
                pathRemap[graph.CatalogByGuid[kv.Key].RelPath] = graph.CatalogByGuid[kv.Value].RelPath;

            foreach (CatalogAssetEntry mat in graph.CatalogByGuid.Values.Where(static e => e.Type == "material" && File.Exists(e.FullPath)))
            {
                string raw = File.ReadAllText(mat.FullPath, Encoding.UTF8);
                string updated = raw;
                foreach (var gr in texRemap.OrderBy(static x => x.Key, StringComparer.Ordinal))
                    updated = updated.Replace(gr.Key, gr.Value, StringComparison.OrdinalIgnoreCase);
                foreach (var pr in pathRemap.OrderByDescending(static x => x.Key.Length))
                    updated = updated.Replace(pr.Key, pr.Value, StringComparison.OrdinalIgnoreCase);
                if (!string.Equals(updated, raw, StringComparison.Ordinal))
                    PrototypeSceneIngestor.WriteUtf8Lf(mat.FullPath, updated.Replace("\r\n", "\n"));
            }

            foreach (var kv in texRemap.OrderBy(static x => x.Key, StringComparer.Ordinal))
            {
                CatalogAssetEntry src = graph.CatalogByGuid[kv.Key];
                CatalogAssetEntry dst = graph.CatalogByGuid[kv.Value];
                remaps.Add(new OptimizationRemapEntry("O3", "texture", src.Guid, dst.Guid, src.RelPath, dst.RelPath, src.Bytes, "Identical texture content SHA-256."));
                DeleteAssetFileIfPresent(src, prunedFiles);
                graph.CatalogByGuid.Remove(src.Guid);
                graph.CatalogByRel.Remove(src.RelPath);
            }
        }

        // Step 2: Re-load updated graph references and prune provably unreferenced non-UI/non-font assets.
        var reloadedRes = OptimizationAnalyzer.LoadGraph(graph.ProjectDir);
        if (!reloadedRes.Ok) return;
        LoadedProjectGraph fresh = reloadedRes.Data!;
        HashSet<string> reachable = OptimizationAnalyzer.ComputeReachableAssetGuids(fresh);

        bool catalogChanged = texRemap.Count > 0;
        foreach (CatalogAssetEntry e in fresh.CatalogByGuid.Values.OrderBy(static x => x.Guid, StringComparer.Ordinal).ToList())
        {
            if (reachable.Contains(e.Guid) || OptimizationAnalyzer.IsProtectedUiOrFontPath(e.RelPath)) continue;
            remaps.Add(new OptimizationRemapEntry("O3", e.Type, e.Guid, "pruned", e.RelPath, "pruned", e.Bytes, "Unreferenced by scene, behavior IR, or live materials."));
            DeleteAssetFileIfPresent(e, prunedFiles);
            fresh.CatalogByGuid.Remove(e.Guid);
            catalogChanged = true;
        }
        if (catalogChanged)
            RewriteAssetCatalog(fresh.CatalogFull, fresh.CatalogByGuid.Values);
    }

    private static Dictionary<string, string> BuildCanonicalRemap(IEnumerable<CatalogAssetEntry> entries, string type)
    {
        var remap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var grp in entries.Where(e => e.Type == type && e.ContentSha256 != "missing").GroupBy(static e => e.ContentSha256, StringComparer.Ordinal))
        {
            var ordered = grp.OrderBy(static e => e.Guid, StringComparer.Ordinal).ToList();
            if (ordered.Count <= 1) continue;
            string canonical = ordered[0].Guid;
            for (int i = 1; i < ordered.Count; ++i)
                remap[ordered[i].Guid] = canonical;
        }
        return remap;
    }

    private static string RewriteSceneLineRefs(string line, Dictionary<string, string> meshRemap, Dictionary<string, string> matRemap)
    {
        string[] toks = line.Split(' ');
        bool changed = false;
        for (int i = 0; i < toks.Length; ++i)
        {
            if (toks[i].StartsWith("mesh=", StringComparison.Ordinal))
            {
                string g = toks[i][5..].ToLowerInvariant();
                if (meshRemap.TryGetValue(g, out string? canon)) { toks[i] = "mesh=" + canon; changed = true; }
            }
            else if (toks[i].StartsWith("material=", StringComparison.Ordinal))
            {
                string g = toks[i][9..].ToLowerInvariant();
                if (matRemap.TryGetValue(g, out string? canon)) { toks[i] = "material=" + canon; changed = true; }
            }
        }
        return changed ? string.Join(' ', toks) : line;
    }

    private static void DeleteAssetFileIfPresent(CatalogAssetEntry e, List<string> prunedFiles)
    {
        if (File.Exists(e.FullPath))
        {
            File.Delete(e.FullPath);
            prunedFiles.Add($"{e.Root}/{e.RelPath}");
        }
    }

    internal static void RewriteAssetCatalog(string catalogFull, IEnumerable<CatalogAssetEntry> entries)
    {
        var sorted = entries.OrderBy(static e => e.Type, StringComparer.Ordinal).ThenBy(static e => e.RelPath, StringComparer.Ordinal).ToList();
        var sb = new StringBuilder(sorted.Count * 96 + 64);
        sb.Append("atlantis_asset_catalog_source_version: 1\n");
        sb.Append("entry_count: ").Append(sorted.Count).Append('\n');
        foreach (CatalogAssetEntry e in sorted)
        {
            sb.Append("asset: guid=").Append(e.Guid)
              .Append(" type=").Append(e.Type)
              .Append(" root=").Append(e.Root)
              .Append(" path=").Append(e.RelPath).Append('\n');
        }
        PrototypeSceneIngestor.WriteUtf8Lf(catalogFull, sb.ToString());
    }
}
