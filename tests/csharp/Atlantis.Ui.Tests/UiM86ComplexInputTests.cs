using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;

namespace Atlantis.Ui.Tests;

// Spec 0264 (UI-M8.6): Drag-and-drop safety, business-key multi-select, touch-scroll arbitration, 2D gamepad nav & device switching.
internal static class UiM86ComplexInputTests
{
    public static void Run(string fixturesDir)
    {
        TestDragDropValidSingleDropAndAntiMisdropGuards(fixturesDir);
        TestSingleAndMultiSelectBusinessKeysAcrossThousandFilteredItems(fixturesDir);
        TestTouchScrollVsTapVsDragArbitrationAndMultiTouch(fixturesDir);
        TestGamepadNavigationDeviceSwitchingAndThreeDeviceParity(fixturesDir);
        TestCodecRoundTripAndValidatorLinks(fixturesDir);
        Console.WriteLine("PASS: ui-m86-complex-input");
    }

    private static (UiDocument Doc, UiProjectCatalog Cat, UiDataContext Data) LoadFixture(string fixturesDir, int itemCount = 32)
    {
        string dir = Path.Combine(fixturesDir, "m86_complex_input");
        var (cat, catDiags) = UiProjectCatalog.LoadFromDirectory(dir);
        Assert(cat is not null && !catDiags.Any(static d => d.Severity == UiDiagnosticSeverity.Error), "M8.6 catalog must load cleanly.");
        string json = File.ReadAllText(Path.Combine(dir, "complex_input_m86.ui.json"), Encoding.UTF8);
        var (doc, parseDiags) = UiDocumentCodec.Parse(json);
        Assert(doc is not null && !parseDiags.Any(static d => d.Severity == UiDiagnosticSeverity.Error), "M8.6 document must parse cleanly.");
        var data = new UiDataContext();
        data.SetItems("inventory.items", MakeItems(itemCount));
        return (doc!, cat!, data);
    }

    private static List<UiCollectionItem> MakeItems(int count)
    {
        var items = new List<UiCollectionItem>(count);
        for (int i = 0; i < count; ++i)
            items.Add(new UiCollectionItem($"inv_{i:D4}", i % 5 == 0 ? $"Mythril Blade #{i}" : $"Iron Sword #{i}", Badge: i % 4 == 0 ? "EQ" : null));
        return items;
    }

    private static (float X, float Y) CenterOf(UiRuntimeNode n) =>
        (n.ScreenRect.X + n.ScreenRect.Width * 0.5f, n.ScreenRect.Y + n.ScreenRect.Height * 0.5f);

    private static List<UiActionEvent> DrainActions(UiInstance ui)
    {
        var list = new List<UiActionEvent>();
        while (ui.Actions.TryDequeue(out UiActionEvent ev)) list.Add(ev);
        return list;
    }

    private static void TestDragDropValidSingleDropAndAntiMisdropGuards(string fixturesDir)
    {
        var (doc, cat, data) = LoadFixture(fixturesDir, 24);
        using var ui = new UiInstance(doc, catalog: cat, data: data);
        ui.AttachViewport(1280f, 720f);
        ui.UpdateLayout();

        UiVirtualGrid grid = ui.GetVirtualCollection("bagGrid")!;
        UiRuntimeNode weaponSlot = ui.FindNode("equipWeaponSlot")!;
        UiRuntimeNode potionSlot = ui.FindNode("equipPotionSlot")!;
        UiRuntimeNode disabledSlot = ui.FindNode("disabledSlot")!;
        UiRuntimeNode cell1 = grid.FindVisibleItemByKey("inv_0001")!;
        var (sx, sy) = CenterOf(cell1);
        var (wx, wy) = CenterOf(weaponSlot);
        var (px, py) = CenterOf(potionSlot);
        var (dx, dy) = CenterOf(disabledSlot);

        ulong f = 1;
        // 1. Valid drag -> emits EXACTLY one equipment.equipWeapon drop with business ItemKey.
        ui.ProcessInput(new UiInputSnapshot(sx, sy, LeftDown: true, WindowFocused: true), f++);
        ui.ProcessInput(new UiInputSnapshot(sx + 30f, sy, LeftDown: true, WindowFocused: true), f++);
        Assert(ui.DragState.IsActive && ui.DragState.ItemKey == "inv_0001", "Mouse drag must activate past threshold with business key.");
        ui.ProcessInput(new UiInputSnapshot(wx, wy, LeftDown: true, WindowFocused: true), f++);
        Assert(ui.DragState.HoverDropTargetId == "equipWeaponSlot" && ui.DragState.IsHoverTargetValid && weaponSlot.DropHighlight == UiDropHighlightKind.Valid,
            "Hovering valid slot must mark DropHighlight.Valid.");
        UiBatchFrame dragFrame = ui.BuildBatches();
        Assert(dragFrame.VertexCount > 0, "Active drag ghost frame must render batches.");
        ui.ProcessInput(new UiInputSnapshot(wx, wy, LeftDown: false, WindowFocused: true), f++);
        var evs = DrainActions(ui);
        Assert(!ui.DragState.IsActive && weaponSlot.DropHighlight == UiDropHighlightKind.None, "Drag state & highlight clear on drop.");
        Assert(evs.Count(static e => e.ActionId == "equipment.equipWeapon") == 1 &&
               evs.First(static e => e.ActionId == "equipment.equipWeapon").ItemKey == "inv_0001",
            $"Valid drop must emit exactly 1 equipWeapon request for inv_0001 (got {evs.Count}).");

        // 2. Invalid target (incompatible dropAcceptTypes: potionSlot rejects 'item') -> 0 drops!
        ui.ProcessInput(new UiInputSnapshot(sx, sy, LeftDown: true, WindowFocused: true), f++);
        ui.ProcessInput(new UiInputSnapshot(px, py, LeftDown: true, WindowFocused: true), f++);
        Assert(ui.DragState.IsActive && !ui.DragState.IsHoverTargetValid && potionSlot.DropHighlight == UiDropHighlightKind.Invalid,
            "Incompatible drop target must report Invalid highlight.");
        ui.ProcessInput(new UiInputSnapshot(px, py, LeftDown: false, WindowFocused: true), f++);
        evs = DrainActions(ui);
        Assert(evs.All(static e => !e.ActionId.StartsWith("equipment.", StringComparison.Ordinal)), "Invalid target must emit 0 drops.");

        // 3. Empty background & disabled slot -> 0 drops!
        ui.ProcessInput(new UiInputSnapshot(sx, sy, LeftDown: true, WindowFocused: true), f++);
        ui.ProcessInput(new UiInputSnapshot(1150f, 650f, LeftDown: true, WindowFocused: true), f++);
        ui.ProcessInput(new UiInputSnapshot(1150f, 650f, LeftDown: false, WindowFocused: true), f++);
        Assert(DrainActions(ui).All(static e => !e.ActionId.StartsWith("equipment.", StringComparison.Ordinal)), "Empty space must emit 0 drops.");

        ui.ProcessInput(new UiInputSnapshot(sx, sy, LeftDown: true, WindowFocused: true), f++);
        ui.ProcessInput(new UiInputSnapshot(dx, dy, LeftDown: true, WindowFocused: true), f++);
        ui.ProcessInput(new UiInputSnapshot(dx, dy, LeftDown: false, WindowFocused: true), f++);
        Assert(DrainActions(ui).All(static e => !e.ActionId.StartsWith("equipment.", StringComparison.Ordinal)), "Disabled slot must emit 0 drops.");

        // 4. Cancel via Escape and via right-click -> 0 drops!
        ui.ProcessInput(new UiInputSnapshot(sx, sy, LeftDown: true, WindowFocused: true), f++);
        ui.ProcessInput(new UiInputSnapshot(wx, wy, LeftDown: true, WindowFocused: true), f++);
        ui.ProcessInput(new UiInputSnapshot(wx, wy, LeftDown: true, WindowFocused: true, Nav: new UiNavKeys(CancelPressed: true)), f++);
        Assert(!ui.DragState.IsActive, "Escape must cancel drag immediately.");
        ui.ProcessInput(new UiInputSnapshot(wx, wy, LeftDown: false, WindowFocused: true), f++);
        Assert(DrainActions(ui).All(static e => !e.ActionId.StartsWith("equipment.", StringComparison.Ordinal)), "Cancelled drag must emit 0 drops.");

        ui.ProcessInput(new UiInputSnapshot(sx, sy, LeftDown: true, WindowFocused: true), f++);
        ui.ProcessInput(new UiInputSnapshot(wx, wy, LeftDown: true, WindowFocused: true), f++);
        ui.ProcessInput(new UiInputSnapshot(wx, wy, LeftDown: true, WindowFocused: true, RightDown: true), f++);
        Assert(!ui.DragState.IsActive, "Right-click must cancel drag immediately.");
        ui.ProcessInput(new UiInputSnapshot(wx, wy, LeftDown: false, WindowFocused: true, RightDown: false), f++);
        Assert(DrainActions(ui).All(static e => !e.ActionId.StartsWith("equipment.", StringComparison.Ordinal)), "Right-click cancelled drag must emit 0 drops.");

        // 5. Data replacement mid-drag (item removed or swapped at same index) -> cancels immediately, 0 drops!
        ui.ProcessInput(new UiInputSnapshot(sx, sy, LeftDown: true, WindowFocused: true), f++);
        ui.ProcessInput(new UiInputSnapshot(wx, wy, LeftDown: true, WindowFocused: true), f++);
        Assert(ui.DragState.IsActive && ui.DragState.ItemKey == "inv_0001", "Drag active before data replacement.");
        var replaced = MakeItems(24);
        replaced[1] = new UiCollectionItem("inv_replaced", "Replaced Dagger");
        data.SetItems("inventory.items", replaced);
        ui.SyncBindings();
        Assert(!ui.DragState.IsActive, "Mid-drag data replacement must cancel drag immediately.");
        ui.ProcessInput(new UiInputSnapshot(wx, wy, LeftDown: false, WindowFocused: true), f++);
        Assert(DrainActions(ui).All(static e => !e.ActionId.StartsWith("equipment.", StringComparison.Ordinal)), "Data replacement must emit 0 drops.");

        // Restore items and test window focus loss mid-drag -> 0 drops!
        data.SetItems("inventory.items", MakeItems(24));
        ui.SyncBindings();
        ui.UpdateLayout();
        cell1 = grid.FindVisibleItemByKey("inv_0001")!;
        (sx, sy) = CenterOf(cell1);
        ui.ProcessInput(new UiInputSnapshot(sx, sy, LeftDown: true, WindowFocused: true), f++);
        ui.ProcessInput(new UiInputSnapshot(wx, wy, LeftDown: true, WindowFocused: true), f++);
        Assert(ui.DragState.IsActive, "Drag active before window blur.");
        ui.ProcessInput(new UiInputSnapshot(wx, wy, LeftDown: true, WindowFocused: false), f++);
        Assert(!ui.DragState.IsActive, "Window focus loss must cancel drag immediately.");
        ui.ProcessInput(new UiInputSnapshot(wx, wy, LeftDown: false, WindowFocused: true), f++);
        Assert(DrainActions(ui).All(static e => !e.ActionId.StartsWith("equipment.", StringComparison.Ordinal)), "Window focus loss must emit 0 drops.");

        // 6. Modal overlay opening mid-drag cancels drag & prevents drop behind modal!
        ui.ProcessInput(new UiInputSnapshot(sx, sy, LeftDown: true, WindowFocused: true), f++);
        ui.ProcessInput(new UiInputSnapshot(wx, wy, LeftDown: true, WindowFocused: true), f++);
        ui.OpenOverlay("confirmModal");
        Assert(!ui.DragState.IsActive, "Opening modal mid-drag must cancel active drag.");
        ui.ProcessInput(new UiInputSnapshot(wx, wy, LeftDown: false, WindowFocused: true), f++);
        Assert(DrainActions(ui).All(static e => !e.ActionId.StartsWith("equipment.", StringComparison.Ordinal)), "Modal overlay must prevent behind-modal drops.");
        ui.CloseOverlay("confirmModal");
    }

    private static void TestSingleAndMultiSelectBusinessKeysAcrossThousandFilteredItems(string fixturesDir)
    {
        var (doc, cat, data) = LoadFixture(fixturesDir, 1000);
        using var ui = new UiInstance(doc, catalog: cat, data: data);
        ui.AttachViewport(1280f, 720f);
        ui.UpdateLayout();

        UiVirtualGrid grid = ui.GetVirtualCollection("bagGrid")!;
        Assert(grid.SelectionMode == UiSelectionMode.Multiple && grid.ItemCount == 1000, "bagGrid must bind 1,000 items in multiple selection mode.");

        ulong f = 1;
        void ClickKey(string key, bool ctrl = false, bool shift = false)
        {
            Assert(grid.FocusKey(key), $"FocusKey({key}) must succeed.");
            UiRuntimeNode cell = grid.FindVisibleItemByKey(key)!;
            var (x, y) = CenterOf(cell);
            ui.ProcessInput(new UiInputSnapshot(x, y, LeftDown: true, WindowFocused: true, Nav: new UiNavKeys(ShiftPressed: shift, CtrlPressed: ctrl)), f++);
            ui.ProcessInput(new UiInputSnapshot(x, y, LeftDown: false, WindowFocused: true, Nav: new UiNavKeys(ShiftPressed: shift, CtrlPressed: ctrl)), f++);
        }

        // Plain select inv_0000, Ctrl-toggle inv_0005, Shift-range to inv_0007 -> {inv_0000, inv_0005, inv_0006, inv_0007}.
        ClickKey("inv_0000");
        Assert(grid.SelectedItemKeys.Count == 1 && grid.IsKeySelected("inv_0000"), "Plain click selects single key.");
        ClickKey("inv_0005", ctrl: true);
        Assert(grid.SelectedItemKeys.Count == 2 && grid.IsKeySelected("inv_0000") && grid.IsKeySelected("inv_0005"), "Ctrl+click adds second business key.");
        ClickKey("inv_0007", ctrl: true, shift: true);
        Assert(grid.SelectedItemKeys.Count == 4 && grid.IsKeySelected("inv_0006") && grid.IsKeySelected("inv_0007"), "Ctrl+Shift adds contiguous range.");

        // Multi-select drag transfers all 4 selected business keys in a single drop request!
        DrainActions(ui);
        UiRuntimeNode c5 = grid.FindVisibleItemByKey("inv_0005")!;
        UiRuntimeNode weaponSlot = ui.FindNode("equipWeaponSlot")!;
        var (cx, cy) = CenterOf(c5);
        var (wx, wy) = CenterOf(weaponSlot);
        ui.ProcessInput(new UiInputSnapshot(cx, cy, LeftDown: true, WindowFocused: true), f++);
        ui.ProcessInput(new UiInputSnapshot(wx, wy, LeftDown: true, WindowFocused: true), f++);
        Assert(ui.DragState.IsActive && ui.DragState.DraggedItemCount == 4, "Dragging a selected item carries full multi-select count (4).");
        ui.ProcessInput(new UiInputSnapshot(wx, wy, LeftDown: false, WindowFocused: true), f++);
        var dropEvs = DrainActions(ui).Where(static e => e.ActionId == "equipment.equipWeapon").ToList();
        Assert(dropEvs.Count == 1 && dropEvs[0].Value == "inv_0000,inv_0005,inv_0006,inv_0007",
            $"Multi-select drop must emit 1 action with all 4 keys (got '{dropEvs.FirstOrDefault().Value}').");

        // Filter 1,000 items -> only Mythril Blades (index % 5 == 0): inv_0000 & inv_0005 survive, inv_0006 & inv_0007 pruned cleanly!
        var filtered = MakeItems(1000).Where(static it => it.Label.StartsWith("Mythril", StringComparison.Ordinal)).ToList();
        data.SetItems("inventory.items", filtered);
        ui.SyncBindings();
        ui.UpdateLayout();
        Assert(grid.SelectedItemKeys.Count == 2 && grid.IsKeySelected("inv_0000") && grid.IsKeySelected("inv_0005") && !grid.IsKeySelected("inv_0006"),
            "Filtering 1,000 items preserves surviving business keys and prunes removed keys.");

        // Ctrl-toggle off inv_0000 leaves only inv_0005.
        ClickKey("inv_0000", ctrl: true);
        Assert(grid.SelectedItemKeys.Count == 1 && grid.SelectedItemKey == "inv_0005", "Ctrl+click removes already-selected business key.");
    }

    private static void TestTouchScrollVsTapVsDragArbitrationAndMultiTouch(string fixturesDir)
    {
        var (doc, cat, data) = LoadFixture(fixturesDir, 80);
        using var ui = new UiInstance(doc, catalog: cat, data: data);
        ui.AttachViewport(1280f, 720f);
        ui.UpdateLayout();

        UiVirtualGrid grid = ui.GetVirtualCollection("bagGrid")!;
        UiRuntimeNode weaponSlot = ui.FindNode("equipWeaponSlot")!;
        UiRuntimeNode quickBtn = ui.FindNode("quickItemBtn")!;
        UiRuntimeNode cell0 = grid.FindVisibleItemByKey("inv_0000")!;
        var (c0x, c0y) = CenterOf(cell0);
        var (wx, wy) = CenterOf(weaponSlot);
        var (qx, qy) = CenterOf(quickBtn);

        ulong f = 1;
        // 1. Vertical swipe inside bagGrid -> Scroll wins, press/drag cancelled, 0 taps & 0 drops!
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new UiTouchSample(1, UiTouchPhase.Began, c0x, c0y) }), f++);
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new UiTouchSample(1, UiTouchPhase.Moved, c0x, c0y - 45f) }), f++);
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new UiTouchSample(1, UiTouchPhase.Moved, c0x, c0y - 120f) }), f++);
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new UiTouchSample(1, UiTouchPhase.Ended, c0x, c0y - 120f) }), f++);
        Assert(grid.ScrollOffsetY > 40f && !ui.DragState.IsActive && ui.ActiveInputDevice == UiInputDeviceKind.Touch,
            $"Vertical touch swipe must scroll grid cleanly (scrollY={grid.ScrollOffsetY}).");
        Assert(DrainActions(ui).Count == 0, "Vertical touch scroll must emit 0 clicks and 0 drops.");

        // 2. Short tap within slop (< 8px) -> Tap activates select!
        grid.SetScrollOffset(0f);
        cell0 = grid.FindVisibleItemByKey("inv_0000")!;
        (c0x, c0y) = CenterOf(cell0);
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new UiTouchSample(2, UiTouchPhase.Began, c0x, c0y) }), f++);
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new UiTouchSample(2, UiTouchPhase.Moved, c0x + 3f, c0y - 2f) }), f++);
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new UiTouchSample(2, UiTouchPhase.Ended, c0x + 3f, c0y - 2f) }), f++);
        var tapEvs = DrainActions(ui);
        Assert(tapEvs.Count == 1 && tapEvs[0].ActionId == "inventory.select" && tapEvs[0].ItemKey == "inv_0000", "Touch tap within slop selects inv_0000.");

        // 3. Cross-axis horizontal pull out of vertical grid -> Drag wins, scroll stays 0, valid drop emits 1 equipWeapon!
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new UiTouchSample(3, UiTouchPhase.Began, c0x, c0y) }), f++);
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new UiTouchSample(3, UiTouchPhase.Moved, c0x + 28f, c0y + 2f) }), f++);
        Assert(ui.DragState.IsActive && ui.DragState.InputDevice == UiInputDeviceKind.Touch && grid.ScrollOffsetY == 0f,
            "Cross-axis horizontal pull must lock touch gesture to Dragging without scrolling.");
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new UiTouchSample(3, UiTouchPhase.Moved, wx, wy) }), f++);
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new UiTouchSample(3, UiTouchPhase.Ended, wx, wy) }), f++);
        var touchDropEvs = DrainActions(ui).Where(static e => e.ActionId == "equipment.equipWeapon").ToList();
        Assert(touchDropEvs.Count == 1 && touchDropEvs[0].ItemKey == "inv_0000", "Touch cross-axis drag drop must emit 1 equipWeapon for inv_0000.");

        // 4. Long-press stationary hold (>= 0.30s) -> Drag wins; TouchPhase.Cancelled -> 0 drops!
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new UiTouchSample(4, UiTouchPhase.Began, c0x, c0y) }, DeltaTimeSeconds: 0.016f), f++);
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new UiTouchSample(4, UiTouchPhase.Stationary, c0x, c0y) }, DeltaTimeSeconds: 0.35f), f++);
        Assert(ui.DragState.IsActive && ui.DragState.ItemKey == "inv_0000", "Touch long-press must start drag cleanly.");
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new UiTouchSample(4, UiTouchPhase.Cancelled, wx, wy) }), f++);
        Assert(!ui.DragState.IsActive && DrainActions(ui).All(static e => !e.ActionId.StartsWith("equipment.", StringComparison.Ordinal)),
            "TouchPhase.Cancelled mid-drag must cancel with 0 drops.");

        // 5. 2-finger multi-touch isolation: finger 10 scrolls bagGrid while finger 11 taps quickItemBtn!
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: new[]
        {
            new UiTouchSample(10, UiTouchPhase.Began, c0x, c0y),
            new UiTouchSample(11, UiTouchPhase.Began, qx, qy),
        }), f++);
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: new[]
        {
            new UiTouchSample(10, UiTouchPhase.Moved, c0x, c0y - 90f),
            new UiTouchSample(11, UiTouchPhase.Ended, qx, qy),
        }), f++);
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new UiTouchSample(10, UiTouchPhase.Ended, c0x, c0y - 90f) }), f++);
        var mtEvs = DrainActions(ui);
        Assert(grid.ScrollOffsetY > 40f && mtEvs.Count == 1 && mtEvs[0].ActionId == "quick.use",
            "Multi-touch fingers must stay strictly isolated (scroll + independent button tap).");
    }

    private static void TestGamepadNavigationDeviceSwitchingAndThreeDeviceParity(string fixturesDir)
    {
        var (doc, cat, data) = LoadFixture(fixturesDir, 24);
        using var ui = new UiInstance(doc, catalog: cat, data: data);
        ui.AttachViewport(1280f, 720f);
        ui.UpdateLayout();

        var deviceLog = new List<UiInputDeviceChangedEvent>();
        ui.InputDeviceChanged += ev => deviceLog.Add(ev);

        UiVirtualGrid grid = ui.GetVirtualCollection("bagGrid")!;
        UiRuntimeNode weaponSlot = ui.FindNode("equipWeaponSlot")!;
        var (wx, wy) = CenterOf(weaponSlot);
        ulong f = 1;

        // 1. Complete equipWeapon(inv_0000) via MouseKeyboard.
        UiRuntimeNode c0 = grid.FindVisibleItemByKey("inv_0000")!;
        var (c0x, c0y) = CenterOf(c0);
        ui.ProcessInput(new UiInputSnapshot(c0x, c0y, LeftDown: true, WindowFocused: true), f++);
        ui.ProcessInput(new UiInputSnapshot(wx, wy, LeftDown: true, WindowFocused: true), f++);
        ui.ProcessInput(new UiInputSnapshot(wx, wy, LeftDown: false, WindowFocused: true), f++);
        Assert(ui.ActiveInputDevice == UiInputDeviceKind.MouseKeyboard && ui.LastInputDeviceName == "MouseKeyboard",
            "MouseKeyboard device must be recorded.");
        UiActionEvent mkDrop = DrainActions(ui).Single(static e => e.ActionId == "equipment.equipWeapon");

        // 2. Switch seamlessly to Touch and complete identical equipWeapon(inv_0000).
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new UiTouchSample(20, UiTouchPhase.Began, c0x, c0y) }), f++);
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new UiTouchSample(20, UiTouchPhase.Moved, c0x + 30f, c0y) }), f++);
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new UiTouchSample(20, UiTouchPhase.Moved, wx, wy) }), f++);
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new UiTouchSample(20, UiTouchPhase.Ended, wx, wy) }), f++);
        Assert(ui.ActiveInputDevice == UiInputDeviceKind.Touch && ui.LastInputDeviceName == "Touch", "Touch device switch must be recorded.");
        UiActionEvent touchDrop = DrainActions(ui).Single(static e => e.ActionId == "equipment.equipWeapon");

        // 3. Switch seamlessly to Gamepad ("Xbox-Controller-Sim"): 2D grid nav + explicit navRight + West multi-select + North pick & South drop!
        Assert(grid.FocusKey("inv_0000"), "Focus inv_0000 for gamepad navigation test.");
        // LeftStick right (+X) -> inv_0001; LeftStick down (-Y, matching Atlantis +Y up!) -> inv_0005; DpadLeft -> inv_0004; DpadUp -> inv_0000!
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Gamepad: new UiGamepadState(LeftStickX: 0.9f, DeviceName: "Xbox-Controller-Sim")), f++);
        Assert(ui.ActiveInputDevice == UiInputDeviceKind.Gamepad && ui.LastInputDeviceName == "Xbox-Controller-Sim",
            "Gamepad device name must be recorded cleanly.");
        Assert(grid.FocusedItemKey == "inv_0001", $"LeftStick +X must step right to inv_0001 (got {grid.FocusedItemKey}).");
        // Return stick to neutral then push -Y (Down).
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Gamepad: new UiGamepadState(DeviceName: "Xbox-Controller-Sim")), f++);
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Gamepad: new UiGamepadState(LeftStickY: -0.9f, DeviceName: "Xbox-Controller-Sim")), f++);
        Assert(grid.FocusedItemKey == "inv_0005", $"LeftStick -Y must step down 1 row (+4 cols) to inv_0005 (got {grid.FocusedItemKey}).");
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Gamepad: new UiGamepadState(DpadLeft: true, DeviceName: "Xbox-Controller-Sim")), f++);
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Gamepad: new UiGamepadState(DpadUp: true, DeviceName: "Xbox-Controller-Sim")), f++);
        Assert(grid.FocusedItemKey == "inv_0000", "D-pad Left/Up returns cleanly to inv_0000.");

        // Gamepad pick-up (North) on inv_0000 -> step across grid edge (Right x4 via navRight) to equipWeaponSlot -> drop (South)!
        DrainActions(ui);
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Gamepad: new UiGamepadState(NorthPressed: true, DeviceName: "Xbox-Controller-Sim")), f++);
        Assert(ui.DragState.IsActive && ui.DragState.InputDevice == UiInputDeviceKind.Gamepad && ui.DragState.ItemKey == "inv_0000",
            "Gamepad North must pick up focused draggable item.");
        for (int s = 0; s < 4; ++s)
            ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Gamepad: new UiGamepadState(DpadRight: true, DeviceName: "Xbox-Controller-Sim")), f++);
        Assert(ui.FocusedNodeId == "equipWeaponSlot" && ui.DragState.IsHoverTargetValid,
            $"Crossing Grid right edge via navRight must reach equipWeaponSlot (got {ui.FocusedNodeId}).");
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Gamepad: new UiGamepadState(SouthPressed: true, DeviceName: "Xbox-Controller-Sim")), f++);
        UiActionEvent gpDrop = DrainActions(ui).Single(static e => e.ActionId == "equipment.equipWeapon");

        // All 3 devices produced the EXACT same drop action & business ItemKey!
        Assert(mkDrop.ActionId == touchDrop.ActionId && touchDrop.ActionId == gpDrop.ActionId &&
               mkDrop.ItemKey == "inv_0000" && touchDrop.ItemKey == "inv_0000" && gpDrop.ItemKey == "inv_0000",
            "MouseKeyboard, Touch, and Gamepad must complete the identical equipWeapon(inv_0000) request.");

        // Gamepad East cancels active pick-up cleanly with 0 drops; DpadDown moves to equipPotionSlot, DpadLeft returns to bagGrid!
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Gamepad: new UiGamepadState(DpadDown: true, DeviceName: "Xbox-Controller-Sim")), f++);
        Assert(ui.FocusedNodeId == "equipPotionSlot", "Explicit navDown moves equipWeaponSlot -> equipPotionSlot.");
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Gamepad: new UiGamepadState(DpadLeft: true, DeviceName: "Xbox-Controller-Sim")), f++);
        Assert(ui.FocusedNodeId is not null && ui.FocusedNodeId.StartsWith("bagGrid/", StringComparison.Ordinal),
            $"Explicit navLeft returns focus cleanly into bagGrid (got {ui.FocusedNodeId}).");
        Assert(deviceLog.Count >= 2 && deviceLog.Any(static e => e.ActiveDevice == UiInputDeviceKind.Touch) &&
               deviceLog.Any(static e => e.ActiveDevice == UiInputDeviceKind.Gamepad && e.DeviceName == "Xbox-Controller-Sim"),
            "InputDeviceChanged must record Touch and Gamepad device switches.");
    }

    private static void TestCodecRoundTripAndValidatorLinks(string fixturesDir)
    {
        var (doc, cat, _) = LoadFixture(fixturesDir);
        IReadOnlyList<UiDiagnostic> diags = UiDocumentValidator.Validate(doc, UiWidgetCatalog.Default, cat);
        Assert(!diags.Any(static d => d.Severity == UiDiagnosticSeverity.Error),
            $"M8.6 fixture must validate with 0 errors (got {string.Join("; ", diags.Select(static d => d.Message))}).");

        // T01 canonical lossless serialize -> parse -> serialize round-trip.
        string s1 = UiDocumentCodec.Serialize(doc);
        var (doc2, pDiags) = UiDocumentCodec.Parse(s1);
        Assert(doc2 is not null && pDiags.Count == 0, "M8.6 T01 parse must succeed.");
        string s2 = UiDocumentCodec.Serialize(doc2!);
        Assert(string.Equals(s1, s2, StringComparison.Ordinal), "M8.6 T01 serialize round-trip must be byte-identical.");

        // Missing navRight / dragPreviewNode emits clear warnings without crashing.
        UiDocument bad = doc.DeepClone();
        bad.Root.FindNode("equipWeaponSlot")!.Props["navRight"] = UiPropValue.FromString("missingSlot");
        bad.Root.FindNode("equipWeaponSlot")!.Props["dragPreviewNode"] = UiPropValue.FromString("missingGhost");
        IReadOnlyList<UiDiagnostic> badDiags = UiDocumentValidator.Validate(bad, UiWidgetCatalog.Default, cat);
        Assert(badDiags.Any(static d => d.Code == UiErrorCode.NodeNotFound && d.Property == "navRight") &&
               badDiags.Any(static d => d.Code == UiErrorCode.NodeNotFound && d.Property == "dragPreviewNode"),
            "Missing navRight & dragPreviewNode targets must produce NodeNotFound diagnostics.");
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException("M8.6 assertion failed: " + msg);
    }
}
