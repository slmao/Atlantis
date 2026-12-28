using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Atlantis.Experiment.Authoring;

namespace Atlantis.WebExport.Authoring;

// Strict closed-loop atlantis.web_intent/1 parser and importer delegating exclusively to ExperimentWorkspace.
public static class WebIntentImporter
{
    public static WorkspaceResult<WebIntentDocument> ParseIntent(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return WorkspaceResult<WebIntentDocument>.Fail("EX_INVALID_INTENT_JSON", "Web intent must be a JSON object.");

        string? schema = null, baseDigest = null, sceneSha = null, protSha = null, actor = "web_reviewer", notes = "";
        int? baseVer = null;
        var selected = new List<string>();
        List<SceneEntityEdit>? edits = null;

        foreach (JsonProperty prop in root.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "schema":
                    if (prop.Value.ValueKind != JsonValueKind.String || prop.Value.GetString() != WebIntentDocument.SchemaId)
                        return WorkspaceResult<WebIntentDocument>.Fail("EX_INVALID_INTENT_JSON", $"Expected schema '{WebIntentDocument.SchemaId}'.", "schema");
                    schema = prop.Value.GetString();
                    break;
                case "baseVersion":
                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out int bv))
                        return WorkspaceResult<WebIntentDocument>.Fail("EX_INVALID_INTENT_JSON", "baseVersion must be an integer.", "baseVersion");
                    baseVer = bv;
                    break;
                case "baseDigest":
                    if (prop.Value.ValueKind != JsonValueKind.String)
                        return WorkspaceResult<WebIntentDocument>.Fail("EX_INVALID_INTENT_JSON", "baseDigest must be a string.", "baseDigest");
                    baseDigest = prop.Value.GetString();
                    break;
                case "sceneSha256":
                    if (prop.Value.ValueKind != JsonValueKind.String)
                        return WorkspaceResult<WebIntentDocument>.Fail("EX_INVALID_INTENT_JSON", "sceneSha256 must be a string.", "sceneSha256");
                    sceneSha = prop.Value.GetString();
                    break;
                case "protectionSha256":
                    if (prop.Value.ValueKind != JsonValueKind.String)
                        return WorkspaceResult<WebIntentDocument>.Fail("EX_INVALID_INTENT_JSON", "protectionSha256 must be a string.", "protectionSha256");
                    protSha = prop.Value.GetString();
                    break;
                case "actor":
                    if (prop.Value.ValueKind != JsonValueKind.String)
                        return WorkspaceResult<WebIntentDocument>.Fail("EX_INVALID_INTENT_JSON", "actor must be a string.", "actor");
                    actor = prop.Value.GetString()!;
                    break;
                case "selectedEntityGuids":
                    if (prop.Value.ValueKind != JsonValueKind.Array)
                        return WorkspaceResult<WebIntentDocument>.Fail("EX_INVALID_INTENT_JSON", "selectedEntityGuids must be an array.", "selectedEntityGuids");
                    foreach (JsonElement item in prop.Value.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String)
                            return WorkspaceResult<WebIntentDocument>.Fail("EX_INVALID_INTENT_JSON", "selectedEntityGuids entries must be strings.", "selectedEntityGuids");
                        selected.Add(item.GetString()!);
                    }
                    break;
                case "edits":
                    // Reuse ExperimentPatchCodec's strict scene edit validator so zero field/vector rules drift.
                    using (JsonDocument synth = JsonDocument.Parse(
                        $$$"""{"baseVersion":{{{baseVer ?? 1}}},"edits":{{{prop.Value.GetRawText()}}}}"""))
                    {
                        var parsedPatch = ExperimentPatchCodec.ParseScenePatch(synth.RootElement);
                        if (!parsedPatch.Ok)
                            return WorkspaceResult<WebIntentDocument>.Fail(parsedPatch.Code, parsedPatch.Message, parsedPatch.FieldPath, parsedPatch.ConflictTick, parsedPatch.ConflictEntity);
                        edits = new List<SceneEntityEdit>(parsedPatch.Data!.Edits);
                    }
                    break;
                case "notes":
                    if (prop.Value.ValueKind != JsonValueKind.String)
                        return WorkspaceResult<WebIntentDocument>.Fail("EX_INVALID_INTENT_JSON", "notes must be a string.", "notes");
                    notes = prop.Value.GetString()!;
                    break;
                default:
                    return WorkspaceResult<WebIntentDocument>.Fail("EX_UNKNOWN_PATCH_FIELD", $"Unknown web intent field '{prop.Name}'.", prop.Name);
            }
        }

        if (schema is null) return WorkspaceResult<WebIntentDocument>.Fail("EX_INVALID_INTENT_JSON", "schema is required.", "schema");
        if (!baseVer.HasValue) return WorkspaceResult<WebIntentDocument>.Fail("EX_INVALID_INTENT_JSON", "baseVersion is required.", "baseVersion");
        if (string.IsNullOrWhiteSpace(baseDigest)) return WorkspaceResult<WebIntentDocument>.Fail("EX_INVALID_INTENT_JSON", "baseDigest is required.", "baseDigest");
        if (string.IsNullOrWhiteSpace(sceneSha)) return WorkspaceResult<WebIntentDocument>.Fail("EX_INVALID_INTENT_JSON", "sceneSha256 is required.", "sceneSha256");
        if (string.IsNullOrWhiteSpace(protSha)) return WorkspaceResult<WebIntentDocument>.Fail("EX_INVALID_INTENT_JSON", "protectionSha256 is required.", "protectionSha256");
        if (edits is null) return WorkspaceResult<WebIntentDocument>.Fail("EX_INVALID_INTENT_JSON", "edits array is required.", "edits");

        return WorkspaceResult<WebIntentDocument>.Success(new WebIntentDocument(
            schema, baseVer.Value, baseDigest, sceneSha, protSha, actor, selected, edits, notes));
    }

    public static WorkspaceResult<CandidateManifest> ProposeFromIntent(ExperimentWorkspace workspace, WebIntentDocument intent)
    {
        var staleCheck = ValidateAgainstActiveProvenance(workspace, intent);
        if (!staleCheck.Ok)
            return WorkspaceResult<CandidateManifest>.Fail(staleCheck.Code, staleCheck.Message, staleCheck.FieldPath);

        return workspace.ProposeScenePatch(new ScenePatchRequest(intent.BaseVersion, intent.Edits));
    }

    // Owner-only CLI path applying a verified browser review intent as an authorized human edit (never exposed via MCP).
    public static WorkspaceResult<ActiveVersionPointer> ApplyIntentAsHuman(
        ExperimentWorkspace workspace,
        WebIntentDocument intent,
        int expectedVersion,
        string requestKey)
    {
        if (expectedVersion != intent.BaseVersion)
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_STALE_BASE_VERSION",
                $"expectedVersion={expectedVersion} does not match intent baseVersion={intent.BaseVersion}.", "baseVersion");

        var staleCheck = ValidateAgainstActiveProvenance(workspace, intent);
        if (!staleCheck.Ok)
            return WorkspaceResult<ActiveVersionPointer>.Fail(staleCheck.Code, staleCheck.Message, staleCheck.FieldPath);

        return workspace.ApplyHumanEdit(expectedVersion, requestKey, sceneEdits: new ScenePatchRequest(intent.BaseVersion, intent.Edits));
    }

    public static WorkspaceResult<WebIntentDocument> LoadIntentFile(string path)
    {
        if (!File.Exists(path))
            return WorkspaceResult<WebIntentDocument>.Fail("EX_INTENT_NOT_FOUND", $"Web intent file not found: '{path}'.");
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            return ParseIntent(doc.RootElement);
        }
        catch (JsonException ex)
        {
            return WorkspaceResult<WebIntentDocument>.Fail("EX_INVALID_INTENT_JSON", $"Invalid intent JSON: {ex.Message}");
        }
    }

    private static WorkspaceResult<ActiveVersionPointer> ValidateAgainstActiveProvenance(ExperimentWorkspace workspace, WebIntentDocument intent)
    {
        var status = workspace.GetStatus();
        if (!status.Ok)
            return WorkspaceResult<ActiveVersionPointer>.Fail(status.Code, status.Message, status.FieldPath);

        ActiveVersionPointer active = status.Data!.Active;
        if (intent.BaseVersion != active.ActiveVersion
            || !string.Equals(intent.BaseDigest, active.ContentDigest, StringComparison.Ordinal)
            || !string.Equals(intent.SceneSha256, active.SceneSha256, StringComparison.Ordinal)
            || !string.Equals(intent.ProtectionSha256, active.ProtectionSha256, StringComparison.Ordinal))
        {
            return WorkspaceResult<ActiveVersionPointer>.Fail("EX_STALE_BASE_VERSION",
                $"Browser intent provenance is stale (intent v{intent.BaseVersion}/{Short(intent.BaseDigest)} vs active v{active.ActiveVersion}/{Short(active.ContentDigest)}).",
                "baseVersion");
        }
        return WorkspaceResult<ActiveVersionPointer>.Success(active);
    }

    private static string Short(string s) => s.Length <= 10 ? s : s[..10];
}
