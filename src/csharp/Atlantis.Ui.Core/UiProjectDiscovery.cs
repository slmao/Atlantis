using System;
using System.Collections.Generic;
using System.IO;
using Atlantis.Ui.Core.Bindings;

namespace Atlantis.Ui.Core;

// Shared zero-load project ui_catalog.json discovery for Editor, CLI, and MCP without loading GameLogic (Spec 0249 R7).
public static class UiProjectDiscovery
{
    public static string? TryFindCatalogDirectory(string? fileOrDirectoryPath, string? projectRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(fileOrDirectoryPath))
        {
            string? dir = File.Exists(fileOrDirectoryPath)
                ? Path.GetDirectoryName(Path.GetFullPath(fileOrDirectoryPath))
                : (Directory.Exists(fileOrDirectoryPath) ? Path.GetFullPath(fileOrDirectoryPath) : null);

            string? cur = dir;
            for (int depth = 0; cur is not null && depth < 6; ++depth)
            {
                if (File.Exists(Path.Combine(cur, "ui_catalog.json")))
                    return cur;
                string nested = Path.Combine(cur, "assets", "ui");
                if (File.Exists(Path.Combine(nested, "ui_catalog.json")))
                    return nested;
                cur = Path.GetDirectoryName(cur);
            }
        }

        if (!string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot))
        {
            string direct = Path.Combine(projectRoot, "ui_catalog.json");
            if (File.Exists(direct)) return Path.GetFullPath(projectRoot);
            string assetsUi = Path.Combine(projectRoot, "assets", "ui");
            if (File.Exists(Path.Combine(assetsUi, "ui_catalog.json"))) return Path.GetFullPath(assetsUi);
        }

        return null;
    }

    public static (UiProjectCatalog? Catalog, string? UiDir, IReadOnlyList<UiDiagnostic> Diagnostics) TryLoadForPath(
        string? fileOrDirectoryPath, string? projectRoot = null)
    {
        string? uiDir = TryFindCatalogDirectory(fileOrDirectoryPath, projectRoot);
        if (uiDir is null) return (null, null, Array.Empty<UiDiagnostic>());
        var (cat, diags) = UiProjectCatalog.LoadFromDirectory(uiDir);
        return (cat, uiDir, diags);
    }
}
