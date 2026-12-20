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
    float RequiredHeight);

public sealed record UiViewportProbeResult(
    string Viewport,
    float Width,
    float Height,
    bool HasOverflow,
    bool HasClippedInteractive,
    int FocusableCount,
    IReadOnlyList<UiLayoutNodeReport> Nodes,
    IReadOnlyList<UiDiagnostic> Diagnostics);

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
            int focusableCount = 0;

            CollectProbe(inst.Root, inst.ViewportTransform, fonts, nodeReports, diags, ref hasOverflow, ref hasClippedInteractive, ref focusableCount);
            results.Add(new UiViewportProbeResult(vp.Name, vp.Width, vp.Height, hasOverflow, hasClippedInteractive, focusableCount, nodeReports, diags));
        }
        return results;
    }

    public static UiPreviewDiffResult PreviewTransaction(
        UiAuthoringSession session,
        UiCommitRequest request,
        IReadOnlyList<UiViewportSpec>? viewports = null,
        string locale = "en")
    {
        bool ok = session.TryProposeClone(request, out UiDocument? projected, out UiProposalResult proposal);
        if (!ok || projected is null)
            return new UiPreviewDiffResult(false, proposal.BaseRevision, proposal.ProjectedRevision, proposal.Diff, proposal.MintedRefs, proposal.Diagnostics, Array.Empty<UiViewportProbeResult>());

        IReadOnlyList<UiViewportProbeResult> probes = QueryLayout(projected, session.ProjectCatalog, viewports, locale);
        var allDiags = new List<UiDiagnostic>(proposal.Diagnostics);
        foreach (UiViewportProbeResult p in probes)
            foreach (UiDiagnostic d in p.Diagnostics)
                if (d.Severity == UiDiagnosticSeverity.Error) allDiags.Add(d);

        // Verify locked nodes did not shift screen rect or lose interactivity due to indirect parent/theme edits (Spec 0249 R5).
        if (session.TryRead(request.DocumentId, out UiDocument? baseDoc, out ulong baseRev, out UiLockSet? locks) &&
            baseDoc is not null && locks is not null && locks.All.Count > 0)
        {
            IReadOnlyList<UiViewportProbeResult> baseProbes = QueryLayout(baseDoc, session.ProjectCatalog, viewports, locale);
            for (int vi = 0; vi < Math.Min(baseProbes.Count, probes.Count); ++vi)
            {
                foreach (var kv in locks.All)
                {
                    if (!kv.Value.Contains(UiLockScope.Position) && !kv.Value.Contains(UiLockScope.Subtree)) continue;
                    UiLayoutNodeReport? before = FindReport(baseProbes[vi].Nodes, kv.Key);
                    UiLayoutNodeReport? after = FindReport(probes[vi].Nodes, kv.Key);
                    if (before is null || after is null) continue;
                    bool rectChanged =
                        MathF.Abs(before.ScreenRect.X - after.ScreenRect.X) > 0.5f ||
                        MathF.Abs(before.ScreenRect.Y - after.ScreenRect.Y) > 0.5f ||
                        MathF.Abs(before.ScreenRect.Width - after.ScreenRect.Width) > 0.5f ||
                        MathF.Abs(before.ScreenRect.Height - after.ScreenRect.Height) > 0.5f;
                    if (rectChanged || (before.Focusable && after.Clipped && !before.Clipped))
                    {
                        allDiags.Add(UiDiagnostic.Error(
                            UiErrorCode.LockedTarget,
                            $"Candidate edit indirectly altered locked node '{kv.Key}' on viewport '{probes[vi].Viewport}'.",
                            nodeId: kv.Key, currentRevision: baseRev));
                    }
                }
            }
        }

        bool previewOk = !allDiags.Exists(static d => d.Severity == UiDiagnosticSeverity.Error);
        return new UiPreviewDiffResult(previewOk, proposal.BaseRevision, previewOk ? proposal.ProjectedRevision : proposal.BaseRevision, proposal.Diff, proposal.MintedRefs, allDiags, probes);
    }

    private static UiLayoutNodeReport? FindReport(IReadOnlyList<UiLayoutNodeReport> nodes, string id)
    {
        for (int i = 0; i < nodes.Count; ++i)
            if (string.Equals(nodes[i].Id, id, StringComparison.Ordinal)) return nodes[i];
        return null;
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
        ref int focusableCount)
    {
        bool visible = node.IsVisible;
        bool focusable = visible && node.IsFocusable && !node.IsDisabled;
        if (focusable) focusableCount++;

        bool clipped = false;
        if (visible && node.Parent is not null)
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

        if (clipped && (focusable || node.IsInteractable))
        {
            hasClippedInteractive = true;
            diags.Add(UiDiagnostic.Warning(
                UiErrorCode.PropertyOutOfRange,
                $"Interactive node '{node.Source.Id}' is clipped outside parent or viewport bounds.",
                nodeId: node.Source.Id, property: "size",
                suggestion: "Adjust container height or node size/inset."));
        }

        reports.Add(new UiLayoutNodeReport(
            node.Source.Id, node.Source.Type ?? node.Source.Component?.Specifier ?? "Node",
            node.ScreenRect, node.CanvasRect, visible, focusable, clipped, textOverflow, requiredHeight));

        for (int i = 0; i < node.Children.Count; ++i)
            CollectProbe(node.Children[i], transform, fonts, reports, diags, ref hasOverflow, ref hasClippedInteractive, ref focusableCount);
    }
}
