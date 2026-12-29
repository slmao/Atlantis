using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;

namespace Atlantis.Editor;

// Wires per-scene GameplayComponentsSession, CombinedUndoRouter, Save/Leave, Physics Collider wireframes, and Inspector UI (Specs 0222 & 0350).
public sealed partial class MainWindow
{
    private readonly CombinedUndoRouter _undoRouter = new();
    private GameplayComponentsSession? _gameplayComponentsSession;
    private GameplaySchemaSnapshot? _latestRawGameplaySchema;
    private readonly ToggleButton _physicsColliderToggle = new()
    {
        Content = "Physics Colliders",
        IsChecked = true,
        IsVisible = false,
        Focusable = false,
    };
    private Dictionary<AssetGuid, string>? _physicsCatalogArtifacts;
    private string? _physicsCatalogArtifactsPath;

    private void ConfigurePhysicsColliderToggle()
    {
        _physicsColliderToggle.Classes.Add("workspace-command");
        _physicsColliderToggle.IsVisible = HasStandaloneProject;
        AutomationProperties.SetName(_physicsColliderToggle, "Toggle Physics Colliders");
        ToolTip.SetTip(_physicsColliderToggle, "Toggle edit-time 3D physics collider wireframes (zero Jolt)");
        _physicsColliderToggle.IsCheckedChanged += (_, _) => SyncPhysicsColliderOverlayAfterComponentsChanged();
    }

    private void SyncPhysicsColliderOverlayAfterComponentsChanged()
    {
        if (!HasStandaloneProject || _shuttingDown) return;
        if (PlaytestActive || _physicsColliderToggle.IsChecked != true ||
            _gameplayComponentsSession is not { ReadOnlyError: false } session)
        {
            _worker?.SetPhysicsColliderOverlay(null);
            return;
        }

        string? catalogPath = _options.CatalogPath;
        if (!string.Equals(_physicsCatalogArtifactsPath, catalogPath, StringComparison.OrdinalIgnoreCase))
        {
            _physicsCatalogArtifactsPath = catalogPath;
            _physicsCatalogArtifacts = PhysicsColliderOverlay.LoadCatalogArtifactMap(catalogPath);
        }

        var parentByNode = new Dictionary<EntityGuid, EntityGuid>(_hierarchyRows.Count);
        foreach (HierarchyRow row in _hierarchyRows)
        {
            if (row.Parent is { IsNil: false } p) parentByNode[row.Node] = p;
        }

        byte? FindAncestorMotionType(EntityGuid node)
        {
            EntityGuid cursor = node;
            for (int depth = 0; depth < 64 && parentByNode.TryGetValue(cursor, out EntityGuid parent); ++depth)
            {
                IReadOnlyList<GameplayComponentData> pComps = session.CurrentDocument.GetComponents(parent);
                for (int i = 0; i < pComps.Count; ++i)
                {
                    if (string.Equals(pComps[i].TypeName, GameplaySchemaInspectorModel.BuiltInRigidbody3DTypeName, StringComparison.Ordinal) &&
                        pComps[i].Fields.TryGetValue("MotionType", out GameplayFieldValue mt))
                    {
                        return (byte)Math.Min(mt.UIntValue, 255UL);
                    }
                }
                cursor = parent;
            }
            return null;
        }

        var entities = new List<PhysicsColliderOverlayEntity>(session.CurrentDocument.Entities.Count);
        foreach (var kv in session.CurrentDocument.Entities)
        {
            if (kv.Value.Count == 0) continue;
            bool selected = _selection.Nodes.Contains(kv.Key);
            entities.Add(new PhysicsColliderOverlayEntity(kv.Key, kv.Value, selected, FindAncestorMotionType(kv.Key)));
        }

        Dictionary<AssetGuid, string>? artifacts = _physicsCatalogArtifacts;
        Func<AssetGuid, string?>? resolver = artifacts is { Count: > 0 }
            ? guid => artifacts.TryGetValue(guid, out string? p) ? p : null
            : null;
        _worker?.SetPhysicsColliderOverlay(entities, resolver);
    }

    private bool IsGameplayComponentsDirty => _gameplayComponentsSession?.IsDirty == true;

    private void EnsureGameplayComponentsLoaded(string? sceneSourcePath, bool forceReload = false)
    {
        if (_options.ProjectManifest is not { } manifest)
        {
            _gameplayComponentsSession = null;
            return;
        }
        AssetGuid sceneGuid = manifest.TryResolveSceneGuidForSource(sceneSourcePath);
        string sidecarPath = manifest.ResolveSceneComponentsPath(sceneGuid);
        if (!forceReload && _gameplayComponentsSession is { } existing &&
            existing.SceneGuid == sceneGuid &&
            string.Equals(existing.FilePath, sidecarPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        GameplaySchemaSnapshot rawSchema = _latestRawGameplaySchema ??
            GameplaySchemaInspectorModel.InspectAssembly(manifest.ResolveGameplayLogicAssemblyPath());
        _latestRawGameplaySchema = rawSchema;
        _gameplayComponentsSession = GameplayComponentsSession.Load(sceneGuid, sidecarPath, rawSchema);
        _undoRouter.Reset();
        UpdateCombinedUndoButtons();
    }

    private void SyncGameplayComponentsSchema(GameplaySchemaSnapshot rawSchema)
    {
        _latestRawGameplaySchema = rawSchema;
        if (_gameplayComponentsSession is null)
        {
            EnsureGameplayComponentsLoaded(_documentState.State?.Source, forceReload: false);
            return;
        }
        _gameplayComponentsSession.UpdateSchema(rawSchema);
        if (_inspectorShown is { } shown && _selection.Nodes.Count == 1 && _selection.Node == shown.Subject)
            BuildInspector(shown);
    }

    private void ReloadGameplayComponentsForCurrentScene()
    {
        if (!HasStandaloneProject) return;
        EnsureGameplayComponentsLoaded(_documentState.State?.Source, forceReload: true);
        SyncSceneVfxPreviewAfterComponentsChanged();
        SyncPhysicsColliderOverlayAfterComponentsChanged();
        if (_inspectorShown is { } shown && _selection.Nodes.Count == 1 && _selection.Node == shown.Subject)
            BuildInspector(shown);
        ShowDocumentState(_documentState);
    }

    private void AppendGameplayComponentsInspector(EntityGuid subject)
    {
        if (!HasStandaloneProject) return;
        EnsureGameplayComponentsLoaded(_documentState.State?.Source, forceReload: false);
        if (_gameplayComponentsSession is not { } session) return;

        var entityChoices = _hierarchyRows
            .Select(r => new SceneEntityChoice(r.Node, FormatEntityChoiceLabel(r)))
            .ToArray();
        bool readOnlyUi = PlaytestActive || _leaveInProgress || _recoveryDecision;

        var section = new GameplayComponentsInspectorControl(
            subject,
            session,
            entityChoices,
            readOnlyUi,
            onAddComponent: typeName => OnGameplayComponentAdd(subject, typeName),
            onRemoveComponent: typeName => OnGameplayComponentRemove(subject, typeName),
            onSetField: (typeName, fieldName, val) => OnGameplayComponentSetField(subject, typeName, fieldName, val),
            onRemoveOrphans: OnGameplayComponentsRemoveOrphans,
            onSelectEntity: target =>
            {
                if (_hierarchyRows.Any(r => r.Node == target))
                    ApplySelection(target, scroll: true, explicitVisit: true);
            },
            onCopyText: async text =>
            {
                if (!string.IsNullOrEmpty(text) && Clipboard is { } cb)
                    await cb.SetTextAsync(text);
            },
            vfxIndex: EnsureVfxProjectIndex(),
            isVfxLiveDraft: IsVfxEffectOpenAsLiveDraft,
            vfxPreviewActive: _vfxPreviewToggle.IsChecked == true,
            onEditVfxInStudio: OpenVfxAssetInStudio,
            onToggleVfxPreview: ToggleSceneVfxPreviewFromInspector,
            onReplayVfxPreview: ReplaySceneVfxPreviewFromInspector,
            onLaunchVfxVulkanPreview: LaunchVfxVulkanPreviewFromInspector);
        _inspectorPanel.Children.Add(section);
    }

    private void OnGameplayComponentAdd(EntityGuid entity, string typeName)
    {
        if (_gameplayComponentsSession is not { } session) return;
        if (!session.TryAddComponent(entity, typeName, out string? error))
        {
            _editLine.Text = error ?? "Could not add gameplay component.";
            return;
        }
        _undoRouter.RecordGameplayEdit();
        _editLine.Text = $"Added {GameplayComponentsSession.ShortName(typeName)}.";
        RefreshAfterGameplayComponentMutation();
    }

    private void OnGameplayComponentRemove(EntityGuid entity, string typeName)
    {
        if (_gameplayComponentsSession is not { } session) return;
        if (!session.TryRemoveComponent(entity, typeName, out string? error))
        {
            _editLine.Text = error ?? "Could not remove gameplay component.";
            return;
        }
        _undoRouter.RecordGameplayEdit();
        _editLine.Text = $"Removed {GameplayComponentsSession.ShortName(typeName)}.";
        RefreshAfterGameplayComponentMutation();
    }

    private void OnGameplayComponentSetField(EntityGuid entity, string typeName, string fieldName, GameplayFieldValue value)
    {
        if (_gameplayComponentsSession is not { } session) return;
        if (!session.TrySetField(entity, typeName, fieldName, value, out string? error))
        {
            _editLine.Text = error ?? "Could not update gameplay component field.";
            return;
        }
        _undoRouter.RecordGameplayEdit();
        _editLine.Text = $"Updated {GameplayComponentsSession.ShortName(typeName)}.{fieldName}.";
        RefreshAfterGameplayComponentMutation();
    }

    private void OnGameplayComponentsRemoveOrphans()
    {
        if (_gameplayComponentsSession is not { } session) return;
        var live = new HashSet<EntityGuid>(_hierarchyRows.Select(r => r.Node));
        int removed = session.RemoveOrphanEntities(live);
        if (removed <= 0) return;
        _undoRouter.RecordGameplayEdit();
        _editLine.Text = $"Removed {removed} orphan component {(removed == 1 ? "entity" : "entities")}.";
        RefreshAfterGameplayComponentMutation();
    }

    private void RefreshAfterGameplayComponentMutation()
    {
        UpdateCombinedUndoButtons();
        ShowDocumentState(_documentState);
        SyncSceneVfxPreviewAfterComponentsChanged();
        SyncPhysicsColliderOverlayAfterComponentsChanged();
        if (_inspectorShown is { } shown && _selection.Nodes.Count == 1 && _selection.Node == shown.Subject)
            BuildInspector(shown);
    }

    private void ObserveSceneHistoryForCombinedUndo(HistorySnapshot history)
    {
        _undoRouter.ObserveSceneHistory(
            history.CanUndo,
            history.CanRedo,
            history.UndoLabel,
            history.RedoLabel,
            _documentState.State?.Token.DocumentRevision);
        UpdateCombinedUndoButtons();
    }

    private void UpdateCombinedUndoButtons()
    {
        CombinedUndoState state = _undoRouter.GetState(_gameplayComponentsSession);
        _undo.IsEnabled = state.CanUndo;
        _redo.IsEnabled = state.CanRedo;
        _undo.Content = state.CanUndo && !string.IsNullOrEmpty(state.UndoLabel) ? "Undo " + state.UndoLabel : "Undo";
        _redo.Content = state.CanRedo && !string.IsNullOrEmpty(state.RedoLabel) ? "Redo " + state.RedoLabel : "Redo";
        AutomationProperties.SetName(_undo, _undo.Content?.ToString());
        AutomationProperties.SetName(_redo, _redo.Content?.ToString());
        ToolTip.SetTip(_undo, _undo.Content);
        ToolTip.SetTip(_redo, _redo.Content);
    }

    private void ExecuteWorkspaceUndo()
    {
        UndoLane lane = _undoRouter.ExecuteUndo(_gameplayComponentsSession, () => _worker?.Undo(), out string label);
        if (lane == UndoLane.GameplayComponents)
        {
            _editLine.Text = string.IsNullOrEmpty(label) ? "Undid gameplay component edit." : $"Undo {label}.";
            RefreshAfterGameplayComponentMutation();
        }
    }

    private void ExecuteWorkspaceRedo()
    {
        UndoLane lane = _undoRouter.ExecuteRedo(_gameplayComponentsSession, () => _worker?.Redo(), out string label);
        if (lane == UndoLane.GameplayComponents)
        {
            _editLine.Text = string.IsNullOrEmpty(label) ? "Redid gameplay component edit." : $"Redo {label}.";
            RefreshAfterGameplayComponentMutation();
        }
    }

    private bool TrySaveGameplayComponentsIfDirty(out string? error)
    {
        error = null;
        if (_gameplayComponentsSession is not { IsDirty: true } session) return true;
        var live = new HashSet<EntityGuid>(_hierarchyRows.Select(r => r.Node));
        if (!session.TrySave(live, out IReadOnlyList<GameplayComponentValidationDiagnostic> diags, out string? ioError))
        {
            error = ioError ?? (diags.Count > 0 ? $"{diags[0].Code}: {diags[0].Message}" : "Gameplay component validation failed.");
            _editLine.Text = "Component save refused: " + error;
            if (_inspectorShown is { } shown && _selection.Nodes.Count == 1 && _selection.Node == shown.Subject)
                BuildInspector(shown);
            return false;
        }
        _editLine.Text = "Saved gameplay components.";
        ShowDocumentState(_documentState);
        if (_inspectorShown is { } shown2 && _selection.Nodes.Count == 1 && _selection.Node == shown2.Subject)
            BuildInspector(shown2);
        _ = RunStandaloneProjectCheckAsync(null);
        return true;
    }

    private static string FormatEntityChoiceLabel(HierarchyRow row)
    {
        string guid = row.Node.ToString();
        string shortId = guid.Length >= 8 ? guid[..8] : guid;
        return string.IsNullOrWhiteSpace(row.Name) ? shortId : $"{row.Name} ({shortId})";
    }
}
