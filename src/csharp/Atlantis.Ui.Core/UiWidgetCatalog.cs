using System;
using System.Collections.Generic;
using System.Linq;

namespace Atlantis.Ui.Core;

public sealed record UiPropSchema(
    string Name,
    UiPropKind Kind,
    UiPropValue? DefaultValue = null,
    double? Min = null,
    double? Max = null,
    IReadOnlyList<string>? AllowedEnums = null,
    bool AllowVec2OrVec4 = false);

public sealed record UiSlotSchema(
    string Name,
    int MaxCount = int.MaxValue,
    IReadOnlyList<string>? AllowedTypes = null);

public sealed record UiWidgetSchema(
    string TypeName,
    bool AllowsChildren,
    IReadOnlyDictionary<string, UiPropSchema> Properties,
    IReadOnlySet<string> Events,
    IReadOnlySet<string> ChildControlledProps);

public sealed record UiComponentPartSchema(
    string PartId,
    string WidgetType,
    IReadOnlySet<string> ExposedProps);

public sealed record UiComponentSchema(
    string Specifier,
    IReadOnlyDictionary<string, UiPropSchema> Parameters,
    IReadOnlyDictionary<string, UiComponentPartSchema> Parts,
    IReadOnlyDictionary<string, UiSlotSchema> Slots,
    IReadOnlySet<string> RequiredBindings,
    IReadOnlySet<string> Events);

public sealed record UiDataPortSchema(string Name, UiPropKind Kind, string? Description = null);
public sealed record UiActionPortSchema(string Name, string? Description = null);

public sealed class UiPortCatalog
{
    public Dictionary<string, UiDataPortSchema> DataPorts { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, UiActionPortSchema> ActionPorts { get; } = new(StringComparer.Ordinal);

    public UiPortCatalog AddData(string name, UiPropKind kind, string? desc = null)
    {
        DataPorts[name] = new UiDataPortSchema(name, kind, desc);
        return this;
    }

    public UiPortCatalog AddAction(string name, string? desc = null)
    {
        ActionPorts[name] = new UiActionPortSchema(name, desc);
        return this;
    }
}

public sealed class UiWidgetCatalog
{
    private static readonly string[] AnchorValues =
    {
        "topLeft", "topCenter", "topRight",
        "centerLeft", "center", "centerRight",
        "bottomLeft", "bottomCenter", "bottomRight",
        "stretch",
        "stretchTop", "stretchBottom", "stretchCenterX",
        "stretchLeft", "stretchRight", "stretchCenterY",
    };
    private static readonly string[] SizeModeValues = { "auto", "fixed", "content", "fill" };
    private static readonly string[] DirectionValues = { "horizontal", "vertical" };
    private static readonly string[] AlignItemsValues = { "start", "center", "end", "stretch" };
    private static readonly string[] JustifyValues = { "start", "center", "end", "spaceBetween" };
    private static readonly string[] TextAlignValues = { "left", "center", "right" };
    private static readonly string[] WrapValues = { "none", "word", "char" };
    private static readonly string[] BlendValues = { "alpha", "premultiplied" };
    private static readonly string[] ProgressDirValues = { "leftToRight", "rightToLeft", "bottomToTop", "topToBottom" };
    private static readonly string[] LayerValues = { "base", "window", "popup", "modal", "tooltip" };
    private static readonly string[] PlacementValues = { "manual", "top", "bottom", "left", "right", "topStart", "topEnd", "bottomStart", "bottomEnd", "center" };
    private static readonly string[] SelectionModeValues = { "single", "multiple", "none" };
    private static readonly string[] TouchArbitrationValues = { "auto", "scrollFirst", "dragFirst" };
    private static readonly HashSet<string> StackControlledProps = new(StringComparer.Ordinal) { "anchor", "inset" };
    private static readonly HashSet<string> EmptySet = new(StringComparer.Ordinal);

    private readonly Dictionary<string, UiWidgetSchema> _widgets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UiComponentSchema> _components = new(StringComparer.Ordinal);

    public static UiWidgetCatalog Default { get; } = CreateDefault();

    public IReadOnlyDictionary<string, UiWidgetSchema> Widgets => _widgets;
    public IReadOnlyDictionary<string, UiComponentSchema> Components => _components;

    public UiWidgetCatalog CloneWithExtensions()
    {
        var copy = new UiWidgetCatalog();
        foreach (var kv in _widgets) copy._widgets[kv.Key] = kv.Value;
        foreach (var kv in _components) copy._components[kv.Key] = kv.Value;
        return copy;
    }

    public void RegisterComponent(UiComponentSchema component) => _components[component.Specifier] = component;

    public bool TryGetWidget(string typeName, out UiWidgetSchema? schema) => _widgets.TryGetValue(typeName, out schema);
    public bool TryGetComponent(string specifier, out UiComponentSchema? schema) => _components.TryGetValue(specifier, out schema);

    public bool IsLayoutControlledByParent(UiNode parent, string propertyName) =>
        parent.Type is not null &&
        _widgets.TryGetValue(parent.Type, out UiWidgetSchema? parentSchema) &&
        parentSchema.ChildControlledProps.Contains(propertyName);

    public void ValidatePropertyValue(UiPropSchema schema, UiPropValue value, string nodeId, string? partId, List<UiDiagnostic> diagnostics)
    {
        if (value.Kind == UiPropKind.String && value.AsString().StartsWith("$token:", StringComparison.Ordinal))
            return;

        bool kindOk = schema.Kind == value.Kind ||
                      (schema.Kind == UiPropKind.Double && value.Kind == UiPropKind.Int) ||
                      (schema.AllowVec2OrVec4 && (value.Kind == UiPropKind.Vec2 || value.Kind == UiPropKind.Vec4));
        if (!kindOk)
        {
            diagnostics.Add(UiDiagnostic.Error(
                UiErrorCode.InvalidPropertyType,
                $"Property '{schema.Name}' expects {schema.Kind}, got {value.Kind}.",
                nodeId: nodeId, partId: partId, property: schema.Name));
            return;
        }

        if (schema.Kind is UiPropKind.Double or UiPropKind.Int)
        {
            double num = value.AsDouble();
            if ((schema.Min.HasValue && num < schema.Min.Value) || (schema.Max.HasValue && num > schema.Max.Value))
                diagnostics.Add(UiDiagnostic.Error(
                    UiErrorCode.PropertyOutOfRange,
                    $"Property '{schema.Name}' value {num} is out of range [{schema.Min}, {schema.Max}].",
                    nodeId: nodeId, partId: partId, property: schema.Name));
        }

        if (schema.AllowedEnums is not null && value.Kind == UiPropKind.String && !schema.AllowedEnums.Contains(value.AsString(), StringComparer.Ordinal))
        {
            diagnostics.Add(UiDiagnostic.Error(
                UiErrorCode.PropertyOutOfRange,
                $"Property '{schema.Name}' value '{value.AsString()}' is not allowed.",
                nodeId: nodeId, partId: partId, property: schema.Name,
                suggestion: $"Use one of: {string.Join(", ", schema.AllowedEnums)}."));
        }

        if (schema.Name is "size" or "minSize" or "maxSize" && value.Kind == UiPropKind.Vec2)
        {
            var v = value.AsVec2();
            if (v[0] < 0 || v[1] < 0)
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, $"{schema.Name} components must be >= 0.", nodeId: nodeId, partId: partId, property: schema.Name));
        }
    }

    public IReadOnlyList<UiDiagnostic> ValidateDocument(UiDocument document, UiPortCatalog? ports = null)
    {
        var diagnostics = new List<UiDiagnostic>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        ValidateNodeRecursive(document.Root, parent: null, seen, ports, diagnostics);
        return diagnostics;
    }

    private void ValidateNodeRecursive(UiNode node, UiNode? parent, HashSet<string> seen, UiPortCatalog? ports, List<UiDiagnostic> diagnostics)
    {
        if (!UiDocumentCodec.IsValidNodeId(node.Id))
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidNodeId, $"Invalid node id '{node.Id}'.", nodeId: node.Id));
        else if (!seen.Add(node.Id))
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.DuplicateNodeId, $"Duplicate node id '{node.Id}'.", nodeId: node.Id));

        if (parent is not null)
        {
            foreach (string prop in node.Props.Keys)
            {
                if (IsLayoutControlledByParent(parent, prop))
                    diagnostics.Add(UiDiagnostic.Error(
                        UiErrorCode.LayoutControlledProperty,
                        $"Property '{prop}' on '{node.Id}' is controlled by parent '{parent.Id}' ({parent.Type}).",
                        nodeId: node.Id, property: prop,
                        suggestion: "Adjust parent Stack layout or child margin/grow instead."));
            }
        }

        if (node.Type is not null)
        {
            if (!_widgets.TryGetValue(node.Type, out UiWidgetSchema? widget))
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.UnknownWidgetType, $"Unknown widget type '{node.Type}'.", nodeId: node.Id));
            else
            {
                foreach (var kv in node.Props)
                {
                    if (!widget.Properties.TryGetValue(kv.Key, out UiPropSchema? ps))
                        diagnostics.Add(UiDiagnostic.Error(UiErrorCode.UnknownProperty, $"Unknown property '{kv.Key}' on '{node.Type}'.", nodeId: node.Id, property: kv.Key));
                    else
                        ValidatePropertyValue(ps, kv.Value, node.Id, null, diagnostics);
                }
                if (!widget.AllowsChildren && node.Children.Count > 0)
                    diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidHierarchy, $"Widget '{node.Type}' does not accept children.", nodeId: node.Id));
            }
        }
        else if (node.Component is not null)
        {
            if (_components.TryGetValue(node.Component.Specifier, out UiComponentSchema? comp))
            {
                foreach (var kv in node.Props)
                {
                    if (comp.Parameters.TryGetValue(kv.Key, out UiPropSchema? ps))
                        ValidatePropertyValue(ps, kv.Value, node.Id, null, diagnostics);
                    else
                        diagnostics.Add(UiDiagnostic.Error(UiErrorCode.UnknownProperty, $"Unknown parameter '{kv.Key}' on '{comp.Specifier}'.", nodeId: node.Id, property: kv.Key));
                }

                foreach (var ov in node.Overrides)
                {
                    if (!comp.Parts.TryGetValue(ov.Key, out UiComponentPartSchema? part))
                    {
                        diagnostics.Add(UiDiagnostic.Error(UiErrorCode.UnknownProperty, $"Unknown part '{ov.Key}' on '{comp.Specifier}'.", nodeId: node.Id, partId: ov.Key));
                        continue;
                    }
                    _widgets.TryGetValue(part.WidgetType, out UiWidgetSchema? partWidget);
                    foreach (var prop in ov.Value)
                    {
                        if (!part.ExposedProps.Contains(prop.Key))
                            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.UnknownProperty, $"Part '{ov.Key}' does not expose '{prop.Key}'.", nodeId: node.Id, partId: ov.Key, property: prop.Key));
                        else if (partWidget is not null && partWidget.Properties.TryGetValue(prop.Key, out UiPropSchema? ps))
                            ValidatePropertyValue(ps, prop.Value, node.Id, ov.Key, diagnostics);
                    }
                }

                foreach (var slot in node.Slots)
                {
                    if (!comp.Slots.TryGetValue(slot.Key, out UiSlotSchema? slotSchema))
                    {
                        diagnostics.Add(UiDiagnostic.Error(UiErrorCode.SlotNotFound, $"Unknown slot '{slot.Key}' on '{comp.Specifier}'.", nodeId: node.Id, slot: slot.Key));
                        continue;
                    }
                    if (slot.Value.Count > slotSchema.MaxCount)
                        diagnostics.Add(UiDiagnostic.Error(UiErrorCode.SlotOccupied, $"Slot '{slot.Key}' allows at most {slotSchema.MaxCount} child(ren).", nodeId: node.Id, slot: slot.Key));
                    if (slotSchema.AllowedTypes is not null)
                    {
                        foreach (UiNode child in slot.Value)
                        {
                            string kind = child.Type ?? child.Component?.Specifier ?? string.Empty;
                            if (!slotSchema.AllowedTypes.Contains(kind, StringComparer.Ordinal))
                                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.SlotTypeMismatch, $"Slot '{slot.Key}' does not accept '{kind}'.", nodeId: child.Id, slot: slot.Key));
                        }
                    }
                }

                foreach (string req in comp.RequiredBindings)
                {
                    if (!node.Bindings.ContainsKey(req))
                        diagnostics.Add(UiDiagnostic.Error(UiErrorCode.MissingBinding, $"Missing required binding '{req}' on '{node.Id}'.", nodeId: node.Id, property: req));
                }
            }
            else
            {
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.MissingComponent, $"Component '{node.Component.Specifier}' is not registered.", nodeId: node.Id));
            }
        }

        if (ports is not null)
        {
            foreach (var b in node.Bindings)
            {
                if (!ports.DataPorts.ContainsKey(b.Value))
                    diagnostics.Add(UiDiagnostic.Error(UiErrorCode.UnknownPort, $"Unknown data port '{b.Value}'.", nodeId: node.Id, property: b.Key));
            }
            foreach (var ev in node.Events)
            {
                if (!ports.ActionPorts.ContainsKey(ev.Value.Action))
                    diagnostics.Add(UiDiagnostic.Error(UiErrorCode.UnknownPort, $"Unknown action port '{ev.Value.Action}'.", nodeId: node.Id, property: ev.Key));
            }
        }

        foreach (UiNode child in node.Children)
            ValidateNodeRecursive(child, node, seen, ports, diagnostics);
        foreach (var slot in node.Slots.Values)
            foreach (UiNode child in slot)
                ValidateNodeRecursive(child, node, seen, ports, diagnostics);
    }

    private static Dictionary<string, UiPropSchema> BaseProps(bool defaultInteractable = false, bool defaultClip = false)
    {
        var p = new Dictionary<string, UiPropSchema>(StringComparer.Ordinal);
        void Add(UiPropSchema s) => p[s.Name] = s;
        Add(new("anchor", UiPropKind.String, UiPropValue.FromString("topLeft"), AllowedEnums: AnchorValues));
        Add(new("inset", UiPropKind.Vec2, UiPropValue.FromVec2(0, 0), AllowVec2OrVec4: true));
        Add(new("size", UiPropKind.Vec2, UiPropValue.FromVec2(0, 0)));
        Add(new("widthMode", UiPropKind.String, UiPropValue.FromString("auto"), AllowedEnums: SizeModeValues));
        Add(new("heightMode", UiPropKind.String, UiPropValue.FromString("auto"), AllowedEnums: SizeModeValues));
        Add(new("minSize", UiPropKind.Vec2, UiPropValue.FromVec2(0, 0)));
        Add(new("maxSize", UiPropKind.Vec2, UiPropValue.FromVec2(0, 0)));
        Add(new("margin", UiPropKind.Vec4, UiPropValue.FromVec4(0, 0, 0, 0)));
        Add(new("grow", UiPropKind.Double, UiPropValue.FromDouble(0), Min: 0));
        Add(new("visible", UiPropKind.Bool, UiPropValue.FromBool(true)));
        Add(new("interactable", UiPropKind.Bool, UiPropValue.FromBool(defaultInteractable)));
        Add(new("focusable", UiPropKind.Bool, UiPropValue.FromBool(defaultInteractable)));
        Add(new("clipContent", UiPropKind.Bool, UiPropValue.FromBool(defaultClip)));
        Add(new("opacity", UiPropKind.Double, UiPropValue.FromDouble(1.0), Min: 0.0, Max: 1.0));
        Add(new("zIndex", UiPropKind.Int, UiPropValue.FromInt(0)));
        Add(new("accessibilityLabel", UiPropKind.String, UiPropValue.FromString(string.Empty)));
        Add(new("backgroundColor", UiPropKind.Vec4, UiPropValue.FromVec4(0, 0, 0, 0)));
        Add(new("borderColor", UiPropKind.Vec4, UiPropValue.FromVec4(0, 0, 0, 0)));
        Add(new("borderWidth", UiPropKind.Double, UiPropValue.FromDouble(0), Min: 0));
        Add(new("styleToken", UiPropKind.String, UiPropValue.FromString(string.Empty)));
        // Spec 0264 (UI-M8.6): opt-in drag-and-drop and explicit 2D focus-navigation properties.
        Add(new("draggable", UiPropKind.Bool, UiPropValue.FromBool(false)));
        Add(new("dragPayloadType", UiPropKind.String, UiPropValue.FromString(string.Empty)));
        Add(new("dropAcceptTypes", UiPropKind.StringList, UiPropValue.FromStringList(Array.Empty<string>())));
        Add(new("dragThreshold", UiPropKind.Double, UiPropValue.FromDouble(8), Min: 0));
        Add(new("dragPreviewNode", UiPropKind.String, UiPropValue.FromString(string.Empty)));
        Add(new("navUp", UiPropKind.String, UiPropValue.FromString(string.Empty)));
        Add(new("navDown", UiPropKind.String, UiPropValue.FromString(string.Empty)));
        Add(new("navLeft", UiPropKind.String, UiPropValue.FromString(string.Empty)));
        Add(new("navRight", UiPropKind.String, UiPropValue.FromString(string.Empty)));
        return p;
    }

    private static UiWidgetCatalog CreateDefault()
    {
        var cat = new UiWidgetCatalog();

        var panel = BaseProps();
        panel["padding"] = new("padding", UiPropKind.Vec4, UiPropValue.FromVec4(0, 0, 0, 0));
        cat._widgets["Panel"] = new("Panel", true, panel, new HashSet<string>(StringComparer.Ordinal) { "click", "hover", "dragStart", "dragCancel", "drop" }, EmptySet);

        var stack = BaseProps();
        stack["direction"] = new("direction", UiPropKind.String, UiPropValue.FromString("vertical"), AllowedEnums: DirectionValues);
        stack["padding"] = new("padding", UiPropKind.Vec4, UiPropValue.FromVec4(0, 0, 0, 0));
        stack["gap"] = new("gap", UiPropKind.Double, UiPropValue.FromDouble(0), Min: 0);
        stack["alignItems"] = new("alignItems", UiPropKind.String, UiPropValue.FromString("start"), AllowedEnums: AlignItemsValues);
        stack["justifyContent"] = new("justifyContent", UiPropKind.String, UiPropValue.FromString("start"), AllowedEnums: JustifyValues);
        cat._widgets["Stack"] = new("Stack", true, stack, EmptySet, StackControlledProps);

        var scroll = BaseProps(defaultClip: true);
        scroll["scrollX"] = new("scrollX", UiPropKind.Bool, UiPropValue.FromBool(false));
        scroll["scrollY"] = new("scrollY", UiPropKind.Bool, UiPropValue.FromBool(true));
        scroll["padding"] = new("padding", UiPropKind.Vec4, UiPropValue.FromVec4(0, 0, 0, 0));
        scroll["touchScrollArbitration"] = new("touchScrollArbitration", UiPropKind.String, UiPropValue.FromString("auto"), AllowedEnums: TouchArbitrationValues);
        cat._widgets["ScrollView"] = new("ScrollView", true, scroll, EmptySet, EmptySet);

        var text = BaseProps();
        text["text"] = new("text", UiPropKind.String, UiPropValue.FromString(string.Empty));
        text["textKey"] = new("textKey", UiPropKind.String, UiPropValue.FromString(string.Empty));
        text["font"] = new("font", UiPropKind.String, UiPropValue.FromString("default"));
        text["fontSize"] = new("fontSize", UiPropKind.Double, UiPropValue.FromDouble(16), Min: 1);
        text["color"] = new("color", UiPropKind.Vec4, UiPropValue.FromVec4(1, 1, 1, 1));
        text["align"] = new("align", UiPropKind.String, UiPropValue.FromString("left"), AllowedEnums: TextAlignValues);
        text["wrap"] = new("wrap", UiPropKind.String, UiPropValue.FromString("word"), AllowedEnums: WrapValues);
        text["lineHeight"] = new("lineHeight", UiPropKind.Double, UiPropValue.FromDouble(1.2), Min: 0.5);
        cat._widgets["Text"] = new("Text", false, text, EmptySet, EmptySet);

        var image = BaseProps();
        image["source"] = new("source", UiPropKind.String, UiPropValue.FromString(string.Empty));
        image["tint"] = new("tint", UiPropKind.Vec4, UiPropValue.FromVec4(1, 1, 1, 1));
        image["sliceInsets"] = new("sliceInsets", UiPropKind.Vec4, UiPropValue.FromVec4(0, 0, 0, 0));
        image["preserveAspect"] = new("preserveAspect", UiPropKind.Bool, UiPropValue.FromBool(false));
        image["blendMode"] = new("blendMode", UiPropKind.String, UiPropValue.FromString("alpha"), AllowedEnums: BlendValues);
        cat._widgets["Image"] = new("Image", false, image, EmptySet, EmptySet);

        var button = BaseProps(defaultInteractable: true);
        button["label"] = new("label", UiPropKind.String, UiPropValue.FromString(string.Empty));
        button["labelKey"] = new("labelKey", UiPropKind.String, UiPropValue.FromString(string.Empty));
        button["font"] = new("font", UiPropKind.String, UiPropValue.FromString("default"));
        button["fontSize"] = new("fontSize", UiPropKind.Double, UiPropValue.FromDouble(16), Min: 1);
        button["textColor"] = new("textColor", UiPropKind.Vec4, UiPropValue.FromVec4(1, 1, 1, 1));
        button["hoverColor"] = new("hoverColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.25, 0.30, 0.38, 1));
        button["pressedColor"] = new("pressedColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.15, 0.20, 0.28, 1));
        button["disabledColor"] = new("disabledColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.2, 0.2, 0.2, 0.6));
        button["disabled"] = new("disabled", UiPropKind.Bool, UiPropValue.FromBool(false));
        cat._widgets["Button"] = new("Button", true, button, new HashSet<string>(StringComparer.Ordinal) { "click", "focus", "blur", "dragStart", "dragCancel", "drop" }, EmptySet);

        var progress = BaseProps();
        progress["value"] = new("value", UiPropKind.Double, UiPropValue.FromDouble(0), Min: 0, Max: 1);
        progress["fillColor"] = new("fillColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.2, 0.82, 0.96, 1));
        progress["trackColor"] = new("trackColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.08, 0.1, 0.14, 0.9));
        progress["direction"] = new("direction", UiPropKind.String, UiPropValue.FromString("leftToRight"), AllowedEnums: ProgressDirValues);
        cat._widgets["ProgressBar"] = new("ProgressBar", false, progress, EmptySet, EmptySet);

        // Spec 0255 (UI-M8.1): inventory & settings controls (Toggle, Slider, Dropdown, InputField, List, Grid).
        var toggle = BaseProps(defaultInteractable: true);
        toggle["checked"] = new("checked", UiPropKind.Bool, UiPropValue.FromBool(false));
        toggle["label"] = new("label", UiPropKind.String, UiPropValue.FromString(string.Empty));
        toggle["labelKey"] = new("labelKey", UiPropKind.String, UiPropValue.FromString(string.Empty));
        toggle["font"] = new("font", UiPropKind.String, UiPropValue.FromString("default"));
        toggle["fontSize"] = new("fontSize", UiPropKind.Double, UiPropValue.FromDouble(16), Min: 1);
        toggle["textColor"] = new("textColor", UiPropKind.Vec4, UiPropValue.FromVec4(1, 1, 1, 1));
        toggle["onColor"] = new("onColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.22, 0.72, 0.46, 1));
        toggle["offColor"] = new("offColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.20, 0.23, 0.30, 1));
        toggle["knobColor"] = new("knobColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.96, 0.98, 1, 1));
        toggle["disabledColor"] = new("disabledColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.2, 0.2, 0.2, 0.6));
        toggle["disabled"] = new("disabled", UiPropKind.Bool, UiPropValue.FromBool(false));
        cat._widgets["Toggle"] = new("Toggle", false, toggle, new HashSet<string>(StringComparer.Ordinal) { "change", "click", "focus", "blur" }, EmptySet);

        var slider = BaseProps(defaultInteractable: true);
        slider["value"] = new("value", UiPropKind.Double, UiPropValue.FromDouble(0.5));
        slider["min"] = new("min", UiPropKind.Double, UiPropValue.FromDouble(0));
        slider["max"] = new("max", UiPropKind.Double, UiPropValue.FromDouble(1));
        slider["step"] = new("step", UiPropKind.Double, UiPropValue.FromDouble(0), Min: 0);
        slider["fillColor"] = new("fillColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.24, 0.60, 0.96, 1));
        slider["trackColor"] = new("trackColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.14, 0.16, 0.22, 1));
        slider["thumbColor"] = new("thumbColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.95, 0.97, 1, 1));
        slider["disabledColor"] = new("disabledColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.2, 0.2, 0.2, 0.6));
        slider["disabled"] = new("disabled", UiPropKind.Bool, UiPropValue.FromBool(false));
        cat._widgets["Slider"] = new("Slider", false, slider, new HashSet<string>(StringComparer.Ordinal) { "change", "focus", "blur" }, EmptySet);

        var dropdown = BaseProps(defaultInteractable: true);
        dropdown["options"] = new("options", UiPropKind.StringList, UiPropValue.FromStringList(Array.Empty<string>()));
        dropdown["selectedIndex"] = new("selectedIndex", UiPropKind.Int, UiPropValue.FromInt(0), Min: 0);
        dropdown["placeholder"] = new("placeholder", UiPropKind.String, UiPropValue.FromString("Select..."));
        dropdown["font"] = new("font", UiPropKind.String, UiPropValue.FromString("default"));
        dropdown["fontSize"] = new("fontSize", UiPropKind.Double, UiPropValue.FromDouble(16), Min: 1);
        dropdown["textColor"] = new("textColor", UiPropKind.Vec4, UiPropValue.FromVec4(1, 1, 1, 1));
        dropdown["hoverColor"] = new("hoverColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.24, 0.34, 0.50, 1));
        dropdown["popupBackgroundColor"] = new("popupBackgroundColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.12, 0.14, 0.20, 0.98));
        dropdown["disabledColor"] = new("disabledColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.2, 0.2, 0.2, 0.6));
        dropdown["disabled"] = new("disabled", UiPropKind.Bool, UiPropValue.FromBool(false));
        cat._widgets["Dropdown"] = new("Dropdown", false, dropdown, new HashSet<string>(StringComparer.Ordinal) { "change", "focus", "blur" }, EmptySet);

        var inputField = BaseProps(defaultInteractable: true);
        inputField["text"] = new("text", UiPropKind.String, UiPropValue.FromString(string.Empty));
        inputField["placeholder"] = new("placeholder", UiPropKind.String, UiPropValue.FromString(string.Empty));
        inputField["placeholderKey"] = new("placeholderKey", UiPropKind.String, UiPropValue.FromString(string.Empty));
        inputField["maxLength"] = new("maxLength", UiPropKind.Int, UiPropValue.FromInt(0), Min: 0);
        inputField["readOnly"] = new("readOnly", UiPropKind.Bool, UiPropValue.FromBool(false));
        inputField["font"] = new("font", UiPropKind.String, UiPropValue.FromString("default"));
        inputField["fontSize"] = new("fontSize", UiPropKind.Double, UiPropValue.FromDouble(16), Min: 1);
        inputField["textColor"] = new("textColor", UiPropKind.Vec4, UiPropValue.FromVec4(1, 1, 1, 1));
        inputField["placeholderColor"] = new("placeholderColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.58, 0.63, 0.72, 1));
        inputField["caretColor"] = new("caretColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.36, 0.76, 1, 1));
        inputField["disabledColor"] = new("disabledColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.2, 0.2, 0.2, 0.6));
        inputField["disabled"] = new("disabled", UiPropKind.Bool, UiPropValue.FromBool(false));
        cat._widgets["InputField"] = new("InputField", false, inputField, new HashSet<string>(StringComparer.Ordinal) { "change", "submit", "focus", "blur" }, EmptySet);

        var list = BaseProps(defaultClip: true);
        list["itemHeight"] = new("itemHeight", UiPropKind.Double, UiPropValue.FromDouble(44), Min: 8);
        list["gap"] = new("gap", UiPropKind.Double, UiPropValue.FromDouble(4), Min: 0);
        list["padding"] = new("padding", UiPropKind.Vec4, UiPropValue.FromVec4(0, 0, 0, 0));
        list["itemTemplate"] = new("itemTemplate", UiPropKind.String, UiPropValue.FromString(string.Empty));
        list["dataSource"] = new("dataSource", UiPropKind.String, UiPropValue.FromString(string.Empty));
        list["selectedKey"] = new("selectedKey", UiPropKind.String, UiPropValue.FromString(string.Empty));
        list["selectionMode"] = new("selectionMode", UiPropKind.String, UiPropValue.FromString("single"), AllowedEnums: SelectionModeValues);
        list["touchScrollArbitration"] = new("touchScrollArbitration", UiPropKind.String, UiPropValue.FromString("auto"), AllowedEnums: TouchArbitrationValues);
        cat._widgets["List"] = new("List", true, list, new HashSet<string>(StringComparer.Ordinal) { "select", "click", "dragStart", "dragCancel", "drop" }, StackControlledProps);

        var grid = BaseProps(defaultClip: true);
        grid["columns"] = new("columns", UiPropKind.Int, UiPropValue.FromInt(4), Min: 1);
        grid["autoColumns"] = new("autoColumns", UiPropKind.Bool, UiPropValue.FromBool(false));
        grid["minCellWidth"] = new("minCellWidth", UiPropKind.Double, UiPropValue.FromDouble(0), Min: 0);
        grid["maxColumns"] = new("maxColumns", UiPropKind.Int, UiPropValue.FromInt(0), Min: 0);
        grid["cellSize"] = new("cellSize", UiPropKind.Vec2, UiPropValue.FromVec2(96, 96));
        grid["columnGap"] = new("columnGap", UiPropKind.Double, UiPropValue.FromDouble(8), Min: 0);
        grid["rowGap"] = new("rowGap", UiPropKind.Double, UiPropValue.FromDouble(8), Min: 0);
        grid["padding"] = new("padding", UiPropKind.Vec4, UiPropValue.FromVec4(0, 0, 0, 0));
        grid["itemTemplate"] = new("itemTemplate", UiPropKind.String, UiPropValue.FromString(string.Empty));
        grid["dataSource"] = new("dataSource", UiPropKind.String, UiPropValue.FromString(string.Empty));
        grid["selectedKey"] = new("selectedKey", UiPropKind.String, UiPropValue.FromString(string.Empty));
        grid["selectionMode"] = new("selectionMode", UiPropKind.String, UiPropValue.FromString("single"), AllowedEnums: SelectionModeValues);
        grid["touchScrollArbitration"] = new("touchScrollArbitration", UiPropKind.String, UiPropValue.FromString("auto"), AllowedEnums: TouchArbitrationValues);
        cat._widgets["Grid"] = new("Grid", true, grid, new HashSet<string>(StringComparer.Ordinal) { "select", "click", "dragStart", "dragCancel", "drop" }, StackControlledProps);

        // Spec 0260 (UI-M8.4): overlay widgets (Window, Popup, Modal, Tooltip) with z-layering & focus scoping.
        var window = BaseProps();
        window["open"] = new("open", UiPropKind.Bool, UiPropValue.FromBool(true));
        window["title"] = new("title", UiPropKind.String, UiPropValue.FromString(string.Empty));
        window["titleKey"] = new("titleKey", UiPropKind.String, UiPropValue.FromString(string.Empty));
        window["font"] = new("font", UiPropKind.String, UiPropValue.FromString("default"));
        window["fontSize"] = new("fontSize", UiPropKind.Double, UiPropValue.FromDouble(16), Min: 1);
        window["titleColor"] = new("titleColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.95, 0.97, 1, 1));
        window["headerColor"] = new("headerColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.13, 0.16, 0.24, 0.98));
        window["headerHeight"] = new("headerHeight", UiPropKind.Double, UiPropValue.FromDouble(36), Min: 0);
        window["closable"] = new("closable", UiPropKind.Bool, UiPropValue.FromBool(true));
        window["padding"] = new("padding", UiPropKind.Vec4, UiPropValue.FromVec4(12, 12, 12, 12));
        window["layer"] = new("layer", UiPropKind.String, UiPropValue.FromString("window"), AllowedEnums: LayerValues);
        window["focusScope"] = new("focusScope", UiPropKind.Bool, UiPropValue.FromBool(false));
        window["blockBehind"] = new("blockBehind", UiPropKind.Bool, UiPropValue.FromBool(true));
        cat._widgets["Window"] = new("Window", true, window, new HashSet<string>(StringComparer.Ordinal) { "open", "close", "cancel", "focus", "blur", "click", "dragStart", "dragCancel", "drop" }, EmptySet);

        var popup = BaseProps();
        popup["open"] = new("open", UiPropKind.Bool, UiPropValue.FromBool(true));
        popup["layer"] = new("layer", UiPropKind.String, UiPropValue.FromString("popup"), AllowedEnums: LayerValues);
        popup["placement"] = new("placement", UiPropKind.String, UiPropValue.FromString("bottomStart"), AllowedEnums: PlacementValues);
        popup["anchorTarget"] = new("anchorTarget", UiPropKind.String, UiPropValue.FromString(string.Empty));
        popup["offset"] = new("offset", UiPropKind.Vec2, UiPropValue.FromVec2(0, 6));
        popup["dismissOnOutsideClick"] = new("dismissOnOutsideClick", UiPropKind.Bool, UiPropValue.FromBool(true));
        popup["dismissOnEscape"] = new("dismissOnEscape", UiPropKind.Bool, UiPropValue.FromBool(true));
        popup["trapFocus"] = new("trapFocus", UiPropKind.Bool, UiPropValue.FromBool(true));
        popup["padding"] = new("padding", UiPropKind.Vec4, UiPropValue.FromVec4(10, 10, 10, 10));
        cat._widgets["Popup"] = new("Popup", true, popup, new HashSet<string>(StringComparer.Ordinal) { "open", "close", "cancel", "click" }, EmptySet);

        var modal = BaseProps();
        modal["open"] = new("open", UiPropKind.Bool, UiPropValue.FromBool(true));
        modal["title"] = new("title", UiPropKind.String, UiPropValue.FromString(string.Empty));
        modal["titleKey"] = new("titleKey", UiPropKind.String, UiPropValue.FromString(string.Empty));
        modal["font"] = new("font", UiPropKind.String, UiPropValue.FromString("default"));
        modal["fontSize"] = new("fontSize", UiPropKind.Double, UiPropValue.FromDouble(16), Min: 1);
        modal["titleColor"] = new("titleColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.96, 0.98, 1, 1));
        modal["headerColor"] = new("headerColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.15, 0.18, 0.27, 0.98));
        modal["headerHeight"] = new("headerHeight", UiPropKind.Double, UiPropValue.FromDouble(36), Min: 0);
        modal["closable"] = new("closable", UiPropKind.Bool, UiPropValue.FromBool(true));
        modal["layer"] = new("layer", UiPropKind.String, UiPropValue.FromString("modal"), AllowedEnums: LayerValues);
        modal["backdropColor"] = new("backdropColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.02, 0.03, 0.06, 0.68));
        modal["dismissOnBackdrop"] = new("dismissOnBackdrop", UiPropKind.Bool, UiPropValue.FromBool(false));
        modal["dismissOnEscape"] = new("dismissOnEscape", UiPropKind.Bool, UiPropValue.FromBool(true));
        modal["trapFocus"] = new("trapFocus", UiPropKind.Bool, UiPropValue.FromBool(true));
        modal["padding"] = new("padding", UiPropKind.Vec4, UiPropValue.FromVec4(14, 14, 14, 14));
        cat._widgets["Modal"] = new("Modal", true, modal, new HashSet<string>(StringComparer.Ordinal) { "open", "close", "cancel", "click" }, EmptySet);

        var tooltip = BaseProps();
        tooltip["open"] = new("open", UiPropKind.Bool, UiPropValue.FromBool(true));
        tooltip["text"] = new("text", UiPropKind.String, UiPropValue.FromString(string.Empty));
        tooltip["textKey"] = new("textKey", UiPropKind.String, UiPropValue.FromString(string.Empty));
        tooltip["font"] = new("font", UiPropKind.String, UiPropValue.FromString("default"));
        tooltip["fontSize"] = new("fontSize", UiPropKind.Double, UiPropValue.FromDouble(14), Min: 1);
        tooltip["textColor"] = new("textColor", UiPropKind.Vec4, UiPropValue.FromVec4(0.95, 0.97, 1, 1));
        tooltip["wrap"] = new("wrap", UiPropKind.String, UiPropValue.FromString("word"), AllowedEnums: WrapValues);
        tooltip["align"] = new("align", UiPropKind.String, UiPropValue.FromString("left"), AllowedEnums: TextAlignValues);
        tooltip["lineHeight"] = new("lineHeight", UiPropKind.Double, UiPropValue.FromDouble(1.2), Min: 0.5);
        tooltip["layer"] = new("layer", UiPropKind.String, UiPropValue.FromString("tooltip"), AllowedEnums: LayerValues);
        tooltip["placement"] = new("placement", UiPropKind.String, UiPropValue.FromString("top"), AllowedEnums: PlacementValues);
        tooltip["anchorTarget"] = new("anchorTarget", UiPropKind.String, UiPropValue.FromString(string.Empty));
        tooltip["offset"] = new("offset", UiPropKind.Vec2, UiPropValue.FromVec2(0, 8));
        tooltip["padding"] = new("padding", UiPropKind.Vec4, UiPropValue.FromVec4(10, 6, 10, 6));
        cat._widgets["Tooltip"] = new("Tooltip", true, tooltip, EmptySet, EmptySet);

        return cat;
    }
}
