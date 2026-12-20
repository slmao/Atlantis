using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;

namespace Atlantis.Ui.Tests;

// Spec 0260 (UI-M8.4): Window, Popup, Modal, Tooltip z-layering, occlusion, focus trapping, restoration, and click-through.
internal static class UiM84OverlaysAndFocusTests
{
    public static void Run(string fixturesDir)
    {
        TestItemDetailModalBlockingAndFocusRestore(fixturesDir);
        TestNestedPopupsModalsAndOutOfOrderClose(fixturesDir);
        TestRapidToggleAndMidPressMidTouchZeroLeaks(fixturesDir);
        TestTooltipClickThroughAndViewportClamping(fixturesDir);
        TestZLayerPaintOrderWindowOcclusionAndRoundTrip(fixturesDir);
        Console.WriteLine("PASS: ui-m84-overlays");
    }

    private static (UiDocument Doc, UiProjectCatalog Cat) LoadFixture(string fixturesDir)
    {
        string dir = Path.Combine(fixturesDir, "m84_overlays");
        var (cat, catDiags) = UiProjectCatalog.LoadFromDirectory(dir);
        Assert(cat is not null && !catDiags.Any(static d => d.Severity == UiDiagnosticSeverity.Error), "m84_overlays catalog must load cleanly.");
        string raw = File.ReadAllText(Path.Combine(dir, "item_detail_modal_m84.ui.json"));
        var parsed = UiDocumentCodec.Parse(raw);
        Assert(parsed.Document is not null && parsed.Diagnostics.Count == 0, "item_detail_modal_m84.ui.json must parse cleanly.");
        IReadOnlyList<UiDiagnostic> diags = UiDocumentValidator.Validate(parsed.Document!, UiWidgetCatalog.Default, cat);
        Assert(!diags.Any(static d => d.Severity == UiDiagnosticSeverity.Error), $"Fixture validation errors: {string.Join("; ", diags)}");
        return (parsed.Document!, cat!);
    }

    private static void TestItemDetailModalBlockingAndFocusRestore(string fixturesDir)
    {
        var (doc, cat) = LoadFixture(fixturesDir);
        var data = new UiDataContext();
        data.SetBool("dialog.confirmOpen", false);
        data.SetString("tooltip.text", "Iron Sword · +5 DMG");
        using var ui = new UiInstance(doc, catalog: cat, data: data);
        ui.AttachViewport(1280f, 720f);
        ui.UpdateLayout();

        // Focus originating item sword, open confirm modal from item detail.
        Assert(ui.SetFocus("btn_item_sword") && ui.FocusedNodeId == "btn_item_sword", "Originating item must be focused.");
        Assert(ui.OpenOverlay("dlg_confirm_destroy") && ui.IsOverlayOpen("dlg_confirm_destroy"), "Confirm modal must open.");
        Assert(ui.FocusedNodeId == "btn_confirm_yes", $"Modal must trap focus inside itself (got {ui.FocusedNodeId}).");
        Assert(ui.ActiveFocusScopeRootId == "dlg_confirm_destroy", "Active focus scope must be dlg_confirm_destroy.");
        ui.Actions.Clear();

        // Clicking, hovering, wheel-scrolling, and touching background nodes must ALL be blocked!
        UiRuntimeNode bgBtn = ui.FindNode("btn_bg_action")!;
        UiRuntimeNode bgScroll = ui.FindNode("bg_scroll")!;
        float bx = bgBtn.ScreenRect.X + 20f, by = bgBtn.ScreenRect.Y + 20f;
        UiInputResult bgDown = ui.ProcessInput(new UiInputSnapshot(bx, by, true, true), 1);
        UiInputResult bgUp = ui.ProcessInput(new UiInputSnapshot(bx, by, false, true), 2);
        Assert(bgDown.ConsumedPointer && bgDown.HitNodeId is null && !bgBtn.IsHovered && !bgBtn.IsPressed, "Modal scrim must block background hover & press.");
        Assert(ui.Actions.Count == 0, "Clicking background while modal is open must emit zero actions.");
        Assert(ui.HitTestInteractive(bx, by) is null, "HitTestInteractive must not reach background behind open modal.");

        float sx = bgScroll.ScreenRect.X + 20f, sy = bgScroll.ScreenRect.Y + 20f;
        _ = ui.ProcessInput(new UiInputSnapshot(sx, sy, false, true, WheelDeltaY: -3f), 3);
        Assert(MathF.Abs(bgScroll.ScrollOffsetY) < 0.01f, "Background scroll must remain blocked behind modal.");

        var bgTouch = new[] { new UiTouchSample(1, UiTouchPhase.Began, bx, by), new UiTouchSample(1, UiTouchPhase.Ended, bx, by) };
        _ = ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Touches: bgTouch), 4);
        Assert(ui.Actions.Count == 0 && ui.ActiveTouchCaptureCount == 0, "Background touch must be blocked with zero lingering captures.");

        // Tab & Shift+Tab wrap strictly inside dlg_confirm_destroy (cannot escape to background!).
        Assert(!ui.SetFocus("btn_item_shield"), "Direct focus attempt outside active modal must be refused.");
        _ = ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, new UiNavKeys(TabPressed: true)), 5);
        Assert(ui.FocusedNodeId == "btn_confirm_cancel", "Tab moves to btn_confirm_cancel.");
        _ = ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, new UiNavKeys(TabPressed: true)), 6);
        Assert(ui.FocusedNodeId == "btn_confirm_yes", "Tab wraps strictly within modal.");
        _ = ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, new UiNavKeys(TabPressed: true, ShiftPressed: true)), 7);
        Assert(ui.FocusedNodeId == "btn_confirm_cancel", "Shift+Tab wraps backward within modal.");

        // Escape cancels modal and restores focus cleanly to originating item btn_item_sword!
        UiInputResult escRes = ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, new UiNavKeys(CancelPressed: true)), 8);
        Assert(escRes.ConsumedKeyboard && !ui.IsOverlayOpen("dlg_confirm_destroy"), "Escape must dismiss confirm modal.");
        Assert(ui.FocusedNodeId == "btn_item_sword", $"Cancel must restore focus to originating item btn_item_sword (got {ui.FocusedNodeId}).");
        Assert(ui.ActiveOverlayCount == 0 && ui.HoveredNodeId is null && ui.PressedNodeId is null && ui.ActiveTouchCaptureCount == 0,
            "Zero lingering overlay/hover/press/touch state after modal cancel.");

        bool sawCancel = false, sawClose = false;
        while (ui.Actions.TryDequeue(out UiActionEvent ev))
        {
            if (ev.ActionId == "dialog.cancelled") sawCancel = true;
            if (ev.ActionId == "dialog.closed") sawClose = true;
        }
        Assert(sawCancel && sawClose, "Modal Escape dismiss must emit cancel and close events.");

        // Verify data-binding open/close parity: setting dialog.confirmOpen true -> false also traps & restores focus!
        data.SetBool("dialog.confirmOpen", true);
        ui.UpdateLayout();
        Assert(ui.IsOverlayOpen("dlg_confirm_destroy") && ui.FocusedNodeId == "btn_confirm_yes", "Binding open=true must enter modal scope.");
        data.SetBool("dialog.confirmOpen", false);
        ui.UpdateLayout();
        Assert(!ui.IsOverlayOpen("dlg_confirm_destroy") && ui.FocusedNodeId == "btn_item_sword", "Binding open=false must restore focus to btn_item_sword.");
    }

    private static void TestNestedPopupsModalsAndOutOfOrderClose(string fixturesDir)
    {
        var (doc, cat) = LoadFixture(fixturesDir);
        using var ui = new UiInstance(doc, catalog: cat);
        ui.AttachViewport(1280f, 720f);
        ui.UpdateLayout();

        // Window -> Popup -> Modal 1 -> Nested Modal 2 LIFO restoration chain.
        Assert(ui.SetFocus("btn_open_popup"), "Focus btn_open_popup inside Window.");
        Assert(ui.OpenOverlay("pop_item_actions") && ui.FocusedNodeId == "btn_pop_compare", "Popup opens & traps focus.");
        _ = ui.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, new UiNavKeys(TabPressed: true)), 1);
        Assert(ui.FocusedNodeId == "btn_pop_destroy", "Focus moved to btn_pop_destroy inside Popup.");

        Assert(ui.OpenOverlay("dlg_confirm_destroy") && ui.FocusedNodeId == "btn_confirm_yes", "Modal 1 opens above Popup.");
        Assert(ui.OpenOverlay("dlg_final_warning") && ui.FocusedNodeId == "btn_final_ok", "Nested Modal 2 opens above Modal 1.");
        Assert(ui.ActiveOverlayCount == 3, "Stack holds Popup + Modal 1 + Modal 2.");

        // Modal 2 has dismissOnBackdrop=true: clicking backdrop closes ONLY Modal 2 and restores focus to Modal 1!
        _ = ui.ProcessInput(new UiInputSnapshot(10f, 10f, true, true), 2);
        _ = ui.ProcessInput(new UiInputSnapshot(10f, 10f, false, true), 3);
        Assert(!ui.IsOverlayOpen("dlg_final_warning") && ui.IsOverlayOpen("dlg_confirm_destroy"), "Backdrop click dismisses only topmost Modal 2.");
        Assert(ui.FocusedNodeId == "btn_confirm_yes", $"Closing Modal 2 restores focus to Modal 1 (got {ui.FocusedNodeId}).");

        // Click Modal 1 close button -> restores focus to btn_pop_destroy inside Popup!
        UiRuntimeNode modal1 = ui.FindNode("dlg_confirm_destroy")!;
        Assert(!modal1.CloseButtonScreenRect.IsEmpty, "Closable modal must compute CloseButtonScreenRect.");
        float cx = modal1.CloseButtonScreenRect.X + 4f, cy = modal1.CloseButtonScreenRect.Y + 4f;
        _ = ui.ProcessInput(new UiInputSnapshot(cx, cy, true, true), 4);
        _ = ui.ProcessInput(new UiInputSnapshot(cx, cy, false, true), 5);
        Assert(!ui.IsOverlayOpen("dlg_confirm_destroy") && ui.IsOverlayOpen("pop_item_actions"), "Modal 1 close button closes Modal 1.");
        Assert(ui.FocusedNodeId == "btn_pop_destroy", $"Closing Modal 1 restores focus to Popup button (got {ui.FocusedNodeId}).");

        // Click outside Popup -> dismissOnOutsideClick closes Popup and restores focus to btn_open_popup!
        _ = ui.ProcessInput(new UiInputSnapshot(1200f, 680f, true, true), 6);
        _ = ui.ProcessInput(new UiInputSnapshot(1200f, 680f, false, true), 7);
        Assert(!ui.IsOverlayOpen("pop_item_actions") && ui.ActiveOverlayCount == 0, "Outside click dismisses Popup.");
        Assert(ui.FocusedNodeId == "btn_open_popup", $"Popup dismiss restores focus to btn_open_popup (got {ui.FocusedNodeId}).");

        // Fallback when originating button becomes disabled before modal closes!
        Assert(ui.SetFocus("btn_item_shield"), "Focus btn_item_shield.");
        Assert(ui.OpenOverlay("dlg_confirm_destroy"), "Open modal from btn_item_shield.");
        ui.SetDisabled("btn_item_shield", true);
        Assert(ui.CloseOverlay("dlg_confirm_destroy", cancelled: true), "Close modal after originating node disabled.");
        Assert(ui.FocusedNodeId is not null && ui.FocusedNodeId != "btn_item_shield",
            $"Fallback focus must not return to disabled node (got {ui.FocusedNodeId}).");
    }

    private static void TestRapidToggleAndMidPressMidTouchZeroLeaks(string fixturesDir)
    {
        var (doc, cat) = LoadFixture(fixturesDir);
        using var ui = new UiInstance(doc, catalog: cat);
        ui.AttachViewport(1280f, 720f);
        ui.UpdateLayout();

        // Start mouse press and multi-touch press on background buttons, then open modal mid-press!
        UiRuntimeNode sword = ui.FindNode("btn_item_sword")!;
        UiRuntimeNode shield = ui.FindNode("btn_item_shield")!;
        float sx = sword.ScreenRect.X + 10f, sy = sword.ScreenRect.Y + 10f;
        float shx = shield.ScreenRect.X + 10f, shy = shield.ScreenRect.Y + 10f;

        _ = ui.ProcessInput(new UiInputSnapshot(sx, sy, LeftDown: true, WindowFocused: true,
            Touches: new[] { new UiTouchSample(42, UiTouchPhase.Began, shx, shy) }), 1);
        Assert(sword.IsPressed && shield.IsPressed && ui.ActiveTouchCaptureCount == 1, "Pre-modal press & touch active.");

        // Opening modal mid-press must immediately purge press/hover/touch captures without synthesizing a fresh click!
        Assert(ui.OpenOverlay("dlg_confirm_destroy"), "Open modal mid-press.");
        Assert(!sword.IsPressed && !sword.IsHovered && !shield.IsPressed && ui.ActiveTouchCaptureCount == 0 && ui.PressedNodeId is null,
            "Opening modal mid-press must immediately purge all captures.");

        // Next frame still holding LeftDown=true and releasing later must emit ZERO phantom clicks!
        ui.Actions.Clear();
        _ = ui.ProcessInput(new UiInputSnapshot(sx, sy, LeftDown: true, WindowFocused: true), 2);
        _ = ui.ProcessInput(new UiInputSnapshot(sx, sy, LeftDown: false, WindowFocused: true,
            Touches: new[] { new UiTouchSample(42, UiTouchPhase.Ended, shx, shy) }), 3);
        Assert(ui.Actions.Count == 0, "Releasing pre-modal held pointer/touch must not trigger phantom actions.");
        Assert(ui.CloseOverlay("dlg_confirm_destroy", cancelled: true), "Close modal.");

        // 50x rapid repeated open/close cycles across Popup + Modal + nested Modal -> zero lingering focus or captures!
        Assert(ui.SetFocus("btn_item_sword"), "Set baseline focus to btn_item_sword.");
        for (int i = 0; i < 50; ++i)
        {
            Assert(ui.OpenOverlay("pop_item_actions"), "Rapid open popup.");
            Assert(ui.OpenOverlay("dlg_confirm_destroy"), "Rapid open modal 1.");
            Assert(ui.OpenOverlay("dlg_final_warning"), "Rapid open modal 2.");
            if ((i & 1) == 0)
            {
                Assert(ui.CloseTopOverlay(cancelled: true), "Rapid close top 1.");
                Assert(ui.CloseTopOverlay(cancelled: true), "Rapid close top 2.");
                Assert(ui.CloseTopOverlay(cancelled: true), "Rapid close top 3.");
            }
            else
            {
                // Out-of-order close: close bottom Popup, then Modal 2, then Modal 1.
                Assert(ui.CloseOverlay("pop_item_actions", cancelled: true), "Out-of-order close popup.");
                Assert(ui.CloseOverlay("dlg_final_warning", cancelled: true), "Out-of-order close modal 2.");
                Assert(ui.CloseOverlay("dlg_confirm_destroy", cancelled: true), "Out-of-order close modal 1.");
            }
        }

        Assert(ui.ActiveOverlayCount == 0, "50x rapid toggle must leave empty overlay stack.");
        Assert(ui.FocusedNodeId == "btn_item_sword", $"50x rapid toggle must restore btn_item_sword (got {ui.FocusedNodeId}).");
        Assert(ui.HoveredNodeId is null && ui.PressedNodeId is null && ui.ActiveTouchCaptureCount == 0,
            "50x rapid toggle must leave zero lingering hover/press/touch captures.");
        AssertNoLingeringFlagsOnHiddenNodes(ui.Root);
    }

    private static void TestTooltipClickThroughAndViewportClamping(string fixturesDir)
    {
        var (doc, cat) = LoadFixture(fixturesDir);
        using var ui = new UiInstance(doc, catalog: cat);
        ui.AttachViewport(1280f, 720f);
        ui.UpdateLayout();

        UiRuntimeNode tip = ui.FindNode("tip_item_hint")!;
        UiRuntimeNode sword = ui.FindNode("btn_item_sword")!;
        Assert(tip.IsVisible && tip.IsTooltipSubtree && !tip.IsInteractable && !tip.IsFocusable,
            "Tooltip must be visible, non-interactable, and non-focusable.");
        Assert(tip.ScreenRect.Contains(sword.ScreenRect.X + sword.ScreenRect.Width * 0.5f, sword.ScreenRect.Y + sword.ScreenRect.Height * 0.5f),
            "Anchored Tooltip overlaps btn_item_sword center.");

        // Clicking directly through the visible Tooltip MUST hit btn_item_sword and fire item.selectSword!
        float tx = sword.ScreenRect.X + sword.ScreenRect.Width * 0.5f;
        float ty = sword.ScreenRect.Y + sword.ScreenRect.Height * 0.5f;
        Assert(ui.HitTestInteractive(tx, ty)?.Id == "btn_item_sword", "HitTestInteractive must pass straight through Tooltip to btn_item_sword.");
        ui.Actions.Clear();
        UiInputResult down = ui.ProcessInput(new UiInputSnapshot(tx, ty, true, true), 1);
        UiInputResult up = ui.ProcessInput(new UiInputSnapshot(tx, ty, false, true), 2);
        Assert(down.HitNodeId == "btn_item_sword" && up.ConsumedPointer, "Click through Tooltip must reach underlying button.");
        Assert(ui.Actions.TryDequeue(out UiActionEvent ev) && ev.ActionId == "item.selectSword",
            "Clicking under Tooltip must trigger underlying button action.");

        // Dynamic ShowTooltip / HideTooltip never steals focus and clamps inside canvas bounds even at edges!
        Assert(ui.FocusedNodeId == "btn_item_sword", "Focus remains on btn_item_sword.");
        Assert(ui.ShowTooltip("tip_item_hint", "btn_item_shield", "Updated Shield Tip"), "ShowTooltip updates anchor & text.");
        ui.UpdateLayout();
        Assert(tip.CanvasRect.X >= 0f && tip.CanvasRect.Y >= 0f && tip.CanvasRect.Right <= 1280f && tip.CanvasRect.Bottom <= 720f,
            "Anchored Tooltip must stay clamped within canvas bounds.");
        Assert(ui.FocusedNodeId == "btn_item_sword", "ShowTooltip must never steal focus.");
        Assert(ui.HideTooltip("tip_item_hint"), "HideTooltip hides cleanly.");
        ui.UpdateLayout();
        Assert(!tip.IsVisible && ui.FocusedNodeId == "btn_item_sword", "HideTooltip hides without altering focus.");
    }

    private static void TestZLayerPaintOrderWindowOcclusionAndRoundTrip(string fixturesDir)
    {
        // Author a Modal BEFORE a Window BEFORE a Base Button in JSON, plus a Tooltip with interactable=true (warning, still click-through!).
        const string json = """
        {
          "schema":"atlantis.ui/1",
          "id":"layer-order-test",
          "canvas":{"reference":[1280,720],"fit":"contain","respectSafeArea":false},
          "root":{
            "id":"root","type":"Panel","props":{"anchor":"stretch"},
            "children":[
              {"id":"tip_top","type":"Tooltip","props":{"anchor":"topLeft","inset":[100,100],"size":[200,60],"text":"Always Top","interactable":true}},
              {"id":"win_mid","type":"Window","props":{"anchor":"topLeft","inset":[80,80],"size":[300,200],"title":"Window","blockBehind":true},"children":[
                {"id":"btn_in_win","type":"Button","props":{"anchor":"topLeft","inset":[10,10],"size":[120,36],"label":"WinBtn"}}
              ]},
              {"id":"btn_base_behind","type":"Button","props":{"anchor":"topLeft","inset":[220,140],"size":[120,40],"label":"BaseBehind"},"events":{"click":{"action":"base.click"}}}
            ]
          }
        }
        """;
        UiDocument doc = UiDocumentCodec.Parse(json).Document!;
        IReadOnlyList<UiDiagnostic> valDiags = UiDocumentValidator.Validate(doc, UiWidgetCatalog.Default);
        Assert(valDiags.Any(d => d.NodeId == "tip_top" && d.Property == "interactable" && d.Severity == UiDiagnosticSeverity.Warning),
            "Validator must warn when Tooltip sets interactable=true.");

        using var ui = new UiInstance(doc);
        ui.AttachViewport(1280f, 720f);
        ui.UpdateLayout();

        // Even though btn_base_behind is AFTER win_mid in JSON, Window (layer 1) is ABOVE Base (layer 0) and blocks clicks within its body!
        UiRuntimeNode baseBtn = ui.FindNode("btn_base_behind")!;
        float bx = baseBtn.ScreenRect.X + 10f, by = baseBtn.ScreenRect.Y + 10f;
        Assert(ui.HitTestInteractive(bx, by) is null, "Window (layer 1) must occlude Base button (layer 0) regardless of tree order.");
        _ = ui.ProcessInput(new UiInputSnapshot(bx, by, true, true), 1);
        _ = ui.ProcessInput(new UiInputSnapshot(bx, by, false, true), 2);
        Assert(ui.Actions.Count == 0, "Clicking Window empty body must not pass through to occluded Base button.");

        // Tooltip (layer 4) paints LAST in UiBatchFrame (after Window & Base)!
        UiBatchFrame frame = ui.BuildBatches();
        Assert(frame.VertexCount > 0, "Layered batch build must emit geometry.");
        // Last drawn solid quad before/including tooltip sits inside tip_top's screen bounds.
        UiRuntimeNode tip = ui.FindNode("tip_top")!;
        bool lastInsideTip = false;
        if (frame.VertexCount >= 4)
        {
            UiBatchVertex v0 = frame.Vertices[frame.VertexCount - 4];
            lastInsideTip = tip.ScreenRect.Contains(v0.X + 1f, v0.Y + 1f);
        }
        Assert(lastInsideTip, "Tooltip (layer 4) must paint strictly last above Window and Base.");

        // T01 byte-identical round-trip on item_detail_modal_m84.ui.json!
        var (m84Doc, _) = LoadFixture(fixturesDir);
        string s1 = UiDocumentCodec.Serialize(m84Doc);
        UiDocument reparsed = UiDocumentCodec.Parse(s1).Document!;
        string s2 = UiDocumentCodec.Serialize(reparsed);
        Assert(string.Equals(s1, s2, StringComparison.Ordinal), "M8.4 overlay document must round-trip byte-identically (T01).");
    }

    private static void AssertNoLingeringFlagsOnHiddenNodes(UiRuntimeNode node)
    {
        if (!node.IsVisible)
            Assert(!node.IsFocused && !node.IsHovered && !node.IsPressed, $"Hidden node '{node.Id}' retained stale interaction flag.");
        for (int i = 0; i < node.Children.Count; ++i)
            AssertNoLingeringFlagsOnHiddenNodes(node.Children[i]);
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException("M8.4 assertion failed: " + msg);
    }
}
