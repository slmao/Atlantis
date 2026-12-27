using System;
using System.Diagnostics;
using System.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;

namespace Atlantis.Editor;

public sealed partial class MainWindow
{
    private readonly DispatcherTimer _playtestTick = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private ulong _playtestNextIntent;
    private ulong _playtestIntent;
    private ulong _playtestGeneration;
    private ulong _playtestSequence;
    private long _playtestInputEpoch;
    private long _playtestEnteredAt;
    private long _playtestExitedAt;
    private long _playtestSampleAt;
    private long _playtestSentAt;
    private bool _playtestCaptured;
    private bool _playtestClick;
    private long _playtestReleaseAt;
    private bool _playtestPoseDirty;
    private bool _playtestPoseInFlight;
    private PlaytestNavigation? _playtestNavigation;
    private PlaytestPhase _playtestPhase;
    private SceneInput? _playtestDraft;
    private PlaytestCameraChoice? _playtestStartCamera;

    private HierarchyRow? SelectedPlaytestCamera() =>
        _selection.Node is EntityGuid node &&
        _markers.Any(marker => marker.Entity == node && marker.Kind == MarkerKind.Camera) &&
        _hierarchyPathRows.TryGetValue(node, out var row) ? row : null;

    private void ChoosePlaytestStart()
    {
        if (PlaytestActive || _worker is not { } worker || SelectedPlaytestCamera() is not { } row) return;
        _playtestStartCamera = new(row.Node, row.Incarnation, worker.MeshDocumentLifetime, row.Name);
        SetPlaytestFeedback("Play start · " + _playtestStartCamera.Label);
    }

    private void UseActivePlaytestCamera()
    {
        if (PlaytestActive) return;
        _playtestStartCamera = null;
        SetPlaytestFeedback("Play start · active scene camera");
    }

    private void SetPlaytestFeedback(string text, string? tip = null)
    {
        _viewportNavFeedback.Text = text;
        if (tip is not null) ToolTip.SetTip(_viewportNavFeedback, tip);
        UpdateViewportContextStrip();
    }
    private Action? _playtestAfterStop;

    private bool PlaytestActive => _playtestIntent != 0 || ProjectPlaytestActive;

    private void WirePlaytest()
    {
        _play.Click += (_, _) => TogglePlaytest();
        _play.AddHandler(PointerPressedEvent, (_, _) => _leaveArmed = true, RoutingStrategies.Tunnel);
        _play.AddHandler(PointerReleasedEvent, (_, _) => Dispatcher.UIThread.Post(() => _leaveArmed = false),
            RoutingStrategies.Tunnel);
        _playtestTick.Tick += (_, _) => TickPlaytest();
        Deactivated += (_, _) => ReleasePlaytestInput();
        PositionChanged += (_, _) => ReleasePlaytestInput();
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (PlaytestActive && (e.Source is not Control source ||
                (!ReferenceEquals(source, _play) && !source.GetVisualAncestors().Contains(_play))))
                e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    private void TogglePlaytest()
    {
        _leaveArmed = false;
        if (HasStandaloneProject)
        {
            if (ProjectPlaytestActive) RequestStandaloneProjectPlaytestStop();
            else StartStandaloneProjectPlaytest();
            return;
        }
        if (PlaytestActive)
        {
            RequestPlaytestStop();
            return;
        }
        if (_worker is not { } worker || _runtime is null || _options.AttachSession is not null ||
            _viewport.Window is not { } host || !host.RuntimeChildIsHosted() ||
            _leaveInProgress || _recoveryDecision || _sceneSwitchCancellation is not null || _savedAttempts.Busy ||
            HasActiveSingleGizmo || _groupGrab is not null || _marqueeAnchor is not null ||
            _assetDrag is not null || _hierarchyDrag is not null || _assetDropPending || _alignmentId is not null ||
            _pendingSceneFieldEdits != 0 || _materialWindow is not null || _referenceWindow is not null)
        {
            SetPlaytestFeedback("Play needs a hosted scene. Finish any active edit or gesture first.");
            return;
        }
        CancelAxisScrub();
        CloseWorkspaceMenus();
        CloseCommandPalette();
        CancelViewportNavigation();
        _playtestDraft = CurrentSceneInput();
        _pendingInspectorBlur = null;
        ++_pickRequest;
        _playtestIntent = ++_playtestNextIntent;
        _playtestPhase = PlaytestPhase.Starting;
        _playtestEnteredAt = Stopwatch.GetTimestamp();
        _playtestExitedAt = 0;
        _playtestSequence = 0;
        _playtestSentAt = 0;
        SetPlaytestFeedback("Starting Play…");
        UpdatePlaytestControls();
        worker.BeginPlaytest(_playtestIntent, _playtestStartCamera);
    }

    private void RequestPlaytestStop(Action? after = null)
    {
        if (ProjectPlaytestActive)
        {
            RequestStandaloneProjectPlaytestStop(after);
            return;
        }
        if (!PlaytestActive) return;
        _playtestAfterStop ??= after;
        if (_playtestPhase == PlaytestPhase.Stopping) return;
        ReleasePlaytestInput();
        _playtestPhase = PlaytestPhase.Stopping;
        _playtestExitedAt = Stopwatch.GetTimestamp();
        SetPlaytestFeedback("Returning to the edit view…");
        UpdatePlaytestControls();
        _worker?.StopPlaytest(_playtestIntent);
    }

    private void OnPlaytestChanged(ulong intent, PlaytestStatus? status, string? message)
    {
        if (_playtestIntent != intent || _shuttingDown) return;
        if (status is null || status.Phase == PlaytestPhase.Invalidated)
        {
            FinishPlaytest(message ?? "Play ended because its scene projection changed.", false);
            return;
        }
        if (status.Phase == PlaytestPhase.Stopped && status.Marker is ulong end)
        {
            FinishPlaytest("Returned to the edit view.", true);
            if (_playtestExitedAt != 0) LogPlaytestBoundary("Stop", _playtestExitedAt, intent, status.Generation, end);
            return;
        }
        if (_playtestPhase == PlaytestPhase.Stopping) return;
        if (status is { Phase: PlaytestPhase.Playing, Marker: ulong marker, Start: { } start })
        {
            var pose = new CameraPose(start.WorldMatrix.ToArray(), new(start.FovYRadians, start.NearZ, start.FarZ));
            _playtestNavigation = PlaytestNavigation.Start(pose);
            if (_playtestNavigation is null)
            {
                RequestPlaytestStop();
                return;
            }
            _playtestGeneration = status.Generation;
            _playtestPhase = PlaytestPhase.Playing;
            SetPlaytestFeedback("Game view · click the viewport to move.",
                message is not null ? "Play start · " + message : null);
            if (message is not null) _log.Write("playtest start " + message);
            LogPlaytestBoundary("Play", _playtestEnteredAt, intent, status.Generation, marker);
            UpdatePlaytestControls();
        }
    }

    private void FinishPlaytest(string message, bool restore)
    {
        ReleasePlaytestInput();
        _playtestIntent = 0;
        _playtestPhase = PlaytestPhase.Idle;
        _playtestNavigation = null;
        _playtestPoseInFlight = false;
        SetPlaytestFeedback(message);
        UpdatePlaytestControls();
        if (restore && _playtestDraft is { } draft && TopLevel.GetTopLevel(draft.Box) == this &&
            draft.Box.Text == draft.Draft.Text)
        {
            draft.Box.Focus();
            draft.Box.CaretIndex = draft.Caret;
            draft.Box.SelectionStart = draft.Start;
            draft.Box.SelectionEnd = draft.End;
        }
        _playtestDraft = null;
        var after = _playtestAfterStop;
        _playtestAfterStop = null;
        after?.Invoke();
    }

    private void LogPlaytestBoundary(string operation, long startedAt, ulong intent, ulong generation, ulong marker) =>
        _log.Write(FormattableString.Invariant(
            $"playtest {operation} intent {intent} generation {generation} marker {marker}: {Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F1} ms"));

    private void UpdatePlaytestControls()
    {
        string action = PlaytestActive ? "Stop" : "Play";
        if (!Equals(_play.Content, action)) _play.Content = action;
        _play.Classes.Set("workspace-play-active", PlaytestActive);
        UpdateTransportPresentation();
        AutomationProperties.SetName(_play, action);
        ToolTip.SetTip(_play, action);
        _play.IsEnabled = _playtestPhase != PlaytestPhase.Stopping &&
            _projectPlaytestPhase != ProjectPlaytestPhase.Stopping &&
            (PlaytestActive || _runtime is not null);
        _pause.IsEnabled = !PlaytestActive && _lastTransportRunning;
        _step.IsEnabled = !PlaytestActive && !_lastTransportRunning;
        _viewportPlayFrame.BorderThickness = new Avalonia.Thickness(PlaytestActive ? 2 : 0);
        UpdateViewportContextStrip();
    }

    private bool _lastTransportRunning = true;

    private void OnPlaytestPointer(ViewportWindow window, ViewportPointerEvent pointer)
    {
        if (_playtestPhase != PlaytestPhase.Playing || _playtestNavigation is not { } navigation) return;
        if (_playtestCaptured)
        {
            if (!window.HasPlaytestCapture) { ReleasePlaytestInput(); return; }
            if (pointer.Kind != ViewportPointer.Move) return;
            // The Runtime can have forwarded a move before the recenter. Read the
            // current cursor once, so an older message cannot move the camera again.
            if (!window.TryReadPlaytestDelta(out int dx, out int dy))
            {
                ReleasePlaytestInput();
                return;
            }
            if (navigation.Look(dx, dy))
            {
                _playtestPoseDirty = true;
                if (!window.RecenterPlaytestPointer()) ReleasePlaytestInput();
            }
            return;
        }
        if (pointer.Kind == ViewportPointer.LeftDown)
        {
            _playtestReleaseAt = 0;
            _playtestClick = true;
        }
        if (pointer.Kind != ViewportPointer.LeftUp || !_playtestClick) return;
        _playtestClick = false;
        if (pointer.X < 0 || pointer.Y < 0 || pointer.X >= window.Width || pointer.Y >= window.Height) return;
        _playtestReleaseAt = pointer.ArrivalTicks;
        // The child forwards button-up before releasing its own native capture.
        Dispatcher.UIThread.Post(() => TryPlaytestCapture(window), DispatcherPriority.Background);
    }

    private void OnPlaytestCaptureChanged(ViewportWindow window)
    {
        // The Runtime child's earlier capture-change can arrive after the host
        // acquired capture itself. Current native ownership takes precedence.
        if (_playtestCaptured)
        {
            if (!window.HasPlaytestCapture) ReleasePlaytestInput();
        }
        else TryPlaytestCapture(window);
    }

    private void TryPlaytestCapture(ViewportWindow window)
    {
        if (_playtestCaptured || _playtestPhase != PlaytestPhase.Playing || !IsActive ||
            !ReferenceEquals(_viewport.Window, window) || _playtestReleaseAt == 0 ||
            Stopwatch.GetElapsedTime(_playtestReleaseAt).TotalMilliseconds > 150 ||
            !window.TakePlaytestCapture()) return;
        _playtestReleaseAt = 0;
        _playtestCaptured = true;
        _playtestInputEpoch = _worker?.SetPlaytestInput(true) ?? 0;
        _playtestSampleAt = Stopwatch.GetTimestamp();
        SetPlaytestFeedback("Game view · W/A/S/D to move · Esc to release input.");
        _log.Write("playtest input captured");
        _playtestTick.Start();
    }

    private void OnPlaytestNativeKey(int key, bool down)
    {
        if (!_playtestCaptured || _playtestNavigation is not { } navigation) return;
        if (down && key == 0x1b) { ReleasePlaytestInput(); return; }
        var movement = key switch
        {
            0x57 => PlaytestNavigation.Movement.Forward,
            0x41 => PlaytestNavigation.Movement.Left,
            0x53 => PlaytestNavigation.Movement.Backward,
            0x44 => PlaytestNavigation.Movement.Right,
            _ => (PlaytestNavigation.Movement)0,
        };
        if (movement != 0) navigation.SetMovement(movement, down);
    }

    private void ReleasePlaytestInput()
    {
        _playtestClick = false;
        _playtestReleaseAt = 0;
        _playtestPoseDirty = false;
        _playtestNavigation?.ReleaseInput();
        _playtestTick.Stop();
        if (!_playtestCaptured) return;
        _playtestCaptured = false;
        _worker?.SetPlaytestInput(false);
        _viewport.Window?.ReleasePlaytestCapture();
        _log.Write("playtest input released");
        if (_playtestPhase == PlaytestPhase.Playing)
            SetPlaytestFeedback("Game view · click the viewport to recapture input.");
    }

    private void TickPlaytest()
    {
        if (!_playtestCaptured || _playtestNavigation is not { } navigation ||
            _viewport.Window is not { HasPlaytestCapture: true } || !IsActive)
        {
            ReleasePlaytestInput();
            return;
        }
        long now = Stopwatch.GetTimestamp();
        _playtestPoseDirty |= navigation.Advance((float)Stopwatch.GetElapsedTime(_playtestSampleAt, now).TotalSeconds);
        _playtestSampleAt = now;
        if (!_playtestPoseDirty || _playtestPoseInFlight || _worker is not { } worker ||
            Stopwatch.GetElapsedTime(_playtestSentAt, now).TotalSeconds < 1.0 / 30) return;
        _playtestSentAt = now;
        _playtestPoseDirty = false;
        _playtestPoseInFlight = true;
        ulong intent = _playtestIntent;
        worker.SendPlaytestPose(intent, _playtestGeneration, _playtestInputEpoch, ++_playtestSequence, navigation.Pose(), () =>
        {
            if (_playtestIntent == intent) _playtestPoseInFlight = false;
        });
    }
}
