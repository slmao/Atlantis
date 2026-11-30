using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Remote;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Atlantis.Editor;

public sealed partial class MainWindow
{
    private readonly Button _savedOpenHere = new() { Content = "Open Here", IsEnabled = false };
    private readonly TextBlock _activeWorkspaceScene = EditorVisuals.Secondary("");
    private SavedSceneEligibility? _hereEligibility;
    private SavedSceneIdentity? _activeSavedScene;
    private CancellationTokenSource? _sceneSwitchCancellation;
    private IDisposable? _activeBuildPin;
    private RuntimeProcess? _stagedRuntime;
    private Task _sceneRetirement = Task.CompletedTask;

    private sealed record SceneSwitchIntent(SavedSceneBuild Build, SavedSceneIdentity Identity,
        SavedSceneIdentity? Recent, long Started);

    private sealed record SwitchCandidate(SavedSceneWorkspace.HereStart Launch, SessionInfo Session, ViewportWindow Host,
        EditorWorker Worker, SceneWorkerPosts Posts);

    // During startup retain initial snapshots until the shell attaches the consumers.
    // Published notifications enter only through the currently active Worker.
    private sealed class SceneWorkerPosts(MainWindow shell)
    {
        private readonly List<Action> _pending = [];
        private EditorWorker? _worker;
        private bool _retired;
        internal bool Overflowed { get; private set; }

        internal void Post(Action action) => Dispatcher.UIThread.Post(() =>
        {
            if (_retired || shell._shuttingDown) return;
            if (_worker is { } current)
            {
                if (ReferenceEquals(shell._worker, current)) action();
            }
            else if (_pending.Count < 256) _pending.Add(action);
            else Overflowed = true;
        });

        internal void Publish(EditorWorker worker)
        {
            _worker = worker;
            foreach (var action in _pending)
                if (ReferenceEquals(shell._worker, worker) && !shell._shuttingDown) action();
            _pending.Clear();
        }

        internal void Retire() { _retired = true; _pending.Clear(); }
    }

    private bool ActiveWorkspaceScene(SavedSceneIdentity identity) =>
        _activeSavedScene == identity || _savedWorkspace is { } workspace &&
        _documentState.State is { Provenance: Atlantis.Gameplay.Authoring.Provenance.HandAuthored } document &&
        document.Scene == new AssetGuid(identity.Scene) && workspace.IsSavedSource(identity, document.Source);

    private bool CanOpenSelectedHere() => _savedWorkspace is not null &&
        _hereEligibility is { Build: { } build, Identity: { } identity } &&
        SelectedSavedInput() == build.Input && _savedAttempts.CanBuild(build.Input) &&
        (_savedAttempts.RecentTarget is null || _savedRecentVerified) && !ActiveWorkspaceScene(identity) && AllowOpenHere();

    private bool AllowOpenHere() => _runtime is { HasExited: false } && _worker?.LeaveEditingAvailable == true &&
        _viewport.Window is { } parent && parent.RuntimeChildIsHosted() &&
        _documentState.Availability == DocumentAvailability.Known && _documentState.Diagnostic is null &&
        !_leaveInProgress && !_referenceSessionFailed && !_recoveryDecision && !_referenceBusy &&
        !_addingMesh && !_creatingObject && !_duplicating && !_savingPrefab && !_reparentPending &&
        !_assetDropPending && !_assetDragSourceRunning && !_saveAsPending && _newScenePendingName is null &&
        !_importPending && !_importRunning && !_rebuildPending && !_rebuildRunning &&
        !_textureImports.Any(item => item.BlocksOtherWrites) && _materialWindow is null &&
        _staticGroupReviewWindow is null;

    private void SetupOpenHere()
    {
        _savedOpenHere.Classes.Add("editor-primary");
        _savedOpenHere.AddHandler(PointerPressedEvent, (_, _) => _leaveArmed = true, RoutingStrategies.Tunnel);
        _savedOpenHere.AddHandler(PointerReleasedEvent, (_, _) => Dispatcher.UIThread.Post(() => _leaveArmed = false),
            RoutingStrategies.Tunnel);
        _savedOpenHere.Click += async (_, _) => await OpenHere();
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.O || e.KeyModifiers != KeyModifiers.Control || !CanOpenSelectedHere()) return;
            e.Handled = true;
            _ = OpenHere();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        ToolTip.SetTip(_savedOpenHere, "Ctrl+O");
    }

    private async Task OpenHere()
    {
        _leaveArmed = false;
        if (_savedWorkspace is null || _hereEligibility is not { Build: { } build, Identity: { } identity } ||
            SelectedSavedInput() != build.Input || !AllowOpenHere() || ActiveWorkspaceScene(identity) ||
            _savedAttempts.RecentTarget is not null && !_savedRecentVerified ||
            !_savedAttempts.BeginSwitch(build.Input)) return;
        var transfer = new SceneSwitchIntent(build, identity, _savedAttempts.RecentTarget, Stopwatch.GetTimestamp());
        _savedCheck?.Cancel();
        _savedOpenResult.Text = "Preparing to switch to " + identity.Name;
        using var cancellation = new CancellationTokenSource();
        _sceneSwitchCancellation = cancellation;
        UpdateSavedSceneButtons();
        try
        {
            await AskToLeave(reopen: false, transfer);
            await _sceneRetirement;
        }
        finally
        {
            _sceneSwitchCancellation = null;
            _savedAttempts.FinishSwitch();
            if (!_shuttingDown) UpdateSavedSceneButtons();
        }
    }

    private async Task<bool> SwitchAfterLeave(SceneSwitchIntent intent, EditorWorker origin, DocumentObservation reviewed,
        DocumentLeaveWindow dialog, bool saved)
    {
        var cancellation = _sceneSwitchCancellation!;
        var userChoice = dialog.Opening(intent.Identity.Name);
        _ = ObserveCancel();
        ViewportWindow? viewport = null;
        var workspace = _savedWorkspace!;
        SavedSceneWorkspace.HereStart? launch = null;
        SceneWorkerPosts? posts = null;
        EditorWorker? worker = null;
        bool promoted = false;
        try
        {
            viewport = _viewport.Stage();
            var handle = (ulong)viewport.Handle.ToInt64();
            launch = await Task.Run(() => workspace.StartHere(intent.Build, intent.Recent, handle,
                _options.ProjectAssets, _options.AllowPrefabRegistration, cancellation.Token));
            _stagedRuntime = launch.Runtime;
            using var untilReady = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
            untilReady.CancelAfter(TimeSpan.FromSeconds(120));
            var info = await Task.Run(() => launch.Runtime.WaitForSession(TimeSpan.FromSeconds(120), untilReady.Token));
            var scene = new AssetGuid(intent.Identity.Scene);
            if (launch.Identity != intent.Identity || info.Pid != launch.Runtime.Pid || info.Scene != scene ||
                !_viewport.IsStaged(viewport) || info.Window is not ulong child || !viewport.BindOwnedRuntimeChild(child, launch.Runtime.Pid))
                throw new IOException("The candidate does not own the expected scene and viewport.");
            posts = new(this);
            worker = new EditorWorker(info, posts.Post, _log) { SessionPath = launch.Runtime.SessionPath };
            worker.Start();
            var proof = await worker.ReviewStagedScene(scene, launch.Source, intent.Build.Files.Source)
                .WaitAsync(untilReady.Token);
            if (proof is null) throw new IOException("The candidate did not open the verified source as an editable scene.");
            if (!await Task.Run(() => workspace.VerifyStarted(launch)).WaitAsync(untilReady.Token))
                throw new IOException("The destination source or build changed during launch.");
            proof = await worker.ReviewStagedScene(scene, launch.Source, intent.Build.Files.Source, proof.State.Token)
                .WaitAsync(untilReady.Token);
            if (proof is null) throw new IOException("The candidate document changed during startup.");
            var final = await origin.ReviewSwitchOrigin().WaitAsync(untilReady.Token);
            if (final is null || final.State != reviewed ||
                !origin.IsHierarchyObservationCurrent(final.Lifetime, final.Observation))
                throw new IOException("The original document changed during startup. Review it and switch again.");
            if (untilReady.IsCancellationRequested || _shuttingDown || !ReferenceEquals(_worker, origin) ||
                _runtime is not { HasExited: false } || !origin.LeaveEditingAvailable ||
                launch.Runtime.HasExited || !worker.LeaveEditingAvailable || posts.Overflowed ||
                !worker.IsHierarchyObservationCurrent(proof.Lifetime, proof.Observation) ||
                !_viewport.IsStaged(viewport) || !viewport.RuntimeChildIsHosted())
                throw new IOException("The scene switch expired before publication.");

            PromoteScene(new(launch, info, viewport, worker, posts), intent);
            promoted = true;
            try { workspace.RecordPromoted(launch.Identity); }
            catch (Exception error) when (SavedSceneWorkspace.IsLocalFailure(error))
            { _savedRecentFeedback.Text = "Recent history could not be updated. " + error.Message; }
            _ = RefreshSavedRecent();
            return true;
        }
        catch (OperationCanceledException)
        {
            SetFailure(cancellation.IsCancellationRequested ? "Switch canceled." : "The candidate did not become ready before the startup deadline.");
            return false;
        }
        catch (Exception error) when (SavedSceneWorkspace.IsLocalFailure(error) || error is GameplayException)
        {
            SetFailure("Could not open " + intent.Identity.Name + ". " + error.Message);
            return false;
        }
        finally
        {
            _stagedRuntime = null;
            if (!promoted && viewport is not null)
            {
                posts?.Retire();
                if (launch is not null) await RetireScene(launch.Runtime, worker, viewport, launch.Pin, staged: true);
                else _viewport.CancelStage(viewport);
            }
        }

        async Task ObserveCancel()
        {
            if (await userChoice == LeaveChoice.Cancel && ReferenceEquals(_sceneSwitchCancellation, cancellation))
                cancellation.Cancel();
        }

        void SetFailure(string reason)
        {
            _savedOpenResult.Text = (saved ? "Saved the original scene. " : "") + reason +
                (launch is null ? "" : "\nLog: " + launch.Runtime.LogPath);
            _savedOpenResult.Foreground = EditorVisuals.Warning;
            _log.Write("open here: " + _savedOpenResult.Text);
        }
    }

    private void PromoteScene(SwitchCandidate candidate, SceneSwitchIntent intent)
    {
        var priorRuntime = _runtime!;
        var priorWorker = _worker;
        var priorPin = _activeBuildPin;
        _worker = null;
        CloseSceneViews();
        var retired = _viewport.Promote(candidate.Host);
        WireViewportWindow(candidate.Host);
        _runtime = candidate.Launch.Runtime;
        _activeBuildPin = candidate.Launch.Pin;
        _activeSavedScene = intent.Identity;
        Title = "Atlantis Editor · " + intent.Identity.Name;
        ShowWorkspaceSceneName(intent.Identity.Name);
        _activeWorkspaceScene.Text = "Current scene: " + intent.Identity.Name;
        OnSession(_runtime, candidate.Session, Stopwatch.GetElapsedTime(intent.Started).TotalMilliseconds,
            _runtime.SessionPath, candidate.Worker);
        candidate.Posts.Publish(candidate.Worker);
        _savedOpenResult.Text = $"Opened {intent.Identity.Name} here.";
        _savedOpenResult.Foreground = EditorVisuals.Success;
        _sceneRetirement = RetireScene(priorRuntime, priorWorker, retired, priorPin, staged: false);
        _log.Write($"open here: {intent.Identity.Name} {candidate.Session.Scene}, pid {_runtime.Pid}, " +
            $"{Stopwatch.GetElapsedTime(intent.Started).TotalMilliseconds:F0} ms to editable view");
    }

    private async Task RetireScene(RuntimeProcess process, EditorWorker? worker, ViewportWindow window,
        IDisposable? pin, bool staged)
    {
        worker?.Stop();
        window.RequestRuntimeClose();
        try { await Task.Run(() => { process.Dispose(); worker?.Dispose(); }); }
        finally
        {
            if (staged) _viewport.CancelStage(window);
            else window.Dispose();
            pin?.Dispose();
        }
    }

    private void CloseSceneViews()
    {
        CloseWorkspaceMenus();
        _namedSelectionsWindow?.Close();
        _renderLooksWindow?.Close();
        _sceneEnvironmentWindow?.Close();
        _sceneStatistics?.Close();
        _materialDiagnosticWindow?.Close();
        _bistroCompare?.Close();
        _bookmarkComparison?.Close();
        _bookmarkWindow?.Close();
        _directionalShadowComparison?.Close();
        CancelMarquee();
        CancelAlignment();
        LeaveBistroView();
        _allowGizmoPreview = false;
        _gizmoShown = null;
        _gizmoGrab = null;
        _markers = Array.Empty<Marker>();
        _batchView = null;
        _inspectorShown = null;
        _inspectorPanel.Children.Clear();
        _undo.IsEnabled = _redo.IsEnabled = false;
    }
}
