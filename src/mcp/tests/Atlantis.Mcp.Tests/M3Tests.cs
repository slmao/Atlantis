using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Remote;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Assets = Atlantis.Gameplay.Assets;

namespace Atlantis.Mcp.Tests;

internal static partial class Program
{
    private static IEnumerable<string> ExpectedNames => Cases.Select(c => c.Tool).Concat(new[]
    {
        "create_node", "destroy_node", "set_properties", "add_component", "remove_component",
        "set_parent", "set_active_camera", "world.drain_events", "authoring.drain_events",
        "control.capture_render_look", "control.capture_material_diagnostic", "control.capture_directional_shadow_diagnostic",
        "control.capture_normal_roughness_diagnostic",
        "control.pick_glass_material_binding",
        "control.capture_glass_diagnostic",
        "control.capture_metallic_environment_diagnostic",
    });

    private static (string Tool, string Args, string Commands)[] CompositionCases =>
    [
        ("create_node", "{\"position\":2,\"components\":[\"" + TypeId + "\"]}",
            "[{\"kind\":\"CreateNode\",\"node\":\"MINTED\",\"position\":2,\"components\":[\"" + TypeId + "\"]}]"),
        ("destroy_node", "{\"node\":\"" + Entity + "\"}", "[{\"kind\":\"DestroyNode\",\"node\":\"" + Entity + "\"}]"),
        ("set_properties", "{\"properties\":[{\"address\":" + SceneAddress + ",\"value\":{\"f32\":4}},"
            + "{\"address\":" + SceneAddress + ",\"value\":{\"f32\":-0}}]}",
            "[{\"kind\":\"SetProperty\",\"address\":" + SceneAddress + ",\"value\":{\"f32\":4}},"
            + "{\"kind\":\"SetProperty\",\"address\":" + SceneAddress + ",\"value\":{\"f32\":-0}}]"),
        ("add_component", "{\"node\":\"" + Entity + "\",\"component\":\"" + TypeId + "\"}",
            "[{\"kind\":\"AddComponent\",\"node\":\"" + Entity + "\",\"component\":\"" + TypeId + "\"}]"),
        ("remove_component", "{\"node\":\"" + Entity + "\",\"component\":\"" + TypeId + "\"}",
            "[{\"kind\":\"RemoveComponent\",\"node\":\"" + Entity + "\",\"component\":\"" + TypeId + "\"}]"),
        ("set_parent", "{\"node\":\"" + Entity + "\",\"parent\":null}",
            "[{\"kind\":\"SetParent\",\"node\":\"" + Entity + "\",\"parent\":null}]"),
        ("set_active_camera", "{\"camera\":null}", "[{\"kind\":\"SetActiveCamera\",\"camera\":null}]"),
    ];

    private static void CompositionChecks(string repo)
    {
        Check(ToolRegistry.AllMappings.Length == 106 && ToolRegistry.AllMappings.Select(m => m.Tool.Name).Distinct().Count() == 106,
            "106 unique approved tools including the hosted play view");
        FakeSession oldCapture = new() { Response =
            $$$"""{"result":{"paused":false,"frame":5,"scene":"{{{Entity}}}","sceneGeneration":1}}""" };
        JsonValue values = JsonValue.NewArray();
        for (int i = 0; i < 8; i++)
            values.Push(Json.Parse("""{"kind":"SetProperty","address":""" + SceneAddress + ""","value":{"f32":0}}"""));
        var lookArguments = JsonValue.NewObject().Set("guard", Json.Parse(
                $$$"""{"kind":"RequireRenderLookDocument","expectedDocument":{"documentId":"{{{Entity}}}","documentRevision":7},"activeCamera":"{{{Entity}}}","lightRoster":[],"placementSignature":"basis"}"""))
            .Set("applyId", JsonValue.String(Entity)).Set("generation", JsonValue.Number(1UL))
            .Set("camera", Json.Parse(Camera)).Set("looks", JsonValue.NewArray().Push(values).Push(values))
            .Set("outputs", JsonValue.NewArray().Push(JsonValue.String("D:/look-A.png")).Push(JsonValue.String("D:/look-B.png")));
        var refusedLook = new ToolRegistry(oldCapture).Invoke(Request("control.capture_render_look", Json.Write(lookArguments)));
        Check(refusedLook.IsError == true && oldCapture.Calls.Single().Method == "control.status",
            "render look capture discovers old hosts without sending a capture");
        var originalPair = Json.Write(lookArguments);
        FakeSession legacyExtent = new() { Response =
            $$$"""{"result":{"paused":false,"frame":5,"scene":"{{{Entity}}}","sceneGeneration":1,"supportsRenderLookCapture":true}}""" };
        lookArguments.Set("extent", Json.Parse("""{"width":800,"height":600}"""));
        refusedLook = new ToolRegistry(legacyExtent).Invoke(Request("control.capture_render_look", Json.Write(lookArguments)));
        Check(refusedLook.IsError == true && legacyExtent.Calls.Single().Method == "control.status",
            "legacy pair hosts refuse custom extents locally");
        Check(Codec.DecodeRenderLookCaptureRequest(lookArguments)?.Extent == new RenderLookExtent(800, 600) &&
            Codec.DecodeRenderLookCaptureRequest(Json.Parse(originalPair))?.Extent == RenderLookExtent.Default,
            "managed pair codec distinguishes default and custom extents");
        lookArguments.Set("extent", Json.Parse("""{"width":1920,"height":1081}"""));
        Check(Codec.DecodeRenderLookCaptureRequest(lookArguments) is null, "pixel-budget overflow is refused");
        var diagnosticArguments = JsonValue.NewObject()
            .Set("document", Json.Parse($$$"""{"documentId":"{{{Entity}}}","documentRevision":7}"""))
            .Set("applyId", JsonValue.String(Entity)).Set("generation", JsonValue.Number(1UL))
            .Set("camera", Json.Parse(Camera))
            .Set("target", Json.Parse($$$"""{"entity":"{{{Entity}}}","mesh":"{{{Entity}}}","material":"{{{Entity}}}"}"""))
            .Set("extent", Json.Parse("""{"width":800,"height":600}"""))
            .Set("outputs", Json.Parse("""["D:/normal.png","D:/base-color.png"]"""));
        var diagnosticLegacy = new FakeSession { Response =
            $$$"""{"result":{"paused":false,"frame":5,"scene":"{{{Entity}}}","sceneGeneration":1}}""" };
        var unavailable = new ToolRegistry(diagnosticLegacy).Invoke(
            Request("control.capture_material_diagnostic", Json.Write(diagnosticArguments)));
        Check(unavailable.IsError == true && diagnosticLegacy.Calls.Single().Method == "control.status",
            "diagnostic tool refuses old Runtime before sending");
        Check(Codec.DecodeMaterialDiagnosticRequest(diagnosticArguments)?.Extent == new RenderLookExtent(800, 600),
            "diagnostic request decodes its exact drawable");
        diagnosticArguments.Set("extent", Json.Parse("""{"width":800,"height":600,"padding":1}"""));
        Check(Codec.DecodeMaterialDiagnosticRequest(diagnosticArguments) is null, "diagnostic uses an exact extent object");
        diagnosticArguments.Set("extent", Json.Parse("""{"width":800,"height":600}"""));
        Check(Codec.DecodeNormalRoughnessDiagnosticRequest(diagnosticArguments) is null,
            "the normal and roughness capture requires three paths");
        diagnosticArguments.Set("outputs", Json.Parse("""["D:/shaded.png","D:/normal.png","D:/roughness.png"]"""));
        var legacyTriplet = new FakeSession { Response = diagnosticLegacy.Response };
        Check(new ToolRegistry(legacyTriplet).Invoke(
                Request("control.capture_normal_roughness_diagnostic", Json.Write(diagnosticArguments))).IsError == true &&
            legacyTriplet.Calls.Single().Method == "control.status", "triplet refuses an older host before sending");
        var legacyMetallic = new FakeSession { Response = diagnosticLegacy.Response };
        Check(new ToolRegistry(legacyMetallic).Invoke(
                Request("control.capture_metallic_environment_diagnostic", Json.Write(diagnosticArguments))).IsError == true &&
            legacyMetallic.Calls.Single().Method == "control.status", "metallic capture refuses an older host before sending");
        var glass = JsonValue.NewObject()
            .Set("document", diagnosticArguments.Find("document")!).Set("applyId", JsonValue.String(Entity))
            .Set("generation", JsonValue.Number(1UL)).Set("camera", Json.Parse(Camera))
            .Set("extent", diagnosticArguments.Find("extent")!).Set("pixel", Json.Parse("[200,300]"));
        var glassLegacy = new FakeSession { Response = diagnosticLegacy.Response };
        Check(new ToolRegistry(glassLegacy).Invoke(Request("control.pick_glass_material_binding",
                Json.Write(glass))).IsError == true && glassLegacy.Calls.Single().Method == "control.status",
            "glass locate refuses an older host without sending a pick");
        glass.Set("pixel", Json.Parse("[800,300]"));
        Check(Codec.DecodeGlassObservation(glass) is null, "outside glass pixel is refused");
        var shadow = JsonValue.NewObject()
            .Set("document", Json.Parse($$$"""{"documentId":"{{{Entity}}}","documentRevision":7}"""))
            .Set("applyId", JsonValue.String(Entity)).Set("generation", JsonValue.Number(1UL))
            .Set("camera", Json.Parse(Camera)).Set("extent", Json.Parse("""{"width":800,"height":600}"""))
            .Set("outputs", Json.Parse("""["D:/normal.png","D:/unshadowed.png"]"""));
        var legacyShadow = new FakeSession { Response =
            $$$"""{"result":{"paused":false,"frame":5,"scene":"{{{Entity}}}","sceneGeneration":1,"supportsDirectionalShadowDiagnosticCapture":"true"}}""" };
        Check(new ToolRegistry(legacyShadow).Invoke(Request("control.capture_directional_shadow_diagnostic", Json.Write(shadow))).IsError == true &&
            legacyShadow.Calls.Single().Method == "control.status", "shadow comparison checks a true capability before sending");
        Check(Codec.DecodeDirectionalShadowDiagnosticRequest(shadow)?.Extent == new RenderLookExtent(800, 600),
            "shadow diagnostic accepts the bounded request without a material target");
        shadow.Set("viewport", Json.Parse("""{"sceneGeneration":2,"revision":1}"""));
        Check(Codec.DecodeDirectionalShadowDiagnosticRequest(shadow) is null, "shadow diagnostic rejects a mixed viewport generation");
        FakeSession oldGroupHost = new() { Response =
            """{"error":{"code":"BadRequest","message":"unknown or malformed asset query"}}""" };
        var groupResult = new ToolRegistry(oldGroupHost).Invoke(Request("assets.static_group", "{\"guid\":\"" + Entity + "\"}"));
        Check(groupResult.IsError == true && oldGroupHost.Calls.Single().Method == "assets.staticGroup" &&
            groupResult.StructuredContent.ToString()!.Contains("Unsupported", StringComparison.Ordinal),
            "static group requests exactly one shared read and preserves legacy refusal");
        FakeSession recoveryStatus = new() { Response =
            """{"result":{"ok":{"capture":"Idle","protectedRevision":null,"copy":null,"preview":null}}}""" };
        var read = new ToolRegistry(recoveryStatus).Invoke(Request("authoring.recovery_status", "{}"));
        Check(read.IsError != true && recoveryStatus.Calls.Single().Method == "authoring.recoveryStatus",
            "recovery status uses exactly one shared read");
        FakeSession recoveryRefused = new() { Response = """{"result":{"err":"SourceChanged"}}""" };
        var decision = new ToolRegistry(recoveryRefused).Invoke(Request("authoring.restore_recovery",
            "{\"copyId\":\"" + Entity + "\",\"expected\":{\"documentId\":\"" + Entity +
            "\",\"documentRevision\":7}}"));
        Check(decision.IsError == true && recoveryRefused.Calls.Single().Method == "authoring.restoreRecovery",
            "recovery source conflict remains a refusal without any fallback or Apply");
        foreach (var c in CompositionCases)
        {
            FakeSession session = new() { Response = "{\"result\":{\"first\":100,\"count\":1}}" };
            CallToolResult result = new ToolRegistry(session).Invoke(Request(c.Tool, c.Args));
            Check(result.IsError != true && session.Calls.Count == 1, c.Tool + " submits once, without pre-read, drain or apply");
            Check(session.Calls[0].Method == "authoring.submitTransaction", c.Tool + " uses the existing transaction call");
            CheckComposition(c.Tool, session.Calls[0].Parameters, c.Commands);
            CheckForward(result, "{\"first\":100,\"count\":1}", c.Tool + " forwards its wire ticket");
            string description = ToolRegistry.AllMappings.Single(m => m.Tool.Name == c.Tool).Tool.Description!;
            Check(description.Contains("authoring.drain_failures") && description.Contains("ticket")
                && description.Contains("authoring.apply"), c.Tool + " teaches explicit settlement and apply");
        }
        // Use the C++-generated wire fixtures that the SDK's codec suite uses (Plan 0070 P3).
        int fixtureCount = 0;
        foreach (string line in File.ReadLines(Path.Combine(repo, "tests/csharp/conformance/codec_vectors.jsonl")))
        {
            JsonValue fixture = Json.Parse(line);
            string type = fixture.Find("type")!.AsString;
            if (type is not ("AuthoringCommand" or "PropertyValue")) continue;
            JsonValue wire = fixture.Find("wire")!;
            JsonValue command = type == "PropertyValue"
                ? JsonValue.NewObject().Set("kind", JsonValue.String("SetProperty"))
                    .Set("address", Json.Parse(SceneAddress)).Set("value", wire)
                : Json.Parse(Json.Write(wire));
            string kind = command.Find("kind")!.AsString;
            if (kind is "SetNodeName" or "SwapAdjacentSiblings" or "MoveSiblingRelative" or "RequireDocumentRevision"
                or "RequireTransformBatchRevision" or "RequireDuplicateBatchRevision" or "RequireNameBatchDocument"
                or "RequireRenderLookDocument")
            {
                bool guarded = kind is "RequireDocumentRevision" or "RequireTransformBatchRevision"
                    or "RequireDuplicateBatchRevision" or "RequireNameBatchDocument" or "RequireRenderLookDocument";
                QueueSession exact = new()
                {
                    GuardedCapability = kind == "RequireDocumentRevision" ? JsonValue.Bool(true) : null,
                    TransformCapability = kind == "RequireTransformBatchRevision" ? JsonValue.Bool(true) : null,
                    DuplicateCapability = kind == "RequireDuplicateBatchRevision" ? JsonValue.Bool(true) : null,
                    NameCapability = kind == "RequireNameBatchDocument" ? JsonValue.Bool(true) : null,
                    RenderLookCapability = kind == "RequireRenderLookDocument" ? JsonValue.Bool(true) : null,
                };
                var exactRegistry = new ToolRegistry(exact);
                exactRegistry.InitializeSubscriptions();
                JsonValue commands = JsonValue.NewArray().Push(command);
                if (kind == "RequireDuplicateBatchRevision")
                    commands.Push(Json.Parse("{\"kind\":\"DestroyNode\",\"node\":\"52052052-0001-4052-8052-000000000001\"}"));
                else if (kind == "RequireNameBatchDocument")
                    commands.Push(Json.Parse("""{"kind":"SetNodeName","node":"52052052-0001-4052-8052-000000000001","name":"Lamp 01"}"""));
                else if (guarded) commands.Push(JsonValue.NewObject().Set("kind", JsonValue.String("SetProperty"))
                    .Set("address", Json.Parse(SceneAddress)).Set("value", Json.Parse("{\"f32\":4}")));
                string args = Json.Write(JsonValue.NewObject().Set("commands", commands));
                CallToolResult submittedExact = exactRegistry.Invoke(Request("authoring.submit_transaction", args));
                Check(submittedExact.IsError != true && exact.Calls.Count == (guarded ? 4 : 3),
                    kind + " uses the existing exact transaction tool once");
                Check(Json.Write(exact.Calls[^1].Parameters.Find("commands")!.Items[0]) == Json.Write(command), kind + " forwarded exactly");
                Check(Codec.DecodeAuthoringCommand(command) is not null, "SDK accepts " + kind + " fixture");
                ++fixtureCount;
                continue;
            }
            string tool = kind switch
            {
                "CreateNode" => "create_node", "DestroyNode" => "destroy_node", "SetProperty" => "set_properties",
                "AddComponent" => "add_component", "RemoveComponent" => "remove_component",
                "SetParent" => "set_parent", "SetActiveCamera" => "set_active_camera",
                _ => throw new InvalidOperationException("new command fixture requires review: " + kind),
            };
            JsonValue arguments = JsonValue.NewObject();
            if (kind == "SetProperty")
                arguments.Set("properties", JsonValue.NewArray().Push(JsonValue.NewObject()
                    .Set("address", command.Find("address")!).Set("value", command.Find("value")!)));
            else
                foreach (var member in command.Members)
                    if (member.Key != "kind" && !(kind == "CreateNode" && member.Key == "node"))
                        arguments.Set(member.Key, member.Value);
            FakeSession session = new() { Response = "{\"result\":{\"first\":100,\"count\":1}}" };
            CallToolResult result = new ToolRegistry(session).Invoke(Request(tool, Json.Write(arguments)));
            Check(result.IsError != true && session.Calls.Count == 1, fixture.Find("case")!.AsString + " composes once");
            JsonValue submitted = session.Calls[0].Parameters.Find("commands")!.Items.Single();
            if (kind == "CreateNode") command.Set("node", submitted.Find("node")!);
            Check(Json.Write(submitted) == Json.Write(command), "composition matches C++/SDK fixture " + fixture.Find("case")!.AsString);
            Check(Codec.DecodeAuthoringCommand(submitted) is not null, "SDK accepts the composed command fixture");
            ++fixtureCount;
        }
        Check(fixtureCount > 20, "shared SDK fixture coverage was exercised");

        // Spec 0346 R3: verify schema.scene exposes Area Light, Emissive Card & Renderable emissive fields
        // and MCP closed tools (create_node + set_properties + drain_failures + apply_tracked + save) carry them unchanged.
        var sceneSchema = Codec.DecodeSchema(File.ReadLines(Path.Combine(repo, "tests/csharp/conformance/codec_vectors.jsonl"))
            .Where(l => l.Contains("\"case\":\"schema.scene\"", StringComparison.Ordinal))
            .Select(l => Json.Parse(l).Find("wire")!).Single())!;
        var lightType = sceneSchema.Single(t => t.ShortName == "Light");
        var lightKindEnum = sceneSchema.Single(t => t.ShortName == "LightKind");
        var areaModeEnum = sceneSchema.Single(t => t.ShortName == "AreaEmissionMode");
        var rendType = sceneSchema.Single(t => t.ShortName == "Renderable");
        Check(lightKindEnum.Constants.Any(c => c.Name == "Area" && c.Value == 2) &&
              areaModeEnum.Constants.Any(c => c.Name == "GiOnly" && c.Value == 1) &&
              lightType.Fields.Any(f => f.Name == "areaWidth") &&
              lightType.Fields.Any(f => f.Name == "areaHeight") &&
              lightType.Fields.Any(f => f.Name == "areaTwoSided") &&
              lightType.Fields.Any(f => f.Name == "areaMode") &&
              rendType.Fields.Any(f => f.Name == "emissiveOverride") &&
              rendType.Fields.Any(f => f.Name == "emissiveColor"),
            "Spec 0346 authoring schema exposes Area Light, Emissive Card, and Renderable emissive override fields");
        {
            QueueSession areaSession = new();
            var areaRegistry = new ToolRegistry(areaSession);
            string createArgs = Json.Write(JsonValue.NewObject()
                .Set("position", JsonValue.Number(3UL))
                .Set("components", JsonValue.NewArray().Push(JsonValue.String(lightType.Id.ToString()))));
            CallToolResult created = areaRegistry.Invoke(Request("create_node", createArgs));
            Check(created.IsError != true, "MCP create_node accepts Light component for Area Light");
            string createdNode = areaSession.Calls[^1].Parameters.Find("commands")!.Items[0].Find("node")!.AsString;
            string FieldIdOf(SchemaType t, string name) => t.Fields.Single(f => f.Name == name).Id.ToString();
            JsonValue props = JsonValue.NewArray()
                .Push(JsonValue.NewObject()
                    .Set("address", JsonValue.NewObject().Set("node", JsonValue.String(createdNode))
                        .Set("component", JsonValue.String(lightType.Id.ToString()))
                        .Set("field", JsonValue.String(FieldIdOf(lightType, "kind"))))
                    .Set("value", JsonValue.NewObject().Set("enum", JsonValue.Number(2L))))
                .Push(JsonValue.NewObject()
                    .Set("address", JsonValue.NewObject().Set("node", JsonValue.String(createdNode))
                        .Set("component", JsonValue.String(lightType.Id.ToString()))
                        .Set("field", JsonValue.String(FieldIdOf(lightType, "areaWidth"))))
                    .Set("value", JsonValue.NewObject().Set("f32", JsonValue.Number(2.0f))))
                .Push(JsonValue.NewObject()
                    .Set("address", JsonValue.NewObject().Set("node", JsonValue.String(createdNode))
                        .Set("component", JsonValue.String(lightType.Id.ToString()))
                        .Set("field", JsonValue.String(FieldIdOf(lightType, "areaMode"))))
                    .Set("value", JsonValue.NewObject().Set("enum", JsonValue.Number(1L))))
                .Push(JsonValue.NewObject()
                    .Set("address", JsonValue.NewObject().Set("node", JsonValue.String(Entity))
                        .Set("component", JsonValue.String(rendType.Id.ToString()))
                        .Set("field", JsonValue.String(FieldIdOf(rendType, "emissiveColor"))))
                    .Set("value", JsonValue.NewObject().Set("vec3", Json.Parse("[12,2,0.5]"))));
            CallToolResult setRes = areaRegistry.Invoke(Request("set_properties", Json.Write(JsonValue.NewObject().Set("properties", props))));
            CallToolResult drainRes = areaRegistry.Invoke(Request("authoring.drain_failures", "{}"));
            Check(setRes.IsError != true && drainRes.IsError != true &&
                  areaSession.Calls[^2].Parameters.Find("commands")!.Items.Count == 4,
                "MCP set_properties + drain_failures handles Area Light, Emissive Card & Renderable emissive override cleanly");
        }
        QueueSession edgeSession = new();
        var edgeRegistry = new ToolRegistry(edgeSession);
        CallToolResult empty = edgeRegistry.Invoke(Request("set_properties", "{\"properties\":[]}"));
        CheckForward(empty, "{\"first\":100,\"count\":0}", "empty set_properties returns the wire's zero-count ticket");
        Check(Json.Write(edgeSession.Calls[0].Parameters) == "{\"commands\":[]}", "empty property list still submits one transaction");
        edgeRegistry.Invoke(Request("set_parent", "{\"node\":\"not-a-guid\",\"parent\":\"not-a-guid\"}"));
        Check(Json.Write(edgeSession.Calls[1].Parameters)
            == "{\"commands\":[{\"kind\":\"SetParent\",\"node\":\"not-a-guid\",\"parent\":\"not-a-guid\"}]}",
            "GUID validity remains a wire decision for convenience tools");

        foreach (var c in new[] { ("create_node", "{\"position\":0,\"components\":[],\"node\":null}"),
            ("destroy_node", "{}"), ("set_properties", "{\"properties\":[{\"address\":null,\"value\":4}]}"),
            ("add_component", "{\"node\":null,\"component\":1}"), ("remove_component", "{\"node\":\"x\"}"),
            ("set_parent", "{\"node\":\"x\"}"), ("set_active_camera", "{\"camera\":4}") })
        {
            FakeSession session = new();
            Check(new ToolRegistry(session).Invoke(Request(c.Item1, c.Item2)).IsError == true && session.Calls.Count == 0,
                c.Item1 + " shape errors do not submit");
        }
        FakeSession minted = new();
        var mintingRegistry = new ToolRegistry(minted);
        for (int i = 0; i < 2; ++i) mintingRegistry.Invoke(Request("create_node", CompositionCases[0].Args));
        Check(minted.Calls[0].Parameters.Find("commands")!.Items[0].Find("node")!.AsString
            != minted.Calls[1].Parameters.Find("commands")!.Items[0].Find("node")!.AsString, "each create mints a distinct GUID");
    }

    private static void CheckComposition(string tool, JsonValue parameters, string expectedCommands)
    {
        if (tool == "create_node")
        {
            string guid = parameters.Find("commands")!.Items.Single().Find("node")!.AsString;
            Check(EntityGuid.TryParse(guid, out EntityGuid node) && !node.IsNil, "create_node mints a canonical non-nil GUID");
            expectedCommands = expectedCommands.Replace("MINTED", guid, StringComparison.Ordinal);
        }
        Check(Json.Write(parameters) == "{\"commands\":" + expectedCommands + "}", tool + " exact ordered transaction");
    }

    private static void EventAndFailureChecks()
    {
        QueueSession session = new();
        var registry = new ToolRegistry(session);
        registry.InitializeSubscriptions();
        Check(session.Calls.Count == 2 && session.Calls[0].Method == "connection.subscribe"
            && session.Calls[1].Method == "authoring.subscribe", "one subscription per family at connect");
        Check(Json.Write(session.Calls[0].Parameters) == "{\"filter\":{\"kinds\":[\"EntityCreated\",\"EntityDestroyed\",\"ComponentAdded\",\"ComponentRemoved\",\"PropertyChanged\"],\"entity\":null,\"component\":null}}",
            "World filter has no restrictions");
        Check(Json.Write(session.Calls[1].Parameters) == "{\"filter\":{\"kinds\":[\"PropertyChanged\",\"NodeCreated\",\"NodeDestroyed\",\"ComponentAdded\",\"ComponentRemoved\",\"ParentChanged\",\"ActiveCameraChanged\",\"DocumentReopened\",\"Applied\",\"NodeNameChanged\",\"NodeOrderChanged\",\"NodeMovedInSiblingOrder\"],\"node\":null,\"component\":null}}",
            "authoring filter includes every kind, with no node/component restriction");
        try { registry.InitializeSubscriptions(); throw new Exception("duplicate initialization accepted"); }
        catch (InvalidOperationException) { Check(session.Calls.Count == 2, "initialization cannot create duplicate subscriptions"); }
        const string guarded = "{\"commands\":[{\"kind\":\"RequireDocumentRevision\",\"expectedRevision\":7}]}";
        foreach (JsonValue capability in new[] { JsonValue.Bool(false), JsonValue.String("true"), JsonValue.Bool(true) })
        {
            session.GuardedCapability = capability;
            int start = session.Calls.Count;
            var submitted = registry.Invoke(Request("authoring.submit_transaction", guarded));
            bool supported = capability.Kind == JsonKind.Bool && capability.AsBool;
            Check(session.Calls[start].Method == "authoring.document" &&
                session.Calls.Count - start == (supported ? 2 : 1) && (submitted.IsError == true) != supported,
                "guarded transactions ask the current document and send only on literal true");
        }
        const string guardedNames = """
            {"commands":[{"kind":"RequireNameBatchDocument","expectedDocument":{"documentId":"52052052-0001-4052-8052-000000000001","documentRevision":7}},
            {"kind":"SetNodeName","node":"52052052-0001-4052-8052-000000000001","name":"Lamp 01"}]}
            """;
        foreach (JsonValue? capability in new[] { null, JsonValue.Bool(false), JsonValue.String("true"), JsonValue.Bool(true) })
        {
            session.NameCapability = capability;
            int start = session.Calls.Count;
            var submitted = registry.Invoke(Request("authoring.submit_transaction", guardedNames));
            bool supported = capability is { Kind: JsonKind.Bool, AsBool: true };
            Check(session.Calls[start].Method == "authoring.document" &&
                session.Calls.Count - start == (supported ? 2 : 1) && (submitted.IsError == true) != supported,
                "guarded names require a positive current document capability, without write fallback");
        }
        foreach (JsonValue? capability in new[] { null, JsonValue.Bool(false), JsonValue.String("true"), JsonValue.Bool(true) })
        {
            session.TransformCapability = capability;
            int start = session.Calls.Count;
            var submitted = registry.Invoke(Request("authoring.submit_transaction",
                guarded.Replace("RequireDocumentRevision", "RequireTransformBatchRevision", StringComparison.Ordinal)));
            bool supported = capability is { Kind: JsonKind.Bool, AsBool: true };
            Check(session.Calls.Count - start == (supported ? 2 : 1) && (submitted.IsError == true) != supported,
                "Transform capability is discovered independently from the property guard");
        }
        const string renderLook = """
            {"commands":[{"kind":"RequireRenderLookDocument",
            "expectedDocument":{"documentId":"52052052-0001-4052-8052-000000000001","documentRevision":7},
            "activeCamera":"52052052-0002-4052-8052-000000000002","lightRoster":[],"placementSignature":"basis"},
            {"kind":"SetProperty","address":{"node":"52052052-0002-4052-8052-000000000002",
            "component":"0xb9843e7316ae7a5d","field":"0x955f02d0d0b2003e"},"value":{"f32":4}}]}
            """;
        foreach (JsonValue? capability in new[] { null, JsonValue.Bool(false), JsonValue.String("true"), JsonValue.Bool(true) })
        {
            session.RenderLookCapability = capability;
            int start = session.Calls.Count;
            var submitted = registry.Invoke(Request("authoring.submit_transaction", renderLook));
            bool supported = capability is { Kind: JsonKind.Bool, AsBool: true };
            Check(session.Calls[start].Method == "authoring.document" &&
                session.Calls.Count - start == (supported ? 2 : 1) && (submitted.IsError == true) != supported,
                "guarded looks are forwarded only on literal true, without write fallback");
        }
        foreach (var c in CompositionCases)
        {
            session.NextError = "NoDocument";
            int before = session.Calls.Count;
            CallToolResult submitted = registry.Invoke(Request(c.Tool, c.Args));
            Check(submitted.IsError != true && session.Calls.Count == before + 1 && session.Failures.Count == 1,
                c.Tool + " returns a ticket, leaving its deferred refusal for an explicit drain");
            JsonValue ticket = Json.Parse(((TextContentBlock)submitted.Content[0]).Text);
            string failures = "[{\"ticket\":" + ticket.Find("first")!.NumberText + ",\"error\":\"NoDocument\"}]";
            CallToolResult drain = registry.Invoke(Request("authoring.drain_failures", "{}"));
            Check(drain.IsError == true, "explicit drain reports the refusal as a tool error");
            CheckForward(drain, failures, "explicit settlement retains transaction identity");
            CheckForward(registry.Invoke(Request("authoring.drain_failures", "{}")), "[]", "second failure drain clears");
        }
        foreach (string reason in new[] { "UnknownNode", "ComponentMissing" })
        {
            session.NextError = reason;
            registry.Invoke(Request("destroy_node", CompositionCases[1].Args));
        }
        string accumulated = Json.Write(JsonValue.NewArray().Push(session.Failures[0]).Push(session.Failures[1]));
        session.WorldEvents.Add(Json.Parse("{\"kind\":\"EntityCreated\",\"entity\":\"" + Entity + "\"}"));
        session.WorldEvents.Add(Json.Parse("{\"kind\":\"EntityDestroyed\",\"entity\":\"" + Entity + "\"}"));
        session.AuthoringEvents.Add(Json.Parse("{\"kind\":\"DocumentReopened\",\"scene\":\"" + Entity + "\"}"));
        session.AuthoringEvents.Add(Json.Parse("{\"kind\":\"Applied\",\"generation\":18446744073709551615}"));
        string authoringEvents = Json.Write(JsonValue.NewObject().Set("ok", ToArray(session.AuthoringEvents)));
        CallToolResult events = registry.Invoke(Request("authoring.drain_events", "{}"));
        CheckForward(events, authoringEvents, "authoring events accumulate in wire order, including Applied");
        Check(session.Failures.Count == 2 && session.WorldEvents.Count == 2, "authoring event drain preserves failures and World events");
        CheckForward(registry.Invoke(Request("authoring.drain_events", "{}")), "{\"ok\":[]}", "second authoring event drain clears");
        CheckForward(registry.Invoke(Request("authoring.drain_failures", "{}")), accumulated, "failure drain returns all pending transactions in order");
        Check(session.WorldEvents.Count == 2, "failure drain does not consume World events");
        CheckForward(registry.Invoke(Request("world.drain_events", "{}")),
            "{\"ok\":[{\"kind\":\"EntityCreated\",\"entity\":\"" + Entity + "\"},{\"kind\":\"EntityDestroyed\",\"entity\":\"" + Entity + "\"}]}", "World events accumulate and clear");
        CheckForward(registry.Invoke(Request("world.drain_events", "{}")), "{\"ok\":[]}", "second World drain clears");
        Check(session.Calls.Count(c => c.Method.EndsWith(".subscribe", StringComparison.Ordinal)) == 2, "drains never subscribe or retry");
        session.EventError = "UnknownSubscription";
        foreach (string tool in new[] { "world.drain_events", "authoring.drain_events" })
        {
            CallToolResult result = registry.Invoke(Request(tool, "{}"));
            Check(result.IsError == true, tool + " maps subscription refusal to a tool error");
            CheckForward(result, "{\"err\":\"UnknownSubscription\"}", tool);
        }
        QueueSession unavailable = new() { NoAuthoring = true };
        var unavailableRegistry = new ToolRegistry(unavailable);
        unavailableRegistry.InitializeSubscriptions();
        CallToolResult refused = unavailableRegistry.Invoke(Request("authoring.drain_events", "{}"));
        Check(refused.IsError == true && unavailable.Calls.Count == 2, "refused startup subscription is reported without retry");
        CheckForward(refused, "{\"code\":\"NoAuthoring\",\"message\":\"no document service\"}", "subscription refusal");
        Check(unavailableRegistry.Invoke(Request("control.status", "{}")).IsError != true, "unavailable authoring subscription does not hide control tools");

        const string sibling = "00000000-0000-4000-8000-000000000013";
        string swap = "{\"commands\":[{\"kind\":\"SwapAdjacentSiblings\",\"node\":\"" + Entity +
            "\",\"sibling\":\"" + sibling + "\",\"parent\":null,\"direction\":\"Down\",\"expectedRevision\":17}]}";
        Check(registry.Invoke(Request("authoring.submit_transaction", swap)).IsError != true &&
            Json.Write(session.Calls[^1].Parameters) == swap, "MCP forwards the same revision-fenced swap command");
        session.EventError = null;
        session.AuthoringEvents.Add(Json.Parse("{\"kind\":\"NodeOrderChanged\",\"node\":\"" + Entity +
            "\",\"sibling\":\"" + sibling + "\",\"position\":2,\"siblingPosition\":0,\"revision\":18}"));
        string orderEvents = Json.Write(JsonValue.NewObject().Set("ok", ToArray(session.AuthoringEvents)));
        CheckForward(registry.Invoke(Request("authoring.drain_events", "{}")), orderEvents, "MCP forwards the opt-in order event");

        QueueSession legacy = new() { LegacySiblingOrder = true };
        var legacyRegistry = new ToolRegistry(legacy);
        legacyRegistry.InitializeSubscriptions();
        Check(legacy.Calls.Count == 4 && legacy.Calls[1].Method == "authoring.subscribe" &&
            Json.Write(legacy.Calls[1].Parameters).Contains("NodeMovedInSiblingOrder", StringComparison.Ordinal) &&
            legacy.Calls[2].Method == "authoring.subscribe" &&
            Json.Write(legacy.Calls[2].Parameters).Contains("NodeOrderChanged", StringComparison.Ordinal) &&
            !Json.Write(legacy.Calls[2].Parameters).Contains("NodeMovedInSiblingOrder", StringComparison.Ordinal) &&
            legacy.Calls[3].Method == "authoring.subscribe" &&
            !Json.Write(legacy.Calls[3].Parameters).Contains("NodeOrderChanged", StringComparison.Ordinal),
            "legacy Runtime gets the two lower tiers on the same session");
        CheckForward(legacyRegistry.Invoke(Request("authoring.submit_transaction", swap)), "{\"err\":\"Unsupported\"}",
            "legacy MCP swap is unavailable");
        Check(legacy.Calls.Count == 4, "legacy MCP never sends the unavailable command");
        CheckForward(legacyRegistry.Invoke(Request("authoring.drain_events", "{}")), "{\"ok\":[]}", "legacy observation still works");

        QueueSession adjacent = new() { AdjacentOnly = true };
        var adjacentRegistry = new ToolRegistry(adjacent);
        adjacentRegistry.InitializeSubscriptions();
        string move = swap.Replace("SwapAdjacentSiblings", "MoveSiblingRelative").Replace("\"sibling\"", "\"anchor\"")
            .Replace("\"direction\":\"Down\"", "\"placement\":\"After\"");
        Check(adjacent.Calls.Count == 3, "0104 MCP needs one lower tier");
        CheckForward(adjacentRegistry.Invoke(Request("authoring.submit_transaction", move)), "{\"err\":\"Unsupported\"}",
            "0104 MCP does not forward a move");
        Check(adjacent.Calls.Count == 3 && adjacentRegistry.Invoke(Request("authoring.submit_transaction", swap)).IsError != true,
            "0104 MCP keeps adjacent swaps on the same session");
    }

    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");

    private static void CaptureChecks()
    {
        using CaptureDirectory files = new();
        string path = Path.Combine(files.Path, "帧.png");
        File.WriteAllBytes(path, Png);
        JsonValue report = StepReport(path);
        FakeSession session = new() { Response = "{\"result\":" + Json.Write(report) + "}" };
        var registry = new ToolRegistry(session);
        string args = "{\"request\":{\"frames\":1,\"image\":\"requested-path.png\",\"withOverlay\":true}}";
        CallToolResult captured = registry.Invoke(Request("control.step", args));
        Check(captured.IsError != true && session.Calls.Count == 1, "capture performs one wire step without retries");
        CheckImage(captured, report, "capture reads the report path, not the request path");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
        Check(((ImageContentBlock)captured.Content[1]).DecodedData.Span.SequenceEqual(Png), "capture bytes are owned by the result after file reuse");
        File.WriteAllBytes(path, Array.Empty<byte>());
        CallToolResult empty = registry.Invoke(Request("control.step", args));
        Check(empty.IsError == true && empty.Content.All(c => c is not ImageContentBlock), "empty image is a tool error with no image block");
        File.Delete(path);
        CallToolResult missing = registry.Invoke(Request("control.step", args));
        Check(missing.IsError == true && missing.StructuredContent is JsonElement json
            && Json.Write(Json.Parse(json.GetRawText())) == Json.Write(report), "unreadable PNG retains the frame report and path as a tool error");
        FakeSession refusal = new() { Response = "{\"result\":{\"err\":\"CaptureFailed\"}}" };
        CallToolResult failed = new ToolRegistry(refusal).Invoke(Request("control.step", args));
        Check(failed.IsError == true, "wire capture refusal remains a tool error");
        CheckForward(failed, "{\"err\":\"CaptureFailed\"}", "capture refusal is not replaced by a file error");
        FakeSession noPath = new() { Response = "{\"result\":{\"ok\":{\"image\":null}}}" };
        Check(new ToolRegistry(noPath).Invoke(Request("control.step", args)).IsError == true, "requested capture missing its report path is an error");
        Check(new ToolRegistry(noPath).Invoke(Request("control.step", "{\"request\":{\"frames\":1,\"image\":null}}")).Content.Count == 1,
            "step without image does not touch files or add image content");
    }

    private static void CheckImage(CallToolResult result, JsonValue report, string context)
    {
        Check(result.Content.Count == 2 && result.Content[0] is TextContentBlock text && text.Text == Json.Write(report), context + " retains frame JSON text");
        Check(result.StructuredContent is JsonElement structured && Json.Write(Json.Parse(structured.GetRawText())) == Json.Write(report), context + " retains structured frame report and PNG path");
        Check(result.Content[1] is ImageContentBlock image && image.MimeType == "image/png" && image.DecodedData.Span.SequenceEqual(Png), context + " returns the PNG bytes in-context");
    }

    private static async Task M3McpChecks()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await using McpClient client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "M3 queue fixture", Command = "dotnet", Arguments = [typeof(Program).Assembly.Location, "--m3-host"],
        }), cancellationToken: deadline.Token);
        foreach (var c in CompositionCases)
        {
            CallToolResult result = await client.CallToolAsync(c.Tool,
                JsonSerializer.Deserialize<Dictionary<string, object?>>(c.Args)!, cancellationToken: deadline.Token);
            Check(result.IsError != true, "MCP " + c.Tool + " returns the submission ticket");
            CallToolResult refusal = await client.CallToolAsync("authoring.drain_failures", cancellationToken: deadline.Token);
            Check(refusal.IsError == true && ((TextContentBlock)refusal.Content[0]).Text.Contains("NoDocument"), "MCP explicit failure drain reports deferred refusal");
            CallToolResult cleared = await client.CallToolAsync("authoring.drain_failures", cancellationToken: deadline.Token);
            Check(cleared.IsError != true, "MCP second failure drain succeeds");
            CheckForward(cleared, "[]", "MCP failure queue clears");
        }
        foreach (string tool in new[] { "world.drain_events", "authoring.drain_events" })
        {
            CallToolResult result = await client.CallToolAsync(tool, cancellationToken: deadline.Token);
            Check(result.IsError != true, "MCP event dispatch " + tool);
            CheckForward(result, "{\"ok\":[]}", "MCP host-held subscription " + tool);
        }
        using CaptureDirectory files = new();
        string path = Path.Combine(files.Path, "stdio.png");
        File.WriteAllBytes(path, Png);
        CallToolResult captured = await client.CallToolAsync("control.step", new Dictionary<string, object?>
        {
            ["request"] = new { frames = 1, image = path, withOverlay = false },
        }, cancellationToken: deadline.Token);
        Check(captured.IsError != true, "MCP capture succeeds");
        CheckImage(captured, StepReport(path), "MCP capture round trip");
    }

    private static JsonValue StepReport(string? path)
    {
        JsonValue report = Json.Parse(Cases.Single(c => c.Tool == "control.step").Result);
        report.Find("ok")!.Set("image", path is null ? JsonValue.Null() : JsonValue.NewObject()
            .Set("path", JsonValue.String(path)).Set("width", JsonValue.Number(1L)).Set("height", JsonValue.Number(1L)));
        return report;
    }

    private static JsonValue ToArray(IEnumerable<JsonValue> values)
    {
        JsonValue result = JsonValue.NewArray();
        foreach (JsonValue value in values) result.Push(value);
        return result;
    }

    // Sequential fixture, deliberately implementing the wire's per-connection queues rather than
    // consuming them in a convenience tool. The assertions above observe each request separately.
    private sealed class QueueSession : IAtlantisSession
    {
        public List<(string Method, JsonValue Parameters)> Calls { get; } = new();
        public List<JsonValue> Failures { get; } = new();
        public List<JsonValue> WorldEvents { get; } = new();
        public List<JsonValue> AuthoringEvents { get; } = new();
        public string? NextError { get; set; }
        public string? EventError { get; set; }
        public bool NoAuthoring { get; init; }
        public bool LegacySiblingOrder { get; init; }
        public bool AdjacentOnly { get; init; }
        public bool RejectCommands { get; init; }
        public JsonValue? GuardedCapability { get; set; }
        public JsonValue? TransformCapability { get; set; }
        public JsonValue? DuplicateCapability { get; set; }
        public JsonValue? NameCapability { get; set; }
        public JsonValue? RenderLookCapability { get; set; }
        private ulong _ticket = 100;

        public Outcome<Assets.MeshPreview, Assets.PreviewError> PreviewMesh(AssetGuid guid) =>
            throw new InvalidOperationException("Unexpected mesh preview in queue fixture");

        public Outcome<Assets.MeshMaterialPreview, Assets.MeshMaterialPreviewError> PreviewMeshMaterial(AssetGuid meshGuid, AssetGuid materialGuid) =>
            throw new InvalidOperationException("Unexpected mesh and material preview in queue fixture");

        public JsonValue Request(string method, JsonValue parameters)
        {
            Calls.Add((method, parameters));
            JsonValue result;
            switch (method)
            {
                case "connection.subscribe": result = JsonValue.Number(41L); break;
                case "authoring.subscribe":
                    if (NoAuthoring) return Json.Parse("{\"error\":{\"code\":\"NoAuthoring\",\"message\":\"no document service\"}}");
                    if (parameters.Find("filter")?.Find("kinds")?.Items.Any(k =>
                        (LegacySiblingOrder || AdjacentOnly) && k.AsString == "NodeMovedInSiblingOrder" ||
                        LegacySiblingOrder && k.AsString == "NodeOrderChanged") == true)
                        return Json.Parse("{\"error\":{\"code\":\"BadRequest\",\"message\":\"malformed or missing filter\"}}");
                    result = JsonValue.Number(73L); break;
                case "authoring.document":
                    result = JsonValue.NewObject().Set("scene", JsonValue.String(Entity))
                        .Set("provenance", JsonValue.String("HandAuthored")).Set("source", JsonValue.String("scene.txt"))
                        .Set("nodeCount", JsonValue.Number(2UL));
                    if (GuardedCapability is not null) result.Set("supportsGuardedPropertyTransactions", GuardedCapability);
                    if (TransformCapability is not null) result.Set("supportsGuardedTransformTransactions", TransformCapability);
                    if (DuplicateCapability is not null) result.Set("supportsGuardedDuplicateTransactions", DuplicateCapability);
                    if (NameCapability is not null) result.Set("supportsGuardedNameTransactions", NameCapability);
                    if (RenderLookCapability is not null)
                        result.Set("supportsGuardedRenderLookTransactions", RenderLookCapability);
                    break;
                case "authoring.submitTransaction":
                {
                    ulong count = (ulong)parameters.Find("commands")!.Items.Count;
                    result = JsonValue.NewObject().Set("first", JsonValue.Number(_ticket)).Set("count", JsonValue.Number(count));
                    string? error = NextError ?? (RejectCommands ? "NoDocument" : null);
                    if (error is not null && count > 0) Failures.Add(JsonValue.NewObject()
                        .Set("ticket", JsonValue.Number(_ticket)).Set("error", JsonValue.String(error)));
                    NextError = null;
                    _ticket += count;
                    break;
                }
                case "authoring.drainFailures": result = ToArray(Failures); Failures.Clear(); break;
                case "connection.drainEvents":
                case "authoring.drainEvents":
                {
                    string id = method == "connection.drainEvents" ? "41" : "73";
                    if (parameters.Find("subscription")?.NumberText != id) throw new InvalidOperationException("wrong subscription");
                    List<JsonValue> events = method == "connection.drainEvents" ? WorldEvents : AuthoringEvents;
                    result = EventError is null ? JsonValue.NewObject().Set("ok", ToArray(events))
                        : JsonValue.NewObject().Set("err", JsonValue.String(EventError));
                    events.Clear();
                    break;
                }
                case "control.step":
                    JsonValue image = parameters.Find("request")!.Find("image")!;
                    result = StepReport(image.IsString ? image.AsString : null); break;
                default: result = JsonValue.Null(); break;
            }
            return JsonValue.NewObject().Set("result", result);
        }
    }

    private sealed class CaptureDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "atlantis-mcp-m3-" + Guid.NewGuid().ToString("N"));
        public CaptureDirectory() => Directory.CreateDirectory(Path);
        public void Dispose()
        {
            foreach (string file in Directory.EnumerateFiles(Path)) File.Delete(file);
            Directory.Delete(Path);
        }
    }
}
