using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Experiment.Authoring;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Atlantis.Mcp.Tests;

// Spec 0331 R5/R7 (EX-08) + Spec 0347 R5 + Spec 0351 R3 + Spec 0353 R4: real stdio MCP client tests proving exact 12-tool surface and CLI parity.
internal static class ExperimentMcpTests
{
    private const string Turret0Guid = "32800000-0000-4000-8000-000000000201";
    private const string TurretAnchorGuid = "32800000-0000-4000-8000-000000000105";
    private const string BuoyNorthGuid = "32800000-0000-4000-8000-000000000301";
    private const string UnknownNodeGuid = "32800000-0000-4000-8000-000000000999";

    private static readonly string[] ExpectedTools =
    [
        "experiment.accept",
        "experiment.auto_repair",
        "experiment.describe_scope",
        "experiment.diagnose",
        "experiment.export_web",
        "experiment.import_web_intent",
        "experiment.playtest",
        "experiment.propose_combined",
        "experiment.propose_scene",
        "experiment.propose_wave",
        "experiment.rollback",
        "experiment.status",
    ];

    public static async Task<int> Run(string hostDll, string sampleDir, string cliDll, string oracleDll)
    {
        int passed = 0;
        void Check(bool ok, string msg)
        {
            if (!ok) throw new InvalidOperationException("Experiment MCP check failed: " + msg);
            passed++;
        }

        string wsDir = Path.Combine(Path.GetTempPath(), $"atlantis_ex_mcp_{Guid.NewGuid():N}");
        try
        {
            var init = ExperimentWorkspace.Init(sampleDir, wsDir);
            Check(init.Ok && init.Data!.Active.ActiveVersion == 1, "Workspace init succeeds at v1");

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Atlantis Experiment MCP",
                Command = "dotnet",
                Arguments = [hostDll, "--experiment-workspace", wsDir],
            }), cancellationToken: cts.Token);

            // 1. Exact closed 12-tool experiment.* list; never exposes human-edit or protection writes.
            var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
            string[] names = tools.Select(static t => t.Name).Order().ToArray();
            Check(names.SequenceEqual(ExpectedTools.Order()),
                $"tools/list exposes exact 12 experiment.* tools, got [{string.Join(", ", names)}]");
            Check(!names.Any(static n => n.Contains("human", StringComparison.OrdinalIgnoreCase) || n.Contains("protection", StringComparison.OrdinalIgnoreCase)),
                "human-edit and protection writes never exposed to MCP");

            // 2. status + describe_scope match CLI.
            JsonElement st = await CallJson(client, "experiment.status", "{}", cts.Token);
            Check(st.GetProperty("ok").GetBoolean() && st.GetProperty("data").GetProperty("active").GetProperty("activeVersion").GetInt32() == 1,
                "experiment.status reports activeVersion=1");

            JsonElement desc = await CallJson(client, "experiment.describe_scope", "{}", cts.Token);
            Check(desc.GetProperty("ok").GetBoolean() && desc.GetProperty("data").GetProperty("editableWaveId").GetString() == "wave_3",
                "experiment.describe_scope reports wave_3 editable scope");

            // 3. Refusal parity against CLI on locked turret, ancestor, unknown node, and protected prefix spawn.
            string turretPatch = $$$"""{"baseVersion":1,"edits":[{"entityGuid":"{{{Turret0Guid}}}","position":[0.0,0.8,-6.0]}]}""";
            JsonElement mcpTurret = await CallJson(client, "experiment.propose_scene", turretPatch, cts.Token, expectToolError: true);
            string cliTurretCode = RunCliErrorCode(cliDll, "propose-scene", wsDir, turretPatch);
            Check(mcpTurret.GetProperty("code").GetString() == "EX_LOCKED_ENTITY" && cliTurretCode == "EX_LOCKED_ENTITY",
                $"Locked turret error parity: mcp={mcpTurret.GetProperty("code").GetString()} cli={cliTurretCode}");

            string ancPatch = $$$"""{"baseVersion":1,"edits":[{"entityGuid":"{{{TurretAnchorGuid}}}","position":[-9.5,0.0,0.0]}]}""";
            JsonElement mcpAnc = await CallJson(client, "experiment.propose_scene", ancPatch, cts.Token, expectToolError: true);
            string cliAncCode = RunCliErrorCode(cliDll, "propose-scene", wsDir, ancPatch);
            Check(mcpAnc.GetProperty("code").GetString() == "EX_LOCKED_ANCESTOR" && cliAncCode == "EX_LOCKED_ANCESTOR",
                $"Locked ancestor error parity: mcp={mcpAnc.GetProperty("code").GetString()} cli={cliAncCode}");

            string unkPatch = $$$"""{"baseVersion":1,"edits":[{"entityGuid":"{{{UnknownNodeGuid}}}","position":[1.0,0.0,0.0]}]}""";
            JsonElement mcpUnk = await CallJson(client, "experiment.propose_scene", unkPatch, cts.Token, expectToolError: true);
            Check(mcpUnk.GetProperty("code").GetString() == "EX_UNKNOWN_ENTITY", "Unknown node rejected with EX_UNKNOWN_ENTITY");

            string prefPatch = """{"baseVersion":1,"waveId":"wave_3","moves":[{"spawnId":"w3_p01","atTick":2500}]}""";
            JsonElement mcpPref = await CallJson(client, "experiment.propose_wave", prefPatch, cts.Token, expectToolError: true);
            string cliPrefCode = RunCliErrorCode(cliDll, "propose-wave", wsDir, prefPatch);
            Check(mcpPref.GetProperty("code").GetString() == "EX_SPAWN_PROTECTED" && cliPrefCode == "EX_SPAWN_PROTECTED",
                $"Protected prefix error parity: mcp={mcpPref.GetProperty("code").GetString()} cli={cliPrefCode}");

            // 4. Valid propose_combined -> unverified accept blocked -> oracle verify -> accept -> idempotent retry -> clean rollback.
            string combArgs = $$$"""
            {
              "baseVersion": 1,
              "wavePatch": {
                "waveId": "wave_3",
                "moves": [
                  { "spawnId": "w3_w01", "atTick": 2460, "groupId": "w3_burst_1" },
                  { "spawnId": "w3_w02", "atTick": 2460, "groupId": "w3_burst_1" },
                  { "spawnId": "w3_w03", "atTick": 2460, "groupId": "w3_burst_1" },
                  { "spawnId": "w3_w04", "atTick": 2460, "groupId": "w3_burst_1" },
                  { "spawnId": "w3_w05", "atTick": 2460, "groupId": "w3_burst_1" },
                  { "spawnId": "w3_w06", "atTick": 2460, "groupId": "w3_burst_1" },
                  { "spawnId": "w3_w07", "atTick": 3060, "groupId": "w3_burst_2" },
                  { "spawnId": "w3_w08", "atTick": 3060, "groupId": "w3_burst_2" },
                  { "spawnId": "w3_w09", "atTick": 3060, "groupId": "w3_burst_2" },
                  { "spawnId": "w3_w10", "atTick": 3060, "groupId": "w3_burst_2" },
                  { "spawnId": "w3_w11", "atTick": 3060, "groupId": "w3_burst_2" },
                  { "spawnId": "w3_w12", "atTick": 3060, "groupId": "w3_burst_2" }
                ]
              },
              "scenePatch": {
                "edits": [{ "entityGuid": "{{{BuoyNorthGuid}}}", "position": [3.5, 0.4, -2.5] }]
              }
            }
            """;
            JsonElement prop = await CallJson(client, "experiment.propose_combined", combArgs, cts.Token);
            Check(prop.GetProperty("ok").GetBoolean(), "experiment.propose_combined succeeds");
            string candId = prop.GetProperty("data").GetProperty("candidateId").GetString()!;

            JsonElement accUnver = await CallJson(client, "experiment.accept",
                $$$"""{"candidateId":"{{{candId}}}","expectedVersion":1,"requestKey":"mcp-unver"}""", cts.Token, expectToolError: true);
            Check(accUnver.GetProperty("code").GetString() == "EX_UNVERIFIED_OR_TAMPERED", "Unverified accept rejected over MCP");

            var ws = new ExperimentWorkspace(wsDir);
            var ver = ws.VerifyCandidateWithOracle(candId, oracleDll);
            Check(ver.Ok && ver.Data!.Verdict == "PASS", $"TidefrontOracle verified MCP candidate: {ver.Data?.Detail}");

            JsonElement acc = await CallJson(client, "experiment.accept",
                $$$"""{"candidateId":"{{{candId}}}","expectedVersion":1,"requestKey":"mcp-acc-v2"}""", cts.Token);
            Check(acc.GetProperty("ok").GetBoolean() && acc.GetProperty("data").GetProperty("activeVersion").GetInt32() == 2,
                "experiment.accept commits v2");
            string receiptId = acc.GetProperty("data").GetProperty("receiptId").GetString()!;

            JsonElement accRetry = await CallJson(client, "experiment.accept",
                $$$"""{"candidateId":"{{{candId}}}","expectedVersion":1,"requestKey":"mcp-acc-v2"}""", cts.Token);
            Check(accRetry.GetProperty("ok").GetBoolean() && accRetry.GetProperty("data").GetProperty("receiptId").GetString() == receiptId,
                "experiment.accept idempotent replay returns identical receipt");

            JsonElement rb = await CallJson(client, "experiment.rollback",
                """{"targetVersion":1,"expectedVersion":2,"requestKey":"mcp-rb-v3"}""", cts.Token);
            Check(rb.GetProperty("ok").GetBoolean() && rb.GetProperty("data").GetProperty("activeVersion").GetInt32() == 3,
                "experiment.rollback commits monotonic v3");

            // 5. Trusted owner human-edit on v3 -> v4 blocks MCP rollback to v1 with EX_ROLLBACK_CONFLICT.
            var hum = ws.ApplyHumanEdit(3, "owner-turret-v4",
                sceneEdits: new ScenePatchRequest(3, new[] { new SceneEntityEdit(Turret0Guid, Position: new[] { 0.0f, 0.8f, -6.25f }) }));
            Check(hum.Ok && hum.Data!.ActiveVersion == 4, "Owner human-edit commits v4");

            JsonElement rbConflict = await CallJson(client, "experiment.rollback",
                """{"targetVersion":1,"expectedVersion":4,"requestKey":"mcp-rb-conflict"}""", cts.Token, expectToolError: true);
            Check(rbConflict.GetProperty("code").GetString() == "EX_ROLLBACK_CONFLICT",
                "experiment.rollback refuses EX_ROLLBACK_CONFLICT across human edit");

            // 6. Spec 0347 R5: experiment.export_web (valid + protected path guard) and propose-only experiment.import_web_intent.
            string exportOut = Path.Combine(Path.GetTempPath(), $"atlantis_mcp_web_{Guid.NewGuid():N}");
            try
            {
                string badOut = Path.Combine(wsDir, "versions", "v4_bad");
                JsonElement badExp = await CallJson(client, "experiment.export_web",
                    JsonSerializer.Serialize(new { outDir = badOut }), cts.Token, expectToolError: true);
                Check(badExp.GetProperty("code").GetString() == "EX_PROTECTED_OUTPUT_PATH",
                    "experiment.export_web refuses workspace-internal output path");

                JsonElement okExp = await CallJson(client, "experiment.export_web",
                    JsonSerializer.Serialize(new { outDir = exportOut }), cts.Token);
                Check(okExp.GetProperty("ok").GetBoolean() && okExp.GetProperty("data").GetProperty("nodeCount").GetInt32() == 16,
                    "experiment.export_web exports deterministic 16-node glTF bundle");
                string objMapPath = okExp.GetProperty("data").GetProperty("objectMapPath").GetString()!;
                using JsonDocument omDoc = JsonDocument.Parse(File.ReadAllText(objMapPath));
                JsonElement prov = omDoc.RootElement.GetProperty("provenance");
                string baseDigest = prov.GetProperty("contentDigest").GetString()!;
                string sceneSha = prov.GetProperty("sceneSha256").GetString()!;
                string protSha = prov.GetProperty("protectionSha256").GetString()!;

                // Valid intent imports as isolated PENDING candidate without advancing active v4.
                string validIntentArgs = JsonSerializer.Serialize(new
                {
                    schema = "atlantis.web_intent/1",
                    baseVersion = 4,
                    baseDigest,
                    sceneSha256 = sceneSha,
                    protectionSha256 = protSha,
                    actor = "browser_review",
                    selectedEntityGuids = new[] { BuoyNorthGuid },
                    edits = new[] { new { entityGuid = BuoyNorthGuid, position = new[] { 4.2f, 0.4f, -2.1f } } },
                    notes = "MCP browser review intent",
                });
                JsonElement impOk = await CallJson(client, "experiment.import_web_intent", validIntentArgs, cts.Token);
                Check(impOk.GetProperty("ok").GetBoolean()
                    && impOk.GetProperty("data").GetProperty("verificationStatus").GetString() == "PENDING",
                    "experiment.import_web_intent proposes isolated PENDING candidate");

                JsonElement stAfter = await CallJson(client, "experiment.status", "{}", cts.Token);
                Check(stAfter.GetProperty("data").GetProperty("active").GetProperty("activeVersion").GetInt32() == 4,
                    "experiment.import_web_intent is strictly propose-only (activeVersion remains 4)");

                // Stale baseVersion rejected with EX_STALE_BASE_VERSION.
                string staleIntentArgs = JsonSerializer.Serialize(new
                {
                    schema = "atlantis.web_intent/1",
                    baseVersion = 3,
                    baseDigest,
                    sceneSha256 = sceneSha,
                    protectionSha256 = protSha,
                    edits = new[] { new { entityGuid = BuoyNorthGuid, position = new[] { 4.2f, 0.4f, -2.1f } } },
                });
                JsonElement impStale = await CallJson(client, "experiment.import_web_intent", staleIntentArgs, cts.Token, expectToolError: true);
                Check(impStale.GetProperty("code").GetString() == "EX_STALE_BASE_VERSION",
                    "experiment.import_web_intent rejects stale baseVersion");

                // Locked entity edit rejected with EX_LOCKED_ENTITY.
                string lockedIntentArgs = JsonSerializer.Serialize(new
                {
                    schema = "atlantis.web_intent/1",
                    baseVersion = 4,
                    baseDigest,
                    sceneSha256 = sceneSha,
                    protectionSha256 = protSha,
                    edits = new[] { new { entityGuid = Turret0Guid, position = new[] { 1.0f, 0.8f, -6.0f } } },
                });
                JsonElement impLocked = await CallJson(client, "experiment.import_web_intent", lockedIntentArgs, cts.Token, expectToolError: true);
                Check(impLocked.GetProperty("code").GetString() == "EX_LOCKED_ENTITY",
                    "experiment.import_web_intent rejects locked entity");
            }
            finally
            {
                try { if (Directory.Exists(exportOut)) Directory.Delete(exportOut, recursive: true); } catch { }
            }

            // 7. Spec 0351 R3: read-only experiment.diagnose returns schedule occupancy + rebaseDiff since v3 human edit.
            JsonElement diagRes = await CallJson(client, "experiment.diagnose", """{"sinceVersion":3}""", cts.Token);
            Check(diagRes.GetProperty("ok").GetBoolean()
                && diagRes.GetProperty("data").GetProperty("activeVersion").GetInt32() == 4
                && diagRes.GetProperty("data").GetProperty("scheduleAnalysis").GetProperty("groupId").GetString() == "wave_3"
                && diagRes.GetProperty("data").GetProperty("rebaseDiff").GetProperty("changedEntities").GetArrayLength() == 1,
                "experiment.diagnose reports schedule analysis and v3->v4 human edit rebaseDiff");

            // 8. Spec 0353 R4: experiment.playtest localizes anomalies and propose-only experiment.auto_repair creates passing PENDING candidate without advancing v4.
            string badWaveArgs = """
            {
              "baseVersion": 4,
              "waveId": "wave_3",
              "moves": [
                { "spawnId": "w3_w01", "atTick": 2460, "groupId": "mcp_jam_1" },
                { "spawnId": "w3_w02", "atTick": 2460, "groupId": "mcp_jam_1" },
                { "spawnId": "w3_w03", "atTick": 2460, "groupId": "mcp_jam_1" },
                { "spawnId": "w3_w04", "atTick": 2460, "groupId": "mcp_jam_1" },
                { "spawnId": "w3_w05", "atTick": 2460, "groupId": "mcp_jam_1" },
                { "spawnId": "w3_w06", "atTick": 2460, "groupId": "mcp_jam_1" },
                { "spawnId": "w3_w07", "atTick": 2520, "groupId": "mcp_jam_2" },
                { "spawnId": "w3_w08", "atTick": 2520, "groupId": "mcp_jam_2" },
                { "spawnId": "w3_w09", "atTick": 2520, "groupId": "mcp_jam_2" },
                { "spawnId": "w3_w10", "atTick": 2520, "groupId": "mcp_jam_2" },
                { "spawnId": "w3_w11", "atTick": 2520, "groupId": "mcp_jam_2" },
                { "spawnId": "w3_w12", "atTick": 2520, "groupId": "mcp_jam_2" }
              ]
            }
            """;
            JsonElement badProp = await CallJson(client, "experiment.propose_wave", badWaveArgs, cts.Token);
            Check(badProp.GetProperty("ok").GetBoolean(), "Broken v4 wave candidate proposed over MCP");
            string badCandId = badProp.GetProperty("data").GetProperty("candidateId").GetString()!;

            JsonElement ptFail = await CallJson(client, "experiment.playtest",
                $$$"""{"candidateId":"{{{badCandId}}}"}""", cts.Token);
            Check(ptFail.GetProperty("ok").GetBoolean()
                && ptFail.GetProperty("data").GetProperty("verdict").GetString() == "FAIL"
                && ptFail.GetProperty("data").GetProperty("triageStatus").GetString() == "NEEDS_REPAIR"
                && ptFail.GetProperty("data").GetProperty("anomalies").GetArrayLength() >= 2,
                "experiment.playtest localizes jammed schedule anomalies as FAIL/NEEDS_REPAIR");

            JsonElement repRes = await CallJson(client, "experiment.auto_repair",
                $$$"""{"candidateId":"{{{badCandId}}}"}""", cts.Token);
            Check(repRes.GetProperty("ok").GetBoolean()
                && repRes.GetProperty("data").GetProperty("verificationStatus").GetString() == "PENDING",
                "experiment.auto_repair synthesizes new isolated PENDING candidate");
            string repCandId = repRes.GetProperty("data").GetProperty("candidateId").GetString()!;
            Check(repCandId != badCandId, "experiment.auto_repair leaves source candidate distinct");

            JsonElement ptPass = await CallJson(client, "experiment.playtest",
                $$$"""{"candidateId":"{{{repCandId}}}"}""", cts.Token);
            Check(ptPass.GetProperty("ok").GetBoolean()
                && ptPass.GetProperty("data").GetProperty("verdict").GetString() == "PASS"
                && ptPass.GetProperty("data").GetProperty("triageStatus").GetString() == "READY_FOR_REVIEW",
                "Repaired candidate passes experiment.playtest with PASS/READY_FOR_REVIEW");

            JsonElement stFinal = await CallJson(client, "experiment.status", "{}", cts.Token);
            Check(stFinal.GetProperty("data").GetProperty("active").GetProperty("activeVersion").GetInt32() == 4,
                "experiment.auto_repair is strictly propose-only (activeVersion remains 4)");

            Console.WriteLine($"Experiment MCP (EX-08 + P1-A + P1-C + P2-A): {passed} checks passed, 0 failed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Experiment MCP (EX-08): {passed} checks passed, FAILED: {ex}");
            return 1;
        }
        finally
        {
            try { if (Directory.Exists(wsDir)) Directory.Delete(wsDir, recursive: true); } catch { }
        }
    }

    private static string RunCliErrorCode(string cliDll, string cmd, string wsDir, string patchJson)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(cliDll);
        psi.ArgumentList.Add(cmd);
        psi.ArgumentList.Add("--workspace");
        psi.ArgumentList.Add(wsDir);
        psi.ArgumentList.Add("--patch-json");
        psi.ArgumentList.Add(patchJson);
        psi.ArgumentList.Add("--json");
        using Process p = Process.Start(psi)!;
        string stdout = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        using JsonDocument doc = JsonDocument.Parse(stdout);
        return doc.RootElement.GetProperty("code").GetString()!;
    }

    private static async Task<JsonElement> CallJson(McpClient client, string tool, string argsJson, CancellationToken ct, bool expectToolError = false)
    {
        var args = JsonSerializer.Deserialize<Dictionary<string, object?>>(argsJson)!;
        CallToolResult result = await client.CallToolAsync(tool, args, cancellationToken: ct);
        if ((result.IsError == true) != expectToolError)
            throw new InvalidOperationException($"Tool '{tool}' IsError={result.IsError}, expected={expectToolError}. Payload={(result.Content.FirstOrDefault() as TextContentBlock)?.Text}");
        string text = ((TextContentBlock)result.Content[0]).Text;
        using JsonDocument doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }
}
