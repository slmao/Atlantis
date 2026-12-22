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
using Atlantis.Ui.Core.Animations;
using Atlantis.Ui.Core.Bindings;
using Atlantis.Ui.Core.Layout;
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
            await TestScenarioCScopedAiAuthoringAndPolicy(hostDll, repoRoot, Check);
            await TestM72LiveAuthDescribeOcclusionAndRepair(hostDll, repoRoot, Check);
            await TestM81WidgetsDescribeCreateAndHandoff(hostDll, Check);
            await TestM82ResponsiveLayoutConstraintsAndHandoff(hostDll, Check);
            await TestM83ComponentsControllersAndUpgradeHandoff(hostDll, repoRoot, Check);
            await TestM84OverlaysDescribeQueryAndHandoff(hostDll, Check);
            await TestM85TransitionsSharedTrackAndHandoff(hostDll, repoRoot, Check);
            await TestM86ComplexInputDescribeLockAndHandoff(hostDll, repoRoot, Check);
            await TestM9RpgInventoryEndToEndHandoff(hostDll, repoRoot, Check);
            await TestM10ScopedContextAndRepairHandoff(hostDll, repoRoot, Check);
            await TestM10RBatchAAuthSaveAndCandidates(hostDll, repoRoot, Check);
            await TestM10RBatchCPartDescribeAndReviewStaging(hostDll, repoRoot, Check);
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

            var liveSession = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: true));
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
                  { "id": "sub", "type": "Text", "props": { "anchor": "topLeft", "inset": [16, 48], "size": [448, 22], "fontSize": 18, "wrap": "none", "text": "COLLECT 10 CRYSTALS TO UNLOCK THE ANCIENT RUINS EXIT GATE BEFORE THE TIMER EXPIRES" } },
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

            // 3. T06 / Scenario B r43: Human moves timer to topRight with clearance beside pause and verifies actual ScreenRect shift!
            JsonElement layout42 = await CallJson(client, "ui.query_layout", """{"document":"race-hud-mcp","viewports":[{"name":"fhd","width":1920,"height":1080}]}""", expectError: false, cts.Token);
            float timerX42 = FindNodeRectX(layout42, "race/timer");
            UiCommitReceipt r43 = server.RunExclusive(s => s.Commit(new UiCommitRequest("race-hud-mcp", 42, "human-r43", new[]
            {
                new UiOperation { Op = UiOpKind.SetProperty, Target = "race", PartId = "timer", Property = "anchor", Value = UiPropValue.FromString("topRight") },
                new UiOperation { Op = UiOpKind.SetProperty, Target = "race", PartId = "timer", Property = "inset", Value = UiPropValue.FromVec2(140, 22) },
            }, UiActorKind.Human)));
            check(r43.Ok && r43.Revision == 43, "Human committed r43 timer move");
            JsonElement layout43 = await CallJson(client, "ui.query_layout", """{"document":"race-hud-mcp","viewports":[{"name":"fhd","width":1920,"height":1080}]}""", expectError: false, cts.Token);
            float timerX43 = FindNodeRectX(layout43, "race/timer");
            float pauseX43 = FindNodeRectX(layout43, "race/pause");
            check(timerX43 > timerX42 + 800f && timerX43 + 220f <= pauseX43, $"Scenario B (P1-03): race/timer moved right ({timerX42}->{timerX43}) without overlapping pause ({pauseX43})");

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
                new UiOperation { Op = UiOpKind.SetProperty, Target = "race", PartId = "timer", Property = "inset", Value = UiPropValue.FromVec2(140, 22) },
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

            // AI cannot undo human-authored r43!
            JsonElement aiUndoHuman = await CallJson(client, "ui.undo", """{"document":"race-hud-mcp","expectedRevision":45,"requestId":"mcp-undo-human-43","targetRevision":43}""", expectError: true, cts.Token);
            check(!aiUndoHuman.GetProperty("ok").GetBoolean() && HasDiag(aiUndoHuman, "ScopeViolation"), "Scenario B (P1-02): AI cannot undo human-authored r43");

            JsonElement r46Redo = await CallJson(client, "ui.redo", """{"document":"race-hud-mcp","expectedRevision":45,"requestId":"mcp-redo-44","targetRevision":44}""", expectError: false, cts.Token);
            check(r46Redo.GetProperty("ok").GetBoolean() && r46Redo.GetProperty("revision").GetUInt64() == 46, "ui.redo restored counter cleanly");

            // 7. T07 MissingBinding refusal & narrow-screen overflow auto-repair via MCP ui.validate_and_repair!
            JsonElement missingBind = await CallJson(client, "ui.commit", """{"document":"race-hud-mcp","expectedRevision":46,"requestId":"mcp-miss","operations":[{"op":"insert","parent":"race","slot":"stats","component":"Counter@1.0.0"}]}""", expectError: true, cts.Token);
            check(!missingBind.GetProperty("ok").GetBoolean(), "Missing binding / occupied slot refused atomically");

            // Lock 'sub' -> ui.validate_and_repair refuses with LockedTarget; unlock -> default suggest-only (no commit), explicit autoCommit=true repairs cleanly!
            server.RunExclusive(s => s.Commit(new UiCommitRequest("menu-t07", 1, "lk", new[] { new UiOperation { Op = UiOpKind.SetLock, Target = "sub", LockScope = UiLockScope.Subtree, Locked = true } }, UiActorKind.Human)));
            JsonElement lockedRep = await CallJson(client, "ui.validate_and_repair", """{"document":"menu-t07","expectedRevision":2,"requestId":"mcp-rep-lk","autoCommit":true,"operations":[],"viewports":[{"name":"narrow","width":800,"height":600},{"name":"wide","width":1280,"height":720}]}""", expectError: true, cts.Token);
            check(!lockedRep.GetProperty("ok").GetBoolean() && HasDiag(lockedRep, "LockedTarget"), "T07 MCP auto-repair refuses locked node");

            server.RunExclusive(s => s.Commit(new UiCommitRequest("menu-t07", 2, "unlk", new[] { new UiOperation { Op = UiOpKind.SetLock, Target = "sub", LockScope = UiLockScope.Subtree, Locked = false } }, UiActorKind.Human)));
            JsonElement previewOnlyRep = await CallJson(client, "ui.validate_and_repair", """{"document":"menu-t07","expectedRevision":3,"requestId":"mcp-rep-suggest","operations":[],"scope":{"allowedNodeIds":["sub","card"]},"viewports":[{"name":"narrow","width":800,"height":600},{"name":"wide","width":1280,"height":720}]}""", expectError: false, cts.Token);
            check(previewOnlyRep.GetProperty("ok").GetBoolean() && !previewOnlyRep.GetProperty("committed").GetBoolean() && previewOnlyRep.GetProperty("revision").GetUInt64() == 3, "M7 (P1-02): default validate_and_repair without autoCommit previews with zero writes");

            JsonElement okRep = await CallJson(client, "ui.validate_and_repair", """{"document":"menu-t07","expectedRevision":3,"requestId":"mcp-rep-ok","autoCommit":true,"operations":[],"scope":{"allowedNodeIds":["sub","card"]},"viewports":[{"name":"narrow","width":800,"height":600},{"name":"wide","width":1280,"height":720}]}""", expectError: false, cts.Token);
            check(okRep.GetProperty("ok").GetBoolean() && okRep.GetProperty("committed").GetBoolean() && okRep.GetProperty("revision").GetUInt64() == 4, "T07 MCP auto-repair fixed narrow/wide overflow and committed at r4");

            // P2-01: retrying same validate_and_repair requestId replays cached receipt (no StaleRevision); altered payload fails RequestIdConflict!
            JsonElement okRepRetry = await CallJson(client, "ui.validate_and_repair", """{"document":"menu-t07","expectedRevision":3,"requestId":"mcp-rep-ok","autoCommit":true,"operations":[],"scope":{"allowedNodeIds":["sub","card"]},"viewports":[{"name":"narrow","width":800,"height":600},{"name":"wide","width":1280,"height":720}]}""", expectError: false, cts.Token);
            check(okRepRetry.GetProperty("ok").GetBoolean() && okRepRetry.GetProperty("replayedFromCache").GetBoolean() && okRepRetry.GetProperty("revision").GetUInt64() == 4, "P2-01: MCP validate_and_repair retry replays cached r4");
            JsonElement okRepConflict = await CallJson(client, "ui.validate_and_repair", """{"document":"menu-t07","expectedRevision":3,"requestId":"mcp-rep-ok","autoCommit":true,"operations":[{"op":"setProp","target":"card","property":"opacity","value":0.5}],"scope":{"allowedNodeIds":["sub","card"]},"viewports":[{"name":"narrow","width":800,"height":600},{"name":"wide","width":1280,"height":720}]}""", expectError: true, cts.Token);
            check(!okRepConflict.GetProperty("ok").GetBoolean() && HasDiag(okRepConflict, "RequestIdConflict"), "P2-01: MCP validate_and_repair altered payload returns RequestIdConflict");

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
        // Copy RuinsAdventure UI into a temp directory so A1 write/save denial can also prove disk immutability.
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_mcp_a1_{Guid.NewGuid():N}");
        CopyDirectory(Path.Combine(repoRoot, "examples", "csharp", "RuinsAdventure", "assets", "ui"), tmpDir);
        try
        {
            string titlePath = Path.Combine(tmpDir, "title_menu.ui.json");
            string beforeDisk = File.ReadAllText(titlePath, Encoding.UTF8);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            // 1. Default --ui-dir (no write flags) MUST be preview-only: ui.describe works, ui.commit & ui.save refused (Spec 0252 A1).
            await using (McpClient roClient = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Atlantis UI MCP LocalDir PreviewOnly",
                Command = "dotnet",
                Arguments = [hostDll, "--ui-dir", tmpDir],
            }), cancellationToken: cts.Token))
            {
                JsonElement desc = await CallJson(roClient, "ui.describe", """{}""", expectError: false, cts.Token);
                check(desc.GetProperty("ok").GetBoolean(), "--ui-dir standalone mode ui.describe succeeds without 3D Runtime");
                check(desc.GetProperty("documents").EnumerateArray().Any(static e => e.GetString() == "ruins-title-menu"), "ruins-title-menu loaded from --ui-dir");

                JsonElement deniedCommit = await CallJson(roClient, "ui.commit", """{"document":"ruins-title-menu","expectedRevision":1,"requestId":"a1-ro-c","operations":[{"op":"setProp","target":"backdrop","property":"opacity","value":0.6}]}""", expectError: true, cts.Token);
                check(!deniedCommit.GetProperty("ok").GetBoolean() && HasDiag(deniedCommit, "AuthorizationRequired"), "A1: standalone --ui-dir refuses ui.commit by default");
                JsonElement deniedSave = await CallJson(roClient, "ui.save", """{"document":"ruins-title-menu"}""", expectError: true, cts.Token);
                check(!deniedSave.GetProperty("ok").GetBoolean() && HasDiag(deniedSave, "AuthorizationRequired"), "A1: standalone --ui-dir refuses ui.save by default");
                check(File.ReadAllText(titlePath, Encoding.UTF8) == beforeDisk, "A1: standalone preview-only leaves disk untouched");
            }

            // 2. --ui-allow-writes alone permits draft commit while still refusing disk save (Spec 0252 A1).
            await using (McpClient draftClient = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Atlantis UI MCP LocalDir DraftOnly",
                Command = "dotnet",
                Arguments = [hostDll, "--ui-dir", tmpDir, "--ui-allow-writes"],
            }), cancellationToken: cts.Token))
            {
                JsonElement okCommit = await CallJson(draftClient, "ui.commit", """{"document":"ruins-title-menu","expectedRevision":1,"requestId":"a1-draft-c","operations":[{"op":"setProp","target":"backdrop","property":"opacity","value":0.8}]}""", expectError: false, cts.Token);
                check(okCommit.GetProperty("ok").GetBoolean() && okCommit.GetProperty("revision").GetUInt64() == 2, "A1: --ui-allow-writes permits draft commit");
                JsonElement stillNoSave = await CallJson(draftClient, "ui.save", """{"document":"ruins-title-menu"}""", expectError: true, cts.Token);
                check(!stillNoSave.GetProperty("ok").GetBoolean() && HasDiag(stillNoSave, "AuthorizationRequired"), "A1: --ui-allow-writes alone still refuses ui.save");
                check(File.ReadAllText(titlePath, Encoding.UTF8) == beforeDisk, "A1: draft-only leaves disk untouched");
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string f in Directory.GetFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
        foreach (string d in Directory.GetDirectories(src))
            CopyDirectory(d, Path.Combine(dst, Path.GetFileName(d)));
    }

    // Spec 0249 Scenario C: suggest-only default, MissingComponent/bad-binding/lock refusal, authorized generation, and save policy.
    private static async Task TestScenarioCScopedAiAuthoringAndPolicy(string hostDll, string repoRoot, Action<bool, string> check)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_ui_scenC_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string racingUiDir = Path.Combine(repoRoot, "examples", "csharp", "TimedRacing", "assets", "ui");
            var (cat, _) = UiProjectCatalog.LoadFromDirectory(racingUiDir);
            var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: false));
            session.AttachProjectCatalog(cat!);

            string docPath = Path.Combine(tmpDir, "hud_scen_c.ui.json");
            const string initialJson = """
            {
              "schema": "atlantis.ui/1", "id": "hud-scen-c", "theme": "Circuit@2.0.0",
              "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": true },
              "root": {
                "id": "root", "type": "Panel", "props": { "anchor": "stretch" },
                "children": [
                  { "id": "pauseBtn", "type": "Button", "props": { "anchor": "topRight", "inset": [18, 18], "size": [104, 38], "labelKey": "race.pauseBtn" }, "events": { "click": { "action": "race.pause" } } }
                ]
              }
            }
            """;
            File.WriteAllText(docPath, initialJson, new UTF8Encoding(false));
            session.OpenFile(docPath);
            session.Commit(new UiCommitRequest("hud-scen-c", 1, "lock-pause", new[]
            {
                new UiOperation { Op = UiOpKind.SetLock, Target = "pauseBtn", LockScope = UiLockScope.Subtree, Locked = true },
            }, UiActorKind.Human));

            string sessionFile = Path.Combine(tmpDir, "ui-session.json");
            using var server = new UiAuthoringServer(session, tmpDir, sessionFile);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Atlantis UI MCP Scenario C",
                Command = "dotnet",
                Arguments = [hostDll, "--ui-session", sessionFile],
            }), cancellationToken: cts.Token);

            // 1. P0-03: Missing@1.0.0 refused by preview_diff, commit, AND validate_and_repair (zero writes!).
            const string missingOps = """[{"op":"insert","parent":"root","component":"Missing@1.0.0","ref":"$m"}]""";
            JsonElement badPrev = await CallJson(client, "ui.preview_diff", $$$"""{"document":"hud-scen-c","expectedRevision":2,"requestId":"c-miss-p","operations":{{{missingOps}}}}""", expectError: true, cts.Token);
            check(!badPrev.GetProperty("ok").GetBoolean() && HasDiag(badPrev, "MissingComponent"), "Scenario C (P0-03): preview_diff rejects Missing@1.0.0");
            JsonElement badRep = await CallJson(client, "ui.validate_and_repair", $$$"""{"document":"hud-scen-c","expectedRevision":2,"requestId":"c-miss-r","autoCommit":true,"operations":{{{missingOps}}}}""", expectError: true, cts.Token);
            check(!badRep.GetProperty("ok").GetBoolean() && !badRep.GetProperty("committed").GetBoolean() && HasDiag(badRep, "MissingComponent"), "Scenario C (P0-03): validate_and_repair rejects Missing@1.0.0 with zero writes");

            // 2. P1-08: Binding string race.bestLine to numeric ProgressBar.value rejected atomically.
            const string badBindOps = """[{"op":"insert","parent":"root","type":"ProgressBar","ref":"$bar","props":{"anchor":"topLeft","inset":[20,20],"size":[240,16]}},{"op":"bind","target":"$bar","port":"value","source":"race.bestLine"}]""";
            JsonElement badBind = await CallJson(client, "ui.commit", $$$"""{"document":"hud-scen-c","expectedRevision":2,"requestId":"c-bad-bind","operations":{{{badBindOps}}}}""", expectError: true, cts.Token);
            check(!badBind.GetProperty("ok").GetBoolean() && HasDiag(badBind, "InvalidPropertyType"), "Scenario C (P1-08): string bound to ProgressBar.value rejected");

            // 3. Protected pauseBtn cannot be mutated OR occluded by an interactive button (Spec 0252 A3).
            JsonElement spoof = await CallJson(client, "ui.commit", """{"document":"hud-scen-c","expectedRevision":2,"requestId":"c-spoof","actor":"Human","operations":[{"op":"setProp","target":"pauseBtn","property":"inset","value":[500,500]}]}""", expectError: true, cts.Token);
            check(!spoof.GetProperty("ok").GetBoolean() && HasDiag(spoof, "LockedTarget"), "Scenario C (P1-02): MCP actor spoofing blocked and locked pauseBtn untouched");
            const string occOps = """[{"op":"insert","parent":"root","type":"Button","ref":"$blk","props":{"anchor":"topRight","inset":[18,18],"size":[104,38],"label":"BLK"}}]""";
            JsonElement occ = await CallJson(client, "ui.commit", $$$"""{"document":"hud-scen-c","expectedRevision":2,"requestId":"c-occ","operations":{{{occOps}}}}""", expectError: true, cts.Token);
            check(!occ.GetProperty("ok").GetBoolean() && HasDiag(occ, "LockedTarget"), "Scenario C (A3): interactive occluder over locked pauseBtn refused over MCP");

            // 4. Authorized HUD generation + C4 changed-scope RequestIdConflict check.
            const string goodOps = """[{"op":"insert","parent":"root","type":"Text","ref":"$tm","props":{"anchor":"topRight","inset":[140,22],"size":[220,28],"text":"TIME 0.00S"}},{"op":"bind","target":"$tm","port":"seconds","source":"race.lapSeconds"},{"op":"insert","parent":"root","type":"ProgressBar","ref":"$pb","props":{"anchor":"topLeft","inset":[24,24],"size":[260,18]}},{"op":"bind","target":"$pb","port":"value","source":"race.progress"}]""";
            JsonElement gen = await CallJson(client, "ui.validate_and_repair", $$$"""{"document":"hud-scen-c","expectedRevision":2,"requestId":"c-gen-1","scope":{"allowedNodeIds":["root"]},"autoCommit":true,"operations":{{{goodOps}}}}""", expectError: false, cts.Token);
            check(gen.GetProperty("ok").GetBoolean() && gen.GetProperty("committed").GetBoolean() && gen.GetProperty("revision").GetUInt64() == 3, "Scenario C: authorized HUD generation committed at r3");
            JsonElement diffScopeRetry = await CallJson(client, "ui.validate_and_repair", $$$"""{"document":"hud-scen-c","expectedRevision":2,"requestId":"c-gen-1","scope":{"allowedNodeIds":["pauseBtn"]},"autoCommit":true,"operations":{{{goodOps}}}}""", expectError: true, cts.Token);
            check(!diffScopeRetry.GetProperty("ok").GetBoolean() && HasDiag(diffScopeRetry, "RequestIdConflict"), "Scenario C (C4): reusing requestId with different scope returns RequestIdConflict over MCP");

            // 5. Unauthorized disk save refused (AllowAiDiskSave=false); disk file stays untouched!
            JsonElement deniedSave = await CallJson(client, "ui.save", """{"document":"hud-scen-c"}""", expectError: true, cts.Token);
            check(!deniedSave.GetProperty("ok").GetBoolean() && HasDiag(deniedSave, "AuthorizationRequired"), "Scenario C (P1-02): unauthorized AI disk save refused");
            check(File.ReadAllText(docPath, Encoding.UTF8) == initialJson, "Scenario C: disk file untouched when save is unauthorized");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    // Spec 0254 (M7.2): live editor-context ui.describe, doc-scoped auth grant/revoke, 26x38 strip occlusion, and same-tx new Text repair.
    private static async Task TestM72LiveAuthDescribeOcclusionAndRepair(string hostDll, string repoRoot, Action<bool, string> check)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_ui_m72_mcp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string racingUiDir = Path.Combine(repoRoot, "examples", "csharp", "TimedRacing", "assets", "ui");
            var (cat, _) = UiProjectCatalog.LoadFromDirectory(racingUiDir);
            var session = new UiAuthoringSession { ProjectRoot = tmpDir };
            session.AttachProjectCatalog(cat!);

            string docAPath = Path.Combine(tmpDir, "doc_a.ui.json");
            const string docAJson = """
            {
              "schema": "atlantis.ui/1", "id": "m72-doc-a", "theme": "Circuit@2.0.0",
              "canvas": { "reference": [1280, 720], "fit": "contain", "respectSafeArea": false },
              "root": {
                "id": "root", "type": "Panel", "props": { "anchor": "stretch" },
                "children": [
                  { "id": "pauseBtn", "type": "Button", "props": { "anchor": "topRight", "inset": [18, 18], "size": [104, 38], "label": "PAUSE" }, "events": { "click": { "action": "race.pause" } } }
                ]
              }
            }
            """;
            File.WriteAllText(docAPath, docAJson, new UTF8Encoding(false));
            session.OpenFile(docAPath);
            session.OpenJson("""{"schema":"atlantis.ui/1","id":"m72-doc-b","canvas":{"reference":[1280,720],"fit":"contain","respectSafeArea":false},"root":{"id":"root","type":"Panel"}}""");
            session.Commit(new UiCommitRequest("m72-doc-a", 1, "lk-pause", new[]
            {
                new UiOperation { Op = UiOpKind.SetLock, Target = "pauseBtn", LockScope = UiLockScope.Subtree, Locked = true },
            }, UiActorKind.Human));

            string activeDoc = "m72-doc-a";
            string selectedNode = "root";
            string sessionFile = Path.Combine(tmpDir, "ui-session.json");
            using var server = new UiAuthoringServer(session, tmpDir, sessionFile)
            {
                EditorContextProvider = () => (activeDoc, selectedNode),
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Atlantis UI MCP M7.2",
                Command = "dotnet",
                Arguments = [hostDll, "--ui-session", sessionFile],
            }), cancellationToken: cts.Token);

            // 1. Default Preview-Only: ui.describe exposes editor context + policy + componentDetails; ui.commit blocked!
            JsonElement desc1 = await CallJson(client, "ui.describe", """{}""", expectError: false, cts.Token);
            check(desc1.GetProperty("activeDocument").GetString() == "m72-doc-a" &&
                  desc1.GetProperty("selectedNodeId").GetString() == "root" &&
                  !desc1.GetProperty("policy").GetProperty("allowAiDraftWrites").GetBoolean() &&
                  desc1.GetProperty("componentDetails").TryGetProperty("Counter@1.0.0", out JsonElement cntDet) &&
                  cntDet.GetProperty("requiredBindings").GetArrayLength() == 1,
                "M7.2 (72-P0-02): ui.describe exposes live editor context, Preview-Only policy, and component details");
            JsonElement blocked1 = await CallJson(client, "ui.commit", """{"document":"m72-doc-a","expectedRevision":2,"requestId":"m72-b1","operations":[{"op":"setProp","target":"root","property":"opacity","value":0.9}]}""", expectError: true, cts.Token);
            check(!blocked1.GetProperty("ok").GetBoolean() && HasDiag(blocked1, "AuthorizationRequired"),
                "M7.2 (72-P0-02): default Preview-Only blocks MCP ui.commit");

            // 2. Grant live authorization scoped to m72-doc-a (no disk save) -> doc-a commit succeeds, doc-b blocked!
            server.RunExclusive(s =>
            {
                s.Policy = s.Policy with
                {
                    AllowAiDraftWrites = true,
                    AllowAiDiskSave = false,
                    AuthorizedDocumentId = "m72-doc-a",
                    AuthorizedProjectRoot = tmpDir,
                };
                return true;
            });
            JsonElement desc2 = await CallJson(client, "ui.describe", """{}""", expectError: false, cts.Token);
            check(desc2.GetProperty("policy").GetProperty("allowAiDraftWrites").GetBoolean() &&
                  desc2.GetProperty("policy").GetProperty("authorizedDocumentId").GetString() == "m72-doc-a",
                "M7.2 (72-P0-02): ui.describe reflects granted live policy");

            JsonElement blockedB = await CallJson(client, "ui.commit", """{"document":"m72-doc-b","expectedRevision":1,"requestId":"m72-bb","operations":[{"op":"setProp","target":"root","property":"opacity","value":0.5}]}""", expectError: true, cts.Token);
            check(!blockedB.GetProperty("ok").GetBoolean() && HasDiag(blockedB, "AuthorizationRequired"),
                "M7.2 (72-P0-02): doc-a authorization does not allow writing doc-b");

            // 3. 72-P0-04: narrow 26x38 interactive strip at [72,18] over locked pauseBtn refused over MCP!
            const string stripOps = """[{"op":"insert","parent":"root","type":"Button","props":{"anchor":"topRight","inset":[72,18],"size":[26,38],"label":"S"}}]""";
            JsonElement stripCommit = await CallJson(client, "ui.commit", $$$"""{"document":"m72-doc-a","expectedRevision":2,"requestId":"m72-strip","operations":{{{stripOps}}}}""", expectError: true, cts.Token);
            check(!stripCommit.GetProperty("ok").GetBoolean() && HasDiag(stripCommit, "LockedTarget"),
                "M7.2 (72-P0-04): narrow 26x38 interactive strip over locked pauseBtn refused over MCP");

            // 4. 72-P1-05: same-tx newly inserted overflowing Text without ref auto-repairs & commits via MCP!
            const string overflowIns = """[{"op":"insert","parent":"root","type":"Text","props":{"anchor":"topLeft","inset":[24,24],"size":[200,20],"fontSize":20,"wrap":"none","text":"LONG OVERFLOWING NEWLY INSERTED BANNER TEXT WITHOUT EXPLICIT REF"}}]""";
            JsonElement repOk = await CallJson(client, "ui.validate_and_repair", $$$"""{"document":"m72-doc-a","expectedRevision":2,"requestId":"m72-rep-new","autoCommit":true,"operations":{{{overflowIns}}},"viewports":[{"name":"hd","width":1280,"height":720}]}""", expectError: false, cts.Token);
            check(repOk.GetProperty("ok").GetBoolean() && repOk.GetProperty("committed").GetBoolean() && repOk.GetProperty("revision").GetUInt64() == 3,
                "M7.2 (72-P1-05): same-tx newly inserted overflowing Text auto-repairs and commits via MCP");

            // 5. Revoke live authorization -> new commits blocked immediately!
            server.RunExclusive(s => { s.Policy = new UiSessionPolicy(); return true; });
            JsonElement afterRevoke = await CallJson(client, "ui.commit", """{"document":"m72-doc-a","expectedRevision":3,"requestId":"m72-revoked","operations":[{"op":"setProp","target":"root","property":"opacity","value":0.7}]}""", expectError: true, cts.Token);
            check(!afterRevoke.GetProperty("ok").GetBoolean() && HasDiag(afterRevoke, "AuthorizationRequired"),
                "M7.2 (72-P0-02): revoking live authorization immediately blocks subsequent MCP writes");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    // Spec 0255 (UI-M8.1): 13-widget ui.describe schema projection, AI independent creation, validation refusal, and human handoff.
    private static async Task TestM81WidgetsDescribeCreateAndHandoff(string hostDll, Action<bool, string> check)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_ui_m81_mcp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var ports = new UiPortCatalog()
                .AddData("settings.muted", UiPropKind.Bool)
                .AddData("settings.volume", UiPropKind.Double)
                .AddData("inventory.items", UiPropKind.StringList)
                .AddAction("settings.muteChanged")
                .AddAction("settings.volumeChanged")
                .AddAction("inventory.select");
            var session = new UiAuthoringSession(ports: ports, policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: true));
            string docPath = Path.Combine(tmpDir, "ai_settings_inv.ui.json");
            File.WriteAllText(docPath, """{"schema":"atlantis.ui/1","id":"ai-m81","canvas":{"reference":[1280,720],"fit":"contain","respectSafeArea":false},"root":{"id":"root","type":"Panel","props":{"anchor":"stretch"}}}""", new UTF8Encoding(false));
            session.OpenFile(docPath);

            string sessionFile = Path.Combine(tmpDir, "ui-session.json");
            using var server = new UiAuthoringServer(session, tmpDir, sessionFile);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Atlantis UI MCP M8.1",
                Command = "dotnet",
                Arguments = [hostDll, "--ui-session", sessionFile],
            }), cancellationToken: cts.Token);

            // 1. Closed 9-tool surface unchanged; ui.describe projects all 13 widgets and widgetSchemas!
            var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
            check(tools.Count == 9, "M8.1: closed 9-tool ui.* MCP surface preserved");
            JsonElement desc = await CallJson(client, "ui.describe", """{}""", expectError: false, cts.Token);
            check(desc.GetProperty("widgets").GetArrayLength() >= 13 &&
                  desc.GetProperty("widgetSchemas").TryGetProperty("Grid", out JsonElement gridSchema) &&
                  gridSchema.GetProperty("events").EnumerateArray().Any(static e => e.GetString() == "select") &&
                  desc.GetProperty("widgetSchemas").TryGetProperty("InputField", out JsonElement inpSchema) &&
                  inpSchema.GetProperty("events").EnumerateArray().Any(static e => e.GetString() == "submit"),
                "M8.1: ui.describe projects M8.1 widgets and widgetSchemas from shared catalog");

            // 2. Invalid M8.1 Slider (min > max) refused atomically over MCP.
            JsonElement badSlider = await CallJson(client, "ui.commit", """{"document":"ai-m81","expectedRevision":1,"requestId":"m81-bad","operations":[{"op":"insert","parent":"root","type":"Slider","ref":"$s","props":{"min":100,"max":10,"value":50}}]}""", expectError: true, cts.Token);
            check(!badSlider.GetProperty("ok").GetBoolean() && HasDiag(badSlider, "PropertyOutOfRange"),
                "M8.1: invalid Slider min > max refused over MCP");

            // 3. AI independently authors Toggle + Slider + Dropdown + InputField + 4-column Grid in one tx.
            const string buildOps = """
            [
              {"op":"insert","parent":"root","type":"Toggle","ref":"$t","props":{"anchor":"topLeft","inset":[24,24],"size":[240,36],"label":"Mute"}},
              {"op":"bind","target":"$t","port":"checked","source":"settings.muted"},
              {"op":"bindAction","target":"$t","event":"change","action":"settings.muteChanged"},
              {"op":"insert","parent":"root","type":"Slider","ref":"$s","props":{"anchor":"topLeft","inset":[24,72],"size":[240,32],"min":0,"max":100,"step":5,"value":50}},
              {"op":"bind","target":"$s","port":"value","source":"settings.volume"},
              {"op":"insert","parent":"root","type":"Dropdown","ref":"$d","props":{"anchor":"topLeft","inset":[24,116],"size":[240,36],"options":["Low","Med","High"],"selectedIndex":1}},
              {"op":"insert","parent":"root","type":"InputField","ref":"$i","props":{"anchor":"topLeft","inset":[24,164],"size":[240,36],"placeholder":"Filter..."}},
              {"op":"insert","parent":"root","type":"Grid","ref":"$g","props":{"anchor":"topLeft","inset":[300,24],"size":[640,480],"columns":4,"cellSize":[140,80],"dataSource":"inventory.items"}},
              {"op":"bindAction","target":"$g","event":"select","action":"inventory.select"}
            ]
            """;
            JsonElement aiBuild = await CallJson(client, "ui.commit", $$$"""{"document":"ai-m81","expectedRevision":1,"requestId":"m81-build","operations":{{{buildOps}}}}""", expectError: false, cts.Token);
            check(aiBuild.GetProperty("ok").GetBoolean() && aiBuild.GetProperty("revision").GetUInt64() == 2,
                "M8.1: AI independently created Toggle/Slider/Dropdown/InputField/Grid via MCP");
            string gridId = aiBuild.GetProperty("mintedRefs").GetProperty("$g").GetString()!;

            // 4. Human handoff: designer modifies AI-authored Grid columns 4 -> 5, saves, reopens, and runs 1,000-item filter!
            UiCommitReceipt humanEdit = server.RunExclusive(s => s.Commit(new UiCommitRequest("ai-m81", 2, "human-cols", new[]
            {
                new UiOperation { Op = UiOpKind.SetProperty, Target = gridId, Property = "columns", Value = UiPropValue.FromInt(5) },
            }, UiActorKind.Human, "Human handoff grid columns")));
            check(humanEdit.Ok && humanEdit.Revision == 3, "M8.1: human handoff edited AI-created Grid cleanly");
            JsonElement saved = await CallJson(client, "ui.save", """{"document":"ai-m81"}""", expectError: false, cts.Token);
            check(saved.GetProperty("ok").GetBoolean() && File.Exists(docPath), "M8.1: handoff document saved atomically");

            UiDocument reopened = UiDocumentCodec.Parse(File.ReadAllText(docPath, Encoding.UTF8)).Document!;
            var data = new UiDataContext();
            var items = Enumerable.Range(0, 1000).Select(static i => new UiCollectionItem($"k{i}", $"Item {i}")).ToList();
            data.SetItems("inventory.items", items);
            using var rt = new UiInstance(reopened, data: data);
            rt.AttachViewport(1280, 720);
            rt.UpdateLayout();
            var vg = rt.GetVirtualCollection(gridId);
            check(vg is not null && vg.Columns == 5 && vg.ItemCount == 1000 && vg.PoolCapacity < 120,
                "M8.1: reopened handoff Grid runs 5-column 1,000-item virtualization cleanly");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    // Spec 0258 (UI-M8.2): AI queries effective constraints/size sources across 4 viewports, catches LayoutConflict, builds & hands off to human.
    private static async Task TestM82ResponsiveLayoutConstraintsAndHandoff(string hostDll, Action<bool, string> check)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_mcp_m82_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var ports = new UiPortCatalog()
                .AddData("inventory.items", UiPropKind.StringList)
                .AddAction("inventory.select");
            var session = new UiAuthoringSession(ports: ports, policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: true));
            string docPath = Path.Combine(tmpDir, "ai_responsive_inv.ui.json");
            File.WriteAllText(docPath, """{"schema":"atlantis.ui/1","id":"ai-m82","canvas":{"reference":[1280,720],"fit":"responsive","respectSafeArea":true},"root":{"id":"root","type":"Panel","props":{"anchor":"stretch"}}}""", new UTF8Encoding(false));
            session.OpenFile(docPath);

            string sessionFile = Path.Combine(tmpDir, "ui-session.json");
            using var server = new UiAuthoringServer(session, tmpDir, sessionFile);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Atlantis UI MCP M8.2",
                Command = "dotnet",
                Arguments = [hostDll, "--ui-session", sessionFile],
            }), cancellationToken: cts.Token);

            // 1. Closed 9-tool tier preserved; ui.describe exposes responsive canvasFitModes and 16-anchor + sizing-mode enums.
            var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
            check(tools.Count == 9, "M8.2: closed 9-tool ui.* MCP surface preserved");
            JsonElement desc = await CallJson(client, "ui.describe", """{}""", expectError: false, cts.Token);
            check(desc.GetProperty("canvasFitModes").EnumerateArray().Any(static e => e.GetString() == "responsive") &&
                  desc.GetProperty("widgetSchemas").GetProperty("Panel").GetProperty("enums").GetProperty("anchor").GetArrayLength() == 16 &&
                  desc.GetProperty("widgetSchemas").GetProperty("Panel").GetProperty("enums").GetProperty("widthMode").GetArrayLength() == 4,
                "M8.2: ui.describe projects responsive fit mode, 16 anchors, and 4 sizing modes");

            // 2. AI builds responsive header (long title) + auto-column Grid in one tx.
            const string buildOps = """
            [
              {"op":"insert","parent":"root","type":"Stack","ref":"$page","props":{"anchor":"stretch","inset":[20,16,20,16],"direction":"vertical","gap":12,"alignItems":"stretch"}},
              {"op":"insert","parent":"$page","type":"Text","ref":"$title","props":{"widthMode":"fill","heightMode":"content","text":"ROYAL EXPEDITION RESPONSIVE INVENTORY HEADER TITLE","fontSize":22,"wrap":"word"}},
              {"op":"insert","parent":"$page","type":"Grid","ref":"$grid","props":{"grow":1,"widthMode":"fill","minSize":[240,180],"autoColumns":true,"minCellWidth":180,"maxColumns":8,"cellSize":[180,80],"columnGap":10,"rowGap":10,"dataSource":"inventory.items"}},
              {"op":"bindAction","target":"$grid","event":"select","action":"inventory.select"}
            ]
            """;
            JsonElement built = await CallJson(client, "ui.commit", $$$"""{"document":"ai-m82","expectedRevision":1,"requestId":"m82-build","operations":{{{buildOps}}}}""", expectError: false, cts.Token);
            check(built.GetProperty("ok").GetBoolean() && built.GetProperty("revision").GetUInt64() == 2, "M8.2: AI authored responsive layout via MCP");
            string titleId = built.GetProperty("mintedRefs").GetProperty("$title").GetString()!;
            string gridId = built.GetProperty("mintedRefs").GetProperty("$grid").GetString()!;

            // 3. AI queries effective constraints & size sources across all 4 Chapter 19 viewports via ui.query_layout!
            const string vpsJson = """[{"name":"800x600","width":800,"height":600},{"name":"1280x720","width":1280,"height":720},{"name":"1920x1080","width":1920,"height":1080},{"name":"2340x1080-safe","width":2340,"height":1080,"safeArea":[60,0,60,24]}]""";
            JsonElement q = await CallJson(client, "ui.query_layout", $$$"""{"document":"ai-m82","viewports":{{{vpsJson}}}}""", expectError: false, cts.Token);
            var cols = new List<int>();
            foreach (JsonElement vp in q.GetProperty("viewports").EnumerateArray())
            {
                check(!vp.GetProperty("hasOverflow").GetBoolean() && !vp.GetProperty("hasLayoutConflict").GetBoolean(),
                    $"M8.2: ui.query_layout clean on {vp.GetProperty("viewport").GetString()}");
                JsonElement titleNode = vp.GetProperty("nodes").EnumerateArray().First(n => n.GetProperty("id").GetString() == titleId);
                JsonElement gridNode = vp.GetProperty("nodes").EnumerateArray().First(n => n.GetProperty("id").GetString() == gridId);
                check(titleNode.GetProperty("heightSource").GetString() == "Content" &&
                      gridNode.GetProperty("widthSource").GetString() == "ParentFill" &&
                      gridNode.GetProperty("effectiveMinSize")[0].GetSingle() == 240f,
                    "M8.2: ui.query_layout exposes per-axis size sources and effective constraints");
                cols.Add(gridNode.GetProperty("effectiveColumns").GetInt32());
            }
            check(cols.Count == 4 && cols[0] < cols[1] && cols[1] < cols[2] && cols[2] <= 8,
                $"M8.2: effectiveColumns adapts across 4 viewports: [{string.Join(", ", cols)}]");

            // 4. Mutual layout conflict refused atomically over MCP with LayoutConflict code.
            const string badOps = """
            [
              {"op":"insert","parent":"root","type":"Panel","ref":"$cParent","props":{"widthMode":"content","heightMode":"content"}},
              {"op":"insert","parent":"$cParent","type":"Panel","ref":"$cChild","props":{"widthMode":"fill","size":[0,40]}}
            ]
            """;
            JsonElement bad = await CallJson(client, "ui.commit", $$$"""{"document":"ai-m82","expectedRevision":2,"requestId":"m82-conflict","operations":{{{badOps}}}}""", expectError: true, cts.Token);
            check(!bad.GetProperty("ok").GetBoolean() && HasDiag(bad, "LayoutConflict"),
                "M8.2: circular content<->fill layout conflict refused over MCP with LayoutConflict");

            // 5. Human handoff adjusts minCellWidth -> 220, saves, reopens, and verifies runtime auto-column reflow.
            UiCommitReceipt human = server.RunExclusive(s => s.Commit(new UiCommitRequest("ai-m82", 2, "human-mcw", new[]
            {
                new UiOperation { Op = UiOpKind.SetProperty, Target = gridId, Property = "minCellWidth", Value = UiPropValue.FromDouble(220) },
            }, UiActorKind.Human, "Adjust minCellWidth")));
            check(human.Ok && human.Revision == 3, "M8.2: human handoff edited AI Grid minCellWidth cleanly");
            JsonElement saveRes = await CallJson(client, "ui.save", """{"document":"ai-m82"}""", expectError: false, cts.Token);
            check(saveRes.GetProperty("ok").GetBoolean(), "M8.2: handoff responsive screen saved atomically");

            UiDocument reopened = UiDocumentCodec.Parse(File.ReadAllText(docPath, Encoding.UTF8)).Document!;
            var data = new UiDataContext();
            data.SetItems("inventory.items", Enumerable.Range(0, 1000).Select(static i => new UiCollectionItem($"k{i}", $"Item {i}")).ToList());
            using var rt = new UiInstance(reopened, data: data);
            rt.AttachViewport(800, 600);
            rt.UpdateLayout();
            int cNarrow = rt.GetVirtualCollection(gridId)!.Columns;
            rt.AttachViewport(1920, 1080);
            rt.UpdateLayout();
            int cWide = rt.GetVirtualCollection(gridId)!.Columns;
            check(cNarrow < cWide && cWide <= 8, $"M8.2: reopened handoff virtual Grid reflows cleanly ({cNarrow} -> {cWide} cols)");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    // Spec 0259 (UI-M8.3): AI inspects ItemSlot component schema/digests/upgrades, authors Inventory/Equipment + controller, previews/applies safe v1->v2 upgrade, rejects breaking v2->v3, hands off to human.
    private static async Task TestM83ComponentsControllersAndUpgradeHandoff(string hostDll, string repoRoot, Action<bool, string> check)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_mcp_m83_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tmpDir, "components"));
        try
        {
            string srcM83 = Path.Combine(repoRoot, "tests", "csharp", "Atlantis.Ui.Tests", "Fixtures", "m83_components");
            File.Copy(Path.Combine(srcM83, "ui_catalog.json"), Path.Combine(tmpDir, "ui_catalog.json"));
            string docPath = Path.Combine(tmpDir, "inventory_equipment_m83.ui.json");
            File.Copy(Path.Combine(srcM83, "inventory_equipment_m83.ui.json"), docPath);
            foreach (string cf in Directory.GetFiles(Path.Combine(srcM83, "components"), "*.ui_component.json"))
                File.Copy(cf, Path.Combine(tmpDir, "components", Path.GetFileName(cf)));

            var (cat, _) = UiProjectCatalog.LoadFromDirectory(tmpDir);
            var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: true));
            session.AttachProjectCatalog(cat!);
            session.OpenFile(docPath);

            string sessionFile = Path.Combine(tmpDir, "ui-session.json");
            using var server = new UiAuthoringServer(session, tmpDir, sessionFile);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Atlantis UI MCP M8.3",
                Command = "dotnet",
                Arguments = [hostDll, "--ui-session", sessionFile],
            }), cancellationToken: cts.Token);

            // 1. Closed 9-tool tier preserved; ui.describe exposes ItemSlot version, digest, parameters, controllers & availableUpgrades!
            var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
            check(tools.Count == 9, "M8.3: closed 9-tool ui.* MCP surface preserved");
            JsonElement desc = await CallJson(client, "ui.describe", """{}""", expectError: false, cts.Token);
            JsonElement slotV1 = desc.GetProperty("componentDetails").GetProperty("ItemSlot@1.0.0");
            check(slotV1.GetProperty("version").GetString() == "1.0.0" &&
                  slotV1.GetProperty("digest").GetString()!.StartsWith("sha256:", StringComparison.Ordinal) &&
                  slotV1.GetProperty("parameters").TryGetProperty("slotState", out _) &&
                  slotV1.GetProperty("controllers")[0].GetProperty("name").GetString() == "slotState" &&
                  slotV1.GetProperty("availableUpgrades").GetArrayLength() == 2,
                "M8.3: ui.describe projects component version, digest, parameters, controllers, and availableUpgrades");

            // 2. Dry-run preview of safe upgrade v1 -> v2 via ui.preview_diff does NOT advance revision!
            JsonElement prevV2 = await CallJson(client, "ui.preview_diff", """{"document":"inventory-equipment-m83","expectedRevision":1,"operations":[{"op":"upgradeComponent","target":"invSlot0","component":"ItemSlot@2.0.0"}]}""", expectError: false, cts.Token);
            check(prevV2.GetProperty("ok").GetBoolean() && prevV2.GetProperty("projectedRevision").GetUInt64() == 2 &&
                  prevV2.GetProperty("diff")[0].GetProperty("kind").GetString() == "upgradeComponent",
                "M8.3: ui.preview_diff previews safe component upgrade without mutating session");

            // 3. AI commits safe upgrade v1 -> v2 on invSlot0; preserves overrides & slots!
            JsonElement upV2 = await CallJson(client, "ui.commit", """{"document":"inventory-equipment-m83","expectedRevision":1,"requestId":"m83-up-v2","operations":[{"op":"upgradeComponent","target":"invSlot0","component":"ItemSlot@2.0.0"}]}""", expectError: false, cts.Token);
            check(upV2.GetProperty("ok").GetBoolean() && upV2.GetProperty("revision").GetUInt64() == 2,
                "M8.3: AI committed safe ItemSlot@1.0.0 -> 2.0.0 upgrade over MCP");

            // 4. AI attempts breaking upgrade v2 -> v3 -> refused with exact conflict codes/fields and keeps v2!
            JsonElement badV3 = await CallJson(client, "ui.commit", """{"document":"inventory-equipment-m83","expectedRevision":2,"requestId":"m83-up-v3","operations":[{"op":"upgradeComponent","target":"invSlot0","component":"ItemSlot@3.0.0"}]}""", expectError: true, cts.Token);
            check(!badV3.GetProperty("ok").GetBoolean() &&
                  HasDiag(badV3, "UpgradePartRemoved") &&
                  HasDiag(badV3, "UpgradeSlotRemoved") &&
                  HasDiag(badV3, "UpgradePropTypeChanged"),
                "M8.3: breaking upgrade v2->v3 refused over MCP with exact conflict diagnostics");

            // 5. AI adds document controller via undoable setController op & human handoff saves + reopens cleanly!
            const string ctrlOp = """{"document":"inventory-equipment-m83","expectedRevision":2,"requestId":"m83-ctrl","operations":[{"op":"setController","controller":{"name":"panelMode","pages":["bag","equip"],"defaultPage":"bag","gears":[{"target":"equipmentBar","property":"opacity","values":{"bag":0.6,"equip":1.0}}]}}]}""";
            JsonElement ctrlRes = await CallJson(client, "ui.commit", ctrlOp, expectError: false, cts.Token);
            check(ctrlRes.GetProperty("ok").GetBoolean() && ctrlRes.GetProperty("revision").GetUInt64() == 3,
                "M8.3: AI committed undoable setController op over MCP");

            UiCommitReceipt humanEdit = server.RunExclusive(s => s.Commit(new UiCommitRequest("inventory-equipment-m83", 3, "human-param", new[]
            {
                new UiOperation { Op = UiOpKind.SetProperty, Target = "invSlot0", Property = "slotLabel", Value = UiPropValue.FromString("Mythril Sword") },
            }, UiActorKind.Human, "Human handoff param edit")));
            check(humanEdit.Ok && humanEdit.Revision == 4, "M8.3: human handoff edited AI-upgraded instance cleanly");

            JsonElement saved = await CallJson(client, "ui.save", """{"document":"inventory-equipment-m83"}""", expectError: false, cts.Token);
            check(saved.GetProperty("ok").GetBoolean(), "M8.3: handoff document saved atomically");
            UiDocument reopened = UiDocumentCodec.Parse(File.ReadAllText(docPath, Encoding.UTF8)).Document!;
            check(reopened.Root.FindNode("invSlot0")!.Component!.Specifier == "ItemSlot@2.0.0" &&
                  reopened.Root.FindNode("invSlot0")!.Props["slotLabel"].AsString() == "Mythril Sword" &&
                  reopened.Root.FindNode("invSlot0")!.Overrides.ContainsKey("badge") &&
                  reopened.Controllers.Any(static c => c.Name == "panelMode"),
                "M8.3: reopened handoff screen preserves v2 upgrade, overrides, human edits, and controller");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    // Spec 0260 (UI-M8.4): MCP 17-widget describe, overlayLayers, query_layout activeOverlayStack/clickThrough, AI authoring, occlusion parity & human handoff.
    private static async Task TestM84OverlaysDescribeQueryAndHandoff(string hostDll, Action<bool, string> check)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "atlantis_mcp_m84_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string docPath = Path.Combine(tmpDir, "ai_m84.ui.json");
            const string seed = """
            {
              "schema":"atlantis.ui/1","id":"ai-m84",
              "canvas":{"reference":[1280,720],"fit":"contain","respectSafeArea":false},
              "root":{"id":"root","type":"Panel","props":{"anchor":"stretch"},"children":[
                {"id":"btn_locked_item","type":"Button","props":{"anchor":"topLeft","inset":[40,40],"size":[180,44],"label":"Locked Sword"},"events":{"click":{"action":"item.select"}}}
              ]}
            }
            """;
            File.WriteAllText(docPath, seed, Encoding.UTF8);

            var ports = new UiPortCatalog()
                .AddData("dialog.open", UiPropKind.Bool)
                .AddAction("item.select")
                .AddAction("dialog.confirm")
                .AddAction("dialog.cancel");

            var session = new UiAuthoringSession(ports: ports, policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: true));
            session.OpenFile(docPath);
            session.Commit(new UiCommitRequest("ai-m84", 1, "lk-m84", new[]
            {
                new UiOperation { Op = UiOpKind.SetLock, Target = "btn_locked_item", LockScope = UiLockScope.Position, Locked = true },
            }, UiActorKind.Human, "Lock item button"));

            string sessionFile = Path.Combine(tmpDir, "ui-session.json");
            using var server = new UiAuthoringServer(session, tmpDir, sessionFile);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Atlantis UI MCP M8.4",
                Command = "dotnet",
                Arguments = [hostDll, "--ui-session", sessionFile],
            }), cancellationToken: cts.Token);

            // 1. Closed 9-tool tier preserved; ui.describe projects all 17 widgets + overlayLayers!
            var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
            check(tools.Count == 9, "M8.4: closed 9-tool ui.* MCP surface preserved");
            JsonElement desc = await CallJson(client, "ui.describe", """{}""", expectError: false, cts.Token);
            check(desc.GetProperty("widgets").GetArrayLength() == 17 &&
                  desc.GetProperty("overlayLayers").GetArrayLength() == 5 &&
                  desc.GetProperty("widgetSchemas").TryGetProperty("Window", out _) &&
                  desc.GetProperty("widgetSchemas").TryGetProperty("Popup", out _) &&
                  desc.GetProperty("widgetSchemas").TryGetProperty("Modal", out JsonElement modSchema) &&
                  modSchema.GetProperty("events").EnumerateArray().Any(static e => e.GetString() == "cancel") &&
                  desc.GetProperty("widgetSchemas").TryGetProperty("Tooltip", out JsonElement tipSchema) &&
                  tipSchema.GetProperty("events").GetArrayLength() == 0,
                "M8.4: ui.describe projects all 17 widgets, 5 overlayLayers, and Modal/Tooltip schemas");

            // 2. Occlusion parity: AI inserting an OPEN Modal over locked btn_locked_item is refused (LockedTarget), whereas Tooltip over it PASSES (click-through)!
            JsonElement badModal = await CallJson(client, "ui.commit", """{"document":"ai-m84","expectedRevision":2,"requestId":"m84-bad-mod","operations":[{"op":"insert","parent":"root","type":"Modal","ref":"$m","props":{"anchor":"center","size":[400,200],"title":"Blocking","open":true}}]}""", expectError: true, cts.Token);
            check(!badModal.GetProperty("ok").GetBoolean() && HasDiag(badModal, "LockedTarget"),
                "M8.4: open Modal occluding locked background button refused atomically over MCP");

            const string aiBuildOps = """
            [
              {"op":"insert","parent":"root","type":"Window","ref":"$w","props":{"anchor":"topLeft","inset":[320,60],"size":[420,300],"title":"Details","open":true}},
              {"op":"insert","parent":"root","type":"Popup","ref":"$p","props":{"anchor":"topLeft","inset":[320,370],"size":[220,120],"open":false}},
              {"op":"insert","parent":"root","type":"Modal","ref":"$m","props":{"anchor":"center","size":[400,200],"title":"Confirm","open":false,"dismissOnEscape":true}},
              {"op":"insert","parent":"$m","type":"Button","ref":"$ok","props":{"anchor":"topLeft","inset":[16,70],"size":[140,40],"label":"Confirm"}},
              {"op":"bindAction","target":"$ok","event":"click","action":"dialog.confirm"},
              {"op":"insert","parent":"root","type":"Tooltip","ref":"$t","props":{"anchorTarget":"btn_locked_item","placement":"center","size":[180,44],"text":"Sword +5","open":true}}
            ]
            """;
            JsonElement aiOk = await CallJson(client, "ui.commit", $$$"""{"document":"ai-m84","expectedRevision":2,"requestId":"m84-build","operations":{{{aiBuildOps}}}}""", expectError: false, cts.Token);
            check(aiOk.GetProperty("ok").GetBoolean() && aiOk.GetProperty("revision").GetUInt64() == 3,
                "M8.4: AI independently authored Window/Popup/Modal + click-through Tooltip over locked button");
            string modalId = aiOk.GetProperty("mintedRefs").GetProperty("$m").GetString()!;
            string tipId = aiOk.GetProperty("mintedRefs").GetProperty("$t").GetString()!;

            // 3. ui.query_layout reports layer, isOpen, blocksBehind, and clickThrough metadata cleanly!
            JsonElement qLayout = await CallJson(client, "ui.query_layout", """{"document":"ai-m84","viewports":[{"name":"1280x720","width":1280,"height":720}]}""", expectError: false, cts.Token);
            JsonElement vpNodes = qLayout.GetProperty("viewports")[0].GetProperty("nodes");
            bool tipClickThrough = vpNodes.EnumerateArray().Any(n =>
                n.GetProperty("id").GetString() == tipId &&
                n.TryGetProperty("layer", out JsonElement l) && l.GetString() == "tooltip" &&
                n.TryGetProperty("clickThrough", out JsonElement ctEl) && ctEl.GetBoolean());
            bool modalReportedClosed = vpNodes.EnumerateArray().Any(n =>
                n.GetProperty("id").GetString() == modalId &&
                n.TryGetProperty("layer", out JsonElement l) && l.GetString() == "modal" &&
                n.TryGetProperty("isOpen", out JsonElement opEl) && !opEl.GetBoolean());
            check(tipClickThrough && modalReportedClosed, "M8.4: ui.query_layout exposes overlay layer, isOpen, and Tooltip clickThrough");

            // 4. Human handoff adjusts AI-authored Modal title, saves, reopens, and runs runtime blocking & focus restore!
            UiCommitReceipt humanEdit = server.RunExclusive(s => s.Commit(new UiCommitRequest("ai-m84", 3, "human-title", new[]
            {
                new UiOperation { Op = UiOpKind.SetProperty, Target = modalId, Property = "title", Value = UiPropValue.FromString("Confirm Action") },
            }, UiActorKind.Human, "Human handoff modal title")));
            check(humanEdit.Ok && humanEdit.Revision == 4, "M8.4: human handoff edited AI-created Modal cleanly");

            JsonElement saved = await CallJson(client, "ui.save", """{"document":"ai-m84"}""", expectError: false, cts.Token);
            check(saved.GetProperty("ok").GetBoolean(), "M8.4: handoff document saved atomically");
            UiDocument reopened = UiDocumentCodec.Parse(File.ReadAllText(docPath, Encoding.UTF8)).Document!;
            using var rt = new UiInstance(reopened);
            rt.AttachViewport(1280f, 720f);
            rt.UpdateLayout();
            UiRuntimeNode lockedBtn = rt.FindNode("btn_locked_item")!;
            float bx = lockedBtn.ScreenRect.X + 20f, by = lockedBtn.ScreenRect.Y + 20f;
            check(rt.HitTestInteractive(bx, by)?.Id == "btn_locked_item" &&
                  rt.SetFocus("btn_locked_item") &&
                  rt.OpenOverlay(modalId) &&
                  rt.HitTestInteractive(bx, by) is null &&
                  rt.CloseOverlay(modalId, cancelled: true) &&
                  rt.FocusedNodeId == "btn_locked_item",
                "M8.4: reopened handoff screen passes Tooltip click-through, Modal blocking, and focus restore");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    // Spec 0262 (UI-M8.5): MCP animation/easing/interrupt schema projection, AI + Human editing same track, lock protection & handoff parity.
    private static async Task TestM85TransitionsSharedTrackAndHandoff(string hostDll, string repoRoot, Action<bool, string> check)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "atlantis_mcp_m85_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string srcDir = Path.Combine(repoRoot, "tests", "csharp", "Atlantis.Ui.Tests", "Fixtures", "m85_transitions");
            File.Copy(Path.Combine(srcDir, "ui_catalog.json"), Path.Combine(tmpDir, "ui_catalog.json"));
            string docPath = Path.Combine(tmpDir, "transitions_timeline_m85.ui.json");
            File.Copy(Path.Combine(srcDir, "transitions_timeline_m85.ui.json"), docPath);

            var (cat, _) = UiProjectCatalog.LoadFromDirectory(tmpDir);
            var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: true));
            session.AttachProjectCatalog(cat!);
            session.OpenFile(docPath);
            // Lock equipPanel Style so AI cannot touch equipEnter, while bagPanel remains unlocked for co-editing!
            session.Commit(new UiCommitRequest("transitions-timeline-m85", 1, "lk-m85", new[]
            {
                new UiOperation { Op = UiOpKind.SetLock, Target = "equipPanel", LockScope = UiLockScope.Style, Locked = true },
            }, UiActorKind.Human, "Lock equipPanel"));

            string sessionFile = Path.Combine(tmpDir, "ui-session.json");
            using var server = new UiAuthoringServer(session, tmpDir, sessionFile);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Atlantis UI MCP M8.5",
                Command = "dotnet",
                Arguments = [hostDll, "--ui-session", sessionFile],
            }), cancellationToken: cts.Token);

            // 1. Closed 9-tool tier preserved; ui.describe exposes animationProperties, easingKinds, interruptPolicies, transitionTriggers!
            var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
            check(tools.Count == 9, "M8.5: closed 9-tool ui.* MCP surface preserved");
            JsonElement desc = await CallJson(client, "ui.describe", """{}""", expectError: false, cts.Token);
            check(desc.GetProperty("animationProperties").GetArrayLength() == 5 &&
                  desc.GetProperty("easingKinds").GetArrayLength() == 8 &&
                  desc.GetProperty("interruptPolicies").GetArrayLength() == 4 &&
                  desc.GetProperty("transitionTriggers").GetArrayLength() == 3,
                "M8.5: ui.describe projects animationProperties, 8 easingKinds, 4 interruptPolicies, and 3 transitionTriggers");

            // 2. AI attempting to edit animation targeting locked equipPanel is refused atomically with LockedTarget!
            const string badEquipAnim = """{"document":"transitions-timeline-m85","expectedRevision":2,"requestId":"m85-bad","operations":[{"op":"setAnimation","animationName":"equipEnter","animation":{"duration":0.5,"tracks":[{"target":"equipPanel","property":"opacity","from":0,"to":1,"easing":"linear"}]}}]}""";
            JsonElement badRes = await CallJson(client, "ui.commit", badEquipAnim, expectError: true, cts.Token);
            check(!badRes.GetProperty("ok").GetBoolean() && HasDiag(badRes, "LockedTarget"),
                "M8.5: AI editing track on locked node refused atomically over MCP");

            // 3. AI modifies unlocked bagEnter track keyframes & adds a manual transition via ui.preview_diff -> ui.commit!
            const string aiTrackOp = """
            [
              {"op":"setAnimation","animationName":"bagEnter","animation":{
                "duration":0.4,"interrupt":"blendFromCurrent","onComplete":"anim.bagEnterDone","onCancel":"anim.bagEnterCancelled",
                "tracks":[
                  {"trackId":"bag-opacity","target":"bagPanel","property":"opacity","easing":"easeOutCubic","keyframes":[
                    {"time":0,"value":0},{"time":0.2,"value":0.75,"easing":"easeOutQuad"},{"time":0.4,"value":1,"easing":"easeOutCubic"}
                  ]},
                  {"trackId":"bag-offsetY","target":"bagPanel","property":"offsetY","easing":"easeOutBack","keyframes":[
                    {"time":0,"value":24},{"time":0.4,"value":0,"easing":"easeOutBack"}
                  ]}
                ]
              }},
              {"op":"setTransition","transition":{"name":"manualBag","trigger":"manual","source":"bagPanel","to":"open","animation":"bagEnter","interrupt":"blendFromCurrent"}}
            ]
            """;
            JsonElement prevDiff = await CallJson(client, "ui.preview_diff", $$$"""{"document":"transitions-timeline-m85","expectedRevision":2,"operations":{{{aiTrackOp}}}}""", expectError: false, cts.Token);
            check(prevDiff.GetProperty("ok").GetBoolean() && prevDiff.GetProperty("projectedRevision").GetUInt64() == 3,
                "M8.5: ui.preview_diff previews setAnimation + setTransition cleanly");

            JsonElement aiCommit = await CallJson(client, "ui.commit", $$$"""{"document":"transitions-timeline-m85","expectedRevision":2,"requestId":"m85-ai-track","operations":{{{aiTrackOp}}}}""", expectError: false, cts.Token);
            check(aiCommit.GetProperty("ok").GetBoolean() && aiCommit.GetProperty("revision").GetUInt64() == 3,
                "M8.5: AI committed shared bagEnter track edit & transition over MCP");

            // 4. Human handoff edits the EXACT SAME bagEnter track (mid keyframe 0.75 -> 0.8), saves, reopens, and verifies runtime parity!
            UiCommitReceipt humanEdit = server.RunExclusive(s =>
            {
                s.TryRead("transitions-timeline-m85", out UiDocument? cur, out _, out _);
                UiAnimationDefinition next = cur!.Animations["bagEnter"].DeepClone();
                next.Tracks[0].Keyframes[1].Value = UiPropValue.FromDouble(0.8);
                return s.Commit(new UiCommitRequest("transitions-timeline-m85", 3, "human-track", new[]
                {
                    new UiOperation { Op = UiOpKind.SetAnimation, Animation = next },
                }, UiActorKind.Human, "Human handoff edit same track"));
            });
            check(humanEdit.Ok && humanEdit.Revision == 4, "M8.5: human handoff edited AI-modified bagEnter track cleanly");

            JsonElement saved = await CallJson(client, "ui.save", """{"document":"transitions-timeline-m85"}""", expectError: false, cts.Token);
            check(saved.GetProperty("ok").GetBoolean(), "M8.5: handoff document saved atomically");

            UiDocument reopened = UiDocumentCodec.Parse(File.ReadAllText(docPath, Encoding.UTF8)).Document!;
            using var rt = new UiInstance(reopened, catalog: cat);
            rt.AttachViewport(1280f, 720f);
            rt.UpdateLayout();
            check(rt.TriggerTransition("manualBag") && rt.AdvanceAnimations(0.2f) &&
                  MathF.Abs((rt.FindNode("bagPanel")!.AnimOpacity ?? 0f) - 0.8f) < 1e-3f,
                "M8.5: reopened handoff screen plays human+AI co-edited track identically at midpoint (0.8)");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    // Spec 0264 (UI-M8.6): MCP closed 9-tool tier, ui.describe M8.6 enums/schemas, locked slot refusal, AI drop/nav edit, human handoff & 3-device runtime check.
    private static async Task TestM86ComplexInputDescribeLockAndHandoff(string hostDll, string repoRoot, Action<bool, string> check)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_mcp_m86_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string srcM86 = Path.Combine(repoRoot, "tests", "csharp", "Atlantis.Ui.Tests", "Fixtures", "m86_complex_input");
            File.Copy(Path.Combine(srcM86, "ui_catalog.json"), Path.Combine(tmpDir, "ui_catalog.json"));
            string docPath = Path.Combine(tmpDir, "complex_input_m86.ui.json");
            File.Copy(Path.Combine(srcM86, "complex_input_m86.ui.json"), docPath);

            var (cat, _) = UiProjectCatalog.LoadFromDirectory(tmpDir);
            var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: true, AllowAiDiskSave: true));
            session.AttachProjectCatalog(cat!);
            session.OpenFile(docPath);
            // Lock equipPotionSlot Subtree so AI cannot modify it while equipWeaponSlot remains co-editable!
            session.Commit(new UiCommitRequest("complex-input-m86", 1, "lk-m86", new[]
            {
                new UiOperation { Op = UiOpKind.SetLock, Target = "equipPotionSlot", LockScope = UiLockScope.Subtree, Locked = true },
            }, UiActorKind.Human, "Lock equipPotionSlot"));

            string sessionFile = Path.Combine(tmpDir, "ui-session.json");
            using var server = new UiAuthoringServer(session, tmpDir, sessionFile);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Atlantis UI MCP M8.6",
                Command = "dotnet",
                Arguments = [hostDll, "--ui-session", sessionFile],
            }), cancellationToken: cts.Token);

            // 1. Closed 9-tool tier preserved; ui.describe exposes M8.6 enums & widgetSchemas drag/nav properties.
            var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
            check(tools.Count == 9, "M8.6: closed 9-tool ui.* MCP surface preserved");
            JsonElement desc = await CallJson(client, "ui.describe", """{}""", expectError: false, cts.Token);
            check(desc.GetProperty("selectionModes").GetArrayLength() == 3 &&
                  desc.GetProperty("touchScrollArbitrationModes").GetArrayLength() == 3 &&
                  desc.GetProperty("inputDevices").GetArrayLength() == 3,
                "M8.6: ui.describe projects selectionModes, touchScrollArbitrationModes, and inputDevices");
            var gridProps = desc.GetProperty("widgetSchemas").GetProperty("Grid").GetProperty("properties").EnumerateArray().Select(static e => e.GetString()).ToHashSet(StringComparer.Ordinal);
            check(gridProps.Contains("selectionMode") && gridProps.Contains("draggable") && gridProps.Contains("dropAcceptTypes") && gridProps.Contains("touchScrollArbitration") && gridProps.Contains("navRight"),
                "M8.6: ui.describe Grid schema exposes M8.6 drag/select/arbitration/nav properties");

            // 2. AI attempting to edit locked equipPotionSlot is refused atomically with LockedTarget!
            const string badLocked = """{"document":"complex-input-m86","expectedRevision":2,"requestId":"m86-bad","operations":[{"op":"setProp","target":"equipPotionSlot","property":"dropAcceptTypes","value":["item"]}]}""";
            JsonElement badRes = await CallJson(client, "ui.commit", badLocked, expectError: true, cts.Token);
            check(!badRes.GetProperty("ok").GetBoolean() && HasDiag(badRes, "LockedTarget"),
                "M8.6: AI editing locked equipPotionSlot refused atomically over MCP");

            // 3. AI edits unlocked equipWeaponSlot dropAcceptTypes & bagGrid touchScrollArbitration via ui.preview_diff -> ui.commit!
            const string aiOps = """[{"op":"setProp","target":"equipWeaponSlot","property":"dropAcceptTypes","value":["item","weapon","potion"]},{"op":"setProp","target":"bagGrid","property":"touchScrollArbitration","value":"auto"}]""";
            JsonElement prev = await CallJson(client, "ui.preview_diff", $$$"""{"document":"complex-input-m86","expectedRevision":2,"operations":{{{aiOps}}}}""", expectError: false, cts.Token);
            check(prev.GetProperty("ok").GetBoolean() && prev.GetProperty("projectedRevision").GetUInt64() == 3, "M8.6: ui.preview_diff previews dropAcceptTypes edit cleanly");
            JsonElement committed = await CallJson(client, "ui.commit", $$$"""{"document":"complex-input-m86","expectedRevision":2,"requestId":"m86-ai-drop","operations":{{{aiOps}}}}""", expectError: false, cts.Token);
            check(committed.GetProperty("ok").GetBoolean() && committed.GetProperty("revision").GetUInt64() == 3, "M8.6: AI committed equipWeaponSlot dropAcceptTypes over MCP");

            // 4. Human handoff edits the same slot's label, saves, reopens, and verifies live Gamepad drop of quickItemBtn ('potion') onto equipWeaponSlot!
            UiCommitReceipt human = server.RunExclusive(s => s.Commit(new UiCommitRequest("complex-input-m86", 3, "human-m86", new[]
            {
                new UiOperation { Op = UiOpKind.SetProperty, Target = "equipWeaponSlot", Property = "label", Value = UiPropValue.FromString("Main Hand + Potion") },
            }, UiActorKind.Human, "Human handoff label edit")));
            check(human.Ok && human.Revision == 4, "M8.6: human handoff edited AI-modified slot cleanly");

            JsonElement saved = await CallJson(client, "ui.save", """{"document":"complex-input-m86"}""", expectError: false, cts.Token);
            check(saved.GetProperty("ok").GetBoolean(), "M8.6: handoff document saved atomically");

            UiDocument reopened = UiDocumentCodec.Parse(File.ReadAllText(docPath, Encoding.UTF8)).Document!;
            var data = new UiDataContext();
            data.SetItems("inventory.items", new[] { new UiCollectionItem("inv_0000", "Hero Blade") });
            using var rt = new UiInstance(reopened, catalog: cat, data: data);
            rt.AttachViewport(1280f, 720f);
            rt.UpdateLayout();
            check(rt.SetFocus("quickItemBtn"), "M8.6: focus quickItemBtn on reopened handoff screen");
            rt.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Gamepad: new UiGamepadState(NorthPressed: true, DeviceName: "Mcp-Gamepad")), 1);
            rt.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Gamepad: new UiGamepadState(DpadRight: true, DeviceName: "Mcp-Gamepad")), 2);
            rt.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Gamepad: new UiGamepadState(DpadUp: true, DeviceName: "Mcp-Gamepad")), 3);
            rt.ProcessInput(new UiInputSnapshot(-1f, -1f, false, true, Gamepad: new UiGamepadState(SouthPressed: true, DeviceName: "Mcp-Gamepad")), 4);
            check(rt.Actions.TryDequeue(out UiActionEvent startEv) && startEv.ActionId == "quick.dragStart" &&
                  rt.Actions.TryDequeue(out UiActionEvent dropEv) && dropEv.ActionId == "equipment.equipWeapon" && dropEv.ItemKey == "potion_quick_1" &&
                  rt.Actions.Count == 0 && rt.LastInputDeviceName == "Mcp-Gamepad",
                "M8.6: reopened handoff screen accepts AI-added 'potion' drop via Gamepad and records device name");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    // Spec 0267 (UI-M9-2 & M9-3): Locked CurrencyBar/EquipmentPanel, scoped ItemDetailPanel AI extension, human handoff, 2nd AI narrow pass, stale request 0-write & selective undo.
    private static async Task TestM9RpgInventoryEndToEndHandoff(string hostDll, string repoRoot, Action<bool, string> check)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_mcp_m9_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tmpDir, "components"));
        Directory.CreateDirectory(Path.Combine(tmpDir, "themes"));
        Directory.CreateDirectory(Path.Combine(tmpDir, "fonts"));
        try
        {
            string srcM9 = Path.Combine(repoRoot, "examples", "csharp", "RpgInventory", "assets", "ui");
            File.Copy(Path.Combine(srcM9, "ui_catalog.json"), Path.Combine(tmpDir, "ui_catalog.json"));
            string docPath = Path.Combine(tmpDir, "inventory_screen.ui.json");
            File.Copy(Path.Combine(srcM9, "inventory_screen.ui.json"), docPath);
            foreach (string f in Directory.GetFiles(Path.Combine(srcM9, "components"))) File.Copy(f, Path.Combine(tmpDir, "components", Path.GetFileName(f)));
            foreach (string f in Directory.GetFiles(Path.Combine(srcM9, "themes"))) File.Copy(f, Path.Combine(tmpDir, "themes", Path.GetFileName(f)));
            foreach (string f in Directory.GetFiles(Path.Combine(srcM9, "fonts"))) File.Copy(f, Path.Combine(tmpDir, "fonts", Path.GetFileName(f)));

            var (cat, _) = UiProjectCatalog.LoadFromDirectory(tmpDir);
            var detailScope = new UiEditScope(AllowedNodeIds: new HashSet<string>(StringComparer.Ordinal) { "ItemDetailPanel" });
            var session = new UiAuthoringSession(policy: new UiSessionPolicy(
                AllowAiDraftWrites: true,
                AllowAiDiskSave: true,
                AllowAiUndoHuman: false,
                AiScopeCeiling: detailScope,
                AuthorizedDocumentId: "rpg-inventory-screen"));
            session.AttachProjectCatalog(cat!);
            session.OpenFile(docPath);

            // M9-2 setup: Human locks CurrencyBar and EquipmentPanel (Subtree) while authorizing ItemDetailPanel only.
            UiCommitReceipt lockRec = session.Commit(new UiCommitRequest("rpg-inventory-screen", 1, "m9-locks", new[]
            {
                new UiOperation { Op = UiOpKind.SetLock, Target = "CurrencyBar", LockScope = UiLockScope.Subtree, Locked = true },
                new UiOperation { Op = UiOpKind.SetLock, Target = "EquipmentPanel", LockScope = UiLockScope.Subtree, Locked = true },
            }, UiActorKind.Human, "Lock CurrencyBar & EquipmentPanel"));
            check(lockRec.Ok && lockRec.Revision == 2, "M9-2: locked CurrencyBar and EquipmentPanel cleanly");

            string sessionFile = Path.Combine(tmpDir, "ui-session.json");
            using var server = new UiAuthoringServer(session, tmpDir, sessionFile);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Atlantis UI MCP M9",
                Command = "dotnet",
                Arguments = [hostDll, "--ui-session", sessionFile],
            }), cancellationToken: cts.Token);

            // 1. Closed 9-tool tier preserved; snapshot protected CurrencyBar & EquipmentPanel layout before AI edits.
            var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
            check(tools.Count == 9, "M9-2: closed 9-tool ui.* MCP tier preserved");
            JsonElement layoutBefore = await CallJson(client, "ui.query_layout", """{"document":"rpg-inventory-screen"}""", expectError: false, cts.Token);
            float currencyXBefore = FindNodeRectX(layoutBefore, "CurrencyBar");
            float equipXBefore = FindNodeRectX(layoutBefore, "EquipmentPanel");

            // 2. M9-2 protection check: AI attempting to touch CurrencyBar or EquipmentPanel is refused with 0 writes!
            JsonElement badCurr = await CallJson(client, "ui.commit", """{"document":"rpg-inventory-screen","expectedRevision":2,"requestId":"m9-bad-curr","operations":[{"op":"setProp","target":"goldLabel","property":"fontSize","value":22}]}""", expectError: true, cts.Token);
            JsonElement badEq = await CallJson(client, "ui.commit", """{"document":"rpg-inventory-screen","expectedRevision":2,"requestId":"m9-bad-eq","operations":[{"op":"setProp","target":"equipWeaponSlot","property":"slotLabel","value":"Hacked"}]}""", expectError: true, cts.Token);
            check(!badCurr.GetProperty("ok").GetBoolean() && !badEq.GetProperty("ok").GetBoolean(),
                "M9-2: AI refused atomically when attempting writes to locked CurrencyBar or EquipmentPanel");

            // 3. M9-2 AI extends authorized ItemDetailPanel with rarity badge + stat comparison + wrapped long-text layout (r3).
            const string ai1Ops = """
            [
              {"op":"insert","parent":"ItemDetailPanel","type":"Text","ref":"$rarity","props":{"anchor":"topLeft","inset":[14,96],"size":[284,22],"text":"Rare","fontSize":13,"color":[0.96,0.78,0.24,1]}},
              {"op":"bindData","target":"$rarity","port":"text","source":"detail.rarity"},
              {"op":"insert","parent":"ItemDetailPanel","type":"Text","ref":"$cmp","props":{"anchor":"topLeft","inset":[14,122],"size":[284,22],"text":"vs Weapon: +0","fontSize":12,"color":[0.24,0.88,0.54,1]}},
              {"op":"bindData","target":"$cmp","port":"text","source":"detail.compare"},
              {"op":"setProp","target":"detailDescription","property":"inset","value":[14,154]},
              {"op":"setProp","target":"detailDescription","property":"wrap","value":"word"}
            ]
            """;
            JsonElement prevAi1 = await CallJson(client, "ui.preview_diff", $$$"""{"document":"rpg-inventory-screen","expectedRevision":2,"operations":{{{ai1Ops}}}}""", expectError: false, cts.Token);
            check(prevAi1.GetProperty("ok").GetBoolean() && prevAi1.GetProperty("projectedRevision").GetUInt64() == 3, "M9-2: ui.preview_diff previews ItemDetailPanel extension cleanly");
            JsonElement ai1Res = await CallJson(client, "ui.commit", $$$"""{"document":"rpg-inventory-screen","expectedRevision":2,"requestId":"m9-ai-1","operations":{{{ai1Ops}}}}""", expectError: false, cts.Token);
            check(ai1Res.GetProperty("ok").GetBoolean() && ai1Res.GetProperty("revision").GetUInt64() == 3, "M9-2: AI committed ItemDetailPanel rarity & compare extension (r3)");
            string rarityNodeId = ai1Res.GetProperty("mintedRefs").GetProperty("$rarity").GetString()!;
            string compareNodeId = ai1Res.GetProperty("mintedRefs").GetProperty("$cmp").GetString()!;

            // Verify CurrencyBar & EquipmentPanel positions remained identical after AI commit.
            JsonElement layoutAfter = await CallJson(client, "ui.query_layout", """{"document":"rpg-inventory-screen"}""", expectError: false, cts.Token);
            check(MathF.Abs(FindNodeRectX(layoutAfter, "CurrencyBar") - currencyXBefore) < 0.01f &&
                  MathF.Abs(FindNodeRectX(layoutAfter, "EquipmentPanel") - equipXBefore) < 0.01f,
                "M9-2: protected CurrencyBar and EquipmentPanel layout untouched after AI commit");

            // 4. M9-3 Human handoff tweaks AI's rarity badge (r4).
            UiCommitReceipt humanTweak = server.RunExclusive(s => s.Commit(new UiCommitRequest("rpg-inventory-screen", 3, "m9-human-tweak", new[]
            {
                new UiOperation { Op = UiOpKind.SetProperty, Target = rarityNodeId, Property = "fontSize", Value = UiPropValue.FromDouble(15) },
            }, UiActorKind.Human, "Human tweaks AI rarity fontSize")));
            check(humanTweak.Ok && humanTweak.Revision == 4, "M9-3: human handoff tweaked AI-created rarity badge (r4)");

            // 5. M9-3 Second AI pass adapts detailDescription for narrow screen (r5).
            const string ai2Ops = """[{"op":"setProp","target":"detailDescription","property":"size","value":[260,120]}]""";
            JsonElement ai2Res = await CallJson(client, "ui.commit", $$$"""{"document":"rpg-inventory-screen","expectedRevision":4,"requestId":"m9-ai-2","operations":{{{ai2Ops}}}}""", expectError: false, cts.Token);
            check(ai2Res.GetProperty("ok").GetBoolean() && ai2Res.GetProperty("revision").GetUInt64() == 5, "M9-3: 2nd AI narrow-screen pass committed (r5)");

            // 6. M9-3 Replay expired/stale expectedRevision request -> 0 writes (StaleRevision)!
            JsonElement staleRes = await CallJson(client, "ui.commit", """{"document":"rpg-inventory-screen","expectedRevision":3,"requestId":"m9-stale","operations":[{"op":"setProp","target":"detailDescription","property":"fontSize","value":18}]}""", expectError: true, cts.Token);
            check(!staleRes.GetProperty("ok").GetBoolean() && HasDiag(staleRes, "StaleRevision") && staleRes.GetProperty("revision").GetUInt64() == 5,
                "M9-3: expired expectedRevision replay produced StaleRevision with 0 writes");

            // 7. M9-3 Selectively undo ONLY the 2nd AI commit (targetRevision=5) -> r6; 1st AI work + human tweak survive intact!
            JsonElement undoAi2 = await CallJson(client, "ui.undo", """{"document":"rpg-inventory-screen","expectedRevision":5,"requestId":"m9-undo-ai2","targetRevision":5}""", expectError: false, cts.Token);
            check(undoAi2.GetProperty("ok").GetBoolean() && undoAi2.GetProperty("revision").GetUInt64() == 6,
                "M9-3: selectively undid ONLY 2nd AI commit via forward revision (r6)");

            // Save & reopen cleanly; verify 1st AI nodes + human tweak preserved, 2nd AI size reverted, and component/instance still editable!
            JsonElement saved = await CallJson(client, "ui.save", """{"document":"rpg-inventory-screen"}""", expectError: false, cts.Token);
            check(saved.GetProperty("ok").GetBoolean(), "M9-3: handoff InventoryScreen saved atomically");

            UiDocument reopened = UiDocumentCodec.Parse(File.ReadAllText(docPath, Encoding.UTF8)).Document!;
            UiNode? rarityAfter = reopened.Root.FindNode(rarityNodeId);
            UiNode? compareAfter = reopened.Root.FindNode(compareNodeId);
            UiNode? descAfter = reopened.Root.FindNode("detailDescription");
            check(rarityAfter is not null && Math.Abs(rarityAfter.Props["fontSize"].AsDouble() - 15.0) < 1e-4 &&
                  compareAfter is not null && compareAfter.Bindings["text"] == "detail.compare" &&
                  descAfter is not null && Math.Abs(descAfter.Props["size"].AsVec2()[0] - 284.0) < 1e-4,
                "M9-3: 1st AI extension & human tweak preserved while 2nd AI narrow-screen size cleanly reverted");

            // Verify reopened document remains cleanly editable on both component instance & detail panel!
            var reopenSession = new UiAuthoringSession();
            reopenSession.AttachProjectCatalog(cat!);
            var (reopenDoc, reopenRev, reopenDiags) = reopenSession.OpenFile(docPath);
            check(reopenDoc is not null && reopenDiags.Count == 0, "M9-3: reopened handoff screen opens with 0 diagnostics");
            UiCommitReceipt postReopenEdit = reopenSession.Commit(new UiCommitRequest("rpg-inventory-screen", reopenRev, "m9-post-reopen", new[]
            {
                new UiOperation { Op = UiOpKind.SetProperty, Target = "equipWeaponSlot", Property = "slotLabel", Value = UiPropValue.FromString("Main Weapon") },
            }, UiActorKind.Human, "Edit component instance after reopen"));
            check(postReopenEdit.Ok, "M9-3: component instance remains editable after save/reopen");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    // Spec 0268 (UI-M10.2): real stdio MCP closed 9-tool tier, task-scoped ui.describe payload reduction, narrow-screen repair, failureHandoff & idempotent dedup.
    private static async Task TestM10ScopedContextAndRepairHandoff(string hostDll, string repoRoot, Action<bool, string> check)
    {
        string srcUiDir = Path.Combine(repoRoot, "examples", "csharp", "RpgInventory", "assets", "ui");
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_mcp_m10_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tmpDir, "components"));
        Directory.CreateDirectory(Path.Combine(tmpDir, "themes"));
        Directory.CreateDirectory(Path.Combine(tmpDir, "fonts"));
        try
        {
            foreach (string f in Directory.GetFiles(srcUiDir, "*.json"))
                File.Copy(f, Path.Combine(tmpDir, Path.GetFileName(f)));
            foreach (string sub in new[] { "components", "themes", "fonts" })
                foreach (string f in Directory.GetFiles(Path.Combine(srcUiDir, sub)))
                    File.Copy(f, Path.Combine(tmpDir, sub, Path.GetFileName(f)));

            var (cat, _) = UiProjectCatalog.LoadFromDirectory(tmpDir);
            var policy = new UiSessionPolicy(
                AllowAiDraftWrites: true,
                AllowAiDiskSave: false,
                AiScopeCeiling: new UiEditScope(AllowedNodeIds: new HashSet<string>(StringComparer.Ordinal) { "ItemDetailPanel" }));
            var session = new UiAuthoringSession(policy: policy);
            session.AttachProjectCatalog(cat!);
            string docPath = Path.Combine(tmpDir, "inventory_screen.ui.json");
            var (doc, rev, _) = session.OpenFile(docPath);
            check(doc is not null && rev == 1, "M10.2 MCP: official InventoryScreen loaded");

            UiCommitReceipt lk = session.Commit(new UiCommitRequest(doc!.Id, rev, "m10-mcp-locks", new[]
            {
                new UiOperation { Op = UiOpKind.SetLock, Target = "CurrencyBar", LockScope = UiLockScope.Subtree, Locked = true },
                new UiOperation { Op = UiOpKind.SetLock, Target = "EquipmentPanel", LockScope = UiLockScope.Subtree, Locked = true },
            }, UiActorKind.Human));
            check(lk.Ok && lk.Revision == 2, "M10.2 MCP: CurrencyBar & EquipmentPanel locked");

            using var server = new UiAuthoringServer(session, projectRoot: tmpDir);
            string sessionFile = Path.Combine(tmpDir, "ui-session.json");
            File.WriteAllText(sessionFile, JsonSerializer.Serialize(new
            {
                protocol = server.Discovery.Protocol,
                port = server.Discovery.Port,
                token = server.Discovery.Token,
                pid = server.Discovery.Pid,
                projectRoot = server.Discovery.ProjectRoot,
            }));

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "atlantis-ui-mcp-m10-test",
                Command = "dotnet",
                Arguments = [hostDll, "--ui-session", sessionFile],
            }), cancellationToken: cts.Token);

            var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
            check(tools.Count == 9, "M10.2 MCP: closed 9-tool ui.* MCP tier strictly preserved");

            JsonElement fullDesc = await CallJson(client, "ui.describe", "{}", expectError: false, cts.Token);
            JsonElement scopedDesc = await CallJson(client, "ui.describe",
                """{"document":"rpg-inventory-screen","focusNodes":["ItemDetailPanel"],"taskGoal":"retheme_narrow"}""",
                expectError: false, cts.Token);
            int fullLen = fullDesc.GetRawText().Length;
            int scopedLen = scopedDesc.GetRawText().Length;
            check(scopedDesc.GetProperty("scoped").GetBoolean() && scopedLen < fullLen &&
                  scopedDesc.GetProperty("taskContext").GetProperty("layout").GetArrayLength() == 4,
                $"M10.2 MCP: scoped ui.describe shrinks payload ({scopedLen} < {fullLen}) with 4 responsive viewports");

            // Scoped narrow-screen repair on ItemDetailPanel + duplicate requestId 0-write dedup.
            const string repairArgs = """{"document":"rpg-inventory-screen","expectedRevision":2,"requestId":"m10-mcp-rep","autoCommit":true,"operations":[{"op":"setProp","target":"ItemDetailPanel","property":"borderColor","value":[0.3,0.75,0.98,1]},{"op":"setProp","target":"detailActionBtn","property":"size","value":[360,42]}],"viewports":[{"name":"800x600","width":800,"height":600},{"name":"1280x720","width":1280,"height":720}]}""";
            JsonElement rep1 = await CallJson(client, "ui.validate_and_repair", repairArgs, expectError: false, cts.Token);
            check(rep1.GetProperty("ok").GetBoolean() && rep1.GetProperty("committed").GetBoolean() && rep1.GetProperty("revision").GetUInt64() == 3,
                "M10.2 MCP: narrow-screen ItemDetailPanel repair succeeded and committed (r3)");
            JsonElement repDup = await CallJson(client, "ui.validate_and_repair", repairArgs, expectError: false, cts.Token);
            check(repDup.GetProperty("replayedFromCache").GetBoolean() && repDup.GetProperty("revision").GetUInt64() == 3,
                "M10.2 MCP: repeated requestId replayed from cache with 0 duplicate writes");

            // Locked CurrencyBar repair fails with structured failureHandoff & 0 writes.
            JsonElement badRep = await CallJson(client, "ui.validate_and_repair",
                """{"document":"rpg-inventory-screen","expectedRevision":3,"requestId":"m10-mcp-bad","autoCommit":true,"operations":[{"op":"setProp","target":"goldLabel","property":"fontSize","value":26}]}""",
                expectError: true, cts.Token);
            check(!badRep.GetProperty("ok").GetBoolean() && badRep.GetProperty("revision").GetUInt64() == 3 &&
                  badRep.GetProperty("failureHandoff").GetProperty("draftPreserved").GetBoolean() &&
                  badRep.GetProperty("failureHandoff").GetProperty("failureStage").GetString() == "LockOrScope",
                "M10.2 MCP: failed repair returns localized failureHandoff with draftPreserved=true and 0 writes");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    // Spec 0269 (M10-R Batch A): real stdio MCP check for AuthorizedDocumentPath, DocumentSaved event, and shared requiredBindingCandidates.
    private static async Task TestM10RBatchAAuthSaveAndCandidates(string hostDll, string repoRoot, Action<bool, string> check)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "atlantis_mcp_m10r_a_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string srcUiDir = Path.Combine(repoRoot, "examples", "csharp", "TimedRacing", "assets", "ui");
            static void CopyTree(string src, string dst)
            {
                Directory.CreateDirectory(dst);
                foreach (string f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
                foreach (string d in Directory.GetDirectories(src)) CopyTree(d, Path.Combine(dst, Path.GetFileName(d)));
            }
            CopyTree(srcUiDir, tmpDir);
            string hudPath = Path.Combine(tmpDir, "race_hud.ui.json");
            string copyPath = Path.Combine(tmpDir, "race_hud_copy.ui.json");
            File.Copy(hudPath, copyPath, overwrite: true);

            var (cat, _) = UiProjectCatalog.LoadFromDirectory(tmpDir);
            var session = new UiAuthoringSession { ProjectRoot = tmpDir };
            session.AttachProjectCatalog(cat!);
            var (doc, rev, _) = session.OpenFile(hudPath);
            check(doc is not null && rev == 1, "M10-R Batch A MCP: opened TimedRacing HUD");
            string hudId = doc!.Id;
            session.Policy = new UiSessionPolicy(
                AllowAiDraftWrites: true,
                AllowAiDiskSave: true,
                AiScopeCeiling: new UiEditScope(AllowedNodeIds: new HashSet<string>(StringComparer.Ordinal) { "race/timer" }),
                AuthorizedProjectRoot: tmpDir,
                AuthorizedDocumentId: hudId,
                AuthorizedDocumentPath: hudPath);

            ulong savedRev = 0;
            string? savedDoc = null;
            using var server = new UiAuthoringServer(session, tmpDir);
            server.DocumentSaved += (d, r, _, _) => { savedDoc = d; savedRev = r; };
            string sessionFile = Path.Combine(tmpDir, "ui-session.json");
            File.WriteAllText(sessionFile, JsonSerializer.Serialize(new
            {
                protocol = server.Discovery.Protocol,
                port = server.Discovery.Port,
                token = server.Discovery.Token,
                pid = server.Discovery.Pid,
                projectRoot = server.Discovery.ProjectRoot,
            }));

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "atlantis-ui-mcp-m10r-a",
                Command = "dotnet",
                Arguments = [hostDll, "--ui-session", sessionFile],
            }), cancellationToken: cts.Token);

            var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
            check(tools.Count == 9, "M10-R Batch A MCP: closed 9-tool ui.* tier preserved");

            // ui.describe exposes shared requiredBindingCandidates (requiresExplicitChoice=true for Counter@1.0.0) & authorizedDocumentPath!
            JsonElement desc = await CallJson(client, "ui.describe", "{}", expectError: false, cts.Token);
            JsonElement counterCands = desc.GetProperty("componentDetails").GetProperty("Counter@1.0.0").GetProperty("requiredBindingCandidates").GetProperty("value");
            check(counterCands.GetProperty("requiresExplicitChoice").GetBoolean() &&
                  counterCands.GetProperty("compatiblePorts").GetArrayLength() > 1 &&
                  desc.GetProperty("policy").GetProperty("authorizedDocumentPath").GetString() == hudPath,
                "M10-R Batch A MCP: ui.describe projects requiredBindingCandidates and authorizedDocumentPath");

            // Scoped write to race/timer succeeds and ui.save triggers DocumentSaved callback!
            JsonElement okCommit = await CallJson(client, "ui.commit",
                $$"""{"document":"{{hudId}}","expectedRevision":1,"requestId":"m10ra-timer","operations":[{"op":"setProp","target":"race","partId":"timer","property":"inset","value":[540,24]}]}""",
                expectError: false, cts.Token);
            check(okCommit.GetProperty("ok").GetBoolean() && okCommit.GetProperty("revision").GetUInt64() == 2,
                "M10-R Batch A MCP: scoped part write to race/timer succeeds at r2");

            JsonElement saveRes = await CallJson(client, "ui.save", $$"""{"document":"{{hudId}}"}""", expectError: false, cts.Token);
            check(saveRes.GetProperty("ok").GetBoolean() && savedDoc == hudId && savedRev == 2,
                "M10-R Batch A MCP: ui.save succeeds and fires DocumentSaved(r2)");

            // Same-ID file opened at copyPath must fail AI write & save with AuthorizationRequired!
            server.RunExclusive(s => s.OpenFile(copyPath));
            JsonElement copyDeny = await CallJson(client, "ui.commit",
                $$"""{"document":"{{hudId}}","expectedRevision":1,"requestId":"m10ra-copy","operations":[{"op":"setProp","target":"race","partId":"timer","property":"inset","value":[500,24]}]}""",
                expectError: true, cts.Token);
            check(!copyDeny.GetProperty("ok").GetBoolean() && HasDiag(copyDeny, "AuthorizationRequired"),
                "M10-R Batch A MCP: same-ID copy at different path rejected with AuthorizationRequired");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    // Spec 0275 / ADR 0312 (Batch C): P1-08 component part describe over real stdio MCP & P1-09 preview_diff stageForReview (9-tool tier unchanged).
    private static async Task TestM10RBatchCPartDescribeAndReviewStaging(string hostDll, string repoRoot, Action<bool, string> check)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_ui_mcp_m10rc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string rpgUiDir = Path.Combine(repoRoot, "examples", "csharp", "RpgInventory", "assets", "ui");
            var (cat, _) = UiProjectCatalog.LoadFromDirectory(rpgUiDir);
            var partScope = new UiEditScope(AllowedNodeIds: new HashSet<string>(StringComparer.Ordinal) { "equipWeaponSlot/title" });
            var session = new UiAuthoringSession(policy: new UiSessionPolicy(AllowAiDraftWrites: false, AllowSharedTemplateWrites: false, AiScopeCeiling: partScope));
            session.AttachProjectCatalog(cat!);
            var (doc, rev, _) = session.OpenJson(File.ReadAllText(Path.Combine(rpgUiDir, "inventory_screen.ui.json"), Encoding.UTF8));
            string docId = doc!.Id;

            var reviewQueue = new UiReviewHandoffQueue();
            int stagedNotified = 0;
            using var server = new UiAuthoringServer(session, rpgUiDir, reviewQueue: reviewQueue)
            {
                EditorContextProvider = () => (docId, "equipWeaponSlot/title"),
            };
            server.ReviewProposalStaged += _ => stagedNotified++;
            string sessionFile = Path.Combine(tmpDir, "ui-session.json");
            File.WriteAllText(sessionFile, JsonSerializer.Serialize(new
            {
                protocol = server.Discovery.Protocol,
                port = server.Discovery.Port,
                token = server.Discovery.Token,
                pid = server.Discovery.Pid,
                projectRoot = server.Discovery.ProjectRoot,
            }));

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "atlantis-ui-mcp-m10r-c",
                Command = "dotnet",
                Arguments = [hostDll, "--ui-session", sessionFile],
            }), cancellationToken: cts.Token);

            // Closed 9-tool ui.* MCP tier strictly preserved.
            var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
            check(tools.Count == 9 && tools.Select(static t => t.Name).OrderBy(static n => n, StringComparer.Ordinal).SequenceEqual(ExpectedUiTools),
                "M10-R Batch C MCP: closed 9-tool ui.* tier strictly preserved");

            // P1-08: implicit active part selection == explicit focusNodes=["equipWeaponSlot/title"] with real part layout rects.
            JsonElement implDesc = await CallJson(client, "ui.describe", $$"""{"document":"{{docId}}","taskGoal":"responsive"}""", expectError: false, cts.Token);
            JsonElement explDesc = await CallJson(client, "ui.describe", $$"""{"document":"{{docId}}","taskGoal":"responsive","focusNodes":["equipWeaponSlot/title"]}""", expectError: false, cts.Token);
            check(implDesc.GetRawText() == explDesc.GetRawText(),
                "M10-R Batch C MCP(P1-08): implicit active part selection matches explicit focusNodes byte-for-byte");
            JsonElement partNode = explDesc.GetProperty("taskContext").GetProperty("nodes")[0];
            check(partNode.GetProperty("isComponentPart").GetBoolean() &&
                  partNode.GetProperty("parentInstanceId").GetString() == "equipWeaponSlot" &&
                  partNode.GetProperty("component").GetString() == "ItemSlot@1.0.0" &&
                  partNode.GetProperty("allowedByCeiling").GetBoolean() &&
                  !partNode.GetProperty("parentAllowedByCeiling").GetBoolean() &&
                  explDesc.GetProperty("taskContext").GetProperty("layout").GetArrayLength() == 4,
                "M10-R Batch C MCP(P1-08): part describe emits parent, component, non-elevated auth, and 4 viewport rects");

            // P1-08: invalid focusNodes fails cleanly with IsError=true + NodeNotFound.
            JsonElement badFocus = await CallJson(client, "ui.describe", $$"""{"document":"{{docId}}","focusNodes":["equipWeaponSlot/invalidPart"]}""", expectError: true, cts.Token);
            check(!badFocus.GetProperty("ok").GetBoolean() && HasDiag(badFocus, "NodeNotFound"),
                "M10-R Batch C MCP(P1-08): invalid explicit focusNodes returns ok=false with NodeNotFound");

            // P1-09: plain ui.preview_diff stages 0 proposals; stageForReview=true writes 0 revisions & stages into shared ReviewQueue!
            JsonElement plainPvw = await CallJson(client, "ui.preview_diff",
                $$"""{"document":"{{docId}}","expectedRevision":{{rev}},"operations":[{"op":"setProp","target":"equipWeaponSlot","partId":"title","property":"fontSize","value":16}]}""",
                expectError: false, cts.Token);
            check(plainPvw.GetProperty("ok").GetBoolean() && reviewQueue.Proposals.Count == 0 && stagedNotified == 0,
                "M10-R Batch C MCP(P1-09): plain ui.preview_diff stages 0 proposals");

            JsonElement stagedPvw = await CallJson(client, "ui.preview_diff",
                $$"""{"document":"{{docId}}","expectedRevision":{{rev}},"stageForReview":true,"groupId":"mcp-part-polish","summary":"Bump title size","operations":[{"op":"setProp","target":"equipWeaponSlot","partId":"title","property":"fontSize","value":16}]}""",
                expectError: false, cts.Token);
            string stagedId = stagedPvw.GetProperty("stagedProposal").GetProperty("proposalId").GetString()!;
            check(stagedPvw.GetProperty("ok").GetBoolean() &&
                  reviewQueue.Proposals.Count == 1 &&
                  stagedNotified == 1 &&
                  server.RunExclusive(s => s.TryRead(docId, out _, out ulong rNow, out _) ? rNow : 0UL) == rev,
                "M10-R Batch C MCP(P1-09): ui.preview_diff(stageForReview=true) writes 0 revisions and live-stages proposal");

            // Human accepts staged proposal cleanly via shared ReviewQueue!
            UiCommitReceipt acc = server.RunExclusive(s => reviewQueue.Accept(s, stagedId, humanApproved: true));
            check(acc.Ok && acc.Revision == rev + 1, "M10-R Batch C MCP(P1-09): human Accept commits MCP-staged proposal cleanly");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private static float FindNodeRectX(JsonElement layoutResp, string nodeId)
    {
        foreach (JsonElement vp in layoutResp.GetProperty("viewports").EnumerateArray())
            foreach (JsonElement n in vp.GetProperty("nodes").EnumerateArray())
                if (n.GetProperty("id").GetString() == nodeId)
                    return n.GetProperty("screenRect")[0].GetSingle();
        throw new InvalidOperationException($"Node '{nodeId}' not found in query_layout response.");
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
