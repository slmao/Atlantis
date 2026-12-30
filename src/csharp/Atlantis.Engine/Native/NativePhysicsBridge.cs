using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Atlantis.Engine.Native;

// Quarantined managed wrapper around opaque AtlantisPhysicsWorld* (zero Vulkan dependency; Specs 0344 & 0348).
internal sealed unsafe class NativePhysicsBridge : IDisposable
{
    private const int ResultOk = 0;
    private const int ResultRefused = 3;

    private nint _handle;
    private readonly uint _abiMinor;
    private long _boundaryTicks;
    private long _boundaryCrossings;

    private NativePhysicsBridge(nint handle, uint abiMinor)
    {
        _handle = handle;
        _abiMinor = abiMinor;
    }

    internal uint AbiMinor => _abiMinor;
    internal bool SupportsP1 => _abiMinor >= NativePhysicsConstants.RequiredP1AbiMinor;
    internal bool SupportsP2 => _abiMinor >= NativePhysicsConstants.RequiredP2AbiMinor;
    internal bool SupportsP3 => _abiMinor >= NativePhysicsConstants.RequiredP3AbiMinor;
    internal bool SupportsP4A => _abiMinor >= NativePhysicsConstants.RequiredP4AAbiMinor;
    internal long BoundaryTicks => _boundaryTicks;
    internal long BoundaryCrossings => _boundaryCrossings;

    internal void ResetTimingCounters()
    {
        _boundaryTicks = 0;
        _boundaryCrossings = 0;
    }

    internal static void VerifyLayoutParity()
    {
        static void Check(int actual, int expected, string label)
        {
            if (actual != expected)
                throw new InvalidOperationException($"Physics3D ABI layout mismatch for {label}: expected {expected}, got {actual}.");
        }

        // C ABI v1.34 frozen structs
        Check(Unsafe.SizeOf<NativePhysicsBodyHandle>(), 16, "NativePhysicsBodyHandle.Size");
        Check((int)Marshal.OffsetOf<NativePhysicsBodyHandle>(nameof(NativePhysicsBodyHandle.WorldId)), 0, "Handle.WorldId");
        Check((int)Marshal.OffsetOf<NativePhysicsBodyHandle>(nameof(NativePhysicsBodyHandle.Slot)), 4, "Handle.Slot");
        Check((int)Marshal.OffsetOf<NativePhysicsBodyHandle>(nameof(NativePhysicsBodyHandle.Generation)), 8, "Handle.Generation");

        Check(Unsafe.SizeOf<NativePhysicsWorldConfig>(), 32, "NativePhysicsWorldConfig.Size");
        Check((int)Marshal.OffsetOf<NativePhysicsWorldConfig>(nameof(NativePhysicsWorldConfig.GravityX)), 4, "Config.GravityX");
        Check((int)Marshal.OffsetOf<NativePhysicsWorldConfig>(nameof(NativePhysicsWorldConfig.MaxBodies)), 16, "Config.MaxBodies");
        Check((int)Marshal.OffsetOf<NativePhysicsWorldConfig>(nameof(NativePhysicsWorldConfig.TempAllocatorBytes)), 28, "Config.TempAllocatorBytes");

        Check(Unsafe.SizeOf<NativePhysicsCommand>(), 168, "NativePhysicsCommand.Size");
        Check((int)Marshal.OffsetOf<NativePhysicsCommand>(nameof(NativePhysicsCommand.Handle)), 8, "Command.Handle");
        Check((int)Marshal.OffsetOf<NativePhysicsCommand>(nameof(NativePhysicsCommand.EntityGuid)), 24, "Command.EntityGuid");
        Check((int)Marshal.OffsetOf<NativePhysicsCommand>(nameof(NativePhysicsCommand.EntityGeneration)), 40, "Command.EntityGeneration");
        Check((int)Marshal.OffsetOf<NativePhysicsCommand>(nameof(NativePhysicsCommand.Mass)), 52, "Command.Mass");
        Check((int)Marshal.OffsetOf<NativePhysicsCommand>(nameof(NativePhysicsCommand.PosX)), 56, "Command.PosX");
        Check((int)Marshal.OffsetOf<NativePhysicsCommand>(nameof(NativePhysicsCommand.RotX)), 68, "Command.RotX");
        Check((int)Marshal.OffsetOf<NativePhysicsCommand>(nameof(NativePhysicsCommand.HalfX)), 84, "Command.HalfX");
        Check((int)Marshal.OffsetOf<NativePhysicsCommand>(nameof(NativePhysicsCommand.ScaleX)), 96, "Command.ScaleX");
        Check((int)Marshal.OffsetOf<NativePhysicsCommand>(nameof(NativePhysicsCommand.ImpX)), 132, "Command.ImpX");
        Check((int)Marshal.OffsetOf<NativePhysicsCommand>(nameof(NativePhysicsCommand.Friction)), 144, "Command.Friction");

        Check(Unsafe.SizeOf<NativePhysicsBodyState>(), 104, "NativePhysicsBodyState.Size");
        Check((int)Marshal.OffsetOf<NativePhysicsBodyState>(nameof(NativePhysicsBodyState.EntityGuid)), 16, "State.EntityGuid");
        Check((int)Marshal.OffsetOf<NativePhysicsBodyState>(nameof(NativePhysicsBodyState.EntityGeneration)), 32, "State.EntityGeneration");
        Check((int)Marshal.OffsetOf<NativePhysicsBodyState>(nameof(NativePhysicsBodyState.PosX)), 40, "State.PosX");
        Check((int)Marshal.OffsetOf<NativePhysicsBodyState>(nameof(NativePhysicsBodyState.RotX)), 52, "State.RotX");
        Check((int)Marshal.OffsetOf<NativePhysicsBodyState>(nameof(NativePhysicsBodyState.LinVelX)), 68, "State.LinVelX");
        Check((int)Marshal.OffsetOf<NativePhysicsBodyState>(nameof(NativePhysicsBodyState.AngVelX)), 80, "State.AngVelX");
        Check((int)Marshal.OffsetOf<NativePhysicsBodyState>(nameof(NativePhysicsBodyState.Flags)), 92, "State.Flags");

        Check(Unsafe.SizeOf<NativePhysicsWorldStats>(), 32, "NativePhysicsWorldStats.Size");
        Check((int)Marshal.OffsetOf<NativePhysicsWorldStats>(nameof(NativePhysicsWorldStats.StepCount)), 24, "Stats.StepCount");

        // C ABI v1.35 additive structs (Spec 0348 R5)
        Check(Unsafe.SizeOf<NativePhysicsCommandV2>(), 184, "NativePhysicsCommandV2.Size");
        Check((int)Marshal.OffsetOf<NativePhysicsCommandV2>(nameof(NativePhysicsCommandV2.Handle)), 8, "CmdV2.Handle");
        Check((int)Marshal.OffsetOf<NativePhysicsCommandV2>(nameof(NativePhysicsCommandV2.EntityGuid)), 24, "CmdV2.EntityGuid");
        Check((int)Marshal.OffsetOf<NativePhysicsCommandV2>(nameof(NativePhysicsCommandV2.EntityGeneration)), 40, "CmdV2.EntityGeneration");
        Check((int)Marshal.OffsetOf<NativePhysicsCommandV2>(nameof(NativePhysicsCommandV2.LayerBits)), 52, "CmdV2.LayerBits");
        Check((int)Marshal.OffsetOf<NativePhysicsCommandV2>(nameof(NativePhysicsCommandV2.CollisionMask)), 56, "CmdV2.CollisionMask");
        Check((int)Marshal.OffsetOf<NativePhysicsCommandV2>(nameof(NativePhysicsCommandV2.Mass)), 68, "CmdV2.Mass");
        Check((int)Marshal.OffsetOf<NativePhysicsCommandV2>(nameof(NativePhysicsCommandV2.PosX)), 92, "CmdV2.PosX");
        Check((int)Marshal.OffsetOf<NativePhysicsCommandV2>(nameof(NativePhysicsCommandV2.RotX)), 104, "CmdV2.RotX");
        Check((int)Marshal.OffsetOf<NativePhysicsCommandV2>(nameof(NativePhysicsCommandV2.ShapeParam0)), 120, "CmdV2.ShapeParam0");
        Check((int)Marshal.OffsetOf<NativePhysicsCommandV2>(nameof(NativePhysicsCommandV2.VecParamX)), 168, "CmdV2.VecParamX");

        Check(Unsafe.SizeOf<NativePhysicsQuery>(), 120, "NativePhysicsQuery.Size");
        Check((int)Marshal.OffsetOf<NativePhysicsQuery>(nameof(NativePhysicsQuery.IgnoreBody)), 24, "Query.IgnoreBody");
        Check((int)Marshal.OffsetOf<NativePhysicsQuery>(nameof(NativePhysicsQuery.IgnoreEntityGeneration)), 56, "Query.IgnoreEntityGeneration");
        Check((int)Marshal.OffsetOf<NativePhysicsQuery>(nameof(NativePhysicsQuery.OriginX)), 64, "Query.OriginX");
        Check((int)Marshal.OffsetOf<NativePhysicsQuery>(nameof(NativePhysicsQuery.ShapeParam0)), 104, "Query.ShapeParam0");

        Check(Unsafe.SizeOf<NativePhysicsQueryHit>(), 88, "NativePhysicsQueryHit.Size");
        Check((int)Marshal.OffsetOf<NativePhysicsQueryHit>(nameof(NativePhysicsQueryHit.Body)), 8, "QueryHit.Body");
        Check((int)Marshal.OffsetOf<NativePhysicsQueryHit>(nameof(NativePhysicsQueryHit.EntityGeneration)), 40, "QueryHit.EntityGeneration");
        Check((int)Marshal.OffsetOf<NativePhysicsQueryHit>(nameof(NativePhysicsQueryHit.Distance)), 60, "QueryHit.Distance");
        Check((int)Marshal.OffsetOf<NativePhysicsQueryHit>(nameof(NativePhysicsQueryHit.NormalX)), 76, "QueryHit.NormalX");

        Check(Unsafe.SizeOf<NativePhysicsQueryRange>(), 8, "NativePhysicsQueryRange.Size");

        Check(Unsafe.SizeOf<NativePhysicsEvent>(), 136, "NativePhysicsEvent.Size");
        Check((int)Marshal.OffsetOf<NativePhysicsEvent>(nameof(NativePhysicsEvent.BodyA)), 8, "Event.BodyA");
        Check((int)Marshal.OffsetOf<NativePhysicsEvent>(nameof(NativePhysicsEvent.EntityAGeneration)), 56, "Event.EntityAGeneration");
        Check((int)Marshal.OffsetOf<NativePhysicsEvent>(nameof(NativePhysicsEvent.EntityBGeneration)), 80, "Event.EntityBGeneration");
        Check((int)Marshal.OffsetOf<NativePhysicsEvent>(nameof(NativePhysicsEvent.ContactPointX)), 104, "Event.ContactPointX");
        Check((int)Marshal.OffsetOf<NativePhysicsEvent>(nameof(NativePhysicsEvent.NormalImpulse)), 132, "Event.NormalImpulse");

        // C ABI v1.36 additive structs (Spec 0350 R4)
        Check(Unsafe.SizeOf<NativePhysicsShapeHandle>(), 16, "NativePhysicsShapeHandle.Size");
        Check(Unsafe.SizeOf<NativePhysicsSubShapeDesc>(), sizeof(nint) == 8 ? 80 : 76, "NativePhysicsSubShapeDesc.Size");
        Check(Unsafe.SizeOf<NativePhysicsShapeCookDesc>(), sizeof(nint) == 8 ? 160 : 144, "NativePhysicsShapeCookDesc.Size");
        Check(Unsafe.SizeOf<NativePhysicsCommandV3>(), 216, "NativePhysicsCommandV3.Size");
        Check((int)Marshal.OffsetOf<NativePhysicsCommandV3>(nameof(NativePhysicsCommandV3.ShapeHandle)), 48, "CmdV3.ShapeHandle");
        Check((int)Marshal.OffsetOf<NativePhysicsCommandV3>(nameof(NativePhysicsCommandV3.PosX)), 108, "CmdV3.PosX");
        Check((int)Marshal.OffsetOf<NativePhysicsCommandV3>(nameof(NativePhysicsCommandV3.LocalCenterX)), 136, "CmdV3.LocalCenterX");
        Check((int)Marshal.OffsetOf<NativePhysicsCommandV3>(nameof(NativePhysicsCommandV3.ShapeParam0)), 148, "CmdV3.ShapeParam0");
        Check((int)Marshal.OffsetOf<NativePhysicsCommandV3>(nameof(NativePhysicsCommandV3.ScaleX)), 160, "CmdV3.ScaleX");
        Check((int)Marshal.OffsetOf<NativePhysicsCommandV3>(nameof(NativePhysicsCommandV3.VecParamX)), 196, "CmdV3.VecParamX");
        Check(Unsafe.SizeOf<NativePhysicsDebugDrawOptions>(), 16, "NativePhysicsDebugDrawOptions.Size");
        Check(Unsafe.SizeOf<NativeDebugLine>(), 40, "NativeDebugLine.Size");

        // P1/P2 pure-managed C11-blittable value components (ADR 0382 D5 & ADR 0384 D1)
        Check(Unsafe.SizeOf<PhysicsMaterial3D>(), 20, "PhysicsMaterial3D.Size");
        Check(Unsafe.SizeOf<Rigidbody3D>(), 28, "Rigidbody3D.Size");
        Check((int)Marshal.OffsetOf<Rigidbody3D>(nameof(Rigidbody3D.Friction)), 8, "Rigidbody3D.Friction");
        Check((int)Marshal.OffsetOf<Rigidbody3D>(nameof(Rigidbody3D.GravityFactor)), 24, "Rigidbody3D.GravityFactor");
        Check(Unsafe.SizeOf<BoxCollider3D>(), 44, "BoxCollider3D.Size");
        Check((int)Marshal.OffsetOf<BoxCollider3D>(nameof(BoxCollider3D.HalfExtents)), 12, "BoxCollider3D.HalfExtents");
        Check(Unsafe.SizeOf<SphereCollider3D>(), 36, "SphereCollider3D.Size");
        Check((int)Marshal.OffsetOf<SphereCollider3D>(nameof(SphereCollider3D.Radius)), 12, "SphereCollider3D.Radius");
        Check(Unsafe.SizeOf<CapsuleCollider3D>(), 40, "CapsuleCollider3D.Size");
        Check((int)Marshal.OffsetOf<CapsuleCollider3D>(nameof(CapsuleCollider3D.Radius)), 12, "CapsuleCollider3D.Radius");
        Check(Unsafe.SizeOf<MeshCollider3D>(), 56, "MeshCollider3D.Size");
        Check((int)Marshal.OffsetOf<MeshCollider3D>(nameof(MeshCollider3D.LocalCenter)), 16, "MeshCollider3D.LocalCenter");
        Check((int)Marshal.OffsetOf<MeshCollider3D>(nameof(MeshCollider3D.ConvexHullMaxError)), 32, "MeshCollider3D.ConvexHullMaxError");
        Check(Unsafe.SizeOf<HeightFieldCollider3D>(), 68, "HeightFieldCollider3D.Size");
        Check((int)Marshal.OffsetOf<HeightFieldCollider3D>(nameof(HeightFieldCollider3D.Scale)), 28, "HeightFieldCollider3D.Scale");
        Check((int)Marshal.OffsetOf<HeightFieldCollider3D>(nameof(HeightFieldCollider3D.Enabled)), 64, "HeightFieldCollider3D.Enabled");

        // C ABI v1.39 additive character structs & CharacterController3D (Spec 0354 R2-R3)
        Check(Unsafe.SizeOf<NativePhysicsCharacterHandle>(), 16, "NativePhysicsCharacterHandle.Size");
        Check(Unsafe.SizeOf<NativePhysicsCharacterCreateDesc>(), 120, "NativePhysicsCharacterCreateDesc.Size");
        Check((int)Marshal.OffsetOf<NativePhysicsCharacterCreateDesc>(nameof(NativePhysicsCharacterCreateDesc.Entity)), 16, "CharCreate.Entity");
        Check((int)Marshal.OffsetOf<NativePhysicsCharacterCreateDesc>(nameof(NativePhysicsCharacterCreateDesc.RotX)), 48, "CharCreate.RotX");
        Check((int)Marshal.OffsetOf<NativePhysicsCharacterCreateDesc>(nameof(NativePhysicsCharacterCreateDesc.LayerBits)), 100, "CharCreate.LayerBits");
        Check(Unsafe.SizeOf<NativePhysicsCharacterControl>(), 88, "NativePhysicsCharacterControl.Size");
        Check((int)Marshal.OffsetOf<NativePhysicsCharacterControl>(nameof(NativePhysicsCharacterControl.RootMotionX)), 40, "CharCtrl.RootMotionX");
        Check((int)Marshal.OffsetOf<NativePhysicsCharacterControl>(nameof(NativePhysicsCharacterControl.FacingRotX)), 56, "CharCtrl.FacingRotX");
        Check(Unsafe.SizeOf<NativePhysicsCharacterTeleport>(), 64, "NativePhysicsCharacterTeleport.Size");
        Check(Unsafe.SizeOf<NativePhysicsCharacterState>(), 216, "NativePhysicsCharacterState.Size");
        Check((int)Marshal.OffsetOf<NativePhysicsCharacterState>(nameof(NativePhysicsCharacterState.Character)), 56, "CharState.Character");
        Check((int)Marshal.OffsetOf<NativePhysicsCharacterState>(nameof(NativePhysicsCharacterState.ActualDispX)), 152, "CharState.ActualDispX");
        Check((int)Marshal.OffsetOf<NativePhysicsCharacterState>(nameof(NativePhysicsCharacterState.GroundVelX)), 200, "CharState.GroundVelX");
        Check(Unsafe.SizeOf<CharacterController3D>(), 72, "CharacterController3D.Size");
        Check((int)Marshal.OffsetOf<CharacterController3D>(nameof(CharacterController3D.Flags)), 68, "CharacterController3D.Flags");

        // C ABI v1.40 additive joint structs & FixedJoint3D/HingeJoint3D/DistanceJoint3D (Spec 0356 R2-R3)
        Check(Unsafe.SizeOf<NativePhysicsJointHandle>(), 16, "NativePhysicsJointHandle.Size");
        Check(Unsafe.SizeOf<NativePhysicsJointCreateDesc>(), 256, "NativePhysicsJointCreateDesc.Size");
        Check((int)Marshal.OffsetOf<NativePhysicsJointCreateDesc>(nameof(NativePhysicsJointCreateDesc.BodyA)), 16, "JointCreate.BodyA");
        Check((int)Marshal.OffsetOf<NativePhysicsJointCreateDesc>(nameof(NativePhysicsJointCreateDesc.AnchorAX)), 48, "JointCreate.AnchorAX");
        Check((int)Marshal.OffsetOf<NativePhysicsJointCreateDesc>(nameof(NativePhysicsJointCreateDesc.BreakForce)), 204, "JointCreate.BreakForce");
        Check(Unsafe.SizeOf<NativePhysicsJointControl>(), 112, "NativePhysicsJointControl.Size");
        Check((int)Marshal.OffsetOf<NativePhysicsJointControl>(nameof(NativePhysicsJointControl.TargetLinVelX)), 32, "JointCtrl.TargetLinVelX");
        Check((int)Marshal.OffsetOf<NativePhysicsJointControl>(nameof(NativePhysicsJointControl.TargetOrientX)), 80, "JointCtrl.TargetOrientX");
        Check(Unsafe.SizeOf<NativePhysicsJointState>(), 128, "NativePhysicsJointState.Size");
        Check((int)Marshal.OffsetOf<NativePhysicsJointState>(nameof(NativePhysicsJointState.EntityAGeneration)), 96, "JointState.EntityAGeneration");
        Check(Unsafe.SizeOf<FixedJoint3D>(), 56, "FixedJoint3D.Size");
        Check((int)Marshal.OffsetOf<FixedJoint3D>(nameof(FixedJoint3D.Flags)), 52, "FixedJoint3D.Flags");
        Check(Unsafe.SizeOf<HingeJoint3D>(), 112, "HingeJoint3D.Size");
        Check((int)Marshal.OffsetOf<HingeJoint3D>(nameof(HingeJoint3D.Flags)), 109, "HingeJoint3D.Flags");
        Check(Unsafe.SizeOf<DistanceJoint3D>(), 68, "DistanceJoint3D.Size");
        Check((int)Marshal.OffsetOf<DistanceJoint3D>(nameof(DistanceJoint3D.Flags)), 65, "DistanceJoint3D.Flags");
        BuiltInComponents.VerifyAllLayouts();
    }

    internal static (NativePhysicsBridge? Bridge, string? Error) Create(Physics3DWorldConfig config, string? sdkRoot)
    {
        if (config is null) return (null, "Physics3DWorldConfig must not be null.");

        uint abiMinor;
        try
        {
            var abi = NativeRuntimeBridge.GetAbiVersion(sdkRoot);
            if (abi.Major != NativeMethods.ExpectedAbiMajor || abi.Minor < NativePhysicsConstants.RequiredAbiMinor)
            {
                return (null,
                    $"Physics3D requires atlantis_runtime_capi >= {NativeMethods.ExpectedAbiMajor}.{NativePhysicsConstants.RequiredAbiMinor}.0 " +
                    $"(found {abi.Major}.{abi.Minor}.{abi.Patch}).");
            }
            if (NativePhysicsMethods.atlantis_physics_is_available() == 0)
            {
                return (null,
                    "Native atlantis_runtime_capi was built without Jolt Physics (ATLANTIS_ENABLE_PHYSICS_JOLT=OFF).");
            }
            abiMinor = abi.Minor;
        }
        catch (Exception ex)
        {
            return (null, $"Failed to load atlantis_runtime_capi for Physics3D: {ex.Message}");
        }

        var nativeCfg = new NativePhysicsWorldConfig
        {
            StructSize = (uint)sizeof(NativePhysicsWorldConfig),
            GravityX = config.Gravity.X,
            GravityY = config.Gravity.Y,
            GravityZ = config.Gravity.Z,
            MaxBodies = config.MaxBodies,
            MaxBodyPairs = config.MaxBodyPairs,
            MaxContactConstraints = config.MaxContactConstraints,
            TempAllocatorBytes = config.TempAllocatorBytes,
        };

        int rc = NativePhysicsMethods.atlantis_physics_world_create(in nativeCfg, out nint handle);
        if (rc != ResultOk || handle == nint.Zero)
        {
            string detail = NativeRuntimeBridge.LastError();
            return (null, string.IsNullOrEmpty(detail) ? $"atlantis_physics_world_create failed (code {rc})." : detail);
        }

        return (new NativePhysicsBridge(handle, abiMinor), null);
    }

    internal void ApplyCommands(
        ReadOnlySpan<NativePhysicsCommand> commands,
        Span<NativePhysicsBodyHandle> outHandles)
    {
        if (_handle == nint.Zero) throw new ObjectDisposedException(nameof(NativePhysicsBridge));
        if (commands.IsEmpty) return;
        if (!outHandles.IsEmpty && outHandles.Length < commands.Length)
            throw new ArgumentException("outHandles length must be 0 or >= commands.Length.");

        long t0 = Stopwatch.GetTimestamp();
        int rc;
        uint failedIndex;
        fixed (NativePhysicsCommand* cmdPtr = commands)
        fixed (NativePhysicsBodyHandle* outPtr = outHandles)
        {
            rc = NativePhysicsMethods.atlantis_physics_apply_commands(
                _handle, cmdPtr, (uint)commands.Length, outHandles.IsEmpty ? null : outPtr, out failedIndex);
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;

        if (rc != ResultOk)
        {
            string detail = NativeRuntimeBridge.LastError();
            throw new InvalidOperationException(
                $"Physics3D apply_commands failed at index {failedIndex} (code {rc}): {detail}");
        }
    }

    internal void ApplyCommandsV2(
        ReadOnlySpan<NativePhysicsCommandV2> commands,
        Span<NativePhysicsBodyHandle> outHandles)
    {
        if (_handle == nint.Zero) throw new ObjectDisposedException(nameof(NativePhysicsBridge));
        EnsureP1Abi("apply_commands_v2");
        if (commands.IsEmpty) return;
        if (!outHandles.IsEmpty && outHandles.Length < commands.Length)
            throw new ArgumentException("outHandles length must be 0 or >= commands.Length.");

        long t0 = Stopwatch.GetTimestamp();
        int rc;
        uint failedIndex;
        fixed (NativePhysicsCommandV2* cmdPtr = commands)
        fixed (NativePhysicsBodyHandle* outPtr = outHandles)
        {
            rc = NativePhysicsMethods.atlantis_physics_apply_commands_v2(
                _handle, cmdPtr, (uint)commands.Length, outHandles.IsEmpty ? null : outPtr, out failedIndex);
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;

        if (rc != ResultOk)
        {
            string detail = NativeRuntimeBridge.LastError();
            throw new InvalidOperationException(
                $"Physics3D apply_commands_v2 failed at index {failedIndex} (code {rc}): {detail}");
        }
    }

    internal void Step(float fixedDt, ulong tickIndex)
    {
        if (_handle == nint.Zero) throw new ObjectDisposedException(nameof(NativePhysicsBridge));
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativePhysicsMethods.atlantis_physics_step(_handle, fixedDt, tickIndex);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;

        if (rc != ResultOk)
        {
            string detail = NativeRuntimeBridge.LastError();
            throw new InvalidOperationException($"Physics3D step failed at tick {tickIndex} (code {rc}): {detail}");
        }
    }

    internal int ReadChanges(ref NativePhysicsBodyState[] buffer)
    {
        if (_handle == nint.Zero) throw new ObjectDisposedException(nameof(NativePhysicsBridge));
        while (true)
        {
            long t0 = Stopwatch.GetTimestamp();
            int rc;
            uint count;
            uint required;
            fixed (NativePhysicsBodyState* ptr = buffer)
            {
                rc = NativePhysicsMethods.atlantis_physics_read_changes(
                    _handle, buffer.Length == 0 ? null : ptr, (uint)buffer.Length, out count, out required);
            }
            _boundaryTicks += Stopwatch.GetTimestamp() - t0;
            _boundaryCrossings++;

            if (rc == ResultOk) return (int)count;
            if (rc == ResultRefused && required > (uint)buffer.Length)
            {
                int nextCap = Math.Max((int)required, buffer.Length == 0 ? 64 : buffer.Length * 2);
                buffer = new NativePhysicsBodyState[nextCap];
                continue;
            }

            string detail = NativeRuntimeBridge.LastError();
            throw new InvalidOperationException($"Physics3D read_changes failed (code {rc}): {detail}");
        }
    }

    internal int ReadEvents(ref NativePhysicsEvent[] buffer)
    {
        if (_handle == nint.Zero) throw new ObjectDisposedException(nameof(NativePhysicsBridge));
        if (!SupportsP1) return 0;
        while (true)
        {
            long t0 = Stopwatch.GetTimestamp();
            int rc;
            uint count;
            uint required;
            fixed (NativePhysicsEvent* ptr = buffer)
            {
                rc = NativePhysicsMethods.atlantis_physics_read_events(
                    _handle, buffer.Length == 0 ? null : ptr, (uint)buffer.Length, out count, out required);
            }
            _boundaryTicks += Stopwatch.GetTimestamp() - t0;
            _boundaryCrossings++;

            if (rc == ResultOk) return (int)count;
            if (rc == ResultRefused && required > (uint)buffer.Length)
            {
                int nextCap = Math.Max((int)required, buffer.Length == 0 ? 64 : buffer.Length * 2);
                buffer = new NativePhysicsEvent[nextCap];
                continue;
            }

            string detail = NativeRuntimeBridge.LastError();
            throw new InvalidOperationException($"Physics3D read_events failed (code {rc}): {detail}");
        }
    }

    internal int QueryBatch(
        ReadOnlySpan<NativePhysicsQuery> queries,
        Span<NativePhysicsQueryHit> outHits,
        Span<NativePhysicsQueryRange> outRanges,
        out int requiredHits)
    {
        if (_handle == nint.Zero) throw new ObjectDisposedException(nameof(NativePhysicsBridge));
        EnsureP1Abi("query_batch");
        requiredHits = 0;
        if (queries.IsEmpty) return 0;
        if (!outRanges.IsEmpty && outRanges.Length < queries.Length)
            throw new ArgumentException("outRanges length must be 0 or >= queries.Length.");

        long t0 = Stopwatch.GetTimestamp();
        int rc;
        uint hitCount;
        uint req;
        fixed (NativePhysicsQuery* qPtr = queries)
        fixed (NativePhysicsQueryHit* hPtr = outHits)
        fixed (NativePhysicsQueryRange* rPtr = outRanges)
        {
            rc = NativePhysicsMethods.atlantis_physics_query_batch(
                _handle,
                qPtr,
                (uint)queries.Length,
                outHits.IsEmpty ? null : hPtr,
                (uint)outHits.Length,
                outRanges.IsEmpty ? null : rPtr,
                out hitCount,
                out req);
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        requiredHits = (int)req;

        if (rc == ResultOk) return (int)hitCount;
        if (rc == ResultRefused && req > (uint)outHits.Length) return -1;

        string detail = NativeRuntimeBridge.LastError();
        throw new InvalidOperationException($"Physics3D query_batch failed (code {rc}): {detail}");
    }

    internal NativePhysicsWorldStats GetStats()
    {
        if (_handle == nint.Zero) throw new ObjectDisposedException(nameof(NativePhysicsBridge));
        var s = new NativePhysicsWorldStats { StructSize = (uint)sizeof(NativePhysicsWorldStats) };
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativePhysicsMethods.atlantis_physics_world_get_stats(_handle, ref s);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;

        if (rc != ResultOk)
        {
            string detail = NativeRuntimeBridge.LastError();
            throw new InvalidOperationException($"Physics3D get_stats failed (code {rc}): {detail}");
        }
        return s;
    }

    internal void ApplyCommandsV3(
        ReadOnlySpan<NativePhysicsCommandV3> commands,
        Span<NativePhysicsBodyHandle> outHandles)
    {
        if (_handle == nint.Zero) throw new ObjectDisposedException(nameof(NativePhysicsBridge));
        EnsureP2Abi("apply_commands_v3");
        if (commands.IsEmpty) return;
        if (!outHandles.IsEmpty && outHandles.Length < commands.Length)
            throw new ArgumentException("outHandles length must be 0 or >= commands.Length.");

        long t0 = Stopwatch.GetTimestamp();
        int rc;
        uint failedIndex;
        fixed (NativePhysicsCommandV3* cmdPtr = commands)
        fixed (NativePhysicsBodyHandle* outPtr = outHandles)
        {
            rc = NativePhysicsMethods.atlantis_physics_apply_commands_v3(
                _handle, cmdPtr, (uint)commands.Length, outHandles.IsEmpty ? null : outPtr, out failedIndex);
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;

        if (rc != ResultOk)
        {
            string detail = NativeRuntimeBridge.LastError();
            throw new InvalidOperationException(
                $"Physics3D apply_commands_v3 failed at index {failedIndex} (code {rc}): {detail}");
        }
    }

    internal bool TryCreateShapeFromBlob(
        ReadOnlySpan<byte> blob,
        out NativePhysicsShapeHandle outHandle,
        out string? error)
    {
        if (_handle == nint.Zero) throw new ObjectDisposedException(nameof(NativePhysicsBridge));
        if (!SupportsP2)
        {
            outHandle = default;
            error = $"Physics3D complex shapes require atlantis_runtime_capi >= 1.{NativePhysicsConstants.RequiredP2AbiMinor}.0.";
            return false;
        }
        if (blob.IsEmpty)
        {
            outHandle = default;
            error = "Cooked shape blob is empty.";
            return false;
        }

        long t0 = Stopwatch.GetTimestamp();
        int rc;
        fixed (byte* ptr = blob)
        {
            rc = NativePhysicsMethods.atlantis_physics_shape_create_from_blob(_handle, ptr, (uint)blob.Length, out outHandle);
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;

        if (rc == ResultOk)
        {
            error = null;
            return true;
        }
        outHandle = default;
        string detail = NativeRuntimeBridge.LastError();
        error = string.IsNullOrEmpty(detail) ? $"atlantis_physics_shape_create_from_blob failed (code {rc})." : detail;
        return false;
    }

    internal void DestroyShape(NativePhysicsShapeHandle shape)
    {
        if (_handle == nint.Zero || !SupportsP2) return;
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativePhysicsMethods.atlantis_physics_shape_destroy(_handle, shape);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != ResultOk)
        {
            string detail = NativeRuntimeBridge.LastError();
            throw new InvalidOperationException($"Physics3D shape_destroy failed (code {rc}): {detail}");
        }
    }

    internal static bool TryCookCompoundShape(
        ReadOnlySpan<Physics3DSubShapeDesc> children,
        out byte[] blob,
        out string? error)
    {
        blob = Array.Empty<byte>();
        if (children.IsEmpty)
        {
            error = "Compound shape requires at least one sub-shape.";
            return false;
        }

        int n = children.Length;
        var nativeSubs = new NativePhysicsSubShapeDesc[n];
        var pinnedHandles = new GCHandle[n];
        int pinnedCount = 0;
        try
        {
            uint subSize = (uint)sizeof(NativePhysicsSubShapeDesc);
            for (int i = 0; i < n; ++i)
            {
                ref readonly Physics3DSubShapeDesc c = ref children[i];
                byte* blobPtr = null;
                uint blobLen = 0u;
                if (c.CookedBlob is { Length: > 0 } raw)
                {
                    GCHandle h = GCHandle.Alloc(raw, GCHandleType.Pinned);
                    pinnedHandles[pinnedCount++] = h;
                    blobPtr = (byte*)h.AddrOfPinnedObject();
                    blobLen = (uint)raw.Length;
                }
                var rot = c.LocalRotation == default ? System.Numerics.Quaternion.Identity : c.LocalRotation;
                var scl = c.LocalScale == default ? System.Numerics.Vector3.One : c.LocalScale;
                nativeSubs[i] = new NativePhysicsSubShapeDesc
                {
                    StructSize = subSize,
                    ShapeKind = (uint)c.ShapeKind,
                    SubColliderId = c.SubColliderId,
                    CookedBlobSize = blobLen,
                    CookedBlob = blobPtr,
                    LocalPosX = c.LocalPosition.X,
                    LocalPosY = c.LocalPosition.Y,
                    LocalPosZ = c.LocalPosition.Z,
                    LocalRotX = rot.X,
                    LocalRotY = rot.Y,
                    LocalRotZ = rot.Z,
                    LocalRotW = rot.W,
                    LocalScaleX = scl.X,
                    LocalScaleY = scl.Y,
                    LocalScaleZ = scl.Z,
                    ShapeParam0 = c.ShapeParams.X,
                    ShapeParam1 = c.ShapeParams.Y,
                    ShapeParam2 = c.ShapeParams.Z,
                    Reserved = 0u,
                };
            }

            fixed (NativePhysicsSubShapeDesc* subPtr = nativeSubs)
            {
                var desc = new NativePhysicsShapeCookDesc
                {
                    StructSize = (uint)sizeof(NativePhysicsShapeCookDesc),
                    ShapeKind = NativePhysicsConstants.ShapeCompound,
                    CompoundChildCount = (uint)n,
                    CompoundChildren = subPtr,
                };
                int rc = NativePhysicsMethods.atlantis_physics_cook_shape(in desc, null, 0u, out uint sz, out uint req);
                if (rc != ResultRefused && rc != ResultOk)
                {
                    error = NativeRuntimeBridge.LastError();
                    if (string.IsNullOrEmpty(error)) error = $"atlantis_physics_cook_shape(Compound) failed (code {rc}).";
                    return false;
                }
                if (req == 0u)
                {
                    error = "atlantis_physics_cook_shape(Compound) returned empty size.";
                    return false;
                }
                byte[] outBuf = new byte[req];
                fixed (byte* outPtr = outBuf)
                {
                    rc = NativePhysicsMethods.atlantis_physics_cook_shape(in desc, outPtr, req, out sz, out req);
                }
                if (rc != ResultOk || sz == 0u)
                {
                    error = NativeRuntimeBridge.LastError();
                    if (string.IsNullOrEmpty(error)) error = $"atlantis_physics_cook_shape(Compound) write failed (code {rc}).";
                    return false;
                }
                if (sz != (uint)outBuf.Length) Array.Resize(ref outBuf, (int)sz);
                blob = outBuf;
                error = null;
                return true;
            }
        }
        finally
        {
            for (int i = 0; i < pinnedCount; ++i)
            {
                if (pinnedHandles[i].IsAllocated) pinnedHandles[i].Free();
            }
        }
    }

    internal int ExtractDebugLines(uint flags, uint maxSegments, Span<NativeDebugLine> outLines, out int requiredLines)
    {
        if (_handle == nint.Zero) throw new ObjectDisposedException(nameof(NativePhysicsBridge));
        requiredLines = 0;
        if (!SupportsP2) return 0;

        var opts = new NativePhysicsDebugDrawOptions
        {
            StructSize = (uint)sizeof(NativePhysicsDebugDrawOptions),
            Flags = flags,
            MaxSegments = maxSegments,
            Reserved = 0u,
        };
        long t0 = Stopwatch.GetTimestamp();
        int rc;
        uint count;
        uint req;
        fixed (NativeDebugLine* ptr = outLines)
        {
            rc = NativePhysicsMethods.atlantis_physics_extract_debug_lines(
                _handle, in opts, outLines.IsEmpty ? null : ptr, (uint)outLines.Length, out count, out req);
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        requiredLines = (int)req;
        if (rc == ResultOk) return (int)count;
        if (rc == ResultRefused && req > (uint)outLines.Length) return -1;

        string detail = NativeRuntimeBridge.LastError();
        throw new InvalidOperationException($"Physics3D extract_debug_lines failed (code {rc}): {detail}");
    }

    internal NativePhysicsCharacterHandle CreateCharacter(in NativePhysicsCharacterCreateDesc desc)
    {
        if (_handle == nint.Zero) throw new ObjectDisposedException(nameof(NativePhysicsBridge));
        EnsureP3Abi("character_create");
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativePhysicsMethods.atlantis_physics_character_create(_handle, in desc, out NativePhysicsCharacterHandle outChar);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != ResultOk)
        {
            string detail = NativeRuntimeBridge.LastError();
            throw new InvalidOperationException($"Physics3D character_create failed (code {rc}): {detail}");
        }
        return outChar;
    }

    internal void DestroyCharacter(NativePhysicsCharacterHandle character)
    {
        if (_handle == nint.Zero || !SupportsP3) return;
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativePhysicsMethods.atlantis_physics_character_destroy(_handle, character);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != ResultOk)
        {
            string detail = NativeRuntimeBridge.LastError();
            throw new InvalidOperationException($"Physics3D character_destroy failed (code {rc}): {detail}");
        }
    }

    internal void SetCharacterControls(ReadOnlySpan<NativePhysicsCharacterControl> controls)
    {
        if (_handle == nint.Zero) throw new ObjectDisposedException(nameof(NativePhysicsBridge));
        if (controls.IsEmpty) return;
        EnsureP3Abi("character_set_controls");
        long t0 = Stopwatch.GetTimestamp();
        int rc;
        uint failedIndex;
        fixed (NativePhysicsCharacterControl* ptr = controls)
        {
            rc = NativePhysicsMethods.atlantis_physics_character_set_controls(_handle, ptr, (uint)controls.Length, out failedIndex);
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != ResultOk)
        {
            string detail = NativeRuntimeBridge.LastError();
            throw new InvalidOperationException($"Physics3D character_set_controls failed at index {failedIndex} (code {rc}): {detail}");
        }
    }

    internal void TeleportCharacter(in NativePhysicsCharacterTeleport teleport)
    {
        if (_handle == nint.Zero) throw new ObjectDisposedException(nameof(NativePhysicsBridge));
        EnsureP3Abi("character_teleport");
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativePhysicsMethods.atlantis_physics_character_teleport(_handle, in teleport);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != ResultOk)
        {
            string detail = NativeRuntimeBridge.LastError();
            throw new InvalidOperationException($"Physics3D character_teleport failed (code {rc}): {detail}");
        }
    }

    internal int ReadCharacterStates(ref NativePhysicsCharacterState[] buffer)
    {
        if (_handle == nint.Zero) throw new ObjectDisposedException(nameof(NativePhysicsBridge));
        if (!SupportsP3) return 0;
        while (true)
        {
            long t0 = Stopwatch.GetTimestamp();
            int rc;
            uint count;
            uint required;
            fixed (NativePhysicsCharacterState* ptr = buffer)
            {
                rc = NativePhysicsMethods.atlantis_physics_character_read_states(
                    _handle, buffer.Length == 0 ? null : ptr, (uint)buffer.Length, out count, out required);
            }
            _boundaryTicks += Stopwatch.GetTimestamp() - t0;
            _boundaryCrossings++;

            if (rc == ResultOk) return (int)count;
            if (rc == ResultRefused && required > (uint)buffer.Length)
            {
                int nextCap = Math.Max((int)required, buffer.Length == 0 ? 16 : buffer.Length * 2);
                buffer = new NativePhysicsCharacterState[nextCap];
                continue;
            }

            string detail = NativeRuntimeBridge.LastError();
            throw new InvalidOperationException($"Physics3D character_read_states failed (code {rc}): {detail}");
        }
    }

    private void EnsureP1Abi(string feature)
    {
        if (!SupportsP1)
        {
            throw new NotSupportedException(
                $"Physics3D P1 feature '{feature}' requires atlantis_runtime_capi >= {NativeMethods.ExpectedAbiMajor}.{NativePhysicsConstants.RequiredP1AbiMinor}.0 " +
                $"(loaded 1.{_abiMinor}.x).");
        }
    }

    private void EnsureP2Abi(string feature)
    {
        if (!SupportsP2)
        {
            throw new NotSupportedException(
                $"Physics3D P2 feature '{feature}' requires atlantis_runtime_capi >= {NativeMethods.ExpectedAbiMajor}.{NativePhysicsConstants.RequiredP2AbiMinor}.0 " +
                $"(loaded 1.{_abiMinor}.x).");
        }
    }

    private void EnsureP3Abi(string feature)
    {
        if (!SupportsP3)
        {
            throw new NotSupportedException(
                $"Physics3D P3 feature '{feature}' requires atlantis_runtime_capi >= {NativeMethods.ExpectedAbiMajor}.{NativePhysicsConstants.RequiredP3AbiMinor}.0 " +
                $"(loaded 1.{_abiMinor}.x).");
        }
    }

    internal NativePhysicsJointHandle CreateJoint(in NativePhysicsJointCreateDesc desc)
    {
        if (_handle == nint.Zero) throw new ObjectDisposedException(nameof(NativePhysicsBridge));
        EnsureP4AAbi("joint_create");
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativePhysicsMethods.atlantis_physics_joint_create(_handle, in desc, out NativePhysicsJointHandle outJoint);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != ResultOk)
        {
            string detail = NativeRuntimeBridge.LastError();
            throw new InvalidOperationException($"Physics3D joint_create failed (code {rc}): {detail}");
        }
        return outJoint;
    }

    internal static NativePhysicsJointCreateDesc PackJointCreateDesc(
        in Joint3DCreateDesc desc,
        NativePhysicsBodyHandle bodyA,
        NativePhysicsBodyHandle bodyB)
    {
        var d = new NativePhysicsJointCreateDesc
        {
            StructSize = 256u,
            Kind = (uint)desc.Kind,
            Space = (uint)desc.Space,
            Flags = (uint)desc.Flags,
            BodyA = bodyA,
            BodyB = bodyB,
            AnchorAX = desc.AnchorA.X,
            AnchorAY = desc.AnchorA.Y,
            AnchorAZ = desc.AnchorA.Z,
            TagId = desc.TagId,
            AnchorBX = desc.AnchorB.X,
            AnchorBY = desc.AnchorB.Y,
            AnchorBZ = desc.AnchorB.Z,
            SpringMode = (uint)desc.SpringMode,
            AxisAX = desc.AxisA.X,
            AxisAY = desc.AxisA.Y,
            AxisAZ = desc.AxisA.Z,
            MotorFrequency = desc.MotorFrequency,
            NormalAX = desc.NormalA.X,
            NormalAY = desc.NormalA.Y,
            NormalAZ = desc.NormalA.Z,
            MotorDamping = desc.MotorDamping,
            AxisBX = desc.AxisB.X,
            AxisBY = desc.AxisB.Y,
            AxisBZ = desc.AxisB.Z,
            MotorMaxForce = desc.MotorMaxForce,
            NormalBX = desc.NormalB.X,
            NormalBY = desc.NormalB.Y,
            NormalBZ = desc.NormalB.Z,
            MotorMaxTorque = desc.MotorMaxTorque,
            BreakForce = desc.BreakForce,
            BreakTorque = desc.BreakTorque,
            VelocityStepsOverride = desc.VelocityStepsOverride,
            PositionStepsOverride = desc.PositionStepsOverride,
        };
        if (desc.Kind == Physics3DJointKind.Hinge)
        {
            d.LimitsMin[0] = desc.LimitsMinRotation.X;
            d.LimitsMax[0] = desc.LimitsMaxRotation.X;
            d.MaxFriction[0] = desc.MaxFrictionRotation.X;
        }
        else if (desc.Kind == Physics3DJointKind.Distance)
        {
            d.LimitsMin[0] = desc.LimitsMinTranslation.X;
            d.LimitsMax[0] = desc.LimitsMaxTranslation.X;
        }
        else
        {
            d.LimitsMin[0] = desc.LimitsMinTranslation.X;
            d.LimitsMin[1] = desc.LimitsMinTranslation.Y;
            d.LimitsMin[2] = desc.LimitsMinTranslation.Z;
            d.LimitsMin[3] = desc.LimitsMinRotation.X;
            d.LimitsMin[4] = desc.LimitsMinRotation.Y;
            d.LimitsMin[5] = desc.LimitsMinRotation.Z;
            d.LimitsMax[0] = desc.LimitsMaxTranslation.X;
            d.LimitsMax[1] = desc.LimitsMaxTranslation.Y;
            d.LimitsMax[2] = desc.LimitsMaxTranslation.Z;
            d.LimitsMax[3] = desc.LimitsMaxRotation.X;
            d.LimitsMax[4] = desc.LimitsMaxRotation.Y;
            d.LimitsMax[5] = desc.LimitsMaxRotation.Z;
            d.MaxFriction[0] = desc.MaxFrictionTranslation.X;
            d.MaxFriction[1] = desc.MaxFrictionTranslation.Y;
            d.MaxFriction[2] = desc.MaxFrictionTranslation.Z;
            d.MaxFriction[3] = desc.MaxFrictionRotation.X;
            d.MaxFriction[4] = desc.MaxFrictionRotation.Y;
            d.MaxFriction[5] = desc.MaxFrictionRotation.Z;
        }
        d.SpringFrequency[0] = desc.SpringFrequency.X;
        d.SpringFrequency[1] = desc.SpringFrequency.Y;
        d.SpringFrequency[2] = desc.SpringFrequency.Z;
        d.SpringDamping[0] = desc.SpringDamping.X;
        d.SpringDamping[1] = desc.SpringDamping.Y;
        d.SpringDamping[2] = desc.SpringDamping.Z;
        return d;
    }

    internal static NativePhysicsJointControl PackJointControl(
        NativePhysicsJointHandle joint,
        in Joint3DControl ctrl)
    {
        var orient = ctrl.TargetOrientation == default ? System.Numerics.Quaternion.Identity : ctrl.TargetOrientation;
        var c = new NativePhysicsJointControl
        {
            StructSize = 112u,
            Flags = (uint)ctrl.Flags,
            Joint = joint,
            SpringMode = (byte)ctrl.SpringMode,
            Reserved0 = 0,
            TargetLinVelX = ctrl.TargetLinearVelocity.X,
            TargetLinVelY = ctrl.TargetLinearVelocity.Y,
            TargetLinVelZ = ctrl.TargetLinearVelocity.Z,
            TargetAngularScalar = ctrl.TargetAngularScalar,
            TargetPosX = ctrl.TargetPosition.X,
            TargetPosY = ctrl.TargetPosition.Y,
            TargetPosZ = ctrl.TargetPosition.Z,
            MaxFrictionScalar = ctrl.MaxFrictionScalar,
            TargetAngVelX = ctrl.TargetAngularVelocity.X,
            TargetAngVelY = ctrl.TargetAngularVelocity.Y,
            TargetAngVelZ = ctrl.TargetAngularVelocity.Z,
            SpringFrequency = ctrl.SpringFrequency,
            TargetOrientX = orient.X,
            TargetOrientY = orient.Y,
            TargetOrientZ = orient.Z,
            TargetOrientW = orient.W,
            LimitMin = ctrl.LimitMin,
            LimitMax = ctrl.LimitMax,
            SpringDamping = ctrl.SpringDamping,
            MotorMaxTorqueOrForce = ctrl.MotorMaxTorqueOrForce,
        };
        c.MotorStates[0] = (byte)ctrl.MotorTX;
        c.MotorStates[1] = (byte)ctrl.MotorTY;
        c.MotorStates[2] = (byte)ctrl.MotorTZ;
        c.MotorStates[3] = (byte)ctrl.MotorRX;
        c.MotorStates[4] = (byte)ctrl.MotorRY;
        c.MotorStates[5] = (byte)ctrl.MotorRZ;
        return c;
    }

    internal void DestroyJoint(NativePhysicsJointHandle joint)
    {
        if (_handle == nint.Zero || !SupportsP4A) return;
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativePhysicsMethods.atlantis_physics_joint_destroy(_handle, joint);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != ResultOk)
        {
            string detail = NativeRuntimeBridge.LastError();
            throw new InvalidOperationException($"Physics3D joint_destroy failed (code {rc}): {detail}");
        }
    }

    internal void SetJointControls(ReadOnlySpan<NativePhysicsJointControl> controls)
    {
        if (_handle == nint.Zero) throw new ObjectDisposedException(nameof(NativePhysicsBridge));
        if (controls.IsEmpty) return;
        EnsureP4AAbi("joint_set_controls");
        long t0 = Stopwatch.GetTimestamp();
        int rc;
        uint failedIndex;
        fixed (NativePhysicsJointControl* ptr = controls)
        {
            rc = NativePhysicsMethods.atlantis_physics_joint_set_controls(_handle, ptr, (uint)controls.Length, out failedIndex);
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != ResultOk)
        {
            string detail = NativeRuntimeBridge.LastError();
            throw new InvalidOperationException($"Physics3D joint_set_controls failed at index {failedIndex} (code {rc}): {detail}");
        }
    }

    internal int ReadJointStates(ref NativePhysicsJointState[] buffer)
    {
        if (_handle == nint.Zero) throw new ObjectDisposedException(nameof(NativePhysicsBridge));
        if (!SupportsP4A) return 0;
        while (true)
        {
            long t0 = Stopwatch.GetTimestamp();
            int rc;
            uint count;
            uint required;
            fixed (NativePhysicsJointState* ptr = buffer)
            {
                rc = NativePhysicsMethods.atlantis_physics_joint_read_states(
                    _handle, buffer.Length == 0 ? null : ptr, (uint)buffer.Length, out count, out required);
            }
            _boundaryTicks += Stopwatch.GetTimestamp() - t0;
            _boundaryCrossings++;

            if (rc == ResultOk) return (int)count;
            if (rc == ResultRefused && required > (uint)buffer.Length)
            {
                int nextCap = Math.Max((int)required, buffer.Length == 0 ? 16 : buffer.Length * 2);
                buffer = new NativePhysicsJointState[nextCap];
                continue;
            }

            string detail = NativeRuntimeBridge.LastError();
            throw new InvalidOperationException($"Physics3D joint_read_states failed (code {rc}): {detail}");
        }
    }

    private void EnsureP4AAbi(string feature)
    {
        if (!SupportsP4A)
        {
            throw new NotSupportedException(
                $"Physics3D P4-A feature '{feature}' requires atlantis_runtime_capi >= {NativeMethods.ExpectedAbiMajor}.{NativePhysicsConstants.RequiredP4AAbiMinor}.0 " +
                $"(loaded 1.{_abiMinor}.x).");
        }
    }

    public void Dispose()
    {
        nint h = _handle;
        if (h == nint.Zero) return;
        _handle = nint.Zero;
        NativePhysicsMethods.atlantis_physics_world_destroy(h);
    }
}
