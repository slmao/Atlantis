using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Atlantis.Gameplay;

namespace Atlantis.WebExport.Authoring;

internal sealed record AssetCatalogEntry(string Guid, string Type, string Root, string RelativePath);

internal sealed record StaticMeshData(
    string AssetGuid,
    float[] Positions,
    float[]? Colors,
    float[]? Uvs,
    float[] Normals,
    ushort[]? Indices,
    float[] PosMin,
    float[] PosMax,
    uint[]? IndicesU32 = null,
    ushort[]? Joints0 = null,
    float[]? Weights0 = null);

// Parses atlantis_asset_catalog_source_version 1 and atlantis_static_mesh_source_version 3 directly in managed C#.
internal static class AssetCatalogMeshCodec
{
    private const string CatalogVersionLine = "atlantis_asset_catalog_source_version: 1";
    private const string MeshVersionLine = "atlantis_static_mesh_source_version: 3";

    public static Dictionary<string, AssetCatalogEntry> LoadCatalog(string catalogPath)
    {
        var result = new Dictionary<string, AssetCatalogEntry>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(catalogPath)) return result;

        string[] lines = ReadNormalizedLines(catalogPath);
        if (lines.Length == 0 || lines[0] != CatalogVersionLine)
            throw new InvalidDataException($"[WE_CATALOG] Expected '{CatalogVersionLine}' in '{catalogPath}'.");

        for (int i = 1; i < lines.Length; ++i)
        {
            string line = lines[i].Trim();
            if (!line.StartsWith("asset:", StringComparison.Ordinal)) continue;
            string? guid = null, type = null, root = null, rel = null;
            foreach (string tok in line["asset:".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (tok.StartsWith("guid=", StringComparison.Ordinal)) guid = AssetGuid.Parse(tok["guid=".Length..]).ToString().ToLowerInvariant();
                else if (tok.StartsWith("type=", StringComparison.Ordinal)) type = tok["type=".Length..];
                else if (tok.StartsWith("root=", StringComparison.Ordinal)) root = tok["root=".Length..];
                else if (tok.StartsWith("path=", StringComparison.Ordinal)) rel = tok["path=".Length..];
            }
            if (guid is not null && type is not null && root is not null && rel is not null)
                result[guid] = new AssetCatalogEntry(guid, type, root, rel);
        }
        return result;
    }

    public static StaticMeshData LoadMeshV3(string assetGuid, string meshPath)
    {
        string[] lines = ReadNormalizedLines(meshPath);
        if (lines.Length < 4 || lines[0] != MeshVersionLine)
            throw new InvalidDataException($"[WE_MESH] Expected '{MeshVersionLine}' in '{meshPath}'.");

        int vertexCount = ParsePrefixInt(lines[1], "vertex_count:", meshPath);
        int indexCount = ParsePrefixInt(lines[2], "index_count:", meshPath);
        if (vertexCount <= 0 || vertexCount > ushort.MaxValue)
            throw new InvalidDataException($"[WE_MESH] Invalid vertex_count={vertexCount} in '{meshPath}'.");
        if (indexCount <= 0 || indexCount % 3 != 0)
            throw new InvalidDataException($"[WE_MESH] Invalid index_count={indexCount} in '{meshPath}'.");

        var positions = new float[vertexCount * 3];
        var colors = new float[vertexCount * 3];
        var uvs = new float[vertexCount * 2];
        var normals = new float[vertexCount * 3];
        float[] posMin = { float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity };
        float[] posMax = { float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity };

        int cursor = 3;
        for (int v = 0; v < vertexCount; ++v)
        {
            if (cursor >= lines.Length || !lines[cursor].StartsWith("vertex:", StringComparison.Ordinal))
                throw new InvalidDataException($"[WE_MESH] Missing vertex line {v} in '{meshPath}'.");
            string[] f = lines[cursor++]["vertex:".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length != 11) throw new InvalidDataException($"[WE_MESH] Expected 11 vertex fields at {v}, got {f.Length}.");

            float px = ParseFinite(f[0]), py = ParseFinite(f[1]), pz = ParseFinite(f[2]);
            positions[v * 3] = px; positions[v * 3 + 1] = py; positions[v * 3 + 2] = pz;
            if (px < posMin[0]) posMin[0] = px; if (py < posMin[1]) posMin[1] = py; if (pz < posMin[2]) posMin[2] = pz;
            if (px > posMax[0]) posMax[0] = px; if (py > posMax[1]) posMax[1] = py; if (pz > posMax[2]) posMax[2] = pz;

            colors[v * 3] = ParseFinite(f[3]); colors[v * 3 + 1] = ParseFinite(f[4]); colors[v * 3 + 2] = ParseFinite(f[5]);
            uvs[v * 2] = ParseFinite(f[6]); uvs[v * 2 + 1] = ParseFinite(f[7]);
            normals[v * 3] = ParseFinite(f[8]); normals[v * 3 + 1] = ParseFinite(f[9]); normals[v * 3 + 2] = ParseFinite(f[10]);
        }

        var indices = new ushort[indexCount];
        int triCount = indexCount / 3;
        for (int t = 0; t < triCount; ++t)
        {
            if (cursor >= lines.Length || !lines[cursor].StartsWith("index:", StringComparison.Ordinal))
                throw new InvalidDataException($"[WE_MESH] Missing index line {t} in '{meshPath}'.");
            string[] f = lines[cursor++]["index:".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length != 3) throw new InvalidDataException($"[WE_MESH] Expected 3 indices at triangle {t}.");
            for (int k = 0; k < 3; ++k)
            {
                int idx = int.Parse(f[k], CultureInfo.InvariantCulture);
                if (idx < 0 || idx >= vertexCount) throw new InvalidDataException($"[WE_MESH] Index {idx} out of range [0, {vertexCount}).");
                indices[t * 3 + k] = (ushort)idx;
            }
        }

        return new StaticMeshData(assetGuid.ToLowerInvariant(), positions, colors, uvs, normals, indices, posMin, posMax);
    }

    private static string[] ReadNormalizedLines(string path) =>
        File.ReadAllText(path).Replace("\r\n", "\n").TrimEnd('\n').Split('\n');

    private static int ParsePrefixInt(string line, string prefix, string path)
    {
        if (!line.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException($"[WE_MESH] Expected '{prefix}' in '{path}'.");
        return int.Parse(line[prefix.Length..].Trim(), CultureInfo.InvariantCulture);
    }

    private static float ParseFinite(string token)
    {
        float v = float.Parse(token, CultureInfo.InvariantCulture);
        if (!float.IsFinite(v)) throw new InvalidDataException($"[WE_MESH] Non-finite float '{token}'.");
        return v;
    }
}
