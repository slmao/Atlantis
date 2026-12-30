using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlantis.Rules.Core;

namespace Atlantis.Experiment.Authoring;

public sealed record WorkspaceResult<T>(
    bool Ok,
    string Code,
    string Message,
    T? Data = default,
    string? FieldPath = null,
    ulong? ConflictTick = null,
    string? ConflictEntity = null)
{
    public static WorkspaceResult<T> Success(T data, string message = "ok") => new(true, "OK", message, data);

    public static WorkspaceResult<T> Fail(
        string code,
        string message,
        string? fieldPath = null,
        ulong? conflictTick = null,
        string? conflictEntity = null) => new(false, code, message, default, fieldPath, conflictTick, conflictEntity);
}

public sealed record WorkspaceManifest(
    string Schema,
    string ProjectName,
    string ReadOnlySourceRoot,
    string SceneGuid,
    string SceneRelativePath,
    string ComponentsRelativePath,
    string WaveRelativePath,
    string ProtectionRelativePath,
    string ReplayRelativePath,
    int HandlerRegistryVersion,
    int PolicyVersion,
    IReadOnlyDictionary<string, string>? FrozenTemplateFiles = null,
    string TemplateTreeDigest = "")
{
    public const string SchemaId = "atlantis.experiment_workspace/1";
}

public sealed record SnapshotDigest(
    string ContentDigest,
    string WaveSha256,
    string SceneSha256,
    string ComponentsSha256,
    string ProtectionSha256,
    int HandlerRegistryVersion,
    int PolicyVersion);

public sealed record ActiveVersionPointer(
    int ActiveVersion,
    string VersionDir,
    string ContentDigest,
    string WaveSha256,
    string SceneSha256,
    string ComponentsSha256,
    string ProtectionSha256,
    string ReceiptId,
    string ActivationState);

public sealed record LedgerEntry(
    int Seq,
    string RequestKey,
    string PayloadDigest,
    int Version,
    string Kind,
    string Actor,
    string ReceiptId,
    int SourceVersion,
    IReadOnlyList<string> TouchedTargets);

public sealed record WavePatchMove(string SpawnId, ulong AtTick, string? GroupId = null);

public sealed record WavePatchRequest(int BaseVersion, string WaveId, IReadOnlyList<WavePatchMove> Moves);

public sealed record SceneEntityEdit(
    string EntityGuid,
    float[]? Position = null,
    float[]? Rotation = null,
    float[]? Scale = null);

public sealed record ScenePatchRequest(int BaseVersion, IReadOnlyList<SceneEntityEdit> Edits);

public sealed record CandidateManifest(
    string CandidateId,
    int BaseVersion,
    string BaseDigest,
    string CandidateDigest,
    string WaveSha256,
    string SceneSha256,
    string ComponentsSha256,
    string ProtectionSha256,
    IReadOnlyList<string> TouchedTargets,
    string DiffSummary,
    string VerificationStatus);

public sealed record VerificationReceipt(
    string CandidateId,
    string BaseDigest,
    string CandidateDigest,
    string Verdict,
    int OracleExitCode,
    string Detail,
    string OracleSha256 = "");

public sealed record WorkspaceStatus(
    string WorkspaceRoot,
    ActiveVersionPointer Active,
    int VersionCount,
    int CandidateCount,
    int LedgerEntries);

public sealed record ScopeDescription(
    int ActiveVersion,
    string ActiveDigest,
    string EditableWaveId,
    ulong WindowStartTick,
    ulong WindowEndTick,
    IReadOnlyList<string> ProtectedWaveIds,
    IReadOnlyList<string> ProtectedEntities,
    IReadOnlyList<string> WritableEntities,
    IReadOnlyList<string> WindowSpawnIds);

public sealed record PublishActiveReport(
    int ActiveVersion,
    string OutputDir,
    string WaveSha256,
    string SceneSha256,
    string ProtectionSha256,
    bool ClosureClean,
    bool ProvenanceVerified);

public sealed record WorkspaceSnapshotContext(
    string SourceKind,
    string SnapshotDir,
    WorkspaceManifest Manifest,
    int BaseVersion,
    string? CandidateId,
    string ContentDigest,
    string WaveSha256,
    string SceneSha256,
    string ComponentsSha256,
    string ProtectionSha256);

public sealed record WorkspaceDiagnosticsReport(
    int ActiveVersion,
    string TargetKind,
    string? CandidateId,
    RuleScheduleAnalysis ScheduleAnalysis,
    RuleRebaseSummary? RebaseDiff);

// Shared atomic I/O and canonical SHA-256 utilities for the offline snapshot store.
internal static class WorkspaceIO
{
    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public static readonly JsonSerializerOptions CompactJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    public static string Sha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string Sha256Text(string text) => Sha256Hex(Encoding.UTF8.GetBytes(text));

    public static string Sha256File(string path) => Sha256Hex(ReadBytesShared(path));

    public static byte[] ReadBytesShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    public static string ReadTextShared(string path)
    {
        byte[] bytes = ReadBytesShared(path);
        return bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3)
            : Encoding.UTF8.GetString(bytes);
    }

    // Writes via temp file + disk flush + atomic overwrite rename to prevent half-written files on crash.
    public static void WriteTextAtomic(string path, string text)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = $"{path}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
        byte[] bytes = new UTF8Encoding(false).GetBytes(text);
        using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    public static void WriteJsonAtomic<T>(string path, T value) =>
        WriteTextAtomic(path, JsonSerializer.Serialize(value, JsonOpts) + "\n");

    public static T ReadJsonShared<T>(string path) =>
        JsonSerializer.Deserialize<T>(ReadTextShared(path), JsonOpts)
        ?? throw new InvalidDataException($"Null JSON document at '{path}'.");

    public static void CopyProjectTree(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string file in Directory.EnumerateFiles(srcDir))
            File.Copy(file, Path.Combine(dstDir, Path.GetFileName(file)), overwrite: true);
        foreach (string dir in Directory.EnumerateDirectories(srcDir))
        {
            string name = Path.GetFileName(dir);
            if (name is "bin" or "obj" or ".atlantis" or "dist") continue;
            CopyProjectTree(dir, Path.Combine(dstDir, name));
        }
    }

    public static string CombineContentDigest(string waveSha, string sceneSha, string compSha, string protSha) =>
        Sha256Text($"{waveSha}|{sceneSha}|{compSha}|{protSha}");

    private static readonly HashSet<string> MetadataFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "snapshot_digest.json",
        "candidate_manifest.json",
        "verification_receipt.json",
        "playtest_triage.json",
    };

    // Captures relative path -> SHA-256 for every non-data file in a frozen project snapshot (code, replays, assets, csproj).
    public static (Dictionary<string, string> Files, string TreeDigest) CaptureFrozenTemplateFiles(
        string projectDir,
        IEnumerable<string> excludedDataRelativePaths)
    {
        var excluded = new HashSet<string>(
            excludedDataRelativePaths.Select(static p => p.Replace('\\', '/')),
            StringComparer.OrdinalIgnoreCase);
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        WalkProjectFiles(projectDir, projectDir, excluded, map);
        var sb = new StringBuilder(map.Count * 96);
        foreach (KeyValuePair<string, string> kv in map.OrderBy(static k => k.Key, StringComparer.Ordinal))
            sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\n');
        return (map, Sha256Text(sb.ToString()));
    }

    // Verifies a snapshot or candidate directory matches the exact frozen template file set and SHA-256 digests.
    public static bool VerifyFrozenTemplateFiles(
        string projectDir,
        IReadOnlyDictionary<string, string>? expectedFiles,
        IEnumerable<string> excludedDataRelativePaths,
        out string? detail)
    {
        detail = null;
        if (expectedFiles is null || expectedFiles.Count == 0) return true;
        var (actual, _) = CaptureFrozenTemplateFiles(projectDir, excludedDataRelativePaths);
        foreach (KeyValuePair<string, string> kv in expectedFiles)
        {
            if (!actual.TryGetValue(kv.Key, out string? actSha))
            {
                detail = $"Missing frozen project file '{kv.Key}'.";
                return false;
            }
            if (!string.Equals(actSha, kv.Value, StringComparison.Ordinal))
            {
                detail = $"Tampered frozen project file '{kv.Key}' ({actSha[..12]} != {kv.Value[..12]}).";
                return false;
            }
        }
        foreach (string extra in actual.Keys)
        {
            if (!expectedFiles.ContainsKey(extra))
            {
                detail = $"Unauthorized extra project file '{extra}'.";
                return false;
            }
        }
        return true;
    }

    private static void WalkProjectFiles(
        string rootDir,
        string currentDir,
        HashSet<string> excludedRel,
        Dictionary<string, string> output)
    {
        foreach (string file in Directory.EnumerateFiles(currentDir))
        {
            string name = Path.GetFileName(file);
            if (MetadataFileNames.Contains(name)) continue;
            string rel = Path.GetRelativePath(rootDir, file).Replace('\\', '/');
            if (excludedRel.Contains(rel)) continue;
            output[rel] = Sha256File(file);
        }
        foreach (string dir in Directory.EnumerateDirectories(currentDir))
        {
            string name = Path.GetFileName(dir);
            if (name is "bin" or "obj" or ".atlantis" or "dist") continue;
            WalkProjectFiles(rootDir, dir, excludedRel, output);
        }
    }
}

// Strict request parser and JSON serializer shared by Atlantis.Experiment.Cli and Atlantis.Mcp.
public static class ExperimentPatchCodec
{
    public static string SerializeResult<T>(WorkspaceResult<T> result, bool indented = false) =>
        JsonSerializer.Serialize(result, indented ? WorkspaceIO.JsonOpts : WorkspaceIO.CompactJsonOpts);

    public static WorkspaceResult<WavePatchRequest> ParseWavePatch(JsonElement root, int? fallbackBaseVersion = null)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return WorkspaceResult<WavePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "Wave patch must be a JSON object.");

        int? baseVer = fallbackBaseVersion;
        string? waveId = null;
        var moves = new List<WavePatchMove>();
        bool hasMoves = false;

        foreach (JsonProperty prop in root.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "schema":
                    if (prop.Value.ValueKind != JsonValueKind.String || prop.Value.GetString() != "tidefront.wave_patch/1")
                        return WorkspaceResult<WavePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "Expected schema 'tidefront.wave_patch/1'.", "schema");
                    break;
                case "baseVersion":
                    if (!TryReadInt(prop.Value, out int bv))
                        return WorkspaceResult<WavePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "baseVersion must be an integer.", "baseVersion");
                    baseVer = bv;
                    break;
                case "waveId":
                    if (prop.Value.ValueKind != JsonValueKind.String)
                        return WorkspaceResult<WavePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "waveId must be a string.", "waveId");
                    waveId = prop.Value.GetString();
                    break;
                case "moves":
                    if (prop.Value.ValueKind != JsonValueKind.Array)
                        return WorkspaceResult<WavePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "moves must be an array.", "moves");
                    hasMoves = true;
                    int idx = 0;
                    foreach (JsonElement item in prop.Value.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object)
                            return WorkspaceResult<WavePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "Each move must be an object.", $"moves[{idx}]");
                        string? spawnId = null;
                        ulong? atTick = null;
                        string? groupId = null;
                        foreach (JsonProperty mp in item.EnumerateObject())
                        {
                            switch (mp.Name)
                            {
                                case "spawnId":
                                    if (mp.Value.ValueKind != JsonValueKind.String)
                                        return WorkspaceResult<WavePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "spawnId must be a string.", $"moves[{idx}].spawnId");
                                    spawnId = mp.Value.GetString();
                                    break;
                                case "atTick":
                                    if (!TryReadUlong(mp.Value, out ulong tk))
                                        return WorkspaceResult<WavePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "atTick must be a non-negative integer.", $"moves[{idx}].atTick");
                                    atTick = tk;
                                    break;
                                case "groupId":
                                    if (mp.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                                        return WorkspaceResult<WavePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "groupId must be a string or null.", $"moves[{idx}].groupId");
                                    groupId = mp.Value.ValueKind == JsonValueKind.String ? mp.Value.GetString() : null;
                                    break;
                                default:
                                    return WorkspaceResult<WavePatchRequest>.Fail("EX_UNKNOWN_PATCH_FIELD", $"Unknown wave move field '{mp.Name}'.", $"moves[{idx}].{mp.Name}");
                            }
                        }
                        if (string.IsNullOrWhiteSpace(spawnId) || !atTick.HasValue)
                            return WorkspaceResult<WavePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "Each move requires spawnId and integer atTick.", $"moves[{idx}]");
                        moves.Add(new WavePatchMove(spawnId, atTick.Value, groupId));
                        idx++;
                    }
                    break;
                default:
                    return WorkspaceResult<WavePatchRequest>.Fail("EX_UNKNOWN_PATCH_FIELD", $"Unknown wave patch field '{prop.Name}'.", prop.Name);
            }
        }

        if (!baseVer.HasValue)
            return WorkspaceResult<WavePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "baseVersion is required.", "baseVersion");
        if (string.IsNullOrWhiteSpace(waveId))
            return WorkspaceResult<WavePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "waveId is required.", "waveId");
        if (!hasMoves)
            return WorkspaceResult<WavePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "moves array is required.", "moves");
        return WorkspaceResult<WavePatchRequest>.Success(new WavePatchRequest(baseVer.Value, waveId, moves));
    }

    public static WorkspaceResult<ScenePatchRequest> ParseScenePatch(JsonElement root, int? fallbackBaseVersion = null)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return WorkspaceResult<ScenePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "Scene patch must be a JSON object.");

        int? baseVer = fallbackBaseVersion;
        var edits = new List<SceneEntityEdit>();
        bool hasEdits = false;

        foreach (JsonProperty prop in root.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "schema":
                    if (prop.Value.ValueKind != JsonValueKind.String || prop.Value.GetString() != "tidefront.scene_patch/1")
                        return WorkspaceResult<ScenePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "Expected schema 'tidefront.scene_patch/1'.", "schema");
                    break;
                case "baseVersion":
                    if (!TryReadInt(prop.Value, out int bv))
                        return WorkspaceResult<ScenePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "baseVersion must be an integer.", "baseVersion");
                    baseVer = bv;
                    break;
                case "edits":
                    if (prop.Value.ValueKind != JsonValueKind.Array)
                        return WorkspaceResult<ScenePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "edits must be an array.", "edits");
                    hasEdits = true;
                    int idx = 0;
                    foreach (JsonElement item in prop.Value.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object)
                            return WorkspaceResult<ScenePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "Each edit must be an object.", $"edits[{idx}]");
                        string? guid = null;
                        float[]? pos = null, rot = null, scl = null;
                        foreach (JsonProperty ep in item.EnumerateObject())
                        {
                            switch (ep.Name)
                            {
                                case "entityGuid":
                                    if (ep.Value.ValueKind != JsonValueKind.String)
                                        return WorkspaceResult<ScenePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "entityGuid must be a string.", $"edits[{idx}].entityGuid");
                                    guid = ep.Value.GetString();
                                    break;
                                case "position":
                                    if (!TryReadVec3(ep.Value, out pos))
                                        return WorkspaceResult<ScenePatchRequest>.Fail("EX_INVALID_VECTOR", "position must be a 3-number array.", $"edits[{idx}].position");
                                    break;
                                case "rotation":
                                    if (!TryReadVec3(ep.Value, out rot))
                                        return WorkspaceResult<ScenePatchRequest>.Fail("EX_INVALID_VECTOR", "rotation must be a 3-number array.", $"edits[{idx}].rotation");
                                    break;
                                case "scale":
                                    if (!TryReadVec3(ep.Value, out scl))
                                        return WorkspaceResult<ScenePatchRequest>.Fail("EX_INVALID_VECTOR", "scale must be a 3-number array.", $"edits[{idx}].scale");
                                    break;
                                default:
                                    return WorkspaceResult<ScenePatchRequest>.Fail("EX_UNKNOWN_PATCH_FIELD", $"Unknown scene edit field '{ep.Name}'.", $"edits[{idx}].{ep.Name}");
                            }
                        }
                        if (string.IsNullOrWhiteSpace(guid))
                            return WorkspaceResult<ScenePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "entityGuid is required.", $"edits[{idx}].entityGuid");
                        edits.Add(new SceneEntityEdit(guid, pos, rot, scl));
                        idx++;
                    }
                    break;
                default:
                    return WorkspaceResult<ScenePatchRequest>.Fail("EX_UNKNOWN_PATCH_FIELD", $"Unknown scene patch field '{prop.Name}'.", prop.Name);
            }
        }

        if (!baseVer.HasValue)
            return WorkspaceResult<ScenePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "baseVersion is required.", "baseVersion");
        if (!hasEdits)
            return WorkspaceResult<ScenePatchRequest>.Fail("EX_INVALID_PATCH_JSON", "edits array is required.", "edits");
        return WorkspaceResult<ScenePatchRequest>.Success(new ScenePatchRequest(baseVer.Value, edits));
    }

    public static WorkspaceResult<(int BaseVersion, WavePatchRequest? Wave, ScenePatchRequest? Scene)> ParseCombinedPatch(
        JsonElement root, int? fallbackBaseVersion = null)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return WorkspaceResult<(int, WavePatchRequest?, ScenePatchRequest?)>.Fail("EX_INVALID_PATCH_JSON", "Combined patch must be a JSON object.");

        int? explicitOuterBase = null;
        JsonElement? waveEl = null;
        JsonElement? sceneEl = null;

        foreach (JsonProperty prop in root.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "baseVersion":
                    if (!TryReadInt(prop.Value, out int bv))
                        return WorkspaceResult<(int, WavePatchRequest?, ScenePatchRequest?)>.Fail("EX_INVALID_PATCH_JSON", "baseVersion must be an integer.", "baseVersion");
                    explicitOuterBase = bv;
                    break;
                case "wavePatch":
                    if (prop.Value.ValueKind != JsonValueKind.Null) waveEl = prop.Value;
                    break;
                case "scenePatch":
                    if (prop.Value.ValueKind != JsonValueKind.Null) sceneEl = prop.Value;
                    break;
                default:
                    return WorkspaceResult<(int, WavePatchRequest?, ScenePatchRequest?)>.Fail("EX_UNKNOWN_PATCH_FIELD", $"Unknown combined patch field '{prop.Name}'.", prop.Name);
            }
        }

        if (fallbackBaseVersion.HasValue && explicitOuterBase.HasValue && explicitOuterBase.Value != fallbackBaseVersion.Value)
            return WorkspaceResult<(int, WavePatchRequest?, ScenePatchRequest?)>.Fail(
                "EX_STALE_BASE_VERSION",
                $"Combined patch baseVersion={explicitOuterBase.Value} conflicts with expectedVersion={fallbackBaseVersion.Value}.",
                "baseVersion");

        int? baseVer = explicitOuterBase ?? fallbackBaseVersion;
        if (!baseVer.HasValue)
            return WorkspaceResult<(int, WavePatchRequest?, ScenePatchRequest?)>.Fail("EX_INVALID_PATCH_JSON", "baseVersion is required.", "baseVersion");

        WavePatchRequest? waveReq = null;
        if (waveEl.HasValue)
        {
            var wr = ParseWavePatch(waveEl.Value, baseVer.Value);
            if (!wr.Ok) return WorkspaceResult<(int, WavePatchRequest?, ScenePatchRequest?)>.Fail(wr.Code, wr.Message, wr.FieldPath, wr.ConflictTick, wr.ConflictEntity);
            if (wr.Data!.BaseVersion != baseVer.Value)
                return WorkspaceResult<(int, WavePatchRequest?, ScenePatchRequest?)>.Fail(
                    "EX_STALE_BASE_VERSION",
                    $"Nested wavePatch.baseVersion={wr.Data.BaseVersion} conflicts with combined baseVersion={baseVer.Value}.",
                    "wavePatch.baseVersion");
            waveReq = wr.Data;
        }
        ScenePatchRequest? sceneReq = null;
        if (sceneEl.HasValue)
        {
            var sr = ParseScenePatch(sceneEl.Value, baseVer.Value);
            if (!sr.Ok) return WorkspaceResult<(int, WavePatchRequest?, ScenePatchRequest?)>.Fail(sr.Code, sr.Message, sr.FieldPath, sr.ConflictTick, sr.ConflictEntity);
            if (sr.Data!.BaseVersion != baseVer.Value)
                return WorkspaceResult<(int, WavePatchRequest?, ScenePatchRequest?)>.Fail(
                    "EX_STALE_BASE_VERSION",
                    $"Nested scenePatch.baseVersion={sr.Data.BaseVersion} conflicts with combined baseVersion={baseVer.Value}.",
                    "scenePatch.baseVersion");
            sceneReq = sr.Data;
        }
        return WorkspaceResult<(int, WavePatchRequest?, ScenePatchRequest?)>.Success((baseVer.Value, waveReq, sceneReq));
    }

    private static bool TryReadInt(JsonElement el, out int value)
    {
        value = 0;
        return el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value);
    }

    private static bool TryReadUlong(JsonElement el, out ulong value)
    {
        value = 0;
        return el.ValueKind == JsonValueKind.Number && el.TryGetUInt64(out value);
    }

    private static bool TryReadVec3(JsonElement el, out float[]? vec)
    {
        vec = null;
        if (el.ValueKind == JsonValueKind.Null) return true;
        if (el.ValueKind != JsonValueKind.Array || el.GetArrayLength() != 3) return false;
        var arr = new float[3];
        for (int i = 0; i < 3; ++i)
        {
            if (el[i].ValueKind != JsonValueKind.Number || !el[i].TryGetSingle(out arr[i]) || !float.IsFinite(arr[i]))
                return false;
        }
        vec = arr;
        return true;
    }
}
