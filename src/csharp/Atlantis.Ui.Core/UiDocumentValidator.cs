using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Components;
using Atlantis.Ui.Core.Layout;

namespace Atlantis.Ui.Core;

// Single shared post-expansion validator for authoring commit, preview diff, auto-repair, and CLI packaging (Spec 0249 R3).
public static class UiDocumentValidator
{
    private static readonly HashSet<string> KnownEvents = new(StringComparer.Ordinal)
        { "click", "hover", "focus", "blur", "submit", "change", "select", "open", "close", "cancel", "dragStart", "dragCancel", "drop" };
    private static readonly string[] NavLinkProps = { "navUp", "navDown", "navLeft", "navRight" };
    private static readonly HashSet<string> KnownControllerProps = new(StringComparer.Ordinal)
        { "visible", "open", "disabled", "opacity", "color", "textColor", "backgroundColor", "borderColor", "borderWidth", "text", "label" };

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

        // 3. Validate bindings/events, controllers, animations/transitions, and static layout conflicts on authoring nodes.
        ValidateControllers(document.Controllers, document.Root, diags);
        ValidateAnimationsAndTransitions(document, projectCatalog, effectivePorts, diags);
        ValidateAuthoringBindingsRecursive(document.Root, null, null, document, widgets, projectCatalog, effectivePorts, diags);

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
        UiNode node, UiNode? parent, UiNode? grandParent, UiDocument document, UiWidgetCatalog widgets, UiProjectCatalog? projectCatalog, UiPortCatalog? ports, List<UiDiagnostic> diags)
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
                    if (b.Key.StartsWith("controller.", StringComparison.Ordinal) && b.Key.Length > "controller.".Length)
                    {
                        string ctrlName = b.Key.Substring("controller.".Length);
                        bool hasCtrl = document.Controllers.Any(c => string.Equals(c.Name, ctrlName, StringComparison.Ordinal));
                        if (!hasCtrl && projectCatalog is not null && projectCatalog.Components.TryGet(node.Component.Specifier, out UiComponentDefinition? tplDef) && tplDef is not null)
                            hasCtrl = tplDef.Controllers.Any(c => string.Equals(c.Name, ctrlName, StringComparison.Ordinal));
                        if (hasTemplate && !hasCtrl)
                            diags.Add(UiDiagnostic.Error(UiErrorCode.UnknownProperty, $"Controller '{ctrlName}' not found on '{node.Component.Specifier}' or document.", nodeId: node.Id, property: b.Key));
                        ValidateBindingPortAndType(node.Id, null, "Panel", b.Key, b.Value, projectCatalog, ports, diags);
                        continue;
                    }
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
            ValidateWidgetConstraints(node, parent, grandParent, document, widgets, projectCatalog, ports, diags);
            foreach (var b in node.Bindings)
                ValidateBindingPortAndType(node.Id, null, node.Type, b.Key, b.Value, projectCatalog, ports, diags);
            foreach (var ev in node.Events)
                if (!KnownEvents.Contains(ev.Key))
                    diags.Add(UiDiagnostic.Error(UiErrorCode.UnknownProperty, $"Unknown event '{ev.Key}' on '{node.Id}'.", nodeId: node.Id, property: ev.Key));
        }

        foreach (UiNode child in node.Children)
            ValidateAuthoringBindingsRecursive(child, node, parent, document, widgets, projectCatalog, ports, diags);
        foreach (var list in node.Slots.Values)
            foreach (UiNode child in list)
                ValidateAuthoringBindingsRecursive(child, node, parent, document, widgets, projectCatalog, ports, diags);
    }

    private static void ValidateControllers(IReadOnlyList<Controllers.UiControllerDefinition> controllers, UiNode root, List<UiDiagnostic> diags)
    {
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ctrl in controllers)
        {
            if (string.IsNullOrWhiteSpace(ctrl.Name))
                diags.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, "Controller name must be non-empty.", property: "controllers"));
            else if (!seenNames.Add(ctrl.Name))
                diags.Add(UiDiagnostic.Error(UiErrorCode.DuplicateNodeId, $"Duplicate controller '{ctrl.Name}'.", property: ctrl.Name));

            if (ctrl.Pages.Count == 0)
                diags.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"Controller '{ctrl.Name}' must define at least one page.", property: ctrl.Name));
            else if (!string.IsNullOrEmpty(ctrl.DefaultPage) && !ctrl.Pages.Contains(ctrl.DefaultPage, StringComparer.Ordinal))
                diags.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, $"Controller '{ctrl.Name}' defaultPage '{ctrl.DefaultPage}' is not in pages.", property: ctrl.Name));

            foreach (var gear in ctrl.Gears)
            {
                if (!string.IsNullOrEmpty(gear.Property) && !KnownControllerProps.Contains(gear.Property))
                    diags.Add(UiDiagnostic.Error(UiErrorCode.UnknownProperty, $"Controller '{ctrl.Name}' gear uses unsupported property '{gear.Property}'.", nodeId: gear.Target, property: gear.Property));
                foreach (string pageKey in gear.PageValues.Keys)
                {
                    if (ctrl.Pages.Count > 0 && !ctrl.Pages.Contains(pageKey, StringComparer.Ordinal))
                        diags.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, $"Controller '{ctrl.Name}' gear references unknown page '{pageKey}'.", nodeId: gear.Target, property: gear.Property));
                }
            }
        }
    }

    // Validates M8.5 keyframe timeline tracks, value types, action callbacks, and transition bindings (Spec 0262 R1).
    private static void ValidateAnimationsAndTransitions(
        UiDocument document, UiProjectCatalog? projectCatalog, UiPortCatalog? ports, List<UiDiagnostic> diags)
    {
        foreach (var kv in document.Animations)
        {
            Animations.UiAnimationDefinition anim = kv.Value;
            string name = string.IsNullOrEmpty(anim.Name) ? kv.Key : anim.Name;
            if (anim.DurationSeconds <= 0f)
                diags.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, $"Animation '{name}' duration must be > 0.", property: name));
            if (anim.Tracks.Count == 0)
                diags.Add(UiDiagnostic.Warning(UiErrorCode.InvalidDocument, $"Animation '{name}' has no tracks.", property: name));
            if (ports is not null)
            {
                if (!string.IsNullOrEmpty(anim.OnCompleteAction) && !ports.ActionPorts.ContainsKey(anim.OnCompleteAction))
                    diags.Add(UiDiagnostic.Error(UiErrorCode.UnknownPort, $"Animation '{name}' onComplete action '{anim.OnCompleteAction}' is not declared.", property: "onComplete"));
                if (!string.IsNullOrEmpty(anim.OnCancelAction) && !ports.ActionPorts.ContainsKey(anim.OnCancelAction))
                    diags.Add(UiDiagnostic.Error(UiErrorCode.UnknownPort, $"Animation '{name}' onCancel action '{anim.OnCancelAction}' is not declared.", property: "onCancel"));
            }

            foreach (var tr in anim.Tracks)
            {
                if (string.IsNullOrWhiteSpace(tr.Target) ||
                    (document.Root.FindNode(tr.Target) is null &&
                     !(projectCatalog is not null && UiComponentResolver.TryResolveExpandedPart(document, projectCatalog.Components, tr.Target, out _))))
                {
                    diags.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Animation '{name}' track target '{tr.Target}' was not found.", nodeId: tr.Target, property: name));
                }

                bool expectsVec4 = tr.Property == Animations.UiAnimProperty.Color;
                if (tr.Keyframes.Count == 1)
                {
                    diags.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, $"Animation '{name}' track on '{tr.Target}' keyframes must have at least 2 entries.", nodeId: tr.Target, property: "keyframes"));
                }
                else if (tr.Keyframes.Count >= 2)
                {
                    float prevT = -1f;
                    for (int k = 0; k < tr.Keyframes.Count; ++k)
                    {
                        var kf = tr.Keyframes[k];
                        if (kf.TimeSeconds < 0f)
                            diags.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, $"Animation '{name}' keyframe time {kf.TimeSeconds} must be >= 0.", nodeId: tr.Target, property: "keyframes"));
                        if (prevT >= 0f && kf.TimeSeconds < prevT)
                            diags.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, $"Animation '{name}' keyframe times must be monotonic non-decreasing.", nodeId: tr.Target, property: "keyframes"));
                        prevT = kf.TimeSeconds;
                        ValidateAnimValueKind(name, tr.Target, expectsVec4, kf.Value, diags);
                    }
                }
                else
                {
                    if (tr.DelaySeconds < 0f || tr.DurationSeconds <= 0f)
                        diags.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, $"Animation '{name}' track delay must be >= 0 and duration > 0.", nodeId: tr.Target, property: name));
                    ValidateAnimValueKind(name, tr.Target, expectsVec4, tr.From, diags);
                    ValidateAnimValueKind(name, tr.Target, expectsVec4, tr.To, diags);
                }
            }
        }

        var seenTrans = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tr in document.Transitions)
        {
            if (string.IsNullOrWhiteSpace(tr.Name))
                diags.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, "Transition name must be non-empty.", property: "transitions"));
            else if (!seenTrans.Add(tr.Name))
                diags.Add(UiDiagnostic.Error(UiErrorCode.DuplicateNodeId, $"Duplicate transition '{tr.Name}'.", property: tr.Name));

            if (tr.Trigger is not ("controller" or "overlay" or "manual"))
                diags.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, $"Transition '{tr.Name}' trigger '{tr.Trigger}' must be controller, overlay, or manual.", property: "trigger"));
            if (string.IsNullOrWhiteSpace(tr.Animation) || !document.Animations.ContainsKey(tr.Animation))
                diags.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, $"Transition '{tr.Name}' references unknown animation '{tr.Animation}'.", property: "animation"));

            if (tr.Trigger == "controller" && !document.Controllers.Any(c => string.Equals(c.Name, tr.Source, StringComparison.Ordinal)))
                diags.Add(UiDiagnostic.Warning(UiErrorCode.UnknownProperty, $"Transition '{tr.Name}' references controller '{tr.Source}' not declared on document.", property: "source"));
            else if (tr.Trigger == "overlay" && document.Root.FindNode(tr.Source) is null)
                diags.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Transition '{tr.Name}' references overlay node '{tr.Source}' not found in document.", nodeId: tr.Source, property: "source"));
        }
    }

    private static void ValidateAnimValueKind(string animName, string target, bool expectsVec4, UiPropValue val, List<UiDiagnostic> diags)
    {
        bool ok = expectsVec4 ? val.Kind == UiPropKind.Vec4 : val.Kind is UiPropKind.Double or UiPropKind.Int;
        if (!ok)
            diags.Add(UiDiagnostic.Error(UiErrorCode.InvalidPropertyType, $"Animation '{animName}' value on '{target}' expects {(expectsVec4 ? "Vec4" : "number")}, got {val.Kind}.", nodeId: target, property: animName));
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

    // Validates cross-property, M8.1 control, M8.2 layout conflict, M8.4 overlay, and M8.6 drag/nav constraints (Spec 0255/0258/0260/0264).
    private static void ValidateWidgetConstraints(
        UiNode node, UiNode? parent, UiNode? grandParent, UiDocument document, UiWidgetCatalog widgets, UiProjectCatalog? projectCatalog, UiPortCatalog? ports, List<UiDiagnostic> diags)
    {
        ValidateNodeLayoutConflicts(node, parent, grandParent, diags);
        ValidateDragAndNavLinks(node, document, projectCatalog, diags);
        if (node.Type == "Slider")
        {
            double min = node.Props.TryGetValue("min", out UiPropValue? mn) && mn.Kind is UiPropKind.Double or UiPropKind.Int ? mn.AsDouble() : 0.0;
            double max = node.Props.TryGetValue("max", out UiPropValue? mx) && mx.Kind is UiPropKind.Double or UiPropKind.Int ? mx.AsDouble() : 1.0;
            if (min > max)
                diags.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, $"Slider '{node.Id}' min ({min}) must be <= max ({max}).", nodeId: node.Id, property: "min"));
        }
        else if (node.Type == "Dropdown")
        {
            int optCount = node.Props.TryGetValue("options", out UiPropValue? op) && op.Kind == UiPropKind.StringList ? op.AsStringList().Count : 0;
            if (node.Props.TryGetValue("selectedIndex", out UiPropValue? si) && si.Kind is UiPropKind.Int or UiPropKind.Double)
            {
                int idx = (int)si.AsDouble();
                if (idx < 0 || (optCount > 0 && idx >= optCount))
                    diags.Add(UiDiagnostic.Warning(UiErrorCode.PropertyOutOfRange, $"Dropdown '{node.Id}' selectedIndex ({idx}) is outside options range [0, {Math.Max(0, optCount - 1)}].", nodeId: node.Id, property: "selectedIndex"));
            }
        }
        else if (node.Type is "List" or "Grid")
        {
            if (node.Props.TryGetValue("itemTemplate", out UiPropValue? tpl) && tpl.Kind == UiPropKind.String && !string.IsNullOrWhiteSpace(tpl.AsString()))
            {
                string t = tpl.AsString().Trim();
                bool ok = t.Contains('@')
                    ? (projectCatalog is not null ? projectCatalog.Components.TryGet(t, out _) : widgets.TryGetComponent(t, out _))
                    : (widgets.TryGetWidget(t, out _) || widgets.TryGetComponent(t, out _) ||
                       (projectCatalog is not null && projectCatalog.Components.TryGet(t, out _)));
                if (!ok)
                    diags.Add(UiDiagnostic.Error(UiErrorCode.MissingComponent, $"{node.Type} '{node.Id}' references unknown itemTemplate '{t}'.", nodeId: node.Id, property: "itemTemplate"));
            }
            if (node.Props.TryGetValue("dataSource", out UiPropValue? ds) && ds.Kind == UiPropKind.String && !string.IsNullOrWhiteSpace(ds.AsString()))
            {
                string src = ds.AsString().Trim();
                if (ports is not null && !ports.DataPorts.ContainsKey(src))
                    diags.Add(UiDiagnostic.Error(UiErrorCode.UnknownPort, $"{node.Type} '{node.Id}' dataSource '{src}' is not declared in port catalog.", nodeId: node.Id, property: "dataSource"));
                else
                    ValidateBindingPortAndType(node.Id, null, node.Type, "items", src, projectCatalog, ports, diags);
            }
        }
        else if (node.Type is "Popup" or "Tooltip")
        {
            if (node.Type == "Tooltip")
            {
                if (node.Props.TryGetValue("interactable", out UiPropValue? intr) && intr.Kind == UiPropKind.Bool && intr.AsBool())
                    diags.Add(UiDiagnostic.Warning(UiErrorCode.PropertyOutOfRange, $"Tooltip '{node.Id}' is always click-through; interactable=true is ignored at runtime.", nodeId: node.Id, property: "interactable", suggestion: "Use Popup for interactive floating panels."));
                if (node.Props.TryGetValue("focusable", out UiPropValue? foc) && foc.Kind == UiPropKind.Bool && foc.AsBool())
                    diags.Add(UiDiagnostic.Warning(UiErrorCode.PropertyOutOfRange, $"Tooltip '{node.Id}' is always non-focusable; focusable=true is ignored at runtime.", nodeId: node.Id, property: "focusable", suggestion: "Use Popup for focusable overlays."));
            }
            if (node.Props.TryGetValue("anchorTarget", out UiPropValue? at) && at.Kind == UiPropKind.String && !string.IsNullOrWhiteSpace(at.AsString()))
            {
                string targetId = at.AsString().Trim();
                if (document.Root.FindNode(targetId) is null &&
                    !(projectCatalog is not null && UiComponentResolver.TryResolveExpandedPart(document, projectCatalog.Components, targetId, out _)))
                {
                    diags.Add(UiDiagnostic.Warning(UiErrorCode.NodeNotFound, $"{node.Type} '{node.Id}' anchorTarget '{targetId}' was not found in document.", nodeId: node.Id, property: "anchorTarget"));
                }
            }
        }
    }

    // Validates M8.6 dragPreviewNode and explicit navUp/Down/Left/Right node references (Spec 0264 R1/R4).
    private static void ValidateDragAndNavLinks(UiNode node, UiDocument document, UiProjectCatalog? projectCatalog, List<UiDiagnostic> diags)
    {
        if (node.Props.TryGetValue("dragPreviewNode", out UiPropValue? dp) && dp.Kind == UiPropKind.String && !string.IsNullOrWhiteSpace(dp.AsString()))
        {
            string id = dp.AsString().Trim();
            if (document.Root.FindNode(id) is null &&
                !(projectCatalog is not null && UiComponentResolver.TryResolveExpandedPart(document, projectCatalog.Components, id, out _)))
                diags.Add(UiDiagnostic.Warning(UiErrorCode.NodeNotFound, $"Node '{node.Id}' dragPreviewNode '{id}' was not found in document.", nodeId: node.Id, property: "dragPreviewNode"));
        }
        foreach (string navProp in NavLinkProps)
        {
            if (node.Props.TryGetValue(navProp, out UiPropValue? np) && np.Kind == UiPropKind.String && !string.IsNullOrWhiteSpace(np.AsString()))
            {
                string id = np.AsString().Trim();
                if (document.Root.FindNode(id) is null &&
                    !(projectCatalog is not null && UiComponentResolver.TryResolveExpandedPart(document, projectCatalog.Components, id, out _)))
                    diags.Add(UiDiagnostic.Warning(UiErrorCode.NodeNotFound, $"Node '{node.Id}' {navProp} target '{id}' was not found in document.", nodeId: node.Id, property: navProp));
            }
        }
    }

    private static void ValidateNodeLayoutConflicts(UiNode node, UiNode? parent, UiNode? grandParent, List<UiDiagnostic> diags)
    {
        double minW = 0, minH = 0, maxW = 0, maxH = 0;
        if (node.Props.TryGetValue("minSize", out UiPropValue? mn) && mn.Kind == UiPropKind.Vec2) { var v = mn.AsVec2(); minW = v[0]; minH = v[1]; }
        if (node.Props.TryGetValue("maxSize", out UiPropValue? mx) && mx.Kind == UiPropKind.Vec2) { var v = mx.AsVec2(); maxW = v[0]; maxH = v[1]; }
        if (minW > 0 && maxW > 0 && minW > maxW)
            diags.Add(UiDiagnostic.Error(UiErrorCode.LayoutConflict, $"Node '{node.Id}' minSize width ({minW}) > maxSize width ({maxW}).", nodeId: node.Id, property: "minSize", suggestion: "Ensure minSize[0] <= maxSize[0]."));
        if (minH > 0 && maxH > 0 && minH > maxH)
            diags.Add(UiDiagnostic.Error(UiErrorCode.LayoutConflict, $"Node '{node.Id}' minSize height ({minH}) > maxSize height ({maxH}).", nodeId: node.Id, property: "minSize", suggestion: "Ensure minSize[1] <= maxSize[1]."));

        string wMode = node.Props.TryGetValue("widthMode", out UiPropValue? wm) && wm.Kind == UiPropKind.String ? wm.AsString() : "auto";
        string hMode = node.Props.TryGetValue("heightMode", out UiPropValue? hm) && hm.Kind == UiPropKind.String ? hm.AsString() : "auto";
        string anchor = node.Props.TryGetValue("anchor", out UiPropValue? an) && an.Kind == UiPropKind.String ? an.AsString() : "topLeft";
        bool isFree = parent is not null && parent.Type is not ("Stack" or "List" or "Grid");
        if (isFree && wMode == "fixed" && UiLayoutEngine.StretchesHorizontal(anchor))
            diags.Add(UiDiagnostic.Error(UiErrorCode.LayoutConflict, $"Node '{node.Id}' combines widthMode='fixed' with horizontal-stretch anchor '{anchor}'.", nodeId: node.Id, property: "widthMode"));
        if (isFree && hMode == "fixed" && UiLayoutEngine.StretchesVertical(anchor))
            diags.Add(UiDiagnostic.Error(UiErrorCode.LayoutConflict, $"Node '{node.Id}' combines heightMode='fixed' with vertical-stretch anchor '{anchor}'.", nodeId: node.Id, property: "heightMode"));

        if (node.Type == "Grid" && node.Props.TryGetValue("autoColumns", out UiPropValue? ac) && ac.Kind == UiPropKind.Bool && ac.AsBool() && maxW > 0 &&
            node.Props.TryGetValue("minCellWidth", out UiPropValue? mcw) && mcw.Kind is UiPropKind.Double or UiPropKind.Int && mcw.AsDouble() > maxW)
        {
            diags.Add(UiDiagnostic.Error(UiErrorCode.LayoutConflict, $"Grid '{node.Id}' minCellWidth ({mcw.AsDouble()}) exceeds maxSize width ({maxW}).", nodeId: node.Id, property: "minCellWidth"));
        }

        if (parent is null) return;
        string pWMode = parent.Props.TryGetValue("widthMode", out UiPropValue? pwm) && pwm.Kind == UiPropKind.String ? pwm.AsString() : "auto";
        string pHMode = parent.Props.TryGetValue("heightMode", out UiPropValue? phm) && phm.Kind == UiPropKind.String ? phm.AsString() : "auto";
        string pAnchor = parent.Props.TryGetValue("anchor", out UiPropValue? pan) && pan.Kind == UiPropKind.String ? pan.AsString() : "topLeft";
        double pSizeW = 0, pSizeH = 0;
        if (parent.Props.TryGetValue("size", out UiPropValue? psz) && psz.Kind == UiPropKind.Vec2) { var v = psz.AsVec2(); pSizeW = v[0]; pSizeH = v[1]; }
        bool gpStretchedCrossW = grandParent is { Type: "Stack" } &&
            (!grandParent.Props.TryGetValue("direction", out UiPropValue? gpd) || gpd.Kind != UiPropKind.String || gpd.AsString() != "horizontal") &&
            grandParent.Props.TryGetValue("alignItems", out UiPropValue? gpai) && gpai.Kind == UiPropKind.String && gpai.AsString() == "stretch";
        bool gpStretchedCrossH = grandParent is { Type: "Stack" } &&
            grandParent.Props.TryGetValue("direction", out UiPropValue? gpd2) && gpd2.Kind == UiPropKind.String && gpd2.AsString() == "horizontal" &&
            grandParent.Props.TryGetValue("alignItems", out UiPropValue? gpai2) && gpai2.Kind == UiPropKind.String && gpai2.AsString() == "stretch";
        bool pContentW = pWMode == "content" || (grandParent is not null && parent.Type == "Stack" && pWMode == "auto" && pSizeW <= 0 && !UiLayoutEngine.StretchesHorizontal(pAnchor) && !gpStretchedCrossW);
        bool pContentH = pHMode == "content" || (grandParent is not null && parent.Type == "Stack" && pHMode == "auto" && pSizeH <= 0 && !UiLayoutEngine.StretchesVertical(pAnchor) && !gpStretchedCrossH);
        bool pHorizStack = parent.Type == "Stack" && parent.Props.TryGetValue("direction", out UiPropValue? pd) && pd.Kind == UiPropKind.String && pd.AsString() == "horizontal";
        bool pVertStack = parent.Type == "Stack" && !pHorizStack;
        double grow = node.Props.TryGetValue("grow", out UiPropValue? gr) && gr.Kind is UiPropKind.Double or UiPropKind.Int ? gr.AsDouble() : 0.0;

        if (pContentW && (wMode == "fill" || (isFree && UiLayoutEngine.StretchesHorizontal(anchor)) || (pHorizStack && grow > 0)))
        {
            string prop = wMode == "fill" ? "widthMode" : (isFree && UiLayoutEngine.StretchesHorizontal(anchor) ? "anchor" : "grow");
            diags.Add(UiDiagnostic.Error(UiErrorCode.LayoutConflict,
                $"Mutual width dependency between content-sized parent '{parent.Id}' and child '{node.Id}' ({prop}).",
                nodeId: node.Id, property: prop, suggestion: $"Give parent '{parent.Id}' a fixed/fill width or set '{node.Id}' to fixed/content width."));
        }
        if (pContentH && (hMode == "fill" || (isFree && UiLayoutEngine.StretchesVertical(anchor)) || (pVertStack && grow > 0)))
        {
            string prop = hMode == "fill" ? "heightMode" : (isFree && UiLayoutEngine.StretchesVertical(anchor) ? "anchor" : "grow");
            diags.Add(UiDiagnostic.Error(UiErrorCode.LayoutConflict,
                $"Mutual height dependency between content-sized parent '{parent.Id}' and child '{node.Id}' ({prop}).",
                nodeId: node.Id, property: prop, suggestion: $"Give parent '{parent.Id}' a fixed/fill height or set '{node.Id}' to fixed/content height."));
        }
    }

    private static void ValidateBindingPortAndType(
        string nodeId, string? partId, string widgetType, string targetProp, string sourcePort,
        UiProjectCatalog? projectCatalog, UiPortCatalog? ports, List<UiDiagnostic> diags)
    {
        // Shared bindable-property contract guarantees validator and runtime evaluator never diverge (Spec 0252 R6).
        if (!UiBindableProperties.TryResolve(widgetType, targetProp, out UiBindingSemantic semantic, out _))
        {
            diags.Add(UiDiagnostic.Error(
                UiErrorCode.UnknownProperty,
                $"Unsupported binding target '{targetProp}' on '{widgetType}' node '{nodeId}'.",
                nodeId: nodeId, partId: partId, property: targetProp));
            return;
        }

        string portKey = sourcePort.StartsWith('!') ? sourcePort.Substring(1) : sourcePort;
        UiPropKind? sourceKind = null;
        string? format = null;
        if (projectCatalog is not null && projectCatalog.DataPorts.TryGetValue(portKey, out UiCatalogDataPort? cdp))
        {
            sourceKind = cdp.Kind;
            format = cdp.Format;
        }
        else if (ports is not null && ports.DataPorts.TryGetValue(portKey, out UiDataPortSchema? ps))
        {
            sourceKind = ps.Kind;
        }

        if (sourceKind is null) return;

        if (!UiBindableProperties.IsSourceKindCompatible(semantic, sourceKind.Value))
        {
            diags.Add(UiDiagnostic.Error(
                UiErrorCode.InvalidPropertyType,
                $"Binding '{targetProp}' on '{nodeId}' ({widgetType}) expects {semantic}, incompatible with data port '{portKey}' ({sourceKind}).",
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
                    $"Data port '{portKey}' has invalid format string '{format}'.",
                    nodeId: nodeId, partId: partId, property: targetProp));
            }
        }
    }
}
