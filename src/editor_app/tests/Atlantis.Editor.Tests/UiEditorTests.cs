using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Atlantis.Editor.Model;
using Atlantis.Editor.Model.UiEditor;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Animations;
using Atlantis.Ui.Core.Bindings;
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
            ws.Session.Policy = new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: false);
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

            // Spec 0242 M5: zero-load ui_catalog.json loading from real TimedRacing sample + RaceHUD@1.2.0 preview parity.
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

            // Spec 0249 M7 P1-04 & P1-05: cold-start OpenFile auto-discovers ui_catalog.json and emits real textured .afont atlas handles.
            if (Directory.Exists(timedRacingUiDir) && File.Exists(raceHudPath))
            {
                using var coldWs = new UiEditorWorkspaceModel();
                Check(coldWs.OpenFile(raceHudPath, out var coldDiags) && !coldDiags.Any(d => d.Code == UiErrorCode.MissingComponent),
                    "ui-m7(P1-04): cold-start OpenFile auto-loads ui_catalog.json with zero MissingComponent errors");
                Check(coldWs.PreviewInstance?.FindNode("race/timer") is not null &&
                      coldWs.PreviewInstance?.FindNode("remainingCounter/value") is not null,
                    "ui-m7(P1-04): cold-start RaceHUD timer and counter resolve without pre-calling LoadProjectCatalog");
                Check(coldWs.LastGoodBatches is { } batches &&
                      batches.Batches.ToArray().Any(b => b.TextureHandle > 0u && coldWs.TryGetTexturePath(b.TextureHandle, out string texPath) && File.Exists(texPath)),
                    "ui-m7(P1-05): Editor canvas batches bind real baked .afont PNG atlas handles");

                // Scenario A: EN / zh-CN runtime preview uses auto-discovered OFL font with zero MissingGlyph warnings.
                using var zhInst = new UiInstance(coldWs.Document!, coldWs.ProjectCatalog!.Fonts, catalog: coldWs.ProjectCatalog, locale: "zh-CN");
                zhInst.AttachViewport(1280, 720);
                zhInst.UpdateLayout();
                Check(!zhInst.Diagnostics.Any(d => d.Code == UiErrorCode.MissingGlyph),
                    "ui-m7(Scenario A): RaceHUD zh-CN preview renders with zero MissingGlyph diagnostics");

                // Switching to a standalone file outside the project clears stale catalog cleanly.
                Check(coldWs.OpenFile(filePath, out _) && coldWs.ProjectCatalog is null,
                    "ui-m7(P1-04): opening standalone document outside project clears stale project catalog");
            }

            // Spec 0249 M7 P1-01: drag baseline OCC refuses stale release without overwriting concurrent AI edit.
            {
                using var occWs = new UiEditorWorkspaceModel();
                occWs.NewDocument("occ-drag", 1280, 720);
                var ins = occWs.InsertWidget("root", "Button", new()
                {
                    ["anchor"] = UiPropValue.FromString("topLeft"),
                    ["inset"] = UiPropValue.FromVec2(0, 0),
                    ["size"] = UiPropValue.FromVec2(140, 44),
                    ["label"] = UiPropValue.FromString("BTN"),
                });
                string occBtnId = ins.MintedRefs["$new"];
                Check(occWs.BeginCanvasDrag(occBtnId, 20f, 20f, out _), "ui-m7(P1-01): drag started at baseline revision");
                occWs.UpdateCanvasDrag(120f, 120f);

                // Concurrent AI moves the same button to (400, 200) before human releases drag.
                occWs.Session.Policy = new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: false);
                var aiMove = occWs.Session.Commit(new UiCommitRequest("occ-drag", occWs.Revision, "ai-concurrent-move", new[]
                {
                    new UiOperation { Op = UiOpKind.SetProperty, Target = occBtnId, Property = "inset", Value = UiPropValue.FromVec2(400, 200) },
                }, UiActorKind.Ai, "AI move"));
                Check(aiMove.Ok, "ui-m7(P1-01): concurrent AI move succeeds");

                int undoDepthBeforeRelease = occWs.UndoDepth;
                UiCommitReceipt? dragRes = occWs.CommitCanvasDrag();
                Check(dragRes is not null && !dragRes.Ok && dragRes.Diagnostics.Any(d => d.Code == UiErrorCode.StaleRevision),
                    "ui-m7(P1-01): releasing stale drag returns StaleRevision");
                Check(occWs.UndoDepth == undoDepthBeforeRelease, "ui-m7(P1-01): refused drag does not enter undo history");
                var pos = occWs.Document!.Root.FindNode(occBtnId)!.Props["inset"].AsVec2();
                Check(Math.Abs(pos[0] - 400.0) < 0.5 && Math.Abs(pos[1] - 200.0) < 0.5,
                    "ui-m7(P1-01): concurrent AI position (400, 200) preserved intact");
            }

            // Spec 0249 M7 P0-02: UI-thread dispatcher marshals background loopback commits and isolates subscriber errors.
            {
                using var asyncWs = new UiEditorWorkspaceModel();
                asyncWs.Session.Policy = new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: false);
                asyncWs.NewDocument("async-notify", 1280, 720);
                int marshaledCalls = 0;
                Action faultHandler = () => throw new InvalidOperationException("Simulated Avalonia panel fault");
                asyncWs.SetUiThreadDispatcher(act => { marshaledCalls++; act(); });
                string asyncSession = Path.Combine(tempDir, "async-session.json");
                asyncWs.StartLoopbackServer(tempDir, asyncSession);
                asyncWs.StateChanged += faultHandler;
                using var asyncClient = new UiAuthoringClient(UiAuthoringServer.LoadDiscoveryFile(asyncSession));
                var req = new UiCommitRequest("async-notify", 1, "async-req-1", new[]
                {
                    new UiOperation { Op = UiOpKind.Insert, Parent = "root", NodeType = "Text", Ref = "$t" },
                }, UiActorKind.Ai);
                var r = asyncClient.Commit(req);
                var rRetry = asyncClient.Commit(req);
                Check(r.Ok && r.Revision == 2 && rRetry.Ok && rRetry.ReplayedFromCache && rRetry.Revision == 2 && marshaledCalls >= 1,
                    "ui-m7(P0-02): loopback commit returns ok=true r2, replays cached r2, and marshals sync via UI-thread dispatcher even when listener throws");
                asyncWs.StateChanged -= faultHandler;
                asyncWs.StopLoopbackServer();
            }

            // Spec 0250 R1: studio workspace state (Locale, ShowGrid, ZoomFactor, ProjectScreenFiles, InsertComponent).
            if (Directory.Exists(timedRacingUiDir) && File.Exists(raceHudPath))
            {
                using var studioWs = new UiEditorWorkspaceModel();
                Check(studioWs.OpenFile(raceHudPath, out _), "ui-0250: opens TimedRacing race_hud.ui.json");
                Check(studioWs.ProjectScreenFiles.Count >= 4 &&
                      studioWs.ProjectScreenFiles.Any(static p => p.EndsWith("race_hud.ui.json", StringComparison.OrdinalIgnoreCase)),
                    "ui-0250: ProjectScreenFiles lists discovered project *.ui.json tabs");
                string pauseEn = studioWs.PreviewInstance!.FindNode("race/pause")!.GetEffectiveText();
                studioWs.SetLocale("zh-CN");
                string pauseZh = studioWs.PreviewInstance!.FindNode("race/pause")!.GetEffectiveText();
                Check(studioWs.Locale == "zh-CN" && pauseZh != pauseEn,
                    "ui-0250: SetLocale switches live preview localization cleanly");
                studioWs.SetShowGrid(false);
                studioWs.SetZoomFactor(5.0);
                Check(!studioWs.ShowGrid && studioWs.ZoomFactor == 2.0, "ui-0250: ShowGrid and ZoomFactor clamp correctly");
                studioWs.SetZoomFactor(null);
                Check(studioWs.ZoomFactor is null, "ui-0250: ZoomFactor resets to Fit (null)");

                studioWs.NewDocument("comp-insert-test", 1280, 720);
                UiCommitReceipt menuBtnRec = studioWs.InsertComponent("root", "MenuButton@1.0.0");
                Check(menuBtnRec.Ok && menuBtnRec.MintedRefs.ContainsKey("$new") && studioWs.SelectedNodeId == menuBtnRec.MintedRefs["$new"],
                    "ui-0250: InsertComponent creates and selects MenuButton@1.0.0");
                // Spec 0254 (72-P0-03): ambiguous Counter@1.0.0 without explicit binding fails cleanly; explicit binding succeeds in 1 tx.
                int childrenBeforeAmbig = studioWs.Document!.Root.Children.Count;
                UiCommitReceipt ambigCounter = studioWs.InsertComponent("root", "Counter@1.0.0");
                Check(!ambigCounter.Ok && ambigCounter.Diagnostics.Any(d => d.Code == UiErrorCode.MissingBinding) &&
                      studioWs.Document!.Root.Children.Count == childrenBeforeAmbig,
                    "ui-0254(72-P0-03): InsertComponent refuses ambiguous required Counter@1.0.0 binding with 0 nodes created");
                UiCommitReceipt counterRec = studioWs.InsertComponent("root", "Counter@1.0.0",
                    bindings: new Dictionary<string, string>(StringComparer.Ordinal) { ["value"] = "race.remainingGates" });
                Check(counterRec.Ok && counterRec.MintedRefs.ContainsKey("$new") && studioWs.SelectedNodeId == counterRec.MintedRefs["$new"],
                    "ui-0254(72-P0-03): InsertComponent with explicit race.remainingGates binding succeeds in 1 tx");

                // Spec 0252 B1: canvas pick, Inspector projection, drag-snap OCC, and override reset on expanded component part (race/timer).
                using var partWs = new UiEditorWorkspaceModel();
                Check(partWs.OpenFile(raceHudPath, out _), "ui-0252(B1): opens race_hud.ui.json");
                string compPath = Path.Combine(timedRacingUiDir, "components", "RaceHUD.ui_component.json");
                string compBefore = File.ReadAllText(compPath);
                UiRect timerRectBefore = partWs.PreviewInstance!.FindNode("race/timer")!.ScreenRect;
                string? picked = partWs.PickNodeAtScreenPoint(timerRectBefore.X + 20f, timerRectBefore.Y + 12f);
                Check(picked == "race/timer" && partWs.SelectedNodeId == "race/timer", "ui-0252(B1): clicking timer selects expanded part 'race/timer'");
                UiInspectorSnapshot? partSnap = partWs.GetSelectedInspector();
                Check(partSnap is not null && partSnap.TargetInstanceId == "race" && partSnap.TargetPartId == "timer" &&
                      partSnap.Properties.Any(p => p.Name == "anchor") && partSnap.Properties.Any(p => p.Name == "inset"),
                    "ui-0252(B1): Inspector projects 'race/timer' template part fields cleanly");
                Check(partWs.BeginCanvasDrag("race/timer", timerRectBefore.X + 20f, timerRectBefore.Y + 12f, out string? partRefusal) && partRefusal is null,
                    "ui-0252(B1): BeginCanvasDrag succeeds on free-positioned template part 'race/timer'");
                partWs.UpdateCanvasDrag(timerRectBefore.X + 220f, timerRectBefore.Y + 32f);
                UiCommitReceipt? partDragRec = partWs.CommitCanvasDrag();
                Check(partDragRec is not null && partDragRec.Ok && partDragRec.Revision == 2,
                    "ui-0252(B1): dragging 'race/timer' commits single instance-override transaction r2");
                Check(partWs.SelectedNodeId == "race/timer", "ui-0252(B1): 'race/timer' remains selected after commit");
                UiRect timerRectAfter = partWs.PreviewInstance!.FindNode("race/timer")!.ScreenRect;
                Check(timerRectAfter.X > timerRectBefore.X + 150f, "ui-0252(B1): 'race/timer' screen rect moved after drag");
                Check(File.ReadAllText(compPath) == compBefore, "ui-0252(B1): shared RaceHUD.ui_component.json template untouched");
                UiCommitReceipt resetPart = partWs.ResetProperty("race/timer", "inset");
                Check(resetPart.Ok && !partWs.Document!.Root.Overrides.ContainsKey("timer"),
                    "ui-0252(B1): ResetProperty on 'race/timer' removes instance override");

                // Spec 0252 B2 + Spec 0254 (72-P0-03): slot discovery, explicit Counter@1.0.0 binding, ExtractSelectionToComponent.
                Check(partWs.GetAvailableSlots("race").Contains("stats"), "ui-0252(B2): GetAvailableSlots exposes 'stats' on RaceHUD@1.2.0");
                string existingCounterId = partWs.Document!.Root.Slots["stats"][0].Id;
                partWs.DeleteNode(existingCounterId);
                IReadOnlyList<UiRequiredBindingCandidate> counterCands = partWs.GetRequiredBindingCandidates("Counter@1.0.0");
                Check(counterCands.Count == 1 && counterCands[0].BindingPort == "value" && counterCands[0].UniqueDefaultPort is null &&
                      counterCands[0].CompatiblePorts.Any(static p => p.Name == "race.remainingGates") &&
                      counterCands[0].CompatiblePorts.Any(static p => p.Name == "race.lapSeconds"),
                    "ui-0254(72-P0-03): GetRequiredBindingCandidates flags ambiguous numeric Counter.value ports");
                UiCommitReceipt slotAmbig = partWs.InsertComponent("race", "Counter@1.0.0");
                Check(!slotAmbig.Ok && slotAmbig.Diagnostics.Any(d => d.Code == UiErrorCode.MissingBinding) &&
                      partWs.Document!.Root.Slots["stats"].Count == 0,
                    "ui-0254(72-P0-03): Counter@1.0.0 without explicit binding refused with 0 slot children");
                UiCommitReceipt slotIns = partWs.InsertComponent("race", "Counter@1.0.0",
                    props: new Dictionary<string, UiPropValue> { ["labelKey"] = UiPropValue.FromString("race.remaining") },
                    bindings: new Dictionary<string, string>(StringComparer.Ordinal) { ["value"] = "race.remainingGates" });
                Check(slotIns.Ok && partWs.Document!.Root.Slots["stats"].Count == 1,
                    "ui-0254(72-P0-03): explicit Counter@1.0.0 binding onto RaceHUD 'stats' succeeds in 1 tx");
                partWs.SetMockData("race.remainingGates", "2");
                string insCounterId = slotIns.MintedRefs["$new"];
                Check(partWs.PreviewInstance!.FindNode($"{insCounterId}/value")!.GetEffectiveText() == "REMAINING 2",
                    "ui-0254(72-P0-03): bound Counter@1.0.0 displays EN 'REMAINING 2'");
                partWs.SetLocale("zh-CN");
                Check(partWs.PreviewInstance!.FindNode($"{insCounterId}/value")!.GetEffectiveText() == "剩余 2",
                    "ui-0254(72-P0-03): bound Counter@1.0.0 displays zh-CN '剩余 2'");
                partWs.SetLocale("en");

                // Spec 0254 (72-P0-01 & 72-P0-02): multi-tab draft/history isolation + live scoped AI authorization.
                string pauseMenuPath = Path.Combine(timedRacingUiDir, "pause_menu.ui.json");
                using var m72Ws = new UiEditorWorkspaceModel();
                Check(m72Ws.OpenOrActivateFile(raceHudPath, out _), "ui-0254(72-P0-01): open race_hud.ui.json");
                UiRect origTimer = m72Ws.PreviewInstance!.FindNode("race/timer")!.ScreenRect;
                m72Ws.SelectNode("race/timer");
                Check(m72Ws.BeginCanvasDrag("race/timer", origTimer.X + 20f, origTimer.Y + 12f, out _), "ui-0254(72-P0-01): begin drag race/timer");
                m72Ws.UpdateCanvasDrag(origTimer.X + 240f, origTimer.Y + 20f);
                UiCommitReceipt? m72Drag = m72Ws.CommitCanvasDrag();
                Check(m72Drag is { Ok: true, Revision: 2 } && m72Ws.HasUnsavedChanges, "ui-0254(72-P0-01): race_hud reaches dirty r2");
                UiRect movedTimer = m72Ws.PreviewInstance!.FindNode("race/timer")!.ScreenRect;
                string raceDocId = m72Ws.DocumentId!;

                // Grant AI authorization on race_hud selected target, then switch tab to pause_menu.
                Check(m72Ws.SetAiAuthorization(UiAiAuthorizationMode.SelectedTarget, allowDiskSave: false),
                    "ui-0254(72-P0-02): grant SelectedTarget AI auth on race/timer");
                Check(m72Ws.AiAuthorizedDocumentId == raceDocId && !m72Ws.AiDiskSaveAuthorized &&
                      m72Ws.GetAiAuthorizationSummary().Contains("race/timer", StringComparison.Ordinal),
                    "ui-0254(72-P0-02): auth summary reflects active document and selected target");

                Check(m72Ws.OpenOrActivateFile(pauseMenuPath, out _), "ui-0254(72-P0-01): open pause_menu.ui.json tab");
                Check(m72Ws.Revision == 1 && !m72Ws.HasUnsavedChanges && m72Ws.GetOpenTabs().Count == 2,
                    "ui-0254(72-P0-01): pause_menu opens clean at r1 while race_hud stays open");
                Check(m72Ws.GetAiAuthorizationSummary().StartsWith("Preview-Only", StringComparison.Ordinal),
                    "ui-0254(72-P0-02): switching to pause_menu does not transfer AI authorization");

                // Edit & undo pause_menu -> race_hud remains r2 with its own history!
                m72Ws.SetProperty(m72Ws.Document!.Root.Id, "opacity", UiPropValue.FromDouble(0.85));
                Check(m72Ws.Undo(out _), "ui-0254(72-P0-01): undo in pause_menu succeeds");

                // Switch back to race_hud -> r2, dirty, selection, rect, and 1 history entry ALL preserved!
                Check(m72Ws.OpenOrActivateFile(raceHudPath, out _), "ui-0254(72-P0-01): switch back to race_hud");
                Check(m72Ws.DocumentId == raceDocId && m72Ws.Revision == 2 && m72Ws.HasUnsavedChanges &&
                      m72Ws.SelectedNodeId == "race/timer" && m72Ws.GetHistory().Count == 1,
                    "ui-0254(72-P0-01): race_hud preserved r2, dirty state, selection, and history across tab switch");
                Check(MathF.Abs(m72Ws.PreviewInstance!.FindNode("race/timer")!.ScreenRect.X - movedTimer.X) < 0.5f,
                    "ui-0254(72-P0-01): race/timer moved position preserved across tab switch");

                // Dirty close refused without forceDiscard; repeated NewDocument produces unique IDs.
                Check(!m72Ws.CloseDocument(raceDocId, forceDiscard: false), "ui-0254(72-P0-01): dirty close refused when forceDiscard=false");
                m72Ws.NewDocument("untitled-ui");
                string u1 = m72Ws.DocumentId!;
                m72Ws.NewDocument("untitled-ui");
                string u2 = m72Ws.DocumentId!;
                Check(u1 == "untitled-ui" && u2 == "untitled-ui-2", "ui-0254(72-P0-01): repeated NewDocument allocates unique IDs");
                m72Ws.RevokeAiAuthorization();
                Check(!m72Ws.Session.Policy.AllowAiDraftWrites && !m72Ws.AiDiskSaveAuthorized, "ui-0254(72-P0-02): RevokeAiAuthorization restores Preview-Only");
                Check(m72Ws.CloseDocument(raceDocId, forceDiscard: true), "ui-0254(72-P0-01): dirty close succeeds with forceDiscard=true");

                // Spec 0254 (72-P1-01): transactional .afont.json + PNG page import & rollback on missing page / raw .ttf.
                string impProj = Path.Combine(tempDir, "imp_project");
                string impSrc = Path.Combine(tempDir, "imp_src");
                Directory.CreateDirectory(impProj);
                Directory.CreateDirectory(impSrc);
                string initImpCat = """{"schema":"atlantis.ui_catalog/1","dataPorts":[],"actions":[],"fonts":[]}""" + "\n";
                File.WriteAllText(Path.Combine(impProj, "ui_catalog.json"), initImpCat, new UTF8Encoding(false));
                string realFontDir = Path.Combine(timedRacingUiDir, "fonts");
                string realAfont = Directory.GetFiles(realFontDir, "*.afont.json")[0];
                string realAfontName = Path.GetFileName(realAfont);
                File.Copy(realAfont, Path.Combine(impSrc, realAfontName));
                // Missing PNG page -> must fail & roll back cleanly!
                using var impWs = new UiEditorWorkspaceModel();
                Check(impWs.LoadProjectCatalog(impProj, out _), "ui-0254(72-P1-01): loaded empty import project");
                Check(!impWs.ImportAssetFile(Path.Combine(impSrc, realAfontName), "fonts", out _, out string? missErr) &&
                      !string.IsNullOrEmpty(missErr),
                    "ui-0254(72-P1-01): importing .afont.json with missing PNG page fails cleanly");
                Check(!File.Exists(Path.Combine(impProj, "fonts", realAfontName)) &&
                      File.ReadAllText(Path.Combine(impProj, "ui_catalog.json")) == initImpCat,
                    "ui-0254(72-P1-01): failed font import rolls back manifest and ui_catalog.json completely");
                // Raw .ttf refused with baker guidance.
                string fakeTtf = Path.Combine(impSrc, "raw.ttf");
                File.WriteAllBytes(fakeTtf, new byte[] { 0, 1, 0, 0 });
                Check(!impWs.ImportAssetFile(fakeTtf, "fonts", out _, out string? ttfErr) &&
                      ttfErr is not null && ttfErr.Contains("atlantis_font_baker", StringComparison.Ordinal),
                    "ui-0254(72-P1-01): raw .ttf rejected with atlantis_font_baker guidance");
                // Complete .afont.json + atlas PNGs imports transactionally & loads into ProjectCatalog.Fonts!
                foreach (string png in Directory.GetFiles(realFontDir, "*.png"))
                    File.Copy(png, Path.Combine(impSrc, Path.GetFileName(png)));
                Check(impWs.ImportAssetFile(Path.Combine(impSrc, realAfontName), "fonts", out string? relFont, out string? okErr) &&
                      okErr is null && relFont is not null && impWs.ProjectCatalog!.HasBakedFonts,
                    "ui-0254(72-P1-01): complete .afont.json + PNG atlas imports and reloads cleanly");

                // Spec 0254 Scenario A: minimal bilingual noSave/hasSave menu authored via workspace APIs without editing JSON.
                impWs.NewDocument("scen-a-menu", 1280, 720);
                var contRec = impWs.InsertWidget("root", "Button", new Dictionary<string, UiPropValue>
                {
                    ["anchor"] = UiPropValue.FromString("center"),
                    ["size"] = UiPropValue.FromVec2(240, 48),
                    ["labelKey"] = UiPropValue.FromString("menu.continue"),
                });
                string contId = contRec.MintedRefs["$new"];
                Check(impWs.SetCatalogLocalizationEntry("en", "menu.continue", "CONTINUE", out _) &&
                      impWs.SetCatalogLocalizationEntry("zh-CN", "menu.continue", "继续存档", out _),
                    "ui-0254(Scenario A): bilingual localization authored via SetCatalogLocalizationEntry");
                var saveCtrl = new Atlantis.Ui.Core.Controllers.UiControllerDefinition { Name = "saveState", DefaultPage = "noSave" };
                saveCtrl.Pages.AddRange(new[] { "noSave", "hasSave" });
                var gear = new Atlantis.Ui.Core.Controllers.UiControllerGear { Target = contId, Property = "visible" };
                gear.PageValues["noSave"] = UiPropValue.FromBool(false);
                gear.PageValues["hasSave"] = UiPropValue.FromBool(true);
                saveCtrl.Gears.Add(gear);
                Check(impWs.SetControllerDefinition(saveCtrl), "ui-0254(Scenario A): saveState controller authored via workspace API");
                impWs.SetLocale("zh-CN");
                impWs.SetPreviewControllerPage("saveState", "hasSave");
                Check(impWs.PreviewInstance!.FindNode(contId)!.IsVisible &&
                      impWs.PreviewInstance!.FindNode(contId)!.GetEffectiveText() == "继续存档",
                    "ui-0254(Scenario A): saveState=hasSave + zh-CN shows localized button");
                impWs.SetPreviewControllerPage("saveState", "noSave");
                Check(!impWs.PreviewInstance!.FindNode(contId)!.IsVisible,
                    "ui-0254(Scenario A): saveState=noSave hides Continue button");

                string b2Dir = Path.Combine(tempDir, "b2_project");
                Directory.CreateDirectory(b2Dir);
                File.WriteAllText(Path.Combine(b2Dir, "ui_catalog.json"), """{"schema":"atlantis.ui_catalog/1","dataPorts":[],"actions":[]}""");
                using var b2Ws = new UiEditorWorkspaceModel();
                Check(b2Ws.LoadProjectCatalog(b2Dir, out _), "ui-0252(B2): loaded temp catalog");
                b2Ws.NewDocument("b2-screen", 1280, 720);
                var cardRec = b2Ws.InsertWidget("root", "Panel");
                string cardId = cardRec.MintedRefs["$new"];
                Check(b2Ws.ExtractSelectionToComponent(cardId, "ActionCard", "1.0.0", replaceWithInstance: true, out string? savedCompPath, out _),
                    "ui-0252(B2): ExtractSelectionToComponent writes ActionCard.ui_component.json and replaces node with instance");
                Check(savedCompPath is not null && File.Exists(savedCompPath) &&
                      b2Ws.ProjectCatalog!.Components.TryGet("ActionCard@1.0.0", out _) &&
                      b2Ws.Document!.Root.Children[0].Component?.Specifier == "ActionCard@1.0.0",
                    "ui-0252(B2): extracted component registered in catalog and instantiated in document");

                // Spec 0252 C3: malformed target catalog fails OpenFile atomically without polluting previous TimedRacing workspace.
                string brokenDir = Path.Combine(tempDir, "broken_project");
                Directory.CreateDirectory(brokenDir);
                File.WriteAllText(Path.Combine(brokenDir, "ui_catalog.json"), "{ invalid json !!!");
                string brokenScreen = Path.Combine(brokenDir, "broken.ui.json");
                File.WriteAllText(brokenScreen, """{"schema":"atlantis.ui/1","id":"broken","canvas":{"reference":[1280,720],"fit":"contain","respectSafeArea":false},"root":{"id":"root","type":"Panel"}}""");
                ulong revBeforeBroken = partWs.Revision;
                string? docBeforeBroken = partWs.DocumentId;
                Check(!partWs.OpenFile(brokenScreen, out var brokenDiags) && brokenDiags.Any(d => d.Code == UiErrorCode.MalformedJson),
                    "ui-0252(C3): opening project with malformed ui_catalog.json fails with MalformedJson");
                Check(partWs.DocumentId == docBeforeBroken && partWs.Revision == revBeforeBroken && partWs.ProjectCatalog is not null &&
                      partWs.ProjectCatalog.Components.TryGet("RaceHUD@1.2.0", out _),
                    "ui-0252(C3): failed project switch preserves previous TimedRacing document and catalog intact");

                // Fixing malformed catalog allows clean switch to target project with target's own catalog.
                File.WriteAllText(Path.Combine(brokenDir, "ui_catalog.json"), """{"schema":"atlantis.ui_catalog/1","dataPorts":[],"actions":[]}""");
                Check(partWs.OpenFile(brokenScreen, out _) && partWs.DocumentId == "broken" &&
                      !partWs.ProjectCatalog!.Components.TryGet("RaceHUD@1.2.0", out _),
                    "ui-0252(C3): after fixing catalog, switch loads target catalog cleanly with zero leakage from previous project");
            }

            // Spec 0255 (UI-M8.1): manual Editor creation of Toggle, Slider, Dropdown, InputField, List & Grid + Inspector + Preview + T01 round-trip.
            {
                using var m81Ws = new UiEditorWorkspaceModel();
                m81Ws.NewDocument("m81-editor-settings", 1280, 720);
                UiCommitReceipt togRec = m81Ws.InsertWidget("root", "Toggle");
                UiCommitReceipt sldRec = m81Ws.InsertWidget("root", "Slider");
                UiCommitReceipt ddRec = m81Ws.InsertWidget("root", "Dropdown");
                UiCommitReceipt inpRec = m81Ws.InsertWidget("root", "InputField");
                UiCommitReceipt lstRec = m81Ws.InsertWidget("root", "List");
                UiCommitReceipt grdRec = m81Ws.InsertWidget("root", "Grid");
                Check(togRec.Ok && sldRec.Ok && ddRec.Ok && inpRec.Ok && lstRec.Ok && grdRec.Ok,
                    "ui-0255(M8.1): Editor inserts all 6 M8.1 widgets cleanly");

                string ddId = ddRec.MintedRefs["$new"];
                string inpId = inpRec.MintedRefs["$new"];
                string grdId = grdRec.MintedRefs["$new"];
                Check(m81Ws.SetProperty(ddId, "options", UiPropValue.FromStringList(new[] { "Low", "High", "Ultra" })).Ok,
                    "ui-0255(M8.1): Editor edits Dropdown StringList options");
                Check(m81Ws.SetAction(inpId, "change", "settings.search").Ok &&
                      m81Ws.SetAction(grdId, "select", "inv.select").Ok,
                    "ui-0255(M8.1): Editor binds InputField change and Grid select actions");

                m81Ws.SelectNode(ddId);
                UiInspectorSnapshot? ddSnap = m81Ws.GetSelectedInspector();
                Check(ddSnap is not null && ddSnap.Properties.Any(p => p.Name == "options" && p.Kind == UiPropKind.StringList),
                    "ui-0255(M8.1): Inspector projects Dropdown options as StringList");

                // Interactive preview drives InputField Chinese IME commit cleanly.
                m81Ws.SetMode(UiEditorMode.InteractivePreview);
                m81Ws.PreviewInstance!.SetFocus(inpId);
                m81Ws.DispatchPreviewInput(new UiInputSnapshot(0, 0, LeftDown: false, WindowFocused: true, ImePreedit: "beibao"));
                Check(m81Ws.PreviewActions.Count == 0, "ui-0255(M8.1): Editor preview IME preedit emits 0 actions");
                m81Ws.DispatchPreviewInput(new UiInputSnapshot(0, 0, LeftDown: false, WindowFocused: true, ImeCommit: "背包"));
                Check(m81Ws.PreviewActions.Count == 1 && m81Ws.PreviewInstance!.FindNode(inpId)!.GetEffectiveText() == "背包",
                    "ui-0255(M8.1): Editor preview IME commit emits 1 action with Chinese text");

                // Save -> reopen -> save byte-identical round-trip (T01).
                string m81Path = Path.Combine(tempDir, "m81_settings.ui.json");
                Check(m81Ws.Save(m81Path).Ok, "ui-0255(M8.1): save M8.1 screen");
                byte[] m81Bytes1 = File.ReadAllBytes(m81Path);
                using var m81Reopen = new UiEditorWorkspaceModel();
                Check(m81Reopen.OpenFile(m81Path, out _) && m81Reopen.Save().Ok, "ui-0255(M8.1): reopen and re-save succeeds");
                Check(m81Bytes1.AsSpan().SequenceEqual(File.ReadAllBytes(m81Path)),
                    "ui-0255(M8.1): M8.1 screen round-trips byte-identically");
            }

            // Spec 0258 (UI-M8.2): 4 built-in Chapter 19 viewports, canvas/model size-source summary, manual responsive build & conflict refusal.
            {
                Check(UiViewportPreset.BuiltIn.Count == 4 &&
                      UiViewportPreset.Narrow800.Width == 800f &&
                      UiViewportPreset.MobileSafe2340.SafeArea == new SafeAreaInsets(60f, 0f, 60f, 24f),
                    "ui-0258(M8.2): BuiltIn exposes all 4 Chapter 19 viewports with (60,0,60,24) mobile safe area");

                string m82Fixture = Path.Combine(repo, "tests", "csharp", "Atlantis.Ui.Tests", "Fixtures", "responsive_inventory.ui.json");
                string m82Copy = Path.Combine(tempDir, "responsive_inventory_copy.ui.json");
                File.Copy(m82Fixture, m82Copy, overwrite: true);

                using var m82Ws = new UiEditorWorkspaceModel();
                Check(m82Ws.OpenFile(m82Copy, out _), "ui-0258(M8.2): Editor opens responsive_inventory.ui.json cleanly");
                m82Ws.SelectNode("inventoryGrid");

                m82Ws.SetViewportPreset(UiViewportPreset.Narrow800);
                int cols800 = m82Ws.GetSelectedLayoutInfo()!.Value.EffectiveGridColumns;
                string sum800 = m82Ws.GetSelectedLayoutSummary()!;

                m82Ws.SetViewportPreset(UiViewportPreset.Fhd1080);
                int cols1920 = m82Ws.GetSelectedLayoutInfo()!.Value.EffectiveGridColumns;
                string sum1920 = m82Ws.GetSelectedLayoutSummary()!;

                Check(cols800 > 0 && cols1920 > cols800 && sum800.Contains("cols", StringComparison.Ordinal) && sum1920.Contains("ParentFill", StringComparison.Ordinal),
                    $"ui-0258(M8.2): Grid size-source summary & effective columns adapt 800->1920 ({cols800}->{cols1920}; {sum800} | {sum1920})");

                m82Ws.SelectNode("screenTitle");
                UiResolvedLayoutInfo titleInfo = m82Ws.GetSelectedLayoutInfo()!.Value;
                Check(titleInfo.HeightSource == UiSizeSource.Content && titleInfo.WidthSource == UiSizeSource.ParentFill,
                    "ui-0258(M8.2): selected title projects Content height and ParentFill width sources");

                // Manual creation of responsive header + autoColumns Grid + Inspector layout constraints + circular conflict refusal.
                using var manualM82 = new UiEditorWorkspaceModel();
                manualM82.NewDocument("m82-manual", 1280, 720);
                UiCommitReceipt hdrRec = manualM82.InsertWidget("root", "Panel", new Dictionary<string, UiPropValue>
                {
                    ["anchor"] = UiPropValue.FromString("stretchTop"),
                    ["inset"] = UiPropValue.FromVec4(16, 12, 16, 0),
                    ["heightMode"] = UiPropValue.FromString("content"),
                    ["padding"] = UiPropValue.FromVec4(10, 8, 10, 8),
                });
                Check(hdrRec.Ok, "ui-0258(M8.2): Editor inserts stretchTop content-height Panel");
                string hdrId = hdrRec.MintedRefs["$new"];
                manualM82.SelectNode(hdrId);
                UiInspectorSnapshot? hdrSnap = manualM82.GetSelectedInspector();
                Check(hdrSnap is not null &&
                      hdrSnap.Properties.Any(p => p.Name == "widthMode" && p.AllowedEnums is { Count: 4 }) &&
                      hdrSnap.Properties.Any(p => p.Name == "anchor" && p.AllowedEnums is { Count: 16 }),
                    "ui-0258(M8.2): Inspector projects 16 anchors and 4 sizing modes");

                // Circular heightMode='fill' inside content-height Panel refused cleanly with LayoutConflict.
                UiCommitReceipt badCirc = manualM82.InsertWidget(hdrId, "Panel", new Dictionary<string, UiPropValue>
                {
                    ["heightMode"] = UiPropValue.FromString("fill"),
                });
                Check(!badCirc.Ok && badCirc.Diagnostics.Any(d => d.Code == UiErrorCode.LayoutConflict),
                    "ui-0258(M8.2): Editor rejects mutual content<->fill layout conflict atomically");

                // Save -> reopen round-trip on responsive_inventory_copy (T01).
                byte[] beforeSave = File.ReadAllBytes(m82Copy);
                Check(m82Ws.Save().Ok, "ui-0258(M8.2): save responsive_inventory_copy succeeds");
                byte[] afterSave1 = File.ReadAllBytes(m82Copy);
                using var m82Reopen = new UiEditorWorkspaceModel();
                Check(m82Reopen.OpenFile(m82Copy, out _) && m82Reopen.Save().Ok, "ui-0258(M8.2): reopen & re-save succeeds");
                Check(afterSave1.AsSpan().SequenceEqual(File.ReadAllBytes(m82Copy)) && beforeSave.Length > 0,
                    "ui-0258(M8.2): responsive_inventory round-trips byte-identically");
            }

            // Spec 0259 (UI-M8.3): Editor component params, slots, overrides, 4-state controller switching, safe v1->v2 & breaking v2->v3 upgrade preview/commit.
            {
                string srcM83 = Path.Combine(repo, "tests", "csharp", "Atlantis.Ui.Tests", "Fixtures", "m83_components");
                string m83Dir = Path.Combine(tempDir, "m83_editor_proj");
                Directory.CreateDirectory(Path.Combine(m83Dir, "components"));
                File.Copy(Path.Combine(srcM83, "ui_catalog.json"), Path.Combine(m83Dir, "ui_catalog.json"));
                File.Copy(Path.Combine(srcM83, "inventory_equipment_m83.ui.json"), Path.Combine(m83Dir, "inventory_equipment_m83.ui.json"));
                foreach (string cf in Directory.GetFiles(Path.Combine(srcM83, "components"), "*.ui_component.json"))
                    File.Copy(cf, Path.Combine(m83Dir, "components", Path.GetFileName(cf)));

                using var m83Ws = new UiEditorWorkspaceModel();
                Check(m83Ws.OpenFile(Path.Combine(m83Dir, "inventory_equipment_m83.ui.json"), out _),
                    "ui-0259(M8.3): Editor opens M8.3 Inventory/Equipment component screen cleanly");
                m83Ws.SelectNode("invSlot0");
                UiInspectorSnapshot? invSnap = m83Ws.GetSelectedInspector();
                Check(invSnap is not null && invSnap.IsComponentInstance &&
                      invSnap.ComponentSpecifier == "ItemSlot@1.0.0" &&
                      invSnap.Properties.Count == 4 &&
                      invSnap.Slots is { Count: 1 } && invSnap.Slots[0].ChildIds.Contains("invSlot0Qty") &&
                      invSnap.PartOverrides is { Count: 2 } &&
                      invSnap.Controllers is { Count: 1 } && invSnap.Controllers[0].Pages.Count == 4 &&
                      invSnap.UpgradePreviews is { Count: 2 },
                    "ui-0259(M8.3): Inspector projects component params, slots, part overrides, 4-page controller, and v2/v3 upgrade previews");

                // Live controller page switching across all 4 states without copying component!
                Check(m83Ws.SetPreviewControllerPage("invSlot0/slotState", "disabled") &&
                      m83Ws.PreviewInstance!.FindNode("invSlot0/frame")!.IsDisabled,
                    "ui-0259(M8.3): switching invSlot0/slotState -> disabled disables frame interactively");
                Check(m83Ws.SetPreviewControllerPage("invSlot0/slotState", "equipped") &&
                      m83Ws.PreviewInstance!.FindNode("invSlot0/badge")!.GetEffectiveText() == "EQP",
                    "ui-0259(M8.3): switching invSlot0/slotState -> equipped displays EQP badge");

                // Editing single instance parameter leaves sibling equipWeapon & template untouched!
                Check(m83Ws.SetProperty("invSlot0", "slotLabel", UiPropValue.FromString("Steel Blade")).Ok &&
                      m83Ws.PreviewInstance!.FindNode("invSlot0/title")!.GetEffectiveText() == "Steel Blade" &&
                      m83Ws.PreviewInstance!.FindNode("equipWeapon/title")!.GetEffectiveText() == "Sunblade",
                    "ui-0259(M8.3): editing single instance parameter preserves template and sibling instances");

                // Safe upgrade v1 -> v2 preserves overrides & slots; breaking v2 -> v3 refused keeping v2!
                Check(m83Ws.UpgradeComponentInstance("invSlot0", "ItemSlot@2.0.0").Ok &&
                      m83Ws.Document!.Root.FindNode("invSlot0")!.Component!.Specifier == "ItemSlot@2.0.0" &&
                      m83Ws.Document!.Root.FindNode("invSlot0")!.Overrides.ContainsKey("badge"),
                    "ui-0259(M8.3): Editor safe upgrade v1->v2 commits separately and preserves overrides");
                UiCommitReceipt badV3 = m83Ws.UpgradeComponentInstance("invSlot0", "ItemSlot@3.0.0");
                Check(!badV3.Ok &&
                      badV3.Diagnostics.Any(d => d.Code == UiErrorCode.UpgradePartRemoved && d.PartId == "badge") &&
                      badV3.Diagnostics.Any(d => d.Code == UiErrorCode.UpgradeSlotRemoved && d.Slot == "overlay") &&
                      m83Ws.Document!.Root.FindNode("invSlot0")!.Component!.Specifier == "ItemSlot@2.0.0",
                    "ui-0259(M8.3): Editor breaking upgrade v2->v3 lists conflicts and keeps ItemSlot@2.0.0");
            }

            // Spec 0260 (UI-M8.4): Editor Window/Popup/Modal/Tooltip palette insert, Inspector projection, Playtest modal blocking & Tooltip click-through.
            {
                string srcM84 = Path.Combine(repo, "tests", "csharp", "Atlantis.Ui.Tests", "Fixtures", "m84_overlays");
                string m84Dir = Path.Combine(tempDir, "m84_editor_proj");
                Directory.CreateDirectory(m84Dir);
                File.Copy(Path.Combine(srcM84, "ui_catalog.json"), Path.Combine(m84Dir, "ui_catalog.json"));
                string m84DocPath = Path.Combine(m84Dir, "item_detail_modal_m84.ui.json");
                File.Copy(Path.Combine(srcM84, "item_detail_modal_m84.ui.json"), m84DocPath);

                using var m84Ws = new UiEditorWorkspaceModel();
                Check(m84Ws.OpenFile(m84DocPath, out _), "ui-0260(M8.4): Editor opens M8.4 overlay screen cleanly");

                // Insert all 4 overlay widgets via shared Editor palette defaults & verify Inspector schemas.
                using var manualM84 = new UiEditorWorkspaceModel();
                manualM84.NewDocument("manual-m84");
                UiCommitReceipt rWin = manualM84.InsertWidget("root", "Window");
                UiCommitReceipt rPop = manualM84.InsertWidget("root", "Popup");
                UiCommitReceipt rMod = manualM84.InsertWidget("root", "Modal");
                UiCommitReceipt rTip = manualM84.InsertWidget("root", "Tooltip");
                Check(rWin.Ok && rPop.Ok && rMod.Ok && rTip.Ok, "ui-0260(M8.4): Editor inserts Window/Popup/Modal/Tooltip via default props");
                manualM84.SelectNode(rMod.MintedRefs["$new"]);
                UiInspectorSnapshot? modSnap = manualM84.GetSelectedInspector();
                Check(modSnap is not null &&
                      modSnap.Properties.Any(p => p.Name == "backdropColor") &&
                      modSnap.Properties.Any(p => p.Name == "dismissOnEscape") &&
                      modSnap.Properties.Any(p => p.Name == "layer" && p.AllowedEnums is { Count: 5 }),
                    "ui-0260(M8.4): Inspector projects Modal overlay properties and 5 semantic layers");

                // Runtime Playtest via PreviewInstance: Tooltip click-through & Modal background blocking + Escape focus restore!
                UiInstance rt = m84Ws.PreviewInstance!;
                UiRuntimeNode sword = rt.FindNode("btn_item_sword")!;
                float sx = sword.ScreenRect.X + 10f, sy = sword.ScreenRect.Y + 10f;
                Check(rt.HitTestInteractive(sx, sy)?.Id == "btn_item_sword", "ui-0260(M8.4): Preview Tooltip passes hits through to btn_item_sword");
                Check(rt.SetFocus("btn_item_sword") && rt.OpenOverlay("dlg_confirm_destroy"), "ui-0260(M8.4): Preview opens confirm modal");
                Check(rt.HitTestInteractive(sx, sy) is null && rt.FocusedNodeId == "btn_confirm_yes",
                    "ui-0260(M8.4): Preview Modal blocks background hit and traps focus");
                Check(rt.CloseOverlay("dlg_confirm_destroy", cancelled: true) && rt.FocusedNodeId == "btn_item_sword",
                    "ui-0260(M8.4): Preview Modal close restores focus to btn_item_sword");

                // Save -> reopen round-trip (T01).
                Check(m84Ws.Save().Ok, "ui-0260(M8.4): save item_detail_modal_m84 succeeds");
                byte[] savedBytes = File.ReadAllBytes(m84DocPath);
                using var reopenM84 = new UiEditorWorkspaceModel();
                Check(reopenM84.OpenFile(m84DocPath, out _) && reopenM84.Save().Ok, "ui-0260(M8.4): reopen & re-save succeeds");
                Check(savedBytes.AsSpan().SequenceEqual(File.ReadAllBytes(m84DocPath)), "ui-0260(M8.4): M8.4 overlay document round-trips byte-identically");
            }

            // Spec 0262 (UI-M8.5): Editor Timeline scrubbing parity (start/mid/end vs runtime), undoable SetAnimation/SetTransition & T01 round-trip.
            {
                string srcM85 = Path.Combine(repo, "tests", "csharp", "Atlantis.Ui.Tests", "Fixtures", "m85_transitions");
                string m85Dir = Path.Combine(tempDir, "m85_editor_proj");
                Directory.CreateDirectory(m85Dir);
                File.Copy(Path.Combine(srcM85, "ui_catalog.json"), Path.Combine(m85Dir, "ui_catalog.json"));
                string m85DocPath = Path.Combine(m85Dir, "transitions_timeline_m85.ui.json");
                File.Copy(Path.Combine(srcM85, "transitions_timeline_m85.ui.json"), m85DocPath);

                using var m85Ws = new UiEditorWorkspaceModel();
                Check(m85Ws.OpenFile(m85DocPath, out _), "ui-0262(M8.5): Editor opens M8.5 transitions screen cleanly");

                using var liveRt = new UiInstance(m85Ws.Document!, catalog: m85Ws.ProjectCatalog);
                liveRt.AttachViewport(m85Ws.ViewportPreset.Width, m85Ws.ViewportPreset.Height, m85Ws.ViewportPreset.SafeArea);
                liveRt.UpdateLayout();

                // Verify exact start (0s), midpoint (0.2s), and end (0.4s) scrub parity vs live runtime!
                UiRuntimeNode edBag = m85Ws.PreviewInstance!.FindNode("bagPanel")!;
                UiRuntimeNode rtBag = liveRt.FindNode("bagPanel")!;

                Check(m85Ws.ScrubAnimation("bagEnter", 0f) && liveRt.PlayAnimation("bagEnter"), "ui-0262(M8.5): start scrub & play");
                Check(MathF.Abs((edBag.AnimOpacity ?? -1f) - (rtBag.AnimOpacity ?? -2f)) < 1e-3f &&
                      MathF.Abs(edBag.AnimOffsetY - rtBag.AnimOffsetY) < 1e-3f,
                    "ui-0262(M8.5): Editor preview and runtime match at start (t=0)");

                Check(m85Ws.ScrubAnimation("bagEnter", 0.2f) && liveRt.AdvanceAnimations(0.2f), "ui-0262(M8.5): midpoint scrub & advance");
                Check(MathF.Abs((edBag.AnimOpacity ?? -1f) - (rtBag.AnimOpacity ?? -2f)) < 1e-3f &&
                      MathF.Abs(edBag.AnimScale - rtBag.AnimScale) < 1e-3f,
                    "ui-0262(M8.5): Editor preview and runtime match at midpoint (t=0.2s)");

                Check(m85Ws.ScrubAnimation("bagEnter", 0.4f) && liveRt.AdvanceAnimations(0.2f), "ui-0262(M8.5): end scrub & advance");
                Check(MathF.Abs((edBag.AnimOpacity ?? -1f) - (rtBag.AnimOpacity ?? -2f)) < 1e-3f &&
                      MathF.Abs(edBag.AnimOffsetY - rtBag.AnimOffsetY) < 1e-3f,
                    "ui-0262(M8.5): Editor preview and runtime match at end (t=0.4s)");

                m85Ws.StopPreviewAnimation();
                Check(edBag.AnimOpacity is null && edBag.AnimOffsetY == 0f, "ui-0262(M8.5): StopPreviewAnimation resets preview cleanly");

                // Designer edits animation track & adds transition via undoable authoring transactions!
                UiAnimationDefinition edited = m85Ws.Document!.Animations["bagEnter"].DeepClone();
                edited.Tracks[0].Keyframes[1].Value = UiPropValue.FromDouble(0.7);
                Check(m85Ws.SetAnimation(edited).Ok &&
                      Math.Abs(m85Ws.Document!.Animations["bagEnter"].Tracks[0].Keyframes[1].Value.AsDouble() - 0.7) < 1e-4,
                    "ui-0262(M8.5): Editor SetAnimation commits undoable track edit");
                Check(m85Ws.Undo(out _) &&
                      Math.Abs(m85Ws.Document!.Animations["bagEnter"].Tracks[0].Keyframes[1].Value.AsDouble() - 0.85) < 1e-4,
                    "ui-0262(M8.5): Editor Undo restores prior keyframe value cleanly");

                // Save -> reopen round-trip (T01).
                Check(m85Ws.Save().Ok, "ui-0262(M8.5): save transitions_timeline_m85 succeeds");
                byte[] m85Saved = File.ReadAllBytes(m85DocPath);
                using var reopenM85 = new UiEditorWorkspaceModel();
                Check(reopenM85.OpenFile(m85DocPath, out _) && reopenM85.Save().Ok, "ui-0262(M8.5): reopen & re-save succeeds");
                Check(m85Saved.AsSpan().SequenceEqual(File.ReadAllBytes(m85DocPath)), "ui-0262(M8.5): M8.5 document round-trips byte-identically");
            }

            // Spec 0264 (UI-M8.6): Editor Inspector exposes drag/multi-select/nav schema, edits properties with Undo, switches preview device, and round-trips T01.
            {
                string srcM86 = Path.Combine(repo, "tests", "csharp", "Atlantis.Ui.Tests", "Fixtures", "m86_complex_input");
                string m86Dir = Path.Combine(tempDir, "m86_editor_proj");
                Directory.CreateDirectory(m86Dir);
                File.Copy(Path.Combine(srcM86, "ui_catalog.json"), Path.Combine(m86Dir, "ui_catalog.json"));
                string m86DocPath = Path.Combine(m86Dir, "complex_input_m86.ui.json");
                File.Copy(Path.Combine(srcM86, "complex_input_m86.ui.json"), m86DocPath);

                using var m86Ws = new UiEditorWorkspaceModel();
                Check(m86Ws.OpenFile(m86DocPath, out _), "ui-0264(M8.6): Editor opens M8.6 complex input screen cleanly");

                m86Ws.SelectNode("bagGrid");
                UiInspectorSnapshot? bagSnap = m86Ws.GetSelectedInspector();
                Check(bagSnap is not null &&
                      bagSnap.Properties.Any(static p => p.Name == "selectionMode") &&
                      bagSnap.Properties.Any(static p => p.Name == "draggable") &&
                      bagSnap.Properties.Any(static p => p.Name == "touchScrollArbitration") &&
                      bagSnap.Properties.Any(static p => p.Name == "navRight"),
                    "ui-0264(M8.6): Editor Inspector exposes selectionMode, draggable, touchScrollArbitration, and navRight from shared schema");

                // Designer edits dropAcceptTypes & navDown on equipWeaponSlot and verifies Undo/Redo + preview device switch!
                Check(m86Ws.SetProperty("equipWeaponSlot", "dropAcceptTypes", UiPropValue.FromStringList(new[] { "item", "weapon", "relic" })).Ok,
                    "ui-0264(M8.6): Editor SetProperty updates dropAcceptTypes");
                Check(m86Ws.Document!.Root.FindNode("equipWeaponSlot")!.Props["dropAcceptTypes"].AsStringList().Count == 3,
                    "ui-0264(M8.6): equipWeaponSlot carries updated 3 dropAcceptTypes");
                Check(m86Ws.Undo(out _) && m86Ws.Document!.Root.FindNode("equipWeaponSlot")!.Props["dropAcceptTypes"].AsStringList().Count == 2,
                    "ui-0264(M8.6): Editor Undo restores original dropAcceptTypes");

                m86Ws.SetPreviewInputDevice(UiInputDeviceKind.Gamepad, "Editor-Gamepad-Sim");
                Check(m86Ws.PreviewInputDevice == UiInputDeviceKind.Gamepad && m86Ws.PreviewInputDeviceName == "Editor-Gamepad-Sim",
                    "ui-0264(M8.6): Editor SetPreviewInputDevice switches and records preview device");

                Check(m86Ws.Save().Ok, "ui-0264(M8.6): save complex_input_m86 succeeds");
                byte[] m86Saved = File.ReadAllBytes(m86DocPath);
                using var reopenM86 = new UiEditorWorkspaceModel();
                Check(reopenM86.OpenFile(m86DocPath, out _) && reopenM86.Save().Ok, "ui-0264(M8.6): reopen & re-save succeeds");
                Check(m86Saved.AsSpan().SequenceEqual(File.ReadAllBytes(m86DocPath)), "ui-0264(M8.6): M8.6 document round-trips byte-identically");
            }

            // Spec 0267 (UI-M9-1): Official RpgInventory Editor authoring, ItemSlot@1.0.0 overrides/digest, 0/1/1000 live snapshot switch without JSON edits & T01 round-trip.
            {
                string srcM9Ui = Path.Combine(repo, "examples", "csharp", "RpgInventory", "assets", "ui");
                string m9Dir = Path.Combine(tempDir, "m9_editor_proj");
                Directory.CreateDirectory(Path.Combine(m9Dir, "components"));
                Directory.CreateDirectory(Path.Combine(m9Dir, "themes"));
                Directory.CreateDirectory(Path.Combine(m9Dir, "fonts"));
                File.Copy(Path.Combine(srcM9Ui, "ui_catalog.json"), Path.Combine(m9Dir, "ui_catalog.json"));
                string m9DocPath = Path.Combine(m9Dir, "inventory_screen.ui.json");
                File.Copy(Path.Combine(srcM9Ui, "inventory_screen.ui.json"), m9DocPath);
                foreach (string f in Directory.GetFiles(Path.Combine(srcM9Ui, "components")))
                    File.Copy(f, Path.Combine(m9Dir, "components", Path.GetFileName(f)));
                foreach (string f in Directory.GetFiles(Path.Combine(srcM9Ui, "themes")))
                    File.Copy(f, Path.Combine(m9Dir, "themes", Path.GetFileName(f)));
                foreach (string f in Directory.GetFiles(Path.Combine(srcM9Ui, "fonts")))
                    File.Copy(f, Path.Combine(m9Dir, "fonts", Path.GetFileName(f)));

                using var m9Ws = new UiEditorWorkspaceModel();
                Check(m9Ws.OpenFile(m9DocPath, out _), "ui-0267(M9-1): Editor opens official RpgInventory InventoryScreen cleanly");

                m9Ws.SelectNode("equipWeaponSlot");
                UiInspectorSnapshot? eqSnap = m9Ws.GetSelectedInspector();
                Check(eqSnap is not null && eqSnap.IsComponentInstance &&
                      eqSnap.ComponentDigest is not null && eqSnap.ComponentDigest.StartsWith("sha256:", StringComparison.Ordinal) &&
                      eqSnap.PartOverrides is { Count: > 0 },
                    "ui-0267(M9-1): equipWeaponSlot exposes ItemSlot@1.0.0 digest & part overrides in Editor Inspector");

                // Switch 0 -> 1 -> 1000 items live on PreviewInstance without touching JSON!
                UiInstance pv = m9Ws.PreviewInstance!;
                UiVirtualGrid vg = pv.GetVirtualCollection("InventoryGrid")!;
                pv.Data.SetItems("inventory.items", Array.Empty<UiCollectionItem>());
                pv.SyncBindings();
                Check(vg.ItemCount == 0, "ui-0267(M9-1): Empty (0) snapshot binds without JSON edit");

                pv.Data.SetItems("inventory.items", new[] { new UiCollectionItem("rpg_0000", "Sunforged Greatsword") });
                pv.SyncBindings();
                Check(vg.ItemCount == 1, "ui-0267(M9-1): Single (1) snapshot binds without JSON edit");

                var full1000 = Enumerable.Range(0, 1000).Select(static i => new UiCollectionItem($"rpg_{i:D4}", $"Sword #{i}")).ToList();
                pv.Data.SetItems("inventory.items", full1000);
                pv.SyncBindings();
                Check(vg.ItemCount == 1000 && vg.PoolCapacity < 64 && vg.FocusKey("rpg_0500"),
                    "ui-0267(M9-1): Full1000 snapshot keeps O(visible) pool and tracks business key rpg_0500");

                // Designer adjusts detail panel property with Undo/Redo & verifies T01 byte-identical round-trip.
                Check(m9Ws.SetProperty("detailHeading", "fontSize", UiPropValue.FromDouble(16)).Ok, "ui-0267(M9-1): Designer edits detailHeading fontSize");
                Check(m9Ws.Undo(out _), "ui-0267(M9-1): Designer Undo restores detailHeading fontSize");
                Check(m9Ws.Save().Ok, "ui-0267(M9-1): Save official InventoryScreen succeeds");
                byte[] m9Saved = File.ReadAllBytes(m9DocPath);
                using var reopenM9 = new UiEditorWorkspaceModel();
                Check(reopenM9.OpenFile(m9DocPath, out _) && reopenM9.Save().Ok, "ui-0267(M9-1): Reopen & re-save succeeds");
                Check(m9Saved.AsSpan().SequenceEqual(File.ReadAllBytes(m9DocPath)), "ui-0267(M9-1): Official InventoryScreen round-trips byte-identically (T01)");

                // Spec 0268 (UI-M10.1 & M10.3): multi-select batch ItemSlot style edit (selected-only, inherited vs overridden, 1 Undo), diagnostic jump & 2-doc review queue!
                string m10OrigJson = UiDocumentCodec.Serialize(m9Ws.Document!);
                var itemSlots = m9Ws.FindComponentInstances("ItemSlot");
                Check(itemSlots.Count == 3, "ui-0268(M10.1): FindComponentInstances finds all 3 ItemSlot@1.0.0 instances");
                m9Ws.SelectNodes(new[] { "equipWeaponSlot", "equipArmorSlot" });
                Check(m9Ws.SelectedNodeIds.Count == 2 && m9Ws.SelectedNodeId == "equipWeaponSlot", "ui-0268(M10.1): Multi-select tracks 2 selected instances");
                UiBatchInspectorSnapshot? batchSnap = m9Ws.GetBatchInspector();
                Check(batchSnap is not null && batchSnap.ComponentInstanceCount == 2 &&
                      batchSnap.CommonProperties.Any(static p => p.Name == "badgeText" && p.OverrideCount == 2 && p.InheritedValue is not null),
                    "ui-0268(M10.1): Batch Inspector projects inherited default vs local override counts");
                Check(m9Ws.BatchSetProperty("badgeText", UiPropValue.FromString("M10")).Ok, "ui-0268(M10.1): Batch style update commits in 1 atomic tx");
                Check(m9Ws.Document!.Root.FindNode("equipWeaponSlot")!.Props["badgeText"].AsString() == "M10" &&
                      m9Ws.Document.Root.FindNode("equipArmorSlot")!.Props["badgeText"].AsString() == "M10" &&
                      m9Ws.Document.Root.FindNode("equipAccessorySlot")!.Props["badgeText"].AsString() == "EQP",
                    "ui-0268(M10.1): Batch update touches ONLY selected instances and leaves equipAccessorySlot unchanged");
                Check(m9Ws.Undo(out _) && string.Equals(m10OrigJson, UiDocumentCodec.Serialize(m9Ws.Document!), StringComparison.Ordinal),
                    "ui-0268(M10.1): Single Undo restores exact original draft after batch edit");

                Check(m9Ws.JumpToDiagnostic(UiDiagnostic.Error(UiErrorCode.PropertyOutOfRange, "test jump", nodeId: "detailDescription", property: "size")) &&
                      m9Ws.SelectedNodeId == "detailDescription" && m9Ws.HighlightedDiagnosticProperty == "size",
                    "ui-0268(M10.1): JumpToDiagnostic selects target node and highlights property");

                // M10.3: 2 open documents in workspace -> Accept doc A, Reject doc B, Undo/Redo A, refuse unapproved shared template!
                string m10DocBPath = Path.Combine(m9Dir, "inventory_screen_b.ui.json");
                File.WriteAllText(m10DocBPath, File.ReadAllText(m9DocPath, Encoding.UTF8).Replace("\"id\": \"rpg-inventory-screen\"", "\"id\": \"rpg-inventory-b\""), new UTF8Encoding(false));
                Check(m9Ws.OpenFile(m10DocBPath, out _), "ui-0268(M10.3): Open 2nd document tab cleanly");
                Check(m9Ws.SwitchToDocument("rpg-inventory-screen"), "ui-0268(M10.3): Switch back to 1st document tab");
                UiReviewProposal pA = m9Ws.StageReviewProposal("grp-m103", new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = "equipWeaponSlot", Property = "badgeText", Value = UiPropValue.FromString("REV-A") } }, documentId: "rpg-inventory-screen", actor: UiActorKind.Human);
                UiReviewProposal pB = m9Ws.StageReviewProposal("grp-m103", new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = "equipWeaponSlot", Property = "badgeText", Value = UiPropValue.FromString("REV-B") } }, documentId: "rpg-inventory-b", actor: UiActorKind.Human);
                UiReviewProposal pTpl = m9Ws.StageReviewProposal("grp-tpl", new[] { new UiOperation { Op = UiOpKind.SetProperty, Target = "equipArmorSlot", Property = "badgeText", Value = UiPropValue.FromString("TPL") } }, documentId: "rpg-inventory-screen", actor: UiActorKind.Human, touchesSharedTemplate: true);
                Check(pA.Status == UiReviewStatus.Pending && pB.Status == UiReviewStatus.Pending && pTpl.Status == UiReviewStatus.Conflict,
                    "ui-0268(M10.3): Review queue stages per-document proposals and gates shared template separately");
                Check(m9Ws.AcceptReviewProposal(pA.ProposalId).Ok && m9Ws.RejectReviewProposal(pB.ProposalId) && !m9Ws.AcceptReviewProposal(pTpl.ProposalId).Ok,
                    "ui-0268(M10.3): Accept doc A, reject doc B, refuse unapproved shared template");
                Check(m9Ws.UndoReviewProposal(pA.ProposalId).Ok && m9Ws.RedoReviewProposal(pA.ProposalId).Ok,
                    "ui-0268(M10.3): Undo & Redo accepted review proposal cleanly");
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
