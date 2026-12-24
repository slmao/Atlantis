using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Atlantis.Animation.Authoring;

public sealed record AnimIndexedFile<T>(string Path, T Document, bool IsLegacyExtension = false);

public sealed class AnimationProjectIndexOptions
{
    public IReadOnlyList<AnimationClipMetadataDocument>? UnsavedClipOverlays { get; init; }
    public IReadOnlyList<AnimationControllerDocument>? UnsavedControllerOverlays { get; init; }
    public bool TolerateMalformedFiles { get; init; }
}

public sealed class AnimationProjectSnapshot
{
    public required string ProjectRoot { get; init; }
    public string? ManifestPath { get; init; }
    public string? AssetsRoot { get; init; }
    public string? CookedDir { get; init; }
    public IReadOnlyList<AnimIndexedFile<AnimationControllerDocument>> Controllers { get; init; } = Array.Empty<AnimIndexedFile<AnimationControllerDocument>>();
    public IReadOnlyList<AnimIndexedFile<AnimationLibraryDocument>> Libraries { get; init; } = Array.Empty<AnimIndexedFile<AnimationLibraryDocument>>();
    public IReadOnlyList<AnimIndexedFile<AnimatorOverrideMapDocument>> Overrides { get; init; } = Array.Empty<AnimIndexedFile<AnimatorOverrideMapDocument>>();
    public IReadOnlyList<AnimIndexedFile<AnimatorBindingDocument>> Bindings { get; init; } = Array.Empty<AnimIndexedFile<AnimatorBindingDocument>>();
    public IReadOnlyList<AnimIndexedFile<AnimationClipMetadataDocument>> ClipMetadata { get; init; } = Array.Empty<AnimIndexedFile<AnimationClipMetadataDocument>>();
    public IReadOnlyList<string> AanimFiles { get; init; } = Array.Empty<string>();
    public IReadOnlyList<AnimDiagnostic> Errors { get; init; } = Array.Empty<AnimDiagnostic>();
    public IReadOnlyList<AnimDiagnostic> Warnings { get; init; } = Array.Empty<AnimDiagnostic>();
    public bool HasBlockingErrors => Errors.Count > 0;

    public List<AnimationControllerDocument> ControllerDocuments => Controllers.Select(static c => c.Document).ToList();
    public List<AnimationLibraryDocument> LibraryDocuments => Libraries.Select(static l => l.Document).ToList();
    public List<AnimatorOverrideMapDocument> OverrideDocuments => Overrides.Select(static o => o.Document).ToList();
    public List<AnimatorBindingDocument> BindingDocuments => Bindings.Select(static b => b.Document).ToList();
    public List<AnimationClipMetadataDocument> ClipMetadataDocuments => ClipMetadata.Select(static m => m.Document).ToList();
}

// Single shared project snapshot resolver for Studio, CLI, BatchVerifier, and MCP (Spec 0300 / ADR 0335).
public static class AnimationProjectIndex
{
    public const string CanonicalClipMetaSuffix = ".clipmeta.json";
    public const string LegacyClipMetaSuffix = ".animclip.json";

    private static readonly HashSet<string> ExcludedDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "build", ".git", ".vs", "node_modules", ".atlantis",
    };

    public static bool IsClipMetadataFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        return fileName.EndsWith(CanonicalClipMetaSuffix, StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(LegacyClipMetaSuffix, StringComparison.OrdinalIgnoreCase);
    }

    public static string ClipIdentityKey(string? sourceGuid, string? clipId)
    {
        string cid = clipId?.Trim() ?? string.Empty;
        string src = sourceGuid?.Trim() ?? string.Empty;
        return src.Length > 0 ? $"{src}|{cid}" : cid;
    }

    public static AnimationProjectSnapshot Load(string rootPath, AnimationProjectIndexOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
            throw new DirectoryNotFoundException("Animation project root path is empty.");

        string fullInput = Path.GetFullPath(rootPath);
        string projectRoot = File.Exists(fullInput) ? (Path.GetDirectoryName(fullInput) ?? fullInput) : fullInput;
        if (!Directory.Exists(projectRoot))
            throw new DirectoryNotFoundException($"Animation directory not found: {projectRoot}");

        var errors = new List<AnimDiagnostic>();
        var warnings = new List<AnimDiagnostic>();

        // Read optional atlantis.project.json manifest to resolve assetsRoot and cookedDir cleanly.
        string? manifestPath = null;
        string? assetsRoot = null;
        string? cookedDir = null;
        string candidateManifest = Path.Combine(projectRoot, "atlantis.project.json");
        if (File.Exists(candidateManifest))
        {
            manifestPath = candidateManifest;
            TryReadProjectManifest(candidateManifest, projectRoot, out assetsRoot, out cookedDir, warnings);
        }

        // Collect JSON & .aanim files from authored root(s) + explicitly declared cookedDir.
        var jsonFiles = new List<string>();
        var aanimFiles = new List<string>();
        var seenPaths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        void CollectTree(string scanRoot, bool cookedImportsOnly)
        {
            if (string.IsNullOrWhiteSpace(scanRoot) || !Directory.Exists(scanRoot)) return;
            var stack = new Stack<string>();
            stack.Push(Path.GetFullPath(scanRoot));
            while (stack.Count > 0)
            {
                string dir = stack.Pop();
                bool isScanRoot = string.Equals(dir, Path.GetFullPath(scanRoot), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

                // Skip previously emitted runtime animation packages so stale build outputs never pollute authoring inputs.
                if (!isScanRoot && IsEmittedPackageDirectory(dir)) continue;

                string[] files;
                try { files = Directory.GetFiles(dir); } catch { continue; }
                foreach (string f in files)
                {
                    string full = Path.GetFullPath(f);
                    if (!seenPaths.Add(full)) continue;
                    string name = Path.GetFileName(full);
                    if (name.EndsWith(".aanim", StringComparison.OrdinalIgnoreCase))
                    {
                        aanimFiles.Add(full);
                    }
                    else if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!cookedImportsOnly || name.EndsWith(".animlib.json", StringComparison.OrdinalIgnoreCase))
                            jsonFiles.Add(full);
                    }
                }

                string[] subdirs;
                try { subdirs = Directory.GetDirectories(dir); } catch { continue; }
                foreach (string sub in subdirs)
                {
                    string name = Path.GetFileName(sub);
                    if (ExcludedDirNames.Contains(name)) continue;
                    stack.Push(sub);
                }
            }
        }

        CollectTree(projectRoot, cookedImportsOnly: false);
        if (!string.IsNullOrWhiteSpace(assetsRoot) && !IsPathUnder(assetsRoot, projectRoot))
            CollectTree(assetsRoot, cookedImportsOnly: false);
        if (!string.IsNullOrWhiteSpace(cookedDir))
            CollectTree(cookedDir, cookedImportsOnly: true);

        jsonFiles.Sort(StringComparer.OrdinalIgnoreCase);
        aanimFiles.Sort(StringComparer.OrdinalIgnoreCase);

        var controllers = new List<AnimIndexedFile<AnimationControllerDocument>>();
        var libraries = new List<AnimIndexedFile<AnimationLibraryDocument>>();
        var overrides = new List<AnimIndexedFile<AnimatorOverrideMapDocument>>();
        var bindings = new List<AnimIndexedFile<AnimatorBindingDocument>>();
        var rawClipMeta = new List<AnimIndexedFile<AnimationClipMetadataDocument>>();

        bool tolerate = options?.TolerateMalformedFiles == true;
        foreach (string file in jsonFiles)
        {
            string name = Path.GetFileName(file);
            try
            {
                if (name.EndsWith(".animcontroller.json", StringComparison.OrdinalIgnoreCase))
                    controllers.Add(new AnimIndexedFile<AnimationControllerDocument>(file, AnimationControllerDocument.Deserialize(File.ReadAllText(file, Encoding.UTF8))));
                else if (name.EndsWith(".animlib.json", StringComparison.OrdinalIgnoreCase))
                    libraries.Add(new AnimIndexedFile<AnimationLibraryDocument>(file, AnimationLibraryDocument.Deserialize(File.ReadAllText(file, Encoding.UTF8))));
                else if (name.EndsWith(".animoverride.json", StringComparison.OrdinalIgnoreCase))
                    overrides.Add(new AnimIndexedFile<AnimatorOverrideMapDocument>(file, AnimatorOverrideMapDocument.Deserialize(File.ReadAllText(file, Encoding.UTF8))));
                else if (name.EndsWith(".animbinding.json", StringComparison.OrdinalIgnoreCase))
                    bindings.Add(new AnimIndexedFile<AnimatorBindingDocument>(file, AnimatorBindingDocument.Deserialize(File.ReadAllText(file, Encoding.UTF8))));
                else if (name.EndsWith(CanonicalClipMetaSuffix, StringComparison.OrdinalIgnoreCase))
                    rawClipMeta.Add(new AnimIndexedFile<AnimationClipMetadataDocument>(file, AnimationClipMetadataDocument.Deserialize(File.ReadAllText(file, Encoding.UTF8)), IsLegacyExtension: false));
                else if (name.EndsWith(LegacyClipMetaSuffix, StringComparison.OrdinalIgnoreCase))
                    rawClipMeta.Add(new AnimIndexedFile<AnimationClipMetadataDocument>(file, AnimationClipMetadataDocument.Deserialize(File.ReadAllText(file, Encoding.UTF8)), IsLegacyExtension: true));
            }
            catch (Exception ex)
            {
                var diag = new AnimDiagnostic(AnimErrorCode.ValidationFailed, file, "file",
                    Message: $"Failed to parse animation file '{file}': {ex.Message}");
                if (tolerate) warnings.Add(diag);
                else errors.Add(diag);
            }
        }

        // Resolve canonical .clipmeta.json vs legacy .animclip.json without mutating disk (ADR 0335 D2).
        var resolvedClipMeta = ResolveClipMetadataEntries(rawClipMeta, errors, warnings);

        // Apply optional in-memory unsaved overlays (e.g., Studio applied clip edits before disk save).
        if (options?.UnsavedClipOverlays is { Count: > 0 } clipOverlays)
        {
            foreach (AnimationClipMetadataDocument overlay in clipOverlays)
            {
                string key = ClipIdentityKey(overlay.SourceGuid, overlay.ClipId);
                int idx = resolvedClipMeta.FindIndex(e => string.Equals(ClipIdentityKey(e.Document.SourceGuid, e.Document.ClipId), key, StringComparison.Ordinal));
                if (idx >= 0) resolvedClipMeta[idx] = resolvedClipMeta[idx] with { Document = overlay.Clone() };
                else resolvedClipMeta.Add(new AnimIndexedFile<AnimationClipMetadataDocument>(string.Empty, overlay.Clone()));
            }
        }
        if (options?.UnsavedControllerOverlays is { Count: > 0 } ctrlOverlays)
        {
            foreach (AnimationControllerDocument overlay in ctrlOverlays)
            {
                int idx = controllers.FindIndex(e => string.Equals(e.Document.DocumentId, overlay.DocumentId, StringComparison.Ordinal));
                if (idx >= 0) controllers[idx] = controllers[idx] with { Document = overlay.Clone() };
                else controllers.Add(new AnimIndexedFile<AnimationControllerDocument>(string.Empty, overlay.Clone()));
            }
        }

        return new AnimationProjectSnapshot
        {
            ProjectRoot = projectRoot,
            ManifestPath = manifestPath,
            AssetsRoot = assetsRoot,
            CookedDir = cookedDir,
            Controllers = controllers,
            Libraries = libraries,
            Overrides = overrides,
            Bindings = bindings,
            ClipMetadata = resolvedClipMeta,
            AanimFiles = aanimFiles,
            Errors = errors,
            Warnings = warnings,
        };
    }

    public static AnimationAssetPoseEvaluator? CreatePoseEvaluator(AnimationProjectSnapshot snapshot)
    {
        if (snapshot is null || snapshot.AanimFiles.Count == 0) return null;
        var clipIdByName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (AnimIndexedFile<AnimationLibraryDocument> lib in snapshot.Libraries)
        {
            foreach (AnimationLibraryClipDoc c in lib.Document.Clips)
            {
                if (!string.IsNullOrEmpty(c.Name) && !string.IsNullOrEmpty(c.ClipId))
                    clipIdByName.TryAdd(c.Name, c.ClipId);
            }
        }

        var evaluator = new AnimationAssetPoseEvaluator();
        foreach (string file in snapshot.AanimFiles)
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(file);
                foreach (AnimClipTrackData clip in AnimationAssetPoseEvaluator.DecodeAanim(bytes))
                {
                    string cid = clip.ClipId;
                    if (string.IsNullOrEmpty(cid) && clipIdByName.TryGetValue(clip.ClipName, out string? mapped))
                        cid = mapped;
                    evaluator.AddClip(new AnimClipTrackData
                    {
                        ClipId = cid,
                        ClipName = clip.ClipName,
                        DurationSeconds = clip.DurationSeconds,
                        Channels = clip.Channels,
                    });
                }
            }
            catch { }
        }
        return evaluator.ClipCount > 0 ? evaluator : null;
    }

    private static List<AnimIndexedFile<AnimationClipMetadataDocument>> ResolveClipMetadataEntries(
        List<AnimIndexedFile<AnimationClipMetadataDocument>> raw,
        List<AnimDiagnostic> errors,
        List<AnimDiagnostic> warnings)
    {
        var resolved = new List<AnimIndexedFile<AnimationClipMetadataDocument>>();
        var groups = new Dictionary<string, List<AnimIndexedFile<AnimationClipMetadataDocument>>>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (AnimIndexedFile<AnimationClipMetadataDocument> entry in raw)
        {
            string key = ClipIdentityKey(entry.Document.SourceGuid, entry.Document.ClipId);
            if (!groups.TryGetValue(key, out List<AnimIndexedFile<AnimationClipMetadataDocument>>? list))
            {
                list = new List<AnimIndexedFile<AnimationClipMetadataDocument>>();
                groups[key] = list;
                order.Add(key);
            }
            list.Add(entry);
        }

        foreach (string key in order)
        {
            List<AnimIndexedFile<AnimationClipMetadataDocument>> group = groups[key];
            // Canonical .clipmeta.json sorts ahead of legacy .animclip.json, then deterministic path order.
            group.Sort(static (a, b) =>
            {
                int ext = a.IsLegacyExtension.CompareTo(b.IsLegacyExtension);
                return ext != 0 ? ext : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
            });

            AnimIndexedFile<AnimationClipMetadataDocument> primary = group[0];
            if (group.Count == 1)
            {
                resolved.Add(primary);
                if (primary.IsLegacyExtension)
                {
                    warnings.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, primary.Document.ClipId, "clipMetadata.legacyExtension",
                        Actual: primary.Path,
                        Suggestion: $"Rename legacy '{Path.GetFileName(primary.Path)}' to '*{CanonicalClipMetaSuffix}' explicitly.",
                        Message: $"Loaded legacy clip metadata '{primary.Path}'; canonical suffix is '{CanonicalClipMetaSuffix}'."));
                }
                continue;
            }

            bool hasConflict = false;
            for (int i = 1; i < group.Count; ++i)
            {
                AnimIndexedFile<AnimationClipMetadataDocument> other = group[i];
                if (AreClipMetadataEquivalent(primary.Document, other.Document))
                {
                    warnings.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, primary.Document.ClipId, "clipMetadata.duplicateIdentical",
                        Expected: primary.Path,
                        Actual: other.Path,
                        Suggestion: $"Remove redundant clip metadata file '{other.Path}' and keep canonical '{primary.Path}'.",
                        Message: $"Identical duplicate clip metadata for '{key}': keeping '{primary.Path}' and ignoring '{other.Path}'."));
                }
                else
                {
                    hasConflict = true;
                    errors.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, primary.Document.ClipId, "clipMetadata.conflict",
                        Expected: primary.Path,
                        Actual: other.Path,
                        Suggestion: $"Reconcile and remove one of the conflicting clip metadata files: '{primary.Path}' vs '{other.Path}'.",
                        Message: $"Conflicting clip metadata files for '{key}': '{primary.Path}' and '{other.Path}' differ in content."));
                }
            }

            if (!hasConflict)
                resolved.Add(primary);
        }
        return resolved;
    }

    private static bool AreClipMetadataEquivalent(AnimationClipMetadataDocument a, AnimationClipMetadataDocument b)
    {
        if (!string.Equals(a.ComputeSemanticHash(), b.ComputeSemanticHash(), StringComparison.Ordinal))
            return false;
        if (a.Locks.Count != b.Locks.Count) return false;
        string LocksKey(AnimationClipMetadataDocument d) => string.Join("|",
            d.Locks.OrderBy(static l => l.TargetKind)
                .ThenBy(static l => l.TargetId, StringComparer.Ordinal)
                .ThenBy(static l => l.TrackName ?? string.Empty, StringComparer.Ordinal)
                .Select(static l => $"{(int)l.TargetKind}:{l.TargetId}:{l.TrackName}:{l.Owner}"));
        return string.Equals(LocksKey(a), LocksKey(b), StringComparison.Ordinal);
    }

    private static void TryReadProjectManifest(
        string manifestPath,
        string projectRoot,
        out string? assetsRoot,
        out string? cookedDir,
        List<AnimDiagnostic> warnings)
    {
        assetsRoot = null;
        cookedDir = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            if (doc.RootElement.TryGetProperty("assetsRoot", out JsonElement ar) && ar.ValueKind == JsonValueKind.String)
                assetsRoot = ResolveContainedPath(projectRoot, ar.GetString(), "assetsRoot", warnings);
            if (doc.RootElement.TryGetProperty("cookedDir", out JsonElement cd) && cd.ValueKind == JsonValueKind.String)
                cookedDir = ResolveContainedPath(projectRoot, cd.GetString(), "cookedDir", warnings);
        }
        catch (Exception ex)
        {
            warnings.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, manifestPath, "projectManifest",
                Message: $"Failed to parse project manifest '{manifestPath}': {ex.Message}"));
        }
    }

    private static string? ResolveContainedPath(string projectRoot, string? relativeOrAbs, string field, List<AnimDiagnostic> warnings)
    {
        if (string.IsNullOrWhiteSpace(relativeOrAbs)) return null;
        string combined = Path.IsPathRooted(relativeOrAbs) ? relativeOrAbs : Path.Combine(projectRoot, relativeOrAbs);
        string full = Path.GetFullPath(combined);
        if (!IsPathUnder(full, projectRoot))
        {
            warnings.Add(new AnimDiagnostic(AnimErrorCode.ValidationFailed, field, field,
                Actual: relativeOrAbs,
                Message: $"Ignoring manifest '{field}' pointing outside project root: '{relativeOrAbs}'."));
            return null;
        }
        return full;
    }

    private static bool IsPathUnder(string candidate, string root)
    {
        string c = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(c, r, cmp)) return true;
        return c.StartsWith(r + Path.DirectorySeparatorChar, cmp);
    }

    private static bool IsEmittedPackageDirectory(string dir) =>
        File.Exists(Path.Combine(dir, "anim_package.json")) ||
        File.Exists(Path.Combine(dir, "atlantis.anim_package.json"));
}
