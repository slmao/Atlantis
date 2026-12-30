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

    private const ulong MaxValidTick = 1_000_000_000UL;

    public static RuleProtectionDocument LoadProtection(string path) => ParseProtection(ReadBytesShared(path));

    // Rejects duplicate keys, conflicting legacy/generic aliases, unknown nested fields, invalid ranges, and trailing JSON (M05).
    public static RuleProtectionDocument ParseProtection(ReadOnlySpan<byte> utf8)
    {
        string sha = Sha256Hex(utf8);
        ReadOnlySpan<byte> jsonSpan = StripUtf8Bom(utf8);
        var reader = new Utf8JsonReader(jsonSpan, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("[EX_PROT_JSON] Protection root must be a JSON object.");

        var seenCanonical = new HashSet<string>(StringComparer.Ordinal);
        string? schema = null, sceneGuid = null;
        int? policyVersion = null;
        List<RuleProtectedEntity>? prot = null;
        List<RuleWritableEntity>? writable = null;
        List<string>? protectedGroups = null;
        RuleEditableWindow? editableWindow = null;
        bool sawLegacyAlias = false, sawGenericAlias = false;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string prop = reader.GetString()!;
            string canon = prop switch
            {
                "protectedWaveIds" => "protectedGroupIds",
                "editableWindow" => "editableScheduleWindow",
                _ => prop,
            };
            if (prop is "protectedWaveIds" or "editableWindow") sawLegacyAlias = true;
            else if (prop is "protectedGroupIds" or "editableScheduleWindow") sawGenericAlias = true;

            if (!seenCanonical.Add(canon))
                throw new InvalidDataException($"[EX_PROT_DUP] Duplicate or conflicting protection root key '{prop}'.");
            if (!reader.Read()) throw new InvalidDataException("[EX_PROT_JSON] Unexpected end of protection JSON.");

            switch (prop)
            {
                case "schema":
                    schema = ReadRequiredString(ref reader, "schema");
                    break;
                case "policyVersion":
                    if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out int pv) || pv < 1)
                        throw new InvalidDataException("[EX_PROT_JSON] policyVersion must be a positive integer.");
                    policyVersion = pv;
                    break;
                case "sceneGuid":
                    sceneGuid = AssetGuid.Parse(ReadRequiredString(ref reader, "sceneGuid")).ToString().ToLowerInvariant();
                    break;
                case "protectedEntities":
                    prot = ReadProtectedEntities(ref reader);
                    break;
                case "writableEntities":
                    writable = ReadWritableEntities(ref reader);
                    break;
                case "protectedGroupIds":
                case "protectedWaveIds":
                    protectedGroups = ReadStrictStringArray(ref reader, prop);
                    break;
                case "editableScheduleWindow":
                case "editableWindow":
                    editableWindow = ReadEditableWindow(ref reader, ref sawLegacyAlias, ref sawGenericAlias);
                    break;
                default:
                    throw new InvalidDataException($"[EX_PROT_UNKNOWN] Unknown protection root field '{prop}'.");
            }
        }

        EnsureNoTrailingTokens(ref reader, "[EX_PROT_TRAILING]");
        if (schema != GenericProtectionSchema && schema != LegacyTidefrontProtectionSchema)
            throw new InvalidDataException($"[EX_PROT_SCHEMA] Expected '{GenericProtectionSchema}' or '{LegacyTidefrontProtectionSchema}', got '{schema}'.");
        if (schema == GenericProtectionSchema && sawLegacyAlias)
            throw new InvalidDataException("[EX_PROT_SCHEMA] Legacy tidefront key not allowed in atlantis.rules.protection/1.");
        if (schema == LegacyTidefrontProtectionSchema && sawGenericAlias)
            throw new InvalidDataException("[EX_PROT_SCHEMA] Generic rules key not allowed in tidefront.protection/1.");
        if (!policyVersion.HasValue || sceneGuid is null || prot is null || writable is null || protectedGroups is null || editableWindow is null)
            throw new InvalidDataException("[EX_PROT_JSON] Missing required protection document field.");

        return new RuleProtectionDocument(schema, policyVersion.Value, sceneGuid, prot, writable, protectedGroups, editableWindow, sha);
    }

    public static RuleScheduleDocument LoadSchedule(string path) => ParseSchedule(ReadBytesShared(path));

    // Rejects duplicate keys, conflicting aliases, unknown fields, out-of-range durations, and trailing JSON (M05).
    public static RuleScheduleDocument ParseSchedule(ReadOnlySpan<byte> utf8)
    {
        string sha = Sha256Hex(utf8);
        ReadOnlySpan<byte> jsonSpan = StripUtf8Bom(utf8);
        var reader = new Utf8JsonReader(jsonSpan, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("[TW002] Root must be object.");

        var seenRoot = new HashSet<string>(StringComparer.Ordinal);
        string? schema = null;
        int? handlerVer = null, hz = null, maxPerTick = null;
        ulong? endTick = null, tailTicks = null;
        List<RuleScheduleItem>? items = null;
        bool sawLegacyAlias = false, sawGenericAlias = false;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string prop = reader.GetString()!;
            string canon = prop switch
            {
                "maxSpawnsPerTick" => "maxItemsPerTick",
                "spawns" => "items",
                _ => prop,
            };
            if (prop is "maxSpawnsPerTick" or "spawns") sawLegacyAlias = true;
            else if (prop is "maxItemsPerTick" or "items") sawGenericAlias = true;

            if (!seenRoot.Add(canon)) throw new InvalidDataException($"[TW003] Duplicate or conflicting key '{prop}'.");
            if (!reader.Read()) throw new InvalidDataException("[TW002] Unexpected end of schedule JSON.");
            switch (prop)
            {
                case "schema": schema = ReadRequiredString(ref reader, "schema"); break;
                case "handlerRegistryVersion": handlerVer = ReadRequiredInt32(ref reader, prop); break;
                case "tickRateHz": hz = ReadRequiredInt32(ref reader, prop); break;
                case "scheduleEndTick": endTick = ReadBoundedTick(ref reader, prop); break;
                case "tailObservationTicks": tailTicks = ReadBoundedTick(ref reader, prop); break;
                case "maxSpawnsPerTick":
                case "maxItemsPerTick":
                    maxPerTick = ReadRequiredInt32(ref reader, prop);
                    break;
                case "spawns":
                case "items":
                    if (reader.TokenType != JsonTokenType.StartArray) throw new InvalidDataException("[TW002] Schedule entries must be array.");
                    items = new List<RuleScheduleItem>();
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("[TW002] Schedule entry must be object.");
                        var seen = new HashSet<string>(StringComparer.Ordinal);
                        string? id = null, grp = null, subGrp = null, kind = null;
                        ulong? at = null, dwell = null;
                        int? lane = null, hp = null, reward = null;
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                        {
                            string sp = reader.GetString()!;
                            string spCanon = sp switch
                            {
                                "spawnId" => "itemId",
                                "waveId" or "phaseId" => "groupId",
                                "groupId" or "subGroupId" => "subGroupId",
                                "unitType" => "kind",
                                _ => sp,
                            };
                            if (sp is "spawnId" or "waveId" or "groupId" or "unitType") sawLegacyAlias = true;
                            else if (sp is "itemId" or "phaseId" or "subGroupId" or "kind") sawGenericAlias = true;

                            if (!seen.Add(spCanon)) throw new InvalidDataException($"[TW003] Duplicate or conflicting schedule key '{sp}'.");
                            if (!reader.Read()) throw new InvalidDataException("[TW002] Unexpected end of schedule item.");
                            switch (sp)
                            {
                                case "spawnId":
                                case "itemId":
                                    id = ReadRequiredString(ref reader, sp);
                                    break;
                                case "waveId":
                                case "phaseId":
                                    grp = ReadRequiredString(ref reader, sp);
                                    break;
                                case "groupId":
                                case "subGroupId":
                                    subGrp = ReadRequiredString(ref reader, sp);
                                    break;
                                case "atTick": at = ReadBoundedTick(ref reader, sp); break;
                                case "unitType":
                                case "kind":
                                    kind = ReadRequiredString(ref reader, sp);
                                    break;
                                case "lane": lane = ReadRequiredInt32(ref reader, sp); break;
                                case "maxHp": hp = ReadRequiredInt32(ref reader, sp); break;
                                case "reward": reward = ReadRequiredInt32(ref reader, sp); break;
                                case "maxDwellTicks": dwell = ReadBoundedTick(ref reader, sp); break;
                                default: throw new InvalidDataException($"[TW004] Unknown schedule field '{sp}'.");
                            }
                        }
                        if (id is null || grp is null || subGrp is null || kind is null || !at.HasValue || !dwell.HasValue || !lane.HasValue || !hp.HasValue || !reward.HasValue)
                            throw new InvalidDataException("[TW002] Schedule entry missing required field.");
                        items.Add(new RuleScheduleItem(id, grp, subGrp, at.Value, kind, lane.Value, hp.Value, reward.Value, dwell.Value));
                    }
                    break;
                default: throw new InvalidDataException($"[TW004] Unknown root field '{prop}'.");
            }
        }

        EnsureNoTrailingTokens(ref reader, "[TW002]");
        if (schema != GenericScheduleSchema && schema != LegacyTidefrontWavesSchema)
            throw new InvalidDataException($"[TW005] Expected schema '{GenericScheduleSchema}' or '{LegacyTidefrontWavesSchema}', got '{schema}'.");
        if (schema == GenericScheduleSchema && sawLegacyAlias)
            throw new InvalidDataException("[TW005] Legacy tidefront key not allowed in atlantis.rules.schedule/1.");
        if (schema == LegacyTidefrontWavesSchema && sawGenericAlias)
            throw new InvalidDataException("[TW005] Generic rules key not allowed in tidefront.waves/1.");
        if (!handlerVer.HasValue || !hz.HasValue || hz.Value <= 0 || !endTick.HasValue || !tailTicks.HasValue || !maxPerTick.HasValue || maxPerTick.Value < 0 || items is null)
            throw new InvalidDataException("[TW002] Schedule root missing required or valid metadata fields.");

        return new RuleScheduleDocument(schema, handlerVer.Value, hz.Value, endTick.Value, tailTicks.Value, maxPerTick.Value, items, sha);
    }

    private static List<RuleProtectedEntity> ReadProtectedEntities(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new InvalidDataException("[EX_PROT_JSON] protectedEntities must be an array.");
        var list = new List<RuleProtectedEntity>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
                throw new InvalidDataException("[EX_PROT_JSON] protectedEntities entry must be an object.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? guid = null, label = null;
            List<string>? locks = null;
            float[]? pos = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string k = reader.GetString()!;
                if (!seen.Add(k)) throw new InvalidDataException($"[EX_PROT_DUP] Duplicate protectedEntity key '{k}'.");
                if (!reader.Read()) throw new InvalidDataException("[EX_PROT_JSON] Unexpected end of protectedEntity.");
                switch (k)
                {
                    case "entityGuid": guid = EntityGuid.Parse(ReadRequiredString(ref reader, k)).ToString().ToLowerInvariant(); break;
                    case "label": label = ReadRequiredString(ref reader, k); break;
                    case "locks": locks = ReadStrictStringArray(ref reader, k); break;
                    case "expectedWorldPosition": pos = ReadStrictVec3(ref reader, k); break;
                    default: throw new InvalidDataException($"[EX_PROT_UNKNOWN] Unknown protectedEntity field '{k}'.");
                }
            }
            if (guid is null || label is null || locks is null || pos is null)
                throw new InvalidDataException("[EX_PROT_JSON] protectedEntity missing required field.");
            list.Add(new RuleProtectedEntity(guid, label, locks, pos));
        }
        return list;
    }

    private static List<RuleWritableEntity> ReadWritableEntities(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new InvalidDataException("[EX_PROT_JSON] writableEntities must be an array.");
        var list = new List<RuleWritableEntity>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
                throw new InvalidDataException("[EX_PROT_JSON] writableEntities entry must be an object.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? guid = null, label = null;
            List<string>? allowed = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string k = reader.GetString()!;
                if (!seen.Add(k)) throw new InvalidDataException($"[EX_PROT_DUP] Duplicate writableEntity key '{k}'.");
                if (!reader.Read()) throw new InvalidDataException("[EX_PROT_JSON] Unexpected end of writableEntity.");
                switch (k)
                {
                    case "entityGuid": guid = EntityGuid.Parse(ReadRequiredString(ref reader, k)).ToString().ToLowerInvariant(); break;
                    case "label": label = ReadRequiredString(ref reader, k); break;
                    case "allowedFields": allowed = ReadStrictStringArray(ref reader, k); break;
                    default: throw new InvalidDataException($"[EX_PROT_UNKNOWN] Unknown writableEntity field '{k}'.");
                }
            }
            if (guid is null || label is null || allowed is null)
                throw new InvalidDataException("[EX_PROT_JSON] writableEntity missing required field.");
            list.Add(new RuleWritableEntity(guid, label, allowed));
        }
        return list;
    }

    private static RuleEditableWindow ReadEditableWindow(ref Utf8JsonReader reader, ref bool sawLegacyAlias, ref bool sawGenericAlias)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("[EX_PROT_JSON] editable window must be an object.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? groupId = null;
        ulong? startTick = null, endTick = null;
        List<string>? allowed = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string k = reader.GetString()!;
            string canon = k switch
            {
                "waveId" => "groupId",
                "allowedSpawnFields" => "allowedItemFields",
                _ => k,
            };
            if (k is "waveId" or "allowedSpawnFields") sawLegacyAlias = true;
            else if (k is "groupId" or "allowedItemFields") sawGenericAlias = true;

            if (!seen.Add(canon)) throw new InvalidDataException($"[EX_PROT_DUP] Duplicate or conflicting editable window key '{k}'.");
            if (!reader.Read()) throw new InvalidDataException("[EX_PROT_JSON] Unexpected end of editable window.");
            switch (k)
            {
                case "groupId":
                case "waveId":
                    groupId = ReadRequiredString(ref reader, k);
                    break;
                case "startTick":
                    startTick = ReadBoundedTick(ref reader, k);
                    break;
                case "endTick":
                    endTick = ReadBoundedTick(ref reader, k);
                    break;
                case "allowedItemFields":
                case "allowedSpawnFields":
                    allowed = ReadStrictStringArray(ref reader, k);
                    break;
                default:
                    throw new InvalidDataException($"[EX_PROT_UNKNOWN] Unknown editable window field '{k}'.");
            }
        }
        if (groupId is null || !startTick.HasValue || !endTick.HasValue || allowed is null)
            throw new InvalidDataException("[EX_PROT_JSON] Editable window missing required field.");
        if (endTick.Value < startTick.Value)
            throw new InvalidDataException($"[EX_PROT_RANGE] Editable window endTick ({endTick.Value}) < startTick ({startTick.Value}).");
        return new RuleEditableWindow(groupId, startTick.Value, endTick.Value, allowed);
    }

    private static ReadOnlySpan<byte> StripUtf8Bom(ReadOnlySpan<byte> utf8) =>
        utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF ? utf8[3..] : utf8;

    private static void EnsureNoTrailingTokens(ref Utf8JsonReader reader, string tag)
    {
        if (reader.Read())
            throw new InvalidDataException($"{tag} Unexpected trailing JSON token '{reader.TokenType}' after root object.");
    }

    private static string ReadRequiredString(ref Utf8JsonReader reader, string field)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new InvalidDataException($"Field '{field}' must be a string.");
        return reader.GetString()!;
    }

    private static int ReadRequiredInt32(ref Utf8JsonReader reader, string field)
    {
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out int val))
            throw new InvalidDataException($"Field '{field}' must be a 32-bit integer.");
        return val;
    }

    private static ulong ReadBoundedTick(ref Utf8JsonReader reader, string field)
    {
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetUInt64(out ulong val))
            throw new InvalidDataException($"Field '{field}' must be a non-negative integer.");
        if (val > MaxValidTick)
            throw new InvalidDataException($"[TW006] Field '{field}' ({val}) exceeds maximum supported tick range ({MaxValidTick}).");
        return val;
    }

    private static List<string> ReadStrictStringArray(ref Utf8JsonReader reader, string field)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new InvalidDataException($"Field '{field}' must be an array of strings.");
        var list = new List<string>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.String)
                throw new InvalidDataException($"Field '{field}' elements must be strings.");
            list.Add(reader.GetString()!);
        }
        return list;
    }

    private static float[] ReadStrictVec3(ref Utf8JsonReader reader, string field)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new InvalidDataException($"Field '{field}' must be a 3-float array.");
        var arr = new float[3];
        int i = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (i >= 3 || reader.TokenType != JsonTokenType.Number || !reader.TryGetSingle(out float v) || !float.IsFinite(v))
                throw new InvalidDataException($"Field '{field}' must contain exactly 3 finite numbers.");
            arr[i++] = v;
        }
        if (i != 3) throw new InvalidDataException($"Field '{field}' must contain exactly 3 finite numbers.");
        return arr;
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
}
