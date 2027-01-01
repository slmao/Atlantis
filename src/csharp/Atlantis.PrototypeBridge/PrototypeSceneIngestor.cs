using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Experiment.Authoring;
using Atlantis.WebExport.Authoring;

namespace Atlantis.PrototypeBridge;

internal sealed record IngestedSceneOutput(
    string EntrySceneRelativePath,
    string SceneSha256,
    int MeshCount,
    int MaterialCount,
    int NodeCount,
    bool UsedNativeGltfImporter,
    IReadOnlyDictionary<string, string> NodeNameToGuid);

// Ingests Khronos glTF 2.0 prototype scenes into native Atlantis meshes, materials, .scene.txt, and asset_catalog.txt (Spec 0367 R3).
public static class PrototypeSceneIngestor
{
    private const int CompUByte = 5121;
    private const int CompUShort = 5123;
    private const int CompUInt = 5125;
    private const int CompFloat = 5126;

    // Minimal valid 1x1 opaque white RGBA PNG (68 bytes) for pure-managed PBR base texture binding.
    private static readonly byte[] White1x1Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4////fwAJ+wP9KobjigAAAABJRU5ErkJggg==");

    internal static WorkspaceResult<IngestedSceneOutput> Ingest(
        string prototypeDir,
        PrototypeManifest manifest,
        string stagingDir,
        string? gltfImporterExe)
    {
        string gltfFullPath;
        try
        {
            gltfFullPath = PrototypeContractCodec.ResolveSafeChildPath(prototypeDir, manifest.Scene.GltfPath, "scene.gltfPath");
        }
        catch (ContractException ex)
        {
            return WorkspaceResult<IngestedSceneOutput>.Fail(ex.Code, ex.Message, ex.FieldPath);
        }
        if (!File.Exists(gltfFullPath) || !gltfFullPath.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase))
            return WorkspaceResult<IngestedSceneOutput>.Fail("PB_GLTF_NOT_FOUND", $"glTF 2.0 file not found: '{manifest.Scene.GltfPath}'.", "scene.gltfPath");

        string gltfDir = Path.GetDirectoryName(gltfFullPath)!;
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(gltfFullPath, Encoding.UTF8));
        JsonElement root = doc.RootElement;
        if (!root.TryGetProperty("asset", out JsonElement assetEl)
            || !assetEl.TryGetProperty("version", out JsonElement verEl)
            || verEl.GetString() != "2.0")
            return WorkspaceResult<IngestedSceneOutput>.Fail("PB_INVALID_GLTF", "glTF asset.version must be '2.0'.", "scene.gltfPath");

        List<byte[]> buffers;
        try
        {
            buffers = LoadBuffers(root, gltfDir);
        }
        catch (Exception ex)
        {
            return WorkspaceResult<IngestedSceneOutput>.Fail("PB_GLTF_BUFFER", $"Failed to load glTF buffers: {ex.Message}", "scene.gltfPath");
        }

        string slug = manifest.Name.ToLowerInvariant();
        string assetsDir = Path.Combine(stagingDir, "assets");
        string meshesDir = Path.Combine(assetsDir, "meshes");
        string materialsDir = Path.Combine(assetsDir, "materials");
        string texturesDir = Path.Combine(assetsDir, "textures");
        string scenesDir = Path.Combine(assetsDir, "scenes");
        Directory.CreateDirectory(meshesDir);
        Directory.CreateDirectory(materialsDir);
        Directory.CreateDirectory(texturesDir);
        Directory.CreateDirectory(scenesDir);

        string whiteTexGuid = GltfImportAssetCodec.DeriveAssetGuid(manifest.Scene.EntrySceneGuid, "texture/white_1x1");
        File.WriteAllBytes(Path.Combine(texturesDir, "white_1x1.png"), White1x1Png);

        var catalogEntries = new List<(string Guid, string Type, string Root, string RelPath)>
        {
            (whiteTexGuid, "texture", "assets", "textures/white_1x1.png"),
        };

        // Emit PBR materials (v10) preserving metallic/roughness, alphaMode, and HDR KHR_materials_emissive_strength.
        var materialGuids = new Dictionary<int, string>();
        if (root.TryGetProperty("materials", out JsonElement matsEl) && matsEl.ValueKind == JsonValueKind.Array)
        {
            int matIdx = 0;
            foreach (JsonElement matEl in matsEl.EnumerateArray())
            {
                string matGuid = GltfImportAssetCodec.DeriveAssetGuid(manifest.Scene.EntrySceneGuid, $"material/{matIdx}");
                string matRel = $"materials/{slug}_mat{matIdx}.material.txt";
                WriteUtf8Lf(Path.Combine(assetsDir, matRel.Replace('/', Path.DirectorySeparatorChar)), FormatMaterialSource(matEl, whiteTexGuid));
                materialGuids[matIdx] = matGuid;
                catalogEntries.Add((matGuid, "material", "assets", matRel));
                matIdx++;
            }
        }

        // Emit static meshes (v3) splitting multi-primitive meshes into deterministic sibling mesh assets (Spec 0373 R3 / ADR 0403 D3).
        var meshPrimitives = new Dictionary<int, List<(string MeshGuid, string? MaterialGuid)>>();
        int emittedMeshCount = 0;
        if (root.TryGetProperty("meshes", out JsonElement meshesEl) && meshesEl.ValueKind == JsonValueKind.Array)
        {
            int meshIdx = 0;
            foreach (JsonElement meshEl in meshesEl.EnumerateArray())
            {
                if (!meshEl.TryGetProperty("primitives", out JsonElement primsEl) || primsEl.GetArrayLength() == 0)
                {
                    meshIdx++;
                    continue;
                }
                var primList = new List<(string MeshGuid, string? MaterialGuid)>(primsEl.GetArrayLength());
                int primIdx = 0;
                foreach (JsonElement prim in primsEl.EnumerateArray())
                {
                    if (!prim.TryGetProperty("attributes", out JsonElement attrsEl)
                        || attrsEl.ValueKind != JsonValueKind.Object
                        || !attrsEl.TryGetProperty("POSITION", out _))
                    {
                        return WorkspaceResult<IngestedSceneOutput>.Fail(
                            "PB_INVALID_GLTF_PRIMITIVE",
                            $"glTF mesh[{meshIdx}].primitives[{primIdx}] is missing required POSITION attribute.",
                            $"meshes[{meshIdx}].primitives[{primIdx}].attributes.POSITION");
                    }
                    string meshGuid = GltfImportAssetCodec.DeriveAssetGuid(manifest.Scene.EntrySceneGuid, $"mesh/{meshIdx}/{primIdx}");
                    string meshRel = $"meshes/{slug}_m{meshIdx}_p{primIdx}.mesh.txt";
                    string meshText = BuildStaticMeshSource(root, buffers, prim);
                    WriteUtf8Lf(Path.Combine(assetsDir, meshRel.Replace('/', Path.DirectorySeparatorChar)), meshText);
                    string? matGuid = prim.TryGetProperty("material", out JsonElement mRef) && materialGuids.TryGetValue(mRef.GetInt32(), out string? mg)
                        ? mg
                        : null;
                    primList.Add((meshGuid, matGuid));
                    catalogEntries.Add((meshGuid, "mesh", "assets", meshRel));
                    emittedMeshCount++;
                    primIdx++;
                }
                meshPrimitives[meshIdx] = primList;
                meshIdx++;
            }
        }

        if (!root.TryGetProperty("nodes", out JsonElement nodesEl) || nodesEl.ValueKind != JsonValueKind.Array || nodesEl.GetArrayLength() == 0)
            return WorkspaceResult<IngestedSceneOutput>.Fail("PB_GLTF_EMPTY", "glTF scene contains no nodes.", "scene.gltfPath");

        int gltfNodeCount = nodesEl.GetArrayLength();
        var parentByGltfIdx = new int?[gltfNodeCount];
        for (int i = 0; i < gltfNodeCount; ++i)
        {
            if (nodesEl[i].TryGetProperty("children", out JsonElement chEl) && chEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement c in chEl.EnumerateArray())
                {
                    int ci = c.GetInt32();
                    if (ci >= 0 && ci < gltfNodeCount) parentByGltfIdx[ci] = i;
                }
            }
        }

        var bindingByNodeName = manifest.EntityBindings.ToDictionary(static b => b.NodeName, StringComparer.Ordinal);
        var gltfIdxByName = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < gltfNodeCount; ++i)
        {
            if (nodesEl[i].TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nEl.GetString()))
                gltfIdxByName[nEl.GetString()!] = i;
        }

        foreach (PrototypeEntityBinding b in manifest.EntityBindings)
        {
            if (!gltfIdxByName.ContainsKey(b.NodeName))
                return WorkspaceResult<IngestedSceneOutput>.Fail("PB_UNBOUND_NODE", $"entityBinding nodeName '{b.NodeName}' not found in '{manifest.Scene.GltfPath}'.", "entityBindings");
        }
        if (!gltfIdxByName.ContainsKey(manifest.Scene.ActiveCameraNode))
            return WorkspaceResult<IngestedSceneOutput>.Fail("PB_CAMERA_NOT_FOUND", $"activeCameraNode '{manifest.Scene.ActiveCameraNode}' not found in '{manifest.Scene.GltfPath}'.", "scene.activeCameraNode");

        var nodeLines = new List<string>(gltfNodeCount + 4);
        var extraPrimitiveNodes = new List<(int ParentNodeId, string Guid, string MeshGuid, string? MaterialGuid)>();
        var nodeNameToGuid = new Dictionary<string, string>(StringComparer.Ordinal);
        bool hasDirectionalLight = false;
        int activeCameraNodeId = -1;

        for (int i = 0; i < gltfNodeCount; ++i)
        {
            JsonElement nEl = nodesEl[i];
            int nodeId = i + 1;
            string nodeName = nEl.TryGetProperty("name", out JsonElement nmEl) && nmEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nmEl.GetString())
                ? nmEl.GetString()!
                : $"node_{nodeId}";
            string guid = bindingByNodeName.TryGetValue(nodeName, out PrototypeEntityBinding? bound)
                ? bound.EntityGuid
                : GltfImportAssetCodec.DeriveAssetGuid(manifest.Scene.EntrySceneGuid, $"node/{i}/{nodeName}");
            nodeNameToGuid[nodeName] = guid;

            var (pos, eulerYxz, scale) = ExtractNodeTrs(nEl);
            string parentToken = parentByGltfIdx[i].HasValue ? (parentByGltfIdx[i]!.Value + 1).ToString(CultureInfo.InvariantCulture) : "none";

            var line = new StringBuilder(192);
            line.Append("node: node_id=").Append(nodeId.ToString(CultureInfo.InvariantCulture))
                .Append(" guid=").Append(guid)
                .Append(" parent=").Append(parentToken)
                .Append(" position=").Append(Fmt(pos[0])).Append(' ').Append(Fmt(pos[1])).Append(' ').Append(Fmt(pos[2]))
                .Append(" rotation=").Append(Fmt(eulerYxz[0])).Append(' ').Append(Fmt(eulerYxz[1])).Append(' ').Append(Fmt(eulerYxz[2]))
                .Append(" scale=").Append(Fmt(scale[0])).Append(' ').Append(Fmt(scale[1])).Append(' ').Append(Fmt(scale[2]));

            bool isCam = string.Equals(nodeName, manifest.Scene.ActiveCameraNode, StringComparison.Ordinal) || nEl.TryGetProperty("camera", out _);
            bool isLight = bound?.Role == "light";
            if (isCam)
            {
                if (string.Equals(nodeName, manifest.Scene.ActiveCameraNode, StringComparison.Ordinal))
                    activeCameraNodeId = nodeId;
                var (fovY, nearZ, farZ) = ReadCameraParams(root, nEl);
                line.Append(" camera_fov_y=").Append(Fmt(fovY))
                    .Append(" camera_near_z=").Append(Fmt(nearZ))
                    .Append(" camera_far_z=").Append(Fmt(farZ));
            }
            else if (isLight)
            {
                hasDirectionalLight = true;
                line.Append(" light=directional color=0.96 0.98 1.0 intensity=3.0");
            }
            else if (nEl.TryGetProperty("mesh", out JsonElement mEl) && meshPrimitives.TryGetValue(mEl.GetInt32(), out List<(string MeshGuid, string? MaterialGuid)>? prims) && prims.Count > 0)
            {
                line.Append(" mesh=").Append(prims[0].MeshGuid);
                if (!string.IsNullOrEmpty(prims[0].MaterialGuid))
                    line.Append(" material=").Append(prims[0].MaterialGuid);
                for (int pIdx = 1; pIdx < prims.Count; ++pIdx)
                {
                    string childGuid = GltfImportAssetCodec.DeriveAssetGuid(manifest.Scene.EntrySceneGuid, $"node/{i}/{nodeName}/prim/{pIdx}");
                    extraPrimitiveNodes.Add((nodeId, childGuid, prims[pIdx].MeshGuid, prims[pIdx].MaterialGuid));
                }
            }

            nodeLines.Add(line.ToString());
        }

        // Append deterministic identity child nodes for primitives 1..k-1 so primary node IDs and bound GUIDs never shift.
        foreach (var ep in extraPrimitiveNodes)
        {
            int childId = nodeLines.Count + 1;
            var childLine = new StringBuilder(192);
            childLine.Append("node: node_id=").Append(childId.ToString(CultureInfo.InvariantCulture))
                     .Append(" guid=").Append(ep.Guid)
                     .Append(" parent=").Append(ep.ParentNodeId.ToString(CultureInfo.InvariantCulture))
                     .Append(" position=0.0 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh=").Append(ep.MeshGuid);
            if (!string.IsNullOrEmpty(ep.MaterialGuid))
                childLine.Append(" material=").Append(ep.MaterialGuid);
            nodeLines.Add(childLine.ToString());
        }

        if (!hasDirectionalLight)
        {
            int lightId = nodeLines.Count + 1;
            string lightGuid = GltfImportAssetCodec.DeriveAssetGuid(manifest.Scene.EntrySceneGuid, "node/default_sun");
            nodeLines.Add($"node: node_id={lightId} guid={lightGuid} parent=none position=0.0 0.0 0.0 rotation=-0.6 2.2 0.0 scale=1.0 1.0 1.0 light=directional color=0.96 0.98 1.0 intensity=3.0");
        }

        string sceneRel = $"assets/scenes/{slug}_level.scene.txt";
        string sceneCatalogRel = $"scenes/{slug}_level.scene.txt";
        var sceneSb = new StringBuilder(nodeLines.Count * 180 + 64);
        sceneSb.Append("atlantis_scene_source_version: 7\n");
        sceneSb.Append("node_count: ").Append(nodeLines.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sceneSb.Append("active_camera: ").Append(activeCameraNodeId.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (string nl in nodeLines) sceneSb.Append(nl).Append('\n');

        string sceneFullPath = Path.Combine(stagingDir, sceneRel.Replace('/', Path.DirectorySeparatorChar));
        WriteUtf8Lf(sceneFullPath, sceneSb.ToString());
        string sceneSha = PrototypeContractCodec.Sha256File(sceneFullPath);

        catalogEntries.Add((manifest.Scene.EntrySceneGuid, "scene", "assets", sceneCatalogRel));

        // Optional native atlantis_gltf_importer core-glTF compatibility verification pass (copies external buffer/image URIs; M2/M8).
        bool usedNativeImporter = false;
        if (!string.IsNullOrWhiteSpace(gltfImporterExe))
        {
            var nativeCheck = RunNativeGltfImporterVerify(root, gltfDir, gltfFullPath, slug, gltfImporterExe, manifest.Scene.EntrySceneGuid);
            if (!nativeCheck.Ok) return WorkspaceResult<IngestedSceneOutput>.Fail(nativeCheck.Code, nativeCheck.Message);
            usedNativeImporter = true;
        }

        var catSb = new StringBuilder(catalogEntries.Count * 110 + 64);
        catSb.Append("atlantis_asset_catalog_source_version: 1\n");
        catSb.Append("entry_count: ").Append(catalogEntries.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        // Canonical Atlantis catalog order: bytewise on (root, path) per asset_catalog_source.cpp.
        foreach (var e in catalogEntries.OrderBy(static x => x.Root, StringComparer.Ordinal).ThenBy(static x => x.RelPath, StringComparer.Ordinal))
            catSb.Append("asset: guid=").Append(e.Guid).Append(" type=").Append(e.Type).Append(" root=").Append(e.Root).Append(" path=").Append(e.RelPath).Append('\n');
        WriteUtf8Lf(Path.Combine(assetsDir, "asset_catalog.txt"), catSb.ToString());

        return WorkspaceResult<IngestedSceneOutput>.Success(new IngestedSceneOutput(
            sceneRel, sceneSha, emittedMeshCount, materialGuids.Count, nodeLines.Count, usedNativeImporter, nodeNameToGuid));
    }

    internal static WorkspaceResult<bool> StageExternalGltfDependencies(JsonElement root, string gltfDir, string destRoot)
    {
        foreach (string section in new[] { "buffers", "images" })
        {
            if (!root.TryGetProperty(section, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array) continue;
            int idx = 0;
            foreach (JsonElement el in arr.EnumerateArray())
            {
                if (el.TryGetProperty("uri", out JsonElement uriEl) && uriEl.ValueKind == JsonValueKind.String)
                {
                    string uri = uriEl.GetString()!;
                    if (!uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        string srcFull;
                        string normRel;
                        try
                        {
                            normRel = PrototypeContractCodec.ValidateRelativePath(uri, $"{section}[{idx}].uri");
                            srcFull = PrototypeContractCodec.ResolveSafeChildPath(gltfDir, normRel, $"{section}[{idx}].uri");
                        }
                        catch (ContractException ex)
                        {
                            return WorkspaceResult<bool>.Fail(ex.Code, ex.Message, ex.FieldPath);
                        }
                        if (!File.Exists(srcFull))
                            return WorkspaceResult<bool>.Fail("PB_GLTF_BUFFER", $"External glTF resource '{uri}' not found.", $"{section}[{idx}].uri");
                        string dstFull = PrototypeContractCodec.ResolveSafeChildPath(destRoot, normRel, $"{section}[{idx}].uri");
                        Directory.CreateDirectory(Path.GetDirectoryName(dstFull)!);
                        File.Copy(srcFull, dstFull, overwrite: true);
                    }
                }
                idx++;
            }
        }
        return WorkspaceResult<bool>.Success(true);
    }

    private static WorkspaceResult<bool> RunNativeGltfImporterVerify(
        JsonElement root, string gltfDir, string gltfFullPath, string slug, string gltfImporterExe, string entrySceneGuid)
    {
        if (!File.Exists(gltfImporterExe))
            return WorkspaceResult<bool>.Fail("PB_GLTF_IMPORTER_NOT_FOUND", $"Native atlantis_gltf_importer not found at '{gltfImporterExe}'.");

        string tmpRoot = Path.Combine(Path.GetTempPath(), "atlantis_pb_gltf_" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            string contentRoot = Path.Combine(tmpRoot, "content", slug);
            string outDir = Path.Combine(tmpRoot, "out");
            Directory.CreateDirectory(contentRoot);
            Directory.CreateDirectory(outDir);
            string stagedGltf = Path.Combine(contentRoot, Path.GetFileName(gltfFullPath));
            File.Copy(gltfFullPath, stagedGltf, overwrite: true);
            var stageRes = StageExternalGltfDependencies(root, gltfDir, contentRoot);
            if (!stageRes.Ok) return stageRes;

            string importGuid = GltfImportAssetCodec.DeriveAssetGuid(entrySceneGuid, "native_gltf_import");
            string catalogPath = Path.Combine(tmpRoot, "asset_catalog.txt");
            WriteUtf8Lf(catalogPath,
                "atlantis_asset_catalog_source_version: 1\n" +
                "entry_count: 1\n" +
                $"asset: guid={importGuid} type=gltf_import root=content path={slug}/{Path.GetFileName(gltfFullPath)}\n");

            var psi = new ProcessStartInfo(gltfImporterExe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("--input=" + stagedGltf);
            psi.ArgumentList.Add("--output-dir=" + outDir);
            psi.ArgumentList.Add("--name=" + slug);
            psi.ArgumentList.Add("--content-root=" + contentRoot);
            psi.ArgumentList.Add("--catalog-source=" + catalogPath);

            using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start atlantis_gltf_importer.");
            // Drain stdout/stderr concurrently under one shared 30 s deadline so hanging tools cannot block indefinitely (M8).
            Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
            Task<string> errTask = proc.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(30_000);
            try
            {
                proc.WaitForExitAsync(cts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                try { proc.WaitForExit(2_000); } catch { }
                return WorkspaceResult<bool>.Fail("PB_GLTF_IMPORTER_TIMEOUT", "atlantis_gltf_importer timed out after 30 s.");
            }
            Task.WhenAll(outTask, errTask).Wait(2_000);
            string stderr = errTask.IsCompletedSuccessfully ? errTask.Result : "";
            string stdout = outTask.IsCompletedSuccessfully ? outTask.Result : "";
            if (proc.ExitCode != 0)
            {
                string diag = (stderr + " " + stdout).Trim();
                if (diag.Length > 2048) diag = diag[..2048] + "...";
                return WorkspaceResult<bool>.Fail("PB_GLTF_IMPORTER_FAILED", $"atlantis_gltf_importer exited {proc.ExitCode}: {diag}");
            }
            return WorkspaceResult<bool>.Success(true);
        }
        finally
        {
            if (Directory.Exists(tmpRoot))
                try { Directory.Delete(tmpRoot, recursive: true); } catch { }
        }
    }

    private static List<byte[]> LoadBuffers(JsonElement root, string gltfDir)
    {
        var list = new List<byte[]>();
        if (!root.TryGetProperty("buffers", out JsonElement bufsEl) || bufsEl.ValueKind != JsonValueKind.Array)
            return list;
        foreach (JsonElement b in bufsEl.EnumerateArray())
        {
            string uri = b.GetProperty("uri").GetString() ?? throw new InvalidDataException("glTF buffer missing uri.");
            const string dataPrefix = "data:application/octet-stream;base64,";
            if (uri.StartsWith(dataPrefix, StringComparison.OrdinalIgnoreCase))
                list.Add(Convert.FromBase64String(uri[dataPrefix.Length..]));
            else if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                int comma = uri.IndexOf(',');
                if (comma < 0) throw new InvalidDataException("Malformed data URI in glTF buffer.");
                list.Add(Convert.FromBase64String(uri[(comma + 1)..]));
            }
            else
            {
                string full = PrototypeContractCodec.ResolveSafeChildPath(gltfDir, uri, "buffers.uri");
                list.Add(File.ReadAllBytes(full));
            }
        }
        return list;
    }

    private static string BuildStaticMeshSource(JsonElement root, List<byte[]> buffers, JsonElement prim)
    {
        JsonElement attrs = prim.GetProperty("attributes");
        float[] pos = ReadFloatAccessor(root, buffers, attrs.GetProperty("POSITION").GetInt32(), 3);
        int vertCount = pos.Length / 3;
        float[] norm = attrs.TryGetProperty("NORMAL", out JsonElement nAcc)
            ? ReadFloatAccessor(root, buffers, nAcc.GetInt32(), 3)
            : FillDefaultNormals(vertCount);
        float[] uv = attrs.TryGetProperty("TEXCOORD_0", out JsonElement uvAcc)
            ? ReadFloatAccessor(root, buffers, uvAcc.GetInt32(), 2)
            : new float[vertCount * 2];
        float[] col = attrs.TryGetProperty("COLOR_0", out JsonElement cAcc)
            ? ReadColorRgbAccessor(root, buffers, cAcc.GetInt32(), vertCount)
            : FillWhiteColors(vertCount);

        int[] indices = prim.TryGetProperty("indices", out JsonElement idxAcc)
            ? ReadIndexAccessor(root, buffers, idxAcc.GetInt32())
            : Enumerable.Range(0, vertCount).ToArray();
        if (indices.Length == 0 || indices.Length % 3 != 0)
            throw new InvalidDataException($"Primitive triangle index count must be a positive multiple of 3, got {indices.Length}.");

        var sb = new StringBuilder(vertCount * 96 + indices.Length * 8 + 64);
        sb.Append("atlantis_static_mesh_source_version: 3\n");
        sb.Append("vertex_count: ").Append(vertCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("index_count: ").Append(indices.Length.ToString(CultureInfo.InvariantCulture)).Append('\n');
        for (int v = 0; v < vertCount; ++v)
        {
            sb.Append("vertex: ")
              .Append(Fmt(pos[v * 3])).Append(' ').Append(Fmt(pos[v * 3 + 1])).Append(' ').Append(Fmt(pos[v * 3 + 2])).Append(' ')
              .Append(Fmt(col[v * 3])).Append(' ').Append(Fmt(col[v * 3 + 1])).Append(' ').Append(Fmt(col[v * 3 + 2])).Append(' ')
              .Append(Fmt(uv[v * 2])).Append(' ').Append(Fmt(uv[v * 2 + 1])).Append(' ')
              .Append(Fmt(norm[v * 3])).Append(' ').Append(Fmt(norm[v * 3 + 1])).Append(' ').Append(Fmt(norm[v * 3 + 2])).Append('\n');
        }
        for (int i = 0; i < indices.Length; i += 3)
            sb.Append("index: ").Append(indices[i]).Append(' ').Append(indices[i + 1]).Append(' ').Append(indices[i + 2]).Append('\n');
        return sb.ToString();
    }

    private static string FormatMaterialSource(JsonElement matEl, string whiteTexGuid)
    {
        float[] bc = { 1f, 1f, 1f, 1f };
        float metallic = 0f, roughness = 0.6f;
        if (matEl.TryGetProperty("pbrMetallicRoughness", out JsonElement pbr))
        {
            if (pbr.TryGetProperty("baseColorFactor", out JsonElement bcf) && bcf.GetArrayLength() == 4)
                for (int i = 0; i < 4; ++i) bc[i] = bcf[i].GetSingle();
            if (pbr.TryGetProperty("metallicFactor", out JsonElement mf)) metallic = mf.GetSingle();
            if (pbr.TryGetProperty("roughnessFactor", out JsonElement rf)) roughness = rf.GetSingle();
        }
        float[] em = { 0f, 0f, 0f };
        if (matEl.TryGetProperty("emissiveFactor", out JsonElement ef) && ef.GetArrayLength() == 3)
            for (int i = 0; i < 3; ++i) em[i] = ef[i].GetSingle();
        float emStrength = 1f;
        if (matEl.TryGetProperty("extensions", out JsonElement exts)
            && exts.TryGetProperty("KHR_materials_emissive_strength", out JsonElement khr)
            && khr.TryGetProperty("emissiveStrength", out JsonElement es))
            emStrength = es.GetSingle();
        for (int i = 0; i < 3; ++i) em[i] *= emStrength;

        string alphaMode = matEl.TryGetProperty("alphaMode", out JsonElement am) ? (am.GetString() ?? "OPAQUE") : "OPAQUE";
        float alphaCutoff = matEl.TryGetProperty("alphaCutoff", out JsonElement ac) ? ac.GetSingle() : 0.5f;

        var sb = new StringBuilder(256);
        sb.Append("atlantis_material_source_version: 10\n");
        sb.Append("kind: pbr_direct_lit\n");
        sb.Append("texture: ").Append(whiteTexGuid).Append('\n');
        sb.Append("filter: linear\n");
        sb.Append("address_mode: repeat\n");
        sb.Append("base_color_factor: ").Append(Fmt(bc[0])).Append(' ').Append(Fmt(bc[1])).Append(' ').Append(Fmt(bc[2])).Append(' ').Append(Fmt(bc[3])).Append('\n');
        sb.Append("metallic_factor: ").Append(Fmt(metallic)).Append('\n');
        sb.Append("roughness_factor: ").Append(Fmt(roughness)).Append('\n');
        if (em[0] > 0f || em[1] > 0f || em[2] > 0f)
            sb.Append("emissive_factor: ").Append(Fmt(em[0])).Append(' ').Append(Fmt(em[1])).Append(' ').Append(Fmt(em[2])).Append('\n');
        if (!string.Equals(alphaMode, "OPAQUE", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append("alpha_mode: ").Append(alphaMode.ToLowerInvariant()).Append('\n');
            if (string.Equals(alphaMode, "MASK", StringComparison.OrdinalIgnoreCase))
                sb.Append("alpha_cutoff: ").Append(Fmt(alphaCutoff)).Append('\n');
        }
        return sb.ToString();
    }

    internal static (float[] Position, float[] EulerYxz, float[] Scale) ExtractNodeTrs(JsonElement nodeEl)
    {
        float[] pos = { 0f, 0f, 0f };
        float[] scale = { 1f, 1f, 1f };
        Quaternion q = Quaternion.Identity;

        if (nodeEl.TryGetProperty("matrix", out JsonElement matEl) && matEl.GetArrayLength() == 16)
        {
            var m = new Matrix4x4(
                matEl[0].GetSingle(), matEl[1].GetSingle(), matEl[2].GetSingle(), matEl[3].GetSingle(),
                matEl[4].GetSingle(), matEl[5].GetSingle(), matEl[6].GetSingle(), matEl[7].GetSingle(),
                matEl[8].GetSingle(), matEl[9].GetSingle(), matEl[10].GetSingle(), matEl[11].GetSingle(),
                matEl[12].GetSingle(), matEl[13].GetSingle(), matEl[14].GetSingle(), matEl[15].GetSingle());
            if (!Matrix4x4.Decompose(m, out Vector3 s, out Quaternion mq, out Vector3 t))
                throw new InvalidDataException("glTF node matrix cannot be decomposed into TRS.");
            pos = new[] { t.X, t.Y, t.Z };
            scale = new[] { s.X, s.Y, s.Z };
            q = Quaternion.Normalize(mq);
        }
        else
        {
            if (nodeEl.TryGetProperty("translation", out JsonElement tEl) && tEl.GetArrayLength() == 3)
                pos = new[] { tEl[0].GetSingle(), tEl[1].GetSingle(), tEl[2].GetSingle() };
            if (nodeEl.TryGetProperty("rotation", out JsonElement rEl) && rEl.GetArrayLength() == 4)
                q = Quaternion.Normalize(new Quaternion(rEl[0].GetSingle(), rEl[1].GetSingle(), rEl[2].GetSingle(), rEl[3].GetSingle()));
            if (nodeEl.TryGetProperty("scale", out JsonElement sEl) && sEl.GetArrayLength() == 3)
                scale = new[] { sEl[0].GetSingle(), sEl[1].GetSingle(), sEl[2].GetSingle() };
        }

        return (pos, QuaternionToEulerYxz(q), scale);
    }

    // Exact double-precision inverse of GltfTransformMath.ComposeLocalTrs (row-vector Rz * Rx * Ry), preserving coupled yaw at +-90 deg gimbal lock (M3).
    public static float[] QuaternionToEulerYxz(Quaternion q)
    {
        double len = Math.Sqrt((double)q.X * q.X + (double)q.Y * q.Y + (double)q.Z * q.Z + (double)q.W * q.W);
        double x = len > 0.0 ? q.X / len : 0.0;
        double y = len > 0.0 ? q.Y / len : 0.0;
        double z = len > 0.0 ? q.Z / len : 0.0;
        double w = len > 0.0 ? q.W / len : 1.0;

        double r11 = 1.0 - 2.0 * (y * y + z * z);
        double r12 = 2.0 * (x * y + z * w);
        double r13 = 2.0 * (x * z - y * w);
        double r22 = 1.0 - 2.0 * (x * x + z * z);
        double r31 = 2.0 * (x * z + y * w);
        double r32 = 2.0 * (y * z - x * w);
        double r33 = 1.0 - 2.0 * (x * x + y * y);

        double cosX = double.Hypot(r31, r33);
        double rx = Math.Atan2(-r32, cosX);
        double ry, rz;
        if (cosX > 1e-5)
        {
            ry = Math.Atan2(r31, r33);
            rz = Math.Atan2(r12, r22);
        }
        else
        {
            rz = 0.0;
            ry = Math.Atan2(-r13, r11);
        }
        return new[] { CleanZero((float)rx), CleanZero((float)ry), CleanZero((float)rz) };
    }

    private static (float FovY, float NearZ, float FarZ) ReadCameraParams(JsonElement root, JsonElement nodeEl)
    {
        if (nodeEl.TryGetProperty("camera", out JsonElement camIdxEl)
            && root.TryGetProperty("cameras", out JsonElement camsEl)
            && camIdxEl.GetInt32() < camsEl.GetArrayLength())
        {
            JsonElement cam = camsEl[camIdxEl.GetInt32()];
            if (cam.TryGetProperty("perspective", out JsonElement persp))
            {
                float fov = persp.TryGetProperty("yfov", out JsonElement yf) ? yf.GetSingle() : 1.04719758f;
                float near = persp.TryGetProperty("znear", out JsonElement zn) ? zn.GetSingle() : 0.5f;
                float far = persp.TryGetProperty("zfar", out JsonElement zf) ? zf.GetSingle() : 120f;
                return (fov, near, far);
            }
        }
        return (1.04719758f, 0.5f, 120f);
    }

    private static float[] ReadFloatAccessor(JsonElement root, List<byte[]> buffers, int accIdx, int comps)
    {
        JsonElement acc = root.GetProperty("accessors")[accIdx];
        if (acc.GetProperty("componentType").GetInt32() != CompFloat)
            throw new InvalidDataException($"Accessor {accIdx} must be FLOAT (5126).");
        int count = acc.GetProperty("count").GetInt32();
        JsonElement bv = root.GetProperty("bufferViews")[acc.GetProperty("bufferView").GetInt32()];
        byte[] buf = buffers[bv.GetProperty("buffer").GetInt32()];
        int baseOff = (bv.TryGetProperty("byteOffset", out JsonElement bo) ? bo.GetInt32() : 0)
                    + (acc.TryGetProperty("byteOffset", out JsonElement ao) ? ao.GetInt32() : 0);
        int stride = bv.TryGetProperty("byteStride", out JsonElement bs) ? bs.GetInt32() : comps * 4;
        var outArr = new float[count * comps];
        for (int i = 0; i < count; ++i)
        {
            int off = baseOff + i * stride;
            for (int c = 0; c < comps; ++c)
                outArr[i * comps + c] = BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(off + c * 4, 4));
        }
        return outArr;
    }

    private static float[] ReadColorRgbAccessor(JsonElement root, List<byte[]> buffers, int accIdx, int vertCount)
    {
        JsonElement acc = root.GetProperty("accessors")[accIdx];
        int comps = acc.GetProperty("type").GetString() == "VEC4" ? 4 : 3;
        float[] raw = ReadFloatAccessor(root, buffers, accIdx, comps);
        var rgb = new float[vertCount * 3];
        for (int i = 0; i < vertCount; ++i)
        {
            rgb[i * 3] = raw[i * comps];
            rgb[i * 3 + 1] = raw[i * comps + 1];
            rgb[i * 3 + 2] = raw[i * comps + 2];
        }
        return rgb;
    }

    private static int[] ReadIndexAccessor(JsonElement root, List<byte[]> buffers, int accIdx)
    {
        JsonElement acc = root.GetProperty("accessors")[accIdx];
        int compType = acc.GetProperty("componentType").GetInt32();
        int count = acc.GetProperty("count").GetInt32();
        JsonElement bv = root.GetProperty("bufferViews")[acc.GetProperty("bufferView").GetInt32()];
        byte[] buf = buffers[bv.GetProperty("buffer").GetInt32()];
        int baseOff = (bv.TryGetProperty("byteOffset", out JsonElement bo) ? bo.GetInt32() : 0)
                    + (acc.TryGetProperty("byteOffset", out JsonElement ao) ? ao.GetInt32() : 0);
        var idx = new int[count];
        for (int i = 0; i < count; ++i)
        {
            idx[i] = compType switch
            {
                CompUByte => buf[baseOff + i],
                CompUShort => BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(baseOff + i * 2, 2)),
                CompUInt => checked((int)BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(baseOff + i * 4, 4))),
                _ => throw new InvalidDataException($"Unsupported index componentType {compType}."),
            };
        }
        return idx;
    }

    private static float[] FillDefaultNormals(int vertCount)
    {
        var n = new float[vertCount * 3];
        for (int i = 0; i < vertCount; ++i) n[i * 3 + 1] = 1f;
        return n;
    }

    private static float[] FillWhiteColors(int vertCount)
    {
        var c = new float[vertCount * 3];
        Array.Fill(c, 1f);
        return c;
    }

    private static float CleanZero(float v) => MathF.Abs(v) < 1e-7f ? 0f : v;

    private static string Fmt(float v)
    {
        float c = CleanZero(v);
        string s = c.ToString("G9", CultureInfo.InvariantCulture);
        return s.Contains('.') || s.Contains('E') || s.Contains('e') ? s : s + ".0";
    }

    internal static void WriteUtf8Lf(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content.Replace("\r\n", "\n"), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
}
