using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Atlantis.Animation.Authoring;

public sealed record AnimSessionDiscovery(string Protocol, int Port, string Token, int Pid, string? ProjectRoot);

// Spec 0308 R1 / ADR 0342 D1: staged candidate proposal delivered from anim.compare (stageForReview=true) to Studio Review.
public sealed record AnimStagedProposalHandoff(
    string ProposalId,
    string DocumentId,
    ulong ExpectedRevision,
    AnimActorKind Actor,
    string Summary,
    IReadOnlyList<AnimOperation> Operations,
    IReadOnlyList<AnimDiffEntry> Diffs,
    AnimSimCompareReport? CompareReport);

// Loopback 127.0.0.1 single-writer JSON-lines server shared by Editor, CLI, and MCP (Spec 0277 A3 R3, ADR 0314).
public sealed class AnimationAuthoringServer : IDisposable
{
    public const string ProtocolId = "atlantis.anim.authoring/1";

    private readonly AnimationAuthoringSession _session;
    private readonly object _writerLock = new();
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly string _token;
    private readonly string? _discoveryPath;
    private readonly Task _acceptLoop;
    private bool _disposed;

    public AnimationAuthoringServer(
        AnimationAuthoringSession session,
        string? projectRoot = null,
        string? discoveryFilePath = null)
    {
        _session = session;
        _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _discoveryPath = discoveryFilePath;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Discovery = new AnimSessionDiscovery(ProtocolId, Port, _token, Environment.ProcessId, projectRoot);
        if (!string.IsNullOrWhiteSpace(_discoveryPath)) WriteDiscoveryFile(_discoveryPath, Discovery);
        _acceptLoop = Task.Run(AcceptClientsAsync);
    }

    public int Port { get; }
    public AnimSessionDiscovery Discovery { get; }
    public Func<(string? ActiveDocumentId, string? SelectedStateId)>? EditorContextProvider { get; set; }
    public Func<IReadOnlyList<AnimationLibraryDocument>>? LibrariesProvider { get; set; }
    public Func<IReadOnlyList<AnimationClipMetadataDocument>>? ClipMetadataProvider { get; set; }
    public Func<IReadOnlyDictionary<string, float>?>? ClipDurationsProvider { get; set; }
    public AnimationClipMetadataSession? ClipSession { get; set; }
    public AnimationAssetDocumentSession? AssetSession { get; set; }
    public Action<AnimStagedProposalHandoff>? ProposalStaged { get; set; }
    public event Action<string, ulong>? DocumentChanged;
    public event Action<string, ulong, string?>? DocumentSaved;

    public T RunExclusive<T>(Func<AnimationAuthoringSession, T> action)
    {
        lock (_writerLock) return action(_session);
    }

    public static AnimSessionDiscovery LoadDiscoveryFile(string path)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
        JsonElement r = doc.RootElement;
        return new AnimSessionDiscovery(
            r.GetProperty("protocol").GetString() ?? string.Empty,
            r.GetProperty("port").GetInt32(),
            r.GetProperty("token").GetString() ?? string.Empty,
            r.GetProperty("pid").GetInt32(),
            r.TryGetProperty("projectRoot", out JsonElement pr) && pr.ValueKind == JsonValueKind.String ? pr.GetString() : null);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { _acceptLoop.Wait(TimeSpan.FromSeconds(2)); } catch { }
        if (!string.IsNullOrWhiteSpace(_discoveryPath) && File.Exists(_discoveryPath))
            try { File.Delete(_discoveryPath); } catch { }
        _cts.Dispose();
    }

    private async Task AcceptClientsAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false); }
            catch { break; }
            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        using (NetworkStream stream = client.GetStream())
        using (var reader = new StreamReader(stream, new UTF8Encoding(false), leaveOpen: true))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\n", AutoFlush = true })
        {
            while (!_cts.IsCancellationRequested)
            {
                string? line;
                try { line = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false); }
                catch { break; }
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                string response = DispatchLine(line);
                try { await writer.WriteLineAsync(response).ConfigureAwait(false); }
                catch { break; }
            }
        }
    }

    private string DispatchLine(string line)
    {
        string response;
        (string Doc, ulong Rev)? changed = null;
        (string Doc, ulong Rev, string? Path)? saved = null;
        AnimStagedProposalHandoff? stagedHandoff = null;
        try
        {
            using JsonDocument jdoc = JsonDocument.Parse(line);
            JsonElement req = jdoc.RootElement;
            string? token = GetString(req, "token");
            if (!string.Equals(token, _token, StringComparison.Ordinal))
                return MakeError("Unauthorized", "Invalid or missing session bearer token.");

            string method = GetString(req, "method") ?? string.Empty;
            JsonElement p = req.TryGetProperty("params", out JsonElement pe) && pe.ValueKind == JsonValueKind.Object ? pe : req;

            lock (_writerLock)
            {
                response = method switch
                {
                    "anim.describe" => HandleDescribe(p),
                    "anim.read" => HandleRead(p),
                    "anim.validate" => HandleValidate(p),
                    "anim.previewDiff" => HandlePreviewDiff(p),
                    "anim.simulate" => HandleSimulate(p),
                    "anim.compare" => HandleCompare(p, out stagedHandoff),
                    "anim.inspect" => HandleInspect(p),
                    "anim.commit" => HandleCommit(p, out changed),
                    "anim.undo" => HandleUndo(p, out changed),
                    "anim.redo" => HandleRedo(p, out changed),
                    "anim.save" => HandleSave(p, out saved),
                    _ => MakeError("UnknownMethod", $"Unsupported method '{method}'."),
                };
            }
        }
        catch (Exception ex)
        {
            return MakeError("InvalidRequest", ex.Message);
        }

        if (changed is { } c) { try { DocumentChanged?.Invoke(c.Doc, c.Rev); } catch { } }
        if (saved is { } sv) { try { DocumentSaved?.Invoke(sv.Doc, sv.Rev, sv.Path); } catch { } }
        if (stagedHandoff is { } sh) { try { ProposalStaged?.Invoke(sh); } catch { } }
        return response;
    }

    private string HandleDescribe(JsonElement p) => WriteJson(w =>
    {
        (string? activeDoc, string? selectedState) = EditorContextProvider?.Invoke() ?? (null, null);
        IReadOnlyList<string> docIds = _session.ListDocumentIds();
        IReadOnlyList<AnimationLibraryDocument> libs = LibrariesProvider?.Invoke() ?? Array.Empty<AnimationLibraryDocument>();
        string? filterDoc = GetString(p, "document");

        w.WriteStartObject();
        w.WriteBoolean("ok", true);
        w.WriteString("protocol", ProtocolId);
        if (!string.IsNullOrWhiteSpace(Discovery.ProjectRoot)) w.WriteString("projectRoot", Discovery.ProjectRoot);
        if (!string.IsNullOrWhiteSpace(activeDoc)) w.WriteString("activeDocument", activeDoc);
        if (!string.IsNullOrWhiteSpace(selectedState)) w.WriteString("selectedStateId", selectedState);
        w.WriteString("policyMode", _session.Policy.Mode.ToString());
        w.WriteBoolean("allowAiDiskSave", _session.Policy.AllowAiDiskSave);
        w.WriteBoolean("allowAiUndoHumanCommits", _session.Policy.AllowAiUndoHumanCommits);
        if (_session.Policy.AllowedScope is { } allowedScope)
        {
            w.WritePropertyName("allowedScope");
            JsonSerializer.Serialize(w, allowedScope, AnimationControllerDocument.JsonOptions);
        }

        w.WritePropertyName("documentKinds");
        w.WriteStartArray();
        w.WriteStringValue("controller");
        w.WriteStringValue("clip");
        w.WriteStringValue("binding");
        w.WriteStringValue("override");
        w.WriteEndArray();

        w.WritePropertyName("operationKinds");
        w.WriteStartArray();
        foreach (AnimOperationKind okind in Enum.GetValues<AnimOperationKind>())
        {
            string s = okind.ToString();
            w.WriteStringValue(char.ToLowerInvariant(s[0]) + s[1..]);
        }
        w.WriteEndArray();

        w.WritePropertyName("documents");
        w.WriteStartArray();
        foreach (string id in docIds)
        {
            if (!string.IsNullOrWhiteSpace(filterDoc) && !string.Equals(id, filterDoc, StringComparison.Ordinal)) continue;
            AnimationControllerDocument? doc = _session.Read(id);
            if (doc is null) continue;
            w.WriteStartObject();
            w.WriteString("documentId", doc.DocumentId);
            w.WriteString("skeletonSignature", doc.SkeletonSignature);
            w.WriteNumber("revision", doc.Revision);
            w.WriteString("semanticHash", doc.ComputeSemanticHash());
            w.WriteString("defaultStateId", doc.DefaultStateId);
            w.WriteNumber("parameterCount", doc.Parameters.Count);
            w.WriteNumber("stateCount", doc.States.Count);
            w.WriteNumber("transitionCount", doc.Transitions.Count);
            w.WriteNumber("lockCount", doc.Locks.Count);
            w.WritePropertyName("locks");
            w.WriteStartArray();
            foreach (AnimLockEntry lk in doc.Locks)
            {
                w.WriteStartObject();
                w.WriteString("targetKind", lk.TargetKind.ToString());
                w.WriteString("targetId", lk.TargetId);
                if (!string.IsNullOrEmpty(lk.TrackName)) w.WriteString("trackName", lk.TrackName);
                w.WriteString("owner", lk.Owner);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WritePropertyName("libraries");
        w.WriteStartArray();
        foreach (AnimationLibraryDocument lib in libs)
        {
            w.WriteStartObject();
            w.WriteString("sourceGuid", lib.SourceGuid);
            w.WriteString("skeletonSignature", lib.Skeleton.Signature);
            w.WriteNumber("clipCount", lib.Clips.Count);
            w.WritePropertyName("clips");
            w.WriteStartArray();
            foreach (AnimationLibraryClipDoc cl in lib.Clips)
            {
                w.WriteStartObject();
                w.WriteString("clipId", cl.ClipId);
                w.WriteString("sourceGuid", lib.SourceGuid);
                w.WriteString("name", cl.Name);
                w.WriteNumber("durationSeconds", cl.DurationSeconds);
                w.WriteString("skeletonSignature", cl.SkeletonSignature);
                w.WriteString("targetKind", cl.TargetKind);
                if (!string.IsNullOrEmpty(cl.ArtifactPath)) w.WriteString("artifactPath", cl.ArtifactPath);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WritePropertyName("bones");
            w.WriteStartArray();
            foreach (SkeletonBoneDoc bone in lib.Skeleton.Bones)
            {
                w.WriteStartObject();
                w.WriteString("name", bone.Name);
                w.WriteNumber("parentIndex", bone.ParentIndex);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();

        IReadOnlyList<AnimationClipMetadataDocument> clipsMeta = GetEffectiveClipMetadata();
        w.WritePropertyName("clipMetadata");
        w.WriteStartArray();
        foreach (AnimationClipMetadataDocument cm in clipsMeta)
        {
            w.WriteStartObject();
            w.WriteString("documentId", cm.DocumentId);
            w.WriteString("clipId", cm.ClipId);
            w.WriteString("sourceGuid", cm.SourceGuid);
            w.WriteString("clipName", cm.ClipName);
            w.WriteNumber("revision", cm.Revision);
            w.WriteString("semanticHash", cm.ComputeSemanticHash());
            w.WriteNumber("eventCount", cm.Events.Count);
            w.WriteNumber("lockCount", cm.Locks.Count);
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WritePropertyName("bindings");
        w.WriteStartArray();
        if (AssetSession is not null)
        {
            foreach (string bid in AssetSession.ListDocumentIds(AnimAssetDocKind.Binding))
            {
                AnimatorBindingDocument? b = AssetSession.ReadBinding(bid);
                if (b is null) continue;
                w.WriteStartObject();
                w.WriteString("documentId", bid);
                w.WriteString("entityGuid", b.EntityGuid);
                w.WriteString("controllerId", b.ControllerId);
                w.WriteString("overrideMapId", b.OverrideMapId);
                w.WriteString("skeletonSignature", b.SkeletonSignature);
                w.WriteNumber("revision", AssetSession.GetRevision(AnimAssetDocKind.Binding, bid));
                w.WriteString("semanticHash", AssetSession.GetSemanticHash(AnimAssetDocKind.Binding, bid));
                w.WriteEndObject();
            }
        }
        w.WriteEndArray();

        w.WritePropertyName("overrides");
        w.WriteStartArray();
        if (AssetSession is not null)
        {
            foreach (string oid in AssetSession.ListDocumentIds(AnimAssetDocKind.Override))
            {
                AnimatorOverrideMapDocument? ov = AssetSession.ReadOverride(oid);
                if (ov is null) continue;
                w.WriteStartObject();
                w.WriteString("documentId", oid);
                w.WriteString("baseControllerId", ov.BaseControllerId);
                w.WriteString("skeletonSignature", ov.SkeletonSignature);
                w.WriteNumber("entryCount", ov.Entries.Count);
                w.WriteNumber("revision", AssetSession.GetRevision(AnimAssetDocKind.Override, oid));
                w.WriteString("semanticHash", AssetSession.GetSemanticHash(AnimAssetDocKind.Override, oid));
                w.WriteEndObject();
            }
        }
        w.WriteEndArray();
        w.WriteEndObject();
    });

    private string HandleRead(JsonElement p)
    {
        string docKind = ResolveDocumentKind(p);
        if (docKind == "clip") return HandleReadClip(p);
        if (docKind is "binding" or "override") return HandleReadAsset(p, docKind == "binding" ? AnimAssetDocKind.Binding : AnimAssetDocKind.Override);

        string docId = ResolveDocumentId(p);
        AnimationControllerDocument? doc = _session.Read(docId);
        if (doc is null) return MakeError("DocumentNotFound", $"Document '{docId}' is not open.");
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteString("documentKind", "controller");
            w.WriteString("document", doc.DocumentId);
            w.WriteNumber("revision", doc.Revision);
            w.WriteString("semanticHash", doc.ComputeSemanticHash());
            w.WriteString("json", doc.Serialize());
            w.WriteEndObject();
        });
    }

    private string HandleValidate(JsonElement p)
    {
        string docKind = ResolveDocumentKind(p);
        if (docKind == "clip")
        {
            if (ClipSession is null) return MakeError("DocumentNotFound", "No clip metadata session attached.");
            string cid = GetString(p, "document") ?? GetString(p, "documentId") ?? string.Empty;
            AnimClipValidationReport vr = ClipSession.Validate(cid);
            return WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteBoolean("ok", vr.IsValid);
                w.WriteString("documentKind", "clip");
                w.WriteString("document", cid);
                w.WritePropertyName("errors");
                WriteDiagnostics(w, vr.Errors);
                w.WritePropertyName("warnings");
                WriteDiagnostics(w, vr.Warnings);
                w.WriteEndObject();
            });
        }

        string docId = ResolveDocumentId(p);
        AnimationControllerDocument? doc = _session.Read(docId);
        if (doc is null) return MakeError("DocumentNotFound", $"Document '{docId}' is not open.");
        IReadOnlyList<AnimationLibraryDocument>? libs = LibrariesProvider?.Invoke();
        IReadOnlyList<AnimationClipMetadataDocument> clipMeta = GetEffectiveClipMetadata();
        AnimationCompileResult compiled = AnimationControllerCompiler.Compile(doc, libs, null, clipMeta.Count > 0 ? clipMeta : null);
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", compiled.Ok);
            w.WriteString("document", doc.DocumentId);
            w.WriteNumber("revision", doc.Revision);
            w.WriteString("semanticHash", doc.ComputeSemanticHash());
            w.WritePropertyName("requiredClipIds");
            w.WriteStartArray();
            foreach (string cid in compiled.RequiredClipIds) w.WriteStringValue(cid);
            w.WriteEndArray();
            w.WritePropertyName("errors");
            WriteDiagnostics(w, compiled.Errors);
            w.WritePropertyName("warnings");
            WriteDiagnostics(w, compiled.Warnings);
            w.WriteEndObject();
        });
    }

    private string HandlePreviewDiff(JsonElement p)
    {
        string docKind = ResolveDocumentKind(p);
        if (docKind == "clip") return HandlePreviewDiffClip(p);
        if (docKind is "binding" or "override") return HandlePreviewDiffAsset(p, docKind == "binding" ? AnimAssetDocKind.Binding : AnimAssetDocKind.Override);

        string docId = ResolveDocumentId(p);
        ulong expected = GetUInt64(p, "expectedRevision");
        string reqId = GetString(p, "requestId") ?? string.Empty;
        AnimActorKind actor = ParseActor(p);
        AnimScope? scope = ParseScope(p);
        List<AnimOperation> ops = ParseOperations(p);

        AnimPreviewResult res = _session.PreviewDiff(new AnimPreviewRequest
        {
            DocumentId = docId, ExpectedRevision = expected, RequestId = reqId,
            Actor = actor, Scope = scope, Operations = ops,
        });
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", res.Ok);
            w.WriteString("document", docId);
            w.WriteNumber("currentRevision", res.CurrentRevision);
            w.WriteString("candidateSemanticHash", res.CandidateSemanticHash);
            w.WritePropertyName("diffs");
            WriteDiffs(w, res.Diffs);
            w.WritePropertyName("diagnostics");
            WriteDiagnostics(w, res.Diagnostics);
            w.WriteEndObject();
        });
    }

    private string HandleSimulate(JsonElement p)
    {
        string docId = ResolveDocumentId(p);
        AnimationControllerDocument? doc = _session.Read(docId);
        if (doc is null) return MakeError("DocumentNotFound", $"Document '{docId}' is not open.");

        AnimationInputScript script;
        if (p.TryGetProperty("script", out JsonElement scriptEl) && scriptEl.ValueKind == JsonValueKind.Object)
        {
            script = AnimationInputScript.Deserialize(scriptEl.GetRawText());
        }
        else if (p.TryGetProperty("scriptJson", out JsonElement sjEl) && sjEl.ValueKind == JsonValueKind.String)
        {
            script = AnimationInputScript.Deserialize(sjEl.GetString() ?? "{}");
        }
        else
        {
            script = new AnimationInputScript
            {
                ScriptId = "inline",
                FixedDeltaSeconds = p.TryGetProperty("fixedDeltaSeconds", out JsonElement dtEl) && dtEl.ValueKind == JsonValueKind.Number
                    ? dtEl.GetSingle() : (1.0f / 60.0f),
                TickCount = p.TryGetProperty("tickCount", out JsonElement tcEl) && tcEl.ValueKind == JsonValueKind.Number
                    ? tcEl.GetUInt64() : 10UL,
            };
            if (p.TryGetProperty("initialFloats", out JsonElement ifEl) && ifEl.ValueKind == JsonValueKind.Object)
                foreach (JsonProperty prop in ifEl.EnumerateObject()) script.InitialFloats[prop.Name] = prop.Value.GetSingle();
            if (p.TryGetProperty("initialInts", out JsonElement iiEl) && iiEl.ValueKind == JsonValueKind.Object)
                foreach (JsonProperty prop in iiEl.EnumerateObject()) script.InitialInts[prop.Name] = prop.Value.GetInt32();
            if (p.TryGetProperty("initialBools", out JsonElement ibEl) && ibEl.ValueKind == JsonValueKind.Object)
                foreach (JsonProperty prop in ibEl.EnumerateObject()) script.InitialBools[prop.Name] = prop.Value.GetBoolean();
            if (p.TryGetProperty("events", out JsonElement evsEl) && evsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in evsEl.EnumerateArray())
                {
                    AnimInputEvent? ev = JsonSerializer.Deserialize<AnimInputEvent>(item.GetRawText(), AnimationControllerDocument.JsonOptions);
                    if (ev is not null) script.Events.Add(ev);
                }
            }
        }

        IReadOnlyDictionary<string, float>? clipDurs = ClipDurationsProvider?.Invoke();
        if (p.TryGetProperty("clipDurations", out JsonElement cdEl) && cdEl.ValueKind == JsonValueKind.Object)
        {
            var merged = clipDurs is not null ? new Dictionary<string, float>(clipDurs, StringComparer.Ordinal) : new Dictionary<string, float>(StringComparer.Ordinal);
            foreach (JsonProperty prop in cdEl.EnumerateObject()) merged[prop.Name] = prop.Value.GetSingle();
            clipDurs = merged;
        }

        IReadOnlyList<AnimationClipMetadataDocument> clipMeta = GetEffectiveClipMetadata();
        AnimSimResult res = AnimationControllerSimulator.Simulate(doc, script, clipDurs, LibrariesProvider?.Invoke(), null, clipMeta.Count > 0 ? clipMeta : null);
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", res.Ok);
            w.WriteString("document", doc.DocumentId);
            w.WriteNumber("revision", doc.Revision);
            w.WritePropertyName("diagnostics");
            WriteDiagnostics(w, res.Diagnostics);
            w.WritePropertyName("ticks");
            w.WriteStartArray();
            foreach (AnimSimTickSnapshot snap in res.Ticks)
            {
                w.WriteStartObject();
                w.WriteNumber("tick", snap.Tick);
                w.WriteString("fromStateId", snap.FromStateId);
                w.WriteString("activeStateId", snap.ActiveStateId);
                w.WriteString("activeStateName", snap.ActiveStateName);
                w.WriteNumber("normalizedTime", snap.NormalizedTime);
                w.WriteNumber("stateTimeSeconds", snap.StateTimeSeconds);
                w.WriteNumber("completedLoops", snap.CompletedLoops);
                if (snap.TransitionTakenId is not null) w.WriteString("transitionTakenId", snap.TransitionTakenId);
                w.WritePropertyName("evaluatedEdges");
                w.WriteStartArray();
                foreach (AnimSimEdgeEval edge in snap.EvaluatedEdges)
                {
                    w.WriteStartObject();
                    w.WriteString("transitionId", edge.TransitionId);
                    w.WriteString("toStateId", edge.ToStateId);
                    w.WriteBoolean("isAnyState", edge.IsAnyState);
                    w.WriteNumber("priority", edge.Priority);
                    w.WriteBoolean("exitTimeMet", edge.ExitTimeMet);
                    w.WriteBoolean("conditionsMet", edge.ConditionsMet);
                    w.WriteBoolean("won", edge.Won);
                    w.WriteString("reason", edge.Reason);
                    if (!string.IsNullOrEmpty(edge.ActualValues)) w.WriteString("actualValues", edge.ActualValues);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WritePropertyName("firedEvents");
                w.WriteStartArray();
                foreach (AnimSimFiredEvent fe in snap.FiredEvents)
                {
                    w.WriteStartObject();
                    w.WriteString("stateId", fe.StateId);
                    w.WriteNumber("eventId", fe.EventId);
                    w.WriteNumber("payload", fe.Payload);
                    w.WriteNumber("normalizedTime", fe.NormalizedTime);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                if (snap.BlendWeights is { Count: > 0 })
                {
                    w.WritePropertyName("blendWeights");
                    w.WriteStartArray();
                    foreach (AnimSimBlendWeight bw in snap.BlendWeights)
                    {
                        w.WriteStartObject();
                        w.WriteString("clipName", bw.ClipName);
                        w.WriteNumber("threshold", bw.Threshold);
                        w.WriteNumber("weight", bw.Weight);
                        w.WriteNumber("sampleTimeSeconds", bw.SampleTimeSeconds);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }
                if (snap.OverlaySlot is { } ov)
                {
                    w.WritePropertyName("overlaySlot");
                    w.WriteStartObject();
                    w.WriteBoolean("active", ov.Active);
                    w.WriteString("slotName", ov.SlotName);
                    w.WriteString("clipName", ov.ClipName);
                    w.WriteNumber("playSerial", ov.PlaySerial);
                    w.WriteNumber("weight", ov.Weight);
                    w.WriteNumber("normalizedTime", ov.NormalizedTime);
                    w.WriteNumber("priority", ov.Priority);
                    w.WriteString("lastReason", ov.LastReason);
                    w.WriteEndObject();
                }
                if (snap.OverlayEndedEvents is { Count: > 0 })
                {
                    w.WritePropertyName("overlayEnded");
                    w.WriteStartArray();
                    foreach (AnimSimOverlayEnded oe in snap.OverlayEndedEvents)
                    {
                        w.WriteStartObject();
                        w.WriteNumber("tick", oe.Tick);
                        w.WriteString("slotName", oe.SlotName);
                        w.WriteString("clipName", oe.ClipName);
                        w.WriteNumber("playSerial", oe.PlaySerial);
                        w.WriteString("reason", oe.Reason);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        });
    }

    private string HandleCompare(JsonElement p, out AnimStagedProposalHandoff? stagedHandoff)
    {
        stagedHandoff = null;
        string docId = ResolveDocumentId(p);
        AnimationControllerDocument? docA = _session.Read(docId);
        if (docA is null) return MakeError("DocumentNotFound", $"Document '{docId}' is not open.");

        AnimationControllerDocument? docB = null;
        List<AnimOperation>? candidateOps = null;
        if (p.TryGetProperty("candidateJson", out JsonElement cj) && cj.ValueKind == JsonValueKind.String)
        {
            docB = AnimationControllerDocument.Deserialize(cj.GetString() ?? "{}");
        }
        else if (p.TryGetProperty("candidateDocument", out JsonElement cd) && cd.ValueKind == JsonValueKind.String)
        {
            docB = _session.Read(cd.GetString() ?? string.Empty);
        }
        else if (p.TryGetProperty("operations", out JsonElement opsEl) && opsEl.ValueKind == JsonValueKind.Array)
        {
            candidateOps = ParseOperations(p);
            var tmpSession = new AnimationAuthoringSession { Policy = new AnimSessionPolicy { Mode = AnimPolicyMode.ScopedAutoApply } };
            tmpSession.Open(docA);
            AnimCommitResult applied = tmpSession.Commit(new AnimCommitRequest
            {
                DocumentId = docA.DocumentId, ExpectedRevision = docA.Revision, RequestId = "cmp_tmp",
                Actor = ParseActor(p), Operations = candidateOps,
            });
            if (!applied.Ok)
                return WriteCommitResult(docA.DocumentId, applied);
            docB = tmpSession.Read(docA.DocumentId);
        }
        if (docB is null) return MakeError("InvalidRequest", "anim.compare requires candidateJson, candidateDocument, or operations.");

        AnimationInputScript script = ParseInputScript(p);
        IReadOnlyDictionary<string, float>? clipDurs = ParseClipDurations(p);
        IReadOnlyList<AnimationClipMetadataDocument> clipMeta = GetEffectiveClipMetadata();
        AnimSimCompareReport cmp = AnimationControllerSimulator.Compare(docA, docB, script, clipDurs, LibrariesProvider?.Invoke(), clipMeta.Count > 0 ? clipMeta : null);

        bool stageRequested = p.TryGetProperty("stageForReview", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.True;
        bool staged = false;
        string? proposalId = null;
        if (stageRequested && candidateOps is { Count: > 0 } && cmp.Ok)
        {
            AnimActorKind actor = ParseActor(p);
            AnimPreviewResult prevRes = _session.PreviewDiff(new AnimPreviewRequest
            {
                DocumentId = docA.DocumentId,
                ExpectedRevision = docA.Revision,
                RequestId = GetString(p, "requestId") ?? string.Empty,
                Actor = actor,
                Scope = ParseScope(p),
                Operations = candidateOps,
            });
            if (!prevRes.Ok)
            {
                return WriteJson(w =>
                {
                    w.WriteStartObject();
                    w.WriteBoolean("ok", false);
                    w.WriteString("document", docA.DocumentId);
                    w.WriteBoolean("stagedForReview", false);
                    w.WritePropertyName("diagnostics");
                    WriteDiagnostics(w, prevRes.Diagnostics);
                    w.WriteEndObject();
                });
            }
            proposalId = "prop_" + Guid.NewGuid().ToString("N")[..10];
            stagedHandoff = new AnimStagedProposalHandoff(
                proposalId,
                docA.DocumentId,
                docA.Revision,
                actor,
                GetString(p, "summary") ?? "AI compare proposal",
                candidateOps,
                prevRes.Diffs,
                cmp);
            staged = true;
        }

        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", cmp.Ok);
            w.WriteString("document", docA.DocumentId);
            w.WriteNumber("totalTicks", cmp.TotalTicks);
            w.WriteNumber("differingStateTicks", cmp.DifferingStateTicks);
            w.WriteNumber("maxWeightDelta", cmp.MaxWeightDelta);
            w.WriteNumber("maxPhaseDelta", cmp.MaxPhaseDelta);
            w.WriteNumber("overlayWeightMaxDelta", cmp.OverlayWeightMaxDelta);
            w.WriteNumber("overlayInterruptionDiffCount", cmp.OverlayInterruptionDiffCount);
            w.WriteNumber("totalEventsA", cmp.TotalEventsA);
            w.WriteNumber("totalEventsB", cmp.TotalEventsB);
            w.WriteBoolean("stagedForReview", staged);
            if (!string.IsNullOrEmpty(proposalId)) w.WriteString("proposalId", proposalId);
            w.WritePropertyName("duplicateEventTicksA");
            w.WriteStartArray();
            foreach (ulong t in cmp.DuplicateEventTicksA) w.WriteNumberValue(t);
            w.WriteEndArray();
            w.WritePropertyName("duplicateEventTicksB");
            w.WriteStartArray();
            foreach (ulong t in cmp.DuplicateEventTicksB) w.WriteNumberValue(t);
            w.WriteEndArray();
            w.WritePropertyName("stateFirstEntryDiffs");
            w.WriteStartArray();
            foreach (AnimStateFirstEntryDiff sd in cmp.StateFirstEntryDiffs)
            {
                w.WriteStartObject();
                w.WriteString("stateName", sd.StateName);
                if (sd.FirstTickA.HasValue) w.WriteNumber("firstTickA", sd.FirstTickA.Value);
                if (sd.FirstTickB.HasValue) w.WriteNumber("firstTickB", sd.FirstTickB.Value);
                if (sd.DeltaTicks.HasValue) w.WriteNumber("deltaTicks", sd.DeltaTicks.Value);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WritePropertyName("tickDiffs");
            w.WriteStartArray();
            foreach (AnimSimTickDiff td in cmp.TickDiffs)
            {
                w.WriteStartObject();
                w.WriteNumber("tick", td.Tick);
                w.WriteString("stateA", td.StateA);
                w.WriteString("stateB", td.StateB);
                w.WriteNumber("phaseA", td.PhaseA);
                w.WriteNumber("phaseB", td.PhaseB);
                w.WriteNumber("weightDelta", td.WeightDelta);
                w.WriteNumber("eventCountA", td.EventCountA);
                w.WriteNumber("eventCountB", td.EventCountB);
                w.WriteString("weightsA", td.WeightsSummaryA);
                w.WriteString("weightsB", td.WeightsSummaryB);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WritePropertyName("diagnostics");
            WriteDiagnostics(w, cmp.Diagnostics);
            w.WriteEndObject();
        });
    }

    private static AnimationInputScript ParseInputScript(JsonElement p)
    {
        if (p.TryGetProperty("script", out JsonElement scriptEl) && scriptEl.ValueKind == JsonValueKind.Object)
            return AnimationInputScript.Deserialize(scriptEl.GetRawText());
        if (p.TryGetProperty("scriptJson", out JsonElement sjEl) && sjEl.ValueKind == JsonValueKind.String)
            return AnimationInputScript.Deserialize(sjEl.GetString() ?? "{}");

        var script = new AnimationInputScript
        {
            ScriptId = "inline",
            FixedDeltaSeconds = p.TryGetProperty("fixedDeltaSeconds", out JsonElement dtEl) && dtEl.ValueKind == JsonValueKind.Number
                ? dtEl.GetSingle() : (1.0f / 60.0f),
            TickCount = p.TryGetProperty("tickCount", out JsonElement tcEl) && tcEl.ValueKind == JsonValueKind.Number
                ? tcEl.GetUInt64() : 10UL,
        };
        if (p.TryGetProperty("initialFloats", out JsonElement ifEl) && ifEl.ValueKind == JsonValueKind.Object)
            foreach (JsonProperty prop in ifEl.EnumerateObject()) script.InitialFloats[prop.Name] = prop.Value.GetSingle();
        if (p.TryGetProperty("initialInts", out JsonElement iiEl) && iiEl.ValueKind == JsonValueKind.Object)
            foreach (JsonProperty prop in iiEl.EnumerateObject()) script.InitialInts[prop.Name] = prop.Value.GetInt32();
        if (p.TryGetProperty("initialBools", out JsonElement ibEl) && ibEl.ValueKind == JsonValueKind.Object)
            foreach (JsonProperty prop in ibEl.EnumerateObject()) script.InitialBools[prop.Name] = prop.Value.GetBoolean();
        if (p.TryGetProperty("events", out JsonElement evsEl) && evsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in evsEl.EnumerateArray())
            {
                AnimInputEvent? ev = JsonSerializer.Deserialize<AnimInputEvent>(item.GetRawText(), AnimationControllerDocument.JsonOptions);
                if (ev is not null) script.Events.Add(ev);
            }
        }
        return script;
    }

    private IReadOnlyDictionary<string, float>? ParseClipDurations(JsonElement p)
    {
        IReadOnlyDictionary<string, float>? clipDurs = ClipDurationsProvider?.Invoke();
        if (p.TryGetProperty("clipDurations", out JsonElement cdEl) && cdEl.ValueKind == JsonValueKind.Object)
        {
            var merged = clipDurs is not null ? new Dictionary<string, float>(clipDurs, StringComparer.Ordinal) : new Dictionary<string, float>(StringComparer.Ordinal);
            foreach (JsonProperty prop in cdEl.EnumerateObject()) merged[prop.Name] = prop.Value.GetSingle();
            clipDurs = merged;
        }
        return clipDurs;
    }

    private string HandleInspect(JsonElement p)
    {
        string docId = ResolveDocumentId(p);
        AnimationControllerDocument? doc = _session.Read(docId);
        if (doc is null) return MakeError("DocumentNotFound", $"Document '{docId}' is not open.");
        string? stateId = GetString(p, "stateId");
        string? transitionId = GetString(p, "transitionId");
        string? maskId = GetString(p, "maskId");
        string? socketId = GetString(p, "socketId");
        if (string.IsNullOrWhiteSpace(stateId) && string.IsNullOrWhiteSpace(transitionId) &&
            string.IsNullOrWhiteSpace(maskId) && string.IsNullOrWhiteSpace(socketId))
            stateId = doc.DefaultStateId;

        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteString("document", doc.DocumentId);
            w.WriteNumber("revision", doc.Revision);
            if (!string.IsNullOrWhiteSpace(stateId))
            {
                AnimStateDoc? st = doc.States.Find(s => string.Equals(s.Id, stateId, StringComparison.Ordinal) || string.Equals(s.Name, stateId, StringComparison.Ordinal));
                if (st is not null)
                {
                    w.WriteString("stateId", st.Id);
                    w.WriteString("stateName", st.Name);
                    w.WriteString("clipId", st.ClipId);
                    w.WriteString("clipRef", st.ClipRef);
                    w.WriteBoolean("loop", st.Loop);
                    w.WriteNumber("speed", st.Speed);
                    w.WriteBoolean("cancelsOverlay", st.CancelsOverlay);
                    w.WriteBoolean("locked", doc.Locks.Any(l => l.TargetKind == AnimLockTargetKind.State && string.Equals(l.TargetId, st.Id, StringComparison.Ordinal)));
                    w.WritePropertyName("orderedTransitions");
                    w.WriteStartArray();
                    foreach (var (t, defIdx, isAny) in AnimationControllerCompiler.GetOrderedTransitionsForState(doc, st.Id))
                    {
                        w.WriteStartObject();
                        w.WriteString("id", t.Id);
                        w.WriteString("fromStateId", t.FromStateId);
                        w.WriteString("toStateId", t.ToStateId);
                        w.WriteBoolean("isAnyState", isAny);
                        w.WriteNumber("priority", t.Priority);
                        w.WriteNumber("definitionIndex", defIdx);
                        w.WriteNumber("blendDurationSeconds", t.BlendDurationSeconds);
                        w.WriteBoolean("hasExitTime", t.HasExitTime);
                        w.WriteNumber("exitTimeNormalized", t.ExitTimeNormalized);
                        w.WriteBoolean("locked", doc.Locks.Any(l => l.TargetKind == AnimLockTargetKind.Transition && string.Equals(l.TargetId, t.Id, StringComparison.Ordinal)));
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }
            }
            if (!string.IsNullOrWhiteSpace(transitionId))
            {
                AnimTransitionDoc? tr = doc.Transitions.Find(t => string.Equals(t.Id, transitionId, StringComparison.Ordinal));
                if (tr is not null)
                {
                    w.WriteString("transitionId", tr.Id);
                    w.WriteString("fromStateId", tr.FromStateId);
                    w.WriteString("toStateId", tr.ToStateId);
                    w.WriteNumber("priority", tr.Priority);
                    w.WriteNumber("blendDurationSeconds", tr.BlendDurationSeconds);
                    w.WriteBoolean("hasExitTime", tr.HasExitTime);
                    w.WriteNumber("exitTimeNormalized", tr.ExitTimeNormalized);
                    w.WriteBoolean("locked", doc.Locks.Any(l => l.TargetKind == AnimLockTargetKind.Transition && string.Equals(l.TargetId, tr.Id, StringComparison.Ordinal)));
                }
            }
            // Spec 0285 A6 R2: optional missed-edge condition explanation at a requested tick over an input script.
            if (p.TryGetProperty("tick", out JsonElement tickEl) && tickEl.ValueKind == JsonValueKind.Number &&
                (p.TryGetProperty("script", out _) || p.TryGetProperty("scriptJson", out _)))
            {
                ulong targetTick = tickEl.GetUInt64();
                AnimationInputScript script = ParseInputScript(p);
                IReadOnlyList<AnimationClipMetadataDocument> clipMeta = GetEffectiveClipMetadata();
                AnimSimResult sim = AnimationControllerSimulator.Simulate(doc, script, ParseClipDurations(p), LibrariesProvider?.Invoke(), null, clipMeta.Count > 0 ? clipMeta : null);
                AnimSimTickSnapshot? snap = sim.Ticks.FirstOrDefault(t => t.Tick == targetTick);
                if (snap is not null)
                {
                    w.WriteNumber("inspectedTick", snap.Tick);
                    w.WriteString("activeStateId", snap.ActiveStateId);
                    w.WriteString("activeStateName", snap.ActiveStateName);
                    w.WritePropertyName("evaluatedEdges");
                    w.WriteStartArray();
                    foreach (AnimSimEdgeEval edge in snap.EvaluatedEdges)
                    {
                        if (!string.IsNullOrWhiteSpace(transitionId) && !string.Equals(edge.TransitionId, transitionId, StringComparison.Ordinal))
                            continue;
                        w.WriteStartObject();
                        w.WriteString("transitionId", edge.TransitionId);
                        w.WriteString("fromStateId", edge.FromStateId);
                        w.WriteString("toStateId", edge.ToStateId);
                        w.WriteBoolean("exitTimeMet", edge.ExitTimeMet);
                        w.WriteBoolean("conditionsMet", edge.ConditionsMet);
                        w.WriteBoolean("won", edge.Won);
                        w.WriteString("reason", edge.Reason);
                        w.WriteString("actualValues", edge.ActualValues);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                    w.WritePropertyName("jumpTarget");
                    w.WriteStartObject();
                    w.WriteString("documentId", doc.DocumentId);
                    w.WriteString("objectId", !string.IsNullOrWhiteSpace(transitionId) ? transitionId : snap.ActiveStateId);
                    w.WriteNumber("tick", snap.Tick);
                    if (!string.IsNullOrWhiteSpace(transitionId)) w.WriteString("transitionId", transitionId);
                    w.WriteEndObject();
                }
            }
            if (!string.IsNullOrWhiteSpace(maskId))
            {
                AnimBoneMaskDoc? mask = doc.BoneMasks.Find(m => string.Equals(m.Id, maskId, StringComparison.Ordinal) || string.Equals(m.Name, maskId, StringComparison.Ordinal));
                if (mask is not null)
                {
                    w.WriteString("maskId", mask.Id);
                    w.WriteString("maskName", mask.Name);
                    w.WriteString("rootBone", mask.RootBone);
                    w.WriteNumber("defaultWeight", mask.DefaultWeight);
                    w.WriteBoolean("locked", doc.Locks.Any(l => l.TargetKind == AnimLockTargetKind.BoneMask && string.Equals(l.TargetId, mask.Id, StringComparison.Ordinal)));
                    AnimationLibraryDocument? lib = LibrariesProvider?.Invoke().FirstOrDefault(l => l.Skeleton.Bones.Count > 0);
                    if (lib is not null)
                    {
                        float[] weights = AnimationControllerCompiler.ResolveBoneMaskWeights(lib.Skeleton, mask);
                        w.WritePropertyName("resolvedBones");
                        w.WriteStartArray();
                        for (int bi = 0; bi < lib.Skeleton.Bones.Count; ++bi)
                        {
                            w.WriteStartObject();
                            w.WriteString("name", lib.Skeleton.Bones[bi].Name);
                            w.WriteNumber("parentIndex", lib.Skeleton.Bones[bi].ParentIndex);
                            w.WriteNumber("weight", weights[bi]);
                            w.WriteEndObject();
                        }
                        w.WriteEndArray();
                    }
                }
            }
            if (!string.IsNullOrWhiteSpace(socketId))
            {
                AnimBoneSocketDoc? sock = doc.Sockets.Find(s => string.Equals(s.Id, socketId, StringComparison.Ordinal) || string.Equals(s.Name, socketId, StringComparison.Ordinal));
                if (sock is not null)
                {
                    w.WriteString("socketId", sock.Id);
                    w.WriteString("socketName", sock.Name);
                    w.WriteString("boneName", sock.BoneName);
                    w.WriteBoolean("locked", doc.Locks.Any(l => l.TargetKind == AnimLockTargetKind.Socket && string.Equals(l.TargetId, sock.Id, StringComparison.Ordinal)));
                }
            }
            if (doc.OverlaySlot is { } slot)
            {
                w.WritePropertyName("overlaySlot");
                w.WriteStartObject();
                w.WriteString("name", slot.Name);
                w.WriteString("maskId", slot.MaskId);
                w.WriteNumber("defaultBlendInSeconds", slot.DefaultBlendInSeconds);
                w.WriteNumber("defaultBlendOutSeconds", slot.DefaultBlendOutSeconds);
                w.WriteNumber("defaultPriority", slot.DefaultPriority);
                w.WriteEndObject();
            }
            w.WriteEndObject();
        });
    }

    private string HandleCommit(JsonElement p, out (string Doc, ulong Rev)? changed)
    {
        string docKind = ResolveDocumentKind(p);
        if (docKind == "clip") return HandleCommitClip(p, out changed);
        if (docKind is "binding" or "override") return HandleCommitAsset(p, docKind == "binding" ? AnimAssetDocKind.Binding : AnimAssetDocKind.Override, out changed);

        string docId = ResolveDocumentId(p);
        AnimCommitResult res = _session.Commit(new AnimCommitRequest
        {
            DocumentId = docId,
            ExpectedRevision = GetUInt64(p, "expectedRevision"),
            RequestId = GetString(p, "requestId") ?? string.Empty,
            Actor = ParseActor(p),
            Summary = GetString(p, "summary") ?? string.Empty,
            Scope = ParseScope(p),
            Operations = ParseOperations(p),
        });
        changed = res.Ok && !res.Replayed ? (docId, res.Revision) : null;
        return WriteCommitResult(docId, res);
    }

    private string HandleUndo(JsonElement p, out (string Doc, ulong Rev)? changed)
    {
        string docKind = ResolveDocumentKind(p);
        if (docKind == "clip") return HandleUndoRedoClip(p, isUndo: true, out changed);
        if (docKind is "binding" or "override") return HandleUndoRedoAsset(p, docKind == "binding" ? AnimAssetDocKind.Binding : AnimAssetDocKind.Override, isUndo: true, out changed);

        string docId = ResolveDocumentId(p);
        ulong? targetRev = p.TryGetProperty("targetRevision", out JsonElement tr) && tr.ValueKind == JsonValueKind.Number ? tr.GetUInt64() : null;
        AnimActorKind? filter = p.TryGetProperty("actorFilter", out JsonElement af) && af.ValueKind == JsonValueKind.String &&
            Enum.TryParse<AnimActorKind>(af.GetString(), ignoreCase: true, out AnimActorKind parsed) ? parsed : null;

        AnimCommitResult res = _session.Undo(new AnimUndoRequest
        {
            DocumentId = docId,
            ExpectedRevision = GetUInt64(p, "expectedRevision"),
            RequestId = GetString(p, "requestId") ?? string.Empty,
            Actor = ParseActor(p),
            TargetRevision = targetRev,
            ActorFilter = filter,
            Scope = ParseScope(p),
        });
        changed = res.Ok && !res.Replayed ? (docId, res.Revision) : null;
        return WriteCommitResult(docId, res);
    }

    private string HandleRedo(JsonElement p, out (string Doc, ulong Rev)? changed)
    {
        string docKind = ResolveDocumentKind(p);
        if (docKind == "clip") return HandleUndoRedoClip(p, isUndo: false, out changed);
        if (docKind is "binding" or "override") return HandleUndoRedoAsset(p, docKind == "binding" ? AnimAssetDocKind.Binding : AnimAssetDocKind.Override, isUndo: false, out changed);

        string docId = ResolveDocumentId(p);
        ulong? targetRev = p.TryGetProperty("targetRevision", out JsonElement tr) && tr.ValueKind == JsonValueKind.Number ? tr.GetUInt64() : null;
        AnimActorKind? filter = p.TryGetProperty("actorFilter", out JsonElement af) && af.ValueKind == JsonValueKind.String &&
            Enum.TryParse<AnimActorKind>(af.GetString(), ignoreCase: true, out AnimActorKind parsed) ? parsed : null;

        AnimCommitResult res = _session.Redo(new AnimUndoRequest
        {
            DocumentId = docId,
            ExpectedRevision = GetUInt64(p, "expectedRevision"),
            RequestId = GetString(p, "requestId") ?? string.Empty,
            Actor = ParseActor(p),
            TargetRevision = targetRev,
            ActorFilter = filter,
            Scope = ParseScope(p),
        });
        changed = res.Ok && !res.Replayed ? (docId, res.Revision) : null;
        return WriteCommitResult(docId, res);
    }

    private string HandleSave(JsonElement p, out (string Doc, ulong Rev, string? Path)? saved)
    {
        string docKind = ResolveDocumentKind(p);
        if (docKind == "clip") return HandleSaveClip(p, out saved);
        if (docKind is "binding" or "override") return HandleSaveAsset(p, docKind == "binding" ? AnimAssetDocKind.Binding : AnimAssetDocKind.Override, out saved);

        saved = null;
        string docId = ResolveDocumentId(p);
        AnimActorKind actor = ParseActor(p);
        if (actor == AnimActorKind.Ai && !_session.Policy.AllowAiDiskSave)
            return MakeError("ScopeDenied", "AI disk save is disabled by session policy.");

        string? path = GetString(p, "path");
        bool force = p.TryGetProperty("forceOverwrite", out JsonElement fo) && fo.ValueKind == JsonValueKind.True;
        AnimSaveResult res = _session.Save(docId, path, force);
        if (res.Ok) saved = (docId, res.SavedRevision, res.Path);
        return WriteSaveResult(docId, res);
    }

    private static string ResolveDocumentKind(JsonElement p) =>
        (GetString(p, "documentKind") ?? "controller").Trim().ToLowerInvariant();

    private IReadOnlyList<AnimationClipMetadataDocument> GetEffectiveClipMetadata()
    {
        var byKey = new Dictionary<string, AnimationClipMetadataDocument>(StringComparer.Ordinal);
        if (ClipMetadataProvider is not null)
        {
            foreach (AnimationClipMetadataDocument m in ClipMetadataProvider.Invoke())
                byKey[AnimationProjectIndex.ClipIdentityKey(m.SourceGuid, m.ClipId)] = m;
        }
        if (ClipSession is not null)
        {
            foreach (string id in ClipSession.ListDocumentIds())
            {
                if (ClipSession.Read(id) is { } doc)
                    byKey[AnimationProjectIndex.ClipIdentityKey(doc.SourceGuid, doc.ClipId)] = doc;
            }
        }
        return byKey.Values.ToArray();
    }

    private string HandleReadClip(JsonElement p)
    {
        if (ClipSession is null) return MakeError("DocumentNotFound", "No clip metadata session attached.");
        string docId = GetString(p, "document") ?? GetString(p, "documentId") ?? string.Empty;
        AnimationClipMetadataDocument? doc = ClipSession.Read(docId);
        if (doc is null) return MakeError("DocumentNotFound", $"Clip metadata '{docId}' is not open.");
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteString("documentKind", "clip");
            w.WriteString("document", doc.DocumentId);
            w.WriteNumber("revision", doc.Revision);
            w.WriteString("semanticHash", doc.ComputeSemanticHash());
            w.WriteString("json", doc.Serialize());
            w.WriteEndObject();
        });
    }

    private string HandlePreviewDiffClip(JsonElement p)
    {
        if (ClipSession is null) return MakeError("DocumentNotFound", "No clip metadata session attached.");
        string docId = GetString(p, "document") ?? GetString(p, "documentId") ?? string.Empty;
        AnimPreviewResult res = ClipSession.PreviewDiff(new AnimClipCommitRequest
        {
            DocumentId = docId,
            ExpectedRevision = GetUInt64(p, "expectedRevision"),
            RequestId = GetString(p, "requestId") ?? string.Empty,
            Actor = ParseActor(p),
            Operations = ParseClipOperations(p),
        });
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", res.Ok);
            w.WriteString("documentKind", "clip");
            w.WriteString("document", docId);
            w.WriteNumber("currentRevision", res.CurrentRevision);
            w.WriteString("candidateSemanticHash", res.CandidateSemanticHash);
            w.WritePropertyName("diffs");
            WriteDiffs(w, res.Diffs);
            w.WritePropertyName("diagnostics");
            WriteDiagnostics(w, res.Diagnostics);
            w.WriteEndObject();
        });
    }

    private string HandleCommitClip(JsonElement p, out (string Doc, ulong Rev)? changed)
    {
        changed = null;
        if (ClipSession is null) return MakeError("DocumentNotFound", "No clip metadata session attached.");
        ClipSession.AiPolicyMode = _session.Policy.Mode;
        string docId = GetString(p, "document") ?? GetString(p, "documentId") ?? string.Empty;
        AnimCommitResult res = ClipSession.Commit(new AnimClipCommitRequest
        {
            DocumentId = docId,
            ExpectedRevision = GetUInt64(p, "expectedRevision"),
            RequestId = GetString(p, "requestId") ?? string.Empty,
            Actor = ParseActor(p),
            Summary = GetString(p, "summary") ?? string.Empty,
            Operations = ParseClipOperations(p),
        });
        changed = res.Ok && !res.Replayed ? (docId, res.Revision) : null;
        return WriteCommitResult(docId, res);
    }

    private string HandleUndoRedoClip(JsonElement p, bool isUndo, out (string Doc, ulong Rev)? changed)
    {
        changed = null;
        if (ClipSession is null) return MakeError("DocumentNotFound", "No clip metadata session attached.");
        ClipSession.AiPolicyMode = _session.Policy.Mode;
        string docId = GetString(p, "document") ?? GetString(p, "documentId") ?? string.Empty;
        AnimationClipMetadataDocument? cur = ClipSession.Read(docId);
        if (cur is null) return MakeError("DocumentNotFound", $"Clip metadata '{docId}' is not open.");
        ulong expected = GetUInt64(p, "expectedRevision");
        if (expected != 0UL && expected != cur.Revision)
        {
            return WriteCommitResult(docId, new AnimCommitResult
            {
                Ok = false, Revision = cur.Revision, Actor = ParseActor(p),
                Diagnostics = new[] { new AnimDiagnostic(AnimErrorCode.StaleRevision, docId, "revision", Expected: expected.ToString(CultureInfo.InvariantCulture), Actual: cur.Revision.ToString(CultureInfo.InvariantCulture), Message: $"Expected revision {expected}, current is {cur.Revision}.") },
            });
        }
        AnimCommitResult res = isUndo
            ? ClipSession.Undo(docId, ParseActor(p), _session.Policy.AllowAiUndoHumanCommits)
            : ClipSession.Redo(docId, ParseActor(p), _session.Policy.AllowAiUndoHumanCommits);
        changed = res.Ok ? (docId, res.Revision) : null;
        return WriteCommitResult(docId, res);
    }

    private string HandleSaveClip(JsonElement p, out (string Doc, ulong Rev, string? Path)? saved)
    {
        saved = null;
        if (ClipSession is null) return MakeError("DocumentNotFound", "No clip metadata session attached.");
        string docId = GetString(p, "document") ?? GetString(p, "documentId") ?? string.Empty;
        if (ParseActor(p) == AnimActorKind.Ai && !_session.Policy.AllowAiDiskSave)
            return MakeError("ScopeDenied", "AI disk save is disabled by session policy.");
        string? path = GetString(p, "path");
        bool force = p.TryGetProperty("forceOverwrite", out JsonElement fo) && fo.ValueKind == JsonValueKind.True;
        AnimSaveResult res = ClipSession.Save(docId, path, force);
        if (res.Ok) saved = (docId, res.SavedRevision, res.Path);
        return WriteSaveResult(docId, res);
    }

    private string HandleReadAsset(JsonElement p, AnimAssetDocKind kind)
    {
        if (AssetSession is null) return MakeError("DocumentNotFound", "No binding/override asset session attached.");
        string docId = GetString(p, "document") ?? GetString(p, "documentId") ?? string.Empty;
        string? json = kind == AnimAssetDocKind.Binding
            ? AssetSession.ReadBinding(docId)?.Serialize()
            : AssetSession.ReadOverride(docId)?.Serialize();
        if (json is null) return MakeError("DocumentNotFound", $"{kind} '{docId}' is not open.");
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteString("documentKind", kind == AnimAssetDocKind.Binding ? "binding" : "override");
            w.WriteString("document", docId);
            w.WriteNumber("revision", AssetSession.GetRevision(kind, docId));
            w.WriteString("semanticHash", AssetSession.GetSemanticHash(kind, docId));
            w.WriteString("json", json);
            w.WriteEndObject();
        });
    }

    private string HandlePreviewDiffAsset(JsonElement p, AnimAssetDocKind kind)
    {
        if (AssetSession is null) return MakeError("DocumentNotFound", "No binding/override asset session attached.");
        string docId = GetString(p, "document") ?? GetString(p, "documentId") ?? string.Empty;
        AnimPreviewResult res = AssetSession.PreviewDiff(new AnimAssetCommitRequest
        {
            DocumentId = docId, Kind = kind,
            ExpectedRevision = GetUInt64(p, "expectedRevision"),
            RequestId = GetString(p, "requestId") ?? string.Empty,
            Actor = ParseActor(p),
            Operations = ParseAssetOperations(p),
        });
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", res.Ok);
            w.WriteString("documentKind", kind == AnimAssetDocKind.Binding ? "binding" : "override");
            w.WriteString("document", docId);
            w.WriteNumber("currentRevision", res.CurrentRevision);
            w.WriteString("candidateSemanticHash", res.CandidateSemanticHash);
            w.WritePropertyName("diffs");
            WriteDiffs(w, res.Diffs);
            w.WritePropertyName("diagnostics");
            WriteDiagnostics(w, res.Diagnostics);
            w.WriteEndObject();
        });
    }

    private string HandleCommitAsset(JsonElement p, AnimAssetDocKind kind, out (string Doc, ulong Rev)? changed)
    {
        changed = null;
        if (AssetSession is null) return MakeError("DocumentNotFound", "No binding/override asset session attached.");
        AssetSession.Policy = _session.Policy;
        string docId = GetString(p, "document") ?? GetString(p, "documentId") ?? string.Empty;
        AnimCommitResult res = AssetSession.Commit(new AnimAssetCommitRequest
        {
            DocumentId = docId, Kind = kind,
            ExpectedRevision = GetUInt64(p, "expectedRevision"),
            RequestId = GetString(p, "requestId") ?? string.Empty,
            Actor = ParseActor(p),
            Summary = GetString(p, "summary") ?? string.Empty,
            Operations = ParseAssetOperations(p),
        });
        changed = res.Ok && !res.Replayed ? (docId, res.Revision) : null;
        return WriteCommitResult(docId, res);
    }

    private string HandleUndoRedoAsset(JsonElement p, AnimAssetDocKind kind, bool isUndo, out (string Doc, ulong Rev)? changed)
    {
        changed = null;
        if (AssetSession is null) return MakeError("DocumentNotFound", "No binding/override asset session attached.");
        AssetSession.Policy = _session.Policy;
        string docId = GetString(p, "document") ?? GetString(p, "documentId") ?? string.Empty;
        ulong? targetRev = p.TryGetProperty("targetRevision", out JsonElement tr) && tr.ValueKind == JsonValueKind.Number ? tr.GetUInt64() : null;
        AnimActorKind? filter = p.TryGetProperty("actorFilter", out JsonElement af) && af.ValueKind == JsonValueKind.String &&
            Enum.TryParse<AnimActorKind>(af.GetString(), ignoreCase: true, out AnimActorKind parsed) ? parsed : null;
        var req = new AnimAssetUndoRequest
        {
            DocumentId = docId, Kind = kind,
            ExpectedRevision = GetUInt64(p, "expectedRevision"),
            RequestId = GetString(p, "requestId") ?? string.Empty,
            Actor = ParseActor(p),
            TargetRevision = targetRev,
            ActorFilter = filter,
        };
        AnimCommitResult res = isUndo ? AssetSession.Undo(req) : AssetSession.Redo(req);
        changed = res.Ok && !res.Replayed ? (docId, res.Revision) : null;
        return WriteCommitResult(docId, res);
    }

    private string HandleSaveAsset(JsonElement p, AnimAssetDocKind kind, out (string Doc, ulong Rev, string? Path)? saved)
    {
        saved = null;
        if (AssetSession is null) return MakeError("DocumentNotFound", "No binding/override asset session attached.");
        AssetSession.Policy = _session.Policy;
        string docId = GetString(p, "document") ?? GetString(p, "documentId") ?? string.Empty;
        AnimActorKind actor = ParseActor(p);
        if (actor == AnimActorKind.Ai && !_session.Policy.AllowAiDiskSave)
            return MakeError("ScopeDenied", "AI disk save is disabled by session policy.");
        string? path = GetString(p, "path");
        bool force = p.TryGetProperty("forceOverwrite", out JsonElement fo) && fo.ValueKind == JsonValueKind.True;
        AnimSaveResult res = AssetSession.Save(kind, docId, path, force, actor);
        if (res.Ok) saved = (docId, res.SavedRevision, res.Path);
        return WriteSaveResult(docId, res);
    }

    private static string WriteSaveResult(string docId, AnimSaveResult res) => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteBoolean("ok", res.Ok);
        w.WriteString("document", docId);
        w.WriteNumber("savedRevision", res.SavedRevision);
        if (!string.IsNullOrEmpty(res.Path)) w.WriteString("path", res.Path);
        if (!string.IsNullOrEmpty(res.FileDigest)) w.WriteString("fileDigest", res.FileDigest);
        w.WritePropertyName("diagnostics");
        WriteDiagnostics(w, res.Diagnostics);
        w.WriteEndObject();
    });

    private static List<AnimClipOperation> ParseClipOperations(JsonElement p)
    {
        var ops = new List<AnimClipOperation>();
        if (!p.TryGetProperty("operations", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array) return ops;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            AnimClipOperation? op = JsonSerializer.Deserialize<AnimClipOperation>(item.GetRawText(), AnimationControllerDocument.JsonOptions);
            if (op is not null) ops.Add(op);
        }
        return ops;
    }

    private static List<AnimAssetOperation> ParseAssetOperations(JsonElement p)
    {
        var ops = new List<AnimAssetOperation>();
        if (!p.TryGetProperty("operations", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array) return ops;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            AnimAssetOperation? op = JsonSerializer.Deserialize<AnimAssetOperation>(item.GetRawText(), AnimationControllerDocument.JsonOptions);
            if (op is not null) ops.Add(op);
        }
        return ops;
    }

    private string ResolveDocumentId(JsonElement p)
    {
        string? id = GetString(p, "document") ?? GetString(p, "documentId");
        if (!string.IsNullOrWhiteSpace(id)) return id;
        IReadOnlyList<string> ids = _session.ListDocumentIds();
        return ids.Count == 1 ? ids[0] : string.Empty;
    }

    private static string WriteCommitResult(string docId, AnimCommitResult res) => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteBoolean("ok", res.Ok);
        w.WriteBoolean("replayed", res.Replayed);
        w.WriteString("document", docId);
        w.WriteNumber("revision", res.Revision);
        w.WriteString("requestId", res.RequestId);
        w.WriteString("actor", res.Actor.ToString());
        w.WriteString("semanticHash", res.SemanticHash);
        w.WritePropertyName("diffs");
        WriteDiffs(w, res.Diffs);
        w.WritePropertyName("diagnostics");
        WriteDiagnostics(w, res.Diagnostics);
        if (res.ChangedSinceExpected.Count > 0)
        {
            w.WritePropertyName("changedSinceExpected");
            w.WriteStartArray();
            foreach (AnimTargetPath tp in res.ChangedSinceExpected)
                w.WriteStringValue($"{tp.Aspect}:{tp.ObjectId}.{tp.Field}");
            w.WriteEndArray();
        }
        w.WriteEndObject();
    });

    private static List<AnimOperation> ParseOperations(JsonElement p)
    {
        var ops = new List<AnimOperation>();
        if (!p.TryGetProperty("operations", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array) return ops;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            AnimOperation? op = JsonSerializer.Deserialize<AnimOperation>(item.GetRawText(), AnimationControllerDocument.JsonOptions);
            if (op is not null) ops.Add(op);
        }
        return ops;
    }

    private static AnimScope? ParseScope(JsonElement p)
    {
        if (!p.TryGetProperty("scope", out JsonElement sc) || sc.ValueKind != JsonValueKind.Object) return null;
        return JsonSerializer.Deserialize<AnimScope>(sc.GetRawText(), AnimationControllerDocument.JsonOptions);
    }

    private static AnimActorKind ParseActor(JsonElement p)
    {
        string? s = GetString(p, "actor");
        return Enum.TryParse<AnimActorKind>(s, ignoreCase: true, out AnimActorKind a) ? a : AnimActorKind.Human;
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static ulong GetUInt64(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.Number ? el.GetUInt64() : 0UL;

    private static void WriteDiagnostics(Utf8JsonWriter w, IReadOnlyList<AnimDiagnostic> diags)
    {
        w.WriteStartArray();
        foreach (AnimDiagnostic d in diags)
        {
            w.WriteStartObject();
            w.WriteString("code", d.Code.ToString());
            if (!string.IsNullOrEmpty(d.ObjectId)) w.WriteString("objectId", d.ObjectId);
            if (!string.IsNullOrEmpty(d.Field)) w.WriteString("field", d.Field);
            if (d.Tick.HasValue) w.WriteNumber("tick", d.Tick.Value);
            if (d.Expected is not null) w.WriteString("expected", d.Expected);
            if (d.Actual is not null) w.WriteString("actual", d.Actual);
            if (d.Suggestion is not null) w.WriteString("suggestion", d.Suggestion);
            w.WriteString("message", d.Message);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private static void WriteDiffs(Utf8JsonWriter w, IReadOnlyList<AnimDiffEntry> diffs)
    {
        w.WriteStartArray();
        foreach (AnimDiffEntry d in diffs)
        {
            w.WriteStartObject();
            w.WriteString("objectId", d.ObjectId);
            w.WriteString("aspect", d.Aspect);
            w.WriteString("field", d.Field);
            if (d.OldValue is not null) w.WriteString("oldValue", d.OldValue);
            if (d.NewValue is not null) w.WriteString("newValue", d.NewValue);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private static string WriteJson(Action<Utf8JsonWriter> write)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) write(w);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string MakeError(string code, string message) => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteBoolean("ok", false);
        w.WriteString("error", code);
        w.WriteString("message", message);
        w.WriteEndObject();
    });

    private static void WriteDiscoveryFile(string path, AnimSessionDiscovery d)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string content = WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("protocol", d.Protocol);
            w.WriteNumber("port", d.Port);
            w.WriteString("token", d.Token);
            w.WriteNumber("pid", d.Pid);
            if (d.ProjectRoot is not null) w.WriteString("projectRoot", d.ProjectRoot);
            w.WriteEndObject();
        });
        string tmp = $"{path}.tmp.{Environment.ProcessId}";
        File.WriteAllText(tmp, content + "\n", new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
}

public sealed class AnimationAuthoringClient : IDisposable
{
    private readonly TcpClient _client;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly string _token;

    public AnimationAuthoringClient(AnimSessionDiscovery discovery) : this(discovery.Port, discovery.Token) { }

    public AnimationAuthoringClient(int port, string token)
    {
        _token = token;
        _client = new TcpClient();
        _client.Connect(IPAddress.Loopback, port);
        NetworkStream stream = _client.GetStream();
        _reader = new StreamReader(stream, new UTF8Encoding(false), leaveOpen: true);
        _writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\n", AutoFlush = true };
    }

    public string CallRaw(string method, Action<Utf8JsonWriter>? writeParams = null)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("token", _token);
            w.WriteString("method", method);
            w.WritePropertyName("params");
            w.WriteStartObject();
            writeParams?.Invoke(w);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        _writer.WriteLine(Encoding.UTF8.GetString(ms.ToArray()));
        return _reader.ReadLine() ?? throw new IOException("Animation authoring server closed connection.");
    }

    public void Dispose()
    {
        _writer.Dispose();
        _reader.Dispose();
        _client.Dispose();
    }
}
