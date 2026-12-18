using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Atlantis.Gameplay;

namespace Atlantis.Editor.Model;

public sealed record MissingSourceDiagnostic(string Guid, string Type, string Root, string Path, string ExpectedFile);

public sealed record BrokenReferenceDiagnostic(
    string OwnerPath,
    string OwnerKind,
    uint? NodeId,
    EntityGuid? NodeGuid,
    string Field,
    string TargetGuid,
    string Reason,
    string Detail)
{
    public string DisplayLabel =>
        NodeId is uint id
            ? $"[{Reason}] {OwnerPath} · node #{id} · {Field} → {TargetGuid}"
            : $"[{Reason}] {OwnerPath} · {Field} → {TargetGuid}";
}

public sealed record ImpactedNodeDiagnostic(
    string OwnerPath,
    string OwnerKind,
    uint? NodeId,
    EntityGuid? NodeGuid,
    string Field,
    string TargetGuid)
{
    public string DisplayLabel =>
        NodeId is uint id
            ? $"[Impact] {OwnerPath} · node #{id} · {Field} → {TargetGuid}"
            : $"[Impact] {OwnerPath} · {Field} → {TargetGuid}";
}

public sealed record ProjectDiagnosticsReport(
    bool Ok,
    string Project,
    IReadOnlyList<MissingSourceDiagnostic> MissingSources,
    IReadOnlyList<BrokenReferenceDiagnostic> BrokenReferences,
    string? ImpactQuery,
    IReadOnlyList<ImpactedNodeDiagnostic> ImpactedNodes)
{
    public int IssueCount => MissingSources.Count + BrokenReferences.Count;

    public string FormatClipboardText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Project: {Project} · {(Ok ? "Healthy" : $"{IssueCount} issue(s)")}");
        foreach (MissingSourceDiagnostic m in MissingSources)
            sb.AppendLine($"Missing source: {m.Type} {m.Root}:{m.Path} ({m.Guid}) expected at {m.ExpectedFile}");
        foreach (BrokenReferenceDiagnostic b in BrokenReferences)
            sb.AppendLine($"Broken ref: {b.DisplayLabel}" + (b.NodeGuid is EntityGuid g ? $" (nodeGuid={g})" : "") + $" — {b.Detail}");
        if (!string.IsNullOrEmpty(ImpactQuery))
        {
            sb.AppendLine($"Deletion impact query: {ImpactQuery} ({ImpactedNodes.Count} reference(s))");
            foreach (ImpactedNodeDiagnostic n in ImpactedNodes)
                sb.AppendLine($"  {n.DisplayLabel}" + (n.NodeGuid is EntityGuid g ? $" (nodeGuid={g})" : ""));
        }
        return sb.ToString().TrimEnd();
    }
}

public sealed record ImportedGltfAssetEntry(string Guid, string Type, string SubKey);

public sealed record GltfImportReport(
    bool Ok,
    bool Reimport,
    string Slug,
    string RootGuid,
    string CatalogPath,
    IReadOnlyList<ImportedGltfAssetEntry> Assets,
    IReadOnlyList<string> KeptGuids,
    IReadOnlyList<string> AddedGuids,
    IReadOnlyList<string> RemovedGuids)
{
    public string Summary => Reimport
        ? $"Reimported '{Slug}' (root {RootGuid}): {KeptGuids.Count} kept, {AddedGuids.Count} added, {RemovedGuids.Count} removed."
        : $"Imported '{Slug}' (root {RootGuid}): {Assets.Count} derived asset(s).";
}

public enum NodeNavigationKind { SelectInCurrentScene, DifferentSceneFile, MissingFromLiveHierarchy, NoNodeTarget }

public sealed record NodeNavigationResolution(NodeNavigationKind Kind, EntityGuid? Target, string Message);

// Parsers for atlantis.project_diagnostics/1 and atlantis.import_gltf/1 plus Hierarchy navigation checks (Spec 0210 R3).
public static class ProjectDiagnosticsModel
{
    public const string DiagnosticsSchemaId = "atlantis.project_diagnostics/1";
    public const string ImportGltfSchemaId = "atlantis.import_gltf/1";

    public static ProjectDiagnosticsReport ParseDiagnosticsJson(string jsonText)
    {
        using JsonDocument doc = JsonDocument.Parse(jsonText);
        JsonElement root = doc.RootElement;
        if (!root.TryGetProperty("schema", out JsonElement schemaEl) || schemaEl.GetString() != DiagnosticsSchemaId)
            throw new FormatException($"Expected diagnostics schema '{DiagnosticsSchemaId}'.");

        bool ok = root.GetProperty("ok").GetBoolean();
        string project = root.GetProperty("project").GetString() ?? "";

        var missing = new List<MissingSourceDiagnostic>();
        if (root.TryGetProperty("missingSources", out JsonElement msEl) && msEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in msEl.EnumerateArray())
            {
                missing.Add(new MissingSourceDiagnostic(
                    item.GetProperty("guid").GetString() ?? "",
                    item.GetProperty("type").GetString() ?? "",
                    item.GetProperty("root").GetString() ?? "",
                    item.GetProperty("path").GetString() ?? "",
                    item.GetProperty("expectedFile").GetString() ?? ""));
            }
        }

        var broken = new List<BrokenReferenceDiagnostic>();
        if (root.TryGetProperty("brokenReferences", out JsonElement brEl) && brEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in brEl.EnumerateArray())
            {
                broken.Add(new BrokenReferenceDiagnostic(
                    item.GetProperty("ownerPath").GetString() ?? "",
                    item.GetProperty("ownerKind").GetString() ?? "",
                    ReadOptionalUInt(item, "nodeId"),
                    ReadOptionalEntityGuid(item, "nodeGuid"),
                    item.GetProperty("field").GetString() ?? "",
                    item.GetProperty("targetGuid").GetString() ?? "",
                    item.GetProperty("reason").GetString() ?? "",
                    item.GetProperty("detail").GetString() ?? ""));
            }
        }

        string? impactQuery = root.TryGetProperty("impactQuery", out JsonElement iqEl) && iqEl.ValueKind == JsonValueKind.String
            ? iqEl.GetString() : null;
        var impacted = new List<ImpactedNodeDiagnostic>();
        if (root.TryGetProperty("impactedNodes", out JsonElement inEl) && inEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in inEl.EnumerateArray())
            {
                impacted.Add(new ImpactedNodeDiagnostic(
                    item.GetProperty("ownerPath").GetString() ?? "",
                    item.GetProperty("ownerKind").GetString() ?? "",
                    ReadOptionalUInt(item, "nodeId"),
                    ReadOptionalEntityGuid(item, "nodeGuid"),
                    item.GetProperty("field").GetString() ?? "",
                    item.GetProperty("targetGuid").GetString() ?? ""));
            }
        }

        return new ProjectDiagnosticsReport(ok, project, missing, broken, impactQuery, impacted);
    }

    public static GltfImportReport ParseImportGltfJson(string jsonText)
    {
        using JsonDocument doc = JsonDocument.Parse(jsonText);
        JsonElement root = doc.RootElement;
        if (!root.TryGetProperty("schema", out JsonElement schemaEl) || schemaEl.GetString() != ImportGltfSchemaId)
            throw new FormatException($"Expected glTF import schema '{ImportGltfSchemaId}'.");

        var assets = new List<ImportedGltfAssetEntry>();
        if (root.TryGetProperty("assets", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in aEl.EnumerateArray())
            {
                assets.Add(new ImportedGltfAssetEntry(
                    item.GetProperty("guid").GetString() ?? "",
                    item.GetProperty("type").GetString() ?? "",
                    item.GetProperty("subKey").GetString() ?? ""));
            }
        }

        return new GltfImportReport(
            root.GetProperty("ok").GetBoolean(),
            root.GetProperty("reimport").GetBoolean(),
            root.GetProperty("slug").GetString() ?? "",
            root.GetProperty("rootGuid").GetString() ?? "",
            root.GetProperty("catalogPath").GetString() ?? "",
            assets,
            ReadStringArray(root, "keptGuids"),
            ReadStringArray(root, "addedGuids"),
            ReadStringArray(root, "removedGuids"));
    }

    public static NodeNavigationResolution ResolveHierarchyNavigation(
        EntityGuid? nodeGuid,
        string ownerPath,
        string? projectRoot,
        string? openSceneSourcePath,
        IReadOnlySet<EntityGuid> liveHierarchyNodes)
    {
        if (nodeGuid is not EntityGuid target || target.IsNil)
            return new NodeNavigationResolution(NodeNavigationKind.NoNodeTarget, null,
                $"Diagnostic on '{ownerPath}' has no scene node GUID to select.");

        if (liveHierarchyNodes.Contains(target))
            return new NodeNavigationResolution(NodeNavigationKind.SelectInCurrentScene, target,
                $"Selected node {target} from {ownerPath}.");

        if (!string.IsNullOrWhiteSpace(projectRoot) && !string.IsNullOrWhiteSpace(openSceneSourcePath))
        {
            string expectedOwner = Path.GetFullPath(Path.Combine(projectRoot, ownerPath.Replace('/', Path.DirectorySeparatorChar)));
            string openFull = Path.GetFullPath(openSceneSourcePath);
            if (!string.Equals(expectedOwner, openFull, StringComparison.OrdinalIgnoreCase))
            {
                return new NodeNavigationResolution(NodeNavigationKind.DifferentSceneFile, target,
                    $"Node {target} belongs to '{ownerPath}', not the currently open scene.");
            }
        }

        return new NodeNavigationResolution(NodeNavigationKind.MissingFromLiveHierarchy, target,
            $"Node {target} ({ownerPath}) is not present in the current live Hierarchy.");
    }

    private static uint? ReadOptionalUInt(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetUInt32(out uint v)
            ? v : null;

    private static EntityGuid? ReadOptionalEntityGuid(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.String &&
        EntityGuid.TryParse(el.GetString(), out EntityGuid g) && !g.IsNil
            ? g : null;

    private static IReadOnlyList<string> ReadStringArray(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out JsonElement el) || el.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        return el.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => s.Length > 0).ToArray();
    }
}
