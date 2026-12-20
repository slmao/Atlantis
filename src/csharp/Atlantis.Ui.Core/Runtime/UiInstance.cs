using System;
using System.Collections.Generic;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Text;

namespace Atlantis.Ui.Core.Runtime;

// Retained per-viewport UI instance owning independent layout, focus, input, and cached draw batches (Spec 0238 R2).
public sealed class UiInstance : IDisposable
{
    private readonly Dictionary<string, UiRuntimeNode> _nodesById = new(StringComparer.Ordinal);
    private readonly List<UiDiagnostic> _diagnostics = new();
    private readonly UiFontRegistry _fonts;
    private readonly IUiTextureResolver _textures;
    private readonly UiInputRouter _inputRouter = new();
    private readonly UiBatchFrame _cachedBatches = new();

    private UiViewportTransform _transform;
    private bool _layoutDirty = true;
    private bool _visualDirty = true;
    private bool _disposed;

    public UiInstance(UiDocument document, UiFontRegistry? fonts = null, IUiTextureResolver? textures = null)
    {
        Document = document ?? throw new ArgumentNullException(nameof(document));
        _fonts = fonts ?? new UiFontRegistry();
        _textures = textures ?? NullUiTextureResolver.Instance;
        Root = BuildTree(document.Root, null);
        _transform = UiViewportTransform.Create((float)document.Canvas.ReferenceWidth, (float)document.Canvas.ReferenceHeight, SafeAreaInsets.Zero, document.Canvas);
    }

    public UiDocument Document { get; }
    public UiRuntimeNode Root { get; }
    public UiActionQueue Actions { get; } = new();
    public UiViewportTransform ViewportTransform => _transform;
    public IReadOnlyList<UiDiagnostic> Diagnostics => _diagnostics;
    public bool IsDisposed => _disposed;
    public int LayoutRebuildCount { get; private set; }
    public int BatchRebuildCount { get; private set; }
    public string? FocusedNodeId => _inputRouter.FocusedNodeId;
    public int ActiveTouchCaptureCount => _inputRouter.ActiveTouchCaptureCount;

    public void AttachViewport(float width, float height, SafeAreaInsets safeArea = default)
    {
        ThrowIfDisposed();
        if (MathF.Abs(_transform.ViewportWidth - width) < 0.01f &&
            MathF.Abs(_transform.ViewportHeight - height) < 0.01f &&
            _transform.SafeArea == safeArea)
            return;
        _transform = UiViewportTransform.Create(width, height, safeArea, Document.Canvas);
        MarkLayoutDirty(Root);
    }

    public UiRuntimeNode? FindNode(string id) => _nodesById.TryGetValue(id, out UiRuntimeNode? n) ? n : null;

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
        _inputRouter.PopModal(Root);
        _visualDirty = true;
    }

    public void UpdateLayout()
    {
        ThrowIfDisposed();
        if (!_layoutDirty) return;
        _diagnostics.Clear();
        UiLayoutEngine.ComputeLayout(Root, _transform, _fonts, _diagnostics);
        _layoutDirty = false;
        _visualDirty = true;
        LayoutRebuildCount++;
    }

    public UiInputResult ProcessInput(in UiInputSnapshot input, ulong frameIndex)
    {
        ThrowIfDisposed();
        if (_layoutDirty) UpdateLayout();
        UiInputResult result = _inputRouter.Route(Root, _transform, in input, Actions, frameIndex, out bool visChanged);
        if (visChanged) _visualDirty = true;
        return result;
    }

    public UiBatchFrame BuildBatches()
    {
        ThrowIfDisposed();
        if (_layoutDirty) UpdateLayout();
        if (_visualDirty)
        {
            UiBatchBuilder.Build(Root, _transform, _textures, _cachedBatches);
            _visualDirty = false;
            BatchRebuildCount++;
        }
        return _cachedBatches;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _inputRouter.CancelAllCaptures();
        Actions.Clear();
        _diagnostics.Clear();
        _nodesById.Clear();
        _cachedBatches.Clear(0, 0);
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
