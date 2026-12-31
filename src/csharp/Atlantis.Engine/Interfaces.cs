using System;
using System.Numerics;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

// Packed bit flags returned by IWorldView.GetEntityStates (Spec 0227 R3).
public static class EntityStateFlags
{
    public const byte Exists = 1;
    public const byte Active = 2;
}

public readonly struct EntityBindingState
{
    public readonly bool Exists;
    public readonly bool Active;
    public readonly ulong Generation;
    public readonly EntityGuid Parent;
    public readonly bool HasParentWorldMatrix;
    public readonly Matrix4x4 ParentWorldMatrix;

    public bool HasParent => !Parent.IsNil;

    public EntityBindingState(
        bool exists,
        bool active,
        ulong generation,
        EntityGuid parent,
        bool hasParentWorldMatrix,
        Matrix4x4 parentWorldMatrix)
    {
        Exists = exists;
        Active = active;
        Generation = generation;
        Parent = parent;
        HasParentWorldMatrix = hasParentWorldMatrix;
        ParentWorldMatrix = parentWorldMatrix;
    }
}

public interface IWorldView
{
    bool Exists(EntityGuid entity);
    TransformData GetTransform(EntityGuid entity);
    void SetTransform(EntityGuid entity, TransformData transform);

    // Batched Span accessors (Spec 0207 R1) reduce per-frame P/Invoke crossings from O(N) to O(1).
    void GetTransforms(ReadOnlySpan<EntityGuid> entities, Span<TransformData> destination)
    {
        if (entities.Length != destination.Length)
            throw new ArgumentException("entities and destination spans must have equal length.");
        for (int i = 0; i < entities.Length; ++i) destination[i] = GetTransform(entities[i]);
    }

    void SetTransforms(ReadOnlySpan<EntityGuid> entities, ReadOnlySpan<TransformData> transforms)
    {
        if (entities.Length != transforms.Length)
            throw new ArgumentException("entities and transforms spans must have equal length.");
        for (int i = 0; i < entities.Length; ++i) SetTransform(entities[i], transforms[i]);
    }

    // Batched existence, active-state, and optional transform query (Spec 0227 R3).
    void GetEntityStates(ReadOnlySpan<EntityGuid> entities, Span<byte> outFlags, Span<TransformData> outTransforms)
    {
        if (entities.Length != outFlags.Length)
            throw new ArgumentException("entities and outFlags spans must have equal length.");
        if (!outTransforms.IsEmpty && outTransforms.Length != entities.Length)
            throw new ArgumentException("outTransforms must be empty or match entities length.");
        for (int i = 0; i < entities.Length; ++i)
        {
            EntityGuid g = entities[i];
            if (Exists(g))
            {
                outFlags[i] = IsActive(g)
                    ? (byte)(EntityStateFlags.Exists | EntityStateFlags.Active)
                    : EntityStateFlags.Exists;
                if (!outTransforms.IsEmpty) outTransforms[i] = GetTransform(g);
            }
            else
            {
                outFlags[i] = 0;
                if (!outTransforms.IsEmpty) outTransforms[i] = TransformData.Identity;
            }
        }
    }

    // Backward-compatible generation and active-state queries (Spec 0219 R3).
    ulong GetGeneration(EntityGuid entity) => Exists(entity) ? 1UL : 0UL;
    EntityRef GetRef(EntityGuid entity) => new(entity, GetGeneration(entity));
    bool IsAlive(EntityRef entity) => entity.IsValid && GetGeneration(entity.Guid) == entity.Generation;
    bool IsActive(EntityGuid entity) => Exists(entity);
    bool IsActive(EntityRef entity) => IsAlive(entity) && IsActive(entity.Guid);
    // Per-entity runtime linear emissive RGB override feeding rendering & incremental GI (Spec 0340 R3 / C ABI v1.29).
    void SetEntityEmissive(EntityGuid entity, Vector3? linearRgb) { }
    Vector3? GetEntityEmissive(EntityGuid entity) => null;

    // Parent-child hierarchy queries for world-space physics & scene sync (Spec 0350 R2 / C ABI v1.36).
    bool TryGetParent(EntityGuid entity, out EntityGuid parent)
    {
        parent = default;
        return false;
    }

    bool TryGetWorldMatrix(EntityGuid entity, out Matrix4x4 worldMatrix)
    {
        if (!Exists(entity))
        {
            worldMatrix = Matrix4x4.Identity;
            return false;
        }
        Matrix4x4 acc = Physics3DTransformMath.BuildLocalMatrix(GetTransform(entity));
        EntityGuid current = entity;
        for (int depth = 0; depth < 64 && TryGetParent(current, out EntityGuid parent) && !parent.IsNil && Exists(parent); ++depth)
        {
            acc *= Physics3DTransformMath.BuildLocalMatrix(GetTransform(parent));
            current = parent;
        }
        worldMatrix = acc;
        return true;
    }

    // Batched entity generation + parent hierarchy query for O(1) physics writeback (Spec 0364 R1 / C ABI v1.46).
    bool SupportsBatchEntityBindings => false;

    void GetEntityBindingStates(ReadOnlySpan<EntityGuid> entities, Span<EntityBindingState> outStates)
    {
        if (entities.Length != outStates.Length)
            throw new ArgumentException("entities and outStates spans must have equal length.");
        for (int i = 0; i < entities.Length; ++i)
        {
            EntityGuid g = entities[i];
            if (!g.IsNil && Exists(g))
            {
                ulong gen = GetGeneration(g);
                bool active = IsActive(g);
                if (TryGetParent(g, out EntityGuid parent) && !parent.IsNil && Exists(parent))
                {
                    bool hasMat = TryGetWorldMatrix(parent, out Matrix4x4 parentWorld);
                    outStates[i] = new EntityBindingState(
                        true, active, gen, parent, hasMat, hasMat ? parentWorld : Matrix4x4.Identity);
                }
                else
                {
                    outStates[i] = new EntityBindingState(true, active, gen, default, false, Matrix4x4.Identity);
                }
            }
            else
            {
                outStates[i] = default;
            }
        }
    }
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
    // Multi-touch state in viewport pixel coordinates (0 B/tick steady state, Spec 0235 R3).
    int TouchCount => 0;
    ReadOnlySpan<TouchPoint> Touches => ReadOnlySpan<TouchPoint>.Empty;
    Vector2 TouchViewportSize => new(1280.0f, 720.0f);
}

public interface IInputActions
{
    bool IsActionPressed(string actionName);
    bool WasActionJustPressed(string actionName);
    bool WasActionJustReleased(string actionName);
    float ReadAxis1D(string axisName);
    Vector2 ReadAxis2D(string axisName);
}

public interface IGameContext
{
    IWorldView World { get; }
    IEntityCommands Commands { get; }
    IAnimationView Animations { get; }
    IHudView Hud { get; }
    // Batched 2D UI overlay & safe-area surface alongside legacy IHudView (Spec 0238 R4).
    IUiView Ui => EmptyUiView.Instance;
    // World-space depth-projected ground decals (Spec 0274 R6 / ADR 0311 D5).
    IDecalView Decals => EmptyDecalView.Instance;
    // Depth-absorbing, refracting, shoreline-foam water surfaces (Spec 0281 R5 / ADR 0318 D4).
    IWaterView Water => EmptyWaterView.Instance;
    // Deferred mesh-to-terrain base blending (Spec 0336 R5 / ADR 0370).
    ITerrainBlendView TerrainBlend => EmptyTerrainBlendView.Instance;
    // GPU-instanced procedural multi-blade foliage scatter (Spec 0341 R4 / ADR 0375).
    IFoliageFieldView Foliage => EmptyFoliageFieldView.Instance;
    // Renderer-native screen-coverage MeshLodGroup registry & stats (Spec 0283 R5 / ADR 0320 D4).
    ILodView Lod => EmptyLodView.Instance;
    // Hardware-instanced 3D VFX particle system (Spec 0291 R4 / ADR 0327 D4).
    IVfxView Vfx => EmptyVfxView.Instance;
    // Immediate-mode dynamic Point/Spot lights & atmosphere overrides (Spec 0298 R5 / ADR 0333).
    ILightView Lights => EmptyLightView.Instance;
    // Hardware-instanced vegetation wind sway controls (Spec 0298 R5 / ADR 0333).
    IWindView Wind => EmptyWindView.Instance;
    // Opt-in native Jolt 3D physics world (Spec 0344 R4 / ADR 0378 D4; disabled unless module implements IPhysics3DModule).
    IPhysics3DView Physics3D => DisabledPhysics3DView.Instance;
    IAudioView Audio { get; }
    ISceneManager Scenes { get; }
    ISaveStore Saves { get; }
    IInputState Input { get; }
    IInputActions Actions { get; }
    ComponentStore Components { get; }
    // Host-owned zero-allocation typed event queue advanced before each FixedTick and cleared on scene swap (Spec 0229 R3).
    IEventBus Events => EmptyEventBus.Instance;
    // Asynchronous background asset loader pumped between frames/ticks (Spec 0232 R2).
    IAssetLoader Assets => EmptyAssetLoader.Instance;
    // Structured Phase 02 playtest trace recorder (no-op singleton when disabled, Spec 0233 R1).
    IPlaytestTrace Trace => EmptyPlaytestTrace.Instance;
    // Live render telemetry, present-mode policy, and in-process PNG frame capture (Spec 0243 R4).
    IRenderDiagnostics Diagnostics => EmptyRenderDiagnostics.Instance;
    ulong TickCount { get; }
    double ElapsedFixedTime { get; }
    float InterpolationAlpha { get; }
    void RequestExit();
    void LogInfo(string message);
    void LogError(string message);
}

public interface IGameModule
{
    void OnStart(IGameContext context);
    void OnFixedTick(IGameContext context, float fixedDeltaTime);
    // Optional render-rate hook executed after FixedTick steps and before presentation (Spec 0207 R2).
    void OnUpdate(IGameContext context, float deltaTime) { }
    // Optional hook invoked at a safe frame boundary right after a catalog scene switch or clean restart (Spec 0215 R4).
    void OnSceneLoaded(IGameContext context, SceneTransitionInfo transition) { }
    // Optional hooks invoked when the host enters or exits background pause (Spec 0235 R3).
    void OnPause(IGameContext context) { }
    void OnResume(IGameContext context) { }
    void OnShutdown(IGameContext context);
}
