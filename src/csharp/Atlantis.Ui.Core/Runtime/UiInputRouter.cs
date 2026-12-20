using System;
using System.Collections.Generic;
using System.Globalization;
using Atlantis.Ui.Core.Layout;

namespace Atlantis.Ui.Core.Runtime;

public enum UiTouchPhase : byte
{
    Began = 0,
    Moved = 1,
    Stationary = 2,
    Ended = 3,
    Cancelled = 4,
}

public readonly record struct UiTouchSample(int Id, UiTouchPhase Phase, float X, float Y);

public readonly record struct UiNavKeys(
    bool UpPressed = false,
    bool DownPressed = false,
    bool LeftPressed = false,
    bool RightPressed = false,
    bool TabPressed = false,
    bool SubmitPressed = false,
    bool CancelPressed = false,
    bool ShiftPressed = false);

public readonly record struct UiInputSnapshot(
    float PointerX,
    float PointerY,
    bool LeftDown,
    bool WindowFocused,
    UiNavKeys Nav = default,
    ReadOnlyMemory<UiTouchSample> Touches = default,
    float WheelDeltaY = 0f,
    string? TextInput = null,
    bool BackspacePressed = false,
    string? ImePreedit = null,
    string? ImeCommit = null);

public readonly record struct UiInputResult(
    bool ConsumedPointer,
    bool ConsumedKeyboard,
    string? HitNodeId,
    string? FocusedNodeId);

public sealed class UiInputRouter
{
    private const int MaxTouchSlots = 10;

    private struct TouchScrollSlot
    {
        public int TouchId;
        public UiRuntimeNode? ScrollView;
        public float LastScreenY;
        public bool Dragged;
    }

    private struct OverlayScopeEntry
    {
        public string NodeId;
        public string? PreviousFocusId;
        public string? PreviousVirtualContainerId;
        public string? PreviousItemKey;
        public bool ExplicitPushModal;
    }

    private readonly List<UiRuntimeNode> _paintOrder = new(64);
    private readonly List<UiRuntimeNode> _focusOrder = new(32);
    private readonly List<UiRuntimeNode> _overlayScan = new(16);
    private readonly List<UiRuntimeNode> _zScratch = new(32);
    private readonly List<UiRuntimeNode> _readonlyHitOrder = new(64);
    private readonly List<OverlayScopeEntry> _overlayStack = new(8);
    private readonly List<string> _activeOverlayIdsView = new(8);
    private readonly (int TouchId, UiRuntimeNode? Node, string? ItemKey, int VirtualIndex)[] _touchCaptures = new (int, UiRuntimeNode?, string?, int)[MaxTouchSlots];
    private readonly TouchScrollSlot[] _touchScrolls = new TouchScrollSlot[MaxTouchSlots];
    private readonly HashSet<string> _emittedActionsThisFrame = new(StringComparer.Ordinal);

    private UiRuntimeNode? _hovered;
    private UiRuntimeNode? _pressed;
    private string? _pressedItemKey;
    private int _pressedVirtualIndex = -1;
    private UiRuntimeNode? _focused;
    private UiRuntimeNode? _openDropdown;
    private ulong _nextOpenSequence = 1;
    private bool _prevLeftDown;

    public string? FocusedNodeId => _focused?.Id;
    public string? HoveredNodeId => _hovered?.Id;
    public string? PressedNodeId => _pressed?.Id;
    public int ActiveOverlayCount => _overlayStack.Count;
    public IReadOnlyList<string> ActiveOverlayStack => _activeOverlayIdsView;
    public string? ActiveFocusScopeRootId => _overlayStack.Count > 0 ? _overlayStack[^1].NodeId : null;

    internal ulong NextOpenSequence() => ++_nextOpenSequence;

    public int ActiveTouchCaptureCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _touchCaptures.Length; ++i)
                if (_touchCaptures[i].Node is not null) count++;
            return count;
        }
    }

    public void PushModal(string modalRootNodeId)
    {
        CaptureCurrentFocusSnapshot(out string? prevFocusId, out string? prevVirtId, out string? prevItemKey);
        PurgeCapturesForOverlayTransition();
        int existing = FindOverlayStackIndex(modalRootNodeId);
        if (existing >= 0)
        {
            OverlayScopeEntry entry = _overlayStack[existing];
            entry.ExplicitPushModal = true;
            _overlayStack.RemoveAt(existing);
            _overlayStack.Add(entry);
        }
        else
        {
            _overlayStack.Add(new OverlayScopeEntry
            {
                NodeId = modalRootNodeId,
                PreviousFocusId = prevFocusId,
                PreviousVirtualContainerId = prevVirtId,
                PreviousItemKey = prevItemKey,
                ExplicitPushModal = true,
            });
        }
        SyncOverlayIdsView();
        ClearFocus();
    }

    public void PopModal(UiRuntimeNode root, Func<string, string, bool>? focusVirtualKey = null)
    {
        if (_overlayStack.Count == 0) return;
        OverlayScopeEntry popped = _overlayStack[^1];
        _overlayStack.RemoveAt(_overlayStack.Count - 1);
        SyncOverlayIdsView();
        PurgeCapturesForOverlayTransition();
        ClearFocus();
        RestoreFocus(root, popped.PreviousFocusId, popped.PreviousVirtualContainerId, popped.PreviousItemKey, focusVirtualKey);
    }

    // Brings or pushes an explicitly opened overlay onto the scope stack and optionally overrides its focus return target (Spec 0260 R4).
    public void NotifyOverlayOpened(UiRuntimeNode root, UiRuntimeNode overlay, string? explicitReturnFocusId, UiActionQueue? actions, ulong frameIndex, ref bool visualChanged)
    {
        if (!overlay.IsOverlayWidget || string.Equals(overlay.Source.Type, "Tooltip", StringComparison.Ordinal)) return;
        overlay.OpenSequence = ++_nextOpenSequence;
        if (!IsScopedOverlay(overlay))
        {
            if (actions is not null) EmitDirectEvent(overlay, "open", actions, frameIndex);
            visualChanged = true;
            return;
        }

        int existing = FindOverlayStackIndex(overlay.Id);
        if (existing >= 0)
        {
            OverlayScopeEntry entry = _overlayStack[existing];
            if (explicitReturnFocusId is not null)
            {
                entry.PreviousFocusId = explicitReturnFocusId;
                entry.PreviousVirtualContainerId = null;
                entry.PreviousItemKey = null;
            }
            _overlayStack.RemoveAt(existing);
            _overlayStack.Add(entry);
            SyncOverlayIdsView();
            PurgeCapturesForOverlayTransition();
            EnsureFocusInTrappingScope(root, overlay);
            visualChanged = true;
            return;
        }

        CaptureCurrentFocusSnapshot(out string? prevFocusId, out string? prevVirtId, out string? prevItemKey);
        if (explicitReturnFocusId is not null)
        {
            prevFocusId = explicitReturnFocusId;
            prevVirtId = null;
            prevItemKey = null;
        }
        PurgeCapturesForOverlayTransition();
        _overlayStack.Add(new OverlayScopeEntry
        {
            NodeId = overlay.Id,
            PreviousFocusId = prevFocusId,
            PreviousVirtualContainerId = prevVirtId,
            PreviousItemKey = prevItemKey,
            ExplicitPushModal = false,
        });
        SyncOverlayIdsView();
        if (actions is not null) EmitDirectEvent(overlay, "open", actions, frameIndex);
        EnsureFocusInTrappingScope(root, overlay);
        visualChanged = true;
    }

    // Closes one overlay subtree, evicts any nested child overlays, purges captures, emits events, and restores focus (Spec 0260 R4).
    public bool CloseOverlayNode(
        UiRuntimeNode root,
        UiRuntimeNode overlay,
        bool cancelled,
        UiActionQueue? actions,
        ulong frameIndex,
        Func<string, string, bool>? focusVirtualKey,
        ref bool visualChanged)
    {
        if (!overlay.IsOverlayWidget) return false;
        bool wasVisible = overlay.IsVisible || overlay.GetEffectiveOpen() || FindOverlayStackIndex(overlay.Id) >= 0;
        overlay.RuntimeOpenOverride = false;
        overlay.IsOpen = false;
        MarkSubtreeClosed(overlay);

        if (!wasVisible) return false;

        if (actions is not null && !string.Equals(overlay.Source.Type, "Tooltip", StringComparison.Ordinal))
        {
            if (cancelled) EmitDirectEvent(overlay, "cancel", actions, frameIndex);
            EmitDirectEvent(overlay, "close", actions, frameIndex);
        }

        if (string.Equals(overlay.Source.Type, "Tooltip", StringComparison.Ordinal))
        {
            visualChanged = true;
            return true;
        }

        bool removedAnyScoped = false;
        string? restoreFocusId = null;
        string? restoreVirtId = null;
        string? restoreKey = null;

        for (int i = _overlayStack.Count - 1; i >= 0; --i)
        {
            OverlayScopeEntry entry = _overlayStack[i];
            UiRuntimeNode? n = FindNode(root, entry.NodeId);
            if (string.Equals(entry.NodeId, overlay.Id, StringComparison.Ordinal) ||
                (n is not null && IsDescendantOrSelf(overlay, n)))
            {
                restoreFocusId = entry.PreviousFocusId;
                restoreVirtId = entry.PreviousVirtualContainerId;
                restoreKey = entry.PreviousItemKey;
                _overlayStack.RemoveAt(i);
                removedAnyScoped = true;
            }
        }

        if (removedAnyScoped)
        {
            SyncOverlayIdsView();
            PurgeCapturesForOverlayTransition();
            ClearFocus();
            RestoreFocus(root, restoreFocusId, restoreVirtId, restoreKey, focusVirtualKey);
        }
        else
        {
            PurgeSubtreeCaptures(overlay);
            if (_focused is not null && IsDescendantOrSelf(overlay, _focused))
            {
                ClearFocus();
                EnsureValidFocus(root);
            }
        }

        visualChanged = true;
        return true;
    }

    // Reconciles declarative open/visible transitions (bindings, controllers, parent hides) with the unified overlay stack (Spec 0260 R4).
    public void SyncOverlayScopes(
        UiRuntimeNode root,
        UiActionQueue? actions,
        ulong frameIndex,
        Func<string, string, bool>? focusVirtualKey,
        ref bool visualChanged)
    {
        _overlayScan.Clear();
        CollectVisibleNonTooltipOverlays(root, _overlayScan);
        SortNodesByOverlayOrder(_overlayScan);

        // 1. Evict stack entries whose nodes closed or disappeared, preserving the outermost saved return target.
        bool evictedAny = false;
        string? restoreFocusId = null;
        string? restoreVirtId = null;
        string? restoreKey = null;
        for (int i = _overlayStack.Count - 1; i >= 0; --i)
        {
            OverlayScopeEntry entry = _overlayStack[i];
            UiRuntimeNode? node = FindNode(root, entry.NodeId);
            bool alive = node is not null && (entry.ExplicitPushModal || (node.IsVisible && node.IsOpen));
            if (!alive)
            {
                restoreFocusId = entry.PreviousFocusId;
                restoreVirtId = entry.PreviousVirtualContainerId;
                restoreKey = entry.PreviousItemKey;
                _overlayStack.RemoveAt(i);
                evictedAny = true;
            }
        }

        if (evictedAny)
        {
            SyncOverlayIdsView();
            PurgeCapturesForOverlayTransition();
            ClearFocus();
            RestoreFocus(root, restoreFocusId, restoreVirtId, restoreKey, focusVirtualKey);
            visualChanged = true;
        }

        // 2. Push any newly visible scoped overlays in deterministic layer order.
        for (int i = 0; i < _overlayScan.Count; ++i)
        {
            UiRuntimeNode ov = _overlayScan[i];
            if (ov.OpenSequence == 0) ov.OpenSequence = ++_nextOpenSequence;
            if (!IsScopedOverlay(ov)) continue;
            if (FindOverlayStackIndex(ov.Id) >= 0) continue;

            CaptureCurrentFocusSnapshot(out string? prevFocusId, out string? prevVirtId, out string? prevItemKey);
            PurgeCapturesForOverlayTransition();
            _overlayStack.Add(new OverlayScopeEntry
            {
                NodeId = ov.Id,
                PreviousFocusId = prevFocusId,
                PreviousVirtualContainerId = prevVirtId,
                PreviousItemKey = prevItemKey,
                ExplicitPushModal = false,
            });
            SyncOverlayIdsView();
            if (actions is not null) EmitDirectEvent(ov, "open", actions, frameIndex);
            EnsureFocusInTrappingScope(root, ov);
            visualChanged = true;
        }

        // 3. Purge any stale pointer/touch capture whose target node became invisible or disabled.
        if (_hovered is not null && (!_hovered.IsVisible || _hovered.IsDisabled)) { _hovered.IsHovered = false; _hovered = null; visualChanged = true; }
        if (_pressed is not null && (!_pressed.IsVisible || _pressed.IsDisabled)) { _pressed.IsPressed = false; _pressed = null; _pressedItemKey = null; _pressedVirtualIndex = -1; visualChanged = true; }
        for (int i = 0; i < _touchCaptures.Length; ++i)
        {
            UiRuntimeNode? tn = _touchCaptures[i].Node;
            if (tn is not null && (!tn.IsVisible || tn.IsDisabled))
            {
                tn.IsPressed = false;
                _touchCaptures[i] = default;
                _touchScrolls[i] = default;
                visualChanged = true;
            }
        }
    }

    public void CancelAllCaptures()
    {
        PurgeCapturesForOverlayTransition();
        _prevLeftDown = false;
    }

    private void PurgeCapturesForOverlayTransition()
    {
        if (_hovered is not null) { _hovered.IsHovered = false; _hovered = null; }
        if (_pressed is not null) { _pressed.IsPressed = false; _pressed = null; }
        if (_openDropdown is not null) { _openDropdown.IsDropdownOpen = false; _openDropdown = null; }
        _pressedItemKey = null;
        _pressedVirtualIndex = -1;
        for (int i = 0; i < _touchCaptures.Length; ++i)
        {
            if (_touchCaptures[i].Node is not null) _touchCaptures[i].Node!.IsPressed = false;
            _touchCaptures[i] = default;
            _touchScrolls[i] = default;
        }
    }

    private void PurgeSubtreeCaptures(UiRuntimeNode subtreeRoot)
    {
        if (_hovered is not null && IsDescendantOrSelf(subtreeRoot, _hovered)) { _hovered.IsHovered = false; _hovered = null; }
        if (_pressed is not null && IsDescendantOrSelf(subtreeRoot, _pressed)) { _pressed.IsPressed = false; _pressed = null; _pressedItemKey = null; _pressedVirtualIndex = -1; }
        if (_openDropdown is not null && IsDescendantOrSelf(subtreeRoot, _openDropdown)) { _openDropdown.IsDropdownOpen = false; _openDropdown = null; }
        for (int i = 0; i < _touchCaptures.Length; ++i)
        {
            UiRuntimeNode? tn = _touchCaptures[i].Node;
            if (tn is not null && IsDescendantOrSelf(subtreeRoot, tn))
            {
                tn.IsPressed = false;
                _touchCaptures[i] = default;
                _touchScrolls[i] = default;
            }
        }
    }

    // Cancels stale hover, press, and touch capture on a recycled virtual row before rebinding (Spec 0252 R5).
    public void CancelNodeInteraction(UiRuntimeNode node)
    {
        node.IsHovered = false;
        node.IsPressed = false;
        if (ReferenceEquals(_hovered, node)) _hovered = null;
        if (ReferenceEquals(_pressed, node)) { _pressed = null; _pressedItemKey = null; _pressedVirtualIndex = -1; }
        for (int i = 0; i < _touchCaptures.Length; ++i)
            if (ReferenceEquals(_touchCaptures[i].Node, node)) _touchCaptures[i] = default;
    }

    public void SetFocusedNodeDirect(UiRuntimeNode? node)
    {
        if (node is null) ClearFocus();
        else SetFocus(node);
    }

    public void ClearFocusIfMatches(UiRuntimeNode node)
    {
        if (ReferenceEquals(_focused, node)) ClearFocus();
    }

    // Immediately clears hover, press, touch capture, and migrates focus when a node becomes disabled (Spec 0249 R8).
    public void HandleNodeDisabled(UiRuntimeNode node, UiRuntimeNode root)
    {
        node.IsHovered = false;
        node.IsPressed = false;
        if (ReferenceEquals(_hovered, node)) _hovered = null;
        if (ReferenceEquals(_pressed, node)) { _pressed = null; _pressedItemKey = null; _pressedVirtualIndex = -1; }
        if (ReferenceEquals(_openDropdown, node)) { _openDropdown.IsDropdownOpen = false; _openDropdown = null; }
        for (int i = 0; i < _touchCaptures.Length; ++i)
            if (ReferenceEquals(_touchCaptures[i].Node, node)) _touchCaptures[i] = default;
        if (ReferenceEquals(_focused, node))
        {
            ClearFocus();
            EnsureValidFocus(root);
        }
    }

    // Moves focus to the next visible focusable node (preferring matching ItemKey) when focused node hides/disables.
    public bool EnsureValidFocus(UiRuntimeNode root)
    {
        UiRuntimeNode scope = ResolveActiveFocusScopeRoot(root);
        _focusOrder.Clear();
        CollectFocusOrder(scope, isScopeRoot: true, _focusOrder);
        if (_focused is not null && _focusOrder.Contains(_focused)) return false;
        string? prevKey = _focused?.Source.ItemKey;
        if (!string.IsNullOrEmpty(prevKey))
        {
            for (int i = 0; i < _focusOrder.Count; ++i)
                if (string.Equals(_focusOrder[i].Source.ItemKey, prevKey, StringComparison.Ordinal)) { SetFocus(_focusOrder[i]); return true; }
        }
        if (_focusOrder.Count > 0) { SetFocus(_focusOrder[0]); return true; }
        if (_focused is not null) { ClearFocus(); return true; }
        return false;
    }

    public bool TrySetFocus(UiRuntimeNode root, string nodeId)
    {
        UiRuntimeNode? target = FindNode(root, nodeId);
        if (target is null || !target.IsVisible || !target.IsFocusable || target.IsDisabled || target.IsTooltipSubtree) return false;
        UiRuntimeNode scope = ResolveActiveFocusScopeRoot(root);
        if (!ReferenceEquals(scope, root) && !IsDescendantOrSelf(scope, target)) return false;
        SetFocus(target);
        return true;
    }

    // Side-effect-free hit-test honoring 5-tier z-layer order, modal barrier, Window/Popup occlusion, and Tooltip click-through (Spec 0260 R3).
    public UiRuntimeNode? HitTestInteractiveReadOnly(UiRuntimeNode root, UiViewportTransform transform, float screenX, float screenY)
    {
        if (!transform.TryScreenToCanvas(screenX, screenY, out _, out _)) return null;
        UiRuntimeNode? modalBarrier = ResolveActiveModalBarrier(root);
        _readonlyHitOrder.Clear();
        BuildLayeredPaintOrder(root, modalBarrier, _readonlyHitOrder);
        for (int i = _readonlyHitOrder.Count - 1; i >= 0; --i)
        {
            UiRuntimeNode n = _readonlyHitOrder[i];
            if (n.IsTooltipSubtree) continue;
            if (n.IsInteractable && n.ClipRect.Contains(screenX, screenY) && n.ScreenRect.Contains(screenX, screenY))
                return n;
            if (IsOpaqueBlocker(n) && n.ScreenRect.Contains(screenX, screenY))
                return null;
        }
        return null;
    }

    public UiInputResult Route(UiRuntimeNode root, UiViewportTransform transform, in UiInputSnapshot input, UiActionQueue actions, ulong frameIndex, out bool visualChanged, Func<string, string, bool>? focusVirtualKey = null)
    {
        visualChanged = false;
        _emittedActionsThisFrame.Clear();

        if (!input.WindowFocused)
        {
            if (_pressed is not null || _hovered is not null || ActiveTouchCaptureCount > 0)
            {
                CancelAllCaptures();
                visualChanged = true;
            }
            return new(false, false, null, _focused?.Id);
        }

        SyncOverlayScopes(root, actions, frameIndex, focusVirtualKey, ref visualChanged);

        UiRuntimeNode? activeModalBarrier = ResolveActiveModalBarrier(root);
        UiRuntimeNode activeFocusScope = ResolveActiveFocusScopeRoot(root);
        UiRuntimeNode? topDismissPopup = ResolveTopOutsideDismissPopup(root, activeModalBarrier);

        _paintOrder.Clear();
        BuildLayeredPaintOrder(root, activeModalBarrier, _paintOrder);
        _focusOrder.Clear();
        CollectFocusOrder(activeFocusScope, isScopeRoot: true, _focusOrder);

        // Repair focus if current focused node became hidden/disabled or outside active modal/focus scope.
        if (_focused is not null && !_focusOrder.Contains(_focused))
        {
            ClearFocus();
            if (_focusOrder.Count > 0) SetFocus(_focusOrder[0]);
            visualChanged = true;
        }

        bool consumedPointer = false;
        bool consumedKeyboard = false;
        string? hitId = null;

        // Validate active open Dropdown reference.
        if (_openDropdown is not null && (!_openDropdown.IsDropdownOpen || !_openDropdown.IsVisible || _openDropdown.IsDisabled || !_paintOrder.Contains(_openDropdown)))
        {
            _openDropdown.IsDropdownOpen = false;
            _openDropdown = null;
        }

        // Multi-touch per-touchId capture and ScrollView/List/Grid touch-drag routing.
        ReadOnlySpan<UiTouchSample> touches = input.Touches.Span;
        for (int ti = 0; ti < touches.Length; ++ti)
        {
            UiTouchSample t = touches[ti];
            if (t.Phase == UiTouchPhase.Began)
            {
                if (_openDropdown is not null && TryHandleDropdownPopupClick(_openDropdown, transform, t.X, t.Y, actions, frameIndex, ref visualChanged, out bool closedOutside))
                {
                    hitId ??= _openDropdown?.Id;
                    consumedPointer = true;
                    if (!closedOutside) continue;
                }

                UiRuntimeNode? target = HitTest(transform, t.X, t.Y, out UiRuntimeNode? closeTarget, out bool blockedByBody);
                if (closeTarget is not null)
                {
                    CloseOverlayNode(root, closeTarget, string.Equals(closeTarget.Source.Type, "Modal", StringComparison.Ordinal), actions, frameIndex, focusVirtualKey, ref visualChanged);
                    hitId ??= closeTarget.Id;
                    consumedPointer = true;
                    RebuildOrdersAfterMutation(root, ref activeModalBarrier, ref activeFocusScope, ref topDismissPopup);
                    continue;
                }
                if (topDismissPopup is not null && !IsPointInOverlayBounds(topDismissPopup, t.X, t.Y))
                {
                    CloseOverlayNode(root, topDismissPopup, cancelled: true, actions, frameIndex, focusVirtualKey, ref visualChanged);
                    consumedPointer = true;
                    RebuildOrdersAfterMutation(root, ref activeModalBarrier, ref activeFocusScope, ref topDismissPopup);
                    continue;
                }
                if (activeModalBarrier is not null && target is null && !blockedByBody)
                {
                    consumedPointer = true;
                    if (UiLayoutEngine.GetBool(activeModalBarrier, "dismissOnBackdrop", false))
                    {
                        CloseOverlayNode(root, activeModalBarrier, cancelled: true, actions, frameIndex, focusVirtualKey, ref visualChanged);
                        RebuildOrdersAfterMutation(root, ref activeModalBarrier, ref activeFocusScope, ref topDismissPopup);
                    }
                    continue;
                }

                UiRuntimeNode? scrollHost = FindScrollViewAt(transform, t.X, t.Y);
                if (scrollHost is not null)
                    SetTouchScroll(t.Id, scrollHost, t.Y);

                if (target is not null)
                {
                    BringContainingWindowToFront(target);
                    hitId ??= target.Id;
                    SetTouchCapture(t.Id, target);
                    target.IsPressed = true;
                    if (target.IsFocusable) SetFocus(target);
                    if (string.Equals(target.Source.Type, "Slider", StringComparison.Ordinal))
                        UpdateSliderFromPointer(target, t.X, actions, frameIndex, ref visualChanged);
                    consumedPointer = true;
                    visualChanged = true;
                }
                else if (blockedByBody)
                {
                    consumedPointer = true;
                }
            }
            else if (t.Phase == UiTouchPhase.Moved)
            {
                UiRuntimeNode? touchCap = GetTouchCaptureNode(t.Id);
                if (touchCap is not null && string.Equals(touchCap.Source.Type, "Slider", StringComparison.Ordinal))
                {
                    UpdateSliderFromPointer(touchCap, t.X, actions, frameIndex, ref visualChanged);
                    consumedPointer = true;
                }
                else if (TryUpdateTouchScroll(t.Id, t.Y, transform, out bool scrolled))
                {
                    if (scrolled)
                    {
                        var (cancelled, _, _) = ReleaseTouchCapture(t.Id);
                        if (cancelled is not null) cancelled.IsPressed = false;
                        visualChanged = true;
                    }
                    consumedPointer = true;
                }
                else if (HasTouchCapture(t.Id))
                {
                    consumedPointer = true;
                }
            }
            else if (t.Phase == UiTouchPhase.Ended)
            {
                bool didScroll = ReleaseTouchScroll(t.Id);
                var (captured, capturedKey, capturedVirt) = ReleaseTouchCapture(t.Id);
                if (captured is not null)
                {
                    captured.IsPressed = false;
                    consumedPointer = true;
                    visualChanged = true;
                    UiRuntimeNode? releaseHit = HitTest(transform, t.X, t.Y, out _, out _);
                    string? currentKey = captured.RuntimeItemKey ?? captured.Source.ItemKey;
                    if (!didScroll && ReferenceEquals(releaseHit, captured) &&
                        !string.Equals(captured.Source.Type, "Slider", StringComparison.Ordinal) &&
                        string.Equals(currentKey, capturedKey, StringComparison.Ordinal) &&
                        captured.BoundVirtualIndex == capturedVirt)
                    {
                        hitId ??= captured.Id;
                        ActivateControl(captured, actions, frameIndex, ref visualChanged);
                    }
                }
                else if (didScroll)
                {
                    consumedPointer = true;
                }
            }
            else if (t.Phase == UiTouchPhase.Cancelled)
            {
                ReleaseTouchScroll(t.Id);
                var (captured, _, _) = ReleaseTouchCapture(t.Id);
                if (captured is not null)
                {
                    captured.IsPressed = false;
                    visualChanged = true;
                }
            }
            else
            {
                if (HasTouchCapture(t.Id)) consumedPointer = true;
            }
        }

        // Mouse pointer routing (strictly ignored outside active content rect).
        bool justPressed = input.LeftDown && !_prevLeftDown;
        bool justReleased = !input.LeftDown && _prevLeftDown;
        _prevLeftDown = input.LeftDown;

        // Open Dropdown overlay gets top-most mouse hover/click priority (ADR 0293 D4).
        bool handledByDropdown = false;
        if (_openDropdown is not null)
        {
            if (TryHitDropdownOption(_openDropdown, transform, input.PointerX, input.PointerY, out int hoverOpt))
            {
                if (_openDropdown.DropdownHighlightIndex != hoverOpt)
                {
                    _openDropdown.DropdownHighlightIndex = hoverOpt;
                    visualChanged = true;
                }
                hitId ??= _openDropdown.Id;
            }
            if (justPressed && TryHandleDropdownPopupClick(_openDropdown, transform, input.PointerX, input.PointerY, actions, frameIndex, ref visualChanged, out bool closedOutside))
            {
                consumedPointer = true;
                handledByDropdown = !closedOutside;
            }
        }

        UiRuntimeNode? closeHit = null;
        bool blockedByOverlayBody = false;
        UiRuntimeNode? hit = handledByDropdown ? null : HitTest(transform, input.PointerX, input.PointerY, out closeHit, out blockedByOverlayBody);
        if (hit is not null) hitId ??= hit.Id;

        if (!handledByDropdown && MathF.Abs(input.WheelDeltaY) > 1e-4f && transform.TryScreenToCanvas(input.PointerX, input.PointerY, out _, out _))
        {
            UiRuntimeNode? cand = FindScrollViewAt(transform, input.PointerX, input.PointerY);
            if (cand is not null)
            {
                if (ApplyScrollDelta(cand, -input.WheelDeltaY * 40f))
                    visualChanged = true;
                consumedPointer = true;
            }
            else if (activeModalBarrier is not null || blockedByOverlayBody)
            {
                consumedPointer = true;
            }
        }

        if (!ReferenceEquals(_hovered, hit))
        {
            if (_hovered is not null) _hovered.IsHovered = false;
            _hovered = hit;
            if (_hovered is not null) _hovered.IsHovered = true;
            visualChanged = true;
        }

        if (!handledByDropdown && justPressed)
        {
            if (closeHit is not null)
            {
                CloseOverlayNode(root, closeHit, string.Equals(closeHit.Source.Type, "Modal", StringComparison.Ordinal), actions, frameIndex, focusVirtualKey, ref visualChanged);
                hitId ??= closeHit.Id;
                consumedPointer = true;
                RebuildOrdersAfterMutation(root, ref activeModalBarrier, ref activeFocusScope, ref topDismissPopup);
            }
            else if (topDismissPopup is not null && !IsPointInOverlayBounds(topDismissPopup, input.PointerX, input.PointerY))
            {
                CloseOverlayNode(root, topDismissPopup, cancelled: true, actions, frameIndex, focusVirtualKey, ref visualChanged);
                consumedPointer = true;
                RebuildOrdersAfterMutation(root, ref activeModalBarrier, ref activeFocusScope, ref topDismissPopup);
            }
            else if (activeModalBarrier is not null && hit is null && !blockedByOverlayBody)
            {
                consumedPointer = true;
                if (UiLayoutEngine.GetBool(activeModalBarrier, "dismissOnBackdrop", false))
                {
                    CloseOverlayNode(root, activeModalBarrier, cancelled: true, actions, frameIndex, focusVirtualKey, ref visualChanged);
                    RebuildOrdersAfterMutation(root, ref activeModalBarrier, ref activeFocusScope, ref topDismissPopup);
                }
            }
            else if (hit is not null)
            {
                BringContainingWindowToFront(hit);
                _pressed = hit;
                _pressedItemKey = hit.RuntimeItemKey ?? hit.Source.ItemKey;
                _pressedVirtualIndex = hit.BoundVirtualIndex;
                _pressed.IsPressed = true;
                if (hit.IsFocusable) SetFocus(hit);
                if (string.Equals(hit.Source.Type, "Slider", StringComparison.Ordinal))
                    UpdateSliderFromPointer(hit, input.PointerX, actions, frameIndex, ref visualChanged);
                consumedPointer = true;
                visualChanged = true;
            }
            else if (blockedByOverlayBody)
            {
                consumedPointer = true;
            }
        }
        else if (!handledByDropdown && input.LeftDown && _pressed is not null && string.Equals(_pressed.Source.Type, "Slider", StringComparison.Ordinal))
        {
            UpdateSliderFromPointer(_pressed, input.PointerX, actions, frameIndex, ref visualChanged);
            consumedPointer = true;
        }
        else if (justReleased && _pressed is not null)
        {
            UiRuntimeNode prev = _pressed;
            string? prevKey = _pressedItemKey;
            int prevVirt = _pressedVirtualIndex;
            prev.IsPressed = false;
            _pressed = null;
            _pressedItemKey = null;
            _pressedVirtualIndex = -1;
            consumedPointer = true;
            visualChanged = true;
            string? currentKey = prev.RuntimeItemKey ?? prev.Source.ItemKey;
            if (ReferenceEquals(hit, prev) &&
                !string.Equals(prev.Source.Type, "Slider", StringComparison.Ordinal) &&
                string.Equals(currentKey, prevKey, StringComparison.Ordinal) &&
                prev.BoundVirtualIndex == prevVirt)
                ActivateControl(prev, actions, frameIndex, ref visualChanged);
        }
        else if ((hit is not null || blockedByOverlayBody) && input.LeftDown)
        {
            consumedPointer = true;
        }

        // Focused InputField text & Chinese IME routing (Spec 0255 R3 / ADR 0293 D3).
        UiNavKeys nav = input.Nav;
        bool focusedIsInput = _focused is { IsVisible: true, IsDisabled: false } && string.Equals(_focused.Source.Type, "InputField", StringComparison.Ordinal);
        bool focusedIsSlider = _focused is { IsVisible: true, IsDisabled: false } && string.Equals(_focused.Source.Type, "Slider", StringComparison.Ordinal);
        bool inputConsumedSubmit = false;
        if (focusedIsInput)
        {
            HandleInputFieldTextAndIme(_focused!, in input, actions, frameIndex, ref consumedKeyboard, ref visualChanged, out inputConsumedSubmit);
        }

        // Open Dropdown keyboard navigation/commit/cancel.
        if (_openDropdown is not null)
        {
            IReadOnlyList<string> opts = _openDropdown.GetEffectiveOptions();
            if (nav.CancelPressed)
            {
                _openDropdown.IsDropdownOpen = false;
                _openDropdown = null;
                consumedKeyboard = true;
                visualChanged = true;
            }
            else if (opts.Count > 0 && (nav.DownPressed || nav.UpPressed))
            {
                int cur = _openDropdown.DropdownHighlightIndex >= 0 ? _openDropdown.DropdownHighlightIndex : Math.Max(0, _openDropdown.GetEffectiveSelectedIndex());
                _openDropdown.DropdownHighlightIndex = nav.DownPressed ? (cur + 1) % opts.Count : (cur - 1 + opts.Count) % opts.Count;
                consumedKeyboard = true;
                visualChanged = true;
            }
            else if (nav.SubmitPressed && opts.Count > 0)
            {
                int pick = Math.Clamp(_openDropdown.DropdownHighlightIndex >= 0 ? _openDropdown.DropdownHighlightIndex : _openDropdown.GetEffectiveSelectedIndex(), 0, opts.Count - 1);
                CommitDropdownSelection(_openDropdown, pick, actions, frameIndex, ref visualChanged);
                consumedKeyboard = true;
            }
        }
        else if (focusedIsSlider && (nav.LeftPressed || nav.RightPressed))
        {
            StepSlider(_focused!, nav.RightPressed ? 1 : -1, actions, frameIndex, ref visualChanged);
            consumedKeyboard = true;
        }
        else if (_focusOrder.Count > 0)
        {
            int curIdx = _focused is not null ? _focusOrder.IndexOf(_focused) : -1;
            bool moveNext = (nav.TabPressed && !nav.ShiftPressed) || nav.DownPressed || (!focusedIsInput && nav.RightPressed);
            bool movePrev = (nav.TabPressed && nav.ShiftPressed) || nav.UpPressed || (!focusedIsInput && nav.LeftPressed);
            if (moveNext)
            {
                SetFocus(_focusOrder[(curIdx + 1 + _focusOrder.Count) % _focusOrder.Count]);
                consumedKeyboard = true;
                visualChanged = true;
            }
            else if (movePrev)
            {
                int next = curIdx <= 0 ? _focusOrder.Count - 1 : curIdx - 1;
                SetFocus(_focusOrder[next]);
                consumedKeyboard = true;
                visualChanged = true;
            }
            if (nav.SubmitPressed && !inputConsumedSubmit && _focused is not null)
            {
                hitId ??= _focused.Id;
                ActivateControl(_focused, actions, frameIndex, ref visualChanged);
                consumedKeyboard = true;
            }
        }

        if (nav.CancelPressed && !consumedKeyboard)
        {
            UiRuntimeNode? escTarget = ResolveTopEscapeDismissOverlay(root);
            if (escTarget is not null)
            {
                CloseOverlayNode(root, escTarget, cancelled: true, actions, frameIndex, focusVirtualKey, ref visualChanged);
                consumedKeyboard = true;
                RebuildOrdersAfterMutation(root, ref activeModalBarrier, ref activeFocusScope, ref topDismissPopup);
            }
            else if (TryDispatchCancel(activeFocusScope, actions, frameIndex))
            {
                consumedKeyboard = true;
            }
        }

        // Modal dialogs trap pointer/keyboard input so clicks and keys never bleed through to background or scene (Spec 0260 R3).
        if (activeModalBarrier is not null)
        {
            if (justPressed || input.LeftDown) consumedPointer = true;
            if (nav.UpPressed || nav.DownPressed || nav.LeftPressed || nav.RightPressed || nav.TabPressed || nav.SubmitPressed || nav.CancelPressed)
                consumedKeyboard = true;
        }

        return new(consumedPointer, consumedKeyboard, hitId, _focused?.Id);
    }

    private UiRuntimeNode? HitTest(UiViewportTransform transform, float screenX, float screenY, out UiRuntimeNode? closeTarget, out bool blockedByOverlayBody)
    {
        closeTarget = null;
        blockedByOverlayBody = false;
        if (!transform.TryScreenToCanvas(screenX, screenY, out _, out _)) return null;
        for (int i = _paintOrder.Count - 1; i >= 0; --i)
        {
            UiRuntimeNode n = _paintOrder[i];
            if (n.IsTooltipSubtree) continue;
            if (!n.CloseButtonScreenRect.IsEmpty && n.CloseButtonScreenRect.Contains(screenX, screenY))
            {
                closeTarget = n;
                return null;
            }
            if (n.IsInteractable && n.ClipRect.Contains(screenX, screenY) && n.ScreenRect.Contains(screenX, screenY))
                return n;
            if (IsOpaqueBlocker(n) && n.ScreenRect.Contains(screenX, screenY))
            {
                blockedByOverlayBody = true;
                return null;
            }
        }
        return null;
    }

    private UiRuntimeNode? FindScrollViewAt(UiViewportTransform transform, float screenX, float screenY)
    {
        if (!transform.TryScreenToCanvas(screenX, screenY, out _, out _)) return null;
        for (int i = _paintOrder.Count - 1; i >= 0; --i)
        {
            UiRuntimeNode cand = _paintOrder[i];
            if (cand.IsTooltipSubtree || !cand.IsVisible) continue;
            if (cand.Source.Type is "ScrollView" or "List" or "Grid" &&
                cand.ClipRect.Contains(screenX, screenY) && cand.ScreenRect.Contains(screenX, screenY))
                return cand;
            if (IsOpaqueBlocker(cand) && cand.ScreenRect.Contains(screenX, screenY))
                return null;
        }
        return null;
    }

    private static bool ApplyScrollDelta(UiRuntimeNode cand, float deltaCanvasY)
    {
        float maxS = MathF.Max(0f, cand.ContentHeight - cand.CanvasRect.Height);
        float nextS = Math.Clamp(cand.ScrollOffsetY + deltaCanvasY, 0f, maxS);
        if (MathF.Abs(nextS - cand.ScrollOffsetY) <= 0.01f) return false;
        if (cand.OnScrollOffsetChanged is { } cb)
        {
            cb(nextS);
        }
        else
        {
            cand.ScrollOffsetY = nextS;
            cand.Dirty |= UiDirtyFlags.Layout;
        }
        return true;
    }

    private void SetTouchScroll(int touchId, UiRuntimeNode scrollView, float screenY)
    {
        for (int i = 0; i < _touchScrolls.Length; ++i)
        {
            if (_touchScrolls[i].ScrollView is null || _touchScrolls[i].TouchId == touchId)
            {
                _touchScrolls[i] = new TouchScrollSlot { TouchId = touchId, ScrollView = scrollView, LastScreenY = screenY, Dragged = false };
                return;
            }
        }
    }

    private bool TryUpdateTouchScroll(int touchId, float screenY, UiViewportTransform transform, out bool scrolled)
    {
        scrolled = false;
        for (int i = 0; i < _touchScrolls.Length; ++i)
        {
            ref TouchScrollSlot slot = ref _touchScrolls[i];
            if (slot.ScrollView is null || slot.TouchId != touchId) continue;
            float dyScreen = screenY - slot.LastScreenY;
            if (!slot.Dragged && MathF.Abs(dyScreen) < 6f) return true;
            slot.LastScreenY = screenY;
            slot.Dragged = true;
            float scaleY = MathF.Max(0.001f, transform.ScaleY);
            scrolled = ApplyScrollDelta(slot.ScrollView, -dyScreen / scaleY);
            return true;
        }
        return false;
    }

    private bool ReleaseTouchScroll(int touchId)
    {
        for (int i = 0; i < _touchScrolls.Length; ++i)
        {
            if (_touchScrolls[i].ScrollView is not null && _touchScrolls[i].TouchId == touchId)
            {
                bool dragged = _touchScrolls[i].Dragged;
                _touchScrolls[i] = default;
                return dragged;
            }
        }
        return false;
    }

    private void ActivateControl(UiRuntimeNode target, UiActionQueue actions, ulong frameIndex, ref bool visualChanged)
    {
        if (target.IsDisabled || !target.IsInteractable || !target.IsVisible) return;
        string type = target.Source.Type ?? string.Empty;

        if (type == "Toggle")
        {
            bool next = !target.GetEffectiveChecked();
            target.RuntimeBoolOverride = next;
            visualChanged = true;
            string val = next ? "true" : "false";
            EmitDirectEvent(target, "change", actions, frameIndex, value: val);
            EmitDirectEvent(target, "click", actions, frameIndex, value: val);
            return;
        }

        if (type == "Dropdown")
        {
            bool open = !target.IsDropdownOpen;
            if (_openDropdown is not null && !ReferenceEquals(_openDropdown, target))
                _openDropdown.IsDropdownOpen = false;
            target.IsDropdownOpen = open;
            target.DropdownHighlightIndex = Math.Max(0, target.GetEffectiveSelectedIndex());
            _openDropdown = open ? target : null;
            visualChanged = true;
            return;
        }

        if (type == "InputField") return;

        // Propagate selection by business ItemKey for virtual or static List/Grid items (Spec 0255 R2).
        string? itemKey = target.RuntimeItemKey ?? target.Source.ItemKey;
        if (target.Parent is { Source.Type: "List" or "Grid" } listParent && !string.IsNullOrEmpty(itemKey))
        {
            listParent.SelectedItemKey = itemKey;
            listParent.OnSelectedKeyChanged?.Invoke(itemKey);
            visualChanged = true;
        }
        DispatchBubbleClick(target, actions, frameIndex);
    }

    private void UpdateSliderFromPointer(UiRuntimeNode slider, float screenX, UiActionQueue actions, ulong frameIndex, ref bool visualChanged)
    {
        if (slider.IsDisabled || !slider.IsInteractable) return;
        UiRect r = slider.ScreenRect;
        if (r.Width <= 0f) return;
        double min = UiLayoutEngine.GetDouble(slider, "min", 0.0);
        double max = UiLayoutEngine.GetDouble(slider, "max", 1.0);
        if (max <= min) return;
        double step = Math.Max(0.0, UiLayoutEngine.GetDouble(slider, "step", 0.0));
        double ratio = Math.Clamp((screenX - r.X) / r.Width, 0.0, 1.0);
        double raw = min + ratio * (max - min);
        double next = step > 0.0 ? Math.Clamp(min + Math.Round((raw - min) / step) * step, min, max) : Math.Clamp(raw, min, max);
        double prev = slider.GetEffectiveSliderValue();
        if (Math.Abs(next - prev) <= 1e-6) return;
        slider.RuntimeNumberOverride = next;
        visualChanged = true;
        EmitDirectEvent(slider, "change", actions, frameIndex, value: next.ToString("G", CultureInfo.InvariantCulture));
    }

    private void StepSlider(UiRuntimeNode slider, int dir, UiActionQueue actions, ulong frameIndex, ref bool visualChanged)
    {
        double min = UiLayoutEngine.GetDouble(slider, "min", 0.0);
        double max = UiLayoutEngine.GetDouble(slider, "max", 1.0);
        if (max <= min) return;
        double step = UiLayoutEngine.GetDouble(slider, "step", 0.0);
        double delta = step > 0.0 ? step : (max - min) * 0.05;
        double prev = slider.GetEffectiveSliderValue();
        double next = Math.Clamp(prev + dir * delta, min, max);
        if (Math.Abs(next - prev) <= 1e-6) return;
        slider.RuntimeNumberOverride = next;
        visualChanged = true;
        EmitDirectEvent(slider, "change", actions, frameIndex, value: next.ToString("G", CultureInfo.InvariantCulture));
    }

    private static bool TryHitDropdownOption(UiRuntimeNode dd, UiViewportTransform transform, float sx, float sy, out int optionIndex)
    {
        optionIndex = -1;
        IReadOnlyList<string> opts = dd.GetEffectiveOptions();
        if (opts.Count == 0) return false;
        UiRect r = dd.ScreenRect;
        float itemH = MathF.Max(26f * transform.ScaleY, r.Height);
        float popupH = itemH * opts.Count;
        float popupY = r.Bottom + popupH <= transform.ViewportHeight ? r.Bottom : MathF.Max(0f, r.Y - popupH);
        if (sx < r.X || sx >= r.Right || sy < popupY || sy >= popupY + popupH) return false;
        optionIndex = Math.Clamp((int)((sy - popupY) / itemH), 0, opts.Count - 1);
        return true;
    }

    private bool TryHandleDropdownPopupClick(UiRuntimeNode dd, UiViewportTransform transform, float sx, float sy, UiActionQueue actions, ulong frameIndex, ref bool visualChanged, out bool closedOutside)
    {
        closedOutside = false;
        if (TryHitDropdownOption(dd, transform, sx, sy, out int optIdx))
        {
            CommitDropdownSelection(dd, optIdx, actions, frameIndex, ref visualChanged);
            return true;
        }
        if (dd.ScreenRect.Contains(sx, sy)) return false;
        dd.IsDropdownOpen = false;
        _openDropdown = null;
        visualChanged = true;
        closedOutside = true;
        return true;
    }

    private void CommitDropdownSelection(UiRuntimeNode dd, int optionIndex, UiActionQueue actions, ulong frameIndex, ref bool visualChanged)
    {
        IReadOnlyList<string> opts = dd.GetEffectiveOptions();
        dd.IsDropdownOpen = false;
        _openDropdown = null;
        visualChanged = true;
        if (opts.Count == 0) return;
        int clamped = Math.Clamp(optionIndex, 0, opts.Count - 1);
        int prev = dd.GetEffectiveSelectedIndex();
        dd.RuntimeIntOverride = clamped;
        dd.Dirty |= UiDirtyFlags.Layout;
        if (clamped != prev)
            EmitDirectEvent(dd, "change", actions, frameIndex, itemKey: opts[clamped], value: clamped.ToString(CultureInfo.InvariantCulture));
    }

    private void HandleInputFieldTextAndIme(UiRuntimeNode inp, in UiInputSnapshot input, UiActionQueue actions, ulong frameIndex, ref bool consumedKeyboard, ref bool visualChanged, out bool consumedSubmit)
    {
        consumedSubmit = false;
        bool readOnly = UiLayoutEngine.GetBool(inp, "readOnly", false);
        int maxLen = Math.Max(0, (int)UiLayoutEngine.GetDouble(inp, "maxLength", 0.0));
        string committed = inp.GetEffectiveText();
        bool changed = false;

        // 1. IME commit appends once, clears preedit, and fires exactly one change event (Spec 0255 R3).
        if (!string.IsNullOrEmpty(input.ImeCommit))
        {
            inp.ImePreeditText = null;
            consumedKeyboard = true;
            if (!readOnly)
            {
                string next = committed + input.ImeCommit;
                if (maxLen > 0 && next.Length > maxLen) next = next[..maxLen];
                if (!string.Equals(next, committed, StringComparison.Ordinal))
                {
                    committed = next;
                    inp.RuntimeTextOverride = committed;
                    changed = true;
                }
            }
            inp.Dirty |= UiDirtyFlags.Layout;
            visualChanged = true;
        }
        // 2. IME preedit updates composition display only — zero value mutation and zero change/submit events!
        else if (input.ImePreedit is not null)
        {
            string? nextPre = input.ImePreedit.Length > 0 ? input.ImePreedit : null;
            if (!string.Equals(inp.ImePreeditText, nextPre, StringComparison.Ordinal))
            {
                inp.ImePreeditText = nextPre;
                inp.Dirty |= UiDirtyFlags.Layout;
                visualChanged = true;
            }
            consumedKeyboard = true;
        }

        // 3. Plain keyboard characters & Backspace (ignored while active IME preedit is composing).
        bool composing = !string.IsNullOrEmpty(inp.ImePreeditText);
        if (!composing && !readOnly)
        {
            if (input.BackspacePressed)
            {
                consumedKeyboard = true;
                if (committed.Length > 0)
                {
                    committed = committed[..^1];
                    inp.RuntimeTextOverride = committed;
                    changed = true;
                }
            }
            if (!string.IsNullOrEmpty(input.TextInput))
            {
                consumedKeyboard = true;
                string next = committed + input.TextInput;
                if (maxLen > 0 && next.Length > maxLen) next = next[..maxLen];
                if (!string.Equals(next, committed, StringComparison.Ordinal))
                {
                    committed = next;
                    inp.RuntimeTextOverride = committed;
                    changed = true;
                }
            }
        }

        if (changed)
        {
            inp.Dirty |= UiDirtyFlags.Layout;
            visualChanged = true;
            EmitDirectEvent(inp, "change", actions, frameIndex, value: committed);
        }

        // 4. Submit: suppressed during active IME preedit so confirming IME candidates never submits early!
        if (input.Nav.SubmitPressed)
        {
            consumedSubmit = true;
            consumedKeyboard = true;
            if (!composing)
                EmitDirectEvent(inp, "submit", actions, frameIndex, value: committed);
        }
    }

    private void EmitDirectEvent(UiRuntimeNode target, string eventName, UiActionQueue actions, ulong frameIndex, string? itemKey = null, string? value = null)
    {
        if (target.Source.Events.TryGetValue(eventName, out UiEventAction? ev) && _emittedActionsThisFrame.Add(ev.Action))
            actions.Enqueue(ev.Action, target.Id, frameIndex, itemKey, value);
    }

    private void DispatchBubbleClick(UiRuntimeNode target, UiActionQueue actions, ulong frameIndex)
    {
        if (target.IsDisabled || !target.IsInteractable || !target.IsVisible) return;
        string? itemKey = target.RuntimeItemKey ?? target.Source.ItemKey;
        UiRuntimeNode? cur = target;
        while (cur is not null)
        {
            if (cur.Source.Events.TryGetValue("select", out UiEventAction? selEv))
            {
                string? key = itemKey ?? cur.RuntimeItemKey ?? cur.Source.ItemKey;
                if (_emittedActionsThisFrame.Add(selEv.Action))
                    actions.Enqueue(selEv.Action, cur.Id, frameIndex, key, key);
                return;
            }
            if (cur.Source.Events.TryGetValue("click", out UiEventAction? ev))
            {
                string? key = itemKey ?? cur.RuntimeItemKey ?? cur.Source.ItemKey;
                if (_emittedActionsThisFrame.Add(ev.Action))
                    actions.Enqueue(ev.Action, cur.Id, frameIndex, key, key);
                return;
            }
            cur = cur.Parent;
        }
    }

    private bool TryDispatchCancel(UiRuntimeNode root, UiActionQueue actions, ulong frameIndex)
    {
        for (int i = _paintOrder.Count - 1; i >= 0; --i)
        {
            UiRuntimeNode n = _paintOrder[i];
            if (n.Source.Events.TryGetValue("cancel", out UiEventAction? ev))
            {
                if (_emittedActionsThisFrame.Add(ev.Action))
                    actions.Enqueue(ev.Action, n.Id, frameIndex);
                return true;
            }
        }
        return false;
    }

    private void RebuildOrdersAfterMutation(
        UiRuntimeNode root,
        ref UiRuntimeNode? activeModalBarrier,
        ref UiRuntimeNode activeFocusScope,
        ref UiRuntimeNode? topDismissPopup)
    {
        activeModalBarrier = ResolveActiveModalBarrier(root);
        activeFocusScope = ResolveActiveFocusScopeRoot(root);
        topDismissPopup = ResolveTopOutsideDismissPopup(root, activeModalBarrier);
        _paintOrder.Clear();
        BuildLayeredPaintOrder(root, activeModalBarrier, _paintOrder);
        _focusOrder.Clear();
        CollectFocusOrder(activeFocusScope, isScopeRoot: true, _focusOrder);
    }

    private void BuildLayeredPaintOrder(UiRuntimeNode root, UiRuntimeNode? modalBarrier, List<UiRuntimeNode> dest)
    {
        _overlayScan.Clear();
        CollectVisibleNonTooltipOverlays(root, _overlayScan);
        SortNodesByOverlayOrder(_overlayScan);

        if (modalBarrier is not null)
        {
            CollectSubtreePaintOrder(modalBarrier, allowSelfOverlay: true, dest);
            // Allow any non-tooltip overlay strictly sorted above the active modal barrier (e.g., higher-layer popup).
            for (int i = 0; i < _overlayScan.Count; ++i)
            {
                UiRuntimeNode ov = _overlayScan[i];
                if (ReferenceEquals(ov, modalBarrier) || IsDescendantOrSelf(modalBarrier, ov)) continue;
                if (UiBatchBuilder.CompareOverlayOrder(ov, modalBarrier) > 0)
                    CollectSubtreePaintOrder(ov, allowSelfOverlay: true, dest);
            }
            return;
        }

        CollectSubtreePaintOrder(root, allowSelfOverlay: true, dest);
        for (int i = 0; i < _overlayScan.Count; ++i)
        {
            UiRuntimeNode ov = _overlayScan[i];
            if (ReferenceEquals(ov, root)) continue;
            CollectSubtreePaintOrder(ov, allowSelfOverlay: true, dest);
        }
    }

    private void CollectSubtreePaintOrder(UiRuntimeNode node, bool allowSelfOverlay, List<UiRuntimeNode> dest)
    {
        if (!node.IsVisible || node.IsTooltipSubtree) return;
        if (node.IsOverlayRoot && !allowSelfOverlay) return;
        dest.Add(node);

        int count = node.Children.Count;
        if (count > 1 && HasNonUniformChildZ(node.Children))
        {
            int start = _zScratch.Count;
            for (int i = 0; i < count; ++i) _zScratch.Add(node.Children[i]);
            for (int i = start + 1; i < start + count; ++i)
            {
                UiRuntimeNode cur = _zScratch[i];
                int j = i - 1;
                while (j >= start && _zScratch[j].EffectiveZIndex > cur.EffectiveZIndex)
                {
                    _zScratch[j + 1] = _zScratch[j];
                    j--;
                }
                _zScratch[j + 1] = cur;
            }
            for (int i = start; i < start + count; ++i)
                CollectSubtreePaintOrder(_zScratch[i], allowSelfOverlay: false, dest);
            _zScratch.RemoveRange(start, count);
            return;
        }

        for (int i = 0; i < count; ++i)
            CollectSubtreePaintOrder(node.Children[i], allowSelfOverlay: false, dest);
    }

    private static bool HasNonUniformChildZ(List<UiRuntimeNode> children)
    {
        int first = children[0].EffectiveZIndex;
        for (int i = 1; i < children.Count; ++i)
            if (children[i].EffectiveZIndex != first) return true;
        return false;
    }

    private static void CollectFocusOrder(UiRuntimeNode node, bool isScopeRoot, List<UiRuntimeNode> dest)
    {
        if (!node.IsVisible || node.IsTooltipSubtree) return;
        if (!isScopeRoot && node.IsOverlayRoot && IsTrappingScope(node)) return;
        if (node.IsFocusable && !node.IsDisabled) dest.Add(node);
        for (int i = 0; i < node.Children.Count; ++i)
            CollectFocusOrder(node.Children[i], isScopeRoot: false, dest);
    }

    private static void CollectVisibleNonTooltipOverlays(UiRuntimeNode node, List<UiRuntimeNode> dest)
    {
        if (!node.IsVisible || node.IsTooltipSubtree) return;
        if (node.IsOverlayRoot) dest.Add(node);
        for (int i = 0; i < node.Children.Count; ++i)
            CollectVisibleNonTooltipOverlays(node.Children[i], dest);
    }

    private static void SortNodesByOverlayOrder(List<UiRuntimeNode> list)
    {
        for (int i = 1; i < list.Count; ++i)
        {
            UiRuntimeNode cur = list[i];
            int j = i - 1;
            while (j >= 0 && UiBatchBuilder.CompareOverlayOrder(list[j], cur) > 0)
            {
                list[j + 1] = list[j];
                j--;
            }
            list[j + 1] = cur;
        }
    }

    private UiRuntimeNode? ResolveActiveModalBarrier(UiRuntimeNode root)
    {
        UiRuntimeNode? best = null;
        for (int i = 0; i < _overlayStack.Count; ++i)
        {
            OverlayScopeEntry e = _overlayStack[i];
            UiRuntimeNode? n = FindNode(root, e.NodeId);
            if (n is null) continue;
            if (!e.ExplicitPushModal && (!n.IsVisible || !string.Equals(n.Source.Type, "Modal", StringComparison.Ordinal))) continue;
            if (best is null || e.ExplicitPushModal || UiBatchBuilder.CompareOverlayOrder(n, best) >= 0)
                best = n;
        }
        return best;
    }

    private UiRuntimeNode ResolveActiveFocusScopeRoot(UiRuntimeNode root)
    {
        for (int i = _overlayStack.Count - 1; i >= 0; --i)
        {
            OverlayScopeEntry e = _overlayStack[i];
            UiRuntimeNode? n = FindNode(root, e.NodeId);
            if (n is null) continue;
            if (e.ExplicitPushModal) return n;
            if (n.IsVisible && IsTrappingScope(n)) return n;
        }
        return root;
    }

    private UiRuntimeNode? ResolveTopOutsideDismissPopup(UiRuntimeNode root, UiRuntimeNode? modalBarrier)
    {
        for (int i = _overlayStack.Count - 1; i >= 0; --i)
        {
            UiRuntimeNode? n = FindNode(root, _overlayStack[i].NodeId);
            if (n is null || !n.IsVisible) continue;
            if (modalBarrier is not null && UiBatchBuilder.CompareOverlayOrder(n, modalBarrier) <= 0) continue;
            if (string.Equals(n.Source.Type, "Popup", StringComparison.Ordinal) &&
                UiLayoutEngine.GetBool(n, "dismissOnOutsideClick", true))
                return n;
        }
        return null;
    }

    private UiRuntimeNode? ResolveTopEscapeDismissOverlay(UiRuntimeNode root)
    {
        for (int i = _overlayStack.Count - 1; i >= 0; --i)
        {
            OverlayScopeEntry e = _overlayStack[i];
            UiRuntimeNode? n = FindNode(root, e.NodeId);
            if (n is null || !n.IsVisible) continue;
            if (n.Source.Type is "Modal" or "Popup" && UiLayoutEngine.GetBool(n, "dismissOnEscape", true))
                return n;
        }
        return null;
    }

    private void EnsureFocusInTrappingScope(UiRuntimeNode root, UiRuntimeNode scopeRoot)
    {
        if (!IsTrappingScope(scopeRoot)) return;
        _focusOrder.Clear();
        CollectFocusOrder(scopeRoot, isScopeRoot: true, _focusOrder);
        if (_focused is not null && _focusOrder.Contains(_focused)) return;
        ClearFocus();
        if (_focusOrder.Count > 0) SetFocus(_focusOrder[0]);
    }

    private void RestoreFocus(UiRuntimeNode root, string? restoreFocusId, string? restoreVirtId, string? restoreKey, Func<string, string, bool>? focusVirtualKey)
    {
        UiRuntimeNode scope = ResolveActiveFocusScopeRoot(root);
        if (!string.IsNullOrEmpty(restoreVirtId) && !string.IsNullOrEmpty(restoreKey) && focusVirtualKey is not null)
        {
            UiRuntimeNode? virtHost = FindNode(root, restoreVirtId);
            if (virtHost is { IsVisible: true } && (ReferenceEquals(scope, root) || IsDescendantOrSelf(scope, virtHost)))
            {
                if (focusVirtualKey(restoreVirtId, restoreKey)) return;
            }
        }
        if (!string.IsNullOrEmpty(restoreFocusId))
        {
            UiRuntimeNode? prev = FindNode(root, restoreFocusId);
            if (prev is { IsVisible: true, IsFocusable: true, IsDisabled: false, IsTooltipSubtree: false } &&
                (ReferenceEquals(scope, root) || IsDescendantOrSelf(scope, prev)))
            {
                SetFocus(prev);
                return;
            }
        }
        // Fallback: keep focus valid inside remaining trapping scope, or recover when a previously focused node vanished/disabled.
        if (ReferenceEquals(scope, root) && string.IsNullOrEmpty(restoreFocusId) && string.IsNullOrEmpty(restoreKey))
        {
            ClearFocus();
            return;
        }
        _focusOrder.Clear();
        CollectFocusOrder(scope, isScopeRoot: true, _focusOrder);
        if (_focusOrder.Count > 0) SetFocus(_focusOrder[0]);
        else ClearFocus();
    }

    private void CaptureCurrentFocusSnapshot(out string? focusId, out string? virtualContainerId, out string? itemKey)
    {
        focusId = _focused?.Id;
        virtualContainerId = null;
        itemKey = null;
        if (_focused is null) return;
        string? key = _focused.RuntimeItemKey ?? _focused.Source.ItemKey;
        if (string.IsNullOrEmpty(key)) return;
        UiRuntimeNode? cur = _focused.Parent;
        while (cur is not null)
        {
            if (cur.IsVirtualManaged && cur.Source.Type is "List" or "Grid")
            {
                virtualContainerId = cur.Id;
                itemKey = key;
                return;
            }
            cur = cur.Parent;
        }
    }

    private void BringContainingWindowToFront(UiRuntimeNode hit)
    {
        UiRuntimeNode? cur = hit;
        while (cur is not null)
        {
            if (string.Equals(cur.Source.Type, "Window", StringComparison.Ordinal))
            {
                cur.OpenSequence = ++_nextOpenSequence;
                return;
            }
            if (cur.IsOverlayRoot) return;
            cur = cur.Parent;
        }
    }

    private int FindOverlayStackIndex(string nodeId)
    {
        for (int i = 0; i < _overlayStack.Count; ++i)
            if (string.Equals(_overlayStack[i].NodeId, nodeId, StringComparison.Ordinal)) return i;
        return -1;
    }

    private void SyncOverlayIdsView()
    {
        bool same = _activeOverlayIdsView.Count == _overlayStack.Count;
        if (same)
        {
            for (int i = 0; i < _overlayStack.Count; ++i)
                if (!string.Equals(_activeOverlayIdsView[i], _overlayStack[i].NodeId, StringComparison.Ordinal)) { same = false; break; }
        }
        if (same) return;
        _activeOverlayIdsView.Clear();
        for (int i = 0; i < _overlayStack.Count; ++i) _activeOverlayIdsView.Add(_overlayStack[i].NodeId);
    }

    private static bool IsScopedOverlay(UiRuntimeNode node) => node.Source.Type switch
    {
        "Modal" => true,
        "Popup" => true,
        "Window" => UiLayoutEngine.GetBool(node, "focusScope", false),
        _ => false,
    };

    private static bool IsTrappingScope(UiRuntimeNode node) => node.Source.Type switch
    {
        "Modal" => UiLayoutEngine.GetBool(node, "trapFocus", true),
        "Popup" => UiLayoutEngine.GetBool(node, "trapFocus", true),
        "Window" => UiLayoutEngine.GetBool(node, "focusScope", false),
        _ => false,
    };

    private static bool IsOpaqueBlocker(UiRuntimeNode node) => node.Source.Type switch
    {
        "Modal" => true,
        "Popup" => true,
        "Window" => UiLayoutEngine.GetBool(node, "blockBehind", true),
        _ => false,
    };

    private static bool IsPointInOverlayBounds(UiRuntimeNode overlay, float sx, float sy)
    {
        if (overlay.ScreenRect.Contains(sx, sy)) return true;
        for (int i = 0; i < overlay.Children.Count; ++i)
        {
            UiRuntimeNode ch = overlay.Children[i];
            if (ch.IsVisible && !ch.IsTooltipSubtree && IsPointInOverlayBounds(ch, sx, sy)) return true;
        }
        return false;
    }

    private static void MarkSubtreeClosed(UiRuntimeNode node)
    {
        node.IsVisible = false;
        node.CanvasRect = UiRect.Empty;
        node.ScreenRect = UiRect.Empty;
        node.ClipRect = UiRect.Empty;
        node.CloseButtonScreenRect = UiRect.Empty;
        node.Dirty |= UiDirtyFlags.Layout | UiDirtyFlags.Visual;
        for (int i = 0; i < node.Children.Count; ++i) MarkSubtreeClosed(node.Children[i]);
    }

    private static bool IsDescendantOrSelf(UiRuntimeNode ancestor, UiRuntimeNode candidate)
    {
        UiRuntimeNode? cur = candidate;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, ancestor)) return true;
            cur = cur.Parent;
        }
        return false;
    }

    private void SetFocus(UiRuntimeNode node)
    {
        if (ReferenceEquals(_focused, node)) return;
        if (_focused is not null) _focused.IsFocused = false;
        _focused = node;
        _focused.IsFocused = true;
    }

    private void ClearFocus()
    {
        if (_focused is not null) { _focused.IsFocused = false; _focused = null; }
    }

    private void SetTouchCapture(int touchId, UiRuntimeNode node)
    {
        string? itemKey = node.RuntimeItemKey ?? node.Source.ItemKey;
        int virtIdx = node.BoundVirtualIndex;
        int free = -1;
        for (int i = 0; i < _touchCaptures.Length; ++i)
        {
            if (_touchCaptures[i].Node is not null && _touchCaptures[i].TouchId == touchId) { _touchCaptures[i] = (touchId, node, itemKey, virtIdx); return; }
            if (free < 0 && _touchCaptures[i].Node is null) free = i;
        }
        if (free >= 0) _touchCaptures[free] = (touchId, node, itemKey, virtIdx);
    }

    private bool HasTouchCapture(int touchId)
    {
        for (int i = 0; i < _touchCaptures.Length; ++i)
            if (_touchCaptures[i].Node is not null && _touchCaptures[i].TouchId == touchId) return true;
        return false;
    }

    private UiRuntimeNode? GetTouchCaptureNode(int touchId)
    {
        for (int i = 0; i < _touchCaptures.Length; ++i)
            if (_touchCaptures[i].Node is not null && _touchCaptures[i].TouchId == touchId) return _touchCaptures[i].Node;
        return null;
    }

    private (UiRuntimeNode? Node, string? ItemKey, int VirtualIndex) ReleaseTouchCapture(int touchId)
    {
        for (int i = 0; i < _touchCaptures.Length; ++i)
        {
            if (_touchCaptures[i].Node is not null && _touchCaptures[i].TouchId == touchId)
            {
                var entry = (_touchCaptures[i].Node, _touchCaptures[i].ItemKey, _touchCaptures[i].VirtualIndex);
                _touchCaptures[i] = default;
                return entry;
            }
        }
        return (null, null, -1);
    }

    private static UiRuntimeNode? FindNode(UiRuntimeNode root, string id)
    {
        if (string.Equals(root.Id, id, StringComparison.Ordinal)) return root;
        foreach (UiRuntimeNode child in root.Children)
        {
            UiRuntimeNode? found = FindNode(child, id);
            if (found is not null) return found;
        }
        return null;
    }
}
