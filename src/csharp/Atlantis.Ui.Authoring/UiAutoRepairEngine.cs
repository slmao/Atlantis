using System;
using System.Collections.Generic;
using System.Linq;
using Atlantis.Ui.Core;

namespace Atlantis.Ui.Authoring;

public sealed record UiEditGrant(
    UiEditScope? Scope = null,
    int MaxAttempts = 4,
    int MaxOperations = 16,
    bool AutoCommit = true);

public sealed record UiAutoRepairResult(
    bool Ok,
    bool Committed,
    int AttemptsUsed,
    ulong Revision,
    UiCommitReceipt? Receipt,
    UiPreviewDiffResult Preview,
    IReadOnlyList<string> AppliedRepairs,
    IReadOnlyList<UiDiagnostic> Diagnostics);

// Bounded deterministic dry-run -> diagnose -> repair -> verify loop respecting locks, scope, and budgets.
public static class UiAutoRepairEngine
{
    public static UiAutoRepairResult ValidateAndRepair(
        UiAuthoringSession session,
        UiCommitRequest request,
        UiEditGrant? grant = null,
        IReadOnlyList<UiViewportSpec>? viewports = null,
        string locale = "en")
    {
        UiEditGrant g = grant ?? new UiEditGrant(request.Scope);
        UiEditScope? effectiveScope = g.Scope ?? request.Scope;
        int maxAttempts = Math.Clamp(g.MaxAttempts, 1, 4);
        int maxOps = Math.Clamp(g.MaxOperations, 1, 64);

        if (!session.TryRead(request.DocumentId, out UiDocument? baseDoc, out ulong currentRev, out UiLockSet? locks) || baseDoc is null || locks is null)
        {
            var err = new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"Document '{request.DocumentId}' is not open.") };
            return new(false, false, 0, 0, null, new(false, 0, 0, Array.Empty<UiDiffEntry>(), new Dictionary<string, string>(), err, Array.Empty<UiViewportProbeResult>()), Array.Empty<string>(), err);
        }

        if (request.Operations.Count > maxOps)
        {
            var err = new[] { UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Operation count {request.Operations.Count} exceeds grant MaxOperations={maxOps}.", currentRevision: currentRev) };
            return new(false, false, 0, currentRev, null, new(false, currentRev, currentRev, Array.Empty<UiDiffEntry>(), new Dictionary<string, string>(), err, Array.Empty<UiViewportProbeResult>()), Array.Empty<string>(), err);
        }

        var workingOps = new List<UiOperation>(request.Operations);
        var appliedRepairs = new List<string>();
        UiPreviewDiffResult lastPreview = null!;

        for (int attempt = 1; attempt <= maxAttempts; ++attempt)
        {
            var candidateReq = request with { Operations = workingOps, Scope = effectiveScope, Actor = UiActorKind.Ai };
            lastPreview = UiPreviewDiffEngine.PreviewTransaction(session, candidateReq, viewports, locale);

            if (!lastPreview.Ok)
            {
                // Unrecoverable conflicts (stale, lock, scope, missing required binding, slot errors) abort with zero writes.
                return new(false, false, attempt, currentRev, null, lastPreview, appliedRepairs, lastPreview.Diagnostics);
            }

            bool clean = lastPreview.Viewports.All(static v => !v.HasOverflow && !v.HasClippedInteractive);
            if (clean)
            {
                if (!g.AutoCommit)
                    return new(true, false, attempt, currentRev, null, lastPreview, appliedRepairs, lastPreview.Diagnostics);

                UiCommitReceipt receipt = session.Commit(candidateReq);
                return new(receipt.Ok, receipt.Ok, attempt, receipt.Revision, receipt, lastPreview, appliedRepairs, receipt.Diagnostics);
            }

            if (attempt == maxAttempts) break;

            // Attempt deterministic layout overflow repair strictly inside unlocked authorized scope.
            if (!TryAppendLayoutRepairs(baseDoc, locks, effectiveScope, lastPreview, workingOps, maxOps, appliedRepairs, out UiDiagnostic? refusal))
            {
                var diags = new List<UiDiagnostic>(lastPreview.Diagnostics);
                if (refusal is not null) diags.Add(refusal);
                return new(false, false, attempt, currentRev, null, lastPreview, appliedRepairs, diags);
            }
        }

        var budgetDiag = new List<UiDiagnostic>(lastPreview.Diagnostics)
        {
            UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, $"Overflow persisted after {maxAttempts} bounded repair attempt(s).", currentRevision: currentRev)
        };
        return new(false, false, maxAttempts, currentRev, null, lastPreview, appliedRepairs, budgetDiag);
    }

    private static bool TryAppendLayoutRepairs(
        UiDocument baseDoc,
        UiLockSet locks,
        UiEditScope? scope,
        UiPreviewDiffResult preview,
        List<UiOperation> ops,
        int maxOps,
        List<string> appliedRepairs,
        out UiDiagnostic? refusal)
    {
        refusal = null;
        bool addedAny = false;
        var repairedNodes = new HashSet<string>(StringComparer.Ordinal);

        foreach (UiViewportProbeResult vp in preview.Viewports)
        {
            foreach (UiLayoutNodeReport nodeRep in vp.Nodes)
            {
                if (!nodeRep.TextOverflow || !repairedNodes.Add(nodeRep.Id)) continue;
                UiNode? docNode = baseDoc.Root.FindNode(nodeRep.Id);
                if (docNode is null) continue;

                if (locks.IsLockedForProperty(baseDoc, nodeRep.Id, "wrap", out string? lockedBy) ||
                    locks.IsLockedForProperty(baseDoc, nodeRep.Id, "size", out lockedBy))
                {
                    refusal = UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Cannot auto-repair locked node '{nodeRep.Id}' (locked by '{lockedBy}').", nodeId: nodeRep.Id, property: "size");
                    return false;
                }
                if (scope is not null && (!scope.IsNodeAllowed(baseDoc, nodeRep.Id) || !scope.IsPropertyAllowed("wrap") || !scope.IsPropertyAllowed("size")))
                {
                    refusal = UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Cannot auto-repair out-of-scope node '{nodeRep.Id}'.", nodeId: nodeRep.Id, property: "size");
                    return false;
                }

                float targetW = nodeRep.CanvasRect.Width;
                if (baseDoc.Root.TryFindParent(nodeRep.Id, out UiNode? parent, out _, out _) && parent is not null)
                {
                    UiLayoutNodeReport? parentRep = vp.Nodes.FirstOrDefault(n => n.Id == parent.Id);
                    if (parentRep is not null && parentRep.CanvasRect.Width > 16f)
                    {
                        float maxInnerW = MathF.Max(40f, parentRep.CanvasRect.Right - nodeRep.CanvasRect.X - 8f);
                        if (targetW > maxInnerW) targetW = maxInnerW;
                    }
                }
                float targetH = MathF.Ceiling(MathF.Max(nodeRep.CanvasRect.Height, nodeRep.RequiredHeight + 4f));

                if (ops.Count + 2 > maxOps)
                {
                    refusal = UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Auto-repair would exceed grant MaxOperations={maxOps}.", nodeId: nodeRep.Id);
                    return false;
                }

                UpsertSetProp(ops, nodeRep.Id, "wrap", UiPropValue.FromString("word"));
                UpsertSetProp(ops, nodeRep.Id, "size", UiPropValue.FromVec2(targetW, targetH));
                appliedRepairs.Add($"repair:{nodeRep.Id}:wrap=word,size=[{targetW:F0},{targetH:F0}]");
                addedAny = true;

                // If parent Panel/Stack clips vertically after text grew, expand parent height when unlocked & in scope.
                if (baseDoc.Root.TryFindParent(nodeRep.Id, out UiNode? container, out _, out _) && container is not null &&
                    container.Type is "Panel" or "Stack" &&
                    !locks.IsLockedForProperty(baseDoc, container.Id, "size", out _) &&
                    (scope is null || (scope.IsNodeAllowed(baseDoc, container.Id) && scope.IsPropertyAllowed("size"))))
                {
                    UiLayoutNodeReport? parentRep = vp.Nodes.FirstOrDefault(n => n.Id == container.Id);
                    if (parentRep is not null && nodeRep.CanvasRect.Y + targetH > parentRep.CanvasRect.Bottom)
                    {
                        float newParentH = MathF.Ceiling((nodeRep.CanvasRect.Y - parentRep.CanvasRect.Y) + targetH + 16f);
                        UpsertSetProp(ops, container.Id, "size", UiPropValue.FromVec2(parentRep.CanvasRect.Width, newParentH));
                        appliedRepairs.Add($"repair:{container.Id}:size=[{parentRep.CanvasRect.Width:F0},{newParentH:F0}]");
                    }
                }
            }
        }

        // Also handle clipped interactive nodes inside a Panel by expanding parent container height if unlocked & in scope.
        if (!addedAny)
        {
            foreach (UiViewportProbeResult vp in preview.Viewports)
            {
                foreach (UiLayoutNodeReport nodeRep in vp.Nodes)
                {
                    if (!nodeRep.Clipped || !nodeRep.Focusable) continue;
                    if (!baseDoc.Root.TryFindParent(nodeRep.Id, out UiNode? container, out _, out _) || container is null) continue;
                    if (locks.IsLockedForProperty(baseDoc, container.Id, "size", out string? lockedBy))
                    {
                        refusal = UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Cannot expand locked container '{container.Id}' (locked by '{lockedBy}').", nodeId: container.Id, property: "size");
                        return false;
                    }
                    if (scope is not null && (!scope.IsNodeAllowed(baseDoc, container.Id) || !scope.IsPropertyAllowed("size")))
                    {
                        refusal = UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Cannot expand out-of-scope container '{container.Id}'.", nodeId: container.Id, property: "size");
                        return false;
                    }
                    UiLayoutNodeReport? parentRep = vp.Nodes.FirstOrDefault(n => n.Id == container.Id);
                    if (parentRep is null) continue;
                    float neededH = MathF.Ceiling((nodeRep.CanvasRect.Bottom - parentRep.CanvasRect.Y) + 16f);
                    if (neededH > parentRep.CanvasRect.Height + 0.5f && ops.Count + 1 <= maxOps)
                    {
                        UpsertSetProp(ops, container.Id, "size", UiPropValue.FromVec2(parentRep.CanvasRect.Width, neededH));
                        appliedRepairs.Add($"repair:{container.Id}:size=[{parentRep.CanvasRect.Width:F0},{neededH:F0}]");
                        addedAny = true;
                    }
                }
            }
        }

        return addedAny;
    }

    private static void UpsertSetProp(List<UiOperation> ops, string nodeId, string prop, UiPropValue value)
    {
        for (int i = ops.Count - 1; i >= 0; --i)
        {
            if (ops[i].Op == UiOpKind.SetProperty &&
                string.Equals(ops[i].Target, nodeId, StringComparison.Ordinal) &&
                string.Equals(ops[i].Property, prop, StringComparison.Ordinal))
            {
                ops[i] = new UiOperation { Op = UiOpKind.SetProperty, Target = nodeId, Property = prop, Value = value };
                return;
            }
        }
        ops.Add(new UiOperation { Op = UiOpKind.SetProperty, Target = nodeId, Property = prop, Value = value });
    }
}
