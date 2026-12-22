using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Atlantis.Ui.Core;

namespace Atlantis.Ui.Authoring;

public enum UiReviewStatus : byte
{
    Pending = 0,
    Accepted = 1,
    Rejected = 2,
    Undone = 3,
    Conflict = 4,
}

public sealed record UiViewportDelta(
    string Viewport,
    int BeforeOverflowCount,
    int AfterOverflowCount,
    int BeforeClippedCount,
    int AfterClippedCount,
    int MovedNodeCount);

public sealed record UiReviewProposal(
    string ProposalId,
    string GroupId,
    string DocumentId,
    UiActorKind Actor,
    string Summary,
    ulong BaseRevision,
    string BaseDocumentDigest,
    IReadOnlyList<UiOperation> Operations,
    UiEditScope? Scope,
    bool TouchesSharedTemplate,
    UiReviewStatus Status,
    IReadOnlyList<UiDiffEntry> Diff,
    IReadOnlyList<UiViewportDelta> ViewportDeltas,
    IReadOnlyList<string> AffectedInstanceIds,
    IReadOnlyList<string> ReferencedAssets,
    IReadOnlyList<UiDiagnostic> Diagnostics,
    ulong? AcceptedRevision = null,
    UiCommitReceipt? LastReceipt = null);

// Thread-safe per-document/group review queue with independent preconditions and shared-template gating (Spec 0268 R3, Spec 0275 R3).
public sealed class UiReviewHandoffQueue
{
    private readonly object _gate = new();
    private readonly List<UiReviewProposal> _proposals = new();
    private int _nextId = 1;

    public IReadOnlyList<UiReviewProposal> Proposals { get { lock (_gate) return _proposals.ToList(); } }

    public UiReviewProposal? Find(string proposalId)
    {
        lock (_gate) return _proposals.FirstOrDefault(p => string.Equals(p.ProposalId, proposalId, StringComparison.Ordinal));
    }

    public IReadOnlyList<UiReviewProposal> GetByDocument(string documentId)
    {
        lock (_gate) return _proposals.Where(p => string.Equals(p.DocumentId, documentId, StringComparison.Ordinal)).ToList();
    }

    public IReadOnlyList<UiReviewProposal> GetByGroup(string groupId)
    {
        lock (_gate) return _proposals.Where(p => string.Equals(p.GroupId, groupId, StringComparison.Ordinal)).ToList();
    }

    public UiReviewProposal Stage(
        UiAuthoringSession session,
        string groupId,
        UiCommitRequest request,
        bool touchesSharedTemplate = false,
        IReadOnlyList<UiViewportSpec>? viewports = null,
        string locale = "en")
    {
        string id;
        lock (_gate) id = $"rev_{_nextId++:D4}";
        if (!session.TryRead(request.DocumentId, out UiDocument? baseDoc, out ulong curRev, out _) || baseDoc is null)
        {
            var err = new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"Document '{request.DocumentId}' is not open.") };
            var bad = new UiReviewProposal(id, groupId, request.DocumentId, request.Actor, request.Summary ?? groupId, 0, string.Empty,
                request.Operations, request.Scope, touchesSharedTemplate, UiReviewStatus.Conflict, Array.Empty<UiDiffEntry>(),
                Array.Empty<UiViewportDelta>(), Array.Empty<string>(), Array.Empty<string>(), err);
            lock (_gate) _proposals.Add(bad);
            return bad;
        }

        ulong expectedRev = request.ExpectedRevision == 0 ? curRev : request.ExpectedRevision;
        UiCommitRequest normalizedReq = expectedRev == request.ExpectedRevision ? request : request with { ExpectedRevision = expectedRev };
        string baseDigest = ComputeDocumentDigest(baseDoc);
        IReadOnlyList<UiViewportSpec> vps = viewports is { Count: > 0 } ? viewports : UiPreviewDiffEngine.ResponsiveViewports;
        IReadOnlyList<UiViewportProbeResult> beforeProbes = UiPreviewDiffEngine.QueryLayout(baseDoc, session.ProjectCatalog, vps, locale);
        UiPreviewDiffResult preview = UiPreviewDiffEngine.PreviewTransaction(session, normalizedReq, vps, locale);

        var diags = new List<UiDiagnostic>(preview.Diagnostics);
        if (touchesSharedTemplate && !session.Policy.AllowSharedTemplateWrites)
        {
            diags.Add(UiDiagnostic.Error(
                UiErrorCode.AuthorizationRequired,
                "Shared component template modifications require explicit AllowSharedTemplateWrites authorization.",
                currentRevision: curRev));
        }

        IReadOnlyList<UiViewportDelta> vpDeltas = preview.Viewports.Count > 0
            ? ComputeViewportDeltas(beforeProbes, preview.Viewports)
            : Array.Empty<UiViewportDelta>();
        IReadOnlyList<string> affectedInstances = CollectAffectedInstances(baseDoc, normalizedReq.Operations, preview.Diff);
        IReadOnlyList<string> referencedAssets = CollectReferencedAssets(baseDoc, session.ProjectCatalog);

        UiReviewStatus status = diags.Any(static d => d.Severity == UiDiagnosticSeverity.Error)
            ? UiReviewStatus.Conflict
            : UiReviewStatus.Pending;

        var proposal = new UiReviewProposal(
            id,
            groupId,
            normalizedReq.DocumentId,
            normalizedReq.Actor,
            normalizedReq.Summary ?? groupId,
            expectedRev,
            baseDigest,
            normalizedReq.Operations.ToList(),
            normalizedReq.Scope,
            touchesSharedTemplate,
            status,
            preview.Diff,
            vpDeltas,
            affectedInstances,
            referencedAssets,
            diags);
        lock (_gate) _proposals.Add(proposal);
        return proposal;
    }

    // Independently verifies document revision, digest, locks, scope, and shared-template gate before committing atomically (Spec 0268 R3, Spec 0275 R3).
    public UiCommitReceipt Accept(UiAuthoringSession session, string proposalId, string? requestId = null, bool humanApproved = false)
    {
        UiReviewProposal p;
        lock (_gate)
        {
            int idx = FindIndexLocked(proposalId);
            if (idx < 0)
                return FailReceipt("", requestId ?? proposalId, 0, UiErrorCode.InvalidDocument, $"Review proposal '{proposalId}' not found.");
            p = _proposals[idx];
        }

        if (p.Status == UiReviewStatus.Rejected)
            return FailReceipt(p.DocumentId, requestId ?? proposalId, p.BaseRevision, UiErrorCode.InvalidDocument, $"Proposal '{proposalId}' was already rejected.");

        if (p.TouchesSharedTemplate && !session.Policy.AllowSharedTemplateWrites)
        {
            var authFail = FailReceipt(p.DocumentId, requestId ?? proposalId, p.BaseRevision, UiErrorCode.AuthorizationRequired,
                "Shared component template write refused: grant AllowSharedTemplateWrites separately.");
            UpdateProposal(proposalId, cur => cur with { Status = UiReviewStatus.Conflict, Diagnostics = authFail.Diagnostics, LastReceipt = authFail });
            return authFail;
        }

        if (!session.TryRead(p.DocumentId, out UiDocument? curDoc, out ulong curRev, out _) || curDoc is null)
            return FailReceipt(p.DocumentId, requestId ?? proposalId, 0, UiErrorCode.InvalidDocument, $"Document '{p.DocumentId}' is no longer open.");

        string curDigest = ComputeDocumentDigest(curDoc);
        if (curRev != p.BaseRevision || !string.Equals(curDigest, p.BaseDocumentDigest, StringComparison.Ordinal))
        {
            var stale = FailReceipt(p.DocumentId, requestId ?? proposalId, curRev, UiErrorCode.StaleRevision,
                $"Concurrent edit detected on '{p.DocumentId}': expected rev {p.BaseRevision}, actual rev {curRev}.");
            UpdateProposal(proposalId, cur => cur with { Status = UiReviewStatus.Conflict, Diagnostics = stale.Diagnostics, LastReceipt = stale });
            return stale;
        }

        // Human review approval in Preview-Only mode commits the reviewed proposal while preserving AI scope ceiling and locks.
        bool promoteToHuman = humanApproved && p.Actor == UiActorKind.Ai && !session.Policy.AllowAiDraftWrites;
        UiEditScope? effectiveScope = promoteToHuman ? UiEditScope.Intersect(p.Scope, session.Policy.AiScopeCeiling) : p.Scope;
        UiActorKind commitActor = promoteToHuman ? UiActorKind.Human : p.Actor;
        string summaryPrefix = promoteToHuman ? $"Accept[{p.GroupId}] (AI reviewed)" : $"Accept[{p.GroupId}]";

        var commitReq = new UiCommitRequest(
            p.DocumentId,
            p.BaseRevision,
            requestId ?? $"accept_{p.ProposalId}_{curRev}",
            p.Operations,
            commitActor,
            $"{summaryPrefix}: {p.Summary}",
            effectiveScope);
        UiCommitReceipt receipt = session.Commit(commitReq);
        if (receipt.Ok)
            UpdateProposal(proposalId, cur => cur with { Status = UiReviewStatus.Accepted, AcceptedRevision = receipt.Revision, LastReceipt = receipt, Diagnostics = receipt.Diagnostics });
        else
            UpdateProposal(proposalId, cur => cur with { Status = UiReviewStatus.Conflict, LastReceipt = receipt, Diagnostics = receipt.Diagnostics });
        return receipt;
    }

    public bool Reject(string proposalId)
    {
        lock (_gate)
        {
            int idx = FindIndexLocked(proposalId);
            if (idx < 0 || _proposals[idx].Status == UiReviewStatus.Accepted) return false;
            _proposals[idx] = _proposals[idx] with { Status = UiReviewStatus.Rejected };
            return true;
        }
    }

    public UiCommitReceipt UndoAccepted(UiAuthoringSession session, string proposalId, string? requestId = null, UiActorKind actor = UiActorKind.Human)
    {
        UiReviewProposal? found = Find(proposalId);
        if (found is null)
            return FailReceipt("", requestId ?? proposalId, 0, UiErrorCode.InvalidDocument, $"Review proposal '{proposalId}' not found.");
        UiReviewProposal p = found;
        if (p.Status != UiReviewStatus.Accepted || p.AcceptedRevision is not { } targetRev)
            return FailReceipt(p.DocumentId, requestId ?? proposalId, p.BaseRevision, UiErrorCode.InvalidDocument, $"Proposal '{proposalId}' is not currently accepted.");
        if (!session.TryRead(p.DocumentId, out _, out ulong curRev, out _))
            return FailReceipt(p.DocumentId, requestId ?? proposalId, 0, UiErrorCode.InvalidDocument, $"Document '{p.DocumentId}' is not open.");

        UiCommitReceipt receipt = session.Undo(p.DocumentId, curRev, requestId ?? $"undo_{p.ProposalId}_{curRev}", targetRevision: targetRev, actor: actor);
        if (receipt.Ok)
            UpdateProposal(proposalId, cur => cur with { Status = UiReviewStatus.Undone, LastReceipt = receipt, Diagnostics = receipt.Diagnostics });
        return receipt;
    }

    public UiCommitReceipt Redo(UiAuthoringSession session, string proposalId, string? requestId = null, UiActorKind actor = UiActorKind.Human)
    {
        UiReviewProposal? found = Find(proposalId);
        if (found is null)
            return FailReceipt("", requestId ?? proposalId, 0, UiErrorCode.InvalidDocument, $"Review proposal '{proposalId}' not found.");
        UiReviewProposal p = found;
        if (p.Status != UiReviewStatus.Undone || p.AcceptedRevision is not { } targetRev)
            return FailReceipt(p.DocumentId, requestId ?? proposalId, p.BaseRevision, UiErrorCode.InvalidDocument, $"Proposal '{proposalId}' is not undone.");
        if (!session.TryRead(p.DocumentId, out _, out ulong curRev, out _))
            return FailReceipt(p.DocumentId, requestId ?? proposalId, 0, UiErrorCode.InvalidDocument, $"Document '{p.DocumentId}' is not open.");

        UiCommitReceipt receipt = session.Redo(p.DocumentId, curRev, requestId ?? $"redo_{p.ProposalId}_{curRev}", targetRevision: targetRev, actor: actor);
        if (receipt.Ok)
            UpdateProposal(proposalId, cur => cur with { Status = UiReviewStatus.Accepted, LastReceipt = receipt, Diagnostics = receipt.Diagnostics });
        return receipt;
    }

    // Recovers from a concurrent edit conflict by re-staging the proposal against the document's latest revision (Spec 0268 R3).
    public UiReviewProposal? RebaseProposal(UiAuthoringSession session, string proposalId, IReadOnlyList<UiViewportSpec>? viewports = null, string locale = "en")
    {
        UiReviewProposal? old = Find(proposalId);
        if (old is null) return null;
        if (!session.TryRead(old.DocumentId, out _, out ulong latestRev, out _)) return null;

        var freshReq = new UiCommitRequest(old.DocumentId, latestRev, $"rebase_{old.ProposalId}_{latestRev}", old.Operations, old.Actor, old.Summary, old.Scope);
        return Stage(session, old.GroupId, freshReq, old.TouchesSharedTemplate, viewports, locale);
    }

    // Separate shared-template authorization check so template mutations never piggyback on per-document draft approval (Spec 0268 R3).
    public static bool CanModifySharedTemplate(UiAuthoringSession session, string componentSpecifier, out UiDiagnostic? error)
    {
        if (session.Policy.AllowSharedTemplateWrites)
        {
            error = null;
            return true;
        }
        error = UiDiagnostic.Error(
            UiErrorCode.AuthorizationRequired,
            $"Shared component template '{componentSpecifier}' requires separate AllowSharedTemplateWrites authorization.");
        return false;
    }

    public static string ComputeDocumentDigest(UiDocument doc)
    {
        string text = doc.IsReadOnlyFutureVersion ? (doc.RawFutureJson ?? string.Empty) : UiDocumentCodec.Serialize(doc);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return "sha256:" + Convert.ToHexString(hash).ToLowerInvariant();
    }

    private int FindIndexLocked(string proposalId) =>
        _proposals.FindIndex(p => string.Equals(p.ProposalId, proposalId, StringComparison.Ordinal));

    private void UpdateProposal(string proposalId, Func<UiReviewProposal, UiReviewProposal> updater)
    {
        lock (_gate)
        {
            int idx = FindIndexLocked(proposalId);
            if (idx >= 0) _proposals[idx] = updater(_proposals[idx]);
        }
    }

    private static IReadOnlyList<UiViewportDelta> ComputeViewportDeltas(
        IReadOnlyList<UiViewportProbeResult> before,
        IReadOnlyList<UiViewportProbeResult> after)
    {
        var deltas = new List<UiViewportDelta>(after.Count);
        foreach (UiViewportProbeResult a in after)
        {
            UiViewportProbeResult? b = before.FirstOrDefault(x => string.Equals(x.Viewport, a.Viewport, StringComparison.Ordinal));
            int bOver = b?.Nodes.Count(static n => n.TextOverflow) ?? 0;
            int aOver = a.Nodes.Count(static n => n.TextOverflow);
            int bClip = b?.Nodes.Count(static n => n.Clipped && n.Focusable) ?? 0;
            int aClip = a.Nodes.Count(static n => n.Clipped && n.Focusable);
            int moved = 0;
            if (b is not null)
            {
                var bMap = b.Nodes.ToDictionary(static n => n.Id, static n => n.CanvasRect, StringComparer.Ordinal);
                foreach (UiLayoutNodeReport nr in a.Nodes)
                {
                    if (bMap.TryGetValue(nr.Id, out var br) &&
                        (MathF.Abs(br.X - nr.CanvasRect.X) > 0.5f || MathF.Abs(br.Y - nr.CanvasRect.Y) > 0.5f ||
                         MathF.Abs(br.Width - nr.CanvasRect.Width) > 0.5f || MathF.Abs(br.Height - nr.CanvasRect.Height) > 0.5f))
                        moved++;
                }
            }
            deltas.Add(new UiViewportDelta(a.Viewport, bOver, aOver, bClip, aClip, moved));
        }
        return deltas;
    }

    private static IReadOnlyList<string> CollectAffectedInstances(UiDocument doc, IReadOnlyList<UiOperation> ops, IReadOnlyList<UiDiffEntry> diff)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (UiOperation op in ops)
            if (!string.IsNullOrEmpty(op.Target) && doc.Root.FindNode(op.Target) is { IsComponentInstance: true })
                ids.Add(op.Target);
        foreach (UiDiffEntry d in diff)
            if (!string.IsNullOrEmpty(d.NodeId) && doc.Root.FindNode(d.NodeId) is { IsComponentInstance: true })
                ids.Add(d.NodeId);
        return ids.OrderBy(static s => s, StringComparer.Ordinal).ToList();
    }

    private static IReadOnlyList<string> CollectReferencedAssets(UiDocument doc, Atlantis.Ui.Core.Bindings.UiProjectCatalog? catalog)
    {
        var assets = new HashSet<string>(StringComparer.Ordinal);
        if (doc.Theme is not null) assets.Add($"theme:{doc.Theme.Specifier}");
        CollectNodeAssets(doc.Root, assets);
        if (catalog is not null)
            foreach (string f in catalog.FontDirectories.Keys) assets.Add($"font:{f}");
        return assets.OrderBy(static s => s, StringComparer.Ordinal).ToList();
    }

    private static void CollectNodeAssets(UiNode node, HashSet<string> assets)
    {
        if (node.Component is not null) assets.Add($"component:{node.Component.Specifier}");
        if (node.Props.TryGetValue("source", out UiPropValue? src) && src is { Kind: UiPropKind.String } && !string.IsNullOrEmpty(src.AsString()))
            assets.Add($"image:{src.AsString()}");
        foreach (UiNode child in node.Children) CollectNodeAssets(child, assets);
        foreach (var list in node.Slots.Values)
            foreach (UiNode child in list) CollectNodeAssets(child, assets);
    }

    private static UiCommitReceipt FailReceipt(string docId, string reqId, ulong rev, UiErrorCode code, string message) =>
        new(false, docId, reqId, rev, false, Array.Empty<UiDiffEntry>(),
            new[] { UiDiagnostic.Error(code, message, currentRevision: rev) },
            new Dictionary<string, string>());
}
