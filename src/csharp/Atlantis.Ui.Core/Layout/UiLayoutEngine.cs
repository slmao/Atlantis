using System;
using System.Collections.Generic;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Text;

namespace Atlantis.Ui.Core.Layout;

[Flags]
public enum UiDirtyFlags : byte
{
    None = 0,
    Layout = 1 << 0,
    Visual = 1 << 1,
    Input = 1 << 2,
    All = Layout | Visual | Input,
}

public enum UiOverlayLayer : byte
{
    Base = 0,
    Window = 1,
    Popup = 2,
    Modal = 3,
    Tooltip = 4,
}

public enum UiSizeSource : byte
{
    Fixed = 0,
    Content = 1,
    AnchorStretch = 2,
    ParentFill = 3,
    StackGrow = 4,
    GridAutoColumn = 5,
    Viewport = 6,
}

public enum UiSelectionMode : byte
{
    None = 0,
    Single = 1,
    Multiple = 2,
}

public enum UiDropHighlightKind : byte
{
    None = 0,
    Valid = 1,
    Invalid = 2,
}

// Allocation-free per-node layout provenance recorded on every layout pass (Spec 0258 R3).
public readonly record struct UiResolvedLayoutInfo(
    UiSizeSource WidthSource,
    UiSizeSource HeightSource,
    bool WidthClampedMin,
    bool WidthClampedMax,
    bool HeightClampedMin,
    bool HeightClampedMax,
    float EffectiveMinWidth,
    float EffectiveMaxWidth,
    float EffectiveMinHeight,
    float EffectiveMaxHeight,
    int EffectiveGridColumns,
    bool HasConflict,
    string? ActiveBreakpoints);

public sealed class UiRuntimeNode
{
    public UiRuntimeNode(UiNode source, UiRuntimeNode? parent)
    {
        Source = source;
        Parent = parent;
        TextLayout = new UiTextLayoutResult();
    }

    public UiNode Source { get; }
    public UiRuntimeNode? Parent { get; }
    public List<UiRuntimeNode> Children { get; } = new();
    public UiRect CanvasRect { get; internal set; }
    public UiRect ScreenRect { get; internal set; }
    public UiRect ClipRect { get; internal set; }
    public float MeasuredWidth { get; internal set; }
    public float MeasuredHeight { get; internal set; }
    public UiResolvedLayoutInfo LayoutInfo { get; internal set; }
    public UiDirtyFlags Dirty { get; internal set; } = UiDirtyFlags.All;
    public UiTextLayoutResult TextLayout { get; }

    public bool IsVisible { get; internal set; } = true;
    public bool IsOpen { get; internal set; } = true;
    public bool IsOverlayRoot { get; internal set; }
    public bool IsTooltipSubtree { get; internal set; }
    public UiOverlayLayer EffectiveLayer { get; internal set; } = UiOverlayLayer.Base;
    public int EffectiveZIndex { get; internal set; }
    public ulong OpenSequence { get; internal set; }
    public int TreeOrder { get; internal set; }
    public UiRect CloseButtonScreenRect { get; internal set; }
    public bool IsInteractable { get; internal set; }
    public bool IsFocusable { get; internal set; }
    public bool IsDisabled { get; internal set; }
    public bool IsHovered { get; internal set; }
    public bool IsPressed { get; internal set; }
    public bool IsFocused { get; internal set; }

    public string? RuntimeTextOverride { get; internal set; }
    public double? RuntimeNumberOverride { get; internal set; }
    public bool? RuntimeBoolOverride { get; internal set; }
    public int? RuntimeIntOverride { get; internal set; }
    public string? RuntimePlaceholderOverride { get; internal set; }
    public IReadOnlyList<UiCollectionItem>? RuntimeItemsOverride { get; internal set; }
    public float? RuntimeOpacityOverride { get; internal set; }
    public bool? RuntimeVisibleOverride { get; internal set; }
    public bool? RuntimeOpenOverride { get; internal set; }
    public string? RuntimeAnchorTargetOverride { get; internal set; }
    public bool? RuntimeDisabledOverride { get; internal set; }
    public UiPropValue? RuntimeColorOverride { get; internal set; }
    public UiPropValue? RuntimeBackgroundColorOverride { get; internal set; }
    public UiPropValue? RuntimeBorderColorOverride { get; internal set; }
    public float? RuntimeBorderWidthOverride { get; internal set; }

    // M8.1/M8.6 control state: Dropdown popup, InputField IME composition, multi-select keys, and drag/drop state (Spec 0255/0264).
    public bool IsDropdownOpen { get; internal set; }
    public int DropdownHighlightIndex { get; internal set; } = -1;
    public string? ImePreeditText { get; internal set; }
    public string? SelectedItemKey { get; internal set; }
    public List<string> SelectedItemKeys { get; } = new();
    public bool IsSelected { get; internal set; }
    public bool IsDraggingSource { get; internal set; }
    public UiDropHighlightKind DropHighlight { get; internal set; }
    public bool IsDragPreviewActive { get; internal set; }
    public float DragPreviewScreenX { get; internal set; }
    public float DragPreviewScreenY { get; internal set; }

    // Transient visual-channel animation overrides (never written back to authored JSON).
    public float? AnimOpacity { get; internal set; }
    public float AnimOffsetX { get; internal set; }
    public float AnimOffsetY { get; internal set; }
    public float AnimScale { get; internal set; } = 1f;
    public bool HasAnimColor { get; internal set; }
    public float AnimColorR { get; internal set; }
    public float AnimColorG { get; internal set; }
    public float AnimColorB { get; internal set; }
    public float AnimColorA { get; internal set; }

    // ScrollView & virtualized row state.
    public float ScrollOffsetY { get; internal set; }
    public float ContentHeight { get; internal set; }
    public bool IsVirtualManaged { get; internal set; }
    public bool HasBoundItems { get; internal set; }
    public int BoundVirtualIndex { get; internal set; } = -1;
    public string? RuntimeItemKey { get; set; }
    internal string? VirtualItemLabelSnapshot { get; set; }
    // Unified scroll, collection, selection, and 2D navigation hooks attached by UiVirtualList / UiVirtualGrid (Spec 0249/0255/0264).
    internal Action<float>? OnScrollOffsetChanged { get; set; }
    internal Action? OnVirtualLayoutSync { get; set; }
    internal Action<IReadOnlyList<UiCollectionItem>>? OnCollectionItemsChanged { get; set; }
    internal Action<string?>? OnSelectedKeyChanged { get; set; }
    internal Action<IReadOnlyList<string>?>? OnSelectedKeysChanged { get; set; }
    internal Func<string, bool, bool, bool>? OnVirtualSelectionGesture { get; set; }
    internal Func<int, int, bool>? OnVirtualNavigateDelta { get; set; }
    internal Func<string, bool>? OnVirtualContainsKey { get; set; }

    public void ClearAnimationOverrides()
    {
        AnimOpacity = null;
        AnimOffsetX = 0f;
        AnimOffsetY = 0f;
        AnimScale = 1f;
        HasAnimColor = false;
    }

    public void SetVirtualRowContent(string text, string? itemKey = null)
    {
        RuntimeTextOverride = text;
        RuntimeItemKey = itemKey;
    }

    public string Id => Source.Id;
    public bool IsOverlayWidget => Source.Type is "Window" or "Popup" or "Modal" or "Tooltip";
    public bool BlocksBehind => Source.Type is "Modal" or "Popup" || (Source.Type == "Window" && UiLayoutEngine.GetBool(this, "blockBehind", true));

    public bool GetEffectiveOpen() =>
        !IsOverlayWidget || (RuntimeOpenOverride ?? UiLayoutEngine.GetBool(this, "open", true));

    public string GetEffectiveTitle()
    {
        if (RuntimeTextOverride is not null) return RuntimeTextOverride;
        if (Source.Props.TryGetValue("title", out UiPropValue? t) && t.Kind == UiPropKind.String) return t.AsString();
        if (Source.Props.TryGetValue("titleKey", out UiPropValue? tk) && tk.Kind == UiPropKind.String) return tk.AsString();
        return string.Empty;
    }

    public string GetEffectiveAnchorTarget()
    {
        if (RuntimeAnchorTargetOverride is not null) return RuntimeAnchorTargetOverride;
        if (Source.Props.TryGetValue("anchorTarget", out UiPropValue? at) && at.Kind == UiPropKind.String) return at.AsString();
        return string.Empty;
    }

    public string GetEffectiveText()
    {
        if (RuntimeTextOverride is not null) return RuntimeTextOverride;
        if (Source.Props.TryGetValue("text", out UiPropValue? t) && t.Kind == UiPropKind.String) return t.AsString();
        if (Source.Props.TryGetValue("label", out UiPropValue? l) && l.Kind == UiPropKind.String) return l.AsString();
        if (Source.Props.TryGetValue("title", out UiPropValue? tt) && tt.Kind == UiPropKind.String) return tt.AsString();
        if (Source.Props.TryGetValue("textKey", out UiPropValue? tk) && tk.Kind == UiPropKind.String) return tk.AsString();
        if (Source.Props.TryGetValue("labelKey", out UiPropValue? lk) && lk.Kind == UiPropKind.String) return lk.AsString();
        if (Source.Props.TryGetValue("titleKey", out UiPropValue? ttk) && ttk.Kind == UiPropKind.String) return ttk.AsString();
        return string.Empty;
    }

    public double GetEffectiveProgress() =>
        RuntimeNumberOverride ?? (Source.Props.TryGetValue("value", out UiPropValue? v) ? v.AsDouble() : 0.0);

    public bool GetEffectiveChecked() =>
        RuntimeBoolOverride ?? (Source.Props.TryGetValue("checked", out UiPropValue? v) && v.Kind == UiPropKind.Bool && v.AsBool());

    public int GetEffectiveSelectedIndex()
    {
        IReadOnlyList<string> opts = GetEffectiveOptions();
        int raw = RuntimeIntOverride ?? (Source.Props.TryGetValue("selectedIndex", out UiPropValue? v) && v.Kind is UiPropKind.Int or UiPropKind.Double ? (int)v.AsDouble() : 0);
        if (opts.Count == 0) return -1;
        return Math.Clamp(raw, 0, opts.Count - 1);
    }

    public IReadOnlyList<string> GetEffectiveOptions() =>
        Source.Props.TryGetValue("options", out UiPropValue? v) && v.Kind == UiPropKind.StringList ? v.AsStringList() : Array.Empty<string>();

    public string GetEffectivePlaceholder()
    {
        if (RuntimePlaceholderOverride is not null) return RuntimePlaceholderOverride;
        if (Source.Props.TryGetValue("placeholder", out UiPropValue? p) && p.Kind == UiPropKind.String) return p.AsString();
        if (Source.Props.TryGetValue("placeholderKey", out UiPropValue? pk) && pk.Kind == UiPropKind.String) return pk.AsString();
        return string.Empty;
    }

    public double GetEffectiveSliderValue()
    {
        double min = Source.Props.TryGetValue("min", out UiPropValue? mn) && mn.Kind is UiPropKind.Double or UiPropKind.Int ? mn.AsDouble() : 0.0;
        double max = Source.Props.TryGetValue("max", out UiPropValue? mx) && mx.Kind is UiPropKind.Double or UiPropKind.Int ? mx.AsDouble() : 1.0;
        if (max < min) max = min;
        double raw = RuntimeNumberOverride ?? (Source.Props.TryGetValue("value", out UiPropValue? v) && v.Kind is UiPropKind.Double or UiPropKind.Int ? v.AsDouble() : min);
        return Math.Clamp(raw, min, max);
    }

    public string GetEffectiveDisplayText()
    {
        string type = Source.Type ?? string.Empty;
        if (type == "Dropdown")
        {
            IReadOnlyList<string> opts = GetEffectiveOptions();
            int idx = GetEffectiveSelectedIndex();
            return idx >= 0 && idx < opts.Count ? opts[idx] : GetEffectivePlaceholder();
        }
        if (type == "InputField")
        {
            string committed = GetEffectiveText();
            if (!string.IsNullOrEmpty(ImePreeditText)) return committed + ImePreeditText;
            return committed.Length > 0 ? committed : GetEffectivePlaceholder();
        }
        return GetEffectiveText();
    }

    public bool TryGetProp(string key, out UiPropValue? value) => Source.Props.TryGetValue(key, out value);
}

public static class UiLayoutEngine
{
    public static bool StretchesHorizontal(string anchor) =>
        anchor is "stretch" or "stretchTop" or "stretchBottom" or "stretchCenterX";

    public static bool StretchesVertical(string anchor) =>
        anchor is "stretch" or "stretchLeft" or "stretchRight" or "stretchCenterY";

    public static UiOverlayLayer ParseOverlayLayer(string? layer, string? widgetType)
    {
        if (!string.IsNullOrEmpty(layer))
        {
            return layer switch
            {
                "base" => UiOverlayLayer.Base,
                "window" => UiOverlayLayer.Window,
                "popup" => UiOverlayLayer.Popup,
                "modal" => UiOverlayLayer.Modal,
                "tooltip" => UiOverlayLayer.Tooltip,
                _ => DefaultLayerForWidget(widgetType),
            };
        }
        return DefaultLayerForWidget(widgetType);
    }

    public static UiOverlayLayer DefaultLayerForWidget(string? widgetType) => widgetType switch
    {
        "Window" => UiOverlayLayer.Window,
        "Popup" => UiOverlayLayer.Popup,
        "Modal" => UiOverlayLayer.Modal,
        "Tooltip" => UiOverlayLayer.Tooltip,
        _ => UiOverlayLayer.Base,
    };

    // Shared responsive Grid column calculation used identically by static layout and UiVirtualGrid (Spec 0258 R2).
    public static (int Columns, float EffectiveCellWidth) ComputeEffectiveGridColumns(UiRuntimeNode grid, float containerWidth)
    {
        (float pl, _, float pr, _) = GetVec4(grid, "padding");
        float innerW = MathF.Max(0f, containerWidth - pl - pr);
        (float cellW, _) = GetVec2(grid, "cellSize");
        float baseCellW = MathF.Max(16f, cellW > 0f ? cellW : 96f);
        float colGap = MathF.Max(0f, (float)GetDouble(grid, "columnGap", 8.0));
        if (!GetBool(grid, "autoColumns", false))
            return (Math.Max(1, (int)GetDouble(grid, "columns", 4.0)), baseCellW);

        float minCellW = (float)GetDouble(grid, "minCellWidth", 0.0);
        float targetMinW = MathF.Max(16f, minCellW > 0f ? minCellW : baseCellW);
        int maxCols = Math.Max(0, (int)GetDouble(grid, "maxColumns", 0.0));
        int cols = Math.Max(1, (int)MathF.Floor((innerW + colGap) / (targetMinW + colGap)));
        if (maxCols > 0 && cols > maxCols) cols = maxCols;
        float availCellW = MathF.Max(16f, (innerW - colGap * (cols - 1)) / cols);
        return (cols, availCellW);
    }

    public static void ComputeLayout(
        UiRuntimeNode root,
        UiViewportTransform transform,
        UiFontRegistry fonts,
        List<UiDiagnostic> diagnostics,
        string? activeBreakpoints = null)
    {
        var canvasBounds = new UiRect(0f, 0f, transform.ReferenceWidth, transform.ReferenceHeight);
        var fullScreenClip = new UiRect(0f, 0f, transform.ViewportWidth, transform.ViewportHeight);
        int treeOrder = 0;
        MeasureRecursive(root, canvasBounds.Width, canvasBounds.Height, parentContentW: false, parentContentH: false, parentIsTooltip: false, ref treeOrder, fonts, diagnostics, activeBreakpoints);
        ArrangeRecursive(root, canvasBounds, fullScreenClip, fullScreenClip, transform, fonts, diagnostics, activeBreakpoints,
            UiSizeSource.Viewport, UiSizeSource.Viewport, false, false, false, false);
        ResolveAnchoredOverlaysRecursive(root, root, canvasBounds, fullScreenClip, transform, fonts, diagnostics, activeBreakpoints);
    }

    // Zero-allocation arrangement for pooled component-templated virtual cell subtrees (Spec 0272 R4/R6).
    internal static void LayoutVirtualCellSubtree(
        UiRuntimeNode cellRoot,
        UiRect cellCanvasRect,
        UiRect containerScreenClip,
        UiViewportTransform transform,
        UiFontRegistry fonts,
        bool remeasureText)
    {
        cellRoot.CanvasRect = cellCanvasRect;
        cellRoot.ScreenRect = transform.CanvasRectToScreen(cellCanvasRect);
        cellRoot.ClipRect = containerScreenClip.Intersect(cellRoot.ScreenRect);
        cellRoot.Dirty &= ~UiDirtyFlags.Layout;

        (float pl, float pt, float pr, float pb) = GetOverlayAwarePadding(cellRoot, cellRoot.Source.Type ?? "Panel");
        var inner = new UiRect(
            cellCanvasRect.X + pl,
            cellCanvasRect.Y + pt,
            MathF.Max(0f, cellCanvasRect.Width - pl - pr),
            MathF.Max(0f, cellCanvasRect.Height - pt - pb));

        for (int i = 0; i < cellRoot.Children.Count; ++i)
            ArrangeVirtualCellChildRecursive(cellRoot.Children[i], inner, cellRoot.ClipRect, transform, fonts, remeasureText);
    }

    private static void ArrangeVirtualCellChildRecursive(
        UiRuntimeNode node,
        UiRect parentCanvasRect,
        UiRect parentScreenClip,
        UiViewportTransform transform,
        UiFontRegistry fonts,
        bool remeasureText)
    {
        bool visible = node.RuntimeVisibleOverride ?? GetBool(node, "visible", true);
        node.IsVisible = visible;
        if (!visible)
        {
            node.CanvasRect = UiRect.Empty;
            node.ScreenRect = UiRect.Empty;
            node.ClipRect = UiRect.Empty;
            node.Dirty &= ~UiDirtyFlags.Layout;
            for (int i = 0; i < node.Children.Count; ++i)
                ArrangeVirtualCellChildRecursive(node.Children[i], UiRect.Empty, UiRect.Empty, transform, fonts, false);
            return;
        }

        string type = node.Source.Type ?? "Panel";
        string anchor = GetString(node, "anchor", "topLeft");
        (float inL, float inT, float inR, float inB) = GetInset(node);
        (float expW, float expH) = GetVec2(node, "size");
        bool stretchX = StretchesHorizontal(anchor);
        bool stretchY = StretchesVertical(anchor);

        float maxW = MathF.Max(0f, parentCanvasRect.Width - inL - inR);
        float maxH = MathF.Max(0f, parentCanvasRect.Height - inT - inB);
        float w = stretchX ? maxW : (expW > 0f ? MathF.Min(expW, maxW) : maxW);
        float h = stretchY ? maxH : (expH > 0f ? MathF.Min(expH, maxH) : maxH);

        float x = stretchX
            ? parentCanvasRect.X + inL
            : anchor switch
            {
                "topCenter" or "center" or "bottomCenter" or "stretchCenterY" => parentCanvasRect.X + (parentCanvasRect.Width - w) * 0.5f + inL,
                "topRight" or "centerRight" or "bottomRight" or "stretchRight" => parentCanvasRect.Right - w - inR,
                _ => parentCanvasRect.X + inL,
            };
        float y = stretchY
            ? parentCanvasRect.Y + inT
            : anchor switch
            {
                "centerLeft" or "center" or "centerRight" or "stretchCenterX" => parentCanvasRect.Y + (parentCanvasRect.Height - h) * 0.5f + inT,
                "bottomLeft" or "bottomCenter" or "bottomRight" or "stretchBottom" => parentCanvasRect.Bottom - h - inB,
                _ => parentCanvasRect.Y + inT,
            };

        var rect = new UiRect(x, y, w, h);
        node.CanvasRect = rect;
        node.ScreenRect = transform.CanvasRectToScreen(rect);
        bool clip = GetBool(node, "clipContent", false) || GetBool(node, "clipChildren", false);
        node.ClipRect = clip ? parentScreenClip.Intersect(node.ScreenRect) : parentScreenClip;
        node.Dirty &= ~UiDirtyFlags.Layout;

        if (remeasureText && type is "Text" or "Button")
        {
            string text = node.GetEffectiveDisplayText();
            if (text.Length > 0 || node.TextLayout.Glyphs.Count > 0)
            {
                float fontSize = (float)GetDouble(node, "fontSize", 14.0);
                float lineHeight = (float)GetDouble(node, "lineHeight", 1.2);
                UiFontAsset font = fonts.Resolve(GetString(node, "font", "default"));
                UiWrapMode wrap = ParseWrap(GetString(node, "wrap", type == "Text" ? "word" : "none"));
                UiTextAlign align = ParseAlign(GetString(node, "align", type == "Button" ? "center" : "left"));
                float padX = type == "Button" ? 16f : 0f;
                UiTextLayout.Layout(text, fonts, font, fontSize, MathF.Max(1f, rect.Width - padX), wrap, align, lineHeight, node.Id, node.TextLayout);
            }
        }

        if (node.Children.Count > 0)
        {
            (float pl, float pt, float pr, float pb) = GetOverlayAwarePadding(node, type);
            var childInner = new UiRect(
                rect.X + pl,
                rect.Y + pt,
                MathF.Max(0f, rect.Width - pl - pr),
                MathF.Max(0f, rect.Height - pt - pb));
            for (int i = 0; i < node.Children.Count; ++i)
                ArrangeVirtualCellChildRecursive(node.Children[i], childInner, node.ClipRect, transform, fonts, remeasureText);
        }
    }

    private static void ClearHiddenSubtree(UiRuntimeNode node, string? activeBreakpoints)
    {
        node.IsVisible = false;
        node.CanvasRect = UiRect.Empty;
        node.ScreenRect = UiRect.Empty;
        node.ClipRect = UiRect.Empty;
        node.CloseButtonScreenRect = UiRect.Empty;
        node.MeasuredWidth = 0f;
        node.MeasuredHeight = 0f;
        node.LayoutInfo = new UiResolvedLayoutInfo(UiSizeSource.Fixed, UiSizeSource.Fixed, false, false, false, false, 0f, 0f, 0f, 0f, 0, false, activeBreakpoints);
        node.Dirty &= ~UiDirtyFlags.Layout;
        for (int i = 0; i < node.Children.Count; ++i)
            ClearHiddenSubtree(node.Children[i], activeBreakpoints);
    }

    private static void MeasureRecursive(
        UiRuntimeNode node,
        float availW,
        float availH,
        bool parentContentW,
        bool parentContentH,
        bool parentIsTooltip,
        ref int treeOrder,
        UiFontRegistry fonts,
        List<UiDiagnostic> diagnostics,
        string? activeBreakpoints)
    {
        string type = node.Source.Type ?? "Panel";
        bool isOverlay = type is "Window" or "Popup" or "Modal" or "Tooltip";
        node.TreeOrder = treeOrder++;
        node.IsOverlayRoot = isOverlay;
        node.IsOpen = !isOverlay || (node.RuntimeOpenOverride ?? GetBool(node, "open", true));
        node.IsVisible = (node.RuntimeVisibleOverride ?? GetBool(node, "visible", true)) && node.IsOpen;
        node.IsDisabled = node.RuntimeDisabledOverride ?? GetBool(node, "disabled", false);
        node.IsTooltipSubtree = parentIsTooltip || type == "Tooltip";
        node.EffectiveZIndex = (int)GetDouble(node, "zIndex", 0.0);
        node.EffectiveLayer = isOverlay
            ? ParseOverlayLayer(GetString(node, "layer", string.Empty), type)
            : (node.Parent?.EffectiveLayer ?? UiOverlayLayer.Base);
        bool defaultInteractive = type is "Button" or "Toggle" or "Slider" or "Dropdown" or "InputField";
        // Tooltip subtrees are unconditionally click-through and non-focusable (Spec 0260 R3 / ADR 0297 D2).
        node.IsInteractable = !node.IsTooltipSubtree && !node.IsDisabled && GetBool(node, "interactable", defaultInteractive);
        node.IsFocusable = !node.IsTooltipSubtree && !node.IsDisabled && GetBool(node, "focusable", defaultInteractive);

        if (!node.IsVisible)
        {
            ClearHiddenSubtree(node, activeBreakpoints);
            return;
        }

        (float explicitW, float explicitH) = GetVec2(node, "size");
        (float minW, float minH) = GetVec2(node, "minSize");
        (float maxW, float maxH) = GetVec2(node, "maxSize");
        string wMode = GetString(node, "widthMode", "auto");
        string hMode = GetString(node, "heightMode", "auto");
        string anchor = GetString(node, "anchor", "topLeft");
        string? parentType = node.Parent?.Source.Type;
        bool isFreeChild = node.Parent is not null && parentType is not ("Stack" or "List" or "Grid");
        bool freeStretchX = isFreeChild && StretchesHorizontal(anchor);
        bool freeStretchY = isFreeChild && StretchesVertical(anchor);
        bool parentIsHorizStack = parentType == "Stack" && GetString(node.Parent!, "direction", "vertical") == "horizontal";
        bool parentIsVertStack = parentType == "Stack" && GetString(node.Parent!, "direction", "vertical") != "horizontal";
        float grow = (float)GetDouble(node, "grow", 0.0);
        bool hasConflict = false;

        if (minW > 0f && maxW > 0f && minW > maxW)
        {
            hasConflict = true;
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LayoutConflict,
                $"Node '{node.Id}' has contradictory width bounds minSize ({minW:F0}) > maxSize ({maxW:F0}).",
                nodeId: node.Id, property: "minSize", suggestion: "Ensure minSize[0] <= maxSize[0]."));
            maxW = minW;
        }
        if (minH > 0f && maxH > 0f && minH > maxH)
        {
            hasConflict = true;
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LayoutConflict,
                $"Node '{node.Id}' has contradictory height bounds minSize ({minH:F0}) > maxSize ({maxH:F0}).",
                nodeId: node.Id, property: "minSize", suggestion: "Ensure minSize[1] <= maxSize[1]."));
            maxH = minH;
        }
        if (isFreeChild && wMode == "fixed" && freeStretchX)
        {
            hasConflict = true;
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LayoutConflict,
                $"Node '{node.Id}' combines widthMode='fixed' with horizontal-stretch anchor '{anchor}'.",
                nodeId: node.Id, property: "widthMode", suggestion: "Use widthMode='auto' or a non-stretching horizontal anchor."));
        }
        if (isFreeChild && hMode == "fixed" && freeStretchY)
        {
            hasConflict = true;
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LayoutConflict,
                $"Node '{node.Id}' combines heightMode='fixed' with vertical-stretch anchor '{anchor}'.",
                nodeId: node.Id, property: "heightMode", suggestion: "Use heightMode='auto' or a non-stretching vertical anchor."));
        }
        if (type == "Grid" && GetBool(node, "autoColumns", false) && maxW > 0f)
        {
            float mcw = (float)GetDouble(node, "minCellWidth", 0.0);
            if (mcw > maxW)
            {
                hasConflict = true;
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LayoutConflict,
                    $"Grid '{node.Id}' minCellWidth ({mcw:F0}) exceeds maxSize width ({maxW:F0}).",
                    nodeId: node.Id, property: "minCellWidth", suggestion: "Reduce minCellWidth or increase maxSize[0]."));
            }
        }

        // Detect parent-child mutual circular sizing dependencies (content-sized parent + fill/stretch/grow child).
        bool wantsParentW = wMode == "fill" || freeStretchX || (parentIsHorizStack && grow > 0f);
        if (parentContentW && wantsParentW && node.Parent is not null)
        {
            hasConflict = true;
            node.Parent.LayoutInfo = node.Parent.LayoutInfo with { HasConflict = true };
            string prop = wMode == "fill" ? "widthMode" : (freeStretchX ? "anchor" : "grow");
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LayoutConflict,
                $"Mutual width dependency between content-sized parent '{node.Parent.Id}' and child '{node.Id}' ({prop}).",
                nodeId: node.Id, property: prop,
                suggestion: $"Give parent '{node.Parent.Id}' a fixed/fill width or set '{node.Id}' widthMode to 'fixed'/'content'."));
            wantsParentW = false;
            freeStretchX = false;
        }
        bool wantsParentH = hMode == "fill" || freeStretchY || (parentIsVertStack && grow > 0f);
        if (parentContentH && wantsParentH && node.Parent is not null)
        {
            hasConflict = true;
            node.Parent.LayoutInfo = node.Parent.LayoutInfo with { HasConflict = true };
            string prop = hMode == "fill" ? "heightMode" : (freeStretchY ? "anchor" : "grow");
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LayoutConflict,
                $"Mutual height dependency between content-sized parent '{node.Parent.Id}' and child '{node.Id}' ({prop}).",
                nodeId: node.Id, property: prop,
                suggestion: $"Give parent '{node.Parent.Id}' a fixed/fill height or set '{node.Id}' heightMode to 'fixed'/'content'."));
            wantsParentH = false;
            freeStretchY = false;
        }

        (float inL, float inT, float inR, float inB) = GetInset(node);
        float stretchAvailW = freeStretchX ? MathF.Max(0f, availW - inL - inR) : availW;
        float stretchAvailH = freeStretchY ? MathF.Max(0f, availH - inT - inB) : availH;
        bool useExplicitW = wMode == "fixed" || (wMode == "auto" && explicitW > 0f && !freeStretchX);
        bool useExplicitH = hMode == "fixed" || (hMode == "auto" && explicitH > 0f && !freeStretchY);
        bool useFillW = !useExplicitW && (freeStretchX || (wMode == "fill" && wantsParentW));
        bool useFillH = !useExplicitH && (freeStretchY || (hMode == "fill" && wantsParentH));

        float effectiveAvailW = useExplicitW
            ? ClampSize(explicitW, minW, maxW)
            : (useFillW ? ClampSize(stretchAvailW, minW, maxW) : (maxW > 0f ? MathF.Min(availW, maxW) : availW));
        float effectiveAvailH = useExplicitH
            ? ClampSize(explicitH, minH, maxH)
            : (useFillH ? ClampSize(stretchAvailH, minH, maxH) : (maxH > 0f ? MathF.Min(availH, maxH) : availH));

        if (type == "Stack")
        {
            bool horizontal = GetString(node, "direction", "vertical") == "horizontal";
            string alignItems = GetString(node, "alignItems", "start");
            (float pl, float pt, float pr, float pb) = GetVec4(node, "padding");
            float gap = (float)GetDouble(node, "gap", 0.0);
            bool stackContentW = wMode == "content" || (!useExplicitW && !useFillW && node.Parent is not null);
            bool stackContentH = hMode == "content" || (!useExplicitH && !useFillH && node.Parent is not null);
            float innerAvailW = MathF.Max(0f, effectiveAvailW - pl - pr);
            float innerAvailH = MathF.Max(0f, effectiveAvailH - pt - pb);

            float mainSum = 0f;
            float crossMax = 0f;
            int visCount = 0;
            foreach (UiRuntimeNode child in node.Children)
            {
                CheckStackChildConstraints(node, child, diagnostics);
                (float ml, float mt, float mr, float mb) = GetVec4(child, "margin");
                float childAvailW = MathF.Max(0f, innerAvailW - ml - mr);
                float childAvailH = MathF.Max(0f, innerAvailH - mt - mb);
                MeasureRecursive(child, childAvailW, childAvailH, stackContentW, stackContentH, node.IsTooltipSubtree, ref treeOrder, fonts, diagnostics, activeBreakpoints);
                if (!child.IsVisible) continue;
                float cw = child.MeasuredWidth + ml + mr;
                float ch = child.MeasuredHeight + mt + mb;
                if (horizontal)
                {
                    mainSum += cw;
                    crossMax = MathF.Max(crossMax, ch);
                }
                else
                {
                    mainSum += ch;
                    crossMax = MathF.Max(crossMax, cw);
                }
                visCount++;
            }
            if (visCount > 1) mainSum += gap * (visCount - 1);
            float contentW = (horizontal ? mainSum : crossMax) + pl + pr;
            float contentH = (horizontal ? crossMax : mainSum) + pt + pb;
            // Honor explicit fixed/fill/stretch width before content measure so children receive tight cross bounds.
            float rawW = useExplicitW ? explicitW : (useFillW ? stretchAvailW : (node.Parent is null && wMode == "auto" ? availW : contentW));
            float rawH = useExplicitH ? explicitH : (useFillH ? stretchAvailH : (node.Parent is null && hMode == "auto" ? availH : contentH));
            UiSizeSource wSrc = useExplicitW ? UiSizeSource.Fixed : (freeStretchX ? UiSizeSource.AnchorStretch : (useFillW ? UiSizeSource.ParentFill : (node.Parent is null && wMode == "auto" ? UiSizeSource.Viewport : UiSizeSource.Content)));
            UiSizeSource hSrc = useExplicitH ? UiSizeSource.Fixed : (freeStretchY ? UiSizeSource.AnchorStretch : (useFillH ? UiSizeSource.ParentFill : (node.Parent is null && hMode == "auto" ? UiSizeSource.Viewport : UiSizeSource.Content)));
            node.MeasuredWidth = ClampSizeWithFlags(rawW, minW, maxW, out bool wMinC, out bool wMaxC);
            node.MeasuredHeight = ClampSizeWithFlags(rawH, minH, maxH, out bool hMinC, out bool hMaxC);
            node.LayoutInfo = new UiResolvedLayoutInfo(wSrc, hSrc, wMinC, wMaxC, hMinC, hMaxC, minW, maxW, minH, maxH, 0, hasConflict || node.LayoutInfo.HasConflict, activeBreakpoints);
            return;
        }

        if (type is "Text" or "Button" or "Toggle" or "Dropdown" or "InputField")
        {
            string text = node.GetEffectiveDisplayText();
            float fontSize = (float)GetDouble(node, "fontSize", 16.0);
            float lineHeight = (float)GetDouble(node, "lineHeight", 1.2);
            UiFontAsset font = fonts.Resolve(GetString(node, "font", "default"));
            UiWrapMode wrap = ParseWrap(GetString(node, "wrap", type == "Text" ? "word" : "none"));
            UiTextAlign align = ParseAlign(GetString(node, "align", type == "Button" ? "center" : "left"));

            float padX = type switch { "Button" => 24f, "Toggle" => 52f, "Dropdown" => 36f, "InputField" => 20f, _ => 0f };
            float padY = type == "Text" ? 0f : 12f;
            float wrapWidth = MathF.Max(1f, effectiveAvailW - padX);
            UiTextLayout.Layout(text, fonts, font, fontSize, wrapWidth, wrap, align, lineHeight, node.Id, node.TextLayout);
            foreach (UiDiagnostic d in node.TextLayout.Diagnostics) diagnostics.Add(d);

            float defaultMinH = type is "Toggle" or "Dropdown" or "InputField" ? 36f : 0f;
            float contentW = node.TextLayout.Width + padX;
            float contentH = MathF.Max(defaultMinH, node.TextLayout.Height + padY);
            float rawW = useExplicitW ? explicitW : (useFillW ? stretchAvailW : contentW);
            float rawH = useExplicitH ? explicitH : (useFillH ? stretchAvailH : contentH);
            UiSizeSource wSrc = useExplicitW ? UiSizeSource.Fixed : (freeStretchX ? UiSizeSource.AnchorStretch : (useFillW ? UiSizeSource.ParentFill : UiSizeSource.Content));
            UiSizeSource hSrc = useExplicitH ? UiSizeSource.Fixed : (freeStretchY ? UiSizeSource.AnchorStretch : (useFillH ? UiSizeSource.ParentFill : UiSizeSource.Content));
            node.MeasuredWidth = ClampSizeWithFlags(rawW, minW, maxW, out bool wMinC, out bool wMaxC);
            node.MeasuredHeight = ClampSizeWithFlags(rawH, minH, maxH, out bool hMinC, out bool hMaxC);
            node.LayoutInfo = new UiResolvedLayoutInfo(wSrc, hSrc, wMinC, wMaxC, hMinC, hMaxC, minW, maxW, minH, maxH, 0, hasConflict, activeBreakpoints);
            foreach (UiRuntimeNode child in node.Children)
                MeasureRecursive(child, node.MeasuredWidth, node.MeasuredHeight, false, false, node.IsTooltipSubtree, ref treeOrder, fonts, diagnostics, activeBreakpoints);
            return;
        }

        if (type == "Slider")
        {
            float rawW = useExplicitW ? explicitW : (useFillW ? stretchAvailW : 220f);
            float rawH = useExplicitH ? explicitH : (useFillH ? stretchAvailH : 28f);
            UiSizeSource wSrc = useExplicitW ? UiSizeSource.Fixed : (freeStretchX ? UiSizeSource.AnchorStretch : (useFillW ? UiSizeSource.ParentFill : UiSizeSource.Content));
            UiSizeSource hSrc = useExplicitH ? UiSizeSource.Fixed : (freeStretchY ? UiSizeSource.AnchorStretch : (useFillH ? UiSizeSource.ParentFill : UiSizeSource.Content));
            node.MeasuredWidth = ClampSizeWithFlags(rawW, minW, maxW, out bool wMinC, out bool wMaxC);
            node.MeasuredHeight = ClampSizeWithFlags(rawH, minH, maxH, out bool hMinC, out bool hMaxC);
            node.LayoutInfo = new UiResolvedLayoutInfo(wSrc, hSrc, wMinC, wMaxC, hMinC, hMaxC, minW, maxW, minH, maxH, 0, hasConflict, activeBreakpoints);
            return;
        }

        // Panel / ScrollView / List / Grid / Image / ProgressBar / Window / Popup / Modal / Tooltip.
        (float padL, float padT, float padR, float padB) = GetOverlayAwarePadding(node, type);
        float headerH = type is "Window" or "Modal" ? MathF.Max(0f, (float)GetDouble(node, "headerHeight", 36.0)) : 0f;
        if (type is "Window" or "Modal")
        {
            string title = node.GetEffectiveTitle();
            if (!string.IsNullOrEmpty(title) && headerH > 0f)
            {
                float fs = (float)GetDouble(node, "fontSize", 16.0);
                UiFontAsset font = fonts.Resolve(GetString(node, "font", "default"));
                UiTextLayout.Layout(title, fonts, font, fs, MathF.Max(1f, effectiveAvailW - 44f), UiWrapMode.None, UiTextAlign.Left, 1.2f, node.Id, node.TextLayout);
            }
        }

        float tipTextW = 0f, tipTextH = 0f;
        if (type == "Tooltip")
        {
            string tip = node.GetEffectiveText();
            if (!string.IsNullOrEmpty(tip))
            {
                float fs = (float)GetDouble(node, "fontSize", 14.0);
                float lh = (float)GetDouble(node, "lineHeight", 1.2);
                UiFontAsset font = fonts.Resolve(GetString(node, "font", "default"));
                UiWrapMode wrap = ParseWrap(GetString(node, "wrap", "word"));
                UiTextAlign align = ParseAlign(GetString(node, "align", "left"));
                UiTextLayout.Layout(tip, fonts, font, fs, MathF.Max(1f, effectiveAvailW - padL - padR), wrap, align, lh, node.Id, node.TextLayout);
                tipTextW = node.TextLayout.Width;
                tipTextH = node.TextLayout.Height;
            }
        }

        bool contentSizeW = wMode == "content" || (type == "Tooltip" && !useExplicitW && !useFillW);
        bool contentSizeH = hMode == "content" || (type == "Tooltip" && !useExplicitH && !useFillH);
        float childSpaceW = MathF.Max(0f, (useExplicitW || useFillW || node.Parent is null ? effectiveAvailW : availW) - padL - padR);
        float childSpaceH = MathF.Max(0f, (useExplicitH || useFillH || node.Parent is null ? effectiveAvailH : availH) - headerH - padT - padB);
        float maxChildW = tipTextW;
        float maxChildH = tipTextH;
        foreach (UiRuntimeNode child in node.Children)
        {
            MeasureRecursive(child, childSpaceW, childSpaceH, contentSizeW, contentSizeH, node.IsTooltipSubtree, ref treeOrder, fonts, diagnostics, activeBreakpoints);
            if (!child.IsVisible) continue;
            (float cl, float ct, float cr, float cb) = GetInset(child);
            maxChildW = MathF.Max(maxChildW, child.MeasuredWidth + cl + cr);
            maxChildH = MathF.Max(maxChildH, child.MeasuredHeight + ct + cb);
        }

        float wDefault = useExplicitW
            ? explicitW
            : (useFillW ? stretchAvailW : (contentSizeW ? maxChildW + padL + padR : (node.Parent is null ? availW : 0f)));
        float hDefault = useExplicitH
            ? explicitH
            : (useFillH ? stretchAvailH : (contentSizeH ? maxChildH + headerH + padT + padB : (node.Parent is null ? availH : 0f)));
        UiSizeSource defWSrc = useExplicitW ? UiSizeSource.Fixed : (freeStretchX ? UiSizeSource.AnchorStretch : (useFillW ? UiSizeSource.ParentFill : (contentSizeW ? UiSizeSource.Content : (node.Parent is null ? UiSizeSource.Viewport : UiSizeSource.Fixed))));
        UiSizeSource defHSrc = useExplicitH ? UiSizeSource.Fixed : (freeStretchY ? UiSizeSource.AnchorStretch : (useFillH ? UiSizeSource.ParentFill : (contentSizeH ? UiSizeSource.Content : (node.Parent is null ? UiSizeSource.Viewport : UiSizeSource.Fixed))));
        node.MeasuredWidth = ClampSizeWithFlags(wDefault, minW, maxW, out bool dWMinC, out bool dWMaxC);
        node.MeasuredHeight = ClampSizeWithFlags(hDefault, minH, maxH, out bool dHMinC, out bool dHMaxC);
        node.LayoutInfo = new UiResolvedLayoutInfo(defWSrc, defHSrc, dWMinC, dWMaxC, dHMinC, dHMaxC, minW, maxW, minH, maxH, 0, hasConflict || node.LayoutInfo.HasConflict, activeBreakpoints);
    }

    private static void ArrangeRecursive(
        UiRuntimeNode node,
        UiRect assignedCanvasRect,
        UiRect parentScreenClip,
        UiRect fullScreenClip,
        UiViewportTransform transform,
        UiFontRegistry fonts,
        List<UiDiagnostic> diagnostics,
        string? activeBreakpoints,
        UiSizeSource wSource,
        UiSizeSource hSource,
        bool wClampedMin,
        bool wClampedMax,
        bool hClampedMin,
        bool hClampedMax)
    {
        if (!node.IsVisible)
        {
            node.CanvasRect = UiRect.Empty;
            node.ScreenRect = UiRect.Empty;
            node.ClipRect = UiRect.Empty;
            node.CloseButtonScreenRect = UiRect.Empty;
            node.Dirty &= ~UiDirtyFlags.Layout;
            return;
        }

        node.CanvasRect = assignedCanvasRect;
        node.ScreenRect = transform.CanvasRectToScreen(assignedCanvasRect);
        string type = node.Source.Type ?? "Panel";
        // Overlay roots escape ancestor clipContent to viewport bounds (Spec 0260 R2 / ADR 0297 D1).
        UiRect baseClip = node.IsOverlayRoot ? fullScreenClip : parentScreenClip;
        bool clip = GetBool(node, "clipContent", type is "ScrollView" or "List" or "Grid") || GetBool(node, "clipChildren", false);
        node.ClipRect = clip ? baseClip.Intersect(node.ScreenRect) : baseClip;
        node.CloseButtonScreenRect = UiRect.Empty;
        int effCols = type == "Grid" ? ComputeEffectiveGridColumns(node, assignedCanvasRect.Width).Columns : 0;
        node.LayoutInfo = node.LayoutInfo with
        {
            WidthSource = wSource,
            HeightSource = hSource,
            WidthClampedMin = wClampedMin || node.LayoutInfo.WidthClampedMin,
            WidthClampedMax = wClampedMax || node.LayoutInfo.WidthClampedMax,
            HeightClampedMin = hClampedMin || node.LayoutInfo.HeightClampedMin,
            HeightClampedMax = hClampedMax || node.LayoutInfo.HeightClampedMax,
            EffectiveGridColumns = effCols,
            ActiveBreakpoints = activeBreakpoints,
        };

        if (type is "Text" or "Button" or "Toggle" or "Dropdown" or "InputField")
        {
            // Re-run text layout against final arranged box width for accurate alignment and wrapping.
            string text = node.GetEffectiveDisplayText();
            float fontSize = (float)GetDouble(node, "fontSize", 16.0);
            float lineHeight = (float)GetDouble(node, "lineHeight", 1.2);
            UiFontAsset font = fonts.Resolve(GetString(node, "font", "default"));
            UiWrapMode wrap = ParseWrap(GetString(node, "wrap", type == "Text" ? "word" : "none"));
            UiTextAlign align = ParseAlign(GetString(node, "align", type == "Button" ? "center" : "left"));
            float padX = type switch { "Button" => 16f, "Toggle" => 52f, "Dropdown" => 36f, "InputField" => 20f, _ => 0f };
            UiTextLayout.Layout(text, fonts, font, fontSize, MathF.Max(1f, assignedCanvasRect.Width - padX), wrap, align, lineHeight, node.Id, node.TextLayout);
        }
        else if (type is "Window" or "Modal")
        {
            float headerH = MathF.Max(0f, (float)GetDouble(node, "headerHeight", 36.0));
            bool closable = GetBool(node, "closable", true);
            if (closable && headerH > 0f && assignedCanvasRect.Width >= 24f)
            {
                float btnSize = Math.Clamp(headerH - 10f, 16f, 26f);
                UiRect btnCanvas = new(
                    assignedCanvasRect.Right - btnSize - 8f,
                    assignedCanvasRect.Y + (headerH - btnSize) * 0.5f,
                    btnSize, btnSize);
                node.CloseButtonScreenRect = transform.CanvasRectToScreen(btnCanvas);
            }
            string title = node.GetEffectiveTitle();
            if (!string.IsNullOrEmpty(title) && headerH > 0f)
            {
                float fs = (float)GetDouble(node, "fontSize", 16.0);
                UiFontAsset font = fonts.Resolve(GetString(node, "font", "default"));
                float reserveRight = closable ? headerH + 8f : 12f;
                UiTextLayout.Layout(title, fonts, font, fs, MathF.Max(1f, assignedCanvasRect.Width - 12f - reserveRight), UiWrapMode.None, UiTextAlign.Left, 1.2f, node.Id, node.TextLayout);
            }
        }
        else if (type == "Tooltip")
        {
            string tip = node.GetEffectiveText();
            if (!string.IsNullOrEmpty(tip))
            {
                (float tpl, _, float tpr, _) = GetOverlayAwarePadding(node, type);
                float fs = (float)GetDouble(node, "fontSize", 14.0);
                float lh = (float)GetDouble(node, "lineHeight", 1.2);
                UiFontAsset font = fonts.Resolve(GetString(node, "font", "default"));
                UiWrapMode wrap = ParseWrap(GetString(node, "wrap", "word"));
                UiTextAlign align = ParseAlign(GetString(node, "align", "left"));
                UiTextLayout.Layout(tip, fonts, font, fs, MathF.Max(1f, assignedCanvasRect.Width - tpl - tpr), wrap, align, lh, node.Id, node.TextLayout);
            }
        }

        if (type == "Stack")
        {
            ArrangeStackChildren(node, assignedCanvasRect, node.ClipRect, fullScreenClip, transform, fonts, diagnostics, activeBreakpoints);
        }
        else if (type == "ScrollView")
        {
            if (!node.IsVirtualManaged)
                ArrangeScrollChildren(node, assignedCanvasRect, node.ClipRect, fullScreenClip, transform, fonts, diagnostics, activeBreakpoints);
        }
        else if (type == "List")
        {
            if (!node.IsVirtualManaged)
                ArrangeListChildren(node, assignedCanvasRect, node.ClipRect, fullScreenClip, transform, fonts, diagnostics, activeBreakpoints);
        }
        else if (type == "Grid")
        {
            if (!node.IsVirtualManaged)
                ArrangeGridChildren(node, assignedCanvasRect, node.ClipRect, fullScreenClip, transform, fonts, diagnostics, activeBreakpoints);
        }
        else
        {
            (float pl, float pt, float pr, float pb) = GetOverlayAwarePadding(node, type);
            float headerH = type is "Window" or "Modal" ? MathF.Max(0f, (float)GetDouble(node, "headerHeight", 36.0)) : 0f;
            var innerParent = new UiRect(
                assignedCanvasRect.X + pl,
                assignedCanvasRect.Y + headerH + pt,
                MathF.Max(0f, assignedCanvasRect.Width - pl - pr),
                MathF.Max(0f, assignedCanvasRect.Height - headerH - pt - pb));
            foreach (UiRuntimeNode child in node.Children)
            {
                UiRect childRect = ComputeFreeChildRect(child, innerParent, diagnostics,
                    out UiSizeSource cwSrc, out UiSizeSource chSrc, out bool cwMin, out bool cwMax, out bool chMin, out bool chMax);
                ArrangeRecursive(child, childRect, node.ClipRect, fullScreenClip, transform, fonts, diagnostics, activeBreakpoints, cwSrc, chSrc, cwMin, cwMax, chMin, chMax);
            }
        }

        node.Dirty &= ~UiDirtyFlags.Layout;
    }

    private static void ArrangeStackChildren(
        UiRuntimeNode stack,
        UiRect stackRect,
        UiRect clipRect,
        UiRect fullScreenClip,
        UiViewportTransform transform,
        UiFontRegistry fonts,
        List<UiDiagnostic> diagnostics,
        string? activeBreakpoints)
    {
        bool horizontal = GetString(stack, "direction", "vertical") == "horizontal";
        (float pl, float pt, float pr, float pb) = GetVec4(stack, "padding");
        float gap = (float)GetDouble(stack, "gap", 0.0);
        string alignItems = GetString(stack, "alignItems", "start");
        string justify = GetString(stack, "justifyContent", "start");

        float innerX = stackRect.X + pl;
        float innerY = stackRect.Y + pt;
        float innerW = MathF.Max(0f, stackRect.Width - pl - pr);
        float innerH = MathF.Max(0f, stackRect.Height - pt - pb);
        float availMain = horizontal ? innerW : innerH;
        float availCross = horizontal ? innerH : innerW;

        var visibleChildren = new List<UiRuntimeNode>(stack.Children.Count);
        float usedMain = 0f;
        float totalGrow = 0f;
        foreach (UiRuntimeNode child in stack.Children)
        {
            if (!child.IsVisible)
            {
                ArrangeRecursive(child, UiRect.Empty, clipRect, fullScreenClip, transform, fonts, diagnostics, activeBreakpoints,
                    UiSizeSource.Fixed, UiSizeSource.Fixed, false, false, false, false);
                continue;
            }
            visibleChildren.Add(child);
            (float ml, float mt, float mr, float mb) = GetVec4(child, "margin");
            usedMain += horizontal ? (child.MeasuredWidth + ml + mr) : (child.MeasuredHeight + mt + mb);
            totalGrow += (float)GetDouble(child, "grow", 0.0);
        }
        if (visibleChildren.Count > 1) usedMain += gap * (visibleChildren.Count - 1);
        float extraMain = MathF.Max(0f, availMain - usedMain);

        float startOffset = 0f;
        float effectiveGap = gap;
        if (totalGrow <= 0f && visibleChildren.Count > 0)
        {
            switch (justify)
            {
                case "center": startOffset = extraMain * 0.5f; break;
                case "end": startOffset = extraMain; break;
                case "spaceBetween":
                    if (visibleChildren.Count > 1) effectiveGap = gap + extraMain / (visibleChildren.Count - 1);
                    break;
            }
        }

        float cursor = startOffset;
        foreach (UiRuntimeNode child in visibleChildren)
        {
            (float ml, float mt, float mr, float mb) = GetVec4(child, "margin");
            (float minW, float minH) = GetVec2(child, "minSize");
            (float maxW, float maxH) = GetVec2(child, "maxSize");
            string wMode = GetString(child, "widthMode", "auto");
            string hMode = GetString(child, "heightMode", "auto");
            float grow = (float)GetDouble(child, "grow", 0.0);
            float growShare = (totalGrow > 0f && grow > 0f) ? (extraMain * (grow / totalGrow)) : 0f;

            float mainMin = horizontal ? minW : minH;
            float mainMax = horizontal ? maxW : maxH;
            float crossMin = horizontal ? minH : minW;
            float crossMax = horizontal ? maxH : maxW;
            float baseMain = horizontal ? child.MeasuredWidth : child.MeasuredHeight;
            bool childFillMain = (horizontal ? wMode : hMode) == "fill";
            float rawMain = childFillMain && totalGrow <= 0f ? MathF.Max(baseMain, availMain - (horizontal ? ml + mr : mt + mb)) : (baseMain + growShare);
            float childMain = ClampSizeWithFlags(rawMain, mainMin, mainMax, out bool mMinC, out bool mMaxC);

            float childCrossBase = horizontal ? child.MeasuredHeight : child.MeasuredWidth;
            float crossMargin = horizontal ? (mt + mb) : (ml + mr);
            bool childFillCross = alignItems == "stretch" || (horizontal ? hMode : wMode) == "fill";
            float rawCross = childFillCross ? MathF.Max(0f, availCross - crossMargin) : childCrossBase;
            float childCross = ClampSizeWithFlags(rawCross, crossMin, crossMax, out bool cMinC, out bool cMaxC);
            float crossOffset = alignItems switch
            {
                "center" => MathF.Max(0f, (availCross - childCross - crossMargin) * 0.5f),
                "end" => MathF.Max(0f, availCross - childCross - crossMargin),
                _ => 0f,
            };

            UiSizeSource mainSrc = growShare > 0.01f ? UiSizeSource.StackGrow : (childFillMain ? UiSizeSource.ParentFill : (horizontal ? child.LayoutInfo.WidthSource : child.LayoutInfo.HeightSource));
            UiSizeSource crossSrc = childFillCross ? UiSizeSource.ParentFill : (horizontal ? child.LayoutInfo.HeightSource : child.LayoutInfo.WidthSource);
            UiRect rect = horizontal
                ? new UiRect(innerX + cursor + ml, innerY + crossOffset + mt, childMain, childCross)
                : new UiRect(innerX + crossOffset + ml, innerY + cursor + mt, childCross, childMain);
            ArrangeRecursive(child, rect, clipRect, fullScreenClip, transform, fonts, diagnostics, activeBreakpoints,
                horizontal ? mainSrc : crossSrc, horizontal ? crossSrc : mainSrc,
                horizontal ? mMinC : cMinC, horizontal ? mMaxC : cMaxC,
                horizontal ? cMinC : mMinC, horizontal ? cMaxC : mMaxC);
            cursor += childMain + (horizontal ? (ml + mr) : (mt + mb)) + effectiveGap;
        }
    }

    private static void ArrangeScrollChildren(
        UiRuntimeNode scroll,
        UiRect scrollRect,
        UiRect clipRect,
        UiRect fullScreenClip,
        UiViewportTransform transform,
        UiFontRegistry fonts,
        List<UiDiagnostic> diagnostics,
        string? activeBreakpoints)
    {
        (float pl, float pt, float pr, float pb) = GetVec4(scroll, "padding");
        float innerW = MathF.Max(0f, scrollRect.Width - pl - pr);
        float totalH = pt + pb;
        for (int i = 0; i < scroll.Children.Count; ++i)
            if (scroll.Children[i].IsVisible) totalH += scroll.Children[i].MeasuredHeight;
        scroll.ContentHeight = totalH;
        float maxScroll = MathF.Max(0f, totalH - scrollRect.Height);
        scroll.ScrollOffsetY = Math.Clamp(scroll.ScrollOffsetY, 0f, maxScroll);

        float cursorY = scrollRect.Y + pt - scroll.ScrollOffsetY;
        for (int i = 0; i < scroll.Children.Count; ++i)
        {
            UiRuntimeNode child = scroll.Children[i];
            if (!child.IsVisible)
            {
                ArrangeRecursive(child, UiRect.Empty, clipRect, fullScreenClip, transform, fonts, diagnostics, activeBreakpoints,
                    UiSizeSource.Fixed, UiSizeSource.Fixed, false, false, false, false);
                continue;
            }
            bool filled = child.MeasuredWidth <= 0f || GetString(child, "widthMode", "auto") == "fill";
            float w = filled ? innerW : MathF.Min(child.MeasuredWidth, innerW);
            var rect = new UiRect(scrollRect.X + pl, cursorY, w, child.MeasuredHeight);
            ArrangeRecursive(child, rect, clipRect, fullScreenClip, transform, fonts, diagnostics, activeBreakpoints,
                filled ? UiSizeSource.ParentFill : child.LayoutInfo.WidthSource, child.LayoutInfo.HeightSource,
                false, false, false, false);
            cursorY += child.MeasuredHeight;
        }
    }

    private static void ArrangeListChildren(
        UiRuntimeNode list,
        UiRect listRect,
        UiRect clipRect,
        UiRect fullScreenClip,
        UiViewportTransform transform,
        UiFontRegistry fonts,
        List<UiDiagnostic> diagnostics,
        string? activeBreakpoints)
    {
        (float pl, float pt, float pr, float pb) = GetVec4(list, "padding");
        float gap = MathF.Max(0f, (float)GetDouble(list, "gap", 4.0));
        float defaultH = MathF.Max(8f, (float)GetDouble(list, "itemHeight", 44.0));
        float innerW = MathF.Max(0f, listRect.Width - pl - pr);

        int visCount = 0;
        float totalH = pt + pb;
        for (int i = 0; i < list.Children.Count; ++i)
        {
            UiRuntimeNode child = list.Children[i];
            if (!child.IsVisible) continue;
            totalH += child.MeasuredHeight > 0f ? child.MeasuredHeight : defaultH;
            visCount++;
        }
        if (visCount > 1) totalH += gap * (visCount - 1);
        list.ContentHeight = totalH;
        list.ScrollOffsetY = Math.Clamp(list.ScrollOffsetY, 0f, MathF.Max(0f, totalH - listRect.Height));

        float cursorY = listRect.Y + pt - list.ScrollOffsetY;
        for (int i = 0; i < list.Children.Count; ++i)
        {
            UiRuntimeNode child = list.Children[i];
            if (!child.IsVisible)
            {
                ArrangeRecursive(child, UiRect.Empty, clipRect, fullScreenClip, transform, fonts, diagnostics, activeBreakpoints,
                    UiSizeSource.Fixed, UiSizeSource.Fixed, false, false, false, false);
                continue;
            }
            float h = child.MeasuredHeight > 0f ? child.MeasuredHeight : defaultH;
            ArrangeRecursive(child, new UiRect(listRect.X + pl, cursorY, innerW, h), clipRect, fullScreenClip, transform, fonts, diagnostics, activeBreakpoints,
                UiSizeSource.ParentFill, child.MeasuredHeight > 0f ? child.LayoutInfo.HeightSource : UiSizeSource.Fixed,
                false, false, false, false);
            cursorY += h + gap;
        }
    }

    private static void ArrangeGridChildren(
        UiRuntimeNode grid,
        UiRect gridRect,
        UiRect clipRect,
        UiRect fullScreenClip,
        UiViewportTransform transform,
        UiFontRegistry fonts,
        List<UiDiagnostic> diagnostics,
        string? activeBreakpoints)
    {
        (int cols, float cellW) = ComputeEffectiveGridColumns(grid, gridRect.Width);
        bool autoCols = GetBool(grid, "autoColumns", false);
        (_, float cellH) = GetVec2(grid, "cellSize");
        if (cellH <= 0f) cellH = 96f;
        float colGap = MathF.Max(0f, (float)GetDouble(grid, "columnGap", 8.0));
        float rowGap = MathF.Max(0f, (float)GetDouble(grid, "rowGap", 8.0));
        (float pl, float pt, float pr, float pb) = GetVec4(grid, "padding");

        int visCount = 0;
        for (int i = 0; i < grid.Children.Count; ++i)
            if (grid.Children[i].IsVisible) visCount++;
        int rows = (visCount + cols - 1) / cols;
        float totalH = rows == 0 ? (pt + pb) : (pt + pb + rows * cellH + Math.Max(0, rows - 1) * rowGap);
        grid.ContentHeight = totalH;
        grid.ScrollOffsetY = Math.Clamp(grid.ScrollOffsetY, 0f, MathF.Max(0f, totalH - gridRect.Height));

        int slot = 0;
        for (int i = 0; i < grid.Children.Count; ++i)
        {
            UiRuntimeNode child = grid.Children[i];
            if (!child.IsVisible)
            {
                ArrangeRecursive(child, UiRect.Empty, clipRect, fullScreenClip, transform, fonts, diagnostics, activeBreakpoints,
                    UiSizeSource.Fixed, UiSizeSource.Fixed, false, false, false, false);
                continue;
            }
            int r = slot / cols;
            int c = slot % cols;
            float x = gridRect.X + pl + c * (cellW + colGap);
            float y = gridRect.Y + pt + r * (cellH + rowGap) - grid.ScrollOffsetY;
            ArrangeRecursive(child, new UiRect(x, y, cellW, cellH), clipRect, fullScreenClip, transform, fonts, diagnostics, activeBreakpoints,
                autoCols ? UiSizeSource.GridAutoColumn : UiSizeSource.Fixed, UiSizeSource.Fixed,
                false, false, false, false);
            slot++;
        }
    }

    // Second pass placing anchored Popup/Tooltip overlays relative to their anchorTarget clamped inside canvas bounds (Spec 0260 R2).
    private static void ResolveAnchoredOverlaysRecursive(
        UiRuntimeNode root,
        UiRuntimeNode node,
        UiRect canvasBounds,
        UiRect fullScreenClip,
        UiViewportTransform transform,
        UiFontRegistry fonts,
        List<UiDiagnostic> diagnostics,
        string? activeBreakpoints)
    {
        if (!node.IsVisible) return;
        string type = node.Source.Type ?? string.Empty;
        if (type is "Popup" or "Tooltip")
        {
            string placement = GetString(node, "placement", type == "Tooltip" ? "top" : "bottomStart");
            string targetId = node.GetEffectiveAnchorTarget();
            if (!string.IsNullOrWhiteSpace(targetId) && !string.Equals(placement, "manual", StringComparison.Ordinal))
            {
                UiRuntimeNode? target = FindNodeById(root, targetId.Trim());
                if (target is { IsVisible: true } && !target.CanvasRect.IsEmpty)
                {
                    (float ox, float oy) = node.TryGetProp("offset", out _)
                        ? GetVec2(node, "offset")
                        : (0f, type == "Tooltip" ? 8f : 6f);
                    UiRect tr = target.CanvasRect;
                    float w = node.CanvasRect.Width > 0f ? node.CanvasRect.Width : node.MeasuredWidth;
                    float h = node.CanvasRect.Height > 0f ? node.CanvasRect.Height : node.MeasuredHeight;
                    (float x, float y) = placement switch
                    {
                        "top" => (tr.X + (tr.Width - w) * 0.5f + ox, tr.Y - h - oy),
                        "topStart" => (tr.X + ox, tr.Y - h - oy),
                        "topEnd" => (tr.Right - w + ox, tr.Y - h - oy),
                        "bottom" => (tr.X + (tr.Width - w) * 0.5f + ox, tr.Bottom + oy),
                        "bottomEnd" => (tr.Right - w + ox, tr.Bottom + oy),
                        "left" => (tr.X - w - ox, tr.Y + (tr.Height - h) * 0.5f + oy),
                        "right" => (tr.Right + ox, tr.Y + (tr.Height - h) * 0.5f + oy),
                        "center" => (tr.X + (tr.Width - w) * 0.5f + ox, tr.Y + (tr.Height - h) * 0.5f + oy),
                        _ => (tr.X + ox, tr.Bottom + oy), // bottomStart default
                    };
                    float maxX = MathF.Max(0f, canvasBounds.Width - w);
                    float maxY = MathF.Max(0f, canvasBounds.Height - h);
                    UiRect placed = new(Math.Clamp(x, 0f, maxX), Math.Clamp(y, 0f, maxY), w, h);
                    ArrangeRecursive(node, placed, fullScreenClip, fullScreenClip, transform, fonts, diagnostics, activeBreakpoints,
                        node.LayoutInfo.WidthSource, node.LayoutInfo.HeightSource,
                        node.LayoutInfo.WidthClampedMin, node.LayoutInfo.WidthClampedMax,
                        node.LayoutInfo.HeightClampedMin, node.LayoutInfo.HeightClampedMax);
                }
            }
        }
        for (int i = 0; i < node.Children.Count; ++i)
            ResolveAnchoredOverlaysRecursive(root, node.Children[i], canvasBounds, fullScreenClip, transform, fonts, diagnostics, activeBreakpoints);
    }

    private static UiRuntimeNode? FindNodeById(UiRuntimeNode node, string id)
    {
        if (string.Equals(node.Id, id, StringComparison.Ordinal)) return node;
        for (int i = 0; i < node.Children.Count; ++i)
        {
            UiRuntimeNode? found = FindNodeById(node.Children[i], id);
            if (found is not null) return found;
        }
        return null;
    }

    internal static (float L, float T, float R, float B) GetOverlayAwarePadding(UiRuntimeNode node, string type)
    {
        if (node.TryGetProp("padding", out _)) return GetVec4(node, "padding");
        return type switch
        {
            "Window" => (12f, 12f, 12f, 12f),
            "Popup" => (10f, 10f, 10f, 10f),
            "Modal" => (14f, 14f, 14f, 14f),
            "Tooltip" => (10f, 6f, 10f, 6f),
            _ => (0f, 0f, 0f, 0f),
        };
    }

    private static UiRect ComputeFreeChildRect(
        UiRuntimeNode child,
        UiRect parentRect,
        List<UiDiagnostic> diagnostics,
        out UiSizeSource wSource,
        out UiSizeSource hSource,
        out bool wClampedMin,
        out bool wClampedMax,
        out bool hClampedMin,
        out bool hClampedMax)
    {
        string anchor = GetString(child, "anchor", "topLeft");
        string wMode = GetString(child, "widthMode", "auto");
        string hMode = GetString(child, "heightMode", "auto");
        (float minW, float minH) = GetVec2(child, "minSize");
        (float maxW, float maxH) = GetVec2(child, "maxSize");
        (float inL, float inT, float inR, float inB) = GetInset(child);

        bool stretchX = StretchesHorizontal(anchor);
        bool stretchY = StretchesVertical(anchor);
        bool fillX = !stretchX && wMode == "fill";
        bool fillY = !stretchY && hMode == "fill";

        wClampedMin = false; wClampedMax = false;
        hClampedMin = false; hClampedMax = false;

        float w;
        if (stretchX || fillX)
        {
            float rawW = MathF.Max(0f, parentRect.Width - inL - inR);
            if (stretchX && minW > 0f && inL + inR + minW > parentRect.Width + 0.5f)
            {
                child.LayoutInfo = child.LayoutInfo with { HasConflict = true };
                diagnostics.Add(UiDiagnostic.Warning(UiErrorCode.LayoutConflict,
                    $"Stretched node '{child.Id}' inset ({inL + inR:F0}) + minSize.x ({minW:F0}) exceeds parent width ({parentRect.Width:F0}).",
                    nodeId: child.Id, property: "minSize", suggestion: "Reduce horizontal inset or minSize[0] for narrow viewports."));
            }
            w = ClampSizeWithFlags(rawW, minW, maxW, out wClampedMin, out wClampedMax);
            wSource = stretchX ? UiSizeSource.AnchorStretch : UiSizeSource.ParentFill;
        }
        else
        {
            w = child.MeasuredWidth;
            wSource = child.LayoutInfo.WidthSource;
        }

        float h;
        if (stretchY || fillY)
        {
            float rawH = MathF.Max(0f, parentRect.Height - inT - inB);
            if (stretchY && minH > 0f && inT + inB + minH > parentRect.Height + 0.5f)
            {
                child.LayoutInfo = child.LayoutInfo with { HasConflict = true };
                diagnostics.Add(UiDiagnostic.Warning(UiErrorCode.LayoutConflict,
                    $"Stretched node '{child.Id}' inset ({inT + inB:F0}) + minSize.y ({minH:F0}) exceeds parent height ({parentRect.Height:F0}).",
                    nodeId: child.Id, property: "minSize", suggestion: "Reduce vertical inset or minSize[1] for short viewports."));
            }
            h = ClampSizeWithFlags(rawH, minH, maxH, out hClampedMin, out hClampedMax);
            hSource = stretchY ? UiSizeSource.AnchorStretch : UiSizeSource.ParentFill;
        }
        else
        {
            h = child.MeasuredHeight;
            hSource = child.LayoutInfo.HeightSource;
        }

        float x = stretchX
            ? parentRect.X + inL
            : anchor switch
            {
                "topCenter" or "center" or "bottomCenter" or "stretchCenterY" => parentRect.X + (parentRect.Width - w) * 0.5f + inL,
                "topRight" or "centerRight" or "bottomRight" or "stretchRight" => parentRect.Right - w - inR,
                _ => parentRect.X + inL,
            };
        float y = stretchY
            ? parentRect.Y + inT
            : anchor switch
            {
                "centerLeft" or "center" or "centerRight" or "stretchCenterX" => parentRect.Y + (parentRect.Height - h) * 0.5f + inT,
                "bottomLeft" or "bottomCenter" or "bottomRight" or "stretchBottom" => parentRect.Bottom - h - inB,
                _ => parentRect.Y + inT,
            };
        return new UiRect(x, y, w, h);
    }

    private static (float L, float T, float R, float B) GetInset(UiRuntimeNode node)
    {
        if (node.TryGetProp("inset", out UiPropValue? ins) && ins is not null)
        {
            if (ins.Kind == UiPropKind.Vec2)
            {
                var v = ins.AsVec2();
                return ((float)v[0], (float)v[1], (float)v[0], (float)v[1]);
            }
            if (ins.Kind == UiPropKind.Vec4)
            {
                var v = ins.AsVec4();
                return ((float)v[0], (float)v[1], (float)v[2], (float)v[3]);
            }
        }
        return (0f, 0f, 0f, 0f);
    }

    private static void CheckStackChildConstraints(UiRuntimeNode stack, UiRuntimeNode child, List<UiDiagnostic> diagnostics)
    {
        if (child.Source.Props.ContainsKey("anchor"))
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LayoutControlledProperty,
                $"Child '{child.Id}' inside Stack '{stack.Id}' cannot set 'anchor'.", nodeId: child.Id, property: "anchor"));
        if (child.Source.Props.ContainsKey("inset"))
            diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LayoutControlledProperty,
                $"Child '{child.Id}' inside Stack '{stack.Id}' cannot set 'inset'.", nodeId: child.Id, property: "inset"));
    }

    private static float ClampSize(float value, float min, float max) =>
        ClampSizeWithFlags(value, min, max, out _, out _);

    private static float ClampSizeWithFlags(float value, float min, float max, out bool clampedMin, out bool clampedMax)
    {
        clampedMin = false;
        clampedMax = false;
        if (min > 0f && value < min) { value = min; clampedMin = true; }
        if (max > 0f && value > max) { value = max; clampedMax = true; }
        return MathF.Max(0f, value);
    }

    private static UiWrapMode ParseWrap(string s) => s switch { "none" => UiWrapMode.None, "char" => UiWrapMode.Char, _ => UiWrapMode.Word };
    private static UiTextAlign ParseAlign(string s) => s switch { "center" => UiTextAlign.Center, "right" => UiTextAlign.Right, _ => UiTextAlign.Left };

    internal static bool GetBool(UiRuntimeNode n, string key, bool fallback) =>
        n.TryGetProp(key, out UiPropValue? v) && v is not null && v.Kind == UiPropKind.Bool ? v.AsBool() : fallback;

    internal static double GetDouble(UiRuntimeNode n, string key, double fallback) =>
        n.TryGetProp(key, out UiPropValue? v) && v is not null && (v.Kind == UiPropKind.Double || v.Kind == UiPropKind.Int) ? v.AsDouble() : fallback;

    internal static string GetString(UiRuntimeNode n, string key, string fallback) =>
        n.TryGetProp(key, out UiPropValue? v) && v is not null && v.Kind == UiPropKind.String ? v.AsString() : fallback;

    internal static IReadOnlyList<string> GetStringList(UiRuntimeNode n, string key) =>
        n.TryGetProp(key, out UiPropValue? v) && v is not null && v.Kind == UiPropKind.StringList ? v.AsStringList() : Array.Empty<string>();

    internal static UiSelectionMode ParseSelectionMode(string? value) => value switch
    {
        "none" => UiSelectionMode.None,
        "multiple" => UiSelectionMode.Multiple,
        _ => UiSelectionMode.Single,
    };

    internal static (float X, float Y) GetVec2(UiRuntimeNode n, string key)
    {
        if (n.TryGetProp(key, out UiPropValue? v) && v is not null && v.Kind == UiPropKind.Vec2)
        {
            var s = v.AsVec2();
            return ((float)s[0], (float)s[1]);
        }
        return (0f, 0f);
    }

    internal static (float X, float Y, float Z, float W) GetVec4(UiRuntimeNode n, string key)
    {
        if (n.TryGetProp(key, out UiPropValue? v) && v is not null && v.Kind == UiPropKind.Vec4)
        {
            var s = v.AsVec4();
            return ((float)s[0], (float)s[1], (float)s[2], (float)s[3]);
        }
        return (0f, 0f, 0f, 0f);
    }
}
