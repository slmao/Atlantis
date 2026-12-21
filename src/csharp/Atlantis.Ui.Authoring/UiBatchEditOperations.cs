using System;
using System.Collections.Generic;
using System.Linq;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Components;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;

namespace Atlantis.Ui.Authoring;

public enum UiAlignMode : byte
{
    Left = 0,
    CenterX = 1,
    Right = 2,
    Top = 3,
    CenterY = 4,
    Bottom = 5,
}

public enum UiDistributeAxis : byte
{
    Horizontal = 0,
    Vertical = 1,
}

public sealed record UiComponentInstanceMatch(
    string DocumentId,
    string NodeId,
    string Specifier,
    string? Digest,
    int LocalParamCount,
    int PartOverrideCount);

public sealed record UiBatchBuildResult(
    bool Ok,
    IReadOnlyList<UiOperation> Operations,
    IReadOnlyList<UiDiagnostic> Diagnostics,
    string Summary);

// Pure atomic batch-authoring builders compiling multi-select edits into one transaction per document (Spec 0268 R1, ADR 0305).
public static class UiBatchEditOperations
{
    public static UiBatchBuildResult BuildAlign(
        UiDocument doc,
        UiInstance layout,
        UiWidgetCatalog catalog,
        UiLockSet locks,
        IReadOnlyList<string> nodeIds,
        UiAlignMode mode)
    {
        var diags = new List<UiDiagnostic>();
        List<string> targets = DeduplicateIds(nodeIds);
        if (targets.Count < 2)
        {
            diags.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, "Align requires at least 2 selected nodes."));
            return Fail(diags, $"Align {mode}");
        }

        var entries = new List<(UiNode Node, UiRect Rect)>(targets.Count);
        foreach (string id in targets)
        {
            if (!TryValidateLayoutTarget(doc, layout, catalog, locks, id, diags, out UiNode? node, out UiRect rect))
                continue;
            entries.Add((node!, rect));
        }
        if (diags.Count > 0) return Fail(diags, $"Align {mode}");

        float minX = entries.Min(static e => e.Rect.X);
        float maxRight = entries.Max(static e => e.Rect.Right);
        float minY = entries.Min(static e => e.Rect.Y);
        float maxBottom = entries.Max(static e => e.Rect.Bottom);
        float centerX = (minX + maxRight) * 0.5f;
        float centerY = (minY + maxBottom) * 0.5f;

        var ops = new List<UiOperation>(entries.Count);
        foreach (var (node, rect) in entries)
        {
            float dx = mode switch
            {
                UiAlignMode.Left => minX - rect.X,
                UiAlignMode.CenterX => centerX - (rect.X + rect.Width * 0.5f),
                UiAlignMode.Right => maxRight - rect.Right,
                _ => 0f,
            };
            float dy = mode switch
            {
                UiAlignMode.Top => minY - rect.Y,
                UiAlignMode.CenterY => centerY - (rect.Y + rect.Height * 0.5f),
                UiAlignMode.Bottom => maxBottom - rect.Bottom,
                _ => 0f,
            };
            if (MathF.Abs(dx) < 0.01f && MathF.Abs(dy) < 0.01f) continue;
            ops.Add(new UiOperation
            {
                Op = UiOpKind.SetProperty,
                Target = node.Id,
                Property = "inset",
                Value = OffsetInset(node, dx, dy),
            });
        }
        return new(true, ops, diags, $"Batch align {mode} ({entries.Count} nodes)");
    }

    public static UiBatchBuildResult BuildDistribute(
        UiDocument doc,
        UiInstance layout,
        UiWidgetCatalog catalog,
        UiLockSet locks,
        IReadOnlyList<string> nodeIds,
        UiDistributeAxis axis)
    {
        var diags = new List<UiDiagnostic>();
        List<string> targets = DeduplicateIds(nodeIds);
        if (targets.Count < 3)
        {
            diags.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, "Distribute requires at least 3 selected nodes."));
            return Fail(diags, $"Distribute {axis}");
        }

        var entries = new List<(UiNode Node, UiRect Rect)>(targets.Count);
        foreach (string id in targets)
        {
            if (!TryValidateLayoutTarget(doc, layout, catalog, locks, id, diags, out UiNode? node, out UiRect rect))
                continue;
            entries.Add((node!, rect));
        }
        if (diags.Count > 0) return Fail(diags, $"Distribute {axis}");

        entries.Sort((a, b) => axis == UiDistributeAxis.Horizontal
            ? a.Rect.X.CompareTo(b.Rect.X)
            : a.Rect.Y.CompareTo(b.Rect.Y));

        float spanStart = axis == UiDistributeAxis.Horizontal ? entries[0].Rect.X : entries[0].Rect.Y;
        float spanEnd = axis == UiDistributeAxis.Horizontal ? entries[^1].Rect.Right : entries[^1].Rect.Bottom;
        float totalExtent = entries.Sum(e => axis == UiDistributeAxis.Horizontal ? e.Rect.Width : e.Rect.Height);
        float gap = (spanEnd - spanStart - totalExtent) / (entries.Count - 1);

        var ops = new List<UiOperation>(entries.Count);
        float cursor = spanStart;
        for (int i = 0; i < entries.Count; ++i)
        {
            var (node, rect) = entries[i];
            if (i > 0 && i < entries.Count - 1)
            {
                float dx = axis == UiDistributeAxis.Horizontal ? cursor - rect.X : 0f;
                float dy = axis == UiDistributeAxis.Vertical ? cursor - rect.Y : 0f;
                if (MathF.Abs(dx) >= 0.01f || MathF.Abs(dy) >= 0.01f)
                {
                    ops.Add(new UiOperation
                    {
                        Op = UiOpKind.SetProperty,
                        Target = node.Id,
                        Property = "inset",
                        Value = OffsetInset(node, dx, dy),
                    });
                }
            }
            cursor += (axis == UiDistributeAxis.Horizontal ? rect.Width : rect.Height) + gap;
        }
        return new(true, ops, diags, $"Batch distribute {axis} ({entries.Count} nodes)");
    }

    public static UiBatchBuildResult BuildBatchSetProperty(
        UiDocument doc,
        UiLockSet locks,
        IReadOnlyList<string> nodeIds,
        string property,
        UiPropValue value,
        string? partId = null)
    {
        var diags = new List<UiDiagnostic>();
        List<string> targets = DeduplicateIds(nodeIds);
        if (targets.Count == 0 || string.IsNullOrWhiteSpace(property))
        {
            diags.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, "BatchSetProperty requires at least 1 target and a property name."));
            return Fail(diags, $"Batch set {property}");
        }

        var ops = new List<UiOperation>(targets.Count);
        foreach (string rawId in targets)
        {
            SplitPart(rawId, partId, out string nodeId, out string? resolvedPart);
            if (doc.Root.FindNode(nodeId) is null)
            {
                diags.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Node '{nodeId}' not found.", nodeId: rawId));
                continue;
            }
            if (locks.IsLockedForProperty(doc, nodeId, property, out string? lockedBy, resolvedPart))
            {
                diags.Add(UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Node '{rawId}' is locked by '{lockedBy}' for property '{property}'.", nodeId: rawId, property: property));
                continue;
            }
            ops.Add(new UiOperation
            {
                Op = UiOpKind.SetProperty,
                Target = nodeId,
                PartId = resolvedPart,
                Property = property,
                Value = value.DeepClone(),
            });
        }
        return diags.Count > 0 ? Fail(diags, $"Batch set {property}") : new(true, ops, diags, $"Batch set {property} ({ops.Count} targets)");
    }

    public static UiBatchBuildResult BuildBatchClearOverride(
        UiDocument doc,
        UiLockSet locks,
        IReadOnlyList<string> nodeIds,
        string property,
        string? partId = null)
    {
        var diags = new List<UiDiagnostic>();
        List<string> targets = DeduplicateIds(nodeIds);
        if (targets.Count == 0 || string.IsNullOrWhiteSpace(property))
        {
            diags.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, "BatchClearOverride requires at least 1 target and a property name."));
            return Fail(diags, $"Batch reset {property}");
        }

        var ops = new List<UiOperation>(targets.Count);
        foreach (string rawId in targets)
        {
            SplitPart(rawId, partId, out string nodeId, out string? resolvedPart);
            if (doc.Root.FindNode(nodeId) is null)
            {
                diags.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Node '{nodeId}' not found.", nodeId: rawId));
                continue;
            }
            if (locks.IsLockedForProperty(doc, nodeId, property, out string? lockedBy, resolvedPart))
            {
                diags.Add(UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Node '{rawId}' is locked by '{lockedBy}' for property '{property}'.", nodeId: rawId, property: property));
                continue;
            }
            ops.Add(new UiOperation
            {
                Op = UiOpKind.ClearOverride,
                Target = nodeId,
                PartId = resolvedPart,
                Property = property,
            });
        }
        return diags.Count > 0 ? Fail(diags, $"Batch reset {property}") : new(true, ops, diags, $"Batch reset {property} ({ops.Count} targets)");
    }

    public static UiBatchBuildResult BuildBatchBindData(
        UiDocument doc,
        UiLockSet locks,
        IReadOnlyList<string> nodeIds,
        string port,
        string dataSource,
        string? partId = null)
    {
        var diags = new List<UiDiagnostic>();
        List<string> targets = DeduplicateIds(nodeIds);
        if (targets.Count == 0 || string.IsNullOrWhiteSpace(port) || string.IsNullOrWhiteSpace(dataSource))
        {
            diags.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, "BatchBindData requires targets, port, and dataSource."));
            return Fail(diags, $"Batch bind {port}");
        }

        var ops = new List<UiOperation>(targets.Count);
        foreach (string rawId in targets)
        {
            SplitPart(rawId, partId, out string nodeId, out string? resolvedPart);
            if (doc.Root.FindNode(nodeId) is null)
            {
                diags.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Node '{nodeId}' not found.", nodeId: rawId));
                continue;
            }
            if (locks.IsLockedForContent(doc, nodeId, out string? lockedBy))
            {
                diags.Add(UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Node '{rawId}' is locked by '{lockedBy}' for binding '{port}'.", nodeId: rawId, property: port));
                continue;
            }
            string effectivePort = string.IsNullOrEmpty(resolvedPart) || port.Contains('.', StringComparison.Ordinal)
                ? port
                : $"{resolvedPart}.{port}";
            ops.Add(new UiOperation
            {
                Op = UiOpKind.BindData,
                Target = nodeId,
                Port = effectivePort,
                Source = dataSource,
            });
        }
        return diags.Count > 0 ? Fail(diags, $"Batch bind {port}") : new(true, ops, diags, $"Batch bind {port}->{dataSource} ({ops.Count} targets)");
    }

    public static IReadOnlyList<UiComponentInstanceMatch> FindComponentInstances(UiDocument doc, string componentIdOrSpecifier)
    {
        var matches = new List<UiComponentInstanceMatch>();
        if (string.IsNullOrWhiteSpace(componentIdOrSpecifier)) return matches;
        string needle = componentIdOrSpecifier.Trim();
        bool matchExactVersion = needle.Contains('@', StringComparison.Ordinal);
        CollectInstances(doc.Id, doc.Root, needle, matchExactVersion, matches);
        return matches;
    }

    public static UiBatchBuildResult BuildBatchReplaceComponent(
        UiDocument doc,
        UiLockSet locks,
        UiProjectCatalog? catalog,
        IReadOnlyList<string> instanceNodeIds,
        string targetSpecifier,
        string? expectedDigest = null)
    {
        var diags = new List<UiDiagnostic>();
        List<string> targets = DeduplicateIds(instanceNodeIds);
        if (targets.Count == 0 || string.IsNullOrWhiteSpace(targetSpecifier))
        {
            diags.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, "BatchReplaceComponent requires selected component instances and a target specifier."));
            return Fail(diags, $"Batch replace -> {targetSpecifier}");
        }

        string? resolvedDigest = expectedDigest;
        if (string.IsNullOrWhiteSpace(resolvedDigest) && catalog is not null &&
            catalog.Components.TryGet(targetSpecifier, out UiComponentDefinition? targetDef) && targetDef is not null)
        {
            resolvedDigest = targetDef.Digest;
        }

        var ops = new List<UiOperation>(targets.Count);
        foreach (string id in targets)
        {
            UiNode? node = doc.Root.FindNode(id);
            if (node is null)
            {
                diags.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Instance '{id}' not found.", nodeId: id));
                continue;
            }
            if (!node.IsComponentInstance)
            {
                diags.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, $"Node '{id}' is not a component instance.", nodeId: id));
                continue;
            }
            if (locks.IsLockedForStructure(doc, id, out string? lockedBy))
            {
                diags.Add(UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Component instance '{id}' is locked by '{lockedBy}'.", nodeId: id));
                continue;
            }
            ops.Add(new UiOperation
            {
                Op = UiOpKind.UpgradeComponent,
                Target = id,
                Component = targetSpecifier,
                Digest = resolvedDigest,
            });
        }
        return diags.Count > 0
            ? Fail(diags, $"Batch replace -> {targetSpecifier}")
            : new(true, ops, diags, $"Batch replace {ops.Count} instance(s) -> {targetSpecifier}");
    }

    private static bool TryValidateLayoutTarget(
        UiDocument doc, UiInstance layout, UiWidgetCatalog catalog, UiLockSet locks,
        string id, List<UiDiagnostic> diags, out UiNode? node, out UiRect rect)
    {
        node = doc.Root.FindNode(id);
        rect = default;
        if (node is null)
        {
            diags.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Node '{id}' not found for align/distribute.", nodeId: id));
            return false;
        }
        if (locks.IsLockedForProperty(doc, id, "inset", out string? lockedBy))
        {
            diags.Add(UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Node '{id}' is locked by '{lockedBy}' for layout move.", nodeId: id, property: "inset"));
            return false;
        }
        if (doc.Root.TryFindParent(id, out UiNode? parent, out _, out _) && parent is not null &&
            catalog.IsLayoutControlledByParent(parent, "inset"))
        {
            diags.Add(UiDiagnostic.Error(UiErrorCode.LayoutConflict, $"Node '{id}' position is controlled by parent {parent.Type} '{parent.Id}'.", nodeId: id, property: "inset"));
            return false;
        }
        UiRuntimeNode? rt = layout.FindNode(id);
        if (rt is null)
        {
            diags.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Node '{id}' has no resolved layout rect.", nodeId: id));
            return false;
        }
        rect = rt.CanvasRect;
        return true;
    }

    private static UiPropValue OffsetInset(UiNode node, float dx, float dy)
    {
        double rdx = Math.Round(dx, 2);
        double rdy = Math.Round(dy, 2);
        if (node.Props.TryGetValue("inset", out UiPropValue? cur) && cur is not null)
        {
            if (cur.Kind == UiPropKind.Vec4)
            {
                var v = cur.AsVec4();
                return UiPropValue.FromVec4(v[0] + rdx, v[1] + rdy, v[2] - rdx, v[3] - rdy);
            }
            if (cur.Kind == UiPropKind.Vec2)
            {
                var v = cur.AsVec2();
                return UiPropValue.FromVec2(v[0] + rdx, v[1] + rdy);
            }
        }
        return UiPropValue.FromVec2(rdx, rdy);
    }

    private static void CollectInstances(string docId, UiNode node, string needle, bool exact, List<UiComponentInstanceMatch> matches)
    {
        if (node.IsComponentInstance && node.Component is not null)
        {
            bool hit = exact
                ? string.Equals(node.Component.Specifier, needle, StringComparison.Ordinal)
                : string.Equals(node.Component.Specifier.Split('@')[0], needle, StringComparison.Ordinal);
            if (hit)
            {
                int overrideCount = node.Overrides.Values.Sum(static d => d.Count);
                matches.Add(new UiComponentInstanceMatch(docId, node.Id, node.Component.Specifier, node.Component.Digest, node.Props.Count, overrideCount));
            }
        }
        foreach (UiNode child in node.Children) CollectInstances(docId, child, needle, exact, matches);
        foreach (var list in node.Slots.Values)
            foreach (UiNode child in list) CollectInstances(docId, child, needle, exact, matches);
    }

    private static void SplitPart(string rawId, string? explicitPart, out string nodeId, out string? partId)
    {
        if (!string.IsNullOrEmpty(explicitPart))
        {
            nodeId = rawId;
            partId = explicitPart;
            return;
        }
        int slash = rawId.IndexOf('/');
        if (slash > 0 && slash < rawId.Length - 1)
        {
            nodeId = rawId[..slash];
            partId = rawId[(slash + 1)..];
            return;
        }
        nodeId = rawId;
        partId = null;
    }

    private static List<string> DeduplicateIds(IReadOnlyList<string> ids)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>(ids.Count);
        foreach (string id in ids)
            if (!string.IsNullOrWhiteSpace(id) && seen.Add(id)) list.Add(id);
        return list;
    }

    private static UiBatchBuildResult Fail(List<UiDiagnostic> diags, string summary) =>
        new(false, Array.Empty<UiOperation>(), diags, summary);
}
