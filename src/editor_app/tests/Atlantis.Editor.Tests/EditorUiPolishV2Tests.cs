using System;
using System.IO;
using Atlantis.Gameplay.Assets;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private static void EditorUiPolishV2Checks(string repo)
    {
        // R1: Upgraded Windows-native UI & monospace tabular-numeral font stacks.
        Check(EditorVisuals.UiFont.Name.Contains("Segoe UI Variable Text", StringComparison.Ordinal),
            "Spec 0201 R1: UiFont starts with Segoe UI Variable Text");
        Check(EditorVisuals.MonoFont.Name.Contains("Cascadia Mono", StringComparison.Ordinal),
            "Spec 0201 R1: MonoFont starts with Cascadia Mono");

        // R2: Extended vector icon set & semantic component/asset visual mappings.
        foreach (var (name, path) in new[]
                 {
                     ("Sparkles", EditorVisuals.Sparkles),
                     ("Eye", EditorVisuals.Eye),
                     ("EyeOff", EditorVisuals.EyeOff),
                     ("Duplicate", EditorVisuals.Duplicate),
                     ("Trash", EditorVisuals.Trash),
                     ("Copy", EditorVisuals.Copy),
                     ("Edit", EditorVisuals.Edit),
                     ("Reset", EditorVisuals.Reset),
                     ("DropToSurface", EditorVisuals.DropToSurface),
                     ("Texture", EditorVisuals.Texture),
                     ("Environment", EditorVisuals.Environment),
                     ("Bookmark", EditorVisuals.Bookmark),
                     ("Compass", EditorVisuals.Compass),
                     ("NewFile", EditorVisuals.NewFile),
                     ("SaveAs", EditorVisuals.SaveAs),
                     ("AlignSurface", EditorVisuals.AlignSurface),
                     ("Eyedropper", EditorVisuals.Eyedropper),
                 })
        {
            Check(!string.IsNullOrWhiteSpace(path) && path.StartsWith("M", StringComparison.Ordinal),
                $"Spec 0201 R2: icon {name} has valid SVG path data");
        }

        Check(EditorVisuals.ComponentVisual("Transform").Icon == EditorVisuals.Move &&
              EditorVisuals.ComponentVisual("Camera").Tint == EditorVisuals.TypeCamera &&
              EditorVisuals.ComponentVisual("Light").Tint == EditorVisuals.TypeLight &&
              EditorVisuals.ComponentVisual("Renderable").Icon == EditorVisuals.Cube,
            "Spec 0201 R2: ComponentVisual returns semantic icons and tints");

        Check(EditorVisuals.AssetVisual(AssetType.Mesh).Tint == EditorVisuals.TypeMesh &&
              EditorVisuals.AssetVisual(AssetType.Material).Tint == EditorVisuals.TypeMaterial &&
              EditorVisuals.AssetVisual(AssetType.Texture).Tint == EditorVisuals.TypeTexture &&
              EditorVisuals.AssetVisual(AssetType.Environment).Tint == EditorVisuals.TypeEnvironment &&
              EditorVisuals.AssetVisual(AssetType.Scene).Tint == EditorVisuals.TypeScene,
            "Spec 0201 R2: AssetVisual returns semantic tints for every asset kind");

        // R3/R4: Verify split EditorVisuals.Icons.cs and key direct-workflow surfaces exist.
        string editorDir = Path.Combine(repo, "src", "editor_app", "Atlantis.Editor");
        Check(File.Exists(Path.Combine(editorDir, "EditorVisuals.Icons.cs")),
            "Spec 0201 R2: EditorVisuals.Icons.cs partial exists");

        string visuals = File.ReadAllText(Path.Combine(editorDir, "EditorVisuals.cs"));
        Check(visuals.Contains("editor-switch", StringComparison.Ordinal) &&
              visuals.Contains("mono-input", StringComparison.Ordinal) &&
              visuals.Contains("hierarchy-inline-actions", StringComparison.Ordinal),
            "Spec 0201 R3/R4: EditorVisuals registers editor-switch, mono-input, and hierarchy-inline-actions styles");

        string menus = File.ReadAllText(Path.Combine(editorDir, "MainWindow.Menus.cs"));
        Check(menus.Contains("OpenSceneFileModal(", StringComparison.Ordinal) &&
              menus.Contains("EditorVisuals.MenuRow(", StringComparison.Ordinal),
            "Spec 0201 R2/R4: MainWindow.Menus wires icon+shortcut MenuRow and centered scene-file modal");

        string hierarchy = File.ReadAllText(Path.Combine(editorDir, "MainWindow.Hierarchy.cs"));
        Check(hierarchy.Contains("hierarchy-inline-action", StringComparison.Ordinal) &&
              hierarchy.Contains("EditorVisuals.EyeOff", StringComparison.Ordinal),
            "Spec 0201 R4: MainWindow.Hierarchy adds inline hover Eye/Focus row actions");

        string postProc = File.ReadAllText(Path.Combine(editorDir, "MainWindow.PostProcessing.cs"));
        Check(postProc.Contains("UpdateRenderingTogglePresentation", StringComparison.Ordinal) &&
              postProc.Contains("EditorVisuals.Sparkles", StringComparison.Ordinal) &&
              postProc.Contains("editor-switch", StringComparison.Ordinal),
            "Spec 0201 R3/R4: MainWindow.PostProcessing uses explicit Sparkles+Rendering toggle and editor-switch");
    }
}
