using System;
using System.Collections.Generic;
using System.Text;
using Atlantis.Ui.Core.Bindings;

namespace Atlantis.Ui.Core.Text;

// Static build-time glyph coverage verifier reporting exact missing codepoints across screens, locales, and sample ports (Spec 0272 R5).
public static class UiGlyphCoverageChecker
{
    private static readonly string[] TextPropNames = { "text", "label", "title", "placeholder" };

    public static void CheckDocument(
        UiNode resolvedRoot,
        UiFontRegistry fonts,
        List<UiDiagnostic> diagnostics,
        UiDiagnosticSeverity severity = UiDiagnosticSeverity.Error)
    {
        if (resolvedRoot is null || fonts is null || diagnostics is null) return;
        CheckNodeRecursive(resolvedRoot, fonts, diagnostics, severity);
    }

    public static void CheckCatalog(
        UiProjectCatalog catalog,
        List<UiDiagnostic> diagnostics,
        UiDiagnosticSeverity severity = UiDiagnosticSeverity.Error)
    {
        if (catalog is null || diagnostics is null) return;
        UiFontAsset primary = catalog.Fonts.DefaultFont;

        foreach (var localeEntry in catalog.Localization)
        {
            foreach (var kv in localeEntry.Value)
                CheckText(kv.Value, catalog.Fonts, primary, nodeId: $"localization.{localeEntry.Key}", property: kv.Key, diagnostics, severity);
        }

        foreach (var port in catalog.DataPorts.Values)
        {
            if (port.Kind is UiPropKind.String or UiPropKind.StringList && !string.IsNullOrEmpty(port.SampleValue))
                CheckText(port.SampleValue, catalog.Fonts, primary, nodeId: "dataPorts", property: port.Name, diagnostics, severity);
        }
    }

    public static void CheckText(
        string? text,
        UiFontRegistry fonts,
        UiFontAsset primaryFont,
        string? nodeId,
        string? property,
        List<UiDiagnostic> diagnostics,
        UiDiagnosticSeverity severity = UiDiagnosticSeverity.Error)
    {
        if (string.IsNullOrEmpty(text)) return;
        HashSet<int>? seenMissing = null;
        foreach (Rune r in text.EnumerateRunes())
        {
            int cp = r.Value;
            if (cp == '\r' || cp == '\n' || cp == '\t') continue;
            var (_, _, isMissing) = fonts.ResolveGlyph(primaryFont, cp);
            if (!isMissing) continue;
            seenMissing ??= new HashSet<int>();
            if (!seenMissing.Add(cp)) continue;
            string msg = $"Missing glyph U+{cp:X4} ('{r}') in font '{primaryFont.Name}'.";
            diagnostics.Add(severity == UiDiagnosticSeverity.Error
                ? UiDiagnostic.Error(UiErrorCode.MissingGlyph, msg, nodeId: nodeId, property: property, suggestion: "Re-bake the project .afont atlas with this character included.")
                : UiDiagnostic.Warning(UiErrorCode.MissingGlyph, msg, nodeId: nodeId, property: property, suggestion: "Re-bake the project .afont atlas with this character included."));
        }
    }

    private static void CheckNodeRecursive(
        UiNode node,
        UiFontRegistry fonts,
        List<UiDiagnostic> diagnostics,
        UiDiagnosticSeverity severity)
    {
        string fontName = node.Props.TryGetValue("font", out UiPropValue? fp) && fp.Kind == UiPropKind.String && !string.IsNullOrWhiteSpace(fp.AsString())
            ? fp.AsString()
            : "default";
        UiFontAsset font = fonts.Resolve(fontName);

        for (int i = 0; i < TextPropNames.Length; ++i)
        {
            string prop = TextPropNames[i];
            if (node.Props.TryGetValue(prop, out UiPropValue? tv) && tv.Kind == UiPropKind.String)
            {
                string val = tv.AsString();
                if (!string.IsNullOrEmpty(val) && !val.StartsWith("$param:", StringComparison.Ordinal) && !val.StartsWith("$token:", StringComparison.Ordinal))
                    CheckText(val, fonts, font, node.Id, prop, diagnostics, severity);
            }
        }

        for (int i = 0; i < node.Children.Count; ++i)
            CheckNodeRecursive(node.Children[i], fonts, diagnostics, severity);
    }
}
