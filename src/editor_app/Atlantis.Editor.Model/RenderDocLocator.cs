// Spec 0192 R3 / ADR-0233 D3 (Plan 0192 M3): UI-free Windows RenderDoc
// discovery, capture path prefix sanitization, capture title formatting, and
// error messages. OS registry enumeration is injected by Atlantis.Editor so
// Atlantis.Editor.Model stays plain .NET 10 with zero native interop or NuGet.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Remote;

namespace Atlantis.Editor.Model;

public sealed record RenderDocDiscovery(string? UiExecutablePath, string? LayerManifestPath)
{
    public bool HasUiExecutable => !string.IsNullOrWhiteSpace(UiExecutablePath);
    public bool IsLayerRegistered => !string.IsNullOrWhiteSpace(LayerManifestPath);
    public bool IsInstalled => HasUiExecutable || IsLayerRegistered;
}

public static class RenderDocLocator
{
    public const string DefaultWindowsInstallDirectory = @"C:\Program Files\RenderDoc";
    public const string DownloadUrl = "https://renderdoc.org/";

    /// <summary>
    /// Discovers RenderDoc's UI executable (<c>qrenderdoc.exe</c>) and Vulkan implicit capture layer
    /// (<c>renderdoc.json</c>) in deterministic priority order:
    /// 1. <c>ATLANTIS_RENDERDOC_UI</c> / <c>RENDERDOC_UI</c> environment override;
    /// 2. Windows Vulkan <c>ImplicitLayers</c> registry entry ending in <c>renderdoc.json</c> (and sibling <c>qrenderdoc.exe</c>);
    /// 3. Standard install path (<c>C:\Program Files\RenderDoc</c>);
    /// 4. <c>PATH</c> lookup for <c>qrenderdoc.exe</c>.
    /// </summary>
    public static RenderDocDiscovery Discover(
        Func<string, string?> getEnv,
        Func<string, bool> fileExists,
        IEnumerable<string> implicitLayerJsonPaths,
        string? defaultInstallDirectory = DefaultWindowsInstallDirectory)
    {
        ArgumentNullException.ThrowIfNull(getEnv);
        ArgumentNullException.ThrowIfNull(fileExists);
        ArgumentNullException.ThrowIfNull(implicitLayerJsonPaths);

        string? layerPath = null;
        string? layerSiblingUi = null;
        foreach (string raw in implicitLayerJsonPaths)
        {
            string? candidate = CleanPath(raw);
            if (candidate is null || !EndsWithFileName(candidate, "renderdoc.json") || !fileExists(candidate))
                continue;
            layerPath ??= candidate;
            string? dir = Path.GetDirectoryName(candidate);
            if (!string.IsNullOrEmpty(dir))
            {
                string sibling = Path.Combine(dir, "qrenderdoc.exe");
                if (fileExists(sibling))
                {
                    layerSiblingUi ??= sibling;
                }
            }
        }

        if (layerPath is null && !string.IsNullOrWhiteSpace(defaultInstallDirectory))
        {
            string defaultLayer = Path.Combine(defaultInstallDirectory, "renderdoc.json");
            if (fileExists(defaultLayer)) layerPath = defaultLayer;
        }

        string? uiPath = ResolveEnvOverride(getEnv("ATLANTIS_RENDERDOC_UI"), fileExists)
            ?? ResolveEnvOverride(getEnv("RENDERDOC_UI"), fileExists)
            ?? layerSiblingUi;

        if (uiPath is null && !string.IsNullOrWhiteSpace(defaultInstallDirectory))
        {
            string defaultUi = Path.Combine(defaultInstallDirectory, "qrenderdoc.exe");
            if (fileExists(defaultUi)) uiPath = defaultUi;
        }

        uiPath ??= SearchPath(getEnv("PATH"), "qrenderdoc.exe", fileExists);
        return new RenderDocDiscovery(uiPath, layerPath);
    }

    public static string SanitizeSceneName(string? sceneName)
    {
        if (string.IsNullOrWhiteSpace(sceneName)) return "scene";
        var sb = new StringBuilder(Math.Min(sceneName.Length, 48));
        bool lastUnderscore = false;
        foreach (char ch in sceneName.Trim())
        {
            if (sb.Length >= 48) break;
            if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '-')
            {
                sb.Append(ch);
                lastUnderscore = false;
            }
            else if (!lastUnderscore && sb.Length > 0)
            {
                sb.Append('_');
                lastUnderscore = true;
            }
        }
        string cleaned = sb.ToString().Trim('_');
        return cleaned.Length == 0 ? "scene" : cleaned;
    }

    public static string DefaultCaptureDirectory(string tempRoot) =>
        Path.Combine(tempRoot, "atlantis_editor", "renderdoc");

    public static string BuildCapturePrefix(string rootDirectory, string? sceneName, DateTimeOffset timestamp)
    {
        string sanitized = SanitizeSceneName(sceneName);
        string stamp = timestamp.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        return Path.Combine(rootDirectory, sanitized + "_" + stamp);
    }

    public static string BuildCaptureTitle(string? sceneName, string? renderPath)
    {
        string name = string.IsNullOrWhiteSpace(sceneName) ? "Scene" : sceneName.Trim();
        return string.IsNullOrWhiteSpace(renderPath)
            ? $"Atlantis · {name}"
            : $"Atlantis · {name} ({renderPath.Trim()})";
    }

    public static string FormatCaptureError(RenderDocCaptureError error) => error switch
    {
        RenderDocCaptureError.Unsupported => "This Runtime does not support RenderDoc capture.",
        RenderDocCaptureError.NotAttached => "RenderDoc is not attached to the current Runtime.",
        RenderDocCaptureError.Busy => "A RenderDoc capture is already in progress.",
        RenderDocCaptureError.InvalidRequest => "The RenderDoc capture request was invalid.",
        RenderDocCaptureError.NotRendering => "The viewport is not currently rendering a frame.",
        RenderDocCaptureError.CaptureFailed => "RenderDoc could not capture the frame.",
        RenderDocCaptureError.Stopped => "The Runtime stopped before the RenderDoc capture completed.",
        _ => "RenderDoc capture failed: " + error,
    };

    private static string? ResolveEnvOverride(string? value, Func<string, bool> fileExists)
    {
        string? cleaned = CleanPath(value);
        return cleaned is not null && fileExists(cleaned) ? cleaned : null;
    }

    private static string? SearchPath(string? pathEnv, string executableName, Func<string, bool> fileExists)
    {
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;
        foreach (string segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string? dir = CleanPath(segment);
            if (dir is null) continue;
            string candidate = Path.Combine(dir, executableName);
            if (fileExists(candidate)) return candidate;
        }
        return null;
    }

    private static string? CleanPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
            trimmed = trimmed[1..^1].Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static bool EndsWithFileName(string path, string fileName)
    {
        if (path.Length < fileName.Length) return false;
        if (!path.EndsWith(fileName, StringComparison.OrdinalIgnoreCase)) return false;
        if (path.Length == fileName.Length) return true;
        char sep = path[path.Length - fileName.Length - 1];
        return sep == '\\' || sep == '/';
    }
}
