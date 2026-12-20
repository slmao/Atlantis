using System;
using System.IO;
using System.Text;
using System.Text.Json;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;

namespace Atlantis.Ui.Cli;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: Atlantis.Ui.Cli <validate|new|commit|read|describe|undo|save> [options]");
            return 2;
        }

        try
        {
            string cmd = args[0];
            string? sessionFile = GetOption(args, "--session");
            if (!string.IsNullOrWhiteSpace(sessionFile))
                return RunRemote(cmd, args, sessionFile);
            return RunLocal(cmd, args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static int RunLocal(string cmd, string[] args)
    {
        var session = new UiAuthoringSession();
        switch (cmd)
        {
            case "new":
            {
                string id = GetRequired(args, "--id");
                string outPath = GetRequired(args, "--out");
                session.NewDocument(id);
                UiSaveResult saved = session.Save(id, outPath);
                Console.WriteLine(SerializeSave(saved));
                return saved.Ok ? 0 : 1;
            }
            case "validate":
            {
                string path = GetRequired(args, "--file");
                var (doc, rev, diags) = session.OpenFile(path);
                if (doc is null || diags.Count > 0)
                {
                    Console.WriteLine(SerializeDiagnostics(false, rev, diags));
                    return 1;
                }
                var schemaDiags = session.Catalog.ValidateDocument(doc);
                bool ok = schemaDiags.Count == 0;
                Console.WriteLine(SerializeDiagnostics(ok, rev, schemaDiags));
                return ok ? 0 : 1;
            }
            case "commit":
            {
                string path = GetRequired(args, "--file");
                string txPath = GetRequired(args, "--tx");
                var (doc, _, openDiags) = session.OpenFile(path);
                if (doc is null) { Console.WriteLine(SerializeDiagnostics(false, 0, openDiags)); return 1; }

                using JsonDocument txDoc = JsonDocument.Parse(File.ReadAllText(txPath, Encoding.UTF8));
                JsonElement r = txDoc.RootElement;
                ulong expected = r.TryGetProperty("expectedRevision", out JsonElement er) ? er.GetUInt64() : 1;
                string reqId = r.TryGetProperty("requestId", out JsonElement rq) && rq.ValueKind == JsonValueKind.String ? rq.GetString()! : Guid.NewGuid().ToString("N");
                var ops = UiAuthoringProtocol.ParseOperations(r.GetProperty("operations"));
                UiCommitReceipt receipt = session.Commit(new UiCommitRequest(doc.Id, expected, reqId, ops));
                if (receipt.Ok && HasFlag(args, "--save"))
                    _ = session.Save(doc.Id, path);
                Console.WriteLine(SerializeReceipt(receipt));
                return receipt.Ok ? 0 : 1;
            }
            default:
                Console.Error.WriteLine($"Unknown local command '{cmd}'.");
                return 2;
        }
    }

    private static int RunRemote(string cmd, string[] args, string sessionFile)
    {
        UiSessionDiscovery disc = UiAuthoringServer.LoadDiscoveryFile(sessionFile);
        using var client = new UiAuthoringClient(disc);
        string method = cmd.StartsWith("ui.", StringComparison.Ordinal) ? cmd : $"ui.{cmd}";
        string? payloadPath = GetOption(args, "--tx");
        string raw = payloadPath is not null
            ? CallWithJsonObject(client, method, File.ReadAllText(payloadPath, Encoding.UTF8))
            : client.CallRaw(method, w =>
            {
                string? docId = GetOption(args, "--doc");
                string? path = GetOption(args, "--file");
                string? reqId = GetOption(args, "--request-id");
                string? revStr = GetOption(args, "--expected-revision");
                if (docId is not null) w.WriteString("document", docId);
                if (path is not null) w.WriteString("path", path);
                if (reqId is not null) w.WriteString("requestId", reqId);
                if (revStr is not null && ulong.TryParse(revStr, out ulong rev)) w.WriteNumber("expectedRevision", rev);
            });
        Console.WriteLine(raw);
        using JsonDocument resp = JsonDocument.Parse(raw);
        return resp.RootElement.TryGetProperty("ok", out JsonElement okEl) && okEl.GetBoolean() ? 0 : 1;
    }

    private static string CallWithJsonObject(UiAuthoringClient client, string method, string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return client.CallRaw(method, w =>
        {
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                prop.WriteTo(w);
        });
    }

    private static string SerializeReceipt(UiCommitReceipt r)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) UiAuthoringProtocol.WriteReceipt(w, r);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string SerializeSave(UiSaveResult s)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", s.Ok);
            w.WriteString("document", s.DocumentId);
            w.WriteNumber("revision", s.Revision);
            if (s.Path is not null) w.WriteString("path", s.Path);
            if (s.Sha256 is not null) w.WriteString("sha256", s.Sha256);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string SerializeDiagnostics(bool ok, ulong rev, System.Collections.Generic.IReadOnlyList<UiDiagnostic> diags)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", ok);
            w.WriteNumber("revision", rev);
            w.WritePropertyName("diagnostics");
            UiAuthoringProtocol.WriteDiagnostics(w, diags);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string? GetOption(string[] args, string name)
    {
        for (int i = 1; i + 1 < args.Length; ++i)
            if (args[i] == name) return args[i + 1];
        return null;
    }

    private static string GetRequired(string[] args, string name) =>
        GetOption(args, name) ?? throw new ArgumentException($"Missing required option {name}.");

    private static bool HasFlag(string[] args, string flag)
    {
        for (int i = 1; i < args.Length; ++i)
            if (args[i] == flag) return true;
        return false;
    }
}
