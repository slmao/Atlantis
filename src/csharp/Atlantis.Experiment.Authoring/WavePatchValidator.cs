using System;
using System.Collections.Generic;
using System.Linq;
using Atlantis.Rules.Core;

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
    string Sha256Hex,
    string Schema = RuleDocumentCodec.LegacyTidefrontProtectionSchema)
{
    public RuleProtectionDocument ToRuleProtection() => new(
        Schema, PolicyVersion, SceneGuid,
        ProtectedEntities.Select(static p => new RuleProtectedEntity(p.EntityGuid, p.Label, p.Locks, p.ExpectedWorldPosition)).ToList(),
        WritableEntities.Select(static w => new RuleWritableEntity(w.EntityGuid, w.Label, w.AllowedFields)).ToList(),
        ProtectedWaveIds,
        new RuleEditableWindow(EditableWindow.WaveId, EditableWindow.StartTick, EditableWindow.EndTick, EditableWindow.AllowedSpawnFields),
        Sha256Hex);
}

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
    string Sha256Hex,
    string Schema = RuleDocumentCodec.LegacyTidefrontWavesSchema)
{
    public RuleScheduleDocument ToRuleSchedule() => new(
        Schema, HandlerRegistryVersion, TickRateHz, ScheduleEndTick, TailObservationTicks, MaxSpawnsPerTick,
        Spawns.Select(static s => new RuleScheduleItem(s.SpawnId, s.WaveId, s.GroupId, s.AtTick, s.UnitType, s.Lane, s.MaxHp, s.Reward, s.MaxDwellTicks)).ToList(),
        Sha256Hex);
}

// Authoritative pure-data schedule/protection adapter delegating codecs to Atlantis.Rules.Core while preserving Tidefront contracts.
public static class WavePatchValidator
{
    public const string WavesSchema = RuleDocumentCodec.LegacyTidefrontWavesSchema;
    public const string ProtectionSchema = RuleDocumentCodec.LegacyTidefrontProtectionSchema;

    public static ProtectionDocument LoadProtection(string path) => FromRuleProtection(RuleDocumentCodec.LoadProtection(path));

    public static WaveDocument LoadWaves(string path) => FromRuleSchedule(RuleDocumentCodec.LoadSchedule(path));

    public static WaveDocument ParseWaves(ReadOnlySpan<byte> utf8) => FromRuleSchedule(RuleDocumentCodec.ParseSchedule(utf8));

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

    public static string SerializeWavesCanonical(WaveDocument doc) =>
        RuleDocumentCodec.SerializeScheduleCanonical(doc.ToRuleSchedule());

    public static string SerializeProtectionCanonical(ProtectionDocument p) =>
        RuleDocumentCodec.SerializeProtectionCanonical(p.ToRuleProtection());

    private static ProtectionDocument FromRuleProtection(RuleProtectionDocument p) => new(
        p.PolicyVersion,
        p.SceneGuid,
        p.ProtectedEntities.Select(static e => new ProtectionEntityPolicy(e.EntityGuid, e.Label, e.Locks, e.ExpectedWorldPosition)).ToList(),
        p.WritableEntities.Select(static w => new WritableEntityPolicy(w.EntityGuid, w.Label, w.AllowedFields)).ToList(),
        p.ProtectedGroupIds,
        new EditableWindowPolicy(p.EditableWindow.GroupId, p.EditableWindow.StartTick, p.EditableWindow.EndTick, p.EditableWindow.AllowedItemFields),
        p.Sha256Hex,
        p.Schema);

    private static WaveDocument FromRuleSchedule(RuleScheduleDocument s) => new(
        s.HandlerRegistryVersion,
        s.TickRateHz,
        s.ScheduleEndTick,
        s.TailObservationTicks,
        s.MaxItemsPerTick,
        s.Items.Select(static i => new WaveSpawnItem(i.ItemId, i.GroupId, i.SubGroupId, i.AtTick, i.Kind, i.Lane, i.MaxHp, i.Reward, i.MaxDwellTicks)).ToList(),
        s.Sha256Hex,
        s.Schema);
}
