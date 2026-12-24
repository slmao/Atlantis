using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Vfx.Authoring;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Atlantis.Mcp.Tests;

// Spec 0278 R5: real stdio MCP client tests covering all 8 closed vfx.* tools (--vfx-dir and --vfx-session loopback).
internal static class VfxMcpTests
{
    private static readonly string[] ExpectedVfxTools =
    [
        "vfx.create", "vfx.describe", "vfx.history", "vfx.preview",
        "vfx.propose", "vfx.review", "vfx.save", "vfx.validate",
    ];

    public static async Task<int> Run(string hostDll)
    {
        int passed = 0;
        void Check(bool ok, string msg)
        {
            if (!ok) throw new InvalidOperationException("VFX MCP check failed: " + msg);
            passed++;
        }

        try
        {
            await TestStandaloneVfxDirMode(hostDll, Check);
            await TestLoopbackSessionCoAuthoring(hostDll, Check);
            Console.WriteLine($"VFX MCP: {passed} checks passed, 0 failed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"VFX MCP: {passed} checks passed, FAILED: {ex}");
            return 1;
        }
    }

    private static async Task TestStandaloneVfxDirMode(string hostDll, Action<bool, string> check)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_vfx_mcp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            VfxEffectDocument sample = VfxEffectDocument.CreateFromTemplate("impact_metal");
            string vfxPath = Path.Combine(tmpDir, "impact_metal.vfx.json");
            File.WriteAllText(vfxPath, sample.Serialize(true), new UTF8Encoding(false));

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Atlantis VFX MCP Dir",
                Command = "dotnet",
                Arguments = [hostDll, "--vfx-dir", tmpDir, "--vfx-allow-writes", "--vfx-allow-save"],
            }), cancellationToken: cts.Token);

            // 1. Exact closed 8-tool vfx.* list (zero leakage into 3D/UI/Anim tools).
            var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
            check(tools.Select(static t => t.Name).Order().SequenceEqual(ExpectedVfxTools.Order()),
                "tools/list exposes exact 8 vfx.* tools");

            // 2. vfx.describe + vfx.validate
            JsonElement desc = await CallJson(client, "vfx.describe", "{}", cts.Token);
            check(desc.GetProperty("ok").GetBoolean() && desc.GetProperty("revision").GetInt32() == 1, "vfx.describe rev=1");

            JsonElement val = await CallJson(client, "vfx.validate", "{}", cts.Token);
            check(val.GetProperty("ok").GetBoolean(), "vfx.validate passes");

            // 3. vfx.propose rejects locked sparks (ScopeDenied)
            JsonElement denied = await CallJson(client, "vfx.propose",
                """{"expectedRevision":1,"requestId":"mcp-bad-lock","ops":[{"op":"set","emitterId":"sparks","field":"count","value":10}]}""",
                cts.Token, expectToolError: true);
            check(!denied.GetProperty("ok").GetBoolean() && denied.GetProperty("errorCode").GetString() == "ScopeDenied",
                "vfx.propose rejects locked sparks with ScopeDenied");

            // 4. vfx.propose stages valid smoke optimization + idempotent replay
            string propArgs = """{"expectedRevision":1,"requestId":"mcp-smoke-opt","summary":"Mobile smoke budget","ops":[{"op":"set","emitterId":"smoke","field":"count","value":12},{"op":"set","emitterId":"smoke","field":"lifeTicks","value":36}],"scope":{"requireSmokeBudgetReduction":true}}""";
            JsonElement staged = await CallJson(client, "vfx.propose", propArgs, cts.Token);
            check(staged.GetProperty("ok").GetBoolean(), "vfx.propose stages smoke 12x36");
            string proposalId = staged.GetProperty("proposal").GetProperty("proposalId").GetString()!;

            // 5. vfx.preview verifies Table 8.1 exact counts and unedited emitter invariance!
            JsonElement prev = await CallJson(client, "vfx.preview", """{"maxTick":72,"includeCandidate":true}""", cts.Token);
            check(prev.GetProperty("ok").GetBoolean() &&
                  prev.GetProperty("flashTrajectoryIdentical").GetBoolean() &&
                  prev.GetProperty("sparksTrajectoryIdentical").GetBoolean(),
                "vfx.preview verifies flash & sparks bit-identical");
            check(prev.GetProperty("draft").GetProperty("cumulativeParticleTicksByEmitter").GetProperty("smoke").GetInt64() == 1296L,
                "vfx.preview draft smokeTicks=1296");
            check(prev.GetProperty("candidate").GetProperty("cumulativeParticleTicksByEmitter").GetProperty("smoke").GetInt64() == 432L,
                "vfx.preview candidate smokeTicks=432");

            // 6. vfx.review accepts proposal -> rev 2, then vfx.history undo -> rev 3, redo -> rev 4, save persists!
            JsonElement acc = await CallJson(client, "vfx.review",
                $$$"""{"proposalId":"{{{proposalId}}}","accept":true}""", cts.Token);
            check(acc.GetProperty("ok").GetBoolean() && acc.GetProperty("currentRevision").GetInt32() == 2, "vfx.review accepts as rev 2");

            JsonElement undo = await CallJson(client, "vfx.history", """{"action":"undo"}""", cts.Token);
            check(undo.GetProperty("ok").GetBoolean() && undo.GetProperty("currentRevision").GetInt32() == 3, "vfx.history undo advances forward to rev 3");

            JsonElement redo = await CallJson(client, "vfx.history", """{"action":"redo"}""", cts.Token);
            check(redo.GetProperty("ok").GetBoolean() && redo.GetProperty("currentRevision").GetInt32() == 4, "vfx.history redo advances forward to rev 4");

            JsonElement save = await CallJson(client, "vfx.save", "{}", cts.Token);
            check(save.GetProperty("ok").GetBoolean(), "vfx.save persists rev 4");
            check(File.ReadAllText(vfxPath).Contains("\"burstCount\": 12", StringComparison.Ordinal), "Saved file contains smoke burstCount 12");

            // 7. vfx.create creates an additional unsaved template document, and duplicate explicit ID refuses cleanly.
            JsonElement created = await CallJson(client, "vfx.create", """{"template":"muzzle_flash","documentId":"Muzzle_Test"}""", cts.Token);
            check(created.GetProperty("ok").GetBoolean() && created.GetProperty("documentId").GetString() == "Muzzle_Test",
                "vfx.create creates Muzzle_Test");

            JsonElement dupCreate = await CallJson(client, "vfx.create", """{"template":"fire_loop","documentId":"Muzzle_Test"}""", cts.Token, expectToolError: true);
            check(!dupCreate.GetProperty("ok").GetBoolean() && dupCreate.GetProperty("errorCode").GetString() == "DocumentAlreadyExists",
                "vfx.create refuses duplicate explicit documentId without clobbering");
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }

        // Spec 0298 R1: Directory mode with two files sharing identical JSON id loads both without shadowing.
        string dupDir = Path.Combine(Path.GetTempPath(), $"atlantis_vfx_mcp_dup_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(dupDir, "dir_a"));
        Directory.CreateDirectory(Path.Combine(dupDir, "dir_b"));
        try
        {
            VfxEffectDocument a = VfxEffectDocument.CreateFromTemplate("impact_metal");
            VfxEffectDocument b = VfxEffectDocument.CreateFromTemplate("impact_metal");
            b.FindEmitter("sparks")!.BurstCount = 70;
            File.WriteAllText(Path.Combine(dupDir, "dir_a", "fx.vfx.json"), a.Serialize(true), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dupDir, "dir_b", "fx.vfx.json"), b.Serialize(true), new UTF8Encoding(false));

            using var ctsDup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using McpClient dupClient = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Atlantis VFX MCP DupDir",
                Command = "dotnet",
                Arguments = [hostDll, "--vfx-dir", dupDir],
            }), cancellationToken: ctsDup.Token);

            JsonElement descDup = await CallJson(dupClient, "vfx.describe", "{}", ctsDup.Token);
            check(descDup.GetProperty("ok").GetBoolean() && descDup.GetProperty("openDocuments").GetArrayLength() == 2,
                "Directory mode loads both same-ID files under distinct session IDs");
        }
        finally
        {
            if (Directory.Exists(dupDir)) Directory.Delete(dupDir, recursive: true);
        }
    }

    private static async Task TestLoopbackSessionCoAuthoring(string hostDll, Action<bool, string> check)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_vfx_mcp_lb_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            // Live Editor session with AI draft writes enabled, AI disk save DISABLED.
            var session = new VfxAuthoringSession { Policy = new VfxSessionPolicy { AllowAiDraftWrites = false, AllowAiDiskSave = false } };
            session.CreateFromTemplate("impact_metal", savePath: Path.Combine(tmpDir, "impact.vfx.json"));
            string discPath = Path.Combine(tmpDir, "vfx_session.json");
            using var server = new VfxAuthoringServer(session, tmpDir, discPath);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Atlantis VFX MCP Loopback",
                Command = "dotnet",
                Arguments = [hostDll, "--vfx-session", discPath],
            }), cancellationToken: cts.Token);

            // Agent can stage proposal...
            JsonElement prop = await CallJson(client, "vfx.propose",
                """{"expectedRevision":1,"requestId":"lb-1","ops":[{"op":"set","emitterId":"smoke","field":"count","value":12}]}""",
                cts.Token);
            check(prop.GetProperty("ok").GetBoolean(), "Loopback agent can stage proposal");
            string propId = prop.GetProperty("proposal").GetProperty("proposalId").GetString()!;

            // ...but Agent cannot self-accept, mutate history, or create documents when AllowAiDraftWrites=false, and cannot save when AllowAiDiskSave=false!
            JsonElement selfAccept = await CallJson(client, "vfx.review", $$$"""{"proposalId":"{{{propId}}}","accept":true}""",
                cts.Token, expectToolError: true);
            check(!selfAccept.GetProperty("ok").GetBoolean() && selfAccept.GetProperty("errorCode").GetString() == "WriteNotAuthorized",
                "Loopback agent self-accept blocked when AllowAiDraftWrites=false");

            JsonElement aiHistoryUndo = await CallJson(client, "vfx.history", """{"action":"undo"}""", cts.Token, expectToolError: true);
            check(!aiHistoryUndo.GetProperty("ok").GetBoolean() && aiHistoryUndo.GetProperty("errorCode").GetString() == "WriteNotAuthorized",
                "Loopback agent history undo blocked when AllowAiDraftWrites=false");

            JsonElement aiCreate = await CallJson(client, "vfx.create", """{"template":"fire_loop"}""", cts.Token, expectToolError: true);
            check(!aiCreate.GetProperty("ok").GetBoolean() && aiCreate.GetProperty("errorCode").GetString() == "WriteNotAuthorized",
                "Loopback agent vfx.create blocked when AllowAiDraftWrites=false");

            JsonElement shortPrevNoCand = await CallJson(client, "vfx.preview", """{"maxTick":6,"includeCandidate":false}""", cts.Token);
            check(shortPrevNoCand.GetProperty("ok").GetBoolean() &&
                  (!shortPrevNoCand.TryGetProperty("candidate", out JsonElement cNull) || cNull.ValueKind == JsonValueKind.Null),
                "Loopback short preview honors includeCandidate=false");

            JsonElement shortPrevCand = await CallJson(client, "vfx.preview", """{"maxTick":6,"includeCandidate":true}""", cts.Token);
            check(shortPrevCand.GetProperty("ok").GetBoolean() &&
                  shortPrevCand.TryGetProperty("candidate", out JsonElement cVal) && cVal.ValueKind == JsonValueKind.Object,
                "Loopback short preview with includeCandidate=true succeeds without missing keyframe crash");

            JsonElement aiSave = await CallJson(client, "vfx.save", "{}", cts.Token, expectToolError: true);
            check(!aiSave.GetProperty("ok").GetBoolean() && aiSave.GetProperty("errorCode").GetString() == "SaveNotAuthorized",
                "Loopback agent save blocked when AllowAiDiskSave=false");

            // Human accepts in Editor session -> Agent sees rev 2 immediately!
            VfxOperationResult humanAcc = session.Review(null, propId, accept: true, VfxActorKind.Human);
            check(humanAcc.Ok && humanAcc.CurrentRevision == 2, "Human approves staged proposal in live Editor session");
            JsonElement descAfter = await CallJson(client, "vfx.describe", "{}", cts.Token);
            check(descAfter.GetProperty("revision").GetInt32() == 2, "Loopback MCP sees human-approved rev 2");
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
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
