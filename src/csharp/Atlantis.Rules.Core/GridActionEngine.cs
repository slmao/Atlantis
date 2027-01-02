using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace Atlantis.Rules.Core;

// Deterministic integer fixed-point 2D grid-action simulation kernel for atlantis.behavior_ir/3 (Spec 0394 / ADR 0417).
public sealed class GridActionEngine
{
    private const int MaxEventsCapacity = 256;

    private enum WavePhase : byte
    {
        Warning = 0,
        Spawning = 1,
        WaitingClear = 2,
        InterWaveDelay = 3,
        Exhausted = 4,
    }

    private enum SweepHitKind : byte
    {
        Wall = 0,
        Vehicle = 1,
        Core = 2,
        Bounds = 3,
        None = 255,
    }

    private struct SweepHit
    {
        public int ProjIndex;
        public int HitDist;
        public SweepHitKind Kind;
        public int TargetStableId;
        public int CellX;
        public int CellY;
        public int WallIndex;
    }

    private readonly struct RecordedAssertion
    {
        public readonly int DefIndex;
        public readonly ulong Tick;
        public readonly long Actual;
        public readonly bool Passed;

        public RecordedAssertion(int defIndex, ulong tick, long actual, bool passed)
        {
            DefIndex = defIndex;
            Tick = tick;
            Actual = actual;
            Passed = passed;
        }
    }

    private readonly struct PreparedWaveSpawn
    {
        public readonly int EntryIndex;
        public readonly int TypeIndex;

        public PreparedWaveSpawn(int entryIndex, int typeIndex)
        {
            EntryIndex = entryIndex;
            TypeIndex = typeIndex;
        }
    }

    private readonly struct PreparedWave
    {
        public readonly int WarningTicks;
        public readonly int GapTicks;
        public readonly int InterWaveTicks;
        public readonly int FirstEnemyHoldTicks;
        public readonly int SpawnStart;
        public readonly int SpawnCount;
        public readonly ulong EntryMask;

        public PreparedWave(int warningTicks, int gapTicks, int interWaveTicks, int firstEnemyHoldTicks, int spawnStart, int spawnCount, ulong entryMask)
        {
            WarningTicks = warningTicks;
            GapTicks = gapTicks;
            InterWaveTicks = interWaveTicks;
            FirstEnemyHoldTicks = firstEnemyHoldTicks;
            SpawnStart = spawnStart;
            SpawnCount = spawnCount;
            EntryMask = entryMask;
        }
    }

    private readonly BehaviorIrDocument _doc;
    private readonly GridActionConfig _cfg;
    private readonly GridLayoutDef _grid;
    private readonly int _cols;
    private readonly int _rows;
    private readonly int _unit;
    private readonly int _halfUnit;
    private readonly int _arenaW;
    private readonly int _arenaH;
    private readonly int _coreCenterX;
    private readonly int _coreCenterY;
    private readonly int[] _dirTieOrder = new int[4];
    private readonly byte[] _initialTileFlags;
    private readonly byte[] _tileFlags;
    private readonly int[] _cellToWallIndex;
    private readonly int[] _wallInitialHp;
    private readonly int[] _wallHp;
    private readonly int[] _wallDamageAccum;
    private readonly GridEnemyTypeDef[] _enemyTypes;
    private readonly string[] _enemyTypeNames;
    private readonly int[] _enemyTypeBfsIndex;
    private readonly GridActionDistanceField[] _bfsFields;
    private readonly int[] _bfsRanges;
    private readonly PreparedWave[] _waves;
    private readonly PreparedWaveSpawn[] _waveSpawns;
    private readonly int[] _respawnBfsQueue;
    private readonly byte[] _respawnBfsVisited;

    private readonly GridEnemyState[] _enemies;
    private readonly GridProjectileState[] _projectiles;
    private readonly int[] _activeEnemySlots;
    private readonly int[] _activeProjSlots;
    private int _activeEnemySlotCount;
    private int _activeProjSlotCount;
    private readonly SweepHit[] _sweepHits;
    private readonly GridPresentationEvent[] _events = new GridPresentationEvent[MaxEventsCapacity];
    private readonly GridPresentationEventKind[] _assertionEventKinds;
    private readonly RecordedAssertion[] _recordedAssertions = new RecordedAssertion[256];
    private int _recordedAssertionCount;
    private int _materializedAssertionCount;
    private readonly List<BehaviorRuleAssertionResult> _assertionResults = new();
    private readonly Dictionary<string, int> _actionKindById = new(StringComparer.Ordinal);
    private readonly List<BehaviorInputEvent> _inputStream = new();
    private readonly bool _recordTickDigests;
    private readonly bool _useOptimizedKernel;
    private readonly List<string> _tickDigests = new();
    private readonly StringBuilder _digestSb = new(512);
    private byte[] _utf8Scratch = new byte[1024];

    // Action kind codes: 0..3 = Move N/E/S/W, 4 = Fire, 5 = Pause, 6 = Restart, 7 = Exit.
    private readonly bool[] _moveHeld = new bool[4];
    private readonly bool[] _movePulseThisTick = new bool[4];
    private readonly ulong[] _movePressedSeq = new ulong[4];
    private ulong _pressSeqCounter;
    private bool _fireHeld;
    private bool _firePulseThisTick;
    private int _bufferedDir = -1;
    private ulong _bufferedDirExpireTick;

    // Live simulation state.
    private GridActionLifecycleState _lifecycle;
    private GridActionDefeatReason _defeatReason;
    private ulong _tick;
    private ulong _rngState;
    private int _coreHp;
    private int _kills;
    private long _score;
    private int _wallsBroken;
    private long _firstBreachTick = -1L;
    private int _playerDeaths;
    private int _nextStableId;

    private bool _playerAlive;
    private int _playerX;
    private int _playerY;
    private GridDir _playerDir;
    private int _playerReserveLives;
    private int _playerRespawnTimer;
    private int _playerInvulnTicks;
    private int _playerFireCooldown;
    private int _playerRecoilTicks;

    private int _waveIndex;
    private int _wavesCompleted;
    private WavePhase _wavePhase;
    private int _wavePhaseTimer;
    private int _waveSpawnTimer;
    private int _waveQueueCursor;
    private bool _allWavesSpawned;
    private int _activeEnemyCount;
    private int _activeEnemyProjCount;
    private int _activePlayerProjCount;
    private int _eventCount;
    private int _inputCursor;
    private bool _bfsDirty;
    private bool _exitRequested;
    private string _rollingDigest = new('0', 64);
    private string _lastTickDigest = new('0', 16);

    public GridActionEngine(
        BehaviorIrDocument doc,
        bool recordTickDigests = true,
        bool useOptimizedKernel = false)
    {
        if (doc.GridAction is null)
            throw new InvalidOperationException("[BIR_V3_INVALID_MODE] GridActionEngine requires a gridAction v3 BehaviorIrDocument.");
        GridActionValidator.Validate(doc.GridAction);

        _doc = doc;
        _cfg = doc.GridAction;
        _grid = _cfg.Grid;
        _cols = _grid.Cols;
        _rows = _grid.Rows;
        _unit = _grid.UnitsPerCell;
        _halfUnit = _unit / 2;
        _arenaW = _cols * _unit;
        _arenaH = _rows * _unit;
        _coreCenterX = CellCenter(_grid.Core.X);
        _coreCenterY = CellCenter(_grid.Core.Y);
        _recordTickDigests = recordTickDigests;
        _useOptimizedKernel = useOptimizedKernel;

        for (int i = 0; i < 4; ++i) _dirTieOrder[i] = (int)_cfg.Player.DirTieOrder[i];

        int cellCount = _cols * _rows;
        _initialTileFlags = new byte[cellCount];
        _tileFlags = new byte[cellCount];
        _cellToWallIndex = new int[cellCount];
        Array.Fill(_cellToWallIndex, -1);

        for (int i = 0; i < _grid.HardRects.Count; ++i)
        {
            GridRectDef r = _grid.HardRects[i];
            for (int dy = 0; dy < r.H; ++dy)
                for (int dx = 0; dx < r.W; ++dx)
                    _initialTileFlags[(r.Y + dy) * _cols + (r.X + dx)] = GridTileFlags.Solid;
        }

        _wallInitialHp = new int[_grid.DestructibleWalls.Count];
        _wallHp = new int[_grid.DestructibleWalls.Count];
        _wallDamageAccum = new int[_grid.DestructibleWalls.Count];
        for (int i = 0; i < _grid.DestructibleWalls.Count; ++i)
        {
            GridDestructibleWallDef w = _grid.DestructibleWalls[i];
            int idx = w.Y * _cols + w.X;
            _initialTileFlags[idx] = GridTileFlags.Solid;
            _cellToWallIndex[idx] = i;
            _wallInitialHp[i] = w.Hp;
        }

        for (int i = 0; i < _grid.LowBarriers.Count; ++i)
            _initialTileFlags[_grid.LowBarriers[i].Y * _cols + _grid.LowBarriers[i].X] = GridTileFlags.BlocksMove;

        _initialTileFlags[_grid.Core.Y * _cols + _grid.Core.X] = GridTileFlags.Solid;

        // Sort enemy types canonically and allocate one BFS field per distinct maxRangeCells.
        var sortedTypeNames = new List<string>(_cfg.EnemyTypes.Keys);
        sortedTypeNames.Sort(StringComparer.Ordinal);
        _enemyTypeNames = sortedTypeNames.ToArray();
        _enemyTypes = new GridEnemyTypeDef[_enemyTypeNames.Length];
        _enemyTypeBfsIndex = new int[_enemyTypeNames.Length];
        var typeIndexByName = new Dictionary<string, int>(StringComparer.Ordinal);
        var distinctRanges = new List<int>();
        for (int i = 0; i < _enemyTypeNames.Length; ++i)
        {
            typeIndexByName[_enemyTypeNames[i]] = i;
            GridEnemyTypeDef et = _cfg.EnemyTypes[_enemyTypeNames[i]];
            _enemyTypes[i] = et;
            int rIdx = distinctRanges.IndexOf(et.MaxRangeCells);
            if (rIdx < 0)
            {
                rIdx = distinctRanges.Count;
                distinctRanges.Add(et.MaxRangeCells);
            }
            _enemyTypeBfsIndex[i] = rIdx;
        }
        _bfsRanges = distinctRanges.ToArray();
        _bfsFields = new GridActionDistanceField[_bfsRanges.Length];
        for (int i = 0; i < _bfsFields.Length; ++i)
            _bfsFields[i] = new GridActionDistanceField(_cols, _rows);

        var entryIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < _grid.Entries.Count; ++i) entryIndexById[_grid.Entries[i].Id] = i;

        var flatSpawns = new List<PreparedWaveSpawn>();
        _waves = new PreparedWave[_cfg.WaveDirector.Waves.Count];
        int maxPossibleEnemies = 0;
        for (int wi = 0; wi < _cfg.WaveDirector.Waves.Count; ++wi)
        {
            GridWaveDef w = _cfg.WaveDirector.Waves[wi];
            int start = flatSpawns.Count;
            ulong entryMask = 0UL;
            for (int si = 0; si < w.Spawns.Count; ++si)
            {
                GridWaveSpawnGroupDef sg = w.Spawns[si];
                int eIdx = entryIndexById[sg.EntryId];
                int tIdx = typeIndexByName[sg.EnemyType];
                if (eIdx < 64) entryMask |= 1UL << eIdx;
                for (int c = 0; c < sg.Count; ++c)
                    flatSpawns.Add(new PreparedWaveSpawn(eIdx, tIdx));
            }
            int count = flatSpawns.Count - start;
            if (count > maxPossibleEnemies) maxPossibleEnemies = count;
            _waves[wi] = new PreparedWave(w.WarningTicks, w.GapTicks, w.InterWaveTicks, w.FirstEnemyHoldTicks, start, count, entryMask);
        }
        _waveSpawns = flatSpawns.ToArray();

        // Preallocate entity, projectile, sweep, and respawn BFS buffers for 0 B/tick steady-state execution.
        int enemyPoolCap = Math.Max(16, maxPossibleEnemies + 4);
        _enemies = new GridEnemyState[enemyPoolCap];
        _projectiles = new GridProjectileState[_cfg.Projectiles.MaxPool];
        _activeEnemySlots = new int[enemyPoolCap];
        _activeProjSlots = new int[_cfg.Projectiles.MaxPool];
        _sweepHits = new SweepHit[_cfg.Projectiles.MaxPool];
        _respawnBfsQueue = new int[cellCount];
        _respawnBfsVisited = new byte[cellCount];
        int assertDefCount = _cfg.RuleAssertions?.Count ?? 0;
        _assertionEventKinds = new GridPresentationEventKind[assertDefCount];
        for (int i = 0; i < assertDefCount; ++i)
        {
            string? ek = _cfg.RuleAssertions![i].EventKind;
            _assertionEventKinds[i] = !string.IsNullOrEmpty(ek) && Enum.TryParse(ek, ignoreCase: true, out GridPresentationEventKind parsed)
                ? parsed
                : GridPresentationEventKind.None;
        }

        RegisterActionBindings();
        Reset();
    }

    public BehaviorIrDocument Document => _doc;
    public GridActionConfig Config => _cfg;
    public ulong Tick => _tick;
    public ulong RngState => _rngState;
    public GridActionLifecycleState Lifecycle => _lifecycle;
    public GridActionDefeatReason DefeatReason => _defeatReason;
    public bool IsPaused => _lifecycle == GridActionLifecycleState.Paused;
    public bool IsTerminal => _lifecycle is GridActionLifecycleState.Victory or GridActionLifecycleState.Defeat or GridActionLifecycleState.Timeout;
    public bool ExitRequested => _exitRequested;
    public bool UsesOptimizedKernel => _useOptimizedKernel;
    public bool RecordsTickDigests => _recordTickDigests;
    public string RollingDigest => _rollingDigest;
    public string LastTickDigest => _lastTickDigest;
    public IReadOnlyList<string> TickDigests => _tickDigests;
    public int CoreHp => _coreHp;
    public int Kills => _kills;
    public long Score => _score;
    public int WallsBroken => _wallsBroken;
    public long FirstBreachTick => _firstBreachTick;
    public int CurrentWaveOneBased => Math.Min(_waves.Length, _waveIndex + 1);
    public int TotalWaves => _waves.Length;
    public int WavesCompleted => _wavesCompleted;
    public int ActiveEnemyCount => _activeEnemyCount;
    public int ActiveEnemyProjectileCount => _activeEnemyProjCount;
    public int ActivePlayerProjectileCount => _activePlayerProjCount;
    public int BfsRebuildCount => _bfsFields[0].RebuildCount;
    public bool IsWaveWarningActive => _lifecycle == GridActionLifecycleState.Playing && _wavePhase == WavePhase.Warning && _wavePhaseTimer > 0;
    public ulong ActiveWarningEntryMask => IsWaveWarningActive ? _waves[_waveIndex].EntryMask : 0UL;
    public ReadOnlySpan<byte> TileFlags => _tileFlags;
    public ReadOnlySpan<int> WallHps => _wallHp;
    public ReadOnlySpan<GridEnemyState> Enemies => _enemies;
    public ReadOnlySpan<GridProjectileState> Projectiles => _projectiles;
    public ReadOnlySpan<GridPresentationEvent> PendingEvents => _events.AsSpan(0, _eventCount);
    public IReadOnlyList<BehaviorRuleAssertionResult> AssertionResults
    {
        get
        {
            IReadOnlyList<BehaviorRuleAssertionDef>? defs = _cfg.RuleAssertions;
            if (defs is not null)
            {
                while (_materializedAssertionCount < _recordedAssertionCount)
                {
                    RecordedAssertion r = _recordedAssertions[_materializedAssertionCount++];
                    BehaviorRuleAssertionDef a = defs[r.DefIndex];
                    _assertionResults.Add(new BehaviorRuleAssertionResult(
                        a.Name, r.Tick, r.Passed, a.Metric, r.Actual, a.Op, a.Expected,
                        $"{a.Metric}={r.Actual} (expected {a.Op} {a.Expected})"));
                }
            }
            return _assertionResults;
        }
    }
    public IReadOnlyList<string> EnemyTypeNames => _enemyTypeNames;

    public GridPlayerSnapshot PlayerSnapshot => new(
        _playerAlive, _playerX, _playerY, _playerDir,
        _playerReserveLives, _playerRespawnTimer, _playerInvulnTicks, _playerFireCooldown, _playerRecoilTicks);

    public int GetDistanceToCoreFiringCell(int cx, int cy, int bfsIndex = 0) =>
        _bfsFields[bfsIndex].GetDistance(cx, cy);

    public void ClearPendingEvents() => _eventCount = 0;

    public void SetInputStream(IReadOnlyList<BehaviorInputEvent> events)
    {
        _inputStream.Clear();
        if (events is not null && events.Count > 0)
        {
            _inputStream.AddRange(events);
            _inputStream.Sort(static (a, b) =>
            {
                int c = a.Tick.CompareTo(b.Tick);
                return c != 0 ? c : a.Sequence.CompareTo(b.Sequence);
            });
        }
        _inputCursor = 0;
    }

    public void Reset()
    {
        _tick = 0UL;
        _rngState = _doc.Rng?.Seed ?? 0UL;
        _lifecycle = GridActionLifecycleState.Playing;
        _defeatReason = GridActionDefeatReason.None;
        _coreHp = _grid.Core.Hp;
        _kills = 0;
        _score = 0L;
        _wallsBroken = 0;
        _firstBreachTick = -1L;
        _playerDeaths = 0;
        _nextStableId = 1;
        _exitRequested = false;

        Array.Copy(_initialTileFlags, _tileFlags, _initialTileFlags.Length);
        Array.Copy(_wallInitialHp, _wallHp, _wallInitialHp.Length);
        Array.Clear(_wallDamageAccum);
        Array.Clear(_enemies);
        Array.Clear(_projectiles);
        _activeEnemyCount = 0;
        _activeEnemySlotCount = 0;
        _activePlayerProjCount = 0;
        _activeEnemyProjCount = 0;
        _activeProjSlotCount = 0;
        _eventCount = 0;
        _recordedAssertionCount = 0;
        _materializedAssertionCount = 0;
        _assertionResults.Clear();
        _tickDigests.Clear();

        Array.Clear(_moveHeld);
        Array.Clear(_movePulseThisTick);
        Array.Clear(_movePressedSeq);
        _pressSeqCounter = 0UL;
        _fireHeld = false;
        _firePulseThisTick = false;
        _bufferedDir = -1;
        _bufferedDirExpireTick = 0UL;
        _inputCursor = 0;

        _playerAlive = true;
        _playerX = CellCenter(_grid.PlayerSpawn.X);
        _playerY = CellCenter(_grid.PlayerSpawn.Y);
        _playerDir = _grid.PlayerSpawn.Facing;
        _playerReserveLives = _cfg.Player.ReserveLives;
        _playerRespawnTimer = 0;
        _playerInvulnTicks = 0;
        _playerFireCooldown = 0;
        _playerRecoilTicks = 0;

        _waveIndex = 0;
        _wavesCompleted = 0;
        _allWavesSpawned = false;
        EnterWave(0, emitWaveStart: false);

        for (int i = 0; i < _bfsFields.Length; ++i)
        {
            _bfsFields[i].ResetCount();
            _bfsFields[i].Rebuild(_tileFlags, _grid.Core.X, _grid.Core.Y, _bfsRanges[i], countRebuild: true);
        }
        _bfsDirty = false;
        _rollingDigest = new('0', 64);
        _lastTickDigest = new('0', 16);
    }

    public bool TryTogglePause()
    {
        if (_lifecycle == GridActionLifecycleState.Playing)
        {
            _lifecycle = GridActionLifecycleState.Paused;
            return true;
        }
        if (_lifecycle == GridActionLifecycleState.Paused)
        {
            _lifecycle = GridActionLifecycleState.Playing;
            return true;
        }
        return false;
    }

    public bool TryRequestRestart(bool isDebugRestart = false)
    {
        bool allowed = IsTerminal
            || string.Equals(_cfg.Lifecycle.RestartPolicy, "always", StringComparison.Ordinal)
            || (isDebugRestart && _cfg.Lifecycle.AllowDebugRestart);
        if (!allowed) return false;
        Reset();
        return true;
    }

    public void RequestExit() => _exitRequested = true;

    public void SetInputActionState(string actionId, string phase)
    {
        if (!_actionKindById.TryGetValue(actionId, out int kind)) return;
        ApplyActionKindInput(kind, phase);
    }

    // Advances simulation by 1 fixed tick, consuming any matching inputStream events for tick + 1.
    public void StepTick(ReadOnlySpan<BehaviorInputEvent> liveEvents = default)
    {
        // Consume meta inputs (exit/pause/restart) from liveEvents first even when paused or terminal.
        for (int i = 0; i < liveEvents.Length; ++i)
            ApplyLiveEventMetaOrQueue(liveEvents[i], metaOnly: true);

        // Also inspect scheduled inputStream events for the next tick's meta actions.
        ulong nextTick = _tick + 1UL;
        int streamStart = _inputCursor;
        while (_inputCursor < _inputStream.Count && _inputStream[_inputCursor].Tick <= nextTick)
            _inputCursor++;
        int streamEnd = _inputCursor;

        for (int i = streamStart; i < streamEnd; ++i)
        {
            if (_inputStream[i].Tick == nextTick)
                ApplyLiveEventMetaOrQueue(_inputStream[i], metaOnly: true);
        }

        if (_lifecycle != GridActionLifecycleState.Playing)
            return;

        _tick = nextTick;
        Array.Clear(_movePulseThisTick);
        _firePulseThisTick = false;

        for (int i = streamStart; i < streamEnd; ++i)
        {
            if (_inputStream[i].Tick == _tick)
                ApplyLiveEventMetaOrQueue(_inputStream[i], metaOnly: false);
        }
        for (int i = 0; i < liveEvents.Length; ++i)
            ApplyLiveEventMetaOrQueue(liveEvents[i], metaOnly: false);

        StepPlayerRespawnAndTimers();
        StepPlayerMotorAndFire();
        StepWaveDirector();
        StepEnemies();
        StepProjectilesTwoPhase();

        if (_bfsDirty)
        {
            for (int i = 0; i < _bfsFields.Length; ++i)
                _bfsFields[i].Rebuild(_tileFlags, _grid.Core.X, _grid.Core.Y, _bfsRanges[i], countRebuild: true);
            _bfsDirty = false;
        }

        EvaluateOutcome();
        EvaluateRuleAssertions();

        if (_recordTickDigests)
            UpdateTickDigest();
    }

    public long GetMetric(string metric) => metric switch
    {
        "tick" => (long)_tick,
        "coreHp" => _coreHp,
        "kills" => _kills,
        "score" => _score,
        "reserveLives" => _playerReserveLives,
        "playerAlive" => _playerAlive ? 1L : 0L,
        "playerDeaths" => _playerDeaths,
        "wallsBroken" => _wallsBroken,
        "firstBreachTick" => _firstBreachTick,
        "waveIndex" => CurrentWaveOneBased,
        "wavesCompleted" => _wavesCompleted,
        "activeEnemies" => _activeEnemyCount,
        "activeEnemyProjectiles" => _activeEnemyProjCount,
        "activePlayerProjectiles" => _activePlayerProjCount,
        "bfsRebuildCount" => BfsRebuildCount,
        "outcomeCode" => _lifecycle switch
        {
            GridActionLifecycleState.Victory => 1L,
            GridActionLifecycleState.Defeat => 2L,
            GridActionLifecycleState.Timeout => 3L,
            _ => 0L,
        },
        "defeatReasonCode" => (long)_defeatReason,
        "playerCellX" => _playerX / _unit,
        "playerCellY" => _playerY / _unit,
        "playerDir" => (long)_playerDir,
        _ => 0L,
    };

    public Dictionary<string, long> CaptureCounters() => new(StringComparer.Ordinal)
    {
        ["coreHp"] = _coreHp,
        ["kills"] = _kills,
        ["score"] = _score,
        ["reserveLives"] = _playerReserveLives,
        ["wallsBroken"] = _wallsBroken,
        ["firstBreachTick"] = _firstBreachTick,
        ["wavesCompleted"] = _wavesCompleted,
        ["activeEnemies"] = _activeEnemyCount,
        ["outcomeCode"] = GetMetric("outcomeCode"),
        ["defeatReasonCode"] = (long)_defeatReason,
    };

    public void ToWorldPosition(int xUnits, int yUnits, out double wx, out double wy, out double wz)
    {
        wx = _grid.OriginWorld[0] + (xUnits / (double)_unit) * _grid.CellSize;
        wy = _grid.OriginWorld[1];
        wz = _grid.OriginWorld[2] + (yUnits / (double)_unit) * _grid.CellSize;
    }

    public static float DirToYawRadians(GridDir dir) => dir switch
    {
        GridDir.South => 0.0f,
        GridDir.East => MathF.PI * 0.5f,
        GridDir.North => MathF.PI,
        GridDir.West => -MathF.PI * 0.5f,
        _ => 0.0f,
    };

    private void RegisterActionBindings()
    {
        _actionKindById["moveN"] = 0;
        _actionKindById["moveE"] = 1;
        _actionKindById["moveS"] = 2;
        _actionKindById["moveW"] = 3;
        _actionKindById["fire"] = 4;
        _actionKindById["pause"] = 5;
        _actionKindById["restart"] = 6;
        _actionKindById["exit"] = 7;

        if (_doc.InputBindings is null) return;
        for (int i = 0; i < _doc.InputBindings.Count; ++i)
        {
            BehaviorInputBinding ib = _doc.InputBindings[i];
            int kind = (ib.Kind ?? ib.ActionId) switch
            {
                "moveN" => 0,
                "moveE" => 1,
                "moveS" => 2,
                "moveW" => 3,
                "fire" => 4,
                "pause" => 5,
                "restart" => 6,
                "exit" => 7,
                _ => -1,
            };
            if (kind >= 0) _actionKindById[ib.ActionId] = kind;
        }
    }

    private void ApplyLiveEventMetaOrQueue(in BehaviorInputEvent ev, bool metaOnly)
    {
        if (!_actionKindById.TryGetValue(ev.ActionId, out int kind)) return;
        bool isMeta = kind >= 5;
        if (metaOnly != isMeta) return;
        ApplyActionKindInput(kind, ev.Phase ?? "pulse");
    }

    private void ApplyActionKindInput(int kind, string phase)
    {
        bool isPress = string.Equals(phase, "press", StringComparison.Ordinal);
        bool isHold = string.Equals(phase, "hold", StringComparison.Ordinal);
        bool isRelease = string.Equals(phase, "release", StringComparison.Ordinal);
        bool isPulse = string.Equals(phase, "pulse", StringComparison.Ordinal);

        if (kind is >= 0 and <= 3)
        {
            if (isPress)
            {
                _moveHeld[kind] = true;
                _movePressedSeq[kind] = ++_pressSeqCounter;
                _bufferedDir = kind;
                _bufferedDirExpireTick = _tick + (ulong)_cfg.Player.TurnBufferTicks;
            }
            else if (isHold)
            {
                if (!_moveHeld[kind])
                {
                    _moveHeld[kind] = true;
                    _movePressedSeq[kind] = ++_pressSeqCounter;
                    _bufferedDir = kind;
                    _bufferedDirExpireTick = _tick + (ulong)_cfg.Player.TurnBufferTicks;
                }
            }
            else if (isRelease)
            {
                _moveHeld[kind] = false;
            }
            else if (isPulse)
            {
                _movePulseThisTick[kind] = true;
                _movePressedSeq[kind] = ++_pressSeqCounter;
                _bufferedDir = kind;
                _bufferedDirExpireTick = _tick + (ulong)_cfg.Player.TurnBufferTicks;
            }
        }
        else if (kind == 4)
        {
            if (isPress || isHold) _fireHeld = true;
            else if (isRelease) _fireHeld = false;
            else if (isPulse) _firePulseThisTick = true;
        }
        else if (kind == 5 && (isPress || isPulse))
        {
            TryTogglePause();
        }
        else if (kind == 6 && (isPress || isPulse))
        {
            TryRequestRestart(isDebugRestart: false);
        }
        else if (kind == 7 && (isPress || isPulse))
        {
            RequestExit();
        }
    }

    private void StepPlayerRespawnAndTimers()
    {
        if (_playerInvulnTicks > 0) _playerInvulnTicks--;
        if (_playerFireCooldown > 0) _playerFireCooldown--;
        if (_playerRecoilTicks > 0) _playerRecoilTicks--;

        if (!_playerAlive && _playerReserveLives > 0)
        {
            if (_playerRespawnTimer > 0) _playerRespawnTimer--;
            if (_playerRespawnTimer == 0)
                RespawnPlayerAtNearestSafeCell();
        }
    }

    private void RespawnPlayerAtNearestSafeCell()
    {
        int hw = _cfg.Player.HalfExtentUnits;
        int sx = _grid.PlayerSpawn.X;
        int sy = _grid.PlayerSpawn.Y;
        int chosenX = sx, chosenY = sy;

        if (!IsCellSafeForPlayerRespawn(sx, sy, hw))
        {
            Array.Clear(_respawnBfsVisited);
            int head = 0, tail = 0;
            int startIdx = sy * _cols + sx;
            _respawnBfsVisited[startIdx] = 1;
            _respawnBfsQueue[tail++] = startIdx;
            bool found = false;
            while (head < tail && !found)
            {
                int u = _respawnBfsQueue[head++];
                int ux = u % _cols;
                int uy = u / _cols;
                for (int i = 0; i < 4; ++i)
                {
                    int d = _dirTieOrder[i];
                    int vx = ux + DirDx(d);
                    int vy = uy + DirDy(d);
                    if ((uint)vx >= (uint)_cols || (uint)vy >= (uint)_rows) continue;
                    int v = vy * _cols + vx;
                    if (_respawnBfsVisited[v] != 0) continue;
                    _respawnBfsVisited[v] = 1;
                    if ((_tileFlags[v] & GridTileFlags.BlocksMove) != 0) continue;
                    if (IsCellSafeForPlayerRespawn(vx, vy, hw))
                    {
                        chosenX = vx;
                        chosenY = vy;
                        found = true;
                        break;
                    }
                    _respawnBfsQueue[tail++] = v;
                }
            }
        }

        _playerReserveLives--;
        _playerAlive = true;
        _playerX = CellCenter(chosenX);
        _playerY = CellCenter(chosenY);
        _playerDir = _grid.PlayerSpawn.Facing;
        _playerInvulnTicks = _cfg.Player.RespawnInvulnTicks;
        _playerFireCooldown = 0;
        _playerRecoilTicks = 0;
        EmitEvent(GridPresentationEventKind.PlayerRespawned, _playerX, _playerY, _playerDir, 0, _playerReserveLives);
    }

    private bool IsCellSafeForPlayerRespawn(int cx, int cy, int hw)
    {
        if ((_tileFlags[cy * _cols + cx] & GridTileFlags.BlocksMove) != 0) return false;
        int px = CellCenter(cx);
        int py = CellCenter(cy);
        for (int i = 0; i < _enemies.Length; ++i)
        {
            if (!_enemies[i].Active) continue;
            int ehw = _enemyTypes[_enemies[i].TypeIndex].HalfExtentUnits;
            if (AabbOverlaps(px, py, hw, _enemies[i].X, _enemies[i].Y, ehw)) return false;
        }
        return true;
    }

    private void StepPlayerMotorAndFire()
    {
        if (!_playerAlive) return;

        int curDir = (int)_playerDir;
        int hw = _cfg.Player.HalfExtentUnits;
        int speed = _cfg.Player.SpeedUnitsPerTick;
        int snapTol = _cfg.Player.CenterSnapUnits;

        // Expire stale turn buffer.
        if (_bufferedDir >= 0 && _tick > _bufferedDirExpireTick)
            _bufferedDir = -1;

        // Select most recently pressed still-held move direction (fixed tie order).
        int heldDir = -1;
        ulong bestSeq = 0UL;
        for (int i = 0; i < 4; ++i)
        {
            int d = _dirTieOrder[i];
            if (!_moveHeld[d] && !_movePulseThisTick[d]) continue;
            ulong seq = _movePressedSeq[d];
            if (heldDir < 0 || seq > bestSeq)
            {
                heldDir = d;
                bestSeq = seq;
            }
        }

        // First test buffered perpendicular turn before regular movement so corner turns trigger crisply.
        bool turnedThisTick = false;
        bool snappedCrossAxis = false;
        if (_bufferedDir >= 0 && _bufferedDir != curDir && _bufferedDir != Opposite(curDir))
        {
            if (TryPerpendicularTurn(_bufferedDir, hw, snapTol, requireOpenForward: true, out snappedCrossAxis))
            {
                curDir = _bufferedDir;
                _playerDir = (GridDir)curDir;
                _bufferedDir = -1;
                turnedThisTick = true;
            }
        }

        int moveDir = -1;
        if (turnedThisTick)
        {
            // When cross-axis center snap occurred, complete snap on this tick without diagonal step+snap speedup.
            moveDir = snappedCrossAxis ? -1 : curDir;
        }
        else if (heldDir >= 0)
        {
            if (heldDir == curDir)
            {
                moveDir = curDir;
            }
            else if (heldDir == Opposite(curDir))
            {
                _playerDir = (GridDir)heldDir;
                curDir = heldDir;
                _bufferedDir = -1;
                moveDir = curDir;
            }
            else
            {
                // Perpendicular held direction.
                if (TryPerpendicularTurn(heldDir, hw, snapTol, requireOpenForward: true, out snappedCrossAxis))
                {
                    _playerDir = (GridDir)heldDir;
                    curDir = heldDir;
                    _bufferedDir = -1;
                    moveDir = snappedCrossAxis ? -1 : curDir;
                }
                else
                {
                    bool stillHoldingOld = _moveHeld[curDir] || _movePulseThisTick[curDir];
                    int oldForwardSpace = ComputeAllowedStep(_playerX, _playerY, curDir, 1, hw, selfEnemyIndex: -1);
                    if (stillHoldingOld && oldForwardSpace > 0)
                    {
                        // Keep sliding along corridor toward corner opening while holding both dirs.
                        _bufferedDir = heldDir;
                        _bufferedDirExpireTick = _tick + (ulong)_cfg.Player.TurnBufferTicks;
                        moveDir = curDir;
                    }
                    else
                    {
                        // Stationary against wall or explicitly released old dir: rotate to face wall (enables wall-facing fire).
                        TryPerpendicularTurn(heldDir, hw, snapTol, requireOpenForward: false, out snappedCrossAxis);
                        _playerDir = (GridDir)heldDir;
                        curDir = heldDir;
                        moveDir = snappedCrossAxis ? -1 : curDir;
                    }
                }
            }
        }

        if (moveDir >= 0)
        {
            int allowed = ComputeAllowedStep(_playerX, _playerY, moveDir, speed, hw, selfEnemyIndex: -1);
            _playerX += DirDx(moveDir) * allowed;
            _playerY += DirDy(moveDir) * allowed;
        }

        // Firing: supports simultaneous move + held continuous fire and wall-facing shots.
        if ((_fireHeld || _firePulseThisTick)
            && _playerFireCooldown == 0
            && _activePlayerProjCount < _cfg.Player.MaxActiveProjectiles)
        {
            int muzzleOffset = Math.Max(0, hw - 1);
            int mx = _playerX + DirDx((int)_playerDir) * muzzleOffset;
            int my = _playerY + DirDy((int)_playerDir) * muzzleOffset;
            if (TrySpawnProjectile(isPlayer: true, mx, my, _playerDir))
            {
                _playerFireCooldown = _cfg.Player.FireCooldownTicks;
                _playerRecoilTicks = _cfg.Player.RecoilTicks;
                EmitEvent(GridPresentationEventKind.PlayerFired, mx, my, _playerDir, 0, 0);
            }
        }
    }

    private bool TryPerpendicularTurn(int targetDir, int hw, int snapTol, bool requireOpenForward, out bool snappedCrossAxis)
    {
        snappedCrossAxis = false;
        bool targetVertical = targetDir == 0 || targetDir == 2;
        int curCross = targetVertical ? _playerX : _playerY;
        int cellIdx = Math.Clamp(curCross / _unit, 0, (targetVertical ? _cols : _rows) - 1);
        int cellCenter = CellCenter(cellIdx);
        int delta = Math.Abs(curCross - cellCenter);
        if (delta > snapTol) return false;

        int candX = targetVertical ? cellCenter : _playerX;
        int candY = targetVertical ? _playerY : cellCenter;
        if (!IsPositionClearOfWorldAndVehicles(candX, candY, hw, selfEnemyIndex: -1, checkPlayer: false)) return false;

        if (requireOpenForward)
        {
            int forwardClear = ComputeAllowedStep(candX, candY, targetDir, 1, hw, selfEnemyIndex: -1);
            if (forwardClear < 1) return false;
        }

        snappedCrossAxis = candX != _playerX || candY != _playerY;
        _playerX = candX;
        _playerY = candY;
        return true;
    }

    private void EnterWave(int index, bool emitWaveStart)
    {
        _waveIndex = index;
        PreparedWave w = _waves[index];
        _waveQueueCursor = w.SpawnStart;
        _waveSpawnTimer = 0;
        if (emitWaveStart)
            EmitEvent(GridPresentationEventKind.WaveStarted, _coreCenterX, _coreCenterY, GridDir.North, index + 1, w.SpawnCount);

        if (w.WarningTicks > 0)
        {
            _wavePhase = WavePhase.Warning;
            _wavePhaseTimer = w.WarningTicks;
            EmitEntryWarningsForWave(w);
        }
        else
        {
            _wavePhase = WavePhase.Spawning;
            _wavePhaseTimer = 0;
        }
    }

    private void EmitEntryWarningsForWave(in PreparedWave w)
    {
        for (int i = 0; i < _grid.Entries.Count && i < 64; ++i)
        {
            if ((w.EntryMask & (1UL << i)) == 0UL) continue;
            GridEntryDef e = _grid.Entries[i];
            EmitEvent(GridPresentationEventKind.EntryWarning, CellCenter(e.X), CellCenter(e.Y), e.Facing, i, w.WarningTicks);
        }
    }

    private void StepWaveDirector()
    {
        if (_allWavesSpawned) return;
        PreparedWave w = _waves[_waveIndex];

        if (_wavePhase == WavePhase.Warning)
        {
            _wavePhaseTimer--;
            if (_wavePhaseTimer <= 0)
            {
                _wavePhase = WavePhase.Spawning;
                _waveSpawnTimer = 0;
            }
            return;
        }

        if (_wavePhase == WavePhase.Spawning)
        {
            if (_waveSpawnTimer > 0)
            {
                _waveSpawnTimer--;
                if (_waveSpawnTimer > 0) return;
            }

            int waveEnd = w.SpawnStart + w.SpawnCount;
            if (_waveQueueCursor < waveEnd)
            {
                PreparedWaveSpawn sp = _waveSpawns[_waveQueueCursor];
                GridEntryDef entry = _grid.Entries[sp.EntryIndex];
                GridEnemyTypeDef et = _enemyTypes[sp.TypeIndex];
                int ex = CellCenter(entry.X);
                int ey = CellCenter(entry.Y);

                // Occupied entry (by enemy OR player) defers spawn without losing quota or ending the wave early.
                if (IsPositionClearOfWorldAndVehicles(ex, ey, et.HalfExtentUnits, selfEnemyIndex: -1, checkPlayer: true))
                {
                    bool isFirstOfFirstWave = _waveIndex == 0 && _waveQueueCursor == w.SpawnStart;
                    int holdTicks = isFirstOfFirstWave ? w.FirstEnemyHoldTicks : 0;
                    if (TrySpawnEnemy(sp.TypeIndex, ex, ey, entry.Facing, holdTicks))
                    {
                        _waveQueueCursor++;
                        _waveSpawnTimer = w.GapTicks;
                    }
                }
            }

            if (_waveQueueCursor >= waveEnd)
                _wavePhase = WavePhase.WaitingClear;
            return;
        }

        if (_wavePhase == WavePhase.WaitingClear)
        {
            if (_activeEnemyCount == 0)
            {
                _wavesCompleted++;
                if (_waveIndex + 1 < _waves.Length)
                {
                    if (w.InterWaveTicks > 0)
                    {
                        _wavePhase = WavePhase.InterWaveDelay;
                        _wavePhaseTimer = w.InterWaveTicks;
                    }
                    else
                    {
                        EnterWave(_waveIndex + 1, emitWaveStart: true);
                    }
                }
                else
                {
                    _wavePhase = WavePhase.Exhausted;
                    _allWavesSpawned = true;
                }
            }
            return;
        }

        if (_wavePhase == WavePhase.InterWaveDelay)
        {
            _wavePhaseTimer--;
            if (_wavePhaseTimer <= 0)
                EnterWave(_waveIndex + 1, emitWaveStart: true);
        }
    }

    private bool TrySpawnEnemy(int typeIndex, int x, int y, GridDir facing, int holdTicks)
    {
        for (int i = 0; i < _enemies.Length; ++i)
        {
            if (_enemies[i].Active) continue;
            GridEnemyTypeDef et = _enemyTypes[typeIndex];
            int sid = _nextStableId++;
            _enemies[i] = new GridEnemyState
            {
                StableId = sid,
                TypeIndex = typeIndex,
                X = x,
                Y = y,
                Dir = facing,
                Hp = et.Hp,
                AiState = holdTicks > 0 ? GridEnemyAiState.Hold : GridEnemyAiState.Advance,
                StateTimer = holdTicks,
                BlockedWaitTicks = 0,
                AimFlashTicks = 0,
                HitFlashTicks = 0,
                Active = true,
            };
            _activeEnemyCount++;
            _activeEnemySlots[_activeEnemySlotCount++] = i;
            EmitEvent(GridPresentationEventKind.EnemySpawned, x, y, facing, sid, typeIndex);
            return true;
        }
        return false;
    }

    private void StepEnemies()
    {
        if (_useOptimizedKernel)
        {
            // O1: _activeEnemySlots is strictly StableId ASC because StableId is monotonic on spawn.
            for (int k = 0; k < _activeEnemySlotCount; ++k)
                StepSingleEnemy(_activeEnemySlots[k]);
            return;
        }
        // Baseline N0: scan full pool in deterministic StableId ascending order.
        int lastId = 0;
        for (int processed = 0; processed < _activeEnemyCount; ++processed)
        {
            int bestIdx = -1;
            int bestId = int.MaxValue;
            for (int i = 0; i < _enemies.Length; ++i)
            {
                if (!_enemies[i].Active) continue;
                int id = _enemies[i].StableId;
                if (id > lastId && id < bestId)
                {
                    bestId = id;
                    bestIdx = i;
                }
            }
            if (bestIdx < 0) break;
            lastId = bestId;
            StepSingleEnemy(bestIdx);
        }
    }

    private void StepSingleEnemy(int idx)
    {
        ref GridEnemyState e = ref _enemies[idx];
        GridEnemyTypeDef et = _enemyTypes[e.TypeIndex];
        if (e.AimFlashTicks > 0) e.AimFlashTicks--;
        if (e.HitFlashTicks > 0) e.HitFlashTicks--;

        bool hasLos = HasUnblockedCoreLos(e.X, e.Y, et.MaxRangeCells, out GridDir aimDir);

        if (e.AiState == GridEnemyAiState.Hold)
        {
            if (e.StateTimer > 0) e.StateTimer--;
            if (e.StateTimer <= 0) e.AiState = GridEnemyAiState.Advance;
            return;
        }

        if (e.AiState == GridEnemyAiState.Aim)
        {
            if (!hasLos)
            {
                e.AiState = GridEnemyAiState.Advance;
                e.StateTimer = 0;
                return;
            }
            e.Dir = aimDir;
            e.AimFlashTicks = 2;
            if (e.StateTimer > 0) e.StateTimer--;
            if (e.StateTimer <= 0)
            {
                int muzzleOffset = Math.Max(0, et.HalfExtentUnits - 1);
                int mx = e.X + DirDx((int)aimDir) * muzzleOffset;
                int my = e.Y + DirDy((int)aimDir) * muzzleOffset;
                if (TrySpawnProjectile(isPlayer: false, mx, my, aimDir, et.Damage))
                    EmitEvent(GridPresentationEventKind.EnemyFired, mx, my, aimDir, e.StableId, et.Damage);
                e.AiState = GridEnemyAiState.Cooldown;
                e.StateTimer = et.ShootCooldownTicks;
            }
            return;
        }

        if (e.AiState == GridEnemyAiState.Cooldown)
        {
            if (e.StateTimer > 0) e.StateTimer--;
            if (e.StateTimer <= 0)
            {
                if (hasLos)
                {
                    e.Dir = aimDir;
                    e.AiState = GridEnemyAiState.Aim;
                    e.StateTimer = et.AimTicks;
                    e.AimFlashTicks = 2;
                    EmitEvent(GridPresentationEventKind.EnemyAimStart, e.X, e.Y, aimDir, e.StableId, et.AimTicks);
                }
                else
                {
                    e.AiState = GridEnemyAiState.Advance;
                }
            }
            return;
        }

        // Advance state: enter Aim immediately upon unobstructed in-range core LOS.
        if (hasLos)
        {
            e.Dir = aimDir;
            e.AiState = GridEnemyAiState.Aim;
            e.StateTimer = et.AimTicks;
            e.BlockedWaitTicks = 0;
            e.AimFlashTicks = 2;
            EmitEvent(GridPresentationEventKind.EnemyAimStart, e.X, e.Y, aimDir, e.StableId, et.AimTicks);
            return;
        }

        int cx = e.X / _unit;
        int cy = e.Y / _unit;
        int centerX = CellCenter(cx);
        int centerY = CellCenter(cy);
        bool atCenter = e.X == centerX && e.Y == centerY;

        if (atCenter)
        {
            GridActionDistanceField bfs = _bfsFields[_enemyTypeBfsIndex[e.TypeIndex]];
            int bestDir = -1;
            int bestDist = int.MaxValue;
            for (int i = 0; i < 4; ++i)
            {
                int d = _dirTieOrder[i];
                int nx = cx + DirDx(d);
                int ny = cy + DirDy(d);
                if ((uint)nx >= (uint)_cols || (uint)ny >= (uint)_rows) continue;
                if ((_tileFlags[ny * _cols + nx] & GridTileFlags.BlocksMove) != 0) continue;
                int dist = bfs.GetDistance(nx, ny);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestDir = d;
                }
            }

            if (bestDir < 0) return;

            int primaryNx = cx + DirDx(bestDir);
            int primaryNy = cy + DirDy(bestDir);
            if (IsCellOccupiedByOtherVehicle(primaryNx, primaryNy, idx, et.HalfExtentUnits))
            {
                e.BlockedWaitTicks++;
                if (e.BlockedWaitTicks < et.RerouteWaitTicks)
                {
                    e.Dir = (GridDir)bestDir;
                    return;
                }

                // Wait threshold reached: pick best unoccupied passable neighbor.
                int altDir = -1;
                int altDist = int.MaxValue;
                for (int i = 0; i < 4; ++i)
                {
                    int d = _dirTieOrder[i];
                    int nx = cx + DirDx(d);
                    int ny = cy + DirDy(d);
                    if ((uint)nx >= (uint)_cols || (uint)ny >= (uint)_rows) continue;
                    if ((_tileFlags[ny * _cols + nx] & GridTileFlags.BlocksMove) != 0) continue;
                    if (IsCellOccupiedByOtherVehicle(nx, ny, idx, et.HalfExtentUnits)) continue;
                    int dist = bfs.GetDistance(nx, ny);
                    if (dist < altDist)
                    {
                        altDist = dist;
                        altDir = d;
                    }
                }
                if (altDir < 0) return;
                e.Dir = (GridDir)altDir;
            }
            else
            {
                e.BlockedWaitTicks = 0;
                e.Dir = (GridDir)bestDir;
            }
        }

        // Clamp step to land cleanly on the next cell center along e.Dir so BFS turns never overshoot.
        int dir = (int)e.Dir;
        int dx = DirDx(dir);
        int dy = DirDy(dir);
        int distToNextCenter = DistanceToNextCellCenter(e.X, e.Y, dir);
        int step = Math.Min(et.SpeedUnitsPerTick, distToNextCenter);
        int allowed = ComputeAllowedStep(e.X, e.Y, dir, step, et.HalfExtentUnits, selfEnemyIndex: idx);
        if (allowed == 0)
        {
            e.BlockedWaitTicks++;
            if (!atCenter && e.BlockedWaitTicks >= et.RerouteWaitTicks)
            {
                e.Dir = (GridDir)Opposite(dir);
                e.BlockedWaitTicks = 0;
            }
            return;
        }
        e.BlockedWaitTicks = 0;
        e.X += dx * allowed;
        e.Y += dy * allowed;
    }

    private int DistanceToNextCellCenter(int x, int y, int dir)
    {
        int coord = (dir == 1 || dir == 3) ? x : y;
        int rem = coord % _unit;
        if (dir == 1 || dir == 2)
        {
            if (rem < _halfUnit) return _halfUnit - rem;
            return _unit - rem + _halfUnit;
        }
        else
        {
            if (rem > _halfUnit) return rem - _halfUnit;
            return rem + _halfUnit;
        }
    }

    private bool HasUnblockedCoreLos(int x, int y, int maxRangeCells, out GridDir aimDir)
    {
        aimDir = GridDir.North;
        int cx = x / _unit;
        int cy = y / _unit;
        if (x == _coreCenterX && cy != _grid.Core.Y)
        {
            int distCells = Math.Abs(_grid.Core.Y - cy);
            if (distCells > maxRangeCells) return false;
            int stepY = _grid.Core.Y > cy ? 1 : -1;
            for (int ty = cy + stepY; ty != _grid.Core.Y; ty += stepY)
                if ((_tileFlags[ty * _cols + cx] & GridTileFlags.BlocksShot) != 0) return false;
            aimDir = stepY > 0 ? GridDir.South : GridDir.North;
            return true;
        }
        if (y == _coreCenterY && cx != _grid.Core.X)
        {
            int distCells = Math.Abs(_grid.Core.X - cx);
            if (distCells > maxRangeCells) return false;
            int stepX = _grid.Core.X > cx ? 1 : -1;
            for (int tx = cx + stepX; tx != _grid.Core.X; tx += stepX)
                if ((_tileFlags[cy * _cols + tx] & GridTileFlags.BlocksShot) != 0) return false;
            aimDir = stepX > 0 ? GridDir.East : GridDir.West;
            return true;
        }
        return false;
    }

    private bool IsCellOccupiedByOtherVehicle(int cx, int cy, int selfEnemyIdx, int hw)
    {
        int px = CellCenter(cx);
        int py = CellCenter(cy);
        if (_playerAlive && AabbOverlaps(px, py, hw, _playerX, _playerY, _cfg.Player.HalfExtentUnits))
            return true;
        if (_useOptimizedKernel)
        {
            for (int k = 0; k < _activeEnemySlotCount; ++k)
            {
                int i = _activeEnemySlots[k];
                if (i == selfEnemyIdx) continue;
                int ohw = _enemyTypes[_enemies[i].TypeIndex].HalfExtentUnits;
                if (AabbOverlaps(px, py, hw, _enemies[i].X, _enemies[i].Y, ohw))
                    return true;
            }
            return false;
        }
        for (int i = 0; i < _enemies.Length; ++i)
        {
            if (i == selfEnemyIdx || !_enemies[i].Active) continue;
            int ohw = _enemyTypes[_enemies[i].TypeIndex].HalfExtentUnits;
            if (AabbOverlaps(px, py, hw, _enemies[i].X, _enemies[i].Y, ohw))
                return true;
        }
        return false;
    }

    private bool TrySpawnProjectile(bool isPlayer, int x, int y, GridDir dir, int? damageOverride = null)
    {
        GridProjectileFactionDef def = isPlayer ? _cfg.Projectiles.Player : _cfg.Projectiles.Enemy;
        for (int i = 0; i < _projectiles.Length; ++i)
        {
            if (_projectiles[i].Active) continue;
            _projectiles[i] = new GridProjectileState
            {
                StableId = _nextStableId++,
                IsPlayer = isPlayer,
                X = x,
                Y = y,
                Dir = dir,
                SpeedUnitsPerTick = def.SpeedUnitsPerTick,
                MaxRangeUnits = def.MaxRangeUnits,
                TraveledUnits = 0,
                Damage = damageOverride ?? def.Damage,
                CanBreakWalls = def.CanBreakWalls,
                Active = true,
            };
            if (isPlayer) _activePlayerProjCount++;
            else _activeEnemyProjCount++;
            _activeProjSlots[_activeProjSlotCount++] = i;
            return true;
        }
        return false;
    }

    private void StepProjectilesTwoPhase()
    {
        int hitCount = 0;
        // Phase A: read-only cardinal swept-segment collection in StableId ASC order.
        if (_useOptimizedKernel)
        {
            for (int k = 0; k < _activeProjSlotCount; ++k)
            {
                SweepHit h = SweepSingleProjectile(_activeProjSlots[k]);
                if (h.Kind != SweepHitKind.None)
                    _sweepHits[hitCount++] = h;
            }
        }
        else
        {
            int totalActive = _activePlayerProjCount + _activeEnemyProjCount;
            int lastId = 0;
            for (int processed = 0; processed < totalActive; ++processed)
            {
                int bestIdx = -1;
                int bestId = int.MaxValue;
                for (int i = 0; i < _projectiles.Length; ++i)
                {
                    if (!_projectiles[i].Active) continue;
                    int id = _projectiles[i].StableId;
                    if (id > lastId && id < bestId)
                    {
                        bestId = id;
                        bestIdx = i;
                    }
                }
                if (bestIdx < 0) break;
                lastId = bestId;

                SweepHit h = SweepSingleProjectile(bestIdx);
                if (h.Kind != SweepHitKind.None)
                    _sweepHits[hitCount++] = h;
            }
        }

        // Phase B: unified settlement of hits, damage, destruction, and remaining motion.
        Array.Clear(_wallDamageAccum);
        bool playerHitFatal = false;
        int coreDamageAccum = 0;

        for (int hi = 0; hi < hitCount; ++hi)
        {
            SweepHit h = _sweepHits[hi];
            ref GridProjectileState p = ref _projectiles[h.ProjIndex];
            int dx = DirDx((int)p.Dir);
            int dy = DirDy((int)p.Dir);
            p.X += dx * h.HitDist;
            p.Y += dy * h.HitDist;
            p.TraveledUnits += h.HitDist;
            DeactivateProjectile(h.ProjIndex);

            if (h.Kind == SweepHitKind.Wall)
            {
                if (h.WallIndex >= 0 && p.CanBreakWalls)
                {
                    _wallDamageAccum[h.WallIndex] += p.Damage;
                }
                else
                {
                    EmitEvent(GridPresentationEventKind.ShotBlockedHardWall, p.X, p.Y, p.Dir, p.StableId, h.WallIndex);
                }
            }
            else if (h.Kind == SweepHitKind.Vehicle)
            {
                if (p.IsPlayer)
                {
                    for (int ei = 0; ei < _enemies.Length; ++ei)
                    {
                        if (_enemies[ei].Active && _enemies[ei].StableId == h.TargetStableId)
                        {
                            _enemies[ei].Hp -= p.Damage;
                            _enemies[ei].HitFlashTicks = 4;
                            break;
                        }
                    }
                }
                else
                {
                    if (_playerInvulnTicks > 0)
                        EmitEvent(GridPresentationEventKind.ShotBlockedInvuln, p.X, p.Y, p.Dir, p.StableId, 0);
                    else
                        playerHitFatal = true;
                }
            }
            else if (h.Kind == SweepHitKind.Core)
            {
                if (!p.IsPlayer)
                    coreDamageAccum += p.Damage;
                else
                    EmitEvent(GridPresentationEventKind.ShotBlockedHardWall, p.X, p.Y, p.Dir, p.StableId, -1);
            }
        }

        // Advance surviving projectiles that did not hit anything.
        if (_useOptimizedKernel)
        {
            for (int k = _activeProjSlotCount - 1; k >= 0; --k)
            {
                int i = _activeProjSlots[k];
                ref GridProjectileState p = ref _projectiles[i];
                int step = Math.Min(p.SpeedUnitsPerTick, p.MaxRangeUnits - p.TraveledUnits);
                p.X += DirDx((int)p.Dir) * step;
                p.Y += DirDy((int)p.Dir) * step;
                p.TraveledUnits += step;
                if (p.TraveledUnits >= p.MaxRangeUnits || p.X < 0 || p.X >= _arenaW || p.Y < 0 || p.Y >= _arenaH)
                    DeactivateProjectile(i);
            }
        }
        else
        {
            for (int i = 0; i < _projectiles.Length; ++i)
            {
                if (!_projectiles[i].Active) continue;
                ref GridProjectileState p = ref _projectiles[i];
                int step = Math.Min(p.SpeedUnitsPerTick, p.MaxRangeUnits - p.TraveledUnits);
                p.X += DirDx((int)p.Dir) * step;
                p.Y += DirDy((int)p.Dir) * step;
                p.TraveledUnits += step;
                if (p.TraveledUnits >= p.MaxRangeUnits || p.X < 0 || p.X >= _arenaW || p.Y < 0 || p.Y >= _arenaH)
                    DeactivateProjectile(i);
            }
        }

        // Settle destructible walls (at most 1 destroy event per wall per tick; gap effective next tick).
        for (int wi = 0; wi < _wallDamageAccum.Length; ++wi)
        {
            int dmg = _wallDamageAccum[wi];
            if (dmg <= 0 || _wallHp[wi] <= 0) continue;
            GridDestructibleWallDef w = _grid.DestructibleWalls[wi];
            _wallHp[wi] = Math.Max(0, _wallHp[wi] - dmg);
            int wx = CellCenter(w.X);
            int wy = CellCenter(w.Y);
            if (_wallHp[wi] == 0)
            {
                _tileFlags[w.Y * _cols + w.X] = GridTileFlags.None;
                _bfsDirty = true;
                _wallsBroken++;
                if (_firstBreachTick < 0L) _firstBreachTick = (long)_tick;
                EmitEvent(GridPresentationEventKind.WallDestroyed, wx, wy, GridDir.North, wi, 0);
            }
            else
            {
                EmitEvent(GridPresentationEventKind.WallDamaged, wx, wy, GridDir.North, wi, _wallHp[wi]);
            }
        }

        // Settle enemy deaths in deterministic StableId ASC order.
        if (_useOptimizedKernel)
        {
            int k = 0;
            while (k < _activeEnemySlotCount)
            {
                int deadIdx = _activeEnemySlots[k];
                if (_enemies[deadIdx].Hp > 0) { k++; continue; }
                GridEnemyState dead = _enemies[deadIdx];
                _enemies[deadIdx].Active = false;
                _activeEnemyCount--;
                RemoveActiveSlot(_activeEnemySlots, ref _activeEnemySlotCount, k);
                _kills++;
                _score += _enemyTypes[dead.TypeIndex].Reward;
                EmitEvent(GridPresentationEventKind.EnemyDestroyed, dead.X, dead.Y, dead.Dir, dead.StableId, dead.TypeIndex);
            }
        }
        else
        {
            int lastDeadId = 0;
            while (true)
            {
                int deadIdx = -1;
                int deadId = int.MaxValue;
                for (int i = 0; i < _enemies.Length; ++i)
                {
                    if (_enemies[i].Active && _enemies[i].Hp <= 0 && _enemies[i].StableId > lastDeadId && _enemies[i].StableId < deadId)
                    {
                        deadId = _enemies[i].StableId;
                        deadIdx = i;
                    }
                }
                if (deadIdx < 0) break;
                lastDeadId = deadId;
                GridEnemyState dead = _enemies[deadIdx];
                _enemies[deadIdx].Active = false;
                _activeEnemyCount--;
                RemoveActiveSlotByValue(_activeEnemySlots, ref _activeEnemySlotCount, deadIdx);
                _kills++;
                _score += _enemyTypes[dead.TypeIndex].Reward;
                EmitEvent(GridPresentationEventKind.EnemyDestroyed, dead.X, dead.Y, dead.Dir, dead.StableId, dead.TypeIndex);
            }
        }

        // Settle player destruction.
        if (playerHitFatal && _playerAlive)
        {
            _playerAlive = false;
            _playerDeaths++;
            if (_playerReserveLives > 0)
                _playerRespawnTimer = _cfg.Player.RespawnDelayTicks;
            EmitEvent(GridPresentationEventKind.PlayerDestroyed, _playerX, _playerY, _playerDir, 0, _playerReserveLives);
        }

        // Settle core damage.
        if (coreDamageAccum > 0 && _coreHp > 0)
        {
            _coreHp = Math.Max(0, _coreHp - coreDamageAccum);
            EmitEvent(GridPresentationEventKind.CoreDamaged, _coreCenterX, _coreCenterY, GridDir.North, 0, _coreHp);
        }
    }

    private SweepHit SweepSingleProjectile(int projIdx)
    {
        GridProjectileState p = _projectiles[projIdx];
        int dir = (int)p.Dir;
        int step = Math.Min(p.SpeedUnitsPerTick, p.MaxRangeUnits - p.TraveledUnits);
        var best = new SweepHit { ProjIndex = projIdx, HitDist = int.MaxValue, Kind = SweepHitKind.None, TargetStableId = int.MaxValue, CellX = -1, CellY = -1, WallIndex = -1 };

        void Consider(int dist, SweepHitKind kind, int targetId, int cx, int cy, int wallIdx)
        {
            if (dist < 0 || dist > step) return;
            if (dist < best.HitDist
                || (dist == best.HitDist && kind < best.Kind)
                || (dist == best.HitDist && kind == best.Kind && targetId < best.TargetStableId))
            {
                best = new SweepHit { ProjIndex = projIdx, HitDist = dist, Kind = kind, TargetStableId = targetId, CellX = cx, CellY = cy, WallIndex = wallIdx };
            }
        }

        // 1. Exact cardinal grid traversal across all BlocksShot walls & arena bounds (zero tunneling).
        if (p.X < 0 || p.X >= _arenaW || p.Y < 0 || p.Y >= _arenaH)
        {
            Consider(0, SweepHitKind.Bounds, 0, -1, -1, -1);
            return best;
        }
        int cx = p.X / _unit;
        int cy = p.Y / _unit;
        int dist = 0;
        while (dist <= step)
        {
            int cIdx = cy * _cols + cx;
            if ((_tileFlags[cIdx] & GridTileFlags.BlocksShot) != 0 && !(cx == _grid.Core.X && cy == _grid.Core.Y))
            {
                Consider(dist, SweepHitKind.Wall, cIdx, cx, cy, _cellToWallIndex[cIdx]);
                break;
            }
            int nextDist;
            if (dir == 1) { nextDist = (cx + 1) * _unit - p.X; cx++; }
            else if (dir == 3) { nextDist = p.X - cx * _unit; cx--; }
            else if (dir == 2) { nextDist = (cy + 1) * _unit - p.Y; cy++; }
            else { nextDist = p.Y - cy * _unit; cy--; }

            if (nextDist > step) break;
            if ((uint)cx >= (uint)_cols || (uint)cy >= (uint)_rows)
            {
                Consider(nextDist, SweepHitKind.Bounds, 0, cx, cy, -1);
                break;
            }
            dist = nextDist;
        }

        // 2. Opposing-faction vehicles (exact cardinal ray vs AABB).
        if (p.IsPlayer)
        {
            if (_useOptimizedKernel)
            {
                for (int k = 0; k < _activeEnemySlotCount; ++k)
                {
                    int i = _activeEnemySlots[k];
                    int ehw = _enemyTypes[_enemies[i].TypeIndex].HalfExtentUnits;
                    if (TrySweepCardinalAabb(p.X, p.Y, dir, step, _enemies[i].X, _enemies[i].Y, ehw, out int dHit))
                        Consider(dHit, SweepHitKind.Vehicle, _enemies[i].StableId, -1, -1, -1);
                }
            }
            else
            {
                for (int i = 0; i < _enemies.Length; ++i)
                {
                    if (!_enemies[i].Active) continue;
                    int ehw = _enemyTypes[_enemies[i].TypeIndex].HalfExtentUnits;
                    if (TrySweepCardinalAabb(p.X, p.Y, dir, step, _enemies[i].X, _enemies[i].Y, ehw, out int dHit))
                        Consider(dHit, SweepHitKind.Vehicle, _enemies[i].StableId, -1, -1, -1);
                }
            }
        }
        else if (_playerAlive)
        {
            if (TrySweepCardinalAabb(p.X, p.Y, dir, step, _playerX, _playerY, _cfg.Player.HalfExtentUnits, out int dHit))
                Consider(dHit, SweepHitKind.Vehicle, 0, -1, -1, -1);
        }

        // 3. Core AABB (enemy shots damage core; player shots stop cleanly without harming core).
        if (TrySweepCardinalAabb(p.X, p.Y, dir, step, _coreCenterX, _coreCenterY, _grid.Core.HalfExtentUnits, out int coreHit))
            Consider(coreHit, SweepHitKind.Core, 0, _grid.Core.X, _grid.Core.Y, -1);

        return best;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TrySweepCardinalAabb(int px, int py, int dir, int step, int vx, int vy, int hw, out int entryDist)
    {
        entryDist = 0;
        bool horiz = dir == 1 || dir == 3;
        int perpP = horiz ? py : px;
        int perpV = horiz ? vy : vx;
        if (Math.Abs(perpP - perpV) > hw) return false;

        int axisP = horiz ? px : py;
        int axisV = horiz ? vx : vy;
        int minAhead, maxAhead;
        if (dir == 1 || dir == 2)
        {
            minAhead = (axisV - hw) - axisP;
            maxAhead = (axisV + hw) - axisP;
        }
        else
        {
            minAhead = axisP - (axisV + hw);
            maxAhead = axisP - (axisV - hw);
        }
        if (maxAhead < 0 || minAhead > step) return false;
        entryDist = minAhead > 0 ? minAhead : 0;
        return true;
    }

    private void DeactivateProjectile(int index)
    {
        if (!_projectiles[index].Active) return;
        bool isPlayer = _projectiles[index].IsPlayer;
        _projectiles[index].Active = false;
        if (isPlayer) _activePlayerProjCount--;
        else _activeEnemyProjCount--;
        RemoveActiveSlotByValue(_activeProjSlots, ref _activeProjSlotCount, index);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RemoveActiveSlot(int[] slots, ref int count, int pos)
    {
        int last = count - 1;
        for (int i = pos; i < last; ++i) slots[i] = slots[i + 1];
        count = last;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RemoveActiveSlotByValue(int[] slots, ref int count, int slotIndex)
    {
        for (int i = 0; i < count; ++i)
        {
            if (slots[i] == slotIndex)
            {
                RemoveActiveSlot(slots, ref count, i);
                return;
            }
        }
    }

    private void EvaluateOutcome()
    {
        // Defeat precedes Victory on same-tick conflicts (Spec 0394 R5).
        if (_coreHp <= 0)
        {
            _lifecycle = GridActionLifecycleState.Defeat;
            _defeatReason = GridActionDefeatReason.CoreDestroyed;
            EmitEvent(GridPresentationEventKind.OutcomeChanged, _coreCenterX, _coreCenterY, GridDir.North, (int)_lifecycle, (int)_defeatReason);
            return;
        }
        if (!_playerAlive && _playerReserveLives == 0)
        {
            _lifecycle = GridActionLifecycleState.Defeat;
            _defeatReason = GridActionDefeatReason.PlayerOutOfLives;
            EmitEvent(GridPresentationEventKind.OutcomeChanged, _playerX, _playerY, _playerDir, (int)_lifecycle, (int)_defeatReason);
            return;
        }
        if (_allWavesSpawned && _activeEnemyCount == 0 && _activeEnemyProjCount == 0)
        {
            _lifecycle = GridActionLifecycleState.Victory;
            _defeatReason = GridActionDefeatReason.None;
            EmitEvent(GridPresentationEventKind.OutcomeChanged, _coreCenterX, _coreCenterY, GridDir.North, (int)_lifecycle, 0);
            return;
        }
        if (_tick >= _doc.TotalTicks)
        {
            _lifecycle = GridActionLifecycleState.Timeout;
            EmitEvent(GridPresentationEventKind.OutcomeChanged, _coreCenterX, _coreCenterY, GridDir.North, (int)_lifecycle, 0);
        }
    }

    private void EvaluateRuleAssertions()
    {
        IReadOnlyList<BehaviorRuleAssertionDef>? defs = _cfg.RuleAssertions;
        if (defs is null || defs.Count == 0) return;
        for (int i = 0; i < defs.Count; ++i)
        {
            BehaviorRuleAssertionDef a = defs[i];
            bool trigger = a.When switch
            {
                "onTerminal" => IsTerminal,
                "onTick" => a.AtTick.HasValue && _tick == a.AtTick.Value,
                "onEvent" => HasPendingEventKind(_assertionEventKinds[i]),
                _ => false,
            };
            if (!trigger || _recordedAssertionCount >= _recordedAssertions.Length) continue;
            long actual = GetMetric(a.Metric);
            bool passed = a.Op switch
            {
                "==" => actual == a.Expected,
                "!=" => actual != a.Expected,
                "<" => actual < a.Expected,
                "<=" => actual <= a.Expected,
                ">" => actual > a.Expected,
                ">=" => actual >= a.Expected,
                _ => false,
            };
            _recordedAssertions[_recordedAssertionCount++] = new RecordedAssertion(i, _tick, actual, passed);
        }
    }

    private bool HasPendingEventKind(GridPresentationEventKind kind)
    {
        if (kind == GridPresentationEventKind.None) return false;
        for (int i = 0; i < _eventCount; ++i)
            if (_events[i].Kind == kind)
                return true;
        return false;
    }

    private int ComputeAllowedStep(int x, int y, int dir, int maxStep, int hw, int selfEnemyIndex)
    {
        if (maxStep <= 0) return 0;
        int allowed = maxStep;

        // 1. Arena boundaries.
        if (dir == 1) allowed = Math.Min(allowed, _arenaW - (x + hw));
        else if (dir == 3) allowed = Math.Min(allowed, x - hw);
        else if (dir == 2) allowed = Math.Min(allowed, _arenaH - (y + hw));
        else allowed = Math.Min(allowed, y - hw);
        if (allowed <= 0) return 0;

        // 2. Grid BlocksMove cells along travel axis over perpendicular half-open span [perp - hw, perp + hw - 1].
        if (dir == 1 || dir == 3)
        {
            int minRow = Math.Clamp((y - hw) / _unit, 0, _rows - 1);
            int maxRow = Math.Clamp((y + hw - 1) / _unit, 0, _rows - 1);
            if (dir == 1)
            {
                int leadStart = x + hw;
                int startCol = leadStart / _unit;
                int endCol = Math.Min(_cols - 1, (leadStart + allowed - 1) / _unit);
                for (int col = startCol; col <= endCol; ++col)
                {
                    bool blocked = false;
                    for (int row = minRow; row <= maxRow; ++row)
                        if ((_tileFlags[row * _cols + col] & GridTileFlags.BlocksMove) != 0) { blocked = true; break; }
                    if (blocked)
                    {
                        allowed = Math.Min(allowed, col * _unit - leadStart);
                        break;
                    }
                }
            }
            else
            {
                int leadStart = x - hw;
                int startCol = (leadStart - 1) / _unit;
                int endCol = Math.Max(0, (leadStart - allowed) / _unit);
                for (int col = startCol; col >= endCol; --col)
                {
                    bool blocked = false;
                    for (int row = minRow; row <= maxRow; ++row)
                        if ((_tileFlags[row * _cols + col] & GridTileFlags.BlocksMove) != 0) { blocked = true; break; }
                    if (blocked)
                    {
                        allowed = Math.Min(allowed, leadStart - (col + 1) * _unit);
                        break;
                    }
                }
            }
        }
        else
        {
            int minCol = Math.Clamp((x - hw) / _unit, 0, _cols - 1);
            int maxCol = Math.Clamp((x + hw - 1) / _unit, 0, _cols - 1);
            if (dir == 2)
            {
                int leadStart = y + hw;
                int startRow = leadStart / _unit;
                int endRow = Math.Min(_rows - 1, (leadStart + allowed - 1) / _unit);
                for (int row = startRow; row <= endRow; ++row)
                {
                    bool blocked = false;
                    for (int col = minCol; col <= maxCol; ++col)
                        if ((_tileFlags[row * _cols + col] & GridTileFlags.BlocksMove) != 0) { blocked = true; break; }
                    if (blocked)
                    {
                        allowed = Math.Min(allowed, row * _unit - leadStart);
                        break;
                    }
                }
            }
            else
            {
                int leadStart = y - hw;
                int startRow = (leadStart - 1) / _unit;
                int endRow = Math.Max(0, (leadStart - allowed) / _unit);
                for (int row = startRow; row >= endRow; --row)
                {
                    bool blocked = false;
                    for (int col = minCol; col <= maxCol; ++col)
                        if ((_tileFlags[row * _cols + col] & GridTileFlags.BlocksMove) != 0) { blocked = true; break; }
                    if (blocked)
                    {
                        allowed = Math.Min(allowed, leadStart - (row + 1) * _unit);
                        break;
                    }
                }
            }
        }
        if (allowed <= 0) return 0;

        // 3. Other living vehicles.
        if (selfEnemyIndex >= 0 && _playerAlive)
            allowed = Math.Min(allowed, ComputeVehicleGap(x, y, hw, _playerX, _playerY, _cfg.Player.HalfExtentUnits, dir, allowed));
        if (_useOptimizedKernel)
        {
            for (int k = 0; k < _activeEnemySlotCount; ++k)
            {
                int i = _activeEnemySlots[k];
                if (i == selfEnemyIndex) continue;
                int ohw = _enemyTypes[_enemies[i].TypeIndex].HalfExtentUnits;
                allowed = Math.Min(allowed, ComputeVehicleGap(x, y, hw, _enemies[i].X, _enemies[i].Y, ohw, dir, allowed));
                if (allowed <= 0) return 0;
            }
        }
        else
        {
            for (int i = 0; i < _enemies.Length; ++i)
            {
                if (i == selfEnemyIndex || !_enemies[i].Active) continue;
                int ohw = _enemyTypes[_enemies[i].TypeIndex].HalfExtentUnits;
                allowed = Math.Min(allowed, ComputeVehicleGap(x, y, hw, _enemies[i].X, _enemies[i].Y, ohw, dir, allowed));
                if (allowed <= 0) return 0;
            }
        }
        return Math.Max(0, allowed);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeVehicleGap(int ax, int ay, int ahw, int bx, int by, int bhw, int dir, int currentAllowed)
    {
        if (dir == 1 || dir == 3)
        {
            if (ay - ahw >= by + bhw || by - bhw >= ay + ahw) return currentAllowed;
            int gap = dir == 1 ? (bx - bhw) - (ax + ahw) : (ax - ahw) - (bx + bhw);
            return gap >= 0 && gap < currentAllowed ? gap : currentAllowed;
        }
        else
        {
            if (ax - ahw >= bx + bhw || bx - bhw >= ax + ahw) return currentAllowed;
            int gap = dir == 2 ? (by - bhw) - (ay + ahw) : (ay - ahw) - (by + bhw);
            return gap >= 0 && gap < currentAllowed ? gap : currentAllowed;
        }
    }

    private bool IsPositionClearOfWorldAndVehicles(int x, int y, int hw, int selfEnemyIndex, bool checkPlayer)
    {
        if (x - hw < 0 || x + hw > _arenaW || y - hw < 0 || y + hw > _arenaH) return false;
        int minCol = (x - hw) / _unit;
        int maxCol = (x + hw - 1) / _unit;
        int minRow = (y - hw) / _unit;
        int maxRow = (y + hw - 1) / _unit;
        for (int r = minRow; r <= maxRow; ++r)
            for (int c = minCol; c <= maxCol; ++c)
                if ((_tileFlags[r * _cols + c] & GridTileFlags.BlocksMove) != 0) return false;

        if (checkPlayer && _playerAlive && AabbOverlaps(x, y, hw, _playerX, _playerY, _cfg.Player.HalfExtentUnits))
            return false;
        if (_useOptimizedKernel)
        {
            for (int k = 0; k < _activeEnemySlotCount; ++k)
            {
                int i = _activeEnemySlots[k];
                if (i == selfEnemyIndex) continue;
                if (AabbOverlaps(x, y, hw, _enemies[i].X, _enemies[i].Y, _enemyTypes[_enemies[i].TypeIndex].HalfExtentUnits))
                    return false;
            }
            return true;
        }
        for (int i = 0; i < _enemies.Length; ++i)
        {
            if (i == selfEnemyIndex || !_enemies[i].Active) continue;
            if (AabbOverlaps(x, y, hw, _enemies[i].X, _enemies[i].Y, _enemyTypes[_enemies[i].TypeIndex].HalfExtentUnits))
                return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AabbOverlaps(int ax, int ay, int ahw, int bx, int by, int bhw) =>
        ax - ahw < bx + bhw && bx - bhw < ax + ahw && ay - ahw < by + bhw && by - bhw < ay + ahw;

    private void EmitEvent(GridPresentationEventKind kind, int xUnits, int yUnits, GridDir dir, int primaryId, int secondaryValue)
    {
        if (_eventCount >= _events.Length) return;
        _events[_eventCount++] = new GridPresentationEvent(_tick, kind, xUnits, yUnits, dir, primaryId, secondaryValue);
    }

    private void UpdateTickDigest()
    {
        _digestSb.Clear();
        _digestSb.Append("t=").Append(_tick)
            .Append("|s=").Append((int)_lifecycle)
            .Append("|dr=").Append((int)_defeatReason)
            .Append("|ch=").Append(_coreHp)
            .Append("|k=").Append(_kills)
            .Append("|sc=").Append(_score)
            .Append("|wb=").Append(_wallsBroken)
            .Append("|fbt=").Append(_firstBreachTick)
            .Append("|wi=").Append(_waveIndex)
            .Append("|wc=").Append(_wavesCompleted)
            .Append("|p=").Append(_playerAlive ? 1 : 0).Append(',').Append(_playerX).Append(',').Append(_playerY)
            .Append(',').Append((int)_playerDir).Append(',').Append(_playerReserveLives)
            .Append(',').Append(_playerRespawnTimer).Append(',').Append(_playerInvulnTicks).Append(',').Append(_playerFireCooldown)
            .Append("|w=");
        for (int i = 0; i < _wallHp.Length; ++i)
        {
            if (i > 0) _digestSb.Append(',');
            _digestSb.Append(_wallHp[i]);
        }
        _digestSb.Append("|e=");
        int lastE = 0;
        bool firstE = true;
        for (int p = 0; p < _activeEnemyCount; ++p)
        {
            int idx = -1, bestId = int.MaxValue;
            for (int i = 0; i < _enemies.Length; ++i)
            {
                if (_enemies[i].Active && _enemies[i].StableId > lastE && _enemies[i].StableId < bestId)
                {
                    bestId = _enemies[i].StableId;
                    idx = i;
                }
            }
            if (idx < 0) break;
            lastE = bestId;
            GridEnemyState e = _enemies[idx];
            if (!firstE) _digestSb.Append(';');
            firstE = false;
            _digestSb.Append(e.StableId).Append(':').Append(e.TypeIndex).Append(':').Append(e.X).Append(':').Append(e.Y)
                .Append(':').Append((int)e.Dir).Append(':').Append(e.Hp).Append(':').Append((int)e.AiState).Append(':').Append(e.StateTimer);
        }
        _digestSb.Append("|pr=");
        int lastP = 0;
        bool firstP = true;
        int totalP = _activePlayerProjCount + _activeEnemyProjCount;
        for (int k = 0; k < totalP; ++k)
        {
            int idx = -1, bestId = int.MaxValue;
            for (int i = 0; i < _projectiles.Length; ++i)
            {
                if (_projectiles[i].Active && _projectiles[i].StableId > lastP && _projectiles[i].StableId < bestId)
                {
                    bestId = _projectiles[i].StableId;
                    idx = i;
                }
            }
            if (idx < 0) break;
            lastP = bestId;
            GridProjectileState pr = _projectiles[idx];
            if (!firstP) _digestSb.Append(';');
            firstP = false;
            _digestSb.Append(pr.StableId).Append(':').Append(pr.IsPlayer ? 1 : 0).Append(':').Append(pr.X).Append(':').Append(pr.Y)
                .Append(':').Append((int)pr.Dir).Append(':').Append(pr.TraveledUnits);
        }

        string tickFull = Sha256Hex(_digestSb);
        _lastTickDigest = tickFull[..16];
        _tickDigests.Add(_lastTickDigest);

        _digestSb.Clear();
        _digestSb.Append(_rollingDigest).Append('|').Append(_lastTickDigest);
        _rollingDigest = Sha256Hex(_digestSb);
    }

    private string Sha256Hex(StringBuilder sb)
    {
        int maxBytes = Encoding.UTF8.GetMaxByteCount(sb.Length);
        if (maxBytes > _utf8Scratch.Length) _utf8Scratch = new byte[Math.Max(maxBytes, _utf8Scratch.Length * 2)];
        int written = Encoding.UTF8.GetBytes(sb.ToString(), _utf8Scratch);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(_utf8Scratch.AsSpan(0, written), hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int CellCenter(int cell) => cell * _unit + _halfUnit;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Opposite(int dir) => dir ^ 2;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DirDx(int d) => d == 1 ? 1 : d == 3 ? -1 : 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DirDy(int d) => d == 2 ? 1 : d == 0 ? -1 : 0;
}
