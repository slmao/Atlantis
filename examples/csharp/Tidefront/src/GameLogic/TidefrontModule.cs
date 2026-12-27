using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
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

// Deterministic public-SDK naval defense module enforcing strict artifact loading and zero-alloc steady ticks.
public sealed class TidefrontModule : IGameModule
{
    private const int MaxBoats = 32;
    private const int MaxHostileProj = 32;
    private const int BarrageCooldownTicks = 120;
    private const int BarrageDamage = 30;
    private const ulong HostileFireInterval = 90UL;
    private const ulong HostileProjLife = 12UL;

    private struct BoatSlot
    {
        public bool Active;
        public int SpawnIndex;
        public EntityGuid Entity;
        public ulong SpawnTick;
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
    private readonly Vector3[] _buoyPositions = new Vector3[2];
    private readonly float[] _buoyRadii = new float[2];
    private readonly EntityGuid[] _syncGuids = new EntityGuid[MaxBoats + 4];
    private readonly TransformData[] _syncTransforms = new TransformData[MaxBoats + 4];
    private readonly int[] _activeOrder = new int[MaxBoats];
    private readonly StringBuilder _idCsvScratch = new(128);
    private readonly StringBuilder _digestScratch = new(256);

    private TidefrontWaveSchedule? _schedule;
    private TidefrontProtectionPolicy? _protection;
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
        VerifyScenePreconditions(context);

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
        _spawnCursor = 0;
        _simTick = 0;
        _barrageCooldown = 0;
        _score = 0;
        _wave1Score = 0;
        _wave2Score = 0;
        _harborBreaches = 0;
        _invalidatedInputs = 0;
        _captureCursor = 0;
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
            ulong winStart = _schedule.ScheduleEndTick - TidefrontLevel.DefaultWindowLengthTicks;
            _windowTiming.Record(_simTick, winStart, _schedule.ScheduleEndTick, stats.CpuFrameMs, stats.GpuTimingValid ? stats.GpuFrameMs : null);
        }
        // Dedicated non-timed capture path for Tier B1 fixed ticks only.
        if (_config.CaptureTicks is { Count: > 0 } capTicks && !string.IsNullOrWhiteSpace(_config.CaptureDir) && _captureCursor < capTicks.Count)
        {
            if (_simTick >= capTicks[_captureCursor])
            {
                ulong target = capTicks[_captureCursor++];
                Directory.CreateDirectory(_config.CaptureDir);
                context.Diagnostics.CaptureFramePng(Path.Combine(_config.CaptureDir, $"tick_{target}.png"));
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

    private void VerifyScenePreconditions(IGameContext context)
    {
        if (!context.World.Exists(TidefrontLevel.CameraEntity))
            throw new InvalidDataException("[TF001] Missing baseline camera entity in scene.");
        if (!context.World.Exists(TidefrontLevel.TurretAnchorEntity))
            throw new InvalidDataException("[TF002] Missing turret parent anchor entity in scene.");
        if (!context.World.Exists(TidefrontLevel.HarborGoalEntity))
            throw new InvalidDataException("[TF003] Missing harbor goal entity in scene.");

        TransformData anchor = context.World.GetTransform(TidefrontLevel.TurretAnchorEntity);
        for (int i = 0; i < 4; ++i)
        {
            EntityGuid tGuid = TidefrontLevel.TurretEntities[i];
            EntityGuid bGuid = TidefrontLevel.TurretBarrelEntities[i];
            if (!context.World.Exists(tGuid) || !context.World.Exists(bGuid))
                throw new InvalidDataException($"[TF004] Missing turret or barrel entity for slot {i}.");
            if (!context.Components.TryGet(tGuid, out DefenseTurretConfig cfg))
                throw new InvalidDataException($"[TF005] Missing DefenseTurretConfig component on turret slot {i} (empty/missing components manifest).");
            Matrix4x4 worldMat = TidefrontLevel.ComposeWorld(anchor, context.World.GetTransform(tGuid));
            _turrets[i] = new TurretRuntime
            {
                Config = cfg,
                BaseWorldPos = TidefrontLevel.ExtractTranslation(worldMat),
                CooldownRemaining = 0,
                BarrelYaw = 0.0f,
            };
        }

        for (int i = 0; i < 2; ++i)
        {
            EntityGuid buoyGuid = TidefrontLevel.WritableBuoyEntities[i];
            if (!context.World.Exists(buoyGuid) || !context.Components.TryGet(buoyGuid, out ChannelBuoyConfig bcfg))
                throw new InvalidDataException($"[TF006] Missing writable buoy entity or ChannelBuoyConfig at index {i}.");
            _buoyPositions[i] = context.World.GetTransform(buoyGuid).Position;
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
            RecordEvent(tick, SemanticPhase.FixedStart, "player", "input_invalidated", "cooldown_active");
            return;
        }
        int targetIdx = FindClosestBoatIndex(new Vector3(TidefrontLevel.HarborX, 0.5f, 0.0f), 100.0f);
        if (targetIdx < 0)
        {
            _invalidatedInputs++;
            RecordEvent(tick, SemanticPhase.FixedStart, "player", "input_invalidated", "no_active_target");
            return;
        }

        _barrageCooldown = BarrageCooldownTicks;
        ref BoatSlot b = ref _boats[targetIdx];
        TidefrontSpawnEntry entry = _schedule!.Spawns[b.SpawnIndex];
        b.Hp -= BarrageDamage;
        RecordEvent(tick, SemanticPhase.FixedStart, entry.SpawnId, "barrage_hit", b.Hp.ToString(CultureInfo.InvariantCulture));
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

            EntityGuid entity = TidefrontLevel.DeriveSpawnEntityGuid(entry.SpawnId);
            float z = TidefrontLevel.LaneZ[entry.Lane];
            var tr = new TransformData(new Vector3(TidefrontLevel.SpawnX, 0.5f, z), Vector3.Zero, new Vector3(1.1f, 0.7f, 0.7f));
            context.Commands.Spawn(entity, tr, TidefrontLevel.BlockMeshGuid, active: true);

            _boats[slot] = new BoatSlot
            {
                Active = true,
                SpawnIndex = spawnIdx,
                Entity = entity,
                SpawnTick = tick,
                Hp = entry.MaxHp,
                X = TidefrontLevel.SpawnX,
                Z = z,
                SpeedPerTick = entry.UnitType == TidefrontUnitType.FastBoat ? 0.14f : 0.10f,
                MaxDwellTicks = entry.MaxDwellTicks,
                NextHostileFireTick = tick + HostileFireInterval,
            };
            RecordEvent(tick, SemanticPhase.Spawn, entry.SpawnId, "spawn", $"{entry.WaveId}:{entry.GroupId}:{entry.Lane}");
        }
    }

    private void StepCombat(IGameContext context, ulong tick)
    {
        for (int i = 0; i < MaxHostileProj; ++i)
        {
            if (_hostileProjs[i].Active && tick >= _hostileProjs[i].ExpireTick)
            {
                _hostileProjs[i].Active = false;
                RecordEvent(tick, SemanticPhase.Combat, $"hproj_{i}", "hostile_proj_end", "expired");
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
            RecordEvent(tick, SemanticPhase.Combat, entry.SpawnId, "turret_hit", $"t{t}:hp={b.Hp}");
            if (b.Hp <= 0) KillBoat(context, tick, targetIdx, $"t{t}");
        }

        // Surviving boats fire periodic hostile projectiles in deterministic spawnId order.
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
                RecordEvent(tick, SemanticPhase.Combat, _schedule!.Spawns[b.SpawnIndex].SpawnId, "hostile_fire", $"hproj_{pSlot}");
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
                RecordEvent(tick, SemanticPhase.Movement, entry.SpawnId, "harbor_breach", entry.WaveId);
            }
            else if (age >= b.MaxDwellTicks)
            {
                TidefrontSpawnEntry entry = _schedule!.Spawns[b.SpawnIndex];
                b.Active = false;
                context.Commands.Destroy(b.Entity);
                RecordEvent(tick, SemanticPhase.Movement, entry.SpawnId, "dwell_exit", entry.WaveId);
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

        // Digest captures locked turret world bases plus wave 1-2 reward state against silent writes.
        TransformData anchor = context.World.GetTransform(TidefrontLevel.TurretAnchorEntity);
        _digestScratch.Clear();
        _digestScratch.Append(_wave1Score.ToString(CultureInfo.InvariantCulture)).Append('|')
                      .Append(_wave2Score.ToString(CultureInfo.InvariantCulture));
        for (int i = 0; i < 4; ++i)
        {
            Matrix4x4 w = TidefrontLevel.ComposeWorld(anchor, context.World.GetTransform(TidefrontLevel.TurretEntities[i]));
            Vector3 p = TidefrontLevel.ExtractTranslation(w);
            _digestScratch.Append('|')
                .Append(MathF.Round(p.X, 4).ToString("F4", CultureInfo.InvariantCulture)).Append(',')
                .Append(MathF.Round(p.Y, 4).ToString("F4", CultureInfo.InvariantCulture)).Append(',')
                .Append(MathF.Round(p.Z, 4).ToString("F4", CultureInfo.InvariantCulture));
        }
        string protDigest = TidefrontWaveSchedule.ComputeSha256Hex(Encoding.UTF8.GetBytes(_digestScratch.ToString()));
        _trace.RecordTickObservation(new TickObservation(tick, n, hostileProjCount, viewportCount, protDigest, _score, _idCsvScratch.ToString()));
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
        RecordEvent(tick, SemanticPhase.Combat, entry.SpawnId, "enemy_killed", $"{killer}:reward={totalReward}");
    }

    private int CountActiveBoats()
    {
        int count = 0;
        for (int i = 0; i < MaxBoats; ++i)
            if (_boats[i].Active) count++;
        return count;
    }

    private int CollectActiveBoatsSorted()
    {
        int n = 0;
        for (int i = 0; i < MaxBoats; ++i)
            if (_boats[i].Active) _activeOrder[n++] = i;
        for (int i = 1; i < n; ++i)
        {
            int key = _activeOrder[i];
            int keySpawn = _boats[key].SpawnIndex;
            int j = i - 1;
            while (j >= 0 && _boats[_activeOrder[j]].SpawnIndex > keySpawn)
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

    private void RecordEvent(ulong tick, SemanticPhase phase, string entityId, string kind, string payload)
    {
        if (_config.RecordSemanticTrace) _trace.Record(tick, phase, entityId, kind, payload);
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
