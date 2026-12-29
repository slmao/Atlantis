using System.Collections.Generic;
using System.Text.Json;
using Atlantis.Experiment.Authoring;

namespace Atlantis.WebExport.Authoring;

public sealed record WebExportOptions(
    string OutputDir,
    int? Version = null,
    string? CandidateId = null,
    int? CompareBaseVersion = null,
    string ThreeModuleBase = "./vendor/three/",
    string? SceneRelativePath = null);

public sealed record WebMaterialSummary(
    string MaterialGuid,
    int GltfMaterialIndex,
    string Name,
    string ShadingKind,
    string AlphaMode,
    IReadOnlyList<string> Extensions);

public sealed record WebTextureSummary(
    string TextureGuid,
    string RelativeUri,
    string MimeType,
    string Sha256);

public sealed record WebExportReport(
    string Schema,
    string SourceKind,
    string OutputDir,
    int? BaseVersion,
    string? CandidateId,
    string ContentDigest,
    string GltfPath,
    string BinPath,
    string ObjectMapPath,
    string? DiffOverlayPath,
    string ViewerIndexPath,
    int NodeCount,
    int MeshCount,
    int LockedCount,
    int WritableCount,
    string GltfSha256,
    string BinSha256,
    string ObjectMapSha256,
    int MaterialCount = 0,
    int TextureCount = 0,
    int SkinCount = 0,
    int AnimationCount = 0,
    IReadOnlyList<string>? ExtensionsUsed = null,
    IReadOnlyList<string>? Warnings = null)
{
    public const string SchemaId = "atlantis.web_export_report/1";
}

public sealed record WebLocalTrs(float[] Position, float[] RotationEulerYxz, float[] RotationQuaternion, float[] Scale);

public sealed record WebComponentSnapshot(string Type, JsonElement Fields);

public sealed record WebObjectMapProvenance(
    string SourceKind,
    int? BaseVersion,
    string? CandidateId,
    string ContentDigest,
    string SceneSha256,
    string? ProtectionSha256,
    string? ComponentsSha256,
    string? WaveSha256,
    string GltfSha256,
    string BinSha256);

public sealed record WebObjectMapNode(
    int GltfNodeIndex,
    int NodeId,
    string EntityGuid,
    string? ParentEntityGuid,
    string Label,
    string ProtectionMode,
    IReadOnlyList<string> Locks,
    IReadOnlyList<string> AllowedFields,
    float[]? ExpectedWorldPosition,
    WebLocalTrs LocalTrs,
    float[] WorldMatrix16,
    IReadOnlyList<WebComponentSnapshot> Components,
    string? MeshGuid,
    string? MaterialGuid = null,
    string? SkinName = null,
    IReadOnlyList<string>? AnimationClips = null);

public sealed record WebObjectMapDocument(
    string Schema,
    string? SceneGuid,
    int? ActiveCameraNodeId,
    WebObjectMapProvenance Provenance,
    IReadOnlyList<WebObjectMapNode> Nodes,
    IReadOnlyList<WebMaterialSummary>? Materials = null,
    IReadOnlyList<WebTextureSummary>? Textures = null,
    IReadOnlyList<string>? Animations = null,
    IReadOnlyList<string>? ExtensionsUsed = null)
{
    public const string SchemaId = "atlantis.web_object_map/1";
}

public sealed record WebEntityDiff(
    string EntityGuid,
    string Label,
    WebLocalTrs BeforeTrs,
    WebLocalTrs AfterTrs);

public sealed record WebSpawnMoveDiff(
    string SpawnId,
    ulong BeforeTick,
    ulong AfterTick,
    string BeforeGroupId,
    string AfterGroupId);

public sealed record WebWaveDiff(
    IReadOnlyList<WebSpawnMoveDiff> MovedSpawns,
    IReadOnlyList<ulong> BeforePulseTicks,
    IReadOnlyList<ulong> AfterPulseTicks);

public sealed record WebDiffOverlayDocument(
    string Schema,
    int? CompareBaseVersion,
    string BaseContentDigest,
    string TargetContentDigest,
    IReadOnlyList<WebEntityDiff> ChangedEntities,
    WebWaveDiff? WaveDiff)
{
    public const string SchemaId = "atlantis.web_diff_overlay/1";
}

public sealed record WebIntentDocument(
    string Schema,
    int BaseVersion,
    string BaseDigest,
    string SceneSha256,
    string ProtectionSha256,
    string Actor,
    IReadOnlyList<string> SelectedEntityGuids,
    IReadOnlyList<SceneEntityEdit> Edits,
    string Notes)
{
    public const string SchemaId = "atlantis.web_intent/1";
}

// Pure in-memory snapshot + diff projection for desktop editor inspection without disk glTF emission (Spec 0349 R1).
public sealed record WebSnapshotInspection(
    WebObjectMapDocument ObjectMap,
    WebDiffOverlayDocument? DiffOverlay,
    int LockedCount,
    int WritableCount);
