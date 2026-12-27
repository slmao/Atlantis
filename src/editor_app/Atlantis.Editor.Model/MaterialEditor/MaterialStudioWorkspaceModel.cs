using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Assets;

namespace Atlantis.Editor.Model.MaterialEditor;

public sealed record MaterialWorkspaceRoot(string CatalogSourcePath, string AssetsRootPath, bool CanAutoCook);

public sealed record MaterialTextureChoice(
    AssetGuid Guid,
    string DisplayName,
    string LogicalPath,
    string? LocalImagePath,
    bool IsLinearHint);

public sealed record MaterialSaveOutcome(
    bool Succeeded,
    AssetGuid? SavedGuid,
    string? RelativePath,
    string? FullPath,
    string Message);

// Avalonia-free headless ViewModel for Material Studio (Spec 0337 R2).
public sealed class MaterialStudioWorkspaceModel
{
    private readonly Stack<MaterialSourceDocument> _undo = new();
    private readonly Stack<MaterialSourceDocument> _redo = new();
    private MaterialSourceDocument _document = new();
    private MaterialSourceDocument _savedSnapshot = new();
    private readonly List<MaterialTextureChoice> _textures = [];

    public MaterialWorkspaceRoot? WorkspaceRoot { get; private set; }
    public AssetGuid? MaterialGuid { get; private set; }
    public string MaterialName { get; private set; } = "new_material";
    public string? RelativePath { get; private set; }
    public bool IsNewMaterial { get; private set; } = true;
    public bool IsReadOnlySource { get; private set; }
    public string? ReadOnlyReason { get; private set; }
    public string StatusMessage { get; private set; } = "";

    public MaterialSourceDocument Document => _document;
    public IReadOnlyList<MaterialTextureChoice> Textures => _textures;
    public IReadOnlyList<MaterialValidationIssue> Issues => _document.Validate();
    public bool HasErrors => Issues.Any(i => i.Severity == MaterialIssueSeverity.Error);
    public bool IsDirty => IsNewMaterial || _document != _savedSnapshot;
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public bool CanSave => WorkspaceRoot is not null && !IsReadOnlySource && !HasErrors &&
        IsValidMaterialName(MaterialName);

    public event Action? Changed;

    public static MaterialWorkspaceRoot? DiscoverRoot(
        StandaloneProjectManifest? manifest,
        string? explicitCatalogSource,
        string? explicitAssetsRoot,
        string? checkoutHint,
        string? openSceneSource)
    {
        if (manifest is not null && File.Exists(manifest.CatalogSourcePath) && Directory.Exists(manifest.AssetsRootPath))
            return new(manifest.CatalogSourcePath, manifest.AssetsRootPath, CanAutoCook: true);

        if (!string.IsNullOrWhiteSpace(explicitCatalogSource) && !string.IsNullOrWhiteSpace(explicitAssetsRoot) &&
            File.Exists(explicitCatalogSource) && Directory.Exists(explicitAssetsRoot))
            return new(Path.GetFullPath(explicitCatalogSource), Path.GetFullPath(explicitAssetsRoot), CanAutoCook: false);

        foreach (string? hint in new[] { checkoutHint, openSceneSource })
        {
            if (string.IsNullOrWhiteSpace(hint)) continue;
            string? dir = File.Exists(hint) ? Path.GetDirectoryName(Path.GetFullPath(hint)) : Path.GetFullPath(hint);
            for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); ++depth)
            {
                string cat = Path.Combine(dir, "assets", "asset_catalog.txt");
                string assets = Path.Combine(dir, "assets");
                if (File.Exists(cat) && Directory.Exists(assets))
                    return new(Path.GetFullPath(cat), Path.GetFullPath(assets), CanAutoCook: false);
                dir = Path.GetDirectoryName(dir);
            }
        }
        return null;
    }

    public static bool IsValidMaterialName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 64) return false;
        if (!char.IsLetter(name[0])) return false;
        foreach (char c in name)
            if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_')) return false;
        return true;
    }

    public void ConfigureWorkspace(MaterialWorkspaceRoot? root, IEnumerable<AssetSummary>? runtimeCatalog = null)
    {
        WorkspaceRoot = root;
        RefreshTextureInventory(runtimeCatalog);
        Changed?.Invoke();
    }

    public void RefreshTextureInventory(IEnumerable<AssetSummary>? runtimeCatalog = null)
    {
        _textures.Clear();
        var seen = new HashSet<AssetGuid>();
        if (WorkspaceRoot is { } root && File.Exists(root.CatalogSourcePath))
        {
            CatalogParseOutcome parsed = AssetCatalogSourceCodec.Parse(File.ReadAllText(root.CatalogSourcePath));
            if (parsed.IsOk)
            {
                foreach (var entry in parsed.Entries!.Where(e => e.Type == "texture"))
                {
                    if (!seen.Add(entry.Guid)) continue;
                    string? local = entry.Root == "assets"
                        ? Path.GetFullPath(Path.Combine(root.AssetsRootPath, entry.Path.Replace('/', Path.DirectorySeparatorChar)))
                        : null;
                    if (local is not null && !File.Exists(local)) local = null;
                    _textures.Add(new(entry.Guid, Path.GetFileNameWithoutExtension(entry.Path),
                        entry.Path, local, IsLikelyLinearPath(entry.Path)));
                }
            }
        }
        if (runtimeCatalog is not null)
        {
            foreach (var asset in runtimeCatalog.Where(a => a.Type == AssetType.Texture))
            {
                if (!seen.Add(asset.Guid)) continue;
                string path = asset.LogicalPath ?? asset.Source;
                string name = !string.IsNullOrWhiteSpace(asset.DisplayName) ? asset.DisplayName : Path.GetFileNameWithoutExtension(path);
                _textures.Add(new(asset.Guid, name, path, LocalImagePath: null, IsLikelyLinearPath(path)));
            }
        }
        _textures.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
    }

    public void NewMaterial(string name = "new_material", AssetGuid? defaultBaseTexture = null)
    {
        _undo.Clear();
        _redo.Clear();
        IsNewMaterial = true;
        IsReadOnlySource = false;
        ReadOnlyReason = null;
        MaterialGuid = null;
        MaterialName = MaterialTextureImporter.SanitizeSlug(name);
        RelativePath = $"materials/{MaterialName}.material.txt";
        AssetGuid baseTex = defaultBaseTexture ?? _textures.FirstOrDefault(t => !t.IsLinearHint)?.Guid
            ?? _textures.FirstOrDefault()?.Guid ?? default;
        _document = new MaterialSourceDocument { TextureAsset = baseTex };
        _savedSnapshot = _document;
        StatusMessage = "Editing new material draft.";
        Changed?.Invoke();
    }

    public bool OpenByGuid(AssetGuid guid, string? fallbackDisplayName = null, MaterialRecipe? runtimeFallback = null)
    {
        _undo.Clear();
        _redo.Clear();
        MaterialGuid = guid;
        if (WorkspaceRoot is { } root && File.Exists(root.CatalogSourcePath))
        {
            CatalogParseOutcome cat = AssetCatalogSourceCodec.Parse(File.ReadAllText(root.CatalogSourcePath));
            CatalogSourceEntry? entry = cat.IsOk ? cat.Entries!.FirstOrDefault(e => e.Guid == guid && e.Type == "material") : null;
            if (entry is { Root: "assets" })
            {
                string full = Path.GetFullPath(Path.Combine(root.AssetsRootPath, entry.Path.Replace('/', Path.DirectorySeparatorChar)));
                if (File.Exists(full))
                {
                    MaterialParseOutcome parsed = MaterialSourceCodec.Parse(File.ReadAllText(full));
                    if (parsed.IsOk)
                    {
                        IsNewMaterial = false;
                        IsReadOnlySource = parsed.Document!.IsReadOnlyKind;
                        ReadOnlyReason = IsReadOnlySource ? "Terrain splat (v16) materials are read-only." : null;
                        RelativePath = entry.Path;
                        MaterialName = StripMaterialExtension(Path.GetFileName(entry.Path));
                        _document = parsed.Document!;
                        _savedSnapshot = _document;
                        StatusMessage = $"Loaded {entry.Path}.";
                        Changed?.Invoke();
                        return true;
                    }
                    StatusMessage = "Failed to parse material: " + parsed.Error;
                    Changed?.Invoke();
                    return false;
                }
            }
        }

        // Imported or read-only catalog material: load values for inspection and offer 1-click Duplicate as Editable.
        IsNewMaterial = false;
        IsReadOnlySource = true;
        ReadOnlyReason = "Imported or read-only catalog material. Click Duplicate as Editable to customize.";
        MaterialName = MaterialTextureImporter.SanitizeSlug(fallbackDisplayName ?? "material_copy");
        RelativePath = null;
        _document = runtimeFallback is not null ? FromRuntimeRecipe(runtimeFallback) : new MaterialSourceDocument();
        _savedSnapshot = _document;
        StatusMessage = ReadOnlyReason;
        Changed?.Invoke();
        return true;
    }

    public bool OpenFile(string filePath)
    {
        if (!File.Exists(filePath)) return false;
        MaterialParseOutcome parsed = MaterialSourceCodec.Parse(File.ReadAllText(filePath));
        if (!parsed.IsOk) { StatusMessage = "Parse error: " + parsed.Error; Changed?.Invoke(); return false; }

        _undo.Clear();
        _redo.Clear();
        IsNewMaterial = false;
        IsReadOnlySource = parsed.Document!.IsReadOnlyKind;
        ReadOnlyReason = IsReadOnlySource ? "Terrain splat (v16) materials are read-only." : null;
        MaterialName = StripMaterialExtension(Path.GetFileName(filePath));
        string full = Path.GetFullPath(filePath);
        if (WorkspaceRoot is { } root && full.StartsWith(Path.GetFullPath(root.AssetsRootPath), StringComparison.OrdinalIgnoreCase))
        {
            RelativePath = Path.GetRelativePath(root.AssetsRootPath, full).Replace('\\', '/');
            if (File.Exists(root.CatalogSourcePath))
            {
                var cat = AssetCatalogSourceCodec.Parse(File.ReadAllText(root.CatalogSourcePath));
                MaterialGuid = cat.IsOk ? cat.Entries!.FirstOrDefault(e => e.Root == "assets" && e.Path == RelativePath)?.Guid : null;
            }
        }
        else
        {
            RelativePath = full;
            MaterialGuid = null;
        }
        _document = parsed.Document!;
        _savedSnapshot = _document;
        StatusMessage = "Opened " + Path.GetFileName(filePath);
        Changed?.Invoke();
        return true;
    }

    public void DuplicateAsEditable(string? newName = null)
    {
        string baseSlug = MaterialTextureImporter.SanitizeSlug(newName ?? (MaterialName + "_copy"));
        _undo.Clear();
        _redo.Clear();
        IsNewMaterial = true;
        IsReadOnlySource = false;
        ReadOnlyReason = null;
        MaterialGuid = null;
        MaterialName = baseSlug;
        RelativePath = $"materials/{baseSlug}.material.txt";
        if (_document.IsReadOnlyKind) _document = new MaterialSourceDocument { TextureAsset = _document.TextureAsset };
        _savedSnapshot = _document;
        StatusMessage = $"Duplicated as editable material '{MaterialName}'.";
        Changed?.Invoke();
    }

    public void SetMaterialName(string name)
    {
        string trimmed = name.Trim();
        if (MaterialName == trimmed) return;
        MaterialName = trimmed;
        if (IsNewMaterial) RelativePath = $"materials/{trimmed}.material.txt";
        Changed?.Invoke();
    }

    public void ApplyEdit(Func<MaterialSourceDocument, MaterialSourceDocument> edit, bool recordUndo = true)
    {
        if (IsReadOnlySource) return;
        MaterialSourceDocument next = edit(_document);
        if (next == _document) return;
        if (recordUndo)
        {
            _undo.Push(_document);
            _redo.Clear();
        }
        _document = next;
        Changed?.Invoke();
    }

    public void ApplyPreset(MaterialPreset preset) => ApplyEdit(preset.Apply);

    public bool Undo()
    {
        if (_undo.Count == 0) return false;
        _redo.Push(_document);
        _document = _undo.Pop();
        Changed?.Invoke();
        return true;
    }

    public bool Redo()
    {
        if (_redo.Count == 0) return false;
        _undo.Push(_document);
        _document = _redo.Pop();
        Changed?.Invoke();
        return true;
    }

    public TextureImportOutcome ImportTextureForSlot(string sourceImagePath, MaterialTextureSlotKind slot)
    {
        if (WorkspaceRoot is not { } root)
            return new(null, null, "No writable project assets root is configured.");
        TextureImportOutcome outcome = MaterialTextureImporter.Import(
            sourceImagePath, root.CatalogSourcePath, root.AssetsRootPath, slot);
        if (!outcome.IsOk)
        {
            StatusMessage = outcome.Error ?? "Texture import failed.";
            Changed?.Invoke();
            return outcome;
        }
        RefreshTextureInventory();
        ApplyEdit(doc => doc.WithTexture(slot, outcome.Entry!.Guid));
        StatusMessage = $"Imported {outcome.Entry!.Path} into {slot}.";
        Changed?.Invoke();
        return outcome;
    }

    public MaterialSaveOutcome Save()
    {
        if (WorkspaceRoot is not { } root)
            return FailSave("No writable project assets root is available.");
        if (IsReadOnlySource)
            return FailSave(ReadOnlyReason ?? "Material is read-only. Duplicate as Editable first.");
        if (!IsValidMaterialName(MaterialName))
            return FailSave("Material name must use lowercase letters, digits, or underscores starting with a letter.");
        var firstError = Issues.FirstOrDefault(i => i.Severity == MaterialIssueSeverity.Error);
        if (firstError is not null)
            return FailSave(firstError.Message);

        if (!File.Exists(root.CatalogSourcePath))
            return FailSave("Catalog source not found: " + root.CatalogSourcePath);
        CatalogParseOutcome cat = AssetCatalogSourceCodec.Parse(File.ReadAllText(root.CatalogSourcePath));
        if (!cat.IsOk) return FailSave("Invalid catalog source: " + cat.Error);

        string relPath = IsNewMaterial || string.IsNullOrWhiteSpace(RelativePath)
            ? $"materials/{MaterialName}.material.txt"
            : RelativePath!;
        if (!AssetCatalogSourceCodec.IsNormalizedPath(relPath))
            return FailSave("Invalid material relative path: " + relPath);

        if (IsNewMaterial && cat.Entries!.Any(e => e.Root == "assets" && e.Path == relPath))
            return FailSave($"Material '{relPath}' already exists. Choose a different name.");

        string fullPath = Path.GetFullPath(Path.Combine(root.AssetsRootPath, relPath.Replace('/', Path.DirectorySeparatorChar)));
        string serialized = MaterialSourceCodec.Serialize(_document);
        AssetCatalogSourceCodec.WriteTextAtomically(fullPath, serialized);

        AssetGuid guid = MaterialGuid ?? new AssetGuid(Guid.NewGuid());
        if (IsNewMaterial || !cat.Entries!.Any(e => e.Guid == guid && e.Root == "assets" && e.Path == relPath))
        {
            var updated = AssetCatalogSourceCodec.Upsert(cat.Entries!, new CatalogSourceEntry(guid, "material", "assets", relPath));
            AssetCatalogSourceCodec.WriteTextAtomically(root.CatalogSourcePath, AssetCatalogSourceCodec.Serialize(updated));
        }

        MaterialGuid = guid;
        RelativePath = relPath;
        IsNewMaterial = false;
        _savedSnapshot = _document;
        StatusMessage = $"Saved {relPath}.";
        Changed?.Invoke();
        return new(true, guid, relPath, fullPath, StatusMessage);
    }

    private MaterialSaveOutcome FailSave(string message)
    {
        StatusMessage = message;
        Changed?.Invoke();
        return new(false, null, null, null, message);
    }

    private static MaterialSourceDocument FromRuntimeRecipe(MaterialRecipe r) => new()
    {
        Kind = MaterialShadingKind.PbrDirectLit,
        TextureAsset = r.Values.Texture,
        Filter = r.Filter == MaterialFilter.Nearest ? MaterialFilterMode.Nearest : MaterialFilterMode.Linear,
        AddressMode = r.Address == MaterialAddress.ClampToEdge ? MaterialAddressState.ClampToEdge : MaterialAddressState.Repeat,
        BaseColorR = r.Values.Red, BaseColorG = r.Values.Green, BaseColorB = r.Values.Blue, BaseColorA = 1f,
        Metallic = r.Values.Metallic, Roughness = r.Values.Roughness,
        NormalMapAsset = r.Values.NormalMap,
        MetallicRoughnessMapAsset = r.Values.MetallicRoughnessMap,
        OcclusionMapAsset = r.Values.OcclusionMap,
        EmissiveTextureAsset = r.Values.EmissiveTexture,
        EmissiveR = r.Values.EmissiveRed, EmissiveG = r.Values.EmissiveGreen, EmissiveB = r.Values.EmissiveBlue,
    };

    private static string StripMaterialExtension(string fileName) =>
        fileName.EndsWith(".material.txt", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^".material.txt".Length]
            : Path.GetFileNameWithoutExtension(fileName);

    private static bool IsLikelyLinearPath(string path)
    {
        string lower = path.ToLowerInvariant();
        return lower.Contains("_unorm") || lower.Contains("_linear") || lower.Contains("normal") ||
            lower.Contains("roughness") || lower.Contains("metallic") || lower.Contains("occlusion") ||
            lower.Contains("_arm") || lower.Contains("_orm");
    }
}
