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
using Atlantis.Editor.Model.UiEditor;
using Atlantis.Editor.UiEditor;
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
    private string? _projectPlaytestTimingPath;
    private Action? _projectPlaytestAfterStop;
    private UiEditorWindow? _uiEditorWindow;
    private UiEditorWorkspaceModel? _uiWorkspace;
    private Atlantis.Editor.AnimationEditor.AnimationEditorWindow? _animEditorWindow;
    private Atlantis.Editor.Model.AnimationEditor.AnimationEditorWorkspaceModel? _animWorkspace;
    private Atlantis.Editor.Model.AnimationEditor.AnimationControllerWorkspaceModel? _animControllerWorkspace;
    private Atlantis.Editor.VfxEditor.VfxEditorWindow? _vfxEditorWindow;
    private Atlantis.Editor.Model.VfxEditor.VfxEditorWorkspaceModel? _vfxWorkspace;
    private Atlantis.Editor.ExperimentReview.ExperimentReviewWindow? _experimentReviewWindow;
    private Atlantis.Editor.Model.ExperimentReview.ExperimentReviewWorkspaceModel? _experimentReviewWorkspace;

    private void OpenUiEditorWindow()
    {
        if (_uiEditorWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }
        _uiWorkspace ??= new UiEditorWorkspaceModel(undoRouter: _undoRouter);
        if (HasStandaloneProject && _options.ProjectManifest is { } manifest)
        {
            if (Atlantis.Ui.Core.UiProjectDiscovery.TryFindCatalogDirectory(null, manifest.ProjectRoot) is { } uiDir)
                _uiWorkspace.LoadProjectCatalog(uiDir, out _);
            if (_uiWorkspace.LoopbackServer is null)
                _uiWorkspace.StartLoopbackServer(manifest.ProjectRoot, Path.Combine(manifest.ProjectRoot, ".atlantis", "ui-session.json"));
        }
        if (_uiWorkspace.Document is null)
        {
            if (_uiWorkspace.ProjectScreenFiles.Count > 0)
                _uiWorkspace.OpenOrActivateFile(_uiWorkspace.ProjectScreenFiles[0], out _);
            else
                _uiWorkspace.NewDocument("untitled-ui");
        }

        _uiEditorWindow = new UiEditorWindow(
            _uiWorkspace,
            HasStandaloneProject ? ToggleUiPlaytest : null);
        _uiEditorWindow.Closed += (_, _) => _uiEditorWindow = null;
        _uiEditorWindow.Show(this);
    }

    private void OpenAnimationEditorWindow()
    {
        if (_animEditorWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }
        _animWorkspace ??= new Atlantis.Editor.Model.AnimationEditor.AnimationEditorWorkspaceModel();
        _animControllerWorkspace ??= new Atlantis.Editor.Model.AnimationEditor.AnimationControllerWorkspaceModel();
        if (HasStandaloneProject && _options.ProjectManifest is { } manifest)
        {
            if (_animControllerWorkspace.LoopbackServer is null)
            {
                _animControllerWorkspace.StartLoopbackServer(
                    manifest.ProjectRoot,
                    Path.Combine(manifest.ProjectRoot, ".atlantis", "anim-session.json"));
            }
            _animControllerWorkspace.LoadProjectDirectory(manifest.ProjectRoot);
            _animWorkspace.PreviewSocketsProvider = () =>
                (IReadOnlyList<Atlantis.Animation.Authoring.AnimBoneSocketDoc>?)_animControllerWorkspace.Document?.Sockets
                ?? Array.Empty<Atlantis.Animation.Authoring.AnimBoneSocketDoc>();
            _animWorkspace.LoadProjectAssets(manifest.ProjectRoot);
        }
        else
        {
            _animWorkspace.PreviewSocketsProvider ??= () =>
                (IReadOnlyList<Atlantis.Animation.Authoring.AnimBoneSocketDoc>?)_animControllerWorkspace.Document?.Sockets
                ?? Array.Empty<Atlantis.Animation.Authoring.AnimBoneSocketDoc>();
        }
        if (_animWorkspace.Document is null)
        {
            _animWorkspace.OpenClipMetadata(new Atlantis.Animation.Authoring.AnimationClipMetadataDocument
            {
                DocumentId = "untitled.clipmeta",
                ClipId = "clip_preview",
                ClipName = "PreviewClip",
                SourceDurationSeconds = 1.0f,
                PreviewFps = 30.0f,
            });
        }
        _animEditorWindow = new Atlantis.Editor.AnimationEditor.AnimationEditorWindow(_animWorkspace, _animControllerWorkspace);
        _animEditorWindow.Closed += (_, _) => _animEditorWindow = null;
        _animEditorWindow.Show(this);
    }

    private void OpenVfxEditorWindow()
    {
        if (_vfxEditorWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }
        EnsureVfxWorkspaceSubscribed();
        if (HasStandaloneProject && _options.ProjectManifest is { } vfxManifest && _vfxWorkspace is not null &&
            !string.Equals(_vfxWorkspace.ProjectRoot, vfxManifest.ProjectRoot, StringComparison.OrdinalIgnoreCase))
        {
            _vfxWorkspace.LoadProjectTextures(vfxManifest.ProjectRoot, vfxManifest.CatalogSourcePath, notify: false);
        }
        _vfxEditorWindow = new Atlantis.Editor.VfxEditor.VfxEditorWindow(_vfxWorkspace!);
        _vfxEditorWindow.Closed += (_, _) => _vfxEditorWindow = null;
        _vfxEditorWindow.Show(this);
    }

    private void OpenExperimentReviewWindow()
    {
        if (_experimentReviewWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }
        _experimentReviewWorkspace ??= new Atlantis.Editor.Model.ExperimentReview.ExperimentReviewWorkspaceModel();
        if (!_experimentReviewWorkspace.IsOpen && HasStandaloneProject && _options.ProjectManifest is { } manifest)
        {
            string defaultWs = Path.Combine(manifest.ProjectRoot, ".atlantis", "experiment_workspace");
            if (System.IO.Directory.Exists(defaultWs))
                _experimentReviewWorkspace.OpenWorkspace(defaultWs);
        }
        _experimentReviewWindow = new Atlantis.Editor.ExperimentReview.ExperimentReviewWindow(_experimentReviewWorkspace);
        _experimentReviewWindow.Closed += (_, _) => _experimentReviewWindow = null;
        _experimentReviewWindow.Show(this);
    }

    private void ToggleUiPlaytest(UiEditorWorkspaceModel workspace)
    {
        if (workspace.IsPlaytestActive)
        {
            if (ProjectPlaytestActive) RequestStandaloneProjectPlaytestStop();
            workspace.EndPlaytest();
            return;
        }
        workspace.BeginPlaytest();
        _projectPlaytestAfterStop = () => workspace.EndPlaytest();
        if (!ProjectPlaytestActive) StartStandaloneProjectPlaytest();
    }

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
                    IReadOnlyList<ScriptDiagnostic> diags = ExtractBuildDiagnostics(res);
                    string summary = diags.Count > 0 ? diags[0].DisplayLabel : res.CombinedOutput.Trim();
                    _projectIssuesPanel?.ShowScriptDiagnostics(diags, res.IterationReport, manifest.ProjectRoot, "Project auto-cook failed.");
                    UpdateProjectIssuesToggle(autoOpen: true);
                    _runtimeLine = "Project cook failed: " + summary;
                    _log.Write("project auto-cook failed: " + res.CombinedOutput);
                    UpdateStatus();
                    return;
                }
                if (res.IterationReport is not null)
                    _projectIssuesPanel?.ShowScriptDiagnostics(res.IterationReport.Diagnostics, res.IterationReport, manifest.ProjectRoot);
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
            IReadOnlyList<ScriptDiagnostic> diags = ExtractBuildDiagnostics(res);
            string timing = res.IterationReport is not null ? " · " + res.IterationReport.FormatTimingSummary() : "";
            string msg = res.Succeeded
                ? "Project build succeeded (Gameplay Schema refreshed)" + timing + "."
                : "Project build failed: " + (diags.Count > 0 ? diags[0].DisplayLabel : res.CombinedOutput.Trim());
            _projectIssuesPanel?.ShowScriptDiagnostics(diags, res.IterationReport, manifest.ProjectRoot, msg);
            UpdateProjectIssuesToggle(autoOpen: !res.Succeeded || diags.Any(d => !d.IsWarning));
            _gameplaySchemaPanel?.SetBusy(false, msg);
            _projectIssuesPanel?.SetBusy(false, msg);
            _log.Write("project build: " + msg);
            await RunStandaloneProjectCheckAsync(null);
        }
        finally { _projectWorkflowBusy = false; }
    }

    private static IReadOnlyList<ScriptDiagnostic> ExtractBuildDiagnostics(ProjectCliResult res)
    {
        if (res.IterationReport is { Diagnostics.Count: > 0 } rep) return rep.Diagnostics;
        IReadOnlyList<ScriptDiagnostic> parsed = ProjectPlaytestModel.ParseScriptDiagnostics(res.CombinedOutput);
        if (parsed.Count > 0 || res.Succeeded) return parsed;
        string raw = res.CombinedOutput.Trim();
        return raw.Length > 0
            ? [new ScriptDiagnostic("tool", "error", "BUILD", raw, null, null, null, raw)]
            : Array.Empty<ScriptDiagnostic>();
    }

    private void UpdateProjectIssuesToggle(bool autoOpen)
    {
        if (_projectIssuesToggle is null || _projectIssuesPanel is null) return;
        int count = _projectIssuesPanel.TotalIssueCount;
        _projectIssuesToggle.Content = count > 0 ? $"Project Issues ({count})" : "Project Issues";
        if (autoOpen) _projectIssuesToggle.IsChecked = true;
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
                UpdateProjectIssuesToggle(autoOpen: !report.Ok);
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
            _projectPlaytestTimingPath = Path.Combine(Path.GetTempPath(), $"atlantis_iter_{Guid.NewGuid():N}.json");
            _projectPlaytestProcess = ProjectWorkflowRunner.StartIsolatedPlaytest(
                manifest,
                _options.ProjectCliPath!,
                onExited: (code, stopped, output) =>
                    Dispatcher.UIThread.Post(() => FinishStandaloneProjectPlaytest(code, stopped, output)),
                iterationTimingJsonPath: _projectPlaytestTimingPath);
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
            ProjectIterationReport? iterReport = ConsumePlaytestIterationReport();
            var scriptDiags = new List<ScriptDiagnostic>();
            if (iterReport is not null) scriptDiags.AddRange(iterReport.Diagnostics);
            foreach (ScriptDiagnostic d in ProjectPlaytestModel.ParseScriptDiagnostics(rawOutput))
            {
                if (!scriptDiags.Any(x => x.Code == d.Code && x.FilePath == d.FilePath && x.Line == d.Line && x.Message == d.Message))
                    scriptDiags.Add(d);
            }
            bool failedRun = (!stoppedByUser && exitCode is int ec && ec != 0) || scriptDiags.Any(d => !d.IsWarning);
            _projectIssuesPanel?.ShowScriptDiagnostics(scriptDiags, iterReport, _options.ProjectManifest?.ProjectRoot,
                failedRun ? "Playtest reported script/runtime error(s)." : null);
            UpdateProjectIssuesToggle(autoOpen: failedRun && scriptDiags.Count > 0);
            _log.Write("standalone playtest restore: " + receipt.Summary);
            foreach (string diag in receipt.ScriptDiagnostics)
                _log.Write("standalone playtest script: " + diag);
            string timing = iterReport is not null ? " · " + iterReport.FormatTimingSummary() : "";
            string firstDiag = scriptDiags.Count > 0
                ? " · " + scriptDiags[0].DisplayLabel
                : (receipt.ScriptDiagnostics.Count > 0 ? " · " + receipt.ScriptDiagnostics[0] : "");
            SetPlaytestFeedback(receipt.Summary + timing + firstDiag);
            RefreshGameplaySchema();
        }

        UpdatePlaytestControls();
        Action? after = _projectPlaytestAfterStop;
        _projectPlaytestAfterStop = null;
        after?.Invoke();
    }

    private ProjectIterationReport? ConsumePlaytestIterationReport()
    {
        string? path = _projectPlaytestTimingPath;
        _projectPlaytestTimingPath = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            string json = File.ReadAllText(path);
            return ProjectPlaytestModel.ParseIterationReportJson(json);
        }
        catch (Exception) { return null; }
        finally
        {
            try { File.Delete(path); } catch (Exception) { }
        }
    }

    private void ShutdownStandaloneProjectWorkflow()
    {
        if (_projectPlaytestProcess is not null)
        {
            _projectPlaytestProcess.StopAndWait(TimeSpan.FromMilliseconds(250));
            _projectPlaytestProcess.Dispose();
            _projectPlaytestProcess = null;
        }
        _ = ConsumePlaytestIterationReport();
        _projectPlaytestPhase = ProjectPlaytestPhase.Idle;
        _projectPlaytestSnapshot = null;
    }
}
