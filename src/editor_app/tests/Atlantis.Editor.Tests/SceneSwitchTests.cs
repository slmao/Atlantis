using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Remote;
using Atlantis.Editor.Model;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private static int RunSceneSwitchUi(string runtime, string checkout, string cmake, string evidence)
    {
        Directory.CreateDirectory(evidence);
        var checks = new List<NameUiCheck>();
        int exit = AppBuilder.Configure(() => new SceneSwitchUiApp(runtime, checkout, cmake, evidence, checks))
            .UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        File.WriteAllText(Path.Combine(evidence, "acceptance.json"), JsonSerializer.Serialize(new { exit, checks },
            new JsonSerializerOptions { WriteIndented = true }));
        return exit;
    }

    private sealed class SceneSwitchUiApp(string runtime, string checkout, string cmake, string evidence,
        List<NameUiCheck> checks) : Application
    {
        public override void Initialize()
        {
            Styles.Add(new FluentTheme());
            EditorVisuals.Install(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
            var window = new MainWindow(new EditorOptions(runtime, "integrated_showcase_demo")
            {
                SavedSceneCheckout = SavedSceneWorkspace.CheckoutPath(checkout),
                SavedSceneCMake = SavedSceneWorkspace.CMakePath(cmake),
                SavedSceneAppHost = Path.Combine(AppContext.BaseDirectory, "Atlantis.Editor.exe"),
                WorkspaceSettings = new WorkspaceLayoutStore(evidence),
                RenderPath = Environment.GetEnvironmentVariable("ATLANTIS_0178_DEFERRED_SWITCH") == "1" ? "deferred" : null,
            })
            {
                Width = 1400, Height = 860, WindowStartupLocation = WindowStartupLocation.CenterScreen,
            };
            desktop.MainWindow = window;
            window.Opened += async (_, _) =>
            {
                int exit = 0;
                try { await CheckSceneSwitchUi(window, checkout, evidence, checks); }
                catch (Exception error)
                {
                    File.WriteAllText(Path.Combine(evidence, "failure.txt"), error.ToString());
                    exit = 1;
                }
                typeof(MainWindow).GetField("_leaveCloseApproved",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(window, true);
                window.Close();
                desktop.Shutdown(exit);
            };
            base.OnFrameworkInitializationCompleted();
        }
    }

    private static async Task CheckSceneSwitchUi(MainWindow window, string checkout, string evidence, List<NameUiCheck> checks)
    {
        const string a = "workspace_a_0160", b = "workspace_b_0160";
        var sceneA = AssetGuid.Parse("16000000-1600-4600-8600-160000000001");
        var sceneB = AssetGuid.Parse("16000000-1600-4600-8600-160000000002");
        bool reviewOnly = Environment.GetEnvironmentVariable("ATLANTIS_0160_REVIEW") == "1";
        bool reusePreparedB = Environment.GetEnvironmentVariable("ATLANTIS_0160_REUSE_PREPARED_B") == "1";
        bool saveOnly = Environment.GetEnvironmentVariable("ATLANTIS_0160_SAVE_ONLY") == "1";
        var subject = new EntityGuid(Guid.Parse("05a37f62-c177-43db-a171-5a974592ae42"));
        string sourceA = Path.Combine(checkout, "assets", "scenes", "saved", "save_" + a, "scene.scene.txt");
        T Field<T>(string name) where T : class => NameUiField<T>(window, name)!;
        var workspace = Field<SavedSceneWorkspace>("_savedWorkspace");
        var tabs = Field<TabControl>("_assetTabs");
        var list = Field<ListBox>("_savedList");
        var model = Field<SavedSceneAttempts>("_savedAttempts");
        var build = Field<Button>("_savedBuild");
        var here = Field<Button>("_savedOpenHere");
        var undo = Field<Button>("_undo");
        var status = Field<TextBlock>("_savedOpenResult");
        var viewport = Field<ViewportHost>("_viewport");
        var launchRecords = new List<object>();
        var top = window.TryGetPlatformHandle()!.Handle;
        string shellLog = Path.Combine(Field<RuntimeProcess>("_runtime")?.Launch.WorkDirectory ?? "", "editor.log");

        void Verify(string label, bool condition, string detail = "")
        {
            checks.Add(new(label, condition, detail));
            Console.WriteLine(label + " " + detail);
            if (!condition) throw new InvalidOperationException(label + " " + detail);
        }
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static Button DialogButton(Window dialog, string name) => dialog.GetVisualDescendants().OfType<Button>()
            .Single(button => Equals(button.Content, name));
        static T DialogField<T>(DocumentLeaveWindow dialog, string name) where T : class =>
            (T)typeof(DocumentLeaveWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
        RuntimeProcess Runtime() => Field<RuntimeProcess>("_runtime");
        Task<T> Peer<T>(Func<RemoteSession, T> action)
        {
            var path = Runtime().SessionPath;
            return Task.Run(() =>
            {
                using var client = RemoteSession.Connect(SessionFile.Read(path));
                return action(client);
            });
        }
        Task<Atlantis.Gameplay.Authoring.DocumentState?> ReadState() => Peer(client => client.Authoring.DocumentState().Value);
        Task<string?> ReadName() => Peer(client => client.Authoring.ListNodes().Value?
            .Where(node => node.Node == subject).Select(node => node.Name).SingleOrDefault());

        async Task ShowScene(string name)
        {
            if (tabs.ItemCount < 3) throw new InvalidOperationException("The fixture did not open a trusted Saved Scenes workspace.");
            tabs.SelectedIndex = 2;
            list.SelectedItem = name;
            await NameUiWait(() => RecoveryDecided() &&
                status.Text?.StartsWith("Checking", StringComparison.Ordinal) == false,
                "receipt check for " + name, 240);
        }

        bool RecoveryDecided()
        {
            if (Field<SceneRecoveryWindow>("_recoveryWindow") is { IsVisible: true } recovery)
                Click(DialogButton(recovery, "Decide Later"));
            return Field<SceneRecoveryWindow>("_recoveryWindow") is null;
        }
        async Task Build(string name)
        {
            await ShowScene(name);
            Verify("explicit Build available for " + name, build.IsEnabled, status.Text ?? "");
            Click(build);
            await NameUiWait(() => !model.Busy && status.Text?.StartsWith("Checking", StringComparison.Ordinal) == false,
                "CMake Build and receipt settled for " + name, 1500);
            Verify("complete durable build receipt for " + name, model.Result is { Recorded: true },
                Field<TextBox>("_savedBuildResult").Text ?? "");
        }

        async Task Capture(string key)
        {
            if (Environment.GetEnvironmentVariable("ATLANTIS_0160_CAPTURE") != "1") return;
            if (tabs.SelectedIndex == 2)
            {
                here.BringIntoView();
                await Task.Yield();
            }
            string path = Path.Combine(evidence, key);
            File.WriteAllText(path + ".ready", Environment.ProcessId.ToString());
            await NameUiWait(() => File.Exists(path + ".done"), "native screenshot " + key, 150);
        }

        (int Configure, int Compile) Counts()
        {
            string attempts = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AtlB", "a");
            int configure = 0, compile = 0;
            if (!Directory.Exists(attempts)) return (0, 0);
            foreach (string directory in Directory.EnumerateDirectories(attempts))
            {
                var path = Path.Combine(directory, "build.log");
                if (!File.Exists(path)) continue;
                using var read = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                bool matched = false;
                int current = 0;
                while (read.ReadLine() is { } line)
                {
                    if (line.StartsWith("# [", StringComparison.Ordinal))
                    {
                        var words = JsonSerializer.Deserialize<string[]>(line[2..])!;
                        current = words[1] == "-S" &&
                            StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(words[2]), Path.GetFullPath(checkout)) ? 1 :
                            matched && words[1] == "--build" ? 2 : 0;
                        if (current == 1) matched = true;
                    }
                    else if (line.StartsWith("# exit ", StringComparison.Ordinal))
                    {
                        if (current == 1) ++configure;
                        if (current == 2) ++compile;
                        current = 0;
                    }
                }
            }
            return (configure, compile);
        }

        async Task WaitForScene(AssetGuid expected, TimeSpan started, string label,
            (int Configure, int Compile) before, int previousPid, double promptMilliseconds = 0)
        {
            await NameUiWait(async () => !model.Busy && Runtime().Pid != previousPid &&
                viewport.Window?.RuntimeChildIsHosted() == true && Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count > 0 &&
                (await ReadState())?.Scene == expected, "editable scene " + label, 240);
            var after = Counts();
            double elapsed = Stopwatch.GetElapsedTime(started.Ticks).TotalMilliseconds;
            var receipt = SessionFile.Read(Runtime().SessionPath);
            Verify("same Editor and fresh expected Runtime " + label, window.TryGetPlatformHandle()!.Handle == top &&
                receipt.Scene == expected && receipt.Pid == Runtime().Pid,
                $"{elapsed:F0} ms, pid {receipt.Pid}, CMake +{after.Configure - before.Configure}/+{after.Compile - before.Compile}");
            Verify("Open Here launches no CMake commands " + label, after == before);
            Verify("active scene label follows the verified Runtime " + label,
                Field<TextBlock>("_workspaceSceneLabel").Text == (expected == sceneA ? a : b));
            launchRecords.Add(new { label, milliseconds = elapsed, promptMilliseconds, editor = top.ToInt64(),
                runtime = receipt.Pid, scene = receipt.Scene.ToString(), sessionFile = Runtime().SessionPath,
                configure = after.Configure - before.Configure, build = after.Compile - before.Compile });
            File.WriteAllText(Path.Combine(evidence, "timings.json"), JsonSerializer.Serialize(launchRecords,
                new JsonSerializerOptions { WriteIndented = true }));
            await NameUiWait(() => RecoveryDecided() &&
                Field<TextBlock>("_documentLine").Text?.Contains("matches source", StringComparison.Ordinal) == true,
                "saved document indication");
        }

        async Task OpenClean(string name, AssetGuid scene, string label)
        {
            await ShowScene(name);
            Verify("valid retained build can open " + name, here.IsEnabled, status.Text ?? "");
            var before = Counts();
            int previous = Runtime().Pid;
            long started = Stopwatch.GetTimestamp();
            Click(here);
            await WaitForScene(scene, TimeSpan.FromTicks(started), label, before, previous);
        }

        async Task VerifyDeferredLaunch(string label)
        {
            RuntimeProcess child = Runtime();
            string ReadChildLog()
            {
                using var stream = new FileStream(child.LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
            await NameUiWait(() => ReadChildLog()
                .Contains("requested=deferred effective=deferred reason=admitted", StringComparison.Ordinal),
                "Deferred frame in " + label);
            Verify("Editor child preserves Deferred " + label,
                child.Launch.RenderPath == "deferred" &&
                ReadChildLog().Split('\n', 2)[0].Contains("--render-path deferred", StringComparison.Ordinal),
                "Runtime PID " + child.Pid + ", log " + child.LogPath);
        }

        async Task EditName(string value)
        {
            string? currentName = await ReadName();
            await NameUiWait(() => Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows")
                .Any(row => row.Node == subject && (row.Name ?? "") == (currentName ?? "")), "name snapshot before editing");
            var row = Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Single(item => item.Node == subject);
            tabs.SelectedIndex = 0;
            Field<ListBox>("_entities").SelectedItem = row;
            Field<EditorWorker>("_worker").CommitName(subject, row.Name, value);
            await NameUiWait(async () => undo.IsEnabled && await ReadName() == value, "name edit " + value);
        }

        void Shortcut()
        {
            keybd_event(0x11, 0, 0, 0);
            keybd_event(0x4f, 0, 0, 0);
            keybd_event(0x4f, 0, 2, 0);
            keybd_event(0x11, 0, 2, 0);
        }

        await NameUiWait(() => viewport.Window?.RuntimeChildIsHosted() == true &&
            Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count > 0, "bootstrap document", 120);
        shellLog = Path.Combine(Runtime().Launch.WorkDirectory, "editor.log");
        File.WriteAllText(Path.Combine(evidence, "editor-log-path.txt"), shellLog);
        Verify("native 100% DPI", window.RenderScaling == 1 && GetDpiForWindow(top) == 96);
        if (Environment.GetEnvironmentVariable("ATLANTIS_0178_DEFERRED_SWITCH") == "1")
        {
            await VerifyDeferredLaunch("initial");
            await Build(a);
            await OpenClean(a, sceneA, "Switch to saved A");
            await VerifyDeferredLaunch("replacement");
            return;
        }
        if (Environment.GetEnvironmentVariable("ATLANTIS_0160_BOUNDARIES") == "1")
        {
            await CheckFinalReadAndCancellation();
            return;
        }
        if (Environment.GetEnvironmentVariable("ATLANTIS_0160_SAVE_FAILURES") == "1")
        {
            await CheckGuardedSaveFailures();
            return;
        }
        var baseline = Counts();
        if (!reviewOnly)
        {
            if (reusePreparedB) await OpenClean(b, sceneB, "Seed B from verified default receipt");
            await Build(a);
            if (!reusePreparedB) await Build(b);
            int expectedBuilds = reusePreparedB ? 1 : 2;
            Verify("explicit setup Builds match actual configuration and build calls",
                Counts() == (baseline.Configure + expectedBuilds, baseline.Compile + expectedBuilds), Counts().ToString());
            await OpenClean(a, sceneA, "Open A");
            await Capture("01-open-a");
        }
        var prepared = Counts();
        if (saveOnly)
        {
            await CheckSaveAndReopen(prepared);
            return;
        }
        string? originalName = await ReadName();
        int originalPid = Runtime().Pid;
        await EditName("Workspace A unsaved");

        await ShowScene(b);
        Verify("B is ready before starting a draft on A", here.IsEnabled, status.Text ?? "");
        tabs.SelectedIndex = 0;
        var position = Field<StackPanel>("_inspectorPanel").GetVisualDescendants().OfType<TextBox>().First(box =>
            Avalonia.Automation.AutomationProperties.GetName(box) == "Position, X Y Z");
        window.Activate();
        position.Focus();
        position.Text = "2.75 1 1.3";
        position.CaretIndex = 4;
        await NameUiWait(() => GetForegroundWindow() == top && position.IsFocused, "native Inspector owns keyboard focus");
        var dirty = await ReadState();
        Shortcut();
        await NameUiWait(() => Field<DocumentLeaveWindow>("_leaveDialog")?.IsVisible == true, "switch leave dialog");
        Click(DialogButton(Field<DocumentLeaveWindow>("_leaveDialog"), "Cancel"));
        await NameUiWait(() => !model.Busy && position.IsFocused, "Cancel restores Inspector focus");
        Verify("Cancel preserves A process, dirty content, draft, caret and Undo", Runtime().Pid == originalPid &&
            await ReadState() == dirty && await ReadName() == "Workspace A unsaved" && position.Text == "2.75 1 1.3" &&
            position.CaretIndex == 4 && undo.IsEnabled);
        await Capture("02-cancel-draft");
        keybd_event(0x1b, 0, 0, 0);
        keybd_event(0x1b, 0, 2, 0);

        await ShowScene(b);
        long switchStarted = Stopwatch.GetTimestamp();
        Click(here);
        await NameUiWait(() => Field<DocumentLeaveWindow>("_leaveDialog")?.IsVisible == true, "discard decision");
        double prompt = Stopwatch.GetElapsedTime(switchStarted).TotalMilliseconds;
        Click(DialogButton(Field<DocumentLeaveWindow>("_leaveDialog"), "Switch Without Saving"));
        await WaitForScene(sceneB, TimeSpan.FromTicks(switchStarted), "A to B", prepared, originalPid, prompt);
        await Capture("03-scene-b");
        if (reviewOnly) return;
        await OpenClean(a, sceneA, "B to A");
        Verify("return reads the saved A value after confirmed discard", await ReadName() == originalName);
        await Capture("04-return-a");

        await ShowScene(b);
        var beforeFailure = await ReadState();
        var priorRecent = workspace.ReadRecent();
        int priorPid = Runtime().Pid;
        Click(here);
        await NameUiWait(() => Field<RuntimeProcess>("_stagedRuntime") is not null, "owned B candidate for startup interruption", 240);
        int failurePid = Field<RuntimeProcess>("_stagedRuntime").Pid;
        Verify("failure fixture targets B and preserves A", failurePid != priorPid);
        using (var interrupted = Process.GetProcessById(failurePid)) interrupted.Kill();
        await NameUiWait(() => !model.Busy, "failed candidate cleanup", 180);
        Verify("failed target leaves A and Recent intact", Runtime().Pid == priorPid && await ReadState() == beforeFailure &&
            priorRecent.SequenceEqual(workspace.ReadRecent()) && Counts() == prepared &&
            status.Text?.Contains("Could not open", StringComparison.Ordinal) == true, status.Text ?? "");
        await Capture("05-open-failure");
        await EditName("Workspace A after failed B");
        Click(undo);
        await NameUiWait(async () => await ReadName() == originalName, "Undo still works in A after failed B");
        await CheckSaveAndReopen(prepared);

        async Task CheckSaveAndReopen((int Configure, int Compile) beforeSave)
        {
            const string savedName = "Workspace A saved after switching";
            int sourcePid = Runtime().Pid;
            await EditName(savedName);
            await ShowScene(b);
            long saveStarted = Stopwatch.GetTimestamp();
            Click(here);
            await NameUiWait(() => Field<DocumentLeaveWindow>("_leaveDialog")?.IsVisible == true, "save decision");
            double savePrompt = Stopwatch.GetElapsedTime(saveStarted).TotalMilliseconds;
            Click(DialogButton(Field<DocumentLeaveWindow>("_leaveDialog"), "Save and Switch"));
            await WaitForScene(sceneB, TimeSpan.FromTicks(saveStarted), "Save A and switch to B", beforeSave, sourcePid, savePrompt);
            Verify("A source contains the saved value", File.ReadAllText(sourceA).Contains(savedName, StringComparison.Ordinal));
            await ShowScene(a);
            Verify("changed A needs explicit Build", !here.IsEnabled && build.IsEnabled &&
                status.Text?.Contains("source or catalog fragment changed", StringComparison.Ordinal) == true, status.Text ?? "");
            await Capture("06-build-required");
            var rebuildTimer = Stopwatch.StartNew();
            await Build(a);
            var rebuilt = Counts();
            Verify("explicit A rebuild ran one configure and one build",
                rebuilt == (beforeSave.Configure + 1, beforeSave.Compile + 1), $"{rebuildTimer.Elapsed.TotalSeconds:F2} s; {rebuilt}");
            await OpenClean(a, sceneA, "Reopen saved A");
            Verify("reopened A reads the exact saved value", await ReadName() == savedName && (await ReadState())?.Dirty == false);
            tabs.SelectedIndex = 0;
            Field<ListBox>("_entities").SelectedItem = Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Single(row => row.Node == subject);
            await NameUiWait(() => Field<StackPanel>("_inspectorPanel").GetVisualDescendants().OfType<TextBox>()
                .Any(box => box.Text == savedName), "Inspector shows the saved value");
            await Capture("07-saved-a");
        }

        async Task CheckFinalReadAndCancellation()
        {
            await ShowScene(a);
            Verify("latest Editor can verify the durable A build after restart", here.IsEnabled, status.Text ?? "");
            var counts = Counts();
            int originPid = Runtime().Pid;
            var recent = workspace.ReadRecent();
            Click(here);
            await NameUiWait(() => Field<RuntimeProcess>("_stagedRuntime") is not null, "first owned candidate", 180);
            int displaced = Field<RuntimeProcess>("_stagedRuntime").Pid;
            const string external = "External edit while candidate starts";
            bool written = await Peer(peer =>
            {
                peer.Authoring.Submit(new Atlantis.Gameplay.Authoring.SetNodeName(subject, external));
                return peer.Authoring.DrainFailures().Count == 0;
            });
            await NameUiWait(() => !model.Busy, "external-edit candidate cleanup", 180);
            Verify("external edit during startup refuses handoff and leaves original editable",
                written && Runtime().Pid == originPid && await ReadName() == external &&
                status.Text?.Contains("original document changed during startup", StringComparison.Ordinal) == true &&
                !Running(displaced) && recent.SequenceEqual(workspace.ReadRecent()), status.Text ?? "");

            var pending = await Peer(peer =>
            {
                peer.Control.Pause();
                return peer.Authoring.ApplyTracked().Value;
            }) ?? throw new InvalidOperationException("The fixture could not start its pending Apply.");
            await ShowScene(a);
            Click(here);
            await NameUiWait(() => Field<DocumentLeaveWindow>("_leaveDialog")?.IsVisible == true, "second leave decision");
            Click(DialogButton(Field<DocumentLeaveWindow>("_leaveDialog"), "Switch Without Saving"));
            await NameUiWait(() => Field<RuntimeProcess>("_stagedRuntime") is not null, "second owned candidate", 180);
            int canceled = Field<RuntimeProcess>("_stagedRuntime").Pid;
            window.Close();
            await NameUiWait(() => !model.Busy, "close during startup retires candidate", 180);
            Verify("close during startup cancels and retires only the candidate",
                window.IsVisible && Runtime().Pid == originPid && await ReadName() == external &&
                !Running(canceled) && status.Text?.StartsWith("Switch canceled.", StringComparison.Ordinal) == true &&
                recent.SequenceEqual(workspace.ReadRecent()), status.Text ?? "");
            var unchanged = await Peer(peer => peer.Authoring.ApplyStatus().Value?.Request);
            Verify("aborted switch does not issue or supersede the original pending Apply",
                unchanged?.Receipt == pending && unchanged.State == Atlantis.Gameplay.Authoring.ApplyState.Pending);
            await Peer(peer => { peer.Control.Resume(); return true; });
            await EditName("Local edit after both refused switches");
            Click(undo);
            await NameUiWait(async () => await ReadName() == external, "Undo after two candidate retirements");
            Verify("refused switches launch zero CMake commands", Counts() == counts);

            await ShowScene(a);
            long started = Stopwatch.GetTimestamp();
            Click(here);
            await NameUiWait(() => Field<DocumentLeaveWindow>("_leaveDialog")?.IsVisible == true, "final leave decision");
            Click(DialogButton(Field<DocumentLeaveWindow>("_leaveDialog"), "Switch Without Saving"));
            await WaitForScene(sceneA, TimeSpan.FromTicks(started), "restart and reuse A", counts, originPid);
            int active = Runtime().Pid;
            await ShowScene(b);
            await ShowScene(a);
            Verify("the active saved source is identified without starting another process or Build",
                !here.IsEnabled && status.Text == "This scene is already open here.", status.Text ?? "");
            Click(here);
            Verify("the active saved source is a no-op", !model.Busy && Runtime().Pid == active &&
                Field<RuntimeProcess>("_stagedRuntime") is null && Counts() == counts);
        }

        static bool Running(int pid)
        {
            try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
            catch (ArgumentException) { return false; }
        }

        async Task CheckGuardedSaveFailures()
        {
            var state = await ReadState() ?? throw new InvalidOperationException("No live source for Save tests.");
            string source = Path.Combine(checkout, "assets", "scenes", "integrated_showcase_demo.scene.txt");
            if (Path.GetFileName(checkout) != "a160i" || state.Scene != AssetGuid.Parse("7329bdd1-0a46-4066-8752-a2f2d211a3e9") ||
                !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(state.Source), Path.GetFullPath(source)))
                throw new InvalidOperationException("Guarded Save tests require the disposable checkout and matching bootstrap source.");
            byte[] original = File.ReadAllBytes(source);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(180));
            using var relay = new TcpListener(IPAddress.Loopback, 0);
            relay.Start();
            var originalRuntime = Runtime();
            int originalProcess = originalRuntime.Pid;
            var info = SessionFile.Read(originalRuntime.SessionPath);
            int saves = 0;
            bool loseSave = false;
            _ = RelayConnections();
            try
            {
                typeof(MainWindow).GetMethod("OnSession", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(window, [originalRuntime, info with { Port = (ushort)((IPEndPoint)relay.LocalEndpoint).Port },
                        0d, originalRuntime.SessionPath, null]);
                await NameUiWait(() => Field<Button>("_reopen").IsEnabled &&
                    Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count > 0, "relayed original is editable");
                await EditName("Guarded Save settlement");
                var before = Counts();
                await ShowScene(a);
                using (File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    Click(here);
                    await NameUiWait(() => Field<DocumentLeaveWindow>("_leaveDialog")?.IsVisible == true, "switch Save refusal prompt");
                    var leave = Field<DocumentLeaveWindow>("_leaveDialog");
                    Click(DialogButton(leave, "Save and Switch"));
                    await NameUiWait(() => DialogField<TextBlock>(leave, "_notice").Text?.Contains("WriteFailed",
                        StringComparison.Ordinal) == true, "guarded write refusal");
                    Verify("guarded Save refusal keeps the original dirty without starting A", saves == 1 &&
                        (await ReadState())?.Dirty == true && Runtime().Pid == originalProcess &&
                        Field<RuntimeProcess>("_stagedRuntime") is null && File.ReadAllBytes(source).SequenceEqual(original));
                    Click(DialogButton(leave, "Cancel"));
                    await NameUiWait(() => !model.Busy, "cancel after refused Save");
                }

                await ShowScene(a);
                Volatile.Write(ref loseSave, true);
                Click(here);
                await NameUiWait(() => Field<DocumentLeaveWindow>("_leaveDialog")?.IsVisible == true, "switch unknown Save prompt");
                var unknown = Field<DocumentLeaveWindow>("_leaveDialog");
                Click(DialogButton(unknown, "Save and Switch"));
                await NameUiWait(() => DialogField<TextBlock>(unknown, "_notice").Text?.Contains("outcome unknown",
                    StringComparison.OrdinalIgnoreCase) == true, "unknown guarded Save notice");
                Verify("lost Save receipt keeps the original active with one actual write and no A candidate", saves == 2 &&
                    (await ReadState())?.Dirty == false && Runtime().Pid == originalProcess &&
                    Field<RuntimeProcess>("_stagedRuntime") is null &&
                    File.ReadAllText(source).Contains("Guarded Save settlement", StringComparison.Ordinal));
                Click(DialogField<Button>(unknown, "_check"));
                await NameUiWait(() => DialogField<TextBlock>(unknown, "_notice").Text?.Contains("reviewed content is saved",
                    StringComparison.Ordinal) == true, "readback after unknown Save");
                Verify("checking the Save outcome does not retry Save or switch", saves == 2 &&
                    Field<RuntimeProcess>("_stagedRuntime") is null && Runtime().Pid == originalProcess && Counts() == before);
                Click(DialogButton(unknown, "Cancel"));
                await NameUiWait(() => !model.Busy, "cancel after verified Save outcome");
            }
            finally
            {
                stop.Cancel();
                if (!File.ReadAllBytes(source).SequenceEqual(original)) File.WriteAllBytes(source, original);
            }

            async Task RelayConnections()
            {
                try
                {
                    while (!stop.IsCancellationRequested)
                        _ = Relay(await relay.AcceptTcpClientAsync(stop.Token));
                }
                catch (OperationCanceledException) { }
            }
            async Task Relay(TcpClient front)
            {
                using (front)
                using (var back = new TcpClient())
                {
                    try
                    {
                        await back.ConnectAsync(IPAddress.Loopback, info.Port, stop.Token);
                        using var request = new StreamReader(front.GetStream());
                        using var reply = new StreamReader(back.GetStream());
                        using var toRuntime = new StreamWriter(back.GetStream()) { AutoFlush = true, NewLine = "\n" };
                        using var toEditor = new StreamWriter(front.GetStream()) { AutoFlush = true, NewLine = "\n" };
                        while (await request.ReadLineAsync(stop.Token) is string line)
                        {
                            await toRuntime.WriteLineAsync(line);
                            string result = await reply.ReadLineAsync(stop.Token) ?? throw new EndOfStreamException();
                            if (Json.Parse(line).Find("method")?.AsString == "authoring.saveIfCurrent")
                            {
                                Interlocked.Increment(ref saves);
                                if (Volatile.Read(ref loseSave)) return;
                            }
                            await toEditor.WriteLineAsync(result);
                        }
                    }
                    catch (Exception error) when (error is IOException or SocketException or OperationCanceledException) { }
                }
            }
        }
    }

    private static int CheckSceneSwitchVerifier(string checkout, string cmake, string evidence)
    {
        checkout = SavedSceneWorkspace.CheckoutPath(checkout);
        cmake = SavedSceneWorkspace.CMakePath(cmake);
        Directory.CreateDirectory(evidence);
        var workspace = new SavedSceneWorkspace(checkout, cmake, evidence, retainForWindow: true);
        var a = new SavedSceneInput("workspace_a_0160", null);
        var eligible = workspace.CheckHere(a, CancellationToken.None);
        bool disposable = eligible.Identity?.Scene == Guid.Parse("16000000-1600-4600-8600-160000000001");
        Check(disposable && eligible.Build is not null, "the default fixture receipt is verifiable after restart. " + eligible.Detail);
        if (!disposable || eligible.Build is not { } build) return 1;
        Check(workspace.CheckHere(new("workspace_b_0160", null), CancellationToken.None).Build is null,
            "restart reads only the single durable proof");
        var wrongCheckout = Directory.CreateDirectory(Path.Combine(evidence, "other-checkout")).FullName;
        File.WriteAllText(Path.Combine(wrongCheckout, "CMakeLists.txt"), "# distinct checkout");
        Check(new SavedSceneWorkspace(wrongCheckout, cmake, evidence).CheckHere(a, CancellationToken.None).Build is null,
            "another checkout cannot use the durable proof");
        var managed = Directory.CreateDirectory(Path.Combine(evidence, "different-managed-inputs")).FullName;
        Check(workspace.CheckHere(a with { ManagedRoot = managed }, CancellationToken.None).Detail.Contains(
            "managed input setting changed", StringComparison.Ordinal), "the wrong managed input selection refuses reuse");

        Changed(Path.Combine(checkout, "assets", "scenes", "saved", "save_" + a.Name, "catalog-source.txt"),
            "source or catalog fragment changed");
        string input = Path.Combine(checkout, "assets", "test-0160-" + Guid.NewGuid().ToString("N") + ".txt");
        using (File.Open(input, FileMode.CreateNew)) { }
        try { Refused("Asset inputs changed"); }
        finally { File.Delete(input); }
        Changed(Path.Combine(build.Directory, "CMakeCache.txt"), "Build configuration or tool inputs changed");
        Changed(build.Catalog, "The cooked asset catalog changed");
        Changed(build.CatalogSource, "Cooked catalog outputs changed");
        Check(workspace.CheckHere(a, CancellationToken.None).Build == build, "restoring exact inputs makes the original proof usable");
        return s_failed == 0 ? 0 : 1;

        void Refused(string expected)
        {
            var result = workspace.CheckHere(a, CancellationToken.None);
            Check(result.Build is null && result.Detail.Contains(expected, StringComparison.Ordinal), expected + " — " + result.Detail);
        }

        void Changed(string path, string expected)
        {
            long length = new FileInfo(path).Length;
            try
            {
                File.AppendAllText(path, "\n# 0160 temporary freshness check\n");
                Refused(expected);
            }
            finally
            {
                using var file = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.Read);
                file.SetLength(length);
            }
        }
    }

    private static int CheckSceneSwitchRetention(string root)
    {
        root = Path.GetFullPath(root);
        string checkout = Path.Combine(root, "checkout"), slot = Path.Combine(root, "slot");
        string attempts = Path.Combine(slot, "a");
        Directory.CreateDirectory(checkout);
        File.WriteAllText(Path.Combine(checkout, "CMakeLists.txt"), "# retention fixture");
        var workspace = new SavedSceneWorkspace(checkout, "must-not-run", root, slot, retainForWindow: true);
        var store = new SavedSceneReceiptStore(slot, attempts, checkout);
        var cleanup = new SavedSceneBuildCleanup(checkout, slot, attempts);
        try
        {
            var a = Complete("a");
            workspace.RecordPromoted(a.Identity);
            var b = Complete("b");
            Check(!Listed(a.Receipt.Build.Directory), "building B keeps active A pinned");
            var c = Complete("c");
            Check(!Listed(a.Receipt.Build.Directory) && Listed(b.Receipt.Build.Directory),
                "admitting C releases the oldest inactive proof and retains active A");
            workspace.RecordPromoted(c.Identity);
            Admit("a");
            Check(Listed(a.Receipt.Build.Directory) && !Listed(c.Receipt.Build.Directory),
                "failed A Build admission retires the old A proof and preserves C");

            using (store.Lease()) store.Write(store.ReserveAttempt(), null);
            var unavailable = workspace.CheckHere(new("c", null), CancellationToken.None);
            Check(unavailable.Build is null && Listed(c.Receipt.Build.Directory),
                "a different window's Build invalidates the retained C proof and releases its pin");
        }
        finally { workspace.CloseWindowReuse(); }
        return s_failed == 0 ? 0 : 1;

        (SavedSceneIdentity Identity, SavedSceneBuildReceipt Receipt) Complete(string name)
        {
            var id = new SavedSceneIdentity(name, Guid.NewGuid());
            string unit = Directory.CreateDirectory(Path.Combine(checkout, "assets", "scenes", "saved", "save_" + name)).FullName;
            File.WriteAllText(Path.Combine(unit, "scene.scene.txt"), "test source");
            string catalog = Path.Combine(unit, "catalog-source.txt");
            File.WriteAllText(catalog, $"atlantis_asset_catalog_source_version: 1\nentry_count: 1\nasset: guid={id.Scene:D} type=scene root=assets path=scenes/saved/save_{name}/scene.scene.txt\n");
            string directory = Admit(name);
            string catalogPath = Path.Combine(directory, "asset_catalog.txt");
            string catalogSourcePath = Path.Combine(Directory.CreateDirectory(Path.Combine(directory, "assets")).FullName, "saved-catalog-source.txt");
            File.WriteAllText(catalogPath, $"atlantis_asset_catalog_version: 1\nrecord_count: 1\nrecord: guid={id.Scene:D} asset_id=0123456789abcdef type=scene source=assets:scenes/saved/save_{name}/scene.scene.txt\n");
            File.WriteAllText(catalogSourcePath, "atlantis_asset_catalog_source_version: 1\nentry_count: 0\n");
            var build = new SavedSceneBuild(new(name, null), directory, catalogPath, catalogSourcePath, id.Scene.ToString("D"),
                new("unused", SavedSceneWorkspace.Fingerprint(catalog)), "unused", Recorded: true);
            var receipt = new SavedSceneBuildReceipt(SavedSceneReceiptStore.CatalogVersion, checkout, build,
                new("unused", "unused", "unused"), "fixture configuration", "fixture outputs", CleanupTracked: true);
            using (store.Lease())
            {
                store.Write(directory, receipt);
                Notify("OnWindowBuildRecorded", receipt);
                cleanup.Settle(directory, succeeded: true);
            }
            return (id, receipt);
        }

        string Admit(string name)
        {
            using var lease = store.Lease();
            var before = store.Snapshot();
            var attempt = store.ReserveAttempt();
            store.Write(attempt, null);
            Notify("OnWindowBuildAdmitted", before, name);
            if (!cleanup.Reserve(attempt)) throw new IOException("Could not record fixture attempt ownership.");
            File.WriteAllText(Path.Combine(attempt, "build.log"), "fixture");
            cleanup.Settle(attempt, succeeded: false);
            return attempt;
        }

        void Notify(string method, params object?[] args) =>
            typeof(SavedSceneWorkspace).GetMethod(method, System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!.Invoke(workspace, args);

        bool Listed(string directory) =>
            cleanup.List(store.CurrentAttempt).Candidates.Any(row => row.Path == directory);
    }

    private static int CheckSceneSwitchPin(string root)
    {
        root = Path.GetFullPath(root);
        string checkout = Path.Combine(root, "checkout"), slot = Path.Combine(root, "slot"), attempts = Path.Combine(root, "attempts");
        Directory.CreateDirectory(checkout);
        File.WriteAllText(Path.Combine(checkout, "CMakeLists.txt"), "# pin test checkout");
        var store = new SavedSceneReceiptStore(slot, attempts, checkout);
        var cleanup = new SavedSceneBuildCleanup(checkout, slot, attempts);
        string attempt;
        using (store.Lease())
        {
            attempt = store.ReserveAttempt();
            if (!cleanup.Reserve(attempt)) return 1;
            File.WriteAllText(Path.Combine(attempt, "build.log"), "verified attempt");
            cleanup.Settle(attempt, succeeded: true);
        }
        string confirmation = Path.Combine(root, "confirmation.json");
        var candidate = cleanup.List(store.CurrentAttempt).Candidates.Single(row => row.Path == attempt);
        File.WriteAllText(confirmation, JsonSerializer.Serialize(candidate));
        using (var pin = new SavedSceneCleanupWindows.PinnedDirectories())
        {
            using (store.Lease()) _ = pin.Add(attempt);
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
            foreach (string arg in new[] { "--scene-switch-pin-peer", root, confirmation }) start.ArgumentList.Add(arg);
            using var child = Process.Start(start)!;
            if (!child.WaitForExit(30_000) || child.ExitCode != 0) return 1;
        }
        bool eligible = cleanup.List(store.CurrentAttempt).Candidates.Any(row => row.Path == attempt);
        Console.WriteLine($"A separately launched cleanup client refused the confirmed pinned attempt. Eligible after release: {eligible}.");
        return eligible ? 0 : 1;
    }

    private static int CheckPinnedCleanupPeer(string root, string confirmation)
    {
        string checkout = Path.Combine(root, "checkout"), slot = Path.Combine(root, "slot"), attempts = Path.Combine(root, "attempts");
        var store = new SavedSceneReceiptStore(slot, attempts, checkout);
        var cleanup = new SavedSceneBuildCleanup(checkout, slot, attempts);
        var candidate = JsonSerializer.Deserialize<SavedSceneBuildCleanup.Candidate>(File.ReadAllText(confirmation))!;
        if (cleanup.List(store.CurrentAttempt).Candidates.Any(row => row.Path == candidate.Path)) return 1;
        var removal = cleanup.Remove(candidate, store);
        File.WriteAllText(Path.Combine(root, "peer-result.txt"), removal.Detail);
        return !removal.Removed && File.ReadAllText(Path.Combine(candidate.Path, "build.log")) == "verified attempt" ? 0 : 1;
    }

    private static int RunSceneSwitchStage(string runtimePath, string evidence)
    {
        Directory.CreateDirectory(evidence);
        var checks = new List<NameUiCheck>();
        int exit = AppBuilder.Configure(() => new SceneSwitchStageApp(runtimePath, evidence, checks))
            .UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        File.WriteAllText(Path.Combine(evidence, "stage.json"), JsonSerializer.Serialize(new { exit, checks },
            new JsonSerializerOptions { WriteIndented = true }));
        return exit;
    }

    private sealed class SceneSwitchStageApp(string executable, string evidence, List<NameUiCheck> checks) : Application
    {
        public override void Initialize() => Styles.Add(new FluentTheme());

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
            var viewport = new ViewportHost();
            var shell = new Window
            {
                Title = "Atlantis Editor - Scene switch staging",
                Width = 900, Height = 550, Content = viewport, WindowStartupLocation = WindowStartupLocation.CenterScreen,
            };
            desktop.MainWindow = shell;
            shell.Opened += async (_, _) =>
            {
                int exit = 0;
                try { await CheckStage(shell, viewport, executable, evidence, checks); }
                catch (Exception error)
                {
                    File.WriteAllText(Path.Combine(evidence, "stage-error.txt"), error.ToString());
                    exit = 1;
                }
                shell.Close();
                desktop.Shutdown(exit);
            };
            base.OnFrameworkInitializationCompleted();
        }
    }

    private static async Task CheckStage(Window shell, ViewportHost viewport, string executable, string evidence,
        List<NameUiCheck> checks)
    {
        void Verify(string label, bool condition, string detail = "")
        {
            checks.Add(new(label, condition, detail));
            Console.WriteLine(label + " " + detail);
            if (!condition) throw new InvalidOperationException(label + " " + detail);
        }

        var originalScene = AssetGuid.Parse("7329bdd1-0a46-4066-8752-a2f2d211a3e9");
        var targetScene = AssetGuid.Parse("01310131-0131-4131-8131-013101310131");
        string source = Path.GetFullPath(Environment.GetEnvironmentVariable("ATLANTIS_0160_S2_SOURCE")
            ?? throw new InvalidOperationException("Missing disposable saved source path."));
        string digest = SavedSceneWorkspace.Fingerprint(source);
        shell.Activate();
        var parent = shell.TryGetPlatformHandle()!.Handle;
        await NameUiWait(() => viewport.Window is { Width: > 50, Height: > 50 } &&
            GetForegroundWindow() == parent, "stage test window active");
        Verify("native 100% scaling", shell.RenderScaling == 1 && GetDpiForWindow(parent) == 96);
        var first = viewport.Window!;
        using var log = new EditorLog(Path.Combine(evidence, "editor-stage.log"));
        var children = new List<RuntimeProcess>();
        var workers = new List<EditorWorker>();
        int oldInput = 0, nextInput = 0;
        first.Pointer += e => { if (e.Kind == ViewportPointer.LeftDown) ++oldInput; };
        try
        {
            var (a, ai) = await Launch("integrated_showcase_demo", first, "original");
            Verify("original Runtime identity and nonzero child extent", ai.Scene == originalScene &&
                first.RuntimeChildHasExtent(first.Width, first.Height), $"pid {a.Pid} parent {first.Handle}");
            await Click(first);
            await NameUiWait(() => oldInput == 1, "original forwarded physical click");

            var staged = viewport.Stage();
            staged.Pointer += e => { if (e.Kind == ViewportPointer.LeftDown) ++nextInput; };
            long start = Stopwatch.GetTimestamp();
            var (b, bi) = await Launch("saved_scene", staged, "candidate");
            Verify("staged Runtime owns its distinct HWND and selected scene",
                bi.Scene == targetScene && staged.Handle != first.Handle && !staged.InputEnabled &&
                staged.RuntimeChildHasExtent(staged.Width, staged.Height), $"pid {b.Pid} parent {staged.Handle}");
            var worker = StartWorker(bi);
            var proof = await worker.ReviewStagedScene(targetScene, source, digest).WaitAsync(TimeSpan.FromSeconds(90));
            Verify("staged source and initialized editable model", proof is not null,
                proof is null ? "" : $"{proof.State.Token} {proof.State.SourceFingerprint}");
            Verify("expected parent and process are necessary to bind",
                !staged.BindOwnedRuntimeChild(ai.Window!.Value, a.Pid) &&
                !staged.BindOwnedRuntimeChild(bi.Window!.Value, a.Pid) && staged.RuntimeChildIsHosted());
            Verify("wrong scene, source bytes or document occurrence cannot settle as ready",
                await worker.ReviewStagedScene(originalScene, source, digest) is null &&
                await worker.ReviewStagedScene(targetScene, source, new string('0', 64)) is null &&
                await worker.ReviewStagedScene(targetScene, source, digest,
                    proof!.State.Token with { DocumentRevision = proof.State.Token.DocumentRevision + 1 }) is null);
            var (pickX, pickY, expectedHit, matrices) = await Task.Run(() => FindPick(bi, staged.Width, staged.Height));
            PickResult? picked = null;
            worker.Picked += result => picked = result;
            staged.Pointer += e =>
            {
                if (e.Kind == ViewportPointer.LeftUp)
                    worker.Raycast(CameraConvention.RayThroughNdc(matrices,
                        (float)e.X / staged.Width * 2 - 1, (float)e.Y / staged.Height * 2 - 1), e.ArrivalTicks);
            };
            Verify("original still active while candidate is ready", ReferenceEquals(viewport.Window, first) &&
                !a.HasExited && !b.HasExited && nextInput == 0);
            await Click(first);
            await NameUiWait(() => oldInput == 2 && nextInput == 0, "physical click still reaches original");

            var retired = viewport.Promote(staged);
            Verify("promotion retains the exact candidate parent and child", ReferenceEquals(retired, first) &&
                !first.InputEnabled && staged.InputEnabled && staged.RuntimeChildIsHosted(),
                $"{Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms");
            await Click(staged, pickX, pickY);
            await NameUiWait(() => nextInput == 1 && oldInput == 2, "physical click reaches promoted Runtime only");
            await NameUiWait(() => picked is not null, "promoted viewport pick returned");
            Verify("promoted view picks the expected entity", picked?.Result.Hit?.Entity == expectedHit, expectedHit.ToString());
            var again = await worker.ReviewStagedScene(targetScene, source, digest, proof!.State.Token);
            Verify("staged authoring occurrence survives promotion", again?.State.Token == proof.State.Token);
            await Task.Run(() => a.WaitForExit(TimeSpan.FromSeconds(1)));
            Verify("original process retired", a.HasExited);
            retired.Dispose();

            var canceled = viewport.Stage();
            int canceledInput = 0;
            canceled.Pointer += e => { if (e.Kind == ViewportPointer.LeftDown) ++canceledInput; };
            var (c, ci) = await Launch("integrated_showcase_demo", canceled, "canceled");
            Verify("cancel targets only a live owned candidate", ci.Scene == originalScene && !c.HasExited &&
                !canceled.InputEnabled && ReferenceEquals(viewport.Window, staged));
            await Task.Run(() => c.WaitForExit(TimeSpan.FromSeconds(1)));
            viewport.CancelStage(canceled);
            Verify("canceled Runtime and native parent gone", c.HasExited && canceled.Handle == IntPtr.Zero &&
                ReferenceEquals(viewport.Window, staged) && !b.HasExited, $"pid {c.Pid}");
            picked = null;
            await Click(staged, pickX, pickY);
            await NameUiWait(() => nextInput == 2 && oldInput == 2 && canceledInput == 0,
                "physical click remains usable after cancel");
            Verify("real input forwarded after promotion and cancellation", nextInput == 2 && canceledInput == 0);
            await NameUiWait(() => picked is not null, "viewport pick after cancellation returned");
            Verify("cancellation preserves picking in the active viewport", picked?.Result.Hit?.Entity == expectedHit);
        }
        finally
        {
            foreach (var worker in workers) worker.Stop();
            foreach (var child in children) await Task.Run(child.Dispose);
            foreach (var worker in workers) worker.Dispose();
        }

        async Task<(RuntimeProcess Runtime, SessionInfo Session)> Launch(string scene, ViewportWindow window, string label)
        {
            var runtime = RuntimeProcess.Start(new(executable, scene, (ulong)window.Handle.ToInt64(),
                Path.Combine(evidence, label)));
            children.Add(runtime);
            var info = await Task.Run(() => runtime.WaitForSession(TimeSpan.FromSeconds(120)));
            if (info.Pid != runtime.Pid || info.Window is not ulong hwnd || !window.BindOwnedRuntimeChild(hwnd, runtime.Pid))
                throw new InvalidOperationException("The session file does not identify its owning Runtime child.");
            await NameUiWait(() => window.RuntimeChildHasExtent(window.Width, window.Height), label + " extent");
            return (runtime, info);
        }

        EditorWorker StartWorker(SessionInfo session)
        {
            var worker = new EditorWorker(session, action => Dispatcher.UIThread.Post(action), log);
            workers.Add(worker);
            worker.Start();
            return worker;
        }

        static (int X, int Y, EntityGuid Hit, CameraMatrices Matrices) FindPick(SessionInfo info, int width, int height)
        {
            using var client = RemoteSession.Connect(info);
            var camera = SceneReader.Read(new GameplayWorld(client)).ScenePose;
            if (camera is null || NavigationFraming.Projection(camera, width, height) is not { } matrices)
                throw new InvalidOperationException("No usable camera in the staged view.");
            foreach (int y in new[] { height / 2, height * 2 / 3, height * 3 / 4 })
                foreach (int x in new[] { width / 2, width / 3, width * 2 / 3 })
                {
                    var ray = CameraConvention.RayThroughNdc(matrices, (float)x / width * 2 - 1,
                        (float)y / height * 2 - 1);
                    if (client.Control.Raycast(new(ray.Origin, ray.Direction)).Hit is { } hit)
                        return (x, y, hit.Entity, matrices);
                }
            throw new InvalidOperationException("No pickable geometry at the sampled pixels.");
        }

        async Task Click(ViewportWindow window, int? px = null, int? py = null)
        {
            var (x, y, width, height) = window.ScreenRect();
            SetCursorPos(x + (px ?? width / 2), y + (py ?? height / 2));
            await Task.Delay(120);
            mouse_event(2, 0, 0, 0, 0);
            mouse_event(4, 0, 0, 0, 0);
        }
    }
}
