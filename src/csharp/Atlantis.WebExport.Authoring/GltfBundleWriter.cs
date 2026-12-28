using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Experiment.Authoring;

namespace Atlantis.WebExport.Authoring;

internal sealed record GltfWriteOutput(string GltfJson, byte[] BinBytes, int MeshCount);

// Emits byte-deterministic glTF 2.0 (scene.gltf + scene.bin) with deduplicated meshes, hierarchy, camera, and protection extras.
internal static class GltfBundleWriter
{
    private const int ArrayBufferTarget = 34962;
    private const int ElementArrayBufferTarget = 34963;
    private const int UnsignedShortType = 5123;
    private const int FloatType = 5126;

    public static GltfWriteOutput Build(
        SceneSourceDocument scene,
        IReadOnlyList<SceneNodeView> orderedNodes,
        IReadOnlyDictionary<string, StaticMeshData> meshesByGuid,
        IReadOnlyDictionary<string, (string Label, string ProtectionMode)> nodeMetaByGuid)
    {
        var bin = new MemoryStream(1024);
        var bufferViews = new List<Dictionary<string, object>>();
        var accessors = new List<Dictionary<string, object>>();
        var gltfMeshes = new List<Dictionary<string, object>>();
        var meshIndexByGuid = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        int AppendFloatVec(float[] data, string type, int components, float[]? min = null, float[]? max = null)
        {
            Pad4(bin);
            int byteOffset = (int)bin.Position;
            Span<byte> tmp = stackalloc byte[4];
            for (int i = 0; i < data.Length; ++i)
            {
                BinaryPrimitives.WriteSingleLittleEndian(tmp, GltfTransformMath.CleanZero(data[i]));
                bin.Write(tmp);
            }
            int byteLen = data.Length * 4;
            int bvIdx = bufferViews.Count;
            bufferViews.Add(new Dictionary<string, object>
            {
                ["buffer"] = 0,
                ["byteOffset"] = byteOffset,
                ["byteLength"] = byteLen,
                ["target"] = ArrayBufferTarget,
            });
            var acc = new Dictionary<string, object>
            {
                ["bufferView"] = bvIdx,
                ["componentType"] = FloatType,
                ["count"] = data.Length / components,
                ["type"] = type,
            };
            if (min is not null) acc["min"] = min;
            if (max is not null) acc["max"] = max;
            int accIdx = accessors.Count;
            accessors.Add(acc);
            return accIdx;
        }

        int AppendIndices(ushort[] data)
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
            int byteLen = data.Length * 2;
            int bvIdx = bufferViews.Count;
            bufferViews.Add(new Dictionary<string, object>
            {
                ["buffer"] = 0,
                ["byteOffset"] = byteOffset,
                ["byteLength"] = byteLen,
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

        // Emit deterministic mesh order sorted by AssetGuid.
        foreach (string meshGuid in meshesByGuid.Keys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            StaticMeshData m = meshesByGuid[meshGuid];
            int posAcc = AppendFloatVec(m.Positions, "VEC3", 3, m.PosMin, m.PosMax);
            int normAcc = AppendFloatVec(m.Normals, "VEC3", 3);
            int uvAcc = AppendFloatVec(m.Uvs, "VEC2", 2);
            int colAcc = AppendFloatVec(m.Colors, "VEC3", 3);
            int idxAcc = AppendIndices(m.Indices);

            meshIndexByGuid[meshGuid] = gltfMeshes.Count;
            gltfMeshes.Add(new Dictionary<string, object>
            {
                ["name"] = $"mesh_{meshGuid}",
                ["primitives"] = new[]
                {
                    new Dictionary<string, object>
                    {
                        ["attributes"] = new Dictionary<string, int>
                        {
                            ["POSITION"] = posAcc,
                            ["NORMAL"] = normAcc,
                            ["TEXCOORD_0"] = uvAcc,
                            ["COLOR_0"] = colAcc,
                        },
                        ["indices"] = idxAcc,
                        ["mode"] = 4,
                    },
                },
            });
        }

        Pad4(bin);
        byte[] binBytes = bin.ToArray();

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
            if (!string.IsNullOrWhiteSpace(n.MeshGuid) && meshIndexByGuid.TryGetValue(n.MeshGuid, out int mIdx))
                gn["mesh"] = mIdx;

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

        var root = new Dictionary<string, object>
        {
            ["asset"] = new Dictionary<string, object>
            {
                ["version"] = "2.0",
                ["generator"] = "Atlantis.WebExport.Authoring/1",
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
        if (cameras.Count > 0) root["cameras"] = cameras;
        if (gltfMeshes.Count > 0)
        {
            root["meshes"] = gltfMeshes;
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
        return new GltfWriteOutput(json, binBytes, gltfMeshes.Count);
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
