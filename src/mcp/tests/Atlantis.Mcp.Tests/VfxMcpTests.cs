using System;
using System.Buffers.Binary;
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

// Spec 0291 R5 / Spec 0319: real stdio MCP client tests covering all 10 closed vfx.* tools (--vfx-dir and --vfx-session loopback).
internal static class VfxMcpTests
{
    private static readonly string[] ExpectedVfxTools =
    [
        "vfx.create", "vfx.describe", "vfx.history", "vfx.list_assets", "vfx.package",
        "vfx.preview", "vfx.propose", "vfx.review", "vfx.save", "vfx.validate",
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
            await TestTextureAssetAndPackageWorkflow(hostDll, Check);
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

            // 1. Exact closed 10-tool vfx.* list (zero leakage into 3D/UI/Anim tools).
            var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
            check(tools.Select(static t => t.Name).Order().SequenceEqual(ExpectedVfxTools.Order()),
                "tools/list exposes exact 10 vfx.* tools");

            // 2. vfx.describe + vfx.validate
            JsonElement desc = await CallJson(client, "vfx.describe", "{}", cts.Token);
            check(desc.GetProperty("ok").GetBoolean() && desc.GetProperty("revision").GetInt32() == 1, "vfx.describe rev=1");
            check(desc.GetProperty("availableTemplates").GetArrayLength() == 11, "vfx.describe lists all 11 templates");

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

            // 5. vfx.preview verifies Table 8.1 exact counts, budgets, and unedited emitter invariance!
            JsonElement prev = await CallJson(client, "vfx.preview", """{"maxTick":72,"includeCandidate":true}""", cts.Token);
            check(prev.GetProperty("ok").GetBoolean() &&
                  prev.GetProperty("flashTrajectoryIdentical").GetBoolean() &&
                  prev.GetProperty("sparksTrajectoryIdentical").GetBoolean(),
                "vfx.preview verifies flash & sparks bit-identical");
            check(prev.GetProperty("draft").GetProperty("cumulativeParticleTicksByEmitter").GetProperty("smoke").GetInt64() == 1296L,
                "vfx.preview draft smokeTicks=1296");
            check(prev.GetProperty("candidate").GetProperty("cumulativeParticleTicksByEmitter").GetProperty("smoke").GetInt64() == 432L,
                "vfx.preview candidate smokeTicks=432");
            check(prev.TryGetProperty("draftBudget", out JsonElement db) && db.TryGetProperty("desktopBudgetPass", out _),
                "vfx.preview includes draftBudget summary");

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

    // Spec 0319 R1-R4: End-to-end stdio MCP workflow over a project subdirectory (--vfx-dir <proj>/assets/vfx)
    // exercising vfx.list_assets, transactional texture + flipbook propose/validate/preview/review/selectiveUndo,
    // and vfx.package (validate, path-jailed build, isolated releaseCheck).
    private static async Task TestTextureAssetAndPackageWorkflow(string hostDll, Action<bool, string> check)
    {
        string projDir = Path.Combine(Path.GetTempPath(), $"atlantis_vfx_mcp_0319_{Guid.NewGuid():N}");
        string vfxDir = Path.Combine(projDir, "assets", "vfx");
        string texDir = Path.Combine(vfxDir, "textures");
        Directory.CreateDirectory(texDir);
        try
        {
            File.WriteAllText(Path.Combine(projDir, "atlantis.project.json"),
                """{"schemaVersion":1,"name":"VfxMcp0319Demo"}""", new UTF8Encoding(false));
            File.WriteAllBytes(Path.Combine(texDir, "spark_4x2.atex"), MakeSyntheticAtexV3(64u, 32u, dataLayout: 0u));
            File.WriteAllBytes(Path.Combine(texDir, "bad_bc7.atex"), MakeSyntheticAtexV3(32u, 32u, dataLayout: 1u));

            const string meshGuid = "31900000-0000-4000-8000-0000000000aa";
            const string texGuid = "31900000-0000-4000-8000-0000000000bb";
            string catPath = Path.Combine(projDir, "assets", "asset_catalog.txt");
            File.WriteAllText(catPath,
                $"atlantis_asset_catalog_source_version: 1\nentry_count: 2\n" +
                $"asset: guid={meshGuid} type=mesh root=assets path=meshes/crystal.mesh\n" +
                $"asset: guid={texGuid} type=texture root=assets path=vfx/textures/spark_4x2.atex\n",
                new UTF8Encoding(false));

            VfxEffectDocument fx = VfxEffectDocument.CreateFromTemplate("fire_loop", "fx.mcp.atlas");
            string fxPath = Path.Combine(vfxDir, "fx_atlas.vfx.json");
            File.WriteAllText(fxPath, fx.Serialize(true), new UTF8Encoding(false));
            string emId = fx.Emitters[0].Id;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            // Pass the nested assets/vfx directory to verify automatic projectRoot + catalog inference.
            await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Atlantis VFX MCP 0319",
                Command = "dotnet",
                Arguments = [hostDll, "--vfx-dir", vfxDir, "--vfx-allow-writes", "--vfx-allow-save"],
            }), cancellationToken: cts.Token);

            // 1. vfx.list_assets discovers valid spark_4x2.atex, invalid bad_bc7.atex, and catalog mesh.
            JsonElement listed = await CallJson(client, "vfx.list_assets", """{"kind":"all"}""", cts.Token);
            check(listed.GetProperty("ok").GetBoolean() &&
                  string.Equals(Path.GetFullPath(listed.GetProperty("projectRoot").GetString()!), Path.GetFullPath(projDir), StringComparison.OrdinalIgnoreCase) &&
                  listed.GetProperty("meshes").GetArrayLength() == 1 &&
                  listed.GetProperty("textures").EnumerateArray().Any(static t => t.GetProperty("valid").GetBoolean() && t.GetProperty("relativePath").GetString() == "assets/vfx/textures/spark_4x2.atex") &&
                  listed.GetProperty("textures").EnumerateArray().Any(static t => !t.GetProperty("valid").GetBoolean() && t.GetProperty("errorCode").GetString() == "UnsupportedAtexDataLayout"),
                "Spec 0319: vfx.list_assets infers projectRoot from assets/vfx and reports valid + invalid textures & meshes");

            // 2. vfx.propose binds project texture + Flipbook 4x2 + Texture proceduralShape atomically.
            string bindArgs = $$$"""{"expectedRevision":1,"requestId":"bind-atlas-1","summary":"Bind 4x2 spark atlas","ops":[{"op":"set","emitterId":"{{{emId}}}","field":"textureAssetPath","value":"assets/vfx/textures/spark_4x2.atex"},{"op":"set","emitterId":"{{{emId}}}","field":"proceduralShape","value":0},{"op":"set","emitterId":"{{{emId}}}","field":"flipbookCols","value":4},{"op":"set","emitterId":"{{{emId}}}","field":"flipbookRows","value":2},{"op":"set","emitterId":"{{{emId}}}","field":"flipbookBlend","value":1}]}""";
            JsonElement prop = await CallJson(client, "vfx.propose", bindArgs, cts.Token);
            check(prop.GetProperty("ok").GetBoolean(), "Spec 0319: vfx.propose stages texture + flipbook binding");
            string propId = prop.GetProperty("proposal").GetProperty("proposalId").GetString()!;

            JsonElement acc = await CallJson(client, "vfx.review", $$$"""{"proposalId":"{{{propId}}}","accept":true}""", cts.Token);
            check(acc.GetProperty("ok").GetBoolean() && acc.GetProperty("currentRevision").GetInt32() == 2,
                "Spec 0319: vfx.review accepts texture binding as rev 2");
            string txId = acc.GetProperty("transaction").GetProperty("transactionId").GetString()!;

            // 3. vfx.describe + vfx.validate(checkProjectAssets=true) + vfx.preview confirm live texture binding.
            JsonElement desc = await CallJson(client, "vfx.describe", "{}", cts.Token);
            JsonElement em0 = desc.GetProperty("emitters")[0];
            check(em0.GetProperty("textureAssetPath").GetString() == "assets/vfx/textures/spark_4x2.atex" &&
                  em0.GetProperty("flipbookCols").GetInt32() == 4 &&
                  em0.GetProperty("flipbookRows").GetInt32() == 2 &&
                  em0.GetProperty("flipbookBlend").GetBoolean(),
                "Spec 0319: vfx.describe reflects bound textureAssetPath and Flipbook settings");

            JsonElement valProj = await CallJson(client, "vfx.validate", """{"checkProjectAssets":true,"targetTier":"mobile"}""", cts.Token);
            check(valProj.GetProperty("ok").GetBoolean(),
                "Spec 0319: vfx.validate(checkProjectAssets=true, mobile) passes bound 64x32 atlas");

            JsonElement prev = await CallJson(client, "vfx.preview", """{"maxTick":24}""", cts.Token);
            check(prev.GetProperty("ok").GetBoolean() &&
                  prev.GetProperty("textureBindings")[0].GetProperty("textureAssetPath").GetString() == "assets/vfx/textures/spark_4x2.atex",
                "Spec 0319: vfx.preview reports bound textureBindings metadata");

            // 4. vfx.save -> vfx.package(validate) -> vfx.package(build, escape denied) -> vfx.package(build, ok) -> vfx.package(releaseCheck, ok).
            JsonElement saved = await CallJson(client, "vfx.save", "{}", cts.Token);
            check(saved.GetProperty("ok").GetBoolean(), "Spec 0319: vfx.save persists textured effect");

            JsonElement pkgVal = await CallJson(client, "vfx.package", """{"action":"validate","targetTier":"mobile"}""", cts.Token);
            check(pkgVal.GetProperty("ok").GetBoolean() && pkgVal.GetProperty("passedAssets").GetInt32() == 1,
                "Spec 0319: vfx.package(validate, mobile) passes project directory");

            JsonElement pkgEsc = await CallJson(client, "vfx.package", """{"action":"build","outputDir":"../escape_out","targetTier":"mobile"}""", cts.Token, expectToolError: true);
            check(!pkgEsc.GetProperty("ok").GetBoolean() && pkgEsc.GetProperty("errorCode").GetString() == "InvalidPath",
                "Spec 0319: vfx.package(build) rejects escaping outputDir with InvalidPath");

            JsonElement pkgBuild = await CallJson(client, "vfx.package", """{"action":"build","outputDir":"cooked/vfx_pkg","targetTier":"mobile"}""", cts.Token);
            check(pkgBuild.GetProperty("ok").GetBoolean() &&
                  pkgBuild.GetProperty("manifest").GetProperty("textures").GetArrayLength() == 1,
                "Spec 0319: vfx.package(build) stages compiled .avfx + deduplicated .atex inside projectRoot");

            JsonElement pkgRel = await CallJson(client, "vfx.package", """{"action":"releaseCheck","packageDir":"cooked/vfx_pkg","targetTier":"mobile"}""", cts.Token);
            check(pkgRel.GetProperty("ok").GetBoolean() && pkgRel.GetProperty("verifiedEffects").GetInt32() == 1,
                "Spec 0319: vfx.package(releaseCheck) verifies isolated built package cleanly");

            // 5. vfx.history(selectiveUndo) cleanly reverts the texture binding transaction.
            JsonElement selUndo = await CallJson(client, "vfx.history", $$$"""{"action":"selectiveUndo","transactionId":"{{{txId}}}","overlapPolicy":"abort"}""", cts.Token);
            check(selUndo.GetProperty("ok").GetBoolean(), "Spec 0319: vfx.history(selectiveUndo) reverts texture binding");
            JsonElement descAfterUndo = await CallJson(client, "vfx.describe", "{}", cts.Token);
            JsonElement emAfter = descAfterUndo.GetProperty("emitters")[0];
            check(!emAfter.TryGetProperty("textureAssetPath", out JsonElement tp) || tp.ValueKind == JsonValueKind.Null,
                "Spec 0319: vfx.describe confirms textureAssetPath cleared after selectiveUndo");
        }
        finally
        {
            if (Directory.Exists(projDir)) Directory.Delete(projDir, recursive: true);
        }
    }

    private static async Task TestLoopbackSessionCoAuthoring(string hostDll, Action<bool, string> check)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_vfx_mcp_lb_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            // Live Editor session with AI draft writes & AI disk save DISABLED.
            var session = new VfxAuthoringSession { Policy = new VfxSessionPolicy { AllowAiDraftWrites = false, AllowAiDiskSave = false } };
            string fxFile = Path.Combine(tmpDir, "impact.vfx.json");
            VfxEffectDocument created = session.CreateFromTemplate("impact_metal", savePath: fxFile);
            File.WriteAllText(fxFile, created.Serialize(true), new UTF8Encoding(false));
            string discPath = Path.Combine(tmpDir, "vfx_session.json");
            using var server = new VfxAuthoringServer(session, tmpDir, discPath);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Atlantis VFX MCP Loopback",
                Command = "dotnet",
                Arguments = [hostDll, "--vfx-session", discPath],
            }), cancellationToken: cts.Token);

            // Read-only vfx.list_assets and vfx.package(validate) succeed even when AllowAiDraftWrites/AllowAiDiskSave=false!
            JsonElement lbAssets = await CallJson(client, "vfx.list_assets", "{}", cts.Token);
            check(lbAssets.GetProperty("ok").GetBoolean(), "Loopback read-only vfx.list_assets succeeds with writes disabled");

            JsonElement lbPkgVal = await CallJson(client, "vfx.package", """{"action":"validate","targetTier":"desktop"}""", cts.Token);
            check(lbPkgVal.GetProperty("ok").GetBoolean(), "Loopback read-only vfx.package(validate) succeeds with saves disabled");

            // Disk-mutating vfx.package(build) is blocked by SaveNotAuthorized when AllowAiDiskSave=false!
            JsonElement lbPkgBuildDenied = await CallJson(client, "vfx.package", """{"action":"build","outputDir":"out_pkg"}""", cts.Token, expectToolError: true);
            check(!lbPkgBuildDenied.GetProperty("ok").GetBoolean() && lbPkgBuildDenied.GetProperty("errorCode").GetString() == "SaveNotAuthorized",
                "Loopback vfx.package(build) blocked with SaveNotAuthorized when AllowAiDiskSave=false");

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

    private static byte[] MakeSyntheticAtexV3(uint width, uint height, uint dataLayout)
    {
        uint payloadBytes = dataLayout == 0u ? width * height * 4u : 64u;
        byte[] bytes = new byte[40 + payloadBytes];
        bytes[0] = (byte)'A'; bytes[1] = (byte)'T'; bytes[2] = (byte)'L'; bytes[3] = (byte)'T';
        bytes[4] = (byte)'E'; bytes[5] = (byte)'X';
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), 3u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12, 4), width);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), height);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28, 4), 40u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32, 4), payloadBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(36, 4), dataLayout);
        for (int i = 40; i < bytes.Length; ++i) bytes[i] = 255;
        return bytes;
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
