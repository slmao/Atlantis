using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Atlantis.Gameplay;

namespace Atlantis.Rules.Core;

// Strict Utf8JsonReader codec validating atlantis.behavior_ir/1 & /2 with deterministic UpgradeV1ToV2 (Specs 0368 / 0375).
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
        ReadOnlySpan<byte> span = StripUtf8Bom(utf8);
        string sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(span).Replace("\r\n", "\n")))).ToLowerInvariant();
        var reader = new Utf8JsonReader(span, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("[BIR_JSON] Behavior IR root must be a JSON object.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? schema = null, breachMode = null, mode = null;
        int? version = null, tickRateHz = null;
        ulong? totalTicks = null, cpInterval = null;
        Dictionary<string, BehaviorVariableDef>? variables = null;
        BehaviorActorSpawnRule? actorSpawn = null;
        List<BehaviorEmitterRule>? emitters = null;
        List<BehaviorActionRule>? actions = null;
        Dictionary<string, BehaviorPolicyDriver>? policies = null;
        List<BehaviorTriggerZone>? triggerZones = null;
        List<BehaviorObservedEntity>? observed = null;
        BehaviorRngConfig? rng = null;
        Dictionary<string, BehaviorActorTypeDef>? actorTypes = null;
        BehaviorPresentationDef? presentation = null;
        List<BehaviorInputBinding>? inputBindings = null;
        GridLayoutDef? grid = null;
        GridPlayerMotorDef? player = null;
        GridProjectilesDef? projectiles = null;
        Dictionary<string, GridEnemyTypeDef>? enemyTypes = null;
        GridWaveDirectorDef? waveDirector = null;
        GridLifecycleDef? lifecycle = null;
        GridTouchStickDef? touchStick = null;
        GridHudDef? gridHud = null;
        Dictionary<string, GridEventFeedbackDef>? gridEventFeedback = null;
        List<BehaviorRuleAssertionDef>? ruleAssertions = null;
        bool hasV2Fields = false;
        bool hasV3Fields = false;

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
                case "version": version = ReadInt32Range(ref reader, prop, 1, 3); break;
                case "mode":
                    hasV3Fields = true;
                    mode = ReadRequiredString(ref reader, prop);
                    break;
                case "tickRateHz": tickRateHz = ReadInt32Range(ref reader, prop, 1, 1000); break;
                case "totalTicks": totalTicks = ReadUlongRange(ref reader, prop, 1UL, MaxValidTick); break;
                case "maxTicks":
                    hasV3Fields = true;
                    totalTicks = ReadUlongRange(ref reader, prop, 1UL, MaxValidTick);
                    break;
                case "checkpointIntervalTicks": cpInterval = ReadUlongRange(ref reader, prop, 1UL, MaxValidTick); break;
                case "variables": variables = ReadVariables(ref reader); break;
                case "actorSpawn": actorSpawn = ReadActorSpawn(ref reader); break;
                case "emitters": emitters = ReadEmitters(ref reader); break;
                case "actions": actions = ReadActions(ref reader); break;
                case "policies": policies = ReadPolicies(ref reader); break;
                case "triggerZones": triggerZones = ReadTriggerZones(ref reader); break;
                case "observedEntities": observed = ReadObservedEntities(ref reader); break;
                case "breachMode":
                    hasV2Fields = true;
                    breachMode = ReadRequiredString(ref reader, prop);
                    if (breachMode is not ("goalX" or "enterZone"))
                        throw new InvalidDataException($"[BIR_RANGE] breachMode must be 'goalX' or 'enterZone', got '{breachMode}'.");
                    break;
                case "rng":
                    hasV2Fields = true;
                    rng = reader.TokenType == JsonTokenType.Null ? null : ReadRngConfig(ref reader);
                    break;
                case "actorTypes":
                    hasV2Fields = true;
                    actorTypes = reader.TokenType == JsonTokenType.Null ? null : ReadActorTypes(ref reader);
                    break;
                case "presentation":
                    hasV2Fields = true;
                    if (reader.TokenType == JsonTokenType.Null)
                        presentation = null;
                    else
                        (presentation, gridHud, gridEventFeedback) = ReadPresentationEx(ref reader, ref hasV3Fields);
                    break;
                case "inputBindings":
                    hasV2Fields = true;
                    inputBindings = reader.TokenType == JsonTokenType.Null ? null : ReadInputBindings(ref reader, ref hasV3Fields);
                    break;
                case "grid":
                    hasV3Fields = true;
                    grid = ReadGridLayout(ref reader);
                    break;
                case "player":
                    hasV3Fields = true;
                    player = ReadGridPlayer(ref reader);
                    break;
                case "projectiles":
                    hasV3Fields = true;
                    projectiles = ReadGridProjectiles(ref reader);
                    break;
                case "enemyTypes":
                    hasV3Fields = true;
                    enemyTypes = ReadGridEnemyTypes(ref reader);
                    break;
                case "waveDirector":
                    hasV3Fields = true;
                    waveDirector = ReadGridWaveDirector(ref reader);
                    break;
                case "lifecycle":
                    hasV3Fields = true;
                    lifecycle = reader.TokenType == JsonTokenType.Null ? null : ReadGridLifecycle(ref reader);
                    break;
                case "touchStick":
                    hasV3Fields = true;
                    touchStick = reader.TokenType == JsonTokenType.Null ? null : ReadGridTouchStick(ref reader);
                    break;
                case "ruleAssertions":
                    hasV3Fields = true;
                    ruleAssertions = reader.TokenType == JsonTokenType.Null ? null : ReadRuleAssertions(ref reader);
                    break;
                default:
                    throw new InvalidDataException($"[BIR_UNKNOWN] Unknown Behavior IR root field '{prop}'.");
            }
        }

        EnsureNoTrailingTokens(ref reader);
        bool isV1 = schema == BehaviorIrDocument.SchemaId && version == 1;
        bool isV2 = schema == BehaviorIrDocument.SchemaIdV2 && version == 2;
        bool isV3 = schema == BehaviorIrDocument.SchemaIdV3 && version == 3;
        if (!isV1 && !isV2 && !isV3)
            throw new InvalidDataException($"[BIR_SCHEMA] Expected '{BehaviorIrDocument.SchemaId}' v1, '{BehaviorIrDocument.SchemaIdV2}' v2, or '{BehaviorIrDocument.SchemaIdV3}' v3, got '{schema}' v{version}.");
        if (isV1 && (hasV2Fields || hasV3Fields))
            throw new InvalidDataException("[BIR_SCHEMA] Behavior IR v1 documents must not contain v2/v3-only fields.");
        if (isV2 && hasV3Fields)
            throw new InvalidDataException("[BIR_SCHEMA] Behavior IR v2 documents must not contain v3-only fields.");

        if (isV3)
        {
            if (mode != "gridAction")
                throw new InvalidDataException($"[BIR_V3_INVALID_MODE] Behavior IR v3 requires mode='gridAction', got '{mode}'.");
            if (!tickRateHz.HasValue || !totalTicks.HasValue || !cpInterval.HasValue
                || grid is null || player is null || projectiles is null || enemyTypes is null || waveDirector is null || policies is null)
                throw new InvalidDataException("[BIR_MISSING] Behavior IR v3 (gridAction) is missing one or more required root fields.");
            if (cpInterval.Value > totalTicks.Value)
                throw new InvalidDataException($"[BIR_RANGE] checkpointIntervalTicks ({cpInterval.Value}) exceeds maxTicks ({totalTicks.Value}).");

            var gridAction = new GridActionConfig(
                grid, player, projectiles, enemyTypes, waveDirector,
                lifecycle ?? new GridLifecycleDef(),
                touchStick, gridHud, gridEventFeedback, ruleAssertions);
            GridActionValidator.Validate(gridAction);

            var emptySpawn = new BehaviorActorSpawnRule(0, 0, Array.Empty<double>(), 0, "maxHp", "reward", "", "", "", "", "", 0);
            return new BehaviorIrDocument(
                schema!, 3, tickRateHz.Value, totalTicks.Value, cpInterval.Value,
                variables ?? new Dictionary<string, BehaviorVariableDef>(StringComparer.Ordinal),
                emptySpawn,
                Array.Empty<BehaviorEmitterRule>(),
                Array.Empty<BehaviorActionRule>(),
                policies,
                Array.Empty<BehaviorTriggerZone>(),
                observed ?? new List<BehaviorObservedEntity>(),
                sha,
                "goalX",
                rng,
                null,
                presentation,
                inputBindings,
                "gridAction",
                gridAction);
        }

        if (!tickRateHz.HasValue || !totalTicks.HasValue || !cpInterval.HasValue
            || variables is null || actorSpawn is null || emitters is null || actions is null || policies is null || observed is null)
            throw new InvalidDataException("[BIR_MISSING] Behavior IR is missing one or more required root fields.");
        if (cpInterval.Value > totalTicks.Value)
            throw new InvalidDataException($"[BIR_RANGE] checkpointIntervalTicks ({cpInterval.Value}) exceeds totalTicks ({totalTicks.Value}).");
        if (policies.Values.Any(static p => p.Mode == "inputStream"))
            throw new InvalidDataException("[BIR_SCHEMA] Policy mode 'inputStream' requires atlantis.behavior_ir/3.");

        triggerZones ??= new List<BehaviorTriggerZone>();
        if (isV1 && triggerZones.Any(static z => z.ZoneId is not null || z.TriggerKind != "passive" || z.Priority != 0 || z.OneShot || z.OnEnterIncrementVar is not null || z.OnEnterAddVar is not null || z.OnEnterDelta != 0L))
            throw new InvalidDataException("[BIR_SCHEMA] Behavior IR v1 triggerZones must not contain v2-only fields.");

        string effectiveBreachMode = breachMode ?? "goalX";
        ValidateCrossReferences(variables, actorSpawn, emitters, actions, policies, observed, triggerZones, effectiveBreachMode, presentation, inputBindings, isV2);

        return new BehaviorIrDocument(
            schema!, version!.Value, tickRateHz.Value, totalTicks.Value, cpInterval.Value,
            variables, actorSpawn, emitters, actions, policies, triggerZones, observed, sha,
            effectiveBreachMode, rng, actorTypes, presentation, inputBindings);
    }

    // Deterministically upgrades an atlantis.behavior_ir/1 document into an equivalent atlantis.behavior_ir/2 document (Spec 0375 R2).
    public static BehaviorIrDocument UpgradeV1ToV2(BehaviorIrDocument v1)
    {
        if (v1.Version == 2 && v1.Schema == BehaviorIrDocument.SchemaIdV2) return v1;
        var upgradedZones = new List<BehaviorTriggerZone>(v1.TriggerZones.Count);
        for (int i = 0; i < v1.TriggerZones.Count; ++i)
        {
            BehaviorTriggerZone z = v1.TriggerZones[i];
            upgradedZones.Add(z with { ZoneId = z.ZoneId ?? $"zone_{i}", TriggerKind = "passive" });
        }
        var upgraded = v1 with
        {
            Schema = BehaviorIrDocument.SchemaIdV2,
            Version = 2,
            TriggerZones = upgradedZones,
            BreachMode = "goalX",
        };
        string json = Serialize(upgraded);
        return Parse(Encoding.UTF8.GetBytes(json));
    }

    public static string Serialize(BehaviorIrDocument doc)
    {
        if (doc.IsGridAction) return SerializeGridAction(doc);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("schema", doc.Schema);
            w.WriteNumber("version", doc.Version);
            w.WriteNumber("tickRateHz", doc.TickRateHz);
            w.WriteNumber("totalTicks", doc.TotalTicks);
            w.WriteNumber("checkpointIntervalTicks", doc.CheckpointIntervalTicks);
            if (doc.Version == 2) w.WriteString("breachMode", doc.BreachMode);
            if (doc.Version == 2 && doc.Rng is not null)
            {
                w.WriteStartObject("rng");
                w.WriteString("algorithm", doc.Rng.Algorithm);
                w.WriteNumber("seed", doc.Rng.Seed);
                w.WriteEndObject();
            }
            w.WriteStartObject("variables");
            foreach (var kv in doc.Variables.OrderBy(static x => x.Key, StringComparer.Ordinal))
            {
                w.WriteStartObject(kv.Key);
                w.WriteNumber("initial", kv.Value.Initial);
                if (kv.Value.Min.HasValue) w.WriteNumber("min", kv.Value.Min.Value);
                if (kv.Value.Max.HasValue) w.WriteNumber("max", kv.Value.Max.Value);
                w.WriteEndObject();
            }
            w.WriteEndObject();
            if (doc.Version == 2 && doc.ActorTypes is not null)
            {
                w.WriteStartObject("actorTypes");
                foreach (var kv in doc.ActorTypes.OrderBy(static x => x.Key, StringComparer.Ordinal))
                {
                    w.WriteStartObject(kv.Key);
                    w.WriteNumber("hpScale", kv.Value.HpScale);
                    w.WriteNumber("speedScale", kv.Value.SpeedScale);
                    w.WriteNumber("rewardScale", kv.Value.RewardScale);
                    if (kv.Value.PresentationKey is not null) w.WriteString("presentationKey", kv.Value.PresentationKey);
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }
            w.WriteStartObject("actorSpawn");
            w.WriteNumber("spawnX", doc.ActorSpawn.SpawnX);
            w.WriteNumber("spawnY", doc.ActorSpawn.SpawnY);
            w.WriteStartArray("laneZ");
            foreach (double z in doc.ActorSpawn.LaneZ) w.WriteNumberValue(z);
            w.WriteEndArray();
            w.WriteNumber("goalX", doc.ActorSpawn.GoalX);
            w.WriteString("actorHpField", doc.ActorSpawn.ActorHpField);
            w.WriteString("actorRewardField", doc.ActorSpawn.ActorRewardField);
            w.WriteString("onSpawnIncrementVar", doc.ActorSpawn.OnSpawnIncrementVar);
            w.WriteString("onClearIncrementVar", doc.ActorSpawn.OnClearIncrementVar);
            w.WriteString("onClearAddRewardVar", doc.ActorSpawn.OnClearAddRewardVar);
            w.WriteString("onBreachIncrementVar", doc.ActorSpawn.OnBreachIncrementVar);
            w.WriteString("onBreachDecrementVar", doc.ActorSpawn.OnBreachDecrementVar);
            w.WriteNumber("onBreachPenalty", doc.ActorSpawn.OnBreachPenalty);
            w.WriteEndObject();
            w.WriteStartArray("emitters");
            foreach (BehaviorEmitterRule e in doc.Emitters)
            {
                w.WriteStartObject();
                w.WriteString("entityGuid", e.EntityGuid);
                w.WriteNumber("intervalTicks", e.IntervalTicks);
                w.WriteNumber("damage", e.Damage);
                w.WriteStartArray("preferredLanes");
                foreach (int lane in e.PreferredLanes) w.WriteNumberValue(lane);
                w.WriteEndArray();
                if (e.MaxRange.HasValue) w.WriteNumber("maxRange", e.MaxRange.Value);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("actions");
            foreach (BehaviorActionRule a in doc.Actions)
            {
                w.WriteStartObject();
                w.WriteString("id", a.Id);
                w.WriteString("entityGuid", a.EntityGuid);
                w.WriteNumber("radius", a.Radius);
                w.WriteNumber("damage", a.Damage);
                w.WriteNumber("cooldownTicks", a.CooldownTicks);
                w.WriteNumber("initialDelayTicks", a.InitialDelayTicks);
                w.WriteString("keyHint", a.KeyHint);
                if (a.IncrementVar is not null) w.WriteString("incrementVar", a.IncrementVar);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartObject("policies");
            foreach (var kv in doc.Policies.OrderBy(static x => x.Key, StringComparer.Ordinal))
            {
                w.WriteStartObject(kv.Key);
                w.WriteString("mode", kv.Value.Mode);
                if (kv.Value.Action is not null) w.WriteString("action", kv.Value.Action);
                if (kv.Value.Actions is not null)
                {
                    w.WriteStartArray("actions");
                    foreach (string aid in kv.Value.Actions) w.WriteStringValue(aid);
                    w.WriteEndArray();
                }
                w.WriteEndObject();
            }
            w.WriteEndObject();
            w.WriteStartArray("triggerZones");
            foreach (BehaviorTriggerZone tz in doc.TriggerZones)
            {
                w.WriteStartObject();
                if (doc.Version == 2 && tz.ZoneId is not null) w.WriteString("zoneId", tz.ZoneId);
                w.WriteString("entityGuid", tz.EntityGuid);
                w.WriteStartArray("localCenter"); foreach (double v in tz.LocalCenter) w.WriteNumberValue(v); w.WriteEndArray();
                w.WriteStartArray("localHalfExtents"); foreach (double v in tz.LocalHalfExtents) w.WriteNumberValue(v); w.WriteEndArray();
                w.WriteNumber("layerMask", tz.LayerMask);
                w.WriteNumber("tagId", tz.TagId);
                if (doc.Version == 2)
                {
                    w.WriteString("triggerKind", tz.TriggerKind);
                    w.WriteNumber("priority", tz.Priority);
                    w.WriteBoolean("oneShot", tz.OneShot);
                    if (tz.OnEnterIncrementVar is not null) w.WriteString("onEnterIncrementVar", tz.OnEnterIncrementVar);
                    if (tz.OnEnterAddVar is not null) w.WriteString("onEnterAddVar", tz.OnEnterAddVar);
                    if (tz.OnEnterDelta != 0L) w.WriteNumber("onEnterDelta", tz.OnEnterDelta);
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("observedEntities");
            foreach (BehaviorObservedEntity o in doc.ObservedEntities)
            {
                w.WriteStartObject();
                w.WriteString("entityGuid", o.EntityGuid);
                if (o.ActiveIfVarPositive is not null) w.WriteString("activeIfVarPositive", o.ActiveIfVarPositive);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            if (doc.Version == 2 && doc.Presentation is not null)
            {
                w.WriteStartObject("presentation");
                w.WriteStartObject("actorMeshes");
                foreach (var kv in doc.Presentation.ActorMeshes.OrderBy(static x => x.Key, StringComparer.Ordinal))
                    w.WriteString(kv.Key, kv.Value);
                w.WriteEndObject();
                w.WriteStartArray("hudCounters");
                foreach (string hc in doc.Presentation.HudCounters) w.WriteStringValue(hc);
                w.WriteEndArray();
                if (doc.Presentation.HitVfxId is not null) w.WriteString("hitVfxId", doc.Presentation.HitVfxId);
                if (doc.Presentation.HitAudioId is not null) w.WriteString("hitAudioId", doc.Presentation.HitAudioId);
                w.WriteEndObject();
            }
            if (doc.Version == 2 && doc.InputBindings is not null)
            {
                w.WriteStartArray("inputBindings");
                foreach (BehaviorInputBinding ib in doc.InputBindings)
                {
                    w.WriteStartObject();
                    w.WriteString("actionId", ib.ActionId);
                    w.WriteStartArray("keyHints");
                    foreach (string kh in ib.KeyHints) w.WriteStringValue(kh);
                    w.WriteEndArray();
                    if (ib.TouchZone is not null) w.WriteString("touchZone", ib.TouchZone);
                    if (ib.PointerButton is not null) w.WriteString("pointerButton", ib.PointerButton);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray()).Replace("\r\n", "\n") + "\n";
    }

    private static void ValidateCrossReferences(
        Dictionary<string, BehaviorVariableDef> vars,
        BehaviorActorSpawnRule spawn,
        List<BehaviorEmitterRule> emitters,
        List<BehaviorActionRule> actions,
        Dictionary<string, BehaviorPolicyDriver> policies,
        List<BehaviorObservedEntity> observed,
        List<BehaviorTriggerZone> triggerZones,
        string breachMode,
        BehaviorPresentationDef? presentation,
        List<BehaviorInputBinding>? inputBindings,
        bool isV2)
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

        if (isV2)
        {
            var seenZoneIds = new HashSet<string>(StringComparer.Ordinal);
            bool hasBreachZone = false;
            for (int i = 0; i < triggerZones.Count; ++i)
            {
                BehaviorTriggerZone tz = triggerZones[i];
                string zid = tz.ZoneId ?? throw new InvalidDataException($"[BIR_MISSING] v2 triggerZones[{i}] requires 'zoneId'.");
                if (!seenZoneIds.Add(zid))
                    throw new InvalidDataException($"[BIR_DUP] Duplicate triggerZone zoneId '{zid}'.");
                if (tz.TriggerKind == "breach") hasBreachZone = true;
                if (tz.OnEnterIncrementVar is not null) RequireVar(vars, tz.OnEnterIncrementVar, $"triggerZones[{i}].onEnterIncrementVar");
                if (tz.OnEnterAddVar is not null) RequireVar(vars, tz.OnEnterAddVar, $"triggerZones[{i}].onEnterAddVar");
            }
            if (breachMode == "enterZone" && !hasBreachZone)
                throw new InvalidDataException("[BIR_REF] breachMode 'enterZone' requires at least one triggerZone with triggerKind='breach'.");

            if (presentation is not null)
            {
                foreach (string hc in presentation.HudCounters)
                    RequireVar(vars, hc, "presentation.hudCounters");
            }
            if (inputBindings is not null)
            {
                for (int i = 0; i < inputBindings.Count; ++i)
                {
                    if (!actionIds.Contains(inputBindings[i].ActionId))
                        throw new InvalidDataException($"[BIR_REF] inputBindings[{i}] references unknown action '{inputBindings[i].ActionId}'.");
                }
            }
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
            string? mode = null, action = null, inputStream = null;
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
                    case "inputStream": inputStream = ReadRequiredString(ref reader, $"policies.{name}.inputStream"); break;
                    default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown policy field '{k}' in '{name}'.");
                }
            }
            switch (mode)
            {
                case "none":
                    if (action is not null || actions is not null || inputStream is not null)
                        throw new InvalidDataException($"[BIR_JSON] Policy '{name}' with mode 'none' must not specify action(s) or inputStream.");
                    break;
                case "repeat":
                    if (action is null || actions is not null || inputStream is not null)
                        throw new InvalidDataException($"[BIR_MISSING] Policy '{name}' with mode 'repeat' requires 'action' only.");
                    break;
                case "alternate":
                    if (actions is null || actions.Count == 0 || action is not null || inputStream is not null)
                        throw new InvalidDataException($"[BIR_MISSING] Policy '{name}' with mode 'alternate' requires non-empty 'actions' only.");
                    break;
                case "inputStream":
                    if (inputStream is null || action is not null || actions is not null)
                        throw new InvalidDataException($"[BIR_MISSING] Policy '{name}' with mode 'inputStream' requires 'inputStream' only.");
                    break;
                default:
                    throw new InvalidDataException($"[BIR_RANGE] Policy '{name}' mode must be 'none', 'repeat', 'alternate', or 'inputStream', got '{mode}'.");
            }
            map[name] = new BehaviorPolicyDriver(mode, action, actions, inputStream);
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
            string? guid = null, zoneId = null, triggerKind = null, onEnterInc = null, onEnterAdd = null;
            double[]? center = null, halfExtents = null;
            uint? layerMask = null, tagId = null;
            int priority = 0;
            bool oneShot = false;
            long onEnterDelta = 0L;

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string k = reader.GetString()!;
                if (!seen.Add(k)) throw new InvalidDataException($"[BIR_DUP] Duplicate key '{k}' in triggerZones[{idx}].");
                if (!reader.Read()) throw new InvalidDataException($"[BIR_JSON] Unexpected end of triggerZones[{idx}].");
                switch (k)
                {
                    case "zoneId":
                        zoneId = ReadRequiredString(ref reader, $"triggerZones[{idx}].zoneId");
                        ValidateIdentifier(zoneId, $"triggerZones[{idx}].zoneId");
                        break;
                    case "entityGuid": guid = ParseLowerGuid(ReadRequiredString(ref reader, $"triggerZones[{idx}].entityGuid"), $"triggerZones[{idx}].entityGuid"); break;
                    case "localCenter": center = ReadVec3(ref reader, $"triggerZones[{idx}].localCenter"); break;
                    case "localHalfExtents":
                        halfExtents = ReadVec3(ref reader, $"triggerZones[{idx}].localHalfExtents");
                        if (halfExtents[0] <= 0.0 || halfExtents[1] <= 0.0 || halfExtents[2] <= 0.0)
                            throw new InvalidDataException($"[BIR_RANGE] triggerZones[{idx}].localHalfExtents components must be > 0.");
                        break;
                    case "layerMask": layerMask = ReadUInt32Range(ref reader, $"triggerZones[{idx}].layerMask", 1u, uint.MaxValue); break;
                    case "tagId": tagId = ReadUInt32Range(ref reader, $"triggerZones[{idx}].tagId", 0u, uint.MaxValue); break;
                    case "triggerKind":
                        triggerKind = ReadRequiredString(ref reader, $"triggerZones[{idx}].triggerKind");
                        if (triggerKind is not ("passive" or "breach" or "bonus"))
                            throw new InvalidDataException($"[BIR_RANGE] triggerZones[{idx}].triggerKind must be 'passive', 'breach', or 'bonus'.");
                        break;
                    case "priority": priority = ReadInt32Range(ref reader, $"triggerZones[{idx}].priority", -1_000_000, 1_000_000); break;
                    case "oneShot":
                        if (reader.TokenType is not (JsonTokenType.True or JsonTokenType.False))
                            throw new InvalidDataException($"[BIR_JSON] triggerZones[{idx}].oneShot must be boolean.");
                        oneShot = reader.GetBoolean();
                        break;
                    case "onEnterIncrementVar": onEnterInc = reader.TokenType == JsonTokenType.Null ? null : ReadRequiredString(ref reader, $"triggerZones[{idx}].onEnterIncrementVar"); break;
                    case "onEnterAddVar": onEnterAdd = reader.TokenType == JsonTokenType.Null ? null : ReadRequiredString(ref reader, $"triggerZones[{idx}].onEnterAddVar"); break;
                    case "onEnterDelta": onEnterDelta = ReadSafeInt64(ref reader, $"triggerZones[{idx}].onEnterDelta"); break;
                    default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown field '{k}' in triggerZones[{idx}].");
                }
            }
            if (guid is null || center is null || halfExtents is null || !layerMask.HasValue || !tagId.HasValue)
                throw new InvalidDataException($"[BIR_MISSING] triggerZones[{idx}] is missing required fields.");
            if (zoneId is null && !seenGuids.Add(guid))
                throw new InvalidDataException($"[BIR_DUP] Duplicate triggerZone entityGuid '{guid}'.");
            list.Add(new BehaviorTriggerZone(guid, center, halfExtents, layerMask.Value, tagId.Value,
                zoneId, triggerKind ?? "passive", priority, oneShot, onEnterInc, onEnterAdd, onEnterDelta));
            idx++;
        }
        return list;
    }

    private static BehaviorRngConfig ReadRngConfig(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("[BIR_JSON] 'rng' must be an object.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? alg = null;
        ulong? seed = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string k = reader.GetString()!;
            if (!seen.Add(k)) throw new InvalidDataException($"[BIR_DUP] Duplicate rng key '{k}'.");
            if (!reader.Read()) throw new InvalidDataException("[BIR_JSON] Unexpected end of rng.");
            switch (k)
            {
                case "algorithm":
                    alg = ReadRequiredString(ref reader, "rng.algorithm");
                    if (alg != "xorshift64star")
                        throw new InvalidDataException($"[BIR_RANGE] Unsupported rng.algorithm '{alg}' (expected 'xorshift64star').");
                    break;
                case "seed": seed = ReadUlongRange(ref reader, "rng.seed", 1UL, (ulong)MaxSafeInteger); break;
                default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown rng field '{k}'.");
            }
        }
        if (alg is null || !seed.HasValue)
            throw new InvalidDataException("[BIR_MISSING] rng requires algorithm and non-zero seed.");
        return new BehaviorRngConfig(alg, seed.Value);
    }

    private static Dictionary<string, BehaviorActorTypeDef> ReadActorTypes(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("[BIR_JSON] 'actorTypes' must be an object.");
        var map = new Dictionary<string, BehaviorActorTypeDef>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string id = reader.GetString()!;
            ValidateIdentifier(id, "actorTypes");
            if (map.ContainsKey(id)) throw new InvalidDataException($"[BIR_DUP] Duplicate actorType '{id}'.");
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                throw new InvalidDataException($"[BIR_JSON] actorTypes.{id} must be an object.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            double hpScale = 1.0, speedScale = 1.0, rewardScale = 1.0;
            string? presKey = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string k = reader.GetString()!;
                if (!seen.Add(k)) throw new InvalidDataException($"[BIR_DUP] Duplicate key '{k}' in actorTypes.{id}.");
                if (!reader.Read()) throw new InvalidDataException($"[BIR_JSON] Unexpected end of actorTypes.{id}.");
                switch (k)
                {
                    case "hpScale": hpScale = ReadPositiveFiniteDouble(ref reader, $"actorTypes.{id}.hpScale"); break;
                    case "speedScale": speedScale = ReadPositiveFiniteDouble(ref reader, $"actorTypes.{id}.speedScale"); break;
                    case "rewardScale":
                        rewardScale = ReadFiniteDouble(ref reader, $"actorTypes.{id}.rewardScale");
                        if (rewardScale < 0.0) throw new InvalidDataException($"[BIR_RANGE] actorTypes.{id}.rewardScale must be >= 0.");
                        break;
                    case "presentationKey": presKey = reader.TokenType == JsonTokenType.Null ? null : ReadRequiredString(ref reader, $"actorTypes.{id}.presentationKey"); break;
                    default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown field '{k}' in actorTypes.{id}.");
                }
            }
            map[id] = new BehaviorActorTypeDef(hpScale, speedScale, rewardScale, presKey);
        }
        return map;
    }

    private static (BehaviorPresentationDef Pres, GridHudDef? Hud, Dictionary<string, GridEventFeedbackDef>? Events) ReadPresentationEx(ref Utf8JsonReader reader, ref bool hasV3Fields)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("[BIR_JSON] 'presentation' must be an object.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, string>? meshes = null;
        List<string>? hudCounters = null;
        string? hitVfx = null, hitAudio = null;
        GridHudDef? hud = null;
        Dictionary<string, GridEventFeedbackDef>? events = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string k = reader.GetString()!;
            if (!seen.Add(k)) throw new InvalidDataException($"[BIR_DUP] Duplicate presentation key '{k}'.");
            if (!reader.Read()) throw new InvalidDataException("[BIR_JSON] Unexpected end of presentation.");
            switch (k)
            {
                case "actorMeshes": meshes = ReadStringMap(ref reader, "presentation.actorMeshes"); break;
                case "hudCounters": hudCounters = ReadStringArray(ref reader, "presentation.hudCounters"); break;
                case "hitVfxId": hitVfx = reader.TokenType == JsonTokenType.Null ? null : ReadRequiredString(ref reader, "presentation.hitVfxId"); break;
                case "hitAudioId": hitAudio = reader.TokenType == JsonTokenType.Null ? null : ReadRequiredString(ref reader, "presentation.hitAudioId"); break;
                case "hud": hasV3Fields = true; hud = reader.TokenType == JsonTokenType.Null ? null : ReadGridHud(ref reader); break;
                case "events": hasV3Fields = true; events = reader.TokenType == JsonTokenType.Null ? null : ReadGridEventFeedbackMap(ref reader); break;
                default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown presentation field '{k}'.");
            }
        }
        return (new BehaviorPresentationDef(meshes ?? new Dictionary<string, string>(StringComparer.Ordinal), hudCounters ?? new List<string>(), hitVfx, hitAudio), hud, events);
    }

    private static List<BehaviorInputBinding> ReadInputBindings(ref Utf8JsonReader reader, ref bool hasV3Fields)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new InvalidDataException("[BIR_JSON] 'inputBindings' must be an array.");
        var list = new List<BehaviorInputBinding>();
        int idx = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
                throw new InvalidDataException($"[BIR_JSON] inputBindings[{idx}] must be an object.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? actionId = null, touchZone = null, pointerBtn = null, kind = null;
            List<string>? keyHints = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string k = reader.GetString()!;
                if (!seen.Add(k)) throw new InvalidDataException($"[BIR_DUP] Duplicate key '{k}' in inputBindings[{idx}].");
                if (!reader.Read()) throw new InvalidDataException($"[BIR_JSON] Unexpected end of inputBindings[{idx}].");
                switch (k)
                {
                    case "actionId": actionId = ReadRequiredString(ref reader, $"inputBindings[{idx}].actionId"); break;
                    case "keyHints": keyHints = ReadStringArray(ref reader, $"inputBindings[{idx}].keyHints"); break;
                    case "touchZone": touchZone = reader.TokenType == JsonTokenType.Null ? null : ReadRequiredString(ref reader, $"inputBindings[{idx}].touchZone"); break;
                    case "pointerButton": pointerBtn = reader.TokenType == JsonTokenType.Null ? null : ReadRequiredString(ref reader, $"inputBindings[{idx}].pointerButton"); break;
                    case "kind": hasV3Fields = true; kind = reader.TokenType == JsonTokenType.Null ? null : ReadRequiredString(ref reader, $"inputBindings[{idx}].kind"); break;
                    default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown field '{k}' in inputBindings[{idx}].");
                }
            }
            if (actionId is null || keyHints is null || keyHints.Count == 0)
                throw new InvalidDataException($"[BIR_MISSING] inputBindings[{idx}] requires actionId and non-empty keyHints.");
            list.Add(new BehaviorInputBinding(actionId, keyHints, touchZone, pointerBtn, kind));
            idx++;
        }
        return list;
    }

    private static GridDir ParseGridDir(string raw, string field) => raw switch
    {
        "N" or "North" => GridDir.North,
        "E" or "East" => GridDir.East,
        "S" or "South" => GridDir.South,
        "W" or "West" => GridDir.West,
        _ => throw new InvalidDataException($"[BIR_RANGE] '{field}' must be N/E/S/W, got '{raw}'."),
    };

    private static string FormatGridDir(GridDir d) => d switch
    {
        GridDir.North => "N",
        GridDir.East => "E",
        GridDir.South => "S",
        GridDir.West => "W",
        _ => "N",
    };

    private static GridLayoutDef ReadGridLayout(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("[BIR_JSON] 'grid' must be an object.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int? cols = null, rows = null, unitsPerCell = null;
        double? cellSize = null;
        double[]? originWorld = null;
        var hardRects = new List<GridRectDef>();
        var walls = new List<GridDestructibleWallDef>();
        var lowBarriers = new List<GridCellDef>();
        GridCoreDef? core = null;
        GridSpawnPointDef? spawn = null;
        var entries = new List<GridEntryDef>();

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string k = reader.GetString()!;
            if (!seen.Add(k)) throw new InvalidDataException($"[BIR_DUP] Duplicate key '{k}' in grid.");
            if (!reader.Read()) throw new InvalidDataException($"[BIR_JSON] Unexpected end of grid at '{k}'.");
            switch (k)
            {
                case "cols": cols = ReadInt32Range(ref reader, "grid.cols", 1, 1024); break;
                case "rows": rows = ReadInt32Range(ref reader, "grid.rows", 1, 1024); break;
                case "unitsPerCell": unitsPerCell = ReadInt32Range(ref reader, "grid.unitsPerCell", 1, 100000); break;
                case "cellSize": cellSize = ReadPositiveFiniteDouble(ref reader, "grid.cellSize"); break;
                case "originWorld": originWorld = ReadVec3(ref reader, "grid.originWorld"); break;
                case "hardRects": hardRects = ReadGridRects(ref reader); break;
                case "destructibleWalls": walls = ReadDestructibleWalls(ref reader); break;
                case "lowBarriers": lowBarriers = ReadLowBarriers(ref reader); break;
                case "core": core = ReadGridCore(ref reader); break;
                case "playerSpawn": spawn = ReadGridSpawnPoint(ref reader); break;
                case "entries": entries = ReadGridEntries(ref reader); break;
                default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown grid field '{k}'.");
            }
        }
        if (!cols.HasValue || !rows.HasValue || !unitsPerCell.HasValue || !cellSize.HasValue || originWorld is null || core is null || spawn is null)
            throw new InvalidDataException("[BIR_MISSING] 'grid' is missing required fields.");
        return new GridLayoutDef(cols.Value, rows.Value, unitsPerCell.Value, cellSize.Value, originWorld, hardRects, walls, lowBarriers, core, spawn, entries);
    }

    private static List<GridRectDef> ReadGridRects(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray) throw new InvalidDataException("[BIR_JSON] 'grid.hardRects' must be an array.");
        var list = new List<GridRectDef>();
        int idx = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException($"[BIR_JSON] grid.hardRects[{idx}] must be an object.");
            int? x = null, y = null, w = null, h = null;
            string? meshKey = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string k = reader.GetString()!;
                if (!reader.Read()) throw new InvalidDataException("[BIR_JSON] Unexpected end of hardRect.");
                switch (k)
                {
                    case "x": x = ReadInt32Range(ref reader, $"hardRects[{idx}].x", -1024, 1024); break;
                    case "y": y = ReadInt32Range(ref reader, $"hardRects[{idx}].y", -1024, 1024); break;
                    case "w": w = ReadInt32Range(ref reader, $"hardRects[{idx}].w", 1, 1024); break;
                    case "h": h = ReadInt32Range(ref reader, $"hardRects[{idx}].h", 1, 1024); break;
                    case "meshKey": meshKey = reader.TokenType == JsonTokenType.Null ? null : ReadRequiredString(ref reader, $"hardRects[{idx}].meshKey"); break;
                    default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown hardRect field '{k}'.");
                }
            }
            if (!x.HasValue || !y.HasValue || !w.HasValue || !h.HasValue) throw new InvalidDataException($"[BIR_MISSING] hardRects[{idx}] requires x, y, w, h.");
            list.Add(new GridRectDef(x.Value, y.Value, w.Value, h.Value, meshKey));
            idx++;
        }
        return list;
    }

    private static List<GridDestructibleWallDef> ReadDestructibleWalls(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray) throw new InvalidDataException("[BIR_JSON] 'grid.destructibleWalls' must be an array.");
        var list = new List<GridDestructibleWallDef>();
        int idx = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException($"[BIR_JSON] destructibleWalls[{idx}] must be an object.");
            int? x = null, y = null, hp = null;
            string? id = null, guid = null, meshKey = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string k = reader.GetString()!;
                if (!reader.Read()) throw new InvalidDataException("[BIR_JSON] Unexpected end of destructibleWall.");
                switch (k)
                {
                    case "id": id = reader.TokenType == JsonTokenType.Null ? null : ReadRequiredString(ref reader, $"destructibleWalls[{idx}].id"); break;
                    case "x": x = ReadInt32Range(ref reader, $"destructibleWalls[{idx}].x", -1024, 1024); break;
                    case "y": y = ReadInt32Range(ref reader, $"destructibleWalls[{idx}].y", -1024, 1024); break;
                    case "hp": hp = ReadInt32Range(ref reader, $"destructibleWalls[{idx}].hp", 0, 100000); break;
                    case "entityGuid": guid = reader.TokenType == JsonTokenType.Null ? null : ParseLowerGuid(ReadRequiredString(ref reader, $"destructibleWalls[{idx}].entityGuid"), $"destructibleWalls[{idx}].entityGuid"); break;
                    case "meshKey": meshKey = reader.TokenType == JsonTokenType.Null ? null : ReadRequiredString(ref reader, $"destructibleWalls[{idx}].meshKey"); break;
                    default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown destructibleWall field '{k}'.");
                }
            }
            if (!x.HasValue || !y.HasValue || !hp.HasValue) throw new InvalidDataException($"[BIR_MISSING] destructibleWalls[{idx}] requires x, y, hp.");
            list.Add(new GridDestructibleWallDef(x.Value, y.Value, hp.Value, id, guid, meshKey));
            idx++;
        }
        return list;
    }

    private static List<GridCellDef> ReadLowBarriers(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray) throw new InvalidDataException("[BIR_JSON] 'grid.lowBarriers' must be an array.");
        var list = new List<GridCellDef>();
        int idx = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException($"[BIR_JSON] lowBarriers[{idx}] must be an object.");
            int? x = null, y = null;
            string? meshKey = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string k = reader.GetString()!;
                if (!reader.Read()) throw new InvalidDataException("[BIR_JSON] Unexpected end of lowBarrier.");
                switch (k)
                {
                    case "x": x = ReadInt32Range(ref reader, $"lowBarriers[{idx}].x", -1024, 1024); break;
                    case "y": y = ReadInt32Range(ref reader, $"lowBarriers[{idx}].y", -1024, 1024); break;
                    case "meshKey": meshKey = reader.TokenType == JsonTokenType.Null ? null : ReadRequiredString(ref reader, $"lowBarriers[{idx}].meshKey"); break;
                    default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown lowBarrier field '{k}'.");
                }
            }
            if (!x.HasValue || !y.HasValue) throw new InvalidDataException($"[BIR_MISSING] lowBarriers[{idx}] requires x, y.");
            list.Add(new GridCellDef(x.Value, y.Value, meshKey));
            idx++;
        }
        return list;
    }

    private static GridCoreDef ReadGridCore(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("[BIR_JSON] 'grid.core' must be an object.");
        int? x = null, y = null, hp = null, hw = null;
        string? guid = null, beacon = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string k = reader.GetString()!;
            if (!reader.Read()) throw new InvalidDataException("[BIR_JSON] Unexpected end of grid.core.");
            switch (k)
            {
                case "x": x = ReadInt32Range(ref reader, "grid.core.x", -1024, 1024); break;
                case "y": y = ReadInt32Range(ref reader, "grid.core.y", -1024, 1024); break;
                case "hp": hp = ReadInt32Range(ref reader, "grid.core.hp", 0, 100000); break;
                case "halfExtentUnits": hw = ReadInt32Range(ref reader, "grid.core.halfExtentUnits", 1, 10000); break;
                case "entityGuid": guid = reader.TokenType == JsonTokenType.Null ? null : ParseLowerGuid(ReadRequiredString(ref reader, "grid.core.entityGuid"), "grid.core.entityGuid"); break;
                case "beaconEntityGuid": beacon = reader.TokenType == JsonTokenType.Null ? null : ParseLowerGuid(ReadRequiredString(ref reader, "grid.core.beaconEntityGuid"), "grid.core.beaconEntityGuid"); break;
                default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown grid.core field '{k}'.");
            }
        }
        if (!x.HasValue || !y.HasValue || !hp.HasValue || !hw.HasValue) throw new InvalidDataException("[BIR_MISSING] grid.core requires x, y, hp, halfExtentUnits.");
        return new GridCoreDef(x.Value, y.Value, hp.Value, hw.Value, guid, beacon);
    }

    private static GridSpawnPointDef ReadGridSpawnPoint(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("[BIR_JSON] 'grid.playerSpawn' must be an object.");
        int? x = null, y = null;
        GridDir? facing = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string k = reader.GetString()!;
            if (!reader.Read()) throw new InvalidDataException("[BIR_JSON] Unexpected end of grid.playerSpawn.");
            switch (k)
            {
                case "x": x = ReadInt32Range(ref reader, "grid.playerSpawn.x", -1024, 1024); break;
                case "y": y = ReadInt32Range(ref reader, "grid.playerSpawn.y", -1024, 1024); break;
                case "facing": facing = ParseGridDir(ReadRequiredString(ref reader, "grid.playerSpawn.facing"), "grid.playerSpawn.facing"); break;
                default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown grid.playerSpawn field '{k}'.");
            }
        }
        if (!x.HasValue || !y.HasValue || !facing.HasValue) throw new InvalidDataException("[BIR_MISSING] grid.playerSpawn requires x, y, facing.");
        return new GridSpawnPointDef(x.Value, y.Value, facing.Value);
    }

    private static List<GridEntryDef> ReadGridEntries(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray) throw new InvalidDataException("[BIR_JSON] 'grid.entries' must be an array.");
        var list = new List<GridEntryDef>();
        int idx = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException($"[BIR_JSON] grid.entries[{idx}] must be an object.");
            string? id = null, warnGuid = null;
            int? x = null, y = null;
            GridDir? facing = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string k = reader.GetString()!;
                if (!reader.Read()) throw new InvalidDataException("[BIR_JSON] Unexpected end of grid.entry.");
                switch (k)
                {
                    case "id": id = ReadRequiredString(ref reader, $"grid.entries[{idx}].id"); break;
                    case "x": x = ReadInt32Range(ref reader, $"grid.entries[{idx}].x", -1024, 1024); break;
                    case "y": y = ReadInt32Range(ref reader, $"grid.entries[{idx}].y", -1024, 1024); break;
                    case "facing": facing = ParseGridDir(ReadRequiredString(ref reader, $"grid.entries[{idx}].facing"), $"grid.entries[{idx}].facing"); break;
                    case "warningEntityGuid": warnGuid = reader.TokenType == JsonTokenType.Null ? null : ParseLowerGuid(ReadRequiredString(ref reader, $"grid.entries[{idx}].warningEntityGuid"), $"grid.entries[{idx}].warningEntityGuid"); break;
                    default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown grid.entry field '{k}'.");
                }
            }
            if (id is null || !x.HasValue || !y.HasValue || !facing.HasValue) throw new InvalidDataException($"[BIR_MISSING] grid.entries[{idx}] requires id, x, y, facing.");
            list.Add(new GridEntryDef(id, x.Value, y.Value, facing.Value, warnGuid));
            idx++;
        }
        return list;
    }

    private static GridPlayerMotorDef ReadGridPlayer(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("[BIR_JSON] 'player' must be an object.");
        int? speed = null, hw = null, fcd = null, tbuf = null, snap = null, lives = null, rdelay = null, rinv = null, maxProj = null;
        int recoil = 6;
        string presKey = "player_tank";
        List<GridDir>? tieOrder = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string k = reader.GetString()!;
            if (!reader.Read()) throw new InvalidDataException("[BIR_JSON] Unexpected end of player.");
            switch (k)
            {
                case "speedUnitsPerTick": speed = ReadInt32Range(ref reader, "player.speedUnitsPerTick", 1, 10000); break;
                case "halfExtentUnits": hw = ReadInt32Range(ref reader, "player.halfExtentUnits", 1, 10000); break;
                case "fireCooldownTicks": fcd = ReadInt32Range(ref reader, "player.fireCooldownTicks", 1, 10000); break;
                case "turnBufferTicks": tbuf = ReadInt32Range(ref reader, "player.turnBufferTicks", 0, 1000); break;
                case "centerSnapUnits": snap = ReadInt32Range(ref reader, "player.centerSnapUnits", 0, 10000); break;
                case "dirTieOrder":
                    tieOrder = ReadStringArray(ref reader, "player.dirTieOrder").Select(s => ParseGridDir(s, "player.dirTieOrder")).ToList();
                    break;
                case "reserveLives": lives = ReadInt32Range(ref reader, "player.reserveLives", 0, 1000); break;
                case "respawnDelayTicks": rdelay = ReadInt32Range(ref reader, "player.respawnDelayTicks", 0, 100000); break;
                case "respawnInvulnTicks": rinv = ReadInt32Range(ref reader, "player.respawnInvulnTicks", 0, 100000); break;
                case "maxActiveProjectiles": maxProj = ReadInt32Range(ref reader, "player.maxActiveProjectiles", 1, 256); break;
                case "recoilTicks": recoil = ReadInt32Range(ref reader, "player.recoilTicks", 0, 120); break;
                case "presentationKey": presKey = ReadRequiredString(ref reader, "player.presentationKey"); break;
                default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown player field '{k}'.");
            }
        }
        if (!speed.HasValue || !hw.HasValue || !fcd.HasValue || !tbuf.HasValue || !snap.HasValue || !lives.HasValue || !rdelay.HasValue || !rinv.HasValue || !maxProj.HasValue)
            throw new InvalidDataException("[BIR_MISSING] 'player' is missing required fields.");
        tieOrder ??= new List<GridDir> { GridDir.North, GridDir.East, GridDir.South, GridDir.West };
        return new GridPlayerMotorDef(speed.Value, hw.Value, fcd.Value, tbuf.Value, snap.Value, tieOrder, lives.Value, rdelay.Value, rinv.Value, maxProj.Value, recoil, presKey);
    }

    private static GridProjectilesDef ReadGridProjectiles(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("[BIR_JSON] 'projectiles' must be an object.");
        int? maxPool = null;
        GridProjectileFactionDef? pl = null, en = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string k = reader.GetString()!;
            if (!reader.Read()) throw new InvalidDataException("[BIR_JSON] Unexpected end of projectiles.");
            switch (k)
            {
                case "maxPool": maxPool = ReadInt32Range(ref reader, "projectiles.maxPool", 1, 4096); break;
                case "player": pl = ReadGridProjectileFaction(ref reader, "projectiles.player"); break;
                case "enemy": en = ReadGridProjectileFaction(ref reader, "projectiles.enemy"); break;
                default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown projectiles field '{k}'.");
            }
        }
        if (!maxPool.HasValue || pl is null || en is null) throw new InvalidDataException("[BIR_MISSING] 'projectiles' requires maxPool, player, enemy.");
        return new GridProjectilesDef(maxPool.Value, pl, en);
    }

    private static GridProjectileFactionDef ReadGridProjectileFaction(ref Utf8JsonReader reader, string label)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException($"[BIR_JSON] '{label}' must be an object.");
        int? speed = null, range = null, dmg = null;
        bool? canBreak = null;
        string? presKey = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string k = reader.GetString()!;
            if (!reader.Read()) throw new InvalidDataException($"[BIR_JSON] Unexpected end of {label}.");
            switch (k)
            {
                case "speedUnitsPerTick": speed = ReadInt32Range(ref reader, $"{label}.speedUnitsPerTick", 1, 100000); break;
                case "maxRangeUnits": range = ReadInt32Range(ref reader, $"{label}.maxRangeUnits", 1, 1000000); break;
                case "damage": dmg = ReadInt32Range(ref reader, $"{label}.damage", 1, 100000); break;
                case "canBreakWalls":
                    if (reader.TokenType is not (JsonTokenType.True or JsonTokenType.False)) throw new InvalidDataException($"[BIR_JSON] '{label}.canBreakWalls' must be boolean.");
                    canBreak = reader.GetBoolean();
                    break;
                case "presentationKey": presKey = ReadRequiredString(ref reader, $"{label}.presentationKey"); break;
                default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown {label} field '{k}'.");
            }
        }
        if (!speed.HasValue || !range.HasValue || !dmg.HasValue || !canBreak.HasValue || presKey is null)
            throw new InvalidDataException($"[BIR_MISSING] '{label}' missing required fields.");
        return new GridProjectileFactionDef(speed.Value, range.Value, dmg.Value, canBreak.Value, presKey);
    }

    private static Dictionary<string, GridEnemyTypeDef> ReadGridEnemyTypes(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("[BIR_JSON] 'enemyTypes' must be an object.");
        var map = new Dictionary<string, GridEnemyTypeDef>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string id = reader.GetString()!;
            ValidateIdentifier(id, "enemyTypes");
            if (map.ContainsKey(id)) throw new InvalidDataException($"[BIR_DUP] Duplicate enemyType '{id}'.");
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException($"[BIR_JSON] enemyTypes.{id} must be an object.");
            int? hp = null, speed = null, hw = null, aim = null, scd = null, range = null, dmg = null, rew = null, reroute = null;
            string? presKey = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string k = reader.GetString()!;
                if (!reader.Read()) throw new InvalidDataException($"[BIR_JSON] Unexpected end of enemyTypes.{id}.");
                switch (k)
                {
                    case "hp": hp = ReadInt32Range(ref reader, $"enemyTypes.{id}.hp", 1, 100000); break;
                    case "speedUnitsPerTick": speed = ReadInt32Range(ref reader, $"enemyTypes.{id}.speedUnitsPerTick", 1, 10000); break;
                    case "halfExtentUnits": hw = ReadInt32Range(ref reader, $"enemyTypes.{id}.halfExtentUnits", 1, 10000); break;
                    case "aimTicks": aim = ReadInt32Range(ref reader, $"enemyTypes.{id}.aimTicks", 0, 10000); break;
                    case "shootCooldownTicks": scd = ReadInt32Range(ref reader, $"enemyTypes.{id}.shootCooldownTicks", 1, 100000); break;
                    case "maxRangeCells": range = ReadInt32Range(ref reader, $"enemyTypes.{id}.maxRangeCells", 1, 256); break;
                    case "damage": dmg = ReadInt32Range(ref reader, $"enemyTypes.{id}.damage", 1, 100000); break;
                    case "reward": rew = ReadInt32Range(ref reader, $"enemyTypes.{id}.reward", 0, 1000000); break;
                    case "rerouteWaitTicks": reroute = ReadInt32Range(ref reader, $"enemyTypes.{id}.rerouteWaitTicks", 0, 10000); break;
                    case "presentationKey": presKey = ReadRequiredString(ref reader, $"enemyTypes.{id}.presentationKey"); break;
                    default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown enemyTypes.{id} field '{k}'.");
                }
            }
            if (!hp.HasValue || !speed.HasValue || !hw.HasValue || !aim.HasValue || !scd.HasValue || !range.HasValue || !dmg.HasValue || !rew.HasValue || !reroute.HasValue || presKey is null)
                throw new InvalidDataException($"[BIR_MISSING] enemyTypes.{id} missing required fields.");
            map[id] = new GridEnemyTypeDef(hp.Value, speed.Value, hw.Value, aim.Value, scd.Value, range.Value, dmg.Value, rew.Value, reroute.Value, presKey);
        }
        return map;
    }

    private static GridWaveDirectorDef ReadGridWaveDirector(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("[BIR_JSON] 'waveDirector' must be an object.");
        List<GridWaveDef>? waves = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string k = reader.GetString()!;
            if (!reader.Read()) throw new InvalidDataException("[BIR_JSON] Unexpected end of waveDirector.");
            if (k == "waves") waves = ReadGridWaves(ref reader);
            else throw new InvalidDataException($"[BIR_UNKNOWN] Unknown waveDirector field '{k}'.");
        }
        if (waves is null) throw new InvalidDataException("[BIR_MISSING] waveDirector requires 'waves'.");
        return new GridWaveDirectorDef(waves);
    }

    private static List<GridWaveDef> ReadGridWaves(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray) throw new InvalidDataException("[BIR_JSON] 'waveDirector.waves' must be an array.");
        var list = new List<GridWaveDef>();
        int idx = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException($"[BIR_JSON] waves[{idx}] must be an object.");
            string? id = null;
            int? warn = null, gap = null, inter = null;
            int firstHold = 0;
            List<GridWaveSpawnGroupDef>? spawns = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string k = reader.GetString()!;
                if (!reader.Read()) throw new InvalidDataException("[BIR_JSON] Unexpected end of wave.");
                switch (k)
                {
                    case "id": id = ReadRequiredString(ref reader, $"waves[{idx}].id"); break;
                    case "warningTicks": warn = ReadInt32Range(ref reader, $"waves[{idx}].warningTicks", 0, 100000); break;
                    case "gapTicks": gap = ReadInt32Range(ref reader, $"waves[{idx}].gapTicks", 0, 100000); break;
                    case "interWaveTicks": inter = ReadInt32Range(ref reader, $"waves[{idx}].interWaveTicks", 0, 100000); break;
                    case "firstEnemyHoldTicks": firstHold = ReadInt32Range(ref reader, $"waves[{idx}].firstEnemyHoldTicks", 0, 100000); break;
                    case "spawns": spawns = ReadGridWaveSpawns(ref reader); break;
                    default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown wave field '{k}'.");
                }
            }
            if (id is null || !warn.HasValue || !gap.HasValue || !inter.HasValue || spawns is null)
                throw new InvalidDataException($"[BIR_MISSING] waves[{idx}] missing required fields.");
            list.Add(new GridWaveDef(id, warn.Value, gap.Value, inter.Value, firstHold, spawns));
            idx++;
        }
        return list;
    }

    private static List<GridWaveSpawnGroupDef> ReadGridWaveSpawns(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray) throw new InvalidDataException("[BIR_JSON] wave.spawns must be an array.");
        var list = new List<GridWaveSpawnGroupDef>();
        int idx = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException($"[BIR_JSON] spawns[{idx}] must be an object.");
            string? entryId = null, enemyType = null;
            int? count = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string k = reader.GetString()!;
                if (!reader.Read()) throw new InvalidDataException("[BIR_JSON] Unexpected end of spawn group.");
                switch (k)
                {
                    case "entryId": entryId = ReadRequiredString(ref reader, $"spawns[{idx}].entryId"); break;
                    case "enemyType": enemyType = ReadRequiredString(ref reader, $"spawns[{idx}].enemyType"); break;
                    case "count": count = ReadInt32Range(ref reader, $"spawns[{idx}].count", 1, 10000); break;
                    default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown spawn group field '{k}'.");
                }
            }
            if (entryId is null || enemyType is null || !count.HasValue) throw new InvalidDataException($"[BIR_MISSING] spawns[{idx}] requires entryId, enemyType, count.");
            list.Add(new GridWaveSpawnGroupDef(entryId, enemyType, count.Value));
            idx++;
        }
        return list;
    }

    private static GridLifecycleDef ReadGridLifecycle(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("[BIR_JSON] 'lifecycle' must be an object.");
        string restartPolicy = "postTerminalOnly";
        bool allowDebug = true;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string k = reader.GetString()!;
            if (!reader.Read()) throw new InvalidDataException("[BIR_JSON] Unexpected end of lifecycle.");
            switch (k)
            {
                case "restartPolicy": restartPolicy = ReadRequiredString(ref reader, "lifecycle.restartPolicy"); break;
                case "allowDebugRestart":
                    if (reader.TokenType is not (JsonTokenType.True or JsonTokenType.False)) throw new InvalidDataException("[BIR_JSON] lifecycle.allowDebugRestart must be boolean.");
                    allowDebug = reader.GetBoolean();
                    break;
                default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown lifecycle field '{k}'.");
            }
        }
        return new GridLifecycleDef(restartPolicy, allowDebug);
    }

    private static GridTouchStickDef ReadGridTouchStick(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("[BIR_JSON] 'touchStick' must be an object.");
        double cx = 0.16, cy = 0.78, rad = 0.12, dz = 0.2;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string k = reader.GetString()!;
            if (!reader.Read()) throw new InvalidDataException("[BIR_JSON] Unexpected end of touchStick.");
            switch (k)
            {
                case "centerX": cx = ReadFiniteDouble(ref reader, "touchStick.centerX"); break;
                case "centerY": cy = ReadFiniteDouble(ref reader, "touchStick.centerY"); break;
                case "radius": rad = ReadPositiveFiniteDouble(ref reader, "touchStick.radius"); break;
                case "deadZone": dz = ReadFiniteDouble(ref reader, "touchStick.deadZone"); break;
                default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown touchStick field '{k}'.");
            }
        }
        return new GridTouchStickDef(cx, cy, rad, dz);
    }

    private static GridHudDef ReadGridHud(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("[BIR_JSON] 'presentation.hud' must be an object.");
        bool showWave = true, showEnemies = true, showCore = true, showLives = true, showScore = true;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string k = reader.GetString()!;
            if (!reader.Read() || reader.TokenType is not (JsonTokenType.True or JsonTokenType.False))
                throw new InvalidDataException($"[BIR_JSON] presentation.hud.{k} must be boolean.");
            bool v = reader.GetBoolean();
            switch (k)
            {
                case "showWave": showWave = v; break;
                case "showEnemies": showEnemies = v; break;
                case "showCoreHp": showCore = v; break;
                case "showLives": showLives = v; break;
                case "showScore": showScore = v; break;
                default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown presentation.hud field '{k}'.");
            }
        }
        return new GridHudDef(showWave, showEnemies, showCore, showLives, showScore);
    }

    private static Dictionary<string, GridEventFeedbackDef> ReadGridEventFeedbackMap(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("[BIR_JSON] 'presentation.events' must be an object.");
        var map = new Dictionary<string, GridEventFeedbackDef>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string evKey = reader.GetString()!;
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException($"[BIR_JSON] presentation.events.{evKey} must be an object.");
            string? vfx = null, audio = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string k = reader.GetString()!;
                if (!reader.Read()) throw new InvalidDataException("[BIR_JSON] Unexpected end of event feedback.");
                switch (k)
                {
                    case "vfxAsset": vfx = reader.TokenType == JsonTokenType.Null ? null : ReadRequiredString(ref reader, $"presentation.events.{evKey}.vfxAsset"); break;
                    case "audioAsset": audio = reader.TokenType == JsonTokenType.Null ? null : ReadRequiredString(ref reader, $"presentation.events.{evKey}.audioAsset"); break;
                    default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown presentation.events.{evKey} field '{k}'.");
                }
            }
            map[evKey] = new GridEventFeedbackDef(vfx, audio);
        }
        return map;
    }

    private static List<BehaviorRuleAssertionDef> ReadRuleAssertions(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray) throw new InvalidDataException("[BIR_JSON] 'ruleAssertions' must be an array.");
        var list = new List<BehaviorRuleAssertionDef>();
        int idx = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException($"[BIR_JSON] ruleAssertions[{idx}] must be an object.");
            string? name = null, when = null, metric = null, op = null, eventKind = null;
            long? expected = null;
            ulong? atTick = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                string k = reader.GetString()!;
                if (!reader.Read()) throw new InvalidDataException("[BIR_JSON] Unexpected end of ruleAssertion.");
                switch (k)
                {
                    case "name": name = ReadRequiredString(ref reader, $"ruleAssertions[{idx}].name"); break;
                    case "when": when = ReadRequiredString(ref reader, $"ruleAssertions[{idx}].when"); break;
                    case "metric": metric = ReadRequiredString(ref reader, $"ruleAssertions[{idx}].metric"); break;
                    case "op": op = ReadRequiredString(ref reader, $"ruleAssertions[{idx}].op"); break;
                    case "expected": expected = ReadSafeInt64(ref reader, $"ruleAssertions[{idx}].expected"); break;
                    case "atTick": atTick = reader.TokenType == JsonTokenType.Null ? null : ReadUlongRange(ref reader, $"ruleAssertions[{idx}].atTick", 1UL, MaxValidTick); break;
                    case "eventKind": eventKind = reader.TokenType == JsonTokenType.Null ? null : ReadRequiredString(ref reader, $"ruleAssertions[{idx}].eventKind"); break;
                    default: throw new InvalidDataException($"[BIR_UNKNOWN] Unknown ruleAssertions[{idx}] field '{k}'.");
                }
            }
            if (name is null || when is null || metric is null || op is null || !expected.HasValue)
                throw new InvalidDataException($"[BIR_MISSING] ruleAssertions[{idx}] requires name, when, metric, op, expected.");
            list.Add(new BehaviorRuleAssertionDef(name, when, metric, op, expected.Value, atTick, eventKind));
            idx++;
        }
        return list;
    }

    private static string SerializeGridAction(BehaviorIrDocument doc)
    {
        GridActionConfig ga = doc.GridAction!;
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("schema", BehaviorIrDocument.SchemaIdV3);
            w.WriteNumber("version", 3);
            w.WriteString("mode", "gridAction");
            w.WriteNumber("tickRateHz", doc.TickRateHz);
            w.WriteNumber("maxTicks", doc.TotalTicks);
            w.WriteNumber("checkpointIntervalTicks", doc.CheckpointIntervalTicks);
            if (doc.Rng is not null)
            {
                w.WriteStartObject("rng");
                w.WriteString("algorithm", doc.Rng.Algorithm);
                w.WriteNumber("seed", doc.Rng.Seed);
                w.WriteEndObject();
            }
            w.WriteStartObject("grid");
            w.WriteNumber("cols", ga.Grid.Cols);
            w.WriteNumber("rows", ga.Grid.Rows);
            w.WriteNumber("unitsPerCell", ga.Grid.UnitsPerCell);
            w.WriteNumber("cellSize", ga.Grid.CellSize);
            w.WriteStartArray("originWorld");
            foreach (double v in ga.Grid.OriginWorld) w.WriteNumberValue(v);
            w.WriteEndArray();
            w.WriteStartArray("hardRects");
            foreach (GridRectDef r in ga.Grid.HardRects)
            {
                w.WriteStartObject();
                w.WriteNumber("x", r.X); w.WriteNumber("y", r.Y); w.WriteNumber("w", r.W); w.WriteNumber("h", r.H);
                if (r.MeshKey is not null) w.WriteString("meshKey", r.MeshKey);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("destructibleWalls");
            foreach (GridDestructibleWallDef dw in ga.Grid.DestructibleWalls)
            {
                w.WriteStartObject();
                if (dw.Id is not null) w.WriteString("id", dw.Id);
                w.WriteNumber("x", dw.X); w.WriteNumber("y", dw.Y); w.WriteNumber("hp", dw.Hp);
                if (dw.EntityGuid is not null) w.WriteString("entityGuid", dw.EntityGuid);
                if (dw.MeshKey is not null) w.WriteString("meshKey", dw.MeshKey);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("lowBarriers");
            foreach (GridCellDef lb in ga.Grid.LowBarriers)
            {
                w.WriteStartObject();
                w.WriteNumber("x", lb.X); w.WriteNumber("y", lb.Y);
                if (lb.MeshKey is not null) w.WriteString("meshKey", lb.MeshKey);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartObject("core");
            w.WriteNumber("x", ga.Grid.Core.X); w.WriteNumber("y", ga.Grid.Core.Y);
            w.WriteNumber("hp", ga.Grid.Core.Hp); w.WriteNumber("halfExtentUnits", ga.Grid.Core.HalfExtentUnits);
            if (ga.Grid.Core.EntityGuid is not null) w.WriteString("entityGuid", ga.Grid.Core.EntityGuid);
            if (ga.Grid.Core.BeaconEntityGuid is not null) w.WriteString("beaconEntityGuid", ga.Grid.Core.BeaconEntityGuid);
            w.WriteEndObject();
            w.WriteStartObject("playerSpawn");
            w.WriteNumber("x", ga.Grid.PlayerSpawn.X); w.WriteNumber("y", ga.Grid.PlayerSpawn.Y);
            w.WriteString("facing", FormatGridDir(ga.Grid.PlayerSpawn.Facing));
            w.WriteEndObject();
            w.WriteStartArray("entries");
            foreach (GridEntryDef e in ga.Grid.Entries)
            {
                w.WriteStartObject();
                w.WriteString("id", e.Id); w.WriteNumber("x", e.X); w.WriteNumber("y", e.Y);
                w.WriteString("facing", FormatGridDir(e.Facing));
                if (e.WarningEntityGuid is not null) w.WriteString("warningEntityGuid", e.WarningEntityGuid);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();

            w.WriteStartObject("player");
            w.WriteNumber("speedUnitsPerTick", ga.Player.SpeedUnitsPerTick);
            w.WriteNumber("halfExtentUnits", ga.Player.HalfExtentUnits);
            w.WriteNumber("fireCooldownTicks", ga.Player.FireCooldownTicks);
            w.WriteNumber("turnBufferTicks", ga.Player.TurnBufferTicks);
            w.WriteNumber("centerSnapUnits", ga.Player.CenterSnapUnits);
            w.WriteStartArray("dirTieOrder");
            foreach (GridDir d in ga.Player.DirTieOrder) w.WriteStringValue(FormatGridDir(d));
            w.WriteEndArray();
            w.WriteNumber("reserveLives", ga.Player.ReserveLives);
            w.WriteNumber("respawnDelayTicks", ga.Player.RespawnDelayTicks);
            w.WriteNumber("respawnInvulnTicks", ga.Player.RespawnInvulnTicks);
            w.WriteNumber("maxActiveProjectiles", ga.Player.MaxActiveProjectiles);
            w.WriteNumber("recoilTicks", ga.Player.RecoilTicks);
            w.WriteString("presentationKey", ga.Player.PresentationKey);
            w.WriteEndObject();

            w.WriteStartObject("projectiles");
            w.WriteNumber("maxPool", ga.Projectiles.MaxPool);
            void WriteProj(string key, GridProjectileFactionDef pf)
            {
                w.WriteStartObject(key);
                w.WriteNumber("speedUnitsPerTick", pf.SpeedUnitsPerTick);
                w.WriteNumber("maxRangeUnits", pf.MaxRangeUnits);
                w.WriteNumber("damage", pf.Damage);
                w.WriteBoolean("canBreakWalls", pf.CanBreakWalls);
                w.WriteString("presentationKey", pf.PresentationKey);
                w.WriteEndObject();
            }
            WriteProj("player", ga.Projectiles.Player);
            WriteProj("enemy", ga.Projectiles.Enemy);
            w.WriteEndObject();

            w.WriteStartObject("enemyTypes");
            foreach (var kv in ga.EnemyTypes.OrderBy(static x => x.Key, StringComparer.Ordinal))
            {
                GridEnemyTypeDef et = kv.Value;
                w.WriteStartObject(kv.Key);
                w.WriteNumber("hp", et.Hp); w.WriteNumber("speedUnitsPerTick", et.SpeedUnitsPerTick);
                w.WriteNumber("halfExtentUnits", et.HalfExtentUnits); w.WriteNumber("aimTicks", et.AimTicks);
                w.WriteNumber("shootCooldownTicks", et.ShootCooldownTicks); w.WriteNumber("maxRangeCells", et.MaxRangeCells);
                w.WriteNumber("damage", et.Damage); w.WriteNumber("reward", et.Reward);
                w.WriteNumber("rerouteWaitTicks", et.RerouteWaitTicks); w.WriteString("presentationKey", et.PresentationKey);
                w.WriteEndObject();
            }
            w.WriteEndObject();

            w.WriteStartObject("waveDirector");
            w.WriteStartArray("waves");
            foreach (GridWaveDef wv in ga.WaveDirector.Waves)
            {
                w.WriteStartObject();
                w.WriteString("id", wv.Id);
                w.WriteNumber("warningTicks", wv.WarningTicks);
                w.WriteNumber("gapTicks", wv.GapTicks);
                w.WriteNumber("interWaveTicks", wv.InterWaveTicks);
                if (wv.FirstEnemyHoldTicks > 0) w.WriteNumber("firstEnemyHoldTicks", wv.FirstEnemyHoldTicks);
                w.WriteStartArray("spawns");
                foreach (GridWaveSpawnGroupDef sp in wv.Spawns)
                {
                    w.WriteStartObject();
                    w.WriteString("entryId", sp.EntryId); w.WriteString("enemyType", sp.EnemyType); w.WriteNumber("count", sp.Count);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();

            w.WriteStartObject("lifecycle");
            w.WriteString("restartPolicy", ga.Lifecycle.RestartPolicy);
            w.WriteBoolean("allowDebugRestart", ga.Lifecycle.AllowDebugRestart);
            w.WriteEndObject();

            if (ga.TouchStick is not null)
            {
                w.WriteStartObject("touchStick");
                w.WriteNumber("centerX", ga.TouchStick.CenterX); w.WriteNumber("centerY", ga.TouchStick.CenterY);
                w.WriteNumber("radius", ga.TouchStick.Radius); w.WriteNumber("deadZone", ga.TouchStick.DeadZone);
                w.WriteEndObject();
            }

            w.WriteStartObject("policies");
            foreach (var kv in doc.Policies.OrderBy(static x => x.Key, StringComparer.Ordinal))
            {
                w.WriteStartObject(kv.Key);
                w.WriteString("mode", kv.Value.Mode);
                if (kv.Value.InputStream is not null) w.WriteString("inputStream", kv.Value.InputStream);
                w.WriteEndObject();
            }
            w.WriteEndObject();

            if (doc.Presentation is not null || ga.Hud is not null || ga.EventFeedback is not null)
            {
                w.WriteStartObject("presentation");
                if (doc.Presentation is not null)
                {
                    w.WriteStartObject("actorMeshes");
                    foreach (var kv in doc.Presentation.ActorMeshes.OrderBy(static x => x.Key, StringComparer.Ordinal))
                        w.WriteString(kv.Key, kv.Value);
                    w.WriteEndObject();
                }
                if (ga.Hud is not null)
                {
                    w.WriteStartObject("hud");
                    w.WriteBoolean("showWave", ga.Hud.ShowWave); w.WriteBoolean("showEnemies", ga.Hud.ShowEnemies);
                    w.WriteBoolean("showCoreHp", ga.Hud.ShowCoreHp); w.WriteBoolean("showLives", ga.Hud.ShowLives);
                    w.WriteBoolean("showScore", ga.Hud.ShowScore);
                    w.WriteEndObject();
                }
                if (ga.EventFeedback is not null)
                {
                    w.WriteStartObject("events");
                    foreach (var kv in ga.EventFeedback.OrderBy(static x => x.Key, StringComparer.Ordinal))
                    {
                        w.WriteStartObject(kv.Key);
                        if (kv.Value.VfxAsset is not null) w.WriteString("vfxAsset", kv.Value.VfxAsset);
                        if (kv.Value.AudioAsset is not null) w.WriteString("audioAsset", kv.Value.AudioAsset);
                        w.WriteEndObject();
                    }
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }

            if (doc.InputBindings is not null)
            {
                w.WriteStartArray("inputBindings");
                foreach (BehaviorInputBinding ib in doc.InputBindings)
                {
                    w.WriteStartObject();
                    w.WriteString("actionId", ib.ActionId);
                    if (ib.Kind is not null) w.WriteString("kind", ib.Kind);
                    w.WriteStartArray("keyHints");
                    foreach (string kh in ib.KeyHints) w.WriteStringValue(kh);
                    w.WriteEndArray();
                    if (ib.TouchZone is not null) w.WriteString("touchZone", ib.TouchZone);
                    if (ib.PointerButton is not null) w.WriteString("pointerButton", ib.PointerButton);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }

            if (ga.RuleAssertions is not null)
            {
                w.WriteStartArray("ruleAssertions");
                foreach (BehaviorRuleAssertionDef ra in ga.RuleAssertions)
                {
                    w.WriteStartObject();
                    w.WriteString("name", ra.Name); w.WriteString("when", ra.When);
                    w.WriteString("metric", ra.Metric); w.WriteString("op", ra.Op); w.WriteNumber("expected", ra.Expected);
                    if (ra.AtTick.HasValue) w.WriteNumber("atTick", ra.AtTick.Value);
                    if (ra.EventKind is not null) w.WriteString("eventKind", ra.EventKind);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }

            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray()).Replace("\r\n", "\n") + "\n";
    }

    private static double ReadPositiveFiniteDouble(ref Utf8JsonReader reader, string field)
    {
        double d = ReadFiniteDouble(ref reader, field);
        if (d <= 0.0) throw new InvalidDataException($"[BIR_RANGE] '{field}' must be > 0.");
        return d;
    }

    private static Dictionary<string, string> ReadStringMap(ref Utf8JsonReader reader, string field)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException($"[BIR_JSON] '{field}' must be an object.");
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string k = reader.GetString()!;
            if (map.ContainsKey(k)) throw new InvalidDataException($"[BIR_DUP] Duplicate key '{k}' in '{field}'.");
            if (!reader.Read()) throw new InvalidDataException($"[BIR_JSON] Unexpected end of '{field}'.");
            map[k] = ReadRequiredString(ref reader, $"{field}.{k}");
        }
        return map;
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
