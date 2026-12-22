using System;
using System.Collections.Generic;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

public readonly record struct AnimationClipInfo(string Name, float DurationSeconds, bool IsSkinned, uint JointCount);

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

// Managed animation playback interface exposed on IGameContext (Spec 0211 R4 / Spec 0251 R5).
public interface IAnimationView
{
    uint GetClipCount(EntityGuid entity);
    AnimationClipInfo GetClipInfo(EntityGuid entity, uint clipIndex);
    void Play(EntityGuid entity, string clipName, bool loop = true, float speed = 1.0f, float blendDurationSeconds = 0.0f);
    void PlayBatch(ReadOnlySpan<AnimationPlayCommand> commands);
    void Stop(EntityGuid entity);
    void Step(float deltaSeconds);
    AnimationState GetState(EntityGuid entity);
}

// Internal fixed-tick single-step scope implemented by HeadlessAnimationView and LiveAnimationView (Spec 0271 R3).
internal interface IAnimationTickScopedView
{
    void BeginFixedTick(ulong tick);
    void EndFixedTick();
}

// Pure-managed deterministic animation simulator for ReplayRunner and GPU-free unit tests (Spec 0211 R4 / Spec 0271 / Spec 0279).
public sealed class HeadlessAnimationView : IAnimationView, IAnimationPoseView, IAnimationTickScopedView
{
    private readonly Dictionary<EntityGuid, List<AnimationClipInfo>> _clips = new();
    private readonly Dictionary<EntityGuid, AnimatorEntry> _animators = new();
    private readonly Dictionary<EntityGuid, AnimationPoseCommand> _lastPoseCommands = new();
    private HeadlessWorldView? _activeWorld;
    private bool _inFixedTick;
    private ulong _currentTick;
    private bool _steppedInCurrentTick;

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
    public int SubmittedPoseBatchCount { get; private set; }

    public bool TryGetLastPoseCommand(EntityGuid entity, out AnimationPoseCommand command) =>
        _lastPoseCommands.TryGetValue(entity, out command);

    internal void AttachWorld(HeadlessWorldView? world) => _activeWorld = world;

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
