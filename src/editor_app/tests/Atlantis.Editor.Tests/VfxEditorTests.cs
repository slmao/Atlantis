using System;
using System.IO;
using Atlantis.Editor.Model.VfxEditor;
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
        }
        finally
        {
            ws.Dispose();
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }
}
