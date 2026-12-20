using System;
using System.Collections.Generic;
using Atlantis.Ui.Core;

namespace Atlantis.Ui.Authoring;

public sealed class UiLockSet
{
    private static readonly HashSet<string> PositionProps = new(StringComparer.Ordinal)
        { "anchor", "inset", "size", "minSize", "maxSize", "margin", "grow", "zIndex", "padding", "gap", "direction", "alignItems", "justifyContent" };
    private static readonly HashSet<string> ContentProps = new(StringComparer.Ordinal)
        { "text", "textKey", "label", "labelKey", "source", "value", "accessibilityLabel" };
    private static readonly HashSet<string> StyleProps = new(StringComparer.Ordinal)
        { "color", "textColor", "backgroundColor", "borderColor", "borderWidth", "tint", "hoverColor", "pressedColor", "disabledColor", "fillColor", "trackColor", "font", "fontSize", "lineHeight", "opacity", "styleToken", "sliceInsets", "blendMode" };

    private readonly Dictionary<string, HashSet<UiLockScope>> _locks = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, HashSet<UiLockScope>> All => _locks;

    public bool SetLock(string nodeId, UiLockScope scope, bool locked)
    {
        if (locked)
        {
            if (!_locks.TryGetValue(nodeId, out HashSet<UiLockScope>? set))
            {
                set = new HashSet<UiLockScope>();
                _locks[nodeId] = set;
            }
            return set.Add(scope);
        }
        if (!_locks.TryGetValue(nodeId, out HashSet<UiLockScope>? existing)) return false;
        bool removed = existing.Remove(scope);
        if (existing.Count == 0) _locks.Remove(nodeId);
        return removed;
    }

    public bool HasLock(string nodeId, UiLockScope scope) =>
        _locks.TryGetValue(nodeId, out HashSet<UiLockScope>? set) && set.Contains(scope);

    public bool IsLockedForProperty(UiDocument doc, string nodeId, string propertyName, out string? lockedByNode)
    {
        if (FindAncestorSubtreeLock(doc, nodeId, out lockedByNode)) return true;
        if (_locks.TryGetValue(nodeId, out HashSet<UiLockScope>? set))
        {
            if (set.Contains(UiLockScope.Subtree) ||
                (set.Contains(UiLockScope.Position) && PositionProps.Contains(propertyName)) ||
                (set.Contains(UiLockScope.Content) && ContentProps.Contains(propertyName)) ||
                (set.Contains(UiLockScope.Style) && StyleProps.Contains(propertyName)))
            {
                lockedByNode = nodeId;
                return true;
            }
        }
        lockedByNode = null;
        return false;
    }

    public bool IsLockedForStructure(UiDocument doc, string nodeId, out string? lockedByNode)
    {
        if (FindAncestorSubtreeLock(doc, nodeId, out lockedByNode)) return true;
        if (_locks.TryGetValue(nodeId, out HashSet<UiLockScope>? set) &&
            (set.Contains(UiLockScope.Subtree) || set.Contains(UiLockScope.Position)))
        {
            lockedByNode = nodeId;
            return true;
        }
        lockedByNode = null;
        return false;
    }

    public bool IsLockedForContent(UiDocument doc, string nodeId, out string? lockedByNode)
    {
        if (FindAncestorSubtreeLock(doc, nodeId, out lockedByNode)) return true;
        if (_locks.TryGetValue(nodeId, out HashSet<UiLockScope>? set) &&
            (set.Contains(UiLockScope.Subtree) || set.Contains(UiLockScope.Content)))
        {
            lockedByNode = nodeId;
            return true;
        }
        lockedByNode = null;
        return false;
    }

    public UiLockSet DeepClone()
    {
        var copy = new UiLockSet();
        foreach (var kv in _locks) copy._locks[kv.Key] = new HashSet<UiLockScope>(kv.Value);
        return copy;
    }

    private bool FindAncestorSubtreeLock(UiDocument doc, string nodeId, out string? lockedByNode)
    {
        string current = nodeId;
        while (doc.Root.TryFindParent(current, out UiNode? parent, out _, out _) && parent is not null)
        {
            if (HasLock(parent.Id, UiLockScope.Subtree))
            {
                lockedByNode = parent.Id;
                return true;
            }
            current = parent.Id;
        }
        lockedByNode = null;
        return false;
    }
}

public sealed record UiEditScope(
    IReadOnlySet<string>? AllowedNodeIds = null,
    IReadOnlySet<string>? AllowedProperties = null,
    bool AllowBindings = true,
    bool AllowStructure = true)
{
    public bool IsNodeAllowed(UiDocument doc, string nodeId)
    {
        if (AllowedNodeIds is null || AllowedNodeIds.Count == 0) return true;
        if (AllowedNodeIds.Contains(nodeId)) return true;
        string current = nodeId;
        while (doc.Root.TryFindParent(current, out UiNode? parent, out _, out _) && parent is not null)
        {
            if (AllowedNodeIds.Contains(parent.Id)) return true;
            current = parent.Id;
        }
        return false;
    }

    public bool IsPropertyAllowed(string propertyName) =>
        AllowedProperties is null || AllowedProperties.Count == 0 || AllowedProperties.Contains(propertyName);
}
