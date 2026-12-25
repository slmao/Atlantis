using System;
using System.Collections.Generic;
using System.Numerics;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

public readonly record struct AnimationClipInfo(
    string Name,
    float DurationSeconds,
    bool IsSkinned,
    uint JointCount,
    string ClipId = "",
    string SourceGuid = "");

public readonly record struct AnimationState(
    bool Playing,
    bool Looping,
    uint ClipIndex,
    float TimeSeconds,
    float DurationSeconds,
    float Speed);

// Batched animation playback command with initial phase offset (Spec 0251 R5).
public readonly record struct AnimationPlayCommand(
    EntityGuid Entity,
    uint ClipIndex,
    float StartTimeSeconds = 0.0f,
    float Speed = 1.0f,
    float BlendDurationSeconds = 0.0f,
    bool Loop = true,
    bool RestartIfSameClip = false);

// Multi-clip absolute-time pose sample and command (Spec 0279 A4 R1/R2, C ABI v1.14, 0 B managed allocation).
public readonly record struct AnimationPoseSample(
    uint ClipIndex,
    float TimeSeconds,
    float Weight,
    bool Loop = true);

public readonly record struct AnimationPoseCommand(
    EntityGuid Entity,
    int SampleCount,
    bool ForceDynamicPath,
    AnimationPoseSample Sample0,
    AnimationPoseSample Sample1 = default,
    AnimationPoseSample Sample2 = default,
    AnimationPoseSample Sample3 = default)
{
    public const int MaxSamples = 4;

    public static AnimationPoseCommand Release(EntityGuid entity) => new(entity, 0, false, default);

    public static AnimationPoseCommand Single(EntityGuid entity, in AnimationPoseSample s0, bool forceDynamicPath = false) =>
        new(entity, 1, forceDynamicPath, s0);

    public static AnimationPoseCommand Blend2(EntityGuid entity, in AnimationPoseSample s0, in AnimationPoseSample s1, bool forceDynamicPath = false) =>
        new(entity, 2, forceDynamicPath, s0, s1);

    public AnimationPoseSample GetSample(int index) => index switch
    {
        0 => Sample0,
        1 => Sample1,
        2 => Sample2,
        3 => Sample3,
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };
}

// Optional batched multi-clip pose submission capability beside untouched IAnimationView (ADR 0316).
public interface IAnimationPoseView
{
    bool SupportsPoseSubmission { get; }
    void SubmitPoses(ReadOnlySpan<AnimationPoseCommand> commands);
}

// Spec 0282 A5 R2 / ADR 0319: optional masked overlay layer, bone mask, joint query & socket capability (C ABI v1.16).
public readonly record struct AnimationJointInfo(string Name, int ParentIndex);

public readonly record struct AnimationLayeredPoseCommand(
    EntityGuid Entity,
    int BaseSampleCount,
    bool ForceDynamicPath,
    AnimationPoseSample Base0,
    AnimationPoseSample Base1 = default,
    AnimationPoseSample Base2 = default,
    AnimationPoseSample Base3 = default,
    int OverlaySampleCount = 0,
    uint OverlayMaskId = 0,
    float OverlayWeight = 0.0f,
    AnimationPoseSample Overlay0 = default,
    AnimationPoseSample Overlay1 = default)
{
    public const int MaxBaseSamples = 4;
    public const int MaxOverlaySamples = 2;

    public static AnimationLayeredPoseCommand Release(EntityGuid entity) => new(entity, 0, false, default);

    public AnimationPoseSample GetBaseSample(int index) => index switch
    {
        0 => Base0,
        1 => Base1,
        2 => Base2,
        3 => Base3,
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    public AnimationPoseSample GetOverlaySample(int index) => index switch
    {
        0 => Overlay0,
        1 => Overlay1,
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };
}

public readonly record struct AnimationSocketDesc(
    EntityGuid Entity,
    string SocketName,
    uint JointIndex,
    float LocalPosX = 0.0f, float LocalPosY = 0.0f, float LocalPosZ = 0.0f,
    float LocalRotX = 0.0f, float LocalRotY = 0.0f, float LocalRotZ = 0.0f, float LocalRotW = 1.0f,
    float LocalScaleX = 1.0f, float LocalScaleY = 1.0f, float LocalScaleZ = 1.0f);

public readonly record struct AnimationSocketPose(
    bool Valid,
    TransformData Transform,
    float M00 = 1.0f, float M10 = 0.0f, float M20 = 0.0f, float M30 = 0.0f,
    float M01 = 0.0f, float M11 = 1.0f, float M21 = 0.0f, float M31 = 0.0f,
    float M02 = 0.0f, float M12 = 0.0f, float M22 = 1.0f, float M32 = 0.0f,
    float M03 = 0.0f, float M13 = 0.0f, float M23 = 0.0f, float M33 = 1.0f);

public interface IAnimationLayerView
{
    bool SupportsLayeredPoses { get; }
    AnimationJointInfo GetJointInfo(EntityGuid entity, uint jointIndex);
    void SetBoneMask(uint maskId, ReadOnlySpan<float> jointWeights);
    void SubmitLayeredPoses(ReadOnlySpan<AnimationLayeredPoseCommand> commands);
    void SetSocket(in AnimationSocketDesc desc);
    void RemoveSocket(EntityGuid entity, string socketName);
    bool TryGetSocketPose(EntityGuid entity, string socketName, out AnimationSocketPose pose);
    void AttachEntityToSocket(EntityGuid hostEntity, string? socketName, EntityGuid attachedEntity);
}

// Plain-data animation runtime telemetry snapshot mirroring AtlantisAnimationStats (Spec 0311 R4 / C ABI v1.23, 0 B query).
public readonly record struct AnimationRuntimeStats(
    uint ActiveRoots,
    uint CrowdCachedEntities,
    uint SharedPaletteParts,
    uint FramePoseEvaluations,
    uint FramePoseCacheHits,
    uint RegisteredSockets,
    uint ActiveSocketAttachments,
    uint SocketOrderRebuilds,
    ulong CrowdBakeCount,
    ulong TotalPoseEvaluations,
    ulong TotalPoseCacheHits,
    ulong PaletteCapacityBytes)
{
    public static readonly AnimationRuntimeStats Empty = new(0u, 0u, 0u, 0u, 0u, 0u, 0u, 0u, 0UL, 0UL, 0UL, 0UL);
}

// Managed animation playback interface exposed on IGameContext (Spec 0211 R4 / Spec 0251 R5 / Spec 0311 R4).
public interface IAnimationView
{
    uint GetClipCount(EntityGuid entity);
    AnimationClipInfo GetClipInfo(EntityGuid entity, uint clipIndex);
    void Play(EntityGuid entity, string clipName, bool loop = true, float speed = 1.0f, float blendDurationSeconds = 0.0f);
    void PlayBatch(ReadOnlySpan<AnimationPlayCommand> commands);
    void Stop(EntityGuid entity);
    void Step(float deltaSeconds);
    AnimationState GetState(EntityGuid entity);
    AnimationRuntimeStats GetStats() => AnimationRuntimeStats.Empty;
}

// Internal fixed-tick single-step scope implemented by HeadlessAnimationView and LiveAnimationView (Spec 0271 R3).
internal interface IAnimationTickScopedView
{
    void BeginFixedTick(ulong tick);
    void EndFixedTick();
}

// Internal monotonic clip/joint catalog version for zero-alloc late-arrival and replacement rebinding.
internal interface IAnimationCatalogVersionView
{
    ulong GetCatalogVersion(EntityGuid entity);
}

// Pure-managed deterministic animation simulator for ReplayRunner and GPU-free unit tests (Spec 0211 R4 / Spec 0271 / Spec 0279 / Spec 0282).
public sealed class HeadlessAnimationView : IAnimationView, IAnimationPoseView, IAnimationLayerView, IAnimationTickScopedView, IAnimationCatalogVersionView
{
    private readonly Dictionary<EntityGuid, List<AnimationClipInfo>> _clips = new();
    private readonly Dictionary<EntityGuid, List<AnimationJointInfo>> _joints = new();
    private readonly Dictionary<EntityGuid, AnimatorEntry> _animators = new();
    private readonly Dictionary<EntityGuid, AnimationPoseCommand> _lastPoseCommands = new();
    private readonly Dictionary<EntityGuid, AnimationLayeredPoseCommand> _lastLayeredCommands = new();
    private readonly Dictionary<uint, float[]> _boneMasks = new();
    private readonly Dictionary<(EntityGuid Entity, string SocketName), AnimationSocketDesc> _sockets = new();
    private readonly Dictionary<EntityGuid, (EntityGuid Host, string SocketName)> _socketAttachments = new();
    private HeadlessWorldView? _activeWorld;
    private bool _inFixedTick;
    private ulong _currentTick;
    private bool _steppedInCurrentTick;
    private ulong _catalogVersion;

    private sealed class AnimatorEntry
    {
        public bool Playing;
        public bool PoseDriven;
        public bool Looping;
        public uint ClipIndex;
        public float TimeSeconds;
        public float DurationSeconds;
        public float Speed = 1.0f;
        public bool HasPrevClip;
        public uint PrevClipIndex;
        public float PrevTimeSeconds;
        public float PrevDurationSeconds;
        public float PrevSpeed = 1.0f;
        public bool PrevLooping;
        public float BlendRemainingSeconds;
        public float BlendDurationSeconds;
    }

    public int DuplicateStepCount { get; private set; }
    public AnimationStepDiagnostic? LastStepDiagnostic { get; private set; }
    public Action<AnimationStepDiagnostic>? OnStepDiagnostic { get; set; }
    public bool SupportsPoseSubmission { get; set; } = true;
    public bool SupportsLayeredPoses { get; set; } = true;
    public int SubmittedPoseBatchCount { get; private set; }
    public int SubmittedLayeredPoseBatchCount { get; private set; }

    public AnimationRuntimeStats GetStats() => new(
        ActiveRoots: (uint)_animators.Count,
        CrowdCachedEntities: 0u,
        SharedPaletteParts: 0u,
        FramePoseEvaluations: (uint)_animators.Count,
        FramePoseCacheHits: 0u,
        RegisteredSockets: (uint)_sockets.Count,
        ActiveSocketAttachments: (uint)_socketAttachments.Count,
        SocketOrderRebuilds: 0u,
        CrowdBakeCount: 0UL,
        TotalPoseEvaluations: (ulong)(SubmittedPoseBatchCount + SubmittedLayeredPoseBatchCount),
        TotalPoseCacheHits: 0UL,
        PaletteCapacityBytes: 0UL);

    public bool TryGetLastPoseCommand(EntityGuid entity, out AnimationPoseCommand command) =>
        _lastPoseCommands.TryGetValue(entity, out command);

    public bool TryGetLastLayeredPoseCommand(EntityGuid entity, out AnimationLayeredPoseCommand command) =>
        _lastLayeredCommands.TryGetValue(entity, out command);

    public bool TryGetBoneMask(uint maskId, out float[] weights) =>
        _boneMasks.TryGetValue(maskId, out weights!);

    public bool TryGetSocketDesc(EntityGuid entity, string socketName, out AnimationSocketDesc desc) =>
        _sockets.TryGetValue((entity, socketName), out desc);

    public bool TryGetAttachedHostSocket(EntityGuid attachedEntity, out EntityGuid hostEntity, out string socketName)
    {
        if (_socketAttachments.TryGetValue(attachedEntity, out var link))
        {
            hostEntity = link.Host;
            socketName = link.SocketName;
            return true;
        }
        hostEntity = default;
        socketName = string.Empty;
        return false;
    }

    public void RegisterJoints(EntityGuid entity, IReadOnlyList<AnimationJointInfo> joints)
    {
        _joints[entity] = new List<AnimationJointInfo>(joints);
        ++_catalogVersion;
    }

    public AnimationJointInfo GetJointInfo(EntityGuid entity, uint jointIndex)
    {
        if (!_joints.TryGetValue(entity, out List<AnimationJointInfo>? list) || jointIndex >= (uint)list.Count)
            throw new KeyNotFoundException($"Joint {jointIndex} not found for entity {entity}.");
        return list[(int)jointIndex];
    }

    public void SetBoneMask(uint maskId, ReadOnlySpan<float> jointWeights)
    {
        if (!SupportsLayeredPoses)
            throw new NotSupportedException("HeadlessAnimationView layered poses are disabled.");
        if (maskId == 0u) throw new ArgumentOutOfRangeException(nameof(maskId));
        if (jointWeights.IsEmpty)
        {
            _boneMasks.Remove(maskId);
            return;
        }
        var copy = new float[jointWeights.Length];
        for (int i = 0; i < jointWeights.Length; ++i)
        {
            if (!float.IsFinite(jointWeights[i])) throw new ArgumentOutOfRangeException(nameof(jointWeights));
            copy[i] = Math.Clamp(jointWeights[i], 0.0f, 1.0f);
        }
        _boneMasks[maskId] = copy;
    }

    public void SubmitLayeredPoses(ReadOnlySpan<AnimationLayeredPoseCommand> commands)
    {
        if (!SupportsLayeredPoses)
            throw new NotSupportedException("HeadlessAnimationView layered poses are disabled.");
        if (commands.IsEmpty) return;

        for (int i = 0; i < commands.Length; ++i)
        {
            ref readonly AnimationLayeredPoseCommand cmd = ref commands[i];
            if ((uint)cmd.BaseSampleCount > AnimationLayeredPoseCommand.MaxBaseSamples ||
                (uint)cmd.OverlaySampleCount > AnimationLayeredPoseCommand.MaxOverlaySamples ||
                !float.IsFinite(cmd.OverlayWeight) || cmd.OverlayWeight < 0.0f || cmd.OverlayWeight > 1.0f)
                throw new ArgumentOutOfRangeException(nameof(commands), $"Invalid layered pose command at index {i}.");
            if (cmd.BaseSampleCount == 0) continue;
            if (!_clips.TryGetValue(cmd.Entity, out List<AnimationClipInfo>? list))
                throw new KeyNotFoundException($"No animation clips registered for entity {cmd.Entity}.");
            float sum = 0.0f;
            for (int s = 0; s < cmd.BaseSampleCount; ++s)
            {
                AnimationPoseSample smp = cmd.GetBaseSample(s);
                if (smp.ClipIndex >= (uint)list.Count)
                    throw new KeyNotFoundException($"Base clip {smp.ClipIndex} not found for entity {cmd.Entity}.");
                if (!float.IsFinite(smp.TimeSeconds) || smp.TimeSeconds < 0.0f || !float.IsFinite(smp.Weight) || smp.Weight < 0.0f)
                    throw new ArgumentOutOfRangeException(nameof(commands));
                sum += smp.Weight;
            }
            if (sum <= 1e-8f) throw new ArgumentOutOfRangeException(nameof(commands));
            if (cmd.OverlaySampleCount > 0)
            {
                if (cmd.OverlayMaskId != 0u && !_boneMasks.ContainsKey(cmd.OverlayMaskId))
                    throw new KeyNotFoundException($"Bone mask {cmd.OverlayMaskId} not registered.");
                float osum = 0.0f;
                for (int s = 0; s < cmd.OverlaySampleCount; ++s)
                {
                    AnimationPoseSample smp = cmd.GetOverlaySample(s);
                    if (smp.ClipIndex >= (uint)list.Count)
                        throw new KeyNotFoundException($"Overlay clip {smp.ClipIndex} not found for entity {cmd.Entity}.");
                    if (!float.IsFinite(smp.TimeSeconds) || smp.TimeSeconds < 0.0f || !float.IsFinite(smp.Weight) || smp.Weight < 0.0f)
                        throw new ArgumentOutOfRangeException(nameof(commands));
                    osum += smp.Weight;
                }
                if (osum <= 1e-8f) throw new ArgumentOutOfRangeException(nameof(commands));
            }
        }

        SubmittedLayeredPoseBatchCount++;
        for (int i = 0; i < commands.Length; ++i)
        {
            ref readonly AnimationLayeredPoseCommand cmd = ref commands[i];
            _lastLayeredCommands[cmd.Entity] = cmd;
            if (!_animators.TryGetValue(cmd.Entity, out AnimatorEntry? entry))
            {
                entry = new AnimatorEntry();
                _animators[cmd.Entity] = entry;
            }
            if (cmd.BaseSampleCount == 0)
            {
                entry.PoseDriven = false;
                entry.Playing = false;
                ClearBlend(entry);
                continue;
            }
            List<AnimationClipInfo> list = _clips[cmd.Entity];
            AnimationPoseSample primary = cmd.Base0;
            entry.PoseDriven = true;
            entry.Playing = true;
            entry.Looping = primary.Loop;
            entry.ClipIndex = primary.ClipIndex;
            entry.DurationSeconds = list[(int)primary.ClipIndex].DurationSeconds;
            entry.TimeSeconds = WrapTime(primary.TimeSeconds, entry.DurationSeconds, primary.Loop);
            entry.Speed = 1.0f;
            ClearBlend(entry);
        }
    }

    public void SetSocket(in AnimationSocketDesc desc)
    {
        if (!SupportsLayeredPoses)
            throw new NotSupportedException("HeadlessAnimationView layered poses are disabled.");
        if (string.IsNullOrWhiteSpace(desc.SocketName))
            throw new ArgumentException("SocketName is required.", nameof(desc));
        _sockets[(desc.Entity, desc.SocketName)] = desc;
    }

    public void RemoveSocket(EntityGuid entity, string socketName)
    {
        _sockets.Remove((entity, socketName));
    }

    public bool TryGetSocketPose(EntityGuid entity, string socketName, out AnimationSocketPose pose)
    {
        if (!_sockets.TryGetValue((entity, socketName), out AnimationSocketDesc desc))
        {
            pose = default;
            return false;
        }
        TransformData entityTr = _activeWorld is not null && _activeWorld.Exists(entity)
            ? _activeWorld.GetTransform(entity)
            : TransformData.Identity;
        var pos = new Vector3(
            entityTr.Position.X + desc.LocalPosX,
            entityTr.Position.Y + desc.LocalPosY,
            entityTr.Position.Z + desc.LocalPosZ);
        var tr = new TransformData(pos, entityTr.EulerAnglesRadians, new Vector3(desc.LocalScaleX, desc.LocalScaleY, desc.LocalScaleZ));
        pose = new AnimationSocketPose(true, tr, M03: pos.X, M13: pos.Y, M23: pos.Z);
        return true;
    }

    public void AttachEntityToSocket(EntityGuid hostEntity, string? socketName, EntityGuid attachedEntity)
    {
        if (string.IsNullOrEmpty(socketName))
        {
            _socketAttachments.Remove(attachedEntity);
            return;
        }
        if (!_sockets.ContainsKey((hostEntity, socketName)))
            throw new KeyNotFoundException($"Socket '{socketName}' not registered on entity {hostEntity}.");
        EntityGuid cur = hostEntity;
        int maxHops = _socketAttachments.Count + 1;
        for (int hop = 0; hop < maxHops; ++hop)
        {
            if (cur == attachedEntity)
                throw new InvalidOperationException($"Attaching {attachedEntity} to {hostEntity} would create a socket cycle.");
            if (!_socketAttachments.TryGetValue(cur, out var parent)) break;
            cur = parent.Host;
        }
        _socketAttachments[attachedEntity] = (hostEntity, socketName);
    }

    internal void AttachWorld(HeadlessWorldView? world) => _activeWorld = world;

    ulong IAnimationCatalogVersionView.GetCatalogVersion(EntityGuid entity) => _catalogVersion;

    void IAnimationTickScopedView.BeginFixedTick(ulong tick)
    {
        _inFixedTick = true;
        _currentTick = tick;
        _steppedInCurrentTick = false;
    }

    void IAnimationTickScopedView.EndFixedTick() => _inFixedTick = false;

    public void RegisterClip(EntityGuid entity, AnimationClipInfo clip)
    {
        if (!_clips.TryGetValue(entity, out List<AnimationClipInfo>? list))
        {
            list = new List<AnimationClipInfo>();
            _clips[entity] = list;
        }
        list.Add(clip);
        ++_catalogVersion;
    }

    public void ReplaceClip(EntityGuid entity, uint clipIndex, AnimationClipInfo clip)
    {
        if (!_clips.TryGetValue(entity, out List<AnimationClipInfo>? list) || clipIndex >= (uint)list.Count)
            throw new KeyNotFoundException($"Animation clip {clipIndex} not found for entity {entity}.");
        list[(int)clipIndex] = clip;
        ++_catalogVersion;
    }

    public void ClearClips(EntityGuid entity)
    {
        if (_clips.Remove(entity)) ++_catalogVersion;
    }

    public uint GetClipCount(EntityGuid entity) =>
        _clips.TryGetValue(entity, out List<AnimationClipInfo>? list) ? (uint)list.Count : 0u;

    public AnimationClipInfo GetClipInfo(EntityGuid entity, uint clipIndex)
    {
        if (!_clips.TryGetValue(entity, out List<AnimationClipInfo>? list) || clipIndex >= (uint)list.Count)
            throw new KeyNotFoundException($"Animation clip {clipIndex} not found for entity {entity}.");
        return list[(int)clipIndex];
    }

    public void Play(EntityGuid entity, string clipName, bool loop = true, float speed = 1.0f, float blendDurationSeconds = 0.0f)
    {
        if (string.IsNullOrEmpty(clipName))
            throw new ArgumentException("clipName must be non-empty.", nameof(clipName));
        if (!float.IsFinite(speed) || !float.IsFinite(blendDurationSeconds) || blendDurationSeconds < 0.0f)
            throw new ArgumentOutOfRangeException(nameof(blendDurationSeconds));
        if (!_clips.TryGetValue(entity, out List<AnimationClipInfo>? list))
            throw new KeyNotFoundException($"No animation clips registered for entity {entity}.");

        int idx = -1;
        int matches = 0;
        for (int i = 0; i < list.Count; ++i)
        {
            if (string.Equals(list[i].Name, clipName, StringComparison.Ordinal))
            {
                if (idx < 0) idx = i;
                matches++;
            }
        }
        if (matches == 0)
            throw new KeyNotFoundException($"Animation clip '{clipName}' not found for entity {entity}.");
        if (matches > 1)
            throw new InvalidOperationException($"Ambiguous animation clip name '{clipName}' ({matches} matches) for entity {entity}.");

        // Reuse AnimatorEntry in place for zero-allocation steady-state clip transitions (Spec 0232 R1).
        if (!_animators.TryGetValue(entity, out AnimatorEntry? entry))
        {
            entry = new AnimatorEntry();
            _animators[entity] = entry;
        }
        if (entry.PoseDriven)
            throw new InvalidOperationException($"Entity {entity} is pose-driven; release pose control or Stop() before calling Play().");
        if (entry.Playing && blendDurationSeconds > 0.0f)
        {
            entry.HasPrevClip = true;
            entry.PrevClipIndex = entry.ClipIndex;
            entry.PrevTimeSeconds = entry.TimeSeconds;
            entry.PrevDurationSeconds = entry.DurationSeconds;
            entry.PrevSpeed = entry.Speed;
            entry.PrevLooping = entry.Looping;
            entry.BlendDurationSeconds = blendDurationSeconds;
            entry.BlendRemainingSeconds = blendDurationSeconds;
        }
        else
        {
            ClearBlend(entry);
        }
        entry.Playing = true;
        entry.Looping = loop;
        entry.ClipIndex = (uint)idx;
        entry.TimeSeconds = 0.0f;
        entry.DurationSeconds = list[idx].DurationSeconds;
        entry.Speed = speed;
    }

    public void PlayBatch(ReadOnlySpan<AnimationPlayCommand> commands)
    {
        if (commands.IsEmpty) return;

        // Pass 1: validate every command before mutating state so invalid batches fail atomically.
        for (int i = 0; i < commands.Length; ++i)
        {
            ref readonly AnimationPlayCommand cmd = ref commands[i];
            if (!float.IsFinite(cmd.StartTimeSeconds) || cmd.StartTimeSeconds < 0.0f ||
                !float.IsFinite(cmd.Speed) || !float.IsFinite(cmd.BlendDurationSeconds) || cmd.BlendDurationSeconds < 0.0f)
            {
                throw new ArgumentOutOfRangeException(nameof(commands),
                    $"commands[{i}] has invalid StartTimeSeconds, Speed, or BlendDurationSeconds.");
            }
            if (!_clips.TryGetValue(cmd.Entity, out List<AnimationClipInfo>? list) || cmd.ClipIndex >= (uint)list.Count)
            {
                throw new KeyNotFoundException($"Animation clip {cmd.ClipIndex} not found for entity {cmd.Entity}.");
            }
            if (_animators.TryGetValue(cmd.Entity, out AnimatorEntry? existing) && existing.PoseDriven)
            {
                throw new InvalidOperationException($"Entity {cmd.Entity} is pose-driven; release pose control before PlayBatch().");
            }
        }

        // Pass 2: apply in place (0 B managed allocation in steady state).
        for (int i = 0; i < commands.Length; ++i)
        {
            ref readonly AnimationPlayCommand cmd = ref commands[i];
            List<AnimationClipInfo> list = _clips[cmd.Entity];
            AnimationClipInfo clip = list[(int)cmd.ClipIndex];

            if (!_animators.TryGetValue(cmd.Entity, out AnimatorEntry? entry))
            {
                entry = new AnimatorEntry();
                _animators[cmd.Entity] = entry;
            }
            bool sameActiveClip = entry.Playing && entry.ClipIndex == cmd.ClipIndex;
            if (sameActiveClip && !cmd.RestartIfSameClip)
            {
                entry.Speed = cmd.Speed;
                entry.Looping = cmd.Loop;
                continue;
            }

            bool wasPlayingDifferentClip = entry.Playing && entry.ClipIndex != cmd.ClipIndex;
            if (wasPlayingDifferentClip && cmd.BlendDurationSeconds > 0.0f)
            {
                entry.HasPrevClip = true;
                entry.PrevClipIndex = entry.ClipIndex;
                entry.PrevTimeSeconds = entry.TimeSeconds;
                entry.PrevDurationSeconds = entry.DurationSeconds;
                entry.PrevSpeed = entry.Speed;
                entry.PrevLooping = entry.Looping;
                entry.BlendDurationSeconds = cmd.BlendDurationSeconds;
                entry.BlendRemainingSeconds = cmd.BlendDurationSeconds;
            }
            else
            {
                ClearBlend(entry);
            }

            entry.Playing = true;
            entry.Looping = cmd.Loop;
            entry.ClipIndex = cmd.ClipIndex;
            entry.TimeSeconds = WrapTime(cmd.StartTimeSeconds, clip.DurationSeconds, cmd.Loop);
            entry.DurationSeconds = clip.DurationSeconds;
            entry.Speed = cmd.Speed;
        }
    }

    public void SubmitPoses(ReadOnlySpan<AnimationPoseCommand> commands)
    {
        if (!SupportsPoseSubmission)
            throw new NotSupportedException("HeadlessAnimationView pose submission is disabled.");
        if (commands.IsEmpty) return;

        for (int i = 0; i < commands.Length; ++i)
        {
            ref readonly AnimationPoseCommand cmd = ref commands[i];
            if ((uint)cmd.SampleCount > AnimationPoseCommand.MaxSamples)
                throw new ArgumentOutOfRangeException(nameof(commands), $"commands[{i}] sampleCount exceeds {AnimationPoseCommand.MaxSamples}.");
            if (cmd.SampleCount == 0) continue;
            if (!_clips.TryGetValue(cmd.Entity, out List<AnimationClipInfo>? list))
                throw new KeyNotFoundException($"No animation clips registered for entity {cmd.Entity}.");
            float sum = 0.0f;
            for (int s = 0; s < cmd.SampleCount; ++s)
            {
                AnimationPoseSample smp = cmd.GetSample(s);
                if (smp.ClipIndex >= (uint)list.Count)
                    throw new KeyNotFoundException($"Animation clip {smp.ClipIndex} not found for entity {cmd.Entity}.");
                if (!float.IsFinite(smp.TimeSeconds) || smp.TimeSeconds < 0.0f || !float.IsFinite(smp.Weight) || smp.Weight < 0.0f)
                    throw new ArgumentOutOfRangeException(nameof(commands), $"Invalid pose sample on commands[{i}].");
                sum += smp.Weight;
            }
            if (sum <= 1e-8f)
                throw new ArgumentOutOfRangeException(nameof(commands), $"commands[{i}] total pose weight must be > 0.");
        }

        SubmittedPoseBatchCount++;
        for (int i = 0; i < commands.Length; ++i)
        {
            ref readonly AnimationPoseCommand cmd = ref commands[i];
            _lastPoseCommands[cmd.Entity] = cmd;
            if (!_animators.TryGetValue(cmd.Entity, out AnimatorEntry? entry))
            {
                entry = new AnimatorEntry();
                _animators[cmd.Entity] = entry;
            }
            if (cmd.SampleCount == 0)
            {
                entry.PoseDriven = false;
                entry.Playing = false;
                ClearBlend(entry);
                continue;
            }
            List<AnimationClipInfo> list = _clips[cmd.Entity];
            AnimationPoseSample primary = cmd.Sample0;
            entry.PoseDriven = true;
            entry.Playing = true;
            entry.Looping = primary.Loop;
            entry.ClipIndex = primary.ClipIndex;
            entry.DurationSeconds = list[(int)primary.ClipIndex].DurationSeconds;
            entry.TimeSeconds = WrapTime(primary.TimeSeconds, entry.DurationSeconds, primary.Loop);
            entry.Speed = 1.0f;
            ClearBlend(entry);
        }
    }

    public void Stop(EntityGuid entity)
    {
        if (_animators.TryGetValue(entity, out AnimatorEntry? entry))
        {
            entry.Playing = false;
            entry.PoseDriven = false;
            ClearBlend(entry);
        }
    }

    public void Step(float deltaSeconds)
    {
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0.0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds));
        if (_inFixedTick)
        {
            if (_steppedInCurrentTick)
            {
                DuplicateStepCount++;
                var diag = new AnimationStepDiagnostic(
                    AnimationStepDiagnosticKind.DuplicateStepInTick,
                    _currentTick,
                    DuplicateStepCount,
                    deltaSeconds,
                    $"Duplicate IAnimationView.Step({deltaSeconds}) suppressed on tick {_currentTick}.");
                LastStepDiagnostic = diag;
                OnStepDiagnostic?.Invoke(diag);
                return;
            }
            _steppedInCurrentTick = true;
        }

        foreach (KeyValuePair<EntityGuid, AnimatorEntry> kv in _animators)
        {
            AnimatorEntry entry = kv.Value;
            if (!entry.Playing || entry.PoseDriven) continue;
            if (_activeWorld is not null && _activeWorld.IsExplicitlyInactive(kv.Key)) continue;

            entry.TimeSeconds += deltaSeconds * entry.Speed;
            if (entry.Looping && entry.DurationSeconds > 0.0f)
            {
                entry.TimeSeconds = WrapTime(entry.TimeSeconds, entry.DurationSeconds, looping: true);
            }
            else if (!entry.Looping && entry.TimeSeconds >= entry.DurationSeconds)
            {
                entry.TimeSeconds = entry.DurationSeconds;
                entry.Playing = false;
                ClearBlend(entry);
            }

            if (entry.HasPrevClip)
            {
                entry.PrevTimeSeconds = WrapTime(
                    entry.PrevTimeSeconds + deltaSeconds * entry.PrevSpeed,
                    entry.PrevDurationSeconds,
                    entry.PrevLooping);
                entry.BlendRemainingSeconds = MathF.Max(0.0f, entry.BlendRemainingSeconds - deltaSeconds);
                if (entry.BlendRemainingSeconds <= 0.0f) ClearBlend(entry);
            }
        }
    }

    public AnimationState GetState(EntityGuid entity)
    {
        if (!_animators.TryGetValue(entity, out AnimatorEntry? entry))
            return new AnimationState(false, false, 0u, 0.0f, 0.0f, 1.0f);
        return new AnimationState(entry.Playing, entry.Looping, entry.ClipIndex, entry.TimeSeconds, entry.DurationSeconds, entry.Speed);
    }

    internal bool TryGetBlendSource(EntityGuid entity, out uint prevClipIndex, out float prevTimeSeconds, out float prevSpeed, out float blendRemainingSeconds)
    {
        if (_animators.TryGetValue(entity, out AnimatorEntry? entry) && entry.HasPrevClip)
        {
            prevClipIndex = entry.PrevClipIndex;
            prevTimeSeconds = entry.PrevTimeSeconds;
            prevSpeed = entry.PrevSpeed;
            blendRemainingSeconds = entry.BlendRemainingSeconds;
            return true;
        }
        prevClipIndex = 0u;
        prevTimeSeconds = 0.0f;
        prevSpeed = 0.0f;
        blendRemainingSeconds = 0.0f;
        return false;
    }

    private static void ClearBlend(AnimatorEntry entry)
    {
        entry.HasPrevClip = false;
        entry.BlendRemainingSeconds = 0.0f;
        entry.BlendDurationSeconds = 0.0f;
    }

    private static float WrapTime(float timeSeconds, float durationSeconds, bool looping)
    {
        if (!float.IsFinite(timeSeconds) || !float.IsFinite(durationSeconds) || durationSeconds <= 0.0f) return 0.0f;
        if (!looping) return Math.Clamp(timeSeconds, 0.0f, durationSeconds);
        float wrapped = timeSeconds % durationSeconds;
        return wrapped < 0.0f ? wrapped + durationSeconds : wrapped;
    }
}
