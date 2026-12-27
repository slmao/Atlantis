using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Gameplay;

namespace Atlantis.Experiment.Authoring;

public sealed record ProtectionEntityPolicy(string EntityGuid, string Label, IReadOnlyList<string> Locks, float[] ExpectedWorldPosition);

public sealed record WritableEntityPolicy(string EntityGuid, string Label, IReadOnlyList<string> AllowedFields);

public sealed record EditableWindowPolicy(string WaveId, ulong StartTick, ulong EndTick, IReadOnlyList<string> AllowedSpawnFields);

public sealed record ProtectionDocument(
    int PolicyVersion,
    string SceneGuid,
    IReadOnlyList<ProtectionEntityPolicy> ProtectedEntities,
    IReadOnlyList<WritableEntityPolicy> WritableEntities,
    IReadOnlyList<string> ProtectedWaveIds,
    EditableWindowPolicy EditableWindow,
    string Sha256Hex);

public sealed record WaveSpawnItem(
    string SpawnId,
    string WaveId,
    string GroupId,
    ulong AtTick,
    string UnitType,
    int Lane,
    int MaxHp,
    int Reward,
    ulong MaxDwellTicks);

public sealed record WaveDocument(
    int HandlerRegistryVersion,
    int TickRateHz,
    ulong ScheduleEndTick,
    ulong TailObservationTicks,
    int MaxSpawnsPerTick,
    IReadOnlyList<WaveSpawnItem> Spawns,
    string Sha256Hex);

// Authoritative pure-data wave/protection codec and restricted wave patch applier shared by CLI and MCP.
public static class WavePatchValidator
{
    public const string WavesSchema = "tidefront.waves/1";
    public const string ProtectionSchema = "tidefront.protection/1";

    public static ProtectionDocument LoadProtection(string path)
    {
        byte[] raw = WorkspaceIO.ReadBytesShared(path);
        string sha = WorkspaceIO.Sha256Hex(raw);
        using JsonDocument doc = JsonDocument.Parse(raw, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        JsonElement r = doc.RootElement;
        if (r.GetProperty("schema").GetString() != ProtectionSchema)
            throw new InvalidDataException($"[EX_PROT_SCHEMA] Expected '{ProtectionSchema}'.");

        var prot = new List<ProtectionEntityPolicy>();
        foreach (JsonElement e in r.GetProperty("protectedEntities").EnumerateArray())
        {
            JsonElement p = e.GetProperty("expectedWorldPosition");
            prot.Add(new ProtectionEntityPolicy(
                EntityGuid.Parse(e.GetProperty("entityGuid").GetString()!).ToString().ToLowerInvariant(),
                e.GetProperty("label").GetString()!,
                ReadStrings(e.GetProperty("locks")),
                new[] { p[0].GetSingle(), p[1].GetSingle(), p[2].GetSingle() }));
        }
        var writable = new List<WritableEntityPolicy>();
        foreach (JsonElement e in r.GetProperty("writableEntities").EnumerateArray())
        {
            writable.Add(new WritableEntityPolicy(
                EntityGuid.Parse(e.GetProperty("entityGuid").GetString()!).ToString().ToLowerInvariant(),
                e.GetProperty("label").GetString()!,
                ReadStrings(e.GetProperty("allowedFields"))));
        }
        JsonElement w = r.GetProperty("editableWindow");
        return new ProtectionDocument(
            r.GetProperty("policyVersion").GetInt32(),
            AssetGuid.Parse(r.GetProperty("sceneGuid").GetString()!).ToString().ToLowerInvariant(),
            prot,
            writable,
            ReadStrings(r.GetProperty("protectedWaveIds")),
            new EditableWindowPolicy(
                w.GetProperty("waveId").GetString()!,
                w.GetProperty("startTick").GetUInt64(),
                w.GetProperty("endTick").GetUInt64(),
                ReadStrings(w.GetProperty("allowedSpawnFields"))),
            sha);
    }

    public static WaveDocument LoadWaves(string path) => ParseWaves(WorkspaceIO.ReadBytesShared(path));

    // Strict UTF-8 wave parser rejecting duplicate keys, unknown fields, and non-integer ticks.
    public static WaveDocument ParseWaves(ReadOnlySpan<byte> utf8)
    {
        string sha = WorkspaceIO.Sha256Hex(utf8);
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("[TW002] Root must be object.");

        var seenRoot = new HashSet<string>(StringComparer.Ordinal);
        string? schema = null;
        int handlerVer = 0, hz = 0, maxPerTick = 0;
        ulong endTick = 0, tailTicks = 0;
        var spawns = new List<WaveSpawnItem>();

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string prop = reader.GetString()!;
            if (!seenRoot.Add(prop)) throw new InvalidDataException($"[TW003] Duplicate key '{prop}'.");
            reader.Read();
            switch (prop)
            {
                case "schema": schema = reader.GetString(); break;
                case "handlerRegistryVersion": handlerVer = reader.GetInt32(); break;
                case "tickRateHz": hz = reader.GetInt32(); break;
                case "scheduleEndTick": endTick = reader.GetUInt64(); break;
                case "tailObservationTicks": tailTicks = reader.GetUInt64(); break;
                case "maxSpawnsPerTick": maxPerTick = reader.GetInt32(); break;
                case "spawns":
                    if (reader.TokenType != JsonTokenType.StartArray) throw new InvalidDataException("[TW002] spawns must be array.");
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("[TW002] spawn must be object.");
                        var seen = new HashSet<string>(StringComparer.Ordinal);
                        string id = "", wid = "", gid = "", unit = "";
                        ulong at = 0, dwell = 0;
                        int lane = 0, hp = 0, reward = 0;
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                        {
                            string sp = reader.GetString()!;
                            if (!seen.Add(sp)) throw new InvalidDataException($"[TW003] Duplicate spawn key '{sp}'.");
                            reader.Read();
                            switch (sp)
                            {
                                case "spawnId": id = reader.GetString()!; break;
                                case "waveId": wid = reader.GetString()!; break;
                                case "groupId": gid = reader.GetString()!; break;
                                case "atTick": at = reader.GetUInt64(); break;
                                case "unitType": unit = reader.GetString()!; break;
                                case "lane": lane = reader.GetInt32(); break;
                                case "maxHp": hp = reader.GetInt32(); break;
                                case "reward": reward = reader.GetInt32(); break;
                                case "maxDwellTicks": dwell = reader.GetUInt64(); break;
                                default: throw new InvalidDataException($"[TW004] Unknown spawn field '{sp}'.");
                            }
                        }
                        spawns.Add(new WaveSpawnItem(id, wid, gid, at, unit, lane, hp, reward, dwell));
                    }
                    break;
                default: throw new InvalidDataException($"[TW004] Unknown root field '{prop}'.");
            }
        }
        if (schema != WavesSchema) throw new InvalidDataException($"[TW005] Expected schema '{WavesSchema}'.");
        return new WaveDocument(handlerVer, hz, endTick, tailTicks, maxPerTick, spawns, sha);
    }

    public static WorkspaceResult<(string CanonicalJson, List<string> TouchedTargets, string Summary)> ApplyWavePatch(
        WaveDocument current,
        ProtectionDocument prot,
        WavePatchRequest request,
        bool allowProtectedForHuman = false)
    {
        if (request.Moves is null || request.Moves.Count == 0)
            return WorkspaceResult<(string, List<string>, string)>.Fail("NO_EFFECTIVE_CHANGE", "Wave patch contains zero moves.", "moves");
        if (!allowProtectedForHuman && !string.Equals(request.WaveId, prot.EditableWindow.WaveId, StringComparison.Ordinal))
            return WorkspaceResult<(string, List<string>, string)>.Fail("EX_WAVE_PROTECTED",
                $"Wave '{request.WaveId}' is protected; editable wave is '{prot.EditableWindow.WaveId}'.", "waveId");

        var byId = current.Spawns.ToDictionary(static s => s.SpawnId, StringComparer.Ordinal);
        var updated = new Dictionary<string, WaveSpawnItem>(byId, StringComparer.Ordinal);
        var seenInPatch = new HashSet<string>(StringComparer.Ordinal);
        var touched = new List<string>();
        bool anyChange = false;

        for (int i = 0; i < request.Moves.Count; ++i)
        {
            WavePatchMove m = request.Moves[i];
            string path = $"moves[{i}]";
            if (string.IsNullOrWhiteSpace(m.SpawnId) || !byId.TryGetValue(m.SpawnId, out WaveSpawnItem? orig))
                return WorkspaceResult<(string, List<string>, string)>.Fail("EX_UNKNOWN_SPAWN",
                    $"Unknown spawnId '{m.SpawnId}'.", $"{path}.spawnId");
            if (!seenInPatch.Add(m.SpawnId))
                return WorkspaceResult<(string, List<string>, string)>.Fail("EX_DUPLICATE_MOVE",
                    $"Duplicate spawnId '{m.SpawnId}' in wave patch.", $"{path}.spawnId");

            bool inWindow = orig.WaveId == prot.EditableWindow.WaveId &&
                            orig.AtTick >= prot.EditableWindow.StartTick && orig.AtTick < prot.EditableWindow.EndTick;
            if (!allowProtectedForHuman && !inWindow)
                return WorkspaceResult<(string, List<string>, string)>.Fail("EX_SPAWN_PROTECTED",
                    $"Spawn '{m.SpawnId}' ({orig.WaveId}@{orig.AtTick}) is outside editable window [{prot.EditableWindow.StartTick}, {prot.EditableWindow.EndTick}).",
                    $"{path}.spawnId", orig.AtTick, m.SpawnId);

            if (!allowProtectedForHuman && (m.AtTick < prot.EditableWindow.StartTick || m.AtTick >= prot.EditableWindow.EndTick))
                return WorkspaceResult<(string, List<string>, string)>.Fail("EX_TICK_OUT_OF_WINDOW",
                    $"Target tick {m.AtTick} for '{m.SpawnId}' outside allowed [{prot.EditableWindow.StartTick}, {prot.EditableWindow.EndTick}).",
                    $"{path}.atTick", m.AtTick, m.SpawnId);
            if (m.AtTick >= current.ScheduleEndTick)
                return WorkspaceResult<(string, List<string>, string)>.Fail("EX_TICK_OUT_OF_BOUNDS",
                    $"Target tick {m.AtTick} >= scheduleEndTick {current.ScheduleEndTick}.", $"{path}.atTick", m.AtTick, m.SpawnId);

            string nextGroup = string.IsNullOrWhiteSpace(m.GroupId) ? orig.GroupId : m.GroupId;
            if (nextGroup != orig.GroupId || m.AtTick != orig.AtTick)
            {
                anyChange = true;
                touched.Add($"wave:{m.SpawnId}");
                updated[m.SpawnId] = orig with { AtTick = m.AtTick, GroupId = nextGroup };
            }
        }

        if (!anyChange)
            return WorkspaceResult<(string, List<string>, string)>.Fail("NO_EFFECTIVE_CHANGE",
                "Wave patch produces zero effective changes.", "moves");

        // Validate per-tick batch limit across the entire materialized schedule.
        var perTick = new Dictionary<ulong, int>();
        foreach (WaveSpawnItem s in updated.Values)
        {
            perTick.TryGetValue(s.AtTick, out int c);
            if (++c > current.MaxSpawnsPerTick)
                return WorkspaceResult<(string, List<string>, string)>.Fail("EX_MAX_SPAWNS_PER_TICK",
                    $"Tick {s.AtTick} would have {c} spawns > maxSpawnsPerTick={current.MaxSpawnsPerTick}.", "moves", s.AtTick, s.SpawnId);
            perTick[s.AtTick] = c;
        }

        List<WaveSpawnItem> sorted = updated.Values.OrderBy(static s => s.AtTick).ThenBy(static s => s.SpawnId, StringComparer.Ordinal).ToList();
        string json = SerializeWavesCanonical(current with { Spawns = sorted });
        return WorkspaceResult<(string, List<string>, string)>.Success((json, touched, $"wave({touched.Count} spawn moves)"));
    }

    public static string SerializeWavesCanonical(WaveDocument doc)
    {
        var sb = new StringBuilder(doc.Spawns.Count * 120 + 160);
        sb.Append("{\n")
          .Append("  \"schema\": \"").Append(WavesSchema).Append("\",\n")
          .Append("  \"handlerRegistryVersion\": ").Append(doc.HandlerRegistryVersion.ToString(CultureInfo.InvariantCulture)).Append(",\n")
          .Append("  \"tickRateHz\": ").Append(doc.TickRateHz.ToString(CultureInfo.InvariantCulture)).Append(",\n")
          .Append("  \"scheduleEndTick\": ").Append(doc.ScheduleEndTick.ToString(CultureInfo.InvariantCulture)).Append(",\n")
          .Append("  \"tailObservationTicks\": ").Append(doc.TailObservationTicks.ToString(CultureInfo.InvariantCulture)).Append(",\n")
          .Append("  \"maxSpawnsPerTick\": ").Append(doc.MaxSpawnsPerTick.ToString(CultureInfo.InvariantCulture)).Append(",\n")
          .Append("  \"spawns\": [\n");
        for (int i = 0; i < doc.Spawns.Count; ++i)
        {
            WaveSpawnItem s = doc.Spawns[i];
            sb.Append("    { \"spawnId\": \"").Append(s.SpawnId)
              .Append("\", \"waveId\": \"").Append(s.WaveId)
              .Append("\", \"groupId\": \"").Append(s.GroupId)
              .Append("\", \"atTick\": ").Append(s.AtTick.ToString(CultureInfo.InvariantCulture))
              .Append(", \"unitType\": \"").Append(s.UnitType)
              .Append("\", \"lane\": ").Append(s.Lane.ToString(CultureInfo.InvariantCulture))
              .Append(", \"maxHp\": ").Append(s.MaxHp.ToString(CultureInfo.InvariantCulture))
              .Append(", \"reward\": ").Append(s.Reward.ToString(CultureInfo.InvariantCulture))
              .Append(", \"maxDwellTicks\": ").Append(s.MaxDwellTicks.ToString(CultureInfo.InvariantCulture))
              .Append(" }").Append(i + 1 < doc.Spawns.Count ? ",\n" : "\n");
        }
        sb.Append("  ]\n}\n");
        return sb.ToString();
    }

    public static string SerializeProtectionCanonical(ProtectionDocument p)
    {
        var sb = new StringBuilder(512);
        sb.Append("{\n")
          .Append("  \"schema\": \"").Append(ProtectionSchema).Append("\",\n")
          .Append("  \"policyVersion\": ").Append(p.PolicyVersion.ToString(CultureInfo.InvariantCulture)).Append(",\n")
          .Append("  \"sceneGuid\": \"").Append(p.SceneGuid).Append("\",\n")
          .Append("  \"protectedEntities\": [\n");
        for (int i = 0; i < p.ProtectedEntities.Count; ++i)
        {
            ProtectionEntityPolicy e = p.ProtectedEntities[i];
            sb.Append("    {\n")
              .Append("      \"entityGuid\": \"").Append(e.EntityGuid).Append("\",\n")
              .Append("      \"label\": \"").Append(e.Label).Append("\",\n")
              .Append("      \"locks\": [").Append(string.Join(", ", e.Locks.Select(static l => $"\"{l}\""))).Append("],\n")
              .Append("      \"expectedWorldPosition\": [")
              .Append(FmtJsonFloat(e.ExpectedWorldPosition[0])).Append(", ")
              .Append(FmtJsonFloat(e.ExpectedWorldPosition[1])).Append(", ")
              .Append(FmtJsonFloat(e.ExpectedWorldPosition[2])).Append("]\n")
              .Append("    }").Append(i + 1 < p.ProtectedEntities.Count ? ",\n" : "\n");
        }
        sb.Append("  ],\n  \"writableEntities\": [\n");
        for (int i = 0; i < p.WritableEntities.Count; ++i)
        {
            WritableEntityPolicy w = p.WritableEntities[i];
            sb.Append("    {\n")
              .Append("      \"entityGuid\": \"").Append(w.EntityGuid).Append("\",\n")
              .Append("      \"label\": \"").Append(w.Label).Append("\",\n")
              .Append("      \"allowedFields\": [").Append(string.Join(", ", w.AllowedFields.Select(static f => $"\"{f}\""))).Append("]\n")
              .Append("    }").Append(i + 1 < p.WritableEntities.Count ? ",\n" : "\n");
        }
        sb.Append("  ],\n  \"protectedWaveIds\": [").Append(string.Join(", ", p.ProtectedWaveIds.Select(static x => $"\"{x}\""))).Append("],\n")
          .Append("  \"editableWindow\": {\n")
          .Append("    \"waveId\": \"").Append(p.EditableWindow.WaveId).Append("\",\n")
          .Append("    \"startTick\": ").Append(p.EditableWindow.StartTick.ToString(CultureInfo.InvariantCulture)).Append(",\n")
          .Append("    \"endTick\": ").Append(p.EditableWindow.EndTick.ToString(CultureInfo.InvariantCulture)).Append(",\n")
          .Append("    \"allowedSpawnFields\": [").Append(string.Join(", ", p.EditableWindow.AllowedSpawnFields.Select(static f => $"\"{f}\""))).Append("]\n")
          .Append("  }\n}\n");
        return sb.ToString();
    }

    private static string FmtJsonFloat(float f)
    {
        if (f == 0f) f = 0f;
        string s = f.ToString("G9", CultureInfo.InvariantCulture);
        return s.Contains('.') || s.Contains('E') || s.Contains('e') ? s : s + ".0";
    }

    private static List<string> ReadStrings(JsonElement arr)
    {
        var list = new List<string>();
        foreach (JsonElement item in arr.EnumerateArray()) list.Add(item.GetString()!);
        return list;
    }
}
