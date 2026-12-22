using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Atlantis.Mcp;

internal interface IUiMcpBackend : IDisposable
{
    string Dispatch(string wireMethod, JsonElement parameters);
}

// Loopback TCP client forwarding ui.* MCP tool calls to a live UiAuthoringServer (e.g., Atlantis.Editor --ui-listen).
internal sealed class LoopbackUiMcpBackend : IUiMcpBackend
{
    private readonly UiAuthoringClient _client;
    private readonly object _gate = new();

    public LoopbackUiMcpBackend(UiSessionDiscovery discovery) => _client = new UiAuthoringClient(discovery);

    public string Dispatch(string wireMethod, JsonElement parameters)
    {
        lock (_gate)
        {
            return _client.CallRaw(wireMethod, w =>
            {
                if (parameters.ValueKind != JsonValueKind.Object) return;
                foreach (JsonProperty p in parameters.EnumerateObject()) p.WriteTo(w);
            });
        }
    }

    public void Dispose() => _client.Dispose();
}

// Local headless single-writer backend for --ui-dir without requiring a desktop Editor or 3D Runtime.
internal sealed class LocalDirectoryUiMcpBackend : IUiMcpBackend
{
    private readonly UiAuthoringSession _session = new();
    private readonly UiAuthoringServer _server;
    private readonly UiAuthoringClient _client;
    private readonly object _gate = new();

    public LocalDirectoryUiMcpBackend(string uiDir, UiSessionPolicy? policy = null)
    {
        if (!Directory.Exists(uiDir))
            throw new DirectoryNotFoundException($"UI directory not found: {uiDir}");

        _session.Policy = policy ?? new UiSessionPolicy();
        string resolvedUiDir = UiProjectDiscovery.TryFindCatalogDirectory(uiDir) ?? uiDir;
        var (cat, _) = UiProjectCatalog.LoadFromDirectory(resolvedUiDir);
        if (cat is not null) _session.AttachProjectCatalog(cat);

        foreach (string file in Directory.GetFiles(resolvedUiDir, "*.ui.json", SearchOption.AllDirectories).OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
            _ = _session.OpenFile(file);

        _server = new UiAuthoringServer(_session, projectRoot: resolvedUiDir);
        _client = new UiAuthoringClient(_server.Discovery);
    }

    public string Dispatch(string wireMethod, JsonElement parameters)
    {
        lock (_gate)
        {
            return _client.CallRaw(wireMethod, w =>
            {
                if (parameters.ValueKind != JsonValueKind.Object) return;
                foreach (JsonProperty p in parameters.EnumerateObject()) p.WriteTo(w);
            });
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _server.Dispose();
    }
}

// Closed 9-tool ui.* MCP tier (Spec 0244 R3; ADR 0285): mode-gated beside ToolRegistry without altering 3D tools.
internal sealed class UiToolRegistry
{
    private readonly IUiMcpBackend _backend;

    private static readonly (string Name, string WireMethod, string Description, string SchemaJson)[] Specs =
    [
        ("ui.describe", "ui.describe",
            "List open UI documents, widget/component/theme schemas, and zero-load data/action ports; supports optional task-scoped context filtering.",
            """{"type":"object","properties":{"document":{"type":"string"},"focusNodes":{"type":"array","items":{"type":"string"}},"taskGoal":{"type":"string"},"includeLayout":{"type":"boolean"},"locale":{"type":"string"},"viewports":{"type":"array"}},"additionalProperties":false}"""),
        ("ui.read", "ui.read",
            "Read one UI document's canonical JSON, current revision, and active locks.",
            """{"type":"object","properties":{"document":{"type":"string"}},"required":["document"],"additionalProperties":false}"""),
        ("ui.query_layout", "ui.queryLayout",
            "Evaluate layout rectangles, text overflow, clipping, and focus counts across viewports without writing.",
            """{"type":"object","properties":{"document":{"type":"string"},"locale":{"type":"string"},"viewports":{"type":"array"}},"required":["document"],"additionalProperties":false}"""),
        ("ui.preview_diff", "ui.previewDiff",
            "Dry-run a candidate UI transaction without changing revision; optionally stage into Editor Review queue via stageForReview.",
            """{"type":"object","properties":{"document":{"type":"string"},"expectedRevision":{"type":"integer"},"requestId":{"type":"string"},"operations":{"type":"array"},"scope":{"type":"object"},"locale":{"type":"string"},"viewports":{"type":"array"},"stageForReview":{"type":"boolean"},"groupId":{"type":"string"},"summary":{"type":"string"},"touchesSharedTemplate":{"type":"boolean"}},"required":["document","expectedRevision","operations"],"additionalProperties":false}"""),
        ("ui.commit", "ui.commit",
            "Commit one atomic scoped UI transaction with optimistic revision and idempotent requestId.",
            """{"type":"object","properties":{"document":{"type":"string"},"expectedRevision":{"type":"integer"},"requestId":{"type":"string"},"actor":{"type":"string"},"summary":{"type":"string"},"operations":{"type":"array"},"scope":{"type":"object"}},"required":["document","expectedRevision","requestId","operations"],"additionalProperties":false}"""),
        ("ui.undo", "ui.undo",
            "Undo a UI transaction via forward-revision inverse while preserving independent manual edits.",
            """{"type":"object","properties":{"document":{"type":"string"},"expectedRevision":{"type":"integer"},"requestId":{"type":"string"},"targetRevision":{"type":"integer"},"confirmCascade":{"type":"boolean"}},"required":["document","expectedRevision","requestId"],"additionalProperties":false}"""),
        ("ui.redo", "ui.redo",
            "Redo a previously undone UI transaction via forward-revision replay.",
            """{"type":"object","properties":{"document":{"type":"string"},"expectedRevision":{"type":"integer"},"requestId":{"type":"string"},"targetRevision":{"type":"integer"}},"required":["document","expectedRevision","requestId"],"additionalProperties":false}"""),
        ("ui.save", "ui.save",
            "Atomically save one UI document to disk (never implicit on commit).",
            """{"type":"object","properties":{"document":{"type":"string"},"path":{"type":"string"},"forceOverwrite":{"type":"boolean"}},"required":["document"],"additionalProperties":false}"""),
        ("ui.validate_and_repair", "ui.validateAndRepair",
            "Run bounded dry-run -> overflow/layout auto-repair -> verify loop strictly within unlocked authorized scope.",
            """{"type":"object","properties":{"document":{"type":"string"},"expectedRevision":{"type":"integer"},"requestId":{"type":"string"},"operations":{"type":"array"},"scope":{"type":"object"},"maxAttempts":{"type":"integer"},"maxOperations":{"type":"integer"},"autoCommit":{"type":"boolean"},"locale":{"type":"string"},"viewports":{"type":"array"}},"required":["document","expectedRevision","requestId","operations"],"additionalProperties":false}"""),
    ];

    internal static ImmutableArray<Tool> Tools { get; } = Specs.Select(static s => new Tool
    {
        Name = s.Name,
        Description = s.Description,
        InputSchema = JsonSerializer.Deserialize<JsonElement>(s.SchemaJson),
    }).ToImmutableArray();

    private static readonly Dictionary<string, string> MethodByTool =
        Specs.ToDictionary(static s => s.Name, static s => s.WireMethod, StringComparer.Ordinal);

    public UiToolRegistry(IUiMcpBackend backend) => _backend = backend;

    public void Wire(McpServerOptions options, ToolRegistry? sceneRegistry = null)
    {
        ImmutableArray<Tool> allTools = sceneRegistry is null
            ? Tools
            : ToolRegistry.Mappings.Select(static m => m.Tool).Concat(Tools).ToImmutableArray();

        if (sceneRegistry is not null)
        {
            sceneRegistry.Wire(options);
            var prevList = options.Handlers!.ListToolsHandler!;
            var prevCall = options.Handlers.CallToolHandler!;
            options.Handlers = new McpServerHandlers
            {
                ListToolsHandler = async (req, ct) =>
                {
                    ListToolsResult baseRes = await prevList(req, ct).ConfigureAwait(false);
                    return new ListToolsResult { Tools = baseRes.Tools.Concat(Tools).ToImmutableArray() };
                },
                CallToolHandler = (req, ct) =>
                {
                    if (req.Params is { Name: { } name } && MethodByTool.ContainsKey(name))
                        return ValueTask.FromResult(ToolRegistry.ForProtocol(Invoke(req.Params, ct), req.Server.NegotiatedProtocolVersion));
                    return prevCall(req, ct);
                },
            };
            return;
        }

        options.Handlers = new McpServerHandlers
        {
            ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = allTools }),
            CallToolHandler = (req, ct) => ValueTask.FromResult(
                ToolRegistry.ForProtocol(Invoke(req.Params, ct), req.Server.NegotiatedProtocolVersion)),
        };
    }

    internal CallToolResult Invoke(CallToolRequestParams? request, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (request is null || string.IsNullOrEmpty(request.Name) || !MethodByTool.TryGetValue(request.Name, out string? wireMethod))
            return MakeError($"Unknown UI tool '{request?.Name}'.");

        try
        {
            using JsonDocument argsDoc = BuildParametersDocument(request.Name, request.Arguments);
            string raw = _backend.Dispatch(wireMethod, argsDoc.RootElement);
            using JsonDocument respDoc = JsonDocument.Parse(raw);
            bool ok = respDoc.RootElement.TryGetProperty("ok", out JsonElement okEl) && okEl.ValueKind == JsonValueKind.True;
            return new CallToolResult
            {
                IsError = !ok,
                StructuredContent = respDoc.RootElement.Clone(),
                Content = [new TextContentBlock { Text = raw }],
            };
        }
        catch (Exception ex)
        {
            return MakeError(ex.Message);
        }
    }

    private static JsonDocument BuildParametersDocument(string toolName, IDictionary<string, JsonElement>? arguments)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            bool forceAiActor = toolName is "ui.commit" or "ui.undo" or "ui.redo" or "ui.save" or "ui.preview_diff" or "ui.validate_and_repair";
            if (arguments is not null)
            {
                foreach (var kv in arguments)
                {
                    // MCP callers are unconditionally bound to Ai actor and cannot spoof Human privilege (Spec 0249 R5).
                    if (forceAiActor && string.Equals(kv.Key, "actor", StringComparison.Ordinal)) continue;
                    w.WritePropertyName(kv.Key);
                    kv.Value.WriteTo(w);
                }
            }
            if (forceAiActor) w.WriteString("actor", "Ai");
            w.WriteEndObject();
        }
        return JsonDocument.Parse(Encoding.UTF8.GetString(ms.ToArray()));
    }

    private static CallToolResult MakeError(string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = message }],
    };
}
