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
    private Control BuildSavedScenePanel()
    {
        var header = EditorVisuals.Bar(EditorVisuals.Stack(2,
            EditorVisuals.Columns("*,Auto", EditorVisuals.Heading("Saved scene units"), _savedRefresh),
            EditorVisuals.Secondary("Visual Studio 18 2026 · x64 · Debug")));
        var checkout = EditorVisuals.Disclosure("Checkout details",
            EditorVisuals.Details(_options.SavedSceneCheckout ?? ""));
        _savedHint.Foreground = EditorVisuals.Muted;
        _savedBuildResult.MaxHeight = 170;
        _savedOpen.Content = "Open in New Window";
        SetupOpenHere();
        var operations = EditorVisuals.Group(EditorVisuals.Heading("Build and open"),
            EditorVisuals.Stack(6, _activeWorkspaceScene, _savedActiveTarget, EditorVisuals.Secondary("Committed managed import root (optional)"),
                _savedManaged, _savedBuildSummary, _savedOpenResult, EditorVisuals.Actions(_savedBuild, _savedOpenHere, _savedOpen),
            EditorVisuals.Disclosure("Build details", _savedBuildResult), _savedCleanup));
        _savedRecent.ItemTemplate = new FuncDataTemplate<SavedRecentRow>((row, _) =>
        {
            // Recycling the last row clears its content before removing the container.
            if (row is null) return new TextBlock();
            return row.Issue is { } issue
                ? EditorVisuals.Stack(2, new TextBlock { Text = row.Entry.Identity.Name },
                    new TextBlock { Text = issue, TextWrapping = TextWrapping.Wrap, Foreground = EditorVisuals.Warning })
                : new TextBlock { Text = row.Entry.Identity.Name };
        });
        var recent = EditorVisuals.Group(EditorVisuals.Heading("Recent"),
            EditorVisuals.Stack(4, _savedRecent, _savedRecentStatus, _savedRecentFeedback, _savedRecentRemove));
        _savedRecentStatus.Foreground = EditorVisuals.Muted;
        _savedRecentFeedback.Foreground = EditorVisuals.Warning;
        var body = EditorVisuals.Stack(6, checkout, _savedHint, recent, _savedDiscovery, _savedList, operations);
        body.Margin = new Thickness(8);
        var panel = new DockPanel();
        AddDocked(panel, header, Dock.Top);
        panel.Children.Add(EditorVisuals.Scroll(body));
        panel.SizeChanged += (_, e) => _savedList.Height = e.NewSize.Height < 510 ? 100 : 126;

        AutomationProperties.SetName(_savedList, "Local saved scenes");
        AutomationProperties.SetName(_savedRecent, "Recent saved scenes");
        AutomationProperties.SetName(_savedManaged, "Committed managed import root");
        _savedRefresh.Click += (_, _) => RefreshSavedScenes();
        _savedList.SelectionChanged += async (_, _) =>
        {
            if (_savedSyncSelection || _savedAttempts.Busy) return;
            _savedAttempts.SelectOrdinary();
            SetSavedSceneSelection(() => _savedRecent.SelectedItem = null);
            _savedRecentFeedback.Text = "";
            await CheckSavedSelection();
        };
        _savedRecent.SelectionChanged += async (_, _) => await SelectSavedRecent();
        _savedRecentRemove.Click += async (_, _) => await RemoveSavedRecent();
        _savedManaged.TextChanged += async (_, _) =>
        {
            if (_savedAttempts.Busy) return;
            CancelPendingSavedRecent();
            await CheckSavedSelection();
        };
        _savedBuild.Click += async (_, _) => await BuildSelectedSavedScene();
        _savedOpen.Click += async (_, _) => await OpenSelectedSavedScene();
        _savedCleanup.Click += async (_, _) => await ShowSavedBuildCleanup();
        return panel;
    }

    private async Task ShowSavedBuildCleanup()
    {
        if (_savedWorkspace is not { } workspace || !_savedCleanup.IsEnabled || _shuttingDown) return;
        var dialog = new Window
        {
            Title = "Clean Up Builds", Width = 620, Height = 420, MinWidth = 400, MinHeight = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        var rows = new ListBox { SelectionMode = SelectionMode.Single };
        AutomationProperties.SetName(rows, "Builds eligible for cleanup");
        rows.ItemTemplate = new FuncDataTemplate<SavedSceneBuildCleanup.Candidate>((item, _) => item is null
            ? new TextBlock()
            : EditorVisuals.Stack(3, EditorVisuals.Details(item.Path),
                EditorVisuals.Secondary($"Build size {item.Size:N0} bytes · {item.Reason}")));
        var refresh = new Button { Content = "Refresh List" };
        var review = new Button { Content = "Review Deletion…", IsEnabled = false };
        var remove = new Button { Content = "Delete Build", IsVisible = false };
        var cancel = new Button { Content = "Cancel Deletion", IsVisible = false };
        var restore = new Button { Content = "Restore Build Folder", IsVisible = false };
        var close = new Button { Content = "Close" };
        var confirmation = EditorVisuals.Details("");
        confirmation.IsVisible = false;
        var status = EditorVisuals.Secondary("");
        var outcome = EditorVisuals.Details("");
        var explanation = EditorVisuals.Secondary("Protected or unverifiable directories are omitted. Build size is the sum of file lengths.");
        dialog.Content = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(16), RowSpacing = 8,
            Children =
            {
                EditorVisuals.Stack(4, EditorVisuals.Heading("Builds eligible for cleanup"), explanation, status),
                rows,
                EditorVisuals.Stack(6, confirmation, outcome, EditorVisuals.Actions(refresh, review, remove, cancel, restore, close)),
            },
        };
        var layout = (Grid)dialog.Content;
        Grid.SetRow(rows, 1);
        Grid.SetRow(layout.Children[2], 2);

        SavedSceneBuildCleanup.Candidate? confirmed = null;
        Func<SavedSceneBuildCleanup.Removal>? restorePending = null;
        bool closed = false, loading = false, deleting = false;
        void UpdateControls()
        {
            bool browsing = !loading && !deleting && confirmed is null;
            rows.IsEnabled = refresh.IsEnabled = browsing;
            review.IsEnabled = browsing && rows.SelectedItem is SavedSceneBuildCleanup.Candidate;
            review.IsVisible = confirmed is null;
            confirmation.IsVisible = remove.IsVisible = cancel.IsVisible = confirmed is not null;
            remove.IsEnabled = cancel.IsEnabled = close.IsEnabled = !deleting;
            restore.IsVisible = restorePending is not null;
            restore.IsEnabled = browsing && restorePending is not null;
        }

        async Task RefreshCandidates()
        {
            loading = true;
            status.Text = "Checking build folders…";
            rows.ItemsSource = Array.Empty<SavedSceneBuildCleanup.Candidate>();
            UpdateControls();
            var listing = await Task.Run(workspace.CleanupCandidates);
            if (closed) return;
            loading = false;
            restorePending = listing.Restore;
            rows.ItemsSource = listing.Candidates;
            status.Text = listing.Issue ?? (listing.Candidates.Count == 0 ? "No build folders can be safely cleaned up." : "Select a build folder.");
            UpdateControls();
        }

        rows.SelectionChanged += (_, _) => UpdateControls();
        refresh.Click += async (_, _) => { if (refresh.IsEnabled) await RefreshCandidates(); };
        review.Click += (_, _) =>
        {
            if (!review.IsEnabled || rows.SelectedItem is not SavedSceneBuildCleanup.Candidate candidate) return;
            confirmed = candidate;
            outcome.Text = "";
            confirmation.Text = $"Permanently delete the build outputs and logs?\n{candidate.Path}\nBuild size {candidate.Size:N0} bytes";
            UpdateControls();
            cancel.Focus();
        };
        cancel.Click += (_, _) => { if (!deleting) { confirmed = null; UpdateControls(); review.Focus(); } };
        remove.Click += async (_, _) =>
        {
            if (deleting || confirmed is not { } candidate) return;
            deleting = true;
            outcome.Text = "Checking the confirmed folder and removing it if still eligible…";
            UpdateControls();
            var result = await Task.Run(() => workspace.RemoveBuild(candidate));
            deleting = false;
            confirmed = null;
            outcome.Text = result.Detail;
            outcome.Foreground = result.Removed ? EditorVisuals.Muted : EditorVisuals.Warning;
            if (!closed) await RefreshCandidates();
        };
        restore.Click += async (_, _) =>
        {
            if (!restore.IsEnabled || restorePending is not { } recover) return;
            deleting = true;
            outcome.Text = "Checking whether the original build folder can be restored…";
            UpdateControls();
            var result = await Task.Run(recover);
            deleting = false;
            outcome.Text = result.Detail;
            outcome.Foreground = EditorVisuals.Muted;
            if (!closed) await RefreshCandidates();
        };
        close.Click += (_, _) => dialog.Close();
        dialog.Closing += (_, args) => args.Cancel = deleting;
        dialog.Closed += (_, _) => closed = true;
        dialog.Opened += async (_, _) => await RefreshCandidates();
        _savedCleanup.IsEnabled = false;
        try { await dialog.ShowDialog(this); }
        finally { if (!_shuttingDown) UpdateSavedSceneButtons(); }
    }

    private void ShowSavedSceneReceipt(SavedSceneReceipt? receipt)
    {
        if (_savedWorkspace is null || receipt is null) return;
        _savedHint.Text = $"Receipt for {receipt.Name}: {receipt.Source} ({receipt.Scene}). " +
            "Refresh and select the local unit explicitly. A matching name does not verify the checkout.";
    }

    private SavedSceneInput? SelectedSavedInput()
    {
        string? name = _savedAttempts.RecentTarget?.Name ?? _savedList.SelectedItem as string;
        if (name is null) return null;
        string? text = string.IsNullOrWhiteSpace(_savedManaged.Text) ? null : _savedManaged.Text.Trim();
        if (text is not null && Path.IsPathFullyQualified(text))
        {
            try { text = Path.TrimEndingDirectorySeparator(Path.GetFullPath(text)); }
            catch (Exception e) when (SavedSceneWorkspace.IsLocalFailure(e)) { }
        }
        return new(name, text);
    }

    private void UpdateSavedSceneButtons()
    {
        bool idle = !_savedAttempts.Busy;
        SavedSceneInput? input = SelectedSavedInput();
        bool targetReady = _savedAttempts.RecentTarget is null || _savedRecentVerified;
        _savedActiveTarget.Text = input is null ? "" : "Selected scene: " + input.Name;
        _savedActiveTarget.IsVisible = input is not null;
        _savedList.IsEnabled = _savedManaged.IsEnabled = _savedRefresh.IsEnabled = idle;
        _savedCleanup.IsEnabled = idle;
        _savedRecent.IsEnabled = idle;
        _savedRecentRemove.IsEnabled = idle && !_savedRecentRemoving && _savedRecent.SelectedItem is SavedRecentRow;
        _savedBuild.IsEnabled = targetReady && _savedAttempts.CanBuild(input);
        _savedOpen.IsEnabled = targetReady && _savedAttempts.CanOpen(input);
        _savedOpenHere.IsEnabled = CanOpenSelectedHere();
    }

    private sealed record SavedRecentRow(SavedSceneRecentEntry Entry, string? Issue)
    {
        public override string ToString() => Issue is null ? Entry.Identity.Name : Entry.Identity.Name + " · Unavailable";
    }

    private void SetSavedSceneSelection(Action change)
    {
        _savedSyncSelection = true;
        try { change(); }
        finally { _savedSyncSelection = false; }
    }

    private void CancelPendingSavedRecent()
    {
        if (!_savedAttempts.RecentSelectionPending) return;
        _savedAttempts.CancelRecentSelection();
        SetSavedSceneSelection(() => _savedRecent.SelectedItem = null);
        _savedRecentFeedback.Text = "";
    }

    private async Task RefreshSavedRecent()
    {
        if (_savedWorkspace is not { } workspace || _shuttingDown) return;
        long read = ++_savedRecentRead;
        var activeBeforeRead = _savedAttempts.RecentTarget;
        long checkBeforeRead = _savedAttempts.CheckVersion;
        SavedRecentRow[] rows;
        string? failure = null;
        try
        {
            rows = await Task.Run(() => workspace.ReadRecent()
                .Select(entry => new SavedRecentRow(entry, workspace.CheckRecent(entry.Identity))).ToArray());
        }
        catch (Exception e) when (SavedSceneWorkspace.IsLocalFailure(e))
        {
            rows = [];
            failure = "Recent history is unavailable. " + e.Message;
        }
        if (read != _savedRecentRead || _shuttingDown) return;
        var previous = (_savedRecent.SelectedItem as SavedRecentRow)?.Entry.Identity;
        // A repaired shortcut needs a fresh explicit selection unless it is already active.
        var selected = rows.FirstOrDefault(row => row.Entry.Identity == previous &&
            (row.Issue is not null || row.Entry.Identity == _savedAttempts.RecentTarget));
        SetSavedSceneSelection(() =>
        {
            _savedRecent.ItemsSource = rows;
            _savedRecent.SelectedItem = selected;
        });
        _savedRecent.IsVisible = rows.Length != 0;
        _savedRecentStatus.Text = failure ?? (rows.Length == 0 ? "No scenes opened yet." : "");
        if (!_savedAttempts.Busy && _savedAttempts.RecentTarget is { } active &&
            rows.FirstOrDefault(row => row.Entry.Identity == active)?.Issue is { } issue)
        {
            if (active == activeBeforeRead && _savedAttempts.CheckVersion == checkBeforeRead)
            {
                _savedCheck?.Cancel();
                _savedRecentVerified = false;
                InvalidateSavedResult(issue);
                _savedBuildSummary.Text = "Recent scene unavailable";
                _savedBuildSummary.Foreground = EditorVisuals.Warning;
                _savedBuildResult.Text = issue;
            }
            else
                _ = CheckSavedSelection();
        }
        UpdateSavedSceneButtons();
    }

    private async Task SelectSavedRecent()
    {
        if (_savedSyncSelection || _savedAttempts.Busy || _shuttingDown || _savedWorkspace is not { } workspace) return;
        if (_savedRecent.SelectedItem is not SavedRecentRow row)
        {
            _savedAttempts.CancelRecentSelection();
            UpdateSavedSceneButtons();
            return;
        }
        long check = _savedAttempts.BeginRecentSelection();
        _savedRecentFeedback.Text = "Checking " + row.Entry.Identity.Name + "…";
        UpdateSavedSceneButtons();
        string? issue = await Task.Run(() => workspace.CheckRecent(row.Entry.Identity));
        if (_shuttingDown || !_savedAttempts.FinishRecentSelection(check, issue is null ? row.Entry.Identity : null)) return;
        if (issue is not null)
        {
            _savedRecentFeedback.Text = issue;
            _ = RefreshSavedRecent();
            if (_savedAttempts.RecentTarget == row.Entry.Identity) await CheckSavedSelection();
            else UpdateSavedSceneButtons();
            return;
        }
        SetSavedSceneSelection(() => _savedList.SelectedItem = null);
        _savedRecentFeedback.Text = "";
        await CheckSavedSelection();
    }

    private async Task RemoveSavedRecent()
    {
        if (_savedWorkspace is not { } workspace || _savedAttempts.Busy || _shuttingDown || _savedRecentRemoving ||
            _savedRecent.SelectedItem is not SavedRecentRow row) return;
        _savedAttempts.CancelRecentSelection();
        _savedRecentRemoving = true;
        UpdateSavedSceneButtons();
        try
        {
            bool removed = await Task.Run(() => workspace.RemoveRecent(row.Entry));
            if (_shuttingDown) return;
            if (_savedRecent.SelectedItem is SavedRecentRow selected && selected.Entry == row.Entry)
                _savedRecentFeedback.Text = removed ? "Removed from Recent." : "The entry changed. Select it again to remove it.";
            await RefreshSavedRecent();
        }
        catch (Exception e) when (SavedSceneWorkspace.IsLocalFailure(e))
        { if (!_shuttingDown) _savedRecentFeedback.Text = "Could not remove the recent entry. " + e.Message; }
        finally { _savedRecentRemoving = false; if (!_shuttingDown) UpdateSavedSceneButtons(); }
    }

    private void ShowUnavailableRecent(string? issue)
    {
        _savedRecentVerified = issue is null;
        if (issue is null) return;
        _savedRecentFeedback.Text = issue;
        _ = RefreshSavedRecent();
    }

    private void InvalidateSavedResult(string why)
    {
        _savedAttempts.Invalidate();
        _savedOpenResult.Text = "Stale. " + why;
        _savedOpenResult.Foreground = EditorVisuals.Warning;
    }

    private async Task CheckSavedSelection()
    {
        if (_savedWorkspace is not { } workspace || _savedAttempts.Busy || _shuttingDown) return;
        _savedCheck?.Cancel();
        long check = _savedAttempts.BeginCheck();
        _hereEligibility = null;
        var recent = _savedAttempts.RecentTarget;
        _savedRecentVerified = false;
        UpdateSavedSceneButtons();
        if (SelectedSavedInput() is not { } input)
        {
            _savedOpenResult.Text = "Select a saved scene to check the previous build.";
            _savedOpenResult.Foreground = EditorVisuals.Muted;
            return;
        }

        _savedOpenResult.Text = "Checking the previous build for " + input.Name + "…";
        _savedOpenResult.Foreground = EditorVisuals.Muted;
        var fresh = _savedFresh is { Recorded: false } current && current.Input == input ? current : null;
        using var cancel = new System.Threading.CancellationTokenSource();
        _savedCheck = cancel;
        SavedSceneEligibility eligibility;
        SavedSceneEligibility? here = null;
        string? issue = null;
        try
        {
            eligibility = await Task.Run(() =>
            {
                if (recent is not null && (issue = workspace.CheckRecent(recent)) is not null) return new SavedSceneEligibility(null, issue);
                here = workspace.CheckHere(input, cancel.Token);
                var checkedBuild = here.Build is { } ready && workspace.IsCurrentRecorded(ready) ? here :
                    fresh is null ? workspace.CheckStored(input, cancel.Token) : workspace.CheckFresh(fresh);
                if (recent is not null && (checkedBuild.Build ?? here.Build) is { } build &&
                    (issue = workspace.CheckRecent(recent, build.Files.Catalog)) is not null) return new SavedSceneEligibility(null, issue);
                return checkedBuild;
            });
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
        finally { if (ReferenceEquals(_savedCheck, cancel)) _savedCheck = null; }
        if (_shuttingDown || input != SelectedSavedInput() || !_savedAttempts.FinishCheck(check, eligibility.Build)) return;

        _savedRecentVerified = recent is not null && issue is null;
        _hereEligibility = issue is null ? here : null;
        _savedOpenResult.Text = _hereEligibility?.Identity is { } target && ActiveWorkspaceScene(target)
            ? "This scene is already open here." : issue ?? here?.Detail ?? eligibility.Detail;
        if (here?.Build is null && eligibility.Build is not null)
            _savedOpenResult.Text += "\nIndependent Open is available.";
        _savedOpenResult.Foreground = (here?.Build ?? eligibility.Build) is null ? EditorVisuals.Warning : EditorVisuals.Success;
        if ((here?.Build ?? eligibility.Build) is { Recorded: true } recorded)
        {
            ShowSavedBuild(input, new("Succeeded", "Previous build verified", recorded.Directory,
                Path.Combine(recorded.Directory, "build.log"), recorded));
        }
        else if (fresh is null)
        {
            _savedBuildSummary.Text = issue is null ? "Build required" : "Recent scene unavailable";
            _savedBuildSummary.Foreground = EditorVisuals.Muted;
            _savedBuildResult.Text = here?.Detail ?? eligibility.Detail;
        }
        UpdateSavedSceneButtons();
    }

    private void RefreshSavedScenes()
    {
        if (_savedWorkspace is null || _savedAttempts.Busy) return;
        CancelPendingSavedRecent();
        string? selected = _savedList.SelectedItem as string;
        string[] names;
        try
        {
            bool missing;
            (names, missing) = _savedWorkspace.Discover();
            _savedDiscovery.Text = missing ? "The checkout has no assets/scenes/saved directory." :
                names.Length == 0 ? "No complete saved scene units." : "Select a local saved scene.";
        }
        catch (Exception e) when (SavedSceneWorkspace.IsLocalFailure(e))
        {
            names = [];
            _savedDiscovery.Text = "Cannot read saved scenes: " + e.Message;
        }
        SetSavedSceneSelection(() =>
        {
            _savedList.ItemsSource = names;
            _savedList.SelectedItem = names.Contains(selected, StringComparer.Ordinal) ? selected : null;
        });
        if (_savedFresh is { } fresh && !names.Contains(fresh.Input.Name, StringComparer.Ordinal)) _savedFresh = null;
        if (_savedAttempts.Result is { } result && !names.Contains(result.Input.Name, StringComparer.Ordinal))
            InvalidateSavedResult("The built unit is no longer listed. Build again after restoring it.");
        _ = CheckSavedSelection();
        _ = RefreshSavedRecent();
    }

    private void ShowSavedBuild(SavedSceneInput input, SavedSceneBuildReport report)
    {
        _savedBuildSummary.Text = $"{report.Phase}: {report.Detail}";
        _savedBuildSummary.Foreground = report.Result is not null ? EditorVisuals.Success :
            report.Phase == "Failed" ? EditorVisuals.Error : EditorVisuals.Muted;
        _savedBuildResult.Text = $"{report.Phase}: {report.Detail}\nScene: {input.Name}\n" +
            $"Visual Studio 18 2026 · x64 · Debug\nManaged root: {input.ManagedRoot ?? "(none)"}\n" +
            $"Build directory: {report.Directory}\nLog: {(report.Log.Length == 0 ? "(unavailable)" : report.Log)}" +
            (report.Result is { } built ? "\nCatalog: " + built.Catalog : "");
    }

    private async Task BuildSelectedSavedScene()
    {
        if (_savedWorkspace is not { } workspace || SelectedSavedInput() is not { } input ||
            (_savedAttempts.RecentTarget is not null && !_savedRecentVerified) ||
            !_savedAttempts.BeginBuild(input)) return;
        var recent = _savedAttempts.RecentTarget;
        _savedCheck?.Cancel();
        _savedFresh = null;
        _savedOpenResult.Text = "";
        _savedBuildResult.Text = _savedBuildSummary.Text = "Preparing a fresh build for " + input.Name;
        _savedBuildSummary.Foreground = EditorVisuals.Muted;
        UpdateSavedSceneButtons();
        var progress = new Progress<SavedSceneBuildReport>(report =>
        {
            if (_savedAttempts.Building) ShowSavedBuild(input, report);
        });
        var result = await Task.Run(() => workspace.BuildAsync(input, ((IProgress<SavedSceneBuildReport>)progress).Report, recent));
        if (recent is not null && result.Result is null)
            ShowUnavailableRecent(await Task.Run(() => workspace.CheckRecent(recent)));
        _savedAttempts.FinishBuild(result.Result);
        _savedFresh = result.Result;
        ShowSavedBuild(input, result);
        UpdateSavedSceneButtons();
        if (result.Result is not null) await CheckSavedSelection();
    }

    private async Task OpenSelectedSavedScene()
    {
        if (_savedWorkspace is not { } workspace || SelectedSavedInput() is not { } input ||
            (_savedAttempts.RecentTarget is not null && !_savedRecentVerified) ||
            _savedAttempts.BeginOpen(input) is not { } result) return;
        var recent = _savedAttempts.RecentTarget;
        _savedOpenResult.Text = "Starting a separate Editor for " + input.Name;
        _savedOpenResult.Foreground = EditorVisuals.Muted;
        UpdateSavedSceneButtons();
        Process? child = null;
        try
        {
            var opened = await Task.Run(() => workspace.Open(result, _options.SavedSceneAppHost!, _options.RuntimePath, recent,
                allowPrefabRegistration: _options.AllowPrefabRegistration, projectAssets: _options.ProjectAssets,
                renderPath: _runtime?.Launch.RenderPath ?? _options.RenderPath, enableRenderDoc: _renderDocEnabled,
                diffuseGiMode: _runtime?.Launch.DiffuseGiMode ?? _options.DiffuseGiMode,
                specularGiMode: _runtime?.Launch.SpecularGiMode ?? _options.SpecularGiMode,
                giQualityTier: _runtime?.Launch.GiQualityTier ?? _options.GiQualityTier));
            child = opened.Child;
            if (opened.Refusal is { } refusal)
            {
                _savedFresh = null;
                InvalidateSavedResult(refusal);
                if (recent is not null) ShowUnavailableRecent(await Task.Run(() => workspace.CheckRecent(recent)));
            }
            else
            {
                _savedOpenResult.Text = $"Editor started for {input.Name}. Check its window for Runtime and document readiness.";
                _savedRecentFeedback.Text = opened.HistoryWarning ?? "";
                if (opened.HistoryWarning is null) _ = RefreshSavedRecent();
            }
        }
        catch (Exception e) when (SavedSceneWorkspace.IsLocalFailure(e))
        {
            _savedOpenResult.Text = "Editor start failed. Retry Open if the build is still current. " + e.Message;
            _savedOpenResult.Foreground = EditorVisuals.Error;
        }
        finally
        {
            _savedAttempts.FinishOpen(input.Name, child is not null);
            UpdateSavedSceneButtons();
        }
        if (child is not null)
        {
            using (child)
                await child.WaitForExitAsync();
            if (ReferenceEquals(_savedAttempts.Result, result))
            {
                var checkedState = await Task.Run(() => (
                    Current: (result.Recorded ? workspace.CheckStored(input) : workspace.CheckFresh(result)).Build == result,
                    Issue: recent is null ? null : workspace.CheckRecent(recent)));
                if ((!checkedState.Current || checkedState.Issue is not null) && ReferenceEquals(_savedAttempts.Result, result))
                {
                    _savedFresh = null;
                    InvalidateSavedResult("The child closed and the saved unit or build inputs changed. Build again.");
                    if (recent is not null) ShowUnavailableRecent(checkedState.Issue);
                }
            }
            _savedAttempts.ChildExited(input.Name);
            UpdateSavedSceneButtons();
        }
    }

    private string NewSceneHint() => _options.AllowSceneSaveAs
        ? "New Scene saves a camera-only scene and leaves the current scene open."
        : "New Scene requires an Editor launch with --allow-scene-save-as.";

    private void UpdateNewSceneButton() => _newScene.IsEnabled = _options.AllowSceneSaveAs &&
        _worker is not null && _newSceneSessionReady && !_referenceSessionFailed && _newScenePendingName is null &&
        Codec.ValidSaveAsName(_newSceneName.Text);

    private void CreateScene()
    {
        if (!_newScene.IsEnabled || _worker is not { } worker || _newSceneName.Text is not { } name ||
            !Codec.ValidSaveAsName(name)) return;
        long request = ++_newSceneRequest;
        _newScenePendingName = name;
        _newSceneState.Text = $"Creating {name}…";
        UpdateNewSceneButton();
        worker.CreateScene(name, (text, receipt) =>
        {
            if (!ReferenceEquals(_worker, worker) || request != _newSceneRequest) return;
            _newScenePendingName = null;
            _newSceneState.Text = text;
            ShowSavedSceneReceipt(receipt);
            UpdateNewSceneButton();
        });
    }

    private void UpdateSaveAsButton() => _saveAs.IsEnabled = _worker is not null && _canAddMeshToDocument &&
        !_referenceSessionFailed && !_saveAsPending && Codec.ValidSaveAsName(_saveAsName.Text);

    private void SaveSceneCopy()
    {
        if (!_saveAs.IsEnabled || _worker is not { } worker || _saveAsName.Text is not { } name || !Codec.ValidSaveAsName(name)) return;
        long request = ++_saveAsRequest, lifetime = _meshDocumentLifetime;
        _saveAsPending = true;
        _saveAsState.Text = "Saving copy…";
        UpdateSaveAsButton();
        worker.SaveAs(name, lifetime, (text, receipt) =>
        {
            if (!ReferenceEquals(_worker, worker) || _referenceSessionFailed || request != _saveAsRequest ||
                lifetime != worker.MeshDocumentLifetime) return;
            _saveAsPending = false;
            _saveAsState.Text = text;
            ShowSavedSceneReceipt(receipt);
            UpdateSaveAsButton();
        });
    }

}
