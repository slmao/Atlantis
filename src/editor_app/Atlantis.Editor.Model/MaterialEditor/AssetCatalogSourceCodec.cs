using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Model.MaterialEditor;

public sealed record CatalogSourceEntry(AssetGuid Guid, string Type, string Root, string Path);

public sealed record CatalogParseOutcome(IReadOnlyList<CatalogSourceEntry>? Entries, string? Error)
{
    public bool IsOk => Entries is not null && Error is null;
}

public sealed record TextureImportOutcome(CatalogSourceEntry? Entry, string? FullPath, string? Error)
{
    public bool IsOk => Entry is not null && Error is null;
}

// Lossless C# mirror of src/asset_system/src/asset_catalog_source.cpp (v1) + atomic texture registration.
public static class AssetCatalogSourceCodec
{
    private const string VersionLine = "atlantis_asset_catalog_source_version: 1";
    private static readonly HashSet<string> ValidTypes = new(StringComparer.Ordinal)
        { "mesh", "texture", "material", "scene", "environment", "gltf_import", "vfx" };
    private static readonly HashSet<string> ValidRoots = new(StringComparer.Ordinal) { "assets", "content" };

    public static CatalogParseOutcome Parse(string text)
    {
        if (string.IsNullOrEmpty(text)) return new(null, "Empty catalog source.");
        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n');
        if (lines.Length < 2 || lines[0] != VersionLine)
            return new(null, "Unsupported asset catalog source version.");
        if (!lines[1].StartsWith("entry_count: ", StringComparison.Ordinal) ||
            !int.TryParse(lines[1]["entry_count: ".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out int count) ||
            count != lines.Length - 2)
            return new(null, "Catalog entry_count mismatch.");

        var entries = new List<CatalogSourceEntry>(count);
        var guids = new HashSet<AssetGuid>();
        for (int i = 2; i < lines.Length; ++i)
        {
            string line = lines[i];
            if (!line.StartsWith("asset: ", StringComparison.Ordinal))
                return new(null, $"Malformed catalog entry at line {i + 1}.");
            string[] tokens = line["asset: ".Length..].Split(' ');
            if (tokens.Length != 4 ||
                !tokens[0].StartsWith("guid=", StringComparison.Ordinal) ||
                !tokens[1].StartsWith("type=", StringComparison.Ordinal) ||
                !tokens[2].StartsWith("root=", StringComparison.Ordinal) ||
                !tokens[3].StartsWith("path=", StringComparison.Ordinal))
                return new(null, $"Malformed catalog fields at line {i + 1}.");

            string guidStr = tokens[0][5..];
            string type = tokens[1][5..];
            string root = tokens[2][5..];
            string path = tokens[3][5..];
            if (!AssetGuid.TryParse(guidStr, out AssetGuid guid) || guid.IsNil)
                return new(null, $"Invalid GUID at line {i + 1}.");
            if (!ValidTypes.Contains(type) || !ValidRoots.Contains(root) || !IsNormalizedPath(path))
                return new(null, $"Invalid type/root/path at line {i + 1}.");
            if (!guids.Add(guid))
                return new(null, $"Duplicate GUID {guid}.");

            var entry = new CatalogSourceEntry(guid, type, root, path);
            if (entries.Count > 0 && CompareEntry(entries[^1], entry) >= 0)
                return new(null, $"Unsorted or duplicate path at line {i + 1}.");
            entries.Add(entry);
        }
        return new(entries, null);
    }

    public static string Serialize(IEnumerable<CatalogSourceEntry> entries)
    {
        var sorted = entries.OrderBy(e => e.Root, StringComparer.Ordinal)
            .ThenBy(e => e.Path, StringComparer.Ordinal).ToList();
        var sb = new StringBuilder(sorted.Count * 96 + 64);
        sb.Append(VersionLine).Append('\n');
        sb.Append("entry_count: ").Append(sorted.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (var e in sorted)
            sb.Append("asset: guid=").Append(e.Guid).Append(" type=").Append(e.Type)
                .Append(" root=").Append(e.Root).Append(" path=").Append(e.Path).Append('\n');
        return sb.ToString();
    }

    public static List<CatalogSourceEntry> Upsert(IEnumerable<CatalogSourceEntry> existing, CatalogSourceEntry next)
    {
        var list = existing.Where(e => !(e.Root == next.Root && e.Path == next.Path) && e.Guid != next.Guid).ToList();
        list.Add(next);
        list.Sort(CompareEntry);
        return list;
    }

    public static bool IsNormalizedPath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.StartsWith('/') || path.EndsWith('/') ||
            path.Contains('\\') || path.Contains(' ') || path.Contains("//", StringComparison.Ordinal))
            return false;
        foreach (string seg in path.Split('/'))
            if (seg.Length == 0 || seg is "." or "..") return false;
        return true;
    }

    public static int CompareEntry(CatalogSourceEntry a, CatalogSourceEntry b)
    {
        int rootCmp = string.CompareOrdinal(a.Root, b.Root);
        return rootCmp != 0 ? rootCmp : string.CompareOrdinal(a.Path, b.Path);
    }

    public static void WriteTextAtomically(string finalPath, string content)
    {
        string full = Path.GetFullPath(finalPath);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string temp = full + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) try { File.Delete(temp); } catch (IOException) { }
        }
    }
}

// Copies a local image into <assetsRoot>/textures/ with Spec 0240 R2 color-space suffix and registers in catalog.
public static class MaterialTextureImporter
{
    public const long MaxImageBytes = 32L * 1024 * 1024;
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".dds" };

    public static bool IsDataSlot(MaterialTextureSlotKind slot) =>
        slot is MaterialTextureSlotKind.Normal or MaterialTextureSlotKind.MetallicRoughness or MaterialTextureSlotKind.Occlusion;

    public static string SanitizeSlug(string rawName)
    {
        var sb = new StringBuilder(rawName.Length);
        bool lastUnderscore = false;
        foreach (char c in rawName.ToLowerInvariant())
        {
            if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
            {
                sb.Append(c);
                lastUnderscore = false;
            }
            else if (!lastUnderscore && sb.Length > 0)
            {
                sb.Append('_');
                lastUnderscore = true;
            }
        }
        string slug = sb.ToString().Trim('_');
        if (slug.Length == 0) slug = "texture";
        if (!char.IsLetter(slug[0])) slug = "t_" + slug;
        if (slug.Length > 48) slug = slug[..48].TrimEnd('_');
        return slug;
    }

    public static TextureImportOutcome Import(
        string sourceImagePath,
        string catalogSourcePath,
        string assetsRootPath,
        MaterialTextureSlotKind slot)
    {
        if (string.IsNullOrWhiteSpace(sourceImagePath) || !File.Exists(sourceImagePath))
            return new(null, null, "Selected image file does not exist.");

        string ext = Path.GetExtension(sourceImagePath).ToLowerInvariant();
        if (!SupportedExtensions.Contains(ext))
            return new(null, null, $"Unsupported image format '{ext}'. Use PNG, JPG, or DDS.");

        var info = new FileInfo(sourceImagePath);
        if (info.Length <= 0 || info.Length > MaxImageBytes)
            return new(null, null, "Image file is empty or exceeds the 32 MiB limit.");

        if (!File.Exists(catalogSourcePath))
            return new(null, null, "Catalog source file not found: " + catalogSourcePath);

        CatalogParseOutcome parsed = AssetCatalogSourceCodec.Parse(File.ReadAllText(catalogSourcePath));
        if (!parsed.IsOk) return new(null, null, "Cannot parse catalog source: " + parsed.Error);

        string stem = Path.GetFileNameWithoutExtension(sourceImagePath);
        string slug = SanitizeSlug(stem);
        // Strip trailing color-space suffix before appending canonical _srgb / _unorm (Spec 0240 R2).
        foreach (string tag in new[] { "_srgb", "_unorm", "_linear" })
            if (slug.EndsWith(tag, StringComparison.Ordinal) && slug.Length > tag.Length)
                slug = slug[..^tag.Length];

        bool isDds = ext == ".dds";
        string suffix = isDds ? "" : (IsDataSlot(slot) ? "_unorm" : "_srgb");
        string relPath = $"textures/{slug}{suffix}{ext}";
        string destFull = Path.GetFullPath(Path.Combine(assetsRootPath, relPath.Replace('/', Path.DirectorySeparatorChar)));
        string assetsFull = Path.GetFullPath(assetsRootPath);
        if (!destFull.StartsWith(assetsFull, StringComparison.OrdinalIgnoreCase))
            return new(null, null, "Resolved destination escapes assets root.");

        Directory.CreateDirectory(Path.GetDirectoryName(destFull)!);
        if (!string.Equals(Path.GetFullPath(sourceImagePath), destFull, StringComparison.OrdinalIgnoreCase))
            File.Copy(sourceImagePath, destFull, overwrite: true);

        CatalogSourceEntry? existing = parsed.Entries!.FirstOrDefault(e => e.Root == "assets" && e.Path == relPath);
        CatalogSourceEntry entry = existing ?? new CatalogSourceEntry(new AssetGuid(Guid.NewGuid()), "texture", "assets", relPath);
        if (existing is null)
        {
            var updated = AssetCatalogSourceCodec.Upsert(parsed.Entries!, entry);
            AssetCatalogSourceCodec.WriteTextAtomically(catalogSourcePath, AssetCatalogSourceCodec.Serialize(updated));
        }
        return new(entry, destFull, null);
    }
}
