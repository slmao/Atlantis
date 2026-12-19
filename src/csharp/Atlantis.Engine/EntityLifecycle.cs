using System;
using System.Collections.Generic;
using System.Numerics;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

// Pure-value generation-checked entity reference preventing stale-handle mutation (Spec 0219 R3, ADR 0260).
public readonly record struct EntityRef(EntityGuid Guid, ulong Generation)
{
    public bool IsValid => !Guid.IsNil && Generation != 0UL;
}

// Deterministic FIFO deferred structural command surface flushed at safe phase boundaries (Spec 0219 R3/R4).
public interface IEntityCommands
{
    EntityGuid Spawn(
        TransformData transform,
        AssetGuid? meshAsset = null,
        AssetGuid? materialAsset = null,
        bool active = true);

    EntityGuid Spawn(
        EntityGuid explicitGuid,
        TransformData transform,
        AssetGuid? meshAsset = null,
        AssetGuid? materialAsset = null,
        bool active = true);

    void Destroy(EntityGuid entity);
    void Destroy(EntityRef entity);
    void SetActive(EntityGuid entity, bool active);
    void SetActive(EntityRef entity, bool active);
    void SetComponent<T>(EntityGuid entity, in T value) where T : unmanaged;
    void RemoveComponent<T>(EntityGuid entity) where T : unmanaged;
}

internal interface IEntityLifecycleBackend
{
    bool Exists(EntityGuid entity);
    bool TrySpawn(EntityGuid entity, in TransformData transform, AssetGuid? meshAsset, AssetGuid? materialAsset, bool active);
    bool TrySetActive(EntityGuid entity, bool active, ulong expectedGeneration);
    bool TryDestroy(EntityGuid entity, ulong expectedGeneration);
}

// Zero-boxing FIFO deferred command queue with zero allocations on steady ticks when empty (Spec 0219 R4).
internal sealed class EntityCommandBuffer : IEntityCommands
{
    private readonly List<CommandEntry> _commands = new(16);
    private readonly Dictionary<Type, IComponentCommandQueue> _componentQueues = new();
    private readonly List<IComponentCommandQueue> _componentQueueList = new();
    private ulong _nextSpawnSequence = 1UL;

    public bool IsEmpty => _commands.Count == 0;

    public EntityGuid Spawn(
        TransformData transform,
        AssetGuid? meshAsset = null,
        AssetGuid? materialAsset = null,
        bool active = true)
    {
        EntityGuid generated = MakeSpawnGuid(_nextSpawnSequence++);
        return Spawn(generated, transform, meshAsset, materialAsset, active);
    }

    public EntityGuid Spawn(
        EntityGuid explicitGuid,
        TransformData transform,
        AssetGuid? meshAsset = null,
        AssetGuid? materialAsset = null,
        bool active = true)
    {
        if (explicitGuid.IsNil)
            throw new ArgumentException("Spawn entity GUID must be non-nil.", nameof(explicitGuid));
        if (!IsFinite(transform.Position) || !IsFinite(transform.EulerAnglesRadians) || !IsFinite(transform.Scale))
            throw new ArgumentException("Spawn transform must contain finite values.", nameof(transform));
        if (!meshAsset.HasValue && materialAsset.HasValue)
            throw new ArgumentException("materialAsset requires a non-null meshAsset.", nameof(materialAsset));
        if (meshAsset.HasValue && meshAsset.Value.IsNil)
            throw new ArgumentException("meshAsset must be non-nil when provided.", nameof(meshAsset));
        if (materialAsset.HasValue && materialAsset.Value.IsNil)
            throw new ArgumentException("materialAsset must be non-nil when provided.", nameof(materialAsset));

        _commands.Add(new CommandEntry
        {
            Kind = CommandKind.Spawn,
            Entity = explicitGuid,
            Transform = transform,
            HasMesh = meshAsset.HasValue,
            HasMaterial = materialAsset.HasValue,
            MeshAsset = meshAsset.GetValueOrDefault(),
            MaterialAsset = materialAsset.GetValueOrDefault(),
            Active = active,
        });
        return explicitGuid;
    }

    public void Destroy(EntityGuid entity)
    {
        if (entity.IsNil) return;
        _commands.Add(new CommandEntry { Kind = CommandKind.Destroy, Entity = entity, ExpectedGeneration = 0UL });
    }

    public void Destroy(EntityRef entity)
    {
        if (!entity.IsValid) return;
        _commands.Add(new CommandEntry { Kind = CommandKind.Destroy, Entity = entity.Guid, ExpectedGeneration = entity.Generation });
    }

    public void SetActive(EntityGuid entity, bool active)
    {
        if (entity.IsNil) return;
        _commands.Add(new CommandEntry { Kind = CommandKind.SetActive, Entity = entity, Active = active, ExpectedGeneration = 0UL });
    }

    public void SetActive(EntityRef entity, bool active)
    {
        if (!entity.IsValid) return;
        _commands.Add(new CommandEntry { Kind = CommandKind.SetActive, Entity = entity.Guid, Active = active, ExpectedGeneration = entity.Generation });
    }

    public void SetComponent<T>(EntityGuid entity, in T value) where T : unmanaged
    {
        if (entity.IsNil) return;
        TypedComponentQueue<T> queue = GetOrCreateQueue<T>();
        int idx = queue.Enqueue(in value);
        _commands.Add(new CommandEntry
        {
            Kind = CommandKind.SetComponent,
            Entity = entity,
            ComponentQueue = queue,
            ComponentIndex = idx,
        });
    }

    public void RemoveComponent<T>(EntityGuid entity) where T : unmanaged
    {
        if (entity.IsNil) return;
        TypedComponentQueue<T> queue = GetOrCreateQueue<T>();
        _commands.Add(new CommandEntry
        {
            Kind = CommandKind.RemoveComponent,
            Entity = entity,
            ComponentQueue = queue,
        });
    }

    public void Flush(IEntityLifecycleBackend backend, ComponentStore components)
    {
        int count = _commands.Count;
        if (count == 0) return;
        try
        {
            for (int i = 0; i < count; ++i)
            {
                CommandEntry cmd = _commands[i];
                switch (cmd.Kind)
                {
                    case CommandKind.Spawn:
                        _ = backend.TrySpawn(
                            cmd.Entity,
                            in cmd.Transform,
                            cmd.HasMesh ? cmd.MeshAsset : null,
                            cmd.HasMaterial ? cmd.MaterialAsset : null,
                            cmd.Active);
                        break;
                    case CommandKind.SetActive:
                        _ = backend.TrySetActive(cmd.Entity, cmd.Active, cmd.ExpectedGeneration);
                        break;
                    case CommandKind.Destroy:
                        if (backend.TryDestroy(cmd.Entity, cmd.ExpectedGeneration))
                            components.RemoveAll(cmd.Entity);
                        break;
                    case CommandKind.SetComponent:
                        if (backend.Exists(cmd.Entity))
                            cmd.ComponentQueue!.ApplySet(cmd.ComponentIndex, cmd.Entity, components);
                        break;
                    case CommandKind.RemoveComponent:
                        cmd.ComponentQueue!.ApplyRemove(cmd.Entity, components);
                        break;
                }
            }
        }
        finally
        {
            ClearQueued();
        }
    }

    public void ResetForSceneTransition()
    {
        ClearQueued();
        _nextSpawnSequence = 1UL;
    }

    private void ClearQueued()
    {
        _commands.Clear();
        for (int i = 0; i < _componentQueueList.Count; ++i) _componentQueueList[i].Clear();
    }

    private TypedComponentQueue<T> GetOrCreateQueue<T>() where T : unmanaged
    {
        Type key = typeof(T);
        if (_componentQueues.TryGetValue(key, out IComponentCommandQueue? existing))
            return (TypedComponentQueue<T>)existing;
        var created = new TypedComponentQueue<T>();
        _componentQueues[key] = created;
        _componentQueueList.Add(created);
        return created;
    }

    internal static EntityGuid MakeSpawnGuid(ulong sequence)
    {
        Span<byte> bytes = stackalloc byte[16];
        bytes[0] = 0x21;
        bytes[1] = 0x90;
        bytes[2] = 0x00;
        bytes[3] = 0x00;
        bytes[4] = 0x00;
        bytes[5] = 0x00;
        bytes[6] = 0x40;
        bytes[7] = 0x00;
        bytes[8] = 0x80;
        bytes[9] = 0x00;
        bytes[10] = (byte)(sequence >> 40);
        bytes[11] = (byte)(sequence >> 32);
        bytes[12] = (byte)(sequence >> 24);
        bytes[13] = (byte)(sequence >> 16);
        bytes[14] = (byte)(sequence >> 8);
        bytes[15] = (byte)sequence;
        return new EntityGuid(new Guid(bytes, bigEndian: true));
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private enum CommandKind : byte
    {
        Spawn = 0,
        Destroy = 1,
        SetActive = 2,
        SetComponent = 3,
        RemoveComponent = 4,
    }

    private struct CommandEntry
    {
        public CommandKind Kind;
        public EntityGuid Entity;
        public ulong ExpectedGeneration;
        public TransformData Transform;
        public AssetGuid MeshAsset;
        public AssetGuid MaterialAsset;
        public bool HasMesh;
        public bool HasMaterial;
        public bool Active;
        public IComponentCommandQueue? ComponentQueue;
        public int ComponentIndex;
    }

    private interface IComponentCommandQueue
    {
        void ApplySet(int index, EntityGuid entity, ComponentStore components);
        void ApplyRemove(EntityGuid entity, ComponentStore components);
        void Clear();
    }

    private sealed class TypedComponentQueue<T> : IComponentCommandQueue where T : unmanaged
    {
        private T[] _values = new T[8];
        private int _count;

        public int Enqueue(in T value)
        {
            if (_count == _values.Length) Array.Resize(ref _values, _values.Length * 2);
            int idx = _count++;
            _values[idx] = value;
            return idx;
        }

        public void ApplySet(int index, EntityGuid entity, ComponentStore components) =>
            components.Set(entity, in _values[index]);

        public void ApplyRemove(EntityGuid entity, ComponentStore components) =>
            _ = components.Remove<T>(entity);

        public void Clear() => _count = 0;
    }
}

// Pure-managed headless IWorldView mirroring RuntimeApplication's generation, active, spawn, and destroy rules (Spec 0219 R3).
public sealed class HeadlessWorldView : IWorldView, IEntityLifecycleBackend
{
    private readonly Dictionary<EntityGuid, EntityState> _entities = new();
    private ulong _nextGeneration = 1UL;

    public int EntityCount => _entities.Count;

    public EntityRef SeedEntity(EntityGuid entity, TransformData transform, bool active = true, bool isActiveCamera = false)
    {
        if (entity.IsNil) throw new ArgumentException("Entity GUID must be non-nil.", nameof(entity));
        if (_entities.TryGetValue(entity, out EntityState existing))
        {
            existing.Transform = transform;
            existing.Active = active;
            existing.IsActiveCamera = isActiveCamera;
            _entities[entity] = existing;
            return new EntityRef(entity, existing.Generation);
        }
        ulong gen = _nextGeneration++;
        _entities[entity] = new EntityState(transform, gen, active, null, null, isActiveCamera);
        return new EntityRef(entity, gen);
    }

    public void ResetForScene() => _entities.Clear();

    public bool Exists(EntityGuid entity) => _entities.ContainsKey(entity);

    public ulong GetGeneration(EntityGuid entity) =>
        _entities.TryGetValue(entity, out EntityState st) ? st.Generation : 0UL;

    public EntityRef GetRef(EntityGuid entity) => new(entity, GetGeneration(entity));

    public bool IsAlive(EntityRef entity) =>
        entity.IsValid && _entities.TryGetValue(entity.Guid, out EntityState st) && st.Generation == entity.Generation;

    public bool IsActive(EntityGuid entity) =>
        _entities.TryGetValue(entity, out EntityState st) && st.Active;

    public bool IsActive(EntityRef entity) =>
        entity.IsValid && _entities.TryGetValue(entity.Guid, out EntityState st) && st.Generation == entity.Generation && st.Active;

    public TransformData GetTransform(EntityGuid entity)
    {
        if (!_entities.TryGetValue(entity, out EntityState st))
            throw new KeyNotFoundException($"Entity '{entity}' does not exist in HeadlessWorldView.");
        return st.Transform;
    }

    public void SetTransform(EntityGuid entity, TransformData transform)
    {
        if (_entities.TryGetValue(entity, out EntityState st))
        {
            st.Transform = transform;
            _entities[entity] = st;
            return;
        }
        _entities[entity] = new EntityState(transform, _nextGeneration++, true, null, null, false);
    }

    public bool TryGetRenderableAssets(EntityGuid entity, out AssetGuid? meshAsset, out AssetGuid? materialAsset)
    {
        if (_entities.TryGetValue(entity, out EntityState st))
        {
            meshAsset = st.MeshAsset;
            materialAsset = st.MaterialAsset;
            return true;
        }
        meshAsset = null;
        materialAsset = null;
        return false;
    }

    bool IEntityLifecycleBackend.TrySpawn(
        EntityGuid entity, in TransformData transform, AssetGuid? meshAsset, AssetGuid? materialAsset, bool active)
    {
        if (entity.IsNil || _entities.ContainsKey(entity)) return false;
        _entities[entity] = new EntityState(transform, _nextGeneration++, active, meshAsset, materialAsset, false);
        return true;
    }

    bool IEntityLifecycleBackend.TrySetActive(EntityGuid entity, bool active, ulong expectedGeneration)
    {
        if (!_entities.TryGetValue(entity, out EntityState st)) return false;
        if (expectedGeneration != 0UL && st.Generation != expectedGeneration) return false;
        st.Active = active;
        _entities[entity] = st;
        return true;
    }

    bool IEntityLifecycleBackend.TryDestroy(EntityGuid entity, ulong expectedGeneration)
    {
        if (!_entities.TryGetValue(entity, out EntityState st)) return false;
        if (expectedGeneration != 0UL && st.Generation != expectedGeneration) return false;
        if (st.IsActiveCamera) return false;
        return _entities.Remove(entity);
    }

    private struct EntityState
    {
        public TransformData Transform;
        public ulong Generation;
        public bool Active;
        public AssetGuid? MeshAsset;
        public AssetGuid? MaterialAsset;
        public bool IsActiveCamera;

        public EntityState(TransformData transform, ulong generation, bool active, AssetGuid? meshAsset, AssetGuid? materialAsset, bool isActiveCamera)
        {
            Transform = transform;
            Generation = generation;
            Active = active;
            MeshAsset = meshAsset;
            MaterialAsset = materialAsset;
            IsActiveCamera = isActiveCamera;
        }
    }
}

// Adapter allowing legacy custom IWorldView mocks to work seamlessly with EntityCommandBuffer.
internal sealed class FallbackWorldLifecycleBackend : IEntityLifecycleBackend
{
    private readonly IWorldView _world;
    public FallbackWorldLifecycleBackend(IWorldView world) => _world = world;
    public bool Exists(EntityGuid entity) => _world.Exists(entity);

    public bool TrySpawn(EntityGuid entity, in TransformData transform, AssetGuid? meshAsset, AssetGuid? materialAsset, bool active)
    {
        if (entity.IsNil || _world.Exists(entity)) return false;
        _world.SetTransform(entity, transform);
        return true;
    }

    public bool TrySetActive(EntityGuid entity, bool active, ulong expectedGeneration)
    {
        if (!_world.Exists(entity)) return false;
        if (expectedGeneration != 0UL && _world.GetGeneration(entity) != expectedGeneration) return false;
        return true;
    }

    public bool TryDestroy(EntityGuid entity, ulong expectedGeneration)
    {
        if (!_world.Exists(entity)) return false;
        if (expectedGeneration != 0UL && _world.GetGeneration(entity) != expectedGeneration) return false;
        return true;
    }
}
