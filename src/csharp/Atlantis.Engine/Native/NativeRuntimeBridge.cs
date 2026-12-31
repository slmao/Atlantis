using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Atlantis.Gameplay;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;

namespace Atlantis.Engine.Native;

// Quarantined managed wrapper around native AtlantisRuntime handle with batch scratch buffers and boundary timing (ADR 0246/0248).
internal sealed unsafe class NativeRuntimeBridge : IDisposable
{
    private nint _handle;
    private static readonly object s_activeHandleLock = new();
    private static nint s_activeHandle;
    private NativeGuid[] _guidScratch = Array.Empty<NativeGuid>();
    private NativeTransform[] _transformScratch = Array.Empty<NativeTransform>();
    private byte[] _flagScratch = Array.Empty<byte>();
    private NativeLifecycleCommand[] _lifecycleScratch = Array.Empty<NativeLifecycleCommand>();
    private byte[] _lifecycleAppliedScratch = Array.Empty<byte>();
    private NativeUiVertex[] _uiVertScratch = Array.Empty<NativeUiVertex>();
    private uint[] _uiIdxScratch = Array.Empty<uint>();
    private NativeUiBatchCommand[] _uiBatchScratch = Array.Empty<NativeUiBatchCommand>();
    private NativeHudCommand[] _hudScratch = Array.Empty<NativeHudCommand>();
    private NativeAnimationPlayBatchItem[] _animPlayBatchScratch = Array.Empty<NativeAnimationPlayBatchItem>();
    private NativeAnimationPoseCommand[] _animPoseBatchScratch = Array.Empty<NativeAnimationPoseCommand>();
    private NativeAnimationLayeredPoseCommand[] _animLayeredPoseScratch = Array.Empty<NativeAnimationLayeredPoseCommand>();
    private NativeDebugLine[] _debugLineScratch = Array.Empty<NativeDebugLine>();
    private NativeEntityBindingStateV1[] _bindingStateScratch = Array.Empty<NativeEntityBindingStateV1>();
    private readonly uint _abiMinor;
    private long _boundaryTicks;
    private long _boundaryCrossings;

    private NativeRuntimeBridge(nint handle)
    {
        _handle = handle;
        NativeMethods.atlantis_rt_abi_version(out _, out _abiMinor, out _);
        lock (s_activeHandleLock) s_activeHandle = handle;
    }

    internal bool SupportsAnimationPoseSubmission => _abiMinor >= 14u;
    internal bool SupportsAnimationLayeredPoses => _abiMinor >= 16u;
    internal bool SupportsDynamicLightsAndWind => _abiMinor >= 20u;
    internal bool SupportsAnimationClipIdentity => _abiMinor >= 21u;
    internal bool SupportsAnimationStats => _abiMinor >= 23u;
    internal bool SupportsWaterReflectionsAndContactShadows => _abiMinor >= 25u;
    internal bool SupportsHeadlessRenderOptions => _abiMinor >= 26u;
    internal bool SupportsWaterV3 => _abiMinor >= 27u;
    internal bool SupportsGiQualityTiers => _abiMinor >= 28u;
    internal bool SupportsTerrainBaseBlend => _abiMinor >= 29u;
    internal bool SupportsEntityEmissiveOverride => _abiMinor >= 30u;
    internal bool SupportsFoliageScatter => _abiMinor >= 31u;
    internal bool SupportsAreaLights => _abiMinor >= 32u;
    internal bool SupportsColorGrading => _abiMinor >= 33u;
    internal bool SupportsVolumetricFog => _abiMinor >= 36u;
    internal bool SupportsPhysicsP2 => _abiMinor >= NativePhysicsConstants.RequiredP2AbiMinor;
    internal bool SupportsPbrDecals => _abiMinor >= 38u;
    internal bool SupportsSkyAtmosphere => _abiMinor >= 40u;
    internal bool SupportsGiDebugViews => _abiMinor >= 41u;
    internal bool SupportsSurfaceRealism => _abiMinor >= 44u;
    internal bool SupportsEntityBindingStatesBatch => _abiMinor >= 46u;

    internal static nint ActiveHandle
    {
        get { lock (s_activeHandleLock) return s_activeHandle; }
    }

    internal long BoundaryTicks => _boundaryTicks;
    internal long BoundaryCrossings => _boundaryCrossings;

    internal void ResetTimingCounters()
    {
        _boundaryTicks = 0;
        _boundaryCrossings = 0;
    }

    internal static (uint Major, uint Minor, uint Patch) GetAbiVersion(string? sdkRoot)
    {
        NativeMethods.ConfigureSdkRoot(sdkRoot);
        NativeMethods.atlantis_rt_abi_version(out uint major, out uint minor, out uint patch);
        return (major, minor, patch);
    }

    internal static void Log(NativeLogLevel level, string message)
    {
        try
        {
            NativeMethods.atlantis_rt_log((int)level, message);
        }
        catch
        {
            // Never let logging failures mask primary diagnostics or block teardown.
        }
    }

    internal static string LastError()
    {
        nint ptr = NativeMethods.atlantis_rt_last_error();
        return ptr == nint.Zero ? string.Empty : (Marshal.PtrToStringUTF8(ptr) ?? string.Empty);
    }

    internal static (NativeRuntimeBridge? Bridge, string? Error) Create(GameHostOptions options)
    {
        NativeMethods.ConfigureSdkRoot(options.SdkRoot);
        var allocated = new List<nint>(7);
        nint AllocUtf8(string? text)
        {
            if (string.IsNullOrEmpty(text)) return nint.Zero;
            nint ptr = Marshal.StringToCoTaskMemUTF8(text);
            allocated.Add(ptr);
            return ptr;
        }

        try
        {
            var cfg = new NativeRuntimeConfig
            {
                StructSize = (uint)sizeof(NativeRuntimeConfig),
                ApplicationName = AllocUtf8(options.ApplicationName),
                CatalogPath = AllocUtf8(options.CatalogPath),
                SceneGuid = NativeGuid.FromAsset(options.SceneGuid),
                SdkRoot = AllocUtf8(options.SdkRoot),
                ShaderManifestPath = AllocUtf8(options.ShaderManifestPath),
                DefaultEnvironmentPath = AllocUtf8(options.DefaultEnvironmentPath),
                DefaultEnvironmentMetaPath = AllocUtf8(options.DefaultEnvironmentMetaPath),
                ParentWindowHandle = options.ParentWindowHandle,
                RemotePort = options.RemotePort ?? 0,
                EnableRemote = options.RemotePort.HasValue ? (byte)1 : (byte)0,
                EnableValidationLayers = options.EnableValidationLayers ? (byte)1 : (byte)0,
                SessionFilePath = AllocUtf8(options.SessionFilePath),
            };

            int rc;
            nint handle;
            bool requestsHeadlessOpts = options.Headless || options.HeadlessWidth != 0u || options.HeadlessHeight != 0u;
            bool requestsGiQuality = options.GiQualityTier != GiQualityTier.Default;
            bool useExtendedCreate = options.RenderPath != RenderPath.Default ||
                                     options.DiffuseGiMode != DiffuseGiMode.Legacy ||
                                     options.SpecularGiMode != SpecularGiMode.Off ||
                                     requestsHeadlessOpts ||
                                     requestsGiQuality;
            if (!useExtendedCreate)
            {
                rc = NativeMethods.atlantis_rt_create(in cfg, out handle);
                if (rc != (int)NativeResult.Ok || handle == nint.Zero)
                    return (null, $"atlantis_rt_create failed ({(NativeResult)rc}): {LastError()}");
            }
            else
            {
                NativeMethods.atlantis_rt_abi_version(out uint abiMajor, out uint abiMinor, out _);
                uint requiredMinor = requestsGiQuality
                    ? 28u
                    : (requestsHeadlessOpts
                        ? 26u
                        : (options.SpecularGiMode != SpecularGiMode.Off
                            ? 24u
                            : (options.DiffuseGiMode == DiffuseGiMode.ProbeSurfel ? 22u : 18u)));
                if (abiMajor != NativeMethods.ExpectedAbiMajor || abiMinor < requiredMinor)
                {
                    return (null,
                        $"RenderPath.{options.RenderPath} / DiffuseGiMode.{options.DiffuseGiMode} / SpecularGiMode.{options.SpecularGiMode} / GiQualityTier.{options.GiQualityTier} / Headless={options.Headless} requires atlantis_runtime_capi >= 1.{requiredMinor} (found {abiMajor}.{abiMinor}).");
                }
                var renderOpts = new NativeRenderOptions
                {
                    StructSize = abiMinor >= 28u ? (uint)sizeof(NativeRenderOptions) : (abiMinor >= 26u ? 28u : 16u),
                    RenderPath = (uint)options.RenderPath,
                    DiffuseGiMode = (uint)options.DiffuseGiMode,
                    SpecularGiMode = (uint)options.SpecularGiMode,
                    Flags = options.Headless ? NativeRenderOptionFlags.Headless : 0u,
                    HeadlessWidth = options.HeadlessWidth,
                    HeadlessHeight = options.HeadlessHeight,
                    GiQualityTier = (uint)options.GiQualityTier,
                };
                rc = NativeMethods.atlantis_rt_create_ex(in cfg, in renderOpts, out handle);
                if (rc != (int)NativeResult.Ok || handle == nint.Zero)
                    return (null, $"atlantis_rt_create_ex failed ({(NativeResult)rc}): {LastError()}");
            }
            return (new NativeRuntimeBridge(handle), null);
        }
        finally
        {
            foreach (nint ptr in allocated) Marshal.FreeCoTaskMem(ptr);
        }
    }

    internal bool ShouldContinue => _handle != nint.Zero && NativeMethods.atlantis_rt_should_continue(_handle) != 0;

    internal void ApplyWorldCommands()
    {
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_apply_world_commands(_handle);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"World command application failed ({(NativeResult)rc}): {LastError()}");
    }

    internal long RunFrameTimed()
    {
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_run_frame(_handle);
        long elapsed = Stopwatch.GetTimestamp() - t0;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"Frame execution failed ({(NativeResult)rc}): {LastError()}");
        return elapsed;
    }

    internal void RequestClose()
    {
        if (_handle != nint.Zero) _ = NativeMethods.atlantis_rt_request_close(_handle);
    }

    internal bool EntityExists(EntityGuid entity)
    {
        var guid = NativeGuid.FromEntity(entity);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_find_entity(_handle, in guid, out byte found);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"Entity lookup failed ({(NativeResult)rc}): {LastError()}");
        return found != 0;
    }

    internal TransformData GetTransform(EntityGuid entity)
    {
        var guid = NativeGuid.FromEntity(entity);
        var tr = new NativeTransform { StructSize = (uint)sizeof(NativeTransform) };
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_get_entity_transform(_handle, in guid, ref tr);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new KeyNotFoundException($"GetTransform({entity}) failed ({(NativeResult)rc}): {LastError()}");
        return ToManaged(in tr);
    }

    internal void SetTransform(EntityGuid entity, TransformData transform)
    {
        var guid = NativeGuid.FromEntity(entity);
        NativeTransform tr = ToNative(in transform);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_set_entity_transform(_handle, in guid, in tr);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetTransform({entity}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void GetTransforms(ReadOnlySpan<EntityGuid> entities, Span<TransformData> destination)
    {
        if (entities.Length != destination.Length)
            throw new ArgumentException("entities and destination spans must have equal length.");
        int count = entities.Length;
        if (count == 0) return;

        EnsureScratchCapacity(count);
        uint trSize = (uint)sizeof(NativeTransform);
        for (int i = 0; i < count; ++i)
        {
            _guidScratch[i] = NativeGuid.FromEntity(entities[i]);
            _transformScratch[i].StructSize = trSize;
        }

        int rc;
        long t0 = Stopwatch.GetTimestamp();
        fixed (NativeGuid* gPtr = _guidScratch)
        fixed (NativeTransform* tPtr = _transformScratch)
        {
            rc = NativeMethods.atlantis_rt_get_entity_transforms(_handle, gPtr, tPtr, (uint)count);
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;

        if (rc != (int)NativeResult.Ok)
            throw new KeyNotFoundException($"GetTransforms(count={count}) failed ({(NativeResult)rc}): {LastError()}");
        for (int i = 0; i < count; ++i) destination[i] = ToManaged(in _transformScratch[i]);
    }

    internal void SetTransforms(ReadOnlySpan<EntityGuid> entities, ReadOnlySpan<TransformData> transforms)
    {
        if (entities.Length != transforms.Length)
            throw new ArgumentException("entities and transforms spans must have equal length.");
        int count = entities.Length;
        if (count == 0) return;

        EnsureScratchCapacity(count);
        for (int i = 0; i < count; ++i)
        {
            _guidScratch[i] = NativeGuid.FromEntity(entities[i]);
            _transformScratch[i] = ToNative(in transforms[i]);
        }

        int rc;
        long t0 = Stopwatch.GetTimestamp();
        fixed (NativeGuid* gPtr = _guidScratch)
        fixed (NativeTransform* tPtr = _transformScratch)
        {
            rc = NativeMethods.atlantis_rt_set_entity_transforms(_handle, gPtr, tPtr, (uint)count);
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;

        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetTransforms(count={count}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal InputSnapshot PollInput(bool consumeEdges)
    {
        var snap = new NativeInputSnapshot { StructSize = (uint)sizeof(NativeInputSnapshot) };
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_poll_input(_handle, consumeEdges ? (byte)1 : (byte)0, ref snap);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"PollInput failed ({(NativeResult)rc}): {LastError()}");
        return new InputSnapshot(
            snap.KeysDown0, snap.KeysDown1,
            snap.KeysPressed0, snap.KeysPressed1,
            snap.KeysReleased0, snap.KeysReleased1,
            new Vector2(snap.PointerX, snap.PointerY),
            new Vector2(snap.PointerDx, snap.PointerDy),
            new Vector2(snap.WheelDx, snap.WheelDy),
            (PointerButton)snap.PointerButtons,
            snap.WindowFocused != 0);
    }

    internal void InjectKey(KeyCode key, bool down)
    {
        int rc = NativeMethods.atlantis_rt_inject_key(_handle, (ushort)key, down ? (byte)1 : (byte)0);
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"InjectKey failed ({(NativeResult)rc}): {LastError()}");
    }

    internal int PollTouches(bool consumeEdges, Span<TouchPoint> destination)
    {
        var snap = new NativeTouchSnapshot { StructSize = (uint)sizeof(NativeTouchSnapshot) };
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_poll_touches(_handle, consumeEdges ? (byte)1 : (byte)0, ref snap);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"PollTouches failed ({(NativeResult)rc}): {LastError()}");
        int count = (int)Math.Min(snap.Count, (uint)Math.Min(NativeTouchSnapshot.MaxTouches, destination.Length));
        if (count == 0) return 0;
        NativeTouchPoint* ptr = &snap.T0;
        for (int i = 0; i < count; ++i)
        {
            NativeTouchPoint p = ptr[i];
            destination[i] = new TouchPoint(
                p.TouchId,
                (TouchPhase)p.Phase,
                new Vector2(p.X, p.Y),
                new Vector2(p.Dx, p.Dy),
                p.Pressure);
        }
        return count;
    }

    internal NativeLifecycleFlags GetLifecycleState()
    {
        int rc = NativeMethods.atlantis_rt_get_lifecycle_state(_handle, out uint flags);
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"GetLifecycleState failed ({(NativeResult)rc}): {LastError()}");
        return (NativeLifecycleFlags)flags;
    }

    internal uint GetAnimationClipCount(EntityGuid entity)
    {
        var guid = NativeGuid.FromEntity(entity);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_get_animation_clip_count(_handle, in guid, out uint count);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new KeyNotFoundException($"GetAnimationClipCount({entity}) failed ({(NativeResult)rc}): {LastError()}");
        return count;
    }

    internal AnimationClipInfo GetAnimationClipInfo(EntityGuid entity, uint clipIndex)
    {
        var guid = NativeGuid.FromEntity(entity);
        var info = new NativeAnimationClipInfo { StructSize = (uint)sizeof(NativeAnimationClipInfo) };
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_get_animation_clip_info(_handle, in guid, clipIndex, ref info);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new KeyNotFoundException($"GetAnimationClipInfo({entity}, {clipIndex}) failed ({(NativeResult)rc}): {LastError()}");
        string clipId = string.Empty;
        string sourceGuid = string.Empty;
        if (SupportsAnimationClipIdentity)
        {
            byte* clipIdBuf = stackalloc byte[128];
            byte* sourceGuidBuf = stackalloc byte[64];
            int idRc = NativeMethods.atlantis_rt_animation_get_clip_identity(
                _handle, in guid, clipIndex, clipIdBuf, 128u, sourceGuidBuf, 64u);
            if (idRc == (int)NativeResult.Ok)
            {
                clipId = ReadNullTerminatedUtf8(clipIdBuf, 128);
                sourceGuid = ReadNullTerminatedUtf8(sourceGuidBuf, 64);
            }
        }
        return new AnimationClipInfo(info.GetName(), info.DurationSeconds, info.IsSkinned != 0, info.JointCount, clipId, sourceGuid);
    }

    private static string ReadNullTerminatedUtf8(byte* ptr, int maxLen)
    {
        int len = 0;
        while (len < maxLen && ptr[len] != 0) len++;
        return len == 0 ? string.Empty : System.Text.Encoding.UTF8.GetString(new ReadOnlySpan<byte>(ptr, len));
    }

    internal void PlayAnimation(EntityGuid entity, string clipName, bool loop, float speed, float blendDurationSeconds)
    {
        var guid = NativeGuid.FromEntity(entity);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_play_animation(_handle, in guid, clipName, loop ? (byte)1 : (byte)0, speed, blendDurationSeconds);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"PlayAnimation({entity}, '{clipName}') failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void PlayAnimationBatch(ReadOnlySpan<AnimationPlayCommand> commands)
    {
        if (commands.IsEmpty) return;
        if (_animPlayBatchScratch.Length < commands.Length)
            _animPlayBatchScratch = new NativeAnimationPlayBatchItem[commands.Length];

        for (int i = 0; i < commands.Length; ++i)
        {
            ref readonly AnimationPlayCommand cmd = ref commands[i];
            _animPlayBatchScratch[i] = new NativeAnimationPlayBatchItem
            {
                Entity = NativeGuid.FromEntity(cmd.Entity),
                ClipIndex = cmd.ClipIndex,
                StartTimeSeconds = cmd.StartTimeSeconds,
                Speed = cmd.Speed,
                BlendDurationSeconds = cmd.BlendDurationSeconds,
                Loop = cmd.Loop ? (byte)1 : (byte)0,
                RestartIfSameClip = cmd.RestartIfSameClip ? (byte)1 : (byte)0,
                Reserved0 = 0,
                Reserved1 = 0,
            };
        }

        int rc;
        fixed (NativeAnimationPlayBatchItem* ptr = _animPlayBatchScratch)
        {
            long t0 = Stopwatch.GetTimestamp();
            rc = NativeMethods.atlantis_rt_play_animation_batch(_handle, ptr, (uint)commands.Length);
            _boundaryTicks += Stopwatch.GetTimestamp() - t0;
            _boundaryCrossings++;
        }
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"PlayAnimationBatch(count={commands.Length}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void SubmitAnimationPoses(ReadOnlySpan<AnimationPoseCommand> commands)
    {
        if (commands.IsEmpty) return;
        if (!SupportsAnimationPoseSubmission)
            throw new NotSupportedException($"Native runtime C ABI 1.{_abiMinor} does not support batched animation pose submission (requires >= 1.14).");

        if (_animPoseBatchScratch.Length < commands.Length)
            _animPoseBatchScratch = new NativeAnimationPoseCommand[commands.Length];

        uint structSize = (uint)sizeof(NativeAnimationPoseCommand);
        for (int i = 0; i < commands.Length; ++i)
        {
            ref readonly AnimationPoseCommand cmd = ref commands[i];
            _animPoseBatchScratch[i] = new NativeAnimationPoseCommand
            {
                StructSize = structSize,
                Entity = NativeGuid.FromEntity(cmd.Entity),
                SampleCount = (uint)cmd.SampleCount,
                Flags = cmd.ForceDynamicPath ? 1u : 0u,
                S0 = PackSample(cmd.Sample0),
                S1 = PackSample(cmd.Sample1),
                S2 = PackSample(cmd.Sample2),
                S3 = PackSample(cmd.Sample3),
                Reserved = 0u,
            };
        }

        int rc;
        fixed (NativeAnimationPoseCommand* ptr = _animPoseBatchScratch)
        {
            long t0 = Stopwatch.GetTimestamp();
            rc = NativeMethods.atlantis_rt_submit_animation_poses(_handle, ptr, (uint)commands.Length);
            _boundaryTicks += Stopwatch.GetTimestamp() - t0;
            _boundaryCrossings++;
        }
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SubmitAnimationPoses(count={commands.Length}) failed ({(NativeResult)rc}): {LastError()}");
    }

    private static NativeAnimationPoseSample PackSample(AnimationPoseSample s) => new()
    {
        ClipIndex = s.ClipIndex,
        TimeSeconds = s.TimeSeconds,
        Weight = s.Weight,
        Flags = s.Loop ? 1u : 0u,
    };

    internal AnimationJointInfo GetAnimationJointInfo(EntityGuid entity, uint jointIndex)
    {
        if (!SupportsAnimationLayeredPoses)
            throw new NotSupportedException($"Native runtime C ABI 1.{_abiMinor} does not support joint queries (requires >= 1.16).");
        var guid = NativeGuid.FromEntity(entity);
        var info = new NativeAnimationJointInfo { StructSize = (uint)sizeof(NativeAnimationJointInfo) };
        int rc = NativeMethods.atlantis_rt_get_animation_joint_info(_handle, in guid, jointIndex, ref info);
        if (rc != (int)NativeResult.Ok)
            throw new KeyNotFoundException($"GetAnimationJointInfo({entity}, {jointIndex}) failed ({(NativeResult)rc}): {LastError()}");
        int len = 0;
        while (len < 128 && info.Name[len] != 0) len++;
        string name = System.Text.Encoding.UTF8.GetString(new ReadOnlySpan<byte>(info.Name, len));
        return new AnimationJointInfo(name, info.ParentIndex);
    }

    internal void SetAnimationBoneMask(uint maskId, ReadOnlySpan<float> jointWeights)
    {
        if (!SupportsAnimationLayeredPoses)
            throw new NotSupportedException($"Native runtime C ABI 1.{_abiMinor} does not support bone masks (requires >= 1.16).");
        int rc;
        if (jointWeights.IsEmpty)
        {
            rc = NativeMethods.atlantis_rt_set_animation_bone_mask(_handle, maskId, null, 0u);
        }
        else
        {
            fixed (float* ptr = jointWeights)
                rc = NativeMethods.atlantis_rt_set_animation_bone_mask(_handle, maskId, ptr, (uint)jointWeights.Length);
        }
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetAnimationBoneMask({maskId}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void SubmitAnimationLayeredPoses(ReadOnlySpan<AnimationLayeredPoseCommand> commands)
    {
        if (commands.IsEmpty) return;
        if (!SupportsAnimationLayeredPoses)
            throw new NotSupportedException($"Native runtime C ABI 1.{_abiMinor} does not support layered poses (requires >= 1.16).");
        if (_animLayeredPoseScratch.Length < commands.Length)
            _animLayeredPoseScratch = new NativeAnimationLayeredPoseCommand[commands.Length];

        uint structSize = (uint)sizeof(NativeAnimationLayeredPoseCommand);
        for (int i = 0; i < commands.Length; ++i)
        {
            ref readonly AnimationLayeredPoseCommand cmd = ref commands[i];
            _animLayeredPoseScratch[i] = new NativeAnimationLayeredPoseCommand
            {
                StructSize = structSize,
                Entity = NativeGuid.FromEntity(cmd.Entity),
                BaseSampleCount = (uint)cmd.BaseSampleCount,
                Flags = cmd.ForceDynamicPath ? 1u : 0u,
                Base0 = PackSample(cmd.Base0),
                Base1 = PackSample(cmd.Base1),
                Base2 = PackSample(cmd.Base2),
                Base3 = PackSample(cmd.Base3),
                OverlaySampleCount = (uint)cmd.OverlaySampleCount,
                OverlayMaskId = cmd.OverlayMaskId,
                OverlayWeight = cmd.OverlayWeight,
                OverlayMode = 0u,
                Overlay0 = PackSample(cmd.Overlay0),
                Overlay1 = PackSample(cmd.Overlay1),
                Reserved = 0u,
            };
        }

        int rc;
        fixed (NativeAnimationLayeredPoseCommand* ptr = _animLayeredPoseScratch)
        {
            long t0 = Stopwatch.GetTimestamp();
            rc = NativeMethods.atlantis_rt_submit_animation_layered_poses(_handle, ptr, (uint)commands.Length);
            _boundaryTicks += Stopwatch.GetTimestamp() - t0;
            _boundaryCrossings++;
        }
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SubmitAnimationLayeredPoses(count={commands.Length}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void SetAnimationSocket(in AnimationSocketDesc desc)
    {
        if (!SupportsAnimationLayeredPoses)
            throw new NotSupportedException($"Native runtime C ABI 1.{_abiMinor} does not support sockets (requires >= 1.16).");
        var native = new NativeAnimationSocketDesc
        {
            StructSize = (uint)sizeof(NativeAnimationSocketDesc),
            Entity = NativeGuid.FromEntity(desc.Entity),
            JointIndex = desc.JointIndex,
            LocalPosX = desc.LocalPosX, LocalPosY = desc.LocalPosY, LocalPosZ = desc.LocalPosZ,
            LocalRotX = desc.LocalRotX, LocalRotY = desc.LocalRotY, LocalRotZ = desc.LocalRotZ, LocalRotW = desc.LocalRotW,
            LocalScaleX = desc.LocalScaleX, LocalScaleY = desc.LocalScaleY, LocalScaleZ = desc.LocalScaleZ,
        };
        byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(desc.SocketName ?? string.Empty);
        int copyLen = Math.Min(nameBytes.Length, 63);
        for (int i = 0; i < copyLen; ++i) native.SocketName[i] = nameBytes[i];
        int rc = NativeMethods.atlantis_rt_set_animation_socket(_handle, in native);
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetAnimationSocket({desc.Entity}, {desc.SocketName}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void RemoveAnimationSocket(EntityGuid entity, string socketName)
    {
        if (!SupportsAnimationLayeredPoses) return;
        var guid = NativeGuid.FromEntity(entity);
        _ = NativeMethods.atlantis_rt_remove_animation_socket(_handle, in guid, socketName);
    }

    internal bool TryGetAnimationSocketPose(EntityGuid entity, string socketName, out AnimationSocketPose pose)
    {
        if (!SupportsAnimationLayeredPoses)
        {
            pose = default;
            return false;
        }
        var guid = NativeGuid.FromEntity(entity);
        var native = new NativeAnimationSocketPose { StructSize = (uint)sizeof(NativeAnimationSocketPose) };
        int rc = NativeMethods.atlantis_rt_get_animation_socket_pose(_handle, in guid, socketName, ref native);
        if (rc != (int)NativeResult.Ok || native.Valid == 0u)
        {
            pose = default;
            return false;
        }
        pose = new AnimationSocketPose(
            true,
            ToManaged(in native.Transform),
            native.WorldMatrix[0], native.WorldMatrix[1], native.WorldMatrix[2], native.WorldMatrix[3],
            native.WorldMatrix[4], native.WorldMatrix[5], native.WorldMatrix[6], native.WorldMatrix[7],
            native.WorldMatrix[8], native.WorldMatrix[9], native.WorldMatrix[10], native.WorldMatrix[11],
            native.WorldMatrix[12], native.WorldMatrix[13], native.WorldMatrix[14], native.WorldMatrix[15]);
        return true;
    }

    internal void AttachEntityToAnimationSocket(EntityGuid hostEntity, string? socketName, EntityGuid attachedEntity)
    {
        if (!SupportsAnimationLayeredPoses)
            throw new NotSupportedException($"Native runtime C ABI 1.{_abiMinor} does not support sockets (requires >= 1.16).");
        var attached = NativeGuid.FromEntity(attachedEntity);
        int rc;
        if (string.IsNullOrEmpty(socketName))
        {
            rc = NativeMethods.atlantis_rt_attach_entity_to_socket(_handle, null, null, in attached);
        }
        else
        {
            var host = NativeGuid.FromEntity(hostEntity);
            rc = NativeMethods.atlantis_rt_attach_entity_to_socket(_handle, &host, socketName, in attached);
        }
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"AttachEntityToAnimationSocket({hostEntity}, {socketName}, {attachedEntity}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void StopAnimation(EntityGuid entity)
    {
        var guid = NativeGuid.FromEntity(entity);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_stop_animation(_handle, in guid);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"StopAnimation({entity}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void StepAnimations(float deltaSeconds)
    {
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_step_animations(_handle, deltaSeconds);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"StepAnimations({deltaSeconds}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal AnimationState GetAnimationState(EntityGuid entity)
    {
        var guid = NativeGuid.FromEntity(entity);
        var state = new NativeAnimationState { StructSize = (uint)sizeof(NativeAnimationState) };
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_get_animation_state(_handle, in guid, ref state);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new KeyNotFoundException($"GetAnimationState({entity}) failed ({(NativeResult)rc}): {LastError()}");
        return new AnimationState(state.Playing != 0, state.Looping != 0, state.ClipIndex, state.TimeSeconds, state.DurationSeconds, state.Speed);
    }

    internal (uint Width, uint Height) GetViewportExtent()
    {
        int rc = NativeMethods.atlantis_rt_get_viewport_extent(_handle, out uint w, out uint h);
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"GetViewportExtent failed ({(NativeResult)rc}): {LastError()}");
        return (w, h);
    }

    internal void SetHudCommands(IReadOnlyList<HudCommand> commands)
    {
        int count = commands.Count;
        long t0 = Stopwatch.GetTimestamp();
        int rc;
        if (count == 0)
        {
            rc = NativeMethods.atlantis_rt_set_hud_commands(_handle, null, 0u);
        }
        else
        {
            if (_hudScratch.Length < count)
                _hudScratch = new NativeHudCommand[Math.Max(count, Math.Max(32, _hudScratch.Length * 2))];
            uint cmdSize = (uint)sizeof(NativeHudCommand);
            for (int i = 0; i < count; ++i)
            {
                HudCommand src = commands[i];
                var dst = new NativeHudCommand
                {
                    StructSize = cmdSize,
                    Kind = (uint)src.Kind,
                    X = src.X,
                    Y = src.Y,
                    W = src.Width,
                    H = src.Height,
                    ThicknessOrScale = src.ThicknessOrScale,
                    R = src.Color.R,
                    G = src.Color.G,
                    B = src.Color.B,
                    A = src.Color.A,
                };
                if (!string.IsNullOrEmpty(src.Text))
                {
                    Span<byte> textBuf = new(dst.TextUtf8, 127);
                    int written = System.Text.Encoding.UTF8.GetBytes(src.Text.AsSpan(), textBuf);
                    dst.TextUtf8[written] = 0;
                }
                _hudScratch[i] = dst;
            }
            fixed (NativeHudCommand* ptr = _hudScratch)
            {
                rc = NativeMethods.atlantis_rt_set_hud_commands(_handle, ptr, (uint)count);
            }
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetHudCommands(count={count}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal AudioClipId LoadAudioWav(string path)
    {
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_audio_load_wav(_handle, path, out uint id);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"LoadAudioWav('{path}') failed ({(NativeResult)rc}): {LastError()}");
        return new AudioClipId(id);
    }

    internal void UnloadAudioClip(AudioClipId clip)
    {
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_audio_unload(_handle, clip.Value);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new KeyNotFoundException($"UnloadAudioClip({clip.Value}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void PlayAudioSfx(AudioClipId clip, float volume, float pitch)
    {
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_audio_play_sfx(_handle, clip.Value, volume, pitch);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"PlayAudioSfx({clip.Value}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void PlayAudioSfx(AudioClipId clip, float volume, float pitch, float pan)
    {
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_audio_play_sfx_panned(_handle, clip.Value, volume, pitch, pan);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"PlayAudioSfx({clip.Value}, pan={pan}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void PlayAudioBgm(AudioClipId clip, bool loop, float volume)
    {
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_audio_play_bgm(_handle, clip.Value, loop ? (byte)1 : (byte)0, volume);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"PlayAudioBgm({clip.Value}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void StopAudioBgm()
    {
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_audio_stop_bgm(_handle);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"StopAudioBgm failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void SetAudioBusVolume(AudioBus bus, float volume)
    {
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_audio_set_bus_volume(_handle, (uint)bus, volume);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetAudioBusVolume({bus}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal AudioStatus GetAudioStatus()
    {
        var st = new NativeAudioStatus { StructSize = (uint)sizeof(NativeAudioStatus) };
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_audio_get_status(_handle, ref st);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"GetAudioStatus failed ({(NativeResult)rc}): {LastError()}");
        return new AudioStatus(st.HasHardwareDevice != 0, st.BgmPlaying != 0, st.ActiveSfxVoices,
            st.MasterVolume, st.SfxVolume, st.BgmVolume);
    }

    internal (AssetGuid SceneGuid, ulong Generation) GetSceneState()
    {
        var st = new NativeSceneState { StructSize = (uint)sizeof(NativeSceneState) };
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_get_scene_state(_handle, ref st);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"GetSceneState failed ({(NativeResult)rc}): {LastError()}");
        return (st.SceneGuid.ToAsset(), st.Generation);
    }

    internal bool HasScene(AssetGuid sceneGuid)
    {
        if (sceneGuid.IsNil) return false;
        var guid = NativeGuid.FromAsset(sceneGuid);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_has_scene(_handle, in guid, out byte found);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"HasScene({sceneGuid}) failed ({(NativeResult)rc}): {LastError()}");
        return found != 0;
    }

    internal void LoadScene(AssetGuid sceneGuid)
    {
        var guid = NativeGuid.FromAsset(sceneGuid);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_load_scene(_handle, in guid);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"LoadScene({sceneGuid}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal ulong GetEntityGeneration(EntityGuid entity)
    {
        if (entity.IsNil) return 0UL;
        var guid = NativeGuid.FromEntity(entity);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_get_entity_generation(_handle, in guid, out byte alive, out ulong gen);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"GetEntityGeneration({entity}) failed ({(NativeResult)rc}): {LastError()}");
        return alive != 0 ? gen : 0UL;
    }

    internal bool IsEntityActive(EntityGuid entity)
    {
        if (entity.IsNil) return false;
        var guid = NativeGuid.FromEntity(entity);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_get_entity_active(_handle, in guid, out byte active);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc == (int)NativeResult.NotFound) return false;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"IsEntityActive({entity}) failed ({(NativeResult)rc}): {LastError()}");
        return active != 0;
    }

    internal bool TrySetEntityActive(EntityGuid entity, bool active, ulong expectedGeneration)
    {
        if (entity.IsNil) return false;
        var guid = NativeGuid.FromEntity(entity);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_set_entity_active(_handle, in guid, active ? (byte)1 : (byte)0, expectedGeneration);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc == (int)NativeResult.Ok) return true;
        if (rc == (int)NativeResult.NotFound || rc == (int)NativeResult.Refused) return false;
        throw new InvalidOperationException($"SetEntityActive({entity}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal bool TrySpawnEntity(
        EntityGuid entity, in TransformData transform, AssetGuid? meshAsset, AssetGuid? materialAsset, bool active)
    {
        var desc = new NativeSpawnEntityDesc
        {
            StructSize = (uint)sizeof(NativeSpawnEntityDesc),
            EntityGuid = NativeGuid.FromEntity(entity),
            Transform = ToNative(in transform),
            HasMesh = meshAsset.HasValue ? (byte)1 : (byte)0,
            HasMaterial = materialAsset.HasValue ? (byte)1 : (byte)0,
            Active = active ? (byte)1 : (byte)0,
            Reserved = 0,
            MeshGuid = meshAsset.HasValue ? NativeGuid.FromAsset(meshAsset.Value) : default,
            MaterialGuid = materialAsset.HasValue ? NativeGuid.FromAsset(materialAsset.Value) : default,
        };
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_spawn_entity(_handle, in desc, out _);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc == (int)NativeResult.Ok) return true;
        if (rc == (int)NativeResult.NotFound || rc == (int)NativeResult.Refused)
        {
            Log(NativeLogLevel.Warn, $"[Atlantis.GameHost] Spawn({entity}) skipped ({(NativeResult)rc}): {LastError()}");
            return false;
        }
        throw new InvalidOperationException($"SpawnEntity({entity}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal bool TryDestroyEntity(EntityGuid entity, ulong expectedGeneration)
    {
        if (entity.IsNil) return false;
        var guid = NativeGuid.FromEntity(entity);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_destroy_entity(_handle, in guid, expectedGeneration);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc == (int)NativeResult.Ok) return true;
        if (rc == (int)NativeResult.NotFound || rc == (int)NativeResult.Refused) return false;
        throw new InvalidOperationException($"DestroyEntity({entity}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void GetEntityStates(ReadOnlySpan<EntityGuid> entities, Span<byte> outFlags, Span<TransformData> outTransforms)
    {
        if (entities.Length != outFlags.Length)
            throw new ArgumentException("entities and outFlags spans must have equal length.");
        bool wantTransforms = !outTransforms.IsEmpty;
        if (wantTransforms && outTransforms.Length != entities.Length)
            throw new ArgumentException("outTransforms must be empty or match entities length.");
        int count = entities.Length;
        if (count == 0) return;

        EnsureScratchCapacity(count);
        uint trSize = (uint)sizeof(NativeTransform);
        for (int i = 0; i < count; ++i)
        {
            _guidScratch[i] = NativeGuid.FromEntity(entities[i]);
            if (wantTransforms) _transformScratch[i].StructSize = trSize;
        }

        int rc;
        long t0 = Stopwatch.GetTimestamp();
        fixed (NativeGuid* gPtr = _guidScratch)
        fixed (byte* fPtr = _flagScratch)
        fixed (NativeTransform* tPtr = _transformScratch)
        {
            rc = NativeMethods.atlantis_rt_get_entity_states(
                _handle, gPtr, fPtr, wantTransforms ? tPtr : null, (uint)count);
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;

        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"GetEntityStates(count={count}) failed ({(NativeResult)rc}): {LastError()}");
        _flagScratch.AsSpan(0, count).CopyTo(outFlags);
        if (wantTransforms)
        {
            for (int i = 0; i < count; ++i) outTransforms[i] = ToManaged(in _transformScratch[i]);
        }
    }

    internal void ExecuteLifecycleBatch(ReadOnlySpan<LifecycleBatchItem> items, Span<byte> outApplied)
    {
        if (items.Length != outApplied.Length)
            throw new ArgumentException("items and outApplied spans must have equal length.");
        int count = items.Length;
        if (count == 0) return;

        EnsureLifecycleScratchCapacity(count);
        uint cmdSize = (uint)sizeof(NativeLifecycleCommand);
        for (int i = 0; i < count; ++i)
        {
            ref readonly LifecycleBatchItem item = ref items[i];
            _lifecycleScratch[i] = new NativeLifecycleCommand
            {
                StructSize = cmdSize,
                Kind = (uint)item.Kind,
                EntityGuid = NativeGuid.FromEntity(item.Entity),
                ExpectedGeneration = item.ExpectedGeneration,
                Transform = item.Kind == LifecycleBatchOpKind.Spawn ? ToNative(in item.Transform) : default,
                HasMesh = item.HasMesh ? (byte)1 : (byte)0,
                HasMaterial = item.HasMaterial ? (byte)1 : (byte)0,
                Active = item.Active ? (byte)1 : (byte)0,
                Reserved = 0,
                MeshGuid = item.HasMesh ? NativeGuid.FromAsset(item.MeshAsset) : default,
                MaterialGuid = item.HasMaterial ? NativeGuid.FromAsset(item.MaterialAsset) : default,
                TailPadding = 0u,
            };
        }

        int rc;
        long t0 = Stopwatch.GetTimestamp();
        fixed (NativeLifecycleCommand* cmdPtr = _lifecycleScratch)
        fixed (byte* appPtr = _lifecycleAppliedScratch)
        {
            rc = NativeMethods.atlantis_rt_execute_lifecycle_batch(_handle, cmdPtr, appPtr, (uint)count);
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;

        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"ExecuteLifecycleBatch(count={count}) failed ({(NativeResult)rc}): {LastError()}");
        _lifecycleAppliedScratch.AsSpan(0, count).CopyTo(outApplied);
    }

    internal ulong BeginAsyncAssetLoad(AssetGuid assetGuid, AssetLoadKind kind, bool cancelOnSceneSwitch)
    {
        var guid = NativeGuid.FromAsset(assetGuid);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_asset_load_async(
            _handle, in guid, (uint)kind, cancelOnSceneSwitch ? (byte)1 : (byte)0, out ulong requestId);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"BeginAsyncAssetLoad({assetGuid}, {kind}) failed ({(NativeResult)rc}): {LastError()}");
        return requestId;
    }

    internal uint PumpAsyncAssetLoads(uint maxCommits)
    {
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_asset_pump_loads(_handle, maxCommits, out uint committed);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"PumpAsyncAssetLoads failed ({(NativeResult)rc}): {LastError()}");
        return committed;
    }

    internal AssetLoadStatus GetAsyncAssetStatus(ulong requestId)
    {
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_asset_get_status(_handle, requestId, out uint status);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"GetAsyncAssetStatus({requestId}) failed ({(NativeResult)rc}): {LastError()}");
        return status <= (uint)AssetLoadStatus.Released ? (AssetLoadStatus)status : AssetLoadStatus.Invalid;
    }

    internal bool CancelAsyncAssetLoad(ulong requestId)
    {
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_asset_cancel(_handle, requestId, out byte cancelled);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"CancelAsyncAssetLoad({requestId}) failed ({(NativeResult)rc}): {LastError()}");
        return cancelled != 0;
    }

    internal bool ReleaseAsyncAsset(ulong requestId)
    {
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_asset_release(_handle, requestId, out byte released);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"ReleaseAsyncAsset({requestId}) failed ({(NativeResult)rc}): {LastError()}");
        return released != 0;
    }

    internal bool IsAssetResident(AssetGuid assetGuid, AssetLoadKind kind)
    {
        if (assetGuid.IsNil) return false;
        var guid = NativeGuid.FromAsset(assetGuid);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_asset_is_resident(_handle, in guid, (uint)kind, out byte resident);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"IsAssetResident({assetGuid}, {kind}) failed ({(NativeResult)rc}): {LastError()}");
        return resident != 0;
    }

    public void Dispose()
    {
        if (_handle == nint.Zero) return;
        nint handle = _handle;
        _handle = nint.Zero;
        lock (s_activeHandleLock)
        {
            if (s_activeHandle == handle) s_activeHandle = nint.Zero;
        }
        _ = NativeMethods.atlantis_rt_shutdown(handle);
        NativeMethods.atlantis_rt_destroy(handle);
    }

    private void EnsureScratchCapacity(int count)
    {
        if (_guidScratch.Length < count)
        {
            int next = Math.Max(count, Math.Max(16, _guidScratch.Length * 2));
            _guidScratch = new NativeGuid[next];
            _transformScratch = new NativeTransform[next];
            _flagScratch = new byte[next];
        }
    }

    private void EnsureLifecycleScratchCapacity(int count)
    {
        if (_lifecycleScratch.Length < count)
        {
            int next = Math.Max(count, Math.Max(16, _lifecycleScratch.Length * 2));
            _lifecycleScratch = new NativeLifecycleCommand[next];
            _lifecycleAppliedScratch = new byte[next];
        }
    }

    internal uint UploadUiTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool nearestFilter = false)
    {
        long t0 = Stopwatch.GetTimestamp();
        int rc;
        uint handle;
        fixed (byte* p = rgbaPixels)
        {
            rc = NativeMethods.atlantis_rt_ui_upload_texture_rgba8(
                _handle, width, height, p, (uint)rgbaPixels.Length, nearestFilter ? 1u : 0u, out handle);
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"UploadUiTextureRgba8({width}x{height}) failed ({(NativeResult)rc}): {LastError()}");
        return handle;
    }

    internal bool ReleaseUiTexture(uint handle)
    {
        if (handle == 0u) return false;
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_ui_release_texture(_handle, handle);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        return rc == (int)NativeResult.Ok;
    }

    internal void SubmitUiBatches(UiBatchFrame? frame)
    {
        long t0 = Stopwatch.GetTimestamp();
        int rc;
        if (frame is null || frame.BatchCount == 0)
        {
            rc = NativeMethods.atlantis_rt_ui_submit_batches(_handle, null);
        }
        else
        {
            int vc = frame.VertexCount;
            int ic = frame.IndexCount;
            int bc = frame.BatchCount;
            if (_uiVertScratch.Length < vc) _uiVertScratch = new NativeUiVertex[Math.Max(vc, Math.Max(256, _uiVertScratch.Length * 2))];
            if (_uiIdxScratch.Length < ic) _uiIdxScratch = new uint[Math.Max(ic, Math.Max(384, _uiIdxScratch.Length * 2))];
            if (_uiBatchScratch.Length < bc) _uiBatchScratch = new NativeUiBatchCommand[Math.Max(bc, Math.Max(32, _uiBatchScratch.Length * 2))];

            ReadOnlySpan<UiBatchVertex> verts = frame.Vertices;
            for (int i = 0; i < vc; ++i)
            {
                UiBatchVertex v = verts[i];
                _uiVertScratch[i] = new NativeUiVertex { X = v.X, Y = v.Y, U = v.U, V = v.V, R = v.R, G = v.G, B = v.B, A = v.A };
            }
            frame.Indices.CopyTo(_uiIdxScratch);
            ReadOnlySpan<UiDrawBatch> batches = frame.Batches;
            for (int i = 0; i < bc; ++i)
            {
                UiDrawBatch b = batches[i];
                _uiBatchScratch[i] = new NativeUiBatchCommand
                {
                    FirstIndex = b.FirstIndex,
                    IndexCount = b.IndexCount,
                    TextureHandle = b.TextureHandle,
                    BlendMode = (uint)b.BlendMode,
                    ClipX = b.ClipX,
                    ClipY = b.ClipY,
                    ClipWidth = b.ClipWidth,
                    ClipHeight = b.ClipHeight,
                };
            }

            fixed (NativeUiVertex* vp = _uiVertScratch)
            fixed (uint* ip = _uiIdxScratch)
            fixed (NativeUiBatchCommand* bp = _uiBatchScratch)
            {
                var sub = new NativeUiBatchSubmission
                {
                    StructSize = (uint)sizeof(NativeUiBatchSubmission),
                    DisplayWidth = frame.ViewportWidth,
                    DisplayHeight = frame.ViewportHeight,
                    VertexCount = (uint)vc,
                    Vertices = vp,
                    IndexCount = (uint)ic,
                    BatchCount = (uint)bc,
                    Indices = ip,
                    Batches = bp,
                };
                rc = NativeMethods.atlantis_rt_ui_submit_batches(_handle, &sub);
            }
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SubmitUiBatches failed ({(NativeResult)rc}): {LastError()}");
    }

    internal SafeAreaInsets GetSafeAreaInsets()
    {
        var native = new NativeSafeAreaInsets { StructSize = (uint)sizeof(NativeSafeAreaInsets) };
        int rc = NativeMethods.atlantis_rt_get_safe_area_insets(_handle, ref native);
        if (rc != (int)NativeResult.Ok) return SafeAreaInsets.Zero;
        return new SafeAreaInsets(native.Left, native.Top, native.Right, native.Bottom);
    }

    internal void SetSafeAreaInsetsOverride(SafeAreaInsets? insets)
    {
        int rc;
        if (!insets.HasValue)
        {
            rc = NativeMethods.atlantis_rt_set_safe_area_insets_override(_handle, 0, null);
        }
        else
        {
            var native = new NativeSafeAreaInsets
            {
                StructSize = (uint)sizeof(NativeSafeAreaInsets),
                Left = insets.Value.Left,
                Top = insets.Value.Top,
                Right = insets.Value.Right,
                Bottom = insets.Value.Bottom,
            };
            rc = NativeMethods.atlantis_rt_set_safe_area_insets_override(_handle, 1, &native);
        }
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetSafeAreaInsetsOverride failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void SetPresentMode(PresentMode mode)
    {
        int rc = NativeMethods.atlantis_rt_set_present_mode(_handle, (uint)mode);
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetPresentMode({mode}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal GiQualityTier GetGiQualityTier()
    {
        if (!SupportsGiQualityTiers || _handle == nint.Zero) return GiQualityTier.Default;
        int rc = NativeMethods.atlantis_rt_get_gi_quality_tier(_handle, out uint raw);
        return rc == (int)NativeResult.Ok && raw <= (uint)GiQualityTier.High ? (GiQualityTier)raw : GiQualityTier.Default;
    }

    internal bool TrySetGiQualityTier(GiQualityTier tier)
    {
        if (!SupportsGiQualityTiers || _handle == nint.Zero) return false;
        if (tier < GiQualityTier.Off || tier > GiQualityTier.High) return false;
        int rc = NativeMethods.atlantis_rt_set_gi_quality_tier(_handle, (uint)tier);
        return rc == (int)NativeResult.Ok;
    }

    internal GiDebugView GetGiDebugView()
    {
        if (!SupportsGiDebugViews || _handle == nint.Zero) return GiDebugView.Off;
        int rc = NativeMethods.atlantis_rt_get_gi_debug_view(_handle, out uint raw);
        return rc == (int)NativeResult.Ok && raw <= (uint)GiDebugView.SpecularHitSource
            ? (GiDebugView)raw
            : GiDebugView.Off;
    }

    internal bool TrySetGiDebugView(GiDebugView view)
    {
        if (!SupportsGiDebugViews || _handle == nint.Zero) return false;
        if (view > GiDebugView.SpecularHitSource) return false;
        int rc = NativeMethods.atlantis_rt_set_gi_debug_view(_handle, (uint)view);
        return rc == (int)NativeResult.Ok;
    }

    internal GiStats GetGiStats()
    {
        if (!SupportsGiDebugViews || _handle == nint.Zero) return GiStats.Empty;
        var raw = new NativeGiStatsV1 { StructSize = (uint)sizeof(NativeGiStatsV1) };
        int rc = NativeMethods.atlantis_rt_get_gi_stats(_handle, ref raw);
        if (rc != (int)NativeResult.Ok) return GiStats.Empty;
        return new GiStats(
            DeferredActive: raw.RenderPath != 0u,
            QualityTier: raw.GiQualityTier <= (uint)GiQualityTier.High ? (GiQualityTier)raw.GiQualityTier : GiQualityTier.Default,
            DiffuseMode: raw.DiffuseGiMode <= (uint)DiffuseGiMode.ProbeSurfel ? (DiffuseGiMode)raw.DiffuseGiMode : DiffuseGiMode.Legacy,
            SpecularMode: raw.SpecularGiMode <= (uint)SpecularGiMode.Hybrid ? (SpecularGiMode)raw.SpecularGiMode : SpecularGiMode.Off,
            DebugView: raw.DebugView <= (uint)GiDebugView.SpecularHitSource ? (GiDebugView)raw.DebugView : GiDebugView.Off,
            ActiveFlags: (GiActiveFlags)raw.ActiveFlags,
            NearRomaResolution: raw.NearRomaResolution,
            DiffuseGiVramBytes: raw.DiffuseGiVramBytes,
            SpecularGiVramBytes: raw.SpecularGiVramBytes,
            NearSurfaceRecords: raw.NearSurfaceRecords,
            FarSurfaceRecords: raw.FarSurfaceRecords,
            FarFieldDimX: raw.FarFieldDimX,
            FarFieldDimZ: raw.FarFieldDimZ,
            FarFieldSlots: raw.FarFieldSlots,
            SurfelCapacity: raw.SurfelCapacity,
            AreaLightCount: raw.AreaLightCount);
    }

    internal void SetEntityEmissive(EntityGuid entity, Vector3? linearRgb)
    {
        if (!SupportsEntityEmissiveOverride || _handle == nint.Zero) return;
        var guid = NativeGuid.FromEntity(entity);
        int rc;
        if (linearRgb.HasValue)
        {
            Vector3 rgb = linearRgb.Value;
            float* buf = stackalloc float[3];
            buf[0] = rgb.X;
            buf[1] = rgb.Y;
            buf[2] = rgb.Z;
            rc = NativeMethods.atlantis_rt_set_entity_emissive(_handle, in guid, buf);
        }
        else
        {
            rc = NativeMethods.atlantis_rt_set_entity_emissive(_handle, in guid, null);
        }
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetEntityEmissive({entity}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal Vector3? GetEntityEmissive(EntityGuid entity)
    {
        if (!SupportsEntityEmissiveOverride || _handle == nint.Zero) return null;
        var guid = NativeGuid.FromEntity(entity);
        float* buf = stackalloc float[3];
        int rc = NativeMethods.atlantis_rt_get_entity_emissive(_handle, in guid, out byte hasOverride, buf);
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"GetEntityEmissive({entity}) failed ({(NativeResult)rc}): {LastError()}");
        return hasOverride != 0 ? new Vector3(buf[0], buf[1], buf[2]) : null;
    }

    internal void SetGpuTimingEnabled(bool enabled)
    {
        int rc = NativeMethods.atlantis_rt_set_gpu_timing_enabled(_handle, enabled ? (byte)1 : (byte)0);
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetGpuTimingEnabled({enabled}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal RenderFrameStats GetRenderStats()
    {
        var native = new NativeRenderStats { StructSize = (uint)sizeof(NativeRenderStats) };
        int rc = NativeMethods.atlantis_rt_get_render_stats(_handle, ref native);
        if (rc != (int)NativeResult.Ok) return RenderFrameStats.Empty;
        PresentMode mode = native.ActivePresentMode switch
        {
            1u => PresentMode.Mailbox,
            2u => PresentMode.Immediate,
            _ => PresentMode.Fifo,
        };
        bool gpuValid = native.GpuTimingValid != 0;
        return new RenderFrameStats(
            FrameIndex: native.FrameIndex,
            ViewportWidth: native.ViewportWidth,
            ViewportHeight: native.ViewportHeight,
            ActivePresentMode: mode,
            SubmittedDrawItems: native.SubmittedDrawItems,
            MainPassDraws: native.MainPassDraws,
            MainPassCulled: native.MainPassCulled,
            ShadowPassDraws: native.ShadowPassDraws,
            ShadowPassCulled: native.ShadowPassCulled,
            UiBatchCount: native.UiBatchCount,
            HudCommandCount: native.HudCommandCount,
            ActiveDirectionalLights: native.ActiveDirectionalLights,
            ActivePointLights: native.ActivePointLights,
            GpuTimingSupported: native.GpuTimingSupported != 0,
            GpuTimingValid: gpuValid,
            CpuFrameMs: native.CpuFrameMs,
            CpuRecordSubmitMs: native.CpuRecordSubmitMs,
            PresentWaitMs: native.PresentWaitMs,
            GpuFrameMs: gpuValid ? native.GpuFrameMs : null);
    }

    internal bool TryCaptureFramePng(string outputPath, out uint width, out uint height)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("Capture output path must not be null or empty.", nameof(outputPath));
        int rc = NativeMethods.atlantis_rt_capture_frame_png(_handle, outputPath, out width, out height);
        if (rc == (int)NativeResult.Ok) return true;
        width = 0u;
        height = 0u;
        if (rc == (int)NativeResult.Refused) return false;
        Log(NativeLogLevel.Warn, $"[Atlantis.GameHost] CaptureFramePng('{outputPath}') failed ({(NativeResult)rc}): {LastError()}");
        return false;
    }

    internal DecalTextureHandle UploadDecalTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool nearestFilter,
                                                        DecalColorSpace colorSpace = DecalColorSpace.Srgb)
    {
        if (width == 0u || height == 0u || rgbaPixels.IsEmpty)
            throw new ArgumentException("Decal texture dimensions and pixel buffer must be non-empty.");
        uint handle = 0u;
        int rc;
        fixed (byte* ptr = rgbaPixels)
        {
            long t0 = Stopwatch.GetTimestamp();
            rc = SupportsPbrDecals
                ? NativeMethods.atlantis_rt_decal_upload_texture_rgba8_ex(
                    _handle, width, height, ptr, (uint)rgbaPixels.Length, nearestFilter ? 1u : 0u, (uint)colorSpace, out handle)
                : NativeMethods.atlantis_rt_decal_upload_texture_rgba8(
                    _handle, width, height, ptr, (uint)rgbaPixels.Length, nearestFilter ? 1u : 0u, out handle);
            _boundaryTicks += Stopwatch.GetTimestamp() - t0;
            _boundaryCrossings++;
        }
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"UploadDecalTextureRgba8({width}x{height}) failed ({(NativeResult)rc}): {LastError()}");
        return new DecalTextureHandle(handle);
    }

    internal bool ReleaseDecalTexture(DecalTextureHandle handle)
    {
        if (handle.Value == 0u) return false;
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_decal_release_texture(_handle, handle.Value);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        return rc == (int)NativeResult.Ok;
    }

    internal void SetProjectedDecals(ReadOnlySpan<NativeProjectedDecal> decals)
    {
        int rc;
        long t0 = Stopwatch.GetTimestamp();
        if (decals.IsEmpty)
        {
            rc = NativeMethods.atlantis_rt_set_projected_decals(_handle, null, 0u);
        }
        else
        {
            fixed (NativeProjectedDecal* ptr = decals)
            {
                rc = NativeMethods.atlantis_rt_set_projected_decals(_handle, ptr, (uint)decals.Length);
            }
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetProjectedDecals(count={decals.Length}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void SetPbrDecals(ReadOnlySpan<NativePbrDecalV1> decals)
    {
        if (!SupportsPbrDecals) return;
        int rc;
        long t0 = Stopwatch.GetTimestamp();
        if (decals.IsEmpty)
        {
            rc = NativeMethods.atlantis_rt_set_pbr_decals(_handle, null, 0u);
        }
        else
        {
            fixed (NativePbrDecalV1* ptr = decals)
            {
                rc = NativeMethods.atlantis_rt_set_pbr_decals(_handle, ptr, (uint)decals.Length);
            }
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetPbrDecals(count={decals.Length}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void SetWaterSurfaces(ReadOnlySpan<NativeWaterSurface> surfaces)
    {
        int rc;
        long t0 = Stopwatch.GetTimestamp();
        if (surfaces.IsEmpty)
        {
            rc = NativeMethods.atlantis_rt_set_water_surfaces(_handle, null, 0u);
        }
        else
        {
            fixed (NativeWaterSurface* ptr = surfaces)
            {
                rc = NativeMethods.atlantis_rt_set_water_surfaces(_handle, ptr, (uint)surfaces.Length);
            }
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetWaterSurfaces(count={surfaces.Length}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void SetWaterSurfacesV2(ReadOnlySpan<NativeWaterSurfaceV2> surfaces)
    {
        if (!SupportsWaterReflectionsAndContactShadows) return;
        int rc;
        long t0 = Stopwatch.GetTimestamp();
        if (surfaces.IsEmpty)
        {
            rc = NativeMethods.atlantis_rt_set_water_surfaces_v2(_handle, null, 0u);
        }
        else
        {
            fixed (NativeWaterSurfaceV2* ptr = surfaces)
            {
                rc = NativeMethods.atlantis_rt_set_water_surfaces_v2(_handle, ptr, (uint)surfaces.Length);
            }
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetWaterSurfacesV2(count={surfaces.Length}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void SetWaterSurfacesV3(ReadOnlySpan<NativeWaterSurfaceV3> surfaces)
    {
        if (!SupportsWaterV3) return;
        int rc;
        long t0 = Stopwatch.GetTimestamp();
        if (surfaces.IsEmpty)
        {
            rc = NativeMethods.atlantis_rt_set_water_surfaces_v3(_handle, null, 0u);
        }
        else
        {
            fixed (NativeWaterSurfaceV3* ptr = surfaces)
            {
                rc = NativeMethods.atlantis_rt_set_water_surfaces_v3(_handle, ptr, (uint)surfaces.Length);
            }
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetWaterSurfacesV3(count={surfaces.Length}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal uint RegisterWaterTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool generateMips)
    {
        if (!SupportsWaterV3) return 0u;
        if (width == 0u || height == 0u || rgbaPixels.IsEmpty)
            throw new ArgumentException("Water texture dimensions and pixel buffer must be non-empty.");
        uint handle = 0u;
        int rc;
        fixed (byte* ptr = rgbaPixels)
        {
            long t0 = Stopwatch.GetTimestamp();
            rc = NativeMethods.atlantis_rt_register_water_texture_rgba8(
                _handle, width, height, ptr, (uint)rgbaPixels.Length, generateMips ? 0u : 1u, out handle);
            _boundaryTicks += Stopwatch.GetTimestamp() - t0;
            _boundaryCrossings++;
        }
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"RegisterWaterTextureRgba8({width}x{height}) failed ({(NativeResult)rc}): {LastError()}");
        return handle;
    }

    internal bool ReleaseWaterTexture(uint handle)
    {
        if (!SupportsWaterV3 || handle == 0u) return false;
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_release_water_texture(_handle, handle);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        return rc == (int)NativeResult.Ok;
    }

    internal void SetTerrainBaseBlend(in TerrainBaseBlend config, ReadOnlySpan<byte> heightMaskRgba8,
                                      ReadOnlySpan<byte> albedoSrgbRgba8)
    {
        if (!SupportsTerrainBaseBlend) return;
        long expected = (long)config.Width * config.Height * 4L;
        if (config.Width < 2u || config.Height < 2u || heightMaskRgba8.Length != expected || albedoSrgbRgba8.Length != expected)
            throw new ArgumentException("TerrainBaseBlend dimensions or RGBA8 buffer sizes are invalid.");
        int rc;
        fixed (byte* hPtr = heightMaskRgba8)
        fixed (byte* aPtr = albedoSrgbRgba8)
        {
            var nativeCfg = new NativeTerrainBaseBlendV1
            {
                StructSize = (uint)sizeof(NativeTerrainBaseBlendV1),
                BoundsMinX = config.BoundsMinXZ.X,
                BoundsMinZ = config.BoundsMinXZ.Y,
                BoundsMaxX = config.BoundsMaxXZ.X,
                BoundsMaxZ = config.BoundsMaxXZ.Y,
                HeightMinY = config.HeightMinY,
                HeightMaxY = config.HeightMaxY,
                BlendHeightMeters = config.BlendHeightMeters,
                BlendStrength = config.BlendStrength,
                NoiseScale = config.NoiseScale,
                ContactDarkening = config.ContactDarkening,
                Width = config.Width,
                Height = config.Height,
                HeightMaskRgba8 = hPtr,
                AlbedoSrgbRgba8 = aPtr,
            };
            long t0 = Stopwatch.GetTimestamp();
            rc = NativeMethods.atlantis_rt_set_terrain_base_blend(_handle, in nativeCfg);
            _boundaryTicks += Stopwatch.GetTimestamp() - t0;
            _boundaryCrossings++;
        }
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetTerrainBaseBlend({config.Width}x{config.Height}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void ClearTerrainBaseBlend()
    {
        if (!SupportsTerrainBaseBlend) return;
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_clear_terrain_base_blend(_handle);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"ClearTerrainBaseBlend() failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void SetFoliageField(in FoliageFieldConfig config, ReadOnlySpan<byte> heightMaskRgba8,
                                  ReadOnlySpan<byte> densityRgba8, ReadOnlySpan<byte> groundAlbedoSrgbRgba8)
    {
        if (!SupportsFoliageScatter) return;
        long expected = (long)config.Width * config.Height * 4L;
        if (config.Width < 2u || config.Height < 2u ||
            heightMaskRgba8.Length != expected || densityRgba8.Length != expected || groundAlbedoSrgbRgba8.Length != expected)
            throw new ArgumentException("FoliageFieldConfig dimensions or RGBA8 buffer sizes are invalid.");
        int rc;
        fixed (byte* hPtr = heightMaskRgba8)
        fixed (byte* dPtr = densityRgba8)
        fixed (byte* aPtr = groundAlbedoSrgbRgba8)
        {
            var nativeCfg = new NativeFoliageFieldV1
            {
                StructSize = (uint)sizeof(NativeFoliageFieldV1),
                BoundsMinX = config.BoundsMinXZ.X,
                BoundsMinZ = config.BoundsMinXZ.Y,
                BoundsMaxX = config.BoundsMaxXZ.X,
                BoundsMaxZ = config.BoundsMaxXZ.Y,
                HeightMinY = config.HeightMinY,
                HeightMaxY = config.HeightMaxY,
                GridSpacingMeters = config.GridSpacingMeters,
                GridHalfCells = config.GridHalfCells,
                MaxInstances = config.MaxInstances,
                GlobalDensity = config.GlobalDensity,
                NormalUpBias = config.NormalUpBias,
                RootAo = config.RootAo,
                WindScale = config.WindScale,
                Seed = config.Seed,
                Width = config.Width,
                Height = config.Height,
                Reserved = 0u,
                Species0 = NativeFoliageSpeciesV1.From(config.Species0),
                Species1 = NativeFoliageSpeciesV1.From(config.Species1),
                Species2 = NativeFoliageSpeciesV1.From(config.Species2),
                Species3 = NativeFoliageSpeciesV1.From(config.Species3),
                HeightMaskRgba8 = hPtr,
                DensityRgba8 = dPtr,
                GroundAlbedoSrgbRgba8 = aPtr,
            };
            long t0 = Stopwatch.GetTimestamp();
            rc = NativeMethods.atlantis_rt_set_foliage_field(_handle, in nativeCfg);
            _boundaryTicks += Stopwatch.GetTimestamp() - t0;
            _boundaryCrossings++;
        }
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetFoliageField({config.Width}x{config.Height}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void ClearFoliageField()
    {
        if (!SupportsFoliageScatter) return;
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_clear_foliage_field(_handle);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"ClearFoliageField() failed ({(NativeResult)rc}): {LastError()}");
    }

    internal bool RegisterMeshLodGroup(in MeshLodGroupDesc group)
    {
        var nativeDesc = NativeMeshLodGroupDesc.From(in group);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_lod_register_mesh_group(_handle, in nativeDesc);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        return rc == (int)NativeResult.Ok;
    }

    internal bool UnregisterMeshLodGroup(AssetGuid baseMeshGuid)
    {
        if (baseMeshGuid.IsNil) return false;
        var guid = NativeGuid.FromAsset(baseMeshGuid);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_lod_unregister_mesh_group(_handle, in guid);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        return rc == (int)NativeResult.Ok;
    }

    internal void SetGlobalLodBias(float lodBias, int forcedLod)
    {
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_lod_set_global_bias(_handle, lodBias, forcedLod);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetGlobalLodBias({lodBias}, {forcedLod}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal LodStats GetLodStats()
    {
        var st = NativeLodStats.CreateEmpty();
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_lod_get_stats(_handle, ref st);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"GetLodStats failed ({(NativeResult)rc}): {LastError()}");
        return st.ToManaged();
    }

    internal uint RegisterVfxProgramAvfx(ReadOnlySpan<byte> avfxBytes)
    {
        if (avfxBytes.IsEmpty) throw new ArgumentException("avfxBytes cannot be empty.", nameof(avfxBytes));
        uint handle;
        int rc;
        long t0 = Stopwatch.GetTimestamp();
        fixed (byte* ptr = avfxBytes)
        {
            rc = NativeMethods.atlantis_rt_vfx_register_program_avfx(_handle, ptr, (uint)avfxBytes.Length, out handle);
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"RegisterVfxProgramAvfx failed ({(NativeResult)rc}): {LastError()}");
        return handle;
    }

    internal uint RegisterVfxProgramAsset(AssetGuid assetGuid)
    {
        var nativeGuid = NativeGuid.FromAsset(assetGuid);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_vfx_register_program_asset(_handle, in nativeGuid, out uint handle);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"RegisterVfxProgramAsset failed ({(NativeResult)rc}): {LastError()}");
        return handle;
    }

    internal bool ReleaseVfxProgram(uint handle)
    {
        if (handle == 0u) return false;
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_vfx_release_program(_handle, handle);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        return rc == (int)NativeResult.Ok;
    }

    internal uint UploadVfxTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool nearestFilter)
    {
        if (rgbaPixels.IsEmpty) throw new ArgumentException("rgbaPixels cannot be empty.", nameof(rgbaPixels));
        uint handle;
        int rc;
        long t0 = Stopwatch.GetTimestamp();
        fixed (byte* ptr = rgbaPixels)
        {
            rc = NativeMethods.atlantis_rt_vfx_upload_texture_rgba8(
                _handle, width, height, ptr, (uint)rgbaPixels.Length, nearestFilter ? 1u : 0u, out handle);
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"UploadVfxTextureRgba8 failed ({(NativeResult)rc}): {LastError()}");
        return handle;
    }

    internal bool ReleaseVfxTexture(uint handle)
    {
        if (handle == 0u) return false;
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_vfx_release_texture(_handle, handle);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        return rc == (int)NativeResult.Ok;
    }

    internal void SubmitVfxCommands(ReadOnlySpan<NativeVfxCommand> commands, Span<NativeVfxCommandResult> results)
    {
        if (commands.IsEmpty) return;
        int rc;
        long t0 = Stopwatch.GetTimestamp();
        fixed (NativeVfxCommand* cmdPtr = commands)
        fixed (NativeVfxCommandResult* resPtr = results)
        {
            rc = NativeMethods.atlantis_rt_vfx_submit_commands(
                _handle, cmdPtr, (uint)commands.Length, results.IsEmpty ? null : resPtr);
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SubmitVfxCommands(count={commands.Length}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal VfxStats GetVfxStats()
    {
        var st = new NativeVfxStats { StructSize = (uint)sizeof(NativeVfxStats) };
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_vfx_get_stats(_handle, ref st);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"GetVfxStats failed ({(NativeResult)rc}): {LastError()}");
        return new VfxStats(
            st.ActiveInstances, st.ActiveEmitters, st.LiveParticles, st.VisibleParticles, st.CulledParticles,
            st.PeakLiveParticles, st.LastBlendRuns, st.LastAdditiveBatches, st.UploadedBytes,
            st.SpawnRejected, st.TotalTicksStepped, st.CumulativeParticleTicks);
    }

    internal AnimationRuntimeStats GetAnimationStats()
    {
        if (!SupportsAnimationStats) return AnimationRuntimeStats.Empty;
        var st = new NativeAnimationStats { StructSize = (uint)sizeof(NativeAnimationStats) };
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_animation_get_stats(_handle, ref st);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"GetAnimationStats failed ({(NativeResult)rc}): {LastError()}");
        return new AnimationRuntimeStats(
            st.ActiveRoots, st.CrowdCachedEntities, st.SharedPaletteParts,
            st.FramePoseEvaluations, st.FramePoseCacheHits,
            st.RegisteredSockets, st.ActiveSocketAttachments, st.SocketOrderRebuilds,
            st.CrowdBakeCount, st.TotalPoseEvaluations, st.TotalPoseCacheHits,
            st.PaletteCapacityBytes);
    }

    internal void SetDynamicLights(ReadOnlySpan<NativeDynamicLight> lights)
    {
        if (!SupportsDynamicLightsAndWind) return;
        long t0 = Stopwatch.GetTimestamp();
        int rc;
        if (lights.IsEmpty)
        {
            rc = NativeMethods.atlantis_rt_set_dynamic_lights(_handle, null, 0u);
        }
        else
        {
            fixed (NativeDynamicLight* ptr = lights)
            {
                rc = NativeMethods.atlantis_rt_set_dynamic_lights(_handle, ptr, (uint)lights.Length);
            }
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetDynamicLights(count={lights.Length}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void SetAreaLights(ReadOnlySpan<NativeAreaLight> lights)
    {
        if (!SupportsAreaLights) return;
        long t0 = Stopwatch.GetTimestamp();
        int rc;
        if (lights.IsEmpty)
        {
            rc = NativeMethods.atlantis_rt_set_area_lights(_handle, null, 0u);
        }
        else
        {
            fixed (NativeAreaLight* ptr = lights)
            {
                rc = NativeMethods.atlantis_rt_set_area_lights(_handle, ptr, (uint)lights.Length);
            }
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetAreaLights(count={lights.Length}) failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void SetAtmosphereOverride(in AtmosphereOverride atmosphere)
    {
        if (!SupportsDynamicLightsAndWind) return;
        NativeAtmosphereOverride native = NativeAtmosphereOverride.From(in atmosphere);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_set_atmosphere_override(_handle, &native);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetAtmosphereOverride failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void ClearAtmosphereOverride()
    {
        if (!SupportsDynamicLightsAndWind) return;
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_set_atmosphere_override(_handle, null);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"ClearAtmosphereOverride failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void SetContactShadows(in ContactShadowSettings settings)
    {
        if (!SupportsWaterReflectionsAndContactShadows) return;
        NativeContactShadowSettings native = NativeContactShadowSettings.From(in settings);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_set_contact_shadows(_handle, &native);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetContactShadows failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void ClearContactShadows()
    {
        if (!SupportsWaterReflectionsAndContactShadows) return;
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_set_contact_shadows(_handle, null);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"ClearContactShadows failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void SetColorGrading(in ColorGradingSettings settings)
    {
        if (!SupportsColorGrading) return;
        NativeColorGradingV1 native = NativeColorGradingV1.From(in settings);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_set_color_grading(_handle, &native);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetColorGrading failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void ClearColorGrading()
    {
        if (!SupportsColorGrading) return;
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_clear_color_grading(_handle);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"ClearColorGrading failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void SetVolumetricFog(in VolumetricFogSettings settings)
    {
        if (!SupportsVolumetricFog) return;
        NativeVolumetricFogV1 native = NativeVolumetricFogV1.From(in settings);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_set_volumetric_fog(_handle, &native);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetVolumetricFog failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void ClearVolumetricFog()
    {
        if (!SupportsVolumetricFog) return;
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_clear_volumetric_fog(_handle);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"ClearVolumetricFog failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void SetSkyAtmosphere(in SkyAtmosphereSettings settings)
    {
        if (!SupportsSkyAtmosphere) return;
        NativeSkyAtmosphereV1 native = NativeSkyAtmosphereV1.From(in settings);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_set_sky_atmosphere(_handle, &native);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetSkyAtmosphere failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void ClearSkyAtmosphere()
    {
        if (!SupportsSkyAtmosphere) return;
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_clear_sky_atmosphere(_handle);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"ClearSkyAtmosphere failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void SetSurfaceRealism(in SurfaceRealismSettings settings)
    {
        if (!SupportsSurfaceRealism) return;
        NativeSurfaceRealismV1 native = NativeSurfaceRealismV1.From(in settings);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_set_surface_realism(_handle, &native);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetSurfaceRealism failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void ClearSurfaceRealism()
    {
        if (!SupportsSurfaceRealism) return;
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_clear_surface_realism(_handle);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"ClearSurfaceRealism failed ({(NativeResult)rc}): {LastError()}");
    }

    internal void SetGlobalWind(in GlobalWind wind)
    {
        if (!SupportsDynamicLightsAndWind) return;
        NativeGlobalWind native = NativeGlobalWind.From(in wind);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_wind_set_global(_handle, in native);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetGlobalWind failed ({(NativeResult)rc}): {LastError()}");
    }

    internal bool RegisterMeshWindProfile(in MeshWindProfile profile)
    {
        if (!SupportsDynamicLightsAndWind) return false;
        NativeMeshWindProfile native = NativeMeshWindProfile.From(in profile);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_wind_register_mesh_profile(_handle, in native);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        return rc == (int)NativeResult.Ok;
    }

    internal bool UnregisterMeshWindProfile(AssetGuid baseMeshGuid)
    {
        if (!SupportsDynamicLightsAndWind || baseMeshGuid.IsNil) return false;
        var guid = NativeGuid.FromAsset(baseMeshGuid);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_wind_unregister_mesh_profile(_handle, in guid);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        return rc == (int)NativeResult.Ok;
    }
    internal bool TryGetEntityParent(EntityGuid entity, out EntityGuid parent)
    {
        if (!SupportsPhysicsP2 || entity.IsNil)
        {
            parent = default;
            return false;
        }
        var guid = NativeGuid.FromEntity(entity);
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_get_entity_parent(_handle, in guid, out byte hasParent, out NativeGuid parentNative);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc == (int)NativeResult.Ok && hasParent != 0)
        {
            parent = parentNative.ToEntity();
            return !parent.IsNil;
        }
        parent = default;
        return false;
    }

    internal bool TryGetEntityWorldMatrix(EntityGuid entity, out Matrix4x4 worldMatrix)
    {
        if (entity.IsNil)
        {
            worldMatrix = Matrix4x4.Identity;
            return false;
        }
        var guid = NativeGuid.FromEntity(entity);
        float* m = stackalloc float[16];
        long t0 = Stopwatch.GetTimestamp();
        int rc = NativeMethods.atlantis_rt_get_entity_world_matrix(_handle, in guid, m);
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
        {
            worldMatrix = Matrix4x4.Identity;
            return false;
        }
        // C++ column-major basis vectors (col0..col3) map 1:1 to System.Numerics.Matrix4x4 row-vector rows (M11..M44).
        worldMatrix = new Matrix4x4(
            m[0], m[1], m[2], m[3],
            m[4], m[5], m[6], m[7],
            m[8], m[9], m[10], m[11],
            m[12], m[13], m[14], m[15]);
        return true;
    }

    internal void GetEntityBindingStates(ReadOnlySpan<EntityGuid> entities, Span<EntityBindingState> outStates)
    {
        if (entities.Length != outStates.Length)
            throw new ArgumentException("entities and outStates spans must have equal length.");
        int count = entities.Length;
        if (count == 0) return;

        if (!SupportsEntityBindingStatesBatch)
        {
            for (int i = 0; i < count; ++i)
            {
                EntityGuid g = entities[i];
                if (g.IsNil || !EntityExists(g))
                {
                    outStates[i] = default;
                    continue;
                }
                ulong gen = GetEntityGeneration(g);
                bool active = IsEntityActive(g);
                if (TryGetEntityParent(g, out EntityGuid parent) && !parent.IsNil)
                {
                    bool hasMat = TryGetEntityWorldMatrix(parent, out Matrix4x4 parentWorld);
                    outStates[i] = new EntityBindingState(true, active, gen, parent, hasMat, hasMat ? parentWorld : Matrix4x4.Identity);
                }
                else
                {
                    outStates[i] = new EntityBindingState(true, active, gen, default, false, Matrix4x4.Identity);
                }
            }
            return;
        }

        EnsureScratchCapacity(count);
        if (_bindingStateScratch.Length < count)
            _bindingStateScratch = new NativeEntityBindingStateV1[Math.Max(count, Math.Max(64, _bindingStateScratch.Length * 2))];

        uint expectedSize = (uint)sizeof(NativeEntityBindingStateV1);
        for (int i = 0; i < count; ++i)
        {
            _guidScratch[i] = NativeGuid.FromEntity(entities[i]);
            _bindingStateScratch[i].StructSize = expectedSize;
        }

        long t0 = Stopwatch.GetTimestamp();
        int rc;
        fixed (NativeGuid* gPtr = _guidScratch)
        fixed (NativeEntityBindingStateV1* sPtr = _bindingStateScratch)
        {
            rc = NativeMethods.atlantis_rt_get_entity_binding_states(_handle, gPtr, sPtr, (uint)count);
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"GetEntityBindingStates(count={count}) failed ({(NativeResult)rc}): {LastError()}");

        for (int i = 0; i < count; ++i)
        {
            ref readonly NativeEntityBindingStateV1 ns = ref _bindingStateScratch[i];
            bool exists = (ns.Flags & NativeEntityBindingStateV1.FlagExists) != 0u;
            if (!exists)
            {
                outStates[i] = default;
                continue;
            }
            bool active = (ns.Flags & NativeEntityBindingStateV1.FlagActive) != 0u;
            bool hasParent = (ns.Flags & NativeEntityBindingStateV1.FlagHasParent) != 0u;
            bool hasMat = hasParent && (ns.Flags & NativeEntityBindingStateV1.FlagHasParentWorldMatrix) != 0u;
            Matrix4x4 parentWorld = hasMat
                ? new Matrix4x4(
                    ns.M0, ns.M1, ns.M2, ns.M3,
                    ns.M4, ns.M5, ns.M6, ns.M7,
                    ns.M8, ns.M9, ns.M10, ns.M11,
                    ns.M12, ns.M13, ns.M14, ns.M15)
                : Matrix4x4.Identity;
            outStates[i] = new EntityBindingState(
                true, active, ns.Generation, hasParent ? ns.ParentGuid.ToEntity() : default, hasMat, parentWorld);
        }
    }

    internal void SetDebugLines(ReadOnlySpan<Physics3DDebugLine> lines)
    {
        if (!SupportsPhysicsP2) return;
        int count = lines.Length;
        long t0 = Stopwatch.GetTimestamp();
        int rc;
        if (count == 0)
        {
            rc = NativeMethods.atlantis_rt_set_debug_lines(_handle, null, 0u);
        }
        else
        {
            if (_debugLineScratch.Length < count)
                _debugLineScratch = new NativeDebugLine[Math.Max(count, Math.Max(64, _debugLineScratch.Length * 2))];
            for (int i = 0; i < count; ++i)
            {
                ref readonly Physics3DDebugLine src = ref lines[i];
                _debugLineScratch[i] = new NativeDebugLine
                {
                    AX = src.A.X, AY = src.A.Y, AZ = src.A.Z,
                    BX = src.B.X, BY = src.B.Y, BZ = src.B.Z,
                    R = src.Color.X, G = src.Color.Y, B = src.Color.Z, A = src.Color.W,
                };
            }
            fixed (NativeDebugLine* ptr = _debugLineScratch)
            {
                rc = NativeMethods.atlantis_rt_set_debug_lines(_handle, ptr, (uint)count);
            }
        }
        _boundaryTicks += Stopwatch.GetTimestamp() - t0;
        _boundaryCrossings++;
        if (rc != (int)NativeResult.Ok)
            throw new InvalidOperationException($"SetDebugLines(count={count}) failed ({(NativeResult)rc}): {LastError()}");
    }

    private static TransformData ToManaged(in NativeTransform tr) =>
        new(new Vector3(tr.PosX, tr.PosY, tr.PosZ),
            new Vector3(tr.EulerX, tr.EulerY, tr.EulerZ),
            new Vector3(tr.ScaleX, tr.ScaleY, tr.ScaleZ));

    private static NativeTransform ToNative(in TransformData t) =>
        new()
        {
            StructSize = (uint)sizeof(NativeTransform),
            PosX = t.Position.X,
            PosY = t.Position.Y,
            PosZ = t.Position.Z,
            EulerX = t.EulerAnglesRadians.X,
            EulerY = t.EulerAnglesRadians.Y,
            EulerZ = t.EulerAnglesRadians.Z,
            ScaleX = t.Scale.X,
            ScaleY = t.Scale.Y,
            ScaleZ = t.Scale.Z,
        };
}

// Quarantined safe managed bridge for Android Activity/SurfaceView and host lifecycle/touch injection (Spec 0235 R1/R3).
public static class AndroidRuntimeHostBridge
{
    public static bool AttachSurface(nint jniEnv, nint javaSurface) =>
        NativeMethods.atlantis_rt_android_attach_surface(jniEnv, javaSurface) == (int)NativeResult.Ok;

    public static bool NotifySurfaceChanged(uint width, uint height) =>
        NativeMethods.atlantis_rt_android_surface_changed(width, height) == (int)NativeResult.Ok;

    public static bool DetachSurface() =>
        NativeMethods.atlantis_rt_android_detach_surface() == (int)NativeResult.Ok;

    public static bool NotifyLifecycle(HostLifecycleEvent kind)
    {
        nint rt = OperatingSystem.IsAndroid() ? nint.Zero : NativeRuntimeBridge.ActiveHandle;
        return NativeMethods.atlantis_rt_notify_lifecycle(rt, (uint)kind) == (int)NativeResult.Ok;
    }

    public static bool InjectTouch(int touchId, TouchPhase phase, float x, float y, float pressure = 1.0f)
    {
        nint rt = OperatingSystem.IsAndroid() ? nint.Zero : NativeRuntimeBridge.ActiveHandle;
        return NativeMethods.atlantis_rt_inject_touch(rt, touchId, (byte)phase, x, y, pressure) == (int)NativeResult.Ok;
    }
}
