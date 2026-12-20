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

// Spec 0254 (UI-M7.2): regressions covering 72-P0-01/02/04 and 72-P1-02/03/04/05.
internal static class UiM72HardeningTests
{
    public static void Run(string repoRoot)
    {
        Test72P001SessionMultiDocIsolationAndExternalChange();
        Test72P002PolicyDocumentProjectAndOpEnforcement();
        Test72P004Exact2DOcclusionDetection();
        Test72P102StaticLocalizedWithDataBinding();
        Test72P103VirtualListConsecutiveFocusAndShrink();
        Test72P104VirtualListSameIndexKeySwapCancelsCapture();
        Test72P105AutoRepairNewlyInsertedTextAndExposedParts();
        Console.WriteLine("PASS ui-m72-hardening");
    }

    private static void Test72P001SessionMultiDocIsolationAndExternalChange()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_m72_p001_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string aPath = Path.Combine(tmpDir, "screen_a.ui.json");
            string bPath = Path.Combine(tmpDir, "screen_b.ui.json");
            File.WriteAllText(aPath, """{"schema":"atlantis.ui/1","id":"screen-a","canvas":{"reference":[1280,720],"fit":"contain","respectSafeArea":false},"root":{"id":"root","type":"Panel"}}""", new UTF8Encoding(false));
            File.WriteAllText(bPath, """{"schema":"atlantis.ui/1","id":"screen-b","canvas":{"reference":[1280,720],"fit":"contain","respectSafeArea":false},"root":{"id":"root","type":"Panel"}}""", new UTF8Encoding(false));

            var session = new UiAuthoringSession();
            var (docA, revA, reusedA, _) = session.OpenOrActivateFile(aPath);
            TestAssert.True(docA is not null && revA == 1 && !reusedA, "72-P0-01: first open loads screen-a at r1");

            UiCommitReceipt r2 = session.Commit(new UiCommitRequest("screen-a", 1, "edit-a", new[]
            {
                new UiOperation { Op = UiOpKind.Insert, Parent = "root", NodeType = "Text", Ref = "$t" },
            }, UiActorKind.Human, "Add title"));
            TestAssert.True(r2.Ok && r2.Revision == 2, "72-P0-01: screen-a advances to r2");

            var (docB, revB, reusedB, _) = session.OpenOrActivateFile(bPath);
            TestAssert.True(docB is not null && revB == 1 && !reusedB, "72-P0-01: opening screen-b succeeds at r1");

            // Re-activating screen-a must reuse live r2 draft and history instead of reloading disk.
            var (docA2, revA2, reusedA2, _) = session.OpenOrActivateFile(aPath);
            TestAssert.True(docA2 is not null && reusedA2 && revA2 == 2 && docA2.Root.Children.Count == 1 && session.GetHistory("screen-a").Count == 1,
                "72-P0-01: OpenOrActivateFile reuses in-memory r2 draft and history");

            // External disk modification is detected cleanly without clobbering draft.
            TestAssert.True(!session.HasExternalDiskChange("screen-a", out _), "72-P0-01: unmodified file reports no external disk change");
            File.WriteAllText(aPath, """{"schema":"atlantis.ui/1","id":"screen-a","canvas":{"reference":[1920,1080],"fit":"contain","respectSafeArea":false},"root":{"id":"root","type":"Panel"}}""", new UTF8Encoding(false));
            TestAssert.True(session.HasExternalDiskChange("screen-a", out string? sha) && !string.IsNullOrEmpty(sha),
                "72-P0-01: external disk modification detected via SHA comparison");

            // Repeated NextUniqueDocumentId allocates unique IDs without clobbering open docs.
            string id1 = session.NextUniqueDocumentId("untitled-ui");
            session.NewDocument(id1);
            string id2 = session.NextUniqueDocumentId("untitled-ui");
            session.NewDocument(id2);
            TestAssert.True(id1 == "untitled-ui" && id2 == "untitled-ui-2", "72-P0-01: NextUniqueDocumentId allocates unique IDs");
            TestAssert.True(session.CloseDocument(id2) && !session.TryRead(id2, out _, out _, out _), "72-P0-01: CloseDocument removes closed draft");

            // Controller add/remove mutates session cleanly.
            var ctrl = new UiControllerDefinition { Name = "saveState", DefaultPage = "noSave" };
            ctrl.Pages.AddRange(new[] { "noSave", "hasSave" });
            TestAssert.True(session.SetControllerDefinition("screen-a", ctrl, out ulong r3) && r3 == 3, "72-P0-01/ScenA: SetControllerDefinition updates revision");
            TestAssert.True(session.RemoveController("screen-a", "saveState", out ulong r4) && r4 == 4, "72-P0-01/ScenA: RemoveController updates revision");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void Test72P002PolicyDocumentProjectAndOpEnforcement()
    {
        var session = new UiAuthoringSession
        {
            ProjectRoot = @"D:\ProjectA",
            Policy = new UiSessionPolicy(
                AllowAiDraftWrites: true,
                AllowAiDiskSave: false,
                AuthorizedProjectRoot: @"D:\ProjectA",
                AuthorizedDocumentId: "doc-a",
                AllowedOperations: new HashSet<UiOpKind> { UiOpKind.SetProperty }),
        };
        session.NewDocument("doc-a");
        session.NewDocument("doc-b");

        // Allowed op on authorized doc succeeds.
        UiCommitReceipt okA = session.Commit(new UiCommitRequest("doc-a", 1, "ok-a", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "root", Property = "opacity", Value = UiPropValue.FromDouble(0.8) },
        }, UiActorKind.Ai));
        TestAssert.True(okA.Ok && okA.Revision == 2, "72-P0-02: allowed SetProperty on authorized doc-a commits");

        // Disallowed op kind (Insert) on authorized doc is refused.
        UiCommitReceipt badOp = session.Commit(new UiCommitRequest("doc-a", 2, "bad-op", new[]
        {
            new UiOperation { Op = UiOpKind.Insert, Parent = "root", NodeType = "Text", Ref = "$t" },
        }, UiActorKind.Ai));
        TestAssert.True(!badOp.Ok && badOp.Diagnostics.Any(d => d.Code == UiErrorCode.AuthorizationRequired),
            "72-P0-02: disallowed operation kind refused with AuthorizationRequired");

        // Switching/targeting another document doc-b must NOT inherit doc-a authorization!
        UiCommitReceipt badDoc = session.Commit(new UiCommitRequest("doc-b", 1, "bad-doc", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "root", Property = "opacity", Value = UiPropValue.FromDouble(0.5) },
        }, UiActorKind.Ai));
        TestAssert.True(!badDoc.Ok && badDoc.Diagnostics.Any(d => d.Code == UiErrorCode.AuthorizationRequired),
            "72-P0-02: AI write targeting unauthorized doc-b refused");

        UiAutoRepairResult badRepair = UiAutoRepairEngine.ValidateAndRepair(
            session,
            new UiCommitRequest("doc-b", 1, "bad-rep-b", Array.Empty<UiOperation>(), UiActorKind.Ai),
            new UiEditGrant(AutoCommit: true));
        TestAssert.True(!badRepair.Ok && !badRepair.Committed && badRepair.Diagnostics.Any(d => d.Code == UiErrorCode.AuthorizationRequired),
            "72-P0-02: ValidateAndRepair refuses unauthorized doc-b");

        // Changing ProjectRoot invalidates prior project grant.
        session.ProjectRoot = @"D:\ProjectB";
        UiCommitReceipt badProj = session.Commit(new UiCommitRequest("doc-a", 2, "bad-proj", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "root", Property = "opacity", Value = UiPropValue.FromDouble(0.7) },
        }, UiActorKind.Ai));
        TestAssert.True(!badProj.Ok && badProj.Diagnostics.Any(d => d.Code == UiErrorCode.AuthorizationRequired),
            "72-P0-02: ProjectRoot mismatch invalidates prior AI authorization");
    }

    private static void Test72P004Exact2DOcclusionDetection()
    {
        var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: false));
        session.OpenJson("""
        {
          "schema": "atlantis.ui/1", "id": "occ-72",
          "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": false },
          "root": {
            "id": "root", "type": "Panel", "props": { "anchor": "stretch" },
            "children": [
              { "id": "pause", "type": "Button", "props": { "anchor": "topRight", "inset": [18, 18], "size": [104, 38], "label": "PAUSE" }, "events": { "click": { "action": "game.pause" } } }
            ]
          }
        }
        """);
        TestAssert.True(session.Commit(new UiCommitRequest("occ-72", 1, "lk-pause", new[]
        {
            new UiOperation { Op = UiOpKind.SetLock, Target = "pause", LockScope = UiLockScope.Subtree, Locked = true },
        }, UiActorKind.Human)).Ok, "72-P0-04: locked pause button");

        // Exact M7.2 audit repro: 26x38 interactive strip at topRight [72,18] misses pause's center & all 4 corners yet intercepts an interior strip!
        var stripOps = new[]
        {
            new UiOperation
            {
                Op = UiOpKind.Insert, Parent = "root", NodeType = "Button", Ref = "$strip",
                Props = new Dictionary<string, UiPropValue>
                {
                    ["anchor"] = UiPropValue.FromString("topRight"),
                    ["inset"] = UiPropValue.FromVec2(72, 18),
                    ["size"] = UiPropValue.FromVec2(26, 38),
                    ["label"] = UiPropValue.FromString("X"),
                },
            },
        };
        var stripReq = new UiCommitRequest("occ-72", 2, "occ-strip", stripOps, UiActorKind.Ai);

        UiPreviewDiffResult prev = UiPreviewDiffEngine.PreviewTransaction(session, stripReq);
        TestAssert.True(!prev.Ok && prev.Diagnostics.Any(d => d.Code == UiErrorCode.LockedTarget),
            "72-P0-04: PreviewTransaction detects narrow 26x38 strip occlusion over locked pause");

        UiCommitReceipt commit = session.Commit(stripReq);
        TestAssert.True(!commit.Ok && commit.Diagnostics.Any(d => d.Code == UiErrorCode.LockedTarget),
            "72-P0-04: Commit refuses narrow 26x38 strip occlusion over locked pause");

        UiAutoRepairResult rep = UiAutoRepairEngine.ValidateAndRepair(session, stripReq, new UiEditGrant(AutoCommit: true));
        TestAssert.True(!rep.Ok && !rep.Committed && rep.Diagnostics.Any(d => d.Code == UiErrorCode.LockedTarget),
            "72-P0-04: ValidateAndRepair refuses narrow 26x38 strip occlusion");

        // Transparent interactive cover (alpha=0, interactable=true) MUST also be refused!
        var transparentStripReq = new UiCommitRequest("occ-72", 2, "occ-trans", new[]
        {
            new UiOperation
            {
                Op = UiOpKind.Insert, Parent = "root", NodeType = "Panel", Ref = "$tstrip",
                Props = new Dictionary<string, UiPropValue>
                {
                    ["anchor"] = UiPropValue.FromString("topRight"),
                    ["inset"] = UiPropValue.FromVec2(72, 18),
                    ["size"] = UiPropValue.FromVec2(26, 38),
                    ["interactable"] = UiPropValue.FromBool(true),
                    ["backgroundColor"] = UiPropValue.FromVec4(0, 0, 0, 0),
                },
            },
        }, UiActorKind.Ai);
        UiCommitReceipt transRes = session.Commit(transparentStripReq);
        TestAssert.True(!transRes.Ok && transRes.Diagnostics.Any(d => d.Code == UiErrorCode.LockedTarget),
            "72-P0-04: transparent interactable strip over locked pause refused");

        // Non-interactive visual decoration (interactable=false) over locked pause MUST be allowed!
        UiCommitReceipt decoRes = session.Commit(new UiCommitRequest("occ-72", 2, "ok-deco", new[]
        {
            new UiOperation
            {
                Op = UiOpKind.Insert, Parent = "root", NodeType = "Panel", Ref = "$deco",
                Props = new Dictionary<string, UiPropValue>
                {
                    ["anchor"] = UiPropValue.FromString("topRight"),
                    ["inset"] = UiPropValue.FromVec2(72, 18),
                    ["size"] = UiPropValue.FromVec2(26, 38),
                    ["interactable"] = UiPropValue.FromBool(false),
                },
            },
        }, UiActorKind.Ai));
        TestAssert.True(decoRes.Ok && decoRes.Revision == 3, "72-P0-04: non-interactive decoration over locked pause allowed");
    }

    private static void Test72P102StaticLocalizedWithDataBinding()
    {
        var (cat, diags) = UiProjectCatalog.Parse("""
        {
          "schema": "atlantis.ui_catalog/1",
          "dataPorts": [ { "name": "save.exists", "kind": "bool" } ],
          "actions": [ { "name": "menu.continue" } ],
          "localization": {
            "en": { "ruins.continue": "CONTINUE", "ruins.hint": "READY" },
            "zh-CN": { "ruins.continue": "继续存档", "ruins.hint": "就绪" }
          }
        }
        """);
        TestAssert.True(cat is not null && diags.Count == 0, "72-P1-02: test catalog parsed");

        UiDocument doc = UiDocumentCodec.Parse("""
        {
          "schema": "atlantis.ui/1", "id": "loc-bind",
          "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": false },
          "root": {
            "id": "root", "type": "Panel", "props": { "anchor": "stretch" },
            "children": [
              {
                "id": "continueBtn", "type": "Button",
                "props": { "anchor": "topLeft", "inset": [40, 40], "size": [220, 48], "labelKey": "ruins.continue" },
                "bindings": { "disabled": "save.exists" },
                "events": { "click": { "action": "menu.continue" } }
              },
              {
                "id": "hintTxt", "type": "Text",
                "props": { "anchor": "topLeft", "inset": [40, 110], "size": [220, 28], "textKey": "ruins.hint" },
                "bindings": { "visible": "save.exists" }
              }
            ]
          }
        }
        """).Document!;

        var data = new UiDataContext();
        UiPortId pSave = data.RegisterPort("save.exists", UiPropKind.Bool);
        data.SetBool(pSave, true);

        using var ui = new UiInstance(doc, catalog: cat, data: data, locale: "zh-CN");
        ui.AttachViewport(1280, 720);
        ui.UpdateLayout();

        // Both labelKey and textKey MUST resolve localized copy even with non-text bindings!
        TestAssert.Equal("继续存档", ui.FindNode("continueBtn")!.GetEffectiveText(), "72-P1-02: zh-CN Button with disabled binding resolves labelKey");
        TestAssert.Equal("就绪", ui.FindNode("hintTxt")!.GetEffectiveText(), "72-P1-02: zh-CN Text with visible binding resolves textKey");

        // Disabled=true -> click emits 0 actions.
        ui.ProcessInput(new UiInputSnapshot(100, 60, LeftDown: true, WindowFocused: true), 1);
        ui.ProcessInput(new UiInputSnapshot(100, 60, LeftDown: false, WindowFocused: true), 2);
        TestAssert.Equal(0, ui.Actions.Count, "72-P1-02: disabled button emits 0 actions");

        // Switch locale to en and enable button -> label becomes CONTINUE and click emits 1 action.
        ui.SetLocale("en");
        data.SetBool(pSave, false);
        ui.SyncBindings();
        ui.UpdateLayout();
        TestAssert.Equal("CONTINUE", ui.FindNode("continueBtn")!.GetEffectiveText(), "72-P1-02: en Button resolves labelKey after SetLocale");
        TestAssert.Equal("READY", ui.FindNode("hintTxt")!.GetEffectiveText(), "72-P1-02: en Text resolves textKey after SetLocale");

        ui.ProcessInput(new UiInputSnapshot(100, 60, LeftDown: true, WindowFocused: true), 3);
        ui.ProcessInput(new UiInputSnapshot(100, 60, LeftDown: false, WindowFocused: true), 4);
        TestAssert.True(ui.Actions.TryDequeue(out UiActionEvent ev) && ev.ActionId == "menu.continue" && ui.Actions.Count == 0,
            "72-P1-02: enabled localized button emits exactly 1 click action");
    }

    private static void Test72P103VirtualListConsecutiveFocusAndShrink()
    {
        var doc = new UiDocument
        {
            Id = "vl-72-p103",
            Canvas = new UiCanvas(1280, 720, UiCanvasFit.Contain, false),
            Root = new UiNode
            {
                Id = "root", Type = "Panel", Props = { ["anchor"] = UiPropValue.FromString("stretch") },
                Children =
                {
                    new UiNode { Id = "list", Type = "ScrollView", Props = { ["anchor"] = UiPropValue.FromString("topLeft"), ["inset"] = UiPropValue.FromVec2(40, 40), ["size"] = UiPropValue.FromVec2(320, 200), ["clipContent"] = UiPropValue.FromBool(true) } },
                },
            },
        };
        using var ui = new UiInstance(doc);
        ui.AttachViewport(1280, 720);
        ui.UpdateLayout();
        UiRuntimeNode container = ui.FindNode("list")!;
        var vlist = new UiVirtualList(ui, container, itemHeight: 40f, itemCount: 1000,
            bindRow: static (row, idx) => row.SetVirtualRowContent($"Row {idx}", $"k{idx}"),
            gap: 0f, rowWidgetType: "Button", rowClickAction: "list.pick");

        // Consecutive FocusIndex(500) -> FocusIndex(499) must land on 499 and activate k499 on Enter!
        vlist.FocusIndex(500);
        TestAssert.Equal(500, vlist.FocusedIndex, "72-P1-03: FocusIndex(500) sets FocusedIndex=500");
        vlist.FocusIndex(499);
        TestAssert.Equal(499, vlist.FocusedIndex, "72-P1-03: consecutive FocusIndex(499) is not overwritten back to 500");

        ui.ProcessInput(new UiInputSnapshot(0, 0, LeftDown: false, WindowFocused: true, Nav: new UiNavKeys(SubmitPressed: true)), 1);
        TestAssert.True(ui.Actions.TryDequeue(out UiActionEvent ev) && ev.ActionId == "list.pick" && ev.ItemKey == "k499" && ui.Actions.Count == 0,
            $"72-P1-03: Enter activates k499 (got {ev.ActionId}/{ev.ItemKey})");

        // Shrinking item count below focused index clears focus and resets both scroll offsets to 0.
        vlist.SetItemCount(2);
        TestAssert.Equal(-1, vlist.FocusedIndex, "72-P1-03: shrink clears out-of-bounds FocusedIndex");
        TestAssert.True(vlist.ScrollOffsetY == 0f && container.ScrollOffsetY == 0f, "72-P1-03: shrink zeros both list and container scroll offsets");
        TestAssert.True(ui.FocusedNodeId is null, "72-P1-03: shrink clears stale router focus");
    }

    private static void Test72P104VirtualListSameIndexKeySwapCancelsCapture()
    {
        var doc = new UiDocument
        {
            Id = "vl-72-p104",
            Canvas = new UiCanvas(1280, 720, UiCanvasFit.Contain, false),
            Root = new UiNode
            {
                Id = "root", Type = "Panel", Props = { ["anchor"] = UiPropValue.FromString("stretch") },
                Children =
                {
                    new UiNode { Id = "list", Type = "ScrollView", Props = { ["anchor"] = UiPropValue.FromString("topLeft"), ["inset"] = UiPropValue.FromVec2(40, 40), ["size"] = UiPropValue.FromVec2(320, 200), ["clipContent"] = UiPropValue.FromBool(true) } },
                },
            },
        };
        using var ui = new UiInstance(doc);
        ui.AttachViewport(1280, 720);
        ui.UpdateLayout();
        UiRuntimeNode container = ui.FindNode("list")!;

        string[] keys = Enumerable.Range(0, 10).Select(static i => $"k{i}").ToArray();
        string[] labels = Enumerable.Range(0, 10).Select(static i => $"Item {i}").ToArray();
        var vlist = new UiVirtualList(ui, container, itemHeight: 40f, itemCount: keys.Length,
            bindRow: (row, idx) => row.SetVirtualRowContent(labels[idx], keys[idx]),
            gap: 0f, rowWidgetType: "Button", rowClickAction: "list.pick");

        // 1. Mouse press down on row 0 (k0) -> in-place key swap to replacement0 at same index 0 -> release emits 0 actions!
        ui.ProcessInput(new UiInputSnapshot(100, 60, LeftDown: true, WindowFocused: true), 1);
        keys[0] = "replacement0";
        vlist.SetItemCount(keys.Length);
        ui.ProcessInput(new UiInputSnapshot(100, 60, LeftDown: false, WindowFocused: true), 2);
        TestAssert.Equal(0, ui.Actions.Count, "72-P1-04: mouse release after same-index dataset key swap emits 0 actions");

        // 2. Touch Began on row 0 (replacement0) -> in-place key swap to replacementB at same index 0 -> Touch Ended emits 0 actions!
        ui.ProcessInput(new UiInputSnapshot(100, 60, LeftDown: false, WindowFocused: true, Touches: new[] { new UiTouchSample(7, UiTouchPhase.Began, 100, 60) }), 3);
        keys[0] = "replacementB";
        vlist.SetItemCount(keys.Length);
        TestAssert.Equal(0, ui.ActiveTouchCaptureCount, "72-P1-04: key swap drops active touch capture immediately");
        ui.ProcessInput(new UiInputSnapshot(100, 60, LeftDown: false, WindowFocused: true, Touches: new[] { new UiTouchSample(7, UiTouchPhase.Ended, 100, 60) }), 4);
        TestAssert.Equal(0, ui.Actions.Count, "72-P1-04: touch release after same-index dataset key swap emits 0 actions");

        // 3. Control: same key with only text refreshed during press STILL fires exactly 1 action!
        ui.ProcessInput(new UiInputSnapshot(100, 60, LeftDown: true, WindowFocused: true), 5);
        labels[0] = "Item 0 Updated";
        vlist.SetItemCount(keys.Length);
        ui.ProcessInput(new UiInputSnapshot(100, 60, LeftDown: false, WindowFocused: true), 6);
        TestAssert.True(ui.Actions.TryDequeue(out UiActionEvent ev) && ev.ActionId == "list.pick" && ev.ItemKey == "replacementB" && ui.Actions.Count == 0,
            "72-P1-04: same key with text refresh preserves click action");
    }

    private static void Test72P105AutoRepairNewlyInsertedTextAndExposedParts()
    {
        // 1. Same-transaction newly inserted overflowing Text without caller Ref repairs and commits cleanly!
        var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: false));
        session.OpenJson("""
        {
          "schema": "atlantis.ui/1", "id": "rep-72",
          "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": false },
          "root": { "id": "root", "type": "Panel", "props": { "anchor": "stretch" } }
        }
        """);

        var insertOverflowReq = new UiCommitRequest("rep-72", 1, "ins-overflow-1", new[]
        {
            new UiOperation
            {
                Op = UiOpKind.Insert, Parent = "root", NodeType = "Text",
                Props = new Dictionary<string, UiPropValue>
                {
                    ["anchor"] = UiPropValue.FromString("topLeft"),
                    ["inset"] = UiPropValue.FromVec2(24, 24),
                    ["size"] = UiPropValue.FromVec2(200, 20),
                    ["fontSize"] = UiPropValue.FromDouble(20),
                    ["wrap"] = UiPropValue.FromString("none"),
                    ["text"] = UiPropValue.FromString("VERY LONG DYNAMIC BANNER MESSAGE THAT CLEARLY OVERFLOWS A TWO HUNDRED PIXEL SINGLE LINE TEXT BOX"),
                },
            },
        }, UiActorKind.Ai);

        UiAutoRepairResult repRes = UiAutoRepairEngine.ValidateAndRepair(
            session,
            insertOverflowReq,
            new UiEditGrant(AutoCommit: true, MaxAttempts: 4),
            new[] { new UiViewportSpec("hd", 1280, 720) });

        TestAssert.True(repRes.Ok && repRes.Committed && repRes.Revision == 2 && repRes.AttemptsUsed >= 2,
            $"72-P1-05: same-tx newly inserted overflowing Text auto-repairs and commits (ok={repRes.Ok}, committed={repRes.Committed}, attempts={repRes.AttemptsUsed})");
        session.TryRead("rep-72", out UiDocument? repairedDoc, out _, out _);
        UiNode inserted = repairedDoc!.Root.Children[0];
        TestAssert.Equal("word", inserted.Props["wrap"].AsString(), "72-P1-05: repaired inserted Text switched to wrap=word");
        TestAssert.True(inserted.Props["size"].AsVec2()[1] > 20.0, "72-P1-05: repaired inserted Text expanded height");

        // 2. Exposed component part overflowing repairs cleanly via part override.
        var (cat, _) = UiProjectCatalog.Parse("""{ "schema": "atlantis.ui_catalog/1" }""");
        var (compDef, _) = UiComponentDefinition.Parse("""
        {
          "schema": "atlantis.ui_component/1", "id": "Banner", "version": "1.0.0",
          "parts": { "note": { "widgetType": "Text", "exposedProps": ["wrap", "size"] } },
          "root": {
            "id": "broot", "type": "Panel", "props": { "anchor": "topLeft", "inset": [20, 20], "size": [300, 140] },
            "children": [
              { "id": "note", "type": "Text", "props": { "anchor": "topLeft", "inset": [10, 10], "size": [180, 20], "fontSize": 18, "wrap": "none", "text": "LONG EXPOSED COMPONENT PART TEXT THAT NEEDS WORD WRAPPING TO FIT CLEANLY" } }
            ]
          }
        }
        """);
        cat!.Components.Register(compDef!);
        var compSession = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: false));
        compSession.AttachProjectCatalog(cat);
        compSession.OpenJson("""
        {
          "schema": "atlantis.ui/1", "id": "rep-part",
          "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": false },
          "root": { "id": "banner", "component": "Banner@1.0.0" }
        }
        """);

        UiAutoRepairResult partRep = UiAutoRepairEngine.ValidateAndRepair(
            compSession,
            new UiCommitRequest("rep-part", 1, "rep-part-1", Array.Empty<UiOperation>(), UiActorKind.Ai),
            new UiEditGrant(AutoCommit: true, MaxAttempts: 4),
            new[] { new UiViewportSpec("hd", 1280, 720) });
        TestAssert.True(partRep.Ok && partRep.Committed && partRep.Revision == 2,
            "72-P1-05: exposed overflowing component part repairs cleanly via part override");

        // 3. Unrepairable / exhausted budget MUST return Ok=false, Committed=false, and NON-EMPTY Diagnostics!
        UiAutoRepairResult exhausted = UiAutoRepairEngine.ValidateAndRepair(
            compSession,
            new UiCommitRequest("rep-part", 2, "rep-exhaust", new[]
            {
                new UiOperation
                {
                    Op = UiOpKind.Insert, Parent = "banner", NodeType = "Text",
                    Props = new Dictionary<string, UiPropValue>
                    {
                        ["anchor"] = UiPropValue.FromString("topLeft"),
                        ["inset"] = UiPropValue.FromVec2(0, 0),
                        ["size"] = UiPropValue.FromVec2(100, 20),
                        ["wrap"] = UiPropValue.FromString("none"),
                        ["text"] = UiPropValue.FromString("CANNOT INSERT DIRECTLY INTO COMPONENT INSTANCE"),
                    },
                },
            }, UiActorKind.Ai),
            new UiEditGrant(AutoCommit: true, MaxAttempts: 1));
        TestAssert.True(!exhausted.Ok && !exhausted.Committed && exhausted.Diagnostics.Count > 0,
            "72-P1-05: refusal always returns non-empty structured diagnostics");
    }
}
