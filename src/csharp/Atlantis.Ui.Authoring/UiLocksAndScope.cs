using System;
using System.Collections.Generic;
using Atlantis.Ui.Core;

namespace Atlantis.Ui.Authoring;

public sealed class UiLockSet
{
    private static readonly HashSet<string> PositionProps = new(StringComparer.Ordinal)
        { "anchor", "inset", "size", "minSize", "maxSize", "margin", "grow", "zIndex", "padding", "gap", "direction", "alignItems", "justifyContent", "layer", "placement", "anchorTarget", "offset", "headerHeight" };
    private static readonly HashSet<string> ContentProps = new(StringComparer.Ordinal)
        { "text", "textKey", "label", "labelKey", "title", "titleKey", "source", "value", "accessibilityLabel" };
    private static readonly HashSet<string> StyleProps = new(StringComparer.Ordinal)
        { "color", "textColor", "titleColor", "headerColor", "backdropColor", "backgroundColor", "borderColor", "borderWidth", "tint", "hoverColor", "pressedColor", "disabledColor", "fillColor", "trackColor", "font", "fontSize", "lineHeight", "opacity", "styleToken", "sliceInsets", "blendMode" };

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

    public bool IsLockedForProperty(UiDocument doc, string nodeId, string propertyName, out string? lockedByNode, string? partId = null)
    {
        if (FindAncestorSubtreeLock(doc, nodeId, out lockedByNode)) return true;
        if (CheckDirectLock(nodeId, propertyName, out lockedByNode)) return true;
        if (!string.IsNullOrEmpty(partId) && CheckDirectLock($"{nodeId}/{partId}", propertyName, out lockedByNode)) return true;
        lockedByNode = null;
        return false;
    }

    private bool CheckDirectLock(string key, string propertyName, out string? lockedByNode)
    {
        if (_locks.TryGetValue(key, out HashSet<UiLockScope>? set))
        {
            if (set.Contains(UiLockScope.Subtree) ||
                (set.Contains(UiLockScope.Position) && PositionProps.Contains(propertyName)) ||
                (set.Contains(UiLockScope.Content) && ContentProps.Contains(propertyName)) ||
                (set.Contains(UiLockScope.Style) && StyleProps.Contains(propertyName)))
            {
                lockedByNode = key;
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

    public bool HasLockedDescendant(UiDocument doc, string nodeId, out string? lockedDescendant)
    {
        UiNode? root = doc.Root.FindNode(nodeId);
        if (root is not null && FindLockedDescendantRecursive(root, nodeId, anyScope: true, out lockedDescendant))
            return true;
        lockedDescendant = null;
        return false;
    }

    public bool IsNodeOrDescendantLockedForStructure(UiDocument doc, string nodeId, out string? lockedByNode) =>
        IsLockedForStructure(doc, nodeId, out lockedByNode) || HasLockedDescendant(doc, nodeId, out lockedByNode);

    // Checks if mutating a parent's layout properties would indirectly reposition a Position/Subtree-locked descendant.
    public bool HasLayoutLockedDescendant(UiDocument doc, string parentId, string propertyName, out string? lockedDescendant)
    {
        if (!PositionProps.Contains(propertyName) && !string.Equals(propertyName, "visible", StringComparison.Ordinal))
        {
            lockedDescendant = null;
            return false;
        }
        UiNode? root = doc.Root.FindNode(parentId);
        if (root is not null && FindLockedDescendantRecursive(root, parentId, anyScope: false, out lockedDescendant))
            return true;
        lockedDescendant = null;
        return false;
    }

    private bool FindLockedDescendantRecursive(UiNode node, string rootId, bool anyScope, out string? lockedNode)
    {
        if (!string.Equals(node.Id, rootId, StringComparison.Ordinal) && _locks.TryGetValue(node.Id, out HashSet<UiLockScope>? set) && set.Count > 0)
        {
            if (anyScope || set.Contains(UiLockScope.Position) || set.Contains(UiLockScope.Subtree))
            {
                lockedNode = node.Id;
                return true;
            }
        }
        foreach (UiNode child in node.Children)
            if (FindLockedDescendantRecursive(child, rootId, anyScope, out lockedNode)) return true;
        foreach (var list in node.Slots.Values)
            foreach (UiNode child in list)
                if (FindLockedDescendantRecursive(child, rootId, anyScope, out lockedNode)) return true;
        lockedNode = null;
        return false;
    }

    public UiLockSet IntersectLocks(UiLockSet other)
    {
        var common = new UiLockSet();
        foreach (var kv in _locks)
        {
            if (!other._locks.TryGetValue(kv.Key, out HashSet<UiLockScope>? otherSet)) continue;
            foreach (UiLockScope scope in kv.Value)
                if (otherSet.Contains(scope)) common.SetLock(kv.Key, scope, true);
        }
        return common;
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
    // Null means unrestricted; an explicit empty set denies all targets; part scopes never elevate to parent (Spec 0252 R1, Spec 0275 R2).
    public bool IsNodeAllowed(UiDocument doc, string nodeId, string? partId = null)
    {
        if (AllowedNodeIds is null) return true;
        if (AllowedNodeIds.Count == 0) return false;
        string targetNode = nodeId;
        string? targetPart = partId;
        if (string.IsNullOrEmpty(targetPart))
        {
            int slash = nodeId.IndexOf('/');
            if (slash > 0 && slash < nodeId.Length - 1)
            {
                targetNode = nodeId.Substring(0, slash);
                targetPart = nodeId.Substring(slash + 1);
            }
        }
        if (!string.IsNullOrEmpty(targetPart) && AllowedNodeIds.Contains($"{targetNode}/{targetPart}")) return true;
        if (AllowedNodeIds.Contains(targetNode)) return true;
        string current = targetNode;
        while (doc.Root.TryFindParent(current, out UiNode? parent, out _, out _) && parent is not null)
        {
            if (AllowedNodeIds.Contains(parent.Id)) return true;
            current = parent.Id;
        }
        return false;
    }

    public bool IsPropertyAllowed(string propertyName) =>
        AllowedProperties is null || (AllowedProperties.Count > 0 && AllowedProperties.Contains(propertyName));

    // Evaluates caller scope and session ceiling independently so parent-child subtrees narrow cleanly while disjoint sets fail.
    public static bool IsNodeAllowed(UiDocument doc, string nodeId, UiEditScope? caller, UiEditScope? ceiling, string? partId = null) =>
        (caller is null || caller.IsNodeAllowed(doc, nodeId, partId)) &&
        (ceiling is null || ceiling.IsNodeAllowed(doc, nodeId, partId));

    public static bool IsPropertyAllowed(string propertyName, UiEditScope? caller, UiEditScope? ceiling) =>
        (caller is null || caller.IsPropertyAllowed(propertyName)) &&
        (ceiling is null || ceiling.IsPropertyAllowed(propertyName));

    public static bool AllowsBindings(UiEditScope? caller, UiEditScope? ceiling) =>
        (caller is null || caller.AllowBindings) && (ceiling is null || ceiling.AllowBindings);

    public static bool AllowsStructure(UiEditScope? caller, UiEditScope? ceiling) =>
        (caller is null || caller.AllowStructure) && (ceiling is null || ceiling.AllowStructure);

    // Narrows a caller scope against a session ceiling; empty intersection stays empty (deny all) instead of unrestricted.
    public static UiEditScope? Intersect(UiEditScope? caller, UiEditScope? ceiling)
    {
        if (ceiling is null) return caller;
        if (caller is null) return ceiling;
        HashSet<string>? nodes = IntersectSets(caller.AllowedNodeIds, ceiling.AllowedNodeIds);
        HashSet<string>? props = IntersectSets(caller.AllowedProperties, ceiling.AllowedProperties);
        return new UiEditScope(
            nodes,
            props,
            AllowBindings: caller.AllowBindings && ceiling.AllowBindings,
            AllowStructure: caller.AllowStructure && ceiling.AllowStructure);
    }

    private static HashSet<string>? IntersectSets(IReadOnlySet<string>? a, IReadOnlySet<string>? b)
    {
        if (a is null) return b is null ? null : new HashSet<string>(b, StringComparer.Ordinal);
        if (b is null) return new HashSet<string>(a, StringComparer.Ordinal);
        var result = new HashSet<string>(a, StringComparer.Ordinal);
        result.IntersectWith(b);
        return result;
    }
}

// Session-owned authorization ceiling; preview-only by default, draft writes, disk saves, and shared templates granted separately (Spec 0252 R1, Spec 0254 R2, Spec 0268 R3).
public sealed record UiSessionPolicy(
    bool AllowAiDraftWrites = false,
    bool AllowAiDiskSave = false,
    bool AllowAiUndoHuman = false,
    UiEditScope? AiScopeCeiling = null,
    int MaxAiRepairAttempts = 4,
    int MaxAiOperations = 64,
    string? AuthorizedProjectRoot = null,
    string? AuthorizedDocumentId = null,
    IReadOnlySet<UiOpKind>? AllowedOperations = null,
    bool AllowSharedTemplateWrites = false,
    string? AuthorizedDocumentPath = null)
{
    public bool IsDocumentAuthorizedForAi(string documentId, string? projectRoot, out string? reason, string? documentPath = null)
    {
        if (!string.IsNullOrWhiteSpace(AuthorizedDocumentId) &&
            !string.Equals(AuthorizedDocumentId, documentId, StringComparison.Ordinal))
        {
            reason = $"AI authorization is bound to document '{AuthorizedDocumentId}', not '{documentId}'.";
            return false;
        }
        if (!string.IsNullOrWhiteSpace(AuthorizedDocumentPath))
        {
            if (string.IsNullOrWhiteSpace(documentPath) ||
                !string.Equals(System.IO.Path.GetFullPath(AuthorizedDocumentPath), System.IO.Path.GetFullPath(documentPath), StringComparison.OrdinalIgnoreCase))
            {
                reason = $"AI authorization is bound to file '{AuthorizedDocumentPath}', not '{documentPath ?? "(unsaved)"}'.";
                return false;
            }
        }
        if (!string.IsNullOrWhiteSpace(AuthorizedProjectRoot) &&
            !string.IsNullOrWhiteSpace(projectRoot) &&
            !string.Equals(System.IO.Path.GetFullPath(AuthorizedProjectRoot), System.IO.Path.GetFullPath(projectRoot), StringComparison.OrdinalIgnoreCase))
        {
            reason = $"AI authorization is bound to project '{AuthorizedProjectRoot}'.";
            return false;
        }
        reason = null;
        return true;
    }

    public bool IsOperationAllowedForAi(UiOpKind op) =>
        AllowedOperations is null || AllowedOperations.Contains(op);
}
