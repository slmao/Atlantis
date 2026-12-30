using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Atlantis.Gameplay;

namespace Atlantis.WebExport.Authoring;

internal sealed record GltfImportedJointNode(
    int LocalIndex,
    string Name,
    int? ParentLocalIndex,
    float[] Translation,
    float[] RotationQuat,
    float[] Scale);

internal sealed record GltfImportedSkinData(
    string Name,
    IReadOnlyList<GltfImportedJointNode> SkeletonNodes,
    int[] JointLocalIndices,
    int SkeletonRootLocalIndex,
    float[] InverseBindMatrices);

internal sealed record GltfImportedAnimChannel(
    int TargetLocalNodeIndex,
    string Path,
    string Interpolation,
    float[] InputTimes,
    float[] OutputValues,
    int OutputComponents);

internal sealed record GltfImportedAnimClip(
    string Name,
    IReadOnlyList<GltfImportedAnimChannel> Channels);

internal sealed record GltfImportedMeshAsset(
    StaticMeshData Mesh,
    string? DefaultMaterialGuid,
    GltfImportedSkinData? Skin,
    IReadOnlyList<GltfImportedAnimClip> Animations);

// Deterministic pure-managed glTF_import asset resolver matching src/asset_system/src/asset_guid.cpp FNV-1a-128 UUIDv8 derivation (Spec 0355 R2).
public static class GltfImportAssetCodec
{
    private const int ByteType = 5120;
    private const int UByteType = 5121;
    private const int ShortType = 5122;
    private const int UShortType = 5123;
    private const int UIntType = 5125;
    private const int FloatType = 5126;

    // Bit-for-bit mirror of atlantis::asset_system::deriveAssetGuid (FNV-1a-128 + UUIDv8 variant/version bits).
    public static string DeriveAssetGuid(string ownerGuidText, string subKey)
    {
        if (string.IsNullOrEmpty(subKey))
            throw new InvalidDataException("Derived asset subKey must be non-empty.");
        AssetGuid parsed = AssetGuid.Parse(ownerGuidText);
        byte[] ownerBytes = ParseGuidBigEndianBytes(parsed.ToString());
        UInt128 h = new(0x6c62272e07bb0142UL, 0x62b821756295c58dUL);
        UInt128 prime = (UInt128.One << 88) + 0x13bUL;
        for (int i = 0; i < ownerBytes.Length; ++i)
            h = unchecked((h ^ ownerBytes[i]) * prime);
        for (int i = 0; i < subKey.Length; ++i)
        {
            char c = subKey[i];
            if (c >= 0x80) throw new InvalidDataException($"Non-ASCII subKey '{subKey}'.");
            h = unchecked((h ^ (byte)c) * prime);
        }
        Span<byte> raw = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(raw, h);
        raw[6] = (byte)((raw[6] & 0x0F) | 0x80);
        raw[8] = (byte)((raw[8] & 0x3F) | 0x80);
        return FormatGuidBytes(raw);
    }

    internal static (Dictionary<string, GltfImportedMeshAsset> Meshes, Dictionary<string, WebMaterialDefinition> Materials)
        IndexImports(string snapshotDir, IReadOnlyDictionary<string, AssetCatalogEntry> catalog, IReadOnlySet<string> neededGuids)
    {
        var meshes = new Dictionary<string, GltfImportedMeshAsset>(StringComparer.OrdinalIgnoreCase);
        var materials = new Dictionary<string, WebMaterialDefinition>(StringComparer.OrdinalIgnoreCase);
        if (neededGuids.Count == 0) return (meshes, materials);

        foreach (AssetCatalogEntry entry in catalog.Values
            .Where(static e => string.Equals(e.Type, "gltf_import", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static e => e.Guid, StringComparer.Ordinal))
        {
            string gltfPath = Path.Combine(snapshotDir, entry.Root, entry.RelativePath);
            if (!File.Exists(gltfPath) || !gltfPath.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase))
                continue;

            // Quick header-level check: parse only when at least one derived mesh/material GUID is needed.
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(gltfPath));
            JsonElement root = doc.RootElement;

            var matchedMeshes = new List<(int MeshIdx, int PrimIdx, string Guid)>();
            if (root.TryGetProperty("meshes", out JsonElement meshesEl) && meshesEl.ValueKind == JsonValueKind.Array)
            {
                int mIdx = 0;
                foreach (JsonElement mEl in meshesEl.EnumerateArray())
                {
                    if (mEl.TryGetProperty("primitives", out JsonElement primsEl) && primsEl.ValueKind == JsonValueKind.Array)
                    {
                        int pIdx = 0;
                        foreach (JsonElement _ in primsEl.EnumerateArray())
                        {
                            string g = DeriveAssetGuid(entry.Guid, $"mesh/{mIdx}/{pIdx}");
                            if (neededGuids.Contains(g)) matchedMeshes.Add((mIdx, pIdx, g));
                            pIdx++;
                        }
                    }
                    mIdx++;
                }
            }

            var matchedMats = new List<(int MatIdx, string Guid)>();
            if (root.TryGetProperty("materials", out JsonElement matsEl) && matsEl.ValueKind == JsonValueKind.Array)
            {
                int matIdx = 0;
                foreach (JsonElement _ in matsEl.EnumerateArray())
                {
                    string g = DeriveAssetGuid(entry.Guid, $"material/{matIdx}");
                    if (neededGuids.Contains(g)) matchedMats.Add((matIdx, g));
                    matIdx++;
                }
            }

            if (matchedMeshes.Count == 0 && matchedMats.Count == 0) continue;

            string gltfDir = Path.GetDirectoryName(gltfPath) ?? snapshotDir;
            byte[][] buffers = LoadBuffers(root, gltfDir);

            // Extract requested materials (and any default material referenced by a matched mesh).
            if (root.TryGetProperty("materials", out JsonElement allMats) && allMats.ValueKind == JsonValueKind.Array)
            {
                var matIndicesToExtract = new HashSet<int>(matchedMats.Select(static x => x.MatIdx));
                foreach (var (mIdx, pIdx, _) in matchedMeshes)
                {
                    JsonElement prim = root.GetProperty("meshes")[mIdx].GetProperty("primitives")[pIdx];
                    if (prim.TryGetProperty("material", out JsonElement mp) && mp.TryGetInt32(out int pmIdx))
                        matIndicesToExtract.Add(pmIdx);
                }
                foreach (int mi in matIndicesToExtract.OrderBy(static i => i))
                {
                    string mg = DeriveAssetGuid(entry.Guid, $"material/{mi}");
                    if (!materials.ContainsKey(mg))
                        materials[mg] = ExtractGltfMaterial(mg, allMats[mi], mi);
                }
            }

            foreach (var (mIdx, pIdx, meshGuid) in matchedMeshes)
            {
                JsonElement prim = root.GetProperty("meshes")[mIdx].GetProperty("primitives")[pIdx];
                StaticMeshData meshData = ExtractPrimitiveMesh(meshGuid, root, prim, buffers);
                string? defMatGuid = prim.TryGetProperty("material", out JsonElement mp) && mp.TryGetInt32(out int pmIdx)
                    ? DeriveAssetGuid(entry.Guid, $"material/{pmIdx}")
                    : null;

                var (skin, anims) = ExtractSkinAndAnimations(root, buffers, mIdx, gltfPath);
                meshes[meshGuid] = new GltfImportedMeshAsset(meshData, defMatGuid, skin, anims);
            }
        }

        return (meshes, materials);
    }

    private static WebMaterialDefinition ExtractGltfMaterial(string matGuid, JsonElement mEl, int idx)
    {
        string name = mEl.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String
            ? nEl.GetString()!
            : $"gltf_mat_{idx}";
        float[] baseColor = { 1f, 1f, 1f, 1f };
        float metallic = 1f, roughness = 1f;
        if (mEl.TryGetProperty("pbrMetallicRoughness", out JsonElement pbr) && pbr.ValueKind == JsonValueKind.Object)
        {
            if (pbr.TryGetProperty("baseColorFactor", out JsonElement bc) && bc.ValueKind == JsonValueKind.Array && bc.GetArrayLength() == 4)
                baseColor = ReadJsonFloatArray(bc, 4);
            if (pbr.TryGetProperty("metallicFactor", out JsonElement mf) && mf.TryGetSingle(out float mfv)) metallic = mfv;
            if (pbr.TryGetProperty("roughnessFactor", out JsonElement rf) && rf.TryGetSingle(out float rfv)) roughness = rfv;
        }
        float[] emissive = mEl.TryGetProperty("emissiveFactor", out JsonElement ef) && ef.ValueKind == JsonValueKind.Array && ef.GetArrayLength() == 3
            ? ReadJsonFloatArray(ef, 3)
            : new[] { 0f, 0f, 0f };
        if (mEl.TryGetProperty("extensions", out JsonElement mExts)
            && mExts.ValueKind == JsonValueKind.Object
            && mExts.TryGetProperty("KHR_materials_emissive_strength", out JsonElement esExt)
            && esExt.ValueKind == JsonValueKind.Object
            && esExt.TryGetProperty("emissiveStrength", out JsonElement esVal)
            && esVal.TryGetSingle(out float emStrength) && float.IsFinite(emStrength) && emStrength >= 0f)
        {
            emissive = new[] { emissive[0] * emStrength, emissive[1] * emStrength, emissive[2] * emStrength };
        }
        string alphaMode = mEl.TryGetProperty("alphaMode", out JsonElement am) && am.ValueKind == JsonValueKind.String
            ? am.GetString()!
            : "OPAQUE";
        float alphaCutoff = mEl.TryGetProperty("alphaCutoff", out JsonElement ac) && ac.TryGetSingle(out float acv) ? acv : 0.5f;
        bool doubleSided = mEl.TryGetProperty("doubleSided", out JsonElement ds) && ds.ValueKind == JsonValueKind.True;

        return new WebMaterialDefinition(
            matGuid, name, "pbr_direct_lit", baseColor, metallic, roughness, emissive,
            alphaMode, alphaCutoff, doubleSided, "linear", "repeat");
    }

    private static StaticMeshData ExtractPrimitiveMesh(string meshGuid, JsonElement root, JsonElement prim, byte[][] buffers)
    {
        JsonElement attrs = prim.GetProperty("attributes");
        float[] positions = ReadAccessorFloats(root, buffers, attrs.GetProperty("POSITION").GetInt32(), 3);
        int vertCount = positions.Length / 3;
        float[] normals = attrs.TryGetProperty("NORMAL", out JsonElement nAcc)
            ? ReadAccessorFloats(root, buffers, nAcc.GetInt32(), 3)
            : BuildDefaultNormals(vertCount);
        float[]? uvs = attrs.TryGetProperty("TEXCOORD_0", out JsonElement uvAcc)
            ? ReadAccessorFloats(root, buffers, uvAcc.GetInt32(), 2)
            : null;
        float[]? colors = attrs.TryGetProperty("COLOR_0", out JsonElement colAcc)
            ? ReadAccessorColorRgb(root, buffers, colAcc.GetInt32())
            : null;
        ushort[]? joints0 = attrs.TryGetProperty("JOINTS_0", out JsonElement jAcc)
            ? ReadAccessorUShortVec4(root, buffers, jAcc.GetInt32())
            : null;
        float[]? weights0 = attrs.TryGetProperty("WEIGHTS_0", out JsonElement wAcc)
            ? ReadAccessorFloats(root, buffers, wAcc.GetInt32(), 4)
            : null;

        uint[] idxU32 = prim.TryGetProperty("indices", out JsonElement iAcc)
            ? ReadAccessorIndices(root, buffers, iAcc.GetInt32())
            : Enumerable.Range(0, vertCount).Select(static i => (uint)i).ToArray();

        ushort[]? idxU16 = null;
        if (vertCount <= ushort.MaxValue && idxU32.All(static x => x <= ushort.MaxValue))
        {
            idxU16 = new ushort[idxU32.Length];
            for (int i = 0; i < idxU32.Length; ++i) idxU16[i] = (ushort)idxU32[i];
        }

        float[] posMin = { float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity };
        float[] posMax = { float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity };
        for (int v = 0; v < vertCount; ++v)
        {
            float x = positions[v * 3], y = positions[v * 3 + 1], z = positions[v * 3 + 2];
            if (x < posMin[0]) posMin[0] = x; if (y < posMin[1]) posMin[1] = y; if (z < posMin[2]) posMin[2] = z;
            if (x > posMax[0]) posMax[0] = x; if (y > posMax[1]) posMax[1] = y; if (z > posMax[2]) posMax[2] = z;
        }

        return new StaticMeshData(
            meshGuid, positions, colors, uvs, normals, idxU16, posMin, posMax,
            idxU16 is null ? idxU32 : null, joints0, weights0);
    }

    private static (GltfImportedSkinData? Skin, IReadOnlyList<GltfImportedAnimClip> Animations) ExtractSkinAndAnimations(
        JsonElement root,
        byte[][] buffers,
        int meshIdx,
        string gltfPath)
    {
        if (!root.TryGetProperty("nodes", out JsonElement nodesEl) || nodesEl.ValueKind != JsonValueKind.Array ||
            !root.TryGetProperty("skins", out JsonElement skinsEl) || skinsEl.ValueKind != JsonValueKind.Array)
            return (null, Array.Empty<GltfImportedAnimClip>());

        int? skinIdx = null;
        int meshNodeIdx = -1;
        int ni = 0;
        foreach (JsonElement nEl in nodesEl.EnumerateArray())
        {
            if (nEl.TryGetProperty("mesh", out JsonElement me) && me.GetInt32() == meshIdx &&
                nEl.TryGetProperty("skin", out JsonElement se))
            {
                skinIdx = se.GetInt32();
                meshNodeIdx = ni;
                break;
            }
            ni++;
        }
        if (!skinIdx.HasValue) return (null, Array.Empty<GltfImportedAnimClip>());

        JsonElement skinEl = skinsEl[skinIdx.Value];
        string skinName = skinEl.TryGetProperty("name", out JsonElement sn) && sn.ValueKind == JsonValueKind.String
            ? sn.GetString()!
            : $"skin_{skinIdx.Value}";
        int[] srcJoints = skinEl.GetProperty("joints").EnumerateArray().Select(static j => j.GetInt32()).ToArray();
        float[] ibm = skinEl.TryGetProperty("inverseBindMatrices", out JsonElement ibmAcc)
            ? ReadAccessorFloats(root, buffers, ibmAcc.GetInt32(), 16)
            : BuildIdentityMatrices(srcJoints.Length);

        // Build parent lookup across source nodes to include skeleton root and joint hierarchy cleanly.
        int totalNodes = nodesEl.GetArrayLength();
        var parentOf = new int[totalNodes];
        Array.Fill(parentOf, -1);
        for (int i = 0; i < totalNodes; ++i)
        {
            if (nodesEl[i].TryGetProperty("children", out JsonElement kids) && kids.ValueKind == JsonValueKind.Array)
                foreach (JsonElement k in kids.EnumerateArray()) parentOf[k.GetInt32()] = i;
        }

        var includedSrcNodes = new HashSet<int>(srcJoints);
        foreach (int j in srcJoints)
        {
            int cur = parentOf[j];
            while (cur >= 0 && cur != meshNodeIdx)
            {
                // Include non-mesh ancestor joint/root nodes up to skin.skeleton if specified.
                if (nodesEl[cur].TryGetProperty("mesh", out _)) break;
                includedSrcNodes.Add(cur);
                if (skinEl.TryGetProperty("skeleton", out JsonElement skRoot) && cur == skRoot.GetInt32()) break;
                cur = parentOf[cur];
            }
        }
        if (skinEl.TryGetProperty("skeleton", out JsonElement skEl) && skEl.GetInt32() != meshNodeIdx)
            includedSrcNodes.Add(skEl.GetInt32());

        // Order skeleton nodes deterministically in ascending source node index.
        int[] orderedSrc = includedSrcNodes.OrderBy(static i => i).ToArray();
        var localBySrc = new Dictionary<int, int>(orderedSrc.Length);
        for (int i = 0; i < orderedSrc.Length; ++i) localBySrc[orderedSrc[i]] = i;

        var skelNodes = new List<GltfImportedJointNode>(orderedSrc.Length);
        var localByName = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < orderedSrc.Length; ++i)
        {
            int srcIdx = orderedSrc[i];
            JsonElement nEl = nodesEl[srcIdx];
            string jName = nEl.TryGetProperty("name", out JsonElement jn) && jn.ValueKind == JsonValueKind.String
                ? jn.GetString()!
                : $"joint_{srcIdx}";
            int? parentLocal = parentOf[srcIdx] >= 0 && localBySrc.TryGetValue(parentOf[srcIdx], out int pl) ? pl : null;
            var (t, r, s) = ReadNodeLocalTrs(nEl, jName);
            skelNodes.Add(new GltfImportedJointNode(i, jName, parentLocal, t, r, s));
            localByName.TryAdd(jName, i);
        }

        int[] jointLocals = srcJoints.Select(j => localBySrc[j]).ToArray();
        int skelRootLocal = skinEl.TryGetProperty("skeleton", out JsonElement skRoot2) && localBySrc.TryGetValue(skRoot2.GetInt32(), out int rl)
            ? rl
            : jointLocals[0];
        var skinData = new GltfImportedSkinData(skinName, skelNodes, jointLocals, skelRootLocal, ibm);

        // Extract embedded animations targeting these skeleton nodes.
        var clips = new List<GltfImportedAnimClip>();
        var seenClipNames = new HashSet<string>(StringComparer.Ordinal);
        ExtractClipsFromDocument(root, buffers, idx => localBySrc.TryGetValue(idx, out int l) ? l : null, clips, seenClipNames);

        // Auto-discover companion *.anim.gltf clip files in the same content directory matched by joint name.
        string? dir = Path.GetDirectoryName(gltfPath);
        string stem = Path.GetFileNameWithoutExtension(gltfPath);
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
        {
            foreach (string animFile in Directory.EnumerateFiles(dir, "*.anim.gltf").OrderBy(static p => p, StringComparer.Ordinal))
            {
                string fname = Path.GetFileName(animFile);
                if (!fname.StartsWith(stem + "_", StringComparison.OrdinalIgnoreCase)) continue;
                using JsonDocument aDoc = JsonDocument.Parse(File.ReadAllText(animFile));
                JsonElement aRoot = aDoc.RootElement;
                if (!aRoot.TryGetProperty("nodes", out JsonElement aNodes) || aNodes.ValueKind != JsonValueKind.Array) continue;
                var aNodeNames = new string[aNodes.GetArrayLength()];
                for (int i = 0; i < aNodeNames.Length; ++i)
                    aNodeNames[i] = aNodes[i].TryGetProperty("name", out JsonElement an) && an.ValueKind == JsonValueKind.String ? an.GetString()! : "";
                byte[][] aBuffers = LoadBuffers(aRoot, dir);
                ExtractClipsFromDocument(
                    aRoot, aBuffers,
                    idx => idx >= 0 && idx < aNodeNames.Length && localByName.TryGetValue(aNodeNames[idx], out int l) ? l : null,
                    clips, seenClipNames);
            }
        }

        return (skinData, clips);
    }

    private static void ExtractClipsFromDocument(
        JsonElement root,
        byte[][] buffers,
        Func<int, int?> mapSourceNodeToLocal,
        List<GltfImportedAnimClip> output,
        HashSet<string> seenNames)
    {
        if (!root.TryGetProperty("animations", out JsonElement animsEl) || animsEl.ValueKind != JsonValueKind.Array)
            return;

        int clipIdx = 0;
        foreach (JsonElement aEl in animsEl.EnumerateArray())
        {
            string clipName = aEl.TryGetProperty("name", out JsonElement cn) && cn.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(cn.GetString())
                ? cn.GetString()!
                : $"clip_{clipIdx}";
            clipIdx++;
            if (!aEl.TryGetProperty("samplers", out JsonElement samplersEl) || !aEl.TryGetProperty("channels", out JsonElement channelsEl))
                continue;

            var channels = new List<GltfImportedAnimChannel>();
            foreach (JsonElement chEl in channelsEl.EnumerateArray())
            {
                if (!chEl.TryGetProperty("target", out JsonElement tgt) ||
                    !tgt.TryGetProperty("node", out JsonElement nEl) ||
                    !tgt.TryGetProperty("path", out JsonElement pEl))
                    continue;
                int? localTarget = mapSourceNodeToLocal(nEl.GetInt32());
                if (!localTarget.HasValue) continue;
                string path = pEl.GetString() ?? "";
                int comps = path switch
                {
                    "translation" or "scale" => 3,
                    "rotation" => 4,
                    _ => 0,
                };
                if (comps == 0) continue;

                JsonElement samp = samplersEl[chEl.GetProperty("sampler").GetInt32()];
                string interp = samp.TryGetProperty("interpolation", out JsonElement ie) && ie.ValueKind == JsonValueKind.String
                    ? ie.GetString()!
                    : "LINEAR";
                float[] times = ReadAccessorFloats(root, buffers, samp.GetProperty("input").GetInt32(), 1);
                float[] values = ReadAccessorFloats(root, buffers, samp.GetProperty("output").GetInt32(), comps);
                channels.Add(new GltfImportedAnimChannel(localTarget.Value, path, interp, times, values, comps));
            }

            if (channels.Count > 0 && seenNames.Add(clipName))
                output.Add(new GltfImportedAnimClip(clipName, channels));
        }
    }

    private static byte[][] LoadBuffers(JsonElement root, string gltfDir)
    {
        if (!root.TryGetProperty("buffers", out JsonElement bufsEl) || bufsEl.ValueKind != JsonValueKind.Array)
            return Array.Empty<byte[]>();
        var list = new List<byte[]>();
        foreach (JsonElement b in bufsEl.EnumerateArray())
        {
            string uri = b.GetProperty("uri").GetString() ?? "";
            if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                int comma = uri.IndexOf(',');
                if (comma < 0) throw new InvalidDataException("[WE_GLTF] Malformed data URI buffer.");
                list.Add(Convert.FromBase64String(uri[(comma + 1)..]));
            }
            else
            {
                string binPath = Path.Combine(gltfDir, Uri.UnescapeDataString(uri));
                list.Add(File.ReadAllBytes(binPath));
            }
        }
        return list.ToArray();
    }

    private static (byte[] Buf, int Offset, int Stride, int Count, int CompType) ResolveAccessor(JsonElement root, byte[][] buffers, int accIdx)
    {
        JsonElement acc = root.GetProperty("accessors")[accIdx];
        JsonElement bv = root.GetProperty("bufferViews")[acc.GetProperty("bufferView").GetInt32()];
        int bufIdx = bv.TryGetProperty("buffer", out JsonElement bi) ? bi.GetInt32() : 0;
        int bvOff = bv.TryGetProperty("byteOffset", out JsonElement bo) ? bo.GetInt32() : 0;
        int accOff = acc.TryGetProperty("byteOffset", out JsonElement ao) ? ao.GetInt32() : 0;
        int count = acc.GetProperty("count").GetInt32();
        int compType = acc.GetProperty("componentType").GetInt32();
        string type = acc.GetProperty("type").GetString()!;
        int elemSize = ComponentByteSize(compType) * TypeComponentCount(type);
        int stride = bv.TryGetProperty("byteStride", out JsonElement bs) && bs.GetInt32() > 0 ? bs.GetInt32() : elemSize;
        return (buffers[bufIdx], bvOff + accOff, stride, count, compType);
    }

    private static float[] ReadAccessorFloats(JsonElement root, byte[][] buffers, int accIdx, int components)
    {
        var (buf, off, stride, count, compType) = ResolveAccessor(root, buffers, accIdx);
        if (compType != FloatType)
            throw new InvalidDataException($"[WE_GLTF] Expected FLOAT accessor at index {accIdx}, got componentType={compType}.");
        var outArr = new float[count * components];
        for (int i = 0; i < count; ++i)
        {
            int row = off + i * stride;
            for (int c = 0; c < components; ++c)
                outArr[i * components + c] = BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(row + c * 4, 4));
        }
        return outArr;
    }

    private static float[] ReadAccessorColorRgb(JsonElement root, byte[][] buffers, int accIdx)
    {
        JsonElement acc = root.GetProperty("accessors")[accIdx];
        int srcComps = TypeComponentCount(acc.GetProperty("type").GetString()!);
        float[] raw = ReadAccessorFloats(root, buffers, accIdx, srcComps);
        if (srcComps == 3) return raw;
        int count = raw.Length / srcComps;
        var rgb = new float[count * 3];
        for (int i = 0; i < count; ++i)
        {
            rgb[i * 3] = raw[i * srcComps];
            rgb[i * 3 + 1] = raw[i * srcComps + 1];
            rgb[i * 3 + 2] = raw[i * srcComps + 2];
        }
        return rgb;
    }

    private static ushort[] ReadAccessorUShortVec4(JsonElement root, byte[][] buffers, int accIdx)
    {
        var (buf, off, stride, count, compType) = ResolveAccessor(root, buffers, accIdx);
        var outArr = new ushort[count * 4];
        for (int i = 0; i < count; ++i)
        {
            int row = off + i * stride;
            for (int c = 0; c < 4; ++c)
            {
                outArr[i * 4 + c] = compType switch
                {
                    UByteType => buf[row + c],
                    UShortType => BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(row + c * 2, 2)),
                    _ => throw new InvalidDataException($"[WE_GLTF] Unsupported JOINTS_0 componentType={compType}."),
                };
            }
        }
        return outArr;
    }

    private static uint[] ReadAccessorIndices(JsonElement root, byte[][] buffers, int accIdx)
    {
        var (buf, off, stride, count, compType) = ResolveAccessor(root, buffers, accIdx);
        var outArr = new uint[count];
        for (int i = 0; i < count; ++i)
        {
            int row = off + i * stride;
            outArr[i] = compType switch
            {
                UByteType => buf[row],
                UShortType => BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(row, 2)),
                UIntType => BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(row, 4)),
                _ => throw new InvalidDataException($"[WE_GLTF] Unsupported index componentType={compType}."),
            };
        }
        return outArr;
    }

    private static int ComponentByteSize(int compType) => compType switch
    {
        ByteType or UByteType => 1,
        ShortType or UShortType => 2,
        UIntType or FloatType => 4,
        _ => throw new InvalidDataException($"[WE_GLTF] Unsupported componentType={compType}."),
    };

    private static int TypeComponentCount(string type) => type switch
    {
        "SCALAR" => 1,
        "VEC2" => 2,
        "VEC3" => 3,
        "VEC4" => 4,
        "MAT4" => 16,
        _ => throw new InvalidDataException($"[WE_GLTF] Unsupported accessor type '{type}'."),
    };

    // Parses glTF node TRS or decomposes equivalent column-major 4x4 matrix, rejecting shear or conflicting TRS+matrix (M11).
    private static (float[] Translation, float[] RotationQuat, float[] Scale) ReadNodeLocalTrs(JsonElement nodeEl, string nodeName)
    {
        bool hasMatrix = nodeEl.TryGetProperty("matrix", out JsonElement matEl);
        bool hasT = nodeEl.TryGetProperty("translation", out JsonElement tEl);
        bool hasR = nodeEl.TryGetProperty("rotation", out JsonElement rEl);
        bool hasS = nodeEl.TryGetProperty("scale", out JsonElement sEl);

        if (hasMatrix && (hasT || hasR || hasS))
            throw new InvalidDataException($"[WE_GLTF] Node '{nodeName}' defines both 'matrix' and TRS properties.");

        if (!hasMatrix)
        {
            return (
                hasT ? ReadJsonFloatArray(tEl, 3) : new[] { 0f, 0f, 0f },
                hasR ? ReadJsonFloatArray(rEl, 4) : new[] { 0f, 0f, 0f, 1f },
                hasS ? ReadJsonFloatArray(sEl, 3) : new[] { 1f, 1f, 1f });
        }

        if (matEl.ValueKind != JsonValueKind.Array || matEl.GetArrayLength() != 16)
            throw new InvalidDataException($"[WE_GLTF] Node '{nodeName}' matrix must contain 16 floats.");
        float[] cm = ReadJsonFloatArray(matEl, 16);
        for (int i = 0; i < 16; ++i)
            if (!float.IsFinite(cm[i]))
                throw new InvalidDataException($"[WE_GLTF] Node '{nodeName}' matrix contains non-finite value.");
        if (MathF.Abs(cm[3]) > 1e-4f || MathF.Abs(cm[7]) > 1e-4f || MathF.Abs(cm[11]) > 1e-4f || MathF.Abs(cm[15] - 1f) > 1e-4f)
            throw new InvalidDataException($"[WE_GLTF] Node '{nodeName}' matrix is not a valid affine transform.");

        // Column-major glTF T*R*S maps directly to row-vector System.Numerics Matrix4x4 S*R*T layout.
        var m = new Matrix4x4(
            cm[0], cm[1], cm[2], cm[3],
            cm[4], cm[5], cm[6], cm[7],
            cm[8], cm[9], cm[10], cm[11],
            cm[12], cm[13], cm[14], cm[15]);
        if (!Matrix4x4.Decompose(m, out Vector3 scale, out Quaternion rot, out Vector3 trans))
            throw new InvalidDataException($"[WE_GLTF] Node '{nodeName}' matrix cannot be decomposed into TRS.");

        rot = Quaternion.Normalize(rot);
        Matrix4x4 recomposed = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rot) * Matrix4x4.CreateTranslation(trans);
        float maxErr = MaxMatrixAbsDiff(m, recomposed);
        if (maxErr > 1e-3f)
            throw new InvalidDataException($"[WE_GLTF] Node '{nodeName}' matrix contains unsupported shear/non-TRS transform (maxErr={maxErr:0.####}).");

        if (rot.W < 0f || (rot.W == 0f && (rot.X < 0f || (rot.X == 0f && (rot.Y < 0f || (rot.Y == 0f && rot.Z < 0f))))))
            rot = -rot;

        return (
            new[] { GltfTransformMath.CleanZero(trans.X), GltfTransformMath.CleanZero(trans.Y), GltfTransformMath.CleanZero(trans.Z) },
            new[] { GltfTransformMath.CleanZero(rot.X), GltfTransformMath.CleanZero(rot.Y), GltfTransformMath.CleanZero(rot.Z), GltfTransformMath.CleanZero(rot.W) },
            new[] { GltfTransformMath.CleanZero(scale.X), GltfTransformMath.CleanZero(scale.Y), GltfTransformMath.CleanZero(scale.Z) });
    }

    private static float MaxMatrixAbsDiff(Matrix4x4 a, Matrix4x4 b)
    {
        float d = 0f;
        d = MathF.Max(d, MathF.Abs(a.M11 - b.M11)); d = MathF.Max(d, MathF.Abs(a.M12 - b.M12)); d = MathF.Max(d, MathF.Abs(a.M13 - b.M13)); d = MathF.Max(d, MathF.Abs(a.M14 - b.M14));
        d = MathF.Max(d, MathF.Abs(a.M21 - b.M21)); d = MathF.Max(d, MathF.Abs(a.M22 - b.M22)); d = MathF.Max(d, MathF.Abs(a.M23 - b.M23)); d = MathF.Max(d, MathF.Abs(a.M24 - b.M24));
        d = MathF.Max(d, MathF.Abs(a.M31 - b.M31)); d = MathF.Max(d, MathF.Abs(a.M32 - b.M32)); d = MathF.Max(d, MathF.Abs(a.M33 - b.M33)); d = MathF.Max(d, MathF.Abs(a.M34 - b.M34));
        d = MathF.Max(d, MathF.Abs(a.M41 - b.M41)); d = MathF.Max(d, MathF.Abs(a.M42 - b.M42)); d = MathF.Max(d, MathF.Abs(a.M43 - b.M43)); d = MathF.Max(d, MathF.Abs(a.M44 - b.M44));
        return d;
    }

    private static float[] ReadJsonFloatArray(JsonElement arr, int count)
    {
        var res = new float[count];
        for (int i = 0; i < count; ++i) res[i] = arr[i].GetSingle();
        return res;
    }

    private static float[] BuildDefaultNormals(int vertCount)
    {
        var n = new float[vertCount * 3];
        for (int i = 0; i < vertCount; ++i) n[i * 3 + 1] = 1f;
        return n;
    }

    private static float[] BuildIdentityMatrices(int count)
    {
        var m = new float[count * 16];
        for (int i = 0; i < count; ++i)
        {
            int b = i * 16;
            m[b] = 1f; m[b + 5] = 1f; m[b + 10] = 1f; m[b + 15] = 1f;
        }
        return m;
    }

    private static byte[] ParseGuidBigEndianBytes(string canonicalGuid)
    {
        string hex = canonicalGuid.Replace("-", "", StringComparison.Ordinal);
        return Convert.FromHexString(hex);
    }

    private static string FormatGuidBytes(ReadOnlySpan<byte> b)
    {
        string hex = Convert.ToHexString(b).ToLowerInvariant();
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..32]}";
    }
}
