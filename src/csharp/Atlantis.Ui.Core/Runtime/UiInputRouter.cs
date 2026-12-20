using System;
using System.Collections.Generic;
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
    bool CancelPressed = false);

public readonly record struct UiInputSnapshot(
    float PointerX,
    float PointerY,
    bool LeftDown,
    bool WindowFocused,
    UiNavKeys Nav = default,
    ReadOnlyMemory<UiTouchSample> Touches = default,
    float WheelDeltaY = 0f);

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

    private readonly List<UiRuntimeNode> _paintOrder = new(64);
    private readonly List<UiRuntimeNode> _focusOrder = new(32);
    private readonly List<(string ModalRootId, string? PreviousFocusId)> _modalStack = new(4);
    private readonly (int TouchId, UiRuntimeNode? Node, string? ItemKey, int VirtualIndex)[] _touchCaptures = new (int, UiRuntimeNode?, string?, int)[MaxTouchSlots];
    private readonly TouchScrollSlot[] _touchScrolls = new TouchScrollSlot[MaxTouchSlots];
    private readonly HashSet<string> _emittedActionsThisFrame = new(StringComparer.Ordinal);

    private UiRuntimeNode? _hovered;
    private UiRuntimeNode? _pressed;
    private string? _pressedItemKey;
    private int _pressedVirtualIndex = -1;
    private UiRuntimeNode? _focused;
    private bool _prevLeftDown;

    public string? FocusedNodeId => _focused?.Id;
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
        _modalStack.Add((modalRootNodeId, _focused?.Id));
        ClearFocus();
    }

    public void PopModal(UiRuntimeNode root)
    {
        if (_modalStack.Count == 0) return;
        string? restoreId = _modalStack[^1].PreviousFocusId;
        _modalStack.RemoveAt(_modalStack.Count - 1);
        ClearFocus();
        if (restoreId is not null)
        {
            UiRuntimeNode? prev = FindNode(root, restoreId);
            if (prev is not null && prev.IsVisible && prev.IsFocusable)
                SetFocus(prev);
        }
    }

    public void CancelAllCaptures()
    {
        if (_hovered is not null) { _hovered.IsHovered = false; _hovered = null; }
        if (_pressed is not null) { _pressed.IsPressed = false; _pressed = null; }
        _pressedItemKey = null;
        _pressedVirtualIndex = -1;
        for (int i = 0; i < _touchCaptures.Length; ++i)
        {
            if (_touchCaptures[i].Node is not null) _touchCaptures[i].Node!.IsPressed = false;
            _touchCaptures[i] = default;
            _touchScrolls[i] = default;
        }
        _prevLeftDown = false;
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
        UiRuntimeNode scope = ResolveActiveModalRoot(root);
        _paintOrder.Clear();
        _focusOrder.Clear();
        CollectOrders(scope);
        if (_focused is not null && _focusOrder.Contains(_focused)) return false;
        string? prevKey = _focused?.Source.ItemKey;
        if (!string.IsNullOrEmpty(prevKey))
        {
            foreach (UiRuntimeNode n in _focusOrder)
                if (string.Equals(n.Source.ItemKey, prevKey, StringComparison.Ordinal)) { SetFocus(n); return true; }
        }
        if (_focusOrder.Count > 0) { SetFocus(_focusOrder[0]); return true; }
        if (_focused is not null) { ClearFocus(); return true; }
        return false;
    }

    public bool TrySetFocus(UiRuntimeNode root, string nodeId)
    {
        UiRuntimeNode? target = FindNode(root, nodeId);
        if (target is null || !target.IsVisible || !target.IsFocusable || target.IsDisabled) return false;
        SetFocus(target);
        return true;
    }

    public UiInputResult Route(UiRuntimeNode root, UiViewportTransform transform, in UiInputSnapshot input, UiActionQueue actions, ulong frameIndex, out bool visualChanged)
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

        UiRuntimeNode activeRoot = ResolveActiveModalRoot(root);
        _paintOrder.Clear();
        _focusOrder.Clear();
        CollectOrders(activeRoot);

        // Repair focus if current focused node became hidden/disabled or outside active modal.
        if (_focused is not null && !_focusOrder.Contains(_focused))
        {
            ClearFocus();
            if (_focusOrder.Count > 0) SetFocus(_focusOrder[0]);
            visualChanged = true;
        }

        bool consumedPointer = false;
        bool consumedKeyboard = false;
        string? hitId = null;

        // Multi-touch per-touchId capture and ScrollView touch-drag routing.
        ReadOnlySpan<UiTouchSample> touches = input.Touches.Span;
        for (int ti = 0; ti < touches.Length; ++ti)
        {
            UiTouchSample t = touches[ti];
            if (t.Phase == UiTouchPhase.Began)
            {
                UiRuntimeNode? scrollHost = FindScrollViewAt(transform, t.X, t.Y);
                if (scrollHost is not null)
                    SetTouchScroll(t.Id, scrollHost, t.Y);

                UiRuntimeNode? target = HitTest(transform, t.X, t.Y);
                if (target is not null)
                {
                    hitId ??= target.Id;
                    SetTouchCapture(t.Id, target);
                    target.IsPressed = true;
                    if (target.IsFocusable) SetFocus(target);
                    consumedPointer = true;
                    visualChanged = true;
                }
            }
            else if (t.Phase == UiTouchPhase.Moved)
            {
                if (TryUpdateTouchScroll(t.Id, t.Y, transform, out bool scrolled))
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
                    UiRuntimeNode? releaseHit = HitTest(transform, t.X, t.Y);
                    string? currentKey = captured.RuntimeItemKey ?? captured.Source.ItemKey;
                    if (!didScroll && ReferenceEquals(releaseHit, captured) &&
                        string.Equals(currentKey, capturedKey, StringComparison.Ordinal) &&
                        captured.BoundVirtualIndex == capturedVirt)
                    {
                        hitId ??= captured.Id;
                        DispatchBubbleClick(captured, actions, frameIndex);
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
        UiRuntimeNode? hit = HitTest(transform, input.PointerX, input.PointerY);
        if (hit is not null) hitId ??= hit.Id;

        if (MathF.Abs(input.WheelDeltaY) > 1e-4f && transform.TryScreenToCanvas(input.PointerX, input.PointerY, out _, out _))
        {
            UiRuntimeNode? cand = FindScrollViewAt(transform, input.PointerX, input.PointerY);
            if (cand is not null)
            {
                if (ApplyScrollDelta(cand, -input.WheelDeltaY * 40f))
                    visualChanged = true;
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

        bool justPressed = input.LeftDown && !_prevLeftDown;
        bool justReleased = !input.LeftDown && _prevLeftDown;
        _prevLeftDown = input.LeftDown;

        if (justPressed && hit is not null)
        {
            _pressed = hit;
            _pressedItemKey = hit.RuntimeItemKey ?? hit.Source.ItemKey;
            _pressedVirtualIndex = hit.BoundVirtualIndex;
            _pressed.IsPressed = true;
            if (hit.IsFocusable) SetFocus(hit);
            consumedPointer = true;
            visualChanged = true;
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
                string.Equals(currentKey, prevKey, StringComparison.Ordinal) &&
                prev.BoundVirtualIndex == prevVirt)
                DispatchBubbleClick(prev, actions, frameIndex);
        }
        else if (hit is not null && input.LeftDown)
        {
            consumedPointer = true;
        }

        // Keyboard / gamepad directional focus navigation & cancel/submit.
        UiNavKeys nav = input.Nav;
        if (_focusOrder.Count > 0)
        {
            int curIdx = _focused is not null ? _focusOrder.IndexOf(_focused) : -1;
            if (nav.DownPressed || nav.RightPressed || nav.TabPressed)
            {
                SetFocus(_focusOrder[(curIdx + 1 + _focusOrder.Count) % _focusOrder.Count]);
                consumedKeyboard = true;
                visualChanged = true;
            }
            else if (nav.UpPressed || nav.LeftPressed)
            {
                int next = curIdx <= 0 ? _focusOrder.Count - 1 : curIdx - 1;
                SetFocus(_focusOrder[next]);
                consumedKeyboard = true;
                visualChanged = true;
            }
            if (nav.SubmitPressed && _focused is not null)
            {
                hitId ??= _focused.Id;
                DispatchBubbleClick(_focused, actions, frameIndex);
                consumedKeyboard = true;
            }
        }

        if (nav.CancelPressed)
        {
            if (TryDispatchCancel(activeRoot, actions, frameIndex))
                consumedKeyboard = true;
        }

        // Modal dialogs trap pointer/keyboard input so clicks never bleed through to scene behind.
        if (_modalStack.Count > 0)
        {
            if (justPressed || input.LeftDown) consumedPointer = true;
            if (nav.UpPressed || nav.DownPressed || nav.LeftPressed || nav.RightPressed || nav.TabPressed || nav.SubmitPressed || nav.CancelPressed)
                consumedKeyboard = true;
        }

        return new(consumedPointer, consumedKeyboard, hitId, _focused?.Id);
    }

    private UiRuntimeNode? HitTest(UiViewportTransform transform, float screenX, float screenY)
    {
        if (!transform.TryScreenToCanvas(screenX, screenY, out _, out _)) return null;
        for (int i = _paintOrder.Count - 1; i >= 0; --i)
        {
            UiRuntimeNode n = _paintOrder[i];
            if (n.IsInteractable && n.ClipRect.Contains(screenX, screenY) && n.ScreenRect.Contains(screenX, screenY))
                return n;
        }
        return null;
    }

    private UiRuntimeNode? FindScrollViewAt(UiViewportTransform transform, float screenX, float screenY)
    {
        if (!transform.TryScreenToCanvas(screenX, screenY, out _, out _)) return null;
        for (int i = _paintOrder.Count - 1; i >= 0; --i)
        {
            UiRuntimeNode cand = _paintOrder[i];
            if (!cand.IsVisible || !string.Equals(cand.Source.Type, "ScrollView", StringComparison.Ordinal)) continue;
            if (cand.ClipRect.Contains(screenX, screenY) && cand.ScreenRect.Contains(screenX, screenY))
                return cand;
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

    private void DispatchBubbleClick(UiRuntimeNode target, UiActionQueue actions, ulong frameIndex)
    {
        if (target.IsDisabled || !target.IsInteractable || !target.IsVisible) return;
        string? itemKey = target.RuntimeItemKey ?? target.Source.ItemKey;
        UiRuntimeNode? cur = target;
        while (cur is not null)
        {
            if (cur.Source.Events.TryGetValue("click", out UiEventAction? ev))
            {
                if (_emittedActionsThisFrame.Add(ev.Action))
                    actions.Enqueue(ev.Action, cur.Id, frameIndex, itemKey ?? cur.RuntimeItemKey ?? cur.Source.ItemKey);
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

    private UiRuntimeNode ResolveActiveModalRoot(UiRuntimeNode root)
    {
        if (_modalStack.Count == 0) return root;
        return FindNode(root, _modalStack[^1].ModalRootId) ?? root;
    }

    private void CollectOrders(UiRuntimeNode node)
    {
        if (!node.IsVisible) return;
        _paintOrder.Add(node);
        if (node.IsFocusable) _focusOrder.Add(node);
        foreach (UiRuntimeNode child in node.Children) CollectOrders(child);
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
