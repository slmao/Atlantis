using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

// Opaque generational handle for a compiled .avfx program registered with the native runtime (Spec 0278 R4).
public readonly record struct VfxProgramHandle(uint Value)
{
    public static readonly VfxProgramHandle Invalid = new(0u);
    public bool IsValid => Value != 0u;
}

// Opaque generational handle (sceneGeneration + slot + slotGeneration) for a live VFX instance (Spec 0278 R4).
public readonly record struct VfxInstanceHandle(ulong Value)
{
    public static readonly VfxInstanceHandle Invalid = new(0UL);
    public bool IsValid => Value != 0UL;
}

// Opaque generational handle for an uploaded RGBA8 sRGB VFX sprite/atlas texture; 0 = built-in 1x1 white.
public readonly record struct VfxTextureHandle(uint Value)
{
    public static readonly VfxTextureHandle White = new(0u);
    public bool IsValid => Value != 0u;
}

public enum VfxStopMode : byte
{
    Drain = 0,
    Kill = 1,
}

public readonly record struct VfxStats(
    uint ActiveInstances,
    uint ActiveEmitters,
    uint LiveParticles,
    uint VisibleParticles,
    uint CulledParticles,
    uint PeakLiveParticles,
    uint LastBlendRuns,
    uint LastAdditiveBatches,
    uint UploadedBytes,
    ulong SpawnRejected,
    ulong TotalTicksStepped,
    ulong CumulativeParticleTicks)
{
    public static readonly VfxStats Empty = new(0u, 0u, 0u, 0u, 0u, 0u, 0u, 0u, 0u, 0UL, 0UL, 0UL);
}

public readonly record struct VfxEmitterBinding(
    VfxInstanceHandle Instance,
    EntityGuid Entity,
    Vector3 LocalOffset,
    float Scale = 1.0f,
    bool FollowRotation = true,
    bool AutoDrainOnDestroy = true);

// Scene-persisted C11-blittable built-in VFX emitter attachment component (40 B, align 4, Spec 0314 R1 / ADR 0348 D1).
[StructLayout(LayoutKind.Sequential)]
public struct VfxEmitter
{
    public AssetGuid EffectAsset;
    public Vector3 LocalOffset;
    public float Scale;
    public uint Seed;
    public byte AutoPlay;
    public byte Loop;
    public byte FollowRotation;
    public byte Enabled;
}

// High-level batched 3D VFX gameplay surface exposed on IGameContext.Vfx (Spec 0287-0290 / ADR 0324-0327).
public interface IVfxView
{
    VfxProgramHandle RegisterProgramAvfx(ReadOnlySpan<byte> avfxBytes);
    VfxProgramHandle RegisterProgramAsset(AssetGuid vfxAssetGuid) => VfxProgramHandle.Invalid;
    bool ReleaseProgram(VfxProgramHandle handle);
    VfxTextureHandle UploadTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool nearestFilter = false);
    bool ReleaseTexture(VfxTextureHandle handle);

    VfxInstanceHandle PlayOneShot(VfxProgramHandle program, Vector3 position, Vector3 normal, float scale = 1.0f, uint? seed = null);
    VfxInstanceHandle PlayLooping(VfxProgramHandle program, Vector3 position, Vector3 normal, float scale = 1.0f, uint? seed = null);
    void Stop(VfxInstanceHandle instance, VfxStopMode mode = VfxStopMode.Drain);
    void SetTransform(VfxInstanceHandle instance, Vector3 position, Vector3 normal, float scale = 1.0f);
    void AttachToEntity(VfxInstanceHandle instance, EntityGuid entity, Vector3 localOffset = default,
                        float scale = 1.0f, bool followRotation = true, bool autoDrainOnDestroy = true) { }
    void DetachFromEntity(VfxInstanceHandle instance) { }
    void SetFloat(VfxInstanceHandle instance, string parameterId, float value);
    void SetColor(VfxInstanceHandle instance, string parameterId, Vector3 linearRgb);
    void StepTicks(uint tickCount);
    void ClearAll();
    VfxStats GetStats();
}

// Zero-allocation no-op default so existing custom IGameContext implementations remain source-compatible.
public sealed class EmptyVfxView : IVfxView
{
    public static readonly EmptyVfxView Instance = new();
    private EmptyVfxView() { }

    public VfxProgramHandle RegisterProgramAvfx(ReadOnlySpan<byte> avfxBytes) => VfxProgramHandle.Invalid;
    public VfxProgramHandle RegisterProgramAsset(AssetGuid vfxAssetGuid) => VfxProgramHandle.Invalid;
    public bool ReleaseProgram(VfxProgramHandle handle) => false;
    public VfxTextureHandle UploadTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool nearestFilter = false) => VfxTextureHandle.White;
    public bool ReleaseTexture(VfxTextureHandle handle) => false;
    public VfxInstanceHandle PlayOneShot(VfxProgramHandle program, Vector3 position, Vector3 normal, float scale = 1.0f, uint? seed = null) => VfxInstanceHandle.Invalid;
    public VfxInstanceHandle PlayLooping(VfxProgramHandle program, Vector3 position, Vector3 normal, float scale = 1.0f, uint? seed = null) => VfxInstanceHandle.Invalid;
    public void Stop(VfxInstanceHandle instance, VfxStopMode mode = VfxStopMode.Drain) { }
    public void SetTransform(VfxInstanceHandle instance, Vector3 position, Vector3 normal, float scale = 1.0f) { }
    public void AttachToEntity(VfxInstanceHandle instance, EntityGuid entity, Vector3 localOffset = default,
                               float scale = 1.0f, bool followRotation = true, bool autoDrainOnDestroy = true) { }
    public void DetachFromEntity(VfxInstanceHandle instance) { }
    public void SetFloat(VfxInstanceHandle instance, string parameterId, float value) { }
    public void SetColor(VfxInstanceHandle instance, string parameterId, Vector3 linearRgb) { }
    public void StepTicks(uint tickCount) { }
    public void ClearAll() { }
    public VfxStats GetStats() => VfxStats.Empty;
}

// Pure-managed deterministic recorder for ReplayRunner and headless unit tests (Spec 0278 R4).
public sealed class HeadlessVfxView : IVfxView
{
    public readonly record struct RecordedPlay(
        VfxInstanceHandle Handle,
        VfxProgramHandle Program,
        Vector3 Position,
        Vector3 Normal,
        float Scale,
        bool Looping,
        uint? Seed);

    private readonly HashSet<uint> _programs = [];
    private readonly HashSet<uint> _textures = [];
    private readonly HashSet<ulong> _liveInstances = [];
    private readonly List<RecordedPlay> _plays = [];
    private readonly List<(VfxInstanceHandle Handle, VfxStopMode Mode)> _stops = [];
    private readonly Dictionary<ulong, VfxEmitterBinding> _attachments = [];
    private uint _nextProgramId = 1u;
    private uint _nextTextureId = 1u;
    private ulong _nextInstanceId = 1UL;
    private ulong _ticksStepped;

    public IReadOnlyList<RecordedPlay> Plays => _plays;
    public IReadOnlyList<(VfxInstanceHandle Handle, VfxStopMode Mode)> Stops => _stops;
    public IReadOnlyDictionary<ulong, VfxEmitterBinding> Attachments => _attachments;
    public ulong TicksStepped => _ticksStepped;

    public VfxProgramHandle RegisterProgramAvfx(ReadOnlySpan<byte> avfxBytes)
    {
        if (avfxBytes.Length < 32 || avfxBytes[0] != (byte)'A' || avfxBytes[1] != (byte)'V' ||
            avfxBytes[2] != (byte)'F' || avfxBytes[3] != (byte)'X')
        {
            throw new ArgumentException("Invalid .avfx binary header.", nameof(avfxBytes));
        }
        uint id = _nextProgramId++;
        _programs.Add(id);
        return new VfxProgramHandle(id);
    }

    public VfxProgramHandle RegisterProgramAsset(AssetGuid vfxAssetGuid)
    {
        if (vfxAssetGuid.Value == Guid.Empty)
            throw new ArgumentException("VFX asset GUID cannot be nil.", nameof(vfxAssetGuid));
        uint id = _nextProgramId++;
        _programs.Add(id);
        return new VfxProgramHandle(id);
    }

    public bool ReleaseProgram(VfxProgramHandle handle) => _programs.Remove(handle.Value);

    public VfxTextureHandle UploadTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool nearestFilter = false)
    {
        if (width == 0u || height == 0u || rgbaPixels.Length != checked((int)(width * height * 4u)))
            throw new ArgumentException("Invalid RGBA8 texture buffer.");
        uint id = _nextTextureId++;
        _textures.Add(id);
        return new VfxTextureHandle(id);
    }

    public bool ReleaseTexture(VfxTextureHandle handle) => _textures.Remove(handle.Value);

    public VfxInstanceHandle PlayOneShot(VfxProgramHandle program, Vector3 position, Vector3 normal, float scale = 1.0f, uint? seed = null) =>
        PlayCore(program, position, normal, scale, looping: false, seed);

    public VfxInstanceHandle PlayLooping(VfxProgramHandle program, Vector3 position, Vector3 normal, float scale = 1.0f, uint? seed = null) =>
        PlayCore(program, position, normal, scale, looping: true, seed);

    private VfxInstanceHandle PlayCore(VfxProgramHandle program, Vector3 position, Vector3 normal, float scale, bool looping, uint? seed)
    {
        if (!_programs.Contains(program.Value)) return VfxInstanceHandle.Invalid;
        var handle = new VfxInstanceHandle(_nextInstanceId++);
        _liveInstances.Add(handle.Value);
        _plays.Add(new RecordedPlay(handle, program, position, normal, scale, looping, seed));
        return handle;
    }

    public void Stop(VfxInstanceHandle instance, VfxStopMode mode = VfxStopMode.Drain)
    {
        if (mode == VfxStopMode.Kill) _attachments.Remove(instance.Value);
        if (_liveInstances.Remove(instance.Value)) _stops.Add((instance, mode));
    }

    public void SetTransform(VfxInstanceHandle instance, Vector3 position, Vector3 normal, float scale = 1.0f) { }

    public void AttachToEntity(VfxInstanceHandle instance, EntityGuid entity, Vector3 localOffset = default,
                               float scale = 1.0f, bool followRotation = true, bool autoDrainOnDestroy = true)
    {
        if (!_liveInstances.Contains(instance.Value)) return;
        _attachments[instance.Value] = new VfxEmitterBinding(
            instance, entity, localOffset, scale > 0.0f ? scale : 1.0f, followRotation, autoDrainOnDestroy);
    }

    public void DetachFromEntity(VfxInstanceHandle instance) => _attachments.Remove(instance.Value);

    public void SetFloat(VfxInstanceHandle instance, string parameterId, float value) { }
    public void SetColor(VfxInstanceHandle instance, string parameterId, Vector3 linearRgb) { }
    public void StepTicks(uint tickCount) => _ticksStepped += tickCount;

    public void ClearAll()
    {
        _liveInstances.Clear();
        _attachments.Clear();
    }

    public VfxStats GetStats() =>
        new((uint)_liveInstances.Count, (uint)_liveInstances.Count, 0u, 0u, 0u, 0u, 0u, 0u, 0u, 0UL, _ticksStepped, 0UL);
}
