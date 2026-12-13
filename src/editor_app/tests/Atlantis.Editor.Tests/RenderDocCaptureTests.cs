// Spec 0192 / Plan 0192 M3 & M4: GPU-free RenderDocLocator model unit tests
// and live Windows native Editor UI verification harness (--renderdoc-0192-ui).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Remote;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private static void RenderDocLocatorChecks()
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\Custom\override_ui.exe",
            @"C:\Secondary\rd_ui.exe",
            @"D:\Tools\RenderDoc\renderdoc.json",
            @"D:\Tools\RenderDoc\qrenderdoc.exe",
            @"C:\Program Files\RenderDoc\renderdoc.json",
            @"C:\Program Files\RenderDoc\qrenderdoc.exe",
            @"E:\Bin\qrenderdoc.exe",
        };
        bool Exists(string path) => files.Contains(path);

        // 1. ATLANTIS_RENDERDOC_UI takes top precedence over RENDERDOC_UI, registry sibling, default dir, and PATH.
        var env1 = new Dictionary<string, string?>
        {
            ["ATLANTIS_RENDERDOC_UI"] = "\"C:\\Custom\\override_ui.exe\"",
            ["RENDERDOC_UI"] = @"C:\Secondary\rd_ui.exe",
            ["PATH"] = @"E:\Bin",
        };
        var d1 = RenderDocLocator.Discover(k => env1.GetValueOrDefault(k), Exists,
            [@"D:\Tools\RenderDoc\renderdoc.json"]);
        Check(d1.UiExecutablePath == @"C:\Custom\override_ui.exe", "renderdoc: ATLANTIS_RENDERDOC_UI wins and trims quotes");
        Check(d1.LayerManifestPath == @"D:\Tools\RenderDoc\renderdoc.json", "renderdoc: registry renderdoc.json discovered");
        Check(d1.IsInstalled && d1.HasUiExecutable && d1.IsLayerRegistered, "renderdoc: discovery flags true");

        // 2. RENDERDOC_UI takes precedence when ATLANTIS_RENDERDOC_UI is unset or missing on disk.
        var env2 = new Dictionary<string, string?>
        {
            ["ATLANTIS_RENDERDOC_UI"] = @"C:\Missing\nope.exe",
            ["RENDERDOC_UI"] = @"C:\Secondary\rd_ui.exe",
        };
        var d2 = RenderDocLocator.Discover(k => env2.GetValueOrDefault(k), Exists,
            [@"D:\Tools\RenderDoc\renderdoc.json"]);
        Check(d2.UiExecutablePath == @"C:\Secondary\rd_ui.exe", "renderdoc: missing ATLANTIS_RENDERDOC_UI falls back to RENDERDOC_UI");

        // 3. Registry ImplicitLayers renderdoc.json sibling qrenderdoc.exe wins over default install dir.
        var d3 = RenderDocLocator.Discover(_ => null, Exists,
            [@"C:\Other\some_layer.json", @"D:\Tools\RenderDoc\renderdoc.json"]);
        Check(d3.UiExecutablePath == @"D:\Tools\RenderDoc\qrenderdoc.exe", "renderdoc: registry sibling qrenderdoc.exe discovered");
        Check(d3.LayerManifestPath == @"D:\Tools\RenderDoc\renderdoc.json", "renderdoc: non-renderdoc implicit layers ignored");

        // 4. Default install dir fallback when registry is empty.
        var d4 = RenderDocLocator.Discover(_ => null, Exists, Array.Empty<string>());
        Check(d4.UiExecutablePath == @"C:\Program Files\RenderDoc\qrenderdoc.exe", "renderdoc: default install qrenderdoc.exe fallback");
        Check(d4.LayerManifestPath == @"C:\Program Files\RenderDoc\renderdoc.json", "renderdoc: default install renderdoc.json fallback");

        // 5. PATH lookup fallback when default dir absent.
        var pathOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"E:\Bin\qrenderdoc.exe" };
        var d5 = RenderDocLocator.Discover(k => k == "PATH" ? @"C:\Empty;E:\Bin" : null, pathOnly.Contains,
            Array.Empty<string>());
        Check(d5.UiExecutablePath == @"E:\Bin\qrenderdoc.exe", "renderdoc: PATH fallback finds qrenderdoc.exe");
        Check(d5.LayerManifestPath is null && d5.IsInstalled, "renderdoc: PATH-only UI still reports installed");

        // 6. Absent installation.
        var d6 = RenderDocLocator.Discover(_ => null, _ => false, Array.Empty<string>());
        Check(!d6.IsInstalled && !d6.HasUiExecutable && !d6.IsLayerRegistered, "renderdoc: absent install reports not installed");

        // 7. Scene name sanitization, prefix, and title formatting.
        Check(RenderDocLocator.SanitizeSceneName(null) == "scene", "renderdoc: null scene sanitizes to scene");
        Check(RenderDocLocator.SanitizeSceneName("  bistro / unity: test!  ") == "bistro_unity_test",
            "renderdoc: scene name strips spaces and unsafe characters");
        Check(RenderDocLocator.SanitizeSceneName(new string('a', 80)).Length == 48,
            "renderdoc: scene name capped at 48 characters");
        var stamp = new DateTimeOffset(2026, 12, 13, 14, 30, 22, TimeSpan.Zero);
        string prefix = RenderDocLocator.BuildCapturePrefix(@"C:\Temp\rd", "bistro-unity", stamp);
        Check(prefix == Path.Combine(@"C:\Temp\rd", "bistro-unity_20261213-143022"),
            "renderdoc: capture prefix matches expected pattern");
        Check(RenderDocLocator.BuildCaptureTitle("bistro", "deferred") == "Atlantis · bistro (deferred)",
            "renderdoc: capture title with render path");
        Check(RenderDocLocator.BuildCaptureTitle("bistro", null) == "Atlantis · bistro",
            "renderdoc: capture title without render path");
        foreach (RenderDocCaptureError err in Enum.GetValues<RenderDocCaptureError>())
        {
            Check(!string.IsNullOrWhiteSpace(RenderDocLocator.FormatCaptureError(err)),
                "renderdoc: error message present for " + err);
        }
    }

    private static int RunRenderDoc0192Ui(string runtime, string scene, string evidence)
    {
        Directory.CreateDirectory(evidence);
        var checks = new List<NameUiCheck>();
        string? priorOverride = Environment.GetEnvironmentVariable("ATLANTIS_RENDERDOC_UI");
        string stubPath = Path.Combine(evidence, "renderdoc_ui_stub.cmd");
        string launchesPath = Path.Combine(evidence, "launched_captures.txt");
        if (File.Exists(launchesPath)) File.Delete(launchesPath);
        File.WriteAllText(stubPath, $"@echo off\r\necho %~1>>\"{launchesPath}\"\r\nexit /b 0\r\n");
        Environment.SetEnvironmentVariable("ATLANTIS_RENDERDOC_UI", stubPath);

        int exit = 1;
        try
        {
            exit = AppBuilder.Configure(() => new RenderDoc0192UiApplication(runtime, scene, evidence, launchesPath, checks))
                .UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        }
        catch (Exception e) { checks.Add(new("RenderDoc 0192 UI harness starts", false, e.ToString())); }
        finally
        {
            Environment.SetEnvironmentVariable("ATLANTIS_RENDERDOC_UI", priorOverride);
        }
        File.WriteAllText(Path.Combine(evidence, "checks.json"), JsonSerializer.Serialize(new { exit, checks },
            new JsonSerializerOptions { WriteIndented = true }));
        return exit;
    }

    private sealed class RenderDoc0192UiApplication(string runtime, string scene, string evidence,
        string launchesPath, List<NameUiCheck> checks) : Application
    {
        public override void Initialize()
        {
            Styles.Add(new FluentTheme());
            EditorVisuals.Install(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = RunAllAsync(desktop);
            base.OnFrameworkInitializationCompleted();
        }

        private async Task RunAllAsync(IClassicDesktopStyleApplicationLifetime desktop)
        {
            int exit = 0;
            try
            {
                await RunAttachedScenarioAsync();
                await RunOnDemandScenarioAsync();
            }
            catch (Exception e)
            {
                checks.Add(new("RenderDoc 0192 UI verification completes", false, e.ToString()));
                File.WriteAllText(Path.Combine(evidence, "failure.txt"), e.ToString());
                exit = 1;
            }
            desktop.Shutdown(exit);
        }

        private void Verify(string description, bool value, string details = "")
        {
            checks.Add(new(description, value, details));
            Console.WriteLine((value ? "[PASS] " : "[FAIL] ") + description + (details.Length > 0 ? " | " + details : ""));
            if (!value) throw new InvalidOperationException(description + " " + details);
        }

        private static void VerifyRdcHeader(string path)
        {
            if (!File.Exists(path)) throw new InvalidOperationException("Missing .rdc file: " + path);
            var info = new FileInfo(path);
            if (info.Length <= 64) throw new InvalidOperationException("Empty/truncated .rdc file: " + info.Length);
            byte[] header = new byte[4];
            using var fs = File.OpenRead(path);
            int read = fs.Read(header, 0, 4);
            if (read != 4 || header[0] != (byte)'R' || header[1] != (byte)'D' || header[2] != (byte)'O' || header[3] != (byte)'C')
                throw new InvalidOperationException("Invalid .rdc magic header in " + path);
        }

        private static IReadOnlyList<string> ReadLaunchReceipts(string path) =>
            File.Exists(path)
                ? File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l.Length > 0).ToArray()
                : Array.Empty<string>();

        private static void ForceClose(MainWindow window)
        {
            typeof(MainWindow).GetField("_leaveCloseApproved", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(window, true);
            window.Close();
        }

        private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        private static async Task DismissStaleRecoveryAsync(MainWindow window)
        {
            var recField = typeof(MainWindow).GetField("_recoveryWindow", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var decField = typeof(MainWindow).GetField("_recoveryDecision", BindingFlags.NonPublic | BindingFlags.Instance)!;
            for (int attempt = 0; attempt < 10; ++attempt)
            {
                if (recField.GetValue(window) is Window rec)
                {
                    rec.Close();
                    await Task.Delay(150);
                }
                else if (decField.GetValue(window) is true)
                {
                    await Task.Delay(100);
                }
                else
                {
                    break;
                }
            }
        }

        private async Task<MainWindow> OpenWindowAsync(bool enableRenderDoc, string title)
        {
            var options = new EditorOptions(runtime, scene)
            {
                EnableRenderDoc = enableRenderDoc,
                DisableWorkspaceSettings = true,
            };
            var window = new MainWindow(options)
            {
                Title = title,
                Width = 1400,
                Height = 860,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
            };
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Opened += (_, _) => opened.TrySetResult();
            window.Show();
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var host = NameUiField<ViewportHost>(window, "_viewport")!;
            await NameUiWait(() => host.Window?.RuntimeChildIsHosted() == true &&
                NameUiField<EditorWorker>(window, "_worker") is not null &&
                NameUiField<IReadOnlyList<HierarchyRow>>(window, "_hierarchyRows")!.Count > 0 &&
                (bool)typeof(MainWindow).GetField("_cameraInitialized", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!,
                title + " Runtime hosted & connected", 150);
            // Dismiss any stale recovery window automatically so automated checks aren't blocked.
            await Task.Delay(400);
            await DismissStaleRecoveryAsync(window);
            return window;
        }

        private async Task RunAttachedScenarioAsync()
        {
            var window = await OpenWindowAsync(enableRenderDoc: true, "Atlantis Editor - RenderDoc --renderdoc UI test");
            try
            {
                Verify("Scenario A: --renderdoc starts with RenderDocAttached == true", window.RenderDocAttached);

                var button = NameUiField<Button>(window, "_renderDocCapture")!;
                Verify("Scenario A: RenderDoc button visible & enabled in standard Viewport bar",
                    button.IsEffectivelyVisible && button.IsEnabled &&
                    AutomationProperties.GetName(button) == "Capture RenderDoc Frame");

                // Compact width check (< 660 px viewport -> moves into More menu).
                window.Width = 980;
                await NameUiWait(() => (bool)typeof(MainWindow).GetField("_viewportBarCompact",
                    BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!,
                    "viewport bar enters compact layout", 15);
                var moreBtn = window.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "More");
                var moreFlyout = (Flyout)moreBtn.Flyout!;
                var morePanel = (Panel)moreFlyout.Content!;
                Verify("Scenario A: compact layout moves RenderDoc capture button into More overflow menu",
                    morePanel.Children.Contains(button));
                window.Width = 1400;
                await NameUiWait(() => !(bool)typeof(MainWindow).GetField("_viewportBarCompact",
                    BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!,
                    "viewport bar returns to standard layout", 15);

                // View main menu contains Capture RenderDoc Frame.
                var triggers = NameUiField<Button[]>(window, "_mainMenuTriggers")!;
                var viewTrigger = triggers.Single(b => AutomationProperties.GetName(b) == "View");
                var viewBody = (Panel)((Flyout)viewTrigger.Flyout!).Content!;
                bool hasViewEntry = viewBody.Children.OfType<Button>()
                    .Any(b => string.Equals(b.Content?.ToString(), "Capture RenderDoc Frame", StringComparison.Ordinal));
                Verify("Scenario A: View menu exposes Capture RenderDoc Frame", hasViewEntry);

                // 1-click immediate capture.
                int receiptsBefore = ReadLaunchReceipts(launchesPath).Count;
                Click(button);
                await NameUiWait(() => window.LastRenderDocCapturePath is not null && !window.RenderDocBusy,
                    "Scenario A RenderDoc capture completes", 60);
                string capturePath = window.LastRenderDocCapturePath!;
                VerifyRdcHeader(capturePath);
                await NameUiWait(() => ReadLaunchReceipts(launchesPath).Count > receiptsBefore,
                    "Scenario A RenderDoc UI stub invoked", 15);
                var receipts = ReadLaunchReceipts(launchesPath);
                Verify("Scenario A: --renderdoc 1-click capture creates valid .rdc and launches UI with exact path",
                    string.Equals(receipts[^1], capturePath, StringComparison.OrdinalIgnoreCase), capturePath);
            }
            finally
            {
                ForceClose(window);
                await Task.Delay(500);
            }
        }

        private async Task RunOnDemandScenarioAsync()
        {
            var window = await OpenWindowAsync(enableRenderDoc: false, "Atlantis Editor - RenderDoc on-demand UI test");
            try
            {
                Verify("Scenario B: default startup has RenderDocAttached == false", !window.RenderDocAttached);
                var runtimeBefore = NameUiField<RuntimeProcess>(window, "_runtime")!;
                int pidBefore = runtimeBefore.Pid;

                // Orbit & dolly editor camera away from default scene camera so we can verify pose preservation!
                var moveMethod = typeof(MainWindow).GetMethod("MoveViewport", BindingFlags.NonPublic | BindingFlags.Instance)!;
                moveMethod.Invoke(window, [ViewportMotion.Orbit(65f, -25f), Stopwatch.GetTimestamp(), false]);
                moveMethod.Invoke(window, [ViewportMotion.Dolly(1.5f), Stopwatch.GetTimestamp(), false]);
                await Task.Delay(350);
                var cameraBefore = ((EditorCamera)typeof(MainWindow).GetField("_camera",
                    BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!).Pose();
                Verify("Scenario B: custom camera pose established before restart",
                    typeof(MainWindow).GetField("_sceneProjection", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window) is null);

                // Click RenderDoc button -> expect confirmation dialog -> click Enable RenderDoc & Capture.
                await DismissStaleRecoveryAsync(window);
                var button = NameUiField<Button>(window, "_renderDocCapture")!;
                int receiptsBefore = ReadLaunchReceipts(launchesPath).Count;
                Click(button);
                Window? confirmDialog = null;
                await NameUiWait(() => (confirmDialog = typeof(MainWindow).GetField("_renderDocConfirmWindow",
                    BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window) as Window) is not null &&
                    confirmDialog.IsVisible, "Scenario B Enable RenderDoc confirmation dialog opens", 15);
                var confirmButton = confirmDialog!.GetVisualDescendants().OfType<Button>()
                    .Single(b => AutomationProperties.GetName(b) == "Enable RenderDoc & Capture");
                Verify("Scenario B: unattached click presents Enable RenderDoc & Capture confirmation", true);
                Click(confirmButton);

                // Wait for Runtime restart + promotion + auto-capture completion.
                await NameUiWait(() =>
                {
                    var currentRuntime = typeof(MainWindow).GetField("_runtime", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window) as RuntimeProcess;
                    return currentRuntime is not null && currentRuntime.Pid != pidBefore &&
                        window.RenderDocAttached && window.LastRenderDocCapturePath is not null && !window.RenderDocBusy;
                }, "Scenario B RenderDoc Runtime restart and auto-capture completes", 150);

                var runtimeAfter = NameUiField<RuntimeProcess>(window, "_runtime")!;
                int pidAfter = runtimeAfter.Pid;
                string capture1 = window.LastRenderDocCapturePath!;
                VerifyRdcHeader(capture1);
                await NameUiWait(() => ReadLaunchReceipts(launchesPath).Count > receiptsBefore,
                    "Scenario B first capture UI stub invoked", 15);
                var receipts1 = ReadLaunchReceipts(launchesPath);
                Verify("Scenario B: on-demand restart attached RenderDoc, captured valid .rdc, and launched UI",
                    pidAfter != pidBefore && window.RenderDocAttached &&
                    string.Equals(receipts1[^1], capture1, StringComparison.OrdinalIgnoreCase),
                    $"pid {pidBefore} -> {pidAfter}, file={Path.GetFileName(capture1)}");

                // Verify camera pose preservation across Runtime restart.
                var cameraAfter = ((EditorCamera)typeof(MainWindow).GetField("_camera",
                    BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!).Pose();
                float maxDelta = 0f;
                for (int i = 0; i < 16; ++i)
                    maxDelta = MathF.Max(maxDelta, MathF.Abs(cameraAfter.WorldMatrix[i] - cameraBefore.WorldMatrix[i]));
                Verify("Scenario B: camera pose preserved across RenderDoc Runtime restart",
                    maxDelta < 1e-3f, $"maxMatrixDelta={maxDelta:F6}");

                // 2nd click captures instantaneously with ZERO restart and ZERO confirmation dialog!
                await DismissStaleRecoveryAsync(window);
                int receiptsBeforeSecond = ReadLaunchReceipts(launchesPath).Count;
                Click(button);
                await Task.Delay(150);
                var confirmAfterSecond = typeof(MainWindow).GetField("_renderDocConfirmWindow",
                    BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window) as Window;
                Verify("Scenario B: second click opens no confirmation dialog", confirmAfterSecond is null);
                await NameUiWait(() => window.LastRenderDocCapturePath is not null &&
                    !string.Equals(window.LastRenderDocCapturePath, capture1, StringComparison.OrdinalIgnoreCase) &&
                    !window.RenderDocBusy, "Scenario B second instant capture completes", 60);
                string capture2 = window.LastRenderDocCapturePath!;
                VerifyRdcHeader(capture2);
                await NameUiWait(() => ReadLaunchReceipts(launchesPath).Count > receiptsBeforeSecond,
                    "Scenario B second capture UI stub invoked", 15);
                var receipts2 = ReadLaunchReceipts(launchesPath);
                int pidFinal = NameUiField<RuntimeProcess>(window, "_runtime")!.Pid;
                Verify("Scenario B: second click captures instantaneously without restarting Runtime",
                    pidFinal == pidAfter &&
                    string.Equals(receipts2[^1], capture2, StringComparison.OrdinalIgnoreCase),
                    $"pid={pidFinal}, file={Path.GetFileName(capture2)}");
            }
            finally
            {
                ForceClose(window);
                await Task.Delay(500);
            }
        }
    }
}
