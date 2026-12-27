using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
    AssetGuid? MeshGuid);

// Minimal deterministic parser for atlantis_scene_source_version 7 used for static diff and headless seeding.
public sealed class ParsedSceneSource
{
    private readonly Dictionary<int, SceneNodeRecord> _byId;
    private readonly Dictionary<EntityGuid, SceneNodeRecord> _byGuid;

    private ParsedSceneSource(IReadOnlyList<SceneNodeRecord> nodes, string sha256)
    {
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
        var nodes = new List<SceneNodeRecord>();
        using var sr = new StringReader(text);
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            string trimmed = line.Trim();
            if (!trimmed.StartsWith("node:", StringComparison.Ordinal)) continue;
            string[] tokens = trimmed["node:".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int nodeId = 0;
            int? parent = null;
            EntityGuid guid = default;
            AssetGuid? mesh = null;
            Vector3 pos = Vector3.Zero, rot = Vector3.Zero, scl = Vector3.One;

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
                {
                    pos = new Vector3(
                        ParseF(tok["position=".Length..]), ParseF(tokens[++i]), ParseF(tokens[++i]));
                }
                else if (tok.StartsWith("rotation=", StringComparison.Ordinal))
                {
                    rot = new Vector3(
                        ParseF(tok["rotation=".Length..]), ParseF(tokens[++i]), ParseF(tokens[++i]));
                }
                else if (tok.StartsWith("scale=", StringComparison.Ordinal))
                {
                    scl = new Vector3(
                        ParseF(tok["scale=".Length..]), ParseF(tokens[++i]), ParseF(tokens[++i]));
                }
                else if (tok.StartsWith("mesh=", StringComparison.Ordinal))
                    mesh = AssetGuid.Parse(tok["mesh=".Length..]);
            }
            nodes.Add(new SceneNodeRecord(nodeId, guid, parent, new TransformData(pos, rot, scl), mesh));
        }
        return new ParsedSceneSource(nodes, sha);
    }

    private static float ParseF(string s) => float.Parse(s, CultureInfo.InvariantCulture);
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
    string RequestKey)
{
    public const string SchemaId = "tidefront.experiment_manifest/1";

    public string CandidatePayloadDigest => TidefrontWaveSchedule.ComputeSha256Hex(Encoding.UTF8.GetBytes(
        $"{CandidateWaveSha256}|{CandidateSceneSha256}|{CandidateComponentsSha256}|{CandidateProtectionSha256}"));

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
            requestKey);
    }
}
