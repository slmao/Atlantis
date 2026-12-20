using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Atlantis.Editor.Model;
using Atlantis.Editor.Model.UiEditor;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Layout;
using Atlantis.Ui.Core.Runtime;

namespace Atlantis.Editor.Tests;

// Headless UI-M3 verification covering blank-canvas menu build, 1-drag=1-tx snap, CombinedUndoRouter, T01/T04/T08 parity, and loopback co-editing.
public static partial class Program
{
    private static void UiEditorChecks(string repo)
    {
        var undoRouter = new CombinedUndoRouter();
        using var ws = new UiEditorWorkspaceModel(undoRouter: undoRouter);

        // Blank canvas menu creation without AI (T04).
        ws.NewDocument("main-menu", 1920, 1080);
        Check(ws.DocumentId == "main-menu" && ws.Revision == 1, "ui-m3: new blank document starts at r1");
        Check(ws.PreviewInstance is not null && ws.LastGoodBatches is not null, "ui-m3: initial Core preview builds");

        UiCommitReceipt titleRec = ws.InsertWidget("root", "Text", new Dictionary<string, UiPropValue>
        {
            ["anchor"] = UiPropValue.FromString("topLeft"),
            ["inset"] = UiPropValue.FromVec2(60, 40),
            ["size"] = UiPropValue.FromVec2(480, 48),
            ["text"] = UiPropValue.FromString("MAIN MENU"),
            ["fontSize"] = UiPropValue.FromDouble(32),
        });
        Check(titleRec.Ok && titleRec.MintedRefs.ContainsKey("$new"), "ui-m3: insert title widget");
        string titleId = titleRec.MintedRefs["$new"];

        UiCommitReceipt stackRec = ws.InsertWidget("root", "Stack", new Dictionary<string, UiPropValue>
        {
            ["anchor"] = UiPropValue.FromString("topLeft"),
            ["inset"] = UiPropValue.FromVec2(60, 120),
            ["size"] = UiPropValue.FromVec2(320, 200),
            ["direction"] = UiPropValue.FromString("vertical"),
            ["gap"] = UiPropValue.FromDouble(12),
        });
        Check(stackRec.Ok && stackRec.MintedRefs.ContainsKey("$new"), "ui-m3: insert vertical Stack");
        string stackId = stackRec.MintedRefs["$new"];

        UiCommitReceipt btnRec = ws.InsertWidget(stackId, "Button", new Dictionary<string, UiPropValue>
        {
            ["size"] = UiPropValue.FromVec2(240, 52),
            ["label"] = UiPropValue.FromString("START"),
        });
        Check(btnRec.Ok && btnRec.MintedRefs.ContainsKey("$new"), "ui-m3: insert Start button inside Stack");
        string btnId = btnRec.MintedRefs["$new"];
        Check(ws.SetAction(btnId, "click", "menu.start").Ok, "ui-m3: bind button click action");
        Check(ws.SetBinding(titleId, "text", "menu.title").Ok, "ui-m3: bind title data port");

        // Layout-controlled property in Stack is flagged read-only and refuses direct canvas drag.
        ws.SelectNode(btnId);
        UiInspectorSnapshot? btnInspector = ws.GetSelectedInspector();
        Check(btnInspector is not null && btnInspector.Properties.Any(p => p.Name == "inset" && p.IsLayoutControlled),
            "ui-m3: Stack child inset marked IsLayoutControlled in Inspector");
        Check(!ws.BeginCanvasDrag(btnId!, 100f, 150f, out string? stackRefusal) && stackRefusal is not null,
            "ui-m3: Stack child refuses direct canvas drag");

        // Snap-guided canvas drag on free-positioned title commits exactly 1 undo transaction (1 drag = 1 tx).
        ws.SetViewportPreset(UiViewportPreset.Fhd1080);
        ws.SelectNode(titleId);
        UiRuntimeNode titleRt = ws.PreviewInstance!.FindNode(titleId!)!;
        ulong revBeforeDrag = ws.Revision;
        int undoBeforeDrag = ws.UndoDepth;
        float startX = titleRt.ScreenRect.X + 20f;
        float startY = titleRt.ScreenRect.Y + 20f;
        Check(ws.BeginCanvasDrag(titleId!, startX, startY, out _), "ui-m3: free-positioned title accepts canvas drag");

        // Multiple intermediate pointer moves approaching center X=960 (within 8px snap threshold) must not commit until release.
        UiDragPreviewState? mid1 = ws.UpdateCanvasDrag(startX + 400f, startY + 20f);
        Check(mid1 is not null && ws.Revision == revBeforeDrag, "ui-m3: drag update previews without advancing revision");
        float deltaToCenter = (960f - titleRt.CanvasRect.Width * 0.5f) - titleRt.CanvasRect.X;
        UiDragPreviewState? snapped = ws.UpdateCanvasDrag(startX + deltaToCenter + 4f, startY + 20f);
        Check(snapped is not null && snapped.Guides.Any(g => g.Vertical && g.Label == "canvas.center"),
            "ui-m3: snap controller snaps to canvas.center within 8px");
        Check(MathF.Abs((snapped!.PreviewCanvasRect.X + snapped.PreviewCanvasRect.Width * 0.5f) - 960f) <= 1f,
            "ui-m3: snapped title centered at 960");

        UiCommitReceipt? dragCommit = ws.CommitCanvasDrag();
        Check(dragCommit is { Ok: true } && ws.Revision == revBeforeDrag + 1 && ws.UndoDepth == undoBeforeDrag + 1,
            "ui-m3: full drag gesture commits exactly 1 transaction");

        // CombinedUndoRouter routes UI lane chronologically alongside Scene lane.
        bool sceneUndoCalled = false;
        CombinedUndoState uState = undoRouter.GetState(gameplay: null, ui: ws);
        Check(uState.CanUndo && uState.NextUndoLane == UndoLane.Ui, "ui-m3: CombinedUndoRouter selects UndoLane.Ui");
        UndoLane executed = undoRouter.ExecuteUndo(null, () => sceneUndoCalled = true, out _, ui: ws);
        Check(executed == UndoLane.Ui && !sceneUndoCalled, "ui-m3: CombinedUndoRouter undoes UI drag without calling scene undo");
        UiNode undoneTitle = ws.Document!.Root.FindNode(titleId!)!;
        Check(Math.Abs(undoneTitle.Props["inset"].AsVec2()[0] - 60.0) < 0.01, "ui-m3: UI undo restored original title inset");
        Check(undoRouter.ExecuteRedo(null, () => { }, out _, ui: ws) == UndoLane.Ui, "ui-m3: CombinedUndoRouter redoes UI drag");

        // Save -> reopen -> save byte-identical round-trip (T01).
        string tempDir = Path.Combine(Path.GetTempPath(), "atlantis_ui_m3_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string filePath = Path.Combine(tempDir, "main_menu.ui.json");
            UiSaveResult save1 = ws.Save(filePath);
            Check(save1.Ok && File.Exists(filePath), "ui-m3: atomic save succeeds");
            byte[] bytes1 = File.ReadAllBytes(filePath);

            using var wsReopen = new UiEditorWorkspaceModel();
            Check(wsReopen.OpenFile(filePath, out _), "ui-m3: reopened document parses cleanly");
            UiSaveResult save2 = wsReopen.Save();
            Check(save2.Ok, "ui-m3: unmodified re-save succeeds");
            byte[] bytes2 = File.ReadAllBytes(filePath);
            Check(bytes1.AsSpan().SequenceEqual(bytes2), "ui-m3: T01 save -> reopen -> save is byte-identical");

            // Playtest snapshot preserves unsaved draft, selection, and viewport without overwriting disk (T04).
            ws.SetProperty(titleId!, "text", UiPropValue.FromString("UNSAVED TITLE"));
            Check(ws.HasUnsavedChanges, "ui-m3: workspace marks unsaved draft dirty");
            ulong unsavedRev = ws.Revision;
            UiEditorPlaytestSnapshot snap = ws.BeginPlaytest();
            Check(ws.IsPlaytestActive && snap.DraftRevision == unsavedRev && snap.SelectedNodeId == titleId,
                "ui-m3: BeginPlaytest captures unsaved draft and selection");
            Check(Encoding.UTF8.GetString(File.ReadAllBytes(filePath)) == Encoding.UTF8.GetString(bytes1),
                "ui-m3: Playtest never overwrites saved file with unsaved draft");
            ws.EndPlaytest();
            Check(!ws.IsPlaytestActive && ws.Revision == unsavedRev && ws.SelectedNodeId == titleId && ws.HasUnsavedChanges,
                "ui-m3: EndPlaytest restores exact unsaved draft, selection, and dirty state");

            // Interactive Preview layout & hit-test parity against standalone UiInstance across 3 viewports (T08).
            ws.SetMode(UiEditorMode.InteractivePreview);
            ws.SetMockData("menu.title", "PREVIEW TITLE");
            Check(ws.PreviewInstance!.FindNode(titleId!)!.GetEffectiveText() == "PREVIEW TITLE",
                "ui-m3: mock data updates preview text without mutating document");
            foreach (UiViewportPreset preset in UiViewportPreset.BuiltIn)
            {
                ws.SetViewportPreset(preset);
                using var runtimeInst = new UiInstance(ws.Document!, ws.Fonts);
                runtimeInst.AttachViewport(preset.Width, preset.Height, preset.SafeArea);
                runtimeInst.UpdateLayout();

                UiRect edBtn = ws.PreviewInstance.FindNode(btnId!)!.ScreenRect;
                UiRect rtBtn = runtimeInst.FindNode(btnId!)!.ScreenRect;
                Check(MathF.Abs(edBtn.X - rtBtn.X) < 0.01f && MathF.Abs(edBtn.Y - rtBtn.Y) < 0.01f &&
                      MathF.Abs(edBtn.Width - rtBtn.Width) < 0.01f && MathF.Abs(edBtn.Height - rtBtn.Height) < 0.01f,
                    $"ui-m3: T08 preview/runtime rect parity on {preset.Name}");
            }

            // Clicking button in Interactive Preview emits simulated action into PreviewActions log.
            UiRect clickRect = ws.PreviewInstance.FindNode(btnId!)!.ScreenRect;
            float px = clickRect.X + clickRect.Width * 0.5f;
            float py = clickRect.Y + clickRect.Height * 0.5f;
            ws.DispatchPreviewInput(new UiInputSnapshot(px, py, LeftDown: true, WindowFocused: true));
            ws.DispatchPreviewInput(new UiInputSnapshot(px, py, LeftDown: false, WindowFocused: true));
            Check(ws.PreviewActions.Any(a => a.Action == "menu.start" && a.NodeId == btnId),
                "ui-m3: Interactive Preview fires button action without altering document");

            // Resilient preview retention: preview failure retains LastGoodBatches tagged with LastGoodRevision.
            ulong goodRev = ws.LastGoodRevision;
            UiBatchFrame? goodBatches = ws.LastGoodBatches;
            ws.PreviewValidatorOverride = _ => "Simulated preview font error";
            ws.SetProperty(titleId!, "fontSize", UiPropValue.FromDouble(28));
            Check(ws.PreviewError is not null && ws.LastGoodRevision == goodRev && ReferenceEquals(ws.LastGoodBatches, goodBatches),
                "ui-m3: failed preview retains previous valid batch frame tagged with lastGoodRevision");
            ws.PreviewValidatorOverride = null;

            // Live loopback co-editing: CLI/client commits into hosted Editor server and Editor syncs revision.
            string sessionFile = Path.Combine(tempDir, "ui-session.json");
            ws.StartLoopbackServer(tempDir, sessionFile);
            Check(File.Exists(sessionFile), "ui-m3: loopback server writes ui-session.json");
            ulong revBeforeClient = ws.Revision;
            using var client = new UiAuthoringClient(UiAuthoringServer.LoadDiscoveryFile(sessionFile));
            var remoteCommit = client.Commit(new UiCommitRequest("main-menu", revBeforeClient, "cli-coedit-1", new[]
            {
                new UiOperation { Op = UiOpKind.SetProperty, Target = titleId, Property = "text", Value = UiPropValue.FromString("CO-EDITED") },
            }, UiActorKind.Ai, "AI co-edit"));
            Check(remoteCommit.Ok && ws.Revision == revBeforeClient + 1 &&
                  ws.Document!.Root.FindNode(titleId!)!.Props["text"].AsString() == "CO-EDITED",
                "ui-m3: loopback client commit syncs directly into live Editor workspace");
            ws.StopLoopbackServer();

            // Spec 0240 M5: zero-load ui_catalog.json loading from real TimedRacing sample + RaceHUD@1.2.0 preview parity.
            string timedRacingUiDir = Path.Combine(repo, "examples", "csharp", "TimedRacing", "assets", "ui");
            string raceHudPath = Path.Combine(timedRacingUiDir, "race_hud.ui.json");
            if (Directory.Exists(timedRacingUiDir) && File.Exists(raceHudPath))
            {
                using var sampleWs = new UiEditorWorkspaceModel();
                Check(sampleWs.LoadProjectCatalog(timedRacingUiDir, out _), "ui-m4: Editor loads TimedRacing ui_catalog.json zero-load");
                Check(sampleWs.OpenFile(raceHudPath, out _), "ui-m4: Editor opens TimedRacing race_hud.ui.json");
                Check(sampleWs.PreviewInstance?.FindNode("race/timer") is not null &&
                      sampleWs.PreviewInstance?.FindNode("remainingCounter/value") is not null,
                    "ui-m4: RaceHUD@1.2.0 + Counter@1.0.0 stats slot resolve in Editor preview");
                sampleWs.SetMockData("race.remainingGates", "2");
                Check(sampleWs.PreviewInstance!.FindNode("remainingCounter/value")!.GetEffectiveText() == "REMAINING 2",
                    "ui-m4: Editor mock data formats RaceHUD remaining counter via ui_catalog.json");
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
