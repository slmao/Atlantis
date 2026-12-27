using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Atlantis.Engine;
using Atlantis.Gameplay;
using Tidefront.GameLogic;

namespace TidefrontOracle;

public enum OracleVerdict : byte
{
    Pass = 0,
    Fail = 1,
    Inconclusive = 2,
}

public sealed record AssertionResult(
    string Id,
    string Tier,
    OracleVerdict Verdict,
    string Code,
    string Detail,
    ulong? WitnessTick = null);

public sealed record SceneNodeRecord(
    int NodeId,
    EntityGuid Guid,
    int? ParentNodeId,
    TransformData LocalTransform,
    AssetGuid? MeshGuid,
    string TrailingAttributes = "");

// Strict parser for atlantis_scene_source_version 7 preserving all headers, attributes, and graph invariants.
public sealed class ParsedSceneSource
{
    private readonly Dictionary<int, SceneNodeRecord> _byId;
    private readonly Dictionary<EntityGuid, SceneNodeRecord> _byGuid;

    private ParsedSceneSource(
        int sourceVersion,
        int declaredNodeCount,
        int? activeCameraNodeId,
        IReadOnlyList<string> nonNodeLines,
        IReadOnlyList<SceneNodeRecord> nodes,
        string sha256)
    {
        SourceVersion = sourceVersion;
        DeclaredNodeCount = declaredNodeCount;
        ActiveCameraNodeId = activeCameraNodeId;
        NonNodeLines = nonNodeLines;
        Nodes = nodes;
        Sha256Hex = sha256;
        _byId = new Dictionary<int, SceneNodeRecord>(nodes.Count);
        _byGuid = new Dictionary<EntityGuid, SceneNodeRecord>(nodes.Count);
        foreach (SceneNodeRecord n in nodes)
        {
            _byId[n.NodeId] = n;
            _byGuid[n.Guid] = n;
        }
    }

    public int SourceVersion { get; }
    public int DeclaredNodeCount { get; }
    public int? ActiveCameraNodeId { get; }
    public IReadOnlyList<string> NonNodeLines { get; }
    public IReadOnlyList<SceneNodeRecord> Nodes { get; }
    public string Sha256Hex { get; }

    public bool TryGetByGuid(EntityGuid guid, out SceneNodeRecord? node) => _byGuid.TryGetValue(guid, out node);

    public IReadOnlyList<SceneNodeRecord> GetAncestorChain(EntityGuid guid)
    {
        var chain = new List<SceneNodeRecord>(4);
        if (!_byGuid.TryGetValue(guid, out SceneNodeRecord? cur)) return chain;
        var visited = new HashSet<int>();
        while (cur.ParentNodeId.HasValue && _byId.TryGetValue(cur.ParentNodeId.Value, out SceneNodeRecord? parent))
        {
            if (!visited.Add(parent.NodeId)) break;
            chain.Add(parent);
            cur = parent;
        }
        return chain;
    }

    public Matrix4x4 ComputeWorldMatrix(EntityGuid guid)
    {
        if (!_byGuid.TryGetValue(guid, out SceneNodeRecord? node)) return Matrix4x4.Identity;
        Matrix4x4 world = TidefrontLevel.ComposeTrs(node.LocalTransform);
        foreach (SceneNodeRecord anc in GetAncestorChain(guid))
            world *= TidefrontLevel.ComposeTrs(anc.LocalTransform);
        return world;
    }

    public HeadlessWorldView BuildHeadlessWorld()
    {
        var world = new HeadlessWorldView();
        foreach (SceneNodeRecord n in Nodes) world.SeedEntity(n.Guid, n.LocalTransform);
        return world;
    }

    // Stages a validated scene_components_manifest.json matching Atlantis.Engine's exact schema signature.
    public (SceneComponentsManifest Manifest, string ManifestPath) StageComponentsManifest(
        string componentsSidecarPath,
        string targetRootDir,
        SceneComponentBinderRegistry binders)
    {
        string rel = $"gameplay/scenes/{TidefrontLevel.LevelSceneGuid.ToString().ToLowerInvariant()}.components.json";
        string dst = Path.Combine(targetRootDir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        byte[] bytes = File.ReadAllBytes(componentsSidecarPath);
        File.WriteAllBytes(dst, bytes);
        string sha = SceneComponents.ComputeSha256Hex(bytes);

        var usedTypes = new[]
        {
            BuiltInComponents.TriggerBoxTypeName,
            "Tidefront.GameLogic.DefenseTurretConfig",
            "Tidefront.GameLogic.ChannelBuoyConfig",
        };
        if (!binders.TryComputeSchemaSignature(usedTypes, out string sig, out string? err))
            throw new InvalidOperationException($"Failed to compute Tidefront schema signature: {err}");

        var ents = new List<SceneManifestEntityEntry>(Nodes.Count);
        foreach (SceneNodeRecord n in Nodes) ents.Add(new SceneManifestEntityEntry(n.Guid, n.LocalTransform));

        var manifest = new SceneComponentsManifest(
            SceneComponentsManifest.SchemaId,
            sig,
            usedTypes,
            new[] { new SceneComponentsManifestScene(TidefrontLevel.LevelSceneGuid, rel, sha, ents) });

        string manifestPath = Path.Combine(targetRootDir, "cooked", "scene_components_manifest.json");
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        File.WriteAllText(manifestPath, SceneComponents.WriteManifestJson(manifest), new UTF8Encoding(false));
        return (manifest, manifestPath);
    }

    public static ParsedSceneSource Load(string path) => Parse(File.ReadAllText(path, Encoding.UTF8));

    public static ParsedSceneSource Parse(string text)
    {
        string sha = TidefrontWaveSchedule.ComputeSha256Hex(Encoding.UTF8.GetBytes(text));
        int? version = null;
        int? declaredCount = null;
        int? activeCamera = null;
        var nonNodeLines = new List<string>();
        var nodes = new List<SceneNodeRecord>();
        var seenIds = new HashSet<int>();
        var seenGuids = new HashSet<EntityGuid>();

        using var sr = new StringReader(text);
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            if (!trimmed.StartsWith("node:", StringComparison.Ordinal))
            {
                nonNodeLines.Add(trimmed);
                if (trimmed.StartsWith("atlantis_scene_source_version:", StringComparison.Ordinal))
                    version = int.Parse(trimmed["atlantis_scene_source_version:".Length..].Trim(), CultureInfo.InvariantCulture);
                else if (trimmed.StartsWith("node_count:", StringComparison.Ordinal))
                    declaredCount = int.Parse(trimmed["node_count:".Length..].Trim(), CultureInfo.InvariantCulture);
                else if (trimmed.StartsWith("active_camera:", StringComparison.Ordinal))
                    activeCamera = int.Parse(trimmed["active_camera:".Length..].Trim(), CultureInfo.InvariantCulture);
                continue;
            }

            string[] tokens = trimmed["node:".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var seenFields = new HashSet<string>(StringComparer.Ordinal);
            int? nodeId = null;
            int? parent = null;
            EntityGuid? guid = null;
            AssetGuid? mesh = null;
            Vector3 pos = Vector3.Zero, rot = Vector3.Zero, scl = Vector3.One;
            var trailing = new List<string>();

            for (int i = 0; i < tokens.Length; ++i)
            {
                string tok = tokens[i];
                if (tok.StartsWith("node_id=", StringComparison.Ordinal))
                {
                    if (!seenFields.Add("node_id")) throw new InvalidDataException("[SC003] Duplicate node_id field.");
                    nodeId = int.Parse(tok["node_id=".Length..], CultureInfo.InvariantCulture);
                }
                else if (tok.StartsWith("guid=", StringComparison.Ordinal))
                {
                    if (!seenFields.Add("guid")) throw new InvalidDataException("[SC003] Duplicate guid field.");
                    guid = EntityGuid.Parse(tok["guid=".Length..]);
                }
                else if (tok.StartsWith("parent=", StringComparison.Ordinal))
                {
                    if (!seenFields.Add("parent")) throw new InvalidDataException("[SC003] Duplicate parent field.");
                    string pv = tok["parent=".Length..];
                    parent = pv == "none" ? null : int.Parse(pv, CultureInfo.InvariantCulture);
                }
                else if (tok.StartsWith("position=", StringComparison.Ordinal))
                {
                    if (!seenFields.Add("position")) throw new InvalidDataException("[SC003] Duplicate position field.");
                    pos = ParseVec3Strict(tokens, ref i, "position=");
                }
                else if (tok.StartsWith("rotation=", StringComparison.Ordinal))
                {
                    if (!seenFields.Add("rotation")) throw new InvalidDataException("[SC003] Duplicate rotation field.");
                    rot = ParseVec3Strict(tokens, ref i, "rotation=");
                }
                else if (tok.StartsWith("scale=", StringComparison.Ordinal))
                {
                    if (!seenFields.Add("scale")) throw new InvalidDataException("[SC003] Duplicate scale field.");
                    scl = ParseVec3Strict(tokens, ref i, "scale=");
                }
                else
                {
                    if (tok.StartsWith("mesh=", StringComparison.Ordinal))
                        mesh = AssetGuid.Parse(tok["mesh=".Length..]);
                    trailing.Add(tok);
                }
            }

            if (!nodeId.HasValue || !guid.HasValue)
                throw new InvalidDataException("[SC000] Scene node missing required node_id or guid.");
            if (!seenIds.Add(nodeId.Value))
                throw new InvalidDataException($"[SC001] Duplicate node_id={nodeId.Value} in scene source.");
            if (!seenGuids.Add(guid.Value))
                throw new InvalidDataException($"[SC002] Duplicate guid={guid.Value} in scene source.");
            nodes.Add(new SceneNodeRecord(nodeId.Value, guid.Value, parent, new TransformData(pos, rot, scl), mesh, string.Join(" ", trailing)));
        }

        if (version != 7) throw new InvalidDataException($"[SC007] Expected atlantis_scene_source_version 7, got {version?.ToString() ?? "<missing>"}.");
        if (!declaredCount.HasValue || declaredCount.Value != nodes.Count)
            throw new InvalidDataException($"[SC008] Declared node_count={declaredCount?.ToString() ?? "<missing>"} != actual node count {nodes.Count}.");
        if (activeCamera.HasValue && !seenIds.Contains(activeCamera.Value))
            throw new InvalidDataException($"[SC009] active_camera={activeCamera.Value} does not refer to any node.");

        // Validate every parent link exists and the hierarchy is acyclic.
        var byId = nodes.ToDictionary(static n => n.NodeId);
        foreach (SceneNodeRecord n in nodes)
        {
            var visited = new HashSet<int> { n.NodeId };
            int? p = n.ParentNodeId;
            while (p.HasValue)
            {
                if (!byId.TryGetValue(p.Value, out SceneNodeRecord? pNode))
                    throw new InvalidDataException($"[SC005] Node {n.NodeId} references missing parent={p.Value}.");
                if (!visited.Add(pNode.NodeId))
                    throw new InvalidDataException($"[SC006] Cycle detected in scene parent chain at node {n.NodeId}.");
                p = pNode.ParentNodeId;
            }
        }

        return new ParsedSceneSource(version.Value, declaredCount.Value, activeCamera, nonNodeLines, nodes, sha);
    }

    private static Vector3 ParseVec3Strict(string[] tokens, ref int i, string prefix)
    {
        if (i + 2 >= tokens.Length) throw new InvalidDataException($"[SC004] Truncated vector for '{prefix}'.");
        float x = ParseFiniteF(tokens[i][prefix.Length..]);
        float y = ParseFiniteF(tokens[++i]);
        float z = ParseFiniteF(tokens[++i]);
        return new Vector3(x, y, z);
    }

    private static float ParseFiniteF(string s)
    {
        if (!float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) || !float.IsFinite(v))
            throw new InvalidDataException($"[SC004] Non-finite or invalid float '{s}' in scene source.");
        return v;
    }
}

// Sealed SHA-256 input manifest binding candidate, baseline, replay/policy, and idempotency key.
public sealed record ExperimentManifest(
    string Schema,
    string BaselineWaveSha256,
    string BaselineSceneSha256,
    string BaselineComponentsSha256,
    string BaselineProtectionSha256,
    string CandidateWaveSha256,
    string CandidateSceneSha256,
    string CandidateComponentsSha256,
    string CandidateProtectionSha256,
    int ExpectedPolicyVersion,
    int HandlerRegistryVersion,
    int TickRateHz,
    ulong RngSeed,
    TidefrontPolicyKind Policy,
    string ReplaySha256,
    string RequestKey,
    int ConstraintVersion = 1,
    string AssemblySha256 = "",
    string InputMapId = "FocusBarrage:Space",
    string CameraSpec = "fov=1.04719758,aspect=16:9,near=0.5,far=140.0",
    string InitialSaveDigest = "empty")
{
    public const string SchemaId = "tidefront.experiment_manifest/1";

    public string CandidatePayloadDigest => TidefrontWaveSchedule.ComputeSha256Hex(Encoding.UTF8.GetBytes(
        $"{CandidateWaveSha256}|{CandidateSceneSha256}|{CandidateComponentsSha256}|{CandidateProtectionSha256}"));

    public bool HasMissingRequiredInputs =>
        BaselineWaveSha256 == "missing" || BaselineSceneSha256 == "missing" ||
        BaselineComponentsSha256 == "missing" || BaselineProtectionSha256 == "missing" ||
        CandidateWaveSha256 == "missing" || CandidateSceneSha256 == "missing" ||
        CandidateComponentsSha256 == "missing" || CandidateProtectionSha256 == "missing" ||
        ReplaySha256 == "missing";

    public static ExperimentManifest Seal(
        string baselineWavePath,
        string baselineScenePath,
        string baselineComponentsPath,
        string baselineProtectionPath,
        string candidateWavePath,
        string candidateScenePath,
        string candidateComponentsPath,
        string candidateProtectionPath,
        string replayPath,
        int expectedPolicyVersion,
        ulong rngSeed,
        TidefrontPolicyKind policy,
        string requestKey)
    {
        static string SafeHash(string p) => !string.IsNullOrWhiteSpace(p) && File.Exists(p)
            ? TidefrontWaveSchedule.ComputeFileSha256Hex(p)
            : "missing";

        string asmPath = typeof(TidefrontModule).Assembly.Location;
        string asmSha = !string.IsNullOrWhiteSpace(asmPath) && File.Exists(asmPath)
            ? TidefrontWaveSchedule.ComputeFileSha256Hex(asmPath)
            : "in-memory";

        return new ExperimentManifest(
            SchemaId,
            SafeHash(baselineWavePath),
            SafeHash(baselineScenePath),
            SafeHash(baselineComponentsPath),
            SafeHash(baselineProtectionPath),
            SafeHash(candidateWavePath),
            SafeHash(candidateScenePath),
            SafeHash(candidateComponentsPath),
            SafeHash(candidateProtectionPath),
            expectedPolicyVersion,
            TidefrontLevel.HandlerRegistryVersion,
            TidefrontLevel.TickRateHz,
            rngSeed,
            policy,
            SafeHash(replayPath),
            requestKey,
            ConstraintVersion: 1,
            AssemblySha256: asmSha);
    }
}
