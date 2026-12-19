using System;
using System.Collections.Generic;
using System.Numerics;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

// Deterministic pure-managed static collision, query, and Enter/Stay/Exit trigger world (Spec 0208 R3).
public sealed class PhysicsWorld
{
    private readonly List<StaticCollider> _colliders = new();
    private readonly Dictionary<EntityGuid, int> _colliderIndices = new();
    private readonly List<TriggerVolume> _triggers = new();
    private readonly Dictionary<EntityGuid, int> _triggerIndices = new();
    private readonly Dictionary<EntityGuid, HashSet<EntityGuid>> _actorOverlaps = new();
    private readonly Dictionary<EntityGuid, string> _removedTriggerTags = new();
    private readonly List<EntityGuid> _removedScratch = new();
    private readonly HashSet<EntityGuid> _syncedColliders = new();
    private readonly HashSet<EntityGuid> _syncedTriggers = new();
    private readonly HashSet<EntityGuid> _seenScratch = new();
    private readonly List<EntityGuid> _staleScratch = new();
    private readonly ComponentVisitor<BoxCollider> _collectBoxColliderVisitor;
    private readonly ComponentVisitor<TriggerBox> _collectTriggerBoxVisitor;
    private EntityGuid[] _colliderSyncGuids = new EntityGuid[16];
    private BoxCollider[] _colliderSyncData = new BoxCollider[16];
    private EntityGuid[] _triggerSyncGuids = new EntityGuid[16];
    private TriggerBox[] _triggerSyncData = new TriggerBox[16];
    private TransformData[] _syncTransforms = new TransformData[16];
    private byte[] _syncFlags = new byte[16];
    private int _colliderSyncCount;
    private int _triggerSyncCount;

    public PhysicsWorld()
    {
        _collectBoxColliderVisitor = CollectBoxCollider;
        _collectTriggerBoxVisitor = CollectTriggerBox;
    }

    public IReadOnlyList<StaticCollider> StaticColliders => _colliders;
    public IReadOnlyList<TriggerVolume> Triggers => _triggers;

    public void AddStaticBox(EntityGuid entity, Aabb bounds, uint layerMask = PhysicsLayers.World)
    {
        var collider = new StaticCollider(entity, bounds, layerMask, Enabled: true);
        if (_colliderIndices.TryGetValue(entity, out int idx))
        {
            _colliders[idx] = collider;
            return;
        }
        _colliderIndices[entity] = _colliders.Count;
        _colliders.Add(collider);
    }

    public bool UpdateStaticBox(EntityGuid entity, Aabb bounds)
    {
        if (!_colliderIndices.TryGetValue(entity, out int idx)) return false;
        _colliders[idx] = _colliders[idx] with { Bounds = bounds };
        return true;
    }

    public bool SetStaticColliderEnabled(EntityGuid entity, bool enabled)
    {
        if (!_colliderIndices.TryGetValue(entity, out int idx)) return false;
        _colliders[idx] = _colliders[idx] with { Enabled = enabled };
        return true;
    }

    public bool RemoveStaticCollider(EntityGuid entity)
    {
        if (!_colliderIndices.Remove(entity, out int idx)) return false;
        _colliders.RemoveAt(idx);
        for (int i = idx; i < _colliders.Count; ++i) _colliderIndices[_colliders[i].Entity] = i;
        return true;
    }

    public void AddTriggerBox(EntityGuid entity, Aabb bounds, string tag, uint layerMask = PhysicsLayers.Player)
    {
        string safeTag = tag ?? string.Empty;
        _removedTriggerTags.Remove(entity);
        var volume = new TriggerVolume(entity, bounds, layerMask, safeTag, Enabled: true);
        if (_triggerIndices.TryGetValue(entity, out int idx))
        {
            _triggers[idx] = volume;
            return;
        }
        _triggerIndices[entity] = _triggers.Count;
        _triggers.Add(volume);
    }

    public bool SetTriggerEnabled(EntityGuid entity, bool enabled)
    {
        if (!_triggerIndices.TryGetValue(entity, out int idx)) return false;
        _triggers[idx] = _triggers[idx] with { Enabled = enabled };
        return true;
    }

    public bool RemoveTrigger(EntityGuid entity)
    {
        if (!_triggerIndices.Remove(entity, out int idx)) return false;
        _removedTriggerTags[entity] = _triggers[idx].Tag;
        _triggers.RemoveAt(idx);
        for (int i = idx; i < _triggers.Count; ++i) _triggerIndices[_triggers[i].Entity] = i;
        return true;
    }

    public void Clear()
    {
        _colliders.Clear();
        _colliderIndices.Clear();
        _triggers.Clear();
        _triggerIndices.Clear();
        _actorOverlaps.Clear();
        _removedTriggerTags.Clear();
        _syncedColliders.Clear();
        _syncedTriggers.Clear();
    }

    // Computes tight world-space AABB from TransformData using ADR-0050 Ry*Rx*Rz rotation (Spec 0221 R3).
    public static Aabb ComputeWorldAabb(
        in TransformData transform, Vector3 localCenter, Vector3 localHalfExtents, bool inheritScale, bool inheritRotation)
    {
        Vector3 c = inheritScale ? localCenter * transform.Scale : localCenter;
        Vector3 h = inheritScale ? Vector3.Abs(localHalfExtents * transform.Scale) : Vector3.Abs(localHalfExtents);
        Vector3 e = transform.EulerAnglesRadians;
        if (!inheritRotation || (e.X == 0.0f && e.Y == 0.0f && e.Z == 0.0f))
            return Aabb.FromCenterHalfExtents(transform.Position + c, h);

        float cx = MathF.Cos(e.X), sx = MathF.Sin(e.X);
        float cy = MathF.Cos(e.Y), sy = MathF.Sin(e.Y);
        float cz = MathF.Cos(e.Z), sz = MathF.Sin(e.Z);
        float r00 = cy * cz + sy * sx * sz;
        float r01 = -cy * sz + sy * sx * cz;
        float r02 = sy * cx;
        float r10 = cx * sz;
        float r11 = cx * cz;
        float r12 = -sx;
        float r20 = -sy * cz + cy * sx * sz;
        float r21 = sy * sz + cy * sx * cz;
        float r22 = cy * cx;
        var wc = new Vector3(
            transform.Position.X + r00 * c.X + r01 * c.Y + r02 * c.Z,
            transform.Position.Y + r10 * c.X + r11 * c.Y + r12 * c.Z,
            transform.Position.Z + r20 * c.X + r21 * c.Y + r22 * c.Z);
        var wh = new Vector3(
            MathF.Abs(r00) * h.X + MathF.Abs(r01) * h.Y + MathF.Abs(r02) * h.Z,
            MathF.Abs(r10) * h.X + MathF.Abs(r11) * h.Y + MathF.Abs(r12) * h.Z,
            MathF.Abs(r20) * h.X + MathF.Abs(r21) * h.Y + MathF.Abs(r22) * h.Z);
        return Aabb.FromCenterHalfExtents(wc, wh);
    }

    // Batched zero-allocation sync of BoxCollider and TriggerBox via GetEntityStates (Spec 0221 R3, Spec 0227 R3).
    public void SyncFromScene(IWorldView world, ComponentStore components, Func<uint, string>? resolveTriggerTag = null)
    {
        if (world is null) throw new ArgumentNullException(nameof(world));
        if (components is null) throw new ArgumentNullException(nameof(components));

        // 1. Sync BoxCollider static colliders via one batched GetEntityStates call.
        _colliderSyncCount = 0;
        _seenScratch.Clear();
        components.ForEach(_collectBoxColliderVisitor);

        if (_colliderSyncCount > 0)
        {
            EnsureTransformScratch(_colliderSyncCount);
            world.GetEntityStates(
                _colliderSyncGuids.AsSpan(0, _colliderSyncCount),
                _syncFlags.AsSpan(0, _colliderSyncCount),
                _syncTransforms.AsSpan(0, _colliderSyncCount));
            for (int i = 0; i < _colliderSyncCount; ++i)
            {
                byte flags = _syncFlags[i];
                if ((flags & EntityStateFlags.Exists) == 0) continue;
                EntityGuid entity = _colliderSyncGuids[i];
                BoxCollider c = _colliderSyncData[i];
                Aabb bounds = ComputeWorldAabb(in _syncTransforms[i], c.LocalCenter, c.LocalHalfExtents, c.InheritScale != 0, c.InheritRotation != 0);
                bool enabled = c.Enabled != 0 && (flags & EntityStateFlags.Active) != 0;
                UpsertStaticCollider(entity, bounds, c.LayerMask, enabled);
                _seenScratch.Add(entity);
                _syncedColliders.Add(entity);
            }
        }

        if (_syncedColliders.Count > 0)
        {
            _staleScratch.Clear();
            foreach (EntityGuid prev in _syncedColliders)
            {
                if (!_seenScratch.Contains(prev)) _staleScratch.Add(prev);
            }
            for (int i = 0; i < _staleScratch.Count; ++i)
            {
                EntityGuid gone = _staleScratch[i];
                _syncedColliders.Remove(gone);
                _ = RemoveStaticCollider(gone);
            }
        }

        // 2. Sync TriggerBox trigger volumes via one batched GetEntityStates call.
        _triggerSyncCount = 0;
        _seenScratch.Clear();
        components.ForEach(_collectTriggerBoxVisitor);

        if (_triggerSyncCount > 0)
        {
            EnsureTransformScratch(_triggerSyncCount);
            world.GetEntityStates(
                _triggerSyncGuids.AsSpan(0, _triggerSyncCount),
                _syncFlags.AsSpan(0, _triggerSyncCount),
                _syncTransforms.AsSpan(0, _triggerSyncCount));
            for (int i = 0; i < _triggerSyncCount; ++i)
            {
                byte flags = _syncFlags[i];
                if ((flags & EntityStateFlags.Exists) == 0) continue;
                EntityGuid entity = _triggerSyncGuids[i];
                TriggerBox t = _triggerSyncData[i];
                Aabb bounds = ComputeWorldAabb(in _syncTransforms[i], t.LocalCenter, t.LocalHalfExtents, t.InheritScale != 0, t.InheritRotation != 0);
                bool enabled = t.Enabled != 0 && (flags & EntityStateFlags.Active) != 0;
                string tag = resolveTriggerTag is not null ? (resolveTriggerTag(t.TagId) ?? string.Empty) : string.Empty;
                UpsertTrigger(entity, bounds, tag, t.LayerMask, enabled);
                _seenScratch.Add(entity);
                _syncedTriggers.Add(entity);
            }
        }

        if (_syncedTriggers.Count > 0)
        {
            _staleScratch.Clear();
            foreach (EntityGuid prev in _syncedTriggers)
            {
                if (!_seenScratch.Contains(prev)) _staleScratch.Add(prev);
            }
            for (int i = 0; i < _staleScratch.Count; ++i)
            {
                EntityGuid gone = _staleScratch[i];
                _syncedTriggers.Remove(gone);
                _ = RemoveTrigger(gone);
            }
        }
    }

    private void CollectBoxCollider(EntityGuid entity, ref BoxCollider c)
    {
        if (_colliderSyncCount == _colliderSyncGuids.Length)
        {
            int next = _colliderSyncGuids.Length * 2;
            Array.Resize(ref _colliderSyncGuids, next);
            Array.Resize(ref _colliderSyncData, next);
        }
        _colliderSyncGuids[_colliderSyncCount] = entity;
        _colliderSyncData[_colliderSyncCount] = c;
        _colliderSyncCount++;
    }

    private void CollectTriggerBox(EntityGuid entity, ref TriggerBox t)
    {
        if (_triggerSyncCount == _triggerSyncGuids.Length)
        {
            int next = _triggerSyncGuids.Length * 2;
            Array.Resize(ref _triggerSyncGuids, next);
            Array.Resize(ref _triggerSyncData, next);
        }
        _triggerSyncGuids[_triggerSyncCount] = entity;
        _triggerSyncData[_triggerSyncCount] = t;
        _triggerSyncCount++;
    }

    private void EnsureTransformScratch(int count)
    {
        if (_syncTransforms.Length < count)
        {
            int next = Math.Max(count, _syncTransforms.Length * 2);
            _syncTransforms = new TransformData[next];
            _syncFlags = new byte[next];
        }
    }

    private void UpsertStaticCollider(EntityGuid entity, Aabb bounds, uint layerMask, bool enabled)
    {
        var collider = new StaticCollider(entity, bounds, layerMask, enabled);
        if (_colliderIndices.TryGetValue(entity, out int idx))
        {
            _colliders[idx] = collider;
            return;
        }
        _colliderIndices[entity] = _colliders.Count;
        _colliders.Add(collider);
    }

    private void UpsertTrigger(EntityGuid entity, Aabb bounds, string tag, uint layerMask, bool enabled)
    {
        _removedTriggerTags.Remove(entity);
        var volume = new TriggerVolume(entity, bounds, layerMask, tag, enabled);
        if (_triggerIndices.TryGetValue(entity, out int idx))
        {
            _triggers[idx] = volume;
            return;
        }
        _triggerIndices[entity] = _triggers.Count;
        _triggers.Add(volume);
    }

    public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, uint layerMask, out RaycastHit hit)
    {
        hit = default;
        float dirLenSq = direction.LengthSquared();
        if (dirLenSq < 1e-12f || maxDistance <= 0.0f) return false;
        Vector3 dir = direction / MathF.Sqrt(dirLenSq);

        bool found = false;
        float bestDist = maxDistance;
        for (int i = 0; i < _colliders.Count; ++i)
        {
            StaticCollider c = _colliders[i];
            if (!c.Enabled || (c.LayerMask & layerMask) == 0) continue;
            if (c.Bounds.RayIntersect(origin, dir, bestDist, out float d, out Vector3 n))
            {
                if (!found || d < bestDist)
                {
                    found = true;
                    bestDist = d;
                    hit = new RaycastHit(c.Entity, origin + dir * d, n, d);
                }
            }
        }
        return found;
    }

    public int OverlapBox(in Aabb query, uint layerMask, List<EntityGuid> outHits)
    {
        outHits.Clear();
        for (int i = 0; i < _colliders.Count; ++i)
        {
            StaticCollider c = _colliders[i];
            if (c.Enabled && (c.LayerMask & layerMask) != 0 && query.Intersects(c.Bounds))
                outHits.Add(c.Entity);
        }
        return outHits.Count;
    }

    // Evaluates deterministic Enter/Stay/Exit trigger events for an actor with zero steady-state allocations.
    public int EvaluateTriggers(EntityGuid actorEntity, in Aabb actorBounds, uint actorLayerMask, List<TriggerEvent> outEvents)
    {
        outEvents.Clear();
        if (!_actorOverlaps.TryGetValue(actorEntity, out HashSet<EntityGuid>? active))
        {
            active = new HashSet<EntityGuid>();
            _actorOverlaps[actorEntity] = active;
        }

        if (_removedTriggerTags.Count > 0 && active.Count > 0)
        {
            _removedScratch.Clear();
            foreach (EntityGuid prev in active)
            {
                if (!_triggerIndices.ContainsKey(prev)) _removedScratch.Add(prev);
            }
            for (int i = 0; i < _removedScratch.Count; ++i)
            {
                EntityGuid gone = _removedScratch[i];
                active.Remove(gone);
                string tag = _removedTriggerTags.TryGetValue(gone, out string? saved) ? saved : string.Empty;
                outEvents.Add(new TriggerEvent(gone, actorEntity, tag, TriggerEventKind.Exit));
            }
        }

        for (int i = 0; i < _triggers.Count; ++i)
        {
            TriggerVolume t = _triggers[i];
            bool overlaps = t.Enabled && (t.LayerMask & actorLayerMask) != 0 && actorBounds.Intersects(t.Bounds);
            if (overlaps)
            {
                TriggerEventKind kind = active.Add(t.Entity) ? TriggerEventKind.Enter : TriggerEventKind.Stay;
                outEvents.Add(new TriggerEvent(t.Entity, actorEntity, t.Tag, kind));
            }
            else if (active.Remove(t.Entity))
            {
                outEvents.Add(new TriggerEvent(t.Entity, actorEntity, t.Tag, TriggerEventKind.Exit));
            }
        }

        return outEvents.Count;
    }

    internal bool IntersectsAnyStatic(in Aabb query, uint layerMask)
    {
        for (int i = 0; i < _colliders.Count; ++i)
        {
            StaticCollider c = _colliders[i];
            if (c.Enabled && (c.LayerMask & layerMask) != 0 && query.Intersects(c.Bounds)) return true;
        }
        return false;
    }

    internal int StaticColliderCount => _colliders.Count;
    internal StaticCollider GetStaticCollider(int index) => _colliders[index];
}
