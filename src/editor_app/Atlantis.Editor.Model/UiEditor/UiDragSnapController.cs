using System;
using System.Collections.Generic;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Components;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;

namespace Atlantis.Editor.Model.UiEditor;

public readonly record struct UiSnapGuide(bool Vertical, float Position, float SpanStart, float SpanEnd, string Label);

public sealed record UiDragPreviewState(
    string NodeId,
    UiRect PreviewCanvasRect,
    UiPropValue ProposedInset,
    string ConstraintSummary,
    IReadOnlyList<UiSnapGuide> Guides);

// Manages single-gesture canvas drag previews, 8px edge/center snapping, and 1-drag=1-tx commit ops.
public sealed class UiDragSnapController
{
    public const float DefaultSnapThreshold = 8.0f;

    private string? _nodeId;
    private string? _commitTargetId;
    private string? _commitPartId;
    private ulong _baseRevision;
    private string _anchor = "topLeft";
    private float _startCanvasX;
    private float _startCanvasY;
    private UiRect _startRect;
    private UiRect _parentRect;
    private UiPropValue _startInset = UiPropValue.FromVec2(0, 0);
    private bool _useVec4Inset;
    private List<(string Id, UiRect Rect)> _siblingRects = new();
    private UiDragPreviewState? _current;

    public bool IsDragging => _nodeId is not null;
    public ulong BaseRevision => _baseRevision;
    public UiDragPreviewState? Current => _current;

    public bool TryBeginDrag(
        UiDocument document,
        UiInstance instance,
        UiWidgetCatalog catalog,
        UiLockSet locks,
        string nodeId,
        float pointerScreenX,
        float pointerScreenY,
        out string? refusalReason,
        ulong baseRevision = 0,
        UiComponentRegistry? components = null)
    {
        Cancel();
        refusalReason = null;

        UiRuntimeNode? runtime = instance.FindNode(nodeId);
        if (runtime is null || runtime.Parent is null)
        {
            refusalReason = "Cannot drag root or missing node.";
            return false;
        }

        IReadOnlyDictionary<string, UiPropValue> effectiveProps;
        string commitTargetId;
        string? commitPartId = null;

        UiNode? authored = document.Root.FindNode(nodeId);
        if (authored is not null)
        {
            commitTargetId = nodeId;
            if (locks.IsLockedForProperty(document, nodeId, "inset", out _))
            {
                refusalReason = $"Node '{nodeId}' position is locked.";
                return false;
            }
            UiNode? authoredParent = FindParent(document.Root, nodeId);
            if (authoredParent is not null && catalog.IsLayoutControlledByParent(authoredParent, "inset"))
            {
                refusalReason = $"Position of '{nodeId}' is controlled by parent Stack '{authoredParent.Id}'.";
                return false;
            }
            effectiveProps = authored.Props;
        }
        else if (UiComponentResolver.TryResolveExpandedPart(document, components, nodeId, out UiExpandedPartTarget? part) && part is not null)
        {
            // Map expanded component part ("<instance>/<part>") back to instance override commit (Spec 0252 R3).
            commitTargetId = part.InstanceNode.Id;
            commitPartId = part.PartId;
            if (locks.IsLockedForProperty(document, commitTargetId, "inset", out _, commitPartId))
            {
                refusalReason = $"Part '{nodeId}' position is locked.";
                return false;
            }
            if (part.ExpandedParent is not null && catalog.IsLayoutControlledByParent(part.ExpandedParent, "inset"))
            {
                refusalReason = $"Position of '{nodeId}' is controlled by parent '{part.ExpandedParent.Type}' '{part.ExpandedParent.Id}'.";
                return false;
            }
            effectiveProps = part.EffectiveProps;
        }
        else
        {
            refusalReason = "Cannot drag root or missing node.";
            return false;
        }

        UnclampedScreenToCanvas(instance.ViewportTransform, pointerScreenX, pointerScreenY, out _startCanvasX, out _startCanvasY);
        _nodeId = nodeId;
        _commitTargetId = commitTargetId;
        _commitPartId = commitPartId;
        _baseRevision = baseRevision;
        _anchor = effectiveProps.TryGetValue("anchor", out UiPropValue? a) && a.Kind == UiPropKind.String
            ? a.AsString()
            : "topLeft";
        _startRect = runtime.CanvasRect;
        _parentRect = runtime.Parent.CanvasRect;
        _startInset = effectiveProps.TryGetValue("inset", out UiPropValue? ins) ? ins : UiPropValue.FromVec2(0, 0);
        _useVec4Inset = _startInset.Kind == UiPropKind.Vec4;

        _siblingRects.Clear();
        foreach (UiRuntimeNode sib in runtime.Parent.Children)
            if (!string.Equals(sib.Id, nodeId, StringComparison.Ordinal) && sib.IsVisible)
                _siblingRects.Add((sib.Id, sib.CanvasRect));

        string scopeLabel = commitPartId is null ? "local inset" : $"{commitTargetId}.{commitPartId} override";
        _current = new UiDragPreviewState(
            nodeId,
            _startRect,
            _startInset,
            $"anchor={_anchor} ({scopeLabel})",
            Array.Empty<UiSnapGuide>());
        return true;
    }

    public UiDragPreviewState? UpdateDrag(
        UiViewportTransform transform,
        float pointerScreenX,
        float pointerScreenY,
        bool snapEnabled,
        float snapThreshold = DefaultSnapThreshold)
    {
        if (_nodeId is null) return null;
        UnclampedScreenToCanvas(transform, pointerScreenX, pointerScreenY, out float cx, out float cy);
        float dx = cx - _startCanvasX;
        float dy = cy - _startCanvasY;

        float x = _startRect.X + dx;
        float y = _startRect.Y + dy;
        float w = _startRect.Width;
        float h = _startRect.Height;
        var guides = new List<UiSnapGuide>();

        if (snapEnabled)
        {
            x = SnapAxis(x, w, y, y + h, vertical: true, transform, snapThreshold, guides);
            y = SnapAxis(y, h, x, x + w, vertical: false, transform, snapThreshold, guides);
        }

        float finalDx = MathF.Round(x - _startRect.X);
        float finalDy = MathF.Round(y - _startRect.Y);
        UiRect previewRect = new(_startRect.X + finalDx, _startRect.Y + finalDy, w, h);
        UiPropValue proposedInset = ComputeInset(_anchor, _startInset, _useVec4Inset, finalDx, finalDy);
        ReadOnlySpan<double> v = proposedInset.Kind == UiPropKind.Vec4 ? proposedInset.AsVec4() : proposedInset.AsVec2();
        string summary = $"anchor={_anchor} inset=[{v[0]:0},{v[1]:0}]";

        _current = new UiDragPreviewState(_nodeId, previewRect, proposedInset, summary, guides);
        return _current;
    }

    public IReadOnlyList<UiOperation> BuildCommitOperations()
    {
        if (_nodeId is null || _commitTargetId is null || _current is null) return Array.Empty<UiOperation>();
        if (_current.ProposedInset.Equals(_startInset)) return Array.Empty<UiOperation>();
        return new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = _commitTargetId, PartId = _commitPartId, Property = "inset", Value = _current.ProposedInset } };
    }

    public void Cancel()
    {
        _nodeId = null;
        _commitTargetId = null;
        _commitPartId = null;
        _current = null;
        _siblingRects.Clear();
    }

    private float SnapAxis(
        float pos, float size, float crossMin, float crossMax, bool vertical,
        UiViewportTransform transform, float threshold, List<UiSnapGuide> guides)
    {
        float bestDelta = threshold + 1f;
        float snapped = pos;
        UiSnapGuide? bestGuide = null;

        float refSpan = vertical ? transform.ReferenceWidth : transform.ReferenceHeight;
        float crossRef = vertical ? transform.ReferenceHeight : transform.ReferenceWidth;

        void Consider(float target, float candidateEdge, float gStart, float gEnd, string label)
        {
            float d = target - candidateEdge;
            if (MathF.Abs(d) < MathF.Abs(bestDelta) && MathF.Abs(d) <= threshold)
            {
                bestDelta = d;
                snapped = pos + d;
                bestGuide = new UiSnapGuide(vertical, target, MathF.Min(crossMin, gStart), MathF.Max(crossMax, gEnd), label);
            }
        }

        // Canvas edges and center axis.
        Consider(0f, pos, 0f, crossRef, "canvas.min");
        Consider(refSpan * 0.5f, pos + size * 0.5f, 0f, crossRef, "canvas.center");
        Consider(refSpan, pos + size, 0f, crossRef, "canvas.max");

        // Parent container edges and center.
        float pMin = vertical ? _parentRect.X : _parentRect.Y;
        float pMax = vertical ? _parentRect.Right : _parentRect.Bottom;
        float pCrossMin = vertical ? _parentRect.Y : _parentRect.X;
        float pCrossMax = vertical ? _parentRect.Bottom : _parentRect.Right;
        Consider(pMin, pos, pCrossMin, pCrossMax, "parent.min");
        Consider((pMin + pMax) * 0.5f, pos + size * 0.5f, pCrossMin, pCrossMax, "parent.center");
        Consider(pMax, pos + size, pCrossMin, pCrossMax, "parent.max");

        // Sibling edges and centers.
        foreach (var (sibId, r) in _siblingRects)
        {
            float sMin = vertical ? r.X : r.Y;
            float sMax = vertical ? r.Right : r.Bottom;
            float sCrossMin = vertical ? r.Y : r.X;
            float sCrossMax = vertical ? r.Bottom : r.Right;
            Consider(sMin, pos, sCrossMin, sCrossMax, $"{sibId}.min");
            Consider(sMax, pos + size, sCrossMin, sCrossMax, $"{sibId}.max");
            Consider((sMin + sMax) * 0.5f, pos + size * 0.5f, sCrossMin, sCrossMax, $"{sibId}.center");
        }

        if (bestGuide.HasValue) guides.Add(bestGuide.Value);
        return snapped;
    }

    private static void UnclampedScreenToCanvas(UiViewportTransform transform, float sx, float sy, out float cx, out float cy)
    {
        cx = transform.ScaleX > 0f ? (sx - transform.ContentRect.X) / transform.ScaleX : 0f;
        cy = transform.ScaleY > 0f ? (sy - transform.ContentRect.Y) / transform.ScaleY : 0f;
    }

    private static UiPropValue ComputeInset(string anchor, UiPropValue start, bool vec4, float dx, float dy)
    {
        ReadOnlySpan<double> s = vec4 ? start.AsVec4() : start.AsVec2();
        double sx = s[0];
        double sy = s[1];
        double nx = anchor is "topRight" or "centerRight" or "bottomRight" or "stretchRight" ? sx - dx : sx + dx;
        double ny = anchor is "bottomLeft" or "bottomCenter" or "bottomRight" or "stretchBottom" ? sy - dy : sy + dy;
        if (vec4)
        {
            double sr = anchor is "stretch" or "stretchTop" or "stretchBottom" or "stretchCenterX" ? s[2] - dx : s[2];
            double sb = anchor is "stretch" or "stretchLeft" or "stretchRight" or "stretchCenterY" ? s[3] - dy : s[3];
            return UiPropValue.FromVec4(nx, ny, sr, sb);
        }
        return UiPropValue.FromVec2(nx, ny);
    }

    private static UiNode? FindParent(UiNode current, string childId)
    {
        foreach (UiNode child in current.Children)
        {
            if (string.Equals(child.Id, childId, StringComparison.Ordinal)) return current;
            UiNode? found = FindParent(child, childId);
            if (found is not null) return found;
        }
        foreach (var kv in current.Slots)
        {
            foreach (UiNode child in kv.Value)
            {
                if (string.Equals(child.Id, childId, StringComparison.Ordinal)) return current;
                UiNode? found = FindParent(child, childId);
                if (found is not null) return found;
            }
        }
        return null;
    }
}
