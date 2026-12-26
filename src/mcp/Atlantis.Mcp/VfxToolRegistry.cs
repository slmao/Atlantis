using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Vfx.Authoring;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Atlantis.Mcp;

internal interface IVfxMcpBackend : IDisposable
{
    string Dispatch(string wireMethod, JsonElement parameters);
}

// Loopback TCP client forwarding vfx.* MCP calls to a live Editor VfxAuthoringServer.
internal sealed class LoopbackVfxMcpBackend : IVfxMcpBackend
{
    private readonly VfxAuthoringClient _client;
    private readonly object _gate = new();

    public LoopbackVfxMcpBackend(VfxSessionDiscovery discovery) => _client = new VfxAuthoringClient(discovery);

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

// Headless single-writer directory backend for --vfx-dir without requiring an open desktop Editor.
internal sealed class LocalDirectoryVfxMcpBackend : IVfxMcpBackend
{
    private readonly VfxAuthoringSession _session = new();
    private readonly VfxAuthoringServer _server;
    private readonly VfxAuthoringClient _client;
    private readonly object _gate = new();

    public LocalDirectoryVfxMcpBackend(string vfxDir, VfxSessionPolicy? policy = null, string? catalogPath = null)
    {
        if (!Directory.Exists(vfxDir))
            throw new DirectoryNotFoundException($"VFX directory not found: {vfxDir}");

        _session.Policy = policy ?? new VfxSessionPolicy();
        foreach (string file in Directory.GetFiles(vfxDir, "*.vfx.json", SearchOption.AllDirectories)
                     .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase))
        {
            _ = _session.OpenFile(file);
        }
        if (_session.DocumentIds.Count == 0)
        {
            _ = _session.CreateFromTemplate("impact_metal");
        }

        string projectRoot = VfxAuthoringServer.InferProjectRoot(vfxDir) ?? Path.GetFullPath(vfxDir);
        string? resolvedCatalog = !string.IsNullOrWhiteSpace(catalogPath) ? Path.GetFullPath(catalogPath) : null;
        _server = new VfxAuthoringServer(_session, projectRoot: projectRoot, catalogPath: resolvedCatalog);
        _client = new VfxAuthoringClient(_server.Discovery);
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

// Closed 10-tool vfx.* MCP tier (Spec 0291 R5 / Spec 0319 / ADR 0353): mode-gated beside 3D, UI, and Anim registries.
internal sealed class VfxToolRegistry
{
    private readonly IVfxMcpBackend _backend;

    private static readonly (string Name, string WireMethod, string Description, string SchemaJson)[] Specs =
    [
        ("vfx.describe", "vfx.describe",
            "Inspect active VFX document, emitters (including texture/flipbook/soft-fade/mesh/ribbon settings), module descriptors, units, locks, revision, pending proposal, templates, and policy.",
            """{"type":"object","properties":{"documentId":{"type":"string"}},"additionalProperties":false}"""),
        ("vfx.create", "vfx.create",
            "Create a new unsaved VFX document from a registered template (impact_metal, gpu_ember_storm, firework_burst, arcane_vortex, custom_mesh_barrage, ribbon_trail, debris_shatter, muzzle_flash, smoke_column, fire_loop, blank).",
            """{"type":"object","properties":{"template":{"type":"string"},"documentId":{"type":"string"}},"additionalProperties":false}"""),
        ("vfx.propose", "vfx.propose",
            "Validate and stage a typed candidate edit group (numeric or string textureAssetPath/textureAssetGuid/customMeshAssetGuid ops) on an isolated copy without mutating the active draft.",
            """{"type":"object","properties":{"documentId":{"type":"string"},"expectedRevision":{"type":"integer"},"requestId":{"type":"string"},"summary":{"type":"string"},"ops":{"type":"array"},"scope":{"type":"object"}},"required":["expectedRevision","requestId","ops"],"additionalProperties":false}"""),
        ("vfx.validate", "vfx.validate",
            "Run structure, bounds, capacity, mobile budget, and optional real project texture/catalog/tier validation diagnostics on the active VFX draft.",
            """{"type":"object","properties":{"documentId":{"type":"string"},"checkProjectAssets":{"type":"boolean"},"targetTier":{"type":"string","enum":["desktop","mobile"]},"catalogPath":{"type":"string"}},"additionalProperties":false}"""),
        ("vfx.preview", "vfx.preview",
            "Run deterministic 60 Hz CPU simulation and return keyframe counts, particle-ticks, Desktop/Mobile overdraw budgets, texture bindings, and draft-vs-candidate trajectory invariance.",
            """{"type":"object","properties":{"documentId":{"type":"string"},"maxTick":{"type":"integer"},"seed":{"type":"integer"},"includeCandidate":{"type":"boolean"}},"additionalProperties":false}"""),
        ("vfx.review", "vfx.review",
            "Accept or reject a staged VFX candidate proposal (re-checks revision and write authorization).",
            """{"type":"object","properties":{"documentId":{"type":"string"},"proposalId":{"type":"string"},"accept":{"type":"boolean"}},"required":["accept"],"additionalProperties":false}"""),
        ("vfx.history", "vfx.history",
            "List VFX edit transactions or perform undo, redo, or forward-revision selectiveUndo with overlap policy.",
            """{"type":"object","properties":{"documentId":{"type":"string"},"action":{"type":"string"},"transactionId":{"type":"string"},"overlapPolicy":{"type":"string"}},"additionalProperties":false}"""),
        ("vfx.save", "vfx.save",
            "Atomically save the active VFX document to disk (checks AI save policy, shared-template guard, and external disk modification).",
            """{"type":"object","properties":{"documentId":{"type":"string"},"path":{"type":"string"}},"additionalProperties":false}"""),
        ("vfx.list_assets", "vfx.listAssets",
            "Read-only discovery of project .png/.atex VFX textures (dimensions, format, mipCount, validity, catalog GUID) and catalog type=mesh StaticMeshes.",
            """{"type":"object","properties":{"kind":{"type":"string","enum":["all","texture","mesh"]},"catalogPath":{"type":"string"}},"additionalProperties":false}"""),
        ("vfx.package", "vfx.package",
            "Run project-level VFX directory validation (read-only), isolated package release-check (read-only), or AllowAiDiskSave-gated path-jailed package build.",
            """{"type":"object","properties":{"action":{"type":"string","enum":["validate","build","releaseCheck"]},"targetTier":{"type":"string","enum":["desktop","mobile"]},"outputDir":{"type":"string"},"packageDir":{"type":"string"},"catalogPath":{"type":"string"},"cookedCatalogPath":{"type":"string"}},"required":["action"],"additionalProperties":false}"""),
    ];

    internal static ImmutableArray<Tool> Tools { get; } = Specs.Select(static s => new Tool
    {
        Name = s.Name,
        Description = s.Description,
        InputSchema = JsonSerializer.Deserialize<JsonElement>(s.SchemaJson),
    }).ToImmutableArray();

    private static readonly Dictionary<string, string> MethodByTool =
        Specs.ToDictionary(static s => s.Name, static s => s.WireMethod, StringComparer.Ordinal);

    public VfxToolRegistry(IVfxMcpBackend backend) => _backend = backend;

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
            return MakeError($"Unknown VFX tool '{request?.Name}'.");

        try
        {
            using JsonDocument argsDoc = BuildParametersDocument(request.Arguments);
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

    private static CallToolResult MakeError(string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = message }],
    };
}
