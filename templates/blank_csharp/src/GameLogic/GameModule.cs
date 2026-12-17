using System.Numerics;
using Atlantis.Engine;
using Atlantis.Gameplay;

namespace BlankProject.GameLogic;

// Pure-managed starter gameplay module (zero P/Invoke, ADR 0243/0246/0248 iOS hot-update compliant).
public sealed class GameModule : IGameModule
{
    public static readonly EntityGuid CubeEntity =
        EntityGuid.Parse("20300000-0000-4000-8000-000000000102");

    public const float MoveSpeed = 3.0f;
    public const float IdleYawSpeed = 0.5f;

    private bool _hasCube;

    public ulong UpdateCount { get; private set; }

    public static string Describe() =>
        $"BlankProject GameLogic targeting entity {CubeEntity}";

    // Default declarative bindings used by Launcher and headless ReplayRunner tests (Spec 0207 R3).
    public static InputActionMap CreateDefaultInputActions() =>
        new InputActionMap()
            .BindAction("Exit", KeyCode.Escape)
            .BindAxis2D("Move", KeyCode.A, KeyCode.D, KeyCode.S, KeyCode.W)
            .BindAxis2D("Move", KeyCode.LeftArrow, KeyCode.RightArrow, KeyCode.DownArrow, KeyCode.UpArrow);

    public void OnStart(IGameContext context)
    {
        _hasCube = context.World.Exists(CubeEntity);
        if (_hasCube)
            context.LogInfo($"BlankProject started; controlling cube {CubeEntity} with WASD/Arrows (Esc to exit).");
        else
            context.LogError($"BlankProject starter cube {CubeEntity} not found in active scene.");
    }

    public void OnFixedTick(IGameContext context, float fixedDeltaTime)
    {
        if (context.Actions.WasActionJustPressed("Exit"))
        {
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

    public void OnUpdate(IGameContext context, float deltaTime) => UpdateCount++;

    public void OnShutdown(IGameContext context)
    {
        context.LogInfo($"BlankProject shutting down after {context.TickCount} fixed tick(s) and {UpdateCount} update(s).");
    }
}
