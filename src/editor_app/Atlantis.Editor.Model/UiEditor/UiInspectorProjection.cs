using System;
using System.Collections.Generic;
using System.Linq;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;

namespace Atlantis.Editor.Model.UiEditor;

public sealed record UiHierarchyItem(
    string NodeId,
    string Label,
    string TypeOrComponent,
    int Depth,
    string? SlotName,
    bool IsHidden,
    bool IsLocked,
    bool HasDiagnostics,
    int ChildIndex,
    int SiblingCount);

public sealed record UiInspectorFieldRow(
    string Name,
    UiPropKind Kind,
    UiPropValue Value,
    UiPropValue? DefaultValue,
    bool IsLocalOverride,
    bool IsLayoutControlled,
    string? ConstraintOwner,
    bool IsLocked,
    double? Min,
    double? Max,
    IReadOnlyList<string>? AllowedEnums);

public sealed record UiInspectorSnapshot(
    string NodeId,
    string TypeOrComponent,
    IReadOnlySet<UiLockScope> ActiveLocks,
    IReadOnlyList<UiInspectorFieldRow> Properties,
    IReadOnlyDictionary<string, string> Bindings,
    IReadOnlyDictionary<string, string> Events);

// Pure headless projections of hierarchy rows and schema-driven inspector fields.
public static class UiInspectorProjection
{
    public static IReadOnlyList<UiHierarchyItem> BuildHierarchy(
        UiDocument document,
        UiLockSet locks,
        IReadOnlyList<UiDiagnostic> diagnostics)
    {
        var diagNodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (UiDiagnostic d in diagnostics)
            if (!string.IsNullOrEmpty(d.NodeId)) diagNodes.Add(d.NodeId);

        var rows = new List<UiHierarchyItem>();
        AppendNode(document, document.Root, locks, diagNodes, 0, null, 0, 1, rows);
        return rows;
    }

    public static UiInspectorSnapshot? BuildInspector(
        UiDocument document,
        UiLockSet locks,
        UiWidgetCatalog catalog,
        string? nodeId)
    {
        if (string.IsNullOrEmpty(nodeId)) return null;
        UiNode? node = document.Root.FindNode(nodeId);
        if (node is null) return null;

        UiNode? parent = FindParent(document.Root, nodeId);
        var fields = new List<UiInspectorFieldRow>();

        if (node.Type is not null && catalog.TryGetWidget(node.Type, out UiWidgetSchema? schema) && schema is not null)
        {
            foreach (string propName in schema.Properties.Keys.OrderBy(static k => k, StringComparer.Ordinal))
            {
                UiPropSchema ps = schema.Properties[propName];
                bool isLocal = node.Props.TryGetValue(propName, out UiPropValue? localVal) && localVal is not null;
                UiPropValue effective = isLocal ? localVal! : (ps.DefaultValue ?? DefaultForKind(ps.Kind));
                bool controlled = parent is not null && catalog.IsLayoutControlledByParent(parent, propName);
                string? owner = controlled ? $"{parent!.Type} ({parent.Id})" : null;
                bool isLocked = locks.IsLockedForProperty(document, nodeId, propName, out _);

                fields.Add(new UiInspectorFieldRow(
                    propName,
                    ps.Kind,
                    effective,
                    ps.DefaultValue,
                    isLocal,
                    controlled,
                    owner,
                    isLocked,
                    ps.Min,
                    ps.Max,
                    ps.AllowedEnums));
            }
        }

        // Include any extra props authored on component instances or unknown fields.
        foreach (var kv in node.Props.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            if (fields.Any(f => string.Equals(f.Name, kv.Key, StringComparison.Ordinal))) continue;
            fields.Add(new UiInspectorFieldRow(
                kv.Key, kv.Value.Kind, kv.Value, null, true, false, null,
                locks.IsLockedForProperty(document, nodeId, kv.Key, out _), null, null, null));
        }

        var events = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in node.Events) events[kv.Key] = kv.Value.Action;

        var activeLocks = new HashSet<UiLockScope>();
        foreach (UiLockScope scope in new[] { UiLockScope.Position, UiLockScope.Content, UiLockScope.Style, UiLockScope.Subtree })
            if (locks.HasLock(nodeId, scope)) activeLocks.Add(scope);

        return new UiInspectorSnapshot(
            node.Id,
            node.Type ?? node.Component?.Specifier ?? "Unknown",
            activeLocks,
            fields,
            new Dictionary<string, string>(node.Bindings, StringComparer.Ordinal),
            events);
    }

    private static void AppendNode(
        UiDocument doc, UiNode node, UiLockSet locks, HashSet<string> diagNodes,
        int depth, string? slotName, int index, int count, List<UiHierarchyItem> rows)
    {
        bool hidden = node.Props.TryGetValue("visible", out UiPropValue? v) && v is not null && v.Kind == UiPropKind.Bool && !v.AsBool();
        bool locked = locks.IsLockedForStructure(doc, node.Id, out _) ||
                      locks.HasLock(node.Id, UiLockScope.Position) ||
                      locks.HasLock(node.Id, UiLockScope.Content) ||
                      locks.HasLock(node.Id, UiLockScope.Style);
        string typeOrComp = node.Type ?? node.Component?.Specifier ?? "Node";
        string label = slotName is null ? $"{node.Id} ({typeOrComp})" : $"[{slotName}] {node.Id} ({typeOrComp})";
        rows.Add(new UiHierarchyItem(node.Id, label, typeOrComp, depth, slotName, hidden, locked, diagNodes.Contains(node.Id), index, count));

        for (int i = 0; i < node.Children.Count; ++i)
            AppendNode(doc, node.Children[i], locks, diagNodes, depth + 1, null, i, node.Children.Count, rows);

        foreach (string sName in node.Slots.Keys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            List<UiNode> list = node.Slots[sName];
            for (int i = 0; i < list.Count; ++i)
                AppendNode(doc, list[i], locks, diagNodes, depth + 1, sName, i, list.Count, rows);
        }
    }

    private static UiNode? FindParent(UiNode current, string childId)
    {
        foreach (UiNode child in current.Children)
        {
            if (string.Equals(child.Id, childId, StringComparison.Ordinal)) return current;
            UiNode? found = FindParent(child, childId);
            if (found is not null) return found;
        }
        foreach (var kv in current.Slots)
        {
            foreach (UiNode child in kv.Value)
            {
                if (string.Equals(child.Id, childId, StringComparison.Ordinal)) return current;
                UiNode? found = FindParent(child, childId);
                if (found is not null) return found;
            }
        }
        return null;
    }

    private static UiPropValue DefaultForKind(UiPropKind kind) => kind switch
    {
        UiPropKind.Bool => UiPropValue.FromBool(false),
        UiPropKind.Int => UiPropValue.FromInt(0),
        UiPropKind.Double => UiPropValue.FromDouble(0.0),
        UiPropKind.Vec2 => UiPropValue.FromVec2(0, 0),
        UiPropKind.Vec4 => UiPropValue.FromVec4(1, 1, 1, 1),
        UiPropKind.StringList => UiPropValue.FromStringList(Array.Empty<string>()),
        _ => UiPropValue.FromString(""),
    };
}
