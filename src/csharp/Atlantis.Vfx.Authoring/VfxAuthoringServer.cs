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
    string? DiscoveryPath);

// Loopback TCP single-writer co-authoring server (atlantis.vfx.authoring/1) mirroring UiAuthoringServer & AnimationAuthoringServer (Spec 0278 R5).
public sealed class VfxAuthoringServer : IDisposable
{
    public const string ProtocolVersion = "atlantis.vfx.authoring/1";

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
    private readonly string? _discoveryPath;
    private bool _disposed;

    public VfxSessionDiscovery Discovery { get; }
    public event Action? SessionMutated;

    public VfxAuthoringServer(VfxAuthoringSession session, string? projectRoot = null, string? discoveryPath = null)
    {
        _session = session;
        _token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _discoveryPath = discoveryPath;
        Discovery = new VfxSessionDiscovery(ProtocolVersion, port, _token, projectRoot, discoveryPath);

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
                if (!found)
                {
                    return JsonSerializer.Serialize(new
                    {
                        ok = true,
                        protocol = ProtocolVersion,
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
                    capabilities = new { simulate = true, render = false, avfxCompile = true },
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
                VfxOperationResult res = _session.ValidateDocument(docId);
                return JsonSerializer.Serialize(res, JsonOpts);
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
                    candidate = candidateSummary is null ? null : FormatSummary(candidateSummary),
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

            default:
                return JsonSerializer.Serialize(new { ok = false, errorCode = "UnknownMethod", message = $"Unknown method '{method}'." }, JsonOpts);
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
            double val = item.TryGetProperty("value", out JsonElement vEl) && vEl.ValueKind == JsonValueKind.Number
                ? vEl.GetDouble()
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
