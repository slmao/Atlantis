using System;
using System.Collections.Generic;
using System.Numerics;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

// Pure-runtime declarative host that binds scene-persisted VfxEmitter components to live IVfxView instances
// without referencing any Authoring assembly (Spec 0314 R1 / ADR 0348 D1-D2).
public sealed class SceneVfxEmitterHost : IDisposable
{
    private readonly record struct ActiveEntry(
        VfxInstanceHandle Instance,
        AssetGuid EffectAsset,
        Vector3 LocalOffset,
        float Scale,
        uint Seed,
        byte Loop,
        byte FollowRotation);

    private readonly Dictionary<EntityGuid, ActiveEntry> _active = new();
    private readonly HashSet<EntityGuid> _seenScratch = new();
    private readonly List<EntityGuid> _removeScratch = new();
    private IVfxView? _lastVfx;
    private bool _disposed;

    public int ActiveBindingCount => _active.Count;

    public bool TryGetInstance(EntityGuid entity, out VfxInstanceHandle handle)
    {
        if (_active.TryGetValue(entity, out ActiveEntry entry))
        {
            handle = entry.Instance;
            return true;
        }
        handle = VfxInstanceHandle.Invalid;
        return false;
    }

    public void Sync(IWorldView world, ComponentStore components, IVfxView vfx, LoadedVfxPackage? package)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(components);
        ArgumentNullException.ThrowIfNull(vfx);
        if (_disposed) return;

        _lastVfx = vfx;
        if (package is null || package.IsDisposed)
        {
            ClearAll(vfx, VfxStopMode.Kill);
            return;
        }

        _seenScratch.Clear();
        components.ForEach((EntityGuid entity, ref VfxEmitter emitter) =>
        {
            if (emitter.Enabled == 0 || emitter.AutoPlay == 0 || emitter.EffectAsset.IsNil)
                return;
            if (!world.Exists(entity) || !world.IsActive(entity))
                return;

            float scale = float.IsFinite(emitter.Scale) && emitter.Scale > 0.0f ? emitter.Scale : 1.0f;
            _seenScratch.Add(entity);

            if (_active.TryGetValue(entity, out ActiveEntry existing))
            {
                if (existing.EffectAsset == emitter.EffectAsset &&
                    existing.LocalOffset == emitter.LocalOffset &&
                    existing.Scale == scale &&
                    existing.Seed == emitter.Seed &&
                    existing.Loop == emitter.Loop &&
                    existing.FollowRotation == emitter.FollowRotation)
                {
                    return;
                }
                StopAndDetach(vfx, existing.Instance, VfxStopMode.Drain);
                _active.Remove(entity);
            }

            uint? seed = emitter.Seed != 0u ? emitter.Seed : null;
            VfxInstanceHandle inst = package.PlayAttached(
                emitter.EffectAsset,
                entity,
                emitter.LocalOffset,
                scale,
                looping: emitter.Loop != 0,
                followRotation: emitter.FollowRotation != 0,
                autoDrainOnDestroy: true,
                seed: seed);
            if (inst.IsValid)
            {
                _active[entity] = new ActiveEntry(
                    inst, emitter.EffectAsset, emitter.LocalOffset, scale, emitter.Seed, emitter.Loop, emitter.FollowRotation);
            }
        });

        _removeScratch.Clear();
        foreach (EntityGuid entity in _active.Keys)
        {
            if (!_seenScratch.Contains(entity))
                _removeScratch.Add(entity);
        }
        for (int i = 0; i < _removeScratch.Count; ++i)
        {
            EntityGuid entity = _removeScratch[i];
            if (_active.Remove(entity, out ActiveEntry stale))
            {
                StopAndDetach(vfx, stale.Instance, VfxStopMode.Drain);
            }
        }
    }

    // Manually triggers a VfxEmitter attached to `entity` (useful for AutoPlay == 0 or one-shot replays).
    public VfxInstanceHandle Trigger(
        EntityGuid entity,
        IWorldView world,
        ComponentStore components,
        IVfxView vfx,
        LoadedVfxPackage? package)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(components);
        ArgumentNullException.ThrowIfNull(vfx);
        if (_disposed || package is null || package.IsDisposed) return VfxInstanceHandle.Invalid;
        if (!world.Exists(entity) || !components.TryGet(entity, out VfxEmitter emitter))
            return VfxInstanceHandle.Invalid;
        if (emitter.Enabled == 0 || emitter.EffectAsset.IsNil)
            return VfxInstanceHandle.Invalid;

        _lastVfx = vfx;
        float scale = float.IsFinite(emitter.Scale) && emitter.Scale > 0.0f ? emitter.Scale : 1.0f;
        uint? seed = emitter.Seed != 0u ? emitter.Seed : null;

        if (_active.Remove(entity, out ActiveEntry prev))
        {
            StopAndDetach(vfx, prev.Instance, VfxStopMode.Drain);
        }

        VfxInstanceHandle inst = package.PlayAttached(
            emitter.EffectAsset,
            entity,
            emitter.LocalOffset,
            scale,
            looping: emitter.Loop != 0,
            followRotation: emitter.FollowRotation != 0,
            autoDrainOnDestroy: true,
            seed: seed);
        if (inst.IsValid)
        {
            _active[entity] = new ActiveEntry(
                inst, emitter.EffectAsset, emitter.LocalOffset, scale, emitter.Seed, emitter.Loop, emitter.FollowRotation);
        }
        return inst;
    }

    public void ClearAll(IVfxView? vfx = null, VfxStopMode mode = VfxStopMode.Kill)
    {
        IVfxView? target = vfx ?? _lastVfx;
        if (target is not null)
        {
            foreach (ActiveEntry entry in _active.Values)
            {
                StopAndDetach(target, entry.Instance, mode);
            }
        }
        _active.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ClearAll(_lastVfx, VfxStopMode.Kill);
        _lastVfx = null;
    }

    private static void StopAndDetach(IVfxView vfx, VfxInstanceHandle instance, VfxStopMode mode)
    {
        if (!instance.IsValid) return;
        vfx.DetachFromEntity(instance);
        vfx.Stop(instance, mode);
    }
}
