// Plan 0058 P3/P9 (Spec 0058 R6; J3): the "codec" suite. Every committed
// conformance vector (tests/csharp/conformance/codec_vectors.jsonl, written by
// the C++ codec) decodes, and re-encodes to the same bytes; a hand-written
// table pins the edge cases to exact C# values; malformed values are refused
// as the C++ decoders refuse them. Plan 0065 P6: the authoring values too --
// the scene address, commands, events (Applied included), filters, failures,
// documents, node summaries, every error name, and the authoring.* results.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Atlantis.Gameplay.Remote;
using A = Atlantis.Gameplay.Authoring;

namespace Atlantis.Gameplay.Tests;

public static class CodecSuite
{
    public static void Run(TestContext t)
    {
        string path = t.RepoPath("tests", "csharp", "conformance", "codec_vectors.jsonl");
        string text = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(path));
        t.Require(!text.Contains('\r'), "the vectors file has LF line endings");
        string[] lines = text.TrimEnd('\n').Split('\n');
        t.Require(lines.Length > 50, "the vectors file has its cases (" + lines.Length + ")");

        var wires = new Dictionary<string, JsonValue>();
        foreach (string line in lines)
        {
            JsonValue parsed = Json.Parse(line);
            string name = parsed.Find("case")!.AsString;
            string type = parsed.Find("type")!.AsString;
            JsonValue wire = parsed.Find("wire")!;
            wires[name] = wire;
            t.Check(Json.Write(parsed) == line, name + ": the JSON writer reproduces the line");
            string expected = Json.Write(wire);
            string? actual = RoundTrip(type, wire);
            t.Check(actual == expected, name + ": decodes and re-encodes to the same bytes" +
                                        (actual == expected ? "" : " -- got " + (actual ?? "(not decoded)")));
        }

        Edges(t, wires);
        AuthoringEdges(t, wires);
        NodeNameEdges(t);
        ApplyOutcomeEdges(t, wires);
        RecoveryEdges(t);
        NormalRoughnessEdges(t);
        MetallicEnvironmentEdges(t);
        GlassEdges(t);
        ViewportRectangleEdges(t);
        RenderDocEdges(t);
        GiControlEdges(t);
        PlaytestEdges(t);
        SourceWitnessEdges(t);
        AssetCodecSuite.Run(t);
        OverlayEdges(t, wires);
        Refusals(t);
    }

    private static void RenderDocEdges(TestContext t)
    {
        var asset = AssetGuid.Parse("52052052-0002-4052-8052-000000000002");
        var legacy = new RuntimeStatus(false, 0, asset, 4);
        t.Check(Codec.DecodeStatus(Codec.Encode(legacy))?.RenderDocAttached == false,
            "old Runtime status decodes RenderDocAttached as false");
        t.Check(Codec.DecodeStatus(Codec.Encode(legacy with { RenderDocAttached = true }))?.RenderDocAttached == true,
            "Runtime status round-trips RenderDocAttached");
        t.Check(Codec.DecodeRenderDocCaptureReport(Json.Parse("""{"path":"","frame":1,"sceneGeneration":0}""")) is null,
            "RenderDoc report refuses empty path");
        var req = new RenderDocCaptureRequest("C:/temp/shot", "Bistro", false);
        var reqParams = JsonValue.NewObject().Set("request", Codec.Encode(req));
        LiveAssetSuite.WithPeer(t, asset, _ => JsonValue.NewObject().Set("error", JsonValue.NewObject()
            .Set("code", JsonValue.String("BadRequest"))
            .Set("message", JsonValue.String("unknown method control.captureRenderDoc"))),
            client => t.Check(client.Control.CaptureRenderDoc(req).Error == RenderDocCaptureError.Unsupported,
                "legacy Runtime without control.captureRenderDoc maps cleanly to Unsupported"),
            exact: ("control.captureRenderDoc", reqParams));
        LiveAssetSuite.WithPeer(t, asset, _ => JsonValue.NewObject().Set("result",
            JsonValue.NewObject().Set("err", JsonValue.String("NotAttached"))),
            client => t.Check(client.Control.CaptureRenderDoc(req).Error == RenderDocCaptureError.NotAttached,
                "unattached Runtime refusal maps cleanly to NotAttached"),
            exact: ("control.captureRenderDoc", reqParams));
        LiveAssetSuite.WithPeer(t, asset, _ => JsonValue.NewObject().Set("result",
            JsonValue.NewObject().Set("ok", Codec.Encode(new RenderDocCaptureReport("C:/temp/shot_frame9.rdc", 9, 2)))),
            client => t.Check(client.Control.CaptureRenderDoc(req).Report is { Path: "C:/temp/shot_frame9.rdc", Frame: 9, SceneGeneration: 2 },
                "attached Runtime capture reply decodes exact path, frame, and scene generation"),
            exact: ("control.captureRenderDoc", reqParams));
    }

    private static void GiControlEdges(TestContext t)
    {
        var asset = AssetGuid.Parse("52052052-0002-4052-8052-000000000002");
        var legacy = new RuntimeStatus(false, 0, asset, 4);
        t.Check(Codec.DecodeStatus(Codec.Encode(legacy))?.SupportsGiDebugView == false,
            "old Runtime status decodes SupportsGiDebugView as false");
        t.Check(Codec.DecodeStatus(Codec.Encode(legacy with { SupportsGiDebugView = true }))?.SupportsGiDebugView == true,
            "Runtime status round-trips SupportsGiDebugView");
        t.Check(Codec.DecodeSetGiViewRequest(Json.Parse("""{"debugView":5,"extra":1}""")) is null,
            "SetGiViewRequest refuses unknown fields");
        var req = new SetGiViewRequest(6u, 4u);
        var reqParams = JsonValue.NewObject().Set("request", Codec.Encode(req));
        var sample = new GiState(true, 4u, 3u, 1u, 6u, 0x1Fu, 19519232UL, 31327488UL, 128u, 101914u, 40492u, 128u, 128u, 512u, 32768u, 0u);
        LiveAssetSuite.WithPeer(t, asset, _ => JsonValue.NewObject().Set("error", JsonValue.NewObject()
            .Set("code", JsonValue.String("BadRequest"))
            .Set("message", JsonValue.String("unknown method control.giState"))),
            client => t.Check(client.Control.GiState().Error == GiControlError.Unsupported,
                "legacy Runtime without control.giState maps cleanly to Unsupported"),
            exact: ("control.giState", JsonValue.NewObject()));
        LiveAssetSuite.WithPeer(t, asset, _ => JsonValue.NewObject().Set("result",
            JsonValue.NewObject().Set("ok", Codec.Encode(sample))),
            client => t.Check(client.Control.SetGiView(req).Value == sample,
                "control.setGiView decodes exact GiState snapshot"),
            exact: ("control.setGiView", reqParams));
    }

    private static void PlaytestEdges(TestContext t)
    {
        const string start = """{"worldMatrix":[1,0,0,0,0,1,0,0,0,0,1,0,0,2,5,1],"fovYRadians":1,"nearZ":0.1,"farZ":100}""";
        var live = Json.Parse("""{"result":{"ok":{"phase":"Playing","intent":7,"generation":2,"sequence":0,"marker":1,"start":""" + start + "}}}");
        t.Check(Codec.DecodePlaytestReply(live)?.Value is { Phase: PlaytestPhase.Playing, Intent: 7, Generation: 2, Marker: 1 },
            "hosted play accepts only a typed presentation receipt");
        live.Find("result")!.Find("ok")!.Set("marker", JsonValue.Null());
        t.Check(Codec.DecodePlaytestReply(live) is null, "a playing reply without a presentation marker is malformed");
        var compatibility = Json.Parse("""{"error":{"code":"BadRequest","message":"unknown method control.playtestView"}}""");
        t.Check(Codec.DecodePlaytestReply(compatibility)?.Error == PlaytestError.Unsupported,
            "old host refusal maps to Unsupported");
    }

    private static void SourceWitnessEdges(TestContext t)
    {
        const string id = "7d57fb5c-67bd-4a2c-83ed-77aa122cfe02";
        string prefix = $$$"""{"documentId":"{{{id}}}","documentRevision":2,"lastPersistedRevision":1,"dirty":true,"scene":"{{{id}}}","source":"scene.scene.txt","provenance":"HandAuthored" """.TrimEnd();
        string digest = new('a', 64);
        var legacy = Json.Parse(prefix + "}");
        var proof = Json.Parse(prefix + ",\"sourceFingerprint\":\"" + digest + "\"}");
        foreach (bool black in new[] { false, true })
        {
            string sky = black ? "black" : "default";
            var skyState = Codec.DecodeDocumentState(Json.Parse(prefix + ",\"skyBackground\":\"" + sky + "\"}"));
            t.Check(skyState?.BlackSkyBackground == black && skyState.Environment is null, "exact sky opt-in");
            var set = new A.SetSceneSkyBackground(skyState!.Token, black);
            t.Check(Codec.DecodeAuthoringCommand(Codec.Encode(set)) == set, "sky edit round trip");
        }
        t.Check(Codec.DecodeDocumentState(Json.Parse(prefix + ",\"skyBackground\":\"Black\"}")) is null,
            "noncanonical sky choice refused");
        t.Check(Codec.DecodeDocumentState(legacy) is { SourceFingerprint: null, BlackSkyBackground: null }, "legacy document state stays unchanged");
        t.Check(Codec.DecodeDocumentState(proof, true) is { Dirty: true } state && state.SourceFingerprint == digest,
            "opt-in accepts a retained witness on a dirty document");
        t.Check(Codec.DecodeDocumentState(proof) is null && Codec.DecodeDocumentState(legacy, true) is null,
            "fingerprint shape depends on the opt-in");
        t.Check(Codec.DecodeDocumentState(Json.Parse(prefix + ",\"sourceFingerprint\":null}"), true) is not null,
            "null witness remains available as an explicit result");
        t.Check(Codec.DecodeDocumentState(Json.Parse(prefix + ",\"sourceFingerprint\":\"" + digest.ToUpperInvariant() + "\"}"), true) is null,
            "noncanonical digest refused");
        var refusal = Json.Parse("""{"error":{"code":"BadRequest","message":"malformed or missing expected empty parameters or withEnvironment"}}""");
        t.Equal(A.DocumentError.Unsupported, Codec.DocumentRpcRefusal(refusal, "authoring.documentState", true),
            "the old host's parameter refusal is a capability boundary");
        var olderRefusal = Json.Parse("""{"error":{"code":"BadRequest","message":"malformed or missing expected empty parameters"}}""");
        t.Equal(A.DocumentError.Unsupported, Codec.DocumentRpcRefusal(olderRefusal, "authoring.documentState", true),
            "a host from before the environment opt-in also reports Unsupported");
    }

    private static void ViewportRectangleEdges(TestContext t)
    {
        var asset = AssetGuid.Parse("52052052-0002-4052-8052-000000000002");
        var camera = new ViewportCamera([1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,5,1], 1, 0.125f, 100);
        var request = new ViewportRectangleRequest(new(4, 3), camera, 160, 90, new(12, 13, 41, 42));
        JsonValue Basis() => Codec.Encode(request);
        t.Check(Codec.DecodeViewportRectangleRequest(Basis())?.SameBasis(request) == true, "rectangle request round-trips");
        t.Check(Codec.DecodeViewportRectangleRequest(Basis().Set("unknown", JsonValue.Bool(false))) is null,
            "rectangle request refuses unknown members");
        var invalid = request with { Width = request.Rectangle.Right };
        t.Check(Codec.DecodeViewportRectangleRequest(Codec.Encode(invalid)) is null, "outside right edge is refused");
        var empty = Basis().Set("nodes", JsonValue.NewArray());
        t.Check(Codec.DecodeViewportRectanglePick(empty, request)?.Nodes.Count == 0, "valid empty rectangle reply");
        var older = request with { Stamp = new(4, 2) };
        t.Check(Codec.DecodeViewportRectanglePick(empty, older) is null, "rectangle reply proves the requested revision");
        var node = Codec.Encode(EntityGuid.Parse("52052052-0001-4052-8052-000000000001"));
        var repeat = JsonValue.NewArray().Push(node).Push(node);
        t.Check(Codec.DecodeViewportRectanglePick(Basis().Set("nodes", repeat), request) is null, "rectangle reply refuses duplicate GUIDs");
        var legacy = new RuntimeStatus(false, 0, asset, 4);
        t.Check(Codec.DecodeStatus(Codec.Encode(legacy))?.SupportsViewportRectanglePick == false,
            "old Runtime status decodes without rectangle support");
        t.Check(Codec.DecodeStatus(Codec.Encode(legacy with { SupportsViewportRectanglePick = true }))
            ?.SupportsViewportRectanglePick == true, "new Runtime advertises the optional capability");
        LiveAssetSuite.WithPeer(t, asset, _ => JsonValue.NewObject().Set("error", JsonValue.NewObject()
            .Set("code", JsonValue.String("BadRequest"))
            .Set("message", JsonValue.String("unknown method control.pickViewportRectangle"))),
            client => t.Check(client.Control.PickViewportRectangle(request).Error?.Code == ViewportVisibilityError.Unsupported &&
                client.Failure is null, "old Runtime refusal preserves the SDK connection"),
            exact: ("control.pickViewportRectangle", Basis()));
    }

    private static void GlassEdges(TestContext t)
    {
        var entity = EntityGuid.Parse("52052052-0001-4052-8052-000000000001");
        var asset = AssetGuid.Parse("52052052-0002-4052-8052-000000000002");
        var observation = new GlassObservation(new A.DocumentToken(entity, 7), new A.ApplyId(entity.Value), 4,
            new ViewportCamera([1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,5,1], 1, 0.1f, 100), new(960, 540), 481, 270, new(4, 3));
        var request = new GlassDiagnosticRequest(observation, new(entity, asset, asset), "D:/normal.png", "D:/alpha.png");
        var wire = Codec.Encode(request);
        t.Check(Codec.DecodeGlassDiagnosticRequest(wire)?.Observation.Matches(observation) == true, "glass observation round-trips");
        t.Check(Codec.DecodeGlassObservation(Codec.Encode(observation with { X = 960 })) is null, "outside pixel rejected");
        t.Check(Codec.DecodeGlassObservation(Codec.Encode(observation with { Viewport = new(5, 3) })) is null, "stale viewport rejected");
        t.Check(Codec.DecodeMaterialDiagnosticRequest(wire) is null, "old pair rejects glass request shape");
        var status = new RuntimeStatus(false, 0, asset, 4) { SupportsGlassDiagnosticCapture = true };
        t.Check(Codec.DecodeStatus(Codec.Encode(status))?.SupportsGlassDiagnosticCapture == true, "glass capability round-trips");
        t.Check(Codec.DecodeStatus(Codec.Encode(status).Set("supportsGlassDiagnosticCapture", JsonValue.Number(1UL)))
            ?.SupportsGlassDiagnosticCapture == false, "non-boolean capability does not enable glass");
        LiveAssetSuite.WithPeer(t, asset, _ => JsonValue.NewObject()
            .Set("result", Codec.Encode(status with { SupportsGlassDiagnosticCapture = false })),
            client => t.Check(client.Control.CaptureGlassDiagnostic(request).Error == RenderLookCaptureError.Unsupported,
                "glass refuses old Runtime before send"), exact: ("control.status", JsonValue.NewObject()));
        LiveAssetSuite.WithPeer(t, asset, method => method == "control.status"
            ? JsonValue.NewObject().Set("result", Codec.Encode(status)) : null, client =>
            {
                var failure = t.Throws<RemoteException>(() => client.Control.CaptureGlassDiagnostic(request),
                    "sent glass capture with lost receipt");
                t.Check(failure?.Error == RemoteError.Disconnected &&
                    failure.Message.Contains("outcome unknown", StringComparison.Ordinal) &&
                    failure.Message.Contains(request.BlendAlphaPath, StringComparison.Ordinal),
                    "lost glass receipt retains disconnect error and exact output paths");
            }, exact: ("control.captureGlassDiagnostic", wire));
    }

    private static void NormalRoughnessEdges(TestContext t)
    {
        var entity = EntityGuid.Parse("52052052-0001-4052-8052-000000000001");
        var asset = AssetGuid.Parse("52052052-0002-4052-8052-000000000002");
        var request = new NormalRoughnessDiagnosticRequest(new A.DocumentToken(entity, 7), new A.ApplyId(entity.Value), 4,
            new ViewportCamera([1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,5,1], 1, 0.1f, 100), new(960, 540),
            new(entity, asset, asset), "D:/shaded.png", "D:/normal.png", "D:/roughness.png");
        var wire = Codec.Encode(request);
        t.Check(Codec.DecodeNormalRoughnessDiagnosticRequest(wire)?.RoughnessPath == request.RoughnessPath,
            "triplet has an exact three-output request");
        t.Check(Codec.DecodeMaterialDiagnosticRequest(wire) is null,
            "the existing material pair rejects the triplet wire shape");

        var status = new RuntimeStatus(false, 0, asset, request.Generation)
        {
            SupportsNormalRoughnessDiagnosticCapture = true,
        };
        t.Check(Codec.DecodeStatus(Codec.Encode(status))?.SupportsNormalRoughnessDiagnosticCapture == true,
            "triplet capability round-trips");
        var bad = Codec.Encode(status).Set("supportsNormalRoughnessDiagnosticCapture", JsonValue.String("true"));
        t.Check(Codec.DecodeStatus(bad)?.SupportsNormalRoughnessDiagnosticCapture == false,
            "non-boolean capability remains unsupported");

        LiveAssetSuite.WithPeer(t, asset, _ => JsonValue.NewObject()
            .Set("result", Codec.Encode(status with { SupportsNormalRoughnessDiagnosticCapture = false })),
            client => t.Check(client.Control.CaptureNormalRoughnessDiagnostic(request).Error == RenderLookCaptureError.Unsupported,
                "older Runtime refuses before capture"), exact: ("control.status", JsonValue.NewObject()));
        LiveAssetSuite.WithPeer(t, asset, method => method == "control.status"
            ? JsonValue.NewObject().Set("result", Codec.Encode(status)) : null, client =>
            {
                var failure = t.Throws<RemoteException>(() => client.Control.CaptureNormalRoughnessDiagnostic(request),
                    "sent diagnostic capture with a lost response");
                t.Check(failure?.Error == RemoteError.Disconnected &&
                    failure.Message.Contains("outcome unknown", StringComparison.Ordinal) &&
                    failure.Message.Contains("all three output paths", StringComparison.Ordinal),
                    "lost triplet preserves connection error and gives output-check guidance");
            }, exact: ("control.captureNormalRoughnessDiagnostic", wire));
    }

    private static void MetallicEnvironmentEdges(TestContext t)
    {
        var entity = EntityGuid.Parse("52052052-0001-4052-8052-000000000001");
        var asset = AssetGuid.Parse("52052052-0002-4052-8052-000000000002");
        var request = new MetallicEnvironmentDiagnosticRequest(new A.DocumentToken(entity, 7), new A.ApplyId(entity.Value), 4,
            new ViewportCamera([1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,5,1], 1, 0.1f, 100), new(960, 540),
            new(entity, asset, asset), "D:/normal.png", "D:/control.png", "D:/metallic.png");
        var wire = Codec.Encode(request);
        var status = new RuntimeStatus(false, 0, asset, request.Generation)
        {
            SupportsMetallicEnvironmentDiagnosticCapture = true
        };
        foreach (var unsupported in new[] { Codec.Encode(status with { SupportsMetallicEnvironmentDiagnosticCapture = false }),
                     Codec.Encode(status).Set("supportsMetallicEnvironmentDiagnosticCapture", JsonValue.String("true")) })
        {
            LiveAssetSuite.WithPeer(t, asset, _ => JsonValue.NewObject().Set("result", unsupported),
                client => t.Check(client.Control.CaptureMetallicEnvironmentDiagnostic(request).Error == RenderLookCaptureError.Unsupported,
                    "missing or invalid metallic capability refuses before send"), exact: ("control.status", JsonValue.NewObject()));
        }

        foreach (var error in new[] { RemoteError.Disconnected, RemoteError.ProtocolError })
        {
            LiveAssetSuite.WithPeer(t, asset, method => method == "control.status"
                ? JsonValue.NewObject().Set("result", Codec.Encode(status))
                : error == RemoteError.ProtocolError ? Json.Parse("""{"result":{"ok":{"captures":[]}}}""") : null,
                client =>
                {
                    var failure = t.Throws<RemoteException>(() => client.Control.CaptureMetallicEnvironmentDiagnostic(request),
                        "sent metallic capture lacks a valid receipt");
                    t.Check(failure?.Error == error && failure.Message.Contains("outcome unknown", StringComparison.Ordinal) &&
                        new[] { request.NormalPath, request.WithoutTargetEnvironmentSpecularPath, request.MetallicPath }
                            .All(path => failure.Message.Contains(path, StringComparison.Ordinal)),
                        "uncertain metallic capture retains the original category and all three output paths");
                }, exact: ("control.captureMetallicEnvironmentDiagnostic", wire));
        }
    }

    private static void RecoveryEdges(TestContext t)
    {
        var id = EntityGuid.Parse("52052052-0001-4052-8052-000000000001");
        var token = new A.DocumentToken(EntityGuid.Parse("52052052-0002-4052-8052-000000000002"), 7);
        var view = Json.Parse("""
            {"capture":"Idle","protectedRevision":null,
             "copy":{"id":"52052052-0001-4052-8052-000000000001","revision":3,"capturedUnixSeconds":200,"pending":true},
             "preview":{"source":"Changed","copyNodes":4,"sourceNodes":3,"sourceLines":["saved"],"copyLines":["checkpoint"],"truncated":true}}
            """);
        t.Check(Codec.DecodeRecoveryStatus(view, id)?.Preview is { Source: A.RecoverySource.Changed, Truncated: true },
            "recovery preview keeps the source conflict and exact copy identity");
        t.Check(Codec.DecodeRecoveryStatus(view, null) is null && Codec.DecodeRecoveryStatus(view, token.DocumentId) is null,
            "recovery rejects unsolicited previews or mixed copy IDs");
        view.Find("preview")!.Set("copyLines", JsonValue.NewArray().Push(JsonValue.String(new string('x', 257))));
        t.Check(Codec.DecodeRecoveryStatus(view, id) is null, "recovery rejects an oversized excerpt");
        var receipt = Json.Parse("""
            {"copyId":"52052052-0001-4052-8052-000000000001","document":{"documentId":"52052052-0003-4052-8052-000000000003",
             "documentRevision":8,"lastPersistedRevision":7,"scene":"52052052-0004-4052-8052-000000000004",
             "source":"fixture.scene.txt","provenance":"HandAuthored","dirty":true}}
            """);
        t.Check(Codec.DecodeRecoveryReceipt(receipt, token, id, restoring: true) is not null &&
                Codec.DecodeRecoveryReceipt(receipt, token, id, restoring: false) is null,
            "restore receipts require a fresh dirty document and discard receipts require the original token");
        t.Check(Codec.RecoveryRpcRefusal(Json.Parse("""
            {"error":{"code":"BadRequest","message":"unknown method authoring.recoveryStatus"}}
            """), "authoring.recoveryStatus") == A.RecoveryError.Unsupported,
            "old host refusal stays distinct from an unknown recovery result");
        var parameters = JsonValue.NewObject().Set("expected", Codec.Encode(token)).Set("copyId", Codec.Encode(id));
        foreach (bool lost in new[] { true, false })
        {
            LiveAssetSuite.WithPeer(t, AssetGuid.Parse("52052052-0004-4052-8052-000000000004"),
                method => lost ? null : JsonValue.NewObject().Set("result", Codec.Ok(JsonValue.NewObject())),
                client =>
                {
                    var failure = t.Throws<RemoteException>(() => client.Authoring.RestoreRecovery(token, id),
                        "a lost or malformed recovery response reports unknown");
                    t.Check(failure?.Error == (lost ? RemoteError.Disconnected : RemoteError.ProtocolError) &&
                        failure.Message.Contains("outcome unknown", StringComparison.Ordinal) &&
                        failure.Message.Contains(id.ToString(), StringComparison.Ordinal),
                        "recovery retains its original transport category, exact copy and explicit check guidance");
                }, exact: ("authoring.restoreRecovery", parameters));
        }
    }

    // Plan 0066 P2: the overlay vectors decode to exact C# values; a step request without withOverlay (an older
    // client's) decodes to false; malformed overlays are refused as overlayFromJson refuses them.
    private static void OverlayEdges(TestContext t, Dictionary<string, JsonValue> wires)
    {
        var entity = EntityGuid.Parse("58005800-0000-4000-8000-0000000000b1");
        ViewportOverlay empty = Codec.DecodeViewportOverlay(wires["overlay.empty"])!;
        t.Check(empty.Selection.Count == 0 && empty.Groups.Count == 0, "overlay.empty: nothing selected, no groups");
        ViewportOverlay selected = Codec.DecodeViewportOverlay(wires["overlay.selection"])!;
        t.Check(selected.Selection.Count == 2 && selected.Selection[0] == entity && selected.Groups.Count == 0,
                "overlay.selection: two entities, no groups");
        OverlayGroup world = Codec.DecodeViewportOverlay(wires["overlay.world"])!.Groups[0];
        t.Check(world.Anchor is null, "overlay.world: a world group has no anchor");
        t.Equal(new OverlaySegment(Vector3.Zero, new Vector3(1.0f, 0.5f, -2.25f), new OverlayColor(1.0f, 0.25f, 0.0f, 1.0f),
                                   OverlayDepth.Tested, 2.0f), world.Segments[0], "overlay.world: the first segment");
        t.Equal(OverlayDepth.OnTop, world.Segments[1].Depth, "overlay.world: the second segment is on top");
        t.Equal(new OverlayTriangle(Vector3.Zero, Vector3.UnitX, Vector3.UnitY, new OverlayColor(0.2f, 0.4f, 0.6f, 0.75f)),
                world.Triangles[0], "overlay.world: the triangle");
        t.Equal(new OverlayPoint(new Vector3(0.1f, 0.2f, 0.3f), new OverlayColor(1, 1, 1), OverlayDepth.OnTop, 6.5f),
                world.Points[0], "overlay.world: the point");
        ViewportOverlay both = Codec.DecodeViewportOverlay(wires["overlay.screen_constant"])!;
        t.Equal<OverlayAnchor?>(new OverlayAnchor(new Vector3(1.5f, -2.0f, 4.0f), 96.0f), both.Groups[1].Anchor,
                                "overlay.screen_constant: the anchor");
        t.Check(both.Groups[1].Segments.Count == 3, "overlay.screen_constant: three axes");
        var gizmo = new OverlayGroup(new OverlayAnchor(new Vector3(1.5f, -2.0f, 4.0f), 96.0f),
            new[]
            {
                new OverlaySegment(Vector3.Zero, Vector3.UnitX, new OverlayColor(1, 0, 0), OverlayDepth.OnTop, 3.0f),
                new OverlaySegment(Vector3.Zero, Vector3.UnitY, new OverlayColor(0, 1, 0), OverlayDepth.OnTop, 3.0f),
                new OverlaySegment(Vector3.Zero, Vector3.UnitZ, new OverlayColor(0, 0, 1), OverlayDepth.OnTop, 3.0f),
            },
            Array.Empty<OverlayTriangle>(), Array.Empty<OverlayPoint>());
        t.Check(W(Codec.Encode(new ViewportOverlay(new[] { entity }, new[] { world, gizmo }))) == W(wires["overlay.screen_constant"]),
                "a hand-built overlay encodes to overlay.screen_constant's bytes");
        t.Equal(new StepRequest(2, "D:/shots/overlay.png", true), Codec.DecodeStepRequest(wires["step.with_overlay"]),
                "step.with_overlay: withOverlay true");
        t.Equal(new StepRequest(1), Codec.DecodeStepRequest(Json.Parse("{\"frames\":1,\"image\":null}")),
                "a step request without withOverlay: false");
        t.Check(Codec.DecodeStepRequest(Json.Parse("{\"frames\":1,\"image\":null,\"withOverlay\":1}")) is null,
                "refused a step request whose withOverlay is not a bool");

        const string group = "{\"anchor\":null,\"segments\":[],\"triangles\":[],\"points\":[]}";
        string[] bad =
        {
            "{\"selection\":[]}", "{\"groups\":[]}", "[]", "{\"selection\":[1],\"groups\":[]}",
            "{\"selection\":[\"58005800-0000-4000-8000-0000000000B1\"],\"groups\":[]}",
            "{\"selection\":[],\"groups\":[{\"segments\":[],\"triangles\":[],\"points\":[]}]}",
            "{\"selection\":[],\"groups\":[{\"anchor\":{\"position\":[0,0,0]},\"segments\":[],\"triangles\":[],\"points\":[]}]}",
            "{\"selection\":[],\"groups\":[{\"anchor\":null,\"segments\":[],\"triangles\":[]}]}",
            "{\"selection\":[],\"groups\":[{\"anchor\":null,\"segments\":[{\"a\":[0,0,0],\"b\":[1,0,0],\"color\":[1,1,1],\"depth\":\"Tested\",\"width\":1}],\"triangles\":[],\"points\":[]}]}",
            "{\"selection\":[],\"groups\":[{\"anchor\":null,\"segments\":[{\"a\":[0,0,0],\"b\":[1,0,0],\"color\":[1,1,1,1],\"depth\":\"Behind\",\"width\":1}],\"triangles\":[],\"points\":[]}]}",
            "{\"selection\":[],\"groups\":[{\"anchor\":null,\"segments\":[],\"triangles\":[],\"points\":[{\"p\":[0,0,0],\"color\":[1,1,1,1],\"depth\":\"OnTop\",\"size\":\"4\"}]}]}",
            "{\"selection\":[],\"groups\":[{\"anchor\":null,\"segments\":[],\"triangles\":[],\"points\":[{\"p\":[0,0,1e39],\"color\":[1,1,1,1],\"depth\":\"OnTop\",\"size\":4}]}]}",
        };
        foreach (string text in bad)
        {
            t.Check(Codec.DecodeViewportOverlay(Json.Parse(text)) is null, "refused overlay " + text);
        }
        t.Check(Codec.DecodeViewportOverlay(Json.Parse("{\"selection\":[],\"groups\":[" + group + "]}")) is not null,
                "an empty world group decodes");
        t.Throws<ArgumentException>(
            () => Codec.Encode(new ViewportOverlay(Array.Empty<EntityGuid>(),
                new[] { OverlayGroup.World(points: new[] { new OverlayPoint(new Vector3(float.NaN, 0, 0), new OverlayColor(1, 1, 1)) }) })),
            "a non-finite overlay float has no JSON form");
    }

    // Decodes `wire` as `type` and re-encodes it; null if it does not decode.
    private static void ApplyOutcomeEdges(TestContext t, Dictionary<string, JsonValue> wires)
    {
        A.ApplyReceipt receipt = Codec.DecodeApplyReceipt(wires["apply.receipt"])!;
        t.Equal(ulong.MaxValue, receipt.DocumentRevision, "apply receipt revision preserves UInt64");
        A.ApplySnapshot applied = Codec.DecodeApplySnapshot(wires["apply.status.applied"])!;
        t.Check(applied.Request?.Generation == ulong.MaxValue && applied.Projection?.Receipt == receipt, "applied snapshot preserves identity and full generation");
        t.Check(Codec.DecodeApplySnapshot(wires["apply.status.empty"])?.CurrentDocumentRevision is null, "before open/acceptance fields are null");
        var malformed = Codec.Encode(new A.ApplyRecord(receipt, A.ApplyState.Pending, Generation: 1));
        t.Check(Codec.DecodeApplyRecord(malformed) is null, "pending rejects a terminal payload");
        t.Check(Codec.DecodeApplyRecord(Codec.Encode(new A.ApplyRecord(receipt, A.ApplyState.Failed))) is null, "failed requires a closed error");
        t.Check(Codec.DecodeApplyReceipt(Json.Parse("{\"id\":\"00000000-0000-0000-0000-000000000000\",\"documentRevision\":1}")) is null, "nil apply id refused");
        t.Check(!A.ApplyId.TryParse("AAAAAAAA-0000-4000-8000-000000000001", out _), "uppercase apply id refused");
        t.Check(Codec.DecodeApplyLookupError(JsonValue.String("NotAnError")) is null, "closed lookup error names");
    }

    private static string? RoundTrip(string type, JsonValue wire)
    {
        switch (type)
        {
            case "PropertyValue": return Codec.DecodePropertyValue(wire) is PropertyValue v ? W(Codec.Encode(v)) : null;
            case "Address": return Codec.DecodeAddress(wire) is PropertyAddress a ? W(Codec.Encode(a)) : null;
            case "Command": return Codec.DecodeCommand(wire) is Command c ? W(Codec.Encode(c)) : null;
            case "Event": return Codec.DecodeEvent(wire) is Event e ? W(Codec.Encode(e)) : null;
            case "Failure": return Codec.DecodeFailure(wire) is CommandFailure f ? W(Codec.Encode(f)) : null;
            case "TransactionTicket":
                return Codec.DecodeTransactionTicket(wire) is TransactionTicket tt ? W(Codec.Encode(tt)) : null;
            case "Filter": return Codec.DecodeFilter(wire) is EventFilter filter ? W(Codec.Encode(filter)) : null;
            case "RuntimeStatus": return Codec.DecodeStatus(wire) is RuntimeStatus s ? W(Codec.Encode(s)) : null;
            case "GlassObservation": return Codec.DecodeGlassObservation(wire) is { } observation
                ? Json.Write(Codec.Encode(observation)) : null;
            case "GlassDiagnosticRequest": return Codec.DecodeGlassDiagnosticRequest(wire) is { } glass
                ? Json.Write(Codec.Encode(glass)) : null;
            case "NormalRoughnessDiagnosticRequest": return Codec.DecodeNormalRoughnessDiagnosticRequest(wire) is { } request
                ? W(Codec.Encode(request)) : null;
            case "MetallicEnvironmentDiagnosticRequest": return Codec.DecodeMetallicEnvironmentDiagnosticRequest(wire) is { } metallic
                ? W(Codec.Encode(metallic)) : null;
            case "StepRequest": return Codec.DecodeStepRequest(wire) is StepRequest r ? W(Codec.Encode(r)) : null;
            case "FrameReport": return Codec.DecodeFrameReport(wire) is FrameReport fr ? W(Codec.Encode(fr)) : null;
            case "RenderDocCaptureRequest":
                return Codec.DecodeRenderDocCaptureRequest(wire) is RenderDocCaptureRequest rdcReq ? W(Codec.Encode(rdcReq)) : null;
            case "RenderDocCaptureReport":
                return Codec.DecodeRenderDocCaptureReport(wire) is RenderDocCaptureReport rdcRep ? W(Codec.Encode(rdcRep)) : null;
            case "RenderDocCaptureError":
                return Codec.DecodeRenderDocCaptureError(wire) is RenderDocCaptureError rdcErr ? W(Codec.EncodeRenderDocCaptureError(rdcErr)) : null;
            case "GiState":
                return Codec.DecodeGiState(wire) is GiState gs ? W(Codec.Encode(gs)) : null;
            case "SetGiViewRequest":
                return Codec.DecodeSetGiViewRequest(wire) is SetGiViewRequest gvReq ? W(Codec.Encode(gvReq)) : null;
            case "GiControlError":
                return Codec.DecodeGiControlError(wire) is GiControlError gErr ? W(Codec.EncodeGiControlError(gErr)) : null;
            case "DiagnosticBatch":
                return Codec.DecodeDiagnosticBatch(wire) is DiagnosticBatch d ? W(Codec.Encode(d)) : null;
            case "Schema": return Codec.DecodeSchema(wire) is List<SchemaType> schema ? W(Codec.EncodeSchema(schema)) : null;
            case "ViewportCamera":
                return Codec.DecodeViewportCamera(wire) is ViewportCamera camera ? W(Codec.Encode(camera)) : null;
            case "ViewportNavigation":
                return Codec.DecodeViewportNavigation(wire) is ViewportNavigation navigation ? W(Codec.Encode(navigation)) : null;
            case "Ray": return Codec.DecodeRay(wire) is Ray ray ? W(Codec.Encode(ray)) : null;
            case "RayHit": return Codec.DecodeRayHit(wire) is RayHit hit ? W(Codec.Encode(hit)) : null;
            // Plan 0066 P2: the Viewport overlay (section 6.6).
            case "ViewportOverlay":
                return Codec.DecodeViewportOverlay(wire) is ViewportOverlay overlay ? W(Codec.Encode(overlay)) : null;
            case "SessionFile":
                return SessionFile.TryParse(W(wire), out SessionInfo? session, out _)
                    ? SessionFile.Format(session!).TrimEnd('\n')
                    : null;
            // Plan 0065 P6: the authoring values (section 6.8).
            case "SceneAddress": return Codec.DecodeSceneAddress(wire) is A.SceneAddress sa ? W(Codec.Encode(sa)) : null;
            case "AuthoringCommand":
                return Codec.DecodeAuthoringCommand(wire) is A.Command ac ? W(Codec.Encode(ac)) : null;
            case "AuthoringEvent": return Codec.DecodeAuthoringEvent(wire) is A.Event ae ? W(Codec.Encode(ae)) : null;
            case "AuthoringFilter":
                return Codec.DecodeAuthoringFilter(wire) is A.EventFilter af ? W(Codec.Encode(af)) : null;
            case "AuthoringFailure":
                return Codec.DecodeAuthoringFailure(wire) is A.CommandFailure fail ? W(Codec.Encode(fail)) : null;
            case "Document": return Codec.DecodeDocumentInfo(wire) is A.DocumentInfo doc ? W(Codec.Encode(doc)) : null;
            case "AssetSummary": return Codec.DecodeAssetSummary(wire) is {} summary ? W(Codec.Encode(summary)) : null;
            case "ApplyReceipt": return Codec.DecodeApplyReceipt(wire) is {} receipt ? W(Codec.Encode(receipt)) : null;
            case "ApplySnapshot": return Codec.DecodeApplySnapshot(wire) is {} snapshot ? W(Codec.Encode(snapshot)) : null;
            case "ApplyLookupError": return Codec.DecodeApplyLookupError(wire) is {} unknown ? W(Codec.Encode(unknown)) : null;
            case "CreatedScene": return Codec.DecodeCreatedScene(wire) is {} scene ? W(Codec.Encode(scene)) : null;
            case "CreateSceneError": return Codec.DecodeCreateSceneError(wire) is {} createError ? W(Codec.Encode(createError)) : null;
            case "SavedScene": return Codec.DecodeSavedScene(wire) is {} copy ? W(Codec.Encode(copy)) : null;
            case "SaveAsError": return Codec.DecodeSaveAsError(wire) is {} saveAsError ? W(JsonValue.String(saveAsError.ToString())) : null;
            case "AssetDetails": return Codec.DecodeAssetDetails(wire) is {} detail ? W(Codec.Encode(detail)) : null;
            case "AssetError": return Codec.DecodeAssetError(wire) is {} error ? W(Codec.Encode(error)) : null;
            case "ImportJob": return Codec.DecodeImportJob(wire) is {} imported ? W(Codec.Encode(imported)) : null;
            case "ImportStatus": return Codec.DecodeImportStatus(wire) is {} importStatus ? W(Codec.Encode(importStatus)) : null;
            case "RebuildJob": return Codec.DecodeRebuildJob(wire) is {} rebuild ? W(Codec.Encode(rebuild)) : null;
            case "RebuildStatus": return Codec.DecodeRebuildStatus(wire) is {} buildStatus ? W(Codec.Encode(buildStatus)) : null;
            case "NodeSummary": return Codec.DecodeNodeSummary(wire) is A.NodeSummary ns ? W(Codec.Encode(ns)) : null;
            case "AuthoringError":
                return Codec.DecodeAuthoringError(wire) is A.AuthoringError aerr ? W(Codec.Encode(aerr)) : null;
            case "OpenError": return Codec.DecodeOpenError(wire) is A.OpenError oe ? W(Codec.Encode(oe)) : null;
            case "SaveError": return Codec.DecodeSaveError(wire) is A.SaveError se ? W(Codec.Encode(se)) : null;
            case "ApplyError": return Codec.DecodeApplyError(wire) is A.ApplyError pe ? W(Codec.Encode(pe)) : null;
            case "AuthoringResult":
            {
                if (wire.Find("method") is not { IsString: true } method || wire.Find("result") is not JsonValue result) return null;
                return AuthoringResult(method.AsString, result) is JsonValue back
                    ? W(JsonValue.NewObject().Set("method", JsonValue.String(method.AsString)).Set("result", back))
                    : null;
            }
            case "Floats":
            {
                JsonValue output = JsonValue.NewArray();
                foreach (JsonValue item in wire.Items)
                {
                    if (Codec.DecodeFloat(item) is not float x) return null;
                    output.Push(Codec.EncodeFloat(x));
                }
                return W(output);
            }
            default: return null;
        }
    }

    private static string W(JsonValue value) => Json.Write(value);

    // An authoring.* result (section 5.1), decoded as AuthoringSession decodes it and re-encoded; null if malformed.
    private static JsonValue? AuthoringResult(string method, JsonValue result)
    {
        switch (method)
        {
            case "authoring.open": return Unit(result, v => Codec.DecodeOpenError(v) is A.OpenError e ? Codec.Encode(e) : null);
            case "authoring.apply": return Unit(result, v => Codec.DecodeApplyError(v) is A.ApplyError e ? Codec.Encode(e) : null);
            case "authoring.save": return Unit(result, v => Codec.DecodeSaveError(v) is A.SaveError e ? Codec.Encode(e) : null);
            case "authoring.document":
                return result.IsNull ? JsonValue.Null() : Codec.DecodeDocumentInfo(result) is A.DocumentInfo d ? Codec.Encode(d) : null;
            case "authoring.listNodes":
                return InBand(result, ok => Each(ok, v => Codec.DecodeNodeSummary(v) is A.NodeSummary n ? Codec.Encode(n) : null),
                              AuthoringErrorName);
            case "authoring.listComponents":
                return InBand(result, ok => Each(ok, v => Codec.DecodeTypeId(v) is TypeId c ? Codec.Encode(c) : null),
                              AuthoringErrorName);
            case "authoring.getProperty":
                return InBand(result, ok => Codec.DecodePropertyValue(ok) is PropertyValue p ? Codec.Encode(p) : null,
                              AuthoringErrorName);
            case "authoring.activeCamera":
                return InBand(result, ok => ok.IsNull ? JsonValue.Null() : Codec.DecodeEntity(ok) is EntityGuid c ? Codec.Encode(c) : null,
                              AuthoringErrorName);
            case "authoring.submit":
            case "authoring.subscribe":
                return Codec.DecodeUInt64(result) is ulong n2 ? JsonValue.Number(n2) : null;
            case "authoring.submitTransaction":
                return Codec.DecodeTransactionTicket(result) is TransactionTicket tt ? Codec.Encode(tt) : null;
            case "authoring.unsubscribe": return Unit(result, ConnectionErrorName);
            case "authoring.drainEvents":
                return InBand(result, ok => Each(ok, v => Codec.DecodeAuthoringEvent(v) is A.Event e ? Codec.Encode(e) : null),
                              ConnectionErrorName);
            case "authoring.drainFailures":
                return Each(result, v => Codec.DecodeAuthoringFailure(v) is A.CommandFailure f ? Codec.Encode(f) : null);
            default: return null;
        }
    }

    private static JsonValue? AuthoringErrorName(JsonValue v) => Codec.DecodeAuthoringError(v) is A.AuthoringError e ? Codec.Encode(e) : null;
    private static JsonValue? ConnectionErrorName(JsonValue v) => Codec.DecodeConnectionError(v) is ConnectionError e ? Codec.Encode(e) : null;

    private static JsonValue? InBand(JsonValue result, Func<JsonValue, JsonValue?> ok, Func<JsonValue, JsonValue?> err)
    {
        if (result.Find("ok") is JsonValue value) return ok(value) is JsonValue back ? Codec.Ok(back) : null;
        if (result.Find("err") is JsonValue name) return err(name) is JsonValue back ? Codec.Err(back) : null;
        return null;
    }

    private static JsonValue? Unit(JsonValue result, Func<JsonValue, JsonValue?> err) =>
        InBand(result, ok => ok.IsNull ? JsonValue.Null() : null, err);

    private static JsonValue? Each(JsonValue list, Func<JsonValue, JsonValue?> item)
    {
        if (!list.IsArray) return null;
        JsonValue output = JsonValue.NewArray();
        foreach (JsonValue element in list.Items)
        {
            if (item(element) is not JsonValue back) return null;
            output.Push(back);
        }
        return output;
    }

    // Plan 0065 P6: the authoring vectors' exact C# values.
    private static void NodeNameEdges(TestContext t)
    {
        var node = EntityGuid.Parse("58005800-0000-4000-8000-0000000000b1");
        string boundary = new string('a', 251) + "😀";
        foreach (string name in new[] { "", "same", "  名 \"\\ ", boundary })
        {
            t.Check(A.NodeNames.IsValid(name), "valid exact name: " + name.Length);
            var command = new A.SetNodeName(node, name);
            t.Equal<A.Command?>(command, Codec.DecodeAuthoringCommand(Codec.Encode(command)), "rename command exact round trip");
            var evt = new A.NodeNameChanged(node, name);
            t.Equal<A.Event?>(evt, Codec.DecodeAuthoringEvent(Codec.Encode(evt)), "rename event exact round trip");
            var summary = new A.NodeSummary(node, null, name);
            t.Equal<A.NodeSummary?>(summary, Codec.DecodeNodeSummary(Codec.Encode(summary)), "named summary exact round trip");
        }
        foreach (string invalid in new[] { boundary + "a", "\0", "\n", "\u007f", "\u0085", "\u2028", "\u2029", "\ud800", "\udc00" })
            t.Check(!A.NodeNames.IsValid(invalid), "reject invalid UTF-8 domain or unpaired UTF-16");
        t.Throws<ArgumentException>(() => Codec.Encode(new A.SetNodeName(node, "\ud800")), "encoder refuses lone surrogate");
        string legacy = "{\"node\":\"" + node + "\",\"parent\":null}";
        t.Equal<A.NodeSummary?>(new A.NodeSummary(node, null), Codec.DecodeNodeSummary(Json.Parse(legacy)), "legacy missing name defaults empty");
        foreach (string value in new[] { "null", "17", "\"\\n\"", "\"" + new string('x',256) + "\"" })
            t.Check(Codec.DecodeNodeSummary(Json.Parse(legacy[..^1] + ",\"name\":" + value + "}")) is null,
                "present invalid summary name refused");
        t.Check((A.EventKind.All & A.EventKind.NodeNameChanged) != 0 && (int)A.EventKind.Applied == 256,
            "name kind appended without renumbering; all includes it");
    }

    private static void AuthoringEdges(TestContext t, Dictionary<string, JsonValue> wires)
    {
        var node = EntityGuid.Parse("52052052-0003-4052-8052-000000000003");
        var parent = EntityGuid.Parse("52052052-0001-4052-8052-000000000001");
        var other = EntityGuid.Parse("52052052-0002-4052-8052-000000000002");
        List<SchemaType> scene = Codec.DecodeSchema(wires["schema.scene"])!;
        SchemaType renderable = SchemaText.FindType(scene, "Renderable")!;
        t.Check(renderable.Fields[0].TargetAssetType == Atlantis.Gameplay.Assets.AssetType.Mesh &&
                renderable.Fields[1].TargetAssetType == Atlantis.Gameplay.Assets.AssetType.Material &&
                renderable.Fields[1].IsOptional, "authoring target declarations and material optionality");
        string encoded = Json.Write(wires["schema.scene"]);
        string legacy = encoded.Replace(",\"targetAssetType\":\"mesh\"", "")
                               .Replace(",\"targetAssetType\":\"material\"", "");
        t.Check(SchemaText.FindType(Codec.DecodeSchema(Json.Parse(legacy))!, "Renderable")!.Fields[0].TargetAssetType is null,
                "legacy schema omission remains unspecified");
        foreach (string invalid in new[] { "null", "7", "\"\"", "\"Mesh\"", "\"gltf_import\"" })
            t.Check(Codec.DecodeSchema(Json.Parse(encoded.Replace("\"targetAssetType\":\"mesh\"", "\"targetAssetType\":" + invalid))) is null,
                    "present invalid target type rejected " + invalid);
        var extra = Json.Parse(encoded);
        extra.Items[0].Find("fields")!.Items[0].Set("otherFutureMember", JsonValue.Bool(true));
        t.Check(Codec.DecodeSchema(extra) is not null, "unrelated member remains tolerated");
        extra.Items[0].Find("fields")!.Items[0].Set("targetAssetType", JsonValue.String("mesh"));
        t.Check(Codec.DecodeSchema(extra) is null, "annotation on unrelated field rejected");
        SchemaType light = SchemaText.FindType(scene, "Light")!;
        t.Check(light.Name == "asset_system::scene::Light", "the scene schema: Light is asset_system::scene::Light");
        t.Require(SchemaText.TryParsePath(scene, "Light.intensity", out TypeId lightId, out SchemaField? intensity, out _),
                  "the scene schema resolves Light.intensity");
        var address = new A.SceneAddress(node, lightId, intensity!.Id);
        t.Equal(address, Codec.DecodeSceneAddress(wires["authoring.address"]), "a scene address: node 3, Light, intensity");
        t.Equal<A.Command?>(new A.SetProperty(address, 4.5f), Codec.DecodeAuthoringCommand(wires["authoring.command.set"]),
                            "SetProperty");
        t.Equal<A.Command?>(
            new A.CreateNode(EntityGuid.Parse("58005800-0000-4000-8000-0000000000b1"), 2,
                             new[] { lightId, SchemaText.FindType(scene, "Camera")!.Id }),
            Codec.DecodeAuthoringCommand(wires["authoring.command.create"]), "CreateNode with a GUID, a position and two components");
        t.Equal<A.Command?>(new A.CreateNode(null, 0, Array.Empty<TypeId>()),
                            Codec.DecodeAuthoringCommand(wires["authoring.command.create.minted"]), "CreateNode, minted");
        t.Equal<A.Command?>(new A.SetParent(node, null), Codec.DecodeAuthoringCommand(wires["authoring.command.parent.root"]),
                            "SetParent to the root");
        var nameGuard = wires["authoring.command.name.guard"];
        t.Check(Codec.DecodeAuthoringCommand(nameGuard) is A.RequireNameBatchDocument { ExpectedDocument.DocumentRevision: 17 },
            "shared name guard uses the full document token");
        var extraNameGuard = Json.Parse(Json.Write(nameGuard));
        extraNameGuard.Find("expectedDocument")!.Set("extra", JsonValue.Bool(true));
        t.Check(Codec.DecodeAuthoringCommand(extraNameGuard) is null, "name guard rejects unrecognized document token members");
        var nameCapability = Json.Parse(Json.Write(wires["authoring.document"]));
        t.Check(Codec.DecodeDocumentInfo(nameCapability)?.SupportsGuardedNameTransactions == false,
            "a legacy descriptor keeps name writes unavailable");
        nameCapability.Set("supportsGuardedNameTransactions", JsonValue.String("true"));
        t.Check(Codec.DecodeDocumentInfo(nameCapability)?.SupportsGuardedNameTransactions == false,
            "malformed name capability preserves the descriptor without enabling guarded names");
        nameCapability.Set("supportsGuardedNameTransactions", JsonValue.Bool(true));
        t.Check(Codec.DecodeDocumentInfo(nameCapability)?.SupportsGuardedNameTransactions == true,
            "literal positive name capability is recognized");
        t.Equal<A.Command?>(new A.SetActiveCamera(other), Codec.DecodeAuthoringCommand(wires["authoring.command.camera"]),
                            "SetActiveCamera");
        t.Equal<A.Command?>(new A.SetActiveCamera(null), Codec.DecodeAuthoringCommand(wires["authoring.command.camera.none"]),
                            "SetActiveCamera none");
        t.Equal<A.Event?>(new A.Applied(3), Codec.DecodeAuthoringEvent(wires["authoring.event.applied"]), "Applied{3}");
        t.Equal<A.Event?>(new A.PropertyChanged(address, PropertyValue.Absent),
                          Codec.DecodeAuthoringEvent(wires["authoring.event.changed.absent"]), "PropertyChanged to absent");
        t.Equal<A.Event?>(new A.ParentChanged(node, parent), Codec.DecodeAuthoringEvent(wires["authoring.event.parent"]),
                          "ParentChanged");
        t.Equal<A.Event?>(new A.DocumentReopened(AssetGuid.Parse("52052052-00aa-4052-8052-0000000000aa")),
                          Codec.DecodeAuthoringEvent(wires["authoring.event.reopened"]), "DocumentReopened");
        t.Equal(new A.EventFilter(), Codec.DecodeAuthoringFilter(wires["authoring.filter.all"]), "the default filter retains the legacy kinds");
        t.Equal(new A.EventFilter(A.EventKind.AllWithSiblingOrder), Codec.DecodeAuthoringFilter(wires["authoring.filter.order"]),
            "the opt-in filter adds the order event");
        t.Equal(new A.EventFilter(A.EventKind.Applied), Codec.DecodeAuthoringFilter(wires["authoring.filter.applied"]),
                "an Applied-only filter");
        t.Equal(new A.EventFilter(A.EventKind.PropertyChanged | A.EventKind.ComponentAdded, node, lightId),
                Codec.DecodeAuthoringFilter(wires["authoring.filter.property"]), "a node and component filter");
        t.Equal(new A.CommandFailure(new CommandTicket(9), A.AuthoringError.ParentAcyclic),
                Codec.DecodeAuthoringFailure(wires["authoring.failure"]), "a refusal");
        t.Equal(new A.DocumentInfo(AssetGuid.Parse("52052052-00aa-4052-8052-0000000000aa"), A.Provenance.HandAuthored,
                                   "D:/Atlantis/assets/scenes/a \"b\" é.scene.txt", 5),
                Codec.DecodeDocumentInfo(wires["authoring.document"]), "a hand-authored document (escapes, non-ASCII)");
        t.Check(Codec.DecodeDocumentInfo(wires["authoring.document.guarded"])?.SupportsGuardedPropertyTransactions == true,
            "literal positive capability");
        var malformedCapability = Json.Parse(Json.Write(wires["authoring.document.guarded"]));
        t.Check(Codec.DecodeDocumentInfo(wires["authoring.document.guarded_transform"])?.SupportsGuardedTransformTransactions == true &&
            Codec.DecodeDocumentInfo(wires["authoring.document.guarded"])?.SupportsGuardedTransformTransactions == false,
            "Transform capability is independent");
        malformedCapability.Set("supportsGuardedTransformTransactions", JsonValue.String("true"));
        t.Check(Codec.DecodeDocumentInfo(malformedCapability)?.SupportsGuardedTransformTransactions == false,
            "malformed Transform capability is unavailable");
        t.Check(Codec.DecodeDocumentInfo(wires["authoring.document.guarded_duplicate"])?.SupportsGuardedDuplicateTransactions == true &&
            Codec.DecodeDocumentInfo(wires["authoring.document.guarded_transform"])?.SupportsGuardedDuplicateTransactions == false,
            "duplicate capability is independent");
        malformedCapability.Set("supportsGuardedDuplicateTransactions", JsonValue.String("true"));
        t.Check(Codec.DecodeDocumentInfo(malformedCapability)?.SupportsGuardedDuplicateTransactions == false,
            "malformed duplicate capability preserves the descriptor");
        malformedCapability.Set("supportsGuardedPropertyTransactions", JsonValue.String("true"));
        t.Check(Codec.DecodeDocumentInfo(malformedCapability)?.SupportsGuardedPropertyTransactions == false,
            "malformed capability does not invalidate a readable document");
        t.Equal(A.Provenance.Imported, Codec.DecodeDocumentInfo(wires["authoring.document.imported"])?.Provenance, "an imported document");
        t.Equal(new A.NodeSummary(parent, null), Codec.DecodeNodeSummary(wires["authoring.node.root"]), "a root node");

        // Verify both directions against the native-generated refusal cases.
        const string authoringErrorPrefix = "authoring.error.";
        var authoringErrors = Enum.GetValues<A.AuthoringError>();
        foreach (A.AuthoringError error in authoringErrors)
        {
            string name = authoringErrorPrefix + error;
            t.Check(wires.TryGetValue(name, out JsonValue? wire) && Codec.DecodeAuthoringError(wire) == error,
                "the refusal " + error);
        }
        t.Equal(wires.Keys.Count(name => name.StartsWith(authoringErrorPrefix, StringComparison.Ordinal)),
            authoringErrors.Length, "the C# AuthoringError set matches the generated C++ set");
        foreach (A.OpenError error in Enum.GetValues<A.OpenError>())
        {
            t.Check(Codec.DecodeOpenError(wires["authoring.open_error." + error]) == error, "the open error " + error);
        }
        foreach (A.SaveError error in Enum.GetValues<A.SaveError>())
        {
            t.Check(Codec.DecodeSaveError(wires["authoring.save_error." + error]) == error, "the save error " + error);
        }
        foreach (A.ApplyError error in Enum.GetValues<A.ApplyError>())
        {
            t.Check(Codec.DecodeApplyError(wires["authoring.apply_error." + error]) == error, "the apply error " + error);
        }

        // Malformed authoring values are refused as the C++ decoders refuse them.
        t.Check(Codec.DecodeAuthoringCommand(Json.Parse("{\"kind\":\"Teleport\"}")) is null, "refused an unknown authoring command");
        t.Check(Codec.DecodeAuthoringCommand(Json.Parse("{\"kind\":\"SetParent\",\"node\":\"" + node + "\"}")) is null,
                "refused a SetParent without its parent member");
        t.Check(Codec.DecodeAuthoringCommand(Json.Parse("{\"kind\":\"CreateNode\",\"node\":null,\"position\":-1,\"components\":[]}"))
                is null, "refused a negative position");
        t.Check(Codec.DecodeAuthoringFilter(Json.Parse("{\"kinds\":[\"Moved\"],\"node\":null,\"component\":null}")) is null,
                "refused an unknown authoring event kind");
        t.Check(Codec.DecodeAuthoringError(JsonValue.String("NotAnError")) is null, "refused an unknown error name");
        t.Check(Codec.DecodeDocumentInfo(Json.Parse("{\"scene\":\"52052052-00aa-4052-8052-0000000000aa\",\"provenance\":\"Copied\"," +
                                                    "\"source\":\"x\",\"nodeCount\":1}")) is null, "refused an unknown provenance");
    }

    private static PropertyValue Value(Dictionary<string, JsonValue> wires, string name) =>
        Codec.DecodePropertyValue(wires[name]) ?? throw new AssertionFailed(name + " does not decode");

    private static uint Bits(float x) => BitConverter.SingleToUInt32Bits(x);

    // The hand-written expectations for the edge cases (J3).
    private static void Edges(TestContext t, Dictionary<string, JsonValue> wires)
    {
        t.Equal(0UL, Value(wires, "value.u64.zero").AsUInt64(), "u64 zero");
        t.Equal(ulong.MaxValue, Value(wires, "value.u64.max").AsUInt64(), "u64 max is UINT64_MAX");
        t.Equal(0x80000000u, Bits(Value(wires, "value.f32.negative_zero").AsFloat32()), "f32 -0 keeps its sign bit");
        t.Equal(Bits(0.1f), Bits(Value(wires, "value.f32.tenth").AsFloat32()), "f32 0.1");
        t.Equal(Bits(1.0f / 3.0f), Bits(Value(wires, "value.f32.third").AsFloat32()), "f32 1/3");
        t.Equal(Bits(1e20f), Bits(Value(wires, "value.f32.large").AsFloat32()), "f32 1e20");
        t.Equal(Bits(float.MaxValue), Bits(Value(wires, "value.f32.max").AsFloat32()), "f32 max");
        t.Equal(Bits(float.MinValue), Bits(Value(wires, "value.f32.lowest").AsFloat32()), "f32 lowest");
        t.Equal(0x00800000u, Bits(Value(wires, "value.f32.min_normal").AsFloat32()), "f32 smallest normal");
        t.Check(float.IsNaN(Value(wires, "value.f32.nan").AsFloat32()), "f32 nan");
        t.Check(float.IsPositiveInfinity(Value(wires, "value.f32.inf").AsFloat32()), "f32 +inf");
        t.Check(float.IsNegativeInfinity(Value(wires, "value.f32.negative_inf").AsFloat32()), "f32 -inf");
        Vector3 nan3 = Value(wires, "value.vec3.nan").AsVec3();
        t.Check(float.IsNaN(nan3.X) && Bits(nan3.Y) == 0 && Bits(nan3.Z) == 0x80000000u, "vec3 [nan, 0, -0]");
        t.Equal(new Vector4(1.5f, 2.0f, -1.5f, 1.0f), Value(wires, "value.vec4").AsVec4(), "vec4");
        t.Equal(AssetGuid.Parse("52052052-00aa-4052-8052-0000000000aa"), Value(wires, "value.asset_guid").AsAsset(), "asset GUID");
        t.Check(Value(wires, "value.asset_guid.nil").AsAsset().IsNil, "the nil asset GUID");
        t.Equal(EntityGuid.Parse("58005800-0000-4000-8000-0000000000b1"), Value(wires, "value.entity_guid").AsEntity(),
                "entity GUID");
        t.Check(Value(wires, "value.entity_guid.nil").AsEntity().IsNil, "the nil entity GUID");
        t.Equal(-2L, Value(wires, "value.enum.negative").AsEnum(), "a negative enum");
        t.Equal(long.MaxValue, Value(wires, "value.enum.max").AsEnum(), "enum INT64_MAX");
        t.Equal(long.MinValue, Value(wires, "value.enum.min").AsEnum(), "enum INT64_MIN");
        t.Check(Value(wires, "value.absent").IsAbsent, "absent");

        t.Equal(new PropertyAddress(EntityGuid.Parse("58005800-0000-4000-8000-0000000000b1"), new TypeId(0x8325934757106b8dUL),
                                    new FieldId(0x000145df4f8a3ceeUL)),
                Codec.DecodeAddress(wires["address"]), "an address: entity, Light, intensity");
        t.Check(Codec.DecodeCommand(wires["command.set.nan"]) is SetProperty { Value.Kind: PropertyKind.Float32 } set &&
                float.IsNaN(set.Value.AsFloat32()), "a SetProperty carrying NaN");
        t.Equal(new TransactionTicket(new CommandTicket(7), 11), Codec.DecodeTransactionTicket(wires["ticket"]), "a ticket");
        t.Equal(new TransactionTicket(default, 0), Codec.DecodeTransactionTicket(wires["ticket.empty"]), "the empty ticket");
        t.Equal(new CommandFailure(new CommandTicket(12), AccessError.NonFiniteValue), Codec.DecodeFailure(wires["failure.non_finite"]),
                "a failure");
        t.Equal(EventKind.None, Codec.DecodeFilter(wires["filter.none"])!.Kinds, "the empty filter");
        t.Equal(new EventFilter(), Codec.DecodeFilter(wires["filter.all"]), "the default filter");
        EventFilter property = Codec.DecodeFilter(wires["filter.property"])!;
        t.Check(property.Kinds == EventKind.PropertyChanged && property.Component == new TypeId(0x8325934757106b8dUL) &&
                property.Entity == EntityGuid.Parse("52052052-0002-4052-8052-000000000002"), "a property filter");
        t.Equal(new StepRequest(3, "C:\\captures\\beacon \"k\" é.png"), Codec.DecodeStepRequest(wires["step.image"]),
                "a step request's image path (escapes, non-ASCII)");
        DiagnosticBatch batch = Codec.DecodeDiagnosticBatch(wires["diagnostics"])!;
        t.Check(batch.Entries.Count == 3 && batch.Entries[1].Message == "tab\there, quote \" and \u0001 control" &&
                batch.Entries[2].Message == "non-ASCII: 光" && batch.Entries[2].Severity == DiagnosticSeverity.Fatal &&
                batch.Dropped == 9, "diagnostics: escapes and non-ASCII text");
        List<SchemaType> schema = Codec.DecodeSchema(wires["schema.world"])!;
        SchemaType light = SchemaText.FindType(schema, "Light")!;
        t.Check(light.Name == "world::Light" && light.Fields.Count == 4 && light.Fields[0].Kind == TypeKind.Enum,
                "the World schema: Light");
        t.Equal(FieldFlags.Serializable | FieldFlags.Editable | FieldFlags.AssetReference | FieldFlags.Optional,
                SchemaText.FindType(schema, "Renderable")!.Fields[1].Flags, "Renderable.materialAsset's flags");

        // The float sweep: the C# text is the C++ text for every value.
        JsonValue sweep = wires["float.sweep"];
        int same = 0;
        foreach (JsonValue item in sweep.Items)
        {
            float x = Codec.DecodeFloat(item)!.Value;
            if (FloatText.Format(x) == item.NumberText) ++same;
            else t.Fail("float text of " + item.NumberText + " -- C# writes " + FloatText.Format(x));
        }
        t.Check(same == sweep.Items.Count, "float text: all " + sweep.Items.Count + " sweep values as std::to_chars writes them");
    }

    // What the C++ decoders refuse, C# refuses.
    private static void Refusals(TestContext t)
    {
        string[] badValues =
        {
            "{\"u64\":\"-1\"}", "{\"u64\":\"18446744073709551616\"}", "{\"u64\":1}", "{\"u64\":\"\"}", "{\"u64\":\" 1\"}",
            "{\"f32\":\"NaN\"}", "{\"f32\":1e39}", "{\"f32\":true}", "{\"vec3\":[1,2]}", "{\"vec4\":[1,2,3]}",
            "{\"enum\":1.5}", "{\"enum\":\"1\"}", "{\"enum\":9223372036854775808}",
            "{\"entityGuid\":\"58005800-0000-4000-8000-0000000000B1\"}", "{\"entityGuid\":\"{58005800-0000-4000-8000-0000000000b1}\"}",
            "{\"assetGuid\":\"5800580000004000800000000000000b1\"}", "{\"absent\":false}", "{\"f32\":1,\"u64\":\"1\"}", "{}",
            "{\"vec2\":[1,2]}", "[1]",
        };
        foreach (string bad in badValues)
        {
            t.Check(Codec.DecodePropertyValue(Json.Parse(bad)) is null, "refused PropertyValue " + bad);
        }
        foreach (string bad in new[] { "\"0x123\"", "\"0X8325934757106b8d\"", "\"0x8325934757106B8D\"", "12" })
        {
            t.Check(Codec.DecodeId(Json.Parse(bad)) is null, "refused id " + bad);
        }
        t.Check(Codec.DecodeCommand(Json.Parse("{\"kind\":\"Teleport\",\"entity\":\"58005800-0000-4000-8000-0000000000b1\"}")) is null,
                "refused an unknown command kind");
        t.Check(Codec.DecodeFilter(Json.Parse("{\"kinds\":[\"Teleported\"],\"entity\":null,\"component\":null}")) is null,
                "refused an unknown event kind in a filter");
        t.Check(Codec.DecodeStepRequest(Json.Parse("{\"frames\":4294967296,\"image\":null}")) is null,
                "refused a step over UINT32_MAX frames");
        t.Throws<FormatException>(() => Json.Parse("{\"a\":1,}"), "JSON: a trailing comma is refused");
        t.Throws<FormatException>(() => Json.Parse("{\"a\":1} x"), "JSON: text after the value is refused");
        t.Throws<FormatException>(() => Json.Parse("// c\n{}"), "JSON: comments are refused");
        t.Throws<ArgumentException>(() => JsonValue.Number(float.NaN), "a NaN has no JSON number form");
    }
}
