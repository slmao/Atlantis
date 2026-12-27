using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Editor.Model;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Authoring;
using Atlantis.Gameplay.Remote;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;

namespace Atlantis.Editor.Tests;

public static partial class Program
{
    private sealed class RenderingPanelFakeDocument : IAuthoringDocument
    {
        public static readonly TypeId TransformType = new(201), CameraType = new(202), CameraFogType = new(203),
            CameraBloomType = new(204), CameraShadowGradeType = new(205), CameraDofType = new(206),
            OffOnEnum = new(207), RenderableType = new(208);
        public static readonly FieldId FovY = new(1), NearZ = new(2), FarZ = new(3), Exposure = new(4),
            FogStruct = new(5), BloomStruct = new(6), ShadowGradeStruct = new(7), Ao = new(8), Taa = new(9),
            Ssgi = new(10), LookLutAsset = new(11), LookLutStrength = new(12), DofStruct = new(13),
            FogColor = new(21), FogDensity = new(22), FogHeight = new(23), FogHeightFalloff = new(24), FogMaxOpacity = new(25),
            BloomStrength = new(31), BloomThreshold = new(32),
            SgMode = new(41), SgStrength = new(42), SgLower = new(43), SgUpper = new(44),
            DofMode = new(51), DofFocusDistance = new(52), DofFarTransition = new(53), DofFarBlurRadius = new(54),
            PlanarReflection = new(61);

        private readonly List<(EntityGuid Id, string Name, TypeId[] Components)> _nodes = new();
        private readonly Dictionary<SceneAddress, PropertyValue> _values = new();
        public int BatchReadCalls { get; private set; }

        public IReadOnlyList<SchemaType> Schema { get; } =
        [
            new(TransformType, "asset_system::scene::Transform", TypeKind.Struct, 1, [], []),
            new(OffOnEnum, "asset_system::scene::Switch", TypeKind.Enum, 1, [],
                [new SchemaConstant("Off", 0), new SchemaConstant("On", 1)]),
            new(CameraType, "asset_system::scene::Camera", TypeKind.Struct, 1,
                [
                    new(FovY, "fovYRadians", TypeKind.Primitive, PrimitiveKind.Float32, default, FieldFlags.Serializable),
                    new(NearZ, "nearZ", TypeKind.Primitive, PrimitiveKind.Float32, default, FieldFlags.Serializable),
                    new(FarZ, "farZ", TypeKind.Primitive, PrimitiveKind.Float32, default, FieldFlags.Serializable),
                    new(Exposure, "exposureCompensationEv", TypeKind.Primitive, PrimitiveKind.Float32, default, FieldFlags.Serializable),
                    new(FogStruct, "fog", TypeKind.Struct, default, CameraFogType, FieldFlags.Serializable),
                    new(BloomStruct, "bloom", TypeKind.Struct, default, CameraBloomType, FieldFlags.Serializable),
                    new(ShadowGradeStruct, "shadowGrade", TypeKind.Struct, default, CameraShadowGradeType, FieldFlags.Serializable),
                    new(Ao, "ambientOcclusion", TypeKind.Enum, default, OffOnEnum, FieldFlags.Serializable),
                    new(Taa, "temporalAntialiasing", TypeKind.Enum, default, OffOnEnum, FieldFlags.Serializable),
                    new(Ssgi, "screenSpaceDiffuseGi", TypeKind.Enum, default, OffOnEnum, FieldFlags.Serializable),
                    new(LookLutAsset, "lookLutAsset", TypeKind.Primitive, PrimitiveKind.AssetGuid, default,
                        FieldFlags.Serializable | FieldFlags.AssetReference | FieldFlags.Optional),
                    new(LookLutStrength, "lookLutStrength", TypeKind.Primitive, PrimitiveKind.Float32, default, FieldFlags.Serializable),
                    new(DofStruct, "depthOfField", TypeKind.Struct, default, CameraDofType, FieldFlags.Serializable),
                ], []),
            new(CameraFogType, "asset_system::scene::CameraFog", TypeKind.Struct, 1,
                [
                    new(FogColor, "color", TypeKind.Primitive, PrimitiveKind.Vec3Float32, default, FieldFlags.Serializable),
                    new(FogDensity, "density", TypeKind.Primitive, PrimitiveKind.Float32, default, FieldFlags.Serializable),
                    new(FogHeight, "height", TypeKind.Primitive, PrimitiveKind.Float32, default, FieldFlags.Serializable),
                    new(FogHeightFalloff, "heightFalloff", TypeKind.Primitive, PrimitiveKind.Float32, default, FieldFlags.Serializable),
                    new(FogMaxOpacity, "maxOpacity", TypeKind.Primitive, PrimitiveKind.Float32, default, FieldFlags.Serializable),
                ], []),
            new(CameraBloomType, "asset_system::scene::CameraBloom", TypeKind.Struct, 1,
                [
                    new(BloomStrength, "strength", TypeKind.Primitive, PrimitiveKind.Float32, default, FieldFlags.Serializable),
                    new(BloomThreshold, "threshold", TypeKind.Primitive, PrimitiveKind.Float32, default, FieldFlags.Serializable),
                ], []),
            new(CameraShadowGradeType, "asset_system::scene::CameraShadowGrade", TypeKind.Struct, 1,
                [
                    new(SgMode, "mode", TypeKind.Enum, default, OffOnEnum, FieldFlags.Serializable),
                    new(SgStrength, "strength", TypeKind.Primitive, PrimitiveKind.Float32, default, FieldFlags.Serializable),
                    new(SgLower, "lower", TypeKind.Primitive, PrimitiveKind.Float32, default, FieldFlags.Serializable),
                    new(SgUpper, "upper", TypeKind.Primitive, PrimitiveKind.Float32, default, FieldFlags.Serializable),
                ], []),
            new(CameraDofType, "asset_system::scene::CameraDepthOfField", TypeKind.Struct, 1,
                [
                    new(DofMode, "mode", TypeKind.Enum, default, OffOnEnum, FieldFlags.Serializable),
                    new(DofFocusDistance, "focusDistance", TypeKind.Primitive, PrimitiveKind.Float32, default, FieldFlags.Serializable),
                    new(DofFarTransition, "farTransition", TypeKind.Primitive, PrimitiveKind.Float32, default, FieldFlags.Serializable),
                    new(DofFarBlurRadius, "farBlurRadius", TypeKind.Primitive, PrimitiveKind.Float32, default, FieldFlags.Serializable),
                ], []),
            new(RenderableType, "asset_system::scene::Renderable", TypeKind.Struct, 1,
                [
                    new(PlanarReflection, "planarReflection", TypeKind.Enum, default, OffOnEnum, FieldFlags.Serializable),
                ], []),
        ];

        public EntityGuid AddCamera(int id, string name)
        {
            EntityGuid guid = FakeDocument.Guid(id);
            _nodes.Add((guid, name, [TransformType, CameraType]));
            _values[new(guid, CameraType, FovY)] = PropertyValue.FromFloat32(1.0f);
            _values[new(guid, CameraType, NearZ)] = PropertyValue.FromFloat32(0.1f);
            _values[new(guid, CameraType, FarZ)] = PropertyValue.FromFloat32(100.0f);
            _values[new(guid, CameraType, Exposure)] = PropertyValue.FromFloat32(0.0f);
            _values[new(guid, CameraType, FogColor)] = PropertyValue.FromVec3(new Vector3(0.5f, 0.6f, 0.7f));
            _values[new(guid, CameraType, FogDensity)] = PropertyValue.FromFloat32(0.0f);
            _values[new(guid, CameraType, FogHeight)] = PropertyValue.FromFloat32(0.0f);
            _values[new(guid, CameraType, FogHeightFalloff)] = PropertyValue.FromFloat32(0.1f);
            _values[new(guid, CameraType, FogMaxOpacity)] = PropertyValue.FromFloat32(0.8f);
            _values[new(guid, CameraType, BloomStrength)] = PropertyValue.FromFloat32(0.0f);
            _values[new(guid, CameraType, BloomThreshold)] = PropertyValue.FromFloat32(1.0f);
            _values[new(guid, CameraType, SgMode)] = PropertyValue.FromEnum(0);
            _values[new(guid, CameraType, SgStrength)] = PropertyValue.FromFloat32(0.5f);
            _values[new(guid, CameraType, SgLower)] = PropertyValue.FromFloat32(0.0f);
            _values[new(guid, CameraType, SgUpper)] = PropertyValue.FromFloat32(0.5f);
            _values[new(guid, CameraType, Ao)] = PropertyValue.FromEnum(1);
            _values[new(guid, CameraType, Taa)] = PropertyValue.FromEnum(0);
            _values[new(guid, CameraType, Ssgi)] = PropertyValue.FromEnum(0);
            _values[new(guid, CameraType, LookLutAsset)] = PropertyValue.Absent;
            _values[new(guid, CameraType, LookLutStrength)] = PropertyValue.FromFloat32(1.0f);
            _values[new(guid, CameraType, DofMode)] = PropertyValue.FromEnum(0);
            _values[new(guid, CameraType, DofFocusDistance)] = PropertyValue.FromFloat32(5.0f);
            _values[new(guid, CameraType, DofFarTransition)] = PropertyValue.FromFloat32(0.5f);
            _values[new(guid, CameraType, DofFarBlurRadius)] = PropertyValue.FromFloat32(1.0f);
            return guid;
        }

        public EntityGuid AddRenderable(int id, string name, bool planarReflectionOn)
        {
            EntityGuid guid = FakeDocument.Guid(id);
            _nodes.Add((guid, name, [TransformType, RenderableType]));
            _values[new(guid, RenderableType, PlanarReflection)] = PropertyValue.FromEnum(planarReflectionOn ? 1 : 0);
            return guid;
        }

        public void SetPlanarReflection(EntityGuid node, bool on) =>
            _values[new(node, RenderableType, PlanarReflection)] = PropertyValue.FromEnum(on ? 1 : 0);

        public DocumentInfo? Info() => new(default, Provenance.HandAuthored, "rendering-0190.scene.txt", (ulong)_nodes.Count);
        public IReadOnlyList<NodeSummary> ListNodes() => _nodes.Select(n => new NodeSummary(n.Id, null, n.Name)).ToList();
        public IReadOnlyList<TypeId> ListComponents(EntityGuid node) =>
            _nodes.FirstOrDefault(n => n.Id == node).Components ?? [];
        public PropertyValue? GetProperty(SceneAddress address) => _values.TryGetValue(address, out var v) ? v : null;
        public IReadOnlyList<PropertyValue?> GetProperties(IReadOnlyList<SceneAddress> addresses)
        {
            ++BatchReadCalls;
            return addresses.Select(GetProperty).ToArray();
        }
        public EntityGuid? ActiveCamera() => _nodes.FirstOrDefault(n => n.Components.Contains(CameraType)).Id;
        public TransactionTicket SubmitTransaction(IReadOnlyList<Atlantis.Gameplay.Authoring.Command> commands) => default;
        public IReadOnlyList<Atlantis.Gameplay.Authoring.CommandFailure> DrainFailures() => [];
        public IReadOnlyList<Atlantis.Gameplay.Authoring.Event> DrainEvents() => [];
        public ApplyError? Apply() => null;
        public Outcome<ApplyReceipt, ApplyError> ApplyTracked() => Outcome<ApplyReceipt, ApplyError>.Err(default);
        public Outcome<ApplySnapshot, ApplyLookupError> ApplyStatus(ApplyId? id = null) => Outcome<ApplySnapshot, ApplyLookupError>.Err(default);
        public SaveError? Save() => null;
    }

    private static void PostProcessingChecks()
    {
        string[] paths = ["Camera.exposureCompensationEv", "Camera.fog.color", "Camera.fog.density", "Camera.fog.height",
            "Camera.fog.heightFalloff", "Camera.fog.maxOpacity", "Camera.bloom.strength", "Camera.bloom.threshold"];
        Check(paths.Select(PostProcessingPanel.GroupOf).GroupBy(group => group).Select(group => group.Count()).SequenceEqual([1, 5, 2]) &&
            PostProcessingPanel.GroupOf("Camera.fovYRadians") is null &&
            PostProcessingPanel.GroupOf("Camera.nearZ") is null &&
            PostProcessingPanel.GroupOf("Camera.farZ") is null,
            "post processing preserves original 8-path [1, 5, 2] groups and excludes lens fields");
        var document = new FakeDocument();
        var node = document.Add(1, null, LocalTransform.Identity, FakeDocument.CameraType);
        var tree = new DocumentTree();
        tree.Rebuild(document);
        var fields = PostProcessingPanel.Read(document, tree, node);
        Check(fields.All(field => field.Target.Address.Node == node && field.Target.IsCurrent(tree, true)),
            "post processing snapshots pin the addressed node, component and field stamps");
        var view = new PostProcessingView(1, 1, new DocumentToken(node, 4), node, "", true, fields);
        var editable = fields.First(field => field.Field.Editable && field.Field.Present);
        var draft = new PostProcessingDraft(view, editable, "0.35");
        Check(draft.CanSubmit(view) && !draft.CanSubmit(view with { Epoch = 2 }) && view.Label == "Unnamed camera",
            "post processing returning to a prior GUID requires a fresh view and draft");
        var legacy = view with { Writable = false };
        Check(!(draft with { View = legacy }).CanSubmit(legacy), "legacy post processing remains read-only");
        tree.Apply(new DocumentReopened(default), document);
        Check(!editable.Target.IsCurrent(tree, true), "rebuilding the same GUID retires its old post-processing target");

        // Spec 0190 R1: 21 Camera rendering/post-processing fields across 7 ordered groups, 5 switches, optional LUT, planar reflection scan.
        var fullDoc = new RenderingPanelFakeDocument();
        var cam = fullDoc.AddCamera(10, "Main Camera");
        var floor = fullDoc.AddRenderable(11, "Marble Floor", planarReflectionOn: true);
        var wall = fullDoc.AddRenderable(12, "Brick Wall", planarReflectionOn: false);
        var fullTree = new DocumentTree();
        fullTree.Rebuild(fullDoc);
        var fullFields = PostProcessingPanel.Read(fullDoc, fullTree, cam);
        Check(fullFields.Count == 21, "Spec 0190 panel reads all 21 rendering/post-processing camera leaves");
        var grouped = fullFields.GroupBy(f => f.Group).ToArray();
        Check(grouped.Select(g => g.Key).SequenceEqual(PostProcessingPanel.GroupOrder) &&
              grouped.Select(g => g.Count()).SequenceEqual([3, 4, 1, 4, 5, 2, 2]),
            "Spec 0190 fields organize into 7 canonical ordered groups with counts [3, 4, 1, 4, 5, 2, 2]");
        var switches = fullFields.Where(f => PostProcessingPanel.IsSwitchField(f.Field)).Select(f => f.Field.Path).ToArray();
        Check(switches.SequenceEqual([
            "Camera.ambientOcclusion",
            "Camera.screenSpaceDiffuseGi",
            "Camera.temporalAntialiasing",
            "Camera.depthOfField.mode",
            "Camera.shadowGrade.mode",
        ]), "Spec 0190 IsSwitchField identifies exactly the 5 Off/On rendering switches");
        Check(PostProcessingPanel.DisplayLabel(fullFields.Single(f => f.Field.Path == "Camera.ambientOcclusion").Field) == "Ambient Occlusion (SSAO)" &&
              PostProcessingPanel.DisplayLabel(fullFields.Single(f => f.Field.Path == "Camera.screenSpaceDiffuseGi").Field) == "Indirect Light (SSGI)" &&
              PostProcessingPanel.DisplayLabel(fullFields.Single(f => f.Field.Path == "Camera.temporalAntialiasing").Field) == "Temporal AA (TAA)" &&
              PostProcessingPanel.DisplayLabel(fullFields.Single(f => f.Field.Path == "Camera.lookLutAsset").Field) == "3D Look LUT" &&
              PostProcessingPanel.DisplayLabel(fullFields.Single(f => f.Field.Path == "Camera.exposureCompensationEv").Field) == "Compensation (EV)",
            "Spec 0190 DisplayLabel provides concise friendly labels");

        var fullView = new PostProcessingView(2, 1, new DocumentToken(cam, 7), cam, "Main Camera", true, fullFields);
        var lutField = fullFields.Single(f => f.Field.Path == "Camera.lookLutAsset");
        Check(!lutField.Field.Present && lutField.Field.Optional, "optional Camera.lookLutAsset starts absent");
        var lutDraft = new PostProcessingDraft(fullView, lutField, "");
        Check(lutDraft.CanSubmit(fullView) && !(lutDraft with { View = fullView with { Writable = false } }).CanSubmit(fullView with { Writable = false }),
            "Spec 0190 PostProcessingDraft.CanSubmit permits absent optional Camera.lookLutAsset when writable");

        int batchBefore = fullDoc.BatchReadCalls;
        PlanarReflectionSummary? activeRefl = PostProcessingPanel.FindActivePlanarReflection(fullDoc, fullTree);
        Check(fullDoc.BatchReadCalls == batchBefore + 1 && activeRefl is not null &&
              activeRefl.Node == floor && activeRefl.Label == "Marble Floor" && activeRefl.Target.IsCurrent(fullTree, true),
            "Spec 0190 FindActivePlanarReflection scans Renderables in one batch and pins the active surface target");
        fullDoc.SetPlanarReflection(floor, false);
        Check(PostProcessingPanel.FindActivePlanarReflection(fullDoc, fullTree) is null,
            "Spec 0190 FindActivePlanarReflection returns null when all Renderables have planarReflection Off");
        Check(PostProcessingPanel.FindActivePlanarReflection(document, tree) is null,
            "Spec 0190 FindActivePlanarReflection returns null gracefully when schema omits Renderable.planarReflection");
        _ = wall;
    }

    private static int RunPostProcessingRace(string executable, string scene, bool legacy)
    {
        string work = RuntimeProcess.NewWorkDirectory();
        using var runtime = RuntimeProcess.Start(new RuntimeLaunch(Path.GetFullPath(executable), scene, null, work));
        SessionInfo host = runtime.WaitForSession(TimeSpan.FromSeconds(25));
        using var peer = RemoteSession.Connect(host);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string attach = Path.Combine(work, "post-processing-relay.json");
        File.WriteAllText(attach, JsonSerializer.Serialize(new
        {
            protocol = SessionFile.Protocol, port = ((IPEndPoint)listener.LocalEndpoint).Port,
            token = host.Token, pid = host.Pid, scene = host.Scene.ToString()
        }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(70));
        HeldHierarchyReply? beforeSend = null, afterRead = null;
        int submits = 0, applies = 0;
        var relay = Relay();
        try
        {
            return AppBuilder.Configure(() => new SceneObjectUiApp(executable, scene, attach, Exercise))
                .UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        }
        finally
        {
            timeout.Cancel();
            try { relay.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
            finally { runtime.CloseMainWindow(); runtime.WaitForExit(TimeSpan.FromSeconds(8)); }
        }

        async Task Relay()
        {
            var token = timeout.Token;
            using var frontend = await listener.AcceptTcpClientAsync(token);
            using var backend = new TcpClient();
            await backend.ConnectAsync(IPAddress.Loopback, host.Port, token);
            using var f = frontend.GetStream();
            using var back = backend.GetStream();
            using var input = new StreamReader(f);
            using var output = new StreamWriter(f) { NewLine = "\n", AutoFlush = true };
            using var send = new StreamWriter(back) { NewLine = "\n", AutoFlush = true };
            using var read = new StreamReader(back);
            while (await input.ReadLineAsync(token) is string request)
            {
                string method = Json.Parse(request).Find("method")!.AsString;
                if (method == "authoring.submitTransaction") Interlocked.Increment(ref submits);
                if (method == "authoring.applyTracked") Interlocked.Increment(ref applies);
                if (Volatile.Read(ref beforeSend) is { } sending && sending.Method == method &&
                    ReferenceEquals(Interlocked.CompareExchange(ref beforeSend, null, sending), sending))
                { sending.Held.SetResult(); await sending.Release.Task.WaitAsync(token); }
                await send.WriteLineAsync(request.AsMemory(), token);
                string reply = (await read.ReadLineAsync(token))!;
                if (Volatile.Read(ref afterRead) is { } returned && returned.Method == method &&
                    ReferenceEquals(Interlocked.CompareExchange(ref afterRead, null, returned), returned))
                { returned.Held.SetResult(); await returned.Release.Task.WaitAsync(token); }
                if (legacy && method == "authoring.document")
                {
                    var line = Json.Parse(reply);
                    line.Find("result")?.Set("supportsGuardedPropertyTransactions", JsonValue.Bool(false));
                    reply = Json.Write(line);
                }
                await output.WriteLineAsync(reply.AsMemory(), token);
            }
        }

        async Task Exercise(MainWindow window)
        {
            T Field<T>(string name) where T : class => NameUiField<T>(window, name)!;
            static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PostProcessingView? View() => Field<PostProcessingView>("_postProcessingView");
            const string exposure = "Camera.exposureCompensationEv";
            var rows = Field<StackPanel>("_postProcessingRows");
            TextBox Input() => rows.GetVisualDescendants().OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == exposure);
            Button Set() => rows.GetVisualDescendants().OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Set " + exposure);
            float Value(EntityGuid camera) => peer.Authoring.GetProperty(SceneSchema.AddressOf(peer.Authoring.Schema,
                camera, "Camera", "exposureCompensationEv")!.Value).Value.AsFloat32();
            void Activate(EntityGuid camera)
            {
                peer.Authoring.Submit(new SetActiveCamera(camera));
                Require(peer.Authoring.DrainFailures().Count == 0 && peer.Authoring.ActiveCamera().Value == camera, "peer activated " + camera);
            }
            await NameUiWait(() => Field<ListBox>("_entities").ItemCount > 2, "attached Editor opened", 30);
            EntityGuid a = peer.Authoring.ActiveCamera().Value!.Value;
            EntityGuid b = new(Guid.NewGuid());
            var plan = SceneObjectPresets.Build(peer.Authoring.Schema, SceneObjectPreset.Camera, b,
                (ulong)peer.Authoring.ListNodes().Value.Count, null)!;
            peer.Authoring.SubmitTransaction(plan.Edit.Commands.Concat([new SetNodeName(b, "Alternate camera")]).ToArray());
            Require(peer.Authoring.DrainFailures().Count == 0, "two valid authored cameras");
            Click(Field<Button>("_postProcessingMode"));
            await NameUiWait(() => View()?.Camera == a, "camera A read", 30);
            int expectedFields = SchemaText.LeavesOf(peer.Authoring.Schema,
                SceneSchema.TypeOf(peer.Authoring.Schema, "Camera")!.Value)
                .Count(leaf => PostProcessingPanel.GroupOf(leaf.Path) is not null);
            Require(expectedFields == 21 && View()!.Fields.Count == expectedFields &&
                    Field<TextBlock>("_postProcessingGuid").Text == a.ToString(),
                "all 21 rendering/post-processing fields and authoritative GUID are displayed");
            if (legacy)
            {
                Require(!View()!.Writable && Input().IsReadOnly && !Set().IsEnabled && submits == 0, "legacy capability leaves all writes disabled");
                return;
            }

            float first = Value(a), second = Value(b);
            var delayed = new HeldHierarchyReply("authoring.activeCamera");
            Volatile.Write(ref afterRead, delayed);
            Field<EditorWorker>("_worker").ShowPostProcessing(true);
            await delayed.Held.Task.WaitAsync(timeout.Token);
            Activate(b);
            delayed.Release.SetResult();
            await NameUiWait(() => View()?.Camera == b, "late A read did not replace B", 25);
            Input().Focus();
            Input().Text = "1.5";
            Field<TextBox>("_hierarchySearch").Focus();
            Require(submits == 0 && Input().Text == "1.5", "focus loss leaves an explicit, unsubmitted draft");
            Activate(a);
            await NameUiWait(() => View()?.Camera == a && Field<PostProcessingDraft>("_postProcessingStale")?.View.Camera == b,
                "B draft becomes copy-only on camera switch");
            Require(Value(a) == first && Value(b) == second && submits == 0, "camera switch writes neither camera");
            Click(rows.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content,"Discard stale input")));

            Input().Text = "2";
            var heldWrite = new HeldHierarchyReply("authoring.submitTransaction");
            Volatile.Write(ref beforeSend, heldWrite);
            Click(Set());
            await heldWrite.Held.Task.WaitAsync(timeout.Token);
            Activate(b);
            heldWrite.Release.SetResult();
            await NameUiWait(() => View()?.Camera == b && Field<PostProcessingDraft>("_postProcessingPending") is null,
                "stale guarded write settled after B activation");
            Require(Value(a) == first && Value(b) == second && applies == 0 && !Field<Button>("_undo").IsEnabled,
                "host revision guard prevented write, history and Apply");
            var expired = Field<PostProcessingDraft>("_postProcessingStale");
            Click(rows.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content,"Discard stale input")));

            Input().Text = "2.5";
            var currentDraft = Field<PostProcessingDraft>("_postProcessingDraft");
            const BindingFlags local = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(MainWindow).GetField("_postProcessingPending", local)!.SetValue(window, expired);
            typeof(MainWindow).GetMethod("SettlePostProcessing", local)!.Invoke(window,
                [Field<EditorWorker>("_worker"), expired, new BatchReplayResult(BatchReplayState.Committed, "Delayed A settlement")]);
            Require(ReferenceEquals(currentDraft, Field<PostProcessingDraft>("_postProcessingDraft")) && Input().Text == "2.5",
                "delivered settlement for the retired camera leaves the new camera draft intact");
            Click(Set());
            await NameUiWait(() => Value(b) == 2.5f && Field<Button>("_undo").IsEnabled && Field<PostProcessingDraft>("_postProcessingPending") is null,
                "verified captured-camera edit creates one Undo");
            Activate(a);
            await NameUiWait(() => View()?.Camera == a, "new active camera read before Undo");
            Click(Field<Button>("_undo"));
            await NameUiWait(() => Value(b) == second && Field<Button>("_redo").IsEnabled, "Undo addressed inactive B");
            Click(Field<Button>("_redo"));
            await NameUiWait(() => Value(b) == 2.5f && Field<Button>("_undo").IsEnabled, "Redo addressed inactive B");
            await NameUiWait(() => View()?.Camera == a, "panel settled on the current camera after Redo");
            Require(Value(a) == first && peer.Authoring.ActiveCamera().Value == a, "Undo and Redo preserve current active camera A");
        }

        static void Require(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException(name);
            Console.WriteLine("PASS " + name);
        }
    }

    private static int RunRenderingPanel0190Ui(string runtime, string scene, string evidence)
    {
        Directory.CreateDirectory(evidence);
        var checks = new List<NameUiCheck>();
        int exit = 1;
        try
        {
            exit = AppBuilder.Configure(() => new RenderingPanel0190Application(runtime, scene, evidence, checks))
                .UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        }
        catch (Exception e) { checks.Add(new("0190 native verification host starts", false, e.ToString())); }
        File.WriteAllText(Path.Combine(evidence, "checks.json"), JsonSerializer.Serialize(new { scene, exit, checks },
            new JsonSerializerOptions { WriteIndented = true }));
        return exit;
    }

    private sealed class RenderingPanel0190Application(string runtime, string scene, string evidence, List<NameUiCheck> checks) : Application
    {
        public override void Initialize()
        {
            Styles.Add(new FluentTheme());
            EditorVisuals.Install(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
            var options = new EditorOptions(runtime, scene)
            {
                WorkspaceSettings = new WorkspaceLayoutStore(evidence),
            };
            var window = new MainWindow(options)
            {
                Title = "Atlantis Editor - 0190 Verification",
                Width = 1400,
                Height = 860,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
            };
            desktop.MainWindow = window;
            window.Opened += async (_, _) =>
            {
                int exit = 0;
                try { await VerifyRenderingPanel0190(window, scene, checks); }
                catch (Exception e)
                {
                    checks.Add(new("0190 verification completes", false, e.ToString()));
                    File.WriteAllText(Path.Combine(evidence, "failure.txt"), e.ToString());
                    exit = 1;
                }
                typeof(MainWindow).GetField("_leaveCloseApproved", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .SetValue(window, true);
                window.Close();
                desktop.Shutdown(exit);
            };
            base.OnFrameworkInitializationCompleted();
        }
    }

    private static async Task VerifyRenderingPanel0190(MainWindow window, string scene, List<NameUiCheck> checks)
    {
        const BindingFlags priv = BindingFlags.Instance | BindingFlags.NonPublic;
        T Field<T>(string name) => (T)typeof(MainWindow).GetField(name, priv)!.GetValue(window)!;
        object? FieldRaw(string name) => typeof(MainWindow).GetField(name, priv)!.GetValue(window);
        object? Invoke(string name, params object?[] args) => typeof(MainWindow).GetMethod(name, priv)!.Invoke(window, args);
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Verify(string description, bool ok, string detail = "")
        {
            checks.Add(new(description, ok, detail));
            Console.WriteLine((ok ? "[PASS] " : "[FAIL] ") + description + (detail.Length > 0 ? " (" + detail + ")" : ""));
            if (!ok) throw new InvalidOperationException(description + " " + detail);
        }

        var host = Field<ViewportHost>("_viewport");
        var selection = Field<Selection>("_selection");
        var undoButton = Field<Button>("_undo");
        var postProcBtn = Field<Button>("_postProcessingMode");
        var rows = Field<StackPanel>("_postProcessingRows");
        var tabs = Field<TabControl>("_assetTabs");
        var notice = Field<TextBlock>("_postProcessingNotice");
        PostProcessingView? View() => FieldRaw("_postProcessingView") as PostProcessingView;
        bool Pending() => FieldRaw("_postProcessingPending") is not null || Field<bool>("_planarReflectionPending");

        await NameUiWait(() => host.Window?.RuntimeChildIsHosted() == true &&
            Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows").Count >= 3 &&
            Field<bool>("_cameraInitialized"),
            "Editor connected and hosted viewport ready", 150);

        // Dismiss any leftover recovery dialog cleanly before running checks.
        await Task.Delay(300);
        if (FieldRaw("_recoveryWindow") is Window recoveryWin)
        {
            var discard = recoveryWin.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
                Equals(b.Content, "Discard Recovery Copy") || Equals(b.Content, "Confirm Discard"));
            if (discard is not null)
            {
                Click(discard);
                await Task.Delay(150);
                var confirm = recoveryWin.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
                    Equals(b.Content, "Confirm Discard"));
                if (confirm is not null) Click(confirm);
                await NameUiWait(() => FieldRaw("_recoveryWindow") is null, "stale recovery dialog dismissed", 15);
            }
        }

        // R4: verify closed button AutomationProperties.Name preserved and tooltip updated.
        Verify("R4 closed Post Processing button preserves AutomationProperties.Name and updated tooltip",
            AutomationProperties.GetName(postProcBtn) == "Post Processing" &&
            (ToolTip.GetTip(postProcBtn)?.ToString()?.Contains("SSAO", StringComparison.Ordinal) == true));

        // R4: switch to Assets tab, then open via Scene -> Rendering & Post Processing menu.
        tabs.SelectedIndex = 1;
        await NameUiWait(() => tabs.SelectedIndex == 1 && !postProcBtn.IsVisible, "switched to Assets tab", 10);
        var menuTriggers = Field<Button[]>("_mainMenuTriggers");
        var sceneMenuBtn = menuTriggers[2];
        var sceneFlyout = (Flyout)sceneMenuBtn.Flyout!;
        sceneFlyout.ShowAt(sceneMenuBtn);
        await NameUiWait(() => sceneFlyout.IsOpen, "Scene menu opened", 10);
        var sceneBody = (Panel)sceneFlyout.Content!;
        var menuItem = sceneBody.Children.OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Rendering & Post Processing");
        Click(menuItem);
        await NameUiWait(() => tabs.SelectedIndex == 0 && Field<bool>("_postProcessingVisible") && View() is not null,
            "Scene -> Rendering & Post Processing switches to Inspector tab and loads active camera", 45);
        Verify("R4 Scene -> Rendering & Post Processing opens panel from Assets tab",
            tabs.SelectedIndex == 0 && Field<bool>("_postProcessingVisible") && View() is not null);

        // R1/R2/R3: verify all 21 fields, 7 ordered groups, Scene Rendering overview card, 5 switches, swatch & LUT controls.
        var initialView = View()!;
        Verify("R1 panel loads all 21 Camera fields in 7 canonical ordered groups",
            initialView.Fields.Count == 21 &&
            initialView.Fields.Select(f => f.Group).Distinct().SequenceEqual(PostProcessingPanel.GroupOrder));

        TextBlock FindText(string name) => rows.GetVisualDescendants().OfType<TextBlock>()
            .Single(t => AutomationProperties.GetName(t) == name);
        Button FindButton(string name) => rows.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == name);
        CheckBox FindSwitch(string path) => rows.GetVisualDescendants().OfType<CheckBox>()
            .Single(c => AutomationProperties.GetName(c) == path);
        TextBox FindBox(string path) => rows.GetVisualDescendants().OfType<TextBox>()
            .Single(b => AutomationProperties.GetName(b) == path);

        var pathText = FindText("Scene Render Path text");
        var giQualityCombo = rows.GetVisualDescendants().OfType<ComboBox>()
            .Single(c => AutomationProperties.GetName(c) == "Scene GI Quality");
        var giCombo = rows.GetVisualDescendants().OfType<ComboBox>()
            .Single(c => AutomationProperties.GetName(c) == "Scene Diffuse GI");
        var specGiCombo = rows.GetVisualDescendants().OfType<ComboBox>()
            .Single(c => AutomationProperties.GetName(c) == "Scene Specular GI");
        var envButton = FindButton("Open Scene Environment");
        var reflStatus = FindText("Planar Reflection Status");
        Verify("R3 Scene Rendering overview displays render path, GI Quality, Diffuse GI, Specular GI, Scene Environment button, and Planar Reflection status",
            pathText.Text is "Forward" or "Deferred" && giQualityCombo.ItemCount >= 4 && giQualityCombo.IsEnabled &&
            giCombo.ItemCount == 4 && giCombo.IsEnabled &&
            specGiCombo.ItemCount == 2 && specGiCombo.IsEnabled &&
            envButton.IsEnabled &&
            (reflStatus.Text?.StartsWith("Planar reflection:", StringComparison.Ordinal) == true));

        string[] switchPaths =
        [
            "Camera.ambientOcclusion",
            "Camera.screenSpaceDiffuseGi",
            "Camera.temporalAntialiasing",
            "Camera.depthOfField.mode",
            "Camera.shadowGrade.mode",
        ];
        Verify("R2 all 5 switches, status pills, Fog swatch, and 3D LUT controls render",
            switchPaths.All(p => FindSwitch(p) is not null) &&
            FindText("Rendering Effects status text").Text!.EndsWith("/3 On", StringComparison.Ordinal) &&
            FindText("Depth of Field status text").Text is "On" or "Off" &&
            FindText("Shadow Grading status text").Text is "On" or "Off" &&
            FindButton("Camera.fog.color color swatch") is not null &&
            FindBox("Camera.fog.color") is not null &&
            FindButton("Set Camera.fog.color") is not null &&
            FindText("Camera.lookLutAsset value") is not null &&
            FindButton("Choose Camera.lookLutAsset") is not null &&
            FindButton("Clear Camera.lookLutAsset") is not null);

        if (!initialView.Writable)
        {
            Verify("R2/R3 imported read-only scene keeps all switches, swatch, LUT, and planar reflection writes disabled",
                switchPaths.All(p => !FindSwitch(p).IsEnabled) &&
                !FindButton("Camera.fog.color color swatch").IsEnabled &&
                !FindButton("Choose Camera.lookLutAsset").IsEnabled &&
                !FindButton("Clear Camera.lookLutAsset").IsEnabled &&
                (initialView.PlanarReflection is not null
                    ? !FindButton("Turn Off Planar Reflection").IsEnabled
                    : !FindButton("Enable Planar Reflection on Selected").IsEnabled));
        }
        else
        {
            // R2.1: one-click toggle switches + status pills + single Undo for SSAO, SSGI, TAA, DoF, Shadow Grading.
            async Task ToggleSwitchAndUndo(string path, string pillName, string label)
            {
                bool before = FindSwitch(path).IsChecked == true;
                string beforePill = FindText(pillName).Text ?? "";
                var toggle = FindSwitch(path);
                toggle.IsChecked = !before;
                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await NameUiWait(() => View() is { } v && !Pending() &&
                    v.Fields.Single(f => f.Field.Path == path).Field.Text == (!before ? "On" : "Off") &&
                    undoButton.IsEnabled, label + " toggle committed", 30);
                string afterPill = FindText(pillName).Text ?? "";
                Verify($"R2 one-click {label} switch commits and updates {pillName}",
                    FindSwitch(path).IsChecked == !before && afterPill != beforePill,
                    $"{beforePill} -> {afterPill}");

                Click(undoButton);
                await NameUiWait(() => View() is { } v && !Pending() &&
                    v.Fields.Single(f => f.Field.Path == path).Field.Text == (before ? "On" : "Off"),
                    label + " undone", 30);
                Verify($"R2 single Undo reverts {label} switch cleanly",
                    FindSwitch(path).IsChecked == before && (FindText(pillName).Text ?? "") == beforePill);
            }

            await ToggleSwitchAndUndo("Camera.ambientOcclusion", "Rendering Effects status text", "SSAO");
            await ToggleSwitchAndUndo("Camera.screenSpaceDiffuseGi", "Rendering Effects status text", "SSGI");
            await ToggleSwitchAndUndo("Camera.temporalAntialiasing", "Rendering Effects status text", "TAA");
            await ToggleSwitchAndUndo("Camera.depthOfField.mode", "Depth of Field status text", "Depth of Field");
            await ToggleSwitchAndUndo("Camera.shadowGrade.mode", "Shadow Grading status text", "Shadow Grading");

            // R2.1 draft guard: uncommitted numeric draft blocks switch and restores its visual check state.
            var exposureBox = FindBox("Camera.exposureCompensationEv");
            string origExposure = exposureBox.Text ?? "0";
            exposureBox.Focus();
            exposureBox.Text = "0.75";
            await NameUiWait(() => FieldRaw("_postProcessingDraft") is not null, "exposure text draft created", 10);
            var aoToggle = FindSwitch("Camera.ambientOcclusion");
            bool aoBefore = aoToggle.IsChecked == true;
            aoToggle.IsChecked = !aoBefore;
            aoToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Verify("R2 uncommitted text draft blocks switch commit and restores check state",
                aoToggle.IsChecked == aoBefore && !Pending() &&
                notice.Text == "Finish or cancel the other field edit first.");
            exposureBox.Text = origExposure;
            await NameUiWait(() => FieldRaw("_postProcessingDraft") is null, "exposure draft cleared", 10);

            // R2.2: Camera.fog.color inline swatch RGB/Hex picker commits 1 Undoable edit.
            string origFogColor = View()!.Fields.Single(f => f.Field.Path == "Camera.fog.color").Field.Text;
            var swatch = FindButton("Camera.fog.color color swatch");
            var colorFlyout = (Flyout)swatch.Flyout!;
            colorFlyout.ShowAt(swatch);
            await NameUiWait(() => colorFlyout.IsOpen, "fog color flyout opened", 10);
            var pickerPanel = (Panel)colorFlyout.Content!;
            var hexBox = pickerPanel.GetVisualDescendants().OfType<TextBox>()
                .Single(b => AutomationProperties.GetName(b) == "Camera.fog.color hex");
            var applyColor = pickerPanel.GetVisualDescendants().OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "Apply Camera.fog.color color");
            string targetHex = string.Equals(hexBox.Text, "#336699", StringComparison.OrdinalIgnoreCase) ? "#CC8844" : "#336699";
            hexBox.Text = targetHex;
            Click(applyColor);
            await NameUiWait(() => View() is { } v && !Pending() &&
                v.Fields.Single(f => f.Field.Path == "Camera.fog.color").Field.Text != origFogColor &&
                undoButton.IsEnabled, "fog color swatch commit settled", 30);
            Verify("R2 Camera.fog.color swatch picker commits via guarded CommitPostProcessing",
                View()!.Fields.Single(f => f.Field.Path == "Camera.fog.color").Field.Text != origFogColor);
            Click(undoButton);
            await NameUiWait(() => View() is { } v && !Pending() &&
                v.Fields.Single(f => f.Field.Path == "Camera.fog.color").Field.Text == origFogColor,
                "fog color undone", 30);
            Verify("R2 single Undo restores Camera.fog.color",
                View()!.Fields.Single(f => f.Field.Path == "Camera.fog.color").Field.Text == origFogColor);

            // R2.3: 3D Look LUT chooser Flyout opens cleanly and filters .cube textures.
            var chooseLut = FindButton("Choose Camera.lookLutAsset");
            var lutFlyout = (Flyout)chooseLut.Flyout!;
            lutFlyout.ShowAt(chooseLut);
            await NameUiWait(() => lutFlyout.IsOpen, "3D Look LUT flyout opened", 10);
            var lutBody = (Panel)lutFlyout.Content!;
            var lutList = lutBody.GetVisualDescendants().OfType<ListBox>()
                .Single(l => AutomationProperties.GetName(l) == "Camera.lookLutAsset choices");
            await Task.Delay(300);
            var lutItems = lutList.ItemsSource?.OfType<Atlantis.Gameplay.Assets.AssetSummary>().ToArray() ?? [];
            Verify("R2 3D Look LUT chooser filters exclusively .cube texture assets",
                lutItems.All(a => a.Type == Atlantis.Gameplay.Assets.AssetType.Texture &&
                                  a.Source.EndsWith(".cube", StringComparison.OrdinalIgnoreCase)),
                $"{lutItems.Length} .cube LUT(s)");
            if (lutItems.Length > 0 && !View()!.Fields.Single(f => f.Field.Path == "Camera.lookLutAsset").Field.Present)
            {
                lutList.SelectedItem = lutItems[0];
                var applyLut = lutBody.GetVisualDescendants().OfType<Button>()
                    .Single(b => AutomationProperties.GetName(b) == "Apply Camera.lookLutAsset");
                Click(applyLut);
                await NameUiWait(() => View() is { } v && !Pending() &&
                    v.Fields.Single(f => f.Field.Path == "Camera.lookLutAsset").Field.Present,
                    "3D Look LUT committed", 30);
                Verify("R2 3D Look LUT Choose commits optional asset and enables Clear",
                    FindButton("Clear Camera.lookLutAsset").IsEnabled);
                Click(FindButton("Clear Camera.lookLutAsset"));
                await NameUiWait(() => View() is { } v && !Pending() &&
                    !v.Fields.Single(f => f.Field.Path == "Camera.lookLutAsset").Field.Present,
                    "3D Look LUT cleared", 30);
                Verify("R2 3D Look LUT Clear restores absent state",
                    FindText("Camera.lookLutAsset value").Text == "None");
                Click(undoButton);
                await NameUiWait(() => View() is { } v && !Pending() &&
                    v.Fields.Single(f => f.Field.Path == "Camera.lookLutAsset").Field.Present, "LUT clear undone", 30);
                Click(undoButton);
                await NameUiWait(() => View() is { } v && !Pending() &&
                    !v.Fields.Single(f => f.Field.Path == "Camera.lookLutAsset").Field.Present, "LUT set undone", 30);
            }
            else
            {
                lutFlyout.Hide();
            }

            // R3: Planar Reflection Enable on Selected -> Select & Focus -> Turn Off -> Undo.
            var initialRefl = View()!.PlanarReflection;
            if (initialRefl is not null)
            {
                var otherNode = Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows")
                    .First(r => r.Node != initialRefl.Node).Node;
                Invoke("SetSelection", otherNode, false);
                Click(FindButton("Select Planar Reflection"));
                await NameUiWait(() => selection.Node == initialRefl.Node, "Select & Focus selects active planar reflector", 15);
                Click(FindButton("Turn Off Planar Reflection"));
                await NameUiWait(() => View() is { } v && !Pending() && v.PlanarReflection is null,
                    "Planar reflection turned off", 30);
                Verify("R3 Turn Off disables planar reflection and updates status",
                    FindText("Planar Reflection Status").Text == "Planar reflection: Off");
                Click(FindButton("Enable Planar Reflection on Selected"));
                await NameUiWait(() => View() is { } v && !Pending() && v.PlanarReflection?.Node == initialRefl.Node,
                    "Planar reflection re-enabled on selected mesh", 30);
                Verify("R3 Enable on Selected activates planar reflection on selected Renderable",
                    View()!.PlanarReflection?.Node == initialRefl.Node);
                Click(undoButton);
                await NameUiWait(() => View() is { } v && !Pending() && v.PlanarReflection is null, "Enable undone", 30);
                Click(undoButton);
                await NameUiWait(() => View() is { } v && !Pending() && v.PlanarReflection?.Node == initialRefl.Node,
                    "Turn Off undone", 30);
                Verify("R3 Planar Reflection Undo restores initial active surface",
                    View()!.PlanarReflection?.Node == initialRefl.Node);
            }
            else
            {
                var meshRow = Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows")
                    .First(r => WorkspacePresentation.ComponentKindsOf(r)
                        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Contains("Renderable", StringComparer.Ordinal));
                Invoke("SetSelection", meshRow.Node, false);
                await NameUiWait(() => FindButton("Enable Planar Reflection on Selected").IsEnabled,
                    "Enable on Selected enabled for selected Renderable", 15);
                Click(FindButton("Enable Planar Reflection on Selected"));
                await NameUiWait(() => View() is { } v && !Pending() && v.PlanarReflection?.Node == meshRow.Node,
                    "Planar reflection enabled on selected mesh", 30);
                Verify("R3 Enable on Selected activates planar reflection and shows active surface",
                    View()!.PlanarReflection?.Node == meshRow.Node &&
                    FindButton("Select Planar Reflection") is not null &&
                    FindButton("Turn Off Planar Reflection") is not null);
                var otherNode = Field<IReadOnlyList<HierarchyRow>>("_hierarchyRows")
                    .First(r => r.Node != meshRow.Node).Node;
                Invoke("SetSelection", otherNode, false);
                Click(FindButton("Select Planar Reflection"));
                await NameUiWait(() => selection.Node == meshRow.Node, "Select & Focus selects active planar reflector", 15);
                Verify("R3 Select & Focus selects active planar reflector in Hierarchy", selection.Node == meshRow.Node);
                Click(FindButton("Turn Off Planar Reflection"));
                await NameUiWait(() => View() is { } v && !Pending() && v.PlanarReflection is null,
                    "Planar reflection turned off", 30);
                Verify("R3 Turn Off clears planar reflection", FindText("Planar Reflection Status").Text == "Planar reflection: Off");
                Click(undoButton);
                await NameUiWait(() => View() is { } v && !Pending() && v.PlanarReflection?.Node == meshRow.Node,
                    "Turn Off undone", 30);
                Click(undoButton);
                await NameUiWait(() => View() is { } v && !Pending() && v.PlanarReflection is null,
                    "Enable undone", 30);
                Verify("R3 single Undo steps restore Planar Reflection cleanly", View()!.PlanarReflection is null);
            }
        }

        // R4: Closing via right-pane toggle restores Selection Inspector and "Post Processing" name.
        Click(postProcBtn);
        await NameUiWait(() => !Field<bool>("_postProcessingVisible"), "closed Rendering & Post Processing panel", 10);
        Verify("R4 closing panel restores Selection Inspector and Post Processing AutomationProperties.Name",
            !Field<bool>("_postProcessingVisible") && AutomationProperties.GetName(postProcBtn) == "Post Processing");
    }
}
