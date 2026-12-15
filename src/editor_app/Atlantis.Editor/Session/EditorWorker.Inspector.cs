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
    internal void ShowPostProcessing(bool visible)
    {
        lock (_lock)
        {
            _postProcessingOpen = visible;
            InvalidatePostProcessingLocked();
        }
    }

    private void InvalidatePostProcessingLocked()
    {
        long epoch = ++_postProcessingEpoch;
        _postProcessingView = null;
        if (!_postProcessingOpen) return;
        PublishPostProcessing(epoch, null, "Reading the active scene camera…");
        if (_postProcessingReadQueued) return;
        _postProcessingReadQueued = true;
        Enqueue(ReadPostProcessing);
    }

    private void PublishPostProcessing(long epoch, PostProcessingView? view, string notice) => _post(() =>
    {
        lock (_lock)
            if (_postProcessingOpen && !_stopping && epoch == _postProcessingEpoch &&
                (view is not null ? ReferenceEquals(view, _postProcessingView) : _postProcessingView is null))
                PostProcessingChanged?.Invoke(view, notice);
    });

    private void ReadPostProcessing(RemoteSession session)
    {
        long epoch;
        long lifetime = MeshDocumentLifetime;
        lock (_lock)
        {
            _postProcessingReadQueued = false;
            if (!_postProcessingOpen || _stopping) return;
            epoch = _postProcessingEpoch;
        }

        if (_document is not RemoteAuthoringDocument document)
        {
            PublishPostProcessing(epoch, null, "No authoring document.");
            return;
        }
        try
        {
            var before = ReadPersistence(session);
            if (before.Availability is not (DocumentAvailability.Known or DocumentAvailability.Legacy) ||
                before.Availability == DocumentAvailability.Known && before.State is null ||
                document.ObserveEvents() is not { } opening)
            {
                PublishPostProcessing(epoch, null, "The active scene camera could not be verified. Refresh to retry.");
                return;
            }
            PollDocument(session, opening, pollApply: false, refreshInspector: false);
            if (!document.ObserveActiveCamera(out EntityGuid? active) || active is not EntityGuid camera)
            {
                PublishPostProcessing(epoch, null, "No verified active scene camera.");
                return;
            }

            var fields = PostProcessingPanel.Read(document, _tree, camera);
            var planarReflection = PostProcessingPanel.FindActivePlanarReflection(document, _tree);
            if (!document.ObserveActiveCamera(out EntityGuid? current) || document.ObserveEvents() is not { } closing)
            {
                PublishPostProcessing(epoch, null, "Camera fields could not be verified. Refresh to retry.");
                return;
            }
            PollDocument(session, closing, pollApply: false, refreshInspector: false);
            if (current != camera || !ReadPersistence(session).Matches(before) || fields.Count == 0 ||
                fields.Any(field => !field.Target.IsCurrent(_tree, checkStamp: true)) ||
                (planarReflection is { } activeReflection && !activeReflection.Target.IsCurrent(_tree, checkStamp: true)))
            {
                PublishPostProcessing(epoch, null, "The active scene camera changed or its fields are unavailable. Refresh to retry.");
                return;
            }
            bool writable = before.Writable && _batchWritable;
            var view = new PostProcessingView(epoch, lifetime, before.State?.Token, camera, _tree.NameOf(camera),
                writable, fields, planarReflection);
            lock (_lock)
            {
                if (!_postProcessingOpen || lifetime != MeshDocumentLifetime || epoch != _postProcessingEpoch) return;
                _postProcessingView = view;
                PublishPostProcessing(epoch, view, writable ? "" : "Read-only. A writable document and guarded editing support are required.");
            }
        }
        catch (Exception error) when (error is GameplayException or IOException)
        {
            PublishPostProcessing(epoch, null, "Camera fields unavailable. " + error.Message);
        }
    }

    internal bool CommitPostProcessing(PostProcessingDraft draft, PropertyValue value, Action<BatchReplayResult> completed)
    {
        var view = draft.View;
        var target = draft.Input.Target;
        bool Current() => !_stopping && _postProcessingOpen && view.Lifetime == MeshDocumentLifetime &&
            !_dragActive && !_gizmoActive && _queuedGizmoBegins == 0 && _requestedGroup is null && !_groupSettling &&
            draft.CanSubmit(_postProcessingView);
        lock (_lock)
        {
            PropertyValue? resolvedOriginal = target.Value ?? (draft.Input.Field.Optional ? PropertyValue.Absent : null);
            if (_postProcessingWriting || _batchSettling || !Current() || view.Document is not DocumentToken token ||
                resolvedOriginal is not PropertyValue original || original == value) return false;
            var pinnedTarget = target.Value is null ? target with { Value = PropertyValue.Absent } : target;
            _postProcessingWriting = true;
            Enqueue(session =>
            {
                var result = new BatchReplayResult(BatchReplayState.Retry,
                    $"{view.Label} ({view.Camera}) changed. Refresh before editing.");
                try
                {
                    var label = $"{view.Label} · {draft.Input.Field.Path}";
                    var write = new PropertyWrite(pinnedTarget.Address, original, value);
                    var edit = new BatchPropertyEdit(label, [pinnedTarget], [write]);
                    if (_document is RemoteAuthoringDocument document && document.ObserveEvents() is { } events)
                    {
                        PollDocument(session, events, pollApply: false, refreshInspector: false);
                        if (ReadPersistence(session).State?.Token == token && document.ObserveActiveCamera(out EntityGuid? camera) &&
                            camera == view.Camera && ReadPersistence(session).State?.Token == token)
                        {
                            result = SettlePropertyBatch(session, edit, true, view.Lifetime, expectedRevision: token.DocumentRevision,
                                sendGuard: () => Current() && pinnedTarget.IsCurrent(_tree, checkStamp: true), directEdit: true);
                            if (result.State == BatchReplayState.Committed && view.Lifetime == MeshDocumentLifetime &&
                                _history is { } history && _historyTarget is { } historyTarget)
                            {
                                history.Record(new EditTransaction(label, [write], [edit]), historyTarget.Committed([]));
                                history.Update();
                                PostHistory(view.Lifetime);
                                result = result with { Notice = ApplyVerifiedEdit(view.Lifetime, result.Notice, publishStatus: false) };
                            }
                            else PostHistory(view.Lifetime);
                        }
                    }
                }
                catch (Exception error) when (error is GameplayException or IOException)
                {
                    if (result.State == BatchReplayState.Committed)
                        result = result with { Notice = $"{view.Label} ({view.Camera}) was edited. Check Apply before retrying. {error.Message}" };
                    else result = new(BatchReplayState.Retry, $"Could not verify {view.Label} ({view.Camera}). {error.Message}");
                }
                finally
                {
                    lock (_lock) _postProcessingWriting = false;
                }
                _post(() => completed(result));
                PostApplyState(view.Lifetime);
                PollDocument(session, pollApply: false, refreshInspector: false);
                PostInspector();
            });
            return true;
        }
    }

    internal bool CommitPlanarReflection(PostProcessingView view, EntityGuid targetNode, bool enable,
        Action<BatchReplayResult> completed)
    {
        bool Current() => !_stopping && _postProcessingOpen && view.Lifetime == MeshDocumentLifetime &&
            !_dragActive && !_gizmoActive && _queuedGizmoBegins == 0 && _requestedGroup is null && !_groupSettling &&
            ReferenceEquals(view, _postProcessingView) && view.Writable && view.Document is not null;
        lock (_lock)
        {
            if (_postProcessingWriting || _batchSettling || !Current() || view.Document is not DocumentToken token)
                return false;
            _postProcessingWriting = true;
            Enqueue(session =>
            {
                var result = new BatchReplayResult(BatchReplayState.Retry,
                    $"Planar reflection on {targetNode} changed. Refresh before editing.");
                try
                {
                    if (_document is RemoteAuthoringDocument document &&
                        PostProcessingPanel.TryFindPlanarReflectionSchema(document.Schema, out TypeId component,
                            out FieldId field, out long offValue, out long onValue) &&
                        document.ObserveEvents() is { } events)
                    {
                        PollDocument(session, events, pollApply: false, refreshInspector: false);
                        if (ReadPersistence(session).State?.Token == token &&
                            _tree.Contains(targetNode) && _tree.ComponentsOf(targetNode).Contains(component))
                        {
                            var address = new SceneAddress(targetNode, component, field);
                            PropertyValue wanted = PropertyValue.FromEnum(enable ? onValue : offValue);
                            BatchPropertyTarget? pinned = !enable && view.PlanarReflection is { } active && active.Node == targetNode
                                ? active.Target : null;
                            PropertyValue? prior = pinned?.Value ?? document.GetProperty(address);
                            if (prior is PropertyValue original && original != wanted)
                            {
                                var target = pinned ?? new BatchPropertyTarget(address, original,
                                    _tree.IncarnationOf(targetNode), _tree.ComponentIncarnationOf(address),
                                    _tree.PropertyStamp(address));
                                string nodeName = _tree.NameOf(targetNode);
                                string displayName = string.IsNullOrEmpty(nodeName) ? targetNode.Value.ToString("N")[..8] : nodeName;
                                string label = $"{displayName} · Renderable.planarReflection";
                                var write = new PropertyWrite(address, original, wanted);
                                var edit = new BatchPropertyEdit(label, [target], [write]);
                                if (ReadPersistence(session).State?.Token == token)
                                {
                                    result = SettlePropertyBatch(session, edit, true, view.Lifetime,
                                        expectedRevision: token.DocumentRevision,
                                        sendGuard: () => Current() && target.IsCurrent(_tree, checkStamp: true),
                                        directEdit: true);
                                    if (result.State == BatchReplayState.Committed && view.Lifetime == MeshDocumentLifetime &&
                                        _history is { } history && _historyTarget is { } historyTarget)
                                    {
                                        history.Record(new EditTransaction(label, [write], [edit]), historyTarget.Committed([]));
                                        history.Update();
                                        PostHistory(view.Lifetime);
                                        result = result with { Notice = ApplyVerifiedEdit(view.Lifetime, result.Notice, publishStatus: false) };
                                    }
                                    else PostHistory(view.Lifetime);
                                }
                            }
                            else if (prior is PropertyValue unchanged && unchanged == wanted)
                            {
                                result = new BatchReplayResult(BatchReplayState.Committed, "Planar reflection is already in the requested state.");
                            }
                        }
                    }
                }
                catch (Exception error) when (error is GameplayException or IOException)
                {
                    if (result.State == BatchReplayState.Committed)
                        result = result with { Notice = $"Planar reflection on {targetNode} was edited. Check Apply before retrying. {error.Message}" };
                    else result = new(BatchReplayState.Retry, $"Could not verify planar reflection on {targetNode}. {error.Message}");
                }
                finally
                {
                    lock (_lock) _postProcessingWriting = false;
                }
                _post(() => completed(result));
                PostApplyState(view.Lifetime);
                PollDocument(session, pollApply: false, refreshInspector: false);
                PostInspector();
            });
            return true;
        }
    }

    public void SetHierarchyFilter(HierarchyFilter filter)
    {
        lock (_lock)
        {
            if (!_hierarchyFilter.EquivalentTo(filter)) _hierarchyFilter = filter;
        }
    }

    public void SelectMatchingLights(HierarchyFilter filter, IReadOnlyList<HierarchyRow> expected, ulong selection,
        Action<bool, string> completed)
    {
        long lifetime = MeshDocumentLifetime;
        Enqueue(session =>
        {
            const string stale = "The lights, filter or selection changed. Review the matches and try again.";
            bool Current() => !_stopping && lifetime == MeshDocumentLifetime && ReferenceEquals(_hierarchyFilter, filter) &&
                selection == _requestedSelectionGeneration && !_dragActive && !_gizmoActive && _queuedGizmoBegins == 0 &&
                _requestedGroup is null && !_groupSettling && _reparentSource is null && _alignment is null;
            void Result(bool allowed, string reason, long? observation = null) => _post(() =>
            {
                lock (_lock)
                {
                    if (allowed && (!Current() || _hierarchyObservation != observation)) completed(false, stale);
                    else completed(allowed, reason);
                }
            });
            lock (_lock)
                if (!Current()) { Result(false, stale); return; }

            if (_document is not RemoteAuthoringDocument document ||
                session.Authoring.DocumentState().Value is not { } before || document.ObserveEvents() is not { } opening)
            {
                Result(false, "The current document could not be verified. Try again.");
                return;
            }
            PollDocument(session, opening, pollApply: false, refreshOverlay: false);
            var kinds = SceneMarkers.ReadLightKinds(document, _tree);
            if (document.ObserveEvents() is not { } closing)
            {
                Result(false, "Light types could not be verified. Try again.");
                return;
            }
            PollDocument(session, closing, pollApply: false, refreshOverlay: false);
            if (session.Authoring.DocumentState().Value?.Token != before.Token || !_tree.OrderSynchronized)
            {
                Result(false, stale);
                return;
            }

            var projection = filter.Project(SceneMarkers.Rows(_tree, document.Schema, kinds));
            if (!SameLightKinds(kinds))
            {
                _hierarchyLightKinds = kinds;
                ++_hierarchyLightRevision;
                PostHierarchy(session, refreshOverlay: false);
            }
            if (kinds is null || !projection.LightKindsComplete)
            {
                Result(false, "Some light types could not be verified. Try again.");
                return;
            }
            if (!projection.SameMatchingLights(expected))
            {
                Result(false, stale);
                return;
            }
            lock (_lock)
            {
                if (!Current()) { Result(false, stale); return; }
                Result(true, "", _hierarchyObservation);
            }
        });
    }

    private bool HierarchyNavigationCurrent(long lifetime, ulong selection) =>
        !_stopping && lifetime == MeshDocumentLifetime && selection == _requestedSelectionGeneration &&
        !_dragActive && !_gizmoActive && _queuedGizmoBegins == 0 && _requestedGroup is null &&
        !_groupSettling && _reparentSource is null && _alignment is null;

    private bool ObserveHierarchyForNavigation(RemoteSession session)
    {
        if (_document is not RemoteAuthoringDocument document ||
            session.Authoring.DocumentState().Value is not { } before ||
            document.ObserveEvents() is not { } events) return false;

        PollDocument(session, events, pollApply: false, refreshOverlay: false);
        return session.Authoring.DocumentState().Value?.Token == before.Token && _tree.OrderSynchronized;
    }

    internal bool IsHierarchyObservationCurrent(long lifetime, long observation)
    {
        lock (_lock)
            return !_stopping && lifetime == MeshDocumentLifetime && observation == _hierarchyObservation;
    }

    internal sealed record NamedSelectionIntent(long Lifetime, ulong Selection, long Observation,
        HierarchyFilter Filter, ulong Visibility, ulong Projection);
    internal sealed record NamedSelectionResolution(string? Scope, string? Fingerprint,
        IReadOnlyList<(EntityGuid Node, object Identity)>? Rows, string? Error = null);
    private readonly Dictionary<(string Scope, Guid Id), NamedSelectionBinding> _namedBindings = [];
    private readonly Dictionary<(string Scope, Guid Id), EntityGuid> _namedInvalidated = [];
    private DocumentToken? _namedOpening;
    private DocumentToken? _namedPendingReopen;

    internal NamedSelectionIntent CaptureNamedSelectionIntent(ulong selection)
    {
        lock (_lock) return new(MeshDocumentLifetime, selection, _hierarchyObservation, _hierarchyFilter,
            _visibilityIntent, NavigationGeneration);
    }

    internal bool NamedSelectionCurrent(NamedSelectionIntent intent)
    {
        lock (_lock) return HierarchyNavigationCurrent(intent.Lifetime, intent.Selection) &&
            intent.Observation == _hierarchyObservation && ReferenceEquals(intent.Filter, _hierarchyFilter) &&
            intent.Visibility == _visibilityIntent && intent.Projection == NavigationGeneration;
    }

    internal Task<NamedSelectionResolution> ReadNamedSelectionScope(NamedSelectionIntent intent) => DocumentWork(session =>
    {
        try
        {
            if (!NamedSelectionCurrent(intent) || !ObserveHierarchyForNavigation(session) || !NamedSelectionCurrent(intent))
                return NamedSelectionError("The scene changed. Refresh Named Selections.");
            return session.Authoring.DocumentState().Value is { Provenance: Provenance.HandAuthored } state
                ? new NamedSelectionResolution(RenderLookStore.ScopeFor(state), null, null)
                : NamedSelectionError("Named Selections require an open hand-authored scene.");
        }
        catch (Exception e) when (SavedSceneWorkspace.IsLocalFailure(e) || e is GameplayException)
        {
            return NamedSelectionError(e.Message);
        }
    }, NamedSelectionError("The scene connection is unavailable."));

    internal Task<NamedSelectionResolution> ResolveNamedSelection(NamedSelectionIntent intent, string scope, Guid id,
        NamedSelection? entry, IReadOnlyList<HierarchyRow> selected) => DocumentWork(session =>
    {
        const string stale = "The scene or selection changed. Refresh Named Selections and try again.";
        try
        {
            var current = session.Authoring.DocumentStateWithSourceFingerprint();
            if (!current.IsOk)
                return NamedSelectionError($"Cannot verify the saved source ({current.Error}). Use a supported Runtime.");
            if (current.Value is not { Provenance: Provenance.HandAuthored } state)
                return NamedSelectionError("Named Selections require an open hand-authored scene.");

            var nodes = entry?.Nodes ?? selected.Select(row => row.Node).ToArray();
            if (nodes.Count is < NamedSelection.MinMembers or > NamedSelection.MaxMembers || nodes.Distinct().Count() != nodes.Count)
                return NamedSelectionError("Select 2 to 64 distinct nodes.");
            if (!NamedSelectionCurrent(intent)) return NamedSelectionError(stale);
            if (ReadHierarchyProjection(session, intent.Projection, intent.Lifetime) != state.Token)
                return NamedSelectionError("The current document is not the settled Runtime projection. Check Apply and try again.");
            if (!NamedSelectionCurrent(intent) || !_tree.OrderSynchronized) return NamedSelectionError(stale);

            var key = (scope, id);
            NamedSelectionBinding? existing;
            lock (_lock)
            {
                existing = _namedBindings.GetValueOrDefault(key);
                if (_namedInvalidated.TryGetValue(key, out var replaced))
                    return NamedSelectionError("A saved member was removed or replaced: " + DescribeNamedMember(replaced));
            }
            if (entry is not null && existing?.Lifetime == intent.Lifetime &&
                (existing.Fingerprint != entry.Fingerprint || existing.Rows.Count != nodes.Count))
                return NamedSelectionError("The saved set membership or source changed. Review the library.");
            var missing = nodes.Where(node => _tree.IncarnationOf(node) is null ||
                (existing?.Lifetime == intent.Lifetime && !existing.Matches(_tree, node))).ToArray();
            if (missing.Length != 0)
            {
                if (existing is not null)
                    lock (_lock) _namedInvalidated.TryAdd(key, missing[0]);
                return NamedSelectionError("Members are missing or replaced: " + string.Join(", ", missing.Select(DescribeNamedMember)));
            }
            if (entry is null && selected.Any(row => !ReferenceEquals(row.Incarnation, _tree.IncarnationOf(row.Node))))
                return NamedSelectionError(stale);

            var members = nodes.ToHashSet();
            var rows = _tree.Order.Where(members.Contains).Select(node => (Node: node, Identity: _tree.IncarnationOf(node)!)).ToArray();
            if (rows.Length != nodes.Count) return NamedSelectionError(stale);
            if (!intent.Filter.IncludesSelection(_tree, nodes, _hierarchyLightKinds))
            {
                var filtered = intent.Filter.Project(SceneMarkers.Rows(_tree, _document!.Schema, _hierarchyLightKinds));
                return NamedSelectionError("Reveal filtered members: " +
                    string.Join(", ", nodes.Where(node => !filtered.Visible(node)).Select(DescribeNamedMember)));
            }
            if (!ConfirmHostedPicking(session, intent.Visibility))
                return NamedSelectionError("The viewport policy changed or is unavailable. Review it and try again.");
            var hidden = nodes.Where(node => _hostedMembership?.Visible(node) == false).ToArray();
            if (hidden.Length > 0)
                return NamedSelectionError("Reveal hidden members: " + string.Join(", ", hidden.Select(DescribeNamedMember)));

            bool durable = entry is null || existing?.Lifetime != intent.Lifetime;
            if (durable && (state.Dirty || (entry is not null && _namedOpening != state.Token)))
                return NamedSelectionError(entry is null ? "Save the scene explicitly before saving a named selection." :
                    "This opening cannot verify the saved group. Reopen the unchanged source or save a new set.");
            if (RenderLookStore.ScopeFor(state, durable, out var localDigest) != scope)
                return NamedSelectionError("The scene source changed. Refresh Named Selections.");
            if (durable && (localDigest is null || localDigest != state.SourceFingerprint ||
                    (entry is not null && entry.Fingerprint != localDigest)))
                return NamedSelectionError("The saved source does not match. Review the group and save a new set explicitly.");
            if (ReadHierarchyProjection(session, intent.Projection, intent.Lifetime) != state.Token ||
                !ConfirmHostedPicking(session, intent.Visibility) ||
                !NamedSelectionCurrent(intent) || rows.Any(row => !ReferenceEquals(row.Identity, _tree.IncarnationOf(row.Node))))
                return NamedSelectionError(stale);

            if (durable && (RenderLookStore.ScopeFor(state, sample: true, out var finalDigest) != scope || finalDigest != localDigest))
                return NamedSelectionError("The saved source changed while checking it. Try again.");
            return new NamedSelectionResolution(scope, localDigest, rows);
        }
        catch (Exception e) when (SavedSceneWorkspace.IsLocalFailure(e) || e is GameplayException)
        {
            return NamedSelectionError(e.Message);
        }
    }, NamedSelectionError("The scene connection is unavailable."));

    internal bool BindNamedSelection(NamedSelectionIntent intent, string scope, Guid id, string fingerprint,
        IReadOnlyList<(EntityGuid Node, object Identity)> rows)
    {
        lock (_lock)
        {
            if (!NamedSelectionCurrent(intent) || _namedInvalidated.ContainsKey((scope, id))) return false;
            _namedBindings[(scope, id)] = new(intent.Lifetime, fingerprint, rows.ToDictionary(row => row.Node, row => row.Identity));
            return true;
        }
    }

    internal void ForgetNamedSelection(string scope, Guid id)
    {
        lock (_lock)
        {
            _namedBindings.Remove((scope, id));
            _namedInvalidated.Remove((scope, id));
        }
    }

    private string DescribeNamedMember(EntityGuid node) =>
        _tree.NameOf(node) is { Length: > 0 } name ? $"{name} ({node})" : node.ToString();

    private static NamedSelectionResolution NamedSelectionError(string error) => new(null, null, null, error);

    internal void VerifyHierarchyLocation(HierarchyLocation target, HierarchyFilter filter, ulong selection,
        Action<bool> completed)
    {
        long lifetime = MeshDocumentLifetime;
        Enqueue(session =>
        {
            long? observation = null;
            if (ObserveHierarchyForNavigation(session) && target.Matches(_tree))
            {
                lock (_lock)
                    if (HierarchyNavigationCurrent(lifetime, selection) && _hierarchyFilter.EquivalentTo(filter))
                        observation = _hierarchyObservation;
            }
            _post(() =>
            {
                bool current;
                lock (_lock) current = observation == _hierarchyObservation && HierarchyNavigationCurrent(lifetime, selection) &&
                    _hierarchyFilter.EquivalentTo(filter);
                completed(current);
            });
        });
    }

    internal void ResolveSelectionHistory(IReadOnlyList<SelectionHistoryCandidate> candidates, long lifetime,
        ulong selection, Action<SelectionHistoryCandidate?, int, long?> completed)
    {
        Enqueue(session =>
        {
            SelectionHistoryCandidate? target = null;
            long? observation = null;
            int skipped = 0;
            if (ObserveHierarchyForNavigation(session))
            {
                foreach (var candidate in candidates)
                {
                    if (candidate.Visit.Matches(lifetime, candidate.Visit.Node, _tree.IncarnationOf(candidate.Visit.Node)))
                    {
                        target = candidate;
                        break;
                    }
                    ++skipped;
                }
                lock (_lock)
                    if (HierarchyNavigationCurrent(lifetime, selection)) observation = _hierarchyObservation;
            }

            _post(() =>
            {
                bool current;
                lock (_lock) current = observation == _hierarchyObservation && HierarchyNavigationCurrent(lifetime, selection);
                completed(target, skipped, current ? observation : null);
            });
        });
    }

    private bool HierarchyProjectionCurrent(RemoteSession session, HierarchyLocation target,
        ulong generation, long lifetime) =>
        ReadHierarchyProjection(session, generation, lifetime) is not null && target.Matches(_tree);

    private DocumentToken? ReadHierarchyProjection(RemoteSession session, ulong generation, long lifetime)
    {
        if (_document is not RemoteAuthoringDocument document ||
            session.Authoring.DocumentState().Value is not { } before ||
            document.ObserveEvents() is not { } events) return null;
        PollDocument(session, events, pollApply: false, refreshOverlay: false);
        var apply = document.ApplyStatus();
        if (!apply.IsOk || !ProjectionAvailable(apply.Value) ||
            session.Authoring.DocumentState().Value?.Token != before.Token ||
            apply.Value?.CurrentDocumentRevision != before.Token.DocumentRevision) return null;
        if (apply.Value.Projection is { } projected)
            return projected.Generation == generation && projected.Receipt.DocumentRevision == before.Token.DocumentRevision
                ? before.Token : null;
        return generation == 0 && !before.Dirty && _hierarchyStartupLifetime == lifetime &&
            _hierarchyStartupRevision == before.Token.DocumentRevision && apply.Value.Request is null ? before.Token : null;
    }

    private volatile bool _supportsMarquee;
    private bool SameLightKinds(IReadOnlyDictionary<EntityGuid, HierarchyLightKind?>? kinds) =>
        kinds is null ? _hierarchyLightKinds is null : _hierarchyLightKinds is { } previous &&
        kinds.Count == previous.Count && kinds.All(pair => previous.TryGetValue(pair.Key, out var kind) && kind == pair.Value);

    private void RefreshHierarchyLightKinds()
    {
        if (_document is not { } document) return;
        var kinds = SceneMarkers.ReadLightKinds(document, _tree);
        if (SameLightKinds(kinds)) return;
        _hierarchyLightKinds = kinds;
        ++_hierarchyLightRevision;
    }

    private bool StructureAllowed(HierarchyFilter? intent) =>
        intent is null || (!intent.Active && ReferenceEquals(_hierarchyFilter, intent));

    private ulong? SendGuardedEdit(RemoteSession session, JsonValue parameters, Func<bool> current)
    {
        lock (_lock)
            return current() ? session.Send("authoring.submitTransaction", parameters) : null;
    }
    public event Action<string?>? GuideFeedback;
    private ApplyStatus? _postedApplyStatus;
    public event Action<ApplyStatus, string>? ApplyStateChanged;
    public event Action<long, DocumentInfo?, ApplyTaskUpdate>? ApplyTaskObserved;
    private DocumentInfo? _taskDocument;
    public event Action<bool, bool>? ApplyControlsChanged;
    // Plan 0068 M6: whether the Runtime is playing (false: paused).
    public event Action<bool>? PlayStateChanged;
    public event Action<IReadOnlyList<EntityGuid>>? NodesDestroyed;
    public event Action<string>? EditNotice;
    public event Action<EntityGuid>? NodeCreatedByEditor;
    public event Action<InspectorSnapshot>? InspectorChanged;
    public event Action<BatchInspectorSnapshot>? BatchInspectorChanged;
    public event Action<long, string>? AssetReferenceInvalidated;
    public event Action<GizmoSnapshot>? GizmoChanged;
    public event Action<long>? GroupGrabEnded;
    public event Action<HistorySnapshot>? HistoryChanged;
    public event Action<double, string>? CommitApplied;

    /// <summary>The session file's path, for the CLI command lines the log prints.</summary>
    internal bool SceneStatisticsCurrent(SceneStatisticsIntent intent, DocumentToken? document)
    {
        lock (_lock)
            return !_stopping && intent.Current && intent.Lifetime == MeshDocumentLifetime &&
                (document is null || document == _bistroLocatorDocument);
    }

    internal void ReadSceneStatistics(SceneStatisticsIntent intent, Action<SceneStatisticsReport, bool> completed)
    {
        var stats = new SceneStatistics();
        string scope = intent.Root is null ? "Whole scene" : $"Selected subtree {intent.Root}";
        DocumentToken? token = null;
        AssetGuid? scene = null;
        ulong? nodes = null, projection = null;
        long began = Stopwatch.GetTimestamp();
        bool Deadline() => Stopwatch.GetElapsedTime(began) >= TimeSpan.FromSeconds(30);

        void Finish(bool stale)
        {
            var report = stats.Report(scope, scene, token, nodes, projection);
            _post(() =>
            {
                if (intent.Current) completed(report, stale || !SceneStatisticsCurrent(intent, token));
            });
        }

        void Continue(Action<RemoteSession> next) => Enqueue(session =>
        {
            if (!intent.Current) return;
            if (Deadline())
            {
                stats.IncompleteBindings("The read budget expired. Showing historical results from completed reads.");
                Finish(true);
                return;
            }
            if (intent.Lifetime != MeshDocumentLifetime ||
                (token.HasValue && !SceneStatisticsCurrent(intent, token)))
            {
                stats.IncompleteBindings("The document changed during the read. Refresh to inspect its current revision.");
                Finish(true);
                return;
            }
            try { next(session); }
            catch (RemoteException error)
            {
                stats.IncompleteBindings("Read interrupted. " + error.Message);
                Finish(true);
                throw;
            }
        });

        void Settle(RemoteSession session)
        {
            var after = session.Authoring.DocumentState();
            bool stale = Deadline() || !after.IsOk || after.Value?.Token != token || !RootCurrent();
            if (stale) stats.IncompleteBindings("The document or scope could not be confirmed. Refresh to check again.");
            if (after.IsOk) ObserveBistroLocatorDocument(after.Value?.Token);
            Finish(stale);
        }

        bool RootCurrent() => intent.Root is not { } root ||
            intent.RootIdentity is not null && ReferenceEquals(intent.RootIdentity, _tree.IncarnationOf(root));

        Continue(session =>
        {
            var before = session.Authoring.DocumentState();
            if (!Deadline()) projection = session.Control.Status().SceneGeneration;
            if (!before.IsOk || before.Value is not { } state ||
                _document is not RemoteAuthoringDocument document || !RootCurrent())
            {
                stats.IncompleteBindings("The current document or selected subtree is unavailable.");
                Finish(false);
                return;
            }
            token = state.Token;
            scene = state.Scene;
            ObserveBistroLocatorDocument(token);
            var summary = Deadline() ? null : document.Info();
            if (summary is null || summary.Scene != state.Scene || summary.NodeCount > SceneStatistics.NodeLimit)
            {
                if (intent.Root is null && summary?.Scene == state.Scene) nodes = summary.NodeCount;
                stats.IncompleteBindings(summary is null ? "Document counts are unavailable." : "The document exceeds the 8,192-node scan limit.");
                Continue(Settle);
                return;
            }
            if (intent.Root is null) nodes = summary.NodeCount;
            var roster = Deadline() ? null : document.ObserveNodes();
            var selected = roster is not null && (ulong)roster.Count == summary.NodeCount
                ? SceneStatistics.SelectScope(roster, intent.Root) : null;
            if (selected is null)
            {
                stats.IncompleteBindings("The Hierarchy could not be completely read.");
                Continue(Settle);
                return;
            }
            nodes = (ulong)selected.Length;
            if (intent.Root is { } root)
                scope = $"{(string.IsNullOrEmpty(selected[0].Name) ? "Unnamed node" : selected[0].Name)} · {root}";
            if (SceneSchema.AddressOf(document.Schema, default, "Renderable", "meshAsset") is not { } mesh ||
                SceneSchema.AddressOf(document.Schema, default, "Renderable", "materialAsset") is not { } material)
            {
                stats.IncompleteBindings("The Runtime does not expose both reference fields.");
                Continue(Settle);
                return;
            }
            Continue(current =>
            {
                var catalog = current.Assets.ListAssets();
                stats.Catalog = catalog.IsOk ? catalog.Value.ToDictionary(item => item.Guid, item => item.Type) : null;
                if (!catalog.IsOk) stats.IncompleteBindings("Running Runtime catalog unavailable.");
                ReadNodes(current, 0);
            });

            void ReadNodes(RemoteSession current, int offset)
            {
                if (offset >= selected.Length) { ReadMaterials(stats.Materials.ToArray(), 0, current); return; }
                var batch = selected.Skip(offset).Take(SceneStatistics.NodeSliceSize).ToArray();
                var components = document.ObserveComponents(batch.Select(node => node.Node).ToArray());
                if (components is null || components.Count != batch.Length)
                    stats.IncompleteBindings("Some node components could not be read.");
                else if (!Deadline())
                {
                    var subjects = batch.Where((_, index) => components[index].Contains(mesh.Component)).ToArray();
                    var addresses = subjects.SelectMany(node => new[] { mesh with { Node = node.Node }, material with { Node = node.Node } }).ToArray();
                    var values = document.GetProperties(addresses);
                    for (int index = 0; index < subjects.Length; ++index)
                    {
                        int item = index * 2;
                        var subject = subjects[index];
                        stats.Renderable(subject, addresses[item], values.ElementAtOrDefault(item), addresses[item + 1],
                            values.ElementAtOrDefault(item + 1), _tree.IncarnationOf(subject.Node),
                            _tree.ComponentIncarnationOf(addresses[item]));
                    }
                }
                Continue(next => ReadNodes(next, offset + batch.Length));
            }

            void ReadMaterials(AssetGuid[] guids, int index, RemoteSession current)
            {
                if (index == guids.Length)
                {
                    var metrics = stats.Meshes.Concat(stats.Textures).ToArray();
                    Continue(next => ReadMetrics(metrics, 0, next));
                    return;
                }
                var batch = guids.Skip(index).Take(SceneStatistics.MaterialSliceSize)
                    .Select(guid => (Guid: guid, Request: current.Send("assets.get",
                        JsonValue.NewObject().Set("guid", Codec.Encode(guid))))).ToArray();
                foreach (var entry in batch)
                {
                    var outcome = current.AwaitResult(entry.Request);
                    var details = outcome.Find("ok") is { } value ? Codec.DecodeAssetDetails(value) : null;
                    stats.Material(entry.Guid, details);
                }
                Continue(next => ReadMaterials(guids, index + batch.Length, next));
            }

            void ReadMetrics(AssetGuid[] guids, int offset, RemoteSession current)
            {
                if (offset == guids.Length) { Settle(current); return; }
                var batch = guids.Skip(offset).Take(ContentMetrics.Limit).ToArray();
                var result = current.Assets.ContentMetrics(batch);
                if (result.IsOk)
                {
                    foreach (var row in result.Value.Rows) stats.Metric(row.Guid, row.Result);
                    Continue(next => ReadMetrics(guids, offset + batch.Length, next));
                }
                else
                {
                    stats.UnavailableMetrics(guids.Skip(offset), "Cooked metrics unavailable: " + result.Error + ".");
                    Continue(Settle);
                }
            }
        });
    }

    internal void LocateSceneStatistic(SceneStatisticsIntent intent, SceneStatisticsReport report,
        MissingSceneBinding missing, ulong selection, Action<bool> done) => Enqueue(session =>
    {
        bool Current()
        {
            lock (_lock) return SceneStatisticsCurrent(intent, report.Document) && !_dragActive && !_gizmoActive &&
                _requestedGroup is null && _requestedSelectionGeneration == selection;
        }
        bool SameOccurrence() => missing.CanLocate &&
            ReferenceEquals(_tree.IncarnationOf(missing.Address.Node), missing.NodeIdentity) &&
            ReferenceEquals(_tree.ComponentIncarnationOf(missing.Address), missing.ComponentIdentity) &&
            (intent.Root is not { } root || ReferenceEquals(intent.RootIdentity, _tree.IncarnationOf(root)));
        bool Verify()
        {
            if (report.Document is not { } token || _document is not { } document ||
                !Current() || !SameOccurrence()) return false;
            var before = session.Authoring.DocumentState();
            if (!before.IsOk || before.Value?.Token != token ||
                document.GetProperty(missing.Address) != PropertyValue.FromAsset(missing.Asset)) return false;
            var asset = session.Assets.GetAsset(missing.Asset);
            var current = session.Authoring.DocumentState();
            if (current.IsOk) ObserveBistroLocatorDocument(current.Value?.Token);
            return !asset.IsOk && asset.Error == AssetError.UnknownAsset &&
                current.IsOk && current.Value?.Token == token && SameOccurrence() && Current();
        }
        bool verified = Verify();
        _post(() => done(verified && Current()));
    });

    // Query work stays on this worker; posted callbacks own their values.
    public void CaptureAssetReference(EntityGuid node, TypeId component, FieldId field,
                                      Action<AssetReferenceTarget?, string?> done) => Enqueue(session =>
    {
        PollDocument(session);
        if (_referencePicker is not null || _document is null || _inspector is null || _selected != node || !_tree.Contains(node))
        { _post(() => done(null, "the target is no longer available")); return; }
        _inspector.Refresh(node);
        InspectorField? current = _inspector.Fields.FirstOrDefault(f => f.Component == component && f.Field.Id == field);
        var picker = current is null ? null : AssetReferencePicker.Capture(++_referenceRequest, node, current, _inspector.Fields);
        if (picker is null) { _post(() => done(null, "the reference cannot be read or edited")); return; }
        _referencePicker = picker;
        _post(() => done(picker.Target, null));
    });

    public void CancelAssetReference(long request) => Enqueue(_ =>
    {
        if (_referencePicker?.Target.Request == request)
        { _referencePicker.Invalidate("the choice was cancelled"); _referencePicker = null; }
    });

    public void ConfirmAssetReference(long request, long listRequest, AssetGuid candidate, Action settled) => Edit(document =>
    {
        if (_referencePicker?.Target.Request != request || _inspector is null)
            return (EditPlan.Refused("choose asset", "the choice expired"), null);
        _inspector.Refresh(_selected);
        return (_referencePicker.Confirm(_inspector, _selected, candidate, listRequest), null);
    }, () =>
    {
        if (_referencePicker?.Target.Request == request) _referencePicker = null;
        _post(settled);
    });

    public void RefreshInspector(Action? settled = null) => Enqueue(_ =>
    {
        PostInspector();
        if (settled is not null) _post(settled);
    });

    private void ReferenceInvalidated(string? before)
    {
        if (before is null && _referencePicker is { Refusal: string reason } picker)
            _post(() => AssetReferenceInvalidated?.Invoke(picker.Target.Request, reason));
    }

    /// <summary>Plan 0068 M3 (Spec 0068 R4): a field's text committed as one transaction (then an apply), or its refusal shown.</summary>
    public void CommitField(string path, string text, Action? settled = null) =>
        Edit(document => (_inspector!.Commit(path, text), null), settled is null ? null : () => _post(settled));

    /// <summary>Spec 0188 R1: writes all changed Transform fields in one atomic transaction and Undo/Redo step.</summary>
    public void CommitTransform(EntityGuid node, LocalTransform target, string label, Action? settled = null) =>
        Edit(document => (_selected == node && _inspector is not null
            ? _inspector.CommitTransform(target, label)
            : EditPlan.Refused(label, "the selection changed"), null),
            settled is null ? null : () => _post(settled));

    /// <summary>Spec 0188 R2: live coalesced Runtime World preview during Inspector axis drag-scrubbing.</summary>
    public void CommitName(EntityGuid node, string before, string name) =>
        Edit(document => (_selected == node
            ? HierarchyCommands.Rename(_tree, node, before, name)
            : EditPlan.Refused("rename node", "the selection changed"), null));

    /// <summary>Plan 0068 M3: an optional field cleared.</summary>
    public void ClearField(string path) => Edit(document => (_inspector!.Clear(path), null));

    public void AddComponent(TypeId component, HierarchyRow? row = null) =>
        Edit(document => (_inspector!.AddComponent(component), null), protectStructure: true, row: row);

    internal bool BatchRenameAvailable => _nameBatchWritable;

    private BatchRenamePreview? CaptureFilteredRename(DocumentToken token, HierarchyFilter filter,
        IReadOnlyList<NodeSummary> roster, IReadOnlyList<EntityGuid> nodes)
    {
        if (filter.Light is null) return BatchRenamePreview.Capture(token, filter, _tree, roster, nodes);
        if (!filter.IncludesSelection(_tree, nodes, _hierarchyLightKinds)) return null;
        var preview = BatchRenamePreview.Capture(token, HierarchyFilter.Empty, _tree, roster, nodes);
        return preview is null ? null : preview with { Filter = filter };
    }

    private static DocumentToken? ReadRenameToken(RemoteSession session)
    {
        var state = session.Authoring.DocumentState();
        return state.IsOk && state.Value is { Provenance: Provenance.HandAuthored } document ? document.Token : null;
    }

    private bool RenameIntentCurrent(BatchRenameIntent intent, HierarchyFilter filter) =>
        intent.Current && intent.Lifetime == MeshDocumentLifetime && !_stopping && _nameBatchWritable &&
        intent.SelectionGeneration == _requestedSelectionGeneration && ReferenceEquals(_hierarchyFilter, filter) &&
        !_dragActive && !_gizmoActive && _queuedGizmoBegins == 0 && _requestedGroup is null && !_groupSettling &&
        intent.Nodes.SequenceEqual(_selectedNodes);

    internal void PreviewBatchRename(BatchRenameIntent intent, Action<BatchRenamePreview?, string> completed) => Enqueue(session =>
    {
        HierarchyFilter filter;
        lock (_lock) filter = _hierarchyFilter;
        BatchRenamePreview? preview = null;
        string notice = "The selection or document changed. Refresh the preview.";
        try
        {
            if (_document is RemoteAuthoringDocument document &&
                ReadRenameToken(session) is { } token && token.DocumentRevision < ulong.MaxValue &&
                document.ObserveNodes() is { } roster && document.ObserveEvents() is { } events)
            {
                PollDocument(session, events, pollApply: false, refreshInspector: false, refreshOverlay: false);
                bool current;
                lock (_lock) current = RenameIntentCurrent(intent, filter);
                if (current && ReadRenameToken(session) == token)
                    preview = CaptureFilteredRename(token, filter, roster, intent.Nodes);
            }
        }
        catch (Exception error) when (error is GameplayException or IOException)
        {
            notice = "Cannot read the rename preview: " + error.Message;
        }
        _post(() => { if (intent.Current) completed(preview, preview is null ? notice : ""); });
    });

    internal bool CommitBatchRename(BatchRenameIntent intent, BatchRenamePreview preview,
        IReadOnlyList<BatchRenameRow> rows, Action<BatchReplayResult> completed)
    {
        lock (_lock)
        {
            if (_batchSettling || _duplicateBatchQueued || _sceneObjectQueued ||
                !RenameIntentCurrent(intent, preview.Filter)) return false;
            _batchSettling = true;
            Enqueue(session =>
            {
                try
                {
                    var edit = new BatchRenameEdit(preview.Document.DocumentId, rows.Where(row => row.Changed).ToArray());
                    var result = SettleBatchRename(session, edit, true, intent.Lifetime, intent, preview);
                    string notice = result.Notice;
                    if (result.State == BatchReplayState.Committed && intent.Lifetime == MeshDocumentLifetime &&
                        _history is { } history && _historyTarget is { } target)
                    {
                        history.Record(new EditTransaction("Rename nodes", [], [edit]), target.Committed([]));
                        history.Update();
                        PostHistory(intent.Lifetime);
                        notice = ApplyVerifiedEdit(intent.Lifetime, notice, publishStatus: false);
                    }
                    else PostHistory(intent.Lifetime);
                    _post(() =>
                    {
                        completed(result with { Notice = notice });
                        if (intent.Lifetime == MeshDocumentLifetime) EditNotice?.Invoke(notice);
                    });
                    PostApplyState(intent.Lifetime, refreshOverlay: false);
                    PollDocument(session, pollApply: false);
                }
                finally { lock (_lock) _batchSettling = false; }
            });
            return true;
        }
    }

    private BatchReplayResult SettleBatchRename(RemoteSession session, BatchRenameEdit edit, bool forward,
        long lifetime, BatchRenameIntent? intent = null, BatchRenamePreview? preview = null)
    {
        var retry = new BatchReplayResult(BatchReplayState.Retry, "Rename not sent. Refresh the preview or inspect the document before retrying.");
        var conflict = new BatchReplayResult(BatchReplayState.Drop, "A rename target or name changed elsewhere. No names were written.");
        if (_document is not RemoteAuthoringDocument document || edit.Rows.Count == 0) return retry;
        bool SameDocument() => lifetime == MeshDocumentLifetime;
        bool Current() => SameDocument() && !_stopping && _nameBatchWritable &&
            (intent is null || preview is not null && RenameIntentCurrent(intent, preview.Filter));
        bool OccurrencesMatch() => edit.Rows.All(row => ReferenceEquals(row.Target.Occurrence, _tree.IncarnationOf(row.Target.Node)));
        bool Observe(IReadOnlyList<Event>? events)
        {
            if (events is null) return false;
            PollDocument(session, events, pollApply: false, allowOrderRefresh: false, refreshInspector: false,
                refreshOverlay: false, refreshHierarchy: false);
            return true;
        }

        var writes = edit.Rows.Select(row => new SetNodeName(row.Target.Node, forward ? row.After : row.Target.Before)).ToArray();
        bool sent = false, committed = false;
        BatchReplayResult Uncertain()
        {
            if (SameDocument())
            {
                _apply?.RequireExplicitApply("name batch could not be verified");
                if (intent is not null) _history?.DiscardRedo();
            }
            string targets = string.Join(", ", writes.Select(write => write.Node));
            return new(BatchReplayState.Drop, (committed ? "Names committed, but history is unavailable" : "Rename outcome unknown") +
                $" for {targets}. Inspect the current names and confirm settlement before retrying. Apply explicitly.");
        }
        try
        {
            lock (_lock) if (!Current()) return retry;
            if (document.Info() is not { Provenance: Provenance.HandAuthored, SupportsGuardedNameTransactions: true })
                return new(BatchReplayState.Retry, "This Runtime does not support guarded name transactions for the open document.");
            if (ReadRenameToken(session) is not { } before || before.DocumentRevision == ulong.MaxValue)
                return retry;
            if (before.DocumentId != edit.Document) return conflict;
            if (preview is not null && before != preview.Document) return retry with
                { Notice = "The document changed after preview. Refresh before confirming." };
            if (document.ObserveNodes() is not { } roster || !Observe(document.ObserveEvents()) ||
                ReadRenameToken(session) != before) return retry;
            if (!OccurrencesMatch()) return conflict;
            var byNode = roster.ToDictionary(node => node.Node);
            if (edit.Rows.Any(row => !byNode.TryGetValue(row.Target.Node, out var node) ||
                    node.Name != (forward ? row.Target.Before : row.After))) return conflict;
            if (preview is not null && (intent is null ||
                CaptureFilteredRename(before, preview.Filter, roster, intent.Nodes) is not { } current ||
                !current.Targets.SequenceEqual(preview.Targets))) return conflict;

            var commands = JsonValue.NewArray().Push(Codec.Encode(new RequireNameBatchDocument(before)));
            foreach (var write in writes) commands.Push(Codec.Encode(write));
            ulong request;
            lock (_lock)
            {
                if (!Current()) return retry;
                sent = true;
                request = session.Send("authoring.submitTransaction", JsonValue.NewObject().Set("commands", commands));
            }
            var ticket = Codec.DecodeTransactionTicket(session.AwaitResult(request));
            if (ticket is not { First.Value: > 0 } issued || issued.Count != (ulong)writes.Length + 1 ||
                issued.Count - 1 > ulong.MaxValue - issued.First.Value) return Uncertain();
            var failures = document.DrainFailures();
            if (failures.FirstOrDefault(failure => issued.Contains(failure.Ticket)) is { Ticket.Value: > 0 } refused)
                return new(refused.Error == AuthoringError.NameBatchStaleDocument ? BatchReplayState.Retry : BatchReplayState.Drop,
                    "Batch rename refused: " + refused.Error + ". Refresh and inspect the document before retrying.");
            committed = true;

            var expected = before with { DocumentRevision = before.DocumentRevision + 1 };
            var settled = ReadRenameToken(session);
            var readback = document.ObserveNodes()?.ToDictionary(node => node.Node);
            var observed = document.ObserveEvents();
            if (settled != expected || ReadRenameToken(session) != expected || observed is null || readback is null ||
                !observed.Where(e => e is not Applied).SequenceEqual(writes.Select(write => new NodeNameChanged(write.Node, write.Name))) ||
                !writes.All(write => readback.TryGetValue(write.Node, out var node) && node.Name == write.Name))
            {
                if (observed is not null) Observe(observed);
                return Uncertain();
            }
            Observe(observed);
            if (!SameDocument() || !OccurrencesMatch()) return Uncertain();
            return new(BatchReplayState.Committed, intent is null
                ? forward ? "Redid batch rename." : "Undid batch rename." : $"Renamed {writes.Length} nodes.");
        }
        catch (Exception error) when (error is GameplayException or IOException)
        {
            return sent ? Uncertain() : retry with { Notice = "Rename not sent: " + error.Message };
        }
    }


    public bool CommitBatch(BatchInspectorSnapshot snapshot, CommonInspectorField field, PropertyValue value)
    {
        lock (_lock)
        {
            if (_stopping || _batchSettling || _duplicateBatchQueued || _requestedGroup is not null || _groupSettling || snapshot.Lifetime != MeshDocumentLifetime ||
                snapshot.SelectionGeneration != _requestedSelectionGeneration ||
                snapshot.Revision is null || !snapshot.Writable || !field.Field.Editable) return false;
            _batchSettling = true;
            HierarchyFilter filter = _hierarchyFilter;
            Enqueue(session =>
            {
                try
                {
                    var writes = field.Targets.Where(target => target.Value is PropertyValue before && before != value)
                        .Select(target => new PropertyWrite(target.Address, target.Value!.Value, value)).ToArray();
                    var edit = new BatchPropertyEdit(field.Field.Path, field.Targets, writes);
                    var result = SettlePropertyBatch(session, edit, true, snapshot.Lifetime, snapshot.SelectionGeneration, filter: filter);
                    string notice = result.Notice;
                    bool recorded = false;
                    if (result.State == BatchReplayState.Committed && writes.Length != 0 &&
                        snapshot.Lifetime == MeshDocumentLifetime && _history is { } history && _historyTarget is { } target)
                    {
                        var changed = field.Targets.Where(item => writes.Any(write => write.Address == item.Address)).ToArray();
                        var record = edit with { Targets = changed };
                        history.Record(new EditTransaction("Set " + field.Field.Path, writes, new EditEntry[] { record }),
                            target.Committed(Array.Empty<CommandFailure>()));
                        history.Update();
                        recorded = true;
                    }
                    PostHistory(snapshot.Lifetime);
                    if (recorded) notice = ApplyVerifiedEdit(snapshot.Lifetime, notice, publishStatus: false);
                    _post(() => { if (snapshot.Lifetime == MeshDocumentLifetime) EditNotice?.Invoke(notice); });
                    PostApplyState(snapshot.Lifetime);
                    PollDocument(session, pollApply: false, refreshInspector: false);
                    PostInspector();
                }
                finally { lock (_lock) _batchSettling = false; }
            });
            return true;
        }
    }

    private BatchReplayResult SettlePropertyBatch(RemoteSession session, BatchPropertyEdit edit, bool forward,
        long lifetime, ulong? selection = null, GroupGrab? grab = null, HierarchyFilter? filter = null,
        ulong? expectedRevision = null, Func<bool>? sendGuard = null, string? uncertaintyDetail = null, bool directEdit = false)
    {
        bool group = edit.Group is not null;
        _renderLookHistory.TryGetValue(edit, out var renderLook);
        if (_document is not RemoteAuthoringDocument document ||
            (renderLook is null && !(group ? _groupWritable : _batchWritable)))
            return new(BatchReplayState.Retry, "Guarded editing is unavailable.");
        bool IsCurrent() => !_stopping && lifetime == MeshDocumentLifetime &&
            (selection is null || selection == _requestedSelectionGeneration) &&
            (filter is null || ReferenceEquals(_hierarchyFilter, filter)) &&
            (grab is null || ReferenceEquals(grab, _requestedGroup)) && (sendGuard?.Invoke() ?? true);
        bool Current()
        {
            lock (_lock) return IsCurrent();
        }
        bool SameDocument() => lifetime == MeshDocumentLifetime;
        bool Observe()
        {
            if (document.ObserveEvents() is not { } events) return false;
            PollDocument(session, events, pollApply: false, refreshInspector: false);
            return true;
        }
        bool TargetsCurrent(bool stamps) =>
            (edit.Group?.IsCurrent(_tree, preview: grab is not null, checkStamps: stamps) ?? true) &&
            edit.Targets.All(target => target.IsCurrent(_tree, stamps));
        var addresses = edit.Targets.Select(target => target.Address).ToArray();
        var writes = edit.Writes;
        var expectedValues = edit.Targets.Select(target => target.Value);
        if (selection is null)
        {
            var valuesToCompare = writes.ToDictionary(write => write.Address, write => forward ? write.Before : write.After);
            expectedValues = edit.Targets.Select(target => valuesToCompare.TryGetValue(target.Address, out var expected)
                ? expected : target.Value);
        }
        var changed = writes.Select(write => new SetProperty(write.Address, forward ? write.After : write.Before)).ToArray();
        string subject = edit.Field + " on " + string.Join(", ", edit.Group?.Roots ?? addresses.Select(address => address.Node));
        BatchReplayResult Conflict() => new(BatchReplayState.Drop, subject + " changed elsewhere. Refresh and review the values.");
        BatchReplayResult Stale() => new(BatchReplayState.Retry,
            (selection is null ? "Document revision changed." : "Selection or document revision changed.") +
            " Refresh before retrying " + edit.Field + ".");
        bool sent = false, committed = false;
        BatchReplayResult Uncertain()
        {
            if (SameDocument())
            {
                _apply?.RequireExplicitApply("property batch could not be verified");
                if (selection is not null || directEdit) _history?.DiscardRedo();
            }
            return new(BatchReplayState.Drop, committed
                ? "Committed " + subject + ". History unavailable. Refresh, inspect and Apply explicitly."
                : "Edit outcome unknown for " + subject + "." + uncertaintyDetail + " Refresh and inspect before retrying.");
        }
        try
        {
            if (!Current() || ReadOrderRevision(document) is not ulong revision || revision == ulong.MaxValue ||
                (expectedRevision is ulong pinned && pinned != revision) || !Observe())
                return Stale();
            if (!TargetsCurrent(selection is not null || directEdit)) return Conflict();
            IReadOnlyList<PropertyValue?> prior = document.GetProperties(addresses);
            if (!Observe() || !Current()) return Stale();
            if (!TargetsCurrent(selection is not null || directEdit)) return Conflict();
            if (ReadOrderRevision(document) != revision) return Stale();
            if (!prior.SequenceEqual(expectedValues)) return Conflict();
            if (changed.Length == 0) return new(BatchReplayState.Committed, "The selected values are unchanged.");

            if (!Current()) return Stale();
            DocumentInfo? info = document.Info();
            bool supported = renderLook is not null ? info?.SupportsGuardedRenderLookTransactions == true
                : group ? info?.SupportsGuardedTransformTransactions == true : info?.SupportsGuardedPropertyTransactions == true;
            if (!supported)
                return new(BatchReplayState.Retry, "Guarded editing is unavailable.");
            if (filter?.Active == true)
            {
                if (!Observe() || ReadOrderRevision(document) != revision) return Stale();
                if (!filter.IncludesSelection(_tree, _selectedNodes, _hierarchyLightKinds))
                    return new(BatchReplayState.Retry, "Some selected nodes are hidden. Locate selection before editing.");
            }
            Command guard = group ? new RequireTransformBatchRevision(revision) : new RequireDocumentRevision(revision);
            if (renderLook is not null)
            {
                var current = ReadPersistence(session).State?.Token;
                if (current is not DocumentToken token || token.DocumentRevision != revision) return Stale();
                guard = new RequireRenderLookDocument(token, renderLook);
            }
            var commands = JsonValue.NewArray().Push(Codec.Encode(guard));
            foreach (var command in changed) commands.Push(Codec.Encode(command));
            var parameters = JsonValue.NewObject().Set("commands", commands);
            ulong request;
            // Selection changes share this lock with sending. Capability discovery and receipt waits stay outside it.
            lock (_lock)
            {
                if (!IsCurrent()) return Stale();
                sent = true;
                request = session.Send("authoring.submitTransaction", parameters);
            }
            if (Codec.DecodeTransactionTicket(session.AwaitResult(request)) is not TransactionTicket ticket)
            {
                session.Dispose();
                throw new RemoteException(RemoteError.ProtocolError, "a malformed authoring.submitTransaction result");
            }
            var failures = document.DrainFailures();
            if (ticket.First.Value == 0 || ticket.Count != (ulong)changed.Length + 1) return Uncertain();
            if (failures.FirstOrDefault(failure => ticket.Contains(failure.Ticket)) is { Ticket.Value: not 0 } refusal)
                return new(refusal.Error is AuthoringError.UnknownNode or AuthoringError.ComponentMissing
                    ? BatchReplayState.Drop : BatchReplayState.Retry, "Batch refused: " + refusal.Error);
            committed = true;
            ulong? before = ReadOrderRevision(document);
            IReadOnlyList<PropertyValue?> values = document.GetProperties(changed.Select(write => write.Address).ToArray());
            IReadOnlyList<Event>? observed = document.ObserveEvents();
            ulong? after = ReadOrderRevision(document);
            // Consume events for identity checks. The caller publishes history before any view refresh.
            if (observed is not null)
                PollDocument(session, observed, pollApply: false, allowOrderRefresh: false,
                    refreshInspector: false, refreshHierarchy: false);
            if (!SameDocument() || before != revision + 1 || after != before || observed is null ||
                !observed.OfType<PropertyChanged>().SequenceEqual(changed.Select(write => new PropertyChanged(write.Address, write.Value))) ||
                !values.SequenceEqual(changed.Select(write => (PropertyValue?)write.Value)) ||
                !TargetsCurrent(stamps: false))
                return Uncertain();
            return new(BatchReplayState.Committed, (selection is not null || directEdit ? "Set " : forward ? "Redid " : "Undid ") + subject + ".");
        }
        catch (Exception error) when (error is GameplayException or IOException)
        {
            return sent ? Uncertain() : new(BatchReplayState.Retry, "Batch refused before submission: " + error.Message);
        }
    }

    // The release: one authoring transaction from the final matrix, then an apply; a refusal reverts the preview.
}
