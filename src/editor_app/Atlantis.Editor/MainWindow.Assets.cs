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
    private Control BuildAssetsPanel()
    {
        var reload = new Button { Content = "Reload view" };
        reload.Click += (_, _) => LoadAssets();
        var types = _assetTypes;
        types.SelectionChanged += (_, _) =>
        {
            if (_revealAssetFilters) return;
            ++_projectIntent;
            _assetBrowser.Type = types.SelectedIndex <= 0 ? null : (AssetType)(types.SelectedIndex - 1);
            RenderAssets();
        };
        AutomationProperties.SetName(types, "Asset type");
        var search = _assetSearch;
        search.Classes.Add("editor-search");
        AutomationProperties.SetName(search, "Search name, path or GUID");
        search.PropertyChanged += (_, change) =>
        {
            if (change.Property != TextBox.TextProperty || _revealAssetFilters) return;
            ++_projectIntent;
            _assetBrowser.Search = search.Text ?? "";
            RenderAssets();
        };
        AutomationProperties.SetName(_assetSort, "Sort assets");
        AutomationProperties.SetName(_assetGroup, "Group assets");
        _assetSort.SelectionChanged += (_, _) => { _assetBrowser.Sort = (AssetBrowseSort)Math.Max(0, _assetSort.SelectedIndex); RenderAssets(); };
        _assetGroup.SelectionChanged += (_, _) => { _assetBrowser.Group = (AssetBrowseGroup)Math.Max(0, _assetGroup.SelectedIndex); RenderAssets(); };
        _assetClearFilters.Click += (_, _) =>
        {
            _assetSearch.Text = "";
            _assetTypes.SelectedIndex = 0;
            _assetBrowser.Directory = null;
            RenderAssets();
            _assetSearch.Focus();
        };
        var quickNewMat = new Button { Content = "+ Material", MinHeight = 24, Padding = new Thickness(7, 2) };
        quickNewMat.Classes.Add("workspace-command");
        AutomationProperties.SetName(quickNewMat, "Open Material Studio for new material");
        ToolTip.SetTip(quickNewMat, "Create or edit materials in Material Studio");
        var quickImportImg = new Button { Content = "+ Image", MinHeight = 24, Padding = new Thickness(7, 2) };
        quickImportImg.Classes.Add("workspace-command");
        AutomationProperties.SetName(quickImportImg, "Import texture image");
        ToolTip.SetTip(quickImportImg, "Import PNG/JPG/DDS image directly into project assets/textures/");
        var quickBar = EditorVisuals.Actions(quickNewMat, quickImportImg, reload);
        _assetsState.TextWrapping = TextWrapping.Wrap;
        var heading = EditorVisuals.Bar(EditorVisuals.Stack(5,
            EditorVisuals.Columns("*,Auto", EditorVisuals.Heading("Asset catalog"), quickBar),
            EditorVisuals.Disclosure("Catalog directories", _runtimeDirectoryTree),
            search, EditorVisuals.Actions(types, _assetSort, _assetGroup, _assetClearFilters),
            _assetsState));
        WireAssetsStudioEnhancements(quickNewMat, quickImportImg);

        EditorVisuals.ConfigureAssetList(_assetsList, thumbnails: true);
        ObserveAssetThumbnails();
        AutomationProperties.SetName(_assetsList, "Asset results");
        _assetsList.AddHandler(PointerPressedEvent, OnAssetPointerPressed, RoutingStrategies.Tunnel);
        _assetsList.AddHandler(PointerMovedEvent, OnAssetPointerMoved, RoutingStrategies.Tunnel);
        _assetsList.AddHandler(PointerReleasedEvent, (_, _) => _assetPress = null, RoutingStrategies.Tunnel);
        _assetsList.AddHandler(PointerCaptureLostEvent, (_, _) => _assetPress = null, RoutingStrategies.Bubble, true);
        AddHandler(PointerPressedEvent, (_, _) => ++_assetDropInteraction, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, (_, _) => ++_assetDropInteraction, RoutingStrategies.Tunnel);
        _assetsList.SelectionChanged += (_, _) =>
        {
            if (_assetsSync || _assetsList.SelectedItem is AssetGroupHeader) return;
            if (_assetsList.SelectedItem is AssetSummary asset) ReadAsset(asset.Guid);
            else { ++_projectIntent; _assetBrowser.ClearSelection(); RenderAssets(); }
        };
        var copy = new Button { Content = "Copy GUID" };
        copy.Click += async (_, _) =>
        {
            if (_assetBrowser.SelectionVisible && _assetBrowser.Selected is AssetGuid guid && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                await clipboard.SetTextAsync(guid.ToString());
        };
        _previewMesh.Click += (_, _) => RequestPreview(withMaterial: false);
        _previewMaterial.ItemTemplate = new FuncDataTemplate<AssetSummary>((asset, _) =>
            asset is null ? new TextBlock() : EditorVisuals.AssetRow(asset));
        _previewMaterial.SelectionChanged += (_, _) => { if (!_assetsSync) SyncPreviewSelection(); };
        AutomationProperties.SetName(_previewMaterial, "Material for mesh preview");
        _previewPair.Click += (_, _) => RequestPreview(withMaterial: true);
        ToolTip.SetShowOnDisabled(_addMesh, true);
        _addMesh.Click += (_, _) => AddMeshToScene();
        _addGroup.Click += (_, _) => AddGroupToScene();
        _reviewStaticGroupButton.Click += (_, _) => StartStaticGroupReview();
        _updatePrefab.Click += async (_, _) => await UpdateSelectedPrefab();
        ToolTip.SetShowOnDisabled(_addGroup, true);
        copy.IsEnabled = false;
        _assetCopyGuid = copy;
        _renameTexture.Click += (_, _) => BeginTextureRename();
        _renamePublish.Click += (_, _) => PublishTextureRename();
        _renameCancel.Click += (_, _) => { _assetBrowser.CancelRename(); UpdateRebuildButtons(); _renameTexture.Focus(); };
        _renameLabel.TextChanged += (_, _) => UpdateRebuildButtons();
        _moveTexture.Click += (_, _) => BeginTextureMove();
        _movePublish.Click += (_, _) => PublishTextureMove();
        _moveCancel.Click += (_, _) => { _assetBrowser.CancelMove(); UpdateRebuildButtons(); _moveTexture.Focus(); };
        _moveDestination.TextChanged += (_, _) => UpdateRebuildButtons();
        AutomationProperties.SetName(_moveDestination, "Destination texture path");
        _moveEditor = EditorVisuals.Stack(4, _movePaths, _moveDestination, EditorVisuals.Actions(_movePublish, _moveCancel));
        _moveEditor.IsVisible = false;
        _removeRegistration.Click += (_, _) => BeginTextureRemoval();
        _confirmRemoval.Click += (_, _) => ConfirmTextureRemoval();
        _cancelRemoval.Click += (_, _) =>
        {
            _assetBrowser.CancelRemoval();
            UpdateRebuildButtons();
            _removeRegistration.Focus();
        };
        _removalPoll.Tick += (_, _) =>
        {
            if (_worker is { } worker && _assetBrowser.RemovalIntent is { } intent &&
                _removalReceipt is { State: TextureRemovalState.Checking } check)
                ReadTextureRemoval(worker, intent, check.ExpectedGeneration, check.Id);
        };
        AutomationProperties.SetName(_renameLabel, "Texture display name");
        _renameEditor = EditorVisuals.Stack(4, _renameLabel, _renamePath,
            EditorVisuals.Actions(_renamePublish, _renameCancel));
        _renameEditor.IsVisible = false;
        _viewReferences.Click += (_, _) => ViewReferences();
        _cancelReferences.Click += (_, _) =>
        {
            _assetBrowser.CancelPendingDependents();
            UpdateReferences();
            _viewReferences.Focus();
        };
        EditorVisuals.ConfigureReferenceResults(_referenceResults, LocateReference);
        AutomationProperties.SetName(_referenceResults, "Direct material references");
        AutomationProperties.SetName(_referenceStatus, "Reference check status");
        AutomationProperties.SetLiveSetting(_referenceStatus, AutomationLiveSetting.Polite);
        var selected = EditorVisuals.Group(EditorVisuals.Heading("Selected asset"),
            EditorVisuals.Stack(5, _assetTitle, EditorVisuals.Actions(_renameTexture, _moveTexture, _removeRegistration),
                _renameEditor, _moveEditor, _removalState, EditorVisuals.Actions(_confirmRemoval, _cancelRemoval),
                EditorVisuals.Actions(_viewReferences, _cancelReferences), _referenceScope, _referenceStatus,
                _referenceResults, _locatedSlots,
                _addMesh, _addGroup, _updatePrefab, _reviewStaticGroupButton, _addMeshState, _previewState,
                _previewImage, _previewMaterial, EditorVisuals.Actions(_previewMesh, _previewPair),
                EditorVisuals.Disclosure("Asset details", EditorVisuals.Stack(4, copy, _assetDetails))));

        _rebuildStart.Click += (_, _) => StartAssetRebuild();
        _rebuildRefresh.Click += (_, _) => ReadRebuildStatus();
        _rebuildPoll.Tick += (_, _) => ReadRebuildStatus();
        _importName.TextChanged += (_, _) => UpdateImportButtons();
        _importRegister.Click += (_, _) => StartImport(ImportMode.Register);
        _importResume.Click += (_, _) => StartImport(ImportMode.Resume);
        _importRefresh.Click += (_, _) => ReadImportStatus();
        _importPoll.Tick += (_, _) => ReadImportStatus();
        _textureName.TextChanged += (_, _) => UpdateTextureButtons();
        _textureRegister.Click += (_, _) => StartTexture(ImportMode.Register);
        _textureResume.Click += (_, _) => StartTexture(ImportMode.Resume);
        _textureRefresh.Click += (_, _) => QueryTexture();
        _texturePoll.Tick += (_, _) =>
        {
            foreach (var state in _textureImports)
                if (state.Running && !state.Unknown) QueryTexture(state);
        };
        _textureKind.SelectionChanged += (_, _) => { RenderTextureStatus(); QueryTexture(); };
        AutomationProperties.SetName(_textureKind, "Texture import kind");
        RenderTextureStatus();
        AutomationProperties.SetName(_textureName, "Texture inbox name");

        _newMaterial.Click += (_, _) => OpenMaterial(MaterialMode.Create, _newMaterial);
        _copyMaterial.Click += (_, _) => OpenMaterial(MaterialMode.Copy, _copyMaterial);
        _editMaterial.Click += (_, _) => OpenMaterial(MaterialMode.Edit, _editMaterial);
        _materialRefresh.Click += (_, _) => QueryMaterial();
        _materialResume.Click += (_, _) => ResumeMaterial();
        _materialPoll.Tick += (_, _) => QueryMaterial();
        var material = EditorVisuals.Disclosure("Materials", EditorVisuals.Stack(5,
            EditorVisuals.Actions(_newMaterial, _copyMaterial, _editMaterial),
            EditorVisuals.Actions(_materialRefresh, _materialResume), _materialState), expanded: true);
        _projectGltfImport = EditorVisuals.Disclosure("Import", EditorVisuals.Stack(4,
            EditorVisuals.Secondary("Use inbox/<name>.gltf for a standalone input, or inbox/<name>/source.gltf for a bundle with its buffer and textures/ PNGs."),
            _importName,
            EditorVisuals.Actions(_importRegister, _importResume, _importRefresh)));
        _projectPngImport = EditorVisuals.Disclosure("Import Texture", EditorVisuals.Stack(4,
            EditorVisuals.Secondary("Place one PNG in inbox/<name>/source.png."),
            _textureKind, _textureFormat, _textureName,
            EditorVisuals.Actions(_textureRegister, _textureResume, _textureRefresh),
            _textureState));
        var body = EditorVisuals.Stack(7, _assetsList, _showProjectSource, _projectRuntimeNotice, selected, material,
            EditorVisuals.Disclosure("Rebuild / Reimport", EditorVisuals.Stack(5,
                EditorVisuals.Actions(_rebuildStart, _rebuildRefresh), _reimportInput)),
            _rebuildState,
            _projectGltfImport,
            _importState,
            _projectPngImport,
            EditorVisuals.Secondary("Catalog fixed at first query. Changed build or initial load failure: restart Runtime. Reload view does not reread disk."));
        body.Margin = new Thickness(8);
        var panel = new DockPanel();
        AddDocked(panel, heading, Dock.Top);
        panel.Children.Add(EditorVisuals.Scroll(body));
        panel.SizeChanged += (_, e) =>
        {
            bool compact = e.NewSize.Width < 330 || e.NewSize.Height < 510;
            _assetsList.Height = compact ? 180 : 256;
            _previewImage.Height = compact ? 156 : 192;
        };
        return WrapProjectAssets(panel);
    }

    private void OnAssetPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _assetPress = null;
        if (_alignmentId is not null || _projectVisible || _assetDragSourceRunning || _assetDropPending || _assetDrag is not null ||
            !e.GetCurrentPoint(_assetsList).Properties.IsLeftButtonPressed ||
            e.ClickCount != 1 || HierarchyItem(e.Source) is not { DataContext: AssetSummary row }) return;
        _assetPress = (row.Guid, e, e.GetPosition(_assetsList));
    }

    private async void OnAssetPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_assetPress is not { } press) return;
        if (e.Pointer != press.Event.Pointer || !e.GetCurrentPoint(_assetsList).Properties.IsLeftButtonPressed)
        {
            _assetPress = null;
            return;
        }
        var move = e.GetPosition(_assetsList) - press.Position;
        if (Math.Max(Math.Abs(move.X), Math.Abs(move.Y)) < 5) return;
        _assetPress = null;
        if (_assetDragSourceRunning || _assetDropPending || _assetDrag is not null || _referenceSessionFailed || _worker is null ||
            !_assetBrowser.SelectionVisible || _assetsList.SelectedItem is not AssetSummary asset || asset.Guid != press.Guid) return;

        var drag = new AssetDragIntent(asset, _assetBrowser.Items, _meshDocumentLifetime);
        await RunAssetDragSource(drag, () =>
        {
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(AssetDragFormat, Convert.FromHexString(drag.Token)));
            return DragDrop.DoDragDropAsync(press.Event, data, DragDropEffects.Copy);
        });
    }

    internal async Task RunAssetDragSource(AssetDragIntent drag, Func<Task> start)
    {
        // OLE pumps messages while dragging. The token can retire before the native source returns.
        if (_assetDragSourceRunning) return;
        _assetDragSourceRunning = true;
        UpdateThumbnailView();
        try
        {
            SettleInspectorBlur();
            _assetDrag = drag;
            bool compatibleRoot = AssetDropRefusal(drag, null) is null;
            if (_rootDropZone is not null) _rootDropZone.IsVisible = compatibleRoot;
            if (compatibleRoot && _viewport.Window is { } view &&
                ViewportProjection(view) is not null && _groupGrab is null)
            {
                _viewportPlacement = new MeshPlacementGesture(drag);
                try
                {
                    _viewportOleDrop = ViewportOleDropTarget.Create(view, drag,
                        _options.ViewportOleProbe ?? HandleViewportOleDrop, _log.Write);
                }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or COMException or InvalidOperationException)
                {
                    _log.Write("viewport OLE setup: " + error);
                    _options.ViewportOleProbe?.Invoke("setup-failed", 0, 0, 0);
                    ShowPlacementStatus("Viewport drop unavailable. Use Add to Scene.");
                }
            }
            try { await start(); }
            catch (COMException error)
            {
                _log.Write("asset OLE drag: " + error);
                _editLine.Text = "Windows could not complete the asset drag. Check the result before retrying.";
                if (drag.Asset.Type == AssetType.Mesh && !_assetDropPending) _addMeshState.Text = _editLine.Text;
            }
        }
        finally
        {
            RetireViewportOleTarget();
            drag.Cancel(onlyUndropped: true);
            ClearAssetDropFeedback();
            if (_rootDropZone is not null) _rootDropZone.IsVisible = false;
            _assetDropFields.Clear();
            if (!_assetDropPending && ReferenceEquals(_assetDrag, drag)) _assetDrag = null;
            _assetDragSourceRunning = false;
            UpdateThumbnailView();
        }
    }

    private void RetireAssetDrop()
    {
        RetireGroupAsset();
        _pendingGroupAdd = null;
        RetireViewportOleTarget(expireRelease: true);
        _viewportPlacementRead = null;
        _viewportPlacement = null;
        _assetPress = null;
        _assetDrag?.Cancel();
        _assetDrag = null;
        _assetDropPending = false;
        _pendingSceneFieldEdits = 0;
        ++_assetDropRequest;
        ClearAssetDropFeedback();
        if (_rootDropZone is not null) _rootDropZone.IsVisible = false;
    }

    private void RetireViewportOleTarget(bool expireRelease = false)
    {
        if (expireRelease) _viewportPlacement?.InvalidateRelease();
        var target = _viewportOleDrop;
        _viewportOleDrop = null;
        target?.Dispose();
        ClearViewportPlacementHover();
        if (!_assetDropPending) _viewportPlacement = null;
    }

    private void ClearViewportPlacementHover(string? message = null)
    {
        _viewportPlacementTimer.Stop();
        _viewportPlacementHit = null;
        if (_viewportPlacement is { } gesture)
        {
            bool wasHovering = gesture.Hover is not null;
            gesture.Leave();
            if (wasHovering) _worker?.ClearMeshPlacement(gesture);
        }
        ShowPlacementStatus(message);
    }

    private void ShowPlacementStatus(string? message)
    {
        _viewportPlacementFeedback.Text = message;
        _viewportPlacementFeedback.IsVisible = message is not null;
        _viewportNavFeedback.IsVisible = message is null;
        ToolTip.SetTip(_viewportPlacementFeedback, message);
        UpdateViewportContextStrip();
    }

    private bool HandleViewportOleDrop(string operation, nint target, int x, int y)
    {
        if (operation is "leave" or "disarm")
        {
            ClearViewportPlacementHover();
            return false;
        }
        if (operation is not ("enter" or "over" or "drop") || _viewportPlacement is not { } gesture ||
            _worker is not { } worker || _viewport.Window is not { } view) return false;
        string? refusal = AssetDropRefusal(gesture.Drag, null);
        if (refusal is not null || _groupGrab is not null || !ViewportVisibilityReady ||
            ViewportProjection(view) is not { } camera)
        {
            ClearViewportPlacementHover(refusal ?? "Wait for the Viewport to settle.");
            return false;
        }
        var active = gesture.Hover;
        bool same = active is not null && active.X == x && active.Y == y && active.Width == view.Width &&
            active.Height == view.Height && active.CameraIntent == _viewportCameraIntent;
        var hit = _viewportPlacementHit;
        bool ready = same && hit is not null && ReferenceEquals(hit.Sample, active);
        if (operation == "drop")
        {
            if (!ready || !gesture.Queue(hit!.Sample))
            {
                _addMeshState.Text = "Drop refused: wait for a current surface marker.";
                ClearViewportPlacementHover();
                return false;
            }
            worker.ClearMeshPlacement(gesture);
            SettleAssetDrop(worker, gesture.Drag, null, hit);
            return true;
        }
        if (!same)
        {
            if (_viewportPlacementHit is not null)
            {
                gesture.Leave();
                worker.ClearMeshPlacement(gesture);
            }
            _viewportPlacementHit = null;
            var ray = CameraConvention.RayThroughNdc(camera, ((float)x / view.Width) * 2 - 1,
                ((float)y / view.Height) * 2 - 1);
            gesture.Move(new PlacementRay(x, y, view.Width, view.Height, _viewportCameraIntent,
                _sceneProjection ?? _camera.Pose(), ray) { VisibilityIntent = worker.VisibilityIntent });
            ShowPlacementStatus(EditorVisuals.AssetName(gesture.Drag.Asset) + " · Finding surface…");
            if (!_viewportPlacementTimer.IsEnabled) _viewportPlacementTimer.Start();
        }
        return ready;
    }

    private void PreviewViewportPlacement()
    {
        _viewportPlacementTimer.Stop();
        if (_viewportPlacement is not { } gesture || gesture.Hover is not { } sample ||
            _worker is not { } worker || _viewportPlacementRead is not null) return;
        _viewportPlacementRead = sample;
        worker.PreviewMeshPlacement(gesture, sample, (hit, reason) =>
        {
            if (ReferenceEquals(_viewportPlacementRead, sample)) _viewportPlacementRead = null;
            if (!ReferenceEquals(_viewportPlacement, gesture) || !ReferenceEquals(_worker, worker)) return;
            if (gesture.IsHover(sample))
            {
                _viewportPlacementHit = hit;
                if (hit is not null) ShowPlacementStatus(EditorVisuals.AssetName(gesture.Drag.Asset) + " · Release to place pivot");
                else if (reason is not null) ShowPlacementStatus(reason);
            }
            else
            {
                _viewportPlacementHit = null;
                worker.ClearMeshPlacement(gesture);
                if (gesture.Hover is not null) _viewportPlacementTimer.Start();
                else if (reason is not null && !_assetDropPending) ShowPlacementStatus(reason);
            }
        });
    }

    private void ClearAssetDropFeedback()
    {
        if (_assetDropHighlight is { } border)
            border.BorderBrush = ReferenceEquals(border, _rootDropZone) ? EditorVisuals.AccentLine : EditorVisuals.Line;
        _assetDropHighlight = null;
        _advertisedAssetDrop = null;
        _rootDropLabel.Text = "Drop mesh to add at scene root";
        _rootDropLabel.Foreground = EditorVisuals.Accent;
    }

    private string? AssetDropRefusal(AssetDragIntent drag, AssetDropField? field)
    {
        if (_worker is null || drag.Lifetime != _worker.MeshDocumentLifetime || _referenceSessionFailed ||
            !_assetBrowser.SelectionVisible || _assetBrowser.Selected != drag.Asset.Guid ||
            !ReferenceEquals(drag.Catalog, _assetBrowser.Items)) return "Asset or document is no longer current.";
        if (_pendingInspectorBlur is not null || _pendingSceneFieldEdits != 0 || CurrentSceneInput() is not null)
            return "Finish or cancel the field edit first.";
        if (_assetDropPending || _leaveInProgress || _referenceBusy || _materialWindow is not null ||
            HasActiveSingleGizmo || _hierarchyDrag is not null) return "Finish the current action first.";
        if (field is null)
        {
            if (!_canAddMeshToDocument) return "Open a hand-authored scene.";
            if (_addingMesh) return "Mesh addition is already in progress.";
            return drag.Asset.Type == AssetType.Mesh ? null : "Only meshes can be added at scene root.";
        }
        if (_selection.Nodes.Count != 1 || _selection.Generation != field.Selection ||
            field.Lifetime != drag.Lifetime || _inspectorShown?.AssetDropFields.Contains(field) != true)
            return "The displayed reference field changed.";
        return field.Accepts(drag.Asset.Type) ? null : "This field requires " + field.Field.TargetAssetType + ".";
    }

    private void ConfigureAssetDropTarget(Control surface, Border border, AssetDropField? field)
    {
        AutomationProperties.SetName(surface, field is null ? "Drop mesh to add at scene root" : "Drop asset on " + field.Field.Label);
        DragDrop.SetAllowDrop(surface, true);
        DragDrop.AddDragOverHandler(surface, (_, e) =>
        {
            if (_assetDrag is not { } drag || !drag.Matches(AssetDragToken(e))) return;
            ClearAssetDropFeedback();
            string? refusal = AssetDropRefusal(drag, field);
            if (field is not null && !_assetDropFields.TryAdd(field.Field.Address, field) &&
                _assetDropFields[field.Field.Address] != field)
                refusal = "The displayed reference field changed.";
            string description = refusal ?? EditorVisuals.AssetName(drag.Asset) + " → " +
                (field is null ? "Add mesh at scene root" : field.Field.Label);
            _assetDropHighlight = border;
            border.BorderBrush = refusal is null ? EditorVisuals.Focus : EditorVisuals.Error;
            // Keep feedback in the fixed root-zone strip so it cannot move the drop surface.
            string? compatibility = refusal is null ? field?.CompatibilityNotice : null;
            _rootDropLabel.Text = compatibility is null ? description : "Compatibility unverified · " + description;
            _rootDropLabel.Foreground = refusal is null ? EditorVisuals.Accent : EditorVisuals.Error;
            AutomationProperties.SetHelpText(surface, compatibility is null ? description : compatibility + " " + description);
            e.DragEffects = refusal is null ? DragDropEffects.Copy : DragDropEffects.None;
            if (refusal is null) _advertisedAssetDrop = (surface, field);
            e.Handled = true;
        });
        DragDrop.AddDragLeaveHandler(surface, (_, _) => { if (_assetDropHighlight == border) ClearAssetDropFeedback(); });
        DragDrop.AddDropHandler(surface, (_, e) =>
        {
            if (_assetDrag is not { } drag || !drag.Matches(AssetDragToken(e))) return;
            e.Handled = true;
            e.DragEffects = DragDropEffects.None;
            bool advertised = _advertisedAssetDrop is { } target && target.Surface == surface && target.Field == field;
            ClearAssetDropFeedback();
            if (!advertised || AssetDropRefusal(drag, field) is not null || _worker is not { } worker || !drag.Queue()) return;
            e.DragEffects = DragDropEffects.Copy;
            StartAssetDrop(worker, drag, field);
        });
    }

    private void StartAssetDrop(EditorWorker worker, AssetDragIntent drag, AssetDropField? field) =>
        SettleAssetDrop(worker, drag, field, null);

    private void SettleAssetDrop(EditorWorker worker, AssetDragIntent drag, AssetDropField? field, MeshPlacementHit? placement)
    {
        _assetDropPending = true;
        ulong request = ++_assetDropRequest, interaction = _assetDropInteraction, selection = _selection.Generation;
        var focused = FocusManager?.GetFocusedElement();
        bool root = field is null;
        if (root)
        {
            _addingMesh = true;
            _addMeshState.Text = "Adding mesh…";
            UpdateAddMeshButton();
        }
        worker.DropAsset(drag, field, (node, edited, notice, finished) =>
        {
            if (!ReferenceEquals(worker, _worker) || _referenceSessionFailed || request != _assetDropRequest ||
                drag.Lifetime != worker.MeshDocumentLifetime) return;
            bool currentInteraction = interaction == _assetDropInteraction && selection == _selection.Generation;
            if (root) _addMeshState.Text = notice;
            else if (currentInteraction) _editLine.Text = notice;
            if (!finished) return;
            _assetDropPending = false;
            if (ReferenceEquals(drag, _assetDrag)) _assetDrag = null;
            if (placement is not null) _viewportPlacement = null;
            if (root)
            {
                _addingMesh = false;
                UpdateAddMeshButton();
                if (node is EntityGuid created && currentInteraction &&
                    _hierarchyRows.Any(row => row.Node == created)) SetSelection(created, true);
            }
            if (edited && field is not null && currentInteraction &&
                !_referenceBusy && _materialWindow is null && ReferenceEquals(focused, FocusManager?.GetFocusedElement()) &&
                _inspectorShown?.AssetDropFields.Any(current => current.Field.Address == field.Field.Address &&
                    ReferenceEquals(current.Identity.NodeIdentity, field.Identity.NodeIdentity) &&
                    ReferenceEquals(current.Identity.ComponentIdentity, field.Identity.ComponentIdentity)) == true)
                FocusReferenceLauncher(field.Field.Address);
        }, placement);
    }

    private void LoadAssets()
    {
        var worker = _worker; if (worker is null || _referenceSessionFailed) return;
        ++_projectIntent;
        ResetThumbnails();
        long request = _assetBrowser.BeginList(); RenderAssets();
        worker.LoadAssets(result =>
        {
            if (!ReferenceEquals(worker, _worker) || !_assetBrowser.CompleteList(request, result)) return;
            RenderAssets();
            UpdateProjectActions();
        });
    }
    private void ReadAsset(AssetGuid guid, LocatedAssetReference? located = null)
    {
        var worker = _worker; if (worker is null) return;
        if (_assetBrowser.State != "Ready" || _referenceSessionFailed ||
            !_assetBrowser.Visible.Any(asset => asset.Guid == guid)) return;
        if (_assetBrowser.Selected != guid) ++_projectIntent;
        long request = _assetBrowser.Select(guid, located);
        AssetDetailIntent? intent = _assetBrowser.DetailIntent;
        RenderAssets();
        worker.ReadAsset(guid, result =>
        {
            if (ReferenceEquals(worker, _worker) && _assetBrowser.CompleteDetail(request, guid, result)) RenderAssets();
        }, intent, _assetBrowser);
    }
    private void RenderAssets()
    {
        if (_assetDrag is { } drag && (_projectVisible || !_assetBrowser.SelectionVisible || _assetBrowser.Selected != drag.Asset.Guid ||
            !ReferenceEquals(drag.Catalog, _assetBrowser.Items)))
        {
            drag.Cancel();
            RetireViewportOleTarget(expireRelease: true);
            ClearAssetDropFeedback();
        }
        bool catalogFailed = _assetBrowser.State == nameof(AssetError.CatalogUnavailable);
        _assetsState.Text = catalogFailed
            ? "Catalog unavailable. Restart Runtime after repairing the catalog."
            : _assetBrowser.ViewState;
        _assetsState.Foreground = catalogFailed ? EditorVisuals.Error : EditorVisuals.Muted;
        var visible = _assetBrowser.Visible;
        _assetsList.IsEnabled = _assetBrowser.State == "Ready" && !_referenceSessionFailed;
        _assetsSync = true;
        try
        {
            if (!ReferenceEquals(_assetsList.ItemsSource, _assetBrowser.Rows)) RetireThumbnailDemand();
            EditorVisuals.BindAssetList(_assetsList, _assetBrowser.Rows,
                _assetBrowser.SelectionVisible ? _assetBrowser.Selected : null);
            if (_assetBrowser.State == "Ready" && !ReferenceEquals(_previewCatalog, _assetBrowser.Items))
            {
                ResetThumbnails();
                _previewCatalog = _assetBrowser.Items;
                var previous = (_previewMaterial.SelectedItem as AssetSummary)?.Guid;
                var materials = _previewCatalog.Where(a => a.Type == AssetType.Material).ToArray();
                _previewMaterial.ItemsSource = materials;
                _previewMaterial.SelectedItem = materials.FirstOrDefault(a => a.Guid == previous);
            }
        }
        finally { _assetsSync = false; }
        bool hidden = _assetBrowser.State == "Ready" && _assetBrowser.Selected is not null && !_assetBrowser.SelectionVisible;
        if (hidden) _assetsState.Text += " · Selected asset is hidden";
        if (_assetCopyGuid is not null) _assetCopyGuid.IsEnabled = _assetBrowser.SelectionVisible;
        _assetClearFilters.IsEnabled = !string.IsNullOrEmpty(_assetSearch.Text) || _assetBrowser.Type is not null ||
            _assetBrowser.Directory is not null;
        RenderRuntimeDirectories();
        UpdateProjectSourceAction();
        _assetTitle.Text = _assetsList.SelectedItem is AssetSummary asset
            ? asset.Type == AssetType.Material ? EditorVisuals.ReferenceMaterialName(asset) : EditorVisuals.AssetName(asset)
            : hidden ? "Selected asset is hidden" : "Select an asset";
        ToolTip.SetTip(_assetTitle, _assetTitle.Text);
        foreach (Action refresh in _refreshReferenceLabels) refresh();
        SyncPreviewSelection();
        UpdateAddMeshButton();
        UpdateRebuildButtons();
        UpdateImportButtons();
        ReadSelectedMaterial();
        _assetDetails.Children.Clear();
        if (_assetBrowser.NeedsDetail && _assetBrowser.Selected is AssetGuid pending)
        {
            ReadAsset(pending);
            return;
        }
        if (!_assetBrowser.SelectionVisible) return;
        if (_assetsList.SelectedItem is AssetSummary summary)
            _assetDetails.Children.Add(EditorVisuals.Details(AssetBrowseProjection.AssetKind(summary) + "\n" + summary.Source + "\n" + summary.Guid +
                (AssetBrowseProjection.EffectiveLogicalPath(summary) is string location ? "\nAssets path: " + location : "")));
        if (_assetBrowser.Details is not Atlantis.Gameplay.Assets.AssetDetails d)
        { _assetDetails.Children.Add(new TextBlock { Text = _assetBrowser.DetailState }); return; }
        _assetDetails.Children.Add(EditorVisuals.Details("artifact schema: " + d.ArtifactSchema + "\nsource schema: " + (d.SourceSchema?.ToString() ?? "none") + "\ntool: " + d.Tool));
        foreach (AssetGuid guid in d.Dependencies)
        {
            if (!_assetBrowser.Items.Any(asset => asset.Guid == guid))
            { _assetDetails.Children.Add(EditorVisuals.Details(guid.ToString())); continue; }
            var button = new Button { Content = guid.ToString() };
            button.Click += (_, _) => RevealAsset(guid);
            _assetDetails.Children.Add(button);
        }
    }

    private bool CanLocateTask(TaskIssue row) => _taskIssues.Connected && !_referenceSessionFailed &&
        _worker is { } worker && (row.DocumentLifetime is not long lifetime ||
            (worker.MeshDocumentLifetime == lifetime && _reparentDocumentOpen));

    private string? LocateTask(TaskIssue row)
    {
        if (!CanLocateTask(row)) return "The original target is no longer available.";
        if (row.DocumentLifetime is not null)
        {
            if (_retryApply.IsEnabled) _retryApply.Focus();
            else
            {
                _applySummary.Focusable = true;
                _applySummary.Focus();
            }
            return null;
        }
        if (row.Asset is not AssetGuid guid) return "The operation has no confirmed asset GUID.";
        if (_assetBrowser.State != "Ready") return "The current Assets catalog is unavailable.";
        if (!_assetBrowser.Items.Any(asset => asset.Guid == guid))
            return row.Published is not null && (!_taskIssues.ActivationKnown || row.Published != _taskIssues.ActiveGeneration)
                ? "This asset is absent from the active catalog. Check the generation and explicitly restart to activate it."
                : "The asset is no longer in the active catalog.";
        ShowProjectView(false);
        RevealAsset(guid);
        _assetTabs.SelectedIndex = 1;
        _assetsList.Focus();
        return null;
    }

    private void ObserveImportTask<T>(long attempt, object? requestedId, Outcome<T, ImportError> result,
        Func<T, GenerationId?> active, Func<T, AssetTaskReceipt?> receipt)
    {
        if (result.IsOk) _taskIssues.ObserveActivation(active(result.Value!));
        if (requestedId is not null)
            _taskIssues.Observe(attempt, requestedId, result.IsOk ? receipt(result.Value!) : null,
                result.IsOk ? null : result.Error.ToString());
    }

    private void RevealAsset(AssetGuid guid, LocatedAssetReference? located = null)
    {
        if (_referenceSessionFailed) return;
        if (located is null)
        {
            _assetBrowser.Search = "";
            _assetBrowser.Type = null;
        }
        if (!_assetBrowser.Reveal(guid)) return;
        _revealAssetFilters = true;
        try
        {
            _assetSearch.Text = _assetBrowser.Search;
            _assetTypes.SelectedIndex = _assetBrowser.Type is AssetType type ? (int)type + 1 : 0;
        }
        finally { _revealAssetFilters = false; }
        ReadAsset(guid, located);
        if (_assetsList.SelectedItem is AssetSummary asset) _assetsList.ScrollIntoView(asset);
    }

    private AssetSummary? SelectedMesh() => _assetBrowser.State == "Ready" &&
        _assetsList.SelectedItem is AssetSummary { Type: AssetType.Mesh } asset ? asset : null;

    private void UpdateAddMeshButton()
    {
        UpdateWorkspaceReset();
        bool meshSelected = SelectedMesh() is not null;
        _addMesh.IsEnabled = meshSelected && _worker is not null && _canAddMeshToDocument &&
            !_referenceSessionFailed && !_addingMesh && !HasActiveSingleGizmo;
        ToolTip.SetTip(_addMesh, meshSelected && !_canAddMeshToDocument
            ? "Open a hand-authored scene to add a mesh." : null);
        RefreshGroupAsset();
    }

    private void RetireGroupAsset()
    {
        _pendingGroupRead?.Cancel();
        _pendingGroupRead = null;
        _pendingGroupAdd?.Cancel();
        _staticGroupAvailable = false;
        _addGroup.IsVisible = false;
        _pendingPrefabUpdate?.Cancel();
        _updatePrefab.IsVisible = false;
    }

    private string? GroupEditRefusal() =>
        _pendingInspectorBlur is not null || _pendingSceneFieldEdits != 0 || CurrentSceneInput() is not null || _batchDraft is not null ||
        _draftProtection.Stale is not null ? "Finish or cancel the field edit first." :
        _assetDropPending || _assetDrag is not null || _leaveInProgress || _referenceBusy || _materialWindow is not null ||
        HasActiveSingleGizmo || _groupGrab is not null || _hierarchyDrag is not null || _addingMesh
            ? "Finish the current action first." : null;

    private void RefreshGroupAsset()
    {
        if (_worker is not { } worker || _referenceSessionFailed || _assetTabs.SelectedIndex != 1 ||
            !_assetBrowser.SelectionVisible || _assetsList.SelectedItem is not AssetSummary { Type: AssetType.Scene } asset ||
            !_canAddMeshToDocument || !worker.DuplicateBatchAvailable)
        {
            RetireGroupAsset();
            return;
        }
        long lifetime = _meshDocumentLifetime;
        if (!_prefabSyncSupported || PrefabRegistrationRefusal() is not null) _pendingPrefabUpdate?.Cancel();
        if (_pendingGroupAdd is { } pending && pending.Lifetime != lifetime) _pendingGroupAdd = null;
        if (_pendingGroupRead is not { } read || read.Scene != asset.Guid || read.Lifetime != lifetime)
        {
            RetireGroupAsset();
            var request = new StaticGroupIntent(asset.Guid, lifetime, asset.IsPrefab);
            _pendingGroupRead = request;
            worker.ReadStaticGroup(request, result =>
            {
                if (!ReferenceEquals(_worker, worker) || !ReferenceEquals(_pendingGroupRead, request)) return;
                _staticGroupAvailable = result.IsOk;
                if (!result.IsOk && result.Error is StaticGroupError.InvalidGroup or StaticGroupError.CatalogUnavailable)
                    _addMeshState.Text = "Group unavailable: " + result.Error + ".";
                RefreshGroupAsset();
            });
        }
        string? refusal = GroupEditRefusal();
        if (refusal is not null) _pendingGroupAdd?.Cancel();
        _addGroup.IsVisible = _staticGroupAvailable;
        _addGroup.Content = asset.IsPrefab ? "Instantiate Prefab" : "Add Group to Scene";
        _addGroup.IsEnabled = _staticGroupAvailable && _pendingGroupAdd is null && refusal is null;
        ToolTip.SetTip(_addGroup, refusal);
        _updatePrefab.IsVisible = asset.IsPrefab && _staticGroupAvailable;
        string? updateRefusal = _prefabSyncSupported ? PrefabRegistrationRefusal() : "This Runtime does not support Prefab source updates.";
        _updatePrefab.IsEnabled = _updatePrefab.IsVisible && updateRefusal is null && _pendingPrefabUpdate is null;
        ToolTip.SetTip(_updatePrefab, updateRefusal);
    }

    private async Task<bool> ConfirmPrefabAction(string title, string message, string action)
    {
        var dialog = new Window
        {
            Title = title, Width = 460, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        var confirm = new Button { Content = action };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        confirm.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        dialog.Opened += (_, _) => cancel.Focus();
        dialog.Content = new Border { Padding = new Thickness(16), Child = EditorVisuals.Stack(12,
            EditorVisuals.Heading(title), EditorVisuals.Details(message), EditorVisuals.Actions(cancel, confirm)) };
        return await dialog.ShowDialog<bool>(this);
    }

    private async Task UpdateSelectedPrefab()
    {
        if (!_updatePrefab.IsEnabled || _worker is not { } worker || _pendingGroupRead is not { IsPrefab: true } read ||
            _assetsList.SelectedItem is not AssetSummary asset || SelectedReparentRow() is not { } donor ||
            _documentState.State is not { } document) return;
        const string prefix = "prefabs/prefab_", suffix = "/source.scene.txt";
        int start = asset.Source.IndexOf(prefix, StringComparison.Ordinal);
        if (start < 0 || !asset.Source.EndsWith(suffix, StringComparison.Ordinal)) return;
        string name = asset.Source[(start + prefix.Length)..^suffix.Length];
        if (!Codec.ValidSaveAsName(name)) return;
        ulong selection = _selection.Generation;
        if (!await ConfirmPrefabAction("Update Prefab",
                $"Replace the source of {name} with {donor.Label}? Explicitly Build and Open to activate the update.",
                "Update Prefab") || !ReferenceEquals(_worker, worker) || !ReferenceEquals(_pendingGroupRead, read) ||
            _documentState.State?.Token != document.Token || _selection.Generation != selection ||
            PrefabRegistrationRefusal() is not null) return;
        var intent = new StaticGroupIntent(read.Scene, read.Lifetime, true);
        _pendingPrefabUpdate = intent;
        _addMeshState.Text = "Updating Prefab…";
        worker.UpdatePrefab(intent, name, donor, document.Token, selection, notice =>
        {
            if (!ReferenceEquals(_worker, worker) || !ReferenceEquals(_pendingPrefabUpdate, intent)) return;
            _pendingPrefabUpdate = null;
            _addMeshState.Text = notice;
            RefreshGroupAsset();
        });
        RefreshGroupAsset();
    }

    private async Task SynchronizeSelectedPrefab(EntityGuid root, AssetGuid source)
    {
        if (!_prefabSyncSupported || GroupEditRefusal() is not null || _hierarchyFilter.Active ||
            _pendingPrefabSync is not null || _selection.Nodes.Count != 1 || _worker is not { } worker ||
            SelectedReparentRow() is not { } row || row.Node != root || _documentState.State is not { } document) return;
        ulong selection = _selection.Generation;
        long lifetime = _meshDocumentLifetime;
        if (!await ConfirmPrefabAction("Synchronize Prefab Instance",
                $"Synchronize {row.Label} with the definition in this Runtime? Local edits to managed content block synchronization. An older instance can record a baseline only in a matching build.",
                "Synchronize") || !ReferenceEquals(_worker, worker) || _selection.Generation != selection ||
            _documentState.State?.Token != document.Token || lifetime != _meshDocumentLifetime ||
            GroupEditRefusal() is not null) return;
        var intent = new StaticGroupIntent(source, lifetime, true);
        _pendingPrefabSync = intent;
        ShowDuplicateState("Synchronizing Prefab instance…");
        worker.SynchronizePrefab(row, intent, document.Token, selection, notice =>
        {
            if (!ReferenceEquals(_worker, worker) || !ReferenceEquals(_pendingPrefabSync, intent)) return;
            _pendingPrefabSync = null;
            ShowDuplicateState(notice);
        });
    }

    private void AddGroupToScene()
    {
        RefreshGroupAsset();
        if (!_addGroup.IsEnabled || _worker is not { } worker || _pendingGroupRead is not { } read) return;
        var intent = new StaticGroupIntent(read.Scene, read.Lifetime, read.IsPrefab);
        ulong selection = _selection.Generation;
        _pendingGroupAdd = intent;
        _addMeshState.Text = intent.IsPrefab ? "Instantiating Prefab…" : "Adding group…";
        if (!worker.AddStaticGroup(intent, selection, (root, notice) =>
        {
            if (!ReferenceEquals(_worker, worker) || !ReferenceEquals(_pendingGroupAdd, intent)) return;
            _pendingGroupAdd = null;
            _addMeshState.Text = notice;
            if (intent.Current && selection == _selection.Generation && root is EntityGuid created &&
                _hierarchyRows.Any(row => row.Node == created)) SetSelection(created, true);
            RefreshGroupAsset();
        }))
        {
            _pendingGroupAdd = null;
            _addMeshState.Text = "Add refused: the document or selection changed. Refresh and retry.";
        }
        RefreshGroupAsset();
    }

    private void AddMeshToScene()
    {
        if (!_addMesh.IsEnabled || _worker is not { } worker || SelectedMesh() is not { } mesh) return;
        long request = ++_meshRequest;
        long lifetime = _meshDocumentLifetime;
        _addingMesh = true;
        _addMeshState.Text = "Adding mesh…";
        UpdateAddMeshButton();
        worker.AddMesh(mesh.Guid, lifetime, (node, notice) =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed || request != _meshRequest ||
                lifetime != worker.MeshDocumentLifetime) return;
            _addingMesh = false;
            _addMeshState.Text = notice;
            if (node is EntityGuid created && _hierarchyRows.Any(row => row.Node == created)) SetSelection(created, true);
            UpdateAddMeshButton();
        });
    }

    private AssetSummary? SelectedManagedStaticGroup() => _assetTabs.SelectedIndex == 1 &&
        _assetBrowser.State == "Ready" && _assetBrowser.SelectionVisible &&
        _assetsList.SelectedItem is AssetSummary { Type: AssetType.Scene } asset && !asset.IsPrefab &&
        asset.Source.StartsWith("content:managed_", StringComparison.Ordinal) &&
        asset.Source.EndsWith("/source.gltf#scene", StringComparison.Ordinal) ? asset : null;

    private void UpdateStaticGroupReviewButton(bool available)
    {
        var selected = SelectedManagedStaticGroup();
        if (_staticGroupReviewIntent is { } intent &&
            (_worker is null || _referenceSessionFailed || selected?.Guid != intent.Scene ||
             !ReferenceEquals(_staticGroupReviewCatalog, _assetBrowser.Items)))
        {
            intent.Cancel();
            _staticGroupReviewWindow?.InvalidateReview();
        }
        _reviewStaticGroupButton.IsVisible = selected is not null;
        _reviewStaticGroupButton.IsEnabled = selected is not null && available && !_rebuildRunning && !_renameUnknown &&
            _staticGroupReviewWindow is null;
    }

    private void StartStaticGroupReview()
    {
        if (!_reviewStaticGroupButton.IsEnabled || _worker is not { } worker ||
            SelectedManagedStaticGroup() is not { } selected) return;
        var intent = new StaticGroupIntent(selected.Guid, _meshDocumentLifetime);
        _staticGroupReviewIntent = intent;
        _staticGroupReviewCatalog = _assetBrowser.Items;
        var dialog = new StaticGroupReimportWindow(EditorVisuals.AssetName(selected), intent,
            (mode, target, done) => worker.ReviewStaticGroup(mode, target, intent, done),
            review => ConfirmStaticGroupReview(worker, review, intent, selected));
        _staticGroupReviewWindow = dialog;
        dialog.Closed += (_, _) =>
        {
            _staticGroupReviewWindow = null;
            if (!_rebuildPending) _staticGroupReviewIntent = null;
            UpdateRebuildButtons();
        };
        UpdateRebuildButtons();
        _ = dialog.ShowDialog(this);
    }

    private bool ConfirmStaticGroupReview(EditorWorker worker, StaticGroupReview review, StaticGroupIntent intent, AssetSummary asset)
    {
        if (!ReferenceEquals(worker, _worker) || !intent.Current || review.Scene != asset.Guid ||
            _rebuildPending || _rebuildRunning || _renameUnknown ||
            (_activeAssetGeneration is { } active && active != review.Generation)) return false;
        _rebuildPending = true;
        _rebuildJob = null;
        _renameRequestContext = $"review {review.Id} for {asset.Guid}";
        _assetWriteLabel = "Static model reimport";
        _rebuildState.Text = "Confirming model update…";
        long task = _rebuildTask = _taskIssues.Begin("Reimport static model", EditorVisuals.AssetName(asset), asset.Guid);
        UpdateRebuildButtons();
        worker.ConfirmStaticGroupReimport(review, intent, (result, diagnostic, refusal) =>
        {
            if (!ReferenceEquals(worker, _worker)) return;
            CompleteAssetMutation(task, asset.Guid, result, diagnostic, refusal);
            _rebuildPending = false;
            _staticGroupReviewIntent = null;
            if (result is { IsOk: true, Value: { } job } && job.Asset == asset.Guid) ShowRebuild(job);
            else
            {
                _renameUnknown = refusal == TaskResult.Unknown || result is { IsOk: true };
                _rebuildState.Text = diagnostic ?? (result is { IsOk: true }
                    ? $"Outcome unknown for review {review.Id}. Check settlement before retrying."
                    : "Model reimport refused: " + result?.Error + ". Start a fresh review.");
            }
            UpdateRebuildButtons();
        });
        return true;
    }

}
