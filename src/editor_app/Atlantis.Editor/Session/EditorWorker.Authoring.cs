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
    public void CreateChild(EntityGuid? parent) => Edit(document =>
    {
        var (plan, node) = HierarchyCommands.CreateChild(document, _tree, parent);
        return (plan, node);
    }, protectStructure: parent is not null);

    public bool CreateSceneObject(SceneObjectPreset preset, HierarchyRow? parent, long lifetime, ulong selection,
        Action<string> report, Action<EntityGuid> select, Action finished)
    {
        lock (_lock)
        {
            if (_sceneObjectQueued || !CanSettleSceneObject(lifetime) ||
                (!SceneObjectPresets.Named(preset) && selection != _requestedSelectionGeneration)) return false;
            object? parentIdentity = null;
            if (preset == SceneObjectPreset.EmptyChild &&
                (_hierarchyFilter.Active || parent is null || !_hierarchyIncarnations.TryGetValue(parent, out parentIdentity))) return false;
            HierarchyFilter? filter = preset == SceneObjectPreset.EmptyChild ? _hierarchyFilter : null;
            _sceneObjectQueued = true;
            Enqueue(session =>
            {
                try
                {
                    var (result, life, applyRevision) = SettleSceneObject(session, preset, lifetime, replay: null, forward: true,
                        selection, parent?.Node, parentIdentity, filter);
                    bool recorded = false;
                    string notice = result.Notice;
                    if (result.State == BatchReplayState.Committed && life is not null && lifetime == MeshDocumentLifetime)
                    {
                        if (_history is { } history && _historyTarget is { } target)
                        {
                            history.Record(new EditTransaction("Create " + SceneObjectPresets.Label(preset), [], [life]),
                                target.Committed(Array.Empty<CommandFailure>()));
                            history.Update();
                            recorded = true;
                        }
                        else
                        {
                            _history?.DiscardRedo();
                            _apply?.RequireExplicitApply("creation history could not be verified");
                            notice += " Undo unavailable. Apply the current document explicitly.";
                        }
                    }
                    PostHistory(lifetime);
                    _log.Write(notice);
                    _post(() => { if (lifetime == MeshDocumentLifetime) report(notice); });
                    if (recorded && applyRevision is ulong revision)
                    {
                        string projection = ApplyVerifiedSceneObject(session, lifetime, revision, notice);
                        if (projection != notice)
                        {
                            _log.Write(projection);
                            _post(() => { if (lifetime == MeshDocumentLifetime) report(projection); });
                        }
                    }
                    PostApplyState(lifetime);
                    // History, document outcome and Apply feedback do not depend on this refresh succeeding.
                    PollDocument(session, pollApply: false, refreshInspector: false);
                    if (recorded && life is not null && lifetime == MeshDocumentLifetime &&
                        ReferenceEquals(life.CreatedIncarnation, _tree.IncarnationOf(life.State.Node)))
                    {
                        EntityGuid created = life.State.Node;
                        _post(() => { if (lifetime == MeshDocumentLifetime) select(created); });
                    }
                    PostInspector();
                }
                finally
                {
                    lock (_lock) _sceneObjectQueued = false;
                    _post(() => { if (lifetime == MeshDocumentLifetime) finished(); });
                }
            });
            return true;
        }
    }

    // Called with the intent lock immediately before sending, after worker-side observations.
    private bool CanSettleSceneObject(long lifetime) => !_stopping && lifetime == MeshDocumentLifetime &&
        _queuedGizmoBegins == 0 && !_gizmoActive && _gizmo?.Dragging != true && _requestedGroup is null && !_groupSettling &&
        !_batchSettling && !_reparentQueued && !_siblingMoveQueued && !_duplicateBatchQueued;

    private (BatchReplayResult Result, NodeLife? Life, ulong? ApplyRevision) SettleSceneObject(RemoteSession session,
        SceneObjectPreset preset, long lifetime, NodeLife? replay, bool forward, ulong selection = 0,
        EntityGuid? parent = null, object? parentIdentity = null, HierarchyFilter? filter = null)
    {
        bool initial = replay is null;
        string operation = (initial ? "Create " : forward ? "Redo creation of " : "Undo creation of ") + SceneObjectPresets.Label(preset);
        (BatchReplayResult, NodeLife?, ulong?) Refuse(string reason, bool drop = false) =>
            (new(drop ? BatchReplayState.Drop : BatchReplayState.Retry, $"{operation} refused: {reason}"), null, null);
        if (_document is not RemoteAuthoringDocument document || _apply is not { } apply)
            return Refuse("open an authoring document");

        bool SameDocument() => lifetime == MeshDocumentLifetime;
        bool ContextCurrent() => CanSettleSceneObject(lifetime) && StructureAllowed(filter) &&
            (!initial || SceneObjectPresets.Named(preset) ||
                (selection == _requestedSelectionGeneration &&
                    (preset == SceneObjectPreset.EmptyChild ? _selected == parent : _selectedNodes.Count == 0)));
        bool ParentCurrent() => !initial || parent is not EntityGuid childOf ||
            ReferenceEquals(parentIdentity, _tree.IncarnationOf(childOf));
        IReadOnlyList<Event>? Observe()
        {
            if (document.ObserveEvents() is not { } events) return null;
            PollDocument(session, events, pollApply: false, allowOrderRefresh: false,
                refreshInspector: false, refreshOverlay: false, refreshHierarchy: false);
            return SameDocument() ? events : null;
        }

        EntityGuid node = replay?.State.Node ?? new EntityGuid(Guid.NewGuid());
        bool sent = false, committed = false;
        (BatchReplayResult, NodeLife?, ulong?) Unverified()
        {
            if (SameDocument())
            {
                apply.RequireExplicitApply("creation transaction or replay could not be verified");
                if (committed && initial) _history?.DiscardRedo();
            }
            return (new(BatchReplayState.Drop, committed
                ? $"{operation} committed for {node}. History unavailable. Inspect and Apply the current document explicitly."
                : $"{operation} outcome unknown for {node}. Reconnect if needed, confirm the prior request ended, and inspect the document before retrying."), null, null);
        }

        try
        {
            if (!SameDocument() || Observe() is null) return Refuse("the document changed or could not be observed");
            if (document.Info() is not { } info || (SceneObjectPresets.Named(preset) && info.Provenance != Provenance.HandAuthored))
                return Refuse("open a hand-authored scene for named presets");
            if (forward && SceneObjectPresets.Mesh(preset) is AssetGuid mesh)
            {
                var detail = session.Assets.GetAsset(mesh);
                if (!detail.IsOk || !SceneObjectPresets.MatchesMesh(mesh, detail.Value))
                    return Refuse($"mesh {mesh} is unavailable in this Runtime catalog. Check the build and restart Runtime as needed");
            }
            if (ReadOrderRevision(document) is not ulong before || before == ulong.MaxValue || Observe() is null || !_tree.OrderSynchronized)
                return Refuse("the current document revision or order could not be verified");
            if (!ParentCurrent()) return Refuse("the selected Hierarchy row was replaced");

            var schema = document.Schema;
            NodeLife life;
            IReadOnlyList<Command> commands;
            if (initial)
            {
                if (SceneObjectPresets.Build(schema, preset, node, (ulong)_tree.Count, parent) is not { } plan)
                    return Refuse("the authoring schema cannot represent this preset");
                life = new NodeLife(plan.Expected, true) { Preset = preset };
                commands = plan.Edit.Commands;
            }
            else
            {
                life = replay!;
                var step = new EditTransaction(operation, [], [life]);
                var view = new DocumentView(document, _tree);
                if (forward && StructuralSteps.Check(step, forward, view) is not null)
                    return Refuse("the node, position or parent changed elsewhere", drop: true);
                if (!forward)
                {
                    if (!view.Exists(node)) return Refuse("the node no longer exists", drop: true);
                    if (view.ReadCompleteNodes([node]) is not [NodeState undoState])
                        return Refuse("the Undo target could not be read. Refresh before retrying");
                    if (!life.State.SameAs(undoState)) return Refuse("the node or its children changed elsewhere", drop: true);
                }
                if (!forward && preset == SceneObjectPreset.Camera)
                {
                    if (!document.ObserveActiveCamera(out EntityGuid? active)) return Refuse("the active camera could not be verified");
                    if (active == node) return Refuse("the created camera is now active", drop: true);
                }
                commands = StructuralSteps.Commands(step, forward, schema);
            }

            if (Observe() is null || ReadOrderRevision(document) != before)
                return Refuse("the document changed during preflight. Refresh before retrying");
            var encoded = JsonValue.NewArray();
            foreach (Command command in commands) encoded.Push(Codec.Encode(command));
            var parameters = JsonValue.NewObject().Set("commands", encoded);
            ulong request;
            lock (_lock)
            {
                if (!ContextCurrent() || !ParentCurrent()) return Refuse("the displayed edit context changed");
                sent = true;
                request = session.Send("authoring.submitTransaction", parameters);
            }

            if (Codec.DecodeTransactionTicket(session.AwaitResult(request)) is not TransactionTicket ticket ||
                ticket.First.Value == 0 || ticket.Count != (ulong)commands.Count ||
                ticket.First.Value > ulong.MaxValue - (ticket.Count - 1)) return Unverified();
            var failures = document.DrainFailures();
            if (failures.FirstOrDefault(failure => ticket.Contains(failure.Ticket)) is { Ticket.Value: not 0 } refused)
                return Refuse(refused.Error.ToString(), drop: !initial);
            committed = true;

            if (ReadOrderRevision(document) is not ulong observing || observing <= before || Observe() is not { } authored ||
                !_tree.OrderSynchronized) return Unverified();
            object? incarnation = _tree.IncarnationOf(node);
            bool verified = forward
                ? incarnation is not null && authored.Count(e => e is NodeCreated c && c.Node == node) == 1 &&
                    authored.Any(e => e is NodeCreated c && c.Node == node && c.Position == life.State.Position) &&
                    !authored.Any(e => e is NodeDestroyed d && d.Node == node) &&
                    new DocumentView(document, _tree).ReadCompleteNodes([node]) is [var actual] &&
                    actual.Position == life.State.Position && life.State.SameAs(actual)
                : incarnation is null && authored.Count(e => e is NodeDestroyed d && d.Node == node) == 1;
            if (Observe() is not { } closing || !verified || !_tree.OrderSynchronized ||
                closing.Any(e => (e is NodeCreated c && c.Node == node) || (e is NodeDestroyed d && d.Node == node)) ||
                !ReferenceEquals(incarnation, _tree.IncarnationOf(node)) || ReadOrderRevision(document) != observing)
                return Unverified();

            if (observing != before + 1)
                apply.RequireExplicitApply("document advanced during creation or replay");
            return (new(BatchReplayState.Committed, $"{operation} committed for {node}." +
                (observing == before + 1 ? "" : " Document advanced. Apply the current document explicitly.")),
                life with { CreatedIncarnation = incarnation }, observing == before + 1 ? observing : null);
        }
        catch (Exception error) when (error is GameplayException or IOException)
        {
            return sent ? Unverified() : Refuse(error.Message);
        }
    }

    /// <summary>Plan 0068 M4 (Spec 0068 R5): the Gizmo's mode, space and snapping (Ctrl held while dragging in E1).</summary>
    public void AddMesh(AssetGuid mesh, long lifetime, Action<EntityGuid?, string> settled) => Enqueue(session =>
    {
        void Report(EntityGuid? created, string notice) => _post(() => settled(created, notice));
        bool IsCurrent()
        {
            lock (_lock) return !_stopping && MeshDocumentLifetime == lifetime;
        }
        bool Observe(RemoteAuthoringDocument document)
        {
            if (!IsCurrent() || document.ObserveEvents() is not { } events || !IsCurrent()) return false;
            // Observe reopens now, but account for a settled local edit before polling recovery.
            PollDocument(session, events, pollApply: false);
            return IsCurrent();
        }

        EntityGuid? attempted = null;
        bool committed = false, recorded = false, applying = false;
        try
        {
            if (_document is not RemoteAuthoringDocument document || _apply is not { } apply ||
                document.Info()?.Provenance != Provenance.HandAuthored)
            {
                Report(null, "Add refused: open a hand-authored scene.");
                return;
            }
            var asset = session.Assets.GetAsset(mesh);
            if (!asset.IsOk || asset.Value is not { Type: AssetType.Mesh } details || details.Guid != mesh)
            {
                Report(null, "Add refused: the selected mesh is unavailable in this catalog.");
                return;
            }
            var schema = document.Schema;
            if (!Observe(document) || _gizmo?.Dragging == true)
            {
                Report(null, "Add refused: the document changed, could not be observed, or a gesture is active.");
                return;
            }
            var node = new EntityGuid(Guid.NewGuid());
            var plan = HierarchyCommands.AddMesh(schema, (ulong)_tree.Count, node, mesh);
            if (plan.Refusal is { } refusal) { Report(null, "Add refused: " + refusal); return; }
            if (!IsCurrent()) { Report(null, "Add refused: the session or document changed."); return; }

            attempted = node;
            var ticket = document.SubmitTransaction(plan.Commands);
            var failures = document.DrainFailures().Where(failure => ticket.Contains(failure.Ticket)).ToList();
            if (ticket.Count != (ulong)plan.Commands.Count)
            {
                Report(null, $"Add outcome unknown for {node}. Inspect the document before retrying.");
                return;
            }
            if (failures.Count != 0) { Report(null, "Add refused: " + failures[0].Error); return; }
            committed = true;
            if (!Observe(document)) { Report(null, $"Added {node}. Current document or history unavailable."); return; }
            var state = new DocumentView(document, _tree).ReadNode(node);
            var edit = HierarchyCommands.AddedMeshHistory(schema, state, mesh);
            if (!Observe(document)) { Report(null, $"Added {node}. Current document or history unavailable."); return; }
            if (edit is not null && _history is not null && _historyTarget is not null)
            {
                _history.Record(edit, _historyTarget.Committed(failures));
                _history.Update();
                PostHistory(lifetime);
                recorded = true;
            }
            var selected = _tree.Contains(node) ? node : (EntityGuid?)null;
            if (!IsCurrent()) { Report(null, $"Added {node}. Session or document changed before apply."); return; }
            applying = true;
            apply.AfterLocalEdit(true);
            Report(selected, recorded ? $"Added {node}." : $"Added {node}. Undo history unavailable.");
        }
        catch (Exception e) when (e is GameplayException or IOException)
        {
            if (applying)
            {
                _apply?.LostApplyAcceptance();
                string? applyText = _apply?.Text;
                if (applyText is not null && _apply?.Status is ApplyStatus status)
                    _post(() => { if (MeshDocumentLifetime == lifetime) ApplyStateChanged?.Invoke(status, applyText); });
            }
            Report(null, committed
                ? $"Added {attempted}. {(applying ? "Apply outcome unknown." : "History unavailable.")}"
                : attempted is not null ? $"Add outcome unknown for {attempted}. Inspect the document on reconnect before retrying."
                : "Add refused: " + e.Message);
            throw;
        }
        PostApplyState(lifetime);
    });

    public void RemoveComponent(TypeId component, HierarchyRow? row = null) =>
        Edit(document => (_inspector!.RemoveComponent(component), null), protectStructure: true, row: row);

    public void DuplicateSubtree(EntityGuid source, long lifetime, Action<EntityGuid?, string> settled, HierarchyRow? row = null)
    {
        lock (_lock)
        {
            HierarchyFilter filter = _hierarchyFilter;
            ulong selection = _requestedSelectionGeneration;
            Enqueue(session => DuplicateSubtree(session, source, lifetime, settled, filter, selection, row));
        }
    }

    private void DuplicateSubtree(RemoteSession session, EntityGuid source, long lifetime,
        Action<EntityGuid?, string> settled, HierarchyFilter filter, ulong selection, HierarchyRow? row)
    {
        void Report(EntityGuid? node, string notice)
        {
            _log.Write(notice);
            _post(() => settled(node, notice));
        }
        bool IsCurrent()
        {
            lock (_lock) return !_stopping && MeshDocumentLifetime == lifetime;
        }
        bool CanSubmit()
        {
            lock (_lock)
                return !_stopping && MeshDocumentLifetime == lifetime && !_gizmoActive && _gizmo?.Dragging != true &&
                    StructureAllowed(filter) && (row is null || RowCurrent(row, selection));
        }
        if (_document is not RemoteAuthoringDocument document || _apply is not { } apply)
        {
            Report(null, "Duplicate refused: the authoring document is unavailable.");
            return;
        }
        bool Observe()
        {
            if (!IsCurrent() || document.ObserveEvents() is not { } events) return false;
            PollDocument(session, events, pollApply: false);
            return IsCurrent();
        }
        ulong? Revision()
        {
            var status = document.ApplyStatus();
            return status.IsOk ? status.Value!.CurrentDocumentRevision : null;
        }

        EntityGuid? attempted = null;
        EntityGuid? verified = null;
        bool committed = false;
        bool applying = false;
        string Unknown() => $"Duplicate outcome unknown for {attempted}. Inspect the document before explicitly retrying.";
        try
        {
            if (!CanSubmit() || Revision() is not ulong before || !Observe() ||
                document.Info()?.Provenance != Provenance.HandAuthored)
            {
                Report(null, "Duplicate refused: open an accessible hand-authored scene and finish any active gesture.");
                return;
            }
            var (copy, refusal) = HierarchyCommands.DuplicateSubtree(document, _tree, source);
            if (copy is null)
            {
                Report(null, "Duplicate refused: " + refusal);
                return;
            }
            var commands = StructuralSteps.Commands(copy.Edit, forward: true, document.Schema);
            if (!Observe() || Revision() != before || !CanSubmit())
            {
                Report(null, "Duplicate refused: the document or gesture changed. Retry explicitly.");
                return;
            }

            ulong? request = SendGuardedEdit(session, RemoteAuthoringDocument.EncodeTransaction(commands), () =>
            {
                if (!CanSubmit()) return false;
                attempted = copy.Root;
                return true;
            });
            if (request is null)
            {
                Report(null, "Duplicate refused: the displayed edit context changed.");
                return;
            }
            TransactionTicket ticket = RemoteAuthoringDocument.ReadSentTransaction(session, request.Value);
            var drained = document.DrainFailures();
            if (ticket.First.Value == 0 || ticket.Count != (ulong)commands.Count ||
                ticket.First.Value > ulong.MaxValue - (ticket.Count - 1))
            {
                Report(null, Unknown());
                return;
            }
            var failures = drained.Where(failure => ticket.Contains(failure.Ticket)).ToList();
            if (failures.Count != 0)
            {
                Report(null, "Duplicate refused: " + failures[0].Error);
                return;
            }
            committed = true;
            if (IsCurrent())
            {
                _history?.DiscardRedo();
                PostHistory(lifetime);
            }

            if (Revision() is not ulong observing || !Observe())
            {
                Report(null, $"Duplicated {attempted}. Undo unavailable. Apply the current document explicitly.");
                return;
            }
            var copies = copy.Edit.Structure.OfType<NodeLife>().Select(entry => entry.State.Node).ToList();
            var observed = new DocumentView(document, _tree).ReadCompleteNodes(copies);
            if (!Observe() || Revision() != observing || !IsCurrent() || observed is null || !copy.Matches(observed) ||
                _history is not { } history || _historyTarget is not { } target)
            {
                Report(null, $"Duplicated {attempted}. Undo unavailable. Apply the current document explicitly.");
                return;
            }

            history.Record(copy.Edit, target.Committed(failures));
            history.Update();
            PostHistory(lifetime);
            verified = copy.Root;
            if (!IsCurrent())
            {
                Report(null, $"Duplicated {attempted}. Session or document changed before apply.");
                return;
            }
            if (observing <= before || observing - before != 1)
            {
                Report(verified, $"Duplicated {attempted}. Document advanced. Apply the current document explicitly.");
                return;
            }
            applying = true;
            apply.AfterLocalEdit(true);
            Report(verified, $"Duplicated {attempted}.");
        }
        catch (Exception e) when (e is GameplayException or IOException)
        {
            if (applying)
            {
                apply.LostApplyAcceptance();
                string text = apply.Text;
                _post(() => { if (MeshDocumentLifetime == lifetime) ApplyStateChanged?.Invoke(ApplyStatus.Unknown, text); });
            }
            Report(verified, committed
                ? $"Duplicated {attempted}. {(applying ? "Apply outcome unknown." : "Undo unavailable.")}"
                : attempted.HasValue ? Unknown() : "Duplicate refused: " + e.Message);
            throw;
        }
        PostApplyState(lifetime);
    }

    public bool DuplicateSubtrees(IReadOnlyList<HierarchyRow> rows, long lifetime, ulong selection,
        Action<IReadOnlyList<EntityGuid>?, string> settled)
    {
        lock (_lock)
        {
            if (_stopping || _hierarchyFilter.Active || !_duplicateBatchWritable || lifetime != MeshDocumentLifetime ||
                selection != _requestedSelectionGeneration || _duplicateBatchQueued || _batchSettling ||
                _groupSettling || _requestedGroup is not null || _gizmoActive || _reparentQueued || _siblingMoveQueued ||
                rows.Count < 2 || rows.Count > RequireDuplicateBatchRevision.MaxNodes) return false;
            var targets = new Dictionary<EntityGuid, object>(rows.Count);
            foreach (HierarchyRow row in rows)
            {
                if (!_hierarchyIncarnations.TryGetValue(row, out object? identity) || !targets.TryAdd(row.Node, identity))
                    return false;
            }
            _duplicateBatchQueued = true;
            HierarchyFilter filter = _hierarchyFilter;
            Enqueue(session =>
            {
                try
                {
                    var (result, edit) = SettleDuplicateBatch(session, null, forward: true, lifetime, targets, selection, filter);
                    IReadOnlyList<EntityGuid>? copiedRoots = null;
                    if (result.State == BatchReplayState.Committed && edit is not null && lifetime == MeshDocumentLifetime &&
                        _history is { } history && _historyTarget is { } target)
                    {
                        history.Record(new EditTransaction("duplicate subtrees", Array.Empty<PropertyWrite>(), new EditEntry[] { edit }),
                            target.Committed(Array.Empty<CommandFailure>()));
                        history.Update();
                        copiedRoots = edit.Roots;
                    }
                    PostHistory(lifetime);
                    string notice = copiedRoots is not null
                        ? ApplyVerifiedEdit(lifetime, result.Notice, publishStatus: false) : result.Notice;
                    _post(() => { if (lifetime == MeshDocumentLifetime) settled(copiedRoots, notice); });
                    PostApplyState(lifetime);
                    PollDocument(session, pollApply: false);
                    PostInspector();
                }
                finally { lock (_lock) _duplicateBatchQueued = false; }
            });
            return true;
        }
    }

    public void ReadStaticGroup(StaticGroupIntent intent,
        Action<Outcome<Atlantis.Gameplay.Assets.StaticGroup, Atlantis.Gameplay.Assets.StaticGroupError>> read) =>
        Enqueue(session =>
        {
            if (!intent.Current || intent.Lifetime != MeshDocumentLifetime) return;
            var group = intent.IsPrefab ? session.Assets.Prefab(intent.Scene) : session.Assets.StaticGroup(intent.Scene);
            _post(() => { if (intent.Current && intent.Lifetime == MeshDocumentLifetime) read(group); });
        });

    public bool AddStaticGroup(StaticGroupIntent intent, ulong selection, Action<EntityGuid?, string> settled)
    {
        lock (_lock)
        {
            if (_stopping || !_duplicateBatchWritable || !intent.Current || intent.Lifetime != MeshDocumentLifetime ||
                selection != _requestedSelectionGeneration || _duplicateBatchQueued || _batchSettling ||
                _groupSettling || _requestedGroup is not null || _gizmoActive || _reparentQueued || _siblingMoveQueued)
                return false;
            _duplicateBatchQueued = true;
            Enqueue(session =>
            {
                try
                {
                    long lifetime = intent.Lifetime;
                    void Report(EntityGuid? root, string message) =>
                        _post(() => { if (lifetime == MeshDocumentLifetime) settled(root, message); });
                    if (!intent.Current || lifetime != MeshDocumentLifetime)
                    {
                        Report(null, "Add refused: the selected asset or open scene changed.");
                        return;
                    }
                    if (intent.IsPrefab && session.Authoring.Document()?.SupportsPrefabSync == true)
                    {
                        var root = EntityGuid.Parse(Guid.NewGuid().ToString());
                        SettlePrefabAction(session, root, intent.Scene, lifetime, selection,
                            () => intent.Current, instantiate: true, Report);
                        return;
                    }
                    var group = intent.IsPrefab ? session.Assets.Prefab(intent.Scene) : session.Assets.StaticGroup(intent.Scene);
                    if (group.IsOk == false)
                    {
                        Report(null, "Add refused: " + group.Error + ".");
                        return;
                    }
                    var (result, edit) = SettleDuplicateBatch(session, null, forward: true, lifetime,
                        selection: selection, group: group.Value, assetIntent: intent);
                    EntityGuid? created = null;
                    if (result.State == BatchReplayState.Committed && edit is not null && lifetime == MeshDocumentLifetime &&
                        _history is { } history && _historyTarget is { } target)
                    {
                        history.Record(new EditTransaction(intent.IsPrefab ? HierarchyCommands.InstantiatePrefabLabel :
                            HierarchyCommands.AddGroupLabel, [], [edit]),
                            target.Committed(Array.Empty<CommandFailure>()));
                        history.Update();
                        created = edit.Roots[0];
                    }
                    PostHistory(lifetime);
                    string notice = created is not null
                        ? ApplyVerifiedEdit(lifetime, result.Notice, publishStatus: false) : result.Notice;
                    try
                    {
                        PostApplyState(lifetime, refreshOverlay: session.Failure is null);
                        PollDocument(session, pollApply: false);
                        PostInspector();
                    }
                    finally { Report(created, notice); }
                }
                finally { lock (_lock) _duplicateBatchQueued = false; }
            });
            return true;
        }
    }

    private (BatchReplayResult Result, GuardedDuplicateEdit? Edit) SettleDuplicateBatch(RemoteSession session,
        GuardedDuplicateEdit? edit, bool forward, long lifetime, IReadOnlyDictionary<EntityGuid, object>? targets = null,
        ulong? selection = null, HierarchyFilter? filter = null,
        Atlantis.Gameplay.Assets.StaticGroup? group = null, StaticGroupIntent? assetIntent = null)
    {
        bool initial = edit is null;
        if (_document is not RemoteAuthoringDocument document || !_duplicateBatchWritable)
            return (new(BatchReplayState.Retry, "Guarded duplicate is unavailable."), edit);
        bool IsCurrent() => !_stopping && lifetime == MeshDocumentLifetime && !_gizmoActive &&
            _gizmo?.Dragging != true && _requestedGroup is null &&
            (assetIntent is null ? StructureAllowed(filter) : assetIntent.Current) &&
            (selection is null || selection == _requestedSelectionGeneration);
        bool TargetsMatch() => targets is null || targets.All(target =>
            ReferenceEquals(target.Value, _tree.IncarnationOf(target.Key)));
        IReadOnlyList<Event>? Observe()
        {
            if (document.ObserveEvents() is not { } events) return null;
            PollDocument(session, events, pollApply: false, allowOrderRefresh: false,
                refreshInspector: false, refreshOverlay: false, refreshHierarchy: false);
            return lifetime == MeshDocumentLifetime ? events : null;
        }
        bool ObserveOrder(out IReadOnlyList<Event>? events)
        {
            var nodes = document.ObserveNodes();
            events = Observe();
            if (nodes is null || events is null) return false;
            return _tree.OrderSynchronized && nodes.Select(node => node with { PrefabBaseline = null }).SequenceEqual(_tree.Order.Select(node =>
                new NodeSummary(node, _tree.ParentOf(node), _tree.NameOf(node), _tree.PrefabOriginOf(node)))) ||
                _tree.ReconcileOrder(nodes);
        }

        bool isGroup = group is not null || edit?.IsStaticGroup == true;
        string operation = isGroup ? initial ? "Add group" : forward ? "Redo add group" : "Undo add group"
            : initial ? "Duplicate" : forward ? "Redo duplicate" : "Undo duplicate";
        (BatchReplayResult, GuardedDuplicateEdit?) Retry(string reason) =>
            (new(BatchReplayState.Retry, $"{operation} refused: {reason}"), edit);
        (BatchReplayResult, GuardedDuplicateEdit?) Conflict(string reason) =>
            (new(BatchReplayState.Drop, $"{operation} refused: {reason}"), edit);
        bool sent = false, committed = false;
        (BatchReplayResult, GuardedDuplicateEdit?) Uncertain()
        {
            if (lifetime == MeshDocumentLifetime)
            {
                _apply?.RequireExplicitApply(isGroup ? "group transaction could not be verified"
                    : "duplicate transaction could not be verified");
                if (initial) _history?.DiscardRedo();
            }
            string subject = string.Join(", ", edit!.Roots);
            string notice = committed
                ? $"{operation} committed for {subject}. History unavailable. Inspect and Apply the current document explicitly."
                : $"{operation} outcome unknown for {subject}. Inspect the document and confirm the prior request ended before retrying.";
            return (new(BatchReplayState.Drop, notice), edit);
        }

        try
        {
            if (!IsCurrent() || ReadOrderRevision(document) is not ulong revision || revision == ulong.MaxValue ||
                !ObserveOrder(out _)) return Retry("the document or edit context is unavailable");
            if (!TargetsMatch()) return Conflict("a selected Hierarchy row was replaced");
            if (initial)
            {
                var planned = group is not null ? HierarchyCommands.AddStaticGroup(document.Schema, _tree, group, assetIntent?.IsPrefab == true)
                    : HierarchyCommands.DuplicateSubtrees(document, _tree, targets!.Keys.ToArray());
                edit = planned.Edit;
                if (edit is null) return Retry(planned.Refusal ?? "the subtree snapshot is incomplete");
            }
            bool? matches = initial ? true : edit!.Matches(_tree, document, present: !forward, checkIncarnations: !forward);
            EntityGuid? camera = null;
            if (!forward && !document.ObserveActiveCamera(out camera)) return Retry("the active camera could not be verified");
            if (Observe() is null || ReadOrderRevision(document) != revision || !IsCurrent())
                return Retry("the document or edit context changed. Refresh before retrying");
            if (!TargetsMatch()) return Conflict("a selected Hierarchy row was replaced");
            if (matches is null) return Retry("the full copy state could not be verified");
            if (matches == false || (camera is EntityGuid active && edit!.CopyIdentities.ContainsKey(active)))
                return Conflict("the copy, its parent, the active camera or the recorded append boundary changed");

            if (document.Info() is not { Provenance: Provenance.HandAuthored, SupportsGuardedDuplicateTransactions: true } info ||
                edit!.IsPrefab && !info.SupportsPrefabOrigin)
                return Retry("the open document does not support guarded structural transactions");
            if (forward && edit!.IsPrefab && !initial &&
                edit.Copies.Any(copy => copy.State.PrefabOrigin is AssetGuid origin && !session.Assets.Prefab(origin).IsOk))
                return Retry("the source Prefab is unavailable in this Runtime");
            var commands = edit!.Commands(forward, revision, document.Schema);
            var encoded = JsonValue.NewArray();
            foreach (Command command in commands) encoded.Push(Codec.Encode(command));
            var parameters = JsonValue.NewObject().Set("commands", encoded);
            ulong? request;
            lock (_lock)
            {
                if (!IsCurrent() || !TargetsMatch()) return Retry("the displayed edit context changed");
                ulong Send()
                {
                    sent = true;
                    return session.Send("authoring.submitTransaction", parameters);
                }
                request = assetIntent is null ? Send() : assetIntent.Send(Send);
            }
            if (request is null) return Retry("the selected asset changed before sending");

            if (Codec.DecodeTransactionTicket(session.AwaitResult(request.Value)) is not TransactionTicket ticket ||
                ticket.First.Value == 0 || ticket.Count != (ulong)commands.Count ||
                ticket.First.Value > ulong.MaxValue - (ticket.Count - 1))
                return Uncertain();
            var failures = document.DrainFailures();
            if (failures.FirstOrDefault(failure => ticket.Contains(failure.Ticket)) is { Ticket.Value: not 0 } refusal)
                return initial || refusal.Error == AuthoringError.DuplicateBatchStaleRevision
                    ? Retry(refusal.Error.ToString()) : Conflict(refusal.Error.ToString());
            committed = true;
            if (ReadOrderRevision(document) != revision + 1 || !ObserveOrder(out var authored))
                return Uncertain();
            bool verified = edit.Matches(_tree, document, present: forward, checkIncarnations: false) == true;
            var closingEvents = Observe();
            if (!verified || closingEvents is null || ReadOrderRevision(document) != revision + 1 ||
                !authored!.Concat(closingEvents).Where(e => e is not Applied)
                    .SequenceEqual(GuardedDuplicateEdit.ExpectedEvents(commands)))
                return Uncertain();
            if (forward) edit.CaptureCopyIdentities(_tree);
            string notice = initial ? isGroup ? edit.IsPrefab ? $"Instantiated Prefab with {edit.Copies.Count} nodes." : $"Added group with {edit.Copies.Count} nodes."
                : $"Duplicated {edit.Copies.Count} nodes." : $"{operation}: {edit.Copies.Count} nodes.";
            return (new(BatchReplayState.Committed, notice), edit);
        }
        catch (Exception error) when (error is GameplayException or IOException)
        {
            return sent ? Uncertain() : Retry(error.Message);
        }
    }

    /// <summary>Plan 0068 M2: the node and its whole subtree, one transaction.</summary>
    public void DestroySubtree(EntityGuid node, HierarchyRow? row = null) =>
        Edit(document => (HierarchyCommands.DestroySubtree(document, _tree, node), null), protectStructure: true, row: row);

    /// <summary>Spec 0187 R3: one or more selected subtrees in a single transaction, one Undo/Redo step.</summary>
    public void DestroySubtrees(IReadOnlyList<HierarchyRow> rows)
    {
        var snapshot = rows.ToArray();
        if (snapshot.Length == 0) return;
        EntityGuid[] ids = snapshot.Select(r => r.Node).ToArray();
        Edit(document => (HierarchyCommands.DestroySubtrees(document, _tree, ids), null),
            protectStructure: true, rows: snapshot);
    }

    public ReparentSource? CaptureReparent(HierarchyRow row, long lifetime)
    {
        lock (_lock)
        {
            if (_stopping || _hierarchyFilter.Active || lifetime != MeshDocumentLifetime || _gizmoActive || _reparentQueued || _siblingMoveQueued ||
                !_hierarchyIncarnations.TryGetValue(row, out object? incarnation)) return null;
            _reparentSource = new ReparentSource(row, incarnation, lifetime, _hierarchyFilter);
            return _reparentSource;
        }
    }

    public bool MoveSibling(HierarchyRow row, HierarchyRow sibling, SiblingDirection direction,
        long lifetime, Action<string> settled)
    {
        lock (_lock)
        {
            if (_stopping || _hierarchyFilter.Active || lifetime != MeshDocumentLifetime || !_siblingOrderAvailable || _gizmoActive ||
                _reparentSource is not null || _siblingMoveQueued || row.Parent != sibling.Parent ||
                !_hierarchyIncarnations.TryGetValue(row, out object? nodeIdentity) ||
                !_hierarchyIncarnations.TryGetValue(sibling, out object? siblingIdentity)) return false;
            var order = new SiblingOrderEntry(row.Node, sibling.Node, row.Parent, nodeIdentity, siblingIdentity, direction);
            QueueSiblingOrder(order, lifetime, settled, _hierarchyFilter);
            return true;
        }
    }

    public bool SameHierarchyIncarnation(HierarchyRow first, HierarchyRow second) =>
        first.Node == second.Node && _hierarchyIncarnations.TryGetValue(first, out object? identity) &&
        _hierarchyIncarnations.TryGetValue(second, out object? other) && ReferenceEquals(identity, other);

    public bool MoveSiblingRelative(ReparentSource source, HierarchyRow anchor, IReadOnlyList<HierarchyRow> interval,
        SiblingPlacement placement, Action<string> settled)
    {
        lock (_lock)
        {
            if (_stopping || !StructureAllowed(source.Filter) || source.Lifetime != MeshDocumentLifetime || !_siblingMoveSupported || !_siblingOrderAvailable ||
                _gizmoActive || _reparentQueued || _siblingMoveQueued || !ReferenceEquals(source, _reparentSource))
                return false;
            var displayed = new List<(EntityGuid Node, object Identity)>(interval.Count);
            foreach (HierarchyRow row in interval)
            {
                if (row.Parent != source.Parent || !_hierarchyIncarnations.TryGetValue(row, out object? identity) ||
                    (row.Node == source.Node && !ReferenceEquals(identity, source.Incarnation))) return false;
                displayed.Add((row.Node, identity));
            }
            if (SiblingMoveEntry.Capture(source.Node, anchor.Node, source.Parent, placement, displayed) is not { } order)
                return false;
            _reparentSource = null;
            QueueSiblingOrder(order, source.Lifetime, settled, source.Filter);
            return true;
        }
    }

    private void QueueSiblingOrder(SiblingEditEntry order, long lifetime, Action<string> settled, HierarchyFilter filter)
    {
        _siblingMoveQueued = true;
        Enqueue(session =>
        {
            string notice;
            try
            {
                var result = SettleSiblingOrder(session, order, forward: true, lifetime, filter);
                notice = result.Notice;
                if (result.Verified && _history is { } history && _historyTarget is { } target)
                {
                    var edit = new EditTransaction("Move sibling", Array.Empty<PropertyWrite>(), new EditEntry[] { order });
                    history.Record(edit, target.Committed(Array.Empty<CommandFailure>()));
                    history.Update();
                    notice = ApplyVerifiedEdit(lifetime, notice);
                }
                PostHistory(lifetime);
            }
            finally
            {
                lock (_lock) _siblingMoveQueued = false;
            }
            _log.Write(notice);
            _post(() => settled(notice));
        });
    }

    private (bool Verified, string Notice) SettleSiblingOrder(RemoteSession session, SiblingEditEntry order,
        bool forward, long lifetime, HierarchyFilter? filter = null)
    {
        bool relative = order is SiblingMoveEntry;
        if (_document is not RemoteAuthoringDocument document || !(relative ? document.SupportsSiblingMove : document.SupportsSiblingOrder))
            return (false, "Sibling order is unavailable for this connection.");
        bool Current()
        {
            lock (_lock) return !_stopping && lifetime == MeshDocumentLifetime;
        }
        (Command Command, Event Delta)? Plan(ulong revision)
        {
            lock (_lock)
                return Current() && !_gizmoActive && _gizmo?.Dragging != true && !_reparentQueued && _tree.OrderSynchronized
                    ? order.Plan(_tree, forward, revision) : null;
        }
        bool Observe()
        {
            if (document.ObserveEvents() is not { } events) return false;
            PollDocument(session, events, pollApply: false);
            return Current();
        }
        bool sent = false, committed = false;
        string operation = relative ? "Sibling move" : "Sibling swap";
        string pair = $"{order.Node} and {order.Anchor}";
        string unknown = $"{operation} outcome unknown for {pair}. Refresh and inspect before retrying.";
        string unverified = $"{operation} committed for {pair}. Undo is unavailable for this edit. Inspect and Apply explicitly.";
        string stale = $"{operation} refused: the document, rows or sibling order changed. Refresh before retrying.";
        try
        {
            if (!Current() || ReadOrderRevision(document) is not ulong expected || expected == ulong.MaxValue ||
                !Observe() || Plan(expected) is null || document.Info()?.Provenance != Provenance.HandAuthored ||
                !Observe() || ReadOrderRevision(document) != expected || Plan(expected) is not { } planned)
                return (false, stale);

            var delta = planned.Delta;
            if (planned.Command is MoveSiblingRelative move) pair = $"{move.Node} and {move.Anchor}";
            unknown = $"{operation} outcome unknown for {pair}. Refresh and inspect before retrying.";
            unverified = $"{operation} committed for {pair}. Undo is unavailable for this edit. Inspect and Apply explicitly.";
            var parameters = RemoteAuthoringDocument.EncodeTransaction(new[] { planned.Command });
            ulong? request = SendGuardedEdit(session, parameters, () =>
            {
                if (!StructureAllowed(filter) || Plan(expected) is null) return false;
                sent = true;
                return true;
            });
            if (request is null) return (false, stale);
            var ticket = RemoteAuthoringDocument.ReadSentTransaction(session, request.Value);
            var failures = document.DrainFailures();
            if (ticket.First.Value == 0 || ticket.Count != 1)
            {
                _apply?.RequireExplicitApplyAfterUnverifiedSwap();
                _history?.InvalidatePositional();
                Observe();
                return (false, unknown);
            }
            if (failures.FirstOrDefault(f => f.Ticket == ticket.First) is { Ticket.Value: not 0 } failure)
            {
                return (false, $"{operation} refused: {failure.Error}.");
            }
            committed = true;
            // Read after draining so a newer edit/reopen racing with observation cannot certify this commit.
            var observed = document.ObserveEvents();
            bool verified = observed is not null && observed.Where(IsSiblingOrderEvent).SequenceEqual(new[] { delta }) &&
                !observed.Any(e => e is DocumentReopened) && ReadOrderRevision(document) == expected + 1 &&
                Current() && Plan(expected)?.Delta == delta;
            if (observed is not null) PollDocument(session, observed, pollApply: false, localOrder: verified ? delta : null);
            if (!verified || !Current() || !_tree.OrderSynchronized ||
                !order.Verified(_tree, forward, delta))
            {
                if (Current())
                {
                    _apply?.RequireExplicitApplyAfterUnverifiedSwap();
                    _history?.DiscardRedo();
                    _history?.InvalidatePositional();
                }
                return (false, unverified);
            }
            return (true, relative ? $"Moved sibling {pair}." : $"Swapped siblings {pair}.");
        }
        catch (Exception e) when (e is GameplayException or IOException)
        {
            if (sent && Current())
            {
                _apply?.RequireExplicitApplyAfterUnverifiedSwap();
                _history?.InvalidatePositional();
                if (committed) _history?.DiscardRedo();
            }
            return (false, committed ? unverified : sent ? unknown : $"{operation} refused: {e.Message}");
        }
    }

    private string ApplyVerifiedEdit(long lifetime, string notice, bool publishStatus = true)
    {
        if (lifetime != MeshDocumentLifetime || _apply is not { } apply) return notice;
        try
        {
            apply.AfterLocalEdit(true);
            if (publishStatus) PostApplyState(lifetime);
            return notice;
        }
        catch (Exception e) when (e is GameplayException or IOException)
        {
            apply.LostApplyAcceptance();
            string status = apply.Text;
            _post(() => { if (lifetime == MeshDocumentLifetime) ApplyStateChanged?.Invoke(ApplyStatus.Unknown, status); });
            return notice + " Apply outcome unknown. Inspect the current document and projection before retrying.";
        }
    }

    private string ApplyVerifiedSceneObject(RemoteSession session, long lifetime, ulong expected, string notice)
    {
        if (lifetime != MeshDocumentLifetime || _document is not RemoteAuthoringDocument document ||
            _apply is not { } apply) return notice;
        // Document history has already settled. Before asking the projection controller to act,
        // detect any observable new revision/reopen, including changes while that history was published.
        try
        {
            if (document.ObserveEvents() is { } events)
            {
                PollDocument(session, events, pollApply: false, allowOrderRefresh: false,
                    refreshInspector: false, refreshOverlay: false, refreshHierarchy: false);
                if (lifetime != MeshDocumentLifetime) return notice;
                if (ReadOrderRevision(document) == expected)
                    return ApplyVerifiedEdit(lifetime, notice, publishStatus: false);
            }
        }
        catch (Exception error) when (error is GameplayException or IOException)
        {
            // No new Apply was sent by the revision check.
        }
        if (lifetime == MeshDocumentLifetime)
            apply.RequireExplicitApply("the committed edit revision is no longer verified");
        return notice + " Verify and Apply the current document explicitly.";
    }

    private static ulong? ReadOrderRevision(RemoteAuthoringDocument document)
    {
        var status = document.ApplyStatus();
        return status.IsOk ? status.Value!.CurrentDocumentRevision : null;
    }

    public void CancelReparent(ReparentSource source)
    {
        lock (_lock)
        {
            if (ReferenceEquals(source, _reparentSource) && !_reparentQueued) _reparentSource = null;
        }
    }

    public bool Reparent(ReparentSource source, HierarchyRow? target, bool drag, Action<bool, string> settled)
    {
        lock (_lock)
        {
            object? targetIncarnation = null;
            if (_stopping || !StructureAllowed(source.Filter) || source.Lifetime != MeshDocumentLifetime || _gizmoActive ||
                !ReferenceEquals(source, _reparentSource) || _reparentQueued ||
                (target is not null && !_hierarchyIncarnations.TryGetValue(target, out targetIncarnation)))
                return false;
            _reparentQueued = true;
            Enqueue(session => SettleReparent(session, source, target?.Node, targetIncarnation, drag, settled));
            return true;
        }
    }

    private void SettleReparent(RemoteSession session, ReparentSource source, EntityGuid? parent, object? targetIncarnation,
        bool drag, Action<bool, string> settled)
    {
        long lifetime = source.Lifetime;
        void Report(bool verified, string notice)
        {
            lock (_lock)
            {
                _reparentQueued = false;
                _reparentSource = null;
            }
            _log.Write(notice);
            _post(() => settled(verified, notice));
        }
        bool IsCurrent()
        {
            lock (_lock) return !_stopping && lifetime == MeshDocumentLifetime;
        }
        bool CanSubmit()
        {
            lock (_lock)
                return !_stopping && lifetime == MeshDocumentLifetime && !_gizmoActive && _gizmo?.Dragging != true &&
                       StructureAllowed(source.Filter) && ReferenceEquals(source, _reparentSource) &&
                       ReferenceEquals(source.Incarnation, _tree.IncarnationOf(source.Node)) &&
                       (parent is not EntityGuid target || ReferenceEquals(targetIncarnation, _tree.IncarnationOf(target)));
        }
        if (_document is not RemoteAuthoringDocument document || _apply is not { } apply)
        {
            Report(false, "Reparent refused: the authoring document is unavailable.");
            return;
        }
        bool Observe()
        {
            if (!IsCurrent() || document.ObserveEvents() is not { } events) return false;
            PollDocument(session, events, pollApply: false);
            return IsCurrent();
        }
        ulong? Revision()
        {
            var status = document.ApplyStatus();
            return status.IsOk ? status.Value!.CurrentDocumentRevision : null;
        }

        string destination = parent?.ToString() ?? "scene root";
        string known = $"Reparented {source.Node} under {destination}.";
        const string unavailable = "Undo unavailable for this move. Apply the current document explicitly.";
        string unknown = $"Reparent outcome unknown for {source.Node} under {destination}. Inspect the document before retrying.";
        bool sent = false, committed = false, applying = false;
        try
        {
            if (!CanSubmit() || Revision() is not ulong before || !Observe() || !CanSubmit() ||
                document.Info() is not { } info || (drag && info.Provenance != Provenance.HandAuthored))
            {
                Report(false, "Reparent refused: the document, source, destination or gesture is unavailable.");
                return;
            }
            var (edit, refusal) = HierarchyCommands.PlanReparent(document, _tree, source.Node, source.Parent, parent);
            if (edit is null)
            {
                Report(false, "Reparent refused: " + refusal);
                return;
            }
            var commands = StructuralSteps.Commands(edit, forward: true, document.Schema);
            if (!Observe() || Revision() != before || !CanSubmit())
            {
                Report(false, "Reparent refused: the document or gesture changed. Retry explicitly.");
                return;
            }

            var parameters = RemoteAuthoringDocument.EncodeTransaction(commands);
            ulong? request = SendGuardedEdit(session, parameters, () =>
            {
                if (!CanSubmit()) return false;
                sent = true;
                return true;
            });
            if (request is null)
            {
                Report(false, "Reparent refused: the displayed edit context changed.");
                return;
            }
            TransactionTicket ticket = RemoteAuthoringDocument.ReadSentTransaction(session, request.Value);
            var drained = document.DrainFailures();
            if (ticket.First.Value == 0 || ticket.Count != (ulong)commands.Count ||
                ticket.First.Value > ulong.MaxValue - (ticket.Count - 1))
            {
                Report(false, unknown);
                return;
            }
            var failures = drained.Where(failure => ticket.Contains(failure.Ticket)).ToList();
            if (failures.Count != 0)
            {
                Report(false, "Reparent refused: " + failures[0].Error);
                return;
            }
            committed = true;
            if (IsCurrent())
            {
                _history?.DiscardRedo();
                PostHistory(lifetime);
            }

            ulong? observing = Revision();
            if (!Observe() || observing is not ulong verifiedRevision || verifiedRevision <= before || verifiedRevision - before != 1 ||
                !_tree.Contains(source.Node) || _tree.ParentOf(source.Node) != parent)
            {
                Report(false, $"{known} {unavailable}");
                return;
            }

            var locals = document.GetProperties(edit.Writes.Select(write => write.Address).ToList());
            if (!Observe() || Revision() != verifiedRevision || !IsCurrent() ||
                locals.Count != edit.Writes.Count || !locals.Zip(edit.Writes).All(pair => pair.First == pair.Second.After) ||
                _history is not { } history || _historyTarget is not { } target)
            {
                Report(false, $"{known} {unavailable}");
                return;
            }
            history.Record(edit, target.Committed(failures));
            history.Update();
            PostHistory(lifetime);
            applying = true;
            apply.AfterLocalEdit(true);
            Report(true, known);
        }
        catch (Exception e) when (e is GameplayException or IOException)
        {
            if (applying)
            {
                apply.LostApplyAcceptance();
                string status = apply.Text;
                _post(() => { if (lifetime == MeshDocumentLifetime) ApplyStateChanged?.Invoke(ApplyStatus.Unknown, status); });
            }
            Report(applying, committed ? $"{known} {(applying ? "Apply outcome unknown." : unavailable)}"
                : sent ? unknown : "Reparent refused: " + e.Message);
            throw;
        }
        PostApplyState(lifetime);
    }

    /// <summary>
    /// Plan 0068 M2 (Spec 0068 R6): the overlay for the selection -- the node outlined, a translate Gizmo at its world
    /// position (from the document), and the light and camera markers.
    /// </summary>
    public void ShowSelection(EntityGuid? node)
    {
        ulong generation;
        lock (_lock) generation = ++_requestedSelectionGeneration;
        ShowSelection(node is EntityGuid guid ? new[] { guid } : Array.Empty<EntityGuid>(), generation);
    }

    public void ShowSelection(IReadOnlyList<EntityGuid> nodes, ulong generation)
    {
        lock (_lock)
        {
            _requestedSelectionGeneration = generation;
            if (_requestedGroup is { } group && group.View.Selection != generation) CancelGroupGizmo(group.Id);
            Enqueue(session =>
            {
                // Every selection intent invalidates a captured picker, including an
                // intermediate selection whose visual refresh is coalesced away.
                EntityGuid? node = nodes.Count == 1 ? nodes[0] : null;
                string? refusal = _referencePicker?.Refusal;
                _referencePicker?.SelectionChanged(node);
                ReferenceInvalidated(refusal);
                lock (_lock)
                {
                    if (_requestedSelectionGeneration != generation) return;
                }
                _selectionGeneration = generation;
                _selectedNodes = nodes;
                _selected = node;
                if (nodes.Count > 1 && _gizmo?.Dragging == true)
                {
                    _gizmo.Revert();
                    lock (_lock) _gizmoActive = false;
                }
                lock (_lock) InvalidateGuidesLocked();
                SendOverlay(session);
                PostInspector();
            });
        }
    }

    public void UpdatePrefab(StaticGroupIntent asset, string assetName, HierarchyRow donor, DocumentToken token,
        ulong selection, Action<string> settled)
    {
        var filter = _hierarchyFilter;
        Enqueue(session =>
        {
            void Report(string text) => _post(() => settled(text));
            bool Current() => !_stopping && asset.Current && asset.Lifetime == MeshDocumentLifetime &&
                selection == _requestedSelectionGeneration && RowCurrent(donor, selection) && StructureAllowed(filter) &&
                !_gizmoActive && _requestedGroup is null;
            try
            {
                if (!Current() || _document is not RemoteAuthoringDocument document ||
                    document.ObserveEvents() is not { } events)
                { Report("Prefab update refused: the selected asset, donor or document changed."); return; }
                PollDocument(session, events, pollApply: false);
                var revision = session.Assets.PrefabRevision(asset.Scene);
                if (!revision.IsOk || revision.Value is not { } snapshot)
                { Report("Prefab update unavailable: " + revision.Error + "."); return; }
                string path = Codec.PrefabSource(assetName);
                Outcome<PrefabUpdate, SaveAsError> reply;
                lock (_lock)
                {
                    if (!Current())
                    { Report("Prefab update refused: the selected asset, donor or document changed."); return; }
                    reply = session.Authoring.UpdatePrefab(asset.Scene, snapshot.Revision, donor.Node, token);
                }
                Report(reply.Value is { } result
                    ? result.Changed ? $"Updated Prefab {result.Registration.Prefab}. Build and Open the saved scene to activate it."
                                     : "Prefab source is unchanged."
                    : reply.Error == SaveAsError.UnknownOutcome
                        ? $"Prefab update outcome unknown for {asset.Scene} at {path}. Confirm settlement and check the source before retrying."
                        : "Prefab update refused: " + reply.Error + ".");
            }
            catch (GameplayException error)
            {
                Report(error.Message);
                throw;
            }
        });
    }

    public void SynchronizePrefab(HierarchyRow row, StaticGroupIntent intent, DocumentToken token, ulong selection,
        Action<string> settled)
    {
        var filter = _hierarchyFilter;
        Enqueue(session => SettlePrefabAction(session, row.Node, intent.Scene, intent.Lifetime, selection,
            () => intent.Current && RowCurrent(row, selection) && StructureAllowed(filter), false,
            (_, text) => settled(text), token));
    }

    private void SettlePrefabAction(RemoteSession session, EntityGuid root, AssetGuid source, long lifetime, ulong selection,
        Func<bool> currentIntent, bool instantiate, Action<EntityGuid?, string> settled, DocumentToken? expected = null)
    {
        void Report(EntityGuid? node, string text) => _post(() =>
        {
            if (lifetime == MeshDocumentLifetime) settled(node, text);
        });
        bool Current() => !_stopping && lifetime == MeshDocumentLifetime && selection == _requestedSelectionGeneration &&
            currentIntent() && !_gizmoActive && _requestedGroup is null && !_reparentQueued && !_siblingMoveQueued;
        try
        {
            if (!Current() || _document is not RemoteAuthoringDocument document ||
                document.ObserveEvents() is not { } events)
            { Report(null, "Prefab edit refused: the selection or document changed."); return; }
            PollDocument(session, events, pollApply: false);
            var state = session.Authoring.DocumentState();
            var revision = session.Assets.PrefabRevision(source);
            if (!revision.IsOk || revision.Value is not { } snapshot)
            { Report(null, "Prefab revision unavailable: " + revision.Error + "."); return; }
            if (!state.IsOk || state.Value is not { } active || (expected is { } token && token != active.Token))
            { Report(null, "Prefab edit refused: the document revision changed."); return; }

            Outcome<PrefabEdit, PrefabEditError> reply;
            lock (_lock)
            {
                if (!Current())
                { Report(null, "Prefab edit refused: the selection or document changed."); return; }
                reply = session.Authoring.SyncPrefab(root, snapshot.Revision, active.Token, instantiate ? source : null);
            }
            if (!reply.IsOk || reply.Value is not { } edit)
            {
                string detail = reply.Error switch
                {
                    PrefabEditError.LocalConflict => "This instance has local edits to managed content.",
                    PrefabEditError.BaselineUnavailable => "This instance has no verified baseline. Open a matching build first.",
                    _ => reply.Error + "."
                };
                Report(null, "Prefab edit refused. " + detail);
                return;
            }
            if (!edit.Changed) { Report(null, "Prefab instance is already current."); return; }

            string notice = instantiate ? "Instantiated Prefab." :
                edit.AffectsProjection ? "Synchronized Prefab instance." : "Recorded the Prefab synchronization baseline.";
            bool verified = false;
            try
            {
                var observed = session.Authoring.DocumentState();
                var nodes = session.Authoring.ListNodes();
                verified = observed.IsOk && observed.Value?.Token == edit.Document && nodes.IsOk &&
                    VerifyPrefabSlots(edit.After, root, nodes.Value!);
            }
            catch (GameplayException)
            {
                notice += " Document committed. Read-back failed and Undo is unavailable.";
            }
            if (verified && _history is { } history && _historyTarget is { } historyTarget)
            {
                history.Record(new EditTransaction(instantiate ? "instantiate Prefab" : "synchronize Prefab", [],
                    [new PrefabHistory(root, edit.Before, edit.After)]), historyTarget.Committed([]));
                history.Update();
            }
            else if (!notice.Contains("Undo is unavailable", StringComparison.Ordinal))
            {
                notice += " Document committed. Read-back did not verify the edit, so Undo is unavailable.";
            }

            PostHistory(lifetime);
            notice = edit.AffectsProjection ? ApplyVerifiedSceneObject(session, lifetime, edit.Document.DocumentRevision, notice) : notice;
            try
            {
                PostApplyState(lifetime, refreshOverlay: session.Failure is null);
                PollDocument(session, pollApply: false);
                PostInspector();
            }
            finally { Report(instantiate ? root : null, notice); }
        }
        catch (GameplayException error)
        {
            _apply?.RequireExplicitApply("Prefab edit needs verification");
            Report(null, error.Message);
            throw;
        }
    }

    private static bool VerifyPrefabSlots(PrefabSubtree expected, EntityGuid root, IReadOnlyList<NodeSummary> nodes)
    {
        using var lines = new StringReader(expected.Source);
        for (int header = 0; header < 3; ++header) lines.ReadLine();
        bool seenRoot = false;
        foreach (ulong slot in expected.Slots)
        {
            var parts = lines.ReadLine()?.Split(' ', 4);
            if (parts is not { Length: 4 } || !parts[2].StartsWith("guid=", StringComparison.Ordinal) ||
                !EntityGuid.TryParse(parts[2][5..], out var node) || slot >= (ulong)nodes.Count ||
                nodes[(int)slot].Node != node) return false;
            if (node == root)
            {
                seenRoot = true;
                if (nodes[(int)slot].Parent != expected.Parent) return false;
            }
        }
        return seenRoot && lines.ReadLine() is null;
    }

    public void SavePrefab(string name, HierarchyRow row, DocumentToken token, long lifetime, ulong selection,
        Action<string> settled)
    {
        var filter = _hierarchyFilter;
        Enqueue(session =>
        {
            void Report(string text) => _post(() => settled(text));
            bool Current() => !_stopping && lifetime == MeshDocumentLifetime &&
                selection == _requestedSelectionGeneration && RowCurrent(row, selection) && StructureAllowed(filter) &&
                !_gizmoActive && _requestedGroup is null && !_reparentQueued && !_siblingMoveQueued;
            if (!Current() || _document is not RemoteAuthoringDocument document ||
                document.ObserveEvents() is not { } events)
            {
                Report("Prefab registration refused: the selection or document changed.");
                return;
            }
            PollDocument(session, events, pollApply: false);
            if (document.Info() is not { SupportsPrefabRegistration: true })
            {
                Report("Prefab registration requires an explicitly authorized development Runtime.");
                return;
            }
            try
            {
                Outcome<PrefabRegistration, SaveAsError> result;
                lock (_lock)
                {
                    if (!Current())
                    {
                        Report("Prefab registration refused: the selection or document changed.");
                        return;
                    }
                    result = session.Authoring.CreatePrefab(name, row.Node, token);
                }
                Report(result.IsOk && result.Value is { } receipt
                    ? $"Registered {name} ({receipt.Prefab}), revision {receipt.DocumentRevision}. Build and Open the saved scene to use it."
                    : "Prefab registration refused: " + result.Error + ".");
            }
            catch (GameplayException e)
            {
                Report(e.Message);
                throw;
            }
        });
    }

    public void SaveAs(string name, long lifetime, Action<string, SavedSceneReceipt?> settled) => Enqueue(session =>
    {
        void Report(string text, SavedSceneReceipt? receipt = null) => _post(() => settled(text, receipt));
        bool IsCurrent()
        {
            lock (_lock) return !_stopping && MeshDocumentLifetime == lifetime;
        }
        bool sent = false;
        try
        {
            if (!IsCurrent() || _document is not RemoteAuthoringDocument document ||
                document.ObserveEvents() is not { } events)
            { Report("Save As refused: the document or session is unavailable."); return; }
            PollDocument(session, events, pollApply: false);
            if (!IsCurrent()) { Report("Save As refused: the document or session changed."); return; }
            sent = true;
            var result = session.Authoring.SaveAs(name);
            if (result.IsOk && result.Value is { } copy)
                Report($"Saved copy {copy.Source} ({copy.Scene}), revision {copy.DocumentRevision}. Configure a separate build with ATLANTIS_SAVED_SCENE={name}, then launch --scene saved_scene.",
                    new(name, copy.Scene, copy.Source));
            else
                Report("Save As refused: " + result.Error);
        }
        catch (GameplayException e)
        {
            Report(sent ? $"Save As outcome unknown for {name}. Inspect the destination and confirm settlement before retrying."
                : "Save As did not send a request: " + e.Message);
            throw;
        }
    });

    public void CreateScene(string name, Action<string, SavedSceneReceipt?> settled) => Enqueue(session =>
    {
        void Report(string text, SavedSceneReceipt? receipt = null) => _post(() => settled(text, receipt));
        lock (_lock)
        {
            if (_stopping)
            {
                Report("New Scene was not sent: the session changed.");
                return;
            }
        }
        try
        {
            var result = session.Authoring.CreateScene(name);
            if (result.IsOk && result.Value is { } created)
            {
                Report($"Created {name}: {created.Source} ({created.Scene}). The new scene is not open. " +
                    $"In this checkout, configure a separate build with -DATLANTIS_SAVED_SCENE={name} and build atlantis_runtime. " +
                    "Keep this Editor open. Start a second Atlantis.Editor --runtime <new-build-runtime> --scene saved_scene.",
                    new(name, created.Scene, created.Source));
                return;
            }
            string next = result.Error switch
            {
                CreateSceneError.Busy => "Retry explicitly after contention clears.",
                CreateSceneError.NameConflict => "Choose another name or inspect the existing unit.",
                CreateSceneError.InvalidName => "Use 1–48 lowercase letters, digits or underscores, starting with a letter.",
                CreateSceneError.Unavailable or CreateSceneError.Unsupported => "Use a supported development Runtime with --allow-scene-save-as.",
                CreateSceneError.NoAuthoring => "This Runtime has no authoring session.",
                CreateSceneError.UnsafeTarget => "Check the development checkout and its ordinary assets/scenes/saved directory.",
                _ => "Check the Runtime log and destination before trying again.",
            };
            Report($"New Scene refused ({result.Error}). {next}");
        }
        catch (GameplayException)
        {
            Report($"New Scene outcome unknown for {name} at {Codec.SaveAsSource(name)}. Inspect scene.scene.txt and " +
                "catalog-source.txt. If the unit is absent, confirm the previous request can no longer commit before retrying.");
            throw;
        }
    });

    // Opens the Runtime's authoring document (Spec 0065 R2) and posts the first tree.
}
