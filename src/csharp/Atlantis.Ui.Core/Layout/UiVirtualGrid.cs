using System;
using System.Collections.Generic;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Runtime;
using Atlantis.Ui.Core.Text;

namespace Atlantis.Ui.Core.Layout;

// O(visible) virtualized List/Grid controller preserving selection and focus by stable ItemKey across 1,000+ filtered items (Spec 0255 R2).
public sealed class UiVirtualGrid
{
    private readonly UiInstance _instance;
    private readonly UiRuntimeNode _container;
    private readonly UiFontRegistry _fonts;
    private readonly bool _isGrid;
    private readonly bool _autoColumns;
    private int _columns;
    private float _cellWidth;
    private readonly float _cellHeight;
    private readonly float _columnGap;
    private readonly float _rowGap;
    private readonly float _padLeft;
    private readonly float _padTop;
    private readonly float _padRight;
    private readonly float _padBottom;
    private readonly bool _stretchSingleColumn;
    private readonly string _rowWidgetType;
    private readonly string? _selectAction;
    private readonly UiSelectionMode _selectionMode;
    private readonly List<string> _selectedKeys = new(8);
    private float _lastLayoutCellWidth = -1f;
    private UiRuntimeNode[] _pool = Array.Empty<UiRuntimeNode>();
    private IReadOnlyList<UiCollectionItem> _items = Array.Empty<UiCollectionItem>();
    private float _scrollOffsetY;
    private int _firstVisibleIndex;
    private int _lastVisibleIndex = -1;
    private int _focusedIndex = -1;
    private string? _focusedItemKey;
    private string? _selectedItemKey;
    private string? _selectionAnchorKey;

    public UiVirtualGrid(UiInstance instance, UiRuntimeNode container, UiFontRegistry fonts)
    {
        _instance = instance ?? throw new ArgumentNullException(nameof(instance));
        _container = container ?? throw new ArgumentNullException(nameof(container));
        _fonts = fonts ?? new UiFontRegistry();

        _isGrid = string.Equals(container.Source.Type, "Grid", StringComparison.Ordinal);
        _autoColumns = _isGrid && UiLayoutEngine.GetBool(container, "autoColumns", false);
        _columns = _isGrid ? Math.Max(1, (int)UiLayoutEngine.GetDouble(container, "columns", 4.0)) : 1;
        (_padLeft, _padTop, _padRight, _padBottom) = UiLayoutEngine.GetVec4(container, "padding");
        if (_isGrid)
        {
            (float cw, float ch) = UiLayoutEngine.GetVec2(container, "cellSize");
            _cellWidth = MathF.Max(16f, cw > 0f ? cw : 96f);
            _cellHeight = MathF.Max(16f, ch > 0f ? ch : 96f);
            _columnGap = MathF.Max(0f, (float)UiLayoutEngine.GetDouble(container, "columnGap", 8.0));
            _rowGap = MathF.Max(0f, (float)UiLayoutEngine.GetDouble(container, "rowGap", 8.0));
            _stretchSingleColumn = false;
        }
        else
        {
            _cellWidth = 0f;
            _cellHeight = MathF.Max(8f, (float)UiLayoutEngine.GetDouble(container, "itemHeight", 44.0));
            _columnGap = 0f;
            _rowGap = MathF.Max(0f, (float)UiLayoutEngine.GetDouble(container, "gap", 4.0));
            _stretchSingleColumn = true;
        }

        string template = UiLayoutEngine.GetString(container, "itemTemplate", string.Empty);
        _rowWidgetType = string.IsNullOrWhiteSpace(template) || template.Contains('@') ? "Button" : template;
        _selectAction = container.Source.Events.TryGetValue("select", out UiEventAction? selEv)
            ? selEv.Action
            : (container.Source.Events.TryGetValue("click", out UiEventAction? clkEv) ? clkEv.Action : null);
        string initKey = UiLayoutEngine.GetString(container, "selectedKey", string.Empty);
        _selectionMode = UiLayoutEngine.ParseSelectionMode(UiLayoutEngine.GetString(container, "selectionMode", "single"));
        _selectedItemKey = _selectionMode == UiSelectionMode.None || string.IsNullOrEmpty(initKey) ? null : initKey;
        _selectionAnchorKey = _selectedItemKey;
        _container.SelectedItemKey = _selectedItemKey;
        _container.SelectedItemKeys.Clear();
        if (_selectedItemKey is not null)
        {
            _selectedKeys.Add(_selectedItemKey);
            _container.SelectedItemKeys.Add(_selectedItemKey);
        }

        _container.IsVirtualManaged = true;
        _container.OnScrollOffsetChanged = SetScrollOffset;
        _container.OnVirtualLayoutSync = () => SyncVisibleWindow(forceRebind: false, captureRouterFocus: true);
        _container.OnCollectionItemsChanged = SetItems;
        _container.OnSelectedKeyChanged = SetSelectedKey;
        _container.OnSelectedKeysChanged = SetSelectedKeys;
        _container.OnVirtualSelectionGesture = ApplySelectionGesture;
        _container.OnVirtualNavigateDelta = NavigateDelta;
        _container.OnVirtualContainsKey = ContainsLiveKey;
        _container.Children.Clear();

        EnsurePoolForViewport();
    }

    public int ItemCount => _items.Count;
    internal IReadOnlyList<UiCollectionItem> CurrentItems => _items;
    public int Columns => _columns;
    public int PoolCapacity => _pool.Length;
    public float ScrollOffsetY => _scrollOffsetY;
    public float MaxScrollY => MathF.Max(0f, _container.ContentHeight - _container.CanvasRect.Height);
    public int FirstVisibleIndex => _firstVisibleIndex;
    public int LastVisibleIndex => _lastVisibleIndex;
    public int VisibleItemCount => _lastVisibleIndex >= _firstVisibleIndex ? (_lastVisibleIndex - _firstVisibleIndex + 1) : 0;
    public int FocusedIndex => _focusedIndex;
    public string? FocusedItemKey => _focusedItemKey;
    public string? SelectedItemKey => _selectedItemKey;
    public UiSelectionMode SelectionMode => _selectionMode;
    public IReadOnlyList<string> SelectedItemKeys => _selectedKeys;
    public string? SelectionAnchorKey => _selectionAnchorKey;

    public bool IsKeySelected(string? itemKey)
    {
        if (string.IsNullOrEmpty(itemKey)) return false;
        for (int i = 0; i < _selectedKeys.Count; ++i)
            if (string.Equals(_selectedKeys[i], itemKey, StringComparison.Ordinal)) return true;
        return false;
    }

    public bool ContainsLiveKey(string itemKey)
    {
        int idx = FindItemIndexByKey(itemKey);
        return idx >= 0 && !_items[idx].Disabled;
    }

    internal bool TryGetItemSnapshot(string itemKey, out UiCollectionItem? item)
    {
        int idx = FindItemIndexByKey(itemKey);
        if (idx >= 0) { item = _items[idx]; return true; }
        item = null;
        return false;
    }

    public void SetItems(IReadOnlyList<UiCollectionItem> items)
    {
        _items = items ?? Array.Empty<UiCollectionItem>();
        UpdateContentHeight();
        _scrollOffsetY = Math.Clamp(_scrollOffsetY, 0f, MaxScrollY);
        _container.ScrollOffsetY = _scrollOffsetY;

        // Reconcile focused item by stable business ItemKey across filtering/reordering (Spec 0255 R2).
        bool clearedFocus = false;
        if (_focusedItemKey is not null)
        {
            int nextIdx = FindItemIndexByKey(_focusedItemKey);
            if (nextIdx >= 0)
            {
                _focusedIndex = nextIdx;
            }
            else
            {
                _focusedIndex = -1;
                _focusedItemKey = null;
                clearedFocus = true;
                ClearPoolFocus();
            }
        }
        else if (_focusedIndex >= _items.Count)
        {
            _focusedIndex = -1;
            clearedFocus = true;
            ClearPoolFocus();
        }

        // Reconcile business-key single/multi-selection after filtering or data replacement (Spec 0264 R2).
        if (_selectedKeys.Count > 0)
        {
            for (int i = _selectedKeys.Count - 1; i >= 0; --i)
            {
                if (FindItemIndexByKey(_selectedKeys[i]) < 0)
                    _selectedKeys.RemoveAt(i);
            }
            if (_selectedItemKey is not null && FindItemIndexByKey(_selectedItemKey) < 0)
                _selectedItemKey = _selectedKeys.Count > 0 ? _selectedKeys[^1] : null;
            if (_selectionAnchorKey is not null && FindItemIndexByKey(_selectionAnchorKey) < 0)
                _selectionAnchorKey = _selectedItemKey;
            SyncSelectedKeysToContainer();
        }
        else if (_selectedItemKey is not null && FindItemIndexByKey(_selectedItemKey) < 0)
        {
            _selectedItemKey = null;
            _selectionAnchorKey = null;
            SyncSelectedKeysToContainer();
        }

        _instance.NotifyCollectionItemsChanged(_container.Id);
        SyncVisibleWindow(forceRebind: true, captureRouterFocus: !clearedFocus);
    }

    public void SetSelectedKey(string? itemKey)
    {
        if (_selectionMode == UiSelectionMode.None) return;
        string? norm = string.IsNullOrEmpty(itemKey) ? null : itemKey;
        if (string.Equals(_selectedItemKey, norm, StringComparison.Ordinal) &&
            ((norm is null && _selectedKeys.Count == 0) || (norm is not null && _selectedKeys.Count == 1 && string.Equals(_selectedKeys[0], norm, StringComparison.Ordinal))))
            return;
        _selectedKeys.Clear();
        if (norm is not null) _selectedKeys.Add(norm);
        _selectedItemKey = norm;
        _selectionAnchorKey = norm;
        SyncSelectedKeysToContainer();
        RefreshPoolSelectionFlags();
        _instance.NotifyExternalVisualChange();
    }

    public void SetSelectedKeys(IReadOnlyList<string>? itemKeys)
    {
        if (_selectionMode == UiSelectionMode.None) return;
        _selectedKeys.Clear();
        if (itemKeys is not null)
        {
            int limit = _selectionMode == UiSelectionMode.Single ? 1 : itemKeys.Count;
            for (int i = 0; i < itemKeys.Count && _selectedKeys.Count < limit; ++i)
            {
                string k = itemKeys[i];
                if (!string.IsNullOrEmpty(k) && !IsKeySelected(k))
                    _selectedKeys.Add(k);
            }
        }
        _selectedItemKey = _selectedKeys.Count > 0 ? _selectedKeys[^1] : null;
        _selectionAnchorKey = _selectedKeys.Count > 0 ? _selectedKeys[0] : null;
        SyncSelectedKeysToContainer();
        RefreshPoolSelectionFlags();
        _instance.NotifyExternalVisualChange();
    }

    // Applies plain, Ctrl-toggle, or Shift-range selection strictly by business ItemKey (Spec 0264 R2).
    public bool ApplySelectionGesture(string itemKey, bool toggleMulti, bool rangeSelect)
    {
        if (_selectionMode == UiSelectionMode.None || string.IsNullOrEmpty(itemKey)) return false;
        int targetIdx = FindItemIndexByKey(itemKey);
        if (targetIdx < 0 || _items[targetIdx].Disabled) return false;

        if (_selectionMode == UiSelectionMode.Single || (!toggleMulti && !rangeSelect))
        {
            _selectedKeys.Clear();
            _selectedKeys.Add(itemKey);
            _selectedItemKey = itemKey;
            _selectionAnchorKey = itemKey;
        }
        else if (rangeSelect)
        {
            string? anchorKey = _selectionAnchorKey ?? _selectedItemKey;
            int anchorIdx = anchorKey is not null ? FindItemIndexByKey(anchorKey) : targetIdx;
            if (anchorIdx < 0) anchorIdx = targetIdx;
            if (!toggleMulti) _selectedKeys.Clear();
            int lo = Math.Min(anchorIdx, targetIdx);
            int hi = Math.Max(anchorIdx, targetIdx);
            for (int i = lo; i <= hi; ++i)
            {
                if (_items[i].Disabled) continue;
                string k = _items[i].Key;
                if (!IsKeySelected(k)) _selectedKeys.Add(k);
            }
            _selectedItemKey = itemKey;
            _selectionAnchorKey ??= _items[anchorIdx].Key;
        }
        else
        {
            int existing = -1;
            for (int i = 0; i < _selectedKeys.Count; ++i)
                if (string.Equals(_selectedKeys[i], itemKey, StringComparison.Ordinal)) { existing = i; break; }
            if (existing >= 0) _selectedKeys.RemoveAt(existing);
            else _selectedKeys.Add(itemKey);
            _selectedItemKey = _selectedKeys.Count > 0 ? _selectedKeys[^1] : null;
            _selectionAnchorKey = itemKey;
        }

        SyncSelectedKeysToContainer();
        RefreshPoolSelectionFlags();
        _instance.NotifyExternalVisualChange();
        return true;
    }

    // Moves logical 2D focus inside virtualized List/Grid and returns false at container edges so outer nav* can take over (Spec 0264 R4).
    public bool NavigateDelta(int dCol, int dRow)
    {
        if (_items.Count == 0) return false;
        int cur = _focusedIndex;
        if (cur < 0 || cur >= _items.Count)
        {
            for (int i = 0; i < _items.Count; ++i)
                if (!_items[i].Disabled) return FocusIndex(i);
            return false;
        }

        int cols = Math.Max(1, _columns);
        int curRow = cur / cols;
        int curCol = cur % cols;
        int nextRow = curRow + dRow;
        int nextCol = curCol + dCol;
        if (nextCol < 0 || nextCol >= cols || nextRow < 0) return false;
        int nextIdx = nextRow * cols + nextCol;
        while (nextIdx >= 0 && nextIdx < _items.Count && _items[nextIdx].Disabled)
        {
            nextRow += dRow;
            nextCol += dCol;
            if (nextCol < 0 || nextCol >= cols || nextRow < 0) return false;
            nextIdx = nextRow * cols + nextCol;
        }
        if (nextIdx < 0 || nextIdx >= _items.Count) return false;
        return FocusIndex(nextIdx);
    }

    private void SyncSelectedKeysToContainer()
    {
        _container.SelectedItemKey = _selectedItemKey;
        _container.SelectedItemKeys.Clear();
        for (int i = 0; i < _selectedKeys.Count; ++i)
            _container.SelectedItemKeys.Add(_selectedKeys[i]);
    }

    private void RefreshPoolSelectionFlags()
    {
        for (int i = 0; i < _pool.Length; ++i)
            _pool[i].IsSelected = _pool[i].IsVisible && IsKeySelected(_pool[i].RuntimeItemKey);
    }

    public void SetScrollOffset(float offsetY)
    {
        float clamped = Math.Clamp(offsetY, 0f, MaxScrollY);
        if (MathF.Abs(clamped - _scrollOffsetY) < 0.01f) return;
        _scrollOffsetY = clamped;
        _container.ScrollOffsetY = clamped;
        SyncVisibleWindow(forceRebind: false, captureRouterFocus: true);
    }

    public bool FocusKey(string itemKey)
    {
        int idx = FindItemIndexByKey(itemKey);
        return idx >= 0 && FocusIndex(idx);
    }

    public bool FocusIndex(int index)
    {
        if (index < 0 || index >= _items.Count) return false;
        _focusedIndex = index;
        _focusedItemKey = _items[index].Key;
        int rowIdx = index / _columns;
        float rowStride = _cellHeight + _rowGap;
        float rowTop = _padTop + rowIdx * rowStride;
        float rowBottom = rowTop + _cellHeight;
        float viewH = _container.CanvasRect.Height;
        float nextScroll = _scrollOffsetY;
        if (rowTop < nextScroll) nextScroll = rowTop;
        else if (rowBottom > nextScroll + viewH) nextScroll = rowBottom - viewH;
        _scrollOffsetY = Math.Clamp(nextScroll, 0f, MaxScrollY);
        _container.ScrollOffsetY = _scrollOffsetY;
        SyncVisibleWindow(forceRebind: false, captureRouterFocus: false);

        UiRuntimeNode? focusedCell = null;
        for (int i = 0; i < _pool.Length; ++i)
        {
            bool match = _pool[i].IsVisible && _pool[i].BoundVirtualIndex == _focusedIndex;
            _pool[i].IsFocused = match;
            if (match) focusedCell = _pool[i];
        }
        if (focusedCell is not null) _instance.SetFocusedNodeDirect(focusedCell);
        _instance.NotifyExternalVisualChange();
        return true;
    }

    public UiRuntimeNode? FindVisibleItem(int logicalIndex)
    {
        for (int i = 0; i < _pool.Length; ++i)
            if (_pool[i].IsVisible && _pool[i].BoundVirtualIndex == logicalIndex)
                return _pool[i];
        return null;
    }

    public UiRuntimeNode? FindVisibleItemByKey(string key)
    {
        for (int i = 0; i < _pool.Length; ++i)
            if (_pool[i].IsVisible && string.Equals(_pool[i].RuntimeItemKey, key, StringComparison.Ordinal))
                return _pool[i];
        return null;
    }

    public void SyncVisibleWindow(bool forceRebind, bool captureRouterFocus)
    {
        UiRect cr = _container.CanvasRect;
        UiRect clip = _container.ClipRect;
        UiViewportTransform transform = _instance.ViewportTransform;
        float rowStride = _cellHeight + _rowGap;

        // Recompute responsive Grid column count & cell width whenever viewport/container width changes (Spec 0258 R2).
        bool colsChanged = false;
        if (_isGrid && cr.Width > 0f)
        {
            (int nextCols, float nextCellW) = UiLayoutEngine.ComputeEffectiveGridColumns(_container, cr.Width);
            if (nextCols != _columns || MathF.Abs(nextCellW - _cellWidth) > 0.5f)
            {
                _columns = nextCols;
                _cellWidth = nextCellW;
                colsChanged = true;
            }
            _container.LayoutInfo = _container.LayoutInfo with { EffectiveGridColumns = _columns };
        }
        EnsurePoolForViewport();

        bool hadPoolFocus = false;
        string? routerFocusId = _instance.FocusedNodeId;
        for (int i = 0; i < _pool.Length; ++i)
        {
            if (routerFocusId is not null && string.Equals(routerFocusId, _pool[i].Id, StringComparison.Ordinal))
            {
                hadPoolFocus = true;
                if (captureRouterFocus && _pool[i].BoundVirtualIndex >= 0 && _pool[i].BoundVirtualIndex < _items.Count)
                {
                    _focusedIndex = _pool[i].BoundVirtualIndex;
                    _focusedItemKey = _pool[i].RuntimeItemKey;
                }
                break;
            }
        }

        if (_items.Count == 0 || cr.Height <= 0f || cr.Width <= 0f)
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
                _pool[i].IsSelected = false;
                _pool[i].BoundVirtualIndex = -1;
                _pool[i].RuntimeItemKey = null;
                _pool[i].CanvasRect = UiRect.Empty;
                _pool[i].ScreenRect = UiRect.Empty;
                _pool[i].ClipRect = UiRect.Empty;
            }
            _instance.NotifyExternalVisualChange();
            return;
        }

        UpdateContentHeight();
        _scrollOffsetY = Math.Clamp(_scrollOffsetY, 0f, MaxScrollY);
        _container.ScrollOffsetY = _scrollOffsetY;

        int totalRows = (_items.Count + _columns - 1) / _columns;
        int firstRow = Math.Clamp((int)MathF.Floor(MathF.Max(0f, _scrollOffsetY - _padTop) / rowStride), 0, Math.Max(0, totalRows - 1));
        int visibleRows = Math.Max(1, (int)MathF.Ceiling(cr.Height / rowStride) + 1);
        int lastRow = Math.Min(totalRows - 1, firstRow + visibleRows);

        _firstVisibleIndex = firstRow * _columns;
        _lastVisibleIndex = Math.Min(_items.Count - 1, (lastRow + 1) * _columns - 1);

        float effectiveCellW = _stretchSingleColumn
            ? MathF.Max(16f, cr.Width - _padLeft - _padRight)
            : _cellWidth;
        bool widthChanged = colsChanged || MathF.Abs(effectiveCellW - _lastLayoutCellWidth) > 0.5f;
        _lastLayoutCellWidth = effectiveCellW;
        if (colsChanged && _focusedIndex >= 0 && _focusedIndex < _items.Count)
        {
            // Keep focused item scrolled into view when responsive column count reflows.
            int focusRow = _focusedIndex / _columns;
            float rowTop = _padTop + focusRow * rowStride;
            float rowBot = rowTop + _cellHeight;
            if (rowTop < _scrollOffsetY) _scrollOffsetY = Math.Clamp(rowTop, 0f, MaxScrollY);
            else if (rowBot > _scrollOffsetY + cr.Height) _scrollOffsetY = Math.Clamp(rowBot - cr.Height, 0f, MaxScrollY);
            _container.ScrollOffsetY = _scrollOffsetY;
            firstRow = Math.Clamp((int)MathF.Floor(MathF.Max(0f, _scrollOffsetY - _padTop) / rowStride), 0, Math.Max(0, totalRows - 1));
            lastRow = Math.Min(totalRows - 1, firstRow + visibleRows);
            _firstVisibleIndex = firstRow * _columns;
            _lastVisibleIndex = Math.Min(_items.Count - 1, (lastRow + 1) * _columns - 1);
        }

        int slot = 0;
        UiRuntimeNode? focusedTarget = null;
        for (int idx = _firstVisibleIndex; idx <= _lastVisibleIndex && slot < _pool.Length; ++idx, ++slot)
        {
            UiRuntimeNode cell = _pool[slot];
            UiCollectionItem item = _items[idx];
            int prevIdx = cell.BoundVirtualIndex;
            string? prevKey = cell.RuntimeItemKey;
            bool rebind = forceRebind || widthChanged || prevIdx != idx || !string.Equals(prevKey, item.Key, StringComparison.Ordinal);

            if (prevIdx != idx || !string.Equals(prevKey, item.Key, StringComparison.Ordinal))
                _instance.CancelNodeInteraction(cell);

            cell.BoundVirtualIndex = idx;
            cell.IsVisible = true;
            cell.IsDisabled = item.Disabled;
            cell.IsInteractable = !item.Disabled;
            cell.IsFocusable = !item.Disabled;
            cell.IsSelected = IsKeySelected(item.Key);

            int r = idx / _columns;
            int c = idx % _columns;
            float x = cr.X + _padLeft + c * (effectiveCellW + _columnGap);
            float y = cr.Y + _padTop + r * rowStride - _scrollOffsetY;
            cell.CanvasRect = new UiRect(x, y, effectiveCellW, _cellHeight);
            cell.ScreenRect = transform.CanvasRectToScreen(cell.CanvasRect);
            cell.ClipRect = clip;
            cell.LayoutInfo = new UiResolvedLayoutInfo(
                _stretchSingleColumn ? UiSizeSource.ParentFill : (_autoColumns ? UiSizeSource.GridAutoColumn : UiSizeSource.Fixed),
                UiSizeSource.Fixed, false, false, false, false, 0f, 0f, 0f, 0f, 0, false, _container.LayoutInfo.ActiveBreakpoints);

            if (rebind)
            {
                string display = string.IsNullOrEmpty(item.Badge) ? item.Label : $"{item.Label} [{item.Badge}]";
                cell.SetVirtualRowContent(display, item.Key);
                UiTextLayout.Layout(
                    cell.GetEffectiveText(), _fonts, _fonts.Resolve("default"), 15f,
                    MathF.Max(8f, effectiveCellW - 14f), UiWrapMode.None,
                    _stretchSingleColumn ? UiTextAlign.Left : UiTextAlign.Center, 1.2f, cell.Id, cell.TextLayout);
            }

            bool isFocusedItem = _focusedIndex == idx && (_focusedItemKey is null || string.Equals(item.Key, _focusedItemKey, StringComparison.Ordinal));
            cell.IsFocused = isFocusedItem;
            if (isFocusedItem) focusedTarget = cell;
        }

        for (; slot < _pool.Length; ++slot)
        {
            UiRuntimeNode unused = _pool[slot];
            _instance.CancelNodeInteraction(unused);
            unused.IsVisible = false;
            unused.IsFocused = false;
            unused.IsSelected = false;
            unused.BoundVirtualIndex = -1;
            unused.RuntimeItemKey = null;
            unused.CanvasRect = UiRect.Empty;
            unused.ScreenRect = UiRect.Empty;
            unused.ClipRect = UiRect.Empty;
        }

        if (hadPoolFocus)
        {
            if (focusedTarget is not null) _instance.SetFocusedNodeDirect(focusedTarget);
            else _instance.SetFocusedNodeDirect(null);
        }

        _instance.NotifyExternalVisualChange();
    }

    private void EnsurePoolForViewport()
    {
        float viewH = MathF.Max(_cellHeight, _container.CanvasRect.Height > 0f ? _container.CanvasRect.Height : 320f);
        float rowStride = _cellHeight + _rowGap;
        int needRows = Math.Max(2, (int)MathF.Ceiling(viewH / rowStride) + 2);
        int needPool = needRows * _columns;
        if (_pool.Length >= needPool) return;

        int oldLen = _pool.Length;
        Array.Resize(ref _pool, needPool);
        for (int i = oldLen; i < needPool; ++i)
        {
            var src = new UiNode { Id = $"{_container.Id}/cell_{i}", Type = _rowWidgetType };
            if (!string.IsNullOrEmpty(_selectAction))
                src.Events["click"] = new UiEventAction(_selectAction);
            src.Props["size"] = UiPropValue.FromVec2(_stretchSingleColumn ? 240 : _cellWidth, _cellHeight);
            src.Props["backgroundColor"] = UiPropValue.FromVec4(0.13, 0.16, 0.22, 0.94);
            src.Props["hoverColor"] = UiPropValue.FromVec4(0.22, 0.32, 0.48, 0.96);
            src.Props["pressedColor"] = UiPropValue.FromVec4(0.16, 0.24, 0.38, 1.0);
            src.Props["borderColor"] = UiPropValue.FromVec4(0.24, 0.28, 0.38, 0.9);
            src.Props["borderWidth"] = UiPropValue.FromDouble(1.0);
            src.Props["textColor"] = UiPropValue.FromVec4(0.95, 0.97, 1.0, 1.0);
            src.Props["fontSize"] = UiPropValue.FromDouble(15);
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
    }

    private void UpdateContentHeight()
    {
        int rows = (_items.Count + _columns - 1) / _columns;
        float contentH = rows == 0 ? (_padTop + _padBottom) : (_padTop + _padBottom + rows * _cellHeight + Math.Max(0, rows - 1) * _rowGap);
        _container.ContentHeight = contentH;
    }

    private int FindItemIndexByKey(string key)
    {
        for (int i = 0; i < _items.Count; ++i)
            if (string.Equals(_items[i].Key, key, StringComparison.Ordinal))
                return i;
        return -1;
    }

    private void ClearPoolFocus()
    {
        for (int i = 0; i < _pool.Length; ++i)
        {
            _pool[i].IsFocused = false;
            _instance.ClearFocusIfNode(_pool[i]);
        }
    }
}
