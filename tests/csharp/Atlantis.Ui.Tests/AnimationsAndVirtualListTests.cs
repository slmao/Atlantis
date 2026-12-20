using System;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;

namespace Atlantis.Ui.Tests;

// Verifies Spec 0245 M1/M2: visual-channel animations (ReducedMotion, 0 B/frame), O(visible) virtual scroll list, and T09 reload stability.
internal static class AnimationsAndVirtualListTests
{
    public static void Run()
    {
        TestVisualAnimationsReducedMotionAndZeroAlloc();
        TestVirtualScrollList1000RowsOVisibleAndZeroAlloc();
        Test200CycleReloadStabilityT09();
    }

    private static void TestVisualAnimationsReducedMotionAndZeroAlloc()
    {
        const string docJson = """
        {
          "schema": "atlantis.ui/1",
          "id": "anim-menu",
          "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": true },
          "animations": {
            "fadeIn": {
              "duration": 0.4,
              "tracks": [
                { "target": "card", "property": "opacity", "from": 0, "to": 1, "easing": "easeOutCubic" },
                { "target": "card", "property": "offsetY", "from": 24, "to": 0, "easing": "easeOutCubic" },
                { "target": "card", "property": "scale", "from": 0.9, "to": 1, "easing": "easeInOutCubic" }
              ]
            },
            "pulse": {
              "duration": 0.5,
              "loop": true,
              "tracks": [
                { "target": "card", "property": "opacity", "from": 0.5, "to": 1, "easing": "linear" }
              ]
            }
          },
          "root": {
            "id": "card",
            "type": "Panel",
            "props": { "anchor": "center", "size": [360, 180], "backgroundColor": [0.1, 0.14, 0.2, 0.95], "opacity": 0.8 },
            "children": [
              { "id": "okBtn", "type": "Button", "props": { "anchor": "center", "size": [200, 44], "label": "OK" }, "events": { "click": { "action": "menu.ok" } } }
            ]
          }
        }
        """;

        UiDocument doc = UiDocumentCodec.Parse(docJson).Document!;
        string roundTrip = UiDocumentCodec.Serialize(doc);
        UiDocument reparsed = UiDocumentCodec.Parse(roundTrip).Document!;
        TestAssert.Equal(roundTrip, UiDocumentCodec.Serialize(reparsed), "Animation codec round-trip byte-identical");

        using var ui = new UiInstance(reparsed);
        ui.AttachViewport(1280, 720);
        ui.UpdateLayout();
        int baseLayouts = ui.LayoutRebuildCount;

        // Play fadeIn: updates visual channel only (zero layout rebuilds, zero spurious actions).
        TestAssert.True(ui.PlayAnimation("fadeIn") && ui.IsAnimationPlaying("fadeIn"), "fadeIn playing");
        UiRuntimeNode card = ui.FindNode("card")!;
        TestAssert.True(card.AnimOpacity is <= 0.01f, "Starts at opacity=0");
        TestAssert.True(ui.AdvanceAnimations(0.2f), "Mid-frame advances");
        TestAssert.True(card.AnimOpacity is > 0.5f and < 1.0f, "EaseOutCubic mid opacity > 0.5");
        _ = ui.BuildBatches();
        TestAssert.Equal(baseLayouts, ui.LayoutRebuildCount, "Visual animation never triggers layout rebuild");
        TestAssert.Equal(0, ui.Actions.Count, "Animation never emits gameplay actions");

        // Interrupt / stop restores computed base visual state cleanly.
        TestAssert.True(ui.StopAnimation("fadeIn") && !ui.IsAnimationPlaying("fadeIn"), "StopAnimation stops cleanly");
        TestAssert.True(card.AnimOpacity is null && card.AnimOffsetY == 0f && card.AnimScale == 1f, "Stop restores neutral visual overrides");

        // ReducedMotion snaps straight to end state with zero intermediate frames.
        ui.ReducedMotion = true;
        TestAssert.True(ui.PlayAnimation("fadeIn") && !ui.IsAnimationPlaying("fadeIn"), "ReducedMotion completes immediately");
        TestAssert.True(card.AnimOpacity is >= 0.99f && MathF.Abs(card.AnimOffsetY) < 0.01f && MathF.Abs(card.AnimScale - 1f) < 0.01f, "ReducedMotion snapped to terminal state");

        // Steady-state 0 B/frame allocation during looping animation + batch rebuild.
        ui.ReducedMotion = false;
        TestAssert.True(ui.PlayAnimation("pulse"), "Started looping pulse");
        _ = ui.BuildBatches();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 60; ++i)
        {
            ui.AdvanceAnimations(1f / 60f);
            _ = ui.BuildBatches();
        }
        long after = GC.GetAllocatedBytesForCurrentThread();
        TestAssert.Equal(0L, after - before, $"Animation advance + batch build must allocate 0 B, got {after - before} B");
    }

    private static void TestVirtualScrollList1000RowsOVisibleAndZeroAlloc()
    {
        const string docJson = """
        {
          "schema": "atlantis.ui/1",
          "id": "leaderboard",
          "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": true },
          "root": {
            "id": "root",
            "type": "Panel",
            "props": { "size": [1280, 720] },
            "children": [
              { "id": "list", "type": "ScrollView", "props": { "anchor": "topLeft", "inset": [40, 40], "size": [400, 300], "clipContent": true } }
            ]
          }
        }
        """;

        UiDocument doc = UiDocumentCodec.Parse(docJson).Document!;
        using var ui = new UiInstance(doc);
        ui.AttachViewport(1280, 720);
        ui.UpdateLayout();

        // Pre-built strings isolate framework allocation measurement from test formatting strings.
        var labels = new string[1000];
        var keys = new string[1000];
        for (int i = 0; i < 1000; ++i) { labels[i] = $"ROW {i:D4}"; keys[i] = $"item-{i:D4}"; }

        UiRuntimeNode scrollNode = ui.FindNode("list")!;
        var vlist = new UiVirtualList(ui, scrollNode, itemHeight: 40f, itemCount: 1000,
            bindRow: (row, idx) => row.SetVirtualRowContent(labels[idx], keys[idx]));

        // O(visible) pool size and draw batches for 1,000 rows in a 300px tall viewport (~8 visible rows, pool <= 12).
        TestAssert.True(vlist.PoolCapacity <= 12 && vlist.VisibleRowCount <= 10, $"Expected O(visible) pool, got pool={vlist.PoolCapacity}, vis={vlist.VisibleRowCount}");
        UiBatchFrame f0 = ui.BuildBatches();
        int quadsTop = f0.IndexCount / 6;
        TestAssert.True(quadsTop > 0 && quadsTop < 200, $"O(visible) quad count must stay tiny for 1000 rows, got {quadsTop}");

        // Focus row 500 -> auto-scrolls cleanly, recycles pool with matching ItemKey.
        TestAssert.True(vlist.FocusIndex(500), "Focused logical row 500");
        TestAssert.True(vlist.FirstVisibleIndex <= 500 && vlist.LastVisibleIndex >= 500, "Row 500 scrolled into visible window");
        UiRuntimeNode? row500 = vlist.FindVisibleRow(500);
        TestAssert.True(row500 is not null && row500.RuntimeItemKey == "item-0500" && row500.IsFocused, "Recycled row carries ItemKey & focus");

        // Warm up steady-state batch & scroll buffers, then verify 0 B/frame scrolling within pooled window!
        vlist.SetScrollOffset(2000f);
        _ = ui.BuildBatches();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 40; ++i)
        {
            vlist.SetScrollOffset(2000f + (i % 5) * 4f);
            _ = ui.BuildBatches();
        }
        long after = GC.GetAllocatedBytesForCurrentThread();
        TestAssert.Equal(0L, after - before, $"Steady-state virtual scroll must allocate 0 B, got {after - before} B");
    }

    private static void Test200CycleReloadStabilityT09()
    {
        const string docJson = """
        {
          "schema": "atlantis.ui/1",
          "id": "reload-probe",
          "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": true },
          "animations": {
            "in": { "duration": 0.2, "tracks": [{ "target": "btn", "property": "opacity", "from": 0, "to": 1 }] }
          },
          "root": {
            "id": "root", "type": "Panel", "props": { "size": [1280, 720] },
            "children": [
              { "id": "btn", "type": "Button", "props": { "anchor": "center", "size": [240, 44], "label": "PLAY" }, "events": { "click": { "action": "game.play" } } }
            ]
          }
        }
        """;
        UiDocument doc = UiDocumentCodec.Parse(docJson).Document!;
        for (int i = 0; i < 200; ++i)
        {
            using var inst = new UiInstance(doc);
            inst.AttachViewport(1280, 720);
            inst.PlayAnimation("in");
            inst.AdvanceAnimations(0.1f);
            UiBatchFrame f = inst.BuildBatches();
            TestAssert.True(f.BatchCount > 0, "Reload cycle built valid batches");
            inst.Dispose();
            TestAssert.True(inst.IsDisposed && inst.Actions.Count == 0 && !inst.IsAnimationPlaying("in"), "Disposed cleanly with zero leaked state");
        }
    }
}
