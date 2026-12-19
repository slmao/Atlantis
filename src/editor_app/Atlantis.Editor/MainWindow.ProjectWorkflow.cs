using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;

namespace Atlantis.Editor;

// Standalone --project workflow: auto-cook bootstrap, zero-load Gameplay Schema, Project Issues, and isolated Playtest (Spec 0210).
public sealed partial class MainWindow
{
    private readonly Button _gameplaySchemaMode = new() { Content = "Schema", Focusable = false, IsVisible = false };
    private GameplaySchemaPanel? _gameplaySchemaPanel;
    private bool _gameplaySchemaVisible;
    private ProjectIssuesPanel? _projectIssuesPanel;
    private ToggleButton? _projectIssuesToggle;
    private bool _projectWorkflowBusy;
    private ProjectPlaytestPhase _projectPlaytestPhase;
    private IsolatedPlaytestProcess? _projectPlaytestProcess;
    private EditStateSnapshot? _projectPlaytestSnapshot;
    private Action? _projectPlaytestAfterStop;

    private bool HasStandaloneProject => _options.ProjectManifest is not null;
    private bool ProjectPlaytestActive => _projectPlaytestPhase != ProjectPlaytestPhase.Idle;

    private Control? BuildGameplaySchemaInspectorControl()
    {
        if (!HasStandaloneProject) return null;
        _gameplaySchemaPanel = new GameplaySchemaPanel(RefreshGameplaySchema, () => _ = RunStandaloneProjectBuildAsync());
        _gameplaySchemaMode.Classes.Add("workspace-command");
        _gameplaySchemaMode.MinHeight = 26;
        _gameplaySchemaMode.Height = 26;
        _gameplaySchemaMode.Padding = new Thickness(8, 2);
        _gameplaySchemaMode.HorizontalAlignment = HorizontalAlignment.Right;
        _gameplaySchemaMode.VerticalAlignment = VerticalAlignment.Top;
        _gameplaySchemaMode.Margin = new Thickness(0, 5, 102, 0);
        _gameplaySchemaMode.ZIndex = 2;
        _gameplaySchemaMode.IsVisible = true;
        AutomationProperties.SetName(_gameplaySchemaMode, "Gameplay Schema");
        ToolTip.SetTip(_gameplaySchemaMode, "Static Gameplay Schema (Zero-Load PE Metadata)");
        _gameplaySchemaMode.Click += (_, _) => ToggleGameplaySchemaMode();
        RefreshGameplaySchema();
        return _gameplaySchemaPanel;
    }

    private void UpdateProjectInspectorModeButtons()
    {
        if (!HasStandaloneProject) return;
        _gameplaySchemaMode.IsVisible = _assetTabs.SelectedIndex == 0;
    }

    private void CloseGameplaySchemaIfOpen()
    {
        if (!_gameplaySchemaVisible) return;
        _gameplaySchemaVisible = false;
        if (_gameplaySchemaPanel is not null) _gameplaySchemaPanel.IsVisible = false;
        _gameplaySchemaMode.Classes.Set("workspace-toggle-active", false);
    }

    private void ToggleGameplaySchemaMode()
    {
        if (!HasStandaloneProject || _gameplaySchemaPanel is null || _leaveInProgress || _shuttingDown) return;
        if (_assetTabs.Items.OfType<TabItem>().FirstOrDefault(t => Equals(t.Tag, WorkspaceTab.Inspector)) is TabItem tab &&
            !ReferenceEquals(_assetTabs.SelectedItem, tab))
        {
            _assetTabs.SelectedItem = tab;
        }
        CloseWorkspaceMenus();
        if (_postProcessingVisible) TogglePostProcessing();
        _gameplaySchemaVisible = !_gameplaySchemaVisible;
        _selectionInspector!.IsVisible = !_gameplaySchemaVisible;
        _gameplaySchemaPanel.IsVisible = _gameplaySchemaVisible;
        _gameplaySchemaMode.Classes.Set("workspace-toggle-active", _gameplaySchemaVisible);
        if (_gameplaySchemaVisible) RefreshGameplaySchema();
    }

    private void RefreshGameplaySchema()
    {
        if (_gameplaySchemaPanel is null || _options.ProjectManifest is not { } manifest) return;
        string? dllPath = manifest.ResolveGameplayLogicAssemblyPath();
        GameplaySchemaSnapshot snap = GameplaySchemaInspectorModel.InspectAssembly(dllPath);
        _gameplaySchemaPanel.Show(GameplaySchemaInspectorModel.MergeWithBuiltIns(snap));
        SyncGameplayComponentsSchema(snap);
    }

    private Control? BuildProjectIssuesControl(out ToggleButton? toggle)
    {
        toggle = null;
        if (!HasStandaloneProject) return null;
        _projectIssuesToggle = toggle = new ToggleButton { Content = "Project Issues" };
        _projectIssuesPanel = new ProjectIssuesPanel(
            onCheck: () => _ = RunStandaloneProjectCheckAsync(null),
            onImpact: query => _ = RunStandaloneProjectCheckAsync(query),
            onImportGltf: reimport => _ = PromptAndImportGltfAsync(reimport),
            onSelectNode: NavigateToProjectDiagnosticNode);
        toggle.IsCheckedChanged += (_, _) =>
        {
            if (_projectIssuesPanel is not null) _projectIssuesPanel.IsVisible = _projectIssuesToggle?.IsChecked == true;
        };
        return _projectIssuesPanel;
    }

    // Bootstraps standalone project: auto-cooks if cooked catalog is missing before launching Edit Runtime.
    private void OnViewportWindowForProject(ViewportWindow window)
    {
        if (_options.ProjectManifest is not { } manifest || File.Exists(manifest.CookedCatalogPath))
        {
            OnViewportWindow(window);
            if (HasStandaloneProject) _ = RunStandaloneProjectCheckAsync(null);
            return;
        }
        if (string.IsNullOrWhiteSpace(_options.ProjectCliPath))
        {
            _runtimeLine = "Project catalog missing and atlantis_project.exe not found. Pass --project-cli or build the project first.";
            UpdateStatus();
            return;
        }
        _runtimeLine = $"Cooking standalone project '{manifest.Name}'...";
        UpdateStatus();
        _ = Task.Run(async () =>
        {
            ProjectCliResult res = await ProjectWorkflowRunner.RunBuildAsync(manifest, _options.ProjectCliPath!).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (_shuttingDown) return;
                RefreshGameplaySchema();
                if (!res.Succeeded || !File.Exists(manifest.CookedCatalogPath))
                {
                    _runtimeLine = "Project cook failed: " + res.CombinedOutput.Trim();
                    _log.Write("project auto-cook failed: " + res.CombinedOutput);
                    UpdateStatus();
                    return;
                }
                OnViewportWindow(window);
                _ = RunStandaloneProjectCheckAsync(null);
            });
        });
    }

    private async Task RunStandaloneProjectBuildAsync()
    {
        if (_projectWorkflowBusy || _options.ProjectManifest is not { } manifest ||
            string.IsNullOrWhiteSpace(_options.ProjectCliPath)) return;
        _projectWorkflowBusy = true;
        _gameplaySchemaPanel?.SetBusy(true, "Building standalone project...");
        _projectIssuesPanel?.SetBusy(true, "Building standalone project...");
        try
        {
            ProjectCliResult res = await ProjectWorkflowRunner.RunBuildAsync(manifest, _options.ProjectCliPath!);
            RefreshGameplaySchema();
            string msg = res.Succeeded
                ? "Project build succeeded (Gameplay Schema refreshed)."
                : "Project build failed: " + (ProjectPlaytestModel.ExtractScriptDiagnostics(res.CombinedOutput).FirstOrDefault() ?? res.CombinedOutput.Trim());
            _gameplaySchemaPanel?.SetBusy(false, msg);
            _projectIssuesPanel?.SetBusy(false, msg);
            _log.Write("project build: " + msg);
            await RunStandaloneProjectCheckAsync(null);
        }
        finally { _projectWorkflowBusy = false; }
    }

    private async Task RunStandaloneProjectCheckAsync(string? impactQuery)
    {
        if (_options.ProjectManifest is not { } manifest || string.IsNullOrWhiteSpace(_options.ProjectCliPath)) return;
        _projectIssuesPanel?.SetBusy(true, impactQuery is null ? "Checking project references..." : $"Checking deletion impact for {impactQuery}...");
        try
        {
            ProjectCheckOutcome outcome = await ProjectWorkflowRunner.RunCheckAsync(manifest, _options.ProjectCliPath!, impactQuery);
            if (outcome.Report is { } report)
            {
                _projectIssuesPanel?.ShowReport(report,
                    report.Ok ? "Project check clean." : $"{report.IssueCount} reference issue(s) found.");
                if (!report.Ok && _projectIssuesToggle is not null)
                {
                    _projectIssuesToggle.Content = $"Project Issues ({report.IssueCount})";
                    _projectIssuesToggle.IsChecked = true;
                }
                else if (_projectIssuesToggle is not null)
                {
                    _projectIssuesToggle.Content = "Project Issues";
                }
            }
            else
            {
                _projectIssuesPanel?.ShowNotice(outcome.Error ?? "Project check failed.");
            }
        }
        finally { _projectIssuesPanel?.SetBusy(false); }
    }

    private async Task PromptAndImportGltfAsync(bool reimport)
    {
        if (_projectWorkflowBusy || _options.ProjectManifest is not { } manifest ||
            string.IsNullOrWhiteSpace(_options.ProjectCliPath)) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = reimport ? "Select glTF 2.0 file to reimport" : "Select glTF 2.0 file to import",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("glTF 2.0") { Patterns = ["*.gltf"] }],
        });
        string? picked = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(picked)) return;

        _projectWorkflowBusy = true;
        _projectIssuesPanel?.SetBusy(true, (reimport ? "Reimporting " : "Importing ") + Path.GetFileName(picked) + "...");
        try
        {
            ProjectImportOutcome outcome = await ProjectWorkflowRunner.RunImportGltfAsync(
                manifest, _options.ProjectCliPath!, picked, slug: null, reimport: reimport);
            string msg = outcome.Report is { } rep ? rep.Summary : (outcome.Error ?? "glTF import failed.");
            _projectIssuesPanel?.ShowNotice(msg);
            _log.Write("project import-gltf: " + msg);
            await RunStandaloneProjectCheckAsync(null);
        }
        finally { _projectWorkflowBusy = false; _projectIssuesPanel?.SetBusy(false); }
    }

    private string NavigateToProjectDiagnosticNode(EntityGuid? nodeGuid, string ownerPath)
    {
        var liveNodes = new HashSet<EntityGuid>(_hierarchyRows.Select(r => r.Node));
        NodeNavigationResolution nav = ProjectDiagnosticsModel.ResolveHierarchyNavigation(
            nodeGuid, ownerPath, _options.ProjectManifest?.ProjectRoot, _documentState.State?.Source, liveNodes);
        if (nav.Kind != NodeNavigationKind.SelectInCurrentScene || nav.Target is not EntityGuid target)
            return nav.Message;

        HierarchyRow? row = _hierarchyRows.FirstOrDefault(r => r.Node == target);
        if (row is not null && !_hierarchyProjection.Rows.Any(r => r.Node == target))
            ClearHierarchyFilters(row);
        CloseGameplaySchemaIfOpen();
        if (_postProcessingVisible) TogglePostProcessing();
        ApplySelection(target, scroll: true, explicitVisit: true);
        _entities.Focus();
        return nav.Message;
    }

    private void StartStandaloneProjectPlaytest()
    {
        if (ProjectPlaytestActive || _options.ProjectManifest is not { } manifest) return;
        if (string.IsNullOrWhiteSpace(_options.ProjectCliPath) || !File.Exists(_options.ProjectCliPath))
        {
            SetPlaytestFeedback("Standalone Playtest requires atlantis_project.exe (pass --project-cli or run from staged SDK).");
            return;
        }
        if (_worker is null || _runtime is null || _leaveInProgress || _recoveryDecision ||
            HasActiveSingleGizmo || _groupGrab is not null || _marqueeAnchor is not null ||
            _assetDrag is not null || _hierarchyDrag is not null || _pendingSceneFieldEdits != 0)
        {
            SetPlaytestFeedback("Finish any active edit or gesture before Play.");
            return;
        }

        CancelAxisScrub();
        CloseWorkspaceMenus();
        CancelViewportNavigation();
        bool dirty = _documentState.State?.Dirty == true;
        bool anyDirty = dirty || IsGameplayComponentsDirty;
        _projectPlaytestSnapshot = new EditStateSnapshot(
            _documentState.State?.Token.DocumentRevision,
            dirty,
            manifest.EntryScenePath,
            ProjectPlaytestModel.ComputeFileSha256Hex(manifest.EntryScenePath),
            _selection.Nodes.ToArray(),
            _selection.Node,
            _camera.Pose(),
            _gizmoMode.SelectedIndex,
            _gizmoSpace.SelectedIndex,
            _gizmoSnap.IsChecked == true,
            _lastTransportRunning);

        _projectPlaytestPhase = ProjectPlaytestPhase.Running;
        if (_lastTransportRunning) _worker.Pause();
        SetPlaytestFeedback(anyDirty
            ? "Standalone Playtest running (last saved scene & components; unsaved edits preserved) · Click Stop to return."
            : "Standalone Playtest running · Click Stop to return to Edit state.");
        UpdatePlaytestControls();

        try
        {
            _projectPlaytestProcess = ProjectWorkflowRunner.StartIsolatedPlaytest(
                manifest,
                _options.ProjectCliPath!,
                onExited: (code, stopped, output) =>
                    Dispatcher.UIThread.Post(() => FinishStandaloneProjectPlaytest(code, stopped, output)));
            _log.Write($"standalone playtest started pid={_projectPlaytestProcess.Pid}");
        }
        catch (Exception e)
        {
            FinishStandaloneProjectPlaytest(-1, stoppedByUser: false, e.Message);
        }
    }

    private void RequestStandaloneProjectPlaytestStop(Action? after = null)
    {
        if (!ProjectPlaytestActive) return;
        _projectPlaytestAfterStop ??= after;
        if (_projectPlaytestPhase == ProjectPlaytestPhase.Stopping) return;
        _projectPlaytestPhase = ProjectPlaytestPhase.Stopping;
        SetPlaytestFeedback("Stopping Standalone Playtest...");
        UpdatePlaytestControls();
        var proc = _projectPlaytestProcess;
        if (proc is null)
        {
            FinishStandaloneProjectPlaytest(null, stoppedByUser: true, "");
            return;
        }
        _ = Task.Run(() =>
        {
            int? code = proc.StopAndWait(TimeSpan.FromMilliseconds(500));
            Dispatcher.UIThread.Post(() => FinishStandaloneProjectPlaytest(code, stoppedByUser: true, proc.CapturedOutput));
        });
    }

    private void FinishStandaloneProjectPlaytest(int? exitCode, bool stoppedByUser, string rawOutput)
    {
        if (_projectPlaytestPhase == ProjectPlaytestPhase.Idle && _projectPlaytestSnapshot is null) return;
        _projectPlaytestProcess?.Dispose();
        _projectPlaytestProcess = null;
        _projectPlaytestPhase = ProjectPlaytestPhase.Idle;

        EditStateSnapshot? before = _projectPlaytestSnapshot;
        _projectPlaytestSnapshot = null;

        if (!_shuttingDown && before is not null)
        {
            // Restore Edit camera, Gizmo settings, selection, and Edit Runtime transport state.
            _camera.Reset(before.CameraPose);
            _worker?.SetCamera(_camera.Copy(), Stopwatch.GetTimestamp());
            _gizmoMode.SelectedIndex = before.GizmoModeIndex;
            _gizmoSpace.SelectedIndex = before.GizmoSpaceIndex;
            _gizmoSnap.IsChecked = before.GizmoSnap;
            SyncGizmoSegments();
            SendGizmoSettings();
            _selection.Set(before.SelectedNodes);
            PublishSelection(scroll: false);
            if (before.TransportWasRunning) _worker?.Play();

            var post = new EditStatePostCheck(
                _documentState.State?.Token.DocumentRevision,
                _documentState.State?.Dirty == true,
                ProjectPlaytestModel.ComputeFileSha256Hex(before.EntryScenePath),
                _selection.Nodes.ToArray(),
                _selection.Node,
                _camera.Pose(),
                _gizmoMode.SelectedIndex,
                _gizmoSpace.SelectedIndex,
                _gizmoSnap.IsChecked == true,
                TransportRestored: true);
            PlaytestRestoreReceipt receipt = ProjectPlaytestModel.VerifyEditStateRestoration(
                before, post, exitCode, stoppedByUser, rawOutput);
            _log.Write("standalone playtest restore: " + receipt.Summary);
            foreach (string diag in receipt.ScriptDiagnostics)
                _log.Write("standalone playtest script: " + diag);
            string feedback = receipt.ScriptDiagnostics.Count > 0
                ? receipt.Summary + " · " + receipt.ScriptDiagnostics[0]
                : receipt.Summary;
            SetPlaytestFeedback(feedback);
            RefreshGameplaySchema();
        }

        UpdatePlaytestControls();
        Action? after = _projectPlaytestAfterStop;
        _projectPlaytestAfterStop = null;
        after?.Invoke();
    }

    private void ShutdownStandaloneProjectWorkflow()
    {
        if (_projectPlaytestProcess is not null)
        {
            _projectPlaytestProcess.StopAndWait(TimeSpan.FromMilliseconds(250));
            _projectPlaytestProcess.Dispose();
            _projectPlaytestProcess = null;
        }
        _projectPlaytestPhase = ProjectPlaytestPhase.Idle;
        _projectPlaytestSnapshot = null;
    }
}
