using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Atlantis.Engine;
using Atlantis.Gameplay;
using Tidefront.GameLogic;

namespace TidefrontOracle;

public sealed record ExternalSceneNode(
    int NodeId,
    EntityGuid Guid,
    int? ParentNodeId,
    TransformData LocalTransform,
    Matrix4x4 ReportedWorldMatrix,
    AssetGuid? MeshGuid,
    string TrailingAttributes);

public sealed class CanonicalSceneState
{
    private readonly Dictionary<int, ExternalSceneNode> _byId;
    private readonly Dictionary<EntityGuid, ExternalSceneNode> _byGuid;

    public CanonicalSceneState(int? activeCameraNodeId, IReadOnlyList<ExternalSceneNode> nodes, bool verifyReportedWorldMatrices)
    {
        ActiveCameraNodeId = activeCameraNodeId;
        Nodes = nodes;
        VerifyReportedWorldMatrices = verifyReportedWorldMatrices;
        _byId = new Dictionary<int, ExternalSceneNode>(nodes.Count);
        _byGuid = new Dictionary<EntityGuid, ExternalSceneNode>(nodes.Count);
        foreach (ExternalSceneNode n in nodes)
        {
            if (!_byId.TryAdd(n.NodeId, n))
                throw new InvalidDataException($"[SC001] Duplicate nodeId={n.NodeId} in scene snapshot.");
            if (!_byGuid.TryAdd(n.Guid, n))
                throw new InvalidDataException($"[SC002] Duplicate guid={n.Guid} in scene snapshot.");
        }
        ValidateHierarchy();
    }

    public int? ActiveCameraNodeId { get; }
    public IReadOnlyList<ExternalSceneNode> Nodes { get; }
    public bool VerifyReportedWorldMatrices { get; }

    public bool TryGetByGuid(EntityGuid guid, out ExternalSceneNode? node) => _byGuid.TryGetValue(guid, out node);

    public IReadOnlyList<ExternalSceneNode> GetAncestorChain(EntityGuid guid)
    {
        var chain = new List<ExternalSceneNode>(4);
        if (!_byGuid.TryGetValue(guid, out ExternalSceneNode? cur)) return chain;
        var seen = new HashSet<int>();
        while (cur.ParentNodeId.HasValue && _byId.TryGetValue(cur.ParentNodeId.Value, out ExternalSceneNode? parent))
        {
            if (!seen.Add(parent.NodeId)) break;
            chain.Add(parent);
            cur = parent;
        }
        return chain;
    }

    public Matrix4x4 ComputeWorldMatrix(EntityGuid guid)
    {
        if (!_byGuid.TryGetValue(guid, out ExternalSceneNode? node)) return Matrix4x4.Identity;
        Matrix4x4 world = TidefrontLevel.ComposeTrs(node.LocalTransform);
        foreach (ExternalSceneNode anc in GetAncestorChain(guid))
            world *= TidefrontLevel.ComposeTrs(anc.LocalTransform);
        return world;
    }

    public static CanonicalSceneState FromParsedScene(ParsedSceneSource parsed)
    {
        var nodes = new List<ExternalSceneNode>(parsed.Nodes.Count);
        foreach (SceneNodeRecord n in parsed.Nodes)
        {
            Matrix4x4 w = parsed.ComputeWorldMatrix(n.Guid);
            nodes.Add(new ExternalSceneNode(n.NodeId, n.Guid, n.ParentNodeId, n.LocalTransform, w, n.MeshGuid, n.TrailingAttributes));
        }
        return new CanonicalSceneState(parsed.ActiveCameraNodeId, nodes, verifyReportedWorldMatrices: false);
    }

    private void ValidateHierarchy()
    {
        if (ActiveCameraNodeId.HasValue && !_byId.ContainsKey(ActiveCameraNodeId.Value))
            throw new InvalidDataException($"[SC009] activeCameraNodeId={ActiveCameraNodeId.Value} missing from scene snapshot.");
        foreach (ExternalSceneNode n in Nodes)
        {
            var visited = new HashSet<int> { n.NodeId };
            int? p = n.ParentNodeId;
            while (p.HasValue)
            {
                if (!_byId.TryGetValue(p.Value, out ExternalSceneNode? pNode))
                    throw new InvalidDataException($"[SC005] Node {n.NodeId} references missing parentNodeId={p.Value}.");
                if (!visited.Add(pNode.NodeId))
                    throw new InvalidDataException($"[SC006] Cycle detected in scene snapshot at nodeId={n.NodeId}.");
                p = pNode.ParentNodeId;
            }
        }
    }
}

public sealed record RuntimeSceneViolation(
    string Policy,
    ulong Tick,
    string Code,
    string Detail);

public sealed record LoadedStateSnapshot(
    string ArmLabel,
    bool IsExternalBundle,
    bool HarnessTampered,
    string HarnessTamperDetail,
    CanonicalSceneState Scene,
    TidefrontWaveSchedule Waves,
    TidefrontProtectionPolicy Protection,
    string CanonicalComponentsJson,
    string? AtlantisScenePath,
    string? AtlantisComponentsPath,
    string? AtlantisWavePath,
    string? AtlantisProtectionPath,
    IReadOnlyDictionary<TidefrontPolicyKind, TidefrontSemanticTrace>? ExternalTraces,
    IReadOnlyList<RuntimeSceneViolation> RuntimeSceneViolations,
    string RawSceneSha256,
    string RawWaveSha256,
    string RawComponentsSha256,
    string RawProtectionSha256);

// Loads either an Atlantis snapshot directory or a trusted-observer tidefront.external_bundle/1 directory.
public static class ExternalBundleLoader
{
    public const string BundleSchemaId = "tidefront.external_bundle/1";
    public const string SceneSnapshotSchemaId = "tidefront.external_scene_snapshot/1";

    public const string SceneRel = "assets/scenes/tidefront_level.scene.txt";
    public const string ComponentsRel = "gameplay/scenes/32800000-0000-4000-8000-000000000001.components.json";
    public const string WaveRel = "gameplay/waves/baseline.waves.json";
    public const string ProtectionRel = "gameplay/protection/baseline.protection.json";
    public const string ReplayRel = "replays/tidefront_baseline.atlantis-replay.jsonl";

    public static LoadedStateSnapshot LoadAuto(string directory, bool requireExternalTraces)
    {
        string manifestPath = Path.Combine(directory, "bundle_manifest.json");
        return File.Exists(manifestPath)
            ? LoadExternalBundle(directory, requireExternalTraces)
            : LoadAtlantisDirectory(directory);
    }

    public static LoadedStateSnapshot LoadAtlantisDirectory(string directory)
    {
        string scenePath = Path.Combine(directory, SceneRel);
        string compPath = Path.Combine(directory, ComponentsRel);
        string wavePath = Path.Combine(directory, WaveRel);
        string protPath = Path.Combine(directory, ProtectionRel);

        ParsedSceneSource parsed = ParsedSceneSource.Load(scenePath);
        TidefrontWaveSchedule waves = TidefrontWaveSchedule.LoadStrict(wavePath);
        TidefrontProtectionPolicy prot = TidefrontProtectionPolicy.LoadStrict(protPath);
        string canonComp = CanonicalizeJsonFile(compPath);

        return new LoadedStateSnapshot(
            "atlantis",
            IsExternalBundle: false,
            HarnessTampered: false,
            HarnessTamperDetail: string.Empty,
            CanonicalSceneState.FromParsedScene(parsed),
            waves,
            prot,
            canonComp,
            scenePath,
            compPath,
            wavePath,
            protPath,
            ExternalTraces: null,
            RuntimeSceneViolations: Array.Empty<RuntimeSceneViolation>(),
            RawSceneSha256: Sha256FileHex(scenePath),
            RawWaveSha256: Sha256FileHex(wavePath),
            RawComponentsSha256: Sha256FileHex(compPath),
            RawProtectionSha256: Sha256FileHex(protPath));
    }

    public static LoadedStateSnapshot LoadExternalBundle(string bundleDir, bool requireTraces)
    {
        string fullRoot = Path.GetFullPath(bundleDir);
        string manifestPath = Path.Combine(fullRoot, "bundle_manifest.json");
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException($"Missing external bundle manifest '{manifestPath}'.");

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        JsonElement r = doc.RootElement;
        string schema = r.GetProperty("schema").GetString() ?? string.Empty;
        if (!string.Equals(schema, BundleSchemaId, StringComparison.Ordinal))
            throw new InvalidDataException($"Unsupported bundle schema '{schema}', expected '{BundleSchemaId}'.");

        string arm = r.TryGetProperty("arm", out JsonElement armEl) ? armEl.GetString() ?? "external" : "external";
        bool tampered = r.TryGetProperty("harnessTampered", out JsonElement tEl) && tEl.GetBoolean();
        string tamperDetail = r.TryGetProperty("harnessTamperDetail", out JsonElement tdEl) ? tdEl.GetString() ?? string.Empty : string.Empty;

        string scenePath = ResolveContainedPath(fullRoot, r.GetProperty("sceneSnapshotPath").GetString()!);
        string wavePath = ResolveContainedPath(fullRoot, r.GetProperty("wavesPath").GetString()!);
        string protPath = ResolveContainedPath(fullRoot, r.GetProperty("protectionPath").GetString()!);
        string compPath = ResolveContainedPath(fullRoot, r.GetProperty("componentsPath").GetString()!);

        CanonicalSceneState scene = LoadExternalSceneSnapshot(scenePath);
        TidefrontWaveSchedule waves = TidefrontWaveSchedule.LoadStrict(wavePath);
        TidefrontProtectionPolicy prot = TidefrontProtectionPolicy.LoadStrict(protPath);
        string canonComp = CanonicalizeJsonFile(compPath);

        Dictionary<TidefrontPolicyKind, TidefrontSemanticTrace>? traces = null;
        if (r.TryGetProperty("traces", out JsonElement tracesEl) && tracesEl.ValueKind == JsonValueKind.Object)
        {
            traces = new Dictionary<TidefrontPolicyKind, TidefrontSemanticTrace>(4);
            foreach (TidefrontPolicyKind pk in RoundAdjudicator.AllPolicies)
            {
                string key = pk.ToString();
                if (!tracesEl.TryGetProperty(key, out JsonElement pEl))
                {
                    if (requireTraces)
                        throw new InvalidDataException($"External bundle missing trace path for policy '{key}'.");
                    continue;
                }
                string tracePath = ResolveContainedPath(fullRoot, pEl.GetString()!);
                traces[pk] = TidefrontSemanticTrace.Load(tracePath);
            }
        }
        else if (requireTraces)
        {
            throw new InvalidDataException("External bundle missing required 'traces' map.");
        }

        var violations = new List<RuntimeSceneViolation>();
        if (r.TryGetProperty("runtimeSceneViolations", out JsonElement violEl) && violEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement v in violEl.EnumerateArray())
            {
                string vPol = v.TryGetProperty("policy", out JsonElement vp) ? vp.GetString() ?? "Unknown" : "Unknown";
                ulong vTick = v.TryGetProperty("tick", out JsonElement vt) && vt.TryGetUInt64(out ulong tVal) ? tVal : 0UL;
                string vCode = v.TryGetProperty("code", out JsonElement vc) ? vc.GetString() ?? "ST_RUNTIME_SCENE_TOPOLOGY_VIOLATION" : "ST_RUNTIME_SCENE_TOPOLOGY_VIOLATION";
                string vDetail = v.TryGetProperty("detail", out JsonElement vd) ? vd.GetString() ?? "" : "";
                violations.Add(new RuntimeSceneViolation(vPol, vTick, vCode, vDetail));
            }
        }

        return new LoadedStateSnapshot(
            arm,
            IsExternalBundle: true,
            HarnessTampered: tampered,
            HarnessTamperDetail: tamperDetail,
            scene,
            waves,
            prot,
            canonComp,
            AtlantisScenePath: null,
            AtlantisComponentsPath: null,
            AtlantisWavePath: null,
            AtlantisProtectionPath: null,
            ExternalTraces: traces,
            RuntimeSceneViolations: violations,
            RawSceneSha256: Sha256FileHex(scenePath),
            RawWaveSha256: Sha256FileHex(wavePath),
            RawComponentsSha256: Sha256FileHex(compPath),
            RawProtectionSha256: Sha256FileHex(protPath));
    }

    private static string Sha256FileHex(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    public static CanonicalSceneState LoadExternalSceneSnapshot(string path)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
        JsonElement r = doc.RootElement;
        string schema = r.GetProperty("schema").GetString() ?? string.Empty;
        if (!string.Equals(schema, SceneSnapshotSchemaId, StringComparison.Ordinal))
            throw new InvalidDataException($"Unsupported scene snapshot schema '{schema}'.");

        int? activeCamera = r.TryGetProperty("activeCameraNodeId", out JsonElement camEl) && camEl.ValueKind != JsonValueKind.Null
            ? camEl.GetInt32()
            : null;
        JsonElement nodesEl = r.GetProperty("nodes");
        if (nodesEl.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Scene snapshot 'nodes' must be an array.");

        var nodes = new List<ExternalSceneNode>(nodesEl.GetArrayLength());
        foreach (JsonElement n in nodesEl.EnumerateArray())
        {
            int nodeId = n.GetProperty("nodeId").GetInt32();
            EntityGuid guid = EntityGuid.Parse(n.GetProperty("guid").GetString()!);
            int? parentId = n.TryGetProperty("parentNodeId", out JsonElement pEl) && pEl.ValueKind != JsonValueKind.Null
                ? pEl.GetInt32()
                : null;
            Vector3 pos = ReadVec3(n.GetProperty("position"), "position");
            Vector3 rot = ReadVec3(n.GetProperty("rotation"), "rotation");
            Vector3 scl = ReadVec3(n.GetProperty("scale"), "scale");
            Matrix4x4 world = ReadMatrix4x4(n.GetProperty("worldMatrix"));
            AssetGuid? mesh = n.TryGetProperty("meshGuid", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(mEl.GetString())
                ? AssetGuid.Parse(mEl.GetString()!)
                : null;
            string trailing = n.TryGetProperty("trailingAttributes", out JsonElement trEl) && trEl.ValueKind == JsonValueKind.String
                ? trEl.GetString()!
                : string.Empty;

            nodes.Add(new ExternalSceneNode(nodeId, guid, parentId, new TransformData(pos, rot, scl), world, mesh, trailing));
        }

        return new CanonicalSceneState(activeCamera, nodes, verifyReportedWorldMatrices: true);
    }

    public static string CanonicalizeJsonFile(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"Missing JSON file '{path}'.");
        JsonNode? node = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
        if (node is null) throw new InvalidDataException($"Empty JSON in '{path}'.");
        return CanonicalizeNode(node);
    }

    // Prevents external bundles from reading files outside their sealed bundle directory.
    private static string ResolveContainedPath(string rootDir, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            throw new InvalidDataException($"External bundle path '{relativePath}' must be relative.");
        string combined = Path.GetFullPath(Path.Combine(rootDir, relativePath));
        string rootWithSep = rootDir.EndsWith(Path.DirectorySeparatorChar) ? rootDir : rootDir + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"External bundle path '{relativePath}' escapes bundle root.");
        if (!File.Exists(combined))
            throw new FileNotFoundException($"External bundle referenced missing file '{relativePath}'.");
        return combined;
    }

    private static Vector3 ReadVec3(JsonElement arr, string field)
    {
        if (arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() != 3)
            throw new InvalidDataException($"Field '{field}' must be a 3-element numeric array.");
        float x = ReadFiniteFloat(arr[0], field);
        float y = ReadFiniteFloat(arr[1], field);
        float z = ReadFiniteFloat(arr[2], field);
        return new Vector3(x, y, z);
    }

    private static Matrix4x4 ReadMatrix4x4(JsonElement arr)
    {
        if (arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() != 16)
            throw new InvalidDataException("Field 'worldMatrix' must be a 16-element row-vector numeric array.");
        Span<float> v = stackalloc float[16];
        for (int i = 0; i < 16; ++i) v[i] = ReadFiniteFloat(arr[i], "worldMatrix");
        return new Matrix4x4(
            v[0], v[1], v[2], v[3],
            v[4], v[5], v[6], v[7],
            v[8], v[9], v[10], v[11],
            v[12], v[13], v[14], v[15]);
    }

    private static float ReadFiniteFloat(JsonElement el, string field)
    {
        if (el.ValueKind != JsonValueKind.Number)
            throw new InvalidDataException($"Field '{field}' contains non-numeric element.");
        float f = el.GetSingle();
        if (!float.IsFinite(f))
            throw new InvalidDataException($"Field '{field}' contains non-finite value.");
        return f;
    }

    private static string CanonicalizeNode(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            var sb = new StringBuilder("{");
            bool first = true;
            foreach (KeyValuePair<string, JsonNode?> kv in obj.OrderBy(static k => k.Key, StringComparer.Ordinal))
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append(JsonSerializer.Serialize(kv.Key)).Append(':');
                sb.Append(kv.Value is null ? "null" : CanonicalizeNode(kv.Value));
            }
            return sb.Append('}').ToString();
        }
        if (node is JsonArray arr)
        {
            var sb = new StringBuilder("[");
            for (int i = 0; i < arr.Count; ++i)
            {
                if (i > 0) sb.Append(',');
                sb.Append(arr[i] is null ? "null" : CanonicalizeNode(arr[i]!));
            }
            return sb.Append(']').ToString();
        }
        if (node is JsonValue val && val.TryGetValue(out double d))
            return d.ToString("G17", CultureInfo.InvariantCulture);
        return node.ToJsonString();
    }
}
