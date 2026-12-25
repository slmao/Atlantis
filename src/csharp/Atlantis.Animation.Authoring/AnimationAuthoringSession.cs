using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Atlantis.Animation.Authoring;

public sealed class AnimPreviewRequest
{
    public string DocumentId { get; init; } = string.Empty;
    public ulong ExpectedRevision { get; init; }
    public string RequestId { get; init; } = string.Empty;
    public AnimActorKind Actor { get; init; } = AnimActorKind.Human;
    public AnimScope? Scope { get; init; }
    public IReadOnlyList<AnimOperation> Operations { get; init; } = Array.Empty<AnimOperation>();
}

public sealed class AnimCommitRequest
{
    public string DocumentId { get; init; } = string.Empty;
    public ulong ExpectedRevision { get; init; }
    public string RequestId { get; init; } = string.Empty;
    public AnimActorKind Actor { get; init; } = AnimActorKind.Human;
    public string Summary { get; init; } = string.Empty;
    public AnimScope? Scope { get; init; }
    public IReadOnlyList<AnimOperation> Operations { get; init; } = Array.Empty<AnimOperation>();
}

public sealed class AnimUndoRequest
{
    public string DocumentId { get; init; } = string.Empty;
    public ulong ExpectedRevision { get; init; }
    public string RequestId { get; init; } = string.Empty;
    public AnimActorKind Actor { get; init; } = AnimActorKind.Human;
    public ulong? TargetRevision { get; init; }
    public AnimActorKind? ActorFilter { get; init; }
    public AnimScope? Scope { get; init; }
}

public sealed class AnimPreviewResult
{
    public bool Ok { get; init; }
    public ulong CurrentRevision { get; init; }
    public string CandidateSemanticHash { get; init; } = string.Empty;
    public IReadOnlyList<AnimDiffEntry> Diffs { get; init; } = Array.Empty<AnimDiffEntry>();
    public IReadOnlyList<AnimDiagnostic> Diagnostics { get; init; } = Array.Empty<AnimDiagnostic>();
    public IReadOnlyList<AnimTargetPath> ChangedSinceExpected { get; init; } = Array.Empty<AnimTargetPath>();
}

public sealed class AnimCommitResult
{
    public bool Ok { get; init; }
    public bool Replayed { get; init; }
    public ulong Revision { get; init; }
    public string RequestId { get; init; } = string.Empty;
    public AnimActorKind Actor { get; init; }
    public string SemanticHash { get; init; } = string.Empty;
    public IReadOnlyList<AnimDiffEntry> Diffs { get; init; } = Array.Empty<AnimDiffEntry>();
    public IReadOnlyList<AnimDiagnostic> Diagnostics { get; init; } = Array.Empty<AnimDiagnostic>();
    public IReadOnlyList<AnimTargetPath> ChangedSinceExpected { get; init; } = Array.Empty<AnimTargetPath>();
}

public sealed class AnimSaveResult
{
    public bool Ok { get; init; }
    public string Path { get; init; } = string.Empty;
    public ulong SavedRevision { get; init; }
    public string FileDigest { get; init; } = string.Empty;
    public IReadOnlyList<AnimDiagnostic> Diagnostics { get; init; } = Array.Empty<AnimDiagnostic>();
}

// Single-writer animation co-authoring session shared by Editor, CLI, and MCP (Spec 0271 R7, ADR 0308).
public sealed class AnimationAuthoringSession
{
    private sealed class DocumentEntry
    {
        public AnimationControllerDocument Document;
        public string? FilePath;
        public string? LastSavedDigest;
        public readonly AnimationUndoHistory History = new();
        public readonly Dictionary<string, (string PayloadHash, AnimCommitResult Receipt)> Receipts = new(StringComparer.Ordinal);

        public DocumentEntry(AnimationControllerDocument document, string? filePath, string? lastSavedDigest)
        {
            Document = document;
            FilePath = filePath;
            LastSavedDigest = lastSavedDigest;
        }
    }

    private sealed class ApplyOutcome
    {
        public AnimationControllerDocument? Candidate;
        public List<AnimDiffEntry> Diffs = new();
        public List<AnimDiagnostic> Diagnostics = new();
        public List<AnimOperation> InverseOps = new();
        public HashSet<AnimTargetPath> TouchedPaths = new();
        public HashSet<string> CreatedIds = new(StringComparer.Ordinal);
        public HashSet<string> DeletedIds = new(StringComparer.Ordinal);
        public HashSet<string> ReferencedIds = new(StringComparer.Ordinal);
    }

    private readonly Dictionary<string, DocumentEntry> _documents = new(StringComparer.Ordinal);

    public AnimSessionPolicy Policy { get; set; } = new();

    public void Open(AnimationControllerDocument document, string? filePath = null)
    {
        if (document is null) throw new ArgumentNullException(nameof(document));
        if (string.IsNullOrWhiteSpace(document.DocumentId))
            throw new ArgumentException("DocumentId is required.", nameof(document));
        string? digest = (filePath is not null && File.Exists(filePath)) ? ComputeFileDigest(filePath) : null;
        _documents[document.DocumentId] = new DocumentEntry(document.Clone(), filePath, digest);
    }

    public AnimationControllerDocument OpenFile(string filePath)
    {
        string text = File.ReadAllText(filePath, Encoding.UTF8);
        AnimationControllerDocument doc = AnimationControllerDocument.Deserialize(text);
        if (string.IsNullOrWhiteSpace(doc.DocumentId))
            doc.DocumentId = Path.GetFileName(filePath);
        _documents[doc.DocumentId] = new DocumentEntry(doc, filePath, ComputeStringDigest(text));
        return doc.Clone();
    }

    public AnimationControllerDocument? Read(string documentId) =>
        _documents.TryGetValue(documentId, out DocumentEntry? entry) ? entry.Document.Clone() : null;

    public IReadOnlyList<string> ListDocumentIds() =>
        _documents.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray();

    public string? GetFilePath(string documentId) =>
        _documents.TryGetValue(documentId, out DocumentEntry? entry) ? entry.FilePath : null;

    public IReadOnlyList<AnimTransactionRecord> GetHistory(string documentId) =>
        _documents.TryGetValue(documentId, out DocumentEntry? entry) ? entry.History.Records : Array.Empty<AnimTransactionRecord>();

    public IReadOnlyList<AnimDiagnostic> Validate(string documentId)
    {
        if (!_documents.TryGetValue(documentId, out DocumentEntry? entry))
            return new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, documentId, Message: $"Document '{documentId}' is not open.") };
        return AnimationControllerDocument.Validate(entry.Document);
    }

    public AnimPreviewResult PreviewDiff(AnimPreviewRequest request)
    {
        if (!_documents.TryGetValue(request.DocumentId, out DocumentEntry? entry))
        {
            return new AnimPreviewResult
            {
                Ok = false,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, request.DocumentId, Message: $"Document '{request.DocumentId}' is not open.") },
            };
        }

        if (request.ExpectedRevision != entry.Document.Revision)
        {
            List<AnimTargetPath> changed = entry.History.GetChangedPathsSince(request.ExpectedRevision);
            return new AnimPreviewResult
            {
                Ok = false,
                CurrentRevision = entry.Document.Revision,
                ChangedSinceExpected = changed,
                Diagnostics = new[]
                {
                    new AnimDiagnostic(AnimErrorCode.StaleRevision, request.DocumentId, "revision",
                        Expected: request.ExpectedRevision.ToString(CultureInfo.InvariantCulture),
                        Actual: entry.Document.Revision.ToString(CultureInfo.InvariantCulture),
                        Suggestion: "Re-read document and replay preview on current revision.",
                        Message: $"Expected revision {request.ExpectedRevision}, current is {entry.Document.Revision}."),
                },
            };
        }

        AnimScope effectiveScope = request.Actor == AnimActorKind.Ai
            ? AnimScope.Intersect(Policy.AllowedScope, request.Scope)
            : (request.Scope ?? AnimScope.Unrestricted);

        ApplyOutcome outcome = ApplyOperationsToClone(entry.Document, request.Operations, request.Actor, effectiveScope);
        return new AnimPreviewResult
        {
            Ok = outcome.Diagnostics.Count == 0,
            CurrentRevision = entry.Document.Revision,
            CandidateSemanticHash = outcome.Candidate?.ComputeSemanticHash() ?? string.Empty,
            Diffs = outcome.Diffs,
            Diagnostics = outcome.Diagnostics,
        };
    }

    public AnimCommitResult Commit(AnimCommitRequest request)
    {
        if (!_documents.TryGetValue(request.DocumentId, out DocumentEntry? entry))
        {
            return new AnimCommitResult
            {
                Ok = false, RequestId = request.RequestId, Actor = request.Actor,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, request.DocumentId, Message: $"Document '{request.DocumentId}' is not open.") },
            };
        }

        if (string.IsNullOrWhiteSpace(request.RequestId))
        {
            return new AnimCommitResult
            {
                Ok = false, Revision = entry.Document.Revision, Actor = request.Actor,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.ValidationFailed, request.DocumentId, "requestId", Message: "requestId is required for commit.") },
            };
        }

        string payloadHash = ComputeCommitPayloadHash(request);
        if (entry.Receipts.TryGetValue(request.RequestId, out var existing))
        {
            if (string.Equals(existing.PayloadHash, payloadHash, StringComparison.Ordinal))
            {
                return new AnimCommitResult
                {
                    Ok = existing.Receipt.Ok,
                    Replayed = true,
                    Revision = existing.Receipt.Revision,
                    RequestId = existing.Receipt.RequestId,
                    Actor = existing.Receipt.Actor,
                    SemanticHash = existing.Receipt.SemanticHash,
                    Diffs = existing.Receipt.Diffs,
                    Diagnostics = existing.Receipt.Diagnostics,
                };
            }
            return new AnimCommitResult
            {
                Ok = false, Revision = entry.Document.Revision, RequestId = request.RequestId, Actor = request.Actor,
                Diagnostics = new[]
                {
                    new AnimDiagnostic(AnimErrorCode.RequestIdConflict, request.DocumentId, "requestId",
                        Actual: request.RequestId, Suggestion: "Use a new requestId for modified operations.",
                        Message: $"requestId '{request.RequestId}' was already used with different operations."),
                },
            };
        }

        if (AuthorizeWrite(entry, request.Actor, request.RequestId, undoOrRedoTarget: null, writeKind: "commit") is { } authFail)
            return authFail;

        if (request.ExpectedRevision != entry.Document.Revision)
        {
            List<AnimTargetPath> changed = entry.History.GetChangedPathsSince(request.ExpectedRevision);
            return new AnimCommitResult
            {
                Ok = false, Revision = entry.Document.Revision, RequestId = request.RequestId, Actor = request.Actor,
                ChangedSinceExpected = changed,
                Diagnostics = new[]
                {
                    new AnimDiagnostic(AnimErrorCode.StaleRevision, request.DocumentId, "revision",
                        Expected: request.ExpectedRevision.ToString(CultureInfo.InvariantCulture),
                        Actual: entry.Document.Revision.ToString(CultureInfo.InvariantCulture),
                        Suggestion: "Re-read current document revision before committing.",
                        Message: $"Expected revision {request.ExpectedRevision}, current is {entry.Document.Revision}."),
                },
            };
        }

        AnimScope effectiveScope = ResolveEffectiveScope(request.Actor, request.Scope);

        ApplyOutcome outcome = ApplyOperationsToClone(entry.Document, request.Operations, request.Actor, effectiveScope);
        if (outcome.Diagnostics.Count > 0 || outcome.Candidate is null)
        {
            return new AnimCommitResult
            {
                Ok = false, Revision = entry.Document.Revision, RequestId = request.RequestId, Actor = request.Actor,
                Diagnostics = outcome.Diagnostics,
            };
        }

        outcome.Candidate.Revision = entry.Document.Revision + 1UL;
        entry.Document = outcome.Candidate;

        outcome.InverseOps.Reverse();
        var record = new AnimTransactionRecord
        {
            Revision = entry.Document.Revision,
            RequestId = request.RequestId,
            Actor = request.Actor,
            Summary = request.Summary,
            ForwardOps = request.Operations.ToArray(),
            InverseOps = outcome.InverseOps.ToArray(),
            TouchedPaths = outcome.TouchedPaths,
            CreatedIds = outcome.CreatedIds,
            DeletedIds = outcome.DeletedIds,
            ReferencedIds = outcome.ReferencedIds,
        };
        entry.History.Append(record);

        var receipt = new AnimCommitResult
        {
            Ok = true,
            Replayed = false,
            Revision = entry.Document.Revision,
            RequestId = request.RequestId,
            Actor = request.Actor,
            SemanticHash = entry.Document.ComputeSemanticHash(),
            Diffs = outcome.Diffs,
        };
        entry.Receipts[request.RequestId] = (payloadHash, receipt);
        return receipt;
    }

    public AnimCommitResult Undo(AnimUndoRequest request)
    {
        if (!_documents.TryGetValue(request.DocumentId, out DocumentEntry? entry))
        {
            return new AnimCommitResult
            {
                Ok = false, RequestId = request.RequestId, Actor = request.Actor,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, request.DocumentId, Message: $"Document '{request.DocumentId}' is not open.") },
            };
        }

        string payloadHash = ComputeStringDigest($"undo:{request.DocumentId}:{request.Actor}:{request.ExpectedRevision}:{request.TargetRevision}:{request.ActorFilter}");
        if (!string.IsNullOrWhiteSpace(request.RequestId) && entry.Receipts.TryGetValue(request.RequestId, out var existing))
        {
            if (string.Equals(existing.PayloadHash, payloadHash, StringComparison.Ordinal))
            {
                return new AnimCommitResult
                {
                    Ok = existing.Receipt.Ok, Replayed = true, Revision = existing.Receipt.Revision,
                    RequestId = existing.Receipt.RequestId, Actor = existing.Receipt.Actor,
                    SemanticHash = existing.Receipt.SemanticHash, Diffs = existing.Receipt.Diffs,
                };
            }
            return new AnimCommitResult
            {
                Ok = false, Revision = entry.Document.Revision, RequestId = request.RequestId, Actor = request.Actor,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.RequestIdConflict, request.DocumentId, "requestId", Message: $"requestId '{request.RequestId}' conflicts with prior request.") },
            };
        }

        if (AuthorizeWrite(entry, request.Actor, request.RequestId, undoOrRedoTarget: null, writeKind: "undo") is { } policyFail)
            return policyFail;

        if (request.ExpectedRevision != entry.Document.Revision)
        {
            return new AnimCommitResult
            {
                Ok = false, Revision = entry.Document.Revision, RequestId = request.RequestId, Actor = request.Actor,
                ChangedSinceExpected = entry.History.GetChangedPathsSince(request.ExpectedRevision),
                Diagnostics = new[]
                {
                    new AnimDiagnostic(AnimErrorCode.StaleRevision, request.DocumentId, "revision",
                        Expected: request.ExpectedRevision.ToString(CultureInfo.InvariantCulture),
                        Actual: entry.Document.Revision.ToString(CultureInfo.InvariantCulture),
                        Message: $"Expected revision {request.ExpectedRevision}, current is {entry.Document.Revision}."),
                },
            };
        }

        AnimTransactionRecord? target = request.TargetRevision.HasValue
            ? entry.History.FindByRevision(request.TargetRevision.Value)
            : entry.History.FindLatestUndoable(request.ActorFilter);
        if (target is null || target.IsUndone || !target.IsLogicalTransaction)
        {
            return new AnimCommitResult
            {
                Ok = false, Revision = entry.Document.Revision, RequestId = request.RequestId, Actor = request.Actor,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.NothingToUndo, request.DocumentId, Message: "No undoable transaction matches request.") },
            };
        }

        if (AuthorizeWrite(entry, request.Actor, request.RequestId, target, writeKind: "undo") is { } targetAuthFail)
            return targetAuthFail;

        if (entry.History.TryFindUndoConflict(target, out AnimTransactionRecord? conflictTx, out AnimTargetPath conflictPath, out bool isDep))
        {
            AnimErrorCode code = isDep ? AnimErrorCode.UndoDependencyBlocked : AnimErrorCode.UndoConflict;
            return new AnimCommitResult
            {
                Ok = false, Revision = entry.Document.Revision, RequestId = request.RequestId, Actor = request.Actor,
                Diagnostics = new[]
                {
                    new AnimDiagnostic(code, conflictPath.ObjectId, conflictPath.Field,
                        Actual: $"rev {conflictTx!.Revision} ({conflictTx.Actor})",
                        Suggestion: isDep
                            ? $"Remove or undo dependent changes in rev {conflictTx.Revision} first."
                            : $"Undo or reconcile conflicting edit in rev {conflictTx.Revision} first.",
                        Message: $"Cannot selectively undo rev {target.Revision}: later rev {conflictTx.Revision} depends on or modified '{conflictPath.ObjectId}.{conflictPath.Field}'."),
                },
            };
        }

        // Also check structural dependencies in the live document (e.g., human added a transition to an AI-created state).
        List<string> liveDeps = FindLiveDependents(entry.Document, target.CreatedIds);
        if (liveDeps.Count > 0)
        {
            return new AnimCommitResult
            {
                Ok = false, Revision = entry.Document.Revision, RequestId = request.RequestId, Actor = request.Actor,
                Diagnostics = new[]
                {
                    new AnimDiagnostic(AnimErrorCode.UndoDependencyBlocked, liveDeps[0], "dependencies",
                        Actual: string.Join(",", liveDeps),
                        Suggestion: "Remove dependent transitions/defaultState references before undoing.",
                        Message: $"Cannot undo rev {target.Revision}: objects [{string.Join(", ", liveDeps)}] depend on created targets."),
                },
            };
        }

        AnimScope effectiveScope = ResolveEffectiveScope(request.Actor, request.Scope);
        ApplyOutcome outcome = ApplyOperationsToClone(entry.Document, target.InverseOps, request.Actor, effectiveScope);
        if (outcome.Diagnostics.Count > 0 || outcome.Candidate is null)
        {
            return new AnimCommitResult
            {
                Ok = false, Revision = entry.Document.Revision, RequestId = request.RequestId, Actor = request.Actor,
                Diagnostics = outcome.Diagnostics,
            };
        }

        ulong newRev = entry.Document.Revision + 1UL;
        target.IsUndone = true;
        target.UndoneAtRevision = newRev;
        outcome.Candidate.Revision = newRev;
        entry.Document = outcome.Candidate;
        entry.History.Append(new AnimTransactionRecord
        {
            Revision = newRev,
            LastAppliedRevision = newRev,
            RequestId = request.RequestId,
            Actor = request.Actor,
            Summary = $"Undo rev {target.Revision}",
            ForwardOps = target.InverseOps,
            InverseOps = target.ForwardOps,
            TouchedPaths = outcome.TouchedPaths,
            UndoOfRevision = target.Revision,
        });

        var receipt = new AnimCommitResult
        {
            Ok = true, Revision = entry.Document.Revision, RequestId = request.RequestId,
            Actor = request.Actor, SemanticHash = entry.Document.ComputeSemanticHash(), Diffs = outcome.Diffs,
        };
        if (!string.IsNullOrWhiteSpace(request.RequestId)) entry.Receipts[request.RequestId] = (payloadHash, receipt);
        return receipt;
    }

    public AnimCommitResult Redo(AnimUndoRequest request)
    {
        if (!_documents.TryGetValue(request.DocumentId, out DocumentEntry? entry))
        {
            return new AnimCommitResult
            {
                Ok = false, RequestId = request.RequestId, Actor = request.Actor,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, request.DocumentId, Message: $"Document '{request.DocumentId}' is not open.") },
            };
        }

        string payloadHash = ComputeStringDigest($"redo:{request.DocumentId}:{request.Actor}:{request.ExpectedRevision}:{request.TargetRevision}:{request.ActorFilter}");
        if (!string.IsNullOrWhiteSpace(request.RequestId) && entry.Receipts.TryGetValue(request.RequestId, out var existing))
        {
            if (string.Equals(existing.PayloadHash, payloadHash, StringComparison.Ordinal))
            {
                return new AnimCommitResult
                {
                    Ok = existing.Receipt.Ok, Replayed = true, Revision = existing.Receipt.Revision,
                    RequestId = existing.Receipt.RequestId, Actor = existing.Receipt.Actor,
                    SemanticHash = existing.Receipt.SemanticHash, Diffs = existing.Receipt.Diffs,
                };
            }
            return new AnimCommitResult
            {
                Ok = false, Revision = entry.Document.Revision, RequestId = request.RequestId, Actor = request.Actor,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.RequestIdConflict, request.DocumentId, "requestId", Message: $"requestId '{request.RequestId}' conflicts with prior request.") },
            };
        }

        if (AuthorizeWrite(entry, request.Actor, request.RequestId, undoOrRedoTarget: null, writeKind: "redo") is { } policyFail)
            return policyFail;

        if (request.ExpectedRevision != entry.Document.Revision)
        {
            return new AnimCommitResult
            {
                Ok = false, Revision = entry.Document.Revision, RequestId = request.RequestId, Actor = request.Actor,
                ChangedSinceExpected = entry.History.GetChangedPathsSince(request.ExpectedRevision),
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.StaleRevision, request.DocumentId, "revision", Message: $"Expected revision {request.ExpectedRevision}, current is {entry.Document.Revision}.") },
            };
        }

        AnimTransactionRecord? target = request.TargetRevision.HasValue
            ? entry.History.FindByRevision(request.TargetRevision.Value)
            : entry.History.FindLatestRedoable(request.ActorFilter);
        if (target is null || !target.IsUndone || !target.IsLogicalTransaction)
        {
            return new AnimCommitResult
            {
                Ok = false, Revision = entry.Document.Revision, RequestId = request.RequestId, Actor = request.Actor,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.NothingToRedo, request.DocumentId, Message: "No redoable transaction matches request.") },
            };
        }

        if (AuthorizeWrite(entry, request.Actor, request.RequestId, target, writeKind: "redo") is { } targetAuthFail)
            return targetAuthFail;

        if (entry.History.TryFindRedoConflict(target, out AnimTransactionRecord? conflictTx, out AnimTargetPath conflictPath))
        {
            return new AnimCommitResult
            {
                Ok = false, Revision = entry.Document.Revision, RequestId = request.RequestId, Actor = request.Actor,
                Diagnostics = new[]
                {
                    new AnimDiagnostic(AnimErrorCode.UndoConflict, conflictPath.ObjectId, conflictPath.Field,
                        Actual: $"rev {conflictTx!.Revision}",
                        Message: $"Cannot redo rev {target.Revision}: later rev {conflictTx.Revision} modified '{conflictPath.ObjectId}.{conflictPath.Field}'."),
                },
            };
        }

        AnimScope effectiveScope = ResolveEffectiveScope(request.Actor, request.Scope);
        ApplyOutcome outcome = ApplyOperationsToClone(entry.Document, target.ForwardOps, request.Actor, effectiveScope);
        if (outcome.Diagnostics.Count > 0 || outcome.Candidate is null)
        {
            return new AnimCommitResult
            {
                Ok = false, Revision = entry.Document.Revision, RequestId = request.RequestId, Actor = request.Actor,
                Diagnostics = outcome.Diagnostics,
            };
        }

        ulong newRev = entry.Document.Revision + 1UL;
        target.IsUndone = false;
        target.UndoneAtRevision = null;
        target.LastAppliedRevision = newRev;
        outcome.Candidate.Revision = newRev;
        entry.Document = outcome.Candidate;
        entry.History.Append(new AnimTransactionRecord
        {
            Revision = newRev,
            LastAppliedRevision = newRev,
            RequestId = request.RequestId,
            Actor = request.Actor,
            Summary = $"Redo rev {target.Revision}",
            ForwardOps = target.ForwardOps,
            InverseOps = target.InverseOps,
            TouchedPaths = outcome.TouchedPaths,
            RedoOfRevision = target.Revision,
        });

        var receipt = new AnimCommitResult
        {
            Ok = true, Revision = entry.Document.Revision, RequestId = request.RequestId,
            Actor = request.Actor, SemanticHash = entry.Document.ComputeSemanticHash(), Diffs = outcome.Diffs,
        };
        if (!string.IsNullOrWhiteSpace(request.RequestId)) entry.Receipts[request.RequestId] = (payloadHash, receipt);
        return receipt;
    }

    private AnimCommitResult? AuthorizeWrite(
        DocumentEntry entry,
        AnimActorKind actor,
        string requestId,
        AnimTransactionRecord? undoOrRedoTarget,
        string writeKind)
    {
        if (actor == AnimActorKind.Ai && Policy.Mode != AnimPolicyMode.ScopedAutoApply)
        {
            return new AnimCommitResult
            {
                Ok = false, Revision = entry.Document.Revision, RequestId = requestId, Actor = actor,
                Diagnostics = new[]
                {
                    new AnimDiagnostic(AnimErrorCode.ScopeDenied, entry.Document.DocumentId, "policy",
                        Expected: nameof(AnimPolicyMode.ScopedAutoApply), Actual: Policy.Mode.ToString(),
                        Suggestion: "Use preview_diff in ReadOnly/ProposeOnly mode or grant ScopedAutoApply.",
                        Message: $"AI {writeKind} denied under policy mode {Policy.Mode}."),
                },
            };
        }
        if (actor == AnimActorKind.Ai &&
            undoOrRedoTarget is not null &&
            undoOrRedoTarget.Actor == AnimActorKind.Human &&
            !Policy.AllowAiUndoHumanCommits)
        {
            return new AnimCommitResult
            {
                Ok = false, Revision = entry.Document.Revision, RequestId = requestId, Actor = actor,
                Diagnostics = new[]
                {
                    new AnimDiagnostic(AnimErrorCode.ScopeDenied, entry.Document.DocumentId, "actor",
                        Expected: nameof(AnimActorKind.Ai), Actual: undoOrRedoTarget.Actor.ToString(),
                        Suggestion: "Only Human actors can undo/redo Human commits unless AllowAiUndoHumanCommits is granted.",
                        Message: $"AI {writeKind} cannot modify Human transaction rev {undoOrRedoTarget.Revision}."),
                },
            };
        }
        return null;
    }

    private AnimScope ResolveEffectiveScope(AnimActorKind actor, AnimScope? requestedScope) =>
        actor == AnimActorKind.Ai
            ? AnimScope.Intersect(Policy.AllowedScope, requestedScope)
            : (requestedScope ?? AnimScope.Unrestricted);

    public AnimSaveResult Save(string documentId, string? path = null, bool forceOverwrite = false)
    {
        if (!_documents.TryGetValue(documentId, out DocumentEntry? entry))
        {
            return new AnimSaveResult
            {
                Ok = false,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, documentId, Message: $"Document '{documentId}' is not open.") },
            };
        }

        string? targetPath = string.IsNullOrWhiteSpace(path) ? entry.FilePath : path;
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return new AnimSaveResult
            {
                Ok = false,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.IoError, documentId, "path", Message: "Save path is required.") },
            };
        }

        List<AnimDiagnostic> validation = AnimationControllerDocument.Validate(entry.Document);
        if (validation.Count > 0)
            return new AnimSaveResult { Ok = false, Path = targetPath, Diagnostics = validation };

        if (!forceOverwrite && File.Exists(targetPath) && entry.LastSavedDigest is not null)
        {
            string diskDigest = ComputeFileDigest(targetPath);
            if (!string.Equals(diskDigest, entry.LastSavedDigest, StringComparison.Ordinal))
            {
                return new AnimSaveResult
                {
                    Ok = false,
                    Path = targetPath,
                    Diagnostics = new[]
                    {
                        new AnimDiagnostic(AnimErrorCode.DiskModifiedExternally, documentId, "file",
                            Expected: entry.LastSavedDigest, Actual: diskDigest,
                            Suggestion: "Reload from disk or pass forceOverwrite=true after reviewing differences.",
                            Message: $"File '{targetPath}' was modified externally since last open/save."),
                    },
                };
            }
        }

        string serialized = entry.Document.Serialize();
        string? dir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = targetPath + ".tmp." + Guid.NewGuid().ToString("N");
        File.WriteAllText(tmp, serialized, new UTF8Encoding(false));
        File.Move(tmp, targetPath, overwrite: true);

        string savedDigest = ComputeStringDigest(serialized);
        entry.FilePath = targetPath;
        entry.LastSavedDigest = savedDigest;
        return new AnimSaveResult { Ok = true, Path = targetPath, SavedRevision = entry.Document.Revision, FileDigest = savedDigest };
    }

    private static ApplyOutcome ApplyOperationsToClone(
        AnimationControllerDocument source, IReadOnlyList<AnimOperation> ops, AnimActorKind actor, AnimScope scope)
    {
        var outcome = new ApplyOutcome();
        if (ops.Count == 0)
        {
            outcome.Candidate = source.Clone();
            return outcome;
        }

        AnimationControllerDocument clone = source.Clone();
        foreach (AnimOperation op in ops)
        {
            if (!ApplyOne(clone, op, actor, scope, outcome))
                return outcome;
        }

        List<AnimDiagnostic> validation = AnimationControllerDocument.Validate(clone);
        if (validation.Count > 0)
        {
            outcome.Diagnostics.AddRange(validation);
            return outcome;
        }

        outcome.Candidate = clone;
        return outcome;
    }

    private static bool ApplyOne(
        AnimationControllerDocument doc, AnimOperation op, AnimActorKind actor, AnimScope scope, ApplyOutcome o)
    {
        switch (op.Kind)
        {
            case AnimOperationKind.AddParameter:
            {
                if (op.Parameter is null || string.IsNullOrWhiteSpace(op.Parameter.Id))
                    return Fail(o, AnimErrorCode.ValidationFailed, op.TargetId, "parameter", "Parameter definition is required.");
                if (!CheckScope(scope, "parameter", op.Parameter.Id, "add", o)) return false;
                if (doc.Parameters.Any(p => string.Equals(p.Id, op.Parameter.Id, StringComparison.Ordinal)))
                    return Fail(o, AnimErrorCode.DuplicateId, op.Parameter.Id, "id", $"Parameter '{op.Parameter.Id}' already exists.");
                InsertPreservingOrder(doc.Parameters, op.Parameter.Clone(), static p => p.Id, op.InsertIndex, op.InsertBeforeId);
                o.Diffs.Add(new AnimDiffEntry(op.Parameter.Id, "parameter", "add", null, op.Parameter.Name));
                o.TouchedPaths.Add(new AnimTargetPath(op.Parameter.Id, "parameter", "add"));
                o.CreatedIds.Add(op.Parameter.Id);
                o.InverseOps.Add(AnimOperation.RemoveParameter(op.Parameter.Id));
                return true;
            }
            case AnimOperationKind.RemoveParameter:
            {
                if (!CheckScope(scope, "parameter", op.TargetId, "remove", o)) return false;
                int idx = doc.Parameters.FindIndex(p => string.Equals(p.Id, op.TargetId, StringComparison.Ordinal));
                if (idx < 0) return Fail(o, AnimErrorCode.ObjectNotFound, op.TargetId, "parameter", $"Parameter '{op.TargetId}' not found.");
                string? nextId = idx + 1 < doc.Parameters.Count ? doc.Parameters[idx + 1].Id : null;
                AnimParameterDoc removed = doc.Parameters[idx];
                doc.Parameters.RemoveAt(idx);
                o.Diffs.Add(new AnimDiffEntry(removed.Id, "parameter", "remove", removed.Name, null));
                o.TouchedPaths.Add(new AnimTargetPath(removed.Id, "parameter", "remove"));
                o.DeletedIds.Add(removed.Id);
                o.InverseOps.Add(AnimOperation.AddParameter(removed, idx, nextId));
                return true;
            }
            case AnimOperationKind.SetParameterField:
            {
                if (!CheckScope(scope, "parameter", op.TargetId, op.Field, o)) return false;
                AnimParameterDoc? p = doc.Parameters.Find(x => string.Equals(x.Id, op.TargetId, StringComparison.Ordinal));
                if (p is null) return Fail(o, AnimErrorCode.ObjectNotFound, op.TargetId, op.Field, $"Parameter '{op.TargetId}' not found.");
                return SetParameterFieldCore(p, op, o);
            }
            case AnimOperationKind.AddState:
            {
                if (op.State is null || string.IsNullOrWhiteSpace(op.State.Id))
                    return Fail(o, AnimErrorCode.ValidationFailed, op.TargetId, "state", "State definition is required.");
                if (!CheckScope(scope, "state", op.State.Id, "add", o)) return false;
                if (doc.States.Any(s => string.Equals(s.Id, op.State.Id, StringComparison.Ordinal)))
                    return Fail(o, AnimErrorCode.DuplicateId, op.State.Id, "id", $"State '{op.State.Id}' already exists.");
                AnimStateDoc added = op.State.Clone();
                InsertPreservingOrder(doc.States, added, static s => s.Id, op.InsertIndex, op.InsertBeforeId);
                o.Diffs.Add(new AnimDiffEntry(added.Id, "state", "add", null, added.Name));
                o.TouchedPaths.Add(new AnimTargetPath(added.Id, "state", "add"));
                o.CreatedIds.Add(added.Id);
                if (!string.IsNullOrEmpty(added.BlendParameterId)) o.ReferencedIds.Add(added.BlendParameterId);
                // Register nested subtree children (events and blend children) so targeted undo protects later edits (C02).
                foreach (AnimStateEventDoc ev in added.Events)
                {
                    if (string.IsNullOrEmpty(ev.Id)) continue;
                    o.CreatedIds.Add(AnimTargetPath.BuildChildKey("event", added.Id, ev.Id));
                    o.TouchedPaths.Add(new AnimTargetPath(ev.Id, "event", "add", added.Id));
                }
                foreach (AnimBlend1DChildDoc ch in added.BlendChildren)
                {
                    if (string.IsNullOrEmpty(ch.Id)) continue;
                    o.CreatedIds.Add(AnimTargetPath.BuildChildKey("blendChild", added.Id, ch.Id));
                    o.TouchedPaths.Add(new AnimTargetPath(ch.Id, "blendChild", "add", added.Id));
                }
                o.InverseOps.Add(AnimOperation.RemoveState(added.Id));
                return true;
            }
            case AnimOperationKind.RemoveState:
            {
                if (!CheckScope(scope, "state", op.TargetId, "remove", o)) return false;
                if (!CheckLock(doc, actor, AnimLockTargetKind.State, op.TargetId, null, o)) return false;
                int idx = doc.States.FindIndex(s => string.Equals(s.Id, op.TargetId, StringComparison.Ordinal));
                if (idx < 0) return Fail(o, AnimErrorCode.ObjectNotFound, op.TargetId, "state", $"State '{op.TargetId}' not found.");
                string? nextId = idx + 1 < doc.States.Count ? doc.States[idx + 1].Id : null;
                AnimStateDoc removed = doc.States[idx];
                doc.States.RemoveAt(idx);
                o.Diffs.Add(new AnimDiffEntry(removed.Id, "state", "remove", removed.Name, null));
                o.TouchedPaths.Add(new AnimTargetPath(removed.Id, "state", "remove"));
                o.DeletedIds.Add(removed.Id);
                foreach (AnimStateEventDoc ev in removed.Events)
                {
                    if (string.IsNullOrEmpty(ev.Id)) continue;
                    o.DeletedIds.Add(AnimTargetPath.BuildChildKey("event", removed.Id, ev.Id));
                    o.TouchedPaths.Add(new AnimTargetPath(ev.Id, "event", "remove", removed.Id));
                }
                foreach (AnimBlend1DChildDoc ch in removed.BlendChildren)
                {
                    if (string.IsNullOrEmpty(ch.Id)) continue;
                    o.DeletedIds.Add(AnimTargetPath.BuildChildKey("blendChild", removed.Id, ch.Id));
                    o.TouchedPaths.Add(new AnimTargetPath(ch.Id, "blendChild", "remove", removed.Id));
                }
                o.InverseOps.Add(AnimOperation.AddState(removed, idx, nextId));
                return true;
            }
            case AnimOperationKind.SetStateField:
            {
                if (!CheckScope(scope, "state", op.TargetId, op.Field, o)) return false;
                if (!CheckLock(doc, actor, AnimLockTargetKind.State, op.TargetId, null, o)) return false;
                AnimStateDoc? s = doc.States.Find(x => string.Equals(x.Id, op.TargetId, StringComparison.Ordinal));
                if (s is null) return Fail(o, AnimErrorCode.ObjectNotFound, op.TargetId, op.Field, $"State '{op.TargetId}' not found.");
                return SetStateFieldCore(s, op, o);
            }
            case AnimOperationKind.AddTransition:
            {
                if (op.Transition is null || string.IsNullOrWhiteSpace(op.Transition.Id))
                    return Fail(o, AnimErrorCode.ValidationFailed, op.TargetId, "transition", "Transition definition is required.");
                if (!CheckScope(scope, "transition", op.Transition.Id, "add", o)) return false;
                if (doc.Transitions.Any(t => string.Equals(t.Id, op.Transition.Id, StringComparison.Ordinal)))
                    return Fail(o, AnimErrorCode.DuplicateId, op.Transition.Id, "id", $"Transition '{op.Transition.Id}' already exists.");
                InsertPreservingOrder(doc.Transitions, op.Transition.Clone(), static t => t.Id, op.InsertIndex, op.InsertBeforeId);
                if (!op.Transition.IsAnyState) o.ReferencedIds.Add(op.Transition.FromStateId);
                o.ReferencedIds.Add(op.Transition.ToStateId);
                foreach (AnimConditionDoc c in op.Transition.Conditions) o.ReferencedIds.Add(c.ParamId);
                o.Diffs.Add(new AnimDiffEntry(op.Transition.Id, "transition", "add", null, $"{op.Transition.FromStateId}->{op.Transition.ToStateId}"));
                o.TouchedPaths.Add(new AnimTargetPath(op.Transition.Id, "transition", "add"));
                o.CreatedIds.Add(op.Transition.Id);
                o.InverseOps.Add(AnimOperation.RemoveTransition(op.Transition.Id));
                return true;
            }
            case AnimOperationKind.RemoveTransition:
            {
                if (!CheckScope(scope, "transition", op.TargetId, "remove", o)) return false;
                if (!CheckLock(doc, actor, AnimLockTargetKind.Transition, op.TargetId, null, o)) return false;
                int idx = doc.Transitions.FindIndex(t => string.Equals(t.Id, op.TargetId, StringComparison.Ordinal));
                if (idx < 0) return Fail(o, AnimErrorCode.ObjectNotFound, op.TargetId, "transition", $"Transition '{op.TargetId}' not found.");
                string? nextId = idx + 1 < doc.Transitions.Count ? doc.Transitions[idx + 1].Id : null;
                AnimTransitionDoc removed = doc.Transitions[idx];
                doc.Transitions.RemoveAt(idx);
                o.Diffs.Add(new AnimDiffEntry(removed.Id, "transition", "remove", $"{removed.FromStateId}->{removed.ToStateId}", null));
                o.TouchedPaths.Add(new AnimTargetPath(removed.Id, "transition", "remove"));
                o.DeletedIds.Add(removed.Id);
                o.InverseOps.Add(AnimOperation.AddTransition(removed, idx, nextId));
                return true;
            }
            case AnimOperationKind.SetTransitionField:
            {
                if (!CheckScope(scope, "transition", op.TargetId, op.Field, o)) return false;
                if (!CheckLock(doc, actor, AnimLockTargetKind.Transition, op.TargetId, null, o)) return false;
                AnimTransitionDoc? t = doc.Transitions.Find(x => string.Equals(x.Id, op.TargetId, StringComparison.Ordinal));
                if (t is null) return Fail(o, AnimErrorCode.ObjectNotFound, op.TargetId, op.Field, $"Transition '{op.TargetId}' not found.");
                return SetTransitionFieldCore(t, op, o);
            }
            case AnimOperationKind.AddStateEvent:
            {
                if (op.StateEvent is null || string.IsNullOrWhiteSpace(op.StateEvent.Id))
                    return Fail(o, AnimErrorCode.ValidationFailed, op.TargetId, "event", "Event definition is required.");
                if (!CheckScope(scope, "event", op.StateEvent.Id, "add", o)) return false;
                if (!CheckLock(doc, actor, AnimLockTargetKind.State, op.ParentId, null, o)) return false;
                if (!CheckLock(doc, actor, AnimLockTargetKind.EventTrack, op.ParentId, op.StateEvent.TrackName, o)) return false;
                AnimStateDoc? s = doc.States.Find(x => string.Equals(x.Id, op.ParentId, StringComparison.Ordinal));
                if (s is null) return Fail(o, AnimErrorCode.ObjectNotFound, op.ParentId, "state", $"State '{op.ParentId}' not found.");
                InsertPreservingOrder(s.Events, op.StateEvent.Clone(), static e => e.Id, op.InsertIndex, op.InsertBeforeId);
                o.ReferencedIds.Add(op.ParentId);
                o.Diffs.Add(new AnimDiffEntry(op.StateEvent.Id, "event", "add", null, FormatFloat(op.StateEvent.NormalizedTime)));
                o.TouchedPaths.Add(new AnimTargetPath(op.StateEvent.Id, "event", "add", op.ParentId));
                o.CreatedIds.Add(AnimTargetPath.BuildChildKey("event", op.ParentId, op.StateEvent.Id));
                o.InverseOps.Add(AnimOperation.RemoveStateEvent(op.ParentId, op.StateEvent.Id));
                return true;
            }
            case AnimOperationKind.RemoveStateEvent:
            {
                if (!CheckScope(scope, "event", op.TargetId, "remove", o)) return false;
                AnimStateDoc? s = doc.States.Find(x => string.Equals(x.Id, op.ParentId, StringComparison.Ordinal));
                if (s is null) return Fail(o, AnimErrorCode.ObjectNotFound, op.ParentId, "state", $"State '{op.ParentId}' not found.");
                int idx = s.Events.FindIndex(e => string.Equals(e.Id, op.TargetId, StringComparison.Ordinal));
                if (idx < 0) return Fail(o, AnimErrorCode.ObjectNotFound, op.TargetId, "event", $"Event '{op.TargetId}' not found in '{op.ParentId}'.");
                string? nextId = idx + 1 < s.Events.Count ? s.Events[idx + 1].Id : null;
                AnimStateEventDoc removed = s.Events[idx];
                if (!CheckLock(doc, actor, AnimLockTargetKind.State, op.ParentId, null, o)) return false;
                if (!CheckLock(doc, actor, AnimLockTargetKind.EventTrack, op.ParentId, removed.TrackName, o)) return false;
                s.Events.RemoveAt(idx);
                o.ReferencedIds.Add(op.ParentId);
                o.Diffs.Add(new AnimDiffEntry(removed.Id, "event", "remove", FormatFloat(removed.NormalizedTime), null));
                o.TouchedPaths.Add(new AnimTargetPath(removed.Id, "event", "remove", op.ParentId));
                o.DeletedIds.Add(AnimTargetPath.BuildChildKey("event", op.ParentId, removed.Id));
                o.InverseOps.Add(AnimOperation.AddStateEvent(op.ParentId, removed, idx, nextId));
                return true;
            }
            case AnimOperationKind.SetStateEventField:
            {
                if (!CheckScope(scope, "event", op.TargetId, op.Field, o)) return false;
                AnimStateDoc? s = doc.States.Find(x => string.Equals(x.Id, op.ParentId, StringComparison.Ordinal));
                if (s is null) return Fail(o, AnimErrorCode.ObjectNotFound, op.ParentId, "state", $"State '{op.ParentId}' not found.");
                AnimStateEventDoc? ev = s.Events.Find(e => string.Equals(e.Id, op.TargetId, StringComparison.Ordinal));
                if (ev is null) return Fail(o, AnimErrorCode.ObjectNotFound, op.TargetId, op.Field, $"Event '{op.TargetId}' not found.");
                if (!CheckLock(doc, actor, AnimLockTargetKind.State, op.ParentId, null, o)) return false;
                if (!CheckLock(doc, actor, AnimLockTargetKind.EventTrack, op.ParentId, ev.TrackName, o)) return false;
                o.ReferencedIds.Add(op.ParentId);
                return SetStateEventFieldCore(op.ParentId, ev, op, o);
            }
            case AnimOperationKind.SetLock:
            {
                if (actor == AnimActorKind.Ai)
                    return Fail(o, AnimErrorCode.ScopeDenied, op.TargetId, "locks", "AI actors cannot modify locks.");
                if (op.Lock is null) return Fail(o, AnimErrorCode.ValidationFailed, op.TargetId, "locks", "Lock entry required.");
                int idx = doc.Locks.FindIndex(l => l.TargetKind == op.Lock.TargetKind &&
                    string.Equals(l.TargetId, op.Lock.TargetId, StringComparison.Ordinal) &&
                    string.Equals(l.TrackName, op.Lock.TrackName, StringComparison.Ordinal));
                if (op.Unlock)
                {
                    if (idx >= 0)
                    {
                        AnimLockEntry prev = doc.Locks[idx];
                        doc.Locks.RemoveAt(idx);
                        o.Diffs.Add(new AnimDiffEntry(prev.TargetId, "lock", prev.TargetKind.ToString(), "locked", "unlocked"));
                        o.InverseOps.Add(AnimOperation.SetLock(prev, unlock: false));
                    }
                }
                else
                {
                    if (idx < 0)
                    {
                        doc.Locks.Add(op.Lock.Clone());
                        o.Diffs.Add(new AnimDiffEntry(op.Lock.TargetId, "lock", op.Lock.TargetKind.ToString(), "unlocked", "locked"));
                        o.InverseOps.Add(AnimOperation.SetLock(op.Lock, unlock: true));
                    }
                }
                o.TouchedPaths.Add(new AnimTargetPath(op.Lock.TargetId, "lock", op.Lock.TrackName ?? op.Lock.TargetKind.ToString()));
                return true;
            }
            case AnimOperationKind.SetDefaultState:
            {
                if (!CheckScope(scope, "document", doc.DocumentId, "defaultStateId", o)) return false;
                string oldVal = doc.DefaultStateId;
                if (op.ExpectedValue is not null && !string.Equals(oldVal, op.ExpectedValue, StringComparison.Ordinal))
                    return FailPrecondition(o, doc.DocumentId, "defaultStateId", op.ExpectedValue, oldVal);
                doc.DefaultStateId = op.Value ?? op.TargetId;
                o.ReferencedIds.Add(doc.DefaultStateId);
                o.Diffs.Add(new AnimDiffEntry(doc.DocumentId, "document", "defaultStateId", oldVal, doc.DefaultStateId));
                o.TouchedPaths.Add(new AnimTargetPath(doc.DocumentId, "document", "defaultStateId"));
                o.InverseOps.Add(AnimOperation.SetDefaultState(oldVal));
                return true;
            }
            case AnimOperationKind.SetNodeLayout:
            {
                if (!CheckScope(scope, "state", op.TargetId, "layout", o)) return false;
                if (!CheckLock(doc, actor, AnimLockTargetKind.State, op.TargetId, null, o)) return false;
                AnimNodeLayout? existing = doc.Layout.Find(l => string.Equals(l.StateId, op.TargetId, StringComparison.Ordinal));
                float oldX = existing?.X ?? 0.0f;
                float oldY = existing?.Y ?? 0.0f;
                if (existing is null)
                    doc.Layout.Add(new AnimNodeLayout { StateId = op.TargetId, X = op.LayoutX, Y = op.LayoutY });
                else
                {
                    existing.X = op.LayoutX;
                    existing.Y = op.LayoutY;
                }
                o.Diffs.Add(new AnimDiffEntry(op.TargetId, "layout", "position", $"{FormatFloat(oldX)},{FormatFloat(oldY)}", $"{FormatFloat(op.LayoutX)},{FormatFloat(op.LayoutY)}"));
                o.TouchedPaths.Add(new AnimTargetPath(op.TargetId, "layout", "position"));
                o.InverseOps.Add(AnimOperation.SetNodeLayout(op.TargetId, oldX, oldY));
                return true;
            }
            case AnimOperationKind.AddBlendChild:
            {
                if (op.BlendChild is null || string.IsNullOrWhiteSpace(op.BlendChild.Id))
                    return Fail(o, AnimErrorCode.ValidationFailed, op.TargetId, "blendChild", "Blend child definition is required.");
                if (!CheckScope(scope, "state", op.ParentId, "blendChildren", o)) return false;
                if (!CheckLock(doc, actor, AnimLockTargetKind.State, op.ParentId, null, o)) return false;
                AnimStateDoc? s = doc.States.Find(x => string.Equals(x.Id, op.ParentId, StringComparison.Ordinal));
                if (s is null) return Fail(o, AnimErrorCode.ObjectNotFound, op.ParentId, "state", $"State '{op.ParentId}' not found.");
                if (s.BlendChildren.Any(c => string.Equals(c.Id, op.BlendChild.Id, StringComparison.Ordinal)))
                    return Fail(o, AnimErrorCode.DuplicateId, op.BlendChild.Id, "id", $"Blend child '{op.BlendChild.Id}' already exists.");
                InsertPreservingOrder(s.BlendChildren, op.BlendChild.Clone(), static c => c.Id, op.InsertIndex, op.InsertBeforeId);
                o.ReferencedIds.Add(op.ParentId);
                o.Diffs.Add(new AnimDiffEntry(op.BlendChild.Id, "blendChild", "add", null, FormatFloat(op.BlendChild.Threshold)));
                o.TouchedPaths.Add(new AnimTargetPath(op.BlendChild.Id, "blendChild", "add", op.ParentId));
                o.CreatedIds.Add(AnimTargetPath.BuildChildKey("blendChild", op.ParentId, op.BlendChild.Id));
                o.InverseOps.Add(AnimOperation.RemoveBlendChild(op.ParentId, op.BlendChild.Id));
                return true;
            }
            case AnimOperationKind.RemoveBlendChild:
            {
                if (!CheckScope(scope, "state", op.ParentId, "blendChildren", o)) return false;
                if (!CheckLock(doc, actor, AnimLockTargetKind.State, op.ParentId, null, o)) return false;
                AnimStateDoc? s = doc.States.Find(x => string.Equals(x.Id, op.ParentId, StringComparison.Ordinal));
                if (s is null) return Fail(o, AnimErrorCode.ObjectNotFound, op.ParentId, "state", $"State '{op.ParentId}' not found.");
                int idx = s.BlendChildren.FindIndex(c => string.Equals(c.Id, op.TargetId, StringComparison.Ordinal));
                if (idx < 0) return Fail(o, AnimErrorCode.ObjectNotFound, op.TargetId, "blendChild", $"Blend child '{op.TargetId}' not found.");
                string? nextId = idx + 1 < s.BlendChildren.Count ? s.BlendChildren[idx + 1].Id : null;
                AnimBlend1DChildDoc removed = s.BlendChildren[idx];
                s.BlendChildren.RemoveAt(idx);
                o.ReferencedIds.Add(op.ParentId);
                o.Diffs.Add(new AnimDiffEntry(removed.Id, "blendChild", "remove", FormatFloat(removed.Threshold), null));
                o.TouchedPaths.Add(new AnimTargetPath(removed.Id, "blendChild", "remove", op.ParentId));
                o.DeletedIds.Add(AnimTargetPath.BuildChildKey("blendChild", op.ParentId, removed.Id));
                o.InverseOps.Add(AnimOperation.AddBlendChild(op.ParentId, removed, idx, nextId));
                return true;
            }
            case AnimOperationKind.SetBlendChildField:
            {
                if (!CheckScope(scope, "state", op.ParentId, op.Field, o)) return false;
                if (!CheckLock(doc, actor, AnimLockTargetKind.State, op.ParentId, null, o)) return false;
                AnimStateDoc? s = doc.States.Find(x => string.Equals(x.Id, op.ParentId, StringComparison.Ordinal));
                if (s is null) return Fail(o, AnimErrorCode.ObjectNotFound, op.ParentId, "state", $"State '{op.ParentId}' not found.");
                AnimBlend1DChildDoc? ch = s.BlendChildren.Find(c => string.Equals(c.Id, op.TargetId, StringComparison.Ordinal));
                if (ch is null) return Fail(o, AnimErrorCode.ObjectNotFound, op.TargetId, op.Field, $"Blend child '{op.TargetId}' not found.");
                o.ReferencedIds.Add(op.ParentId);
                return SetBlendChildFieldCore(op.ParentId, ch, op, o);
            }
            case AnimOperationKind.SetBoneMask:
            {
                if (op.BoneMask is null || string.IsNullOrWhiteSpace(op.BoneMask.Id))
                    return Fail(o, AnimErrorCode.ValidationFailed, op.TargetId, "boneMask", "BoneMask definition is required.");
                if (!CheckScope(scope, "mask", op.BoneMask.Id, "boneMask", o)) return false;
                if (!CheckLock(doc, actor, AnimLockTargetKind.BoneMask, op.BoneMask.Id, null, o)) return false;
                int idx = doc.BoneMasks.FindIndex(m => string.Equals(m.Id, op.BoneMask.Id, StringComparison.Ordinal));
                if (idx >= 0)
                {
                    AnimBoneMaskDoc prev = doc.BoneMasks[idx].Clone();
                    doc.BoneMasks[idx] = op.BoneMask.Clone();
                    o.Diffs.Add(new AnimDiffEntry(op.BoneMask.Id, "mask", "update", prev.RootBone, op.BoneMask.RootBone));
                    o.InverseOps.Add(AnimOperation.SetBoneMask(prev));
                }
                else
                {
                    InsertPreservingOrder(doc.BoneMasks, op.BoneMask.Clone(), static m => m.Id, op.InsertIndex, op.InsertBeforeId);
                    o.CreatedIds.Add(op.BoneMask.Id);
                    o.Diffs.Add(new AnimDiffEntry(op.BoneMask.Id, "mask", "add", null, op.BoneMask.RootBone));
                    o.InverseOps.Add(AnimOperation.RemoveBoneMask(op.BoneMask.Id));
                }
                o.TouchedPaths.Add(new AnimTargetPath(op.BoneMask.Id, "mask", "boneMask"));
                return true;
            }
            case AnimOperationKind.RemoveBoneMask:
            {
                if (!CheckScope(scope, "mask", op.TargetId, "remove", o)) return false;
                if (!CheckLock(doc, actor, AnimLockTargetKind.BoneMask, op.TargetId, null, o)) return false;
                int idx = doc.BoneMasks.FindIndex(m => string.Equals(m.Id, op.TargetId, StringComparison.Ordinal));
                if (idx < 0) return Fail(o, AnimErrorCode.ObjectNotFound, op.TargetId, "mask", $"BoneMask '{op.TargetId}' not found.");
                string? nextId = idx + 1 < doc.BoneMasks.Count ? doc.BoneMasks[idx + 1].Id : null;
                AnimBoneMaskDoc removed = doc.BoneMasks[idx];
                doc.BoneMasks.RemoveAt(idx);
                o.DeletedIds.Add(removed.Id);
                o.Diffs.Add(new AnimDiffEntry(removed.Id, "mask", "remove", removed.RootBone, null));
                o.TouchedPaths.Add(new AnimTargetPath(removed.Id, "mask", "remove"));
                o.InverseOps.Add(AnimOperation.SetBoneMask(removed, idx, nextId));
                return true;
            }
            case AnimOperationKind.SetSocket:
            {
                if (op.Socket is null || string.IsNullOrWhiteSpace(op.Socket.Id))
                    return Fail(o, AnimErrorCode.ValidationFailed, op.TargetId, "socket", "Socket definition is required.");
                if (!CheckScope(scope, "socket", op.Socket.Id, "socket", o)) return false;
                if (!CheckLock(doc, actor, AnimLockTargetKind.Socket, op.Socket.Id, null, o)) return false;
                int idx = doc.Sockets.FindIndex(s => string.Equals(s.Id, op.Socket.Id, StringComparison.Ordinal));
                if (idx >= 0)
                {
                    AnimBoneSocketDoc prev = doc.Sockets[idx].Clone();
                    doc.Sockets[idx] = op.Socket.Clone();
                    o.Diffs.Add(new AnimDiffEntry(op.Socket.Id, "socket", "update", prev.BoneName, op.Socket.BoneName));
                    o.InverseOps.Add(AnimOperation.SetSocket(prev));
                }
                else
                {
                    InsertPreservingOrder(doc.Sockets, op.Socket.Clone(), static s => s.Id, op.InsertIndex, op.InsertBeforeId);
                    o.CreatedIds.Add(op.Socket.Id);
                    o.Diffs.Add(new AnimDiffEntry(op.Socket.Id, "socket", "add", null, op.Socket.BoneName));
                    o.InverseOps.Add(AnimOperation.RemoveSocket(op.Socket.Id));
                }
                o.TouchedPaths.Add(new AnimTargetPath(op.Socket.Id, "socket", "socket"));
                return true;
            }
            case AnimOperationKind.RemoveSocket:
            {
                if (!CheckScope(scope, "socket", op.TargetId, "remove", o)) return false;
                if (!CheckLock(doc, actor, AnimLockTargetKind.Socket, op.TargetId, null, o)) return false;
                int idx = doc.Sockets.FindIndex(s => string.Equals(s.Id, op.TargetId, StringComparison.Ordinal));
                if (idx < 0) return Fail(o, AnimErrorCode.ObjectNotFound, op.TargetId, "socket", $"Socket '{op.TargetId}' not found.");
                string? nextId = idx + 1 < doc.Sockets.Count ? doc.Sockets[idx + 1].Id : null;
                AnimBoneSocketDoc removed = doc.Sockets[idx];
                doc.Sockets.RemoveAt(idx);
                o.DeletedIds.Add(removed.Id);
                o.Diffs.Add(new AnimDiffEntry(removed.Id, "socket", "remove", removed.BoneName, null));
                o.TouchedPaths.Add(new AnimTargetPath(removed.Id, "socket", "remove"));
                o.InverseOps.Add(AnimOperation.SetSocket(removed, idx, nextId));
                return true;
            }
            case AnimOperationKind.SetOverlaySlot:
            {
                if (!CheckScope(scope, "document", doc.DocumentId, "overlaySlot", o)) return false;
                AnimOverlaySlotDoc? prev = doc.OverlaySlot?.Clone();
                doc.OverlaySlot = op.OverlaySlot?.Clone();
                o.Diffs.Add(new AnimDiffEntry(doc.DocumentId, "document", "overlaySlot", prev?.MaskId, doc.OverlaySlot?.MaskId));
                o.TouchedPaths.Add(new AnimTargetPath(doc.DocumentId, "document", "overlaySlot"));
                o.InverseOps.Add(AnimOperation.SetOverlaySlot(prev));
                return true;
            }
            default:
                return Fail(o, AnimErrorCode.ValidationFailed, op.TargetId, op.Field, $"Unsupported operation '{op.Kind}'.");
        }
    }

    private static bool SetParameterFieldCore(AnimParameterDoc p, AnimOperation op, ApplyOutcome o)
    {
        string? newVal = op.Value;
        string oldVal;
        switch (op.Field)
        {
            case "name":
                oldVal = p.Name;
                if (!CheckExpected(op.ExpectedValue, oldVal, p.Id, op.Field, o)) return false;
                p.Name = newVal ?? string.Empty;
                break;
            case "unit":
                oldVal = p.Unit;
                if (!CheckExpected(op.ExpectedValue, oldVal, p.Id, op.Field, o)) return false;
                p.Unit = newVal ?? string.Empty;
                break;
            case "defaultFloat":
                oldVal = FormatFloat(p.DefaultFloat);
                if (!CheckExpectedFloat(op.ExpectedValue, p.DefaultFloat, p.Id, op.Field, o)) return false;
                if (!float.TryParse(newVal, NumberStyles.Float, CultureInfo.InvariantCulture, out float f))
                    return Fail(o, AnimErrorCode.ValidationFailed, p.Id, op.Field, $"Invalid float '{newVal}'.");
                p.DefaultFloat = f;
                break;
            case "defaultInt":
                oldVal = p.DefaultInt.ToString(CultureInfo.InvariantCulture);
                if (!CheckExpected(op.ExpectedValue, oldVal, p.Id, op.Field, o)) return false;
                if (!int.TryParse(newVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
                    return Fail(o, AnimErrorCode.ValidationFailed, p.Id, op.Field, $"Invalid int '{newVal}'.");
                p.DefaultInt = iv;
                break;
            case "defaultBool":
                oldVal = p.DefaultBool ? "true" : "false";
                if (!CheckExpected(op.ExpectedValue, oldVal, p.Id, op.Field, o)) return false;
                if (!bool.TryParse(newVal, out bool bv))
                    return Fail(o, AnimErrorCode.ValidationFailed, p.Id, op.Field, $"Invalid bool '{newVal}'.");
                p.DefaultBool = bv;
                break;
            default:
                return Fail(o, AnimErrorCode.ValidationFailed, p.Id, op.Field, $"Unknown parameter field '{op.Field}'.");
        }
        o.Diffs.Add(new AnimDiffEntry(p.Id, "parameter", op.Field, oldVal, newVal));
        o.TouchedPaths.Add(new AnimTargetPath(p.Id, "parameter", op.Field));
        o.InverseOps.Add(AnimOperation.SetParameterField(p.Id, op.Field, oldVal));
        return true;
    }

    private static bool SetStateFieldCore(AnimStateDoc s, AnimOperation op, ApplyOutcome o)
    {
        string? newVal = op.Value;
        string oldVal;
        switch (op.Field)
        {
            case "name":
                oldVal = s.Name;
                if (!CheckExpected(op.ExpectedValue, oldVal, s.Id, op.Field, o)) return false;
                s.Name = newVal ?? string.Empty;
                break;
            case "clipRef":
                oldVal = s.ClipRef;
                if (!CheckExpected(op.ExpectedValue, oldVal, s.Id, op.Field, o)) return false;
                s.ClipRef = newVal ?? string.Empty;
                break;
            case "clipId":
                oldVal = s.ClipId;
                if (!CheckExpected(op.ExpectedValue, oldVal, s.Id, op.Field, o)) return false;
                s.ClipId = newVal ?? string.Empty;
                break;
            case "loop":
                oldVal = s.Loop ? "true" : "false";
                if (!CheckExpected(op.ExpectedValue, oldVal, s.Id, op.Field, o)) return false;
                if (!bool.TryParse(newVal, out bool b))
                    return Fail(o, AnimErrorCode.ValidationFailed, s.Id, op.Field, $"Invalid bool '{newVal}'.");
                s.Loop = b;
                break;
            case "speed":
                oldVal = FormatFloat(s.Speed);
                if (!CheckExpectedFloat(op.ExpectedValue, s.Speed, s.Id, op.Field, o)) return false;
                if (!float.TryParse(newVal, NumberStyles.Float, CultureInfo.InvariantCulture, out float f))
                    return Fail(o, AnimErrorCode.ValidationFailed, s.Id, op.Field, $"Invalid float '{newVal}'.");
                s.Speed = f;
                break;
            case "motionKind":
                oldVal = s.MotionKind.ToString();
                if (!CheckExpected(op.ExpectedValue, oldVal, s.Id, op.Field, o)) return false;
                if (!Enum.TryParse<AnimMotionKind>(newVal, ignoreCase: true, out AnimMotionKind mk))
                    return Fail(o, AnimErrorCode.ValidationFailed, s.Id, op.Field, $"Invalid motionKind '{newVal}'.");
                s.MotionKind = mk;
                break;
            case "blendParameterId":
                oldVal = s.BlendParameterId;
                if (!CheckExpected(op.ExpectedValue, oldVal, s.Id, op.Field, o)) return false;
                s.BlendParameterId = newVal ?? string.Empty;
                break;
            case "syncNormalizedPhase":
                oldVal = s.SyncNormalizedPhase ? "true" : "false";
                if (!CheckExpected(op.ExpectedValue, oldVal, s.Id, op.Field, o)) return false;
                if (!bool.TryParse(newVal, out bool sp))
                    return Fail(o, AnimErrorCode.ValidationFailed, s.Id, op.Field, $"Invalid bool '{newVal}'.");
                s.SyncNormalizedPhase = sp;
                break;
            case "eventSourceMode":
                oldVal = s.EventSourceMode.ToString();
                if (!CheckExpected(op.ExpectedValue, oldVal, s.Id, op.Field, o)) return false;
                if (!Enum.TryParse<AnimEventSourceMode>(newVal, ignoreCase: true, out AnimEventSourceMode esm))
                    return Fail(o, AnimErrorCode.ValidationFailed, s.Id, op.Field, $"Invalid eventSourceMode '{newVal}'.");
                s.EventSourceMode = esm;
                break;
            case "cancelsOverlay":
                oldVal = s.CancelsOverlay ? "true" : "false";
                if (!CheckExpected(op.ExpectedValue, oldVal, s.Id, op.Field, o)) return false;
                if (!bool.TryParse(newVal, out bool co))
                    return Fail(o, AnimErrorCode.ValidationFailed, s.Id, op.Field, $"Invalid bool '{newVal}'.");
                s.CancelsOverlay = co;
                break;
            default:
                return Fail(o, AnimErrorCode.ValidationFailed, s.Id, op.Field, $"Unknown state field '{op.Field}'.");
        }
        o.Diffs.Add(new AnimDiffEntry(s.Id, "state", op.Field, oldVal, newVal));
        o.TouchedPaths.Add(new AnimTargetPath(s.Id, "state", op.Field));
        o.InverseOps.Add(AnimOperation.SetStateField(s.Id, op.Field, oldVal));
        return true;
    }

    private static bool SetTransitionFieldCore(AnimTransitionDoc t, AnimOperation op, ApplyOutcome o)
    {
        string? newVal = op.Value;
        string oldVal;
        switch (op.Field)
        {
            case "blendDurationSeconds":
                oldVal = FormatFloat(t.BlendDurationSeconds);
                if (!CheckExpectedFloat(op.ExpectedValue, t.BlendDurationSeconds, t.Id, op.Field, o)) return false;
                if (!float.TryParse(newVal, NumberStyles.Float, CultureInfo.InvariantCulture, out float blend))
                    return Fail(o, AnimErrorCode.ValidationFailed, t.Id, op.Field, $"Invalid float '{newVal}'.");
                t.BlendDurationSeconds = blend;
                break;
            case "hasExitTime":
                oldVal = t.HasExitTime ? "true" : "false";
                if (!CheckExpected(op.ExpectedValue, oldVal, t.Id, op.Field, o)) return false;
                if (!bool.TryParse(newVal, out bool het))
                    return Fail(o, AnimErrorCode.ValidationFailed, t.Id, op.Field, $"Invalid bool '{newVal}'.");
                t.HasExitTime = het;
                break;
            case "exitTimeNormalized":
                oldVal = FormatFloat(t.ExitTimeNormalized);
                if (!CheckExpectedFloat(op.ExpectedValue, t.ExitTimeNormalized, t.Id, op.Field, o)) return false;
                if (!float.TryParse(newVal, NumberStyles.Float, CultureInfo.InvariantCulture, out float et))
                    return Fail(o, AnimErrorCode.ValidationFailed, t.Id, op.Field, $"Invalid float '{newVal}'.");
                t.ExitTimeNormalized = et;
                break;
            case "priority":
                oldVal = t.Priority.ToString(CultureInfo.InvariantCulture);
                if (!CheckExpected(op.ExpectedValue, oldVal, t.Id, op.Field, o)) return false;
                if (!int.TryParse(newVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pr))
                    return Fail(o, AnimErrorCode.ValidationFailed, t.Id, op.Field, $"Invalid int '{newVal}'.");
                t.Priority = pr;
                break;
            case "canTransitionToSelf":
                oldVal = t.CanTransitionToSelf ? "true" : "false";
                if (!CheckExpected(op.ExpectedValue, oldVal, t.Id, op.Field, o)) return false;
                if (!bool.TryParse(newVal, out bool self))
                    return Fail(o, AnimErrorCode.ValidationFailed, t.Id, op.Field, $"Invalid bool '{newVal}'.");
                t.CanTransitionToSelf = self;
                break;
            case "conditions":
                oldVal = JsonSerializer.Serialize(t.Conditions, AnimationControllerDocument.JsonOptions);
                if (!CheckExpected(op.ExpectedValue, oldVal, t.Id, op.Field, o)) return false;
                try
                {
                    List<AnimConditionDoc>? parsedConds = JsonSerializer.Deserialize<List<AnimConditionDoc>>(
                        newVal ?? "[]", AnimationControllerDocument.JsonOptions);
                    if (parsedConds is null)
                        return Fail(o, AnimErrorCode.ValidationFailed, t.Id, op.Field, "Invalid conditions JSON array.");
                    t.Conditions = parsedConds.Select(static c => c.Clone()).ToList();
                }
                catch (Exception ex)
                {
                    return Fail(o, AnimErrorCode.ValidationFailed, t.Id, op.Field, $"Invalid conditions JSON: {ex.Message}");
                }
                break;
            default:
                return Fail(o, AnimErrorCode.ValidationFailed, t.Id, op.Field, $"Unknown transition field '{op.Field}'.");
        }
        o.Diffs.Add(new AnimDiffEntry(t.Id, "transition", op.Field, oldVal, newVal));
        o.TouchedPaths.Add(new AnimTargetPath(t.Id, "transition", op.Field));
        o.InverseOps.Add(AnimOperation.SetTransitionField(t.Id, op.Field, oldVal));
        return true;
    }

    private static bool SetStateEventFieldCore(string stateId, AnimStateEventDoc ev, AnimOperation op, ApplyOutcome o)
    {
        string? newVal = op.Value;
        string oldVal;
        switch (op.Field)
        {
            case "normalizedTime":
                oldVal = FormatFloat(ev.NormalizedTime);
                if (!CheckExpectedFloat(op.ExpectedValue, ev.NormalizedTime, ev.Id, op.Field, o)) return false;
                if (!float.TryParse(newVal, NumberStyles.Float, CultureInfo.InvariantCulture, out float nt))
                    return Fail(o, AnimErrorCode.ValidationFailed, ev.Id, op.Field, $"Invalid float '{newVal}'.");
                ev.NormalizedTime = nt;
                break;
            case "eventId":
                oldVal = ev.EventId.ToString(CultureInfo.InvariantCulture);
                if (!CheckExpected(op.ExpectedValue, oldVal, ev.Id, op.Field, o)) return false;
                if (!int.TryParse(newVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out int eid))
                    return Fail(o, AnimErrorCode.ValidationFailed, ev.Id, op.Field, $"Invalid int '{newVal}'.");
                ev.EventId = eid;
                break;
            case "payload":
                oldVal = ev.Payload.ToString(CultureInfo.InvariantCulture);
                if (!CheckExpected(op.ExpectedValue, oldVal, ev.Id, op.Field, o)) return false;
                if (!int.TryParse(newVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pl))
                    return Fail(o, AnimErrorCode.ValidationFailed, ev.Id, op.Field, $"Invalid int '{newVal}'.");
                ev.Payload = pl;
                break;
            default:
                return Fail(o, AnimErrorCode.ValidationFailed, ev.Id, op.Field, $"Unknown event field '{op.Field}'.");
        }
        o.Diffs.Add(new AnimDiffEntry(ev.Id, "event", op.Field, oldVal, newVal));
        o.TouchedPaths.Add(new AnimTargetPath(ev.Id, "event", op.Field, stateId));
        o.InverseOps.Add(AnimOperation.SetStateEventField(stateId, ev.Id, op.Field, oldVal));
        return true;
    }

    private static bool SetBlendChildFieldCore(string stateId, AnimBlend1DChildDoc ch, AnimOperation op, ApplyOutcome o)
    {
        string? newVal = op.Value;
        string oldVal;
        switch (op.Field)
        {
            case "clipId":
                oldVal = ch.ClipId;
                if (!CheckExpected(op.ExpectedValue, oldVal, ch.Id, op.Field, o)) return false;
                ch.ClipId = newVal ?? string.Empty;
                break;
            case "clipRef":
                oldVal = ch.ClipRef;
                if (!CheckExpected(op.ExpectedValue, oldVal, ch.Id, op.Field, o)) return false;
                ch.ClipRef = newVal ?? string.Empty;
                break;
            case "threshold":
                oldVal = FormatFloat(ch.Threshold);
                if (!CheckExpectedFloat(op.ExpectedValue, ch.Threshold, ch.Id, op.Field, o)) return false;
                if (!float.TryParse(newVal, NumberStyles.Float, CultureInfo.InvariantCulture, out float thr))
                    return Fail(o, AnimErrorCode.ValidationFailed, ch.Id, op.Field, $"Invalid float '{newVal}'.");
                ch.Threshold = thr;
                break;
            case "timeScale":
                oldVal = FormatFloat(ch.TimeScale);
                if (!CheckExpectedFloat(op.ExpectedValue, ch.TimeScale, ch.Id, op.Field, o)) return false;
                if (!float.TryParse(newVal, NumberStyles.Float, CultureInfo.InvariantCulture, out float ts))
                    return Fail(o, AnimErrorCode.ValidationFailed, ch.Id, op.Field, $"Invalid float '{newVal}'.");
                ch.TimeScale = ts;
                break;
            case "phaseOffset":
                oldVal = FormatFloat(ch.PhaseOffset);
                if (!CheckExpectedFloat(op.ExpectedValue, ch.PhaseOffset, ch.Id, op.Field, o)) return false;
                if (!float.TryParse(newVal, NumberStyles.Float, CultureInfo.InvariantCulture, out float po))
                    return Fail(o, AnimErrorCode.ValidationFailed, ch.Id, op.Field, $"Invalid float '{newVal}'.");
                ch.PhaseOffset = po;
                break;
            default:
                return Fail(o, AnimErrorCode.ValidationFailed, ch.Id, op.Field, $"Unknown blend child field '{op.Field}'.");
        }
        o.Diffs.Add(new AnimDiffEntry(ch.Id, "blendChild", op.Field, oldVal, newVal));
        o.TouchedPaths.Add(new AnimTargetPath(ch.Id, "blendChild", op.Field, stateId));
        o.InverseOps.Add(AnimOperation.SetBlendChildField(stateId, ch.Id, op.Field, oldVal));
        return true;
    }

    private static bool CheckScope(AnimScope scope, string aspect, string objectId, string field, ApplyOutcome o)
    {
        if (scope.Allows(aspect, objectId, field)) return true;
        o.Diagnostics.Add(new AnimDiagnostic(AnimErrorCode.ScopeDenied, objectId, field,
            Suggestion: "Stay within authorized scope or request expanded scope from host.",
            Message: $"Operation on {aspect} '{objectId}.{field}' is outside authorized scope."));
        return false;
    }

    private static bool CheckLock(
        AnimationControllerDocument doc, AnimActorKind actor, AnimLockTargetKind kind, string targetId, string? trackName, ApplyOutcome o)
    {
        if (actor == AnimActorKind.Human) return true;
        foreach (AnimLockEntry l in doc.Locks)
        {
            if (l.TargetKind != kind || !string.Equals(l.TargetId, targetId, StringComparison.Ordinal)) continue;
            if (kind == AnimLockTargetKind.EventTrack &&
                l.TrackName is not null &&
                !string.Equals(l.TrackName, trackName, StringComparison.Ordinal))
            {
                continue;
            }
            o.Diagnostics.Add(new AnimDiagnostic(AnimErrorCode.TargetLocked, targetId, trackName ?? kind.ToString(),
                Suggestion: "Do not modify locked region or ask human to unlock it.",
                Message: $"Target '{targetId}' ({kind}) is locked by {l.Owner}: {l.Reason}"));
            return false;
        }
        return true;
    }

    private static bool CheckExpected(string? expected, string actual, string objectId, string field, ApplyOutcome o)
    {
        if (expected is null || string.Equals(expected, actual, StringComparison.Ordinal)) return true;
        return FailPrecondition(o, objectId, field, expected, actual);
    }

    private static bool CheckExpectedFloat(string? expected, float actual, string objectId, string field, ApplyOutcome o)
    {
        if (expected is null) return true;
        if (float.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out float expF) &&
            MathF.Abs(expF - actual) <= 1e-5f)
        {
            return true;
        }
        return FailPrecondition(o, objectId, field, expected, FormatFloat(actual));
    }

    private static bool FailPrecondition(ApplyOutcome o, string objectId, string field, string expected, string actual)
    {
        o.Diagnostics.Add(new AnimDiagnostic(AnimErrorCode.PreconditionMismatch, objectId, field,
            Expected: expected, Actual: actual, Suggestion: "Re-read field value before retrying.",
            Message: $"Precondition mismatch on '{objectId}.{field}': expected '{expected}', actual '{actual}'."));
        return false;
    }

    private static bool Fail(ApplyOutcome o, AnimErrorCode code, string objectId, string field, string message)
    {
        o.Diagnostics.Add(new AnimDiagnostic(code, objectId, field, Message: message));
        return false;
    }

    private static void InsertPreservingOrder<T>(
        List<T> list, T item, Func<T, string> getId, int insertIndex, string? insertBeforeId)
    {
        if (!string.IsNullOrEmpty(insertBeforeId))
        {
            int anchor = list.FindIndex(x => string.Equals(getId(x), insertBeforeId, StringComparison.Ordinal));
            if (anchor >= 0)
            {
                list.Insert(anchor, item);
                return;
            }
        }
        if (insertIndex >= 0 && insertIndex <= list.Count)
        {
            list.Insert(insertIndex, item);
            return;
        }
        list.Add(item);
    }

    private static List<string> FindLiveDependents(AnimationControllerDocument doc, IReadOnlySet<string> createdIds)
    {
        var deps = new List<string>();
        if (createdIds.Count == 0) return deps;
        if (createdIds.Contains(doc.DefaultStateId)) deps.Add("document.defaultStateId");
        if (doc.OverlaySlot is { MaskId.Length: > 0 } slot && createdIds.Contains(slot.MaskId))
            deps.Add("document.overlaySlot");
        foreach (AnimStateDoc s in doc.States)
        {
            if (createdIds.Contains(s.Id)) continue;
            if (!string.IsNullOrEmpty(s.BlendParameterId) && createdIds.Contains(s.BlendParameterId))
                deps.Add(s.Id);
        }
        foreach (AnimTransitionDoc t in doc.Transitions)
        {
            if (createdIds.Contains(t.Id)) continue;
            if ((!t.IsAnyState && createdIds.Contains(t.FromStateId)) ||
                createdIds.Contains(t.ToStateId) ||
                t.Conditions.Any(c => createdIds.Contains(c.ParamId)))
            {
                deps.Add(t.Id);
            }
        }
        return deps;
    }

    private static string FormatFloat(float v) => v.ToString(CultureInfo.InvariantCulture);

    private static string ComputeCommitPayloadHash(AnimCommitRequest req)
    {
        string json = JsonSerializer.Serialize(new
        {
            req.DocumentId,
            req.Actor,
            req.Summary,
            req.Scope,
            req.Operations,
        }, AnimationControllerDocument.JsonOptions);
        return ComputeStringDigest(json);
    }

    private static string ComputeFileDigest(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static string ComputeStringDigest(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
