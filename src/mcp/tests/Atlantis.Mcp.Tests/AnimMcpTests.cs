using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Animation.Authoring;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Atlantis.Mcp.Tests;

// Spec 0277 A3 M4: real stdio MCP client tests covering all 10 anim.* tools (--anim-dir and --anim-session loopback).
internal static class AnimMcpTests
{
    private static readonly string[] ExpectedAnimTools =
    [
        "anim.commit", "anim.compare", "anim.describe", "anim.inspect", "anim.preview_diff",
        "anim.read", "anim.redo", "anim.save", "anim.simulate", "anim.undo", "anim.validate",
    ];

    public static async Task<int> Run(string hostDll)
    {
        int passed = 0;
        void Check(bool ok, string msg)
        {
            if (!ok) throw new InvalidOperationException("Anim MCP check failed: " + msg);
            passed++;
        }

        try
        {
            await TestStandaloneAnimDirMode(hostDll, Check);
            await TestLoopbackCoAuthoringAndLockProtection(hostDll, Check);
            Console.WriteLine($"Anim MCP: {passed} checks passed, 0 failed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Anim MCP: {passed} checks passed, FAILED: {ex}");
            return 1;
        }
    }

    private static (AnimationLibraryDocument Lib, AnimationControllerDocument Ctrl) CreateSampleAssets()
    {
        var skel = AnimationLibraryDocument.BuildSkeletonDescriptor("hero", new[]
        {
            new SkeletonBoneDoc { Name = "Hips", ParentIndex = -1, BindTranslation = new[] { 0.0f, 1.0f, 0.0f } },
            new SkeletonBoneDoc { Name = "Spine", ParentIndex = 0, BindTranslation = new[] { 0.0f, 0.3f, 0.0f } },
            new SkeletonBoneDoc { Name = "RightHand", ParentIndex = 1, BindTranslation = new[] { 0.4f, 0.1f, 0.0f } },
        });
        var lib = new AnimationLibraryDocument
        {
            SourceGuid = "src-mcp",
            Skeleton = skel,
            Clips =
            {
                new AnimationLibraryClipDoc { ClipId = "clip_idle", SourceKey = "Idle", Name = "Idle", DurationSeconds = 1.0f, SkeletonSignature = skel.Signature, LoopDefault = true },
                new AnimationLibraryClipDoc { ClipId = "clip_walk", SourceKey = "Walk", Name = "Walk", DurationSeconds = 0.8f, SkeletonSignature = skel.Signature, LoopDefault = true },
                new AnimationLibraryClipDoc { ClipId = "clip_run", SourceKey = "Run", Name = "Run", DurationSeconds = 0.5f, SkeletonSignature = skel.Signature, LoopDefault = true },
            },
        };
        AnimationControllerDocument ctrl = AnimationControllerCompiler.CreateLocomotionTemplate(
            "hero_mcp", skel.Signature, lib.Clips[0], lib.Clips[1], lib.Clips[2]);
        return (lib, ctrl);
    }

    private static async Task TestStandaloneAnimDirMode(string hostDll, Action<bool, string> check)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_anim_mcp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var (lib, ctrl) = CreateSampleAssets();
            File.WriteAllText(Path.Combine(tmpDir, "atlantis.project.json"), "{\"cookedDir\":\".atlantis/cooked\"}", new UTF8Encoding(false));
            string cookedImportDir = Path.Combine(tmpDir, ".atlantis", "cooked", "imports", "hero");
            Directory.CreateDirectory(cookedImportDir);
            string libPath = Path.Combine(cookedImportDir, "hero.animlib.json");
            string ctrlPath = Path.Combine(tmpDir, "hero_mcp.animcontroller.json");
            string clipMetaPath = Path.Combine(tmpDir, "walk.clipmeta.json");
            string bindingPath = Path.Combine(tmpDir, "hero.animbinding.json");
            var walkMeta = new AnimationClipMetadataDocument
            {
                SourceGuid = lib.SourceGuid,
                DocumentId = "clip_walk.clipmeta",
                ClipId = "clip_walk",
                ClipName = "Walk",
                SourceDurationSeconds = 0.8f,
                Events = { new AnimClipEventDoc { Id = "ev_step", Name = "Step", TrackName = "footsteps", TimeSeconds = 0.2f, EventId = 7 } },
            };
            var binding = new AnimatorBindingDocument
            {
                BindingId = "hero_bind",
                EntityGuid = "11111111-2222-4333-8444-555555550308",
                ControllerId = "hero_mcp",
                SkeletonSignature = lib.Skeleton.Signature,
            };
            File.WriteAllText(libPath, lib.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(ctrlPath, ctrl.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(clipMetaPath, walkMeta.Serialize(), new UTF8Encoding(false));
            File.WriteAllText(bindingPath, binding.Serialize(), new UTF8Encoding(false));

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Atlantis Anim MCP Dir",
                Command = "dotnet",
                Arguments = [hostDll, "--anim-dir", tmpDir, "--anim-allow-writes", "--anim-allow-save"],
            }), cancellationToken: cts.Token);

            // 1. Exact closed 11-tool anim.* list (zero leakage into 3D or ui.* tools).
            var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
            check(tools.Select(static t => t.Name).Order().SequenceEqual(ExpectedAnimTools.Order()), "tools/list exposes exact 11 anim.* tools");

            // 2. anim.describe & anim.read & anim.validate & anim.inspect (Spec 0308 enriched describe + multi-document routing).
            JsonElement desc = await CallJson(client, "anim.describe", "{}", false, cts.Token);
            check(desc.GetProperty("ok").GetBoolean() && desc.GetProperty("documents").GetArrayLength() == 1 &&
                  desc.GetProperty("libraries")[0].GetProperty("clips").GetArrayLength() == 3 &&
                  desc.GetProperty("libraries")[0].GetProperty("bones").GetArrayLength() == 3 &&
                  desc.GetProperty("operationKinds").GetArrayLength() == Enum.GetValues<AnimOperationKind>().Length &&
                  desc.GetProperty("clipMetadata").GetArrayLength() == 1 &&
                  desc.GetProperty("bindings").GetArrayLength() == 1,
                "anim.describe lists controller, library clips/bones, operationKinds, clipMetadata, and bindings");

            JsonElement bindRead = await CallJson(client, "anim.read", """{"documentKind":"binding","document":"hero_bind"}""", false, cts.Token);
            check(bindRead.GetProperty("ok").GetBoolean() && bindRead.GetProperty("documentKind").GetString() == "binding",
                "anim.read supports documentKind=binding");
            JsonElement bindCommit = await CallJson(client, "anim.commit",
                """{"documentKind":"binding","document":"hero_bind","expectedRevision":1,"requestId":"mcp-bind-1","operations":[{"kind":"setOverrideMapId","value":"ov_alt"}]}""",
                false, cts.Token);
            check(bindCommit.GetProperty("ok").GetBoolean() && bindCommit.GetProperty("revision").GetUInt64() == 2UL,
                "anim.commit supports documentKind=binding");
            JsonElement bindUndo = await CallJson(client, "anim.undo",
                """{"documentKind":"binding","document":"hero_bind","expectedRevision":2,"requestId":"mcp-bind-u1"}""",
                false, cts.Token);
            check(bindUndo.GetProperty("ok").GetBoolean() && bindUndo.GetProperty("revision").GetUInt64() == 3UL,
                "anim.undo supports documentKind=binding");

            JsonElement clipCommit = await CallJson(client, "anim.commit",
                """{"documentKind":"clip","document":"clip_walk.clipmeta","expectedRevision":1,"requestId":"mcp-clip-1","operations":[{"kind":"addEvent","event":{"id":"ev_dust","name":"Dust","trackName":"vfx","timeSeconds":0.4,"eventId":15}}]}""",
                false, cts.Token);
            check(clipCommit.GetProperty("ok").GetBoolean() && clipCommit.GetProperty("revision").GetUInt64() == 2UL,
                "anim.commit supports documentKind=clip");

            JsonElement read = await CallJson(client, "anim.read", """{"document":"hero_mcp"}""", false, cts.Token);
            check(read.GetProperty("ok").GetBoolean() && read.GetProperty("revision").GetUInt64() == 1UL, "anim.read returns rev 1");

            JsonElement val = await CallJson(client, "anim.validate", """{"document":"hero_mcp"}""", false, cts.Token);
            check(val.GetProperty("ok").GetBoolean() && val.GetProperty("errors").GetArrayLength() == 0, "anim.validate succeeds");

            JsonElement insp = await CallJson(client, "anim.inspect", """{"document":"hero_mcp","stateId":"st_idle"}""", false, cts.Token);
            check(insp.GetProperty("ok").GetBoolean() && insp.GetProperty("orderedTransitions").GetArrayLength() == 1, "anim.inspect reports ordered transitions");

            // 3. anim.simulate verifies Idle -> Walk -> Run transition path.
            JsonElement sim = await CallJson(client, "anim.simulate",
                """{"document":"hero_mcp","fixedDeltaSeconds":0.1,"tickCount":6,"initialFloats":{"Speed":3.5}}""", false, cts.Token);
            check(sim.GetProperty("ok").GetBoolean() && sim.GetProperty("ticks")[2].GetProperty("activeStateId").GetString() == "st_run",
                "anim.simulate transitions Idle -> Walk -> Run");

            // 3b. anim.compare A/B compares current doc against candidate operations without advancing revision.
            JsonElement cmp = await CallJson(client, "anim.compare",
                """{"document":"hero_mcp","operations":[{"kind":"setTransitionField","targetId":"tr_walk_run","field":"priority","value":"1"}],"fixedDeltaSeconds":0.1,"tickCount":6,"initialFloats":{"Speed":3.5}}""",
                false, cts.Token);
            check(cmp.GetProperty("ok").GetBoolean() && cmp.GetProperty("totalTicks").GetInt32() == 6, "anim.compare succeeds without mutating doc");

            // 4. anim.preview_diff dry-run does not advance revision.
            string opJson = """[{"kind":"setTransitionField","targetId":"tr_idle_walk","field":"blendDurationSeconds","value":"0.25"}]""";
            JsonElement prev = await CallJson(client, "anim.preview_diff",
                $$$"""{"document":"hero_mcp","expectedRevision":1,"operations":{{{opJson}}}}""", false, cts.Token);
            check(prev.GetProperty("ok").GetBoolean() && prev.GetProperty("diffs").GetArrayLength() == 1, "anim.preview_diff returns diff");

            // 5. anim.commit + idempotent replay + undo + redo + save.
            JsonElement c1 = await CallJson(client, "anim.commit",
                $$$"""{"document":"hero_mcp","expectedRevision":1,"requestId":"mcp-c1","summary":"tune blend","operations":{{{opJson}}}}""", false, cts.Token);
            check(c1.GetProperty("ok").GetBoolean() && c1.GetProperty("revision").GetUInt64() == 2UL && !c1.GetProperty("replayed").GetBoolean(),
                "anim.commit advances to rev 2");

            JsonElement c1Replay = await CallJson(client, "anim.commit",
                $$$"""{"document":"hero_mcp","expectedRevision":1,"requestId":"mcp-c1","summary":"tune blend","operations":{{{opJson}}}}""", false, cts.Token);
            check(c1Replay.GetProperty("ok").GetBoolean() && c1Replay.GetProperty("replayed").GetBoolean() && c1Replay.GetProperty("revision").GetUInt64() == 2UL,
                "anim.commit replays idempotently");

            JsonElement undo = await CallJson(client, "anim.undo", """{"document":"hero_mcp","expectedRevision":2,"requestId":"mcp-u1"}""", false, cts.Token);
            check(undo.GetProperty("ok").GetBoolean() && undo.GetProperty("revision").GetUInt64() == 3UL, "anim.undo advances forward to rev 3");

            JsonElement redo = await CallJson(client, "anim.redo", """{"document":"hero_mcp","expectedRevision":3,"requestId":"mcp-r1"}""", false, cts.Token);
            check(redo.GetProperty("ok").GetBoolean() && redo.GetProperty("revision").GetUInt64() == 4UL, "anim.redo advances forward to rev 4");

            JsonElement save = await CallJson(client, "anim.save", """{"document":"hero_mcp"}""", false, cts.Token);
            check(save.GetProperty("ok").GetBoolean() && save.GetProperty("savedRevision").GetUInt64() == 4UL, "anim.save persists rev 4");
            check(File.ReadAllText(ctrlPath).Contains("0.25", StringComparison.Ordinal), "Saved file contains committed blendDurationSeconds");
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    private static async Task TestLoopbackCoAuthoringAndLockProtection(string hostDll, Action<bool, string> check)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_anim_mcp_lb_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var (lib, ctrl) = CreateSampleAssets();
            var session = new AnimationAuthoringSession
            {
                Policy = new AnimSessionPolicy { Mode = AnimPolicyMode.ScopedAutoApply, AllowAiDiskSave = false },
            };
            session.Open(ctrl);

            // Human locks st_idle before Agent connects.
            AnimCommitResult lockRes = session.Commit(new AnimCommitRequest
            {
                DocumentId = "hero_mcp", ExpectedRevision = 1UL, RequestId = "h-lock", Actor = AnimActorKind.Human,
                Operations = new[] { AnimOperation.SetLock(new AnimLockEntry { TargetKind = AnimLockTargetKind.State, TargetId = "st_idle", Owner = "Human", Reason = "Hand tuned" }) },
            });
            check(lockRes.Ok && lockRes.Revision == 2UL, "Human locked st_idle at rev 2");

            var clipSession = new AnimationClipMetadataSession();
            clipSession.Open(new AnimationClipMetadataDocument
            {
                SourceGuid = lib.SourceGuid,
                DocumentId = "clip_walk.clipmeta",
                ClipId = "clip_walk",
                ClipName = "Walk",
                SourceDurationSeconds = 0.8f,
                Events = { new AnimClipEventDoc { Id = "ev_step", Name = "Step", TrackName = "footsteps", TimeSeconds = 0.2f, EventId = 7 } },
            });
            check(clipSession.Commit(new AnimClipCommitRequest
            {
                DocumentId = "clip_walk.clipmeta", ExpectedRevision = 1UL, RequestId = "h-lock-foot", Actor = AnimActorKind.Human,
                Operations = new[] { AnimClipOperation.SetLock(new AnimClipLockEntry { TargetKind = AnimClipLockTargetKind.EventTrack, TargetId = "footsteps", TrackName = "footsteps", Owner = "Human", Reason = "Locked" }) },
            }).Ok, "Human locked footsteps track in clip session");

            var assetSession = new AnimationAssetDocumentSession { Policy = session.Policy };
            assetSession.OpenBinding(new AnimatorBindingDocument
            {
                BindingId = "hero_bind",
                EntityGuid = "11111111-2222-4333-8444-555555550308",
                ControllerId = "hero_mcp",
                SkeletonSignature = lib.Skeleton.Signature,
            });

            AnimStagedProposalHandoff? staged = null;
            string sessionFile = Path.Combine(tmpDir, "anim-session.json");
            using var server = new AnimationAuthoringServer(session, tmpDir, sessionFile)
            {
                LibrariesProvider = () => new[] { lib },
                ClipSession = clipSession,
                AssetSession = assetSession,
                ProposalStaged = h => staged = h,
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "Atlantis Anim MCP Loopback",
                Command = "dotnet",
                Arguments = [hostDll, "--anim-session", sessionFile],
            }), cancellationToken: cts.Token);

            // Agent attempt to mutate locked st_idle must fail with TargetLocked (MCP forces actor=Ai).
            JsonElement blocked = await CallJson(client, "anim.commit",
                """{"document":"hero_mcp","expectedRevision":2,"requestId":"ai-bad","operations":[{"kind":"setStateField","targetId":"st_idle","field":"speed","value":"2.0"}]}""",
                expectError: true, cts.Token);
            check(!blocked.GetProperty("ok").GetBoolean() && blocked.GetProperty("diagnostics")[0].GetProperty("code").GetString() == "TargetLocked",
                "MCP AI commit on Human-locked state rejected with TargetLocked");

            // Agent attempt to save when AllowAiDiskSave=false must be denied.
            JsonElement saveDenied = await CallJson(client, "anim.save", """{"document":"hero_mcp"}""", expectError: true, cts.Token);
            check(!saveDenied.GetProperty("ok").GetBoolean() && saveDenied.GetProperty("error").GetString() == "ScopeDenied",
                "MCP AI save denied when AllowAiDiskSave=false");

            // Agent attempt to undo Human's lock commit must be denied (C01: MCP forces actor=Ai).
            JsonElement undoHumanDenied = await CallJson(client, "anim.undo",
                """{"document":"hero_mcp","expectedRevision":2,"requestId":"ai-undo-h","targetRevision":2}""",
                expectError: true, cts.Token);
            check(!undoHumanDenied.GetProperty("ok").GetBoolean() &&
                  undoHumanDenied.GetProperty("diagnostics")[0].GetProperty("code").GetString() == "ScopeDenied" &&
                  session.Read("hero_mcp")!.Revision == 2UL,
                "MCP AI anim.undo cannot undo Human transaction (ScopeDenied, rev unchanged)");

            // Agent edit on unlocked transition succeeds and syncs to live session.
            JsonElement okCommit = await CallJson(client, "anim.commit",
                """{"document":"hero_mcp","expectedRevision":2,"requestId":"ai-ok","operations":[{"kind":"setTransitionField","targetId":"tr_walk_run","field":"blendDurationSeconds","value":"0.18"}]}""",
                expectError: false, cts.Token);
            check(okCommit.GetProperty("ok").GetBoolean() && okCommit.GetProperty("revision").GetUInt64() == 3UL, "MCP AI edit on unlocked edge succeeds");
            check(MathF.Abs(session.Read("hero_mcp")!.Transitions.Single(static t => t.Id == "tr_walk_run").BlendDurationSeconds - 0.18f) < 1e-4f,
                "Live session reflects MCP loopback commit");

            // Spec 0282 A5 R3: Agent adds BoneMask & Socket via anim.commit and inspects resolved mask/socket via anim.inspect.
            JsonElement addMask = await CallJson(client, "anim.commit",
                """{"document":"hero_mcp","expectedRevision":3,"requestId":"ai-mask","operations":[{"kind":"setBoneMask","targetId":"m_upper","boneMask":{"id":"m_upper","name":"UpperBody","rootBone":"Spine","includeSubtree":true,"defaultWeight":1.0}},{"kind":"setSocket","targetId":"sk_hand","socket":{"id":"sk_hand","name":"RightHandSocket","boneName":"RightHand","localPosition":[0,0,0.1],"localRotationXyzw":[0,0,0,1],"localScale":[1,1,1]}}]}""",
                expectError: false, cts.Token);
            check(addMask.GetProperty("ok").GetBoolean() && addMask.GetProperty("revision").GetUInt64() == 4UL, "MCP AI adds BoneMask and Socket");

            JsonElement inspMask = await CallJson(client, "anim.inspect",
                """{"document":"hero_mcp","maskId":"m_upper","socketId":"sk_hand"}""", expectError: false, cts.Token);
            check(inspMask.GetProperty("ok").GetBoolean() &&
                  inspMask.GetProperty("rootBone").GetString() == "Spine" &&
                  inspMask.GetProperty("socketName").GetString() == "RightHandSocket",
                "MCP anim.inspect returns BoneMask and Socket details");

            // Spec 0285 A6 R2: anim.inspect with tick + script explains missed transition edge and returns jumpTarget (closed 11-tool tier unchanged).
            JsonElement inspMissed = await CallJson(client, "anim.inspect",
                """{"document":"hero_mcp","transitionId":"tr_idle_walk","tick":2,"script":{"schema":"atlantis.anim_input_script/1","scriptId":"mcp_miss","fixedDeltaSeconds":0.05,"tickCount":4,"initialFloats":{"Speed":0.05},"events":[]}}""",
                expectError: false, cts.Token);
            check(inspMissed.GetProperty("ok").GetBoolean() &&
                  inspMissed.GetProperty("inspectedTick").GetUInt64() == 2UL &&
                  inspMissed.GetProperty("evaluatedEdges").GetArrayLength() == 1 &&
                  !inspMissed.GetProperty("evaluatedEdges")[0].GetProperty("won").GetBoolean() &&
                  inspMissed.GetProperty("evaluatedEdges")[0].GetProperty("reason").GetString() == "ConditionFailed" &&
                  inspMissed.GetProperty("jumpTarget").GetProperty("transitionId").GetString() == "tr_idle_walk" &&
                  inspMissed.GetProperty("jumpTarget").GetProperty("tick").GetUInt64() == 2UL,
                "MCP anim.inspect returns missed-edge condition explanation and Editor jumpTarget");

            // Spec 0308 R1/R2: locked clip track protection, binding save denial, and anim.compare stageForReview handoff.
            JsonElement clipLocked = await CallJson(client, "anim.commit",
                """{"documentKind":"clip","document":"clip_walk.clipmeta","expectedRevision":2,"requestId":"mcp-foot-bad","operations":[{"kind":"addEvent","event":{"id":"ev_bad","name":"Bad","trackName":"footsteps","timeSeconds":0.4,"eventId":88}}]}""",
                expectError: true, cts.Token);
            check(!clipLocked.GetProperty("ok").GetBoolean() &&
                  clipLocked.GetProperty("diagnostics")[0].GetProperty("code").GetString() == "TargetLocked",
                "MCP AI commit on Human-locked clip footsteps track rejected with TargetLocked");

            JsonElement bindSaveDenied = await CallJson(client, "anim.save",
                """{"documentKind":"binding","document":"hero_bind"}""",
                expectError: true, cts.Token);
            check(!bindSaveDenied.GetProperty("ok").GetBoolean() && bindSaveDenied.GetProperty("error").GetString() == "ScopeDenied",
                "MCP AI save on binding denied when AllowAiDiskSave=false");

            ulong revBeforeCompare = session.Read("hero_mcp")!.Revision;
            JsonElement stageCmp = await CallJson(client, "anim.compare",
                """{"document":"hero_mcp","stageForReview":true,"summary":"Tune Walk->Run threshold to 2.8","operations":[{"kind":"setTransitionField","targetId":"tr_walk_run","field":"conditions","value":"[{\"paramId\":\"p_speed\",\"op\":\"GreaterOrEqual\",\"thresholdFloat\":2.8}]"}],"script":{"schema":"atlantis.anim_input_script/1","scriptId":"mcp_ramp","fixedDeltaSeconds":0.05,"tickCount":20,"initialBools":{"Grounded":true},"initialFloats":{"Speed":1.5},"events":[{"tick":5,"action":"setFloat","targetName":"Speed","floatValue":2.9},{"tick":14,"action":"setFloat","targetName":"Speed","floatValue":3.5}]}}""",
                expectError: false, cts.Token);
            check(stageCmp.GetProperty("ok").GetBoolean() &&
                  stageCmp.GetProperty("stagedForReview").GetBoolean() &&
                  stageCmp.GetProperty("totalEventsA").GetInt32() > 0 &&
                  stageCmp.GetProperty("stateFirstEntryDiffs").EnumerateArray().Any(static e => e.GetProperty("stateName").GetString() == "Run" && e.GetProperty("deltaTicks").GetInt64() < 0L) &&
                  staged is not null &&
                  session.Read("hero_mcp")!.Revision == revBeforeCompare,
                "MCP anim.compare stageForReview stages proposal with Run stateFirstEntryDiffs without advancing revision");
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    private static async Task<JsonElement> CallJson(McpClient client, string tool, string argsJson, bool expectError, CancellationToken ct)
    {
        var args = JsonSerializer.Deserialize<Dictionary<string, object?>>(argsJson);
        CallToolResult res = await client.CallToolAsync(tool, args, cancellationToken: ct);
        if (expectError && res.IsError != true)
            throw new InvalidOperationException($"Expected {tool} to fail, got success: {res.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text}");
        if (!expectError && res.IsError == true)
            throw new InvalidOperationException($"Expected {tool} to succeed, got error: {res.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text}");
        string raw = res.Content.OfType<TextContentBlock>().First().Text;
        using JsonDocument doc = JsonDocument.Parse(raw);
        return doc.RootElement.Clone();
    }
}
