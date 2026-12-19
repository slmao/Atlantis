using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Model;

// Parsed atlantis.project.json v1 manifest and tool path resolution for --project mode (Spec 0210 R1).
public sealed record StandaloneGameplayConfig(string LauncherProject, string LogicProject, string LogicAssembly);

public sealed record StandaloneProjectManifest(
    string ProjectRoot,
    string ManifestPath,
    int SchemaVersion,
    string Name,
    string EngineVersion,
    string EntryScene,
    AssetGuid EntrySceneGuid,
    string AssetsRoot,
    string CatalogSource,
    string CookedDir,
    StandaloneGameplayConfig? Gameplay)
{
    public const int CurrentSchemaVersion = 1;
    public const string ManifestFileName = "atlantis.project.json";

    public string AssetsRootPath => ResolveProjectRelative(ProjectRoot, AssetsRoot);
    public string CatalogSourcePath => ResolveProjectRelative(ProjectRoot, CatalogSource);
    public string CookedDirPath => ResolveProjectRelative(ProjectRoot, CookedDir);
    public string CookedCatalogPath => Path.GetFullPath(Path.Combine(CookedDirPath, "asset_catalog.txt"));
    public string EntryScenePath => ResolveProjectRelative(ProjectRoot, EntryScene);

    public string ResolveSceneComponentsPath(AssetGuid sceneGuid) =>
        Path.GetFullPath(Path.Combine(ProjectRoot, "gameplay", "scenes", $"{sceneGuid.ToString().ToLowerInvariant()}.components.json"));

    // Maps an open scene source path back to its project AssetGuid via assets/asset_catalog.txt (Spec 0222 R1).
    public AssetGuid TryResolveSceneGuidForSource(string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath)) return EntrySceneGuid;
        string targetFull;
        try { targetFull = Path.GetFullPath(sourcePath); }
        catch (Exception) { return EntrySceneGuid; }

        if (string.Equals(targetFull, EntryScenePath, StringComparison.OrdinalIgnoreCase))
            return EntrySceneGuid;

        if (File.Exists(CatalogSourcePath))
        {
            try
            {
                foreach (string rawLine in File.ReadLines(CatalogSourcePath))
                {
                    string line = rawLine.Trim();
                    if (!line.StartsWith("asset:", StringComparison.Ordinal)) continue;
                    string? guidToken = null;
                    string? typeToken = null;
                    string? rootToken = null;
                    string? pathToken = null;
                    foreach (string tok in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (tok.StartsWith("guid=", StringComparison.Ordinal)) guidToken = tok[5..];
                        else if (tok.StartsWith("type=", StringComparison.Ordinal)) typeToken = tok[5..];
                        else if (tok.StartsWith("root=", StringComparison.Ordinal)) rootToken = tok[5..];
                        else if (tok.StartsWith("path=", StringComparison.Ordinal)) pathToken = tok[5..];
                    }
                    if (!string.Equals(typeToken, "scene", StringComparison.Ordinal) ||
                        string.IsNullOrWhiteSpace(guidToken) || string.IsNullOrWhiteSpace(pathToken) ||
                        !IsSafeRelativePath(pathToken) ||
                        (!string.IsNullOrWhiteSpace(rootToken) && !IsSafeRelativePath(rootToken)))
                        continue;

                    string combined = string.IsNullOrWhiteSpace(rootToken)
                        ? ResolveProjectRelative(ProjectRoot, pathToken)
                        : ResolveProjectRelative(ProjectRoot, rootToken + "/" + pathToken);
                    if (string.Equals(combined, targetFull, StringComparison.OrdinalIgnoreCase) &&
                        AssetGuid.TryParse(guidToken, out AssetGuid resolved) && !resolved.IsNil)
                    {
                        return resolved;
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return EntrySceneGuid;
    }

    // Locates the newest built GameLogic DLL across Debug/Release outputs without loading it.
    public string? ResolveGameplayLogicAssemblyPath()
    {
        if (Gameplay is null || string.IsNullOrWhiteSpace(Gameplay.LogicAssembly)) return null;
        string dllName = Gameplay.LogicAssembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? Gameplay.LogicAssembly : Gameplay.LogicAssembly + ".dll";
        string? logicDir = !string.IsNullOrWhiteSpace(Gameplay.LogicProject)
            ? Path.GetDirectoryName(ResolveProjectRelative(ProjectRoot, Gameplay.LogicProject)) : null;
        string? launcherDir = !string.IsNullOrWhiteSpace(Gameplay.LauncherProject)
            ? Path.GetDirectoryName(ResolveProjectRelative(ProjectRoot, Gameplay.LauncherProject)) : null;

        string[] roots = new[] { logicDir, launcherDir }
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string[] configs = ["Debug", "Release"];

        string? newest = null;
        DateTime newestUtc = DateTime.MinValue;
        string? fallback = null;
        foreach (string root in roots)
        {
            foreach (string cfg in configs)
            {
                string candidate = Path.GetFullPath(Path.Combine(root, "bin", cfg, "net10.0", dllName));
                fallback ??= candidate;
                if (!File.Exists(candidate)) continue;
                DateTime ts = File.GetLastWriteTimeUtc(candidate);
                if (newest is null || ts > newestUtc)
                {
                    newest = candidate;
                    newestUtc = ts;
                }
            }
        }
        return newest ?? fallback;
    }

    public static bool TryLoad(string projectPathOrManifest, out StandaloneProjectManifest? manifest, out string? error)
    {
        manifest = null;
        error = null;
        if (string.IsNullOrWhiteSpace(projectPathOrManifest))
        {
            error = "--project requires a directory or atlantis.project.json path";
            return false;
        }
        string fullInput;
        try { fullInput = Path.GetFullPath(projectPathOrManifest); }
        catch (Exception e) { error = "invalid --project path: " + e.Message; return false; }

        string manifestPath = Directory.Exists(fullInput)
            ? Path.Combine(fullInput, ManifestFileName)
            : fullInput;
        if (!File.Exists(manifestPath))
        {
            error = "project manifest not found: " + manifestPath;
            return false;
        }
        string projectRoot = Path.GetFullPath(Path.GetDirectoryName(manifestPath)!);
        string json;
        try { json = File.ReadAllText(manifestPath); }
        catch (Exception e) { error = "failed to read project manifest: " + e.Message; return false; }

        return TryParse(json, projectRoot, manifestPath, out manifest, out error);
    }

    public static bool TryParse(
        string jsonText,
        string projectRoot,
        string manifestPath,
        out StandaloneProjectManifest? manifest,
        out string? error)
    {
        manifest = null;
        error = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(jsonText);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "project manifest root must be a JSON object";
                return false;
            }
            if (!root.TryGetProperty("schemaVersion", out JsonElement verEl) || verEl.ValueKind != JsonValueKind.Number ||
                !verEl.TryGetInt32(out int schemaVersion) || schemaVersion != CurrentSchemaVersion)
            {
                error = $"unsupported project manifest schemaVersion (expected {CurrentSchemaVersion})";
                return false;
            }
            if (!TryReadRequiredString(root, "name", out string name, out error) ||
                !TryReadRequiredString(root, "engineVersion", out string engineVersion, out error) ||
                !TryReadSafeRelative(root, "entryScene", out string entryScene, out error) ||
                !TryReadRequiredString(root, "entrySceneGuid", out string guidText, out error) ||
                !TryReadSafeRelative(root, "assetsRoot", out string assetsRoot, out error) ||
                !TryReadSafeRelative(root, "catalogSource", out string catalogSource, out error) ||
                !TryReadSafeRelative(root, "cookedDir", out string cookedDir, out error))
            {
                return false;
            }
            if (!AssetGuid.TryParse(guidText, out AssetGuid entrySceneGuid) || entrySceneGuid.IsNil)
            {
                error = "entrySceneGuid must be a non-nil canonical GUID";
                return false;
            }

            StandaloneGameplayConfig? gameplay = null;
            if (root.TryGetProperty("gameplay", out JsonElement gpEl) && gpEl.ValueKind == JsonValueKind.Object)
            {
                string launcher = gpEl.TryGetProperty("launcherProject", out JsonElement lEl) && lEl.ValueKind == JsonValueKind.String
                    ? lEl.GetString() ?? "" : "";
                string logic = gpEl.TryGetProperty("logicProject", out JsonElement gEl) && gEl.ValueKind == JsonValueKind.String
                    ? gEl.GetString() ?? "" : "";
                string assembly = gpEl.TryGetProperty("logicAssembly", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String
                    ? aEl.GetString() ?? "" : "";
                if ((!string.IsNullOrEmpty(launcher) && !IsSafeRelativePath(launcher)) ||
                    (!string.IsNullOrEmpty(logic) && !IsSafeRelativePath(logic)))
                {
                    error = "gameplay project paths must be safe relative paths";
                    return false;
                }
                gameplay = new StandaloneGameplayConfig(launcher, logic, assembly);
            }

            manifest = new StandaloneProjectManifest(
                Path.GetFullPath(projectRoot),
                Path.GetFullPath(manifestPath),
                schemaVersion,
                name,
                engineVersion,
                entryScene,
                entrySceneGuid,
                assetsRoot,
                catalogSource,
                cookedDir,
                gameplay);
            return true;
        }
        catch (JsonException e)
        {
            error = "malformed atlantis.project.json: " + e.Message;
            return false;
        }
    }

    public static bool IsSafeRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) || path.Contains(':')) return false;
        string normalized = path.Replace('\\', '/');
        if (normalized.StartsWith("/", StringComparison.Ordinal)) return false;
        foreach (string seg in normalized.Split('/'))
        {
            if (seg == "..") return false;
        }
        return true;
    }

    // Resolves sibling atlantis_runtime.exe and atlantis_project.exe from explicit args, staged SDK, or dev build trees.
    public static (string? RuntimePath, string? ProjectCliPath) ResolveSiblingTools(
        string? explicitRuntime,
        string? envRuntime,
        string? explicitProjectCli,
        string? processPath)
    {
        string? editorDir = !string.IsNullOrWhiteSpace(processPath) ? Path.GetDirectoryName(Path.GetFullPath(processPath)) : null;

        string? runtime = !string.IsNullOrWhiteSpace(explicitRuntime) ? Path.GetFullPath(explicitRuntime)
            : !string.IsNullOrWhiteSpace(envRuntime) ? Path.GetFullPath(envRuntime)
            : FirstExisting(
                editorDir is null ? null : Path.Combine(editorDir, "..", "bin", "atlantis_runtime.exe"),
                editorDir is null ? null : Path.Combine(editorDir, "atlantis_runtime.exe"));

        string? runtimeDir = runtime is null ? null : Path.GetDirectoryName(runtime);
        string? runtimeCfg = runtimeDir is null ? null : Path.GetFileName(runtimeDir);
        string? projectCli = !string.IsNullOrWhiteSpace(explicitProjectCli) ? Path.GetFullPath(explicitProjectCli)
            : FirstExisting(
                editorDir is null ? null : Path.Combine(editorDir, "..", "bin", "atlantis_project.exe"),
                runtimeDir is null ? null : Path.Combine(runtimeDir, "atlantis_project.exe"),
                runtimeDir is null || string.IsNullOrEmpty(runtimeCfg)
                    ? null : Path.Combine(runtimeDir, "..", "..", "tools", "project_cli", runtimeCfg, "atlantis_project.exe"),
                editorDir is null ? null : Path.Combine(editorDir, "atlantis_project.exe"));

        return (runtime, projectCli);
    }

    private static string ResolveProjectRelative(string projectRoot, string relativePath) =>
        Path.GetFullPath(Path.Combine(projectRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));

    private static string? FirstExisting(params string?[] candidates)
    {
        foreach (string? c in candidates)
        {
            if (string.IsNullOrWhiteSpace(c)) continue;
            string full = Path.GetFullPath(c);
            if (File.Exists(full)) return full;
        }
        return null;
    }

    private static bool TryReadRequiredString(JsonElement root, string key, out string value, out string? error)
    {
        value = "";
        error = null;
        if (!root.TryGetProperty(key, out JsonElement el) || el.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(el.GetString()))
        {
            error = $"missing or empty project manifest field '{key}'";
            return false;
        }
        value = el.GetString()!.Trim();
        return true;
    }

    private static bool TryReadSafeRelative(JsonElement root, string key, out string value, out string? error)
    {
        if (!TryReadRequiredString(root, key, out value, out error)) return false;
        if (!IsSafeRelativePath(value))
        {
            error = $"project manifest field '{key}' must be a safe relative path";
            return false;
        }
        return true;
    }
}
