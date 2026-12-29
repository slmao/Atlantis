using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Atlantis.Gameplay;

namespace Atlantis.Experiment.Authoring;

public sealed record SceneNodeView(
    int LineIndex,
    int NodeId,
    EntityGuid Guid,
    int? ParentNodeId,
    float[] Position,
    float[] Rotation,
    float[] Scale,
    string? MeshGuid,
    string TrailingTokens,
    string? MaterialGuid = null);

// Lossless parser and line-preserving serializer for atlantis_scene_source_version 7.
public sealed class SceneSourceDocument
{
    private readonly List<string> _lines;
    private readonly Dictionary<int, SceneNodeView> _byId = new();
    private readonly Dictionary<EntityGuid, SceneNodeView> _byGuid = new();

    private SceneSourceDocument(List<string> lines, List<SceneNodeView> nodes, int? activeCameraNodeId)
    {
        _lines = lines;
        Nodes = nodes;
        ActiveCameraNodeId = activeCameraNodeId;
        foreach (SceneNodeView n in nodes)
        {
            _byId[n.NodeId] = n;
            _byGuid[n.Guid] = n;
        }
    }

    public IReadOnlyList<SceneNodeView> Nodes { get; }

    public int? ActiveCameraNodeId { get; }

    public bool TryGetByGuid(EntityGuid guid, out SceneNodeView? node) => _byGuid.TryGetValue(guid, out node);

    public IReadOnlyList<SceneNodeView> GetAncestorChain(EntityGuid guid)
    {
        var chain = new List<SceneNodeView>(4);
        if (!_byGuid.TryGetValue(guid, out SceneNodeView? cur)) return chain;
        var visited = new HashSet<int>();
        while (cur.ParentNodeId.HasValue && _byId.TryGetValue(cur.ParentNodeId.Value, out SceneNodeView? parent))
        {
            if (!visited.Add(parent.NodeId)) break;
            chain.Add(parent);
            cur = parent;
        }
        return chain;
    }

    public SceneSourceDocument WithNodeTransform(EntityGuid guid, float[] pos, float[] rot, float[] scale)
    {
        if (!_byGuid.TryGetValue(guid, out SceneNodeView? old))
            throw new KeyNotFoundException($"Scene node {guid} not found.");
        string parentTok = old.ParentNodeId.HasValue ? old.ParentNodeId.Value.ToString(CultureInfo.InvariantCulture) : "none";
        var sb = new StringBuilder(160);
        sb.Append("node: node_id=").Append(old.NodeId.ToString(CultureInfo.InvariantCulture))
          .Append(" guid=").Append(old.Guid.ToString().ToLowerInvariant())
          .Append(" parent=").Append(parentTok)
          .Append(" position=").Append(Fmt(pos[0])).Append(' ').Append(Fmt(pos[1])).Append(' ').Append(Fmt(pos[2]))
          .Append(" rotation=").Append(Fmt(rot[0])).Append(' ').Append(Fmt(rot[1])).Append(' ').Append(Fmt(rot[2]))
          .Append(" scale=").Append(Fmt(scale[0])).Append(' ').Append(Fmt(scale[1])).Append(' ').Append(Fmt(scale[2]));
        if (!string.IsNullOrEmpty(old.TrailingTokens)) sb.Append(' ').Append(old.TrailingTokens);

        var nextLines = new List<string>(_lines);
        nextLines[old.LineIndex] = sb.ToString();
        return Parse(string.Join("\n", nextLines) + "\n");
    }

    public string Serialize() => string.Join("\n", _lines) + "\n";

    public static SceneSourceDocument Load(string path) => Parse(WorkspaceIO.ReadTextShared(path));

    public static SceneSourceDocument Parse(string text)
    {
        var lines = new List<string>();
        var nodes = new List<SceneNodeView>();
        var seenIds = new HashSet<int>();
        var seenGuids = new HashSet<EntityGuid>();
        int? declaredCount = null;
        int? activeCameraNodeId = null;
        using var sr = new StringReader(text);
        string? raw;
        while ((raw = sr.ReadLine()) is not null)
        {
            int idx = lines.Count;
            lines.Add(raw);
            string trimmed = raw.Trim();
            if (trimmed.StartsWith("node_count:", StringComparison.Ordinal))
            {
                declaredCount = int.Parse(trimmed["node_count:".Length..].Trim(), CultureInfo.InvariantCulture);
                continue;
            }
            if (trimmed.StartsWith("active_camera:", StringComparison.Ordinal))
            {
                string camTok = trimmed["active_camera:".Length..].Trim();
                activeCameraNodeId = camTok == "none" ? null : int.Parse(camTok, CultureInfo.InvariantCulture);
                continue;
            }
            if (!trimmed.StartsWith("node:", StringComparison.Ordinal)) continue;

            string[] tokens = trimmed["node:".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int? nodeId = null;
            int? parent = null;
            EntityGuid? guid = null;
            float[] pos = { 0f, 0f, 0f }, rot = { 0f, 0f, 0f }, scl = { 1f, 1f, 1f };
            string? mesh = null;
            string? material = null;
            var trailing = new List<string>();

            for (int i = 0; i < tokens.Length; ++i)
            {
                string tok = tokens[i];
                if (tok.StartsWith("node_id=", StringComparison.Ordinal))
                    nodeId = int.Parse(tok["node_id=".Length..], CultureInfo.InvariantCulture);
                else if (tok.StartsWith("guid=", StringComparison.Ordinal))
                    guid = EntityGuid.Parse(tok["guid=".Length..]);
                else if (tok.StartsWith("parent=", StringComparison.Ordinal))
                {
                    string pv = tok["parent=".Length..];
                    parent = pv == "none" ? null : int.Parse(pv, CultureInfo.InvariantCulture);
                }
                else if (tok.StartsWith("position=", StringComparison.Ordinal))
                    pos = new[] { ParseF(tok["position=".Length..]), ParseF(tokens[++i]), ParseF(tokens[++i]) };
                else if (tok.StartsWith("rotation=", StringComparison.Ordinal))
                    rot = new[] { ParseF(tok["rotation=".Length..]), ParseF(tokens[++i]), ParseF(tokens[++i]) };
                else if (tok.StartsWith("scale=", StringComparison.Ordinal))
                    scl = new[] { ParseF(tok["scale=".Length..]), ParseF(tokens[++i]), ParseF(tokens[++i]) };
                else
                {
                    if (tok.StartsWith("mesh=", StringComparison.Ordinal)) mesh = tok["mesh=".Length..];
                    else if (tok.StartsWith("material=", StringComparison.Ordinal)) material = tok["material=".Length..];
                    trailing.Add(tok);
                }
            }
            if (!nodeId.HasValue || !guid.HasValue)
                throw new InvalidDataException("[SC000] Scene node missing required node_id or guid.");
            if (!seenIds.Add(nodeId.Value))
                throw new InvalidDataException($"[SC001] Duplicate node_id={nodeId.Value} in scene source.");
            if (!seenGuids.Add(guid.Value))
                throw new InvalidDataException($"[SC002] Duplicate guid={guid.Value} in scene source.");
            nodes.Add(new SceneNodeView(idx, nodeId.Value, guid.Value, parent, pos, rot, scl, mesh, string.Join(" ", trailing), material));
        }
        if (declaredCount.HasValue && declaredCount.Value != nodes.Count)
            throw new InvalidDataException($"[SC008] Declared node_count={declaredCount.Value} != actual {nodes.Count}.");
        return new SceneSourceDocument(lines, nodes, activeCameraNodeId);
    }

    public static bool VecEqual(float[] a, float[] b) =>
        a.Length == 3 && b.Length == 3 && a[0] == b[0] && a[1] == b[1] && a[2] == b[2];

    public static bool VecFinite(float[]? v) =>
        v is { Length: 3 } && float.IsFinite(v[0]) && float.IsFinite(v[1]) && float.IsFinite(v[2]);

    private static float ParseF(string s)
    {
        float v = float.Parse(s, CultureInfo.InvariantCulture);
        if (!float.IsFinite(v)) throw new InvalidDataException($"[SC004] Non-finite float '{s}' in scene source.");
        return v;
    }

    private static string Fmt(float f)
    {
        if (f == 0f) f = 0f;
        string s = f.ToString("G9", CultureInfo.InvariantCulture);
        return s.Contains('.') || s.Contains('E') || s.Contains('e') ? s : s + ".0";
    }
}
