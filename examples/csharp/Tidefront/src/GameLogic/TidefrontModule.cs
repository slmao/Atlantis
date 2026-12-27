using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Atlantis.Engine;
using Atlantis.Gameplay;

namespace Tidefront.GameLogic;

public sealed class TidefrontRunConfig
{
    public string WaveFilePath { get; init; } = string.Empty;
    public string ProtectionFilePath { get; init; } = string.Empty;
    public string SceneSourcePath { get; init; } = string.Empty;
    public string ComponentsSourcePath { get; init; } = string.Empty;
    public string HostModeLabel { get; init; } = "headless";
    public TidefrontPolicyKind Policy { get; init; } = TidefrontPolicyKind.OpenLoopReplay;
    public ulong RngSeed { get; init; } = 20261227UL;
    public bool RecordSemanticTrace { get; init; } = true;
    public bool RecordWindowTiming { get; init; }
    public string? ProvenanceOutPath { get; init; }
    public string? SemanticTraceOutPath { get; init; }
    public string? WindowTimingOutPath { get; init; }
    public string? CaptureDir { get; init; }
    public IReadOnlyList<ulong>? CaptureTicks { get; init; }
}

// Deterministic public-SDK naval defense module enforcing strict artifact binding and zero-alloc steady ticks.
public sealed class TidefrontModule : IGameModule
{
    private const int MaxBoats = 32;
    private const int MaxHostileProj = 32;
    private const int BarrageCooldownTicks = 120;
    private const int BarrageDamage = 30;
    private const ulong HostileFireInterval = 90UL;
    private const ulong HostileProjLife = 12UL;
    private const float ProtectedMatrixEpsilon = 1e-5f;

    private static readonly string[] TurretKillerTags = { "t0", "t1", "t2", "t3" };
    private static readonly string[] HostileProjTags = BuildHostileProjTags();

    private struct BoatSlot
    {
        public bool Active;
        public int SpawnIndex;
        public int LogicalRank;
        public EntityGuid Entity;
        public ulong SpawnTick;
        public bool SpawnPoseVerified;
        public int Hp;
        public float X;
        public float Z;
        public float SpeedPerTick;
        public ulong MaxDwellTicks;
        public ulong NextHostileFireTick;
    }

    private struct HostileProjectileSlot
    {
        public bool Active;
        public ulong ExpireTick;
    }

    private struct TurretRuntime
    {
        public DefenseTurretConfig Config;
        public Vector3 BaseWorldPos;
        public int CooldownRemaining;
        public float BarrelYaw;
    }

    private readonly TidefrontRunConfig _config;
    private readonly TidefrontPolicyController _policy;
    private readonly TidefrontSemanticTrace _trace = new();
    private readonly WindowTimingAccumulator _windowTiming = new();
    private readonly BoatSlot[] _boats = new BoatSlot[MaxBoats];
    private readonly HostileProjectileSlot[] _hostileProjs = new HostileProjectileSlot[MaxHostileProj];
    private readonly TurretRuntime[] _turrets = new TurretRuntime[4];
    private readonly Matrix4x4[] _initialTurretWorld = new Matrix4x4[4];
    private readonly DefenseTurretConfig[] _initialTurretConfigs = new DefenseTurretConfig[4];
    private readonly Vector3[] _buoyPositions = new Vector3[2];
    private readonly float[] _buoyRadii = new float[2];
    private readonly EntityGuid[] _syncGuids = new EntityGuid[MaxBoats + 4];
    private readonly TransformData[] _syncTransforms = new TransformData[MaxBoats + 4];
    private readonly int[] _activeOrder = new int[MaxBoats];
    private readonly StringBuilder _idCsvScratch = new(128);
    private readonly StringBuilder _digestScratch = new(512);

    private TidefrontWaveSchedule? _schedule;
    private TidefrontProtectionPolicy? _protection;
    private EntityGuid[] _spawnEntityGuids = Array.Empty<EntityGuid>();
    private int[] _logicalRankBySpawnIndex = Array.Empty<int>();
    private Matrix4x4 _initialAnchorMatrix;
    private string _initialProtectedBaseSignature = string.Empty;
    private Matrix4x4 _baselineViewProj;
    private int _spawnCursor;
    private ulong _simTick;
    private int _barrageCooldown;
    private int _score;
    private int _wave1Score;
    private int _wave2Score;
    private int _harborBreaches;
    private int _invalidatedInputs;
    private int _captureCursor;
    private ulong _lastRecordedFrameIndex;
    private ulong _lastRenderedTick;
    private bool _hasRenderedTick;
    private bool _started;

    public TidefrontModule(TidefrontRunConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _policy = new TidefrontPolicyController(config.Policy);
    }

    public TidefrontProvenanceRecord? Provenance { get; private set; }
    public TidefrontSemanticTrace SemanticTrace => _trace;
    public TidefrontWaveSchedule? LoadedSchedule => _schedule;
    public TidefrontProtectionPolicy? LoadedProtection => _protection;
    public TidefrontWindowTimingReport WindowTimingReport => _windowTiming.Build();
    public string? FirstProtectedRuntimeViolation { get; private set; }
    public int Score => _score;
    public int Wave1Score => _wave1Score;
    public int Wave2Score => _wave2Score;
    public int HarborBreaches => _harborBreaches;
    public int InvalidatedInputs => _invalidatedInputs;
    public ulong CompletedTicks => _simTick;

    public static InputActionMap CreateDefaultInputActions() =>
        new InputActionMap().BindAction("FocusBarrage", KeyCode.Space);

    public void OnStart(IGameContext context)
    {
        Atlantis.Generated.AtlantisGeneratedComponents.VerifyAllLayouts();

        // Bind data artifacts strictly before world ticks start; never fall back to compiled defaults.
        _schedule = TidefrontWaveSchedule.LoadStrict(_config.WaveFilePath);
        _protection = TidefrontProtectionPolicy.LoadStrict(_config.ProtectionFilePath);
        if (_protection.SceneGuid != TidefrontLevel.LevelSceneGuid)
            throw new InvalidDataException($"[TF000] Protection sceneGuid {_protection.SceneGuid} != expected {TidefrontLevel.LevelSceneGuid}.");

        VerifyScenePreconditions(context);
        PrecomputeSpawnLookups(_schedule.Spawns);

        Provenance = BuildProvenance();
        if (!string.IsNullOrWhiteSpace(_config.ProvenanceOutPath))
        {
            string? dir = Path.GetDirectoryName(_config.ProvenanceOutPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_config.ProvenanceOutPath, Provenance.ToCanonicalJson(), new UTF8Encoding(false));
        }

        TransformData cam = context.World.GetTransform(TidefrontLevel.CameraEntity);
        _baselineViewProj = TidefrontLevel.BuildBaselineViewProjection(cam);

        Array.Clear(_boats);
        Array.Clear(_hostileProjs);
        _policy.Reset();
        _trace.Reset();
        FirstProtectedRuntimeViolation = null;
        _spawnCursor = 0;
        _simTick = 0;
        _barrageCooldown = 0;
        _score = 0;
        _wave1Score = 0;
        _wave2Score = 0;
        _harborBreaches = 0;
        _invalidatedInputs = 0;
        _captureCursor = 0;
        _lastRecordedFrameIndex = 0;
        _lastRenderedTick = 0;
        _hasRenderedTick = false;
        _started = true;
    }

    public void OnFixedTick(IGameContext context, float fixedDeltaTime)
    {
        if (!_started || _schedule is null) return;
        ulong tick = _simTick;
        if (_config.RecordSemanticTrace) _trace.BeginTick();

        StepInputOrPolicy(context, tick);
        StepSpawns(context, tick);
        StepCombat(context, tick);
        StepMovementAndSync(context, tick);
        StepTickEndObservation(context, tick);

        _simTick = tick + 1UL;
        if (_simTick >= _schedule.ScheduleEndTick + _schedule.TailObservationTicks)
            context.RequestExit();
    }

    public void OnUpdate(IGameContext context, float deltaTime)
    {
        if (!_started || _schedule is null) return;
        if (_config.RecordWindowTiming)
        {
            RenderFrameStats stats = context.Diagnostics.LastFrameStats;
            // Attribute LastFrameStats (produced after previous render) to its rendered tick and drop initial/unchanged frames.
            if (stats.FrameIndex > 0 && stats.FrameIndex != _lastRecordedFrameIndex && _hasRenderedTick)
            {
                _lastRecordedFrameIndex = stats.FrameIndex;
                ulong winStart = _schedule.ScheduleEndTick - TidefrontLevel.DefaultWindowLengthTicks;
                _windowTiming.SetMetadata(stats.ViewportWidth, stats.ViewportHeight, stats.ActivePresentMode.ToString());
                _windowTiming.Record(_lastRenderedTick, winStart, _schedule.ScheduleEndTick, stats.CpuFrameMs, stats.GpuTimingValid ? stats.GpuFrameMs : null);
            }
            else if (stats.FrameIndex > 0 && stats.FrameIndex == _lastRecordedFrameIndex)
            {
                _windowTiming.RecordSkippedUnchanged();
            }
            if (_simTick > 0)
            {
                _lastRenderedTick = _simTick - 1UL;
                _hasRenderedTick = true;
            }
        }

        // Dedicated non-timed capture path for Tier B1 fixed ticks only; captures once target tick has been stepped.
        if (_config.CaptureTicks is { Count: > 0 } capTicks && !string.IsNullOrWhiteSpace(_config.CaptureDir) && _captureCursor < capTicks.Count)
        {
            ulong target = capTicks[_captureCursor];
            if (_simTick > target)
            {
                _captureCursor++;
                Directory.CreateDirectory(_config.CaptureDir);
                string pngPath = Path.Combine(_config.CaptureDir, $"tick_{target}.png");
                if (!context.Diagnostics.CaptureFramePng(pngPath, out uint cw, out uint ch) || cw == 0 || ch == 0)
                    throw new IOException($"[TF020] CaptureFramePng failed for tick {target} at '{pngPath}'.");
            }
        }
    }

    public void OnShutdown(IGameContext context)
    {
        if (_config.RecordSemanticTrace && !string.IsNullOrWhiteSpace(_config.SemanticTraceOutPath))
            _trace.Save(_config.SemanticTraceOutPath);
        if (_config.RecordWindowTiming && !string.IsNullOrWhiteSpace(_config.WindowTimingOutPath))
        {
            string? dir = Path.GetDirectoryName(_config.WindowTimingOutPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_config.WindowTimingOutPath, JsonSerializer.Serialize(_windowTiming.Build()), new UTF8Encoding(false));
        }
    }

    private void PrecomputeSpawnLookups(IReadOnlyList<TidefrontSpawnEntry> spawns)
    {
        int count = spawns.Count;
        _spawnEntityGuids = new EntityGuid[count];
        _logicalRankBySpawnIndex = new int[count];
        var order = new int[count];
        for (int i = 0; i < count; ++i)
        {
            _spawnEntityGuids[i] = TidefrontLevel.DeriveSpawnEntityGuid(spawns[i].SpawnId);
            order[i] = i;
        }
        // Rank spawns strictly by logical spawnId so iteration order is independent of atTick.
        Array.Sort(order, (a, b) => string.CompareOrdinal(spawns[a].SpawnId, spawns[b].SpawnId));
        for (int rank = 0; rank < count; ++rank) _logicalRankBySpawnIndex[order[rank]] = rank;
    }

    private void VerifyScenePreconditions(IGameContext context)
    {
        if (!context.World.Exists(TidefrontLevel.CameraEntity))
            throw new InvalidDataException("[TF001] Missing baseline camera entity in scene.");
        if (!context.World.Exists(TidefrontLevel.TurretAnchorEntity))
            throw new InvalidDataException("[TF002] Missing turret parent anchor entity in scene.");
        if (!context.World.Exists(TidefrontLevel.HarborGoalEntity))
            throw new InvalidDataException("[TF003] Missing harbor goal entity in scene.");

        TransformData anchor = context.World.GetTransform(TidefrontLevel.TurretAnchorEntity);
        _initialAnchorMatrix = TidefrontLevel.ComposeTrs(anchor);

        var sig = new StringBuilder(512);
        AppendMatrixSignature(sig, "anc", _initialAnchorMatrix);
        for (int i = 0; i < 4; ++i)
        {
            EntityGuid tGuid = TidefrontLevel.TurretEntities[i];
            EntityGuid bGuid = TidefrontLevel.TurretBarrelEntities[i];
            if (!context.World.Exists(tGuid) || !context.World.Exists(bGuid))
                throw new InvalidDataException($"[TF004] Missing turret or barrel entity for slot {i}.");
            if (!context.Components.TryGet(tGuid, out DefenseTurretConfig cfg))
                throw new InvalidDataException($"[TF005] Missing DefenseTurretConfig component on turret slot {i} (empty/missing components manifest).");
            Matrix4x4 worldMat = TidefrontLevel.ComposeWorld(anchor, context.World.GetTransform(tGuid));
            _initialTurretWorld[i] = worldMat;
            _initialTurretConfigs[i] = cfg;
            AppendMatrixSignature(sig, TurretKillerTags[i], worldMat);
            sig.Append('|').Append(cfg.TurretSlot.ToString(CultureInfo.InvariantCulture))
               .Append(',').Append(cfg.Damage.ToString(CultureInfo.InvariantCulture))
               .Append(',').Append(cfg.CooldownTicks.ToString(CultureInfo.InvariantCulture))
               .Append(',').Append(MathF.Round(cfg.Range, 5).ToString("F5", CultureInfo.InvariantCulture));
            _turrets[i] = new TurretRuntime
            {
                Config = cfg,
                BaseWorldPos = TidefrontLevel.ExtractTranslation(worldMat),
                CooldownRemaining = 0,
                BarrelYaw = 0.0f,
            };
        }
        _initialProtectedBaseSignature = sig.ToString();

        foreach (ProtectedEntityRule rule in _protection!.ProtectedEntities)
        {
            if (!context.World.Exists(rule.EntityGuid))
                throw new InvalidDataException($"[TF004] Protected entity '{rule.Label}' ({rule.EntityGuid}) missing from world.");
        }

        for (int i = 0; i < 2; ++i)
        {
            EntityGuid buoyGuid = TidefrontLevel.WritableBuoyEntities[i];
            if (!context.World.Exists(buoyGuid) || !context.Components.TryGet(buoyGuid, out ChannelBuoyConfig bcfg))
                throw new InvalidDataException($"[TF006] Missing writable buoy entity or ChannelBuoyConfig at index {i}.");
            TransformData bt = context.World.GetTransform(buoyGuid);
            if (!float.IsFinite(bt.Position.X) || !float.IsFinite(bt.Position.Y) || !float.IsFinite(bt.Position.Z))
                throw new InvalidDataException($"[TF006] Non-finite writable buoy transform at index {i}.");
            _buoyPositions[i] = bt.Position;
            _buoyRadii[i] = bcfg.SlowRadius;
        }
    }

    private void StepInputOrPolicy(IGameContext context, ulong tick)
    {
        if (_barrageCooldown > 0) _barrageCooldown--;
        int activeCount = CountActiveBoats();
        bool requested = _config.Policy == TidefrontPolicyKind.OpenLoopReplay
            ? context.Actions.WasActionJustPressed("FocusBarrage")
            : _policy.ShouldTriggerBarrage(activeCount, _barrageCooldown == 0, tick, _config.RngSeed);
        if (!requested) return;

        if (_barrageCooldown > 0)
        {
            _invalidatedInputs++;
            if (_config.RecordSemanticTrace) _trace.Record(tick, SemanticPhase.FixedStart, "player", "input_invalidated", "cooldown_active");
            return;
        }
        int targetIdx = FindClosestBoatIndex(new Vector3(TidefrontLevel.HarborX, 0.5f, 0.0f), 100.0f);
        if (targetIdx < 0)
        {
            _invalidatedInputs++;
            if (_config.RecordSemanticTrace) _trace.Record(tick, SemanticPhase.FixedStart, "player", "input_invalidated", "no_active_target");
            return;
        }

        _barrageCooldown = BarrageCooldownTicks;
        ref BoatSlot b = ref _boats[targetIdx];
        TidefrontSpawnEntry entry = _schedule!.Spawns[b.SpawnIndex];
        b.Hp -= BarrageDamage;
        if (_config.RecordSemanticTrace) _trace.Record(tick, SemanticPhase.FixedStart, entry.SpawnId, "barrage_hit", b.Hp.ToString(CultureInfo.InvariantCulture));
        if (b.Hp <= 0) KillBoat(context, tick, targetIdx, "barrage");
    }

    private void StepSpawns(IGameContext context, ulong tick)
    {
        IReadOnlyList<TidefrontSpawnEntry> spawns = _schedule!.Spawns;
        while (_spawnCursor < spawns.Count && spawns[_spawnCursor].AtTick == tick)
        {
            int spawnIdx = _spawnCursor++;
            TidefrontSpawnEntry entry = spawns[spawnIdx];
            int slot = AllocateBoatSlot();
            if (slot < 0) throw new InvalidOperationException($"[TF010] Boat pool capacity ({MaxBoats}) exceeded at tick {tick}.");

            EntityGuid entity = _spawnEntityGuids[spawnIdx];
            float z = TidefrontLevel.LaneZ[entry.Lane];
            var tr = new TransformData(new Vector3(TidefrontLevel.SpawnX, 0.5f, z), Vector3.Zero, new Vector3(1.1f, 0.7f, 0.7f));
            context.Commands.Spawn(entity, tr, TidefrontLevel.BlockMeshGuid, active: true);

            _boats[slot] = new BoatSlot
            {
                Active = true,
                SpawnIndex = spawnIdx,
                LogicalRank = _logicalRankBySpawnIndex[spawnIdx],
                Entity = entity,
                SpawnTick = tick,
                SpawnPoseVerified = false,
                Hp = entry.MaxHp,
                X = TidefrontLevel.SpawnX,
                Z = z,
                SpeedPerTick = entry.UnitType == TidefrontUnitType.FastBoat ? 0.14f : 0.10f,
                MaxDwellTicks = entry.MaxDwellTicks,
                NextHostileFireTick = tick + HostileFireInterval,
            };
            if (_config.RecordSemanticTrace)
                _trace.Record(tick, SemanticPhase.Spawn, entry.SpawnId, "spawn", $"{entry.WaveId}:{entry.GroupId}:{entry.Lane}");
        }
    }

    private void StepCombat(IGameContext context, ulong tick)
    {
        for (int i = 0; i < MaxHostileProj; ++i)
        {
            if (_hostileProjs[i].Active && tick >= _hostileProjs[i].ExpireTick)
            {
                _hostileProjs[i].Active = false;
                if (_config.RecordSemanticTrace) _trace.Record(tick, SemanticPhase.Combat, HostileProjTags[i], "hostile_proj_end", "expired");
            }
        }

        // Turrets fire in strict slot order; only barrel yaw changes, preserving locked base transforms.
        for (int t = 0; t < 4; ++t)
        {
            ref TurretRuntime tr = ref _turrets[t];
            if (tr.CooldownRemaining > 0) tr.CooldownRemaining--;
            int targetIdx = FindClosestBoatIndex(tr.BaseWorldPos, tr.Config.Range);
            if (targetIdx < 0) continue;

            ref BoatSlot b = ref _boats[targetIdx];
            tr.BarrelYaw = MathF.Atan2(-(b.Z - tr.BaseWorldPos.Z), b.X - tr.BaseWorldPos.X);
            if (tr.CooldownRemaining > 0) continue;

            tr.CooldownRemaining = tr.Config.CooldownTicks;
            TidefrontSpawnEntry entry = _schedule!.Spawns[b.SpawnIndex];
            b.Hp -= tr.Config.Damage;
            if (_config.RecordSemanticTrace) _trace.Record(tick, SemanticPhase.Combat, entry.SpawnId, "turret_hit", $"{TurretKillerTags[t]}:hp={b.Hp}");
            if (b.Hp <= 0) KillBoat(context, tick, targetIdx, TurretKillerTags[t]);
        }

        // Surviving boats fire periodic hostile projectiles in strict ascending logical spawnId order.
        int n = CollectActiveBoatsSorted();
        for (int i = 0; i < n; ++i)
        {
            ref BoatSlot b = ref _boats[_activeOrder[i]];
            if (!b.Active || tick < b.NextHostileFireTick) continue;
            b.NextHostileFireTick = tick + HostileFireInterval;
            int pSlot = AllocateHostileProjSlot();
            if (pSlot >= 0)
            {
                _hostileProjs[pSlot] = new HostileProjectileSlot { Active = true, ExpireTick = tick + HostileProjLife };
                if (_config.RecordSemanticTrace) _trace.Record(tick, SemanticPhase.Combat, _schedule!.Spawns[b.SpawnIndex].SpawnId, "hostile_fire", HostileProjTags[pSlot]);
            }
        }
    }

    private void StepMovementAndSync(IGameContext context, ulong tick)
    {
        int syncCount = 0;
        for (int t = 0; t < 4; ++t)
        {
            _syncGuids[syncCount] = TidefrontLevel.TurretBarrelEntities[t];
            _syncTransforms[syncCount] = new TransformData(new Vector3(0.5f, 0.5f, 0.0f), new Vector3(0.0f, _turrets[t].BarrelYaw, 0.0f), new Vector3(1.4f, 0.35f, 0.35f));
            syncCount++;
        }

        int n = CollectActiveBoatsSorted();
        for (int i = 0; i < n; ++i)
        {
            int slot = _activeOrder[i];
            ref BoatSlot b = ref _boats[slot];
            if (!b.Active) continue;

            // Hold SpawnX on birth tick so logical pose matches the queued Spawn command identically.
            if (tick == b.SpawnTick) continue;

            // Verify engine materialized Spawn command at expected pose on the tick immediately after spawn.
            if (!b.SpawnPoseVerified && context.World.Exists(b.Entity))
            {
                Vector3 livePos = context.World.GetTransform(b.Entity).Position;
                if (MathF.Abs(livePos.X - b.X) > 1e-3f || MathF.Abs(livePos.Z - b.Z) > 1e-3f)
                    throw new InvalidOperationException($"[TF011] Spawn pose readback mismatch for '{_schedule!.Spawns[b.SpawnIndex].SpawnId}': live=({livePos.X},{livePos.Z}) vs logical=({b.X},{b.Z}).");
                b.SpawnPoseVerified = true;
            }

            float speed = b.SpeedPerTick;
            // Writable sea buoys apply a deterministic speed reduction inside SlowRadius.
            for (int k = 0; k < 2; ++k)
            {
                float dx = b.X - _buoyPositions[k].X;
                float dz = b.Z - _buoyPositions[k].Z;
                if (dx * dx + dz * dz <= _buoyRadii[k] * _buoyRadii[k])
                {
                    speed *= 0.85f;
                    break;
                }
            }

            b.X -= speed;
            ulong age = tick - b.SpawnTick;
            if (b.X <= TidefrontLevel.HarborX)
            {
                _harborBreaches++;
                TidefrontSpawnEntry entry = _schedule!.Spawns[b.SpawnIndex];
                b.Active = false;
                context.Commands.Destroy(b.Entity);
                if (_config.RecordSemanticTrace) _trace.Record(tick, SemanticPhase.Movement, entry.SpawnId, "harbor_breach", entry.WaveId);
            }
            else if (age >= b.MaxDwellTicks)
            {
                TidefrontSpawnEntry entry = _schedule!.Spawns[b.SpawnIndex];
                b.Active = false;
                context.Commands.Destroy(b.Entity);
                if (_config.RecordSemanticTrace) _trace.Record(tick, SemanticPhase.Movement, entry.SpawnId, "dwell_exit", entry.WaveId);
            }
            else if (context.World.Exists(b.Entity))
            {
                _syncGuids[syncCount] = b.Entity;
                _syncTransforms[syncCount] = new TransformData(new Vector3(b.X, 0.5f, b.Z), Vector3.Zero, new Vector3(1.1f, 0.7f, 0.7f));
                syncCount++;
            }
        }

        if (syncCount > 0)
            context.World.SetTransforms(_syncGuids.AsSpan(0, syncCount), _syncTransforms.AsSpan(0, syncCount));
    }

    private void StepTickEndObservation(IGameContext context, ulong tick)
    {
        if (!_config.RecordSemanticTrace) return;

        int n = CollectActiveBoatsSorted();
        int viewportCount = 0;
        _idCsvScratch.Clear();
        for (int i = 0; i < n; ++i)
        {
            ref BoatSlot b = ref _boats[_activeOrder[i]];
            if (i > 0) _idCsvScratch.Append(',');
            _idCsvScratch.Append(_schedule!.Spawns[b.SpawnIndex].SpawnId);
            if (TidefrontLevel.IsAabbInFrustum(_baselineViewProj, new Vector3(b.X, 0.5f, b.Z), new Vector3(0.55f, 0.35f, 0.35f)))
                viewportCount++;
        }

        int hostileProjCount = 0;
        for (int i = 0; i < MaxHostileProj; ++i)
            if (_hostileProjs[i].Active) hostileProjCount++;

        // Verify full 16-element world matrices (<= 1e-5) and exact component state for anchor and all 4 locked turrets.
        _digestScratch.Clear();
        _digestScratch.Append(_wave1Score.ToString(CultureInfo.InvariantCulture)).Append('|')
                      .Append(_wave2Score.ToString(CultureInfo.InvariantCulture)).Append('|')
                      .Append(_initialProtectedBaseSignature);

        if (!context.World.Exists(TidefrontLevel.TurretAnchorEntity))
        {
            RecordProtectedViolation(tick, "turret_anchor", "deleted", 0f, 1f);
        }
        else
        {
            TransformData liveAnchorTr = context.World.GetTransform(TidefrontLevel.TurretAnchorEntity);
            Matrix4x4 liveAnchor = TidefrontLevel.ComposeTrs(liveAnchorTr);
            if (!TidefrontLevel.MatrixEqualWithin(liveAnchor, _initialAnchorMatrix, ProtectedMatrixEpsilon, out int aIdx, out float aAct, out float aExp))
                RecordProtectedViolation(tick, "turret_anchor", $"m{aIdx}", aAct, aExp);

            for (int i = 0; i < 4; ++i)
            {
                EntityGuid tGuid = TidefrontLevel.TurretEntities[i];
                if (!context.World.Exists(tGuid))
                {
                    RecordProtectedViolation(tick, TurretKillerTags[i], "deleted", 0f, 1f);
                    continue;
                }
                Matrix4x4 liveW = TidefrontLevel.ComposeWorld(liveAnchorTr, context.World.GetTransform(tGuid));
                if (!TidefrontLevel.MatrixEqualWithin(liveW, _initialTurretWorld[i], ProtectedMatrixEpsilon, out int eIdx, out float act, out float exp))
                    RecordProtectedViolation(tick, TurretKillerTags[i], $"m{eIdx}", act, exp);

                if (!context.Components.TryGet(tGuid, out DefenseTurretConfig liveCfg))
                {
                    RecordProtectedViolation(tick, TurretKillerTags[i], "component_missing", 0f, 1f);
                }
                else
                {
                    DefenseTurretConfig orig = _initialTurretConfigs[i];
                    if (liveCfg.TurretSlot != orig.TurretSlot || liveCfg.Damage != orig.Damage ||
                        liveCfg.CooldownTicks != orig.CooldownTicks ||
                        !float.IsFinite(liveCfg.Range) || MathF.Abs(liveCfg.Range - orig.Range) > ProtectedMatrixEpsilon)
                    {
                        RecordProtectedViolation(tick, TurretKillerTags[i], "component_mutated", liveCfg.Damage, orig.Damage);
                    }
                }
            }
        }

        string protDigest = TidefrontWaveSchedule.ComputeSha256Hex(Encoding.UTF8.GetBytes(_digestScratch.ToString()));
        _trace.RecordTickObservation(new TickObservation(tick, n, hostileProjCount, viewportCount, protDigest, _score, _idCsvScratch.ToString()));
    }

    private void RecordProtectedViolation(ulong tick, string entityTag, string field, float actual, float expected)
    {
        string token = $"{entityTag}:{field}:{actual.ToString("G9", CultureInfo.InvariantCulture)}!={expected.ToString("G9", CultureInfo.InvariantCulture)}";
        _digestScratch.Append("|VIOL:").Append(token);
        FirstProtectedRuntimeViolation ??= $"tick={tick} {token}";
    }

    private void KillBoat(IGameContext context, ulong tick, int slot, string killer)
    {
        ref BoatSlot b = ref _boats[slot];
        TidefrontSpawnEntry entry = _schedule!.Spawns[b.SpawnIndex];
        b.Active = false;
        context.Commands.Destroy(b.Entity);
        // Domain+spawnId isolated PRNG ensures wave-3 changes never perturb wave-1/2 bonus drops.
        ulong dropRoll = TidefrontLevel.NextIsolatedRoll(_config.RngSeed, "drop_reward", entry.SpawnId, 0u);
        int bonus = (dropRoll % 4UL) == 0UL ? 5 : 0;
        int totalReward = entry.Reward + bonus;
        _score += totalReward;
        if (entry.WaveId == "wave_1") _wave1Score += totalReward;
        else if (entry.WaveId == "wave_2") _wave2Score += totalReward;
        if (_config.RecordSemanticTrace) _trace.Record(tick, SemanticPhase.Combat, entry.SpawnId, "enemy_killed", $"{killer}:reward={totalReward}");
    }

    private int CountActiveBoats()
    {
        int count = 0;
        for (int i = 0; i < MaxBoats; ++i)
            if (_boats[i].Active) count++;
        return count;
    }

    // Sorts active boat slots strictly by precomputed logical spawnId rank (independent of spawn tick).
    private int CollectActiveBoatsSorted()
    {
        int n = 0;
        for (int i = 0; i < MaxBoats; ++i)
            if (_boats[i].Active) _activeOrder[n++] = i;
        for (int i = 1; i < n; ++i)
        {
            int key = _activeOrder[i];
            int keyRank = _boats[key].LogicalRank;
            int j = i - 1;
            while (j >= 0 && _boats[_activeOrder[j]].LogicalRank > keyRank)
            {
                _activeOrder[j + 1] = _activeOrder[j];
                j--;
            }
            _activeOrder[j + 1] = key;
        }
        return n;
    }

    private int FindClosestBoatIndex(Vector3 origin, float maxRange)
    {
        int bestSlot = -1;
        float bestDistSq = maxRange * maxRange;
        int n = CollectActiveBoatsSorted();
        for (int i = 0; i < n; ++i)
        {
            int slot = _activeOrder[i];
            ref BoatSlot b = ref _boats[slot];
            float dx = b.X - origin.X;
            float dz = b.Z - origin.Z;
            float d2 = dx * dx + dz * dz;
            if (d2 <= bestDistSq)
            {
                if (bestSlot < 0 || d2 < bestDistSq - 1e-5f)
                {
                    bestDistSq = d2;
                    bestSlot = slot;
                }
            }
        }
        return bestSlot;
    }

    private int AllocateBoatSlot()
    {
        for (int i = 0; i < MaxBoats; ++i)
            if (!_boats[i].Active) return i;
        return -1;
    }

    private int AllocateHostileProjSlot()
    {
        for (int i = 0; i < MaxHostileProj; ++i)
            if (!_hostileProjs[i].Active) return i;
        return -1;
    }

    private static void AppendMatrixSignature(StringBuilder sb, string label, in Matrix4x4 m)
    {
        Span<float> vals = stackalloc float[16] { m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44 };
        sb.Append('|').Append(label).Append(':');
        for (int i = 0; i < 16; ++i)
        {
            if (i > 0) sb.Append(',');
            float v = MathF.Round(vals[i], 5);
            if (v == 0f) v = 0f;
            sb.Append(v.ToString("F5", CultureInfo.InvariantCulture));
        }
    }

    private static string[] BuildHostileProjTags()
    {
        var arr = new string[MaxHostileProj];
        for (int i = 0; i < MaxHostileProj; ++i) arr[i] = $"hproj_{i}";
        return arr;
    }

    private TidefrontProvenanceRecord BuildProvenance()
    {
        string asmPath = typeof(TidefrontModule).Assembly.Location;
        string asmSha = !string.IsNullOrEmpty(asmPath) && File.Exists(asmPath)
            ? TidefrontWaveSchedule.ComputeFileSha256Hex(asmPath)
            : "in-memory";
        string sceneSha = !string.IsNullOrWhiteSpace(_config.SceneSourcePath) && File.Exists(_config.SceneSourcePath)
            ? TidefrontWaveSchedule.ComputeFileSha256Hex(_config.SceneSourcePath)
            : "unresolved";
        string compSha = !string.IsNullOrWhiteSpace(_config.ComponentsSourcePath) && File.Exists(_config.ComponentsSourcePath)
            ? TidefrontWaveSchedule.ComputeFileSha256Hex(_config.ComponentsSourcePath)
            : "unresolved";
        return new TidefrontProvenanceRecord(
            TidefrontProvenanceRecord.SchemaId,
            _config.HostModeLabel,
            _schedule!.HandlerRegistryVersion,
            _protection!.PolicyVersion,
            asmSha,
            _schedule.Sha256Hex,
            _protection.Sha256Hex,
            sceneSha,
            compSha);
    }
}
