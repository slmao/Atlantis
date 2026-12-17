using System.Numerics;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

public interface IWorldView
{
    bool Exists(EntityGuid entity);
    TransformData GetTransform(EntityGuid entity);
    void SetTransform(EntityGuid entity, TransformData transform);
}

public interface IInputState
{
    bool IsKeyDown(KeyCode key);
    bool WasKeyPressed(KeyCode key);
    bool WasKeyReleased(KeyCode key);
    Vector2 PointerPosition { get; }
    Vector2 PointerDelta { get; }
    Vector2 WheelDelta { get; }
    bool IsPointerDown(PointerButton button);
    bool IsWindowFocused { get; }
}

public interface IGameContext
{
    IWorldView World { get; }
    IInputState Input { get; }
    ulong TickCount { get; }
    double ElapsedFixedTime { get; }
    void RequestExit();
    void LogInfo(string message);
    void LogError(string message);
}

public interface IGameModule
{
    void OnStart(IGameContext context);
    void OnFixedTick(IGameContext context, float fixedDeltaTime);
    void OnShutdown(IGameContext context);
}
