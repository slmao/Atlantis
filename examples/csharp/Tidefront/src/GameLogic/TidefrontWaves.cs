using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlantis.Gameplay;

namespace Tidefront.GameLogic;

public enum TidefrontUnitType : byte
{
    FastBoat = 0,
    Gunboat = 1,
}

public sealed record TidefrontSpawnEntry(
    string SpawnId,
    string WaveId,
    string GroupId,
    ulong AtTick,
    TidefrontUnitType UnitType,
    int Lane,
    int MaxHp,
    int Reward,
    ulong MaxDwellTicks);

public sealed class TidefrontWaveSchedule
{
    public const string SchemaId = "tidefront.waves/1";

    public TidefrontWaveSchedule(
        int handlerRegistryVersion,
        int tickRateHz,
        ulong scheduleEndTick,
        ulong tailObservationTicks,
        int maxSpawnsPerTick,
        IReadOnlyList<TidefrontSpawnEntry> spawns,
        string sha256Hex)
    {
        HandlerRegistryVersion = handlerRegistryVersion;
        TickRateHz = tickRateHz;
        ScheduleEndTick = scheduleEndTick;
        TailObservationTicks = tailObservationTicks;
        MaxSpawnsPerTick = maxSpawnsPerTick;
        Spawns = spawns;
        Sha256Hex = sha256Hex;
    }

    public int HandlerRegistryVersion { get; }
    public int TickRateHz { get; }
    public ulong ScheduleEndTick { get; }
    public ulong TailObservationTicks { get; }
    public int MaxSpawnsPerTick { get; }
    public IReadOnlyList<TidefrontSpawnEntry> Spawns { get; }
    public string Sha256Hex { get; }

    public static TidefrontWaveSchedule LoadStrict(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new InvalidDataException($"[TW001] Missing wave schedule file: '{filePath}'.");
        byte[] raw = File.ReadAllBytes(filePath);
        return ParseStrict(raw, filePath);
    }

    // Strict UTF-8 reader rejecting duplicate keys, unknown fields, non-integer ticks, and duplicate IDs.
    public static TidefrontWaveSchedule ParseStrict(ReadOnlySpan<byte> utf8Bytes, string sourceName = "<memory>")
    {
        if (utf8Bytes.IsEmpty) throw new InvalidDataException($"[TW002] Empty wave schedule '{sourceName}'.");
        string sha = ComputeSha256Hex(utf8Bytes);

        var reader = new Utf8JsonReader(utf8Bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException($"[TW002] '{sourceName}' root must be a JSON object.");

        var seenRoot = new HashSet<string>(StringComparer.Ordinal);
        string? schema = null;
        int? handlerVersion = null, tickRate = null, maxPerTick = null;
        ulong? endTick = null, tailTicks = null;
        List<TidefrontSpawnEntry>? spawns = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) break;
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new InvalidDataException($"[TW002] Unexpected token in '{sourceName}'.");
            string prop = reader.GetString()!;
            if (!seenRoot.Add(prop))
                throw new InvalidDataException($"[TW003] Duplicate root key '{prop}' in '{sourceName}'.");
            if (!reader.Read()) throw new InvalidDataException($"[TW002] Truncated value for '{prop}'.");

            switch (prop)
            {
                case "schema": schema = ReadRequiredString(ref reader, prop); break;
                case "handlerRegistryVersion": handlerVersion = ReadIntRange(ref reader, prop, 1, 1000); break;
                case "tickRateHz": tickRate = ReadIntRange(ref reader, prop, 1, 1000); break;
                case "scheduleEndTick": endTick = ReadUInt64Strict(ref reader, prop); break;
                case "tailObservationTicks": tailTicks = ReadUInt64Strict(ref reader, prop); break;
                case "maxSpawnsPerTick": maxPerTick = ReadIntRange(ref reader, prop, 1, 32); break;
                case "spawns": spawns = ReadSpawnsStrict(ref reader, sourceName); break;
                default: throw new InvalidDataException($"[TW004] Unknown root field '{prop}' in '{sourceName}'.");
            }
        }

        if (reader.Read()) throw new InvalidDataException($"[TW002] Trailing tokens after root object in '{sourceName}'.");
        if (!string.Equals(schema, SchemaId, StringComparison.Ordinal))
            throw new InvalidDataException($"[TW005] Expected schema '{SchemaId}', got '{schema}'.");
        if (handlerVersion != TidefrontLevel.HandlerRegistryVersion)
            throw new InvalidDataException($"[TW006] Incompatible handlerRegistryVersion {handlerVersion} (expected {TidefrontLevel.HandlerRegistryVersion}).");
        if (tickRate != TidefrontLevel.TickRateHz)
            throw new InvalidDataException($"[TW007] Unsupported tickRateHz {tickRate} (expected {TidefrontLevel.TickRateHz}).");
        if (endTick is null || endTick.Value == 0 || tailTicks is null || maxPerTick is null || spawns is null || spawns.Count == 0)
            throw new InvalidDataException($"[TW005] Missing required fields or empty spawns in '{sourceName}'.");

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var perTickCount = new Dictionary<ulong, int>();
        foreach (TidefrontSpawnEntry s in spawns)
        {
            if (!seenIds.Add(s.SpawnId))
                throw new InvalidDataException($"[TW008] Duplicate spawnId '{s.SpawnId}'.");
            if (s.AtTick >= endTick.Value)
                throw new InvalidDataException($"[TW009] Spawn '{s.SpawnId}' atTick={s.AtTick} >= scheduleEndTick={endTick.Value}.");
            perTickCount.TryGetValue(s.AtTick, out int c);
            if (++c > maxPerTick.Value)
                throw new InvalidDataException($"[TW010] Tick {s.AtTick} has {c} spawns exceeding maxSpawnsPerTick={maxPerTick.Value}.");
            perTickCount[s.AtTick] = c;
        }

        // Canonical deterministic execution order: ascending (atTick, spawnId).
        spawns.Sort(static (a, b) =>
        {
            int cmp = a.AtTick.CompareTo(b.AtTick);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.SpawnId, b.SpawnId);
        });

        return new TidefrontWaveSchedule(handlerVersion.Value, tickRate.Value, endTick.Value, tailTicks.Value, maxPerTick.Value, spawns, sha);
    }

    private static List<TidefrontSpawnEntry> ReadSpawnsStrict(ref Utf8JsonReader reader, string sourceName)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new InvalidDataException($"[TW002] 'spawns' must be an array in '{sourceName}'.");
        var list = new List<TidefrontSpawnEntry>(32);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray) return list;
            if (reader.TokenType != JsonTokenType.StartObject)
                throw new InvalidDataException($"[TW002] Each spawn entry must be an object in '{sourceName}'.");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? spawnId = null, waveId = null, groupId = null, unitStr = null;
            ulong? atTick = null, dwell = null;
            int? lane = null, maxHp = null, reward = null;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) break;
                string prop = reader.GetString()!;
                if (!seen.Add(prop)) throw new InvalidDataException($"[TW003] Duplicate spawn field '{prop}'.");
                if (!reader.Read()) throw new InvalidDataException($"[TW002] Truncated spawn field '{prop}'.");

                switch (prop)
                {
                    case "spawnId": spawnId = ReadRequiredString(ref reader, prop); break;
                    case "waveId": waveId = ReadRequiredString(ref reader, prop); break;
                    case "groupId": groupId = ReadRequiredString(ref reader, prop); break;
                    case "atTick": atTick = ReadUInt64Strict(ref reader, prop); break;
                    case "unitType": unitStr = ReadRequiredString(ref reader, prop); break;
                    case "lane": lane = ReadIntRange(ref reader, prop, 0, TidefrontLevel.LaneZ.Length - 1); break;
                    case "maxHp": maxHp = ReadIntRange(ref reader, prop, 1, 10000); break;
                    case "reward": reward = ReadIntRange(ref reader, prop, 0, 10000); break;
                    case "maxDwellTicks": dwell = ReadUInt64Strict(ref reader, prop); break;
                    default: throw new InvalidDataException($"[TW004] Unknown spawn field '{prop}'.");
                }
            }

            if (spawnId is null || waveId is null || groupId is null || unitStr is null ||
                atTick is null || lane is null || maxHp is null || reward is null || dwell is null || dwell.Value == 0)
                throw new InvalidDataException($"[TW005] Incomplete spawn entry '{spawnId ?? "<unnamed>"}'.");
            if (waveId is not ("wave_1" or "wave_2" or "wave_3"))
                throw new InvalidDataException($"[TW011] Unsupported waveId '{waveId}' on '{spawnId}'.");
            TidefrontUnitType unitType = unitStr switch
            {
                "fast_boat" => TidefrontUnitType.FastBoat,
                "gunboat" => TidefrontUnitType.Gunboat,
                _ => throw new InvalidDataException($"[TW011] Unsupported unitType '{unitStr}' on '{spawnId}'."),
            };
            list.Add(new TidefrontSpawnEntry(spawnId, waveId, groupId, atTick.Value, unitType, lane.Value, maxHp.Value, reward.Value, dwell.Value));
        }
        throw new InvalidDataException($"[TW002] Unterminated spawns array in '{sourceName}'.");
    }

    internal static string ReadRequiredString(ref Utf8JsonReader reader, string field)
    {
        if (reader.TokenType != JsonTokenType.String) throw new InvalidDataException($"[TW002] '{field}' must be a string.");
        string val = reader.GetString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(val)) throw new InvalidDataException($"[TW005] '{field}' must be non-empty.");
        return val;
    }

    internal static int ReadIntRange(ref Utf8JsonReader reader, string field, int min, int max)
    {
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out int v))
            throw new InvalidDataException($"[TW007] '{field}' must be an integer.");
        if (v < min || v > max) throw new InvalidDataException($"[TW009] '{field}'={v} outside [{min}, {max}].");
        return v;
    }

    internal static ulong ReadUInt64Strict(ref Utf8JsonReader reader, string field)
    {
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetUInt64(out ulong v))
            throw new InvalidDataException($"[TW007] '{field}' must be a non-negative integer.");
        return v;
    }

    public static string ComputeSha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string ComputeFileSha256Hex(string path) =>
        ComputeSha256Hex(File.ReadAllBytes(path));
}

public sealed record ProtectedEntityRule(
    EntityGuid EntityGuid,
    string Label,
    IReadOnlyList<string> Locks,
    Vector3 ExpectedWorldPosition);

public sealed record WritableEntityRule(
    EntityGuid EntityGuid,
    string Label,
    IReadOnlyList<string> AllowedFields);

public sealed record EditableWindowRule(
    string WaveId,
    ulong StartTick,
    ulong EndTick,
    IReadOnlyList<string> AllowedSpawnFields);

public sealed class TidefrontProtectionPolicy
{
    public const string SchemaId = "tidefront.protection/1";

    public TidefrontProtectionPolicy(
        int policyVersion,
        AssetGuid sceneGuid,
        IReadOnlyList<ProtectedEntityRule> protectedEntities,
        IReadOnlyList<WritableEntityRule> writableEntities,
        IReadOnlyList<string> protectedWaveIds,
        EditableWindowRule editableWindow,
        string sha256Hex)
    {
        PolicyVersion = policyVersion;
        SceneGuid = sceneGuid;
        ProtectedEntities = protectedEntities;
        WritableEntities = writableEntities;
        ProtectedWaveIds = protectedWaveIds;
        EditableWindow = editableWindow;
        Sha256Hex = sha256Hex;
    }

    public int PolicyVersion { get; }
    public AssetGuid SceneGuid { get; }
    public IReadOnlyList<ProtectedEntityRule> ProtectedEntities { get; }
    public IReadOnlyList<WritableEntityRule> WritableEntities { get; }
    public IReadOnlyList<string> ProtectedWaveIds { get; }
    public EditableWindowRule EditableWindow { get; }
    public string Sha256Hex { get; }

    public static TidefrontProtectionPolicy LoadStrict(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new InvalidDataException($"[TP001] Missing protection policy file: '{filePath}'.");
        byte[] raw = File.ReadAllBytes(filePath);
        return ParseStrict(raw, filePath);
    }

    public static TidefrontProtectionPolicy ParseStrict(ReadOnlySpan<byte> utf8Bytes, string sourceName = "<memory>")
    {
        if (utf8Bytes.IsEmpty) throw new InvalidDataException($"[TP002] Empty protection file '{sourceName}'.");
        string sha = TidefrontWaveSchedule.ComputeSha256Hex(utf8Bytes);
        using JsonDocument doc = JsonDocument.Parse(utf8Bytes.ToArray(), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"[TP002] Protection root must be an object.");
        if (!root.TryGetProperty("schema", out JsonElement sEl) || sEl.GetString() != SchemaId)
            throw new InvalidDataException($"[TP003] Expected protection schema '{SchemaId}'.");

        int version = root.GetProperty("policyVersion").GetInt32();
        if (version < 1) throw new InvalidDataException($"[TP004] Invalid policyVersion {version}.");
        AssetGuid sceneGuid = AssetGuid.Parse(root.GetProperty("sceneGuid").GetString()!);

        var prot = new List<ProtectedEntityRule>();
        foreach (JsonElement el in root.GetProperty("protectedEntities").EnumerateArray())
        {
            EntityGuid g = EntityGuid.Parse(el.GetProperty("entityGuid").GetString()!);
            string label = el.GetProperty("label").GetString()!;
            var locks = ReadStringArray(el.GetProperty("locks"));
            JsonElement posEl = el.GetProperty("expectedWorldPosition");
            var pos = new Vector3(posEl[0].GetSingle(), posEl[1].GetSingle(), posEl[2].GetSingle());
            prot.Add(new ProtectedEntityRule(g, label, locks, pos));
        }

        var writable = new List<WritableEntityRule>();
        foreach (JsonElement el in root.GetProperty("writableEntities").EnumerateArray())
        {
            EntityGuid g = EntityGuid.Parse(el.GetProperty("entityGuid").GetString()!);
            string label = el.GetProperty("label").GetString()!;
            var fields = ReadStringArray(el.GetProperty("allowedFields"));
            writable.Add(new WritableEntityRule(g, label, fields));
        }

        var protWaves = ReadStringArray(root.GetProperty("protectedWaveIds"));
        JsonElement winEl = root.GetProperty("editableWindow");
        var window = new EditableWindowRule(
            winEl.GetProperty("waveId").GetString()!,
            winEl.GetProperty("startTick").GetUInt64(),
            winEl.GetProperty("endTick").GetUInt64(),
            ReadStringArray(winEl.GetProperty("allowedSpawnFields")));

        if (prot.Count == 0 || window.StartTick >= window.EndTick)
            throw new InvalidDataException("[TP005] Protection policy must list protected entities and valid editable window.");
        return new TidefrontProtectionPolicy(version, sceneGuid, prot, writable, protWaves, window, sha);
    }

    private static List<string> ReadStringArray(JsonElement arr)
    {
        var list = new List<string>();
        foreach (JsonElement item in arr.EnumerateArray()) list.Add(item.GetString()!);
        return list;
    }
}

public sealed record TidefrontProvenanceRecord(
    string Schema,
    string Mode,
    int HandlerRegistryVersion,
    int ProtectionPolicyVersion,
    string AssemblySha256,
    string WaveSha256,
    string ProtectionSha256,
    string SceneSha256,
    string ComponentsSha256)
{
    public const string SchemaId = "tidefront.provenance/1";

    public string ToCanonicalJson()
    {
        var sb = new StringBuilder(256);
        sb.Append("{\"schema\":\"").Append(Schema)
          .Append("\",\"mode\":\"").Append(Mode)
          .Append("\",\"handlerRegistryVersion\":").Append(HandlerRegistryVersion.ToString(CultureInfo.InvariantCulture))
          .Append(",\"protectionPolicyVersion\":").Append(ProtectionPolicyVersion.ToString(CultureInfo.InvariantCulture))
          .Append(",\"assemblySha256\":\"").Append(AssemblySha256)
          .Append("\",\"waveSha256\":\"").Append(WaveSha256)
          .Append("\",\"protectionSha256\":\"").Append(ProtectionSha256)
          .Append("\",\"sceneSha256\":\"").Append(SceneSha256)
          .Append("\",\"componentsSha256\":\"").Append(ComponentsSha256)
          .Append("\"}");
        return sb.ToString();
    }

    public static TidefrontProvenanceRecord Parse(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement r = doc.RootElement;
        return new TidefrontProvenanceRecord(
            r.GetProperty("schema").GetString()!,
            r.GetProperty("mode").GetString()!,
            r.GetProperty("handlerRegistryVersion").GetInt32(),
            r.GetProperty("protectionPolicyVersion").GetInt32(),
            r.GetProperty("assemblySha256").GetString()!,
            r.GetProperty("waveSha256").GetString()!,
            r.GetProperty("protectionSha256").GetString()!,
            r.GetProperty("sceneSha256").GetString()!,
            r.GetProperty("componentsSha256").GetString()!);
    }
}
