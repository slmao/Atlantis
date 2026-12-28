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

        // P1 pure-managed C11-blittable value components (ADR 0382 D5)
        Check(Unsafe.SizeOf<PhysicsMaterial3D>(), 20, "PhysicsMaterial3D.Size");
        Check(Unsafe.SizeOf<Rigidbody3D>(), 28, "Rigidbody3D.Size");
        Check(Unsafe.SizeOf<BoxCollider3D>(), 32, "BoxCollider3D.Size");
        Check(Unsafe.SizeOf<SphereCollider3D>(), 24, "SphereCollider3D.Size");
        Check(Unsafe.SizeOf<CapsuleCollider3D>(), 28, "CapsuleCollider3D.Size");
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

    private void EnsureP1Abi(string feature)
    {
        if (!SupportsP1)
        {
            throw new NotSupportedException(
                $"Physics3D P1 feature '{feature}' requires atlantis_runtime_capi >= {NativeMethods.ExpectedAbiMajor}.{NativePhysicsConstants.RequiredP1AbiMinor}.0 " +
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
