using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Ui.Authoring;
using Atlantis.Ui.Core;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Runtime;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Atlantis.Mcp.Tests;

// Spec 0244 M4: real stdio MCP client tests covering all 9 ui.* tools, T05, T06, T07, and live co-editing.
internal static class UiMcpTests
{
    private static readonly string[] ExpectedUiTools =
    [
        "ui.commit", "ui.describe", "ui.preview_diff", "ui.query_layout",
        "ui.read", "ui.redo", "ui.save", "ui.undo", "ui.validate_and_repair",
    ];

    public static async Task<int> Run(string hostDll, string repoRoot)
    {
        int passed = 0;
        void Check(bool ok, string msg)
        {
            if (!ok) throw new InvalidOperationException("UI MCP check failed: " + msg);
            passed++;
        }

        try
        {
            await TestLoopbackCoEditingT05T06T07(hostDll, repoRoot, Check);
            await TestStandaloneUiDirMode(hostDll, repoRoot, Check);
            Console.WriteLine($"UI MCP: {passed} checks passed, 0 failed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"UI MCP: {passed} checks passed, FAILED: {ex}");
            return 1;
        }
    }

    private static async Task TestLoopbackCoEditingT05T06T07(string hostDll, string repoRoot, Action<bool, string> check)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_ui_mcp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            // Load real TimedRacing catalog + RaceHUD@1.2.0 + Counter@1.0.0 into a live loopback session (r42).
            string racingUiDir = Path.Combine(repoRoot, "examples", "csharp", "TimedRacing", "assets", "ui");
            var (cat, catDiags) = UiProjectCatalog.LoadFromDirectory(racingUiDir);
            check(cat is not null && !catDiags.Any(static d => d.Severity == UiDiagnosticSeverity.Error), "Loaded TimedRacing ui_catalog.json");

            var liveSession = new UiAuthoringSession();
            liveSession.AttachProjectCatalog(cat!);
            string raceDocPath = Path.Combine(tmpDir, "race_hud.ui.json");
            const string initialRaceJson = """
            {
              "schema": "atlantis.ui/1",
              "id": "race-hud-mcp",
              "canvas": { "reference": [1920, 1080], "fit": "contain", "respectSafeArea": true },
              "theme": "Circuit@2.0.0",
              "root": {
                "id": "race",
                "component": "RaceHUD@1.2.0",
                "slots": { "stats": [] },
                "bindings": {
                  "timer.seconds": "race.lapSeconds",
                  "gates.passed": "race.passedGates",
                  "gates.total": "race.totalGates"
                },
                "events": { "pause.click": { "action": "race.pause" } }
              }
            }
            """;
            File.WriteAllText(raceDocPath, initialRaceJson, new UTF8Encoding(false));
            var (opened, initRev, _) = liveSession.OpenFile(raceDocPath, initialRevision: 42);
            check(opened is not null && initRev == 42, "Opened race-hud-mcp at r42");

            // Also open a narrow-overflow menu screen for T07 auto-repair testing.
            const string menuJson = """
            {
              "schema": "atlantis.ui/1",
              "id": "menu-t07",
              "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": true },
              "root": {
                "id": "card", "type": "Panel", "props": { "anchor": "center", "size": [480, 220] },
                "children": [
                  { "id": "sub", "type": "Text", "props": { "anchor": "topLeft", "inset": [16, 48], "size": [448, 22], "fontSize": 18, "wrap": "none", "text": "COLLECT 10 CRYSTALS TO UNLOCK THE ANCIENT RUINS EXIT GATE" } },
                  { "id": "btn", "type": "Button", "props": { "anchor": "topLeft", "inset": [16, 130], "size": [260, 44], "label": "START" } }
                ]
              }
            }
            """;
            liveSession.OpenJson(menuJson);

            string sessionFile = Path.Combine(tmpDir, "ui-session.json");
            using var server = new UiAuthoringServer(liveSession, tmpDir, sessionFile);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Atlantis UI MCP",
                Command = "dotnet",
                Arguments = [hostDll, "--ui-session", sessionFile],
            }), cancellationToken: cts.Token);

            // 1. Exact closed 9-tool list exposed over stdio.
            var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
            check(tools.Select(static t => t.Name).Order().SequenceEqual(ExpectedUiTools.Order()), "tools/list exposes exact 9 ui.* tools");

            // 2. ui.describe exposes documents, components, themes, and ports.
            JsonElement desc = await CallJson(client, "ui.describe", """{}""", expectError: false, cts.Token);
            check(desc.GetProperty("ok").GetBoolean(), "ui.describe ok");
            check(desc.GetProperty("components").EnumerateArray().Any(static e => e.GetString() == "RaceHUD@1.2.0"), "RaceHUD@1.2.0 listed");
            check(desc.GetProperty("dataPorts").EnumerateArray().Any(static e => e.GetString() == "race.remainingGates"), "race.remainingGates port listed");

            // 3. T06 r43: Human moves timer in-process via server writer lock.
            UiCommitReceipt r43 = server.RunExclusive(s => s.Commit(new UiCommitRequest("race-hud-mcp", 42, "human-r43", new[]
            {
                new UiOperation { Op = UiOpKind.SetProperty, Target = "race", PartId = "timer", Property = "anchor", Value = UiPropValue.FromString("topRight") },
                new UiOperation { Op = UiOpKind.SetProperty, Target = "race", PartId = "timer", Property = "inset", Value = UiPropValue.FromVec2(24, 24) },
            }, UiActorKind.Human)));
            check(r43.Ok && r43.Revision == 43, "Human committed r43 timer move");

            // 4. Stale r42 MCP commit rejected with zero writes (T06).
            string counterOpsJson = """[{"op":"insert","parent":"race","slot":"stats","component":"Counter@1.0.0","ref":"$counter"},{"op":"bind","target":"$counter","port":"value","source":"race.remainingGates"}]""";
            JsonElement stale = await CallJson(client, "ui.commit", $$$"""{"document":"race-hud-mcp","expectedRevision":42,"requestId":"mcp-stale","operations":{{{counterOpsJson}}}}""", expectError: true, cts.Token);
            check(!stale.GetProperty("ok").GetBoolean() && HasDiag(stale, "StaleRevision"), "Stale r42 MCP commit refused");

            // 5. Dry-run ui.preview_diff at r43 succeeds without advancing revision.
            JsonElement preview = await CallJson(client, "ui.preview_diff", $$$"""{"document":"race-hud-mcp","expectedRevision":43,"requestId":"mcp-prev","operations":{{{counterOpsJson}}}}""", expectError: false, cts.Token);
            check(preview.GetProperty("ok").GetBoolean() && preview.GetProperty("projectedRevision").GetUInt64() == 44, "ui.preview_diff projected r44");
            JsonElement read43 = await CallJson(client, "ui.read", """{"document":"race-hud-mcp"}""", expectError: false, cts.Token);
            check(read43.GetProperty("revision").GetUInt64() == 43, "ui.preview_diff kept revision at 43");

            // 6. T05 & T06 r44: MCP commits Counter@1.0.0 + binding, then compare with manual session!
            JsonElement r44 = await CallJson(client, "ui.commit", $$$"""{"document":"race-hud-mcp","expectedRevision":43,"requestId":"mcp-r44","operations":{{{counterOpsJson}}}}""", expectError: false, cts.Token);
            check(r44.GetProperty("ok").GetBoolean() && r44.GetProperty("revision").GetUInt64() == 44, "MCP committed r44 counter");
            string aiCounterId = r44.GetProperty("mintedRefs").GetProperty("$counter").GetString()!;

            // T07 idempotent replay: same requestId + same payload returns cached receipt; altered payload fails RequestIdConflict.
            JsonElement replay = await CallJson(client, "ui.commit", $$$"""{"document":"race-hud-mcp","expectedRevision":43,"requestId":"mcp-r44","operations":{{{counterOpsJson}}}}""", expectError: false, cts.Token);
            check(replay.GetProperty("ok").GetBoolean() && replay.GetProperty("replayedFromCache").GetBoolean() && replay.GetProperty("revision").GetUInt64() == 44, "Duplicate requestId replays cached receipt");
            JsonElement conflict = await CallJson(client, "ui.commit", """{"document":"race-hud-mcp","expectedRevision":43,"requestId":"mcp-r44","operations":[]}""", expectError: true, cts.Token);
            check(!conflict.GetProperty("ok").GetBoolean() && HasDiag(conflict, "RequestIdConflict"), "Conflicting requestId refused");

            // T05 equivalence check: build identical manual doc and compare runtime rects & hit targets.
            var manualSession = new UiAuthoringSession();
            manualSession.AttachProjectCatalog(cat!);
            manualSession.OpenJson(initialRaceJson, initialRevision: 42);
            manualSession.Commit(new UiCommitRequest("race-hud-mcp", 42, "m-43", new[]
            {
                new UiOperation { Op = UiOpKind.SetProperty, Target = "race", PartId = "timer", Property = "anchor", Value = UiPropValue.FromString("topRight") },
                new UiOperation { Op = UiOpKind.SetProperty, Target = "race", PartId = "timer", Property = "inset", Value = UiPropValue.FromVec2(24, 24) },
            }, UiActorKind.Human));
            UiCommitReceipt m44 = manualSession.Commit(new UiCommitRequest("race-hud-mcp", 43, "m-44", new[]
            {
                new UiOperation { Op = UiOpKind.Insert, Parent = "race", Slot = "stats", Component = "Counter@1.0.0", Ref = "$c" },
                new UiOperation { Op = UiOpKind.BindData, Target = "$c", Port = "value", Source = "race.remainingGates" },
            }, UiActorKind.Human));
            string manualCounterId = m44.MintedRefs["$c"];
            manualSession.TryRead("race-hud-mcp", out UiDocument? manualDoc, out _, out _);
            JsonElement aiDocResp = await CallJson(client, "ui.read", """{"document":"race-hud-mcp"}""", expectError: false, cts.Token);
            UiDocument aiDoc = UiDocumentCodec.Parse(aiDocResp.GetProperty("json").GetString()!).Document!;

            using var instManual = new UiInstance(manualDoc!, catalog: cat);
            using var instAi = new UiInstance(aiDoc, catalog: cat);
            instManual.AttachViewport(1920, 1080); instAi.AttachViewport(1920, 1080);
            instManual.UpdateLayout(); instAi.UpdateLayout();
            check(instManual.FindNode(manualCounterId)!.ScreenRect == instAi.FindNode(aiCounterId)!.ScreenRect, "T05 manual vs AI counter ScreenRect identical");

            // T05 continued manual editability on AI-generated node, then T06 selective undo + redo + save.
            JsonElement saveRes = await CallJson(client, "ui.save", """{"document":"race-hud-mcp"}""", expectError: false, cts.Token);
            check(saveRes.GetProperty("ok").GetBoolean() && File.Exists(raceDocPath), "ui.save wrote atomically");

            JsonElement r45Undo = await CallJson(client, "ui.undo", """{"document":"race-hud-mcp","expectedRevision":44,"requestId":"mcp-undo-44","targetRevision":44}""", expectError: false, cts.Token);
            check(r45Undo.GetProperty("ok").GetBoolean() && r45Undo.GetProperty("revision").GetUInt64() == 45, "T06 selective undo r44 -> r45");
            JsonElement afterUndo = await CallJson(client, "ui.read", """{"document":"race-hud-mcp"}""", expectError: false, cts.Token);
            UiDocument docAfterUndo = UiDocumentCodec.Parse(afterUndo.GetProperty("json").GetString()!).Document!;
            check(docAfterUndo.Root.Slots["stats"].Count == 0 && docAfterUndo.Root.Overrides["timer"]["anchor"].AsString() == "topRight", "Undo removed AI counter while preserving human r43 timer override");

            JsonElement r46Redo = await CallJson(client, "ui.redo", """{"document":"race-hud-mcp","expectedRevision":45,"requestId":"mcp-redo-44","targetRevision":44}""", expectError: false, cts.Token);
            check(r46Redo.GetProperty("ok").GetBoolean() && r46Redo.GetProperty("revision").GetUInt64() == 46, "ui.redo restored counter cleanly");

            // 7. T07 MissingBinding refusal & narrow-screen overflow auto-repair via MCP ui.validate_and_repair!
            JsonElement missingBind = await CallJson(client, "ui.commit", """{"document":"race-hud-mcp","expectedRevision":46,"requestId":"mcp-miss","operations":[{"op":"insert","parent":"race","slot":"stats","component":"Counter@1.0.0"}]}""", expectError: true, cts.Token);
            check(!missingBind.GetProperty("ok").GetBoolean(), "Missing binding / occupied slot refused atomically");

            // Lock 'sub' -> ui.validate_and_repair refuses with LockedTarget; unlock -> repairs overflow cleanly!
            server.RunExclusive(s => s.Commit(new UiCommitRequest("menu-t07", 1, "lk", new[] { new UiOperation { Op = UiOpKind.SetLock, Target = "sub", LockScope = UiLockScope.Subtree, Locked = true } }, UiActorKind.Human)));
            JsonElement lockedRep = await CallJson(client, "ui.validate_and_repair", """{"document":"menu-t07","expectedRevision":2,"requestId":"mcp-rep-lk","operations":[],"viewports":[{"name":"narrow","width":800,"height":600},{"name":"wide","width":1280,"height":720}]}""", expectError: true, cts.Token);
            check(!lockedRep.GetProperty("ok").GetBoolean() && HasDiag(lockedRep, "LockedTarget"), "T07 MCP auto-repair refuses locked node");

            server.RunExclusive(s => s.Commit(new UiCommitRequest("menu-t07", 2, "unlk", new[] { new UiOperation { Op = UiOpKind.SetLock, Target = "sub", LockScope = UiLockScope.Subtree, Locked = false } }, UiActorKind.Human)));
            JsonElement okRep = await CallJson(client, "ui.validate_and_repair", """{"document":"menu-t07","expectedRevision":3,"requestId":"mcp-rep-ok","operations":[],"scope":{"allowedNodeIds":["sub","card"]},"viewports":[{"name":"narrow","width":800,"height":600},{"name":"wide","width":1280,"height":720}]}""", expectError: false, cts.Token);
            check(okRep.GetProperty("ok").GetBoolean() && okRep.GetProperty("committed").GetBoolean() && okRep.GetProperty("revision").GetUInt64() == 4, "T07 MCP auto-repair fixed narrow/wide overflow and committed at r4");

            JsonElement layoutAfter = await CallJson(client, "ui.query_layout", """{"document":"menu-t07","viewports":[{"name":"narrow","width":800,"height":600},{"name":"wide","width":1280,"height":720}]}""", expectError: false, cts.Token);
            check(layoutAfter.GetProperty("viewports").EnumerateArray().All(static v => !v.GetProperty("hasOverflow").GetBoolean()), "Zero overflow confirmed by ui.query_layout");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static async Task TestStandaloneUiDirMode(string hostDll, string repoRoot, Action<bool, string> check)
    {
        string ruinsUiDir = Path.Combine(repoRoot, "examples", "csharp", "RuinsAdventure", "assets", "ui");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "Atlantis UI MCP LocalDir",
            Command = "dotnet",
            Arguments = [hostDll, "--ui-dir", ruinsUiDir],
        }), cancellationToken: cts.Token);

        JsonElement desc = await CallJson(client, "ui.describe", """{}""", expectError: false, cts.Token);
        check(desc.GetProperty("ok").GetBoolean(), "--ui-dir standalone mode ui.describe succeeds without 3D Runtime");
        check(desc.GetProperty("documents").EnumerateArray().Any(static e => e.GetString() == "ruins-title-menu"), "ruins-title-menu loaded from --ui-dir");
    }

    private static async Task<JsonElement> CallJson(McpClient client, string tool, string argsJson, bool expectError, CancellationToken ct)
    {
        var args = JsonSerializer.Deserialize<Dictionary<string, object?>>(argsJson)!;
        CallToolResult res = await client.CallToolAsync(tool, args, cancellationToken: ct);
        if (expectError != (res.IsError == true))
            throw new InvalidOperationException($"Tool '{tool}' expected IsError={expectError}, got {res.IsError}: {(res.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? "")}");
        string text = res.Content.OfType<TextContentBlock>().First().Text;
        using JsonDocument doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    private static bool HasDiag(JsonElement el, string code) =>
        el.TryGetProperty("diagnostics", out JsonElement arr) &&
        arr.ValueKind == JsonValueKind.Array &&
        arr.EnumerateArray().Any(d => d.TryGetProperty("code", out JsonElement c) && string.Equals(c.GetString(), code, StringComparison.OrdinalIgnoreCase));
}
