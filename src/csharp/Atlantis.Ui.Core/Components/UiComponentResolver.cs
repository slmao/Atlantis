using System;
using System.Collections.Generic;
using System.Linq;
using Atlantis.Ui.Core.Controllers;
using Atlantis.Ui.Core.Themes;

namespace Atlantis.Ui.Core.Components;

public sealed record UiResolvedDocument(
    UiDocument Resolved,
    IReadOnlyList<UiControllerDefinition> EffectiveControllers,
    IReadOnlyDictionary<string, UiPropProvenance> Provenance,
    IReadOnlyList<UiDiagnostic> Diagnostics);

// Expands component instances, applies overrides/themes/breakpoints cleanly without mutating authored UiDocument JSON.
public static class UiComponentResolver
{
    public static UiResolvedDocument Resolve(
        UiDocument source,
        UiComponentRegistry? components,
        UiThemeRegistry? themes,
        float viewportWidth)
    {
        var diagnostics = new List<UiDiagnostic>();
        var provenance = new Dictionary<string, UiPropProvenance>(StringComparer.Ordinal);
        var controllers = new List<UiControllerDefinition>();
        foreach (UiControllerDefinition c in source.Controllers) controllers.Add(c.DeepClone());

        var activeStack = new HashSet<string>(StringComparer.Ordinal);
        UiNode resolvedRoot = ExpandNode(source.Root, null, components, activeStack, controllers, provenance, diagnostics);

        // Apply active viewport breakpoint overrides (higher precedence than instance overrides).
        foreach (UiBreakpointRule bp in source.Breakpoints)
        {
            if (!bp.Matches(viewportWidth)) continue;
            foreach (var nodeOv in bp.Overrides)
            {
                UiNode? target = resolvedRoot.FindNode(nodeOv.Key);
                if (target is null) continue;
                foreach (var prop in nodeOv.Value)
                {
                    target.Props[prop.Key] = prop.Value.DeepClone();
                    provenance[$"{target.Id}.{prop.Key}"] = UiPropProvenance.BreakpointOverride;
                }
            }
        }

        // Resolve semantic theme $token:<Name> values last across all expanded/overridden properties.
        if (themes is not null)
            themes.ResolveNodeTree(resolvedRoot, source.Theme?.Specifier, diagnostics, provenance);

        var resolvedDoc = new UiDocument
        {
            Schema = source.Schema,
            SchemaVersion = source.SchemaVersion,
            Id = source.Id,
            Canvas = source.Canvas,
            Theme = source.Theme,
            Root = resolvedRoot,
        };
        foreach (UiControllerDefinition c in controllers) resolvedDoc.Controllers.Add(c);
        return new UiResolvedDocument(resolvedDoc, controllers, provenance, diagnostics);
    }

    private static UiNode ExpandNode(
        UiNode node,
        string? idPrefix,
        UiComponentRegistry? components,
        HashSet<string> activeStack,
        List<UiControllerDefinition> controllers,
        Dictionary<string, UiPropProvenance> provenance,
        List<UiDiagnostic> diagnostics)
    {
        string fullId = string.IsNullOrEmpty(idPrefix) ? node.Id : $"{idPrefix}/{node.Id}";

        if (!node.IsComponentInstance)
        {
            var clone = new UiNode
            {
                Id = fullId,
                ItemKey = node.ItemKey,
                Type = node.Type,
                SlotTarget = node.SlotTarget,
            };
            foreach (var kv in node.Props)
            {
                clone.Props[kv.Key] = kv.Value.DeepClone();
                provenance[$"{clone.Id}.{kv.Key}"] = string.IsNullOrEmpty(idPrefix) ? UiPropProvenance.InstanceOverride : UiPropProvenance.ComponentDefault;
            }
            foreach (var b in node.Bindings) clone.Bindings[b.Key] = b.Value;
            foreach (var e in node.Events) clone.Events[e.Key] = e.Value;
            foreach (UiNode child in node.Children)
                clone.Children.Add(ExpandNode(child, idPrefix, components, activeStack, controllers, provenance, diagnostics));
            return clone;
        }

        UiComponentRef compRef = node.Component!;
        if (components is null || !components.TryGet(compRef.Specifier, out UiComponentDefinition? def) || def is null)
        {
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.MissingComponent, $"Component '{compRef.Specifier}' is not registered.", nodeId: fullId));
            return new UiNode { Id = fullId, Type = "Panel", ItemKey = node.ItemKey };
        }
        if (!string.IsNullOrEmpty(compRef.Digest) && !string.Equals(compRef.Digest, def.Digest, StringComparison.Ordinal))
        {
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ComponentDigestMismatch,
                $"Component '{compRef.Specifier}' digest mismatch: expected '{compRef.Digest}', actual '{def.Digest}'.", nodeId: fullId));
        }
        if (!activeStack.Add(compRef.Specifier))
        {
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.CyclicComponentReference, $"Cyclic component reference detected on '{compRef.Specifier}'.", nodeId: fullId));
            return new UiNode { Id = fullId, Type = "Panel", ItemKey = node.ItemKey };
        }

        try
        {
            // Expand template root preserving instance ID on the outer root and prefixing child parts as "<instanceId>/<partId>".
            UiNode expanded = ExpandTemplateNode(def.Root, fullId, isTemplateRoot: true, components, activeStack, controllers, provenance, diagnostics);
            expanded.ItemKey = node.ItemKey ?? expanded.ItemKey;

            // Merge component parameter defaults and instance parameter props onto template root.
            foreach (var param in def.Parameters)
            {
                if (param.Value.DefaultValue is not null && !expanded.Props.ContainsKey(param.Key))
                {
                    expanded.Props[param.Key] = param.Value.DefaultValue.DeepClone();
                    provenance[$"{expanded.Id}.{param.Key}"] = UiPropProvenance.ComponentDefault;
                }
            }
            foreach (var kv in node.Props)
            {
                if (string.Equals(kv.Key, "label", StringComparison.Ordinal) || string.Equals(kv.Key, "labelKey", StringComparison.Ordinal) ||
                    string.Equals(kv.Key, "text", StringComparison.Ordinal))
                {
                    // Propagate common parameter props onto matching part or root.
                    UiNode? labelPart = expanded.FindNode($"{fullId}/label") ?? expanded;
                    labelPart.Props[kv.Key] = kv.Value.DeepClone();
                    provenance[$"{labelPart.Id}.{kv.Key}"] = UiPropProvenance.InstanceOverride;
                }
                else
                {
                    expanded.Props[kv.Key] = kv.Value.DeepClone();
                    provenance[$"{expanded.Id}.{kv.Key}"] = UiPropProvenance.InstanceOverride;
                }
            }

            // Apply stable part overrides (partId -> props) and reject parent-layout-controlled writes.
            foreach (var ov in node.Overrides)
            {
                UiNode? partNode = string.Equals(ov.Key, def.Root.Id, StringComparison.Ordinal)
                    ? expanded
                    : expanded.FindNode($"{fullId}/{ov.Key}");
                if (partNode is null)
                {
                    diagnostics.Add(UiDiagnostic.Error(UiErrorCode.UnknownProperty, $"Override part '{ov.Key}' not found in '{compRef.Specifier}'.", nodeId: fullId, partId: ov.Key));
                    continue;
                }
                expanded.TryFindParent(partNode.Id, out UiNode? partParent, out _, out _);
                foreach (var p in ov.Value)
                {
                    if (partParent is not null && UiWidgetCatalog.Default.IsLayoutControlledByParent(partParent, p.Key))
                    {
                        diagnostics.Add(UiDiagnostic.Error(
                            UiErrorCode.LayoutControlledProperty,
                            $"Override '{ov.Key}.{p.Key}' is controlled by parent '{partParent.Type}' '{partParent.Id}'.",
                            nodeId: fullId, partId: ov.Key, property: p.Key));
                        continue;
                    }
                    partNode.Props[p.Key] = p.Value.DeepClone();
                    provenance[$"{partNode.Id}.{p.Key}"] = UiPropProvenance.InstanceOverride;
                }
            }

            // Validate and inject named slot children into slotTarget containers.
            foreach (var slot in node.Slots)
            {
                if (!def.Slots.TryGetValue(slot.Key, out UiSlotSchema? slotSchema))
                {
                    diagnostics.Add(UiDiagnostic.Error(UiErrorCode.SlotNotFound, $"Slot '{slot.Key}' not declared on '{compRef.Specifier}'.", nodeId: fullId, slot: slot.Key));
                    continue;
                }
                if (slot.Value.Count > slotSchema.MaxCount)
                {
                    diagnostics.Add(UiDiagnostic.Error(UiErrorCode.SlotOccupied, $"Slot '{slot.Key}' allows at most {slotSchema.MaxCount} child(ren).", nodeId: fullId, slot: slot.Key));
                    continue;
                }
                UiNode? slotHost = FindSlotTarget(expanded, slot.Key) ?? expanded;
                foreach (UiNode child in slot.Value)
                {
                    string childType = child.Type ?? child.Component?.Specifier ?? "";
                    if (slotSchema.AllowedTypes is not null && !slotSchema.AllowedTypes.Contains(childType, StringComparer.Ordinal))
                    {
                        diagnostics.Add(UiDiagnostic.Error(UiErrorCode.SlotTypeMismatch, $"Slot '{slot.Key}' rejects '{childType}'.", nodeId: child.Id, slot: slot.Key));
                        continue;
                    }
                    slotHost.Children.Add(ExpandNode(child, null, components, activeStack, controllers, provenance, diagnostics));
                }
            }

            // Route qualified part bindings strictly to declared expanded parts (no silent fallback to root).
            foreach (var b in node.Bindings)
            {
                int dot = b.Key.IndexOf('.');
                if (dot > 0)
                {
                    string partId = b.Key.Substring(0, dot);
                    string port = b.Key.Substring(dot + 1);
                    UiNode? partNode = string.Equals(partId, def.Root.Id, StringComparison.Ordinal)
                        ? expanded
                        : expanded.FindNode($"{fullId}/{partId}");
                    if (partNode is not null)
                        partNode.Bindings[port] = b.Value;
                    else
                        diagnostics.Add(UiDiagnostic.Error(UiErrorCode.UnknownProperty, $"Binding target part '{partId}' not found in '{compRef.Specifier}'.", nodeId: fullId, partId: partId, property: b.Key));
                }
                else
                {
                    UiNode? valuePart = expanded.FindNode($"{fullId}/value");
                    if (valuePart is not null && string.Equals(b.Key, "value", StringComparison.Ordinal))
                        valuePart.Bindings["text"] = b.Value;
                    else
                        expanded.Bindings[b.Key] = b.Value;
                }
            }

            // Route qualified part events strictly to declared expanded parts.
            foreach (var ev in node.Events)
            {
                int dot = ev.Key.IndexOf('.');
                if (dot > 0)
                {
                    string partId = ev.Key.Substring(0, dot);
                    string evName = ev.Key.Substring(dot + 1);
                    UiNode? partNode = string.Equals(partId, def.Root.Id, StringComparison.Ordinal)
                        ? expanded
                        : expanded.FindNode($"{fullId}/{partId}");
                    if (partNode is not null)
                        partNode.Events[evName] = ev.Value;
                    else
                        diagnostics.Add(UiDiagnostic.Error(UiErrorCode.UnknownProperty, $"Event target part '{partId}' not found in '{compRef.Specifier}'.", nodeId: fullId, partId: partId, property: ev.Key));
                }
                else
                {
                    expanded.Events[ev.Key] = ev.Value;
                }
            }

            // Register template controllers prefixed to this instance.
            foreach (UiControllerDefinition ctrl in def.Controllers)
            {
                UiControllerDefinition prefixed = ctrl.DeepClone();
                prefixed.Name = $"{fullId}/{ctrl.Name}";
                foreach (UiControllerGear g in prefixed.Gears)
                    g.Target = string.Equals(g.Target, def.Root.Id, StringComparison.Ordinal) ? fullId : $"{fullId}/{g.Target}";
                controllers.Add(prefixed);
            }

            return expanded;
        }
        finally
        {
            activeStack.Remove(compRef.Specifier);
        }
    }

    private static UiNode ExpandTemplateNode(
        UiNode templateNode,
        string instanceId,
        bool isTemplateRoot,
        UiComponentRegistry components,
        HashSet<string> activeStack,
        List<UiControllerDefinition> controllers,
        Dictionary<string, UiPropProvenance> provenance,
        List<UiDiagnostic> diagnostics)
    {
        if (templateNode.IsComponentInstance)
            return ExpandNode(templateNode, instanceId, components, activeStack, controllers, provenance, diagnostics);

        string id = isTemplateRoot ? instanceId : $"{instanceId}/{templateNode.Id}";
        var clone = new UiNode
        {
            Id = id,
            ItemKey = templateNode.ItemKey,
            Type = templateNode.Type,
            SlotTarget = templateNode.SlotTarget,
        };
        foreach (var kv in templateNode.Props)
        {
            clone.Props[kv.Key] = kv.Value.DeepClone();
            provenance[$"{id}.{kv.Key}"] = UiPropProvenance.ComponentDefault;
        }
        foreach (var b in templateNode.Bindings) clone.Bindings[b.Key] = b.Value;
        foreach (var e in templateNode.Events) clone.Events[e.Key] = e.Value;
        foreach (UiNode child in templateNode.Children)
            clone.Children.Add(ExpandTemplateNode(child, instanceId, false, components, activeStack, controllers, provenance, diagnostics));
        return clone;
    }

    private static UiNode? FindSlotTarget(UiNode node, string slotName)
    {
        if (string.Equals(node.SlotTarget, slotName, StringComparison.Ordinal)) return node;
        foreach (UiNode child in node.Children)
        {
            UiNode? found = FindSlotTarget(child, slotName);
            if (found is not null) return found;
        }
        return null;
    }
}
