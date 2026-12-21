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
            Console.Error.WriteLine("Usage: Atlantis.Ui.Cli <validate|new|commit|read|describe|undo|redo|save|preview-diff|query-layout|validate-repair|lock|check-project|build-package|benchmark> [options]");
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
        string? uiDir = GetOption(args, "--ui-dir");
        if (string.IsNullOrWhiteSpace(uiDir))
            uiDir = UiProjectDiscovery.TryFindCatalogDirectory(GetOption(args, "--file"));
        if (!string.IsNullOrWhiteSpace(uiDir) && Directory.Exists(uiDir))
        {
            var (cat, _) = Atlantis.Ui.Core.Bindings.UiProjectCatalog.LoadFromDirectory(uiDir);
            if (cat is not null) session.AttachProjectCatalog(cat);
        }
        switch (cmd)
        {
            case "undo":
            case "redo":
            case "lock":
            {
                var diag = UiDiagnostic.Error(
                    UiErrorCode.SessionRequired,
                    $"Command '{cmd}' requires a persistent authoring session (--session <ui-session.json>).");
                Console.WriteLine(SerializeDiagnostics(false, 0, new[] { diag }));
                return 1;
            }
            case "read":
            {
                string path = GetRequired(args, "--file");
                var (doc, rev, openDiags) = session.OpenFile(path);
                if (doc is null) { Console.WriteLine(SerializeDiagnostics(false, 0, openDiags)); return 1; }
                string digest = ComputeFileSha256(path);
                Console.WriteLine(WriteJson(w =>
                {
                    w.WriteStartObject();
                    w.WriteBoolean("ok", true);
                    w.WriteString("document", doc.Id);
                    w.WriteNumber("revision", rev);
                    w.WriteString("fileDigest", digest);
                    w.WriteString("json", UiDocumentCodec.Serialize(doc));
                    w.WriteEndObject();
                }));
                return 0;
            }
            case "check-project":
            {
                string dir = GetRequired(args, "--ui-dir");
                UiProjectCheckResult res = UiProjectPackager.CheckProject(dir);
                Console.WriteLine(UiProjectPackager.SerializeCheckResult(res));
                return res.Ok ? 0 : 1;
            }
            case "build-package":
            {
                string dir = GetRequired(args, "--ui-dir");
                string outDir = GetRequired(args, "--out");
                var (ok, json) = UiProjectPackager.BuildPackage(dir, outDir);
                Console.WriteLine(json);
                return ok ? 0 : 1;
            }
            case "benchmark":
            {
                string repoRoot = GetOption(args, "--repo") ?? Directory.GetCurrentDirectory();
                string? outPath = GetOption(args, "--out");
                UiM10BenchmarkReport report = UiEfficiencyBenchmark.RunAll(repoRoot);
                string json = UiEfficiencyBenchmark.SerializeJson(report);
                if (!string.IsNullOrWhiteSpace(outPath))
                {
                    string? parent = Path.GetDirectoryName(Path.GetFullPath(outPath));
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    File.WriteAllText(outPath, json, new UTF8Encoding(false));
                }
                Console.WriteLine(json);
                return report.AggregateProtection.TotalViolations == 0 ? 0 : 1;
            }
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
                var schemaDiags = UiDocumentValidator.Validate(doc, session.Catalog, session.ProjectCatalog, session.Ports);
                bool ok = !System.Linq.Enumerable.Any(schemaDiags, static d => d.Severity == UiDiagnosticSeverity.Error);
                Console.WriteLine(SerializeDiagnostics(ok, rev, schemaDiags));
                return ok ? 0 : 1;
            }
            case "query-layout":
            {
                string path = GetRequired(args, "--file");
                var (doc, rev, openDiags) = session.OpenFile(path);
                if (doc is null) { Console.WriteLine(SerializeDiagnostics(false, 0, openDiags)); return 1; }
                string locale = GetOption(args, "--locale") ?? "en";
                var probes = UiPreviewDiffEngine.QueryLayout(doc, session.ProjectCatalog, locale: locale);
                Console.WriteLine(WriteJson(w =>
                {
                    w.WriteStartObject();
                    w.WriteBoolean("ok", true);
                    w.WriteString("document", doc.Id);
                    w.WriteNumber("revision", rev);
                    w.WritePropertyName("viewports");
                    UiAuthoringProtocol.WriteViewportProbes(w, probes);
                    w.WriteEndObject();
                }));
                return 0;
            }
            case "preview-diff":
            {
                string path = GetRequired(args, "--file");
                string txPath = GetRequired(args, "--tx");
                var (doc, _, openDiags) = session.OpenFile(path);
                if (doc is null) { Console.WriteLine(SerializeDiagnostics(false, 0, openDiags)); return 1; }
                UiCommitRequest req = LoadTxRequest(doc.Id, txPath, args);
                UiPreviewDiffResult preview = UiPreviewDiffEngine.PreviewTransaction(session, req);
                Console.WriteLine(WriteJson(w => UiAuthoringProtocol.WritePreviewDiff(w, preview)));
                return preview.Ok ? 0 : 1;
            }
            case "validate-repair":
            {
                string path = GetRequired(args, "--file");
                string txPath = GetRequired(args, "--tx");
                bool saveToDisk = HasFlag(args, "--save");
                string? expectedDigest = GetOption(args, "--file-digest");
                if (saveToDisk && string.IsNullOrWhiteSpace(expectedDigest))
                {
                    Console.WriteLine(SerializeDiagnostics(false, 0, new[] { UiDiagnostic.Error(UiErrorCode.ExternalFileModified, "File-mode write requires --file-digest <sha256> CAS token.") }));
                    return 1;
                }
                return ExecuteWithFileLock(path, saveToDisk, () =>
                {
                    if (saveToDisk && !string.Equals(ComputeFileSha256(path), expectedDigest, StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine(SerializeDiagnostics(false, 0, new[] { UiDiagnostic.Error(UiErrorCode.ExternalFileModified, "File changed on disk; re-read document and retry with updated --file-digest.") }));
                        return 1;
                    }
                    var (doc, _, openDiags) = session.OpenFile(path);
                    if (doc is null) { Console.WriteLine(SerializeDiagnostics(false, 0, openDiags)); return 1; }
                    UiCommitRequest req = LoadTxRequest(doc.Id, txPath, args);
                    bool autoCommit = HasFlag(args, "--auto-commit") || saveToDisk;
                    session.Policy = new UiSessionPolicy(AllowAiDraftWrites: autoCommit, AllowAiDiskSave: saveToDisk);
                    UiAutoRepairResult rep = UiAutoRepairEngine.ValidateAndRepair(session, req, new UiEditGrant(req.Scope, AutoCommit: autoCommit));
                    UiSaveResult? saved = rep.Committed && saveToDisk ? session.Save(doc.Id, path) : null;
                    Console.WriteLine(WriteJson(w =>
                    {
                        w.WriteStartObject();
                        w.WriteBoolean("ok", rep.Ok && (saved is null || saved.Ok));
                        w.WriteBoolean("committed", rep.Committed);
                        w.WriteBoolean("saved", saved is { Ok: true });
                        if (saved?.Sha256 is not null) w.WriteString("fileDigest", saved.Sha256);
                        w.WriteNumber("attemptsUsed", rep.AttemptsUsed);
                        w.WriteNumber("remainingAttempts", rep.RemainingAttempts);
                        w.WriteNumber("revision", rep.Revision);
                        w.WritePropertyName("diagnostics");
                        UiAuthoringProtocol.WriteDiagnostics(w, saved is { Ok: false } ? saved.Diagnostics : rep.Diagnostics);
                        w.WriteEndObject();
                    }));
                    return rep.Ok && (saved is null || saved.Ok) ? 0 : 1;
                });
            }
            case "commit":
            {
                string path = GetRequired(args, "--file");
                string txPath = GetRequired(args, "--tx");
                bool saveToDisk = HasFlag(args, "--save");
                string? expectedDigest = GetOption(args, "--file-digest");
                if (saveToDisk && string.IsNullOrWhiteSpace(expectedDigest))
                {
                    Console.WriteLine(SerializeDiagnostics(false, 0, new[] { UiDiagnostic.Error(UiErrorCode.ExternalFileModified, "File-mode commit --save requires --file-digest <sha256> CAS token.") }));
                    return 1;
                }
                return ExecuteWithFileLock(path, saveToDisk, () =>
                {
                    if (saveToDisk && !string.Equals(ComputeFileSha256(path), expectedDigest, StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine(SerializeDiagnostics(false, 0, new[] { UiDiagnostic.Error(UiErrorCode.ExternalFileModified, "File changed on disk; re-read document and retry with updated --file-digest.") }));
                        return 1;
                    }
                    var (doc, _, openDiags) = session.OpenFile(path);
                    if (doc is null) { Console.WriteLine(SerializeDiagnostics(false, 0, openDiags)); return 1; }
                    UiCommitRequest req = LoadTxRequest(doc.Id, txPath, args);
                    session.Policy = new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: saveToDisk);
                    UiCommitReceipt receipt = session.Commit(req);
                    UiSaveResult? saved = receipt.Ok && saveToDisk ? session.Save(doc.Id, path) : null;
                    Console.WriteLine(WriteJson(w =>
                    {
                        w.WriteStartObject();
                        w.WriteBoolean("ok", receipt.Ok && (saved is null || saved.Ok));
                        w.WriteString("document", receipt.DocumentId);
                        w.WriteString("requestId", receipt.RequestId);
                        w.WriteNumber("revision", receipt.Revision);
                        w.WriteBoolean("draftCommitted", receipt.Ok);
                        w.WriteBoolean("diskSaved", saved is { Ok: true });
                        if (saved?.Sha256 is not null) w.WriteString("fileDigest", saved.Sha256);
                        w.WritePropertyName("mintedRefs");
                        w.WriteStartObject();
                        foreach (var kv in receipt.MintedRefs) w.WriteString(kv.Key, kv.Value);
                        w.WriteEndObject();
                        w.WritePropertyName("diagnostics");
                        UiAuthoringProtocol.WriteDiagnostics(w, saved is { Ok: false } ? saved.Diagnostics : receipt.Diagnostics);
                        w.WriteEndObject();
                    }));
                    return receipt.Ok && (saved is null || saved.Ok) ? 0 : 1;
                });
            }
            default:
                Console.Error.WriteLine($"Unknown local command '{cmd}'.");
                return 2;
        }
    }

    private static UiCommitRequest LoadTxRequest(string docId, string txPath, string[] args)
    {
        using JsonDocument txDoc = JsonDocument.Parse(File.ReadAllText(txPath, Encoding.UTF8));
        JsonElement r = txDoc.RootElement;
        ulong expected = r.TryGetProperty("expectedRevision", out JsonElement er) ? er.GetUInt64() : 1;
        if (GetOption(args, "--expected-revision") is { } erArg && ulong.TryParse(erArg, out ulong parsedEr)) expected = parsedEr;
        string reqId = GetOption(args, "--request-id") ?? (r.TryGetProperty("requestId", out JsonElement rq) && rq.ValueKind == JsonValueKind.String ? rq.GetString()! : Guid.NewGuid().ToString("N"));
        var ops = UiAuthoringProtocol.ParseOperations(r.GetProperty("operations"));
        UiEditScope? scope = UiAuthoringProtocol.ParseScope(r);
        string? scopeArg = GetOption(args, "--scope");
        string? allowPropsArg = GetOption(args, "--allow-props");
        if (!string.IsNullOrWhiteSpace(scopeArg) || !string.IsNullOrWhiteSpace(allowPropsArg))
        {
            var nodes = string.IsNullOrWhiteSpace(scopeArg) ? scope?.AllowedNodeIds : new System.Collections.Generic.HashSet<string>(scopeArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.Ordinal);
            var props = string.IsNullOrWhiteSpace(allowPropsArg) ? scope?.AllowedProperties : new System.Collections.Generic.HashSet<string>(allowPropsArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.Ordinal);
            scope = new UiEditScope(nodes, props);
        }
        return new UiCommitRequest(docId, expected, reqId, ops, UiActorKind.Ai, Scope: scope);
    }

    private static string ComputeFileSha256(string path)
    {
        if (!File.Exists(path)) return string.Empty;
        byte[] bytes = Encoding.UTF8.GetBytes(File.ReadAllText(path, Encoding.UTF8));
        byte[] hash = System.Security.Cryptography.SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static int ExecuteWithFileLock(string targetPath, bool exclusive, Func<int> body)
    {
        if (!exclusive) return body();
        string full = Path.GetFullPath(targetPath);
        string lockName = "Local\\AtlantisUiCas_" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(full.ToLowerInvariant()))).Substring(0, 24);
        using var mutex = new System.Threading.Mutex(false, lockName);
        bool acquired = false;
        try
        {
            acquired = mutex.WaitOne(TimeSpan.FromSeconds(10));
            if (!acquired) throw new TimeoutException($"Timed out waiting for file CAS lock on '{targetPath}'.");
            return body();
        }
        finally
        {
            if (acquired) mutex.ReleaseMutex();
        }
    }

    private static string WriteJson(Action<Utf8JsonWriter> write)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) write(w);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static int RunRemote(string cmd, string[] args, string sessionFile)
    {
        UiSessionDiscovery disc = UiAuthoringServer.LoadDiscoveryFile(sessionFile);
        using var client = new UiAuthoringClient(disc);
        string method = cmd switch
        {
            "preview-diff" => "ui.previewDiff",
            "query-layout" => "ui.queryLayout",
            "validate-repair" => "ui.validateAndRepair",
            "lock" => "ui.setLock",
            _ => cmd.StartsWith("ui.", StringComparison.Ordinal) ? cmd : $"ui.{cmd}",
        };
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
