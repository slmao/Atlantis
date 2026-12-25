using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Atlantis.Gameplay;
using Atlantis.Vfx.Authoring;

namespace Atlantis.Editor.Model.VfxEditor;

// One indexed project *.vfx.json asset with deterministic EffectGuid + budget summary (Spec 0314 R2 / ADR 0348 D2).
public sealed record VfxProjectAssetEntry(
    AssetGuid EffectGuid,
    AssetGuid DerivedGuid,
    AssetGuid? CatalogGuid,
    string DocumentId,
    string DisplayName,
    string RelativePath,
    string FullPath,
    int EmitterCount,
    bool HasCustomMesh,
    bool HasGpuCompute,
    bool DesktopBudgetPass,
    bool MobileBudgetPass,
    DateTime LastWriteUtc,
    string? ParseError = null)
{
    public string PickerLabel => string.IsNullOrEmpty(ParseError)
        ? $"{DocumentId}  ({RelativePath})"
        : $"{DocumentId}  [Invalid]  ({RelativePath})";

    public string BudgetBadge => !string.IsNullOrEmpty(ParseError)
        ? "ERROR"
        : MobileBudgetPass
            ? "Desktop+Mobile PASS"
            : DesktopBudgetPass
                ? "Desktop PASS / Mobile WARN"
                : "Budget WARN";
}

// Pure headless project VFX asset index scanning <projectRoot>/assets/vfx/**/*.vfx.json (Spec 0314 R2).
public sealed class VfxProjectAssetIndex
{
    private readonly Dictionary<AssetGuid, VfxProjectAssetEntry> _byGuid = new();
    private readonly Dictionary<string, VfxProjectAssetEntry> _byDocumentId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, VfxProjectAssetEntry> _byFullPath = new(StringComparer.OrdinalIgnoreCase);

    public string ProjectRoot { get; }
    public IReadOnlyList<VfxProjectAssetEntry> Entries { get; }

    private VfxProjectAssetIndex(string projectRoot, IReadOnlyList<VfxProjectAssetEntry> entries)
    {
        ProjectRoot = projectRoot;
        Entries = entries;
        foreach (VfxProjectAssetEntry entry in entries)
        {
            if (!entry.EffectGuid.IsNil) _byGuid.TryAdd(entry.EffectGuid, entry);
            if (!entry.DerivedGuid.IsNil) _byGuid.TryAdd(entry.DerivedGuid, entry);
            if (entry.CatalogGuid is { } cg && !cg.IsNil) _byGuid.TryAdd(cg, entry);
            if (!string.IsNullOrWhiteSpace(entry.DocumentId)) _byDocumentId.TryAdd(entry.DocumentId, entry);
            if (!string.IsNullOrWhiteSpace(entry.FullPath)) _byFullPath.TryAdd(entry.FullPath, entry);
        }
    }

    public static VfxProjectAssetIndex Empty(string projectRoot = "") =>
        new(projectRoot, Array.Empty<VfxProjectAssetEntry>());

    public bool TryFindByGuid(AssetGuid guid, out VfxProjectAssetEntry? entry)
    {
        if (guid.IsNil) { entry = null; return false; }
        return _byGuid.TryGetValue(guid, out entry);
    }

    public bool TryFindByDocumentId(string? documentId, out VfxProjectAssetEntry? entry)
    {
        if (string.IsNullOrWhiteSpace(documentId)) { entry = null; return false; }
        return _byDocumentId.TryGetValue(documentId.Trim(), out entry);
    }

    public bool TryFindByPath(string? filePath, out VfxProjectAssetEntry? entry)
    {
        if (string.IsNullOrWhiteSpace(filePath)) { entry = null; return false; }
        try
        {
            return _byFullPath.TryGetValue(Path.GetFullPath(filePath), out entry);
        }
        catch (Exception)
        {
            entry = null;
            return false;
        }
    }

    public static AssetGuid DeriveEffectGuid(string documentId) =>
        AssetGuid.Parse(VfxEffectDocument.DeriveEffectGuidString(documentId));

    public static VfxProjectAssetIndex Scan(string projectRoot, string? catalogPath = null)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot))
            return Empty(projectRoot ?? string.Empty);

        string fullRoot = Path.GetFullPath(projectRoot);
        string vfxRoot = Path.Combine(fullRoot, "assets", "vfx");
        if (!Directory.Exists(vfxRoot))
            return Empty(fullRoot);

        Dictionary<string, AssetGuid> catalogGuidsByRel = LoadCatalogVfxGuids(fullRoot, catalogPath);
        string[] files = Directory.GetFiles(vfxRoot, "*.vfx.json", SearchOption.AllDirectories);
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);

        var entries = new List<VfxProjectAssetEntry>(files.Length);
        int[] keyframes = [0, 12, 24, 48];
        foreach (string file in files)
        {
            string fullPath = Path.GetFullPath(file);
            string relPath = Path.GetRelativePath(fullRoot, fullPath).Replace('\\', '/');
            DateTime mtime = File.GetLastWriteTimeUtc(fullPath);

            try
            {
                string json = File.ReadAllText(fullPath, Encoding.UTF8);
                VfxEffectDocument doc = VfxEffectDocument.Deserialize(json);
                string docId = string.IsNullOrWhiteSpace(doc.Id)
                    ? Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(fullPath))
                    : doc.Id.Trim();
                AssetGuid derivedGuid = DeriveEffectGuid(docId);
                AssetGuid? catGuid = catalogGuidsByRel.TryGetValue(relPath, out AssetGuid foundCat) && !foundCat.IsNil
                    ? foundCat
                    : null;
                AssetGuid primaryGuid = catGuid ?? derivedGuid;

                VfxSimulationSummary sim = VfxCpuSimulator.Simulate(doc, 60u, keyframes);
                (_, int gpuCount, int meshCount, bool desktopPass, bool mobilePass) =
                    VfxBatchVerifier.EvaluateBudget(doc, sim);

                entries.Add(new VfxProjectAssetEntry(
                    EffectGuid: primaryGuid,
                    DerivedGuid: derivedGuid,
                    CatalogGuid: catGuid,
                    DocumentId: docId,
                    DisplayName: string.IsNullOrWhiteSpace(doc.DisplayName) ? docId : doc.DisplayName,
                    RelativePath: relPath,
                    FullPath: fullPath,
                    EmitterCount: doc.Emitters.Count,
                    HasCustomMesh: meshCount > 0,
                    HasGpuCompute: gpuCount > 0,
                    DesktopBudgetPass: desktopPass,
                    MobileBudgetPass: mobilePass,
                    LastWriteUtc: mtime,
                    ParseError: doc.IsReadOnly ? doc.ReadOnlyReason : null));
            }
            catch (Exception ex)
            {
                string fallbackId = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(fullPath));
                AssetGuid derivedGuid = DeriveEffectGuid(fallbackId);
                entries.Add(new VfxProjectAssetEntry(
                    EffectGuid: derivedGuid,
                    DerivedGuid: derivedGuid,
                    CatalogGuid: null,
                    DocumentId: fallbackId,
                    DisplayName: fallbackId,
                    RelativePath: relPath,
                    FullPath: fullPath,
                    EmitterCount: 0,
                    HasCustomMesh: false,
                    HasGpuCompute: false,
                    DesktopBudgetPass: false,
                    MobileBudgetPass: false,
                    LastWriteUtc: mtime,
                    ParseError: ex.Message));
            }
        }

        entries.Sort(static (a, b) =>
        {
            int cmp = string.CompareOrdinal(a.DocumentId, b.DocumentId);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.RelativePath, b.RelativePath);
        });
        return new VfxProjectAssetIndex(fullRoot, entries);
    }

    private static Dictionary<string, AssetGuid> LoadCatalogVfxGuids(string projectRoot, string? catalogPath)
    {
        var map = new Dictionary<string, AssetGuid>(StringComparer.OrdinalIgnoreCase);
        string resolved = !string.IsNullOrWhiteSpace(catalogPath)
            ? catalogPath
            : Path.Combine(projectRoot, "assets", "asset_catalog.txt");
        if (!File.Exists(resolved)) return map;

        try
        {
            foreach (string rawLine in File.ReadLines(resolved, Encoding.UTF8))
            {
                string line = rawLine.Trim();
                if (!line.StartsWith("asset:", StringComparison.Ordinal)) continue;
                string? guidTok = null, typeTok = null, rootTok = null, pathTok = null;
                foreach (string tok in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (tok.StartsWith("guid=", StringComparison.Ordinal)) guidTok = tok[5..];
                    else if (tok.StartsWith("type=", StringComparison.Ordinal)) typeTok = tok[5..];
                    else if (tok.StartsWith("root=", StringComparison.Ordinal)) rootTok = tok[5..];
                    else if (tok.StartsWith("path=", StringComparison.Ordinal)) pathTok = tok[5..];
                }
                if (!string.Equals(typeTok, "vfx", StringComparison.Ordinal) ||
                    string.IsNullOrWhiteSpace(guidTok) || string.IsNullOrWhiteSpace(pathTok) ||
                    !AssetGuid.TryParse(guidTok, out AssetGuid guid) || guid.IsNil)
                {
                    continue;
                }
                string rel = string.IsNullOrWhiteSpace(rootTok)
                    ? pathTok.Replace('\\', '/')
                    : $"{rootTok.TrimEnd('/', '\\')}/{pathTok.TrimStart('/', '\\')}".Replace('\\', '/');
                map[rel] = guid;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return map;
    }
}
