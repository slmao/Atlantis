using System;
using System.Collections.Generic;

namespace Atlantis.Ui.Core.Bindings;

public readonly record struct UiPortId(int Index)
{
    public bool IsValid => Index >= 0;
    public static readonly UiPortId Invalid = new(-1);
}

// Stable business-key collection record for virtualized List and Grid data sources (Spec 0255 R2).
public sealed record UiCollectionItem(
    string Key,
    string Label,
    string? Subtitle = null,
    string? Icon = null,
    bool Disabled = false,
    string? Badge = null);

// Handle-keyed zero-allocation typed data context for gameplay-to-UI bindings (Spec 0240 R3, Spec 0255 R2).
public sealed class UiDataContext
{
    private struct PortSlot
    {
        public string Name;
        public UiPropKind Kind;
        public long IntValue;
        public double FloatValue;
        public bool BoolValue;
        public string? StringValue;
        public IReadOnlyList<UiCollectionItem>? ItemsValue;
        public bool HasValue;
        public ulong Version;
    }

    private readonly Dictionary<string, int> _byName = new(StringComparer.Ordinal);
    private PortSlot[] _slots = new PortSlot[32];
    private int _count;

    public int Count => _count;

    public UiPortId RegisterPort(string name, UiPropKind kind)
    {
        if (_byName.TryGetValue(name, out int existing)) return new UiPortId(existing);
        if (_count >= _slots.Length) Array.Resize(ref _slots, _slots.Length * 2);
        int idx = _count++;
        _slots[idx] = new PortSlot { Name = name, Kind = kind };
        _byName[name] = idx;
        return new UiPortId(idx);
    }

    public UiPortId FindPort(string name) =>
        _byName.TryGetValue(name, out int idx) ? new UiPortId(idx) : UiPortId.Invalid;

    public void SetInt(UiPortId id, long value)
    {
        if (!IsValidSlot(id)) return;
        ref PortSlot s = ref _slots[id.Index];
        if (s.HasValue && s.IntValue == value) return;
        s.IntValue = value;
        s.FloatValue = value;
        s.HasValue = true;
        s.Version++;
    }

    public void SetFloat(UiPortId id, double value)
    {
        if (!IsValidSlot(id)) return;
        ref PortSlot s = ref _slots[id.Index];
        if (s.HasValue && BitConverter.DoubleToInt64Bits(s.FloatValue) == BitConverter.DoubleToInt64Bits(value)) return;
        s.FloatValue = value;
        s.IntValue = (long)value;
        s.HasValue = true;
        s.Version++;
    }

    public void SetBool(UiPortId id, bool value)
    {
        if (!IsValidSlot(id)) return;
        ref PortSlot s = ref _slots[id.Index];
        if (s.HasValue && s.BoolValue == value) return;
        s.BoolValue = value;
        s.HasValue = true;
        s.Version++;
    }

    public void SetString(UiPortId id, string value)
    {
        if (!IsValidSlot(id)) return;
        ref PortSlot s = ref _slots[id.Index];
        if (s.HasValue && string.Equals(s.StringValue, value, StringComparison.Ordinal)) return;
        s.StringValue = value;
        s.HasValue = true;
        s.Version++;
    }

    public void SetItems(UiPortId id, IReadOnlyList<UiCollectionItem> items)
    {
        if (!IsValidSlot(id)) return;
        ref PortSlot s = ref _slots[id.Index];
        s.ItemsValue = items ?? Array.Empty<UiCollectionItem>();
        s.HasValue = true;
        s.Version++;
    }

    public void SetInt(string name, long value) => SetInt(RegisterPort(name, UiPropKind.Int), value);
    public void SetFloat(string name, double value) => SetFloat(RegisterPort(name, UiPropKind.Double), value);
    public void SetBool(string name, bool value) => SetBool(RegisterPort(name, UiPropKind.Bool), value);
    public void SetString(string name, string value) => SetString(RegisterPort(name, UiPropKind.String), value);
    public void SetItems(string name, IReadOnlyList<UiCollectionItem> items) => SetItems(RegisterPort(name, UiPropKind.StringList), items);

    public ulong GetVersion(UiPortId id) => IsValidSlot(id) ? _slots[id.Index].Version : 0;
    public bool HasValue(UiPortId id) => IsValidSlot(id) && _slots[id.Index].HasValue;
    public UiPropKind GetKind(UiPortId id) => IsValidSlot(id) ? _slots[id.Index].Kind : UiPropKind.String;
    public long GetInt(UiPortId id) => IsValidSlot(id) ? _slots[id.Index].IntValue : 0;
    public double GetFloat(UiPortId id) => IsValidSlot(id) ? _slots[id.Index].FloatValue : 0.0;
    public bool GetBool(UiPortId id) => IsValidSlot(id) && _slots[id.Index].BoolValue;
    public string GetString(UiPortId id) => IsValidSlot(id) ? (_slots[id.Index].StringValue ?? string.Empty) : string.Empty;
    public IReadOnlyList<UiCollectionItem> GetItems(UiPortId id) => IsValidSlot(id) ? (_slots[id.Index].ItemsValue ?? Array.Empty<UiCollectionItem>()) : Array.Empty<UiCollectionItem>();

    public void ClearValues()
    {
        for (int i = 0; i < _count; ++i)
        {
            _slots[i].HasValue = false;
            _slots[i].ItemsValue = null;
            _slots[i].Version++;
        }
    }

    private bool IsValidSlot(UiPortId id) => (uint)id.Index < (uint)_count;
}
