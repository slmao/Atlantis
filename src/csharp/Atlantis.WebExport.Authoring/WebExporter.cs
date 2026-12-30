using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlantis.Experiment.Authoring;
using Atlantis.Gameplay;

namespace Atlantis.WebExport.Authoring;

// Deterministic pure-managed exporter producing glTF 2.0 (PBR materials, textures, skins, animations), object_map.json, diff_overlay.json, and Three.js viewer.
public static class WebExporter
{
    private static readonly JsonSerializerOptions CanonicalJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static WorkspaceResult<WebExportReport> ExportFromWorkspace(ExperimentWorkspace workspace, WebExportOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.OutputDir))
            return WorkspaceResult<WebExportReport>.Fail("EX_INVALID_ARGS", "OutputDir is required.", "outDir");

        if (IsProtectedWorkspacePath(workspace.WorkspaceRoot, options.OutputDir))
            return WorkspaceResult<WebExportReport>.Fail("EX_PROTECTED_OUTPUT_PATH",
                $"Refusing to write web bundle inside protected workspace internals: '{options.OutputDir}'.", "outDir");

        var resolved = workspace.ResolveSnapshotForExport(options.Version, options.CandidateId);
        if (!resolved.Ok)
            return WorkspaceResult<WebExportReport>.Fail(resolved.Code, resolved.Message, resolved.FieldPath);

        WorkspaceSnapshotContext ctx = resolved.Data!;
        WorkspaceSnapshotContext? compareCtx = null;
        int? compareVer = options.CompareBaseVersion ?? (ctx.CandidateId is not null ? ctx.BaseVersion : null);
        if (compareVer.HasValue)
        {
            var baseRes = workspace.ResolveSnapshotForExport(version: compareVer.Value);
            if (!baseRes.Ok)
                return WorkspaceResult<WebExportReport>.Fail(baseRes.Code, baseRes.Message, "compareBaseVersion");
            compareCtx = baseRes.Data;
        }

        return ExportSnapshotCore(
            ctx.SourceKind,
            ctx.SnapshotDir,
            ctx.Manifest.SceneRelativePath,
            ctx.Manifest.ProtectionRelativePath,
            ctx.Manifest.ComponentsRelativePath,
            ctx.Manifest.WaveRelativePath,
            ctx.BaseVersion,
            ctx.CandidateId,
            ctx.ContentDigest,
            ctx.SceneSha256,
            ctx.ProtectionSha256,
            ctx.ComponentsSha256,
            ctx.WaveSha256,
            compareCtx,
            options);
    }

    // Reuses the authoritative exporter metadata & diff builder purely in memory for desktop editor preview (< 20 ms).
    public static WorkspaceResult<WebSnapshotInspection> InspectWorkspaceSnapshot(
        ExperimentWorkspace workspace,
        int? version = null,
        string? candidateId = null,
        int? compareBaseVersion = null)
    {
        var resolved = workspace.ResolveSnapshotForExport(version, candidateId);
        if (!resolved.Ok)
            return WorkspaceResult<WebSnapshotInspection>.Fail(resolved.Code, resolved.Message, resolved.FieldPath);

        WorkspaceSnapshotContext ctx = resolved.Data!;
        WorkspaceSnapshotContext? compareCtx = null;
        int? compareVer = compareBaseVersion ?? (ctx.CandidateId is not null ? ctx.BaseVersion : null);
        if (compareVer.HasValue)
        {
            var baseRes = workspace.ResolveSnapshotForExport(version: compareVer.Value);
            if (!baseRes.Ok)
                return WorkspaceResult<WebSnapshotInspection>.Fail(baseRes.Code, baseRes.Message, "compareBaseVersion");
            compareCtx = baseRes.Data;
        }

        try
        {
            SceneSourceDocument scene = SceneSourceDocument.Load(Path.Combine(ctx.SnapshotDir, ctx.Manifest.SceneRelativePath));
            ProtectionDocument? prot = File.Exists(Path.Combine(ctx.SnapshotDir, ctx.Manifest.ProtectionRelativePath))
                ? WavePatchValidator.LoadProtection(Path.Combine(ctx.SnapshotDir, ctx.Manifest.ProtectionRelativePath))
                : null;
            WaveDocument? waves = File.Exists(Path.Combine(ctx.SnapshotDir, ctx.Manifest.WaveRelativePath))
                ? WavePatchValidator.LoadWaves(Path.Combine(ctx.SnapshotDir, ctx.Manifest.WaveRelativePath))
                : null;
            Dictionary<string, List<WebComponentSnapshot>> compsByGuid = File.Exists(Path.Combine(ctx.SnapshotDir, ctx.Manifest.ComponentsRelativePath))
                ? LoadComponentsByEntity(Path.Combine(ctx.SnapshotDir, ctx.Manifest.ComponentsRelativePath))
                : new Dictionary<string, List<WebComponentSnapshot>>(StringComparer.OrdinalIgnoreCase);

            List<SceneNodeView> orderedNodes = scene.Nodes.OrderBy(static n => n.NodeId).ToList();
            var (nodeMapRecords, nodeMetaByGuid, lockedCount, writableCount) = BuildNodeMetadata(scene, orderedNodes, prot, compsByGuid, null);

            var objectMap = new WebObjectMapDocument(
                WebObjectMapDocument.SchemaId,
                prot?.SceneGuid,
                scene.ActiveCameraNodeId,
                new WebObjectMapProvenance(
                    ctx.SourceKind, ctx.BaseVersion, ctx.CandidateId, ctx.ContentDigest,
                    ctx.SceneSha256, ctx.ProtectionSha256, ctx.ComponentsSha256, ctx.WaveSha256, "", ""),
                nodeMapRecords);

            WebDiffOverlayDocument? diffDoc = compareCtx is not null
                ? BuildDiffOverlay(compareCtx, scene, orderedNodes, prot, waves, nodeMetaByGuid, ctx.ContentDigest)
                : null;

            return WorkspaceResult<WebSnapshotInspection>.Success(new WebSnapshotInspection(objectMap, diffDoc, lockedCount, writableCount));
        }
        catch (Exception ex)
        {
            return WorkspaceResult<WebSnapshotInspection>.Fail("EX_WEB_INSPECT_FAILED", ex.Message);
        }
    }

    public static WorkspaceResult<WebExportReport> ExportFromProjectDir(string projectDir, WebExportOptions options)
    {
        string root = Path.GetFullPath(projectDir);
        if (!Directory.Exists(root))
            return WorkspaceResult<WebExportReport>.Fail("EX_INVALID_SOURCE", $"Project directory '{root}' does not exist.");

        string sceneRel = !string.IsNullOrWhiteSpace(options.SceneRelativePath)
            ? options.SceneRelativePath.Replace('\\', '/')
            : (FindFirstRelative(root, "assets/scenes", "*.scene.txt") ?? "assets/scenes/tidefront_level.scene.txt");
        if (!File.Exists(Path.Combine(root, sceneRel)))
            return WorkspaceResult<WebExportReport>.Fail("EX_INVALID_SOURCE", $"Scene file '{sceneRel}' not found under '{root}'.");

        string? protRel = FindFirstRelative(root, "gameplay/protection", "*.protection.json");
        string? compRel = FindFirstRelative(root, "gameplay/scenes", "*.components.json");
        string? waveRel = FindFirstRelative(root, "gameplay/waves", "baseline.waves.json")
            ?? FindFirstRelative(root, "gameplay/waves", "*.waves.json")
            ?? FindFirstRelative(root, "gameplay/schedules", "*.schedule.json");

        string sceneSha = Sha256File(Path.Combine(root, sceneRel));
        string? protSha = protRel is not null ? Sha256File(Path.Combine(root, protRel)) : null;
        string? compSha = compRel is not null ? Sha256File(Path.Combine(root, compRel)) : null;
        string? waveSha = waveRel is not null ? Sha256File(Path.Combine(root, waveRel)) : null;
        string contentDigest = Sha256Text($"{waveSha ?? ""}|{sceneSha}|{compSha ?? ""}|{protSha ?? ""}");

        return ExportSnapshotCore(
            "project_dir", root, sceneRel, protRel, compRel, waveRel,
            null, null, contentDigest, sceneSha, protSha, compSha, waveSha,
            compareCtx: null, options);
    }

    // Prevents MCP or CLI export from clobbering immutable workspace snapshots, candidates, or ledger state.
    public static bool IsProtectedWorkspacePath(string workspaceRoot, string candidateOutDir)
    {
        string wsFull = TrimTrailingSep(Path.GetFullPath(workspaceRoot));
        string outFull = TrimTrailingSep(Path.GetFullPath(candidateOutDir));
        if (string.Equals(wsFull, outFull, StringComparison.OrdinalIgnoreCase)) return true;
        if (!outFull.StartsWith(wsFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;

        string rel = Path.GetRelativePath(wsFull, outFull).Replace('\\', '/');
        string top = rel.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        return top.Equals("versions", StringComparison.OrdinalIgnoreCase)
            || top.Equals("candidates", StringComparison.OrdinalIgnoreCase)
            || top.Equals("ledger.jsonl", StringComparison.OrdinalIgnoreCase)
            || top.Equals("workspace_manifest.json", StringComparison.OrdinalIgnoreCase)
            || top.Equals("active_version.json", StringComparison.OrdinalIgnoreCase)
            || top.Equals("workspace.lock", StringComparison.OrdinalIgnoreCase);
    }

    private static WorkspaceResult<WebExportReport> ExportSnapshotCore(
        string sourceKind,
        string snapshotDir,
        string sceneRel,
        string? protRel,
        string? compRel,
        string? waveRel,
        int? baseVersion,
        string? candidateId,
        string contentDigest,
        string sceneSha,
        string? protSha,
        string? compSha,
        string? waveSha,
        WorkspaceSnapshotContext? compareCtx,
        WebExportOptions options)
    {
        try
        {
            SceneSourceDocument scene = SceneSourceDocument.Load(Path.Combine(snapshotDir, sceneRel));
            ProtectionDocument? prot = protRel is not null && File.Exists(Path.Combine(snapshotDir, protRel))
                ? WavePatchValidator.LoadProtection(Path.Combine(snapshotDir, protRel))
                : null;
            WaveDocument? waves = waveRel is not null && File.Exists(Path.Combine(snapshotDir, waveRel))
                ? WavePatchValidator.LoadWaves(Path.Combine(snapshotDir, waveRel))
                : null;
            Dictionary<string, List<WebComponentSnapshot>> compsByGuid = compRel is not null && File.Exists(Path.Combine(snapshotDir, compRel))
                ? LoadComponentsByEntity(Path.Combine(snapshotDir, compRel))
                : new Dictionary<string, List<WebComponentSnapshot>>(StringComparer.OrdinalIgnoreCase);

            List<SceneNodeView> orderedNodes = scene.Nodes.OrderBy(static n => n.NodeId).ToList();
            var catalog = AssetCatalogMeshCodec.LoadCatalog(Path.Combine(snapshotDir, "assets", "asset_catalog.txt"));
            var meshes = new Dictionary<string, StaticMeshData>(StringComparer.OrdinalIgnoreCase);
            var materials = new Dictionary<string, WebMaterialDefinition>(StringComparer.OrdinalIgnoreCase);
            var warnings = new List<string>();
            var unresolvedGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Resolve static catalog meshes and .material.txt assets; collect any remaining derived gltf_import GUIDs.
            foreach (SceneNodeView n in orderedNodes)
            {
                if (!string.IsNullOrWhiteSpace(n.MeshGuid))
                {
                    string mg = n.MeshGuid.ToLowerInvariant();
                    if (!meshes.ContainsKey(mg))
                    {
                        if (catalog.TryGetValue(mg, out AssetCatalogEntry? entry) && string.Equals(entry.Type, "mesh", StringComparison.OrdinalIgnoreCase))
                            meshes[mg] = AssetCatalogMeshCodec.LoadMeshV3(mg, Path.Combine(snapshotDir, entry.Root, entry.RelativePath));
                        else
                            unresolvedGuids.Add(mg);
                    }
                }
                if (!string.IsNullOrWhiteSpace(n.MaterialGuid))
                {
                    string matG = n.MaterialGuid.ToLowerInvariant();
                    if (!materials.ContainsKey(matG))
                    {
                        if (catalog.TryGetValue(matG, out AssetCatalogEntry? mEntry) && string.Equals(mEntry.Type, "material", StringComparison.OrdinalIgnoreCase))
                            materials[matG] = MaterialAssetCodec.LoadFile(matG, Path.Combine(snapshotDir, mEntry.Root, mEntry.RelativePath));
                        else
                            unresolvedGuids.Add(matG);
                    }
                }
            }

            // 2. Lazily resolve type=gltf_import skinned meshes, embedded PBR materials, skeletons, and animations.
            var (importedMeshes, importedMaterials) = GltfImportAssetCodec.IndexImports(snapshotDir, catalog, unresolvedGuids);
            foreach (var kv in importedMeshes) meshes[kv.Key] = kv.Value.Mesh;
            foreach (var kv in importedMaterials) materials.TryAdd(kv.Key, kv.Value);

            foreach (SceneNodeView n in orderedNodes)
            {
                if (!string.IsNullOrWhiteSpace(n.MeshGuid) && !meshes.ContainsKey(n.MeshGuid))
                    return WorkspaceResult<WebExportReport>.Fail("EX_MISSING_MESH_ASSET", $"Mesh GUID '{n.MeshGuid.ToLowerInvariant()}' missing from asset_catalog.txt.");
            }

            string absOut = Path.GetFullPath(options.OutputDir);
            string viewerDir = Path.Combine(absOut, "viewer");
            Directory.CreateDirectory(viewerDir);

            // 3. Deterministically stage referenced web-native textures (.png/.jpg/.webp) under <outDir>/textures/.
            var stagedTextures = new Dictionary<string, StagedWebTexture>(StringComparer.OrdinalIgnoreCase);
            var textureSummaries = new List<WebTextureSummary>();
            var referencedTexGuids = new SortedSet<string>(StringComparer.Ordinal);
            foreach (WebMaterialDefinition mat in materials.Values)
            {
                if (!string.IsNullOrWhiteSpace(mat.BaseColorTextureGuid)) referencedTexGuids.Add(mat.BaseColorTextureGuid);
                if (!string.IsNullOrWhiteSpace(mat.NormalMapTextureGuid)) referencedTexGuids.Add(mat.NormalMapTextureGuid);
                if (!string.IsNullOrWhiteSpace(mat.EmissiveTextureGuid)) referencedTexGuids.Add(mat.EmissiveTextureGuid);
                if (!string.IsNullOrWhiteSpace(mat.MetallicRoughnessTextureGuid)) referencedTexGuids.Add(mat.MetallicRoughnessTextureGuid);
                if (!string.IsNullOrWhiteSpace(mat.OcclusionTextureGuid)) referencedTexGuids.Add(mat.OcclusionTextureGuid);
            }

            foreach (string texGuid in referencedTexGuids)
            {
                if (!catalog.TryGetValue(texGuid, out AssetCatalogEntry? tEntry) || !string.Equals(tEntry.Type, "texture", StringComparison.OrdinalIgnoreCase))
                {
                    warnings.Add($"Texture GUID '{texGuid}' not found in asset_catalog.txt; skipped.");
                    continue;
                }
                string srcPath = Path.Combine(snapshotDir, tEntry.Root, tEntry.RelativePath);
                if (!File.Exists(srcPath))
                {
                    warnings.Add($"Texture file '{tEntry.RelativePath}' missing; skipped.");
                    continue;
                }
                string ext = Path.GetExtension(srcPath).ToLowerInvariant();
                string? mime = ext switch
                {
                    ".png" => "image/png",
                    ".jpg" or ".jpeg" => "image/jpeg",
                    ".webp" => "image/webp",
                    _ => null,
                };
                if (mime is null)
                {
                    warnings.Add($"Texture '{tEntry.RelativePath}' ({ext}) is not web-native; skipped (baseColorFactor preserved).");
                    continue;
                }

                byte[] texBytes = File.ReadAllBytes(srcPath);
                string relUri = $"textures/{texGuid}{ext}";
                WriteBytesAtomic(Path.Combine(absOut, "textures", $"{texGuid}{ext}"), texBytes);
                string sha = Sha256Hex(texBytes);
                stagedTextures[texGuid] = new StagedWebTexture(texGuid, relUri, mime, sha);
                textureSummaries.Add(new WebTextureSummary(texGuid, relUri, mime, sha));
            }

            var (nodeMapRecords, nodeMetaByGuid, lockedCount, writableCount) = BuildNodeMetadata(scene, orderedNodes, prot, compsByGuid, importedMeshes);
            GltfWriteOutput gltfOut = GltfBundleWriter.Build(
                scene, orderedNodes, meshes, nodeMetaByGuid, materials, stagedTextures, importedMeshes);

            string gltfPath = Path.Combine(absOut, "scene.gltf");
            string binPath = Path.Combine(absOut, "scene.bin");
            string mapPath = Path.Combine(absOut, "object_map.json");
            string viewerIndexPath = Path.Combine(viewerDir, "index.html");
            string viewerJsPath = Path.Combine(viewerDir, "viewer.js");

            WriteTextUtf8Lf(gltfPath, gltfOut.GltfJson);
            WriteBytesAtomic(binPath, gltfOut.BinBytes);
            string gltfSha = Sha256Text(gltfOut.GltfJson);
            string binSha = Sha256Hex(gltfOut.BinBytes);

            var objectMap = new WebObjectMapDocument(
                WebObjectMapDocument.SchemaId,
                prot?.SceneGuid,
                scene.ActiveCameraNodeId,
                new WebObjectMapProvenance(sourceKind, baseVersion, candidateId, contentDigest, sceneSha, protSha, compSha, waveSha, gltfSha, binSha),
                nodeMapRecords,
                gltfOut.MaterialSummaries.Count > 0 ? gltfOut.MaterialSummaries : null,
                textureSummaries.Count > 0 ? textureSummaries : null,
                gltfOut.AnimationNames.Count > 0 ? gltfOut.AnimationNames : null,
                gltfOut.ExtensionsUsed.Count > 0 ? gltfOut.ExtensionsUsed : null);
            string mapJson = SerializeCanonical(objectMap);
            WriteTextUtf8Lf(mapPath, mapJson);
            string mapSha = Sha256Text(mapJson);

            string? diffPath = null;
            string staleDiffPath = Path.Combine(absOut, "diff_overlay.json");
            if (compareCtx is not null)
            {
                WebDiffOverlayDocument diffDoc = BuildDiffOverlay(compareCtx, scene, orderedNodes, prot, waves, nodeMetaByGuid, contentDigest);
                diffPath = staleDiffPath;
                WriteTextUtf8Lf(diffPath, SerializeCanonical(diffDoc));
            }
            else if (File.Exists(staleDiffPath) && IsOwnedDiffOverlayFile(staleDiffPath))
            {
                // Remove stale tool-owned diff_overlay.json when re-exporting without comparison base (M09).
                File.Delete(staleDiffPath);
            }

            WriteTextUtf8Lf(viewerIndexPath, WebViewerEmitter.BuildIndexHtml(options.ThreeModuleBase));
            WriteTextUtf8Lf(viewerJsPath, WebViewerEmitter.BuildViewerJs());

            return WorkspaceResult<WebExportReport>.Success(new WebExportReport(
                WebExportReport.SchemaId, sourceKind, absOut, baseVersion, candidateId, contentDigest,
                gltfPath, binPath, mapPath, diffPath, viewerIndexPath,
                orderedNodes.Count, gltfOut.MeshCount, lockedCount, writableCount,
                gltfSha, binSha, mapSha,
                gltfOut.MaterialCount, stagedTextures.Count, gltfOut.SkinCount, gltfOut.AnimationCount,
                gltfOut.ExtensionsUsed, warnings), "Web review bundle exported.");
        }
        catch (Exception ex)
        {
            return WorkspaceResult<WebExportReport>.Fail("EX_WEB_EXPORT_FAILED", ex.Message);
        }
    }

    private static (List<WebObjectMapNode> Nodes, Dictionary<string, (string Label, string ProtectionMode)> Meta, int LockedCount, int WritableCount) BuildNodeMetadata(
        SceneSourceDocument scene,
        IReadOnlyList<SceneNodeView> orderedNodes,
        ProtectionDocument? prot,
        Dictionary<string, List<WebComponentSnapshot>> compsByGuid,
        IReadOnlyDictionary<string, GltfImportedMeshAsset>? importedMeshes)
    {
        var protByGuid = (prot?.ProtectedEntities ?? Array.Empty<ProtectionEntityPolicy>())
            .ToDictionary(static p => p.EntityGuid.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase);
        var writableByGuid = (prot?.WritableEntities ?? Array.Empty<WritableEntityPolicy>())
            .ToDictionary(static w => w.EntityGuid.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase);

        var lockedAncestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (prot is not null)
        {
            foreach (ProtectionEntityPolicy p in prot.ProtectedEntities)
            {
                foreach (SceneNodeView anc in scene.GetAncestorChain(EntityGuid.Parse(p.EntityGuid)))
                    lockedAncestors.Add(anc.Guid.ToString().ToLowerInvariant());
            }
        }

        var guidByNodeId = orderedNodes.ToDictionary(static n => n.NodeId, static n => n.Guid.ToString().ToLowerInvariant());
        Dictionary<int, Matrix4x4> worlds = GltfTransformMath.ComputeWorldMatrices(orderedNodes);

        var records = new List<WebObjectMapNode>(orderedNodes.Count);
        var meta = new Dictionary<string, (string Label, string ProtectionMode)>(StringComparer.OrdinalIgnoreCase);
        int lockedCount = 0, writableCount = 0;

        for (int i = 0; i < orderedNodes.Count; ++i)
        {
            SceneNodeView n = orderedNodes[i];
            string guid = n.Guid.ToString().ToLowerInvariant();
            string? parentGuid = n.ParentNodeId.HasValue && guidByNodeId.TryGetValue(n.ParentNodeId.Value, out string? pg) ? pg : null;

            string label = $"node_{n.NodeId}";
            string mode = "read_only";
            IReadOnlyList<string> locks = Array.Empty<string>();
            IReadOnlyList<string> allowedFields = Array.Empty<string>();
            float[]? expectedPos = null;

            if (protByGuid.TryGetValue(guid, out ProtectionEntityPolicy? pRule))
            {
                label = pRule.Label;
                mode = "locked";
                locks = pRule.Locks;
                expectedPos = pRule.ExpectedWorldPosition;
                lockedCount++;
            }
            else if (lockedAncestors.Contains(guid))
            {
                label = $"locked_ancestor_{n.NodeId}";
                mode = "locked";
                locks = new[] { "ancestor_of_locked" };
                lockedCount++;
            }
            else if (writableByGuid.TryGetValue(guid, out WritableEntityPolicy? wRule))
            {
                label = wRule.Label;
                mode = "writable";
                allowedFields = wRule.AllowedFields;
                writableCount++;
            }
            else if (scene.ActiveCameraNodeId == n.NodeId || n.TrailingTokens.Contains("camera_fov_y=", StringComparison.Ordinal))
            {
                label = "camera";
            }
            else if (n.TrailingTokens.Contains("light=", StringComparison.Ordinal))
            {
                label = "directional_light";
            }

            meta[guid] = (label, mode);
            var trs = new WebLocalTrs(
                n.Position.Select(GltfTransformMath.CleanZero).ToArray(),
                n.Rotation.Select(GltfTransformMath.CleanZero).ToArray(),
                GltfTransformMath.EulerYxzToCanonicalQuaternion(n.Rotation),
                n.Scale.Select(GltfTransformMath.CleanZero).ToArray());
            IReadOnlyList<WebComponentSnapshot> comps = compsByGuid.TryGetValue(guid, out List<WebComponentSnapshot>? cl)
                ? cl
                : Array.Empty<WebComponentSnapshot>();

            string? skinName = null;
            IReadOnlyList<string>? animClips = null;
            if (!string.IsNullOrWhiteSpace(n.MeshGuid) && importedMeshes is not null &&
                importedMeshes.TryGetValue(n.MeshGuid, out GltfImportedMeshAsset? imp))
            {
                skinName = imp.Skin?.Name;
                if (imp.Animations.Count > 0) animClips = imp.Animations.Select(static a => a.Name).ToList();
            }

            records.Add(new WebObjectMapNode(
                i, n.NodeId, guid, parentGuid, label, mode, locks, allowedFields, expectedPos,
                trs, GltfTransformMath.ToColumnMajor16(worlds[n.NodeId]), comps,
                n.MeshGuid?.ToLowerInvariant(), n.MaterialGuid?.ToLowerInvariant(), skinName, animClips));
        }
        return (records, meta, lockedCount, writableCount);
    }

    private static WebDiffOverlayDocument BuildDiffOverlay(
        WorkspaceSnapshotContext baseCtx,
        SceneSourceDocument targetScene,
        IReadOnlyList<SceneNodeView> targetNodes,
        ProtectionDocument? prot,
        WaveDocument? targetWaves,
        IReadOnlyDictionary<string, (string Label, string ProtectionMode)> meta,
        string targetDigest)
    {
        SceneSourceDocument baseScene = SceneSourceDocument.Load(Path.Combine(baseCtx.SnapshotDir, baseCtx.Manifest.SceneRelativePath));
        var entityDiffs = new List<WebEntityDiff>();
        foreach (SceneNodeView tn in targetNodes)
        {
            if (!baseScene.TryGetByGuid(tn.Guid, out SceneNodeView? bn) || bn is null) continue;
            if (SceneSourceDocument.VecEqual(bn.Position, tn.Position)
                && SceneSourceDocument.VecEqual(bn.Rotation, tn.Rotation)
                && SceneSourceDocument.VecEqual(bn.Scale, tn.Scale))
                continue;
            string guid = tn.Guid.ToString().ToLowerInvariant();
            string label = meta.TryGetValue(guid, out var info) ? info.Label : $"node_{tn.NodeId}";
            entityDiffs.Add(new WebEntityDiff(guid, label, MakeTrs(bn), MakeTrs(tn)));
        }

        WebWaveDiff? waveDiff = null;
        string baseWavePath = Path.Combine(baseCtx.SnapshotDir, baseCtx.Manifest.WaveRelativePath);
        if (targetWaves is not null && File.Exists(baseWavePath))
        {
            WaveDocument bw = WavePatchValidator.LoadWaves(baseWavePath);
            var bById = bw.Spawns.ToDictionary(static s => s.SpawnId, StringComparer.Ordinal);
            var moved = new List<WebSpawnMoveDiff>();
            foreach (WaveSpawnItem ts in targetWaves.Spawns.OrderBy(static s => s.SpawnId, StringComparer.Ordinal))
            {
                if (bById.TryGetValue(ts.SpawnId, out WaveSpawnItem? bs)
                    && (bs.AtTick != ts.AtTick || !string.Equals(bs.GroupId, ts.GroupId, StringComparison.Ordinal)))
                {
                    moved.Add(new WebSpawnMoveDiff(ts.SpawnId, bs.AtTick, ts.AtTick, bs.GroupId, ts.GroupId));
                }
            }
            if (moved.Count > 0)
            {
                bool InEditableWindow(WaveSpawnItem s) => prot is null
                    || (s.WaveId == prot.EditableWindow.WaveId
                        && s.AtTick >= prot.EditableWindow.StartTick
                        && s.AtTick < prot.EditableWindow.EndTick);
                waveDiff = new WebWaveDiff(
                    moved,
                    bw.Spawns.Where(InEditableWindow).Select(static s => s.AtTick).Distinct().Order().ToList(),
                    targetWaves.Spawns.Where(InEditableWindow).Select(static s => s.AtTick).Distinct().Order().ToList());
            }
        }

        return new WebDiffOverlayDocument(
            WebDiffOverlayDocument.SchemaId,
            baseCtx.BaseVersion,
            baseCtx.ContentDigest,
            targetDigest,
            entityDiffs,
            waveDiff);
    }

    private static WebLocalTrs MakeTrs(SceneNodeView n) => new(
        n.Position.Select(GltfTransformMath.CleanZero).ToArray(),
        n.Rotation.Select(GltfTransformMath.CleanZero).ToArray(),
        GltfTransformMath.EulerYxzToCanonicalQuaternion(n.Rotation),
        n.Scale.Select(GltfTransformMath.CleanZero).ToArray());

    private static Dictionary<string, List<WebComponentSnapshot>> LoadComponentsByEntity(string path)
    {
        var map = new Dictionary<string, List<WebComponentSnapshot>>(StringComparer.OrdinalIgnoreCase);
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        if (!doc.RootElement.TryGetProperty("entities", out JsonElement entities) || entities.ValueKind != JsonValueKind.Array)
            return map;
        foreach (JsonElement e in entities.EnumerateArray())
        {
            string? guid = e.TryGetProperty("entity", out JsonElement gEl) ? gEl.GetString()?.ToLowerInvariant() : null;
            if (string.IsNullOrWhiteSpace(guid) || !e.TryGetProperty("components", out JsonElement cArr)) continue;
            var list = new List<WebComponentSnapshot>();
            foreach (JsonElement c in cArr.EnumerateArray())
            {
                string type = c.GetProperty("type").GetString() ?? "";
                JsonElement fields = c.GetProperty("fields").Clone();
                list.Add(new WebComponentSnapshot(type, fields));
            }
            map[guid] = list;
        }
        return map;
    }

    private static string? FindFirstRelative(string root, string subDir, string pattern)
    {
        string full = Path.Combine(root, subDir);
        if (!Directory.Exists(full)) return null;
        string? first = Directory.EnumerateFiles(full, pattern).OrderBy(static p => p, StringComparer.Ordinal).FirstOrDefault();
        return first is null ? null : Path.GetRelativePath(root, first).Replace('\\', '/');
    }

    private static bool IsOwnedDiffOverlayFile(string path)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("schema", out JsonElement sEl)
                && string.Equals(sEl.GetString(), WebDiffOverlayDocument.SchemaId, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static string TrimTrailingSep(string p) => p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static string SerializeCanonical<T>(T value) =>
        JsonSerializer.Serialize(value, CanonicalJsonOpts).Replace("\r\n", "\n") + "\n";

    private static string Sha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string Sha256Text(string text) => Sha256Hex(Encoding.UTF8.GetBytes(text));

    private static string Sha256File(string path) => Sha256Hex(File.ReadAllBytes(path));

    private static void WriteTextUtf8Lf(string path, string text) =>
        WriteBytesAtomic(path, new UTF8Encoding(false).GetBytes(text.Replace("\r\n", "\n")));

    private static void WriteBytesAtomic(string path, byte[] bytes)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = $"{path}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
        using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }
}
