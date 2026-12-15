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
    public void SetGizmo(GizmoMode mode, GizmoSpace space, bool snap) => SetGizmo(mode, space, snap, _snapSettings);

    /// <summary>Spec 0189 R2: updates Gizmo mode, space, snap toggle, and configurable snap increment presets.</summary>
    public void SetGizmo(GizmoMode mode, GizmoSpace space, bool snap, GizmoSnapSettings snapSettings) => Enqueue(session =>
    {
        _gizmoMode = mode;
        _gizmoSpace = space;
        _gizmoSnap = snap;
        _snapSettings = snapSettings;
        SendOverlay(session);
    });

    /// <summary>Plan 0068 M4: the press grabbed <paramref name="axis"/> of the selected node's Gizmo.</summary>
    public void BeginGizmoDrag(GizmoAxis axis)
    {
        lock (_lock)
        {
            if (_stopping) return;
            long epoch = ++_gizmoRecoveryEpoch;
            _pendingGizmo = null;
            ++_queuedGizmoBegins;
            ulong visibility = _visibilityIntent;
            InvalidateGuidesLocked();
            Enqueue(session =>
            {
                try
                {
                    lock (_lock) { if (epoch != _gizmoRecoveryEpoch) return; }
                    PollDocument(session);
                    lock (_lock) { if (epoch != _gizmoRecoveryEpoch) return; }
                    if (_apply?.CanPreview != true) return;
                    if (_gizmo is null || _selected is not EntityGuid node ||
                        !ConfirmHostedPicking(session, visibility) || _hostedMembership?.Pickable(node) == false) return;
                    _gizmoVisibility = visibility;
                    GizmoAvailability availability = _gizmo.Availability(node, _gizmoSpace);
                    GizmoMode mode = GizmoLayout.EffectiveMode(availability, _gizmoMode);
                    GizmoSpace space = GizmoLayout.EffectiveSpace(_transforms.WorldOf(_document!, _tree, node), _gizmoSpace);
                    if (!_gizmo.Begin(node, mode, space, axis, _gizmoSnap, _snapSettings)) return;
                    _previewBatches = 0;
                    lock (_lock)
                    {
                        if (epoch != _gizmoRecoveryEpoch) { _gizmo.Revert(); return; }
                        _gizmoActive = true;
                        _activeGizmoEpoch = epoch;
                    }
                    _log.Write("gizmo begin " + mode + " " + space + " " + axis + " on " + node + " (" + _gizmo.PreviewedDescendants + " descendants previewed)");
                }
                finally
                {
                    lock (_lock)
                    {
                        --_queuedGizmoBegins;
                        if (!_gizmoActive) InvalidateGuidesLocked();
                    }
                }
            });
        }
    }

    /// <summary>Spec 0189 R1: the press grabbed planar Move handle <paramref name="plane"/> of the selected node's Gizmo.</summary>
    public void BeginGizmoPlaneDrag(GizmoPlane plane)
    {
        lock (_lock)
        {
            if (_stopping) return;
            long epoch = ++_gizmoRecoveryEpoch;
            _pendingGizmo = null;
            ++_queuedGizmoBegins;
            ulong visibility = _visibilityIntent;
            InvalidateGuidesLocked();
            Enqueue(session =>
            {
                try
                {
                    lock (_lock) { if (epoch != _gizmoRecoveryEpoch) return; }
                    PollDocument(session);
                    lock (_lock) { if (epoch != _gizmoRecoveryEpoch) return; }
                    if (_apply?.CanPreview != true) return;
                    if (_gizmo is null || _selected is not EntityGuid node ||
                        !ConfirmHostedPicking(session, visibility) || _hostedMembership?.Pickable(node) == false) return;
                    _gizmoVisibility = visibility;
                    GizmoAvailability availability = _gizmo.Availability(node, _gizmoSpace);
                    GizmoMode mode = GizmoLayout.EffectiveMode(availability, _gizmoMode);
                    if (mode != GizmoMode.Translate) return;
                    GizmoSpace space = GizmoLayout.EffectiveSpace(_transforms.WorldOf(_document!, _tree, node), _gizmoSpace);
                    if (!_gizmo.BeginPlanar(node, space, plane, _gizmoSnap, _snapSettings)) return;
                    _previewBatches = 0;
                    lock (_lock)
                    {
                        if (epoch != _gizmoRecoveryEpoch) { _gizmo.Revert(); return; }
                        _gizmoActive = true;
                        _activeGizmoEpoch = epoch;
                    }
                    SendOverlay(session);
                    _log.Write("gizmo begin planar " + space + " " + plane + " on " + node + " (" + _gizmo.PreviewedDescendants + " descendants previewed)");
                }
                finally
                {
                    lock (_lock)
                    {
                        --_queuedGizmoBegins;
                        if (!_gizmoActive) InvalidateGuidesLocked();
                    }
                }
            });
        }
    }

    /// <summary>Plan 0068 M4: the drag amount from the press (units, a factor or radians); batches coalesce like the camera's.</summary>
    public void GizmoDragTo(float amount, long inputTicks, bool? effectiveSnap = null)
    {
        lock (_lock)
        {
            if (_gizmoBlocked) return;
            long epoch = _gizmoRecoveryEpoch;
            int count = _pendingGizmo is { } pending && pending.Epoch == epoch ? pending.Count + 1 : 1;
            long first = _pendingGizmo is { } p && p.Epoch == epoch ? p.Ticks : inputTicks;
            _pendingGizmo = new PendingGizmoSample(amount, null, effectiveSnap ?? _gizmoSnap, epoch, first, count);
            Monitor.Pulse(_lock);
        }
    }

    /// <summary>Spec 0189 R1/R2: coalesced planar Move drag sample along the active plane's (U, V) axes.</summary>
    public void GizmoPlaneDragTo(Vector2 deltaUV, bool effectiveSnap, long inputTicks)
    {
        lock (_lock)
        {
            if (_gizmoBlocked) return;
            long epoch = _gizmoRecoveryEpoch;
            int count = _pendingGizmo is { } pending && pending.Epoch == epoch ? pending.Count + 1 : 1;
            long first = _pendingGizmo is { } p && p.Epoch == epoch ? p.Ticks : inputTicks;
            _pendingGizmo = new PendingGizmoSample(0.0f, deltaUV, effectiveSnap, epoch, first, count);
            Monitor.Pulse(_lock);
        }
    }

    /// <summary>Plan 0068 M4: the release -- the last batch is written, then the final matrix commits as one authoring transaction.</summary>
    public void EndGizmoDrag(float amount, long inputTicks, bool? effectiveSnap = null)
    {
        long epoch;
        lock (_lock) epoch = _gizmoRecoveryEpoch;
        GizmoDragTo(amount, inputTicks, effectiveSnap);
        Enqueue(session =>
        {
            lock (_lock) { if (epoch != _gizmoRecoveryEpoch || epoch != _activeGizmoEpoch) return; _gizmoActive = false; }
            ReleaseGizmo(session);
            lock (_lock) InvalidateGuidesLocked();
        });
    }

    /// <summary>Spec 0189 R1/R2: commits a planar Move drag as one Transform.localPosition authoring transaction.</summary>
    public void EndGizmoPlaneDrag(Vector2? deltaUV, bool effectiveSnap, long inputTicks)
    {
        long epoch;
        lock (_lock) epoch = _gizmoRecoveryEpoch;
        if (deltaUV is Vector2 uv) GizmoPlaneDragTo(uv, effectiveSnap, inputTicks);
        Enqueue(session =>
        {
            lock (_lock) { if (epoch != _gizmoRecoveryEpoch || epoch != _activeGizmoEpoch) return; _gizmoActive = false; }
            ReleaseGizmo(session);
            lock (_lock) InvalidateGuidesLocked();
        });
    }

    /// <summary>Spec 0189 R1: cancels an active single-object axis or planar Gizmo drag, reverting Runtime preview with zero commit.</summary>
    public void CancelGizmoDrag() => CancelGizmoForLeave();

    public long? BeginGroupGizmo(GroupGizmoSnapshot shown, GizmoAxis axis) =>
        BeginGroupGizmoCore(shown, axis, plane: null);

    /// <summary>Spec 0189 R1: starts a multi-selection World planar Move drag.</summary>
    public long? BeginGroupPlaneGizmo(GroupGizmoSnapshot shown, GizmoPlane plane) =>
        shown.Mode == GizmoMode.Translate ? BeginGroupGizmoCore(shown, axis: null, plane) : null;

    private long? BeginGroupGizmoCore(GroupGizmoSnapshot shown, GizmoAxis? axis, GizmoPlane? plane)
    {
        lock (_lock)
        {
            if (_stopping || _gizmoActive || _batchSettling || _duplicateBatchQueued || _groupSettling || _requestedGroup is not null ||
                shown.Lifetime != MeshDocumentLifetime || shown.Selection != _requestedSelectionGeneration) return null;
            var grab = new GroupGrab(++_nextGroupGrab, shown, axis, plane, _visibilityIntent);
            _requestedGroup = grab;
            InvalidateGuidesLocked();
            Enqueue(session =>
            {
                if (!GroupCurrent(grab)) return;
                GroupGizmo? fresh = ReadGroupPlacement(session);
                if (!GroupCurrent(grab) || !GroupFilterAllows() || !ConfirmHostedPicking(session, grab.Visibility) ||
                    (_hostedMembership is not null && !_selectedNodes.All(_hostedMembership.Pickable)) ||
                    fresh is null || !shown.Placement.SameLayout(fresh) ||
                    shown.Mode != _gizmoMode || shown.Snap != _gizmoSnap)
                {
                    CancelGroupGizmo(grab.Id);
                    GroupNotice(shown.Lifetime, "The group placement changed. Grab the refreshed Gizmo again.");
                    return;
                }
                _groupGrab = grab;
                SendOverlay(session);
            });
            return grab.Id;
        }
    }

    public void MoveGroupGizmo(long id, float amount, bool? effectiveSnap = null)
    {
        lock (_lock)
        {
            if (_groupSettling || _requestedGroup is not { } grab || grab.Id != id) return;
            _pendingGroup = (grab, amount, null, effectiveSnap ?? grab.View.Snap);
            Monitor.Pulse(_lock);
        }
    }

    /// <summary>Spec 0189 R1/R2: previews a multi-selection planar Move drag sample.</summary>
    public void MoveGroupPlaneGizmo(long id, Vector2 deltaUV, bool effectiveSnap)
    {
        lock (_lock)
        {
            if (_groupSettling || _requestedGroup is not { } grab || grab.Id != id) return;
            _pendingGroup = (grab, 0.0f, deltaUV, effectiveSnap);
            Monitor.Pulse(_lock);
        }
    }

    public bool CancelGroupGizmo(long? id = null)
    {
        lock (_lock)
        {
            if (_requestedGroup is not { } grab || (id is long specific && grab.Id != specific)) return false;
            _requestedGroup = null;
            _pendingGroup = null;
            InvalidateGuidesLocked();
            Enqueue(session =>
            {
                RetireGroup(grab);
                SendOverlay(session, retiring: grab);
            });
            _post(() => GroupGrabEnded?.Invoke(grab.Id));
            return true;
        }
    }

    public void EndGroupGizmo(long id, float amount, bool? effectiveSnap = null)
    {
        lock (_lock)
        {
            if (_groupSettling || _requestedGroup is not { } grab || grab.Id != id) return;
            _groupSettling = true;
            _pendingGroup = null;
            HierarchyFilter filter = _hierarchyFilter;
            bool snap = effectiveSnap ?? grab.View.Snap;
            Enqueue(session =>
            {
                try { ReleaseGroup(session, grab, amount, planarDelta: null, snap, filter); }
                finally
                {
                    lock (_lock)
                    {
                        if (ReferenceEquals(_requestedGroup, grab)) _requestedGroup = null;
                        _groupSettling = false;
                        InvalidateGuidesLocked();
                    }
                    _post(() => GroupGrabEnded?.Invoke(grab.Id));
                }
            });
        }
    }

    /// <summary>Spec 0189 R1/R2: commits a multi-selection planar Move drag as one atomic BatchPropertyEdit.</summary>
    public void EndGroupPlaneGizmo(long id, Vector2 deltaUV, bool effectiveSnap)
    {
        lock (_lock)
        {
            if (_groupSettling || _requestedGroup is not { } grab || grab.Id != id) return;
            _groupSettling = true;
            _pendingGroup = null;
            HierarchyFilter filter = _hierarchyFilter;
            Enqueue(session =>
            {
                try { ReleaseGroup(session, grab, 0.0f, deltaUV, effectiveSnap, filter); }
                finally
                {
                    lock (_lock)
                    {
                        if (ReferenceEquals(_requestedGroup, grab)) _requestedGroup = null;
                        _groupSettling = false;
                        InvalidateGuidesLocked();
                    }
                    _post(() => GroupGrabEnded?.Invoke(grab.Id));
                }
            });
        }
    }

    /// <summary>
    /// Spec 0189 R3: drops 1–64 selected topmost roots onto the nearest non-self pickable surface below each subtree's
    /// mesh AABB bottom (or world origin for non-renderables) in ONE atomic transaction and ONE Undo/Redo step.
    /// </summary>
    public void DropSelectionToSurface(IReadOnlyList<HierarchyRow> rows, ulong selection, long lifetime, Action<string>? settled = null)
    {
        IReadOnlyList<HierarchyRow> snapshotRows = rows.ToArray();
        ulong visibility;
        lock (_lock)
        {
            if (_stopping || lifetime != MeshDocumentLifetime || selection != _requestedSelectionGeneration)
            {
                if (settled is not null) _post(() => settled("Drop to Surface canceled: selection or document changed."));
                return;
            }
            visibility = _visibilityIntent;
        }
        Enqueue(session =>
        {
            string report = "Drop to Surface refused.";
            try
            {
                bool Current()
                {
                    lock (_lock)
                    {
                        return !_stopping && lifetime == MeshDocumentLifetime &&
                               selection == _requestedSelectionGeneration &&
                               RowsCurrent(snapshotRows, selection) &&
                               !_gizmoActive && _requestedGroup is null && !_batchSettling && !_groupSettling;
                    }
                }
                if (!Current() || _document is null || _apply is null)
                {
                    report = "Drop to Surface refused: finish the active gesture or refresh selection.";
                    _post(() => EditNotice?.Invoke(report));
                    return;
                }
                PollDocument(session, pollApply: false);
                if (!Current())
                {
                    report = "Drop to Surface refused: selection or document changed.";
                    _post(() => EditNotice?.Invoke(report));
                    return;
                }
                if (!_apply.CanPreview)
                {
                    report = "Drop to Surface: apply the current document before dropping to surface.";
                    _post(() => EditNotice?.Invoke(report));
                    return;
                }
                if (!GroupFilterAllows())
                {
                    report = "Selected nodes are hidden. Locate selection to edit them.";
                    _post(() => EditNotice?.Invoke(report));
                    return;
                }
                if (!ConfirmHostedPicking(session, visibility))
                {
                    report = "Drop to Surface refused: viewport visibility changed.";
                    _post(() => EditNotice?.Invoke(report));
                    return;
                }

                // Collect topmost roots + their subtrees and query Runtime world bounds in <= 64-entity batches.
                IReadOnlyList<EntityGuid> topmost = DropToSurface.TopmostRoots(_tree, _selectedNodes);
                var queryEntities = new List<EntityGuid>();
                var seen = new HashSet<EntityGuid>();
                foreach (EntityGuid root in topmost)
                {
                    if (seen.Add(root)) queryEntities.Add(root);
                    foreach (EntityGuid d in _tree.DescendantsOf(root))
                        if (seen.Add(d)) queryEntities.Add(d);
                }
                var boundsByEntity = new Dictionary<EntityGuid, ViewportBounds>(queryEntities.Count);
                const int maxBatch = 64;
                for (int offset = 0; offset < queryEntities.Count; offset += maxBatch)
                {
                    EntityGuid[] chunk = queryEntities.Skip(offset).Take(maxBatch).ToArray();
                    ViewportNavigationResult nav = session.Control.ViewportNavigation(chunk);
                    if (nav.Value is ViewportNavigation value)
                    {
                        foreach (ViewportBounds bound in value.Bounds)
                            boundsByEntity[bound.Entity] = bound;
                    }
                    else if (nav.Error?.Code == ViewportNavigationError.TargetUnavailable && chunk.Length > 1)
                    {
                        // Retry individually if one descendant is absent from the Runtime projection.
                        foreach (EntityGuid single in chunk)
                        {
                            ViewportNavigationResult singleNav = session.Control.ViewportNavigation([single]);
                            if (singleNav.Value is ViewportNavigation sv)
                            {
                                foreach (ViewportBounds bound in sv.Bounds)
                                    boundsByEntity[bound.Entity] = bound;
                            }
                        }
                    }
                }

                DropPlanResult planned = DropToSurface.Plan(
                    _document,
                    _tree,
                    _transforms,
                    _selectedNodes,
                    boundsByEntity,
                    (origin, direction) =>
                    {
                        RaycastResult ray = ViewportRaycast(session, new Ray(origin, direction));
                        return ray.Hit is RayHit h ? new DropSurfaceHit(h.Entity, h.Distance) : null;
                    });

                report = planned.Summary;
                if (planned.Plan.Refusal is not null)
                {
                    _log.Write("drop to surface: " + report);
                    _post(() => EditNotice?.Invoke(report));
                    return;
                }
                if (!Current() || !ConfirmHostedPicking(session, visibility))
                {
                    report = "Drop to Surface canceled: scene context changed before commit.";
                    _post(() => EditNotice?.Invoke(report));
                    return;
                }

                long start = Stopwatch.GetTimestamp();
                EditRecorder? recorder = EditRecorder.Begin(_document, _tree, planned.Plan);
                IReadOnlyList<CommandFailure> failures = _apply.Commit(planned.Plan.Commands);
                double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (failures.Count > 0)
                {
                    report = "Drop to Surface refused by the document: " + failures[0].Error;
                    _log.Write("drop to surface: " + report);
                    _post(() => EditNotice?.Invoke(report));
                    PollDocument(session);
                    PostInspector();
                    return;
                }
                _commitTicks = start;
                _log.Write(string.Format(CultureInfo.InvariantCulture,
                    "drop to surface: {0} ({1} command(s) in {2:F1} ms)", report, planned.Plan.Commands.Count, ms));
                RecordEdit(recorder, failures);
                PollDocument(session);
                SendOverlay(session);
                PostInspector();
                _post(() => EditNotice?.Invoke(report));
            }
            finally
            {
                if (settled is not null)
                {
                    string finalReport = report;
                    _post(() => settled(finalReport));
                }
            }
        });
    }

    private bool GroupCurrent(GroupGrab grab)
    {
        lock (_lock)
            return ReferenceEquals(grab, _requestedGroup) && !_stopping &&
                grab.View.Lifetime == MeshDocumentLifetime && grab.View.Selection == _requestedSelectionGeneration &&
                grab.Visibility == _visibilityIntent;
    }

    private bool GroupFilterAllows()
    {
        HierarchyFilter filter;
        lock (_lock) filter = _hierarchyFilter;
        return filter.IncludesSelection(_tree, _selectedNodes, _hierarchyLightKinds);
    }

    private void RetireGroup(GroupGrab grab)
    {
        if (!ReferenceEquals(grab, _groupGrab)) return;
        _groupGrab = null;
        _groupPreview = null;
    }

    private void GroupNotice(long lifetime, string notice) =>
        _post(() => { if (lifetime == MeshDocumentLifetime) EditNotice?.Invoke(notice); });

    private GroupGizmo? ReadGroupPlacement(RemoteSession session)
    {
        if (!_groupWritable || _selectedNodes.Count < 2 || _document is not RemoteAuthoringDocument document ||
            ReadOrderRevision(document) is not ulong before) return null;
        long lifetime = MeshDocumentLifetime;
        var basis = GroupGizmo.Read(document, _tree, _selectedNodes);
        var events = document.ObserveEvents();
        ulong? after = ReadOrderRevision(document);
        if (events is { Count: > 0 }) PollDocument(session, events, pollApply: false, refreshOverlay: false);
        return events is not null && before == after && lifetime == MeshDocumentLifetime && basis is not null &&
            basis.IsCurrent(_tree, preview: true, checkStamps: true) &&
            basis.Targets.All(target => target.IsCurrent(_tree, checkStamp: true)) ? basis : null;
    }

    private void PreviewGroup(RemoteSession session, GroupGrab grab, float amount, Vector2? planarDelta, bool snap)
    {
        if (!ReferenceEquals(_groupGrab, grab) || !GroupCurrent(grab)) return;
        var view = grab.View;
        _groupPreview = grab.Plane is GizmoPlane plane
            ? view.Placement.SolvePlanar(plane, planarDelta ?? Vector2.Zero, snap, _snapSettings)
            : view.Placement.Solve(view.Mode, grab.Axis!.Value, amount, snap, _snapSettings);
        string notice = _groupPreview.Refusal ?? "Group Gizmo preview · Apply updates scene geometry.";
        _post(() =>
        {
            if (GroupCurrent(grab)) EditNotice?.Invoke(notice);
        });
        SendOverlay(session);
    }

    private void ReleaseGroup(RemoteSession session, GroupGrab grab, float amount, Vector2? planarDelta, bool snap, HierarchyFilter filter)
    {
        if (!ReferenceEquals(_groupGrab, grab) || !GroupCurrent(grab)) return;
        RetireGroup(grab);
        SendOverlay(session, retiring: grab);
        if (!GroupCurrent(grab) || !ConfirmHostedPicking(session, grab.Visibility)) return;
        var view = grab.View;
        GroupGizmoSample result = grab.Plane is GizmoPlane plane
            ? view.Placement.SolvePlanar(plane, planarDelta ?? Vector2.Zero, snap, _snapSettings)
            : view.Placement.Solve(view.Mode, grab.Axis!.Value, amount, snap, _snapSettings);
        if (result.Refusal is string refusal)
        {
            GroupNotice(view.Lifetime, refusal);
            return;
        }
        string label = view.Mode + " group";
        var edit = new BatchPropertyEdit(label, view.Placement.Targets, result.Writes, view.Placement);
        var settled = SettlePropertyBatch(session, edit, forward: true, view.Lifetime, view.Selection, grab, filter,
            sendGuard: () => grab.Visibility == _visibilityIntent);
        string notice = settled.Notice;
        bool recorded = false;
        if (settled.State == BatchReplayState.Committed && result.Writes.Count > 0 &&
            view.Lifetime == MeshDocumentLifetime && _history is { } history && _historyTarget is { } target)
        {
            history.Record(new EditTransaction(label, result.Writes, new EditEntry[] { edit }),
                target.Committed(Array.Empty<CommandFailure>()));
            history.Update();
            recorded = true;
        }
        PostHistory(view.Lifetime);
        if (recorded) notice = ApplyVerifiedEdit(view.Lifetime, notice, publishStatus: false);
        GroupNotice(view.Lifetime, notice);
        PostApplyState(view.Lifetime);
        PollDocument(session, pollApply: false, refreshInspector: false, refreshOverlay: false);
        PostInspector();
        SendOverlay(session);
    }

    public void PreviewLocalTransform(EntityGuid node, LocalTransform local, long lifetime)
    {
        lock (_lock)
        {
            if (_stopping || _gizmoBlocked || lifetime != MeshDocumentLifetime) return;
            _pendingTransformPreview = (node, local, lifetime);
            Monitor.Pulse(_lock);
        }
    }

    /// <summary>Spec 0188 R2: clears an active Inspector axis scrub preview, optionally reverting Runtime World matrices.</summary>
    public void CancelLocalTransformPreview(bool restore = true)
    {
        lock (_lock) _pendingTransformPreview = null;
        Enqueue(session =>
        {
            if (_activeTransformPreview is not { } active) return;
            _activeTransformPreview = null;
            if (restore && _apply?.CanPreview == true && active.Lifetime == MeshDocumentLifetime &&
                _previewSession is not null)
            {
                new RuntimeWorldPreview(() => _previewSession).Write(active.Baseline);
                SendOverlay(session);
            }
        });
    }

    private void ApplyLocalTransformPreview(RemoteSession session, EntityGuid node, LocalTransform previewLocal, long lifetime)
    {
        if (_document is null || _apply?.CanPreview != true || lifetime != MeshDocumentLifetime ||
            _selected != node || !_tree.Contains(node) || _previewSession is null)
            return;
        if (_activeTransformPreview is not { } active || active.Node != node || active.Lifetime != lifetime)
        {
            float[] startWorld = _transforms.WorldOf(_document, _tree, node);
            var baseline = new List<(EntityGuid Node, float[] CommittedWorld)> { (node, startWorld) };
            IReadOnlyList<EntityGuid> descendants = _tree.DescendantsOf(node);
            if (descendants.Count <= GizmoDragController.MaxPreviewDescendants &&
                TransformMath.InverseAffine(startWorld) is not null)
            {
                foreach (EntityGuid d in descendants)
                    baseline.Add((d, _transforms.WorldOf(_document, _tree, d)));
            }
            active = (node, lifetime, baseline);
            _activeTransformPreview = active;
        }
        float[] parentWorld = _tree.ParentOf(node) is EntityGuid parent
            ? _transforms.WorldOf(_document, _tree, parent)
            : WorldMatrices.Identity();
        float[] newWorld = WorldMatrices.Multiply(parentWorld, WorldMatrices.ComposeLocal(previewLocal));
        var writes = new List<(EntityGuid Node, float[] World)>(active.Baseline.Count) { (node, newWorld) };
        if (active.Baseline.Count > 1 && TransformMath.InverseAffine(active.Baseline[0].CommittedWorld) is float[] startInverse)
        {
            float[] delta = WorldMatrices.Multiply(newWorld, startInverse);
            for (int i = 1; i < active.Baseline.Count; ++i)
                writes.Add((active.Baseline[i].Node, WorldMatrices.Multiply(delta, active.Baseline[i].CommittedWorld)));
        }
        new RuntimeWorldPreview(() => _previewSession).Write(writes);
        SendOverlay(session);
    }

    /// <summary>A name draft commits only while its selection and last observed value are current.</summary>
    public sealed record AlignmentView(long Id, bool Active, bool Busy, bool CanConfirm, string Notice,
        EntityGuid? Target = null);
    private sealed class AlignmentOperation(long id, EntityGuid node, long lifetime, ulong selection, Action<AlignmentView> report)
    {
        public long Id { get; } = id;
        public EntityGuid Node { get; } = node;
        public long Lifetime { get; } = lifetime;
        public ulong Selection { get; } = selection;
        public Action<AlignmentView> Report { get; } = report;
        public bool Busy = true;
        public bool Confirming;
        public (long Camera, (int Width, int Height) Extent, ulong ExtentRevision)? ConfirmView;
        public AlignmentStamp? Stamp;
        public ulong Visibility;
        public PlacementRay? SourceSample, TargetSample;
        public AlignmentBasis? Source, Target;
        public SurfaceAlignmentSolution? Solution;
    }
    private sealed record AlignmentStamp(DocumentToken Document, ApplyId Apply, ulong Generation);
    private sealed record AlignmentBasis(AlignmentFace Face, GroupGizmo Transform, BatchPropertyTarget Mesh);
    private AlignmentOperation? _alignment;
    private (AlignmentOperation Operation, OverlayGroup Group)? _alignmentOverlay;
    private long _nextAlignment;

    private bool AlignmentCurrentLocked(AlignmentOperation op) =>
        ReferenceEquals(op,_alignment) && !_stopping && op.Lifetime == MeshDocumentLifetime &&
        op.Selection == _requestedSelectionGeneration && op.Visibility == _visibilityIntent && !_visibilityUnknown &&
        (!op.Confirming || !_navigationUncertain &&
          op.ConfirmView == (_cameraIntent,_viewportExtent,_viewportExtentRevision));

    public long? BeginAlignment(EntityGuid node, long lifetime, ulong selection, Action<AlignmentView> report)
    {
        lock (_lock)
        {
            if (_stopping || _alignment is not null || _groupSettling || _gizmoActive ||
                _batchSettling || _duplicateBatchQueued || lifetime != MeshDocumentLifetime ||
                selection != _requestedSelectionGeneration || _navigationUncertain) return null;
            var op = new AlignmentOperation(++_nextAlignment,node,lifetime,selection,report) { Visibility = _visibilityIntent };
            _alignment = op;
            Enqueue(session =>
            {
                if (!_groupWritable || _selected != op.Node || !GroupFilterAllows() ||
                    ReadAlignmentStamp(session) is not { } stamp)
                {
                    EndAlignment(session,op,"Apply the current writable document before aligning.");
                    return;
                }
                op.Stamp = stamp;
                ShowAlignment(op,"Pick a rectangular face on the selected object.");
            });
            return op.Id;
        }
    }

    private AlignmentStamp? ReadAlignmentStamp(RemoteSession session)
    {
        if (_document is not RemoteAuthoringDocument document ||
            document.ObserveEvents() is not { } events) return null;
        PollDocument(session,events,pollApply:false,refreshInspector:false,refreshOverlay:false,refreshHierarchy:false);
        var info = session.Authoring.DocumentState();
        var apply = document.ApplyStatus();
        if (!info.IsOk || info.Value is not { Provenance: Provenance.HandAuthored } state ||
            !apply.IsOk || apply.Value is not { Projection: { } projected } snapshot ||
            snapshot.CurrentDocumentRevision != state.Token.DocumentRevision ||
            projected.Receipt.DocumentRevision != state.Token.DocumentRevision ||
            snapshot.Request?.State is ApplyState.Pending or ApplyState.Failed or ApplyState.Superseded ||
            _apply?.Status is ApplyStatus.Applying or ApplyStatus.PendingPaused or ApplyStatus.Unknown or ApplyStatus.Failed or ApplyStatus.NeedsApply ||
            session.Control.Status().SceneGeneration != projected.Generation)
            return null;
        return new(state.Token,projected.Receipt.Id,projected.Generation);
    }

    private AlignmentBasis? ReadAlignmentBasis(AlignmentFace face)
    {
        if (_document is not RemoteAuthoringDocument document ||
            GroupGizmo.ReadSingle(document,_tree,face.Entity) is not { } transform ||
            SceneSchema.AddressOf(document.Schema,face.Entity,"Renderable","meshAsset") is not SceneAddress address ||
            document.GetProperty(address) is not PropertyValue value || !value.TryGetAsset(out AssetGuid mesh) ||
            mesh != face.Mesh || _tree.IncarnationOf(face.Entity) is not { } node ||
            _tree.ComponentIncarnationOf(address) is not { } component ||
            _tree.PropertyStamp(address) is not { } stamp ||
            !SurfaceAlignment.MatchesAuthored(face,transform.SingleBaseline().World))
            return null;
        return new(face,transform,new(address,value,node,component,stamp));
    }

    private bool AlignmentBasisCurrent(AlignmentBasis basis) =>
        basis.Mesh.IsCurrent(_tree,checkStamp:true) &&
        basis.Transform.IsCurrent(_tree,preview:true,checkStamps:true) &&
        basis.Transform.Targets.All(target => target.IsCurrent(_tree,checkStamp:true));

    private void ShowAlignment(AlignmentOperation op, string notice, bool available = false)
    {
        lock (_lock)
        {
            if (!AlignmentCurrentLocked(op)) return;
            op.Busy = false;
        }
        EntityGuid? target = op.Target?.Face.Entity;
        _post(() =>
        {
            lock (_lock)
                if (!ReferenceEquals(_alignment,op) || op.Busy) return;
            op.Report(new(op.Id,true,false,available,notice,target));
        });
    }

    public void CancelAlignment(long id)
    {
        lock (_lock)
        {
            if (_alignment is not { } op || op.Id != id) return;
            _alignment = null;
            Enqueue(session => ClearAlignmentOverlay(session,op));
        }
    }

    private void EndAlignment(RemoteSession session, AlignmentOperation op, string notice)
    {
        bool current;
        lock (_lock)
        {
            current = ReferenceEquals(_alignment,op);
            if (current) _alignment = null;
        }
        ClearAlignmentOverlay(session,op);
        if (current) _post(() => op.Report(new(op.Id,false,false,false,notice)));
    }

    private bool ClearAlignmentOverlay(RemoteSession session, AlignmentOperation op)
    {
        if (_alignmentOverlay is not { } shown || !ReferenceEquals(shown.Operation,op)) return true;
        _alignmentOverlay = null;
        bool accepted = false;
        SendOverlay(session, observeAdmission: result => accepted = result);
        if (!accepted) session.Control.SetViewportOverlay(null);
        return accepted;
    }

    private bool QueueAlignment(long id, Action<RemoteSession,AlignmentOperation> action)
    {
        lock (_lock)
        {
            if (_alignment is not { } op || op.Id != id || op.Busy || op.Confirming || !AlignmentCurrentLocked(op))
                return false;
            op.Busy = true;
            Enqueue(session => action(session,op));
            return true;
        }
    }

    private static Ray AlignmentRay(PlacementRay sample) => new(sample.Ray.Origin,sample.Ray.Direction);
    public bool PickAlignment(long id, PlacementRay sample, double gap) => QueueAlignment(id,(session,op) =>
    {
        bool Current()
        {
            lock (_lock) return AlignmentCurrentLocked(op) && PlacementViewCurrent(sample);
        }
        if (!Current()) { EndAlignment(session,op,"Viewport changed. Start alignment again."); return; }
        if (!ClearAlignmentOverlay(session,op) || op.Stamp is not { } stamp || ReadAlignmentStamp(session) != stamp ||
            op.Source is { } oldSource && !AlignmentBasisCurrent(oldSource))
        { EndAlignment(session,op,"The document or projection changed. Pick the faces again."); return; }

        Ray[] rays = op.SourceSample is { } saved ? [AlignmentRay(saved),AlignmentRay(sample)] : [AlignmentRay(sample)];
        var result = ViewportAlignmentFaces(session, rays);
        if (!Current() || ReadAlignmentStamp(session) != stamp)
        { EndAlignment(session,op,"The view or projection changed. Pick the faces again."); return; }
        if (result.Value is not { } observed || observed.SceneGeneration != stamp.Generation)
        {
            op.Target = null;
            op.TargetSample = null;
            op.Solution = null;
            if (result.Error?.Code == AlignmentFaceError.Unsupported)
                EndAlignment(session,op,"Surface alignment requires a compatible Runtime.");
            else if (op.Source is not null && result.Error?.RayIndex is not 1)
                EndAlignment(session,op,"The moving face changed. Pick the faces again.");
            else ShowAlignment(op,"Face pick refused: " + (result.Error?.Code.ToString() ?? "projection changed") + ".");
            return;
        }
        AlignmentFace face = observed.Faces[^1];
        if (ViewportMeshPlacement.HitPosition(sample,new(face.Entity,face.Distance)) is null ||
            ReadAlignmentBasis(face) is not { } basis || ReadAlignmentStamp(session) != stamp ||
            !AlignmentBasisCurrent(basis) || !Current())
        { EndAlignment(session,op,"Face is outside the confirmed view or differs from authoring."); return; }

        if (op.Source is null)
        {
            if (face.Entity != op.Node) { ShowAlignment(op,"Pick a face on the selected object."); return; }
            op.Source = basis;
            op.SourceSample = sample;
            ShowAlignment(op,"Moving face recorded. Pick the fixed target face.");
            return;
        }

        if (!op.Source.Face.SameEvidence(observed.Faces[0]))
        { EndAlignment(session,op,"The moving face changed. Pick the faces again."); return; }
        for (EntityGuid? node = face.Entity; node is EntityGuid current; node = _tree.ParentOf(current))
            if (current == op.Node)
            {
                op.Target = null;
                op.TargetSample = null;
                op.Solution = null;
                ShowAlignment(op,"Pick a target outside the moving subtree.");
                return;
            }
        op.Target = basis;
        op.TargetSample = sample;
        UpdateAlignmentPreview(session,op,gap);
    });

    public bool SetAlignmentGap(long id, double gap) => QueueAlignment(id,(session,op) =>
    {
        if (op.Source is null || op.Target is null)
        { ShowAlignment(op,op.Source is null ? "Pick the moving face." : "Pick the fixed target face."); return; }
        UpdateAlignmentPreview(session,op,gap);
    });

    private void UpdateAlignmentPreview(RemoteSession session, AlignmentOperation op, double gap)
    {
        var source = op.Source!;
        var target = op.Target!;
        if (op.Stamp is not { } stamp || ReadAlignmentStamp(session) != stamp ||
            !AlignmentBasisCurrent(source) || !AlignmentBasisCurrent(target))
        { EndAlignment(session,op,"The faces changed. Pick again."); return; }
        var basis = source.Transform.SingleBaseline();
        op.Solution = SurfaceAlignment.Solve(source.Face,target.Face,basis.Local,basis.ParentWorld,gap);
        if (op.Solution is not { } candidate)
        {
            if (!ClearAlignmentOverlay(session,op))
            { EndAlignment(session,op,"Could not restore the ordinary overlay."); return; }
            ShowAlignment(op,"The faces, gap or current transform cannot make a precise seam.");
            return;
        }
        _alignmentOverlay = (op,SurfaceAlignment.Preview(target.Face,candidate));
        bool admitted = false;
        SendOverlay(session,observeAdmission: result => admitted = result);
        if (!admitted || _alignmentOverlay is null)
        { EndAlignment(session,op,"Surface preview could not be displayed."); return; }
        ShowAlignment(op,FormattableString.Invariant($"Preview gap {candidate.Gap:G9} world units. Confirm to move."),true);
    }

    public bool ConfirmAlignment(long id)
    {
        lock (_lock)
        {
            if (_alignment is not { } op || op.Id != id || op.Busy || op.Confirming ||
                !AlignmentCurrentLocked(op) || op.Solution is null) return false;
            op.ConfirmView = (_cameraIntent,_viewportExtent,_viewportExtentRevision);
            op.Busy = op.Confirming = true;
            Enqueue(session => CommitAlignment(session,op));
            return true;
        }
    }

    private void CommitAlignment(RemoteSession session, AlignmentOperation op)
    {
        bool Current()
        {
            lock (_lock) return AlignmentCurrentLocked(op);
        }
        if (!Current() || op.Stamp is not { } stamp || op.Source is not { } source || op.Target is not { } target ||
            op.SourceSample is not { } sourceRay || op.TargetSample is not { } targetRay ||
            op.Solution is not { } candidate || !GroupFilterAllows() || ReadAlignmentStamp(session) != stamp ||
            !AlignmentBasisCurrent(source) || !AlignmentBasisCurrent(target))
        { EndAlignment(session,op,"Alignment expired. Pick the faces again."); return; }

        var result = ViewportAlignmentFaces(session, [AlignmentRay(sourceRay),AlignmentRay(targetRay)]);
        if (result.Value is not { } fresh || fresh.SceneGeneration != stamp.Generation ||
            !fresh.Faces[0].SameEvidence(source.Face) || !fresh.Faces[1].SameEvidence(target.Face) ||
            !ClearAlignmentOverlay(session,op) || ReadAlignmentStamp(session) != stamp ||
            !AlignmentBasisCurrent(source) || !AlignmentBasisCurrent(target) || !Current())
        { EndAlignment(session,op,"The faces or projection changed. Pick again."); return; }

        var positionAddress = SceneSchema.AddressOf(_document!.Schema,op.Node,"Transform","localPosition");
        var position = source.Transform.Targets.SingleOrDefault(item => item.Address == positionAddress);
        if (positionAddress is null || position?.Value is null)
        { EndAlignment(session,op,"The moving position is unavailable."); return; }
        var value = PropertyValue.FromVec3(candidate.Position);
        if (position.Value == value)
        { EndAlignment(session,op,"The position is already aligned."); return; }
        PropertyWrite[] writes = [new(position.Address,position.Value!.Value,value)];
        var edit = new BatchPropertyEdit("Align surfaces",source.Transform.Targets,writes,source.Transform);
        HierarchyFilter filter;
        lock (_lock) filter = _hierarchyFilter;
        var settled = SettlePropertyBatch(session,edit,true,op.Lifetime,op.Selection,filter:filter,
            expectedRevision:stamp.Document.DocumentRevision, sendGuard:() => AlignmentCurrentLocked(op) &&
                AlignmentBasisCurrent(source) && AlignmentBasisCurrent(target), uncertaintyDetail:
                FormattableString.Invariant($" Align {op.Node} to local position {candidate.Position}."));
        string notice = settled.Notice;
        bool recorded = false;
        if (settled.State == BatchReplayState.Committed && op.Lifetime == MeshDocumentLifetime &&
            _history is { } history && _historyTarget is { } historyTarget)
        {
            history.Record(new EditTransaction("Align surfaces",writes,new EditEntry[] { edit }),
                historyTarget.Committed(Array.Empty<CommandFailure>()));
            history.Update();
            recorded = true;
        }
        PostHistory(op.Lifetime);
        if (recorded) notice = ApplyVerifiedEdit(op.Lifetime,notice,publishStatus:false);
        GroupNotice(op.Lifetime,notice);
        PostApplyState(op.Lifetime);
        EndAlignment(session,op,notice);
        PollDocument(session,pollApply:false,refreshInspector:false,refreshOverlay:false);
        PostInspector();
        SendOverlay(session);
    }


    private void ReleaseGizmo(RemoteSession session)
    {
        if (_document is null || _apply is null || _gizmo is null || !_apply.CanPreview) return;
        EntityGuid? node = _selected;
        if (_gizmo.Dragging && !ConfirmHostedPicking(session, _gizmoVisibility))
        {
            _gizmo.Revert();
            SendOverlay(session);
            return;
        }
        EditPlan plan = _gizmo.Release();
        if (plan.Refusal is string reason)
        {
            if (reason != "unchanged")
            {
                _log.Write("gizmo " + plan.Label + " refused: " + reason);
                _post(() => EditNotice?.Invoke(plan.Label + " refused: " + reason));
            }
            SendOverlay(session);
            return;
        }
        long start = Stopwatch.GetTimestamp();
        EditRecorder? recorder = EditRecorder.Begin(_document, _tree, plan);
        IReadOnlyList<CommandFailure> failures = _apply.Commit(plan.Commands);
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (failures.Count > 0)
        {
            if (node is EntityGuid n) _gizmo.RevertRelease(n);
            string why = plan.Label + " refused by the document: " + failures[0].Error;
            _log.Write("gizmo " + why);
            _post(() => EditNotice?.Invoke(why));
            PollDocument(session);
            SendOverlay(session);
            return;
        }
        _log.Write(string.Format(CultureInfo.InvariantCulture, "gizmo {0}: committed in {1:F1} ms after {2} preview batch(es)", plan.Label, ms, _previewBatches));
        _commitTicks = start;
        RecordEdit(recorder, failures);
        PollDocument(session);
        SendOverlay(session);
        PostInspector();
        _post(() => EditNotice?.Invoke(plan.Label));
    }

    // One batch of the drag: the node (and its descendants) previewed on the Runtime World, the overlay following.
    private void PreviewGizmo(RemoteSession session, PendingGizmoSample batch)
    {
        if (_gizmo is null || _apply?.CanPreview != true) return;
        if (batch.PlanarDelta is Vector2 uv) _gizmo.PreviewPlanar(uv, batch.Snap);
        else _gizmo.Preview(batch.Amount, batch.Snap);
        ++_previewBatches;
        SendOverlay(session);
        _log.Write(string.Format(CultureInfo.InvariantCulture, "gizmo batch coalesced {0} input->write {1:F1} ms", batch.Count,
                                 Stopwatch.GetElapsedTime(batch.Ticks).TotalMilliseconds));
    }

    // One edit: planned on this thread against the tree as of now, submitted as one transaction, then an apply.
}
