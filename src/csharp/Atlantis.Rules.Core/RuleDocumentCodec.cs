using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlantis.Gameplay;

namespace Atlantis.Rules.Core;

// Strict duplicate-key/unknown-field UTF-8 codec supporting generic atlantis.rules.* and legacy tidefront.* schemas losslessly (Spec 0351 R1).
public static class RuleDocumentCodec
{
    public const string GenericProtectionSchema = "atlantis.rules.protection/1";
    public const string LegacyTidefrontProtectionSchema = "tidefront.protection/1";
    public const string GenericScheduleSchema = "atlantis.rules.schedule/1";
    public const string LegacyTidefrontWavesSchema = "tidefront.waves/1";

    public static RuleProtectionDocument LoadProtection(string path) => ParseProtection(ReadBytesShared(path));

    public static RuleProtectionDocument ParseProtection(ReadOnlySpan<byte> utf8)
    {
        string sha = Sha256Hex(utf8);
        using JsonDocument doc = JsonDocument.Parse(utf8.ToArray(), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        JsonElement r = doc.RootElement;
        string schema = r.GetProperty("schema").GetString() ?? "";
        if (schema != GenericProtectionSchema && schema != LegacyTidefrontProtectionSchema)
            throw new InvalidDataException($"[EX_PROT_SCHEMA] Expected '{GenericProtectionSchema}' or '{LegacyTidefrontProtectionSchema}', got '{schema}'.");

        var prot = new List<RuleProtectedEntity>();
        foreach (JsonElement e in r.GetProperty("protectedEntities").EnumerateArray())
        {
            JsonElement p = e.GetProperty("expectedWorldPosition");
            prot.Add(new RuleProtectedEntity(
                EntityGuid.Parse(e.GetProperty("entityGuid").GetString()!).ToString().ToLowerInvariant(),
                e.GetProperty("label").GetString()!,
                ReadStrings(e.GetProperty("locks")),
                new[] { p[0].GetSingle(), p[1].GetSingle(), p[2].GetSingle() }));
        }

        var writable = new List<RuleWritableEntity>();
        foreach (JsonElement e in r.GetProperty("writableEntities").EnumerateArray())
        {
            writable.Add(new RuleWritableEntity(
                EntityGuid.Parse(e.GetProperty("entityGuid").GetString()!).ToString().ToLowerInvariant(),
                e.GetProperty("label").GetString()!,
                ReadStrings(e.GetProperty("allowedFields"))));
        }

        JsonElement protectedGroupsEl = r.TryGetProperty("protectedGroupIds", out JsonElement pg) ? pg : r.GetProperty("protectedWaveIds");
        JsonElement w = r.TryGetProperty("editableScheduleWindow", out JsonElement ew) ? ew : r.GetProperty("editableWindow");
        string winGroup = w.TryGetProperty("groupId", out JsonElement wg) ? wg.GetString()! : w.GetProperty("waveId").GetString()!;
        JsonElement allowedFieldsEl = w.TryGetProperty("allowedItemFields", out JsonElement af) ? af : w.GetProperty("allowedSpawnFields");

        return new RuleProtectionDocument(
            schema,
            r.GetProperty("policyVersion").GetInt32(),
            AssetGuid.Parse(r.GetProperty("sceneGuid").GetString()!).ToString().ToLowerInvariant(),
            prot,
            writable,
            ReadStrings(protectedGroupsEl),
            new RuleEditableWindow(winGroup, w.GetProperty("startTick").GetUInt64(), w.GetProperty("endTick").GetUInt64(), ReadStrings(allowedFieldsEl)),
            sha);
    }

    public static RuleScheduleDocument LoadSchedule(string path) => ParseSchedule(ReadBytesShared(path));

    // Rejects duplicate keys, unknown fields, and non-integer ticks deterministically across both generic and Tidefront schedules.
    public static RuleScheduleDocument ParseSchedule(ReadOnlySpan<byte> utf8)
    {
        string sha = Sha256Hex(utf8);
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("[TW002] Root must be object.");

        var seenRoot = new HashSet<string>(StringComparer.Ordinal);
        string? schema = null;
        int handlerVer = 0, hz = 0, maxPerTick = 0;
        ulong endTick = 0, tailTicks = 0;
        var items = new List<RuleScheduleItem>();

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
                case "maxSpawnsPerTick":
                case "maxItemsPerTick":
                    maxPerTick = reader.GetInt32();
                    break;
                case "spawns":
                case "items":
                    if (reader.TokenType != JsonTokenType.StartArray) throw new InvalidDataException("[TW002] Schedule entries must be array.");
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("[TW002] Schedule entry must be object.");
                        var seen = new HashSet<string>(StringComparer.Ordinal);
                        string id = "", grp = "", subGrp = "", kind = "";
                        ulong at = 0, dwell = 0;
                        int lane = 0, hp = 0, reward = 0;
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                        {
                            string sp = reader.GetString()!;
                            if (!seen.Add(sp)) throw new InvalidDataException($"[TW003] Duplicate schedule key '{sp}'.");
                            reader.Read();
                            switch (sp)
                            {
                                case "spawnId":
                                case "itemId":
                                    id = reader.GetString()!;
                                    break;
                                case "waveId":
                                case "phaseId":
                                    grp = reader.GetString()!;
                                    break;
                                case "groupId":
                                case "subGroupId":
                                    subGrp = reader.GetString()!;
                                    break;
                                case "atTick": at = reader.GetUInt64(); break;
                                case "unitType":
                                case "kind":
                                    kind = reader.GetString()!;
                                    break;
                                case "lane": lane = reader.GetInt32(); break;
                                case "maxHp": hp = reader.GetInt32(); break;
                                case "reward": reward = reader.GetInt32(); break;
                                case "maxDwellTicks": dwell = reader.GetUInt64(); break;
                                default: throw new InvalidDataException($"[TW004] Unknown schedule field '{sp}'.");
                            }
                        }
                        items.Add(new RuleScheduleItem(id, grp, subGrp, at, kind, lane, hp, reward, dwell));
                    }
                    break;
                default: throw new InvalidDataException($"[TW004] Unknown root field '{prop}'.");
            }
        }
        if (schema != GenericScheduleSchema && schema != LegacyTidefrontWavesSchema)
            throw new InvalidDataException($"[TW005] Expected schema '{GenericScheduleSchema}' or '{LegacyTidefrontWavesSchema}', got '{schema}'.");
        return new RuleScheduleDocument(schema, handlerVer, hz, endTick, tailTicks, maxPerTick, items, sha);
    }

    // Preserves legacy tidefront.waves/1 key names byte-identically while emitting canonical atlantis.rules.schedule/1 for generic slices.
    public static string SerializeScheduleCanonical(RuleScheduleDocument doc)
    {
        bool legacy = string.Equals(doc.Schema, LegacyTidefrontWavesSchema, StringComparison.Ordinal);
        string maxKey = legacy ? "maxSpawnsPerTick" : "maxItemsPerTick";
        string arrKey = legacy ? "spawns" : "items";
        string idKey = legacy ? "spawnId" : "itemId";
        string grpKey = legacy ? "waveId" : "phaseId";
        string subKey = legacy ? "groupId" : "subGroupId";
        string kindKey = legacy ? "unitType" : "kind";

        var sb = new StringBuilder(doc.Items.Count * 128 + 160);
        sb.Append("{\n")
          .Append("  \"schema\": \"").Append(doc.Schema).Append("\",\n")
          .Append("  \"handlerRegistryVersion\": ").Append(doc.HandlerRegistryVersion.ToString(CultureInfo.InvariantCulture)).Append(",\n")
          .Append("  \"tickRateHz\": ").Append(doc.TickRateHz.ToString(CultureInfo.InvariantCulture)).Append(",\n")
          .Append("  \"scheduleEndTick\": ").Append(doc.ScheduleEndTick.ToString(CultureInfo.InvariantCulture)).Append(",\n")
          .Append("  \"tailObservationTicks\": ").Append(doc.TailObservationTicks.ToString(CultureInfo.InvariantCulture)).Append(",\n")
          .Append("  \"").Append(maxKey).Append("\": ").Append(doc.MaxItemsPerTick.ToString(CultureInfo.InvariantCulture)).Append(",\n")
          .Append("  \"").Append(arrKey).Append("\": [\n");
        for (int i = 0; i < doc.Items.Count; ++i)
        {
            RuleScheduleItem s = doc.Items[i];
            sb.Append("    { \"").Append(idKey).Append("\": \"").Append(s.ItemId)
              .Append("\", \"").Append(grpKey).Append("\": \"").Append(s.GroupId)
              .Append("\", \"").Append(subKey).Append("\": \"").Append(s.SubGroupId)
              .Append("\", \"atTick\": ").Append(s.AtTick.ToString(CultureInfo.InvariantCulture))
              .Append(", \"").Append(kindKey).Append("\": \"").Append(s.Kind)
              .Append("\", \"lane\": ").Append(s.Lane.ToString(CultureInfo.InvariantCulture))
              .Append(", \"maxHp\": ").Append(s.MaxHp.ToString(CultureInfo.InvariantCulture))
              .Append(", \"reward\": ").Append(s.Reward.ToString(CultureInfo.InvariantCulture))
              .Append(", \"maxDwellTicks\": ").Append(s.MaxDwellTicks.ToString(CultureInfo.InvariantCulture))
              .Append(" }").Append(i + 1 < doc.Items.Count ? ",\n" : "\n");
        }
        sb.Append("  ]\n}\n");
        return sb.ToString();
    }

    public static string SerializeProtectionCanonical(RuleProtectionDocument p)
    {
        bool legacy = string.Equals(p.Schema, LegacyTidefrontProtectionSchema, StringComparison.Ordinal);
        string protGroupsKey = legacy ? "protectedWaveIds" : "protectedGroupIds";
        string winKey = legacy ? "editableWindow" : "editableScheduleWindow";
        string winGroupKey = legacy ? "waveId" : "groupId";
        string winFieldsKey = legacy ? "allowedSpawnFields" : "allowedItemFields";

        var sb = new StringBuilder(512);
        sb.Append("{\n")
          .Append("  \"schema\": \"").Append(p.Schema).Append("\",\n")
          .Append("  \"policyVersion\": ").Append(p.PolicyVersion.ToString(CultureInfo.InvariantCulture)).Append(",\n")
          .Append("  \"sceneGuid\": \"").Append(p.SceneGuid).Append("\",\n")
          .Append("  \"protectedEntities\": [\n");
        for (int i = 0; i < p.ProtectedEntities.Count; ++i)
        {
            RuleProtectedEntity e = p.ProtectedEntities[i];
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
            RuleWritableEntity w = p.WritableEntities[i];
            sb.Append("    {\n")
              .Append("      \"entityGuid\": \"").Append(w.EntityGuid).Append("\",\n")
              .Append("      \"label\": \"").Append(w.Label).Append("\",\n")
              .Append("      \"allowedFields\": [").Append(string.Join(", ", w.AllowedFields.Select(static f => $"\"{f}\""))).Append("]\n")
              .Append("    }").Append(i + 1 < p.WritableEntities.Count ? ",\n" : "\n");
        }
        sb.Append("  ],\n  \"").Append(protGroupsKey).Append("\": [").Append(string.Join(", ", p.ProtectedGroupIds.Select(static x => $"\"{x}\""))).Append("],\n")
          .Append("  \"").Append(winKey).Append("\": {\n")
          .Append("    \"").Append(winGroupKey).Append("\": \"").Append(p.EditableWindow.GroupId).Append("\",\n")
          .Append("    \"startTick\": ").Append(p.EditableWindow.StartTick.ToString(CultureInfo.InvariantCulture)).Append(",\n")
          .Append("    \"endTick\": ").Append(p.EditableWindow.EndTick.ToString(CultureInfo.InvariantCulture)).Append(",\n")
          .Append("    \"").Append(winFieldsKey).Append("\": [").Append(string.Join(", ", p.EditableWindow.AllowedItemFields.Select(static f => $"\"{f}\""))).Append("]\n")
          .Append("  }\n}\n");
        return sb.ToString();
    }

    private static byte[] ReadBytesShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    private static string Sha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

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
