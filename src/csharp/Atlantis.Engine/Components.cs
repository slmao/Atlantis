using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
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

// Dense unmanaged per-entity component storage (zero boxing, zero reflection, deterministic order, Spec 0208 R1).
public sealed class ComponentStore
{
    private Dictionary<Type, IPool> _pools = new();
    private List<IPool> _poolList = new();

    public void Set<T>(EntityGuid entity, in T value) where T : unmanaged => GetOrCreatePool<T>().Set(entity, in value);

    public bool TryGet<T>(EntityGuid entity, out T value) where T : unmanaged
    {
        if (TryGetPool<T>(out Pool<T>? pool)) return pool!.TryGet(entity, out value);
        value = default;
        return false;
    }

    public bool Has<T>(EntityGuid entity) where T : unmanaged =>
        TryGetPool<T>(out Pool<T>? pool) && pool!.Has(entity);

    public bool Remove<T>(EntityGuid entity) where T : unmanaged =>
        TryGetPool<T>(out Pool<T>? pool) && pool!.Remove(entity);

    public void RemoveAll(EntityGuid entity)
    {
        for (int i = 0; i < _poolList.Count; ++i) _poolList[i].RemoveEntity(entity);
    }

    public int Count<T>() where T : unmanaged =>
        TryGetPool<T>(out Pool<T>? pool) ? pool!.Count : 0;

    public void ForEach<T>(ComponentVisitor<T> visitor) where T : unmanaged
    {
        if (TryGetPool<T>(out Pool<T>? pool)) pool!.ForEach(visitor);
    }

    public void Clear()
    {
        for (int i = 0; i < _poolList.Count; ++i) _poolList[i].Clear();
    }

    // O(1) allocation-free pool swap preserving ComponentStore identity on atomic scene commit (Spec 0218 R4).
    internal void SwapFrom(ComponentStore prepared)
    {
        _pools = prepared._pools;
        _poolList = prepared._poolList;
    }

    private Pool<T> GetOrCreatePool<T>() where T : unmanaged
    {
        Type key = typeof(T);
        if (_pools.TryGetValue(key, out IPool? existing)) return (Pool<T>)existing;
        var created = new Pool<T>();
        _pools[key] = created;
        _poolList.Add(created);
        return created;
    }

    private bool TryGetPool<T>(out Pool<T>? pool) where T : unmanaged
    {
        if (_pools.TryGetValue(typeof(T), out IPool? existing))
        {
            pool = (Pool<T>)existing;
            return true;
        }
        pool = null;
        return false;
    }

    private interface IPool
    {
        void RemoveEntity(EntityGuid entity);
        void Clear();
    }

    private sealed class Pool<T> : IPool where T : unmanaged
    {
        private readonly Dictionary<EntityGuid, int> _indexByEntity = new();
        private EntityGuid[] _entities = new EntityGuid[8];
        private T[] _values = new T[8];
        private int _count;

        public int Count => _count;

        public void Set(EntityGuid entity, in T value)
        {
            if (_indexByEntity.TryGetValue(entity, out int idx))
            {
                _values[idx] = value;
                return;
            }
            if (_count == _values.Length)
            {
                int next = _values.Length * 2;
                Array.Resize(ref _entities, next);
                Array.Resize(ref _values, next);
            }
            _entities[_count] = entity;
            _values[_count] = value;
            _indexByEntity[entity] = _count;
            _count++;
        }

        public bool TryGet(EntityGuid entity, out T value)
        {
            if (_indexByEntity.TryGetValue(entity, out int idx))
            {
                value = _values[idx];
                return true;
            }
            value = default;
            return false;
        }

        public bool Has(EntityGuid entity) => _indexByEntity.ContainsKey(entity);

        public bool Remove(EntityGuid entity)
        {
            if (!_indexByEntity.Remove(entity, out int idx)) return false;
            int last = _count - 1;
            if (idx != last)
            {
                EntityGuid moved = _entities[last];
                _entities[idx] = moved;
                _values[idx] = _values[last];
                _indexByEntity[moved] = idx;
            }
            _count = last;
            return true;
        }

        public void ForEach(ComponentVisitor<T> visitor)
        {
            for (int i = 0; i < _count; ++i) visitor(_entities[i], ref _values[i]);
        }

        public void RemoveEntity(EntityGuid entity) => _ = Remove(entity);

        public void Clear()
        {
            _indexByEntity.Clear();
            _count = 0;
        }
    }
}
