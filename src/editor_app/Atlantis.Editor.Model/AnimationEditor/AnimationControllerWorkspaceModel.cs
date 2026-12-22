using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Atlantis.Animation.Authoring;

namespace Atlantis.Editor.Model.AnimationEditor;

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

// Headless, Avalonia-free Controller Graph Editor workspace model sharing AnimationAuthoringSession & loopback server (Spec 0277 A3 R4).
public sealed class AnimationControllerWorkspaceModel : IDisposable
{
    private readonly AnimationAuthoringSession _session = new();
    private readonly List<AnimationLibraryDocument> _libraries = new();
    private readonly List<AnimationClipMetadataDocument> _clipMetadata = new();
    private AnimationAuthoringServer? _server;
    private ulong _reqCounter;
    private string? _activeDocId;
    private AnimationControllerDocument? _cachedDoc;
    private ulong _lastSavedRevision;
    private AnimNodeDragState? _activeDrag;
    private AnimationCompileResult _lastCompile = new();
    private AnimationControllerSimInstance? _sim;
    private AnimSimTickSnapshot? _lastSimSnapshot;
    private bool _disposed;

    public AnimationControllerWorkspaceModel(AnimSessionPolicy? policy = null)
    {
        if (policy is not null) _session.Policy = policy;
    }

    public event Action? StateChanged;

    public AnimationAuthoringSession Session => _session;
    public AnimationAuthoringServer? LoopbackServer => _server;
    public IReadOnlyList<AnimationLibraryDocument> Libraries => _libraries;
    public string? DocumentId => _activeDocId;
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

    public AnimationControllerSimInstance? SimInstance => _sim;
    public AnimSimTickSnapshot? LastSimSnapshot => _lastSimSnapshot;
    public string ActiveSimStateId => _sim?.ActiveStateId ?? string.Empty;
    public string ActiveSimStateName => _sim?.ActiveStateName ?? string.Empty;
    public float ActiveSimNormalizedTime => _sim?.NormalizedTime ?? 0.0f;

    public AnimationAuthoringServer StartLoopbackServer(string? projectRoot = null, string? discoveryFilePath = null)
    {
        if (_server is not null) return _server;
        _server = new AnimationAuthoringServer(_session, projectRoot, discoveryFilePath)
        {
            EditorContextProvider = () => (_activeDocId, SelectedStateId),
            LibrariesProvider = () => _libraries,
        };
        _server.DocumentChanged += OnServerDocumentChanged;
        _server.DocumentSaved += OnServerDocumentSaved;
        return _server;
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

    public void OpenController(AnimationControllerDocument document, string? filePath = null)
    {
        RunSession(s => { s.Open(document, filePath); return true; });
        _activeDocId = document.DocumentId;
        _lastSavedRevision = filePath is not null ? document.Revision : 0UL;
        SelectedStateId = document.DefaultStateId;
        SelectedTransitionId = null;
        _activeDrag = null;
        RefreshFromSession(resetSim: true);
    }

    public AnimationControllerDocument OpenControllerFile(string filePath)
    {
        AnimationControllerDocument doc = RunSession(s => s.OpenFile(filePath));
        _activeDocId = doc.DocumentId;
        _lastSavedRevision = doc.Revision;
        SelectedStateId = doc.DefaultStateId;
        SelectedTransitionId = null;
        _activeDrag = null;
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
        AnimationControllerDocument doc = AnimationControllerCompiler.CreateLocomotionTemplate(
            documentId, skeletonSignature, idleClip, walkClip, runClip);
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
        AnimationControllerDocument doc = AnimationControllerCompiler.CreateContinuousLocomotionTemplate(
            documentId, skeletonSignature, idleClip, walkClip, runClip);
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
        AnimationControllerDocument doc = AnimationControllerCompiler.CreateFullV1LocomotionTemplate(
            documentId, skeletonSignature, idleClip, walkClip, runClip, hitClip, upperBodyRootBone, handBone);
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
        CommitHuman("Set overlay slot", AnimOperation.SetOverlaySlot(slot));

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

    public AnimSocketPreviewPose? PreviewSocketPose(string socketId, float entityX = 0.0f, float entityY = 0.0f, float entityZ = 0.0f)
    {
        if (_cachedDoc is null) return null;
        AnimBoneSocketDoc? sock = _cachedDoc.Sockets.Find(s => string.Equals(s.Id, socketId, StringComparison.Ordinal) || string.Equals(s.Name, socketId, StringComparison.Ordinal));
        if (sock is null) return null;
        float bx = 0.0f, by = 0.0f, bz = 0.0f;
        if (ActiveSkeleton is { Bones.Count: > 0 } skel)
        {
            int bIdx = skel.Bones.FindIndex(b => string.Equals(b.Name, sock.BoneName, StringComparison.Ordinal));
            if (bIdx >= 0)
            {
                float[][] globals = AnimationControllerSimulator.ComputeBindBoneGlobalPositions(skel);
                bx = globals[bIdx][0]; by = globals[bIdx][1]; bz = globals[bIdx][2];
            }
        }
        float[] worldPos = { entityX + bx + sock.LocalPosition[0], entityY + by + sock.LocalPosition[1], entityZ + bz + sock.LocalPosition[2] };
        return new AnimSocketPreviewPose(sock.Id, sock.Name, sock.BoneName, worldPos, sock.PreviewPropName);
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
        return AnimationControllerSimulator.AuditLayerAndSockets(_cachedDoc, script, ActiveSkeleton, null, _libraries);
    }

    private SkeletonDescriptorDoc? ActiveSkeleton =>
        _libraries.FirstOrDefault(l => l.Skeleton.Bones.Count > 0 &&
            (string.IsNullOrEmpty(_cachedDoc?.SkeletonSignature) || string.Equals(l.Skeleton.Signature, _cachedDoc.SkeletonSignature, StringComparison.Ordinal)))?.Skeleton
        ?? _libraries.FirstOrDefault(l => l.Skeleton.Bones.Count > 0)?.Skeleton;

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
        if (_cachedDoc is null) return (120f, 120f);
        AnimNodeLayout? layout = _cachedDoc.Layout.Find(l => string.Equals(l.StateId, stateId, StringComparison.Ordinal));
        if (layout is not null) return (layout.X, layout.Y);
        int idx = _cachedDoc.States.FindIndex(s => string.Equals(s.Id, stateId, StringComparison.Ordinal));
        if (idx < 0) idx = 0;
        return (100f + (idx % 4) * 220f, 100f + (idx / 4) * 140f);
    }

    public IReadOnlyList<(AnimTransitionDoc Transition, int DefinitionIndex, bool IsAnyState)> GetOrderedTransitions(string stateId) =>
        _cachedDoc is null
            ? Array.Empty<(AnimTransitionDoc, int, bool)>()
            : AnimationControllerCompiler.GetOrderedTransitionsForState(_cachedDoc, stateId);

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

    public AnimCommitResult SetLock(AnimLockEntry entry, bool unlock = false) =>
        CommitHuman(unlock ? $"Unlock {entry.TargetId}" : $"Lock {entry.TargetId}", AnimOperation.SetLock(entry, unlock));

    // 1-drag = 1-undo layout transaction; semantic hash stays strictly invariant.
    public bool BeginNodeDrag(string stateId)
    {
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
        if (_activeDrag is null || !float.IsFinite(x) || !float.IsFinite(y)) return;
        _activeDrag = _activeDrag with { PreviewX = x, PreviewY = y };
        StateChanged?.Invoke();
    }

    public AnimCommitResult? CommitNodeDrag()
    {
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
            return new AnimSaveResult { Ok = false, Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.DocumentNotFound, Message: "No controller document open.") } };
        AnimSaveResult res = RunSession(s => s.Save(_activeDocId, path, forceOverwrite));
        if (res.Ok) _lastSavedRevision = res.SavedRevision;
        StateChanged?.Invoke();
        return res;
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
        EnsureSim();
        if (_sim is null) return null;
        _lastSimSnapshot = _sim.Step(dt);
        StateChanged?.Invoke();
        return _lastSimSnapshot;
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
            _server.Dispose();
            _server = null;
        }
    }

    private AnimCommitResult CommitHuman(string summary, params AnimOperation[] ops)
    {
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
        bool semanticChanged = !string.Equals(prevHash, _cachedDoc?.ComputeSemanticHash(), StringComparison.Ordinal);
        RecompileAndResetSimIfNeeded(resetSim || semanticChanged);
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
