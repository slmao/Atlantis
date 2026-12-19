using System;
using System.Runtime.CompilerServices;
using Atlantis.Gameplay;

namespace Atlantis.Engine;

// Zero-allocation mutable component row views returned by ComponentStore.Query<T1..T4>() (Spec 0229 R1).
public readonly ref struct ComponentRow<T1> where T1 : unmanaged
{
    public readonly EntityGuid Entity;
    public readonly ref T1 Value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ComponentRow(EntityGuid entity, ref T1 value)
    {
        Entity = entity;
        Value = ref value;
    }
}

public readonly ref struct ComponentRow<T1, T2> where T1 : unmanaged where T2 : unmanaged
{
    public readonly EntityGuid Entity;
    public readonly ref T1 First;
    public readonly ref T2 Second;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ComponentRow(EntityGuid entity, ref T1 first, ref T2 second)
    {
        Entity = entity;
        First = ref first;
        Second = ref second;
    }
}

public readonly ref struct ComponentRow<T1, T2, T3> where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged
{
    public readonly EntityGuid Entity;
    public readonly ref T1 First;
    public readonly ref T2 Second;
    public readonly ref T3 Third;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ComponentRow(EntityGuid entity, ref T1 first, ref T2 second, ref T3 third)
    {
        Entity = entity;
        First = ref first;
        Second = ref second;
        Third = ref third;
    }
}

public readonly ref struct ComponentRow<T1, T2, T3, T4>
    where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged where T4 : unmanaged
{
    public readonly EntityGuid Entity;
    public readonly ref T1 First;
    public readonly ref T2 Second;
    public readonly ref T3 Third;
    public readonly ref T4 Fourth;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ComponentRow(EntityGuid entity, ref T1 first, ref T2 second, ref T3 third, ref T4 fourth)
    {
        Entity = entity;
        First = ref first;
        Second = ref second;
        Third = ref third;
        Fourth = ref fourth;
    }
}

internal static class SparseQueryHelpers
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Lookup(int[] sparse, int slot) => (uint)slot < (uint)sparse.Length ? sparse[slot] : -1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsExcluded(int[]? ex1, int[]? ex2, int slot)
    {
        if (ex1 is not null && (uint)slot < (uint)ex1.Length && ex1[slot] >= 0) return true;
        if (ex2 is not null && (uint)slot < (uint)ex2.Length && ex2[slot] >= 0) return true;
        return false;
    }

    public static void AppendExclusion(int[]? current1, int[]? current2, int[]? added, out int[]? next1, out int[]? next2)
    {
        if (added is null)
        {
            next1 = current1;
            next2 = current2;
            return;
        }
        if (current1 is null)
        {
            next1 = added;
            next2 = current2;
            return;
        }
        if (current2 is null)
        {
            next1 = current1;
            next2 = added;
            return;
        }
        throw new NotSupportedException("ComponentQuery supports at most 2 Without<TExclude>() filters.");
    }
}

public readonly ref struct ComponentQuery<T1> where T1 : unmanaged
{
    private readonly ComponentStore _store;
    private readonly ComponentStore.Pool<T1>? _p1;
    private readonly int[]? _ex1;
    private readonly int[]? _ex2;

    internal ComponentQuery(ComponentStore store, ComponentStore.Pool<T1>? p1, int[]? ex1 = null, int[]? ex2 = null)
    {
        _store = store;
        _p1 = p1;
        _ex1 = ex1;
        _ex2 = ex2;
    }

    public ComponentQuery<T1> Without<TExclude>() where TExclude : unmanaged
    {
        int[]? added = _store.TryGetPool<TExclude>(out var ex) ? ex!._sparse : null;
        SparseQueryHelpers.AppendExclusion(_ex1, _ex2, added, out int[]? next1, out int[]? next2);
        return new ComponentQuery<T1>(_store, _p1, next1, next2);
    }

    public Enumerator GetEnumerator() => new(_p1, _ex1, _ex2);

    public ref struct Enumerator
    {
        private readonly int[] _slots;
        private readonly EntityGuid[] _entities;
        private readonly T1[] _v1;
        private readonly int[]? _ex1;
        private readonly int[]? _ex2;
        private readonly int _count;
        private int _i;

        internal Enumerator(ComponentStore.Pool<T1>? p1, int[]? ex1, int[]? ex2)
        {
            _ex1 = ex1;
            _ex2 = ex2;
            _i = -1;
            if (p1 is null || p1._count == 0)
            {
                _slots = Array.Empty<int>();
                _entities = Array.Empty<EntityGuid>();
                _v1 = Array.Empty<T1>();
                _count = 0;
                return;
            }
            _slots = p1._denseSlots;
            _entities = p1._denseEntities;
            _v1 = p1._values;
            _count = p1._count;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            while (++_i < _count)
            {
                if (!SparseQueryHelpers.IsExcluded(_ex1, _ex2, _slots[_i])) return true;
            }
            return false;
        }

        public ComponentRow<T1> Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => new(_entities[_i], ref _v1[_i]);
        }
    }
}

public readonly ref struct ComponentQuery<T1, T2> where T1 : unmanaged where T2 : unmanaged
{
    private readonly ComponentStore _store;
    private readonly ComponentStore.Pool<T1>? _p1;
    private readonly ComponentStore.Pool<T2>? _p2;
    private readonly int[]? _ex1;
    private readonly int[]? _ex2;

    internal ComponentQuery(
        ComponentStore store, ComponentStore.Pool<T1>? p1, ComponentStore.Pool<T2>? p2, int[]? ex1 = null, int[]? ex2 = null)
    {
        _store = store;
        _p1 = p1;
        _p2 = p2;
        _ex1 = ex1;
        _ex2 = ex2;
    }

    public ComponentQuery<T1, T2> Without<TExclude>() where TExclude : unmanaged
    {
        int[]? added = _store.TryGetPool<TExclude>(out var ex) ? ex!._sparse : null;
        SparseQueryHelpers.AppendExclusion(_ex1, _ex2, added, out int[]? next1, out int[]? next2);
        return new ComponentQuery<T1, T2>(_store, _p1, _p2, next1, next2);
    }

    public Enumerator GetEnumerator() => new(_p1, _p2, _ex1, _ex2);

    public ref struct Enumerator
    {
        private readonly int[] _driverSlots;
        private readonly EntityGuid[] _driverEntities;
        private readonly int[] _otherSparse;
        private readonly T1[] _v1;
        private readonly T2[] _v2;
        private readonly int[]? _ex1;
        private readonly int[]? _ex2;
        private readonly int _count;
        private readonly byte _driver;
        private int _i;
        private int _i1;
        private int _i2;

        internal Enumerator(ComponentStore.Pool<T1>? p1, ComponentStore.Pool<T2>? p2, int[]? ex1, int[]? ex2)
        {
            _ex1 = ex1;
            _ex2 = ex2;
            _i = -1;
            _i1 = 0;
            _i2 = 0;
            if (p1 is null || p2 is null || p1._count == 0 || p2._count == 0)
            {
                _driverSlots = Array.Empty<int>();
                _driverEntities = Array.Empty<EntityGuid>();
                _otherSparse = Array.Empty<int>();
                _v1 = Array.Empty<T1>();
                _v2 = Array.Empty<T2>();
                _count = 0;
                _driver = 0;
                return;
            }
            _v1 = p1._values;
            _v2 = p2._values;
            if (p1._count <= p2._count)
            {
                _driver = 0;
                _driverSlots = p1._denseSlots;
                _driverEntities = p1._denseEntities;
                _otherSparse = p2._sparse;
                _count = p1._count;
            }
            else
            {
                _driver = 1;
                _driverSlots = p2._denseSlots;
                _driverEntities = p2._denseEntities;
                _otherSparse = p1._sparse;
                _count = p2._count;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            while (++_i < _count)
            {
                int slot = _driverSlots[_i];
                if (SparseQueryHelpers.IsExcluded(_ex1, _ex2, slot)) continue;
                int other = SparseQueryHelpers.Lookup(_otherSparse, slot);
                if (other < 0) continue;
                if (_driver == 0) { _i1 = _i; _i2 = other; }
                else { _i1 = other; _i2 = _i; }
                return true;
            }
            return false;
        }

        public ComponentRow<T1, T2> Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => new(_driverEntities[_i], ref _v1[_i1], ref _v2[_i2]);
        }
    }
}

public readonly ref struct ComponentQuery<T1, T2, T3>
    where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged
{
    private readonly ComponentStore _store;
    private readonly ComponentStore.Pool<T1>? _p1;
    private readonly ComponentStore.Pool<T2>? _p2;
    private readonly ComponentStore.Pool<T3>? _p3;
    private readonly int[]? _ex1;
    private readonly int[]? _ex2;

    internal ComponentQuery(
        ComponentStore store, ComponentStore.Pool<T1>? p1, ComponentStore.Pool<T2>? p2, ComponentStore.Pool<T3>? p3,
        int[]? ex1 = null, int[]? ex2 = null)
    {
        _store = store;
        _p1 = p1;
        _p2 = p2;
        _p3 = p3;
        _ex1 = ex1;
        _ex2 = ex2;
    }

    public ComponentQuery<T1, T2, T3> Without<TExclude>() where TExclude : unmanaged
    {
        int[]? added = _store.TryGetPool<TExclude>(out var ex) ? ex!._sparse : null;
        SparseQueryHelpers.AppendExclusion(_ex1, _ex2, added, out int[]? next1, out int[]? next2);
        return new ComponentQuery<T1, T2, T3>(_store, _p1, _p2, _p3, next1, next2);
    }

    public Enumerator GetEnumerator() => new(_p1, _p2, _p3, _ex1, _ex2);

    public ref struct Enumerator
    {
        private readonly int[] _driverSlots;
        private readonly EntityGuid[] _driverEntities;
        private readonly int[] _s1;
        private readonly int[] _s2;
        private readonly int[] _s3;
        private readonly T1[] _v1;
        private readonly T2[] _v2;
        private readonly T3[] _v3;
        private readonly int[]? _ex1;
        private readonly int[]? _ex2;
        private readonly int _count;
        private readonly byte _driver;
        private int _i;
        private int _i1;
        private int _i2;
        private int _i3;

        internal Enumerator(
            ComponentStore.Pool<T1>? p1, ComponentStore.Pool<T2>? p2, ComponentStore.Pool<T3>? p3, int[]? ex1, int[]? ex2)
        {
            _ex1 = ex1;
            _ex2 = ex2;
            _i = -1;
            _i1 = _i2 = _i3 = 0;
            if (p1 is null || p2 is null || p3 is null || p1._count == 0 || p2._count == 0 || p3._count == 0)
            {
                _driverSlots = Array.Empty<int>();
                _driverEntities = Array.Empty<EntityGuid>();
                _s1 = _s2 = _s3 = Array.Empty<int>();
                _v1 = Array.Empty<T1>();
                _v2 = Array.Empty<T2>();
                _v3 = Array.Empty<T3>();
                _count = 0;
                _driver = 0;
                return;
            }
            _s1 = p1._sparse;
            _s2 = p2._sparse;
            _s3 = p3._sparse;
            _v1 = p1._values;
            _v2 = p2._values;
            _v3 = p3._values;
            if (p1._count <= p2._count && p1._count <= p3._count)
            {
                _driver = 0;
                _driverSlots = p1._denseSlots;
                _driverEntities = p1._denseEntities;
                _count = p1._count;
            }
            else if (p2._count <= p3._count)
            {
                _driver = 1;
                _driverSlots = p2._denseSlots;
                _driverEntities = p2._denseEntities;
                _count = p2._count;
            }
            else
            {
                _driver = 2;
                _driverSlots = p3._denseSlots;
                _driverEntities = p3._denseEntities;
                _count = p3._count;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            while (++_i < _count)
            {
                int slot = _driverSlots[_i];
                if (SparseQueryHelpers.IsExcluded(_ex1, _ex2, slot)) continue;
                if (_driver == 0)
                {
                    int i2 = SparseQueryHelpers.Lookup(_s2, slot);
                    if (i2 < 0) continue;
                    int i3 = SparseQueryHelpers.Lookup(_s3, slot);
                    if (i3 < 0) continue;
                    _i1 = _i; _i2 = i2; _i3 = i3;
                    return true;
                }
                if (_driver == 1)
                {
                    int i1 = SparseQueryHelpers.Lookup(_s1, slot);
                    if (i1 < 0) continue;
                    int i3 = SparseQueryHelpers.Lookup(_s3, slot);
                    if (i3 < 0) continue;
                    _i1 = i1; _i2 = _i; _i3 = i3;
                    return true;
                }
                else
                {
                    int i1 = SparseQueryHelpers.Lookup(_s1, slot);
                    if (i1 < 0) continue;
                    int i2 = SparseQueryHelpers.Lookup(_s2, slot);
                    if (i2 < 0) continue;
                    _i1 = i1; _i2 = i2; _i3 = _i;
                    return true;
                }
            }
            return false;
        }

        public ComponentRow<T1, T2, T3> Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => new(_driverEntities[_i], ref _v1[_i1], ref _v2[_i2], ref _v3[_i3]);
        }
    }
}

public readonly ref struct ComponentQuery<T1, T2, T3, T4>
    where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged where T4 : unmanaged
{
    private readonly ComponentStore _store;
    private readonly ComponentStore.Pool<T1>? _p1;
    private readonly ComponentStore.Pool<T2>? _p2;
    private readonly ComponentStore.Pool<T3>? _p3;
    private readonly ComponentStore.Pool<T4>? _p4;
    private readonly int[]? _ex1;
    private readonly int[]? _ex2;

    internal ComponentQuery(
        ComponentStore store,
        ComponentStore.Pool<T1>? p1, ComponentStore.Pool<T2>? p2,
        ComponentStore.Pool<T3>? p3, ComponentStore.Pool<T4>? p4,
        int[]? ex1 = null, int[]? ex2 = null)
    {
        _store = store;
        _p1 = p1;
        _p2 = p2;
        _p3 = p3;
        _p4 = p4;
        _ex1 = ex1;
        _ex2 = ex2;
    }

    public ComponentQuery<T1, T2, T3, T4> Without<TExclude>() where TExclude : unmanaged
    {
        int[]? added = _store.TryGetPool<TExclude>(out var ex) ? ex!._sparse : null;
        SparseQueryHelpers.AppendExclusion(_ex1, _ex2, added, out int[]? next1, out int[]? next2);
        return new ComponentQuery<T1, T2, T3, T4>(_store, _p1, _p2, _p3, _p4, next1, next2);
    }

    public Enumerator GetEnumerator() => new(_p1, _p2, _p3, _p4, _ex1, _ex2);

    public ref struct Enumerator
    {
        private readonly int[] _driverSlots;
        private readonly EntityGuid[] _driverEntities;
        private readonly int[] _s1;
        private readonly int[] _s2;
        private readonly int[] _s3;
        private readonly int[] _s4;
        private readonly T1[] _v1;
        private readonly T2[] _v2;
        private readonly T3[] _v3;
        private readonly T4[] _v4;
        private readonly int[]? _ex1;
        private readonly int[]? _ex2;
        private readonly int _count;
        private readonly byte _driver;
        private int _i;
        private int _i1;
        private int _i2;
        private int _i3;
        private int _i4;

        internal Enumerator(
            ComponentStore.Pool<T1>? p1, ComponentStore.Pool<T2>? p2,
            ComponentStore.Pool<T3>? p3, ComponentStore.Pool<T4>? p4,
            int[]? ex1, int[]? ex2)
        {
            _ex1 = ex1;
            _ex2 = ex2;
            _i = -1;
            _i1 = _i2 = _i3 = _i4 = 0;
            if (p1 is null || p2 is null || p3 is null || p4 is null ||
                p1._count == 0 || p2._count == 0 || p3._count == 0 || p4._count == 0)
            {
                _driverSlots = Array.Empty<int>();
                _driverEntities = Array.Empty<EntityGuid>();
                _s1 = _s2 = _s3 = _s4 = Array.Empty<int>();
                _v1 = Array.Empty<T1>();
                _v2 = Array.Empty<T2>();
                _v3 = Array.Empty<T3>();
                _v4 = Array.Empty<T4>();
                _count = 0;
                _driver = 0;
                return;
            }
            _s1 = p1._sparse;
            _s2 = p2._sparse;
            _s3 = p3._sparse;
            _s4 = p4._sparse;
            _v1 = p1._values;
            _v2 = p2._values;
            _v3 = p3._values;
            _v4 = p4._values;

            int min = p1._count;
            _driver = 0;
            _driverSlots = p1._denseSlots;
            _driverEntities = p1._denseEntities;
            if (p2._count < min) { min = p2._count; _driver = 1; _driverSlots = p2._denseSlots; _driverEntities = p2._denseEntities; }
            if (p3._count < min) { min = p3._count; _driver = 2; _driverSlots = p3._denseSlots; _driverEntities = p3._denseEntities; }
            if (p4._count < min) { min = p4._count; _driver = 3; _driverSlots = p4._denseSlots; _driverEntities = p4._denseEntities; }
            _count = min;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            while (++_i < _count)
            {
                int slot = _driverSlots[_i];
                if (SparseQueryHelpers.IsExcluded(_ex1, _ex2, slot)) continue;
                int i1 = _driver == 0 ? _i : SparseQueryHelpers.Lookup(_s1, slot);
                if (i1 < 0) continue;
                int i2 = _driver == 1 ? _i : SparseQueryHelpers.Lookup(_s2, slot);
                if (i2 < 0) continue;
                int i3 = _driver == 2 ? _i : SparseQueryHelpers.Lookup(_s3, slot);
                if (i3 < 0) continue;
                int i4 = _driver == 3 ? _i : SparseQueryHelpers.Lookup(_s4, slot);
                if (i4 < 0) continue;
                _i1 = i1; _i2 = i2; _i3 = i3; _i4 = i4;
                return true;
            }
            return false;
        }

        public ComponentRow<T1, T2, T3, T4> Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => new(_driverEntities[_i], ref _v1[_i1], ref _v2[_i2], ref _v3[_i3], ref _v4[_i4]);
        }
    }
}

public sealed partial class ComponentStore
{
    public ComponentQuery<T1> Query<T1>() where T1 : unmanaged
    {
        TryGetPool<T1>(out Pool<T1>? p1);
        return new ComponentQuery<T1>(this, p1);
    }

    public ComponentQuery<T1, T2> Query<T1, T2>() where T1 : unmanaged where T2 : unmanaged
    {
        TryGetPool<T1>(out Pool<T1>? p1);
        TryGetPool<T2>(out Pool<T2>? p2);
        return new ComponentQuery<T1, T2>(this, p1, p2);
    }

    public ComponentQuery<T1, T2, T3> Query<T1, T2, T3>()
        where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged
    {
        TryGetPool<T1>(out Pool<T1>? p1);
        TryGetPool<T2>(out Pool<T2>? p2);
        TryGetPool<T3>(out Pool<T3>? p3);
        return new ComponentQuery<T1, T2, T3>(this, p1, p2, p3);
    }

    public ComponentQuery<T1, T2, T3, T4> Query<T1, T2, T3, T4>()
        where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged where T4 : unmanaged
    {
        TryGetPool<T1>(out Pool<T1>? p1);
        TryGetPool<T2>(out Pool<T2>? p2);
        TryGetPool<T3>(out Pool<T3>? p3);
        TryGetPool<T4>(out Pool<T4>? p4);
        return new ComponentQuery<T1, T2, T3, T4>(this, p1, p2, p3, p4);
    }

    public void ForEach<T1, T2>(ComponentVisitor<T1, T2> visitor)
        where T1 : unmanaged where T2 : unmanaged
    {
        foreach (ComponentRow<T1, T2> row in Query<T1, T2>())
            visitor(row.Entity, ref row.First, ref row.Second);
    }

    public void ForEach<T1, T2, T3>(ComponentVisitor<T1, T2, T3> visitor)
        where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged
    {
        foreach (ComponentRow<T1, T2, T3> row in Query<T1, T2, T3>())
            visitor(row.Entity, ref row.First, ref row.Second, ref row.Third);
    }

    public void ForEach<T1, T2, T3, T4>(ComponentVisitor<T1, T2, T3, T4> visitor)
        where T1 : unmanaged where T2 : unmanaged where T3 : unmanaged where T4 : unmanaged
    {
        foreach (ComponentRow<T1, T2, T3, T4> row in Query<T1, T2, T3, T4>())
            visitor(row.Entity, ref row.First, ref row.Second, ref row.Third, ref row.Fourth);
    }
}
