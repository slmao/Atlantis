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

// Pure-managed deterministic animation simulator for ReplayRunner and GPU-free unit tests (Spec 0211 R4).
public sealed class HeadlessAnimationView : IAnimationView
{
    private readonly Dictionary<EntityGuid, List<AnimationClipInfo>> _clips = new();
    private readonly Dictionary<EntityGuid, AnimatorEntry> _animators = new();

    private sealed class AnimatorEntry
    {
        public bool Playing;
        public bool Looping;
        public uint ClipIndex;
        public float TimeSeconds;
        public float DurationSeconds;
        public float Speed = 1.0f;
        public float BlendRemainingSeconds;
    }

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
        for (int i = 0; i < list.Count; ++i)
        {
            if (string.Equals(list[i].Name, clipName, StringComparison.Ordinal)) { idx = i; break; }
        }
        if (idx < 0)
            throw new KeyNotFoundException($"Animation clip '{clipName}' not found for entity {entity}.");

        // Reuse AnimatorEntry in place for zero-allocation steady-state clip transitions (Spec 0232 R1).
        if (!_animators.TryGetValue(entity, out AnimatorEntry? entry))
        {
            entry = new AnimatorEntry();
            _animators[entity] = entry;
        }
        bool wasPlaying = entry.Playing;
        entry.Playing = true;
        entry.Looping = loop;
        entry.ClipIndex = (uint)idx;
        entry.TimeSeconds = 0.0f;
        entry.DurationSeconds = list[idx].DurationSeconds;
        entry.Speed = speed;
        entry.BlendRemainingSeconds = wasPlaying && blendDurationSeconds > 0.0f ? blendDurationSeconds : 0.0f;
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
            float timeSeconds = cmd.StartTimeSeconds;
            if (clip.DurationSeconds > 0.0f)
            {
                if (cmd.Loop)
                {
                    float wrapped = timeSeconds % clip.DurationSeconds;
                    timeSeconds = wrapped < 0.0f ? wrapped + clip.DurationSeconds : wrapped;
                }
                else if (timeSeconds > clip.DurationSeconds)
                {
                    timeSeconds = clip.DurationSeconds;
                }
            }
            else
            {
                timeSeconds = 0.0f;
            }

            entry.Playing = true;
            entry.Looping = cmd.Loop;
            entry.ClipIndex = cmd.ClipIndex;
            entry.TimeSeconds = timeSeconds;
            entry.DurationSeconds = clip.DurationSeconds;
            entry.Speed = cmd.Speed;
            entry.BlendRemainingSeconds = wasPlayingDifferentClip && cmd.BlendDurationSeconds > 0.0f ? cmd.BlendDurationSeconds : 0.0f;
        }
    }

    public void Stop(EntityGuid entity)
    {
        if (_animators.TryGetValue(entity, out AnimatorEntry? entry))
        {
            entry.Playing = false;
            entry.BlendRemainingSeconds = 0.0f;
        }
    }

    public void Step(float deltaSeconds)
    {
        if (!float.IsFinite(deltaSeconds) || deltaSeconds < 0.0f)
            throw new ArgumentOutOfRangeException(nameof(deltaSeconds));
        foreach (AnimatorEntry entry in _animators.Values)
        {
            if (!entry.Playing) continue;
            entry.TimeSeconds += deltaSeconds * entry.Speed;
            if (entry.BlendRemainingSeconds > 0.0f)
                entry.BlendRemainingSeconds = MathF.Max(0.0f, entry.BlendRemainingSeconds - deltaSeconds);
            if (entry.Looping && entry.DurationSeconds > 0.0f)
            {
                float wrapped = entry.TimeSeconds % entry.DurationSeconds;
                entry.TimeSeconds = wrapped < 0.0f ? wrapped + entry.DurationSeconds : wrapped;
            }
            else if (!entry.Looping && entry.TimeSeconds >= entry.DurationSeconds)
            {
                entry.TimeSeconds = entry.DurationSeconds;
                entry.Playing = false;
            }
        }
    }

    public AnimationState GetState(EntityGuid entity)
    {
        if (!_animators.TryGetValue(entity, out AnimatorEntry? entry))
            return new AnimationState(false, false, 0u, 0.0f, 0.0f, 1.0f);
        return new AnimationState(entry.Playing, entry.Looping, entry.ClipIndex, entry.TimeSeconds, entry.DurationSeconds, entry.Speed);
    }
}
