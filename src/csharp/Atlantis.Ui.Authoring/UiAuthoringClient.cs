using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Atlantis.Ui.Authoring;

public sealed class UiAuthoringClient : IDisposable
{
    private readonly TcpClient _client;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly string _token;

    public UiAuthoringClient(UiSessionDiscovery discovery)
        : this(discovery.Port, discovery.Token) { }

    public UiAuthoringClient(int port, string token)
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
        return _reader.ReadLine() ?? throw new IOException("UI authoring server closed connection.");
    }

    public UiCommitReceipt Commit(UiCommitRequest request)
    {
        string raw = CallRaw("ui.commit", w =>
        {
            w.WriteString("document", request.DocumentId);
            w.WriteNumber("expectedRevision", request.ExpectedRevision);
            w.WriteString("requestId", request.RequestId);
            w.WriteString("actor", request.Actor.ToString());
            if (request.Summary is not null) w.WriteString("summary", request.Summary);
            if (request.Scope is not null) { w.WritePropertyName("scope"); UiAuthoringProtocol.WriteScope(w, request.Scope); }
            w.WritePropertyName("operations");
            UiAuthoringProtocol.WriteOperations(w, request.Operations);
        });
        using JsonDocument doc = JsonDocument.Parse(raw);
        return UiAuthoringProtocol.ParseReceipt(doc.RootElement);
    }

    public UiCommitReceipt Redo(string documentId, ulong expectedRevision, string requestId, ulong? targetRevision = null)
    {
        string raw = CallRaw("ui.redo", w =>
        {
            w.WriteString("document", documentId);
            w.WriteNumber("expectedRevision", expectedRevision);
            w.WriteString("requestId", requestId);
            if (targetRevision.HasValue) w.WriteNumber("targetRevision", targetRevision.Value);
        });
        using JsonDocument doc = JsonDocument.Parse(raw);
        return UiAuthoringProtocol.ParseReceipt(doc.RootElement);
    }

    public UiCommitReceipt Undo(string documentId, ulong expectedRevision, string requestId, ulong? targetRevision = null, bool confirmCascade = false)
    {
        string raw = CallRaw("ui.undo", w =>
        {
            w.WriteString("document", documentId);
            w.WriteNumber("expectedRevision", expectedRevision);
            w.WriteString("requestId", requestId);
            if (targetRevision.HasValue) w.WriteNumber("targetRevision", targetRevision.Value);
            if (confirmCascade) w.WriteBoolean("confirmCascade", true);
        });
        using JsonDocument doc = JsonDocument.Parse(raw);
        return UiAuthoringProtocol.ParseReceipt(doc.RootElement);
    }

    public (ulong Revision, string Json) Read(string documentId)
    {
        string raw = CallRaw("ui.read", w => w.WriteString("document", documentId));
        using JsonDocument doc = JsonDocument.Parse(raw);
        JsonElement r = doc.RootElement;
        if (!r.GetProperty("ok").GetBoolean())
            throw new InvalidOperationException(UiAuthoringProtocol.GetString(r, "message") ?? "ui.read failed.");
        return (r.GetProperty("revision").GetUInt64(), r.GetProperty("json").GetString() ?? string.Empty);
    }

    public void Dispose()
    {
        _writer.Dispose();
        _reader.Dispose();
        _client.Dispose();
    }
}
