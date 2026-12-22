using System;
using System.Collections.Generic;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Components;
using Atlantis.Ui.Core.Controllers;
using Atlantis.Ui.Core.Runtime;
using Atlantis.Ui.Core.Text;

namespace Atlantis.Ui.Core.Layout;

// O(visible) virtualized List/Grid controller with pooled component templates and 0 B scroll rebinding (Spec 0255 R2, Spec 0272 R4/R6).
public sealed class UiVirtualGrid
{
    private readonly struct SlotVisualStyle
    {
        public readonly float? Opacity;
        public readonly UiPropValue? BorderColor;
        public readonly float? BorderWidth;

        public SlotVisualStyle(float? opacity, UiPropValue? borderColor, float? borderWidth)
        {
            Opacity = opacity;
            BorderColor = borderColor;
            BorderWidth = borderWidth;
        }
    }

    private struct PoolCell
    {
        public UiRuntimeNode Root;
        public UiRuntimeNode Interactive;
        public UiRuntimeNode? TitlePart;
        public UiRuntimeNode? BadgePart;
        public UiRuntimeNode? OverlayHost;
    }

    private static readonly UiPropValue DefaultBorderNormal = UiPropValue.FromVec4(0.24, 0.28, 0.36, 0.85);
    private static readonly UiPropValue DefaultBorderSelected = UiPropValue.FromVec4(0.24, 0.72, 0.98, 1.0);
    private static readonly UiPropValue DefaultBorderDisabled = UiPropValue.FromVec4(0.28, 0.28, 0.30, 0.60);
    private static readonly UiPropValue DefaultBorderEquipped = UiPropValue.FromVec4(0.95, 0.78, 0.24, 1.0);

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
    private readonly string _itemTemplate;
    private readonly UiComponentDefinition? _templateDef;
    private readonly string _rowWidgetType;
    private readonly string? _selectAction;
    private readonly UiSelectionMode _selectionMode;
    private readonly List<string> _selectedKeys = new(8);
    private readonly SlotVisualStyle _styleNormal;
    private readonly SlotVisualStyle _styleSelected;
    private readonly SlotVisualStyle _styleDisabled;
    private readonly SlotVisualStyle _styleEquipped;
    private float _lastLayoutCellWidth = -1f;
    private PoolCell[] _pool = Array.Empty<PoolCell>();
    private IReadOnlyList<UiCollectionItem> _items = Array.Empty<UiCollectionItem>();
    private string[] _cachedDisplayLabels = Array.Empty<string>();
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

        _itemTemplate = UiLayoutEngine.GetString(container, "itemTemplate", string.Empty).Trim();
        if (_itemTemplate.Contains('@'))
        {
            if (_instance.Catalog is not null && _instance.Catalog.Components.TryGet(_itemTemplate, out UiComponentDefinition? compDef) && compDef is not null)
            {
                _templateDef = compDef;
                _rowWidgetType = compDef.Root.Type ?? "Panel";
            }
            else
            {
                _instance.AddResolveDiagnostic(UiDiagnostic.Error(
                    UiErrorCode.MissingComponent,
                    $"{container.Source.Type} '{container.Id}' references unknown component itemTemplate '{_itemTemplate}'.",
                    nodeId: container.Id, property: "itemTemplate"));
                _rowWidgetType = "Button";
            }
        }
        else
        {
            _rowWidgetType = string.IsNullOrWhiteSpace(_itemTemplate) ? "Button" : _itemTemplate;
        }

        ExtractTemplateSlotStyles(_templateDef, out _styleNormal, out _styleSelected, out _styleDisabled, out _styleEquipped);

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
    public bool HasBoundItems => _container.HasBoundItems;
    public string ItemTemplateSpecifier => _itemTemplate;
    public bool UsesComponentTemplate => _templateDef is not null;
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
        if (_templateDef is null)
            RebuildCachedDisplayLabels();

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
        {
            ref PoolCell cell = ref _pool[i];
            bool selected = cell.Root.IsVisible && IsKeySelected(cell.Root.RuntimeItemKey);
            cell.Root.IsSelected = selected;
            cell.Interactive.IsSelected = selected;
            if (_templateDef is not null && cell.Root.IsVisible && cell.Root.BoundVirtualIndex >= 0 && cell.Root.BoundVirtualIndex < _items.Count)
                ApplyTemplateStateStyle(in cell, _items[cell.Root.BoundVirtualIndex], selected);
        }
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
        if (index < 0 || index >= _items.Count || _items[index].Disabled) return false;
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

        UiRuntimeNode? focusedTarget = null;
        for (int i = 0; i < _pool.Length; ++i)
        {
            ref PoolCell cell = ref _pool[i];
            bool match = cell.Root.IsVisible && cell.Root.BoundVirtualIndex == _focusedIndex;
            cell.Root.IsFocused = match;
            cell.Interactive.IsFocused = match;
            if (match) focusedTarget = cell.Interactive;
        }
        if (focusedTarget is not null) _instance.SetFocusedNodeDirect(focusedTarget);
        _instance.NotifyExternalVisualChange();
        return true;
    }

    public UiRuntimeNode? FindVisibleItem(int logicalIndex)
    {
        for (int i = 0; i < _pool.Length; ++i)
            if (_pool[i].Root.IsVisible && _pool[i].Root.BoundVirtualIndex == logicalIndex)
                return _pool[i].Root;
        return null;
    }

    public UiRuntimeNode? FindVisibleItemByKey(string key)
    {
        for (int i = 0; i < _pool.Length; ++i)
            if (_pool[i].Root.IsVisible && string.Equals(_pool[i].Root.RuntimeItemKey, key, StringComparison.Ordinal))
                return _pool[i].Root;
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
        if (routerFocusId is not null)
        {
            for (int i = 0; i < _pool.Length; ++i)
            {
                ref PoolCell pc = ref _pool[i];
                if (string.Equals(routerFocusId, pc.Interactive.Id, StringComparison.Ordinal) ||
                    string.Equals(routerFocusId, pc.Root.Id, StringComparison.Ordinal))
                {
                    hadPoolFocus = true;
                    if (captureRouterFocus && pc.Root.BoundVirtualIndex >= 0 && pc.Root.BoundVirtualIndex < _items.Count)
                    {
                        _focusedIndex = pc.Root.BoundVirtualIndex;
                        _focusedItemKey = pc.Root.RuntimeItemKey;
                    }
                    break;
                }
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
                CancelSubtreeInteraction(_pool[i].Root);
                if (hadPoolFocus)
                {
                    _instance.ClearFocusIfNode(_pool[i].Root);
                    if (!ReferenceEquals(_pool[i].Interactive, _pool[i].Root))
                        _instance.ClearFocusIfNode(_pool[i].Interactive);
                }
                HideCellSubtree(_pool[i].Root);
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
            ref PoolCell cell = ref _pool[slot];
            UiCollectionItem item = _items[idx];
            int prevIdx = cell.Root.BoundVirtualIndex;
            string? prevKey = cell.Root.RuntimeItemKey;
            bool keyOrIndexChanged = prevIdx != idx || !string.Equals(prevKey, item.Key, StringComparison.Ordinal);
            bool rebind = forceRebind || widthChanged || keyOrIndexChanged;

            if (keyOrIndexChanged)
                CancelSubtreeInteraction(cell.Root);

            bool selected = IsKeySelected(item.Key);
            int r = idx / _columns;
            int c = idx % _columns;
            float x = cr.X + _padLeft + c * (effectiveCellW + _columnGap);
            float y = cr.Y + _padTop + r * rowStride - _scrollOffsetY;
            var cellRect = new UiRect(x, y, effectiveCellW, _cellHeight);

            cell.Root.BoundVirtualIndex = idx;
            cell.Root.RuntimeItemKey = item.Key;
            cell.Root.IsVisible = true;
            cell.Root.IsDisabled = item.Disabled;
            cell.Root.IsSelected = selected;
            cell.Root.LayoutInfo = new UiResolvedLayoutInfo(
                _stretchSingleColumn ? UiSizeSource.ParentFill : (_autoColumns ? UiSizeSource.GridAutoColumn : UiSizeSource.Fixed),
                UiSizeSource.Fixed, false, false, false, false, 0f, 0f, 0f, 0f, 0, false, _container.LayoutInfo.ActiveBreakpoints);

            cell.Interactive.BoundVirtualIndex = idx;
            cell.Interactive.RuntimeItemKey = item.Key;
            cell.Interactive.VirtualItemLabelSnapshot = item.Label;
            cell.Interactive.IsVisible = true;
            cell.Interactive.IsDisabled = item.Disabled;
            cell.Interactive.IsInteractable = !item.Disabled;
            cell.Interactive.IsFocusable = !item.Disabled;
            cell.Interactive.IsSelected = selected;

            if (_templateDef is not null)
            {
                if (!ReferenceEquals(cell.Root, cell.Interactive))
                {
                    cell.Root.IsInteractable = false;
                    cell.Root.IsFocusable = false;
                }
                if (rebind)
                {
                    if (cell.TitlePart is not null)
                        cell.TitlePart.RuntimeTextOverride = item.Label;
                    if (cell.BadgePart is not null)
                    {
                        bool hasBadge = !string.IsNullOrEmpty(item.Badge);
                        cell.BadgePart.RuntimeVisibleOverride = hasBadge;
                        cell.BadgePart.RuntimeTextOverride = hasBadge ? item.Badge : string.Empty;
                    }
                }
                ApplyTemplateStateStyle(in cell, item, selected);
                UiLayoutEngine.LayoutVirtualCellSubtree(cell.Root, cellRect, clip, transform, _fonts, remeasureText: rebind);
            }
            else
            {
                cell.Root.CanvasRect = cellRect;
                cell.Root.ScreenRect = transform.CanvasRectToScreen(cellRect);
                cell.Root.ClipRect = clip;
                if (rebind)
                {
                    string display = idx < _cachedDisplayLabels.Length ? _cachedDisplayLabels[idx] : item.Label;
                    cell.Root.SetVirtualRowContent(display, item.Key);
                    UiTextLayout.Layout(
                        display, _fonts, _fonts.Resolve("default"), 15f,
                        MathF.Max(8f, effectiveCellW - 14f), UiWrapMode.None,
                        _stretchSingleColumn ? UiTextAlign.Left : UiTextAlign.Center, 1.2f, cell.Root.Id, cell.Root.TextLayout);
                }
            }

            bool isFocusedItem = _focusedIndex == idx && (_focusedItemKey is null || string.Equals(item.Key, _focusedItemKey, StringComparison.Ordinal));
            cell.Root.IsFocused = isFocusedItem;
            cell.Interactive.IsFocused = isFocusedItem;
            if (isFocusedItem) focusedTarget = cell.Interactive;
        }

        for (; slot < _pool.Length; ++slot)
        {
            CancelSubtreeInteraction(_pool[slot].Root);
            HideCellSubtree(_pool[slot].Root);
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
            PoolCell cell = _templateDef is not null ? CreateTemplatedCell(i) : CreateBareCell(i);
            _pool[i] = cell;
            _container.Children.Add(cell.Root);
        }
    }

    private PoolCell CreateTemplatedCell(int index)
    {
        string cellId = $"{_container.Id}/cell_{index}";
        var diags = new List<UiDiagnostic>();
        UiNode? expanded = UiComponentResolver.ExpandVirtualTemplate(
            _itemTemplate, cellId, _instance.Catalog?.Components, _instance.Catalog?.Themes, _instance.Document.Theme?.Specifier, diags);
        for (int d = 0; d < diags.Count; ++d)
            _instance.AddResolveDiagnostic(diags[d]);
        if (expanded is null)
            return CreateBareCell(index);

        UiRuntimeNode root = BuildRuntimeSubtree(expanded, _container);
        UiRuntimeNode? frame = FindDirectOrDescendant(root, $"{cellId}/frame") ?? FindFirstInteractive(root);
        UiRuntimeNode interactive = frame ?? root;
        UiRuntimeNode? title = FindDirectOrDescendant(root, $"{cellId}/title") ?? FindDirectOrDescendant(root, $"{cellId}/label") ?? FindFirstOfType(root, "Text");
        UiRuntimeNode? badge = FindDirectOrDescendant(root, $"{cellId}/badge");
        UiRuntimeNode? overlay = FindDirectOrDescendant(root, $"{cellId}/overlayHost");
        HideCellSubtree(root);
        return new PoolCell
        {
            Root = root,
            Interactive = interactive,
            TitlePart = title,
            BadgePart = badge,
            OverlayHost = overlay,
        };
    }

    private PoolCell CreateBareCell(int index)
    {
        var src = new UiNode { Id = $"{_container.Id}/cell_{index}", Type = _rowWidgetType };
        if (!string.IsNullOrEmpty(_selectAction))
            src.Events["click"] = new UiEventAction(_selectAction);
        src.Props["size"] = UiPropValue.FromVec2(_stretchSingleColumn ? 240 : _cellWidth, _cellHeight);
        src.Props["backgroundColor"] = UiPropValue.FromVec4(0.13, 0.16, 0.22, 0.94);
        src.Props["hoverColor"] = UiPropValue.FromVec4(0.22, 0.32, 0.48, 0.96);
        src.Props["pressedColor"] = UiPropValue.FromVec4(0.16, 0.24, 0.38, 1.0);
        src.Props["borderColor"] = DefaultBorderNormal;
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
        return new PoolCell { Root = rn, Interactive = rn };
    }

    private static UiRuntimeNode BuildRuntimeSubtree(UiNode src, UiRuntimeNode? parent)
    {
        var rn = new UiRuntimeNode(src, parent)
        {
            IsVisible = false,
            BoundVirtualIndex = -1,
        };
        for (int i = 0; i < src.Children.Count; ++i)
            rn.Children.Add(BuildRuntimeSubtree(src.Children[i], rn));
        return rn;
    }

    private void ApplyTemplateStateStyle(in PoolCell cell, UiCollectionItem item, bool selected)
    {
        SlotVisualStyle style = item.Disabled
            ? _styleDisabled
            : (selected
                ? _styleSelected
                : (string.Equals(item.Badge, "EQP", StringComparison.Ordinal) ? _styleEquipped : _styleNormal));
        cell.Interactive.RuntimeOpacityOverride = style.Opacity;
        cell.Interactive.RuntimeBorderColorOverride = style.BorderColor;
        cell.Interactive.RuntimeBorderWidthOverride = style.BorderWidth;
    }

    private static void ExtractTemplateSlotStyles(
        UiComponentDefinition? def,
        out SlotVisualStyle normal,
        out SlotVisualStyle selected,
        out SlotVisualStyle disabled,
        out SlotVisualStyle equipped)
    {
        normal = new SlotVisualStyle(1.0f, DefaultBorderNormal, 1.0f);
        selected = new SlotVisualStyle(1.0f, DefaultBorderSelected, 3.0f);
        disabled = new SlotVisualStyle(0.35f, DefaultBorderDisabled, 1.0f);
        equipped = new SlotVisualStyle(1.0f, DefaultBorderEquipped, 2.5f);
        if (def is null) return;

        UiControllerDefinition? ctrl = null;
        for (int i = 0; i < def.Controllers.Count; ++i)
        {
            if (string.Equals(def.Controllers[i].Name, "slotState", StringComparison.Ordinal))
            {
                ctrl = def.Controllers[i];
                break;
            }
        }
        if (ctrl is null) return;

        normal = ReadGearStyle(ctrl, "empty", normal, overrideOpacity: 1.0f);
        selected = ReadGearStyle(ctrl, "selected", selected);
        disabled = ReadGearStyle(ctrl, "disabled", disabled);
        equipped = ReadGearStyle(ctrl, "equipped", equipped);
    }

    private static SlotVisualStyle ReadGearStyle(UiControllerDefinition ctrl, string page, SlotVisualStyle fallback, float? overrideOpacity = null)
    {
        float? opacity = overrideOpacity ?? fallback.Opacity;
        UiPropValue? borderColor = fallback.BorderColor;
        float? borderWidth = fallback.BorderWidth;
        for (int i = 0; i < ctrl.Gears.Count; ++i)
        {
            UiControllerGear g = ctrl.Gears[i];
            if (!g.PageValues.TryGetValue(page, out UiPropValue? val)) continue;
            if (g.Property == "opacity" && !overrideOpacity.HasValue && val.Kind is UiPropKind.Double or UiPropKind.Int)
                opacity = Math.Clamp((float)val.AsDouble(), 0f, 1f);
            else if (g.Property == "borderColor" && val.Kind == UiPropKind.Vec4)
                borderColor = val.DeepClone();
            else if (g.Property == "borderWidth" && val.Kind is UiPropKind.Double or UiPropKind.Int)
                borderWidth = MathF.Max(0f, (float)val.AsDouble());
        }
        return new SlotVisualStyle(opacity, borderColor, borderWidth);
    }

    private void RebuildCachedDisplayLabels()
    {
        if (_cachedDisplayLabels.Length < _items.Count)
            _cachedDisplayLabels = new string[Math.Max(_items.Count, _cachedDisplayLabels.Length * 2)];
        for (int i = 0; i < _items.Count; ++i)
        {
            UiCollectionItem it = _items[i];
            _cachedDisplayLabels[i] = string.IsNullOrEmpty(it.Badge) ? it.Label : $"{it.Label} [{it.Badge}]";
        }
    }

    private void CancelSubtreeInteraction(UiRuntimeNode node)
    {
        _instance.CancelNodeInteraction(node);
        for (int i = 0; i < node.Children.Count; ++i)
            CancelSubtreeInteraction(node.Children[i]);
    }

    private static void HideCellSubtree(UiRuntimeNode node)
    {
        node.IsVisible = false;
        node.IsFocused = false;
        node.IsSelected = false;
        node.BoundVirtualIndex = -1;
        node.RuntimeItemKey = null;
        node.VirtualItemLabelSnapshot = null;
        node.CanvasRect = UiRect.Empty;
        node.ScreenRect = UiRect.Empty;
        node.ClipRect = UiRect.Empty;
        for (int i = 0; i < node.Children.Count; ++i)
            HideCellSubtree(node.Children[i]);
    }

    private static UiRuntimeNode? FindDirectOrDescendant(UiRuntimeNode node, string id)
    {
        if (string.Equals(node.Id, id, StringComparison.Ordinal)) return node;
        for (int i = 0; i < node.Children.Count; ++i)
        {
            UiRuntimeNode? found = FindDirectOrDescendant(node.Children[i], id);
            if (found is not null) return found;
        }
        return null;
    }

    private static UiRuntimeNode? FindFirstInteractive(UiRuntimeNode node)
    {
        if (node.Source.Type is "Button" or "Toggle") return node;
        for (int i = 0; i < node.Children.Count; ++i)
        {
            UiRuntimeNode? found = FindFirstInteractive(node.Children[i]);
            if (found is not null) return found;
        }
        return null;
    }

    private static UiRuntimeNode? FindFirstOfType(UiRuntimeNode node, string type)
    {
        if (string.Equals(node.Source.Type, type, StringComparison.Ordinal)) return node;
        for (int i = 0; i < node.Children.Count; ++i)
        {
            UiRuntimeNode? found = FindFirstOfType(node.Children[i], type);
            if (found is not null) return found;
        }
        return null;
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
            _pool[i].Root.IsFocused = false;
            _pool[i].Interactive.IsFocused = false;
            _instance.ClearFocusIfNode(_pool[i].Root);
            if (!ReferenceEquals(_pool[i].Interactive, _pool[i].Root))
                _instance.ClearFocusIfNode(_pool[i].Interactive);
        }
    }
}
