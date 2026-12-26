using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Atlantis.Vfx.Authoring;

public sealed record VfxSessionDiscovery(
    string Protocol,
    int Port,
    string Token,
    string? ProjectRoot,
    string? DiscoveryPath,
    string? CatalogPath = null);

// Loopback TCP single-writer co-authoring server (atlantis.vfx.authoring/1) mirroring UiAuthoringServer & AnimationAuthoringServer (Spec 0291 R5 / Spec 0319).
public sealed class VfxAuthoringServer : IDisposable
{
    public const string ProtocolVersion = "atlantis.vfx.authoring/1";

    public static readonly string[] AvailableTemplates =
    [
        "impact_metal",
        "gpu_ember_storm",
        "firework_burst",
        "arcane_vortex",
        "custom_mesh_barrage",
        "ribbon_trail",
        "debris_shatter",
        "muzzle_flash",
        "smoke_column",
        "fire_loop",
        "blank",
    ];

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly VfxAuthoringSession _session;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _acceptThread;
    private readonly string _token;
    private readonly string? _projectRoot;
    private readonly string? _catalogPath;
    private readonly string? _discoveryPath;
    private bool _disposed;

    public VfxSessionDiscovery Discovery { get; }
    public event Action? SessionMutated;

    public VfxAuthoringServer(
        VfxAuthoringSession session,
        string? projectRoot = null,
        string? discoveryPath = null,
        string? catalogPath = null)
    {
        _session = session;
        _token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _projectRoot = string.IsNullOrWhiteSpace(projectRoot) ? null : Path.GetFullPath(projectRoot);
        _catalogPath = string.IsNullOrWhiteSpace(catalogPath) ? null : Path.GetFullPath(catalogPath);
        _discoveryPath = discoveryPath;
        Discovery = new VfxSessionDiscovery(ProtocolVersion, port, _token, _projectRoot, discoveryPath, _catalogPath);

        if (!string.IsNullOrWhiteSpace(discoveryPath))
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(discoveryPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(discoveryPath, JsonSerializer.Serialize(Discovery, JsonOpts), Encoding.UTF8);
        }

        _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "Atlantis.VfxAuthoringServer" };
        _acceptThread.Start();
    }

    public static VfxSessionDiscovery LoadDiscoveryFile(string path)
    {
        string text = File.ReadAllText(path, Encoding.UTF8);
        return JsonSerializer.Deserialize<VfxSessionDiscovery>(text, JsonOpts)
               ?? throw new InvalidDataException($"Invalid VFX session discovery file: {path}");
    }

    // Spec 0319 R4: Infers a project root from a subdirectory or file path by walking up for atlantis.project.json or assets/.
    public static string? InferProjectRoot(string? directoryOrFilePath)
    {
        if (string.IsNullOrWhiteSpace(directoryOrFilePath)) return null;
        string full = Path.GetFullPath(directoryOrFilePath);
        DirectoryInfo? dir = File.Exists(full) ? new FileInfo(full).Directory : new DirectoryInfo(full);
        for (int i = 0; dir is not null && i < 6; ++i, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "atlantis.project.json")) ||
                Directory.Exists(Path.Combine(dir.FullName, "assets")))
            {
                return dir.FullName;
            }
        }
        return Directory.Exists(full) ? full : Path.GetDirectoryName(full);
    }

    private void AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = _listener.AcceptTcpClient();
            }
            catch (SocketException) { break; }
            catch (ObjectDisposedException) { break; }

            var worker = new Thread(() => HandleClient(client)) { IsBackground = true };
            worker.Start();
        }
    }

    private void HandleClient(TcpClient client)
    {
        using (client)
        using (NetworkStream stream = client.GetStream())
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true })
        {
            while (!_cts.IsCancellationRequested)
            {
                string? line;
                try { line = reader.ReadLine(); }
                catch { break; }
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                string response = DispatchLine(line);
                try { writer.WriteLine(response); }
                catch { break; }
            }
        }
    }

    public string DispatchLine(string requestLine)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(requestLine);
            JsonElement root = doc.RootElement;
            string token = root.TryGetProperty("token", out JsonElement tEl) ? tEl.GetString() ?? "" : "";
            if (!string.Equals(token, _token, StringComparison.Ordinal))
            {
                return JsonSerializer.Serialize(new { ok = false, errorCode = "Unauthorized", message = "Invalid session token." }, JsonOpts);
            }
            string method = root.TryGetProperty("method", out JsonElement mEl) ? mEl.GetString() ?? "" : "";
            JsonElement args = root.TryGetProperty("params", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.Object
                ? pEl
                : default;

            string response = DispatchMethod(method, args, out bool mutated);
            if (mutated)
            {
                SessionMutated?.Invoke();
            }
            return response;
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, errorCode = "BadRequest", message = ex.Message }, JsonOpts);
        }
    }

    private string DispatchMethod(string method, JsonElement args, out bool mutated)
    {
        mutated = false;
        string? docId = TryGetString(args, "documentId") ?? TryGetString(args, "document");
        switch (method)
        {
            case "vfx.describe":
            {
                bool found = _session.TryGetDocumentDetails(docId, out string sessionId, out VfxEffectDocument doc, out int rev, out string? path, out VfxProposalRecord? staged, out bool isDirty);
                string? effRoot = ResolveEffectiveProjectRoot(path);
                string? effCatalog = ResolveEffectiveCatalogPath(null, effRoot);
                if (!found)
                {
                    return JsonSerializer.Serialize(new
                    {
                        ok = true,
                        protocol = ProtocolVersion,
                        projectRoot = effRoot,
                        catalogPath = effCatalog,
                        availableTemplates = AvailableTemplates,
                        openDocuments = _session.DocumentIds,
                        modules = VfxModuleRegistry.Modules,
                        policy = _session.Policy,
                        policyAuthority = "session",
                    }, JsonOpts);
                }
                return JsonSerializer.Serialize(new
                {
                    ok = true,
                    protocol = ProtocolVersion,
                    projectRoot = effRoot,
                    catalogPath = effCatalog,
                    availableTemplates = AvailableTemplates,
                    documentId = sessionId,
                    sourceDocumentId = doc.Id,
                    assetGuid = doc.AssetGuid,
                    displayName = doc.DisplayName,
                    canonicalPath = path,
                    revision = rev,
                    isDirty,
                    semanticHash = doc.ComputeSemanticHash(),
                    tickHz = doc.TickHz,
                    seed = doc.Seed,
                    isReadOnly = doc.IsReadOnly,
                    readOnlyReason = doc.ReadOnlyReason,
                    isSharedTemplate = doc.IsSharedTemplate,
                    openDocuments = _session.DocumentIds,
                    emitters = doc.Emitters.Select(e => new
                    {
                        id = e.Id,
                        displayName = e.DisplayName,
                        enabled = e.Enabled,
                        aiLocked = e.AiLocked,
                        aiEditableFields = e.AiEditableFields,
                        renderMode = e.RenderMode,
                        blendMode = e.BlendMode,
                        proceduralShape = e.ProceduralShape,
                        simulationTier = e.SimulationTier,
                        count = e.BurstCount,
                        lifeTicks = e.LifeTicksMax,
                        lifeTicksMin = e.LifeTicksMin,
                        lifeTicksMax = e.LifeTicksMax,
                        capacity = e.Capacity,
                        speedMin = e.SpeedMin,
                        speedMax = e.SpeedMax,
                        sizeMin = e.SizeMin,
                        sizeMax = e.SizeMax,
                        hdrIntensity = e.HdrIntensity,
                        drag = e.Drag,
                        gravityY = e.Gravity[1],
                        textureAssetPath = e.TextureAssetPath,
                        textureAssetGuid = e.TextureAssetGuid,
                        textureSlotIndex = e.TextureSlotIndex,
                        textureNearestFilter = e.TextureNearestFilter,
                        flipbookCols = e.FlipbookCols,
                        flipbookRows = e.FlipbookRows,
                        flipbookFps = e.FlipbookFps,
                        flipbookBlend = e.FlipbookBlend,
                        softFadeMeters = e.SoftFadeMeters,
                        customMeshAssetGuid = e.CustomMeshAssetGuid,
                        ribbonWidth = e.RibbonWidth,
                        lightingInfluence = e.LightingInfluence,
                        fogInfluence = e.FogInfluence,
                    }),
                    pendingProposal = staged is null ? null : new
                    {
                        staged.ProposalId,
                        staged.BaseRevision,
                        staged.RequestId,
                        staged.CandidateHash,
                        staged.Changes,
                        staged.Status,
                    },
                    modules = VfxModuleRegistry.Modules,
                    policy = _session.Policy,
                    policyAuthority = "session",
                    capabilities = new { simulate = true, render = false, avfxCompile = true, listAssets = true, package = true },
                }, JsonOpts);
            }

            case "vfx.create":
            {
                string template = TryGetString(args, "template") ?? "impact_metal";
                string? newId = TryGetString(args, "documentId") ?? TryGetString(args, "id");
                VfxOperationResult createRes = _session.TryCreateFromTemplate(template, newId, savePath: null, actor: VfxActorKind.Agent);
                if (!createRes.Ok || createRes.DocumentId is null)
                {
                    return JsonSerializer.Serialize(createRes, JsonOpts);
                }
                mutated = true;
                _session.TryGetDocument(createRes.DocumentId, out VfxEffectDocument created, out int createdRev, out _, out _);
                return JsonSerializer.Serialize(new
                {
                    ok = true,
                    documentId = createRes.DocumentId,
                    assetGuid = created.AssetGuid,
                    revision = createdRev,
                    semanticHash = createRes.SemanticHash,
                    emitterIds = created.Emitters.Select(e => e.Id).ToArray(),
                }, JsonOpts);
            }

            case "vfx.validate":
            {
                bool checkAssets = TryGetBool(args, "checkProjectAssets") ?? false;
                string targetTier = TryGetString(args, "targetTier") ?? "desktop";
                if (!checkAssets)
                {
                    VfxOperationResult res = _session.ValidateDocument(docId);
                    return JsonSerializer.Serialize(res, JsonOpts);
                }
                _session.TryGetDocumentDetails(docId, out _, out _, out _, out string? docPath, out _, out _);
                string? effRoot = ResolveEffectiveProjectRoot(docPath);
                string? effCat = ResolveEffectiveCatalogPath(TryGetString(args, "catalogPath"), effRoot);
                VfxOperationResult fullRes = _session.ValidateDocumentWithProjectAssets(docId, effRoot, effCat, targetTier);
                return JsonSerializer.Serialize(fullRes, JsonOpts);
            }

            case "vfx.propose":
            {
                int expectedRev = TryGetInt(args, "expectedRevision") ?? -1;
                string reqId = TryGetString(args, "requestId") ?? "";
                string? summary = TryGetString(args, "summary");
                List<VfxEditOp> ops = ParseOps(args);
                VfxScope? scope = ParseScope(args);
                VfxOperationResult res = _session.Propose(docId, expectedRev, reqId, ops, VfxActorKind.Agent, scope, summary);
                if (res.Ok) mutated = true;
                return JsonSerializer.Serialize(res, JsonOpts);
            }

            case "vfx.preview":
            {
                if (!_session.TryGetDocumentDetails(docId, out string sessionId, out VfxEffectDocument doc, out int rev, out _, out VfxProposalRecord? staged, out _))
                {
                    return JsonSerializer.Serialize(new { ok = false, errorCode = "DocumentNotFound", message = "Document not found." }, JsonOpts);
                }

                int rawMaxTick = TryGetInt(args, "maxTick") ?? 72;
                if (rawMaxTick < 0 || rawMaxTick > 36000)
                {
                    return JsonSerializer.Serialize(new { ok = false, errorCode = "InvalidValue", message = "maxTick must be between 0 and 36000." }, JsonOpts);
                }
                uint maxTick = (uint)rawMaxTick;

                uint? seed = null;
                if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("seed", out JsonElement seedEl) && seedEl.ValueKind != JsonValueKind.Null)
                {
                    if (seedEl.ValueKind != JsonValueKind.Number || !seedEl.TryGetInt64(out long sLong) || sLong < 0 || sLong > uint.MaxValue)
                    {
                        return JsonSerializer.Serialize(new { ok = false, errorCode = "InvalidValue", message = "seed must be an unsigned 32-bit integer." }, JsonOpts);
                    }
                    seed = (uint)sLong;
                }

                bool includeCandidate = staged is not null;
                if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("includeCandidate", out JsonElement icEl))
                {
                    if (icEl.ValueKind == JsonValueKind.True) includeCandidate = true;
                    else if (icEl.ValueKind == JsonValueKind.False) includeCandidate = false;
                    else if (icEl.ValueKind != JsonValueKind.Null)
                    {
                        return JsonSerializer.Serialize(new { ok = false, errorCode = "InvalidValue", message = "includeCandidate must be a boolean." }, JsonOpts);
                    }
                }

                int[] keyframes = [0, 6, 10, 35, 36, 54, 72];
                VfxSimulationSummary draftSummary = VfxCpuSimulator.Simulate(doc, maxTick, keyframes, seed);
                VfxSimulationSummary? candidateSummary = includeCandidate && staged is not null
                    ? VfxCpuSimulator.Simulate(staged.CandidateDocument, maxTick, keyframes, seed)
                    : null;

                bool? flashUnchanged = candidateSummary is null
                    ? null
                    : CompareEmitterTrajectories(doc, staged!.CandidateDocument, draftSummary, candidateSummary, "flash", [0]);
                bool? sparksUnchanged = candidateSummary is null
                    ? null
                    : CompareEmitterTrajectories(doc, staged!.CandidateDocument, draftSummary, candidateSummary, "sparks", [10, 35]);

                return JsonSerializer.Serialize(new
                {
                    ok = true,
                    mode = "simulate",
                    documentId = sessionId,
                    revision = rev,
                    draft = FormatSummary(draftSummary),
                    draftBudget = FormatBudget(doc, draftSummary),
                    candidate = candidateSummary is null ? null : FormatSummary(candidateSummary),
                    candidateBudget = candidateSummary is null ? null : FormatBudget(staged!.CandidateDocument, candidateSummary),
                    textureBindings = FormatTextureBindings(doc),
                    proposalId = includeCandidate ? staged?.ProposalId : null,
                    candidateHash = includeCandidate ? staged?.CandidateHash : null,
                    flashTrajectoryIdentical = flashUnchanged,
                    sparksTrajectoryIdentical = sparksUnchanged,
                    gpuTimingStatus = "Unknown (CPU simulate mode; run Vulkan render verification for GPU time)",
                }, JsonOpts);
            }

            case "vfx.review":
            {
                string? proposalId = TryGetString(args, "proposalId");
                bool accept = args.ValueKind == JsonValueKind.Object &&
                              args.TryGetProperty("accept", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.True;
                VfxOperationResult res = _session.Review(docId, proposalId, accept, VfxActorKind.Agent);
                if (res.Ok) mutated = true;
                return JsonSerializer.Serialize(res, JsonOpts);
            }

            case "vfx.history":
            {
                string action = TryGetString(args, "action") ?? "list";
                if (action == "undo")
                {
                    VfxOperationResult res = _session.UndoLast(docId, VfxActorKind.Agent);
                    if (res.Ok) mutated = true;
                    return JsonSerializer.Serialize(res, JsonOpts);
                }
                if (action == "redo")
                {
                    VfxOperationResult res = _session.Redo(docId, VfxActorKind.Agent);
                    if (res.Ok) mutated = true;
                    return JsonSerializer.Serialize(res, JsonOpts);
                }
                if (action == "selectiveUndo")
                {
                    string txId = TryGetString(args, "transactionId") ?? "";
                    string policyText = TryGetString(args, "overlapPolicy") ?? "abort";
                    VfxSelectiveUndoPolicy policy = policyText.ToLowerInvariant() switch
                    {
                        "preserve" or "preservehumanoverlap" => VfxSelectiveUndoPolicy.PreserveHumanOverlap,
                        "force" or "forcerevertall" => VfxSelectiveUndoPolicy.ForceRevertAll,
                        _ => VfxSelectiveUndoPolicy.AbortOnOverlap,
                    };
                    VfxOperationResult res = _session.SelectiveUndo(docId, txId, policy, VfxActorKind.Agent);
                    if (res.Ok) mutated = true;
                    return JsonSerializer.Serialize(res, JsonOpts);
                }
                IReadOnlyList<VfxHistoryTransaction> history = _session.GetHistory(docId);
                return JsonSerializer.Serialize(new { ok = true, transactions = history }, JsonOpts);
            }

            case "vfx.save":
            {
                string? path = TryGetString(args, "path");
                VfxSaveResult res = _session.Save(docId, path, VfxActorKind.Agent);
                if (res.Ok) mutated = true;
                return JsonSerializer.Serialize(res, JsonOpts);
            }

            case "vfx.listAssets":
                return HandleListAssets(args);

            case "vfx.package":
                return HandlePackage(args);

            default:
                return JsonSerializer.Serialize(new { ok = false, errorCode = "UnknownMethod", message = $"Unknown method '{method}'." }, JsonOpts);
        }
    }

    // Spec 0319 R2: Read-only project .png/.atex texture and catalog type=mesh discovery.
    private string HandleListAssets(JsonElement args)
    {
        string kind = (TryGetString(args, "kind") ?? "all").Trim().ToLowerInvariant();
        if (kind is not ("all" or "texture" or "mesh"))
        {
            return JsonSerializer.Serialize(new
            {
                ok = false,
                errorCode = "InvalidValue",
                message = $"Unsupported asset kind '{kind}'. Expected 'all', 'texture', or 'mesh'.",
            }, JsonOpts);
        }

        _session.TryGetDocumentDetails(null, out _, out _, out _, out string? activePath, out _, out _);
        string? effRoot = ResolveEffectiveProjectRoot(activePath);
        string? rawCatalogOverride = TryGetString(args, "catalogPath");
        if (!TryResolveCatalogPath(effRoot, rawCatalogOverride, out string? resolvedCatalog, out string? catErr))
        {
            return JsonSerializer.Serialize(new { ok = false, errorCode = "InvalidPath", message = catErr }, JsonOpts);
        }

        var textures = new List<object>();
        if (kind is "all" or "texture")
        {
            IReadOnlyList<VfxProjectTextureEntry> discovered = VfxCatalogAssetBrowser.DiscoverProjectTextures(effRoot, resolvedCatalog);
            var seenFull = new HashSet<string>(PathComparer);
            foreach (VfxProjectTextureEntry t in discovered)
            {
                string full = Path.GetFullPath(t.FullFilePath);
                seenFull.Add(full);
                int mipCount = 1;
                long fileBytes = 0;
                try
                {
                    byte[] raw = File.ReadAllBytes(full);
                    fileBytes = raw.Length;
                    if (VfxTextureCodec.TryInspect(raw, full, out VfxTextureInfo? info, out _, out _) && info is not null)
                    {
                        mipCount = info.MipCount;
                    }
                }
                catch
                {
                    fileBytes = 0;
                }
                textures.Add(new
                {
                    relativePath = t.RelativePath,
                    catalogGuid = t.CatalogGuid,
                    format = t.Format,
                    width = t.Width,
                    height = t.Height,
                    mipCount,
                    bytes = fileBytes,
                    valid = true,
                    errorCode = (string?)null,
                });
            }

            // Surface unreadable or unsupported (e.g., BC7 .atex) textures under project VFX/texture roots with valid=false.
            if (effRoot is not null && Directory.Exists(effRoot))
            {
                string[] scanRoots =
                [
                    Path.Combine(effRoot, "assets", "vfx"),
                    Path.Combine(effRoot, "assets", "textures"),
                    Path.Combine(effRoot, "content", "vfx"),
                    Path.Combine(effRoot, "content", "textures"),
                ];
                var invalidCandidates = new List<string>();
                foreach (string root in scanRoots)
                {
                    if (!Directory.Exists(root)) continue;
                    foreach (string file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                    {
                        if (!VfxTextureCodec.IsSupportedTextureFileName(file)) continue;
                        string full = Path.GetFullPath(file);
                        if (seenFull.Add(full)) invalidCandidates.Add(full);
                    }
                }
                invalidCandidates.Sort(StringComparer.OrdinalIgnoreCase);
                foreach (string full in invalidCandidates)
                {
                    try
                    {
                        byte[] raw = File.ReadAllBytes(full);
                        bool ok = VfxTextureCodec.TryInspect(raw, full, out VfxTextureInfo? info, out string? errCode, out _);
                        string rel = Path.GetRelativePath(effRoot, full).Replace('\\', '/');
                        textures.Add(new
                        {
                            relativePath = rel,
                            catalogGuid = (string?)null,
                            format = info?.Format ?? Path.GetExtension(full).TrimStart('.').ToLowerInvariant(),
                            width = info?.Width ?? 0,
                            height = info?.Height ?? 0,
                            mipCount = info?.MipCount ?? 0,
                            bytes = raw.Length,
                            valid = ok,
                            errorCode = ok ? null : (errCode ?? "InvalidTextureAsset"),
                        });
                    }
                    catch
                    {
                        string rel = Path.GetRelativePath(effRoot, full).Replace('\\', '/');
                        textures.Add(new
                        {
                            relativePath = rel,
                            catalogGuid = (string?)null,
                            format = Path.GetExtension(full).TrimStart('.').ToLowerInvariant(),
                            width = 0,
                            height = 0,
                            mipCount = 0,
                            bytes = 0,
                            valid = false,
                            errorCode = "IoFailed",
                        });
                    }
                }
            }
        }

        var meshes = new List<object>();
        if (kind is "all" or "mesh" && resolvedCatalog is not null && File.Exists(resolvedCatalog))
        {
            foreach (VfxCatalogAssetEntry m in VfxCatalogAssetBrowser.LoadMeshes(resolvedCatalog))
            {
                meshes.Add(new { guid = m.Guid, path = m.Path, displayName = m.DisplayName });
            }
        }

        return JsonSerializer.Serialize(new
        {
            ok = true,
            projectRoot = effRoot,
            catalogPath = resolvedCatalog,
            kind,
            textures,
            meshes,
        }, JsonOpts);
    }

    // Spec 0319 R3: Project-level VFX validate, isolated releaseCheck (read-only), and policy-gated path-jailed build.
    private string HandlePackage(JsonElement args)
    {
        string rawAction = (TryGetString(args, "action") ?? "").Trim();
        string action = rawAction.ToLowerInvariant() switch
        {
            "validate" => "validate",
            "build" => "build",
            "releasecheck" or "release_check" => "releaseCheck",
            _ => "",
        };
        if (string.IsNullOrEmpty(action))
        {
            return JsonSerializer.Serialize(new
            {
                ok = false,
                errorCode = "InvalidValue",
                message = $"Unsupported package action '{rawAction}'. Expected 'validate', 'build', or 'releaseCheck'.",
            }, JsonOpts);
        }

        string targetTier = (TryGetString(args, "targetTier") ?? "desktop").Trim().ToLowerInvariant();
        if (targetTier is not ("desktop" or "mobile"))
        {
            return JsonSerializer.Serialize(new
            {
                ok = false,
                errorCode = "InvalidValue",
                message = $"Unsupported targetTier '{targetTier}'. Expected 'desktop' or 'mobile'.",
            }, JsonOpts);
        }

        _session.TryGetDocumentDetails(null, out _, out _, out _, out string? activePath, out _, out _);
        string? effRoot = ResolveEffectiveProjectRoot(activePath);
        if (effRoot is null || !Directory.Exists(effRoot))
        {
            return JsonSerializer.Serialize(new
            {
                ok = false,
                errorCode = "NoProjectRoot",
                message = "No project root directory is bound to this VFX session.",
            }, JsonOpts);
        }

        if (!TryResolveCatalogPath(effRoot, TryGetString(args, "catalogPath"), out string? resolvedCatalog, out string? catErr))
        {
            return JsonSerializer.Serialize(new { ok = false, errorCode = "InvalidPath", message = catErr }, JsonOpts);
        }
        if (!TryResolveCatalogPath(effRoot, TryGetString(args, "cookedCatalogPath"), out string? resolvedCookedCatalog, out string? cookedCatErr))
        {
            return JsonSerializer.Serialize(new { ok = false, errorCode = "InvalidPath", message = cookedCatErr }, JsonOpts);
        }

        if (action == "validate")
        {
            VfxDirectoryValidationResult val = VfxPackageBuilder.ValidateDirectory(
                effRoot, resolvedCatalog, resolvedCookedCatalog, targetTier: targetTier);
            return JsonSerializer.Serialize(new
            {
                ok = val.Ok,
                errorCode = val.Ok ? null : "ValidationFailed",
                action = "validate",
                projectRoot = effRoot,
                catalogPath = val.CatalogPath,
                targetTier = val.TargetTier,
                totalAssets = val.TotalAssets,
                passedAssets = val.PassedAssets,
                failedAssets = val.FailedAssets,
                errors = val.Errors,
                warnings = val.Warnings,
            }, JsonOpts);
        }

        if (action == "releaseCheck")
        {
            string? rawPkgDir = TryGetString(args, "packageDir");
            if (!string.IsNullOrWhiteSpace(rawPkgDir))
            {
                if (!TryResolveContainedPath(effRoot, rawPkgDir, allowRoot: true, out string resolvedPkgDir) ||
                    !Directory.Exists(resolvedPkgDir))
                {
                    return JsonSerializer.Serialize(new
                    {
                        ok = false,
                        errorCode = "InvalidPath",
                        message = $"packageDir '{rawPkgDir}' must exist inside projectRoot '{effRoot}'.",
                    }, JsonOpts);
                }
                VfxReleaseCheckReport iso = VfxPackageBuilder.VerifyIsolatedPackage(
                    resolvedPkgDir, targetTier, resolvedCookedCatalog);
                return JsonSerializer.Serialize(new
                {
                    ok = iso.Ok,
                    errorCode = iso.Ok ? null : "ReleaseCheckFailed",
                    action = "releaseCheck",
                    mode = iso.Mode,
                    targetTier = iso.TargetTier,
                    targetDirectory = iso.TargetDirectory,
                    dependencyDigest = iso.DependencyDigest,
                    totalEffects = iso.TotalEffects,
                    verifiedEffects = iso.VerifiedEffects,
                    meshDependencyCount = iso.MeshDependencyCount,
                    textureSlotDependencyCount = iso.TextureSlotDependencyCount,
                    errors = iso.Errors,
                    warnings = iso.Warnings,
                    effects = iso.Effects,
                }, JsonOpts);
            }

            VfxDirectoryValidationResult dirVal = VfxPackageBuilder.ValidateDirectory(
                effRoot, resolvedCatalog, resolvedCookedCatalog, targetTier: targetTier);
            return JsonSerializer.Serialize(new
            {
                ok = dirVal.Ok,
                errorCode = dirVal.Ok ? null : "ReleaseCheckFailed",
                action = "releaseCheck",
                mode = "directory",
                targetTier = dirVal.TargetTier,
                targetDirectory = effRoot,
                totalEffects = dirVal.TotalAssets,
                verifiedEffects = dirVal.PassedAssets,
                errors = dirVal.Errors,
                warnings = dirVal.Warnings,
            }, JsonOpts);
        }

        // action == "build": disk-mutating operation gated by AllowAiDiskSave and strictly jailed inside projectRoot.
        if (!_session.Policy.AllowAiDiskSave)
        {
            return JsonSerializer.Serialize(new
            {
                ok = false,
                errorCode = "SaveNotAuthorized",
                message = "AI VFX package build requires explicit disk save authorization (AllowAiDiskSave / --vfx-allow-save).",
            }, JsonOpts);
        }

        string rawOutDir = TryGetString(args, "outputDir") ?? Path.Combine(".atlantis", "vfx_package_mcp");
        if (!TryResolveContainedPath(effRoot, rawOutDir, allowRoot: false, out string resolvedOutDir))
        {
            return JsonSerializer.Serialize(new
            {
                ok = false,
                errorCode = "InvalidPath",
                message = $"outputDir '{rawOutDir}' must resolve strictly inside projectRoot '{effRoot}'.",
            }, JsonOpts);
        }

        VfxPackageBuildResult built = VfxPackageBuilder.BuildPackage(
            effRoot, resolvedOutDir, resolvedCatalog, resolvedCookedCatalog, targetTier: targetTier);
        return JsonSerializer.Serialize(new
        {
            ok = built.Ok,
            errorCode = built.Ok ? null : "PackageBuildFailed",
            action = "build",
            outputDirectory = built.OutputDirectory,
            targetTier = built.TargetTier,
            manifestPath = built.ManifestPath,
            dependenciesManifestPath = built.DependenciesManifestPath,
            dependencyDigest = built.DependencyDigest,
            manifest = built.Manifest,
            dependencies = built.Dependencies,
            errors = built.Errors,
            warnings = built.Warnings,
        }, JsonOpts);
    }

    private string? ResolveEffectiveProjectRoot(string? docPath)
    {
        if (!string.IsNullOrWhiteSpace(_projectRoot) && Directory.Exists(_projectRoot))
        {
            return _projectRoot;
        }
        return InferProjectRoot(docPath);
    }

    private string? ResolveEffectiveCatalogPath(string? overrideCatalog, string? projectRoot)
    {
        if (!string.IsNullOrWhiteSpace(overrideCatalog) && File.Exists(overrideCatalog))
            return Path.GetFullPath(overrideCatalog);
        if (!string.IsNullOrWhiteSpace(_catalogPath) && File.Exists(_catalogPath))
            return _catalogPath;
        if (!string.IsNullOrWhiteSpace(projectRoot))
        {
            string defaultCat = Path.Combine(projectRoot, "assets", "asset_catalog.txt");
            if (File.Exists(defaultCat)) return Path.GetFullPath(defaultCat);
        }
        return null;
    }

    private bool TryResolveCatalogPath(string? projectRoot, string? rawOverride, out string? resolvedCatalog, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(rawOverride))
        {
            resolvedCatalog = ResolveEffectiveCatalogPath(null, projectRoot);
            return true;
        }

        string candidate;
        if (Path.IsPathRooted(rawOverride))
        {
            candidate = Path.GetFullPath(rawOverride);
            bool matchesServerCat = _catalogPath is not null && string.Equals(candidate, _catalogPath, PathComparison);
            bool insideRoot = projectRoot is not null && TryResolveContainedPath(projectRoot, candidate, allowRoot: false, out _);
            if (!matchesServerCat && !insideRoot)
            {
                resolvedCatalog = null;
                errorMessage = $"Catalog path '{rawOverride}' is outside projectRoot '{projectRoot ?? "(none)"}'.";
                return false;
            }
        }
        else
        {
            if (projectRoot is null || !TryResolveContainedPath(projectRoot, rawOverride, allowRoot: false, out candidate))
            {
                resolvedCatalog = null;
                errorMessage = $"Catalog path '{rawOverride}' escapes projectRoot '{projectRoot ?? "(none)"}'.";
                return false;
            }
        }

        if (!File.Exists(candidate))
        {
            resolvedCatalog = null;
            errorMessage = $"Catalog file not found: '{rawOverride}'.";
            return false;
        }
        resolvedCatalog = candidate;
        return true;
    }

    public static bool TryResolveContainedPath(string projectRoot, string rawPath, bool allowRoot, out string resolvedFullPath)
    {
        resolvedFullPath = "";
        if (string.IsNullOrWhiteSpace(projectRoot) || string.IsNullOrWhiteSpace(rawPath)) return false;
        try
        {
            string fullRoot = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string candidate = Path.IsPathRooted(rawPath)
                ? Path.GetFullPath(rawPath)
                : Path.GetFullPath(Path.Combine(fullRoot, rawPath));
            string trimmedCandidate = candidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(trimmedCandidate, fullRoot, PathComparison))
            {
                if (!allowRoot) return false;
                resolvedFullPath = fullRoot;
                return true;
            }
            string rootPrefix = fullRoot + Path.DirectorySeparatorChar;
            if (!trimmedCandidate.StartsWith(rootPrefix, PathComparison)) return false;
            resolvedFullPath = trimmedCandidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool? CompareEmitterTrajectories(
        VfxEffectDocument draftDoc,
        VfxEffectDocument candidateDoc,
        VfxSimulationSummary draftSummary,
        VfxSimulationSummary candidateSummary,
        string emitterId,
        int[] probeTicks)
    {
        if (draftDoc.FindEmitter(emitterId) is null && candidateDoc.FindEmitter(emitterId) is null)
        {
            return null;
        }

        int comparedTicks = 0;
        foreach (int tick in probeTicks)
        {
            if (!draftSummary.KeyframeSnapshots.TryGetValue(tick, out VfxTickSnapshot? dSnap) ||
                !candidateSummary.KeyframeSnapshots.TryGetValue(tick, out VfxTickSnapshot? cSnap) ||
                dSnap is null || cSnap is null)
            {
                continue;
            }
            bool inDraft = dSnap.EmitterTrajectoryHashes.TryGetValue(emitterId, out ulong dHash);
            bool inCand = cSnap.EmitterTrajectoryHashes.TryGetValue(emitterId, out ulong cHash);
            if (!inDraft && !inCand)
            {
                continue;
            }
            comparedTicks++;
            if (!inDraft || !inCand || dHash != cHash)
            {
                return false;
            }
        }

        return comparedTicks > 0 ? true : null;
    }

    private static object FormatSummary(VfxSimulationSummary s) => new
    {
        s.DocumentId,
        s.SemanticHash,
        s.Seed,
        s.MaxTick,
        s.PeakLiveParticles,
        s.TotalCumulativeParticleTicks,
        s.CumulativeParticleTicksByEmitter,
        s.TotalSpawnRejected,
        s.RenderBackendStatus,
        keyframes = s.KeyframeSnapshots.OrderBy(k => k.Key).ToDictionary(
            k => k.Key.ToString(),
            k => new { k.Value.Tick, k.Value.TotalLive, k.Value.LiveByEmitter }),
    };

    private static object FormatBudget(VfxEffectDocument doc, VfxSimulationSummary s)
    {
        (double overdraw, int gpuCount, int customMeshCount, bool desktopPass, bool mobilePass) =
            VfxBatchVerifier.EvaluateBudget(doc, s);
        return new
        {
            peakLiveParticles = s.PeakLiveParticles,
            estimatedPeakOverdraw = overdraw,
            gpuComputeEmitterCount = gpuCount,
            customMeshEmitterCount = customMeshCount,
            desktopBudgetPass = desktopPass,
            mobileBudgetPass = mobilePass,
        };
    }

    private static object[] FormatTextureBindings(VfxEffectDocument doc) =>
        doc.Emitters.Select(static e => (object)new
        {
            emitterId = e.Id,
            proceduralShape = e.ProceduralShape,
            textureAssetPath = e.TextureAssetPath,
            textureAssetGuid = e.TextureAssetGuid,
            textureSlotIndex = e.TextureSlotIndex,
            textureNearestFilter = e.TextureNearestFilter,
            flipbookCols = e.FlipbookCols,
            flipbookRows = e.FlipbookRows,
            flipbookFps = e.FlipbookFps,
            flipbookBlend = e.FlipbookBlend,
            softFadeMeters = e.SoftFadeMeters,
        }).ToArray();

    private static List<VfxEditOp> ParseOps(JsonElement args)
    {
        var list = new List<VfxEditOp>();
        if (args.ValueKind != JsonValueKind.Object) return list;
        if (!args.TryGetProperty("ops", out JsonElement opsEl) && !args.TryGetProperty("operations", out opsEl))
            return list;
        if (opsEl.ValueKind != JsonValueKind.Array) return list;
        foreach (JsonElement item in opsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            string op = TryGetString(item, "op") ?? "set";
            string emitterId = TryGetString(item, "emitterId") ?? "";
            string field = TryGetString(item, "field") ?? "";
            string canonicalField = VfxModuleRegistry.CanonicalizeField(field);
            bool isStringField = VfxModuleRegistry.TryGetField(canonicalField, out VfxFieldDescriptor desc) &&
                                 desc.ValueType == "string";

            if (isStringField)
            {
                if (item.TryGetProperty("textValue", out JsonElement tvEl))
                {
                    if (tvEl.ValueKind == JsonValueKind.String)
                        list.Add(new VfxEditOp(op, emitterId, field, 0.0, tvEl.GetString()));
                    else if (tvEl.ValueKind == JsonValueKind.Null)
                        list.Add(new VfxEditOp(op, emitterId, field, 0.0, null));
                    else
                        list.Add(new VfxEditOp(op, emitterId, field, double.NaN, null));
                }
                else if (item.TryGetProperty("value", out JsonElement vEl))
                {
                    if (vEl.ValueKind == JsonValueKind.String)
                        list.Add(new VfxEditOp(op, emitterId, field, 0.0, vEl.GetString()));
                    else if (vEl.ValueKind == JsonValueKind.Null)
                        list.Add(new VfxEditOp(op, emitterId, field, 0.0, null));
                    else
                        list.Add(new VfxEditOp(op, emitterId, field, double.NaN, null));
                }
                else
                {
                    list.Add(new VfxEditOp(op, emitterId, field, double.NaN, null));
                }
                continue;
            }

            double val = item.TryGetProperty("value", out JsonElement numEl) && numEl.ValueKind == JsonValueKind.Number
                ? numEl.GetDouble()
                : double.NaN;
            list.Add(new VfxEditOp(op, emitterId, field, val));
        }
        return list;
    }

    private static VfxScope? ParseScope(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("scope", out JsonElement sEl) ||
            sEl.ValueKind != JsonValueKind.Object)
            return null;

        HashSet<string>? emitters = null;
        if (sEl.TryGetProperty("allowedEmitters", out JsonElement eEl) && eEl.ValueKind == JsonValueKind.Array)
        {
            emitters = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonElement x in eEl.EnumerateArray())
                if (x.ValueKind == JsonValueKind.String && x.GetString() is string s) emitters.Add(s);
        }
        HashSet<string>? fields = null;
        if (sEl.TryGetProperty("allowedFields", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.Array)
        {
            fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonElement x in fEl.EnumerateArray())
                if (x.ValueKind == JsonValueKind.String && x.GetString() is string s) fields.Add(VfxModuleRegistry.CanonicalizeField(s));
        }
        bool reqBudget = sEl.TryGetProperty("requireSmokeBudgetReduction", out JsonElement bEl) && bEl.ValueKind == JsonValueKind.True;
        return new VfxScope(emitters, fields, reqBudget);
    }

    private static string? TryGetString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static int? TryGetInt(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)
            ? v
            : null;

    private static bool? TryGetBool(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out JsonElement el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean()
            : null;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        if (!string.IsNullOrWhiteSpace(_discoveryPath))
        {
            try { if (File.Exists(_discoveryPath)) File.Delete(_discoveryPath); } catch { }
        }
        _cts.Dispose();
    }
}

public sealed class VfxAuthoringClient : IDisposable
{
    private readonly VfxSessionDiscovery _discovery;
    private TcpClient? _client;
    private StreamReader? _reader;
    private StreamWriter? _writer;

    public VfxAuthoringClient(VfxSessionDiscovery discovery) => _discovery = discovery;

    private void EnsureConnected()
    {
        if (_client is { Connected: true }) return;
        _client = new TcpClient();
        _client.Connect(IPAddress.Loopback, _discovery.Port);
        NetworkStream stream = _client.GetStream();
        _reader = new StreamReader(stream, Encoding.UTF8);
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
    }

    public string CallRaw(string method, Action<Utf8JsonWriter>? writeParams = null)
    {
        EnsureConnected();
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("token", _discovery.Token);
            w.WriteString("method", method);
            w.WritePropertyName("params");
            w.WriteStartObject();
            writeParams?.Invoke(w);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        string line = Encoding.UTF8.GetString(ms.ToArray());
        _writer!.WriteLine(line);
        return _reader!.ReadLine() ?? throw new IOException("VFX authoring server closed connection.");
    }

    public void Dispose()
    {
        _writer?.Dispose();
        _reader?.Dispose();
        _client?.Dispose();
    }
}
