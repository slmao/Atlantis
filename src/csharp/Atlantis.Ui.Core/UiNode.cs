using System;
using System.Collections.Generic;

namespace Atlantis.Ui.Core;

public sealed record UiComponentRef(string Name, string Version, string? Digest = null)
{
    public string Specifier => $"{Name}@{Version}";

    public static bool TryParse(string specifier, string? digest, out UiComponentRef? result)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(specifier)) return false;
        int at = specifier.IndexOf('@');
        if (at <= 0 || at >= specifier.Length - 1 || specifier.IndexOf('@', at + 1) >= 0) return false;
        string name = specifier.Substring(0, at);
        string ver = specifier.Substring(at + 1);
        if (!IsValidSemVer(ver)) return false;
        result = new UiComponentRef(name, ver, string.IsNullOrWhiteSpace(digest) ? null : digest);
        return true;
    }

    internal static bool IsValidSemVer(string ver)
    {
        string[] parts = ver.Split('.');
        if (parts.Length != 3) return false;
        foreach (string p in parts)
            if (p.Length == 0 || !uint.TryParse(p, out _)) return false;
        return true;
    }
}

public sealed record UiEventAction(string Action);

public sealed class UiNode
{
    public string Id { get; set; } = string.Empty;
    public string? ItemKey { get; set; }
    public string? Type { get; set; }
    public UiComponentRef? Component { get; set; }
    public string? SlotTarget { get; set; }
    public Dictionary<string, UiPropValue> Props { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, Dictionary<string, UiPropValue>> Overrides { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<UiNode>> Slots { get; } = new(StringComparer.Ordinal);
    public List<UiNode> Children { get; } = new();
    public Dictionary<string, string> Bindings { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, UiEventAction> Events { get; } = new(StringComparer.Ordinal);

    public bool IsComponentInstance => Component is not null;

    public UiNode DeepClone()
    {
        var copy = new UiNode
        {
            Id = Id,
            ItemKey = ItemKey,
            Type = Type,
            Component = Component,
            SlotTarget = SlotTarget,
        };
        foreach (var kv in Props) copy.Props[kv.Key] = kv.Value.DeepClone();
        foreach (var part in Overrides)
        {
            var partMap = new Dictionary<string, UiPropValue>(StringComparer.Ordinal);
            foreach (var p in part.Value) partMap[p.Key] = p.Value.DeepClone();
            copy.Overrides[part.Key] = partMap;
        }
        foreach (var slot in Slots)
        {
            var list = new List<UiNode>(slot.Value.Count);
            foreach (UiNode child in slot.Value) list.Add(child.DeepClone());
            copy.Slots[slot.Key] = list;
        }
        foreach (UiNode child in Children) copy.Children.Add(child.DeepClone());
        foreach (var b in Bindings) copy.Bindings[b.Key] = b.Value;
        foreach (var e in Events) copy.Events[e.Key] = e.Value;
        return copy;
    }

    public UiNode? FindNode(string nodeId)
    {
        if (string.Equals(Id, nodeId, StringComparison.Ordinal)) return this;
        foreach (UiNode child in Children)
        {
            UiNode? found = child.FindNode(nodeId);
            if (found is not null) return found;
        }
        foreach (var slot in Slots.Values)
        {
            foreach (UiNode child in slot)
            {
                UiNode? found = child.FindNode(nodeId);
                if (found is not null) return found;
            }
        }
        return null;
    }

    public bool TryFindParent(string targetId, out UiNode? parent, out string? slotName, out int index)
    {
        for (int i = 0; i < Children.Count; ++i)
        {
            if (string.Equals(Children[i].Id, targetId, StringComparison.Ordinal))
            {
                parent = this; slotName = null; index = i;
                return true;
            }
            if (Children[i].TryFindParent(targetId, out parent, out slotName, out index)) return true;
        }
        foreach (var slot in Slots)
        {
            for (int i = 0; i < slot.Value.Count; ++i)
            {
                if (string.Equals(slot.Value[i].Id, targetId, StringComparison.Ordinal))
                {
                    parent = this; slotName = slot.Key; index = i;
                    return true;
                }
                if (slot.Value[i].TryFindParent(targetId, out parent, out slotName, out index)) return true;
            }
        }
        parent = null; slotName = null; index = -1;
        return false;
    }
}
