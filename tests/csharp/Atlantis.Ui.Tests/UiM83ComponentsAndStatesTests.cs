using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Components;
using Atlantis.Ui.Core.Controllers;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;

namespace Atlantis.Ui.Tests;

// Spec 0259 (UI-M8.3): shared ItemSlot for Inventory/Equipment, $param: substitution, 4 states, safe v1->v2 & breaking v2->v3 upgrade, undoable controller ops, T01 round-trip.
internal static class UiM83ComponentsAndStatesTests
{
    public static void Run(string fixturesDir)
    {
        string m83Dir = Path.Combine(fixturesDir, "m83_components");
        TestSerializeRoundTripAndDigest(m83Dir);
        TestSharedItemSlotStatesAndIsolation(m83Dir);
        TestSafeAndBreakingUpgradesWithUndo(m83Dir);
        TestUndoableControllerAuthoringOps(m83Dir);
        TestRoundTripT01(m83Dir);
        Console.WriteLine("PASS ui-m83-components");
    }

    private static void TestSerializeRoundTripAndDigest(string m83Dir)
    {
        string raw = File.ReadAllText(Path.Combine(m83Dir, "components", "ItemSlot_1_0_0.ui_component.json"), Encoding.UTF8);
        var (def1, d1) = UiComponentDefinition.Parse(raw);
        Assert(def1 is not null && !d1.Any(static d => d.Severity == UiDiagnosticSeverity.Error), "ItemSlot@1.0.0 must parse cleanly.");
        Assert(def1!.Parameters.Count == 4 && def1.Parameters["slotKind"].AllowedEnums?.Count == 2 && def1.Controllers.Count == 1,
            "ItemSlot@1.0.0 must parse typed params with allowedEnums and slotState controller.");

        string serialized = UiComponentResolver.SerializeComponent(def1);
        var (def2, d2) = UiComponentDefinition.Parse(serialized);
        Assert(def2 is not null && !d2.Any(static d => d.Severity == UiDiagnosticSeverity.Error), "Serialized component must re-parse cleanly.");
        Assert(string.Equals(def1.Digest, def2!.Digest, StringComparison.Ordinal) &&
               def2.Parameters.Count == 4 && def2.Controllers.Count == 1 && def2.Controllers[0].Gears.Count == 6,
            "SerializeComponent must preserve params, controllers, and canonical digest identically.");
    }

    private static void TestSharedItemSlotStatesAndIsolation(string m83Dir)
    {
        var (cat, catDiags) = UiProjectCatalog.LoadFromDirectory(m83Dir);
        Assert(cat is not null && !catDiags.Any(static d => d.Severity == UiDiagnosticSeverity.Error),
            $"m83_components catalog must load cleanly: {string.Join("; ", catDiags.Select(d => d.Message))}");

        string docPath = Path.Combine(m83Dir, "inventory_equipment_m83.ui.json");
        UiDocument doc = UiDocumentCodec.Parse(File.ReadAllText(docPath, Encoding.UTF8)).Document!;
        UiWidgetCatalog widgets = UiWidgetCatalog.Default.CloneWithExtensions();
        cat!.Components.RegisterAllInto(widgets);
        IReadOnlyList<UiDiagnostic> valDiags = UiDocumentValidator.Validate(doc, widgets, cat);
        Assert(!valDiags.Any(static d => d.Severity == UiDiagnosticSeverity.Error),
            $"inventory_equipment_m83.ui.json must validate cleanly: {string.Join("; ", valDiags.Select(d => d.Message))}");

        // Bind live runtime data driving all 4 states without duplicating the ItemSlot@1.0.0 component!
        var data = new UiDataContext();
        data.SetString("bag.slot0State", "selected");
        data.SetString("bag.slot1State", "disabled");
        data.SetString("equip.weaponState", "equipped");
        data.SetString("equip.armorState", "empty");

        using var inst = new UiInstance(doc, catalog: cat, data: data);
        inst.AttachViewport(1280, 720);
        inst.UpdateLayout();

        // 1. $param:slotLabel substituted independently per instance without touching shared template.
        Assert(inst.FindNode("invSlot0/title")!.GetEffectiveText() == "Iron Sword" &&
               inst.FindNode("invSlot1/title")!.GetEffectiveText() == "Broken Shield" &&
               inst.FindNode("equipWeapon/title")!.GetEffectiveText() == "Sunblade" &&
               inst.FindNode("equipArmor/title")!.GetEffectiveText() == "Empty Slot",
            "$param:slotLabel must resolve independently on Inventory and Equipment instances.");
        Assert(cat.Components.TryGet("ItemSlot@1.0.0", out var tpl) && tpl!.Root.FindNode("title")!.Props["text"].AsString() == "$param:slotLabel",
            "Shared ItemSlot@1.0.0 template must remain completely unmodified.");

        // 2. Verify all 4 states (selected, disabled, equipped, empty) gears: borderWidth, opacity, badge visibility/text, and disabled click blocking!
        UiRuntimeNode s0Frame = inst.FindNode("invSlot0/frame")!;
        UiRuntimeNode s0Badge = inst.FindNode("invSlot0/badge")!;
        UiRuntimeNode s1Frame = inst.FindNode("invSlot1/frame")!;
        UiRuntimeNode eqFrame = inst.FindNode("equipWeapon/frame")!;
        UiRuntimeNode eqBadge = inst.FindNode("equipWeapon/badge")!;
        UiRuntimeNode arFrame = inst.FindNode("equipArmor/frame")!;
        UiRuntimeNode arBadge = inst.FindNode("equipArmor/badge")!;

        Assert(s0Frame.RuntimeBorderWidthOverride is >= 2.9f && s0Badge.IsVisible && s0Badge.GetEffectiveText() == "SEL",
            "selected state must apply 3px highlight border and visible SEL badge.");
        Assert(s1Frame.IsDisabled && !s1Frame.IsInteractable && s1Frame.RuntimeOpacityOverride is < 0.4f,
            "disabled state must disable interactivity and dim opacity.");
        Assert(eqFrame.RuntimeBorderWidthOverride is >= 2.4f && eqBadge.IsVisible && eqBadge.GetEffectiveText() == "EQP",
            "equipped state must apply gold border and visible EQP badge.");
        Assert(!arFrame.IsDisabled && arFrame.RuntimeOpacityOverride is > 0.5f and < 0.6f && !arBadge.IsVisible,
            "empty state must dim opacity and hide badge.");

        // 3. Clicking disabled invSlot1 emits 0 actions; clicking equipped equipWeapon emits 1 slot.activate action!
        ClickCenter(inst, s1Frame, 1);
        Assert(inst.Actions.Count == 0, "Clicking disabled slot must emit 0 actions.");
        ClickCenter(inst, eqFrame, 3);
        Assert(inst.Actions.TryDequeue(out UiActionEvent ev) && ev.ActionId == "slot.activate" && ev.SourceNodeId == "equipWeapon/frame",
            "Clicking equipped slot must dispatch slot.activate.");

        // 4. Switching invSlot1 from disabled -> equipped via data binding immediately re-enables clicks without copying component!
        data.SetString("bag.slot1State", "equipped");
        inst.SyncBindings();
        inst.UpdateLayout();
        Assert(!s1Frame.IsDisabled && s1Frame.IsInteractable && inst.FindNode("invSlot1/badge")!.GetEffectiveText() == "EQP",
            "Live state switch disabled -> equipped must restore interactivity and update badge.");
        ClickCenter(inst, s1Frame, 5);
        Assert(inst.Actions.TryDequeue(out UiActionEvent ev2) && ev2.ActionId == "slot.activate" && ev2.SourceNodeId == "invSlot1/frame",
            "Re-enabled slot must respond to click.");
    }

    private static void TestSafeAndBreakingUpgradesWithUndo(string m83Dir)
    {
        var (cat, _) = UiProjectCatalog.LoadFromDirectory(m83Dir);
        string docPath = Path.Combine(m83Dir, "inventory_equipment_m83.ui.json");
        var session = new UiAuthoringSession();
        session.AttachProjectCatalog(cat!);
        var (doc, rev, openDiags) = session.OpenFile(docPath);
        Assert(doc is not null && !openDiags.Any(static d => d.Severity == UiDiagnosticSeverity.Error), "Session open must succeed.");

        // 1. Instance override edit on invSlot0 does NOT touch template or sibling equipWeapon.
        string tplDigestBefore = cat!.Components.Components["ItemSlot@1.0.0"].Digest;
        UiCommitReceipt ovRec = session.Commit(new UiCommitRequest(doc!.Id, rev, "ov-1", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "invSlot0", PartId = "title", Property = "fontSize", Value = UiPropValue.FromDouble(16) },
        }));
        Assert(ovRec.Ok && cat.Components.Components["ItemSlot@1.0.0"].Digest == tplDigestBefore,
            "Instance override must commit without touching template digest.");

        // 2. Preview safe upgrade ItemSlot@1.0.0 -> ItemSlot@2.0.0: preserves params, overrides, and overlay slot!
        UiUpgradeReport safePrev = session.PreviewComponentUpgrade(doc.Id, "invSlot0", "ItemSlot@2.0.0");
        Assert(safePrev.CanUpgrade && safePrev.Conflicts.Count == 0 &&
               safePrev.PreservedOverrides.Contains("title.fontSize") &&
               safePrev.PreservedOverrides.Contains("badge.color") &&
               safePrev.PreservedSlots!.Contains("overlay") &&
               safePrev.AddedParameters!.Contains("rarityTint") &&
               safePrev.AddedParts!.Contains("tag"),
            "Safe upgrade preview v1->v2 must report preserved overrides/slots and added params/parts.");

        // 3. Commit separate UpgradeComponent tx -> preserves overrides/slots/bindings & pins v2 digest!
        UiCommitReceipt upRec = session.Commit(new UiCommitRequest(doc.Id, ovRec.Revision, "up-v2", new[]
        {
            new UiOperation { Op = UiOpKind.UpgradeComponent, Target = "invSlot0", Component = "ItemSlot@2.0.0" },
        }));
        Assert(upRec.Ok, $"Safe upgrade v1->v2 must commit cleanly: {string.Join("; ", upRec.Diagnostics.Select(d => d.Message))}");
        session.TryRead(doc.Id, out UiDocument? afterV2, out ulong v2Rev, out _);
        UiNode inv0V2 = afterV2!.Root.FindNode("invSlot0")!;
        Assert(inv0V2.Component!.Specifier == "ItemSlot@2.0.0" &&
               inv0V2.Component.Digest == cat.Components.Components["ItemSlot@2.0.0"].Digest &&
               inv0V2.Overrides["title"]["fontSize"].AsDouble() == 16.0 &&
               inv0V2.Slots["overlay"].Count == 1 &&
               afterV2.Root.FindNode("equipWeapon")!.Component!.Specifier == "ItemSlot@1.0.0",
            "Upgrading invSlot0 to v2 must preserve overrides/slots, pin digest, and leave equipWeapon on v1.");

        // 4. Breaking upgrade ItemSlot@2.0.0 -> ItemSlot@3.0.0: lists ALL conflicts (badge removed, overlay removed, slotLabel type changed) & keeps v2!
        UiUpgradeReport breakPrev = session.PreviewComponentUpgrade(doc.Id, "invSlot0", "ItemSlot@3.0.0");
        Assert(!breakPrev.CanUpgrade &&
               breakPrev.Conflicts.Any(static d => d.Code == UiErrorCode.UpgradePartRemoved && d.PartId == "badge") &&
               breakPrev.Conflicts.Any(static d => d.Code == UiErrorCode.UpgradeSlotRemoved && d.Slot == "overlay") &&
               breakPrev.Conflicts.Any(static d => d.Code == UiErrorCode.UpgradePropTypeChanged && d.Property == "slotLabel"),
            "Breaking upgrade preview v2->v3 must report removed part, removed slot, and incompatible param type.");

        UiCommitReceipt breakRec = session.Commit(new UiCommitRequest(doc.Id, v2Rev, "up-v3-fail", new[]
        {
            new UiOperation { Op = UiOpKind.UpgradeComponent, Target = "invSlot0", Component = "ItemSlot@3.0.0" },
        }));
        Assert(!breakRec.Ok && breakRec.Revision == v2Rev, "Breaking upgrade commit must refuse atomically without advancing revision.");
        session.TryRead(doc.Id, out UiDocument? stillV2, out _, out _);
        Assert(stillV2!.Root.FindNode("invSlot0")!.Component!.Specifier == "ItemSlot@2.0.0",
            "Refused breaking upgrade must keep previous ItemSlot@2.0.0 version intact.");

        // 5. Undo UpgradeComponent reverts invSlot0 cleanly back to ItemSlot@1.0.0 while preserving the earlier title.fontSize override!
        UiCommitReceipt undoUp = session.Undo(doc.Id, v2Rev, "undo-up-v2");
        Assert(undoUp.Ok, "Undo of UpgradeComponent must succeed.");
        session.TryRead(doc.Id, out UiDocument? reverted, out _, out _);
        Assert(reverted!.Root.FindNode("invSlot0")!.Component!.Specifier == "ItemSlot@1.0.0" &&
               reverted.Root.FindNode("invSlot0")!.Overrides["title"]["fontSize"].AsDouble() == 16.0,
            "Undo of upgrade must restore ItemSlot@1.0.0 while keeping prior instance override.");
    }

    private static void TestUndoableControllerAuthoringOps(string m83Dir)
    {
        var (cat, _) = UiProjectCatalog.LoadFromDirectory(m83Dir);
        string docPath = Path.Combine(m83Dir, "inventory_equipment_m83.ui.json");
        var session = new UiAuthoringSession();
        session.AttachProjectCatalog(cat!);
        var (doc, rev, _) = session.OpenFile(docPath);

        var ctrl = new UiControllerDefinition { Name = "panelFocus", DefaultPage = "bag" };
        ctrl.Pages.AddRange(new[] { "bag", "equip" });
        var gear = new UiControllerGear { Target = "equipmentBar", Property = "opacity" };
        gear.PageValues["bag"] = UiPropValue.FromDouble(0.6);
        gear.PageValues["equip"] = UiPropValue.FromDouble(1.0);
        ctrl.Gears.Add(gear);

        UiCommitReceipt addCtrl = session.Commit(new UiCommitRequest(doc!.Id, rev, "ctrl-add", new[]
        {
            new UiOperation { Op = UiOpKind.SetController, Controller = ctrl },
        }));
        Assert(addCtrl.Ok, "SetController authoring op must commit cleanly.");
        session.TryRead(doc.Id, out UiDocument? withCtrl, out ulong r2, out _);
        Assert(withCtrl!.Controllers.Any(static c => c.Name == "panelFocus"), "Document must contain new panelFocus controller.");

        UiCommitReceipt undoCtrl = session.Undo(doc.Id, r2, "ctrl-undo");
        Assert(undoCtrl.Ok, "Undo SetController must succeed.");
        session.TryRead(doc.Id, out UiDocument? withoutCtrl, out ulong r3, out _);
        Assert(!withoutCtrl!.Controllers.Any(static c => c.Name == "panelFocus"), "Undo must remove panelFocus controller.");

        UiCommitReceipt redoCtrl = session.Redo(doc.Id, r3, "ctrl-redo");
        Assert(redoCtrl.Ok, "Redo SetController must succeed.");
        session.TryRead(doc.Id, out UiDocument? redoneCtrl, out _, out _);
        Assert(redoneCtrl!.Controllers.Any(static c => c.Name == "panelFocus"), "Redo must restore panelFocus controller.");
    }

    private static void TestRoundTripT01(string m83Dir)
    {
        string raw = File.ReadAllText(Path.Combine(m83Dir, "inventory_equipment_m83.ui.json"), Encoding.UTF8);
        UiDocument doc1 = UiDocumentCodec.Parse(raw).Document!;
        string s1 = UiDocumentCodec.Serialize(doc1);
        UiDocument doc2 = UiDocumentCodec.Parse(s1).Document!;
        string s2 = UiDocumentCodec.Serialize(doc2);
        Assert(string.Equals(s1, s2, StringComparison.Ordinal), "T01: inventory_equipment_m83.ui.json must round-trip byte-identically.");
    }

    private static void ClickCenter(UiInstance inst, UiRuntimeNode node, ulong frame)
    {
        float x = node.ScreenRect.X + node.ScreenRect.Width * 0.5f;
        float y = node.ScreenRect.Y + node.ScreenRect.Height * 0.5f;
        inst.ProcessInput(new UiInputSnapshot(x, y, LeftDown: true, WindowFocused: true), frame);
        inst.ProcessInput(new UiInputSnapshot(x, y, LeftDown: false, WindowFocused: true), frame + 1);
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException(msg);
    }
}
