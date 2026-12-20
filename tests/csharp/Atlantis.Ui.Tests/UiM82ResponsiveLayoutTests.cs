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

// Spec 0258 (UI-M8.2): 16-preset anchors, auto-sizing, min/max clamping, 4-viewport reflow, focus/hit continuity, provenance & conflict localization.
internal static class UiM82ResponsiveLayoutTests
{
    public static void Run(string fixturesDir)
    {
        TestSixteenAnchorsAndMinMaxClamping();
        TestContentAndFillSizingModes();
        TestFourViewportResponsiveReflowFocusAndHit(fixturesDir);
        TestStaticAndVirtualGridAutoColumns();
        TestMutualLayoutConflictsAndDiagnostics();
        TestRoundTripT01(fixturesDir);
        Console.WriteLine("PASS ui-m82-layout");
    }

    private static void TestSixteenAnchorsAndMinMaxClamping()
    {
        var doc = new UiDocument
        {
            Id = "m82-anchors",
            Canvas = new UiCanvas(1000, 600, UiCanvasFit.Responsive, false),
            Root = new UiNode
            {
                Id = "root", Type = "Panel", Props = { ["anchor"] = UiPropValue.FromString("stretch") },
                Children =
                {
                    new UiNode { Id = "sTop", Type = "Panel", Props = { ["anchor"] = UiPropValue.FromString("stretchTop"), ["inset"] = UiPropValue.FromVec4(20, 10, 30, 0), ["size"] = UiPropValue.FromVec2(100, 48), ["maxSize"] = UiPropValue.FromVec2(700, 0) } },
                    new UiNode { Id = "sBot", Type = "Panel", Props = { ["anchor"] = UiPropValue.FromString("stretchBottom"), ["inset"] = UiPropValue.FromVec4(15, 0, 15, 12), ["size"] = UiPropValue.FromVec2(0, 40) } },
                    new UiNode { Id = "sMidX", Type = "Panel", Props = { ["anchor"] = UiPropValue.FromString("stretchCenterX"), ["inset"] = UiPropValue.FromVec4(40, 0, 40, 0), ["size"] = UiPropValue.FromVec2(0, 30) } },
                    new UiNode { Id = "sLeft", Type = "Panel", Props = { ["anchor"] = UiPropValue.FromString("stretchLeft"), ["inset"] = UiPropValue.FromVec4(8, 50, 0, 50), ["size"] = UiPropValue.FromVec2(120, 0), ["minSize"] = UiPropValue.FromVec2(0, 540) } },
                    new UiNode { Id = "sRight", Type = "Panel", Props = { ["anchor"] = UiPropValue.FromString("stretchRight"), ["inset"] = UiPropValue.FromVec4(0, 20, 16, 20), ["size"] = UiPropValue.FromVec2(110, 0) } },
                    new UiNode { Id = "sMidY", Type = "Panel", Props = { ["anchor"] = UiPropValue.FromString("stretchCenterY"), ["inset"] = UiPropValue.FromVec4(0, 60, 0, 60), ["size"] = UiPropValue.FromVec2(80, 0) } },
                },
            },
        };

        IReadOnlyList<UiDiagnostic> val = UiDocumentValidator.Validate(doc, UiWidgetCatalog.Default);
        Assert(!val.Any(static d => d.Severity == UiDiagnosticSeverity.Error), "All 6 new single-axis stretch anchors must validate cleanly.");

        using var inst = new UiInstance(doc);
        inst.AttachViewport(1000, 600);
        inst.UpdateLayout();

        UiRuntimeNode sTop = inst.FindNode("sTop")!;
        Assert(MathF.Abs(sTop.CanvasRect.X - 20f) < 0.5f && MathF.Abs(sTop.CanvasRect.Y - 10f) < 0.5f &&
               MathF.Abs(sTop.CanvasRect.Width - 700f) < 0.5f && MathF.Abs(sTop.CanvasRect.Height - 48f) < 0.5f,
            $"stretchTop must clamp to maxSize.x=700 (got {sTop.CanvasRect}).");
        Assert(sTop.LayoutInfo.WidthSource == UiSizeSource.AnchorStretch && sTop.LayoutInfo.WidthClampedMax &&
               sTop.LayoutInfo.HeightSource == UiSizeSource.Fixed,
            "stretchTop provenance must report AnchorStretch + WidthClampedMax + Fixed height.");

        UiRuntimeNode sBot = inst.FindNode("sBot")!;
        Assert(MathF.Abs(sBot.CanvasRect.Width - 970f) < 0.5f && MathF.Abs(sBot.CanvasRect.Y - (600f - 40f - 12f)) < 0.5f,
            $"stretchBottom rect mismatch: {sBot.CanvasRect}");

        UiRuntimeNode sMidX = inst.FindNode("sMidX")!;
        Assert(MathF.Abs(sMidX.CanvasRect.Width - 920f) < 0.5f && MathF.Abs(sMidX.CanvasRect.Y - 285f) < 0.5f,
            $"stretchCenterX rect mismatch: {sMidX.CanvasRect}");

        UiRuntimeNode sLeft = inst.FindNode("sLeft")!;
        Assert(MathF.Abs(sLeft.CanvasRect.Height - 540f) < 0.5f && sLeft.LayoutInfo.HeightClampedMin && sLeft.LayoutInfo.HasConflict,
            $"stretchLeft minSize.y=540 with 100px inset on 600px height must clamp up and emit narrow warning (rect={sLeft.CanvasRect}).");

        UiRuntimeNode sRight = inst.FindNode("sRight")!;
        Assert(MathF.Abs(sRight.CanvasRect.X - (1000f - 110f - 16f)) < 0.5f && MathF.Abs(sRight.CanvasRect.Height - 560f) < 0.5f,
            $"stretchRight rect mismatch: {sRight.CanvasRect}");

        UiRuntimeNode sMidY = inst.FindNode("sMidY")!;
        Assert(MathF.Abs(sMidY.CanvasRect.X - 460f) < 0.5f && MathF.Abs(sMidY.CanvasRect.Height - 480f) < 0.5f,
            $"stretchCenterY rect mismatch: {sMidY.CanvasRect}");
    }

    private static void TestContentAndFillSizingModes()
    {
        var doc = new UiDocument
        {
            Id = "m82-modes",
            Canvas = new UiCanvas(1280, 720, UiCanvasFit.Responsive, false),
            Root = new UiNode
            {
                Id = "root", Type = "Panel", Props = { ["anchor"] = UiPropValue.FromString("stretch") },
                Children =
                {
                    new UiNode
                    {
                        Id = "wrapBox", Type = "Panel",
                        Props =
                        {
                            ["anchor"] = UiPropValue.FromString("topLeft"),
                            ["inset"] = UiPropValue.FromVec2(24, 24),
                            ["widthMode"] = UiPropValue.FromString("content"),
                            ["heightMode"] = UiPropValue.FromString("content"),
                            ["padding"] = UiPropValue.FromVec4(12, 10, 12, 10),
                        },
                        Children =
                        {
                            new UiNode { Id = "inner", Type = "Button", Props = { ["size"] = UiPropValue.FromVec2(140, 40), ["label"] = UiPropValue.FromString("OK") } },
                        },
                    },
                },
            },
        };

        using var inst = new UiInstance(doc);
        inst.AttachViewport(1280, 720);
        inst.UpdateLayout();
        UiRuntimeNode box = inst.FindNode("wrapBox")!;
        Assert(MathF.Abs(box.CanvasRect.Width - 164f) < 0.5f && MathF.Abs(box.CanvasRect.Height - 60f) < 0.5f,
            $"Panel content mode with padding must wrap child to 164x60 (got {box.CanvasRect}).");
        Assert(box.LayoutInfo.WidthSource == UiSizeSource.Content && box.LayoutInfo.HeightSource == UiSizeSource.Content,
            "Panel content mode must report Content size sources.");
    }

    private static void TestFourViewportResponsiveReflowFocusAndHit(string fixturesDir)
    {
        string path = Path.Combine(fixturesDir, "responsive_inventory.ui.json");
        UiDocument doc = UiDocumentCodec.Parse(File.ReadAllText(path, Encoding.UTF8)).Document!;
        IReadOnlyList<UiDiagnostic> diags = UiDocumentValidator.Validate(doc, UiWidgetCatalog.Default);
        Assert(!diags.Any(static d => d.Severity == UiDiagnosticSeverity.Error),
            $"responsive_inventory.ui.json must validate cleanly: {string.Join("; ", diags.Select(d => d.Message))}");

        // 1. Multi-viewport probe across all 4 Chapter 19 viewports: zero text overflow, zero clipped interactives, zero layout conflicts!
        IReadOnlyList<UiViewportProbeResult> probes = UiPreviewDiffEngine.QueryLayout(doc, null, UiPreviewDiffEngine.ResponsiveViewports);
        Assert(probes.Count == 4, "ResponsiveViewports must contain all 4 Chapter 19 viewports.");

        int[] gridCols = new int[4];
        float[] titleHeights = new float[4];
        for (int i = 0; i < probes.Count; ++i)
        {
            UiViewportProbeResult vp = probes[i];
            Assert(!vp.HasOverflow, $"Viewport '{vp.Viewport}' must have 0 text overflow for long title.");
            Assert(!vp.HasClippedInteractive, $"Viewport '{vp.Viewport}' must have 0 clipped interactive controls.");
            Assert(!vp.HasLayoutConflict, $"Viewport '{vp.Viewport}' must have 0 layout conflicts.");
            UiLayoutNodeReport title = vp.Nodes.First(static n => n.Id == "screenTitle");
            UiLayoutNodeReport grid = vp.Nodes.First(static n => n.Id == "inventoryGrid");
            titleHeights[i] = title.CanvasRect.Height;
            gridCols[i] = grid.EffectiveColumns;
            Assert(title.HeightSource == UiSizeSource.Content, $"Title height must be Content-sized on {vp.Viewport}.");
            Assert(grid.WidthSource == UiSizeSource.ParentFill, $"Grid width must be ParentFill on {vp.Viewport}.");
            if (vp.Viewport == "800x600")
                Assert(vp.ActiveBreakpoints is { Count: > 0 } && vp.ActiveBreakpoints.Contains("compact"), "800x600 must activate 'compact' breakpoint.");
            if (vp.Viewport == "2340x1080-safe")
            {
                UiLayoutNodeReport rootNode = vp.Nodes.First(static n => n.Id == "root");
                Assert(rootNode.ScreenRect.X >= 59.5f && rootNode.ScreenRect.Right <= 2280.5f && rootNode.ScreenRect.Bottom <= 1056.5f,
                    $"2340x1080-safe root must respect safe area (60,0,60,24), got {rootNode.ScreenRect}.");
            }
        }
        Assert(titleHeights[0] >= titleHeights[2], $"Narrow 800x600 title height ({titleHeights[0]}) must wrap >= 1920x1080 ({titleHeights[2]}).");
        Assert(gridCols[0] < gridCols[1] && gridCols[1] < gridCols[2] && gridCols[2] <= 8 && gridCols[3] <= 8,
            $"Grid autoColumns must increase with viewport width and cap at maxColumns=8: [{string.Join(", ", gridCols)}].");

        // 2. Runtime 1,000-item virtual Grid across all 4 viewports (crossing 'compact' breakpoint!): focus + selection + hit-test follow!
        var data = new UiDataContext();
        var items = Enumerable.Range(0, 1000).Select(static i => new UiCollectionItem($"item_{i:D4}", $"Relic #{i}")).ToList();
        data.SetItems("inventory.items", items);
        using var inst = new UiInstance(doc, data: data);

        inst.AttachViewport(1920, 1080, SafeAreaInsets.Zero);
        inst.UpdateLayout();
        UiVirtualGrid vg = inst.GetVirtualCollection("inventoryGrid")!;
        Assert(vg.Columns == gridCols[2] && vg.PoolCapacity < 200, $"1920x1080 virtual grid expected {gridCols[2]} cols, got {vg.Columns}.");
        Assert(vg.FocusKey("item_0015"), "FocusKey item_0015 must succeed.");
        vg.SetSelectedKey("item_0015");

        // Switch to 800x600 (crosses 'compact' breakpoint -> RebuildResolvedTree) -> focus, selection, columns, and hit-test must all follow!
        inst.AttachViewport(800, 600, SafeAreaInsets.Zero);
        inst.UpdateLayout();
        UiVirtualGrid vgNarrow = inst.GetVirtualCollection("inventoryGrid")!;
        Assert(vgNarrow.Columns == gridCols[0], $"800x600 virtual grid must reflow to {gridCols[0]} cols (got {vgNarrow.Columns}).");
        Assert(vgNarrow.SelectedItemKey == "item_0015" && vgNarrow.FocusedItemKey == "item_0015",
            $"Crossing breakpoint must preserve SelectedItemKey & FocusedItemKey (sel={vgNarrow.SelectedItemKey}, foc={vgNarrow.FocusedItemKey}).");
        UiRuntimeNode? cellNarrow = vgNarrow.FindVisibleItemByKey("item_0015");
        Assert(cellNarrow is not null && cellNarrow.IsFocused && cellNarrow.IsSelected,
            "Reflowed focused item_0015 must remain visible, focused, and selected on 800x600.");

        // Click the new reflowed screen coordinates of item_0015 -> hits exact item and emits select with Value="item_0015"!
        float cx = cellNarrow!.ScreenRect.X + cellNarrow.ScreenRect.Width * 0.5f;
        float cy = cellNarrow.ScreenRect.Y + cellNarrow.ScreenRect.Height * 0.5f;
        UiRuntimeNode? hitNarrow = inst.HitTestInteractive(cx, cy);
        Assert(hitNarrow is not null && hitNarrow.RuntimeItemKey == "item_0015", "HitTestInteractive must follow reflowed cell coordinates.");
        inst.ProcessInput(new UiInputSnapshot(cx, cy, LeftDown: true, WindowFocused: true), 1);
        inst.ProcessInput(new UiInputSnapshot(cx, cy, LeftDown: false, WindowFocused: true), 2);
        var acts = new List<UiActionEvent>();
        while (inst.Actions.TryDequeue(out UiActionEvent ev)) acts.Add(ev);
        Assert(acts.Any(static a => a.ActionId == "inventory.selectItem" && (a.ItemKey == "item_0015" || a.Value == "item_0015")),
            "Clicking reflowed cell on 800x600 must dispatch inventory.selectItem for item_0015.");

        // Switch to 2340x1080 safe (60,0,60,24) -> verify safe area + confirmBtn hit-testing follows!
        inst.AttachViewport(2340, 1080, new SafeAreaInsets(60f, 0f, 60f, 24f));
        inst.UpdateLayout();
        UiRuntimeNode confirmBtn = inst.FindNode("confirmBtn")!;
        Assert(confirmBtn.ScreenRect.Right <= 2280.5f && confirmBtn.ScreenRect.Bottom <= 1056.5f,
            $"confirmBtn must stay inside safe area on 2340x1080 (got {confirmBtn.ScreenRect}).");
        UiRuntimeNode? hitConfirm = inst.HitTestInteractive(confirmBtn.ScreenRect.X + 10f, confirmBtn.ScreenRect.Y + 10f);
        Assert(hitConfirm is not null && hitConfirm.Id == "confirmBtn", "confirmBtn hit-test must follow safe-area reflow.");
    }

    private static void TestStaticAndVirtualGridAutoColumns()
    {
        var doc = new UiDocument
        {
            Id = "m82-static-grid",
            Canvas = new UiCanvas(1280, 720, UiCanvasFit.Responsive, false),
            Root = new UiNode
            {
                Id = "root", Type = "Panel", Props = { ["anchor"] = UiPropValue.FromString("stretch") },
                Children =
                {
                    new UiNode
                    {
                        Id = "sg", Type = "Grid",
                        Props =
                        {
                            ["anchor"] = UiPropValue.FromString("stretch"),
                            ["autoColumns"] = UiPropValue.FromBool(true),
                            ["minCellWidth"] = UiPropValue.FromDouble(200),
                            ["columnGap"] = UiPropValue.FromDouble(10),
                            ["rowGap"] = UiPropValue.FromDouble(10),
                            ["padding"] = UiPropValue.FromVec4(10, 10, 10, 10),
                        },
                        Children =
                        {
                            new UiNode { Id = "c0", Type = "Button", Props = { ["label"] = UiPropValue.FromString("0") } },
                            new UiNode { Id = "c1", Type = "Button", Props = { ["label"] = UiPropValue.FromString("1") } },
                            new UiNode { Id = "c2", Type = "Button", Props = { ["label"] = UiPropValue.FromString("2") } },
                            new UiNode { Id = "c3", Type = "Button", Props = { ["label"] = UiPropValue.FromString("3") } },
                        },
                    },
                },
            },
        };
        using var inst = new UiInstance(doc);
        inst.AttachViewport(500, 400);
        inst.UpdateLayout();
        UiRuntimeNode sg = inst.FindNode("sg")!;
        Assert(sg.LayoutInfo.EffectiveGridColumns == 2, $"Static autoColumns grid at 500px expected 2 cols, got {sg.LayoutInfo.EffectiveGridColumns}.");
        Assert(inst.FindNode("c2")!.CanvasRect.Y > inst.FindNode("c0")!.CanvasRect.Y, "c2 must wrap to row 2 at 500px.");

        inst.AttachViewport(950, 400);
        inst.UpdateLayout();
        Assert(sg.LayoutInfo.EffectiveGridColumns == 4, $"Static autoColumns grid at 950px expected 4 cols, got {sg.LayoutInfo.EffectiveGridColumns}.");
        Assert(MathF.Abs(inst.FindNode("c3")!.CanvasRect.Y - inst.FindNode("c0")!.CanvasRect.Y) < 0.5f, "All 4 cells must fit on row 1 at 950px.");
    }

    private static void TestMutualLayoutConflictsAndDiagnostics()
    {
        // 1. Parent content <-> child fill circular dependency.
        var circularDoc = new UiDocument
        {
            Id = "m82-circular",
            Canvas = new UiCanvas(1280, 720, UiCanvasFit.Responsive, false),
            Root = new UiNode
            {
                Id = "root", Type = "Panel", Props = { ["anchor"] = UiPropValue.FromString("stretch") },
                Children =
                {
                    new UiNode
                    {
                        Id = "outer", Type = "Panel",
                        Props = { ["widthMode"] = UiPropValue.FromString("content"), ["heightMode"] = UiPropValue.FromString("content") },
                        Children =
                        {
                            new UiNode { Id = "badChild", Type = "Panel", Props = { ["widthMode"] = UiPropValue.FromString("fill"), ["size"] = UiPropValue.FromVec2(0, 40) } },
                        },
                    },
                },
            },
        };
        IReadOnlyList<UiDiagnostic> staticDiags = UiDocumentValidator.Validate(circularDoc, UiWidgetCatalog.Default);
        Assert(staticDiags.Any(static d => d.Code == UiErrorCode.LayoutConflict && d.NodeId == "badChild" && d.Property == "widthMode"),
            "Validator must pinpoint mutual content<->fill conflict on badChild.widthMode.");

        using var circInst = new UiInstance(circularDoc);
        circInst.AttachViewport(1280, 720);
        circInst.UpdateLayout();
        Assert(circInst.Diagnostics.Any(static d => d.Code == UiErrorCode.LayoutConflict && d.NodeId == "badChild"),
            "Runtime layout engine must emit LayoutConflict and stay finite without crashing.");
        Assert(circInst.FindNode("outer")!.LayoutInfo.HasConflict && circInst.FindNode("badChild")!.LayoutInfo.HasConflict,
            "Both circular participants must set LayoutInfo.HasConflict.");
        Assert(float.IsFinite(circInst.FindNode("badChild")!.CanvasRect.Width), "Fallback rect must stay finite.");

        // 2. Contradictory minSize > maxSize AND fixed + stretchTop conflict.
        var badBoundsDoc = new UiDocument
        {
            Id = "m82-bad-bounds",
            Canvas = new UiCanvas(1280, 720, UiCanvasFit.Responsive, false),
            Root = new UiNode
            {
                Id = "root", Type = "Panel", Props = { ["anchor"] = UiPropValue.FromString("stretch") },
                Children =
                {
                    new UiNode { Id = "badMin", Type = "Panel", Props = { ["minSize"] = UiPropValue.FromVec2(300, 40), ["maxSize"] = UiPropValue.FromVec2(120, 80) } },
                    new UiNode { Id = "badFixedStretch", Type = "Panel", Props = { ["anchor"] = UiPropValue.FromString("stretchTop"), ["widthMode"] = UiPropValue.FromString("fixed"), ["size"] = UiPropValue.FromVec2(200, 40) } },
                },
            },
        };
        IReadOnlyList<UiDiagnostic> boundDiags = UiDocumentValidator.Validate(badBoundsDoc, UiWidgetCatalog.Default);
        Assert(boundDiags.Any(static d => d.Code == UiErrorCode.LayoutConflict && d.NodeId == "badMin" && d.Property == "minSize"),
            "minSize > maxSize must emit LayoutConflict on badMin.minSize.");
        Assert(boundDiags.Any(static d => d.Code == UiErrorCode.LayoutConflict && d.NodeId == "badFixedStretch" && d.Property == "widthMode"),
            "widthMode='fixed' + anchor='stretchTop' must emit LayoutConflict on badFixedStretch.widthMode.");
    }

    private static void TestRoundTripT01(string fixturesDir)
    {
        string raw = File.ReadAllText(Path.Combine(fixturesDir, "responsive_inventory.ui.json"), Encoding.UTF8);
        UiDocument doc1 = UiDocumentCodec.Parse(raw).Document!;
        string s1 = UiDocumentCodec.Serialize(doc1);
        UiDocument doc2 = UiDocumentCodec.Parse(s1).Document!;
        string s2 = UiDocumentCodec.Serialize(doc2);
        Assert(string.Equals(s1, s2, StringComparison.Ordinal), "T01: responsive_inventory.ui.json must round-trip byte-identically.");
        Assert(doc2.Canvas.Fit == UiCanvasFit.Responsive, "canvas.fit='responsive' must round-trip cleanly.");
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException(msg);
    }
}
