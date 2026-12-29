using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Remote;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Controls.Primitives;
using Avalonia.Automation;
using Avalonia.Media;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using Avalonia.Layout;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Atlantis.Editor.Model;
using Atlantis.Gameplay.Assets;
using Doc = Atlantis.Gameplay.Authoring;
using SceneAddress = Atlantis.Gameplay.Authoring.SceneAddress;
using SiblingDirection = Atlantis.Gameplay.Authoring.SiblingDirection;
using SiblingPlacement = Atlantis.Gameplay.Authoring.SiblingPlacement;
using PixelRect = Avalonia.PixelRect;  // the window's pixels; the model's PixelRect is the Viewport image's

namespace Atlantis.Editor;

public sealed partial class MainWindow
{
    private (string Icon, IBrush Tint) NodeTypeGlyph(EntityGuid node, HierarchyRow? row = null)
    {
        row ??= _hierarchyPathRows.GetValueOrDefault(node);
        if (row?.LightKind is not null) return (EditorVisuals.Light, EditorVisuals.TypeLight);
        if (_markers.Any(marker => marker.Entity == node && marker.Kind == MarkerKind.Camera))
            return (EditorVisuals.Camera, EditorVisuals.TypeCamera);
        if (_hierarchyBranches.Contains(node)) return (EditorVisuals.Folder, EditorVisuals.TypeFolder);
        return (EditorVisuals.Cube, EditorVisuals.TypeMesh);
    }

    private Control BuildHierarchyRow(HierarchyRow? row)
    {
        if (row is null) return new Border();
        var display = FormatHierarchyRowDisplay(row);
        var label = EditorVisuals.Ellipsis(display.VisibleText);
        label.FontSize = 12.5;
        label.Classes.Add("hierarchy-row-name");
        if (display.IsUnnamed)
        {
            label.Foreground = EditorVisuals.Muted;
            label.FontStyle = FontStyle.Italic;
        }
        bool hidden = _viewportMembership is { } m && !m.Visible(row.Node);
        if (hidden) label.Opacity = 0.55;

        bool hasChildren = _hierarchyBranches.Contains(row.Node);
        bool collapsed = hasChildren && !_hierarchyFilter.Active && _hierarchyFold.IsCollapsed(row.Node);
        Control branch;
        if (hasChildren && !_hierarchyFilter.Active)
        {
            EntityGuid branchNode = row.Node;
            var foldBtn = new Button
            {
                Focusable = false,
                Width = 14, Height = 16, MinWidth = 14, MinHeight = 16,
                Padding = new Thickness(0),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Content = EditorVisuals.WorkspaceIcon(collapsed ? EditorVisuals.ChevronRight : EditorVisuals.Branch, EditorVisuals.Subtle, 10.5),
            };
            foldBtn.Classes.Add("hierarchy-fold-toggle");
            AutomationProperties.SetName(foldBtn, (collapsed ? "Expand " : "Collapse ") + display.VisibleText);
            foldBtn.Click += (_, e) => { e.Handled = true; ToggleHierarchyFold(branchNode); };
            branch = foldBtn;
        }
        else
        {
            var icon = EditorVisuals.WorkspaceIcon(EditorVisuals.Branch, EditorVisuals.Subtle, 10.5);
            icon.Opacity = hasChildren ? 1 : 0;
            branch = icon;
        }
        var (iconPath, tint) = NodeTypeGlyph(row.Node, row);
        var typeIcon = EditorVisuals.WorkspaceIcon(iconPath, tint, 13.5);
        if (hidden) typeIcon.Opacity = 0.55;

        int visualDepth = Math.Min(row.Depth, 5);
        // Spec 0201 R4: inline hover/selected/hidden-persistent Eye (visibility) & Focus buttons.
        EntityGuid nodeId = row.Node;
        var eyeBtn = new Button
        {
            Focusable = false,
            Content = EditorVisuals.WorkspaceIcon(hidden ? EditorVisuals.EyeOff : EditorVisuals.Eye,
                hidden ? EditorVisuals.Warning : EditorVisuals.Subtle, 12),
        };
        eyeBtn.Classes.Add("hierarchy-inline-action");
        AutomationProperties.SetName(eyeBtn, hidden ? "Restore visibility" : "Hide " + display.VisibleText);
        ToolTip.SetTip(eyeBtn, hidden ? "Restore visibility" : "Hide node");
        eyeBtn.Click += (_, e) =>
        {
            e.Handled = true;
            if (hidden)
            {
                if (_visibilityUnknown) CheckViewportVisibility();
                else ChangeVisibility(VisibilityAction.Restore);
            }
            else
            {
                if (!_selection.Nodes.Contains(nodeId)) ApplySelection(nodeId, scroll: false, explicitVisit: true);
                ChangeVisibility(VisibilityAction.HideNode);
            }
        };

        var focusBtn = new Button
        {
            Focusable = false,
            Content = EditorVisuals.WorkspaceIcon(EditorVisuals.FocusSelection, EditorVisuals.Subtle, 12),
        };
        focusBtn.Classes.Add("hierarchy-inline-action");
        AutomationProperties.SetName(focusBtn, "Focus " + display.VisibleText);
        ToolTip.SetTip(focusBtn, "Focus in Viewport (F)");
        focusBtn.Click += (_, e) =>
        {
            e.Handled = true;
            if (!_selection.Nodes.Contains(nodeId)) ApplySelection(nodeId, scroll: false, explicitVisit: true);
            NavigateViewport(new[] { nodeId });
        };

        var inlineActionsStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { eyeBtn, focusBtn },
        };
        var inlineActions = new Border
        {
            Background = EditorVisuals.Pane,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(2, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Child = inlineActionsStack,
        };
        inlineActions.Classes.Add("hierarchy-inline-actions");
        if (hidden) inlineActions.Classes.Add("always-visible");

        var rowCols = EditorVisuals.Columns("14,18,*", branch, typeIcon, label);
        rowCols.Margin = new Thickness(visualDepth * 12, 0, 0, 0);

        var body = new Grid();
        for (int level = 0; level < visualDepth; ++level)
        {
            body.Children.Add(new Border
            {
                Width = 1,
                Background = EditorVisuals.Line,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
                Margin = new Thickness(level * 12 + 8, -2, 0, -2),
                IsHitTestVisible = false,
            });
        }
        body.Children.Add(rowCols);
        body.Children.Add(inlineActions);
        ToolTip.SetTip(body, display.Tooltip);
        return BuildSearchResult(row, body);
    }

    private void ApplyViewportPick(EntityGuid? hit, bool toggle, bool scroll, bool explicitVisit)
    {
        ViewportPickOutcome outcome = ViewportPickSelection.Apply(_selection, hit, toggle);
        if (outcome == ViewportPickOutcome.PreservedOnMiss) return;
        if (outcome == ViewportPickOutcome.LimitReached)
        {
            _editLine.Text = $"Select up to {Atlantis.Gameplay.Authoring.RequireDocumentRevision.MaxWrites} nodes.";
            return;
        }
        ++_pickRequest;
        if (hit is EntityGuid picked && _hierarchyFold.ExpandAncestors(picked, _hierarchyPathRows))
            ProjectHierarchy();
        if (explicitVisit) RecordExplicitSelection();
        PublishSelection(scroll);
    }

    private void SetSelection(EntityGuid? node, bool scroll) => ApplySelection(node, scroll, explicitVisit: false);

    private void ApplySelection(EntityGuid? node, bool scroll, bool explicitVisit)
    {
        ++_pickRequest;
        _selection.Select(node);
        _hierarchyAnchor = node;
        _hierarchyFocusNode = node;
        if (node is EntityGuid id && _hierarchyFold.ExpandAncestors(id, _hierarchyPathRows))
            ProjectHierarchy();
        if (explicitVisit) RecordExplicitSelection();
        PublishSelection(scroll);
    }

    private void SyncHierarchySelection(bool scroll)
    {
        bool wasSyncing = _syncingSelection;
        _syncingSelection = true;
        try
        {
            var selected = _entities.SelectedItems!;
            selected.Clear();
            var displayed = _entities.ItemsSource as IEnumerable<HierarchyRow> ?? _hierarchyProjection.Rows;
            foreach (HierarchyRow row in displayed.Where(row => _selection.Nodes.Contains(row.Node)))
                selected.Add(row);
            if (scroll && selected.Count == 1 && selected[0] is object item) _entities.ScrollIntoView(item);
        }
        finally { _syncingSelection = wasSyncing; }
    }

    private void PublishSelection(bool scroll)
    {
        CancelAxisScrub();
        CloseWorkspaceMenus();
        ObserveSceneStatistics();
        if (_locatedMaterial is { } located && _selection.Node != located.Hit.Entity) _locatedMaterial = null;
        if (_alignmentId is not null && _alignmentSelection != _selection.Generation) CancelAlignment("Selection changed.");
        UpdateAlignmentControls();
        if (_advertisedAssetDrop?.Field is { } field && field.Selection != _selection.Generation)
            ClearAssetDropFeedback();
        if (_gizmoShown?.Group?.Selection != _selection.Generation) CancelGroupGesture();
        SetGroupControls(_selection.Nodes.Count > 1);
        if (_batchView?.SelectionGeneration != _selection.Generation) ClearBatchInspector();
        SyncHierarchySelection(scroll);
        if (_selection.Nodes.Count > 1)
        {
            _gizmoGrab = null;
            _gizmoPlaneGrab = null;
            _gizmoShown = null;
            _dragPress = null;
            if (_pickedUp is not null || _hierarchyDrag is not null) ResetReparent(null);
            if (_batchView is null)
            {
                _inspectorPanel.Children.Clear();
                _inspectorPanel.Children.Add(EditorVisuals.Secondary($"Reading {_selection.Nodes.Count} selected nodes…"));
            }
        }
        CancelMarquee();
        _worker?.ShowSelection(_selection.Nodes, _selection.Generation);
        UpdateHierarchyActions();
    }

    private void OnHierarchySelected()
    {
        if (_syncingSelection) return;
        var nodes = _entities.SelectedItems!.OfType<HierarchyRow>().Select(row => row.Node).ToArray();
        ++_pickRequest;
        if (_selection.Set(nodes))
        {
            if (nodes.Length == 1)
            {
                _hierarchyAnchor = nodes[0];
                _hierarchyFocusNode = nodes[0];
            }
            RecordExplicitSelection();
            PublishSelection(scroll: false);
        }
        else
        {
            SyncHierarchySelection(scroll: false);
            _editLine.Text = $"Select up to {Atlantis.Gameplay.Authoring.RequireDocumentRevision.MaxWrites} nodes.";
        }
    }

    private void ToggleHierarchyRow(HierarchyRow row)
    {
        if (!_hierarchyProjection.Rows.Any(item => ReferenceEquals(item, row))) return;
        ++_pickRequest;
        if (_selection.Toggle(row.Node))
        {
            _hierarchyAnchor = row.Node;
            _hierarchyFocusNode = row.Node;
            RecordExplicitSelection();
            PublishSelection(scroll: false);
        }
        else _editLine.Text = $"Select up to {Atlantis.Gameplay.Authoring.RequireDocumentRevision.MaxWrites} nodes.";
    }

    private void ApplyHierarchyRangeResult(RangeSelectionResult result, bool scrollFocus)
    {
        if (result.Outcome == RangeSelectionOutcome.LimitReached)
        {
            _editLine.Text = $"Select up to {Atlantis.Gameplay.Authoring.RequireDocumentRevision.MaxWrites} nodes.";
            return;
        }
        if (result.Outcome == RangeSelectionOutcome.NotVisible) return;
        _hierarchyAnchor = result.Anchor;
        _hierarchyFocusNode = result.Focus;
        if (result.Outcome == RangeSelectionOutcome.Applied)
        {
            ++_pickRequest;
            if (_selection.Set(result.Nodes))
            {
                if (result.Nodes.Count == 1) RecordExplicitSelection();
                PublishSelection(scroll: false);
            }
        }
        if (scrollFocus && result.Focus is EntityGuid focusId &&
            _hierarchyProjection.Rows.FirstOrDefault(r => r.Node == focusId) is { } focusRow)
        {
            _entities.ScrollIntoView(focusRow);
            if (_entities.ContainerFromItem(focusRow) is ListBoxItem focusItem) focusItem.Focus();
        }
    }

    private void OnHierarchyKeyDown(object? sender, KeyEventArgs e)
    {
        if ((e.KeyModifiers & KeyModifiers.Control) != 0 && e.Key == Key.Space &&
            HierarchyResultButton(e.Source) is null && HierarchyItem(e.Source)?.DataContext is HierarchyRow row)
        {
            ToggleHierarchyRow(row);
            e.Handled = true;
        }
        else if ((e.KeyModifiers & KeyModifiers.Shift) != 0 && e.Key is Key.Up or Key.Down)
        {
            var displayed = _hierarchyProjection.Rows.Select(r => r.Node).ToArray();
            int delta = e.Key == Key.Up ? -1 : 1;
            var result = HierarchyRangeSelection.StepFocus(
                displayed, _selection.Nodes, _hierarchyAnchor, _hierarchyFocusNode, delta);
            ApplyHierarchyRangeResult(result, scrollFocus: true);
            e.Handled = true;
        }
    }

    private void SetupSceneObjectMenu()
    {
        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        void Add(params SceneObjectPreset[] presets)
        {
            if (flyout.Items.Count != 0) flyout.Items.Add(new Separator());
            foreach (SceneObjectPreset preset in presets)
            {
                var (icon, tint) = preset switch
                {
                    SceneObjectPreset.Camera => (EditorVisuals.Camera, EditorVisuals.TypeCamera),
                    SceneObjectPreset.DirectionalLight or SceneObjectPreset.PointLight or SceneObjectPreset.AreaLight or SceneObjectPreset.EmissiveCard => (EditorVisuals.Light, EditorVisuals.TypeLight),
                    SceneObjectPreset.Cube or SceneObjectPreset.Sphere or SceneObjectPreset.Plane => (EditorVisuals.Cube, EditorVisuals.TypeMesh),
                    _ => (EditorVisuals.Folder, EditorVisuals.TypeFolder),
                };
                var item = new MenuItem
                {
                    Header = SceneObjectPresets.Label(preset),
                    Icon = EditorVisuals.WorkspaceIcon(icon, tint, 14),
                };
                ToolTip.SetShowOnDisabled(item, true);
                item.Click += (_, _) => CreateSceneObject(preset);
                _createItems.Add(preset, item);
                flyout.Items.Add(item);
            }
        }
        Add(SceneObjectPreset.Empty, SceneObjectPreset.Camera, SceneObjectPreset.UnnamedRoot, SceneObjectPreset.EmptyChild);
        Add(SceneObjectPreset.DirectionalLight, SceneObjectPreset.PointLight, SceneObjectPreset.AreaLight, SceneObjectPreset.EmissiveCard);
        Add(SceneObjectPreset.Cube, SceneObjectPreset.Sphere, SceneObjectPreset.Plane);
        flyout.Opening += (_, _) => UpdateSceneObjectMenu();
        _create.Flyout = flyout;
        ToolTip.SetShowOnDisabled(_create, true);
    }

    private string? SceneObjectMenuUnavailable() => _worker is null || _referenceSessionFailed || !_reparentDocumentOpen
        ? "Open an authoring document."
        : _creatingObject ? "Creation is settling."
        : SyncOperations().ActiveSceneEditRefusal();

    private void UpdateSceneObjectMenu()
    {
        string? reason = SceneObjectMenuUnavailable();
        _create.IsEnabled = reason is null;
        ToolTip.SetTip(_create, reason);
        foreach (var (preset, item) in _createItems)
        {
            bool allowed = SceneObjectPresets.Available(preset, _canAddMeshToDocument, _selection.Nodes.Count) &&
                (preset != SceneObjectPreset.EmptyChild || (!_hierarchyFilter.Active && SelectedReparentRow() is not null));
            item.IsEnabled = reason is null && allowed;
            ToolTip.SetTip(item, item.IsEnabled ? null : reason ?? (preset switch
            {
                SceneObjectPreset.EmptyChild => _hierarchyFilter.Active ? FilteredStructureReason : "Select exactly one live Hierarchy row.",
                SceneObjectPreset.UnnamedRoot => "Clear the Hierarchy selection.",
                _ => "Open a hand-authored scene to use named presets."
            }));
        }
    }

    private void CreateSceneObject(SceneObjectPreset preset)
    {
        UpdateSceneObjectMenu();
        if (!_createItems[preset].IsEnabled || _worker is not { } worker) return;
        long request = _createRequest + 1, lifetime = _meshDocumentLifetime;
        ulong selection = _selection.Generation;
        HierarchyRow? parent = preset == SceneObjectPreset.EmptyChild ? SelectedReparentRow() : null;
        bool Current() => ReferenceEquals(_worker, worker) && request == _createRequest &&
            !_referenceSessionFailed && lifetime == worker.MeshDocumentLifetime;
        bool accepted = worker.CreateSceneObject(preset, parent, lifetime, selection, notice =>
        {
            if (Current()) _editLine.Text = notice;
        }, created =>
        {
            if (Current() && _selection.Generation == selection && _hierarchyRows.Any(row => row.Node == created))
                SetSelection(created, true);
        }, () =>
        {
            if (!Current()) return;
            _creatingObject = false;
            UpdateHierarchyActions();
        });
        if (accepted)
        {
            _createRequest = request;
            _creatingObject = true;
        }
        _editLine.Text = accepted ? $"Creating {SceneObjectPresets.Label(preset)}…" : "Create refused. Refresh and try again.";
        UpdateHierarchyActions();
    }

    private void UpdateHierarchyActions()
    {
        UpdateVisibilityActions();
        UpdateBatchRename();
        UpdateSavePrefab();
        if (GroupEditRefusal() is not null || _selection.Nodes.Count != 1 || _hierarchyFilter.Active)
        {
            _pendingPrefabSync?.Cancel();
            _pendingPrefabUpdate?.Cancel();
        }
        UpdateWorkspaceReset();
        UpdateViewportNavigationActions();
        UpdateHierarchyFilterStatus();
        UpdateSelectionHistoryControls();
        bool multiple = _selection.Nodes.Count > 1;
        _duplicate.Content = multiple ? "Duplicate subtrees" : "Duplicate subtree";
        string? reason = _worker is null || _referenceSessionFailed ? "Connect to an authoring session."
            : _hierarchyFilter.Active ? FilteredStructureReason
            : !_canAddMeshToDocument ? "Open a hand-authored scene to duplicate nodes."
            : _duplicating ? "A duplicate is settling."
            : HasActiveSingleGizmo || _groupGrab is not null ? "Finish the active Gizmo gesture."
            : multiple && _worker.DuplicateBatchAvailable != true ? "The open document does not support guarded duplicate."
            : _selection.Nodes.Count == 0 || _selection.Nodes.Any(node => !_hierarchyRows.Any(row => row.Node == node))
                ? "Select live nodes in the Hierarchy."
                : null;
        _duplicate.IsEnabled = reason is null;
        UpdateSceneObjectMenu();
        _destroy.Content = multiple ? "Destroy subtrees" : "Destroy subtree";
        string? destroyReason = DestroyUnavailableReason();
        _destroy.IsEnabled = destroyReason is null;
        bool gizmoTools = _allowGizmoPreview && _selection.Nodes.Count < 2;
        bool groupTools = _selection.Nodes.Count > 1 && !HasHiddenSelection() && _gizmoShown?.Group is { } group &&
            group.Selection == _selection.Generation;
        _gizmoMode.IsEnabled = _gizmoSnap.IsEnabled = gizmoTools || groupTools;
        _gizmoSpace.IsEnabled = gizmoTools;
        foreach (Control control in new Control[] { _gizmoMode, _gizmoSnap })
            ToolTip.SetTip(control, multiple && !groupTools ? HasHiddenSelection() ? HiddenBatchReason :
                "Group placement requires a current editable selection and guarded Transform support." : null);
        SyncGizmoSegments();
        ToolTip.SetTip(_duplicate, reason ?? "Duplicate (Ctrl+D)");
        bool canCapture = CanCaptureReparent(drag: false) && SelectedReparentRow() is not null;
        _pickUp.IsEnabled = canCapture;
        _toRoot.IsEnabled = canCapture && SelectedReparentRow()?.Parent is not null;
        _moveHere.IsEnabled = canCapture && _pickedUp is { } pickup && _selection.Node != pickup.Node;
        bool canReorder = _worker?.SiblingOrderAvailable == true && _canAddMeshToDocument && canCapture &&
            _pickedUp is null && _hierarchyDrag is null;
        _moveUp.IsEnabled = canReorder && DisplayedSibling(SiblingDirection.Up) is not null;
        _moveDown.IsEnabled = canReorder && DisplayedSibling(SiblingDirection.Down) is not null;
        foreach (Button button in new[] { _destroy, _pickUp, _moveHere, _toRoot, _moveUp, _moveDown }.Concat(_inspectorStructureButtons))
        {
            if (_inspectorStructureButtons.Contains(button)) button.IsEnabled = !_hierarchyFilter.Active;
            ToolTip.SetTip(button, ReferenceEquals(button, _destroy)
                ? (destroyReason ?? (multiple ? "Destroy subtrees (Delete)" : "Destroy subtree (Delete)"))
                : _hierarchyFilter.Active ? FilteredStructureReason : null);
        }
        foreach (Action update in _batchButtons) update();
        _hiddenBatchStatus.IsVisible = multiple && HasHiddenSelection();
    }

    private HierarchyRow? DisplayedSibling(SiblingDirection direction)
    {
        if (SelectedReparentRow() is not { } row) return null;
        var siblings = _hierarchyRows.Where(r => r.Parent == row.Parent).ToList();
        int index = siblings.FindIndex(candidate => ReferenceEquals(candidate, row));
        int adjacent = index + (direction == SiblingDirection.Up ? -1 : 1);
        return index >= 0 && adjacent >= 0 && adjacent < siblings.Count ? siblings[adjacent] : null;
    }

    private void MoveSelectedSibling(SiblingDirection direction)
    {
        Button button = direction == SiblingDirection.Up ? _moveUp : _moveDown;
        if (!button.IsEnabled || _worker is not { } worker || SelectedReparentRow() is not { } row ||
            DisplayedSibling(direction) is not { } sibling) return;
        long lifetime = _meshDocumentLifetime;
        _siblingMovePending = worker.MoveSibling(row, sibling, direction, lifetime, notice =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed || lifetime != worker.MeshDocumentLifetime) return;
            _siblingMovePending = false;
            ShowReparentState(notice);
            UpdateHierarchyActions();
        });
        ShowReparentState(_siblingMovePending ? "Moving sibling…" : "Sibling swap refused. Refresh before retrying.");
        UpdateHierarchyActions();
    }

    private void ShowDuplicateState(string notice)
    {
        _duplicateState.Text = notice;
        _duplicateState.IsVisible = notice.Length > 0;
    }

    private string? PrefabRegistrationRefusal() => !_options.AllowPrefabRegistration
        ? "Launch the Editor with --allow-prefab-registration to register a Prefab."
        : _documentState.State?.Provenance != Atlantis.Gameplay.Authoring.Provenance.HandAuthored ||
          _referenceSessionFailed || _worker is null
            ? "Open an editable hand-authored scene."
        : _hierarchyFilter.Active || _selection.Nodes.Count != 1 || SelectedReparentRow() is null
            ? "Select one visible subtree with the Hierarchy filter cleared."
        : GroupEditRefusal();

    private void UpdateSavePrefab()
    {
        string? refusal = PrefabRegistrationRefusal();
        _savePrefab.IsEnabled = !_savingPrefab && refusal is null && Codec.ValidSaveAsName(_prefabName.Text);
        ToolTip.SetTip(_savePrefab, refusal ?? "Use lowercase letters, numbers or underscores, starting with a letter.");
    }

    private void SaveSelectedPrefab()
    {
        if (_savingPrefab || PrefabRegistrationRefusal() is not null || _worker is not { } worker ||
            SelectedReparentRow() is not { } row || _documentState.State is not { } document ||
            _prefabName.Text is not string name || !Codec.ValidSaveAsName(name)) return;
        _savingPrefab = true;
        UpdateSavePrefab();
        long lifetime = _meshDocumentLifetime;
        ShowDuplicateState("Registering Prefab…");
        worker.SavePrefab(name, row, document.Token, lifetime, _selection.Generation, notice =>
        {
            if (!ReferenceEquals(worker, _worker)) return;
            _savingPrefab = false;
            ShowDuplicateState(notice);
            UpdateSavePrefab();
        });
    }

    private void DuplicateSelectedSubtree()
    {
        if (!_duplicate.IsEnabled || _worker is not { } worker) return;
        if (_selection.Nodes.Count > 1)
        {
            DuplicateSelectedSubtrees(worker);
            return;
        }
        if (SelectedReparentRow() is not { } sourceRow) return;
        EntityGuid source = sourceRow.Node;
        long request = ++_duplicateRequest;
        long lifetime = _meshDocumentLifetime;
        ulong selection = _selection.Generation;
        _duplicating = true;
        ShowDuplicateState("Duplicating subtree…");
        UpdateHierarchyActions();
        worker.DuplicateSubtree(source, lifetime, (node, notice) =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed || request != _duplicateRequest ||
                lifetime != worker.MeshDocumentLifetime) return;
            _duplicating = false;
            ShowDuplicateState(notice);
            if (_selection.Generation == selection && node is EntityGuid created &&
                _hierarchyRows.Any(row => row.Node == created))
                SetSelection(created, true);
            UpdateHierarchyActions();
        }, sourceRow);
    }

    private void DuplicateSelectedSubtrees(EditorWorker worker)
    {
        long request = ++_duplicateRequest;
        long lifetime = _meshDocumentLifetime;
        ulong selection = _selection.Generation;
        ulong pick = _pickRequest;
        var rows = _hierarchyRows.Where(row => _selection.Nodes.Contains(row.Node)).ToArray();
        _duplicating = worker.DuplicateSubtrees(rows, lifetime, selection, (roots, notice) =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed || request != _duplicateRequest ||
                lifetime != worker.MeshDocumentLifetime) return;
            _duplicating = false;
            ShowDuplicateState(notice);
            if (roots is not null && _selection.Generation == selection && _pickRequest == pick)
            {
                ++_pickRequest;
                _selection.Set(roots);
                PublishSelection(scroll: true);
            }
            UpdateHierarchyActions();
        });
        ShowDuplicateState(_duplicating ? "Duplicating subtrees…" : "Duplicate refused. Refresh the selection and retry.");
        UpdateHierarchyActions();
    }

    private HierarchyRow[]? SelectedDestroyRows()
    {
        if (_worker is null || _referenceSessionFailed || !_reparentDocumentOpen ||
            _hierarchyFilter.Active || _selection.Nodes.Count == 0 || HasHiddenSelection() ||
            HasActiveSingleGizmo || _groupGrab is not null || _hierarchyDrag is not null ||
            _duplicating || _reparentPending || _siblingMovePending)
            return null;
        var rows = _hierarchyRows.Where(row => _selection.Nodes.Contains(row.Node)).ToArray();
        return rows.Length == _selection.Nodes.Count ? rows : null;
    }

    private string? DestroyUnavailableReason() => _worker is null || _referenceSessionFailed || !_reparentDocumentOpen
        ? "Connect to an authoring session."
        : _hierarchyFilter.Active ? FilteredStructureReason
        : _duplicating || _reparentPending || _siblingMovePending ? "Finish the current scene edit first."
        : HasActiveSingleGizmo || _groupGrab is not null || _hierarchyDrag is not null ? "Finish the active gesture first."
        : _selection.Nodes.Count == 0 || HasHiddenSelection() ||
          _selection.Nodes.Any(node => !_hierarchyRows.Any(row => row.Node == node))
            ? "Select live visible nodes in the Hierarchy."
            : null;

    private bool DestroySelectedSubtrees()
    {
        if (!_destroy.IsEffectivelyEnabled || _worker is not { } worker || SelectedDestroyRows() is not { } rows)
            return false;
        worker.DestroySubtrees(rows);
        return true;
    }

    private bool CanCaptureReparent(bool drag) =>
        !_hierarchyFilter.Active && _worker is not null && !_referenceSessionFailed && _reparentDocumentOpen && _selection.Nodes.Count == 1 &&
        (!drag || _canAddMeshToDocument) && !_reparentPending && !_siblingMovePending && !HasActiveSingleGizmo;

    private HierarchyRow? SelectedReparentRow() =>
        _entities.SelectedItem is HierarchyRow row && row.Node == _selection.Node ? row : null;

    private ReparentSource? CaptureSelectedReparent()
    {
        if (!CanCaptureReparent(drag: false) || SelectedReparentRow() is not { } row) return null;
        _pickedUp = null;
        return _worker?.CaptureReparent(row, _meshDocumentLifetime);
    }

    private static ListBoxItem? HierarchyItem(object? source) =>
        source is ListBoxItem item ? item : (source as Visual)?.FindAncestorOfType<ListBoxItem>();

    private static bool IsHierarchyFoldButton(object? source) =>
        (source as Button ?? (source as Visual)?.FindAncestorOfType<Button>())?.Classes.Contains("hierarchy-fold-toggle") == true;

    private void OnHierarchyPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _hierarchyPress = null;
        var props = e.GetCurrentPoint(_entities).Properties;
        if (props.IsRightButtonPressed)
        {
            if (HierarchyResultButton(e.Source) is not null || IsHierarchyFoldButton(e.Source)) return;
            if (PlaytestActive || _leaveInProgress || _recoveryDecision ||
                _hierarchyDrag is not null || _assetDrag is not null)
                return;
            if (HierarchyItem(e.Source) is { DataContext: HierarchyRow rightRow } rightItem)
            {
                if (!_selection.Nodes.Contains(rightRow.Node))
                    ApplySelection(rightRow.Node, scroll: false, explicitVisit: true);
                rightItem.Focus();
                ShowHierarchyContextMenu(rightItem, rightRow);
            }
            else
            {
                ShowHierarchyContextMenu(_entities, null);
            }
            e.Handled = true;
            return;
        }
        if (!props.IsLeftButtonPressed ||
            HierarchyItem(e.Source) is not { DataContext: HierarchyRow row } item) return;
        if (HierarchyResultButton(e.Source) is not null || IsHierarchyFoldButton(e.Source)) return;
        if ((e.KeyModifiers & KeyModifiers.Shift) != 0)
        {
            bool additive = (e.KeyModifiers & KeyModifiers.Control) != 0;
            var displayed = _hierarchyProjection.Rows.Select(r => r.Node).ToArray();
            var result = HierarchyRangeSelection.ApplyRange(displayed, _selection.Nodes, _hierarchyAnchor, row.Node, additive);
            ApplyHierarchyRangeResult(result, scrollFocus: false);
        }
        else if ((e.KeyModifiers & KeyModifiers.Control) != 0)
        {
            ToggleHierarchyRow(row);
        }
        else
        {
            ApplySelection(row.Node, scroll: false, explicitVisit: true);
            if (e.ClickCount == 2 && (e.KeyModifiers & KeyModifiers.Alt) == 0)
            {
                if (!PlaytestActive && !_leaveInProgress && !_recoveryDecision && _focusSelection.IsEffectivelyEnabled)
                    NavigateViewport(_selection.Nodes);
            }
            else if (e.ClickCount == 1 && CanCaptureReparent(drag: true))
            {
                _hierarchyPress = (row, e, e.GetPosition(_entities));
            }
        }
        item.Focus();
        e.Handled = true;
    }

    private async void OnHierarchyPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_hierarchyPress is not { } press) return;
        if (e.Pointer != press.Event.Pointer || !e.GetCurrentPoint(_entities).Properties.IsLeftButtonPressed)
        {
            _hierarchyPress = null;
            return;
        }
        var displacement = e.GetPosition(_entities) - press.Position;
        if (Math.Max(Math.Abs(displacement.X), Math.Abs(displacement.Y)) < 5) return;
        _hierarchyPress = null;
        if (!CanCaptureReparent(drag: true) || !Equals(SelectedReparentRow(), press.Row) || _worker is not { } worker ||
            worker.CaptureReparent(press.Row, _meshDocumentLifetime) is not { } source) return;

        _pickedUp = null;
        string token = Guid.NewGuid().ToString("N");
        _hierarchyDropPointer = null;
        _hierarchyDrag = (source, token, worker.SiblingMoveSupported);
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(ReparentDragFormat, token));
        try
        {
            await DragDrop.DoDragDropAsync(press.Event, data, DragDropEffects.Move);
        }
        finally
        {
            worker.CancelReparent(source);
            if (_hierarchyDrag?.Source == source)
            {
                _hierarchyDrag = null;
                _hierarchyDropPointer = null;
                ClearHierarchyDropFeedback();
                UpdateHierarchyActions();
            }
        }
    }

    private (ListBoxItem Item, HierarchyRow Row, SiblingPlacement? Placement)? HierarchyDropTarget(DragEventArgs e)
    {
        if (_hierarchyDrag is not { } drag || !CanCaptureReparent(drag: true) ||
            _worker is not { } worker || drag.Source.Lifetime != worker.MeshDocumentLifetime ||
            drag.Relative != worker.SiblingMoveSupported ||
            e.DataTransfer.TryGetValue(ReparentDragFormat) != drag.Token ||
            HierarchyItem(e.Source) is not { DataContext: HierarchyRow target } item ||
            !_hierarchyRows.Any(row => row.Node == drag.Source.Node))
            return null;

        double height = item.Bounds.Height;
        double pointer = e.GetPosition(item).Y;
        if (drag.Relative && height > 0 && (pointer < height / 4 || pointer >= 3 * height / 4))
        {
            SiblingPlacement placement = pointer < height / 4 ? SiblingPlacement.Before : SiblingPlacement.After;
            if (!worker.SiblingOrderAvailable || target.Node == drag.Source.Node || target.Parent != drag.Source.Parent)
                return null;
            var interval = DisplayedDropInterval(drag.Source, target);
            bool noChange = interval.Count == 2 && (interval[0].Node == drag.Source.Node) == (placement == SiblingPlacement.Before);
            return interval.Count < 2 || noChange ? null : (item, target, placement);
        }

        if (target.Node == drag.Source.Parent) return null;
        for (HierarchyRow? current = target; current is not null;)
        {
            if (current.Node == drag.Source.Node) return null;
            current = current.Parent is EntityGuid parent ? _hierarchyRows.FirstOrDefault(row => row.Node == parent) : null;
        }
        return (item, target, null);
    }

    private IReadOnlyList<HierarchyRow> DisplayedDropInterval(ReparentSource source, HierarchyRow anchor)
    {
        var siblings = _hierarchyRows.Where(row => row.Parent == source.Parent).ToList();
        int from = siblings.FindIndex(row => row.Node == source.Node);
        int to = siblings.FindIndex(row => ReferenceEquals(row, anchor));
        return from < 0 || to < 0 ? Array.Empty<HierarchyRow>() :
            siblings.GetRange(Math.Min(from, to), Math.Abs(from - to) + 1);
    }

    private void ClearHierarchyDropFeedback()
    {
        _advertisedHierarchyDrop = null;
        _hierarchyDropLine.IsVisible = false;
        _hierarchyDropLabel.IsVisible = false;
        HighlightReparentTarget(null);
    }

    private void ShowHierarchyInsertion(ListBoxItem item, HierarchyRow anchor, SiblingPlacement placement)
    {
        ListBoxItem? endpoint = item;
        if (placement == SiblingPlacement.After)
        {
            int index = _hierarchyRows.ToList().FindIndex(row => ReferenceEquals(row, anchor));
            if (index >= 0)
            {
                while (index + 1 < _hierarchyRows.Count && _hierarchyRows[index + 1].Depth > anchor.Depth) ++index;
                endpoint = _entities.GetVisualDescendants().OfType<ListBoxItem>()
                    .FirstOrDefault(row => ReferenceEquals(row.DataContext, _hierarchyRows[index]));
            }
        }
        double y = placement == SiblingPlacement.Before ? 0 : endpoint?.Bounds.Height ?? 0;
        var point = endpoint?.TranslatePoint(new Point(0, y), _hierarchyDropFeedback);
        if (point is { } screen && screen.Y >= 1 && screen.Y < _hierarchyDropFeedback.Bounds.Height)
        {
            _hierarchyDropLine.Width = Math.Max(0, item.Bounds.Width - 8);
            Canvas.SetLeft(_hierarchyDropLine, screen.X + 4);
            Canvas.SetTop(_hierarchyDropLine, screen.Y - 1);
            _hierarchyDropLine.IsVisible = true;
            return;
        }
        _hierarchyDropLabel.Child = EditorVisuals.Ellipsis($"{placement} {anchor.Label}");
        _hierarchyDropLabel.MaxWidth = _hierarchyDropFeedback.Bounds.Width;
        Canvas.SetLeft(_hierarchyDropLabel, 4);
        Canvas.SetTop(_hierarchyDropLabel, 2);
        _hierarchyDropLabel.IsVisible = true;
    }

    private void HighlightReparentTarget(ListBoxItem? item)
    {
        if (ReferenceEquals(_reparentTargetRow, item)) return;
        _reparentTargetRow?.ClearValue(TemplatedControl.BackgroundProperty);
        _reparentTargetRow?.ClearValue(TemplatedControl.BorderBrushProperty);
        _reparentTargetRow?.ClearValue(TemplatedControl.BorderThicknessProperty);
        _reparentTargetRow = item;
        if (item is null) return;
        item.Background = EditorVisuals.Selected;
        item.BorderBrush = EditorVisuals.Focus;
        item.BorderThickness = new Thickness(1);
    }

    private bool IsAdvertisedHierarchyDrop(HierarchyRow row, SiblingPlacement? placement) =>
        _advertisedHierarchyDrop is { } advertised && advertised.Placement == placement &&
        _worker?.SameHierarchyIncarnation(advertised.Row, row) == true;

    private void OnHierarchyDragOver(object? sender, DragEventArgs e)
    {
        var target = HierarchyDropTarget(e);
        Point pointer = e.GetPosition(_entities);
        // The native drag loop can send a final DragOver at release even when the pointer stayed still.
        // After a row refresh, require pointer movement before advertising the changed target.
        if (_hierarchyDrag is { Relative: true } && _hierarchyDropPointer == pointer &&
            target is { } stationary && !IsAdvertisedHierarchyDrop(stationary.Row, stationary.Placement))
            target = null;
        _hierarchyDropPointer = pointer;
        ClearHierarchyDropFeedback();
        if (target is { } drop)
        {
            _advertisedHierarchyDrop = (drop.Row, drop.Placement);
            if (drop.Placement is SiblingPlacement placement) ShowHierarchyInsertion(drop.Item, drop.Row, placement);
            else HighlightReparentTarget(drop.Item);
        }
        e.DragEffects = target is null ? DragDropEffects.None : DragDropEffects.Move;
        e.Handled = true;
    }

    private void OnHierarchyDrop(object? sender, DragEventArgs e)
    {
        bool submitted = false;
        if (HierarchyDropTarget(e) is { } target && IsAdvertisedHierarchyDrop(target.Row, target.Placement) &&
            _hierarchyDrag is { } drag && _worker is { } worker)
        {
            if (target.Placement is SiblingPlacement placement)
            {
                _siblingMovePending = worker.MoveSiblingRelative(drag.Source, target.Row,
                    DisplayedDropInterval(drag.Source, target.Row), placement, notice =>
                    {
                        if (!ReferenceEquals(_worker, worker) || drag.Source.Lifetime != worker.MeshDocumentLifetime) return;
                        _siblingMovePending = false;
                        ShowReparentState(notice);
                        UpdateHierarchyActions();
                    });
                submitted = _siblingMovePending;
                if (submitted) UpdateHierarchyActions();
            }
            else submitted = SubmitReparent(drag.Source, target.Row, drag: true);
        }
        ClearHierarchyDropFeedback();
        e.DragEffects = submitted ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void ShowReparentState(string notice)
    {
        _reparentState.Text = notice;
        _reparentState.IsVisible = notice.Length > 0;
    }

    private void ResetReparent(string? notice)
    {
        _siblingMovePending = false;
        if ((_pickedUp ?? _hierarchyDrag?.Source) is { } source) _worker?.CancelReparent(source);
        ++_reparentRequest;
        _reparentPending = false;
        _pickedUp = null;
        _hierarchyPress = null;
        _hierarchyDrag = null;
        _hierarchyDropPointer = null;
        ClearHierarchyDropFeedback();
        if (notice is not null) ShowReparentState(notice);
    }

    private bool SubmitReparent(ReparentSource source, HierarchyRow? target, bool drag)
    {
        if (_worker is not { } worker || !CanCaptureReparent(drag)) return false;
        long request = ++_reparentRequest;
        ulong selection = _selection.Generation;
        _reparentPending = worker.Reparent(source, target, drag, (verified, notice) =>
        {
            if (!ReferenceEquals(_worker, worker) || request != _reparentRequest ||
                source.Lifetime != worker.MeshDocumentLifetime) return;
            _reparentPending = false;
            ShowReparentState(notice);
            if (verified && drag && _selection.Generation == selection && _hierarchyRows.Any(row => row.Node == source.Node))
                SetSelection(source.Node, true);
            UpdateHierarchyActions();
        });
        if (!_reparentPending) worker.CancelReparent(source);
        ShowReparentState(_reparentPending ? "Moving subtree…" : "Reparent refused: the document, source or gesture changed.");
        UpdateHierarchyActions();
        return _reparentPending;
    }

    // Plan 0068 M3 (Spec 0068 R4): one typed editor per field -- a text box committed on Enter or loss of focus (one
    // transaction each), a combo box for an enum, a clear button for an optional field, a note for a read-only one --
    // and Add / Remove component. The panel is not rebuilt under a field being typed in: the snapshot waits.
    private Control BuildHierarchyFilters()
    {
        _hierarchySearch.Classes.Add("workspace-search-inner");
        AutomationProperties.SetName(_hierarchySearch, "Search by name");
        AutomationProperties.SetName(_clearHierarchyFilter, "Clear filters");
        ToolTip.SetTip(_clearHierarchyFilter, "Clear filters");
        AutomationProperties.SetName(_hierarchyComponent, "Filter by component");
        AutomationProperties.SetName(_hierarchyLight, "Filter by light type");
        _hierarchyComponent.ItemTemplate = new FuncDataTemplate<HierarchyComponent>((item, _) =>
        {
            var label = EditorVisuals.Ellipsis(item?.Label ?? "");
            ToolTip.SetTip(label, item?.Label);
            return label;
        });
        _hierarchyComponent.ItemsSource = new[] { AllHierarchyComponents };
        _hierarchyComponent.SelectedIndex = 0;
        _hierarchySearch.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBox.TextProperty) ApplyHierarchyFilters();
        };
        _hierarchyComponent.SelectionChanged += (_, _) => ApplyHierarchyFilters();
        _hierarchyLight.ItemsSource = new LightFilterChoice[]
        {
            new(null, "Light filter off"), new(HierarchyLightKind.All, "All lights"),
            new(HierarchyLightKind.Directional, "Directional lights"), new(HierarchyLightKind.Point, "Point lights"),
            new(HierarchyLightKind.Area, "Area lights")
        };
        _hierarchyLight.SelectedIndex = 0;
        _hierarchyLight.SelectionChanged += (_, _) => ApplyHierarchyFilters();
        _selectMatchingLights.Click += (_, _) => SelectMatchingLights();
        _hierarchyLightNote.TextWrapping = TextWrapping.Wrap;
        _clearHierarchyFilter.Click += (_, _) =>
        {
            ClearHierarchyFilters();
            _hierarchySearch.Focus();
        };
        _locateHierarchySelection.Click += (_, _) =>
        {
            CloseWorkspaceMenus();
            LocateHierarchySelection();
        };
        _hierarchyFilterStatus.TextWrapping = TextWrapping.Wrap;
        _hierarchyFilterStatus.Margin = new Thickness(8, 0, 8, 4);
        _hiddenBatchStatus.TextWrapping = TextWrapping.Wrap;
        foreach (Control control in new Control[] { _gizmoMode, _gizmoSnap, _destroy, _pickUp, _moveHere, _toRoot, _moveUp, _moveDown })
            ToolTip.SetShowOnDisabled(control, true);

        var filterPanel = EditorVisuals.Stack(6,
            EditorVisuals.Secondary("Component"), _hierarchyComponent,
            EditorVisuals.Secondary("Lights"), _hierarchyLight,
            _selectMatchingLights, _hierarchyLightNote,
            EditorVisuals.Columns("*,Auto", _locateHierarchySelection, _clearHierarchyFilter));
        filterPanel.MinWidth = 236;
        filterPanel.MaxWidth = 260;
        _locateHierarchySelection.HorizontalAlignment = HorizontalAlignment.Stretch;
        _locateHierarchySelection.Margin = new Thickness(0, 0, 6, 0);

        var filterPopup = new Flyout { Content = filterPanel, Placement = PlacementMode.BottomEdgeAlignedRight };
        _hierarchyFilterDot.HorizontalAlignment = HorizontalAlignment.Right;
        _hierarchyFilterDot.VerticalAlignment = VerticalAlignment.Top;
        _hierarchyFilterDot.Margin = new Thickness(0, 2, 2, 0);
        _hierarchyFilterDot.IsVisible = false;
        var filterIconGrid = new Grid
        {
            Width = 20, Height = 20,
            Children = { EditorVisuals.WorkspaceIcon(EditorVisuals.Filter, null, 14), _hierarchyFilterDot },
        };
        _hierarchyFilterButton = new Button
        {
            Content = filterIconGrid,
            Flyout = filterPopup,
            MinHeight = 24, MinWidth = 24, Width = 24, Height = 24,
            Padding = new Thickness(0),
        };
        _hierarchyFilterButton.Classes.Add("workspace-command");
        AutomationProperties.SetName(_hierarchyFilterButton, "Filters");
        ToolTip.SetTip(_hierarchyFilterButton, "Filters");
        _workspaceMenus.Add((_hierarchyFilterButton, filterPopup));
        WireWorkspaceMenu(_hierarchyFilterButton, filterPopup, filterPanel);

        var searchClearBtn = new Button
        {
            Focusable = false,
            Width = 20, Height = 20, MinWidth = 20, MinHeight = 20,
            Padding = new Thickness(0),
            Content = EditorVisuals.WorkspaceIcon(EditorVisuals.Clear, EditorVisuals.Subtle, 11),
            IsVisible = !string.IsNullOrEmpty(_hierarchySearch.Text),
        };
        searchClearBtn.Classes.Add("workspace-command");
        AutomationProperties.SetName(searchClearBtn, "Clear hierarchy search");
        ToolTip.SetTip(searchClearBtn, "Clear search");
        searchClearBtn.Click += (_, _) => { _hierarchySearch.Text = ""; _hierarchySearch.Focus(); };
        _hierarchySearch.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBox.TextProperty)
                searchClearBtn.IsVisible = !string.IsNullOrEmpty(_hierarchySearch.Text);
        };
        var searchIcon = EditorVisuals.WorkspaceIcon(EditorVisuals.Search, EditorVisuals.Subtle, 14);
        searchIcon.Margin = new Thickness(0, 0, 4, 0);
        var searchShell = new Border
        {
            Height = 30,
            Margin = new Thickness(8, 8, 8, 6),
            Padding = new Thickness(8, 0, 3, 0),
            Background = EditorVisuals.Inset,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Child = EditorVisuals.Columns("Auto,*,Auto,Auto", searchIcon, _hierarchySearch, searchClearBtn, _hierarchyFilterButton),
        };
        _hierarchySearch.GotFocus += (_, _) => searchShell.BorderBrush = EditorVisuals.AccentFill;
        _hierarchySearch.LostFocus += (_, _) => searchShell.BorderBrush = EditorVisuals.Line;
        UpdateHierarchyFilterStatus();
        return EditorVisuals.Stack(0, searchShell, _hierarchyChips, _hierarchyFilterStatus, _selectionHistoryStatus);
    }

    private bool HasHiddenSelection() =>
        _hierarchyFilter.Active && _selection.Nodes.Any(node => !_hierarchyProjection.Visible(node));

    private Border MakeFilterChip(string label, string removeName, Action onRemove)
    {
        var remove = new Button
        {
            Content = "×",
            MinHeight = 16, MinWidth = 16, Width = 16, Height = 16,
            Padding = new Thickness(0),
            FontSize = 11,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = EditorVisuals.Accent,
            CornerRadius = new CornerRadius(8),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
        };
        AutomationProperties.SetName(remove, removeName);
        ToolTip.SetTip(remove, removeName);
        remove.Click += (_, _) => onRemove();
        var text = new TextBlock
        {
            Text = label, FontSize = 11.5, Foreground = EditorVisuals.Accent,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 140, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        return new Border
        {
            Height = 22,
            Background = EditorVisuals.AccentSoft,
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(8, 0, 4, 0),
            Margin = new Thickness(0, 0, 6, 4),
            Child = WorkspaceRow(text, remove),
        };
    }

    private void RebuildHierarchyChips()
    {
        _hierarchyChips.Children.Clear();
        if (_hierarchyFilter.Name.Length > 0)
            _hierarchyChips.Children.Add(MakeFilterChip($"Name: {_hierarchyFilter.Name}", "Remove name filter",
                () => _hierarchySearch.Text = ""));
        if (_hierarchyFilter.Component is not null && _hierarchyComponent.SelectedItem is HierarchyComponent comp)
            _hierarchyChips.Children.Add(MakeFilterChip(comp.Label, "Remove component filter",
                () => _hierarchyComponent.SelectedIndex = 0));
        if (_hierarchyFilter.Light is not null && _hierarchyLight.SelectedItem is LightFilterChoice light)
            _hierarchyChips.Children.Add(MakeFilterChip(light.Label, "Remove light filter",
                () => _hierarchyLight.SelectedIndex = 0));
        bool any = _hierarchyChips.Children.Count > 0;
        _hierarchyChips.IsVisible = any;
        _hierarchyFilterDot.IsVisible = _hierarchyFilter.Component is not null || _hierarchyFilter.Light is not null;
        _hierarchyFilterButton?.Classes.Set("workspace-toggle-active", _hierarchyFilterDot.IsVisible);
    }

    private void UpdateHierarchyFilterStatus()
    {
        int total = _selection.Nodes.Count;
        int hidden = _hierarchyFilter.Active ? _selection.Nodes.Count(node => !_hierarchyProjection.Visible(node)) : 0;
        bool filteringLights = _hierarchyFilter.Light is not null;
        bool incompleteLights = filteringLights && (!_hierarchyHasLightMetadata || !_hierarchyProjection.LightKindsComplete);
        string selText = (total == 0 ? "No selection" : $"{total} selected") + (hidden > 0 ? $" · {hidden} hidden" : "");
        int rowCount = _hierarchyRows.Count;
        _hierarchyHeaderCount.Text = total > 1 ? $"{total} sel" : rowCount.ToString(CultureInfo.InvariantCulture);
        ToolTip.SetTip(_hierarchyHeaderCount, selText);
        if (_hierarchyHeader is not null) AutomationProperties.SetName(_hierarchyHeader, "Hierarchy, " + selText);
        _hierarchyFilterStatus.Text = selText;
        if (_hierarchyFilter.Active)
        {
            string matches = incompleteLights ? $"Light types incomplete · {_hierarchyProjection.MatchCount} known matches" :
                _hierarchyProjection.MatchCount switch
            {
                0 => "No matching nodes",
                1 => "1 match",
                _ => $"{_hierarchyProjection.MatchCount} matches"
            };
            _hierarchyFilterStatus.Text = matches + " · " + _hierarchyFilterStatus.Text;
        }
        if (_hierarchyRevealFeedback is { } feedback)
            _hierarchyFilterStatus.Text += "\n" + feedback;
        _hierarchyFilterStatus.IsVisible = _hierarchyFilter.Active || _hierarchyRevealFeedback is not null || hidden > 0;
        RebuildHierarchyChips();
        _clearHierarchyFilter.IsEnabled = _hierarchyFilter.Active || !string.IsNullOrEmpty(_hierarchySearch.Text);
        _locateHierarchySelection.IsEnabled = !_referenceSessionFailed &&
            _hierarchyRows.Any(row => _selection.Nodes.Contains(row.Node));
        _selectMatchingLights.IsVisible = _hierarchyLightNote.IsVisible = filteringLights;
        _selectMatchingLights.IsEnabled = filteringLights && !_referenceSessionFailed && _worker is not null &&
            (incompleteLights || _hierarchyProjection.MatchingLights.Count > 0);
    }

    private string? LightSelectionRefusal() => GroupEditRefusal() ??
        (_leaveArmed || _recoveryDecision || _alignmentId is not null || _pickedUp is not null
            ? "Finish the current action first." : null);

    private void SelectMatchingLights()
    {
        if (!_selectMatchingLights.IsEnabled || _worker is not { } worker) return;
        if (LightSelectionRefusal() is { } protectedAction)
        {
            _hierarchyFilterStatus.Text = protectedAction;
            return;
        }

        var filter = _hierarchyFilter;
        var matches = _hierarchyProjection.MatchingLights;
        if (matches.Count > Doc.RequireDocumentRevision.MaxWrites)
        {
            _hierarchyFilterStatus.Text = $"Select up to {Doc.RequireDocumentRevision.MaxWrites} lights. Narrow the filter and try again.";
            return;
        }
        ulong selection = _selection.Generation;
        long request = ++_lightSelectionRequest;
        worker.SelectMatchingLights(filter, matches, selection, (current, notice) =>
        {
            if (_shuttingDown || !ReferenceEquals(_worker, worker) || request != _lightSelectionRequest) return;
            if (!current || !ReferenceEquals(filter, _hierarchyFilter) || selection != _selection.Generation ||
                LightSelectionRefusal() is not null || !_hierarchyProjection.SameMatchingLights(matches))
            {
                _hierarchyFilterStatus.Text = notice.Length > 0 ? notice :
                    "The matches, selection or active edit changed. Review the matches and try again.";
                return;
            }
            if (!_selection.Set(matches.Select(row => row.Node).ToArray())) return;
            ++_pickRequest;
            PublishSelection(scroll: false);
        });
    }

    private void AddInspectorStructureButton(Button button)
    {
        _inspectorStructureButtons.Add(button);
        button.IsEnabled = !_hierarchyFilter.Active;
        ToolTip.SetShowOnDisabled(button, true);
        ToolTip.SetTip(button, _hierarchyFilter.Active ? FilteredStructureReason : null);
    }

    private ScrollViewer? HierarchyScroll() => _entities.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    private HierarchyScrollAnchor? CurrentHierarchyAnchor()
    {
        if (HierarchyScroll() is not { } scroll) return null;
        var top = _entities.GetVisualDescendants().OfType<ListBoxItem>()
            .Where(item => item.DataContext is HierarchyRow)
            .Select(item => (Row: (HierarchyRow)item.DataContext!, Y: item.TranslatePoint(default, scroll)?.Y, item.Bounds.Height))
            .Where(item => item.Y is double y && y + item.Height > 0 && y < scroll.Viewport.Height)
            .OrderBy(item => item.Y).FirstOrDefault().Row;
        return top is null ? null : new HierarchyScrollAnchor(_hierarchyProjection.Rows, top);
    }

    private void ToggleHierarchyFold(EntityGuid node)
    {
        _hierarchyFold.Toggle(node);
        ProjectHierarchy();
    }

    private void CollapseAllHierarchy()
    {
        _hierarchyFold.CollapseAll(_hierarchyRows);
        ProjectHierarchy();
    }

    private void ExpandAllHierarchy()
    {
        _hierarchyFold.ExpandAll();
        ProjectHierarchy();
    }

    private void ProjectHierarchy(HierarchyScrollAnchor? anchor = null, HierarchyRow? reveal = null)
    {
        long intent = ++_hierarchyScrollIntent;
        _hierarchyProjection = _hierarchyFilter.Project(_hierarchyRows);
        _hierarchyBranches = _hierarchyProjection.Rows.Select(row => row.Parent).OfType<EntityGuid>().ToHashSet();
        _hierarchyPathRows = _hierarchyRows.ToDictionary(row => row.Node);
        _hierarchyFold.Prune(_hierarchyRows);
        if (reveal is not null) _hierarchyFold.ExpandAncestors(reveal.Node, _hierarchyPathRows);
        var displayedRows = _hierarchyFold.Apply(_hierarchyProjection.Rows, _hierarchyFilter.Active);
        RefreshInspectorParentPath();
        _syncingSelection = true;
        try
        {
            _entities.ItemsSource = displayedRows;
            SyncHierarchySelection(scroll: false);
        }
        finally { _syncingSelection = false; }
        if (HasHiddenSelection() && _groupGrab is not null) CancelGroupGesture();
        UpdateHierarchyActions();
        HierarchyRow? target = reveal ?? anchor?.Restore(displayedRows);
        if (target is not null) ScheduleHierarchyScroll(target, intent, reveal is not null);
    }

    private void ScheduleHierarchyScroll(HierarchyRow target, long intent, bool focus,
        Func<bool>? stillCurrent = null, Action<ListBoxItem>? onRealized = null)
    {
        ulong selection = _selection.Generation;
        // Layout can realize a different set of rows after changing ItemsSource.
        Dispatcher.UIThread.Post(() =>
        {
            if (intent != _hierarchyScrollIntent || (focus && selection != _selection.Generation) ||
                stillCurrent?.Invoke() == false || !_hierarchyProjection.Rows.Any(row => ReferenceEquals(row, target))) return;
            if (focus && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Control current &&
                !ReferenceEquals(current, _locateHierarchySelection) && !ReferenceEquals(current, _entities) &&
                HierarchyItem(current) is null) return;
            _entities.ScrollIntoView(target);
            _entities.UpdateLayout();
            if (_entities.ContainerFromItem(target) is not ListBoxItem item || stillCurrent?.Invoke() == false) return;
            if (focus) item.Focus();
            else if (onRealized is not null) onRealized(item);
            else if (HierarchyScroll() is { } scroll && item.TranslatePoint(default, scroll) is Point point)
                scroll.Offset = new Avalonia.Vector(scroll.Offset.X, scroll.Offset.Y + point.Y);
        }, DispatcherPriority.Loaded);
    }

    private void ApplyHierarchyFilters(HierarchyRow? reveal = null)
    {
        if (_updatingHierarchyControls) return;
        var filter = new HierarchyFilter(_hierarchySearch.Text, (_hierarchyComponent.SelectedItem as HierarchyComponent)?.Id,
            (_hierarchyLight.SelectedItem as LightFilterChoice)?.Kind);
        if (_hierarchyFilter.EquivalentTo(filter))
        {
            UpdateHierarchyFilterStatus();
            if (reveal is not null) ScheduleHierarchyScroll(reveal, ++_hierarchyScrollIntent, focus: true);
            return;
        }
        HierarchyScrollAnchor? anchor = CurrentHierarchyAnchor();
        if (!_hierarchyFilter.Active && filter.Active) _hierarchyBeforeFilter = anchor;
        if (_hierarchyFilter.Active && !filter.Active)
        {
            anchor = _hierarchyBeforeFilter;
            _hierarchyBeforeFilter = null;
        }
        _hierarchyFilter = filter;
        _hierarchyRevealFeedback = null;
        _worker?.SetHierarchyFilter(filter);
        if (_alignmentId is not null && HasHiddenSelection())
            CancelAlignment("The selected object is hidden. Clear the filter before aligning.");
        if ((_pickedUp ?? _hierarchyDrag?.Source) is { } source) _worker?.CancelReparent(source);
        _pickedUp = null;
        _hierarchyPress = null;
        _hierarchyDrag = null;
        _hierarchyDropPointer = null;
        ClearHierarchyDropFeedback();
        if (!_reparentPending && !_siblingMovePending) ShowReparentState("");
        ProjectHierarchy(anchor, reveal);
    }

    private void ClearHierarchyFilters(HierarchyRow? reveal = null)
    {
        _updatingHierarchyControls = true;
        try
        {
            _hierarchySearch.Text = "";
            _hierarchyComponent.SelectedIndex = 0;
            _hierarchyLight.SelectedIndex = 0;
        }
        finally { _updatingHierarchyControls = false; }
        ApplyHierarchyFilters(reveal);
    }

    private void LocateHierarchySelection()
    {
        if (!_locateHierarchySelection.IsEnabled || _hierarchyProjection.Locate(_hierarchyRows, _selection.Nodes) is not { } row) return;
        _locateHierarchySelection.Focus();
        if (HasHiddenSelection()) ClearHierarchyFilters(row);
        else ScheduleHierarchyScroll(row, ++_hierarchyScrollIntent, focus: true);
    }

    private void ResetHierarchyView()
    {
        ResetSelectionHistory();
        ++_hierarchyRevealRequest;
        _hierarchyRevealFeedback = null;
        _hierarchyResultPopup?.Hide();
        _revealedHierarchy = null;
        _hierarchyBeforeFilter = null;
        _hierarchyViewGeneration = null;
        _hierarchyViewLightRevision = 0;
        _hierarchyHasLightMetadata = false;
        ++_lightSelectionRequest;
        _hierarchyRows = Array.Empty<HierarchyRow>();
        _hierarchyFold.ExpandAll();
        _hierarchyAnchor = null;
        _hierarchyFocusNode = null;
        _updatingHierarchyControls = true;
        try { _hierarchyComponent.ItemsSource = new[] { AllHierarchyComponents }; }
        finally { _updatingHierarchyControls = false; }
        ClearHierarchyFilters();
        ProjectHierarchy();
    }

    private void OnHierarchyChanged(HierarchySnapshot snapshot)
    {
        if (_hierarchyViewGeneration is ulong generation && snapshot.Generation < generation) return;
        _markers = snapshot.Markers;
        if (_hierarchyViewGeneration == snapshot.Generation && _hierarchyViewLightRevision == snapshot.LightRevision) return;
        ClearHierarchyDropFeedback();
        HierarchyScrollAnchor? anchor = CurrentHierarchyAnchor();
        _hierarchyViewGeneration = snapshot.Generation;
        _hierarchyViewLightRevision = snapshot.LightRevision;
        _hierarchyHasLightMetadata = snapshot.HasLightMetadata;
        _hierarchyRows = snapshot.Rows;
        var options = snapshot.Components.Prepend(AllHierarchyComponents).ToArray();
        if (_hierarchyComponent.ItemsSource?.OfType<HierarchyComponent>().SequenceEqual(options) != true)
        {
            _updatingHierarchyControls = true;
            try
            {
                _hierarchyComponent.ItemsSource = options;
                _hierarchyComponent.SelectedItem = options.FirstOrDefault(option => option.Id == _hierarchyFilter.Component) ?? options[0];
            }
            finally { _updatingHierarchyControls = false; }
            ApplyHierarchyFilters();
        }
        ProjectHierarchy(anchor);
    }

    // The UI thread's responsiveness (P5 U2, input-queue coupling): the gaps between 16 ms timer ticks.
}
