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
