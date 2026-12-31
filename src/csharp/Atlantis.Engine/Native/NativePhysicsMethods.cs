using System.Runtime.InteropServices;

namespace Atlantis.Engine.Native;

// Quarantined [LibraryImport] declarations for standalone C ABI v1.34/v1.35 3D physics (Specs 0344 & 0348).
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
    internal static partial int atlantis_physics_apply_commands_v2(
        nint world,
        NativePhysicsCommandV2* commands,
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
    internal static partial int atlantis_physics_read_events(
        nint world,
        NativePhysicsEvent* outEvents,
        uint capacity,
        out uint outCount,
        out uint outRequired);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_query_batch(
        nint world,
        NativePhysicsQuery* queries,
        uint queryCount,
        NativePhysicsQueryHit* outHits,
        uint hitCapacity,
        NativePhysicsQueryRange* outRanges,
        out uint outHitCount,
        out uint outRequiredHits);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_world_get_stats(
        nint world,
        ref NativePhysicsWorldStats outStats);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_cook_shape(
        in NativePhysicsShapeCookDesc desc,
        byte* outBlob,
        uint capacity,
        out uint outSize,
        out uint outRequired);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_shape_create_from_blob(
        nint world,
        byte* blob,
        uint blobSize,
        out NativePhysicsShapeHandle outShape);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_shape_destroy(
        nint world,
        NativePhysicsShapeHandle shape);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_apply_commands_v3(
        nint world,
        NativePhysicsCommandV3* commands,
        uint count,
        NativePhysicsBodyHandle* outHandles,
        out uint outFailedIndex);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_extract_debug_lines(
        nint world,
        in NativePhysicsDebugDrawOptions options,
        NativeDebugLine* outLines,
        uint capacity,
        out uint outCount,
        out uint outRequired);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_character_create(
        nint world,
        in NativePhysicsCharacterCreateDesc desc,
        out NativePhysicsCharacterHandle outCharacter);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_character_destroy(
        nint world,
        NativePhysicsCharacterHandle character);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_character_set_controls(
        nint world,
        NativePhysicsCharacterControl* controls,
        uint count,
        out uint outFailedIndex);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_character_teleport(
        nint world,
        in NativePhysicsCharacterTeleport teleport);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_character_read_states(
        nint world,
        NativePhysicsCharacterState* outStates,
        uint capacity,
        out uint outCount,
        out uint outRequired);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_joint_create(
        nint world,
        in NativePhysicsJointCreateDesc desc,
        out NativePhysicsJointHandle outJoint);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_joint_destroy(
        nint world,
        NativePhysicsJointHandle joint);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_joint_set_controls(
        nint world,
        NativePhysicsJointControl* controls,
        uint count,
        out uint outFailedIndex);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_joint_read_states(
        nint world,
        NativePhysicsJointState* outStates,
        uint capacity,
        out uint outCount,
        out uint outRequired);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_ragdoll_create(
        nint world,
        in NativePhysicsRagdollCreateDesc desc,
        out NativePhysicsRagdollHandle outRagdoll);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_ragdoll_destroy(
        nint world,
        NativePhysicsRagdollHandle ragdoll);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_ragdoll_set_control(
        nint world,
        in NativePhysicsRagdollControl control);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_ragdoll_add_impulse(
        nint world,
        NativePhysicsRagdollHandle ragdoll,
        int partIndex,
        float* impulse);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_ragdoll_read_poses(
        nint world,
        NativePhysicsRagdollHandle ragdoll,
        NativePhysicsRagdollPartState* outStates,
        uint capacity,
        out uint outCount,
        out uint outRequired);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_vehicle_create(
        nint world,
        in NativePhysicsVehicleCreateDesc desc,
        out NativePhysicsVehicleHandle outVehicle);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_vehicle_destroy(
        nint world,
        NativePhysicsVehicleHandle vehicle);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_vehicle_set_controls(
        nint world,
        NativePhysicsVehicleControl* controls,
        uint count,
        out uint outFailedIndex);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_vehicle_read_states(
        nint world,
        NativePhysicsVehicleState* outStates,
        uint capacity,
        out uint outCount,
        out uint outRequired);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_vehicle_read_wheel_states(
        nint world,
        NativePhysicsVehicleHandle vehicle,
        NativePhysicsVehicleWheelState* outWheels,
        uint capacity,
        out uint outCount,
        out uint outRequired);

    // P5 Multithreading, APSN v1 Snapshots, Determinism Digest & Batch AI Worlds (C ABI v1.45; Spec 0361 R5).
    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_world_create_v2(
        in NativePhysicsWorldConfigV2 config,
        out nint outWorld);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_get_determinism_info(
        nint world,
        ref NativePhysicsDeterminismInfo outInfo);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_world_compute_digest(
        nint world,
        out ulong outDigest);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_snapshot_save(
        nint world,
        byte* outBytes,
        uint capacity,
        out uint outSize,
        out uint outRequired);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_snapshot_restore(
        nint world,
        byte* bytes,
        uint size);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_batch_create(
        in NativePhysicsBatchConfig config,
        out nint outBatch);

    [LibraryImport(LibraryName)]
    internal static partial void atlantis_physics_batch_destroy(nint batch);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_batch_get_world(
        nint batch,
        uint worldIndex,
        out nint outWorld);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_batch_step(
        nint batch,
        float fixedDt,
        ulong tickIndex,
        byte* activeMask,
        uint maskCount,
        out uint outSteppedCount);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_batch_compute_digests(
        nint batch,
        ulong* outDigests,
        uint capacity,
        out uint outCount);

    [LibraryImport(LibraryName)]
    internal static partial int atlantis_physics_batch_restore_snapshots(
        nint batch,
        byte** snapshots,
        uint* snapshotSizes,
        uint count,
        out uint outRestoredCount);
}
