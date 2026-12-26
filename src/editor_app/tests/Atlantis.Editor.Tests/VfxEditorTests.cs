using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Atlantis.Editor.Model;
using Atlantis.Editor.Model.VfxEditor;
using Atlantis.Gameplay;
using Atlantis.Vfx.Authoring;

namespace Atlantis.Editor.Tests;

// Headless Spec 0278 R5 VFX Editor Workspace verification: Impact_Metal A/B simulation,
// human edit invalidating stale proposal, JSON trial scope/budget validation, accept/undo/redo,
// selective undo, .avfx compilation, and loopback co-authoring server.
public static partial class Program
{
    private static void VfxEditorChecks()
    {
        using var ws = new VfxEditorWorkspaceModel();
        Check(ws.ActiveDocument.Id == "fx.impact_metal" && ws.CurrentRevision == 1, "vfx-editor: opens fx.impact_metal at rev 1");
        Check(ws.StagedProposal is not null && ws.PreviewMode == VfxPreviewMode.SideBySideAB,
            "vfx-editor: default mobile budget proposal staged in SideBySideAB mode");

        // Verify Table 8.1 metrics through workspace model at tick 10 & tick 36.
        ws.SeekTick(10);
        var (d10, c10) = ws.EvaluateCurrentTick();
        Check(d10.TotalLive == 72 && c10 is { TotalLive: 60 }, "vfx-editor: tick 10 counts 72 (A) vs 60 (B)");
        ws.SeekTick(36);
        var (d36, c36) = ws.EvaluateCurrentTick();
        Check(d36.TotalLive == 24 && c36 is { TotalLive: 0 }, "vfx-editor: tick 36 counts 24 (A) vs 0 (B)");

        var (sumA, sumB) = ws.SimulateSummaries();
        Check(sumA.CumulativeParticleTicksByEmitter["smoke"] == 1296L &&
              sumB is not null && sumB.CumulativeParticleTicksByEmitter["smoke"] == 432L,
            "vfx-editor: cumulative smoke particle-ticks 1296 -> 432");

        // JSON trial rejecting locked sparks emitter!
        VfxOperationResult denied = ws.TryStageProposalJson("""
            {"documentId":"fx.impact_metal","expectedRevision":1,"requestId":"ed-bad-lock","ops":[{"op":"set","emitterId":"sparks","field":"count","value":20}]}
            """);
        Check(!denied.Ok && denied.ErrorCode == "ScopeDenied", "vfx-editor: JSON trial blocks locked sparks emitter");

        // Accept staged AI proposal -> rev 2, then human edits sparks -> rev 3, then selective undo AI -> rev 4!
        VfxOperationResult acc = ws.AcceptStagedProposal();
        Check(acc.Ok && ws.CurrentRevision == 2 && ws.ActiveDocument.FindEmitter("smoke")!.BurstCount == 12,
            "vfx-editor: AcceptStagedProposal commits AI smoke 12x36 at rev 2");

        VfxOperationResult hSparks = ws.CommitHumanFieldEdit("sparks", "count", 56);
        Check(hSparks.Ok && ws.CurrentRevision == 3 && ws.ActiveDocument.FindEmitter("sparks")!.BurstCount == 56,
            "vfx-editor: human sparks edit commits at rev 3");

        VfxOperationResult selUndo = ws.SelectiveUndoLastAiTransaction(VfxSelectiveUndoPolicy.PreserveHumanOverlap);
        Check(selUndo.Ok && ws.CurrentRevision == 4, "vfx-editor: selective undo of AI tx succeeds at rev 4");
        Check(ws.ActiveDocument.FindEmitter("smoke")!.BurstCount == 24 && ws.ActiveDocument.FindEmitter("sparks")!.BurstCount == 56,
            "vfx-editor: selective undo reverts AI smoke while preserving human sparks=56");

        // Compile active draft to .avfx binary cleanly.
        VfxCompileResult compiled = ws.CompileActiveToAvfx();
        Check(compiled.IsOk && compiled.AvfxBytes is { Length: > 64 }, "vfx-editor: CompileActiveToAvfx emits valid .avfx bytes");

        // Start loopback server and verify discovery file & client query.
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_vfx_ed_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string disc = Path.Combine(tmpDir, "vfx_session.json");
            ws.StartLoopbackServer(tmpDir, disc);
            Check(File.Exists(disc), "vfx-editor: StartLoopbackServer writes discovery file");
            using var client = new VfxAuthoringClient(VfxAuthoringServer.LoadDiscoveryFile(disc));
            string resp = client.CallRaw("vfx.describe", _ => { });
            Check(resp.Contains("\"fx.impact_metal\"", StringComparison.Ordinal), "vfx-editor: loopback server answers vfx.describe");

            // Spec 0289 F3: firework_burst template, tick-18 sub-emitter burst, lighting/fog edit, and Vulkan preview .avfx export.
            ws.LoadTemplate("firework_burst");
            Check(ws.ActiveDocument.Id == "fx.firework_burst", "vfx-editor: loads firework_burst template");
            ws.SeekTick(18);
            var (fw18, _) = ws.EvaluateCurrentTick();
            Check(fw18.TotalLive == 32 && fw18.SubEmitterSpawns == 32UL,
                "vfx-editor: firework_burst tick 18 simulates 32 sub-emitter particles");
            VfxOperationResult litEdit = ws.CommitHumanFieldEdit("smoke_puff", "lightingInfluence", 0.65);
            Check(litEdit.Ok && MathF.Abs(ws.ActiveDocument.FindEmitter("smoke_puff")!.LightingInfluence - 0.65f) < 1e-4f,
                "vfx-editor: commits F3 lightingInfluence edit on smoke_puff");
            var (previewOk, avfxFile, _) = ws.PrepareVulkanPreviewAvfx(tmpDir);
            Check(previewOk && avfxFile is not null && File.Exists(avfxFile) && File.ReadAllBytes(avfxFile)[4] == 5,
                "vfx-editor: PrepareVulkanPreviewAvfx writes valid .avfx v5 artifact");

            // Spec 0290 F4: arcane_vortex & debris_shatter templates, F4 force/collision edits, collision telemetry.
            ws.LoadTemplate("arcane_vortex");
            Check(ws.ActiveDocument.Id == "fx.arcane_vortex", "vfx-editor: loads arcane_vortex template");
            VfxOperationResult turbEdit = ws.CommitHumanFieldEdit("vortex_embers", "turbulenceStrength", 5.5);
            Check(turbEdit.Ok && MathF.Abs(ws.ActiveDocument.FindEmitter("vortex_embers")!.TurbulenceStrength - 5.5f) < 1e-4f,
                "vfx-editor: commits F4 turbulenceStrength edit");

            ws.LoadTemplate("debris_shatter");
            Check(ws.ActiveDocument.Id == "fx.debris_shatter", "vfx-editor: loads debris_shatter template");
            var (debSum, _) = ws.SimulateSummaries();
            Check(debSum.TotalCollisions > 0UL && debSum.TotalSubEmitterSpawns > 0UL,
                "vfx-editor: debris_shatter reports plane collisions and OnCollision sub-emitter spawns");

            // Spec 0291 F5: gpu_ember_storm & custom_mesh_barrage templates, curve/gradient commit + undo, budget audit, atomic hot-reload .avfx export.
            ws.LoadTemplate("gpu_ember_storm");
            Check(ws.ActiveDocument.Id == "fx.gpu_ember_storm", "vfx-editor: loads gpu_ember_storm template");
            VfxBudgetSummary emberBudget = ws.ComputeCurrentBudgetSummary();
            Check(emberBudget.GpuComputeEmitterCount == 1 && emberBudget.DesktopBudgetPass && !emberBudget.MobileBudgetPass,
                "vfx-editor: gpu_ember_storm reports Desktop PASS / Mobile WARN budget summary");

            ws.LoadTemplate("custom_mesh_barrage");
            Check(ws.ActiveDocument.Id == "fx.custom_mesh_barrage", "vfx-editor: loads custom_mesh_barrage template");
            VfxBudgetSummary barrageBudget = ws.ComputeCurrentBudgetSummary();
            Check(barrageBudget.CustomMeshEmitterCount == 1, "vfx-editor: custom_mesh_barrage detects custom StaticMesh emitter");

            VfxOperationResult curveCommit = ws.CommitSizeCurve("dimpled_orbs", VfxEmitterModel.MakeConstantCurve(1.5f));
            Check(curveCommit.Ok && MathF.Abs(ws.ActiveDocument.FindEmitter("dimpled_orbs")!.SizeOverLifeLut[8] - 1.5f) < 1e-4f,
                "vfx-editor: CommitSizeCurve updates emitter size curve");
            Check(ws.Undo().Ok && MathF.Abs(ws.ActiveDocument.FindEmitter("dimpled_orbs")!.SizeOverLifeLut[8] - 1.0f) < 1e-4f,
                "vfx-editor: Undo restores size curve");

            float[] grad = VfxEmitterModel.MakeIdentityColorLut();
            grad[63] = 0.15f;
            VfxOperationResult gradCommit = ws.CommitColorGradient("dimpled_orbs", grad);
            Check(gradCommit.Ok && MathF.Abs(ws.ActiveDocument.FindEmitter("dimpled_orbs")!.ColorOverLifeLut[63] - 0.15f) < 1e-4f,
                "vfx-editor: CommitColorGradient updates color gradient");

            var (hotOk, hotPath, _) = ws.ExportHotReloadAvfx(tmpDir);
            Check(hotOk && hotPath is not null && File.Exists(hotPath) && File.ReadAllBytes(hotPath)[4] == 5,
                "vfx-editor: ExportHotReloadAvfx writes atomic .avfx v5 artifact");

            // Spec 0292 F6: Multi-stop RGBA gradient rasterizer, Catalog StaticMesh picker + undo, Auto Hot-Reload.
            VfxColorStop[] multiStops =
            [
                new VfxColorStop(0.0f, 1.0f, 0.9f, 0.4f, 1.0f),
                new VfxColorStop(0.5f, 0.2f, 0.8f, 1.0f, 0.8f),
                new VfxColorStop(1.0f, 0.1f, 0.1f, 0.3f, 0.0f),
            ];
            float[] stopLut = VfxEditorWorkspaceModel.BuildColorLutFromStops(multiStops);
            Check(stopLut.Length == 64 && MathF.Abs(stopLut[0] - 1.0f) < 1e-4f && MathF.Abs(stopLut[63] - 0.0f) < 1e-4f,
                "vfx-editor: BuildColorLutFromStops builds 64-float interpolated LUT");
            Check(ws.CommitColorGradient("dimpled_orbs", stopLut).Ok, "vfx-editor: commits multi-stop RGBA gradient");
            Check(VfxEditorWorkspaceModel.ExtractStopsFromColorLut(stopLut).Count == 4,
                "vfx-editor: ExtractStopsFromColorLut extracts 4 editable stops");

            string catFile = Path.Combine(tmpDir, "asset_catalog.txt");
            const string cubeGuid = "3b9b8177-eac1-4139-b203-a49d5577eb3b";
            File.WriteAllText(catFile,
                $"atlantis_asset_catalog_source_version: 1\nentry_count: 1\nasset: guid={cubeGuid} type=mesh root=assets path=meshes/minimal_cube.mesh.txt\n");
            Check(ws.LoadCatalogMeshes(catFile) == 1 && ws.CatalogMeshes[0].Guid == cubeGuid,
                "vfx-editor: LoadCatalogMeshes loads StaticMesh entries");

            ws.HotReloadOutputDir = tmpDir;
            ws.AutoHotReloadEnabled = true;
            VfxOperationResult pickRes = ws.CommitCustomMeshGuid("dimpled_orbs", cubeGuid);
            Check(pickRes.Ok && ws.ActiveDocument.FindEmitter("dimpled_orbs")!.CustomMeshAssetGuid == cubeGuid,
                "vfx-editor: CommitCustomMeshGuid switches catalog StaticMesh");
            Check(ws.LastHotReloadAvfxPath is not null && File.Exists(ws.LastHotReloadAvfxPath),
                "vfx-editor: AutoHotReloadEnabled automatically exports .avfx on edit");
            Check(ws.Undo().Ok && ws.ActiveDocument.FindEmitter("dimpled_orbs")!.CustomMeshAssetGuid != cubeGuid,
                "vfx-editor: Undo restores prior StaticMesh GUID");

            // Spec 0298 R1/R2/R7: A -> B -> A draft preservation, variant creation, dirty reset protection, safe save, and lossless multi-stop gradients.
            ws.LoadTemplate("impact_metal");
            Check(ws.ActiveDocument.Id == "fx.impact_metal" && ws.CurrentRevision == 4 &&
                  ws.ActiveDocument.FindEmitter("sparks")!.BurstCount == 56,
                "vfx-editor: LoadTemplate(impact_metal) activates existing draft preserving edits, revision, and history");

            Check(ws.CommitHumanFieldEdit("sparks", "count", 60).Ok && ws.ActiveDocument.FindEmitter("sparks")!.BurstCount == 60,
                "vfx-editor: human sparks=60 before switching away");
            ws.LoadTemplate("fire_loop");
            Check(ws.ActiveDocument.Id == "fx.fire_loop", "vfx-editor: switches to fire_loop");
            ws.LoadTemplate("impact_metal");
            Check(ws.ActiveDocument.Id == "fx.impact_metal" &&
                  ws.ActiveDocument.FindEmitter("sparks")!.BurstCount == 60 &&
                  ws.IsActiveDocumentDirty,
                "vfx-editor: A -> B -> A preserves sparks=60 and dirty state");

            VfxEffectDocument variant = ws.CreateVariantFromTemplate("impact_metal");
            Check(variant.Id != "fx.impact_metal" && ws.OpenDocumentIds.Contains("fx.impact_metal"),
                "vfx-editor: CreateVariantFromTemplate allocates unique ID without overwriting original");
            Check(ws.ActivateDocument("fx.impact_metal").Ok && ws.ActiveDocument.FindEmitter("sparks")!.BurstCount == 60,
                "vfx-editor: ActivateDocument returns to preserved impact_metal draft");

            VfxOperationResult dirtyReset = ws.ResetActiveFromTemplate("impact_metal", confirmDiscardUnsaved: false);
            Check(!dirtyReset.Ok && dirtyReset.ErrorCode == "UnsavedChanges",
                "vfx-editor: ResetActiveFromTemplate refuses when dirty without confirmation");

            string existingFile = Path.Combine(tmpDir, "occupied.vfx.json");
            File.WriteAllText(existingFile, "do-not-overwrite");
            VfxSaveResult saveConflict = ws.SaveActive(existingFile, forceOverwrite: false);
            Check(!saveConflict.Ok && saveConflict.ErrorCode == "FileAlreadyExists" && File.ReadAllText(existingFile) == "do-not-overwrite",
                "vfx-editor: SaveActive refuses overwriting existing file without forceOverwrite");

            string cleanSavePath = Path.Combine(tmpDir, "saved_impact.vfx.json");
            VfxSaveResult savedOk = ws.SaveActive(cleanSavePath);
            Check(savedOk.Ok && !ws.IsActiveDocumentDirty && File.Exists(cleanSavePath),
                "vfx-editor: SaveActive writes new file atomically and clears dirty flag");

            VfxColorStop[] sixStops =
            [
                new(0.0f, 1f, 0.9f, 0.5f, 1f),
                new(0.18f, 1f, 0.6f, 0.2f, 0.95f),
                new(0.42f, 0.9f, 0.3f, 0.1f, 0.8f),
                new(0.65f, 0.5f, 0.2f, 0.4f, 0.55f),
                new(0.84f, 0.2f, 0.2f, 0.6f, 0.25f),
                new(1.0f, 0.1f, 0.1f, 0.2f, 0.0f),
            ];
            Check(ws.CommitColorStops("smoke", sixStops).Ok, "vfx-editor: CommitColorStops commits 6 lossless stops");
            var roundTripStops = VfxEditorWorkspaceModel.GetEditableColorStops(ws.ActiveDocument.FindEmitter("smoke")!);
            Check(roundTripStops.Count == 6 && MathF.Abs(roundTripStops[2].Position - 0.42f) < 1e-4f,
                "vfx-editor: GetEditableColorStops preserves all 6 authored stops losslessly");

            var legacyEmitter = new VfxEmitterModel { Id = "legacy" };
            for (int i = 0; i < VfxEmitterModel.CurveSampleCount; ++i)
                legacyEmitter.ColorOverLifeLut[i * 4 + 3] = i == 7 ? 1.0f : 0.0f;
            var legacyStops = VfxEditorWorkspaceModel.GetEditableColorStops(legacyEmitter);
            float[] rebuiltLegacy = VfxEditorWorkspaceModel.BuildColorLutFromStops(legacyStops);
            Check(MathF.Abs(rebuiltLegacy[7 * 4 + 3] - 1.0f) < 1e-4f,
                "vfx-editor: legacy LUT-only emitter preserves index-7 alpha peak");

            // Spec 0304: Studio visual redesign headless model state, non-destructive visibility/audit,
            // per-transaction selective undo, protocol log, and --vfx CLI arg parsing.
            ws.LoadTemplate("impact_metal");
            int revBeforeUi = ws.CurrentRevision;
            Check(ws.WorkspaceMode == VfxWorkspaceMode.Author && ws.InspectorSubTab == VfxInspectorSubTab.Properties,
                "vfx-0304: defaults to Author workspace and Properties subtab");
            ws.SetShowGrid(false);
            ws.SetShowBounds(true);
            ws.SetShowOverdraw(true);
            ws.SetShowLighting(false);
            ws.SetLoopPlayback(false);
            ws.SetOrbitZoom(5.0f);
            Check(!ws.ShowGrid && ws.ShowBounds && ws.ShowOverdraw && !ws.ShowLighting && !ws.LoopPlayback && MathF.Abs(ws.OrbitZoom - 2.4f) < 1e-4f,
                "vfx-0304: viewport overlay toggles and OrbitZoom clamp work cleanly");
            ws.ResetCamera();
            Check(MathF.Abs(ws.OrbitZoom - 1.0f) < 1e-4f && MathF.Abs(ws.OrbitYaw) < 1e-4f,
                "vfx-0304: ResetCamera resets yaw, pitch, and zoom");

            ws.SetEmitterSearchFilter("smoke");
            Check(ws.EmitterSearchFilter == "smoke", "vfx-0304: EmitterSearchFilter updates");
            Check(ws.IsEmitterVisible("smoke"), "vfx-0304: emitter visible by default");
            Check(!ws.ToggleEmitterVisibility("smoke") && !ws.IsEmitterVisible("smoke") && ws.CurrentRevision == revBeforeUi,
                "vfx-0304: preview visibility toggle mutes emitter without mutating document revision");
            Check(ws.ToggleEmitterVisibility("smoke") && ws.IsEmitterVisible("smoke"),
                "vfx-0304: second visibility toggle restores emitter");

            var docTabs = ws.GetOpenDocumentTabs();
            Check(docTabs.Count >= 2 && docTabs.Any(t => t.DocumentId == "fx.impact_metal"),
                "vfx-0304: GetOpenDocumentTabs surfaces open drafts with metadata");

            ws.SetInspectorSubTab(VfxInspectorSubTab.CurvesAndColor);
            ws.SetBottomDrawerTab(VfxBottomDrawerTab.Diagnostics);
            ws.SetBottomDrawerExpanded(false);
            Check(ws.InspectorSubTab == VfxInspectorSubTab.CurvesAndColor &&
                  ws.BottomDrawerTab == VfxBottomDrawerTab.Diagnostics &&
                  !ws.BottomDrawerExpanded,
                "vfx-0304: inspector subtab and bottom drawer state transitions");
            ws.SetBottomDrawerTab(VfxBottomDrawerTab.ProtocolLog);
            Check(ws.BottomDrawerExpanded && ws.ProtocolLog.Count > 0,
                "vfx-0304: selecting bottom drawer tab expands drawer and ProtocolLog captures entries");

            // Non-destructive local template audit across all 7 showcase templates.
            int openCountBeforeAudit = ws.OpenDocumentIds.Count;
            string activeBeforeAudit = ws.ActiveDocument.Id;
            ws.SetAuditTier(VfxAuditTier.Mobile);
            var auditEntries = ws.RunLocalTemplateAudit();
            Check(auditEntries.Count == 7 &&
                  auditEntries.All(e => e.CompilePassed && e.AvfxBytes > 64) &&
                  ws.OpenDocumentIds.Count == openCountBeforeAudit &&
                  ws.ActiveDocument.Id == activeBeforeAudit,
                "vfx-0304: RunLocalTemplateAudit evaluates all 7 templates non-destructively");

            // Explicit per-transaction selective undo by transaction ID.
            ws.LoadTemplate("impact_metal");
            ws.GenerateMobileProposal();
            ws.SetWorkspaceMode(VfxWorkspaceMode.CompareAB);
            Check(ws.WorkspaceMode == VfxWorkspaceMode.CompareAB && ws.PreviewMode == VfxPreviewMode.SideBySideAB,
                "vfx-0304: CompareAB mode activates SideBySideAB preview");
            Check(ws.AcceptStagedProposal().Ok && ws.WorkspaceMode == VfxWorkspaceMode.Author,
                "vfx-0304: accepting proposal exits CompareAB cleanly");
            var latestAiTx = ws.History.Last(t => t.Actor == VfxActorKind.Agent && !t.Undone);
            Check(ws.SelectiveUndoTransaction(latestAiTx.TransactionId, VfxSelectiveUndoPolicy.PreserveHumanOverlap).Ok &&
                  ws.History.First(t => t.TransactionId == latestAiTx.TransactionId).Undone,
                "vfx-0304: SelectiveUndoTransaction reverts explicit AI transaction ID");

            // Standalone --vfx CLI arg parsing checks.
            var parsedVfx = Atlantis.Editor.Program.ParseArgs(["--vfx", "gpu_ember_storm", "--vfx-mode", "compare"]);
            Check(parsedVfx.Error is null && parsedVfx.VfxMode && !parsedVfx.VfxSmoke &&
                  parsedVfx.VfxTarget == "gpu_ember_storm" && parsedVfx.VfxInitialMode == VfxWorkspaceMode.CompareAB,
                "vfx-0304: Program.ParseArgs parses --vfx and --vfx-mode compare");
            var parsedSmoke = Atlantis.Editor.Program.ParseArgs(["--vfx-smoke", "--vfx-mode", "audit"]);
            Check(parsedSmoke.Error is null && parsedSmoke.VfxMode && parsedSmoke.VfxSmoke &&
                  parsedSmoke.VfxInitialMode == VfxWorkspaceMode.Audit,
                "vfx-0304: Program.ParseArgs parses --vfx-smoke and --vfx-mode audit");

            // Spec 0307: Full authoring loop — emitter add/duplicate/remove, render/blend/tier switching,
            // expanded module parameters, and Edit -> Switch -> AI Propose -> Human Edit -> Selective Undo -> Save -> Reopen.
            ws.LoadTemplate("impact_metal");
            int baseEmCount = ws.ActiveDocument.Emitters.Count;
            Check(ws.AddEmitterFromPreset("Mesh").Ok &&
                  ws.ActiveDocument.Emitters.Count == baseEmCount + 1 &&
                  ws.ActiveDocument.FindEmitter(ws.SelectedEmitterId)!.RenderMode == VfxRenderKind.Mesh,
                "vfx-0307: AddEmitterFromPreset(Mesh) adds and selects new Mesh emitter");
            string addedMeshId = ws.SelectedEmitterId;

            Check(ws.DuplicateSelectedEmitter().Ok &&
                  ws.ActiveDocument.Emitters.Count == baseEmCount + 2 &&
                  ws.SelectedEmitterId != addedMeshId,
                "vfx-0307: DuplicateSelectedEmitter duplicates and selects copy");

            Check(ws.CommitRenderMode(ws.SelectedEmitterId, VfxRenderKind.StretchedBillboard).Ok &&
                  ws.CommitBlendMode(ws.SelectedEmitterId, VfxBlendKind.Additive).Ok &&
                  ws.CommitHumanFieldEdit(ws.SelectedEmitterId, "ratePerSecond", 45.0).Ok &&
                  ws.CommitHumanFieldEdit(ws.SelectedEmitterId, "emitDurationTicks", 30.0).Ok &&
                  ws.CommitHumanFieldEdit(ws.SelectedEmitterId, "gravityY", -4.5).Ok &&
                  ws.CommitHumanFieldEdit(ws.SelectedEmitterId, "drag", 0.35).Ok,
                "vfx-0307: commits RenderMode, BlendMode, Rate, EmitDuration, GravityY, and Drag edits");
            VfxEmitterModel editedCopy = ws.ActiveDocument.FindEmitter(ws.SelectedEmitterId)!;
            Check(editedCopy.RenderMode == VfxRenderKind.StretchedBillboard &&
                  editedCopy.BlendMode == VfxBlendKind.Additive &&
                  MathF.Abs(editedCopy.RatePerSecond - 45.0f) < 1e-4f &&
                  editedCopy.EmitDurationTicks == 30u &&
                  MathF.Abs(editedCopy.Gravity[1] - (-4.5f)) < 1e-4f,
                "vfx-0307: all edited module parameters persisted in active draft");

            Check(ws.RemoveSelectedEmitter().Ok && ws.ActiveDocument.Emitters.Count == baseEmCount + 1,
                "vfx-0307: RemoveSelectedEmitter removes selected emitter cleanly");
            Check(ws.Undo().Ok && ws.ActiveDocument.Emitters.Count == baseEmCount + 2,
                "vfx-0307: linear Undo restores removed emitter");

            // CPU -> GPU sub-emitter guard surfaced cleanly through CommitSimulationTier.
            ws.LoadTemplate("firework_burst");
            VfxOperationResult badGpuSub = ws.CommitSimulationTier("sub_sparks", VfxSimulationTierKind.GpuCompute);
            Check(!badGpuSub.Ok && ws.ActiveDocument.FindEmitter("sub_sparks")!.SimulationTier == VfxSimulationTierKind.CpuDeterministic,
                "vfx-0307: CommitSimulationTier rejects CPU->GPU sub-emitter violation");

            // Full end-to-end persistence loop: Edit -> Switch -> Return -> AI Propose -> Accept -> Human Edit -> Selective Undo -> Save -> Reopen.
            ws.LoadTemplate("impact_metal");
            Check(ws.GetDirtyDocumentIds().Contains("fx.impact_metal"),
                "vfx-0307: GetDirtyDocumentIds tracks unsaved open drafts");
            string loopFile = Path.Combine(tmpDir, "studio_loop_test.vfx.json");
            VfxSaveResult loopSaved = ws.SaveActive(loopFile);
            Check(loopSaved.Ok && ws.ActiveDocumentPath == Path.GetFullPath(loopFile) && !ws.IsActiveDocumentDirty,
                "vfx-0307: SaveActive binds ActiveDocumentPath and clears dirty flag");
            using var wsReopen = new VfxEditorWorkspaceModel();
            wsReopen.OpenFile(loopFile);
            Check(wsReopen.ActiveDocument.FindEmitter(addedMeshId) is { RenderMode: VfxRenderKind.Mesh } &&
                  wsReopen.ActiveDocumentPath == Path.GetFullPath(loopFile) &&
                  !wsReopen.IsActiveDocumentDirty,
                "vfx-0307: reopening saved .vfx.json restores authored emitters and clean state");

            // Spec 0310 R4: Non-mutating project directory release check in VfxEditorWorkspaceModel.
            string auditProjDir = Path.Combine(tmpDir, "audit_project");
            Directory.CreateDirectory(auditProjDir);
            string ribbonDisk = Path.Combine(auditProjDir, "ribbon_trail.vfx.json");
            string gpuDisk = Path.Combine(auditProjDir, "gpu_ember_storm.vfx.json");
            File.WriteAllText(ribbonDisk, VfxEffectDocument.CreateRibbonTrail().Serialize(true));
            File.WriteAllText(gpuDisk, VfxEffectDocument.CreateGpuEmberStorm().Serialize(true));

            string beforeDocId = wsReopen.ActiveDocument.Id;
            int beforeRev = wsReopen.CurrentRevision;
            VfxReleaseAuditReport dirDesktop = wsReopen.RunDirectoryReleaseCheck(auditProjDir, catalogPath: null, tierOverride: VfxAuditTier.Desktop);
            Check(dirDesktop.Passed && dirDesktop.TotalAssets == 2 &&
                  wsReopen.LastDirectoryAuditReport == dirDesktop &&
                  wsReopen.AuditEntries.Count == 2 &&
                  wsReopen.AuditEntries.All(static e => !string.IsNullOrWhiteSpace(e.FilePath)),
                "vfx-0310: RunDirectoryReleaseCheck audits disk VFX directory for desktop tier and records FilePath");
            Check(wsReopen.ActiveDocument.Id == beforeDocId && wsReopen.CurrentRevision == beforeRev,
                "vfx-0310: RunDirectoryReleaseCheck never mutates open active draft or revision");

            VfxReleaseAuditReport dirMobile = wsReopen.RunDirectoryReleaseCheck(auditProjDir, catalogPath: null, tierOverride: VfxAuditTier.Mobile);
            Check(!dirMobile.Passed && dirMobile.TargetTier == "mobile" &&
                  dirMobile.FailedAssets == 1 && wsReopen.StatusIsWarning,
                "vfx-0310: RunDirectoryReleaseCheck mobile tier flags gpu_ember_storm without mutating draft");

            // Spec 0314 R2-R3: VfxProjectAssetIndex, OpenOrActivateProjectFile draft safety,
            // VfxEmitter session authoring, and SceneVfxPreviewOverlay live in-memory draft hot-reload + primitive caps.
            string coeditProj = Path.Combine(tmpDir, "coedit_proj");
            string coeditVfxDir = Path.Combine(coeditProj, "assets", "vfx");
            Directory.CreateDirectory(coeditVfxDir);
            string trailPath = Path.Combine(coeditVfxDir, "trail.vfx.json");
            string sparkPath = Path.Combine(coeditVfxDir, "spark.vfx.json");
            VfxEffectDocument trailDoc = VfxEffectDocument.CreateRibbonTrail();
            trailDoc.Id = "fx.coedit.trail";
            VfxEffectDocument sparkDoc = VfxEffectDocument.CreateImpactMetal();
            sparkDoc.Id = "fx.coedit.spark";
            File.WriteAllText(trailPath, trailDoc.Serialize(true));
            File.WriteAllText(sparkPath, sparkDoc.Serialize(true));

            AssetGuid explicitCatGuid = AssetGuid.Parse("31300000-0000-4000-8000-000000000099");
            string coeditCatPath = Path.Combine(coeditProj, "assets", "asset_catalog.txt");
            File.WriteAllText(coeditCatPath,
                $"atlantis_asset_catalog_source_version: 1\nasset: guid={explicitCatGuid} type=vfx root=assets path=vfx/spark.vfx.json\n");

            VfxProjectAssetIndex idx = VfxProjectAssetIndex.Scan(coeditProj, coeditCatPath);
            AssetGuid derivedTrail = VfxProjectAssetIndex.DeriveEffectGuid("fx.coedit.trail");
            AssetGuid derivedSpark = VfxProjectAssetIndex.DeriveEffectGuid("fx.coedit.spark");
            Check(idx.Entries.Count == 2 &&
                  idx.TryFindByGuid(derivedTrail, out VfxProjectAssetEntry? eTrail) && eTrail!.DocumentId == "fx.coedit.trail" &&
                  idx.TryFindByGuid(explicitCatGuid, out VfxProjectAssetEntry? eSparkCat) && eSparkCat!.DocumentId == "fx.coedit.spark" &&
                  idx.TryFindByGuid(derivedSpark, out VfxProjectAssetEntry? eSparkDer) && eSparkDer!.FullPath == eSparkCat.FullPath,
                "vfx-0314: VfxProjectAssetIndex scans assets/vfx and indexes derived + catalog GUIDs");

            // GameplayComponentsSession VfxEmitter authoring (defaults, GSC005 scale validation, undo/redo, save/reopen).
            string sidecarPath = Path.Combine(coeditProj, "gameplay", "scenes", "31300000-0000-4000-8000-000000000001.components.json");
            AssetGuid sceneGuid = AssetGuid.Parse("31300000-0000-4000-8000-000000000001");
            EntityGuid emitterEnt = EntityGuid.Parse("31300000-0000-4000-8000-000000000101");
            var rawEmpty = new GameplaySchemaSnapshot(GameplaySchemaStatus.NoSchemaMetadata, "GameLogic.dll", DateTime.UtcNow,
                null, Array.Empty<GameplayComponentSchema>(), null);
            GameplayComponentsSession vfxSess = GameplayComponentsSession.Load(sceneGuid, sidecarPath, rawEmpty);
            Check(vfxSess.TryAddComponent(emitterEnt, GameplaySchemaInspectorModel.BuiltInVfxEmitterTypeName, out _) &&
                  vfxSess.TrySetField(emitterEnt, GameplaySchemaInspectorModel.BuiltInVfxEmitterTypeName, "EffectAsset",
                      GameplayFieldValue.FromAssetGuid(derivedTrail), out _) &&
                  vfxSess.Validate(new HashSet<EntityGuid> { emitterEnt }).Count == 0,
                "vfx-0314: GameplayComponentsSession authors built-in VfxEmitter cleanly");
            vfxSess.TrySetField(emitterEnt, GameplaySchemaInspectorModel.BuiltInVfxEmitterTypeName, "Scale",
                GameplayFieldValue.FromFloat(GameplayFieldKind.Float32, -1.0), out _);
            Check(vfxSess.Validate(new HashSet<EntityGuid> { emitterEnt }).Any(d => d.Code == "GSC005" && d.Field == "Scale"),
                "vfx-0314: GameplayComponentsSession flags non-positive VfxEmitter.Scale with GSC005");
            Check(vfxSess.Undo(out _) && vfxSess.Validate(new HashSet<EntityGuid> { emitterEnt }).Count == 0 &&
                  vfxSess.TrySave(new HashSet<EntityGuid> { emitterEnt }, out _, out _),
                "vfx-0314: VfxEmitter Undo restores valid Scale and TrySave persists sidecar");

            // SceneVfxPreviewOverlay disk fallback -> OpenOrActivateProjectFile -> unsaved edit live-draft hot-reload!
            var overlayBuilder = new SceneVfxPreviewOverlay();
            float[] identityWorld =
            [
                1, 0, 0, 0,
                0, 1, 0, 0,
                0, 0, 1, 0,
                2, 1, 0, 1,
            ];
            var singleInput = new[]
            {
                new SceneVfxEntityInput(emitterEnt, identityWorld, explicitCatGuid, Vector3.Zero, 1.0f, 0u, true, false, true, true),
            };
            using var wsCoedit = new VfxEditorWorkspaceModel();
            SceneVfxPreviewBuildResult diskPrev = overlayBuilder.Build(singleInput, idx, wsCoedit, tick: 10, showParticles: true);
            Check(diskPrev.Group is not null && diskPrev.ActiveEmitterCount == 1 && diskPrev.LiveDraftCount == 0 && diskPrev.PointCount > 1,
                "vfx-0314: SceneVfxPreviewOverlay simulates disk .vfx.json into depth-tested OverlayGroup");

            bool savedEventFired = false;
            wsCoedit.DocumentSaved += _ => savedEventFired = true;
            wsCoedit.OpenOrActivateProjectFile(sparkPath, coeditCatPath);
            wsCoedit.CommitHumanFieldEdit("smoke", "burstCount", 4.0);
            Check(wsCoedit.IsActiveDocumentDirty, "vfx-0314: Studio draft is dirty before save");
            // Re-activating same file must preserve dirty edit (Spec 0298 asset safety).
            wsCoedit.OpenOrActivateProjectFile(sparkPath, coeditCatPath);
            Check(wsCoedit.ActiveDocument.FindEmitter("smoke")!.BurstCount == 4u && wsCoedit.IsActiveDocumentDirty,
                "vfx-0314: OpenOrActivateProjectFile preserves unsaved draft edits");

            SceneVfxPreviewBuildResult livePrev = overlayBuilder.Build(singleInput, idx, wsCoedit, tick: 10, showParticles: true);
            Check(livePrev.Group is not null && livePrev.LiveDraftCount == 1 && livePrev.PointCount < diskPrev.PointCount,
                "vfx-0314: SceneVfxPreviewOverlay hot-reloads unsaved Studio draft live before Save");
            Check(wsCoedit.SaveActive().Ok && savedEventFired,
                "vfx-0314: SaveActive fires DocumentSaved event for MainWindow refresh");

            // Primitive cap enforcement under heavy multi-emitter stress.
            var stressInputs = Enumerable.Range(0, 24).Select(i =>
                new SceneVfxEntityInput(emitterEnt, identityWorld, explicitCatGuid, new Vector3(i, 0, 0), 1.0f, (uint)(i + 1), true, false, true, false)).ToArray();
            SceneVfxPreviewBuildResult stressPrev = overlayBuilder.Build(stressInputs, idx, wsCoedit, tick: 10, showParticles: true);
            Check(stressPrev.Group is not null &&
                  stressPrev.PointCount <= SceneVfxPreviewOverlay.MaxPreviewPoints &&
                  stressPrev.SegmentCount <= SceneVfxPreviewOverlay.MaxPreviewSegments &&
                  stressPrev.Group.Points.All(static p =>
                      float.IsFinite(p.P.X) && float.IsFinite(p.P.Y) && float.IsFinite(p.P.Z) &&
                      p.SizePixels > 0f && p.Color.R >= 0f && p.Color.R <= 1f && p.Color.A >= 0f && p.Color.A <= 1f),
                "vfx-0314: SceneVfxPreviewOverlay enforces primitive caps and well-formed overlay invariants under load");

            // Spec 0316 R4: VFX Studio project texture discovery (.png + .atex v3 RGBA8), transactional binding, Flipbook controls & Undo/Redo.
            string texProj = Path.Combine(tmpDir, "tex_studio_proj");
            string texSub = Path.Combine(texProj, "assets", "vfx", "textures");
            Directory.CreateDirectory(texSub);
            byte[] sampleAtex = new byte[40 + 32 * 16 * 4];
            sampleAtex[0] = (byte)'A'; sampleAtex[1] = (byte)'T'; sampleAtex[2] = (byte)'L'; sampleAtex[3] = (byte)'T';
            sampleAtex[4] = (byte)'E'; sampleAtex[5] = (byte)'X';
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(sampleAtex.AsSpan(8, 4), 3u);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(sampleAtex.AsSpan(12, 4), 32u);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(sampleAtex.AsSpan(16, 4), 16u);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(sampleAtex.AsSpan(20, 4), 1u);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(sampleAtex.AsSpan(24, 4), 1u);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(sampleAtex.AsSpan(28, 4), 40u);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(sampleAtex.AsSpan(32, 4), 32u * 16u * 4u);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(sampleAtex.AsSpan(36, 4), 0u);
            File.WriteAllBytes(Path.Combine(texSub, "rune_grid.atex"), sampleAtex);
            string texCatGuid = "31500000-0000-4000-8000-0000000000aa";
            string texCatPath = Path.Combine(texProj, "assets", "asset_catalog.txt");
            File.WriteAllText(texCatPath,
                $"atlantis_asset_catalog_source_version: 1\nentry_count: 1\nasset: guid={texCatGuid} type=texture root=assets path=vfx/textures/rune_grid.atex\n",
                new System.Text.UTF8Encoding(false));

            using var wsTex = new VfxEditorWorkspaceModel();
            int texCount = wsTex.LoadProjectTextures(texProj, texCatPath);
            Check(texCount >= 1 &&
                  wsTex.ProjectTextures.Any(static t => t.RelativePath == "assets/vfx/textures/rune_grid.atex" && t.Width == 32 && t.Height == 16 && t.Format == "atex") &&
                  wsTex.ProjectTextures.Any(t => t.CatalogGuid == texCatGuid),
                "vfx-0316: VfxEditorWorkspaceModel discovers project .atex textures and catalog type=texture GUIDs");

            wsTex.LoadTemplate("fire_loop", stageDefaultMobileProposal: false);
            string texEmId = wsTex.ActiveDocument.Emitters[0].Id;
            VfxOperationResult bindTexRes = wsTex.CommitTextureBinding(texEmId, "assets/vfx/textures/rune_grid.atex", null, autoSetTextureMode: true);
            Check(bindTexRes.Ok &&
                  wsTex.ActiveDocument.FindEmitter(texEmId)!.TextureAssetPath == "assets/vfx/textures/rune_grid.atex" &&
                  wsTex.ActiveDocument.FindEmitter(texEmId)!.ProceduralShape == VfxProceduralKind.Texture,
                "vfx-0316: CommitTextureBinding binds project texture and switches ProceduralShape to Texture");

            string? resolvedTexFile = wsTex.ResolveEmitterTextureFilePath(wsTex.ActiveDocument.FindEmitter(texEmId));
            Check(resolvedTexFile is not null && File.Exists(resolvedTexFile) &&
                  VfxTextureCodec.TryDecodeRgba8(File.ReadAllBytes(resolvedTexFile), resolvedTexFile, out VfxTextureInfo? decInfo, out byte[] decRgba, out _, out _) &&
                  decInfo is not null && decInfo.Width == 32 && decInfo.Height == 16 && decRgba.Length == 32 * 16 * 4,
                "vfx-0316: ResolveEmitterTextureFilePath resolves bound .atex for Studio WriteableBitmap thumbnail preview");

            VfxOperationResult flipCommit = wsTex.CommitFlipbookSettings(texEmId, 4, 2, 18.0f, true);
            VfxOperationResult nearCommit = wsTex.CommitTextureNearestFilter(texEmId, true);
            VfxEmitterModel updatedEm = wsTex.ActiveDocument.FindEmitter(texEmId)!;
            Check(flipCommit.Ok && nearCommit.Ok &&
                  updatedEm.FlipbookCols == 4 && updatedEm.FlipbookRows == 2 &&
                  MathF.Abs(updatedEm.FlipbookFps - 18.0f) < 1e-3f && updatedEm.FlipbookBlend && updatedEm.TextureNearestFilter,
                "vfx-0316: CommitFlipbookSettings + CommitTextureNearestFilter commit atomically");

            // Spec 0318 R1 & R3: Workspace PrepareVulkanPreviewAvfx + ExportHotReloadAvfx emit .avfx.textures sidecar
            // with loaded projectRoot/catalog, and Flipbook evaluator progresses across simulated ticks.
            string prevOutDir = Path.Combine(tmpDir, "studio_preview_out");
            (bool prepOk, string? prepAvfx, string prepMsg) = wsTex.PrepareVulkanPreviewAvfx(prevOutDir);
            string prepSidecar = VfxRuntimePreviewLauncher.GetPreviewTextureSidecarPath(prepAvfx ?? "");
            Check(prepOk && prepAvfx is not null && File.Exists(prepAvfx) && File.Exists(prepSidecar),
                $"vfx-0318: PrepareVulkanPreviewAvfx stages sibling .avfx.textures sidecar ({prepMsg})");

            (bool hrOk, string? hrAvfx, string hrMsg) = wsTex.ExportHotReloadAvfx(prevOutDir);
            string hrSidecar = VfxRuntimePreviewLauncher.GetPreviewTextureSidecarPath(hrAvfx ?? "");
            Check(hrOk && hrAvfx is not null && File.Exists(hrAvfx) && File.Exists(hrSidecar),
                $"vfx-0318: ExportHotReloadAvfx stages sibling .avfx.textures sidecar ({hrMsg})");

            wsTex.SeekTick(12);
            (VfxTickSnapshot texSnap, _) = wsTex.EvaluateCurrentTick();
            Check(texSnap.Particles.Count > 0 && texSnap.Particles.Any(static p => p.AgeSeconds > 0.0f),
                "vfx-0318: EvaluateCurrentTick exposes non-zero AgeSeconds/NormalizedAge for Flipbook viewport");
            VfxSimulatedParticle sampleP = texSnap.Particles.First(static p => p.AgeSeconds > 0.0f);
            var (fbF0, fbF1, _) = VfxCpuSimulator.EvaluateFlipbookFrame(updatedEm, sampleP.NormalizedAge, sampleP.AgeSeconds);
            Check(fbF0 >= 0 && fbF0 < 8 && fbF1 == (fbF0 + 1) % 8,
                "vfx-0318: EvaluateFlipbookFrame computes valid wrapped Flipbook frame pair on live simulated particle");

            wsTex.Undo(); // undo nearest
            wsTex.Undo(); // undo flipbook
            wsTex.Undo(); // undo texture binding
            Check(wsTex.ActiveDocument.FindEmitter(texEmId)!.TextureAssetPath is null &&
                  wsTex.ActiveDocument.FindEmitter(texEmId)!.FlipbookCols == 1 &&
                  !wsTex.ActiveDocument.FindEmitter(texEmId)!.TextureNearestFilter,
                "vfx-0316: Undo cleanly reverts nearest filter, flipbook settings, and texture binding");

            // After Undo removes the texture binding, ExportHotReloadAvfx clears the stale .avfx.textures sidecar.
            (bool hrClearOk, string? hrClearAvfx, _) = wsTex.ExportHotReloadAvfx(prevOutDir);
            Check(hrClearOk && hrClearAvfx == hrAvfx && !File.Exists(hrSidecar),
                "vfx-0318: ExportHotReloadAvfx removes stale .avfx.textures sidecar when texture binding is undone");

            // Spec 0324 R2/R3/R4: Studio 3D viewport Gizmos/Links toggles, lossless 2-8 keyframe SizeKeys commit/undo,
            // normalized-age playhead helper, and collision/sub-emitter event markers on live showcase templates.
            using var wsGiz = new VfxEditorWorkspaceModel();
            int gizStateChanges = 0;
            wsGiz.StateChanged += () => gizStateChanges++;
            Check(wsGiz.ShowGizmos && wsGiz.ShowSubEmitters,
                "vfx-0324: ShowGizmos and ShowSubEmitters default to enabled");
            wsGiz.SetShowGizmos(false);
            wsGiz.SetShowSubEmitters(false);
            Check(!wsGiz.ShowGizmos && !wsGiz.ShowSubEmitters && gizStateChanges >= 2,
                "vfx-0324: SetShowGizmos and SetShowSubEmitters update state and emit StateChanged");
            wsGiz.SetShowGizmos(true);
            wsGiz.SetShowSubEmitters(true);

            // Debris_Shatter produces live 3D collision markers on the analytic floor plane.
            wsGiz.LoadTemplate("debris_shatter", stageDefaultMobileProposal: false);
            bool sawCollisionMarker = false;
            for (int tick = 4; tick <= 48; tick += 2)
            {
                wsGiz.SeekTick(tick);
                (VfxTickSnapshot snapDebris, _) = wsGiz.EvaluateCurrentTick();
                if (snapDebris.CollisionMarkers is { Count: > 0 })
                {
                    sawCollisionMarker = true;
                    break;
                }
            }
            Check(sawCollisionMarker,
                "vfx-0324: debris_shatter exposes 3D CollisionMarkers for Studio collision-plane impact rings");

            // Firework_Burst produces live 3D sub-emitter trigger markers.
            wsGiz.LoadTemplate("firework_burst", stageDefaultMobileProposal: false);
            bool sawSubMarker = false;
            for (int tick = 2; tick <= 44; tick += 2)
            {
                wsGiz.SeekTick(tick);
                (VfxTickSnapshot snapFw, _) = wsGiz.EvaluateCurrentTick();
                if (snapFw.SubEmitterMarkers is { Count: > 0 })
                {
                    sawSubMarker = true;
                    break;
                }
            }
            Check(sawSubMarker,
                "vfx-0324: firework_burst exposes 3D SubEmitterMarkers for Studio DAG trigger pulses");

            // Lossless 2-8 keyframe SizeKeys commit, Undo/Redo, ExtractSizeKeysFromEmitter & normalized-age playhead.
            string fwEmId = wsGiz.ActiveDocument.Emitters[0].Id;
            VfxCurveKey[] customKeys =
            [
                new(0.0f, 0.18f),
                new(0.22f, 1.48f),
                new(0.68f, 0.92f),
                new(1.0f, 0.06f),
            ];
            VfxOperationResult keyCommit = wsGiz.CommitSizeKeys(fwEmId, customKeys);
            VfxEmitterModel fwEmAfter = wsGiz.ActiveDocument.FindEmitter(fwEmId)!;
            List<VfxCurveKey> extractedKeys = VfxEditorWorkspaceModel.ExtractSizeKeysFromEmitter(fwEmAfter);
            Check(keyCommit.Ok &&
                  fwEmAfter.SizeKeys is { Count: 4 } &&
                  MathF.Abs(fwEmAfter.SizeKeys[1].Time - 0.22f) < 1e-4f &&
                  MathF.Abs(fwEmAfter.SizeKeys[1].Value - 1.48f) < 1e-4f &&
                  extractedKeys.Count == 4 &&
                  MathF.Abs(fwEmAfter.SizeOverLifeLut[0] - 0.18f) < 1e-3f &&
                  MathF.Abs(fwEmAfter.SizeOverLifeLut[15] - 0.06f) < 1e-3f,
                "vfx-0324: CommitSizeKeys stores lossless SizeKeys and rasterizes 16-sample SizeOverLifeLut");

            wsGiz.Undo();
            Check(wsGiz.ActiveDocument.FindEmitter(fwEmId)!.SizeKeys is null,
                "vfx-0324: Undo cleanly reverts SizeKeys back to legacy null");
            wsGiz.Redo();
            Check(wsGiz.ActiveDocument.FindEmitter(fwEmId)!.SizeKeys is { Count: 4 } &&
                  MathF.Abs(wsGiz.ActiveDocument.FindEmitter(fwEmId)!.SizeKeys![1].Value - 1.48f) < 1e-4f,
                "vfx-0324: Redo cleanly restores lossless 4-key SizeKeys");

            var playheadEm = new VfxEmitterModel { StartTick = 5u, LifeTicksMin = 20u, LifeTicksMax = 20u, LoopCount = 0u, LoopPeriodTicks = 30u };
            float? beforeStart = VfxEditorWorkspaceModel.ComputeEmitterNormalizedAge(playheadEm, 4);
            float? midAge = VfxEditorWorkspaceModel.ComputeEmitterNormalizedAge(playheadEm, 15);
            float? loopedAge = VfxEditorWorkspaceModel.ComputeEmitterNormalizedAge(playheadEm, 40);
            Check(beforeStart is null &&
                  midAge.HasValue && MathF.Abs(midAge.Value - 0.5f) < 1e-4f &&
                  loopedAge.HasValue && MathF.Abs(loopedAge.Value - 0.25f) < 1e-4f,
                "vfx-0324: ComputeEmitterNormalizedAge returns null before StartTick and wraps cleanly across loops");
        }
        finally
        {
            ws.Dispose();
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }
}
