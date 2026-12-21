using System;
using System.Collections.Generic;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;
using Atlantis.Ui.Core.Text;

namespace Atlantis.Ui.Authoring;

public sealed record UiViewportSpec(string Name, float Width, float Height, SafeAreaInsets SafeArea = default);

public sealed record UiLayoutNodeReport(
    string Id,
    string Type,
    UiRect ScreenRect,
    UiRect CanvasRect,
    bool Visible,
    bool Focusable,
    bool Clipped,
    bool TextOverflow,
    float RequiredHeight,
    UiSizeSource WidthSource = UiSizeSource.Fixed,
    UiSizeSource HeightSource = UiSizeSource.Fixed,
    bool WidthClampedMin = false,
    bool WidthClampedMax = false,
    bool HeightClampedMin = false,
    bool HeightClampedMax = false,
    float EffectiveMinWidth = 0f,
    float EffectiveMaxWidth = 0f,
    float EffectiveMinHeight = 0f,
    float EffectiveMaxHeight = 0f,
    int EffectiveColumns = 0,
    string? ConstraintOwner = null,
    bool HasConflict = false,
    string? Layer = null,
    bool? IsOpen = null,
    bool BlocksBehind = false,
    bool ClickThrough = false);

public sealed record UiViewportProbeResult(
    string Viewport,
    float Width,
    float Height,
    bool HasOverflow,
    bool HasClippedInteractive,
    int FocusableCount,
    IReadOnlyList<UiLayoutNodeReport> Nodes,
    IReadOnlyList<UiDiagnostic> Diagnostics,
    bool HasLayoutConflict = false,
    IReadOnlyList<string>? ActiveBreakpoints = null,
    IReadOnlyList<string>? ActiveOverlayStack = null,
    string? ActiveFocusScope = null);

public sealed record UiPreviewDiffResult(
    bool Ok,
    ulong BaseRevision,
    ulong ProjectedRevision,
    IReadOnlyList<UiDiffEntry> Diff,
    IReadOnlyDictionary<string, string> MintedRefs,
    IReadOnlyList<UiDiagnostic> Diagnostics,
    IReadOnlyList<UiViewportProbeResult> Viewports);

// Dry-run semantic diff and multi-viewport Core layout/overflow probe without advancing session revision.
public static class UiPreviewDiffEngine
{
    public static readonly IReadOnlyList<UiViewportSpec> DefaultViewports = new[]
    {
        new UiViewportSpec("1280x720", 1280f, 720f, SafeAreaInsets.Zero),
        new UiViewportSpec("1920x1080", 1920f, 1080f, SafeAreaInsets.Zero),
        new UiViewportSpec("2340x1080-safe", 2340f, 1080f, new SafeAreaInsets(60f, 0f, 60f, 24f)),
    };

    // Full 4-viewport responsive matrix from Blueprint Chapter 19 & M8.2 (Spec 0258 R4).
    public static readonly IReadOnlyList<UiViewportSpec> ResponsiveViewports = new[]
    {
        new UiViewportSpec("800x600", 800f, 600f, SafeAreaInsets.Zero),
        new UiViewportSpec("1280x720", 1280f, 720f, SafeAreaInsets.Zero),
        new UiViewportSpec("1920x1080", 1920f, 1080f, SafeAreaInsets.Zero),
        new UiViewportSpec("2340x1080-safe", 2340f, 1080f, new SafeAreaInsets(60f, 0f, 60f, 24f)),
    };

    public static IReadOnlyList<UiViewportProbeResult> QueryLayout(
        UiDocument document,
        UiProjectCatalog? catalog = null,
        IReadOnlyList<UiViewportSpec>? viewports = null,
        string locale = "en")
    {
        IReadOnlyList<UiViewportSpec> targets = viewports is { Count: > 0 } ? viewports : DefaultViewports;
        var results = new List<UiViewportProbeResult>(targets.Count);
        UiFontRegistry fonts = catalog is { HasBakedFonts: true } ? catalog.Fonts : new UiFontRegistry();

        foreach (UiViewportSpec vp in targets)
        {
            var data = BuildSampleData(catalog);
            using var inst = new UiInstance(document, fonts: fonts, catalog: catalog, data: data, locale: locale);
            inst.AttachViewport(vp.Width, vp.Height, vp.SafeArea);
            inst.UpdateLayout();

            var nodeReports = new List<UiLayoutNodeReport>();
            var diags = new List<UiDiagnostic>(inst.Diagnostics);
            bool hasOverflow = false;
            bool hasClippedInteractive = false;
            bool hasLayoutConflict = diags.Exists(static d => d.Code == UiErrorCode.LayoutConflict);
            int focusableCount = 0;

            CollectProbe(inst.Root, inst.ViewportTransform, fonts, nodeReports, diags, ref hasOverflow, ref hasClippedInteractive, ref hasLayoutConflict, ref focusableCount);
            string[] activeBps = string.IsNullOrEmpty(inst.ActiveBreakpointSignature)
                ? Array.Empty<string>()
                : inst.ActiveBreakpointSignature.Split(';', StringSplitOptions.RemoveEmptyEntries);
            string[] overlayStack = inst.ActiveOverlayStack.Count > 0 ? new List<string>(inst.ActiveOverlayStack).ToArray() : Array.Empty<string>();
            results.Add(new UiViewportProbeResult(vp.Name, vp.Width, vp.Height, hasOverflow, hasClippedInteractive, focusableCount, nodeReports, diags, hasLayoutConflict, activeBps, overlayStack, inst.ActiveFocusScopeRootId));
        }
        return results;
    }

    public static UiPreviewDiffResult PreviewTransaction(
        UiAuthoringSession session,
        UiCommitRequest request,
        IReadOnlyList<UiViewportSpec>? viewports = null,
        string locale = "en") =>
        PreviewTransactionWithDoc(session, request, viewports, locale, out _);

    internal static UiPreviewDiffResult PreviewTransactionWithDoc(
        UiAuthoringSession session,
        UiCommitRequest request,
        IReadOnlyList<UiViewportSpec>? viewports,
        string locale,
        out UiDocument? projected)
    {
        bool ok = session.TryProposeClone(request, out projected, out UiProposalResult proposal);
        if (!ok || projected is null)
            return new UiPreviewDiffResult(false, proposal.BaseRevision, proposal.ProjectedRevision, proposal.Diff, proposal.MintedRefs, proposal.Diagnostics, Array.Empty<UiViewportProbeResult>());

        IReadOnlyList<UiViewportProbeResult> probes = QueryLayout(projected, session.ProjectCatalog, viewports, locale);
        var allDiags = new List<UiDiagnostic>(proposal.Diagnostics);
        foreach (UiViewportProbeResult p in probes)
            foreach (UiDiagnostic d in p.Diagnostics)
                if (d.Severity == UiDiagnosticSeverity.Error) allDiags.Add(d);

        // Verify locked nodes did not shift, clip, or lose interactive hit/click behavior across viewports (Spec 0252 R2, Spec 0254 R5).
        if (session.TryRead(request.DocumentId, out UiDocument? baseDoc, out ulong baseRev, out UiLockSet? locks) &&
            baseDoc is not null && locks is not null && locks.All.Count > 0)
        {
            ValidateProtectedNodes(baseDoc, projected, locks, session.ProjectCatalog, viewports, locale, baseRev, allDiags);
        }

        bool previewOk = !allDiags.Exists(static d => d.Severity == UiDiagnosticSeverity.Error);
        return new UiPreviewDiffResult(previewOk, proposal.BaseRevision, previewOk ? proposal.ProjectedRevision : proposal.BaseRevision, proposal.Diff, proposal.MintedRefs, allDiags, probes);
    }

    // Shared post-expansion protected-node layout shift (A2) and interactive occlusion (A3) guard used by Commit/Undo/Redo/Preview.
    public static void ValidateProtectedNodes(
        UiDocument baseDoc,
        UiDocument nextDoc,
        UiLockSet activeLocks,
        UiProjectCatalog? catalog,
        IReadOnlyList<UiViewportSpec>? viewports,
        string locale,
        ulong baseRev,
        List<UiDiagnostic> outDiagnostics)
    {
        if (activeLocks.All.Count == 0) return;

        bool anyRelevant = false;
        foreach (var kv in activeLocks.All)
            if (kv.Value.Contains(UiLockScope.Position) || kv.Value.Contains(UiLockScope.Subtree) || kv.Value.Contains(UiLockScope.Content))
            { anyRelevant = true; break; }
        if (!anyRelevant) return;

        IReadOnlyList<UiViewportSpec> targets = viewports is { Count: > 0 } ? viewports : DefaultViewports;
        UiFontRegistry fonts = catalog is { HasBakedFonts: true } ? catalog.Fonts : new UiFontRegistry();

        foreach (UiViewportSpec vp in targets)
        {
            using var beforeInst = new UiInstance(baseDoc, fonts: fonts, catalog: catalog, data: BuildSampleData(catalog), locale: locale);
            beforeInst.AttachViewport(vp.Width, vp.Height, vp.SafeArea);
            beforeInst.UpdateLayout();

            using var afterInst = new UiInstance(nextDoc, fonts: fonts, catalog: catalog, data: BuildSampleData(catalog), locale: locale);
            afterInst.AttachViewport(vp.Width, vp.Height, vp.SafeArea);
            afterInst.UpdateLayout();

            var checkedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var kv in activeLocks.All)
            {
                bool protectPos = kv.Value.Contains(UiLockScope.Position) || kv.Value.Contains(UiLockScope.Subtree);
                bool protectSubtree = kv.Value.Contains(UiLockScope.Subtree);
                bool protectContent = kv.Value.Contains(UiLockScope.Content) || protectSubtree;
                if (!protectPos && !protectContent) continue;

                UiRuntimeNode? beforeRoot = beforeInst.FindNode(kv.Key);
                if (beforeRoot is null) continue;

                var targetsToCheck = new List<UiRuntimeNode>();
                if (protectSubtree) CollectSubtree(beforeRoot, targetsToCheck);
                else targetsToCheck.Add(beforeRoot);

                foreach (UiRuntimeNode beforeNode in targetsToCheck)
                {
                    if (!checkedIds.Add(beforeNode.Id)) continue;
                    UiRuntimeNode? afterNode = afterInst.FindNode(beforeNode.Id);
                    if (afterNode is null)
                    {
                        outDiagnostics.Add(UiDiagnostic.Error(
                            UiErrorCode.LockedTarget,
                            $"Locked node '{beforeNode.Id}' disappeared on viewport '{vp.Name}'.",
                            nodeId: beforeNode.Id, currentRevision: baseRev));
                        continue;
                    }

                    if (protectPos)
                    {
                        bool rectChanged =
                            MathF.Abs(beforeNode.ScreenRect.X - afterNode.ScreenRect.X) > 0.5f ||
                            MathF.Abs(beforeNode.ScreenRect.Y - afterNode.ScreenRect.Y) > 0.5f ||
                            MathF.Abs(beforeNode.ScreenRect.Width - afterNode.ScreenRect.Width) > 0.5f ||
                            MathF.Abs(beforeNode.ScreenRect.Height - afterNode.ScreenRect.Height) > 0.5f;
                        bool beforeClipped = IsClipped(beforeNode, vp.Width, vp.Height);
                        bool afterClipped = IsClipped(afterNode, vp.Width, vp.Height);
                        if (rectChanged || (!beforeClipped && afterClipped))
                        {
                            outDiagnostics.Add(UiDiagnostic.Error(
                                UiErrorCode.LockedTarget,
                                $"Candidate edit indirectly altered locked node '{beforeNode.Id}' on viewport '{vp.Name}'.",
                                nodeId: beforeNode.Id, currentRevision: baseRev));
                            continue;
                        }
                    }

                    // A3: verify interactive locked nodes keep clickable hit region & action (decorative non-interactive layers pass through).
                    if (beforeNode.IsVisible && beforeNode.IsInteractable)
                    {
                        if (!afterNode.IsVisible || !afterNode.IsInteractable)
                        {
                            outDiagnostics.Add(UiDiagnostic.Error(
                                UiErrorCode.LockedTarget,
                                $"Locked interactive node '{beforeNode.Id}' became non-interactive on viewport '{vp.Name}'.",
                                nodeId: beforeNode.Id, currentRevision: baseRev));
                            continue;
                        }
                        if (beforeNode.Source.Events.TryGetValue("click", out UiEventAction? bAct) &&
                            (!afterNode.Source.Events.TryGetValue("click", out UiEventAction? aAct) || !string.Equals(bAct.Action, aAct.Action, StringComparison.Ordinal)))
                        {
                            outDiagnostics.Add(UiDiagnostic.Error(
                                UiErrorCode.LockedTarget,
                                $"Locked interactive node '{beforeNode.Id}' changed click action on viewport '{vp.Name}'.",
                                nodeId: beforeNode.Id, currentRevision: baseRev));
                            continue;
                        }

                        if (TryDetectHitOcclusion(beforeInst, afterInst, beforeNode, out string? occluderId))
                        {
                            outDiagnostics.Add(UiDiagnostic.Error(
                                UiErrorCode.LockedTarget,
                                $"Locked interactive node '{beforeNode.Id}' is occluded by '{occluderId}' on viewport '{vp.Name}'.",
                                nodeId: beforeNode.Id, currentRevision: baseRev));
                        }
                    }
                }
            }
        }
    }

    // Exact 2D axis-aligned partition hit check catching full, corner, narrow-strip, and clip-induced occlusion (Spec 0254 R5).
    private static bool TryDetectHitOcclusion(UiInstance beforeInst, UiInstance afterInst, UiRuntimeNode beforeNode, out string? occluderId)
    {
        occluderId = null;
        UiRect eff = beforeNode.ScreenRect.Intersect(beforeNode.ClipRect);
        if (eff.Width <= 0.5f || eff.Height <= 0.5f) return false;

        var xs = new List<float>(16) { eff.X, eff.Right };
        var ys = new List<float>(16) { eff.Y, eff.Bottom };
        CollectSplitBounds(beforeInst.Root, eff, xs, ys);
        CollectSplitBounds(afterInst.Root, eff, xs, ys);

        xs.Sort();
        ys.Sort();
        List<float> ux = DeduplicateCoords(xs);
        List<float> uy = DeduplicateCoords(ys);

        for (int ix = 0; ix + 1 < ux.Count; ++ix)
        {
            float mx = (ux[ix] + ux[ix + 1]) * 0.5f;
            for (int iy = 0; iy + 1 < uy.Count; ++iy)
            {
                float my = (uy[iy] + uy[iy + 1]) * 0.5f;
                UiRuntimeNode? beforeHit = beforeInst.HitTestInteractive(mx, my);
                if (beforeHit is null || !string.Equals(beforeHit.Id, beforeNode.Id, StringComparison.Ordinal)) continue;
                UiRuntimeNode? afterHit = afterInst.HitTestInteractive(mx, my);
                if (afterHit is null || !string.Equals(afterHit.Id, beforeNode.Id, StringComparison.Ordinal))
                {
                    occluderId = afterHit?.Id ?? afterInst.ActiveFocusScopeRootId ?? "clip";
                    return true;
                }
            }
        }
        return false;
    }

    private static void CollectSplitBounds(UiRuntimeNode node, UiRect target, List<float> xs, List<float> ys)
    {
        if (!node.IsVisible || node.IsTooltipSubtree) return;
        if (node.IsInteractable || node.BlocksBehind)
        {
            UiRect r = node.ScreenRect.Intersect(node.ClipRect).Intersect(target);
            if (r.Width > 0.25f && r.Height > 0.25f)
            {
                xs.Add(r.X);
                xs.Add(r.Right);
                ys.Add(r.Y);
                ys.Add(r.Bottom);
            }
        }
        for (int i = 0; i < node.Children.Count; ++i)
            CollectSplitBounds(node.Children[i], target, xs, ys);
    }

    private static List<float> DeduplicateCoords(List<float> sorted)
    {
        var result = new List<float>(sorted.Count);
        for (int i = 0; i < sorted.Count; ++i)
        {
            if (result.Count == 0 || sorted[i] - result[^1] > 0.5f)
                result.Add(sorted[i]);
        }
        return result;
    }

    private static void CollectSubtree(UiRuntimeNode node, List<UiRuntimeNode> list)
    {
        list.Add(node);
        for (int i = 0; i < node.Children.Count; ++i) CollectSubtree(node.Children[i], list);
    }

    private static bool IsClipped(UiRuntimeNode node, float vpWidth, float vpHeight)
    {
        UiRect sr = node.ScreenRect;
        UiRect cr = node.ClipRect;
        return sr.X < -0.5f || sr.Y < -0.5f || sr.Right > vpWidth + 0.5f || sr.Bottom > vpHeight + 0.5f ||
               sr.X < cr.X - 0.5f || sr.Y < cr.Y - 0.5f || sr.Right > cr.Right + 0.5f || sr.Bottom > cr.Bottom + 0.5f;
    }

    private static UiDataContext BuildSampleData(UiProjectCatalog? catalog)
    {
        var data = new UiDataContext();
        if (catalog is null) return data;
        foreach (var kv in catalog.DataPorts)
        {
            UiCatalogDataPort port = kv.Value;
            UiPortId id = data.RegisterPort(port.Name, port.Kind);
            if (string.IsNullOrEmpty(port.SampleValue)) continue;
            switch (port.Kind)
            {
                case UiPropKind.Int when long.TryParse(port.SampleValue, out long iv): data.SetInt(id, iv); break;
                case UiPropKind.Double when double.TryParse(port.SampleValue, System.Globalization.CultureInfo.InvariantCulture, out double dv): data.SetFloat(id, dv); break;
                case UiPropKind.Bool when bool.TryParse(port.SampleValue, out bool bv): data.SetBool(id, bv); break;
                default: data.SetString(id, port.SampleValue); break;
            }
        }
        return data;
    }

    private static void CollectProbe(
        UiRuntimeNode node,
        UiViewportTransform transform,
        UiFontRegistry fonts,
        List<UiLayoutNodeReport> reports,
        List<UiDiagnostic> diags,
        ref bool hasOverflow,
        ref bool hasClippedInteractive,
        ref bool hasLayoutConflict,
        ref int focusableCount)
    {
        bool visible = node.IsVisible;
        bool focusable = visible && node.IsFocusable && !node.IsDisabled;
        if (focusable) focusableCount++;

        bool clipped = false;
        if (visible && node.Parent is not null && !node.IsOverlayRoot)
        {
            UiRect pr = node.Parent.CanvasRect;
            if (pr.Width > 0.5f && pr.Height > 0.5f &&
                (node.CanvasRect.Right > pr.Right + 0.5f || node.CanvasRect.Bottom > pr.Bottom + 0.5f ||
                 node.CanvasRect.X < pr.X - 0.5f || node.CanvasRect.Y < pr.Y - 0.5f))
                clipped = true;
        }
        if (visible && (node.ScreenRect.Right > transform.ViewportWidth + 0.5f || node.ScreenRect.Bottom > transform.ViewportHeight + 0.5f))
            clipped = true;

        bool textOverflow = false;
        float requiredHeight = node.CanvasRect.Height;
        if (visible && string.Equals(node.Source.Type, "Text", StringComparison.Ordinal))
        {
            string text = node.GetEffectiveText();
            if (!string.IsNullOrEmpty(text))
            {
                float maxAllowedW = node.CanvasRect.Width;
                if (node.Parent is not null && node.Parent.CanvasRect.Width > 0.5f)
                    maxAllowedW = MathF.Min(maxAllowedW, MathF.Max(1f, node.Parent.CanvasRect.Right - node.CanvasRect.X));
                float measuredW = node.TextLayout.Width;
                float measuredH = node.TextLayout.Height;
                requiredHeight = measuredH;
                if (measuredW > maxAllowedW + 0.5f || measuredH > node.CanvasRect.Height + 0.5f || clipped)
                {
                    textOverflow = true;
                    hasOverflow = true;
                    diags.Add(UiDiagnostic.Warning(
                        UiErrorCode.PropertyOutOfRange,
                        $"Text node '{node.Source.Id}' overflows bounds (text {measuredW:F1}x{measuredH:F1} vs rect {node.CanvasRect.Width:F1}x{node.CanvasRect.Height:F1}).",
                        nodeId: node.Source.Id, property: "wrap",
                        suggestion: "Enable wrap='word' and increase height or container size."));
                }
            }
        }

        bool isInteractiveControl = focusable || node.IsInteractable ||
            node.Source.Type is "Button" or "Toggle" or "Slider" or "Dropdown" or "InputField";
        if (clipped && isInteractiveControl)
        {
            hasClippedInteractive = true;
            diags.Add(UiDiagnostic.Warning(
                UiErrorCode.PropertyOutOfRange,
                $"Interactive node '{node.Source.Id}' is clipped outside parent or viewport bounds.",
                nodeId: node.Source.Id, property: "size",
                suggestion: "Adjust container height or node size/inset."));
        }

        UiResolvedLayoutInfo li = node.LayoutInfo;
        if (li.HasConflict) hasLayoutConflict = true;
        string? owner = node.Parent is not null && node.Parent.Source.Type is "Stack" or "List" or "Grid"
            ? $"{node.Parent.Source.Type} ({node.Parent.Id})"
            : null;
        string? layerName = node.IsOverlayWidget || node.EffectiveLayer != UiOverlayLayer.Base
            ? node.EffectiveLayer.ToString().ToLowerInvariant()
            : null;
        bool? isOpen = node.IsOverlayWidget ? node.GetEffectiveOpen() : null;
        bool blocksBehind = visible && node.BlocksBehind;
        reports.Add(new UiLayoutNodeReport(
            node.Source.Id, node.Source.Type ?? node.Source.Component?.Specifier ?? "Node",
            node.ScreenRect, node.CanvasRect, visible, focusable, clipped, textOverflow, requiredHeight,
            li.WidthSource, li.HeightSource,
            li.WidthClampedMin, li.WidthClampedMax, li.HeightClampedMin, li.HeightClampedMax,
            li.EffectiveMinWidth, li.EffectiveMaxWidth, li.EffectiveMinHeight, li.EffectiveMaxHeight,
            li.EffectiveGridColumns, owner, li.HasConflict,
            layerName, isOpen, blocksBehind, node.IsTooltipSubtree));

        for (int i = 0; i < node.Children.Count; ++i)
            CollectProbe(node.Children[i], transform, fonts, reports, diags, ref hasOverflow, ref hasClippedInteractive, ref hasLayoutConflict, ref focusableCount);
    }
}
