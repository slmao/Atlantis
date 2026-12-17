using System.Numerics;
using Atlantis.Engine;
using Atlantis.Gameplay;

namespace BlankProject.GameLogic;

// Pure-managed starter gameplay module (zero P/Invoke, ADR 0243/0246 iOS hot-update compliant).
public sealed class GameModule : IGameModule
{
    public static readonly EntityGuid CubeEntity =
        EntityGuid.Parse("20300000-0000-4000-8000-000000000102");

    public const float MoveSpeed = 3.0f;
    public const float IdleYawSpeed = 0.5f;

    private bool _hasCube;

    public static string Describe() =>
        $"BlankProject GameLogic targeting entity {CubeEntity}";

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
        if (context.Input.WasKeyPressed(KeyCode.Escape))
        {
            context.RequestExit();
            return;
        }
        if (!_hasCube) return;

        float moveX = 0.0f;
        float moveZ = 0.0f;
        if (context.Input.IsKeyDown(KeyCode.A) || context.Input.IsKeyDown(KeyCode.LeftArrow)) moveX -= 1.0f;
        if (context.Input.IsKeyDown(KeyCode.D) || context.Input.IsKeyDown(KeyCode.RightArrow)) moveX += 1.0f;
        if (context.Input.IsKeyDown(KeyCode.W) || context.Input.IsKeyDown(KeyCode.UpArrow)) moveZ -= 1.0f;
        if (context.Input.IsKeyDown(KeyCode.S) || context.Input.IsKeyDown(KeyCode.DownArrow)) moveZ += 1.0f;

        Vector3 move = new(moveX, 0.0f, moveZ);
        if (move.LengthSquared() > 1.0f) move = Vector3.Normalize(move);

        TransformData current = context.World.GetTransform(CubeEntity);
        Vector3 nextPos = current.Position + move * (MoveSpeed * fixedDeltaTime);
        Vector3 nextEuler = current.EulerAnglesRadians + new Vector3(0.0f, IdleYawSpeed * fixedDeltaTime, 0.0f);
        context.World.SetTransform(CubeEntity, current with { Position = nextPos, EulerAnglesRadians = nextEuler });
    }

    public void OnShutdown(IGameContext context)
    {
        context.LogInfo($"BlankProject shutting down after {context.TickCount} fixed tick(s).");
    }
}
