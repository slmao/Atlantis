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
    private bool _renderDocBusy;
    private bool _renderDocRestarting;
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
        _worker is not null && !_shuttingDown && !_referenceSessionFailed && !PlaytestActive &&
        !_leaveInProgress && !_recoveryDecision && !_renderDocBusy && !_renderDocRestarting &&
        _renderDocConfirmWindow is null && !HasActiveSingleGizmo && _groupGrab is null &&
        _axisScrub is null && _alignmentId is null;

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

    private async Task<bool> RestartRuntimeWithRenderDocAsync(EditorWorker origin, EditorCamera? savedCamera)
    {
        if (_runtime is not { HasExited: false } currentRuntime || !ReferenceEquals(_worker, origin) || _shuttingDown)
            return false;

        _renderDocRestarting = true;
        _renderDocBusy = true;
        UpdateRenderDocButton();
        _editLine.Text = "Restarting Runtime with RenderDoc…";
        _log.Write("renderdoc: restarting Runtime with ENABLE_VULKAN_RENDERDOC_CAPTURE=1");

        long started = Stopwatch.GetTimestamp();
        ViewportWindow? stagedViewport = null;
        RuntimeProcess? nextRuntime = null;
        SceneWorkerPosts? posts = null;
        EditorWorker? nextWorker = null;
        bool promoted = false;

        try
        {
            stagedViewport = _viewport.Stage();
            ulong handle = (ulong)stagedViewport.Handle.ToInt64();
            RuntimeLaunch nextLaunch = currentRuntime.Launch with
            {
                ParentWindow = handle,
                WorkDirectory = RuntimeProcess.NewWorkDirectory(),
                EnableRenderDoc = true,
            };

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            nextRuntime = await Task.Run(() => RuntimeProcess.Start(nextLaunch), timeout.Token);
            _stagedRuntime = nextRuntime;
            SessionInfo info = await Task.Run(() => nextRuntime.WaitForSession(TimeSpan.FromSeconds(120), timeout.Token), timeout.Token);

            if (info.Pid != nextRuntime.Pid || info.Window is not ulong child ||
                !_viewport.IsStaged(stagedViewport) || !stagedViewport.BindOwnedRuntimeChild(child, nextRuntime.Pid))
            {
                throw new IOException("The RenderDoc-enabled Runtime did not bind its viewport cleanly.");
            }

            posts = new SceneWorkerPosts(this);
            nextWorker = new EditorWorker(info, posts.Post, _log)
            {
                MeasureLatency = _measureLatency.IsChecked == true,
                SessionPath = nextRuntime.SessionPath,
                Recorder = _recorder,
            };
            nextWorker.Start();

            bool attached = await nextWorker.WaitRenderDocReady().WaitAsync(TimeSpan.FromSeconds(60));
            if (!attached)
            {
                throw new IOException("atlantis_runtime started without attaching RenderDoc. Verify RenderDoc's Vulkan implicit layer is installed.");
            }
            if (_shuttingDown || !ReferenceEquals(_worker, origin) || nextRuntime.HasExited ||
                posts.Overflowed || !_viewport.IsStaged(stagedViewport) || !stagedViewport.RuntimeChildIsHosted())
            {
                throw new IOException("The RenderDoc Runtime restart expired before promotion.");
            }

            var priorRuntime = _runtime!;
            var priorWorker = _worker;
            _worker = null;
            CloseSceneViews();
            var retired = _viewport.Promote(stagedViewport);
            WireViewportWindow(stagedViewport);
            _runtime = nextRuntime;
            _renderDocEnabled = true;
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
            // Keep _activeBuildPin alive (same scene build directory) when retiring the previous Runtime.
            _sceneRetirement = RetireScene(priorRuntime, priorWorker, retired, pin: null, staged: false);
            promoted = true;
            _log.Write(string.Format(CultureInfo.InvariantCulture,
                "renderdoc: promoted RenderDoc-enabled Runtime pid {0} in {1:F0} ms", _runtime.Pid, ms));
            return true;
        }
        catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException or GameplayException or InvalidOperationException)
        {
            _editLine.Text = "Could not enable RenderDoc: " + error.Message;
            _log.Write("renderdoc: restart failed: " + error.Message);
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
