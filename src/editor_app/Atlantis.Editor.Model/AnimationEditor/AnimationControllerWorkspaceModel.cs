using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Animation.Authoring;

namespace Atlantis.Editor.Model.AnimationEditor;

public enum AnimationEditorMode : byte
{
    Edit = 0,
    Simulate = 1,
    PlaytestObserve = 2,
}

public enum AnimDirtyDraftAction : byte
{
    Cancel = 0,
    SaveAndContinue = 1,
    DiscardAndContinue = 2,
}

// Spec 0305 R4 / ADR 0339 D3: provenance match status when importing a verification report into Debug/PlaytestObserve.
public enum AnimDebugReportMatchStatus : byte
{
    Matched = 0,
    DocumentMismatch = 1,
    VersionMismatch = 2,
    DependencyMismatch = 3,
}

public sealed record AnimNodeDragState(
    string StateId,
    float OriginalX,
    float OriginalY,
    float PreviewX,
    float PreviewY);

public sealed record AnimBlend1DPreviewSnapshot(
    string StateId,
    float ParameterValue,
    float EffectiveDurationSeconds,
    IReadOnlyList<AnimSimBlendWeight> Children);

public sealed record AnimMaskBoneWeightRow(
    int BoneIndex,
    string BoneName,
    int ParentIndex,
    int Depth,
    float Weight);

public sealed record AnimSocketPreviewPose(
    string SocketId,
    string SocketName,
    string BoneName,
    float[] WorldPosition,
    string PreviewPropName);

public sealed record AnimLivePosePreview(
    IReadOnlyList<float[]> JointPositions,
    IReadOnlyList<int> JointParents,
    IReadOnlyList<AnimSocketPreviewPose> SocketPoses,
    bool IsLiveEvaluated);

// Spec 0311 R4 / ADR 0345 D4: animation runtime telemetry snapshot surfaced in Studio Debug panel.
public sealed record AnimRuntimePerfSnapshot(
    uint ActiveRoots,
    uint FramePoseEvaluations,
    uint FramePoseCacheHits,
    uint RegisteredSockets,
    uint ActiveSocketAttachments,
    uint SocketOrderRebuilds,
    uint SharedPaletteParts,
    ulong PaletteCapacityBytes,
    long SteadyAllocBytes = 0L,
    bool IsLiveRuntime = false)
{
    public static readonly AnimRuntimePerfSnapshot Empty = new(0u, 0u, 0u, 0u, 0u, 0u, 0u, 0UL, 0L, false);
}

// Spec 0308 R2 / ADR 0342 D1: staged AI/Agent candidate proposal held for Human side-by-side Review.
public sealed class AnimStagedProposal
{
    public required string ProposalId { get; init; }
    public required string DocumentId { get; init; }
    public ulong ExpectedRevision { get; init; }
    public AnimActorKind Actor { get; init; } = AnimActorKind.Ai;
    public string Summary { get; init; } = string.Empty;
    public IReadOnlyList<AnimOperation> Operations { get; init; } = Array.Empty<AnimOperation>();
    public IReadOnlyList<AnimDiffEntry> Diffs { get; init; } = Array.Empty<AnimDiffEntry>();
    public AnimSimCompareReport? CompareReport { get; init; }
    public bool IsStale { get; set; }
    public string ConflictSummary { get; set; } = string.Empty;
}

// Headless, Avalonia-free Controller Graph Editor workspace model sharing AnimationAuthoringSession & loopback server (Spec 0277 A3 R4).
public sealed class AnimationControllerWorkspaceModel : IDisposable
{
    private readonly AnimationAuthoringSession _session = new();
    private readonly AnimationAssetDocumentSession _assetSession = new();
    private readonly List<AnimationLibraryDocument> _libraries = new();
    private readonly List<AnimationClipMetadataDocument> _clipMetadata = new();
    private readonly List<string> _projectControllerFiles = new();
    private readonly List<string> _missingAssetPrompts = new();
    private IReadOnlyList<AnimDiagnostic> _indexDiagnostics = Array.Empty<AnimDiagnostic>();
    private AnimationAuthoringServer? _server;
    private ulong _reqCounter;
    private string? _activeDocId;
    private string? _activeBindingId;
    private AnimationControllerDocument? _cachedDoc;
    private ulong _lastSavedRevision;
    private AnimNodeDragState? _activeDrag;
    private AnimationCompileResult _lastCompile = new();
    private AnimationControllerSimInstance? _sim;
    private AnimSimTickSnapshot? _lastSimSnapshot;
    private IAnimPoseEvaluator? _poseEvaluator;
    private bool _isDemoShowcase;
    private AnimPreviewSourceKind _previewSourceKind = AnimPreviewSourceKind.None;
    private AnimStagedProposal? _stagedProposal;
    private ulong? _lastAiCommitRevision;
    private AnimRuntimePerfSnapshot? _liveRuntimeTelemetry;
    private bool _disposed;
    // Spec 0285 A6 R3 / ADR 0322: strict 3-mode separation, read-only Playtest observation & preview session recovery.
    private AnimationEditorMode _mode = AnimationEditorMode.Edit;
    private ulong _previewSessionId = 1UL;
    private string? _prePlaytestSelectedStateId;
    private string? _prePlaytestSelectedTransitionId;
    private string? _prePlaytestCameraState;
    private IReadOnlyList<AnimVerificationPlaytestTick> _allPlaytestTicks = Array.Empty<AnimVerificationPlaytestTick>();
    private List<AnimVerificationPlaytestTick> _filteredPlaytestTicks = new();
    private int _playtestCursor = -1;
    private string? _selectedPlaytestEntity;
    private string? _savedCameraState;
    private AnimReportJumpTarget? _lastJumpTarget;
    private AnimationControllerDocument? _observedDocument;
    private ulong _observedRevision;
    private string _observedSemanticHash = string.Empty;
    private AnimVerificationReport? _activeReport;
    private AnimDebugReportMatchStatus _reportMatchStatus = AnimDebugReportMatchStatus.Matched;
    private string _reportMismatchSummary = string.Empty;
    private bool _isHistoricalReadOnlyReport;

    public AnimationControllerWorkspaceModel(AnimSessionPolicy? policy = null)
    {
        if (policy is not null) _session.Policy = policy;
    }

    public event Action? StateChanged;

    public AnimationAuthoringSession Session => _session;
    public AnimationAssetDocumentSession AssetSession => _assetSession;
    public AnimationAuthoringServer? LoopbackServer => _server;
    public IReadOnlyList<AnimationLibraryDocument> Libraries => _libraries;
    public IReadOnlyList<AnimatorBindingDocument> Bindings =>
        _assetSession.ListDocumentIds(AnimAssetDocKind.Binding)
            .Select(id => _assetSession.ReadBinding(id))
            .Where(static b => b is not null)
            .Select(static b => b!)
            .ToArray();
    public string? ActiveBindingId => _activeBindingId;
    public AnimPreviewSourceKind PreviewSourceKind => _previewSourceKind;
    public IReadOnlyList<string> MissingAssetPrompts => _missingAssetPrompts;
    public AnimStagedProposal? StagedProposal => _stagedProposal;
    public ulong? LastAiCommitRevision => _lastAiCommitRevision;
    public AnimRuntimePerfSnapshot RuntimeTelemetry => _liveRuntimeTelemetry ?? new AnimRuntimePerfSnapshot(
        ActiveRoots: _cachedDoc is not null ? 1u : 0u,
        FramePoseEvaluations: _cachedDoc is not null && _poseEvaluator is not null ? 1u : 0u,
        FramePoseCacheHits: 0u,
        RegisteredSockets: (uint)(_cachedDoc?.Sockets.Count ?? 0),
        ActiveSocketAttachments: 0u,
        SocketOrderRebuilds: 0u,
        SharedPaletteParts: 0u,
        PaletteCapacityBytes: 0UL,
        SteadyAllocBytes: 0L,
        IsLiveRuntime: false);

    public void UpdateRuntimeTelemetry(AnimRuntimePerfSnapshot? telemetry)
    {
        _liveRuntimeTelemetry = telemetry;
        StateChanged?.Invoke();
    }
    public string? DocumentId => _activeDocId;
    public string? FilePath => _activeDocId is null ? null : RunSession(s => s.GetFilePath(_activeDocId));
    public AnimationControllerDocument? Document => _cachedDoc;
    public ulong Revision => _cachedDoc?.Revision ?? 0UL;
    public string SemanticHash => _cachedDoc?.ComputeSemanticHash() ?? string.Empty;
    public bool HasUnsavedChanges => _activeDocId is not null && Revision != _lastSavedRevision;
    public string? SelectedStateId { get; private set; }
    public string? SelectedTransitionId { get; private set; }
    public AnimNodeDragState? ActiveDrag => _activeDrag;
    public AnimationCompileResult LastCompile => _lastCompile;
    public IReadOnlyList<AnimDiagnostic> Errors => _lastCompile.Errors;
    public IReadOnlyList<AnimDiagnostic> Warnings => _lastCompile.Warnings;
    public AnimCommitResult? LastCommitResult { get; private set; }
    public AnimSaveResult? LastSaveResult { get; private set; }
    public AnimationControllerDocument? ObservedDocument => _observedDocument;
    public ulong? ObservedRevision => _mode == AnimationEditorMode.PlaytestObserve ? _observedRevision : null;
    public string ObservedSemanticHash => _mode == AnimationEditorMode.PlaytestObserve ? _observedSemanticHash : string.Empty;
    public bool ObservedSnapshotStale => _mode == AnimationEditorMode.PlaytestObserve && _cachedDoc is not null && _cachedDoc.Revision != _observedRevision;

    public AnimationControllerSimInstance? SimInstance => _sim;
    public AnimSimTickSnapshot? LastSimSnapshot => _lastSimSnapshot;
    public string ActiveSimStateId => _mode == AnimationEditorMode.PlaytestObserve
        ? (CurrentPlaytestTick?.ActiveStateId ?? string.Empty)
        : (_sim?.ActiveStateId ?? string.Empty);
    public string ActiveSimStateName => _mode == AnimationEditorMode.PlaytestObserve
        ? (CurrentPlaytestTick?.ActiveStateName ?? string.Empty)
        : (_sim?.ActiveStateName ?? string.Empty);
    public float ActiveSimNormalizedTime => _mode == AnimationEditorMode.PlaytestObserve
        ? (CurrentPlaytestTick?.NormalizedTime ?? 0.0f)
        : (_sim?.NormalizedTime ?? 0.0f);
    public AnimationEditorMode Mode => _mode;
    public ulong PreviewSessionId => _previewSessionId;
    public string? SavedCameraState { get => _savedCameraState; set => _savedCameraState = value; }
    public IReadOnlyList<AnimVerificationPlaytestTick> PlaytestTicks => _filteredPlaytestTicks;
    public int PlaytestCursorIndex => _playtestCursor;
    public string? SelectedPlaytestEntity => _selectedPlaytestEntity;
    public AnimVerificationPlaytestTick? CurrentPlaytestTick =>
        _playtestCursor >= 0 && _playtestCursor < _filteredPlaytestTicks.Count ? _filteredPlaytestTicks[_playtestCursor] : null;
    public AnimReportJumpTarget? LastJumpTarget => _lastJumpTarget;
    public IReadOnlyList<string> ProjectControllerFiles => _projectControllerFiles;
    public IReadOnlyList<AnimDiagnostic> IndexDiagnostics => _indexDiagnostics;
    public AnimVerificationReport? ActiveReport => _activeReport;
    public AnimDebugReportMatchStatus ReportMatchStatus => _reportMatchStatus;
    public string ReportMismatchSummary => _reportMismatchSummary;
    public bool IsHistoricalReadOnlyReport => _isHistoricalReadOnlyReport;
    public IReadOnlyList<AnimReportJumpTarget> ReportJumpTargets => (IReadOnlyList<AnimReportJumpTarget>?)_activeReport?.JumpTargets ?? Array.Empty<AnimReportJumpTarget>();
    public IReadOnlyList<AnimBatchCharacterVerification> ReportCharacters => (IReadOnlyList<AnimBatchCharacterVerification>?)_activeReport?.Characters ?? Array.Empty<AnimBatchCharacterVerification>();

    public void MarkShowcaseDemoMode()
    {
        _isDemoShowcase = true;
        _missingAssetPrompts.Clear();
        RefreshPreviewSourceKind();
        StateChanged?.Invoke();
    }

    public void RefreshPreviewSourceKind()
    {
        if (_isDemoShowcase)
            _previewSourceKind = AnimPreviewSourceKind.DemoShowcase;
        else if (_poseEvaluator is not null)
            _previewSourceKind = AnimPreviewSourceKind.RealTrack;
        else if (_libraries.Any(static l => l.Skeleton.Bones.Count > 0))
            _previewSourceKind = AnimPreviewSourceKind.BindPose;
        else
            _previewSourceKind = AnimPreviewSourceKind.None;
    }

    public int LoadProjectDirectory(string projectRoot, bool openFirstController = true)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || (!Directory.Exists(projectRoot) && !File.Exists(projectRoot))) return 0;
        AnimationProjectSnapshot snapshot = AnimationProjectIndex.Load(
            projectRoot, new AnimationProjectIndexOptions { TolerateMalformedFiles = true });

        _isDemoShowcase = false;
        _indexDiagnostics = snapshot.Errors.Concat(snapshot.Warnings).ToArray();
        _missingAssetPrompts.Clear();
        _projectControllerFiles.Clear();
        foreach (AnimIndexedFile<AnimationLibraryDocument> lib in snapshot.Libraries)
            AddOrReplaceLibrary(lib.Document);
        foreach (AnimIndexedFile<AnimationClipMetadataDocument> meta in snapshot.ClipMetadata)
            AddOrReplaceClipMetadata(meta.Document);
        foreach (AnimIndexedFile<AnimatorBindingDocument> b in snapshot.Bindings)
        {
            _assetSession.OpenBinding(b.Document, string.IsNullOrWhiteSpace(b.Path) ? null : b.Path);
            _activeBindingId ??= b.Document.BindingId;
        }
        foreach (AnimIndexedFile<AnimatorOverrideMapDocument> o in snapshot.Overrides)
            _assetSession.OpenOverride(o.Document, string.IsNullOrWhiteSpace(o.Path) ? null : o.Path);

        if (AnimationProjectIndex.CreatePoseEvaluator(snapshot) is { } loadedEval)
            _poseEvaluator = loadedEval;
        else
            _poseEvaluator = null;

        foreach (AnimIndexedFile<AnimationControllerDocument> ctrl in snapshot.Controllers)
            _projectControllerFiles.Add(ctrl.Path);

        if (snapshot.Libraries.Count == 0)
            _missingAssetPrompts.Add("Missing *.animlib.json library in project.");
        if (snapshot.AanimFiles.Count == 0)
            _missingAssetPrompts.Add("Missing *.aanim pose tracks in project (Controller preview falls back to BindPose).");
        if (snapshot.Controllers.Count == 0)
            _missingAssetPrompts.Add("No *.animcontroller.json found; create one from Templates or open a controller file.");
        if (snapshot.Bindings.Count == 0)
            _missingAssetPrompts.Add("No *.animbinding.json found; release-check requires at least one character binding.");
        RefreshPreviewSourceKind();

        if (openFirstController && _cachedDoc is null && _projectControllerFiles.Count > 0)
        {
            try { OpenControllerFile(_projectControllerFiles[0]); } catch { }
        }
        else
        {
            StateChanged?.Invoke();
        }
        return _projectControllerFiles.Count;
    }

    public AnimationAuthoringServer StartLoopbackServer(
        string? projectRoot = null,
        string? discoveryFilePath = null,
        AnimationClipMetadataSession? clipSession = null)
    {
        if (_server is not null)
        {
            if (clipSession is not null) _server.ClipSession = clipSession;
            return _server;
        }
        _assetSession.Policy = _session.Policy;
        _server = new AnimationAuthoringServer(_session, projectRoot, discoveryFilePath)
        {
            EditorContextProvider = () => (_activeDocId, SelectedStateId),
            LibrariesProvider = () => _libraries,
            ClipMetadataProvider = () => _clipMetadata,
            ClipSession = clipSession,
            AssetSession = _assetSession,
            ProposalStaged = StageProposal,
        };
        _server.DocumentChanged += OnServerDocumentChanged;
        _server.DocumentSaved += OnServerDocumentSaved;
        return _server;
    }

    // Spec 0308 R2: Human–Agent proposal staging, accept, reject, and selective AI undo.
    public void StageProposal(AnimStagedProposalHandoff handoff)
    {
        if (handoff is null) return;
        bool stale = string.Equals(handoff.DocumentId, _activeDocId, StringComparison.Ordinal) &&
                     _cachedDoc is not null && _cachedDoc.Revision != handoff.ExpectedRevision;
        _stagedProposal = new AnimStagedProposal
        {
            ProposalId = handoff.ProposalId,
            DocumentId = handoff.DocumentId,
            ExpectedRevision = handoff.ExpectedRevision,
            Actor = handoff.Actor,
            Summary = handoff.Summary,
            Operations = handoff.Operations.ToArray(),
            Diffs = handoff.Diffs.ToArray(),
            CompareReport = handoff.CompareReport,
            IsStale = stale,
            ConflictSummary = stale ? $"Controller revision changed (expected r{handoff.ExpectedRevision}, current r{_cachedDoc?.Revision ?? 0})." : string.Empty,
        };
        StateChanged?.Invoke();
    }

    public AnimCommitResult AcceptStagedProposal()
    {
        if (_mode == AnimationEditorMode.PlaytestObserve) return FailPlaytestReadOnly();
        if (_stagedProposal is null)
        {
            var err = new AnimCommitResult
            {
                Ok = false, Revision = Revision,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.ValidationFailed, _activeDocId ?? string.Empty, "proposal", Message: "No staged proposal to accept.") },
            };
            LastCommitResult = err;
            StateChanged?.Invoke();
            return err;
        }
        if (_cachedDoc is null || !string.Equals(_stagedProposal.DocumentId, _activeDocId, StringComparison.Ordinal))
        {
            var err = new AnimCommitResult
            {
                Ok = false, Revision = Revision,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, _stagedProposal.DocumentId, "proposal", Message: $"Staged proposal targets '{_stagedProposal.DocumentId}', not active controller '{_activeDocId}'.") },
            };
            LastCommitResult = err;
            StateChanged?.Invoke();
            return err;
        }
        if (_stagedProposal.IsStale || _cachedDoc.Revision != _stagedProposal.ExpectedRevision)
        {
            _stagedProposal.IsStale = true;
            _stagedProposal.ConflictSummary = $"Controller advanced from r{_stagedProposal.ExpectedRevision} to r{_cachedDoc.Revision}; re-propose before accepting.";
            var err = new AnimCommitResult
            {
                Ok = false, Revision = _cachedDoc.Revision,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.StaleRevision, _activeDocId ?? string.Empty, "proposal", Expected: _stagedProposal.ExpectedRevision.ToString(CultureInfo.InvariantCulture), Actual: _cachedDoc.Revision.ToString(CultureInfo.InvariantCulture), Message: _stagedProposal.ConflictSummary) },
            };
            LastCommitResult = err;
            StateChanged?.Invoke();
            return err;
        }

        AnimStagedProposal prop = _stagedProposal;
        AnimCommitResult res = RunSession(s =>
        {
            AnimSessionPolicy prevPolicy = s.Policy;
            bool tempPromote = prop.Actor == AnimActorKind.Ai && prevPolicy.Mode == AnimPolicyMode.ProposeOnly;
            if (tempPromote)
            {
                s.Policy = new AnimSessionPolicy
                {
                    Mode = AnimPolicyMode.ScopedAutoApply,
                    AllowedScope = prevPolicy.AllowedScope,
                    AllowAiDiskSave = prevPolicy.AllowAiDiskSave,
                    AllowAiUndoHumanCommits = prevPolicy.AllowAiUndoHumanCommits,
                };
            }
            try
            {
                return s.Commit(new AnimCommitRequest
                {
                    DocumentId = prop.DocumentId,
                    ExpectedRevision = prop.ExpectedRevision,
                    RequestId = NextRequestId("review_" + prop.ProposalId),
                    Actor = prop.Actor,
                    Summary = string.IsNullOrWhiteSpace(prop.Summary) ? $"Accept proposal {prop.ProposalId}" : prop.Summary,
                    Operations = prop.Operations,
                });
            }
            finally
            {
                if (tempPromote) s.Policy = prevPolicy;
            }
        });
        LastCommitResult = res;
        if (res.Ok)
        {
            if (prop.Actor == AnimActorKind.Ai) _lastAiCommitRevision = res.Revision;
            _stagedProposal = null;
        }
        RefreshFromSession();
        return res;
    }

    public void RejectStagedProposal()
    {
        if (_stagedProposal is null) return;
        _stagedProposal = null;
        StateChanged?.Invoke();
    }

    public AnimCommitResult UndoAiTransaction(ulong? targetRevision = null)
    {
        if (_mode == AnimationEditorMode.PlaytestObserve) return FailPlaytestReadOnly();
        if (_activeDocId is null || _cachedDoc is null) return FailNoDoc();
        ulong? target = targetRevision ?? _lastAiCommitRevision;
        AnimCommitResult res = RunSession(s => s.Undo(new AnimUndoRequest
        {
            DocumentId = _activeDocId,
            ExpectedRevision = _cachedDoc.Revision,
            RequestId = NextRequestId("undo_ai"),
            Actor = AnimActorKind.Human,
            TargetRevision = target,
            ActorFilter = AnimActorKind.Ai,
        }));
        LastCommitResult = res;
        if (res.Ok && target.HasValue && _lastAiCommitRevision == target.Value)
            _lastAiCommitRevision = null;
        RefreshFromSession();
        return res;
    }

    public bool SelectBinding(string bindingId)
    {
        if (_assetSession.ReadBinding(bindingId) is null) return false;
        _activeBindingId = bindingId;
        StateChanged?.Invoke();
        return true;
    }

    public AnimCommitResult SetBindingController(string bindingId, string controllerId)
    {
        if (_mode == AnimationEditorMode.PlaytestObserve) return FailPlaytestReadOnly();
        ulong rev = _assetSession.GetRevision(AnimAssetDocKind.Binding, bindingId);
        AnimCommitResult res = _assetSession.Commit(new AnimAssetCommitRequest
        {
            DocumentId = bindingId,
            Kind = AnimAssetDocKind.Binding,
            ExpectedRevision = rev,
            RequestId = NextRequestId("bind_ctrl"),
            Actor = AnimActorKind.Human,
            Summary = $"Bind {bindingId} -> {controllerId}",
            Operations = new[] { AnimAssetOperation.SetControllerId(controllerId) },
        });
        LastCommitResult = res;
        StateChanged?.Invoke();
        return res;
    }

    public void AddOrReplaceLibrary(AnimationLibraryDocument library)
    {
        int idx = _libraries.FindIndex(l => string.Equals(l.SourceGuid, library.SourceGuid, StringComparison.Ordinal));
        if (idx >= 0) _libraries[idx] = library.Clone();
        else _libraries.Add(library.Clone());
        RefreshFromSession();
    }

    public void AddOrReplaceClipMetadata(AnimationClipMetadataDocument meta)
    {
        int idx = _clipMetadata.FindIndex(m => string.Equals(m.ClipId, meta.ClipId, StringComparison.Ordinal));
        if (idx >= 0) _clipMetadata[idx] = meta.Clone();
        else _clipMetadata.Add(meta.Clone());
        RecompileAndResetSimIfNeeded(resetSim: false);
        StateChanged?.Invoke();
    }

    public string AllocateUniqueDocumentId(string baseId)
    {
        string seed = string.IsNullOrWhiteSpace(baseId) ? "controller" : baseId.Trim();
        IReadOnlyList<string> existing = RunSession(static s => s.ListDocumentIds());
        if (!existing.Contains(seed, StringComparer.Ordinal)) return seed;
        int n = 2;
        while (existing.Contains($"{seed}_{n}", StringComparer.Ordinal)) n++;
        return $"{seed}_{n}";
    }

    public bool SwitchToDocument(string documentId)
    {
        if (_mode == AnimationEditorMode.PlaytestObserve)
        {
            FailPlaytestReadOnly();
            return false;
        }
        AnimationControllerDocument? doc = RunSession(s => s.Read(documentId));
        if (doc is null) return false;
        _activeDocId = doc.DocumentId;
        _lastSavedRevision = RunSession(s => s.GetFilePath(doc.DocumentId)) is not null ? doc.Revision : 0UL;
        SelectedStateId = doc.DefaultStateId;
        SelectedTransitionId = null;
        _activeDrag = null;
        LastSaveResult = null;
        RefreshFromSession(resetSim: true);
        return true;
    }

    public void OpenController(AnimationControllerDocument document, string? filePath = null)
    {
        if (_mode == AnimationEditorMode.PlaytestObserve)
        {
            FailPlaytestReadOnly();
            return;
        }
        RunSession(s => { s.Open(document, filePath); return true; });
        _activeDocId = document.DocumentId;
        _lastSavedRevision = filePath is not null ? document.Revision : 0UL;
        SelectedStateId = document.DefaultStateId;
        SelectedTransitionId = null;
        _activeDrag = null;
        LastSaveResult = null;
        RefreshFromSession(resetSim: true);
    }

    public AnimationControllerDocument OpenControllerFile(string filePath)
    {
        if (_mode == AnimationEditorMode.PlaytestObserve)
        {
            FailPlaytestReadOnly();
            return _cachedDoc!;
        }
        AnimationControllerDocument doc = RunSession(s => s.OpenFile(filePath));
        _activeDocId = doc.DocumentId;
        _lastSavedRevision = doc.Revision;
        SelectedStateId = doc.DefaultStateId;
        SelectedTransitionId = null;
        _activeDrag = null;
        LastSaveResult = null;
        RefreshFromSession(resetSim: true);
        return doc;
    }

    public AnimationControllerDocument GenerateLocomotionTemplate(
        string documentId,
        string skeletonSignature,
        AnimationLibraryClipDoc idleClip,
        AnimationLibraryClipDoc walkClip,
        AnimationLibraryClipDoc runClip)
    {
        if (_mode == AnimationEditorMode.PlaytestObserve)
        {
            FailPlaytestReadOnly();
            return _cachedDoc!;
        }
        string uniqueId = AllocateUniqueDocumentId(documentId);
        AnimationControllerDocument doc = AnimationControllerCompiler.CreateLocomotionTemplate(
            uniqueId, skeletonSignature, idleClip, walkClip, runClip);
        OpenController(doc);
        return doc;
    }

    public AnimationControllerDocument GenerateContinuousLocomotionTemplate(
        string documentId,
        string skeletonSignature,
        AnimationLibraryClipDoc idleClip,
        AnimationLibraryClipDoc walkClip,
        AnimationLibraryClipDoc runClip)
    {
        if (_mode == AnimationEditorMode.PlaytestObserve)
        {
            FailPlaytestReadOnly();
            return _cachedDoc!;
        }
        string uniqueId = AllocateUniqueDocumentId(documentId);
        AnimationControllerDocument doc = AnimationControllerCompiler.CreateContinuousLocomotionTemplate(
            uniqueId, skeletonSignature, idleClip, walkClip, runClip);
        OpenController(doc);
        return doc;
    }

    public AnimCommitResult AddBlend1DChild(string stateId, AnimBlend1DChildDoc child) =>
        CommitHuman($"Add Blend1D child {child.Id}", AnimOperation.AddBlendChild(stateId, child));

    public AnimCommitResult RemoveBlend1DChild(string stateId, string childId) =>
        CommitHuman($"Remove Blend1D child {childId}", AnimOperation.RemoveBlendChild(stateId, childId));

    public AnimCommitResult SetBlend1DChildThreshold(string stateId, string childId, float threshold) =>
        CommitHuman($"Set {childId}.threshold", AnimOperation.SetBlendChildField(stateId, childId, "threshold", threshold.ToString(CultureInfo.InvariantCulture)));

    // Evaluates live Blend1D weights & aligned sample times for the threshold slider without mutating parameter defaults (Spec 0279 A4 R4).
    public AnimBlend1DPreviewSnapshot? PreviewBlend1DAtValue(string stateId, float paramValue, float previewPhase = 0.0f)
    {
        if (_lastCompile.Compiled is null) return null;
        CompiledStateDef? cs = _lastCompile.Compiled.States.Find(s => string.Equals(s.Id, stateId, StringComparison.Ordinal));
        if (cs is null || !string.Equals(cs.MotionKind, "blend1D", StringComparison.OrdinalIgnoreCase) || cs.BlendChildren.Count == 0)
            return null;

        int active = AnimationControllerSimInstance.EvaluateBlend1D(cs.BlendChildren, paramValue, out int i0, out float w0, out int i1, out float w1);
        float GetDur(CompiledBlend1DChildDef ch)
        {
            foreach (AnimationLibraryDocument lib in _libraries)
            {
                AnimationLibraryClipDoc? c = lib.Clips.Find(x =>
                    (!string.IsNullOrEmpty(ch.ClipId) && string.Equals(x.ClipId, ch.ClipId, StringComparison.Ordinal)) ||
                    string.Equals(x.Name, ch.ClipName, StringComparison.Ordinal));
                if (c is not null && c.DurationSeconds > 0.0f) return c.DurationSeconds;
            }
            return 1.0f;
        }

        float d0 = GetDur(cs.BlendChildren[i0]) / cs.BlendChildren[i0].TimeScale;
        float effDur = active == 1 ? d0 : (w0 * d0 + w1 * (GetDur(cs.BlendChildren[i1]) / cs.BlendChildren[i1].TimeScale));
        float normPhase = previewPhase % 1.0f;
        if (normPhase < 0.0f) normPhase += 1.0f;

        var weights = new List<AnimSimBlendWeight>(cs.BlendChildren.Count);
        for (int c = 0; c < cs.BlendChildren.Count; ++c)
        {
            CompiledBlend1DChildDef ch = cs.BlendChildren[c];
            float w = (c == i0) ? w0 : ((active == 2 && c == i1) ? w1 : 0.0f);
            float dur = GetDur(ch);
            float p = (normPhase + ch.PhaseOffset) % 1.0f;
            if (p < 0.0f) p += 1.0f;
            weights.Add(new AnimSimBlendWeight(ch.ClipId, ch.ClipName, ch.Threshold, w, p * dur));
        }
        return new AnimBlend1DPreviewSnapshot(stateId, paramValue, effDur, weights);
    }

    public AnimSimCompareReport RunABCompare(AnimationControllerDocument candidate, AnimationInputScript script)
    {
        if (_cachedDoc is null)
            return new AnimSimCompareReport { Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, Message: "No controller document open.") } };
        return AnimationControllerSimulator.Compare(_cachedDoc, candidate, script, null, _libraries, _clipMetadata);
    }

    // Spec 0282 A5 R4: full V1 template, skeleton-tree mask painting, sockets, live slot testing & audit.
    public AnimationControllerDocument GenerateFullV1LocomotionTemplate(
        string documentId,
        string skeletonSignature,
        AnimationLibraryClipDoc idleClip,
        AnimationLibraryClipDoc walkClip,
        AnimationLibraryClipDoc runClip,
        AnimationLibraryClipDoc hitClip,
        string upperBodyRootBone = "Spine",
        string handBone = "RightHand")
    {
        if (_mode == AnimationEditorMode.PlaytestObserve)
        {
            FailPlaytestReadOnly();
            return _cachedDoc!;
        }
        string uniqueId = AllocateUniqueDocumentId(documentId);
        AnimationControllerDocument doc = AnimationControllerCompiler.CreateFullV1LocomotionTemplate(
            uniqueId, skeletonSignature, idleClip, walkClip, runClip, hitClip, upperBodyRootBone, handBone);
        OpenController(doc);
        return doc;
    }

    public AnimCommitResult SetBoneMask(AnimBoneMaskDoc mask) =>
        CommitHuman($"Set bone mask {mask.Name}", AnimOperation.SetBoneMask(mask));

    public AnimCommitResult RemoveBoneMask(string maskId) =>
        CommitHuman($"Remove bone mask {maskId}", AnimOperation.RemoveBoneMask(maskId));

    public AnimCommitResult BuildMaskFromSubtree(string maskId, string name, string rootBone, IReadOnlyList<string>? excludeBones = null) =>
        SetBoneMask(new AnimBoneMaskDoc
        {
            Id = maskId, Name = name, RootBone = rootBone, IncludeSubtree = true, DefaultWeight = 1.0f,
            ExcludeBones = excludeBones is not null ? new List<string>(excludeBones) : new List<string>(),
        });

    public AnimCommitResult ToggleBoneMaskWeight(string maskId, string boneName, float weight)
    {
        if (_cachedDoc is null) return FailNoDoc();
        AnimBoneMaskDoc? existing = _cachedDoc.BoneMasks.Find(m => string.Equals(m.Id, maskId, StringComparison.Ordinal));
        if (existing is null)
            return new AnimCommitResult { Ok = false, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.ObjectNotFound, maskId, "mask", Message: $"Mask '{maskId}' not found.") } };
        AnimBoneMaskDoc updated = existing.Clone();
        updated.BoneWeightOverrides[boneName] = Math.Clamp(weight, 0.0f, 1.0f);
        return CommitHuman($"Paint bone {boneName}={weight:0.##}", AnimOperation.SetBoneMask(updated));
    }

    public AnimCommitResult SetSocket(AnimBoneSocketDoc socket) =>
        CommitHuman($"Set socket {socket.Name}", AnimOperation.SetSocket(socket));

    public AnimCommitResult RemoveSocket(string socketId) =>
        CommitHuman($"Remove socket {socketId}", AnimOperation.RemoveSocket(socketId));

    public AnimCommitResult SetOverlaySlot(AnimOverlaySlotDoc? slot) =>
        CommitHuman(slot is null ? "Clear overlay slot" : $"Set overlay slot {slot.Name}", AnimOperation.SetOverlaySlot(slot));

    public IReadOnlyList<AnimMaskBoneWeightRow> GetResolvedMaskBoneRows(string maskId)
    {
        SkeletonDescriptorDoc? skel = ActiveSkeleton;
        if (skel is null || skel.Bones.Count == 0 || _cachedDoc is null) return Array.Empty<AnimMaskBoneWeightRow>();
        AnimBoneMaskDoc? mask = _cachedDoc.BoneMasks.Find(m => string.Equals(m.Id, maskId, StringComparison.Ordinal));
        if (mask is null) return Array.Empty<AnimMaskBoneWeightRow>();
        float[] weights = AnimationControllerCompiler.ResolveBoneMaskWeights(skel, mask);
        var rows = new List<AnimMaskBoneWeightRow>(skel.Bones.Count);
        for (int i = 0; i < skel.Bones.Count; ++i)
        {
            int depth = 0, cur = skel.Bones[i].ParentIndex;
            while (cur >= 0 && cur < skel.Bones.Count && depth < skel.Bones.Count) { depth++; cur = skel.Bones[cur].ParentIndex; }
            rows.Add(new AnimMaskBoneWeightRow(i, skel.Bones[i].Name, skel.Bones[i].ParentIndex, depth, weights[i]));
        }
        return rows;
    }

    public void SetPoseEvaluator(IAnimPoseEvaluator? evaluator)
    {
        _poseEvaluator = evaluator;
        RefreshPreviewSourceKind();
        StateChanged?.Invoke();
    }

    public AnimSocketPreviewPose? PreviewSocketPose(string socketId, float entityX = 0.0f, float entityY = 0.0f, float entityZ = 0.0f)
    {
        if (_cachedDoc is null) return null;
        AnimBoneSocketDoc? sock = _cachedDoc.Sockets.Find(s => string.Equals(s.Id, socketId, StringComparison.Ordinal) || string.Equals(s.Name, socketId, StringComparison.Ordinal));
        if (sock is null) return null;

        float[] entityWorld = AnimPoseMath.TranslationMat4(entityX, entityY, entityZ);
        AnimJointTrs localOff = AnimJointTrs.FromArrays(sock.LocalPosition, sock.LocalRotationXyzw, sock.LocalScale);
        float[] worldMat;
        if (ActiveSkeleton is { Bones.Count: > 0 } skel)
        {
            int bIdx = skel.Bones.FindIndex(b => string.Equals(b.Name, sock.BoneName, StringComparison.Ordinal));
            if (bIdx >= 0)
            {
                float[][] globals = TryEvaluateCurrentLiveBoneGlobals(skel) ?? AnimPoseMath.ComputeBindBoneGlobalMatrices(skel);
                worldMat = AnimPoseMath.EvaluateSocketWorldMatrix(entityWorld, globals, bIdx, localOff);
            }
            else
            {
                worldMat = AnimPoseMath.MulMat4(entityWorld, AnimPoseMath.ComposeTrsMat4(localOff));
            }
        }
        else
        {
            worldMat = AnimPoseMath.MulMat4(entityWorld, AnimPoseMath.ComposeTrsMat4(localOff));
        }

        float[] worldPos = { worldMat[12], worldMat[13], worldMat[14] };
        return new AnimSocketPreviewPose(sock.Id, sock.Name, sock.BoneName, worldPos, sock.PreviewPropName);
    }

    // Evaluates current FK skeleton joints & socket world positions for Controller Live Pose PiP (Spec 0297 R1).
    public AnimLivePosePreview? EvaluateLivePosePreview()
    {
        SkeletonDescriptorDoc? skel = ActiveSkeleton;
        if (skel is null || skel.Bones.Count == 0) return null;

        float[][]? liveGlobals = TryEvaluateCurrentLiveBoneGlobals(skel);
        bool isLive = liveGlobals is not null;
        float[][] globals = liveGlobals ?? AnimPoseMath.ComputeBindBoneGlobalMatrices(skel);

        int n = skel.Bones.Count;
        var jointPos = new float[n][];
        var jointParents = new int[n];
        for (int j = 0; j < n; ++j)
        {
            float[] m = j < globals.Length ? globals[j] : AnimPoseMath.IdentityMat4();
            jointPos[j] = new[] { m[12], m[13], m[14] };
            jointParents[j] = skel.Bones[j].ParentIndex;
        }

        var sockets = new List<AnimSocketPreviewPose>();
        if (_cachedDoc is not null)
        {
            foreach (AnimBoneSocketDoc sk in _cachedDoc.Sockets)
            {
                int boneIdx = skel.Bones.FindIndex(b => string.Equals(b.Name, sk.BoneName, StringComparison.Ordinal));
                if (boneIdx < 0 || boneIdx >= globals.Length) continue;
                AnimJointTrs offset = AnimJointTrs.FromArrays(sk.LocalPosition, sk.LocalRotationXyzw, sk.LocalScale);
                float[] worldMat = AnimPoseMath.MulMat4(globals[boneIdx], AnimPoseMath.ComposeTrsMat4(in offset));
                sockets.Add(new AnimSocketPreviewPose(sk.Id, sk.Name, sk.BoneName,
                    new[] { worldMat[12], worldMat[13], worldMat[14] }, sk.PreviewPropName));
            }
        }
        return new AnimLivePosePreview(jointPos, jointParents, sockets, isLive);
    }

    private float[][]? TryEvaluateCurrentLiveBoneGlobals(SkeletonDescriptorDoc skel)
    {
        if (_poseEvaluator is null || _lastSimSnapshot is null || _cachedDoc is null) return null;
        AnimSimTickSnapshot snap = _lastSimSnapshot;
        AnimStateDoc? st = _cachedDoc.States.Find(s => string.Equals(s.Id, snap.ActiveStateId, StringComparison.Ordinal));
        bool loop = st?.Loop ?? true;
        var baseSamples = new List<AnimPoseEvalSample>();
        if (snap.BlendWeights is { Count: > 0 })
        {
            foreach (AnimSimBlendWeight bw in snap.BlendWeights)
                if (bw.Weight > 1e-6f) baseSamples.Add(new AnimPoseEvalSample(bw.ClipId, bw.ClipName, bw.SampleTimeSeconds, bw.Weight, loop));
        }
        if (baseSamples.Count == 0) return null;

        AnimPoseEvalSample? ovSample = null;
        float ovWeight = 0f;
        float[]? maskWeights = null;
        if (snap.OverlaySlot is { Weight: > 1e-6f } ov && !string.IsNullOrEmpty(ov.ClipName))
        {
            ovSample = new AnimPoseEvalSample(ov.ClipName, ov.ClipName, ov.TimeSeconds, 1.0f, false);
            ovWeight = ov.Weight;
            if (_cachedDoc.BoneMasks.Count > 0)
            {
                AnimBoneMaskDoc mask = _cachedDoc.BoneMasks.Find(m => string.Equals(m.Id, _cachedDoc.OverlaySlot?.MaskId, StringComparison.Ordinal))
                    ?? _cachedDoc.BoneMasks[0];
                maskWeights = AnimationControllerCompiler.ResolveBoneMaskWeights(skel, mask);
            }
        }
        return _poseEvaluator.TryEvaluateTick(skel, baseSamples, ovSample, maskWeights, ovWeight, out _, out AnimEvaluatedPose finalPose, out _)
            ? finalPose.GlobalMatrices
            : null;
    }

    public AnimSimOverlaySlotStatus? SimOverlayStatus => _sim?.OverlayStatus;

    public bool TriggerSimOverlaySlot(string clipName, float blendIn = -1.0f, float blendOut = -1.0f, int priority = 0)
    {
        EnsureSim();
        if (_sim is null) return false;
        bool ok = _sim.TryPlayOverlaySlot(clipName, blendIn, blendOut, priority, out _, out _);
        if (ok) StateChanged?.Invoke();
        return ok;
    }

    public bool CancelSimOverlaySlot(float blendOut = 0.0f)
    {
        EnsureSim();
        if (_sim is null) return false;
        bool ok = _sim.CancelOverlaySlot(blendOut);
        if (ok) StateChanged?.Invoke();
        return ok;
    }

    public AnimSimLayerAuditReport RunLayerAndSocketAudit(AnimationInputScript script)
    {
        if (_cachedDoc is null)
            return new AnimSimLayerAuditReport { Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, Message: "No controller document open.") } };
        return AnimationControllerSimulator.AuditLayerAndSockets(
            _cachedDoc, script, ActiveSkeleton, null, _libraries,
            clipMetadata: _clipMetadata.Count > 0 ? _clipMetadata : null,
            poseEvaluator: _poseEvaluator);
    }

    private SkeletonDescriptorDoc? ActiveSkeleton
    {
        get
        {
            string sig = _cachedDoc?.SkeletonSignature ?? string.Empty;
            if (!string.IsNullOrEmpty(sig))
                return _libraries.FirstOrDefault(l => l.Skeleton.Bones.Count > 0 && string.Equals(l.Skeleton.Signature, sig, StringComparison.Ordinal))?.Skeleton;
            return _libraries.FirstOrDefault(l => l.Skeleton.Bones.Count > 0)?.Skeleton;
        }
    }

    public void SelectState(string? stateId)
    {
        SelectedStateId = stateId;
        SelectedTransitionId = null;
        StateChanged?.Invoke();
    }

    public void SelectTransition(string? transitionId)
    {
        SelectedTransitionId = transitionId;
        StateChanged?.Invoke();
    }

    public (float X, float Y) GetNodePosition(string stateId)
    {
        if (_activeDrag is not null && string.Equals(_activeDrag.StateId, stateId, StringComparison.Ordinal))
            return (_activeDrag.PreviewX, _activeDrag.PreviewY);
        AnimationControllerDocument? viewDoc = ActiveViewDocument;
        if (viewDoc is null) return (120f, 120f);
        AnimNodeLayout? layout = viewDoc.Layout.Find(l => string.Equals(l.StateId, stateId, StringComparison.Ordinal));
        if (layout is not null) return (layout.X, layout.Y);
        int idx = viewDoc.States.FindIndex(s => string.Equals(s.Id, stateId, StringComparison.Ordinal));
        if (idx < 0) idx = 0;
        return (100f + (idx % 4) * 220f, 100f + (idx / 4) * 140f);
    }

    public IReadOnlyList<(AnimTransitionDoc Transition, int DefinitionIndex, bool IsAnyState)> GetOrderedTransitions(string stateId) =>
        ActiveViewDocument is not { } viewDoc
            ? Array.Empty<(AnimTransitionDoc, int, bool)>()
            : AnimationControllerCompiler.GetOrderedTransitionsForState(viewDoc, stateId);

    private AnimationControllerDocument? ActiveViewDocument =>
        _mode == AnimationEditorMode.PlaytestObserve && _observedDocument is not null ? _observedDocument : _cachedDoc;

    // Creates a new state from a library clip and auto-places ONLY the new node, preserving all existing positions.
    public AnimCommitResult AddStateFromClip(AnimationLibraryClipDoc clip, string? stateName = null, bool loop = true, float speed = 1.0f)
    {
        if (_cachedDoc is null) return FailNoDoc();
        string baseName = string.IsNullOrWhiteSpace(stateName) ? clip.Name : stateName;
        string name = UniqueName(baseName, _cachedDoc.States.Select(static s => s.Name));
        string id = UniqueId("st_" + SanitizeId(name), _cachedDoc.States.Select(static s => s.Id));
        var (nx, ny) = ComputeFreeSlot(_cachedDoc);
        var state = new AnimStateDoc { Id = id, Name = name, ClipId = clip.ClipId, ClipRef = clip.Name, Loop = loop, Speed = speed };
        AnimCommitResult res = CommitHuman($"Add state {name}",
            AnimOperation.AddState(state),
            AnimOperation.SetNodeLayout(id, nx, ny));
        if (res.Ok) SelectedStateId = id;
        return res;
    }

    public AnimCommitResult AddState(AnimStateDoc state, float? x = null, float? y = null)
    {
        if (_cachedDoc is null) return FailNoDoc();
        var (nx, ny) = (x.HasValue && y.HasValue) ? (x.Value, y.Value) : ComputeFreeSlot(_cachedDoc);
        AnimCommitResult res = CommitHuman($"Add state {state.Name}",
            AnimOperation.AddState(state),
            AnimOperation.SetNodeLayout(state.Id, nx, ny));
        if (res.Ok) SelectedStateId = state.Id;
        return res;
    }

    public AnimCommitResult RemoveState(string stateId)
    {
        if (_cachedDoc is null) return FailNoDoc();
        var ops = new List<AnimOperation>();
        foreach (AnimTransitionDoc t in _cachedDoc.Transitions)
        {
            if (string.Equals(t.FromStateId, stateId, StringComparison.Ordinal) ||
                string.Equals(t.ToStateId, stateId, StringComparison.Ordinal))
            {
                ops.Add(AnimOperation.RemoveTransition(t.Id));
            }
        }
        ops.Add(AnimOperation.RemoveState(stateId));
        AnimCommitResult res = CommitHuman($"Remove state {stateId}", ops.ToArray());
        if (res.Ok && string.Equals(SelectedStateId, stateId, StringComparison.Ordinal))
            SelectedStateId = _cachedDoc?.DefaultStateId;
        return res;
    }

    public AnimCommitResult SetDefaultState(string stateId) =>
        CommitHuman($"Set default state {stateId}", AnimOperation.SetDefaultState(stateId));

    public AnimCommitResult SetStateField(string stateId, string field, string value) =>
        CommitHuman($"Set {stateId}.{field}", AnimOperation.SetStateField(stateId, field, value));

    public AnimCommitResult AddParameter(AnimParameterDoc param) =>
        CommitHuman($"Add parameter {param.Name}", AnimOperation.AddParameter(param));

    public AnimCommitResult RemoveParameter(string paramId) =>
        CommitHuman($"Remove parameter {paramId}", AnimOperation.RemoveParameter(paramId));

    public AnimCommitResult AddTransition(AnimTransitionDoc transition)
    {
        AnimCommitResult res = CommitHuman($"Add transition {transition.Id}", AnimOperation.AddTransition(transition));
        if (res.Ok) SelectedTransitionId = transition.Id;
        return res;
    }

    public AnimCommitResult RemoveTransition(string transitionId)
    {
        AnimCommitResult res = CommitHuman($"Remove transition {transitionId}", AnimOperation.RemoveTransition(transitionId));
        if (res.Ok && string.Equals(SelectedTransitionId, transitionId, StringComparison.Ordinal))
            SelectedTransitionId = null;
        return res;
    }

    public AnimCommitResult SetTransitionField(string transitionId, string field, string value) =>
        CommitHuman($"Set {transitionId}.{field}", AnimOperation.SetTransitionField(transitionId, field, value));

    public AnimCommitResult SetTransitionConditions(string transitionId, IReadOnlyList<AnimConditionDoc> conditions) =>
        CommitHuman($"Set {transitionId}.conditions", AnimOperation.SetTransitionField(
            transitionId, "conditions", JsonSerializer.Serialize(conditions, AnimationControllerDocument.JsonOptions)));

    public AnimCommitResult CreateBoneMask(string name, string rootBone, float defaultWeight = 1.0f)
    {
        if (_cachedDoc is null) return FailNoDoc();
        string id = UniqueId("mask_" + SanitizeId(name), _cachedDoc.BoneMasks.Select(static m => m.Id));
        return CommitHuman($"Create bone mask {name}", AnimOperation.SetBoneMask(new AnimBoneMaskDoc
        {
            Id = id, Name = name, RootBone = rootBone, IncludeSubtree = true, DefaultWeight = Math.Clamp(defaultWeight, 0.0f, 1.0f),
        }));
    }

    public AnimCommitResult SetBoneMaskWeight(string maskId, string boneName, float weight) =>
        ToggleBoneMaskWeight(maskId, boneName, Math.Clamp(weight, 0.0f, 1.0f));

    public AnimCommitResult CreateSocket(
        string name,
        string boneName,
        float[]? localPosition = null,
        float[]? localRotationXyzw = null,
        string previewPropName = "")
    {
        if (_cachedDoc is null) return FailNoDoc();
        string id = UniqueId("sock_" + SanitizeId(name), _cachedDoc.Sockets.Select(static s => s.Id));
        return CommitHuman($"Create socket {name}", AnimOperation.SetSocket(new AnimBoneSocketDoc
        {
            Id = id,
            Name = name,
            BoneName = boneName,
            LocalPosition = localPosition is { Length: >= 3 } ? new[] { localPosition[0], localPosition[1], localPosition[2] } : new[] { 0.0f, 0.0f, 0.0f },
            LocalRotationXyzw = localRotationXyzw is { Length: >= 4 } ? new[] { localRotationXyzw[0], localRotationXyzw[1], localRotationXyzw[2], localRotationXyzw[3] } : new[] { 0.0f, 0.0f, 0.0f, 1.0f },
            LocalScale = new[] { 1.0f, 1.0f, 1.0f },
            PreviewPropName = previewPropName,
        }));
    }

    public AnimCommitResult SetLock(AnimLockEntry entry, bool unlock = false) =>
        CommitHuman(unlock ? $"Unlock {entry.TargetId}" : $"Lock {entry.TargetId}", AnimOperation.SetLock(entry, unlock));

    // 1-drag = 1-undo layout transaction; semantic hash stays strictly invariant.
    public bool BeginNodeDrag(string stateId)
    {
        if (_mode == AnimationEditorMode.PlaytestObserve) return false;
        if (_cachedDoc is null || !_cachedDoc.States.Any(s => string.Equals(s.Id, stateId, StringComparison.Ordinal)))
            return false;
        var (x, y) = GetNodePosition(stateId);
        _activeDrag = new AnimNodeDragState(stateId, x, y, x, y);
        SelectedStateId = stateId;
        StateChanged?.Invoke();
        return true;
    }

    public void UpdateNodeDrag(float x, float y)
    {
        if (_mode == AnimationEditorMode.PlaytestObserve) return;
        if (_activeDrag is null || !float.IsFinite(x) || !float.IsFinite(y)) return;
        _activeDrag = _activeDrag with { PreviewX = x, PreviewY = y };
        StateChanged?.Invoke();
    }

    public AnimCommitResult? CommitNodeDrag()
    {
        if (_mode == AnimationEditorMode.PlaytestObserve)
        {
            _activeDrag = null;
            return FailPlaytestReadOnly();
        }
        if (_activeDrag is null) return null;
        AnimNodeDragState drag = _activeDrag;
        _activeDrag = null;
        if (MathF.Abs(drag.PreviewX - drag.OriginalX) < 1e-4f && MathF.Abs(drag.PreviewY - drag.OriginalY) < 1e-4f)
        {
            StateChanged?.Invoke();
            return null;
        }
        return CommitHuman($"Move node {drag.StateId}", AnimOperation.SetNodeLayout(drag.StateId, drag.PreviewX, drag.PreviewY));
    }

    public void CancelNodeDrag()
    {
        if (_activeDrag is null) return;
        _activeDrag = null;
        StateChanged?.Invoke();
    }

    public AnimCommitResult Undo(ulong? targetRevision = null, AnimActorKind? actorFilter = null)
    {
        if (_mode == AnimationEditorMode.PlaytestObserve) return FailPlaytestReadOnly();
        if (_activeDocId is null || _cachedDoc is null) return FailNoDoc();
        AnimCommitResult res = RunSession(s => s.Undo(new AnimUndoRequest
        {
            DocumentId = _activeDocId,
            ExpectedRevision = _cachedDoc.Revision,
            RequestId = NextRequestId("undo"),
            Actor = AnimActorKind.Human,
            TargetRevision = targetRevision,
            ActorFilter = actorFilter,
        }));
        LastCommitResult = res;
        RefreshFromSession();
        return res;
    }

    public AnimCommitResult Redo(ulong? targetRevision = null, AnimActorKind? actorFilter = null)
    {
        if (_mode == AnimationEditorMode.PlaytestObserve) return FailPlaytestReadOnly();
        if (_activeDocId is null || _cachedDoc is null) return FailNoDoc();
        AnimCommitResult res = RunSession(s => s.Redo(new AnimUndoRequest
        {
            DocumentId = _activeDocId,
            ExpectedRevision = _cachedDoc.Revision,
            RequestId = NextRequestId("redo"),
            Actor = AnimActorKind.Human,
            TargetRevision = targetRevision,
            ActorFilter = actorFilter,
        }));
        LastCommitResult = res;
        RefreshFromSession();
        return res;
    }

    public AnimSaveResult Save(string? path = null, bool forceOverwrite = false)
    {
        if (_activeDocId is null)
        {
            var noDoc = new AnimSaveResult { Ok = false, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, Message: "No controller document open.") } };
            LastSaveResult = noDoc;
            StateChanged?.Invoke();
            return noDoc;
        }
        AnimSaveResult res = RunSession(s => s.Save(_activeDocId, path, forceOverwrite));
        LastSaveResult = res;
        if (res.Ok) _lastSavedRevision = res.SavedRevision;
        StateChanged?.Invoke();
        return res;
    }

    // Prompts Save-As when the active draft has no backing FilePath yet, surfacing diagnostics on failure (E01).
    public AnimSaveResult SaveOrSaveAs(Func<string?>? resolveSaveAsPath = null, bool forceOverwrite = false)
    {
        if (_activeDocId is null) return Save(null, forceOverwrite);
        string? existingPath = FilePath;
        if (!string.IsNullOrWhiteSpace(existingPath)) return Save(null, forceOverwrite);
        string? chosen = resolveSaveAsPath?.Invoke();
        if (string.IsNullOrWhiteSpace(chosen))
        {
            var err = new AnimSaveResult
            {
                Ok = false,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.IoError, _activeDocId, "path", Message: "Save path is required.") },
            };
            LastSaveResult = err;
            StateChanged?.Invoke();
            return err;
        }
        return Save(chosen, forceOverwrite);
    }

    // Protects unsaved drafts before template rebuild, switch, or close with Save / Discard / Cancel semantics (E01 / E02).
    public bool TryExecuteWithDirtyGuard(
        Func<AnimDirtyDraftAction> resolveDirtyDraft,
        Func<string?>? resolveSaveAsPath,
        Action applyReplacement,
        out AnimSaveResult? saveFailure)
    {
        saveFailure = null;
        if (_mode == AnimationEditorMode.PlaytestObserve)
        {
            FailPlaytestReadOnly();
            return false;
        }
        if (HasUnsavedChanges)
        {
            AnimDirtyDraftAction choice = resolveDirtyDraft();
            if (choice == AnimDirtyDraftAction.Cancel) return false;
            if (choice == AnimDirtyDraftAction.SaveAndContinue)
            {
                AnimSaveResult sr = SaveOrSaveAs(resolveSaveAsPath);
                if (!sr.Ok)
                {
                    saveFailure = sr;
                    return false;
                }
            }
        }
        applyReplacement();
        return true;
    }

    public AnimationCompileResult Compile(AnimatorOverrideMapDocument? overrideMap = null)
    {
        if (_cachedDoc is null)
        {
            _lastCompile = new AnimationCompileResult
            {
                Errors = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, Message: "No controller document open.") },
            };
        }
        else
        {
            _lastCompile = AnimationControllerCompiler.Compile(_cachedDoc, _libraries.Count > 0 ? _libraries : null, overrideMap, _clipMetadata);
        }
        StateChanged?.Invoke();
        return _lastCompile;
    }

    public void ResetSimulation()
    {
        RecompileAndResetSimIfNeeded(resetSim: true);
        StateChanged?.Invoke();
    }

    public bool SetSimBool(string name, bool value)
    {
        EnsureSim();
        bool ok = _sim?.SetBool(name, value) ?? false;
        if (ok) StateChanged?.Invoke();
        return ok;
    }

    public bool SetSimInt(string name, int value)
    {
        EnsureSim();
        bool ok = _sim?.SetInt(name, value) ?? false;
        if (ok) StateChanged?.Invoke();
        return ok;
    }

    public bool SetSimFloat(string name, float value)
    {
        EnsureSim();
        bool ok = _sim?.SetFloat(name, value) ?? false;
        if (ok) StateChanged?.Invoke();
        return ok;
    }

    public bool FireSimTrigger(string name)
    {
        EnsureSim();
        bool ok = _sim?.SetTrigger(name) ?? false;
        if (ok) StateChanged?.Invoke();
        return ok;
    }

    public AnimSimTickSnapshot? StepSimulation(float dt = 1.0f / 60.0f)
    {
        if (_mode == AnimationEditorMode.PlaytestObserve) return null;
        _mode = AnimationEditorMode.Simulate;
        EnsureSim();
        if (_sim is null) return null;
        _lastSimSnapshot = _sim.Step(dt);
        StateChanged?.Invoke();
        return _lastSimSnapshot;
    }

    // Spec 0285 A6 R3 + Spec 0305 R4: strict read-only Playtest observation mode with provenance-matched report guard.
    public bool EnterPlaytestObservation(AnimVerificationReport report, string? cameraState = null)
    {
        if (report is null) return false;
        if (_mode != AnimationEditorMode.PlaytestObserve)
        {
            _prePlaytestSelectedStateId = SelectedStateId;
            _prePlaytestSelectedTransitionId = SelectedTransitionId;
            _prePlaytestCameraState = _savedCameraState;
        }
        if (cameraState is not null) _savedCameraState = cameraState;
        _activeDrag = null;

        EvaluateReportProvenance(report, out _reportMatchStatus, out _reportMismatchSummary);
        _isHistoricalReadOnlyReport = _reportMatchStatus != AnimDebugReportMatchStatus.Matched;
        if (_isHistoricalReadOnlyReport)
        {
            _observedDocument = null;
            _observedRevision = 0UL;
            _observedSemanticHash = report.Characters.FirstOrDefault()?.ControllerSemanticHash ?? string.Empty;
            _lastJumpTarget = null;
        }
        else
        {
            _observedDocument = _cachedDoc?.Clone();
            _observedRevision = _cachedDoc?.Revision ?? 0UL;
            _observedSemanticHash = _cachedDoc?.ComputeSemanticHash() ?? string.Empty;
        }

        _activeReport = report;
        _mode = AnimationEditorMode.PlaytestObserve;
        _allPlaytestTicks = report.RecordedTicks;
        _selectedPlaytestEntity = _allPlaytestTicks.FirstOrDefault()?.EntityGuid;
        RebuildFilteredPlaytestTicks();
        _playtestCursor = _filteredPlaytestTicks.Count > 0 ? 0 : -1;
        StateChanged?.Invoke();
        return true;
    }

    public bool EnterPlaytestObservationJson(string reportJson, string? cameraState = null) =>
        EnterPlaytestObservation(AnimVerificationReport.Deserialize(reportJson), cameraState);

    // Spec 0289 R2 (E03) + Spec 0305 R4: import verification report; auto-jump only when provenance matches open controller.
    public bool ImportVerificationReport(AnimVerificationReport report, string? cameraState = null)
    {
        if (!EnterPlaytestObservation(report, cameraState)) return false;
        if (_isHistoricalReadOnlyReport)
        {
            return true;
        }
        if (report.JumpTargets.Count > 0)
        {
            JumpToReportTarget(report.JumpTargets[0]);
        }
        else if (report.Characters.FirstOrDefault(static c => !c.Ok) is { } failedChar &&
                 !string.IsNullOrWhiteSpace(failedChar.EntityGuid))
        {
            SelectPlaytestEntity(failedChar.EntityGuid);
        }
        return true;
    }

    private void EvaluateReportProvenance(
        AnimVerificationReport report,
        out AnimDebugReportMatchStatus status,
        out string summary)
    {
        status = AnimDebugReportMatchStatus.Matched;
        summary = string.Empty;

        if (_cachedDoc is null)
        {
            if (report.Characters.Count > 0)
            {
                status = AnimDebugReportMatchStatus.DocumentMismatch;
                summary = "No controller document is open; viewing imported report in read-only historical mode.";
            }
            return;
        }

        if (report.Characters.Count == 0) return;

        AnimBatchCharacterVerification? matchedChar = report.Characters.FirstOrDefault(c =>
            string.Equals(c.ControllerId, _cachedDoc.DocumentId, StringComparison.Ordinal));
        if (matchedChar is null)
        {
            string repIds = string.Join(", ", report.Characters.Select(static c => c.ControllerId).Distinct(StringComparer.Ordinal));
            status = AnimDebugReportMatchStatus.DocumentMismatch;
            summary = $"Imported report belongs to controller [{repIds}], not open controller '{_cachedDoc.DocumentId}'. Opened as read-only historical report.";
            return;
        }

        string currentHash = _cachedDoc.ComputeSemanticHash();
        if (!string.IsNullOrEmpty(matchedChar.ControllerSemanticHash) &&
            !string.Equals(matchedChar.ControllerSemanticHash, currentHash, StringComparison.Ordinal))
        {
            string repShort = matchedChar.ControllerSemanticHash[..Math.Min(12, matchedChar.ControllerSemanticHash.Length)];
            string curShort = currentHash[..Math.Min(12, currentHash.Length)];
            status = AnimDebugReportMatchStatus.VersionMismatch;
            summary = $"Imported report semantic hash ({repShort}) differs from open controller '{_cachedDoc.DocumentId}' ({curShort}). Opened as read-only historical report.";
            return;
        }

        if (!string.IsNullOrEmpty(matchedChar.DependencyDigest))
        {
            string currentDep = AnimationControllerCompiler.ComputeControllerDependencyDigest(_cachedDoc, _libraries, null, _clipMetadata);
            if (!string.IsNullOrEmpty(currentDep) &&
                !string.Equals(matchedChar.DependencyDigest, currentDep, StringComparison.Ordinal))
            {
                string repShort = matchedChar.DependencyDigest[..Math.Min(12, matchedChar.DependencyDigest.Length)];
                string curShort = currentDep[..Math.Min(12, currentDep.Length)];
                status = AnimDebugReportMatchStatus.DependencyMismatch;
                summary = $"Imported report dependency digest ({repShort}) differs from current libraries/clip metadata ({curShort}). Opened as read-only historical report.";
            }
        }
    }

    public bool ImportVerificationReportFile(string reportFilePath, string? cameraState = null)
    {
        if (string.IsNullOrWhiteSpace(reportFilePath) || !File.Exists(reportFilePath))
        {
            LastCommitResult = new AnimCommitResult
            {
                Ok = false, Revision = Revision,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.IoError, Message: $"Verification report not found: '{reportFilePath}'.") },
            };
            StateChanged?.Invoke();
            return false;
        }
        try
        {
            AnimVerificationReport report = AnimVerificationReport.Deserialize(File.ReadAllText(reportFilePath, Encoding.UTF8));
            return ImportVerificationReport(report, cameraState);
        }
        catch (Exception ex)
        {
            LastCommitResult = new AnimCommitResult
            {
                Ok = false, Revision = Revision,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.ValidationFailed, Message: $"Failed to parse verification report: {ex.Message}") },
            };
            StateChanged?.Invoke();
            return false;
        }
    }

    public AnimVerificationReport? RunLocalVerification(
        AnimationInputScript? script = null,
        string? expectedFinalState = null,
        ulong tickCount = 30UL,
        bool? allowUnmeasuredPose = null)
    {
        if (_cachedDoc is null) return null;
        AnimationInputScript activeScript = script ?? new AnimationInputScript
        {
            ScriptId = $"{_cachedDoc.DocumentId}_verify",
            FixedDeltaSeconds = 1.0f / 60.0f,
            TickCount = tickCount > 0UL ? tickCount : 30UL,
        };
        AnimVerificationReport report = AnimationBatchVerifier.Run(
            new[] { _cachedDoc },
            _libraries,
            activeScript,
            clipMetadata: _clipMetadata,
            options: new AnimBatchVerifyOptions(
                ExpectedFinalState: expectedFinalState,
                PoseEvaluator: _poseEvaluator,
                AllowUnmeasuredPose: allowUnmeasuredPose ?? (_poseEvaluator is null)));
        ImportVerificationReport(report);
        return report;
    }

    public void ExitPlaytestObservation()
    {
        if (_mode != AnimationEditorMode.PlaytestObserve) return;
        _mode = AnimationEditorMode.Edit;
        _observedDocument = null;
        _observedRevision = 0UL;
        _observedSemanticHash = string.Empty;
        _activeReport = null;
        _reportMatchStatus = AnimDebugReportMatchStatus.Matched;
        _reportMismatchSummary = string.Empty;
        _isHistoricalReadOnlyReport = false;
        _lastJumpTarget = null;
        SelectedStateId = _prePlaytestSelectedStateId;
        SelectedTransitionId = _prePlaytestSelectedTransitionId;
        _savedCameraState = _prePlaytestCameraState;
        _allPlaytestTicks = Array.Empty<AnimVerificationPlaytestTick>();
        _filteredPlaytestTicks.Clear();
        _playtestCursor = -1;
        _selectedPlaytestEntity = null;
        StateChanged?.Invoke();
    }

    public bool SelectPlaytestEntity(string? entityGuid)
    {
        if (_mode != AnimationEditorMode.PlaytestObserve) return false;
        _selectedPlaytestEntity = entityGuid;
        RebuildFilteredPlaytestTicks();
        _playtestCursor = _filteredPlaytestTicks.Count > 0 ? 0 : -1;
        StateChanged?.Invoke();
        return true;
    }

    public AnimVerificationPlaytestTick? ScrubPlaytestTick(int index)
    {
        if (_mode != AnimationEditorMode.PlaytestObserve || _filteredPlaytestTicks.Count == 0) return null;
        _playtestCursor = Math.Clamp(index, 0, _filteredPlaytestTicks.Count - 1);
        AnimVerificationPlaytestTick cur = _filteredPlaytestTicks[_playtestCursor];
        if (!_isHistoricalReadOnlyReport && !string.IsNullOrEmpty(cur.ActiveStateId))
            SelectedStateId = cur.ActiveStateId;
        StateChanged?.Invoke();
        return cur;
    }

    public AnimSimEdgeEval? ExplainTransitionAtCurrentTick(string transitionId)
    {
        if (string.IsNullOrWhiteSpace(transitionId)) return null;
        IReadOnlyList<AnimSimEdgeEval>? edges = _mode == AnimationEditorMode.PlaytestObserve
            ? CurrentPlaytestTick?.EvaluatedEdges
            : _lastSimSnapshot?.EvaluatedEdges;
        if (edges is null) return null;
        for (int i = 0; i < edges.Count; ++i)
            if (string.Equals(edges[i].TransitionId, transitionId, StringComparison.Ordinal)) return edges[i];
        return null;
    }

    public bool JumpToReportTarget(AnimReportJumpTarget target)
    {
        if (_isHistoricalReadOnlyReport) return false;
        AnimationControllerDocument? viewDoc = ActiveViewDocument;
        if (target is null || viewDoc is null) return false;
        _lastJumpTarget = target;
        bool matched = false;
        if (!string.IsNullOrWhiteSpace(target.TransitionId) &&
            viewDoc.Transitions.Any(t => string.Equals(t.Id, target.TransitionId, StringComparison.Ordinal)))
        {
            SelectedTransitionId = target.TransitionId;
            matched = true;
        }
        else if (!string.IsNullOrWhiteSpace(target.ObjectId))
        {
            if (viewDoc.Transitions.Any(t => string.Equals(t.Id, target.ObjectId, StringComparison.Ordinal)))
            {
                SelectedTransitionId = target.ObjectId;
                matched = true;
            }
            else if (viewDoc.States.Any(s => string.Equals(s.Id, target.ObjectId, StringComparison.Ordinal)))
            {
                SelectedStateId = target.ObjectId;
                SelectedTransitionId = null;
                matched = true;
            }
            else if (viewDoc.BoneMasks.Any(m => string.Equals(m.Id, target.ObjectId, StringComparison.Ordinal)) ||
                     viewDoc.Sockets.Any(sk => string.Equals(sk.Id, target.ObjectId, StringComparison.Ordinal)))
            {
                matched = true;
            }
        }
        if (!string.IsNullOrWhiteSpace(target.EntityGuid) && _allPlaytestTicks.Count > 0)
        {
            _selectedPlaytestEntity = target.EntityGuid;
            RebuildFilteredPlaytestTicks();
            matched = true;
        }
        if (target.Tick.HasValue && _filteredPlaytestTicks.Count > 0)
        {
            int idx = _filteredPlaytestTicks.FindIndex(t => t.Tick == target.Tick.Value);
            if (idx >= 0)
            {
                _playtestCursor = idx;
                if (!string.IsNullOrEmpty(_filteredPlaytestTicks[idx].ActiveStateId))
                    SelectedStateId = _filteredPlaytestTicks[idx].ActiveStateId;
                matched = true;
            }
        }
        StateChanged?.Invoke();
        return matched;
    }

    public bool JumpToDiagnostic(AnimDiagnostic diag)
    {
        if (diag is null) return false;
        return JumpToReportTarget(new AnimReportJumpTarget(
            _activeDocId ?? string.Empty,
            diag.ObjectId ?? string.Empty,
            diag.Tick,
            Reason: diag.Message));
    }

    // Recovers after an external preview-process exit by bumping session ID and rebuilding preview state without losing unsaved edits.
    public ulong RecoverPreviewSession()
    {
        _previewSessionId++;
        _activeDrag = null;
        RecompileAndResetSimIfNeeded(resetSim: true);
        StateChanged?.Invoke();
        return _previewSessionId;
    }

    private void RebuildFilteredPlaytestTicks()
    {
        _filteredPlaytestTicks.Clear();
        foreach (AnimVerificationPlaytestTick t in _allPlaytestTicks)
        {
            if (string.IsNullOrEmpty(_selectedPlaytestEntity) ||
                string.Equals(t.EntityGuid, _selectedPlaytestEntity, StringComparison.Ordinal))
            {
                _filteredPlaytestTicks.Add(t);
            }
        }
    }

    public void SyncFromSession() => RefreshFromSession();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_server is not null)
        {
            _server.DocumentChanged -= OnServerDocumentChanged;
            _server.DocumentSaved -= OnServerDocumentSaved;
            _server.ProposalStaged = null;
            _server.Dispose();
            _server = null;
        }
    }

    private AnimCommitResult FailPlaytestReadOnly()
    {
        var ro = new AnimCommitResult
        {
            Ok = false,
            Revision = Revision,
            Diagnostics = new[]
            {
                new AnimDiagnostic(AnimErrorCode.ScopeDenied, _activeDocId ?? string.Empty, "mode",
                    Message: "Playtest observation mode is read-only; exit Playtest before modifying or replacing controller assets."),
            },
        };
        LastCommitResult = ro;
        StateChanged?.Invoke();
        return ro;
    }

    private AnimCommitResult CommitHuman(string summary, params AnimOperation[] ops)
    {
        if (_mode == AnimationEditorMode.PlaytestObserve) return FailPlaytestReadOnly();
        if (_activeDocId is null || _cachedDoc is null) return FailNoDoc();
        AnimCommitResult res = RunSession(s => s.Commit(new AnimCommitRequest
        {
            DocumentId = _activeDocId,
            ExpectedRevision = _cachedDoc.Revision,
            RequestId = NextRequestId("ui"),
            Actor = AnimActorKind.Human,
            Summary = summary,
            Operations = ops,
        }));
        LastCommitResult = res;
        RefreshFromSession();
        return res;
    }

    private void OnServerDocumentChanged(string docId, ulong _)
    {
        if (string.Equals(docId, _activeDocId, StringComparison.Ordinal))
            RefreshFromSession();
    }

    private void OnServerDocumentSaved(string docId, ulong rev, string? _)
    {
        if (string.Equals(docId, _activeDocId, StringComparison.Ordinal))
        {
            _lastSavedRevision = rev;
            StateChanged?.Invoke();
        }
    }

    private void RefreshFromSession(bool resetSim = false)
    {
        string? prevHash = _cachedDoc?.ComputeSemanticHash();
        _cachedDoc = _activeDocId is null ? null : RunSession(s => s.Read(_activeDocId));
        if (_stagedProposal is not null && _cachedDoc is not null &&
            string.Equals(_stagedProposal.DocumentId, _cachedDoc.DocumentId, StringComparison.Ordinal) &&
            _cachedDoc.Revision != _stagedProposal.ExpectedRevision)
        {
            _stagedProposal.IsStale = true;
            _stagedProposal.ConflictSummary = $"Controller advanced from r{_stagedProposal.ExpectedRevision} to r{_cachedDoc.Revision}; re-propose before accepting.";
        }
        bool semanticChanged = !string.Equals(prevHash, _cachedDoc?.ComputeSemanticHash(), StringComparison.Ordinal);
        RecompileAndResetSimIfNeeded(resetSim || semanticChanged);
        RefreshPreviewSourceKind();
        StateChanged?.Invoke();
    }

    private void RecompileAndResetSimIfNeeded(bool resetSim)
    {
        if (_cachedDoc is null)
        {
            _lastCompile = new AnimationCompileResult();
            _sim = null;
            _lastSimSnapshot = null;
            return;
        }
        _lastCompile = AnimationControllerCompiler.Compile(_cachedDoc, _libraries.Count > 0 ? _libraries : null, null, _clipMetadata);
        if (resetSim || _sim is null)
        {
            _sim = _lastCompile.Ok && _lastCompile.Compiled is not null
                ? new AnimationControllerSimInstance(_cachedDoc, _lastCompile.Compiled, null, _libraries)
                : null;
            _lastSimSnapshot = null;
        }
    }

    private void EnsureSim()
    {
        if (_sim is null && _cachedDoc is not null) RecompileAndResetSimIfNeeded(resetSim: true);
    }

    private T RunSession<T>(Func<AnimationAuthoringSession, T> action) =>
        _server is not null ? _server.RunExclusive(action) : action(_session);

    private string NextRequestId(string prefix) =>
        $"{prefix}_{++_reqCounter}_{Guid.NewGuid().ToString("N")[..6]}";

    private static AnimCommitResult FailNoDoc() => new()
    {
        Ok = false,
        Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, Message: "No controller document open.") },
    };

    private static (float X, float Y) ComputeFreeSlot(AnimationControllerDocument doc)
    {
        const float startX = 120f, startY = 140f, stepX = 220f, stepY = 140f;
        for (int row = 0; row < 20; ++row)
        {
            for (int col = 0; col < 5; ++col)
            {
                float cx = startX + col * stepX;
                float cy = startY + row * stepY;
                bool occupied = doc.Layout.Any(l => MathF.Abs(l.X - cx) < 120f && MathF.Abs(l.Y - cy) < 70f);
                if (!occupied) return (cx, cy);
            }
        }
        return (startX + doc.States.Count * 40f, startY + doc.States.Count * 30f);
    }

    private static string UniqueName(string baseName, IEnumerable<string> existing)
    {
        var set = new HashSet<string>(existing, StringComparer.Ordinal);
        if (!set.Contains(baseName)) return baseName;
        for (int i = 2; ; ++i)
        {
            string candidate = $"{baseName}_{i}";
            if (!set.Contains(candidate)) return candidate;
        }
    }

    private static string UniqueId(string baseId, IEnumerable<string> existing)
    {
        var set = new HashSet<string>(existing, StringComparer.Ordinal);
        if (!set.Contains(baseId)) return baseId;
        for (int i = 2; ; ++i)
        {
            string candidate = $"{baseId}_{i}";
            if (!set.Contains(candidate)) return candidate;
        }
    }

    private static string SanitizeId(string s)
    {
        var chars = s.Select(static c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_').ToArray();
        return chars.Length == 0 ? "state" : new string(chars);
    }
}
