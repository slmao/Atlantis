using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Atlantis.Gameplay;
using Atlantis.Rules.Core;

namespace Atlantis.Experiment.Authoring;

// Declarative playtest assertion spec and persisted triage report schemas (Spec 0353 / ADR 0387).
public sealed record PlaytestEntityBoundsRule(
    string EntityGuid,
    float[]? MinPosition = null,
    float[]? MaxPosition = null);

public sealed record PlaytestSpec(
    string Schema,
    int? MinPulses = null,
    int? MaxPulses = null,
    int? MinPeakConcurrent = null,
    int? MaxPeakConcurrent = null,
    ulong? MinInteriorBreatherTicks = null,
    int? MaxItemsPerTick = null,
    float? MinDistanceFromLocked = null,
    IReadOnlyList<PlaytestEntityBoundsRule>? EntityBounds = null,
    bool RequireEffectiveDeltaFromBase = false)
{
    public const string SchemaId = "atlantis.playtest_spec/1";

    public static PlaytestSpec CreateDefault(ProtectionDocument prot, WaveDocument waves) => new(
        SchemaId,
        MinPulses: 2,
        MaxPulses: 6,
        MinPeakConcurrent: 2,
        MaxPeakConcurrent: Math.Max(4, waves.MaxSpawnsPerTick),
        MinInteriorBreatherTicks: 40UL,
        MaxItemsPerTick: waves.MaxSpawnsPerTick,
        MinDistanceFromLocked: 1.5f,
        EntityBounds: Array.Empty<PlaytestEntityBoundsRule>(),
        RequireEffectiveDeltaFromBase: false);
}

public sealed record PlaytestAnomaly(
    string AnomalyId,
    string Category,
    string Severity,
    string Code,
    ulong? AtTick,
    string? EntityGuid,
    IReadOnlyList<string> ItemIds,
    string Message,
    string SuggestedAction);

public sealed record PlaytestRuntimeTraceSummary(
    string SourcePath,
    string ApplicationName,
    ulong FixedTicks,
    int TotalAssertions,
    int FailedAssertions,
    int ExitCode);

public sealed record PlaytestSuggestedRepair(
    IReadOnlyList<WavePatchMove> WaveMoves,
    IReadOnlyList<SceneEntityEdit> SceneEdits,
    string Summary);

public sealed record PlaytestTriageReport(
    string Schema,
    string TargetKind,
    int BaseVersion,
    string? CandidateId,
    string ContentDigest,
    string Verdict,
    string TriageStatus,
    int Score,
    RuleScheduleAnalysis ScheduleAnalysis,
    IReadOnlyList<PlaytestAnomaly> Anomalies,
    PlaytestRuntimeTraceSummary? RuntimeTraceSummary,
    PlaytestSuggestedRepair? SuggestedRepair)
{
    public const string SchemaId = "atlantis.playtest_triage/1";
}

// Strict parser for atlantis.playtest_spec/1 rejecting unknown fields, invalid GUIDs, and non-finite numbers.
public static class PlaytestSpecCodec
{
    public static WorkspaceResult<PlaytestSpec> LoadFile(string path)
    {
        if (!File.Exists(path))
            return WorkspaceResult<PlaytestSpec>.Fail("EX_PLAYTEST_SPEC_NOT_FOUND", $"Playtest spec not found: '{path}'.");
        try
        {
            using JsonDocument doc = JsonDocument.Parse(
                WorkspaceIO.ReadTextShared(path),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            return Parse(doc.RootElement);
        }
        catch (JsonException ex)
        {
            return WorkspaceResult<PlaytestSpec>.Fail("EX_INVALID_PLAYTEST_SPEC", $"Invalid playtest spec JSON: {ex.Message}");
        }
    }

    public static WorkspaceResult<PlaytestSpec> Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return WorkspaceResult<PlaytestSpec>.Fail("EX_INVALID_PLAYTEST_SPEC", "Playtest spec must be a JSON object.");

        string schema = PlaytestSpec.SchemaId;
        int? minPulses = null, maxPulses = null, minPeak = null, maxPeak = null, maxPerTick = null;
        ulong? minBreather = null;
        float? minDistLocked = null;
        bool requireDelta = false;
        var bounds = new List<PlaytestEntityBoundsRule>();

        foreach (JsonProperty p in root.EnumerateObject())
        {
            switch (p.Name)
            {
                case "schema":
                    if (p.Value.ValueKind != JsonValueKind.String || p.Value.GetString() != PlaytestSpec.SchemaId)
                        return WorkspaceResult<PlaytestSpec>.Fail("EX_INVALID_PLAYTEST_SPEC", $"Expected schema '{PlaytestSpec.SchemaId}'.", "schema");
                    schema = p.Value.GetString()!;
                    break;
                case "minPulses":
                    if (!TryOptInt(p.Value, out minPulses)) return FailField("minPulses", "integer");
                    break;
                case "maxPulses":
                    if (!TryOptInt(p.Value, out maxPulses)) return FailField("maxPulses", "integer");
                    break;
                case "minPeakConcurrent":
                    if (!TryOptInt(p.Value, out minPeak)) return FailField("minPeakConcurrent", "integer");
                    break;
                case "maxPeakConcurrent":
                    if (!TryOptInt(p.Value, out maxPeak)) return FailField("maxPeakConcurrent", "integer");
                    break;
                case "minInteriorBreatherTicks":
                    if (!TryOptUlong(p.Value, out minBreather)) return FailField("minInteriorBreatherTicks", "non-negative integer");
                    break;
                case "maxItemsPerTick":
                    if (!TryOptInt(p.Value, out maxPerTick)) return FailField("maxItemsPerTick", "integer");
                    break;
                case "minDistanceFromLocked":
                    if (!TryOptFloat(p.Value, out minDistLocked) || (minDistLocked.HasValue && minDistLocked.Value < 0f))
                        return FailField("minDistanceFromLocked", "non-negative finite number");
                    break;
                case "requireEffectiveDeltaFromBase":
                    if (p.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return FailField("requireEffectiveDeltaFromBase", "boolean");
                    requireDelta = p.Value.GetBoolean();
                    break;
                case "entityBounds":
                    if (p.Value.ValueKind == JsonValueKind.Null) break;
                    if (p.Value.ValueKind != JsonValueKind.Array)
                        return FailField("entityBounds", "array");
                    int idx = 0;
                    foreach (JsonElement item in p.Value.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object)
                            return FailField($"entityBounds[{idx}]", "object");
                        string? guid = null;
                        float[]? minPos = null, maxPos = null;
                        foreach (JsonProperty bp in item.EnumerateObject())
                        {
                            switch (bp.Name)
                            {
                                case "entityGuid":
                                    if (bp.Value.ValueKind != JsonValueKind.String || !EntityGuid.TryParse(bp.Value.GetString()!, out EntityGuid parsedG))
                                        return FailField($"entityBounds[{idx}].entityGuid", "valid GUID");
                                    guid = parsedG.ToString().ToLowerInvariant();
                                    break;
                                case "minPosition":
                                    if (!TryVec3(bp.Value, out minPos)) return FailField($"entityBounds[{idx}].minPosition", "finite 3-float array");
                                    break;
                                case "maxPosition":
                                    if (!TryVec3(bp.Value, out maxPos)) return FailField($"entityBounds[{idx}].maxPosition", "finite 3-float array");
                                    break;
                                default:
                                    return WorkspaceResult<PlaytestSpec>.Fail("EX_UNKNOWN_PATCH_FIELD", $"Unknown entityBounds field '{bp.Name}'.", $"entityBounds[{idx}].{bp.Name}");
                            }
                        }
                        if (string.IsNullOrWhiteSpace(guid))
                            return FailField($"entityBounds[{idx}].entityGuid", "required GUID");
                        bounds.Add(new PlaytestEntityBoundsRule(guid, minPos, maxPos));
                        idx++;
                    }
                    break;
                default:
                    return WorkspaceResult<PlaytestSpec>.Fail("EX_UNKNOWN_PATCH_FIELD", $"Unknown playtest spec field '{p.Name}'.", p.Name);
            }
        }

        if (minPulses.HasValue && maxPulses.HasValue && minPulses.Value > maxPulses.Value)
            return WorkspaceResult<PlaytestSpec>.Fail("EX_INVALID_PLAYTEST_SPEC", "minPulses cannot exceed maxPulses.", "minPulses");
        if (minPeak.HasValue && maxPeak.HasValue && minPeak.Value > maxPeak.Value)
            return WorkspaceResult<PlaytestSpec>.Fail("EX_INVALID_PLAYTEST_SPEC", "minPeakConcurrent cannot exceed maxPeakConcurrent.", "minPeakConcurrent");

        return WorkspaceResult<PlaytestSpec>.Success(new PlaytestSpec(
            schema, minPulses, maxPulses, minPeak, maxPeak, minBreather, maxPerTick, minDistLocked, bounds, requireDelta));
    }

    private static WorkspaceResult<PlaytestSpec> FailField(string field, string expected) =>
        WorkspaceResult<PlaytestSpec>.Fail("EX_INVALID_PLAYTEST_SPEC", $"Field '{field}' must be {expected}.", field);

    private static bool TryOptInt(JsonElement el, out int? val)
    {
        val = null;
        if (el.ValueKind == JsonValueKind.Null) return true;
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out int v) || v < 0) return false;
        val = v;
        return true;
    }

    private static bool TryOptUlong(JsonElement el, out ulong? val)
    {
        val = null;
        if (el.ValueKind == JsonValueKind.Null) return true;
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetUInt64(out ulong v)) return false;
        val = v;
        return true;
    }

    private static bool TryOptFloat(JsonElement el, out float? val)
    {
        val = null;
        if (el.ValueKind == JsonValueKind.Null) return true;
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetSingle(out float v) || !float.IsFinite(v)) return false;
        val = v;
        return true;
    }

    private static bool TryVec3(JsonElement el, out float[]? vec)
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
