using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;

namespace Atlantis.Ui.Tests;

// Spec 0255 (UI-M8.1): schemas, validation, 1,000-item filtered Grid/List business keys, form controls, and Chinese IME.
internal static class UiM81WidgetsTests
{
    public static void Run(string fixturesDir)
    {
        TestSchemasValidationAndRoundTrip(fixturesDir);
        TestFilteredThousandItemGridAndListBusinessKeys(fixturesDir);
        TestToggleSliderDropdownControls(fixturesDir);
        TestInputFieldKeyboardReadOnlyAndChineseIme(fixturesDir);
        Console.WriteLine("PASS ui-m81-widgets");
    }

    private static void TestSchemasValidationAndRoundTrip(string fixturesDir)
    {
        // All 13 widgets registered in UiWidgetCatalog.Default.
        foreach (string w in new[] { "Panel", "Stack", "ScrollView", "Text", "Image", "Button", "ProgressBar", "Toggle", "Slider", "Dropdown", "InputField", "List", "Grid" })
            TestAssert.True(UiWidgetCatalog.Default.TryGetWidget(w, out _), $"M8.1 R1: widget '{w}' registered");

        // Sample settings_inventory.ui.json parses, validates cleanly, and round-trips byte-identically (T01).
        string samplePath = Path.Combine(fixturesDir, "settings_inventory.ui.json");
        UiParseResult parsed = UiDocumentCodec.Parse(File.ReadAllText(samplePath, Encoding.UTF8));
        TestAssert.True(parsed.Document is not null && !parsed.HasErrors, "M8.1 R1: settings_inventory.ui.json parses cleanly");
        IReadOnlyList<UiDiagnostic> okDiags = UiDocumentValidator.Validate(parsed.Document!, UiWidgetCatalog.Default);
        TestAssert.True(!okDiags.Any(static d => d.Severity == UiDiagnosticSeverity.Error), "M8.1 R1: settings_inventory.ui.json validates with 0 errors");
        string canon1 = UiDocumentCodec.Serialize(parsed.Document!);
        UiParseResult parsed2 = UiDocumentCodec.Parse(canon1);
        TestAssert.Equal(canon1, UiDocumentCodec.Serialize(parsed2.Document!), "M8.1 T01: settings_inventory.ui.json round-trips byte-identically");

        // Validation diagnostics for invalid Slider min > max, bad itemTemplate, unknown dataSource, and Dropdown out-of-range selectedIndex.
        UiDocument badDoc = UiDocumentCodec.Parse("""
        {
          "schema": "atlantis.ui/1", "id": "bad-m81",
          "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": false },
          "root": {
            "id": "root", "type": "Panel", "props": { "anchor": "stretch" },
            "children": [
              { "id": "badSlider", "type": "Slider", "props": { "min": 100, "max": 10, "value": 50 } },
              { "id": "badDd", "type": "Dropdown", "props": { "options": ["A", "B"], "selectedIndex": 5 } },
              { "id": "badGrid", "type": "Grid", "props": { "columns": 3, "itemTemplate": "MissingSlot@1.0.0", "dataSource": "unknown.items" } }
            ]
          }
        }
        """).Document!;
        var ports = new UiPortCatalog().AddData("inventory.items", UiPropKind.StringList);
        IReadOnlyList<UiDiagnostic> badDiags = UiDocumentValidator.Validate(badDoc, UiWidgetCatalog.Default, ports: ports);
        TestAssert.True(badDiags.Any(d => d.NodeId == "badSlider" && d.Code == UiErrorCode.PropertyOutOfRange), "M8.1 R1: Slider min > max rejected");
        TestAssert.True(badDiags.Any(d => d.NodeId == "badDd" && d.Code == UiErrorCode.PropertyOutOfRange && d.Severity == UiDiagnosticSeverity.Warning), "M8.1 R1: Dropdown out-of-range selectedIndex warns");
        TestAssert.True(badDiags.Any(d => d.NodeId == "badGrid" && d.Code == UiErrorCode.MissingComponent), "M8.1 R1: Grid unknown itemTemplate rejected");
        TestAssert.True(badDiags.Any(d => d.NodeId == "badGrid" && d.Code == UiErrorCode.UnknownPort), "M8.1 R1: Grid unknown dataSource port rejected");
    }

    private static void TestFilteredThousandItemGridAndListBusinessKeys(string fixturesDir)
    {
        UiDocument doc = UiDocumentCodec.Parse(File.ReadAllText(Path.Combine(fixturesDir, "settings_inventory.ui.json"), Encoding.UTF8)).Document!;
        var data = new UiDataContext();
        var allItems = new List<UiCollectionItem>(1000);
        for (int i = 0; i < 1000; ++i)
        {
            string cat = (i % 25 == 0) ? "RareSword" : "Potion";
            allItems.Add(new UiCollectionItem($"inv_{i:D4}", $"{cat} #{i}", Badge: i % 10 == 0 ? "EQ" : null));
        }
        data.SetItems("inventory.items", allItems);
        data.SetItems("inventory.recent", allItems.GetRange(0, 200));

        using var ui = new UiInstance(doc, data: data);
        ui.AttachViewport(1280, 720);
        ui.UpdateLayout();

        UiVirtualGrid? grid = ui.GetVirtualCollection("inventoryGrid");
        UiVirtualGrid? list = ui.GetVirtualCollection("recentList");
        TestAssert.True(grid is not null && list is not null, "M8.1 R2: Grid and List auto-bound to UiVirtualGrid");
        TestAssert.Equal(1000, grid!.ItemCount, "M8.1 R2: Grid bound 1,000 items");
        TestAssert.True(grid.PoolCapacity < 100, $"M8.1 R2: Grid pool stays O(visible) (pool={grid.PoolCapacity})");
        TestAssert.True(list!.PoolCapacity < 40, $"M8.1 R2: List pool stays O(visible) (pool={list.PoolCapacity})");

        // Focus item #500 (inv_0500, a RareSword) in the 1,000-item Grid, click it -> emits inv_0500 and marks selected!
        TestAssert.True(grid.FocusKey("inv_0500"), "M8.1 R2: FocusKey(inv_0500) succeeds in 1,000-item Grid");
        UiRuntimeNode? cell500 = grid.FindVisibleItemByKey("inv_0500");
        TestAssert.True(cell500 is not null, "M8.1 R2: inv_0500 cell visible after FocusKey");
        float cx = cell500!.ScreenRect.X + 20f, cy = cell500.ScreenRect.Y + 20f;
        ui.ProcessInput(new UiInputSnapshot(cx, cy, LeftDown: true, WindowFocused: true), 1);
        ui.ProcessInput(new UiInputSnapshot(cx, cy, LeftDown: false, WindowFocused: true), 2);
        TestAssert.True(ui.Actions.TryDequeue(out UiActionEvent sel1) && sel1.ActionId == "inventory.gridSelect" &&
                        sel1.ItemKey == "inv_0500" && sel1.Value == "inv_0500",
            $"M8.1 R2: clicking inv_0500 emits gridSelect with business key (got {sel1.ItemKey})");
        TestAssert.Equal("inv_0500", grid.SelectedItemKey, "M8.1 R2: Grid SelectedItemKey tracks inv_0500");

        // Filter 1,000 items down to the 40 RareSwords (inv_0500 moves from index 500 -> index 20!)
        var filtered = allItems.Where(static it => it.Label.StartsWith("RareSword", StringComparison.Ordinal)).ToList();
        TestAssert.Equal(40, filtered.Count, "M8.1 R2: 40 filtered RareSword items");
        data.SetItems("inventory.items", filtered);
        ui.SyncBindings();
        ui.UpdateLayout();

        TestAssert.Equal(20, grid.FocusedIndex, "M8.1 R2: FocusedIndex reconciled from 500 -> 20 by stable ItemKey after filtering");
        TestAssert.Equal("inv_0500", grid.FocusedItemKey, "M8.1 R2: FocusedItemKey remains inv_0500 after filtering");
        TestAssert.True(grid.FocusKey("inv_0500"), "M8.1 R2: bring filtered inv_0500 into view");
        ui.ProcessInput(new UiInputSnapshot(0, 0, LeftDown: false, WindowFocused: true, Nav: new UiNavKeys(SubmitPressed: true)), 3);
        TestAssert.True(ui.Actions.TryDequeue(out UiActionEvent sel2) && sel2.ItemKey == "inv_0500" && ui.Actions.Count == 0,
            $"M8.1 R2: submitting after filtering still activates inv_0500 (got {sel2.ItemKey})");

        // Press down on cell 0 (inv_0000), swap dataset so cell 0 becomes inv_0975 -> release emits 0 actions!
        grid.SetScrollOffset(0f);
        UiRuntimeNode cell0 = grid.FindVisibleItem(0)!;
        float c0x = cell0.ScreenRect.X + 15f, c0y = cell0.ScreenRect.Y + 15f;
        ui.ProcessInput(new UiInputSnapshot(c0x, c0y, LeftDown: true, WindowFocused: true), 4);
        var swapped = new List<UiCollectionItem>(filtered);
        swapped[0] = new UiCollectionItem("inv_swap_new", "Swapped Sword");
        data.SetItems("inventory.items", swapped);
        ui.SyncBindings();
        ui.ProcessInput(new UiInputSnapshot(c0x, c0y, LeftDown: false, WindowFocused: true), 5);
        TestAssert.Equal(0, ui.Actions.Count, "M8.1 R2: Grid same-index dataset key swap cancels press capture cleanly");

        // Filter out inv_0500 completely -> focus clears cleanly so Enter never fires removed item!
        var no500 = filtered.Where(static it => it.Key != "inv_0500").ToList();
        grid.FocusKey("inv_0500");
        data.SetItems("inventory.items", no500);
        ui.SyncBindings();
        TestAssert.Equal(-1, grid.FocusedIndex, "M8.1 R2: filtering out focused item clears FocusedIndex");
        ui.BuildBatches();
        TestAssert.True(ui.BatchRebuildCount > 0, "M8.1 R2: virtual Grid renders batches cleanly");
    }

    private static void TestToggleSliderDropdownControls(string fixturesDir)
    {
        UiDocument doc = UiDocumentCodec.Parse(File.ReadAllText(Path.Combine(fixturesDir, "settings_inventory.ui.json"), Encoding.UTF8)).Document!;
        using var ui = new UiInstance(doc);
        ui.AttachViewport(1280, 720);
        ui.UpdateLayout();

        // 1. Toggle: mouse click flips false -> true, keyboard Submit flips true -> false!
        UiRuntimeNode toggle = ui.FindNode("muteToggle")!;
        TestAssert.True(!toggle.GetEffectiveChecked(), "M8.1 R3: Toggle starts unchecked");
        float tx = toggle.ScreenRect.X + 20f, ty = toggle.ScreenRect.Y + 16f;
        ui.ProcessInput(new UiInputSnapshot(tx, ty, LeftDown: true, WindowFocused: true), 1);
        ui.ProcessInput(new UiInputSnapshot(tx, ty, LeftDown: false, WindowFocused: true), 2);
        TestAssert.True(toggle.GetEffectiveChecked(), "M8.1 R3: Toggle click sets checked=true");
        TestAssert.True(ui.Actions.TryDequeue(out UiActionEvent tEv1) && tEv1.ActionId == "settings.muteChanged" && tEv1.Value == "true",
            $"M8.1 R3: Toggle emits change=true (got {tEv1.ActionId}={tEv1.Value})");

        ui.ProcessInput(new UiInputSnapshot(0, 0, LeftDown: false, WindowFocused: true, Nav: new UiNavKeys(SubmitPressed: true)), 3);
        TestAssert.True(!toggle.GetEffectiveChecked() && ui.Actions.TryDequeue(out UiActionEvent tEv2) && tEv2.Value == "false",
            "M8.1 R3: Toggle Submit flips back to false");

        // 2. Slider: click at 50% snaps to 50 (step=5), keyboard Right steps to 55!
        UiRuntimeNode slider = ui.FindNode("volumeSlider")!;
        float sMidX = slider.ScreenRect.X + slider.ScreenRect.Width * 0.5f;
        float sMidY = slider.ScreenRect.Y + slider.ScreenRect.Height * 0.5f;
        ui.ProcessInput(new UiInputSnapshot(sMidX, sMidY, LeftDown: true, WindowFocused: true), 4);
        ui.ProcessInput(new UiInputSnapshot(sMidX, sMidY, LeftDown: false, WindowFocused: true), 5);
        TestAssert.Equal(50.0, slider.GetEffectiveSliderValue(), "M8.1 R3: Slider click sets value=50");
        TestAssert.True(ui.Actions.TryDequeue(out UiActionEvent sEv1) && sEv1.ActionId == "settings.volumeChanged" && sEv1.Value == "50",
            $"M8.1 R3: Slider emits change=50 (got {sEv1.Value})");

        ui.ProcessInput(new UiInputSnapshot(0, 0, LeftDown: false, WindowFocused: true, Nav: new UiNavKeys(RightPressed: true)), 6);
        TestAssert.Equal(55.0, slider.GetEffectiveSliderValue(), "M8.1 R3: Slider Right key steps by 5 -> 55");
        TestAssert.True(ui.Actions.TryDequeue(out UiActionEvent sEv2) && sEv2.Value == "55", "M8.1 R3: Slider Right key emits change=55");

        // 3. Dropdown: click opens overlay popup -> BuildBatches renders extra overlay quads -> clicking option 3 ("Ultra") commits & closes!
        UiRuntimeNode dd = ui.FindNode("qualityDropdown")!;
        int closedVerts = ui.BuildBatches().VertexCount;
        float ddx = dd.ScreenRect.X + 40f, ddy = dd.ScreenRect.Y + 18f;
        ui.ProcessInput(new UiInputSnapshot(ddx, ddy, LeftDown: true, WindowFocused: true), 7);
        ui.ProcessInput(new UiInputSnapshot(ddx, ddy, LeftDown: false, WindowFocused: true), 8);
        TestAssert.True(dd.IsDropdownOpen, "M8.1 R3: Dropdown opens on click");
        int openVerts = ui.BuildBatches().VertexCount;
        TestAssert.True(openVerts > closedVerts, "M8.1 R4: open Dropdown renders late-overlay popup quads");

        // Click option 3 ("Ultra") in popup below header (itemH == dd.ScreenRect.Height).
        float opt3Y = dd.ScreenRect.Bottom + dd.ScreenRect.Height * 3.5f;
        ui.ProcessInput(new UiInputSnapshot(ddx, opt3Y, LeftDown: true, WindowFocused: true), 9);
        ui.ProcessInput(new UiInputSnapshot(ddx, opt3Y, LeftDown: false, WindowFocused: true), 10);
        TestAssert.True(!dd.IsDropdownOpen && dd.GetEffectiveSelectedIndex() == 3 && dd.GetEffectiveDisplayText() == "Ultra",
            "M8.1 R3: clicking popup option 3 selects Ultra and closes popup");
        TestAssert.True(ui.Actions.TryDequeue(out UiActionEvent dEv1) && dEv1.ActionId == "settings.qualityChanged" &&
                        dEv1.ItemKey == "Ultra" && dEv1.Value == "3",
            $"M8.1 R3: Dropdown emits change (Ultra / 3), got {dEv1.ItemKey}/{dEv1.Value}");

        // Open again and cancel with Cancel key -> closes cleanly with 0 actions!
        ui.ProcessInput(new UiInputSnapshot(ddx, ddy, LeftDown: true, WindowFocused: true), 11);
        ui.ProcessInput(new UiInputSnapshot(ddx, ddy, LeftDown: false, WindowFocused: true), 12);
        TestAssert.True(dd.IsDropdownOpen, "M8.1 R3: Dropdown reopens");
        ui.ProcessInput(new UiInputSnapshot(0, 0, LeftDown: false, WindowFocused: true, Nav: new UiNavKeys(CancelPressed: true)), 13);
        TestAssert.True(!dd.IsDropdownOpen && ui.Actions.Count == 0, "M8.1 R3: Dropdown Cancel closes popup with 0 actions");
    }

    private static void TestInputFieldKeyboardReadOnlyAndChineseIme(string fixturesDir)
    {
        UiDocument doc = UiDocumentCodec.Parse(File.ReadAllText(Path.Combine(fixturesDir, "settings_inventory.ui.json"), Encoding.UTF8)).Document!;
        using var ui = new UiInstance(doc);
        ui.AttachViewport(1280, 720);
        ui.UpdateLayout();

        UiRuntimeNode inp = ui.FindNode("searchInput")!;
        TestAssert.True(ui.SetFocus("searchInput"), "M8.1 R3: focus searchInput");

        // Plain keyboard typing + Backspace.
        ui.ProcessInput(new UiInputSnapshot(0, 0, LeftDown: false, WindowFocused: true, TextInput: "abc"), 1);
        TestAssert.Equal("abc", inp.GetEffectiveText(), "M8.1 R3: TextInput appends 'abc'");
        TestAssert.True(ui.Actions.TryDequeue(out UiActionEvent e1) && e1.ActionId == "inventory.searchChanged" && e1.Value == "abc",
            "M8.1 R3: TextInput emits change='abc'");

        ui.ProcessInput(new UiInputSnapshot(0, 0, LeftDown: false, WindowFocused: true, BackspacePressed: true), 2);
        TestAssert.Equal("ab", inp.GetEffectiveText(), "M8.1 R3: Backspace deletes last char -> 'ab'");
        TestAssert.True(ui.Actions.TryDequeue(out UiActionEvent e2) && e2.Value == "ab", "M8.1 R3: Backspace emits change='ab'");

        // Chinese IME composition: preedit NEVER mutates value or emits change/submit, even if Submit is pressed to confirm!
        ui.ProcessInput(new UiInputSnapshot(0, 0, LeftDown: false, WindowFocused: true, ImePreedit: "beib"), 3);
        TestAssert.Equal("ab", inp.GetEffectiveText(), "M8.1 R3: IME preedit leaves committed text unchanged");
        TestAssert.Equal("abbeib", inp.GetEffectiveDisplayText(), "M8.1 R3: IME preedit renders inline display text");
        TestAssert.Equal(0, ui.Actions.Count, "M8.1 R3: IME preedit emits 0 actions");

        ui.ProcessInput(new UiInputSnapshot(0, 0, LeftDown: false, WindowFocused: true, Nav: new UiNavKeys(SubmitPressed: true), ImePreedit: "beibao"), 4);
        TestAssert.Equal(0, ui.Actions.Count, "M8.1 R3: Submit during active IME preedit is suppressed (0 actions)");

        // Single IME commit appends Chinese text once, clears preedit, and emits EXACTLY ONE change event!
        ui.ProcessInput(new UiInputSnapshot(0, 0, LeftDown: false, WindowFocused: true, ImeCommit: "背包"), 5);
        TestAssert.Equal("ab背包", inp.GetEffectiveText(), "M8.1 R3: ImeCommit appends '背包' once");
        TestAssert.True(inp.ImePreeditText is null, "M8.1 R3: ImeCommit clears preedit");
        TestAssert.True(ui.Actions.TryDequeue(out UiActionEvent imeEv) && imeEv.ActionId == "inventory.searchChanged" &&
                        imeEv.Value == "ab背包" && ui.Actions.Count == 0,
            $"M8.1 R3: ImeCommit emits exactly 1 change event (got {imeEv.ActionId}={imeEv.Value})");

        // Explicit Submit after IME commit fires exactly 1 submit event!
        ui.ProcessInput(new UiInputSnapshot(0, 0, LeftDown: false, WindowFocused: true, Nav: new UiNavKeys(SubmitPressed: true)), 6);
        TestAssert.True(ui.Actions.TryDequeue(out UiActionEvent subEv) && subEv.ActionId == "inventory.searchSubmit" &&
                        subEv.Value == "ab背包" && ui.Actions.Count == 0,
            "M8.1 R3: Submit after IME commit fires exactly 1 submit event");

        // maxLength clamp (32 chars) enforced cleanly.
        ui.ProcessInput(new UiInputSnapshot(0, 0, LeftDown: false, WindowFocused: true, TextInput: new string('x', 50)), 7);
        TestAssert.Equal(32, inp.GetEffectiveText().Length, "M8.1 R3: InputField enforces maxLength=32");
    }
}
