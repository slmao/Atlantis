using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Ui.Core.Controllers;
using Atlantis.Ui.Core.Themes;

namespace Atlantis.Ui.Core.Components;

public sealed record UiExpandedPartTarget(
    UiNode InstanceNode,
    UiComponentDefinition Component,
    string PartId,
    UiNode TemplatePart,
    UiNode? ExpandedParent,
    IReadOnlyDictionary<string, UiPropValue> EffectiveProps,
    IReadOnlySet<string> OverriddenProps,
    IReadOnlySet<string>? AllowedOverrideProps);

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

    // Expands a registered component specifier into a reusable virtual cell UiNode subtree (Spec 0272 R4).
    public static UiNode? ExpandVirtualTemplate(
        string specifier,
        string cellRootId,
        UiComponentRegistry? components,
        UiThemeRegistry? themes,
        string? themeSpecifier,
        List<UiDiagnostic> diagnostics)
    {
        if (components is null || string.IsNullOrWhiteSpace(specifier) || !components.TryGet(specifier, out UiComponentDefinition? def) || def is null)
            return null;

        var stub = new UiNode
        {
            Id = cellRootId,
            Component = new UiComponentRef(def.Id, def.Version, def.Digest),
        };
        var activeStack = new HashSet<string>(StringComparer.Ordinal);
        var controllers = new List<UiControllerDefinition>();
        var provenance = new Dictionary<string, UiPropProvenance>(StringComparer.Ordinal);
        UiNode expanded = ExpandNode(stub, null, components, activeStack, controllers, provenance, diagnostics);
        if (themes is not null)
            themes.ResolveNodeTree(expanded, themeSpecifier, diagnostics, provenance);
        return expanded;
    }

    // Resolves an expanded runtime part ID ("<instanceId>/<partId>") back to its authored instance and template part (Spec 0252 R3).
    public static bool TryResolveExpandedPart(
        UiDocument source,
        UiComponentRegistry? components,
        string? expandedNodeId,
        out UiExpandedPartTarget? target)
    {
        target = null;
        if (components is null || string.IsNullOrEmpty(expandedNodeId)) return false;
        int slash = expandedNodeId.IndexOf('/');
        if (slash <= 0 || slash >= expandedNodeId.Length - 1) return false;

        string instanceId = expandedNodeId.Substring(0, slash);
        string partId = expandedNodeId.Substring(slash + 1);
        UiNode? inst = source.Root.FindNode(instanceId);
        if (inst is null || !inst.IsComponentInstance || inst.Component is null) return false;
        if (!components.TryGet(inst.Component.Specifier, out UiComponentDefinition? def) || def is null) return false;

        UiNode? templatePart = string.Equals(partId, def.Root.Id, StringComparison.Ordinal)
            ? def.Root
            : def.Root.FindNode(partId);
        if (templatePart is null) return false;

        UiNode? templateParent = null;
        if (!ReferenceEquals(templatePart, def.Root))
            def.Root.TryFindParent(partId, out templateParent, out _, out _);

        var effective = new Dictionary<string, UiPropValue>(StringComparer.Ordinal);
        foreach (var kv in templatePart.Props) effective[kv.Key] = kv.Value.DeepClone();
        var overridden = new HashSet<string>(StringComparer.Ordinal);
        if (inst.Overrides.TryGetValue(partId, out Dictionary<string, UiPropValue>? ovMap))
        {
            foreach (var kv in ovMap)
            {
                effective[kv.Key] = kv.Value.DeepClone();
                overridden.Add(kv.Key);
            }
        }

        IReadOnlySet<string>? allowed = def.Parts.TryGetValue(partId, out UiComponentPartSchema? partSchema) && partSchema.ExposedProps.Count > 0
            ? partSchema.ExposedProps
            : null;
        target = new UiExpandedPartTarget(inst, def, partId, templatePart, templateParent, effective, overridden, allowed);
        return true;
    }

    // Serializes a UiComponentDefinition to canonical atlantis.ui_component/1 UTF-8 JSON (Spec 0252 R4).
    public static string SerializeComponent(UiComponentDefinition def)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("schema", UiComponentDefinition.CurrentSchema);
            w.WriteString("id", def.Id);
            w.WriteString("version", def.Version);

            if (def.Parameters.Count > 0)
            {
                w.WritePropertyName("params");
                w.WriteStartObject();
                foreach (var kv in def.Parameters.OrderBy(static k => k.Key, StringComparer.Ordinal))
                {
                    w.WritePropertyName(kv.Key);
                    w.WriteStartObject();
                    w.WriteString("kind", kv.Value.Kind.ToString());
                    if (kv.Value.DefaultValue is not null) { w.WritePropertyName("default"); kv.Value.DefaultValue.WriteJson(w); }
                    if (kv.Value.Min.HasValue) w.WriteNumber("min", kv.Value.Min.Value);
                    if (kv.Value.Max.HasValue) w.WriteNumber("max", kv.Value.Max.Value);
                    if (kv.Value.AllowedEnums is { Count: > 0 })
                    {
                        w.WritePropertyName("allowedEnums");
                        w.WriteStartArray();
                        foreach (string ae in kv.Value.AllowedEnums) w.WriteStringValue(ae);
                        w.WriteEndArray();
                    }
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }

            if (def.Parts.Count > 0)
            {
                w.WritePropertyName("parts");
                w.WriteStartObject();
                foreach (var kv in def.Parts.OrderBy(static k => k.Key, StringComparer.Ordinal))
                {
                    w.WritePropertyName(kv.Key);
                    w.WriteStartObject();
                    w.WriteString("widgetType", kv.Value.WidgetType);
                    if (kv.Value.ExposedProps.Count > 0)
                    {
                        w.WritePropertyName("exposedProps");
                        w.WriteStartArray();
                        foreach (string ep in kv.Value.ExposedProps.OrderBy(static x => x, StringComparer.Ordinal)) w.WriteStringValue(ep);
                        w.WriteEndArray();
                    }
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }

            if (def.Slots.Count > 0)
            {
                w.WritePropertyName("slots");
                w.WriteStartObject();
                foreach (var kv in def.Slots.OrderBy(static k => k.Key, StringComparer.Ordinal))
                {
                    w.WritePropertyName(kv.Key);
                    w.WriteStartObject();
                    if (kv.Value.MaxCount < int.MaxValue) w.WriteNumber("maxCount", kv.Value.MaxCount);
                    if (kv.Value.AllowedTypes is { Count: > 0 })
                    {
                        w.WritePropertyName("allowedTypes");
                        w.WriteStartArray();
                        foreach (string at in kv.Value.AllowedTypes) w.WriteStringValue(at);
                        w.WriteEndArray();
                    }
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }

            if (def.RequiredBindings.Count > 0)
            {
                w.WritePropertyName("requiredBindings");
                w.WriteStartArray();
                foreach (string rb in def.RequiredBindings.OrderBy(static x => x, StringComparer.Ordinal)) w.WriteStringValue(rb);
                w.WriteEndArray();
            }

            if (def.Events.Count > 0)
            {
                w.WritePropertyName("events");
                w.WriteStartArray();
                foreach (string ev in def.Events.OrderBy(static x => x, StringComparer.Ordinal)) w.WriteStringValue(ev);
                w.WriteEndArray();
            }

            if (def.Controllers.Count > 0)
            {
                w.WritePropertyName("controllers");
                w.WriteStartArray();
                foreach (UiControllerDefinition ctrl in def.Controllers) ctrl.WriteJson(w);
                w.WriteEndArray();
            }

            w.WritePropertyName("root");
            UiDocumentCodec.WriteNode(w, def.Root);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray()) + "\n";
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

            // Resolve typed component parameters ($param:<name> substitution across template tree + root widget prop fallback) (Spec 0259 R1).
            var resolvedParams = new Dictionary<string, UiPropValue>(StringComparer.Ordinal);
            var instanceProvidedParams = new HashSet<string>(StringComparer.Ordinal);
            foreach (var param in def.Parameters)
            {
                if (param.Value.DefaultValue is not null)
                    resolvedParams[param.Key] = param.Value.DefaultValue.DeepClone();
            }
            foreach (var kv in node.Props)
            {
                resolvedParams[kv.Key] = kv.Value.DeepClone();
                instanceProvidedParams.Add(kv.Key);
            }

            var substitutedParamNames = new HashSet<string>(StringComparer.Ordinal);
            SubstituteParamsRecursive(expanded, resolvedParams, instanceProvidedParams, substitutedParamNames, provenance);

            UiWidgetCatalog.Default.TryGetWidget(expanded.Type ?? "Panel", out UiWidgetSchema? rootWidgetSchema);
            foreach (var param in def.Parameters)
            {
                if (param.Value.DefaultValue is not null && !substitutedParamNames.Contains(param.Key) &&
                    !expanded.Props.ContainsKey(param.Key) && rootWidgetSchema is not null && rootWidgetSchema.Properties.ContainsKey(param.Key))
                {
                    expanded.Props[param.Key] = param.Value.DefaultValue.DeepClone();
                    provenance[$"{expanded.Id}.{param.Key}"] = UiPropProvenance.ComponentDefault;
                }
            }
            foreach (var kv in node.Props)
            {
                if (substitutedParamNames.Contains(kv.Key)) continue;
                if (string.Equals(kv.Key, "label", StringComparison.Ordinal) || string.Equals(kv.Key, "labelKey", StringComparison.Ordinal) ||
                    string.Equals(kv.Key, "text", StringComparison.Ordinal))
                {
                    UiNode? labelPart = expanded.FindNode($"{fullId}/label") ?? expanded;
                    labelPart.Props[kv.Key] = kv.Value.DeepClone();
                    provenance[$"{labelPart.Id}.{kv.Key}"] = UiPropProvenance.InstanceOverride;
                }
                else if (rootWidgetSchema is null || rootWidgetSchema.Properties.ContainsKey(kv.Key))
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

            // Route component-scoped controller.<name> bindings and qualified part bindings cleanly (Spec 0259 R1).
            foreach (var b in node.Bindings)
            {
                if (b.Key.StartsWith("controller.", StringComparison.Ordinal) && b.Key.Length > "controller.".Length)
                {
                    string ctrlName = b.Key.Substring("controller.".Length);
                    bool isTemplateCtrl = def.Controllers.Any(c => string.Equals(c.Name, ctrlName, StringComparison.Ordinal));
                    expanded.Bindings[isTemplateCtrl ? $"controller.{fullId}/{ctrlName}" : b.Key] = b.Value;
                    continue;
                }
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

            // Register template controllers prefixed to this instance (applying optional matching parameter as initial page).
            foreach (UiControllerDefinition ctrl in def.Controllers)
            {
                UiControllerDefinition prefixed = ctrl.DeepClone();
                prefixed.Name = $"{fullId}/{ctrl.Name}";
                if (resolvedParams.TryGetValue(ctrl.Name, out UiPropValue? initPageVal) && initPageVal.Kind == UiPropKind.String &&
                    prefixed.Pages.Contains(initPageVal.AsString(), StringComparer.Ordinal))
                {
                    prefixed.DefaultPage = initPageVal.AsString();
                }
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

    private static void SubstituteParamsRecursive(
        UiNode node,
        Dictionary<string, UiPropValue> resolvedParams,
        HashSet<string> instanceProvidedParams,
        HashSet<string> usedParamNames,
        Dictionary<string, UiPropProvenance> provenance)
    {
        if (node.Props.Count > 0)
        {
            List<string>? keys = null;
            foreach (var kv in node.Props)
                if (kv.Value.Kind == UiPropKind.String && kv.Value.AsString().StartsWith("$param:", StringComparison.Ordinal))
                    (keys ??= new List<string>()).Add(kv.Key);
            if (keys is not null)
            {
                foreach (string propKey in keys)
                {
                    string paramName = node.Props[propKey].AsString().Substring("$param:".Length);
                    if (resolvedParams.TryGetValue(paramName, out UiPropValue? val))
                    {
                        node.Props[propKey] = val.DeepClone();
                        usedParamNames.Add(paramName);
                        provenance[$"{node.Id}.{propKey}"] = instanceProvidedParams.Contains(paramName)
                            ? UiPropProvenance.InstanceOverride
                            : UiPropProvenance.ComponentDefault;
                    }
                }
            }
        }
        foreach (UiNode child in node.Children)
            SubstituteParamsRecursive(child, resolvedParams, instanceProvidedParams, usedParamNames, provenance);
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
