using System.Numerics;
using Atlantis.Engine;
using Atlantis.Gameplay;

namespace BlankProject.GameLogic;

// Pure-managed starter gameplay module on SystemGameModule (zero P/Invoke, ADR 0243/0246/0248/0274).
public sealed class GameModule : SystemGameModule
{
    public static readonly EntityGuid CubeEntity =
        EntityGuid.Parse("20300000-0000-4000-8000-000000000102");

    public const float MoveSpeed = 3.0f;
    public const float IdleYawSpeed = 0.5f;

    private readonly UpdateCounterSystem _updateCounter;
    private readonly CubeControlSystem _cubeControl;

    public GameModule()
    {
        _updateCounter = new UpdateCounterSystem();
        _cubeControl = new CubeControlSystem(_updateCounter);
    }

    public ulong UpdateCount => _updateCounter.UpdateCount;

    public static string Describe() =>
        $"BlankProject GameLogic targeting entity {CubeEntity}";

    // Default declarative bindings used by Launcher, Android touch host, and ReplayRunner tests (Specs 0207/0235).
    public static InputActionMap CreateDefaultInputActions() =>
        new InputActionMap()
            .BindAction("Exit", KeyCode.Escape)
            .BindTouchAction("Exit", 0.85f, 0.0f, 1.0f, 0.15f)
            .BindAxis2D("Move", KeyCode.A, KeyCode.D, KeyCode.S, KeyCode.W)
            .BindAxis2D("Move", KeyCode.LeftArrow, KeyCode.RightArrow, KeyCode.DownArrow, KeyCode.UpArrow)
            .BindTouchStick2D("Move", 0.2f, 0.78f, 0.15f, 0.1f);

    protected override void ConfigureSystems(SystemScheduler scheduler) =>
        scheduler.Add(_cubeControl).Add(_updateCounter);

    private sealed class CubeControlSystem : IGameSystem
    {
        private readonly UpdateCounterSystem _updateCounter;
        private bool _hasCube;

        public CubeControlSystem(UpdateCounterSystem updateCounter) => _updateCounter = updateCounter;

        public string Name => "BlankProject.CubeControl";
        public SystemPhase Phase => SystemPhase.FixedSimulation;

        public void ConfigureAccess(SystemAccessBuilder access) => access.ReadWorld().WriteWorld();

        public void OnStart(IGameContext context)
        {
            _hasCube = context.World.Exists(CubeEntity);
            context.Trace.AssertRule("BlankProject.CubeExists", _hasCube,
                _hasCube ? "starter cube present" : $"missing cube {CubeEntity}");
            if (_hasCube)
            {
                context.Trace.RecordEvent("BlankProject.Started", CubeEntity.ToString());
                context.LogInfo($"BlankProject started; controlling cube {CubeEntity} with WASD/Arrows (Esc to exit).");
            }
            else
            {
                context.LogError($"BlankProject starter cube {CubeEntity} not found in active scene.");
            }
        }

        public void OnTick(IGameContext context, float fixedDeltaTime)
        {
            if (context.Actions.WasActionJustPressed("Exit"))
            {
                context.Trace.RecordEvent("BlankProject.ExitRequested", "escape");
                context.RequestExit();
                return;
            }
            if (!_hasCube) return;

            Vector2 axis = context.Actions.ReadAxis2D("Move");
            Vector3 move = new(axis.X, 0.0f, -axis.Y);

            TransformData current = context.World.GetTransform(CubeEntity);
            Vector3 nextPos = current.Position + move * (MoveSpeed * fixedDeltaTime);
            Vector3 nextEuler = current.EulerAnglesRadians + new Vector3(0.0f, IdleYawSpeed * fixedDeltaTime, 0.0f);
            context.World.SetTransform(CubeEntity, current with { Position = nextPos, EulerAnglesRadians = nextEuler });
        }

        public void OnShutdown(IGameContext context)
        {
            context.Trace.RecordMetric("BlankProject.FixedTicks", context.TickCount);
            context.Trace.RecordEvent("BlankProject.Shutdown", $"ticks={context.TickCount}");
            context.LogInfo($"BlankProject shutting down after {context.TickCount} fixed tick(s) and {_updateCounter.UpdateCount} update(s).");
        }
    }

    private sealed class UpdateCounterSystem : IGameSystem
    {
        public ulong UpdateCount { get; private set; }
        public string Name => "BlankProject.UpdateCounter";
        public SystemPhase Phase => SystemPhase.RenderUpdate;

        public void OnTick(IGameContext context, float deltaTime) => UpdateCount++;

        public void OnShutdown(IGameContext context) =>
            context.Trace.RecordMetric("BlankProject.UpdateCount", UpdateCount);
    }
}
