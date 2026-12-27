using System;
using System.IO;
using System.Linq;
using Atlantis.Editor.Model;
using Atlantis.Editor.Model.MaterialEditor;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private static void MaterialStudioChecks(string repo)
    {
        // 1. Parse and round-trip every committed .material.txt fixture in repo/assets/materials/.
        string matDir = Path.Combine(repo, "assets", "materials");
        string[] matFiles = Directory.GetFiles(matDir, "*.material.txt", SearchOption.AllDirectories);
        Check(matFiles.Length >= 10, $"MaterialStudio: found {matFiles.Length} repo material fixtures");
        foreach (string file in matFiles)
        {
            string raw = File.ReadAllText(file);
            MaterialParseOutcome parsed = MaterialSourceCodec.Parse(raw);
            Check(parsed.IsOk, $"MaterialStudio: parse {Path.GetFileName(file)} ({parsed.Error})");
            if (!parsed.IsOk || parsed.Document!.IsReadOnlyKind) continue;

            string serialized = MaterialSourceCodec.Serialize(parsed.Document!);
            MaterialParseOutcome reparsed = MaterialSourceCodec.Parse(serialized);
            Check(reparsed.IsOk && reparsed.Document == parsed.Document,
                $"MaterialStudio: lossless round-trip for {Path.GetFileName(file)}");
        }

        // 2. Verify v10..v15 version selection, shared ARM packed maps (Spec 0306), and validation rules.
        var gBase = new AssetGuid(Guid.Parse("11111111-1111-4111-8111-111111111111"));
        var gNorm = new AssetGuid(Guid.Parse("22222222-2222-4222-8222-222222222222"));
        var gArm = new AssetGuid(Guid.Parse("33333333-3333-4333-8333-333333333333"));
        var gEm = new AssetGuid(Guid.Parse("44444444-4444-4444-8444-444444444444"));

        var mappedMirrorDoc = new MaterialSourceDocument
        {
            Kind = MaterialShadingKind.PbrDirectLit,
            TextureAsset = gBase,
            NormalMapAsset = gNorm,
            MetallicRoughnessMapAsset = gArm,
            OcclusionMapAsset = gArm,
            EmissiveTextureAsset = gEm,
            EmissiveR = 1.5f, EmissiveG = 0.5f, EmissiveB = 0.25f,
            AlphaMode = MaterialAlphaState.Mask,
            AlphaCutoff = 0.35f,
            MirrorBackfaceNormal = true,
            Filter = MaterialFilterMode.Nearest,
            AddressMode = MaterialAddressState.ClampToEdge,
        };
        Check(!mappedMirrorDoc.Validate().Any(i => i.Severity == MaterialIssueSeverity.Error),
            "MaterialStudio: v15 Mask + shared ARM + mirrorBackfaceNormal validates cleanly");
        string v15Text = MaterialSourceCodec.Serialize(mappedMirrorDoc);
        Check(v15Text.StartsWith("atlantis_material_source_version: 15\n", StringComparison.Ordinal),
            "MaterialStudio: serializes v15 header for mapped + mirror");
        MaterialParseOutcome v15Parsed = MaterialSourceCodec.Parse(v15Text);
        Check(v15Parsed.IsOk && v15Parsed.Document == mappedMirrorDoc,
            "MaterialStudio: v15 mapped-mirror round-trips identically");

        // Kind & Alpha transitions clean incompatible fields automatically.
        var blendDoc = mappedMirrorDoc.WithAlphaMode(MaterialAlphaState.Blend);
        Check(blendDoc.MetallicRoughnessMapAsset is null && blendDoc.OcclusionMapAsset is null && !blendDoc.MirrorBackfaceNormal,
            "MaterialStudio: switching to Blend clears incompatible MR/AO/mirror");
        var unlitDoc = mappedMirrorDoc.WithKind(MaterialShadingKind.UnlitTextured);
        Check(unlitDoc.AlphaMode == MaterialAlphaState.Opaque && unlitDoc.NormalMapAsset is null && !unlitDoc.HasEmissive,
            "MaterialStudio: switching to Unlit clears PBR-only fields");

        // Negative validation checks.
        var missingTex = new MaterialSourceDocument();
        Check(missingTex.Validate().Any(i => i.Code == "MissingBaseTexture"),
            "MaterialStudio: missing base texture flagged as error");
        var illegalMirror = new MaterialSourceDocument { TextureAsset = gBase, MirrorBackfaceNormal = true };
        Check(illegalMirror.Validate().Any(i => i.Code == "MirrorBackfaceUnsupported"),
            "MaterialStudio: mirror backface without Mask + Normal flagged");

        // 3. Parse and round-trip repo/assets/asset_catalog.txt.
        string repoCatText = File.ReadAllText(Path.Combine(repo, "assets", "asset_catalog.txt"));
        CatalogParseOutcome repoCat = AssetCatalogSourceCodec.Parse(repoCatText);
        Check(repoCat.IsOk && repoCat.Entries!.Count > 20, "MaterialStudio: repo asset_catalog.txt parses cleanly");
        string reserializedCat = AssetCatalogSourceCodec.Serialize(repoCat.Entries!);
        CatalogParseOutcome reparsedCat = AssetCatalogSourceCodec.Parse(reserializedCat);
        Check(reparsedCat.IsOk && reparsedCat.Entries!.SequenceEqual(repoCat.Entries!),
            "MaterialStudio: asset_catalog.txt round-trips losslessly");

        // 4. Temp workspace end-to-end: texture import (_srgb/_unorm/.dds) + presets + undo/redo + atomic material save.
        string tempRoot = Path.Combine(Path.GetTempPath(), "atlantis_mat_studio_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            string assetsDir = Path.Combine(tempRoot, "assets");
            Directory.CreateDirectory(assetsDir);
            string catPath = Path.Combine(assetsDir, "asset_catalog.txt");
            AssetCatalogSourceCodec.WriteTextAtomically(catPath, AssetCatalogSourceCodec.Serialize([]));

            string srcColor = Path.Combine(tempRoot, "Brick Albedo.png");
            string srcNormal = Path.Combine(tempRoot, "Brick_Normal.png");
            string srcDds = Path.Combine(tempRoot, "sky_panel.dds");
            File.WriteAllBytes(srcColor, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            File.WriteAllBytes(srcNormal, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            File.WriteAllBytes(srcDds, [0x44, 0x44, 0x53, 0x20, 0x7C, 0x00, 0x00, 0x00]);

            var ws = new MaterialStudioWorkspaceModel();
            ws.ConfigureWorkspace(new MaterialWorkspaceRoot(catPath, assetsDir, CanAutoCook: false));
            ws.NewMaterial("brick_wall");

            TextureImportOutcome colorImp = ws.ImportTextureForSlot(srcColor, MaterialTextureSlotKind.BaseColor);
            Check(colorImp.IsOk && colorImp.Entry!.Path == "textures/brick_albedo_srgb.png",
                $"MaterialStudio: BaseColor PNG imports with _srgb suffix ({colorImp.Entry?.Path})");
            TextureImportOutcome normImp = ws.ImportTextureForSlot(srcNormal, MaterialTextureSlotKind.Normal);
            Check(normImp.IsOk && normImp.Entry!.Path == "textures/brick_normal_unorm.png",
                $"MaterialStudio: Normal PNG imports with _unorm suffix ({normImp.Entry?.Path})");
            TextureImportOutcome ddsImp = ws.ImportTextureForSlot(srcDds, MaterialTextureSlotKind.MetallicRoughness);
            Check(ddsImp.IsOk && ddsImp.Entry!.Path == "textures/sky_panel.dds",
                $"MaterialStudio: DDS keeps original extension without suffix ({ddsImp.Entry?.Path})");

            // Re-importing same texture path deduplicates catalog entry.
            TextureImportOutcome dupImp = ws.ImportTextureForSlot(srcColor, MaterialTextureSlotKind.Emissive);
            Check(dupImp.IsOk && dupImp.Entry!.Guid == colorImp.Entry!.Guid,
                "MaterialStudio: identical target path reuses existing catalog GUID");

            // Apply preset + undo/redo.
            ws.ApplyPreset(MaterialPresets.All.First(p => p.Name == "Foliage"));
            Check(ws.Document.AlphaMode == MaterialAlphaState.Mask && ws.CanUndo,
                "MaterialStudio: Foliage preset sets Mask mode and pushes undo");
            Check(ws.Undo() && ws.Document.AlphaMode == MaterialAlphaState.Opaque,
                "MaterialStudio: Undo restores previous state");
            Check(ws.Redo() && ws.Document.AlphaMode == MaterialAlphaState.Mask,
                "MaterialStudio: Redo reapplies preset");

            // Save material atomically and re-open by GUID.
            MaterialSaveOutcome saved = ws.Save();
            Check(saved.Succeeded && saved.SavedGuid is { IsNil: false } && File.Exists(saved.FullPath!),
                $"MaterialStudio: atomic Save succeeds ({saved.Message})");
            Check(!ws.IsDirty && !ws.IsNewMaterial, "MaterialStudio: Save clears dirty/new flags");

            var wsReload = new MaterialStudioWorkspaceModel();
            wsReload.ConfigureWorkspace(new MaterialWorkspaceRoot(catPath, assetsDir, CanAutoCook: false));
            Check(wsReload.OpenByGuid(saved.SavedGuid!.Value) && !wsReload.IsReadOnlySource &&
                  wsReload.Document == ws.Document,
                "MaterialStudio: OpenByGuid reloads saved .material.txt identically");

            // Read-only imported fallback -> DuplicateAsEditable flow.
            var unknownGuid = new AssetGuid(Guid.NewGuid());
            Check(wsReload.OpenByGuid(unknownGuid, "ImportedMat") && wsReload.IsReadOnlySource,
                "MaterialStudio: non-project material opens read-only");
            wsReload.DuplicateAsEditable("imported_custom");
            Check(!wsReload.IsReadOnlySource && wsReload.IsNewMaterial && wsReload.MaterialName == "imported_custom",
                "MaterialStudio: DuplicateAsEditable converts read-only material to editable draft");

            // CLI argument parsing parity (--material / --material-smoke).
            var parsedMat = Atlantis.Editor.Program.ParseArgs(["--material", saved.FullPath!]);
            Check(parsedMat.Error is null && parsedMat.MaterialMode && !parsedMat.MaterialSmoke &&
                  string.Equals(parsedMat.MaterialTarget, saved.FullPath, StringComparison.OrdinalIgnoreCase),
                "MaterialStudio: ParseArgs --material <file>");
            var parsedSmoke = Atlantis.Editor.Program.ParseArgs(["--material-smoke"]);
            Check(parsedSmoke.Error is null && parsedSmoke.MaterialMode && parsedSmoke.MaterialSmoke,
                "MaterialStudio: ParseArgs --material-smoke");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
