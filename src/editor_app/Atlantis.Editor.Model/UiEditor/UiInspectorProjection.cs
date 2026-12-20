using System;
using System.Collections.Generic;
using System.Linq;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Components;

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
    int SiblingCount,
    bool IsComponentPart = false);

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
    IReadOnlyDictionary<string, string> Events,
    string? TargetInstanceId = null,
    string? TargetPartId = null);

// Pure headless projections of hierarchy rows and schema-driven inspector fields (supporting expanded component parts per Spec 0252 R3).
public static class UiInspectorProjection
{
    public static IReadOnlyList<UiHierarchyItem> BuildHierarchy(
        UiDocument document,
        UiLockSet locks,
        IReadOnlyList<UiDiagnostic> diagnostics,
        UiComponentRegistry? components = null)
    {
        var diagNodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (UiDiagnostic d in diagnostics)
            if (!string.IsNullOrEmpty(d.NodeId)) diagNodes.Add(d.NodeId);

        var rows = new List<UiHierarchyItem>();
        AppendNode(document, document.Root, locks, diagNodes, components, 0, null, 0, 1, rows);
        return rows;
    }

    public static UiInspectorSnapshot? BuildInspector(
        UiDocument document,
        UiLockSet locks,
        UiWidgetCatalog catalog,
        string? nodeId,
        UiComponentRegistry? components = null)
    {
        if (string.IsNullOrEmpty(nodeId)) return null;
        UiNode? node = document.Root.FindNode(nodeId);
        if (node is null)
            return BuildExpandedPartInspector(document, locks, catalog, components, nodeId);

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

    private static UiInspectorSnapshot? BuildExpandedPartInspector(
        UiDocument document,
        UiLockSet locks,
        UiWidgetCatalog catalog,
        UiComponentRegistry? components,
        string expandedNodeId)
    {
        if (!UiComponentResolver.TryResolveExpandedPart(document, components, expandedNodeId, out UiExpandedPartTarget? part) || part is null)
            return null;

        var fields = new List<UiInspectorFieldRow>();
        string widgetType = part.TemplatePart.Type ?? "Panel";
        if (catalog.TryGetWidget(widgetType, out UiWidgetSchema? schema) && schema is not null)
        {
            foreach (string propName in schema.Properties.Keys.OrderBy(static k => k, StringComparer.Ordinal))
            {
                UiPropSchema ps = schema.Properties[propName];
                bool isLocal = part.OverriddenProps.Contains(propName);
                UiPropValue effective = part.EffectiveProps.TryGetValue(propName, out UiPropValue? effVal) && effVal is not null
                    ? effVal
                    : (ps.DefaultValue ?? DefaultForKind(ps.Kind));
                bool controlled = part.ExpandedParent is not null && catalog.IsLayoutControlledByParent(part.ExpandedParent, propName);
                string? owner = controlled ? $"{part.ExpandedParent!.Type} ({part.InstanceNode.Id}/{part.ExpandedParent.Id})" : null;
                bool isLocked = locks.IsLockedForProperty(document, part.InstanceNode.Id, propName, out _, part.PartId);

                fields.Add(new UiInspectorFieldRow(
                    propName, ps.Kind, effective, ps.DefaultValue, isLocal, controlled, owner, isLocked, ps.Min, ps.Max, ps.AllowedEnums));
            }
        }

        string prefix = part.PartId + ".";
        var bindings = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in part.InstanceNode.Bindings)
            if (kv.Key.StartsWith(prefix, StringComparison.Ordinal))
                bindings[kv.Key.Substring(prefix.Length)] = kv.Value;

        var events = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in part.InstanceNode.Events)
            if (kv.Key.StartsWith(prefix, StringComparison.Ordinal))
                events[kv.Key.Substring(prefix.Length)] = kv.Value.Action;

        var activeLocks = new HashSet<UiLockScope>();
        foreach (UiLockScope scope in new[] { UiLockScope.Position, UiLockScope.Content, UiLockScope.Style, UiLockScope.Subtree })
            if (locks.HasLock(expandedNodeId, scope)) activeLocks.Add(scope);

        return new UiInspectorSnapshot(
            expandedNodeId,
            $"{widgetType} (part)",
            activeLocks,
            fields,
            bindings,
            events,
            part.InstanceNode.Id,
            part.PartId);
    }

    private static void AppendNode(
        UiDocument doc, UiNode node, UiLockSet locks, HashSet<string> diagNodes, UiComponentRegistry? components,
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

        // Project declared exposed parts under component instances so designers can select/edit them from Hierarchy too (Spec 0252 R3).
        if (node.IsComponentInstance && node.Component is not null && components is not null &&
            components.TryGet(node.Component.Specifier, out UiComponentDefinition? def) && def is not null && def.Parts.Count > 0)
        {
            var partKeys = def.Parts.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToList();
            for (int pi = 0; pi < partKeys.Count; ++pi)
            {
                string partId = partKeys[pi];
                string fullPartId = $"{node.Id}/{partId}";
                UiComponentPartSchema ps = def.Parts[partId];
                bool partLocked = locks.IsLockedForProperty(doc, node.Id, "inset", out _, partId) ||
                                  locks.HasLock(fullPartId, UiLockScope.Content) ||
                                  locks.HasLock(fullPartId, UiLockScope.Style) ||
                                  locks.HasLock(fullPartId, UiLockScope.Subtree);
                rows.Add(new UiHierarchyItem(
                    fullPartId,
                    $"↳ {partId} ({ps.WidgetType})",
                    ps.WidgetType,
                    depth + 1,
                    "part",
                    false,
                    partLocked,
                    diagNodes.Contains(fullPartId),
                    pi,
                    partKeys.Count,
                    IsComponentPart: true));
            }
        }

        for (int i = 0; i < node.Children.Count; ++i)
            AppendNode(doc, node.Children[i], locks, diagNodes, components, depth + 1, null, i, node.Children.Count, rows);

        foreach (string sName in node.Slots.Keys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            List<UiNode> list = node.Slots[sName];
            for (int i = 0; i < list.Count; ++i)
                AppendNode(doc, list[i], locks, diagNodes, components, depth + 1, sName, i, list.Count, rows);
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
