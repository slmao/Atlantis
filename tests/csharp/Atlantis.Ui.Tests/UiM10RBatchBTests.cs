using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;
using Atlantis.Ui.Core.Text;

namespace Atlantis.Ui.Tests;

// Spec 0272 / ADR 0309 (UI M10-R Batch B): P0-05..P0-07, P1-03..P1-05, and managed P1-06 verification.
internal static class UiM10RBatchBTests
{
    public static void Run(string fixturesDir, string? cliDll = null)
    {
        string rpgUiDir = Path.GetFullPath(Path.Combine(fixturesDir, "..", "..", "..", "..", "examples", "csharp", "RpgInventory", "assets", "ui"));
        Assert(Directory.Exists(rpgUiDir), $"RpgInventory UI dir not found: {rpgUiDir}");

        TestP005NarrowBoundsOpaqueSurfaceAndClipBlocking(rpgUiDir);
        TestP007BreakpointContinuityAndBoundEmptyCollection(rpgUiDir);
        TestP103ComponentTemplatedVirtualGrid(rpgUiDir);
        TestP104BilingualCjkGlyphParityAndPackagerCheck(rpgUiDir, cliDll);
        TestP105ZeroAllocTextLayoutAndAlternatingScroll(rpgUiDir);
        TestP106ManagedInputSourceProvenanceAndColdStartFocus(rpgUiDir);
        Console.WriteLine("PASS: ui-m10r-batch-b");
    }

    private static (UiDocument Doc, UiProjectCatalog Cat) LoadRpg(string rpgUiDir)
    {
        var (cat, catDiags) = UiProjectCatalog.LoadFromDirectory(rpgUiDir);
        Assert(cat is not null && !catDiags.Any(static d => d.Severity == UiDiagnosticSeverity.Error), "RpgInventory catalog must load cleanly.");
        UiDocument doc = UiDocumentCodec.Parse(File.ReadAllText(Path.Combine(rpgUiDir, "inventory_screen.ui.json"), Encoding.UTF8)).Document!;
        return (doc, cat!);
    }

    private static List<UiCollectionItem> BuildRpgItems(int count)
    {
        var items = new List<UiCollectionItem>(count);
        for (int i = 0; i < count; ++i)
        {
            string label = i switch
            {
                0 => "Traveler's Blade",
                3 => "Cursed Relic Blade",
                4 => "Ancient Dragonscale Greatblade of Eternal Dawn / 永恒黎明远古龙鳞大剑 +9",
                7 => "Ring of Focus",
                _ when i % 40 == 0 => $"Iron Longsword #{i} / 远古锻造长名测试装备",
                _ => $"Iron Longsword #{i}",
            };
            string? badge = i == 0 ? "EQP" : (i == 3 ? "LCK" : (i == 5 ? "x5" : null));
            items.Add(new UiCollectionItem($"rpg_{i:D4}", label, Badge: badge, Disabled: i == 3));
        }
        return items;
    }

    private static void TestP005NarrowBoundsOpaqueSurfaceAndClipBlocking(string rpgUiDir)
    {
        var (doc, cat) = LoadRpg(rpgUiDir);
        var data = new UiDataContext();
        data.SetItems("inventory.items", BuildRpgItems(32));
        using var ui = new UiInstance(doc, cat.Fonts, catalog: cat, data: data, locale: "en");
        ui.AttachViewport(800f, 600f);
        ui.UpdateLayout();

        // 1. Narrow 800x600 bounds: EquipmentPanel and ItemDetailPanel never overlap and children stay strictly inside parent bounds.
        UiRuntimeNode eqPanel = ui.FindNode("EquipmentPanel")!;
        UiRuntimeNode eqList = ui.FindNode("equipSlotList")!;
        UiRuntimeNode detPanel = ui.FindNode("ItemDetailPanel")!;
        Assert(eqPanel.CanvasRect.Bottom <= detPanel.CanvasRect.Y + 0.5f,
            $"P0-05: EquipmentPanel bottom ({eqPanel.CanvasRect.Bottom:F1}) must stay above ItemDetailPanel top ({detPanel.CanvasRect.Y:F1}).");
        Assert(eqList.CanvasRect.Bottom <= eqPanel.CanvasRect.Bottom + 0.5f,
            $"P0-05: equipSlotList bottom ({eqList.CanvasRect.Bottom:F1}) must fit inside EquipmentPanel ({eqPanel.CanvasRect.Bottom:F1}).");

        foreach (string slotId in new[] { "equipWeaponSlot", "equipArmorSlot", "equipAccessorySlot" })
        {
            UiRuntimeNode slot = ui.FindNode(slotId)!;
            Assert(slot.CanvasRect.Y >= eqPanel.CanvasRect.Y - 0.5f && slot.CanvasRect.Bottom <= eqPanel.CanvasRect.Bottom + 0.5f,
                $"P0-05: {slotId} ({slot.CanvasRect.Y:F1}..{slot.CanvasRect.Bottom:F1}) must fit inside EquipmentPanel.");
        }
        foreach (string detChildId in new[] { "detailHeading", "detailTitle", "detailStats", "detailDescription", "detailActionBtn" })
        {
            UiRuntimeNode ch = ui.FindNode(detChildId)!;
            Assert(ch.CanvasRect.Y >= detPanel.CanvasRect.Y - 0.5f && ch.CanvasRect.Bottom <= detPanel.CanvasRect.Bottom + 0.5f &&
                   ch.CanvasRect.Right <= detPanel.CanvasRect.Right + 0.5f,
                $"P0-05: {detChildId} must fit strictly inside ItemDetailPanel at 800x600.");
        }

        // 2. Exact M10-R counterexample: drag from (260,380) to ItemDetailPanel (600,365) triggers 0 drops!
        ulong f = 1;
        ui.ProcessInput(new UiInputSnapshot(260f, 380f, true, true), f++);
        ui.ProcessInput(new UiInputSnapshot(600f, 365f, true, true), f++);
        Assert(ui.DragState.IsActive && ui.DragState.ItemKey == "rpg_0007", $"P0-05: drag from (260,380) should pick rpg_0007 (got {ui.DragState.ItemKey}).");
        Assert(!ui.DragState.IsHoverTargetValid, "P0-05: hovering ItemDetailPanel (600,365) must not target behind-panel drop zone.");
        ui.ProcessInput(new UiInputSnapshot(600f, 365f, false, true), f++);
        var badDrops = DrainActions(ui).Where(static e => e.ActionId.StartsWith("equipment.", StringComparison.Ordinal)).ToList();
        Assert(badDrops.Count == 0, $"P0-05: dropping at (600,365) must emit 0 equipment drops (got {badDrops.Count}).");

        // 3. Valid drop directly onto equipAccessorySlot/frame at 800x600 emits exactly 1 equipment.dropAccessory!
        UiRuntimeNode accFrame = ui.FindNode("equipAccessorySlot/frame")!;
        float ax = accFrame.ScreenRect.X + accFrame.ScreenRect.Width * 0.5f;
        float ay = accFrame.ScreenRect.Y + accFrame.ScreenRect.Height * 0.5f;
        ui.ProcessInput(new UiInputSnapshot(260f, 380f, true, true), f++);
        ui.ProcessInput(new UiInputSnapshot(ax, ay, true, true), f++);
        Assert(ui.DragState.IsActive && ui.DragState.IsHoverTargetValid, "P0-05: hovering equipAccessorySlot/frame must be valid drop target.");
        ui.ProcessInput(new UiInputSnapshot(ax, ay, false, true), f++);
        var goodDrops = DrainActions(ui).Where(static e => e.ActionId == "equipment.dropAccessory").ToList();
        Assert(goodDrops.Count == 1 && goodDrops[0].ItemKey == "rpg_0007", "P0-05: valid narrow drop on equipAccessorySlot must emit 1 drop for rpg_0007.");

        // 4. Engine-level opaque Panel blocks behind-panel drops/hits while transparent overlayHost & interactable=false decoration pass through.
        var synthDoc = new UiDocument
        {
            Id = "p005-opaque-drop",
            Canvas = new UiCanvas(800, 600, UiCanvasFit.Responsive, false),
            Root = new UiNode
            {
                Id = "root", Type = "Panel",
                Props = { ["anchor"] = UiPropValue.FromString("stretch") },
                Children =
                {
                    new UiNode
                    {
                        Id = "dragBtn", Type = "Button", ItemKey = "item_a",
                        Props =
                        {
                            ["anchor"] = UiPropValue.FromString("topLeft"),
                            ["inset"] = UiPropValue.FromVec2(20, 20),
                            ["size"] = UiPropValue.FromVec2(120, 48),
                            ["draggable"] = UiPropValue.FromBool(true),
                            ["dragPayloadType"] = UiPropValue.FromString("item"),
                            ["label"] = UiPropValue.FromString("Drag"),
                        },
                    },
                    new UiNode
                    {
                        Id = "clipHost", Type = "Panel",
                        Props =
                        {
                            ["anchor"] = UiPropValue.FromString("topLeft"),
                            ["inset"] = UiPropValue.FromVec2(220, 20),
                            ["size"] = UiPropValue.FromVec2(160, 60),
                            ["clipChildren"] = UiPropValue.FromBool(true),
                        },
                        Children =
                        {
                            new UiNode
                            {
                                Id = "behindDrop", Type = "Button",
                                Props =
                                {
                                    ["anchor"] = UiPropValue.FromString("topLeft"),
                                    ["inset"] = UiPropValue.FromVec2(0, 0),
                                    ["size"] = UiPropValue.FromVec2(160, 140),
                                    ["dropAcceptTypes"] = UiPropValue.FromStringList(new[] { "item" }),
                                    ["label"] = UiPropValue.FromString("Drop"),
                                },
                                Events = { ["drop"] = new UiEventAction("slot.drop") },
                            },
                        },
                    },
                    new UiNode
                    {
                        Id = "opaqueCover", Type = "Panel",
                        Props =
                        {
                            ["anchor"] = UiPropValue.FromString("topLeft"),
                            ["inset"] = UiPropValue.FromVec2(220, 20),
                            ["size"] = UiPropValue.FromVec2(80, 60),
                            ["backgroundColor"] = UiPropValue.FromVec4(0.1, 0.12, 0.18, 0.95),
                        },
                    },
                    new UiNode
                    {
                        Id = "transparentCover", Type = "Panel",
                        Props =
                        {
                            ["anchor"] = UiPropValue.FromString("topLeft"),
                            ["inset"] = UiPropValue.FromVec2(300, 20),
                            ["size"] = UiPropValue.FromVec2(80, 60),
                        },
                    },
                    new UiNode
                    {
                        Id = "nonInteractiveDecor", Type = "Panel",
                        Props =
                        {
                            ["anchor"] = UiPropValue.FromString("topLeft"),
                            ["inset"] = UiPropValue.FromVec2(300, 20),
                            ["size"] = UiPropValue.FromVec2(80, 60),
                            ["interactable"] = UiPropValue.FromBool(false),
                            ["backgroundColor"] = UiPropValue.FromVec4(0.2, 0.4, 0.8, 0.9),
                        },
                    },
                },
            },
        };
        using var synth = new UiInstance(synthDoc);
        synth.AttachViewport(800f, 600f);
        synth.UpdateLayout();

        // Blocked by opaqueCover at (260, 50) -> HitTestInteractive returns null & drop emits 0 actions.
        Assert(synth.HitTestInteractive(260f, 50f) is null, "P0-05: opaque sibling Panel must block HitTestInteractive behind it.");
        synth.ProcessInput(new UiInputSnapshot(60f, 44f, true, true), 1);
        synth.ProcessInput(new UiInputSnapshot(260f, 50f, true, true), 2);
        synth.ProcessInput(new UiInputSnapshot(260f, 50f, false, true), 3);
        Assert(DrainActions(synth).Count == 0, "P0-05: opaque sibling Panel must block drag drop behind it.");

        // Clipped overflow region of behindDrop at (340, 120) -> HitTestInteractive returns null & drop emits 0 actions.
        Assert(synth.HitTestInteractive(340f, 120f) is null, "P0-05: clipChildren must block hits in clipped overflow region.");
        synth.ProcessInput(new UiInputSnapshot(60f, 44f, true, true), 4);
        synth.ProcessInput(new UiInputSnapshot(340f, 120f, true, true), 5);
        synth.ProcessInput(new UiInputSnapshot(340f, 120f, false, true), 6);
        Assert(DrainActions(synth).Count == 0, "P0-05: clipChildren must block drops in clipped overflow region.");

        // Transparent Panel + interactable=false decoration at (340, 50) pass through to behindDrop -> 1 drop!
        Assert(synth.HitTestInteractive(340f, 50f)?.Id == "behindDrop", "P0-05: transparent & interactable=false panels must pass through.");
        synth.ProcessInput(new UiInputSnapshot(60f, 44f, true, true), 7);
        synth.ProcessInput(new UiInputSnapshot(340f, 50f, true, true), 8);
        synth.ProcessInput(new UiInputSnapshot(340f, 50f, false, true), 9);
        Assert(DrainActions(synth).Count(static e => e.ActionId == "slot.drop") == 1, "P0-05: drop through transparent/non-interactive overlay succeeds.");
    }

    private static void TestP007BreakpointContinuityAndBoundEmptyCollection(string rpgUiDir)
    {
        var (doc, cat) = LoadRpg(rpgUiDir);
        var data = new UiDataContext();
        data.SetItems("inventory.items", BuildRpgItems(1000));
        using var ui = new UiInstance(doc, cat.Fonts, catalog: cat, data: data, locale: "en");
        ui.AttachViewport(1280f, 720f);
        ui.UpdateLayout();

        // 1. Set non-default controller page, focus virtual item, open ConfirmDialog, then cross breakpoint 1280 -> 800 -> 1280.
        Assert(ui.SetControllerPage("category", "weapon"), "P0-07: set category controller page to weapon.");
        Assert(ui.GetVirtualCollection("InventoryGrid")!.FocusKey("rpg_0004"), "P0-07: focus rpg_0004.");
        Assert(ui.OpenOverlay("ConfirmDialog"), "P0-07: open ConfirmDialog.");
        Assert(ui.IsOverlayOpen("ConfirmDialog") && ui.ActiveFocusScopeRootId == "ConfirmDialog", "P0-07: ConfirmDialog active before resize.");

        ui.AttachViewport(800f, 600f);
        Assert(ui.Controllers.GetPage("category") == "weapon", $"P0-07: controller page must survive narrow resize (got {ui.Controllers.GetPage("category")}).");
        Assert(ui.IsOverlayOpen("ConfirmDialog") && ui.ActiveOverlayStack.Contains("ConfirmDialog") && ui.ActiveFocusScopeRootId == "ConfirmDialog",
            "P0-07: open ConfirmDialog & modal stack must survive 1280->800 breakpoint rebuild.");

        // Background tab click while ConfirmDialog is open after resize must still be blocked!
        UiRuntimeNode tabAll = ui.FindNode("tabAll")!;
        ui.ProcessInput(new UiInputSnapshot(tabAll.ScreenRect.X + 20f, tabAll.ScreenRect.Y + 14f, true, true), 1);
        ui.ProcessInput(new UiInputSnapshot(tabAll.ScreenRect.X + 20f, tabAll.ScreenRect.Y + 14f, false, true), 2);
        Assert(DrainActions(ui).All(static e => e.ActionId != "category.all"), "P0-07: modal must still block background clicks after breakpoint rebuild.");

        ui.AttachViewport(1280f, 720f);
        Assert(ui.Controllers.GetPage("category") == "weapon" && ui.IsOverlayOpen("ConfirmDialog"),
            "P0-07: controller page and modal must survive 800->1280 breakpoint rebuild.");
        Assert(ui.CloseOverlay("ConfirmDialog", cancelled: true), "P0-07: close ConfirmDialog.");
        Assert(ui.GetVirtualCollection("InventoryGrid")!.FocusedItemKey == "rpg_0004",
            $"P0-07: closing rebuilt ConfirmDialog must restore focus to rpg_0004 (got {ui.GetVirtualCollection("InventoryGrid")!.FocusedItemKey}).");

        // 2. Same-frame empty bound collection + breakpoint resize must keep ItemCount == 0, clear focus, and emit 0 Enter actions.
        data.SetItems("inventory.items", Array.Empty<UiCollectionItem>());
        ui.AttachViewport(800f, 600f);
        UiVirtualGrid gridNarrow = ui.GetVirtualCollection("InventoryGrid")!;
        Assert(gridNarrow.HasBoundItems && gridNarrow.ItemCount == 0,
            $"P0-07: bound empty collection + same-frame resize must stay 0 items (got HasBound={gridNarrow.HasBoundItems}, Count={gridNarrow.ItemCount}).");
        Assert(ui.FocusedNodeId is null, $"P0-07: emptying focused virtual collection on resize must clear focus (got {ui.FocusedNodeId}).");
        DrainActions(ui);
        ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Nav: new UiNavKeys(SubmitPressed: true)), 3);
        Assert(DrainActions(ui).Count == 0, "P0-07: pressing Enter on emptied resized collection must emit 0 actions.");

        // 3. Unbound imperative-only grid still preserves imperative items across breakpoint resize.
        var impData = new UiDataContext();
        using var impUi = new UiInstance(doc, cat.Fonts, catalog: cat, data: impData, locale: "en");
        impUi.AttachViewport(1280f, 720f);
        impUi.UpdateLayout();
        UiVirtualGrid impGrid = impUi.GetVirtualCollection("InventoryGrid")!;
        impGrid.SetItems(BuildRpgItems(8));
        Assert(!impGrid.HasBoundItems && impGrid.ItemCount == 8, "P0-07: imperative grid starts unbound with 8 items.");
        impUi.AttachViewport(800f, 600f);
        Assert(impUi.GetVirtualCollection("InventoryGrid")!.ItemCount == 8, "P0-07: imperative unbound grid keeps items across breakpoint rebuild.");
    }

    private static void TestP103ComponentTemplatedVirtualGrid(string rpgUiDir)
    {
        var (doc, cat) = LoadRpg(rpgUiDir);
        var data = new UiDataContext();
        data.SetItems("inventory.items", BuildRpgItems(1000));
        using var ui = new UiInstance(doc, cat.Fonts, catalog: cat, data: data, locale: "en");
        ui.AttachViewport(1280f, 720f);
        ui.UpdateLayout();

        UiVirtualGrid grid = ui.GetVirtualCollection("InventoryGrid")!;
        Assert(grid.UsesComponentTemplate && grid.ItemTemplateSpecifier == "ItemSlot@1.0.0",
            $"P1-03: InventoryGrid must instantiate ItemSlot@1.0.0 (uses={grid.UsesComponentTemplate}, spec={grid.ItemTemplateSpecifier}).");
        Assert(grid.PoolCapacity > 0 && grid.PoolCapacity < 40, $"P1-03: templated 1,000-item pool must stay < 40 (got {grid.PoolCapacity}).");

        UiRuntimeNode cell0 = grid.FindVisibleItemByKey("rpg_0000")!;
        UiRuntimeNode? frame0 = cell0.Children.FirstOrDefault(c => c.Id.EndsWith("/frame", StringComparison.Ordinal));
        UiRuntimeNode? title0 = cell0.Children.FirstOrDefault(c => c.Id.EndsWith("/title", StringComparison.Ordinal));
        UiRuntimeNode? badge0 = cell0.Children.FirstOrDefault(c => c.Id.EndsWith("/badge", StringComparison.Ordinal));
        UiRuntimeNode? overlay0 = cell0.Children.FirstOrDefault(c => c.Id.EndsWith("/overlayHost", StringComparison.Ordinal));
        Assert(frame0 is not null && title0 is not null && badge0 is not null && overlay0 is not null,
            "P1-03: templated InventoryGrid cell must expand frame/title/badge/overlayHost parts.");
        Assert(title0!.GetEffectiveText() == "Traveler's Blade" && badge0!.IsVisible && badge0.GetEffectiveText() == "EQP",
            $"P1-03: cell0 parts must bind title & EQP badge (title='{title0.GetEffectiveText()}', badge='{badge0?.GetEffectiveText()}', vis={badge0?.IsVisible}).");

        UiRuntimeNode cell3 = grid.FindVisibleItemByKey("rpg_0003")!;
        UiRuntimeNode frame3 = cell3.Children.First(c => c.Id.EndsWith("/frame", StringComparison.Ordinal));
        Assert(frame3.IsDisabled && !frame3.IsInteractable && !frame3.IsFocusable, "P1-03: disabled item rpg_0003 must disable templated frame.");

        UiRuntimeNode cell1 = grid.FindVisibleItemByKey("rpg_0001")!;
        UiRuntimeNode badge1 = cell1.Children.First(c => c.Id.EndsWith("/badge", StringComparison.Ordinal));
        Assert(!badge1.IsVisible, "P1-03: item without badge must hide templated badge part.");

        // Scroll far and recycle: hover/press must cancel cleanly and rebind new item text.
        ui.ProcessInput(new UiInputSnapshot(frame0!.ScreenRect.X + 10f, frame0.ScreenRect.Y + 10f, true, true), 1);
        Assert(ui.PressedNodeId == frame0.Id, "P1-03: pressing templated cell0/frame sets PressedNodeId.");
        grid.SetScrollOffset(3200f);
        Assert(ui.PressedNodeId is null, "P1-03: recycling scrolled cell must cancel descendant press capture.");
        UiRuntimeNode recycled = grid.FindVisibleItem(grid.FirstVisibleIndex)!;
        UiRuntimeNode recycledTitle = recycled.Children.First(c => c.Id.EndsWith("/title", StringComparison.Ordinal));
        Assert(recycledTitle.GetEffectiveText().Contains($"#{grid.FirstVisibleIndex}", StringComparison.Ordinal),
            $"P1-03: recycled templated cell must update title text (got '{recycledTitle.GetEffectiveText()}').");

        // Missing component itemTemplate emits UiErrorCode.MissingComponent in validator!
        UiDocument badDoc = doc.DeepClone();
        badDoc.Root.FindNode("InventoryGrid")!.Props["itemTemplate"] = UiPropValue.FromString("UnknownSlot@9.9.9");
        UiWidgetCatalog widgets = UiWidgetCatalog.Default.CloneWithExtensions();
        cat.Components.RegisterAllInto(widgets);
        IReadOnlyList<UiDiagnostic> badDiags = UiDocumentValidator.Validate(badDoc, widgets, cat);
        Assert(badDiags.Any(static d => d.Code == UiErrorCode.MissingComponent && d.Property == "itemTemplate"),
            "P1-03: unresolvable component itemTemplate must emit UiErrorCode.MissingComponent.");
    }

    private static void TestP104BilingualCjkGlyphParityAndPackagerCheck(string rpgUiDir, string? cliDll)
    {
        var (doc, cat) = LoadRpg(rpgUiDir);
        var covDiags = new List<UiDiagnostic>();
        UiGlyphCoverageChecker.CheckCatalog(cat, covDiags);
        var resolved = Atlantis.Ui.Core.Components.UiComponentResolver.Resolve(doc, cat.Components, cat.Themes, (float)doc.Canvas.ReferenceWidth);
        UiGlyphCoverageChecker.CheckDocument(resolved.Resolved.Root, cat.Fonts, covDiags);
        Assert(covDiags.Count == 0, $"P1-04: RpgInventory catalog & screen must have 0 missing glyphs (got {covDiags.Count}: {string.Join("; ", covDiags.Select(d => d.Message))}).");

        // Verify EN + zh-CN across all 4 viewports including bilingual RPG dataset names (0 MissingGlyph!).
        var data = new UiDataContext();
        var items = BuildRpgItems(1000);
        items[0] = new UiCollectionItem("rpg_0000", "Sunforged Greatsword / 炎阳大剑", Badge: "EQP");
        data.SetItems("inventory.items", items);
        using var ui = new UiInstance(doc, cat.Fonts, catalog: cat, data: data, locale: "en");
        foreach (string loc in new[] { "en", "zh-CN" })
        {
            ui.SetLocale(loc);
            foreach (var (w, h, sa) in new[]
            {
                (800f, 600f, SafeAreaInsets.Zero),
                (1280f, 720f, SafeAreaInsets.Zero),
                (1920f, 1080f, SafeAreaInsets.Zero),
                (2340f, 1080f, new SafeAreaInsets(96f, 24f, 96f, 24f)),
            })
            {
                ui.AttachViewport(w, h, sa);
                ui.UpdateLayout();
                Assert(!ui.Diagnostics.Any(static d => d.Code == UiErrorCode.MissingGlyph),
                    $"P1-04: MissingGlyph in {loc} at {w}x{h}.");
                AssertNoMissingGlyphsInSubtree(ui.Root, $"{loc}@{w}x{h}");
            }
        }

        // Verify Atlantis.Ui.Cli check-project rejects a project containing an unbaked rare CJK glyph (U+9FA0).
        string effectiveCli = cliDll ?? FindUiCliDll(rpgUiDir);
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_p104_glyph_{Guid.NewGuid():N}");
        try
        {
            CopyDirectory(rpgUiDir, tmpDir);
            string catPath = Path.Combine(tmpDir, "ui_catalog.json");
            string rawCat = File.ReadAllText(catPath, Encoding.UTF8);
            File.WriteAllText(catPath, rawCat.Replace("冒险者背包与装备", "冒险者背包与装备\u9FA0"), new UTF8Encoding(false));

            var (code, output) = RunDotnet(effectiveCli, $"check-project --ui-dir \"{tmpDir}\"");
            Assert(code != 0 && output.Contains("MissingGlyph", StringComparison.Ordinal) && output.Contains("9FA0", StringComparison.OrdinalIgnoreCase),
                $"P1-04: check-project must fail with MissingGlyph for U+9FA0 (exit={code}, out={output}).");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private static void TestP105ZeroAllocTextLayoutAndAlternatingScroll(string rpgUiDir)
    {
        var (doc, cat) = LoadRpg(rpgUiDir);

        // 1. Direct UiTextLayout.Layout zero-alloc check (after 50 warmup calls).
        var textOut = new UiTextLayoutResult();
        UiFontAsset font = cat.Fonts.Resolve("default");
        const string sample = "Ancient Dragonscale Greatblade / 永恒黎明远古龙鳞大剑 +9";
        for (int i = 0; i < 50; ++i)
            UiTextLayout.Layout(sample, cat.Fonts, font, 14f, 140f, UiWrapMode.Word, UiTextAlign.Left, 1.2f, "t0", textOut);
        long beforeText = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; ++i)
            UiTextLayout.Layout(sample, cat.Fonts, font, 14f, 140f, UiWrapMode.Word, UiTextAlign.Left, 1.2f, "t0", textOut);
        long textAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeText;
        Assert(textAlloc == 0, $"P1-05: 1,000 UiTextLayout.Layout calls allocated {textAlloc} B (expected 0 B).");

        // 2. Alternating +-3 row scroll over 1,000 frames (after 200 warmup) on 1,000-item templated InventoryGrid.
        var data = new UiDataContext();
        data.SetItems("inventory.items", BuildRpgItems(1000));
        using var ui = new UiInstance(doc, cat.Fonts, catalog: cat, data: data, locale: "en");
        ui.AttachViewport(1280f, 720f);
        ui.UpdateLayout();
        ui.BuildBatches();

        UiVirtualGrid grid = ui.GetVirtualCollection("InventoryGrid")!;
        const float rowStep = 3f * 80f; // 3 rows * (72 + 8)
        for (int w = 0; w < 200; ++w)
        {
            grid.SetScrollOffset((w & 1) == 0 ? rowStep : 0f);
            ui.BuildBatches();
        }
        long beforeScroll = GC.GetAllocatedBytesForCurrentThread();
        for (int f = 0; f < 1000; ++f)
        {
            grid.SetScrollOffset((f & 1) == 0 ? rowStep : 0f);
            ui.BuildBatches();
        }
        long scrollAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeScroll;
        Console.WriteLine($"  P1-05 alternating scroll 1000f alloc = {scrollAlloc} B ({scrollAlloc / 1000.0:F2} B/frame)");
        Assert(scrollAlloc == 0, $"P1-05: 1,000 alternating templated scroll frames allocated {scrollAlloc} B (expected 0 B).");
    }

    private static void TestP106ManagedInputSourceProvenanceAndColdStartFocus(string rpgUiDir)
    {
        var (doc, cat) = LoadRpg(rpgUiDir);
        var data = new UiDataContext();
        data.SetItems("inventory.items", BuildRpgItems(16));

        // 1. Default UiInputSnapshot is SimulatedReplay; NativeHost tags propagate to UiInstance.LastInputSourceKind.
        var simSnap = new UiInputSnapshot(-1f, -1f, false, true, Nav: new UiNavKeys(DownPressed: true));
        Assert(simSnap.SourceKind == UiInputSourceKind.SimulatedReplay, "P1-06: default UiInputSnapshot SourceKind must be SimulatedReplay.");

        using var uiKb = new UiInstance(doc, cat.Fonts, catalog: cat, data: data);
        uiKb.AttachViewport(1280f, 720f);
        uiKb.UpdateLayout();
        Assert(uiKb.FocusedNodeId is null, "P1-06: fresh UiInstance starts with no injected focus.");
        UiInputResult kbRes = uiKb.ProcessInput(simSnap, 1);
        Assert(kbRes.ConsumedKeyboard && uiKb.FocusedNodeId is not null && uiKb.LastInputSourceKind == UiInputSourceKind.SimulatedReplay,
            $"P1-06: cold-start keyboard nav must acquire initial focus (focused={uiKb.FocusedNodeId}).");

        var nativeSnap = new UiInputSnapshot(-1f, -1f, false, true, Nav: new UiNavKeys(RightPressed: true), SourceKind: UiInputSourceKind.NativeHost);
        uiKb.ProcessInput(nativeSnap, 2);
        Assert(uiKb.LastInputSourceKind == UiInputSourceKind.NativeHost, "P1-06: NativeHost input tag must update LastInputSourceKind.");

        // 2. Cold-start Gamepad navigation acquires initial focus without pre-injected focus.
        using var uiGp = new UiInstance(doc, cat.Fonts, catalog: cat, data: data);
        uiGp.AttachViewport(1280f, 720f);
        uiGp.UpdateLayout();
        uiGp.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Gamepad: new UiGamepadState(DpadRight: true, DeviceName: "SimPad"), SourceKind: UiInputSourceKind.SimulatedReplay), 1);
        Assert(uiGp.FocusedNodeId == "tabAll" && uiGp.ActiveInputDevice == UiInputDeviceKind.Gamepad,
            $"P1-06: cold-start gamepad nav must land on first focusable control tabAll without skipping (got {uiGp.FocusedNodeId}).");
    }

    private static void AssertNoMissingGlyphsInSubtree(UiRuntimeNode node, string context)
    {
        if (node.TextLayout.Diagnostics.Any(static d => d.Code == UiErrorCode.MissingGlyph))
        {
            string msgs = string.Join("; ", node.TextLayout.Diagnostics.Select(static d => d.Message));
            throw new InvalidOperationException($"P1-04 MissingGlyph on '{node.Id}' ({context}): {msgs}");
        }
        for (int i = 0; i < node.Children.Count; ++i)
            AssertNoMissingGlyphsInSubtree(node.Children[i], context);
    }

    private static List<UiActionEvent> DrainActions(UiInstance ui)
    {
        var list = new List<UiActionEvent>();
        while (ui.Actions.TryDequeue(out UiActionEvent ev)) list.Add(ev);
        return list;
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string file in Directory.GetFiles(src))
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), overwrite: true);
        foreach (string dir in Directory.GetDirectories(src))
            CopyDirectory(dir, Path.Combine(dst, Path.GetFileName(dir)));
    }

    private static string FindUiCliDll(string uiDir)
    {
        string? parent = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName;
        if (parent is not null)
        {
            string sibling = Path.Combine(parent, "Atlantis.Ui.Cli", "Atlantis.Ui.Cli.dll");
            if (File.Exists(sibling)) return sibling;
        }
        string repoRoot = Path.GetFullPath(Path.Combine(uiDir, "..", "..", "..", "..", ".."));
        string rel = Path.Combine(repoRoot, "build", "csharp", "Release", "Atlantis.Ui.Cli", "Atlantis.Ui.Cli.dll");
        if (File.Exists(rel)) return rel;
        string dbg = Path.Combine(repoRoot, "build", "csharp", "Debug", "Atlantis.Ui.Cli", "Atlantis.Ui.Cli.dll");
        Assert(File.Exists(dbg), $"Atlantis.Ui.Cli.dll not found next to test binary or under build/csharp.");
        return dbg;
    }

    private static (int ExitCode, string Output) RunDotnet(string dll, string arguments)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{dll}\" {arguments}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using Process p = Process.Start(psi)!;
        string stdout = p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(30000);
        return (p.ExitCode, string.IsNullOrWhiteSpace(stdout) ? stderr : stdout);
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException("M10R-B assertion failed: " + msg);
    }
}
