using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Atlantis.Experiment.Authoring;
using Atlantis.Gameplay;

[assembly: InternalsVisibleTo("Atlantis.PrototypeBridge.Tests")]

namespace Atlantis.PrototypeBridge;

public sealed record PrototypeSceneSpec(string GltfPath, string EntrySceneGuid, string ActiveCameraNode);

public sealed record PrototypeEntityBinding(string NodeName, string EntityGuid, string Role);

public sealed record PrototypeRulesSpec(string SchedulePath, string ProtectionPath);

public sealed record PrototypeManifest(
    string Schema,
    string Name,
    int TickRateHz,
    ulong TotalTicks,
    PrototypeSceneSpec Scene,
    IReadOnlyList<PrototypeEntityBinding> EntityBindings,
    PrototypeRulesSpec Rules,
    IReadOnlyList<string> Policies,
    string GoldenTraceDir,
    string? SimulationEntry,
    string SourceSha256,
    string? BehaviorIrPath = null,
    string? PresentationPath = null,
    string? InputMapPath = null,
    IReadOnlyDictionary<string, string>? Workloads = null,
    IReadOnlyDictionary<string, string>? InputStreams = null)
{
    public const string SchemaId = "atlantis.threejs_prototype/1";
}

public sealed record ParityEntitySnapshot(string EntityGuid, double[] Position, bool Active);

public sealed record ParityCheckpoint(
    ulong Tick,
    string StateDigest,
    IReadOnlyDictionary<string, long> Counters,
    IReadOnlyList<ParityEntitySnapshot> Entities,
    string? RollingDigest = null);

public sealed record ParityAssertionSnapshot(
    string Name,
    ulong Tick,
    bool Passed,
    string Metric,
    long Actual,
    string Op,
    long Expected,
    string Detail);

public sealed record ParityTraceDocument(
    string Schema,
    string PrototypeName,
    string Policy,
    int TickRateHz,
    ulong TotalTicks,
    ulong Seed,
    string ScheduleSha256,
    string ProtectionSha256,
    string SceneSha256,
    IReadOnlyList<ParityCheckpoint> Checkpoints,
    string FinalDigest,
    string? BehaviorIrSha256 = null,
    string? ExecutionSource = null,
    string? ImportRecordSha256 = null,
    IReadOnlyList<string>? TickDigests = null,
    string? InputStreamSha256 = null,
    ulong? TerminalTick = null,
    string? Outcome = null,
    string? DefeatReason = null,
    IReadOnlyList<ParityAssertionSnapshot>? Assertions = null)
{
    public const string SchemaId = "atlantis.parity_trace/1";
    public const string SchemaIdV2 = "atlantis.parity_trace/2";
}

public sealed record ParityVerifyOptions(
    double Epsilon = ParityGateVerifier.DefaultEpsilon,
    bool Strict = false,
    string? ImportRecordPath = null,
    string? RequireExecutionSource = null);

public sealed record PrototypeImportOptions(
    string PrototypeDir,
    string OutputProjectDir,
    string? GltfImporterExe = null,
    bool Overwrite = false,
    bool PreserveCustomCode = true);

public sealed record PrototypeImportReport(
    string Schema,
    string PrototypeName,
    string OutputProjectDir,
    string EntrySceneGuid,
    string EntryScenePath,
    int ImportedMeshCount,
    int ImportedMaterialCount,
    int ImportedNodeCount,
    int BoundEntityCount,
    IReadOnlyList<string> GoldenPolicies,
    bool UsedNativeGltfImporter,
    string ProjectFileSha256,
    string SceneSha256,
    string ScheduleSha256,
    string ProtectionSha256,
    string? BehaviorIrSha256 = null,
    int TriggerZoneCount = 0,
    string? ImportRecordSha256 = null)
{
    public const string SchemaId = "atlantis.prototype_import_report/1";
}

public sealed record ParityFirstDivergence(
    string Policy,
    ulong Tick,
    string Field,
    string Expected,
    string Actual,
    string? EntityGuid = null);

public sealed record ParityPolicyResult(
    string Policy,
    string Verdict,
    int CheckpointCount,
    string ExpectedFinalDigest,
    string ActualFinalDigest,
    ParityFirstDivergence? FirstDivergence = null);

public sealed record ParityVerificationReport(
    string Schema,
    string Verdict,
    double Epsilon,
    int PolicyCount,
    int PassedPolicyCount,
    int DivergentTicks,
    ParityFirstDivergence? FirstDivergence,
    IReadOnlyList<ParityPolicyResult> Policies,
    string ComparisonScope = "directory_existing_files")
{
    public const string SchemaId = "atlantis.parity_verification_report/1";
}

// Strict UTF-8 reader codecs for atlantis.threejs_prototype/1 and atlantis.parity_trace/1 (Spec 0367 R1-R2).
public static class PrototypeContractCodec
{
    private static readonly Regex IdentifierPattern = new("^[A-Za-z][A-Za-z0-9_]{0,63}$", RegexOptions.Compiled);
    private static readonly Regex Hex64Pattern = new("^[0-9a-f]{64}$", RegexOptions.Compiled);
    private static readonly HashSet<string> ValidRoles = new(StringComparer.Ordinal) { "protected", "writable", "marker", "camera", "light" };
    private const ulong MaxReasonableTicks = 1_000_000_000UL;

    public static WorkspaceResult<PrototypeManifest> LoadManifest(string manifestPath)
    {
        if (!File.Exists(manifestPath))
            return WorkspaceResult<PrototypeManifest>.Fail("PB_MANIFEST_NOT_FOUND", $"Prototype manifest not found at '{manifestPath}'.");
        try
        {
            return ParseManifest(File.ReadAllBytes(manifestPath));
        }
        catch (IOException ex)
        {
            return WorkspaceResult<PrototypeManifest>.Fail("PB_IO_ERROR", ex.Message);
        }
    }

    public static WorkspaceResult<PrototypeManifest> ParseManifest(ReadOnlySpan<byte> utf8)
    {
        ReadOnlySpan<byte> span = StripUtf8Bom(utf8);
        // Normalize CRLF->LF before hashing SourceSha256 so import_record.json is identical across Windows and Linux checkouts.
        string sha = Sha256Hex(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(span).Replace("\r\n", "\n")));
        try
        {
            var reader = new Utf8JsonReader(span, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return WorkspaceResult<PrototypeManifest>.Fail("PB_MANIFEST_JSON", "Prototype manifest root must be a JSON object.");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? schema = null, name = null, goldenTraceDir = null, simEntry = null, behaviorIr = null, presentationPath = null, inputMapPath = null;
            int? tickRate = null;
            ulong? totalTicks = null;
            PrototypeSceneSpec? scene = null;
            List<PrototypeEntityBinding>? bindings = null;
            PrototypeRulesSpec? rules = null;
            List<string>? policies = null;
            Dictionary<string, string>? workloads = null, inputStreams = null;

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string prop = reader.GetString()!;
                if (!seen.Add(prop))
                    return WorkspaceResult<PrototypeManifest>.Fail("PB_MANIFEST_DUP", $"Duplicate manifest field '{prop}'.", prop);
                if (!reader.Read())
                    return WorkspaceResult<PrototypeManifest>.Fail("PB_MANIFEST_JSON", "Unexpected end of manifest JSON.", prop);

                switch (prop)
                {
                    case "schema":
                        schema = ReadRequiredString(ref reader, prop);
                        break;
                    case "name":
                        name = ReadRequiredString(ref reader, prop);
                        if (!IdentifierPattern.IsMatch(name))
                            throw new ContractException("PB_MANIFEST_NAME", $"Prototype name '{name}' must match [A-Za-z][A-Za-z0-9_]{{0,63}}.", prop);
                        break;
                    case "tickRateHz":
                        tickRate = ReadPositiveInt(ref reader, prop, 1, 1000);
                        break;
                    case "totalTicks":
                        totalTicks = ReadPositiveUlong(ref reader, prop, 1UL, MaxReasonableTicks);
                        break;
                    case "scene":
                        scene = ReadSceneSpec(ref reader);
                        break;
                    case "entityBindings":
                        bindings = ReadEntityBindings(ref reader);
                        break;
                    case "rules":
                        rules = ReadRulesSpec(ref reader);
                        break;
                    case "policies":
                        policies = ReadUniqueNonEmptyStrings(ref reader, prop);
                        break;
                    case "goldenTraceDir":
                        goldenTraceDir = ValidateRelativePath(ReadRequiredString(ref reader, prop), prop);
                        break;
                    case "simulationEntry":
                        simEntry = reader.TokenType == JsonTokenType.Null
                            ? null
                            : ValidateRelativePath(ReadRequiredString(ref reader, prop), prop);
                        break;
                    case "behaviorIr":
                        // Null retains Path A; relative string activates Path B declarative IR (v1 or v2); any other type fails closed (ADR 0400 D1).
                        if (reader.TokenType == JsonTokenType.Null)
                            behaviorIr = null;
                        else if (reader.TokenType == JsonTokenType.String)
                            behaviorIr = ValidateRelativePath(ReadRequiredString(ref reader, prop), prop);
                        else
                            return WorkspaceResult<PrototypeManifest>.Fail("PB_UNSUPPORTED_BEHAVIOR_IR", "'behaviorIr' must be null (Path A) or a relative path string to an atlantis.behavior_ir/1, /2, or /3 file (Path B).", prop);
                        break;
                    case "presentation":
                        presentationPath = reader.TokenType == JsonTokenType.Null ? null : ValidateRelativePath(ReadRequiredString(ref reader, prop), prop);
                        break;
                    case "inputMap":
                        inputMapPath = reader.TokenType == JsonTokenType.Null ? null : ValidateRelativePath(ReadRequiredString(ref reader, prop), prop);
                        break;
                    case "workloads":
                        workloads = reader.TokenType == JsonTokenType.Null ? null : ReadStringPathMap(ref reader, prop);
                        break;
                    case "inputStreams":
                        inputStreams = reader.TokenType == JsonTokenType.Null ? null : ReadStringPathMap(ref reader, prop);
                        break;
                    default:
                        return WorkspaceResult<PrototypeManifest>.Fail("PB_MANIFEST_UNKNOWN", $"Unknown prototype manifest field '{prop}'.", prop);
                }
            }

            EnsureNoTrailingTokens(ref reader, "PB_MANIFEST_TRAILING");
            if (schema != PrototypeManifest.SchemaId)
                return WorkspaceResult<PrototypeManifest>.Fail("PB_MANIFEST_SCHEMA", $"Expected schema '{PrototypeManifest.SchemaId}', got '{schema}'.", "schema");
            if (name is null || !tickRate.HasValue || !totalTicks.HasValue || scene is null || bindings is null || rules is null || policies is null || goldenTraceDir is null)
                return WorkspaceResult<PrototypeManifest>.Fail("PB_MANIFEST_MISSING", "Prototype manifest is missing one or more required fields.");
            if (behaviorIr is null && simEntry is null)
                return WorkspaceResult<PrototypeManifest>.Fail("PB_MANIFEST_MISSING", "Prototype manifest requires 'simulationEntry' when 'behaviorIr' is null.", "simulationEntry");
            if (policies.Count == 0)
                return WorkspaceResult<PrototypeManifest>.Fail("PB_MANIFEST_POLICIES", "Prototype manifest must declare at least one parity policy.", "policies");

            return WorkspaceResult<PrototypeManifest>.Success(new PrototypeManifest(
                schema, name, tickRate.Value, totalTicks.Value, scene, bindings, rules, policies, goldenTraceDir, simEntry, sha, behaviorIr, presentationPath, inputMapPath, workloads, inputStreams));
        }
        catch (ContractException ex)
        {
            return WorkspaceResult<PrototypeManifest>.Fail(ex.Code, ex.Message, ex.FieldPath);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidDataException)
        {
            return WorkspaceResult<PrototypeManifest>.Fail("PB_MANIFEST_JSON", ex.Message);
        }
    }

    public static WorkspaceResult<ParityTraceDocument> LoadTrace(string tracePath)
    {
        if (!File.Exists(tracePath))
            return WorkspaceResult<ParityTraceDocument>.Fail("PB_TRACE_NOT_FOUND", $"Parity trace not found at '{tracePath}'.");
        try
        {
            return ParseTrace(File.ReadAllBytes(tracePath));
        }
        catch (IOException ex)
        {
            return WorkspaceResult<ParityTraceDocument>.Fail("PB_IO_ERROR", ex.Message);
        }
    }

    public static WorkspaceResult<ParityTraceDocument> ParseTrace(ReadOnlySpan<byte> utf8)
    {
        try
        {
            ReadOnlySpan<byte> span = StripUtf8Bom(utf8);
            var reader = new Utf8JsonReader(span, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return WorkspaceResult<ParityTraceDocument>.Fail("PB_TRACE_JSON", "Parity trace root must be a JSON object.");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? schema = null, protoName = null, policy = null, schedSha = null, protSha = null, sceneSha = null, irSha = null, finalDigest = null;
            string? execSource = null, importRecSha = null, inputStreamSha = null, outcome = null, defeatReason = null;
            int? tickRate = null;
            ulong? totalTicks = null, seed = null, terminalTick = null;
            List<ParityCheckpoint>? checkpoints = null;
            List<string>? tickDigests = null;
            List<ParityAssertionSnapshot>? assertions = null;

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string prop = reader.GetString()!;
                if (!seen.Add(prop))
                    return WorkspaceResult<ParityTraceDocument>.Fail("PB_TRACE_DUP", $"Duplicate parity trace field '{prop}'.", prop);
                if (!reader.Read())
                    return WorkspaceResult<ParityTraceDocument>.Fail("PB_TRACE_JSON", "Unexpected end of parity trace JSON.", prop);

                switch (prop)
                {
                    case "schema": schema = ReadRequiredString(ref reader, prop); break;
                    case "prototypeName": protoName = ReadRequiredString(ref reader, prop); break;
                    case "policy": policy = ReadRequiredString(ref reader, prop); break;
                    case "tickRateHz": tickRate = ReadPositiveInt(ref reader, prop, 1, 1000); break;
                    case "totalTicks": totalTicks = ReadPositiveUlong(ref reader, prop, 1UL, MaxReasonableTicks); break;
                    case "terminalTick": terminalTick = reader.TokenType == JsonTokenType.Null ? null : ReadPositiveUlong(ref reader, prop, 1UL, MaxReasonableTicks); break;
                    case "outcome": outcome = reader.TokenType == JsonTokenType.Null ? null : ReadRequiredString(ref reader, prop); break;
                    case "defeatReason": defeatReason = reader.TokenType == JsonTokenType.Null ? null : ReadRequiredString(ref reader, prop); break;
                    case "seed": seed = ReadNonNegUlong(ref reader, prop); break;
                    case "executionSource": execSource = reader.TokenType == JsonTokenType.Null ? null : ReadRequiredString(ref reader, prop); break;
                    case "importRecordSha256": importRecSha = reader.TokenType == JsonTokenType.Null ? null : ReadSha256(ref reader, prop); break;
                    case "inputStreamSha256": inputStreamSha = reader.TokenType == JsonTokenType.Null ? null : ReadSha256(ref reader, prop); break;
                    case "scheduleSha256": schedSha = ReadSha256(ref reader, prop); break;
                    case "protectionSha256": protSha = ReadSha256(ref reader, prop); break;
                    case "sceneSha256": sceneSha = ReadSha256(ref reader, prop); break;
                    case "behaviorIrSha256": irSha = reader.TokenType == JsonTokenType.Null ? null : ReadSha256(ref reader, prop); break;
                    case "tickDigests": tickDigests = reader.TokenType == JsonTokenType.Null ? null : ReadTickDigests(ref reader, prop); break;
                    case "checkpoints": checkpoints = ReadCheckpoints(ref reader); break;
                    case "assertions": assertions = reader.TokenType == JsonTokenType.Null ? null : ReadAssertions(ref reader, prop); break;
                    case "finalDigest": finalDigest = ReadSha256(ref reader, prop); break;
                    default:
                        return WorkspaceResult<ParityTraceDocument>.Fail("PB_TRACE_UNKNOWN", $"Unknown parity trace field '{prop}'.", prop);
                }
            }

            EnsureNoTrailingTokens(ref reader, "PB_TRACE_TRAILING");
            if (schema is not (ParityTraceDocument.SchemaId or ParityTraceDocument.SchemaIdV2))
                return WorkspaceResult<ParityTraceDocument>.Fail("PB_TRACE_SCHEMA", $"Expected schema '{ParityTraceDocument.SchemaId}' or '{ParityTraceDocument.SchemaIdV2}', got '{schema}'.", "schema");
            if (protoName is null || policy is null || !tickRate.HasValue || !totalTicks.HasValue || !seed.HasValue
                || schedSha is null || protSha is null || sceneSha is null || checkpoints is null || finalDigest is null)
                return WorkspaceResult<ParityTraceDocument>.Fail("PB_TRACE_MISSING", "Parity trace is missing required fields.");
            if (checkpoints.Count == 0)
                return WorkspaceResult<ParityTraceDocument>.Fail("PB_TRACE_EMPTY", "Parity trace must contain at least one checkpoint.", "checkpoints");
            if (terminalTick.HasValue && terminalTick.Value > totalTicks.Value)
                return WorkspaceResult<ParityTraceDocument>.Fail("PB_TRACE_TERMINAL_TICK", $"terminalTick ({terminalTick.Value}) exceeds totalTicks ({totalTicks.Value}).", "terminalTick");

            ulong expectedDigestTicks = terminalTick ?? totalTicks.Value;
            if (schema == ParityTraceDocument.SchemaIdV2)
            {
                if (string.IsNullOrWhiteSpace(execSource))
                    return WorkspaceResult<ParityTraceDocument>.Fail("PB_TRACE_MISSING", "Parity trace v2 requires non-empty 'executionSource'.", "executionSource");
                if (tickDigests is null || (ulong)tickDigests.Count != expectedDigestTicks)
                    return WorkspaceResult<ParityTraceDocument>.Fail("PB_TRACE_TICK_DIGESTS", $"Parity trace v2 requires tickDigests.Length == {expectedDigestTicks}, got {tickDigests?.Count ?? 0}.", "tickDigests");
            }
            else if (tickDigests is not null && (ulong)tickDigests.Count != expectedDigestTicks)
            {
                return WorkspaceResult<ParityTraceDocument>.Fail("PB_TRACE_TICK_DIGESTS", $"tickDigests.Length ({tickDigests.Count}) != {expectedDigestTicks}.", "tickDigests");
            }

            return WorkspaceResult<ParityTraceDocument>.Success(new ParityTraceDocument(
                schema, protoName, policy, tickRate.Value, totalTicks.Value, seed.Value,
                schedSha, protSha, sceneSha, checkpoints, finalDigest, irSha, execSource, importRecSha, tickDigests,
                inputStreamSha, terminalTick, outcome, defeatReason, assertions));
        }
        catch (ContractException ex)
        {
            return WorkspaceResult<ParityTraceDocument>.Fail(ex.Code, ex.Message, ex.FieldPath);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidDataException)
        {
            return WorkspaceResult<ParityTraceDocument>.Fail("PB_TRACE_JSON", ex.Message);
        }
    }

    public static string ComputeCheckpointStateDigest(
        ulong tick,
        IReadOnlyDictionary<string, long> counters,
        IReadOnlyList<ParityEntitySnapshot> entities,
        string? rollingDigest = null)
    {
        var sb = new StringBuilder(320);
        sb.Append("t=").Append(tick.ToString(CultureInfo.InvariantCulture));
        foreach (var kv in counters.OrderBy(static k => k.Key, StringComparer.Ordinal))
            sb.Append('|').Append(kv.Key).Append('=').Append(kv.Value.ToString(CultureInfo.InvariantCulture));
        foreach (ParityEntitySnapshot e in entities.OrderBy(static x => x.EntityGuid, StringComparer.Ordinal))
        {
            sb.Append('|').Append(e.EntityGuid).Append(':')
              .Append(e.Active ? '1' : '0').Append(':')
              .Append(FormatFixed4(e.Position[0])).Append(',')
              .Append(FormatFixed4(e.Position[1])).Append(',')
              .Append(FormatFixed4(e.Position[2]));
        }
        if (rollingDigest is not null)
            sb.Append("|roll=").Append(rollingDigest);
        return Sha256Hex(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    public static string ComputeFinalDigest(IReadOnlyList<ParityCheckpoint> checkpoints)
    {
        var sb = new StringBuilder(checkpoints.Count * 76);
        foreach (ParityCheckpoint cp in checkpoints)
            sb.Append(cp.Tick.ToString(CultureInfo.InvariantCulture)).Append(':').Append(cp.StateDigest).Append('\n');
        return Sha256Hex(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    public static string FormatFixed4(double v)
    {
        double r = Math.Round(v, 4, MidpointRounding.AwayFromZero);
        if (Math.Abs(r) < 0.00005) r = 0.0;
        return r.ToString("0.0000", CultureInfo.InvariantCulture);
    }

    public static string Sha256Hex(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static string Sha256File(string path) => Sha256Hex(File.ReadAllBytes(path));

    // Strips UTF-8 BOM and normalizes CRLF->LF before hashing so provenance is cross-OS deterministic (M5 / m2).
    public static string Sha256FileUtf8LfNoBom(string path)
    {
        string text = File.ReadAllText(path, Encoding.UTF8);
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        return Sha256Hex(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n")));
    }

    public static string ResolveSafeChildPath(string baseDir, string relativePath, string fieldPath)
    {
        string norm = ValidateRelativePath(relativePath, fieldPath);
        string root = Path.GetFullPath(baseDir);
        string full = Path.GetFullPath(Path.Combine(root, norm.Replace('/', Path.DirectorySeparatorChar)));
        string prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new ContractException("PB_PATH_TRAVERSAL", $"Path '{relativePath}' escapes base directory.", fieldPath);
        return full;
    }

    public static string ValidateRelativePath(string raw, string fieldPath)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new ContractException("PB_INVALID_PATH", $"Relative path '{fieldPath}' must be non-empty.", fieldPath);
        string norm = raw.Replace('\\', '/').Trim();
        if (Path.IsPathRooted(norm) || norm.StartsWith("/", StringComparison.Ordinal) || norm.Contains(':', StringComparison.Ordinal))
            throw new ContractException("PB_PATH_TRAVERSAL", $"Path '{raw}' must be a clean relative path.", fieldPath);
        foreach (string seg in norm.Split('/'))
        {
            if (seg is "" or "." or "..")
                throw new ContractException("PB_PATH_TRAVERSAL", $"Path '{raw}' contains disallowed segment '{seg}'.", fieldPath);
        }
        return norm;
    }

    private static PrototypeSceneSpec ReadSceneSpec(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new ContractException("PB_MANIFEST_JSON", "'scene' must be a JSON object.", "scene");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? gltfPath = null, sceneGuid = null, camNode = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string prop = reader.GetString()!;
            if (!seen.Add(prop)) throw new ContractException("PB_MANIFEST_DUP", $"Duplicate scene field '{prop}'.", $"scene.{prop}");
            if (!reader.Read()) throw new ContractException("PB_MANIFEST_JSON", "Unexpected end of scene spec.", $"scene.{prop}");
            switch (prop)
            {
                case "gltfPath": gltfPath = ValidateRelativePath(ReadRequiredString(ref reader, "scene.gltfPath"), "scene.gltfPath"); break;
                case "entrySceneGuid": sceneGuid = ParseLowerGuid(ReadRequiredString(ref reader, "scene.entrySceneGuid"), "scene.entrySceneGuid"); break;
                case "activeCameraNode": camNode = ReadRequiredString(ref reader, "scene.activeCameraNode"); break;
                default: throw new ContractException("PB_MANIFEST_UNKNOWN", $"Unknown scene field '{prop}'.", $"scene.{prop}");
            }
        }
        if (gltfPath is null || sceneGuid is null || camNode is null)
            throw new ContractException("PB_MANIFEST_MISSING", "scene requires gltfPath, entrySceneGuid, and activeCameraNode.", "scene");
        return new PrototypeSceneSpec(gltfPath, sceneGuid, camNode);
    }

    private static List<PrototypeEntityBinding> ReadEntityBindings(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new ContractException("PB_MANIFEST_JSON", "'entityBindings' must be a JSON array.", "entityBindings");
        var list = new List<PrototypeEntityBinding>();
        var seenNodes = new HashSet<string>(StringComparer.Ordinal);
        var seenGuids = new HashSet<string>(StringComparer.Ordinal);
        int idx = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
                throw new ContractException("PB_MANIFEST_JSON", "Each entityBinding must be an object.", $"entityBindings[{idx}]");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? nodeName = null, guid = null, role = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string prop = reader.GetString()!;
                if (!seen.Add(prop)) throw new ContractException("PB_MANIFEST_DUP", $"Duplicate entityBinding field '{prop}'.", $"entityBindings[{idx}].{prop}");
                if (!reader.Read()) throw new ContractException("PB_MANIFEST_JSON", "Unexpected end of entityBinding.", $"entityBindings[{idx}]");
                switch (prop)
                {
                    case "nodeName": nodeName = ReadRequiredString(ref reader, $"entityBindings[{idx}].nodeName"); break;
                    case "entityGuid": guid = ParseLowerGuid(ReadRequiredString(ref reader, $"entityBindings[{idx}].entityGuid"), $"entityBindings[{idx}].entityGuid"); break;
                    case "role":
                        role = ReadRequiredString(ref reader, $"entityBindings[{idx}].role");
                        if (!ValidRoles.Contains(role))
                            throw new ContractException("PB_MANIFEST_ROLE", $"Invalid entityBinding role '{role}'.", $"entityBindings[{idx}].role");
                        break;
                    default: throw new ContractException("PB_MANIFEST_UNKNOWN", $"Unknown entityBinding field '{prop}'.", $"entityBindings[{idx}].{prop}");
                }
            }
            if (nodeName is null || guid is null || role is null)
                throw new ContractException("PB_MANIFEST_MISSING", "entityBinding requires nodeName, entityGuid, and role.", $"entityBindings[{idx}]");
            if (!seenNodes.Add(nodeName))
                throw new ContractException("PB_BINDING_DUP", $"Duplicate entityBinding nodeName '{nodeName}'.", $"entityBindings[{idx}].nodeName");
            if (!seenGuids.Add(guid))
                throw new ContractException("PB_BINDING_DUP", $"Duplicate entityBinding entityGuid '{guid}'.", $"entityBindings[{idx}].entityGuid");
            list.Add(new PrototypeEntityBinding(nodeName, guid, role));
            idx++;
        }
        return list;
    }

    private static PrototypeRulesSpec ReadRulesSpec(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new ContractException("PB_MANIFEST_JSON", "'rules' must be a JSON object.", "rules");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? sched = null, prot = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string prop = reader.GetString()!;
            if (!seen.Add(prop)) throw new ContractException("PB_MANIFEST_DUP", $"Duplicate rules field '{prop}'.", $"rules.{prop}");
            if (!reader.Read()) throw new ContractException("PB_MANIFEST_JSON", "Unexpected end of rules spec.", $"rules.{prop}");
            switch (prop)
            {
                case "schedulePath": sched = ValidateRelativePath(ReadRequiredString(ref reader, "rules.schedulePath"), "rules.schedulePath"); break;
                case "protectionPath": prot = ValidateRelativePath(ReadRequiredString(ref reader, "rules.protectionPath"), "rules.protectionPath"); break;
                default: throw new ContractException("PB_MANIFEST_UNKNOWN", $"Unknown rules field '{prop}'.", $"rules.{prop}");
            }
        }
        if (sched is null || prot is null)
            throw new ContractException("PB_MANIFEST_MISSING", "rules requires schedulePath and protectionPath.", "rules");
        return new PrototypeRulesSpec(sched, prot);
    }

    private static List<ParityCheckpoint> ReadCheckpoints(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new ContractException("PB_TRACE_JSON", "'checkpoints' must be a JSON array.", "checkpoints");
        var list = new List<ParityCheckpoint>();
        ulong? prevTick = null;
        int idx = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
                throw new ContractException("PB_TRACE_JSON", "Checkpoint must be a JSON object.", $"checkpoints[{idx}]");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            ulong? tick = null;
            string? digest = null, rolling = null;
            Dictionary<string, long>? counters = null;
            List<ParityEntitySnapshot>? entities = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string prop = reader.GetString()!;
                if (!seen.Add(prop)) throw new ContractException("PB_TRACE_DUP", $"Duplicate checkpoint field '{prop}'.", $"checkpoints[{idx}].{prop}");
                if (!reader.Read()) throw new ContractException("PB_TRACE_JSON", "Unexpected end of checkpoint.", $"checkpoints[{idx}]");
                switch (prop)
                {
                    case "tick": tick = ReadNonNegUlong(ref reader, $"checkpoints[{idx}].tick"); break;
                    case "stateDigest": digest = ReadSha256(ref reader, $"checkpoints[{idx}].stateDigest"); break;
                    case "rollingDigest": rolling = reader.TokenType == JsonTokenType.Null ? null : ReadSha256(ref reader, $"checkpoints[{idx}].rollingDigest"); break;
                    case "counters": counters = ReadCounters(ref reader, $"checkpoints[{idx}].counters"); break;
                    case "entities": entities = ReadEntitySnapshots(ref reader, $"checkpoints[{idx}].entities"); break;
                    default: throw new ContractException("PB_TRACE_UNKNOWN", $"Unknown checkpoint field '{prop}'.", $"checkpoints[{idx}].{prop}");
                }
            }
            if (!tick.HasValue || digest is null || counters is null || entities is null)
                throw new ContractException("PB_TRACE_MISSING", "Checkpoint requires tick, stateDigest, counters, and entities.", $"checkpoints[{idx}]");
            if (prevTick.HasValue && tick.Value <= prevTick.Value)
                throw new ContractException("PB_TRACE_ORDER", $"Checkpoint tick {tick.Value} is not strictly greater than previous {prevTick.Value}.", $"checkpoints[{idx}].tick");
            prevTick = tick.Value;
            list.Add(new ParityCheckpoint(tick.Value, digest, counters, entities, rolling));
            idx++;
        }
        return list;
    }

    private static Dictionary<string, long> ReadCounters(ref Utf8JsonReader reader, string fp)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new ContractException("PB_TRACE_JSON", $"'{fp}' must be an object.", fp);
        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string k = reader.GetString()!;
            if (map.ContainsKey(k)) throw new ContractException("PB_TRACE_DUP", $"Duplicate counter '{k}'.", $"{fp}.{k}");
            if (!reader.Read() || reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out long v))
                throw new ContractException("PB_TRACE_JSON", $"Counter '{k}' must be an integer.", $"{fp}.{k}");
            map[k] = v;
        }
        return map;
    }

    private static List<ParityEntitySnapshot> ReadEntitySnapshots(ref Utf8JsonReader reader, string fp)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new ContractException("PB_TRACE_JSON", $"'{fp}' must be an array.", fp);
        var list = new List<ParityEntitySnapshot>();
        var seenGuids = new HashSet<string>(StringComparer.Ordinal);
        int idx = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
                throw new ContractException("PB_TRACE_JSON", "Entity snapshot must be an object.", $"{fp}[{idx}]");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? guid = null;
            double[]? pos = null;
            bool? active = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string prop = reader.GetString()!;
                if (!seen.Add(prop)) throw new ContractException("PB_TRACE_DUP", $"Duplicate entity field '{prop}'.", $"{fp}[{idx}].{prop}");
                if (!reader.Read()) throw new ContractException("PB_TRACE_JSON", "Unexpected end of entity snapshot.", $"{fp}[{idx}]");
                switch (prop)
                {
                    case "entityGuid": guid = ParseLowerGuid(ReadRequiredString(ref reader, $"{fp}[{idx}].entityGuid"), $"{fp}[{idx}].entityGuid"); break;
                    case "position": pos = ReadVec3(ref reader, $"{fp}[{idx}].position"); break;
                    case "active":
                        if (reader.TokenType is not (JsonTokenType.True or JsonTokenType.False))
                            throw new ContractException("PB_TRACE_JSON", "Entity active must be boolean.", $"{fp}[{idx}].active");
                        active = reader.GetBoolean();
                        break;
                    default: throw new ContractException("PB_TRACE_UNKNOWN", $"Unknown entity snapshot field '{prop}'.", $"{fp}[{idx}].{prop}");
                }
            }
            if (guid is null || pos is null || !active.HasValue)
                throw new ContractException("PB_TRACE_MISSING", "Entity snapshot requires entityGuid, position, and active.", $"{fp}[{idx}]");
            if (!seenGuids.Add(guid))
                throw new ContractException("PB_TRACE_DUP", $"Duplicate entityGuid '{guid}' in checkpoint.", $"{fp}[{idx}].entityGuid");
            list.Add(new ParityEntitySnapshot(guid, pos, active.Value));
            idx++;
        }
        return list;
    }

    private static double[] ReadVec3(ref Utf8JsonReader reader, string fp)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new ContractException("PB_TRACE_JSON", $"'{fp}' must be a 3-number array.", fp);
        var vals = new double[3];
        int i = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (i >= 3 || reader.TokenType != JsonTokenType.Number || !reader.TryGetDouble(out double d) || !double.IsFinite(d))
                throw new ContractException("PB_TRACE_JSON", $"'{fp}' must contain exactly 3 finite numbers.", fp);
            vals[i++] = d;
        }
        if (i != 3) throw new ContractException("PB_TRACE_JSON", $"'{fp}' must contain exactly 3 numbers.", fp);
        return vals;
    }

    private static List<string> ReadUniqueNonEmptyStrings(ref Utf8JsonReader reader, string fp)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new ContractException("PB_MANIFEST_JSON", $"'{fp}' must be a string array.", fp);
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            string s = ReadRequiredString(ref reader, fp);
            if (!IdentifierPattern.IsMatch(s))
                throw new ContractException("PB_MANIFEST_POLICY", $"Policy '{s}' must be an identifier.", fp);
            if (!seen.Add(s))
                throw new ContractException("PB_MANIFEST_DUP", $"Duplicate policy '{s}'.", fp);
            list.Add(s);
        }
        return list;
    }

    private static string ReadRequiredString(ref Utf8JsonReader reader, string fp)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new ContractException("PB_JSON_TYPE", $"'{fp}' must be a string.", fp);
        string? s = reader.GetString();
        if (string.IsNullOrWhiteSpace(s))
            throw new ContractException("PB_JSON_VALUE", $"'{fp}' must be a non-empty string.", fp);
        return s;
    }

    private static string ReadSha256(ref Utf8JsonReader reader, string fp)
    {
        string s = ReadRequiredString(ref reader, fp).ToLowerInvariant();
        if (!Hex64Pattern.IsMatch(s))
            throw new ContractException("PB_INVALID_SHA256", $"'{fp}' must be a 64-char hex SHA-256.", fp);
        return s;
    }

    private static List<ParityAssertionSnapshot> ReadAssertions(ref Utf8JsonReader reader, string fp)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new ContractException("PB_TRACE_JSON", $"'{fp}' must be a JSON array.", fp);
        var list = new List<ParityAssertionSnapshot>();
        int idx = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
                throw new ContractException("PB_TRACE_JSON", "Assertion snapshot must be a JSON object.", $"{fp}[{idx}]");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? name = null, metric = null, op = null, detail = null;
            ulong? tick = null;
            bool? passed = null;
            long? actual = null, expected = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string prop = reader.GetString()!;
                if (!seen.Add(prop)) throw new ContractException("PB_TRACE_DUP", $"Duplicate assertion field '{prop}'.", $"{fp}[{idx}].{prop}");
                if (!reader.Read()) throw new ContractException("PB_TRACE_JSON", "Unexpected end of assertion snapshot.", $"{fp}[{idx}]");
                switch (prop)
                {
                    case "name": name = ReadRequiredString(ref reader, $"{fp}[{idx}].name"); break;
                    case "tick": tick = ReadNonNegUlong(ref reader, $"{fp}[{idx}].tick"); break;
                    case "passed":
                        if (reader.TokenType is not (JsonTokenType.True or JsonTokenType.False))
                            throw new ContractException("PB_TRACE_JSON", "Assertion 'passed' must be boolean.", $"{fp}[{idx}].passed");
                        passed = reader.GetBoolean();
                        break;
                    case "metric": metric = ReadRequiredString(ref reader, $"{fp}[{idx}].metric"); break;
                    case "actual":
                        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out long av))
                            throw new ContractException("PB_TRACE_JSON", "Assertion 'actual' must be integer.", $"{fp}[{idx}].actual");
                        actual = av;
                        break;
                    case "op": op = ReadRequiredString(ref reader, $"{fp}[{idx}].op"); break;
                    case "expected":
                        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out long ev))
                            throw new ContractException("PB_TRACE_JSON", "Assertion 'expected' must be integer.", $"{fp}[{idx}].expected");
                        expected = ev;
                        break;
                    case "detail": detail = reader.TokenType == JsonTokenType.Null ? "" : (reader.TokenType == JsonTokenType.String ? (reader.GetString() ?? "") : throw new ContractException("PB_TRACE_JSON", "Assertion 'detail' must be string.", $"{fp}[{idx}].detail")); break;
                    default: throw new ContractException("PB_TRACE_UNKNOWN", $"Unknown assertion field '{prop}'.", $"{fp}[{idx}].{prop}");
                }
            }
            if (name is null || !tick.HasValue || !passed.HasValue || metric is null || !actual.HasValue || op is null || !expected.HasValue)
                throw new ContractException("PB_TRACE_MISSING", "Assertion snapshot missing required fields.", $"{fp}[{idx}]");
            list.Add(new ParityAssertionSnapshot(name, tick.Value, passed.Value, metric, actual.Value, op, expected.Value, detail ?? ""));
            idx++;
        }
        return list;
    }

    private static List<string> ReadTickDigests(ref Utf8JsonReader reader, string fp)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new ContractException("PB_TRACE_JSON", $"'{fp}' must be an array of 16-char hex digests.", fp);
        var list = new List<string>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            string s = ReadRequiredString(ref reader, fp).ToLowerInvariant();
            if (s.Length != 16 || !IsLowerHex(s))
                throw new ContractException("PB_INVALID_TICK_DIGEST", $"'{fp}[{list.Count}]' must be a 16-char lowercase hex SHA-256 prefix.", $"{fp}[{list.Count}]");
            list.Add(s);
        }
        return list;
    }

    private static Dictionary<string, string> ReadStringPathMap(ref Utf8JsonReader reader, string fp)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new ContractException("PB_MANIFEST_JSON", $"'{fp}' must be an object mapping identifiers to relative paths.", fp);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string key = reader.GetString()!;
            if (!IdentifierPattern.IsMatch(key))
                throw new ContractException("PB_MANIFEST_NAME", $"Invalid key '{key}' in '{fp}'.", $"{fp}.{key}");
            if (!reader.Read())
                throw new ContractException("PB_MANIFEST_JSON", $"Unexpected end in '{fp}'.", fp);
            string rel = ValidateRelativePath(ReadRequiredString(ref reader, $"{fp}.{key}"), $"{fp}.{key}");
            if (!map.TryAdd(key, rel))
                throw new ContractException("PB_MANIFEST_DUP", $"Duplicate key '{key}' in '{fp}'.", $"{fp}.{key}");
        }
        return map;
    }

    private static bool IsLowerHex(string s)
    {
        for (int i = 0; i < s.Length; ++i)
        {
            char c = s[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
        }
        return true;
    }

    private static string ParseLowerGuid(string text, string fp)
    {
        try
        {
            return AssetGuid.Parse(text).ToString().ToLowerInvariant();
        }
        catch (Exception ex)
        {
            throw new ContractException("PB_INVALID_GUID", $"Invalid GUID '{text}' at '{fp}': {ex.Message}", fp);
        }
    }

    private static int ReadPositiveInt(ref Utf8JsonReader reader, string fp, int min, int max)
    {
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out int v) || v < min || v > max)
            throw new ContractException("PB_JSON_RANGE", $"'{fp}' must be an integer in [{min}, {max}].", fp);
        return v;
    }

    private static ulong ReadPositiveUlong(ref Utf8JsonReader reader, string fp, ulong min, ulong max)
    {
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetUInt64(out ulong v) || v < min || v > max)
            throw new ContractException("PB_JSON_RANGE", $"'{fp}' must be an integer in [{min}, {max}].", fp);
        return v;
    }

    private static ulong ReadNonNegUlong(ref Utf8JsonReader reader, string fp)
    {
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetUInt64(out ulong v))
            throw new ContractException("PB_JSON_RANGE", $"'{fp}' must be a non-negative integer.", fp);
        return v;
    }

    private static void EnsureNoTrailingTokens(ref Utf8JsonReader reader, string code)
    {
        try
        {
            if (reader.Read())
                throw new ContractException(code, "Unexpected trailing JSON content after root object.");
        }
        catch (JsonException)
        {
            throw new ContractException(code, "Unexpected trailing JSON content after root object.");
        }
    }

    private static ReadOnlySpan<byte> StripUtf8Bom(ReadOnlySpan<byte> utf8) =>
        utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF ? utf8[3..] : utf8;
}

internal sealed class ContractException(string code, string message, string? fieldPath = null) : Exception(message)
{
    public string Code { get; } = code;
    public string? FieldPath { get; } = fieldPath;
}
