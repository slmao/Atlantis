// Spec 0192 R3/R4 / ADR-0233 D3/D4 (Plan 0192 M4): Windows Editor one-click
// RenderDoc frame capture button, View menu trigger, on-demand RenderDoc
// Runtime relaunch with camera pose preservation & unsaved-edit guard, and
// automatic detached qrenderdoc.exe launch.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Remote;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Atlantis.Editor;

public sealed partial class MainWindow
{
    private readonly Button _renderDocCapture = new() { Content = "RenderDoc", Focusable = true, IsEnabled = false };
    private bool _renderDocEnabled;
    private bool _renderDocAttached;
    private string? _lastRenderDocCapturePath;
    private Window? _renderDocConfirmWindow;
    private Window? _renderDocNoticeWindow;

    internal bool RenderDocAttached => _renderDocAttached;
    internal bool RenderDocBusy => _renderDocBusy || _renderDocRestarting;
    internal string? LastRenderDocCapturePath => _lastRenderDocCapturePath;

    private void ConfigureRenderDocButton()
    {
        AutomationProperties.SetName(_renderDocCapture, "Capture RenderDoc Frame");
        ToolTip.SetShowOnDisabled(_renderDocCapture, true);
        _renderDocCapture.Classes.Add("workspace-command");
        _renderDocCapture.Click += (_, _) => TriggerRenderDocCapture();
        UpdateRenderDocButton();
    }

    private bool CanTriggerRenderDocCapture() =>
        SyncOperations().CanTriggerRenderDocCapture(_worker is not null);

    private void UpdateRenderDocButton()
    {
        bool ready = _renderDocAttached && !_renderDocBusy && !_renderDocRestarting;
        _renderDocCapture.IsEnabled = CanTriggerRenderDocCapture();
        _renderDocCapture.Classes.Set("workspace-toggle-active", ready);

        IBrush? iconBrush = ready ? EditorVisuals.Accent : null;
        bool compact = _viewportBarCompact;
        _renderDocCapture.ContentTemplate = new FuncDataTemplate<string>((_, _) => compact
            ? EditorVisuals.WorkspaceLabel(EditorVisuals.RenderDocCapture, "Capture RenderDoc Frame", iconBrush)
            : EditorVisuals.WorkspaceIcon(EditorVisuals.RenderDocCapture, iconBrush));

        string tip = _renderDocRestarting
            ? "Restarting Runtime with RenderDoc…"
            : _renderDocBusy
                ? "Capturing RenderDoc frame…"
                : _renderDocAttached
                    ? "Capture RenderDoc Frame (RenderDoc ready — click to capture and open in RenderDoc)"
                    : "Capture RenderDoc Frame (click to enable RenderDoc on Runtime and capture)";
        ToolTip.SetTip(_renderDocCapture, tip);
    }

    internal void TriggerRenderDocCapture()
    {
        if (!CanTriggerRenderDocCapture())
        {
            _log.Write($"renderdoc: trigger ignored (worker={_worker is not null}, attached={_renderDocAttached}, busy={_renderDocBusy}, restarting={_renderDocRestarting}, leave={_leaveInProgress}, recovery={_recoveryDecision}, confirm={_renderDocConfirmWindow is not null}, playtest={PlaytestActive})");
            return;
        }
        CloseWorkspaceMenus();
        if (_renderDocAttached)
        {
            BeginRenderDocCaptureOnCurrentRuntime(restoreCamera: null);
            return;
        }
        _ = RunUnattachedRenderDocCaptureSafelyAsync();
    }

    private async Task RunUnattachedRenderDocCaptureSafelyAsync()
    {
        try
        {
            await HandleUnattachedRenderDocCaptureAsync();
        }
        catch (Exception error)
        {
            _log.Write("renderdoc: unexpected error: " + error);
            if (!_shuttingDown)
            {
                _editLine.Text = "RenderDoc error: " + error.Message;
                UpdateRenderDocButton();
            }
        }
    }

    private async Task HandleUnattachedRenderDocCaptureAsync()
    {
        RenderDocDiscovery discovery = DiscoverWindowsRenderDoc();
        if (!discovery.IsInstalled)
        {
            const string message = "RenderDoc is not installed. Install RenderDoc from https://renderdoc.org/ to capture frames.";
            _editLine.Text = message;
            _log.Write("renderdoc: " + message);
            await ShowRenderDocNoticeAsync("RenderDoc Not Installed", message);
            return;
        }
        if (_runtime is null)
        {
            const string message = "This Editor is attached to an external Runtime. Start atlantis_runtime with ENABLE_VULKAN_RENDERDOC_CAPTURE=1 to capture RenderDoc frames.";
            _editLine.Text = message;
            _log.Write("renderdoc: " + message);
            await ShowRenderDocNoticeAsync("External Runtime Attached", message);
            return;
        }

        bool confirmed = await ConfirmEnableRenderDocAsync();
        if (!confirmed || _shuttingDown || !CanTriggerRenderDocCapture()) return;

        EditorCamera? savedCamera = _sceneProjection is null && _cameraInitialized ? _camera.Copy() : null;
        bool restarted = false;
        await AskToLeave(reopen: false, transfer: null, onRenderDocRestart: async origin =>
        {
            restarted = await RestartRuntimeWithRenderDocAsync(origin, savedCamera);
            return restarted;
        });

        if (!restarted || _shuttingDown) return;
        BeginRenderDocCaptureOnCurrentRuntime(savedCamera);
    }

    private async Task<bool> ConfirmEnableRenderDocAsync()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirm = new Button { Content = "Enable RenderDoc & Capture" };
        confirm.Classes.Add("editor-primary");
        AutomationProperties.SetName(confirm, "Enable RenderDoc & Capture");
        var cancel = new Button { Content = "Cancel" };
        AutomationProperties.SetName(cancel, "Cancel");

        var body = EditorVisuals.Stack(10,
            EditorVisuals.Heading("Enable RenderDoc Capture"),
            EditorVisuals.Secondary(
                "Vulkan requires RenderDoc's capture layer to be enabled when atlantis_runtime starts.\n\n" +
                "Restart the viewport Runtime with RenderDoc enabled? Your current camera view will be preserved, " +
                "and subsequent clicks will capture instantaneously for the rest of this session."),
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 8,
                Children = { cancel, confirm },
            });

        var dialog = new Window
        {
            Title = "Enable RenderDoc",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Border { Padding = new Thickness(16), Child = body },
        };
        AutomationProperties.SetName(dialog, "Enable RenderDoc");

        confirm.Click += (_, _) => { tcs.TrySetResult(true); dialog.Close(); };
        cancel.Click += (_, _) => { tcs.TrySetResult(false); dialog.Close(); };
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; tcs.TrySetResult(false); dialog.Close(); }
            else if (e.Key == Key.Enter) { e.Handled = true; tcs.TrySetResult(true); dialog.Close(); }
        };
        dialog.Closed += (_, _) =>
        {
            tcs.TrySetResult(false);
            if (ReferenceEquals(_renderDocConfirmWindow, dialog)) _renderDocConfirmWindow = null;
            UpdateRenderDocButton();
        };

        _renderDocConfirmWindow = dialog;
        UpdateRenderDocButton();
        _log.Write("renderdoc: opening Enable RenderDoc confirmation dialog");
        await dialog.ShowDialog(this);
        return await tcs.Task;
    }

    private async Task ShowRenderDocNoticeAsync(string title, string message)
    {
        var ok = new Button { Content = "OK" };
        ok.Classes.Add("editor-primary");
        var body = EditorVisuals.Stack(10,
            EditorVisuals.Heading(title),
            EditorVisuals.Details(message),
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Children = { ok },
            });
        var dialog = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Border { Padding = new Thickness(16), Child = body },
        };
        AutomationProperties.SetName(dialog, title);
        ok.Click += (_, _) => dialog.Close();
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Escape or Key.Enter) { e.Handled = true; dialog.Close(); }
        };
        dialog.Closed += (_, _) =>
        {
            if (ReferenceEquals(_renderDocNoticeWindow, dialog)) _renderDocNoticeWindow = null;
        };
        _renderDocNoticeWindow = dialog;
        await dialog.ShowDialog(this);
    }

    internal static string FormatDiffuseGiLabel(string? mode) => mode switch
    {
        "probe-world" => "ProbeWorld (ROMA-2Z)",
        "probe-hybrid" => "ProbeHybrid (World + Screen)",
        "probe-surfel" => "ProbeSurfel (Persistent Surfels)",
        _ => "Legacy (SSGI)",
    };

    internal static string FormatSpecularGiLabel(string? mode) => mode switch
    {
        "hybrid" => "Hybrid (SSR + ROMA-2Z)",
        _ => "Off (IBL Only)",
    };

    internal static string FormatGiQualityLabel(string? tier) => tier switch
    {
        "off" => "Off (IBL Only)",
        "low" => "Low (WorldProbe Near)",
        "medium" => "Medium (Surfel 16K + Spec 1/4)",
        "high" => "High (Surfel 32K + Spec 1/2)",
        _ => "Custom",
    };

    internal static string GiQualityEffectiveDiffuseMode(string? tier) => tier switch
    {
        "low" => "probe-world",
        "medium" or "high" => "probe-surfel",
        _ => "legacy",
    };

    internal static string GiQualityEffectiveSpecularMode(string? tier) => tier switch
    {
        "medium" or "high" => "hybrid",
        _ => "off",
    };

    private async Task<bool> RestartRuntimeWithRenderDocAsync(EditorWorker origin, EditorCamera? savedCamera) =>
        await RestartOwnedRuntimeAsync(
            origin,
            savedCamera,
            launch => launch with { EnableRenderDoc = true },
            "Restarting Runtime with RenderDoc…",
            "Could not enable RenderDoc: ",
            "renderdoc",
            requireRenderDocReady: true);

    private async Task<bool> RestartRuntimeWithDiffuseGiAsync(EditorWorker origin, EditorCamera? savedCamera, string targetMode)
    {
        string normalized = targetMode is ("probe-world" or "probe-hybrid" or "probe-surfel") ? targetMode : "legacy";
        string label = FormatDiffuseGiLabel(normalized);
        return await RestartOwnedRuntimeAsync(
            origin,
            savedCamera,
            launch =>
            {
                string? preservedSpec = launch.SpecularGiMode ??
                    (launch.GiQualityTier is not null ? GiQualityEffectiveSpecularMode(launch.GiQualityTier) : null);
                bool needsDeferred = normalized != "legacy" || string.Equals(preservedSpec, "hybrid", StringComparison.OrdinalIgnoreCase);
                return launch with
                {
                    RenderPath = needsDeferred ? "deferred" : launch.RenderPath,
                    DiffuseGiMode = normalized,
                    SpecularGiMode = preservedSpec,
                    GiQualityTier = null,
                };
            },
            $"Restarting Runtime with Diffuse GI ({label})…",
            "Could not switch Diffuse GI: ",
            "diffuse-gi",
            requireRenderDocReady: false);
    }

    internal async Task<bool> SwitchDiffuseGiModeAsync(string targetMode)
    {
        if (_runtime is not { HasExited: false } || _worker is null || _shuttingDown ||
            _referenceSessionFailed || _leaveInProgress || _recoveryDecision || PlaytestActive ||
            _renderDocRestarting || _renderDocBusy)
        {
            return false;
        }
        string? activeTier = _runtime.Launch.GiQualityTier ?? _options.GiQualityTier;
        string active = activeTier is not null
            ? GiQualityEffectiveDiffuseMode(activeTier)
            : (_runtime.Launch.DiffuseGiMode ?? _options.DiffuseGiMode ?? "legacy");
        if (string.Equals(active, targetMode, StringComparison.OrdinalIgnoreCase) && activeTier is null) return true;

        EditorCamera? savedCamera = _sceneProjection is null && _cameraInitialized ? _camera.Copy() : null;
        string label = FormatDiffuseGiLabel(targetMode);
        bool restarted = false;
        await AskToLeave(
            reopen: false,
            transfer: null,
            onRenderDocRestart: async origin =>
            {
                restarted = await RestartRuntimeWithDiffuseGiAsync(origin, savedCamera, targetMode);
                return restarted;
            },
            restartConsequence: $"Restarting the Runtime with Diffuse GI ({label}) replaces the running session.");
        return restarted;
    }

    private async Task<bool> RestartRuntimeWithSpecularGiAsync(EditorWorker origin, EditorCamera? savedCamera, string targetMode)
    {
        string normalized = string.Equals(targetMode, "hybrid", StringComparison.OrdinalIgnoreCase) ? "hybrid" : "off";
        string label = FormatSpecularGiLabel(normalized);
        return await RestartOwnedRuntimeAsync(
            origin,
            savedCamera,
            launch =>
            {
                string? preservedDiff = launch.DiffuseGiMode ??
                    (launch.GiQualityTier is not null ? GiQualityEffectiveDiffuseMode(launch.GiQualityTier) : null);
                bool needsDeferred = normalized != "off" || (preservedDiff is not null && preservedDiff != "legacy");
                return launch with
                {
                    RenderPath = needsDeferred ? "deferred" : launch.RenderPath,
                    DiffuseGiMode = preservedDiff,
                    SpecularGiMode = normalized,
                    GiQualityTier = null,
                };
            },
            $"Restarting Runtime with Specular GI ({label})…",
            "Could not switch Specular GI: ",
            "specular-gi",
            requireRenderDocReady: false);
    }

    internal async Task<bool> SwitchSpecularGiModeAsync(string targetMode)
    {
        if (_runtime is not { HasExited: false } || _worker is null || _shuttingDown ||
            _referenceSessionFailed || _leaveInProgress || _recoveryDecision || PlaytestActive ||
            _renderDocRestarting || _renderDocBusy)
        {
            return false;
        }
        string? activeTier = _runtime.Launch.GiQualityTier ?? _options.GiQualityTier;
        string active = activeTier is not null
            ? GiQualityEffectiveSpecularMode(activeTier)
            : (_runtime.Launch.SpecularGiMode ?? _options.SpecularGiMode ?? "off");
        if (string.Equals(active, targetMode, StringComparison.OrdinalIgnoreCase) && activeTier is null) return true;

        EditorCamera? savedCamera = _sceneProjection is null && _cameraInitialized ? _camera.Copy() : null;
        string label = FormatSpecularGiLabel(targetMode);
        bool restarted = false;
        await AskToLeave(
            reopen: false,
            transfer: null,
            onRenderDocRestart: async origin =>
            {
                restarted = await RestartRuntimeWithSpecularGiAsync(origin, savedCamera, targetMode);
                return restarted;
            },
            restartConsequence: $"Restarting the Runtime with Specular GI ({label}) replaces the running session.");
        return restarted;
    }

    private async Task<bool> RestartRuntimeWithGiQualityAsync(EditorWorker origin, EditorCamera? savedCamera, string targetTier)
    {
        string normalized = targetTier is ("off" or "low" or "medium" or "high") ? targetTier : "off";
        string label = FormatGiQualityLabel(normalized);
        return await RestartOwnedRuntimeAsync(
            origin,
            savedCamera,
            launch => launch with
            {
                RenderPath = normalized != "off" ? "deferred" : launch.RenderPath,
                DiffuseGiMode = null,
                SpecularGiMode = null,
                GiQualityTier = normalized,
            },
            $"Restarting Runtime with GI Quality ({label})…",
            "Could not switch GI Quality: ",
            "gi-quality",
            requireRenderDocReady: false);
    }

    internal async Task<bool> SwitchGiQualityTierAsync(string targetTier)
    {
        if (_runtime is not { HasExited: false } || _worker is null || _shuttingDown ||
            _referenceSessionFailed || _leaveInProgress || _recoveryDecision || PlaytestActive ||
            _renderDocRestarting || _renderDocBusy)
        {
            return false;
        }
        if (targetTier is not ("off" or "low" or "medium" or "high")) return false;
        string? active = _runtime.Launch.GiQualityTier ?? _options.GiQualityTier;
        if (string.Equals(active, targetTier, StringComparison.OrdinalIgnoreCase)) return true;

        EditorCamera? savedCamera = _sceneProjection is null && _cameraInitialized ? _camera.Copy() : null;
        string label = FormatGiQualityLabel(targetTier);
        bool restarted = false;
        await AskToLeave(
            reopen: false,
            transfer: null,
            onRenderDocRestart: async origin =>
            {
                restarted = await RestartRuntimeWithGiQualityAsync(origin, savedCamera, targetTier);
                return restarted;
            },
            restartConsequence: $"Restarting the Runtime with GI Quality ({label}) replaces the running session.");
        return restarted;
    }

    internal async Task<bool> ReloadRuntimeAfterAssetCookAsync(string progressMessage)
    {
        if (_runtime is not { HasExited: false } || _worker is null || _shuttingDown ||
            _referenceSessionFailed || _leaveInProgress || _recoveryDecision || PlaytestActive ||
            _renderDocRestarting || _renderDocBusy)
            return false;

        EditorCamera? savedCamera = _sceneProjection is null && _cameraInitialized ? _camera.Copy() : null;
        bool restarted = false;
        await AskToLeave(
            reopen: false,
            transfer: null,
            onRenderDocRestart: async origin =>
            {
                restarted = await RestartOwnedRuntimeAsync(
                    origin,
                    savedCamera,
                    launch => launch,
                    progressMessage,
                    "Could not reload Runtime: ",
                    "material-reload",
                    requireRenderDocReady: false);
                return restarted;
            },
            restartConsequence: "Reloading the Runtime refreshes cooked materials and textures in the Viewport.");
        return restarted;
    }

    private async Task<bool> RestartOwnedRuntimeAsync(
        EditorWorker origin,
        EditorCamera? savedCamera,
        Func<RuntimeLaunch, RuntimeLaunch> mutateLaunch,
        string progressMessage,
        string failurePrefix,
        string logTag,
        bool requireRenderDocReady)
    {
        if (_runtime is not { HasExited: false } currentRuntime || !ReferenceEquals(_worker, origin) || _shuttingDown)
            return false;

        _renderDocRestarting = true;
        _renderDocBusy = true;
        UpdateRenderDocButton();
        _editLine.Text = progressMessage;
        _log.Write($"{logTag}: restarting owned Runtime");

        long started = Stopwatch.GetTimestamp();
        ViewportWindow? stagedViewport = null;
        RuntimeProcess? nextRuntime = null;
        SceneWorkerPosts? posts = null;
        EditorWorker? nextWorker = null;
        bool promoted = false;
        bool reopenPostProcessing = _postProcessingVisible;

        try
        {
            stagedViewport = _viewport.Stage();
            ulong handle = (ulong)stagedViewport.Handle.ToInt64();
            RuntimeLaunch nextLaunch = mutateLaunch(currentRuntime.Launch) with
            {
                ParentWindow = handle,
                WorkDirectory = RuntimeProcess.NewWorkDirectory(),
            };

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            nextRuntime = await Task.Run(() => RuntimeProcess.Start(nextLaunch), timeout.Token);
            _stagedRuntime = nextRuntime;
            SessionInfo info = await Task.Run(() => nextRuntime.WaitForSession(TimeSpan.FromSeconds(120), timeout.Token), timeout.Token);

            if (info.Pid != nextRuntime.Pid || info.Window is not ulong child ||
                !_viewport.IsStaged(stagedViewport) || !stagedViewport.BindOwnedRuntimeChild(child, nextRuntime.Pid))
            {
                throw new IOException("The restarted Runtime did not bind its viewport cleanly.");
            }

            posts = new SceneWorkerPosts(this);
            nextWorker = new EditorWorker(info, posts.Post, _log)
            {
                MeasureLatency = _measureLatency.IsChecked == true,
                SessionPath = nextRuntime.SessionPath,
                Recorder = _recorder,
            };
            nextWorker.Start();

            if (requireRenderDocReady)
            {
                bool attached = await nextWorker.WaitRenderDocReady().WaitAsync(TimeSpan.FromSeconds(60));
                if (!attached)
                {
                    throw new IOException("atlantis_runtime started without attaching RenderDoc. Verify RenderDoc's Vulkan implicit layer is installed.");
                }
            }
            if (_shuttingDown || !ReferenceEquals(_worker, origin) || nextRuntime.HasExited ||
                posts.Overflowed || !_viewport.IsStaged(stagedViewport) || !stagedViewport.RuntimeChildIsHosted())
            {
                throw new IOException("The Runtime restart expired before promotion.");
            }

            var priorRuntime = _runtime!;
            var priorWorker = _worker;
            _worker = null;
            CloseSceneViews();
            var retired = _viewport.Promote(stagedViewport);
            WireViewportWindow(stagedViewport);
            _runtime = nextRuntime;
            _renderDocEnabled = nextLaunch.EnableRenderDoc;
            double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            OnSession(_runtime, info, ms, _runtime.SessionPath, nextWorker);
            posts.Publish(nextWorker);
            _renderDocAttached = nextWorker.RenderDocAttached;
            if (savedCamera is not null)
            {
                _camera = savedCamera.Copy();
                _sceneProjection = null;
                _viewportCameraIntent = nextWorker.SetCamera(_camera.Copy(), Stopwatch.GetTimestamp());
            }
            if (reopenPostProcessing) nextWorker.ShowPostProcessing(true);
            // Keep _activeBuildPin alive (same scene build directory) when retiring the previous Runtime.
            _sceneRetirement = RetireScene(priorRuntime, priorWorker, retired, pin: null, staged: false);
            promoted = true;
            _log.Write(string.Format(CultureInfo.InvariantCulture,
                "{0}: promoted Runtime pid {1} (renderPath={2}, diffuseGi={3}, specularGi={4}) in {5:F0} ms",
                logTag, _runtime.Pid, nextLaunch.RenderPath ?? "default", nextLaunch.DiffuseGiMode ?? "legacy",
                nextLaunch.SpecularGiMode ?? "off", ms));
            return true;
        }
        catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException or GameplayException or InvalidOperationException)
        {
            _editLine.Text = failurePrefix + error.Message;
            _log.Write($"{logTag}: restart failed: " + error.Message);
            return false;
        }
        finally
        {
            _stagedRuntime = null;
            _renderDocRestarting = false;
            _renderDocBusy = false;
            if (!promoted && stagedViewport is not null)
            {
                posts?.Retire();
                if (nextRuntime is not null)
                    await RetireScene(nextRuntime, nextWorker, stagedViewport, pin: null, staged: true);
                else
                    _viewport.CancelStage(stagedViewport);
            }
            if (!_shuttingDown) UpdateRenderDocButton();
        }
    }

    private void BeginRenderDocCaptureOnCurrentRuntime(EditorCamera? restoreCamera)
    {
        if (_worker is not { } worker || _shuttingDown || _renderDocBusy || !_renderDocAttached) return;

        string captureDir = RenderDocLocator.DefaultCaptureDirectory(Path.GetTempPath());
        try { System.IO.Directory.CreateDirectory(captureDir); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _editLine.Text = "Could not create RenderDoc capture folder: " + error.Message;
            _log.Write("renderdoc: directory error: " + error.Message);
            return;
        }

        string sceneName = _activeSavedScene?.Name ?? _sceneDisplayName;
        string prefix = RenderDocLocator.BuildCapturePrefix(captureDir, sceneName, DateTimeOffset.Now);
        string title = RenderDocLocator.BuildCaptureTitle(sceneName, _runtime?.Launch.RenderPath ?? _options.RenderPath);

        _renderDocBusy = true;
        UpdateRenderDocButton();
        _editLine.Text = "Capturing RenderDoc frame…";
        _log.Write("renderdoc: capturing frame to prefix " + prefix);

        bool queued = worker.CaptureRenderDoc(prefix, title, withOverlay: false, restoreCamera, (outcome, transportError) =>
        {
            if (_shuttingDown) return;
            _renderDocBusy = false;
            if (!ReferenceEquals(_worker, worker))
            {
                UpdateRenderDocButton();
                return;
            }
            UpdateRenderDocButton();

            if (transportError is not null)
            {
                _editLine.Text = "RenderDoc capture failed: " + transportError;
                _log.Write("renderdoc: transport error: " + transportError);
                return;
            }
            if (outcome is null)
            {
                _editLine.Text = "RenderDoc capture did not complete.";
                return;
            }
            if (!outcome.IsOk || outcome.Report is null)
            {
                RenderDocCaptureError error = outcome.Error ?? RenderDocCaptureError.CaptureFailed;
                string detail = RenderDocLocator.FormatCaptureError(error);
                _editLine.Text = detail;
                _log.Write("renderdoc: refused: " + error + " (" + detail + ")");
                return;
            }

            RenderDocCaptureReport report = outcome.Report;
            if (string.IsNullOrWhiteSpace(report.Path) || !File.Exists(report.Path))
            {
                _editLine.Text = "RenderDoc reported a capture, but the .rdc file was not found on disk.";
                _log.Write("renderdoc: missing capture file: " + report.Path);
                return;
            }

            _lastRenderDocCapturePath = report.Path;
            string fileName = Path.GetFileName(report.Path);
            _log.Write(string.Format(CultureInfo.InvariantCulture,
                "renderdoc: captured frame {0} (gen {1}) -> {2}", report.Frame, report.SceneGeneration, report.Path));

            LaunchRenderDocUi(report.Path, fileName);
        });

        if (!queued)
        {
            _renderDocBusy = false;
            UpdateRenderDocButton();
        }
    }

    private void LaunchRenderDocUi(string capturePath, string fileName)
    {
        RenderDocDiscovery discovery = DiscoverWindowsRenderDoc();
        if (discovery.UiExecutablePath is not string uiPath || !File.Exists(uiPath))
        {
            _editLine.Text = $"RenderDoc capture saved: {capturePath} (qrenderdoc.exe not found)";
            _log.Write("renderdoc: qrenderdoc.exe not found; preserved " + capturePath);
            return;
        }

        try
        {
            ProcessStartInfo start;
            if (uiPath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
                uiPath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            {
                start = new ProcessStartInfo("cmd.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                start.ArgumentList.Add("/c");
                start.ArgumentList.Add(uiPath);
                start.ArgumentList.Add(capturePath);
            }
            else
            {
                start = new ProcessStartInfo(uiPath)
                {
                    UseShellExecute = false,
                };
                start.ArgumentList.Add(capturePath);
            }
            using Process? launched = Process.Start(start);
            if (launched is null)
            {
                _editLine.Text = $"RenderDoc capture saved: {capturePath} (could not start {Path.GetFileName(uiPath)})";
                _log.Write("renderdoc: Process.Start returned null for " + uiPath);
                return;
            }
            _editLine.Text = $"RenderDoc capture saved: {fileName}";
            _log.Write($"renderdoc: launched {uiPath} \"{capturePath}\" (pid {launched.Id})");
        }
        catch (Exception error)
        {
            _editLine.Text = $"RenderDoc capture saved: {capturePath} (failed to open UI: {error.Message})";
            _log.Write("renderdoc: launch failed: " + error.Message);
        }
    }

    internal static RenderDocDiscovery DiscoverWindowsRenderDoc() =>
        RenderDocLocator.Discover(
            Environment.GetEnvironmentVariable,
            File.Exists,
            EnumerateEnabledVulkanImplicitLayers());

    private static IReadOnlyList<string> EnumerateEnabledVulkanImplicitLayers()
    {
        var paths = new List<string>();
        if (!OperatingSystem.IsWindows()) return paths;
        if (RegOpenKeyExW(HkeyLocalMachine, @"SOFTWARE\Khronos\Vulkan\ImplicitLayers", 0, KeyRead, out nint key) != 0)
            return paths;
        try
        {
            char[] nameBuffer = new char[1024];
            for (uint index = 0; ; ++index)
            {
                uint nameLen = (uint)nameBuffer.Length;
                uint dataSize = sizeof(uint);
                int status = RegEnumValueW(key, index, nameBuffer, ref nameLen, nint.Zero,
                    out uint valueType, out uint dwordValue, ref dataSize);
                if (status == ErrorNoMoreItems) break;
                if (status != 0) continue;
                if (valueType == RegDword && dwordValue == 0 && nameLen > 0)
                {
                    paths.Add(new string(nameBuffer, 0, (int)nameLen));
                }
            }
        }
        finally
        {
            _ = RegCloseKey(key);
        }
        return paths;
    }

    private static readonly nint HkeyLocalMachine = unchecked((nint)0x80000002);
    private const uint KeyRead = 0x20019;
    private const uint RegDword = 4;
    private const int ErrorNoMoreItems = 259;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(nint hKey, string subKey, uint options, uint samDesired, out nint phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegEnumValueW(nint hKey, uint dwIndex, [Out] char[] lpValueName, ref uint lpcchValueName,
        nint lpReserved, out uint lpType, out uint lpData, ref uint lpcbData);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(nint hKey);
}
