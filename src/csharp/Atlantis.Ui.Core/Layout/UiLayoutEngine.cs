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
    public UiDirtyFlags Dirty { get; internal set; } = UiDirtyFlags.All;
    public UiTextLayoutResult TextLayout { get; }

    public bool IsVisible { get; internal set; } = true;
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
    public bool? RuntimeDisabledOverride { get; internal set; }
    public UiPropValue? RuntimeColorOverride { get; internal set; }
    public UiPropValue? RuntimeBackgroundColorOverride { get; internal set; }

    // M8.1 control state: Dropdown popup, InputField IME composition, and List/Grid business-key selection (Spec 0255 R2/R3).
    public bool IsDropdownOpen { get; internal set; }
    public int DropdownHighlightIndex { get; internal set; } = -1;
    public string? ImePreeditText { get; internal set; }
    public string? SelectedItemKey { get; internal set; }
    public bool IsSelected { get; internal set; }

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
    public int BoundVirtualIndex { get; internal set; } = -1;
    public string? RuntimeItemKey { get; set; }
    // Unified scroll and collection sync hooks attached by UiVirtualList / UiVirtualGrid (Spec 0249 R8, Spec 0255 R2).
    internal Action<float>? OnScrollOffsetChanged { get; set; }
    internal Action? OnVirtualLayoutSync { get; set; }
    internal Action<IReadOnlyList<UiCollectionItem>>? OnCollectionItemsChanged { get; set; }
    internal Action<string?>? OnSelectedKeyChanged { get; set; }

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

    public string GetEffectiveText()
    {
        if (RuntimeTextOverride is not null) return RuntimeTextOverride;
        if (Source.Props.TryGetValue("text", out UiPropValue? t) && t.Kind == UiPropKind.String) return t.AsString();
        if (Source.Props.TryGetValue("label", out UiPropValue? l) && l.Kind == UiPropKind.String) return l.AsString();
        if (Source.Props.TryGetValue("textKey", out UiPropValue? tk) && tk.Kind == UiPropKind.String) return tk.AsString();
        if (Source.Props.TryGetValue("labelKey", out UiPropValue? lk) && lk.Kind == UiPropKind.String) return lk.AsString();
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
    public static void ComputeLayout(
        UiRuntimeNode root,
        UiViewportTransform transform,
        UiFontRegistry fonts,
        List<UiDiagnostic> diagnostics)
    {
        var canvasBounds = new UiRect(0f, 0f, transform.ReferenceWidth, transform.ReferenceHeight);
        var fullScreenClip = new UiRect(0f, 0f, transform.ViewportWidth, transform.ViewportHeight);
        MeasureRecursive(root, canvasBounds.Width, canvasBounds.Height, fonts, diagnostics);
        ArrangeRecursive(root, canvasBounds, fullScreenClip, transform, fonts, diagnostics);
    }

    private static void MeasureRecursive(UiRuntimeNode node, float availW, float availH, UiFontRegistry fonts, List<UiDiagnostic> diagnostics)
    {
        node.IsVisible = node.RuntimeVisibleOverride ?? GetBool(node, "visible", true);
        node.IsDisabled = node.RuntimeDisabledOverride ?? GetBool(node, "disabled", false);
        string type = node.Source.Type ?? "Panel";
        bool defaultInteractive = type is "Button" or "Toggle" or "Slider" or "Dropdown" or "InputField";
        node.IsInteractable = !node.IsDisabled && GetBool(node, "interactable", defaultInteractive);
        node.IsFocusable = !node.IsDisabled && GetBool(node, "focusable", defaultInteractive);

        if (!node.IsVisible)
        {
            node.MeasuredWidth = 0f;
            node.MeasuredHeight = 0f;
            return;
        }

        (float explicitW, float explicitH) = GetVec2(node, "size");
        (float minW, float minH) = GetVec2(node, "minSize");
        (float maxW, float maxH) = GetVec2(node, "maxSize");

        if (type == "Stack")
        {
            bool horizontal = GetString(node, "direction", "vertical") == "horizontal";
            (float pl, float pt, float pr, float pb) = GetVec4(node, "padding");
            float gap = (float)GetDouble(node, "gap", 0.0);
            float innerAvailW = MathF.Max(0f, (explicitW > 0f ? explicitW : availW) - pl - pr);
            float innerAvailH = MathF.Max(0f, (explicitH > 0f ? explicitH : availH) - pt - pb);

            float mainSum = 0f;
            float crossMax = 0f;
            int visCount = 0;
            foreach (UiRuntimeNode child in node.Children)
            {
                CheckStackChildConstraints(node, child, diagnostics);
                MeasureRecursive(child, innerAvailW, innerAvailH, fonts, diagnostics);
                if (!child.IsVisible) continue;
                (float ml, float mt, float mr, float mb) = GetVec4(child, "margin");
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
            node.MeasuredWidth = ClampSize(explicitW > 0f ? explicitW : contentW, minW, maxW);
            node.MeasuredHeight = ClampSize(explicitH > 0f ? explicitH : contentH, minH, maxH);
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
            float wrapWidth = explicitW > 0f ? MathF.Max(1f, explicitW - padX) : MathF.Max(1f, availW - padX);
            UiTextLayout.Layout(text, fonts, font, fontSize, wrapWidth, wrap, align, lineHeight, node.Id, node.TextLayout);
            foreach (UiDiagnostic d in node.TextLayout.Diagnostics) diagnostics.Add(d);

            float defaultMinH = type is "Toggle" or "Dropdown" or "InputField" ? 36f : 0f;
            float w = explicitW > 0f ? explicitW : (node.TextLayout.Width + padX);
            float h = explicitH > 0f ? explicitH : MathF.Max(defaultMinH, node.TextLayout.Height + padY);
            node.MeasuredWidth = ClampSize(w, minW, maxW);
            node.MeasuredHeight = ClampSize(h, minH, maxH);
            foreach (UiRuntimeNode child in node.Children)
                MeasureRecursive(child, node.MeasuredWidth, node.MeasuredHeight, fonts, diagnostics);
            return;
        }

        if (type == "Slider")
        {
            node.MeasuredWidth = ClampSize(explicitW > 0f ? explicitW : 220f, minW, maxW);
            node.MeasuredHeight = ClampSize(explicitH > 0f ? explicitH : 28f, minH, maxH);
            return;
        }

        float wDefault = explicitW > 0f ? explicitW : (node.Parent is null ? availW : 0f);
        float hDefault = explicitH > 0f ? explicitH : (node.Parent is null ? availH : 0f);
        node.MeasuredWidth = ClampSize(wDefault, minW, maxW);
        node.MeasuredHeight = ClampSize(hDefault, minH, maxH);
        foreach (UiRuntimeNode child in node.Children)
            MeasureRecursive(child, node.MeasuredWidth > 0f ? node.MeasuredWidth : availW, node.MeasuredHeight > 0f ? node.MeasuredHeight : availH, fonts, diagnostics);
    }

    private static void ArrangeRecursive(
        UiRuntimeNode node,
        UiRect assignedCanvasRect,
        UiRect parentScreenClip,
        UiViewportTransform transform,
        UiFontRegistry fonts,
        List<UiDiagnostic> diagnostics)
    {
        if (!node.IsVisible)
        {
            node.CanvasRect = UiRect.Empty;
            node.ScreenRect = UiRect.Empty;
            node.ClipRect = UiRect.Empty;
            node.Dirty &= ~UiDirtyFlags.Layout;
            return;
        }

        node.CanvasRect = assignedCanvasRect;
        node.ScreenRect = transform.CanvasRectToScreen(assignedCanvasRect);
        string type = node.Source.Type ?? "Panel";
        bool clip = GetBool(node, "clipContent", type is "ScrollView" or "List" or "Grid");
        node.ClipRect = clip ? parentScreenClip.Intersect(node.ScreenRect) : parentScreenClip;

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

        if (type == "Stack")
        {
            ArrangeStackChildren(node, assignedCanvasRect, node.ClipRect, transform, fonts, diagnostics);
        }
        else if (type == "ScrollView")
        {
            if (!node.IsVirtualManaged)
                ArrangeScrollChildren(node, assignedCanvasRect, node.ClipRect, transform, fonts, diagnostics);
        }
        else if (type == "List")
        {
            if (!node.IsVirtualManaged)
                ArrangeListChildren(node, assignedCanvasRect, node.ClipRect, transform, fonts, diagnostics);
        }
        else if (type == "Grid")
        {
            if (!node.IsVirtualManaged)
                ArrangeGridChildren(node, assignedCanvasRect, node.ClipRect, transform, fonts, diagnostics);
        }
        else
        {
            foreach (UiRuntimeNode child in node.Children)
            {
                UiRect childRect = ComputeFreeChildRect(child, assignedCanvasRect);
                ArrangeRecursive(child, childRect, node.ClipRect, transform, fonts, diagnostics);
            }
        }

        node.Dirty &= ~UiDirtyFlags.Layout;
    }

    private static void ArrangeStackChildren(
        UiRuntimeNode stack,
        UiRect stackRect,
        UiRect clipRect,
        UiViewportTransform transform,
        UiFontRegistry fonts,
        List<UiDiagnostic> diagnostics)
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
                ArrangeRecursive(child, UiRect.Empty, clipRect, transform, fonts, diagnostics);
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
            float grow = (float)GetDouble(child, "grow", 0.0);
            float growShare = (totalGrow > 0f && grow > 0f) ? (extraMain * (grow / totalGrow)) : 0f;

            float childMain = (horizontal ? child.MeasuredWidth : child.MeasuredHeight) + growShare;
            float childCrossBase = horizontal ? child.MeasuredHeight : child.MeasuredWidth;
            float crossMargin = horizontal ? (mt + mb) : (ml + mr);
            float childCross = alignItems == "stretch" ? MathF.Max(0f, availCross - crossMargin) : childCrossBase;
            float crossOffset = alignItems switch
            {
                "center" => MathF.Max(0f, (availCross - childCross - crossMargin) * 0.5f),
                "end" => MathF.Max(0f, availCross - childCross - crossMargin),
                _ => 0f,
            };

            UiRect rect = horizontal
                ? new UiRect(innerX + cursor + ml, innerY + crossOffset + mt, childMain, childCross)
                : new UiRect(innerX + crossOffset + ml, innerY + cursor + mt, childCross, childMain);
            ArrangeRecursive(child, rect, clipRect, transform, fonts, diagnostics);
            cursor += childMain + (horizontal ? (ml + mr) : (mt + mb)) + effectiveGap;
        }
    }

    private static void ArrangeScrollChildren(
        UiRuntimeNode scroll,
        UiRect scrollRect,
        UiRect clipRect,
        UiViewportTransform transform,
        UiFontRegistry fonts,
        List<UiDiagnostic> diagnostics)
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
                ArrangeRecursive(child, UiRect.Empty, clipRect, transform, fonts, diagnostics);
                continue;
            }
            float w = child.MeasuredWidth > 0f ? MathF.Min(child.MeasuredWidth, innerW) : innerW;
            var rect = new UiRect(scrollRect.X + pl, cursorY, w, child.MeasuredHeight);
            ArrangeRecursive(child, rect, clipRect, transform, fonts, diagnostics);
            cursorY += child.MeasuredHeight;
        }
    }

    private static void ArrangeListChildren(
        UiRuntimeNode list,
        UiRect listRect,
        UiRect clipRect,
        UiViewportTransform transform,
        UiFontRegistry fonts,
        List<UiDiagnostic> diagnostics)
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
                ArrangeRecursive(child, UiRect.Empty, clipRect, transform, fonts, diagnostics);
                continue;
            }
            float h = child.MeasuredHeight > 0f ? child.MeasuredHeight : defaultH;
            ArrangeRecursive(child, new UiRect(listRect.X + pl, cursorY, innerW, h), clipRect, transform, fonts, diagnostics);
            cursorY += h + gap;
        }
    }

    private static void ArrangeGridChildren(
        UiRuntimeNode grid,
        UiRect gridRect,
        UiRect clipRect,
        UiViewportTransform transform,
        UiFontRegistry fonts,
        List<UiDiagnostic> diagnostics)
    {
        int cols = Math.Max(1, (int)GetDouble(grid, "columns", 4.0));
        (float cellW, float cellH) = GetVec2(grid, "cellSize");
        if (cellW <= 0f) cellW = 96f;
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
                ArrangeRecursive(child, UiRect.Empty, clipRect, transform, fonts, diagnostics);
                continue;
            }
            int r = slot / cols;
            int c = slot % cols;
            float x = gridRect.X + pl + c * (cellW + colGap);
            float y = gridRect.Y + pt + r * (cellH + rowGap) - grid.ScrollOffsetY;
            ArrangeRecursive(child, new UiRect(x, y, cellW, cellH), clipRect, transform, fonts, diagnostics);
            slot++;
        }
    }

    private static UiRect ComputeFreeChildRect(UiRuntimeNode child, UiRect parentRect)
    {
        string anchor = GetString(child, "anchor", "topLeft");
        float w = child.MeasuredWidth;
        float h = child.MeasuredHeight;

        float inL = 0f, inT = 0f, inR = 0f, inB = 0f;
        if (child.TryGetProp("inset", out UiPropValue? ins) && ins is not null)
        {
            if (ins.Kind == UiPropKind.Vec2)
            {
                var v = ins.AsVec2();
                inL = (float)v[0]; inT = (float)v[1]; inR = (float)v[0]; inB = (float)v[1];
            }
            else if (ins.Kind == UiPropKind.Vec4)
            {
                var v = ins.AsVec4();
                inL = (float)v[0]; inT = (float)v[1]; inR = (float)v[2]; inB = (float)v[3];
            }
        }

        if (anchor == "stretch")
            return new UiRect(parentRect.X + inL, parentRect.Y + inT, MathF.Max(0f, parentRect.Width - inL - inR), MathF.Max(0f, parentRect.Height - inT - inB));

        float x = anchor switch
        {
            "topCenter" or "center" or "bottomCenter" => parentRect.X + (parentRect.Width - w) * 0.5f + inL,
            "topRight" or "centerRight" or "bottomRight" => parentRect.Right - w - inR,
            _ => parentRect.X + inL,
        };
        float y = anchor switch
        {
            "centerLeft" or "center" or "centerRight" => parentRect.Y + (parentRect.Height - h) * 0.5f + inT,
            "bottomLeft" or "bottomCenter" or "bottomRight" => parentRect.Bottom - h - inB,
            _ => parentRect.Y + inT,
        };
        return new UiRect(x, y, w, h);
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

    private static float ClampSize(float value, float min, float max)
    {
        if (min > 0f && value < min) value = min;
        if (max > 0f && value > max) value = max;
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
