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
    private void TriggerRetryApply()
    {
        if (!_retryApply.IsEnabled || _worker is not EditorWorker worker) return;
        SetApplyEnabled(false);
        worker.RetryApply();
    }

    private void SetApplyEnabled(bool enabled)
    {
        _retryApply.IsEnabled = enabled;
        _statusRetryApply.IsEnabled = enabled;
        UpdateApplyEmphasis();
    }

    private void UpdateApplyEmphasis()
    {
        bool emphasized = WorkspacePresentation.ShouldEmphasizeApply(_lastApplyStatus, _retryApply.IsEnabled);
        _retryApply.Classes.Set("editor-primary", emphasized);
    }

    private Border BuildWorkspaceStatus(ToggleButton tasksToggle, ToggleButton statusToggle, ToggleButton diagnosticsToggle)
    {
        _connectionShort.FontSize = 11.5;
        _connectionShort.VerticalAlignment = VerticalAlignment.Center;
        _connectionShort.Margin = new Thickness(6, 0, 0, 0);
        _connectionBadge = new Button
        {
            Content = WorkspaceRow(_connectionDot, _connectionShort),
            MinHeight = 20, Height = 20, Padding = new Thickness(6, 0),
        };
        _connectionBadge.Classes.Add("workspace-command");
        AutomationProperties.SetName(_connectionBadge, "Connection status and details");
        _connectionBadge.Click += (_, _) => statusToggle.IsChecked = statusToggle.IsChecked != true;

        _statusDirtyDot.IsVisible = false;
        _statusDirtyDot.Margin = new Thickness(0, 0, 6, 0);
        _documentLine.FontSize = 11.5;
        _documentLine.TextWrapping = TextWrapping.NoWrap;
        _documentLine.TextTrimming = TextTrimming.CharacterEllipsis;
        _documentLine.VerticalAlignment = VerticalAlignment.Center;
        var docGroup = WorkspaceRow(_statusDirtyDot, _documentLine);

        _applySummary.FontSize = 11.5;
        _applySummary.VerticalAlignment = VerticalAlignment.Center;
        _applySummary.Margin = new Thickness(5, 0);
        _applyWarning.IsVisible = false;
        _applyOkIcon.IsVisible = false;
        _statusRetryApply.Classes.Add("status-error-action");
        AutomationProperties.SetName(_statusRetryApply, "Retry apply");
        _statusDetailsInline.Classes.Add("status-error-action");
        _statusDetailsInline.Margin = new Thickness(4, 0, 0, 0);
        AutomationProperties.SetName(_statusDetailsInline, "Status details");
        _statusDetailsInline.Click += (_, _) => statusToggle.IsChecked = statusToggle.IsChecked != true;

        _applyBand.Height = 22;
        _applyBand.Padding = new Thickness(6, 0);
        _applyBand.VerticalAlignment = VerticalAlignment.Center;
        var applyIcons = new Grid { Children = { _applyWarning, _applyOkIcon } };
        _applyBand.Child = EditorVisuals.Columns("Auto,*,Auto,Auto", applyIcons, _applySummary, _statusRetryApply, _statusDetailsInline);

        foreach (ToggleButton toggle in new[] { tasksToggle, diagnosticsToggle })
        {
            toggle.Classes.Add("workspace-command");
            toggle.MinHeight = 20;
            toggle.Height = 20;
            toggle.Padding = new Thickness(6, 0);
            AutomationProperties.SetName(toggle, toggle.Content?.ToString());
            ToolTip.SetTip(toggle, toggle.Content);
        }
        bool compactStatus = false;
        void UpdateStatusActions(bool compact)
        {
            tasksToggle.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
                EditorVisuals.WorkspaceLabel(EditorVisuals.Tasks, compact ? "" : "Tasks & Issues", null, 12, 11));
            diagnosticsToggle.ContentTemplate = new FuncDataTemplate<string>((_, _) =>
                EditorVisuals.WorkspaceLabel(EditorVisuals.Terminal, compact ? "" : "Diagnostics", null, 12, 11));
        }
        UpdateStatusActions(false);

        _statusApplyDivider = EditorVisuals.Divider(14);
        _statusEditToast.FontSize = 11;
        _statusEditToast.Foreground = EditorVisuals.Subtle;
        _statusEditToast.VerticalAlignment = VerticalAlignment.Center;
        _statusEditToast.Margin = new Thickness(8, 0, 4, 0);
        _statusEditToast.Bind(TextBlock.TextProperty, _editLine.GetObservable(TextBlock.TextProperty));
        var left = EditorVisuals.Columns("Auto,Auto,Auto,Auto,Auto,*",
            _connectionBadge, EditorVisuals.Divider(14), docGroup, _statusApplyDivider, _applyBand, _statusEditToast);
        var right = WorkspaceRow(tasksToggle, diagnosticsToggle);
        right.Margin = new Thickness(8, 0, 0, 0);
        var rail = EditorVisuals.Columns("*,Auto", left, right);
        var status = new Border
        {
            Background = EditorVisuals.Canvas,
            BorderBrush = EditorVisuals.Line,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(6, 0),
            Height = 26,
            Child = rail,
        };
        status.SizeChanged += (_, e) =>
        {
            bool next = e.NewSize.Width < 1160;
            if (next != compactStatus)
            {
                compactStatus = next;
                UpdateStatusActions(next);
            }
            _documentLine.MaxWidth = next ? 170 : 280;
            _applyBand.MaxWidth = Math.Max(160, e.NewSize.Width - right.Bounds.Width - (next ? 290 : 410));
        };
        return status;
    }

    private void PresentApply(ApplyStatus status, string text)
    {
        _lastApplyStatus = status;
        _marqueeApplyUnsettled = status is not (ApplyStatus.Idle or ApplyStatus.Applied);
        if (_marqueeApplyUnsettled) CancelMarquee();
        bool failed = status == ApplyStatus.Failed;
        bool applied = status == ApplyStatus.Applied;
        _applyWarning.IsVisible = failed;
        _applyOkIcon.IsVisible = applied;
        _statusRetryApply.IsVisible = failed;
        _statusDetailsInline.IsVisible = failed;
        _applyBand.Background = failed ? EditorVisuals.ApplyFailure : Brushes.Transparent;
        _applyBand.BorderBrush = failed ? EditorVisuals.ApplyFailureBorder : Brushes.Transparent;
        _applyBand.BorderThickness = new Thickness(failed ? 1 : 0);
        _applyBand.Padding = failed ? new Thickness(8, 0, 4, 0) : new Thickness(4, 0);
        _applySummary.Foreground = failed ? EditorVisuals.ErrorText : (applied ? EditorVisuals.Muted : _applyLine.Foreground);
        string cleaned = text.Trim();
        if (cleaned.StartsWith("apply: ", StringComparison.Ordinal)) cleaned = cleaned[7..];
        string firstClause = cleaned.Split(';', 2)[0].Split('·', 2)[0].Trim();
        _applySummary.Text = status switch
        {
            ApplyStatus.Failed => "Apply failed · " + (firstClause.StartsWith("failed: ", StringComparison.Ordinal)
                ? firstClause[8..] : firstClause),
            ApplyStatus.Applied => "Applied",
            ApplyStatus.Applying => "Applying…",
            ApplyStatus.PendingPaused => "Pending (paused)",
            ApplyStatus.NeedsApply => string.IsNullOrEmpty(firstClause) ? "Needs apply" : firstClause,
            ApplyStatus.Superseded => "Apply superseded",
            ApplyStatus.Unknown => "Apply status unknown",
            _ => "",
        };
        bool showApplyBand = failed || applied || !string.IsNullOrEmpty(_applySummary.Text);
        _applyBand.IsVisible = showApplyBand;
        if (_statusApplyDivider is not null) _statusApplyDivider.IsVisible = showApplyBand;
        ToolTip.SetTip(_applyBand, text);
        _retryApply.Content = failed ? "Retry Apply" : "Apply";
        UpdateApplyEmphasis();
    }

    private void SetupWorkspaceLayout(Grid grid, IReadOnlyList<TabItem> tabs)
    {
        if (_workspaceStore is not null)
        {
            try { _workspaceLayout = _workspaceStore.Read(); }
            catch (Exception e) when (SavedSceneWorkspace.IsLocalFailure(e))
            { SetWorkspaceFeedback("Layout settings unavailable. Using defaults.", e); }
        }

        WorkspaceSideWidths ActualSides() => new(grid.ColumnDefinitions[0].ActualWidth, grid.ColumnDefinitions[4].ActualWidth);
        void Reflow()
        {
            if (_workspaceSplitterDragging || _targetSize is not null || _workspaceLayout.Project(grid.Bounds.Width) is not { } layout) return;
            grid.ColumnDefinitions[0].Width = new(layout.Hierarchy);
            grid.ColumnDefinitions[2].Width = new(1, GridUnitType.Star);
            grid.ColumnDefinitions[4].Width = new(layout.Right);
        }
        void CommitWidths(WorkspaceSideWidths prior)
        {
            var actual = ActualSides();
            if (actual == prior || !actual.IsValid || _targetSize is not null) { Reflow(); return; }
            _workspaceLayout = _workspaceLayout with { Preferred = actual };
            Reflow();
            WriteWorkspaceLayout(store => store.SetWidths(actual), "Layout changed for this window. Settings could not be saved.");
        }
        grid.SizeChanged += (_, _) => Reflow();
        ScalingChanged += (_, _) => Dispatcher.UIThread.Post(Reflow, DispatcherPriority.Loaded);

        WorkspaceSideWidths? dragStart = null;
        foreach (var splitter in grid.Children.OfType<GridSplitter>())
        {
            splitter.Focusable = true;
            splitter.AddHandler(Thumb.DragStartedEvent, (_, _) =>
            {
                dragStart = ActualSides();
                _workspaceSplitterDragging = true;
                UpdateWorkspaceReset();
            }, handledEventsToo: true);
            splitter.AddHandler(Thumb.DragCompletedEvent, (_, _) =>
            {
                _workspaceSplitterDragging = false;
                if (dragStart is { } prior) AfterWorkspaceInput(() => CommitWidths(prior));
                dragStart = null;
                UpdateWorkspaceReset();
            }, handledEventsToo: true);
            splitter.AddHandler(KeyDownEvent, (_, e) =>
            {
                if (e.Key is not (Key.Left or Key.Right) || _workspaceSplitterDragging) return;
                var prior = ActualSides();
                AfterWorkspaceInput(() => CommitWidths(prior));
            }, RoutingStrategies.Tunnel);
        }

        if (_workspaceStore is null) return;
        WorkspaceTab desiredTab = _workspaceLayout.AvailableTab(_savedWorkspace is not null);
        _assetTabs.SelectedItem = tabs.First(tab => Equals(tab.Tag, desiredTab));

        foreach (var tab in tabs)
        {
            tab.AddHandler(PointerPressedEvent, (_, e) =>
            {
                if (e.GetCurrentPoint(tab).Properties.IsLeftButtonPressed)
                    AfterWorkspaceInput(() => CommitWorkspaceTab(tab));
            }, RoutingStrategies.Tunnel);
        }
        _assetTabs.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (!ReferenceEquals(e.Source, _assetTabs) && (e.Source is not TabItem tab || !tabs.Contains(tab))) return;
            if (e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.Enter or Key.Space)) return;
            var prior = _assetTabs.SelectedItem;
            var source = e.Source;
            bool activation = e.Key is Key.Enter or Key.Space;
            AfterWorkspaceInput(() =>
            {
                if (_assetTabs.SelectedItem is TabItem chosen && (!ReferenceEquals(chosen, prior) ||
                    (activation && ReferenceEquals(chosen, source)))) CommitWorkspaceTab(chosen);
            });
        }, RoutingStrategies.Tunnel);

        // Refuse before Button takes focus. A late click check cannot undo an
        // Inspector blur that has already settled the user's draft.
        _resetWorkspaceLayout.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!CanResetWorkspace())
            {
                UpdateWorkspaceReset();
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        _resetWorkspaceAction = () =>
        {
            if (!CanResetWorkspace()) { UpdateWorkspaceReset(); return; }
            ++_workspaceIntentEpoch;
            _workspaceLayout = default;
            Reflow();
            _assetTabs.SelectedItem = tabs[0];
            WriteWorkspaceLayout(store => store.Reset(), "Layout reset for this window. Settings could not be saved.");
        };
        _resetWorkspaceLayout.Click += (_, _) => _resetWorkspaceAction();
        UpdateWorkspaceReset();
    }

    private void AfterWorkspaceInput(Action apply)
    {
        long epoch = _workspaceIntentEpoch;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_shuttingDown && epoch == _workspaceIntentEpoch) apply();
        }, DispatcherPriority.Loaded);
    }

    private bool CanResetWorkspace() =>
        SyncOperations().CanResetWorkspace(_targetSize is not null, _savedAttempts.Busy) &&
        _referenceWindow is null && _materialWindow is null &&
        _assetBrowser.RenameIntent is null && _assetBrowser.MoveIntent is null && _assetBrowser.RemovalIntent is null;

    private void UpdateWorkspaceReset()
    {
        if (_workspaceStore is null) return;
        bool canReset = CanResetWorkspace();
        string tip = canReset ?
            "Restore the default pane widths and Inspector tab." : "Finish the current edit or gesture before resetting the layout.";
        _resetWorkspaceLayout.IsEnabled = canReset;
        ToolTip.SetTip(_resetWorkspaceLayout, tip);
        _toolbarResetLayout.IsEnabled = canReset;
        ToolTip.SetTip(_toolbarResetLayout, tip);
    }

    private void WriteWorkspaceLayout(Action<WorkspaceLayoutStore> write, string failure)
    {
        if (_workspaceStore is not { } store) return;
        try { write(store); SetWorkspaceFeedback(""); }
        catch (Exception e) when (SavedSceneWorkspace.IsLocalFailure(e)) { SetWorkspaceFeedback(failure, e); }
    }

    private void SetWorkspaceFeedback(string message, Exception? error = null)
    {
        _workspaceLayoutFeedback.Text = message;
        _workspaceLayoutFeedback.IsVisible = message.Length != 0;
        if (error is not null) _log.Write("workspace layout: " + error.Message);
    }

    private static void AddDocked(DockPanel parent, Control child, Avalonia.Controls.Dock side)
    {
        DockPanel.SetDock(child, side);
        parent.Children.Add(child);
    }

    private void OnSession(RuntimeProcess? runtime, SessionInfo session, double startMs, string? sessionPath,
        EditorWorker? prepared = null)
    {
        if (_shuttingDown) return;
        _recoveryWindow?.Close();
        CancelAxisScrub(restorePreview: false);
        CloseWorkspaceMenus();
        _recoveryView = null;
        _offeredRecovery = null;
        _recoveryUnknown = false;
        _reviewRecovery.IsVisible = false;
        _recoveryLine.Text = "";
        _taskIssues.Reset();
        _importTask = _rebuildTask = _materialTask = 0;
        foreach (var texture in _textureImports) texture.Task = 0;
        EndPreviewSession();
        LoseTextureConnection();
        _materialPoll.Stop(); _materialWindow?.Close(); _materialWindow = null;
        _locatedMaterial = _materialCopyOrigin = null;
        _publishedMaterialCopy = null;
        _materialPickArmed = false;
        _materialSettlement.LoseReceipt();
        _materialPolling = _materialCanWrite = _materialSupported = _materialLegacy = false; _materialSupportsMetallicRoughness = null; _materialSupportsOcclusion = null; _materialSupportsCombinedMaps = null;
        _materialReadTarget = null; _selectedMaterial = null; ++_materialReadEpoch;
        ResetReparent("");
        _reparentDocumentOpen = false;
        RetireAssetDrop();
        _worker?.Stop();
        _postProcessingPending = null;
        ShowPostProcessing(null, "Authoring session changed.");
        _renderDocAttached = false;
        _renderDocBusy = false;
        _renderDocRestarting = false;
        UpdateRenderDocButton();
        _viewportCameraIntent = 0;
        _cameraInitialized = _navigationSupported = _navigationReady = _navigationPending = false;
        _sceneProjection = null;
        ShowNavigationMessage(null);
        _selection.Select(null);
        ResetHierarchyView();
        ++_pickRequest;
        ClearBatchInspector();
        ++_saveAsRequest;
        _saveAsPending = false;
        _saveAs.IsEnabled = false;
        _saveAsState.Text = "";
        ++_newSceneRequest;
        _newScenePendingName = null;
        _newScene.IsEnabled = false;
        _newSceneState.Text = NewSceneHint();
        ++_meshRequest;
        _meshDocumentLifetime = 0;
        _canAddMeshToDocument = _addingMesh = false;
        _addMeshState.Text = "";
        ++_createRequest;
        _creatingObject = false;
        ++_duplicateRequest;
        _duplicating = false;
        _savingPrefab = false;
        ShowDuplicateState("");
        UpdateHierarchyActions();
        ++_referenceLaunch;
        _referenceWindow?.Close(); _referenceWindow = null;
        _referenceBusy = false; _referenceSessionFailed = false;
        _importPoll.Stop(); _importJob = null; _importPending = _importRunning = false;
        _importState.Text = "";
        UpdateImportButtons();
        _rebuildPoll.Stop(); _rebuildJob = null;
        _activeAssetGeneration = runtime?.Launch.AssetGeneration is { } named ? new GenerationId(AssetGuid.Parse(named)) : null;
        _renameDraftGeneration = null; _renameRequestContext = null; _renameUnknown = false;
        _rebuildPending = _rebuildRunning = false; _rebuildState.Text = "";
        _assetBrowser.Disconnect();
        ResetProjectScan();
        RenderAssets();
        ViewportWindow? window = _viewport.Window;
        if (runtime is not null && window is not null && session.Window is ulong child)
        {
            _ = window.BindOwnedRuntimeChild(child, runtime.Pid);
        }
        bool hosted = window?.RuntimeChildIsHosted() ?? false;
        _runtimeLine = runtime is null
            ? string.Format(CultureInfo.InvariantCulture, "attached to port {0} (unembedded control); logs in {1}", session.Port,
                            _workDirectory)
            : string.Format(CultureInfo.InvariantCulture,
                            "Runtime pid {0}, port {1}, child 0x{2:x} {3} ({4:F0} ms to listen); logs in {5}",
                            runtime.Pid, session.Port, session.Window ?? 0, hosted ? "hosted" : "NOT hosted",
                            startMs, _workDirectory);
        _log.Write(_runtimeLine);
        var posts = new SceneWorkerPosts(this);
        var worker = prepared ?? new EditorWorker(session, posts.Post, _log)
        {
            MeasureLatency = _measureLatency.IsChecked == true,
            SessionPath = sessionPath,
            Recorder = _recorder,
        };
        if (window is not null) worker.SetViewportExtent(window.Width, window.Height);
        worker.HostedVisibilityChanged += (state, unknown, notice) =>
        {
            if (!ReferenceEquals(_worker, worker) || _shuttingDown) return;
            PublishViewportVisibility(state, unknown, notice);
            if ((BistroTuningView || _activeBookmark is not null) && !BistroVisibilityAllowed)
                LeaveBistroView("Viewport settings changed. Restore them to return to the reference view.");
        };
        worker.PersistenceChanged += state =>
        {
            if (ReferenceEquals(_worker, worker) && !_shuttingDown) ShowDocumentState(state);
        };
        worker.RecoveryChanged += view =>
        {
            if (ReferenceEquals(_worker, worker) && !_shuttingDown) ShowRecovery(view);
        };
        worker.LeaveDocumentEvents += events =>
        {
            if (ReferenceEquals(_worker, worker)) ObserveDraftChanges(events);
        };
        worker.PostProcessingChanged += (view, notice) =>
        {
            if (ReferenceEquals(_worker, worker) && _postProcessingVisible && !_referenceSessionFailed && !_shuttingDown)
                ShowPostProcessing(view, notice);
        };
        if (_postProcessingVisible) worker.ShowPostProcessing(true);
        ShowGuideFeedback(null);
        worker.SetGuidesEnabled(_viewportGuides.IsChecked == true);
        worker.GuideFeedback += message =>
        {
            if (ReferenceEquals(_worker, worker) && !_referenceSessionFailed) ShowGuideFeedback(message);
        };
        if (window is not null) worker.SetViewportExtent(window.Width, window.Height);
        worker.NavigationChanged += state =>
        {
            if (!ReferenceEquals(_worker, worker) || state.Intent != _viewportCameraIntent) return;
            RetireViewportOleTarget(expireRelease: true);
            _navigationPending = false;
            _navigationSupported = state.Supported;
            _navigationReady = state.ProjectionReady;
            _sceneProjection = state.EditorCamera is null ? state.SceneCamera : null;
            if (state.EditorCamera is EditorCamera current) _camera = current;
            else if (_sceneProjection is CameraPose scenePose) _camera.SeedNavigation(scenePose);
            ++_pickRequest;
            ShowNavigationMessage(state.Message);
            ObserveBistroNavigation(state);
            UpdateViewportNavigationActions();
        };
        worker.Connected += snapshot =>
        {
            if (!ReferenceEquals(_worker, worker)) return;
            _previewSession = session;
            _bistroBuiltIn = session.Scene.ToString() == BistroReferenceView.BistroScene;
            _renderDocAttached = worker.RenderDocAttached;
            _giDebugSupported = worker.SupportsGiDebugView;
            _giState = null;
            OnConnected(snapshot);
            UpdatePlaytestControls();
            UpdateRenderDocButton();
            UpdateGiDebugMenu();
            RefreshGiDebugState();
            SyncPreviewSelection();
            _newSceneSessionReady = true;
            UpdateNewSceneButton();
            UpdateRebuildButtons();
            if (_assetTabs.SelectedIndex == 1)
            {
                QueryMaterial();
                QueryTexture();
                LoadAssets();
                if (_projectVisible) RefreshProject();
            }
        };
        worker.PlaytestChanged += (intent, status, message) =>
        {
            if (ReferenceEquals(_worker, worker)) OnPlaytestChanged(intent, status, message);
        };
        worker.Failed += message =>
        {
            if (!ReferenceEquals(_worker, worker)) return;
            if (PlaytestActive) FinishPlaytest("Playtest connection lost. Verify the current session.", false);
            _postProcessingPending = null;
            ShowPostProcessing(null, "Authoring session unavailable.");
            _renderDocAttached = false;
            _renderDocBusy = false;
            _renderDocRestarting = false;
            _giDebugSupported = false;
            _giState = null;
            UpdateRenderDocButton();
            UpdateGiDebugMenu();
            LeaveBistroView();
            ShowDocumentState(new(DocumentAvailability.Unavailable, Diagnostic: message));
            _cameraInitialized = _navigationReady = _navigationPending = false;
            ShowNavigationMessage(message);
            UpdateViewportNavigationActions();
            EndPreviewSession();
            _referenceSessionFailed = true;
            ResetSelectionHistory();
            PublishViewportVisibility(null, false, "Temporary viewport settings cleared on disconnect.");
            CancelAlignment("Alignment connection closed. Inspect the document before retrying a sent confirmation.");
            UpdateAlignmentControls();
            _taskIssues.Disconnect();
            ++_hierarchyScrollIntent;
            ShowGuideFeedback("Session unavailable.");
            ResetReparent(_reparentPending ? "Reparent interrupted. Inspect the document before retrying." : null);
            _reparentDocumentOpen = false;
            LoseTextureConnection();
            _materialSettlement.LoseReceipt();
            _materialPolling = _materialCanWrite = _materialSupported = _materialLegacy = false; _materialSupportsMetallicRoughness = null; _materialSupportsOcclusion = null; _materialSupportsCombinedMaps = null; _materialPoll.Stop();
            ShowMaterialState();
            if (_newScenePendingName is not null)
            {
                _newSceneState.Text = "New Scene was not sent: the authoring session disconnected.";
                _newScenePendingName = null;
            }
            UpdateNewSceneButton();
            if (_saveAsPending) _saveAsState.Text = "Save As interrupted. Inspect the destination and confirm settlement before retrying.";
            _saveAsPending = false;
            ++_saveAsRequest;
            UpdateSaveAsButton();
            if (_addingMesh) _addMeshState.Text = "Add interrupted. Inspect the document on reconnect before retrying.";
            RetireAssetDrop();
            _addingMesh = false;
            ++_meshRequest;
            if (_duplicating) ShowDuplicateState("Duplicate interrupted. Inspect the document on reconnect before retrying.");
            _duplicating = false;
            ++_duplicateRequest;
            UpdateHierarchyActions();
            _importPoll.Stop();
            if (_importPending || _importRunning)
                _importState.Text = _importJob is ImportId importId ? $"Import {importId} outcome unknown." : "Import admission unknown.";
            _importPending = _importRunning = false;
            UpdateImportButtons();
            _rebuildPoll.Stop();
            if (_rebuildPending || _rebuildRunning)
            {
                _renameUnknown = _renameRequestContext is not null;
                _rebuildState.Text = _renameRequestContext is string target
                    ? (_rebuildJob is RebuildId renameJob
                        ? $"{_assetWriteLabel} {target}, job {renameJob}: outcome unknown. Retain the ID and query after reconnecting."
                        : $"{_assetWriteLabel} {target}: outcome unknown. Inspect the workspace and generations; confirm settlement before retrying.")
                    : _rebuildJob is RebuildId job
                        ? $"Rebuild {job} outcome unknown. Check its status before retrying."
                        : "Rebuild admission unknown. Inspect the latest job before retrying; it may belong to another client.";
            }
            _rebuildPending = _rebuildRunning = false;
            _operations.ClearOnDisconnect();
            _assetBrowser.CancelRemoval();
            UpdateRebuildButtons();
            SetApplyEnabled(false); _allowGizmoPreview = false; _gizmoGrab = null; _gizmoPlaneGrab = null;
            _groupGrab = null;
            _gizmoShown = null;
            SetGroupControls(false);
            _referenceWindow?.Invalidate("the session failed");
            _referenceBusy = false; ++_referenceLaunch; UpdateReferenceButtons();
            _selection.Select(null);
            ++_pickRequest;
            SyncHierarchySelection(scroll: false);
            ClearBatchInspector();
            _inspectorPanel.Children.Clear();
            if (!_assetBrowser.InterruptReferences()) _assetBrowser.Disconnect();
            ResetProjectScan();
            RenderAssets();
            _transportState.Text = "Disconnected";
            UpdateTransportIndicator();
            _runtimeLine = "session failed: " + message;
            UpdateStatus();
        };
        worker.Picked += pick => { if (ReferenceEquals(_worker, worker)) OnPicked(pick); };
        worker.HierarchyChanged += snapshot =>
        {
            if (ReferenceEquals(_worker, worker) && !_referenceSessionFailed &&
                snapshot.Lifetime == worker.MeshDocumentLifetime) OnHierarchyChanged(snapshot);
        };
        worker.InspectorChanged += snapshot =>
        {
            if (ReferenceEquals(_worker, worker)) OnInspectorChanged(snapshot);
        };
        worker.AssetReferenceInvalidated += (request, reason) =>
        {
            if (ReferenceEquals(_worker, worker) && _referenceWindow?.Target.Request == request)
                _referenceWindow.Invalidate(reason);
        };
        worker.BatchInspectorChanged += snapshot =>
        {
            if (!ReferenceEquals(_worker, worker)) return;
            if (_leaveInProgress && _leaveInput is not null && !_leaveInputStale)
                _leaveBatchDeferred = snapshot;
            else OnBatchInspectorChanged(snapshot);
        };
        worker.HistoryChanged += history =>
        {
            if (!ReferenceEquals(_worker, worker)) return;
            ObserveSceneHistoryForCombinedUndo(history);
        };
        worker.GizmoChanged += snapshot =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed) return;
            _gizmoShown = snapshot;
            UpdateHierarchyActions();
        };
        worker.GroupGrabEnded += id =>
        {
            if (!ReferenceEquals(_worker, worker) || _groupGrab is not { } grab || grab.Id != id) return;
            _groupGrab = null;
            CancelViewportNavigation();
        };
        worker.CommitApplied += (ms, state) => _editLine.Text = string.Format(CultureInfo.InvariantCulture, "{0} -- committed, applied in {1:F0} ms", _editLine.Text, ms);
        worker.ApplyTaskObserved += (lifetime, target, update) =>
        {
            if (ReferenceEquals(_worker, worker))
                _taskIssues.ObserveApply(lifetime, target?.SourcePath ?? "Current authoring document", target?.Scene, update);
        };
        worker.MeshDocumentReopened += lifetime =>
        {
            if (ReferenceEquals(_worker, worker)) _taskIssues.RetireDocuments(lifetime);
        };
        worker.ApplyStateChanged += (status, text) =>
        {
            if (!ReferenceEquals(_worker, worker)) return;
            _bistroApplyBlocked = status is ApplyStatus.Applying or ApplyStatus.PendingPaused or ApplyStatus.Unknown;
            UpdateViewportNavigationActions();
            _applyLine.Text = "apply: " + text;
            _applyLine.Foreground = status switch
            {
                ApplyStatus.Applied => EditorVisuals.Success,
                ApplyStatus.Failed => EditorVisuals.Error,
                ApplyStatus.Superseded or ApplyStatus.Unknown or ApplyStatus.NeedsApply => EditorVisuals.Warning,
                _ => EditorVisuals.Muted,
            };
            PresentApply(status, text);
        };
        worker.ApplyControlsChanged += (canApply, canPreview) =>
        {
            if (!ReferenceEquals(_worker, worker)) return;
            SetApplyEnabled(canApply); _allowGizmoPreview = canPreview;
            if (!canPreview)
            {
                _gizmoGrab = null;
                _gizmoPlaneGrab = null;
                if (_selection.Nodes.Count < 2) _gizmoShown = null;
            }
            UpdateAddMeshButton();
            UpdateHierarchyActions();
        };
        // Plan 0068 M6 (Spec 0068 R9): the transport follows the play state -- Step runs a frame while paused.
        worker.PlayStateChanged += playing =>
        {
            if (!ReferenceEquals(_worker, worker)) return;
            _transportState.Text = playing ? "Running" : "Paused";
            _lastTransportRunning = playing;
            UpdatePlaytestControls();
            UpdateTransportIndicator();
            UpdateViewportNavigationActions();
        };
        worker.EditNotice += text => _editLine.Text = text;
        worker.DocumentOpened += info =>
        {
            if (!ReferenceEquals(_worker, worker)) return;
            _playtestStartCamera = null;
            _reparentDocumentOpen = info is not null;
            _viewportGuides.IsEnabled = _reparentDocumentOpen;
            _prefabSyncSupported = info?.SupportsPrefabSync == true;
            _canAddMeshToDocument = info?.Provenance == Atlantis.Gameplay.Authoring.Provenance.HandAuthored;
            UpdateAlignmentControls();
            UpdateAddMeshButton();
            UpdateHierarchyActions();
            UpdateSaveAsButton();
            _applyLine.Text = info is null ? "authoring: no document" :
                "authoring: " + info.NodeCount + " nodes (" + info.Provenance + (info.Provenance == Atlantis.Gameplay.Authoring.Provenance.Imported ? ", edits apply but cannot be saved" : "") + ")";
            _applyLine.Foreground = EditorVisuals.Muted;
            PresentApply(ApplyStatus.Idle, info is null ? "No document" : "");
        };
        worker.MeshDocumentReopened += lifetime =>
        {
            if (!ReferenceEquals(_worker, worker)) return;
            _bistroOptIn = null;
            if (_bistroView is not null) LeaveBistroView("Document changed. Select a reference view again.");
            if (_creatingObject) _editLine.Text = "Scene reopened. Inspect the document before retrying creation.";
            ++_createRequest;
            _creatingObject = false;
            ++_meshRequest;
            _meshDocumentLifetime = lifetime;
            CloseWorkspaceMenus();
            CancelAlignment("Document reopened.");
            ++_pickRequest;
            ReloadGameplayComponentsForCurrentScene();
            ClearBatchInspector();
            if (_selection.Nodes.Count > 0) SetSelection(null, false);
            ResetHierarchyView();
            ResetReparent(_reparentPending || _siblingMovePending || _pickedUp is not null || _hierarchyDrag is not null
                ? "Scene reopened. Inspect the document before retrying the move." : null);
            if (_saveAsPending)
            {
                ++_saveAsRequest;
                _saveAsPending = false;
                _saveAsState.Text = "Document reopened. Inspect the destination if the copy was already sent.";
                UpdateSaveAsButton();
            }
            RetireAssetDrop();
            _addingMesh = false;
            _addMeshState.Text = "Scene reopened.";
            UpdateAddMeshButton();
            if (_duplicating) ShowDuplicateState("Scene reopened. Inspect the document before retrying.");
            ++_duplicateRequest;
            _duplicating = false;
            _operations.ClearOnSceneReopen();
            UpdateHierarchyActions();
        };
        worker.NodesDestroyed += nodes =>
        {
            if (!ReferenceEquals(_worker, worker)) return;
            if (_selection.Nodes.Any(nodes.Contains))
            {
                _selection.Set(_selection.Nodes.Where(node => !nodes.Contains(node)));
                PublishSelection(scroll: false);
            }
            if (!_reparentPending && (_pickedUp ?? _hierarchyDrag?.Source) is { } source && nodes.Contains(source.Node))
            {
                ResetReparent("Reparent cancelled: the source was deleted.");
                UpdateHierarchyActions();
            }
        };
        worker.NodeCreatedByEditor += node => SetSelection(node, true);
        worker.CameraAcked += ack =>
        {
            _cameraLine = string.Format(CultureInfo.InvariantCulture, "camera: input->ack {0:F1} ms{1} ({2} coalesced)",
                                        ack.InputToAckMs,
                                        ack.InputToFrameMs is double f ? string.Format(CultureInfo.InvariantCulture, ", input->frame {0:F1} ms", f) : "",
                                        ack.Coalesced);
            UpdateStatus();
        };
        worker.Measured += times =>
        {
            _measureLine = "frame times: " + times;
            UpdateStatus();
        };
        _worker = worker;
        PublishViewportVisibility(null, false, null);
        if (hosted)
        {
            _visibilityBusy = true;
            worker.ProbeHostedVisibility();
        }
        if (prepared is null)
        {
            posts.Publish(worker);
            worker.Start();
        }
        UpdateStatus();
    }

    private void OnConnected(SceneSnapshot scene)
    {
        _scene = scene;
        _transportState.Text = _pause.IsEnabled ? "Running" : "Paused";
        UpdateTransportIndicator();
        if (scene.ScenePose is CameraPose pose) _camera.Reset(pose);
        else _camera.Reset(new CameraPose(new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 2, 10, 1 }, CameraLens.Default));
        _cameraInitialized = true;
        UpdateViewportNavigationActions();
        if (_recorder is not null && _selection.Node is null && scene.FirstRenderable is EntityGuid first)
        {
            SetSelection(first, true);  // the drag's default subject
        }
        if (_options.DriveDrags > 0) StartDriver();
        if (_options.MeasureOverlay) StartOverlayMeasurement();
        UpdateStatus();
    }

    // Plan 0066 M6: the Viewport sized (--viewport, else maximized), then, once the scene has settled, the overlay
    // measurement of the entity under PickNdc from the scene camera.
    private void OnUiTick()
    {
        long now = Stopwatch.GetTimestamp();
        if (!PlaytestActive && !_leaveInProgress && !_recoveryDecision && _viewportNav.IsFlyActive &&
            (_navigationReady || _navigationPending))
        {
            double dt = _lastFlyTick == 0 ? 0.016 : Stopwatch.GetElapsedTime(_lastFlyTick, now).TotalSeconds;
            _lastFlyTick = now;
            if (_viewportNav.FlyTick(dt, NavigationSpeed) is ViewportMotion fly)
                MoveViewport(fly, now, keepFeedback: true);
        }
        double gap = Stopwatch.GetElapsedTime(_lastUiTick, now).TotalMilliseconds;
        _uiGaps.Add(gap);
        if (_scene is not null) _recorder?.UiGap(now, gap);  // from the connection on: startup is not idle
        _lastUiTick = now;
        if (Stopwatch.GetElapsedTime(_uiWindowStart, now).TotalSeconds < 2.0) return;
        _uiWindowStart = now;
        FrameTimes gaps = FrameSampler.Summarize(_uiGaps, 0);
        _uiGaps.Clear();
        _uiLine = string.Format(CultureInfo.InvariantCulture, "UI tick gaps (2 s): p95 {0:F1} ms, max {1:F1} ms", gaps.P95Ms, gaps.MaxMs);
        _log.Write(string.Format(CultureInfo.InvariantCulture, "ui ticks {0} p95 {1:F1} ms max {2:F1} ms", gaps.Frames, gaps.P95Ms, gaps.MaxMs));
        UpdateStatus();
    }

    private void ShowRecovery(RecoveryObservation view)
    {
        _recoveryView = view;
        if (_recoveryUnknown) return;
        var status = view.Status;
        var pending = status?.Copy is { Pending: true };
        _reviewRecovery.Content = "Review Recovery Copy";
        _reviewRecovery.IsVisible = pending;
        _recoveryLine.Text = pending ? "An earlier recovery copy awaits a decision. New edits cannot replace it."
            : status?.Capture switch
            {
                Doc.RecoveryCapture.Writing => status.ProtectedRevision is ulong saved
                    ? $"Writing recovery copy · revision {saved} protected" : "Writing recovery copy",
                Doc.RecoveryCapture.Failed => status.ProtectedRevision is ulong durable
                    ? $"Recovery write failed · revision {durable} protected" : "Recovery copy unavailable: storage or file error.",
                Doc.RecoveryCapture.Unavailable => "Recovery storage unavailable on this Runtime.",
                _ => status?.ProtectedRevision is ulong revision ? $"Recovery copy protects revision {revision}"
                    : view.Refusal == Doc.RecoveryError.Unsupported ? "Recovery copies are unsupported on this Runtime." : "",
            };
        if (pending) Dispatcher.UIThread.Post(async () => await ReviewRecovery(automatic: true));
    }

    private async Task ReviewRecovery(bool automatic = false)
    {
        if (_leaveInProgress || _recoveryDecision || _shuttingDown || _savedAttempts.Busy || _referenceBusy ||
            _materialWindow is not null || _worker is not { LeaveEditingAvailable: true } worker ||
            _recoveryView is not { Document: { } document, Status.Copy: { Pending: true } copy } ||
            document.Token != _documentState.State?.Token) return;
        if (CurrentSceneInput() is not null || _batchDraft is not null || HasActiveSingleGizmo || _groupGrab is not null)
        {
            if (!automatic) _recoveryLine.Text = "Finish or cancel the active scene edit before reviewing recovery.";
            return;
        }
        if (automatic && _offeredRecovery == (document.Token.DocumentId, copy.Id)) return;
        _offeredRecovery = (document.Token.DocumentId, copy.Id);
        CancelViewportNavigation();
        _recoveryDecision = true;
        _pendingInspectorBlur = null;
        _assetDrag?.Cancel();
        var origin = FocusManager?.GetFocusedElement() as Control;
        var content = Content as Control;
        var lifetime = worker.MeshDocumentLifetime;
        bool Current() => ReferenceEquals(worker, _worker) && !_shuttingDown;
        bool SameDocument() => Current() && lifetime == worker.MeshDocumentLifetime &&
            _documentState.State?.Token == document.Token;
        try
        {
            var dialog = new SceneRecoveryWindow(document, copy, () => SameDocument()
                ? worker.PreviewRecovery(document.Token, copy.Id)
                : Task.FromResult(new RecoveryObservation(Refusal: Doc.RecoveryError.StaleDocument)));
            _recoveryWindow = dialog;
            var choice = await dialog.ShowDialog<RecoveryChoice>(this);
            if (choice == RecoveryChoice.Later || !Current()) return;
            if (!SameDocument())
            {
                _recoveryLine.Text = "The document changed. Review the current recovery copy before choosing again.";
                return;
            }
            _recoveryLine.Text = "Settling the recovery decision…";
            _reviewRecovery.IsEnabled = false;
            if (content is not null) content.IsEnabled = false;
            var result = await worker.ResolveRecovery(document, copy.Id, choice == RecoveryChoice.Restore);
            if (!Current()) return;
            if (result.Receipt is not null)
            {
                _recoveryLine.Text = choice == RecoveryChoice.Restore
                    ? "Recovery restored. Use Apply or Save explicitly."
                    : "Recovery copy discarded. Reopen from Source if the official file changed after this document opened.";
                _reviewRecovery.IsVisible = false;
                _editLine.Text = _recoveryLine.Text;
            }
            else
            {
                _recoveryUnknown = result.Unknown;
                _reviewRecovery.IsVisible = true;
                _reviewRecovery.Content = result.Unknown ? "Check Original Recovery" : "Review Recovery Copy";
                _recoveryLine.Text = result.Diagnostic ?? $"Recovery refused ({result.Refusal}). Review the current document and copy.";
            }
        }
        finally
        {
            _recoveryWindow = null;
            _recoveryDecision = false;
            _reviewRecovery.IsEnabled = true;
            if (content is not null) content.IsEnabled = true;
            if (Current() && origin is { IsEffectivelyEnabled: true } && TopLevel.GetTopLevel(origin) == this) origin.Focus();
            if (Current() && _savedWorkspace is not null) UpdateSavedSceneButtons();
        }
    }

    private void ShowDocumentState(DocumentObservation state)
    {
        UpdateWorkspaceReset();
        RefreshGroupAsset();
        var previous = _documentState;
        _documentState = state;
        ObserveBookmarkDocument(previous, state);
        ObserveSceneStatistics();
        UpdateViewportNavigationActions();
        EnsureGameplayComponentsLoaded(state.State?.Source, forceReload: false);
        bool draft = _sceneInput is not null || _batchDraft is not null || _postProcessingDraft is not null ||
            _leaveInput is not null && !_leaveInputStale;
        bool dirty = state.State?.Dirty == true || IsGameplayComponentsDirty;
        if (_activeSavedScene is null && _options.Scene is null &&
            SceneNameFromSource(state.State?.Source) is { } resolvedName && resolvedName != _sceneDisplayName)
        {
            _sceneDisplayName = resolvedName;
            Title = "Atlantis Editor · " + _sceneDisplayName;
            ShowWorkspaceSceneName(_sceneDisplayName);
            _activeWorkspaceScene.Text = "Current scene: " + _sceneDisplayName;
        }
        UpdateTitleDirtyIndicator(dirty);
        _statusDirtyDot.IsVisible = dirty || draft || _draftProtection.Stale is not null || _postProcessingStale is not null;
        _documentLine.Text = state.Title + (IsGameplayComponentsDirty ? " · Components modified" : "") + (draft ? " · Unsubmitted input" : "") +
            (_draftProtection.Stale is not null || _postProcessingStale is not null ? " · Stale input" : "");
        ToolTip.SetTip(_documentLine, state.State?.Source ?? state.Diagnostic);
        _reopen.Content = state.State is null && state.Diagnostic is null && state.Availability == DocumentAvailability.Known
            ? "Open Source" : "Reopen from Source";
        _reopen.IsEnabled = !_leaveInProgress && state.Availability == DocumentAvailability.Known &&
            state.Diagnostic is null && _worker?.LeaveEditingAvailable == true;
        ToolTip.SetTip(_reopen, state.Availability == DocumentAvailability.Legacy ? state.Diagnostic : "Ctrl+Shift+R");
        if (_savedWorkspace is not null) UpdateSavedSceneButtons();
    }

    private static string InitialSceneDisplayName(EditorOptions options)
    {
        if (!string.IsNullOrEmpty(options.Scene)) return options.Scene;
        if (options.SceneGuid is { Length: > 0 } guid)
            return guid.Length >= 8 ? guid[..8] : guid;
        return "integrated_showcase_demo";
    }

    private static string? SceneNameFromSource(string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath)) return null;
        string file = Path.GetFileName(sourcePath);
        string? parent = Path.GetFileName(Path.GetDirectoryName(sourcePath));
        if (string.Equals(file, "scene.scene.txt", StringComparison.OrdinalIgnoreCase) &&
            parent is { Length: > 5 } && parent.StartsWith("save_", StringComparison.Ordinal))
            return parent[5..];
        if (file.EndsWith(".scene.txt", StringComparison.OrdinalIgnoreCase) && file.Length > ".scene.txt".Length)
            return file[..^".scene.txt".Length];
        return Path.GetFileNameWithoutExtension(file) is { Length: > 0 } stem ? stem : null;
    }

    private SceneInput CaptureInput(TextBox box, string key, TypeId? component, FieldId? field, string text) =>
        new(box, new DocumentDraft(key, text, _selection.Nodes.ToArray(), component, field), box.CaretIndex,
            box.SelectionStart, box.SelectionEnd);

    private SceneInput? CurrentSceneInput()
    {
        if (PostProcessingInput() is { } postProcessing) return postProcessing;
        if (_batchDraft is { } batch && batch.Text != batch.Field.Field.Text &&
            _batchInputs.TryGetValue(batch.Field.Field.Path, out var box))
        {
            var field = batch.Field.Field;
            return CaptureInput(box, field.Path, field.Component, field.Field.Id, batch.Text);
        }
        return _sceneInput;
    }

    private void TrackSceneInput(TextBox box, string key, TypeId? component, FieldId? field, Func<string> baseline)
    {
        box.PropertyChanged += (_, change) =>
        {
            if (change.Property != TextBox.TextProperty || box.IsReadOnly || _leaveInProgress ||
                (!box.IsFocused && _sceneInput?.Box != box)) return;
            string text = box.Text ?? "";
            _sceneInput = text == baseline() ? null : CaptureInput(box, key, component, field, text);
            if (_sceneInput is not null)
            {
                CancelAlignment("Finish the current draft before aligning.");
                _assetDrag?.Cancel();
            }
            ShowDocumentState(_documentState);
        };
    }

    private void DeferInspectorBlur(TextBox box, Action settle)
    {
        if (PlaytestActive || _leaveArmed || _leaveInProgress || _recoveryDecision || _shuttingDown) return;
        void SettleIfCurrent()
        {
            if (PlaytestActive || _leaveArmed || _leaveInProgress || _recoveryDecision || _shuttingDown || !IsActive ||
                (_reopen.IsFocused || _reviewRecovery.IsFocused || _resetWorkspaceLayout.IsFocused ||
                    _toolbarResetLayout.IsFocused ||
                    _selectionBack.IsFocused || _selectionForward.IsFocused || _boxSelect.IsFocused ||
                    _namedSelectionsAction.IsFocused || _savedOpenHere.IsFocused || _play.IsFocused) && _sceneInput?.Box == box) return;
            if (TopLevel.GetTopLevel(box) != this) return;
            if (ReferenceEquals(_sceneInput?.Box, box)) _sceneInput = null;
            settle();
            ShowDocumentState(_documentState);
        }
        // An ordinary focus destination settles this before its action. An
        // ambiguous native blur waits for the Closing route to claim the draft.
        Action pending = SettleIfCurrent;
        _pendingInspectorBlur = pending;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_pendingInspectorBlur, pending)) SettleInspectorBlur();
        }, DispatcherPriority.Background);
    }

    private void SettleInspectorBlur()
    {
        var pending = _pendingInspectorBlur;
        _pendingInspectorBlur = null;
        pending?.Invoke();
    }

    private void ObserveDraftChanges(IReadOnlyList<Doc.Event> events)
    {
        var input = _leaveInProgress ? (_leaveInputStale ? null : _leaveInput) : CurrentSceneInput();
        if (input is not null && input.Box == _postProcessingDraftBox)
        {
            if (events.Any(e => e is not Doc.Applied))
                ShowPostProcessing(null, "The document changed. Review the active camera before editing.");
            return;
        }
        if (input is null || !_draftProtection.Observe(input.Draft, events)) return;
        _invalidatedInput = input.Box;
        input.Box.IsReadOnly = true;
        _pendingInspectorBlur = null;
        _sceneInput = null;
        _batchDraft = null;
        if (_leaveInput is not null) _leaveInputStale = true;
        _leaveDialog?.ShowDraft(LeaveDraftSummary());
        ShowDocumentState(_documentState);
    }

    private string? LeaveDraftSummary()
    {
        string? stale = _draftProtection.Stale is { } copy ? $"Stale input (copy only) · {copy.Key}\n{copy.Text}" : null;
        if (_postProcessingStale is { } postProcessing)
        {
            string text = $"Stale input (copy only) · {postProcessing.View.Label} · {postProcessing.Input.Field.Path}\n{postProcessing.Text}";
            stale = stale is null ? text : stale + "\n\n" + text;
        }
        if (_leaveInputStale || _leaveInput is not { } active) return stale;
        string current = $"Unsubmitted input · {active.Draft.Key}\n{active.Draft.Text}";
        return stale is null ? current : stale + "\n\n" + current;
    }

    private async Task AskToLeave(bool reopen, SceneSwitchIntent? transfer = null,
        Func<EditorWorker, Task<bool>>? onRenderDocRestart = null, string? restartConsequence = null)
    {
        if (_leaveInProgress || _recoveryDecision || _shuttingDown || (_savedAttempts.Busy && transfer is null)) return;
        _leaveArmed = false;
        _assetDrag?.Cancel();
        _leaveInProgress = true;
        _pendingInspectorBlur = null;
        var worker = _worker;
        var originalFocus = FocusManager?.GetFocusedElement();
        _leaveInput = CurrentSceneInput();
        if (_leaveInput is { } input)
            _leaveInput = input with { Caret = input.Box.CaretIndex, Start = input.Box.SelectionStart, End = input.Box.SelectionEnd };
        _leaveInputStale = false;
        if (_groupGrab is not null) CancelGroupGesture();
        if (HasActiveSingleGizmo)
        {
            worker?.CancelGizmoForLeave();
            _gizmoGrab = null;
            _gizmoPlaneGrab = null;
        }
        CancelViewportNavigation();
        var content = Content as Control;
        if (content is not null) content.IsEnabled = false;
        ShowDocumentState(_documentState);
        DocumentLeaveWindow? dialog = null;
        Task? dialogExit = null;
        bool closed = false, reopened = false, switched = false, mustConfirm = false, savedForSwitch = false;
        bool unknown = false, checkedUnknown = false;
        Doc.DocumentState? attempted = null;
        bool attemptedSave = false;
        string? notice = null;

        bool Current() => !_shuttingDown && ReferenceEquals(_worker, worker);
        async Task<DocumentObservation> Read()
        {
            if (worker is null) return _documentState;
            return worker.LeaveEditingAvailable ? await worker.ReviewDocument() : await worker.CheckOriginalDocument();
        }

        try
        {
            var reviewed = await Read();
            while (Current())
            {
                if (reopen && reviewed.Availability == DocumentAvailability.Legacy) break;
                bool prompt = mustConfirm || _postProcessingStale is not null || IsGameplayComponentsDirty ||
                    _draftProtection.RequiresConfirmation(reviewed, _leaveInput is not null && !_leaveInputStale);
                var choice = LeaveChoice.Discard;
                if (prompt)
                {
                    if (dialog is null)
                    {
                        dialog = new DocumentLeaveWindow(reopen, transfer?.Identity.Name);
                        _leaveDialog = dialog;
                        dialogExit = dialog.ShowDialog(this);
                    }
                    bool unavailable = reviewed.Availability != DocumentAvailability.Known;
                    bool live = worker?.LeaveEditingAvailable == true;
                    bool canWrite = live && (!unknown || checkedUnknown);
                    bool canContinue = !unavailable && (reopen ? reviewed.State is not null && canWrite : !unknown || checkedUnknown);
                    if (transfer is not null) canContinue &= live && reviewed.Diagnostic is null;
                    bool anyway = transfer is null && onRenderDocRestart is null && !reopen && (unavailable || unknown && !live && !checkedUnknown);
                    string consequence = transfer is not null
                        ? "The current scene stays open until " + transfer.Identity.Name + " is ready."
                        : onRenderDocRestart is not null
                            ? (restartConsequence ?? "Restarting the Runtime with RenderDoc enabled replaces the running session.")
                            : reopen ? "Reopen replaces the current document and clears its undo history."
                            : _options.AttachSession is null ? "Closing stops this Editor’s Runtime."
                            : "Closing leaves the attached Runtime and shared document running.";
                    string summary = (reviewed.State?.Source is string source ? source + "\n" : "") + reviewed.Title + "\n" + consequence;
                    choice = await dialog.Ask(summary, notice ?? reviewed.Diagnostic, LeaveDraftSummary(),
                        (canWrite && reviewed.Writable && reviewed.State?.Dirty == true) || IsGameplayComponentsDirty, canContinue,
                        worker is not null, reopen, anyway, switching: transfer is not null);
                    if (!Current() || choice == LeaveChoice.Cancel)
                    {
                        if (transfer is not null) _savedOpenResult.Text = savedForSwitch ? "Saved the original scene. Switch canceled." : "Switch canceled.";
                        break;
                    }
                    if (choice == LeaveChoice.Check)
                    {
                        reviewed = await Read();
                        checkedUnknown = reviewed.Availability == DocumentAvailability.Known;
                        if (unknown && attempted is { } target && checkedUnknown)
                        {
                            notice = attemptedSave && reviewed.ProvesSaved(target.Token)
                                ? "The reviewed content is saved. Confirm again to continue."
                                : !attemptedSave && reviewed.State is { } opened && opened.Token.DocumentId != target.Token.DocumentId
                                    ? "The document was replaced. Confirm again against the current document."
                                    : "The previous operation remains unconfirmed. Review the current state before continuing.";
                        }
                        else notice = reviewed.Diagnostic;
                        continue;
                    }
                }

                var latest = await Read();
                if (!Current()) break;
                if (transfer is not null ? latest != reviewed : !latest.Matches(reviewed))
                {
                    reviewed = latest;
                    mustConfirm = true;
                    checkedUnknown = false;
                    notice = "The document changed. Review the current state and choose again.";
                    continue;
                }
                if (choice == LeaveChoice.CloseAnyway)
                {
                    closed = true;
                    break;
                }

                if (choice == LeaveChoice.Save)
                {
                    if (!TrySaveGameplayComponentsIfDirty(out string? gpErr))
                    {
                        notice = gpErr ?? "Gameplay component validation failed.";
                        mustConfirm = true;
                        continue;
                    }
                    if (latest.State?.Dirty == true)
                    {
                        if (worker is null || latest.State is not { } target) break;
                        var save = await worker.SaveOrReopen(target, saving: true);
                        if (!Current()) break;
                        if (save.State is null)
                        {
                            (unknown, checkedUnknown, attempted, attemptedSave) = (save.Unknown, false, target, true);
                            notice = save.Diagnostic ?? "Save refused: " + save.Refusal;
                            reviewed = await Read();
                            mustConfirm = true;
                            continue;
                        }
                        reviewed = new(DocumentAvailability.Known, save.State);
                        savedForSwitch = transfer is not null;
                        if (!reopen)
                        {
                            latest = await Read();
                            if (!Current()) break;
                            if (transfer is not null ? latest != reviewed : !latest.Matches(reviewed))
                            {
                                reviewed = latest;
                                notice = "Saved the reviewed changes. The document changed before closing.";
                                mustConfirm = true;
                                continue;
                            }
                        }
                    }
                }

                if (transfer is not null)
                {
                    if (worker is null || reviewed.Availability != DocumentAvailability.Known || reviewed.Diagnostic is not null) break;
                    if (dialog is null)
                    {
                        dialog = new DocumentLeaveWindow(reopen: false, transfer.Identity.Name);
                        _leaveDialog = dialog;
                        dialogExit = dialog.ShowDialog(this);
                    }
                    switched = await SwitchAfterLeave(transfer, worker, reviewed, dialog, savedForSwitch);
                    break;
                }
                if (onRenderDocRestart is not null)
                {
                    if (worker is null) break;
                    dialog?.Finish();
                    if (dialogExit is not null)
                    {
                        await dialogExit;
                        dialogExit = null;
                        dialog = null;
                    }
                    switched = await onRenderDocRestart(worker);
                    break;
                }
                if (!reopen)
                {
                    closed = true;
                    break;
                }
                if (worker is null || reviewed.Availability != DocumentAvailability.Known || reviewed.Diagnostic is not null) break;
                var reopenTarget = reviewed.State;
                var open = await worker.SaveOrReopen(reopenTarget, saving: false);
                if (!Current()) break;
                if (open.State is not null)
                {
                    reopened = true;
                    SetSelection(null, false);
                    _editLine.Text = "Reopened " + open.State.Source;
                    break;
                }
                (unknown, checkedUnknown, attempted, attemptedSave) = (open.Unknown, false, reopenTarget, false);
                notice = (choice == LeaveChoice.Save ? "Saved the reviewed changes. " : "") +
                    (open.Diagnostic ?? "Reopen refused: " + open.Refusal);
                reviewed = await Read();
                mustConfirm = true;
            }
        }
        finally
        {
            _leaveDialog = null;
            dialog?.Finish();
            if (!closed && !reopened && !switched && dialogExit is not null) await dialogExit;
            if (content is not null) content.IsEnabled = true;
            var captured = _leaveInput;
            var batchDeferred = _leaveBatchDeferred;
            _leaveBatchDeferred = null;
            _leaveInput = null;
            if (!closed && !reopened && !switched && !_leaveInputStale && captured is { } valid &&
                TopLevel.GetTopLevel(valid.Box) == this && valid.Box.IsEnabled)
            {
                Activate();
                valid.Box.Text = valid.Draft.Text;
                valid.Box.Focus();
                valid.Box.CaretIndex = valid.Caret;
                valid.Box.SelectionStart = valid.Start;
                valid.Box.SelectionEnd = valid.End;
            }
            else if (!closed && !reopened && !switched && !_leaveInputStale && originalFocus is Control control &&
                control.IsEnabled && TopLevel.GetTopLevel(control) == this)
                control.Focus();
            else if (!closed && !reopened && !switched) _save.Focus();
            if (closed || reopened || switched)
            {
                _draftProtection.ConfirmLeave();
                ClearPostProcessingInput();
                _sceneInput = null;
                _batchDraft = null;
            }
            if (!closed && !reopened && !switched && (_leaveInputStale || captured is null) && batchDeferred is not null)
                OnBatchInspectorChanged(batchDeferred);
            _leaveInProgress = false;
            if (!closed)
            {
                ShowDocumentState(_documentState);
                if (reopened || switched) Dispatcher.UIThread.Post(async () => await ReviewRecovery(automatic: true));
            }
        }
        if (!closed || !Current()) return;
        _leaveCloseApproved = true;
        Close();
    }

}
