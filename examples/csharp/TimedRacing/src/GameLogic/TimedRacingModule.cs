using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using Atlantis.Engine;
using Atlantis.Gameplay;

namespace TimedRacing.GameLogic;

public enum RaceScreen : byte
{
    Title = 0,
    Playing = 1,
    Paused = 2,
    Finished = 3,
}

// Pure-managed timed-racing sample exercising scene physics, custom sidecar tuning, ordered gates, save, HUD, and audio (Spec 0226 R1).
public sealed class TimedRacingModule : IGameModule
{
    private static readonly string[] GateHudLabels =
    {
        "GATE 0/4", "GATE 1/4", "GATE 2/4", "GATE 3/4", "GATE 4/4 (FINISH)",
    };

    private static readonly Vector3 RacerScale = new(1.3f, 0.9f, 2.0f);
    private static readonly Vector3 RacerHalfExtents = new(0.65f, 0.45f, 0.65f);
    private static readonly IInputState EmptyInput = new EmptyInputState();

    private const float RacerCenterY = 0.45f;
    private const float CameraFollowDistance = 7.5f;
    private const float CameraFollowHeight = 4.2f;
    private const float CameraPitchRadians = -0.34f;
    private const float WallEpsilon = 1e-4f;

    private readonly PhysicsWorld _physics = new();
    private readonly List<TriggerEvent> _triggerEvents = new(16);
    private readonly List<EntityGuid> _overlapScratch = new(8);
    private readonly EntityGuid[] _syncGuids = { TimedRacingLevel.RacerEntity, TimedRacingLevel.CameraEntity };
    private readonly TransformData[] _syncTransforms = new TransformData[2];
    private readonly string? _audioRootOverride;

    private MenuScreen _titleMenu = new("TIMED RACING", "CLEAR 4 GATES IN ORDER", new MenuButton("start", "START RACE"), new MenuButton("quit", "QUIT"));
    private MenuScreen _pauseMenu = new("PAUSED", "ESC TO RESUME  R TO RESET", new MenuButton("resume", "RESUME"), new MenuButton("restart", "RESTART"), new MenuButton("title", "TITLE"));
    private MenuScreen _finishedMenu = new("LAP COMPLETE!", string.Empty, new MenuButton("race_again", "RACE AGAIN"), new MenuButton("title", "TITLE"));

    private RacerTuningConfig _tuning;
    private Vector3 _position;
    private float _yaw;
    private float _speed;
    private float _boostExtra;
    private AudioClipId _checkpointClip;
    private AudioClipId _finishClip;
    private bool _syncWorldNodes;
    private bool _expectCleanRestart;

    public TimedRacingModule(string? audioRootDirectory = null)
    {
        _audioRootOverride = audioRootDirectory;
    }

    public RaceScreen Screen { get; private set; } = RaceScreen.Title;
    public int NextGateIndex { get; private set; }
    public double LapTimeSeconds { get; private set; }
    public double LastLapTimeSeconds { get; private set; }
    public double BestLapTimeSeconds { get; private set; }
    public bool HasBestLap { get; private set; }
    public bool IsNewRecord { get; private set; }
    public int LapsCompleted { get; private set; }
    public int CleanRestartsCount { get; private set; }
    public int IgnoredOutOfOrderHits { get; private set; }
    public int BoostsTriggered { get; private set; }
    public int WallHitsCount { get; private set; }
    public float CurrentSpeed => _speed;
    public float RacerYaw => _yaw;
    public Vector3 RacerPosition => _position;
    public RacerTuningConfig ActiveTuning => _tuning;

    public static InputActionMap CreateDefaultInputActions() =>
        new InputActionMap()
            .BindAction("Pause", KeyCode.Escape)
            .BindAction("Reset", KeyCode.R)
            .BindAxis1D("Throttle", KeyCode.S, KeyCode.W)
            .BindAxis1D("Throttle", KeyCode.DownArrow, KeyCode.UpArrow)
            .BindAxis1D("Steer", KeyCode.A, KeyCode.D)
            .BindAxis1D("Steer", KeyCode.LeftArrow, KeyCode.RightArrow);

    public void OnStart(IGameContext context)
    {
        Atlantis.Generated.AtlantisGeneratedComponents.VerifyAllLayouts();
        LoadAudioAssets(context);
        LoadBestLapRecord(context);

        if (context.Scenes.CurrentSceneGuid == TimedRacingLevel.CircuitSceneGuid)
            InitializeCircuit(context);
        else
            EnterTitleScreen(context);
    }

    public void OnSceneLoaded(IGameContext context, SceneTransitionInfo transition)
    {
        if (transition.CurrentSceneGuid == TimedRacingLevel.TitleSceneGuid)
        {
            EnterTitleScreen(context);
            return;
        }

        if (transition.CurrentSceneGuid == TimedRacingLevel.CircuitSceneGuid)
        {
            if (_expectCleanRestart)
            {
                _expectCleanRestart = false;
                CleanRestartsCount++;
            }
            InitializeCircuit(context);
        }
    }

    public void OnFixedTick(IGameContext context, float fixedDeltaTime)
    {
        switch (Screen)
        {
            case RaceScreen.Title:
                TickTitleMenu(context);
                break;
            case RaceScreen.Playing:
                TickPlaying(context, fixedDeltaTime);
                break;
            case RaceScreen.Paused:
                TickPauseMenu(context);
                break;
            case RaceScreen.Finished:
                TickFinishedMenu(context);
                break;
        }
    }

    public void OnShutdown(IGameContext context)
    {
        if (_checkpointClip.IsValid) context.Audio.Unload(_checkpointClip);
        if (_finishClip.IsValid) context.Audio.Unload(_finishClip);
        _checkpointClip = default;
        _finishClip = default;
    }

    private void LoadAudioAssets(IGameContext context)
    {
        context.Audio.SetBusVolume(AudioBus.Master, 0.3f);
        context.Audio.SetBusVolume(AudioBus.Sfx, 0.85f);
        _checkpointClip = TryLoadClip(context, "checkpoint.wav");
        _finishClip = TryLoadClip(context, "finish.wav");
    }

    private AudioClipId TryLoadClip(IGameContext context, string fileName)
    {
        string? resolved = ResolveAudioPath(fileName);
        if (resolved is null) return default;
        return context.Audio.LoadWav(resolved);
    }

    private string? ResolveAudioPath(string fileName)
    {
        if (!string.IsNullOrWhiteSpace(_audioRootOverride))
        {
            string p = Path.Combine(_audioRootOverride, fileName);
            if (File.Exists(p)) return p;
        }
        string basePath = Path.Combine(AppContext.BaseDirectory, "assets", "audio", fileName);
        if (File.Exists(basePath)) return basePath;
        string cwdPath = Path.Combine(Directory.GetCurrentDirectory(), "assets", "audio", fileName);
        if (File.Exists(cwdPath)) return cwdPath;
        return null;
    }

    private void LoadBestLapRecord(IGameContext context)
    {
        SaveLoadResult loaded = context.Saves.Load(TimedRacingLevel.SaveSlotName, allowBackupFallback: true);
        if (loaded.Succeeded && loaded.Data is not null &&
            loaded.Data.TryGetFloat("best_lap_seconds", out double savedBest) && savedBest > 0.0)
        {
            BestLapTimeSeconds = savedBest;
            HasBestLap = true;
        }
    }

    private void SaveBestLapRecord(IGameContext context)
    {
        var save = new SaveData(TimedRacingLevel.CircuitSceneGuid, gameVersion: 1)
        {
            CheckpointId = "finish",
            PlayTimeSeconds = BestLapTimeSeconds,
        };
        save.SetFloat("best_lap_seconds", BestLapTimeSeconds);
        save.SetInt("laps_completed", LapsCompleted);
        _ = context.Saves.Save(TimedRacingLevel.SaveSlotName, save);
    }

    private void EnterTitleScreen(IGameContext context)
    {
        Screen = RaceScreen.Title;
        _syncWorldNodes = false;
        LoadBestLapRecord(context);
        string subtitle = HasBestLap
            ? string.Format(CultureInfo.InvariantCulture, "BEST LAP {0:F2}S", BestLapTimeSeconds)
            : "CLEAR 4 GATES IN ORDER";
        _titleMenu = new MenuScreen("TIMED RACING", subtitle,
            new MenuButton("start", "START RACE"),
            new MenuButton("quit", "QUIT"));
        _titleMenu.SelectedIndex = 0;
        context.Hud.Clear();
        _ = _titleMenu.UpdateAndDraw(context.Hud, EmptyInput);
    }

    private void InitializeCircuit(IGameContext context)
    {
        _physics.Clear();
        _physics.SyncFromScene(context.World, context.Components, TimedRacingLevel.ResolveTriggerTag);

        if (!context.Components.TryGet(TimedRacingLevel.RacerEntity, out RacerTuningConfig tuning) ||
            tuning.MaxSpeed <= 0.0f || tuning.Acceleration <= 0.0f || tuning.SteeringRate <= 0.0f || tuning.Drag < 0.0f)
        {
            throw new InvalidOperationException("TimedRacing requires valid scene-bound RacerTuningConfig on RacerEntity.");
        }
        _tuning = tuning;

        int gateMask = 0;
        bool hasFinish = false;
        context.Components.ForEach<RaceGateConfig>((EntityGuid _, ref RaceGateConfig gate) =>
        {
            if (gate.IsFinish != 0) hasFinish = true;
            else if (gate.GateIndex >= 0 && gate.GateIndex < TimedRacingLevel.TotalCheckpoints)
                gateMask |= 1 << gate.GateIndex;
        });
        int expectedMask = (1 << TimedRacingLevel.TotalCheckpoints) - 1;
        if (gateMask != expectedMask || !hasFinish)
            throw new InvalidOperationException("TimedRacing requires scene-bound RaceGateConfig for gates 0..3 and finish.");

        TransformData start = context.World.GetTransform(TimedRacingLevel.StartPadEntity);
        _position = new Vector3(start.Position.X, 0.0f, start.Position.Z);
        _yaw = start.EulerAnglesRadians.Y;
        _speed = 0.0f;
        _boostExtra = 0.0f;
        LapTimeSeconds = 0.0;
        NextGateIndex = 0;
        IsNewRecord = false;
        LoadBestLapRecord(context);

        _syncWorldNodes = context.World.Exists(TimedRacingLevel.RacerEntity) &&
                          context.World.Exists(TimedRacingLevel.CameraEntity);
        Screen = RaceScreen.Playing;
        SyncTransforms(context);
        DrawGameplayHud(context);
    }

    private void TickTitleMenu(IGameContext context)
    {
        context.Hud.Clear();
        string? choice = _titleMenu.UpdateAndDraw(context.Hud, context.Input);
        if (choice == "start")
            context.Scenes.LoadScene(TimedRacingLevel.CircuitSceneGuid);
        else if (choice == "quit")
            context.RequestExit();
    }

    private void TickPlaying(IGameContext context, float fixedDeltaTime)
    {
        if (context.Actions.WasActionJustPressed("Pause"))
        {
            Screen = RaceScreen.Paused;
            _pauseMenu.SelectedIndex = 0;
            context.Hud.Clear();
            _ = _pauseMenu.UpdateAndDraw(context.Hud, EmptyInput);
            return;
        }

        if (context.Actions.WasActionJustPressed("Reset"))
        {
            _expectCleanRestart = true;
            context.Scenes.ReloadCurrentScene();
            return;
        }

        LapTimeSeconds += fixedDeltaTime;
        _physics.SyncFromScene(context.World, context.Components, TimedRacingLevel.ResolveTriggerTag);

        float throttle = context.Actions.ReadAxis1D("Throttle");
        float steer = context.Actions.ReadAxis1D("Steer");
        _yaw -= steer * _tuning.SteeringRate * fixedDeltaTime;

        if (throttle > 0.0f) _speed += throttle * _tuning.Acceleration * fixedDeltaTime;
        else if (throttle < 0.0f) _speed += throttle * _tuning.Acceleration * 1.4f * fixedDeltaTime;
        else _speed = MoveTowardZero(_speed, _tuning.Drag * fixedDeltaTime);

        _boostExtra = MathF.Max(0.0f, _boostExtra - _tuning.Drag * 1.5f * fixedDeltaTime);
        float maxReverse = -_tuning.MaxSpeed * 0.35f;
        float maxForward = _tuning.MaxSpeed + _boostExtra;
        _speed = Math.Clamp(_speed, maxReverse, maxForward);

        Vector3 forward = new(-MathF.Sin(_yaw), 0.0f, -MathF.Cos(_yaw));
        Vector3 step = forward * (_speed * fixedDeltaTime);

        bool hitX = StepAxis(_position.X + step.X, _position.Z, moveX: true, out float nextX);
        _position.X = nextX;
        bool hitZ = StepAxis(_position.X, _position.Z + step.Z, moveX: false, out float nextZ);
        _position.Z = nextZ;
        if (hitX || hitZ)
        {
            WallHitsCount++;
            float impact = (hitX ? MathF.Abs(forward.X) : 0.0f) + (hitZ ? MathF.Abs(forward.Z) : 0.0f);
            float scrubbed = _speed * (impact > 0.25f ? MathF.Max(0.75f, 1.0f - 0.12f * impact) : 0.998f);
            float minThrottleSlide = throttle > 0.0f ? _tuning.MaxSpeed * 0.65f : 0.0f;
            _speed = _speed > 0.0f ? MathF.Max(MathF.Min(_speed, minThrottleSlide), scrubbed) : scrubbed;
        }

        Aabb racerBounds = Aabb.FromCenterHalfExtents(new Vector3(_position.X, RacerCenterY, _position.Z), RacerHalfExtents);
        _physics.EvaluateTriggers(TimedRacingLevel.RacerEntity, in racerBounds, PhysicsLayers.Player, _triggerEvents);

        bool finishedThisTick = false;
        for (int i = 0; i < _triggerEvents.Count; ++i)
        {
            TriggerEvent ev = _triggerEvents[i];
            if (ev.Kind != TriggerEventKind.Enter) continue;
            if (!context.Components.TryGet(ev.TriggerEntity, out RaceGateConfig gate)) continue;

            if (gate.BoostImpulse > 0.0f)
            {
                _boostExtra = MathF.Max(_boostExtra, gate.BoostImpulse);
                _speed = MathF.Min(_speed + gate.BoostImpulse, _tuning.MaxSpeed + _boostExtra);
                BoostsTriggered++;
                if (_checkpointClip.IsValid) context.Audio.PlaySfx(_checkpointClip, volume: 0.8f, pitch: 1.35f);
            }

            if (gate.IsFinish != 0)
            {
                if (NextGateIndex >= TimedRacingLevel.TotalCheckpoints) finishedThisTick = true;
                else IgnoredOutOfOrderHits++;
            }
            else if (gate.GateIndex >= 0)
            {
                if (gate.GateIndex == NextGateIndex)
                {
                    NextGateIndex++;
                    if (_checkpointClip.IsValid)
                        context.Audio.PlaySfx(_checkpointClip, volume: 0.8f, pitch: 1.0f + 0.08f * gate.GateIndex);
                }
                else
                {
                    IgnoredOutOfOrderHits++;
                }
            }
        }

        SyncTransforms(context);

        if (finishedThisTick)
        {
            LastLapTimeSeconds = LapTimeSeconds;
            LapsCompleted++;
            if (!HasBestLap || LastLapTimeSeconds < BestLapTimeSeconds)
            {
                BestLapTimeSeconds = LastLapTimeSeconds;
                HasBestLap = true;
                IsNewRecord = true;
                SaveBestLapRecord(context);
            }
            if (_finishClip.IsValid) context.Audio.PlaySfx(_finishClip, volume: 0.9f, pitch: 1.0f);
            context.LogInfo(string.Format(CultureInfo.InvariantCulture,
                "[TimedRacing] LapComplete time={0:F4} best={1:F4} newRecord={2} gates={3} maxSpeed={4:G}",
                LastLapTimeSeconds, BestLapTimeSeconds, IsNewRecord ? 1 : 0, NextGateIndex, _tuning.MaxSpeed));

            Screen = RaceScreen.Finished;
            string summary = IsNewRecord
                ? string.Format(CultureInfo.InvariantCulture, "TIME {0:F2}S  NEW RECORD!", LastLapTimeSeconds)
                : string.Format(CultureInfo.InvariantCulture, "TIME {0:F2}S  BEST {1:F2}S", LastLapTimeSeconds, BestLapTimeSeconds);
            _finishedMenu = new MenuScreen("LAP COMPLETE!", summary,
                new MenuButton("race_again", "RACE AGAIN"),
                new MenuButton("title", "TITLE"));
            _finishedMenu.SelectedIndex = 0;
            context.Hud.Clear();
            _ = _finishedMenu.UpdateAndDraw(context.Hud, EmptyInput);
            return;
        }

        DrawGameplayHud(context);
    }

    private void TickPauseMenu(IGameContext context)
    {
        if (context.Actions.WasActionJustPressed("Pause"))
        {
            Screen = RaceScreen.Playing;
            DrawGameplayHud(context);
            return;
        }

        context.Hud.Clear();
        string? choice = _pauseMenu.UpdateAndDraw(context.Hud, context.Input);
        if (choice == "resume")
        {
            Screen = RaceScreen.Playing;
            DrawGameplayHud(context);
        }
        else if (choice == "restart")
        {
            _expectCleanRestart = true;
            context.Scenes.ReloadCurrentScene();
        }
        else if (choice == "title")
        {
            context.Scenes.LoadScene(TimedRacingLevel.TitleSceneGuid);
        }
    }

    private void TickFinishedMenu(IGameContext context)
    {
        context.Hud.Clear();
        string? choice = _finishedMenu.UpdateAndDraw(context.Hud, context.Input);
        if (choice == "race_again")
        {
            _expectCleanRestart = true;
            context.Scenes.ReloadCurrentScene();
        }
        else if (choice == "title")
        {
            context.Scenes.LoadScene(TimedRacingLevel.TitleSceneGuid);
        }
    }

    private bool StepAxis(float nextX, float nextZ, bool moveX, out float resolvedCoord)
    {
        var probe = Aabb.FromCenterHalfExtents(new Vector3(nextX, RacerCenterY, nextZ), RacerHalfExtents);
        if (_physics.OverlapBox(in probe, PhysicsLayers.World, _overlapScratch) == 0)
        {
            resolvedCoord = moveX ? nextX : nextZ;
            return false;
        }

        float prev = moveX ? _position.X : _position.Z;
        float target = moveX ? nextX : nextZ;
        float delta = target - prev;
        if (delta == 0.0f)
        {
            resolvedCoord = prev;
            return true;
        }

        float clamped = target;
        IReadOnlyList<StaticCollider> colliders = _physics.StaticColliders;
        for (int i = 0; i < colliders.Count; ++i)
        {
            StaticCollider c = colliders[i];
            if (!c.Enabled || (c.LayerMask & PhysicsLayers.World) == 0) continue;
            Aabb bounds = c.Bounds;
            if (!probe.Intersects(in bounds)) continue;
            if (moveX)
            {
                if (delta > 0.0f) clamped = MathF.Min(clamped, bounds.Min.X - RacerHalfExtents.X - WallEpsilon);
                else clamped = MathF.Max(clamped, bounds.Max.X + RacerHalfExtents.X + WallEpsilon);
            }
            else
            {
                if (delta > 0.0f) clamped = MathF.Min(clamped, bounds.Min.Z - RacerHalfExtents.Z - WallEpsilon);
                else clamped = MathF.Max(clamped, bounds.Max.Z + RacerHalfExtents.Z + WallEpsilon);
            }
        }
        resolvedCoord = delta > 0.0f ? MathF.Max(prev, clamped) : MathF.Min(prev, clamped);
        return true;
    }

    private void SyncTransforms(IGameContext context)
    {
        if (!_syncWorldNodes) return;
        Vector3 forward = new(-MathF.Sin(_yaw), 0.0f, -MathF.Cos(_yaw));
        _syncTransforms[0] = new TransformData(
            new Vector3(_position.X, RacerCenterY, _position.Z),
            new Vector3(0.0f, _yaw, 0.0f),
            RacerScale);
        _syncTransforms[1] = new TransformData(
            new Vector3(_position.X - forward.X * CameraFollowDistance, CameraFollowHeight, _position.Z - forward.Z * CameraFollowDistance),
            new Vector3(CameraPitchRadians, _yaw, 0.0f),
            Vector3.One);
        context.World.SetTransforms(_syncGuids, _syncTransforms);
    }

    private void DrawGameplayHud(IGameContext context)
    {
        context.Hud.Clear();
        context.Hud.DrawRect(18.0f, 18.0f, 340.0f, 128.0f, HudColor.PanelDark);
        context.Hud.DrawOutline(18.0f, 18.0f, 340.0f, 128.0f, 2.0f, HudColor.AccentCyan);
        context.Hud.DrawText(32.0f, 28.0f,
            string.Format(CultureInfo.InvariantCulture, "TIME {0:F2}S", LapTimeSeconds), HudColor.White, 2.0f);
        int clampedGate = Math.Clamp(NextGateIndex, 0, TimedRacingLevel.TotalCheckpoints);
        context.Hud.DrawText(32.0f, 52.0f, GateHudLabels[clampedGate], HudColor.AccentGold, 2.0f);
        context.Hud.DrawProgressBar(32.0f, 74.0f, 312.0f, 14.0f, clampedGate / (float)TimedRacingLevel.TotalCheckpoints,
            HudColor.Black, HudColor.AccentCyan, HudColor.MutedGray);
        string speedLine = _boostExtra > 0.25f
            ? string.Format(CultureInfo.InvariantCulture, "SPEED {0:F1} M/S BOOST!", MathF.Abs(_speed))
            : string.Format(CultureInfo.InvariantCulture, "SPEED {0:F1} M/S", MathF.Abs(_speed));
        context.Hud.DrawText(32.0f, 96.0f, speedLine, _boostExtra > 0.25f ? HudColor.AccentGold : HudColor.White, 2.0f);
        string bestLine = HasBestLap
            ? string.Format(CultureInfo.InvariantCulture, "BEST {0:F2}S", BestLapTimeSeconds)
            : "BEST --.--S";
        context.Hud.DrawText(32.0f, 120.0f, bestLine, HudColor.MutedGray, 2.0f);
    }

    private static float MoveTowardZero(float value, float maxDelta)
    {
        if (MathF.Abs(value) <= maxDelta) return 0.0f;
        return value > 0.0f ? value - maxDelta : value + maxDelta;
    }

    private sealed class EmptyInputState : IInputState
    {
        public bool IsKeyDown(KeyCode key) => false;
        public bool WasKeyPressed(KeyCode key) => false;
        public bool WasKeyReleased(KeyCode key) => false;
        public Vector2 PointerPosition => new(-1.0f, -1.0f);
        public Vector2 PointerDelta => Vector2.Zero;
        public Vector2 WheelDelta => Vector2.Zero;
        public bool IsPointerDown(PointerButton button) => false;
        public bool IsWindowFocused => true;
    }
}
