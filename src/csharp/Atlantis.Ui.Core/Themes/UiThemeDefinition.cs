using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Atlantis.Ui.Core.Themes;

// Semantic UI theme resource (atlantis.ui_theme/1) resolving $token:<Name> values without mutating source JSON.
public sealed class UiThemeDefinition
{
    public const string CurrentSchema = "atlantis.ui_theme/1";
    public const string TokenPrefix = "$token:";

    public string Id { get; set; } = string.Empty;
    public string Version { get; set; } = "1.0.0";
    public string Specifier => $"{Id}@{Version}";
    public string? FallbackTheme { get; set; }
    public Dictionary<string, UiPropValue> Tokens { get; } = new(StringComparer.Ordinal);

    public static (UiThemeDefinition? Theme, IReadOnlyList<UiDiagnostic> Diagnostics) Parse(string json)
    {
        var diags = new List<UiDiagnostic>();
        JsonDocument jdoc;
        try { jdoc = JsonDocument.Parse(json); }
        catch (JsonException ex)
        {
            diags.Add(UiDiagnostic.Error(UiErrorCode.MalformedJson, $"Invalid theme JSON: {ex.Message}"));
            return (null, diags);
        }

        using (jdoc)
        {
            JsonElement r = jdoc.RootElement;
            string schema = r.TryGetProperty("schema", out JsonElement s) && s.ValueKind == JsonValueKind.String ? (s.GetString() ?? "") : "";
            if (!string.Equals(schema, CurrentSchema, StringComparison.Ordinal))
            {
                diags.Add(UiDiagnostic.Error(UiErrorCode.UnsupportedSchemaVersion, $"Unsupported theme schema '{schema}'."));
                return (null, diags);
            }

            var theme = new UiThemeDefinition
            {
                Id = r.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String ? (idEl.GetString() ?? "") : "",
                Version = r.TryGetProperty("version", out JsonElement vEl) && vEl.ValueKind == JsonValueKind.String ? (vEl.GetString() ?? "1.0.0") : "1.0.0",
                FallbackTheme = r.TryGetProperty("fallbackTheme", out JsonElement fb) && fb.ValueKind == JsonValueKind.String ? fb.GetString() : null,
            };

            // Accept grouped token maps (colors, fonts, fontSizes, spacing, radii) and flat tokens map.
            foreach (string section in new[] { "tokens", "colors", "fonts", "fontSizes", "spacing", "radii" })
            {
                if (!r.TryGetProperty(section, out JsonElement secEl) || secEl.ValueKind != JsonValueKind.Object) continue;
                foreach (JsonProperty p in secEl.EnumerateObject())
                {
                    if (UiPropValue.TryFromJson(p.Value, out UiPropValue? val, out string? err) && val is not null)
                        theme.Tokens[p.Name] = val;
                    else
                        diags.Add(UiDiagnostic.Error(UiErrorCode.InvalidPropertyType, $"Theme token '{p.Name}': {err}", property: p.Name));
                }
            }
            return (diags.Any(static d => d.Severity == UiDiagnosticSeverity.Error) ? null : theme, diags);
        }
    }
}

public sealed class UiThemeRegistry
{
    private readonly Dictionary<string, UiThemeDefinition> _themes = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, UiThemeDefinition> Themes => _themes;

    public void Register(UiThemeDefinition theme) => _themes[theme.Specifier] = theme;

    public bool TryGet(string specifier, out UiThemeDefinition? theme) => _themes.TryGetValue(specifier, out theme);

    public bool TryResolveToken(string? themeSpecifier, string tokenName, out UiPropValue? value)
    {
        value = null;
        if (string.IsNullOrEmpty(themeSpecifier)) return false;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string? cur = themeSpecifier;
        while (!string.IsNullOrEmpty(cur) && visited.Add(cur))
        {
            if (!_themes.TryGetValue(cur, out UiThemeDefinition? theme)) break;
            if (theme.Tokens.TryGetValue(tokenName, out value)) return true;
            cur = theme.FallbackTheme;
        }
        return false;
    }

    // Resolves $token:<Name> properties recursively on a cloned resolved UiNode tree without mutating authored source.
    public void ResolveNodeTree(UiNode node, string? themeSpecifier, List<UiDiagnostic> diagnostics, Dictionary<string, UiPropProvenance>? provenance = null)
    {
        foreach (string key in node.Props.Keys.ToList())
        {
            UiPropValue val = node.Props[key];
            if (val.Kind != UiPropKind.String) continue;
            string s = val.AsString();
            if (!s.StartsWith(UiThemeDefinition.TokenPrefix, StringComparison.Ordinal)) continue;
            string tokenName = s.Substring(UiThemeDefinition.TokenPrefix.Length);
            if (TryResolveToken(themeSpecifier, tokenName, out UiPropValue? resolved) && resolved is not null)
            {
                node.Props[key] = resolved.DeepClone();
                if (provenance is not null) provenance[$"{node.Id}.{key}"] = UiPropProvenance.Theme;
            }
            else
            {
                diagnostics.Add(UiDiagnostic.Warning(UiErrorCode.MissingThemeToken, $"Theme token '{tokenName}' not found in '{themeSpecifier ?? "(none)"}'.", nodeId: node.Id, property: key));
                node.Props[key] = FallbackForProperty(key);
            }
        }
        foreach (UiNode child in node.Children) ResolveNodeTree(child, themeSpecifier, diagnostics, provenance);
    }

    private static UiPropValue FallbackForProperty(string prop) => prop switch
    {
        "fontSize" => UiPropValue.FromDouble(16),
        "gap" or "borderWidth" => UiPropValue.FromDouble(0),
        "font" => UiPropValue.FromString("default"),
        _ when prop.Contains("Color", StringComparison.OrdinalIgnoreCase) || prop == "color" || prop == "tint" => UiPropValue.FromVec4(1, 1, 1, 1),
        _ => UiPropValue.FromString(""),
    };
}

public enum UiPropProvenance : byte
{
    Default = 0,
    Theme = 1,
    ComponentDefault = 2,
    InstanceOverride = 3,
    BreakpointOverride = 4,
    ControllerVisual = 5,
}
