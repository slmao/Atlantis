using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

// Marks a pure-value unmanaged partial struct for compile-time Atlantis.Engine.Generators validation and schema emission (Spec 0208 R1).
[AttributeUsage(AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class AtlantisComponentAttribute : Attribute
{
}

public enum ComponentFieldKind : byte
{
    Int8 = 0,
    UInt8,
    Int16,
    UInt16,
    Int32,
    UInt32,
    Int64,
    UInt64,
    Float32,
    Float64,
    Vector2,
    Vector3,
    Vector4,
    Quaternion,
    EntityGuid,
    AssetGuid,
    Struct,
}

public readonly record struct ComponentFieldSpec(string Name, ComponentFieldKind Kind, int SizeBytes, int AlignmentBytes);

public readonly record struct ComponentFieldDescriptor(
    string Name,
    ComponentFieldKind Kind,
    int OffsetBytes,
    int SizeBytes,
    int AlignmentBytes);

// Reflection-free C11/C++ ABI-compatible layout descriptor emitted by Atlantis.Engine.Generators (Spec 0208 R1).
public sealed class ComponentLayoutDescriptor
{
    public ComponentLayoutDescriptor(
        string typeName,
        ulong typeId,
        int sizeBytes,
        int alignmentBytes,
        IReadOnlyList<ComponentFieldDescriptor> fields)
    {
        if (string.IsNullOrWhiteSpace(typeName)) throw new ArgumentException("typeName is required.", nameof(typeName));
        if (sizeBytes <= 0) throw new ArgumentOutOfRangeException(nameof(sizeBytes));
        if (alignmentBytes <= 0) throw new ArgumentOutOfRangeException(nameof(alignmentBytes));
        TypeName = typeName;
        TypeId = typeId;
        SizeBytes = sizeBytes;
        AlignmentBytes = alignmentBytes;
        Fields = fields ?? Array.Empty<ComponentFieldDescriptor>();
    }

    public string TypeName { get; }
    public ulong TypeId { get; }
    public int SizeBytes { get; }
    public int AlignmentBytes { get; }
    public IReadOnlyList<ComponentFieldDescriptor> Fields { get; }
}

// C11 natural-alignment layout calculation, CLR parity verification, and static atlantis.gameplay_schema/1 export (Spec 0208 R1).
public static class ComponentLayout
{
    public const string SchemaId = "atlantis.gameplay_schema/1";

    public static ulong ComputeTypeId(string fullTypeName)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong hash = offsetBasis;
        for (int i = 0; i < fullTypeName.Length; ++i)
        {
            hash ^= (byte)fullTypeName[i];
            hash *= prime;
        }
        return hash;
    }

    public static ComponentLayoutDescriptor ComputeC11Layout(string fullTypeName, ReadOnlySpan<ComponentFieldSpec> specs)
    {
        if (specs.Length == 0)
            throw new ArgumentException("Component must contain at least one field.", nameof(specs));

        var fields = new ComponentFieldDescriptor[specs.Length];
        int offset = 0;
        int maxAlign = 1;
        for (int i = 0; i < specs.Length; ++i)
        {
            ComponentFieldSpec spec = specs[i];
            if (spec.SizeBytes <= 0 || spec.AlignmentBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(specs), $"Invalid size/alignment for field '{spec.Name}'.");
            offset = AlignUp(offset, spec.AlignmentBytes);
            fields[i] = new ComponentFieldDescriptor(spec.Name, spec.Kind, offset, spec.SizeBytes, spec.AlignmentBytes);
            offset += spec.SizeBytes;
            if (spec.AlignmentBytes > maxAlign) maxAlign = spec.AlignmentBytes;
        }
        int totalSize = AlignUp(offset, maxAlign);
        return new ComponentLayoutDescriptor(fullTypeName, ComputeTypeId(fullTypeName), totalSize, maxAlign, fields);
    }

    // Verifies CLR Sequential layout matches exact C11/C++ size and per-field byte offsets with zero raw pointers.
    public static void VerifyLayout<T>(ComponentLayoutDescriptor expected) where T : unmanaged
    {
        int actualSize = Unsafe.SizeOf<T>();
        if (actualSize != expected.SizeBytes)
        {
            throw new InvalidOperationException(
                $"Component layout size mismatch for {expected.TypeName}: CLR={actualSize} bytes, expected C11={expected.SizeBytes} bytes.");
        }

        for (int i = 0; i < expected.Fields.Count; ++i)
        {
            ComponentFieldDescriptor f = expected.Fields[i];
            int actualOffset = (int)Marshal.OffsetOf<T>(f.Name);
            if (actualOffset != f.OffsetBytes)
            {
                throw new InvalidOperationException(
                    $"Component field offset mismatch for {expected.TypeName}.{f.Name}: CLR={actualOffset}, expected C11={f.OffsetBytes}.");
            }
        }
    }

    public static void VerifyFieldOffset(string typeName, string fieldName, int actualOffset, int expectedOffset)
    {
        if (actualOffset != expectedOffset)
        {
            throw new InvalidOperationException(
                $"Component field offset mismatch for {typeName}.{fieldName}: CLR={actualOffset}, expected C11={expectedOffset}.");
        }
    }

    public static string ExportGameplaySchemaJson(IReadOnlyList<ComponentLayoutDescriptor> layouts)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("schema", SchemaId);
            w.WriteStartArray("components");
            for (int i = 0; i < layouts.Count; ++i)
            {
                ComponentLayoutDescriptor c = layouts[i];
                w.WriteStartObject();
                w.WriteString("name", c.TypeName);
                w.WriteString("typeId", $"0x{c.TypeId:x16}");
                w.WriteNumber("sizeBytes", c.SizeBytes);
                w.WriteNumber("alignmentBytes", c.AlignmentBytes);
                w.WriteStartArray("fields");
                for (int j = 0; j < c.Fields.Count; ++j)
                {
                    ComponentFieldDescriptor f = c.Fields[j];
                    w.WriteStartObject();
                    w.WriteString("name", f.Name);
                    w.WriteString("kind", f.Kind.ToString());
                    w.WriteNumber("offsetBytes", f.OffsetBytes);
                    w.WriteNumber("sizeBytes", f.SizeBytes);
                    w.WriteNumber("alignmentBytes", f.AlignmentBytes);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    private static int AlignUp(int value, int alignment) => (value + (alignment - 1)) & ~(alignment - 1);
}

public delegate void ComponentVisitor<T>(EntityGuid entity, ref T component) where T : unmanaged;
public delegate void ComponentVisitor<T1, T2>(EntityGuid entity, ref T1 c1, ref T2 c2) where T1 : unmanaged where T2 : unmanaged;
public delegate void ComponentVisitor<T1, T2, T3>(EntityGuid entity, ref T1 c1, ref T2 c2, ref T3 c3) where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged;
public delegate void ComponentVisitor<T1, T2, T3, T4>(EntityGuid entity, ref T1 c1, ref T2 c2, ref T3 c3, ref T4 c4) where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged where T4 : unmanaged;

// Sparse-set unmanaged per-entity component storage with O(1) slot joins and zero boxing/reflection (Specs 0208/0229).
public sealed partial class ComponentStore
{
    private static int s_nextPoolTypeId;

    private static class PoolTypeId<T> where T : unmanaged
    {
        public static readonly int Id = Interlocked.Increment(ref s_nextPoolTypeId) - 1;
    }

    private IPool?[] _poolsById = new IPool?[16];
    private List<IPool> _poolList = new();
    private Dictionary<EntityGuid, int> _entitySlots = new();
    private int[] _slotRefCounts = new int[16];
    private int[] _freeSlots = new int[16];
    private int _freeSlotCount;
    private int _nextSlot;

    public void Set<T>(EntityGuid entity, in T value) where T : unmanaged
    {
        Pool<T> pool = GetOrCreatePool<T>();
        if (!_entitySlots.TryGetValue(entity, out int slot))
            slot = AllocateSlot(entity);
        if (pool.Set(slot, entity, in value))
            _slotRefCounts[slot]++;
    }

    public bool TryGet<T>(EntityGuid entity, out T value) where T : unmanaged
    {
        if (TryGetPool<T>(out Pool<T>? pool) && _entitySlots.TryGetValue(entity, out int slot))
            return pool!.TryGet(slot, out value);
        value = default;
        return false;
    }

    // Returns a direct mutable reference to an existing component or throws KeyNotFoundException (Spec 0229 R1).
    public ref T GetRef<T>(EntityGuid entity) where T : unmanaged
    {
        if (TryGetPool<T>(out Pool<T>? pool) && _entitySlots.TryGetValue(entity, out int slot))
        {
            int idx = pool!.GetDenseIndex(slot);
            if (idx >= 0) return ref pool._values[idx];
        }
        throw new KeyNotFoundException($"Entity '{entity}' does not have component '{typeof(T).FullName}'.");
    }

    public bool Has<T>(EntityGuid entity) where T : unmanaged =>
        TryGetPool<T>(out Pool<T>? pool) && _entitySlots.TryGetValue(entity, out int slot) && pool!.GetDenseIndex(slot) >= 0;

    public bool Remove<T>(EntityGuid entity) where T : unmanaged
    {
        if (!TryGetPool<T>(out Pool<T>? pool) || !_entitySlots.TryGetValue(entity, out int slot))
            return false;
        if (!pool!.Remove(slot)) return false;
        if (--_slotRefCounts[slot] == 0)
        {
            _entitySlots.Remove(entity);
            ReleaseSlot(slot);
        }
        return true;
    }

    public void RemoveAll(EntityGuid entity)
    {
        if (!_entitySlots.Remove(entity, out int slot)) return;
        for (int i = 0; i < _poolList.Count; ++i) _poolList[i].RemoveSlot(slot);
        _slotRefCounts[slot] = 0;
        ReleaseSlot(slot);
    }

    public int Count<T>() where T : unmanaged =>
        TryGetPool<T>(out Pool<T>? pool) ? pool!._count : 0;

    public void ForEach<T>(ComponentVisitor<T> visitor) where T : unmanaged
    {
        if (TryGetPool<T>(out Pool<T>? pool)) pool!.ForEach(visitor);
    }

    public void Clear()
    {
        for (int i = 0; i < _poolList.Count; ++i) _poolList[i].Clear();
        _entitySlots.Clear();
        Array.Clear(_slotRefCounts, 0, _nextSlot);
        _freeSlotCount = 0;
        _nextSlot = 0;
    }

    // O(1) allocation-free pool swap preserving ComponentStore identity on atomic scene commit (Spec 0218 R4).
    internal void SwapFrom(ComponentStore prepared)
    {
        _poolsById = prepared._poolsById;
        _poolList = prepared._poolList;
        _entitySlots = prepared._entitySlots;
        _slotRefCounts = prepared._slotRefCounts;
        _freeSlots = prepared._freeSlots;
        _freeSlotCount = prepared._freeSlotCount;
        _nextSlot = prepared._nextSlot;
    }

    private int AllocateSlot(EntityGuid entity)
    {
        int slot;
        if (_freeSlotCount > 0)
        {
            slot = _freeSlots[--_freeSlotCount];
        }
        else
        {
            slot = _nextSlot++;
            if (slot == _slotRefCounts.Length)
                Array.Resize(ref _slotRefCounts, _slotRefCounts.Length * 2);
        }
        _slotRefCounts[slot] = 0;
        _entitySlots[entity] = slot;
        return slot;
    }

    private void ReleaseSlot(int slot)
    {
        if (_freeSlotCount == _freeSlots.Length)
            Array.Resize(ref _freeSlots, _freeSlots.Length * 2);
        _freeSlots[_freeSlotCount++] = slot;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Pool<T> GetOrCreatePool<T>() where T : unmanaged
    {
        int id = PoolTypeId<T>.Id;
        if (id >= _poolsById.Length)
        {
            int next = _poolsById.Length;
            while (next <= id) next *= 2;
            Array.Resize(ref _poolsById, next);
        }
        IPool? existing = _poolsById[id];
        if (existing is not null) return (Pool<T>)existing;
        var created = new Pool<T>();
        _poolsById[id] = created;
        _poolList.Add(created);
        return created;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetPool<T>(out Pool<T>? pool) where T : unmanaged
    {
        int id = PoolTypeId<T>.Id;
        if ((uint)id < (uint)_poolsById.Length)
        {
            IPool? existing = _poolsById[id];
            if (existing is not null)
            {
                pool = (Pool<T>)existing;
                return true;
            }
        }
        pool = null;
        return false;
    }

    private interface IPool
    {
        void RemoveSlot(int slot);
        void Clear();
    }

    internal sealed class Pool<T> : IPool where T : unmanaged
    {
        internal int[] _sparse = Array.Empty<int>();
        internal int[] _denseSlots = new int[8];
        internal EntityGuid[] _denseEntities = new EntityGuid[8];
        internal T[] _values = new T[8];
        internal int _count;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int GetDenseIndex(int slot) => (uint)slot < (uint)_sparse.Length ? _sparse[slot] : -1;

        public bool Set(int slot, EntityGuid entity, in T value)
        {
            if ((uint)slot < (uint)_sparse.Length)
            {
                int existing = _sparse[slot];
                if (existing >= 0)
                {
                    _values[existing] = value;
                    return false;
                }
            }
            else
            {
                int oldLen = _sparse.Length;
                int next = oldLen == 0 ? 16 : oldLen * 2;
                while (next <= slot) next *= 2;
                Array.Resize(ref _sparse, next);
                Array.Fill(_sparse, -1, oldLen, next - oldLen);
            }

            if (_count == _values.Length)
            {
                int next = _values.Length * 2;
                Array.Resize(ref _denseSlots, next);
                Array.Resize(ref _denseEntities, next);
                Array.Resize(ref _values, next);
            }
            _denseSlots[_count] = slot;
            _denseEntities[_count] = entity;
            _values[_count] = value;
            _sparse[slot] = _count;
            _count++;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGet(int slot, out T value)
        {
            int idx = GetDenseIndex(slot);
            if (idx >= 0)
            {
                value = _values[idx];
                return true;
            }
            value = default;
            return false;
        }

        public bool Remove(int slot)
        {
            if ((uint)slot >= (uint)_sparse.Length) return false;
            int idx = _sparse[slot];
            if (idx < 0) return false;
            _sparse[slot] = -1;
            int last = _count - 1;
            if (idx != last)
            {
                int movedSlot = _denseSlots[last];
                _denseSlots[idx] = movedSlot;
                _denseEntities[idx] = _denseEntities[last];
                _values[idx] = _values[last];
                _sparse[movedSlot] = idx;
            }
            _count = last;
            return true;
        }

        public void ForEach(ComponentVisitor<T> visitor)
        {
            for (int i = 0; i < _count; ++i) visitor(_denseEntities[i], ref _values[i]);
        }

        public void RemoveSlot(int slot) => _ = Remove(slot);

        public void Clear()
        {
            for (int i = 0; i < _count; ++i) _sparse[_denseSlots[i]] = -1;
            _count = 0;
        }
    }
}
