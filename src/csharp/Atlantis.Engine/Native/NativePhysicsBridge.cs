using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Atlantis.Engine.Native;

// Quarantined managed wrapper around opaque AtlantisPhysicsWorld* (zero Vulkan dependency; Spec 0344 R3/R4).
internal sealed unsafe class NativePhysicsBridge : IDisposable
{
    private const int ResultOk = 0;
    private const int ResultRefused = 3;

    private nint _handle;
    private long _boundaryTicks;
    private long _boundaryCrossings;

    private NativePhysicsBridge(nint handle) => _handle = handle;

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
    }

    internal static (NativePhysicsBridge? Bridge, string? Error) Create(Physics3DWorldConfig config, string? sdkRoot)
    {
        if (config is null) return (null, "Physics3DWorldConfig must not be null.");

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

        return (new NativePhysicsBridge(handle), null);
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

    public void Dispose()
    {
        nint h = _handle;
        if (h == nint.Zero) return;
        _handle = nint.Zero;
        NativePhysicsMethods.atlantis_physics_world_destroy(h);
    }
}
