using System;
using System.Collections.Generic;
using Atlantis.Ui.Core.Animations;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Components;
using Atlantis.Ui.Core.Controllers;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Text;
using Atlantis.Ui.Core.Themes;

namespace Atlantis.Ui.Core.Runtime;

// Retained per-viewport UI instance owning independent layout, controllers, bindings, focus, input, and cached batches.
public sealed class UiInstance : IDisposable
{
    private readonly Dictionary<string, UiRuntimeNode> _nodesById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UiVirtualGrid> _virtualCollections = new(StringComparer.Ordinal);
    private readonly List<UiDiagnostic> _resolveDiagnostics = new();
    private readonly List<UiDiagnostic> _diagnostics = new();
    private readonly Func<string, UiRuntimeNode?> _findNode;
    private readonly Action<string, bool> _setDisabled;
    private readonly Func<string, string, bool> _focusVirtualKey;
    private readonly Action<UiAnimationCompletedEvent> _onAnimationEnded;
    private readonly Action<UiInputDeviceChangedEvent> _onInputDeviceChanged;
    private readonly Func<string, string, (bool Exists, string? Text)> _resolveVirtualItem;
    private readonly UiFontRegistry _fonts;
    private readonly IUiTextureResolver _textures;
    private readonly UiProjectCatalog? _catalog;
    private readonly UiDataContext _data;
    private readonly UiControllerState _controllers = new();
    private readonly UiAnimationPlayer _animations = new();
    private readonly UiInputRouter _inputRouter = new();
    private readonly UiBatchFrame _cachedBatches = new();

    private UiDocument _resolvedDocument;
    private UiBindingEvaluator _bindings;
    private UiViewportTransform _transform;
    private string _locale;
    private string _activeBreakpointSignature = string.Empty;
    private bool _layoutDirty = true;
    private bool _visualDirty = true;
    private ulong _lastFrameIndex;
    private bool _disposed;

    public UiInstance(
        UiDocument document,
        UiFontRegistry? fonts = null,
        IUiTextureResolver? textures = null,
        UiProjectCatalog? catalog = null,
        UiDataContext? data = null,
        string locale = "en")
    {
        Document = document ?? throw new ArgumentNullException(nameof(document));
        _findNode = FindNode;
        _setDisabled = SetDisabled;
        _focusVirtualKey = TryFocusVirtualKey;
        _onAnimationEnded = RaiseAnimationEnded;
        _onInputDeviceChanged = RaiseInputDeviceChanged;
        _resolveVirtualItem = ResolveVirtualItemSnapshot;
        _fonts = fonts ?? new UiFontRegistry();
        _textures = textures ?? NullUiTextureResolver.Instance;
        _catalog = catalog;
        _data = data ?? new UiDataContext();
        _locale = locale;
        _transform = UiViewportTransform.Create((float)document.Canvas.ReferenceWidth, (float)document.Canvas.ReferenceHeight, SafeAreaInsets.Zero, document.Canvas);
        _resolvedDocument = document;
        Root = new UiRuntimeNode(document.Root, null);
        _bindings = new UiBindingEvaluator(Root, _data, _catalog, _locale, _diagnostics);
        RebuildResolvedTree();
    }

    public UiDocument Document { get; }
    public UiDocument ResolvedDocument => _resolvedDocument;
    public UiRuntimeNode Root { get; private set; }
    public UiDataContext Data => _data;
    public UiControllerState Controllers => _controllers;
    public IReadOnlyDictionary<string, UiPropProvenance> Provenance { get; private set; } = new Dictionary<string, UiPropProvenance>();
    public UiActionQueue Actions { get; } = new();
    public UiViewportTransform ViewportTransform => _transform;
    public string ActiveBreakpointSignature => _activeBreakpointSignature;
    public IReadOnlyList<UiDiagnostic> Diagnostics => _diagnostics;
    public bool IsDisposed => _disposed;
    public int LayoutRebuildCount { get; private set; }
    public int BatchRebuildCount { get; private set; }
    public string? FocusedNodeId => _inputRouter.FocusedNodeId;
    public string? HoveredNodeId => _inputRouter.HoveredNodeId;
    public string? PressedNodeId => _inputRouter.PressedNodeId;
    public int ActiveTouchCaptureCount => _inputRouter.ActiveTouchCaptureCount;
    public int ActiveOverlayCount => _inputRouter.ActiveOverlayCount;
    public IReadOnlyList<string> ActiveOverlayStack => _inputRouter.ActiveOverlayStack;
    public string? ActiveFocusScopeRootId => _inputRouter.ActiveFocusScopeRootId;
    public UiInputDeviceKind ActiveInputDevice => _inputRouter.ActiveInputDevice;
    public UiInputSourceKind LastInputSourceKind => _inputRouter.LastInputSourceKind;
    public string LastInputDeviceName => _inputRouter.LastInputDeviceName;
    internal UiProjectCatalog? Catalog => _catalog;
    public UiDragState DragState => _inputRouter.DragState;
    public IReadOnlyList<string> DraggedItemKeys => _inputRouter.DraggedItemKeys;
    public bool ReducedMotion
    {
        get => _animations.ReducedMotion;
        set => _animations.ReducedMotion = value;
    }

    public event Action<UiAnimationCompletedEvent>? AnimationEnded;
    public event Action<UiInputDeviceChangedEvent>? InputDeviceChanged;

    private void RaiseAnimationEnded(UiAnimationCompletedEvent ev)
    {
        if (!_disposed) AnimationEnded?.Invoke(ev);
    }

    private void RaiseInputDeviceChanged(UiInputDeviceChangedEvent ev)
    {
        if (!_disposed) InputDeviceChanged?.Invoke(ev);
    }

    private (bool Exists, string? Text) ResolveVirtualItemSnapshot(string containerId, string itemKey)
    {
        if (!_virtualCollections.TryGetValue(containerId, out UiVirtualGrid? vg) || !vg.TryGetItemSnapshot(itemKey, out UiCollectionItem? item) || item is null || item.Disabled)
            return (false, null);
        return (true, item.Label);
    }

    internal void AddResolveDiagnostic(UiDiagnostic diagnostic)
    {
        _resolveDiagnostics.Add(diagnostic);
        _diagnostics.Add(diagnostic);
    }

    internal void NotifyCollectionItemsChanged(string containerId)
    {
        if (_inputRouter.NotifyCollectionItemsChanged(containerId, _resolveVirtualItem, Actions, _lastFrameIndex))
            _visualDirty = true;
    }

    public bool CancelActiveDrag()
    {
        ThrowIfDisposed();
        bool cancelled = _inputRouter.CancelActiveDrag(Actions, _lastFrameIndex);
        if (cancelled) _visualDirty = true;
        return cancelled;
    }

    public void SetActiveInputDevice(UiInputDeviceKind device, string? deviceName = null)
    {
        ThrowIfDisposed();
        _inputRouter.SetActiveInputDevice(device, deviceName);
        _visualDirty = true;
    }

    public bool PlayAnimation(string animationName, UiInterruptPolicy? interruptOverride = null)
    {
        ThrowIfDisposed();
        if (_layoutDirty) UpdateLayout();
        bool started = _animations.Play(animationName, _findNode, interruptOverride, Actions, _lastFrameIndex, _onAnimationEnded);
        if (started) _visualDirty = true;
        return started;
    }

    public bool StopAnimation(string animationName, UiInterruptPolicy? interruptOverride = null)
    {
        ThrowIfDisposed();
        bool stopped = _animations.Stop(animationName, interruptOverride, Actions, _lastFrameIndex, _onAnimationEnded);
        if (stopped) _visualDirty = true;
        return stopped;
    }

    public void StopAllAnimations()
    {
        ThrowIfDisposed();
        _animations.StopAll(Actions, _lastFrameIndex, _onAnimationEnded);
        ResetSubtreeAnimationOverrides(Root);
        _visualDirty = true;
    }

    public bool SampleAnimation(string animationName, float timeSeconds)
    {
        ThrowIfDisposed();
        if (_layoutDirty) UpdateLayout();
        bool sampled = _animations.SampleAt(animationName, timeSeconds, _findNode);
        if (sampled) _visualDirty = true;
        return sampled;
    }

    public bool TryGetAnimationDuration(string animationName, out float durationSeconds) =>
        _animations.TryGetDuration(animationName, out durationSeconds);

    public bool TriggerTransition(string transitionName)
    {
        ThrowIfDisposed();
        for (int i = 0; i < Document.Transitions.Count; ++i)
        {
            UiTransitionDefinition tr = Document.Transitions[i];
            if (!string.Equals(tr.Name, transitionName, StringComparison.Ordinal)) continue;
            if (tr.ResetOnReopen) ResetAnimationTargets(tr.Animation);
            return PlayAnimation(tr.Animation, tr.InterruptPolicy);
        }
        return false;
    }

    public bool IsAnimationPlaying(string animationName) => _animations.IsPlaying(animationName);

    public bool AdvanceAnimations(float dtSeconds)
    {
        ThrowIfDisposed();
        bool changed = _animations.Advance(dtSeconds, Actions, _lastFrameIndex, _onAnimationEnded);
        if (changed) _visualDirty = true;
        return changed;
    }

    public void SetScrollOffset(string scrollViewNodeId, float offsetY)
    {
        ThrowIfDisposed();
        if (!_nodesById.TryGetValue(scrollViewNodeId, out UiRuntimeNode? n)) return;
        if (n.OnScrollOffsetChanged is { } cb)
        {
            cb(offsetY);
            return;
        }
        float clamped = Math.Clamp(offsetY, 0f, MathF.Max(0f, n.ContentHeight - n.CanvasRect.Height));
        if (MathF.Abs(clamped - n.ScrollOffsetY) < 0.01f) return;
        n.ScrollOffsetY = clamped;
        MarkLayoutDirty(n);
    }

    public void NotifyExternalVisualChange()
    {
        if (!_disposed) _visualDirty = true;
    }

    public void AttachViewport(float width, float height, SafeAreaInsets safeArea = default)
    {
        ThrowIfDisposed();
        if (MathF.Abs(_transform.ViewportWidth - width) < 0.01f &&
            MathF.Abs(_transform.ViewportHeight - height) < 0.01f &&
            _transform.SafeArea == safeArea)
            return;
        _transform = UiViewportTransform.Create(width, height, safeArea, Document.Canvas);
        string nextBp = ComputeBreakpointSignature(width);
        if (!string.Equals(nextBp, _activeBreakpointSignature, StringComparison.Ordinal))
            RebuildResolvedTree();
        else
            MarkLayoutDirty(Root);
    }

    public bool SetControllerPage(string controllerName, string pageName)
    {
        ThrowIfDisposed();
        string? prevPage = _controllers.GetPage(controllerName);
        if (!_controllers.TrySetPage(controllerName, pageName, _findNode, out bool lc, out bool vc, _setDisabled)) return false;
        if (lc) { MarkLayoutDirty(Root); UpdateLayout(); }
        if (vc) _visualDirty = true;
        if (_inputRouter.EnsureValidFocus(Root)) _visualDirty = true;
        if (!string.Equals(prevPage, pageName, StringComparison.Ordinal))
        {
            if (_animations.StopHiddenTargets(Actions, _lastFrameIndex, _onAnimationEnded)) _visualDirty = true;
            TriggerMatchingTransitions("controller", controllerName, prevPage, pageName);
        }
        return true;
    }

    public void SetLocale(string locale)
    {
        ThrowIfDisposed();
        if (string.Equals(_locale, locale, StringComparison.OrdinalIgnoreCase)) return;
        _locale = locale;
        _bindings.SetLocale(locale);
        bool ld = false;
        _bindings.ApplyStaticLocalization(ref ld);
        if (ld) MarkLayoutDirty(Root);
        SyncBindings();
    }

    public bool SetFocus(string nodeId)
    {
        ThrowIfDisposed();
        if (_layoutDirty) UpdateLayout();
        bool changed = _inputRouter.TrySetFocus(Root, nodeId);
        if (changed) _visualDirty = true;
        return changed;
    }

    // Acquires initial valid focus in the active scope when no control is focused (Spec 0272 R7).
    public bool EnsureInitialFocus()
    {
        ThrowIfDisposed();
        if (_layoutDirty) UpdateLayout();
        bool changed = _inputRouter.EnsureValidFocus(Root);
        if (changed) _visualDirty = true;
        return changed;
    }

    public void SyncBindings()
    {
        ThrowIfDisposed();
        bool ld = false, vd = false;
        _bindings.Evaluate(_data, _controllers, _findNode, ref ld, ref vd, _setDisabled);
        if (ld) MarkLayoutDirty(Root);
        if (vd) _visualDirty = true;
    }

    internal void CancelNodeInteraction(UiRuntimeNode node) => _inputRouter.CancelNodeInteraction(node);
    internal void SetFocusedNodeDirect(UiRuntimeNode? node) { _inputRouter.SetFocusedNodeDirect(node); _visualDirty = true; }
    internal void ClearFocusIfNode(UiRuntimeNode node) { _inputRouter.ClearFocusIfMatches(node); _visualDirty = true; }

    public UiRuntimeNode? FindNode(string id) => _nodesById.TryGetValue(id, out UiRuntimeNode? n) ? n : null;
    public UiVirtualGrid? GetVirtualCollection(string nodeId) => _virtualCollections.TryGetValue(nodeId, out UiVirtualGrid? g) ? g : null;

    public void SetChecked(string nodeId, bool value)
    {
        ThrowIfDisposed();
        if (!_nodesById.TryGetValue(nodeId, out UiRuntimeNode? n)) return;
        if (n.RuntimeBoolOverride == value) return;
        n.RuntimeBoolOverride = value;
        MarkVisualDirty(n);
    }

    public void SetSelectedIndex(string nodeId, int index)
    {
        ThrowIfDisposed();
        if (!_nodesById.TryGetValue(nodeId, out UiRuntimeNode? n)) return;
        if (n.RuntimeIntOverride == index) return;
        n.RuntimeIntOverride = index;
        MarkLayoutDirty(n);
    }

    public void SetSelectedKey(string nodeId, string? itemKey)
    {
        ThrowIfDisposed();
        if (!_nodesById.TryGetValue(nodeId, out UiRuntimeNode? n)) return;
        if (_virtualCollections.TryGetValue(nodeId, out UiVirtualGrid? vg)) vg.SetSelectedKey(itemKey);
        else
        {
            n.SelectedItemKey = itemKey;
            n.SelectedItemKeys.Clear();
            if (!string.IsNullOrEmpty(itemKey)) n.SelectedItemKeys.Add(itemKey);
            MarkVisualDirty(n);
        }
    }

    public IReadOnlyList<string> GetSelectedKeys(string nodeId)
    {
        ThrowIfDisposed();
        if (_virtualCollections.TryGetValue(nodeId, out UiVirtualGrid? vg)) return vg.SelectedItemKeys;
        return _nodesById.TryGetValue(nodeId, out UiRuntimeNode? n) ? n.SelectedItemKeys : Array.Empty<string>();
    }

    public void SetSelectedKeys(string nodeId, IReadOnlyList<string>? itemKeys)
    {
        ThrowIfDisposed();
        if (!_nodesById.TryGetValue(nodeId, out UiRuntimeNode? n)) return;
        if (_virtualCollections.TryGetValue(nodeId, out UiVirtualGrid? vg))
        {
            vg.SetSelectedKeys(itemKeys);
            return;
        }
        n.SelectedItemKeys.Clear();
        if (itemKeys is not null)
        {
            for (int i = 0; i < itemKeys.Count; ++i)
                if (!string.IsNullOrEmpty(itemKeys[i]) && !n.SelectedItemKeys.Contains(itemKeys[i]))
                    n.SelectedItemKeys.Add(itemKeys[i]);
        }
        n.SelectedItemKey = n.SelectedItemKeys.Count > 0 ? n.SelectedItemKeys[^1] : null;
        MarkVisualDirty(n);
    }

    public void SetText(string nodeId, string text)
    {
        ThrowIfDisposed();
        if (!_nodesById.TryGetValue(nodeId, out UiRuntimeNode? n)) return;
        if (string.Equals(n.RuntimeTextOverride, text, StringComparison.Ordinal)) return;
        n.RuntimeTextOverride = text;
        MarkLayoutDirty(n);
    }

    public void SetNumber(string nodeId, double value)
    {
        ThrowIfDisposed();
        if (!_nodesById.TryGetValue(nodeId, out UiRuntimeNode? n)) return;
        if (n.RuntimeNumberOverride.HasValue && Math.Abs(n.RuntimeNumberOverride.Value - value) < 1e-6) return;
        n.RuntimeNumberOverride = value;
        MarkVisualDirty(n);
    }

    public void SetVisible(string nodeId, bool visible)
    {
        ThrowIfDisposed();
        if (!_nodesById.TryGetValue(nodeId, out UiRuntimeNode? n)) return;
        if (n.RuntimeVisibleOverride == visible) return;
        n.RuntimeVisibleOverride = visible;
        MarkLayoutDirty(n);
    }

    public void SetDisabled(string nodeId, bool disabled)
    {
        ThrowIfDisposed();
        if (!_nodesById.TryGetValue(nodeId, out UiRuntimeNode? n)) return;
        if (n.RuntimeDisabledOverride == disabled) return;
        n.RuntimeDisabledOverride = disabled;
        n.IsDisabled = disabled;
        bool defaultInteractive = n.Source.Type is "Button" or "Toggle" or "Slider" or "Dropdown" or "InputField";
        n.IsInteractable = !n.IsTooltipSubtree && !disabled && UiLayoutEngine.GetBool(n, "interactable", defaultInteractive);
        n.IsFocusable = !n.IsTooltipSubtree && !disabled && UiLayoutEngine.GetBool(n, "focusable", defaultInteractive);
        if (disabled) { n.IsDropdownOpen = false; _inputRouter.HandleNodeDisabled(n, Root); }
        MarkVisualDirty(n);
    }

    public void SetColor(string nodeId, float r, float g, float b, float a)
    {
        ThrowIfDisposed();
        if (!_nodesById.TryGetValue(nodeId, out UiRuntimeNode? n)) return;
        var next = UiPropValue.FromVec4(r, g, b, a);
        if (next.Equals(n.RuntimeColorOverride)) return;
        n.RuntimeColorOverride = next;
        MarkVisualDirty(n);
    }

    public void PushModal(string modalNodeId)
    {
        ThrowIfDisposed();
        _inputRouter.PushModal(modalNodeId);
        _visualDirty = true;
    }

    public void PopModal()
    {
        ThrowIfDisposed();
        _inputRouter.PopModal(Root, _focusVirtualKey);
        _visualDirty = true;
    }

    // Opens a Window, Popup, Modal, or Tooltip overlay and enters its focus scope if applicable (Spec 0260 R4, Spec 0262 R2).
    public bool OpenOverlay(string nodeId, string? returnFocusNodeId = null)
    {
        ThrowIfDisposed();
        if (!_nodesById.TryGetValue(nodeId, out UiRuntimeNode? n) || !n.IsOverlayWidget) return false;
        bool wasOpen = n.IsVisible && n.IsOpen;
        ResetSubtreeAnimationOverrides(n);
        n.RuntimeOpenOverride = true;
        n.IsOpen = true;
        n.IsVisible = n.RuntimeVisibleOverride ?? UiLayoutEngine.GetBool(n, "visible", true);
        MarkLayoutDirty(n);
        if (_layoutDirty) UpdateLayoutWithoutOverlaySync();
        bool vis = false;
        _inputRouter.NotifyOverlayOpened(Root, n, returnFocusNodeId, Actions, _lastFrameIndex, ref vis);
        if (!wasOpen) TriggerMatchingTransitions("overlay", nodeId, "closed", "open");
        if (vis) _visualDirty = true;
        return true;
    }

    // Closes a Window, Popup, Modal, or Tooltip overlay, purging captures, interrupting animations cleanly, and restoring focus (Spec 0260 R4, Spec 0262 R2).
    public bool CloseOverlay(string nodeId, bool cancelled = false)
    {
        ThrowIfDisposed();
        if (!_nodesById.TryGetValue(nodeId, out UiRuntimeNode? n) || !n.IsOverlayWidget) return false;
        if (_animations.StopTargetsInSubtree(n, Actions, _lastFrameIndex, _onAnimationEnded)) _visualDirty = true;
        ResetSubtreeAnimationOverrides(n);
        bool vis = false;
        bool closed = _inputRouter.CloseOverlayNode(Root, n, cancelled, Actions, _lastFrameIndex, _focusVirtualKey, ref vis);
        if (closed)
        {
            MarkLayoutDirty(n);
            UpdateLayout();
        }
        return closed;
    }

    private void TriggerMatchingTransitions(string trigger, string source, string? fromState, string toState)
    {
        for (int i = 0; i < Document.Transitions.Count; ++i)
        {
            UiTransitionDefinition tr = Document.Transitions[i];
            if (!tr.Matches(trigger, source, fromState, toState)) continue;
            if (tr.ResetOnReopen) ResetAnimationTargets(tr.Animation);
            PlayAnimation(tr.Animation, tr.InterruptPolicy);
        }
    }

    private void ResetAnimationTargets(string animationName)
    {
        if (!Document.Animations.TryGetValue(animationName, out UiAnimationDefinition? def)) return;
        for (int i = 0; i < def.Tracks.Count; ++i)
            if (_nodesById.TryGetValue(def.Tracks[i].Target, out UiRuntimeNode? node))
                node.ClearAnimationOverrides();
    }

    private static void ResetSubtreeAnimationOverrides(UiRuntimeNode node)
    {
        node.ClearAnimationOverrides();
        for (int i = 0; i < node.Children.Count; ++i)
            ResetSubtreeAnimationOverrides(node.Children[i]);
    }

    // Closes the topmost active overlay on the stack (or topmost open Window if stack is empty) (Spec 0260 R4).
    public bool CloseTopOverlay(bool cancelled = true)
    {
        ThrowIfDisposed();
        if (_inputRouter.ActiveOverlayStack.Count > 0)
        {
            string topId = _inputRouter.ActiveOverlayStack[^1];
            if (_nodesById.TryGetValue(topId, out UiRuntimeNode? top) && top.IsOverlayWidget)
                return CloseOverlay(topId, cancelled);
            PopModal();
            return true;
        }
        UiRuntimeNode? topWin = null;
        foreach (UiRuntimeNode n in _nodesById.Values)
        {
            if (n.IsVisible && string.Equals(n.Source.Type, "Window", StringComparison.Ordinal))
                if (topWin is null || UiBatchBuilder.CompareOverlayOrder(n, topWin) > 0) topWin = n;
        }
        return topWin is not null && CloseOverlay(topWin.Id, cancelled);
    }

    public bool IsOverlayOpen(string nodeId) =>
        _nodesById.TryGetValue(nodeId, out UiRuntimeNode? n) && n.IsOverlayWidget && n.IsVisible && n.IsOpen;

    public bool ShowTooltip(string tooltipNodeId, string? anchorTargetNodeId = null, string? text = null)
    {
        ThrowIfDisposed();
        if (!_nodesById.TryGetValue(tooltipNodeId, out UiRuntimeNode? n) || !string.Equals(n.Source.Type, "Tooltip", StringComparison.Ordinal))
            return false;
        n.RuntimeOpenOverride = true;
        if (anchorTargetNodeId is not null) n.RuntimeAnchorTargetOverride = anchorTargetNodeId;
        if (text is not null) n.RuntimeTextOverride = text;
        MarkLayoutDirty(n);
        return true;
    }

    public bool HideTooltip(string tooltipNodeId)
    {
        ThrowIfDisposed();
        if (!_nodesById.TryGetValue(tooltipNodeId, out UiRuntimeNode? n) || !string.Equals(n.Source.Type, "Tooltip", StringComparison.Ordinal))
            return false;
        if (n.RuntimeOpenOverride == false && !n.IsVisible) return false;
        n.RuntimeOpenOverride = false;
        MarkLayoutDirty(n);
        return true;
    }

    private bool TryFocusVirtualKey(string containerId, string itemKey) =>
        _virtualCollections.TryGetValue(containerId, out UiVirtualGrid? vg) && vg.FocusKey(itemKey);

    public void UpdateLayout()
    {
        ThrowIfDisposed();
        SyncBindings();
        if (!_layoutDirty) return;
        UpdateLayoutWithoutOverlaySync();
        bool vis = false;
        _inputRouter.SyncOverlayScopes(Root, Actions, _lastFrameIndex, _focusVirtualKey, ref vis);
        if (_animations.StopHiddenTargets(Actions, _lastFrameIndex, _onAnimationEnded)) vis = true;
        if (vis) _visualDirty = true;
        _inputRouter.EnsureValidFocus(Root, acquireIfNull: _inputRouter.ActiveOverlayCount > 0);
    }

    private void UpdateLayoutWithoutOverlaySync()
    {
        _diagnostics.Clear();
        for (int i = 0; i < _resolveDiagnostics.Count; ++i) _diagnostics.Add(_resolveDiagnostics[i]);
        UiLayoutEngine.ComputeLayout(Root, _transform, _fonts, _diagnostics, _activeBreakpointSignature);
        SyncVirtualContainers(Root);
        _layoutDirty = false;
        _visualDirty = true;
        LayoutRebuildCount++;
    }

    private static void SyncVirtualContainers(UiRuntimeNode node)
    {
        if (node.OnVirtualLayoutSync is { } sync) sync();
        for (int i = 0; i < node.Children.Count; ++i)
            SyncVirtualContainers(node.Children[i]);
    }

    public UiInputResult ProcessInput(in UiInputSnapshot input, ulong frameIndex)
    {
        ThrowIfDisposed();
        _lastFrameIndex = frameIndex;
        SyncBindings();
        if (_layoutDirty) UpdateLayout();
        UiInputResult result = _inputRouter.Route(Root, _transform, in input, Actions, frameIndex, out bool visChanged, _focusVirtualKey, _onInputDeviceChanged);
        if (_animations.StopHiddenTargets(Actions, frameIndex, _onAnimationEnded)) visChanged = true;
        if (HasDirtyScrollLayout(Root)) _layoutDirty = true;
        if (visChanged) _visualDirty = true;
        return result;
    }

    // Returns the topmost interactable node at screen coordinates respecting z-layers, modal barrier, and Tooltip click-through (Spec 0252/0260).
    public UiRuntimeNode? HitTestInteractive(float screenX, float screenY)
    {
        ThrowIfDisposed();
        if (_layoutDirty) UpdateLayout();
        return _inputRouter.HitTestInteractiveReadOnly(Root, _transform, screenX, screenY);
    }

    private static bool HasDirtyScrollLayout(UiRuntimeNode node)
    {
        if ((node.Dirty & UiDirtyFlags.Layout) != 0 &&
            (node.Source.Type is "Dropdown" or "InputField" or "Window" or "Popup" or "Modal" or "Tooltip" ||
             (!node.IsVirtualManaged && node.Source.Type is "ScrollView" or "List" or "Grid")))
            return true;
        for (int i = 0; i < node.Children.Count; ++i)
            if (HasDirtyScrollLayout(node.Children[i])) return true;
        return false;
    }

    public UiBatchFrame BuildBatches()
    {
        ThrowIfDisposed();
        SyncBindings();
        if (_layoutDirty) UpdateLayout();
        if (_visualDirty)
        {
            UiDragState ds = _inputRouter.DragState;
            var dragVis = new UiDragVisualState(ds.IsActive, ds.CurrentScreenX, ds.CurrentScreenY, ds.DraggedItemCount, ds.IsHoverTargetValid);
            UiBatchBuilder.Build(Root, _transform, _textures, _cachedBatches, _fonts, in dragVis);
            _visualDirty = false;
            BatchRebuildCount++;
        }
        return _cachedBatches;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AnimationEnded = null;
        InputDeviceChanged = null;
        _animations.ClearDefinitions(suppressCallbacks: true);
        _inputRouter.CancelAllCaptures();
        Actions.Clear();
        _resolveDiagnostics.Clear();
        _diagnostics.Clear();
        _nodesById.Clear();
        _virtualCollections.Clear();
        _cachedBatches.Clear(0, 0);
    }

    private void AttachVirtualCollectionsRecursive(UiRuntimeNode node)
    {
        if (node.Source.Type is "List" or "Grid")
        {
            bool hasDataSource = node.Source.Bindings.ContainsKey("items") ||
                                 node.Source.Bindings.ContainsKey("dataSource") ||
                                 (node.Source.Props.TryGetValue("dataSource", out UiPropValue? ds) && ds.Kind == UiPropKind.String && !string.IsNullOrWhiteSpace(ds.AsString()));
            if (hasDataSource)
            {
                _virtualCollections[node.Id] = new UiVirtualGrid(this, node, _fonts);
                return;
            }
        }
        for (int i = 0; i < node.Children.Count; ++i)
            AttachVirtualCollectionsRecursive(node.Children[i]);
    }

    private void RebuildResolvedTree()
    {
        // Snapshot focus, controller pages, overlays, and virtual collection state across breakpoint rebuilds (Spec 0258 R2, Spec 0264 R2, Spec 0272 R3).
        string? prevFocusedId = _inputRouter.FocusedNodeId;
        bool prevFocusedWasVirtual = false;
        Dictionary<string, string>? prevControllerPages = _controllers.ActivePages.Count > 0 ? _controllers.SnapshotActivePages() : null;
        List<UiInputRouter.OverlayStackSnapshotEntry>? prevOverlayStack = _inputRouter.SnapshotOverlayStack();
        List<(string Id, bool? OpenOverride, ulong OpenSequence, string? AnchorTarget, string? TooltipText)>? prevOverlayStates = null;
        Dictionary<string, string>? prevOverlayCancelActions = null;
        foreach (UiRuntimeNode n in _nodesById.Values)
        {
            if (!n.IsOverlayWidget) continue;
            if (n.Source.Events.TryGetValue("cancel", out UiEventAction? cev) && !string.IsNullOrEmpty(cev.Action))
                (prevOverlayCancelActions ??= new Dictionary<string, string>(StringComparer.Ordinal))[n.Id] = cev.Action;
            if (n.RuntimeOpenOverride.HasValue || n.OpenSequence > 0 || n.RuntimeAnchorTargetOverride is not null)
            {
                string? tipText = string.Equals(n.Source.Type, "Tooltip", StringComparison.Ordinal) ? n.RuntimeTextOverride : null;
                (prevOverlayStates ??= new()).Add((n.Id, n.RuntimeOpenOverride, n.OpenSequence, n.RuntimeAnchorTargetOverride, tipText));
            }
        }

        List<(string Id, IReadOnlyList<UiCollectionItem> Items, string? SelectedKey, string[]? SelectedKeys, string? FocusedKey, float ScrollY)>? prevVirtualState = null;
        if (_virtualCollections.Count > 0)
        {
            prevVirtualState = new List<(string, IReadOnlyList<UiCollectionItem>, string?, string[]?, string?, float)>(_virtualCollections.Count);
            foreach (var kv in _virtualCollections)
            {
                if (prevFocusedId is not null && prevFocusedId.StartsWith(kv.Key + "/", StringComparison.Ordinal))
                    prevFocusedWasVirtual = true;
                string[]? selSnapshot = kv.Value.SelectedItemKeys.Count > 0 ? new string[kv.Value.SelectedItemKeys.Count] : null;
                if (selSnapshot is not null)
                    for (int i = 0; i < selSnapshot.Length; ++i) selSnapshot[i] = kv.Value.SelectedItemKeys[i];
                prevVirtualState.Add((kv.Key, kv.Value.CurrentItems, kv.Value.SelectedItemKey, selSnapshot, kv.Value.FocusedItemKey, kv.Value.ScrollOffsetY));
            }
        }

        _inputRouter.CancelAllCaptures();
        _inputRouter.SetFocusedNodeDirect(null);

        _activeBreakpointSignature = ComputeBreakpointSignature(_transform.ViewportWidth);
        _resolveDiagnostics.Clear();
        _diagnostics.Clear();
        UiResolvedDocument resolved = UiComponentResolver.Resolve(Document, _catalog?.Components, _catalog?.Themes, _transform.ViewportWidth);
        _resolvedDocument = resolved.Resolved;
        Provenance = resolved.Provenance;
        _resolveDiagnostics.AddRange(resolved.Diagnostics);

        _nodesById.Clear();
        _virtualCollections.Clear();
        Root = BuildTree(_resolvedDocument.Root, null);
        AttachVirtualCollectionsRecursive(Root);

        _controllers.Clear();
        foreach (UiControllerDefinition ctrl in resolved.EffectiveControllers)
            _controllers.Register(ctrl);
        _controllers.RestoreActivePages(prevControllerPages);
        _controllers.ApplyAll(_findNode, out _, out _, _setDisabled);

        if (prevOverlayStates is not null)
        {
            for (int i = 0; i < prevOverlayStates.Count; ++i)
            {
                var ov = prevOverlayStates[i];
                if (!_nodesById.TryGetValue(ov.Id, out UiRuntimeNode? nextOv) || !nextOv.IsOverlayWidget) continue;
                nextOv.RuntimeOpenOverride = ov.OpenOverride;
                nextOv.OpenSequence = ov.OpenSequence;
                nextOv.RuntimeAnchorTargetOverride = ov.AnchorTarget;
                if (ov.TooltipText is not null && string.Equals(nextOv.Source.Type, "Tooltip", StringComparison.Ordinal))
                    nextOv.RuntimeTextOverride = ov.TooltipText;
            }
        }

        bool overlayVis = false;
        _inputRouter.RestoreOverlayStack(Root, prevOverlayStack, prevOverlayCancelActions, Actions, _lastFrameIndex, ref overlayVis);

        _animations.ClearDefinitions();
        foreach (UiAnimationDefinition anim in Document.Animations.Values)
            _animations.Register(anim);

        _bindings = new UiBindingEvaluator(Root, _data, _catalog, _locale, _resolveDiagnostics);
        _diagnostics.AddRange(_resolveDiagnostics);
        bool ld = false;
        _bindings.ApplyStaticLocalization(ref ld);
        _layoutDirty = true;
        _visualDirty = true;

        bool hasStateToRestore = prevVirtualState is not null || prevFocusedId is not null || prevOverlayStack is not null || prevOverlayStates is not null;
        if (hasStateToRestore)
        {
            // Sync live UiDataContext bindings before imperative prevItems fallback so bound-empty collections never resurrect stale rows (Spec 0272 R3).
            SyncBindings();
            UpdateLayoutWithoutOverlaySync();
            bool syncVis = false;
            _inputRouter.SyncOverlayScopes(Root, Actions, _lastFrameIndex, _focusVirtualKey, ref syncVis);
            if (syncVis || overlayVis) _visualDirty = true;

            bool restoredVirtualFocus = false;
            bool virtualFocusTargetEmptied = false;
            if (prevVirtualState is not null)
            {
                foreach (var (vgId, prevItems, selKey, selKeys, focKey, scrollY) in prevVirtualState)
                {
                    if (!_virtualCollections.TryGetValue(vgId, out UiVirtualGrid? vg)) continue;
                    if (!vg.HasBoundItems && vg.ItemCount == 0 && prevItems.Count > 0)
                        vg.SetItems(prevItems);
                    if (vg.ItemCount == 0)
                    {
                        if (prevFocusedWasVirtual && prevFocusedId is not null && prevFocusedId.StartsWith(vgId + "/", StringComparison.Ordinal))
                            virtualFocusTargetEmptied = true;
                        continue;
                    }
                    if (selKeys is { Length: > 0 }) vg.SetSelectedKeys(selKeys);
                    else if (selKey is not null) vg.SetSelectedKey(selKey);
                    if (scrollY > 0f) vg.SetScrollOffset(scrollY);
                    if (focKey is not null && vg.FocusKey(focKey)) restoredVirtualFocus = true;
                }
            }

            if (restoredVirtualFocus)
            {
                if (_inputRouter.ActiveOverlayCount > 0)
                    _inputRouter.EnsureValidFocus(Root);
            }
            else if (_inputRouter.ActiveOverlayCount > 0)
            {
                if (prevFocusedId is null || !_inputRouter.TrySetFocus(Root, prevFocusedId))
                    _inputRouter.EnsureValidFocus(Root);
            }
            else if (virtualFocusTargetEmptied)
            {
                _inputRouter.SetFocusedNodeDirect(null);
            }
            else if (prevFocusedId is not null)
            {
                if (!_inputRouter.TrySetFocus(Root, prevFocusedId))
                    _inputRouter.EnsureValidFocus(Root);
            }
        }
    }

    private string ComputeBreakpointSignature(float width)
    {
        if (Document.Breakpoints.Count == 0) return string.Empty;
        string sig = string.Empty;
        for (int i = 0; i < Document.Breakpoints.Count; ++i)
            if (Document.Breakpoints[i].Matches(width)) sig += Document.Breakpoints[i].Id + ";";
        return sig;
    }

    private UiRuntimeNode BuildTree(UiNode src, UiRuntimeNode? parent)
    {
        var rn = new UiRuntimeNode(src, parent);
        _nodesById[src.Id] = rn;
        foreach (UiNode child in src.Children)
            rn.Children.Add(BuildTree(child, rn));
        foreach (var slot in src.Slots.Values)
            foreach (UiNode child in slot)
                rn.Children.Add(BuildTree(child, rn));
        return rn;
    }

    private void MarkLayoutDirty(UiRuntimeNode node)
    {
        _layoutDirty = true;
        _visualDirty = true;
        UiRuntimeNode? cur = node;
        while (cur is not null)
        {
            cur.Dirty |= UiDirtyFlags.Layout | UiDirtyFlags.Visual;
            cur = cur.Parent;
        }
    }

    private void MarkVisualDirty(UiRuntimeNode node)
    {
        _visualDirty = true;
        node.Dirty |= UiDirtyFlags.Visual;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(UiInstance));
    }
}
