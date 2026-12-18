using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Atlantis.Engine;
using Atlantis.Gameplay;
using BlankProject.GameLogic;
using RuinsPrototype.GameLogic;

namespace Atlantis.Engine.Tests;

// Matches C11MixedLayoutComponent in tests/csharp/component_layout_c11_test.c byte-for-byte (Spec 0208 R1).
[AtlantisComponent]
public partial struct MixedLayoutComponent
{
    public byte Tag;
    public Vector2 V2;
    public Vector3 V3;
    public EntityGuid Id;
    public double Timestamp;
    public byte Flags;
}

internal static class Program
{
    private static readonly EntityGuid[] ShowcaseBatchGuids =
    {
        EntityGuid.Parse("05a37f62-c177-43db-a171-5a974592ae42"),
        EntityGuid.Parse("d4727d10-a3f2-4a31-a7c1-1038edfcda2a"),
        EntityGuid.Parse("844a8520-eb3b-421b-bc90-59c35315b8b3"),
        EntityGuid.Parse("19979950-9982-4da7-897a-3b2e43c13cfd"),
        EntityGuid.Parse("874649ec-0eec-48b3-aeba-5bea7494b7db"),
    };

    private static int Main(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine(
                "usage: Atlantis.Engine.Tests <fixed-step|game-module|actions-replay|components-physics|m2a-prototype-headless|m2a-prototype-live|live-clean|live-exception|live-update-exception|live-batch-record|live-replay-verify> [...]");
            return 2;
        }

        string suite = args[0];
        var opts = ParseOptions(args);
        try
        {
            switch (suite)
            {
                case "fixed-step":
                    TestFixedStepLoop();
                    break;
                case "game-module":
                    TestTemplateGameModuleAndMetadata();
                    break;
                case "actions-replay":
                    TestActionsAndHeadlessReplay();
                    break;
                case "components-physics":
                    TestComponentsPhysicsAndController();
                    break;
                case "m2a-prototype-headless":
                    TestM2APrototypeHeadless(opts);
                    break;
                case "m2a-prototype-live":
                    TestM2APrototypeLive(opts);
                    break;
                case "live-clean":
                    TestLiveHostCleanRun(opts);
                    break;
                case "live-exception":
                    TestLiveHostExceptionTeardown(opts);
                    break;
                case "live-update-exception":
                    TestLiveHostUpdateExceptionTeardown(opts);
                    break;
                case "live-batch-record":
                    TestLiveBatchRecordAndTiming(opts);
                    break;
                case "live-replay-verify":
                    TestLiveReplayEquivalence(opts);
                    break;
                default:
                    Console.Error.WriteLine($"Unknown test suite: {suite}");
                    return 2;
            }
            Console.WriteLine($"Atlantis.Engine.Tests [{suite}]: PASS");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Atlantis.Engine.Tests [{suite}]: FAIL\n{ex}");
            return 1;
        }
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 1; i + 1 < args.Length; i += 2) map[args[i]] = args[i + 1];
        return map;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Assertion failed: " + message);
    }

    private static void TestFixedStepLoop()
    {
        bool threw = false;
        try { _ = new FixedStepLoop(0.0f); } catch (ArgumentOutOfRangeException) { threw = true; }
        Assert(threw, "FixedStepLoop must reject non-positive fixedDeltaTime");

        var loop = new FixedStepLoop(fixedDeltaTime: 1.0f / 60.0f, maxFrameDelta: 0.25, maxFixedStepsPerFrame: 4);
        Assert(loop.Advance(-0.1) == 0, "negative dt produces 0 steps");
        Assert(loop.Advance(double.NaN) == 0, "NaN dt produces 0 steps");
        Assert(loop.Advance(0.01) == 0, "10ms < 16.67ms produces 0 steps");
        int steps = loop.Advance(0.01);
        Assert(steps == 1, $"20ms total produces 1 step, got {steps}");
        loop.RecordCompletedTick();
        Assert(loop.TickCount == 1, "TickCount increments on RecordCompletedTick");

        // Spiral-of-death cap: huge wall delta clamps and caps at MaxFixedStepsPerFrame (4).
        int capped = loop.Advance(5.0);
        Assert(capped == 4, $"huge dt must cap at 4 steps, got {capped}");
        Assert(loop.Accumulator == 0.0, "accumulator resets after hitting MaxFixedStepsPerFrame cap");
    }

    private static void TestTemplateGameModuleAndMetadata()
    {
        // Pure-managed GameLogic movement via InputActionMap, OnUpdate, and Escape exit check.
        var world = new MockWorld();
        world.Entities[GameModule.CubeEntity] = TransformData.Identity;
        var input = new MockInput();
        var ctx = new MockContext(world, input, GameModule.CreateDefaultInputActions());
        var module = new GameModule();

        module.OnStart(ctx);
        input.DownKeys.Add(KeyCode.D);
        input.DownKeys.Add(KeyCode.W);
        module.OnFixedTick(ctx, 1.0f / 60.0f);
        module.OnUpdate(ctx, 1.0f / 60.0f);

        TransformData moved = world.Entities[GameModule.CubeEntity];
        Assert(moved.Position.X > 0.03f, $"expected +X movement with D held, got {moved.Position.X}");
        Assert(moved.Position.Z < -0.03f, $"expected -Z movement with W held, got {moved.Position.Z}");
        Assert(moved.EulerAnglesRadians.Y > 0.005f, "expected gentle idle yaw advance");
        Assert(module.UpdateCount == 1, $"expected UpdateCount == 1, got {module.UpdateCount}");
        Assert(!ctx.ExitRequested, "exit should not be requested yet");

        input.PressedKeys.Add(KeyCode.Escape);
        module.OnFixedTick(ctx, 1.0f / 60.0f);
        Assert(ctx.ExitRequested, "Escape press must call RequestExit()");
        module.OnShutdown(ctx);

        // Mechanical ADR 0243/0246 metadata check: GameModule's assembly must have zero P/Invoke or pointers.
        Assembly gameAsm = typeof(GameModule).Assembly;
        foreach (Type type in gameAsm.GetTypes())
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static |
                                       BindingFlags.Instance | BindingFlags.DeclaredOnly;
            foreach (MethodInfo method in type.GetMethods(flags))
            {
                Assert((method.Attributes & MethodAttributes.PinvokeImpl) == 0,
                    $"PinvokeImpl forbidden in {type.FullName}.{method.Name}");
                Assert(!method.ReturnType.IsPointer,
                    $"Pointer return type forbidden in {type.FullName}.{method.Name}");
                foreach (ParameterInfo p in method.GetParameters())
                {
                    Assert(!p.ParameterType.IsPointer,
                        $"Pointer parameter forbidden in {type.FullName}.{method.Name}({p.Name})");
                }
            }
        }
    }

    private static void TestActionsAndHeadlessReplay()
    {
        // 1. InputActionMap digital, pointer, 1D/2D axis clamping, and JSON v1 round-trip.
        InputActionMap map = new InputActionMap()
            .BindAction("Jump", KeyCode.Space)
            .BindPointerAction("Fire", PointerButton.Left)
            .BindAxis1D("Throttle", KeyCode.S, KeyCode.W)
            .BindAxis2D("Move", KeyCode.A, KeyCode.D, KeyCode.S, KeyCode.W);

        string json = map.ToJson();
        InputActionMap roundTripped = InputActionMap.FromJson(json);

        var input = new MockInput();
        IInputActions actions = roundTripped.CreateEvaluator(input);
        Assert(!actions.IsActionPressed("Jump"), "Jump starts released");
        Assert(!actions.IsActionPressed("Fire"), "Fire starts released");
        Assert(actions.ReadAxis1D("Throttle") == 0.0f, "Throttle starts 0");

        input.DownKeys.Add(KeyCode.Space);
        input.PressedKeys.Add(KeyCode.Space);
        input.PointerButtons = PointerButton.Left;
        input.DownKeys.Add(KeyCode.W);
        input.DownKeys.Add(KeyCode.D);

        Assert(actions.IsActionPressed("Jump"), "Jump should be pressed");
        Assert(actions.WasActionJustPressed("Jump"), "Jump just pressed");
        Assert(actions.IsActionPressed("Fire"), "Fire pointer action pressed");
        Assert(actions.ReadAxis1D("Throttle") == 1.0f, "W gives Throttle +1");

        Vector2 diag = actions.ReadAxis2D("Move");
        Assert(MathF.Abs(diag.Length() - 1.0f) < 1e-5f, $"diagonal 2D axis must normalize to unit length, got {diag}");
        Assert(diag.X > 0.7f && diag.Y > 0.7f, $"expected (+0.707, +0.707), got {diag}");

        input.DownKeys.Add(KeyCode.S);
        Assert(actions.ReadAxis1D("Throttle") == 0.0f, "W + S cancel to 0");

        bool badSchemaThrew = false;
        try { _ = InputActionMap.FromJson("{\"schemaVersion\":99}"); } catch (FormatException) { badSchemaThrew = true; }
        Assert(badSchemaThrew, "unsupported input_actions.json schemaVersion must throw");

        // 2. Sparse atlantis.input_replay/1 recording, JSONL round-trip, and zero-allocation steady-state check.
        AssetGuid sceneGuid = AssetGuid.Parse("20300000-0000-4000-8000-000000000002");
        var writer = new InputReplayWriter(sceneGuid, 1.0f / 60.0f);
        for (ulong t = 0; t < 20; ++t)
        {
            InputSnapshot snap = t switch
            {
                0 => InputSnapshot.WithKeys(new[] { KeyCode.D }, pressed: new[] { KeyCode.D }),
                < 5 => InputSnapshot.WithKeys(new[] { KeyCode.D }),
                5 => InputSnapshot.WithKeys(new[] { KeyCode.D, KeyCode.W }, pressed: new[] { KeyCode.W }),
                < 10 => InputSnapshot.WithKeys(new[] { KeyCode.D, KeyCode.W }),
                10 => InputSnapshot.WithKeys(new[] { KeyCode.W }, released: new[] { KeyCode.D }),
                < 15 => InputSnapshot.WithKeys(new[] { KeyCode.W }),
                15 => InputSnapshot.WithKeys(Array.Empty<KeyCode>(), released: new[] { KeyCode.W }),
                _ => InputSnapshot.Empty,
            };
            writer.RecordTick(t, in snap);
        }

        // Steady-state recording with unchanged input must allocate 0 bytes.
        InputSnapshot steadySnap = InputSnapshot.Empty;
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (ulong t = 20; t < 120; ++t) writer.RecordTick(t, in steadySnap);
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert(allocAfter - allocBefore == 0,
            $"steady-state InputReplayWriter.RecordTick allocated {allocAfter - allocBefore} bytes");

        InputReplay built = writer.Build();
        Assert(built.TickCount == 120, $"expected 120 ticks, got {built.TickCount}");
        Assert(built.Events.Count == 4, $"sparse replay should emit only 4 transition events, got {built.Events.Count}");

        InputReplay parsed = InputReplay.Parse(built.ToJsonLines());
        Assert(parsed.SceneGuid == sceneGuid, "SceneGuid round-trip");
        Assert(parsed.TickCount == 120, "TickCount round-trip");
        Assert(parsed.Events.Count == 4, "Events count round-trip");

        // 3. Headless ReplayRunner determinism: two independent runs produce bit-identical transforms.
        var worldA = new MockWorld();
        var worldB = new MockWorld();
        worldA.Entities[GameModule.CubeEntity] = TransformData.Identity;
        worldB.Entities[GameModule.CubeEntity] = TransformData.Identity;

        var modA = new GameModule();
        var modB = new GameModule();
        ulong ticksA = ReplayRunner.RunHeadless(modA, worldA, parsed, GameModule.CreateDefaultInputActions());
        ulong ticksB = ReplayRunner.RunHeadless(modB, worldB, parsed, GameModule.CreateDefaultInputActions());

        Assert(ticksA == 120 && ticksB == 120, $"expected 120 headless ticks, got {ticksA} / {ticksB}");
        Assert(modA.UpdateCount == 120 && modB.UpdateCount == 120, "headless OnUpdate count must match ticks");
        TransformData trA = worldA.Entities[GameModule.CubeEntity];
        TransformData trB = worldB.Entities[GameModule.CubeEntity];
        Assert(trA == trB, $"headless replay runs diverged: {trA} vs {trB}");
        Assert(trA.Position.X > 0.4f && trA.Position.Z < -0.4f, $"expected movement in replay, got {trA.Position}");
    }

    private static void TestComponentsPhysicsAndController()
    {
        // 1. Source Generator layout parity vs C11MixedLayoutComponent (56 bytes: offsets 0, 4, 12, 24, 40, 48).
        Atlantis.Generated.AtlantisGeneratedComponents.VerifyAllLayouts();
        ComponentLayoutDescriptor layout = MixedLayoutComponent.AtlantisLayout;
        Assert(layout.SizeBytes == 56, $"expected C11 size 56, got {layout.SizeBytes}");
        Assert(layout.AlignmentBytes == 8, $"expected C11 alignment 8, got {layout.AlignmentBytes}");
        Assert(layout.Fields.Count == 6, $"expected 6 fields, got {layout.Fields.Count}");
        int[] expectedOffsets = { 0, 4, 12, 24, 40, 48 };
        for (int i = 0; i < expectedOffsets.Length; ++i)
            Assert(layout.Fields[i].OffsetBytes == expectedOffsets[i],
                $"field {layout.Fields[i].Name} offset {layout.Fields[i].OffsetBytes} != C11 {expectedOffsets[i]}");
        ComponentLayout.VerifyLayout<MixedLayoutComponent>(layout);

        string schemaJson = Atlantis.Generated.AtlantisGeneratedComponents.ExportSchemaJson();
        using (JsonDocument doc = JsonDocument.Parse(schemaJson))
        {
            Assert(doc.RootElement.GetProperty("schema").GetString() == ComponentLayout.SchemaId, "bad schema id");
            Assert(doc.RootElement.GetProperty("components").GetArrayLength() >= 4, "expected generated components in schema");
        }

        // 1b. Zero-load PE AssemblyMetadata("Atlantis.GameplaySchema") extraction (Spec 0209 R3).
        Assert(!GameplaySchemaReader.TryReadRawSchemaFromAssemblyPe(typeof(GameHost).Assembly.Location, out _),
            "Atlantis.Engine assembly itself must not carry user GameplaySchema metadata");
        string peCopyPath = Path.Combine(Path.GetTempPath(), $"atlantis_pe_unloaded_{Environment.ProcessId}.dll");
        File.Copy(typeof(Program).Assembly.Location, peCopyPath, overwrite: true);
        try
        {
            GameplaySchemaDocument peDoc = GameplaySchemaReader.ReadFromAssemblyPe(peCopyPath);
            Assert(peDoc.Schema == ComponentLayout.SchemaId, "PE schema id mismatch");
            Assert(peDoc.Components.Count == Atlantis.Generated.AtlantisGeneratedComponents.All.Count,
                $"PE component count {peDoc.Components.Count} != generated {Atlantis.Generated.AtlantisGeneratedComponents.All.Count}");
            for (int i = 0; i < peDoc.Components.Count; ++i)
            {
                ComponentLayoutDescriptor expected = Atlantis.Generated.AtlantisGeneratedComponents.All[i];
                ComponentLayoutDescriptor actual = peDoc.Components[i];
                Assert(actual.TypeName == expected.TypeName && actual.TypeId == expected.TypeId &&
                       actual.SizeBytes == expected.SizeBytes && actual.AlignmentBytes == expected.AlignmentBytes &&
                       actual.Fields.Count == expected.Fields.Count,
                    $"PE metadata mismatch for {expected.TypeName}");
            }
            foreach (Assembly loaded in AppDomain.CurrentDomain.GetAssemblies())
            {
                Assert(!string.Equals(loaded.Location, peCopyPath, StringComparison.OrdinalIgnoreCase),
                    "GameplaySchemaReader must never load the inspected DLL into AppDomain");
            }
        }
        finally
        {
            // Immediate delete succeeds on Windows only when the DLL was never loaded or left locked.
            File.Delete(peCopyPath);
        }

        // 2. Dense unmanaged ComponentStore CRUD + 0-byte steady-state lookup/update check.
        var store = new ComponentStore();
        EntityGuid e1 = EntityGuid.Parse("20800000-0000-4000-8000-000000000901");
        EntityGuid e2 = EntityGuid.Parse("20800000-0000-4000-8000-000000000902");
        store.Set(e1, new PlayerProgress { CrystalsCollected = 2, RetryCount = 1, LastGrounded = 1 });
        store.Set(e2, new PlayerProgress { CrystalsCollected = 5, RetryCount = 0, LastGrounded = 0 });
        Assert(store.Count<PlayerProgress>() == 2 && store.Has<PlayerProgress>(e1), "ComponentStore Set/Has");
        Assert(store.TryGet(e1, out PlayerProgress p1) && p1.CrystalsCollected == 2, "ComponentStore TryGet");
        int visitedSum = 0;
        store.ForEach((EntityGuid _, ref PlayerProgress p) => { p.CrystalsCollected += 1; visitedSum += p.CrystalsCollected; });
        Assert(visitedSum == 9, $"expected ForEach sum 9, got {visitedSum}");

        long compAlloc0 = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 64; ++i)
        {
            store.TryGet(e1, out PlayerProgress tmp);
            tmp.RetryCount = i;
            store.Set(e1, in tmp);
        }
        long compAlloc1 = GC.GetAllocatedBytesForCurrentThread();
        Assert(compAlloc1 - compAlloc0 == 0, $"steady-state ComponentStore allocated {compAlloc1 - compAlloc0} bytes");
        Assert(store.Remove<PlayerProgress>(e1) && !store.Has<PlayerProgress>(e1) && store.Count<PlayerProgress>() == 1, "ComponentStore Remove");
        store.RemoveAll(e2);
        Assert(store.Count<PlayerProgress>() == 0, "ComponentStore RemoveAll");

        // 3. PhysicsWorld static AABB, Raycast, OverlapBox, and TriggerVolume Enter/Stay/Exit + 0-byte steady-state check.
        var physics = new PhysicsWorld();
        EntityGuid floor = EntityGuid.Parse("20800000-0000-4000-8000-000000000910");
        EntityGuid step = EntityGuid.Parse("20800000-0000-4000-8000-000000000911");
        EntityGuid wall = EntityGuid.Parse("20800000-0000-4000-8000-000000000912");
        EntityGuid ceiling = EntityGuid.Parse("20800000-0000-4000-8000-000000000913");
        EntityGuid trig = EntityGuid.Parse("20800000-0000-4000-8000-000000000914");
        EntityGuid actor = EntityGuid.Parse("20800000-0000-4000-8000-000000000915");

        physics.AddStaticBox(floor, new Aabb(new Vector3(-10, -1, -10), new Vector3(10, 0, 10)));
        physics.AddStaticBox(step, new Aabb(new Vector3(1.5f, 0.0f, -2.0f), new Vector3(3.0f, 0.25f, 2.0f)));
        physics.AddStaticBox(wall, new Aabb(new Vector3(4.0f, 0.0f, -2.0f), new Vector3(5.0f, 3.0f, 2.0f)));
        physics.AddStaticBox(ceiling, new Aabb(new Vector3(-4.0f, 2.0f, -2.0f), new Vector3(-2.0f, 2.5f, 2.0f)));
        physics.AddTriggerBox(trig, new Aabb(new Vector3(-1, 0, -1), new Vector3(1, 2, 1)), "Zone");

        Assert(physics.Raycast(new Vector3(0, 5, 0), -Vector3.UnitY, 10.0f, PhysicsLayers.World, out RaycastHit hit), "Raycast should hit floor");
        Assert(hit.Entity == floor && MathF.Abs(hit.Distance - 5.0f) < 1e-4f && hit.Normal == Vector3.UnitY, $"unexpected ray hit: {hit}");
        var overlaps = new List<EntityGuid>(4);
        Assert(physics.OverlapBox(new Aabb(new Vector3(1.4f, 0.1f, -0.5f), new Vector3(1.6f, 0.2f, 0.5f)), PhysicsLayers.World, overlaps) == 1 && overlaps[0] == step,
            "OverlapBox must detect step");

        var events = new List<TriggerEvent>(4);
        Aabb inBox = Aabb.FromFeetCapsule(Vector3.Zero, 0.3f, 1.5f);
        Aabb outBox = Aabb.FromFeetCapsule(new Vector3(8, 0, 0), 0.3f, 1.5f);
        Assert(physics.EvaluateTriggers(actor, in inBox, PhysicsLayers.Player, events) == 1 && events[0].Kind == TriggerEventKind.Enter, "first overlap must emit Enter");
        Assert(physics.EvaluateTriggers(actor, in inBox, PhysicsLayers.Player, events) == 1 && events[0].Kind == TriggerEventKind.Stay, "second overlap must emit Stay");
        long trigAlloc0 = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 64; ++i) physics.EvaluateTriggers(actor, in inBox, PhysicsLayers.Player, events);
        long trigAlloc1 = GC.GetAllocatedBytesForCurrentThread();
        Assert(trigAlloc1 - trigAlloc0 == 0, $"steady-state EvaluateTriggers allocated {trigAlloc1 - trigAlloc0} bytes");
        Assert(physics.EvaluateTriggers(actor, in outBox, PhysicsLayers.Player, events) == 1 && events[0].Kind == TriggerEventKind.Exit, "leaving must emit Exit");

        physics.EvaluateTriggers(actor, in inBox, PhysicsLayers.Player, events);
        physics.SetTriggerEnabled(trig, false);
        Assert(physics.EvaluateTriggers(actor, in inBox, PhysicsLayers.Player, events) == 1 && events[0].Kind == TriggerEventKind.Exit, "disabling trigger must emit Exit");

        // 4. CharacterController step-up, wall block, jump + ceiling clamp, Teleport, and 0-byte steady-state check.
        var ctrl = new CharacterController(new Vector3(0.0f, 0.0f, 0.0f));
        const float dt = 1.0f / 60.0f;
        ctrl.Step(physics, Vector2.Zero, false, false, dt);
        Assert(ctrl.IsGrounded, "controller must start grounded on floor");

        bool sawStepUp = false;
        bool sawWall = false;
        float maxY = 0.0f;
        for (int i = 0; i < 60; ++i)
        {
            CharacterMoveResult r = ctrl.Step(physics, Vector2.UnitX, false, false, dt);
            if (r.SteppedUp) sawStepUp = true;
            if (r.HitWall) sawWall = true;
            if (r.Position.Y > maxY) maxY = r.Position.Y;
        }
        Assert(sawStepUp && maxY >= 0.24f, $"expected step-up onto 0.25m ledge, got sawStepUp={sawStepUp}, maxY={maxY}");
        Assert(sawWall && ctrl.Position.X <= 4.0f - ctrl.Config.Radius, $"expected wall stop before X=4.0, got X={ctrl.Position.X}");

        ctrl.Teleport(new Vector3(-3.0f, 0.0f, 0.0f));
        ctrl.Step(physics, Vector2.Zero, false, false, dt);
        bool sawCeiling = false;
        for (int i = 0; i < 20; ++i)
        {
            CharacterMoveResult r = ctrl.Step(physics, Vector2.Zero, jumpPressed: i == 0, jumpHeld: i < 5, dt);
            if (r.HitCeiling) sawCeiling = true;
        }
        Assert(sawCeiling, "expected jump beneath ceiling to clamp and report HitCeiling");

        long ctrlAlloc0 = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 64; ++i) ctrl.Step(physics, Vector2.Zero, false, false, dt);
        long ctrlAlloc1 = GC.GetAllocatedBytesForCurrentThread();
        Assert(ctrlAlloc1 - ctrlAlloc0 == 0, $"steady-state CharacterController.Step allocated {ctrlAlloc1 - ctrlAlloc0} bytes");
    }

    private static void TestM2APrototypeHeadless(Dictionary<string, string> opts)
    {
        string protoDir = opts["--prototype-dir"];
        string replayPath = Path.Combine(protoDir, "replays", "m2a_exit_gate.atlantis-replay.jsonl");
        InputReplay replay = InputReplay.Load(replayPath);
        InputActionMap actions = RuinsGameModule.CreateDefaultInputActions();

        static MockWorld CreatePrototypeWorld()
        {
            var w = new MockWorld();
            w.Entities[RuinsGameModule.PlayerEntity] = TransformData.Identity;
            w.Entities[RuinsGameModule.CrystalEntity] = TransformData.Identity;
            return w;
        }

        MockWorld worldA = CreatePrototypeWorld();
        MockWorld worldB = CreatePrototypeWorld();
        var modA = new RuinsGameModule();
        var modB = new RuinsGameModule();

        ulong ticksA = ReplayRunner.RunHeadless(modA, worldA, replay, actions);
        ulong ticksB = ReplayRunner.RunHeadless(modB, worldB, replay, actions);

        Assert(ticksA == replay.TickCount && ticksB == replay.TickCount, $"expected {replay.TickCount} ticks, got {ticksA}/{ticksB}");
        Assert(modA.RetryCount == 1 && modA.HazardEnterEvents == 1,
            $"expected exactly 1 fall retry, got RetryCount={modA.RetryCount}, HazardEnters={modA.HazardEnterEvents}");
        Assert(modA.CrystalsCollected == 1, $"expected 1 crystal collected, got {modA.CrystalsCollected}");
        Assert(modA.CrystalEnterEvents == 2 && modA.CrystalExitEvents == 2,
            $"expected crystal Enter x2 + Exit x2 (no double-count), got Enter={modA.CrystalEnterEvents}, Exit={modA.CrystalExitEvents}");
        Assert(modA.FinalPlayerPosition.X > 3.5f && MathF.Abs(modA.FinalPlayerPosition.Y) < 1e-4f,
            $"expected player landed on far bridge, got {modA.FinalPlayerPosition}");
        Assert(modA.FinalPlayerPosition == modB.FinalPlayerPosition &&
               worldA.Entities[RuinsGameModule.PlayerEntity] == worldB.Entities[RuinsGameModule.PlayerEntity] &&
               worldA.Entities[RuinsGameModule.CrystalEntity] == worldB.Entities[RuinsGameModule.CrystalEntity],
            "headless M2A prototype replay runs must be bit-identical");

        // Zero-P/Invoke & zero-pointer IL audit on RuinsPrototype types.
        foreach (Type t in new[] { typeof(RuinsGameModule), typeof(PlayerProgress), typeof(CrystalPickup), typeof(CheckpointMarker) })
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static |
                                       BindingFlags.Instance | BindingFlags.DeclaredOnly;
            foreach (MethodInfo m in t.GetMethods(flags))
            {
                Assert((m.Attributes & MethodAttributes.PinvokeImpl) == 0, $"PinvokeImpl forbidden in {t.FullName}.{m.Name}");
                Assert(!m.ReturnType.IsPointer, $"Pointer return forbidden in {t.FullName}.{m.Name}");
                foreach (ParameterInfo p in m.GetParameters())
                    Assert(!p.ParameterType.IsPointer, $"Pointer parameter forbidden in {t.FullName}.{m.Name}({p.Name})");
            }
        }
    }

    private static void TestM2APrototypeLive(Dictionary<string, string> opts)
    {
        string protoDir = opts["--prototype-dir"];
        string cookerExe = opts["--cooker"];
        string replayPath = Path.Combine(protoDir, "replays", "m2a_exit_gate.atlantis-replay.jsonl");
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_m2a_live_{Environment.ProcessId}");
        string cookedDir = Path.Combine(tmpDir, "cooked");
        string timingPath = Path.Combine(tmpDir, "timing.json");
        Directory.CreateDirectory(cookedDir);
        try
        {
            string assetsRoot = Path.Combine(protoDir, "assets");
            string catalogSource = Path.Combine(assetsRoot, "asset_catalog.txt");
            RunCooker(cookerExe, $"--kind=mesh --source=\"{Path.Combine(assetsRoot, "meshes", "block.mesh.txt")}\" --asset-root=\"{assetsRoot}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSource}\"");
            RunCooker(cookerExe, $"--kind=scene --source=\"{Path.Combine(assetsRoot, "scenes", "broken_bridge.scene.txt")}\" --asset-root=\"{assetsRoot}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSource}\"");

            string declPath = Path.Combine(cookedDir, "declarations.txt");
            string fragPath = Path.Combine(cookedDir, "fragments.txt");
            string cookedCatalog = Path.Combine(cookedDir, "asset_catalog.txt");
            File.WriteAllText(declPath,
                "mesh\tassets\tmeshes/block.mesh.txt\nscene\tassets\tscenes/broken_bridge.scene.txt\n",
                new UTF8Encoding(false));
            string[] frags = Directory.GetFiles(cookedDir, "*.catalog.txt", SearchOption.AllDirectories);
            Array.Sort(frags, StringComparer.Ordinal);
            File.WriteAllText(fragPath, string.Join("\n", frags) + "\n", new UTF8Encoding(false));
            RunCooker(cookerExe, $"--kind=assemble-catalog --catalog-source=\"{catalogSource}\" --declarations=\"{declPath}\" --fragment-list=\"{fragPath}\" --out=\"{cookedCatalog}\"");

            var liveMod = new RuinsGameModule();
            var liveOpts = new GameHostOptions
            {
                ApplicationName = "RuinsPrototype Live M2A Test",
                CatalogPath = cookedCatalog,
                SceneGuid = RuinsGameModule.BrokenBridgeSceneGuid,
                ShaderManifestPath = opts["--shader-manifest"],
                DefaultEnvironmentPath = opts["--env"],
                DefaultEnvironmentMetaPath = opts["--env-meta"],
                EnableValidationLayers = true,
                InputActions = RuinsGameModule.CreateDefaultInputActions(),
                PlaybackReplayPath = replayPath,
                TimingReportPath = timingPath,
            };

            using (var err = new StringWriter())
            {
                int rc = GameHost.Run(liveMod, liveOpts, out FrameTimingSummary timing, err);
                Assert(rc == GameHost.ExitOk, $"live M2A prototype replay failed rc={rc}: {err}");
                Assert(timing.Frames == 195 && timing.FixedTicks == 195, $"expected 195 frames/ticks, got {timing.Frames}/{timing.FixedTicks}");
                Assert(timing.BoundaryCrossings > 0 && timing.NativeFrameMs > 0.0, "expected valid live timing attribution");
            }

            // Compare live Vulkan result bit-for-bit against headless ReplayRunner.
            InputReplay replay = InputReplay.Load(replayPath);
            var headlessWorld = new MockWorld();
            headlessWorld.Entities[RuinsGameModule.PlayerEntity] = TransformData.Identity;
            headlessWorld.Entities[RuinsGameModule.CrystalEntity] = TransformData.Identity;
            var headlessMod = new RuinsGameModule();
            ReplayRunner.RunHeadless(headlessMod, headlessWorld, replay, RuinsGameModule.CreateDefaultInputActions());

            Assert(liveMod.RetryCount == 1 && liveMod.CrystalsCollected == 1,
                $"live M2A gate mismatch: RetryCount={liveMod.RetryCount}, Crystals={liveMod.CrystalsCollected}");
            Assert(liveMod.CrystalEnterEvents == 2 && liveMod.CrystalExitEvents == 2,
                $"live crystal trigger count mismatch: Enter={liveMod.CrystalEnterEvents}, Exit={liveMod.CrystalExitEvents}");
            Assert(liveMod.FinalPlayerPosition == headlessMod.FinalPlayerPosition,
                $"live vs headless M2A prototype diverged: live={liveMod.FinalPlayerPosition}, headless={headlessMod.FinalPlayerPosition}");
            Assert(File.Exists(timingPath), "timing json missing");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void RunCooker(string cookerExe, string arguments)
    {
        var psi = new ProcessStartInfo(cookerExe, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start atlantis_asset_cooker");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert(proc.ExitCode == 0, $"atlantis_asset_cooker failed ({proc.ExitCode}): {stdout}\n{stderr}");
    }

    private static void TestLiveHostCleanRun(Dictionary<string, string> opts)
    {
        // 1. Invalid options and mutually exclusive replay options must return exit code 2 without creating a runtime.
        using (var err = new StringWriter())
        {
            int badRc = GameHost.Run(new CountingModule(), new GameHostOptions(), err);
            Assert(badRc == GameHost.ExitInitOrConfigError, $"expected exit 2 on invalid options, got {badRc}");
        }
        using (var err = new StringWriter())
        {
            var conflictOpts = BuildLiveOptions(opts, "Conflict", 2);
            conflictOpts.RecordReplayPath = "a.jsonl";
            conflictOpts.PlaybackReplayPath = "b.jsonl";
            int conflictRc = GameHost.Run(new CountingModule(), conflictOpts, err);
            Assert(conflictRc == GameHost.ExitInitOrConfigError,
                $"expected exit 2 on mutually exclusive replay paths, got {conflictRc}");
        }

        // 2. Clean short Vulkan run verifying OnStart -> OnFixedTick -> OnUpdate -> Transform update -> OnShutdown -> exit 0.
        var cleanModule = new CountingModule();
        var cleanOpts = BuildLiveOptions(opts, "Atlantis Engine Clean Test", 4);
        using (var err = new StringWriter())
        {
            int rc = GameHost.Run(cleanModule, cleanOpts, out FrameTimingSummary timing, err);
            Assert(rc == GameHost.ExitOk, $"clean run failed rc={rc}: {err}");
            Assert(timing.Frames == 4, $"expected 4 frames in timing, got {timing.Frames}");
            Assert(timing.BoundaryCrossings > 0, "expected >0 boundary crossings");
            Assert(timing.NativeFrameMs > 0.0, "expected >0 native frame ms");
        }
        Assert(cleanModule.Started, "OnStart did not run");
        Assert(cleanModule.Ticks >= 1, $"expected >= 1 OnFixedTick, got {cleanModule.Ticks}");
        Assert(cleanModule.Updates == 4, $"expected 4 OnUpdate calls, got {cleanModule.Updates}");
        Assert(cleanModule.LastAlpha >= 0.0f && cleanModule.LastAlpha < 1.0f,
            $"InterpolationAlpha out of [0, 1): {cleanModule.LastAlpha}");
        Assert(cleanModule.ShutdownCalled, "OnShutdown did not run");
        Assert(cleanModule.ObservedMovedX > 1.0f, $"expected cube transform update to persist, got {cleanModule.ObservedMovedX}");
    }

    private static void TestLiveHostExceptionTeardown(Dictionary<string, string> opts)
    {
        var throwingModule = new ThrowingModule();
        var throwOpts = BuildLiveOptions(opts, "Atlantis Engine Exception Test", 4);
        using var err = new StringWriter();
        int rc = GameHost.Run(throwingModule, throwOpts, err);
        string diag = err.ToString();
        Assert(rc == GameHost.ExitGameplayError, $"expected exit 1 on uncaught exception, got {rc}");
        Assert(throwingModule.ShutdownCalled, "OnShutdown must still run after OnFixedTick exception");
        Assert(diag.Contains("IntentionalTickBoom", StringComparison.Ordinal), $"missing exception message in: {diag}");
        Assert(diag.Contains("Program.cs:line ", StringComparison.Ordinal),
            $"expected exact file:line C# stack trace in diagnostic output, got:\n{diag}");
    }

    private static void TestLiveHostUpdateExceptionTeardown(Dictionary<string, string> opts)
    {
        // Spec 0207 R2: Uncaught C# exception in OnUpdate must report file:line, run OnShutdown, tear down Vulkan cleanly, exit 1.
        var throwingModule = new ThrowingUpdateModule();
        var throwOpts = BuildLiveOptions(opts, "Atlantis Engine Update Exception Test", 4);
        using var err = new StringWriter();
        int rc = GameHost.Run(throwingModule, throwOpts, err);
        string diag = err.ToString();
        Assert(rc == GameHost.ExitGameplayError, $"expected exit 1 on OnUpdate exception, got {rc}");
        Assert(throwingModule.ShutdownCalled, "OnShutdown must still run after OnUpdate exception");
        Assert(diag.Contains("IntentionalUpdateBoom", StringComparison.Ordinal), $"missing exception message in: {diag}");
        Assert(diag.Contains("Program.cs:line ", StringComparison.Ordinal),
            $"expected exact file:line C# stack trace in diagnostic output, got:\n{diag}");
    }

    private static void TestLiveBatchRecordAndTiming(Dictionary<string, string> opts)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_eng_batch_{Environment.ProcessId}");
        Directory.CreateDirectory(tmpDir);
        string replayPath = Path.Combine(tmpDir, "recorded.atlantis-replay.jsonl");
        string timingPath = Path.Combine(tmpDir, "timing.json");
        try
        {
            var module = new BatchAndRecordModule();
            var liveOpts = BuildLiveOptions(opts, "Atlantis Engine Batch Record Test", 4);
            liveOpts.RecordReplayPath = replayPath;
            liveOpts.TimingReportPath = timingPath;

            using (var err = new StringWriter())
            {
                int rc = GameHost.Run(module, liveOpts, out FrameTimingSummary timing, err);
                Assert(rc == GameHost.ExitOk, $"live batch record run failed rc={rc}: {err}");
                Assert(timing.Frames == 4, $"expected 4 frames, got {timing.Frames}");
                Assert(timing.FixedTicks >= 4 || timing.FixedTicks >= 1, $"expected fixed ticks >= 1, got {timing.FixedTicks}");
                Assert(timing.BoundaryCrossings > 0, "expected >0 boundary crossings");
                Assert(timing.ManagedTickMs >= 0.0 && timing.ManagedUpdateMs >= 0.0, "managed ms must be non-negative");
                Assert(timing.NativeFrameMs > 0.0, $"expected NativeFrameMs > 0, got {timing.NativeFrameMs}");
            }

            Assert(module.ZeroAllocVerified, $"expected 0 steady-state bytes for batched GetTransforms/SetTransforms, got {module.SteadyBatchAllocBytes}");
            Assert(module.BatchVerified, "batched 5-entity transform update did not persist across frames");
            Assert(File.Exists(replayPath), "recorded replay file missing");
            Assert(File.Exists(timingPath), "timing json file missing");

            // Validate recorded atlantis.input_replay/1 and prove headless ReplayRunner reproduces exact live end state.
            InputReplay recorded = InputReplay.Load(replayPath);
            Assert(recorded.TickCount == module.TicksRun, $"recorded ticks {recorded.TickCount} != live ticks {module.TicksRun}");

            var headlessWorld = new MockWorld();
            for (int i = 0; i < ShowcaseBatchGuids.Length; ++i)
                headlessWorld.Entities[ShowcaseBatchGuids[i]] = module.InitialTransforms[i];
            var replayMod = new BatchAndRecordModule();
            ulong replayTicks = ReplayRunner.RunHeadless(replayMod, headlessWorld, recorded);
            Assert(replayTicks == module.TicksRun, "headless replay tick count mismatch");
            for (int i = 0; i < ShowcaseBatchGuids.Length; ++i)
            {
                Assert(headlessWorld.Entities[ShowcaseBatchGuids[i]] == module.FinalTransforms[i],
                    $"recorded replay entity {i} diverged: {headlessWorld.Entities[ShowcaseBatchGuids[i]]} vs {module.FinalTransforms[i]}");
            }

            // Validate atlantis.game_timing/1 JSON schema.
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(timingPath));
            JsonElement root = doc.RootElement;
            Assert(root.GetProperty("schema").GetString() == FrameTimingSummary.SchemaId, "bad timing schema");
            Assert(root.GetProperty("frames").GetUInt64() == 4, "bad timing frames");
            Assert(root.GetProperty("boundaryCrossings").GetInt64() > 0, "bad boundaryCrossings");
            Assert(root.GetProperty("nativeFrameMs").GetDouble() > 0.0, "bad nativeFrameMs");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void TestLiveReplayEquivalence(Dictionary<string, string> opts)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_eng_replay_{Environment.ProcessId}");
        Directory.CreateDirectory(tmpDir);
        string replayPath = Path.Combine(tmpDir, "deterministic.atlantis-replay.jsonl");
        string timingPath = Path.Combine(tmpDir, "replay_timing.json");
        try
        {
            AssetGuid sceneGuid = AssetGuid.Parse(opts["--scene-guid"]);
            var writer = new InputReplayWriter(sceneGuid, 1.0f / 60.0f);
            for (ulong t = 0; t < 6; ++t)
            {
                InputSnapshot snap = t < 3
                    ? InputSnapshot.WithKeys(new[] { KeyCode.D }, pressed: t == 0 ? new[] { KeyCode.D } : Array.Empty<KeyCode>())
                    : InputSnapshot.WithKeys(new[] { KeyCode.W }, pressed: t == 3 ? new[] { KeyCode.W } : Array.Empty<KeyCode>(),
                                             released: t == 3 ? new[] { KeyCode.D } : Array.Empty<KeyCode>());
                writer.RecordTick(t, in snap);
            }
            InputReplay replay = writer.Build();
            replay.Save(replayPath);

            InputActionMap actions = new InputActionMap()
                .BindAxis2D("Move", KeyCode.A, KeyCode.D, KeyCode.S, KeyCode.W);

            var liveMod = new DeterministicMoveModule();
            var liveOpts = BuildLiveOptions(opts, "Atlantis Engine Replay Equivalence Test", maxFrames: null);
            liveOpts.InputActions = actions;
            liveOpts.PlaybackReplayPath = replayPath;
            liveOpts.TimingReportPath = timingPath;

            using (var err = new StringWriter())
            {
                int rc = GameHost.Run(liveMod, liveOpts, out FrameTimingSummary timing, err);
                Assert(rc == GameHost.ExitOk, $"live replay failed rc={rc}: {err}");
                Assert(timing.Frames == 6, $"expected exact 6 playback frames, got {timing.Frames}");
                Assert(timing.FixedTicks == 6, $"expected exact 6 playback ticks, got {timing.FixedTicks}");
                Assert(timing.BoundaryCrossings > 0, "expected >0 boundary crossings during playback");
                Assert(timing.NativeFrameMs > 0.0, "expected >0 native frame ms during playback");
            }
            Assert(liveMod.TicksRun == 6 && liveMod.UpdatesRun == 6,
                $"expected 6 ticks / 6 updates, got {liveMod.TicksRun} / {liveMod.UpdatesRun}");
            Assert(liveMod.AllAlphasZero, "InterpolationAlpha must be 0.0f during deterministic playback");
            Assert(File.Exists(timingPath), "replay timing json missing");

            // Headless ReplayRunner over the identical initial transform must match live Vulkan bit-for-bit.
            var headlessWorld = new MockWorld();
            headlessWorld.Entities[ShowcaseBatchGuids[0]] = liveMod.InitialTransform;
            var headlessMod = new DeterministicMoveModule();
            ulong headlessTicks = ReplayRunner.RunHeadless(headlessMod, headlessWorld, replay, actions);
            Assert(headlessTicks == 6, $"expected 6 headless ticks, got {headlessTicks}");
            TransformData liveEnd = liveMod.FinalTransform;
            TransformData headlessEnd = headlessWorld.Entities[ShowcaseBatchGuids[0]];
            Assert(liveEnd == headlessEnd, $"live Vulkan replay diverged from headless replay: live={liveEnd}, headless={headlessEnd}");
            Assert(liveEnd.Position.X > liveMod.InitialTransform.Position.X + 0.1f, "D hold must move +X");
            Assert(liveEnd.Position.Z < liveMod.InitialTransform.Position.Z - 0.1f, "W hold must move -Z");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static GameHostOptions BuildLiveOptions(Dictionary<string, string> opts, string appName, int? maxFrames) =>
        new()
        {
            ApplicationName = appName,
            CatalogPath = opts["--catalog"],
            SceneGuid = AssetGuid.Parse(opts["--scene-guid"]),
            ShaderManifestPath = opts["--shader-manifest"],
            DefaultEnvironmentPath = opts["--env"],
            DefaultEnvironmentMetaPath = opts["--env-meta"],
            EnableValidationLayers = true,
            MaxFrames = maxFrames,
        };

    private sealed class CountingModule : IGameModule
    {
        private static readonly EntityGuid Node2 = ShowcaseBatchGuids[0];
        public bool Started;
        public int Ticks;
        public int Updates;
        public float LastAlpha = -1.0f;
        public bool ShutdownCalled;
        public float ObservedMovedX;

        public void OnStart(IGameContext context)
        {
            Started = true;
            Assert(context.World.Exists(Node2), "expected node 2 to exist in integrated_showcase_demo");
            TransformData tr = context.World.GetTransform(Node2);
            context.World.SetTransform(Node2, tr with { Position = new Vector3(1.5f, tr.Position.Y, tr.Position.Z) });
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            Ticks++;
            TransformData tr = context.World.GetTransform(Node2);
            ObservedMovedX = tr.Position.X;
            context.World.SetTransform(Node2, tr with { Position = tr.Position + new Vector3(0.1f, 0.0f, 0.0f) });
        }

        public void OnUpdate(IGameContext context, float deltaTime)
        {
            Updates++;
            LastAlpha = context.InterpolationAlpha;
        }

        public void OnShutdown(IGameContext context) => ShutdownCalled = true;
    }

    private sealed class ThrowingModule : IGameModule
    {
        public bool ShutdownCalled;
        public void OnStart(IGameContext context) { }
        public void OnFixedTick(IGameContext context, float fixedDeltaTime) => throw new InvalidOperationException("IntentionalTickBoom");
        public void OnShutdown(IGameContext context) => ShutdownCalled = true;
    }

    private sealed class ThrowingUpdateModule : IGameModule
    {
        public bool ShutdownCalled;
        public void OnStart(IGameContext context) { }
        public void OnFixedTick(IGameContext context, float fixedDeltaTime) { }
        public void OnUpdate(IGameContext context, float deltaTime) => throw new InvalidOperationException("IntentionalUpdateBoom");
        public void OnShutdown(IGameContext context) => ShutdownCalled = true;
    }

    private sealed class BatchAndRecordModule : IGameModule
    {
        private readonly TransformData[] _buf = new TransformData[ShowcaseBatchGuids.Length];
        public readonly TransformData[] InitialTransforms = new TransformData[ShowcaseBatchGuids.Length];
        public readonly TransformData[] FinalTransforms = new TransformData[ShowcaseBatchGuids.Length];
        public ulong TicksRun;
        public bool ZeroAllocVerified;
        public long SteadyBatchAllocBytes = -1;
        public bool BatchVerified;

        public void OnStart(IGameContext context)
        {
            context.World.GetTransforms(ShowcaseBatchGuids, InitialTransforms);
            // Warm up scratch buffers once in OnStart so OnFixedTick measures steady-state 0-byte calls.
            context.World.GetTransforms(ShowcaseBatchGuids, _buf);
            context.World.SetTransforms(ShowcaseBatchGuids, _buf);
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            if (TicksRun == 0)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 10; ++i)
                {
                    context.World.GetTransforms(ShowcaseBatchGuids, _buf);
                    context.World.SetTransforms(ShowcaseBatchGuids, _buf);
                }
                SteadyBatchAllocBytes = GC.GetAllocatedBytesForCurrentThread() - before;
                ZeroAllocVerified = SteadyBatchAllocBytes == 0;
            }

            context.World.GetTransforms(ShowcaseBatchGuids, _buf);
            for (int i = 0; i < _buf.Length; ++i)
            {
                _buf[i] = _buf[i] with { Position = _buf[i].Position + new Vector3(0.05f * (i + 1), 0.0f, 0.0f) };
            }
            context.World.SetTransforms(ShowcaseBatchGuids, _buf);
            Array.Copy(_buf, FinalTransforms, _buf.Length);
            TicksRun++;
        }

        public void OnUpdate(IGameContext context, float deltaTime)
        {
            if (TicksRun > 0)
            {
                context.World.GetTransforms(ShowcaseBatchGuids, _buf);
                BatchVerified = true;
                for (int i = 0; i < _buf.Length; ++i)
                {
                    if (_buf[i] != FinalTransforms[i]) BatchVerified = false;
                }
            }
        }

        public void OnShutdown(IGameContext context) { }
    }

    private sealed class DeterministicMoveModule : IGameModule
    {
        private static readonly EntityGuid Target = ShowcaseBatchGuids[0];
        public TransformData InitialTransform;
        public TransformData FinalTransform;
        public ulong TicksRun;
        public ulong UpdatesRun;
        public bool AllAlphasZero = true;

        public void OnStart(IGameContext context)
        {
            InitialTransform = context.World.GetTransform(Target);
            FinalTransform = InitialTransform;
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            Vector2 axis = context.Actions.ReadAxis2D("Move");
            TransformData tr = context.World.GetTransform(Target);
            Vector3 nextPos = tr.Position + new Vector3(axis.X, 0.0f, -axis.Y) * (3.0f * fixedDeltaTime);
            FinalTransform = tr with { Position = nextPos };
            context.World.SetTransform(Target, FinalTransform);
            TicksRun++;
        }

        public void OnUpdate(IGameContext context, float deltaTime)
        {
            UpdatesRun++;
            if (context.InterpolationAlpha != 0.0f) AllAlphasZero = false;
        }

        public void OnShutdown(IGameContext context) { }
    }

    private sealed class MockWorld : IWorldView
    {
        public Dictionary<EntityGuid, TransformData> Entities { get; } = new();
        public bool Exists(EntityGuid entity) => Entities.ContainsKey(entity);
        public TransformData GetTransform(EntityGuid entity) => Entities[entity];
        public void SetTransform(EntityGuid entity, TransformData transform) => Entities[entity] = transform;
    }

    private sealed class MockInput : IInputState
    {
        public HashSet<KeyCode> DownKeys { get; } = new();
        public HashSet<KeyCode> PressedKeys { get; } = new();
        public HashSet<KeyCode> ReleasedKeys { get; } = new();
        public PointerButton PointerButtons { get; set; }
        public bool IsKeyDown(KeyCode key) => DownKeys.Contains(key);
        public bool WasKeyPressed(KeyCode key) => PressedKeys.Contains(key);
        public bool WasKeyReleased(KeyCode key) => ReleasedKeys.Contains(key);
        public Vector2 PointerPosition => Vector2.Zero;
        public Vector2 PointerDelta => Vector2.Zero;
        public Vector2 WheelDelta => Vector2.Zero;
        public bool IsPointerDown(PointerButton button) => (PointerButtons & button) != 0;
        public bool IsWindowFocused => true;
    }

    private sealed class MockContext : IGameContext
    {
        public MockContext(IWorldView world, IInputState input, InputActionMap? actions = null)
        {
            World = world;
            Input = input;
            Actions = (actions ?? new InputActionMap()).CreateEvaluator(input);
        }
        public IWorldView World { get; }
        public IInputState Input { get; }
        public IInputActions Actions { get; }
        public ComponentStore Components { get; } = new();
        public ulong TickCount { get; set; }
        public double ElapsedFixedTime => TickCount / 60.0;
        public float InterpolationAlpha => 0.0f;
        public bool ExitRequested { get; private set; }
        public void RequestExit() => ExitRequested = true;
        public void LogInfo(string message) { }
        public void LogError(string message) { }
    }
}
