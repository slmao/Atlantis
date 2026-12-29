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
using Atlantis.Editor.Model.VfxEditor;

namespace Atlantis.Editor;


public sealed partial class EditorWorker : IDisposable
{
    internal bool SupportsMarquee => _supportsMarquee;
    private volatile bool _renderDocAttached;
    internal MarqueeIntent? CaptureMarqueeIntent(ViewportRectangleRequest view, long camera, ulong selection)
    {
        lock (_lock)
        {
            var intent = new MarqueeIntent(view, MeshDocumentLifetime, selection, _hierarchyObservation, camera,
                _viewportExtentRevision, _visibilityIntent);
            return MarqueeCurrentLocked(intent) ? intent : null;
        }
    }

    internal bool MarqueeCurrent(MarqueeIntent intent)
    {
        lock (_lock) return MarqueeCurrentLocked(intent);
    }

    private bool MarqueeCurrentLocked(MarqueeIntent intent) =>
        _supportsMarquee && HierarchyNavigationCurrent(intent.Lifetime, intent.Selection) &&
        intent.Observation == _hierarchyObservation && intent.Camera == _cameraIntent &&
        !_navigationUncertain && _pendingCamera is null && _pendingCameraMotion.Count == 0 &&
        intent.Extent == _viewportExtentRevision &&
        _viewportExtent == ((int)intent.View.Width, (int)intent.View.Height) &&
        intent.Visibility == _visibilityIntent && !_visibilityUnknown &&
        _hostedVisibility is { Presented: true, Owner: not ViewportOwner.Other } state &&
        state.Stamp == intent.View.Stamp && NavigationGeneration == state.Stamp.SceneGeneration;

    internal void PickMarquee(MarqueeIntent intent, CancellationToken canceled,
        Action<IReadOnlyList<(EntityGuid Node, object Identity)>?, string?> completed) => Enqueue(session =>
    {
        const string expired = "The scene or viewport changed. Arm Box Select again.";
        bool Current() => !canceled.IsCancellationRequested && MarqueeCurrent(intent);
        IReadOnlyList<(EntityGuid Node, object Identity)>? nodes = null;
        string? message = expired;
        try
        {
            if (!Current()) return;
            var request = intent.View;
            ulong generation = request.Stamp.SceneGeneration;
            var proof = ReadHierarchyProjection(session, generation, intent.Lifetime);
            if (proof is null)
            {
                message = "Apply the current scene before using Box Select.";
                return;
            }
            if (!Current() || !_tree.OrderSynchronized) return;
            var reply = session.Control.PickViewportRectangle(request);
            if (reply.Value is not { } result)
            {
                message = reply.Error?.Code == ViewportVisibilityError.TooManyMatches
                    ? "More than 64 mesh centers matched. Draw a smaller box."
                    : $"Box selection refused ({reply.Error?.Code}). Arm Box Select again.";
                return;
            }
            var found = result.Nodes.ToHashSet();
            var ordered = _tree.Order.Where(found.Contains)
                .Select(node => (Node: node, Identity: _tree.IncarnationOf(node))).ToArray();
            if (ordered.Length != found.Count || ordered.Any(row => row.Identity is null) ||
                ReadHierarchyProjection(session, generation, intent.Lifetime) != proof ||
                !ConfirmHostedPicking(session, intent.Visibility) || !Current() ||
                ordered.Any(row => !ReferenceEquals(row.Identity, _tree.IncarnationOf(row.Node)))) return;
            nodes = ordered.Select(row => (row.Node, row.Identity!)).ToArray();
            message = null;
        }
        catch (RemoteException error)
        {
            message = $"Box selection could not be verified ({error.Error}). Arm Box Select again.";
        }
        finally
        {
            _post(() =>
            {
                if (canceled.IsCancellationRequested) return;
                if (!MarqueeCurrent(intent)) completed(null, expired);
                else completed(nodes, message);
            });
        }
    });

    public void SetViewportExtent(int width, int height)
    {
        lock (_lock)
        {
            if (_viewportExtent == (width, height)) return;
            _viewportExtent = (width, height);
            ++_viewportExtentRevision;
            InvalidateGuidesLocked();
        }
    }

    public void SetGuidesEnabled(bool enabled)
    {
        lock (_lock)
        {
            if (_guidesEnabled == enabled) return;
            _guidesEnabled = enabled;
            InvalidateGuidesLocked(clear: true);
        }
    }

    private void InvalidateGuidesLocked(bool clear = false)
    {
        if (_stopping || (!_guidesEnabled && !clear)) return;
        ++_guideRevision;
        if (_guideRefreshQueued) return;
        _guideRefreshQueued = true;
        Enqueue(RefreshGuideOverlay);
    }

    private bool GuideCurrentLocked(GuideIntent intent) => !_stopping && intent.Revision == _guideRevision &&
        intent.Selection == _requestedSelectionGeneration && intent.Extent == _viewportExtentRevision &&
        intent.Lifetime == MeshDocumentLifetime;

    public long SetCamera(EditorCamera camera, long inputTicks)
    {
        lock (_lock)
        {
            int count = _pendingCamera is { } pending ? pending.Count + 1 : 1;
            long first = _pendingCamera is { } p ? p.InputTicks : inputTicks;  // latency from the oldest coalesced input
            long intent = ++_cameraIntent;
            _pendingCamera = (camera.Copy(), first, count, intent);
            Monitor.Pulse(_lock);
            return intent;
        }
    }

    public long QueueCameraMotion(ViewportMotion motion)
    {
        lock (_lock)
        {
            _pendingCameraMotion.Add(motion);
            long intent = ++_cameraIntent;
            Monitor.Pulse(_lock);
            return intent;
        }
    }

    public long Navigate(IReadOnlyList<EntityGuid>? focus, IReadOnlyList<HierarchyRow> rows,
                         ulong selection, ViewDirection? direction, ViewportObservation? reference = null, HierarchyLocation? revealed = null)
    {
        var identities = new Dictionary<EntityGuid, object>();
        if (focus is not null)
        {
            foreach (HierarchyRow row in rows)
                if (focus.Contains(row.Node) && _hierarchyIncarnations.TryGetValue(row, out object? identity))
                    identities[row.Node] = identity;
        }
        lock (_lock)
        {
            long intent = ++_cameraIntent;
            long lifetime = MeshDocumentLifetime;
            _pendingCamera = null;
            _pendingCameraMotion.Clear();
            EntityGuid[]? targets = focus?.ToArray();
            Enqueue(session => Navigate(session, intent, lifetime, selection, targets, identities, direction, reference, revealed));
            return intent;
        }
    }

    private static CameraPose NavigationPose(ViewportCamera camera) =>
        new(camera.WorldMatrix.ToArray(), new CameraLens(camera.FovYRadians, camera.NearZ, camera.FarZ));

    private void PublishNavigation(long intent, string? message)
    {
        var state = new ViewportNavigationState(intent, _navigationSupported, _confirmedEditorCamera?.Copy(),
            _navigationSceneCamera, !_navigationUncertain && (_confirmedEditorCamera is not null || _navigationSceneCamera is not null), message);
        if (message is not null) _log.Write("viewport navigation: " + message);
        _post(() =>
        {
            lock (_lock)
                if (intent != _cameraIntent || _stopping || _pendingCameraMotion.Count != 0) return;
            NavigationChanged?.Invoke(state);
        });
    }

    private void ReadSceneNavigation(RemoteSession session, long intent, string? success = null)
    {
        ViewportNavigationResult result = session.Control.ViewportNavigation(Array.Empty<EntityGuid>());
        _navigationSupported = result.Error?.Code != ViewportNavigationError.Unsupported;
        if (result.Value is ViewportNavigation value)
        {
            Volatile.Write(ref _navigationGeneration, value.SceneGeneration);
            _navigationSceneCamera = NavigationPose(value.SceneCamera);
            _navigationUncertain = false;
            PublishNavigation(intent, success);
        }
        else if (_navigationSupported)
        {
            _navigationSceneCamera = null;
            _navigationUncertain = true;
            PublishNavigation(intent, (success is null ? "" : "Override cleared. ") + "Scene camera projection unavailable: " + result.Error!.Code);
        }
        else PublishNavigation(intent, success);
    }

    private void Navigate(RemoteSession session, long intent, long lifetime, ulong selection, EntityGuid[]? targets,
                          Dictionary<EntityGuid, object> identities, ViewDirection? direction, ViewportObservation? reference,
                          HierarchyLocation? revealed)
    {
        const string set = "control.setViewportCamera";
        bool focus = targets is not null;
        bool returning = !focus && direction is null && reference is null;
        bool Current()
        {
            lock (_lock)
                return !_stopping && _cameraIntent == intent && !_dragActive && !_gizmoActive && _requestedGroup is null &&
                    (reference is null || lifetime == MeshDocumentLifetime) &&
                    (!focus || (lifetime == MeshDocumentLifetime && selection == _requestedSelectionGeneration &&
                        identities.All(pair => ReferenceEquals(pair.Value, _tree.IncarnationOf(pair.Key)))));
        }
        if (!Current())
        {
            PublishNavigation(intent, "Viewport navigation canceled because its context changed.");
            return;
        }
        if (!returning && reference is null && !_navigationSupported)
        {
            PublishNavigation(intent, "Focus and direction views require an updated Runtime.");
            return;
        }

        EditorCamera? candidate = null;
        ulong generation = _navigationGeneration;
        ulong extentRevision = 0;
        if (reference is not null)
        {
            generation = session.Control.Status().SceneGeneration;
            Volatile.Write(ref _navigationGeneration, generation);
            lock (_lock)
            {
                extentRevision = _viewportExtentRevision;
                if (_viewportExtent == reference.Size && reference.IsValid)
                {
                    candidate = new EditorCamera();
                    candidate.SeedNavigation(reference.Pose());
                }
            }
            if (candidate is null)
            {
                PublishNavigation(intent, "The fixed reference viewport is unavailable.");
                return;
            }
        }
        else if (!returning)
        {
            EditorCamera? source = _confirmedEditorCamera;
            (int Width, int Height) extent;
            ViewportNavigation? sample = null;
            if (focus || source is null)
            {
                ViewportNavigationResult result = session.Control.ViewportNavigation(targets ?? Array.Empty<EntityGuid>());
                if (result.Value is not ViewportNavigation value)
                {
                    PublishNavigation(intent, "Viewport navigation refused: " + result.Error!.Code +
                        (result.Error.Target is EntityGuid entity ? " for " + entity : ""));
                    return;
                }
                sample = value;
                generation = value.SceneGeneration;
                if (generation < _navigationGeneration)
                {
                    PublishNavigation(intent, "The Runtime scene changed. Invoke navigation again.");
                    return;
                }
                Volatile.Write(ref _navigationGeneration, generation);
                if (source is null)
                {
                    _navigationSceneCamera = NavigationPose(value.SceneCamera);
                    _navigationUncertain = false;
                    source = new EditorCamera();
                    source.SeedNavigation(_navigationSceneCamera);
                }
            }
            if (revealed is not null)
            {
                if (targets is not { Length: 1 } || targets[0] != revealed.Target.Node ||
                    sample?.Bounds is not { Count: 1 } || sample.Bounds[0].Entity != targets[0] ||
                    !HierarchyProjectionCurrent(session, revealed, generation, lifetime))
                {
                    PublishNavigation(intent, "Could not verify the revealed node in the current Runtime projection. Refresh the selection or apply changes before framing.");
                    return;
                }
            }
            else if (focus) PollDocument(session, pollApply: false);
            lock (_lock)
            {
                extent = _viewportExtent;
                extentRevision = _viewportExtentRevision;
            }
            if (focus && sample is not null && sample.Bounds.Count > 0)
            {
                Vector3 min = sample.Bounds[0].Min, max = sample.Bounds[0].Max;
                foreach (ViewportBounds item in sample.Bounds)
                {
                    min = Vector3.Min(min, item.Min);
                    max = Vector3.Max(max, item.Max);
                }
                candidate = NavigationFraming.Focus(source, min, max, extent.Width, extent.Height);
            }
            else if (direction is ViewDirection selected)
                candidate = NavigationFraming.Direction(source, selected, extent.Width, extent.Height);
            if (candidate is null)
            {
                PublishNavigation(intent, focus ? "Selection cannot fit the current viewport and lens."
                                                : "Direction is unavailable for the current viewport and camera.");
                return;
            }
        }
        ulong id;
        lock (_lock)
        {
            if (!Current() || (!returning && (extentRevision != _viewportExtentRevision || generation != _navigationGeneration)))
            {
                PublishNavigation(intent, "Viewport navigation canceled because its context changed.");
                return;
            }
            JsonValue cameraValue = candidate is null ? JsonValue.Null() : Codec.Encode(SceneReader.ToViewportCamera(candidate.Pose()));
            id = session.Send(set, JsonValue.NewObject().Set("camera", cameraValue));
        }
        if (CameraWriteRefusal(session, id) is string refusal)
        {
            PublishNavigation(intent, refusal);
            return;
        }
        _confirmedEditorCamera = candidate;
        if (returning)
        {
            if (_navigationSupported)
            {
                _navigationSceneCamera = null;
                _navigationUncertain = true;
                try { ReadSceneNavigation(session, intent, "Scene camera"); }
                catch (RemoteException error)
                {
                    throw new RemoteException(error.Error, "viewport override cleared; scene camera read interrupted. " + error.Message);
                }
            }
            else PublishNavigation(intent, "Scene camera");
            return;
        }
        SettleEditorProjection(session, generation);
        PublishNavigation(intent, _navigationUncertain ? "The Runtime scene changed. Invoke navigation again."
            : !Current() ? "The navigation context changed during the camera write."
            : reference?.Name ?? (focus ? "Selection framed" : direction + " view"));
    }

    private void ObserveBistroLocatorDocument(DocumentToken? document)
    {
        lock (_lock)
        {
            if (_bistroLocatorDocument == document) return;
            _bistroLocatorDocument = document;
            ++_bistroLocatorObservation;
        }
    }

    internal void LocateBistroCamera(IReadOnlyList<HierarchyRow> rows, ulong selection, long intent,
        Action<HierarchyRow?, string?> completed)
    {
        long lifetime = MeshDocumentLifetime;
        Enqueue(session =>
        {
            bool Current() => !_stopping && lifetime == MeshDocumentLifetime && _cameraIntent == intent &&
                selection == _requestedSelectionGeneration && !_dragActive && !_gizmoActive && _requestedGroup is null;
            void Result(HierarchyRow? row, string? error) => _post(() => completed(row, error));
            lock (_lock)
                if (!Current()) { Result(null, "The view or selection changed. Locate the camera again."); return; }

            if (_document is not RemoteAuthoringDocument document ||
                session.Authoring.DocumentState().Value is not { Provenance: Provenance.HandAuthored } before ||
                !document.ObserveActiveCamera(out EntityGuid? camera) || camera is null ||
                document.ObserveEvents() is not { } events)
            {
                Result(null, "The document's active camera could not be verified.");
                return;
            }
            PollDocument(session, events);
            var row = rows.FirstOrDefault(row => row.Node == camera);
            var currentDocument = session.Authoring.DocumentState().Value?.Token;
            ObserveBistroLocatorDocument(currentDocument);
            if (currentDocument != before.Token ||
                row is null || !ReferenceEquals(_tree.IncarnationOf(row.Node), row.Incarnation))
            {
                Result(null, "The active camera changed or is hidden. Check Hierarchy and try again.");
                return;
            }
            lock (_lock)
            {
                if (!Current()) { Result(null, "The view or selection changed. Locate the camera again."); return; }
                long observation = _bistroLocatorObservation;
                _post(() =>
                {
                    bool current;
                    lock (_lock) current = Current() && observation == _bistroLocatorObservation;
                    if (current) completed(row, null);
                    else completed(null, "The document, active camera or selection changed. Locate the camera again.");
                });
            }
        });
    }

    private BistroProjection? ReadBistroProjection(RemoteSession session, DocumentToken? token, ulong generation)
    {
        if (token is not { } document || _document is not RemoteAuthoringDocument source ||
            _apply?.Status is ApplyStatus.Applying or ApplyStatus.PendingPaused or ApplyStatus.Unknown or
                ApplyStatus.Failed or ApplyStatus.NeedsApply or ApplyStatus.Superseded)
            return null;
        var apply = source.ApplyStatus();
        var visibility = session.Control.ViewportVisibility();
        if (visibility.Value is { Owner: not ViewportOwner.None } incompatible)
            RecordHostedVisibility(incompatible, false, "Viewport settings changed. Restore them to return to the reference view.");
        if (!apply.IsOk || visibility.Value is not { Owner: ViewportOwner.None, Presented: true } policy ||
            policy.Stamp.SceneGeneration != generation ||
            !source.ObserveActiveCamera(out EntityGuid? active) || active is not { } camera ||
            session.Authoring.DocumentState().Value is not { Provenance: Provenance.HandAuthored } current ||
            current.Token != document)
            return null;
        return BistroProjection.Confirm(document, camera, apply.Value, policy.Stamp);
    }

    internal void CaptureDirectionalShadowDiagnostic(DocumentToken document, long intent, ulong generation,
        ViewportObservation view, string normalPath, string unshadowedPath,
        Action<DirectionalShadowDiagnosticPair?, string> completed)
    {
        long lifetime = MeshDocumentLifetime;
        ulong extent;
        lock (_lock) extent = _viewportExtentRevision;
        Enqueue(session =>
        {
            bool Current() => !_stopping && !_navigationUncertain && lifetime == MeshDocumentLifetime &&
                intent == _cameraIntent && extent == _viewportExtentRevision && NavigationGeneration == generation &&
                _viewportExtent == ((int)view.Extent.Width, (int)view.Extent.Height) && _pendingCamera is null &&
                _pendingCameraMotion.Count == 0 && !_dragActive && !_gizmoActive && _requestedGroup is null &&
                _alignment is null && _placementOverlay is null;
            const string stale = "The view or projection changed. Return to the bookmark after settling Apply.";
            void Post(DirectionalShadowDiagnosticPair? pair, string message) => _post(() =>
            {
                bool current;
                lock (_lock) current = Current();
                completed(current ? pair : null, current || pair is null ? message : stale);
            });

            try
            {
                lock (_lock)
                    if (!Current()) { Post(null, stale); return; }
                var status = session.Control.Status();
                if (!status.SupportsDirectionalShadowDiagnosticCapture)
                {
                    Post(null, "Update the Runtime to compare directional shadows.");
                    return;
                }
                if (status.Paused || status.SceneGeneration != generation ||
                    ReadBistroProjection(session, document, generation) is not { } basis)
                { Post(null, stale); return; }

                var pose = view.Pose();
                var request = new DirectionalShadowDiagnosticRequest(document, basis.Apply, generation,
                    new(pose.WorldMatrix, pose.Lens.FovYRadians, pose.Lens.NearZ, pose.Lens.FarZ),
                    view.Extent, normalPath, unshadowedPath, basis.Viewport);
                lock (_lock)
                    if (!Current()) { Post(null, stale); return; }
                var result = session.Control.CaptureDirectionalShadowDiagnostic(request);
                if (result.Pair is not { } pair)
                {
                    string reason = result.Error == RenderLookCaptureError.Unavailable
                        ? "Directional shadow comparison requires a contributing directional light and complete render inputs."
                        : "Directional shadow comparison refused: " + result.Error;
                    Post(null, reason);
                    return;
                }
                if (pair.ActiveCamera != basis.Camera || ReadBistroProjection(session, document, generation) != basis ||
                    !view.Matches(pair.Normal.Data.View, pair.Normal.Data.Projection) ||
                    !view.Matches(pair.WithoutDirectionalShadows.Data.View, pair.WithoutDirectionalShadows.Data.Projection))
                { Post(null, stale); return; }
                Post(pair, "Directional shadow comparison captured.");
            }
            catch (Exception error) when (error is GameplayException or IOException) { Post(null, error.Message); }
        });
    }

    internal void ObserveBookmarkView(DocumentToken document, long intent, RenderLookExtent size,
        ViewportObservation? expected, string? path, Action<BookmarkFrame?, string?> completion,
        ulong? settledGeneration = null)
    {
        long lifetime = MeshDocumentLifetime;
        ulong extent;
        lock (_lock) extent = _viewportExtentRevision;
        Enqueue(session =>
        {
            bool Current() => !_stopping && !_navigationUncertain && lifetime == MeshDocumentLifetime &&
                intent == _cameraIntent && extent == _viewportExtentRevision &&
                _viewportExtent == ((int)size.Width, (int)size.Height) && _pendingCamera is null &&
                _pendingCameraMotion.Count == 0 && !_dragActive && !_gizmoActive && _requestedGroup is null &&
                _alignment is null && _placementOverlay is null;
            const string changed = "The bookmark view changed. Settle the viewport and try again.";
            void Result(BookmarkFrame? frame, string? error) => _post(() =>
            {
                bool current;
                lock (_lock) current = Current() && (frame is null || frame.Status.SceneGeneration == NavigationGeneration);
                completion(current ? frame : null, error ?? (current ? null : changed));
            });
            lock (_lock)
                if (!Current() || !size.IsValid) { Result(null, changed); return; }

            bool MatchesDocument() => session.Authoring.DocumentState().Value is { Provenance: Provenance.HandAuthored } state &&
                state.Token == document;
            var before = session.Control.Status();
            var visibility = session.Control.ViewportVisibility().Value;
            var apply = _document?.ApplyStatus().Value;
            if (before.Paused || before.SceneGeneration != NavigationGeneration ||
                (settledGeneration is ulong generation && before.SceneGeneration != generation) || !MatchesDocument() ||
                visibility is not { Owner: ViewportOwner.None, Presented: true } ||
                visibility.Stamp.SceneGeneration != before.SceneGeneration ||
                apply?.Request?.State == ApplyState.Pending ||
                _apply?.Status is ApplyStatus.Applying or ApplyStatus.PendingPaused or ApplyStatus.Unknown)
            {
                Result(null, "Settle navigation and Apply, and restore default visibility before sampling the view.");
                return;
            }

            var pose = _confirmedEditorCamera?.Pose();
            if (expected is null && pose is null && session.Control.ViewportNavigation([]).Value is { } scene &&
                scene.SceneGeneration == before.SceneGeneration)
                pose = NavigationPose(scene.SceneCamera);
            var view = expected ?? (pose is null ? null : ViewportObservation.Read("", pose, size));
            if (view is null || view.Extent != size) { Result(null, "No confirmed camera is available."); return; }

            bool sent = false;
            bool acknowledged = false;
            try
            {
                ulong id;
                lock (_lock)
                {
                    if (!Current()) { Result(null, changed); return; }
                    id = session.Control.SendStep(new StepRequest(1, path, WithOverlay: false));
                    sent = true;
                }
                var result = session.Control.AwaitStep(id);
                acknowledged = true;
                if (result.Report is not { } frame) { Result(null, "Capture refused: " + result.Error); return; }
                var after = session.Control.Status();
                if (after.Paused || after.SceneGeneration != before.SceneGeneration || !MatchesDocument() ||
                    session.Control.ViewportVisibility().Value != visibility ||
                    frame.Frame <= before.Frame || !view.Matches(frame.Data.View, frame.Data.Projection) ||
                    (path is not null && (frame.Image is not { } image || image.Path != path ||
                        image.Width != size.Width || image.Height != size.Height)))
                {
                    Result(null, changed);
                    return;
                }
                bool previous = _apply?.Status is ApplyStatus.Failed or ApplyStatus.NeedsApply or ApplyStatus.Superseded ||
                    apply?.Request?.State == ApplyState.Failed || (apply?.Projection is { } projection &&
                        projection.Receipt.DocumentRevision != document.DocumentRevision);
                Result(new(view, before, frame, previous), null);
            }
            catch (RemoteException error)
            {
                Result(null, sent && !acknowledged && path is not null
                    ? "Capture outcome unknown. Recheck the view before requesting another capture." : error.Message);
                throw;
            }
        });
    }

    internal void CaptureBistroView(BistroReferenceView view, long intent, string path,
        Action<BistroCapture?, string?> completion, bool paired = false, BistroProjection? baseline = null)
    {
        long lifetime = MeshDocumentLifetime;
        ulong extent;
        lock (_lock) extent = _viewportExtentRevision;
        Enqueue(session =>
        {
            void Result(BistroCapture? capture, string? error) => _post(() => completion(capture, error));
            bool Current() => !_stopping && !_navigationUncertain && _cameraIntent == intent &&
                lifetime == MeshDocumentLifetime && extent == _viewportExtentRevision &&
                _viewportExtent == (BistroReferenceView.Width, BistroReferenceView.Height) &&
                !_dragActive && !_gizmoActive && _requestedGroup is null && _pendingCameraMotion.Count == 0 &&
                (!paired || (_confirmedEditorCamera is not null && !_visibilityUnknown && _groupGrab is null &&
                    _placementOverlay is null && _alignment is null));
            lock (_lock)
                if (!Current()) { Result(null, "The reference view changed."); return; }
            var before = session.Control.Status();
            if (before.Paused || (!paired && before.SceneGeneration != _navigationGeneration))
            {
                Result(null, before.Paused ? "Resume the Runtime before capturing." : "The Runtime scene changed. Return to the reference view.");
                return;
            }
            DocumentToken? ReadDocumentToken()
            {
                if (_document is null) return null;
                var state = session.Authoring.DocumentState();
                return state.IsOk ? state.Value?.Token : null;
            }
            var document = ReadDocumentToken();
            var proof = paired ? ReadBistroProjection(session, document, before.SceneGeneration) : null;
            if (paired && (proof is null || (baseline is not null && !proof.Follows(baseline))))
            {
                Result(null, proof is null
                    ? "This document revision is not verified in the viewport. Check Apply status or explicitly Apply."
                    : "Capture After requires a newer applied revision with the same document and active camera.");
                return;
            }
            var apply = paired ? null : _document?.ApplyStatus();
            if (apply?.Value?.Request?.State == ApplyState.Pending ||
                _apply?.Status is ApplyStatus.Applying or ApplyStatus.PendingPaused or ApplyStatus.Unknown)
            {
                Result(null, "Wait for Apply to settle before capturing.");
                return;
            }
            var snapshot = apply?.Value;
            bool previous = _apply?.Status is ApplyStatus.NeedsApply or ApplyStatus.Failed ||
                snapshot?.Request?.State == ApplyState.Failed ||
                (snapshot?.Projection is { } projection && projection.Receipt.DocumentRevision != snapshot.CurrentDocumentRevision);
            bool acknowledged = false;
            try
            {
                ulong id;
                lock (_lock)
                {
                    if (!Current()) { Result(null, "The reference view changed."); return; }
                    id = session.Control.SendStep(new StepRequest(1, path, WithOverlay: false));
                }
                StepResult step = session.Control.AwaitStep(id);
                acknowledged = true;
                if (step.Report is not { Image: CapturedImage image } report)
                {
                    Result(null, "Capture refused: " + step.Error);
                    return;
                }
                var after = session.Control.Status();
                var currentDocument = ReadDocumentToken();
                var currentProof = paired ? ReadBistroProjection(session, currentDocument, after.SceneGeneration) : null;
                lock (_lock)
                {
                    if (!Current() || document != currentDocument || proof != currentProof ||
                        after.SceneGeneration != before.SceneGeneration || after.Paused ||
                        report.Frame <= before.Frame || image.Width != BistroReferenceView.Width ||
                        image.Height != BistroReferenceView.Height || !view.Matches(report.Data.View, report.Data.Projection))
                    {
                        Result(null, "The frame does not match the settled reference view. Return to the view and capture again.");
                        return;
                    }
                }
                Result(new(view, before, report, !paired && previous, proof), null);
            }
            catch (RemoteException error)
            {
                string message = acknowledged ? "The capture returned, but the current view could not be verified."
                    : "Capture outcome unknown. Return to the reference view and capture again.";
                Result(null, message);
                throw new RemoteException(error.Error, message + " " + error.Message);
            }
        });
    }

    private static string? CameraWriteRefusal(RemoteSession session, ulong id)
    {
        JsonValue reply;
        try { reply = session.AwaitResponse(id); }
        catch (RemoteException error)
        {
            throw new RemoteException(error.Error, "viewport camera write outcome unknown. " + error.Message);
        }
        if (reply.Find("error") is { IsObject: true } rpcError && reply.Find("result") is null &&
            rpcError.Find("code") is { IsString: true } code)
            return "Viewport camera refused: " + code.AsString;
        if (reply.Find("result") is not { IsNull: true } || reply.Find("error") is not null)
            throw new RemoteException(RemoteError.ProtocolError, "viewport camera write outcome unknown");
        return null;
    }

    private void SettleEditorProjection(RemoteSession session, ulong generation)
    {
        _navigationUncertain = true;
        RuntimeStatus settled = session.Control.Status();
        Volatile.Write(ref _navigationGeneration, settled.SceneGeneration);
        _navigationUncertain = settled.SceneGeneration != generation;
    }

    private void SettleCameraMotion(RemoteSession session)
    {
        long intent;
        ulong id;
        EditorCamera camera;
        ulong generation = _navigationGeneration;
        lock (_lock)
        {
            if (_stopping || _pendingCameraMotion.Count == 0) return;
            intent = _cameraIntent;
            if (_navigationUncertain || (_confirmedEditorCamera is null && _navigationSceneCamera is null))
            {
                _pendingCameraMotion.Clear();
                PublishNavigation(intent, "Camera projection unavailable. Invoke Scene Camera or a direction again.");
                return;
            }
            camera = _confirmedEditorCamera?.Copy() ?? new EditorCamera();
            if (_confirmedEditorCamera is null) camera.SeedNavigation(_navigationSceneCamera!);
            foreach (var motion in _pendingCameraMotion) motion.Apply(camera);
            _pendingCameraMotion.Clear();
            CameraPose pose = camera.Pose();
            if (NavigationFraming.Projection(pose, _viewportExtent.Width, _viewportExtent.Height) is null)
            {
                PublishNavigation(intent, "Camera motion is unavailable for the current viewport and camera.");
                return;
            }
            // Consume and send under the same intent lock so a newer discrete command
            // can discard unsent motion without silently losing an intermediate sample.
            id = session.Send("control.setViewportCamera",
                JsonValue.NewObject().Set("camera", Codec.Encode(SceneReader.ToViewportCamera(pose))));
        }
        if (CameraWriteRefusal(session, id) is string refusal)
        {
            PublishNavigation(intent, refusal);
            return;
        }
        _confirmedEditorCamera = camera;
        SettleEditorProjection(session, generation);
        PublishNavigation(intent, _navigationUncertain ? "The Runtime scene changed. Invoke navigation again." : null);
    }

    private ViewportVisibility? _hostedVisibility;
    private ViewportMembership? _hostedMembership;
    private bool _visibilityUnknown;
    private ulong _visibilityIntent;
    public event Action<ViewportVisibility?, bool, string?>? HostedVisibilityChanged;
    public ulong VisibilityIntent { get { lock (_lock) return _visibilityIntent; } }

    public void ProbeHostedVisibility() => Enqueue(session => RefreshHostedVisibility(session));

    private void RecordHostedVisibility(ViewportVisibility? current, bool unknown, string? notice)
    {
        bool changed = current?.Stamp != _hostedVisibility?.Stamp || current?.Owner != _hostedVisibility?.Owner ||
            unknown != _visibilityUnknown;
        if (changed)
        {
            lock (_lock) ++_visibilityIntent;
            _hostedMembership = current?.Policy is { } policy ? new ViewportMembership(policy) : null;
        }
        _hostedVisibility = current;
        _visibilityUnknown = unknown;
        ulong intent = VisibilityIntent;
        _post(() =>
        {
            if (VisibilityIntent == intent) HostedVisibilityChanged?.Invoke(current, unknown, notice);
        });
    }

    private void RefreshHostedVisibility(RemoteSession session, string? notice = null)
    {
        var read = session.Control.ViewportVisibility();
        if (read.Value is { } state)
        {
            bool changed = state.Stamp != _hostedVisibility?.Stamp || state.Owner != _hostedVisibility?.Owner;
            RecordHostedVisibility(state, false, notice);
            if (changed) SendOverlay(session);
        }
        else if (read.Error?.Code is ViewportVisibilityError.Unsupported or ViewportVisibilityError.Unavailable)
            RecordHostedVisibility(null, false, "Viewport visibility controls are unavailable on this Runtime.");
        else
            RecordHostedVisibility(_hostedVisibility, true, "Viewport state is uncertain. Check its state before editing.");
    }

    public void ChangeHostedVisibility(VisibilityAction action, IReadOnlyList<HierarchyRow> rows, long lifetime,
        ulong selection)
    {
        ulong intent;
        lock (_lock) intent = ++_visibilityIntent;
        Enqueue(session =>
        {
            var status = session.Control.ViewportVisibility();
            if (status.Value is not { } current)
            {
                RefreshHostedVisibility(session);
                return;
            }
            if (current.Owner == ViewportOwner.Other)
            {
                RecordHostedVisibility(current, false, "Another client controls this viewport.");
                return;
            }

            bool Current() => VisibilityIntent == intent && lifetime == MeshDocumentLifetime &&
                (action is VisibilityAction.Restore or VisibilityAction.ExitIsolation ||
                 selection == _requestedSelectionGeneration);
            if (!Current())
            {
                RecordHostedVisibility(current, false, "Viewport action expired.");
                return;
            }
            if (action is not (VisibilityAction.Restore or VisibilityAction.ExitIsolation))
            {
                if (_document is not RemoteAuthoringDocument document || document.ObserveEvents() is not { } events)
                {
                    RecordHostedVisibility(current, false, "Apply the current scene before changing viewport visibility.");
                    return;
                }
                PollDocument(session, events, pollApply: false);
                var info = session.Authoring.DocumentState();
                var apply = document.ApplyStatus();
                if (!Current() || !info.IsOk || info.Value is not { } documentState || !apply.IsOk ||
                    apply.Value is not { Projection: { } projection } snapshot ||
                    snapshot.Request?.State == ApplyState.Pending ||
                    snapshot.CurrentDocumentRevision != documentState.Token.DocumentRevision ||
                    projection.Receipt.DocumentRevision != documentState.Token.DocumentRevision ||
                    projection.Generation != current.Stamp.SceneGeneration)
                {
                    RecordHostedVisibility(current, false, "Apply the current scene before changing viewport visibility.");
                    return;
                }
            }
            var (next, refusal) = ViewportMembership.Plan(_tree, current.Policy, action, rows);
            if (refusal is not null || !Current())
            {
                RecordHostedVisibility(current, false, refusal ?? "Viewport action expired.");
                return;
            }
            if (session.Control.SetViewportOverlay(null) is not null)
            {
                RecordHostedVisibility(current, false, "The viewport overlay could not be retired.");
                return;
            }
            const string method = "control.setViewportVisibility";
            var parameters = Codec.Encode(current.Stamp).Set("policy", next is null ? JsonValue.Null() : Codec.Encode(next));
            ViewportReply<ViewportVisibility> result;
            try
            {
                ulong request;
                lock (_lock)
                {
                    if (!Current())
                    {
                        Enqueue(s => RefreshHostedVisibility(s, "Viewport action expired."));
                        return;
                    }
                    request = session.Send(method, parameters);
                }
                result = Codec.DecodeViewportReply<ViewportVisibility>(session.AwaitResponse(request), method,
                    value => Codec.DecodeViewportVisibility(value) is { } state && state.Acknowledges(current.Stamp, next)
                        ? state : null) ?? throw new RemoteException(RemoteError.ProtocolError, "Malformed viewport visibility receipt.");
            }
            catch (RemoteException)
            {
                RecordHostedVisibility(current, true, "The visibility result is unknown. Check its state before retrying.");
                throw;
            }
            if (result.Value is { } accepted)
            {
                RecordHostedVisibility(accepted, false, null);
                RefreshHostedVisibility(session);
                SendOverlay(session);
            }
            else
            {
                RefreshHostedVisibility(session, "Viewport change refused: " + result.Error?.Code + ".");
                SendOverlay(session);
            }
        });
    }

    private void ResetVisibilityOnDocumentEvents(RemoteSession session, IReadOnlyList<Event> events)
    {
        if ((_hostedVisibility is null && !_visibilityUnknown) ||
            !events.Any(e => e is DocumentReopened or Applied)) return;
        bool reopen = events.Any(e => e is DocumentReopened);
        if (reopen && session.Control.ViewportVisibility().Value is { Owner: ViewportOwner.Caller } owned)
            _ = session.Control.SetViewportVisibility(owned.Stamp, null);
        RefreshHostedVisibility(session, _hostedVisibility?.Policy is not null || _visibilityUnknown
            ? "Temporary viewport settings cleared for the replaced projection." : null);
    }

    public void ConfirmViewportMarker(EntityGuid marker, ulong intent, Action accepted) => Enqueue(session =>
    {
        long lifetime = MeshDocumentLifetime;
        if (!ConfirmHostedPicking(session, intent) || _hostedMembership?.Pickable(marker) == false) return;
        _post(() =>
        {
            if (lifetime == MeshDocumentLifetime && intent == VisibilityIntent) accepted();
        });
    });

    private bool ConfirmHostedPicking(RemoteSession session, ulong intent)
    {
        if (intent != VisibilityIntent || _visibilityUnknown) return false;
        if (_hostedVisibility is not { } known) return true;
        var live = session.Control.ViewportVisibility();
        if (live.Value is { Presented: true, Owner: not ViewportOwner.Other } state &&
            state.Stamp == known.Stamp && intent == VisibilityIntent) return true;
        RefreshHostedVisibility(session, "The viewport changed. Try the gesture again.");
        return false;
    }

    private RaycastResult ViewportRaycast(RemoteSession session, Ray ray)
    {
        if (_visibilityUnknown) return new(null, ControlError.InvalidRequest);
        if (_hostedVisibility is not { } current) return session.Control.Raycast(ray);
        var result = session.Control.PickViewport(current.Stamp, ViewportPickKind.Selection, [ray]);
        if (result.Value is { } hit) return new(hit.Hit, null);
        RefreshHostedVisibility(session, "Viewport selection refused: " + result.Error?.Code + ".");
        return new(null, ControlError.InvalidRequest);
    }

    private AlignmentFacesResult ViewportAlignmentFaces(RemoteSession session, IReadOnlyList<Ray> rays)
    {
        if (_visibilityUnknown) return new(null, new(AlignmentFaceError.InvalidRequest));
        if (_hostedVisibility is not { } current) return session.Control.PickAlignmentFaces(rays);
        var result = session.Control.PickViewport(current.Stamp, ViewportPickKind.Alignment, rays);
        if (result.Value?.Alignment is { } faces) return new(faces, null);
        if (result.Error?.Face is { } face) return new(null, face);
        RefreshHostedVisibility(session, "Viewport alignment query refused: " + result.Error?.Code + ".");
        return new(null, new(AlignmentFaceError.InvalidRequest));
    }

    public void Raycast(PickRay ray, long inputTicks, ulong request = 0, long? cameraIntent = null,
                        bool toggle = false, ulong selectionGeneration = 0) => Enqueue(session =>
    {
        lock (_lock)
            if (cameraIntent is long intent && _cameraIntent != intent) return;
        long lifetime = MeshDocumentLifetime;
        ulong nodesBefore = _tree.NodeLifetimeGeneration;
        ulong visibility = VisibilityIntent;
        RaycastResult result = ViewportRaycast(session, new Ray(ray.Origin, ray.Direction));
        if (request != 0 && _document is not null)
        {
            PollDocument(session, pollApply: false);
            if (lifetime != MeshDocumentLifetime || (result.Hit is RayHit hit &&
                (nodesBefore != _tree.NodeLifetimeGeneration || !_tree.Contains(hit.Entity)))) return;
        }
        double ms = Stopwatch.GetElapsedTime(inputTicks).TotalMilliseconds;
        _log.Write(string.Format(CultureInfo.InvariantCulture, "pick {0} input->answer {1:F1} ms",
                                 result.Error?.ToString() ?? result.Hit?.Entity.ToString() ?? "miss", ms));
        // Spec 0064's north star: the CLI's `runtime raycast` for the same ray names the same entity.
        _log.Write(string.Format(CultureInfo.InvariantCulture,
                                 "  same ray: atlantis --session \"{0}\" runtime raycast --origin {1:G9} {2:G9} {3:G9} --direction {4:G9} {5:G9} {6:G9}",
                                 SessionPath ?? "<session file>", ray.Origin.X, ray.Origin.Y, ray.Origin.Z, ray.Direction.X,
                                 ray.Direction.Y, ray.Direction.Z));
        var answer = new PickResult(result, ray, ms)
        {
            Request = request,
            Toggle = toggle,
            SelectionGeneration = selectionGeneration,
        };
        _post(() => { if (lifetime == MeshDocumentLifetime && visibility == VisibilityIntent) Picked?.Invoke(answer); });
    });

    /// <summary>
    /// Plan 0066 M5 (Spec 0066 R7): the overlay for a pick -- <paramref name="entity"/> outlined, with a translate
    /// Gizmo at its WorldMatrix's translation (read here, on the worker thread) -- or none (null: nothing picked).
    /// An entity whose WorldMatrix cannot be read is outlined without a Gizmo.
    /// </summary>
    public void ShowPick(EntityGuid? entity) => Enqueue(session =>
    {
        ViewportOverlay? overlay = null;
        if (entity is EntityGuid picked)
        {
            overlay = ViewportOverlay.Select(picked);
            try
            {
                Vector4 column3 = _world!.Get<W.WorldMatrix>(picked).Column3;
                overlay = GizmoOverlay.ForPick(picked, new Vector3(column3.X, column3.Y, column3.Z));
            }
            catch (RefusedException e)
            {
                _log.Write("overlay: no WorldMatrix for " + picked + " (" + e.Message + "), outline only");
            }
        }
        ControlError? error = session.Control.SetViewportOverlay(overlay);
        string what = overlay is null ? "cleared" : (overlay.Groups.Count > 0 ? "outline and Gizmo for " : "outline for ") + entity;
        _log.Write("overlay " + what + (error is ControlError refused ? " refused: " + refused : ""));
    });

    /// <summary>Plan 0066 M6: the overlay measurement (OverlayMeasurement.cs); <paramref name="done"/> runs on the UI thread.</summary>
    public void MeasureOverlay(OverlayMeasureRequest request, string label, Action<OverlayReport> done) => Enqueue(session =>
    {
        OverlayReport report = MeasureOverlay(session, request, label);
        _log.Write("overlay measurement " + report);
        _post(() => done(report));
    });

    private OverlayReport MeasureOverlay(RemoteSession session, OverlayMeasureRequest request, string label)
    {
        RemoteControl control = session.Control;
        var phases = new List<OverlayPhase>();
        OverlayReport Failed(string why) => new(label, null, 0, 0, Stats.Of(Array.Empty<double>()), phases, why);

        EntityGuid entity;
        if (request.Entity is EntityGuid given)
        {
            entity = given;
        }
        else
        {
            RaycastResult hit = control.Raycast(new Ray(request.Ray.Origin, request.Ray.Direction));
            if (hit.Hit is not RayHit picked) return Failed("the pick ray hit nothing (" + (hit.Error?.ToString() ?? "miss") + ")");
            entity = picked.Entity;
        }
        Vector4 column3 = _world!.Get<W.WorldMatrix>(entity).Column3;
        ViewportOverlay overlay = GizmoOverlay.ForPick(entity, new Vector3(column3.X, column3.Y, column3.Z));
        ViewportCamera still = SceneReader.ToViewportCamera(request.Pose);
        control.SetViewportCamera(still);
        double framePeriod = FrameSampler.Measure(control, 120).MedianMs;

        // A phase: the overlay set (or not), then PhaseSeconds of frames, timed by status answers at both ends.
        void Phase(string name, ViewportOverlay? shown)
        {
            if (control.SetViewportOverlay(shown) is ControlError refused) throw new InvalidOperationException("overlay refused: " + refused);
            System.Threading.Thread.Sleep(1000);  // the change is drawn and settles before the phase starts
            RuntimeStatus first = control.Status();
            DateTime start = DateTime.UtcNow;
            long startTicks = Stopwatch.GetTimestamp();
            System.Threading.Thread.Sleep(TimeSpan.FromSeconds(request.PhaseSeconds));
            RuntimeStatus last = control.Status();
            double ms = Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
            double period = last.Frame > first.Frame ? ms / (last.Frame - first.Frame) : 0;
            phases.Add(new OverlayPhase(name, shown is not null, start, DateTime.UtcNow, period));
        }

        // Send -> the answer after the first frame drawn with it.
        double Dated(ViewportOverlay? shown)
        {
            long start = Stopwatch.GetTimestamp();
            if (control.SetViewportOverlay(shown) is ControlError refused) throw new InvalidOperationException("overlay refused: " + refused);
            _ = control.Status();
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        Phase("pristine", null);
        double firstSend = Dated(overlay);
        var orbit = new EditorCamera();
        orbit.Reset(request.Pose);
        var sends = new List<double>(request.Sends);
        for (int i = 0; i < request.Sends; ++i)
        {
            orbit.Orbit(4.0f, 0.0f);
            control.SetViewportCamera(SceneReader.ToViewportCamera(orbit.Pose()));
            control.SetViewportOverlay(null);
            orbit.Orbit(4.0f, 0.0f);
            control.SetViewportCamera(SceneReader.ToViewportCamera(orbit.Pose()));
            sends.Add(Dated(overlay));
        }
        control.SetViewportCamera(still);
        for (int pair = 0; pair < request.PhasePairs; ++pair)
        {
            Phase("off " + (pair + 1), null);
            Phase("on " + (pair + 1), overlay);
        }
        control.SetViewportOverlay(null);
        control.SetViewportCamera(null);
        return new OverlayReport(label, entity, framePeriod, firstSend, Stats.Of(sends), phases);
    }

    /// <summary>
    /// Plan 0066 M1: starts a measurement drag of <paramref name="entity"/> in the view plane of
    /// <paramref name="pose"/>, a pixel being one pane pixel at the entity's depth.
    /// </summary>
    public void BeginDrag(EntityGuid entity, CameraPose pose, int paneHeight) => Enqueue(_ =>
    {
        if (_world is null) return;
        _dragEntity = entity;
        _dragStart = _world.Get<W.WorldMatrix>(entity).Column3;
        float[] m = pose.WorldMatrix;
        _dragRight = new Vector3(m[0], m[1], m[2]);
        _dragUp = new Vector3(m[4], m[5], m[6]);
        var forward = new Vector3(-m[8], -m[9], -m[10]);
        var eye = new Vector3(m[12], m[13], m[14]);
        float depth = MathF.Max(pose.Lens.NearZ, Vector3.Dot(new Vector3(_dragStart.X, _dragStart.Y, _dragStart.Z) - eye, forward));
        _dragUnitsPerPixel = 2.0f * depth * MathF.Tan(pose.Lens.FovYRadians * 0.5f) / Math.Max(1, paneHeight);
        lock (_lock) _dragActive = true;
        _log.Write(string.Format(CultureInfo.InvariantCulture, "drag begin {0} at depth {1:F2}", entity, depth));
    });

    /// <summary>Plan 0066 M1: the drag's offset from its press, in pane pixels; coalesced like camera updates.</summary>
    public void DragTo(float dx, float dy, long inputTicks)
    {
        lock (_lock)
        {
            int count = _pendingDrag is { } pending ? pending.Count + 1 : 1;
            long first = _pendingDrag is { } p ? p.InputTicks : inputTicks;
            _pendingDrag = (dx, dy, first, count);
            Monitor.Pulse(_lock);
        }
    }

    /// <summary>Plan 0066 M1: the release -- the last offset is written, then the drag ends.</summary>
    public void EndDrag(float dx, float dy, long inputTicks)
    {
        DragTo(dx, dy, inputTicks);
        Enqueue(session =>
        {
            CloseUnseenWrite(session);
            lock (_lock) _dragActive = false;
            int refused = session.DrainFailures().Count;
            _log.Write("drag end" + (refused > 0 ? ", " + refused + " write(s) refused" : ""));
        });
    }

    /// <summary>Plan 0068 M2 (Spec 0068 R3): a node with a Transform under <paramref name="parent"/> (null: the root).</summary>
    private bool GuideInputChanged(Event e)
    {
        bool OnChain(EntityGuid node) => node == _selected || _guideChain.Contains(node);
        return e switch
        {
            DocumentReopened => true,
            NodeCreated n => OnChain(n.Node),
            NodeDestroyed n => OnChain(n.Node),
            ParentChanged n => OnChain(n.Node),
            ComponentAdded n => OnChain(n.Node),
            ComponentRemoved n => OnChain(n.Node),
            PropertyChanged n => OnChain(n.Address.Node),
            _ => false
        };
    }

    private void RefreshGuideOverlay(RemoteSession session)
    {
        GuideIntent intent;
        (int Width, int Height) extent;
        bool eligible;
        lock (_lock)
        {
            _guideRefreshQueued = false;
            extent = _viewportExtent;
            intent = new(_guideRevision, _selectionGeneration, _viewportExtentRevision, MeshDocumentLifetime);
            eligible = _guidesEnabled && _queuedGizmoBegins == 0 && !_gizmoActive &&
                _requestedGroup is null && !_groupSettling && _gizmo?.Dragging != true;
        }

        var value = ViewportGuides.Result.Empty;
        _guideChain = Array.Empty<EntityGuid>();
        if (eligible && extent.Width > 0 && extent.Height > 0 && _selected is EntityGuid node &&
            _selectedNodes.Count == 1 && _document is RemoteAuthoringDocument document &&
            _tree.IncarnationOf(node) is object incarnation)
        {
            _guideChain = ViewportGuides.Chain(_tree, node, out bool complete);
            if (ReadOrderRevision(document) is ulong before)
            {
                var start = document.ObserveEvents();
                if (start is { Count: > 0 })
                    PollDocument(session, start, pollApply: false, allowOrderRefresh: false, refreshInspector: false,
                        refreshOverlay: false, refreshHierarchy: false);
                lock (_lock) if (!GuideCurrentLocked(intent)) return;
                if (start is not null)
                {
                    value = ViewportGuides.Read(document, node, _guideChain, complete, extent.Width, extent.Height);
                    var end = document.ObserveEvents();
                    ulong? after = ReadOrderRevision(document);
                    if (end is { Count: > 0 })
                        PollDocument(session, end, pollApply: false, allowOrderRefresh: false, refreshInspector: false,
                            refreshOverlay: false, refreshHierarchy: false);
                    if (end is null || after != before || !ReferenceEquals(incarnation, _tree.IncarnationOf(node)))
                        value = new([], "Guide inputs changed or could not be verified.");
                }
                else value = new([], "Guide inputs could not be verified.");
            }
            else value = new([], "Guide revision could not be verified.");
        }

        lock (_lock)
        {
            if (!GuideCurrentLocked(intent)) return;
            _guides = (intent, value);
        }
        SendOverlay(session);
    }

    // Admit the send under the intent lock, then allow UI input while the shared reply is pending.
    private bool SendGuideOverlay(RemoteSession session, ViewportOverlay? overlay, GuideIntent intent, out ControlError? refusal)
        => SendGuardedOverlay(session, overlay, () => GuideCurrentLocked(intent), out refusal);

    private bool SendGuardedOverlay(RemoteSession session, ViewportOverlay? overlay, Func<bool> current, out ControlError? refusal)
    {
        var parameters = JsonValue.NewObject().Set("overlay", overlay is null ? JsonValue.Null() : Codec.Encode(overlay));
        ulong request;
        refusal = null;
        lock (_lock)
        {
            if (!current()) return false;
            request = session.Send("control.setViewportOverlay", parameters);
        }
        var result = session.AwaitResult(request);
        if (result.Find("ok") is { IsNull: true }) return true;
        if (result.Find("err") is JsonValue error && Codec.DecodeControlError(error) is ControlError typed)
        {
            refusal = typed;
            return true;
        }
        throw new RemoteException(RemoteError.ProtocolError, "Malformed viewport overlay reply.");
    }

    private IReadOnlyList<SceneVfxResolvedEmitter>? _sceneVfxEmitters;
    private int _sceneVfxTick;
    private bool _sceneVfxShowParticles;
    private IReadOnlyList<PhysicsColliderOverlayEntity>? _physicsColliderEntities;
    private Func<AssetGuid, string?>? _physicsMeshArtifactResolver;

    // Spec 0314 R3: Additive live VFX preview overlay composed into the existing ViewportOverlay path (zero protocol change).
    public void SetSceneVfxPreview(IReadOnlyList<SceneVfxResolvedEmitter>? emitters, int tick, bool showParticles) => Enqueue(session =>
    {
        _sceneVfxEmitters = emitters;
        _sceneVfxTick = tick;
        _sceneVfxShowParticles = showParticles;
        SendOverlay(session);
    });

    // Spec 0350 R5: Zero-Jolt edit-time physics collider wireframes composed into ViewportOverlay (zero protocol change).
    public void SetPhysicsColliderOverlay(
        IReadOnlyList<PhysicsColliderOverlayEntity>? entities,
        Func<AssetGuid, string?>? resolveMeshArtifactPath = null) => Enqueue(session =>
    {
        _physicsColliderEntities = entities;
        _physicsMeshArtifactResolver = resolveMeshArtifactPath;
        SendOverlay(session);
    });

    private MeshPlacementHit? SendOverlay(RemoteSession session, GroupGrab? retiring = null, Action<bool>? observeAdmission = null)
    {
        OverlayGroup? gizmo = null;
        GizmoSnapshot snapshot = new(null, null, null);
        ulong selection = _selectionGeneration;
        long lifetime = MeshDocumentLifetime;
        var membership = _hostedMembership;
        bool allowGizmos = !_visibilityUnknown && _hostedVisibility?.Owner != ViewportOwner.Other &&
            (membership is null || _selectedNodes.All(membership.Pickable));
        if (allowGizmos && _document is not null && _gizmo is not null && _apply?.CanPreview == true &&
            _selected is EntityGuid node && _tree.Contains(node))
        {
            float[] world = _gizmo.Dragging && _gizmo.LatestWorld is { } latest ? latest : _transforms.WorldOf(_document, _tree, node);
            GizmoAvailability availability = _gizmo.Availability(node, _gizmoSpace);
            GizmoMode mode = GizmoLayout.EffectiveMode(availability, _gizmoMode);
            GizmoSpace space = GizmoLayout.EffectiveSpace(world, _gizmoSpace);
            // While dragging, the axes stay where the drag began (the overlay's handles do not swing with the previewed rotation).
            Vector3[] directions = GizmoLayout.Directions(_gizmo.Dragging ? _transforms.WorldOf(_document, _tree, node) : world, mode, space);
            gizmo = GizmoOverlay.ModeGizmo(new Vector3(world[12], world[13], world[14]), mode, directions,
                _gizmo.Axis is GizmoAxis axis ? (int)axis : null, _gizmo.Plane, showPlanes: true);
            snapshot = new GizmoSnapshot(node, world, availability);
        }
        GroupGizmoSample? preview = null;
        if (allowGizmos && _selectedNodes.Count > 1 && _groupWritable)
        {
            GroupGrab? grab = _groupGrab is { } active && GroupCurrent(active) ? active : null;
            GroupGizmo? placement = grab?.View.Placement ?? ReadGroupPlacement(session);
            if (placement is not null && lifetime == MeshDocumentLifetime)
            {
                var shown = grab?.View ?? new GroupGizmoSnapshot(lifetime, selection, _gizmoMode, _gizmoSnap, placement);
                gizmo = GizmoOverlay.GroupHandle(placement.Pivot, shown.Mode, grab?.Axis, grab?.Plane, showPlanes: true);
                preview = grab is not null ? _groupPreview : null;
                snapshot = new GizmoSnapshot(null, null, null, shown);
            }
        }
        IReadOnlyList<Marker> markers = membership is null ? _markers :
            _markers.Where(marker => membership.Visible(marker.Entity)).ToArray();
        IReadOnlyList<EntityGuid> visible = membership is null ? _selectedNodes :
            _selectedNodes.Where(membership.Visible).ToArray();
        ViewportOverlay overlay = _selectedNodes.Count > 1
            ? GizmoOverlay.ForMultiselection(visible, markers, gizmo, preview)
            : GizmoOverlay.ForSelection(visible.Count == 1 ? visible[0] : null, gizmo, markers);
        if (_document is not null && _sceneVfxEmitters is { Count: > 0 })
        {
            var resolvedVfx = new List<(SceneVfxResolvedEmitter Emitter, float[] WorldMatrix)>(_sceneVfxEmitters.Count);
            foreach (SceneVfxResolvedEmitter item in _sceneVfxEmitters)
            {
                if (!_tree.Contains(item.Entity) || (membership is not null && !membership.Visible(item.Entity)))
                    continue;
                float[] world = _gizmo is { Dragging: true, LatestWorld: { } latest } && _selected == item.Entity
                    ? latest
                    : _transforms.WorldOf(_document, _tree, item.Entity);
                resolvedVfx.Add((item, world));
            }
            if (resolvedVfx.Count > 0 &&
                SceneVfxPreviewOverlay.BuildResolved(resolvedVfx, _sceneVfxTick, _sceneVfxShowParticles).Group is { } vfxGroup)
            {
                overlay = overlay with { Groups = [.. overlay.Groups, vfxGroup] };
            }
        }
        if (_document is not null && _physicsColliderEntities is { Count: > 0 })
        {
            var resolvedPhys = new List<(PhysicsColliderOverlayEntity Entry, float[] WorldMatrix)>(_physicsColliderEntities.Count);
            foreach (PhysicsColliderOverlayEntity item in _physicsColliderEntities)
            {
                if (!_tree.Contains(item.Entity) || (membership is not null && !membership.Visible(item.Entity)))
                    continue;
                float[] world = _gizmo is { Dragging: true, LatestWorld: { } latest } && _selected == item.Entity
                    ? latest
                    : _transforms.WorldOf(_document, _tree, item.Entity);
                resolvedPhys.Add((item, world));
            }
            if (resolvedPhys.Count > 0 &&
                PhysicsColliderOverlay.Build(resolvedPhys, _physicsMeshArtifactResolver).Group is { } physGroup)
            {
                overlay = overlay with { Groups = [.. overlay.Groups, physGroup] };
            }
        }
        var guides = _selected is EntityGuid subject && membership?.Visible(subject) == false ? null : _guides;
        lock (_lock)
        {
            if (guides is { } proposed && !GuideCurrentLocked(proposed.Intent)) guides = null;
        }
        bool alignmentShown = false, alignmentRefused = false, overlayAdmitted = true;
        if (_alignmentOverlay is { } alignment)
        {
            var ordinary = guides is { } available ? ViewportGuides.Compose(overlay,available.Value) : overlay;
            var combined = ordinary with { Groups = [..ordinary.Groups, alignment.Group] };
            alignmentShown = SendGuardedOverlay(session,combined,() => AlignmentCurrentLocked(alignment.Operation),out var error)
                && error is null;
            if (!alignmentShown)
            {
                alignmentRefused = true;
                _alignmentOverlay = null;
                EndAlignment(session,alignment.Operation,"Surface preview could not be displayed.");
            }
        }
        MeshPlacementHit? shownPlacement = null;
        if (!alignmentShown && _placementOverlay is { } placing)
        {
            bool Current() => placing.Hit.Gesture.Drag.Lifetime == MeshDocumentLifetime &&
                PlacementViewCurrent(placing.Hit.Sample) && placing.Hit.Gesture.IsHover(placing.Hit.Sample) &&
                (guides is null || GuideCurrentLocked(guides.Value.Intent));
            var ordinary = guides is { } available ? ViewportGuides.Compose(overlay, available.Value) : overlay;
            var withPlacement = ordinary with { Groups = [.. ordinary.Groups, ViewportMeshPlacement.Marker(placing.Hit.Position)] };
            if (SendGuardedOverlay(session, withPlacement, Current, out var error) && error is null)
                shownPlacement = placing.Hit;
            else _placementOverlay = null;
        }
        if (!alignmentShown && shownPlacement is null && guides is { } guide && guide.Value.Groups.Count > 0)
        {
            if (!SendGuideOverlay(session, ViewportGuides.Compose(overlay, guide.Value), guide.Intent, out ControlError? refusal))
                return null;
            if (refusal is ControlError error)
            {
                overlayAdmitted = false;
                string notice = "Guide overlay refused: " + error;
                _log.Write(notice);
                if (!SendGuideOverlay(session, overlay, guide.Intent, out ControlError? fallback)) return null;
                if (fallback is not null && !SendGuideOverlay(session, null, guide.Intent, out _)) return null;
                PostGuideFeedback(guide.Intent, notice);
            }
            else PostGuideFeedback(guide.Intent, guide.Value.Unavailable);
        }
        else if (!alignmentShown && shownPlacement is null && session.Control.SetViewportOverlay(overlay) is ControlError refused)
        {
            overlayAdmitted = false;
            _log.Write("overlay refused: " + refused);
            // A failed placement read can leave no Group snapshot while retiring guides.
            if (retiring is not null || snapshot.Group is not null)
            {
                CancelGroupGizmo(retiring?.Id);
                snapshot = new GizmoSnapshot(null, null, null);
                GroupNotice(lifetime, "The group Gizmo overlay was refused.");
                if (retiring is not null ||
                    session.Control.SetViewportOverlay(GizmoOverlay.ForMultiselection(_selectedNodes, _markers)) is not null)
                    session.Control.SetViewportOverlay(null);
            }
        }
        else if (guides is { } displayed) PostGuideFeedback(displayed.Intent, displayed.Value.Unavailable);
        if (alignmentRefused && !overlayAdmitted) session.Control.SetViewportOverlay(null);
        observeAdmission?.Invoke(overlayAdmitted);
        _post(() =>
        {
            bool current;
            lock (_lock) current = lifetime == MeshDocumentLifetime && selection == _requestedSelectionGeneration;
            if (current) GizmoChanged?.Invoke(snapshot);
        });
        return shownPlacement;
    }

    private void PostGuideFeedback(GuideIntent intent, string? message) => _post(() =>
    {
        bool current;
        lock (_lock) current = GuideCurrentLocked(intent);
        if (current) GuideFeedback?.Invoke(message);
    });

}
