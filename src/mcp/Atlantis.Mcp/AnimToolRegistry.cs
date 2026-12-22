using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Animation.Authoring;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Atlantis.Mcp;

internal interface IAnimMcpBackend : IDisposable
{
    string Dispatch(string wireMethod, JsonElement parameters);
}

// Loopback TCP client forwarding anim.* MCP tool calls to a live AnimationAuthoringServer.
internal sealed class LoopbackAnimMcpBackend : IAnimMcpBackend
{
    private readonly AnimationAuthoringClient _client;
    private readonly object _gate = new();

    public LoopbackAnimMcpBackend(AnimSessionDiscovery discovery) => _client = new AnimationAuthoringClient(discovery);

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

// Local headless single-writer backend for --anim-dir without requiring a desktop Editor or 3D Runtime.
internal sealed class LocalDirectoryAnimMcpBackend : IAnimMcpBackend
{
    private readonly AnimationAuthoringSession _session = new();
    private readonly List<AnimationLibraryDocument> _libraries = new();
    private readonly AnimationAuthoringServer _server;
    private readonly AnimationAuthoringClient _client;
    private readonly object _gate = new();

    public LocalDirectoryAnimMcpBackend(string animDir, AnimSessionPolicy? policy = null)
    {
        if (!Directory.Exists(animDir))
            throw new DirectoryNotFoundException($"Animation directory not found: {animDir}");

        _session.Policy = policy ?? new AnimSessionPolicy();
        foreach (string file in Directory.GetFiles(animDir, "*.json", SearchOption.AllDirectories).OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
        {
            if (file.EndsWith(".animcontroller.json", StringComparison.OrdinalIgnoreCase))
                _ = _session.OpenFile(file);
            else if (file.EndsWith(".animlib.json", StringComparison.OrdinalIgnoreCase))
                _libraries.Add(AnimationLibraryDocument.Deserialize(File.ReadAllText(file, Encoding.UTF8)));
        }

        _server = new AnimationAuthoringServer(_session, projectRoot: animDir)
        {
            LibrariesProvider = () => _libraries,
        };
        _client = new AnimationAuthoringClient(_server.Discovery);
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

// Closed 10-tool anim.* MCP tier (Spec 0277 A3 R3; ADR 0314): mode-gated beside 3D ToolRegistry and UiToolRegistry.
internal sealed class AnimToolRegistry
{
    private readonly IAnimMcpBackend _backend;

    private static readonly (string Name, string WireMethod, string Description, string SchemaJson)[] Specs =
    [
        ("anim.describe", "anim.describe",
            "List open animation controller documents, revisions, semantic hashes, libraries, and policy.",
            """{"type":"object","properties":{"document":{"type":"string"}},"additionalProperties":false}"""),
        ("anim.read", "anim.read",
            "Read one animation controller document's canonical JSON, revision, and semantic hash.",
            """{"type":"object","properties":{"document":{"type":"string"}},"required":["document"],"additionalProperties":false}"""),
        ("anim.validate", "anim.validate",
            "Validate and dry-compile an animation controller, returning structured errors, warnings, and required clip IDs.",
            """{"type":"object","properties":{"document":{"type":"string"}},"required":["document"],"additionalProperties":false}"""),
        ("anim.preview_diff", "anim.previewDiff",
            "Dry-run a candidate animation controller transaction without advancing revision.",
            """{"type":"object","properties":{"document":{"type":"string"},"expectedRevision":{"type":"integer"},"requestId":{"type":"string"},"operations":{"type":"array"},"scope":{"type":"object"}},"required":["document","expectedRevision","operations"],"additionalProperties":false}"""),
        ("anim.simulate", "anim.simulate",
            "Run deterministic fixed-step state-machine simulation with an input script or inline parameter sequence.",
            """{"type":"object","properties":{"document":{"type":"string"},"script":{"type":"object"},"scriptJson":{"type":"string"},"fixedDeltaSeconds":{"type":"number"},"tickCount":{"type":"integer"},"initialFloats":{"type":"object"},"initialInts":{"type":"object"},"initialBools":{"type":"object"},"events":{"type":"array"},"clipDurations":{"type":"object"}},"required":["document"],"additionalProperties":false}"""),
        ("anim.compare", "anim.compare",
            "Run deterministic A/B comparison of current document against candidate operations/JSON over the same speed curve, reporting per-tick weight, phase, and duplicate-event diffs.",
            """{"type":"object","properties":{"document":{"type":"string"},"candidateDocument":{"type":"string"},"candidateJson":{"type":"string"},"operations":{"type":"array"},"script":{"type":"object"},"scriptJson":{"type":"string"},"fixedDeltaSeconds":{"type":"number"},"tickCount":{"type":"integer"},"initialFloats":{"type":"object"},"initialInts":{"type":"object"},"initialBools":{"type":"object"},"events":{"type":"array"},"clipDurations":{"type":"object"}},"required":["document"],"additionalProperties":false}"""),
        ("anim.inspect", "anim.inspect",
            "Inspect a state, transition, bone mask, socket, overlay slot, or missed-edge condition explanation at a tick.",
            """{"type":"object","properties":{"document":{"type":"string"},"stateId":{"type":"string"},"transitionId":{"type":"string"},"maskId":{"type":"string"},"socketId":{"type":"string"},"tick":{"type":"integer"},"script":{"type":"object"},"scriptJson":{"type":"string"}},"required":["document"],"additionalProperties":false}"""),
        ("anim.commit", "anim.commit",
            "Commit one atomic scoped animation controller transaction with optimistic revision and idempotent requestId.",
            """{"type":"object","properties":{"document":{"type":"string"},"expectedRevision":{"type":"integer"},"requestId":{"type":"string"},"summary":{"type":"string"},"operations":{"type":"array"},"scope":{"type":"object"}},"required":["document","expectedRevision","requestId","operations"],"additionalProperties":false}"""),
        ("anim.undo", "anim.undo",
            "Selectively undo an animation controller transaction via forward-revision inverse without reverting unrelated edits.",
            """{"type":"object","properties":{"document":{"type":"string"},"expectedRevision":{"type":"integer"},"requestId":{"type":"string"},"targetRevision":{"type":"integer"},"actorFilter":{"type":"string"}},"required":["document","expectedRevision","requestId"],"additionalProperties":false}"""),
        ("anim.redo", "anim.redo",
            "Redo a previously undone animation controller transaction via forward-revision replay.",
            """{"type":"object","properties":{"document":{"type":"string"},"expectedRevision":{"type":"integer"},"requestId":{"type":"string"},"targetRevision":{"type":"integer"},"actorFilter":{"type":"string"}},"required":["document","expectedRevision","requestId"],"additionalProperties":false}"""),
        ("anim.save", "anim.save",
            "Atomically save one animation controller document to disk (never implicit on commit).",
            """{"type":"object","properties":{"document":{"type":"string"},"path":{"type":"string"},"forceOverwrite":{"type":"boolean"}},"required":["document"],"additionalProperties":false}"""),
    ];

    internal static ImmutableArray<Tool> Tools { get; } = Specs.Select(static s => new Tool
    {
        Name = s.Name,
        Description = s.Description,
        InputSchema = JsonSerializer.Deserialize<JsonElement>(s.SchemaJson),
    }).ToImmutableArray();

    private static readonly Dictionary<string, string> MethodByTool =
        Specs.ToDictionary(static s => s.Name, static s => s.WireMethod, StringComparer.Ordinal);

    public AnimToolRegistry(IAnimMcpBackend backend) => _backend = backend;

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
                    if (req.Params is { Name: { } name } && MethodByTool.ContainsKey(name))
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
        if (request is null || string.IsNullOrEmpty(request.Name) || !MethodByTool.TryGetValue(request.Name, out string? wireMethod))
            return MakeError($"Unknown Animation tool '{request?.Name}'.");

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
            bool forceAiActor = toolName is "anim.commit" or "anim.undo" or "anim.redo" or "anim.save" or "anim.preview_diff" or "anim.compare";
            if (arguments is not null)
            {
                foreach (var kv in arguments)
                {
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
