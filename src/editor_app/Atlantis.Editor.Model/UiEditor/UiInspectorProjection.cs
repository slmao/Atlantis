using System;
using System.Collections.Generic;
using System.Linq;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Components;
using Atlantis.Ui.Core.Controllers;

namespace Atlantis.Editor.Model.UiEditor;

public sealed record UiInspectorSlotInfo(
    string Name,
    int MaxCount,
    IReadOnlyList<string>? AllowedTypes,
    IReadOnlyList<string> ChildIds);

public sealed record UiInspectorPartOverrideInfo(
    string PartId,
    string Property,
    UiPropValue Value);

public sealed record UiInspectorControllerInfo(
    string FullName,
    string DisplayName,
    IReadOnlyList<string> Pages,
    string ActivePage,
    int GearCount);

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
    string? TargetPartId = null,
    bool IsComponentInstance = false,
    string? ComponentSpecifier = null,
    string? ComponentDigest = null,
    IReadOnlyList<UiInspectorSlotInfo>? Slots = null,
    IReadOnlyList<UiInspectorPartOverrideInfo>? PartOverrides = null,
    IReadOnlyList<UiInspectorControllerInfo>? Controllers = null,
    IReadOnlyList<UiUpgradeReport>? UpgradePreviews = null);

public sealed record UiBatchInspectorFieldRow(
    string Name,
    UiPropKind Kind,
    UiPropValue? CommonValue,
    UiPropValue? InheritedValue,
    bool IsMixed,
    int OverrideCount,
    int InheritedCount,
    bool IsLockedAny,
    bool IsLayoutControlledAny);

public sealed record UiBatchInspectorSnapshot(
    IReadOnlyList<string> NodeIds,
    IReadOnlyList<string> TypesOrComponents,
    int ComponentInstanceCount,
    IReadOnlyList<UiBatchInspectorFieldRow> CommonProperties,
    IReadOnlyDictionary<string, string?> CommonBindings);

// Pure headless projections of hierarchy rows and schema-driven inspector fields (supporting expanded component parts per Spec 0252 R3 and multi-select batch projection per Spec 0268 R1).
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
        UiComponentRegistry? components = null,
        IReadOnlyDictionary<string, string>? activeControllerPages = null)
    {
        if (string.IsNullOrEmpty(nodeId)) return null;
        UiNode? node = document.Root.FindNode(nodeId);
        if (node is null)
            return BuildExpandedPartInspector(document, locks, catalog, components, nodeId);

        UiNode? parent = FindParent(document.Root, nodeId);
        var fields = new List<UiInspectorFieldRow>();
        var slots = new List<UiInspectorSlotInfo>();
        var partOverrides = new List<UiInspectorPartOverrideInfo>();
        var ctrlInfos = new List<UiInspectorControllerInfo>();
        var upgradePreviews = new List<UiUpgradeReport>();
        string? compSpec = null;
        string? compDigest = null;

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
        else if (node.IsComponentInstance && node.Component is not null)
        {
            // Project component parameters, slots, part overrides, instance controllers, and diff-based upgrade previews (Spec 0259 R4).
            compSpec = node.Component.Specifier;
            UiComponentDefinition? compDef = null;
            components?.TryGet(compSpec, out compDef);
            compDigest = node.Component.Digest ?? compDef?.Digest;
            IReadOnlyDictionary<string, UiPropSchema>? paramMap = compDef?.Parameters;
            if (paramMap is null && catalog.TryGetComponent(compSpec, out UiComponentSchema? compSchema) && compSchema is not null)
                paramMap = compSchema.Parameters;

            if (paramMap is not null)
            {
                foreach (string paramName in paramMap.Keys.OrderBy(static k => k, StringComparer.Ordinal))
                {
                    UiPropSchema ps = paramMap[paramName];
                    bool isLocal = node.Props.TryGetValue(paramName, out UiPropValue? localVal) && localVal is not null;
                    UiPropValue effective = isLocal ? localVal! : (ps.DefaultValue ?? DefaultForKind(ps.Kind));
                    bool controlled = parent is not null && catalog.IsLayoutControlledByParent(parent, paramName);
                    string? owner = controlled ? $"{parent!.Type} ({parent.Id})" : null;
                    bool isLocked = locks.IsLockedForProperty(document, nodeId, paramName, out _);

                    fields.Add(new UiInspectorFieldRow(
                        paramName, ps.Kind, effective, ps.DefaultValue, isLocal, controlled, owner, isLocked, ps.Min, ps.Max, ps.AllowedEnums));
                }
            }

            if (compDef is not null)
            {
                foreach (var sl in compDef.Slots.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                {
                    var childIds = node.Slots.TryGetValue(sl.Key, out List<UiNode>? list)
                        ? list.Select(static c => c.Id).ToList()
                        : new List<string>();
                    slots.Add(new UiInspectorSlotInfo(sl.Key, sl.Value.MaxCount, sl.Value.AllowedTypes, childIds));
                }
                foreach (UiControllerDefinition ctrl in compDef.Controllers)
                {
                    string fullCtrl = $"{node.Id}/{ctrl.Name}";
                    string activePage = activeControllerPages is not null && activeControllerPages.TryGetValue(fullCtrl, out string? ap) ? ap : ctrl.DefaultPage;
                    ctrlInfos.Add(new UiInspectorControllerInfo(fullCtrl, ctrl.Name, ctrl.Pages.ToList(), activePage, ctrl.Gears.Count));
                }
                if (components is not null)
                {
                    foreach (UiComponentDefinition other in components.FindByName(compDef.Id))
                    {
                        if (string.Equals(other.Specifier, compDef.Specifier, StringComparison.Ordinal)) continue;
                        upgradePreviews.Add(UiComponentUpgrader.CheckUpgrade(document, node.Id, other, catalog, compDef));
                    }
                }
            }

            foreach (var partOv in node.Overrides.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                foreach (var propOv in partOv.Value.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                    partOverrides.Add(new UiInspectorPartOverrideInfo(partOv.Key, propOv.Key, propOv.Value.DeepClone()));
        }

        foreach (UiControllerDefinition docCtrl in document.Controllers)
        {
            if (node.Id == document.Root.Id || docCtrl.Gears.Any(g => string.Equals(g.Target, node.Id, StringComparison.Ordinal)))
            {
                string activePage = activeControllerPages is not null && activeControllerPages.TryGetValue(docCtrl.Name, out string? ap) ? ap : docCtrl.DefaultPage;
                ctrlInfos.Add(new UiInspectorControllerInfo(docCtrl.Name, docCtrl.Name, docCtrl.Pages.ToList(), activePage, docCtrl.Gears.Count));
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
            events,
            IsComponentInstance: node.IsComponentInstance,
            ComponentSpecifier: compSpec,
            ComponentDigest: compDigest,
            Slots: slots.Count > 0 ? slots : null,
            PartOverrides: partOverrides.Count > 0 ? partOverrides : null,
            Controllers: ctrlInfos.Count > 0 ? ctrlInfos : null,
            UpgradePreviews: upgradePreviews.Count > 0 ? upgradePreviews : null);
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

    // Projects inherited vs overridden values and mixed states across multi-selected nodes/instances (Spec 0268 R1).
    public static UiBatchInspectorSnapshot? BuildBatchInspector(
        UiDocument document,
        UiLockSet locks,
        UiWidgetCatalog catalog,
        IReadOnlyList<string> nodeIds,
        UiComponentRegistry? components = null,
        IReadOnlyDictionary<string, string>? activeControllerPages = null)
    {
        var snaps = new List<UiInspectorSnapshot>();
        foreach (string id in nodeIds)
        {
            UiInspectorSnapshot? s = BuildInspector(document, locks, catalog, id, components, activeControllerPages);
            if (s is not null) snaps.Add(s);
        }
        if (snaps.Count == 0) return null;

        var commonPropNames = new HashSet<string>(snaps[0].Properties.Select(static p => p.Name), StringComparer.Ordinal);
        for (int i = 1; i < snaps.Count; ++i)
            commonPropNames.IntersectWith(snaps[i].Properties.Select(static p => p.Name));

        var rows = new List<UiBatchInspectorFieldRow>(commonPropNames.Count);
        foreach (string propName in commonPropNames.OrderBy(static n => n, StringComparer.Ordinal))
        {
            UiInspectorFieldRow first = snaps[0].Properties.First(p => string.Equals(p.Name, propName, StringComparison.Ordinal));
            bool mixed = false;
            int ovCount = 0;
            int inhCount = 0;
            bool lockedAny = false;
            bool controlledAny = false;
            UiPropValue? inheritedVal = first.DefaultValue;

            foreach (UiInspectorSnapshot snap in snaps)
            {
                UiInspectorFieldRow r = snap.Properties.First(p => string.Equals(p.Name, propName, StringComparison.Ordinal));
                if (!r.Value.Equals(first.Value)) mixed = true;
                if (r.IsLocalOverride) ovCount++; else inhCount++;
                if (r.IsLocked) lockedAny = true;
                if (r.IsLayoutControlled) controlledAny = true;
                if (inheritedVal is not null && (r.DefaultValue is null || !r.DefaultValue.Equals(inheritedVal)))
                    inheritedVal = null;
            }
            rows.Add(new UiBatchInspectorFieldRow(
                propName, first.Kind, mixed ? null : first.Value, inheritedVal, mixed, ovCount, inhCount, lockedAny, controlledAny));
        }

        var bindingKeys = new HashSet<string>(snaps[0].Bindings.Keys, StringComparer.Ordinal);
        foreach (UiInspectorSnapshot snap in snaps) bindingKeys.UnionWith(snap.Bindings.Keys);
        var commonBindings = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (string bk in bindingKeys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            string? firstVal = snaps[0].Bindings.TryGetValue(bk, out string? v0) ? v0 : null;
            bool allSame = snaps.All(s => string.Equals(s.Bindings.TryGetValue(bk, out string? vi) ? vi : null, firstVal, StringComparison.Ordinal));
            commonBindings[bk] = allSame ? firstVal : null;
        }

        return new UiBatchInspectorSnapshot(
            snaps.Select(static s => s.NodeId).ToList(),
            snaps.Select(static s => s.TypeOrComponent).Distinct(StringComparer.Ordinal).ToList(),
            snaps.Count(static s => s.IsComponentInstance),
            rows,
            commonBindings);
    }

    private static void AppendNode(
        UiDocument doc, UiNode node, UiLockSet locks, HashSet<string> diagNodes, UiComponentRegistry? components,
        int depth, string? slotName, int index, int count, List<UiHierarchyItem> rows)
    {
        bool hidden = (node.Props.TryGetValue("visible", out UiPropValue? v) && v is not null && v.Kind == UiPropKind.Bool && !v.AsBool()) ||
                      (node.Type is "Window" or "Popup" or "Modal" or "Tooltip" && node.Props.TryGetValue("open", out UiPropValue? op) && op is not null && op.Kind == UiPropKind.Bool && !op.AsBool());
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
