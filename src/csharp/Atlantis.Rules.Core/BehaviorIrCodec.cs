using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Atlantis.Gameplay;

namespace Atlantis.Rules.Core;

// Strict Utf8JsonReader codec validating atlantis.behavior_ir/1 with zero unknown/duplicate keys or unresolved refs (Spec 0368 R1).
public static class BehaviorIrCodec
{
    private static readonly Regex IdentifierPattern = new("^[A-Za-z][A-Za-z0-9_]{0,63}$", RegexOptions.Compiled);
    private const ulong MaxValidTick = 1_000_000_000UL;
    // Shared JS Number.MAX_SAFE_INTEGER domain ensures exact cross-runtime integer parity (Spec 0372 R4 / M4).
    public const long MaxSafeInteger = 9_007_199_254_740_991L;
    public const long MinSafeInteger = -9_007_199_254_740_991L;

    public static BehaviorIrDocument Load(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return Parse(ms.ToArray());
    }

    public static BehaviorIrDocument Parse(ReadOnlySpan<byte> utf8)
    {
        string sha = Convert.ToHexString(SHA256.HashData(utf8)).ToLowerInvariant();
        ReadOnlySpan<byte> span = StripUtf8Bom(utf8);
        var reader = new Utf8JsonReader(span, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("[BIR_JSON] Behavior IR root must be a JSON object.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? schema = null;
        int? version = null, tickRateHz = null;
        ulong? totalTicks = null, cpInterval = null;
        Dictionary<string, BehaviorVariableDef>? variables = null;
        BehaviorActorSpawnRule? actorSpawn = null;
        List<BehaviorEmitterRule>? emitters = null;
        List<BehaviorActionRule>? actions = null;
        Dictionary<string, BehaviorPolicyDriver>? policies = null;
        List<BehaviorTriggerZone>? triggerZones = null;
        List<BehaviorObservedEntity>? observed = null;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string prop = reader.GetString()!;
            if (!seen.Add(prop))
                throw new InvalidDataException($"[BIR_DUP] Duplicate Behavior IR root key '{prop}'.");
            if (!reader.Read())
                throw new InvalidDataException($"[BIR_JSON] Unexpected end of Behavior IR at '{prop}'.");

            switch (prop)
            {
                case "schema": schema = ReadRequiredString(ref reader, prop); break;
                case "version": version = ReadInt32Range(ref reader, prop, 1, 1); break;
                case "tickRateHz": tickRateHz = ReadInt32Range(ref reader, prop, 1, 1000); break;
                case "totalTicks": totalTicks = ReadUlongRange(ref reader, prop, 1UL, MaxValidTick); break;
                case "checkpointIntervalTicks": cpInterval = ReadUlongRange(ref reader, prop, 1UL, MaxValidTick); break;
                case "variables": variables = ReadVariables(ref reader); break;
                case "actorSpawn": actorSpawn = ReadActorSpawn(ref reader); break;
                case "emitters": emitters = ReadEmitters(ref reader); break;
                case "actions": actions = ReadActions(ref reader); break;
                case "policies": policies = ReadPolicies(ref reader); break;
                case "triggerZones": triggerZones = ReadTriggerZones(ref reader); break;
                case "observedEntities": observed = ReadObservedEntities(ref reader); break;
                default:
                    throw new InvalidDataException($"[BIR_UNKNOWN] Unknown Behavior IR root field '{prop}'.");
            }
        }

        EnsureNoTrailingTokens(ref reader);
        if (schema != BehaviorIrDocument.SchemaId || version != 1)
            throw new InvalidDataException($"[BIR_SCHEMA] Expected schema '{BehaviorIrDocument.SchemaId}' version 1, got '{schema}' v{version}.");
        if (!tickRateHz.HasValue || !totalTicks.HasValue || !cpInterval.HasValue
            || variables is null || actorSpawn is null || emitters is null || actions is null || policies is null || observed is null)
            throw new InvalidDataException("[BIR_MISSING] Behavior IR is missing one or more required root fields.");
        if (cpInterval.Value > totalTicks.Value)
            throw new InvalidDataException($"[BIR_RANGE] checkpointIntervalTicks ({cpInterval.Value}) exceeds totalTicks ({totalTicks.Value}).");

        triggerZones ??= new List<BehaviorTriggerZone>();
        ValidateCrossReferences(variables, actorSpawn, emitters, actions, policies, observed);

        return new BehaviorIrDocument(
            schema, version.Value, tickRateHz.Value, totalTicks.Value, cpInterval.Value,
            variables, actorSpawn, emitters, actions, policies, triggerZones, observed, sha);
    }

    private static void ValidateCrossReferences(
        Dictionary<string, BehaviorVariableDef> vars,
        BehaviorActorSpawnRule spawn,
        List<BehaviorEmitterRule> emitters,
        List<BehaviorActionRule> actions,
        Dictionary<string, BehaviorPolicyDriver> policies,
        List<BehaviorObservedEntity> observed)
    {
        RequireVar(vars, spawn.OnSpawnIncrementVar, "actorSpawn.onSpawnIncrementVar");
        RequireVar(vars, spawn.OnClearIncrementVar, "actorSpawn.onClearIncrementVar");
        RequireVar(vars, spawn.OnClearAddRewardVar, "actorSpawn.onClearAddRewardVar");
        RequireVar(vars, spawn.OnBreachIncrementVar, "actorSpawn.onBreachIncrementVar");
        RequireVar(vars, spawn.OnBreachDecrementVar, "actorSpawn.onBreachDecrementVar");

        int laneCount = spawn.LaneZ.Count;
        for (int i = 0; i < emitters.Count; ++i)
        {
            foreach (int lane in emitters[i].PreferredLanes)
            {
                if (lane < 0 || lane >= laneCount)
                    throw new InvalidDataException($"[BIR_RANGE] emitters[{i}].preferredLanes contains out-of-range lane {lane} (laneZ count={laneCount}).");
            }
        }

        var actionIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < actions.Count; ++i)
        {
            BehaviorActionRule a = actions[i];
            if (!actionIds.Add(a.Id))
                throw new InvalidDataException($"[BIR_DUP] Duplicate action id '{a.Id}'.");
            if (a.IncrementVar is not null)
                RequireVar(vars, a.IncrementVar, $"actions[{i}].incrementVar");
        }

        foreach (var kv in policies)
        {
            BehaviorPolicyDriver p = kv.Value;
            if (p.Mode == "repeat" && !actionIds.Contains(p.Action!))
                throw new InvalidDataException($"[BIR_REF] Policy '{kv.Key}' references unknown action '{p.Action}'.");
            if (p.Mode == "alternate")
            {
                foreach (string aid in p.Actions!)
                {
                    if (!actionIds.Contains(aid))
                        throw new InvalidDataException($"[BIR_REF] Policy '{kv.Key}' references unknown action '{aid}'.");
                }
            }
        }

        for (int i = 0; i < observed.Count; ++i)
        {
            if (observed[i].ActiveIfVarPositive is not null)
                RequireVar(vars, observed[i].ActiveIfVarPositive!, $"observedEntities[{i}].activeIfVarPositive");
        }
    }

    private static void RequireVar(Dictionary<string, BehaviorVariableDef> vars, string name, string field)
    {
        if (!vars.ContainsKey(name))
            throw new InvalidDataException($"[BIR_REF] Field '{field}' references undefined variable '{name}'.");
    }

    private static Dictionary<string, BehaviorVariableDef> ReadVariables(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("[BIR_JSON] 'variables' must be an object.");
        var map = new Dictionary<string, BehaviorVariableDef>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string name = reader.GetString()!;
            ValidateIdentifier(name, "variables");
            if (map.ContainsKey(name))
                throw new InvalidDataException($"[BIR_DUP] Duplicate variable '{name}'.");
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                throw new InvalidDataException($"[BIR_JSON] Variable '{name}' must be an object.");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            long? initial = null, min = null, max = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string k = reader.GetString()!;
                if (!seen.Add(k)) throw new InvalidDataException($"[BIR_DUP] Duplicate key '{k}' in variable '{name}'.");
                if (!reader.Read()) throw new InvalidDataException($"[BIR_JSON] Unexpected end of variable '{name}'.");
                switch (k)
                {
                    case "initial": initial = ReadSafeInt64(ref reader, $"variables.{name}.initial"); break;
                    case "min": min = reader.TokenType == JsonTokenType.Null ? null : ReadSafeInt64(ref reader, $"variables.{name}.min"); break;
                    case "max": max = reader.TokenType == JsonTokenType.Null ? null : ReadSafeInt64(ref reader, $"variables.{name}.max"); break;
                    default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown variable field '{k}' in '{name}'.");
                }
            }
            if (!initial.HasValue)
                throw new InvalidDataException($"[BIR_MISSING] Variable '{name}' requires 'initial'.");
            if (min.HasValue && max.HasValue && min.Value > max.Value)
                throw new InvalidDataException($"[BIR_RANGE] Variable '{name}' min ({min}) > max ({max}).");
            if ((min.HasValue && initial.Value < min.Value) || (max.HasValue && initial.Value > max.Value))
                throw new InvalidDataException($"[BIR_RANGE] Variable '{name}' initial ({initial}) outside [{min}, {max}].");
            map[name] = new BehaviorVariableDef(initial.Value, min, max);
        }
        if (map.Count == 0)
            throw new InvalidDataException("[BIR_MISSING] 'variables' must declare at least one variable.");
        return map;
    }

    private static BehaviorActorSpawnRule ReadActorSpawn(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("[BIR_JSON] 'actorSpawn' must be an object.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        double? spawnX = null, spawnY = null, goalX = null;
        List<double>? laneZ = null;
        string? hpField = null, rewardField = null, onSpawn = null, onClear = null, onClearReward = null, onBreach = null, onBreachDec = null;
        long? penalty = null;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string k = reader.GetString()!;
            if (!seen.Add(k)) throw new InvalidDataException($"[BIR_DUP] Duplicate actorSpawn key '{k}'.");
            if (!reader.Read()) throw new InvalidDataException("[BIR_JSON] Unexpected end of actorSpawn.");
            switch (k)
            {
                case "spawnX": spawnX = ReadFiniteDouble(ref reader, "actorSpawn.spawnX"); break;
                case "spawnY": spawnY = ReadFiniteDouble(ref reader, "actorSpawn.spawnY"); break;
                case "laneZ": laneZ = ReadFiniteDoubleArray(ref reader, "actorSpawn.laneZ"); break;
                case "goalX": goalX = ReadFiniteDouble(ref reader, "actorSpawn.goalX"); break;
                case "actorHpField": hpField = ReadRequiredString(ref reader, "actorSpawn.actorHpField"); break;
                case "actorRewardField": rewardField = ReadRequiredString(ref reader, "actorSpawn.actorRewardField"); break;
                case "onSpawnIncrementVar": onSpawn = ReadRequiredString(ref reader, "actorSpawn.onSpawnIncrementVar"); break;
                case "onClearIncrementVar": onClear = ReadRequiredString(ref reader, "actorSpawn.onClearIncrementVar"); break;
                case "onClearAddRewardVar": onClearReward = ReadRequiredString(ref reader, "actorSpawn.onClearAddRewardVar"); break;
                case "onBreachIncrementVar": onBreach = ReadRequiredString(ref reader, "actorSpawn.onBreachIncrementVar"); break;
                case "onBreachDecrementVar": onBreachDec = ReadRequiredString(ref reader, "actorSpawn.onBreachDecrementVar"); break;
                case "onBreachPenalty": penalty = ReadNonNegInt64(ref reader, "actorSpawn.onBreachPenalty"); break;
                default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown actorSpawn field '{k}'.");
            }
        }
        if (!spawnX.HasValue || !spawnY.HasValue || laneZ is null || !goalX.HasValue
            || hpField is null || rewardField is null || onSpawn is null || onClear is null
            || onClearReward is null || onBreach is null || onBreachDec is null || !penalty.HasValue)
            throw new InvalidDataException("[BIR_MISSING] actorSpawn is missing required fields.");
        if (laneZ.Count == 0)
            throw new InvalidDataException("[BIR_RANGE] actorSpawn.laneZ must be non-empty.");
        if (Math.Abs(goalX.Value - spawnX.Value) < 1e-6)
            throw new InvalidDataException("[BIR_RANGE] actorSpawn.goalX must differ from actorSpawn.spawnX.");
        if (hpField != "maxHp")
            throw new InvalidDataException($"[BIR_REF] actorSpawn.actorHpField must be 'maxHp', got '{hpField}'.");
        if (rewardField != "reward")
            throw new InvalidDataException($"[BIR_REF] actorSpawn.actorRewardField must be 'reward', got '{rewardField}'.");

        return new BehaviorActorSpawnRule(
            spawnX.Value, spawnY.Value, laneZ, goalX.Value, hpField, rewardField,
            onSpawn, onClear, onClearReward, onBreach, onBreachDec, penalty.Value);
    }

    private static List<BehaviorEmitterRule> ReadEmitters(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new InvalidDataException("[BIR_JSON] 'emitters' must be an array.");
        var list = new List<BehaviorEmitterRule>();
        int idx = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
                throw new InvalidDataException($"[BIR_JSON] emitters[{idx}] must be an object.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? guid = null;
            ulong? interval = null;
            int? damage = null;
            List<int>? prefLanes = null;
            double? maxRange = null;

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string k = reader.GetString()!;
                if (!seen.Add(k)) throw new InvalidDataException($"[BIR_DUP] Duplicate key '{k}' in emitters[{idx}].");
                if (!reader.Read()) throw new InvalidDataException($"[BIR_JSON] Unexpected end of emitters[{idx}].");
                switch (k)
                {
                    case "entityGuid": guid = ParseLowerGuid(ReadRequiredString(ref reader, $"emitters[{idx}].entityGuid"), $"emitters[{idx}].entityGuid"); break;
                    case "intervalTicks": interval = ReadUlongRange(ref reader, $"emitters[{idx}].intervalTicks", 1UL, MaxValidTick); break;
                    case "damage": damage = ReadInt32Range(ref reader, $"emitters[{idx}].damage", 1, 1_000_000); break;
                    case "preferredLanes": prefLanes = ReadUniqueIntArray(ref reader, $"emitters[{idx}].preferredLanes"); break;
                    case "maxRange":
                        if (reader.TokenType == JsonTokenType.Null) maxRange = null;
                        else
                        {
                            double r = ReadFiniteDouble(ref reader, $"emitters[{idx}].maxRange");
                            if (r <= 0.0) throw new InvalidDataException($"[BIR_RANGE] emitters[{idx}].maxRange must be > 0.");
                            maxRange = r;
                        }
                        break;
                    default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown field '{k}' in emitters[{idx}].");
                }
            }
            if (guid is null || !interval.HasValue || !damage.HasValue || prefLanes is null)
                throw new InvalidDataException($"[BIR_MISSING] emitters[{idx}] requires entityGuid, intervalTicks, damage, preferredLanes.");
            list.Add(new BehaviorEmitterRule(guid, interval.Value, damage.Value, prefLanes, maxRange));
            idx++;
        }
        return list;
    }

    private static List<BehaviorActionRule> ReadActions(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new InvalidDataException("[BIR_JSON] 'actions' must be an array.");
        var list = new List<BehaviorActionRule>();
        int idx = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
                throw new InvalidDataException($"[BIR_JSON] actions[{idx}] must be an object.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? id = null, guid = null, keyHint = null, incVar = null;
            double? radius = null;
            int? damage = null;
            ulong? cooldown = null, delay = null;

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string k = reader.GetString()!;
                if (!seen.Add(k)) throw new InvalidDataException($"[BIR_DUP] Duplicate key '{k}' in actions[{idx}].");
                if (!reader.Read()) throw new InvalidDataException($"[BIR_JSON] Unexpected end of actions[{idx}].");
                switch (k)
                {
                    case "id":
                        id = ReadRequiredString(ref reader, $"actions[{idx}].id");
                        ValidateIdentifier(id, $"actions[{idx}].id");
                        break;
                    case "entityGuid": guid = ParseLowerGuid(ReadRequiredString(ref reader, $"actions[{idx}].entityGuid"), $"actions[{idx}].entityGuid"); break;
                    case "radius":
                        double r = ReadFiniteDouble(ref reader, $"actions[{idx}].radius");
                        if (r <= 0.0) throw new InvalidDataException($"[BIR_RANGE] actions[{idx}].radius must be > 0.");
                        radius = r;
                        break;
                    case "damage": damage = ReadInt32Range(ref reader, $"actions[{idx}].damage", 1, 1_000_000); break;
                    case "cooldownTicks": cooldown = ReadUlongRange(ref reader, $"actions[{idx}].cooldownTicks", 1UL, MaxValidTick); break;
                    case "initialDelayTicks": delay = ReadUlongRange(ref reader, $"actions[{idx}].initialDelayTicks", 0UL, MaxValidTick); break;
                    case "keyHint": keyHint = ReadRequiredString(ref reader, $"actions[{idx}].keyHint"); break;
                    case "incrementVar": incVar = reader.TokenType == JsonTokenType.Null ? null : ReadRequiredString(ref reader, $"actions[{idx}].incrementVar"); break;
                    default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown field '{k}' in actions[{idx}].");
                }
            }
            if (id is null || guid is null || !radius.HasValue || !damage.HasValue || !cooldown.HasValue || !delay.HasValue || keyHint is null)
                throw new InvalidDataException($"[BIR_MISSING] actions[{idx}] is missing required fields.");
            list.Add(new BehaviorActionRule(id, guid, radius.Value, damage.Value, cooldown.Value, delay.Value, keyHint, incVar));
            idx++;
        }
        return list;
    }

    private static Dictionary<string, BehaviorPolicyDriver> ReadPolicies(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("[BIR_JSON] 'policies' must be an object.");
        var map = new Dictionary<string, BehaviorPolicyDriver>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string name = reader.GetString()!;
            ValidateIdentifier(name, "policies");
            if (map.ContainsKey(name))
                throw new InvalidDataException($"[BIR_DUP] Duplicate policy '{name}'.");
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                throw new InvalidDataException($"[BIR_JSON] Policy '{name}' must be an object.");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? mode = null, action = null;
            List<string>? actions = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string k = reader.GetString()!;
                if (!seen.Add(k)) throw new InvalidDataException($"[BIR_DUP] Duplicate key '{k}' in policy '{name}'.");
                if (!reader.Read()) throw new InvalidDataException($"[BIR_JSON] Unexpected end of policy '{name}'.");
                switch (k)
                {
                    case "mode": mode = ReadRequiredString(ref reader, $"policies.{name}.mode"); break;
                    case "action": action = ReadRequiredString(ref reader, $"policies.{name}.action"); break;
                    case "actions": actions = ReadStringArray(ref reader, $"policies.{name}.actions"); break;
                    default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown policy field '{k}' in '{name}'.");
                }
            }
            switch (mode)
            {
                case "none":
                    if (action is not null || actions is not null)
                        throw new InvalidDataException($"[BIR_JSON] Policy '{name}' with mode 'none' must not specify action(s).");
                    break;
                case "repeat":
                    if (action is null || actions is not null)
                        throw new InvalidDataException($"[BIR_MISSING] Policy '{name}' with mode 'repeat' requires 'action' only.");
                    break;
                case "alternate":
                    if (actions is null || actions.Count == 0 || action is not null)
                        throw new InvalidDataException($"[BIR_MISSING] Policy '{name}' with mode 'alternate' requires non-empty 'actions' only.");
                    break;
                default:
                    throw new InvalidDataException($"[BIR_RANGE] Policy '{name}' mode must be 'none', 'repeat', or 'alternate', got '{mode}'.");
            }
            map[name] = new BehaviorPolicyDriver(mode, action, actions);
        }
        if (map.Count == 0)
            throw new InvalidDataException("[BIR_MISSING] 'policies' must declare at least one policy.");
        return map;
    }

    private static List<BehaviorTriggerZone> ReadTriggerZones(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new InvalidDataException("[BIR_JSON] 'triggerZones' must be an array.");
        var list = new List<BehaviorTriggerZone>();
        var seenGuids = new HashSet<string>(StringComparer.Ordinal);
        int idx = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
                throw new InvalidDataException($"[BIR_JSON] triggerZones[{idx}] must be an object.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? guid = null;
            double[]? center = null, halfExtents = null;
            uint? layerMask = null, tagId = null;

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string k = reader.GetString()!;
                if (!seen.Add(k)) throw new InvalidDataException($"[BIR_DUP] Duplicate key '{k}' in triggerZones[{idx}].");
                if (!reader.Read()) throw new InvalidDataException($"[BIR_JSON] Unexpected end of triggerZones[{idx}].");
                switch (k)
                {
                    case "entityGuid": guid = ParseLowerGuid(ReadRequiredString(ref reader, $"triggerZones[{idx}].entityGuid"), $"triggerZones[{idx}].entityGuid"); break;
                    case "localCenter": center = ReadVec3(ref reader, $"triggerZones[{idx}].localCenter"); break;
                    case "localHalfExtents":
                        halfExtents = ReadVec3(ref reader, $"triggerZones[{idx}].localHalfExtents");
                        if (halfExtents[0] <= 0.0 || halfExtents[1] <= 0.0 || halfExtents[2] <= 0.0)
                            throw new InvalidDataException($"[BIR_RANGE] triggerZones[{idx}].localHalfExtents components must be > 0.");
                        break;
                    case "layerMask": layerMask = ReadUInt32Range(ref reader, $"triggerZones[{idx}].layerMask", 1u, uint.MaxValue); break;
                    case "tagId": tagId = ReadUInt32Range(ref reader, $"triggerZones[{idx}].tagId", 0u, uint.MaxValue); break;
                    default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown field '{k}' in triggerZones[{idx}].");
                }
            }
            if (guid is null || center is null || halfExtents is null || !layerMask.HasValue || !tagId.HasValue)
                throw new InvalidDataException($"[BIR_MISSING] triggerZones[{idx}] is missing required fields.");
            if (!seenGuids.Add(guid))
                throw new InvalidDataException($"[BIR_DUP] Duplicate triggerZone entityGuid '{guid}'.");
            list.Add(new BehaviorTriggerZone(guid, center, halfExtents, layerMask.Value, tagId.Value));
            idx++;
        }
        return list;
    }

    private static List<BehaviorObservedEntity> ReadObservedEntities(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new InvalidDataException("[BIR_JSON] 'observedEntities' must be an array.");
        var list = new List<BehaviorObservedEntity>();
        var seenGuids = new HashSet<string>(StringComparer.Ordinal);
        int idx = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
                throw new InvalidDataException($"[BIR_JSON] observedEntities[{idx}] must be an object.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? guid = null, activeVar = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string k = reader.GetString()!;
                if (!seen.Add(k)) throw new InvalidDataException($"[BIR_DUP] Duplicate key '{k}' in observedEntities[{idx}].");
                if (!reader.Read()) throw new InvalidDataException($"[BIR_JSON] Unexpected end of observedEntities[{idx}].");
                switch (k)
                {
                    case "entityGuid": guid = ParseLowerGuid(ReadRequiredString(ref reader, $"observedEntities[{idx}].entityGuid"), $"observedEntities[{idx}].entityGuid"); break;
                    case "activeIfVarPositive": activeVar = reader.TokenType == JsonTokenType.Null ? null : ReadRequiredString(ref reader, $"observedEntities[{idx}].activeIfVarPositive"); break;
                    default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown field '{k}' in observedEntities[{idx}].");
                }
            }
            if (guid is null)
                throw new InvalidDataException($"[BIR_MISSING] observedEntities[{idx}] requires 'entityGuid'.");
            if (!seenGuids.Add(guid))
                throw new InvalidDataException($"[BIR_DUP] Duplicate observedEntity entityGuid '{guid}'.");
            list.Add(new BehaviorObservedEntity(guid, activeVar));
            idx++;
        }
        if (list.Count == 0)
            throw new InvalidDataException("[BIR_MISSING] 'observedEntities' must declare at least one entity.");
        return list;
    }

    private static void EnsureNoTrailingTokens(ref Utf8JsonReader reader)
    {
        try
        {
            if (reader.Read())
                throw new InvalidDataException("[BIR_TRAILING] Unexpected trailing JSON content after Behavior IR root object.");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("[BIR_TRAILING] Unexpected trailing JSON content after Behavior IR root object.");
        }
    }

    private static void ValidateIdentifier(string s, string field)
    {
        if (!IdentifierPattern.IsMatch(s))
            throw new InvalidDataException($"[BIR_RANGE] Identifier '{s}' at '{field}' must match [A-Za-z][A-Za-z0-9_]{{0,63}}.");
    }

    private static string ParseLowerGuid(string raw, string field)
    {
        try
        {
            return EntityGuid.Parse(raw).ToString().ToLowerInvariant();
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"[BIR_GUID] Invalid GUID '{raw}' at '{field}': {ex.Message}");
        }
    }

    private static string ReadRequiredString(ref Utf8JsonReader reader, string field)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new InvalidDataException($"[BIR_JSON] '{field}' must be a string.");
        string? s = reader.GetString();
        if (string.IsNullOrWhiteSpace(s))
            throw new InvalidDataException($"[BIR_RANGE] '{field}' must be a non-empty string.");
        return s;
    }

    private static int ReadInt32Range(ref Utf8JsonReader reader, string field, int min, int max)
    {
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out int v) || v < min || v > max)
            throw new InvalidDataException($"[BIR_RANGE] '{field}' must be an integer in [{min}, {max}].");
        return v;
    }

    private static uint ReadUInt32Range(ref Utf8JsonReader reader, string field, uint min, uint max)
    {
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetUInt32(out uint v) || v < min || v > max)
            throw new InvalidDataException($"[BIR_RANGE] '{field}' must be an unsigned integer in [{min}, {max}].");
        return v;
    }

    private static ulong ReadUlongRange(ref Utf8JsonReader reader, string field, ulong min, ulong max)
    {
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetUInt64(out ulong v) || v < min || v > max)
            throw new InvalidDataException($"[BIR_RANGE] '{field}' must be an integer in [{min}, {max}].");
        return v;
    }

    private static long ReadSafeInt64(ref Utf8JsonReader reader, string field)
    {
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out long v))
            throw new InvalidDataException($"[BIR_RANGE] '{field}' must be an integer.");
        if (v < MinSafeInteger || v > MaxSafeInteger)
            throw new InvalidDataException($"[BIR_RANGE] '{field}' ({v}) exceeds safe integer range [{MinSafeInteger}, {MaxSafeInteger}].");
        return v;
    }

    private static long ReadNonNegInt64(ref Utf8JsonReader reader, string field)
    {
        long v = ReadSafeInt64(ref reader, field);
        if (v < 0) throw new InvalidDataException($"[BIR_RANGE] '{field}' must be >= 0.");
        return v;
    }

    private static double ReadFiniteDouble(ref Utf8JsonReader reader, string field)
    {
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetDouble(out double d) || !double.IsFinite(d))
            throw new InvalidDataException($"[BIR_RANGE] '{field}' must be a finite number.");
        return d;
    }

    private static List<double> ReadFiniteDoubleArray(ref Utf8JsonReader reader, string field)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new InvalidDataException($"[BIR_JSON] '{field}' must be a number array.");
        var list = new List<double>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            list.Add(ReadFiniteDouble(ref reader, field));
        return list;
    }

    private static double[] ReadVec3(ref Utf8JsonReader reader, string field)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new InvalidDataException($"[BIR_JSON] '{field}' must be a 3-number array.");
        var arr = new double[3];
        int i = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (i >= 3) throw new InvalidDataException($"[BIR_RANGE] '{field}' must contain exactly 3 finite numbers.");
            arr[i++] = ReadFiniteDouble(ref reader, field);
        }
        if (i != 3) throw new InvalidDataException($"[BIR_RANGE] '{field}' must contain exactly 3 finite numbers.");
        return arr;
    }

    private static List<int> ReadUniqueIntArray(ref Utf8JsonReader reader, string field)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new InvalidDataException($"[BIR_JSON] '{field}' must be an integer array.");
        var list = new List<int>();
        var seen = new HashSet<int>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out int v))
                throw new InvalidDataException($"[BIR_RANGE] '{field}' elements must be integers.");
            if (!seen.Add(v))
                throw new InvalidDataException($"[BIR_DUP] Duplicate value {v} in '{field}'.");
            list.Add(v);
        }
        return list;
    }

    private static List<string> ReadStringArray(ref Utf8JsonReader reader, string field)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new InvalidDataException($"[BIR_JSON] '{field}' must be a string array.");
        var list = new List<string>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            list.Add(ReadRequiredString(ref reader, field));
        return list;
    }

    private static ReadOnlySpan<byte> StripUtf8Bom(ReadOnlySpan<byte> utf8) =>
        utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF ? utf8[3..] : utf8;
}
