using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Authoring;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Command = Atlantis.Gameplay.Authoring.Command;
using SetProperty = Atlantis.Gameplay.Authoring.SetProperty;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private static void HierarchyWorkflowChecks()
    {
        // --- Spec 0187 R3: HierarchyCommands.DestroySubtrees + single-step Undo/Redo ---
        {
            var h = new HistoryHarness();
            EntityGuid r1 = h.Document.Add(10, null, LocalTransform.Identity);
            EntityGuid c1 = h.Document.Add(11, r1, new LocalTransform(new Vector3(1, 2, 3), Vector3.Zero, Vector3.One));
            EntityGuid keep = h.Document.Add(12, null, LocalTransform.Identity);
            EntityGuid r2 = h.Document.Add(13, null, LocalTransform.Identity, FakeDocument.CameraType);
            EntityGuid c2 = h.Document.Add(14, r2, LocalTransform.Identity, FakeDocument.Light);
            EntityGuid tail = h.Document.Add(15, null, LocalTransform.Identity);
            h.Document.SetCamera(r2);
            h.Tree.Rebuild(h.Document);
            h.Outside(
                new SetNodeName(r1, "Root1"),
                new SetNodeName(c1, "Child1"),
                new SetNodeName(r2, "Root2Cam"),
                new SetNodeName(c2, "Child2Light"));
            h.Commit(new EditPlan("light", new Command[]
            {
                new SetProperty(new SceneAddress(c2, FakeDocument.Light, FakeDocument.Intensity), PropertyValue.FromFloat32(4.25f)),
            }));

            // Refusals: empty, duplicate, missing node.
            Check(HierarchyCommands.DestroySubtrees(h.Document, h.Tree, Array.Empty<EntityGuid>()).Refusal is not null,
                "destroy subtrees: empty selection refused");
            Check(HierarchyCommands.DestroySubtrees(h.Document, h.Tree, new[] { r1, r1 }).Refusal is not null,
                "destroy subtrees: duplicate node refused");
            Check(HierarchyCommands.DestroySubtrees(h.Document, h.Tree, new[] { new EntityGuid(Guid.NewGuid()) }).Refusal is not null,
                "destroy subtrees: missing node refused");

            // Ancestor deduplication (selecting r2 AND c2 plus disjoint r1 -> 4 unique nodes destroyed, camera cleared first).
            EditPlan multi = HierarchyCommands.DestroySubtrees(h.Document, h.Tree, new[] { r2, c2, r1 });
            Check(multi.Refusal is null &&
                  multi.Label == "destroy 4 nodes" &&
                  multi.Commands[0] is SetActiveCamera { Camera: null } &&
                  multi.Commands.OfType<DestroyNode>().Select(c => c.Node).SequenceEqual(new[] { r1, c1, r2, c2 }),
                "destroy subtrees: deduplicates selected descendant, orders deterministically, clears active camera once");

            int submissions = h.Document.Submissions;
            Check(h.Commit(multi) is null && h.Document.Submissions == submissions + 1 &&
                  h.Tree.Order.SequenceEqual(new[] { keep, tail }) &&
                  h.Document.ActiveCamera() is null,
                "destroy subtrees: commits all subtrees in a single transaction");

            // Single Undo restores exact original order, parent links, names, properties, and active camera.
            submissions = h.Document.Submissions;
            Check(h.Step(undo: true) == HistoryResult.Submitted && h.Document.Submissions == submissions + 1 &&
                  h.Tree.Order.SequenceEqual(new[] { r1, c1, keep, r2, c2, tail }) &&
                  h.Tree.ParentOf(c1) == r1 && h.Tree.ParentOf(c2) == r2 &&
                  h.Tree.NameOf(r1) == "Root1" && h.Tree.NameOf(c1) == "Child1" && h.Tree.NameOf(r2) == "Root2Cam" &&
                  h.Document.ActiveCamera() == r2 &&
                  TransformMath.LocalOf(h.Document, c1).Position == new Vector3(1, 2, 3) &&
                  h.Document.GetProperty(new SceneAddress(c2, FakeDocument.Light, FakeDocument.Intensity)) is PropertyValue v &&
                  v.TryGetFloat32(out float intensity) && intensity == 4.25f,
                "destroy subtrees: single Undo restores exact order, hierarchy, properties, names and active camera");

            // Single Redo destroys all 4 nodes again and clears active camera.
            submissions = h.Document.Submissions;
            Check(h.Step(undo: false) == HistoryResult.Submitted && h.Document.Submissions == submissions + 1 &&
                  h.Tree.Order.SequenceEqual(new[] { keep, tail }) &&
                  h.Document.ActiveCamera() is null,
                "destroy subtrees: single Redo destroys all subtrees again in one transaction");

            // Linked Prefab root refusal inside multi-selection (even when nested under a selected non-prefab parent).
            var prefabDoc = new FakeDocument();
            EntityGuid folder = prefabDoc.Add(20, null, LocalTransform.Identity);
            EntityGuid sibling = prefabDoc.Add(22, null, LocalTransform.Identity);
            var prefabTree = new DocumentTree();
            prefabTree.Rebuild(prefabDoc);
            EntityGuid linked = FakeDocument.Guid(21);
            prefabTree.Apply(new NodeCreated(linked, 2) { PrefabOrigin = AssetGuid.Parse("b84cf769-9531-4fc1-b717-d2301320e166") }, prefabDoc);
            prefabTree.Apply(new ParentChanged(linked, folder), prefabDoc);
            EditPlan refusedPrefab = HierarchyCommands.DestroySubtrees(prefabDoc, prefabTree, new[] { sibling, folder });
            Check(refusedPrefab.Refusal == "linked Prefab roots require provenance-aware replay" &&
                  refusedPrefab.Commands.Count == 0 && prefabTree.Contains(linked),
                "destroy subtrees: refuses entire batch when any selected node or descendant is a linked Prefab root");

            // External sibling-order invalidation drops positional delete history while preserving preceding property edits.
            Check(h.History.InvalidatePositional() && h.History.UndoDepth == 1 &&
                  h.History.UndoLabel == "light" && !h.History.CanRedo,
                "destroy subtrees: positional history invalidates cleanly after external sibling reorder");
        }

        // --- Spec 0187 R4: HierarchyRangeSelection ---
        {
            EntityGuid[] rows = Enumerable.Range(0, 70).Select(_ => new EntityGuid(Guid.NewGuid())).ToArray();

            // Downward Shift+Click from anchor rows[2] to rows[5].
            var down = HierarchyRangeSelection.ApplyRange(rows, new[] { rows[2] }, rows[2], rows[5], additive: false);
            Check(down.Outcome == RangeSelectionOutcome.Applied &&
                  down.Nodes.SequenceEqual(rows[2..6]) &&
                  down.Anchor == rows[2] && down.Focus == rows[5],
                "range selection: downward Shift+Click selects contiguous slice and preserves anchor");

            // Subsequent upward Shift+Click from preserved anchor rows[2] to rows[0].
            var up = HierarchyRangeSelection.ApplyRange(rows, down.Nodes, down.Anchor, rows[0], additive: false);
            Check(up.Outcome == RangeSelectionOutcome.Applied &&
                  up.Nodes.SequenceEqual(rows[0..3]) &&
                  up.Anchor == rows[2] && up.Focus == rows[0],
                "range selection: upward Shift+Click contracts/reverses around preserved anchor");

            // Ctrl+Shift+Click unions new slice with existing selection without duplicates.
            var union = HierarchyRangeSelection.ApplyRange(rows, new[] { rows[10], rows[11] }, rows[2], rows[4], additive: true);
            Check(union.Outcome == RangeSelectionOutcome.Applied &&
                  union.Nodes.SequenceEqual(new[] { rows[10], rows[11], rows[2], rows[3], rows[4] }) &&
                  union.Anchor == rows[2] && union.Focus == rows[4],
                "range selection: Ctrl+Shift+Click unions existing selection with range");

            // Missing/filtered-out anchor falls back to first visible selected row.
            EntityGuid[] filtered = new[] { rows[1], rows[3], rows[5], rows[7] };
            var fallback = HierarchyRangeSelection.ApplyRange(filtered, new[] { rows[3] }, rows[2], rows[7], additive: false);
            Check(fallback.Outcome == RangeSelectionOutcome.Applied &&
                  fallback.Nodes.SequenceEqual(new[] { rows[3], rows[5], rows[7] }) &&
                  fallback.Anchor == rows[3] && fallback.Focus == rows[7],
                "range selection: operates strictly over displayed filtered rows and falls back when anchor is hidden");

            // Target not in displayed rows returns NotVisible without mutating selection.
            var hiddenTarget = HierarchyRangeSelection.ApplyRange(filtered, new[] { rows[3] }, rows[3], rows[4], additive: false);
            Check(hiddenTarget.Outcome == RangeSelectionOutcome.NotVisible &&
                  hiddenTarget.Nodes.SequenceEqual(new[] { rows[3] }),
                "range selection: hidden target returns NotVisible");

            // 64-node cap refusal without partial truncation (0..64 is 65 nodes > 64).
            var cap = HierarchyRangeSelection.ApplyRange(rows, new[] { rows[0] }, rows[0], rows[64], additive: false);
            Check(cap.Outcome == RangeSelectionOutcome.LimitReached &&
                  cap.Nodes.SequenceEqual(new[] { rows[0] }) && cap.Anchor == rows[0],
                "range selection: refuses >64 nodes cleanly without partial truncation");

            // Exact 64-node range succeeds (0..63 is 64 nodes).
            var exactCap = HierarchyRangeSelection.ApplyRange(rows, new[] { rows[0] }, rows[0], rows[63], additive: false);
            Check(exactCap.Outcome == RangeSelectionOutcome.Applied && exactCap.Nodes.Count == 64,
                "range selection: exact 64-node range succeeds");

            // Shift+Down / Shift+Up focus stepping and clamping at boundaries.
            var step1 = HierarchyRangeSelection.StepFocus(filtered, new[] { rows[1] }, rows[1], rows[1], delta: +1);
            Check(step1.Outcome == RangeSelectionOutcome.Applied &&
                  step1.Nodes.SequenceEqual(new[] { rows[1], rows[3] }) &&
                  step1.Anchor == rows[1] && step1.Focus == rows[3],
                "range selection: Shift+Down extends selection from anchor to next displayed row");
            var step2 = HierarchyRangeSelection.StepFocus(filtered, step1.Nodes, step1.Anchor, step1.Focus, delta: +1);
            Check(step2.Outcome == RangeSelectionOutcome.Applied &&
                  step2.Nodes.SequenceEqual(new[] { rows[1], rows[3], rows[5] }) &&
                  step2.Anchor == rows[1] && step2.Focus == rows[5],
                "range selection: repeated Shift+Down continues extending from same anchor");
            var stepBack = HierarchyRangeSelection.StepFocus(filtered, step2.Nodes, step2.Anchor, step2.Focus, delta: -1);
            Check(stepBack.Outcome == RangeSelectionOutcome.Applied &&
                  stepBack.Nodes.SequenceEqual(new[] { rows[1], rows[3] }) &&
                  stepBack.Anchor == rows[1] && stepBack.Focus == rows[3],
                "range selection: Shift+Up contracts selection back toward anchor");
            var clampTop = HierarchyRangeSelection.StepFocus(filtered, new[] { rows[1] }, rows[1], rows[1], delta: -1);
            Check(clampTop.Outcome == RangeSelectionOutcome.Unchanged && clampTop.Focus == rows[1],
                "range selection: Shift+Up at top row clamps cleanly");
        }
    }

    private static int RunHierarchyWorkflow0187Ui(string runtime, string scene, string evidence)
    {
        Directory.CreateDirectory(evidence);
        var checks = new List<NameUiCheck>();
        int exit = 1;
        try
        {
            exit = AppBuilder.Configure(() => new HierarchyWorkflow0187Application(runtime, scene, evidence, checks))
                .UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        }
        catch (Exception e) { checks.Add(new("0187 native verification host starts", false, e.ToString())); }
        File.WriteAllText(Path.Combine(evidence, "checks.json"), JsonSerializer.Serialize(new { scene, exit, checks },
            new JsonSerializerOptions { WriteIndented = true }));
        return exit;
    }

    private sealed class HierarchyWorkflow0187Application(string runtime, string scene, string evidence, List<NameUiCheck> checks) : Application
    {
        public override void Initialize()
        {
            Styles.Add(new FluentTheme());
            EditorVisuals.Install(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
            var options = new EditorOptions(runtime, scene)
            {
                WorkspaceSettings = new WorkspaceLayoutStore(evidence),
            };
            var window = new MainWindow(options)
            {
                Title = "Atlantis Editor - 0187 Verification",
                Width = 1400,
                Height = 860,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
            };
            desktop.MainWindow = window;
            window.Opened += async (_, _) =>
            {
                int exit = 0;
                try { await VerifyHierarchyWorkflow0187(window, scene, checks); }
                catch (Exception e)
                {
                    checks.Add(new("0187 verification completes", false, e.ToString()));
                    File.WriteAllText(Path.Combine(evidence, "failure.txt"), e.ToString());
                    exit = 1;
                }
                typeof(MainWindow).GetField("_leaveCloseApproved", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .SetValue(window, true);
                window.Close();
                desktop.Shutdown(exit);
            };
            base.OnFrameworkInitializationCompleted();
        }
    }

    private static async Task VerifyHierarchyWorkflow0187(MainWindow window, string scene, List<NameUiCheck> checks)
    {
        const BindingFlags priv = BindingFlags.Instance | BindingFlags.NonPublic;
        T Field<T>(string name) => (T)typeof(MainWindow).GetField(name, priv)!.GetValue(window)!;
        object? Invoke(string name, params object?[] args) => typeof(MainWindow).GetMethod(name, priv)!.Invoke(window, args);
        void Verify(string description, bool ok, string detail = "")
        {
            checks.Add(new(description, ok, detail));
            Console.WriteLine((ok ? "[PASS] " : "[FAIL] ") + description + (detail.Length > 0 ? " (" + detail + ")" : ""));
            if (!ok) throw new InvalidOperationException(description + " " + detail);
        }

        var host = Field<ViewportHost>("_viewport");
        var selection = Field<Selection>("_selection");
        var entities = Field<ListBox>("_entities");
        await NameUiWait(() => host.Window?.RuntimeChildIsHosted() == true &&
            Field<bool>("_navigationReady") && Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count >= 5,
            "Runtime child hosted and scene hierarchy ready", 150);
        await Task.Delay(350);
        if (Field<Window?>("_recoveryWindow") is { } recoveryDialog)
        {
            recoveryDialog.Close(RecoveryChoice.Later);
            await NameUiWait(() => !Field<bool>("_recoveryDecision"), "SceneRecovery dialog dismissed", 20);
        }

        ListBoxItem RealizeRow(HierarchyRow row)
        {
            entities.ScrollIntoView(row);
            entities.UpdateLayout();
            return (ListBoxItem)entities.ContainerFromItem(row)!;
        }

        void PressHierarchy(Control source, bool right, KeyModifiers mods = KeyModifiers.None, int clickCount = 1)
        {
            var pointer = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
            var props = right
                ? new PointerPointProperties(RawInputModifiers.RightMouseButton, PointerUpdateKind.RightButtonPressed)
                : new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
            var args = new PointerPressedEventArgs(source, pointer, entities, new Point(12, 12), 0, props, mods, clickCount);
            source.RaiseEvent(args);
        }

        var rows = Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows");
        var displayed = Field<HierarchyProjection>("_hierarchyProjection").Rows;
        Verify("scene exposes at least 5 visible Hierarchy rows", displayed.Count >= 5, displayed.Count.ToString());

        // --- R4: Shift+Click, Ctrl+Shift+Click, Shift+Down/Up range selection ---
        var item0 = RealizeRow(displayed[0]);
        var item3 = RealizeRow(displayed[3]);
        PressHierarchy(item0, right: false);
        Verify("R4 Plain click selects row 0 and anchors it",
            selection.Nodes.SequenceEqual(new[] { displayed[0].Node }) &&
            Field<EntityGuid?>("_hierarchyAnchor") == displayed[0].Node);

        PressHierarchy(item3, right: false, mods: KeyModifiers.Shift);
        Verify("R4 Shift+Click selects contiguous rows 0..3 without arming reparent drag",
            selection.Nodes.SequenceEqual(displayed.Take(4).Select(r => r.Node)) &&
            Field<object?>("_hierarchyPress") is null,
            $"count={selection.Nodes.Count}");

        // Shift+Up contracts from row 3 back to row 2 (selection 0..2), Shift+Down expands back to 0..3.
        entities.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Up, KeyModifiers = KeyModifiers.Shift });
        Verify("R4 Shift+Up contracts range to 0..2",
            selection.Nodes.SequenceEqual(displayed.Take(3).Select(r => r.Node)),
            $"count={selection.Nodes.Count}");
        entities.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Down, KeyModifiers = KeyModifiers.Shift });
        Verify("R4 Shift+Down extends range back to 0..3",
            selection.Nodes.SequenceEqual(displayed.Take(4).Select(r => r.Node)),
            $"count={selection.Nodes.Count}");

        // Ctrl+Shift+Click additive union.
        if (displayed.Count >= 6)
        {
            var item5 = RealizeRow(displayed[5]);
            PressHierarchy(item0, right: false);
            PressHierarchy(RealizeRow(displayed[1]), right: false, mods: KeyModifiers.Shift);
            PressHierarchy(RealizeRow(displayed[4]), right: false, mods: KeyModifiers.Control);
            PressHierarchy(item5, right: false, mods: KeyModifiers.Control | KeyModifiers.Shift);
            Verify("R4 Ctrl+Shift+Click unions new range with existing multi-selection",
                selection.Nodes.Contains(displayed[0].Node) &&
                selection.Nodes.Contains(displayed[1].Node) &&
                selection.Nodes.Contains(displayed[4].Node) &&
                selection.Nodes.Contains(displayed[5].Node),
                $"count={selection.Nodes.Count}");
        }

        // On large scene (Bistro), verify 64-node cap refusal cleanly preserves selection.
        if (displayed.Count > 66)
        {
            PressHierarchy(RealizeRow(displayed[0]), right: false);
            var item65 = RealizeRow(displayed[65]);
            PressHierarchy(item65, right: false, mods: KeyModifiers.Shift);
            Verify("R4 Shift+Click exceeding 64 rows refuses cleanly without mutating selection",
                selection.Nodes.SequenceEqual(new[] { displayed[0].Node }) &&
                (Field<TextBlock>("_editLine").Text?.Contains("64", StringComparison.Ordinal) == true),
                $"count={selection.Nodes.Count}, editLine='{Field<TextBlock>("_editLine").Text}'");
        }

        // --- R2: Plain left double-click focuses viewport without arming reparent drag ---
        var renderableRows = displayed.Where(r => r.ComponentKinds.Contains("Renderable", StringComparison.Ordinal)).ToList();
        Verify("scene has at least two visible renderable rows", renderableRows.Count >= 2, renderableRows.Count.ToString());
        var targetItem = RealizeRow(renderableRows[0]);
        long camIntentBefore = Field<long>("_viewportCameraIntent");
        PressHierarchy(targetItem, right: false, mods: KeyModifiers.None, clickCount: 2);
        Verify("R2 Plain left double-click focuses viewport and does not arm reparent drag",
            selection.Nodes.SequenceEqual(new[] { renderableRows[0].Node }) &&
            Field<long>("_viewportCameraIntent") > camIntentBefore &&
            Field<object?>("_hierarchyPress") is null);
        await NameUiWait(() => !Field<bool>("_navigationPending") && Field<bool>("_navigationReady"), "double-click focus settles", 20);

        long camIntentBeforeCtrlDbl = Field<long>("_viewportCameraIntent");
        var secondItem = RealizeRow(renderableRows[1]);
        PressHierarchy(secondItem, right: false, mods: KeyModifiers.Control, clickCount: 2);
        Verify("R2 Ctrl+Double-Click toggles selection and does NOT focus viewport",
            selection.Nodes.Contains(renderableRows[0].Node) &&
            selection.Nodes.Contains(renderableRows[1].Node) &&
            Field<long>("_viewportCameraIntent") == camIntentBeforeCtrlDbl);

        // --- R1: Hierarchy Right-Click Context Menu ---
        // Right-click already-selected row preserves multi-selection and shows plural Duplicate/Delete labels.
        var gizmoMode = Field<ComboBox>("_gizmoMode");
        gizmoMode.SelectedIndex = 2; // Scale
        PressHierarchy(RealizeRow(renderableRows[1]), right: true);
        var rowMenu = Field<MenuFlyout?>("_hierarchyRowMenu");
        Verify("R1 Right-click on already-selected multi-selection preserves selection and opens row menu",
            selection.Nodes.Count == 2 && rowMenu is { IsOpen: true } && Field<bool>("_hierarchyContextMenuOpen"));
        var rowHeaders = rowMenu!.Items.OfType<MenuItem>().Select(i => i.Header?.ToString() ?? "").ToArray();
        Verify("R1 Multi-selection row menu exposes plural Duplicate/Delete and core actions",
            rowHeaders.Contains("Focus selection") &&
            rowHeaders.Contains("Batch Rename…") &&
            rowHeaders.Contains("Duplicate subtrees") &&
            rowHeaders.Contains("Delete subtrees") &&
            rowHeaders.Contains("Hide node") &&
            rowHeaders.Contains("Isolate selection"),
            string.Join(", ", rowHeaders));

        // While context menu is open, global shortcut W is blocked by MenuOpen.
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.W });
        Verify("R1 Open Hierarchy context menu blocks single-key shortcuts (W does not switch gizmo)",
            gizmoMode.SelectedIndex == 2);
        Invoke("CloseHierarchyContextMenu");
        Verify("R1 Closing context menu clears MenuOpen flag", !Field<bool>("_hierarchyContextMenuOpen"));

        // Right-click an unselected row selects that single row first.
        var unselectedRow = displayed.First(r => !selection.Nodes.Contains(r.Node));
        PressHierarchy(RealizeRow(unselectedRow), right: true);
        Verify("R1 Right-click on unselected row replaces selection with that row and opens menu",
            selection.Nodes.SequenceEqual(new[] { unselectedRow.Node }) &&
            Field<MenuFlyout?>("_hierarchyRowMenu")?.IsOpen == true);
        var singleHeaders = Field<MenuFlyout?>("_hierarchyRowMenu")!.Items.OfType<MenuItem>().Select(i => i.Header?.ToString() ?? "").ToArray();
        Verify("R1 Single-selection row menu exposes singular Rename/Duplicate/Delete",
            singleHeaders.Contains("Rename…") && singleHeaders.Contains("Duplicate subtree") && singleHeaders.Contains("Delete subtree"));
        Invoke("CloseHierarchyContextMenu");

        // Right-click empty Hierarchy area opens root creation menu.
        PressHierarchy(entities, right: true);
        var emptyMenu = Field<MenuFlyout?>("_hierarchyEmptyMenu");
        Verify("R1 Right-click on empty Hierarchy opens root creation menu",
            emptyMenu is { IsOpen: true } && Field<bool>("_hierarchyContextMenuOpen") &&
            emptyMenu.Items.OfType<MenuItem>().Any(i => i.Header?.ToString() == "Empty") &&
            emptyMenu.Items.OfType<MenuItem>().Any(i => i.Header?.ToString() == "Cube"));
        Invoke("CloseWorkspaceMenus");
        Verify("R1 CloseWorkspaceMenus dismisses empty Hierarchy menu cleanly",
            !Field<bool>("_hierarchyContextMenuOpen") && emptyMenu?.IsOpen != true);

        // --- R3: Multi-Selection Delete + Single Undo / Redo (writable scene) ---
        if (scene != "bistro")
        {
            // Select two renderables, duplicate them (creating 2 fresh roots selected together), then multi-delete via Delete key and context menu.
            PressHierarchy(RealizeRow(renderableRows[0]), right: false);
            PressHierarchy(RealizeRow(renderableRows[1]), right: false, mods: KeyModifiers.Control);
            await NameUiWait(() => selection.Nodes.Count == 2 && Field<Button>("_duplicate").IsEffectivelyEnabled,
                "two renderables selected and Duplicate subtrees enabled", 20);
            int countBefore = Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count;
            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.D, KeyModifiers = KeyModifiers.Control });
            await NameUiWait(() => Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count == countBefore + 2 &&
                !Field<bool>("_duplicating") && selection.Nodes.Count == 2,
                "Ctrl+D duplicated two subtrees and selected both copies", 20);
            int countAfterDup = Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count;

            var destroyBtn = Field<Button>("_destroy");
            Verify("R3 Destroy button updates to plural and is enabled on multi-selection",
                destroyBtn.IsEffectivelyEnabled && destroyBtn.Content?.ToString() == "Destroy subtrees",
                $"enabled={destroyBtn.IsEffectivelyEnabled}, content='{destroyBtn.Content}'");

            // Delete both copies in ONE transaction via Delete shortcut.
            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Delete });
            await NameUiWait(() => Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count == countBefore,
                "Delete key destroyed both duplicated subtrees in one transaction", 20);
            Verify("R3 Delete key destroyed both selected subtrees",
                Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count == countBefore);

            // Single Ctrl+Z restores both copies together.
            var undoBtn = Field<Button>("_undo");
            var redoBtn = Field<Button>("_redo");
            await NameUiWait(() => undoBtn.IsEffectivelyEnabled, "Undo enabled after multi-delete", 20);
            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Z, KeyModifiers = KeyModifiers.Control });
            await NameUiWait(() => Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count == countAfterDup &&
                redoBtn.IsEffectivelyEnabled, "Single Ctrl+Z restored both deleted subtrees", 20);
            Verify("R3 Single Ctrl+Z restored both deleted subtrees",
                Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count == countAfterDup);

            // Single Ctrl+Y re-deletes both copies together.
            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Y, KeyModifiers = KeyModifiers.Control });
            await NameUiWait(() => Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count == countBefore &&
                undoBtn.IsEffectivelyEnabled, "Single Ctrl+Y re-deleted both subtrees", 20);
            Verify("R3 Single Ctrl+Y re-deleted both subtrees",
                Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count == countBefore);

            // Restore once more and verify Hierarchy context menu Delete subtrees executes the same guarded path.
            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Z, KeyModifiers = KeyModifiers.Control });
            await NameUiWait(() => Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count == countAfterDup,
                "Ctrl+Z restored copies for context-menu delete check", 20);
            var latestRows = Field<HierarchyProjection>("_hierarchyProjection").Rows;
            var copyRowA = latestRows[^2];
            var copyRowB = latestRows[^1];
            PressHierarchy(RealizeRow(copyRowA), right: false);
            PressHierarchy(RealizeRow(copyRowB), right: false, mods: KeyModifiers.Shift);
            Verify("R3/R4 Selected both restored copies via Shift+Click", selection.Nodes.Count == 2);
            PressHierarchy(RealizeRow(copyRowB), right: true);
            var deleteMenuItem = Field<MenuFlyout?>("_hierarchyRowMenu")!.Items.OfType<MenuItem>()
                .Single(i => i.Header?.ToString() == "Delete subtrees");
            Verify("R1/R3 Context menu Delete subtrees item is enabled", deleteMenuItem.IsEnabled);
            deleteMenuItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await NameUiWait(() => Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count == countBefore,
                "Context menu Delete subtrees destroyed both copies", 20);
            Verify("R1/R3 Context menu Delete subtrees destroyed both selected subtrees",
                Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count == countBefore);
        }
    }
}
