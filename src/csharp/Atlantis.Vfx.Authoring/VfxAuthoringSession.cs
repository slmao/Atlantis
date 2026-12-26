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
    double Value,
    string? TextValue = null);

public sealed record VfxFieldChange(
    string EmitterId,
    string Field,
    double OldValue,
    double NewValue,
    float[]? OldArray = null,
    float[]? NewArray = null,
    string? OldText = null,
    string? NewText = null,
    IReadOnlyList<VfxGradientStop>? OldColorStops = null,
    IReadOnlyList<VfxGradientStop>? NewColorStops = null,
    string? GroupField = null,
    IReadOnlyList<VfxCurveKey>? OldSizeKeys = null,
    IReadOnlyList<VfxCurveKey>? NewSizeKeys = null);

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

// Single-writer transactional co-authoring session shared by Editor, CLI, and MCP (Spec 0291 R5 / Spec 0298 / ADR 0333).
public sealed class VfxAuthoringSession
{
    private static readonly Regex RequestIdPattern = new("^[A-Za-z0-9._-]{1,64}$", RegexOptions.Compiled);
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private sealed record UndoFrame(
        VfxEffectDocument DocumentSnapshot,
        bool[] HistoryUndoneSnapshot);

    private sealed class DocumentSlot
    {
        public required string SessionId;
        public required VfxEffectDocument Document;
        public string? CanonicalPath;
        public string? DiskSha256;
        public int Revision = 1;
        public int SavedRevision = 1;
        public string? SavedSemanticHash;
        public VfxProposalRecord? StagedProposal;
        public readonly Dictionary<string, (string PayloadDigest, VfxOperationResult Receipt)> Receipts = new(StringComparer.Ordinal);
        public readonly List<VfxHistoryTransaction> History = [];
        public readonly Stack<UndoFrame> UndoSnapshots = new();
        public readonly Stack<UndoFrame> RedoSnapshots = new();

        public bool IsDirty =>
            SavedSemanticHash is null
                ? History.Any(static t => !t.Undone) || Revision != SavedRevision
                : !string.Equals(Document.ComputeSemanticHash(), SavedSemanticHash, StringComparison.Ordinal);
    }

    private readonly object _syncRoot = new();
    private readonly Dictionary<string, DocumentSlot> _documents = new(StringComparer.Ordinal);
    private string? _activeDocumentId;
    private int _proposalSeq;
    private int _txSeq;

    public VfxSessionPolicy Policy { get; set; } = new();

    public IReadOnlyList<string> DocumentIds
    {
        get
        {
            lock (_syncRoot)
            {
                return _documents.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToList();
            }
        }
    }

    public string? ActiveDocumentId
    {
        get
        {
            lock (_syncRoot)
            {
                return _activeDocumentId;
            }
        }
    }

    // Spec 0298 R1 / ADR 0333 D1: Non-destructive OpenDocument.
    // Same canonical path activates existing slot unless replaceExisting=true; duplicate ID refuses unless replaceExisting=true.
    public VfxEffectDocument OpenDocument(
        VfxEffectDocument document,
        string? filePath = null,
        string? diskSha256 = null,
        bool replaceExisting = false)
    {
        lock (_syncRoot)
        {
            VfxEffectDocument clone = document.Clone();
            string? canonical = string.IsNullOrWhiteSpace(filePath) ? null : Path.GetFullPath(filePath);

            if (canonical is not null)
            {
                DocumentSlot? existingByPath = FindSlotByPathLocked(canonical);
                if (existingByPath is not null)
                {
                    if (!replaceExisting)
                    {
                        _activeDocumentId = existingByPath.SessionId;
                        return existingByPath.Document.Clone();
                    }

                    string key = existingByPath.SessionId;
                    _documents[key] = CreateFreshSlot(key, clone, canonical, diskSha256);
                    _activeDocumentId = key;
                    return clone.Clone();
                }
            }

            if (_documents.ContainsKey(clone.Id))
            {
                if (!replaceExisting)
                {
                    throw new InvalidOperationException(
                        $"Document '{clone.Id}' is already open in session; activate it, allocate a unique ID, or reload explicitly.");
                }
            }

            _documents[clone.Id] = CreateFreshSlot(clone.Id, clone, canonical, diskSha256);
            _activeDocumentId = clone.Id;
            return clone.Clone();
        }
    }

    public VfxEffectDocument OpenFile(string filePath, bool reload = false)
    {
        return OpenFileWithSessionId(filePath, out _, reload);
    }

    // Opens a .vfx.json file keyed by canonical path; distinct files sharing a JSON id receive disambiguated session IDs.
    public VfxEffectDocument OpenFileWithSessionId(string filePath, out string sessionId, bool reload = false)
    {
        string full = Path.GetFullPath(filePath);
        lock (_syncRoot)
        {
            DocumentSlot? existingByPath = FindSlotByPathLocked(full);
            if (existingByPath is not null && !reload)
            {
                _activeDocumentId = existingByPath.SessionId;
                sessionId = existingByPath.SessionId;
                return existingByPath.Document.Clone();
            }

            string text = File.ReadAllText(full, Encoding.UTF8);
            string sha = ComputeSha256(text);
            VfxEffectDocument doc = VfxEffectDocument.Deserialize(text);

            if (existingByPath is not null)
            {
                string key = existingByPath.SessionId;
                _documents[key] = CreateFreshSlot(key, doc, full, sha);
                _activeDocumentId = key;
                sessionId = key;
                return doc.Clone();
            }

            string assignedId = _documents.ContainsKey(doc.Id)
                ? AllocateUniqueSessionIdLocked(doc.Id, "#")
                : doc.Id;
            _documents[assignedId] = CreateFreshSlot(assignedId, doc, full, sha);
            _activeDocumentId = assignedId;
            sessionId = assignedId;
            return doc.Clone();
        }
    }

    public VfxOperationResult ReloadFile(string? documentId = null, bool discardUnsaved = false, VfxActorKind actor = VfxActorKind.Human)
    {
        lock (_syncRoot)
        {
            if (actor == VfxActorKind.Agent && !Policy.AllowAiDraftWrites)
            {
                DocumentSlot? s = GetSlotLocked(documentId);
                return new(false, "WriteNotAuthorized", "AI reload requires explicit draft write authorization.", s?.Revision ?? 0, s?.SessionId);
            }

            DocumentSlot? slot = GetSlotLocked(documentId);
            if (slot is null) return new(false, "DocumentNotFound", "Document not found.", 0);
            if (string.IsNullOrWhiteSpace(slot.CanonicalPath))
                return new(false, "NoTargetPath", "Document is not bound to a file on disk.", slot.Revision, slot.SessionId);
            if (slot.IsDirty && !discardUnsaved)
                return new(false, "UnsavedChanges", "Document has unsaved edits; confirm discardUnsaved=true to reload from disk.", slot.Revision, slot.SessionId);
            if (!File.Exists(slot.CanonicalPath))
                return new(false, "FileDeletedExternally", $"File '{slot.CanonicalPath}' no longer exists on disk.", slot.Revision, slot.SessionId);

            string text = File.ReadAllText(slot.CanonicalPath, Encoding.UTF8);
            string sha = ComputeSha256(text);
            VfxEffectDocument doc = VfxEffectDocument.Deserialize(text);
            _documents[slot.SessionId] = CreateFreshSlot(slot.SessionId, doc, slot.CanonicalPath, sha);
            _activeDocumentId = slot.SessionId;
            return new(true, null, $"Reloaded '{slot.SessionId}' from '{slot.CanonicalPath}'.", 1, slot.SessionId, doc.ComputeSemanticHash());
        }
    }

    // Spec 0298 R1 / R4: Explicit duplicate documentId refuses without mutating existing draft; omitted ID allocates unique variant ID.
    public VfxEffectDocument CreateFromTemplate(
        string templateName,
        string? documentId = null,
        string? savePath = null,
        VfxActorKind actor = VfxActorKind.Human)
    {
        lock (_syncRoot)
        {
            if (actor == VfxActorKind.Agent && !Policy.AllowAiDraftWrites)
                throw new UnauthorizedAccessException("AI document creation is disabled when AllowAiDraftWrites is false.");

            VfxEffectDocument doc = VfxEffectDocument.CreateFromTemplate(templateName, documentId);
            bool explicitId = !string.IsNullOrWhiteSpace(documentId);
            if (explicitId)
            {
                if (_documents.ContainsKey(doc.Id))
                {
                    throw new InvalidOperationException(
                        $"Document '{doc.Id}' is already open in session; refusing duplicate creation to preserve existing draft.");
                }
            }
            else if (_documents.ContainsKey(doc.Id))
            {
                doc.Id = AllocateUniqueSessionIdLocked(doc.Id, ".");
                doc.AssetGuid = Guid.NewGuid().ToString("D");
            }

            string? canonical = string.IsNullOrWhiteSpace(savePath) ? null : Path.GetFullPath(savePath);
            _documents[doc.Id] = CreateFreshSlot(doc.Id, doc, canonical, diskSha256: null);
            _activeDocumentId = doc.Id;
            return doc.Clone();
        }
    }

    public VfxOperationResult TryCreateFromTemplate(
        string templateName,
        string? documentId = null,
        string? savePath = null,
        VfxActorKind actor = VfxActorKind.Human)
    {
        lock (_syncRoot)
        {
            if (actor == VfxActorKind.Agent && !Policy.AllowAiDraftWrites)
            {
                DocumentSlot? active = GetSlotLocked(null);
                return new(false, "WriteNotAuthorized", "AI document creation requires explicit draft write authorization.",
                    active?.Revision ?? 0, active?.SessionId);
            }

            VfxEffectDocument doc = VfxEffectDocument.CreateFromTemplate(templateName, documentId);
            bool explicitId = !string.IsNullOrWhiteSpace(documentId);
            if (explicitId && _documents.ContainsKey(doc.Id))
            {
                DocumentSlot existing = _documents[doc.Id];
                return new(false, "DocumentAlreadyExists",
                    $"Document '{doc.Id}' is already open; existing draft preserved.",
                    existing.Revision, existing.SessionId, existing.Document.ComputeSemanticHash());
            }

            if (!explicitId && _documents.ContainsKey(doc.Id))
            {
                doc.Id = AllocateUniqueSessionIdLocked(doc.Id, ".");
                doc.AssetGuid = Guid.NewGuid().ToString("D");
            }

            string? canonical = string.IsNullOrWhiteSpace(savePath) ? null : Path.GetFullPath(savePath);
            _documents[doc.Id] = CreateFreshSlot(doc.Id, doc, canonical, diskSha256: null);
            _activeDocumentId = doc.Id;
            return new(true, null, $"Created '{doc.Id}' from template '{templateName}'.", 1, doc.Id, doc.ComputeSemanticHash());
        }
    }

    public VfxOperationResult ActivateDocument(string documentIdOrPath)
    {
        lock (_syncRoot)
        {
            if (string.IsNullOrWhiteSpace(documentIdOrPath))
                return new(false, "DocumentNotFound", "Document identifier is empty.", 0);

            DocumentSlot? slot = GetSlotLocked(documentIdOrPath);
            if (slot is null)
            {
                try
                {
                    slot = FindSlotByPathLocked(Path.GetFullPath(documentIdOrPath));
                }
                catch
                {
                    slot = null;
                }
            }

            if (slot is null)
                return new(false, "DocumentNotFound", $"Unknown document '{documentIdOrPath}'.", 0);

            _activeDocumentId = slot.SessionId;
            return new(true, null, $"Activated document '{slot.SessionId}' (rev {slot.Revision}).",
                slot.Revision, slot.SessionId, slot.Document.ComputeSemanticHash());
        }
    }

    public VfxOperationResult ResetDocumentFromTemplate(
        string? documentId,
        string templateName,
        bool discardUnsaved = false,
        VfxActorKind actor = VfxActorKind.Human)
    {
        lock (_syncRoot)
        {
            if (actor == VfxActorKind.Agent && !Policy.AllowAiDraftWrites)
            {
                DocumentSlot? s = GetSlotLocked(documentId);
                return new(false, "WriteNotAuthorized", "AI reset requires explicit draft write authorization.", s?.Revision ?? 0, s?.SessionId);
            }

            DocumentSlot? slot = GetSlotLocked(documentId);
            if (slot is null) return new(false, "DocumentNotFound", "Document not found.", 0);
            if (slot.IsDirty && !discardUnsaved)
            {
                return new(false, "UnsavedChanges",
                    $"Document '{slot.SessionId}' has unsaved changes; pass discardUnsaved=true to reset from template.",
                    slot.Revision, slot.SessionId, slot.Document.ComputeSemanticHash());
            }

            VfxEffectDocument fresh = VfxEffectDocument.CreateFromTemplate(templateName, slot.Document.Id);
            _documents[slot.SessionId] = CreateFreshSlot(slot.SessionId, fresh, slot.CanonicalPath, slot.DiskSha256);
            _activeDocumentId = slot.SessionId;
            return new(true, null, $"Reset '{slot.SessionId}' from template '{templateName}'.", 1, slot.SessionId, fresh.ComputeSemanticHash());
        }
    }

    public bool IsDocumentDirty(string? documentId = null)
    {
        lock (_syncRoot)
        {
            DocumentSlot? slot = GetSlotLocked(documentId);
            return slot is not null && slot.IsDirty;
        }
    }

    public bool TryGetDocument(string? documentId, out VfxEffectDocument document, out int revision, out string? path, out VfxProposalRecord? staged)
    {
        return TryGetDocumentDetails(documentId, out _, out document, out revision, out path, out staged, out _);
    }

    public bool TryGetDocumentDetails(
        string? documentId,
        out string sessionId,
        out VfxEffectDocument document,
        out int revision,
        out string? path,
        out VfxProposalRecord? staged,
        out bool isDirty)
    {
        lock (_syncRoot)
        {
            DocumentSlot? slot = GetSlotLocked(documentId);
            if (slot is not null)
            {
                sessionId = slot.SessionId;
                document = slot.Document.Clone();
                revision = slot.Revision;
                path = slot.CanonicalPath;
                staged = slot.StagedProposal;
                isDirty = slot.IsDirty;
                return true;
            }
            sessionId = "";
            document = null!;
            revision = 0;
            path = null;
            staged = null;
            isDirty = false;
            return false;
        }
    }

    public IReadOnlyList<VfxHistoryTransaction> GetHistory(string? documentId = null)
    {
        lock (_syncRoot)
        {
            DocumentSlot? slot = GetSlotLocked(documentId);
            return slot is null ? [] : slot.History.ToList();
        }
    }

    public VfxOperationResult ValidateDocument(string? documentId = null)
    {
        lock (_syncRoot)
        {
            DocumentSlot? slot = GetSlotLocked(documentId);
            if (slot is null) return new(false, "DocumentNotFound", "No open VFX document matches the request.", 0);
            IReadOnlyList<VfxDiagnostic> diags = VfxBinaryCompiler.Validate(slot.Document, Policy.MobileSmokeTickBudget);
            bool ok = !diags.Any(d => d.Severity == VfxDiagnosticSeverity.Error);
            return new(ok, ok ? null : "ValidationFailed", ok ? "Validation passed." : "Validation reported errors.",
                slot.Revision, slot.SessionId, slot.Document.ComputeSemanticHash(), Diagnostics: diags);
        }
    }

    // Spec 0319 R1: Document validation extended with real project .png/.atex texture & catalog resolution + tier budgets.
    public VfxOperationResult ValidateDocumentWithProjectAssets(
        string? documentId,
        string? projectRoot,
        string? catalogPath = null,
        string targetTier = "desktop")
    {
        string normalizedTier = string.IsNullOrWhiteSpace(targetTier) ? "desktop" : targetTier.Trim().ToLowerInvariant();
        if (normalizedTier is not ("desktop" or "mobile"))
        {
            return new(false, "InvalidValue", $"Unsupported targetTier '{targetTier}'. Expected 'desktop' or 'mobile'.", 0);
        }

        lock (_syncRoot)
        {
            DocumentSlot? slot = GetSlotLocked(documentId);
            if (slot is null) return new(false, "DocumentNotFound", "No open VFX document matches the request.", 0);

            VfxEffectDocument doc = slot.Document;
            var diags = new List<VfxDiagnostic>(VfxBinaryCompiler.Validate(doc, Policy.MobileSmokeTickBudget));

            string? resolvedRoot = !string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot)
                ? Path.GetFullPath(projectRoot)
                : null;
            string? resolvedCatalog = !string.IsNullOrWhiteSpace(catalogPath) && File.Exists(catalogPath)
                ? Path.GetFullPath(catalogPath)
                : (resolvedRoot is not null && File.Exists(Path.Combine(resolvedRoot, "assets", "asset_catalog.txt"))
                    ? Path.Combine(resolvedRoot, "assets", "asset_catalog.txt")
                    : null);
            string? catalogDir = resolvedCatalog is not null ? Path.GetDirectoryName(resolvedCatalog) : null;

            Dictionary<string, VfxCatalogAssetEntry> catalogTextures = resolvedCatalog is not null
                ? VfxCatalogAssetBrowser.LoadTextures(resolvedCatalog)
                    .GroupBy(static e => e.Guid, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, VfxCatalogAssetEntry>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> catalogMeshes = resolvedCatalog is not null
                ? new HashSet<string>(VfxCatalogAssetBrowser.LoadMeshes(resolvedCatalog).Select(static m => m.Guid), StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            bool isMobile = normalizedTier == "mobile";
            int maxDim = isMobile ? VfxTextureCodec.MobileMaxTextureDimension : VfxTextureCodec.MaxTextureDimension;
            long maxTotalBytes = isMobile ? VfxTextureCodec.MobileMaxPackageTextureVramBytes : VfxTextureCodec.DesktopMaxPackageTextureVramBytes;
            long totalUniqueBytes = 0L;
            var seenUniqueTexSha = new HashSet<string>(StringComparer.Ordinal);

            foreach (VfxEmitterModel em in doc.Emitters)
            {
                if (!string.IsNullOrWhiteSpace(em.CustomMeshAssetGuid) &&
                    VfxBinaryCompiler.TryParseCanonicalGuidBytes(em.CustomMeshAssetGuid, out byte[] meshBytes) &&
                    meshBytes.Any(static b => b != 0))
                {
                    if (catalogMeshes.Count == 0 || !catalogMeshes.Contains(em.CustomMeshAssetGuid.Trim()))
                    {
                        diags.Add(new VfxDiagnostic(
                            "UnresolvedCustomMeshGuid", VfxDiagnosticSeverity.Error, doc.Id, em.Id, "output.mesh", "customMeshAssetGuid",
                            null, null, null,
                            $"Emitter '{em.Id}' customMeshAssetGuid '{em.CustomMeshAssetGuid}' was not found in catalog as type=mesh."));
                    }
                }

                bool hasPath = !string.IsNullOrWhiteSpace(em.TextureAssetPath);
                bool hasGuid = !string.IsNullOrWhiteSpace(em.TextureAssetGuid);
                if (!hasPath && !hasGuid) continue;
                if (hasPath && hasGuid) continue; // Already flagged as AmbiguousTextureBinding by compiler.

                string? resolvedFile = null;
                string fieldName = hasPath ? "textureAssetPath" : "textureAssetGuid";
                string label = hasPath ? em.TextureAssetPath!.Trim() : em.TextureAssetGuid!.Trim().ToLowerInvariant();
                if (hasPath)
                {
                    string normPath = label.Replace('\\', '/');
                    if (!VfxPackageBuilder.IsSafeRelativePath(normPath) || !VfxTextureCodec.IsSupportedTextureFileName(normPath))
                        continue; // Already flagged by VfxBinaryCompiler.Validate.
                    resolvedFile = ResolveProjectAssetFile(resolvedRoot, normPath);
                }
                else
                {
                    if (!catalogTextures.TryGetValue(label, out VfxCatalogAssetEntry? catTex))
                    {
                        diags.Add(new VfxDiagnostic(
                            "UnresolvedTextureAsset", VfxDiagnosticSeverity.Error, doc.Id, em.Id, "output.sprite", fieldName,
                            null, null, null,
                            $"Emitter '{em.Id}' textureAssetGuid '{label}' was not found in catalog as type=texture."));
                        continue;
                    }
                    resolvedFile = ResolveCatalogAssetFile(catalogDir, resolvedRoot, catTex.Path);
                }

                if (resolvedFile is null || !File.Exists(resolvedFile))
                {
                    diags.Add(new VfxDiagnostic(
                        "UnresolvedTextureAsset", VfxDiagnosticSeverity.Error, doc.Id, em.Id, "output.sprite", fieldName,
                        null, null, null,
                        $"Emitter '{em.Id}' bound texture '{label}' was not found under project root '{resolvedRoot ?? "(none)"}'."));
                    continue;
                }

                byte[] fileBytes = File.ReadAllBytes(resolvedFile);
                if (!VfxTextureCodec.TryDecodeRgba8(fileBytes, resolvedFile, out VfxTextureInfo? info, out _, out string? errCode, out string? errMsg) ||
                    info is null)
                {
                    diags.Add(new VfxDiagnostic(
                        errCode ?? "InvalidTextureAsset", VfxDiagnosticSeverity.Error, doc.Id, em.Id, "output.sprite", fieldName,
                        null, null, null,
                        $"Emitter '{em.Id}' texture '{label}' failed validation: {errMsg}"));
                    continue;
                }

                string sha = Convert.ToHexStringLower(SHA256.HashData(fileBytes));
                if (seenUniqueTexSha.Add(sha))
                {
                    totalUniqueBytes += (long)info.Width * info.Height * 4L;
                }

                if (info.Width > maxDim || info.Height > maxDim)
                {
                    diags.Add(new VfxDiagnostic(
                        isMobile ? "MobileTextureBudgetExceeded" : "TextureDimensionExceeded",
                        VfxDiagnosticSeverity.Error, doc.Id, em.Id, "output.sprite", fieldName,
                        null, Math.Max(info.Width, info.Height), maxDim,
                        $"Emitter '{em.Id}' texture '{label}' ({info.Width}x{info.Height}) exceeds {normalizedTier} limit ({maxDim}x{maxDim})."));
                }

                if ((em.FlipbookCols > 1 || em.FlipbookRows > 1) &&
                    (info.Width % em.FlipbookCols != 0 || info.Height % em.FlipbookRows != 0))
                {
                    diags.Add(new VfxDiagnostic(
                        "FlipbookAtlasNotDivisible", VfxDiagnosticSeverity.Warning, doc.Id, em.Id, "output.sprite", "flipbookCols",
                        null, null, null,
                        $"Emitter '{em.Id}' texture '{label}' ({info.Width}x{info.Height}) is not evenly divisible by {em.FlipbookCols}x{em.FlipbookRows}."));
                }
            }

            if (totalUniqueBytes > maxTotalBytes)
            {
                diags.Add(new VfxDiagnostic(
                    isMobile ? "MobileTextureBudgetExceeded" : "PackageTextureBudgetExceeded",
                    VfxDiagnosticSeverity.Error, doc.Id, null, "output.sprite", "textureAssetPath",
                    null, totalUniqueBytes, maxTotalBytes,
                    $"Effect '{doc.Id}' bound textures total {totalUniqueBytes} B, exceeding {normalizedTier} limit ({maxTotalBytes} B)."));
            }

            if (!diags.Any(static d => d.Severity == VfxDiagnosticSeverity.Error))
            {
                VfxSimulationSummary sim = VfxCpuSimulator.Simulate(doc, 72u);
                (double overdraw, int gpuCount, _, bool desktopPass, bool mobilePass) = VfxBatchVerifier.EvaluateBudget(doc, sim);
                if (!desktopPass)
                {
                    diags.Add(new VfxDiagnostic(
                        "DesktopBudgetExceeded", VfxDiagnosticSeverity.Error, doc.Id, null, null, null,
                        null, overdraw, 24.0,
                        $"Effect '{doc.Id}' exceeds desktop budget (peak={sim.PeakLiveParticles}, overdraw={overdraw:0.00}x)."));
                }
                else if (isMobile && !mobilePass)
                {
                    diags.Add(new VfxDiagnostic(
                        "MobileBudgetExceeded", VfxDiagnosticSeverity.Error, doc.Id, null, null, null,
                        null, overdraw, 4.0,
                        $"Effect '{doc.Id}' exceeds mobile budget (peak={sim.PeakLiveParticles}, overdraw={overdraw:0.00}x, gpuEmitters={gpuCount})."));
                }
            }

            bool ok = !diags.Any(static d => d.Severity == VfxDiagnosticSeverity.Error);
            return new(ok, ok ? null : "ValidationFailed",
                ok ? $"Validation passed ({normalizedTier}, project assets verified)." : $"Validation reported errors ({normalizedTier}).",
                slot.Revision, slot.SessionId, doc.ComputeSemanticHash(), Diagnostics: diags);
        }
    }

    private static string? ResolveProjectAssetFile(string? projectRoot, string safeRelativePath)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot)) return null;
        string osRel = safeRelativePath.Replace('/', Path.DirectorySeparatorChar);
        foreach (string root in new[] { projectRoot, Path.Combine(projectRoot, "assets") })
        {
            if (!Directory.Exists(root)) continue;
            string fullRoot = Path.GetFullPath(root);
            string prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
            string candidate = Path.GetFullPath(Path.Combine(fullRoot, osRel));
            if (candidate.StartsWith(prefix, PathComparison) && File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static string? ResolveCatalogAssetFile(string? catalogDir, string? projectRoot, string catalogRelPath)
    {
        string osRel = catalogRelPath.Replace('/', Path.DirectorySeparatorChar);
        if (!string.IsNullOrWhiteSpace(catalogDir))
        {
            string inCat = Path.GetFullPath(Path.Combine(catalogDir, osRel));
            if (File.Exists(inCat)) return inCat;
        }
        return ResolveProjectAssetFile(projectRoot, catalogRelPath.Replace('\\', '/'));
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
        lock (_syncRoot)
        {
            DocumentSlot? slot = GetSlotLocked(documentId);
            if (slot is null)
                return new(false, "DocumentNotFound", $"Unknown document '{documentId}'.", 0);

            if (string.IsNullOrWhiteSpace(requestId) || !RequestIdPattern.IsMatch(requestId))
                return new(false, "InvalidRequestId", "requestId must be 1..64 ASCII letters, digits, '.', '_', or '-'.", slot.Revision, slot.SessionId);

            string receiptKey = $"{actor}:{slot.Revision}:{requestId}";
            string payloadDigest = ComputePayloadDigest(slot.SessionId, expectedRevision, ops);
            if (slot.Receipts.TryGetValue(receiptKey, out var cached))
            {
                if (string.Equals(cached.PayloadDigest, payloadDigest, StringComparison.Ordinal))
                {
                    return cached.Receipt with { WasIdempotentReplay = true };
                }
                return new(false, "RequestIdConflict",
                    $"RequestId '{requestId}' was already used at revision {slot.Revision} with different payload.",
                    slot.Revision, slot.SessionId);
            }

            if (slot.Document.IsReadOnly)
                return new(false, "UnknownSchemaReadOnly", slot.Document.ReadOnlyReason ?? "Document is read-only.", slot.Revision, slot.SessionId);

            if (actor == VfxActorKind.Agent && slot.Document.IsSharedTemplate && !Policy.AllowSharedTemplateWrites)
                return new(false, "SharedAssetProtected", "Shared template is protected against AI modification; clone to a variant first.", slot.Revision, slot.SessionId);

            if (expectedRevision != slot.Revision)
                return new(false, "StaleRevision", $"Expected revision {expectedRevision}, but current draft is revision {slot.Revision}.", slot.Revision, slot.SessionId);

            if (ops.Count == 0 || ops.Count > 64)
                return new(false, "InvalidOps", "Proposal must contain between 1 and 64 operations.", slot.Revision, slot.SessionId);

            VfxEffectDocument candidate = slot.Document.Clone();
            var changes = new List<VfxFieldChange>(ops.Count * 2);
            var seenTargets = new HashSet<(string Emitter, string Field)>();

            // Reject simultaneous non-empty textureAssetPath + textureAssetGuid on the same emitter in one proposal.
            var proposedNonEmptyTexBindings = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (VfxEditOp op in ops)
            {
                string f = VfxModuleRegistry.CanonicalizeField(op.Field);
                if (f is "textureAssetPath" or "textureAssetGuid" && !string.IsNullOrWhiteSpace(op.TextValue))
                {
                    if (!proposedNonEmptyTexBindings.TryGetValue(op.EmitterId, out HashSet<string>? set))
                    {
                        set = new HashSet<string>(StringComparer.Ordinal);
                        proposedNonEmptyTexBindings[op.EmitterId] = set;
                    }
                    set.Add(f);
                    if (set.Count > 1)
                    {
                        return new(false, "AmbiguousTextureBinding",
                            $"Emitter '{op.EmitterId}' cannot set both non-empty textureAssetPath and textureAssetGuid in one proposal.",
                            slot.Revision, slot.SessionId);
                    }
                }
            }

            foreach (VfxEditOp op in ops)
            {
                if (!string.Equals(op.Op, "set", StringComparison.Ordinal))
                    return new(false, "InvalidOp", $"Unsupported operation '{op.Op}'. V1 supports 'set'.", slot.Revision, slot.SessionId);

                string canonicalField = VfxModuleRegistry.CanonicalizeField(op.Field);
                VfxEmitterModel? emitter = candidate.FindEmitter(op.EmitterId);
                if (emitter is null)
                    return new(false, "EmitterNotFound", $"Emitter '{op.EmitterId}' not found.", slot.Revision, slot.SessionId);

                if (!seenTargets.Add((emitter.Id, canonicalField)))
                    return new(false, "DuplicateField", $"Duplicate write to '{emitter.Id}.{canonicalField}' in one proposal.", slot.Revision, slot.SessionId);

                // Server-enforced lock & scope authorization (caller scope can only narrow, never widen).
                if (actor == VfxActorKind.Agent)
                {
                    if (emitter.AiLocked)
                        return new(false, "ScopeDenied", $"Emitter '{emitter.Id}' is locked against AI edits.", slot.Revision, slot.SessionId);
                    if (emitter.AiEditableFields.Count > 0 && !emitter.AiEditableFields.Contains(canonicalField, StringComparer.Ordinal))
                        return new(false, "ScopeDenied", $"Field '{emitter.Id}.{canonicalField}' is outside emitter's AI-editable field allow-list.", slot.Revision, slot.SessionId);
                    if (scope?.AllowedEmitters is not null && !scope.AllowedEmitters.Contains(emitter.Id))
                        return new(false, "ScopeDenied", $"Emitter '{emitter.Id}' is outside task scope.", slot.Revision, slot.SessionId);
                    if (scope?.AllowedFields is not null && !scope.AllowedFields.Contains(canonicalField))
                        return new(false, "ScopeDenied", $"Field '{canonicalField}' is outside task scope.", slot.Revision, slot.SessionId);
                }

                if (!TryApplyFieldSet(emitter, canonicalField, op.Value, changes, out string? errorCode, out string? errorMessage, op.TextValue))
                    return new(false, errorCode ?? "InvalidValue", errorMessage ?? "Invalid field assignment.", slot.Revision, slot.SessionId);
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
                            slot.Revision, slot.SessionId);
                    }
                }
            }

            IReadOnlyList<VfxDiagnostic> diags = VfxBinaryCompiler.Validate(candidate, Policy.MobileSmokeTickBudget);
            if (diags.Any(d => d.Severity == VfxDiagnosticSeverity.Error))
            {
                return new(false, "ValidationFailed", "Candidate failed validation.", slot.Revision, slot.SessionId, Diagnostics: diags);
            }

            string proposalId = $"prop-{++_proposalSeq:000}";
            var proposal = new VfxProposalRecord(
                proposalId,
                slot.SessionId,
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
                slot.Revision, slot.SessionId, proposal.CandidateHash, Proposal: proposal, Diagnostics: diags);
            slot.Receipts[receiptKey] = (payloadDigest, okResult);
            return okResult;
        }
    }

    // Commits or rejects the staged proposal. Accepting checks revision & policy before atomic mutation.
    public VfxOperationResult Review(string? documentId, string? proposalId, bool accept, VfxActorKind reviewer = VfxActorKind.Human)
    {
        lock (_syncRoot)
        {
            DocumentSlot? slot = GetSlotLocked(documentId);
            if (slot is null) return new(false, "DocumentNotFound", "Document not found.", 0);

            VfxProposalRecord? prop = slot.StagedProposal;
            if (prop is null) return new(false, "NoPendingProposal", "No pending proposal to review.", slot.Revision, slot.SessionId);
            if (!string.IsNullOrWhiteSpace(proposalId) && !string.Equals(prop.ProposalId, proposalId, StringComparison.Ordinal))
                return new(false, "ProposalMismatch", $"Pending proposal is '{prop.ProposalId}', not '{proposalId}'.", slot.Revision, slot.SessionId);

            if (!accept)
            {
                slot.StagedProposal = null;
                return new(true, null, $"Rejected proposal '{prop.ProposalId}'. Active draft unchanged.", slot.Revision, slot.SessionId, slot.Document.ComputeSemanticHash());
            }

            if (reviewer == VfxActorKind.Agent && !Policy.AllowAiDraftWrites)
                return new(false, "WriteNotAuthorized", "AI draft writes require explicit human review or --vfx-allow-writes.", slot.Revision, slot.SessionId);

            if (prop.BaseRevision != slot.Revision)
            {
                slot.StagedProposal = null;
                return new(false, "StaleRevision", $"Proposal was built against rev {prop.BaseRevision}, but draft is now rev {slot.Revision}.", slot.Revision, slot.SessionId);
            }

            slot.UndoSnapshots.Push(CaptureUndoFrame(slot));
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
                slot.Revision, slot.SessionId, slot.Document.ComputeSemanticHash(), Transaction: tx);
        }
    }

    // Direct edit transaction (executes Propose + Review atomically inside _syncRoot).
    public VfxOperationResult CommitDirectEdit(
        string? documentId,
        int expectedRevision,
        string requestId,
        IReadOnlyList<VfxEditOp> ops,
        VfxActorKind actor = VfxActorKind.Human,
        VfxScope? scope = null,
        string? summary = null)
    {
        lock (_syncRoot)
        {
            if (actor == VfxActorKind.Agent && !Policy.AllowAiDraftWrites)
            {
                DocumentSlot? s = GetSlotLocked(documentId);
                return new(false, "WriteNotAuthorized", "Agent direct commit blocked by policy; use Propose + human Review.", s?.Revision ?? 0, s?.SessionId);
            }
            VfxOperationResult staged = Propose(documentId, expectedRevision, requestId, ops, actor, scope, summary);
            if (!staged.Ok || staged.Proposal is null) return staged;
            if (staged.WasIdempotentReplay) return staged;
            return Review(documentId, staged.Proposal.ProposalId, accept: true, reviewer: actor);
        }
    }

    // Spec 0295 R5 / Spec 0298 R3 / Spec 0324 R2: atomic undoable curve commit recording full 16-sample before/after arrays & optional lossless SizeKeys.
    public VfxOperationResult CommitSizeCurveEdit(
        string? documentId,
        int expectedRevision,
        string requestId,
        string emitterId,
        float[] newSizeLut16,
        VfxActorKind actor = VfxActorKind.Human,
        string? summary = null,
        IReadOnlyList<VfxCurveKey>? sizeKeys = null)
    {
        lock (_syncRoot)
        {
            DocumentSlot? slot = GetSlotLocked(documentId);
            if (slot is null) return new(false, "DocumentNotFound", $"Unknown document '{documentId}'.", 0);
            if (string.IsNullOrWhiteSpace(requestId) || !RequestIdPattern.IsMatch(requestId))
                return new(false, "InvalidRequestId", "requestId must be 1..64 ASCII letters, digits, '.', '_', or '-'.", slot.Revision, slot.SessionId);
            if (slot.Document.IsReadOnly)
                return new(false, "UnknownSchemaReadOnly", slot.Document.ReadOnlyReason ?? "Document is read-only.", slot.Revision, slot.SessionId);
            if (actor == VfxActorKind.Agent && !Policy.AllowAiDraftWrites)
                return new(false, "WriteNotAuthorized", "AI curve writes require explicit authorization.", slot.Revision, slot.SessionId);
            if (actor == VfxActorKind.Agent && slot.Document.IsSharedTemplate && !Policy.AllowSharedTemplateWrites)
                return new(false, "SharedAssetProtected", "Shared template is protected against AI modification.", slot.Revision, slot.SessionId);
            if (expectedRevision != slot.Revision)
                return new(false, "StaleRevision", $"Expected revision {expectedRevision}, but current draft is revision {slot.Revision}.", slot.Revision, slot.SessionId);

            List<VfxCurveKey>? normalizedKeys = null;
            if (sizeKeys is not null)
            {
                if (sizeKeys.Count < 2 || sizeKeys.Count > 8)
                    return new(false, "InvalidCurve", "SizeKeys must contain between 2 and 8 keyframes.", slot.Revision, slot.SessionId);
                normalizedKeys = new List<VfxCurveKey>(sizeKeys.Count);
                foreach (VfxCurveKey k in sizeKeys)
                {
                    if (!float.IsFinite(k.Time) || !float.IsFinite(k.Value) ||
                        k.Time < 0.0f || k.Time > 1.0f ||
                        k.Value < 0.0f || k.Value > 16.0f)
                    {
                        return new(false, "InvalidCurve", "SizeKeys values must be finite with Time in [0, 1] and Value in [0, 16].", slot.Revision, slot.SessionId);
                    }
                    normalizedKeys.Add(k with { });
                }
                normalizedKeys.Sort(static (a, b) => a.Time.CompareTo(b.Time));
            }

            if (newSizeLut16 is null || newSizeLut16.Length != VfxEmitterModel.CurveSampleCount ||
                newSizeLut16.Any(static v => !float.IsFinite(v) || v < 0.0f || v > 16.0f))
            {
                return new(false, "InvalidCurve", "SizeOverLifeLut must contain 16 finite samples in [0, 16].", slot.Revision, slot.SessionId);
            }

            VfxEffectDocument candidate = slot.Document.Clone();
            VfxEmitterModel? emitter = candidate.FindEmitter(emitterId);
            if (emitter is null)
                return new(false, "EmitterNotFound", $"Emitter '{emitterId}' not found.", slot.Revision, slot.SessionId);
            if (actor == VfxActorKind.Agent && emitter.AiLocked)
                return new(false, "ScopeDenied", $"Emitter '{emitter.Id}' is locked against AI edits.", slot.Revision, slot.SessionId);

            float[] oldLut = (float[])emitter.SizeOverLifeLut.Clone();
            float[] newLut = (float[])newSizeLut16.Clone();
            IReadOnlyList<VfxCurveKey>? oldKeys = emitter.SizeKeys?.Select(static k => k with { }).ToList();
            IReadOnlyList<VfxCurveKey>? newKeys = normalizedKeys?.Select(static k => k with { }).ToList();
            double oldMid = oldLut[VfxEmitterModel.CurveSampleCount / 2];
            emitter.SizeOverLifeLut = (float[])newLut.Clone();
            emitter.SizeKeys = normalizedKeys;
            double newMid = newLut[VfxEmitterModel.CurveSampleCount / 2];

            IReadOnlyList<VfxDiagnostic> diags = VfxBinaryCompiler.Validate(candidate, Policy.MobileSmokeTickBudget);
            if (diags.Any(static d => d.Severity == VfxDiagnosticSeverity.Error))
                return new(false, "ValidationFailed", "Candidate failed validation after size curve update.", slot.Revision, slot.SessionId, Diagnostics: diags);

            slot.UndoSnapshots.Push(CaptureUndoFrame(slot));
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
                [new VfxFieldChange(
                    emitter.Id, "sizeOverLifeLut", oldMid, newMid,
                    OldArray: oldLut, NewArray: newLut,
                    OldSizeKeys: oldKeys, NewSizeKeys: newKeys)],
                Undone: false);
            slot.History.Add(tx);

            return new(true, null, $"Updated {emitter.Id} size curve (rev {slot.Revision}).",
                slot.Revision, slot.SessionId, slot.Document.ComputeSemanticHash(), Transaction: tx, Diagnostics: diags);
        }
    }

    // Spec 0295 R5 / Spec 0298 R3 & R7: atomic undoable color gradient commit with full 64-float LUT & optional lossless source stops.
    public VfxOperationResult CommitColorGradientEdit(
        string? documentId,
        int expectedRevision,
        string requestId,
        string emitterId,
        float[] newColorLut64,
        VfxActorKind actor = VfxActorKind.Human,
        string? summary = null,
        IReadOnlyList<VfxGradientStop>? colorStops = null)
    {
        lock (_syncRoot)
        {
            DocumentSlot? slot = GetSlotLocked(documentId);
            if (slot is null) return new(false, "DocumentNotFound", $"Unknown document '{documentId}'.", 0);
            if (string.IsNullOrWhiteSpace(requestId) || !RequestIdPattern.IsMatch(requestId))
                return new(false, "InvalidRequestId", "requestId must be 1..64 ASCII letters, digits, '.', '_', or '-'.", slot.Revision, slot.SessionId);
            if (slot.Document.IsReadOnly)
                return new(false, "UnknownSchemaReadOnly", slot.Document.ReadOnlyReason ?? "Document is read-only.", slot.Revision, slot.SessionId);
            if (actor == VfxActorKind.Agent && !Policy.AllowAiDraftWrites)
                return new(false, "WriteNotAuthorized", "AI gradient writes require explicit authorization.", slot.Revision, slot.SessionId);
            if (actor == VfxActorKind.Agent && slot.Document.IsSharedTemplate && !Policy.AllowSharedTemplateWrites)
                return new(false, "SharedAssetProtected", "Shared template is protected against AI modification.", slot.Revision, slot.SessionId);
            if (expectedRevision != slot.Revision)
                return new(false, "StaleRevision", $"Expected revision {expectedRevision}, but current draft is revision {slot.Revision}.", slot.Revision, slot.SessionId);

            List<VfxGradientStop>? normalizedStops = null;
            if (colorStops is not null)
            {
                if (colorStops.Count < 2 || colorStops.Count > 8)
                    return new(false, "InvalidCurve", "ColorStops must contain between 2 and 8 stops.", slot.Revision, slot.SessionId);
                normalizedStops = new List<VfxGradientStop>(colorStops.Count);
                foreach (VfxGradientStop s in colorStops)
                {
                    if (!float.IsFinite(s.Position) || !float.IsFinite(s.R) || !float.IsFinite(s.G) ||
                        !float.IsFinite(s.B) || !float.IsFinite(s.A) ||
                        s.Position < 0.0f || s.Position > 1.0f ||
                        s.R < 0.0f || s.G < 0.0f || s.B < 0.0f || s.A < 0.0f || s.A > 1.0f)
                    {
                        return new(false, "InvalidCurve", "ColorStops values must be finite, position/alpha in [0, 1], RGB >= 0.", slot.Revision, slot.SessionId);
                    }
                    normalizedStops.Add(s with { });
                }
                normalizedStops.Sort(static (a, b) => a.Position.CompareTo(b.Position));
            }

            if (newColorLut64 is null || newColorLut64.Length != VfxEmitterModel.CurveSampleCount * 4)
                return new(false, "InvalidCurve", "ColorOverLifeLut must contain 64 floats (16 RGBA stops).", slot.Revision, slot.SessionId);
            for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
            {
                for (int c = 0; c < 4; ++c)
                {
                    float v = newColorLut64[i * 4 + c];
                    if (!float.IsFinite(v) || v < 0.0f || (c == 3 && v > 1.0f))
                        return new(false, "InvalidCurve", "ColorOverLifeLut values must be finite, >= 0, and alpha <= 1.", slot.Revision, slot.SessionId);
                }
            }

            VfxEffectDocument candidate = slot.Document.Clone();
            VfxEmitterModel? emitter = candidate.FindEmitter(emitterId);
            if (emitter is null)
                return new(false, "EmitterNotFound", $"Emitter '{emitterId}' not found.", slot.Revision, slot.SessionId);
            if (actor == VfxActorKind.Agent && emitter.AiLocked)
                return new(false, "ScopeDenied", $"Emitter '{emitter.Id}' is locked against AI edits.", slot.Revision, slot.SessionId);

            float[] oldLut = (float[])emitter.ColorOverLifeLut.Clone();
            float[] newLut = (float[])newColorLut64.Clone();
            IReadOnlyList<VfxGradientStop>? oldStops = emitter.ColorStops?.Select(static s => s with { }).ToList();
            IReadOnlyList<VfxGradientStop>? newStops = normalizedStops?.Select(static s => s with { }).ToList();

            double oldMidAlpha = oldLut[(VfxEmitterModel.CurveSampleCount / 2) * 4 + 3];
            emitter.ColorOverLifeLut = (float[])newLut.Clone();
            emitter.ColorStops = normalizedStops;
            double newMidAlpha = newLut[(VfxEmitterModel.CurveSampleCount / 2) * 4 + 3];

            IReadOnlyList<VfxDiagnostic> diags = VfxBinaryCompiler.Validate(candidate, Policy.MobileSmokeTickBudget);
            if (diags.Any(static d => d.Severity == VfxDiagnosticSeverity.Error))
                return new(false, "ValidationFailed", "Candidate failed validation after color gradient update.", slot.Revision, slot.SessionId, Diagnostics: diags);

            slot.UndoSnapshots.Push(CaptureUndoFrame(slot));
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
                [new VfxFieldChange(
                    emitter.Id, "colorOverLifeLut", oldMidAlpha, newMidAlpha,
                    OldArray: oldLut, NewArray: newLut,
                    OldColorStops: oldStops, NewColorStops: newStops)],
                Undone: false);
            slot.History.Add(tx);

            return new(true, null, $"Updated {emitter.Id} color gradient (rev {slot.Revision}).",
                slot.Revision, slot.SessionId, slot.Document.ComputeSemanticHash(), Transaction: tx, Diagnostics: diags);
        }
    }

    // Spec 0296 R4 / Spec 0298 R3: atomic undoable Catalog StaticMesh GUID assignment storing exact before/after GUID strings.
    public VfxOperationResult CommitCustomMeshGuidEdit(
        string? documentId,
        int expectedRevision,
        string requestId,
        string emitterId,
        string? customMeshAssetGuid,
        VfxActorKind actor = VfxActorKind.Human,
        string? summary = null)
    {
        lock (_syncRoot)
        {
            DocumentSlot? slot = GetSlotLocked(documentId);
            if (slot is null) return new(false, "DocumentNotFound", $"Unknown document '{documentId}'.", 0);
            if (string.IsNullOrWhiteSpace(requestId) || !RequestIdPattern.IsMatch(requestId))
                return new(false, "InvalidRequestId", "requestId must be 1..64 ASCII letters, digits, '.', '_', or '-'.", slot.Revision, slot.SessionId);
            if (slot.Document.IsReadOnly)
                return new(false, "UnknownSchemaReadOnly", slot.Document.ReadOnlyReason ?? "Document is read-only.", slot.Revision, slot.SessionId);
            if (actor == VfxActorKind.Agent && !Policy.AllowAiDraftWrites)
                return new(false, "WriteNotAuthorized", "AI mesh GUID writes require explicit authorization.", slot.Revision, slot.SessionId);
            if (actor == VfxActorKind.Agent && slot.Document.IsSharedTemplate && !Policy.AllowSharedTemplateWrites)
                return new(false, "SharedAssetProtected", "Shared template is protected against AI modification.", slot.Revision, slot.SessionId);
            if (expectedRevision != slot.Revision)
                return new(false, "StaleRevision", $"Expected revision {expectedRevision}, but current draft is revision {slot.Revision}.", slot.Revision, slot.SessionId);

            string? normalized = string.IsNullOrWhiteSpace(customMeshAssetGuid) ? null : customMeshAssetGuid.Trim().ToLowerInvariant();
            if (normalized is not null && !VfxBinaryCompiler.TryParseCanonicalGuidBytes(normalized, out _))
                return new(false, "InvalidGuid", $"CustomMeshAssetGuid '{customMeshAssetGuid}' is not a canonical UUID.", slot.Revision, slot.SessionId);

            VfxEffectDocument candidate = slot.Document.Clone();
            VfxEmitterModel? emitter = candidate.FindEmitter(emitterId);
            if (emitter is null)
                return new(false, "EmitterNotFound", $"Emitter '{emitterId}' not found.", slot.Revision, slot.SessionId);
            if (actor == VfxActorKind.Agent && emitter.AiLocked)
                return new(false, "ScopeDenied", $"Emitter '{emitter.Id}' is locked against AI edits.", slot.Revision, slot.SessionId);

            string? oldGuid = string.IsNullOrWhiteSpace(emitter.CustomMeshAssetGuid) ? null : emitter.CustomMeshAssetGuid;
            double hadBefore = oldGuid is null ? 0.0 : 1.0;
            emitter.CustomMeshAssetGuid = normalized;
            double hasAfter = normalized is null ? 0.0 : 1.0;

            IReadOnlyList<VfxDiagnostic> diags = VfxBinaryCompiler.Validate(candidate, Policy.MobileSmokeTickBudget);
            if (diags.Any(static d => d.Severity == VfxDiagnosticSeverity.Error))
                return new(false, "ValidationFailed", "Candidate failed validation after custom mesh GUID update.", slot.Revision, slot.SessionId, Diagnostics: diags);

            slot.UndoSnapshots.Push(CaptureUndoFrame(slot));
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
                [new VfxFieldChange(emitter.Id, "customMeshAssetGuid", hadBefore, hasAfter, OldText: oldGuid, NewText: normalized)],
                Undone: false);
            slot.History.Add(tx);

            return new(true, null, $"Updated {emitter.Id} custom StaticMesh GUID -> {normalized ?? "(procedural)"} (rev {slot.Revision}).",
                slot.Revision, slot.SessionId, slot.Document.ComputeSemanticHash(), Transaction: tx, Diagnostics: diags);
        }
    }

    // Spec 0316 R1: atomic undoable project texture binding (path or catalog GUID) + optional auto-switch to ProceduralShape.Texture.
    public VfxOperationResult CommitTextureBindingEdit(
        string? documentId,
        int expectedRevision,
        string requestId,
        string emitterId,
        string? textureAssetPath,
        string? textureAssetGuid,
        bool autoSetTextureMode = true,
        VfxActorKind actor = VfxActorKind.Human,
        string? summary = null)
    {
        lock (_syncRoot)
        {
            DocumentSlot? slot = GetSlotLocked(documentId);
            if (slot is null) return new(false, "DocumentNotFound", $"Unknown document '{documentId}'.", 0);
            if (string.IsNullOrWhiteSpace(requestId) || !RequestIdPattern.IsMatch(requestId))
                return new(false, "InvalidRequestId", "requestId must be 1..64 ASCII letters, digits, '.', '_', or '-'.", slot.Revision, slot.SessionId);
            if (slot.Document.IsReadOnly)
                return new(false, "UnknownSchemaReadOnly", slot.Document.ReadOnlyReason ?? "Document is read-only.", slot.Revision, slot.SessionId);
            if (actor == VfxActorKind.Agent && !Policy.AllowAiDraftWrites)
                return new(false, "WriteNotAuthorized", "AI texture binding writes require explicit authorization.", slot.Revision, slot.SessionId);
            if (actor == VfxActorKind.Agent && slot.Document.IsSharedTemplate && !Policy.AllowSharedTemplateWrites)
                return new(false, "SharedAssetProtected", "Shared template is protected against AI modification.", slot.Revision, slot.SessionId);
            if (expectedRevision != slot.Revision)
                return new(false, "StaleRevision", $"Expected revision {expectedRevision}, but current draft is revision {slot.Revision}.", slot.Revision, slot.SessionId);

            string? normPath = string.IsNullOrWhiteSpace(textureAssetPath) ? null : textureAssetPath.Trim().Replace('\\', '/');
            string? normGuid = string.IsNullOrWhiteSpace(textureAssetGuid) ? null : textureAssetGuid.Trim().ToLowerInvariant();
            if (normPath is not null && normGuid is not null)
                return new(false, "AmbiguousTextureBinding", "Specify either textureAssetPath or textureAssetGuid, not both.", slot.Revision, slot.SessionId);
            if (normPath is not null && (!VfxPackageBuilder.IsSafeRelativePath(normPath) || !VfxTextureCodec.IsSupportedTextureFileName(normPath)))
                return new(false, "InvalidTextureAssetPath", $"TextureAssetPath '{textureAssetPath}' must be a safe relative '.png' or '.atex' path.", slot.Revision, slot.SessionId);
            if (normGuid is not null && (!VfxBinaryCompiler.TryParseCanonicalGuidBytes(normGuid, out byte[] gb) || !gb.Any(static b => b != 0)))
                return new(false, "InvalidTextureAssetGuid", $"TextureAssetGuid '{textureAssetGuid}' is not a non-zero canonical UUID.", slot.Revision, slot.SessionId);

            VfxEffectDocument candidate = slot.Document.Clone();
            VfxEmitterModel? emitter = candidate.FindEmitter(emitterId);
            if (emitter is null)
                return new(false, "EmitterNotFound", $"Emitter '{emitterId}' not found.", slot.Revision, slot.SessionId);
            if (actor == VfxActorKind.Agent && emitter.AiLocked)
                return new(false, "ScopeDenied", $"Emitter '{emitter.Id}' is locked against AI edits.", slot.Revision, slot.SessionId);

            string? oldPath = string.IsNullOrWhiteSpace(emitter.TextureAssetPath) ? null : emitter.TextureAssetPath;
            string? oldGuid = string.IsNullOrWhiteSpace(emitter.TextureAssetGuid) ? null : emitter.TextureAssetGuid;
            VfxProceduralKind oldShape = emitter.ProceduralShape;

            emitter.TextureAssetPath = normPath;
            emitter.TextureAssetGuid = normGuid;
            var changes = new List<VfxFieldChange>(3);
            if (!string.Equals(oldPath, normPath, StringComparison.Ordinal))
            {
                changes.Add(new VfxFieldChange(emitter.Id, "textureAssetPath",
                    oldPath is null ? 0.0 : 1.0, normPath is null ? 0.0 : 1.0,
                    OldText: oldPath, NewText: normPath));
            }
            if (!string.Equals(oldGuid, normGuid, StringComparison.Ordinal))
            {
                changes.Add(new VfxFieldChange(emitter.Id, "textureAssetGuid",
                    oldGuid is null ? 0.0 : 1.0, normGuid is null ? 0.0 : 1.0,
                    OldText: oldGuid, NewText: normGuid));
            }
            if (autoSetTextureMode && (normPath is not null || normGuid is not null) && emitter.ProceduralShape != VfxProceduralKind.Texture)
            {
                emitter.ProceduralShape = VfxProceduralKind.Texture;
                changes.Add(new VfxFieldChange(emitter.Id, "proceduralShape", (double)oldShape, (double)emitter.ProceduralShape));
            }
            if (changes.Count == 0)
            {
                return new(true, null, $"Texture binding on {emitter.Id} unchanged.", slot.Revision, slot.SessionId, slot.Document.ComputeSemanticHash());
            }

            IReadOnlyList<VfxDiagnostic> diags = VfxBinaryCompiler.Validate(candidate, Policy.MobileSmokeTickBudget);
            if (diags.Any(static d => d.Severity == VfxDiagnosticSeverity.Error))
                return new(false, "ValidationFailed", "Candidate failed validation after texture binding update.", slot.Revision, slot.SessionId, Diagnostics: diags);

            slot.UndoSnapshots.Push(CaptureUndoFrame(slot));
            slot.RedoSnapshots.Clear();
            slot.Document = candidate;
            slot.Revision++;
            slot.StagedProposal = null;

            string displayTarget = normPath ?? normGuid ?? "(none)";
            var tx = new VfxHistoryTransaction(
                $"tx-{++_txSeq:000}",
                slot.Revision,
                actor,
                requestId,
                summary ?? $"Set {emitter.Id} texture -> {displayTarget}",
                changes,
                Undone: false);
            slot.History.Add(tx);

            return new(true, null, $"Updated {emitter.Id} texture binding -> {displayTarget} (rev {slot.Revision}).",
                slot.Revision, slot.SessionId, slot.Document.ComputeSemanticHash(), Transaction: tx, Diagnostics: diags);
        }
    }

    // Spec 0307 R2 / ADR 0341 D1: Transactional emitter add (validated on copy, linear Undo/Redo).
    public VfxOperationResult CommitAddEmitter(
        string? documentId,
        int expectedRevision,
        string requestId,
        VfxEmitterModel newEmitter,
        VfxActorKind actor = VfxActorKind.Human,
        string? summary = null)
    {
        lock (_syncRoot)
        {
            DocumentSlot? slot = GetSlotLocked(documentId);
            if (slot is null) return new(false, "DocumentNotFound", $"Unknown document '{documentId}'.", 0);
            if (string.IsNullOrWhiteSpace(requestId) || !RequestIdPattern.IsMatch(requestId))
                return new(false, "InvalidRequestId", "requestId must be 1..64 ASCII letters, digits, '.', '_', or '-'.", slot.Revision, slot.SessionId);
            if (slot.Document.IsReadOnly)
                return new(false, "UnknownSchemaReadOnly", slot.Document.ReadOnlyReason ?? "Document is read-only.", slot.Revision, slot.SessionId);
            if (actor == VfxActorKind.Agent && !Policy.AllowAiDraftWrites)
                return new(false, "WriteNotAuthorized", "AI structural writes require explicit authorization.", slot.Revision, slot.SessionId);
            if (actor == VfxActorKind.Agent && slot.Document.IsSharedTemplate && !Policy.AllowSharedTemplateWrites)
                return new(false, "SharedAssetProtected", "Shared template is protected against AI modification.", slot.Revision, slot.SessionId);
            if (expectedRevision != slot.Revision)
                return new(false, "StaleRevision", $"Expected revision {expectedRevision}, but current draft is revision {slot.Revision}.", slot.Revision, slot.SessionId);
            if (newEmitter is null || string.IsNullOrWhiteSpace(newEmitter.Id))
                return new(false, "InvalidEmitterId", "New emitter must have a non-empty Id.", slot.Revision, slot.SessionId);

            VfxEffectDocument candidate = slot.Document.Clone();
            if (candidate.FindEmitter(newEmitter.Id) is not null)
                return new(false, "DuplicateEmitterId", $"Emitter '{newEmitter.Id}' already exists.", slot.Revision, slot.SessionId);

            VfxEmitterModel copy = newEmitter.Clone();
            candidate.Emitters.Add(copy);

            IReadOnlyList<VfxDiagnostic> diags = VfxBinaryCompiler.Validate(candidate, Policy.MobileSmokeTickBudget);
            if (diags.Any(static d => d.Severity == VfxDiagnosticSeverity.Error))
                return new(false, "ValidationFailed", $"Candidate failed validation after adding emitter '{copy.Id}'.", slot.Revision, slot.SessionId, Diagnostics: diags);

            slot.UndoSnapshots.Push(CaptureUndoFrame(slot));
            slot.RedoSnapshots.Clear();
            slot.Document = candidate;
            slot.Revision++;
            slot.StagedProposal = null;

            var tx = new VfxHistoryTransaction(
                $"tx-{++_txSeq:000}",
                slot.Revision,
                actor,
                requestId,
                summary ?? $"Add emitter '{copy.Id}' ({copy.RenderMode})",
                [new VfxFieldChange(copy.Id, "emitter.add", 0.0, 1.0, NewText: copy.Id)],
                Undone: false);
            slot.History.Add(tx);

            return new(true, null, $"Added emitter '{copy.Id}' (rev {slot.Revision}).",
                slot.Revision, slot.SessionId, slot.Document.ComputeSemanticHash(), Transaction: tx, Diagnostics: diags);
        }
    }

    // Spec 0307 R2 / ADR 0341 D1: Transactional emitter duplicate with unique ID allocation & unlocked copy.
    public VfxOperationResult CommitDuplicateEmitter(
        string? documentId,
        int expectedRevision,
        string requestId,
        string sourceEmitterId,
        string? newEmitterId = null,
        VfxActorKind actor = VfxActorKind.Human,
        string? summary = null)
    {
        lock (_syncRoot)
        {
            DocumentSlot? slot = GetSlotLocked(documentId);
            if (slot is null) return new(false, "DocumentNotFound", $"Unknown document '{documentId}'.", 0);
            VfxEmitterModel? src = slot.Document.FindEmitter(sourceEmitterId);
            if (src is null)
                return new(false, "EmitterNotFound", $"Emitter '{sourceEmitterId}' not found.", slot.Revision, slot.SessionId);

            string targetId = string.IsNullOrWhiteSpace(newEmitterId)
                ? AllocateUniqueEmitterId(slot.Document, src.Id)
                : newEmitterId.Trim();
            VfxEmitterModel clone = src.Clone();
            clone.Id = targetId;
            clone.DisplayName = targetId;
            clone.AiLocked = false;
            return CommitAddEmitter(
                slot.SessionId,
                expectedRevision,
                requestId,
                clone,
                actor,
                summary ?? $"Duplicate emitter '{src.Id}' -> '{targetId}'");
        }
    }

    // Spec 0307 R2 / ADR 0341 D1: Transactional emitter removal with LastEmitterProtected & SubEmitterDependency guards.
    public VfxOperationResult CommitRemoveEmitter(
        string? documentId,
        int expectedRevision,
        string requestId,
        string emitterId,
        VfxActorKind actor = VfxActorKind.Human,
        string? summary = null)
    {
        lock (_syncRoot)
        {
            DocumentSlot? slot = GetSlotLocked(documentId);
            if (slot is null) return new(false, "DocumentNotFound", $"Unknown document '{documentId}'.", 0);
            if (string.IsNullOrWhiteSpace(requestId) || !RequestIdPattern.IsMatch(requestId))
                return new(false, "InvalidRequestId", "requestId must be 1..64 ASCII letters, digits, '.', '_', or '-'.", slot.Revision, slot.SessionId);
            if (slot.Document.IsReadOnly)
                return new(false, "UnknownSchemaReadOnly", slot.Document.ReadOnlyReason ?? "Document is read-only.", slot.Revision, slot.SessionId);
            if (actor == VfxActorKind.Agent && !Policy.AllowAiDraftWrites)
                return new(false, "WriteNotAuthorized", "AI structural writes require explicit authorization.", slot.Revision, slot.SessionId);
            if (actor == VfxActorKind.Agent && slot.Document.IsSharedTemplate && !Policy.AllowSharedTemplateWrites)
                return new(false, "SharedAssetProtected", "Shared template is protected against AI modification.", slot.Revision, slot.SessionId);
            if (expectedRevision != slot.Revision)
                return new(false, "StaleRevision", $"Expected revision {expectedRevision}, but current draft is revision {slot.Revision}.", slot.Revision, slot.SessionId);

            int removeIdx = slot.Document.Emitters.FindIndex(e => string.Equals(e.Id, emitterId, StringComparison.Ordinal));
            if (removeIdx < 0)
                return new(false, "EmitterNotFound", $"Emitter '{emitterId}' not found.", slot.Revision, slot.SessionId);
            if (slot.Document.Emitters.Count <= 1)
                return new(false, "LastEmitterProtected", "A VFX document must retain at least one emitter.", slot.Revision, slot.SessionId);

            VfxEmitterModel target = slot.Document.Emitters[removeIdx];
            if (actor == VfxActorKind.Agent && target.AiLocked)
                return new(false, "ScopeDenied", $"Emitter '{target.Id}' is locked against AI edits.", slot.Revision, slot.SessionId);

            // Prevent dangling sub-emitter DAG edges.
            foreach (VfxEmitterModel other in slot.Document.Emitters)
            {
                if (string.Equals(other.Id, target.Id, StringComparison.Ordinal)) continue;
                foreach (VfxSubEmitterRuleModel rule in other.SubEmitters)
                {
                    bool matchesId = !string.IsNullOrWhiteSpace(rule.TargetEmitterId) &&
                                     string.Equals(rule.TargetEmitterId, target.Id, StringComparison.Ordinal);
                    bool matchesIdx = rule.TargetEmitterIndex.HasValue && rule.TargetEmitterIndex.Value == removeIdx;
                    if (matchesId || matchesIdx)
                    {
                        return new(false, "SubEmitterDependency",
                            $"Cannot remove emitter '{target.Id}' while '{other.Id}' triggers it via {rule.Trigger}.",
                            slot.Revision, slot.SessionId);
                    }
                }
            }

            VfxEffectDocument candidate = slot.Document.Clone();
            candidate.Emitters.RemoveAt(removeIdx);
            foreach (VfxEmitterModel other in candidate.Emitters)
            {
                foreach (VfxSubEmitterRuleModel rule in other.SubEmitters)
                {
                    if (rule.TargetEmitterIndex.HasValue && rule.TargetEmitterIndex.Value > removeIdx)
                    {
                        rule.TargetEmitterIndex = rule.TargetEmitterIndex.Value - 1;
                    }
                }
            }

            IReadOnlyList<VfxDiagnostic> diags = VfxBinaryCompiler.Validate(candidate, Policy.MobileSmokeTickBudget);
            if (diags.Any(static d => d.Severity == VfxDiagnosticSeverity.Error))
                return new(false, "ValidationFailed", $"Candidate failed validation after removing emitter '{target.Id}'.", slot.Revision, slot.SessionId, Diagnostics: diags);

            slot.UndoSnapshots.Push(CaptureUndoFrame(slot));
            slot.RedoSnapshots.Clear();
            slot.Document = candidate;
            slot.Revision++;
            slot.StagedProposal = null;

            var tx = new VfxHistoryTransaction(
                $"tx-{++_txSeq:000}",
                slot.Revision,
                actor,
                requestId,
                summary ?? $"Remove emitter '{target.Id}'",
                [new VfxFieldChange(target.Id, "emitter.remove", 1.0, 0.0, OldText: target.Id)],
                Undone: false);
            slot.History.Add(tx);

            return new(true, null, $"Removed emitter '{target.Id}' (rev {slot.Revision}).",
                slot.Revision, slot.SessionId, slot.Document.ComputeSemanticHash(), Transaction: tx, Diagnostics: diags);
        }
    }

    private static string AllocateUniqueEmitterId(VfxEffectDocument doc, string baseId)
    {
        string prefix = string.IsNullOrWhiteSpace(baseId) ? "emitter" : baseId.Trim();
        for (int n = 2; n < 1000; ++n)
        {
            string candidate = $"{prefix}_{n}";
            if (doc.FindEmitter(candidate) is null) return candidate;
        }
        return $"{prefix}_{Guid.NewGuid():N}"[..Math.Min(32, prefix.Length + 9)];
    }

    // Spec 0298 R5 / ADR 0333 D4: Session-level emitter lock policy (human-only, preserved across Undo/Redo).
    public VfxOperationResult SetEmitterAiLock(string? documentId, string emitterId, bool locked, VfxActorKind actor = VfxActorKind.Human)
    {
        lock (_syncRoot)
        {
            DocumentSlot? slot = GetSlotLocked(documentId);
            if (slot is null) return new(false, "DocumentNotFound", "Document not found.", 0);
            if (actor == VfxActorKind.Agent)
                return new(false, "WriteNotAuthorized", "AI actors cannot modify emitter AI lock state.", slot.Revision, slot.SessionId);
            VfxEmitterModel? em = slot.Document.FindEmitter(emitterId);
            if (em is null) return new(false, "EmitterNotFound", $"Emitter '{emitterId}' not found.", slot.Revision, slot.SessionId);
            em.AiLocked = locked;
            if (!locked && em.AiEditableFields.Count == 0)
            {
                em.AiEditableFields = ["count", "lifeTicks"];
            }
            slot.StagedProposal = null;
            return new(true, null, $"Set emitter '{emitterId}' AI lock = {locked}.", slot.Revision, slot.SessionId, slot.Document.ComputeSemanticHash());
        }
    }

    public VfxOperationResult UndoLast(string? documentId = null, VfxActorKind actor = VfxActorKind.Human)
    {
        lock (_syncRoot)
        {
            DocumentSlot? slot = GetSlotLocked(documentId);
            if (slot is null) return new(false, "DocumentNotFound", "Document not found.", 0);
            if (slot.Document.IsReadOnly)
                return new(false, "UnknownSchemaReadOnly", slot.Document.ReadOnlyReason ?? "Document is read-only.", slot.Revision, slot.SessionId);
            if (actor == VfxActorKind.Agent && !Policy.AllowAiDraftWrites)
                return new(false, "WriteNotAuthorized", "AI undo requires explicit draft write authorization.", slot.Revision, slot.SessionId);
            if (slot.UndoSnapshots.Count == 0)
                return new(false, "NothingToUndo", "Undo history is empty.", slot.Revision, slot.SessionId);

            slot.RedoSnapshots.Push(CaptureUndoFrame(slot));
            RestoreUndoFrame(slot, slot.UndoSnapshots.Pop());
            slot.Revision++;
            slot.StagedProposal = null;
            return new(true, null, $"Undid last transaction -> rev {slot.Revision}.", slot.Revision, slot.SessionId, slot.Document.ComputeSemanticHash());
        }
    }

    public VfxOperationResult Redo(string? documentId = null, VfxActorKind actor = VfxActorKind.Human)
    {
        lock (_syncRoot)
        {
            DocumentSlot? slot = GetSlotLocked(documentId);
            if (slot is null) return new(false, "DocumentNotFound", "Document not found.", 0);
            if (slot.Document.IsReadOnly)
                return new(false, "UnknownSchemaReadOnly", slot.Document.ReadOnlyReason ?? "Document is read-only.", slot.Revision, slot.SessionId);
            if (actor == VfxActorKind.Agent && !Policy.AllowAiDraftWrites)
                return new(false, "WriteNotAuthorized", "AI redo requires explicit draft write authorization.", slot.Revision, slot.SessionId);
            if (slot.RedoSnapshots.Count == 0)
                return new(false, "NothingToRedo", "Redo stack is empty.", slot.Revision, slot.SessionId);

            slot.UndoSnapshots.Push(CaptureUndoFrame(slot));
            RestoreUndoFrame(slot, slot.RedoSnapshots.Pop());
            slot.Revision++;
            slot.StagedProposal = null;
            return new(true, null, $"Redid transaction -> rev {slot.Revision}.", slot.Revision, slot.SessionId, slot.Document.ComputeSemanticHash());
        }
    }

    // Spec 0298 R3 & R4: Transactional forward-revision selective undo over real atomic & typed field changes.
    public VfxOperationResult SelectiveUndo(
        string? documentId,
        string transactionId,
        VfxSelectiveUndoPolicy overlapPolicy = VfxSelectiveUndoPolicy.AbortOnOverlap,
        VfxActorKind actor = VfxActorKind.Human)
    {
        lock (_syncRoot)
        {
            DocumentSlot? slot = GetSlotLocked(documentId);
            if (slot is null) return new(false, "DocumentNotFound", "Document not found.", 0);
            if (slot.Document.IsReadOnly)
                return new(false, "UnknownSchemaReadOnly", slot.Document.ReadOnlyReason ?? "Document is read-only.", slot.Revision, slot.SessionId);
            if (actor == VfxActorKind.Agent && !Policy.AllowAiDraftWrites)
                return new(false, "WriteNotAuthorized", "AI selective undo requires explicit draft write authorization.", slot.Revision, slot.SessionId);
            if (actor == VfxActorKind.Agent && slot.Document.IsSharedTemplate && !Policy.AllowSharedTemplateWrites)
                return new(false, "SharedAssetProtected", "Shared template is protected against AI modification.", slot.Revision, slot.SessionId);

            int idx = slot.History.FindIndex(t => string.Equals(t.TransactionId, transactionId, StringComparison.Ordinal));
            if (idx < 0)
                return new(false, "TransactionNotFound", $"Transaction '{transactionId}' not found.", slot.Revision, slot.SessionId);
            VfxHistoryTransaction target = slot.History[idx];
            if (target.Undone)
                return new(false, "AlreadyUndone", $"Transaction '{transactionId}' was already undone.", slot.Revision, slot.SessionId);
            if (target.Changes.Any(static c => c.Field is "emitter.add" or "emitter.remove"))
                return new(false, "StructuralSelectiveUndoUnsupported",
                    $"Transaction '{transactionId}' is a structural emitter change; use linear Undo instead of SelectiveUndo.",
                    slot.Revision, slot.SessionId);

            var rawOverlaps = new List<(VfxFieldChange Change, VfxOverlapConflict Conflict)>();
            var revertChanges = new List<VfxFieldChange>();

            foreach (VfxFieldChange ch in target.Changes)
            {
                VfxEmitterModel? em = slot.Document.FindEmitter(ch.EmitterId);
                if (em is null)
                    return new(false, "EmitterNotFound", $"Emitter '{ch.EmitterId}' referenced by '{transactionId}' no longer exists.", slot.Revision, slot.SessionId);
                if (actor == VfxActorKind.Agent && em.AiLocked)
                    return new(false, "ScopeDenied", $"Emitter '{em.Id}' is locked against AI edits.", slot.Revision, slot.SessionId);

                if (!TryInspectFieldOverlap(em, ch, out bool modifiedLater, out VfxOverlapConflict conflict, out VfxFieldChange inverse, out string? errCode, out string? errMsg))
                {
                    return new(false, errCode ?? "InvalidFieldChange", errMsg ?? "Unable to compute selective undo inverse.", slot.Revision, slot.SessionId);
                }

                if (modifiedLater)
                {
                    rawOverlaps.Add((ch, conflict));
                    if (overlapPolicy == VfxSelectiveUndoPolicy.ForceRevertAll)
                    {
                        revertChanges.Add(inverse);
                    }
                }
                else
                {
                    revertChanges.Add(inverse);
                }
            }

            List<VfxOverlapConflict> overlaps = CollapseGroupedOverlaps(rawOverlaps);

            if (overlaps.Count > 0 && overlapPolicy == VfxSelectiveUndoPolicy.AbortOnOverlap)
            {
                return new(false, "SelectiveUndoConflict",
                    $"Selective undo of '{transactionId}' overlaps {overlaps.Count} field(s) modified later; choose PreserveHumanOverlap or ForceRevertAll.",
                    slot.Revision, slot.SessionId, slot.Document.ComputeSemanticHash(), Overlaps: overlaps);
            }

            if (revertChanges.Count == 0)
            {
                return new(true, null, $"No non-overlapping fields remained to revert for '{transactionId}'.",
                    slot.Revision, slot.SessionId, slot.Document.ComputeSemanticHash(), Overlaps: overlaps);
            }

            // Compute & validate inverse on an isolated candidate copy before touching live draft or history.
            VfxEffectDocument candidate = slot.Document.Clone();
            foreach (VfxFieldChange rev in revertChanges)
            {
                VfxEmitterModel? em = candidate.FindEmitter(rev.EmitterId);
                if (em is null)
                    return new(false, "EmitterNotFound", $"Emitter '{rev.EmitterId}' not found.", slot.Revision, slot.SessionId);
                if (!TryApplyAtomicRevert(em, rev, out string? errCode, out string? errMsg))
                    return new(false, errCode ?? "SelectiveUndoFailed", errMsg ?? $"Failed to revert '{rev.EmitterId}.{rev.Field}'.", slot.Revision, slot.SessionId);
            }

            IReadOnlyList<VfxDiagnostic> diags = VfxBinaryCompiler.Validate(candidate, Policy.MobileSmokeTickBudget);
            if (diags.Any(static d => d.Severity == VfxDiagnosticSeverity.Error))
            {
                return new(false, "ValidationFailed", "Selective undo candidate failed validation; draft preserved unchanged.",
                    slot.Revision, slot.SessionId, slot.Document.ComputeSemanticHash(), Overlaps: overlaps, Diagnostics: diags);
            }

            slot.UndoSnapshots.Push(CaptureUndoFrame(slot));
            slot.RedoSnapshots.Clear();
            slot.Document = candidate;
            slot.History[idx] = target with { Undone = true };
            slot.Revision++;
            slot.StagedProposal = null;

            var undoTx = new VfxHistoryTransaction(
                $"tx-{++_txSeq:000}",
                slot.Revision,
                actor,
                $"selective-undo-{transactionId}",
                $"Selective undo of {transactionId}",
                revertChanges,
                Undone: false);
            slot.History.Add(undoTx);

            return new(true, null, $"Selectively undid '{transactionId}' ({revertChanges.Count} field(s) reverted) -> rev {slot.Revision}.",
                slot.Revision, slot.SessionId, slot.Document.ComputeSemanticHash(), Transaction: undoTx, Overlaps: overlaps, Diagnostics: diags);
        }
    }

    // Spec 0298 R2 / ADR 0333 D2: Explicit atomic save with exclusive first-save creation, Save-As collision protection & external deletion detection.
    public VfxSaveResult Save(
        string? documentId,
        string? targetPath = null,
        VfxActorKind actor = VfxActorKind.Human,
        bool forceOverwrite = false,
        string? expectedTargetSha256 = null)
    {
        lock (_syncRoot)
        {
            DocumentSlot? slot = GetSlotLocked(documentId);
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

            bool isSameBoundPath = slot.CanonicalPath is not null && PathEquals(slot.CanonicalPath, path);
            bool hasDiskBaseline = isSameBoundPath && !string.IsNullOrEmpty(slot.DiskSha256);

            if (!forceOverwrite)
            {
                if (!hasDiskBaseline)
                {
                    if (File.Exists(path))
                    {
                        string existingSha = ComputeSha256(File.ReadAllText(path, Encoding.UTF8));
                        return new(false, "FileAlreadyExists",
                            $"Target file '{path}' already exists; confirm overwrite with forceOverwrite=true.",
                            path, existingSha, slot.Revision, diags);
                    }
                }
                else
                {
                    if (!File.Exists(path))
                    {
                        return new(false, "FileDeletedExternally",
                            $"Bound file '{path}' was deleted externally on disk; confirm forceOverwrite=true to recreate.",
                            path, null, slot.Revision, diags);
                    }

                    string diskNow = ComputeSha256(File.ReadAllText(path, Encoding.UTF8));
                    if (!string.Equals(diskNow, slot.DiskSha256, StringComparison.Ordinal))
                    {
                        return new(false, "FileChanged",
                            "File on disk changed externally since it was opened; memory draft preserved.",
                            path, diskNow, slot.Revision, diags);
                    }
                }
            }
            else if (!string.IsNullOrEmpty(expectedTargetSha256))
            {
                if (!File.Exists(path))
                {
                    return new(false, "FileDeletedExternally",
                        $"Confirmed target file '{path}' no longer exists on disk.",
                        path, null, slot.Revision, diags);
                }

                string diskNow = ComputeSha256(File.ReadAllText(path, Encoding.UTF8));
                if (!string.Equals(diskNow, expectedTargetSha256, StringComparison.Ordinal))
                {
                    return new(false, "FileChanged",
                        "Target file on disk changed since overwrite confirmation; memory draft preserved.",
                        path, diskNow, slot.Revision, diags);
                }
            }

            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string serialized = slot.Document.Serialize(indented: true);
            byte[] utf8Bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(serialized);

            if (!hasDiskBaseline && !forceOverwrite)
            {
                try
                {
                    using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    stream.Write(utf8Bytes, 0, utf8Bytes.Length);
                    stream.Flush(flushToDisk: true);
                }
                catch (IOException) when (File.Exists(path))
                {
                    string existingSha = ComputeSha256(File.ReadAllText(path, Encoding.UTF8));
                    return new(false, "FileAlreadyExists",
                        $"Target file '{path}' already exists; confirm overwrite with forceOverwrite=true.",
                        path, existingSha, slot.Revision, diags);
                }
            }
            else
            {
                string tempPath = path + $".tmp.{Guid.NewGuid():N}";
                try
                {
                    File.WriteAllBytes(tempPath, utf8Bytes);
                    File.Move(tempPath, path, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                    throw;
                }
            }

            slot.CanonicalPath = path;
            slot.DiskSha256 = ComputeSha256(serialized);
            slot.SavedRevision = slot.Revision;
            slot.SavedSemanticHash = slot.Document.ComputeSemanticHash();
            return new(true, null, $"Saved '{slot.SessionId}' atomically to '{path}'.", path, slot.DiskSha256, slot.Revision, diags);
        }
    }

    // Generates a mobile smoke budget reduction proposal matching Atlantis_VFX_Coediting_Demo.html & Plan Section 6.2.
    public VfxOperationResult GenerateMobileBudgetProposal(string? documentId = null, string? requestId = null)
    {
        lock (_syncRoot)
        {
            DocumentSlot? slot = GetSlotLocked(documentId);
            if (slot is null) return new(false, "DocumentNotFound", "Document not found.", 0);
            VfxEmitterModel? smoke = slot.Document.FindEmitter("smoke");
            if (smoke is null) return new(false, "EmitterNotFound", "No 'smoke' emitter in document.", slot.Revision, slot.SessionId);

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
                slot.SessionId,
                slot.Revision,
                requestId ?? $"impact-{++_proposalSeq:000}",
                ops,
                VfxActorKind.Agent,
                scope,
                "Reduce mobile smoke overdraw (keep flash & sparks locked)");
        }
    }

    private static DocumentSlot CreateFreshSlot(string sessionId, VfxEffectDocument doc, string? canonicalPath, string? diskSha256)
    {
        VfxEffectDocument clone = doc.Clone();
        return new DocumentSlot
        {
            SessionId = sessionId,
            Document = clone,
            CanonicalPath = canonicalPath,
            DiskSha256 = diskSha256,
            Revision = 1,
            SavedRevision = 1,
            SavedSemanticHash = clone.ComputeSemanticHash(),
        };
    }

    private static UndoFrame CaptureUndoFrame(DocumentSlot slot) =>
        new(slot.Document.Clone(), slot.History.Select(static h => h.Undone).ToArray());

    private static void RestoreUndoFrame(DocumentSlot slot, UndoFrame frame)
    {
        // Preserve session-level AI lock settings across Undo/Redo so ordinary undo never unlocks a protected emitter.
        var lockOverlay = slot.Document.Emitters.ToDictionary(
            static e => e.Id,
            static e => (e.AiLocked, Fields: e.AiEditableFields.ToList()),
            StringComparer.Ordinal);

        VfxEffectDocument restored = frame.DocumentSnapshot.Clone();
        foreach (VfxEmitterModel em in restored.Emitters)
        {
            if (lockOverlay.TryGetValue(em.Id, out var savedLock))
            {
                em.AiLocked = savedLock.AiLocked;
                em.AiEditableFields = savedLock.Fields;
            }
        }
        slot.Document = restored;

        for (int i = 0; i < slot.History.Count; ++i)
        {
            bool targetUndone = i < frame.HistoryUndoneSnapshot.Length ? frame.HistoryUndoneSnapshot[i] : true;
            if (slot.History[i].Undone != targetUndone)
            {
                slot.History[i] = slot.History[i] with { Undone = targetUndone };
            }
        }
    }

    private DocumentSlot? FindSlotByPathLocked(string canonicalPath)
    {
        foreach (DocumentSlot slot in _documents.Values)
        {
            if (slot.CanonicalPath is not null && PathEquals(slot.CanonicalPath, canonicalPath))
            {
                return slot;
            }
        }
        return null;
    }

    private string AllocateUniqueSessionIdLocked(string baseId, string separator)
    {
        int suffix = 2;
        while (_documents.ContainsKey($"{baseId}{separator}{suffix}"))
        {
            suffix++;
        }
        return $"{baseId}{separator}{suffix}";
    }

    private string? ResolveIdLocked(string? documentId)
    {
        if (!string.IsNullOrWhiteSpace(documentId)) return documentId;
        return _activeDocumentId;
    }

    private DocumentSlot? GetSlotLocked(string? documentId)
    {
        string? resolved = ResolveIdLocked(documentId);
        return resolved is not null && _documents.TryGetValue(resolved, out DocumentSlot? slot) ? slot : null;
    }

    private static bool PathEquals(string? a, string? b) =>
        string.Equals(a, b, PathComparison);

    private static string ComputeSha256(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string ComputePayloadDigest(string docId, int rev, IReadOnlyList<VfxEditOp> ops)
    {
        string canonical = JsonSerializer.Serialize(new { docId, rev, ops });
        return ComputeSha256(canonical);
    }

    private static bool FloatArraysEqual(float[]? a, float[]? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; ++i)
        {
            if (MathF.Abs(a[i] - b[i]) > 1e-4f) return false;
        }
        return true;
    }

    private static bool ColorStopsEqual(IReadOnlyList<VfxGradientStop>? a, IReadOnlyList<VfxGradientStop>? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; ++i)
        {
            if (MathF.Abs(a[i].Position - b[i].Position) > 1e-4f ||
                MathF.Abs(a[i].R - b[i].R) > 1e-4f ||
                MathF.Abs(a[i].G - b[i].G) > 1e-4f ||
                MathF.Abs(a[i].B - b[i].B) > 1e-4f ||
                MathF.Abs(a[i].A - b[i].A) > 1e-4f)
            {
                return false;
            }
        }
        return true;
    }

    private static bool SizeKeysEqual(IReadOnlyList<VfxCurveKey>? a, IReadOnlyList<VfxCurveKey>? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; ++i)
        {
            if (MathF.Abs(a[i].Time - b[i].Time) > 1e-4f ||
                MathF.Abs(a[i].Value - b[i].Value) > 1e-4f)
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryInspectFieldOverlap(
        VfxEmitterModel em,
        VfxFieldChange ch,
        out bool modifiedLater,
        out VfxOverlapConflict conflict,
        out VfxFieldChange inverse,
        out string? errorCode,
        out string? errorMessage)
    {
        modifiedLater = false;
        conflict = default!;
        inverse = default!;
        errorCode = null;
        errorMessage = null;

        switch (ch.Field)
        {
            case "sizeOverLifeLut":
            {
                if (ch.OldArray is null || ch.NewArray is null ||
                    ch.OldArray.Length != VfxEmitterModel.CurveSampleCount ||
                    ch.NewArray.Length != VfxEmitterModel.CurveSampleCount)
                {
                    errorCode = "InvalidFieldChange";
                    errorMessage = $"Transaction change for '{em.Id}.sizeOverLifeLut' is missing complete array snapshots.";
                    return false;
                }
                float[] cur = (float[])em.SizeOverLifeLut.Clone();
                IReadOnlyList<VfxCurveKey>? curKeys = em.SizeKeys?.Select(static k => k with { }).ToList();
                double curMid = cur[VfxEmitterModel.CurveSampleCount / 2];
                modifiedLater = !FloatArraysEqual(cur, ch.NewArray) || !SizeKeysEqual(curKeys, ch.NewSizeKeys);
                conflict = new VfxOverlapConflict(em.Id, ch.Field, ch.OldValue, ch.NewValue, curMid);
                inverse = new VfxFieldChange(
                    em.Id, ch.Field, curMid, ch.OldValue,
                    OldArray: cur, NewArray: (float[])ch.OldArray.Clone(),
                    OldSizeKeys: curKeys, NewSizeKeys: ch.OldSizeKeys?.Select(static k => k with { }).ToList());
                return true;
            }
            case "colorOverLifeLut":
            {
                if (ch.OldArray is null || ch.NewArray is null ||
                    ch.OldArray.Length != VfxEmitterModel.CurveSampleCount * 4 ||
                    ch.NewArray.Length != VfxEmitterModel.CurveSampleCount * 4)
                {
                    errorCode = "InvalidFieldChange";
                    errorMessage = $"Transaction change for '{em.Id}.colorOverLifeLut' is missing complete array snapshots.";
                    return false;
                }
                float[] cur = (float[])em.ColorOverLifeLut.Clone();
                IReadOnlyList<VfxGradientStop>? curStops = em.ColorStops?.Select(static s => s with { }).ToList();
                double curMidA = cur[(VfxEmitterModel.CurveSampleCount / 2) * 4 + 3];
                modifiedLater = !FloatArraysEqual(cur, ch.NewArray) || !ColorStopsEqual(curStops, ch.NewColorStops);
                conflict = new VfxOverlapConflict(em.Id, ch.Field, ch.OldValue, ch.NewValue, curMidA);
                inverse = new VfxFieldChange(
                    em.Id, ch.Field, curMidA, ch.OldValue,
                    OldArray: cur, NewArray: (float[])ch.OldArray.Clone(),
                    OldColorStops: curStops, NewColorStops: ch.OldColorStops?.Select(static s => s with { }).ToList());
                return true;
            }
            case "customMeshAssetGuid":
            {
                string? curGuid = string.IsNullOrWhiteSpace(em.CustomMeshAssetGuid) ? null : em.CustomMeshAssetGuid;
                double curHas = curGuid is null ? 0.0 : 1.0;
                modifiedLater = !string.Equals(curGuid, ch.NewText, StringComparison.Ordinal);
                conflict = new VfxOverlapConflict(em.Id, ch.Field, ch.OldValue, ch.NewValue, curHas);
                inverse = new VfxFieldChange(em.Id, ch.Field, curHas, ch.OldValue, OldText: curGuid, NewText: ch.OldText);
                return true;
            }
            case "textureAssetPath":
            {
                string? curPath = string.IsNullOrWhiteSpace(em.TextureAssetPath) ? null : em.TextureAssetPath;
                double curHas = curPath is null ? 0.0 : 1.0;
                modifiedLater = !string.Equals(curPath, ch.NewText, StringComparison.Ordinal);
                conflict = new VfxOverlapConflict(em.Id, ch.Field, ch.OldValue, ch.NewValue, curHas);
                inverse = new VfxFieldChange(em.Id, ch.Field, curHas, ch.OldValue, OldText: curPath, NewText: ch.OldText);
                return true;
            }
            case "textureAssetGuid":
            {
                string? curGuid = string.IsNullOrWhiteSpace(em.TextureAssetGuid) ? null : em.TextureAssetGuid;
                double curHas = curGuid is null ? 0.0 : 1.0;
                modifiedLater = !string.Equals(curGuid, ch.NewText, StringComparison.Ordinal);
                conflict = new VfxOverlapConflict(em.Id, ch.Field, ch.OldValue, ch.NewValue, curHas);
                inverse = new VfxFieldChange(em.Id, ch.Field, curHas, ch.OldValue, OldText: curGuid, NewText: ch.OldText);
                return true;
            }
            default:
            {
                double current = ReadFieldValue(em, ch.Field);
                if (!double.IsFinite(current))
                {
                    errorCode = "UnknownField";
                    errorMessage = $"Field '{ch.Field}' cannot be inspected for selective undo.";
                    return false;
                }
                modifiedLater = Math.Abs(current - ch.NewValue) > 1e-4;
                conflict = new VfxOverlapConflict(em.Id, ch.Field, ch.OldValue, ch.NewValue, current);
                inverse = new VfxFieldChange(em.Id, ch.Field, current, ch.OldValue, GroupField: ch.GroupField);
                return true;
            }
        }
    }

    private static List<VfxOverlapConflict> CollapseGroupedOverlaps(
        List<(VfxFieldChange Change, VfxOverlapConflict Conflict)> rawOverlaps)
    {
        var result = new List<VfxOverlapConflict>(rawOverlaps.Count);
        var consumed = new bool[rawOverlaps.Count];

        for (int i = 0; i < rawOverlaps.Count; ++i)
        {
            if (consumed[i]) continue;
            var (chI, confI) = rawOverlaps[i];

            if (string.Equals(chI.GroupField, "lifeTicks", StringComparison.Ordinal) &&
                chI.Field is "lifeTicksMin" or "lifeTicksMax")
            {
                string sibling = chI.Field == "lifeTicksMin" ? "lifeTicksMax" : "lifeTicksMin";
                int pairIdx = -1;
                for (int j = i + 1; j < rawOverlaps.Count; ++j)
                {
                    if (consumed[j]) continue;
                    var (chJ, confJ) = rawOverlaps[j];
                    if (string.Equals(chJ.EmitterId, chI.EmitterId, StringComparison.Ordinal) &&
                        string.Equals(chJ.GroupField, "lifeTicks", StringComparison.Ordinal) &&
                        string.Equals(chJ.Field, sibling, StringComparison.Ordinal) &&
                        Math.Abs(confI.CurrentDraftValue - confJ.CurrentDraftValue) <= 1e-4)
                    {
                        pairIdx = j;
                        break;
                    }
                }

                if (pairIdx >= 0)
                {
                    consumed[i] = true;
                    consumed[pairIdx] = true;
                    VfxOverlapConflict maxConf = chI.Field == "lifeTicksMax" ? confI : rawOverlaps[pairIdx].Conflict;
                    result.Add(maxConf with { Field = "lifeTicks" });
                    continue;
                }
            }

            consumed[i] = true;
            result.Add(confI);
        }

        return result;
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
        "flipbookFps" => emitter.FlipbookFps,
        "flipbookBlend" => emitter.FlipbookBlend ? 1.0 : 0.0,
        "proceduralShape" => (double)emitter.ProceduralShape,
        "textureNearestFilter" => emitter.TextureNearestFilter ? 1.0 : 0.0,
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
        "renderMode" => (double)emitter.RenderMode,
        "blendMode" => (double)emitter.BlendMode,
        _ => double.NaN,
    };

    private static bool TryApplyAtomicRevert(
        VfxEmitterModel emitter,
        VfxFieldChange change,
        out string? errorCode,
        out string? errorMessage)
    {
        errorCode = null;
        errorMessage = null;

        switch (change.Field)
        {
            case "sizeOverLifeLut":
                if (change.NewArray is null || change.NewArray.Length != VfxEmitterModel.CurveSampleCount)
                {
                    errorCode = "InvalidCurve";
                    errorMessage = "Missing size curve revert payload.";
                    return false;
                }
                emitter.SizeOverLifeLut = (float[])change.NewArray.Clone();
                emitter.SizeKeys = change.NewSizeKeys?.Select(static k => k with { }).ToList();
                return true;
            case "colorOverLifeLut":
                if (change.NewArray is null || change.NewArray.Length != VfxEmitterModel.CurveSampleCount * 4)
                {
                    errorCode = "InvalidCurve";
                    errorMessage = "Missing color gradient revert payload.";
                    return false;
                }
                emitter.ColorOverLifeLut = (float[])change.NewArray.Clone();
                emitter.ColorStops = change.NewColorStops?.Select(static s => s with { }).ToList();
                return true;
            case "customMeshAssetGuid":
                emitter.CustomMeshAssetGuid = string.IsNullOrWhiteSpace(change.NewText) ? null : change.NewText;
                return true;
            case "textureAssetPath":
                emitter.TextureAssetPath = string.IsNullOrWhiteSpace(change.NewText) ? null : change.NewText;
                return true;
            case "textureAssetGuid":
                emitter.TextureAssetGuid = string.IsNullOrWhiteSpace(change.NewText) ? null : change.NewText;
                return true;
            case "count":
                if (!double.IsFinite(change.NewValue) || change.NewValue < 0.0)
                {
                    errorCode = "InvalidValue";
                    errorMessage = "Invalid count revert value.";
                    return false;
                }
                emitter.BurstCount = (uint)Math.Round(change.NewValue);
                return true;
            case "lifeTicksMin":
                if (!double.IsFinite(change.NewValue) || change.NewValue < 1.0)
                {
                    errorCode = "InvalidValue";
                    errorMessage = "Invalid lifeTicksMin revert value.";
                    return false;
                }
                emitter.LifeTicksMin = (uint)Math.Round(change.NewValue);
                return true;
            case "lifeTicksMax":
                if (!double.IsFinite(change.NewValue) || change.NewValue < 1.0)
                {
                    errorCode = "InvalidValue";
                    errorMessage = "Invalid lifeTicksMax revert value.";
                    return false;
                }
                emitter.LifeTicksMax = (uint)Math.Round(change.NewValue);
                return true;
            case "speedMin":
                if (!double.IsFinite(change.NewValue)) { errorCode = "InvalidValue"; return false; }
                emitter.SpeedMin = (float)change.NewValue;
                return true;
            case "speedMax":
                if (!double.IsFinite(change.NewValue)) { errorCode = "InvalidValue"; return false; }
                emitter.SpeedMax = (float)change.NewValue;
                return true;
            case "sizeMin":
                if (!double.IsFinite(change.NewValue)) { errorCode = "InvalidValue"; return false; }
                emitter.SizeMin = (float)change.NewValue;
                return true;
            case "sizeMax":
                if (!double.IsFinite(change.NewValue)) { errorCode = "InvalidValue"; return false; }
                emitter.SizeMax = (float)change.NewValue;
                return true;
            default:
                var scratch = new List<VfxFieldChange>(2);
                return TryApplyFieldSet(emitter, change.Field, change.NewValue, scratch, out errorCode, out errorMessage);
        }
    }

    private static bool TryApplyFieldSet(
        VfxEmitterModel emitter,
        string canonicalField,
        double value,
        List<VfxFieldChange> recordedChanges,
        out string? errorCode,
        out string? errorMessage,
        string? textValue = null)
    {
        errorCode = null;
        errorMessage = null;

        if (!VfxModuleRegistry.TryGetField(canonicalField, out VfxFieldDescriptor desc))
        {
            errorCode = "UnknownField";
            errorMessage = $"Unknown VFX emitter field '{canonicalField}'.";
            return false;
        }

        if (desc.ValueType == "string")
        {
            if (!double.IsFinite(value))
            {
                errorCode = "InvalidValue";
                errorMessage = $"Field '{canonicalField}' requires a string or null value.";
                return false;
            }
            return TryApplyStringFieldSet(emitter, canonicalField, textValue, recordedChanges, out errorCode, out errorMessage);
        }

        if (!double.IsFinite(value))
        {
            errorCode = "InvalidValue";
            errorMessage = $"Value for '{canonicalField}' must be finite.";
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

        double oldValue = ReadFieldValue(emitter, canonicalField);

        switch (canonicalField)
        {
            case "count":
            {
                uint oldBurst = emitter.BurstCount;
                uint oldCap = emitter.Capacity;
                emitter.BurstCount = (uint)Math.Round(value);
                recordedChanges.Add(new VfxFieldChange(emitter.Id, "count", oldBurst, emitter.BurstCount));
                if (emitter.Capacity < emitter.BurstCount)
                {
                    emitter.Capacity = emitter.BurstCount;
                    recordedChanges.Add(new VfxFieldChange(emitter.Id, "capacity", oldCap, emitter.Capacity));
                }
                return true;
            }
            case "lifeTicks":
            {
                uint oldMin = emitter.LifeTicksMin;
                uint oldMax = emitter.LifeTicksMax;
                uint life = (uint)Math.Round(value);
                emitter.LifeTicksMin = life;
                emitter.LifeTicksMax = life;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, "lifeTicksMin", oldMin, life, GroupField: "lifeTicks"));
                recordedChanges.Add(new VfxFieldChange(emitter.Id, "lifeTicksMax", oldMax, life, GroupField: "lifeTicks"));
                return true;
            }
            case "lifeTicksMin":
            {
                uint oldMin = emitter.LifeTicksMin;
                uint oldMax = emitter.LifeTicksMax;
                emitter.LifeTicksMin = (uint)Math.Round(value);
                recordedChanges.Add(new VfxFieldChange(emitter.Id, "lifeTicksMin", oldMin, emitter.LifeTicksMin));
                if (emitter.LifeTicksMax < emitter.LifeTicksMin)
                {
                    emitter.LifeTicksMax = emitter.LifeTicksMin;
                    recordedChanges.Add(new VfxFieldChange(emitter.Id, "lifeTicksMax", oldMax, emitter.LifeTicksMax));
                }
                return true;
            }
            case "lifeTicksMax":
            {
                uint oldMin = emitter.LifeTicksMin;
                uint oldMax = emitter.LifeTicksMax;
                emitter.LifeTicksMax = (uint)Math.Round(value);
                recordedChanges.Add(new VfxFieldChange(emitter.Id, "lifeTicksMax", oldMax, emitter.LifeTicksMax));
                if (emitter.LifeTicksMin > emitter.LifeTicksMax)
                {
                    emitter.LifeTicksMin = emitter.LifeTicksMax;
                    recordedChanges.Add(new VfxFieldChange(emitter.Id, "lifeTicksMin", oldMin, emitter.LifeTicksMin));
                }
                return true;
            }
            case "startTick":
                emitter.StartTick = (uint)Math.Round(value);
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.StartTick));
                return true;
            case "capacity":
                emitter.Capacity = (uint)Math.Round(value);
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.Capacity));
                return true;
            case "ratePerSecond":
                emitter.RatePerSecond = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.RatePerSecond));
                return true;
            case "emitDurationTicks":
                emitter.EmitDurationTicks = (uint)Math.Round(value);
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.EmitDurationTicks));
                return true;
            case "loopCount":
                emitter.LoopCount = (uint)Math.Round(value);
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.LoopCount));
                return true;
            case "loopPeriodTicks":
                emitter.LoopPeriodTicks = (uint)Math.Round(value);
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.LoopPeriodTicks));
                return true;
            case "shapeRadius":
                emitter.ShapeRadius = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.ShapeRadius));
                return true;
            case "speedMin":
            {
                float oldMin = emitter.SpeedMin;
                float oldMax = emitter.SpeedMax;
                emitter.SpeedMin = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, "speedMin", oldMin, emitter.SpeedMin));
                if (emitter.SpeedMax < emitter.SpeedMin)
                {
                    emitter.SpeedMax = emitter.SpeedMin;
                    recordedChanges.Add(new VfxFieldChange(emitter.Id, "speedMax", oldMax, emitter.SpeedMax));
                }
                return true;
            }
            case "speedMax":
            {
                float oldMin = emitter.SpeedMin;
                float oldMax = emitter.SpeedMax;
                emitter.SpeedMax = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, "speedMax", oldMax, emitter.SpeedMax));
                if (emitter.SpeedMin > emitter.SpeedMax)
                {
                    emitter.SpeedMin = emitter.SpeedMax;
                    recordedChanges.Add(new VfxFieldChange(emitter.Id, "speedMin", oldMin, emitter.SpeedMin));
                }
                return true;
            }
            case "tiltMinRadians":
                emitter.TiltMinRadians = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.TiltMinRadians));
                return true;
            case "tiltMaxRadians":
                emitter.TiltMaxRadians = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.TiltMaxRadians));
                return true;
            case "sizeMin":
            {
                float oldMin = emitter.SizeMin;
                float oldMax = emitter.SizeMax;
                emitter.SizeMin = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, "sizeMin", oldMin, emitter.SizeMin));
                if (emitter.SizeMax < emitter.SizeMin)
                {
                    emitter.SizeMax = emitter.SizeMin;
                    recordedChanges.Add(new VfxFieldChange(emitter.Id, "sizeMax", oldMax, emitter.SizeMax));
                }
                return true;
            }
            case "sizeMax":
            {
                float oldMin = emitter.SizeMin;
                float oldMax = emitter.SizeMax;
                emitter.SizeMax = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, "sizeMax", oldMax, emitter.SizeMax));
                if (emitter.SizeMin > emitter.SizeMax)
                {
                    emitter.SizeMin = emitter.SizeMax;
                    recordedChanges.Add(new VfxFieldChange(emitter.Id, "sizeMin", oldMin, emitter.SizeMin));
                }
                return true;
            }
            case "gravityY":
                emitter.Gravity[1] = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.Gravity[1]));
                return true;
            case "buoyancy":
                emitter.Buoyancy = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.Buoyancy));
                return true;
            case "drag":
                emitter.Drag = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.Drag));
                return true;
            case "hdrIntensity":
                emitter.HdrIntensity = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.HdrIntensity));
                return true;
            case "alpha":
                emitter.BaseColorRgba[3] = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.BaseColorRgba[3]));
                return true;
            case "stretchFactor":
                emitter.StretchFactor = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.StretchFactor));
                return true;
            case "flipbookCols":
                emitter.FlipbookCols = (byte)Math.Round(value);
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.FlipbookCols));
                return true;
            case "flipbookRows":
                emitter.FlipbookRows = (byte)Math.Round(value);
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.FlipbookRows));
                return true;
            case "flipbookFps":
                emitter.FlipbookFps = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.FlipbookFps));
                return true;
            case "flipbookBlend":
                emitter.FlipbookBlend = Math.Round(value) != 0.0;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.FlipbookBlend ? 1.0 : 0.0));
                return true;
            case "proceduralShape":
                emitter.ProceduralShape = (VfxProceduralKind)(byte)Math.Round(value);
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, (double)emitter.ProceduralShape));
                return true;
            case "textureNearestFilter":
                emitter.TextureNearestFilter = Math.Round(value) != 0.0;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.TextureNearestFilter ? 1.0 : 0.0));
                return true;
            case "softFadeMeters":
                emitter.SoftFadeMeters = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.SoftFadeMeters));
                return true;
            case "ribbonMaxPoints":
                emitter.RibbonMaxPoints = (uint)Math.Round(value);
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.RibbonMaxPoints));
                return true;
            case "ribbonMinSegmentDist":
                emitter.RibbonMinSegmentDist = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.RibbonMinSegmentDist));
                return true;
            case "ribbonTeleportDist":
                emitter.RibbonTeleportDist = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.RibbonTeleportDist));
                return true;
            case "ribbonUvTileLength":
                emitter.RibbonUvTileLength = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.RibbonUvTileLength));
                return true;
            case "ribbonWidth":
                emitter.RibbonWidth = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.RibbonWidth));
                return true;
            case "triggeredOnly":
                emitter.TriggeredOnly = Math.Round(value) != 0.0;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.TriggeredOnly ? 1.0 : 0.0));
                return true;
            case "lightingInfluence":
                emitter.LightingInfluence = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.LightingInfluence));
                return true;
            case "fogInfluence":
                emitter.FogInfluence = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.FogInfluence));
                return true;
            case "turbulenceStrength":
                emitter.TurbulenceStrength = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.TurbulenceStrength));
                return true;
            case "turbulenceFrequency":
                emitter.TurbulenceFrequency = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.TurbulenceFrequency));
                return true;
            case "turbulenceScrollSpeed":
                emitter.TurbulenceScrollSpeed = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.TurbulenceScrollSpeed));
                return true;
            case "vortexStrength":
                emitter.VortexStrength = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.VortexStrength));
                return true;
            case "vortexPull":
                emitter.VortexPull = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.VortexPull));
                return true;
            case "collisionPlaneY":
                emitter.CollisionPlaneY = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.CollisionPlaneY));
                return true;
            case "collisionBounce":
                emitter.CollisionBounce = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.CollisionBounce));
                return true;
            case "collisionFriction":
                emitter.CollisionFriction = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.CollisionFriction));
                return true;
            case "collisionRadius":
                emitter.CollisionRadius = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.CollisionRadius));
                return true;
            case "depthCollisionMode":
                emitter.DepthCollisionMode = (VfxDepthCollisionKind)(byte)Math.Round(value);
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, (double)emitter.DepthCollisionMode));
                return true;
            case "depthCollisionThickness":
                emitter.DepthCollisionThickness = (float)value;
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, emitter.DepthCollisionThickness));
                return true;
            case "simulationTier":
                emitter.SimulationTier = (VfxSimulationTierKind)(byte)Math.Round(value);
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, (double)emitter.SimulationTier));
                return true;
            case "renderMode":
                emitter.RenderMode = (VfxRenderKind)(byte)Math.Round(value);
                if (emitter.RenderMode == VfxRenderKind.Mesh && emitter.MeshShape == VfxMeshShapeKind.None)
                {
                    emitter.MeshShape = VfxMeshShapeKind.Cube;
                }
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, (double)emitter.RenderMode));
                return true;
            case "blendMode":
                emitter.BlendMode = (VfxBlendKind)(byte)Math.Round(value);
                recordedChanges.Add(new VfxFieldChange(emitter.Id, canonicalField, oldValue, (double)emitter.BlendMode));
                return true;
            default:
                errorCode = "UnknownField";
                errorMessage = $"Unsupported field '{canonicalField}'.";
                return false;
        }
    }

    private static bool TryApplyStringFieldSet(
        VfxEmitterModel emitter,
        string canonicalField,
        string? rawText,
        List<VfxFieldChange> recordedChanges,
        out string? errorCode,
        out string? errorMessage)
    {
        errorCode = null;
        errorMessage = null;

        switch (canonicalField)
        {
            case "textureAssetPath":
            {
                string? normPath = string.IsNullOrWhiteSpace(rawText) ? null : rawText.Trim().Replace('\\', '/');
                if (normPath is not null && (!VfxPackageBuilder.IsSafeRelativePath(normPath) || !VfxTextureCodec.IsSupportedTextureFileName(normPath)))
                {
                    errorCode = "InvalidTextureAssetPath";
                    errorMessage = $"TextureAssetPath '{rawText}' must be a safe forward-slash relative '.png' or '.atex' path.";
                    return false;
                }
                string? oldPath = string.IsNullOrWhiteSpace(emitter.TextureAssetPath) ? null : emitter.TextureAssetPath;
                emitter.TextureAssetPath = normPath;
                if (!string.Equals(oldPath, normPath, StringComparison.Ordinal))
                {
                    recordedChanges.Add(new VfxFieldChange(
                        emitter.Id, "textureAssetPath",
                        oldPath is null ? 0.0 : 1.0, normPath is null ? 0.0 : 1.0,
                        OldText: oldPath, NewText: normPath));
                }
                if (normPath is not null && !string.IsNullOrWhiteSpace(emitter.TextureAssetGuid))
                {
                    string oldGuid = emitter.TextureAssetGuid;
                    emitter.TextureAssetGuid = null;
                    recordedChanges.Add(new VfxFieldChange(
                        emitter.Id, "textureAssetGuid",
                        1.0, 0.0,
                        OldText: oldGuid, NewText: null));
                }
                return true;
            }
            case "textureAssetGuid":
            {
                string? normGuid = string.IsNullOrWhiteSpace(rawText) ? null : rawText.Trim().ToLowerInvariant();
                if (normGuid is not null && (!VfxBinaryCompiler.TryParseCanonicalGuidBytes(normGuid, out byte[] gb) || !gb.Any(static b => b != 0)))
                {
                    errorCode = "InvalidTextureAssetGuid";
                    errorMessage = $"TextureAssetGuid '{rawText}' is not a non-zero canonical UUID.";
                    return false;
                }
                string? oldGuid = string.IsNullOrWhiteSpace(emitter.TextureAssetGuid) ? null : emitter.TextureAssetGuid;
                emitter.TextureAssetGuid = normGuid;
                if (!string.Equals(oldGuid, normGuid, StringComparison.Ordinal))
                {
                    recordedChanges.Add(new VfxFieldChange(
                        emitter.Id, "textureAssetGuid",
                        oldGuid is null ? 0.0 : 1.0, normGuid is null ? 0.0 : 1.0,
                        OldText: oldGuid, NewText: normGuid));
                }
                if (normGuid is not null && !string.IsNullOrWhiteSpace(emitter.TextureAssetPath))
                {
                    string oldPath = emitter.TextureAssetPath;
                    emitter.TextureAssetPath = null;
                    recordedChanges.Add(new VfxFieldChange(
                        emitter.Id, "textureAssetPath",
                        1.0, 0.0,
                        OldText: oldPath, NewText: null));
                }
                return true;
            }
            case "customMeshAssetGuid":
            {
                string? normGuid = string.IsNullOrWhiteSpace(rawText) ? null : rawText.Trim().ToLowerInvariant();
                if (normGuid is not null && (!VfxBinaryCompiler.TryParseCanonicalGuidBytes(normGuid, out byte[] gb) || !gb.Any(static b => b != 0)))
                {
                    errorCode = "InvalidMeshAssetGuid";
                    errorMessage = $"CustomMeshAssetGuid '{rawText}' is not a non-zero canonical UUID.";
                    return false;
                }
                string? oldGuid = string.IsNullOrWhiteSpace(emitter.CustomMeshAssetGuid) ? null : emitter.CustomMeshAssetGuid;
                emitter.CustomMeshAssetGuid = normGuid;
                if (!string.Equals(oldGuid, normGuid, StringComparison.Ordinal))
                {
                    recordedChanges.Add(new VfxFieldChange(
                        emitter.Id, "customMeshAssetGuid",
                        oldGuid is null ? 0.0 : 1.0, normGuid is null ? 0.0 : 1.0,
                        OldText: oldGuid, NewText: normGuid));
                }
                return true;
            }
            default:
                errorCode = "UnknownField";
                errorMessage = $"Unsupported string field '{canonicalField}'.";
                return false;
        }
    }
}
