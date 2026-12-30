using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Authoring;
using Atlantis.Gameplay.Assets;
using Atlantis.Gameplay.Remote;
using W = Atlantis.Gameplay.World;
using Command = Atlantis.Gameplay.Authoring.Command;
using CommandFailure = Atlantis.Gameplay.Authoring.CommandFailure;
using Event = Atlantis.Gameplay.Authoring.Event;
using EventFilter = Atlantis.Gameplay.Authoring.EventFilter;
using SetProperty = Atlantis.Gameplay.Authoring.SetProperty;
using AddComponent = Atlantis.Gameplay.Authoring.AddComponent;
using RemoveComponent = Atlantis.Gameplay.Authoring.RemoveComponent;
using PropertyChanged = Atlantis.Gameplay.Authoring.PropertyChanged;
using ComponentAdded = Atlantis.Gameplay.Authoring.ComponentAdded;
using ComponentRemoved = Atlantis.Gameplay.Authoring.ComponentRemoved;
using Atlantis.Editor.Model;

namespace Atlantis.Editor;


public sealed partial class EditorWorker : IDisposable
{
    private DocumentObservation _persistence = new(DocumentAvailability.Starting);
    private long _persistenceRead;
    private readonly TaskCompletionSource _workerExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public event Action<DocumentObservation>? PersistenceChanged;
    public event Action<IReadOnlyList<Event>>? LeaveDocumentEvents;
    private readonly SessionInfo _info;
    private readonly Action<Action> _post;
    private readonly EditorLog _log;
    private readonly Thread _thread;
    private readonly string _capturePath;
    private readonly object _lock = new();
    private readonly Queue<Action<RemoteSession>> _work = new();
    private (EditorCamera Camera, long InputTicks, int Count, long Intent)? _pendingCamera;
    private readonly List<ViewportMotion> _pendingCameraMotion = new();
    private long _cameraIntent;
    private (int Width, int Height) _viewportExtent;
    private ulong _viewportExtentRevision;
    private bool _guidesEnabled, _guideRefreshQueued;
    private ulong _guideRevision;
    private sealed record GuideIntent(ulong Revision, ulong Selection, ulong Extent, long Lifetime);
    private (GuideIntent Intent, ViewportGuides.Result Value)? _guides;
    private (MeshPlacementHit Hit, Action<MeshPlacementHit?, string?> Completion)? _placementOverlay;
    private IReadOnlyList<EntityGuid> _guideChain = Array.Empty<EntityGuid>();
    private bool _navigationSupported;
    private bool _navigationUncertain;
    private ulong _navigationGeneration;
    internal ulong NavigationGeneration => Volatile.Read(ref _navigationGeneration);
    private CameraPose? _navigationSceneCamera;
    private EditorCamera? _confirmedEditorCamera;
    private bool _stopping;
    private volatile bool _measureLatency;
    // Plan 0066 M1: the measurement drag (worker-thread state, except the pending update under _lock).
    private (float Dx, float Dy, long InputTicks, int Count)? _pendingDrag;
    private bool _dragActive;  // set and cleared by the worker, read under _lock
    private GameplayWorld? _world;
    private EntityGuid _dragEntity;
    private Vector4 _dragStart;
    private Vector3 _dragRight;
    private Vector3 _dragUp;
    private float _dragUnitsPerPixel;
    // The last write, until a later answer (after the frame that applied it) dates its first visible frame.
    private (long InputTicks, double AckMs, ulong Frame, int Coalesced)? _unseenWrite;
    // Plan 0068 M2: the authoring document's view, worker-thread state.
    private const double PollMilliseconds = 50.0;
    private IAuthoringDocument? _document;
    private readonly DocumentTree _tree = new();
    private readonly LocalTransforms _transforms = new();
    private ApplyController? _apply;
    // Plan 0068 M5: the history of this editor's own edits, property and structural (ADR-0136), over the document.
    private EditHistory? _history;
    private AuthoringEditTarget? _historyTarget;
    private string _applyText = "";
    // Plan 0068 M6 (Spec 0068 R9): the Runtime's play state -- true until the first status says otherwise (it starts
    // running), polled on the document's cadence and after each transport call.
    private bool _playing = true;
    private ulong _postedGeneration = ulong.MaxValue;
    private bool _transformsChanged;
    private long _lastPoll;
    private IReadOnlyList<Marker> _markers = Array.Empty<Marker>();
    private EntityGuid? _selected;
    private IReadOnlyList<EntityGuid> _selectedNodes = Array.Empty<EntityGuid>();
    private ulong _selectionGeneration;
    private ulong _requestedSelectionGeneration;
    private HierarchyFilter _hierarchyFilter = HierarchyFilter.Empty;
    private bool _batchWritable;
    private bool _groupWritable;
    private volatile bool _duplicateBatchWritable;
    private volatile bool _nameBatchWritable;
    private bool _duplicateBatchQueued;
    private bool _sceneObjectQueued;
    private int _queuedGizmoBegins;
    public bool DuplicateBatchAvailable => _duplicateBatchWritable;
    private sealed record GroupGrab(long Id, GroupGizmoSnapshot View, GizmoAxis? Axis, GizmoPlane? Plane, ulong Visibility);
    private readonly record struct PendingGizmoSample(float Amount, Vector2? PlanarDelta, bool Snap, long Epoch, long Ticks, int Count);
    private ulong _gizmoVisibility;
    private long _nextGroupGrab;
    private GroupGrab? _requestedGroup;
    private GroupGrab? _groupGrab;
    private bool _groupSettling;
    private (GroupGrab Grab, float Amount, Vector2? PlanarDelta, bool Snap)? _pendingGroup;
    private GroupGizmoSample? _groupPreview;
    private bool _batchSettling;
    private InspectorModel? _inspector;
    private AssetReferencePicker? _referencePicker;
    private long _referenceRequest;
    // Plan 0068 M4: the Gizmo (worker-thread state, except the pending batch under _lock).
    private GizmoDragController? _gizmo;
    private RemoteSession? _previewSession;
    private GizmoMode _gizmoMode = GizmoMode.Translate;
    private GizmoSpace _gizmoSpace = GizmoSpace.World;
    private bool _gizmoSnap;
    private GizmoSnapSettings _snapSettings = GizmoSnapSettings.Default;
    private PendingGizmoSample? _pendingGizmo;
    private (EntityGuid Node, LocalTransform Local, long Lifetime)? _pendingTransformPreview;
    private (EntityGuid Node, long Lifetime, List<(EntityGuid Node, float[] CommittedWorld)> Baseline)? _activeTransformPreview;
    private bool _gizmoBlocked;
    private long _gizmoRecoveryEpoch;
    private long _activeGizmoEpoch;
    private (bool Apply, bool Preview)? _applyControls;
    private bool _gizmoActive;  // set and cleared by the worker, read under _lock
    // One drag, pickup, or settling move per worker. State is protected by _lock.
    private ReparentSource? _reparentSource;
    private bool _reparentQueued;
    private bool _siblingMoveQueued;
    private volatile bool _siblingOrderAvailable;
    public bool SiblingOrderAvailable => _siblingOrderAvailable;
    private volatile bool _siblingMoveSupported;
    public bool SiblingMoveSupported => _siblingMoveSupported;
    // Published rows keep the identity of the node they depicted, including while the UI holds an old row.
    private readonly ConditionalWeakTable<HierarchyRow, object> _hierarchyIncarnations = new();
    private long? _commitTicks;  // the last commit's start, until its Applied dates it
    private int _previewBatches;

    public EditorWorker(SessionInfo info, Action<Action> post, EditorLog log)
    {
        _info = info;
        _post = post;
        _log = log;
        _capturePath = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(log.Path)!, "measure.png");
        _thread = new Thread(Run) { IsBackground = true, Name = "Atlantis.Editor session" };
    }

    public event Action<SceneSnapshot>? Connected;
    public event Action<string>? Failed;
    public event Action<PickResult>? Picked;
    public event Action<CameraAck>? CameraAcked;
    public event Action<ViewportNavigationState>? NavigationChanged;
    public event Action<FrameTimes>? Measured;
    // Plan 0068 M2.
    public event Action<DocumentInfo?>? DocumentOpened;
    public event Action<long>? MeshDocumentReopened;
    private long _meshDocumentLifetime;
    private long _postProcessingEpoch;
    private bool _postProcessingOpen, _postProcessingReadQueued, _postProcessingWriting;
    private PostProcessingView? _postProcessingView;
    private readonly ConditionalWeakTable<BatchPropertyEdit, RenderLookBasis> _renderLookHistory = new();
    internal event Action<PostProcessingView?, string>? PostProcessingChanged;

    public string? SessionPath { get; init; }

    /// <summary>Plan 0066 M1: where the measurement drag's writes and frames are recorded (null: no measurement).</summary>
    public DragRecorder? Recorder { get; init; }

    /// <summary>When on, each camera update also waits for the first frame drawn from it (one more frame of round trips).</summary>
    public bool MeasureLatency
    {
        get => _measureLatency;
        set => _measureLatency = value;
    }

    public void Start() => _thread.Start();

    private bool RowCurrent(HierarchyRow row, ulong selection) =>
        selection == _requestedSelectionGeneration && _selected == row.Node &&
        ReferenceEquals(row.Incarnation, _tree.IncarnationOf(row.Node));

    private bool RowsCurrent(IReadOnlyList<HierarchyRow> rows, ulong selection) =>
        rows.Count > 0 && selection == _requestedSelectionGeneration &&
        rows.Count == _selectedNodes.Count &&
        rows.All(row => _selectedNodes.Contains(row.Node) && ReferenceEquals(row.Incarnation, _tree.IncarnationOf(row.Node)));

    private void Edit(Func<IAuthoringDocument, (EditPlan Plan, EntityGuid? Created)> plan, Action? settled = null,
        bool protectStructure = false, HierarchyRow? row = null, IReadOnlyList<HierarchyRow>? rows = null)
    {
        lock (_lock)
        {
            HierarchyFilter? filter = protectStructure ? _hierarchyFilter : null;
            long lifetime = MeshDocumentLifetime;
            ulong selection = _requestedSelectionGeneration;
            Enqueue(session => SettleEdit(session, plan, settled, filter, row, rows, lifetime, selection));
        }
    }

    private void SettleEdit(RemoteSession session, Func<IAuthoringDocument, (EditPlan Plan, EntityGuid? Created)> plan,
        Action? settled, HierarchyFilter? filter, HierarchyRow? row, IReadOnlyList<HierarchyRow>? rows, long lifetime, ulong selection)
    {
        bool CanSubmit() => !_stopping && lifetime == MeshDocumentLifetime && StructureAllowed(filter) &&
            (row is null || RowCurrent(row, selection)) &&
            (rows is null || RowsCurrent(rows, selection));
        void RefuseStructure() => _post(() => EditNotice?.Invoke("Structure edit refused: clear filters or refresh the selection."));

        try
        {
            if (_document is null || _apply is null)
            {
                _post(() => EditNotice?.Invoke("no authoring document"));
                return;
            }
            PollDocument(session);
            if (filter is not null)
            {
                lock (_lock)
                    if (!CanSubmit()) { RefuseStructure(); return; }
            }
            var (edit, created) = plan(_document);
            if (edit.Refusal is string reason)
            {
                _log.Write("edit " + edit.Label + " refused: " + reason);
                _post(() => EditNotice?.Invoke(edit.Label + " refused: " + reason));
                PostInspector();  // the field reverts to the document's value
                return;
            }
            long start = Stopwatch.GetTimestamp();
            EditRecorder? recorder = EditRecorder.Begin(_document, _tree, edit);
            IReadOnlyList<CommandFailure>? failures;
            if (filter is not null && _document is RemoteAuthoringDocument remote)
            {
                JsonValue parameters = RemoteAuthoringDocument.EncodeTransaction(edit.Commands);
                failures = _apply.Commit(edit.Commands, applyNow =>
                {
                    ulong? request = SendGuardedEdit(session, parameters, CanSubmit);
                    return request is ulong sent ? remote.CompleteCommit(sent, applyNow) : null;
                });
            }
            else failures = _apply.Commit(edit.Commands);
            if (failures is null) { RefuseStructure(); return; }
            double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (failures.Count == 0) _commitTicks = start;
            if (failures.Count > 0)
            {
                string why = edit.Label + " refused by the document: " + failures[0].Error;
                _log.Write("edit " + why);
                _post(() => EditNotice?.Invoke(why));
                PollDocument(session);
                PostInspector();
                return;
            }
            _log.Write(string.Format(CultureInfo.InvariantCulture, "edit {0}: {1} command(s) committed in {2:F1} ms", edit.Label,
                                     edit.Commands.Count, ms));
            RecordEdit(recorder, failures);
            PollDocument(session);
            PostInspector();
            _post(() => EditNotice?.Invoke(edit.Label));
            if (created is EntityGuid node) _post(() => NodeCreatedByEditor?.Invoke(node));
        }
        finally { settled?.Invoke(); }
    }

    // A committed edit joins the history (settled at once: the commit was applied, or refused, when submitted).
    private void RecordEdit(EditRecorder? recorder, IReadOnlyList<CommandFailure> failures)
    {
        if (_history is null || _historyTarget is null || _document is null || failures.Count > 0) return;
        if (recorder is null)
        {
            _log.Write("history: this edit cannot be recorded, so it is not undoable");
            return;
        }
        _history.Record(recorder.Finish(_document.Schema), _historyTarget.Committed(failures));
        _history.Update();
        PostHistory();
    }

    private void PostHistory(long? lifetime = null)
    {
        if (_history is null) return;
        var snapshot = new HistorySnapshot(_history.CanUndo, _history.CanRedo, _history.UndoLabel, _history.RedoLabel, _history.Notice);
        _post(() => { if (lifetime is null || lifetime == MeshDocumentLifetime) HistoryChanged?.Invoke(snapshot); });
    }

    /// <summary>Plan 0068 M5 (Spec 0068 R8): undo the last edit -- one transaction, then an apply -- or say why not.</summary>
    public void Undo() => Enqueue(session => HistoryStep(session, undo: true));

    public void Redo() => Enqueue(session => HistoryStep(session, undo: false));

    private void HistoryStep(RemoteSession session, bool undo)
    {
        lock (_lock)
            if (_history is null || _requestedGroup is not null || _groupSettling) return;
        PollDocument(session);
        long start = Stopwatch.GetTimestamp();
        long lifetime = MeshDocumentLifetime;
        bool siblingReplay = false, reordered = false, batchReplay = false;
        (bool Verified, string Notice) Replay(SiblingEditEntry order, bool forward)
        {
            siblingReplay = true;
            var settlement = SettleSiblingOrder(session, order, forward, lifetime);
            reordered = settlement.Verified;
            return settlement;
        }
        BatchReplayResult ReplayBatch(BatchPropertyEdit edit, bool forward)
        {
            batchReplay = true;
            var settlement = SettlePropertyBatch(session, edit, forward, lifetime);
            reordered = settlement.State == BatchReplayState.Committed;
            return settlement;
        }
        BatchReplayResult ReplayNames(BatchRenameEdit edit, bool forward)
        {
            batchReplay = true;
            var settlement = SettleBatchRename(session, edit, forward, lifetime);
            reordered = settlement.State == BatchReplayState.Committed;
            return settlement;
        }
        BatchReplayResult ReplayDuplicate(GuardedDuplicateEdit edit, bool forward)
        {
            batchReplay = true;
            var (settlement, _) = SettleDuplicateBatch(session, edit, forward, lifetime);
            reordered = settlement.State == BatchReplayState.Committed;
            return settlement;
        }
        ulong? presetApplyRevision = null;
        BatchReplayResult ReplayPreset(NodeLife edit, bool forward)
        {
            batchReplay = true;
            var (settlement, _, applyRevision) = SettleSceneObject(session, edit.Preset!.Value, lifetime, edit, forward);
            presetApplyRevision = applyRevision;
            return settlement;
        }
        BatchReplayResult ReplayPrefab(PrefabHistory edit, bool forward)
        {
            batchReplay = true;
            try
            {
                var current = session.Authoring.DocumentState();
                if (!current.IsOk || current.Value is not { } document || lifetime != MeshDocumentLifetime)
                    return new(BatchReplayState.Retry, "Prefab replay refused. Check the open document.");
                var reply = session.Authoring.ReplayPrefab(edit.Root, forward ? edit.Before : edit.After,
                    forward ? edit.After : edit.Before, document.Token);
                if (!reply.IsOk || reply.Value is not { } receipt)
                    return new(BatchReplayState.Retry, "Prefab replay refused: " + reply.Error + ".");
                if (receipt.AffectsProjection) presetApplyRevision = receipt.Document.DocumentRevision;
                return new(BatchReplayState.Committed, forward ? "Redid Prefab edit." : "Undid Prefab edit.");
            }
            catch (GameplayException error)
            {
                _apply?.RequireExplicitApply("Prefab replay outcome is unknown");
                return new(BatchReplayState.Retry, error.Message);
            }
        }
        BatchReplayResult ReplayEnvironment(SceneLightingEdit edit, bool forward)
        {
            batchReplay = true;
            var result = SettleSceneEnvironment(session, edit, forward, lifetime);
            if (result.Revision.HasValue) presetApplyRevision = result.Revision;
            return result.Settlement;
        }
        HistoryResult result = undo
            ? _history.Undo(Replay, ReplayBatch, ReplayDuplicate, ReplayPreset, ReplayPrefab, ReplayNames, ReplayEnvironment)
            : _history.Redo(Replay, ReplayBatch, ReplayDuplicate, ReplayPreset, ReplayPrefab, ReplayNames, ReplayEnvironment);
        siblingReplay |= batchReplay;
        _history.Update();
        _log.Write(string.Format(CultureInfo.InvariantCulture, "history {0}: {1} ({2}) in {3:F1} ms", undo ? "undo" : "redo", result,
                                 _history.Notice, Stopwatch.GetElapsedTime(start).TotalMilliseconds));
        if (result == HistoryResult.Submitted) _commitTicks = start;
        if (batchReplay) PostHistory(lifetime);
        string notice = presetApplyRevision is ulong revision
            ? ApplyVerifiedSceneObject(session, lifetime, revision, _history.Notice)
            : reordered ? ApplyVerifiedEdit(lifetime, _history.Notice, publishStatus: !batchReplay) : _history.Notice;
        if (siblingReplay)
        {
            if (!batchReplay) PostHistory(lifetime);
            _post(() => { if (lifetime == MeshDocumentLifetime) EditNotice?.Invoke(notice); });
        }
        if (batchReplay) PostApplyState(lifetime);
        PollDocument(session);
        if (!siblingReplay) PostHistory();
        PostInspector();
        SendOverlay(session);
        if (!siblingReplay) _post(() => EditNotice?.Invoke(notice));
    }

    /// <summary>Plan 0068 M6 (Spec 0068 R9): the Runtime's transport, through RuntimeControl. Play resumes the frames
    /// (and a held apply goes with them); Pause holds both; Step runs one frame while paused.</summary>
    public void Play() => Enqueue(session =>
    {
        session.Control.Resume();
        PollStatus(session);
    });

    public void Pause() => Enqueue(session =>
    {
        session.Control.Pause();
        PollStatus(session);
    });

    public void StepFrame() => Enqueue(session =>
    {
        StepResult stepped = session.Control.Step(new StepRequest(1));
        _log.Write(stepped.Report is FrameReport report
                       ? string.Format(CultureInfo.InvariantCulture, "step: frame {0}", report.Frame)
                       : "step: " + stepped.Error);
        PollStatus(session);
        PollDocument(session);  // a held apply went with the frame: take its Applied now
    });

    /// <summary>Writes the document to its source; an imported scene is refused with the reason (Spec 0068 R9).</summary>
    public void RetryApply() => Enqueue(session =>
    {
        PollDocument(session);
        _apply?.Retry();
        _applyControls = null; // settle the button even when a retry is refused identically
        PostApplyState();
    });

    public void Save() => Enqueue(session =>
    {
        if (_document is null) return;
        if (_persistence.Availability != DocumentAvailability.Legacy)
        {
            var reviewed = ObservePersistence(session);
            if (reviewed.State is not { } target)
            {
                _post(() => EditNotice?.Invoke(reviewed.Diagnostic ?? reviewed.Title));
                return;
            }
            var mutation = MutatePersistence(session, target, saving: true);
            string notice = mutation.State is { } saved ? "Saved " + saved.Source :
                mutation.Diagnostic ?? "Save refused: " + mutation.Refusal;
            _post(() => EditNotice?.Invoke(notice));
            return;
        }
        long start = Stopwatch.GetTimestamp();
        SaveError? error = _document.Save();
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        DocumentInfo? info = _document.Info();
        if (error is SaveError refused)
        {
            // The refusal states what an imported scene's edits are for (Spec 0068, the risk "Imported scenes").
            string reason = refused == SaveError.ImportedSceneNotSavable
                ? "an imported scene is not savable; its edits are for trying things out"
                : refused.ToString();
            _log.Write(string.Format(CultureInfo.InvariantCulture, "save refused ({0}) in {1:F1} ms", refused, ms));
            _post(() => EditNotice?.Invoke("save refused (" + refused + "): " + reason));
            return;
        }
        _log.Write(string.Format(CultureInfo.InvariantCulture, "saved {0} in {1:F1} ms", info?.SourcePath, ms));
        _post(() => EditNotice?.Invoke("saved " + info?.SourcePath));
    });

    private static DocumentObservation ReadPersistence(RemoteSession session)
    {
        try
        {
            var result = session.Authoring.DocumentState();
            if (result.IsOk)
                return result.Value is { } state && state.Scene != session.Scene
                    ? new(DocumentAvailability.Unavailable, Diagnostic: "ProtocolError: unexpected scene in document state.")
                    : new(DocumentAvailability.Known, result.Value);
            return result.Error switch
            {
                DocumentError.Unsupported => new(DocumentAvailability.Legacy, Diagnostic: "This Runtime does not support guarded Save or Reopen."),
                DocumentError.NoAuthoring => new(DocumentAvailability.Known, Diagnostic: "This Runtime has no authoring session."),
                _ => new(DocumentAvailability.Unavailable, Diagnostic: result.Error.ToString())
            };
        }
        catch (RemoteException error) { return new(DocumentAvailability.Unavailable, Diagnostic: error.Message); }
    }

    private DocumentObservation ObservePersistence(RemoteSession session)
    {
        _persistenceRead = Stopwatch.GetTimestamp();
        var observed = ReadPersistence(session);
        ObserveBistroLocatorDocument(observed.State?.Token);
        if (observed != _persistence)
        {
            _persistence = observed;
            _post(() => PersistenceChanged?.Invoke(observed));
        }
        ObserveRecovery(session, observed.State);
        return observed;
    }

    private DocumentMutation MutatePersistence(RemoteSession session, DocumentState? expected, bool saving)
    {
        try
        {
            var result = saving ? session.Authoring.SaveIfCurrent(expected!.Token) : session.Authoring.ReopenIfCurrent(expected?.Token);
            if (!result.IsOk) return new(Refusal: result.Error);
            var state = result.Value;
            if (state.Scene != _info.Scene || expected is not null &&
                (state.Source != expected.Source || state.Provenance != expected.Provenance))
                return new(Diagnostic: "ProtocolError: document outcome unknown. Check the source on the original Runtime.", Unknown: true);
            if (!saving)
            {
                _namedOpening = null;
                _namedPendingReopen = state.Token;
            }
            var observed = new DocumentObservation(DocumentAvailability.Known, state);
            ObserveBistroLocatorDocument(state.Token);
            _persistence = observed;
            _post(() => PersistenceChanged?.Invoke(observed));
            return new(State: state);
        }
        catch (RemoteException error)
        {
            return new(Diagnostic: error.Message, Unknown: error.InnerException is RemoteException);
        }
    }

    private async Task<T> DocumentWork<T>(Func<RemoteSession, T> action, T unavailable)
    {
        TaskCompletionSource<T> completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(session => completed.TrySetResult(action(session)));
        await Task.WhenAny(completed.Task, _workerExited.Task).ConfigureAwait(false);
        return completed.Task.IsCompletedSuccessfully ? completed.Task.Result : unavailable;
    }

    internal sealed record StagedScene(DocumentState State, long Lifetime, long Observation);
    internal sealed record SwitchOrigin(DocumentObservation State, long Lifetime, long Observation);

    internal Task<SwitchOrigin?> ReviewSwitchOrigin() => DocumentWork<SwitchOrigin?>(session =>
    {
        PollDocument(session, pollApply: false);
        var observed = ObservePersistence(session);
        return new(observed, MeshDocumentLifetime, _hierarchyObservation);
    }, null);

    internal Task<StagedScene?> ReviewStagedScene(AssetGuid scene, string source, string sourceFingerprint,
        DocumentToken? initial = null) => DocumentWork<StagedScene?>(session =>
    {
        if (session.Control.Status() is not { Frame: > 0, SceneGeneration: 0 } status || status.Scene != scene ||
            !ObserveHierarchyForNavigation(session) || _document?.Info() is not { Provenance: Provenance.HandAuthored } info ||
            !info.SupportsGuardedPropertyTransactions || (ulong)_tree.Count != info.NodeCount)
            return null;
        var state = session.Authoring.DocumentStateWithSourceFingerprint().Value;
        if (state is not { Dirty: false, Provenance: Provenance.HandAuthored } ||
            state.Scene != scene || state.Token != _namedOpening || (initial is not null && state.Token != initial) ||
            !string.Equals(state.SourceFingerprint, sourceFingerprint, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFullPath(state.Source), source, StringComparison.OrdinalIgnoreCase))
            return null;
        return new(state, MeshDocumentLifetime, _hierarchyObservation);
    }, null);

    public event Action<RecoveryObservation>? RecoveryChanged;
    private RecoveryObservation? _recovery;
    private bool _recoveryUnsupported;

    private static RecoveryObservation ReadRecovery(RemoteSession session, DocumentState? doc, EntityGuid? copyId = null)
    {
        if (doc is not { Provenance: Provenance.HandAuthored }) return new(doc);
        try
        {
            var result = session.Authoring.RecoveryStatus(copyId);
            return result.IsOk ? new(doc, result.Value) : new(doc, Refusal: result.Error);
        }
        catch (RemoteException error) { return new(doc, Diagnostic: error.Message); }
    }

    private void ObserveRecovery(RemoteSession session, DocumentState? document)
    {
        if (_recoveryUnsupported || document is not { Provenance: Provenance.HandAuthored }) return;
        var view = ReadRecovery(session, document);
        _recoveryUnsupported = view.Refusal == RecoveryError.Unsupported;
        if (view == _recovery) return;
        _recovery = view;
        long lifetime = MeshDocumentLifetime;
        _post(() => { if (lifetime == MeshDocumentLifetime) RecoveryChanged?.Invoke(view); });
    }

    public Task<RecoveryObservation> PreviewRecovery(DocumentToken expected, EntityGuid id) => DocumentWork(session =>
    {
        PollDocument(session, pollApply: false);
        var document = ObservePersistence(session).State;
        if (document?.Token != expected) return new(Refusal: RecoveryError.StaleDocument);
        var preview = ReadRecovery(session, document, id);
        return ReadPersistence(session).State?.Token == expected ? preview : new(Refusal: RecoveryError.StaleDocument);
    }, new RecoveryObservation(Diagnostic: "Editing connection is unavailable."));

    public Task<RecoveryMutation> ResolveRecovery(DocumentState reviewed, EntityGuid id, bool restore) =>
        DocumentWork(session =>
        {
            try
            {
                var result = restore ? session.Authoring.RestoreRecovery(reviewed.Token, id)
                                     : session.Authoring.DiscardRecovery(reviewed.Token, id);
                if (!result.IsOk) return new(Refusal: result.Error);
                var receipt = result.Value;
                if (receipt.Document.Scene != reviewed.Scene || receipt.Document.Source != reviewed.Source ||
                    receipt.Document.Provenance != reviewed.Provenance)
                    return new(Diagnostic: "ProtocolError: recovery outcome unknown. Check the original Runtime.", Unknown: true);
                // Publish verified persistence before refreshing the hierarchy or projection.
                var observed = new DocumentObservation(DocumentAvailability.Known, receipt.Document);
                ObserveBistroLocatorDocument(receipt.Document.Token);
                if (_persistence != observed)
                {
                    _persistence = observed;
                    _post(() => PersistenceChanged?.Invoke(observed));
                }
                Enqueue(current =>
                {
                    PollDocument(current, pollApply: false);
                    if (restore) PostApplyState();
                    ObservePersistence(current);
                });
                return new(Receipt: receipt);
            }
            catch (RemoteException error)
            {
                return new(Diagnostic: error.Message, Unknown: error.InnerException is RemoteException);
            }
        }, new RecoveryMutation(Diagnostic: "Editing connection is unavailable."));

    public Task<RecoveryObservation> CheckOriginalRecovery() => Task.Run(() =>
    {
        try
        {
            using var session = RemoteSession.Connect(_info);
            return ReadRecovery(session, ReadPersistence(session).State);
        }
        catch (RemoteException error) { return new RecoveryObservation(Diagnostic: error.Message); }
    });

    public Task<DocumentObservation> ReviewDocument() => DocumentWork(session =>
    {
        PollDocument(session, pollApply: false);
        var state = ObservePersistence(session);
        if (_document is null && state.State is not null) OpenDocument(session, tryFirstOpen: false);
        return state;
    }, new DocumentObservation(DocumentAvailability.Unavailable, Diagnostic: "Editing connection is unavailable."));

    public bool LeaveEditingAvailable => !_workerExited.Task.IsCompleted && !_stopping;

    public void CancelGizmoForLeave()
    {
        lock (_lock)
        {
            ++_gizmoRecoveryEpoch;
            _pendingGizmo = null;
            Enqueue(session =>
            {
                if (_gizmo?.Dragging == true) _gizmo.Revert();
                lock (_lock) { _gizmoActive = false; InvalidateGuidesLocked(); }
                SendOverlay(session);
            });
        }
    }

    public Task<DocumentMutation> SaveOrReopen(DocumentState? expected, bool saving) => DocumentWork(session =>
    {
        var result = MutatePersistence(session, expected, saving);
        if (!saving && result.State is not null)
        {
            // Publish the receipt before refreshing later, independently fallible UI data.
            Enqueue(current =>
            {
                if (_document is null) OpenDocument(current, tryFirstOpen: false);
                else PollDocument(current);
            });
        }
        return result;
    }, new DocumentMutation(Diagnostic: "Editing connection ended before the operation was sent."));

    public Task<DocumentObservation> CheckOriginalDocument() => Task.Run(() =>
    {
        try
        {
            using var session = RemoteSession.Connect(_info);
            return ReadPersistence(session);
        }
        catch (RemoteException error) { return new DocumentObservation(DocumentAvailability.Unavailable, Diagnostic: error.Message); }
    });

    private void OpenDocument(RemoteSession session, bool tryFirstOpen = true)
    {
        try
        {
            // A read-only probe precedes automatic open and editable UI. An old
            // Runtime fails through the existing protocol rules without a document write.
            var persistence = ObservePersistence(session);
            bool openedSourceHere = false;
            if (persistence.Availability == DocumentAvailability.Known && persistence.Diagnostic is null && persistence.State is null)
            {
                if (!tryFirstOpen) return;
                var initial = MutatePersistence(session, null, saving: false);
                openedSourceHere = initial.State is not null;
                if (initial.State is null)
                {
                    if (initial.Refusal == DocumentError.StaleDocument) persistence = ObservePersistence(session);
                    else
                    {
                        var message = initial.Diagnostic ?? "Source open refused: " + initial.Refusal;
                        if (initial.Unknown)
                        {
                            var unknown = new DocumentObservation(DocumentAvailability.Unavailable, Diagnostic: message);
                            _persistence = unknown;
                            _post(() => PersistenceChanged?.Invoke(unknown));
                        }
                        _post(() => EditNotice?.Invoke(message));
                        return;
                    }
                    if (persistence.State is null) return;
                }
            }
            else if (persistence.State is null &&
                (persistence.Availability != DocumentAvailability.Legacy || session.Authoring.Document() is null))
            {
                _post(() => EditNotice?.Invoke(persistence.Availability == DocumentAvailability.Legacy
                    ? "Use a supported Runtime, or open its source explicitly with a legacy client before attaching."
                    : persistence.Diagnostic ?? persistence.Title));
                return;
            }
            var readiness = session.Authoring.ApplyStatus();
            if (!readiness.IsOk) throw new InvalidOperationException("authoring apply tracking unavailable");
            var document = new RemoteAuthoringDocument(session.Authoring, session);
            long start = Stopwatch.GetTimestamp();
            _tree.Rebuild(document);
            _document = document;
            _apply = new ApplyController(document);
            _apply.Initialize(readiness.Value!);
            _hierarchyStartupRevision = openedSourceHere ? readiness.Value!.CurrentDocumentRevision : null;
            _hierarchyStartupLifetime = MeshDocumentLifetime;
            if (openedSourceHere && _namedPendingReopen is { } opening &&
                session.Authoring.DocumentState().Value is { Dirty: false } openingState && openingState.Token == opening)
                _namedOpening = opening;
            _inspector = new InspectorModel(document);
            _historyTarget = new AuthoringEditTarget(document, _tree, _apply);
            _history = new EditHistory(_historyTarget);
            _gizmo = new GizmoDragController(document, _tree, _transforms, new RuntimeWorldPreview(() => _previewSession));
            _previewSession = session;
            PostApplyState();
            DocumentInfo? info = document.Info();
            _taskDocument = info;
            _apply.TaskObserved += update =>
            {
                long lifetime = MeshDocumentLifetime;
                var target = _taskDocument;
                _post(() => ApplyTaskObserved?.Invoke(lifetime, target, update));
            };
            _batchWritable = info is { Provenance: Provenance.HandAuthored, SupportsGuardedPropertyTransactions: true };
            _groupWritable = info is { Provenance: Provenance.HandAuthored, SupportsGuardedTransformTransactions: true };
            _duplicateBatchWritable = info is { Provenance: Provenance.HandAuthored, SupportsGuardedDuplicateTransactions: true };
            _nameBatchWritable = info is { Provenance: Provenance.HandAuthored, SupportsGuardedNameTransactions: true };
            RefreshHierarchyLightKinds();
            PostHierarchy(session);
            _log.Write(string.Format(CultureInfo.InvariantCulture, "authoring: {0} nodes, the Hierarchy built in {1:F0} ms ({2})",
                                     _tree.Count, Stopwatch.GetElapsedTime(start).TotalMilliseconds, info?.Provenance));
            _post(() => DocumentOpened?.Invoke(info));
        }
        catch (Exception e) when (e is GameplayException or InvalidOperationException or IOException)
        {
            _log.Write("authoring: " + e.Message);
            _post(() => EditNotice?.Invoke("no authoring document: " + e.Message));
        }
    }

    // Drains the authoring events into the tree, the transform cache and the apply controller; posts what changed.
    private static bool IsSiblingOrderEvent(Event e) => e is NodeOrderChanged or NodeMovedInSiblingOrder;

    private void PollDocument(RemoteSession session, IReadOnlyList<Event>? observed = null, bool pollApply = true,
        Event? localOrder = null, bool allowOrderRefresh = true, bool refreshInspector = true, bool refreshOverlay = true,
        bool refreshHierarchy = true)
    {
        _lastPoll = Stopwatch.GetTimestamp();
        if (_document is null || _apply is null) return;
        IReadOnlyList<Event> events = observed ?? _document.DrainEvents();
        if (events.Count > 0)
        {
            lock (_lock)
            {
                // Retire selection lookups already queued on the UI before publishing this observation.
                if (events.Any(e => e is not Applied))
                {
                    ++_bistroLocatorObservation;
                    ++_hierarchyObservation;
                    if (_postProcessingOpen) InvalidatePostProcessingLocked();
                }
                if (_guidesEnabled && events.Any(GuideInputChanged)) InvalidateGuidesLocked();
            }
            _post(() => LeaveDocumentEvents?.Invoke(events));
        }
        var destroyed = new List<EntityGuid>();
        bool historyChanged = false;
        foreach (Event e in events)
        {
            string? refusal = _referencePicker?.Refusal;
            _referencePicker?.Observe(e);
            ReferenceInvalidated(refusal);
            _tree.Apply(e, _document);
            if (IsSiblingOrderEvent(e) && (e != localOrder || !_tree.OrderSynchronized))
                historyChanged |= _history?.InvalidatePositional() == true;
            _transforms.Apply(e);
            _apply.Apply(e);
            if (e is NodeDestroyed gone)
            {
                destroyed.Add(gone.Node);
                lock (_lock)
                    foreach (var (key, binding) in _namedBindings)
                        if (binding.Lifetime == MeshDocumentLifetime && binding.Rows.ContainsKey(gone.Node))
                            _namedInvalidated.TryAdd(key, gone.Node);
            }
            if (e is PropertyChanged or ParentChanged or DocumentReopened) _transformsChanged = true;
        }
        AlignmentOperation? expiredAlignment;
        lock (_lock) expiredAlignment = _alignment is { Stamp: not null, Confirming: false } pending &&
            events.Count > 0 ? pending : null;
        if (expiredAlignment is not null)
            EndAlignment(session,expiredAlignment,"Alignment expired. Pick the faces again.");
        if (events.Count > 0 && _placementOverlay is { } expiredPlacement)
        {
            _placementOverlay = null;
            expiredPlacement.Hit.Gesture.Leave();
            _post(() => expiredPlacement.Completion(null, "The scene changed. Move to preview again."));
            SendOverlay(session);
        }
        if (events.Any(e => e is DocumentReopened))
        {
            _namedOpening = _namedPendingReopen is { } token &&
                events.Count(e => e is DocumentReopened) == 1 &&
                session.Authoring.DocumentState().Value is { Dirty: false } opened && opened.Token == token ? token : null;
            _namedPendingReopen = null;
            long lifetime = Interlocked.Increment(ref _meshDocumentLifetime);
            lock (_lock) _hierarchyFilter = HierarchyFilter.Empty;
            if (_selectedNodes.Count > 1)
            {
                _selectedNodes = Array.Empty<EntityGuid>();
                _selected = null;
            }
            _batchWritable = false;
            _groupWritable = false;
            _duplicateBatchWritable = false;
            _nameBatchWritable = false;
            CancelGroupGizmo();
            _post(() => MeshDocumentReopened?.Invoke(lifetime));
            _history?.Clear();  // ADR-0135 D4: the history clears on DocumentReopened, not on an apply
            PostHistory();
            DocumentInfo? reopened = _document.Info();
            _taskDocument = reopened;
            _batchWritable = reopened is { Provenance: Provenance.HandAuthored, SupportsGuardedPropertyTransactions: true };
            _groupWritable = reopened is { Provenance: Provenance.HandAuthored, SupportsGuardedTransformTransactions: true };
            _duplicateBatchWritable = reopened is { Provenance: Provenance.HandAuthored, SupportsGuardedDuplicateTransactions: true };
            _nameBatchWritable = reopened is { Provenance: Provenance.HandAuthored, SupportsGuardedNameTransactions: true };
        }
        else if (historyChanged) PostHistory();
        ResetVisibilityOnDocumentEvents(session, events);
        if (destroyed.Count > 0)
        {
            _selectedNodes = _selectedNodes.Where(node => !destroyed.Contains(node)).ToArray();
            _selected = _selectedNodes.Count == 1 ? _selectedNodes[0] : null;
            _post(() => NodesDestroyed?.Invoke(destroyed));
        }
        // Another client's change to the selected node (or the node going) refreshes the Inspector.
        if (refreshInspector && (destroyed.Count > 0 || events.Any(e => e switch
        {
            PropertyChanged changed => _selectedNodes.Contains(changed.Address.Node),
            ComponentAdded added => _selectedNodes.Contains(added.Node),
            ComponentRemoved removed => _selectedNodes.Contains(removed.Node),
            NodeNameChanged named => _selected == named.Node,
            DocumentReopened => true,
            _ => false
        })))
        {
            PostInspector();
        }
        if (allowOrderRefresh && !_tree.OrderSynchronized && _document is RemoteAuthoringDocument document)
        {
            long lifetime = MeshDocumentLifetime;
            ulong? before = ReadOrderRevision(document);
            IReadOnlyList<NodeSummary> snapshot = document.ListNodes();
            var queued = document.ObserveEvents();
            ulong? after = ReadOrderRevision(document);
            if (queued is not null && queued.Count > 0)
                PollDocument(session, queued, pollApply: false, allowOrderRefresh: false);
            if (queued is not null && before is not null && before == after && lifetime == MeshDocumentLifetime &&
                _tree.ReconcileOrder(snapshot))
                _log.Write("Hierarchy order refreshed at document revision " + before);
        }
        ulong lightRevision = _hierarchyLightRevision;
        if (_tree.Generation != _postedGeneration || events.Any(e => e is PropertyChanged changed &&
            SceneSchema.AddressOf(_document.Schema, changed.Address.Node, "Light", "kind") == changed.Address))
            RefreshHierarchyLightKinds();
        if (_groupGrab is { } group && (((_tree.Generation != _postedGeneration || lightRevision != _hierarchyLightRevision) && !GroupFilterAllows()) ||
            !group.View.Placement.IsCurrent(_tree, preview: true, checkStamps: true) ||
            group.View.Placement.Targets.Any(target => !target.IsCurrent(_tree, checkStamp: true))))
        {
            CancelGroupGizmo(group.Id);
            RetireGroup(group);
            GroupNotice(group.View.Lifetime, "The group placement changed elsewhere. Grab the refreshed Gizmo again.");
        }
        if (refreshHierarchy && (_tree.Generation != _postedGeneration || _transformsChanged || lightRevision != _hierarchyLightRevision))
            PostHierarchy(session, refreshOverlay);
        if (!pollApply) return;
        _apply.Poll();
        if (_apply.Status is ApplyStatus.Failed or ApplyStatus.Superseded or ApplyStatus.Unknown or ApplyStatus.NeedsApply) _commitTicks = null;
        if (_commitTicks is long committed && _apply.Status == ApplyStatus.Applied)
        {
            double applied = Stopwatch.GetElapsedTime(committed).TotalMilliseconds;
            _commitTicks = null;
            _log.Write(string.Format(CultureInfo.InvariantCulture, "commit->applied {0:F1} ms", applied));
            _post(() => CommitApplied?.Invoke(applied, _applyText));
        }
        PostApplyState();
    }

    // Plan 0068 M6 (Spec 0068 R9): the Runtime's play state, from control.status. A pause also holds applies, which
    // the apply controller then shows as pending; while it plays, an apply replaces the scene -- gameplay clients'
    // runtime-side changes included (ADR-0131 D7) -- which the apply state names: the wire carries no client list, so
    // playing is that note's signal.
    private void PollStatus(RemoteSession session)
    {
        RuntimeStatus status = session.Control.Status();
        if (status.SceneGeneration > _navigationGeneration)
        {
            Volatile.Write(ref _navigationGeneration, status.SceneGeneration);
            if (_navigationSupported && _confirmedEditorCamera is null)
            {
                long intent;
                lock (_lock) intent = _cameraIntent;
                _navigationSceneCamera = null;
                _navigationUncertain = true;
                ReadSceneNavigation(session, intent);
            }
        }
        _apply?.SetPaused(status.Paused);
        bool playing = !status.Paused;
        if (playing == _playing)
        {
            PostApplyState();
            return;
        }
        _playing = playing;
        _log.Write(playing ? "runtime: playing" : "runtime: paused");
        _post(() => PlayStateChanged?.Invoke(playing));
        PostApplyState();
    }

    // The apply state line: the controller's text, with the play note appended while the Runtime plays.
    private const string PlayNote = " · playing: an apply replaces the scene, gameplay clients' changes included";

    private void PostApplyState(long? lifetime = null, bool refreshOverlay = true)
    {
        if (_apply is null) return;
        bool canApply = _apply.CanApply, canPreview = _apply.CanPreview;
        bool controlsChanged = _applyControls != (canApply, canPreview);
        if (controlsChanged)
        {
            lock (_lock)
            {
                if (!canPreview && !_gizmoBlocked)
                {
                    if (_gizmoActive) InvalidateGuidesLocked();
                    ++_gizmoRecoveryEpoch; _pendingGizmo = null; _pendingTransformPreview = null; _activeTransformPreview = null; _gizmoActive = false; _gizmo?.Abandon();
                }
                _gizmoBlocked = !canPreview;
            }
            _applyControls = (canApply, canPreview);
            _post(() => { if (lifetime is null || lifetime == MeshDocumentLifetime) ApplyControlsChanged?.Invoke(canApply, canPreview); });
        }
        string text = _apply.Text + (_playing ? PlayNote : "");
        ApplyStatus status = _apply.Status;
        if (text != _applyText || status != _postedApplyStatus)
        {
            _postedApplyStatus = status;
            _applyText = text;
            _log.Write("apply: " + text);
            _post(() => { if (lifetime is null || lifetime == MeshDocumentLifetime) ApplyStateChanged?.Invoke(status, text); });
        }
        if (refreshOverlay && controlsChanged && _previewSession is RemoteSession session) SendOverlay(session);
    }

    // Re-reads the selected node's components and fields (on this thread) and posts them.
    private void PostInspector()
    {
        if (_inspector is null || _document is null) return;
        if (_selectedNodes.Count > 1 && _document is RemoteAuthoringDocument remote)
        {
            ulong generation = _selectionGeneration;
            long lifetime = MeshDocumentLifetime;
            ulong? before = ReadOrderRevision(remote);
            var fields = _inspector.ReadCommon(_selectedNodes, _tree);
            bool stable = before is not null && ReadOrderRevision(remote) == before && fields is not null;
            var view = new BatchInspectorSnapshot(generation, lifetime, stable ? before : null, _selectedNodes.Count,
                stable && _batchWritable, stable ? fields! : Array.Empty<CommonInspectorField>(),
                stable ? _batchWritable ? null : "Batch editing is unavailable for this document." : "Common properties are unavailable. Refresh to retry.");
            _post(() => { if (lifetime == MeshDocumentLifetime) BatchInspectorChanged?.Invoke(view); });
            return;
        }
        EntityGuid? subject = _selected is EntityGuid s && _tree.Contains(s) ? s : null;
        _inspector.Refresh(subject);
        IReadOnlyList<SchemaType> schema = _document.Schema;
        var snapshot = new InspectorSnapshot(subject, _inspector.Fields,
                                             _inspector.Components.Select(c => (c, SceneSchema.NameOf(schema, c))).ToList(),
                                             _inspector.Addable().Select(t => (t.Id, t.ShortName)).ToList(),
                                             subject is EntityGuid named ? _tree.NameOf(named) : "");
        long displayedLifetime = MeshDocumentLifetime;
        if (subject is EntityGuid node)
        {
            var dropFields = new List<AssetDropField>();
            foreach (var field in snapshot.Fields)
            {
                if (AssetReferencePicker.Capture(0, node, field, snapshot.Fields) is not { } picker) continue;
                var address = picker.Target.Address;
                dropFields.Add(new AssetDropField(picker.Target,
                    new BatchPropertyTarget(address, field.Value, _tree.IncarnationOf(node),
                        _tree.ComponentIncarnationOf(address), _tree.PropertyStamp(address)),
                    _selectionGeneration, displayedLifetime));
            }
            snapshot = snapshot with { AssetDropFields = dropFields };
        }
        _post(() => { if (displayedLifetime == MeshDocumentLifetime) InspectorChanged?.Invoke(snapshot); });
    }

    private void PostHierarchy(RemoteSession session, bool refreshOverlay = true)
    {
        if (_document is null) return;
        _siblingOrderAvailable = _tree.OrderSynchronized &&
            _document is RemoteAuthoringDocument { SupportsSiblingOrder: true };
        _siblingMoveSupported = _document is RemoteAuthoringDocument { SupportsSiblingMove: true };
        _postedGeneration = _tree.Generation;
        _transformsChanged = false;
        IReadOnlyList<HierarchyRow> rows = SceneMarkers.Rows(_tree, _document.Schema, _hierarchyLightKinds);
        foreach (HierarchyRow row in rows)
            _hierarchyIncarnations.Add(row, _tree.IncarnationOf(row.Node)!);
        _markers = SceneMarkers.Of(_document, _tree, _transforms);
        IReadOnlyList<Marker> markers = _markers;
        var snapshot = new HierarchySnapshot(MeshDocumentLifetime, _tree.Generation, rows,
            HierarchyFilter.ComponentChoices(_document.Schema), markers)
        {
            HasLightMetadata = _hierarchyLightKinds is not null,
            LightRevision = _hierarchyLightRevision
        };
        _post(() => { if (snapshot.Lifetime == MeshDocumentLifetime) HierarchyChanged?.Invoke(snapshot); });
        if (refreshOverlay) SendOverlay(session);
    }

    public void Measure(int frames) => Enqueue(session =>
    {
        FrameTimes times = FrameSampler.Measure(session.Control, frames, _capturePath);
        _log.Write("frametimes " + times.ToJson());
        _post(() => Measured?.Invoke(times));
    });

    public void Stop()
    {
        lock (_lock)
        {
            _stopping = true;
            Monitor.Pulse(_lock);
        }
    }

    public void Dispose()
    {
        Stop();
        _thread.Join(TimeSpan.FromSeconds(5));
    }

    private void Enqueue(Action<RemoteSession> work)
    {
        lock (_lock)
        {
            _work.Enqueue(work);
            Monitor.Pulse(_lock);
        }
    }

    private void Run()
    {
        try { RunConnected(); }
        finally { _workerExited.TrySetResult(); }
    }

    private void RunConnected()
    {
        RemoteSession? session = null;
        try
        {
            session = RemoteSession.Connect(_info);
            var world = new GameplayWorld(session);
            _world = world;
            SceneSnapshot snapshot = SceneReader.Read(world);
            _navigationSceneCamera = snapshot.ScenePose;
            var initialStatus = session.Control.Status();
            _supportsMarquee = initialStatus.SupportsViewportRectanglePick;
            _renderDocAttached = initialStatus.RenderDocAttached;
            _supportsGiDebugView = initialStatus.SupportsGiDebugView;
            _log.Write("connected: port " + _info.Port + ", " + snapshot.Entities.Count + " entities");
            _post(() => Connected?.Invoke(snapshot));
            ReadSceneNavigation(session, 0);
            OpenDocument(session);
        }
        catch (Exception e)
        {
            session?.Dispose();
            _log.Write("connect failed: " + e.Message);
            _post(() => Failed?.Invoke(e.Message));
            return;
        }
        using (session)
        {
            try
            {
                Loop(session);
            }
            catch (Exception e)
            {
                _log.Write("session failed: " + e.Message);
                _post(() => Failed?.Invoke(e.Message));
            }
        }
    }

    private void Loop(RemoteSession session)
    {
        while (true)
        {
            Action<RemoteSession>? work = null;
            (EditorCamera Camera, long InputTicks, int Count, long Intent)? camera = null;
            (float Dx, float Dy, long InputTicks, int Count)? drag = null;
            PendingGizmoSample? gizmoBatch = null;
            (EntityGuid Node, LocalTransform Local, long Lifetime)? transformPreview = null;
            (GroupGrab Grab, float Amount, Vector2? PlanarDelta, bool Snap)? groupSample = null;
            bool interacting;  // a pointer interaction is using the wire: its latency wins over the status poll
            lock (_lock)
            {
                // A pending drag offset waits for its BeginDrag (queued work) to have run.
                while (!_stopping && _work.Count == 0 && _pendingCamera is null && _pendingCameraMotion.Count == 0 &&
                       !(_pendingDrag is not null && _dragActive) &&
                       !(_pendingGizmo is { } gp && _gizmoActive && gp.Epoch == _activeGizmoEpoch) &&
                       _pendingTransformPreview is null && _pendingGroup is null)
                {
                    if (!Monitor.Wait(_lock, TimeSpan.FromMilliseconds(PollMilliseconds))) break;  // Plan 0068 M2: time to poll
                }
                interacting = _dragActive || _gizmoActive || _requestedGroup is not null || _pendingTransformPreview is not null;
                if (_stopping) return;
                if (_pendingGizmo is { } staleGizmo && staleGizmo.Epoch < _activeGizmoEpoch)
                    _pendingGizmo = null;
                if (_pendingCameraMotion.Count != 0)
                    work = SettleCameraMotion;
                else if (_pendingCamera is not null)
                {
                    camera = _pendingCamera;
                    _pendingCamera = null;
                }
                else if (_pendingDrag is not null && _dragActive)
                {
                    drag = _pendingDrag;
                    _pendingDrag = null;
                }
                else if (_pendingGizmo is { } readyGizmo && _gizmoActive && readyGizmo.Epoch == _activeGizmoEpoch)
                {
                    gizmoBatch = readyGizmo;
                    _pendingGizmo = null;
                }
                else if (_pendingTransformPreview is not null)
                {
                    transformPreview = _pendingTransformPreview;
                    _pendingTransformPreview = null;
                }
                else if (_work.Count > 0)
                {
                    work = _work.Dequeue();
                }
                else if (_pendingGroup is not null)
                {
                    groupSample = _pendingGroup;
                    _pendingGroup = null;
                }
            }
            if (groupSample is { } sample) PreviewGroup(session, sample.Grab, sample.Amount, sample.PlanarDelta, sample.Snap);
            if (gizmoBatch is { } batch) PreviewGizmo(session, batch);
            if (transformPreview is { } tPreview) ApplyLocalTransformPreview(session, tPreview.Node, tPreview.Local, tPreview.Lifetime);
            if (drag is { } offset)
            {
                WriteDrag(session, offset.Dx, offset.Dy, offset.InputTicks, offset.Count);
                bool more;
                lock (_lock) more = _pendingDrag is not null;
                if (!more) CloseUnseenWrite(session);  // nothing follows to date it: ask once
            }
            if (camera is { } update)
            {
                ulong? request;
                lock (_lock)
                    request = update.Intent == _cameraIntent ? session.Send("control.setViewportCamera",
                        JsonValue.NewObject().Set("camera", Codec.Encode(SceneReader.ToViewportCamera(update.Camera.Pose())))) : null;
                if (request is null) continue;
                if (session.AwaitResult(request.Value) is not { IsNull: true })
                    throw new RemoteException(RemoteError.ProtocolError, "viewport camera write outcome unknown");
                _confirmedEditorCamera = update.Camera;
                _navigationUncertain = false;
                double ack = Stopwatch.GetElapsedTime(update.InputTicks).TotalMilliseconds;
                double? frame = null;
                if (_measureLatency)
                {
                    // The Runtime answers between frames (main.cpp: runFrame, then poll): the set was
                    // answered after frame N, so the next status is answered after frame N+1 -- the first
                    // frame drawn from the camera (submitted for presentation).
                    _ = session.Control.Status();
                    frame = Stopwatch.GetElapsedTime(update.InputTicks).TotalMilliseconds;
                }
                _log.Write(string.Format(CultureInfo.InvariantCulture, "camera set coalesced {0} input->ack {1:F1} ms{2}",
                                         update.Count, ack,
                                         frame is double f ? string.Format(CultureInfo.InvariantCulture, " input->frame {0:F1} ms", f) : ""));
                var acked = new CameraAck(ack, frame, update.Count);
                _post(() => CameraAcked?.Invoke(acked));
            }
            work?.Invoke(session);
            if (Stopwatch.GetElapsedTime(_lastPoll).TotalMilliseconds >= PollMilliseconds)
            {
                // Plan 0068 M6: the play state rides the document's poll cadence, but never a pointer interaction's wire.
                if (!interacting) PollStatus(session);
                PollDocument(session);
                if (_persistence.Availability != DocumentAvailability.Legacy &&
                    Stopwatch.GetElapsedTime(_persistenceRead).TotalMilliseconds >= 250)
                    ObservePersistence(session);
                PollPlaytest(session);
            }
        }
    }

    // Plan 0066 M1: one measurement write, without perturbing the next. The submit and a status are pipelined, so both
    // are answered at the same frame boundary, after frame N (the status names N); the write is applied at the start
    // of frame N+1. The next request answered -- the next write's, sent at once, or a status when no input follows --
    // is answered after frame N+1, the first frame drawn with this write: that answer dates it. Latency counts from
    // the oldest input the write coalesced (as Phase 1's camera latency did).
    private void WriteDrag(RemoteSession session, float dx, float dy, long inputTicks, int coalesced)
    {
        Vector3 offset = _dragRight * (dx * _dragUnitsPerPixel) - _dragUp * (dy * _dragUnitsPerPixel);
        var column3 = new Vector4(_dragStart.X + offset.X, _dragStart.Y + offset.Y, _dragStart.Z + offset.Z, _dragStart.W);
        var address = new PropertyAddress(_dragEntity, W.Fields.WorldMatrix.Column3.Component, W.Fields.WorldMatrix.Column3.Id);
        ulong submit = session.Send("connection.submit",
                                    JsonValue.NewObject().Set("command", Codec.Encode(new Atlantis.Gameplay.SetProperty(address, column3))));
        ulong status = session.Send("control.status");
        session.AwaitResult(submit);
        RuntimeStatus answered = Codec.DecodeStatus(session.AwaitResult(status)) ?? throw new InvalidOperationException("a malformed status");
        long now = Stopwatch.GetTimestamp();
        DateUnseenWrite(now);
        double ack = Stopwatch.GetElapsedTime(inputTicks, now).TotalMilliseconds;
        Recorder?.Frame(now, answered.Frame);
        _unseenWrite = (inputTicks, ack, answered.Frame, coalesced);
    }

    // A status answered after the frame that applied the last write dates it; nothing to do without one.
    private void CloseUnseenWrite(RemoteSession session)
    {
        if (_unseenWrite is null) return;
        RuntimeStatus answered = session.Control.Status();
        long now = Stopwatch.GetTimestamp();
        Recorder?.Frame(now, answered.Frame);
        DateUnseenWrite(now);
    }

    private void DateUnseenWrite(long answeredTicks)
    {
        if (_unseenWrite is not { } write) return;
        _unseenWrite = null;
        double toFrame = Stopwatch.GetElapsedTime(write.InputTicks, answeredTicks).TotalMilliseconds;
        Recorder?.Write(new DragWrite(write.InputTicks, write.AckMs, toFrame, write.Frame, write.Coalesced));
        _log.Write(string.Format(CultureInfo.InvariantCulture, "drag write coalesced {0} input->ack {1:F1} ms input->frame {2:F1} ms frame {3}",
                                 write.Coalesced, write.AckMs, toFrame, write.Frame));
    }
}
