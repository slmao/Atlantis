using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Experiment.Authoring;
using Atlantis.WebExport.Authoring;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Atlantis.Mcp;

// Closed 12-tool experiment.* MCP bridge (Spec 0331 / 0347 / 0351 / 0353): delegates directly to ExperimentWorkspace & WebExporter.
internal sealed class ExperimentToolRegistry
{
    private readonly ExperimentWorkspace _workspace;
    private readonly object _gate = new();

    private static readonly (string Name, string Description, string SchemaJson)[] Specs =
    [
        ("experiment.status",
            "Read active snapshot version, content/artifact digests, candidate count, and ledger count for the offline experiment workspace.",
            """{"type":"object","properties":{},"additionalProperties":false}"""),
        ("experiment.describe_scope",
            "Inspect editable wave/tick window, window spawnIds, protected waves, locked entities, and writable neighbor entities.",
            """{"type":"object","properties":{},"additionalProperties":false}"""),
        ("experiment.propose_wave",
            "Validate and materialize an isolated wave timing patch candidate (tidefront.wave_patch/1) without mutating active versions.",
            """{"type":"object","properties":{"schema":{"type":"string"},"baseVersion":{"type":"integer"},"waveId":{"type":"string"},"moves":{"type":"array"}},"required":["baseVersion","waveId","moves"],"additionalProperties":false}"""),
        ("experiment.propose_scene",
            "Validate and materialize an isolated neighbor-scene transform patch candidate (tidefront.scene_patch/1) rejecting locked entities and ancestors.",
            """{"type":"object","properties":{"schema":{"type":"string"},"baseVersion":{"type":"integer"},"edits":{"type":"array"}},"required":["baseVersion","edits"],"additionalProperties":false}"""),
        ("experiment.propose_combined",
            "Atomically validate and materialize combined wave and neighbor-scene patches into one isolated candidate snapshot.",
            """{"type":"object","properties":{"baseVersion":{"type":"integer"},"wavePatch":{"type":["object","null"]},"scenePatch":{"type":["object","null"]}},"required":["baseVersion"],"additionalProperties":false}"""),
        ("experiment.accept",
            "Atomically commit an oracle-verified candidate as monotonic vN+1 under workspace.lock with requestKey idempotency and tamper re-hashing.",
            """{"type":"object","properties":{"candidateId":{"type":"string"},"expectedVersion":{"type":"integer"},"requestKey":{"type":"string"}},"required":["candidateId","expectedVersion","requestKey"],"additionalProperties":false}"""),
        ("experiment.rollback",
            "Monotonically roll back to a prior version as vN+1, refusing if intervening human edits overlap rollback scope.",
            """{"type":"object","properties":{"targetVersion":{"type":"integer"},"expectedVersion":{"type":"integer"},"requestKey":{"type":"string"}},"required":["targetVersion","expectedVersion","requestKey"],"additionalProperties":false}"""),
        ("experiment.export_web",
            "Export active version, historical version, or named candidate as a deterministic Three.js glTF 2.0 review bundle and object_map.json.",
            """{"type":"object","properties":{"outDir":{"type":"string"},"version":{"type":["integer","null"]},"candidateId":{"type":["string","null"]},"compareBaseVersion":{"type":["integer","null"]},"threeModuleBase":{"type":["string","null"]}},"required":["outDir"],"additionalProperties":false}"""),
        ("experiment.import_web_intent",
            "Validate a browser atlantis.web_intent/1 payload against active provenance and propose an isolated PENDING candidate (propose-only).",
            """{"type":"object","properties":{"schema":{"type":"string"},"baseVersion":{"type":"integer"},"baseDigest":{"type":"string"},"sceneSha256":{"type":"string"},"protectionSha256":{"type":"string"},"actor":{"type":"string"},"selectedEntityGuids":{"type":"array","items":{"type":"string"}},"edits":{"type":"array"},"notes":{"type":"string"}},"required":["schema","baseVersion","baseDigest","sceneSha256","protectionSha256","edits"],"additionalProperties":false}"""),
        ("experiment.diagnose",
            "Read-only pre-flight schedule pulse/breather occupancy diagnostics and optional stale-base rebase diff since a prior version.",
            """{"type":"object","properties":{"sinceVersion":{"type":["integer","null"]},"candidateId":{"type":["string","null"]}},"additionalProperties":false}"""),
        ("experiment.playtest",
            "Run deterministic schedule/spatial/protection playtest triage (plus optional atlantis.playtest_trace/1 ingestion) and localize anomalies.",
            """{"type":"object","properties":{"candidateId":{"type":["string","null"]},"spec":{"type":["object","null"]},"tracePath":{"type":["string","null"]}},"additionalProperties":false}"""),
        ("experiment.auto_repair",
            "Propose a new isolated PENDING candidate repairing localized playtest anomalies strictly within editable window and writable entities (propose-only).",
            """{"type":"object","properties":{"candidateId":{"type":"string"},"spec":{"type":["object","null"]}},"required":["candidateId"],"additionalProperties":false}"""),
    ];

    internal static ImmutableArray<Tool> Tools { get; } = Specs.Select(static s => new Tool
    {
        Name = s.Name,
        Description = s.Description,
        InputSchema = JsonSerializer.Deserialize<JsonElement>(s.SchemaJson),
    }).ToImmutableArray();

    private static readonly HashSet<string> ToolNames =
        Specs.Select(static s => s.Name).ToHashSet(StringComparer.Ordinal);

    public ExperimentToolRegistry(ExperimentWorkspace workspace) => _workspace = workspace;

    public void Wire(McpServerOptions options)
    {
        if (options.Handlers is { ListToolsHandler: { } prevList, CallToolHandler: { } prevCall })
        {
            options.Handlers = new McpServerHandlers
            {
                ListToolsHandler = async (req, ct) =>
                {
                    ListToolsResult baseRes = await prevList(req, ct).ConfigureAwait(false);
                    return new ListToolsResult { Tools = baseRes.Tools.Concat(Tools).ToImmutableArray() };
                },
                CallToolHandler = (req, ct) =>
                {
                    if (req.Params is { Name: { } name } && ToolNames.Contains(name))
                        return ValueTask.FromResult(ToolRegistry.ForProtocol(Invoke(req.Params, ct), req.Server.NegotiatedProtocolVersion));
                    return prevCall(req, ct);
                },
            };
            return;
        }

        options.Handlers = new McpServerHandlers
        {
            ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = Tools }),
            CallToolHandler = (req, ct) => ValueTask.FromResult(
                ToolRegistry.ForProtocol(Invoke(req.Params, ct), req.Server.NegotiatedProtocolVersion)),
        };
    }

    internal CallToolResult Invoke(CallToolRequestParams? request, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (request is null || string.IsNullOrEmpty(request.Name) || !ToolNames.Contains(request.Name))
            return FormatResult(WorkspaceResult<object>.Fail("EX_UNKNOWN_TOOL", $"Unknown experiment tool '{request?.Name}'."));

        try
        {
            using JsonDocument argsDoc = BuildParametersDocument(request.Arguments);
            JsonElement root = argsDoc.RootElement;
            lock (_gate)
            {
                return request.Name switch
                {
                    "experiment.status" => ExpectEmptyArgs(root) is { } err ? FormatResult(err) : FormatResult(_workspace.GetStatus()),
                    "experiment.describe_scope" => ExpectEmptyArgs(root) is { } err ? FormatResult(err) : FormatResult(_workspace.DescribeScope()),
                    "experiment.propose_wave" => HandleProposeWave(root),
                    "experiment.propose_scene" => HandleProposeScene(root),
                    "experiment.propose_combined" => HandleProposeCombined(root),
                    "experiment.accept" => HandleAccept(root),
                    "experiment.rollback" => HandleRollback(root),
                    "experiment.export_web" => HandleExportWeb(root),
                    "experiment.import_web_intent" => HandleImportWebIntent(root),
                    "experiment.diagnose" => HandleDiagnose(root),
                    "experiment.playtest" => HandlePlaytest(root),
                    "experiment.auto_repair" => HandleAutoRepair(root),
                    _ => FormatResult(WorkspaceResult<object>.Fail("EX_UNKNOWN_TOOL", $"Unknown experiment tool '{request.Name}'.")),
                };
            }
        }
        catch (Exception ex)
        {
            return FormatResult(WorkspaceResult<object>.Fail("EX_INTERNAL_ERROR", ex.Message));
        }
    }

    private CallToolResult HandleProposeWave(JsonElement root)
    {
        var parsed = ExperimentPatchCodec.ParseWavePatch(root);
        return parsed.Ok ? FormatResult(_workspace.ProposeWavePatch(parsed.Data!)) : FormatResult(parsed);
    }

    private CallToolResult HandleProposeScene(JsonElement root)
    {
        var parsed = ExperimentPatchCodec.ParseScenePatch(root);
        return parsed.Ok ? FormatResult(_workspace.ProposeScenePatch(parsed.Data!)) : FormatResult(parsed);
    }

    private CallToolResult HandleProposeCombined(JsonElement root)
    {
        var parsed = ExperimentPatchCodec.ParseCombinedPatch(root);
        if (!parsed.Ok) return FormatResult(parsed);
        var (baseVer, wave, scene) = parsed.Data;
        return FormatResult(_workspace.ProposeCombinedPatch(baseVer, wave, scene));
    }

    private CallToolResult HandleAccept(JsonElement root)
    {
        string? candId = null, reqKey = null;
        int? expectedVer = null;
        foreach (JsonProperty p in root.EnumerateObject())
        {
            switch (p.Name)
            {
                case "candidateId":
                    if (p.Value.ValueKind != JsonValueKind.String) return FormatResult(WorkspaceResult<object>.Fail("EX_INVALID_ARGS", "candidateId must be string.", "candidateId"));
                    candId = p.Value.GetString();
                    break;
                case "expectedVersion":
                    if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetInt32(out int ev))
                        return FormatResult(WorkspaceResult<object>.Fail("EX_INVALID_ARGS", "expectedVersion must be integer.", "expectedVersion"));
                    expectedVer = ev;
                    break;
                case "requestKey":
                    if (p.Value.ValueKind != JsonValueKind.String) return FormatResult(WorkspaceResult<object>.Fail("EX_INVALID_ARGS", "requestKey must be string.", "requestKey"));
                    reqKey = p.Value.GetString();
                    break;
                default:
                    return FormatResult(WorkspaceResult<object>.Fail("EX_UNKNOWN_PATCH_FIELD", $"Unknown field '{p.Name}'.", p.Name));
            }
        }
        if (string.IsNullOrWhiteSpace(candId) || !expectedVer.HasValue || string.IsNullOrWhiteSpace(reqKey))
            return FormatResult(WorkspaceResult<object>.Fail("EX_INVALID_ARGS", "candidateId, expectedVersion, and requestKey are required."));
        return FormatResult(_workspace.AcceptCandidate(candId, expectedVer.Value, reqKey));
    }

    private CallToolResult HandleRollback(JsonElement root)
    {
        string? reqKey = null;
        int? targetVer = null, expectedVer = null;
        foreach (JsonProperty p in root.EnumerateObject())
        {
            switch (p.Name)
            {
                case "targetVersion":
                    if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetInt32(out int tv))
                        return FormatResult(WorkspaceResult<object>.Fail("EX_INVALID_ARGS", "targetVersion must be integer.", "targetVersion"));
                    targetVer = tv;
                    break;
                case "expectedVersion":
                    if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetInt32(out int ev))
                        return FormatResult(WorkspaceResult<object>.Fail("EX_INVALID_ARGS", "expectedVersion must be integer.", "expectedVersion"));
                    expectedVer = ev;
                    break;
                case "requestKey":
                    if (p.Value.ValueKind != JsonValueKind.String) return FormatResult(WorkspaceResult<object>.Fail("EX_INVALID_ARGS", "requestKey must be string.", "requestKey"));
                    reqKey = p.Value.GetString();
                    break;
                default:
                    return FormatResult(WorkspaceResult<object>.Fail("EX_UNKNOWN_PATCH_FIELD", $"Unknown field '{p.Name}'.", p.Name));
            }
        }
        if (!targetVer.HasValue || !expectedVer.HasValue || string.IsNullOrWhiteSpace(reqKey))
            return FormatResult(WorkspaceResult<object>.Fail("EX_INVALID_ARGS", "targetVersion, expectedVersion, and requestKey are required."));
        return FormatResult(_workspace.RollbackTo(targetVer.Value, expectedVer.Value, reqKey));
    }

    private CallToolResult HandleExportWeb(JsonElement root)
    {
        string? outDir = null, candId = null, threeBase = "./vendor/three/";
        int? version = null, compareBase = null;
        foreach (JsonProperty p in root.EnumerateObject())
        {
            switch (p.Name)
            {
                case "outDir":
                    if (p.Value.ValueKind != JsonValueKind.String) return FormatResult(WorkspaceResult<object>.Fail("EX_INVALID_ARGS", "outDir must be string.", "outDir"));
                    outDir = p.Value.GetString();
                    break;
                case "version":
                    if (p.Value.ValueKind == JsonValueKind.Null) break;
                    if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetInt32(out int v))
                        return FormatResult(WorkspaceResult<object>.Fail("EX_INVALID_ARGS", "version must be integer.", "version"));
                    version = v;
                    break;
                case "candidateId":
                    if (p.Value.ValueKind == JsonValueKind.Null) break;
                    if (p.Value.ValueKind != JsonValueKind.String) return FormatResult(WorkspaceResult<object>.Fail("EX_INVALID_ARGS", "candidateId must be string.", "candidateId"));
                    candId = p.Value.GetString();
                    break;
                case "compareBaseVersion":
                    if (p.Value.ValueKind == JsonValueKind.Null) break;
                    if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetInt32(out int cb))
                        return FormatResult(WorkspaceResult<object>.Fail("EX_INVALID_ARGS", "compareBaseVersion must be integer.", "compareBaseVersion"));
                    compareBase = cb;
                    break;
                case "threeModuleBase":
                    if (p.Value.ValueKind == JsonValueKind.Null) break;
                    if (p.Value.ValueKind != JsonValueKind.String) return FormatResult(WorkspaceResult<object>.Fail("EX_INVALID_ARGS", "threeModuleBase must be string.", "threeModuleBase"));
                    threeBase = p.Value.GetString()!;
                    break;
                default:
                    return FormatResult(WorkspaceResult<object>.Fail("EX_UNKNOWN_PATCH_FIELD", $"Unknown field '{p.Name}'.", p.Name));
            }
        }
        if (string.IsNullOrWhiteSpace(outDir))
            return FormatResult(WorkspaceResult<object>.Fail("EX_INVALID_ARGS", "outDir is required.", "outDir"));
        return FormatResult(WebExporter.ExportFromWorkspace(_workspace, new WebExportOptions(outDir, version, candId, compareBase, threeBase)));
    }

    private CallToolResult HandleImportWebIntent(JsonElement root)
    {
        var parsed = WebIntentImporter.ParseIntent(root);
        return parsed.Ok ? FormatResult(WebIntentImporter.ProposeFromIntent(_workspace, parsed.Data!)) : FormatResult(parsed);
    }

    private CallToolResult HandleDiagnose(JsonElement root)
    {
        int? sinceVer = null;
        string? candId = null;
        foreach (JsonProperty p in root.EnumerateObject())
        {
            switch (p.Name)
            {
                case "sinceVersion":
                    if (p.Value.ValueKind == JsonValueKind.Null) break;
                    if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetInt32(out int sv))
                        return FormatResult(WorkspaceResult<object>.Fail("EX_INVALID_ARGS", "sinceVersion must be integer.", "sinceVersion"));
                    sinceVer = sv;
                    break;
                case "candidateId":
                    if (p.Value.ValueKind == JsonValueKind.Null) break;
                    if (p.Value.ValueKind != JsonValueKind.String)
                        return FormatResult(WorkspaceResult<object>.Fail("EX_INVALID_ARGS", "candidateId must be string.", "candidateId"));
                    candId = p.Value.GetString();
                    break;
                default:
                    return FormatResult(WorkspaceResult<object>.Fail("EX_UNKNOWN_PATCH_FIELD", $"Unknown field '{p.Name}'.", p.Name));
            }
        }
        return FormatResult(_workspace.DiagnoseWorkspace(sinceVer, candId));
    }

    private CallToolResult HandlePlaytest(JsonElement root)
    {
        string? candId = null, tracePath = null;
        PlaytestSpec? spec = null;
        foreach (JsonProperty p in root.EnumerateObject())
        {
            switch (p.Name)
            {
                case "candidateId":
                    if (p.Value.ValueKind == JsonValueKind.Null) break;
                    if (p.Value.ValueKind != JsonValueKind.String)
                        return FormatResult(WorkspaceResult<object>.Fail("EX_INVALID_ARGS", "candidateId must be string.", "candidateId"));
                    candId = p.Value.GetString();
                    break;
                case "tracePath":
                    if (p.Value.ValueKind == JsonValueKind.Null) break;
                    if (p.Value.ValueKind != JsonValueKind.String)
                        return FormatResult(WorkspaceResult<object>.Fail("EX_INVALID_ARGS", "tracePath must be string.", "tracePath"));
                    tracePath = p.Value.GetString();
                    break;
                case "spec":
                    if (p.Value.ValueKind == JsonValueKind.Null) break;
                    var parsed = PlaytestSpecCodec.Parse(p.Value);
                    if (!parsed.Ok) return FormatResult(parsed);
                    spec = parsed.Data;
                    break;
                default:
                    return FormatResult(WorkspaceResult<object>.Fail("EX_UNKNOWN_PATCH_FIELD", $"Unknown field '{p.Name}'.", p.Name));
            }
        }
        return FormatResult(_workspace.EvaluatePlaytest(candId, spec, tracePath));
    }

    private CallToolResult HandleAutoRepair(JsonElement root)
    {
        string? candId = null;
        PlaytestSpec? spec = null;
        foreach (JsonProperty p in root.EnumerateObject())
        {
            switch (p.Name)
            {
                case "candidateId":
                    if (p.Value.ValueKind != JsonValueKind.String)
                        return FormatResult(WorkspaceResult<object>.Fail("EX_INVALID_ARGS", "candidateId must be string.", "candidateId"));
                    candId = p.Value.GetString();
                    break;
                case "spec":
                    if (p.Value.ValueKind == JsonValueKind.Null) break;
                    var parsed = PlaytestSpecCodec.Parse(p.Value);
                    if (!parsed.Ok) return FormatResult(parsed);
                    spec = parsed.Data;
                    break;
                default:
                    return FormatResult(WorkspaceResult<object>.Fail("EX_UNKNOWN_PATCH_FIELD", $"Unknown field '{p.Name}'.", p.Name));
            }
        }
        if (string.IsNullOrWhiteSpace(candId))
            return FormatResult(WorkspaceResult<object>.Fail("EX_INVALID_ARGS", "candidateId is required.", "candidateId"));
        return FormatResult(_workspace.ProposeAutoRepairCandidate(candId, spec));
    }

    private static WorkspaceResult<object>? ExpectEmptyArgs(JsonElement root)
    {
        foreach (JsonProperty p in root.EnumerateObject())
            return WorkspaceResult<object>.Fail("EX_UNKNOWN_PATCH_FIELD", $"Unexpected parameter '{p.Name}'.", p.Name);
        return null;
    }

    private static CallToolResult FormatResult<T>(WorkspaceResult<T> result)
    {
        string raw = ExperimentPatchCodec.SerializeResult(result, indented: false);
        using JsonDocument doc = JsonDocument.Parse(raw);
        return new CallToolResult
        {
            IsError = !result.Ok,
            StructuredContent = doc.RootElement.Clone(),
            Content = [new TextContentBlock { Text = raw }],
        };
    }

    private static JsonDocument BuildParametersDocument(IDictionary<string, JsonElement>? arguments)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            if (arguments is not null)
            {
                foreach (var kv in arguments)
                {
                    w.WritePropertyName(kv.Key);
                    kv.Value.WriteTo(w);
                }
            }
            w.WriteEndObject();
        }
        return JsonDocument.Parse(Encoding.UTF8.GetString(ms.ToArray()));
    }
}
