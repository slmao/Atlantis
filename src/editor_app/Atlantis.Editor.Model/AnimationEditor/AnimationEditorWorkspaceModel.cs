using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Atlantis.Animation.Authoring;

namespace Atlantis.Editor.Model.AnimationEditor;

public enum AnimationWorkspaceTab : byte
{
    Clip = 0,
    Controller = 1,
    Debug = 2,
}

// Spec 0308 R3 / ADR 0342 D2: explicit preview source preventing silent showcase fallback on real projects.
public enum AnimPreviewSourceKind : byte
{
    None = 0,
    DemoShowcase = 1,
    BindPose = 2,
    RealTrack = 3,
    RuntimePreview = 4,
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
    IReadOnlyList<float[]>? RootTrajectory = null,
    IReadOnlyList<AnimSocketPreviewPose>? SocketPoses = null);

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
    private readonly List<string> _projectClipMetaFiles = new();
    private readonly Dictionary<string, string> _indexedClipMetaByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _indexedClipMetaByClipId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TabInfo> _tabs = new(StringComparer.Ordinal);
    private readonly List<string> _tabOrder = new();
    private readonly List<string> _missingAssetPrompts = new();
    private IReadOnlyList<AnimDiagnostic> _indexDiagnostics = Array.Empty<AnimDiagnostic>();
    private IAnimPoseEvaluator? _poseEvaluator;
    private bool _isDemoShowcase;
    private AnimPreviewSourceKind _previewSourceKind = AnimPreviewSourceKind.None;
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
    public event Action<AnimationClipMetadataDocument>? ClipApplied;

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
    public bool HasAnyUnsavedChanges => GetOpenTabs().Any(static t => t.HasUnsavedChanges);
    public IReadOnlyList<AnimOpenClipTab> GetDirtyTabs() => GetOpenTabs().Where(static t => t.HasUnsavedChanges).ToArray();
    public AnimSaveResult? LastSaveResult { get; private set; }
    public IReadOnlyList<AnimDiagnostic> IndexDiagnostics => _indexDiagnostics;
    public AnimPreviewSourceKind PreviewSourceKind => _previewSourceKind;
    public IReadOnlyList<string> MissingAssetPrompts => _missingAssetPrompts;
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
    public bool ShowSockets { get; private set; } = true;
    public string ClipSearchFilter { get; private set; } = string.Empty;
    public string? ActiveSliceId { get; private set; }
    public float CurrentTimeSeconds { get; private set; }
    public AnimClipPreviewFrame? CurrentFrame => _currentFrame;
    public AnimEventDragState? ActiveDrag => _activeDrag;

    public string? SelectedEventId { get; private set; }
    public string? SelectedObjectId { get; private set; }
    public string? HighlightedField { get; private set; }

    public ulong LastIssuedPreviewSeq => _previewReqSeq;
    public ulong LastAcceptedPreviewSeq => _lastAcceptedPreviewSeq;
    public int DiscardedStaleResponseCount { get; private set; }
    public IReadOnlyList<float[]> LatestJointPositions { get; private set; } = Array.Empty<float[]>();
    public IReadOnlyList<int> LatestJointParents { get; private set; } = Array.Empty<int>();
    public IReadOnlyList<float[]> LatestRootTrajectory { get; private set; } = Array.Empty<float[]>();
    public IReadOnlyList<AnimSocketPreviewPose> LatestSocketPoses { get; private set; } = Array.Empty<AnimSocketPreviewPose>();
    public IReadOnlyList<string> ProjectClipMetadataFiles => _projectClipMetaFiles;
    public string? ProjectRoot { get; private set; }
    public IAnimPoseEvaluator? PoseEvaluator
    {
        get => _poseEvaluator;
        set
        {
            _poseEvaluator = value;
            RefreshPreviewSourceKind();
            DispatchLivePreviewSample();
            StateChanged?.Invoke();
        }
    }
    public Func<AnimPreviewSampleEnvelope, AnimPreviewSampleResponse?>? PreviewSampleProvider { get; set; }
    public Func<IReadOnlyList<AnimBoneSocketDoc>>? PreviewSocketsProvider { get; set; }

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
        {
            _previewSourceKind = AnimPreviewSourceKind.DemoShowcase;
        }
        else if (PreviewSampleProvider is not null)
        {
            _previewSourceKind = AnimPreviewSourceKind.RuntimePreview;
        }
        else if (_poseEvaluator is not null && !ShowBindPose)
        {
            _previewSourceKind = AnimPreviewSourceKind.RealTrack;
        }
        else if (_libraries.Any(static l => l.Skeleton.Bones.Count > 0))
        {
            _previewSourceKind = AnimPreviewSourceKind.BindPose;
        }
        else
        {
            _previewSourceKind = AnimPreviewSourceKind.None;
        }
    }

    public int LoadProjectAssets(string projectRoot, bool openFirstClip = true)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || (!Directory.Exists(projectRoot) && !File.Exists(projectRoot))) return 0;
        AnimationProjectSnapshot snapshot = AnimationProjectIndex.Load(
            projectRoot, new AnimationProjectIndexOptions { TolerateMalformedFiles = true });

        _isDemoShowcase = false;
        ProjectRoot = snapshot.ProjectRoot;
        _indexDiagnostics = snapshot.Errors.Concat(snapshot.Warnings).ToArray();
        _missingAssetPrompts.Clear();
        _projectClipMetaFiles.Clear();
        _indexedClipMetaByKey.Clear();
        _indexedClipMetaByClipId.Clear();

        foreach (AnimIndexedFile<AnimationLibraryDocument> lib in snapshot.Libraries)
            AddOrReplaceLibrary(lib.Document);

        foreach (AnimIndexedFile<AnimationClipMetadataDocument> meta in snapshot.ClipMetadata)
        {
            if (string.IsNullOrWhiteSpace(meta.Path)) continue;
            _projectClipMetaFiles.Add(meta.Path);
            IndexClipMetadataPath(meta.Document.SourceGuid, meta.Document.ClipId, meta.Path);
        }

        if (AnimationProjectIndex.CreatePoseEvaluator(snapshot) is { } loadedEval)
            _poseEvaluator = loadedEval;
        else
            _poseEvaluator = null;

        if (snapshot.Libraries.Count == 0)
            _missingAssetPrompts.Add("Missing animation library (*.animlib.json): import a skeletal glTF/GLB asset.");
        if (snapshot.AanimFiles.Count == 0)
            _missingAssetPrompts.Add("Missing cooked clip tracks (*.aanim): preview shows BindPose only until tracks exist.");
        RefreshPreviewSourceKind();

        if (openFirstClip && _cachedDoc is null)
        {
            if (_projectClipMetaFiles.Count > 0)
            {
                try { OpenClipMetadataFile(_projectClipMetaFiles[0]); } catch { }
            }
            if (_cachedDoc is null)
            {
                foreach (AnimationLibraryDocument lib in _libraries)
                {
                    if (lib.Clips.Count > 0)
                    {
                        OpenFromLibraryClip(lib, lib.Clips[0]);
                        break;
                    }
                }
            }
        }
        else if (_cachedDoc is not null)
        {
            DispatchLivePreviewSample();
            StateChanged?.Invoke();
        }
        else
        {
            StateChanged?.Invoke();
        }

        return _libraries.Sum(static l => l.Clips.Count);
    }

    private void IndexClipMetadataPath(string? sourceGuid, string? clipId, string filePath)
    {
        if (string.IsNullOrWhiteSpace(clipId) || string.IsNullOrWhiteSpace(filePath)) return;
        string key = AnimationProjectIndex.ClipIdentityKey(sourceGuid, clipId);
        if (!string.IsNullOrEmpty(key)) _indexedClipMetaByKey[key] = filePath;
        _indexedClipMetaByClipId[clipId] = filePath;
    }

    public AnimationLibraryDocument? LoadLibraryFile(string filePath, bool openFirstClip = true)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;
        AnimationLibraryDocument lib = AnimationLibraryDocument.Deserialize(File.ReadAllText(filePath, Encoding.UTF8));
        AddOrReplaceLibrary(lib);
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir) && AnimationAssetPoseEvaluator.FromDirectory(dir, _libraries) is { } eval)
            _poseEvaluator = eval;
        if (openFirstClip && lib.Clips.Count > 0) OpenFromLibraryClip(lib, lib.Clips[0]);
        else { DispatchLivePreviewSample(); StateChanged?.Invoke(); }
        return lib;
    }

    internal static IEnumerable<string> EnumerateProjectFiles(string root, string pattern)
    {
        var results = new List<string>();
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            string[] subdirs;
            try { subdirs = Directory.GetDirectories(dir); } catch { continue; }
            foreach (string sub in subdirs)
            {
                string name = Path.GetFileName(sub);
                if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("build", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(".atlantis", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                stack.Push(sub);
            }
            try { results.AddRange(Directory.GetFiles(dir, pattern)); } catch { }
        }
        results.Sort(StringComparer.OrdinalIgnoreCase);
        return results;
    }

    public void AddOrReplaceLibrary(AnimationLibraryDocument library)
    {
        int idx = _libraries.FindIndex(l => string.Equals(l.SourceGuid, library.SourceGuid, StringComparison.Ordinal));
        if (idx >= 0) _libraries[idx] = library.Clone();
        else _libraries.Add(library.Clone());
        RefreshPreviewSourceKind();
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
        IndexClipMetadataPath(doc.SourceGuid, doc.ClipId, Path.GetFullPath(filePath));
        ActivateDocument(doc.DocumentId);
        return doc;
    }

    public AnimationClipMetadataDocument OpenFromLibraryClip(AnimationLibraryDocument library, AnimationLibraryClipDoc clip, float previewFps = 30.0f)
    {
        // 1. Reuse already-open session tab matching (SourceGuid, ClipId) or ClipId.
        foreach (string openId in _tabOrder)
        {
            if (_session.Read(openId) is { } existing &&
                string.Equals(existing.ClipId, clip.ClipId, StringComparison.Ordinal) &&
                (string.IsNullOrEmpty(existing.SourceGuid) || string.IsNullOrEmpty(library.SourceGuid) ||
                 string.Equals(existing.SourceGuid, library.SourceGuid, StringComparison.Ordinal)))
            {
                ActivateDocument(openId);
                return _cachedDoc!;
            }
        }

        // 2. Restore existing disk metadata indexed from the project before creating a new empty draft (Spec 0300 R4).
        string exactKey = AnimationProjectIndex.ClipIdentityKey(library.SourceGuid, clip.ClipId);
        if ((_indexedClipMetaByKey.TryGetValue(exactKey, out string? diskPath) ||
             _indexedClipMetaByClipId.TryGetValue(clip.ClipId, out diskPath)) &&
            !string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
        {
            return OpenClipMetadataFile(diskPath);
        }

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
        SelectedEventId = null;
        SelectedObjectId = null;
        ActiveSliceId = null;
        Loop = doc.LoopDefault;
        CurrentTimeSeconds = 0.0f;
        IsPlaying = false;
        RefreshDerivedState(previousTime: null);
        DispatchLivePreviewSample();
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
        DispatchLivePreviewSample();
        StateChanged?.Invoke();
    }

    public void SetShowBindPose(bool show)
    {
        ShowBindPose = show;
        RefreshPreviewSourceKind();
        DispatchLivePreviewSample();
        StateChanged?.Invoke();
    }
    public void SetShowSkeletonOverlay(bool show) { ShowSkeletonOverlay = show; StateChanged?.Invoke(); }
    public void SetShowRootTrajectory(bool show) { ShowRootTrajectory = show; StateChanged?.Invoke(); }
    public void SetShowSockets(bool show) { ShowSockets = show; StateChanged?.Invoke(); }
    public void SetClipSearchFilter(string? query) { ClipSearchFilter = query?.Trim() ?? string.Empty; StateChanged?.Invoke(); }
    public void SelectEvent(string? eventId) { SelectedEventId = eventId; SelectedObjectId = eventId; StateChanged?.Invoke(); }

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
        DispatchLivePreviewSample();
        StateChanged?.Invoke();
    }

    public void ScrubToSeconds(float timeSeconds)
    {
        if (_cachedDoc is null || !float.IsFinite(timeSeconds)) return;
        IsPlaying = false;
        CurrentTimeSeconds = timeSeconds;
        RefreshDerivedState(previousTime: null, wrapLoop: false);
        DispatchLivePreviewSample();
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
        DispatchLivePreviewSample();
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
        DispatchLivePreviewSample();
        StateChanged?.Invoke();
    }

    // --- Out-of-process / built-in live preview envelope with stale-response filtering (E03) ---

    public AnimPreviewSampleEnvelope? IssuePreviewSampleRequest()
    {
        if (_cachedDoc is null) return null;
        ulong seq = ++_previewReqSeq;
        return new AnimPreviewSampleEnvelope(
            SessionId, _cachedDoc.Revision, seq, _cachedDoc.ClipId, ActiveSliceId,
            _currentFrame?.Seconds ?? CurrentTimeSeconds, Loop, ShowBindPose);
    }

    public bool AcceptPreviewSampleResponse(AnimPreviewSampleResponse response) =>
        AcceptPreviewSampleResponseCore(response, notify: true);

    private bool AcceptPreviewSampleResponseCore(AnimPreviewSampleResponse response, bool notify)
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
        LatestSocketPoses = response.SocketPoses ?? Array.Empty<AnimSocketPreviewPose>();
        if (notify) StateChanged?.Invoke();
        return true;
    }

    public bool RefreshLivePreview()
    {
        bool ok = DispatchLivePreviewSample();
        if (ok) StateChanged?.Invoke();
        return ok;
    }

    private bool DispatchLivePreviewSample()
    {
        if (_cachedDoc is null) return false;
        bool hasBuiltIn = PreviewSampleProvider is null && FindActiveSkeleton() is { Bones.Count: > 0 } &&
                          (ShowBindPose || _poseEvaluator is not null);
        if (PreviewSampleProvider is null && !hasBuiltIn) return false;

        AnimPreviewSampleEnvelope? env = IssuePreviewSampleRequest();
        if (env is null) return false;
        AnimPreviewSampleResponse? resp = PreviewSampleProvider is not null
            ? PreviewSampleProvider(env)
            : EvaluateBuiltInPreview(env);
        return resp is not null && AcceptPreviewSampleResponseCore(resp, notify: false);
    }

    private SkeletonDescriptorDoc? FindActiveSkeleton()
    {
        if (_cachedDoc is not null)
        {
            if (!string.IsNullOrEmpty(_cachedDoc.SourceGuid))
            {
                AnimationLibraryDocument? bySrc = _libraries.FirstOrDefault(l =>
                    l.Skeleton.Bones.Count > 0 && string.Equals(l.SourceGuid, _cachedDoc.SourceGuid, StringComparison.Ordinal));
                if (bySrc is not null) return bySrc.Skeleton;
            }
            if (!string.IsNullOrEmpty(_cachedDoc.ClipId))
            {
                AnimationLibraryDocument? byClip = _libraries.FirstOrDefault(l =>
                    l.Skeleton.Bones.Count > 0 && l.Clips.Any(c => string.Equals(c.ClipId, _cachedDoc.ClipId, StringComparison.Ordinal)));
                if (byClip is not null) return byClip.Skeleton;
            }
        }
        return _libraries.FirstOrDefault(static l => l.Skeleton.Bones.Count > 0)?.Skeleton;
    }

    private AnimPreviewSampleResponse? EvaluateBuiltInPreview(AnimPreviewSampleEnvelope env)
    {
        SkeletonDescriptorDoc? skel = FindActiveSkeleton();
        if (skel is null || skel.Bones.Count == 0) return null;

        float[][] globals;
        if (env.BindPose || _poseEvaluator is null)
        {
            globals = AnimPoseMath.ComputeBindBoneGlobalMatrices(skel);
        }
        else
        {
            var sample = new AnimPoseEvalSample(env.ClipId, _cachedDoc?.ClipName ?? string.Empty, env.AbsoluteTimeSeconds, 1.0f, Looping: false, _cachedDoc?.SourceGuid ?? string.Empty);
            if (!_poseEvaluator.TryEvaluateTick(skel, new[] { sample }, null, null, 0.0f, out _, out AnimEvaluatedPose finalPose, out _))
            {
                globals = AnimPoseMath.ComputeBindBoneGlobalMatrices(skel);
            }
            else
            {
                globals = finalPose.GlobalMatrices;
            }
        }

        int n = skel.Bones.Count;
        var jointPos = new float[n][];
        var jointParents = new int[n];
        for (int j = 0; j < n; ++j)
        {
            float[] m = j < globals.Length ? globals[j] : AnimPoseMath.IdentityMat4();
            jointPos[j] = new[] { m[12], m[13], m[14] };
            jointParents[j] = skel.Bones[j].ParentIndex;
        }

        List<float[]>? traj = null;
        if (!env.BindPose && _poseEvaluator is not null && _cachedDoc is not null)
        {
            (float start, float end) = GetActiveRange();
            if (end > start + 1e-5f)
            {
                traj = new List<float[]>(16);
                for (int k = 0; k < 16; ++k)
                {
                    float t = start + (end - start) * (k / 15.0f);
                    var ts = new AnimPoseEvalSample(env.ClipId, _cachedDoc.ClipName, t, 1.0f, Looping: false, _cachedDoc.SourceGuid);
                    if (_poseEvaluator.TryEvaluateTick(skel, new[] { ts }, null, null, 0.0f, out _, out AnimEvaluatedPose tp, out _) &&
                        tp.GlobalMatrices.Length > 0)
                    {
                        float[] rm = tp.GlobalMatrices[0];
                        traj.Add(new[] { rm[12], rm[13], rm[14] });
                    }
                }
            }
        }

        List<AnimSocketPreviewPose>? socketPoses = null;
        IReadOnlyList<AnimBoneSocketDoc>? sockets = PreviewSocketsProvider?.Invoke();
        if (sockets is { Count: > 0 })
        {
            socketPoses = new List<AnimSocketPreviewPose>(sockets.Count);
            foreach (AnimBoneSocketDoc sk in sockets)
            {
                int boneIdx = skel.Bones.FindIndex(b => string.Equals(b.Name, sk.BoneName, StringComparison.Ordinal));
                if (boneIdx < 0 || boneIdx >= globals.Length) continue;
                AnimJointTrs offset = AnimJointTrs.FromArrays(sk.LocalPosition, sk.LocalRotationXyzw, sk.LocalScale);
                float[] worldMat = AnimPoseMath.MulMat4(globals[boneIdx], AnimPoseMath.ComposeTrsMat4(in offset));
                socketPoses.Add(new AnimSocketPreviewPose(
                    sk.Id, sk.Name, sk.BoneName,
                    new[] { worldMat[12], worldMat[13], worldMat[14] },
                    sk.PreviewPropName));
            }
        }

        return new AnimPreviewSampleResponse(
            env.SessionId, env.DocumentRevision, env.RequestSeq, env.AbsoluteTimeSeconds,
            jointPos, jointParents, traj, socketPoses);
    }

    // --- Authoring operations & 1-drag = 1-undo event gesture ---

    public bool BeginEventDrag(string eventId)
    {
        if (_cachedDoc is null) return false;
        AnimClipEventDoc? ev = _cachedDoc.Events.Find(e => string.Equals(e.Id, eventId, StringComparison.Ordinal));
        if (ev is null) return false;
        _activeDrag = new AnimEventDragState(ev.Id, ev.TimeSeconds, ev.TrackName, ev.TimeSeconds, ev.TrackName);
        SelectedEventId = ev.Id;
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

    public AnimCommitResult AddEvent(AnimClipEventDoc ev, AnimActorKind actor = AnimActorKind.Human, bool allowInvalidDraft = false)
    {
        AnimCommitResult res = CommitOps(new[] { AnimClipOperation.AddEvent(ev) }, actor, $"Add event {ev.Id}", allowInvalidDraft);
        if (res.Ok) { SelectedEventId = ev.Id; SelectedObjectId = ev.Id; StateChanged?.Invoke(); }
        return res;
    }

    public AnimCommitResult SetEventField(string eventId, string field, string value, AnimActorKind actor = AnimActorKind.Human) =>
        CommitOps(new[] { AnimClipOperation.SetEventField(eventId, field, value) }, actor, $"Set {eventId}.{field}");

    public AnimCommitResult RemoveEvent(string eventId, AnimActorKind actor = AnimActorKind.Human)
    {
        AnimCommitResult res = CommitOps(new[] { AnimClipOperation.RemoveEvent(eventId) }, actor, $"Remove event {eventId}");
        if (res.Ok && string.Equals(SelectedEventId, eventId, StringComparison.Ordinal))
        {
            SelectedEventId = null;
            SelectedObjectId = null;
            StateChanged?.Invoke();
        }
        return res;
    }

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
        if (ok && _cachedDoc is not null)
            ClipApplied?.Invoke(_cachedDoc.Clone());
        StateChanged?.Invoke();
        return ok;
    }

    public AnimSaveResult Save(string? path = null, bool forceOverwrite = false, bool allowInvalidDraft = false)
    {
        if (_activeDocId is null)
        {
            var noDoc = new AnimSaveResult { Ok = false, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, Message: "No active clip document.") } };
            LastSaveResult = noDoc;
            StateChanged?.Invoke();
            return noDoc;
        }
        return SaveDocument(_activeDocId, path, forceOverwrite, allowInvalidDraft);
    }

    public AnimSaveResult SaveOrSaveAs(Func<string?>? resolveSaveAsPath = null, bool forceOverwrite = false, bool allowInvalidDraft = false)
    {
        if (_activeDocId is null) return Save(null, forceOverwrite, allowInvalidDraft);
        return SaveDocumentOrSaveAs(_activeDocId, resolveSaveAsPath, forceOverwrite, allowInvalidDraft);
    }

    public AnimSaveResult SaveDocumentOrSaveAs(string documentId, Func<string?>? resolveSaveAsPath = null, bool forceOverwrite = false, bool allowInvalidDraft = false)
    {
        string? existingPath = _session.GetBackingPath(documentId);
        if (!string.IsNullOrWhiteSpace(existingPath))
            return SaveDocument(documentId, null, forceOverwrite, allowInvalidDraft);
        string? chosen = resolveSaveAsPath?.Invoke();
        if (string.IsNullOrWhiteSpace(chosen))
        {
            var err = new AnimSaveResult
            {
                Ok = false,
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.IoError, documentId, "path", Message: "Save path is required.") },
            };
            LastSaveResult = err;
            StateChanged?.Invoke();
            return err;
        }
        return SaveDocument(documentId, chosen, forceOverwrite, allowInvalidDraft);
    }

    private AnimSaveResult SaveDocument(string documentId, string? path, bool forceOverwrite, bool allowInvalidDraft)
    {
        AnimSaveResult res = _session.Save(documentId, path, forceOverwrite, allowInvalidDraft);
        LastSaveResult = res;
        if (res.Ok)
        {
            if (_tabs.TryGetValue(documentId, out TabInfo? tab))
                tab.LastSavedRevision = res.SavedRevision;
            if (!string.IsNullOrWhiteSpace(res.Path) && _session.Read(documentId) is { } savedDoc)
            {
                string full = Path.GetFullPath(res.Path);
                IndexClipMetadataPath(savedDoc.SourceGuid, savedDoc.ClipId, full);
                if (!_projectClipMetaFiles.Contains(full, StringComparer.OrdinalIgnoreCase))
                    _projectClipMetaFiles.Add(full);
            }
        }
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
        if (_cachedDoc?.Events.Any(e => string.Equals(e.Id, SelectedObjectId, StringComparison.Ordinal)) == true)
            SelectedEventId = SelectedObjectId;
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

    private void RefreshDerivedState(float? previousTime, bool? wrapLoop = null)
    {
        if (_cachedDoc is null)
        {
            _validation = new();
            _currentFrame = null;
            return;
        }
        _validation = AnimationClipMetadataDocument.Validate(_cachedDoc);
        _currentFrame = AnimationClipMetadataSession.EvaluatePreviewFrame(
            _cachedDoc, CurrentTimeSeconds, previousTime, ActiveSliceId, wrapLoop ?? Loop);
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
