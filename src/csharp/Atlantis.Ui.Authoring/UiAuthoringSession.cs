using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Animations;
using Atlantis.Ui.Core.Components;
using Atlantis.Ui.Core.Controllers;

namespace Atlantis.Ui.Authoring;

// Single-writer UI document authoring session (not thread-safe; serialize externally via UiAuthoringServer).
public sealed class UiAuthoringSession
{
    public const int DefaultReceiptCapacity = 256;

    private sealed class DocumentState
    {
        public required UiDocument Document { get; set; }
        public required ulong Revision { get; set; }
        public required UiLockSet Locks { get; set; }
        public required UiUndoHistory History { get; init; }
        public string? BackingPath { get; set; }
        public string? LastSavedSha256 { get; set; }
        public ulong NextIdCounter { get; set; } = 1;
        public Dictionary<string, (string PayloadHash, UiCommitReceipt Receipt)> Receipts { get; } = new(StringComparer.Ordinal);
        public Queue<string> ReceiptOrder { get; } = new();
        public Dictionary<string, (string PayloadHash, UiAutoRepairResult Result)> AutoRepairReceipts { get; } = new(StringComparer.Ordinal);
    }

    private readonly Dictionary<string, DocumentState> _docs = new(StringComparer.Ordinal);
    private readonly int _receiptCapacity;

    public UiAuthoringSession(UiWidgetCatalog? catalog = null, UiPortCatalog? ports = null, int receiptCapacity = DefaultReceiptCapacity, UiSessionPolicy? policy = null)
    {
        Catalog = catalog ?? UiWidgetCatalog.Default;
        Ports = ports;
        _receiptCapacity = Math.Max(16, receiptCapacity);
        Policy = policy ?? new UiSessionPolicy();
    }

    public UiWidgetCatalog Catalog { get; private set; }
    public UiPortCatalog? Ports { get; set; }
    public Atlantis.Ui.Core.Bindings.UiProjectCatalog? ProjectCatalog { get; private set; }
    public UiSessionPolicy Policy { get; set; }
    public string? ProjectRoot { get; set; }

    public void ClearProjectCatalog()
    {
        ProjectCatalog = null;
        Catalog = UiWidgetCatalog.Default.CloneWithExtensions();
        Ports = null;
    }

    // Attaches a zero-load ui_catalog.json without mutating UiWidgetCatalog.Default.
    public void AttachProjectCatalog(Atlantis.Ui.Core.Bindings.UiProjectCatalog projectCatalog)
    {
        ProjectCatalog = projectCatalog;
        UiWidgetCatalog extended = UiWidgetCatalog.Default.CloneWithExtensions();
        projectCatalog.Components.RegisterAllInto(extended);
        Catalog = extended;
        Ports = projectCatalog.BuildPortCatalog();
    }

    public IReadOnlyList<string> ListDocumentIds() => _docs.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray();

    public (UiDocument Document, ulong Revision) NewDocument(string documentId, UiCanvas? canvas = null, UiThemeRef? theme = null, string rootType = "Panel")
    {
        if (!UiDocumentCodec.IsValidDocId(documentId))
            throw new ArgumentException($"Invalid document id '{documentId}'.", nameof(documentId));
        var doc = new UiDocument
        {
            Schema = UiDocument.CurrentSchema,
            SchemaVersion = UiDocument.CurrentSchemaVersion,
            Id = documentId,
            Canvas = canvas ?? new UiCanvas(1920, 1080, UiCanvasFit.Contain, true),
            Theme = theme,
            Root = new UiNode { Id = "root", Type = rootType },
        };
        _docs[documentId] = new DocumentState
        {
            Document = doc,
            Revision = 1,
            Locks = new UiLockSet(),
            History = new UiUndoHistory(),
        };
        return (doc.DeepClone(), 1);
    }

    public (UiDocument? Document, ulong Revision, IReadOnlyList<UiDiagnostic> Diagnostics) OpenFile(string path, ulong initialRevision = 1)
    {
        if (!File.Exists(path))
            return (null, 0, new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"UI document not found: {path}") });
        string text = File.ReadAllText(path, Encoding.UTF8);
        return OpenJson(text, path, ComputeSha256(text), initialRevision);
    }

    public (UiDocument? Document, ulong Revision, IReadOnlyList<UiDiagnostic> Diagnostics) OpenJson(
        string json, string? backingPath = null, string? fileSha256 = null, ulong initialRevision = 1)
    {
        UiParseResult parsed = UiDocumentCodec.Parse(json);
        if (parsed.Document is null || parsed.HasErrors)
            return (null, 0, parsed.Diagnostics);

        UiDocument doc = parsed.Document;
        ulong rev = Math.Max(1UL, initialRevision);
        _docs[doc.Id] = new DocumentState
        {
            Document = doc,
            Revision = rev,
            Locks = new UiLockSet(),
            History = new UiUndoHistory(),
            BackingPath = backingPath,
            LastSavedSha256 = fileSha256 ?? (backingPath is not null ? ComputeSha256(json) : null),
        };
        return (doc.DeepClone(), rev, parsed.Diagnostics);
    }

    public bool TryRead(string documentId, out UiDocument? document, out ulong revision, out UiLockSet? locks)
    {
        if (!_docs.TryGetValue(documentId, out DocumentState? state))
        {
            document = null; revision = 0; locks = null;
            return false;
        }
        document = state.Document.DeepClone();
        revision = state.Revision;
        locks = state.Locks.DeepClone();
        return true;
    }

    public UiCommitReceipt? GetReceipt(string documentId, string requestId) =>
        _docs.TryGetValue(documentId, out DocumentState? state) && state.Receipts.TryGetValue(requestId, out var entry)
            ? entry.Receipt
            : null;

    public (bool CanUndo, bool CanRedo, string UndoLabel, string RedoLabel, int UndoDepth, int RedoDepth) GetUndoRedoState(string documentId)
    {
        if (!_docs.TryGetValue(documentId, out DocumentState? state)) return (false, false, "", "", 0, 0);
        UiTransactionRecord? undo = state.History.FindLatestUndoable();
        UiTransactionRecord? redo = state.History.FindLatestRedoable();
        int undoDepth = 0, redoDepth = 0;
        foreach (UiTransactionRecord r in state.History.Records)
        {
            if (r.UndoOfRevision.HasValue) continue;
            if (r.IsUndone) redoDepth++; else undoDepth++;
        }
        return (undo is not null, redo is not null, undo?.Summary ?? "", redo?.Summary ?? "", undoDepth, redoDepth);
    }

    public IReadOnlyList<UiTransactionRecord> GetHistory(string documentId) =>
        _docs.TryGetValue(documentId, out DocumentState? state) ? state.History.Records : Array.Empty<UiTransactionRecord>();

    public string? GetBackingPath(string documentId) =>
        _docs.TryGetValue(documentId, out DocumentState? state) ? state.BackingPath : null;

    public string? GetLastSavedSha256(string documentId) =>
        _docs.TryGetValue(documentId, out DocumentState? state) ? state.LastSavedSha256 : null;

    // Finds an already-open document by canonical disk path so tab switches preserve drafts and history (Spec 0254 R1).
    public bool TryFindOpenDocumentByPath(string path, out string? documentId)
    {
        string full = Path.GetFullPath(path);
        foreach (var kv in _docs)
        {
            if (kv.Value.BackingPath is not null &&
                string.Equals(Path.GetFullPath(kv.Value.BackingPath), full, StringComparison.OrdinalIgnoreCase))
            {
                documentId = kv.Key;
                return true;
            }
        }
        documentId = null;
        return false;
    }

    // Reuses an open document's live draft, revision, locks, and history when revisiting the same file path (Spec 0254 R1).
    public (UiDocument? Document, ulong Revision, bool ReusedExisting, IReadOnlyList<UiDiagnostic> Diagnostics) OpenOrActivateFile(string path, ulong initialRevision = 1)
    {
        if (TryFindOpenDocumentByPath(path, out string? existingId) && existingId is not null &&
            _docs.TryGetValue(existingId, out DocumentState? state))
        {
            return (state.Document.DeepClone(), state.Revision, true, Array.Empty<UiDiagnostic>());
        }
        var (doc, rev, diags) = OpenFile(path, initialRevision);
        return (doc, rev, false, diags);
    }

    // Checks whether a document's backing file changed on disk since open or last save (Spec 0254 R1).
    public bool HasExternalDiskChange(string documentId, out string? currentDiskSha)
    {
        currentDiskSha = null;
        if (!_docs.TryGetValue(documentId, out DocumentState? state) ||
            string.IsNullOrWhiteSpace(state.BackingPath) ||
            state.LastSavedSha256 is null ||
            !File.Exists(state.BackingPath))
            return false;
        currentDiskSha = ComputeSha256(File.ReadAllText(state.BackingPath, Encoding.UTF8));
        return !string.Equals(currentDiskSha, state.LastSavedSha256, StringComparison.Ordinal);
    }

    public bool CloseDocument(string documentId) => _docs.Remove(documentId);

    // Checks whether an already-open document uses documentId with a different canonical backing file path (Spec 0269 R1).
    public bool HasOpenDocumentIdAtDifferentPath(string documentId, string candidatePath, out string? existingBackingPath)
    {
        if (_docs.TryGetValue(documentId, out DocumentState? state))
        {
            existingBackingPath = state.BackingPath;
            if (string.IsNullOrWhiteSpace(state.BackingPath)) return true;
            return !string.Equals(Path.GetFullPath(state.BackingPath), Path.GetFullPath(candidatePath), StringComparison.OrdinalIgnoreCase);
        }
        existingBackingPath = null;
        return false;
    }

    // Allocates an unused document ID so repeated New commands never clobber open drafts (Spec 0254 R1).
    public string NextUniqueDocumentId(string baseId)
    {
        string clean = UiDocumentCodec.IsValidDocId(baseId) ? baseId : "untitled-ui";
        if (!_docs.ContainsKey(clean)) return clean;
        for (int n = 2; n < 10000; ++n)
        {
            string candidate = $"{clean}-{n}";
            if (!_docs.ContainsKey(candidate)) return candidate;
        }
        return $"{clean}-{Guid.NewGuid():N}"[..32];
    }

    // Updates or adds a document state controller inside the single-writer session (Spec 0254 R4).
    public bool SetControllerDefinition(string documentId, Atlantis.Ui.Core.Controllers.UiControllerDefinition controller, out ulong newRevision)
    {
        newRevision = 0;
        if (!_docs.TryGetValue(documentId, out DocumentState? state) || state.Document.IsReadOnlyFutureVersion) return false;
        int idx = state.Document.Controllers.FindIndex(c => string.Equals(c.Name, controller.Name, StringComparison.Ordinal));
        if (idx >= 0) state.Document.Controllers[idx] = controller;
        else state.Document.Controllers.Add(controller);
        state.Revision += 1;
        newRevision = state.Revision;
        return true;
    }

    public bool RemoveController(string documentId, string controllerName, out ulong newRevision)
    {
        newRevision = 0;
        if (!_docs.TryGetValue(documentId, out DocumentState? state) || state.Document.IsReadOnlyFutureVersion) return false;
        int removed = state.Document.Controllers.RemoveAll(c => string.Equals(c.Name, controllerName, StringComparison.Ordinal));
        if (removed == 0) { newRevision = state.Revision; return false; }
        state.Revision += 1;
        newRevision = state.Revision;
        return true;
    }

    // Updates active document theme via unified single-writer transaction history so 1 Undo reverts only the theme (Spec 0269 R5).
    public bool SetDocumentTheme(string documentId, UiThemeRef? theme, out ulong newRevision)
    {
        newRevision = 0;
        if (!_docs.TryGetValue(documentId, out DocumentState? state) || state.Document.IsReadOnlyFutureVersion) return false;
        if (string.Equals(state.Document.Theme?.Specifier, theme?.Specifier, StringComparison.Ordinal))
        {
            newRevision = state.Revision;
            return false;
        }
        var op = new UiOperation { Op = UiOpKind.SetTheme, Theme = theme?.Specifier ?? string.Empty };
        UiCommitReceipt rec = Commit(new UiCommitRequest(documentId, state.Revision, $"set-theme-{state.Revision + 1}-{Guid.NewGuid():N}", new[] { op }, UiActorKind.Human, $"Theme {theme?.Specifier ?? "(none)"}"));
        newRevision = rec.Revision;
        return rec.Ok;
    }

    public UiUpgradeReport PreviewComponentUpgrade(string documentId, string instanceNodeId, string targetSpecifier, string? expectedDigest = null)
    {
        if (!_docs.TryGetValue(documentId, out DocumentState? state))
            return new(false, instanceNodeId, "", targetSpecifier, Array.Empty<string>(), new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"Document '{documentId}' is not open.") });
        if (ProjectCatalog is null || !ProjectCatalog.Components.TryGet(targetSpecifier, out UiComponentDefinition? targetDef) || targetDef is null)
            return new(false, instanceNodeId, "", targetSpecifier, Array.Empty<string>(), new[] { UiDiagnostic.Error(UiErrorCode.MissingComponent, $"Target component '{targetSpecifier}' is not registered.", nodeId: instanceNodeId, property: "component") });
        UiNode? inst = state.Document.Root.FindNode(instanceNodeId);
        UiComponentDefinition? curDef = inst?.Component is not null && ProjectCatalog.Components.TryGet(inst.Component.Specifier, out var cd) ? cd : null;
        return UiComponentUpgrader.CheckUpgrade(state.Document, instanceNodeId, targetDef, Catalog, curDef, expectedDigest);
    }

    public UiProposalResult Propose(UiCommitRequest request)
    {
        TryProposeClone(request, out _, out UiProposalResult result);
        return result;
    }

    public bool TryProposeClone(UiCommitRequest request, out UiDocument? projectedDocument, out UiProposalResult result)
    {
        projectedDocument = null;
        if (!_docs.TryGetValue(request.DocumentId, out DocumentState? state))
        {
            result = new(false, 0, 0, Array.Empty<UiDiffEntry>(), new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"Document '{request.DocumentId}' is not open.") }, new Dictionary<string, string>());
            return false;
        }

        if (state.Document.IsReadOnlyFutureVersion)
        {
            result = new(false, state.Revision, state.Revision, Array.Empty<UiDiffEntry>(), new[] { UiDiagnostic.Error(UiErrorCode.ReadOnlyDocument, "Future-version UI document is read-only.", currentRevision: state.Revision) }, new Dictionary<string, string>());
            return false;
        }

        if (request.ExpectedRevision != state.Revision)
        {
            result = new(false, state.Revision, state.Revision, Array.Empty<UiDiffEntry>(),
                new[] { UiDiagnostic.Error(UiErrorCode.StaleRevision, $"Expected revision {request.ExpectedRevision}, current is {state.Revision}.", currentRevision: state.Revision, suggestion: "Re-read the document and recompute operations.") },
                new Dictionary<string, string>());
            return false;
        }

        UiEditScope? ceiling = request.Actor == UiActorKind.Ai ? Policy.AiScopeCeiling : null;
        var outcome = ApplyOnCopy(state, request.Operations, request.Scope, ceiling, request.Actor, isUndoOrRedo: false, checkProtectedLayout: false);
        result = new(outcome.Ok, state.Revision, outcome.Ok ? state.Revision + 1 : state.Revision, outcome.Diff, outcome.Diagnostics, outcome.Ok ? outcome.MintedRefs : new Dictionary<string, string>());
        if (outcome.Ok) projectedDocument = outcome.NextDocument;
        return outcome.Ok;
    }

    public UiCommitReceipt Commit(UiCommitRequest request)
    {
        if (!_docs.TryGetValue(request.DocumentId, out DocumentState? state))
            return FailedReceipt(request, 0, UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"Document '{request.DocumentId}' is not open."));

        if (string.IsNullOrWhiteSpace(request.RequestId))
            return FailedReceipt(request, state.Revision, UiDiagnostic.Error(UiErrorCode.InvalidDocument, "requestId must be non-empty.", currentRevision: state.Revision));

        string payloadHash = ComputePayloadHash(request);
        if (state.Receipts.TryGetValue(request.RequestId, out var cached))
        {
            if (string.Equals(cached.PayloadHash, payloadHash, StringComparison.Ordinal))
                return cached.Receipt with { ReplayedFromCache = true };
            return FailedReceipt(request, state.Revision,
                UiDiagnostic.Error(UiErrorCode.RequestIdConflict, $"requestId '{request.RequestId}' was already used with a different payload.", currentRevision: state.Revision));
        }

        if (state.Document.IsReadOnlyFutureVersion)
            return FailedReceipt(request, state.Revision, UiDiagnostic.Error(UiErrorCode.ReadOnlyDocument, "Future-version UI document is read-only.", currentRevision: state.Revision));

        if (request.Actor == UiActorKind.Ai && !Policy.AllowAiDraftWrites)
            return FailedReceipt(request, state.Revision, UiDiagnostic.Error(UiErrorCode.AuthorizationRequired, "Session policy forbids AI draft writes.", currentRevision: state.Revision));
        if (request.Actor == UiActorKind.Ai && !Policy.IsDocumentAuthorizedForAi(request.DocumentId, ProjectRoot, out string? docAuthErr, state.BackingPath))
            return FailedReceipt(request, state.Revision, UiDiagnostic.Error(UiErrorCode.AuthorizationRequired, docAuthErr ?? "AI write not authorized for target document.", currentRevision: state.Revision));

        UiEditScope? ceiling = request.Actor == UiActorKind.Ai ? Policy.AiScopeCeiling : null;
        if (request.Actor == UiActorKind.Ai && request.Operations.Count > Policy.MaxAiOperations)
            return FailedReceipt(request, state.Revision, UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Operation count {request.Operations.Count} exceeds session ceiling {Policy.MaxAiOperations}.", currentRevision: state.Revision));

        if (request.ExpectedRevision != state.Revision)
            return FailedReceipt(request, state.Revision,
                UiDiagnostic.Error(UiErrorCode.StaleRevision, $"Expected revision {request.ExpectedRevision}, current is {state.Revision}.", currentRevision: state.Revision, suggestion: "Re-read document at currentRevision and re-propose."));

        var outcome = ApplyOnCopy(state, request.Operations, request.Scope, ceiling, request.Actor, isUndoOrRedo: false, checkProtectedLayout: true);
        if (!outcome.Ok)
            return new(false, request.DocumentId, request.RequestId, state.Revision, false, Array.Empty<UiDiffEntry>(), outcome.Diagnostics, new Dictionary<string, string>());

        // Re-check revision right before atomic swap.
        if (request.ExpectedRevision != state.Revision)
            return FailedReceipt(request, state.Revision, UiDiagnostic.Error(UiErrorCode.StaleRevision, "Revision changed concurrently before swap.", currentRevision: state.Revision));

        state.Document = outcome.NextDocument;
        state.Locks = outcome.NextLocks;
        state.NextIdCounter = outcome.NextIdCounter;
        state.Revision += 1;

        state.History.Append(new UiTransactionRecord
        {
            Revision = state.Revision,
            RequestId = request.RequestId,
            Actor = request.Actor,
            Summary = request.Summary ?? $"{request.Actor}:{request.RequestId}",
            ForwardOps = outcome.ResolvedForwardOps,
            InverseOps = outcome.InverseOps,
            TouchedPaths = outcome.TouchedPaths,
            CreatedNodeIds = outcome.CreatedNodeIds,
            DeletedNodeIds = outcome.DeletedNodeIds,
        });

        var receipt = new UiCommitReceipt(true, request.DocumentId, request.RequestId, state.Revision, false, outcome.Diff, outcome.Diagnostics, outcome.MintedRefs);
        StoreReceipt(state, request.RequestId, payloadHash, receipt);
        return receipt;
    }

    public UiCommitReceipt Undo(string documentId, ulong expectedRevision, string requestId, ulong? targetRevision = null, bool confirmCascade = false, UiActorKind actor = UiActorKind.Human)
    {
        if (!_docs.TryGetValue(documentId, out DocumentState? state))
            return new(false, documentId, requestId, 0, false, Array.Empty<UiDiffEntry>(), new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"Document '{documentId}' is not open.") }, new Dictionary<string, string>());

        string payloadHash = ComputeSha256($"undo|{documentId}|{expectedRevision}|{targetRevision}|{confirmCascade}|{actor}");
        if (state.Receipts.TryGetValue(requestId, out var cached))
            return string.Equals(cached.PayloadHash, payloadHash, StringComparison.Ordinal)
                ? cached.Receipt with { ReplayedFromCache = true }
                : new(false, documentId, requestId, state.Revision, false, Array.Empty<UiDiffEntry>(), new[] { UiDiagnostic.Error(UiErrorCode.RequestIdConflict, $"requestId '{requestId}' conflict.", currentRevision: state.Revision) }, new Dictionary<string, string>());

        if (actor == UiActorKind.Ai && !Policy.AllowAiDraftWrites)
            return new(false, documentId, requestId, state.Revision, false, Array.Empty<UiDiffEntry>(), new[] { UiDiagnostic.Error(UiErrorCode.AuthorizationRequired, "Session policy forbids AI undo writes.", currentRevision: state.Revision) }, new Dictionary<string, string>());
        if (actor == UiActorKind.Ai && !Policy.IsDocumentAuthorizedForAi(documentId, ProjectRoot, out string? undoDocErr, state.BackingPath))
            return new(false, documentId, requestId, state.Revision, false, Array.Empty<UiDiffEntry>(), new[] { UiDiagnostic.Error(UiErrorCode.AuthorizationRequired, undoDocErr ?? "AI undo not authorized for target document.", currentRevision: state.Revision) }, new Dictionary<string, string>());

        if (expectedRevision != state.Revision)
            return new(false, documentId, requestId, state.Revision, false, Array.Empty<UiDiffEntry>(), new[] { UiDiagnostic.Error(UiErrorCode.StaleRevision, $"Expected revision {expectedRevision}, current is {state.Revision}.", currentRevision: state.Revision) }, new Dictionary<string, string>());

        UiActorKind? actorFilter = actor == UiActorKind.Ai && !Policy.AllowAiUndoHuman ? UiActorKind.Ai : null;
        UiTransactionRecord? target = targetRevision.HasValue ? state.History.FindByRevision(targetRevision.Value) : state.History.FindLatestUndoable(actorFilter);
        if (target is null || target.IsUndone || target.UndoOfRevision.HasValue)
            return new(false, documentId, requestId, state.Revision, false, Array.Empty<UiDiffEntry>(), new[] { UiDiagnostic.Error(UiErrorCode.UndoUnavailable, "No matching active transaction to undo.", currentRevision: state.Revision) }, new Dictionary<string, string>());
        if (actor == UiActorKind.Ai && !Policy.AllowAiUndoHuman && target.Actor != UiActorKind.Ai)
            return new(false, documentId, requestId, state.Revision, false, Array.Empty<UiDiffEntry>(), new[] { UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"AI actor cannot undo {target.Actor}-authored transaction r{target.Revision}.", currentRevision: state.Revision) }, new Dictionary<string, string>());

        if (!confirmCascade && state.History.TryFindUndoConflict(target, out UiTransactionRecord? conflictTx, out UiTargetPath path) && conflictTx is not null)
            return new(false, documentId, requestId, state.Revision, false, Array.Empty<UiDiffEntry>(),
                new[] { UiDiagnostic.Error(UiErrorCode.UndoDependencyConflict, $"Undoing r{target.Revision} conflicts with later edit r{conflictTx.Revision} on '{path.NodeId}'.", nodeId: path.NodeId, partId: path.PartId, property: path.Key, currentRevision: state.Revision, suggestion: "Keep later changes or confirm cascade undo.") },
                new Dictionary<string, string>());

        var outcome = ApplyOnCopy(state, target.InverseOps, callerScope: null, ceilingScope: actor == UiActorKind.Ai ? Policy.AiScopeCeiling : null, actor: actor, isUndoOrRedo: actor != UiActorKind.Ai, checkProtectedLayout: true);
        if (!outcome.Ok)
            return new(false, documentId, requestId, state.Revision, false, Array.Empty<UiDiffEntry>(), outcome.Diagnostics, new Dictionary<string, string>());

        state.Document = outcome.NextDocument;
        state.Locks = outcome.NextLocks;
        state.Revision += 1;
        target.IsUndone = true;

        state.History.Append(new UiTransactionRecord
        {
            Revision = state.Revision,
            RequestId = requestId,
            Actor = actor,
            Summary = $"undo:r{target.Revision}",
            ForwardOps = target.InverseOps,
            InverseOps = target.ForwardOps,
            TouchedPaths = outcome.TouchedPaths,
            UndoOfRevision = target.Revision,
        });

        var receipt = new UiCommitReceipt(true, documentId, requestId, state.Revision, false, outcome.Diff, outcome.Diagnostics, new Dictionary<string, string>());
        StoreReceipt(state, requestId, payloadHash, receipt);
        return receipt;
    }

    public UiCommitReceipt Redo(string documentId, ulong expectedRevision, string requestId, ulong? targetRevision = null, UiActorKind actor = UiActorKind.Human)
    {
        if (!_docs.TryGetValue(documentId, out DocumentState? state))
            return new(false, documentId, requestId, 0, false, Array.Empty<UiDiffEntry>(), new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"Document '{documentId}' is not open.") }, new Dictionary<string, string>());

        // Check requestId + payload hash BEFORE revision check for persistent session retry idempotency (Spec 0249 R9).
        string payloadHash = ComputeSha256($"redo|{documentId}|{expectedRevision}|{targetRevision}|{actor}");
        if (!string.IsNullOrWhiteSpace(requestId) && state.Receipts.TryGetValue(requestId, out var cached))
            return string.Equals(cached.PayloadHash, payloadHash, StringComparison.Ordinal)
                ? cached.Receipt with { ReplayedFromCache = true }
                : new(false, documentId, requestId, state.Revision, false, Array.Empty<UiDiffEntry>(), new[] { UiDiagnostic.Error(UiErrorCode.RequestIdConflict, $"requestId '{requestId}' conflict.", currentRevision: state.Revision) }, new Dictionary<string, string>());

        if (actor == UiActorKind.Ai && !Policy.AllowAiDraftWrites)
            return new(false, documentId, requestId, state.Revision, false, Array.Empty<UiDiffEntry>(), new[] { UiDiagnostic.Error(UiErrorCode.AuthorizationRequired, "Session policy forbids AI redo writes.", currentRevision: state.Revision) }, new Dictionary<string, string>());
        if (actor == UiActorKind.Ai && !Policy.IsDocumentAuthorizedForAi(documentId, ProjectRoot, out string? redoDocErr, state.BackingPath))
            return new(false, documentId, requestId, state.Revision, false, Array.Empty<UiDiffEntry>(), new[] { UiDiagnostic.Error(UiErrorCode.AuthorizationRequired, redoDocErr ?? "AI redo not authorized for target document.", currentRevision: state.Revision) }, new Dictionary<string, string>());

        if (expectedRevision != state.Revision)
            return new(false, documentId, requestId, state.Revision, false, Array.Empty<UiDiffEntry>(), new[] { UiDiagnostic.Error(UiErrorCode.StaleRevision, $"Expected revision {expectedRevision}, current is {state.Revision}.", currentRevision: state.Revision) }, new Dictionary<string, string>());

        UiActorKind? actorFilter = actor == UiActorKind.Ai && !Policy.AllowAiUndoHuman ? UiActorKind.Ai : null;
        UiTransactionRecord? target = targetRevision.HasValue ? state.History.FindByRevision(targetRevision.Value) : state.History.FindLatestRedoable(actorFilter);
        if (target is null || !target.IsUndone || target.UndoOfRevision.HasValue)
            return new(false, documentId, requestId, state.Revision, false, Array.Empty<UiDiffEntry>(), new[] { UiDiagnostic.Error(UiErrorCode.RedoUnavailable, "No matching undone transaction to redo.", currentRevision: state.Revision) }, new Dictionary<string, string>());
        if (actor == UiActorKind.Ai && !Policy.AllowAiUndoHuman && target.Actor != UiActorKind.Ai)
            return new(false, documentId, requestId, state.Revision, false, Array.Empty<UiDiffEntry>(), new[] { UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"AI actor cannot redo {target.Actor}-authored transaction r{target.Revision}.", currentRevision: state.Revision) }, new Dictionary<string, string>());

        // Block redo if a later active transaction modified any overlapping target path (Spec 0249 R5).
        if (state.History.TryFindRedoConflict(target, out UiTransactionRecord? conflictTx, out UiTargetPath conflictPath) && conflictTx is not null)
            return new(false, documentId, requestId, state.Revision, false, Array.Empty<UiDiffEntry>(),
                new[] { UiDiagnostic.Error(UiErrorCode.RedoConflict, $"Redoing r{target.Revision} conflicts with later edit r{conflictTx.Revision} on '{conflictPath.NodeId}'.", nodeId: conflictPath.NodeId, partId: conflictPath.PartId, property: conflictPath.Key, currentRevision: state.Revision) },
                new Dictionary<string, string>());

        var outcome = ApplyOnCopy(state, target.ForwardOps, callerScope: null, ceilingScope: actor == UiActorKind.Ai ? Policy.AiScopeCeiling : null, actor: actor, isUndoOrRedo: actor != UiActorKind.Ai, checkProtectedLayout: true);
        if (!outcome.Ok)
            return new(false, documentId, requestId, state.Revision, false, Array.Empty<UiDiffEntry>(), outcome.Diagnostics, new Dictionary<string, string>());

        state.Document = outcome.NextDocument;
        state.Locks = outcome.NextLocks;
        state.Revision += 1;
        target.IsUndone = false;

        var receipt = new UiCommitReceipt(true, documentId, requestId, state.Revision, false, outcome.Diff, outcome.Diagnostics, new Dictionary<string, string>());
        StoreReceipt(state, requestId, payloadHash, receipt);
        return receipt;
    }

    public UiSaveResult Save(string documentId, string? path = null, bool forceOverwrite = false, UiActorKind actor = UiActorKind.Human)
    {
        if (!_docs.TryGetValue(documentId, out DocumentState? state))
            return new(false, documentId, 0, null, null, new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"Document '{documentId}' is not open.") });

        if (actor == UiActorKind.Ai && !Policy.AllowAiDiskSave)
            return new(false, documentId, state.Revision, path ?? state.BackingPath, null, new[] { UiDiagnostic.Error(UiErrorCode.AuthorizationRequired, "Session policy forbids AI disk saves.", currentRevision: state.Revision) });
        if (actor == UiActorKind.Ai && !Policy.IsDocumentAuthorizedForAi(documentId, ProjectRoot, out string? saveDocErr, state.BackingPath))
            return new(false, documentId, state.Revision, path ?? state.BackingPath, null, new[] { UiDiagnostic.Error(UiErrorCode.AuthorizationRequired, saveDocErr ?? "AI save not authorized for target document.", currentRevision: state.Revision) });

        if (state.Document.IsReadOnlyFutureVersion)
            return new(false, documentId, state.Revision, path ?? state.BackingPath, null, new[] { UiDiagnostic.Error(UiErrorCode.ReadOnlyDocument, "Cannot save read-only future-version UI document.", currentRevision: state.Revision) });

        string? targetPath = string.IsNullOrWhiteSpace(path) ? state.BackingPath : path;
        if (string.IsNullOrWhiteSpace(targetPath))
            return new(false, documentId, state.Revision, null, null, new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, "No target file path specified for save.", currentRevision: state.Revision) });

        string? tmp = null;
        try
        {
            if (Directory.Exists(targetPath))
                return new(false, documentId, state.Revision, targetPath, null, new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"Save path '{targetPath}' is a directory.", currentRevision: state.Revision, suggestion: "Choose a file path ending in .ui.json.") });

            string fullTarget = Path.GetFullPath(targetPath);
            bool samePath = state.BackingPath is not null && string.Equals(fullTarget, Path.GetFullPath(state.BackingPath), StringComparison.OrdinalIgnoreCase);
            if (!forceOverwrite && samePath && state.LastSavedSha256 is not null && File.Exists(fullTarget))
            {
                string diskSha = ComputeSha256(File.ReadAllText(fullTarget, Encoding.UTF8));
                if (!string.Equals(diskSha, state.LastSavedSha256, StringComparison.Ordinal))
                    return new(false, documentId, state.Revision, targetPath, null,
                        new[] { UiDiagnostic.Error(UiErrorCode.ExternalFileModified, "File on disk changed externally since open/last save.", currentRevision: state.Revision, suggestion: "Reload from disk or save as a new copy.") });
            }

            string serialized = UiDocumentCodec.Serialize(state.Document);
            string sha = ComputeSha256(serialized);
            string? dir = Path.GetDirectoryName(fullTarget);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            tmp = $"{fullTarget}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
            File.WriteAllText(tmp, serialized, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, fullTarget, overwrite: true);
            tmp = null;

            state.BackingPath = targetPath;
            state.LastSavedSha256 = sha;
            return new(true, documentId, state.Revision, targetPath, sha, Array.Empty<UiDiagnostic>());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (tmp is not null && File.Exists(tmp)) try { File.Delete(tmp); } catch { }
            return new(false, documentId, state.Revision, targetPath, null,
                new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"Save failed for '{targetPath}': {ex.Message}", currentRevision: state.Revision, suggestion: "Verify path permissions or choose another file path and retry.") });
        }
    }

    private sealed class ApplyOutcome
    {
        public required bool Ok { get; init; }
        public required UiDocument NextDocument { get; init; }
        public required UiLockSet NextLocks { get; init; }
        public required ulong NextIdCounter { get; init; }
        public required List<UiDiffEntry> Diff { get; init; }
        public required List<UiDiagnostic> Diagnostics { get; init; }
        public required Dictionary<string, string> MintedRefs { get; init; }
        public required List<UiOperation> ResolvedForwardOps { get; init; }
        public required List<UiOperation> InverseOps { get; init; }
        public required HashSet<UiTargetPath> TouchedPaths { get; init; }
        public required HashSet<string> CreatedNodeIds { get; init; }
        public required HashSet<string> DeletedNodeIds { get; init; }
    }

    private ApplyOutcome ApplyOnCopy(DocumentState state, IReadOnlyList<UiOperation> operations, UiEditScope? callerScope, UiEditScope? ceilingScope, UiActorKind actor, bool isUndoOrRedo, bool checkProtectedLayout)
    {
        UiDocument draft = state.Document.DeepClone();
        UiLockSet locks = state.Locks.DeepClone();
        ulong idCounter = state.NextIdCounter;
        var diff = new List<UiDiffEntry>();
        var diagnostics = new List<UiDiagnostic>();
        var refMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var resolvedForward = new List<UiOperation>(operations.Count);
        var inverse = new List<UiOperation>(operations.Count);
        var touched = new HashSet<UiTargetPath>();
        var created = new HashSet<string>(StringComparer.Ordinal);
        var deleted = new HashSet<string>(StringComparer.Ordinal);

        string ResolveId(string? raw) => raw is not null && raw.StartsWith('$') && refMap.TryGetValue(raw, out string? minted) ? minted : (raw ?? string.Empty);

        string MintId()
        {
            while (true)
            {
                string candidate = $"n_{idCounter++:x6}";
                if (draft.Root.FindNode(candidate) is null) return candidate;
            }
        }

        foreach (UiOperation op in operations)
        {
            if (actor == UiActorKind.Ai && !isUndoOrRedo && !Policy.IsOperationAllowedForAi(op.Op))
            {
                diagnostics.Add(UiDiagnostic.Error(UiErrorCode.AuthorizationRequired, $"AI operation '{op.Op}' is not authorized by session policy.", nodeId: op.Target ?? op.Parent, currentRevision: state.Revision));
                continue;
            }
            switch (op.Op)
            {
                case UiOpKind.Insert:
                {
                    string parentId = ResolveId(op.Parent);
                    UiNode? parent = draft.Root.FindNode(parentId);
                    if (parent is null) { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Parent '{parentId}' not found.", nodeId: parentId, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && (!UiEditScope.AllowsStructure(callerScope, ceilingScope) || !UiEditScope.IsNodeAllowed(draft, parentId, callerScope, ceilingScope)))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Insert under '{parentId}' is outside allowed scope.", nodeId: parentId, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && locks.IsLockedForStructure(draft, parentId, out string? lockOwner))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Parent '{parentId}' is locked by '{lockOwner}'.", nodeId: parentId, currentRevision: state.Revision)); break; }

                    UiNode newNode;
                    if (op.RestoreSnapshot is not null)
                    {
                        newNode = op.RestoreSnapshot.DeepClone();
                    }
                    else
                    {
                        string newId = !string.IsNullOrEmpty(op.ExplicitId) ? op.ExplicitId : MintId();
                        if (!string.IsNullOrEmpty(op.Ref)) refMap[op.Ref] = newId;
                        newNode = new UiNode { Id = newId };
                        if (!string.IsNullOrEmpty(op.NodeType))
                            newNode.Type = op.NodeType;
                        else if (!string.IsNullOrEmpty(op.Component) && UiComponentRef.TryParse(op.Component, op.Digest, out UiComponentRef? compRef))
                            newNode.Component = compRef;
                        else
                        { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, "Insert requires valid 'type' or 'component'.", nodeId: newId, currentRevision: state.Revision)); break; }

                        if (op.Props is not null) foreach (var kv in op.Props) newNode.Props[kv.Key] = kv.Value.DeepClone();
                        if (op.Bindings is not null) foreach (var kv in op.Bindings) newNode.Bindings[kv.Key] = kv.Value;
                        if (op.Events is not null) foreach (var kv in op.Events) newNode.Events[kv.Key] = new UiEventAction(kv.Value);
                    }

                    List<UiNode> container;
                    if (!string.IsNullOrEmpty(op.Slot))
                    {
                        if (!parent.Slots.TryGetValue(op.Slot, out List<UiNode>? slotList))
                        {
                            slotList = new List<UiNode>();
                            parent.Slots[op.Slot] = slotList;
                        }
                        container = slotList;
                        touched.Add(new(parentId, null, "slot", op.Slot));
                    }
                    else
                    {
                        if (parent.IsComponentInstance)
                        { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidHierarchy, $"Component instance '{parentId}' requires a slot.", nodeId: parentId, currentRevision: state.Revision)); break; }
                        container = parent.Children;
                        touched.Add(new(parentId, null, "children", string.Empty));
                    }

                    int insertIdx = op.Index.HasValue ? Math.Clamp(op.Index.Value, 0, container.Count) : container.Count;
                    container.Insert(insertIdx, newNode);
                    created.Add(newNode.Id);
                    touched.Add(new(newNode.Id, null, "node", string.Empty));
                    diff.Add(new("insert", newNode.Id, op.Slot is null ? parentId : $"{parentId}.{op.Slot}"));
                    resolvedForward.Add(op with { Parent = parentId, ExplicitId = newNode.Id, Ref = null, Index = insertIdx, RestoreSnapshot = newNode.DeepClone() });
                    inverse.Add(new UiOperation { Op = UiOpKind.Delete, Target = newNode.Id });
                    break;
                }

                case UiOpKind.Delete:
                {
                    string targetId = ResolveId(op.Target);
                    if (string.Equals(targetId, draft.Root.Id, StringComparison.Ordinal))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidHierarchy, "Cannot delete document root.", nodeId: targetId, currentRevision: state.Revision)); break; }
                    if (!draft.Root.TryFindParent(targetId, out UiNode? parent, out string? slotName, out int oldIdx) || parent is null)
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Node '{targetId}' not found.", nodeId: targetId, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && (!UiEditScope.AllowsStructure(callerScope, ceilingScope) || !UiEditScope.IsNodeAllowed(draft, targetId, callerScope, ceilingScope)))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Delete '{targetId}' is outside allowed scope.", nodeId: targetId, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && locks.IsNodeOrDescendantLockedForStructure(draft, targetId, out string? lockOwner))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Delete blocked by lock on '{lockOwner}'.", nodeId: targetId, currentRevision: state.Revision)); break; }

                    List<UiNode> container = slotName is null ? parent.Children : parent.Slots[slotName];
                    UiNode snapshot = container[oldIdx].DeepClone();
                    container.RemoveAt(oldIdx);
                    deleted.Add(targetId);
                    touched.Add(new(targetId, null, "node", string.Empty));
                    touched.Add(new(parent.Id, null, slotName is null ? "children" : "slot", slotName ?? string.Empty));
                    diff.Add(new("delete", targetId, parent.Id));
                    resolvedForward.Add(new UiOperation { Op = UiOpKind.Delete, Target = targetId });
                    inverse.Add(new UiOperation { Op = UiOpKind.Insert, Parent = parent.Id, Slot = slotName, Index = oldIdx, ExplicitId = targetId, RestoreSnapshot = snapshot });
                    break;
                }

                case UiOpKind.Move:
                {
                    string targetId = ResolveId(op.Target);
                    string newParentId = ResolveId(op.Parent);
                    if (!draft.Root.TryFindParent(targetId, out UiNode? oldParent, out string? oldSlot, out int oldIdx) || oldParent is null)
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Node '{targetId}' not found.", nodeId: targetId, currentRevision: state.Revision)); break; }
                    UiNode? newParent = draft.Root.FindNode(newParentId);
                    if (newParent is null)
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"New parent '{newParentId}' not found.", nodeId: newParentId, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && (!UiEditScope.AllowsStructure(callerScope, ceilingScope) || !UiEditScope.IsNodeAllowed(draft, targetId, callerScope, ceilingScope) || !UiEditScope.IsNodeAllowed(draft, newParentId, callerScope, ceilingScope)))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Move '{targetId}' is outside allowed scope.", nodeId: targetId, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && (locks.IsNodeOrDescendantLockedForStructure(draft, targetId, out string? l1) || locks.IsLockedForStructure(draft, newParentId, out l1)))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Move blocked by lock on '{l1}'.", nodeId: targetId, currentRevision: state.Revision)); break; }

                    List<UiNode> oldList = oldSlot is null ? oldParent.Children : oldParent.Slots[oldSlot];
                    UiNode moving = oldList[oldIdx];
                    if (moving.FindNode(newParentId) is not null)
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidHierarchy, "Cannot move a node into its own subtree.", nodeId: targetId, currentRevision: state.Revision)); break; }
                    oldList.RemoveAt(oldIdx);

                    List<UiNode> newList = op.Slot is null ? newParent.Children : (newParent.Slots.TryGetValue(op.Slot, out var sl) ? sl : newParent.Slots[op.Slot] = new List<UiNode>());
                    int newIdx = op.Index.HasValue ? Math.Clamp(op.Index.Value, 0, newList.Count) : newList.Count;
                    newList.Insert(newIdx, moving);
                    touched.Add(new(targetId, null, "move", string.Empty));
                    touched.Add(new(oldParent.Id, null, oldSlot is null ? "children" : "slot", oldSlot ?? string.Empty));
                    touched.Add(new(newParentId, null, op.Slot is null ? "children" : "slot", op.Slot ?? string.Empty));
                    diff.Add(new("move", targetId, newParentId));
                    resolvedForward.Add(new UiOperation { Op = UiOpKind.Move, Target = targetId, Parent = newParentId, Slot = op.Slot, Index = newIdx });
                    inverse.Add(new UiOperation { Op = UiOpKind.Move, Target = targetId, Parent = oldParent.Id, Slot = oldSlot, Index = oldIdx });
                    break;
                }

                case UiOpKind.Reorder:
                {
                    string targetId = ResolveId(op.Target);
                    if (!draft.Root.TryFindParent(targetId, out UiNode? parent, out string? slotName, out int oldIdx) || parent is null)
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Node '{targetId}' not found.", nodeId: targetId, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && (!UiEditScope.AllowsStructure(callerScope, ceilingScope) || !UiEditScope.IsNodeAllowed(draft, targetId, callerScope, ceilingScope)))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Reorder '{targetId}' is outside allowed scope.", nodeId: targetId, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && locks.IsLockedForStructure(draft, targetId, out string? lockOwner))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Reorder blocked by lock on '{lockOwner}'.", nodeId: targetId, currentRevision: state.Revision)); break; }

                    List<UiNode> list = slotName is null ? parent.Children : parent.Slots[slotName];
                    UiNode item = list[oldIdx];
                    list.RemoveAt(oldIdx);
                    int newIdx = Math.Clamp(op.Index ?? list.Count, 0, list.Count);
                    list.Insert(newIdx, item);
                    touched.Add(new(parent.Id, null, slotName is null ? "children" : "slot", slotName ?? string.Empty));
                    diff.Add(new("reorder", targetId, $"{oldIdx}->{newIdx}"));
                    resolvedForward.Add(new UiOperation { Op = UiOpKind.Reorder, Target = targetId, Index = newIdx });
                    inverse.Add(new UiOperation { Op = UiOpKind.Reorder, Target = targetId, Index = oldIdx });
                    break;
                }

                case UiOpKind.SetProperty:
                {
                    string targetId = ResolveId(op.Target);
                    UiNode? node = draft.Root.FindNode(targetId);
                    if (node is null) { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Node '{targetId}' not found.", nodeId: targetId, currentRevision: state.Revision)); break; }
                    if (string.IsNullOrEmpty(op.Property) || op.Value is null) { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, "SetProperty requires property and value.", nodeId: targetId, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && (!UiEditScope.IsNodeAllowed(draft, targetId, callerScope, ceilingScope, op.PartId) || !UiEditScope.IsPropertyAllowed(op.Property, callerScope, ceilingScope)))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Property '{op.Property}' on '{targetId}' is outside allowed scope.", nodeId: targetId, partId: op.PartId, property: op.Property, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && locks.IsLockedForProperty(draft, targetId, op.Property, out string? lockOwner, op.PartId))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Property '{op.Property}' on '{targetId}' is locked by '{lockOwner}'.", nodeId: targetId, partId: op.PartId, property: op.Property, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && actor == UiActorKind.Ai && op.PartId is null && locks.HasLayoutLockedDescendant(draft, targetId, op.Property, out string? lockedChild))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Layout edit '{op.Property}' on '{targetId}' is blocked by locked descendant '{lockedChild}'.", nodeId: targetId, property: op.Property, currentRevision: state.Revision)); break; }

                    Dictionary<string, UiPropValue> map = op.PartId is null
                        ? node.Props
                        : (node.Overrides.TryGetValue(op.PartId, out var om) ? om : node.Overrides[op.PartId] = new Dictionary<string, UiPropValue>(StringComparer.Ordinal));

                    bool hadPrev = map.TryGetValue(op.Property, out UiPropValue? prevVal);
                    map[op.Property] = op.Value.DeepClone();
                    touched.Add(new(targetId, op.PartId, "prop", op.Property));
                    diff.Add(new("setProp", targetId, op.PartId is null ? op.Property : $"{op.PartId}.{op.Property}"));
                    resolvedForward.Add(op with { Target = targetId, Value = op.Value.DeepClone() });
                    inverse.Add(hadPrev && prevVal is not null
                        ? new UiOperation { Op = UiOpKind.SetProperty, Target = targetId, PartId = op.PartId, Property = op.Property, Value = prevVal.DeepClone() }
                        : new UiOperation { Op = UiOpKind.ClearOverride, Target = targetId, PartId = op.PartId, Property = op.Property });
                    break;
                }

                case UiOpKind.ClearOverride:
                {
                    string targetId = ResolveId(op.Target);
                    UiNode? node = draft.Root.FindNode(targetId);
                    if (node is null) { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Node '{targetId}' not found.", nodeId: targetId, currentRevision: state.Revision)); break; }
                    if (string.IsNullOrEmpty(op.Property)) { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, "ClearOverride requires property.", nodeId: targetId, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && (!UiEditScope.IsNodeAllowed(draft, targetId, callerScope, ceilingScope, op.PartId) || !UiEditScope.IsPropertyAllowed(op.Property, callerScope, ceilingScope)))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"ClearOverride '{op.Property}' on '{targetId}' is outside allowed scope.", nodeId: targetId, partId: op.PartId, property: op.Property, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && locks.IsLockedForProperty(draft, targetId, op.Property, out string? lockOwner, op.PartId))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Property '{op.Property}' on '{targetId}' is locked by '{lockOwner}'.", nodeId: targetId, partId: op.PartId, property: op.Property, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && actor == UiActorKind.Ai && op.PartId is null && locks.HasLayoutLockedDescendant(draft, targetId, op.Property, out string? lockedChild))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Layout edit '{op.Property}' on '{targetId}' is blocked by locked descendant '{lockedChild}'.", nodeId: targetId, property: op.Property, currentRevision: state.Revision)); break; }

                    Dictionary<string, UiPropValue>? map = op.PartId is null ? node.Props : (node.Overrides.TryGetValue(op.PartId, out var om) ? om : null);
                    if (map is not null && map.TryGetValue(op.Property, out UiPropValue? prevVal))
                    {
                        map.Remove(op.Property);
                        if (op.PartId is not null && map.Count == 0) node.Overrides.Remove(op.PartId);
                        touched.Add(new(targetId, op.PartId, "prop", op.Property));
                        diff.Add(new("clearOverride", targetId, op.PartId is null ? op.Property : $"{op.PartId}.{op.Property}"));
                        resolvedForward.Add(op with { Target = targetId });
                        inverse.Add(new UiOperation { Op = UiOpKind.SetProperty, Target = targetId, PartId = op.PartId, Property = op.Property, Value = prevVal.DeepClone() });
                    }
                    break;
                }

                case UiOpKind.BindData:
                {
                    string targetId = ResolveId(op.Target);
                    UiNode? node = draft.Root.FindNode(targetId);
                    if (node is null) { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Node '{targetId}' not found.", nodeId: targetId, currentRevision: state.Revision)); break; }
                    if (string.IsNullOrWhiteSpace(op.Port) || string.IsNullOrWhiteSpace(op.Source))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.MissingBinding, "BindData requires non-empty port and source.", nodeId: targetId, property: op.Port, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && (!UiEditScope.AllowsBindings(callerScope, ceilingScope) || !UiEditScope.IsNodeAllowed(draft, targetId, callerScope, ceilingScope)))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"BindData on '{targetId}' is outside allowed scope.", nodeId: targetId, property: op.Port, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && locks.IsLockedForContent(draft, targetId, out string? lockOwner))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Bindings on '{targetId}' are locked by '{lockOwner}'.", nodeId: targetId, property: op.Port, currentRevision: state.Revision)); break; }

                    bool hadPrev = node.Bindings.TryGetValue(op.Port, out string? prevSrc);
                    node.Bindings[op.Port] = op.Source;
                    touched.Add(new(targetId, null, "bindData", op.Port));
                    diff.Add(new("bindData", targetId, $"{op.Port}={op.Source}"));
                    resolvedForward.Add(op with { Target = targetId });
                    inverse.Add(hadPrev && prevSrc is not null
                        ? new UiOperation { Op = UiOpKind.BindData, Target = targetId, Port = op.Port, Source = prevSrc }
                        : new UiOperation { Op = UiOpKind.Unbind, Target = targetId, UnbindKind = "data", UnbindKey = op.Port });
                    break;
                }

                case UiOpKind.BindAction:
                {
                    string targetId = ResolveId(op.Target);
                    UiNode? node = draft.Root.FindNode(targetId);
                    if (node is null) { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Node '{targetId}' not found.", nodeId: targetId, currentRevision: state.Revision)); break; }
                    if (string.IsNullOrWhiteSpace(op.Event) || string.IsNullOrWhiteSpace(op.Action))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.MissingBinding, "BindAction requires non-empty event and action.", nodeId: targetId, property: op.Event, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && (!UiEditScope.AllowsBindings(callerScope, ceilingScope) || !UiEditScope.IsNodeAllowed(draft, targetId, callerScope, ceilingScope)))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"BindAction on '{targetId}' is outside allowed scope.", nodeId: targetId, property: op.Event, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && locks.IsLockedForContent(draft, targetId, out string? lockOwner))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Events on '{targetId}' are locked by '{lockOwner}'.", nodeId: targetId, property: op.Event, currentRevision: state.Revision)); break; }

                    bool hadPrev = node.Events.TryGetValue(op.Event, out UiEventAction? prevAct);
                    node.Events[op.Event] = new UiEventAction(op.Action);
                    touched.Add(new(targetId, null, "bindAction", op.Event));
                    diff.Add(new("bindAction", targetId, $"{op.Event}->{op.Action}"));
                    resolvedForward.Add(op with { Target = targetId });
                    inverse.Add(hadPrev && prevAct is not null
                        ? new UiOperation { Op = UiOpKind.BindAction, Target = targetId, Event = op.Event, Action = prevAct.Action }
                        : new UiOperation { Op = UiOpKind.Unbind, Target = targetId, UnbindKind = "action", UnbindKey = op.Event });
                    break;
                }

                case UiOpKind.Unbind:
                {
                    string targetId = ResolveId(op.Target);
                    UiNode? node = draft.Root.FindNode(targetId);
                    if (node is null) { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Node '{targetId}' not found.", nodeId: targetId, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && (!UiEditScope.AllowsBindings(callerScope, ceilingScope) || !UiEditScope.IsNodeAllowed(draft, targetId, callerScope, ceilingScope)))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Unbind on '{targetId}' is outside allowed scope.", nodeId: targetId, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && locks.IsLockedForContent(draft, targetId, out string? lockOwner))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Unbind on '{targetId}' blocked by '{lockOwner}'.", nodeId: targetId, currentRevision: state.Revision)); break; }

                    if (op.UnbindKind == "data" && op.UnbindKey is not null && node.Bindings.TryGetValue(op.UnbindKey, out string? oldSrc))
                    {
                        node.Bindings.Remove(op.UnbindKey);
                        touched.Add(new(targetId, null, "bindData", op.UnbindKey));
                        diff.Add(new("unbindData", targetId, op.UnbindKey));
                        resolvedForward.Add(op with { Target = targetId });
                        inverse.Add(new UiOperation { Op = UiOpKind.BindData, Target = targetId, Port = op.UnbindKey, Source = oldSrc });
                    }
                    else if (op.UnbindKind == "action" && op.UnbindKey is not null && node.Events.TryGetValue(op.UnbindKey, out UiEventAction? oldAct))
                    {
                        node.Events.Remove(op.UnbindKey);
                        touched.Add(new(targetId, null, "bindAction", op.UnbindKey));
                        diff.Add(new("unbindAction", targetId, op.UnbindKey));
                        resolvedForward.Add(op with { Target = targetId });
                        inverse.Add(new UiOperation { Op = UiOpKind.BindAction, Target = targetId, Event = op.UnbindKey, Action = oldAct.Action });
                    }
                    break;
                }

                case UiOpKind.SetLock:
                {
                    string targetId = ResolveId(op.Target);
                    bool targetExists = draft.Root.FindNode(targetId) is not null ||
                        (targetId.Contains('/') && draft.Root.FindNode(targetId[..targetId.IndexOf('/')]) is not null);
                    if (!targetExists) { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Node '{targetId}' not found.", nodeId: targetId, currentRevision: state.Revision)); break; }
                    if (actor == UiActorKind.Ai && op.Locked == false)
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ScopeViolation, "AI actor cannot unlock author locks.", nodeId: targetId, currentRevision: state.Revision)); break; }
                    UiLockScope ls = op.LockScope ?? UiLockScope.Subtree;
                    bool prevLocked = locks.HasLock(targetId, ls);
                    bool nextLocked = op.Locked ?? true;
                    locks.SetLock(targetId, ls, nextLocked);
                    touched.Add(new(targetId, null, "lock", ls.ToString()));
                    diff.Add(new("setLock", targetId, $"{ls}={nextLocked}"));
                    resolvedForward.Add(op with { Target = targetId, LockScope = ls, Locked = nextLocked });
                    inverse.Add(new UiOperation { Op = UiOpKind.SetLock, Target = targetId, LockScope = ls, Locked = prevLocked });
                    break;
                }

                case UiOpKind.UpgradeComponent:
                {
                    string targetId = ResolveId(op.Target);
                    UiNode? node = draft.Root.FindNode(targetId);
                    if (node is null || !node.IsComponentInstance || node.Component is null)
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Component instance '{targetId}' not found.", nodeId: targetId, currentRevision: state.Revision)); break; }
                    if (string.IsNullOrWhiteSpace(op.Component))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, "UpgradeComponent requires target 'component' specifier.", nodeId: targetId, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && (!UiEditScope.AllowsStructure(callerScope, ceilingScope) || !UiEditScope.IsNodeAllowed(draft, targetId, callerScope, ceilingScope)))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Upgrade '{targetId}' is outside allowed scope.", nodeId: targetId, currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && locks.IsNodeOrDescendantLockedForStructure(draft, targetId, out string? lockOwner))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Upgrade on '{targetId}' is blocked by lock on '{lockOwner}'.", nodeId: targetId, currentRevision: state.Revision)); break; }

                    if (ProjectCatalog is null || !ProjectCatalog.Components.TryGet(op.Component, out UiComponentDefinition? targetDef) || targetDef is null)
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.MissingComponent, $"Target component '{op.Component}' is not registered.", nodeId: targetId, property: "component", currentRevision: state.Revision)); break; }

                    UiComponentRef prevRef = node.Component;
                    ProjectCatalog.Components.TryGet(prevRef.Specifier, out UiComponentDefinition? curDef);
                    UiUpgradeReport report = UiComponentUpgrader.CheckUpgrade(draft, targetId, targetDef, Catalog, curDef, op.Digest);
                    if (!report.CanUpgrade)
                    {
                        foreach (UiDiagnostic c in report.Conflicts) diagnostics.Add(c with { CurrentRevision = state.Revision });
                        break;
                    }

                    node.Component = new UiComponentRef(targetDef.Id, targetDef.Version, targetDef.Digest);
                    touched.Add(new(targetId, null, "component", targetDef.Specifier));
                    diff.Add(new("upgradeComponent", targetId, $"{prevRef.Specifier}->{targetDef.Specifier}"));
                    resolvedForward.Add(op with { Target = targetId, Component = targetDef.Specifier, Digest = targetDef.Digest });
                    inverse.Add(new UiOperation { Op = UiOpKind.UpgradeComponent, Target = targetId, Component = prevRef.Specifier, Digest = prevRef.Digest ?? curDef?.Digest });
                    break;
                }

                case UiOpKind.SetController:
                {
                    if (op.Controller is null || string.IsNullOrWhiteSpace(op.Controller.Name))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, "SetController requires a named controller definition.", currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && !UiEditScope.AllowsStructure(callerScope, ceilingScope))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"SetController '{op.Controller.Name}' is outside allowed scope.", property: op.Controller.Name, currentRevision: state.Revision)); break; }
                    bool blocked = false;
                    if (!isUndoOrRedo)
                    {
                        foreach (UiControllerGear g in op.Controller.Gears)
                        {
                            if (string.IsNullOrEmpty(g.Target)) continue;
                            if (!UiEditScope.IsNodeAllowed(draft, g.Target, callerScope, ceilingScope))
                            { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Controller gear target '{g.Target}' is outside allowed scope.", nodeId: g.Target, property: g.Property, currentRevision: state.Revision)); blocked = true; break; }
                            if (locks.IsLockedForProperty(draft, g.Target, g.Property, out string? lOwner))
                            { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Controller gear target '{g.Target}.{g.Property}' is locked by '{lOwner}'.", nodeId: g.Target, property: g.Property, currentRevision: state.Revision)); blocked = true; break; }
                        }
                    }
                    if (blocked) break;

                    int existingIdx = draft.Controllers.FindIndex(c => string.Equals(c.Name, op.Controller.Name, StringComparison.Ordinal));
                    UiControllerDefinition? prevCtrl = existingIdx >= 0 ? draft.Controllers[existingIdx].DeepClone() : null;
                    UiControllerDefinition nextCtrl = op.Controller.DeepClone();
                    if (existingIdx >= 0) draft.Controllers[existingIdx] = nextCtrl;
                    else draft.Controllers.Add(nextCtrl);

                    touched.Add(new(draft.Root.Id, null, "controller", nextCtrl.Name));
                    diff.Add(new("setController", nextCtrl.Name, $"{nextCtrl.Pages.Count} page(s), {nextCtrl.Gears.Count} gear(s)"));
                    resolvedForward.Add(op with { Controller = nextCtrl.DeepClone() });
                    inverse.Add(prevCtrl is not null
                        ? new UiOperation { Op = UiOpKind.SetController, Controller = prevCtrl }
                        : new UiOperation { Op = UiOpKind.RemoveController, ControllerName = nextCtrl.Name });
                    break;
                }

                case UiOpKind.RemoveController:
                {
                    string cName = op.ControllerName ?? op.Target ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(cName))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, "RemoveController requires 'controllerName'.", currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && !UiEditScope.AllowsStructure(callerScope, ceilingScope))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"RemoveController '{cName}' is outside allowed scope.", property: cName, currentRevision: state.Revision)); break; }
                    int idx = draft.Controllers.FindIndex(c => string.Equals(c.Name, cName, StringComparison.Ordinal));
                    if (idx < 0)
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Controller '{cName}' not found.", property: cName, currentRevision: state.Revision)); break; }

                    UiControllerDefinition prevCtrl = draft.Controllers[idx].DeepClone();
                    draft.Controllers.RemoveAt(idx);
                    touched.Add(new(draft.Root.Id, null, "controller", cName));
                    diff.Add(new("removeController", cName, "removed"));
                    resolvedForward.Add(op with { ControllerName = cName });
                    inverse.Add(new UiOperation { Op = UiOpKind.SetController, Controller = prevCtrl });
                    break;
                }

                case UiOpKind.SetAnimation:
                {
                    if (op.Animation is null || string.IsNullOrWhiteSpace(op.Animation.Name))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, "SetAnimation requires a named animation definition.", currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && !UiEditScope.AllowsStructure(callerScope, ceilingScope))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"SetAnimation '{op.Animation.Name}' is outside allowed scope.", property: op.Animation.Name, currentRevision: state.Revision)); break; }

                    UiAnimationDefinition nextAnim = op.Animation.DeepClone();
                    bool blocked = false;
                    for (int ti = 0; ti < nextAnim.Tracks.Count; ++ti)
                    {
                        nextAnim.Tracks[ti].Target = ResolveId(nextAnim.Tracks[ti].Target);
                        string tgt = nextAnim.Tracks[ti].Target;
                        if (!isUndoOrRedo && !string.IsNullOrEmpty(tgt))
                        {
                            if (!UiEditScope.IsNodeAllowed(draft, tgt, callerScope, ceilingScope))
                            { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Animation track target '{tgt}' is outside allowed scope.", nodeId: tgt, property: nextAnim.Name, currentRevision: state.Revision)); blocked = true; break; }
                            if (locks.IsLockedForProperty(draft, tgt, "opacity", out string? lOwner))
                            { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Animation track target '{tgt}' is locked by '{lOwner}'.", nodeId: tgt, property: nextAnim.Name, currentRevision: state.Revision)); blocked = true; break; }
                        }
                    }
                    if (blocked) break;

                    UiAnimationDefinition? prevAnim = draft.Animations.TryGetValue(nextAnim.Name, out UiAnimationDefinition? exAnim) ? exAnim.DeepClone() : null;
                    draft.Animations[nextAnim.Name] = nextAnim;

                    touched.Add(new(draft.Root.Id, null, "animation", nextAnim.Name));
                    diff.Add(new("setAnimation", nextAnim.Name, $"{nextAnim.Tracks.Count} track(s), {nextAnim.EffectiveDurationSeconds:0.###}s"));
                    resolvedForward.Add(op with { Animation = nextAnim.DeepClone() });
                    inverse.Add(prevAnim is not null
                        ? new UiOperation { Op = UiOpKind.SetAnimation, Animation = prevAnim }
                        : new UiOperation { Op = UiOpKind.RemoveAnimation, AnimationName = nextAnim.Name });
                    break;
                }

                case UiOpKind.RemoveAnimation:
                {
                    string aName = op.AnimationName ?? op.Target ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(aName))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, "RemoveAnimation requires 'animationName'.", currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && !UiEditScope.AllowsStructure(callerScope, ceilingScope))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"RemoveAnimation '{aName}' is outside allowed scope.", property: aName, currentRevision: state.Revision)); break; }
                    if (!draft.Animations.TryGetValue(aName, out UiAnimationDefinition? prevAnim))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Animation '{aName}' not found.", property: aName, currentRevision: state.Revision)); break; }

                    UiAnimationDefinition snapshot = prevAnim.DeepClone();
                    draft.Animations.Remove(aName);
                    touched.Add(new(draft.Root.Id, null, "animation", aName));
                    diff.Add(new("removeAnimation", aName, "removed"));
                    resolvedForward.Add(op with { AnimationName = aName });
                    inverse.Add(new UiOperation { Op = UiOpKind.SetAnimation, Animation = snapshot });
                    break;
                }

                case UiOpKind.SetTransition:
                {
                    if (op.Transition is null || string.IsNullOrWhiteSpace(op.Transition.Name))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, "SetTransition requires a named transition definition.", currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && !UiEditScope.AllowsStructure(callerScope, ceilingScope))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"SetTransition '{op.Transition.Name}' is outside allowed scope.", property: op.Transition.Name, currentRevision: state.Revision)); break; }

                    UiTransitionDefinition nextTr = op.Transition.DeepClone();
                    if (string.Equals(nextTr.Trigger, "overlay", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(nextTr.Source))
                    {
                        nextTr.Source = ResolveId(nextTr.Source);
                        if (!isUndoOrRedo && !UiEditScope.IsNodeAllowed(draft, nextTr.Source, callerScope, ceilingScope))
                        { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"Transition overlay source '{nextTr.Source}' is outside allowed scope.", nodeId: nextTr.Source, property: nextTr.Name, currentRevision: state.Revision)); break; }
                    }

                    int existingIdx = draft.Transitions.FindIndex(t => string.Equals(t.Name, nextTr.Name, StringComparison.Ordinal));
                    UiTransitionDefinition? prevTr = existingIdx >= 0 ? draft.Transitions[existingIdx].DeepClone() : null;
                    if (existingIdx >= 0) draft.Transitions[existingIdx] = nextTr;
                    else draft.Transitions.Add(nextTr);

                    touched.Add(new(draft.Root.Id, null, "transition", nextTr.Name));
                    diff.Add(new("setTransition", nextTr.Name, $"{nextTr.Trigger}:{nextTr.Source}->{nextTr.ToState} ({nextTr.Animation})"));
                    resolvedForward.Add(op with { Transition = nextTr.DeepClone() });
                    inverse.Add(prevTr is not null
                        ? new UiOperation { Op = UiOpKind.SetTransition, Transition = prevTr }
                        : new UiOperation { Op = UiOpKind.RemoveTransition, TransitionName = nextTr.Name });
                    break;
                }

                case UiOpKind.RemoveTransition:
                {
                    string tName = op.TransitionName ?? op.Target ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(tName))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, "RemoveTransition requires 'transitionName'.", currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && !UiEditScope.AllowsStructure(callerScope, ceilingScope))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ScopeViolation, $"RemoveTransition '{tName}' is outside allowed scope.", property: tName, currentRevision: state.Revision)); break; }
                    int idx = draft.Transitions.FindIndex(t => string.Equals(t.Name, tName, StringComparison.Ordinal));
                    if (idx < 0)
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.NodeNotFound, $"Transition '{tName}' not found.", property: tName, currentRevision: state.Revision)); break; }

                    UiTransitionDefinition prevTr = draft.Transitions[idx].DeepClone();
                    draft.Transitions.RemoveAt(idx);
                    touched.Add(new(draft.Root.Id, null, "transition", tName));
                    diff.Add(new("removeTransition", tName, "removed"));
                    resolvedForward.Add(op with { TransitionName = tName });
                    inverse.Add(new UiOperation { Op = UiOpKind.SetTransition, Transition = prevTr });
                    break;
                }

                case UiOpKind.SetTheme:
                {
                    if (!isUndoOrRedo && !UiEditScope.AllowsStructure(callerScope, ceilingScope))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.ScopeViolation, "SetTheme is outside allowed scope.", nodeId: draft.Root.Id, property: "theme", currentRevision: state.Revision)); break; }
                    if (!isUndoOrRedo && locks.IsLockedForProperty(draft, draft.Root.Id, "styleToken", out string? lockOwner))
                    { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.LockedTarget, $"Theme change on '{draft.Root.Id}' is locked by '{lockOwner}'.", nodeId: draft.Root.Id, property: "theme", currentRevision: state.Revision)); break; }

                    UiThemeRef? nextTheme = null;
                    if (!string.IsNullOrWhiteSpace(op.Theme))
                    {
                        if (!UiThemeRef.TryParse(op.Theme.Trim(), null, out nextTheme))
                        { diagnostics.Add(UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"Invalid theme specifier '{op.Theme}'.", nodeId: draft.Root.Id, property: "theme", currentRevision: state.Revision)); break; }
                    }
                    string prevSpec = draft.Theme?.Specifier ?? string.Empty;
                    string nextSpec = nextTheme?.Specifier ?? string.Empty;
                    draft.Theme = nextTheme;
                    touched.Add(new(draft.Root.Id, null, "theme", "theme"));
                    diff.Add(new("setTheme", draft.Root.Id, $"{prevSpec}->{nextSpec}"));
                    resolvedForward.Add(op with { Theme = nextSpec });
                    inverse.Add(new UiOperation { Op = UiOpKind.SetTheme, Theme = prevSpec });
                    break;
                }
            }
        }

        if (!diagnostics.Any(d => d.Severity == UiDiagnosticSeverity.Error))
        {
            foreach (UiDiagnostic d in UiDocumentValidator.Validate(draft, Catalog, ProjectCatalog, Ports))
                diagnostics.Add(d with { CurrentRevision = state.Revision });
        }

        // Enforce unified post-expansion locked-node shift (A2) and occlusion (A3) guard across Commit/Undo/Redo (Spec 0252 R2).
        if (checkProtectedLayout && !diagnostics.Any(d => d.Severity == UiDiagnosticSeverity.Error))
        {
            UiLockSet persistentLocks = state.Locks.IntersectLocks(locks);
            if (persistentLocks.All.Count > 0)
                UiPreviewDiffEngine.ValidateProtectedNodes(state.Document, draft, persistentLocks, ProjectCatalog, null, "en", state.Revision, diagnostics);
        }

        inverse.Reverse();
        bool ok = !diagnostics.Any(d => d.Severity == UiDiagnosticSeverity.Error);
        return new ApplyOutcome
        {
            Ok = ok,
            NextDocument = draft,
            NextLocks = locks,
            NextIdCounter = idCounter,
            Diff = diff,
            Diagnostics = diagnostics,
            MintedRefs = refMap,
            ResolvedForwardOps = resolvedForward,
            InverseOps = inverse,
            TouchedPaths = touched,
            CreatedNodeIds = created,
            DeletedNodeIds = deleted,
        };
    }

    internal string ComputeAutoRepairHash(UiCommitRequest request, UiEditGrant grant, IReadOnlyList<UiViewportSpec>? viewports, string locale)
    {
        UiCommitRequest canonicalReq = request with { Scope = grant.Scope ?? request.Scope };
        var sb = new StringBuilder();
        sb.Append("repair|").Append(ComputePayloadHash(canonicalReq)).Append('|')
          .Append(grant.MaxAttempts).Append('|').Append(grant.MaxOperations).Append('|')
          .Append(grant.AutoCommit).Append('|').Append(Policy.AllowAiDraftWrites).Append('|')
          .Append(Policy.AuthorizedDocumentId ?? "").Append('|').Append(locale);
        if (viewports is not null)
            foreach (UiViewportSpec vp in viewports)
                sb.Append('|').Append(vp.Name).Append(':').Append(vp.Width).Append('x').Append(vp.Height)
                  .Append('[').Append(vp.SafeArea.Left).Append(',').Append(vp.SafeArea.Top).Append(',')
                  .Append(vp.SafeArea.Right).Append(',').Append(vp.SafeArea.Bottom).Append(']');
        return ComputeSha256(sb.ToString());
    }

    internal bool TryGetCachedAutoRepair(string documentId, string requestId, string payloadHash, out UiAutoRepairResult? result, out bool conflict)
    {
        result = null;
        conflict = false;
        if (!_docs.TryGetValue(documentId, out DocumentState? state)) return false;
        if (!state.AutoRepairReceipts.TryGetValue(requestId, out var cached)) return false;
        if (string.Equals(cached.PayloadHash, payloadHash, StringComparison.Ordinal))
        {
            result = cached.Result;
            return true;
        }
        conflict = true;
        return true;
    }

    internal void StoreCachedAutoRepair(string documentId, string requestId, string payloadHash, UiAutoRepairResult result)
    {
        if (!_docs.TryGetValue(documentId, out DocumentState? state)) return;
        state.AutoRepairReceipts[requestId] = (payloadHash, result);
    }

    private void StoreReceipt(DocumentState state, string requestId, string payloadHash, UiCommitReceipt receipt)
    {
        state.Receipts[requestId] = (payloadHash, receipt);
        state.ReceiptOrder.Enqueue(requestId);
        while (state.ReceiptOrder.Count > _receiptCapacity)
            state.Receipts.Remove(state.ReceiptOrder.Dequeue());
    }

    private static UiCommitReceipt FailedReceipt(UiCommitRequest req, ulong rev, UiDiagnostic diag) =>
        new(false, req.DocumentId, req.RequestId, rev, false, Array.Empty<UiDiffEntry>(), new[] { diag }, new Dictionary<string, string>());

    private static string ComputePayloadHash(UiCommitRequest request)
    {
        string canonical = UiAuthoringProtocol.SerializeCommitRequestPayload(request);
        return ComputeSha256(canonical);
    }

    internal static string ComputeSha256(string text)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
