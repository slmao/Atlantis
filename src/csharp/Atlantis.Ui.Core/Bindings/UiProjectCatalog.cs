using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Ui.Core.Components;
using Atlantis.Ui.Core.Text;
using Atlantis.Ui.Core.Themes;

namespace Atlantis.Ui.Core.Bindings;

public sealed record UiCatalogDataPort(
    string Name,
    UiPropKind Kind,
    string? Format = null,
    string? SampleValue = null,
    bool Required = false,
    string? Placeholder = null,
    string? Description = null);

public sealed record UiCatalogActionPort(string Name, string? Description = null);

// Zero-load static project UI contract (atlantis.ui_catalog/1) shared across Runtime, Editor, and CLI/MCP.
public sealed class UiProjectCatalog
{
    public const string CurrentSchema = "atlantis.ui_catalog/1";

    public string? BaseDirectory { get; private set; }
    public Dictionary<string, UiCatalogDataPort> DataPorts { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, UiCatalogActionPort> Actions { get; } = new(StringComparer.Ordinal);
    public UiComponentRegistry Components { get; } = new();
    public UiThemeRegistry Themes { get; } = new();
    public UiFontRegistry Fonts { get; } = new();
    public Dictionary<string, string> FontDirectories { get; } = new(StringComparer.Ordinal);
    public bool HasBakedFonts { get; private set; }
    public Dictionary<string, Dictionary<string, string>> Localization { get; } = new(StringComparer.OrdinalIgnoreCase);

    // Resolves a baked font page PNG path relative to its owning .afont manifest directory.
    public string? ResolveFontPagePath(UiFontAsset font, int pageIndex)
    {
        if (pageIndex < 0 || pageIndex >= font.Pages.Count) return null;
        string pageName = font.Pages[pageIndex];
        if (string.IsNullOrWhiteSpace(pageName)) return null;
        if (FontDirectories.TryGetValue(font.Name, out string? fontDir))
        {
            string p = Path.Combine(fontDir, pageName);
            if (File.Exists(p)) return p;
        }
        return ResolveAssetPath(pageName);
    }

    // Resolves a UI asset path (image/font) relative to ui_catalog.json directory.
    public string? ResolveAssetPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        if (Path.IsPathRooted(relativePath)) return File.Exists(relativePath) ? relativePath : null;
        if (string.IsNullOrEmpty(BaseDirectory)) return null;
        string full = Path.Combine(BaseDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(full) ? full : null;
    }

    public UiWidgetCatalog BuildWidgetCatalog()
    {
        UiWidgetCatalog cat = UiWidgetCatalog.Default.CloneWithExtensions();
        Components.RegisterAllInto(cat);
        return cat;
    }

    public UiPortCatalog BuildPortCatalog()
    {
        var ports = new UiPortCatalog();
        foreach (UiCatalogDataPort dp in DataPorts.Values) ports.AddData(dp.Name, dp.Kind, dp.Description);
        foreach (UiCatalogActionPort ap in Actions.Values) ports.AddAction(ap.Name, ap.Description);
        return ports;
    }

    public string? ResolveLocalizedText(string locale, string key)
    {
        if (Localization.TryGetValue(locale, out var map) && map.TryGetValue(key, out string? v)) return v;
        if (Localization.TryGetValue("en", out var en) && en.TryGetValue(key, out string? ev)) return ev;
        return null;
    }

    public static (UiProjectCatalog? Catalog, IReadOnlyList<UiDiagnostic> Diagnostics) LoadFromDirectory(string uiDir)
    {
        string catalogPath = Path.Combine(uiDir, "ui_catalog.json");
        if (!File.Exists(catalogPath))
            return (null, new[] { UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"UI catalog not found: {catalogPath}") });
        string json = File.ReadAllText(catalogPath, Encoding.UTF8);
        return Parse(json, uiDir);
    }

    public static (UiProjectCatalog? Catalog, IReadOnlyList<UiDiagnostic> Diagnostics) Parse(string json, string? baseDirectory = null)
    {
        var diags = new List<UiDiagnostic>();
        JsonDocument jdoc;
        try { jdoc = JsonDocument.Parse(json); }
        catch (JsonException ex)
        {
            diags.Add(UiDiagnostic.Error(UiErrorCode.MalformedJson, $"Invalid ui_catalog JSON: {ex.Message}"));
            return (null, diags);
        }

        using (jdoc)
        {
            JsonElement r = jdoc.RootElement;
            string schema = r.TryGetProperty("schema", out JsonElement s) && s.ValueKind == JsonValueKind.String ? (s.GetString() ?? "") : "";
            if (!string.Equals(schema, CurrentSchema, StringComparison.Ordinal))
            {
                diags.Add(UiDiagnostic.Error(UiErrorCode.UnsupportedSchemaVersion, $"Unsupported catalog schema '{schema}'."));
                return (null, diags);
            }

            var catalog = new UiProjectCatalog { BaseDirectory = baseDirectory };

            if (r.TryGetProperty("dataPorts", out JsonElement dpEl) && dpEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in dpEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string name = item.TryGetProperty("name", out JsonElement n) ? (n.GetString() ?? "") : "";
                    if (string.IsNullOrEmpty(name)) continue;
                    UiPropKind kind = Enum.TryParse<UiPropKind>(
                        item.TryGetProperty("type", out JsonElement t) ? t.GetString() : "String", true, out UiPropKind pk) ? pk : UiPropKind.String;
                    string? fmt = item.TryGetProperty("format", out JsonElement f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
                    string? sample = item.TryGetProperty("sampleValue", out JsonElement sv) ? (sv.ValueKind == JsonValueKind.String ? sv.GetString() : sv.GetRawText()) : null;
                    bool req = item.TryGetProperty("required", out JsonElement rq) && rq.ValueKind == JsonValueKind.True;
                    string? ph = item.TryGetProperty("placeholder", out JsonElement p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                    string? desc = item.TryGetProperty("description", out JsonElement d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                    catalog.DataPorts[name] = new UiCatalogDataPort(name, kind, fmt, sample, req, ph, desc);
                }
            }

            if (r.TryGetProperty("actions", out JsonElement actEl) && actEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in actEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        string name = item.GetString() ?? "";
                        if (!string.IsNullOrEmpty(name)) catalog.Actions[name] = new UiCatalogActionPort(name);
                    }
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        string name = item.TryGetProperty("name", out JsonElement n) ? (n.GetString() ?? "") : "";
                        string? desc = item.TryGetProperty("description", out JsonElement d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                        if (!string.IsNullOrEmpty(name)) catalog.Actions[name] = new UiCatalogActionPort(name, desc);
                    }
                }
            }

            if (r.TryGetProperty("localization", out JsonElement locEl) && locEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty localeProp in locEl.EnumerateObject())
                {
                    if (localeProp.Value.ValueKind != JsonValueKind.Object) continue;
                    var table = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (JsonProperty entry in localeProp.Value.EnumerateObject())
                        if (entry.Value.ValueKind == JsonValueKind.String) table[entry.Name] = entry.Value.GetString() ?? "";
                    catalog.Localization[localeProp.Name] = table;
                }
            }

            if (!string.IsNullOrEmpty(baseDirectory) && r.TryGetProperty("components", out JsonElement compEl) && compEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in compEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    string path = Path.Combine(baseDirectory, item.GetString() ?? "");
                    if (!File.Exists(path))
                    {
                        diags.Add(UiDiagnostic.Error(UiErrorCode.MissingComponent, $"Component file not found: {path}"));
                        continue;
                    }
                    var (comp, cDiags) = UiComponentDefinition.Parse(File.ReadAllText(path, Encoding.UTF8));
                    diags.AddRange(cDiags);
                    if (comp is not null) catalog.Components.Register(comp);
                }
            }

            if (!string.IsNullOrEmpty(baseDirectory) && r.TryGetProperty("themes", out JsonElement themeEl) && themeEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in themeEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    string path = Path.Combine(baseDirectory, item.GetString() ?? "");
                    if (!File.Exists(path))
                    {
                        diags.Add(UiDiagnostic.Error(UiErrorCode.MissingThemeToken, $"Theme file not found: {path}"));
                        continue;
                    }
                    var (theme, tDiags) = UiThemeDefinition.Parse(File.ReadAllText(path, Encoding.UTF8));
                    diags.AddRange(tDiags);
                    if (theme is not null) catalog.Themes.Register(theme);
                }
            }

            if (!string.IsNullOrEmpty(baseDirectory) && r.TryGetProperty("fonts", out JsonElement fontEl) && fontEl.ValueKind == JsonValueKind.Array)
            {
                bool firstFont = true;
                foreach (JsonElement item in fontEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) continue;
                    string rel = item.GetString() ?? "";
                    string path = Path.Combine(baseDirectory, rel.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(path))
                    {
                        diags.Add(UiDiagnostic.Error(UiErrorCode.MissingAsset, $"Font manifest not found: {path}"));
                        continue;
                    }
                    try
                    {
                        UiFontAsset font = UiFontAsset.LoadFromFile(path);
                        string fontDir = Path.GetDirectoryName(path) ?? baseDirectory;
                        catalog.FontDirectories[font.Name] = fontDir;
                        catalog.Fonts.Register(font, isDefault: firstFont, isFallback: true);
                        catalog.HasBakedFonts = true;
                        firstFont = false;
                        foreach (string page in font.Pages)
                        {
                            string pagePath = Path.Combine(fontDir, page);
                            if (!File.Exists(pagePath))
                                diags.Add(UiDiagnostic.Error(UiErrorCode.MissingAsset, $"Font atlas page not found: {pagePath}"));
                        }
                    }
                    catch (Exception ex)
                    {
                        diags.Add(UiDiagnostic.Error(UiErrorCode.MalformedJson, $"Failed loading font '{rel}': {ex.Message}"));
                    }
                }
            }

            return (diags.Any(static d => d.Severity == UiDiagnosticSeverity.Error) ? null : catalog, diags);
        }
    }
}
