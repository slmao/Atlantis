using System;
using System.Collections.Generic;
using System.Globalization;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Components;

namespace Atlantis.Ui.Core;

// Single shared post-expansion validator for authoring commit, preview diff, auto-repair, and CLI packaging (Spec 0248 R3).
public static class UiDocumentValidator
{
    private static readonly HashSet<string> KnownEvents = new(StringComparer.Ordinal)
        { "click", "hover", "focus", "blur", "submit", "change" };

    public static IReadOnlyList<UiDiagnostic> Validate(
        UiDocument document,
        UiWidgetCatalog widgets,
        UiProjectCatalog? projectCatalog = null,
        UiPortCatalog? ports = null)
    {
        var diags = new List<UiDiagnostic>();
        UiPortCatalog? effectivePorts = ports ?? projectCatalog?.BuildPortCatalog();

        // 1. Authoring-tree schema, slot, required-binding, and port checks.
        foreach (UiDiagnostic d in widgets.ValidateDocument(document, effectivePorts))
            diags.Add(d);

        // 2. Validate component definitions' exposedProps against their own template parent layouts (P1-03).
        if (projectCatalog is not null)
        {
            foreach (UiComponentDefinition def in projectCatalog.Components.Components.Values)
                ValidateComponentTemplateConstraints(def, widgets, diags);
        }

        // 3. Validate bindings/events on authoring nodes (covers schema-only component checks without templates).
        ValidateAuthoringBindingsRecursive(document.Root, widgets, projectCatalog, effectivePorts, diags);

        // 4. Expand components & themes and validate expanded part targets, bindings, events, and parent layout constraints.
        if (projectCatalog is not null)
        {
            UiResolvedDocument resolved = UiComponentResolver.Resolve(
                document, projectCatalog.Components, projectCatalog.Themes, (float)document.Canvas.ReferenceWidth);
            diags.AddRange(resolved.Diagnostics);
            ValidateExpandedTreeRecursive(resolved.Resolved.Root, null, widgets, projectCatalog, effectivePorts, diags);
        }

        return diags;
    }

    private static bool ContainsComponentOrTheme(UiDocument doc)
    {
        if (doc.Theme is not null) return true;
        return ContainsComponent(doc.Root);
    }

    private static bool ContainsComponent(UiNode node)
    {
        if (node.Component is not null) return true;
        for (int i = 0; i < node.Children.Count; ++i)
            if (ContainsComponent(node.Children[i])) return true;
        foreach (var list in node.Slots.Values)
            for (int i = 0; i < list.Count; ++i)
                if (ContainsComponent(list[i])) return true;
        return false;
    }

    private static void ValidateComponentTemplateConstraints(
        UiComponentDefinition def, UiWidgetCatalog widgets, List<UiDiagnostic> diags)
    {
        foreach (var kv in def.Parts)
        {
            if (string.Equals(kv.Key, def.Root.Id, StringComparison.Ordinal)) continue;
            if (!def.Root.TryFindParent(kv.Key, out UiNode? parent, out _, out _) || parent is null) continue;
            foreach (string prop in kv.Value.ExposedProps)
            {
                if (widgets.IsLayoutControlledByParent(parent, prop))
                {
                    diags.Add(UiDiagnostic.Error(
                        UiErrorCode.LayoutControlledProperty,
                        $"Component '{def.Specifier}' part '{kv.Key}' exposes '{prop}' while controlled by parent '{parent.Type}' '{parent.Id}'.",
                        nodeId: def.Specifier, partId: kv.Key, property: prop));
                }
            }
        }
    }

    private static void ValidateAuthoringBindingsRecursive(
        UiNode node, UiWidgetCatalog widgets, UiProjectCatalog? projectCatalog, UiPortCatalog? ports, List<UiDiagnostic> diags)
    {
        if (node.Component is not null)
        {
            widgets.TryGetComponent(node.Component.Specifier, out UiComponentSchema? compSchema);
            bool hasTemplate = projectCatalog is not null && projectCatalog.Components.TryGet(node.Component.Specifier, out _);
            if (compSchema is null && !hasTemplate)
            {
                // Already emitted by UiWidgetCatalog.ValidateDocument; skip part checks.
            }
            else if (compSchema is not null)
            {
                foreach (var b in node.Bindings)
                {
                    int dot = b.Key.IndexOf('.');
                    if (dot > 0)
                    {
                        string partId = b.Key.Substring(0, dot);
                        string portName = b.Key.Substring(dot + 1);
                        if (!compSchema.Parts.TryGetValue(partId, out UiComponentPartSchema? part))
                        {
                            // When a projectCatalog template exists, expansion validates exact template parts.
                            if (!hasTemplate)
                                diags.Add(UiDiagnostic.Error(UiErrorCode.UnknownProperty, $"Binding target part '{partId}' not found on '{node.Component.Specifier}'.", nodeId: node.Id, partId: partId, property: b.Key));
                        }
                        else
                        {
                            ValidateBindingPortAndType(node.Id, partId, part.WidgetType, portName, b.Value, projectCatalog, ports, diags);
                        }
                    }
                    else if (!hasTemplate)
                    {
                        string targetType = string.Equals(b.Key, "value", StringComparison.Ordinal) ? "Text" : "Panel";
                        if (compSchema.Parts.TryGetValue("value", out UiComponentPartSchema? vp) && !string.IsNullOrEmpty(vp.WidgetType) && string.Equals(b.Key, "value", StringComparison.Ordinal))
                            targetType = vp.WidgetType;
                        ValidateBindingPortAndType(node.Id, null, targetType, b.Key, b.Value, projectCatalog, ports, diags);
                    }
                }

                foreach (var ev in node.Events)
                {
                    int dot = ev.Key.IndexOf('.');
                    if (dot > 0)
                    {
                        string partId = ev.Key.Substring(0, dot);
                        string evName = ev.Key.Substring(dot + 1);
                        if (!compSchema.Parts.ContainsKey(partId) && !hasTemplate)
                            diags.Add(UiDiagnostic.Error(UiErrorCode.UnknownProperty, $"Event target part '{partId}' not found on '{node.Component.Specifier}'.", nodeId: node.Id, partId: partId, property: ev.Key));
                        if (!KnownEvents.Contains(evName))
                            diags.Add(UiDiagnostic.Error(UiErrorCode.UnknownProperty, $"Unknown event '{evName}' on '{node.Id}'.", nodeId: node.Id, partId: partId, property: ev.Key));
                    }
                    else if (!KnownEvents.Contains(ev.Key))
                    {
                        diags.Add(UiDiagnostic.Error(UiErrorCode.UnknownProperty, $"Unknown event '{ev.Key}' on '{node.Id}'.", nodeId: node.Id, property: ev.Key));
                    }
                }
            }
        }
        else if (!string.IsNullOrEmpty(node.Type))
        {
            foreach (var b in node.Bindings)
                ValidateBindingPortAndType(node.Id, null, node.Type, b.Key, b.Value, projectCatalog, ports, diags);
            foreach (var ev in node.Events)
                if (!KnownEvents.Contains(ev.Key))
                    diags.Add(UiDiagnostic.Error(UiErrorCode.UnknownProperty, $"Unknown event '{ev.Key}' on '{node.Id}'.", nodeId: node.Id, property: ev.Key));
        }

        foreach (UiNode child in node.Children)
            ValidateAuthoringBindingsRecursive(child, widgets, projectCatalog, ports, diags);
        foreach (var list in node.Slots.Values)
            foreach (UiNode child in list)
                ValidateAuthoringBindingsRecursive(child, widgets, projectCatalog, ports, diags);
    }

    private static void ValidateExpandedTreeRecursive(
        UiNode node, UiNode? parent, UiWidgetCatalog widgets, UiProjectCatalog? projectCatalog, UiPortCatalog? ports, List<UiDiagnostic> diags)
    {
        if (parent is not null)
        {
            foreach (var kv in node.Props)
            {
                if (widgets.IsLayoutControlledByParent(parent, kv.Key))
                {
                    diags.Add(UiDiagnostic.Error(
                        UiErrorCode.LayoutControlledProperty,
                        $"Property '{kv.Key}' on '{node.Id}' is controlled by parent '{parent.Type}' '{parent.Id}'.",
                        nodeId: node.Id, property: kv.Key));
                }
            }
        }

        string widgetType = node.Type ?? "Panel";
        foreach (var b in node.Bindings)
            ValidateBindingPortAndType(node.Id, null, widgetType, b.Key, b.Value, projectCatalog, ports, diags);

        foreach (var ev in node.Events)
        {
            if (!KnownEvents.Contains(ev.Key))
                diags.Add(UiDiagnostic.Error(UiErrorCode.UnknownProperty, $"Unknown event '{ev.Key}' on '{node.Id}'.", nodeId: node.Id, property: ev.Key));
            if (ports is not null && !ports.ActionPorts.ContainsKey(ev.Value.Action))
                diags.Add(UiDiagnostic.Error(UiErrorCode.UnknownPort, $"Unknown action port '{ev.Value.Action}'.", nodeId: node.Id, property: ev.Key));
        }

        foreach (UiNode child in node.Children)
            ValidateExpandedTreeRecursive(child, node, widgets, projectCatalog, ports, diags);
    }

    private static void ValidateBindingPortAndType(
        string nodeId, string? partId, string widgetType, string targetProp, string sourcePort,
        UiProjectCatalog? projectCatalog, UiPortCatalog? ports, List<UiDiagnostic> diags)
    {
        if (!TryGetExpectedBindingKinds(widgetType, targetProp, out BindingTargetKind targetKind))
        {
            diags.Add(UiDiagnostic.Error(
                UiErrorCode.UnknownProperty,
                $"Unknown binding target '{targetProp}' on '{widgetType}' node '{nodeId}'.",
                nodeId: nodeId, partId: partId, property: targetProp));
            return;
        }

        UiPropKind? sourceKind = null;
        string? format = null;
        if (projectCatalog is not null && projectCatalog.DataPorts.TryGetValue(sourcePort, out UiCatalogDataPort? cdp))
        {
            sourceKind = cdp.Kind;
            format = cdp.Format;
        }
        else if (ports is not null && ports.DataPorts.TryGetValue(sourcePort, out UiDataPortSchema? ps))
        {
            sourceKind = ps.Kind;
        }

        if (sourceKind is null) return;

        bool compatible = targetKind switch
        {
            BindingTargetKind.Numeric => sourceKind is UiPropKind.Int or UiPropKind.Double,
            BindingTargetKind.Bool => sourceKind is UiPropKind.Bool,
            BindingTargetKind.Color => sourceKind is UiPropKind.Vec4,
            BindingTargetKind.Text => sourceKind is UiPropKind.String or UiPropKind.Int or UiPropKind.Double or UiPropKind.Bool,
            _ => true,
        };

        if (!compatible)
        {
            diags.Add(UiDiagnostic.Error(
                UiErrorCode.InvalidPropertyType,
                $"Binding '{targetProp}' on '{nodeId}' ({widgetType}) expects {targetKind}, incompatible with data port '{sourcePort}' ({sourceKind}).",
                nodeId: nodeId, partId: partId, property: targetProp));
        }

        if (!string.IsNullOrEmpty(format))
        {
            try
            {
                object probe = sourceKind switch
                {
                    UiPropKind.Int => 0L,
                    UiPropKind.Double => 0.0,
                    UiPropKind.Bool => false,
                    _ => string.Empty,
                };
                _ = string.Format(CultureInfo.InvariantCulture, format, probe);
            }
            catch (FormatException)
            {
                diags.Add(UiDiagnostic.Error(
                    UiErrorCode.InvalidPropertyType,
                    $"Data port '{sourcePort}' has invalid format string '{format}'.",
                    nodeId: nodeId, partId: partId, property: targetProp));
            }
        }
    }

    private enum BindingTargetKind { Text, Numeric, Bool, Color }

    private static bool TryGetExpectedBindingKinds(string widgetType, string prop, out BindingTargetKind kind)
    {
        switch (prop)
        {
            case "visible": kind = BindingTargetKind.Bool; return true;
            case "opacity": kind = BindingTargetKind.Numeric; return true;
            case "backgroundColor":
            case "borderColor": kind = BindingTargetKind.Color; return true;
        }

        switch (widgetType)
        {
            case "Text":
                if (prop is "text" or "value") { kind = BindingTargetKind.Text; return true; }
                if (prop is "seconds") { kind = BindingTargetKind.Numeric; return true; }
                if (prop is "color") { kind = BindingTargetKind.Color; return true; }
                break;
            case "Button":
                if (prop is "label" or "text") { kind = BindingTargetKind.Text; return true; }
                if (prop is "disabled") { kind = BindingTargetKind.Bool; return true; }
                if (prop is "textColor") { kind = BindingTargetKind.Color; return true; }
                break;
            case "ProgressBar":
                if (prop is "value" or "passed" or "total") { kind = BindingTargetKind.Numeric; return true; }
                if (prop is "fillColor" or "trackColor") { kind = BindingTargetKind.Color; return true; }
                break;
            case "Image":
                if (prop is "source") { kind = BindingTargetKind.Text; return true; }
                if (prop is "tint") { kind = BindingTargetKind.Color; return true; }
                break;
        }

        kind = BindingTargetKind.Text;
        return false;
    }
}
