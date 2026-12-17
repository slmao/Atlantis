using System.Collections.Generic;
using System.Numerics;
using Atlantis.Engine;
using Atlantis.Gameplay;

namespace RuinsPrototype.GameLogic;

// Pure-managed M2A broken-bridge prototype: jump gap, collect crystal once, retry on fall (Spec 0208 R5).
public sealed class RuinsGameModule : IGameModule
{
    public static readonly AssetGuid BrokenBridgeSceneGuid =
        AssetGuid.Parse("20800000-0000-4000-8000-000000000001");

    public static readonly EntityGuid StartBridgeEntity =
        EntityGuid.Parse("20800000-0000-4000-8000-000000000101");
    public static readonly EntityGuid FarBridgeEntity =
        EntityGuid.Parse("20800000-0000-4000-8000-000000000102");
    public static readonly EntityGuid CheckpointPadEntity =
        EntityGuid.Parse("20800000-0000-4000-8000-000000000103");
    public static readonly EntityGuid CrystalEntity =
        EntityGuid.Parse("20800000-0000-4000-8000-000000000104");
    public static readonly EntityGuid PlayerEntity =
        EntityGuid.Parse("20800000-0000-4000-8000-000000000105");

    public static readonly EntityGuid FallHazardTriggerEntity =
        EntityGuid.Parse("20800000-0000-4000-8000-000000000201");
    public static readonly EntityGuid StartCheckpointTriggerEntity =
        EntityGuid.Parse("20800000-0000-4000-8000-000000000202");

    public static readonly Vector3 InitialCheckpointPosition = new(-2.5f, 0.0f, 0.0f);

    private readonly PhysicsWorld _physics = new();
    private readonly List<TriggerEvent> _triggerEvents = new(8);
    private readonly EntityGuid[] _syncGuids = { PlayerEntity, CrystalEntity };
    private readonly TransformData[] _syncTransforms = new TransformData[2];

    private CharacterController _controller = new(InitialCheckpointPosition);
    private bool _syncWorldNodes;

    public int RetryCount { get; private set; }
    public int CrystalsCollected { get; private set; }
    public int HazardEnterEvents { get; private set; }
    public int CrystalEnterEvents { get; private set; }
    public int CrystalExitEvents { get; private set; }
    public Vector3 FinalPlayerPosition { get; private set; } = InitialCheckpointPosition;
    public ulong UpdateCount { get; private set; }

    public static InputActionMap CreateDefaultInputActions() =>
        new InputActionMap()
            .BindAction("Exit", KeyCode.Escape)
            .BindAction("Jump", KeyCode.Space)
            .BindAxis2D("Move", KeyCode.A, KeyCode.D, KeyCode.S, KeyCode.W)
            .BindAxis2D("Move", KeyCode.LeftArrow, KeyCode.RightArrow, KeyCode.DownArrow, KeyCode.UpArrow);

    public void OnStart(IGameContext context)
    {
        Atlantis.Generated.AtlantisGeneratedComponents.VerifyAllLayouts();

        _physics.Clear();
        // Start platform x in [-4.0, 0.0], gap x in [0.0, 2.2], far platform x in [2.2, 7.0], top at y = 0.0.
        _physics.AddStaticBox(StartBridgeEntity, new Aabb(new Vector3(-4.0f, -0.5f, -1.5f), new Vector3(0.0f, 0.0f, 1.5f)));
        _physics.AddStaticBox(FarBridgeEntity, new Aabb(new Vector3(2.2f, -0.5f, -1.5f), new Vector3(7.0f, 0.0f, 1.5f)));

        _physics.AddTriggerBox(
            StartCheckpointTriggerEntity,
            new Aabb(new Vector3(-3.1f, 0.0f, -0.8f), new Vector3(-1.9f, 2.0f, 0.8f)),
            tag: "Checkpoint");
        _physics.AddTriggerBox(
            FallHazardTriggerEntity,
            new Aabb(new Vector3(-20.0f, -20.0f, -20.0f), new Vector3(20.0f, -2.5f, 20.0f)),
            tag: "Hazard");
        _physics.AddTriggerBox(
            CrystalEntity,
            new Aabb(new Vector3(4.0f, 0.0f, -0.6f), new Vector3(5.0f, 1.8f, 0.6f)),
            tag: "Crystal");

        context.Components.Set(PlayerEntity, new PlayerProgress
        {
            ActiveCheckpoint = InitialCheckpointPosition,
            CrystalsCollected = 0,
            RetryCount = 0,
            LastGrounded = 1,
        });
        context.Components.Set(CrystalEntity, new CrystalPickup
        {
            Value = 1,
            Collected = 0,
            SpinPhase = 0.4f,
        });
        context.Components.Set(StartCheckpointTriggerEntity, new CheckpointMarker
        {
            SpawnPosition = InitialCheckpointPosition,
            Index = 0,
        });

        _controller = new CharacterController(InitialCheckpointPosition);
        _syncWorldNodes = context.World.Exists(PlayerEntity) && context.World.Exists(CrystalEntity);
        SyncTransforms(context, collected: false, spinPhase: 0.4f);
        context.LogInfo("RuinsPrototype started: WASD/Arrows move, Space jump across broken bridge, Esc exit.");
    }

    public void OnFixedTick(IGameContext context, float fixedDeltaTime)
    {
        if (context.Actions.WasActionJustPressed("Exit"))
        {
            context.RequestExit();
            return;
        }

        Vector2 move = context.Actions.ReadAxis2D("Move");
        bool jumpPressed = context.Actions.WasActionJustPressed("Jump");
        bool jumpHeld = context.Actions.IsActionPressed("Jump");
        CharacterMoveResult step = _controller.Step(_physics, move, jumpPressed, jumpHeld, fixedDeltaTime);

        context.Components.TryGet(PlayerEntity, out PlayerProgress progress);
        context.Components.TryGet(CrystalEntity, out CrystalPickup crystal);
        progress.LastGrounded = step.IsGrounded ? (byte)1 : (byte)0;

        Aabb actorBounds = _controller.GetBounds();
        _physics.EvaluateTriggers(PlayerEntity, in actorBounds, PhysicsLayers.Player, _triggerEvents);

        for (int i = 0; i < _triggerEvents.Count; ++i)
        {
            TriggerEvent ev = _triggerEvents[i];
            if (ev.Tag == "Checkpoint" && ev.Kind == TriggerEventKind.Enter &&
                context.Components.TryGet(ev.TriggerEntity, out CheckpointMarker cp))
            {
                progress.ActiveCheckpoint = cp.SpawnPosition;
            }
            else if (ev.Tag == "Hazard" && ev.Kind == TriggerEventKind.Enter)
            {
                HazardEnterEvents++;
                progress.RetryCount++;
                _controller.Teleport(progress.ActiveCheckpoint);
            }
            else if (ev.Tag == "Crystal")
            {
                if (ev.Kind == TriggerEventKind.Enter)
                {
                    CrystalEnterEvents++;
                    if (crystal.Collected == 0)
                    {
                        crystal.Collected = 1;
                        progress.CrystalsCollected += crystal.Value;
                    }
                }
                else if (ev.Kind == TriggerEventKind.Exit)
                {
                    CrystalExitEvents++;
                }
            }
        }

        if (crystal.Collected == 0) crystal.SpinPhase += 1.5f * fixedDeltaTime;

        context.Components.Set(PlayerEntity, in progress);
        context.Components.Set(CrystalEntity, in crystal);

        RetryCount = progress.RetryCount;
        CrystalsCollected = progress.CrystalsCollected;
        FinalPlayerPosition = _controller.Position;
        SyncTransforms(context, crystal.Collected != 0, crystal.SpinPhase);
    }

    public void OnUpdate(IGameContext context, float deltaTime) => UpdateCount++;

    public void OnShutdown(IGameContext context)
    {
        context.LogInfo(
            $"RuinsPrototype shutdown: ticks={context.TickCount}, retries={RetryCount}, crystals={CrystalsCollected}.");
    }

    private void SyncTransforms(IGameContext context, bool collected, float spinPhase)
    {
        if (!_syncWorldNodes) return;
        Vector3 feet = _controller.Position;
        _syncTransforms[0] = new TransformData(
            new Vector3(feet.X, feet.Y + _controller.Config.Height * 0.5f, feet.Z),
            Vector3.Zero,
            new Vector3(0.7f, _controller.Config.Height, 0.7f));
        _syncTransforms[1] = collected
            ? new TransformData(new Vector3(4.5f, -50.0f, 0.0f), Vector3.Zero, new Vector3(0.001f, 0.001f, 0.001f))
            : new TransformData(new Vector3(4.5f, 0.85f, 0.0f), new Vector3(0.0f, spinPhase, 0.0f), new Vector3(0.55f, 0.85f, 0.55f));
        context.World.SetTransforms(_syncGuids, _syncTransforms);
    }
}
