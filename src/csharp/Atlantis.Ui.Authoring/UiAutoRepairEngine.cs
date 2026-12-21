using System;
using System.Collections.Generic;
using System.Linq;
using Atlantis.Ui.Core;

namespace Atlantis.Ui.Authoring;

// Explicit edit authorization grant; defaults to preview-only (AutoCommit=false) per Spec 0249 R5.
public sealed record UiEditGrant(
    UiEditScope? Scope = null,
    int MaxAttempts = 4,
    int MaxOperations = 16,
    bool AutoCommit = false);

public sealed record UiRepairFailureHandoff(
    string FailureStage,
    IReadOnlyList<string> LocalizedNodeIds,
    string Explanation,
    string SuggestedNextAction,
    bool DraftPreserved,
    int RemainingBudget);

public sealed record UiAutoRepairResult(
    bool Ok,
    bool Committed,
    int AttemptsUsed,
    ulong Revision,
    UiCommitReceipt? Receipt,
    UiPreviewDiffResult Preview,
    IReadOnlyList<string> AppliedRepairs,
    IReadOnlyList<UiDiagnostic> Diagnostics,
    int RemainingAttempts = 0,
    bool ReplayedFromCache = false,
    UiRepairFailureHandoff? FailureHandoff = null);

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
        UiEditGrant g = grant ?? new UiEditGrant(request.Scope, AutoCommit: false);
        UiEditScope? callerScope = g.Scope ?? request.Scope;
        UiEditScope? ceilingScope = session.Policy.AiScopeCeiling;
        int maxAttempts = Math.Clamp(Math.Min(g.MaxAttempts, session.Policy.MaxAiRepairAttempts), 1, 4);
        int maxOps = Math.Clamp(Math.Min(g.MaxOperations, session.Policy.MaxAiOperations), 1, 64);

        if (!session.TryRead(request.DocumentId, out UiDocument? baseDoc, out ulong currentRev, out UiLockSet? locks) || baseDoc is null || locks is null)
        {
            var err = new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"Document '{request.DocumentId}' is not open.") };
            return new(false, false, 0, 0, null, new(false, 0, 0, Array.Empty<UiDiffEntry>(), new Dictionary<string, string>(), err, Array.Empty<UiViewportProbeResult>()), Array.Empty<string>(), err, maxAttempts, false,
                BuildHandoff("Precheck", err, maxAttempts));
        }

        // Check requestId + payload hash cache BEFORE revision comparison for persistent session idempotency (Spec 0249 R9).
        string cacheHash = session.ComputeAutoRepairHash(request, g, viewports, locale);
        if (!string.IsNullOrWhiteSpace(request.RequestId) &&
            session.TryGetCachedAutoRepair(request.DocumentId, request.RequestId, cacheHash, out UiAutoRepairResult? cachedRes, out bool idConflict))
        {
            if (idConflict)
            {
                var err = new[] { UiDiagnostic.Error(UiErrorCode.RequestIdConflict, $"requestId '{request.RequestId}' was already used with a different payload.", currentRevision: currentRev) };
                return new(false, false, 0, currentRev, null, new(false, currentRev, currentRev, Array.Empty<UiDiffEntry>(), new Dictionary<string, string>(), err, Array.Empty<UiViewportProbeResult>()), Array.Empty<string>(), err, maxAttempts, false,
                    BuildHandoff("Precheck", err, maxAttempts));
            }
            if (cachedRes is not null)
                return cachedRes with { ReplayedFromCache = true, Receipt = cachedRes.Receipt is { } r ? r with { ReplayedFromCache = true } : null };
        }

        string? authErr = null;
        if (g.AutoCommit && (!session.Policy.AllowAiDraftWrites || !session.Policy.IsDocumentAuthorizedForAi(request.DocumentId, session.ProjectRoot, out authErr)))
        {
            var err = new[] { UiDiagnostic.Error(UiErrorCode.AuthorizationRequired, authErr ?? "Session policy forbids AI draft writes; preview-only mode active.", currentRevision: currentRev) };
            return new(false, false, 0, currentRev, null, new(false, currentRev, currentRev, Array.Empty<UiDiffEntry>(), new Dictionary<string, string>(), err, Array.Empty<UiViewportProbeResult>()), Array.Empty<string>(), err, maxAttempts, false,
                BuildHandoff("Authorization", err, maxAttempts));
        }

        if (request.Operations.Count > maxOps)
        {
            var err = new[] { UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Operation count {request.Operations.Count} exceeds grant MaxOperations={maxOps}.", currentRevision: currentRev) };
            return new(false, false, 0, currentRev, null, new(false, currentRev, currentRev, Array.Empty<UiDiffEntry>(), new Dictionary<string, string>(), err, Array.Empty<UiViewportProbeResult>()), Array.Empty<string>(), err, maxAttempts, false,
                BuildHandoff("LockOrScope", err, maxAttempts));
        }

        // Ensure every Insert op carries a ref so newly inserted overflowing Text nodes map back cleanly in the same tx (Spec 0254 R8).
        var workingOps = new List<UiOperation>(request.Operations.Count);
        int synthRefCounter = 0;
        foreach (UiOperation op in request.Operations)
        {
            if (op.Op == UiOpKind.Insert && string.IsNullOrWhiteSpace(op.Ref))
                workingOps.Add(op with { Ref = $"$repair_ins_{synthRefCounter++}" });
            else
                workingOps.Add(op);
        }

        var appliedRepairs = new List<string>();
        UiPreviewDiffResult lastPreview = null!;

        for (int attempt = 1; attempt <= maxAttempts; ++attempt)
        {
            var candidateReq = request with { Operations = workingOps, Scope = callerScope, Actor = UiActorKind.Ai };
            lastPreview = UiPreviewDiffEngine.PreviewTransactionWithDoc(session, candidateReq, viewports, locale, out UiDocument? projectedDoc);

            if (!lastPreview.Ok)
            {
                // Unrecoverable semantic/schema/lock/scope/stale errors abort immediately with zero writes and structured handoff.
                string stage = lastPreview.Diagnostics.Any(static d => d.Code is UiErrorCode.LockedTarget or UiErrorCode.ScopeViolation)
                    ? "LockOrScope" : "Validation";
                return new(false, false, attempt, currentRev, null, lastPreview, appliedRepairs, lastPreview.Diagnostics, maxAttempts - attempt, false,
                    BuildHandoff(stage, lastPreview.Diagnostics, maxAttempts - attempt));
            }

            bool clean = lastPreview.Viewports.All(static v => !v.HasOverflow && !v.HasClippedInteractive);
            if (clean)
            {
                if (!g.AutoCommit)
                    return new(true, false, attempt, currentRev, null, lastPreview, appliedRepairs, lastPreview.Diagnostics, maxAttempts - attempt);

                UiCommitReceipt receipt = session.Commit(candidateReq);
                UiRepairFailureHandoff? commitHandoff = receipt.Ok ? null : BuildHandoff("Commit", receipt.Diagnostics, maxAttempts - attempt);
                var result = new UiAutoRepairResult(receipt.Ok, receipt.Ok, attempt, receipt.Revision, receipt, lastPreview, appliedRepairs, receipt.Diagnostics, maxAttempts - attempt, false, commitHandoff);
                if (receipt.Ok && !string.IsNullOrWhiteSpace(request.RequestId))
                    session.StoreCachedAutoRepair(request.DocumentId, request.RequestId, cacheHash, result);
                return result;
            }

            if (attempt == maxAttempts) break;

            // Attempt deterministic layout overflow & narrow-screen clip repair across unlocked authorized nodes (Spec 0254 R8, Spec 0268 R2).
            if (!TryAppendLayoutRepairs(session, baseDoc, projectedDoc ?? baseDoc, locks, callerScope, ceilingScope, lastPreview, workingOps, maxOps, appliedRepairs, out UiDiagnostic? refusal))
            {
                var diags = new List<UiDiagnostic>(lastPreview.Diagnostics);
                if (refusal is not null)
                    diags.Add(refusal);
                else
                    diags.Add(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, $"Auto-repair could not resolve remaining overflow/clipping (attempt {attempt}/{maxAttempts}, remaining {maxAttempts - attempt}).", currentRevision: currentRev));
                string failStage = refusal?.Code is UiErrorCode.LockedTarget or UiErrorCode.ScopeViolation ? "LockOrScope" : "LayoutRepair";
                return new(false, false, attempt, currentRev, null, lastPreview, appliedRepairs, diags, maxAttempts - attempt, false,
                    BuildHandoff(failStage, diags, maxAttempts - attempt));
            }
        }

        var budgetDiag = new List<UiDiagnostic>(lastPreview.Diagnostics)
        {
            UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, $"Overflow persisted after {maxAttempts} bounded repair attempt(s) (remaining 0).", currentRevision: currentRev)
        };
        return new(false, false, maxAttempts, currentRev, null, lastPreview, appliedRepairs, budgetDiag, 0, false,
            BuildHandoff("BudgetExhausted", budgetDiag, 0));
    }

    private static bool TryAppendLayoutRepairs(
        UiAuthoringSession session,
        UiDocument baseDoc,
        UiDocument projectedDoc,
        UiLockSet locks,
        UiEditScope? callerScope,
        UiEditScope? ceilingScope,
        UiPreviewDiffResult preview,
        List<UiOperation> ops,
        int maxOps,
        List<string> appliedRepairs,
        out UiDiagnostic? refusal)
    {
        refusal = null;
        bool addedAny = false;
        var repairedNodes = new HashSet<string>(StringComparer.Ordinal);
        var mintedToRef = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in preview.MintedRefs) mintedToRef[kv.Value] = kv.Key;

        // Track maximum required height across all viewports for each overflowing node so one round fixes every viewport.
        var maxReqHByNode = new Dictionary<string, float>(StringComparer.Ordinal);
        var minTargetWByNode = new Dictionary<string, float>(StringComparer.Ordinal);
        var firstVpReport = new Dictionary<string, (UiViewportProbeResult Vp, UiLayoutNodeReport Rep)>(StringComparer.Ordinal);

        foreach (UiViewportProbeResult vp in preview.Viewports)
        {
            foreach (UiLayoutNodeReport nodeRep in vp.Nodes)
            {
                if (!nodeRep.TextOverflow) continue;
                firstVpReport.TryAdd(nodeRep.Id, (vp, nodeRep));
                float maxInnerH = float.PositiveInfinity;
                float targetW = nodeRep.CanvasRect.Width;
                if (projectedDoc.Root.TryFindParent(nodeRep.Id, out UiNode? pNode, out _, out _) && pNode is not null)
                {
                    UiLayoutNodeReport? parentRep = vp.Nodes.FirstOrDefault(n => n.Id == pNode.Id);
                    if (parentRep is not null && parentRep.CanvasRect.Width > 16f)
                    {
                        float maxInnerW = MathF.Max(40f, parentRep.CanvasRect.Right - nodeRep.CanvasRect.X - 8f);
                        if (targetW > maxInnerW) targetW = maxInnerW;
                        if (parentRep.CanvasRect.Height > 16f)
                            maxInnerH = MathF.Max(20f, parentRep.CanvasRect.Bottom - nodeRep.CanvasRect.Y - 8f);
                    }
                }
                // M10.2: shrink overly tall clipped Text boxes to fit narrow containers when actual text fits cleanly.
                float reqH = nodeRep.Clipped && nodeRep.RequiredHeight + 4f <= maxInnerH
                    ? MathF.Ceiling(MathF.Min(maxInnerH, MathF.Max(20f, nodeRep.RequiredHeight + 4f)))
                    : MathF.Ceiling(MathF.Max(nodeRep.CanvasRect.Height, nodeRep.RequiredHeight + 4f));
                if (!maxReqHByNode.TryGetValue(nodeRep.Id, out float prevH) || (nodeRep.Clipped ? reqH < prevH : reqH > prevH))
                    maxReqHByNode[nodeRep.Id] = reqH;
                if (!minTargetWByNode.TryGetValue(nodeRep.Id, out float prevW) || targetW < prevW) minTargetWByNode[nodeRep.Id] = targetW;
            }
        }

        foreach (var kv in firstVpReport)
        {
            string nodeId = kv.Key;
            if (!repairedNodes.Add(nodeId)) continue;
            (UiViewportProbeResult vp, UiLayoutNodeReport nodeRep) = kv.Value;
            float targetW = minTargetWByNode[nodeId];
            float targetH = maxReqHByNode[nodeId];

            // Case 1: existing node in baseDoc.
            UiNode? baseNode = baseDoc.Root.FindNode(nodeId);
            if (baseNode is not null)
            {
                if (locks.IsLockedForProperty(baseDoc, nodeId, "wrap", out string? lockedBy) ||
                    locks.IsLockedForProperty(baseDoc, nodeId, "size", out lockedBy))
                {
                    refusal = UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Cannot auto-repair locked node '{nodeId}' (locked by '{lockedBy}').", nodeId: nodeId, property: "size");
                    return false;
                }
                if (!UiEditScope.IsNodeAllowed(baseDoc, nodeId, callerScope, ceilingScope) ||
                    !UiEditScope.IsPropertyAllowed("wrap", callerScope, ceilingScope) ||
                    !UiEditScope.IsPropertyAllowed("size", callerScope, ceilingScope))
                {
                    refusal = UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Cannot auto-repair out-of-scope node '{nodeId}'.", nodeId: nodeId, property: "size");
                    return false;
                }
                if (ops.Count + 2 > maxOps)
                {
                    refusal = UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Auto-repair would exceed grant MaxOperations={maxOps}.", nodeId: nodeId);
                    return false;
                }

                UpsertSetProp(ops, nodeId, null, "wrap", UiPropValue.FromString("word"));
                UpsertSetProp(ops, nodeId, null, "size", UiPropValue.FromVec2(targetW, targetH));
                appliedRepairs.Add($"repair:{nodeId}:wrap=word,size=[{targetW:F0},{targetH:F0}]");
                addedAny = true;
                TryExpandParentContainer(projectedDoc, baseDoc, locks, callerScope, ceilingScope, mintedToRef, vp, nodeRep, targetH, ops, maxOps, appliedRepairs);
                continue;
            }

            // Case 2: newly inserted node in this same transaction (Spec 0254 R8).
            if (mintedToRef.TryGetValue(nodeId, out string? opRef))
            {
                int insIdx = ops.FindIndex(o => o.Op == UiOpKind.Insert && string.Equals(o.Ref, opRef, StringComparison.Ordinal));
                if (insIdx >= 0)
                {
                    if (locks.IsLockedForProperty(projectedDoc, nodeId, "wrap", out string? lockedBy) ||
                        locks.IsLockedForProperty(projectedDoc, nodeId, "size", out lockedBy))
                    {
                        refusal = UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Cannot auto-repair inserted node '{nodeId}' under locked ancestor '{lockedBy}'.", nodeId: nodeId, property: "size");
                        return false;
                    }
                    if (!UiEditScope.IsNodeAllowed(projectedDoc, nodeId, callerScope, ceilingScope) ||
                        !UiEditScope.IsPropertyAllowed("wrap", callerScope, ceilingScope) ||
                        !UiEditScope.IsPropertyAllowed("size", callerScope, ceilingScope))
                    {
                        refusal = UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Cannot auto-repair inserted out-of-scope node '{nodeId}'.", nodeId: nodeId, property: "size");
                        return false;
                    }

                    var nextProps = ops[insIdx].Props is { } existingProps
                        ? new Dictionary<string, UiPropValue>(existingProps, StringComparer.Ordinal)
                        : new Dictionary<string, UiPropValue>(StringComparer.Ordinal);
                    nextProps["wrap"] = UiPropValue.FromString("word");
                    nextProps["size"] = UiPropValue.FromVec2(targetW, targetH);
                    ops[insIdx] = ops[insIdx] with { Props = nextProps };
                    appliedRepairs.Add($"repair:{opRef}({nodeId}):wrap=word,size=[{targetW:F0},{targetH:F0}]");
                    addedAny = true;
                    TryExpandParentContainer(projectedDoc, baseDoc, locks, callerScope, ceilingScope, mintedToRef, vp, nodeRep, targetH, ops, maxOps, appliedRepairs);
                    continue;
                }
            }

            // Case 3: expanded component part ("<instance>/<part>") with exposed wrap/size override props (Spec 0254 R8).
            if (nodeId.Contains('/') &&
                Atlantis.Ui.Core.Components.UiComponentResolver.TryResolveExpandedPart(projectedDoc, session.ProjectCatalog?.Components, nodeId, out var partTarget) &&
                partTarget is not null)
            {
                string instId = partTarget.InstanceNode.Id;
                string partId = partTarget.PartId;
                bool canWrap = partTarget.AllowedOverrideProps?.Contains("wrap") == true;
                bool canSize = partTarget.AllowedOverrideProps?.Contains("size") == true;
                if (!canWrap && !canSize)
                {
                    refusal = UiDiagnostic.Error(UiErrorCode.UnknownProperty, $"Template part '{nodeId}' does not expose 'wrap' or 'size' for auto-repair override.", nodeId: instId, partId: partId, property: "size");
                    return false;
                }
                if (locks.IsLockedForProperty(projectedDoc, instId, "size", out string? lockedBy, partId))
                {
                    refusal = UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Cannot auto-repair locked component part '{nodeId}' (locked by '{lockedBy}').", nodeId: instId, partId: partId, property: "size");
                    return false;
                }
                if (!UiEditScope.IsNodeAllowed(projectedDoc, instId, callerScope, ceilingScope, partId) ||
                    (canSize && !UiEditScope.IsPropertyAllowed("size", callerScope, ceilingScope)))
                {
                    refusal = UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Cannot auto-repair out-of-scope component part '{nodeId}'.", nodeId: instId, partId: partId, property: "size");
                    return false;
                }

                string targetRef = mintedToRef.TryGetValue(instId, out string? instRef) ? instRef : instId;
                int needed = (canWrap ? 1 : 0) + (canSize ? 1 : 0);
                if (ops.Count + needed > maxOps)
                {
                    refusal = UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Auto-repair would exceed grant MaxOperations={maxOps}.", nodeId: instId, partId: partId);
                    return false;
                }
                if (canWrap) UpsertSetProp(ops, targetRef, partId, "wrap", UiPropValue.FromString("word"));
                if (canSize) UpsertSetProp(ops, targetRef, partId, "size", UiPropValue.FromVec2(targetW, targetH));
                appliedRepairs.Add($"repair:{nodeId}:partOverride(size=[{targetW:F0},{targetH:F0}])");
                addedAny = true;
                continue;
            }

            refusal = UiDiagnostic.Error(UiErrorCode.UnknownProperty, $"Cannot auto-repair overflowing node '{nodeId}': target is not editable in current transaction.", nodeId: nodeId, property: "size");
            return false;
        }

        // Also handle clipped interactive/button nodes inside containers (shrink width for narrow screens, or expand unlocked parent height).
        foreach (UiViewportProbeResult vp in preview.Viewports)
        {
            foreach (UiLayoutNodeReport nodeRep in vp.Nodes)
            {
                if (!nodeRep.Clipped || (!nodeRep.Focusable && !string.Equals(nodeRep.Type, "Button", StringComparison.Ordinal))) continue;
                if (!projectedDoc.Root.TryFindParent(nodeRep.Id, out UiNode? container, out _, out _) || container is null) continue;
                UiLayoutNodeReport? parentRep = vp.Nodes.FirstOrDefault(n => n.Id == container.Id);
                if (parentRep is null) continue;
                // M10.2: if a clipped child exceeds narrow parent width, clamp the child width inside parent first without disturbing parent/siblings.
                float maxChildW = MathF.Max(48f, MathF.Floor(parentRep.CanvasRect.Right - nodeRep.CanvasRect.X - 8f));
                if (nodeRep.CanvasRect.Right > parentRep.CanvasRect.Right + 0.5f &&
                    !locks.IsLockedForProperty(projectedDoc, nodeRep.Id, "size", out _) &&
                    UiEditScope.IsNodeAllowed(projectedDoc, nodeRep.Id, callerScope, ceilingScope) &&
                    UiEditScope.IsPropertyAllowed("size", callerScope, ceilingScope))
                {
                    if (ApplyContainerSize(nodeRep.Id, baseDoc, mintedToRef, maxChildW, nodeRep.CanvasRect.Height, ops, maxOps))
                    {
                        appliedRepairs.Add($"repair:{nodeRep.Id}:narrowWidth=[{maxChildW:F0},{nodeRep.CanvasRect.Height:F0}]");
                        addedAny = true;
                        continue;
                    }
                }
                if (!nodeRep.Focusable) continue;
                if (locks.IsLockedForProperty(projectedDoc, container.Id, "size", out string? lockedBy))
                {
                    refusal = UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Cannot expand locked container '{container.Id}' (locked by '{lockedBy}').", nodeId: container.Id, property: "size");
                    return false;
                }
                if (!UiEditScope.IsNodeAllowed(projectedDoc, container.Id, callerScope, ceilingScope) ||
                    !UiEditScope.IsPropertyAllowed("size", callerScope, ceilingScope))
                {
                    refusal = UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Cannot expand out-of-scope container '{container.Id}'.", nodeId: container.Id, property: "size");
                    return false;
                }
                float neededH = MathF.Ceiling((nodeRep.CanvasRect.Bottom - parentRep.CanvasRect.Y) + 16f);
                if (neededH > parentRep.CanvasRect.Height + 0.5f)
                {
                    if (ApplyContainerSize(container.Id, baseDoc, mintedToRef, parentRep.CanvasRect.Width, neededH, ops, maxOps))
                    {
                        appliedRepairs.Add($"repair:{container.Id}:size=[{parentRep.CanvasRect.Width:F0},{neededH:F0}]");
                        addedAny = true;
                    }
                }
            }
        }

        return addedAny;
    }

    private static UiRepairFailureHandoff BuildHandoff(string stage, IReadOnlyList<UiDiagnostic> diags, int remainingBudget)
    {
        var nodes = diags
            .Where(static d => !string.IsNullOrWhiteSpace(d.NodeId))
            .Select(static d => d.NodeId!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        string explanation = diags.Count > 0
            ? string.Join(" | ", diags.Where(static d => d.Severity == UiDiagnosticSeverity.Error).DefaultIfEmpty(diags[0]).Take(3).Select(static d => d.Message))
            : $"Repair stopped at stage '{stage}'.";
        string next = stage switch
        {
            "Authorization" => "Grant AI draft write authorization in Editor or review preview diff manually.",
            "LockOrScope" => "Respect locked regions / scope ceiling or request designer handoff for protected nodes.",
            "BudgetExhausted" => "Hand draft back to designer or increase repair budget after adjusting layout constraints.",
            _ => "Inspect localized diagnostics and revise candidate transaction before retrying.",
        };
        return new UiRepairFailureHandoff(stage, nodes, explanation, next, DraftPreserved: true, RemainingBudget: remainingBudget);
    }

    private static void TryExpandParentContainer(
        UiDocument projectedDoc,
        UiDocument baseDoc,
        UiLockSet locks,
        UiEditScope? callerScope,
        UiEditScope? ceilingScope,
        Dictionary<string, string> mintedToRef,
        UiViewportProbeResult vp,
        UiLayoutNodeReport nodeRep,
        float targetH,
        List<UiOperation> ops,
        int maxOps,
        List<string> appliedRepairs)
    {
        if (!projectedDoc.Root.TryFindParent(nodeRep.Id, out UiNode? container, out _, out _) || container is null ||
            container.Type is not ("Panel" or "Stack") ||
            locks.IsLockedForProperty(projectedDoc, container.Id, "size", out _) ||
            !UiEditScope.IsNodeAllowed(projectedDoc, container.Id, callerScope, ceilingScope) ||
            !UiEditScope.IsPropertyAllowed("size", callerScope, ceilingScope))
            return;

        UiLayoutNodeReport? parentRep = vp.Nodes.FirstOrDefault(n => n.Id == container.Id);
        if (parentRep is not null && nodeRep.CanvasRect.Y + targetH > parentRep.CanvasRect.Bottom)
        {
            float newParentH = MathF.Ceiling((nodeRep.CanvasRect.Y - parentRep.CanvasRect.Y) + targetH + 16f);
            if (ApplyContainerSize(container.Id, baseDoc, mintedToRef, parentRep.CanvasRect.Width, newParentH, ops, maxOps))
                appliedRepairs.Add($"repair:{container.Id}:size=[{parentRep.CanvasRect.Width:F0},{newParentH:F0}]");
        }
    }

    private static bool ApplyContainerSize(
        string containerId,
        UiDocument baseDoc,
        Dictionary<string, string> mintedToRef,
        float width,
        float height,
        List<UiOperation> ops,
        int maxOps)
    {
        if (baseDoc.Root.FindNode(containerId) is not null)
        {
            if (ops.Count + 1 > maxOps) return false;
            UpsertSetProp(ops, containerId, null, "size", UiPropValue.FromVec2(width, height));
            return true;
        }
        if (mintedToRef.TryGetValue(containerId, out string? cRef))
        {
            int idx = ops.FindIndex(o => o.Op == UiOpKind.Insert && string.Equals(o.Ref, cRef, StringComparison.Ordinal));
            if (idx >= 0)
            {
                var nextProps = ops[idx].Props is { } existing
                    ? new Dictionary<string, UiPropValue>(existing, StringComparer.Ordinal)
                    : new Dictionary<string, UiPropValue>(StringComparer.Ordinal);
                nextProps["size"] = UiPropValue.FromVec2(width, height);
                ops[idx] = ops[idx] with { Props = nextProps };
                return true;
            }
        }
        return false;
    }

    private static void UpsertSetProp(List<UiOperation> ops, string nodeId, string? partId, string prop, UiPropValue value)
    {
        for (int i = ops.Count - 1; i >= 0; --i)
        {
            if (ops[i].Op == UiOpKind.SetProperty &&
                string.Equals(ops[i].Target, nodeId, StringComparison.Ordinal) &&
                string.Equals(ops[i].PartId, partId, StringComparison.Ordinal) &&
                string.Equals(ops[i].Property, prop, StringComparison.Ordinal))
            {
                ops[i] = new UiOperation { Op = UiOpKind.SetProperty, Target = nodeId, PartId = partId, Property = prop, Value = value };
                return;
            }
        }
        ops.Add(new UiOperation { Op = UiOpKind.SetProperty, Target = nodeId, PartId = partId, Property = prop, Value = value });
    }
}
