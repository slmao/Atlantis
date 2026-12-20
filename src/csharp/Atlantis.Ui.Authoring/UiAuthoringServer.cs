using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Ui.Core;

namespace Atlantis.Ui.Authoring;

public sealed record UiSessionDiscovery(string Protocol, int Port, string Token, int Pid, string? ProjectRoot);

// Loopback 127.0.0.1 single-writer JSON-lines server serializing concurrent clients onto one UiAuthoringSession.
public sealed class UiAuthoringServer : IDisposable
{
    private readonly UiAuthoringSession _session;
    private readonly object _writerLock = new();
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly string _token;
    private readonly string? _discoveryPath;
    private readonly Task _acceptLoop;
    private bool _disposed;

    public UiAuthoringServer(UiAuthoringSession session, string? projectRoot = null, string? discoveryFilePath = null)
    {
        _session = session;
        _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _discoveryPath = discoveryFilePath;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Discovery = new UiSessionDiscovery(UiAuthoringProtocol.ProtocolId, Port, _token, Environment.ProcessId, projectRoot);
        if (!string.IsNullOrWhiteSpace(_discoveryPath)) WriteDiscoveryFile(_discoveryPath, Discovery);
        _acceptLoop = Task.Run(AcceptClientsAsync);
    }

    public int Port { get; }
    public UiSessionDiscovery Discovery { get; }
    public event Action<string, ulong>? DocumentChanged;
    // Optional callback exposing live editor active document & selection to ui.describe (Spec 0254 R2).
    public Func<(string? ActiveDocumentId, string? SelectedNodeId)>? EditorContextProvider { get; set; }

    // Serializes in-process editor mutations against concurrent loopback client requests.
    public T RunExclusive<T>(Func<UiAuthoringSession, T> action)
    {
        lock (_writerLock) return action(_session);
    }

    public static UiSessionDiscovery LoadDiscoveryFile(string path)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
        JsonElement r = doc.RootElement;
        return new(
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
        try
        {
            using JsonDocument jdoc = JsonDocument.Parse(line);
            JsonElement req = jdoc.RootElement;
            string? token = UiAuthoringProtocol.GetString(req, "token");
            if (!string.Equals(token, _token, StringComparison.Ordinal))
                return MakeSimpleError("Unauthorized", "Invalid or missing session bearer token.");

            string method = UiAuthoringProtocol.GetString(req, "method") ?? string.Empty;
            JsonElement p = req.TryGetProperty("params", out JsonElement pe) && pe.ValueKind == JsonValueKind.Object ? pe : req;

            lock (_writerLock)
            {
                response = method switch
                {
                    "ui.new" => HandleNew(p),
                    "ui.open" => HandleOpen(p),
                    "ui.describe" => HandleDescribe(),
                    "ui.read" => HandleRead(p),
                    "ui.queryLayout" => HandleQueryLayout(p),
                    "ui.previewDiff" => HandlePreviewDiff(p),
                    "ui.propose" or "ui.validate" => HandlePropose(p),
                    "ui.commit" => HandleCommit(p, out changed),
                    "ui.validateAndRepair" => HandleValidateAndRepair(p, out changed),
                    "ui.setLock" => HandleSetLock(p, out changed),
                    "ui.receipt" => HandleReceipt(p),
                    "ui.undo" => HandleUndo(p, out changed),
                    "ui.redo" => HandleRedo(p, out changed),
                    "ui.save" => HandleSave(p),
                    _ => MakeSimpleError("UnknownMethod", $"Unsupported method '{method}'."),
                };
            }
        }
        catch (Exception ex)
        {
            return MakeSimpleError("InvalidRequest", ex.Message);
        }

        // Notify subscribers outside request error boundary so UI-thread or listener faults never corrupt a committed receipt (Spec 0249 R2).
        if (changed is { } c)
        {
            try { DocumentChanged?.Invoke(c.Doc, c.Rev); }
            catch { }
        }
        return response;
    }

    private string HandleNew(JsonElement p)
    {
        string id = UiAuthoringProtocol.GetString(p, "document") ?? string.Empty;
        var (doc, rev) = _session.NewDocument(id);
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteString("document", doc.Id);
            w.WriteNumber("revision", rev);
            w.WriteString("json", UiDocumentCodec.Serialize(doc));
            w.WriteEndObject();
        });
    }

    private string HandleOpen(JsonElement p)
    {
        string? path = UiAuthoringProtocol.GetString(p, "path");
        string? json = UiAuthoringProtocol.GetString(p, "json");
        ulong initRev = p.TryGetProperty("initialRevision", out JsonElement ir) && ir.ValueKind == JsonValueKind.Number ? ir.GetUInt64() : 1;
        var (doc, rev, diags) = !string.IsNullOrWhiteSpace(path) ? _session.OpenFile(path, initRev) : _session.OpenJson(json ?? string.Empty, initialRevision: initRev);
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", doc is not null && !diags.Any(d => d.Severity == UiDiagnosticSeverity.Error));
            if (doc is not null) w.WriteString("document", doc.Id);
            w.WriteNumber("revision", rev);
            w.WritePropertyName("diagnostics");
            UiAuthoringProtocol.WriteDiagnostics(w, diags);
            w.WriteEndObject();
        });
    }

    private string HandleDescribe() => WriteJson(w =>
    {
        (string? activeDoc, string? selectedNode) = EditorContextProvider?.Invoke() ?? (null, null);
        IReadOnlyList<string> docIds = _session.ListDocumentIds();
        activeDoc ??= docIds.Count > 0 ? docIds[0] : null;
        UiSessionPolicy pol = _session.Policy;

        w.WriteStartObject();
        w.WriteBoolean("ok", true);
        w.WriteString("protocol", UiAuthoringProtocol.ProtocolId);
        if (!string.IsNullOrWhiteSpace(Discovery.ProjectRoot)) w.WriteString("projectRoot", Discovery.ProjectRoot);
        if (!string.IsNullOrWhiteSpace(activeDoc)) w.WriteString("activeDocument", activeDoc);
        if (!string.IsNullOrWhiteSpace(selectedNode)) w.WriteString("selectedNodeId", selectedNode);

        w.WritePropertyName("documents");
        w.WriteStartArray();
        foreach (string id in docIds) w.WriteStringValue(id);
        w.WriteEndArray();
        w.WritePropertyName("widgets");
        w.WriteStartArray();
        foreach (string name in _session.Catalog.Widgets.Keys.OrderBy(k => k, StringComparer.Ordinal)) w.WriteStringValue(name);
        w.WriteEndArray();
        w.WritePropertyName("canvasFitModes");
        w.WriteStartArray();
        w.WriteStringValue("contain");
        w.WriteStringValue("stretch");
        w.WriteStringValue("none");
        w.WriteStringValue("responsive");
        w.WriteEndArray();
        w.WritePropertyName("overlayLayers");
        w.WriteStartArray();
        w.WriteStringValue("base");
        w.WriteStringValue("window");
        w.WriteStringValue("popup");
        w.WriteStringValue("modal");
        w.WriteStringValue("tooltip");
        w.WriteEndArray();
        w.WritePropertyName("animationProperties");
        w.WriteStartArray();
        w.WriteStringValue("opacity");
        w.WriteStringValue("offsetX");
        w.WriteStringValue("offsetY");
        w.WriteStringValue("scale");
        w.WriteStringValue("color");
        w.WriteEndArray();
        w.WritePropertyName("easingKinds");
        w.WriteStartArray();
        w.WriteStringValue("linear");
        w.WriteStringValue("easeOutCubic");
        w.WriteStringValue("easeInOutCubic");
        w.WriteStringValue("easeInCubic");
        w.WriteStringValue("easeOutQuad");
        w.WriteStringValue("easeInQuad");
        w.WriteStringValue("easeOutBack");
        w.WriteStringValue("step");
        w.WriteEndArray();
        w.WritePropertyName("interruptPolicies");
        w.WriteStartArray();
        w.WriteStringValue("reset");
        w.WriteStringValue("snapToEnd");
        w.WriteStringValue("holdCurrent");
        w.WriteStringValue("blendFromCurrent");
        w.WriteEndArray();
        w.WritePropertyName("transitionTriggers");
        w.WriteStartArray();
        w.WriteStringValue("controller");
        w.WriteStringValue("overlay");
        w.WriteStringValue("manual");
        w.WriteEndArray();
        w.WritePropertyName("selectionModes");
        w.WriteStartArray();
        w.WriteStringValue("single");
        w.WriteStringValue("multiple");
        w.WriteStringValue("none");
        w.WriteEndArray();
        w.WritePropertyName("touchScrollArbitrationModes");
        w.WriteStartArray();
        w.WriteStringValue("auto");
        w.WriteStringValue("scrollFirst");
        w.WriteStringValue("dragFirst");
        w.WriteEndArray();
        w.WritePropertyName("inputDevices");
        w.WriteStartArray();
        w.WriteStringValue("MouseKeyboard");
        w.WriteStringValue("Touch");
        w.WriteStringValue("Gamepad");
        w.WriteEndArray();
        // Schema projection for every widget so Editor and AI share identical property/event/constraint metadata (Spec 0255 R4, Spec 0258 R4).
        w.WritePropertyName("widgetSchemas");
        w.WriteStartObject();
        foreach (string name in _session.Catalog.Widgets.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            UiWidgetSchema ws = _session.Catalog.Widgets[name];
            w.WritePropertyName(name);
            w.WriteStartObject();
            w.WriteBoolean("allowsChildren", ws.AllowsChildren);
            w.WritePropertyName("properties");
            w.WriteStartArray();
            foreach (string pn in ws.Properties.Keys.OrderBy(k => k, StringComparer.Ordinal)) w.WriteStringValue(pn);
            w.WriteEndArray();
            w.WritePropertyName("enums");
            w.WriteStartObject();
            foreach (var pkv in ws.Properties.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                if (pkv.Value.AllowedEnums is not { Count: > 0 } vals) continue;
                w.WritePropertyName(pkv.Key);
                w.WriteStartArray();
                foreach (string evVal in vals) w.WriteStringValue(evVal);
                w.WriteEndArray();
            }
            w.WriteEndObject();
            w.WritePropertyName("events");
            w.WriteStartArray();
            foreach (string ev in ws.Events.OrderBy(k => k, StringComparer.Ordinal)) w.WriteStringValue(ev);
            w.WriteEndArray();
            if (ws.ChildControlledProps.Count > 0)
            {
                w.WritePropertyName("childControlledProps");
                w.WriteStartArray();
                foreach (string cp in ws.ChildControlledProps.OrderBy(k => k, StringComparer.Ordinal)) w.WriteStringValue(cp);
                w.WriteEndArray();
            }
            w.WriteEndObject();
        }
        w.WriteEndObject();
        w.WritePropertyName("components");
        w.WriteStartArray();
        foreach (string name in _session.Catalog.Components.Keys.OrderBy(k => k, StringComparer.Ordinal)) w.WriteStringValue(name);
        w.WriteEndArray();
        w.WritePropertyName("dataPorts");
        w.WriteStartArray();
        if (_session.Ports is not null)
            foreach (string p in _session.Ports.DataPorts.Keys.OrderBy(k => k, StringComparer.Ordinal)) w.WriteStringValue(p);
        w.WriteEndArray();
        w.WritePropertyName("actionPorts");
        w.WriteStartArray();
        if (_session.Ports is not null)
            foreach (string a in _session.Ports.ActionPorts.Keys.OrderBy(k => k, StringComparer.Ordinal)) w.WriteStringValue(a);
        w.WriteEndArray();
        w.WritePropertyName("themes");
        w.WriteStartArray();
        if (_session.ProjectCatalog is not null)
            foreach (string t in _session.ProjectCatalog.Themes.Themes.Keys.OrderBy(k => k, StringComparer.Ordinal)) w.WriteStringValue(t);
        w.WriteEndArray();

        // Live session authorization policy so AI agents inspect actual permissions before writing (Spec 0254 R2).
        w.WritePropertyName("policy");
        w.WriteStartObject();
        w.WriteBoolean("allowAiDraftWrites", pol.AllowAiDraftWrites);
        w.WriteBoolean("allowAiDiskSave", pol.AllowAiDiskSave);
        w.WriteBoolean("allowAiUndoHuman", pol.AllowAiUndoHuman);
        w.WriteNumber("maxAiRepairAttempts", pol.MaxAiRepairAttempts);
        w.WriteNumber("maxAiOperations", pol.MaxAiOperations);
        if (!string.IsNullOrWhiteSpace(pol.AuthorizedProjectRoot)) w.WriteString("authorizedProjectRoot", pol.AuthorizedProjectRoot);
        if (!string.IsNullOrWhiteSpace(pol.AuthorizedDocumentId)) w.WriteString("authorizedDocumentId", pol.AuthorizedDocumentId);
        if (pol.AllowedOperations is not null)
        {
            w.WritePropertyName("allowedOperations");
            w.WriteStartArray();
            foreach (UiOpKind op in pol.AllowedOperations.OrderBy(static o => o)) w.WriteStringValue(op.ToString());
            w.WriteEndArray();
        }
        if (pol.AiScopeCeiling is not null)
        {
            w.WritePropertyName("scopeCeiling");
            UiAuthoringProtocol.WriteScope(w, pol.AiScopeCeiling);
        }
        w.WriteEndObject();

        // Component required bindings, slots, and exposed parts + data port metadata (Spec 0254 R2/R3).
        if (_session.ProjectCatalog is { } pc)
        {
            w.WritePropertyName("componentDetails");
            w.WriteStartObject();
            foreach (var kv in pc.Components.Components.OrderBy(static c => c.Key, StringComparer.Ordinal))
            {
                var def = kv.Value;
                w.WritePropertyName(kv.Key);
                w.WriteStartObject();
                w.WriteString("version", def.Version);
                w.WriteString("digest", def.Digest);
                w.WritePropertyName("parameters");
                w.WriteStartObject();
                foreach (var pkv in def.Parameters.OrderBy(static p => p.Key, StringComparer.Ordinal))
                {
                    w.WritePropertyName(pkv.Key);
                    w.WriteStartObject();
                    w.WriteString("kind", pkv.Value.Kind.ToString());
                    if (pkv.Value.DefaultValue is not null) { w.WritePropertyName("default"); pkv.Value.DefaultValue.WriteJson(w); }
                    if (pkv.Value.AllowedEnums is { Count: > 0 })
                    {
                        w.WritePropertyName("allowedEnums");
                        w.WriteStartArray();
                        foreach (string ae in pkv.Value.AllowedEnums) w.WriteStringValue(ae);
                        w.WriteEndArray();
                    }
                    w.WriteEndObject();
                }
                w.WriteEndObject();
                w.WritePropertyName("requiredBindings");
                w.WriteStartArray();
                foreach (string rb in def.RequiredBindings.OrderBy(static r => r, StringComparer.Ordinal)) w.WriteStringValue(rb);
                w.WriteEndArray();
                w.WritePropertyName("slots");
                w.WriteStartArray();
                foreach (string sl in def.Slots.Keys.OrderBy(static s => s, StringComparer.Ordinal)) w.WriteStringValue(sl);
                w.WriteEndArray();
                w.WritePropertyName("parts");
                w.WriteStartArray();
                foreach (string pt in def.Parts.Keys.OrderBy(static p => p, StringComparer.Ordinal)) w.WriteStringValue(pt);
                w.WriteEndArray();
                if (def.Controllers.Count > 0)
                {
                    w.WritePropertyName("controllers");
                    w.WriteStartArray();
                    foreach (var ctrl in def.Controllers)
                    {
                        w.WriteStartObject();
                        w.WriteString("name", ctrl.Name);
                        w.WriteString("defaultPage", ctrl.DefaultPage);
                        w.WritePropertyName("pages");
                        w.WriteStartArray();
                        foreach (string pg in ctrl.Pages) w.WriteStringValue(pg);
                        w.WriteEndArray();
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }
                var upgrades = pc.Components.FindByName(def.Id).Where(c => !string.Equals(c.Specifier, def.Specifier, StringComparison.Ordinal)).ToList();
                if (upgrades.Count > 0)
                {
                    w.WritePropertyName("availableUpgrades");
                    w.WriteStartArray();
                    foreach (var up in upgrades)
                    {
                        w.WriteStartObject();
                        w.WriteString("specifier", up.Specifier);
                        w.WriteString("digest", up.Digest);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }
                w.WriteEndObject();
            }
            w.WriteEndObject();

            w.WritePropertyName("dataPortDetails");
            w.WriteStartObject();
            foreach (var kv in pc.DataPorts.OrderBy(static d => d.Key, StringComparer.Ordinal))
            {
                w.WritePropertyName(kv.Key);
                w.WriteStartObject();
                w.WriteString("kind", kv.Value.Kind.ToString());
                if (kv.Value.SampleValue is not null) w.WriteString("sampleValue", kv.Value.SampleValue);
                if (kv.Value.Format is not null) w.WriteString("format", kv.Value.Format);
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }

        if (!string.IsNullOrWhiteSpace(activeDoc) && _session.TryRead(activeDoc, out UiDocument? aDoc, out _, out _) && aDoc is not null)
        {
            w.WritePropertyName("activeSlots");
            w.WriteStartObject();
            WriteInstanceSlotsRecursive(w, aDoc.Root);
            w.WriteEndObject();
        }

        w.WriteEndObject();
    });

    private void WriteInstanceSlotsRecursive(Utf8JsonWriter w, UiNode node)
    {
        if (node.Component is not null && _session.ProjectCatalog is { } pc &&
            pc.Components.TryGet(node.Component.Specifier, out var def) && def is not null && def.Slots.Count > 0)
        {
            w.WritePropertyName(node.Id);
            w.WriteStartArray();
            foreach (string sl in def.Slots.Keys.OrderBy(static s => s, StringComparer.Ordinal)) w.WriteStringValue(sl);
            w.WriteEndArray();
        }
        foreach (UiNode child in node.Children) WriteInstanceSlotsRecursive(w, child);
        foreach (var kv in node.Slots)
            foreach (UiNode sChild in kv.Value) WriteInstanceSlotsRecursive(w, sChild);
    }

    private string HandleRead(JsonElement p)
    {
        string id = UiAuthoringProtocol.GetString(p, "document") ?? string.Empty;
        if (!_session.TryRead(id, out UiDocument? doc, out ulong rev, out UiLockSet? locks) || doc is null)
            return MakeSimpleError("NotFound", $"Document '{id}' is not open.");
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteString("document", doc.Id);
            w.WriteNumber("revision", rev);
            w.WriteString("json", doc.IsReadOnlyFutureVersion ? (doc.RawFutureJson ?? string.Empty) : UiDocumentCodec.Serialize(doc));
            w.WritePropertyName("locks");
            UiAuthoringProtocol.WriteLocks(w, locks ?? new UiLockSet());
            w.WriteEndObject();
        });
    }

    private string HandleQueryLayout(JsonElement p)
    {
        string id = UiAuthoringProtocol.GetString(p, "document") ?? string.Empty;
        if (!_session.TryRead(id, out UiDocument? doc, out ulong rev, out _) || doc is null)
            return MakeSimpleError("NotFound", $"Document '{id}' is not open.");
        string locale = UiAuthoringProtocol.GetString(p, "locale") ?? "en";
        var probes = UiPreviewDiffEngine.QueryLayout(doc, _session.ProjectCatalog, UiAuthoringProtocol.ParseViewports(p), locale);
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteString("document", doc.Id);
            w.WriteNumber("revision", rev);
            w.WritePropertyName("viewports");
            UiAuthoringProtocol.WriteViewportProbes(w, probes);
            w.WriteEndObject();
        });
    }

    private string HandlePreviewDiff(JsonElement p)
    {
        UiCommitRequest req = ParseCommitReq(p);
        string locale = UiAuthoringProtocol.GetString(p, "locale") ?? "en";
        UiPreviewDiffResult res = UiPreviewDiffEngine.PreviewTransaction(_session, req, UiAuthoringProtocol.ParseViewports(p), locale);
        return WriteJson(w => UiAuthoringProtocol.WritePreviewDiff(w, res));
    }

    private string HandleValidateAndRepair(JsonElement p, out (string Doc, ulong Rev)? changed)
    {
        UiCommitRequest req = ParseCommitReq(p);
        string locale = UiAuthoringProtocol.GetString(p, "locale") ?? "en";
        int maxAttempts = p.TryGetProperty("maxAttempts", out JsonElement ma) && ma.ValueKind == JsonValueKind.Number ? ma.GetInt32() : 4;
        int maxOps = p.TryGetProperty("maxOperations", out JsonElement mo) && mo.ValueKind == JsonValueKind.Number ? mo.GetInt32() : 16;
        // AutoCommit defaults to false (preview-only) unless explicitly authorized by caller and session policy (Spec 0249 R5).
        bool autoCommit = p.TryGetProperty("autoCommit", out JsonElement ac) && ac.ValueKind == JsonValueKind.True;
        var grant = new UiEditGrant(req.Scope, maxAttempts, maxOps, autoCommit);
        UiAutoRepairResult res = UiAutoRepairEngine.ValidateAndRepair(_session, req, grant, UiAuthoringProtocol.ParseViewports(p), locale);
        changed = res.Committed && !res.ReplayedFromCache && res.Receipt is { ReplayedFromCache: false } ? (req.DocumentId, res.Revision) : null;
        return WriteJson(w => UiAuthoringProtocol.WriteAutoRepairResult(w, res));
    }

    private string HandleSetLock(JsonElement p, out (string Doc, ulong Rev)? changed)
    {
        string id = UiAuthoringProtocol.GetString(p, "document") ?? string.Empty;
        ulong expected = p.TryGetProperty("expectedRevision", out JsonElement er) ? er.GetUInt64() : 0;
        string reqId = UiAuthoringProtocol.GetString(p, "requestId") ?? Guid.NewGuid().ToString("N");
        string target = UiAuthoringProtocol.GetString(p, "target") ?? string.Empty;
        string scopeStr = UiAuthoringProtocol.GetString(p, "lockScope") ?? UiAuthoringProtocol.GetString(p, "scope") ?? "subtree";
        Enum.TryParse<UiLockScope>(scopeStr, ignoreCase: true, out UiLockScope ls);
        bool locked = !p.TryGetProperty("locked", out JsonElement lk) || lk.ValueKind != JsonValueKind.False;
        var op = new UiOperation { Op = UiOpKind.SetLock, Target = target, LockScope = ls, Locked = locked };
        UiCommitReceipt receipt = _session.Commit(new UiCommitRequest(id, expected, reqId, new[] { op }, UiActorKind.Human, $"lock:{target}"));
        changed = receipt.Ok && !receipt.ReplayedFromCache ? (receipt.DocumentId, receipt.Revision) : null;
        return WriteJson(w => UiAuthoringProtocol.WriteReceipt(w, receipt));
    }

    private string HandlePropose(JsonElement p)
    {
        UiCommitRequest req = ParseCommitReq(p);
        UiProposalResult res = _session.Propose(req);
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", res.Ok);
            w.WriteNumber("baseRevision", res.BaseRevision);
            w.WriteNumber("projectedRevision", res.ProjectedRevision);
            w.WritePropertyName("diagnostics");
            UiAuthoringProtocol.WriteDiagnostics(w, res.Diagnostics);
            w.WriteEndObject();
        });
    }

    private string HandleCommit(JsonElement p, out (string Doc, ulong Rev)? changed)
    {
        UiCommitReceipt receipt = _session.Commit(ParseCommitReq(p));
        changed = receipt.Ok && !receipt.ReplayedFromCache ? (receipt.DocumentId, receipt.Revision) : null;
        return WriteJson(w => UiAuthoringProtocol.WriteReceipt(w, receipt));
    }

    private string HandleReceipt(JsonElement p)
    {
        string id = UiAuthoringProtocol.GetString(p, "document") ?? string.Empty;
        string reqId = UiAuthoringProtocol.GetString(p, "requestId") ?? string.Empty;
        UiCommitReceipt? receipt = _session.GetReceipt(id, reqId);
        return receipt is null
            ? MakeSimpleError("NotFound", $"No receipt for requestId '{reqId}'.")
            : WriteJson(w => UiAuthoringProtocol.WriteReceipt(w, receipt));
    }

    private string HandleUndo(JsonElement p, out (string Doc, ulong Rev)? changed)
    {
        string id = UiAuthoringProtocol.GetString(p, "document") ?? string.Empty;
        ulong expected = p.GetProperty("expectedRevision").GetUInt64();
        string reqId = UiAuthoringProtocol.GetString(p, "requestId") ?? string.Empty;
        ulong? targetRev = p.TryGetProperty("targetRevision", out JsonElement tr) && tr.ValueKind == JsonValueKind.Number ? tr.GetUInt64() : null;
        bool cascade = p.TryGetProperty("confirmCascade", out JsonElement cc) && cc.ValueKind == JsonValueKind.True;
        UiActorKind actor = ParseActor(p);
        UiCommitReceipt receipt = _session.Undo(id, expected, reqId, targetRev, cascade, actor);
        changed = receipt.Ok && !receipt.ReplayedFromCache ? (receipt.DocumentId, receipt.Revision) : null;
        return WriteJson(w => UiAuthoringProtocol.WriteReceipt(w, receipt));
    }

    private string HandleRedo(JsonElement p, out (string Doc, ulong Rev)? changed)
    {
        string id = UiAuthoringProtocol.GetString(p, "document") ?? string.Empty;
        ulong expected = p.GetProperty("expectedRevision").GetUInt64();
        string reqId = UiAuthoringProtocol.GetString(p, "requestId") ?? string.Empty;
        ulong? targetRev = p.TryGetProperty("targetRevision", out JsonElement tr) && tr.ValueKind == JsonValueKind.Number ? tr.GetUInt64() : null;
        UiActorKind actor = ParseActor(p);
        UiCommitReceipt receipt = _session.Redo(id, expected, reqId, targetRev, actor);
        changed = receipt.Ok && !receipt.ReplayedFromCache ? (receipt.DocumentId, receipt.Revision) : null;
        return WriteJson(w => UiAuthoringProtocol.WriteReceipt(w, receipt));
    }

    private string HandleSave(JsonElement p)
    {
        string id = UiAuthoringProtocol.GetString(p, "document") ?? string.Empty;
        string? path = UiAuthoringProtocol.GetString(p, "path");
        bool force = p.TryGetProperty("forceOverwrite", out JsonElement fo) && fo.ValueKind == JsonValueKind.True;
        UiActorKind actor = ParseActor(p);
        UiSaveResult res = _session.Save(id, path, force, actor);
        return WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", res.Ok);
            w.WriteString("document", res.DocumentId);
            w.WriteNumber("revision", res.Revision);
            if (res.Path is not null) w.WriteString("path", res.Path);
            if (res.Sha256 is not null) w.WriteString("sha256", res.Sha256);
            w.WritePropertyName("diagnostics");
            UiAuthoringProtocol.WriteDiagnostics(w, res.Diagnostics);
            w.WriteEndObject();
        });
    }

    private static UiActorKind ParseActor(JsonElement p)
    {
        string? actorStr = UiAuthoringProtocol.GetString(p, "actor");
        return Enum.TryParse<UiActorKind>(actorStr, ignoreCase: true, out UiActorKind a) ? a : UiActorKind.Human;
    }

    private static UiCommitRequest ParseCommitReq(JsonElement p)
    {
        string id = UiAuthoringProtocol.GetString(p, "document") ?? string.Empty;
        ulong expected = p.TryGetProperty("expectedRevision", out JsonElement er) ? er.GetUInt64() : 0;
        string reqId = UiAuthoringProtocol.GetString(p, "requestId") ?? Guid.NewGuid().ToString("N");
        string? actorStr = UiAuthoringProtocol.GetString(p, "actor");
        UiActorKind actor = Enum.TryParse<UiActorKind>(actorStr, ignoreCase: true, out UiActorKind a) ? a : UiActorKind.Human;
        var ops = p.TryGetProperty("operations", out JsonElement opsEl) ? UiAuthoringProtocol.ParseOperations(opsEl) : new List<UiOperation>();
        UiEditScope? scope = UiAuthoringProtocol.ParseScope(p);
        return new UiCommitRequest(id, expected, reqId, ops, actor, UiAuthoringProtocol.GetString(p, "summary"), scope);
    }

    private static string WriteJson(Action<Utf8JsonWriter> write)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) write(w);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string MakeSimpleError(string code, string message) => WriteJson(w =>
    {
        w.WriteStartObject();
        w.WriteBoolean("ok", false);
        w.WriteString("error", code);
        w.WriteString("message", message);
        w.WriteEndObject();
    });

    private static void WriteDiscoveryFile(string path, UiSessionDiscovery d)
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
