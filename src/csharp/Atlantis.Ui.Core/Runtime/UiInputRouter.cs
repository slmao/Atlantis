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

public enum UiInputDeviceKind : byte
{
    MouseKeyboard = 0,
    Touch = 1,
    Gamepad = 2,
}

public enum UiInputSourceKind : byte
{
    NativeHost = 0,
    SimulatedReplay = 1,
}

public readonly record struct UiInputDeviceChangedEvent(
    UiInputDeviceKind PreviousDevice,
    UiInputDeviceKind ActiveDevice,
    string DeviceName,
    ulong FrameIndex);

public readonly record struct UiGamepadState(
    float LeftStickX = 0f,
    float LeftStickY = 0f,
    bool DpadUp = false,
    bool DpadDown = false,
    bool DpadLeft = false,
    bool DpadRight = false,
    bool SouthPressed = false,
    bool EastPressed = false,
    bool WestPressed = false,
    bool NorthPressed = false,
    bool LeftShoulderPressed = false,
    bool RightShoulderPressed = false,
    string? DeviceName = null);

public readonly record struct UiDragState(
    bool IsActive,
    string? SourceNodeId,
    string? SourceContainerId,
    string? ItemKey,
    string? PayloadType,
    UiInputDeviceKind InputDevice,
    string? HoverDropTargetId,
    bool IsHoverTargetValid,
    int DraggedItemCount,
    float CurrentScreenX,
    float CurrentScreenY);

public readonly record struct UiNavKeys(
    bool UpPressed = false,
    bool DownPressed = false,
    bool LeftPressed = false,
    bool RightPressed = false,
    bool TabPressed = false,
    bool SubmitPressed = false,
    bool CancelPressed = false,
    bool ShiftPressed = false,
    bool CtrlPressed = false,
    bool ToggleSelectPressed = false,
    bool DragTogglePressed = false,
    bool PagePrevPressed = false,
    bool PageNextPressed = false,
    bool FromGamepad = false);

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
    string? ImeCommit = null,
    bool RightDown = false,
    float DeltaTimeSeconds = 0f,
    UiGamepadState Gamepad = default,
    UiInputSourceKind SourceKind = UiInputSourceKind.SimulatedReplay);

public readonly record struct UiInputResult(
    bool ConsumedPointer,
    bool ConsumedKeyboard,
    string? HitNodeId,
    string? FocusedNodeId,
    UiInputDeviceKind ActiveDevice = UiInputDeviceKind.MouseKeyboard,
    bool IsDragging = false);

public sealed class UiInputRouter
{
    private const int MaxTouchSlots = 10;
    private const float LongPressDragSeconds = 0.30f;
    private const float StickDeadZone = 0.50f;

    private enum TouchGestureMode : byte
    {
        Undecided = 0,
        Scrolling = 1,
        Dragging = 2,
        SliderDragging = 3,
        Cancelled = 4,
    }

    private struct TouchScrollSlot
    {
        public bool Active;
        public int TouchId;
        public UiRuntimeNode? ScrollView;
        public float StartScreenX;
        public float StartScreenY;
        public float LastScreenX;
        public float LastScreenY;
        public float HoldSeconds;
        public TouchGestureMode Mode;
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
    private readonly List<string> _dragSelectedKeys = new(8);

    private UiRuntimeNode? _hovered;
    private UiRuntimeNode? _pressed;
    private string? _pressedItemKey;
    private string? _pressedItemText;
    private int _pressedVirtualIndex = -1;
    private float _pressedStartX;
    private float _pressedStartY;
    private UiRuntimeNode? _focused;
    private UiRuntimeNode? _openDropdown;
    private ulong _nextOpenSequence = 1;
    private bool _prevLeftDown;
    private bool _prevRightDown;
    private bool _hasPrevPointer;
    private float _prevPointerX;
    private float _prevPointerY;
    private int _prevStickDirX;
    private int _prevStickDirY;
    private UiInputDeviceKind _activeDevice = UiInputDeviceKind.MouseKeyboard;
    private UiInputSourceKind _lastInputSourceKind = UiInputSourceKind.SimulatedReplay;
    private string _lastDeviceName = "MouseKeyboard";

    // Unified M8.6 zero-alloc drag-and-drop runtime state shared across Mouse, Touch, and Gamepad (Spec 0264 R1).
    private UiDragState _dragState;
    private UiRuntimeNode? _dragSourceNode;
    private UiRuntimeNode? _dragSourceContainer;
    private UiRuntimeNode? _dragHoverTarget;
    private UiRuntimeNode? _dragPreviewNode;
    private string? _dragSourceTextSnapshot;
    private int _dragTouchId = -1;
    private bool _dragDataInvalidated;

    public string? FocusedNodeId => _focused?.Id;
    public string? HoveredNodeId => _hovered?.Id;
    public string? PressedNodeId => _pressed?.Id;
    public int ActiveOverlayCount => _overlayStack.Count;
    public IReadOnlyList<string> ActiveOverlayStack => _activeOverlayIdsView;
    public string? ActiveFocusScopeRootId => _overlayStack.Count > 0 ? _overlayStack[^1].NodeId : null;
    public UiInputDeviceKind ActiveInputDevice => _activeDevice;
    public UiInputSourceKind LastInputSourceKind => _lastInputSourceKind;
    public string LastInputDeviceName => _lastDeviceName;
    public UiDragState DragState => _dragState;
    public IReadOnlyList<string> DraggedItemKeys => _dragSelectedKeys;

    internal void SetActiveInputDevice(UiInputDeviceKind device, string? deviceName = null)
    {
        _activeDevice = device;
        _lastDeviceName = !string.IsNullOrWhiteSpace(deviceName) ? deviceName : device.ToString();
    }

    // Cancels active drag immediately if its source virtual collection removes, disables, or mutates the dragged business key (Spec 0264 R1).
    public bool NotifyCollectionItemsChanged(string containerId, Func<string, string, (bool Exists, string? Text)>? resolveLiveItem = null, UiActionQueue? actions = null, ulong frameIndex = 0)
    {
        if (!_dragState.IsActive || !string.Equals(_dragState.SourceContainerId, containerId, StringComparison.Ordinal))
            return false;

        bool invalid = false;
        string? primaryKey = _dragState.ItemKey;
        if (!string.IsNullOrEmpty(primaryKey))
        {
            if (resolveLiveItem is not null)
            {
                (bool exists, string? text) = resolveLiveItem(containerId, primaryKey);
                if (!exists || (_dragSourceTextSnapshot is not null && !string.Equals(text, _dragSourceTextSnapshot, StringComparison.Ordinal)))
                    invalid = true;
            }
            else if (_dragSourceContainer?.OnVirtualContainsKey is { } containsKey && !containsKey(primaryKey))
            {
                invalid = true;
            }
        }
        if (!invalid && _dragSelectedKeys.Count > 1 && _dragSourceContainer?.OnVirtualContainsKey is { } contains)
        {
            for (int i = 0; i < _dragSelectedKeys.Count; ++i)
                if (!contains(_dragSelectedKeys[i])) { invalid = true; break; }
        }
        if (!invalid) return false;

        _dragDataInvalidated = true;
        bool unused = false;
        CancelDrag(actions, frameIndex, ref unused);
        return true;
    }

    public bool CancelActiveDrag(UiActionQueue? actions = null, ulong frameIndex = 0)
    {
        if (!_dragState.IsActive) return false;
        bool unused = false;
        CancelDrag(actions, frameIndex, ref unused);
        return true;
    }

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

    internal readonly record struct OverlayStackSnapshotEntry(
        string NodeId,
        string? PreviousFocusId,
        string? PreviousVirtualContainerId,
        string? PreviousItemKey,
        bool ExplicitPushModal);

    internal List<OverlayStackSnapshotEntry>? SnapshotOverlayStack()
    {
        if (_overlayStack.Count == 0) return null;
        var copy = new List<OverlayStackSnapshotEntry>(_overlayStack.Count);
        for (int i = 0; i < _overlayStack.Count; ++i)
        {
            OverlayScopeEntry e = _overlayStack[i];
            copy.Add(new OverlayStackSnapshotEntry(e.NodeId, e.PreviousFocusId, e.PreviousVirtualContainerId, e.PreviousItemKey, e.ExplicitPushModal));
        }
        return copy;
    }

    internal void RestoreOverlayStack(
        UiRuntimeNode root,
        IReadOnlyList<OverlayStackSnapshotEntry>? snapshot,
        IReadOnlyDictionary<string, string>? cancelActionsById,
        UiActionQueue? actions,
        ulong frameIndex,
        ref bool visualChanged)
    {
        _overlayStack.Clear();
        bool droppedAny = false;
        if (snapshot is not null)
        {
            for (int i = 0; i < snapshot.Count; ++i)
            {
                OverlayStackSnapshotEntry s = snapshot[i];
                UiRuntimeNode? node = FindNode(root, s.NodeId);
                if (node is not null && (s.ExplicitPushModal || node.GetEffectiveOpen()))
                {
                    _overlayStack.Add(new OverlayScopeEntry
                    {
                        NodeId = s.NodeId,
                        PreviousFocusId = s.PreviousFocusId,
                        PreviousVirtualContainerId = s.PreviousVirtualContainerId,
                        PreviousItemKey = s.PreviousItemKey,
                        ExplicitPushModal = s.ExplicitPushModal,
                    });
                }
                else
                {
                    droppedAny = true;
                    if (actions is not null && cancelActionsById is not null &&
                        cancelActionsById.TryGetValue(s.NodeId, out string? cancelAction) &&
                        !string.IsNullOrEmpty(cancelAction))
                    {
                        actions.Enqueue(cancelAction, s.NodeId, frameIndex);
                    }
                }
            }
        }
        SyncOverlayIdsView();
        if (droppedAny)
        {
            PurgeCapturesForOverlayTransition();
            visualChanged = true;
        }
    }

    public void CancelAllCaptures()
    {
        PurgeCapturesForOverlayTransition();
        _prevLeftDown = false;
        _prevRightDown = false;
    }

    private void PurgeCapturesForOverlayTransition()
    {
        if (_dragState.IsActive)
        {
            bool unused = false;
            CancelDrag(null, 0, ref unused);
        }
        if (_hovered is not null) { _hovered.IsHovered = false; _hovered = null; }
        if (_pressed is not null) { _pressed.IsPressed = false; _pressed = null; }
        if (_openDropdown is not null) { _openDropdown.IsDropdownOpen = false; _openDropdown = null; }
        _pressedItemKey = null;
        _pressedItemText = null;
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
        if (_dragState.IsActive && ((_dragSourceNode is not null && IsDescendantOrSelf(subtreeRoot, _dragSourceNode)) ||
                                    (_dragSourceContainer is not null && IsDescendantOrSelf(subtreeRoot, _dragSourceContainer))))
        {
            bool unused = false;
            CancelDrag(null, 0, ref unused);
        }
        if (_hovered is not null && IsDescendantOrSelf(subtreeRoot, _hovered)) { _hovered.IsHovered = false; _hovered = null; }
        if (_pressed is not null && IsDescendantOrSelf(subtreeRoot, _pressed)) { _pressed.IsPressed = false; _pressed = null; _pressedItemKey = null; _pressedItemText = null; _pressedVirtualIndex = -1; }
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
        if (ReferenceEquals(_pressed, node)) { _pressed = null; _pressedItemKey = null; _pressedItemText = null; _pressedVirtualIndex = -1; }
        if (_dragState.IsActive && _dragSourceContainer is null && ReferenceEquals(_dragSourceNode, node))
        {
            bool unused = false;
            CancelDrag(null, 0, ref unused);
        }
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

    // Immediately clears hover, press, drag, touch capture, and migrates focus when a node becomes disabled (Spec 0249 R8, Spec 0264 R1).
    public void HandleNodeDisabled(UiRuntimeNode node, UiRuntimeNode root)
    {
        node.IsHovered = false;
        node.IsPressed = false;
        if (ReferenceEquals(_hovered, node)) _hovered = null;
        if (ReferenceEquals(_pressed, node)) { _pressed = null; _pressedItemKey = null; _pressedItemText = null; _pressedVirtualIndex = -1; }
        if (_dragState.IsActive && (ReferenceEquals(_dragSourceNode, node) || ReferenceEquals(_dragSourceContainer, node) || ReferenceEquals(_dragHoverTarget, node)))
        {
            if (ReferenceEquals(_dragHoverTarget, node)) { node.DropHighlight = UiDropHighlightKind.None; _dragHoverTarget = null; _dragState = _dragState with { HoverDropTargetId = null, IsHoverTargetValid = false }; }
            else { bool unused = false; CancelDrag(null, 0, ref unused); }
        }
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
    public bool EnsureValidFocus(UiRuntimeNode root, bool acquireIfNull = true)
    {
        if (!acquireIfNull && _focused is null) return false;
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
            if ((IsOpaqueBlocker(n) || IsOpaqueSurfaceBlocker(n)) && n.ClipRect.Contains(screenX, screenY) && n.ScreenRect.Contains(screenX, screenY))
                return null;
        }
        return null;
    }

    public UiInputResult Route(
        UiRuntimeNode root,
        UiViewportTransform transform,
        in UiInputSnapshot input,
        UiActionQueue actions,
        ulong frameIndex,
        out bool visualChanged,
        Func<string, string, bool>? focusVirtualKey = null,
        Action<UiInputDeviceChangedEvent>? onDeviceChanged = null)
    {
        visualChanged = false;
        _emittedActionsThisFrame.Clear();
        _lastInputSourceKind = input.SourceKind;

        if (!input.WindowFocused)
        {
            if (_pressed is not null || _hovered is not null || ActiveTouchCaptureCount > 0 || _dragState.IsActive)
            {
                CancelAllCaptures();
                visualChanged = true;
            }
            return new(false, false, null, _focused?.Id, _activeDevice, false);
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

        // Merge Gamepad stick/button inputs with keyboard navigation and update tracked input device (Spec 0264 R4).
        UiNavKeys nav = MergeGamepadNavigation(input.Nav, input.Gamepad, out bool anyGamepadInput);
        bool justPressed = input.LeftDown && !_prevLeftDown;
        bool justReleased = !input.LeftDown && _prevLeftDown;
        bool justRightPressed = input.RightDown && !_prevRightDown;
        _prevLeftDown = input.LeftDown;
        _prevRightDown = input.RightDown;

        ReadOnlySpan<UiTouchSample> touches = input.Touches.Span;
        bool pointerMoved = _hasPrevPointer && (MathF.Abs(input.PointerX - _prevPointerX) > 2f || MathF.Abs(input.PointerY - _prevPointerY) > 2f);
        _prevPointerX = input.PointerX;
        _prevPointerY = input.PointerY;
        _hasPrevPointer = true;

        bool anyKeyboardInput = !anyGamepadInput && (
            input.Nav.UpPressed || input.Nav.DownPressed || input.Nav.LeftPressed || input.Nav.RightPressed ||
            input.Nav.TabPressed || input.Nav.SubmitPressed || input.Nav.CancelPressed ||
            input.Nav.ToggleSelectPressed || input.Nav.DragTogglePressed ||
            !string.IsNullOrEmpty(input.TextInput) || input.BackspacePressed || !string.IsNullOrEmpty(input.ImeCommit));
        bool anyMouseInput = justPressed || justReleased || justRightPressed || MathF.Abs(input.WheelDeltaY) > 1e-4f || (pointerMoved && transform.TryScreenToCanvas(input.PointerX, input.PointerY, out _, out _));

        if (touches.Length > 0)
        {
            SwitchInputDevice(UiInputDeviceKind.Touch, "Touch", frameIndex, onDeviceChanged, ref visualChanged);
            if (_hovered is not null) { _hovered.IsHovered = false; _hovered = null; visualChanged = true; }
        }
        else if (anyGamepadInput)
        {
            string gpName = !string.IsNullOrWhiteSpace(input.Gamepad.DeviceName) ? input.Gamepad.DeviceName! : "Gamepad";
            SwitchInputDevice(UiInputDeviceKind.Gamepad, gpName, frameIndex, onDeviceChanged, ref visualChanged);
            if (_hovered is not null) { _hovered.IsHovered = false; _hovered = null; visualChanged = true; }
        }
        else if (anyMouseInput || anyKeyboardInput)
        {
            SwitchInputDevice(UiInputDeviceKind.MouseKeyboard, "MouseKeyboard", frameIndex, onDeviceChanged, ref visualChanged);
        }

        // Cancel active drag immediately on right-click or Cancel key/button before normal dispatch (Spec 0264 R1).
        if (_dragState.IsActive && (justRightPressed || nav.CancelPressed))
        {
            CancelDrag(actions, frameIndex, ref visualChanged);
            if (justRightPressed) consumedPointer = true;
            if (nav.CancelPressed) consumedKeyboard = true;
        }

        // Multi-touch per-touchId capture, axis-aware scroll/tap/drag arbitration, and multi-touch isolation (Spec 0264 R3).
        float dt = MathF.Max(0f, input.DeltaTimeSeconds);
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
                if (scrollHost is not null || target is not null)
                    SetTouchSlot(t.Id, scrollHost, t.X, t.Y, target is not null && string.Equals(target.Source.Type, "Slider", StringComparison.Ordinal) ? TouchGestureMode.SliderDragging : TouchGestureMode.Undecided);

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
            else if (t.Phase == UiTouchPhase.Moved || t.Phase == UiTouchPhase.Stationary)
            {
                if (TryUpdateTouchGesture(root, transform, t, dt, actions, frameIndex, ref visualChanged))
                    consumedPointer = true;
                else if (HasTouchCapture(t.Id))
                    consumedPointer = true;
            }
            else if (t.Phase == UiTouchPhase.Ended)
            {
                TouchGestureMode endMode = ReleaseTouchSlot(t.Id, out bool didScroll);
                var (captured, capturedKey, capturedVirt) = ReleaseTouchCapture(t.Id);
                if (endMode == TouchGestureMode.Dragging && _dragState.IsActive && _dragTouchId == t.Id)
                {
                    if (captured is not null) captured.IsPressed = false;
                    CompleteDrag(root, transform, t.X, t.Y, actions, frameIndex, ref visualChanged);
                    consumedPointer = true;
                }
                else if (captured is not null)
                {
                    captured.IsPressed = false;
                    consumedPointer = true;
                    visualChanged = true;
                    UiRuntimeNode? releaseHit = HitTest(transform, t.X, t.Y, out _, out _);
                    string? currentKey = captured.RuntimeItemKey ?? captured.Source.ItemKey;
                    if (endMode == TouchGestureMode.Undecided && !didScroll && ReferenceEquals(releaseHit, captured) &&
                        !string.Equals(captured.Source.Type, "Slider", StringComparison.Ordinal) &&
                        string.Equals(currentKey, capturedKey, StringComparison.Ordinal) &&
                        captured.BoundVirtualIndex == capturedVirt)
                    {
                        hitId ??= captured.Id;
                        ActivateControl(captured, actions, frameIndex, toggleMulti: false, rangeSelect: false, ref visualChanged);
                    }
                }
                else if (didScroll)
                {
                    consumedPointer = true;
                }
            }
            else if (t.Phase == UiTouchPhase.Cancelled)
            {
                TouchGestureMode cancelMode = ReleaseTouchSlot(t.Id, out _);
                if ((cancelMode == TouchGestureMode.Dragging || _dragTouchId == t.Id) && _dragState.IsActive)
                    CancelDrag(actions, frameIndex, ref visualChanged);
                var (captured, _, _) = ReleaseTouchCapture(t.Id);
                if (captured is not null)
                {
                    captured.IsPressed = false;
                    visualChanged = true;
                }
            }
        }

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

        if (_activeDevice == UiInputDeviceKind.MouseKeyboard && !ReferenceEquals(_hovered, hit))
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
                _pressedItemText = GetDragSnapshotText(hit);
                _pressedVirtualIndex = hit.BoundVirtualIndex;
                _pressedStartX = input.PointerX;
                _pressedStartY = input.PointerY;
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
        else if (!handledByDropdown && input.LeftDown && _dragState.IsActive && _dragState.InputDevice == UiInputDeviceKind.MouseKeyboard)
        {
            UpdateDragPosition(root, transform, input.PointerX, input.PointerY, ref visualChanged);
            consumedPointer = true;
        }
        else if (!handledByDropdown && input.LeftDown && _pressed is not null)
        {
            if (string.Equals(_pressed.Source.Type, "Slider", StringComparison.Ordinal))
            {
                UpdateSliderFromPointer(_pressed, input.PointerX, actions, frameIndex, ref visualChanged);
                consumedPointer = true;
            }
            else if (IsNodeOrContainerDraggable(_pressed))
            {
                float dx = input.PointerX - _pressedStartX;
                float dy = input.PointerY - _pressedStartY;
                float thresh = GetDragThreshold(_pressed, null);
                if (dx * dx + dy * dy >= thresh * thresh)
                {
                    UiRuntimeNode src = _pressed;
                    string? srcText = _pressedItemText;
                    src.IsPressed = false;
                    _pressed = null;
                    _pressedItemKey = null;
                    _pressedItemText = null;
                    _pressedVirtualIndex = -1;
                    BeginDrag(root, src, srcText, UiInputDeviceKind.MouseKeyboard, -1, input.PointerX, input.PointerY, actions, frameIndex, ref visualChanged);
                    UpdateDragPosition(root, transform, input.PointerX, input.PointerY, ref visualChanged);
                }
                consumedPointer = true;
            }
            else
            {
                consumedPointer = true;
            }
        }
        else if (justReleased && _dragState.IsActive && _dragState.InputDevice == UiInputDeviceKind.MouseKeyboard)
        {
            CompleteDrag(root, transform, input.PointerX, input.PointerY, actions, frameIndex, ref visualChanged);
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
            _pressedItemText = null;
            _pressedVirtualIndex = -1;
            consumedPointer = true;
            visualChanged = true;
            string? currentKey = prev.RuntimeItemKey ?? prev.Source.ItemKey;
            if (ReferenceEquals(hit, prev) &&
                !string.Equals(prev.Source.Type, "Slider", StringComparison.Ordinal) &&
                string.Equals(currentKey, prevKey, StringComparison.Ordinal) &&
                prev.BoundVirtualIndex == prevVirt)
                ActivateControl(prev, actions, frameIndex, nav.CtrlPressed, nav.ShiftPressed, ref visualChanged);
        }
        else if ((hit is not null || blockedByOverlayBody) && input.LeftDown)
        {
            consumedPointer = true;
        }

        // Focused InputField text & Chinese IME routing (Spec 0255 R3 / ADR 0293 D3).
        bool focusedIsInput = _focused is { IsVisible: true, IsDisabled: false } && string.Equals(_focused.Source.Type, "InputField", StringComparison.Ordinal);
        bool focusedIsSlider = _focused is { IsVisible: true, IsDisabled: false } && string.Equals(_focused.Source.Type, "Slider", StringComparison.Ordinal);
        bool inputConsumedSubmit = false;
        if (focusedIsInput)
        {
            HandleInputFieldTextAndIme(_focused!, in input, actions, frameIndex, ref consumedKeyboard, ref visualChanged, out inputConsumedSubmit);
        }

        // Open Dropdown keyboard/gamepad navigation/commit/cancel.
        if (_openDropdown is not null)
        {
            IReadOnlyList<string> opts = _openDropdown.GetEffectiveOptions();
            if (nav.CancelPressed && !consumedKeyboard)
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
            // Gamepad/keyboard shoulder paging inside focused scroll container (Spec 0264 R4).
            if ((nav.PagePrevPressed || nav.PageNextPressed) && _focused is not null)
            {
                UiRuntimeNode? scrollAnc = FindAncestorScrollHost(_focused);
                if (scrollAnc is not null && ApplyScrollDelta(scrollAnc, (nav.PageNextPressed ? 1f : -1f) * MathF.Max(64f, scrollAnc.CanvasRect.Height * 0.8f)))
                {
                    consumedKeyboard = true;
                    visualChanged = true;
                }
            }

            // Tab cycles linearly; Arrow/D-pad/Stick uses explicit nav* -> virtual 2D grid -> geometric spatial scoring (Spec 0264 R4).
            bool focusMoved = false;
            if (nav.TabPressed)
            {
                int curIdx = _focused is not null ? _focusOrder.IndexOf(_focused) : -1;
                int nextIdx = nav.ShiftPressed ? (curIdx <= 0 ? _focusOrder.Count - 1 : curIdx - 1) : (curIdx + 1 + _focusOrder.Count) % _focusOrder.Count;
                SetFocus(_focusOrder[nextIdx]);
                focusMoved = true;
            }
            else if (nav.UpPressed || nav.DownPressed || (!focusedIsInput && (nav.LeftPressed || nav.RightPressed)))
            {
                int dirX = (!focusedIsInput && nav.RightPressed) ? 1 : ((!focusedIsInput && nav.LeftPressed) ? -1 : 0);
                int dirY = nav.DownPressed ? 1 : (nav.UpPressed ? -1 : 0);
                focusMoved = MoveFocusDirectional(root, dirX, dirY);
                consumedKeyboard = true;
            }
            if (focusMoved)
            {
                consumedKeyboard = true;
                visualChanged = true;
                if (_dragState.IsActive && _dragState.InputDevice != UiInputDeviceKind.Touch)
                    UpdateGamepadDragHover(_focused, ref visualChanged);
            }

            // Gamepad/keyboard pick-and-drop mode toggle (North / DragTogglePressed) (Spec 0264 R1/R4).
            if (nav.DragTogglePressed && _focused is not null && !focusedIsInput)
            {
                if (_dragState.IsActive)
                {
                    CompleteGamepadDrag(_focused, actions, frameIndex, ref visualChanged);
                }
                else if (IsNodeOrContainerDraggable(_focused))
                {
                    float fx = _focused.ScreenRect.X + _focused.ScreenRect.Width * 0.5f;
                    float fy = _focused.ScreenRect.Y + _focused.ScreenRect.Height * 0.5f;
                    BeginDrag(root, _focused, GetDragSnapshotText(_focused), _activeDevice, -1, fx, fy, actions, frameIndex, ref visualChanged);
                    UpdateGamepadDragHover(_focused, ref visualChanged);
                }
                consumedKeyboard = true;
            }
            else if (nav.ToggleSelectPressed && _focused is not null && !focusedIsInput && !_dragState.IsActive)
            {
                hitId ??= _focused.Id;
                ActivateControl(_focused, actions, frameIndex, toggleMulti: true, rangeSelect: false, ref visualChanged);
                consumedKeyboard = true;
            }
            else if (nav.SubmitPressed && !inputConsumedSubmit && _focused is not null)
            {
                hitId ??= _focused.Id;
                if (_dragState.IsActive && _dragState.InputDevice != UiInputDeviceKind.Touch)
                    CompleteGamepadDrag(_focused, actions, frameIndex, ref visualChanged);
                else
                    ActivateControl(_focused, actions, frameIndex, nav.CtrlPressed, nav.ShiftPressed, ref visualChanged);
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
            if (nav.UpPressed || nav.DownPressed || nav.LeftPressed || nav.RightPressed || nav.TabPressed || nav.SubmitPressed || nav.CancelPressed || nav.DragTogglePressed || nav.ToggleSelectPressed)
                consumedKeyboard = true;
        }

        return new(consumedPointer, consumedKeyboard, hitId, _focused?.Id, _activeDevice, _dragState.IsActive);
    }

    private UiRuntimeNode? HitTest(UiViewportTransform transform, float screenX, float screenY, out UiRuntimeNode? closeTarget, out bool blockedByOverlayBody)
    {
        closeTarget = null;
        blockedByOverlayBody = false;
        if (!transform.TryScreenToCanvas(screenX, screenY, out _, out _)) return null;
        for (int i = _paintOrder.Count - 1; i >= 0; --i)
        {
            UiRuntimeNode n = _paintOrder[i];
            if (n.IsTooltipSubtree || (_dragPreviewNode is not null && IsDescendantOrSelf(_dragPreviewNode, n))) continue;
            if (!n.CloseButtonScreenRect.IsEmpty && n.CloseButtonScreenRect.Contains(screenX, screenY))
            {
                closeTarget = n;
                return null;
            }
            if (n.IsInteractable && n.ClipRect.Contains(screenX, screenY) && n.ScreenRect.Contains(screenX, screenY))
                return n;
            if (IsOpaqueBlocker(n) && n.ClipRect.Contains(screenX, screenY) && n.ScreenRect.Contains(screenX, screenY))
            {
                blockedByOverlayBody = true;
                return null;
            }
            if (IsOpaqueSurfaceBlocker(n) && n.ClipRect.Contains(screenX, screenY) && n.ScreenRect.Contains(screenX, screenY))
                return null;
        }
        return null;
    }

    // Drop-target hit-test honoring z-layers, modal barrier, Tooltip/DragPreview click-through, and Panel/Button drop zones (Spec 0264 R1).
    private UiRuntimeNode? HitTestDropTarget(UiViewportTransform transform, float screenX, float screenY)
    {
        if (!transform.TryScreenToCanvas(screenX, screenY, out _, out _)) return null;
        for (int i = _paintOrder.Count - 1; i >= 0; --i)
        {
            UiRuntimeNode n = _paintOrder[i];
            if (n.IsTooltipSubtree || !n.IsVisible || (_dragPreviewNode is not null && IsDescendantOrSelf(_dragPreviewNode, n))) continue;
            if (!n.ClipRect.Contains(screenX, screenY) || !n.ScreenRect.Contains(screenX, screenY)) continue;
            if (HasDropAcceptTypes(n)) return n;
            if (n.IsInteractable) return n;
            if (IsOpaqueBlocker(n) || IsOpaqueSurfaceBlocker(n)) return null;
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

    private void SetTouchSlot(int touchId, UiRuntimeNode? scrollView, float screenX, float screenY, TouchGestureMode mode)
    {
        for (int i = 0; i < _touchScrolls.Length; ++i)
        {
            if (!_touchScrolls[i].Active || _touchScrolls[i].TouchId == touchId)
            {
                _touchScrolls[i] = new TouchScrollSlot
                {
                    Active = true,
                    TouchId = touchId,
                    ScrollView = scrollView,
                    StartScreenX = screenX,
                    StartScreenY = screenY,
                    LastScreenX = screenX,
                    LastScreenY = screenY,
                    HoldSeconds = 0f,
                    Mode = mode,
                    Dragged = false,
                };
                return;
            }
        }
    }

    // Sticky per-touchId axis-aware arbitration between tap, scroll, slider, and drag-and-drop (Spec 0264 R3).
    private bool TryUpdateTouchGesture(
        UiRuntimeNode root,
        UiViewportTransform transform,
        UiTouchSample sample,
        float dtSeconds,
        UiActionQueue actions,
        ulong frameIndex,
        ref bool visualChanged)
    {
        for (int i = 0; i < _touchScrolls.Length; ++i)
        {
            ref TouchScrollSlot slot = ref _touchScrolls[i];
            if (!slot.Active || slot.TouchId != sample.Id) continue;

            slot.HoldSeconds += dtSeconds;
            UiRuntimeNode? touchCap = GetTouchCaptureNode(sample.Id);

            if (slot.Mode == TouchGestureMode.SliderDragging)
            {
                if (touchCap is not null) UpdateSliderFromPointer(touchCap, sample.X, actions, frameIndex, ref visualChanged);
                slot.LastScreenX = sample.X;
                slot.LastScreenY = sample.Y;
                return true;
            }

            if (slot.Mode == TouchGestureMode.Dragging)
            {
                if (_dragState.IsActive && _dragTouchId == sample.Id)
                    UpdateDragPosition(root, transform, sample.X, sample.Y, ref visualChanged);
                slot.LastScreenX = sample.X;
                slot.LastScreenY = sample.Y;
                return true;
            }

            if (slot.Mode == TouchGestureMode.Scrolling)
            {
                if (slot.ScrollView is not null)
                {
                    float dy = sample.Y - slot.LastScreenY;
                    float scaleY = MathF.Max(0.001f, transform.ScaleY);
                    if (ApplyScrollDelta(slot.ScrollView, -dy / scaleY)) visualChanged = true;
                }
                slot.LastScreenX = sample.X;
                slot.LastScreenY = sample.Y;
                return true;
            }

            if (slot.Mode == TouchGestureMode.Cancelled) return false;

            // Undecided: check long-press hold or slop crossing to commit sticky mode once per touch gesture.
            bool canDrag = touchCap is not null && IsNodeOrContainerDraggable(touchCap);
            bool canScroll = slot.ScrollView is not null;
            float dxTotal = sample.X - slot.StartScreenX;
            float dyTotal = sample.Y - slot.StartScreenY;
            float absDx = MathF.Abs(dxTotal);
            float absDy = MathF.Abs(dyTotal);
            float thresh = GetDragThreshold(touchCap, slot.ScrollView);

            if (canDrag && slot.HoldSeconds >= LongPressDragSeconds && dxTotal * dxTotal + dyTotal * dyTotal < thresh * thresh)
            {
                slot.Mode = TouchGestureMode.Dragging;
                StartTouchDrag(root, transform, touchCap!, sample.Id, sample.X, sample.Y, actions, frameIndex, ref visualChanged);
                slot.LastScreenX = sample.X;
                slot.LastScreenY = sample.Y;
                return true;
            }

            if (dxTotal * dxTotal + dyTotal * dyTotal < thresh * thresh)
                return canScroll || touchCap is not null;

            if (canScroll)
            {
                string arb = UiLayoutEngine.GetString(slot.ScrollView!, "touchScrollArbitration", "auto");
                bool scrollY = slot.ScrollView!.Source.Type is "List" or "Grid" || UiLayoutEngine.GetBool(slot.ScrollView!, "scrollY", true);
                bool scrollX = slot.ScrollView!.Source.Type == "ScrollView" && UiLayoutEngine.GetBool(slot.ScrollView!, "scrollX", false);
                bool crossAxisDrag = (scrollY && !scrollX && absDx > absDy * 1.15f) || (scrollX && !scrollY && absDy > absDx * 1.15f);
                bool dragWins = canDrag && (
                    string.Equals(arb, "dragFirst", StringComparison.Ordinal) ||
                    (string.Equals(arb, "auto", StringComparison.Ordinal) && (crossAxisDrag || slot.HoldSeconds >= LongPressDragSeconds)) ||
                    (string.Equals(arb, "scrollFirst", StringComparison.Ordinal) && slot.HoldSeconds >= LongPressDragSeconds));

                if (dragWins)
                {
                    slot.Mode = TouchGestureMode.Dragging;
                    StartTouchDrag(root, transform, touchCap!, sample.Id, sample.X, sample.Y, actions, frameIndex, ref visualChanged);
                }
                else
                {
                    slot.Mode = TouchGestureMode.Scrolling;
                    slot.Dragged = true;
                    var (cancelled, _, _) = ReleaseTouchCapture(sample.Id);
                    if (cancelled is not null) cancelled.IsPressed = false;
                    float scaleY = MathF.Max(0.001f, transform.ScaleY);
                    ApplyScrollDelta(slot.ScrollView!, -(sample.Y - slot.LastScreenY) / scaleY);
                    visualChanged = true;
                }
                slot.LastScreenX = sample.X;
                slot.LastScreenY = sample.Y;
                return true;
            }

            if (canDrag)
            {
                slot.Mode = TouchGestureMode.Dragging;
                StartTouchDrag(root, transform, touchCap!, sample.Id, sample.X, sample.Y, actions, frameIndex, ref visualChanged);
                slot.LastScreenX = sample.X;
                slot.LastScreenY = sample.Y;
                return true;
            }

            slot.LastScreenX = sample.X;
            slot.LastScreenY = sample.Y;
            return touchCap is not null;
        }
        return false;
    }

    private void StartTouchDrag(
        UiRuntimeNode root,
        UiViewportTransform transform,
        UiRuntimeNode target,
        int touchId,
        float screenX,
        float screenY,
        UiActionQueue actions,
        ulong frameIndex,
        ref bool visualChanged)
    {
        target.IsPressed = false;
        BeginDrag(root, target, GetDragSnapshotText(target), UiInputDeviceKind.Touch, touchId, screenX, screenY, actions, frameIndex, ref visualChanged);
        UpdateDragPosition(root, transform, screenX, screenY, ref visualChanged);
    }

    private TouchGestureMode ReleaseTouchSlot(int touchId, out bool draggedScroll)
    {
        draggedScroll = false;
        for (int i = 0; i < _touchScrolls.Length; ++i)
        {
            if (_touchScrolls[i].Active && _touchScrolls[i].TouchId == touchId)
            {
                TouchGestureMode mode = _touchScrolls[i].Mode;
                draggedScroll = _touchScrolls[i].Dragged || mode == TouchGestureMode.Scrolling;
                _touchScrolls[i] = default;
                return mode;
            }
        }
        return TouchGestureMode.Undecided;
    }

    private void ActivateControl(UiRuntimeNode target, UiActionQueue actions, ulong frameIndex, bool toggleMulti, bool rangeSelect, ref bool visualChanged)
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

        // Propagate single/multi selection by business ItemKey for virtual or static List/Grid items (Spec 0255 R2, Spec 0264 R2).
        string? itemKey = target.RuntimeItemKey ?? target.Source.ItemKey;
        if (FindContainingListOrGrid(target) is { } listParent && !string.IsNullOrEmpty(itemKey))
        {
            if (listParent.OnVirtualSelectionGesture is { } virtSel)
                virtSel(itemKey, toggleMulti, rangeSelect);
            else
                ApplyStaticListSelection(listParent, itemKey, toggleMulti, rangeSelect);
            visualChanged = true;
        }
        DispatchBubbleClick(target, actions, frameIndex);
    }

    private static void ApplyStaticListSelection(UiRuntimeNode listParent, string itemKey, bool toggleMulti, bool rangeSelect)
    {
        UiSelectionMode mode = UiLayoutEngine.ParseSelectionMode(UiLayoutEngine.GetString(listParent, "selectionMode", "single"));
        if (mode == UiSelectionMode.None) return;

        if (mode == UiSelectionMode.Single || (!toggleMulti && !rangeSelect))
        {
            listParent.SelectedItemKeys.Clear();
            listParent.SelectedItemKeys.Add(itemKey);
            listParent.SelectedItemKey = itemKey;
        }
        else if (rangeSelect)
        {
            int anchorIdx = -1, targetIdx = -1;
            string? anchorKey = listParent.SelectedItemKey;
            for (int i = 0; i < listParent.Children.Count; ++i)
            {
                string? ck = listParent.Children[i].RuntimeItemKey ?? listParent.Children[i].Source.ItemKey;
                if (anchorIdx < 0 && anchorKey is not null && string.Equals(ck, anchorKey, StringComparison.Ordinal)) anchorIdx = i;
                if (targetIdx < 0 && string.Equals(ck, itemKey, StringComparison.Ordinal)) targetIdx = i;
            }
            if (targetIdx >= 0)
            {
                if (anchorIdx < 0) anchorIdx = targetIdx;
                if (!toggleMulti) listParent.SelectedItemKeys.Clear();
                int lo = Math.Min(anchorIdx, targetIdx), hi = Math.Max(anchorIdx, targetIdx);
                for (int i = lo; i <= hi; ++i)
                {
                    UiRuntimeNode ch = listParent.Children[i];
                    if (ch.IsDisabled || !ch.IsVisible) continue;
                    string? ck = ch.RuntimeItemKey ?? ch.Source.ItemKey;
                    if (!string.IsNullOrEmpty(ck) && !listParent.SelectedItemKeys.Contains(ck))
                        listParent.SelectedItemKeys.Add(ck);
                }
                listParent.SelectedItemKey = itemKey;
            }
        }
        else
        {
            int idx = listParent.SelectedItemKeys.IndexOf(itemKey);
            if (idx >= 0) listParent.SelectedItemKeys.RemoveAt(idx);
            else listParent.SelectedItemKeys.Add(itemKey);
            listParent.SelectedItemKey = listParent.SelectedItemKeys.Count > 0 ? listParent.SelectedItemKeys[^1] : null;
        }

        for (int i = 0; i < listParent.Children.Count; ++i)
        {
            string? ck = listParent.Children[i].RuntimeItemKey ?? listParent.Children[i].Source.ItemKey;
            listParent.Children[i].IsSelected = !string.IsNullOrEmpty(ck) && listParent.SelectedItemKeys.Contains(ck);
        }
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
                string? val = cur.SelectedItemKeys.Count > 1 ? string.Join(',', cur.SelectedItemKeys) : key;
                if (_emittedActionsThisFrame.Add(selEv.Action))
                    actions.Enqueue(selEv.Action, cur.Id, frameIndex, key, val);
                return;
            }
            if (cur.Source.Events.TryGetValue("click", out UiEventAction? ev))
            {
                string? key = itemKey ?? cur.RuntimeItemKey ?? cur.Source.ItemKey;
                string? val = cur.SelectedItemKeys.Count > 1 ? string.Join(',', cur.SelectedItemKeys) : key;
                if (_emittedActionsThisFrame.Add(ev.Action))
                    actions.Enqueue(ev.Action, cur.Id, frameIndex, key, val);
                return;
            }
            cur = cur.Parent;
        }
    }

    // Merges Gamepad D-pad, analog stick edges (+Y up matching InputActionMap), and face/shoulder buttons into UiNavKeys (Spec 0264 R4).
    private UiNavKeys MergeGamepadNavigation(UiNavKeys nav, in UiGamepadState gp, out bool anyGamepadInput)
    {
        int stickX = gp.LeftStickX >= StickDeadZone ? 1 : (gp.LeftStickX <= -StickDeadZone ? -1 : 0);
        int stickY = gp.LeftStickY >= StickDeadZone ? 1 : (gp.LeftStickY <= -StickDeadZone ? -1 : 0);
        bool stickRight = stickX > 0 && _prevStickDirX <= 0;
        bool stickLeft = stickX < 0 && _prevStickDirX >= 0;
        bool stickUp = stickY > 0 && _prevStickDirY <= 0;
        bool stickDown = stickY < 0 && _prevStickDirY >= 0;
        _prevStickDirX = stickX;
        _prevStickDirY = stickY;

        anyGamepadInput = nav.FromGamepad || stickX != 0 || stickY != 0 ||
            gp.DpadUp || gp.DpadDown || gp.DpadLeft || gp.DpadRight ||
            gp.SouthPressed || gp.EastPressed || gp.WestPressed || gp.NorthPressed ||
            gp.LeftShoulderPressed || gp.RightShoulderPressed;

        return nav with
        {
            UpPressed = nav.UpPressed || gp.DpadUp || stickUp,
            DownPressed = nav.DownPressed || gp.DpadDown || stickDown,
            LeftPressed = nav.LeftPressed || gp.DpadLeft || stickLeft,
            RightPressed = nav.RightPressed || gp.DpadRight || stickRight,
            SubmitPressed = nav.SubmitPressed || gp.SouthPressed,
            CancelPressed = nav.CancelPressed || gp.EastPressed,
            ToggleSelectPressed = nav.ToggleSelectPressed || gp.WestPressed,
            DragTogglePressed = nav.DragTogglePressed || gp.NorthPressed,
            PagePrevPressed = nav.PagePrevPressed || gp.LeftShoulderPressed,
            PageNextPressed = nav.PageNextPressed || gp.RightShoulderPressed,
            FromGamepad = anyGamepadInput,
        };
    }

    private void SwitchInputDevice(UiInputDeviceKind nextDevice, string deviceName, ulong frameIndex, Action<UiInputDeviceChangedEvent>? onDeviceChanged, ref bool visualChanged)
    {
        if (_activeDevice == nextDevice && string.Equals(_lastDeviceName, deviceName, StringComparison.Ordinal)) return;
        UiInputDeviceKind prev = _activeDevice;
        _activeDevice = nextDevice;
        _lastDeviceName = deviceName;
        visualChanged = true;
        onDeviceChanged?.Invoke(new UiInputDeviceChangedEvent(prev, nextDevice, deviceName, frameIndex));
    }

    // Resolves 2D directional focus: virtual grid step -> explicit nav* link -> 2D half-plane geometric scoring (Spec 0264 R4).
    private bool MoveFocusDirectional(UiRuntimeNode root, int dirX, int dirY)
    {
        if (_focusOrder.Count == 0) return false;
        if (_focused is null)
        {
            SetFocus(_focusOrder[0]);
            return true;
        }

        UiRuntimeNode? containingList = FindContainingListOrGrid(_focused);
        if (containingList is { OnVirtualNavigateDelta: { } navDelta } && navDelta(dirX, dirY))
            return true;

        string navProp = dirY < 0 ? "navUp" : (dirY > 0 ? "navDown" : (dirX < 0 ? "navLeft" : "navRight"));
        string explicitId = UiLayoutEngine.GetString(_focused, navProp, string.Empty);
        if (string.IsNullOrEmpty(explicitId) && containingList is not null)
            explicitId = UiLayoutEngine.GetString(containingList, navProp, string.Empty);

        if (!string.IsNullOrEmpty(explicitId))
        {
            UiRuntimeNode? target = ResolveExplicitFocusTarget(root, explicitId);
            if (target is not null && !ReferenceEquals(target, _focused))
            {
                SetFocus(target);
                return true;
            }
        }

        UiRect cur = _focused.ScreenRect;
        float curCx = cur.X + cur.Width * 0.5f;
        float curCy = cur.Y + cur.Height * 0.5f;
        UiRuntimeNode? best = null;
        float bestScore = float.MaxValue;

        for (int i = 0; i < _focusOrder.Count; ++i)
        {
            UiRuntimeNode cand = _focusOrder[i];
            if (ReferenceEquals(cand, _focused) || cand.ScreenRect.IsEmpty) continue;
            UiRect r = cand.ScreenRect;
            float dx = (r.X + r.Width * 0.5f) - curCx;
            float dy = (r.Y + r.Height * 0.5f) - curCy;
            float primary = dx * dirX + dy * dirY;
            if (primary <= 1f) continue;

            float ortho;
            if (dirX != 0)
            {
                bool overlapY = r.Bottom > cur.Y && r.Y < cur.Bottom;
                ortho = overlapY ? MathF.Abs(dy) * 0.25f : MathF.Abs(dy);
            }
            else
            {
                bool overlapX = r.Right > cur.X && r.X < cur.Right;
                ortho = overlapX ? MathF.Abs(dx) * 0.25f : MathF.Abs(dx);
            }
            float score = primary + 2.5f * ortho;
            if (score < bestScore)
            {
                bestScore = score;
                best = cand;
            }
        }

        if (best is not null)
        {
            SetFocus(best);
            return true;
        }
        return false;
    }

    private UiRuntimeNode? ResolveExplicitFocusTarget(UiRuntimeNode root, string targetId)
    {
        UiRuntimeNode? target = FindNode(root, targetId);
        if (target is null || !target.IsVisible || target.IsDisabled) return null;
        if (_focusOrder.Contains(target)) return target;
        // If explicit link targets a List/Grid container, focus its selected or first visible focusable child.
        UiRuntimeNode? firstChild = null;
        for (int i = 0; i < _focusOrder.Count; ++i)
        {
            UiRuntimeNode cand = _focusOrder[i];
            if (!IsDescendantOrSelf(target, cand)) continue;
            if (cand.IsSelected) return cand;
            firstChild ??= cand;
        }
        return firstChild;
    }

    private static UiRuntimeNode? FindAncestorScrollHost(UiRuntimeNode node)
    {
        UiRuntimeNode? cur = node.Parent;
        while (cur is not null)
        {
            if (cur.Source.Type is "ScrollView" or "List" or "Grid") return cur;
            cur = cur.Parent;
        }
        return null;
    }

    private static UiRuntimeNode? FindContainingListOrGrid(UiRuntimeNode? node)
    {
        if (node is null) return null;
        if (node.Parent is { Source.Type: "List" or "Grid" } direct) return direct;
        UiRuntimeNode? cur = node.Parent?.Parent;
        while (cur is not null)
        {
            if (cur.IsVirtualManaged && cur.Source.Type is "List" or "Grid") return cur;
            if (cur.IsOverlayRoot) return null;
            cur = cur.Parent;
        }
        return null;
    }

    private static string GetDragSnapshotText(UiRuntimeNode node) =>
        node.VirtualItemLabelSnapshot ?? node.GetEffectiveText();

    private static bool IsNodeOrContainerDraggable(UiRuntimeNode node)
    {
        if (node.IsDisabled || !node.IsVisible) return false;
        if (UiLayoutEngine.GetBool(node, "draggable", false)) return true;
        return FindContainingListOrGrid(node) is { IsDisabled: false } p && UiLayoutEngine.GetBool(p, "draggable", false);
    }

    private static float GetDragThreshold(UiRuntimeNode? target, UiRuntimeNode? scrollHost)
    {
        if (target is not null && target.TryGetProp("dragThreshold", out UiPropValue? tv) && tv is not null && tv.Kind is UiPropKind.Double or UiPropKind.Int)
            return MathF.Max(2f, (float)tv.AsDouble());
        if (FindContainingListOrGrid(target) is { } p && p.TryGetProp("dragThreshold", out UiPropValue? pv) && pv is not null && pv.Kind is UiPropKind.Double or UiPropKind.Int)
            return MathF.Max(2f, (float)pv.AsDouble());
        if (scrollHost is not null && scrollHost.TryGetProp("dragThreshold", out UiPropValue? sv) && sv is not null && sv.Kind is UiPropKind.Double or UiPropKind.Int)
            return MathF.Max(2f, (float)sv.AsDouble());
        return 8f;
    }

    private static string ResolveDragPayloadType(UiRuntimeNode source)
    {
        string direct = UiLayoutEngine.GetString(source, "dragPayloadType", string.Empty);
        if (!string.IsNullOrEmpty(direct)) return direct;
        if (FindContainingListOrGrid(source) is { } p)
        {
            string parentType = UiLayoutEngine.GetString(p, "dragPayloadType", string.Empty);
            if (!string.IsNullOrEmpty(parentType)) return parentType;
        }
        return "item";
    }

    private static string ResolveDragPreviewNodeId(UiRuntimeNode source)
    {
        string direct = UiLayoutEngine.GetString(source, "dragPreviewNode", string.Empty);
        if (!string.IsNullOrEmpty(direct)) return direct;
        if (FindContainingListOrGrid(source) is { } p)
            return UiLayoutEngine.GetString(p, "dragPreviewNode", string.Empty);
        return string.Empty;
    }

    private static bool HasDropAcceptTypes(UiRuntimeNode node) =>
        UiLayoutEngine.GetStringList(node, "dropAcceptTypes").Count > 0;

    private bool CanAcceptDrop(UiRuntimeNode? candidate)
    {
        if (candidate is null || !_dragState.IsActive || !candidate.IsVisible || candidate.IsDisabled || candidate.IsTooltipSubtree)
            return false;
        if (ReferenceEquals(candidate, _dragSourceNode)) return false;
        if (_dragSourceContainer is not null && ReferenceEquals(candidate, _dragSourceContainer)) return false;
        IReadOnlyList<string> accept = UiLayoutEngine.GetStringList(candidate, "dropAcceptTypes");
        if (accept.Count == 0) return false;
        string payload = _dragState.PayloadType ?? string.Empty;
        for (int i = 0; i < accept.Count; ++i)
            if (string.Equals(accept[i], "*", StringComparison.Ordinal) || string.Equals(accept[i], payload, StringComparison.Ordinal))
                return true;
        return false;
    }

    private void BeginDrag(
        UiRuntimeNode root,
        UiRuntimeNode source,
        string? sourceTextSnapshot,
        UiInputDeviceKind device,
        int touchId,
        float screenX,
        float screenY,
        UiActionQueue actions,
        ulong frameIndex,
        ref bool visualChanged)
    {
        if (_dragState.IsActive) CancelDrag(null, frameIndex, ref visualChanged);

        UiRuntimeNode? sourceContainer = FindContainingListOrGrid(source);
        string? itemKey = source.RuntimeItemKey ?? source.Source.ItemKey;
        string payloadType = ResolveDragPayloadType(source);

        _dragSelectedKeys.Clear();
        if (sourceContainer is not null && !string.IsNullOrEmpty(itemKey) && sourceContainer.SelectedItemKeys.Contains(itemKey))
        {
            for (int i = 0; i < sourceContainer.SelectedItemKeys.Count; ++i)
                _dragSelectedKeys.Add(sourceContainer.SelectedItemKeys[i]);
        }
        else if (!string.IsNullOrEmpty(itemKey))
        {
            _dragSelectedKeys.Add(itemKey);
        }

        _dragSourceNode = source;
        _dragSourceContainer = sourceContainer;
        _dragSourceTextSnapshot = sourceTextSnapshot;
        _dragTouchId = touchId;
        _dragDataInvalidated = false;
        source.IsDraggingSource = true;

        string previewId = ResolveDragPreviewNodeId(source);
        _dragPreviewNode = !string.IsNullOrEmpty(previewId) ? FindNode(root, previewId) : null;
        if (_dragPreviewNode is not null)
        {
            _dragPreviewNode.IsDragPreviewActive = true;
            _dragPreviewNode.DragPreviewScreenX = screenX;
            _dragPreviewNode.DragPreviewScreenY = screenY;
        }

        _dragState = new UiDragState(
            IsActive: true,
            SourceNodeId: source.Id,
            SourceContainerId: sourceContainer?.Id,
            ItemKey: itemKey,
            PayloadType: payloadType,
            InputDevice: device,
            HoverDropTargetId: null,
            IsHoverTargetValid: false,
            DraggedItemCount: Math.Max(1, _dragSelectedKeys.Count),
            CurrentScreenX: screenX,
            CurrentScreenY: screenY);

        UiRuntimeNode eventHost = source.Source.Events.ContainsKey("dragStart") ? source : (sourceContainer ?? source);
        EmitDirectEvent(eventHost, "dragStart", actions, frameIndex, itemKey: itemKey, value: payloadType);
        visualChanged = true;
    }

    private void UpdateDragPosition(UiRuntimeNode root, UiViewportTransform transform, float screenX, float screenY, ref bool visualChanged)
    {
        if (!_dragState.IsActive) return;
        if (_dragPreviewNode is not null)
        {
            _dragPreviewNode.DragPreviewScreenX = screenX;
            _dragPreviewNode.DragPreviewScreenY = screenY;
        }

        UiRuntimeNode? cand = HitTestDropTarget(transform, screenX, screenY);
        UpdateDragHoverTarget(cand, screenX, screenY, ref visualChanged);
    }

    private void UpdateGamepadDragHover(UiRuntimeNode? focused, ref bool visualChanged)
    {
        if (!_dragState.IsActive) return;
        float sx = focused is not null ? focused.ScreenRect.X + focused.ScreenRect.Width * 0.5f : _dragState.CurrentScreenX;
        float sy = focused is not null ? focused.ScreenRect.Y + focused.ScreenRect.Height * 0.5f : _dragState.CurrentScreenY;
        if (_dragPreviewNode is not null)
        {
            _dragPreviewNode.DragPreviewScreenX = sx;
            _dragPreviewNode.DragPreviewScreenY = sy;
        }
        UpdateDragHoverTarget(focused, sx, sy, ref visualChanged);
    }

    private void UpdateDragHoverTarget(UiRuntimeNode? cand, float screenX, float screenY, ref bool visualChanged)
    {
        bool valid = CanAcceptDrop(cand);
        UiDropHighlightKind nextHl = valid
            ? UiDropHighlightKind.Valid
            : (cand is not null && HasDropAcceptTypes(cand) && !ReferenceEquals(cand, _dragSourceNode) ? UiDropHighlightKind.Invalid : UiDropHighlightKind.None);

        if (!ReferenceEquals(_dragHoverTarget, cand))
        {
            if (_dragHoverTarget is not null) _dragHoverTarget.DropHighlight = UiDropHighlightKind.None;
            _dragHoverTarget = cand;
        }
        if (_dragHoverTarget is not null) _dragHoverTarget.DropHighlight = nextHl;

        _dragState = _dragState with
        {
            HoverDropTargetId = cand?.Id,
            IsHoverTargetValid = valid,
            CurrentScreenX = screenX,
            CurrentScreenY = screenY,
        };
        visualChanged = true;
    }

    private void CompleteDrag(UiRuntimeNode root, UiViewportTransform transform, float screenX, float screenY, UiActionQueue actions, ulong frameIndex, ref bool visualChanged)
    {
        if (!_dragState.IsActive) return;
        UiRuntimeNode? target = HitTestDropTarget(transform, screenX, screenY);
        CommitOrCancelDrag(target, actions, frameIndex, ref visualChanged);
    }

    private void CompleteGamepadDrag(UiRuntimeNode? focusedTarget, UiActionQueue actions, ulong frameIndex, ref bool visualChanged)
    {
        if (!_dragState.IsActive) return;
        UiRuntimeNode? target = focusedTarget is not null && _focusOrder.Contains(focusedTarget) ? focusedTarget : null;
        CommitOrCancelDrag(target, actions, frameIndex, ref visualChanged);
    }

    // Single commit gate across Mouse, Touch, and Gamepad: verifies live source key + valid target or cancels with 0 drops (Spec 0264 R1).
    private void CommitOrCancelDrag(UiRuntimeNode? target, UiActionQueue actions, ulong frameIndex, ref bool visualChanged)
    {
        bool sourceStillValid = !_dragDataInvalidated;
        if (sourceStillValid)
        {
            if (_dragSourceContainer is not null)
            {
                if (!_dragSourceContainer.IsVisible || _dragSourceContainer.IsDisabled)
                    sourceStillValid = false;
                else if (!string.IsNullOrEmpty(_dragState.ItemKey) && _dragSourceContainer.OnVirtualContainsKey is { } containsKey && !containsKey(_dragState.ItemKey))
                    sourceStillValid = false;
            }
            else if (_dragSourceNode is null || !_dragSourceNode.IsVisible || _dragSourceNode.IsDisabled)
            {
                sourceStillValid = false;
            }
            else if (!string.Equals(_dragSourceNode.RuntimeItemKey ?? _dragSourceNode.Source.ItemKey, _dragState.ItemKey, StringComparison.Ordinal))
            {
                sourceStillValid = false;
            }
        }

        if (!sourceStillValid || !CanAcceptDrop(target))
        {
            CancelDrag(actions, frameIndex, ref visualChanged);
            return;
        }

        string? itemKey = _dragState.ItemKey;
        string? dropVal = _dragSelectedKeys.Count > 1 ? string.Join(',', _dragSelectedKeys) : (itemKey ?? _dragState.SourceNodeId);
        ClearDragRuntimeState();
        visualChanged = true;
        EmitDirectEvent(target!, "drop", actions, frameIndex, itemKey: itemKey, value: dropVal);
    }

    private void CancelDrag(UiActionQueue? actions, ulong frameIndex, ref bool visualChanged)
    {
        if (!_dragState.IsActive) return;
        UiRuntimeNode? eventHost = _dragSourceNode is not null && _dragSourceNode.Source.Events.ContainsKey("dragCancel")
            ? _dragSourceNode
            : (_dragSourceContainer ?? _dragSourceNode);
        string? itemKey = _dragState.ItemKey;
        ClearDragRuntimeState();
        visualChanged = true;
        if (actions is not null && eventHost is not null)
            EmitDirectEvent(eventHost, "dragCancel", actions, frameIndex, itemKey: itemKey, value: itemKey);
    }

    private void ClearDragRuntimeState()
    {
        if (_dragSourceNode is not null) _dragSourceNode.IsDraggingSource = false;
        if (_dragHoverTarget is not null) _dragHoverTarget.DropHighlight = UiDropHighlightKind.None;
        if (_dragPreviewNode is not null) _dragPreviewNode.IsDragPreviewActive = false;
        _dragSourceNode = null;
        _dragSourceContainer = null;
        _dragHoverTarget = null;
        _dragPreviewNode = null;
        _dragSourceTextSnapshot = null;
        _dragTouchId = -1;
        _dragDataInvalidated = false;
        _dragSelectedKeys.Clear();
        _dragState = default;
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

    // Opaque sibling Panel surfaces (>= 0.5 effective alpha) occlude behind-panel clicks/drops while translucent tints, transparent containers & interactable=false decorations pass through (Spec 0272 R1).
    private static bool IsOpaqueSurfaceBlocker(UiRuntimeNode node)
    {
        if (node.Parent is null || !node.IsVisible || node.IsTooltipSubtree) return false;
        if (!string.Equals(node.Source.Type, "Panel", StringComparison.Ordinal)) return false;
        if (node.TryGetProp("interactable", out UiPropValue? intr) && intr is not null && intr.Kind == UiPropKind.Bool && !intr.AsBool())
            return false;
        float baseOpacity = node.RuntimeOpacityOverride ?? (float)UiLayoutEngine.GetDouble(node, "opacity", 1.0);
        float opacity = node.AnimOpacity ?? baseOpacity;
        if (opacity < 0.5f) return false;
        float bgAlpha = 0f;
        if (node.RuntimeBackgroundColorOverride is { Kind: UiPropKind.Vec4 } rbg)
            bgAlpha = (float)rbg.AsVec4()[3];
        else if (node.TryGetProp("backgroundColor", out UiPropValue? bg) && bg is not null && bg.Kind == UiPropKind.Vec4)
            bgAlpha = (float)bg.AsVec4()[3];
        return bgAlpha * opacity >= 0.5f;
    }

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
