using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Atlantis.Animation.Authoring;

namespace Atlantis.Editor.Model.AnimationEditor;

public enum AnimationWorkspaceTab : byte
{
    Clip = 0,
    Controller = 1,
    Debug = 2,
}

public sealed record AnimPreviewSampleEnvelope(
    ulong SessionId,
    ulong DocumentRevision,
    ulong RequestSeq,
    string ClipId,
    string? SliceId,
    float AbsoluteTimeSeconds,
    bool Loop,
    bool BindPose);

public sealed record AnimPreviewSampleResponse(
    ulong SessionId,
    ulong DocumentRevision,
    ulong RequestSeq,
    float SampledTimeSeconds,
    IReadOnlyList<float[]> JointPositions,
    IReadOnlyList<int> JointParents,
    IReadOnlyList<float[]>? RootTrajectory = null);

public sealed record AnimEventDragState(
    string EventId,
    float OriginalTimeSeconds,
    string OriginalTrackName,
    float PreviewTimeSeconds,
    string PreviewTrackName);

public sealed record AnimOpenClipTab(
    string DocumentId,
    string ClipId,
    string DisplayName,
    string? BackingPath,
    ulong Revision,
    bool HasUnsavedChanges,
    bool IsActive);

// Headless, Avalonia-free Animation Editor workspace model for Clip Preview & Event Tracks (Spec 0276 A2 R4 / ADR 0313).
public sealed class AnimationEditorWorkspaceModel
{
    private sealed class TabInfo
    {
        public required string DocumentId { get; init; }
        public ulong LastSavedRevision { get; set; }
    }

    private readonly AnimationClipMetadataSession _session = new();
    private readonly List<AnimationLibraryDocument> _libraries = new();
    private readonly Dictionary<string, TabInfo> _tabs = new(StringComparer.Ordinal);
    private readonly List<string> _tabOrder = new();
    private ulong _reqCounter;
    private ulong _previewReqSeq;
    private ulong _lastAcceptedPreviewSeq;
    private ulong _lastAcceptedPreviewRev;
    private string? _activeDocId;
    private AnimationClipMetadataDocument? _cachedDoc;
    private AnimClipValidationReport _validation = new();
    private AnimClipPreviewFrame? _currentFrame;
    private AnimEventDragState? _activeDrag;

    public AnimationEditorWorkspaceModel(ulong sessionId = 1UL)
    {
        SessionId = sessionId == 0UL ? 1UL : sessionId;
    }

    public event Action? StateChanged;

    public ulong SessionId { get; }
    public AnimationClipMetadataSession Session => _session;
    public AnimationWorkspaceTab ActiveTab { get; set; } = AnimationWorkspaceTab.Clip;
    public IReadOnlyList<AnimationLibraryDocument> Libraries => _libraries;

    public string? DocumentId => _activeDocId;
    public AnimationClipMetadataDocument? Document => _cachedDoc;
    public AnimationClipMetadataDocument? LastGoodDocument => _activeDocId is null ? null : _session.ReadLastGood(_activeDocId);
    public ulong Revision => _cachedDoc?.Revision ?? 0UL;
    public ulong LastGoodRevision => _activeDocId is null ? 0UL : _session.GetLastGoodRevision(_activeDocId);
    public string? BackingPath => _activeDocId is null ? null : _session.GetBackingPath(_activeDocId);
    public bool HasUnsavedChanges => _activeDocId is not null && _tabs.TryGetValue(_activeDocId, out TabInfo? t) && Revision != t.LastSavedRevision;
    public int UndoDepth => _activeDocId is null ? 0 : _session.GetUndoCount(_activeDocId);
    public int RedoDepth => _activeDocId is null ? 0 : _session.GetRedoCount(_activeDocId);
    public AnimClipValidationReport Validation => _validation;
    public IReadOnlyList<AnimDiagnostic> Diagnostics => _validation.AllDiagnostics;

    public bool IsPlaying { get; private set; }
    public bool Loop { get; private set; } = true;
    public float PlaybackSpeed { get; private set; } = 1.0f;
    public bool ShowBindPose { get; private set; }
    public bool ShowSkeletonOverlay { get; private set; } = true;
    public bool ShowRootTrajectory { get; private set; } = true;
    public string? ActiveSliceId { get; private set; }
    public float CurrentTimeSeconds { get; private set; }
    public AnimClipPreviewFrame? CurrentFrame => _currentFrame;
    public AnimEventDragState? ActiveDrag => _activeDrag;

    public string? SelectedObjectId { get; private set; }
    public string? HighlightedField { get; private set; }

    public ulong LastIssuedPreviewSeq => _previewReqSeq;
    public ulong LastAcceptedPreviewSeq => _lastAcceptedPreviewSeq;
    public int DiscardedStaleResponseCount { get; private set; }
    public IReadOnlyList<float[]> LatestJointPositions { get; private set; } = Array.Empty<float[]>();
    public IReadOnlyList<int> LatestJointParents { get; private set; } = Array.Empty<int>();
    public IReadOnlyList<float[]> LatestRootTrajectory { get; private set; } = Array.Empty<float[]>();

    public void AddOrReplaceLibrary(AnimationLibraryDocument library)
    {
        int idx = _libraries.FindIndex(l => string.Equals(l.SourceGuid, library.SourceGuid, StringComparison.Ordinal));
        if (idx >= 0) _libraries[idx] = library.Clone();
        else _libraries.Add(library.Clone());
        StateChanged?.Invoke();
    }

    public CompatibleClipQueryResult QueryCompatibleClips(string targetSkeletonSignature) =>
        AnimationLibraryService.QueryCompatibleClips(_libraries, targetSkeletonSignature);

    public void OpenClipMetadata(AnimationClipMetadataDocument doc, string? filePath = null)
    {
        _session.Open(doc, filePath);
        if (!_tabs.ContainsKey(doc.DocumentId))
        {
            _tabs[doc.DocumentId] = new TabInfo { DocumentId = doc.DocumentId, LastSavedRevision = filePath is not null ? doc.Revision : 0UL };
            _tabOrder.Add(doc.DocumentId);
        }
        ActivateDocument(doc.DocumentId);
    }

    public AnimationClipMetadataDocument OpenClipMetadataFile(string filePath)
    {
        AnimationClipMetadataDocument doc = _session.OpenFile(filePath);
        _tabs[doc.DocumentId] = new TabInfo { DocumentId = doc.DocumentId, LastSavedRevision = doc.Revision };
        if (!_tabOrder.Contains(doc.DocumentId, StringComparer.Ordinal)) _tabOrder.Add(doc.DocumentId);
        ActivateDocument(doc.DocumentId);
        return doc;
    }

    public AnimationClipMetadataDocument OpenFromLibraryClip(AnimationLibraryDocument library, AnimationLibraryClipDoc clip, float previewFps = 30.0f)
    {
        string docId = $"{clip.ClipId}.clipmeta";
        if (_session.Read(docId) is not null)
        {
            ActivateDocument(docId);
            return _cachedDoc!;
        }
        var doc = new AnimationClipMetadataDocument
        {
            DocumentId = docId,
            ClipId = clip.ClipId,
            SourceGuid = library.SourceGuid,
            ClipName = clip.Name,
            SourceDurationSeconds = clip.DurationSeconds,
            PreviewFps = previewFps,
            LoopDefault = clip.LoopDefault,
        };
        OpenClipMetadata(doc);
        return _cachedDoc!;
    }

    public bool ActivateDocument(string documentId)
    {
        AnimationClipMetadataDocument? doc = _session.Read(documentId);
        if (doc is null) return false;
        _activeDocId = documentId;
        _cachedDoc = doc;
        _activeDrag = null;
        ActiveSliceId = null;
        Loop = doc.LoopDefault;
        CurrentTimeSeconds = 0.0f;
        IsPlaying = false;
        RefreshDerivedState(previousTime: null);
        StateChanged?.Invoke();
        return true;
    }

    public IReadOnlyList<AnimOpenClipTab> GetOpenTabs() =>
        _tabOrder.Select(id =>
        {
            AnimationClipMetadataDocument? d = _session.Read(id);
            TabInfo tab = _tabs[id];
            return new AnimOpenClipTab(
                id,
                d?.ClipId ?? string.Empty,
                d?.ClipName ?? id,
                _session.GetBackingPath(id),
                d?.Revision ?? 0UL,
                d is not null && d.Revision != tab.LastSavedRevision,
                string.Equals(id, _activeDocId, StringComparison.Ordinal));
        }).ToArray();

    // --- Transport & Scrubbing (purely isolated preview, zero gameplay side effects) ---

    public void Play() { IsPlaying = true; StateChanged?.Invoke(); }
    public void Pause() { IsPlaying = false; StateChanged?.Invoke(); }
    public void TogglePlay() { IsPlaying = !IsPlaying; StateChanged?.Invoke(); }

    public void SetPlaybackSpeed(float speed)
    {
        if (!float.IsFinite(speed) || speed <= 0.0f) return;
        PlaybackSpeed = speed;
        StateChanged?.Invoke();
    }

    public void SetLoop(bool loop)
    {
        Loop = loop;
        RefreshDerivedState(previousTime: null);
        StateChanged?.Invoke();
    }

    public void SetShowBindPose(bool show) { ShowBindPose = show; StateChanged?.Invoke(); }
    public void SetShowSkeletonOverlay(bool show) { ShowSkeletonOverlay = show; StateChanged?.Invoke(); }
    public void SetShowRootTrajectory(bool show) { ShowRootTrajectory = show; StateChanged?.Invoke(); }

    public void SelectSlice(string? sliceId)
    {
        ActiveSliceId = sliceId;
        if (_cachedDoc is not null && !string.IsNullOrWhiteSpace(sliceId))
        {
            AnimClipSliceDoc? sl = _cachedDoc.Slices.Find(s => string.Equals(s.Id, sliceId, StringComparison.Ordinal));
            if (sl is not null)
            {
                Loop = sl.Loop;
                CurrentTimeSeconds = sl.StartSeconds;
            }
        }
        RefreshDerivedState(previousTime: null);
        StateChanged?.Invoke();
    }

    public void ScrubToSeconds(float timeSeconds)
    {
        if (_cachedDoc is null || !float.IsFinite(timeSeconds)) return;
        IsPlaying = false;
        CurrentTimeSeconds = timeSeconds;
        RefreshDerivedState(previousTime: null);
        StateChanged?.Invoke();
    }

    public void ScrubToNormalized(float normalized)
    {
        if (_cachedDoc is null || !float.IsFinite(normalized)) return;
        (float start, float end) = GetActiveRange();
        ScrubToSeconds(AnimationClipMetadataDocument.NormalizedToSeconds(normalized, start, end));
    }

    public void StepFrame(int deltaFrames)
    {
        if (_cachedDoc is null) return;
        IsPlaying = false;
        float fps = _cachedDoc.PreviewFps > 0.0f ? _cachedDoc.PreviewFps : 30.0f;
        float prev = CurrentTimeSeconds;
        CurrentTimeSeconds += deltaFrames / fps;
        RefreshDerivedState(previousTime: deltaFrames > 0 ? prev : null);
        StateChanged?.Invoke();
    }

    public void AdvancePlayback(float deltaSeconds)
    {
        if (!IsPlaying || _cachedDoc is null || !float.IsFinite(deltaSeconds) || deltaSeconds <= 0.0f) return;
        float prev = CurrentTimeSeconds;
        CurrentTimeSeconds += deltaSeconds * PlaybackSpeed;
        RefreshDerivedState(previousTime: prev);
        if (!Loop && _currentFrame is not null && _currentFrame.Seconds >= _currentFrame.RangeEndSeconds - 1e-5f)
            IsPlaying = false;
        StateChanged?.Invoke();
    }

    // --- Out-of-process preview envelope with stale-response filtering ---

    public AnimPreviewSampleEnvelope? IssuePreviewSampleRequest()
    {
        if (_cachedDoc is null) return null;
        ulong seq = ++_previewReqSeq;
        return new AnimPreviewSampleEnvelope(
            SessionId, _cachedDoc.Revision, seq, _cachedDoc.ClipId, ActiveSliceId,
            _currentFrame?.Seconds ?? CurrentTimeSeconds, Loop, ShowBindPose);
    }

    public bool AcceptPreviewSampleResponse(AnimPreviewSampleResponse response)
    {
        if (response.SessionId != SessionId ||
            response.DocumentRevision < _lastAcceptedPreviewRev ||
            (response.DocumentRevision == _lastAcceptedPreviewRev && response.RequestSeq < _lastAcceptedPreviewSeq))
        {
            ++DiscardedStaleResponseCount;
            return false;
        }
        _lastAcceptedPreviewRev = response.DocumentRevision;
        _lastAcceptedPreviewSeq = response.RequestSeq;
        LatestJointPositions = response.JointPositions;
        LatestJointParents = response.JointParents;
        if (response.RootTrajectory is not null) LatestRootTrajectory = response.RootTrajectory;
        StateChanged?.Invoke();
        return true;
    }

    // --- Authoring operations & 1-drag = 1-undo event gesture ---

    public bool BeginEventDrag(string eventId)
    {
        if (_cachedDoc is null) return false;
        AnimClipEventDoc? ev = _cachedDoc.Events.Find(e => string.Equals(e.Id, eventId, StringComparison.Ordinal));
        if (ev is null) return false;
        _activeDrag = new AnimEventDragState(ev.Id, ev.TimeSeconds, ev.TrackName, ev.TimeSeconds, ev.TrackName);
        SelectedObjectId = ev.Id;
        StateChanged?.Invoke();
        return true;
    }

    public AnimEventDragState? UpdateEventDrag(float candidateTimeSeconds, string? candidateTrack = null)
    {
        if (_activeDrag is null || _cachedDoc is null || !float.IsFinite(candidateTimeSeconds)) return null;
        float clamped = Math.Clamp(candidateTimeSeconds, 0.0f, MathF.Max(0.0f, _cachedDoc.SourceDurationSeconds));
        _activeDrag = _activeDrag with
        {
            PreviewTimeSeconds = clamped,
            PreviewTrackName = string.IsNullOrWhiteSpace(candidateTrack) ? _activeDrag.PreviewTrackName : candidateTrack,
        };
        StateChanged?.Invoke();
        return _activeDrag;
    }

    public AnimCommitResult? CommitEventDrag(AnimActorKind actor = AnimActorKind.Human)
    {
        if (_activeDrag is null || _activeDocId is null) return null;
        AnimEventDragState drag = _activeDrag;
        _activeDrag = null;
        if (MathF.Abs(drag.PreviewTimeSeconds - drag.OriginalTimeSeconds) <= 1e-6f &&
            string.Equals(drag.PreviewTrackName, drag.OriginalTrackName, StringComparison.Ordinal))
        {
            StateChanged?.Invoke();
            return null;
        }
        return CommitOps(new[]
        {
            AnimClipOperation.MoveEvent(drag.EventId, drag.PreviewTimeSeconds, drag.PreviewTrackName,
                drag.OriginalTimeSeconds.ToString(CultureInfo.InvariantCulture)),
        }, actor, $"Move event {drag.EventId}");
    }

    public void CancelEventDrag()
    {
        if (_activeDrag is null) return;
        _activeDrag = null;
        StateChanged?.Invoke();
    }

    public AnimCommitResult AddSlice(AnimClipSliceDoc slice, AnimActorKind actor = AnimActorKind.Human, bool allowInvalidDraft = false) =>
        CommitOps(new[] { AnimClipOperation.AddSlice(slice) }, actor, $"Add slice {slice.Name}", allowInvalidDraft);

    public AnimCommitResult RemoveSlice(string sliceId, AnimActorKind actor = AnimActorKind.Human) =>
        CommitOps(new[] { AnimClipOperation.RemoveSlice(sliceId) }, actor, $"Remove slice {sliceId}");

    public AnimCommitResult AddEvent(AnimClipEventDoc ev, AnimActorKind actor = AnimActorKind.Human, bool allowInvalidDraft = false) =>
        CommitOps(new[] { AnimClipOperation.AddEvent(ev) }, actor, $"Add event {ev.Id}", allowInvalidDraft);

    public AnimCommitResult RemoveEvent(string eventId, AnimActorKind actor = AnimActorKind.Human) =>
        CommitOps(new[] { AnimClipOperation.RemoveEvent(eventId) }, actor, $"Remove event {eventId}");

    public AnimCommitResult SetTrackLocked(string trackName, bool locked, string reason = "Human locked track") =>
        CommitOps(new[]
        {
            AnimClipOperation.SetLock(new AnimClipLockEntry
            {
                TargetKind = AnimClipLockTargetKind.EventTrack,
                TargetId = trackName,
                TrackName = trackName,
                Owner = "Human",
                Reason = reason,
            }, unlock: !locked),
        }, AnimActorKind.Human, locked ? $"Lock track {trackName}" : $"Unlock track {trackName}");

    public AnimCommitResult SetPreviewFps(float fps) =>
        CommitOps(new[] { AnimClipOperation.SetPreviewFps(fps) }, AnimActorKind.Human, $"Set FPS {fps}");

    public AnimCommitResult CommitOps(
        IReadOnlyList<AnimClipOperation> ops,
        AnimActorKind actor = AnimActorKind.Human,
        string summary = "",
        bool allowInvalidDraft = false)
    {
        if (_activeDocId is null || _cachedDoc is null)
            return new AnimCommitResult { Ok = false, Actor = actor, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, Message: "No active clip document.") } };

        AnimCommitResult res = _session.Commit(new AnimClipCommitRequest
        {
            DocumentId = _activeDocId,
            ExpectedRevision = _cachedDoc.Revision,
            RequestId = $"ws-{SessionId}-{++_reqCounter}",
            Actor = actor,
            Summary = summary,
            AllowInvalidDraft = allowInvalidDraft,
            Operations = ops,
        });
        SyncFromSession();
        return res;
    }

    public AnimCommitResult Undo()
    {
        if (_activeDocId is null) return new AnimCommitResult { Ok = false };
        AnimCommitResult res = _session.Undo(_activeDocId);
        SyncFromSession();
        return res;
    }

    public AnimCommitResult Redo()
    {
        if (_activeDocId is null) return new AnimCommitResult { Ok = false };
        AnimCommitResult res = _session.Redo(_activeDocId);
        SyncFromSession();
        return res;
    }

    public bool TryApplyPublish(out AnimClipValidationReport report)
    {
        if (_activeDocId is null)
        {
            report = new AnimClipValidationReport { Errors = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, Message: "No active clip document.") } };
            return false;
        }
        bool ok = _session.TryApplyPublish(_activeDocId, out report);
        _validation = report;
        StateChanged?.Invoke();
        return ok;
    }

    public AnimSaveResult Save(string? path = null, bool forceOverwrite = false, bool allowInvalidDraft = false)
    {
        if (_activeDocId is null) return new AnimSaveResult { Ok = false };
        AnimSaveResult res = _session.Save(_activeDocId, path, forceOverwrite, allowInvalidDraft);
        if (res.Ok && _tabs.TryGetValue(_activeDocId, out TabInfo? tab))
            tab.LastSavedRevision = res.SavedRevision;
        StateChanged?.Invoke();
        return res;
    }

    public ClipMetadataReimportResult? ReconcileActiveWithReimportedLibrary(AnimationLibraryDocument updatedLibrary)
    {
        if (_cachedDoc is null || _activeDocId is null) return null;
        AddOrReplaceLibrary(updatedLibrary);
        ClipMetadataReimportResult res = AnimationClipMetadataDocument.ReconcileClipMetadataWithLibrary(_cachedDoc, updatedLibrary);
        _session.Open(res.UpdatedMetadata, _session.GetBackingPath(_activeDocId));
        SyncFromSession();
        return res;
    }

    public void SelectDiagnostic(int index)
    {
        IReadOnlyList<AnimDiagnostic> list = Diagnostics;
        if (index < 0 || index >= list.Count) return;
        SelectedObjectId = list[index].ObjectId;
        HighlightedField = list[index].Field;
        StateChanged?.Invoke();
    }

    private void SyncFromSession()
    {
        if (_activeDocId is null) return;
        _cachedDoc = _session.Read(_activeDocId);
        RefreshDerivedState(previousTime: null);
        StateChanged?.Invoke();
    }

    private void RefreshDerivedState(float? previousTime)
    {
        if (_cachedDoc is null)
        {
            _validation = new();
            _currentFrame = null;
            return;
        }
        _validation = AnimationClipMetadataDocument.Validate(_cachedDoc);
        _currentFrame = AnimationClipMetadataSession.EvaluatePreviewFrame(
            _cachedDoc, CurrentTimeSeconds, previousTime, ActiveSliceId, Loop);
        CurrentTimeSeconds = _currentFrame.Seconds;
    }

    private (float Start, float End) GetActiveRange()
    {
        if (_cachedDoc is null) return (0.0f, 0.0f);
        float end = MathF.Max(0.0f, _cachedDoc.SourceDurationSeconds);
        if (!string.IsNullOrWhiteSpace(ActiveSliceId))
        {
            AnimClipSliceDoc? sl = _cachedDoc.Slices.Find(s => string.Equals(s.Id, ActiveSliceId, StringComparison.Ordinal));
            if (sl is not null) return (Math.Clamp(sl.StartSeconds, 0.0f, end), Math.Clamp(sl.EndSeconds, 0.0f, end));
        }
        return (0.0f, end);
    }
}
