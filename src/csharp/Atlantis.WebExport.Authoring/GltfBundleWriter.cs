using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Atlantis.Experiment.Authoring;

namespace Atlantis.WebExport.Authoring;

internal sealed record StagedWebTexture(string TextureGuid, string RelativeUri, string MimeType, string Sha256);

internal sealed record GltfWriteOutput(
    string GltfJson,
    byte[] BinBytes,
    int MeshCount,
    int MaterialCount,
    int SkinCount,
    int AnimationCount,
    IReadOnlyList<string> ExtensionsUsed,
    IReadOnlyList<WebMaterialSummary> MaterialSummaries,
    IReadOnlyList<string> AnimationNames);

// Emits byte-deterministic glTF 2.0 with PBR materials/textures (KHR_materials_*), skinned meshes, skeletons, and animations (Spec 0347 + 0355).
internal static class GltfBundleWriter
{
    private const int ArrayBufferTarget = 34962;
    private const int ElementArrayBufferTarget = 34963;
    private const int UnsignedShortType = 5123;
    private const int UnsignedIntType = 5125;
    private const int FloatType = 5126;

    public static GltfWriteOutput Build(
        SceneSourceDocument scene,
        IReadOnlyList<SceneNodeView> orderedNodes,
        IReadOnlyDictionary<string, StaticMeshData> meshesByGuid,
        IReadOnlyDictionary<string, (string Label, string ProtectionMode)> nodeMetaByGuid,
        IReadOnlyDictionary<string, WebMaterialDefinition>? materialsByGuid = null,
        IReadOnlyDictionary<string, StagedWebTexture>? stagedTexturesByGuid = null,
        IReadOnlyDictionary<string, GltfImportedMeshAsset>? importedMeshesByGuid = null)
    {
        var bin = new MemoryStream(4096);
        var bufferViews = new List<Dictionary<string, object>>();
        var accessors = new List<Dictionary<string, object>>();

        int AppendFloatData(float[] data, string type, int components, bool withTarget, float[]? min = null, float[]? max = null)
        {
            Pad4(bin);
            int byteOffset = (int)bin.Position;
            Span<byte> tmp = stackalloc byte[4];
            for (int i = 0; i < data.Length; ++i)
            {
                BinaryPrimitives.WriteSingleLittleEndian(tmp, GltfTransformMath.CleanZero(data[i]));
                bin.Write(tmp);
            }
            int bvIdx = bufferViews.Count;
            var bv = new Dictionary<string, object>
            {
                ["buffer"] = 0,
                ["byteOffset"] = byteOffset,
                ["byteLength"] = data.Length * 4,
            };
            if (withTarget) bv["target"] = ArrayBufferTarget;
            bufferViews.Add(bv);

            var acc = new Dictionary<string, object>
            {
                ["bufferView"] = bvIdx,
                ["componentType"] = FloatType,
                ["count"] = data.Length / components,
                ["type"] = type,
            };
            if (min is not null) acc["min"] = min.Select(GltfTransformMath.CleanZero).ToArray();
            if (max is not null) acc["max"] = max.Select(GltfTransformMath.CleanZero).ToArray();
            int accIdx = accessors.Count;
            accessors.Add(acc);
            return accIdx;
        }

        int AppendUShortVec4(ushort[] data)
        {
            Pad4(bin);
            int byteOffset = (int)bin.Position;
            Span<byte> tmp = stackalloc byte[2];
            for (int i = 0; i < data.Length; ++i)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(tmp, data[i]);
                bin.Write(tmp);
            }
            int bvIdx = bufferViews.Count;
            bufferViews.Add(new Dictionary<string, object>
            {
                ["buffer"] = 0,
                ["byteOffset"] = byteOffset,
                ["byteLength"] = data.Length * 2,
                ["target"] = ArrayBufferTarget,
            });
            int accIdx = accessors.Count;
            accessors.Add(new Dictionary<string, object>
            {
                ["bufferView"] = bvIdx,
                ["componentType"] = UnsignedShortType,
                ["count"] = data.Length / 4,
                ["type"] = "VEC4",
            });
            return accIdx;
        }

        int AppendIndicesU16(ushort[] data)
        {
            Pad4(bin);
            int byteOffset = (int)bin.Position;
            Span<byte> tmp = stackalloc byte[2];
            ushort minV = ushort.MaxValue, maxV = 0;
            for (int i = 0; i < data.Length; ++i)
            {
                ushort idx = data[i];
                if (idx < minV) minV = idx;
                if (idx > maxV) maxV = idx;
                BinaryPrimitives.WriteUInt16LittleEndian(tmp, idx);
                bin.Write(tmp);
            }
            int bvIdx = bufferViews.Count;
            bufferViews.Add(new Dictionary<string, object>
            {
                ["buffer"] = 0,
                ["byteOffset"] = byteOffset,
                ["byteLength"] = data.Length * 2,
                ["target"] = ElementArrayBufferTarget,
            });
            int accIdx = accessors.Count;
            accessors.Add(new Dictionary<string, object>
            {
                ["bufferView"] = bvIdx,
                ["componentType"] = UnsignedShortType,
                ["count"] = data.Length,
                ["type"] = "SCALAR",
                ["min"] = new[] { (int)minV },
                ["max"] = new[] { (int)maxV },
            });
            return accIdx;
        }

        int AppendIndicesU32(uint[] data)
        {
            Pad4(bin);
            int byteOffset = (int)bin.Position;
            Span<byte> tmp = stackalloc byte[4];
            uint minV = uint.MaxValue, maxV = 0;
            for (int i = 0; i < data.Length; ++i)
            {
                uint idx = data[i];
                if (idx < minV) minV = idx;
                if (idx > maxV) maxV = idx;
                BinaryPrimitives.WriteUInt32LittleEndian(tmp, idx);
                bin.Write(tmp);
            }
            int bvIdx = bufferViews.Count;
            bufferViews.Add(new Dictionary<string, object>
            {
                ["buffer"] = 0,
                ["byteOffset"] = byteOffset,
                ["byteLength"] = data.Length * 4,
                ["target"] = ElementArrayBufferTarget,
            });
            int accIdx = accessors.Count;
            accessors.Add(new Dictionary<string, object>
            {
                ["bufferView"] = bvIdx,
                ["componentType"] = UnsignedIntType,
                ["count"] = data.Length,
                ["type"] = "SCALAR",
                ["min"] = new[] { minV },
                ["max"] = new[] { maxV },
            });
            return accIdx;
        }

        // 1. Emit deduplicated samplers, images, textures, and PBR materials sorted deterministically by GUID.
        var samplers = new List<Dictionary<string, object>>();
        var samplerIdxByKey = new Dictionary<(string Filter, string Addr), int>();
        var images = new List<Dictionary<string, object>>();
        var imageIdxByGuid = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var textures = new List<Dictionary<string, object>>();
        var textureIdxByKey = new Dictionary<(int ImgIdx, int SampIdx), int>();
        var gltfMaterials = new List<Dictionary<string, object>>();
        var matIdxByGuid = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var materialSummaries = new List<WebMaterialSummary>();
        var extensionsUsed = new SortedSet<string>(StringComparer.Ordinal);

        int GetOrAddSampler(string filter, string addr)
        {
            var key = (filter, addr);
            if (samplerIdxByKey.TryGetValue(key, out int existing)) return existing;
            int mag = filter == "nearest" ? 9728 : 9729;
            int min = filter == "nearest" ? 9728 : 9987;
            int wrap = addr == "clamp_to_edge" ? 33071 : 10497;
            int idx = samplers.Count;
            samplers.Add(new Dictionary<string, object>
            {
                ["magFilter"] = mag,
                ["minFilter"] = min,
                ["wrapS"] = wrap,
                ["wrapT"] = wrap,
            });
            samplerIdxByKey[key] = idx;
            return idx;
        }

        int? GetOrAddTexture(string? texGuid, string filter, string addr)
        {
            if (string.IsNullOrWhiteSpace(texGuid) || stagedTexturesByGuid is null || !stagedTexturesByGuid.TryGetValue(texGuid, out StagedWebTexture? st))
                return null;
            if (!imageIdxByGuid.TryGetValue(st.TextureGuid, out int imgIdx))
            {
                imgIdx = images.Count;
                images.Add(new Dictionary<string, object>
                {
                    ["uri"] = st.RelativeUri,
                    ["mimeType"] = st.MimeType,
                });
                imageIdxByGuid[st.TextureGuid] = imgIdx;
            }
            int sampIdx = GetOrAddSampler(filter, addr);
            var key = (imgIdx, sampIdx);
            if (!textureIdxByKey.TryGetValue(key, out int texIdx))
            {
                texIdx = textures.Count;
                textures.Add(new Dictionary<string, object>
                {
                    ["sampler"] = sampIdx,
                    ["source"] = imgIdx,
                });
                textureIdxByKey[key] = texIdx;
            }
            return texIdx;
        }

        if (materialsByGuid is not null && materialsByGuid.Count > 0)
        {
            foreach (string matGuid in materialsByGuid.Keys.OrderBy(static k => k, StringComparer.Ordinal))
            {
                WebMaterialDefinition mat = materialsByGuid[matGuid];
                var pbr = new Dictionary<string, object>
                {
                    ["baseColorFactor"] = mat.BaseColorFactor.Select(GltfTransformMath.CleanZero).ToArray(),
                    ["metallicFactor"] = GltfTransformMath.CleanZero(mat.MetallicFactor),
                    ["roughnessFactor"] = GltfTransformMath.CleanZero(mat.RoughnessFactor),
                };
                int? baseTex = GetOrAddTexture(mat.BaseColorTextureGuid, mat.Filter, mat.AddressMode);
                if (baseTex.HasValue) pbr["baseColorTexture"] = new Dictionary<string, int> { ["index"] = baseTex.Value };
                int? mrTex = GetOrAddTexture(mat.MetallicRoughnessTextureGuid, mat.Filter, mat.AddressMode);
                if (mrTex.HasValue) pbr["metallicRoughnessTexture"] = new Dictionary<string, int> { ["index"] = mrTex.Value };

                var gm = new Dictionary<string, object>
                {
                    ["name"] = mat.Name,
                    ["pbrMetallicRoughness"] = pbr,
                };

                int? normTex = GetOrAddTexture(mat.NormalMapTextureGuid, mat.Filter, mat.AddressMode);
                if (normTex.HasValue) gm["normalTexture"] = new Dictionary<string, int> { ["index"] = normTex.Value };
                int? occTex = GetOrAddTexture(mat.OcclusionTextureGuid, mat.Filter, mat.AddressMode);
                if (occTex.HasValue) gm["occlusionTexture"] = new Dictionary<string, int> { ["index"] = occTex.Value };

                var matExts = new Dictionary<string, object>();
                var usedForMat = new List<string>();

                int? emTex = GetOrAddTexture(mat.EmissiveTextureGuid, mat.Filter, mat.AddressMode);
                float[] rawEm = mat.EmissiveFactor.Select(static v => float.IsFinite(v) && v > 0f ? v : 0f).ToArray();
                float maxEm = MathF.Max(rawEm[0], MathF.Max(rawEm[1], rawEm[2]));
                bool hasEmissive = emTex.HasValue || maxEm > 0f;
                if (hasEmissive)
                {
                    if (maxEm > 1f)
                    {
                        // Normalize HDR emissive into [0,1] and carry scalar multiplier via KHR_materials_emissive_strength (M10).
                        gm["emissiveFactor"] = new[]
                        {
                            GltfTransformMath.CleanZero(Math.Clamp(rawEm[0] / maxEm, 0f, 1f)),
                            GltfTransformMath.CleanZero(Math.Clamp(rawEm[1] / maxEm, 0f, 1f)),
                            GltfTransformMath.CleanZero(Math.Clamp(rawEm[2] / maxEm, 0f, 1f)),
                        };
                        matExts["KHR_materials_emissive_strength"] = new Dictionary<string, object>
                        {
                            ["emissiveStrength"] = GltfTransformMath.CleanZero(maxEm),
                        };
                        extensionsUsed.Add("KHR_materials_emissive_strength");
                        usedForMat.Add("KHR_materials_emissive_strength");
                    }
                    else
                    {
                        gm["emissiveFactor"] = rawEm.Select(GltfTransformMath.CleanZero).ToArray();
                    }
                }
                if (emTex.HasValue)
                    gm["emissiveTexture"] = new Dictionary<string, int> { ["index"] = emTex.Value };

                if (mat.AlphaMode == "MASK")
                {
                    gm["alphaMode"] = "MASK";
                    gm["alphaCutoff"] = GltfTransformMath.CleanZero(mat.AlphaCutoff);
                }
                else if (mat.AlphaMode == "BLEND")
                {
                    gm["alphaMode"] = "BLEND";
                }
                if (mat.DoubleSided) gm["doubleSided"] = true;

                if (mat.ShadingKind == "pbr_clearcoat" && mat.ClearcoatFactor.HasValue)
                {
                    matExts["KHR_materials_clearcoat"] = new Dictionary<string, object>
                    {
                        ["clearcoatFactor"] = GltfTransformMath.CleanZero(mat.ClearcoatFactor.Value),
                        ["clearcoatRoughnessFactor"] = GltfTransformMath.CleanZero(mat.ClearcoatRoughness ?? 0f),
                    };
                    extensionsUsed.Add("KHR_materials_clearcoat");
                    usedForMat.Add("KHR_materials_clearcoat");
                }
                else if (mat.ShadingKind == "pbr_sheen" && mat.SheenColor is not null)
                {
                    matExts["KHR_materials_sheen"] = new Dictionary<string, object>
                    {
                        ["sheenColorFactor"] = mat.SheenColor.Select(GltfTransformMath.CleanZero).ToArray(),
                        ["sheenRoughnessFactor"] = GltfTransformMath.CleanZero(mat.SheenRoughness ?? 0f),
                    };
                    extensionsUsed.Add("KHR_materials_sheen");
                    usedForMat.Add("KHR_materials_sheen");
                }
                else if (mat.ShadingKind == "pbr_anisotropic" && mat.AnisotropyFactor.HasValue)
                {
                    matExts["KHR_materials_anisotropy"] = new Dictionary<string, object>
                    {
                        ["anisotropyStrength"] = GltfTransformMath.CleanZero(mat.AnisotropyFactor.Value),
                        ["anisotropyRotation"] = GltfTransformMath.CleanZero(mat.AnisotropyRotation ?? 0f),
                    };
                    extensionsUsed.Add("KHR_materials_anisotropy");
                    usedForMat.Add("KHR_materials_anisotropy");
                }
                else if (mat.ShadingKind == "unlit_textured")
                {
                    matExts["KHR_materials_unlit"] = new Dictionary<string, object>();
                    extensionsUsed.Add("KHR_materials_unlit");
                    usedForMat.Add("KHR_materials_unlit");
                }
                if (matExts.Count > 0) gm["extensions"] = matExts;

                int matIdx = gltfMaterials.Count;
                gltfMaterials.Add(gm);
                matIdxByGuid[matGuid] = matIdx;
                materialSummaries.Add(new WebMaterialSummary(matGuid, matIdx, mat.Name, mat.ShadingKind, mat.AlphaMode, usedForMat));
            }
        }

        // 2. Write shared geometry accessors ONCE per unique meshGuid, then emit deduplicated (meshGuid, matGuid) glTF meshes.
        var geomAccessorsByMesh = new Dictionary<string, (Dictionary<string, int> Attrs, int IndicesAcc)>(StringComparer.OrdinalIgnoreCase);
        foreach (string meshGuid in meshesByGuid.Keys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            StaticMeshData m = meshesByGuid[meshGuid];
            var attrs = new Dictionary<string, int>
            {
                ["POSITION"] = AppendFloatData(m.Positions, "VEC3", 3, withTarget: true, m.PosMin, m.PosMax),
                ["NORMAL"] = AppendFloatData(m.Normals, "VEC3", 3, withTarget: true),
            };
            if (m.Uvs is not null) attrs["TEXCOORD_0"] = AppendFloatData(m.Uvs, "VEC2", 2, withTarget: true);
            if (m.Colors is not null) attrs["COLOR_0"] = AppendFloatData(m.Colors, "VEC3", 3, withTarget: true);
            if (m.Joints0 is not null) attrs["JOINTS_0"] = AppendUShortVec4(m.Joints0);
            if (m.Weights0 is not null) attrs["WEIGHTS_0"] = AppendFloatData(m.Weights0, "VEC4", 4, withTarget: true);

            int idxAcc = m.Indices is not null ? AppendIndicesU16(m.Indices) : AppendIndicesU32(m.IndicesU32!);
            geomAccessorsByMesh[meshGuid] = (attrs, idxAcc);
        }

        string? EffectiveMaterialForNode(SceneNodeView n)
        {
            if (!string.IsNullOrWhiteSpace(n.MaterialGuid) && matIdxByGuid.ContainsKey(n.MaterialGuid))
                return n.MaterialGuid.ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(n.MeshGuid) && importedMeshesByGuid is not null &&
                importedMeshesByGuid.TryGetValue(n.MeshGuid, out GltfImportedMeshAsset? imp) &&
                !string.IsNullOrWhiteSpace(imp.DefaultMaterialGuid) && matIdxByGuid.ContainsKey(imp.DefaultMaterialGuid))
                return imp.DefaultMaterialGuid.ToLowerInvariant();
            return null;
        }

        var meshPairs = new SortedSet<(string MeshGuid, string MatGuid)>(
            Comparer<(string MeshGuid, string MatGuid)>.Create(static (a, b) =>
            {
                int c = StringComparer.Ordinal.Compare(a.MeshGuid, b.MeshGuid);
                return c != 0 ? c : StringComparer.Ordinal.Compare(a.MatGuid, b.MatGuid);
            }));
        foreach (SceneNodeView n in orderedNodes)
        {
            if (string.IsNullOrWhiteSpace(n.MeshGuid) || !geomAccessorsByMesh.ContainsKey(n.MeshGuid)) continue;
            meshPairs.Add((n.MeshGuid.ToLowerInvariant(), EffectiveMaterialForNode(n) ?? string.Empty));
        }

        var gltfMeshes = new List<Dictionary<string, object>>(meshPairs.Count);
        var meshIndexByPair = new Dictionary<(string MeshGuid, string MatGuid), int>();
        foreach (var pair in meshPairs)
        {
            var (attrs, idxAcc) = geomAccessorsByMesh[pair.MeshGuid];
            var prim = new Dictionary<string, object>
            {
                ["attributes"] = attrs,
                ["indices"] = idxAcc,
                ["mode"] = 4,
            };
            if (!string.IsNullOrEmpty(pair.MatGuid) && matIdxByGuid.TryGetValue(pair.MatGuid, out int mIdx))
                prim["material"] = mIdx;

            meshIndexByPair[pair] = gltfMeshes.Count;
            gltfMeshes.Add(new Dictionary<string, object>
            {
                ["name"] = string.IsNullOrEmpty(pair.MatGuid) ? $"mesh_{pair.MeshGuid}" : $"mesh_{pair.MeshGuid}_{pair.MatGuid[..8]}",
                ["primitives"] = new[] { prim },
            });
        }

        // 3. Emit scene nodes [0..orderedNodes.Count-1] preserving 1:1 gltfNodeIndex with object_map.json.
        var gltfIdxByNodeId = new Dictionary<int, int>(orderedNodes.Count);
        for (int i = 0; i < orderedNodes.Count; ++i) gltfIdxByNodeId[orderedNodes[i].NodeId] = i;

        var childrenByParent = new Dictionary<int, List<int>>();
        var rootIndices = new List<int>();
        for (int i = 0; i < orderedNodes.Count; ++i)
        {
            SceneNodeView n = orderedNodes[i];
            if (n.ParentNodeId.HasValue && gltfIdxByNodeId.TryGetValue(n.ParentNodeId.Value, out int parentIdx))
            {
                if (!childrenByParent.TryGetValue(parentIdx, out List<int>? list))
                    childrenByParent[parentIdx] = list = new List<int>();
                list.Add(i);
            }
            else
            {
                rootIndices.Add(i);
            }
        }

        var cameras = new List<Dictionary<string, object>>();
        var gltfNodes = new List<Dictionary<string, object>>(orderedNodes.Count);
        for (int i = 0; i < orderedNodes.Count; ++i)
        {
            SceneNodeView n = orderedNodes[i];
            string guid = n.Guid.ToString().ToLowerInvariant();
            (string label, string protMode) = nodeMetaByGuid.TryGetValue(guid, out var meta) ? meta : ($"node_{n.NodeId}", "read_only");
            float[] quat = GltfTransformMath.EulerYxzToCanonicalQuaternion(n.Rotation);

            var gn = new Dictionary<string, object>
            {
                ["name"] = label,
                ["translation"] = n.Position.Select(GltfTransformMath.CleanZero).ToArray(),
                ["rotation"] = quat,
                ["scale"] = n.Scale.Select(GltfTransformMath.CleanZero).ToArray(),
            };
            if (childrenByParent.TryGetValue(i, out List<int>? kids) && kids.Count > 0)
                gn["children"] = kids;
            if (!string.IsNullOrWhiteSpace(n.MeshGuid))
            {
                var key = (n.MeshGuid.ToLowerInvariant(), EffectiveMaterialForNode(n) ?? string.Empty);
                if (meshIndexByPair.TryGetValue(key, out int mIdx)) gn["mesh"] = mIdx;
            }

            var extrasAtlantis = new Dictionary<string, object>
            {
                ["nodeId"] = n.NodeId,
                ["entityGuid"] = guid,
                ["label"] = label,
                ["protectionMode"] = protMode,
            };

            if (TryParseCamera(n.TrailingTokens, out float fovY, out float nearZ, out float farZ))
            {
                int camIdx = cameras.Count;
                cameras.Add(new Dictionary<string, object>
                {
                    ["name"] = label,
                    ["type"] = "perspective",
                    ["perspective"] = new Dictionary<string, object>
                    {
                        ["aspectRatio"] = 16.0 / 9.0,
                        ["yfov"] = fovY,
                        ["znear"] = nearZ,
                        ["zfar"] = farZ,
                    },
                });
                gn["camera"] = camIdx;
                extrasAtlantis["isActiveCamera"] = scene.ActiveCameraNodeId == n.NodeId;
            }
            if (TryParseLight(n.TrailingTokens, out string lightKind, out float[] color, out float intensity))
            {
                extrasAtlantis["light"] = new Dictionary<string, object>
                {
                    ["kind"] = lightKind,
                    ["color"] = color,
                    ["intensity"] = intensity,
                };
            }

            gn["extras"] = new Dictionary<string, object> { ["atlantis"] = extrasAtlantis };
            gltfNodes.Add(gn);
        }

        // 4. Emit per-instance skeleton joint subtrees, skins[], and remapped animations[] for skinned entities.
        var gltfSkins = new List<Dictionary<string, object>>();
        var gltfAnimations = new List<Dictionary<string, object>>();
        var emittedAnimNames = new List<string>();
        var animNameCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        if (importedMeshesByGuid is not null && importedMeshesByGuid.Count > 0)
        {
            for (int i = 0; i < orderedNodes.Count; ++i)
            {
                SceneNodeView n = orderedNodes[i];
                if (string.IsNullOrWhiteSpace(n.MeshGuid) ||
                    !importedMeshesByGuid.TryGetValue(n.MeshGuid, out GltfImportedMeshAsset? imp) ||
                    imp.Skin is null)
                    continue;

                GltfImportedSkinData skin = imp.Skin;
                int baseJointNodeIdx = gltfNodes.Count;
                var jointChildren = new Dictionary<int, List<int>>();
                var topLevelSkeletonNodes = new List<int>();

                for (int k = 0; k < skin.SkeletonNodes.Count; ++k)
                {
                    GltfImportedJointNode jn = skin.SkeletonNodes[k];
                    int exportedIdx = baseJointNodeIdx + k;
                    if (jn.ParentLocalIndex.HasValue)
                    {
                        int pExp = baseJointNodeIdx + jn.ParentLocalIndex.Value;
                        if (!jointChildren.TryGetValue(pExp, out List<int>? jKids))
                            jointChildren[pExp] = jKids = new List<int>();
                        jKids.Add(exportedIdx);
                    }
                    else
                    {
                        topLevelSkeletonNodes.Add(exportedIdx);
                    }
                }

                for (int k = 0; k < skin.SkeletonNodes.Count; ++k)
                {
                    GltfImportedJointNode jn = skin.SkeletonNodes[k];
                    int exportedIdx = baseJointNodeIdx + k;
                    var jNode = new Dictionary<string, object>
                    {
                        ["name"] = jn.Name,
                        ["translation"] = jn.Translation.Select(GltfTransformMath.CleanZero).ToArray(),
                        ["rotation"] = jn.RotationQuat.Select(GltfTransformMath.CleanZero).ToArray(),
                        ["scale"] = jn.Scale.Select(GltfTransformMath.CleanZero).ToArray(),
                    };
                    if (jointChildren.TryGetValue(exportedIdx, out List<int>? jKids) && jKids.Count > 0)
                        jNode["children"] = jKids;
                    gltfNodes.Add(jNode);
                }

                // Attach skeleton roots underneath entity node i so moving entity i moves both skin & joints together.
                if (topLevelSkeletonNodes.Count > 0)
                {
                    if (!gltfNodes[i].TryGetValue("children", out object? existingObj) || existingObj is not List<int> entityKids)
                    {
                        entityKids = new List<int>();
                        gltfNodes[i]["children"] = entityKids;
                    }
                    entityKids.AddRange(topLevelSkeletonNodes);
                }

                int ibmAcc = AppendFloatData(skin.InverseBindMatrices, "MAT4", 16, withTarget: false);
                int skinIdx = gltfSkins.Count;
                gltfSkins.Add(new Dictionary<string, object>
                {
                    ["name"] = skin.Name,
                    ["joints"] = skin.JointLocalIndices.Select(jl => baseJointNodeIdx + jl).ToArray(),
                    ["inverseBindMatrices"] = ibmAcc,
                    ["skeleton"] = baseJointNodeIdx + skin.SkeletonRootLocalIndex,
                });
                gltfNodes[i]["skin"] = skinIdx;

                foreach (GltfImportedAnimClip clip in imp.Animations)
                {
                    var samplersArr = new List<Dictionary<string, object>>(clip.Channels.Count);
                    var channelsArr = new List<Dictionary<string, object>>(clip.Channels.Count);
                    foreach (GltfImportedAnimChannel ch in clip.Channels)
                    {
                        float tMin = ch.InputTimes.Min();
                        float tMax = ch.InputTimes.Max();
                        int inAcc = AppendFloatData(ch.InputTimes, "SCALAR", 1, withTarget: false, new[] { tMin }, new[] { tMax });
                        string outType = ch.OutputComponents == 4 ? "VEC4" : "VEC3";
                        int outAcc = AppendFloatData(ch.OutputValues, outType, ch.OutputComponents, withTarget: false);
                        int sampIdx = samplersArr.Count;
                        samplersArr.Add(new Dictionary<string, object>
                        {
                            ["input"] = inAcc,
                            ["interpolation"] = ch.Interpolation,
                            ["output"] = outAcc,
                        });
                        channelsArr.Add(new Dictionary<string, object>
                        {
                            ["sampler"] = sampIdx,
                            ["target"] = new Dictionary<string, object>
                            {
                                ["node"] = baseJointNodeIdx + ch.TargetLocalNodeIndex,
                                ["path"] = ch.Path,
                            },
                        });
                    }

                    string uniqueName = clip.Name;
                    if (animNameCounts.TryGetValue(clip.Name, out int prevCount))
                    {
                        animNameCounts[clip.Name] = prevCount + 1;
                        uniqueName = $"{skin.Name}_{clip.Name}";
                    }
                    else
                    {
                        animNameCounts[clip.Name] = 1;
                    }
                    emittedAnimNames.Add(uniqueName);
                    gltfAnimations.Add(new Dictionary<string, object>
                    {
                        ["name"] = uniqueName,
                        ["samplers"] = samplersArr,
                        ["channels"] = channelsArr,
                    });
                }
            }
        }

        Pad4(bin);
        byte[] binBytes = bin.ToArray();

        var root = new Dictionary<string, object>
        {
            ["asset"] = new Dictionary<string, object>
            {
                ["version"] = "2.0",
                ["generator"] = "Atlantis.WebExport.Authoring/2",
            },
            ["scene"] = 0,
            ["scenes"] = new[]
            {
                new Dictionary<string, object>
                {
                    ["name"] = "atlantis_scene",
                    ["nodes"] = rootIndices,
                },
            },
            ["nodes"] = gltfNodes,
        };
        if (extensionsUsed.Count > 0) root["extensionsUsed"] = extensionsUsed.ToList();
        if (cameras.Count > 0) root["cameras"] = cameras;
        if (samplers.Count > 0) root["samplers"] = samplers;
        if (images.Count > 0) root["images"] = images;
        if (textures.Count > 0) root["textures"] = textures;
        if (gltfMaterials.Count > 0) root["materials"] = gltfMaterials;
        if (gltfMeshes.Count > 0) root["meshes"] = gltfMeshes;
        if (gltfSkins.Count > 0) root["skins"] = gltfSkins;
        if (gltfAnimations.Count > 0) root["animations"] = gltfAnimations;
        if (accessors.Count > 0)
        {
            root["accessors"] = accessors;
            root["bufferViews"] = bufferViews;
            root["buffers"] = new[]
            {
                new Dictionary<string, object>
                {
                    ["uri"] = "scene.bin",
                    ["byteLength"] = binBytes.Length,
                },
            };
        }

        string json = JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true })
            .Replace("\r\n", "\n") + "\n";
        return new GltfWriteOutput(
            json, binBytes, gltfMeshes.Count, gltfMaterials.Count, gltfSkins.Count, gltfAnimations.Count,
            extensionsUsed.ToList(), materialSummaries, emittedAnimNames);
    }

    private static void Pad4(MemoryStream ms)
    {
        while (ms.Position % 4 != 0) ms.WriteByte(0);
    }

    private static bool TryParseCamera(string trailing, out float fovY, out float nearZ, out float farZ)
    {
        fovY = 1.04719758f; nearZ = 0.5f; farZ = 140f;
        if (string.IsNullOrWhiteSpace(trailing) || !trailing.Contains("camera_fov_y=", StringComparison.Ordinal))
            return false;
        foreach (string tok in trailing.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (tok.StartsWith("camera_fov_y=", StringComparison.Ordinal)) fovY = float.Parse(tok["camera_fov_y=".Length..], CultureInfo.InvariantCulture);
            else if (tok.StartsWith("camera_near_z=", StringComparison.Ordinal)) nearZ = float.Parse(tok["camera_near_z=".Length..], CultureInfo.InvariantCulture);
            else if (tok.StartsWith("camera_far_z=", StringComparison.Ordinal)) farZ = float.Parse(tok["camera_far_z=".Length..], CultureInfo.InvariantCulture);
        }
        return true;
    }

    private static bool TryParseLight(string trailing, out string kind, out float[] color, out float intensity)
    {
        kind = "directional"; color = new[] { 1f, 1f, 1f }; intensity = 1f;
        if (string.IsNullOrWhiteSpace(trailing) || !trailing.Contains("light=", StringComparison.Ordinal))
            return false;
        string[] toks = trailing.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < toks.Length; ++i)
        {
            if (toks[i].StartsWith("light=", StringComparison.Ordinal)) kind = toks[i]["light=".Length..];
            else if (toks[i].StartsWith("color=", StringComparison.Ordinal) && i + 2 < toks.Length)
            {
                color = new[]
                {
                    float.Parse(toks[i]["color=".Length..], CultureInfo.InvariantCulture),
                    float.Parse(toks[++i], CultureInfo.InvariantCulture),
                    float.Parse(toks[++i], CultureInfo.InvariantCulture),
                };
            }
            else if (toks[i].StartsWith("intensity=", StringComparison.Ordinal))
                intensity = float.Parse(toks[i]["intensity=".Length..], CultureInfo.InvariantCulture);
        }
        return true;
    }
}
