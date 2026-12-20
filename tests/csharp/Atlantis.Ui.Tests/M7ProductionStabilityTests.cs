using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;

namespace Atlantis.Ui.Tests;

// Spec 0249 (UI-M7): regressions covering P0-02, P0-03, P1-02, P1-03, P1-06, P1-07, P1-08, and P2-01.
internal static class M7ProductionStabilityTests
{
    public static void Run(string fixturesDir, string? cliDll)
    {
        string repoRoot = Path.GetFullPath(Path.Combine(fixturesDir, "..", "..", "..", ".."));
        TestP002SubscriberFaultDoesNotCorruptReceipt();
        TestP003MissingComponentRefusedEverywhere();
        TestP102LocksUndoRedoAndDefaultPreviewGrant();
        TestP103RaceHudFreeTimerAndStackControlledRejection(repoRoot);
        TestP106DisabledButtonImmediateCleanup();
        TestP107UnifiedWheelTouchKeyboardVirtualList();
        TestP108BadBindingsRejectedAcrossSessionAndPackager(repoRoot, cliDll);
        TestP201SessionIdempotencyAndCliFileDigestCas(cliDll);
        UiM71HardeningTests.Run(repoRoot, cliDll);
        UiM72HardeningTests.Run(repoRoot);
        Console.WriteLine("PASS ui-m7-stability");
    }

    private static void TestP002SubscriberFaultDoesNotCorruptReceipt()
    {
        var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: true));
        session.NewDocument("p002-doc");
        using var server = new UiAuthoringServer(session);
        int notified = 0;
        server.DocumentChanged += (_, _) =>
        {
            notified++;
            throw new InvalidOperationException("Simulated Avalonia cross-thread access exception");
        };

        using var client = new UiAuthoringClient(server.Discovery);
        var req = new UiCommitRequest("p002-doc", 1, "p002-req-1", new[]
        {
            new UiOperation { Op = UiOpKind.Insert, Parent = "root", NodeType = "Button", Ref = "$b" },
        }, UiActorKind.Ai);

        UiCommitReceipt r1 = client.Commit(req);
        TestAssert.True(r1.Ok && r1.Revision == 2, "P0-02: committed receipt must stay ok=true even when UI subscriber throws");
        TestAssert.Equal(1, notified, "P0-02: subscriber notified once");

        // Retry with same requestId replays cached r2 receipt cleanly with 1 history entry.
        UiCommitReceipt r1Retry = client.Commit(req);
        TestAssert.True(r1Retry.Ok && r1Retry.ReplayedFromCache && r1Retry.Revision == 2, "P0-02: retry returns cached r2 receipt");
        TestAssert.Equal(1, session.GetHistory("p002-doc").Count, "P0-02: history contains exactly one transaction");
    }

    private static void TestP003MissingComponentRefusedEverywhere()
    {
        var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: true));
        session.NewDocument("p003-doc");
        var badReq = new UiCommitRequest("p003-doc", 1, "bad-comp-1", new[]
        {
            new UiOperation { Op = UiOpKind.Insert, Parent = "root", Component = "Missing@1.0.0", Ref = "$m" },
        }, UiActorKind.Ai);

        UiPreviewDiffResult preview = UiPreviewDiffEngine.PreviewTransaction(session, badReq);
        TestAssert.True(!preview.Ok && preview.Diagnostics.Any(d => d.Code == UiErrorCode.MissingComponent), "P0-03: preview returns ok=false on MissingComponent");

        UiAutoRepairResult repair = UiAutoRepairEngine.ValidateAndRepair(session, badReq, new UiEditGrant(AutoCommit: true));
        TestAssert.True(!repair.Ok && !repair.Committed && repair.Diagnostics.Any(d => d.Code == UiErrorCode.MissingComponent), "P0-03: auto-repair refuses MissingComponent with zero writes");

        UiCommitReceipt commit = session.Commit(badReq);
        TestAssert.True(!commit.Ok && commit.Diagnostics.Any(d => d.Code == UiErrorCode.MissingComponent), "P0-03: direct commit refuses MissingComponent");

        session.TryRead("p003-doc", out UiDocument? docAfter, out ulong revAfter, out _);
        TestAssert.Equal(1UL, revAfter, "P0-03: revision unchanged after refusals");
        TestAssert.Equal(0, docAfter!.Root.Children.Count, "P0-03: root remains empty after refusals");
        TestAssert.Equal(0, session.GetHistory("p003-doc").Count, "P0-03: history remains empty");
    }

    private static void TestP102LocksUndoRedoAndDefaultPreviewGrant()
    {
        var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: true));
        session.OpenJson("""
        {
          "schema": "atlantis.ui/1",
          "id": "p102-doc",
          "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": true },
          "root": {
            "id": "root", "type": "Panel", "props": { "anchor": "stretch" },
            "children": [
              {
                "id": "box", "type": "Panel", "props": { "anchor": "topLeft", "inset": [16, 16], "size": [300, 120] },
                "children": [
                  { "id": "lockedBtn", "type": "Button", "props": { "anchor": "topLeft", "inset": [10, 10], "size": [140, 40], "label": "GO" } }
                ]
              },
              { "id": "sub", "type": "Text", "props": { "anchor": "topLeft", "inset": [16, 180], "size": [200, 20], "wrap": "none", "text": "LONG OVERFLOW TEXT THAT EXCEEDS TWO HUNDRED PIXELS WIDE" } }
            ]
          }
        }
        """);

        // Lock child button -> AI deleting parent container, moving parent, or shifting parent layout must fail with zero writes.
        UiCommitReceipt lk = session.Commit(new UiCommitRequest("p102-doc", 1, "lk-1", new[]
        {
            new UiOperation { Op = UiOpKind.SetLock, Target = "lockedBtn", LockScope = UiLockScope.Position, Locked = true },
        }, UiActorKind.Human));
        TestAssert.True(lk.Ok && lk.Revision == 2, "P1-02: human locks lockedBtn");

        UiCommitReceipt delParent = session.Commit(new UiCommitRequest("p102-doc", 2, "ai-del-parent", new[]
        {
            new UiOperation { Op = UiOpKind.Delete, Target = "box" },
        }, UiActorKind.Ai));
        TestAssert.True(!delParent.Ok && delParent.Diagnostics.Any(d => d.Code == UiErrorCode.LockedTarget), "P1-02: AI deleting parent of locked child refused");

        UiCommitReceipt shiftParent = session.Commit(new UiCommitRequest("p102-doc", 2, "ai-shift-parent", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "box", Property = "inset", Value = UiPropValue.FromVec2(80, 80) },
        }, UiActorKind.Ai));
        TestAssert.True(!shiftParent.Ok && shiftParent.Diagnostics.Any(d => d.Code == UiErrorCode.LockedTarget), "P1-02: AI shifting parent layout of locked child refused");

        // AI cannot undo human-authored r2.
        UiCommitReceipt aiUndoHuman = session.Undo("p102-doc", 2, "ai-undo-human", actor: UiActorKind.Ai);
        TestAssert.True(!aiUndoHuman.Ok, "P1-02: AI cannot undo human transaction");

        // Default grant (grant: null) is preview-only -> zero writes even when repairable overflow exists.
        UiAutoRepairResult defaultPreview = UiAutoRepairEngine.ValidateAndRepair(
            session,
            new UiCommitRequest("p102-doc", 2, "ai-no-grant", Array.Empty<UiOperation>(), UiActorKind.Ai),
            grant: null);
        TestAssert.True(defaultPreview.Ok && !defaultPreview.Committed && defaultPreview.Revision == 2, "P1-02: omitted UiEditGrant defaults to preview-only (zero writes)");

        // AI sets opacity=0.25 (r3) -> AI undoes r3 (r4) -> Human sets opacity=0.75 (r5) -> Redo r3 must refuse with RedoConflict preserving 0.75!
        UiCommitReceipt r3 = session.Commit(new UiCommitRequest("p102-doc", 2, "ai-op", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "sub", Property = "opacity", Value = UiPropValue.FromDouble(0.25) },
        }, UiActorKind.Ai));
        TestAssert.True(r3.Ok && r3.Revision == 3, "P1-02: AI sets opacity=0.25 at r3");

        UiCommitReceipt r4 = session.Undo("p102-doc", 3, "ai-undo-r3", actor: UiActorKind.Ai);
        TestAssert.True(r4.Ok && r4.Revision == 4, "P1-02: AI undoes own r3 at r4");

        UiCommitReceipt r5 = session.Commit(new UiCommitRequest("p102-doc", 4, "human-op", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "sub", Property = "opacity", Value = UiPropValue.FromDouble(0.75) },
        }, UiActorKind.Human));
        TestAssert.True(r5.Ok && r5.Revision == 5, "P1-02: human sets opacity=0.75 at r5");

        UiCommitReceipt redoConflict = session.Redo("p102-doc", 5, "ai-redo-r3", targetRevision: 3, actor: UiActorKind.Ai);
        TestAssert.True(!redoConflict.Ok && redoConflict.Diagnostics.Any(d => d.Code == UiErrorCode.RedoConflict), "P1-02: redo refused with RedoConflict");
        session.TryRead("p102-doc", out UiDocument? finalDoc, out ulong finalRev, out _);
        TestAssert.Equal(5UL, finalRev, "P1-02: revision stays r5 after RedoConflict");
        TestAssert.Equal(0.75, finalDoc!.Root.FindNode("sub")!.Props["opacity"].AsDouble(), "P1-02: human opacity 0.75 preserved");

        // Session policy ceiling blocks AI draft writes and disk save separately.
        session.Policy = new UiSessionPolicy(AllowAiDraftWrites: false, AllowAiDiskSave: false);
        UiCommitReceipt blockedWrite = session.Commit(new UiCommitRequest("p102-doc", 5, "ai-blocked-write", Array.Empty<UiOperation>(), UiActorKind.Ai));
        TestAssert.True(!blockedWrite.Ok && blockedWrite.Diagnostics.Any(d => d.Code == UiErrorCode.AuthorizationRequired), "P1-02: policy blocks AI draft write");
        UiSaveResult blockedSave = session.Save("p102-doc", Path.Combine(Path.GetTempPath(), "blocked_p102.ui.json"), actor: UiActorKind.Ai);
        TestAssert.True(!blockedSave.Ok && blockedSave.Diagnostics.Any(d => d.Code == UiErrorCode.AuthorizationRequired), "P1-02: policy blocks AI disk save");
    }

    private static void TestP103RaceHudFreeTimerAndStackControlledRejection(string repoRoot)
    {
        // 1. Negative check: legacy Stack-trapped part exposing/overriding anchor must fail with LayoutControlledProperty.
        var (badCat, _) = UiProjectCatalog.Parse("""{ "schema": "atlantis.ui_catalog/1" }""");
        var (badHud, _) = Core.Components.UiComponentDefinition.Parse("""
        {
          "schema": "atlantis.ui_component/1", "id": "BadHUD", "version": "1.0.0",
          "parts": { "timer": { "widgetType": "Text", "exposedProps": ["anchor", "inset"] } },
          "root": { "id": "r", "type": "Stack", "children": [ { "id": "timer", "type": "Text", "props": { "size": [200, 24] } } ] }
        }
        """);
        badCat!.Components.Register(badHud!);
        var badSession = new UiAuthoringSession();
        badSession.AttachProjectCatalog(badCat);
        badSession.OpenJson("""{ "schema": "atlantis.ui/1", "id": "bad", "canvas": { "reference": [1280, 720] }, "root": { "id": "h", "component": "BadHUD@1.0.0" } }""");
        UiCommitReceipt badMove = badSession.Commit(new UiCommitRequest("bad", 1, "bad-move", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "h", PartId = "timer", Property = "anchor", Value = UiPropValue.FromString("topRight") },
        }, UiActorKind.Human));
        TestAssert.True(!badMove.Ok && badMove.Diagnostics.Any(d => d.Code == UiErrorCode.LayoutControlledProperty), "P1-03: Stack-controlled part override rejected with LayoutControlledProperty");

        // 2. Real TimedRacing RaceHUD@1.2.0: timer moves from topLeft (32,28) to topRight without overlapping pause!
        string raceUiDir = Path.Combine(repoRoot, "examples", "csharp", "TimedRacing", "assets", "ui");
        var (raceCat, catDiags) = UiProjectCatalog.LoadFromDirectory(raceUiDir);
        TestAssert.True(raceCat is not null && !catDiags.Any(d => d.Severity == UiDiagnosticSeverity.Error), "P1-03: TimedRacing catalog loaded cleanly");

        var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: true));
        session.AttachProjectCatalog(raceCat!);
        session.OpenJson("""
        {
          "schema": "atlantis.ui/1", "id": "race-hud", "theme": "Circuit@2.0.0",
          "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": true },
          "root": {
            "id": "race", "component": "RaceHUD@1.2.0", "slots": { "stats": [] },
            "bindings": { "timer.seconds": "race.lapSeconds", "gates.value": "race.progress", "gateLabel.text": "race.gateLabel" },
            "events": { "pause.click": { "action": "race.pause" } }
          }
        }
        """, initialRevision: 42);

        session.TryRead("race-hud", out UiDocument? d42, out _, out _);
        UiRect timerR42 = MeasureRect(d42!, raceCat!, "race/timer", 1280, 720);

        UiCommitReceipt r43 = session.Commit(new UiCommitRequest("race-hud", 42, "move-timer", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "race", PartId = "timer", Property = "anchor", Value = UiPropValue.FromString("topRight") },
            new UiOperation { Op = UiOpKind.SetProperty, Target = "race", PartId = "timer", Property = "inset", Value = UiPropValue.FromVec2(140, 22) },
        }, UiActorKind.Human));
        TestAssert.True(r43.Ok && r43.Revision == 43, "P1-03: timer move to topRight commits at r43");

        session.TryRead("race-hud", out UiDocument? d43, out _, out _);
        UiRect timerR43 = MeasureRect(d43!, raceCat!, "race/timer", 1280, 720);
        UiRect pauseR43 = MeasureRect(d43!, raceCat!, "race/pause", 1280, 720);
        TestAssert.True(timerR43.X > timerR42.X + 600f, $"P1-03: timer genuinely moved right ({timerR42.X} -> {timerR43.X})");
        TestAssert.True(timerR43.Right <= pauseR43.X - 4f, $"P1-03: timer does not overlap pause ({timerR43.Right} <= {pauseR43.X})");

        UiCommitReceipt r44 = session.Commit(new UiCommitRequest("race-hud", 43, "ai-cnt", new[]
        {
            new UiOperation { Op = UiOpKind.Insert, Parent = "race", Slot = "stats", Component = "Counter@1.0.0", Ref = "$c", Props = new Dictionary<string, UiPropValue> { ["labelKey"] = UiPropValue.FromString("race.remaining") } },
            new UiOperation { Op = UiOpKind.BindData, Target = "$c", Port = "value", Source = "race.remainingGates" },
        }, UiActorKind.Ai));
        TestAssert.True(r44.Ok && r44.Revision == 44, "P1-03: AI counter commits at r44");

        UiCommitReceipt r45 = session.Undo("race-hud", 44, "undo-r44", targetRevision: 44, actor: UiActorKind.Ai);
        TestAssert.True(r45.Ok && r45.Revision == 45, "P1-03: selective undo r44 -> r45");
        session.TryRead("race-hud", out UiDocument? d45, out _, out _);
        TestAssert.Equal(timerR43, MeasureRect(d45!, raceCat!, "race/timer", 1280, 720), "P1-03: r45 timer rect matches r43");
    }

    private static void TestP106DisabledButtonImmediateCleanup()
    {
        var doc = new UiDocument
        {
            Id = "p106",
            Canvas = new UiCanvas(1280, 720, UiCanvasFit.Contain, false),
            Root = new UiNode
            {
                Id = "root", Type = "Panel", Props = { ["anchor"] = UiPropValue.FromString("stretch") },
                Children =
                {
                    new UiNode { Id = "b1", Type = "Button", Props = { ["anchor"] = UiPropValue.FromString("topLeft"), ["inset"] = UiPropValue.FromVec2(20, 20), ["size"] = UiPropValue.FromVec2(140, 44), ["label"] = UiPropValue.FromString("ONE") }, Events = { ["click"] = new("act.one") } },
                    new UiNode { Id = "b2", Type = "Button", Props = { ["anchor"] = UiPropValue.FromString("topLeft"), ["inset"] = UiPropValue.FromVec2(20, 80), ["size"] = UiPropValue.FromVec2(140, 44), ["label"] = UiPropValue.FromString("TWO") }, Events = { ["click"] = new("act.two") } },
                },
            },
        };
        using var ui = new UiInstance(doc);
        ui.AttachViewport(1280, 720);
        ui.UpdateLayout();
        TestAssert.True(ui.SetFocus("b1"), "P1-06: b1 focused initially");

        // 1. Disable BEFORE press -> focus migrates to b2; mouse click on b1 produces 0 actions!
        ui.SetDisabled("b1", true);
        TestAssert.Equal("b2", ui.FocusedNodeId, "P1-06: disabling focused b1 immediately moves focus to b2");
        ui.ProcessInput(new UiInputSnapshot(60, 40, LeftDown: true, WindowFocused: true), 1);
        ui.ProcessInput(new UiInputSnapshot(60, 40, LeftDown: false, WindowFocused: true), 2);
        TestAssert.Equal(0, ui.Actions.Count, "P1-06: clicking disabled b1 emits 0 actions");

        // 2. Re-enable, press down (mouse + touch), then disable MID-PRESS -> releasing emits 0 actions!
        ui.SetDisabled("b1", false);
        ui.ProcessInput(new UiInputSnapshot(60, 40, LeftDown: true, WindowFocused: true, Touches: new[] { new UiTouchSample(1, UiTouchPhase.Began, 60, 40) }), 3);
        ui.SetDisabled("b1", true);
        TestAssert.Equal(0, ui.ActiveTouchCaptureCount, "P1-06: disabling mid-press drops active touch capture");
        ui.ProcessInput(new UiInputSnapshot(60, 40, LeftDown: false, WindowFocused: true, Touches: new[] { new UiTouchSample(1, UiTouchPhase.Ended, 60, 40) }), 4);
        TestAssert.Equal(0, ui.Actions.Count, "P1-06: mouse/touch release after mid-press disable emits 0 actions");

        // 3. Re-enable -> single click emits exactly 1 action.
        ui.SetDisabled("b1", false);
        ui.ProcessInput(new UiInputSnapshot(60, 40, LeftDown: true, WindowFocused: true), 5);
        ui.ProcessInput(new UiInputSnapshot(60, 40, LeftDown: false, WindowFocused: true), 6);
        TestAssert.True(ui.Actions.TryDequeue(out UiActionEvent ev) && ev.ActionId == "act.one" && ui.Actions.Count == 0, "P1-06: re-enabled button emits exactly 1 action");
    }

    private static void TestP107UnifiedWheelTouchKeyboardVirtualList()
    {
        var doc = new UiDocument
        {
            Id = "p107",
            Canvas = new UiCanvas(1280, 720, UiCanvasFit.Contain, false),
            Root = new UiNode
            {
                Id = "root", Type = "Panel", Props = { ["anchor"] = UiPropValue.FromString("stretch") },
                Children =
                {
                    new UiNode { Id = "list", Type = "ScrollView", Props = { ["anchor"] = UiPropValue.FromString("topLeft"), ["inset"] = UiPropValue.FromVec2(50, 50), ["size"] = UiPropValue.FromVec2(320, 200), ["clipContent"] = UiPropValue.FromBool(true) } },
                },
            },
        };
        using var ui = new UiInstance(doc);
        ui.AttachViewport(1280, 720);
        ui.UpdateLayout();
        var container = ui.FindNode("list")!;
        var vlist = new UiVirtualList(ui, container, itemHeight: 40f, itemCount: 1000,
            bindRow: (row, idx) => row.SetVirtualRowContent($"Row {idx}", $"item_{idx}"),
            gap: 0f, rowWidgetType: "Button", rowClickAction: "list.pick");

        // Wheel scroll 120 logical pixels (-3 notches * 40px) via UiInstance.ProcessInput -> FirstVisibleIndex 0 -> 3!
        ui.ProcessInput(new UiInputSnapshot(120, 120, LeftDown: false, WindowFocused: true, WheelDeltaY: -3f), 1);
        TestAssert.Equal(120f, container.ScrollOffsetY, "P1-07: container ScrollOffsetY == 120");
        TestAssert.Equal(120f, vlist.ScrollOffsetY, "P1-07: virtual list ScrollOffsetY == 120");
        TestAssert.Equal(3, vlist.FirstVisibleIndex, "P1-07: FirstVisibleIndex advances 0 -> 3");

        // Touch drag scrolls further smoothly.
        ui.ProcessInput(new UiInputSnapshot(0, 0, false, true, Touches: new[] { new UiTouchSample(7, UiTouchPhase.Began, 120, 180) }), 2);
        ui.ProcessInput(new UiInputSnapshot(0, 0, false, true, Touches: new[] { new UiTouchSample(7, UiTouchPhase.Moved, 120, 100) }), 3);
        ui.ProcessInput(new UiInputSnapshot(0, 0, false, true, Touches: new[] { new UiTouchSample(7, UiTouchPhase.Ended, 120, 100) }), 4);
        TestAssert.True(vlist.ScrollOffsetY > 120f, $"P1-07: touch drag advanced scroll ({vlist.ScrollOffsetY})");

        // Focus logical index 500 -> click recycled row hits item_500!
        TestAssert.True(vlist.FocusIndex(500), "P1-07: FocusIndex(500) succeeds");
        UiRuntimeNode? row500 = vlist.FindVisibleRow(500);
        TestAssert.True(row500 is not null && row500.RuntimeItemKey == "item_500", "P1-07: row 500 visible with business key item_500");
        float cx = row500!.ScreenRect.X + 20f, cy = row500.ScreenRect.Y + 20f;
        ui.ProcessInput(new UiInputSnapshot(cx, cy, LeftDown: true, WindowFocused: true), 5);
        ui.ProcessInput(new UiInputSnapshot(cx, cy, LeftDown: false, WindowFocused: true), 6);
        TestAssert.True(ui.Actions.TryDequeue(out UiActionEvent pick) && pick.ActionId == "list.pick" && pick.ItemKey == "item_500",
            $"P1-07: clicking recycled row 500 emits item_500 (got {pick.ItemKey})");
    }

    private static void TestP108BadBindingsRejectedAcrossSessionAndPackager(string repoRoot, string? cliDll)
    {
        if (string.IsNullOrEmpty(cliDll) || !File.Exists(cliDll)) return;
        string srcUiDir = Path.Combine(repoRoot, "examples", "csharp", "TimedRacing", "assets", "ui");
        string tmp = Path.Combine(Path.GetTempPath(), $"atlantis_ui_p108_{Guid.NewGuid():N}");
        string copyDir = Path.Combine(tmp, "ui");
        string pkgDir = Path.Combine(tmp, "pkg");
        try
        {
            CopyDirectory(srcUiDir, copyDir);
            // 1. Clean baseline package succeeds.
            var (okCode, okOut) = RunDotnet(cliDll, $"build-package --ui-dir \"{copyDir}\" --out \"{pkgDir}\"");
            TestAssert.Equal(0, okCode, $"P1-08: clean TimedRacing package build succeeds: {okOut}");
            string goodManifest = File.ReadAllText(Path.Combine(pkgDir, "ui_package_manifest.json"));

            // 2. Misspelled part target (timerr.seconds) fails check-project & build-package, preserving previous package!
            string raceHud = Path.Combine(copyDir, "race_hud.ui.json");
            string origText = File.ReadAllText(raceHud, Encoding.UTF8);
            File.WriteAllText(raceHud, origText.Replace("\"timer.seconds\"", "\"timerr.seconds\""), new UTF8Encoding(false));
            var (badPartCode, badPartOut) = RunDotnet(cliDll, $"build-package --ui-dir \"{copyDir}\" --out \"{pkgDir}\"");
            TestAssert.True(badPartCode != 0 && badPartOut.Contains("UnknownProperty"), $"P1-08: timerr.seconds rejected: {badPartOut}");
            TestAssert.Equal(goodManifest, File.ReadAllText(Path.Combine(pkgDir, "ui_package_manifest.json")), "P1-08: previous good package preserved");

            // 3. Type mismatch (gates.value <- race.bestLine string) fails check-project & build-package!
            File.WriteAllText(raceHud, origText.Replace("\"race.progress\"", "\"race.bestLine\""), new UTF8Encoding(false));
            var (badTypeCode, badTypeOut) = RunDotnet(cliDll, $"check-project --ui-dir \"{copyDir}\"");
            TestAssert.True(badTypeCode != 0 && badTypeOut.Contains("InvalidPropertyType"), $"P1-08: string->ProgressBar.value rejected: {badTypeOut}");
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    private static void TestP201SessionIdempotencyAndCliFileDigestCas(string? cliDll)
    {
        // 1. Persistent session: retry Redo & ValidateAndRepair with same requestId returns cached receipt (not StaleRevision); altered payload -> RequestIdConflict!
        var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: true));
        session.OpenJson("""
        {
          "schema": "atlantis.ui/1", "id": "p201-doc",
          "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": true },
          "root": { "id": "root", "type": "Panel", "props": { "size": [400, 120] }, "children": [
            { "id": "sub", "type": "Text", "props": { "anchor": "topLeft", "inset": [8, 8], "size": [380, 20], "wrap": "none", "text": "LONG OVERFLOW TEXT THAT NEEDS DETERMINISTIC REPAIR ON NARROW VIEWPORT" } }
          ] }
        }
        """);

        var repReq = new UiCommitRequest("p201-doc", 1, "rep-idem-1", Array.Empty<UiOperation>(), UiActorKind.Ai);
        var grant = new UiEditGrant(AutoCommit: true);
        UiAutoRepairResult rep1 = UiAutoRepairEngine.ValidateAndRepair(session, repReq, grant);
        TestAssert.True(rep1.Ok && rep1.Committed && rep1.Revision == 2, "P2-01: first validateAndRepair commits r2");
        UiAutoRepairResult repRetry = UiAutoRepairEngine.ValidateAndRepair(session, repReq, grant);
        TestAssert.True(repRetry.Ok && repRetry.ReplayedFromCache && repRetry.Revision == 2, "P2-01: retry validateAndRepair replays cached r2 (no StaleRevision)");
        UiAutoRepairResult repConflict = UiAutoRepairEngine.ValidateAndRepair(session, repReq with { Operations = new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = "root", Property = "opacity", Value = UiPropValue.FromDouble(0.5) } } }, grant);
        TestAssert.True(!repConflict.Ok && repConflict.Diagnostics.Any(d => d.Code == UiErrorCode.RequestIdConflict), "P2-01: altered payload with same requestId fails RequestIdConflict");

        UiCommitReceipt u1 = session.Undo("p201-doc", 2, "u-1", targetRevision: 2, actor: UiActorKind.Ai);
        TestAssert.True(u1.Ok && u1.Revision == 3, "P2-01: undo r2 -> r3");
        UiCommitReceipt rd1 = session.Redo("p201-doc", 3, "rd-idem-1", targetRevision: 2, actor: UiActorKind.Ai);
        TestAssert.True(rd1.Ok && rd1.Revision == 4, "P2-01: redo r2 -> r4");
        UiCommitReceipt rdRetry = session.Redo("p201-doc", 3, "rd-idem-1", targetRevision: 2, actor: UiActorKind.Ai);
        TestAssert.True(rdRetry.Ok && rdRetry.ReplayedFromCache && rdRetry.Revision == 4, "P2-01: retry redo replays cached r4 (no StaleRevision)");

        // 2. CLI --file mode CAS prevents duplicate button insertion on retry and rejects session-only commands.
        if (string.IsNullOrEmpty(cliDll) || !File.Exists(cliDll)) return;
        string tmp = Path.Combine(Path.GetTempPath(), $"atlantis_ui_p201_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string docPath = Path.Combine(tmp, "doc.ui.json");
            File.WriteAllText(docPath, """{"schema":"atlantis.ui/1","id":"cli-cas","canvas":{"reference":[1280,720]},"root":{"id":"root","type":"Panel"}}""", new UTF8Encoding(false));
            string txPath = Path.Combine(tmp, "tx.json");
            File.WriteAllText(txPath, """{"expectedRevision":1,"requestId":"cli-dup-1","operations":[{"op":"insert","parent":"root","type":"Button","ref":"$b"}]}""", new UTF8Encoding(false));

            var (rdCode, rdOut) = RunDotnet(cliDll, $"read --file \"{docPath}\"");
            TestAssert.Equal(0, rdCode, $"P2-01: CLI read succeeded: {rdOut}");
            string digest = JsonDocument.Parse(rdOut).RootElement.GetProperty("fileDigest").GetString()!;

            var (noDigCode, _) = RunDotnet(cliDll, $"commit --file \"{docPath}\" --tx \"{txPath}\" --save");
            TestAssert.True(noDigCode != 0, "P2-01: CLI commit --save without --file-digest refused");

            var (c1Code, c1Out) = RunDotnet(cliDll, $"commit --file \"{docPath}\" --tx \"{txPath}\" --save --file-digest \"{digest}\"");
            TestAssert.Equal(0, c1Code, $"P2-01: first CLI commit with valid digest succeeds: {c1Out}");

            var (c2Code, c2Out) = RunDotnet(cliDll, $"commit --file \"{docPath}\" --tx \"{txPath}\" --save --file-digest \"{digest}\"");
            TestAssert.True(c2Code != 0 && c2Out.Contains("ExternalFileModified"), $"P2-01: retried CLI commit with stale digest refused: {c2Out}");
            UiDocument onDisk = UiDocumentCodec.Parse(File.ReadAllText(docPath, Encoding.UTF8)).Document!;
            TestAssert.Equal(1, onDisk.Root.Children.Count, "P2-01: only ONE button exists on disk (no duplicate n_000002)");

            var (undoLocalCode, undoLocalOut) = RunDotnet(cliDll, $"undo --file \"{docPath}\"");
            TestAssert.True(undoLocalCode != 0 && undoLocalOut.Contains("SessionRequired"), "P2-01: local undo requires --session");
            var (lockLocalCode, lockLocalOut) = RunDotnet(cliDll, $"lock --file \"{docPath}\"");
            TestAssert.True(lockLocalCode != 0 && lockLocalOut.Contains("SessionRequired"), "P2-01: local lock requires --session");
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    private static UiRect MeasureRect(UiDocument doc, UiProjectCatalog cat, string nodeId, float w, float h)
    {
        using var inst = new UiInstance(doc, fonts: cat.HasBakedFonts ? cat.Fonts : null, catalog: cat);
        inst.AttachViewport(w, h);
        inst.UpdateLayout();
        return inst.FindNode(nodeId)!.ScreenRect;
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
        foreach (string d in Directory.GetDirectories(src)) CopyDirectory(d, Path.Combine(dst, Path.GetFileName(d)));
    }

    private static (int ExitCode, string Stdout) RunDotnet(string dll, string arguments)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{dll}\" {arguments}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using Process p = Process.Start(psi)!;
        string stdout = p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(30000);
        return (p.ExitCode, string.IsNullOrWhiteSpace(stdout) ? stderr : stdout);
    }
}
