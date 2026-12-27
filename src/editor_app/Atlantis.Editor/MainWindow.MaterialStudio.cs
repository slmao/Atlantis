using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Atlantis.Editor.MaterialEditor;
using Atlantis.Editor.Model;
using Atlantis.Editor.Model.MaterialEditor;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Assets;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace Atlantis.Editor;

// Material Studio integration: direct source authoring, image import, Inspector edit action, and cook+reload (Spec 0337 R3).
public sealed partial class MainWindow
{
    private MaterialStudioWindow? _materialStudioWindow;
    private MaterialStudioWorkspaceModel? _materialStudioModel;

    private MaterialWorkspaceRoot? ResolveMaterialWorkspaceRoot() =>
        MaterialStudioWorkspaceModel.DiscoverRoot(
            _options.ProjectManifest,
            _options.CatalogSourcePath,
            _options.AssetsRoot,
            _options.SavedSceneCheckout,
            _documentState.State?.Source);

    internal void OpenMaterialStudioWindow(
        AssetGuid? materialGuid = null,
        string? fallbackName = null,
        EntityGuid? assignTargetEntity = null,
        bool createNew = false)
    {
        if (_leaveInProgress || _shuttingDown) return;
        CloseWorkspaceMenus();

        var root = ResolveMaterialWorkspaceRoot();
        _materialStudioModel ??= new MaterialStudioWorkspaceModel();
        _materialStudioModel.ConfigureWorkspace(root, _assetBrowser.Items);

        if (createNew || materialGuid is null || materialGuid.Value.IsNil)
        {
            _materialStudioModel.NewMaterial(fallbackName ?? "new_material");
        }
        else
        {
            MaterialRecipe? fallback = _selectedMaterial?.Material == materialGuid.Value
                ? _selectedMaterial.Recipe : null;
            _materialStudioModel.OpenByGuid(materialGuid.Value, fallbackName, fallback);
        }

        if (_materialStudioWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }

        EntityGuid? pendingAssign = assignTargetEntity;
        var win = new MaterialStudioWindow(_materialStudioModel, async saved =>
            await CookAndReloadAfterMaterialSaveAsync(saved, pendingAssign));
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_materialStudioWindow, win)) _materialStudioWindow = null;
        };
        _materialStudioWindow = win;
        win.Show(this);
    }

    private async Task<string> CookAndReloadAfterMaterialSaveAsync(MaterialSaveOutcome saved, EntityGuid? assignEntity)
    {
        if (!saved.Succeeded || saved.SavedGuid is not AssetGuid guid)
            return saved.Message;

        if (_options.ProjectManifest is not { } manifest || string.IsNullOrWhiteSpace(_options.ProjectCliPath))
            return $"Saved {saved.RelativePath}. Rebuild catalog to view changes in Runtime.";

        if (_projectWorkflowBusy)
            return $"Saved {saved.RelativePath}. Another project build is running; rebuild when ready.";

        _projectWorkflowBusy = true;
        try
        {
            ProjectCliResult res = await ProjectWorkflowRunner.RunBuildAsync(manifest, _options.ProjectCliPath!);
            if (!res.Succeeded)
            {
                string err = res.CombinedOutput.Trim();
                if (err.Length > 200) err = err[..200] + "…";
                _editLine.Text = "Material cook failed: " + err;
                return "Cook failed: " + err;
            }
        }
        finally { _projectWorkflowBusy = false; }

        bool reloaded = await ReloadRuntimeAfterAssetCookAsync("Applying updated material to Viewport…");
        if (!reloaded)
            return $"Saved & cooked {saved.RelativePath}. Restart Runtime to refresh Viewport.";

        if (assignEntity is EntityGuid target && _selection.Node == target)
            _worker?.CommitField("Renderable.materialAsset", guid.ToString());

        _editLine.Text = $"Material '{saved.RelativePath}' saved & applied.";
        return $"Saved, cooked, and reloaded Viewport ({saved.RelativePath}).";
    }

    // Inline Edit Material button shown directly inside the Inspector Renderable.materialAsset well.
    private Button? BuildInlineEditMaterialButton(InspectorField field, EntityGuid? sourceSubject)
    {
        if (field.Path != "Renderable.materialAsset") return null;
        var btn = new Button
        {
            Content = "Edit",
            MinHeight = 24, MinWidth = 24, Width = 24, Height = 24,
            Padding = new Thickness(2),
            Focusable = false,
        };
        EditorVisuals.WorkspaceGlyph(btn, EditorVisuals.Edit, "");
        AutomationProperties.SetName(btn, "Edit Material in Material Studio");
        ToolTip.SetTip(btn, "Edit Material in Material Studio (or create new if unassigned)");
        btn.Click += (_, _) =>
        {
            AssetGuid? current = field.Value is PropertyValue pv && pv.TryGetAsset(out AssetGuid g) && !g.IsNil
                ? g : null;
            string? name = current is AssetGuid matGuid
                ? _assetBrowser.Items.FirstOrDefault(a => a.Guid == matGuid) is { } sum ? EditorVisuals.AssetName(sum) : null
                : null;
            OpenMaterialStudioWindow(current, name, assignTargetEntity: sourceSubject, createNew: current is null);
        };
        return btn;
    }

    private async Task QuickImportTextureToProjectAsync()
    {
        MaterialWorkspaceRoot? root = ResolveMaterialWorkspaceRoot();
        if (root is null)
        {
            _editLine.Text = "No writable project assets/asset_catalog.txt found for image import.";
            return;
        }
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import Texture Image (PNG, JPG, DDS)",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Textures (PNG, JPG, DDS)") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.dds"] },
            ],
        });
        string? picked = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(picked)) return;

        string lower = Path.GetFileNameWithoutExtension(picked).ToLowerInvariant();
        var slot = lower.Contains("normal") || lower.Contains("_nrm") ? MaterialTextureSlotKind.Normal
            : lower.Contains("rough") || lower.Contains("metal") || lower.Contains("_arm") || lower.Contains("_orm")
                ? MaterialTextureSlotKind.MetallicRoughness
            : lower.Contains("ao") || lower.Contains("occlusion") ? MaterialTextureSlotKind.Occlusion
            : MaterialTextureSlotKind.BaseColor;

        TextureImportOutcome outcome = MaterialTextureImporter.Import(
            picked, root.CatalogSourcePath, root.AssetsRootPath, slot);
        if (!outcome.IsOk)
        {
            _editLine.Text = "Image import failed: " + outcome.Error;
            return;
        }
        _materialStudioModel?.ConfigureWorkspace(root, _assetBrowser.Items);
        _editLine.Text = $"Imported {outcome.Entry!.Path} ({outcome.Entry.Guid}).";
        if (root.CanAutoCook && _options.ProjectManifest is { } manifest && !string.IsNullOrWhiteSpace(_options.ProjectCliPath))
        {
            _editLine.Text = $"Cooking imported texture {outcome.Entry.Path}…";
            ProjectCliResult res = await ProjectWorkflowRunner.RunBuildAsync(manifest, _options.ProjectCliPath!);
            if (res.Succeeded)
            {
                await ReloadRuntimeAfterAssetCookAsync("Reloading Viewport with imported texture…");
                _editLine.Text = $"Imported & cooked {outcome.Entry.Path}.";
            }
            else _editLine.Text = $"Imported {outcome.Entry.Path}, but project cook failed.";
        }
    }

    private bool AssignAssetToSelectedEntity(AssetSummary asset)
    {
        if (_worker is null || _selection.Nodes.Count != 1 ||
            _inspectorShown is not { } shown || shown.Subject != _selection.Node)
            return false;
        string? fieldPath = asset.Type switch
        {
            AssetType.Material => "Renderable.materialAsset",
            AssetType.Mesh => "Renderable.meshAsset",
            _ => null,
        };
        if (fieldPath is null || !shown.Fields.Any(f => f.Path == fieldPath && f.Editable))
            return false;
        _worker.CommitField(fieldPath, asset.Guid.ToString());
        _editLine.Text = $"Assigned {EditorVisuals.AssetName(asset)} to {fieldPath}.";
        return true;
    }

    private void WireAssetsStudioEnhancements(Button quickNewMaterial, Button quickImportImage)
    {
        quickNewMaterial.Click += (_, _) => OpenMaterialStudioWindow(createNew: true);
        quickImportImage.Click += async (_, _) => await QuickImportTextureToProjectAsync();

        _assetsList.DoubleTapped += (_, _) =>
        {
            if (_assetsList.SelectedItem is not AssetSummary asset) return;
            if (asset.Type == AssetType.Material)
                OpenMaterialStudioWindow(asset.Guid, EditorVisuals.AssetName(asset));
            else if (asset.Type == AssetType.Mesh && _addMesh.IsEnabled)
                AddMeshToScene();
        };

        var ctxMenu = new MenuFlyout { Placement = PlacementMode.Pointer };
        var editMat = new MenuItem { Header = "Edit in Material Studio", Icon = EditorVisuals.WorkspaceIcon(EditorVisuals.Edit, EditorVisuals.TypeMaterial, 14) };
        var dupMat = new MenuItem { Header = "Duplicate as Editable Material", Icon = EditorVisuals.WorkspaceIcon(EditorVisuals.Duplicate, EditorVisuals.Muted, 14) };
        var assignSel = new MenuItem { Header = "Assign to Selected Node", Icon = EditorVisuals.WorkspaceIcon(EditorVisuals.Check, EditorVisuals.Accent, 14) };
        var addScene = new MenuItem { Header = "Add Mesh to Scene", Icon = EditorVisuals.WorkspaceIcon(EditorVisuals.Plus, EditorVisuals.TypeMesh, 14) };
        var copyGuid = new MenuItem { Header = "Copy Asset GUID", Icon = EditorVisuals.WorkspaceIcon(EditorVisuals.Copy, EditorVisuals.Muted, 14) };
        ctxMenu.Items.Add(editMat);
        ctxMenu.Items.Add(dupMat);
        ctxMenu.Items.Add(assignSel);
        ctxMenu.Items.Add(addScene);
        ctxMenu.Items.Add(new Separator());
        ctxMenu.Items.Add(copyGuid);

        editMat.Click += (_, _) =>
        {
            if (_assetsList.SelectedItem is AssetSummary { Type: AssetType.Material } a)
                OpenMaterialStudioWindow(a.Guid, EditorVisuals.AssetName(a));
        };
        dupMat.Click += (_, _) =>
        {
            if (_assetsList.SelectedItem is not AssetSummary { Type: AssetType.Material } a) return;
            OpenMaterialStudioWindow(a.Guid, EditorVisuals.AssetName(a));
            _materialStudioModel?.DuplicateAsEditable();
        };
        assignSel.Click += (_, _) =>
        {
            if (_assetsList.SelectedItem is AssetSummary a) AssignAssetToSelectedEntity(a);
        };
        addScene.Click += (_, _) => { if (_addMesh.IsEnabled) AddMeshToScene(); };
        copyGuid.Click += async (_, _) =>
        {
            if (_assetsList.SelectedItem is AssetSummary a && Clipboard is { } cb)
            {
                await cb.SetTextAsync(a.Guid.ToString());
                _editLine.Text = "Copied GUID " + a.Guid;
            }
        };
        ctxMenu.Opening += (_, _) =>
        {
            var sel = _assetsList.SelectedItem as AssetSummary;
            bool isMat = sel?.Type == AssetType.Material;
            bool isMesh = sel?.Type == AssetType.Mesh;
            editMat.IsVisible = dupMat.IsVisible = isMat;
            addScene.IsVisible = isMesh;
            addScene.IsEnabled = isMesh && _addMesh.IsEnabled;
            assignSel.IsVisible = isMat || isMesh;
            assignSel.IsEnabled = sel is not null && _selection.Nodes.Count == 1 && _inspectorShown?.Subject == _selection.Node;
            copyGuid.IsEnabled = sel is not null;
        };
        _assetsList.ContextFlyout = ctxMenu;
    }
}
