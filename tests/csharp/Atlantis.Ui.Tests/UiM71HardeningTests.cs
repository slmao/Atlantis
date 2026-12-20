using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;

namespace Atlantis.Ui.Tests;

// Spec 0252 M7.1 regression tests covering A1-A3 (security/locks), C1 (virtual list), C2 (bindings), and C4 (scope/safe-area idempotency).
internal static class UiM71HardeningTests
{
    public static void Run(string repoRoot, string? cliDll)
    {
        TestA1DefaultPreviewPolicyAndScopeIntersection();
        TestA2IndirectLockedShiftBlockedAcrossAllWritePaths();
        TestA3LockedInteractiveOcclusionVsDecorativeOverlay();
        TestC1VirtualListRecycleCaptureFocusAndShrink();
        TestC2SharedBindablePropertiesAndDisabledButton(repoRoot, cliDll);
        TestC4IdempotencyIncludesScopeAndSafeArea();
        Console.WriteLine("PASS ui-m71-hardening");
    }

    private static void TestA1DefaultPreviewPolicyAndScopeIntersection()
    {
        // Default UiSessionPolicy must deny both AI draft writes and AI disk saves.
        var defaultSession = new UiAuthoringSession();
        defaultSession.OpenJson(BuildTwoButtonDoc());
        UiCommitReceipt deniedCommit = defaultSession.Commit(new UiCommitRequest("a1-doc", 1, "a1-default-commit", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "pause", Property = "opacity", Value = UiPropValue.FromDouble(0.5) },
        }, UiActorKind.Ai));
        TestAssert.True(!deniedCommit.Ok && deniedCommit.Diagnostics.Any(d => d.Code == UiErrorCode.AuthorizationRequired),
            "A1: default UiSessionPolicy refuses AI draft commit");
        UiSaveResult deniedSave = defaultSession.Save("a1-doc", Path.Combine(Path.GetTempPath(), $"a1_{Guid.NewGuid():N}.ui.json"), actor: UiActorKind.Ai);
        TestAssert.True(!deniedSave.Ok && deniedSave.Diagnostics.Any(d => d.Code == UiErrorCode.AuthorizationRequired),
            "A1: default UiSessionPolicy refuses AI disk save");

        // Disjoint scope intersection (ceiling=timer.text, caller=pause.opacity) must refuse with ScopeViolation & zero writes.
        var disjointSession = new UiAuthoringSession(policy: new UiSessionPolicy(
            AllowAiDraftWrites: true,
            AllowAiDiskSave: false,
            AiScopeCeiling: new UiEditScope(
                AllowedNodeIds: new HashSet<string> { "timer" },
                AllowedProperties: new HashSet<string> { "text" })));
        disjointSession.OpenJson(BuildTwoButtonDoc());

        var callerScope = new UiEditScope(
            AllowedNodeIds: new HashSet<string> { "pause" },
            AllowedProperties: new HashSet<string> { "opacity" });
        UiEditScope? intersected = UiEditScope.Intersect(callerScope, disjointSession.Policy.AiScopeCeiling);
        TestAssert.True(intersected is not null && intersected.AllowedNodeIds is { Count: 0 } && intersected.AllowedProperties is { Count: 0 },
            "A1: UiEditScope.Intersect keeps empty sets instead of widening to unrestricted");

        UiCommitReceipt disjointCommit = disjointSession.Commit(new UiCommitRequest("a1-doc", 1, "a1-disjoint", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "pause", Property = "opacity", Value = UiPropValue.FromDouble(0.1) },
        }, UiActorKind.Ai, Scope: callerScope));
        TestAssert.True(!disjointCommit.Ok && disjointCommit.Revision == 1 && disjointCommit.Diagnostics.Any(d => d.Code == UiErrorCode.ScopeViolation),
            "A1: disjoint ceiling/request scope rejected with zero writes");

        // Parent-child narrowing (ceiling=group, caller=timer) must succeed on timer while rejecting sibling pause.
        var subtreeSession = new UiAuthoringSession(policy: new UiSessionPolicy(
            AllowAiDraftWrites: true,
            AllowAiDiskSave: false,
            AiScopeCeiling: new UiEditScope(AllowedNodeIds: new HashSet<string> { "group" })));
        subtreeSession.OpenJson(BuildTwoButtonDoc());
        var childCaller = new UiEditScope(AllowedNodeIds: new HashSet<string> { "timer" });
        UiCommitReceipt okChild = subtreeSession.Commit(new UiCommitRequest("a1-doc", 1, "a1-child-ok", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "timer", Property = "text", Value = UiPropValue.FromString("01.23S") },
        }, UiActorKind.Ai, Scope: childCaller));
        TestAssert.True(okChild.Ok && okChild.Revision == 2, "A1: parent-child subtree scope narrows cleanly and allows child");

        UiCommitReceipt badSibling = subtreeSession.Commit(new UiCommitRequest("a1-doc", 2, "a1-sib-no", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "pause", Property = "opacity", Value = UiPropValue.FromDouble(0.2) },
        }, UiActorKind.Ai, Scope: childCaller));
        TestAssert.True(!badSibling.Ok && badSibling.Revision == 2 && badSibling.Diagnostics.Any(d => d.Code == UiErrorCode.ScopeViolation),
            "A1: sibling outside narrowed child scope rejected");

        // Draft-only authorization allows commit while refusing disk save.
        UiSaveResult draftOnlySave = subtreeSession.Save("a1-doc", Path.Combine(Path.GetTempPath(), $"a1_draft_{Guid.NewGuid():N}.ui.json"), actor: UiActorKind.Ai);
        TestAssert.True(!draftOnlySave.Ok && draftOnlySave.Diagnostics.Any(d => d.Code == UiErrorCode.AuthorizationRequired),
            "A1: draft-only policy rejects disk save");
    }

    private static void TestA2IndirectLockedShiftBlockedAcrossAllWritePaths()
    {
        const string stackDoc = """
        {
          "schema": "atlantis.ui/1", "id": "a2-stack",
          "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": false },
          "root": {
            "id": "stack", "type": "Stack",
            "props": { "anchor": "topLeft", "inset": [0, 0], "size": [300, 400], "direction": "vertical", "gap": 0 },
            "children": [
              { "id": "header", "type": "Panel", "props": { "size": [200, 40] } },
              { "id": "pause", "type": "Button", "props": { "size": [120, 40], "label": "PAUSE" }, "events": { "click": { "action": "race.pause" } } }
            ]
          }
        }
        """;
        var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: false));
        session.OpenJson(stackDoc);

        // Lock pause position at r2.
        UiCommitReceipt lk = session.Commit(new UiCommitRequest("a2-stack", 1, "a2-lock", new[]
        {
            new UiOperation { Op = UiOpKind.SetLock, Target = "pause", LockScope = UiLockScope.Position, Locked = true },
        }, UiActorKind.Human));
        TestAssert.True(lk.Ok && lk.Revision == 2, "A2: locked pause in vertical Stack");

        // Growing preceding sibling height from 40 -> 140 pushes pause Y from 40 -> 140; must fail in preview, direct commit, AND auto-repair.
        var growReq = new UiCommitRequest("a2-stack", 2, "a2-grow", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "header", Property = "size", Value = UiPropValue.FromVec2(200, 140) },
        }, UiActorKind.Ai);

        UiPreviewDiffResult prev = UiPreviewDiffEngine.PreviewTransaction(session, growReq);
        TestAssert.True(!prev.Ok && prev.Diagnostics.Any(d => d.Code == UiErrorCode.LockedTarget), "A2: preview refuses indirect shift");

        UiCommitReceipt direct = session.Commit(growReq);
        TestAssert.True(!direct.Ok && direct.Revision == 2 && direct.Diagnostics.Any(d => d.Code == UiErrorCode.LockedTarget),
            "A2: direct commit refuses indirect shift of locked sibling with zero writes");

        UiAutoRepairResult repair = UiAutoRepairEngine.ValidateAndRepair(session, growReq with { RequestId = "a2-rep" }, new UiEditGrant(AutoCommit: true));
        TestAssert.True(!repair.Ok && !repair.Committed && repair.Revision == 2 && repair.Diagnostics.Any(d => d.Code == UiErrorCode.LockedTarget),
            "A2: auto-repair refuses indirect shift");

        // Also verify Undo/Redo cannot indirectly shift a node locked AFTER the earlier edit!
        var session2 = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: false));
        session2.OpenJson(stackDoc);
        UiCommitReceipt r2 = session2.Commit(new UiCommitRequest("a2-stack", 1, "h-grow", new[]
        {
            new UiOperation { Op = UiOpKind.SetProperty, Target = "header", Property = "size", Value = UiPropValue.FromVec2(200, 100) },
        }, UiActorKind.Human));
        TestAssert.True(r2.Ok && r2.Revision == 2, "A2: grew header before lock");
        UiCommitReceipt r3 = session2.Commit(new UiCommitRequest("a2-stack", 2, "h-lock-after", new[]
        {
            new UiOperation { Op = UiOpKind.SetLock, Target = "pause", LockScope = UiLockScope.Position, Locked = true },
        }, UiActorKind.Human));
        TestAssert.True(r3.Ok && r3.Revision == 3, "A2: locked pause at Y=100");
        UiCommitReceipt badUndo = session2.Undo("a2-stack", 3, "h-undo-shift", targetRevision: 2);
        TestAssert.True(!badUndo.Ok && badUndo.Revision == 3 && badUndo.Diagnostics.Any(d => d.Code == UiErrorCode.LockedTarget),
            "A2: Undo that shifts a later-locked sibling is refused");
    }

    private static void TestA3LockedInteractiveOcclusionVsDecorativeOverlay()
    {
        var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: false));
        session.OpenJson(BuildTwoButtonDoc());
        UiCommitReceipt lk = session.Commit(new UiCommitRequest("a1-doc", 1, "a3-lock", new[]
        {
            new UiOperation { Op = UiOpKind.SetLock, Target = "pause", LockScope = UiLockScope.Subtree, Locked = true },
        }, UiActorKind.Human));
        TestAssert.True(lk.Ok && lk.Revision == 2, "A3: locked pause button");

        // Adding an interactive Button on top of locked pause (topRight [18,18] size [104,38]) must be rejected!
        var occluderOps = new[]
        {
            new UiOperation
            {
                Op = UiOpKind.Insert, Parent = "root", NodeType = "Button", Ref = "$occ",
                Props = new Dictionary<string, UiPropValue>
                {
                    ["anchor"] = UiPropValue.FromString("topRight"),
                    ["inset"] = UiPropValue.FromVec2(18, 18),
                    ["size"] = UiPropValue.FromVec2(104, 38),
                    ["label"] = UiPropValue.FromString("BLOCKER"),
                },
            },
        };
        UiCommitReceipt occCommit = session.Commit(new UiCommitRequest("a1-doc", 2, "a3-occ-commit", occluderOps, UiActorKind.Ai));
        TestAssert.True(!occCommit.Ok && occCommit.Revision == 2 && occCommit.Diagnostics.Any(d => d.Code == UiErrorCode.LockedTarget),
            "A3: interactive occluder over locked pause button rejected on commit");
        UiAutoRepairResult occRepair = UiAutoRepairEngine.ValidateAndRepair(
            session, new UiCommitRequest("a1-doc", 2, "a3-occ-rep", occluderOps, UiActorKind.Ai), new UiEditGrant(AutoCommit: true));
        TestAssert.True(!occRepair.Ok && !occRepair.Committed && occRepair.Diagnostics.Any(d => d.Code == UiErrorCode.LockedTarget),
            "A3: interactive occluder over locked pause button rejected on auto-repair");

        // Adding a non-interactive decorative Panel over the same area must NOT be falsely rejected!
        var decorOps = new[]
        {
            new UiOperation
            {
                Op = UiOpKind.Insert, Parent = "root", NodeType = "Panel", Ref = "$dec",
                Props = new Dictionary<string, UiPropValue>
                {
                    ["anchor"] = UiPropValue.FromString("topRight"),
                    ["inset"] = UiPropValue.FromVec2(18, 18),
                    ["size"] = UiPropValue.FromVec2(104, 38),
                    ["backgroundColor"] = UiPropValue.FromVec4(1, 1, 1, 0.1),
                },
            },
        };
        UiCommitReceipt decorCommit = session.Commit(new UiCommitRequest("a1-doc", 2, "a3-decor-ok", decorOps, UiActorKind.Ai));
        TestAssert.True(decorCommit.Ok && decorCommit.Revision == 3, "A3: non-interactive decorative overlay passes without false positive");

        // Verify clicking pause center still emits race.pause once.
        session.TryRead("a1-doc", out UiDocument? doc3, out _, out _);
        using var inst = new UiInstance(doc3!);
        inst.AttachViewport(1280, 720);
        inst.UpdateLayout();
        UiRect pr = inst.FindNode("pause")!.ScreenRect;
        float cx = pr.X + pr.Width * 0.5f;
        float cy = pr.Y + pr.Height * 0.5f;
        inst.ProcessInput(new UiInputSnapshot(cx, cy, LeftDown: true, WindowFocused: true), 1);
        inst.ProcessInput(new UiInputSnapshot(cx, cy, LeftDown: false, WindowFocused: true), 2);
        TestAssert.True(inst.Actions.TryDequeue(out UiActionEvent ev) && ev.ActionId == "race.pause" && !inst.Actions.TryDequeue(out _),
            "A3: locked pause button still fires race.pause exactly once under decorative layer");
    }

    private static void TestC1VirtualListRecycleCaptureFocusAndShrink()
    {
        var doc = new UiDocument
        {
            Id = "c1-vlist",
            Canvas = new UiCanvas(1280, 720, UiCanvasFit.Contain, false),
            Root = new UiNode
            {
                Id = "root", Type = "Panel", Props = { ["anchor"] = UiPropValue.FromString("stretch") },
                Children =
                {
                    new UiNode
                    {
                        Id = "sv", Type = "ScrollView",
                        Props =
                        {
                            ["anchor"] = UiPropValue.FromString("topLeft"),
                            ["inset"] = UiPropValue.FromVec2(40, 40),
                            ["size"] = UiPropValue.FromVec2(300, 200),
                            ["clipContent"] = UiPropValue.FromBool(true),
                        },
                    },
                },
            },
        };

        using var inst = new UiInstance(doc);
        inst.AttachViewport(1280, 720);
        inst.UpdateLayout();
        UiRuntimeNode sv = inst.FindNode("sv")!;
        var vlist = new UiVirtualList(inst, sv, 40f, 1000,
            (row, idx) => row.SetVirtualRowContent($"Row {idx}", $"k{idx}"), gap: 0f, rowClickAction: "list.pick");

        // 1. Press k0, scroll 3 rows down (120px) so pool row recycles onto k3, then release -> must NOT fire k3!
        UiRect r0 = vlist.FindVisibleRow(0)!.ScreenRect;
        float px = r0.X + 20f;
        float py = r0.Y + 20f;
        inst.ProcessInput(new UiInputSnapshot(px, py, LeftDown: true, WindowFocused: true), 1);
        vlist.ScrollBy(120f);
        inst.ProcessInput(new UiInputSnapshot(px, py, LeftDown: false, WindowFocused: true), 2);
        TestAssert.True(!inst.Actions.TryDequeue(out _), "C1: releasing after scroll recycle must not misfire k3");

        // 2. Focus index 500, scroll 3 rows down (500 still visible inside 200px = 5 rows), Enter must fire k500 (not k503)!
        vlist.FocusIndex(500);
        vlist.SetScrollOffset(498 * 40f);
        inst.ProcessInput(new UiInputSnapshot(0f, 0f, LeftDown: false, WindowFocused: true, Nav: new UiNavKeys(SubmitPressed: true)), 3);
        TestAssert.True(inst.Actions.TryDequeue(out UiActionEvent subEv) && subEv.ItemKey == "k500",
            $"C1: Enter after scrolling while k500 stays visible must fire k500 (got '{subEv.ItemKey}')");

        // 3. Scroll k500 completely offscreen -> Enter must NOT fire a recycled row!
        vlist.SetScrollOffset(600 * 40f);
        inst.ProcessInput(new UiInputSnapshot(0f, 0f, LeftDown: false, WindowFocused: true, Nav: new UiNavKeys(SubmitPressed: true)), 4);
        TestAssert.True(!inst.Actions.TryDequeue(out _), "C1: Enter while focused item scrolled out of window must not fire another item");

        // 4. Shrink list from 1000 -> 2 rows -> both UiVirtualList.ScrollOffsetY AND ScrollView.ScrollOffsetY must reset to 0!
        vlist.SetItemCount(2);
        TestAssert.True(MathF.Abs(vlist.ScrollOffsetY) < 0.01f && MathF.Abs(sv.ScrollOffsetY) < 0.01f,
            $"C1: shrinking list to 2 rows resets both list ({vlist.ScrollOffsetY}) and container ({sv.ScrollOffsetY}) scroll offsets to 0");
    }

    private static void TestC2SharedBindablePropertiesAndDisabledButton(string repoRoot, string? cliDll)
    {
        const string disabledDocJson = """
        {
          "schema": "atlantis.ui/1", "id": "c2-disabled",
          "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": false },
          "root": {
            "id": "root", "type": "Panel", "props": { "anchor": "stretch" },
            "children": [
              {
                "id": "goBtn", "type": "Button",
                "props": { "anchor": "topLeft", "inset": [40, 40], "size": [180, 48], "label": "PLAY" },
                "bindings": { "disabled": "save.exists", "opacity": "hud.fade" },
                "events": { "click": { "action": "game.play" } }
              }
            ]
          }
        }
        """;
        var (cat, _) = UiProjectCatalog.Parse("""
        {
          "schema": "atlantis.ui_catalog/1",
          "dataPorts": [
            { "name": "save.exists", "type": "Bool", "sampleValue": "true" },
            { "name": "hud.fade", "type": "Double", "sampleValue": "0.5" }
          ],
          "actions": [{ "name": "game.play" }]
        }
        """);

        UiDocument doc = UiDocumentCodec.Parse(disabledDocJson).Document!;
        IReadOnlyList<UiDiagnostic> validDiags = UiDocumentValidator.Validate(doc, UiWidgetCatalog.Default, cat, cat!.BuildPortCatalog());
        TestAssert.True(!validDiags.Any(d => d.Severity == UiDiagnosticSeverity.Error), "C2: Button.disabled + opacity bindings validate cleanly");

        var data = new UiDataContext();
        UiPortId savePort = data.RegisterPort("save.exists", UiPropKind.Bool);
        UiPortId fadePort = data.RegisterPort("hud.fade", UiPropKind.Double);
        data.SetBool(savePort, true);
        data.SetFloat(fadePort, 0.25f);
        using var inst = new UiInstance(doc, catalog: cat, data: data);
        inst.AttachViewport(1280, 720);
        inst.UpdateLayout();

        UiRuntimeNode btn = inst.FindNode("goBtn")!;
        TestAssert.True(btn.RuntimeOpacityOverride is float op && MathF.Abs(op - 0.25f) < 1e-3f, "C2: opacity numeric binding updates RuntimeOpacityOverride");
        data.SetFloat(fadePort, 0.0f);
        inst.UpdateLayout();
        var zeroFrame = new UiBatchFrame();
        UiBatchBuilder.Build(inst.Root, inst.ViewportTransform, NullUiTextureResolver.Instance, zeroFrame);
        TestAssert.Equal(0, zeroFrame.BatchCount, "C2: opacity=0 binding suppresses batch emission");
        data.SetFloat(fadePort, 1.0f);
        inst.UpdateLayout();
        TestAssert.Equal("PLAY", btn.GetEffectiveText(), "C2: Button.disabled binding must preserve original label 'PLAY' (not 'true')");
        TestAssert.True(btn.IsDisabled && !btn.IsInteractable && !btn.IsFocusable, "C2: save.exists=true disables button");

        float cx = btn.ScreenRect.X + btn.ScreenRect.Width * 0.5f;
        float cy = btn.ScreenRect.Y + btn.ScreenRect.Height * 0.5f;
        inst.ProcessInput(new UiInputSnapshot(cx, cy, LeftDown: true, WindowFocused: true), 1);
        inst.ProcessInput(new UiInputSnapshot(cx, cy, LeftDown: false, WindowFocused: true), 2);
        inst.ProcessInput(new UiInputSnapshot(0, 0, false, true, Nav: new UiNavKeys(SubmitPressed: true)), 3);
        inst.ProcessInput(new UiInputSnapshot(0, 0, false, true, Touches: new[] { new UiTouchSample(1, UiTouchPhase.Began, cx, cy) }), 4);
        inst.ProcessInput(new UiInputSnapshot(0, 0, false, true, Touches: new[] { new UiTouchSample(1, UiTouchPhase.Ended, cx, cy) }), 5);
        TestAssert.True(!inst.Actions.TryDequeue(out _), "C2: disabled button emits 0 actions across mouse, keyboard, and touch");

        // Flip save.exists -> false: button re-enables and emits exactly 1 action on click.
        data.SetBool(savePort, false);
        inst.UpdateLayout();
        TestAssert.True(!btn.IsDisabled && btn.IsInteractable, "C2: save.exists=false re-enables button");
        inst.ProcessInput(new UiInputSnapshot(cx, cy, LeftDown: true, WindowFocused: true), 6);
        inst.ProcessInput(new UiInputSnapshot(cx, cy, LeftDown: false, WindowFocused: true), 7);
        TestAssert.True(inst.Actions.TryDequeue(out UiActionEvent ev) && ev.ActionId == "game.play" && !inst.Actions.TryDequeue(out _),
            "C2: re-enabled button emits game.play once");

        // Unsupported binding property (e.g. Button.textColor) must be rejected by validator, commit, AND CLI packager.
        var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: false));
        session.AttachProjectCatalog(cat);
        session.OpenJson(disabledDocJson);
        UiCommitReceipt badBind = session.Commit(new UiCommitRequest("c2-disabled", 1, "c2-unsupported", new[]
        {
            new UiOperation { Op = UiOpKind.BindData, Target = "goBtn", Port = "textColor", Source = "save.exists" },
        }, UiActorKind.Human));
        TestAssert.True(!badBind.Ok && badBind.Diagnostics.Any(d => d.Code == UiErrorCode.UnknownProperty),
            "C2: unsupported binding target rejected uniformly at authoring commit");

        if (!string.IsNullOrWhiteSpace(cliDll) && File.Exists(cliDll))
        {
            string tmp = Path.Combine(Path.GetTempPath(), $"atlantis_c2_pkg_{Guid.NewGuid():N}");
            string uiDir = Path.Combine(tmp, "ui");
            string outDir = Path.Combine(tmp, "pkg");
            Directory.CreateDirectory(uiDir);
            try
            {
                File.WriteAllText(Path.Combine(uiDir, "ui_catalog.json"), """{"schema":"atlantis.ui_catalog/1","dataPorts":[{"name":"save.exists","type":"Bool"},{"name":"hud.fade","type":"Double"}],"actions":[{"name":"game.play"}]}""");
                File.WriteAllText(Path.Combine(uiDir, "bad_bind.ui.json"), disabledDocJson.Replace("\"disabled\": \"save.exists\"", "\"backgroundColor\": \"save.exists\""));
                var (code, _) = RunDotnet(cliDll, $"check-project --ui-dir \"{uiDir}\"");
                TestAssert.True(code != 0, "C2: unsupported binding fails CLI check-project");
                var (pkgCode, _) = RunDotnet(cliDll, $"build-package --ui-dir \"{uiDir}\" --out \"{outDir}\"");
                TestAssert.True(pkgCode != 0, "C2: unsupported binding fails CLI build-package");
            }
            finally { try { Directory.Delete(tmp, true); } catch { } }
        }
    }

    private static void TestC4IdempotencyIncludesScopeAndSafeArea()
    {
        var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: false));
        session.OpenJson(BuildTwoButtonDoc());

        var scopeA = new UiEditScope(AllowedNodeIds: new HashSet<string> { "timer" });
        var scopeB = new UiEditScope(AllowedNodeIds: new HashSet<string> { "group" });
        var op = new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = "timer", Property = "text", Value = UiPropValue.FromString("10.00S") } };

        UiCommitReceipt first = session.Commit(new UiCommitRequest("a1-doc", 1, "c4-req-1", op, UiActorKind.Ai, Scope: scopeA));
        TestAssert.True(first.Ok && first.Revision == 2, "C4: initial scoped commit succeeds");

        // Same requestId + identical scope replays from cache.
        UiCommitReceipt replay = session.Commit(new UiCommitRequest("a1-doc", 1, "c4-req-1", op, UiActorKind.Ai, Scope: scopeA));
        TestAssert.True(replay.Ok && replay.ReplayedFromCache && replay.Revision == 2, "C4: identical scope replays cached receipt");

        // Same requestId + changed scope must return RequestIdConflict!
        UiCommitReceipt conflictScope = session.Commit(new UiCommitRequest("a1-doc", 1, "c4-req-1", op, UiActorKind.Ai, Scope: scopeB));
        TestAssert.True(!conflictScope.Ok && conflictScope.Diagnostics.Any(d => d.Code == UiErrorCode.RequestIdConflict),
            "C4: reusing requestId with different Scope returns RequestIdConflict");

        // Auto-repair idempotency must include viewport SafeArea insets!
        var vpA = new[] { new UiViewportSpec("mobile", 2340f, 1080f, new SafeAreaInsets(60f, 0f, 60f, 24f)) };
        var vpB = new[] { new UiViewportSpec("mobile", 2340f, 1080f, new SafeAreaInsets(0f, 0f, 0f, 0f)) };
        var repOp = new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = "timer", Property = "text", Value = UiPropValue.FromString("11.00S") } };
        var repReq = new UiCommitRequest("a1-doc", 2, "c4-rep-1", repOp, UiActorKind.Ai, Scope: scopeA);
        var grant = new UiEditGrant(scopeA, AutoCommit: true);

        UiAutoRepairResult rep1 = UiAutoRepairEngine.ValidateAndRepair(session, repReq, grant, vpA);
        TestAssert.True(rep1.Ok && rep1.Committed && rep1.Revision == 3, "C4: initial auto-repair succeeds");
        UiAutoRepairResult repSame = UiAutoRepairEngine.ValidateAndRepair(session, repReq, grant, vpA);
        TestAssert.True(repSame.Ok && repSame.ReplayedFromCache && repSame.Revision == 3, "C4: identical auto-repair safeArea replays cached receipt");
        UiAutoRepairResult repDiffSafe = UiAutoRepairEngine.ValidateAndRepair(session, repReq, grant, vpB);
        TestAssert.True(!repDiffSafe.Ok && repDiffSafe.Diagnostics.Any(d => d.Code == UiErrorCode.RequestIdConflict),
            "C4: reusing requestId with changed viewport SafeArea returns RequestIdConflict");
    }

    private static string BuildTwoButtonDoc() => """
        {
          "schema": "atlantis.ui/1", "id": "a1-doc",
          "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": false },
          "root": {
            "id": "root", "type": "Panel", "props": { "anchor": "stretch" },
            "children": [
              {
                "id": "group", "type": "Panel", "props": { "anchor": "topLeft", "inset": [16, 16], "size": [300, 80] },
                "children": [
                  { "id": "timer", "type": "Text", "props": { "anchor": "topLeft", "inset": [8, 8], "size": [180, 32], "text": "00.00S" } }
                ]
              },
              {
                "id": "pause", "type": "Button",
                "props": { "anchor": "topRight", "inset": [18, 18], "size": [104, 38], "label": "PAUSE" },
                "events": { "click": { "action": "race.pause" } }
              }
            ]
          }
        }
        """;

    private static (int ExitCode, string Output) RunDotnet(string dllPath, string args)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{dllPath}\" {args}")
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
        return (p.ExitCode, stdout + stderr);
    }
}
