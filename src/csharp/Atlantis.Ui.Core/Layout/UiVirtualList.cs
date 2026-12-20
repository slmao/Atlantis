using System;
using System.Collections.Generic;
using Atlantis.Ui.Core.Runtime;
using Atlantis.Ui.Core.Text;

namespace Atlantis.Ui.Core.Layout;

// O(visible) virtualized scroll list controller recycling a fixed pool of UiRuntimeNode rows with 0 B/frame steady-state scrolling.
public sealed class UiVirtualList
{
    private readonly UiInstance _instance;
    private readonly UiRuntimeNode _container;
    private readonly float _itemHeight;
    private readonly float _gap;
    private readonly Action<UiRuntimeNode, int> _bindRow;
    private readonly UiRuntimeNode[] _pool;
    private readonly UiFontRegistry _fonts;
    private int _itemCount;
    private float _scrollOffsetY;
    private int _firstVisibleIndex;
    private int _lastVisibleIndex = -1;
    private int _focusedIndex = -1;
    private string? _focusedItemKey;

    public UiVirtualList(
        UiInstance instance,
        UiRuntimeNode scrollContainer,
        float itemHeight,
        int itemCount,
        Action<UiRuntimeNode, int> bindRow,
        UiFontRegistry? fonts = null,
        float gap = 0f,
        string rowWidgetType = "Button",
        string? rowClickAction = null)
    {
        _instance = instance ?? throw new ArgumentNullException(nameof(instance));
        _container = scrollContainer ?? throw new ArgumentNullException(nameof(scrollContainer));
        _itemHeight = MathF.Max(8f, itemHeight);
        _gap = MathF.Max(0f, gap);
        _itemCount = Math.Max(0, itemCount);
        _bindRow = bindRow ?? throw new ArgumentNullException(nameof(bindRow));
        _fonts = fonts ?? new UiFontRegistry();

        _container.IsVirtualManaged = true;
        _container.OnScrollOffsetChanged = SetScrollOffset;
        _container.OnVirtualLayoutSync = () => SyncVisibleWindow(forceRebind: false);
        _container.Children.Clear();

        _instance.UpdateLayout();
        float viewH = MathF.Max(_itemHeight, _container.CanvasRect.Height);
        int poolSize = Math.Max(2, (int)MathF.Ceiling(viewH / (_itemHeight + _gap)) + 2);
        _pool = new UiRuntimeNode[poolSize];

        for (int i = 0; i < poolSize; ++i)
        {
            var src = new UiNode
            {
                Id = $"{_container.Id}/row_{i}",
                Type = rowWidgetType,
            };
            if (!string.IsNullOrEmpty(rowClickAction))
                src.Events["click"] = new UiEventAction(rowClickAction);
            src.Props["size"] = UiPropValue.FromVec2(MathF.Max(32f, _container.CanvasRect.Width), _itemHeight);
            src.Props["backgroundColor"] = UiPropValue.FromVec4(0.14, 0.18, 0.25, 0.92);
            src.Props["hoverColor"] = UiPropValue.FromVec4(0.24, 0.34, 0.48, 0.96);
            src.Props["textColor"] = UiPropValue.FromVec4(1, 1, 1, 1);
            src.Props["fontSize"] = UiPropValue.FromDouble(16);
            var rn = new UiRuntimeNode(src, _container)
            {
                IsVisible = false,
                IsInteractable = true,
                IsFocusable = true,
                BoundVirtualIndex = -1,
            };
            _pool[i] = rn;
            _container.Children.Add(rn);
        }

        UpdateContentHeight();
        SyncVisibleWindow(forceRebind: true);
    }

    public int ItemCount => _itemCount;
    public int PoolCapacity => _pool.Length;
    public float ScrollOffsetY => _scrollOffsetY;
    public float MaxScrollY => MathF.Max(0f, _container.ContentHeight - _container.CanvasRect.Height);
    public int FirstVisibleIndex => _firstVisibleIndex;
    public int LastVisibleIndex => _lastVisibleIndex;
    public int VisibleRowCount => _lastVisibleIndex >= _firstVisibleIndex ? (_lastVisibleIndex - _firstVisibleIndex + 1) : 0;
    public int FocusedIndex => _focusedIndex;

    public void SetItemCount(int count)
    {
        _itemCount = Math.Max(0, count);
        UpdateContentHeight();
        _scrollOffsetY = Math.Clamp(_scrollOffsetY, 0f, MaxScrollY);
        _container.ScrollOffsetY = _scrollOffsetY;
        bool clearedFocus = false;
        if (_focusedIndex >= _itemCount)
        {
            _focusedIndex = -1;
            _focusedItemKey = null;
            clearedFocus = true;
            for (int i = 0; i < _pool.Length; ++i)
            {
                _pool[i].IsFocused = false;
                _instance.ClearFocusIfNode(_pool[i]);
            }
        }
        SyncVisibleWindow(forceRebind: true, captureRouterFocus: !clearedFocus);
    }

    public void SetScrollOffset(float offsetY)
    {
        float clamped = Math.Clamp(offsetY, 0f, MaxScrollY);
        if (MathF.Abs(clamped - _scrollOffsetY) < 0.01f) return;
        _scrollOffsetY = clamped;
        _container.ScrollOffsetY = clamped;
        SyncVisibleWindow(forceRebind: false, captureRouterFocus: true);
    }

    public void ScrollBy(float deltaY) => SetScrollOffset(_scrollOffsetY + deltaY);

    // Focuses a logical item index explicitly without letting prior router focus overwrite the request (Spec 0254 R7).
    public bool FocusIndex(int index)
    {
        if (index < 0 || index >= _itemCount) return false;
        _focusedIndex = index;
        _focusedItemKey = null;
        float stride = _itemHeight + _gap;
        float rowTop = index * stride;
        float rowBottom = rowTop + _itemHeight;
        float viewH = _container.CanvasRect.Height;
        float nextScroll = _scrollOffsetY;
        if (rowTop < nextScroll) nextScroll = rowTop;
        else if (rowBottom > nextScroll + viewH) nextScroll = rowBottom - viewH;
        _scrollOffsetY = Math.Clamp(nextScroll, 0f, MaxScrollY);
        _container.ScrollOffsetY = _scrollOffsetY;
        SyncVisibleWindow(forceRebind: false, captureRouterFocus: false);

        UiRuntimeNode? focusedRow = null;
        for (int i = 0; i < _pool.Length; ++i)
        {
            bool match = _pool[i].IsVisible && _pool[i].BoundVirtualIndex == _focusedIndex;
            _pool[i].IsFocused = match;
            if (match) focusedRow = _pool[i];
        }
        _focusedItemKey = focusedRow?.RuntimeItemKey;
        if (focusedRow is not null) _instance.SetFocusedNodeDirect(focusedRow);
        _instance.NotifyExternalVisualChange();
        return true;
    }

    public UiRuntimeNode? FindVisibleRow(int logicalIndex)
    {
        for (int i = 0; i < _pool.Length; ++i)
            if (_pool[i].IsVisible && _pool[i].BoundVirtualIndex == logicalIndex)
                return _pool[i];
        return null;
    }

    public void SyncVisibleWindow(bool forceRebind) => SyncVisibleWindow(forceRebind, captureRouterFocus: true);

    public void SyncVisibleWindow(bool forceRebind, bool captureRouterFocus)
    {
        UiRect cr = _container.CanvasRect;
        UiRect clip = _container.ClipRect;
        UiViewportTransform transform = _instance.ViewportTransform;
        float stride = _itemHeight + _gap;

        // Capture logical focus from currently focused pool row only on non-explicit scroll/refresh (Spec 0254 R7).
        bool hadPoolFocus = false;
        string? routerFocusId = _instance.FocusedNodeId;
        for (int i = 0; i < _pool.Length; ++i)
        {
            if (routerFocusId is not null && string.Equals(routerFocusId, _pool[i].Id, StringComparison.Ordinal))
            {
                hadPoolFocus = true;
                if (captureRouterFocus && _pool[i].BoundVirtualIndex >= 0 && _pool[i].BoundVirtualIndex < _itemCount)
                {
                    _focusedIndex = _pool[i].BoundVirtualIndex;
                    _focusedItemKey = _pool[i].RuntimeItemKey;
                }
                break;
            }
        }

        if (_itemCount == 0 || cr.Height <= 0f)
        {
            _firstVisibleIndex = 0;
            _lastVisibleIndex = -1;
            _focusedIndex = -1;
            _focusedItemKey = null;
            for (int i = 0; i < _pool.Length; ++i)
            {
                _instance.CancelNodeInteraction(_pool[i]);
                if (hadPoolFocus) _instance.ClearFocusIfNode(_pool[i]);
                _pool[i].IsVisible = false;
                _pool[i].IsFocused = false;
                _pool[i].BoundVirtualIndex = -1;
            }
            _instance.NotifyExternalVisualChange();
            return;
        }

        int first = Math.Clamp((int)MathF.Floor(_scrollOffsetY / stride), 0, _itemCount - 1);
        int visibleSlots = Math.Min(_pool.Length, (int)MathF.Ceiling((cr.Height + (_scrollOffsetY - first * stride)) / stride) + 1);
        int last = Math.Min(_itemCount - 1, first + visibleSlots - 1);
        _firstVisibleIndex = first;
        _lastVisibleIndex = last;

        UiRuntimeNode? nextFocusedRow = null;
        for (int slot = 0; slot < _pool.Length; ++slot)
        {
            UiRuntimeNode row = _pool[slot];
            int idx = first + slot;
            if (idx > last)
            {
                if (row.BoundVirtualIndex != -1 || row.IsVisible)
                    _instance.CancelNodeInteraction(row);
                row.IsVisible = false;
                row.IsFocused = false;
                row.BoundVirtualIndex = -1;
                row.CanvasRect = UiRect.Empty;
                row.ScreenRect = UiRect.Empty;
                continue;
            }

            float rowY = cr.Y + idx * stride - _scrollOffsetY;
            var rect = new UiRect(cr.X, rowY, cr.Width, _itemHeight);
            row.IsVisible = true;
            row.CanvasRect = rect;
            row.ScreenRect = transform.CanvasRectToScreen(rect);
            row.ClipRect = clip;

            if (forceRebind || row.BoundVirtualIndex != idx)
            {
                int prevIdx = row.BoundVirtualIndex;
                string? prevKey = row.RuntimeItemKey;
                // Cancel stale press/touch capture before recycling onto a different index or replaced business key (Spec 0254 R7).
                if (prevIdx != idx)
                    _instance.CancelNodeInteraction(row);
                row.BoundVirtualIndex = idx;
                _bindRow(row, idx);
                if (prevIdx == idx && !string.Equals(prevKey, row.RuntimeItemKey, StringComparison.Ordinal))
                    _instance.CancelNodeInteraction(row);
                string text = row.GetEffectiveText();
                UiFontAsset font = _fonts.Resolve("default");
                UiTextLayout.Layout(text, _fonts, font, 16f, MathF.Max(1f, rect.Width - 16f), UiWrapMode.None, UiTextAlign.Left, 1.2f, row.Id, row.TextLayout);
            }

            bool isFocusedItem = _focusedItemKey is not null
                ? string.Equals(row.RuntimeItemKey, _focusedItemKey, StringComparison.Ordinal)
                : (idx == _focusedIndex);
            row.IsFocused = isFocusedItem;
            if (isFocusedItem) nextFocusedRow = row;
        }

        if (nextFocusedRow is not null && (hadPoolFocus || _focusedIndex >= 0))
        {
            _focusedIndex = nextFocusedRow.BoundVirtualIndex;
            _focusedItemKey = nextFocusedRow.RuntimeItemKey;
            _instance.SetFocusedNodeDirect(nextFocusedRow);
        }
        else if (hadPoolFocus)
        {
            for (int i = 0; i < _pool.Length; ++i) _instance.ClearFocusIfNode(_pool[i]);
        }

        _instance.NotifyExternalVisualChange();
    }

    private void UpdateContentHeight()
    {
        float stride = _itemHeight + _gap;
        _container.ContentHeight = _itemCount == 0 ? 0f : _itemCount * stride - _gap;
    }
}
