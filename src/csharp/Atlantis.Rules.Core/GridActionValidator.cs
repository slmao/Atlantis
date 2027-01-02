using System;
using System.Collections.Generic;
using System.IO;

namespace Atlantis.Rules.Core;

// Load-time structural and BFS reachability validator for gridAction IR v3 (Spec 0394 R1).
public static class GridActionValidator
{
    public static void Validate(GridActionConfig cfg)
    {
        GridLayoutDef g = cfg.Grid;
        if (g.Cols < 3 || g.Cols > 256 || g.Rows < 3 || g.Rows > 256)
            throw new InvalidDataException($"[BIR_GRID_BOUNDS] Grid dimensions ({g.Cols}x{g.Rows}) must be within [3, 256].");
        if (g.UnitsPerCell < 2 || g.UnitsPerCell > 10000 || (g.UnitsPerCell & 1) != 0)
            throw new InvalidDataException($"[BIR_GRID_UNEVEN_UNIT] grid.unitsPerCell ({g.UnitsPerCell}) must be an even integer in [2, 10000].");
        if (!double.IsFinite(g.CellSize) || g.CellSize <= 0.0)
            throw new InvalidDataException($"[BIR_GRID_INVALID_CONFIG] grid.cellSize must be finite and > 0.");
        if (g.OriginWorld is null || g.OriginWorld.Length != 3)
            throw new InvalidDataException("[BIR_GRID_INVALID_CONFIG] grid.originWorld must contain 3 finite numbers.");
        for (int i = 0; i < 3; ++i)
            if (!double.IsFinite(g.OriginWorld[i]))
                throw new InvalidDataException("[BIR_GRID_INVALID_CONFIG] grid.originWorld must contain finite numbers.");

        int halfCell = g.UnitsPerCell / 2;
        GridPlayerMotorDef p = cfg.Player;
        if (p.SpeedUnitsPerTick <= 0 || p.HalfExtentUnits < 1 || p.HalfExtentUnits >= halfCell)
            throw new InvalidDataException($"[BIR_GRID_INVALID_CONFIG] player speed ({p.SpeedUnitsPerTick}) must be > 0 and halfExtentUnits ({p.HalfExtentUnits}) in [1, {halfCell - 1}].");
        if (p.FireCooldownTicks < 1 || p.TurnBufferTicks < 0 || p.CenterSnapUnits < 0 || p.CenterSnapUnits >= halfCell
            || p.ReserveLives < 0 || p.RespawnDelayTicks < 0 || p.RespawnInvulnTicks < 0 || p.MaxActiveProjectiles < 1 || p.RecoilTicks < 0)
            throw new InvalidDataException("[BIR_GRID_INVALID_CONFIG] player motor parameters out of range.");
        ValidateDirTieOrder(p.DirTieOrder);

        if (cfg.Projectiles.MaxPool < 1 || cfg.Projectiles.MaxPool > 4096)
            throw new InvalidDataException($"[BIR_GRID_INVALID_CONFIG] projectiles.maxPool ({cfg.Projectiles.MaxPool}) must be in [1, 4096].");
        ValidateProjectileDef(cfg.Projectiles.Player, "projectiles.player");
        ValidateProjectileDef(cfg.Projectiles.Enemy, "projectiles.enemy");

        if (cfg.EnemyTypes.Count == 0)
            throw new InvalidDataException("[BIR_GRID_INVALID_CONFIG] enemyTypes must declare at least one enemy type.");
        foreach (var kv in cfg.EnemyTypes)
        {
            GridEnemyTypeDef et = kv.Value;
            if (et.Hp < 1 || et.SpeedUnitsPerTick < 1 || et.HalfExtentUnits < 1 || et.HalfExtentUnits >= halfCell
                || et.AimTicks < 0 || et.ShootCooldownTicks < 1 || et.MaxRangeCells < 1 || et.Damage < 1 || et.Reward < 0 || et.RerouteWaitTicks < 0)
                throw new InvalidDataException($"[BIR_GRID_INVALID_CONFIG] enemyTypes.{kv.Key} has out-of-range parameters.");
        }

        if (g.Core.Hp < 1 || g.Core.HalfExtentUnits < 1 || g.Core.HalfExtentUnits > halfCell)
            throw new InvalidDataException($"[BIR_GRID_INVALID_CONFIG] grid.core hp/halfExtentUnits out of range.");

        var occupied = new string?[g.Cols * g.Rows];
        var tileFlags = new byte[g.Cols * g.Rows];

        void ClaimCell(int cx, int cy, string owner, byte flags)
        {
            if ((uint)cx >= (uint)g.Cols || (uint)cy >= (uint)g.Rows)
                throw new InvalidDataException($"[BIR_GRID_BOUNDS] {owner} cell ({cx},{cy}) is outside {g.Cols}x{g.Rows}.");
            int idx = cy * g.Cols + cx;
            if (occupied[idx] is not null)
                throw new InvalidDataException($"[BIR_GRID_OVERLAP] {owner} overlaps {occupied[idx]} at ({cx},{cy}).");
            occupied[idx] = owner;
            tileFlags[idx] = flags;
        }

        for (int i = 0; i < g.HardRects.Count; ++i)
        {
            GridRectDef r = g.HardRects[i];
            if (r.W <= 0 || r.H <= 0 || r.X < 0 || r.Y < 0 || r.X + r.W > g.Cols || r.Y + r.H > g.Rows)
                throw new InvalidDataException($"[BIR_GRID_BOUNDS] hardRects[{i}] ({r.X},{r.Y},{r.W}x{r.H}) out of bounds.");
            for (int dy = 0; dy < r.H; ++dy)
                for (int dx = 0; dx < r.W; ++dx)
                    ClaimCell(r.X + dx, r.Y + dy, $"hardRects[{i}]", GridTileFlags.Solid);
        }

        var wallIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < g.DestructibleWalls.Count; ++i)
        {
            GridDestructibleWallDef w = g.DestructibleWalls[i];
            if (w.Hp < 1)
                throw new InvalidDataException($"[BIR_GRID_INVALID_CONFIG] destructibleWalls[{i}] hp must be >= 1.");
            if (!string.IsNullOrEmpty(w.Id) && !wallIds.Add(w.Id))
                throw new InvalidDataException($"[BIR_GRID_INVALID_CONFIG] Duplicate destructible wall id '{w.Id}'.");
            ClaimCell(w.X, w.Y, $"destructibleWalls[{i}]", GridTileFlags.Solid);
        }

        for (int i = 0; i < g.LowBarriers.Count; ++i)
            ClaimCell(g.LowBarriers[i].X, g.LowBarriers[i].Y, $"lowBarriers[{i}]", GridTileFlags.BlocksMove);

        ClaimCell(g.Core.X, g.Core.Y, "core", GridTileFlags.Solid);
        ClaimCell(g.PlayerSpawn.X, g.PlayerSpawn.Y, "playerSpawn", GridTileFlags.None);

        if (g.Entries.Count == 0)
            throw new InvalidDataException("[BIR_GRID_INVALID_CONFIG] grid.entries must declare at least one entry.");
        var entriesById = new Dictionary<string, GridEntryDef>(StringComparer.Ordinal);
        for (int i = 0; i < g.Entries.Count; ++i)
        {
            GridEntryDef e = g.Entries[i];
            if (string.IsNullOrWhiteSpace(e.Id) || !entriesById.TryAdd(e.Id, e))
                throw new InvalidDataException($"[BIR_GRID_INVALID_CONFIG] Missing or duplicate entry id '{e.Id}'.");
            ClaimCell(e.X, e.Y, $"entries[{e.Id}]", GridTileFlags.None);
        }

        if (cfg.WaveDirector.Waves.Count == 0)
            throw new InvalidDataException("[BIR_GRID_INVALID_CONFIG] waveDirector.waves must contain at least one wave.");

        var waveIds = new HashSet<string>(StringComparer.Ordinal);
        var entryMinRange = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int wi = 0; wi < cfg.WaveDirector.Waves.Count; ++wi)
        {
            GridWaveDef wave = cfg.WaveDirector.Waves[wi];
            if (string.IsNullOrWhiteSpace(wave.Id) || !waveIds.Add(wave.Id))
                throw new InvalidDataException($"[BIR_GRID_INVALID_CONFIG] Missing or duplicate wave id '{wave.Id}'.");
            if (wave.WarningTicks < 0 || wave.GapTicks < 0 || wave.InterWaveTicks < 0 || wave.FirstEnemyHoldTicks < 0)
                throw new InvalidDataException($"[BIR_GRID_INVALID_CONFIG] wave '{wave.Id}' timing values must be >= 0.");
            if (wave.Spawns.Count == 0)
                throw new InvalidDataException($"[BIR_GRID_INVALID_CONFIG] wave '{wave.Id}' must declare at least one spawn group.");

            for (int si = 0; si < wave.Spawns.Count; ++si)
            {
                GridWaveSpawnGroupDef sp = wave.Spawns[si];
                if (!entriesById.ContainsKey(sp.EntryId))
                    throw new InvalidDataException($"[BIR_GRID_BAD_ENTRY_REF] wave '{wave.Id}' references unknown entryId '{sp.EntryId}'.");
                if (!cfg.EnemyTypes.TryGetValue(sp.EnemyType, out GridEnemyTypeDef? et))
                    throw new InvalidDataException($"[BIR_GRID_INVALID_CONFIG] wave '{wave.Id}' references unknown enemyType '{sp.EnemyType}'.");
                if (sp.Count < 1)
                    throw new InvalidDataException($"[BIR_GRID_INVALID_CONFIG] wave '{wave.Id}' spawn count must be >= 1.");
                if (!entryMinRange.TryGetValue(sp.EntryId, out int cur) || et.MaxRangeCells < cur)
                    entryMinRange[sp.EntryId] = et.MaxRangeCells;
            }
        }

        // Verify BFS reachability from every wave-referenced entry to the core's valid firing set under initial intact terrain.
        var bfs = new GridActionDistanceField(g.Cols, g.Rows);
        var checkedRanges = new Dictionary<int, int[]>();
        foreach (var kv in entryMinRange)
        {
            int range = kv.Value;
            if (!checkedRanges.TryGetValue(range, out int[]? distSnapshot))
            {
                bfs.Rebuild(tileFlags, g.Core.X, g.Core.Y, range, countRebuild: false);
                distSnapshot = bfs.RawDistances.ToArray();
                checkedRanges[range] = distSnapshot;
            }
            GridEntryDef entry = entriesById[kv.Key];
            if (distSnapshot[entry.Y * g.Cols + entry.X] == GridActionDistanceField.Unreachable)
                throw new InvalidDataException($"[BIR_GRID_UNREACHABLE_CORE] Wave entry '{entry.Id}' ({entry.X},{entry.Y}) cannot reach any core firing cell within range {range}.");
        }

        if (cfg.Lifecycle.RestartPolicy is not ("postTerminalOnly" or "always"))
            throw new InvalidDataException($"[BIR_GRID_INVALID_CONFIG] lifecycle.restartPolicy must be 'postTerminalOnly' or 'always', got '{cfg.Lifecycle.RestartPolicy}'.");

        if (cfg.RuleAssertions is not null)
        {
            var seenNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (BehaviorRuleAssertionDef a in cfg.RuleAssertions)
            {
                if (string.IsNullOrWhiteSpace(a.Name) || !seenNames.Add(a.Name))
                    throw new InvalidDataException($"[BIR_ASSERTION_INVALID] Missing or duplicate ruleAssertion name '{a.Name}'.");
                if (a.When is not ("onTerminal" or "onTick" or "onEvent"))
                    throw new InvalidDataException($"[BIR_ASSERTION_INVALID] ruleAssertion '{a.Name}' invalid when='{a.When}'.");
                if (a.When == "onTick" && (!a.AtTick.HasValue || a.AtTick.Value == 0UL))
                    throw new InvalidDataException($"[BIR_ASSERTION_INVALID] ruleAssertion '{a.Name}' with when='onTick' requires atTick > 0.");
                if (a.When == "onEvent" && string.IsNullOrWhiteSpace(a.EventKind))
                    throw new InvalidDataException($"[BIR_ASSERTION_INVALID] ruleAssertion '{a.Name}' with when='onEvent' requires eventKind.");
                if (a.Op is not ("==" or "!=" or "<" or "<=" or ">" or ">="))
                    throw new InvalidDataException($"[BIR_ASSERTION_INVALID] ruleAssertion '{a.Name}' invalid op='{a.Op}'.");
            }
        }
    }

    private static void ValidateDirTieOrder(IReadOnlyList<GridDir> order)
    {
        if (order is null || order.Count != 4)
            throw new InvalidDataException("[BIR_GRID_INVALID_CONFIG] player.dirTieOrder must contain all 4 unique directions.");
        int mask = 0;
        for (int i = 0; i < 4; ++i)
        {
            int bit = 1 << (int)order[i];
            if ((mask & bit) != 0)
                throw new InvalidDataException("[BIR_GRID_INVALID_CONFIG] player.dirTieOrder contains duplicate direction.");
            mask |= bit;
        }
    }

    private static void ValidateProjectileDef(GridProjectileFactionDef p, string label)
    {
        if (p.SpeedUnitsPerTick < 1 || p.MaxRangeUnits < 1 || p.Damage < 1 || string.IsNullOrWhiteSpace(p.PresentationKey))
            throw new InvalidDataException($"[BIR_GRID_INVALID_CONFIG] {label} requires speed>=1, maxRange>=1, damage>=1, and presentationKey.");
    }
}
