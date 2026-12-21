using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Components;
using Atlantis.Ui.Core.Text;

namespace Atlantis.Ui.Cli;

internal sealed record UiProjectDiagnostic(string File, UiDiagnostic Diagnostic);

internal sealed record UiProjectCheckResult(
    bool Ok,
    string UiDir,
    int ScreenCount,
    int ComponentCount,
    int ThemeCount,
    IReadOnlyList<UiProjectDiagnostic> Diagnostics);

// Offline project UI validator and atomic atlantis.ui_package/1 packager invoked by atlantis_project (Spec 0245 R3).
internal static class UiProjectPackager
{
    private static readonly string[] RuntimeExtensions = { ".json", ".afont", ".png", ".txt" };

    public static UiProjectCheckResult CheckProject(string uiDir)
    {
        var diagnostics = new List<UiProjectDiagnostic>();
        if (!Directory.Exists(uiDir))
        {
            diagnostics.Add(new(uiDir, UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"UI directory not found: {uiDir}")));
            return new(false, uiDir, 0, 0, 0, diagnostics);
        }

        UiProjectCatalog? catalog = null;
        string catalogPath = Path.Combine(uiDir, "ui_catalog.json");
        if (File.Exists(catalogPath))
        {
            var (cat, catDiags) = UiProjectCatalog.LoadFromDirectory(uiDir);
            catalog = cat;
            foreach (UiDiagnostic d in catDiags)
                diagnostics.Add(new(RelativePath(uiDir, catalogPath), d));
        }

        UiWidgetCatalog widgetCatalog = UiWidgetCatalog.Default.CloneWithExtensions();
        UiPortCatalog? ports = null;
        if (catalog is not null)
        {
            catalog.Components.RegisterAllInto(widgetCatalog);
            ports = catalog.BuildPortCatalog();
            if (catalog.HasBakedFonts)
            {
                var covDiags = new List<UiDiagnostic>();
                UiGlyphCoverageChecker.CheckCatalog(catalog, covDiags);
                foreach (UiDiagnostic d in covDiags)
                    diagnostics.Add(new(RelativePath(uiDir, catalogPath), d));
            }
        }

        string[] screenFiles = Directory.GetFiles(uiDir, "*.ui.json", SearchOption.AllDirectories)
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (string screenFile in screenFiles)
        {
            string rel = RelativePath(uiDir, screenFile);
            string json = File.ReadAllText(screenFile, Encoding.UTF8);
            UiParseResult parsed = UiDocumentCodec.Parse(json);
            foreach (UiDiagnostic d in parsed.Diagnostics) diagnostics.Add(new(rel, d));
            if (parsed.Document is null || parsed.HasErrors) continue;

            UiDocument doc = parsed.Document;
            foreach (UiDiagnostic d in UiDocumentValidator.Validate(doc, widgetCatalog, catalog, ports))
                diagnostics.Add(new(rel, d));

            UiResolvedDocument resolved = UiComponentResolver.Resolve(
                doc, catalog?.Components, catalog?.Themes, (float)doc.Canvas.ReferenceWidth);
            CheckAssetReferences(resolved.Resolved.Root, uiDir, rel, catalog, diagnostics);
            if (catalog is { HasBakedFonts: true })
            {
                var glyphDiags = new List<UiDiagnostic>();
                UiGlyphCoverageChecker.CheckDocument(resolved.Resolved.Root, catalog.Fonts, glyphDiags);
                foreach (UiDiagnostic d in glyphDiags)
                    diagnostics.Add(new(rel, d));
            }
        }

        bool ok = !diagnostics.Any(static d => d.Diagnostic.Severity == UiDiagnosticSeverity.Error);
        return new UiProjectCheckResult(
            ok,
            uiDir,
            screenFiles.Length,
            catalog?.Components.Components.Count ?? 0,
            catalog?.Themes.Themes.Count ?? 0,
            diagnostics);
    }

    public static (bool Ok, string Json) BuildPackage(string uiDir, string outDir)
    {
        UiProjectCheckResult check = CheckProject(uiDir);
        if (!check.Ok)
            return (false, SerializeCheckResult(check));

        string fullOut = Path.GetFullPath(outDir);
        string? parent = Path.GetDirectoryName(fullOut);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        string staging = $"{fullOut}.staging.{Environment.ProcessId}.{Guid.NewGuid():N}";
        string backup = $"{fullOut}.backup.{Environment.ProcessId}.{Guid.NewGuid():N}";
        Directory.CreateDirectory(staging);

        try
        {
            var packagedFiles = new List<(string RelPath, string Sha256, long Bytes)>();
            foreach (string src in Directory.GetFiles(uiDir, "*", SearchOption.AllDirectories).OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
            {
                string fileName = Path.GetFileName(src);
                if (fileName.StartsWith(".", StringComparison.Ordinal) ||
                    fileName.Equals("ui-session.json", StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals("ui_package_manifest.json", StringComparison.OrdinalIgnoreCase))
                    continue;
                string ext = Path.GetExtension(src);
                if (!RuntimeExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    continue;

                string rel = RelativePath(uiDir, src);
                string dst = Path.Combine(staging, rel.Replace('/', Path.DirectorySeparatorChar));
                string? dstParent = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(dstParent)) Directory.CreateDirectory(dstParent);
                File.Copy(src, dst, overwrite: true);

                byte[] bytes = File.ReadAllBytes(src);
                string sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                packagedFiles.Add((rel, sha, bytes.LongLength));
            }

            string manifestPath = Path.Combine(staging, "ui_package_manifest.json");
            string manifestJson = SerializeManifest(check, packagedFiles);
            File.WriteAllText(manifestPath, manifestJson + "\n", new UTF8Encoding(false));

            // Atomic swap so build failures never corrupt a prior valid UI package.
            bool hadExisting = Directory.Exists(fullOut);
            if (hadExisting) Directory.Move(fullOut, backup);
            try
            {
                Directory.Move(staging, fullOut);
                if (hadExisting) Directory.Delete(backup, recursive: true);
            }
            catch
            {
                if (hadExisting && Directory.Exists(backup) && !Directory.Exists(fullOut))
                    Directory.Move(backup, fullOut);
                throw;
            }

            string resultJson = WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteString("schema", "atlantis.ui_package/1");
                w.WriteBoolean("ok", true);
                w.WriteString("outDir", fullOut.Replace('\\', '/'));
                w.WriteNumber("screenCount", check.ScreenCount);
                w.WriteNumber("componentCount", check.ComponentCount);
                w.WriteNumber("themeCount", check.ThemeCount);
                w.WriteNumber("fileCount", packagedFiles.Count);
                w.WriteString("manifest", Path.Combine(fullOut, "ui_package_manifest.json").Replace('\\', '/'));
                w.WritePropertyName("diagnostics");
                WriteProjectDiagnostics(w, check.Diagnostics);
                w.WriteEndObject();
            });
            return (true, resultJson);
        }
        finally
        {
            if (Directory.Exists(staging)) try { Directory.Delete(staging, recursive: true); } catch { }
            if (Directory.Exists(backup)) try { Directory.Delete(backup, recursive: true); } catch { }
        }
    }

    public static string SerializeCheckResult(UiProjectCheckResult r) => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("schema", "atlantis.ui_check/1");
        w.WriteBoolean("ok", r.Ok);
        w.WriteString("uiDir", r.UiDir.Replace('\\', '/'));
        w.WriteNumber("screenCount", r.ScreenCount);
        w.WriteNumber("componentCount", r.ComponentCount);
        w.WriteNumber("themeCount", r.ThemeCount);
        w.WritePropertyName("diagnostics");
        WriteProjectDiagnostics(w, r.Diagnostics);
        w.WriteEndObject();
    });

    private static string SerializeManifest(UiProjectCheckResult check, List<(string RelPath, string Sha256, long Bytes)> files) => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteString("schema", "atlantis.ui_package/1");
        w.WriteNumber("schemaVersion", 1);
        w.WriteString("tool", "Atlantis.Ui.Cli");
        w.WriteNumber("screenCount", check.ScreenCount);
        w.WriteNumber("componentCount", check.ComponentCount);
        w.WriteNumber("themeCount", check.ThemeCount);
        w.WritePropertyName("files");
        w.WriteStartArray();
        foreach (var f in files)
        {
            w.WriteStartObject();
            w.WriteString("path", f.RelPath);
            w.WriteString("sha256", f.Sha256);
            w.WriteNumber("bytes", f.Bytes);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    });

    private static void CheckAssetReferences(UiNode node, string uiDir, string relFile, UiProjectCatalog? catalog, List<UiProjectDiagnostic> diagnostics)
    {
        if (string.Equals(node.Type, "Image", StringComparison.Ordinal) &&
            node.Props.TryGetValue("source", out UiPropValue? srcProp) && srcProp.Kind == UiPropKind.String)
        {
            string src = srcProp.AsString();
            if (!string.IsNullOrWhiteSpace(src) && !ResolveAssetExists(uiDir, src))
                diagnostics.Add(new(relFile, UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"Missing image asset '{src}'.", nodeId: node.Id, property: "source")));
        }

        if (node.Props.TryGetValue("font", out UiPropValue? fontProp) && fontProp.Kind == UiPropKind.String)
        {
            string font = fontProp.AsString();
            bool isCatalogFont = catalog is not null && string.Equals(catalog.Fonts.Resolve(font).Name, font, StringComparison.Ordinal);
            if (!string.IsNullOrWhiteSpace(font) &&
                !string.Equals(font, "default", StringComparison.OrdinalIgnoreCase) &&
                !font.StartsWith("$token:", StringComparison.Ordinal) &&
                !isCatalogFont &&
                !ResolveAssetExists(uiDir, font))
                diagnostics.Add(new(relFile, UiDiagnostic.Error(UiErrorCode.InvalidDocument, $"Missing font asset '{font}'.", nodeId: node.Id, property: "font")));
        }

        foreach (UiNode child in node.Children) CheckAssetReferences(child, uiDir, relFile, catalog, diagnostics);
        foreach (var slot in node.Slots.Values)
            foreach (UiNode child in slot) CheckAssetReferences(child, uiDir, relFile, catalog, diagnostics);
    }

    private static bool ResolveAssetExists(string uiDir, string relOrPath)
    {
        if (File.Exists(Path.Combine(uiDir, relOrPath))) return true;
        string? parent = Path.GetDirectoryName(Path.GetFullPath(uiDir));
        return parent is not null && File.Exists(Path.Combine(parent, relOrPath));
    }

    private static string RelativePath(string baseDir, string fullPath) =>
        Path.GetRelativePath(baseDir, fullPath).Replace('\\', '/');

    private static void WriteProjectDiagnostics(Utf8JsonWriter w, IReadOnlyList<UiProjectDiagnostic> list)
    {
        w.WriteStartArray();
        foreach (UiProjectDiagnostic item in list)
        {
            UiDiagnostic d = item.Diagnostic;
            w.WriteStartObject();
            w.WriteString("file", item.File);
            w.WriteString("code", d.Code.ToString());
            w.WriteString("severity", d.Severity.ToString().ToLowerInvariant());
            w.WriteString("message", d.Message);
            if (d.NodeId is not null) w.WriteString("nodeId", d.NodeId);
            if (d.PartId is not null) w.WriteString("partId", d.PartId);
            if (d.Property is not null) w.WriteString("property", d.Property);
            if (d.Slot is not null) w.WriteString("slot", d.Slot);
            if (d.Suggestion is not null) w.WriteString("suggestion", d.Suggestion);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private static string WriteJson(Action<Utf8JsonWriter> write)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) write(w);
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
