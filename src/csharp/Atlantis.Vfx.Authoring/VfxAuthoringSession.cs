using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Atlantis.Vfx.Authoring;

public enum VfxActorKind
{
    Human = 0,
    Agent = 1,
}

public enum VfxSelectiveUndoPolicy
{
    AbortOnOverlap = 0,
    PreserveHumanOverlap = 1,
    ForceRevertAll = 2,
}

public sealed record VfxEditOp(
    string Op,
    string EmitterId,
    string Field,
    double Value);

public sealed record VfxFieldChange(
    string EmitterId,
    string Field,
    double OldValue,
    double NewValue);

public sealed record VfxScope(
    IReadOnlySet<string>? AllowedEmitters = null,
    IReadOnlySet<string>? AllowedFields = null,
    bool RequireSmokeBudgetReduction = false);

public sealed class VfxSessionPolicy
{
    public bool AllowAiDraftWrites { get; set; } = true;
    public bool AllowAiDiskSave { get; set; }
    public bool AllowSharedTemplateWrites { get; set; }
    public int MaxAutoRepairRounds { get; set; } = 2;
    public uint? MobileSmokeTickBudget { get; set; } = 600u;
}

public sealed record VfxProposalRecord(
    string ProposalId,
    string DocumentId,
    int BaseRevision,
    string RequestId,
    VfxActorKind Actor,
    string Summary,
    IReadOnlyList<VfxEditOp> Ops,
    IReadOnlyList<VfxFieldChange> Changes,
    VfxEffectDocument CandidateDocument,
    string CandidateHash,
    IReadOnlyList<VfxDiagnostic> Diagnostics,
    string Status);

public sealed record VfxHistoryTransaction(
    string TransactionId,
    int RevisionAfter,
    VfxActorKind Actor,
    string RequestId,
    string Summary,
    IReadOnlyList<VfxFieldChange> Changes,
    bool Undone);

public sealed record VfxOverlapConflict(
    string EmitterId,
    string Field,
    double BeforeTargetTx,
    double TargetTxValue,
    double CurrentDraftValue);

public sealed record VfxOperationResult(
    bool Ok,
    string? ErrorCode,
    string Message,
    int CurrentRevision,
    string? DocumentId = null,
    string? SemanticHash = null,
    VfxProposalRecord? Proposal = null,
    VfxHistoryTransaction? Transaction = null,
    IReadOnlyList<VfxOverlapConflict>? Overlaps = null,
    IReadOnlyList<VfxDiagnostic>? Diagnostics = null,
    bool WasIdempotentReplay = false);

public sealed record VfxSaveResult(
    bool Ok,
    string? ErrorCode,
    string Message,
    string? SavedPath,
    string? DiskSha256,
    int Revision,
    IReadOnlyList<VfxDiagnostic> Diagnostics);

// Single-writer transactional co-authoring session shared by Editor, CLI, and MCP (Spec 0278 R5 / ADR 0315 D5).
public sealed class VfxAuthoringSession
{
    private static readonly Regex RequestIdPattern = new("^[A-Za-z0-9._-]{1,64}$", RegexOptions.Compiled);

    private sealed class DocumentSlot
    {
        public required VfxEffectDocument Document;
        public string? CanonicalPath;
        public string? DiskSha256;
        public int Revision = 1;
        public VfxProposalRecord? StagedProposal;
        public readonly Dictionary<string, (string PayloadDigest, VfxOperationResult Receipt)> Receipts = new(StringComparer.Ordinal);
        public readonly List<VfxHistoryTransaction> History = [];
        public readonly Stack<VfxEffectDocument> UndoSnapshots = new();
        public readonly Stack<VfxEffectDocument> RedoSnapshots = new();
    }

    private readonly Dictionary<string, DocumentSlot> _documents = new(StringComparer.Ordinal);
    private string? _activeDocumentId;
    private int _proposalSeq;
    private int _txSeq;

    public VfxSessionPolicy Policy { get; set; } = new();

    public IReadOnlyList<string> DocumentIds => _documents.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToList();
    public string? ActiveDocumentId => _activeDocumentId;

    public VfxEffectDocument OpenDocument(VfxEffectDocument document, string? filePath = null, string? diskSha256 = null)
    {
        VfxEffectDocument clone = document.Clone();
        string? canonical = string.IsNullOrWhiteSpace(filePath) ? null : Path.GetFullPath(filePath);
        _documents[clone.Id] = new DocumentSlot
        {
            Document = clone,
            CanonicalPath = canonical,
            DiskSha256 = diskSha256,
            Revision = 1,
        };
        _activeDocumentId = clone.Id;
        return clone.Clone();
    }

    public VfxEffectDocument OpenFile(string filePath)
    {
        string full = Path.GetFullPath(filePath);
        string text = File.ReadAllText(full, Encoding.UTF8);
        string sha = ComputeSha256(text);
        VfxEffectDocument doc = VfxEffectDocument.Deserialize(text);
        return OpenDocument(doc, full, sha);
    }

    public VfxEffectDocument CreateFromTemplate(string templateName, string? documentId = null, string? savePath = null)
    {
        VfxEffectDocument doc = VfxEffectDocument.CreateFromTemplate(templateName, documentId);
        return OpenDocument(doc, savePath, diskSha256: null);
    }

    public bool TryGetDocument(string? documentId, out VfxEffectDocument document, out int revision, out string? path, out VfxProposalRecord? staged)
    {
        string? resolved = ResolveId(documentId);
        if (resolved is not null && _documents.TryGetValue(resolved, out DocumentSlot? slot))
        {
            document = slot.Document.Clone();
            revision = slot.Revision;
            path = slot.CanonicalPath;
            staged = slot.StagedProposal;
            return true;
        }
        document = null!;
        revision = 0;
        path = null;
        staged = null;
        return false;
    }

    public IReadOnlyList<VfxHistoryTransaction> GetHistory(string? documentId = null)
    {
        DocumentSlot? slot = GetSlot(documentId);
        return slot is null ? [] : slot.History.ToList();
    }

    public VfxOperationResult ValidateDocument(string? documentId = null)
    {
        DocumentSlot? slot = GetSlot(documentId);
        if (slot is null) return new(false, "DocumentNotFound", "No open VFX document matches the request.", 0);
        IReadOnlyList<VfxDiagnostic> diags = VfxBinaryCompiler.Validate(slot.Document, Policy.MobileSmokeTickBudget);
        bool ok = !diags.Any(d => d.Severity == VfxDiagnosticSeverity.Error);
        return new(ok, ok ? null : "ValidationFailed", ok ? "Validation passed." : "Validation reported errors.",
            slot.Revision, slot.Document.Id, slot.Document.ComputeSemanticHash(), Diagnostics: diags);
    }

    // Stages a validated candidate proposal on a cloned copy without mutating the active draft.
    public VfxOperationResult Propose(
        string? documentId,
        int expectedRevision,
        string requestId,
        IReadOnlyList<VfxEditOp> ops,
        VfxActorKind actor = VfxActorKind.Agent,
        VfxScope? scope = null,
        string? summary = null)
    {
        DocumentSlot? slot = GetSlot(documentId);
        if (slot is null)
            return new(false, "DocumentNotFound", $"Unknown document '{documentId}'.", 0);

        if (string.IsNullOrWhiteSpace(requestId) || !RequestIdPattern.IsMatch(requestId))
            return new(false, "InvalidRequestId", "requestId must be 1..64 ASCII letters, digits, '.', '_', or '-'.", slot.Revision, slot.Document.Id);

        string receiptKey = $"{actor}:{slot.Revision}:{requestId}";
        string payloadDigest = ComputePayloadDigest(slot.Document.Id, expectedRevision, ops);
        if (slot.Receipts.TryGetValue(receiptKey, out var cached))
        {
            if (string.Equals(cached.PayloadDigest, payloadDigest, StringComparison.Ordinal))
            {
                return cached.Receipt with { WasIdempotentReplay = true };
            }
            return new(false, "RequestIdConflict",
                $"RequestId '{requestId}' was already used at revision {slot.Revision} with different payload.",
                slot.Revision, slot.Document.Id);
        }

        if (slot.Document.IsReadOnly)
            return new(false, "UnknownSchemaReadOnly", slot.Document.ReadOnlyReason ?? "Document is read-only.", slot.Revision, slot.Document.Id);

        if (actor == VfxActorKind.Agent && slot.Document.IsSharedTemplate && !Policy.AllowSharedTemplateWrites)
            return new(false, "SharedAssetProtected", "Shared template is protected against AI modification; clone to a variant first.", slot.Revision, slot.Document.Id);

        if (expectedRevision != slot.Revision)
            return new(false, "StaleRevision", $"Expected revision {expectedRevision}, but current draft is revision {slot.Revision}.", slot.Revision, slot.Document.Id);

        if (ops.Count == 0 || ops.Count > 64)
            return new(false, "InvalidOps", "Proposal must contain between 1 and 64 operations.", slot.Revision, slot.Document.Id);

        VfxEffectDocument candidate = slot.Document.Clone();
        var changes = new List<VfxFieldChange>(ops.Count);
        var seenTargets = new HashSet<(string Emitter, string Field)>();

        foreach (VfxEditOp op in ops)
        {
            if (!string.Equals(op.Op, "set", StringComparison.Ordinal))
                return new(false, "InvalidOp", $"Unsupported operation '{op.Op}'. V1 supports 'set'.", slot.Revision, slot.Document.Id);

            string canonicalField = VfxModuleRegistry.CanonicalizeField(op.Field);
            VfxEmitterModel? emitter = candidate.FindEmitter(op.EmitterId);
            if (emitter is null)
                return new(false, "EmitterNotFound", $"Emitter '{op.EmitterId}' not found.", slot.Revision, slot.Document.Id);

            if (!seenTargets.Add((emitter.Id, canonicalField)))
                return new(false, "DuplicateField", $"Duplicate write to '{emitter.Id}.{canonicalField}' in one proposal.", slot.Revision, slot.Document.Id);

            // Server-enforced lock & scope authorization (caller scope can only narrow, never widen).
            if (actor == VfxActorKind.Agent)
            {
                if (emitter.AiLocked)
                    return new(false, "ScopeDenied", $"Emitter '{emitter.Id}' is locked against AI edits.", slot.Revision, slot.Document.Id);
                if (emitter.AiEditableFields.Count > 0 && !emitter.AiEditableFields.Contains(canonicalField, StringComparer.Ordinal))
                    return new(false, "ScopeDenied", $"Field '{emitter.Id}.{canonicalField}' is outside emitter's AI-editable field allow-list.", slot.Revision, slot.Document.Id);
                if (scope?.AllowedEmitters is not null && !scope.AllowedEmitters.Contains(emitter.Id))
                    return new(false, "ScopeDenied", $"Emitter '{emitter.Id}' is outside task scope.", slot.Revision, slot.Document.Id);
                if (scope?.AllowedFields is not null && !scope.AllowedFields.Contains(canonicalField))
                    return new(false, "ScopeDenied", $"Field '{canonicalField}' is outside task scope.", slot.Revision, slot.Document.Id);
            }

            if (!TryApplyFieldSet(emitter, canonicalField, op.Value, out double oldValue, out string? errorCode, out string? errorMessage))
                return new(false, errorCode ?? "InvalidValue", errorMessage ?? "Invalid field assignment.", slot.Revision, slot.Document.Id);

            changes.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, op.Value));
        }

        // Optional smoke budget constraint (mirrors Atlantis_VFX_Coediting_Demo.html BudgetExceeded check).
        if (scope?.RequireSmokeBudgetReduction == true)
        {
            VfxEmitterModel? oldSmoke = slot.Document.FindEmitter("smoke");
            VfxEmitterModel? newSmoke = candidate.FindEmitter("smoke");
            if (oldSmoke is not null && newSmoke is not null)
            {
                ulong oldWork = (ulong)oldSmoke.BurstCount * oldSmoke.LifeTicksMax;
                ulong newWork = (ulong)newSmoke.BurstCount * newSmoke.LifeTicksMax;
                if (newWork >= oldWork || newSmoke.BurstCount > oldSmoke.BurstCount || newSmoke.LifeTicksMax > oldSmoke.LifeTicksMax)
                {
                    return new(false, "BudgetExceeded",
                        $"Smoke particle-ticks must decrease ({oldWork} -> {newWork}) and neither count nor lifeTicks may increase.",
                        slot.Revision, slot.Document.Id);
                }
            }
        }

        IReadOnlyList<VfxDiagnostic> diags = VfxBinaryCompiler.Validate(candidate, Policy.MobileSmokeTickBudget);
        if (diags.Any(d => d.Severity == VfxDiagnosticSeverity.Error))
        {
            return new(false, "ValidationFailed", "Candidate failed validation.", slot.Revision, slot.Document.Id, Diagnostics: diags);
        }

        string proposalId = $"prop-{++_proposalSeq:000}";
        var proposal = new VfxProposalRecord(
            proposalId,
            slot.Document.Id,
            slot.Revision,
            requestId,
            actor,
            summary ?? $"Proposed {ops.Count} change(s)",
            ops.ToList(),
            changes,
            candidate,
            candidate.ComputeSemanticHash(),
            diags,
            Status: "PendingReview");

        slot.StagedProposal = proposal;
        var okResult = new VfxOperationResult(
            true, null, "Proposal validated on isolated copy and staged for review.",
            slot.Revision, slot.Document.Id, proposal.CandidateHash, Proposal: proposal, Diagnostics: diags);
        slot.Receipts[receiptKey] = (payloadDigest, okResult);
        return okResult;
    }

    // Commits or rejects the staged proposal. Accepting checks revision & policy before atomic mutation.
    public VfxOperationResult Review(string? documentId, string? proposalId, bool accept, VfxActorKind reviewer = VfxActorKind.Human)
    {
        DocumentSlot? slot = GetSlot(documentId);
        if (slot is null) return new(false, "DocumentNotFound", "Document not found.", 0);

        VfxProposalRecord? prop = slot.StagedProposal;
        if (prop is null) return new(false, "NoPendingProposal", "No pending proposal to review.", slot.Revision, slot.Document.Id);
        if (!string.IsNullOrWhiteSpace(proposalId) && !string.Equals(prop.ProposalId, proposalId, StringComparison.Ordinal))
            return new(false, "ProposalMismatch", $"Pending proposal is '{prop.ProposalId}', not '{proposalId}'.", slot.Revision, slot.Document.Id);

        if (!accept)
        {
            slot.StagedProposal = null;
            return new(true, null, $"Rejected proposal '{prop.ProposalId}'. Active draft unchanged.", slot.Revision, slot.Document.Id, slot.Document.ComputeSemanticHash());
        }

        if (reviewer == VfxActorKind.Agent && !Policy.AllowAiDraftWrites)
            return new(false, "WriteNotAuthorized", "AI draft writes require explicit human review or --vfx-allow-writes.", slot.Revision, slot.Document.Id);

        if (prop.BaseRevision != slot.Revision)
        {
            slot.StagedProposal = null;
            return new(false, "StaleRevision", $"Proposal was built against rev {prop.BaseRevision}, but draft is now rev {slot.Revision}.", slot.Revision, slot.Document.Id);
        }

        slot.UndoSnapshots.Push(slot.Document.Clone());
        slot.RedoSnapshots.Clear();
        slot.Document = prop.CandidateDocument.Clone();
        slot.Revision++;
        slot.StagedProposal = null;

        var tx = new VfxHistoryTransaction(
            $"tx-{++_txSeq:000}",
            slot.Revision,
            prop.Actor,
            prop.RequestId,
            prop.Summary,
            prop.Changes,
            Undone: false);
        slot.History.Add(tx);

        return new(true, null, $"Accepted proposal '{prop.ProposalId}' as revision {slot.Revision}.",
            slot.Revision, slot.Document.Id, slot.Document.ComputeSemanticHash(), Transaction: tx);
    }

    // Direct human edit transaction (commits atomically, increments revision, invalidates any stale AI proposal).
    public VfxOperationResult CommitDirectEdit(
        string? documentId,
        int expectedRevision,
        string requestId,
        IReadOnlyList<VfxEditOp> ops,
        VfxActorKind actor = VfxActorKind.Human,
        VfxScope? scope = null,
        string? summary = null)
    {
        if (actor == VfxActorKind.Agent && !Policy.AllowAiDraftWrites)
        {
            DocumentSlot? s = GetSlot(documentId);
            return new(false, "WriteNotAuthorized", "Agent direct commit blocked by policy; use Propose + human Review.", s?.Revision ?? 0, s?.Document.Id);
        }
        VfxOperationResult staged = Propose(documentId, expectedRevision, requestId, ops, actor, scope, summary);
        if (!staged.Ok || staged.Proposal is null) return staged;
        if (staged.WasIdempotentReplay) return staged;
        return Review(documentId, staged.Proposal.ProposalId, accept: true, reviewer: actor);
    }

    // Spec 0291 R5: atomic undoable curve & color gradient commits for visual curve/gradient editors.
    public VfxOperationResult CommitSizeCurveEdit(
        string? documentId,
        int expectedRevision,
        string requestId,
        string emitterId,
        float[] newSizeLut16,
        VfxActorKind actor = VfxActorKind.Human,
        string? summary = null)
    {
        DocumentSlot? slot = GetSlot(documentId);
        if (slot is null) return new(false, "DocumentNotFound", $"Unknown document '{documentId}'.", 0);
        if (string.IsNullOrWhiteSpace(requestId) || !RequestIdPattern.IsMatch(requestId))
            return new(false, "InvalidRequestId", "requestId must be 1..64 ASCII letters, digits, '.', '_', or '-'.", slot.Revision, slot.Document.Id);
        if (slot.Document.IsReadOnly)
            return new(false, "UnknownSchemaReadOnly", slot.Document.ReadOnlyReason ?? "Document is read-only.", slot.Revision, slot.Document.Id);
        if (actor == VfxActorKind.Agent && !Policy.AllowAiDraftWrites)
            return new(false, "WriteNotAuthorized", "AI curve writes require explicit authorization.", slot.Revision, slot.Document.Id);
        if (expectedRevision != slot.Revision)
            return new(false, "StaleRevision", $"Expected revision {expectedRevision}, but current draft is revision {slot.Revision}.", slot.Revision, slot.Document.Id);
        if (newSizeLut16 is null || newSizeLut16.Length != VfxEmitterModel.CurveSampleCount ||
            newSizeLut16.Any(static v => !float.IsFinite(v) || v < 0.0f || v > 16.0f))
        {
            return new(false, "InvalidCurve", "SizeOverLifeLut must contain 16 finite samples in [0, 16].", slot.Revision, slot.Document.Id);
        }

        VfxEffectDocument candidate = slot.Document.Clone();
        VfxEmitterModel? emitter = candidate.FindEmitter(emitterId);
        if (emitter is null)
            return new(false, "EmitterNotFound", $"Emitter '{emitterId}' not found.", slot.Revision, slot.Document.Id);
        if (actor == VfxActorKind.Agent && emitter.AiLocked)
            return new(false, "ScopeDenied", $"Emitter '{emitter.Id}' is locked against AI edits.", slot.Revision, slot.Document.Id);

        double oldMid = emitter.SizeOverLifeLut[VfxEmitterModel.CurveSampleCount / 2];
        emitter.SizeOverLifeLut = (float[])newSizeLut16.Clone();
        double newMid = emitter.SizeOverLifeLut[VfxEmitterModel.CurveSampleCount / 2];

        IReadOnlyList<VfxDiagnostic> diags = VfxBinaryCompiler.Validate(candidate, Policy.MobileSmokeTickBudget);
        if (diags.Any(static d => d.Severity == VfxDiagnosticSeverity.Error))
            return new(false, "ValidationFailed", "Candidate failed validation after size curve update.", slot.Revision, slot.Document.Id, Diagnostics: diags);

        slot.UndoSnapshots.Push(slot.Document.Clone());
        slot.RedoSnapshots.Clear();
        slot.Document = candidate;
        slot.Revision++;
        slot.StagedProposal = null;

        var tx = new VfxHistoryTransaction(
            $"tx-{++_txSeq:000}",
            slot.Revision,
            actor,
            requestId,
            summary ?? $"Edit {emitter.Id}.sizeOverLifeLut",
            [new VfxFieldChange(emitter.Id, "sizeOverLifeLut", oldMid, newMid)],
            Undone: false);
        slot.History.Add(tx);

        return new(true, null, $"Updated {emitter.Id} size curve (rev {slot.Revision}).",
            slot.Revision, slot.Document.Id, slot.Document.ComputeSemanticHash(), Transaction: tx, Diagnostics: diags);
    }

    public VfxOperationResult CommitColorGradientEdit(
        string? documentId,
        int expectedRevision,
        string requestId,
        string emitterId,
        float[] newColorLut64,
        VfxActorKind actor = VfxActorKind.Human,
        string? summary = null)
    {
        DocumentSlot? slot = GetSlot(documentId);
        if (slot is null) return new(false, "DocumentNotFound", $"Unknown document '{documentId}'.", 0);
        if (string.IsNullOrWhiteSpace(requestId) || !RequestIdPattern.IsMatch(requestId))
            return new(false, "InvalidRequestId", "requestId must be 1..64 ASCII letters, digits, '.', '_', or '-'.", slot.Revision, slot.Document.Id);
        if (slot.Document.IsReadOnly)
            return new(false, "UnknownSchemaReadOnly", slot.Document.ReadOnlyReason ?? "Document is read-only.", slot.Revision, slot.Document.Id);
        if (actor == VfxActorKind.Agent && !Policy.AllowAiDraftWrites)
            return new(false, "WriteNotAuthorized", "AI gradient writes require explicit authorization.", slot.Revision, slot.Document.Id);
        if (expectedRevision != slot.Revision)
            return new(false, "StaleRevision", $"Expected revision {expectedRevision}, but current draft is revision {slot.Revision}.", slot.Revision, slot.Document.Id);
        if (newColorLut64 is null || newColorLut64.Length != VfxEmitterModel.CurveSampleCount * 4)
            return new(false, "InvalidCurve", "ColorOverLifeLut must contain 64 floats (16 RGBA stops).", slot.Revision, slot.Document.Id);
        for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
        {
            for (int c = 0; c < 4; ++c)
            {
                float v = newColorLut64[i * 4 + c];
                if (!float.IsFinite(v) || v < 0.0f || (c == 3 && v > 1.0f))
                    return new(false, "InvalidCurve", "ColorOverLifeLut values must be finite, >= 0, and alpha <= 1.", slot.Revision, slot.Document.Id);
            }
        }

        VfxEffectDocument candidate = slot.Document.Clone();
        VfxEmitterModel? emitter = candidate.FindEmitter(emitterId);
        if (emitter is null)
            return new(false, "EmitterNotFound", $"Emitter '{emitterId}' not found.", slot.Revision, slot.Document.Id);
        if (actor == VfxActorKind.Agent && emitter.AiLocked)
            return new(false, "ScopeDenied", $"Emitter '{emitter.Id}' is locked against AI edits.", slot.Revision, slot.Document.Id);

        double oldMidAlpha = emitter.ColorOverLifeLut[(VfxEmitterModel.CurveSampleCount / 2) * 4 + 3];
        emitter.ColorOverLifeLut = (float[])newColorLut64.Clone();
        double newMidAlpha = emitter.ColorOverLifeLut[(VfxEmitterModel.CurveSampleCount / 2) * 4 + 3];

        IReadOnlyList<VfxDiagnostic> diags = VfxBinaryCompiler.Validate(candidate, Policy.MobileSmokeTickBudget);
        if (diags.Any(static d => d.Severity == VfxDiagnosticSeverity.Error))
            return new(false, "ValidationFailed", "Candidate failed validation after color gradient update.", slot.Revision, slot.Document.Id, Diagnostics: diags);

        slot.UndoSnapshots.Push(slot.Document.Clone());
        slot.RedoSnapshots.Clear();
        slot.Document = candidate;
        slot.Revision++;
        slot.StagedProposal = null;

        var tx = new VfxHistoryTransaction(
            $"tx-{++_txSeq:000}",
            slot.Revision,
            actor,
            requestId,
            summary ?? $"Edit {emitter.Id}.colorOverLifeLut",
            [new VfxFieldChange(emitter.Id, "colorOverLifeLut", oldMidAlpha, newMidAlpha)],
            Undone: false);
        slot.History.Add(tx);

        return new(true, null, $"Updated {emitter.Id} color gradient (rev {slot.Revision}).",
            slot.Revision, slot.Document.Id, slot.Document.ComputeSemanticHash(), Transaction: tx, Diagnostics: diags);
    }

    // Spec 0292 R4: atomic undoable Catalog StaticMesh GUID assignment for 3D Mesh emitters.
    public VfxOperationResult CommitCustomMeshGuidEdit(
        string? documentId,
        int expectedRevision,
        string requestId,
        string emitterId,
        string? customMeshAssetGuid,
        VfxActorKind actor = VfxActorKind.Human,
        string? summary = null)
    {
        DocumentSlot? slot = GetSlot(documentId);
        if (slot is null) return new(false, "DocumentNotFound", $"Unknown document '{documentId}'.", 0);
        if (string.IsNullOrWhiteSpace(requestId) || !RequestIdPattern.IsMatch(requestId))
            return new(false, "InvalidRequestId", "requestId must be 1..64 ASCII letters, digits, '.', '_', or '-'.", slot.Revision, slot.Document.Id);
        if (slot.Document.IsReadOnly)
            return new(false, "UnknownSchemaReadOnly", slot.Document.ReadOnlyReason ?? "Document is read-only.", slot.Revision, slot.Document.Id);
        if (actor == VfxActorKind.Agent && !Policy.AllowAiDraftWrites)
            return new(false, "WriteNotAuthorized", "AI mesh GUID writes require explicit authorization.", slot.Revision, slot.Document.Id);
        if (expectedRevision != slot.Revision)
            return new(false, "StaleRevision", $"Expected revision {expectedRevision}, but current draft is revision {slot.Revision}.", slot.Revision, slot.Document.Id);

        string? normalized = string.IsNullOrWhiteSpace(customMeshAssetGuid) ? null : customMeshAssetGuid.Trim().ToLowerInvariant();
        if (normalized is not null && !VfxBinaryCompiler.TryParseCanonicalGuidBytes(normalized, out _))
            return new(false, "InvalidGuid", $"CustomMeshAssetGuid '{customMeshAssetGuid}' is not a canonical UUID.", slot.Revision, slot.Document.Id);

        VfxEffectDocument candidate = slot.Document.Clone();
        VfxEmitterModel? emitter = candidate.FindEmitter(emitterId);
        if (emitter is null)
            return new(false, "EmitterNotFound", $"Emitter '{emitterId}' not found.", slot.Revision, slot.Document.Id);
        if (actor == VfxActorKind.Agent && emitter.AiLocked)
            return new(false, "ScopeDenied", $"Emitter '{emitter.Id}' is locked against AI edits.", slot.Revision, slot.Document.Id);

        double hadBefore = string.IsNullOrWhiteSpace(emitter.CustomMeshAssetGuid) ? 0.0 : 1.0;
        emitter.CustomMeshAssetGuid = normalized;
        double hasAfter = normalized is null ? 0.0 : 1.0;

        IReadOnlyList<VfxDiagnostic> diags = VfxBinaryCompiler.Validate(candidate, Policy.MobileSmokeTickBudget);
        if (diags.Any(static d => d.Severity == VfxDiagnosticSeverity.Error))
            return new(false, "ValidationFailed", "Candidate failed validation after custom mesh GUID update.", slot.Revision, slot.Document.Id, Diagnostics: diags);

        slot.UndoSnapshots.Push(slot.Document.Clone());
        slot.RedoSnapshots.Clear();
        slot.Document = candidate;
        slot.Revision++;
        slot.StagedProposal = null;

        var tx = new VfxHistoryTransaction(
            $"tx-{++_txSeq:000}",
            slot.Revision,
            actor,
            requestId,
            summary ?? $"Set {emitter.Id}.customMeshAssetGuid = {normalized ?? "(none)"}",
            [new VfxFieldChange(emitter.Id, "customMeshAssetGuid", hadBefore, hasAfter)],
            Undone: false);
        slot.History.Add(tx);

        return new(true, null, $"Updated {emitter.Id} custom StaticMesh GUID -> {normalized ?? "(procedural)"} (rev {slot.Revision}).",
            slot.Revision, slot.Document.Id, slot.Document.ComputeSemanticHash(), Transaction: tx, Diagnostics: diags);
    }

    public VfxOperationResult SetEmitterAiLock(string? documentId, string emitterId, bool locked)
    {
        DocumentSlot? slot = GetSlot(documentId);
        if (slot is null) return new(false, "DocumentNotFound", "Document not found.", 0);
        VfxEmitterModel? em = slot.Document.FindEmitter(emitterId);
        if (em is null) return new(false, "EmitterNotFound", $"Emitter '{emitterId}' not found.", slot.Revision, slot.Document.Id);
        em.AiLocked = locked;
        if (!locked && em.AiEditableFields.Count == 0)
        {
            em.AiEditableFields = ["count", "lifeTicks"];
        }
        slot.StagedProposal = null;
        return new(true, null, $"Set emitter '{emitterId}' AI lock = {locked}.", slot.Revision, slot.Document.Id, slot.Document.ComputeSemanticHash());
    }

    public VfxOperationResult UndoLast(string? documentId = null)
    {
        DocumentSlot? slot = GetSlot(documentId);
        if (slot is null) return new(false, "DocumentNotFound", "Document not found.", 0);
        if (slot.UndoSnapshots.Count == 0)
            return new(false, "NothingToUndo", "Undo history is empty.", slot.Revision, slot.Document.Id);

        slot.RedoSnapshots.Push(slot.Document.Clone());
        slot.Document = slot.UndoSnapshots.Pop();
        slot.Revision++;
        slot.StagedProposal = null;
        for (int i = slot.History.Count - 1; i >= 0; --i)
        {
            if (!slot.History[i].Undone)
            {
                slot.History[i] = slot.History[i] with { Undone = true };
                break;
            }
        }
        return new(true, null, $"Undid last transaction -> rev {slot.Revision}.", slot.Revision, slot.Document.Id, slot.Document.ComputeSemanticHash());
    }

    public VfxOperationResult Redo(string? documentId = null)
    {
        DocumentSlot? slot = GetSlot(documentId);
        if (slot is null) return new(false, "DocumentNotFound", "Document not found.", 0);
        if (slot.RedoSnapshots.Count == 0)
            return new(false, "NothingToRedo", "Redo stack is empty.", slot.Revision, slot.Document.Id);

        slot.UndoSnapshots.Push(slot.Document.Clone());
        slot.Document = slot.RedoSnapshots.Pop();
        slot.Revision++;
        slot.StagedProposal = null;
        return new(true, null, $"Redid transaction -> rev {slot.Revision}.", slot.Revision, slot.Document.Id, slot.Document.ComputeSemanticHash());
    }

    // Forward-revision selective undo (Plan Section 6.2 & R06): preserves independent subsequent edits
    // (e.g., human sparks tweak after AI smoke reduction) and explicitly reports field-overlap conflicts.
    public VfxOperationResult SelectiveUndo(
        string? documentId,
        string transactionId,
        VfxSelectiveUndoPolicy overlapPolicy = VfxSelectiveUndoPolicy.AbortOnOverlap)
    {
        DocumentSlot? slot = GetSlot(documentId);
        if (slot is null) return new(false, "DocumentNotFound", "Document not found.", 0);

        int idx = slot.History.FindIndex(t => string.Equals(t.TransactionId, transactionId, StringComparison.Ordinal));
        if (idx < 0)
            return new(false, "TransactionNotFound", $"Transaction '{transactionId}' not found.", slot.Revision, slot.Document.Id);
        VfxHistoryTransaction target = slot.History[idx];
        if (target.Undone)
            return new(false, "AlreadyUndone", $"Transaction '{transactionId}' was already undone.", slot.Revision, slot.Document.Id);

        var overlaps = new List<VfxOverlapConflict>();
        var revertChanges = new List<VfxFieldChange>();

        foreach (VfxFieldChange ch in target.Changes)
        {
            VfxEmitterModel? em = slot.Document.FindEmitter(ch.EmitterId);
            if (em is null) continue;
            double current = ReadFieldValue(em, ch.Field);
            bool modifiedLater = Math.Abs(current - ch.NewValue) > 1e-4;
            if (modifiedLater)
            {
                overlaps.Add(new VfxOverlapConflict(ch.EmitterId, ch.Field, ch.OldValue, ch.NewValue, current));
                if (overlapPolicy == VfxSelectiveUndoPolicy.ForceRevertAll)
                {
                    revertChanges.Add(new VfxFieldChange(ch.EmitterId, ch.Field, current, ch.OldValue));
                }
            }
            else
            {
                revertChanges.Add(new VfxFieldChange(ch.EmitterId, ch.Field, current, ch.OldValue));
            }
        }

        if (overlaps.Count > 0 && overlapPolicy == VfxSelectiveUndoPolicy.AbortOnOverlap)
        {
            return new(false, "SelectiveUndoConflict",
                $"Selective undo of '{transactionId}' overlaps {overlaps.Count} field(s) modified later; choose PreserveHumanOverlap or ForceRevertAll.",
                slot.Revision, slot.Document.Id, slot.Document.ComputeSemanticHash(), Overlaps: overlaps);
        }

        if (revertChanges.Count == 0)
        {
            return new(true, null, $"No non-overlapping fields remained to revert for '{transactionId}'.",
                slot.Revision, slot.Document.Id, slot.Document.ComputeSemanticHash(), Overlaps: overlaps);
        }

        slot.UndoSnapshots.Push(slot.Document.Clone());
        slot.RedoSnapshots.Clear();
        foreach (VfxFieldChange rev in revertChanges)
        {
            VfxEmitterModel? em = slot.Document.FindEmitter(rev.EmitterId);
            if (em is not null)
            {
                TryApplyFieldSet(em, rev.Field, rev.NewValue, out _, out _, out _);
            }
        }
        slot.History[idx] = target with { Undone = true };
        slot.Revision++;
        slot.StagedProposal = null;

        var undoTx = new VfxHistoryTransaction(
            $"tx-{++_txSeq:000}",
            slot.Revision,
            VfxActorKind.Human,
            $"selective-undo-{transactionId}",
            $"Selective undo of {transactionId}",
            revertChanges,
            Undone: false);
        slot.History.Add(undoTx);

        return new(true, null, $"Selectively undid '{transactionId}' ({revertChanges.Count} field(s) reverted) -> rev {slot.Revision}.",
            slot.Revision, slot.Document.Id, slot.Document.ComputeSemanticHash(), Transaction: undoTx, Overlaps: overlaps);
    }

    // Explicit atomic save with external-modification check & separate AI disk-save authorization (Plan Section 6.2 & R05).
    public VfxSaveResult Save(string? documentId, string? targetPath = null, VfxActorKind actor = VfxActorKind.Human, bool forceOverwrite = false)
    {
        DocumentSlot? slot = GetSlot(documentId);
        if (slot is null) return new(false, "DocumentNotFound", "Document not found.", null, null, 0, []);
        if (slot.Document.IsReadOnly)
            return new(false, "UnknownSchemaReadOnly", slot.Document.ReadOnlyReason ?? "Read-only document cannot be saved.", slot.CanonicalPath, slot.DiskSha256, slot.Revision, []);
        if (actor == VfxActorKind.Agent && !Policy.AllowAiDiskSave)
            return new(false, "SaveNotAuthorized", "AI disk save is disabled; human confirmation or --vfx-allow-save required.", slot.CanonicalPath, slot.DiskSha256, slot.Revision, []);
        if (actor == VfxActorKind.Agent && slot.Document.IsSharedTemplate && !Policy.AllowSharedTemplateWrites)
            return new(false, "SharedAssetProtected", "Shared template cannot be overwritten by AI.", slot.CanonicalPath, slot.DiskSha256, slot.Revision, []);

        string? path = string.IsNullOrWhiteSpace(targetPath) ? slot.CanonicalPath : Path.GetFullPath(targetPath);
        if (string.IsNullOrWhiteSpace(path))
            return new(false, "NoTargetPath", "No canonical file path specified for save.", null, null, slot.Revision, []);

        IReadOnlyList<VfxDiagnostic> diags = VfxBinaryCompiler.Validate(slot.Document, Policy.MobileSmokeTickBudget);
        if (diags.Any(d => d.Severity == VfxDiagnosticSeverity.Error))
            return new(false, "ValidationFailed", "Cannot save document with validation errors.", path, slot.DiskSha256, slot.Revision, diags);

        if (!forceOverwrite && File.Exists(path) && !string.IsNullOrEmpty(slot.DiskSha256))
        {
            string diskNow = ComputeSha256(File.ReadAllText(path, Encoding.UTF8));
            if (!string.Equals(diskNow, slot.DiskSha256, StringComparison.Ordinal))
            {
                return new(false, "FileChanged",
                    "File on disk changed externally since it was opened; memory draft preserved.",
                    path, diskNow, slot.Revision, diags);
            }
        }

        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string serialized = slot.Document.Serialize(indented: true);
        string tempPath = path + $".tmp.{Guid.NewGuid():N}";
        File.WriteAllText(tempPath, serialized, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tempPath, path, overwrite: true);

        slot.CanonicalPath = path;
        slot.DiskSha256 = ComputeSha256(serialized);
        return new(true, null, $"Saved '{slot.Document.Id}' atomically to '{path}'.", path, slot.DiskSha256, slot.Revision, diags);
    }

    // Generates a mobile smoke budget reduction proposal matching Atlantis_VFX_Coediting_Demo.html & Plan Section 6.2.
    public VfxOperationResult GenerateMobileBudgetProposal(string? documentId = null, string? requestId = null)
    {
        DocumentSlot? slot = GetSlot(documentId);
        if (slot is null) return new(false, "DocumentNotFound", "Document not found.", 0);
        VfxEmitterModel? smoke = slot.Document.FindEmitter("smoke");
        if (smoke is null) return new(false, "EmitterNotFound", "No 'smoke' emitter in document.", slot.Revision, slot.Document.Id);

        uint targetCount = Math.Min(smoke.BurstCount, 12u);
        uint targetLife = Math.Min(smoke.LifeTicksMax, 36u);
        if (targetCount * targetLife == smoke.BurstCount * smoke.LifeTicksMax)
        {
            targetCount = Math.Max(1u, smoke.BurstCount / 2u);
            targetLife = Math.Max(1u, smoke.LifeTicksMax * 2u / 3u);
        }

        var ops = new List<VfxEditOp>
        {
            new("set", "smoke", "count", targetCount),
            new("set", "smoke", "lifeTicks", targetLife),
        };
        var scope = new VfxScope(
            AllowedEmitters: new HashSet<string>(StringComparer.Ordinal) { "smoke" },
            AllowedFields: new HashSet<string>(StringComparer.Ordinal) { "count", "lifeTicks" },
            RequireSmokeBudgetReduction: true);

        return Propose(
            slot.Document.Id,
            slot.Revision,
            requestId ?? $"impact-{++_proposalSeq:000}",
            ops,
            VfxActorKind.Agent,
            scope,
            "Reduce mobile smoke overdraw (keep flash & sparks locked)");
    }

    private string? ResolveId(string? documentId)
    {
        if (!string.IsNullOrWhiteSpace(documentId)) return documentId;
        return _activeDocumentId;
    }

    private DocumentSlot? GetSlot(string? documentId)
    {
        string? resolved = ResolveId(documentId);
        return resolved is not null && _documents.TryGetValue(resolved, out DocumentSlot? slot) ? slot : null;
    }

    private static string ComputeSha256(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string ComputePayloadDigest(string docId, int rev, IReadOnlyList<VfxEditOp> ops)
    {
        string canonical = JsonSerializer.Serialize(new { docId, rev, ops });
        return ComputeSha256(canonical);
    }

    public static double ReadFieldValue(VfxEmitterModel emitter, string field) => VfxModuleRegistry.CanonicalizeField(field) switch
    {
        "count" => emitter.BurstCount,
        "lifeTicks" => emitter.LifeTicksMax,
        "lifeTicksMin" => emitter.LifeTicksMin,
        "lifeTicksMax" => emitter.LifeTicksMax,
        "startTick" => emitter.StartTick,
        "capacity" => emitter.Capacity,
        "ratePerSecond" => emitter.RatePerSecond,
        "emitDurationTicks" => emitter.EmitDurationTicks,
        "loopCount" => emitter.LoopCount,
        "loopPeriodTicks" => emitter.LoopPeriodTicks,
        "shapeRadius" => emitter.ShapeRadius,
        "speedMin" => emitter.SpeedMin,
        "speedMax" => emitter.SpeedMax,
        "tiltMinRadians" => emitter.TiltMinRadians,
        "tiltMaxRadians" => emitter.TiltMaxRadians,
        "sizeMin" => emitter.SizeMin,
        "sizeMax" => emitter.SizeMax,
        "gravityY" => emitter.Gravity[1],
        "buoyancy" => emitter.Buoyancy,
        "drag" => emitter.Drag,
        "hdrIntensity" => emitter.HdrIntensity,
        "alpha" => emitter.BaseColorRgba[3],
        "stretchFactor" => emitter.StretchFactor,
        "flipbookCols" => emitter.FlipbookCols,
        "flipbookRows" => emitter.FlipbookRows,
        "flipbookBlend" => emitter.FlipbookBlend ? 1.0 : 0.0,
        "softFadeMeters" => emitter.SoftFadeMeters,
        "ribbonMaxPoints" => emitter.RibbonMaxPoints,
        "ribbonMinSegmentDist" => emitter.RibbonMinSegmentDist,
        "ribbonTeleportDist" => emitter.RibbonTeleportDist,
        "ribbonUvTileLength" => emitter.RibbonUvTileLength,
        "ribbonWidth" => emitter.RibbonWidth,
        "triggeredOnly" => emitter.TriggeredOnly ? 1.0 : 0.0,
        "lightingInfluence" => emitter.LightingInfluence,
        "fogInfluence" => emitter.FogInfluence,
        "turbulenceStrength" => emitter.TurbulenceStrength,
        "turbulenceFrequency" => emitter.TurbulenceFrequency,
        "turbulenceScrollSpeed" => emitter.TurbulenceScrollSpeed,
        "vortexStrength" => emitter.VortexStrength,
        "vortexPull" => emitter.VortexPull,
        "collisionPlaneY" => emitter.CollisionPlaneY,
        "collisionBounce" => emitter.CollisionBounce,
        "collisionFriction" => emitter.CollisionFriction,
        "collisionRadius" => emitter.CollisionRadius,
        "depthCollisionMode" => (double)emitter.DepthCollisionMode,
        "depthCollisionThickness" => emitter.DepthCollisionThickness,
        "simulationTier" => (double)emitter.SimulationTier,
        _ => double.NaN,
    };

    private static bool TryApplyFieldSet(
        VfxEmitterModel emitter,
        string canonicalField,
        double value,
        out double oldValue,
        out string? errorCode,
        out string? errorMessage)
    {
        oldValue = ReadFieldValue(emitter, canonicalField);
        errorCode = null;
        errorMessage = null;

        if (!double.IsFinite(value))
        {
            errorCode = "InvalidValue";
            errorMessage = $"Value for '{canonicalField}' must be finite.";
            return false;
        }
        if (!VfxModuleRegistry.TryGetField(canonicalField, out VfxFieldDescriptor desc))
        {
            errorCode = "UnknownField";
            errorMessage = $"Unknown VFX emitter field '{canonicalField}'.";
            return false;
        }
        if (value < desc.MinValue || value > desc.MaxValue)
        {
            errorCode = "OutOfRange";
            errorMessage = $"Field '{canonicalField}' value {value} is outside [{desc.MinValue}, {desc.MaxValue}] ({desc.Unit}).";
            return false;
        }
        if (desc.ValueType == "int" && Math.Abs(value - Math.Round(value)) > 1e-6)
        {
            errorCode = "OutOfRange";
            errorMessage = $"Field '{canonicalField}' requires an integer value.";
            return false;
        }

        switch (canonicalField)
        {
            case "count":
                emitter.BurstCount = (uint)Math.Round(value);
                if (emitter.Capacity < emitter.BurstCount) emitter.Capacity = emitter.BurstCount;
                return true;
            case "lifeTicks":
                uint life = (uint)Math.Round(value);
                emitter.LifeTicksMin = life;
                emitter.LifeTicksMax = life;
                return true;
            case "lifeTicksMin":
                emitter.LifeTicksMin = (uint)Math.Round(value);
                if (emitter.LifeTicksMax < emitter.LifeTicksMin) emitter.LifeTicksMax = emitter.LifeTicksMin;
                return true;
            case "lifeTicksMax":
                emitter.LifeTicksMax = (uint)Math.Round(value);
                if (emitter.LifeTicksMin > emitter.LifeTicksMax) emitter.LifeTicksMin = emitter.LifeTicksMax;
                return true;
            case "startTick":
                emitter.StartTick = (uint)Math.Round(value);
                return true;
            case "capacity":
                emitter.Capacity = (uint)Math.Round(value);
                return true;
            case "ratePerSecond":
                emitter.RatePerSecond = (float)value;
                return true;
            case "emitDurationTicks":
                emitter.EmitDurationTicks = (uint)Math.Round(value);
                return true;
            case "loopCount":
                emitter.LoopCount = (uint)Math.Round(value);
                return true;
            case "loopPeriodTicks":
                emitter.LoopPeriodTicks = (uint)Math.Round(value);
                return true;
            case "shapeRadius":
                emitter.ShapeRadius = (float)value;
                return true;
            case "speedMin":
                emitter.SpeedMin = (float)value;
                if (emitter.SpeedMax < emitter.SpeedMin) emitter.SpeedMax = emitter.SpeedMin;
                return true;
            case "speedMax":
                emitter.SpeedMax = (float)value;
                if (emitter.SpeedMin > emitter.SpeedMax) emitter.SpeedMin = emitter.SpeedMax;
                return true;
            case "tiltMinRadians":
                emitter.TiltMinRadians = (float)value;
                return true;
            case "tiltMaxRadians":
                emitter.TiltMaxRadians = (float)value;
                return true;
            case "sizeMin":
                emitter.SizeMin = (float)value;
                if (emitter.SizeMax < emitter.SizeMin) emitter.SizeMax = emitter.SizeMin;
                return true;
            case "sizeMax":
                emitter.SizeMax = (float)value;
                if (emitter.SizeMin > emitter.SizeMax) emitter.SizeMin = emitter.SizeMax;
                return true;
            case "gravityY":
                emitter.Gravity[1] = (float)value;
                return true;
            case "buoyancy":
                emitter.Buoyancy = (float)value;
                return true;
            case "drag":
                emitter.Drag = (float)value;
                return true;
            case "hdrIntensity":
                emitter.HdrIntensity = (float)value;
                return true;
            case "alpha":
                emitter.BaseColorRgba[3] = (float)value;
                return true;
            case "stretchFactor":
                emitter.StretchFactor = (float)value;
                return true;
            case "flipbookCols":
                emitter.FlipbookCols = (byte)Math.Round(value);
                return true;
            case "flipbookRows":
                emitter.FlipbookRows = (byte)Math.Round(value);
                return true;
            case "flipbookBlend":
                emitter.FlipbookBlend = Math.Round(value) != 0.0;
                return true;
            case "softFadeMeters":
                emitter.SoftFadeMeters = (float)value;
                return true;
            case "ribbonMaxPoints":
                emitter.RibbonMaxPoints = (uint)Math.Round(value);
                return true;
            case "ribbonMinSegmentDist":
                emitter.RibbonMinSegmentDist = (float)value;
                return true;
            case "ribbonTeleportDist":
                emitter.RibbonTeleportDist = (float)value;
                return true;
            case "ribbonUvTileLength":
                emitter.RibbonUvTileLength = (float)value;
                return true;
            case "ribbonWidth":
                emitter.RibbonWidth = (float)value;
                return true;
            case "triggeredOnly":
                emitter.TriggeredOnly = Math.Round(value) != 0.0;
                return true;
            case "lightingInfluence":
                emitter.LightingInfluence = (float)value;
                return true;
            case "fogInfluence":
                emitter.FogInfluence = (float)value;
                return true;
            case "turbulenceStrength":
                emitter.TurbulenceStrength = (float)value;
                return true;
            case "turbulenceFrequency":
                emitter.TurbulenceFrequency = (float)value;
                return true;
            case "turbulenceScrollSpeed":
                emitter.TurbulenceScrollSpeed = (float)value;
                return true;
            case "vortexStrength":
                emitter.VortexStrength = (float)value;
                return true;
            case "vortexPull":
                emitter.VortexPull = (float)value;
                return true;
            case "collisionPlaneY":
                emitter.CollisionPlaneY = (float)value;
                return true;
            case "collisionBounce":
                emitter.CollisionBounce = (float)value;
                return true;
            case "collisionFriction":
                emitter.CollisionFriction = (float)value;
                return true;
            case "collisionRadius":
                emitter.CollisionRadius = (float)value;
                return true;
            case "depthCollisionMode":
                emitter.DepthCollisionMode = (VfxDepthCollisionKind)(byte)Math.Round(value);
                return true;
            case "depthCollisionThickness":
                emitter.DepthCollisionThickness = (float)value;
                return true;
            case "simulationTier":
                emitter.SimulationTier = (VfxSimulationTierKind)(byte)Math.Round(value);
                return true;
            default:
                errorCode = "UnknownField";
                errorMessage = $"Unsupported field '{canonicalField}'.";
                return false;
        }
    }
}
