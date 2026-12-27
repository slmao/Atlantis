using System.Runtime.InteropServices;

namespace Atlantis.Engine.Native;

// Quarantined [LibraryImport] declarations for standalone C ABI v1.34 3D physics (Spec 0344 R3 / ADR 0378 D3).
internal static unsafe partial class NativePhysicsMethods
{
    private const string LibraryName = NativeMethods.LibraryName;

    [LibraryImport(LibraryName)]
    internal static partial byte atlantis_physics_is_available();

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_world_create(
        in NativePhysicsWorldConfig config,
        out nint world);

    [LibraryImport(LibraryName)]
    internal static partial void atlantis_physics_world_destroy(nint world);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_apply_commands(
        nint world,
        NativePhysicsCommand* commands,
        uint count,
        NativePhysicsBodyHandle* outHandles,
        out uint outFailedIndex);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_step(
        nint world,
        float fixedDt,
        ulong tickIndex);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_read_changes(
        nint world,
        NativePhysicsBodyState* outStates,
        uint capacity,
        out uint outCount,
        out uint outRequired);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_world_get_stats(
        nint world,
        ref NativePhysicsWorldStats outStats);
}
