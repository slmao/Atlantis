using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Atlantis.Engine;
using Atlantis.Engine.Native;
using Atlantis.Gameplay;
using Atlantis.Gameplay.Remote;
using BlankProject.GameLogic;
using RuinsAdventure.GameLogic;
using RuinsPrototype.GameLogic;
using RpgInventory.GameLogic;
using TimedRacing.GameLogic;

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

public enum SampleComponentMode : byte
{
    Idle = 0,
    Active = 1,
    Locked = 2,
}

[AtlantisComponent]
public partial struct AllKindsComponent
{
    public sbyte I8;
    public byte U8;
    public short I16;
    public ushort U16;
    public int I32;
    public uint U32;
    public long I64;
    public ulong U64;
    public float F32;
    public double F64;
    public Vector2 V2;
    public Vector3 V3;
    public Vector4 V4;
    public Quaternion Q;
    public EntityGuid RefEntity;
    public AssetGuid RefAsset;
    public SampleComponentMode Mode;
}

[AtlantisComponent]
public partial struct NestedStructComponent
{
    public CheckpointConfig Inner;
}

public static class StaticCtorCanary
{
    public static bool Triggered;
}

[AtlantisComponent]
public partial struct StaticCtorCanaryComponent
{
    public int Marker;
    static StaticCtorCanaryComponent() => StaticCtorCanary.Triggered = true;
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
                case "scene-components":
                    TestSceneComponentsMatrix();
                    break;
                case "scene-physics-headless":
                    TestScenePhysicsHeadless();
                    break;
                case "entity-lifecycle-headless":
                    TestEntityLifecycleHeadless();
                    break;
                case "live-entity-lifecycle":
                    TestLiveEntityLifecycle(opts);
                    break;
                case "query-scheduler-events":
                    TestQuerySchedulerAndEventBus();
                    break;
                case "live-query-scheduler-events":
                    TestLiveQuerySchedulerAndEventBus(opts);
                    break;
                case "behaviour-profiler":
                    TestBehaviourAndProfiler();
                    break;
                case "live-behaviour-profiler":
                    TestLiveBehaviourAndProfiler(opts);
                    break;
                case "anim-sm-async-assets":
                    TestAnimationStateMachineAndAsyncAssets();
                    break;
                case "live-anim-sm-async-assets":
                    TestLiveAnimationStateMachineAndAsyncAssets(opts);
                    break;
                case "playtest-trace-polish":
                    TestPlaytestTraceAndSdkPolish();
                    break;
                case "live-playtest-trace-polish":
                    TestLivePlaytestTraceAndSdkPolish(opts);
                    break;
                case "live-playtest-trace-fail-child":
                    TestLivePlaytestTraceFailChild(opts);
                    break;
                case "touch-lifecycle-headless":
                    TestTouchAndLifecycleHeadless();
                    break;
                case "live-touch-lifecycle":
                    TestLiveTouchAndLifecycle(opts);
                    break;
                case "animation-headless":
                    TestAnimationHeadless();
                    break;
                case "live-animation":
                    TestLiveAnimationSkinningAndRigid(opts);
                    break;
                case "hud-audio-headless":
                    TestHudAndAudioHeadless();
                    break;
                case "ui-hud-probe":
                    TestUiDocumentHudProbe();
                    break;
                case "ui-replay-safe-area":
                    TestUiReplayAndSafeAreaHeadless();
                    break;
                case "live-ui-batches":
                    TestLiveUiBatches(opts);
                    break;
                case "render-diagnostics":
                    TestRenderDiagnosticsHeadless();
                    break;
                case "render-options":
                    TestRenderOptionsHeadless();
                    break;
                case "lights-and-wind":
                    TestLightsAndWindHeadless();
                    TestVolumetricFogHeadless();
                    break;
                case "terrain-blend-spline":
                    TestTerrainBlendAndSplineHeadless();
                    break;
                case "foliage-scatter":
                    TestFoliageScatterHeadless();
                    break;
                case "color-grading":
                    TestColorGradingHeadless();
                    break;
                case "volumetric-fog":
                    TestVolumetricFogHeadless();
                    break;
                case "pbr-decals":
                    TestPbrDecalsHeadless();
                    break;
                case "sky-atmosphere":
                    TestSkyAtmosphereHeadless();
                    break;
                case "surface-realism":
                    TestSurfaceRealismHeadless();
                    break;
                case "live-lights-and-wind":
                    TestLiveLightsAndWind(opts);
                    break;
                case "live-render-diagnostics":
                    TestLiveRenderDiagnostics(opts);
                    break;
                case "live-hud-audio":
                    TestLiveHudAndAudio(opts);
                    break;
                case "save-scene-headless":
                    TestSaveAndSceneHeadless();
                    break;
                case "vfx-headless":
                    TestVfxHeadless();
                    break;
                case "live-vfx-package":
                    TestLiveVfxPackage(opts);
                    break;
                case "live-vfx-package-all-child":
                    TestLiveVfxPackageAllChild(opts);
                    break;
                case "live-vfx-package-ruins-child":
                    TestLiveVfxPackageRuinsChild(opts);
                    break;
                case "live-save-scene":
                    TestLiveSaveAndSceneSwitch(opts);
                    break;
                case "live-save-scene-restore":
                    TestLiveSaveAndSceneRestore(opts);
                    break;
                case "m2a-prototype-headless":
                    TestM2APrototypeHeadless(opts);
                    break;
                case "m2a-prototype-live":
                    TestM2APrototypeLive(opts);
                    break;
                case "physics3d-layout-and-scheduling":
                    Physics3DTests.TestLayoutAndScheduling(opts);
                    break;
                case "physics3d-playground-headless":
                    Physics3DTests.TestPlaygroundHeadless(opts);
                    break;
                case "physics3d-playground-live":
                    Physics3DTests.TestPlaygroundLive(opts);
                    break;
                case "physics3d-stress-1000":
                    Physics3DTests.TestStress1000Boxes(opts);
                    break;
                case "physics3d-p1-layout-and-queries":
                    Physics3DP1Tests.TestLayoutAndQueries(opts);
                    break;
                case "physics3d-p1-gameplay-headless":
                    Physics3DP1Tests.TestGameplayHeadless(opts);
                    break;
                case "physics3d-p1-gameplay-live":
                    Physics3DP1Tests.TestGameplayLive(opts);
                    break;
                case "physics3d-p2-scene-and-cooking":
                    Physics3DP2Tests.TestSceneAndCooking(opts);
                    break;
                case "physics3d-p2-level-live":
                    Physics3DP2Tests.TestLevelLive(opts);
                    break;
                case "physics3d-p3-character-and-sync":
                    Physics3DP3Tests.TestCharacterAndSync(opts);
                    break;
                case "physics3d-p3-ruins-live":
                    Physics3DP3Tests.TestRuinsLive(opts);
                    break;
                case "physics3d-p4a-joints-and-sync":
                    Physics3DP4ATests.TestJointsAndSync(opts);
                    break;
                case "physics3d-p4a-playground-live":
                    Physics3DP4ATests.TestPlaygroundLive(opts);
                    break;
                case "physics3d-p4b-ragdoll-vehicle-and-sync":
                    Physics3DP4BTests.TestRagdollVehicleAndSync(opts);
                    break;
                case "physics3d-p4b-timed-racing-live":
                    Physics3DP4BTests.TestTimedRacingLive(opts);
                    break;
                case "physics3d-p5-threading-snapshots-and-batch":
                    Physics3DP5Tests.TestThreadingSnapshotsAndBatch(opts);
                    break;
                case "generate-ruins-replays":
                    GenerateRuinsAdventureReplays(opts);
                    break;
                case "ruins-adventure-headless":
                    TestRuinsAdventureHeadless(opts);
                    break;
                case "ruins-adventure-live":
                    TestRuinsAdventureLive(opts);
                    break;
                case "ruins-adventure-live-offset":
                    TestRuinsAdventureLiveOffsetChild(opts);
                    break;
                case "ruins-adventure-live-rollback":
                    TestRuinsAdventureLiveRollbackChild(opts);
                    break;
                case "ruins-adventure-live-platform-shift":
                    TestRuinsAdventureLivePlatformShiftChild(opts);
                    break;
                case "generate-timed-racing-replays":
                    GenerateTimedRacingReplays(opts);
                    break;
                case "timed-racing-headless":
                    TestTimedRacingHeadless(opts);
                    break;
                case "timed-racing-live":
                    TestTimedRacingLive(opts);
                    break;
                case "ui-samples-t02-t03":
                    TestUiSamplesT02T03(opts);
                    break;
                case "ui-m7-runtime":
                    TestUiM7Runtime(opts);
                    break;
                case "ui-three-packages":
                    TestThreeStandaloneUiPackages(opts.TryGetValue("--repo", out string? pRepo) ? pRepo : Directory.GetCurrentDirectory());
                    break;
                case "timed-racing-live-tuned":
                    TestTimedRacingLiveTunedChild(opts);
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
                case "gameplay-bench":
                    GameplayBenchmarks.Run(opts);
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
        RunTool(cookerExe, arguments, "atlantis_asset_cooker");
    }

    private static void RunTool(string exePath, string arguments, string label)
    {
        var psi = new ProcessStartInfo(exePath, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {label}");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert(proc.ExitCode == 0, $"{label} failed ({proc.ExitCode}): {stdout}\n{stderr}");
    }

    private static void TestAnimationHeadless()
    {
        EntityGuid hero = EntityGuid.Parse("211a0000-0000-4000-8000-000000000001");
        var anims = new HeadlessAnimationView();
        anims.RegisterClip(hero, new AnimationClipInfo("Run", 1.0f, true, 2u));
        anims.RegisterClip(hero, new AnimationClipInfo("Jump", 0.5f, true, 2u));

        Assert(anims.GetClipCount(hero) == 2u, "expected 2 clips");
        AnimationClipInfo c0 = anims.GetClipInfo(hero, 0u);
        Assert(c0.Name == "Run" && c0.IsSkinned && c0.JointCount == 2u, $"unexpected clip info: {c0}");

        anims.Play(hero, "Run", loop: true, speed: 1.0f, blendDurationSeconds: 0.0f);
        anims.Step(0.75f);
        AnimationState st = anims.GetState(hero);
        Assert(st.Playing && st.Looping && MathF.Abs(st.TimeSeconds - 0.75f) < 1e-4f, $"unexpected state: {st}");

        anims.Step(0.5f);
        st = anims.GetState(hero);
        Assert(st.Playing && MathF.Abs(st.TimeSeconds - 0.25f) < 1e-4f, $"loop wrap failed: {st}");

        anims.Play(hero, "Jump", loop: false, speed: 1.0f, blendDurationSeconds: 0.1f);
        anims.Step(0.6f);
        st = anims.GetState(hero);
        Assert(!st.Playing && MathF.Abs(st.TimeSeconds - 0.5f) < 1e-4f, $"non-loop clamp failed: {st}");

        // Spec 0251 R5: HeadlessAnimationView.PlayBatch (phase offset, restart flag, atomic validation, 0 B steady-state).
        EntityGuid soldierA = EntityGuid.Parse("249a0000-0000-4000-8000-000000000001");
        EntityGuid soldierB = EntityGuid.Parse("249a0000-0000-4000-8000-000000000002");
        anims.RegisterClip(soldierA, new AnimationClipInfo("Run", 1.0f, true, 13u));
        anims.RegisterClip(soldierA, new AnimationClipInfo("Attack", 0.5f, true, 13u));
        anims.RegisterClip(soldierB, new AnimationClipInfo("Run", 1.0f, true, 13u));
        anims.RegisterClip(soldierB, new AnimationClipInfo("Attack", 0.5f, true, 13u));

        anims.PlayBatch(ReadOnlySpan<AnimationPlayCommand>.Empty);
        var batchCmds = new AnimationPlayCommand[]
        {
            new(soldierA, 0u, StartTimeSeconds: 0.35f, Speed: 1.0f, BlendDurationSeconds: 0.0f, Loop: true, RestartIfSameClip: true),
            new(soldierB, 1u, StartTimeSeconds: 0.75f, Speed: 1.0f, BlendDurationSeconds: 0.0f, Loop: false, RestartIfSameClip: true),
        };
        anims.PlayBatch(batchCmds);
        AnimationState stA = anims.GetState(soldierA);
        AnimationState stB = anims.GetState(soldierB);
        Assert(stA.Playing && stA.ClipIndex == 0u && MathF.Abs(stA.TimeSeconds - 0.35f) < 1e-4f, $"PlayBatch phase A failed: {stA}");
        Assert(stB.Playing && stB.ClipIndex == 1u && MathF.Abs(stB.TimeSeconds - 0.5f) < 1e-4f, $"PlayBatch clamp B failed: {stB}");

        // RestartIfSameClip == false preserves active time while updating speed.
        batchCmds[0] = new(soldierA, 0u, StartTimeSeconds: 0.0f, Speed: 1.5f, Loop: true, RestartIfSameClip: false);
        anims.PlayBatch(batchCmds.AsSpan(0, 1));
        stA = anims.GetState(soldierA);
        Assert(MathF.Abs(stA.TimeSeconds - 0.35f) < 1e-4f && MathF.Abs(stA.Speed - 1.5f) < 1e-4f, $"PlayBatch no-restart failed: {stA}");

        // Atomic failure: invalid second command must not mutate soldierA.
        var badBatch = new AnimationPlayCommand[]
        {
            new(soldierA, 1u, StartTimeSeconds: 0.1f, RestartIfSameClip: true),
            new(soldierB, 99u, StartTimeSeconds: 0.0f),
        };
        bool threw = false;
        try { anims.PlayBatch(badBatch); } catch (KeyNotFoundException) { threw = true; }
        Assert(threw, "PlayBatch with invalid clip index should throw KeyNotFoundException");
        Assert(anims.GetState(soldierA).ClipIndex == 0u, "PlayBatch failure must not partially mutate earlier entities");

        // Zero managed allocations across steady-state PlayBatch updates.
        batchCmds[0] = new(soldierA, 0u, StartTimeSeconds: 0.2f, Speed: 1.0f, Loop: true, RestartIfSameClip: true);
        batchCmds[1] = new(soldierB, 0u, StartTimeSeconds: 0.4f, Speed: 1.0f, Loop: true, RestartIfSameClip: true);
        anims.PlayBatch(batchCmds); // warm up
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int iter = 0; iter < 100; ++iter) anims.PlayBatch(batchCmds);
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert(allocAfter - allocBefore == 0, $"HeadlessAnimationView.PlayBatch allocated {allocAfter - allocBefore} B in steady state");

        // Exercise IGameContext.Animations through zero-GPU ReplayRunner.
        var replay = new InputReplay(AssetGuid.Parse("211a0000-0000-4000-8000-000000000099"), 1.0f / 60.0f, 10ul,
            Array.Empty<InputReplayEvent>());
        var headlessWorld = new MockWorld();
        var headlessAnims = new HeadlessAnimationView();
        headlessAnims.RegisterClip(hero, new AnimationClipInfo("Run", 1.0f, true, 2u));
        var mod = new HeadlessAnimModule(hero);
        ulong ticks = ReplayRunner.RunHeadless(mod, headlessWorld, replay, animations: headlessAnims);
        Assert(ticks == 10ul, $"expected 10 ticks, got {ticks}");
        Assert(mod.LastState.Playing && mod.LastState.TimeSeconds > 0.15f, $"unexpected replay anim state: {mod.LastState}");
    }

    private static string BuildMinimalAnimatedGltf(bool skinned)
    {
        var buf = new List<byte>();
        var views = new List<string>();
        var accessors = new List<string>();

        int AddView(byte[] data)
        {
            while (buf.Count % 4 != 0) buf.Add(0);
            int off = buf.Count;
            buf.AddRange(data);
            views.Add($"{{\"buffer\":0,\"byteOffset\":{off},\"byteLength\":{data.Length}}}");
            return views.Count - 1;
        }
        int AddFloats(float[] arr, int count, string type)
        {
            byte[] bytes = new byte[arr.Length * 4];
            Buffer.BlockCopy(arr, 0, bytes, 0, bytes.Length);
            int v = AddView(bytes);
            accessors.Add($"{{\"bufferView\":{v},\"componentType\":5126,\"count\":{count},\"type\":\"{type}\"}}");
            return accessors.Count - 1;
        }
        int AddU32(uint[] arr, int count)
        {
            byte[] bytes = new byte[arr.Length * 4];
            Buffer.BlockCopy(arr, 0, bytes, 0, bytes.Length);
            int v = AddView(bytes);
            accessors.Add($"{{\"bufferView\":{v},\"componentType\":5125,\"count\":{count},\"type\":\"SCALAR\"}}");
            return accessors.Count - 1;
        }
        int AddU8Vec4(byte[] arr, int count, bool normalized)
        {
            int v = AddView(arr);
            string norm = normalized ? ",\"normalized\":true" : "";
            accessors.Add($"{{\"bufferView\":{v},\"componentType\":5121,\"count\":{count},\"type\":\"VEC4\"{norm}}}");
            return accessors.Count - 1;
        }

        int aPos = AddFloats(new float[] { -0.5f, 0f, 0f,  0.5f, 0f, 0f,  0.5f, 1.0f, 0f,  -0.5f, 1.0f, 0f }, 4, "VEC3");
        int aNrm = AddFloats(new float[] { 0f, 0f, 1f,  0f, 0f, 1f,  0f, 0f, 1f,  0f, 0f, 1f }, 4, "VEC3");
        int aUv = AddFloats(new float[] { 0f, 0f,  1f, 0f,  1f, 1f,  0f, 1f }, 4, "VEC2");
        int aCol = AddU8Vec4(new byte[] { 255, 60, 40, 255,  255, 60, 40, 255,  40, 220, 255, 255,  40, 220, 255, 255 }, 4, true);
        int aIdx = AddU32(new uint[] { 0, 1, 2, 0, 2, 3 }, 6);

        string attrs = $"\"POSITION\":{aPos},\"NORMAL\":{aNrm},\"TEXCOORD_0\":{aUv},\"COLOR_0\":{aCol}";
        string skinsJson = "";
        string nodesJson;
        string rootsJson;
        string animsJson;

        if (skinned)
        {
            int aJoints = AddU8Vec4(new byte[] { 0, 0, 0, 0,  0, 0, 0, 0,  1, 0, 0, 0,  1, 0, 0, 0 }, 4, false);
            int aWeights = AddFloats(new float[] { 1, 0, 0, 0,  1, 0, 0, 0,  1, 0, 0, 0,  1, 0, 0, 0 }, 4, "VEC4");
            int aIbm = AddFloats(new float[] {
                1, 0, 0, 0,  0, 1, 0, 0,  0, 0, 1, 0,  0, 0, 0, 1,
                1, 0, 0, 0,  0, 1, 0, 0,  0, 0, 1, 0,  0, -1, 0, 1,
            }, 2, "MAT4");
            attrs += $",\"JOINTS_0\":{aJoints},\"WEIGHTS_0\":{aWeights}";
            skinsJson = $",\"skins\":[{{\"joints\":[1,2],\"inverseBindMatrices\":{aIbm}}}]";
            nodesJson = "[{\"name\":\"Hero\",\"mesh\":0,\"skin\":0},{\"name\":\"Root\",\"children\":[2]},{\"name\":\"Tip\",\"translation\":[0,1,0]}]";
            rootsJson = "[0,1]";

            int aTime = AddFloats(new float[] { 0f, 1f }, 2, "SCALAR");
            int aWaveOut = AddFloats(new float[] { 0f, 1f, 0f,  2.0f, 1f, 0f }, 2, "VEC3");
            int aIdleOut = AddFloats(new float[] { 0f, 1f, 0f,  0f, 1f, 0f }, 2, "VEC3");
            animsJson =
                $",\"animations\":[" +
                $"{{\"name\":\"Wave\",\"samplers\":[{{\"input\":{aTime},\"interpolation\":\"LINEAR\",\"output\":{aWaveOut}}}],\"channels\":[{{\"sampler\":0,\"target\":{{\"node\":2,\"path\":\"translation\"}}}}]}}," +
                $"{{\"name\":\"Idle\",\"samplers\":[{{\"input\":{aTime},\"interpolation\":\"LINEAR\",\"output\":{aIdleOut}}}],\"channels\":[{{\"sampler\":0,\"target\":{{\"node\":2,\"path\":\"translation\"}}}}]}}" +
                "]";
        }
        else
        {
            nodesJson = "[{\"name\":\"Crystal\",\"mesh\":0}]";
            rootsJson = "[0]";
            int aTime = AddFloats(new float[] { 0f, 1f }, 2, "SCALAR");
            int aSlideOut = AddFloats(new float[] { 0f, 0f, 0f,  2.0f, 0f, 0f }, 2, "VEC3");
            animsJson =
                $",\"animations\":[{{\"name\":\"Slide\",\"samplers\":[{{\"input\":{aTime},\"interpolation\":\"LINEAR\",\"output\":{aSlideOut}}}],\"channels\":[{{\"sampler\":0,\"target\":{{\"node\":0,\"path\":\"translation\"}}}}]}}]";
        }

        string b64 = Convert.ToBase64String(buf.ToArray());
        return $"{{\"asset\":{{\"version\":\"2.0\"}},\"scene\":0,\"scenes\":[{{\"nodes\":{rootsJson}}}],\"nodes\":{nodesJson}," +
               $"\"meshes\":[{{\"primitives\":[{{\"attributes\":{{{attrs}}},\"indices\":{aIdx},\"mode\":4}}]}}]{skinsJson}{animsJson}," +
               $"\"accessors\":[{string.Join(",", accessors)}],\"bufferViews\":[{string.Join(",", views)}]," +
               $"\"buffers\":[{{\"byteLength\":{buf.Count},\"uri\":\"data:application/octet-stream;base64,{b64}\"}}]}}";
    }

    private static string ExtractFirstMeshGuidFromCatalog(string catalogPath)
    {
        foreach (string line in File.ReadAllLines(catalogPath))
        {
            if (!line.Contains(" type=mesh ", StringComparison.Ordinal)) continue;
            int idx = line.IndexOf("guid=", StringComparison.Ordinal);
            if (idx >= 0 && idx + 41 <= line.Length) return line.Substring(idx + 5, 36);
        }
        throw new InvalidOperationException($"No mesh GUID found in {catalogPath}");
    }

    private static void TestLiveAnimationSkinningAndRigid(Dictionary<string, string> opts)
    {
        string importerExe = opts["--importer"];
        string cookerExe = opts["--cooker"];
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_anim_live_{Environment.ProcessId}");
        string contentDir = Path.Combine(tmpDir, "content");
        string assetsDir = Path.Combine(tmpDir, "assets");
        string cookedDir = Path.Combine(tmpDir, "cooked");
        string rigImportDir = Path.Combine(cookedDir, "imports", "rigged", "import");
        string rigCookedDir = Path.Combine(cookedDir, "imports", "rigged", "cooked");
        string propImportDir = Path.Combine(cookedDir, "imports", "rigid", "import");
        string propCookedDir = Path.Combine(cookedDir, "imports", "rigid", "cooked");
        string sessionPath = Path.Combine(tmpDir, "session.json");
        string png0Path = Path.Combine(tmpDir, "frame_t0.png");
        string png1Path = Path.Combine(tmpDir, "frame_t05.png");

        string rigContentDir = Path.Combine(contentDir, "rigged");
        string propContentDir = Path.Combine(contentDir, "rigid");
        Directory.CreateDirectory(rigContentDir);
        Directory.CreateDirectory(propContentDir);
        Directory.CreateDirectory(Path.Combine(assetsDir, "scenes"));
        Directory.CreateDirectory(rigCookedDir);
        Directory.CreateDirectory(propCookedDir);

        try
        {
            var utf8 = new UTF8Encoding(false);
            string riggedGltf = Path.Combine(rigContentDir, "rigged.gltf");
            string rigidGltf = Path.Combine(propContentDir, "rigid.gltf");
            File.WriteAllText(riggedGltf, BuildMinimalAnimatedGltf(skinned: true), utf8);
            File.WriteAllText(rigidGltf, BuildMinimalAnimatedGltf(skinned: false), utf8);

            string catalogSource = Path.Combine(assetsDir, "asset_catalog.txt");
            const string sceneGuidStr = "211b0000-0000-4000-8000-000000000003";
            File.WriteAllText(catalogSource,
                "atlantis_asset_catalog_source_version: 1\n" +
                "entry_count: 3\n" +
                $"asset: guid={sceneGuidStr} type=scene root=assets path=scenes/anim_live.scene.txt\n" +
                "asset: guid=211b0000-0000-4000-8000-000000000001 type=gltf_import root=content path=rigged/rigged.gltf\n" +
                "asset: guid=211b0000-0000-4000-8000-000000000002 type=gltf_import root=content path=rigid/rigid.gltf\n", utf8);

            RunTool(importerExe, $"--input=\"{riggedGltf}\" --output-dir=\"{rigImportDir}\" --name=rigged --content-root=\"{rigContentDir}\" --catalog-source=\"{catalogSource}\"", "atlantis_gltf_importer");
            RunTool(cookerExe, $"--kind=cook-manifest --import-dir=\"{rigImportDir}\" --cooked-dir=\"{rigCookedDir}\" --content-parent=\"{contentDir}\"", "atlantis_asset_cooker");
            RunTool(importerExe, $"--input=\"{rigidGltf}\" --output-dir=\"{propImportDir}\" --name=rigid --content-root=\"{propContentDir}\" --catalog-source=\"{catalogSource}\"", "atlantis_gltf_importer");
            RunTool(cookerExe, $"--kind=cook-manifest --import-dir=\"{propImportDir}\" --cooked-dir=\"{propCookedDir}\" --content-parent=\"{contentDir}\"", "atlantis_asset_cooker");

            string riggedMeshGuid = ExtractFirstMeshGuidFromCatalog(Path.Combine(rigImportDir, "import.catalog.txt"));
            string rigidMeshGuid = ExtractFirstMeshGuidFromCatalog(Path.Combine(propImportDir, "import.catalog.txt"));

            EntityGuid heroEntity = EntityGuid.Parse("211b0000-0000-4000-8000-000000000101");
            EntityGuid rigidEntity = EntityGuid.Parse("211b0000-0000-4000-8000-000000000102");
            string sceneSrcPath = Path.Combine(assetsDir, "scenes", "anim_live.scene.txt");
            File.WriteAllText(sceneSrcPath,
                "atlantis_scene_source_version: 7\n" +
                "node_count: 3\n" +
                "active_camera: 3\n" +
                $"node: node_id=1 guid={heroEntity} parent=none position=-0.9 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh={riggedMeshGuid}\n" +
                $"node: node_id=2 guid={rigidEntity} parent=none position=0.0 -0.2 0.0 rotation=0.0 0.0 0.0 scale=0.6 0.6 0.6 mesh={rigidMeshGuid}\n" +
                "node: node_id=3 guid=211b0000-0000-4000-8000-000000000103 parent=none position=0.0 0.5 3.2 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 camera_fov_y=1.04719758 camera_near_z=0.1 camera_far_z=100.0\n",
                utf8);

            RunCooker(cookerExe, $"--kind=scene --source=\"{sceneSrcPath}\" --asset-root=\"{assetsDir}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSource}\"");
            string declPath = Path.Combine(cookedDir, "declarations.txt");
            string fragPath = Path.Combine(cookedDir, "fragments.txt");
            string cookedCatalog = Path.Combine(cookedDir, "asset_catalog.txt");
            File.WriteAllText(declPath,
                "gltf_import\tcontent\trigged/rigged.gltf\n" +
                "gltf_import\tcontent\trigid/rigid.gltf\n" +
                "scene\tassets\tscenes/anim_live.scene.txt\n", utf8);
            string[] frags = {
                Path.Combine(rigImportDir, "import.catalog.txt"),
                Path.Combine(propImportDir, "import.catalog.txt"),
                Path.Combine(cookedDir, "scenes", "anim_live.ascene.catalog.txt"),
            };
            File.WriteAllText(fragPath, string.Join("\n", frags) + "\n", utf8);
            RunCooker(cookerExe, $"--kind=assemble-catalog --catalog-source=\"{catalogSource}\" --declarations=\"{declPath}\" --fragment-list=\"{fragPath}\" --out=\"{cookedCatalog}\"");

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            using var capture0Ready = new ManualResetEventSlim(false);
            using var capture0Done = new ManualResetEventSlim(false);
            using var capture1Ready = new ManualResetEventSlim(false);
            using var capture1Done = new ManualResetEventSlim(false);

            Task captureTask = Task.Run(() =>
            {
                capture0Ready.Wait(cts.Token);
                SessionInfo session = SessionFile.Read(sessionPath);
                using RemoteSession remote = RemoteSession.Connect(session);
                StepResult r0 = remote.Control.Step(new StepRequest(1u, png0Path));
                Assert(r0.IsOk && r0.Report!.Image is not null, $"capture t=0 failed: {r0.Error}");
                capture0Done.Set();

                capture1Ready.Wait(cts.Token);
                StepResult r1 = remote.Control.Step(new StepRequest(1u, png1Path));
                Assert(r1.IsOk && r1.Report!.Image is not null, $"capture t=0.5 failed: {r1.Error}");
                capture1Done.Set();
            }, cts.Token);

            var liveMod = new LiveAnimVerificationModule(heroEntity, rigidEntity, sessionPath, capture0Ready, capture0Done, capture1Ready, capture1Done);
            var liveOpts = new GameHostOptions
            {
                ApplicationName = "Atlantis Live Animation Pixel Proof",
                CatalogPath = cookedCatalog,
                SceneGuid = AssetGuid.Parse(sceneGuidStr),
                ShaderManifestPath = opts["--shader-manifest"],
                DefaultEnvironmentPath = opts["--env"],
                DefaultEnvironmentMetaPath = opts["--env-meta"],
                EnableValidationLayers = true,
                RemotePort = 0,
                SessionFilePath = sessionPath,
                MaxFrames = 240,
            };

            try
            {
                using var err = new StringWriter();
                int rc = GameHost.Run(liveMod, liveOpts, err);
                Assert(rc == GameHost.ExitOk, $"live animation run failed rc={rc}: {err}");
            }
            finally
            {
                cts.Cancel();
            }

            captureTask.GetAwaiter().GetResult();
            Assert(liveMod.VerifiedClips && liveMod.VerifiedRigidMove && liveMod.VerifiedCrossFadeAndStop,
                "live animation module did not complete all verification phases");
            Assert(File.Exists(png0Path) && File.Exists(png1Path), "captured PNG files missing");
            byte[] bytes0 = File.ReadAllBytes(png0Path);
            byte[] bytes1 = File.ReadAllBytes(png1Path);
            Assert(bytes0.Length > 100 && bytes1.Length > 100, "captured PNGs unexpectedly small");
            Assert(!bytes0.AsSpan().SequenceEqual(bytes1), "rendered pixels at t=0 and t=0.5s must differ after skeletal skinning + rigid animation");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static byte[] BuildMinimalPcmWav(int sampleCount = 512, int sampleRate = 22050)
    {
        int dataBytes = sampleCount * 2;
        byte[] wav = new byte[44 + dataBytes];
        Encoding.ASCII.GetBytes("RIFF", 0, 4, wav, 0);
        BitConverter.TryWriteBytes(wav.AsSpan(4, 4), (uint)(wav.Length - 8));
        Encoding.ASCII.GetBytes("WAVEfmt ", 0, 8, wav, 8);
        BitConverter.TryWriteBytes(wav.AsSpan(16, 4), 16u);
        BitConverter.TryWriteBytes(wav.AsSpan(20, 2), (ushort)1);
        BitConverter.TryWriteBytes(wav.AsSpan(22, 2), (ushort)1);
        BitConverter.TryWriteBytes(wav.AsSpan(24, 4), (uint)sampleRate);
        BitConverter.TryWriteBytes(wav.AsSpan(28, 4), (uint)(sampleRate * 2));
        BitConverter.TryWriteBytes(wav.AsSpan(32, 2), (ushort)2);
        BitConverter.TryWriteBytes(wav.AsSpan(34, 2), (ushort)16);
        Encoding.ASCII.GetBytes("data", 0, 4, wav, 36);
        BitConverter.TryWriteBytes(wav.AsSpan(40, 4), (uint)dataBytes);
        for (int i = 0; i < sampleCount; ++i)
        {
            short sample = (short)(Math.Sin(i * 0.15) * 4000.0);
            BitConverter.TryWriteBytes(wav.AsSpan(44 + i * 2, 2), sample);
        }
        return wav;
    }

    private static void TestHudAndAudioHeadless()
    {
        var hud = new HeadlessHudView(1280u, 720u);
        hud.DrawRect(10, 10, 200, 40, HudColor.PanelDark);
        hud.DrawProgressBar(10, 60, 200, 20, 0.5f, HudColor.PanelDark, HudColor.AccentGold, HudColor.White);
        hud.DrawText(20, 20, "SCORE 5", HudColor.White, 2.0f);
        Assert(hud.Commands.Count == 5, $"expected 5 HUD commands, got {hud.Commands.Count}");

        // Pure-managed MenuScreen keyboard + mouse navigation.
        var menu = new MenuScreen("RUINS", "DEMO", new MenuButton("start", "START"), new MenuButton("quit", "QUIT"));
        var input = new MockInput();
        input.PressedKeys.Add(KeyCode.DownArrow);
        hud.Clear();
        Assert(menu.UpdateAndDraw(hud, input) is null, "DownArrow should move selection, not activate");
        Assert(menu.SelectedIndex == 1, $"expected SelectedIndex=1, got {menu.SelectedIndex}");
        input.PressedKeys.Clear();
        input.PressedKeys.Add(KeyCode.Enter);
        hud.Clear();
        Assert(menu.UpdateAndDraw(hud, input) == "quit", "Enter should activate 'quit'");
        Assert(hud.Commands.Count > 5, "MenuScreen must emit backdrop, panel, title, and buttons");

        // HeadlessAudioView + ReplayRunner integration.
        var audio = new HeadlessAudioView();
        var replay = new InputReplay(AssetGuid.Parse("213a0000-0000-4000-8000-000000000099"), 1.0f / 60.0f, 3ul,
            Array.Empty<InputReplayEvent>());
        var headlessHud = new HeadlessHudView();
        var mod = new HeadlessHudAudioModule();
        ulong ticks = ReplayRunner.RunHeadless(mod, new MockWorld(), replay, hud: headlessHud, audio: audio);
        Assert(ticks == 3ul, $"expected 3 ticks, got {ticks}");
        Assert(headlessHud.Commands.Count >= 2, "expected HUD commands recorded during headless replay");
        Assert(audio.Events.Count == 3, $"expected 3 audio events recorded, got {audio.Events.Count}");
        Assert(audio.GetStatus().BgmPlaying && MathF.Abs(audio.GetStatus().MasterVolume - 0.5f) < 1e-4f,
            "expected BGM playing and MasterVolume=0.5 in headless audio view");

        // Spec 0265 R4: stereo-panned SFX recording, clamping, non-finite rejection, and IAudioView default fallback.
        var panClip = audio.LoadWav("artillery.wav");
        audio.PlaySfx(panClip, 0.8f, 1.0f, 0.0f);
        audio.PlaySfx(panClip, 0.8f, 1.0f, -0.55f);
        audio.PlaySfx(panClip, 0.8f, 1.0f, 2.5f);
        Assert(audio.Events[^3] == "sfx:artillery.wav", $"center pan must keep exact legacy event, got {audio.Events[^3]}");
        Assert(audio.Events[^2] == "sfx:artillery.wav:pan=-0.55", $"unexpected left pan event: {audio.Events[^2]}");
        Assert(audio.Events[^1] == "sfx:artillery.wav:pan=1.00", $"expected clamped +1.00 pan event, got {audio.Events[^1]}");
        bool threwNan = false;
        try { audio.PlaySfx(panClip, 0.8f, 1.0f, float.NaN); } catch (ArgumentOutOfRangeException) { threwNan = true; }
        Assert(threwNan, "HeadlessAudioView.PlaySfx must reject NaN pan");

        // Spec 0274 R6: IDecalView, DecalColor.FromSrgb, EmptyDecalView, HeadlessDecalView, and 0 B steady-state alloc.
        DecalColor lin = DecalColor.FromSrgb(0.5f, 1.0f, 0.0f, 0.8f, intensity: 2.0f);
        Assert(lin.R > 0.41f && lin.R < 0.45f, $"unexpected FromSrgb linear R: {lin.R}");
        Assert(MathF.Abs(lin.G - 2.0f) < 1e-4f && MathF.Abs(lin.B) < 1e-6f && MathF.Abs(lin.A - 0.8f) < 1e-6f,
            $"unexpected FromSrgb color: {lin}");

        Assert(EmptyDecalView.Instance.Count == 0, "EmptyDecalView.Count must be 0");
        EmptyDecalView.Instance.DrawRing(Vector3.Zero, 3.0f, 0.8f, DecalColor.White);
        Assert(EmptyDecalView.Instance.Count == 0, "EmptyDecalView.DrawRing must be a no-op");
        Assert(!EmptyDecalView.Instance.ReleaseTexture(new DecalTextureHandle(1u)), "EmptyDecalView.ReleaseTexture must return false");

        var decals = new HeadlessDecalView();
        byte[] rgba2x2 = new byte[16];
        DecalTextureHandle tex = decals.UploadTextureRgba8(2u, 2u, rgba2x2);
        Assert(tex.IsValid, "HeadlessDecalView texture handle must be valid");
        decals.DrawRing(new Vector3(1f, 0f, 2f), 4.0f, 0.8f, lin, height: 3.0f, sortOrder: 1);
        decals.DrawDashedRing(new Vector3(5f, 0f, -2f), 6.0f, 0.85f, 24f, 0.25f, lin, sortOrder: 2);
        decals.DrawSoftDisc(new Vector3(-3f, 0f, 1f), 2.5f, lin, falloff: 1.5f, sortOrder: -1);
        decals.DrawDashedStrip(new Vector3(0f, 0f, 0f), new Vector3(0f, 0f, -10f), 2.0f, 5.0f, 0.6f, 0.1f, lin);
        decals.DrawTexturedQuad(new Vector3(2f, 0f, 3f), new Vector3(1.5f, 1.0f, 1.5f), 0.5f, tex, DecalColor.White);
        Assert(decals.Count == 5 && decals.Decals.Count == 5, $"expected 5 decals, got {decals.Count}");
        Assert(decals.Decals[0].Shape == DecalShape.Ring && MathF.Abs(decals.Decals[0].ShapeParams.X - 0.4f) < 1e-5f,
            "DrawRing inner radius fraction should map to local [0..0.5]");
        Assert(decals.Decals[1].Shape == DecalShape.DashedRing && decals.Decals[1].ShapeParams.Y == 24f,
            "DrawDashedRing dash count mismatch");
        Assert(decals.Decals[3].Shape == DecalShape.DashedStrip && MathF.Abs(decals.Decals[3].EulerRadians.Y - (MathF.PI * 0.5f)) < 1e-4f,
            $"DrawDashedStrip along -Z should have yaw=+pi/2, got {decals.Decals[3].EulerRadians.Y}");
        Assert(decals.Decals[4].Texture == tex, "DrawTexturedQuad texture handle mismatch");

        // Steady-state 0 B managed allocation across repeated Clear + Draw cycles.
        decals.Clear();
        long allocDecalBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int iter = 0; iter < 50; ++iter)
        {
            decals.Clear();
            decals.DrawRing(Vector3.Zero, 3.0f, 0.8f, lin);
            decals.DrawDashedRing(Vector3.One, 5.0f, 0.85f, 16f, 0.1f, lin);
            decals.DrawSoftDisc(Vector3.Zero, 2.0f, lin);
            decals.DrawDashedStrip(Vector3.Zero, new Vector3(10f, 0f, 0f), 2.0f, 5f, 0.6f, 0f, lin);
        }
        long allocDecalAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert(allocDecalAfter - allocDecalBefore == 0, $"HeadlessDecalView allocated {allocDecalAfter - allocDecalBefore} B in steady state");

        Assert(decals.ReleaseTexture(tex), "ReleaseTexture should succeed for live handle");
        Assert(!decals.ReleaseTexture(tex), "Double ReleaseTexture must return false");
        bool threwStaleTex = false;
        try { decals.DrawTexturedQuad(Vector3.Zero, Vector3.One, 0f, tex, DecalColor.White); } catch (ArgumentException) { threwStaleTex = true; }
        Assert(threwStaleTex, "DrawTexturedQuad with released texture handle must throw ArgumentException");

        // Spec 0281 R5: IWaterView, WaterSurface.CreateCoastalEstuary, EmptyWaterView, HeadlessWaterView, and 0 B steady-state alloc.
        WaterSurface estuary = WaterSurface.CreateCoastalEstuary(
            new Vector3(0f, -0.25f, 0f), new Vector2(40f, 30f), timeSeconds: 4.5f);
        Assert(estuary.HalfExtents.X == 40f && estuary.HalfExtents.Y == 30f, "CreateCoastalEstuary half extents mismatch");
        Assert(MathF.Abs(estuary.TimeSeconds - 4.5f) < 1e-6f && estuary.FoamIntensity > 0f && estuary.DepthAbsorption > 0f,
            "CreateCoastalEstuary optical defaults mismatch");

        Assert(EmptyWaterView.Instance.Count == 0, "EmptyWaterView.Count must be 0");
        EmptyWaterView.Instance.Draw(estuary);
        Assert(EmptyWaterView.Instance.Count == 0, "EmptyWaterView.Draw must be a no-op");

        var water = new HeadlessWaterView();
        for (int i = 0; i < 20; ++i)
        {
            water.Draw(estuary with { SortOrder = i, TimeSeconds = i * 0.5f });
        }
        Assert(water.Count == 16 && water.Surfaces.Count == 16, $"HeadlessWaterView must cap at 16 surfaces, got {water.Count}");
        Assert(water.Surfaces[0].SortOrder == 0 && water.Surfaces[15].SortOrder == 15, "HeadlessWaterView surface order mismatch");

        water.Clear();
        Assert(water.Count == 0, "HeadlessWaterView.Clear must reset Count to 0");
        long allocWaterBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int iter = 0; iter < 50; ++iter)
        {
            water.Clear();
            WaterSurface frameWater = WaterSurface.CreateCoastalEstuary(
                new Vector3(0f, -0.1f, 0f), new Vector2(30f, 30f), timeSeconds: iter * 0.016f);
            water.Draw(in frameWater);
        }
        long allocWaterAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert(allocWaterAfter - allocWaterBefore == 0, $"HeadlessWaterView allocated {allocWaterAfter - allocWaterBefore} B in steady state");

        // Spec 0283 R5: ILodView, MeshLodGroupDesc.Create, EmptyLodView, HeadlessLodView, and 0 B steady-state alloc.
        AssetGuid lod0Id = AssetGuid.Parse("11111111-1111-4111-8111-111111111111");
        AssetGuid lod1Id = AssetGuid.Parse("22222222-2222-4222-8222-222222222222");
        AssetGuid lod2Id = AssetGuid.Parse("33333333-3333-4333-8333-333333333333");
        MeshLodGroupDesc lodGroup = MeshLodGroupDesc.Create(
            lod0Id, 0.14f, lod1Id, 0.05f, lod2Id, 0.0f,
            shadowLodBias: 1u, hysteresis: 0.02f, cullScreenHeight: 0.008f, boundingRadiusOverride: 1.5f);
        Assert(lodGroup.LevelCount == 3u && lodGroup.ShadowLodBias == 1u, "MeshLodGroupDesc.Create mismatch");

        Assert(!EmptyLodView.Instance.RegisterMeshGroup(in lodGroup), "EmptyLodView.RegisterMeshGroup must return false");
        Assert(!EmptyLodView.Instance.UnregisterMeshGroup(lod0Id), "EmptyLodView.UnregisterMeshGroup must return false");
        Assert(EmptyLodView.Instance.GetStats() == LodStats.Empty, "EmptyLodView.GetStats must return LodStats.Empty");

        var lodView = new HeadlessLodView();
        Assert(lodView.RegisterMeshGroup(in lodGroup), "HeadlessLodView must accept valid 3-level group");
        Assert(lodView.RegisteredGroups.Count == 1, "HeadlessLodView must record registered group");
        MeshLodGroupDesc badAscending = MeshLodGroupDesc.Create(lod0Id, 0.05f, lod1Id, 0.20f);
        Assert(!lodView.RegisterMeshGroup(in badAscending), "HeadlessLodView must reject ascending screen-height thresholds");

        lodView.SetGlobalBias(0.5f, forcedLod: 1);
        LodStats lodSt = lodView.GetStats();
        Assert(lodSt.RegisteredGroups == 1u && MathF.Abs(lodSt.GlobalLodBias - 0.5f) < 1e-6f && lodSt.ForcedLod == 1,
            $"unexpected HeadlessLodView stats: {lodSt}");

        bool threwBadLodBias = false;
        try { lodView.SetGlobalBias(float.NaN); } catch (ArgumentOutOfRangeException) { threwBadLodBias = true; }
        Assert(threwBadLodBias, "HeadlessLodView.SetGlobalBias must reject NaN");
        bool threwBadForcedLod = false;
        try { lodView.SetGlobalBias(0f, forcedLod: 4); } catch (ArgumentOutOfRangeException) { threwBadForcedLod = true; }
        Assert(threwBadForcedLod, "HeadlessLodView.SetGlobalBias must reject forcedLod >= 4");

        long allocLodBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int iter = 0; iter < 50; ++iter)
        {
            lodView.SetGlobalBias(iter * 0.01f, -1);
            LodStats s = lodView.GetStats();
            if (s.RegisteredGroups != 1u) throw new InvalidOperationException("unexpected group count");
        }
        long allocLodAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert(allocLodAfter - allocLodBefore == 0, $"HeadlessLodView allocated {allocLodAfter - allocLodBefore} B in steady state");

        Assert(lodView.UnregisterMeshGroup(lod0Id), "HeadlessLodView.UnregisterMeshGroup must return true");
        Assert(!lodView.UnregisterMeshGroup(lod0Id), "Double UnregisterMeshGroup must return false");
    }

    private static void TestLiveHudAndAudio(Dictionary<string, string> opts)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_hud_audio_live_{Environment.ProcessId}");
        string wavPath = Path.Combine(tmpDir, "chime.wav");
        string sessionPath = Path.Combine(tmpDir, "session.json");
        string pngOffPath = Path.Combine(tmpDir, "hud_off.png");
        string pngOnPath = Path.Combine(tmpDir, "hud_on.png");
        Directory.CreateDirectory(tmpDir);

        try
        {
            File.WriteAllBytes(wavPath, BuildMinimalPcmWav());
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            using var cap0Ready = new ManualResetEventSlim(false);
            using var cap0Done = new ManualResetEventSlim(false);
            using var cap1Ready = new ManualResetEventSlim(false);
            using var cap1Done = new ManualResetEventSlim(false);

            Task captureTask = Task.Run(() =>
            {
                cap0Ready.Wait(cts.Token);
                SessionInfo session = SessionFile.Read(sessionPath);
                using RemoteSession remote = RemoteSession.Connect(session);
                StepResult r0 = remote.Control.Step(new StepRequest(1u, pngOffPath));
                Assert(r0.IsOk && r0.Report!.Image is not null, $"capture hud_off failed: {r0.Error}");
                cap0Done.Set();

                cap1Ready.Wait(cts.Token);
                StepResult r1 = remote.Control.Step(new StepRequest(1u, pngOnPath));
                Assert(r1.IsOk && r1.Report!.Image is not null, $"capture hud_on failed: {r1.Error}");
                cap1Done.Set();
            }, cts.Token);

            var mod = new LiveHudAudioModule(wavPath, sessionPath, cap0Ready, cap0Done, cap1Ready, cap1Done);
            var liveOpts = BuildLiveOptions(opts, "Atlantis Live HUD+Audio Test", 240);
            liveOpts.RemotePort = 0;
            liveOpts.SessionFilePath = sessionPath;

            try
            {
                using var err = new StringWriter();
                int rc = GameHost.Run(mod, liveOpts, err);
                Assert(rc == GameHost.ExitOk, $"live HUD+Audio run failed rc={rc}: {err}");
            }
            finally
            {
                cts.Cancel();
            }

            captureTask.GetAwaiter().GetResult();
            Assert(mod.VerifiedAudio && mod.VerifiedHudCleared, "live HUD+Audio module did not finish all checks");
            Assert(File.Exists(pngOffPath) && File.Exists(pngOnPath), "captured HUD PNGs missing");
            byte[] offBytes = File.ReadAllBytes(pngOffPath);
            byte[] onBytes = File.ReadAllBytes(pngOnPath);
            Assert(offBytes.Length > 100 && onBytes.Length > 100, "captured HUD PNGs unexpectedly small");
            Assert(!offBytes.AsSpan().SequenceEqual(onBytes), "rendered pixels with HUD enabled must differ from HUD disabled");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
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
            Assert(root.GetProperty("startupMs").GetDouble() > 0.0, "bad startupMs");
            Assert(root.GetProperty("frameP50Ms").GetDouble() >= 0.0, "bad frameP50Ms");
            Assert(root.GetProperty("frameP95Ms").GetDouble() >= root.GetProperty("frameP50Ms").GetDouble(), "bad frameP95Ms");
            Assert(root.GetProperty("frameP99Ms").GetDouble() >= root.GetProperty("frameP95Ms").GetDouble(), "bad frameP99Ms");
            Assert(root.GetProperty("frameMaxMs").GetDouble() >= root.GetProperty("frameP99Ms").GetDouble() - 0.051, "bad frameMaxMs");
            Assert(root.GetProperty("peakWorkingSetBytes").GetInt64() > 0, "bad peakWorkingSetBytes");
            Assert(root.GetProperty("gcGen0Collections").GetInt32() >= 0, "bad gcGen0Collections");
            Assert(root.GetProperty("gcGen1Collections").GetInt32() >= 0, "bad gcGen1Collections");
            Assert(root.GetProperty("gcGen2Collections").GetInt32() >= 0, "bad gcGen2Collections");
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
        public Vector2 PointerPosition { get; set; } = Vector2.Zero;
        public Vector2 PointerDelta => Vector2.Zero;
        public Vector2 WheelDelta { get; set; } = Vector2.Zero;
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
        public IEntityCommands Commands { get; } = new NoOpEntityCommands();
        public IAnimationView Animations { get; } = new HeadlessAnimationView();
        public IHudView Hud { get; } = new HeadlessHudView();
        public IAudioView Audio { get; } = new HeadlessAudioView();
        public ISceneManager Scenes { get; } = new HeadlessSceneManager(AssetGuid.Parse("20500000-0000-4000-8000-000000000001"));
        public ISaveStore Saves { get; } = new MemorySaveStore();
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

    private sealed class HeadlessAnimModule : IGameModule
    {
        private readonly EntityGuid _entity;
        public AnimationState LastState;
        public HeadlessAnimModule(EntityGuid entity) => _entity = entity;
        public void OnStart(IGameContext context) => context.Animations.Play(_entity, "Run", loop: true);
        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            context.Animations.Step(fixedDeltaTime);
            LastState = context.Animations.GetState(_entity);
        }
        public void OnShutdown(IGameContext context) { }
    }

    private sealed class LiveAnimVerificationModule : IGameModule
    {
        private readonly EntityGuid _hero;
        private readonly EntityGuid _rigid;
        private readonly string _sessionPath;
        private readonly ManualResetEventSlim _cap0Ready;
        private readonly ManualResetEventSlim _cap0Done;
        private readonly ManualResetEventSlim _cap1Ready;
        private readonly ManualResetEventSlim _cap1Done;
        private int _phase;

        public bool VerifiedClips;
        public bool VerifiedRigidMove;
        public bool VerifiedCrossFadeAndStop;

        public LiveAnimVerificationModule(EntityGuid hero, EntityGuid rigid, string sessionPath,
            ManualResetEventSlim cap0Ready, ManualResetEventSlim cap0Done,
            ManualResetEventSlim cap1Ready, ManualResetEventSlim cap1Done)
        {
            _hero = hero;
            _rigid = rigid;
            _sessionPath = sessionPath;
            _cap0Ready = cap0Ready;
            _cap0Done = cap0Done;
            _cap1Ready = cap1Ready;
            _cap1Done = cap1Done;
        }

        public void OnStart(IGameContext context)
        {
            Assert(context.Animations.GetClipCount(_hero) == 2u, "expected 2 clips on skinned hero");
            AnimationClipInfo c0 = context.Animations.GetClipInfo(_hero, 0u);
            Assert(c0.Name == "Wave" && c0.IsSkinned && c0.JointCount == 2u, $"unexpected hero clip0: {c0}");
            Assert(context.Animations.GetClipCount(_rigid) == 1u, "expected 1 clip on rigid entity");
            AnimationClipInfo r0 = context.Animations.GetClipInfo(_rigid, 0u);
            Assert(r0.Name == "Slide" && !r0.IsSkinned && r0.JointCount == 0u, $"unexpected rigid clip0: {r0}");
            VerifiedClips = true;

            // Start only skinned Hero first so png0 vs png1 isolates pure skeletal skinning pixel deformation.
            context.Animations.Play(_hero, "Wave", loop: true, speed: 1.0f, blendDurationSeconds: 0.0f);
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime) { }

        public void OnUpdate(IGameContext context, float deltaTime)
        {
            if (_phase == 0 && File.Exists(_sessionPath))
            {
                _phase = 1;
                _cap0Ready.Set();
            }
            else if (_phase == 1 && _cap0Done.IsSet)
            {
                _phase = 2;
                context.Animations.Step(0.5f);
                AnimationState st = context.Animations.GetState(_hero);
                Assert(st.Playing && MathF.Abs(st.TimeSeconds - 0.5f) < 1e-3f, $"unexpected stepped state: {st}");
                _cap1Ready.Set();
            }
            else if (_phase == 2 && _cap1Done.IsSet)
            {
                _phase = 3;
                // Now verify rigid scene-node animation, cross-fade, and stop.
                context.Animations.Play(_rigid, "Slide", loop: true, speed: 1.0f, blendDurationSeconds: 0.0f);
                context.Animations.Step(0.5f);
                TransformData rigidTr = context.World.GetTransform(_rigid);
                Assert(MathF.Abs(rigidTr.Position.X - 1.0f) < 1e-3f, $"expected rigid X ~ 1.0, got {rigidTr.Position}");
                VerifiedRigidMove = true;

                context.Animations.Play(_hero, "Idle", loop: true, speed: 1.0f, blendDurationSeconds: 0.25f);
                context.Animations.Step(0.1f);
                // Spec 0251 R5: exercise live P/Invoke PlayBatch with phase offset and restart_if_same_clip.
                Span<AnimationPlayCommand> liveBatch = stackalloc AnimationPlayCommand[1];
                liveBatch[0] = new AnimationPlayCommand(_hero, 0u, StartTimeSeconds: 0.3f, Speed: 1.0f,
                    BlendDurationSeconds: 0.0f, Loop: true, RestartIfSameClip: true);
                context.Animations.PlayBatch(liveBatch);
                AnimationState batchState = context.Animations.GetState(_hero);
                Assert(batchState.Playing && batchState.ClipIndex == 0u && MathF.Abs(batchState.TimeSeconds - 0.3f) < 1e-3f,
                    $"live PlayBatch state mismatch: {batchState}");
                context.Animations.Stop(_hero);
                Assert(!context.Animations.GetState(_hero).Playing, "expected hero stopped");
                VerifiedCrossFadeAndStop = true;
                context.RequestExit();
            }
        }

        public void OnShutdown(IGameContext context) { }
    }

    private sealed class HeadlessHudAudioModule : IGameModule
    {
        private AudioClipId _clip;
        public void OnStart(IGameContext context)
        {
            _clip = context.Audio.LoadWav("assets/audio/chime.wav");
            context.Audio.SetBusVolume(AudioBus.Master, 0.5f);
            context.Audio.PlayBgm(_clip, loop: true, volume: 0.4f);
            context.Audio.PlaySfx(_clip, volume: 0.9f, pitch: 1.0f);
        }
        public void OnFixedTick(IGameContext context, float fixedDeltaTime) { }
        public void OnUpdate(IGameContext context, float deltaTime)
        {
            context.Hud.Clear();
            context.Hud.DrawRect(16, 16, 200, 32, HudColor.PanelDark);
            context.Hud.DrawText(24, 24, $"TICK {context.TickCount}", HudColor.White, 2.0f);
        }
        public void OnShutdown(IGameContext context) { }
    }

    private sealed class LiveHudAudioModule : IGameModule
    {
        private readonly string _wavPath;
        private readonly string _sessionPath;
        private readonly ManualResetEventSlim _cap0Ready;
        private readonly ManualResetEventSlim _cap0Done;
        private readonly ManualResetEventSlim _cap1Ready;
        private readonly ManualResetEventSlim _cap1Done;
        private readonly MenuScreen _menu = new("RUINS ADVENTURE", "M3-2 HUD VERIFY",
            new MenuButton("play", "PLAY"), new MenuButton("quit", "QUIT"));
        private AudioClipId _clip;
        private int _phase;

        public bool VerifiedAudio;
        public bool VerifiedHudCleared;

        public LiveHudAudioModule(string wavPath, string sessionPath,
            ManualResetEventSlim cap0Ready, ManualResetEventSlim cap0Done,
            ManualResetEventSlim cap1Ready, ManualResetEventSlim cap1Done)
        {
            _wavPath = wavPath;
            _sessionPath = sessionPath;
            _cap0Ready = cap0Ready;
            _cap0Done = cap0Done;
            _cap1Ready = cap1Ready;
            _cap1Done = cap1Done;
        }

        public void OnStart(IGameContext context)
        {
            Assert(context.Hud.ViewportWidth > 0u && context.Hud.ViewportHeight > 0u, "expected positive viewport extent");
            _clip = context.Audio.LoadWav(_wavPath);
            Assert(_clip.IsValid, "expected valid audio clip id");
            context.Audio.SetBusVolume(AudioBus.Master, 0.15f);
            context.Audio.SetBusVolume(AudioBus.Sfx, 0.5f);
            context.Audio.SetBusVolume(AudioBus.Bgm, 0.35f);
            context.Audio.PlaySfx(_clip, 0.8f, 1.0f);
            context.Audio.PlaySfx(_clip, 0.8f, 1.0f, -0.5f);
            context.Audio.PlaySfx(_clip, 0.8f, 1.0f, 0.5f);
            context.Audio.PlayBgm(_clip, loop: true, volume: 0.4f);
            AudioStatus st = context.Audio.GetStatus();
            Assert(st.BgmPlaying && MathF.Abs(st.MasterVolume - 0.15f) < 1e-3f && MathF.Abs(st.BgmVolume - 0.35f) < 1e-3f,
                $"unexpected audio status: {st}");
            VerifiedAudio = true;
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime) { }

        public void OnUpdate(IGameContext context, float deltaTime)
        {
            if (_phase == 0 && File.Exists(_sessionPath))
            {
                _phase = 1;
                _cap0Ready.Set();
            }
            else if (_phase == 1 && _cap0Done.IsSet)
            {
                _phase = 2;
                context.Hud.Clear();
                context.Hud.DrawRect(24, 24, 340, 72, HudColor.PanelDark);
                context.Hud.DrawProgressBar(36, 64, 316, 18, 0.7f, HudColor.Black, HudColor.AccentGold, HudColor.White);
                context.Hud.DrawText(36, 36, "CRYSTALS: 7/10", HudColor.White, 2.0f);
                _ = _menu.UpdateAndDraw(context.Hud, context.Input);
                _cap1Ready.Set();
            }
            else if (_phase == 2 && _cap1Done.IsSet)
            {
                _phase = 3;
                context.Audio.StopBgm();
                Assert(!context.Audio.GetStatus().BgmPlaying, "expected BGM stopped");
                context.Audio.Unload(_clip);
                context.Hud.Clear();
                VerifiedHudCleared = true;
                context.RequestExit();
            }
        }

        public void OnShutdown(IGameContext context) { }
    }

    private static void TestSaveAndSceneHeadless()
    {
        AssetGuid sceneA = AssetGuid.Parse("215a0000-0000-4000-8000-000000000001");
        AssetGuid sceneB = AssetGuid.Parse("215a0000-0000-4000-8000-000000000002");
        EntityGuid crystal2 = EntityGuid.Parse("215a0000-0000-4000-8000-000000000102");
        EntityGuid crystal1 = EntityGuid.Parse("215a0000-0000-4000-8000-000000000101");

        // 1. Canonical SaveData round-trip (atlantis.save/1) with SHA-256 verification and sorted collections.
        var save = new SaveData(sceneA, gameVersion: 2)
        {
            CheckpointId = "bridge_far",
            PlayTimeSeconds = 42.5,
        };
        Assert(save.AddCollectedEntity(crystal2), "first add should succeed");
        Assert(save.AddCollectedEntity(crystal1), "second add should succeed");
        Assert(!save.AddCollectedEntity(crystal1), "duplicate collected entity must be deduplicated");
        save.SetFlag("exit_unlocked", true);
        save.SetInt("retries", 3);
        save.SetFloat("best_time", 19.75);
        save.SetVector("player_pos", new Vector3(4.25f, 1.5f, -0.5f));
        save.SetString("mode", "adventure");

        string json1 = save.ToJson();
        string json2 = save.ToJson();
        Assert(json1 == json2, "SaveData.ToJson() must be byte-for-byte deterministic");
        Assert(SaveData.TryParse(json1, out SaveData? parsed, out SaveStatus parseStatus, out string? parseErr) &&
               parseStatus == SaveStatus.Ok && parsed is not null,
            $"SaveData.TryParse failed: {parseStatus} {parseErr}");
        Assert(parsed!.SceneGuid == sceneA && parsed.GameVersion == 2 && parsed.CheckpointId == "bridge_far",
            "SaveData header fields mismatch");
        Assert(parsed.CollectedEntities.Count == 2 && parsed.CollectedEntities[0] == crystal1 && parsed.CollectedEntities[1] == crystal2,
            "CollectedEntities must round-trip sorted");
        Assert(parsed.TryGetFlag("exit_unlocked", out bool fl) && fl, "flag mismatch");
        Assert(parsed.TryGetInt("retries", out long retries) && retries == 3, "int mismatch");
        Assert(parsed.TryGetFloat("best_time", out double bt) && Math.Abs(bt - 19.75) < 1e-9, "float mismatch");
        Assert(parsed.TryGetVector("player_pos", out Vector3 pv) && Vector3.Distance(pv, new Vector3(4.25f, 1.5f, -0.5f)) < 1e-5f,
            "vector mismatch");
        Assert(parsed.TryGetString("mode", out string mode) && mode == "adventure", "string mismatch");

        // 2. Tamper detection (SHA-256) & unsupported formatVersion.
        string tampered = json1.Replace("\"retries\":3", "\"retries\":9", StringComparison.Ordinal);
        Assert(!SaveData.TryParse(tampered, out _, out SaveStatus tamperStatus, out _) && tamperStatus == SaveStatus.Corrupted,
            $"expected Corrupted on tampered payload, got {tamperStatus}");
        string futureVer = json1.Replace("\"formatVersion\":1", "\"formatVersion\":99", StringComparison.Ordinal);
        Assert(!SaveData.TryParse(futureVer, out _, out SaveStatus verStatus, out _) && verStatus == SaveStatus.UnsupportedVersion,
            $"expected UnsupportedVersion, got {verStatus}");

        // 3. FileSaveStore atomic replace, .bak backup recovery, and slot traversal refusal.
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_save_store_test_{Environment.ProcessId}");
        if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        try
        {
            var store = new FileSaveStore(tmpDir);
            foreach (string badSlot in new[] { "", "../escape", "a/b", "CON", "slot.1", new string('a', 65) })
            {
                bool threw = false;
                try { _ = store.Exists(badSlot); } catch (ArgumentException) { threw = true; }
                Assert(threw, $"slot '{badSlot}' must be rejected");
            }

            Assert(store.Load("slot1").Status == SaveStatus.NotFound, "missing slot must return NotFound");
            Assert(store.Save("slot1", save) == SaveStatus.Ok, "initial save must succeed");
            Assert(store.Exists("slot1") && store.ListSlots().Count == 1 && store.ListSlots()[0] == "slot1",
                "saved slot must appear in Exists and ListSlots");

            // Second write rotates v1 into .bak.
            var saveV2 = new SaveData(sceneB, gameVersion: 2) { CheckpointId = "exit_gate" };
            Assert(store.Save("slot1", saveV2) == SaveStatus.Ok, "overwrite save must succeed");
            Assert(File.Exists(store.GetBackupPath("slot1")), "overwrite must produce .bak backup");
            SaveLoadResult loadedV2 = store.Load("slot1");
            Assert(loadedV2.Status == SaveStatus.Ok && loadedV2.Data!.CheckpointId == "exit_gate",
                "overwrite save must load latest payload");

            // Corrupt primary file: strict Load reports Corrupted, backup fallback restores v1 cleanly.
            File.WriteAllText(store.GetPrimaryPath("slot1"), "{corrupted");
            Assert(store.Load("slot1", allowBackupFallback: false).Status == SaveStatus.Corrupted,
                "strict load must report Corrupted");
            SaveLoadResult recovered = store.Load("slot1", allowBackupFallback: true);
            Assert(recovered.Status == SaveStatus.RestoredFromBackup && recovered.Data!.CheckpointId == "bridge_far",
                $"expected RestoredFromBackup(bridge_far), got {recovered.Status}");

            Assert(store.Delete("slot1") && !store.Exists("slot1") && !File.Exists(store.GetBackupPath("slot1")),
                "Delete must remove both primary and backup files");
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
        }

        // 4. Headless ReplayRunner multi-scene switch, clean restart, and cross-session MemorySaveStore reload.
        var memSaves = new MemorySaveStore();
        var replay = new InputReplay(sceneA, 1.0f / 60.0f, 6ul, Array.Empty<InputReplayEvent>());
        var sceneMgr1 = new HeadlessSceneManager(sceneA, new[] { sceneB });
        var hud1 = new HeadlessHudView();
        var comps1 = new ComponentStore();
        var mod1 = new HeadlessSaveSceneModule(sceneA, sceneB, crystal1, isRestoreSession: false);
        ulong ticks1 = ReplayRunner.RunHeadless(mod1, new MockWorld(), replay, components: comps1, hud: hud1, scenes: sceneMgr1, saves: memSaves);
        Assert(ticks1 == 6ul, $"expected monotonic 6 ticks across scene transitions, got {ticks1}");
        Assert(mod1.Transitions.Count == 2, $"expected 2 scene transitions (Switch + Reload), got {mod1.Transitions.Count}");
        Assert(mod1.Transitions[0].Kind == SceneTransitionKind.Switch && mod1.Transitions[0].CurrentSceneGuid == sceneB,
            "first transition must switch to sceneB");
        Assert(mod1.Transitions[1].Kind == SceneTransitionKind.Reload && mod1.Transitions[1].CurrentSceneGuid == sceneB,
            "second transition must cleanly reload sceneB");
        Assert(mod1.ObservedCleanResetOnTransition, "Components and Hud must be cleared before OnSceneLoaded");

        // Second headless session restores progress from MemorySaveStore and transitions to saved scene.
        var sceneMgr2 = new HeadlessSceneManager(sceneA, new[] { sceneB });
        var mod2 = new HeadlessSaveSceneModule(sceneA, sceneB, crystal1, isRestoreSession: true);
        _ = ReplayRunner.RunHeadless(mod2, new MockWorld(), replay, scenes: sceneMgr2, saves: memSaves);
        Assert(mod2.RestoredCrystal && mod2.Transitions.Count == 1 && mod2.Transitions[0].CurrentSceneGuid == sceneB,
            "second session must restore saved crystal and transition to saved sceneB");
    }

    private static void TestLiveSaveAndSceneSwitch(Dictionary<string, string> opts)
    {
        AssetGuid sceneA = AssetGuid.Parse(opts["--scene-guid"]);
        AssetGuid sceneB = AssetGuid.Parse("263b35a6-e487-4380-aa77-5591d9911611");  // scenes/emissive_demo.scene.txt
        EntityGuid entityA = EntityGuid.Parse("05a37f62-c177-43db-a171-5a974592ae42");
        EntityGuid entityB = EntityGuid.Parse("4212ffad-ebb0-48b8-a406-94896199afd0");
        string saveDir = Path.Combine(Path.GetTempPath(), $"atlantis_live_save_scene_{Environment.ProcessId}");
        if (Directory.Exists(saveDir)) Directory.Delete(saveDir, recursive: true);

        try
        {
            // Session 1: mutate entityA, save progress pointing to sceneB, reload sceneA (clean restart -> pristine transform), then switch to sceneB.
            var session1 = new LiveSaveSceneSession1Module(sceneA, sceneB, entityA, entityB);
            var opts1 = BuildLiveOptions(opts, "Atlantis Live Save+Scene Session 1", 20);
            opts1.SaveDirectory = saveDir;
            using (var err = new StringWriter())
            {
                int rc = GameHost.Run(session1, opts1, err);
                Assert(rc == GameHost.ExitOk, $"live save/scene session 1 failed rc={rc}: {err}");
            }
            Assert(session1.VerifiedCleanRestart && session1.VerifiedSceneSwitch,
                "session 1 did not verify both clean restart and catalog scene switch");

            // Session 2: launch a fresh child process proving real cross-process quit + reload + saved scene switch.
            string assemblyPath = Assembly.GetExecutingAssembly().Location;
            var psi = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add(assemblyPath);
            psi.ArgumentList.Add("live-save-scene-restore");
            psi.ArgumentList.Add("--catalog"); psi.ArgumentList.Add(opts["--catalog"]);
            psi.ArgumentList.Add("--scene-guid"); psi.ArgumentList.Add(opts["--scene-guid"]);
            psi.ArgumentList.Add("--shader-manifest"); psi.ArgumentList.Add(opts["--shader-manifest"]);
            psi.ArgumentList.Add("--env"); psi.ArgumentList.Add(opts["--env"]);
            psi.ArgumentList.Add("--env-meta"); psi.ArgumentList.Add(opts["--env-meta"]);
            psi.ArgumentList.Add("--save-dir"); psi.ArgumentList.Add(saveDir);

            using Process? child = Process.Start(psi);
            Assert(child is not null, "failed starting live-save-scene-restore child process");
            string childOut = child!.StandardOutput.ReadToEnd();
            string childErr = child.StandardError.ReadToEnd();
            Assert(child.WaitForExit(60_000), "live-save-scene-restore timed out");
            Assert(child.ExitCode == 0,
                $"live-save-scene-restore failed rc={child.ExitCode}\nSTDOUT:\n{childOut}\nSTDERR:\n{childErr}");
            Assert(!childOut.Contains("VUID-", StringComparison.Ordinal) &&
                   !childErr.Contains("VUID-", StringComparison.Ordinal) &&
                   !childOut.Contains("Validation Error", StringComparison.Ordinal) &&
                   !childErr.Contains("Validation Error", StringComparison.Ordinal),
                $"VVL error detected in live-save-scene-restore:\n{childOut}\n{childErr}");
        }
        finally
        {
            try { if (Directory.Exists(saveDir)) Directory.Delete(saveDir, recursive: true); } catch { }
        }
    }

    private static void TestLiveSaveAndSceneRestore(Dictionary<string, string> opts)
    {
        AssetGuid sceneB = AssetGuid.Parse("263b35a6-e487-4380-aa77-5591d9911611");
        EntityGuid entityA = EntityGuid.Parse("05a37f62-c177-43db-a171-5a974592ae42");
        EntityGuid entityB = EntityGuid.Parse("4212ffad-ebb0-48b8-a406-94896199afd0");
        string saveDir = opts["--save-dir"];

        var session2 = new LiveSaveSceneSession2Module(sceneB, entityA, entityB);
        var opts2 = BuildLiveOptions(opts, "Atlantis Live Save+Scene Session 2", 4);
        opts2.SaveDirectory = saveDir;
        using var err = new StringWriter();
        int rc = GameHost.Run(session2, opts2, err);
        Assert(rc == GameHost.ExitOk, $"live save/scene session 2 failed rc={rc}: {err}");
        Assert(session2.VerifiedRestoredSession, "session 2 did not verify cross-session save load + scene switch");
    }

    private sealed class HeadlessSaveSceneModule : IGameModule
    {
        private readonly AssetGuid _sceneA;
        private readonly AssetGuid _sceneB;
        private readonly EntityGuid _crystal;
        private readonly bool _isRestoreSession;

        public List<SceneTransitionInfo> Transitions { get; } = new();
        public bool ObservedCleanResetOnTransition { get; private set; }
        public bool RestoredCrystal { get; private set; }

        public HeadlessSaveSceneModule(AssetGuid sceneA, AssetGuid sceneB, EntityGuid crystal, bool isRestoreSession)
        {
            _sceneA = sceneA;
            _sceneB = sceneB;
            _crystal = crystal;
            _isRestoreSession = isRestoreSession;
        }

        public void OnStart(IGameContext context)
        {
            if (_isRestoreSession)
            {
                SaveLoadResult loaded = context.Saves.Load("slot1");
                Assert(loaded.Status == SaveStatus.Ok && loaded.Data is not null, "expected saved slot1");
                RestoredCrystal = loaded.Data!.HasCollectedEntity(_crystal);
                if (loaded.Data.SceneGuid != context.Scenes.CurrentSceneGuid)
                    context.Scenes.LoadScene(loaded.Data.SceneGuid);
                return;
            }
            context.Components.Set(_crystal, new CrystalPickup { Value = 1, Collected = 1 });
            context.Hud.DrawText(10, 10, "DIRTY HUD", HudColor.White);
            var data = new SaveData(_sceneB, gameVersion: 1) { CheckpointId = "cp1" };
            data.AddCollectedEntity(_crystal);
            Assert(context.Saves.Save("slot1", data) == SaveStatus.Ok, "headless save failed");
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            if (_isRestoreSession) return;
            if (context.TickCount == 1ul) context.Scenes.LoadScene(_sceneB);
            else if (context.TickCount == 3ul) context.Scenes.ReloadCurrentScene();
        }

        public void OnSceneLoaded(IGameContext context, SceneTransitionInfo transition)
        {
            Transitions.Add(transition);
            if (!_isRestoreSession && Transitions.Count == 1)
            {
                ObservedCleanResetOnTransition = context.Components.Count<CrystalPickup>() == 0;
            }
        }

        public void OnShutdown(IGameContext context) { }
    }

    private sealed class LiveSaveSceneSession1Module : IGameModule
    {
        private readonly AssetGuid _sceneA;
        private readonly AssetGuid _sceneB;
        private readonly EntityGuid _entityA;
        private readonly EntityGuid _entityB;
        private int _stage;

        public bool VerifiedCleanRestart { get; private set; }
        public bool VerifiedSceneSwitch { get; private set; }

        public LiveSaveSceneSession1Module(AssetGuid sceneA, AssetGuid sceneB, EntityGuid entityA, EntityGuid entityB)
        {
            _sceneA = sceneA;
            _sceneB = sceneB;
            _entityA = entityA;
            _entityB = entityB;
        }

        public void OnStart(IGameContext context)
        {
            Assert(context.Scenes.CurrentSceneGuid == _sceneA && context.Scenes.SceneGeneration == 0ul,
                "expected initial sceneA gen 0");
            Assert(context.Scenes.HasScene(_sceneA) && context.Scenes.HasScene(_sceneB),
                "expected both scenes in active catalog");
            context.Components.Set(_entityA, new CrystalPickup { Value = 1, Collected = 1 });
            context.World.SetTransform(_entityA, new TransformData(new Vector3(9.5f, 4.0f, -2.0f), Vector3.Zero, Vector3.One));

            var save = new SaveData(_sceneB, gameVersion: 1) { CheckpointId = "bridge_far", PlayTimeSeconds = 12.25 };
            save.AddCollectedEntity(_entityA);
            save.SetInt("crystals", 1);
            Assert(context.Saves.Save("main", save) == SaveStatus.Ok, "failed writing main save slot");
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            if (_stage == 0)
            {
                _stage = 1;
                context.Scenes.ReloadCurrentScene();
            }
            else if (_stage == 2)
            {
                _stage = 3;
                context.Scenes.LoadScene(_sceneB);
            }
            else if (_stage == 4)
            {
                context.RequestExit();
            }
        }

        public void OnSceneLoaded(IGameContext context, SceneTransitionInfo transition)
        {
            if (_stage == 1)
            {
                Assert(transition.Kind == SceneTransitionKind.Reload && transition.CurrentSceneGuid == _sceneA &&
                       transition.Generation == 1ul, $"unexpected reload transition: {transition}");
                Assert(context.Components.Count<CrystalPickup>() == 0, "components must clear on clean restart");
                TransformData tr = context.World.GetTransform(_entityA);
                Assert(Vector3.Distance(tr.Position, new Vector3(-1.3f, 1.0f, 1.3f)) < 1e-3f,
                    $"clean restart must restore authored position, got {tr.Position}");
                VerifiedCleanRestart = true;
                _stage = 2;
            }
            else if (_stage == 3)
            {
                Assert(transition.Kind == SceneTransitionKind.Switch && transition.CurrentSceneGuid == _sceneB &&
                       transition.Generation == 2ul, $"unexpected switch transition: {transition}");
                Assert(!context.World.Exists(_entityA) && context.World.Exists(_entityB),
                    "sceneB entities mismatch after switch");
                VerifiedSceneSwitch = true;
                _stage = 4;
            }
        }

        public void OnShutdown(IGameContext context) { }
    }

    private sealed class LiveSaveSceneSession2Module : IGameModule
    {
        private readonly AssetGuid _expectedSceneB;
        private readonly EntityGuid _collectedEntityA;
        private readonly EntityGuid _entityB;
        private bool _switchedToSavedScene;

        public bool VerifiedRestoredSession { get; private set; }

        public LiveSaveSceneSession2Module(AssetGuid expectedSceneB, EntityGuid collectedEntityA, EntityGuid entityB)
        {
            _expectedSceneB = expectedSceneB;
            _collectedEntityA = collectedEntityA;
            _entityB = entityB;
        }

        public void OnStart(IGameContext context)
        {
            SaveLoadResult loaded = context.Saves.Load("main");
            Assert(loaded.Status == SaveStatus.Ok && loaded.Data is not null, $"expected main save: {loaded.Status}");
            Assert(loaded.Data!.CheckpointId == "bridge_far" && loaded.Data.HasCollectedEntity(_collectedEntityA),
                "restored save payload mismatch");
            Assert(loaded.Data.TryGetInt("crystals", out long crystals) && crystals == 1, "restored crystal count mismatch");
            context.Scenes.LoadScene(loaded.Data.SceneGuid);
        }

        public void OnSceneLoaded(IGameContext context, SceneTransitionInfo transition)
        {
            Assert(transition.Kind == SceneTransitionKind.Switch && transition.CurrentSceneGuid == _expectedSceneB &&
                   context.World.Exists(_entityB), $"unexpected restored scene transition: {transition}");
            _switchedToSavedScene = true;
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            if (_switchedToSavedScene)
            {
                VerifiedRestoredSession = true;
                context.RequestExit();
            }
        }

        public void OnShutdown(IGameContext context) { }
    }

    private static HeadlessWorldView CreateRuinsAdventureWorld()
    {
        var w = new HeadlessWorldView();
        w.SeedEntity(RuinsAdventureLevel.PlayerEntity, TransformData.Identity);
        w.SeedEntity(RuinsAdventureLevel.PlayerVisualEntity, TransformData.Identity);
        w.SeedEntity(RuinsAdventureLevel.PlayerPropEntity, TransformData.Identity);
        w.SeedEntity(RuinsAdventureLevel.GuardianVisualEntity, TransformData.Identity);
        w.SeedEntity(RuinsAdventureLevel.ExitGateEntity, TransformData.Identity);
        w.SeedEntity(RuinsAdventureLevel.CameraEntity, TransformData.Identity, isActiveCamera: true);
        for (int i = 0; i < RuinsAdventureLevel.TotalCrystals; ++i)
            w.SeedEntity(RuinsAdventureLevel.CrystalEntities[i], TransformData.Identity);
        return w;
    }

    private static HeadlessAnimationView CreateRuinsHeroAnimationView()
    {
        const string heroSrc = "21600000-0000-4000-8000-000000000011";
        const string guardianSrc = "21600000-0000-4000-8000-000000000012";
        var anims = new HeadlessAnimationView();
        EntityGuid heroVisual = RuinsAdventureLevel.PlayerEntity;
        anims.RegisterJoints(heroVisual, new[]
        {
            new AnimationJointInfo("Hips", -1),
            new AnimationJointInfo("Spine", 0),
            new AnimationJointInfo("Head", 1),
            new AnimationJointInfo("LeftArm", 1),
            new AnimationJointInfo("RightArm", 1),
            new AnimationJointInfo("RightHand", 4),
            new AnimationJointInfo("LeftFoot", 0),
            new AnimationJointInfo("RightFoot", 0),
        });
        anims.RegisterClip(heroVisual, new AnimationClipInfo("Idle", 1.0f, true, 8u, "clip_99d97d288bd3625c", heroSrc));
        anims.RegisterClip(heroVisual, new AnimationClipInfo("Walk", 0.8f, true, 8u, "clip_2c83071bee896a3d", heroSrc));
        anims.RegisterClip(heroVisual, new AnimationClipInfo("Run", 0.5f, true, 8u, "clip_4b6a9fbff999e881", heroSrc));
        anims.RegisterClip(heroVisual, new AnimationClipInfo("Jump", 0.5f, true, 8u, "clip_f9e80902f3f3ebbe", heroSrc));
        anims.RegisterClip(heroVisual, new AnimationClipInfo("Land", 0.25f, true, 8u, "clip_bdc26d8032855a91", heroSrc));
        anims.RegisterClip(heroVisual, new AnimationClipInfo("Celebrate", 0.5f, true, 8u, "clip_753b94ae842d1b29", heroSrc));

        // Second character with same-named "Walk" (1.6 s vs Hero 0.8 s) proving (SourceGuid, ClipId) isolation (Spec 0315 R2).
        EntityGuid guardianVisual = RuinsAdventureLevel.GuardianVisualEntity;
        anims.RegisterJoints(guardianVisual, new[]
        {
            new AnimationJointInfo("Hips", -1),
            new AnimationJointInfo("Spine", 0),
            new AnimationJointInfo("Head", 1),
            new AnimationJointInfo("LeftArm", 1),
            new AnimationJointInfo("RightArm", 1),
            new AnimationJointInfo("LeftFoot", 0),
            new AnimationJointInfo("RightFoot", 0),
        });
        anims.RegisterClip(guardianVisual, new AnimationClipInfo("Idle", 1.2f, true, 7u, "clip_0a4b1a0f02fb36b1", guardianSrc));
        anims.RegisterClip(guardianVisual, new AnimationClipInfo("Walk", 1.6f, true, 7u, "clip_6b86fa6fe21f10f4", guardianSrc));
        return anims;
    }

    // Parses .scene.txt nodes directly from disk so headless and live share one coordinate source (Spec 0218 R6).
    private static List<SceneManifestEntityEntry> ParseSceneTextEntities(string sceneFilePath)
    {
        var list = new List<SceneManifestEntityEntry>();
        foreach (string rawLine in File.ReadAllLines(sceneFilePath))
        {
            string line = rawLine.Trim();
            if (!line.StartsWith("node:", StringComparison.Ordinal)) continue;
            string[] tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            EntityGuid guid = default;
            Vector3 pos = Vector3.Zero, rot = Vector3.Zero, scl = Vector3.One;
            for (int i = 0; i < tokens.Length; ++i)
            {
                if (tokens[i].StartsWith("guid=", StringComparison.Ordinal))
                    guid = EntityGuid.Parse(tokens[i].Substring(5));
                else if (tokens[i].StartsWith("position=", StringComparison.Ordinal) && i + 2 < tokens.Length)
                    pos = new Vector3(
                        float.Parse(tokens[i].Substring(9), System.Globalization.CultureInfo.InvariantCulture),
                        float.Parse(tokens[i + 1], System.Globalization.CultureInfo.InvariantCulture),
                        float.Parse(tokens[i + 2], System.Globalization.CultureInfo.InvariantCulture));
                else if (tokens[i].StartsWith("rotation=", StringComparison.Ordinal) && i + 2 < tokens.Length)
                    rot = new Vector3(
                        float.Parse(tokens[i].Substring(9), System.Globalization.CultureInfo.InvariantCulture),
                        float.Parse(tokens[i + 1], System.Globalization.CultureInfo.InvariantCulture),
                        float.Parse(tokens[i + 2], System.Globalization.CultureInfo.InvariantCulture));
                else if (tokens[i].StartsWith("scale=", StringComparison.Ordinal) && i + 2 < tokens.Length)
                    scl = new Vector3(
                        float.Parse(tokens[i].Substring(6), System.Globalization.CultureInfo.InvariantCulture),
                        float.Parse(tokens[i + 1], System.Globalization.CultureInfo.InvariantCulture),
                        float.Parse(tokens[i + 2], System.Globalization.CultureInfo.InvariantCulture));
            }
            if (!guid.IsNil) list.Add(new SceneManifestEntityEntry(guid, new TransformData(pos, rot, scl)));
        }
        return list;
    }

    private static (SceneComponentsManifest Manifest, string RootDir, string ManifestPath) StageRuinsAdventureManifest(
        string sampleDir, string targetRootDir, string? levelSidecarOverrideJson = null, string? levelSceneOverridePath = null)
    {
        var binders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry();
        string titleScene = Path.Combine(sampleDir, "assets", "scenes", "title.scene.txt");
        string levelScene = levelSceneOverridePath ?? Path.Combine(sampleDir, "assets", "scenes", "ruins_level.scene.txt");
        string srcSidecar = Path.Combine(sampleDir, "gameplay", "scenes", "21600000-0000-4000-8000-000000000002.components.json");
        string sidecarText = levelSidecarOverrideJson ?? File.ReadAllText(srcSidecar, Encoding.UTF8);

        List<SceneManifestEntityEntry> titleEnts = ParseSceneTextEntities(titleScene);
        List<SceneManifestEntityEntry> levelEnts = ParseSceneTextEntities(levelScene);

        string relSidecar = "gameplay/scenes/21600000-0000-4000-8000-000000000002.components.json";
        string dstSidecar = Path.Combine(targetRootDir, "gameplay", "scenes", "21600000-0000-4000-8000-000000000002.components.json");
        Directory.CreateDirectory(Path.GetDirectoryName(dstSidecar)!);
        byte[] sidecarBytes = Encoding.UTF8.GetBytes(sidecarText);
        File.WriteAllBytes(dstSidecar, sidecarBytes);
        string sidecarHash = SceneComponents.ComputeSha256Hex(sidecarBytes);

        var usedTypes = new[]
        {
            BuiltInComponents.BoxColliderTypeName,
            BuiltInComponents.TriggerBoxTypeName,
            "RuinsAdventure.GameLogic.CheckpointConfig",
        };
        Assert(binders.TryComputeSchemaSignature(usedTypes, out string sig, out _), "failed to compute schema signature");

        var manifest = new SceneComponentsManifest(
            SceneComponentsManifest.SchemaId,
            sig,
            usedTypes,
            new[]
            {
                new SceneComponentsManifestScene(RuinsAdventureLevel.TitleSceneGuid, null, null, titleEnts),
                new SceneComponentsManifestScene(RuinsAdventureLevel.RuinsLevelSceneGuid, relSidecar, sidecarHash, levelEnts),
            });

        string manifestPath = Path.Combine(targetRootDir, "cooked", "scene_components_manifest.json");
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        File.WriteAllText(manifestPath, SceneComponents.WriteManifestJson(manifest), new UTF8Encoding(false));
        return (manifest, targetRootDir, manifestPath);
    }

    private static InputReplay RecordScriptedRuinsRun(
        string sampleDir,
        MemorySaveStore saves,
        Func<RuinsAdventureModule, ulong, InputSnapshot?> decideInput,
        ulong maxTicks = 900)
    {
        const float dt = 1.0f / 60.0f;
        string tmpStage = Path.Combine(Path.GetTempPath(), $"atlantis_ruins_rec_{Environment.ProcessId}_{Guid.NewGuid():N}");
        try
        {
            var (manifest, rootDir, _) = StageRuinsAdventureManifest(sampleDir, tmpStage);
            var binders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry();
            var world = CreateRuinsAdventureWorld();
            var scenes = new ScriptedSceneManager(RuinsAdventureLevel.TitleSceneGuid, RuinsAdventureLevel.RuinsLevelSceneGuid);
            var hud = new HeadlessHudView();
            var audio = new HeadlessAudioView();
            var comps = new ComponentStore();
            var input = new ScriptedInputState();
            var actions = RuinsAdventureModule.CreateDefaultInputActions().CreateEvaluator(input);
            var ctx = new ScriptedHeadlessContext(world, new HeadlessAnimationView(), hud, audio, scenes, saves, input, actions, comps, dt);
            var mod = new RuinsAdventureModule();
            var writer = new InputReplayWriter(RuinsAdventureLevel.TitleSceneGuid, dt);

            mod.OnStart(ctx);
            FlushScriptedTransitions(mod, ctx, world, scenes, hud, comps, manifest, rootDir, binders);
            try
            {
                for (ulong tick = 0; tick < maxTicks && !ctx.ExitRequested; ++tick)
                {
                    InputSnapshot? next = decideInput(mod, tick);
                    if (!next.HasValue) break;
                    InputSnapshot snap = next.Value;
                    writer.RecordTick(tick, in snap);
                    input.Update(in snap);
                    mod.OnFixedTick(ctx, dt);
                    ctx.TickCount = tick + 1;
                    if (ctx.ExitRequested) break;
                    FlushScriptedTransitions(mod, ctx, world, scenes, hud, comps, manifest, rootDir, binders);
                    if (ctx.ExitRequested) break;
                    ((IGameModule)mod).OnUpdate(ctx, dt);
                    if (ctx.ExitRequested) break;
                    FlushScriptedTransitions(mod, ctx, world, scenes, hud, comps, manifest, rootDir, binders);
                }
            }
            finally
            {
                mod.OnShutdown(ctx);
            }
            return writer.Build();
        }
        finally
        {
            try { Directory.Delete(tmpStage, recursive: true); } catch { }
        }
    }

    private static void FlushScriptedTransitions(
        IGameModule mod, ScriptedHeadlessContext ctx, IWorldView world, ScriptedSceneManager scenes, HeadlessHudView hud,
        ComponentStore comps, SceneComponentsManifest manifest, string rootDir, SceneComponentBinderRegistry binders)
    {
        while (!ctx.ExitRequested && scenes.TryApplyPending(out SceneTransitionInfo info))
        {
            PreparedSceneComponents prep = SceneComponents.PrepareFromManifest(manifest, rootDir, info.CurrentSceneGuid, binders);
            Assert(prep.IsOk, "scripted prepare failed");
            if (manifest.TryGetScene(info.CurrentSceneGuid, out SceneComponentsManifestScene entry))
            {
                foreach (SceneManifestEntityEntry e in entry.Entities) world.SetTransform(e.Guid, e.InitialTransform);
            }
            prep.CommitTo(comps);
            hud.Clear();
            mod.OnSceneLoaded(ctx, info);
        }
    }

    private sealed class ScriptedInputState : IInputState
    {
        private InputSnapshot _snap = InputSnapshot.Empty;
        public void Update(in InputSnapshot snap) => _snap = snap;
        public bool IsKeyDown(KeyCode key) => _snap.IsKeyDown(key);
        public bool WasKeyPressed(KeyCode key) => _snap.WasKeyPressed(key);
        public bool WasKeyReleased(KeyCode key) => _snap.WasKeyReleased(key);
        public Vector2 PointerPosition => _snap.PointerPosition;
        public Vector2 PointerDelta => _snap.PointerDelta;
        public Vector2 WheelDelta => _snap.WheelDelta;
        public bool IsPointerDown(PointerButton button) => _snap.IsPointerDown(button);
        public bool IsWindowFocused => _snap.WindowFocused;
    }

    private sealed class ScriptedSceneManager : ISceneManager
    {
        private readonly HashSet<AssetGuid> _known;
        private AssetGuid? _pending;
        private SceneTransitionKind _pendingKind;
        public ScriptedSceneManager(AssetGuid initial, params AssetGuid[] extra)
        {
            CurrentSceneGuid = initial;
            _known = new HashSet<AssetGuid>(extra) { initial };
        }
        public AssetGuid CurrentSceneGuid { get; private set; }
        public ulong SceneGeneration { get; private set; }
        public bool HasPendingTransition => _pending.HasValue;
        public bool HasScene(AssetGuid sceneGuid) => _known.Contains(sceneGuid);
        public void LoadScene(AssetGuid sceneGuid)
        {
            Assert(_known.Contains(sceneGuid), $"unknown scene {sceneGuid}");
            _pending = sceneGuid;
            _pendingKind = sceneGuid == CurrentSceneGuid ? SceneTransitionKind.Reload : SceneTransitionKind.Switch;
        }
        public void ReloadCurrentScene()
        {
            _pending = CurrentSceneGuid;
            _pendingKind = SceneTransitionKind.Reload;
        }
        public bool TryApplyPending(out SceneTransitionInfo info)
        {
            if (!_pending.HasValue) { info = default; return false; }
            AssetGuid prev = CurrentSceneGuid;
            CurrentSceneGuid = _pending.Value;
            SceneGeneration++;
            info = new SceneTransitionInfo(prev, CurrentSceneGuid, SceneGeneration, _pendingKind);
            _pending = null;
            return true;
        }
    }

    private static InputSnapshot DriveRightWithGapJumps(RuinsAdventureModule mod, bool allowFirstGapFall, ref bool prevD, ref bool prevSpace)
    {
        float x = mod.PlayerPosition.X;
        bool nearGap1 = !allowFirstGapFall && x >= -0.55f && x <= 0.15f;
        bool nearGap2 = x >= 13.65f && x <= 14.35f;
        bool nearGap3 = x >= 27.85f && x <= 28.55f;
        bool wantSpace = nearGap1 || nearGap2 || nearGap3;

        var down = wantSpace ? new[] { KeyCode.D, KeyCode.Space } : new[] { KeyCode.D };
        var pressed = new List<KeyCode>(2);
        var released = new List<KeyCode>(2);
        if (!prevD) pressed.Add(KeyCode.D);
        if (wantSpace && !prevSpace) pressed.Add(KeyCode.Space);
        if (!wantSpace && prevSpace) released.Add(KeyCode.Space);
        prevD = true;
        prevSpace = wantSpace;
        return InputSnapshot.WithKeys(down, pressed.ToArray(), released.ToArray());
    }

    // Generates and saves the three deterministic Ruins Adventure replays (Spec 0216 R2).
    private static void GenerateRuinsAdventureReplays(Dictionary<string, string> opts)
    {
        string sampleDir = opts["--sample-dir"];
        string replayDir = Path.Combine(sampleDir, "replays");
        Directory.CreateDirectory(replayDir);

        // 1. full_clear: Title -> Start -> deliberate fall + retry -> 10/10 crystals -> Victory -> Play Again (0/10).
        {
            bool prevD = false, prevSpace = false;
            int victoryWait = 0, postRestartTicks = 0;
            InputReplay fullClear = RecordScriptedRuinsRun(sampleDir, new MemorySaveStore(), (mod, tick) =>
            {
                if (mod.Screen == AdventureScreen.Title)
                {
                    prevD = false; prevSpace = false;
                    return tick == 1
                        ? InputSnapshot.WithKeys(new[] { KeyCode.Enter }, pressed: new[] { KeyCode.Enter })
                        : InputSnapshot.Empty;
                }
                if (mod.Screen == AdventureScreen.Victory)
                {
                    prevD = false; prevSpace = false;
                    victoryWait++;
                    return victoryWait == 3
                        ? InputSnapshot.WithKeys(new[] { KeyCode.Enter }, pressed: new[] { KeyCode.Enter })
                        : InputSnapshot.Empty;
                }
                if (mod.CleanRestartsCount >= 1)
                {
                    if (++postRestartTicks > 3) return null;
                    return InputSnapshot.Empty;
                }
                return DriveRightWithGapJumps(mod, allowFirstGapFall: mod.RetryCount == 0, ref prevD, ref prevSpace);
            });
            fullClear.Save(Path.Combine(replayDir, "full_clear.atlantis-replay.jsonl"));
        }

        // 2. save_quit & 3. continue sharing one MemorySaveStore.
        var sharedSaves = new MemorySaveStore();
        {
            bool prevD = false, prevSpace = false;
            int pauseStep = 0, postTitleTicks = 0;
            bool openedPause = false;
            InputReplay saveQuit = RecordScriptedRuinsRun(sampleDir, sharedSaves, (mod, tick) =>
            {
                if (mod.Screen == AdventureScreen.Title)
                {
                    if (openedPause) return ++postTitleTicks <= 2 ? InputSnapshot.Empty : (InputSnapshot?)null;
                    return tick == 1
                        ? InputSnapshot.WithKeys(new[] { KeyCode.Enter }, pressed: new[] { KeyCode.Enter })
                        : InputSnapshot.Empty;
                }
                if (mod.Screen == AdventureScreen.Paused)
                {
                    pauseStep++;
                    if (pauseStep is 2 or 4)
                        return InputSnapshot.WithKeys(new[] { KeyCode.DownArrow }, pressed: new[] { KeyCode.DownArrow });
                    if (pauseStep == 6)
                        return InputSnapshot.WithKeys(new[] { KeyCode.Enter }, pressed: new[] { KeyCode.Enter });
                    return InputSnapshot.Empty;
                }
                if (mod.CrystalsCollected >= 4 && mod.CheckpointId == "checkpoint_b")
                {
                    openedPause = true;
                    prevD = false; prevSpace = false;
                    return InputSnapshot.WithKeys(new[] { KeyCode.Escape }, pressed: new[] { KeyCode.Escape });
                }
                return DriveRightWithGapJumps(mod, allowFirstGapFall: false, ref prevD, ref prevSpace);
            });
            saveQuit.Save(Path.Combine(replayDir, "save_quit.atlantis-replay.jsonl"));
        }
        {
            bool prevD = false, prevSpace = false;
            int postVictoryTicks = 0;
            InputReplay cont = RecordScriptedRuinsRun(sampleDir, sharedSaves, (mod, tick) =>
            {
                if (mod.Screen == AdventureScreen.Title)
                {
                    if (tick == 1) return InputSnapshot.WithKeys(new[] { KeyCode.DownArrow }, pressed: new[] { KeyCode.DownArrow });
                    if (tick == 3) return InputSnapshot.WithKeys(new[] { KeyCode.Enter }, pressed: new[] { KeyCode.Enter });
                    return InputSnapshot.Empty;
                }
                if (mod.Screen == AdventureScreen.Victory)
                {
                    return ++postVictoryTicks <= 2 ? InputSnapshot.Empty : (InputSnapshot?)null;
                }
                return DriveRightWithGapJumps(mod, allowFirstGapFall: false, ref prevD, ref prevSpace);
            });
            cont.Save(Path.Combine(replayDir, "continue.atlantis-replay.jsonl"));
        }

        // 4. checkpoint_b_fall: reach Checkpoint B, intentionally walk off gap 2 into hazard, respawn at B (Spec 0218 R6 / T12).
        {
            bool prevD = false, prevSpace = false;
            int postRespawnTicks = 0;
            InputReplay bFall = RecordScriptedRuinsRun(sampleDir, new MemorySaveStore(), (mod, tick) =>
            {
                if (mod.Screen == AdventureScreen.Title)
                {
                    prevD = false; prevSpace = false;
                    return tick == 1
                        ? InputSnapshot.WithKeys(new[] { KeyCode.Enter }, pressed: new[] { KeyCode.Enter })
                        : InputSnapshot.Empty;
                }
                if (mod.RetryCount >= 1)
                {
                    if (++postRespawnTicks > 2) return null;
                    return InputSnapshot.Empty;
                }
                // Jump gap 1 cleanly; after reaching checkpoint_b, walk right off gap 2 without jumping so Hazard fires.
                float x = mod.PlayerPosition.X;
                bool wantSpace = x >= -0.55f && x <= 0.15f;
                var down = wantSpace ? new[] { KeyCode.D, KeyCode.Space } : new[] { KeyCode.D };
                var pressed = new List<KeyCode>(2);
                var released = new List<KeyCode>(2);
                if (!prevD) pressed.Add(KeyCode.D);
                if (wantSpace && !prevSpace) pressed.Add(KeyCode.Space);
                if (!wantSpace && prevSpace) released.Add(KeyCode.Space);
                prevD = true;
                prevSpace = wantSpace;
                return InputSnapshot.WithKeys(down, pressed.ToArray(), released.ToArray());
            });
            bFall.Save(Path.Combine(replayDir, "checkpoint_b_fall.atlantis-replay.jsonl"));
        }
        Console.WriteLine($"Generated Ruins Adventure replays in {replayDir}");
    }

    private static void TestRuinsAdventureHeadless(Dictionary<string, string> opts)
    {
        string sampleDir = opts["--sample-dir"];
        string replayDir = Path.Combine(sampleDir, "replays");
        InputReplay fullClear = InputReplay.Load(Path.Combine(replayDir, "full_clear.atlantis-replay.jsonl"));
        InputReplay saveQuit = InputReplay.Load(Path.Combine(replayDir, "save_quit.atlantis-replay.jsonl"));
        InputReplay cont = InputReplay.Load(Path.Combine(replayDir, "continue.atlantis-replay.jsonl"));
        InputReplay bFall = InputReplay.Load(Path.Combine(replayDir, "checkpoint_b_fall.atlantis-replay.jsonl"));
        InputActionMap actions = RuinsAdventureModule.CreateDefaultInputActions();
        var binders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry();

        string tmpStage = Path.Combine(Path.GetTempPath(), $"atlantis_ruins_adv_h_{Environment.ProcessId}_{Guid.NewGuid():N}");
        try
        {
            var (manifest, rootDir, _) = StageRuinsAdventureManifest(sampleDir, tmpStage);

            // 1. Run full_clear twice to prove bit-identical determinism (fall+retry -> 10/10 -> Victory -> Play Again reset).
            var modA = new RuinsAdventureModule();
            var modB = new RuinsAdventureModule();
            var worldA = CreateRuinsAdventureWorld();
            var worldB = CreateRuinsAdventureWorld();
            var scenesA = new HeadlessSceneManager(RuinsAdventureLevel.TitleSceneGuid, new[] { RuinsAdventureLevel.RuinsLevelSceneGuid });
            var scenesB = new HeadlessSceneManager(RuinsAdventureLevel.TitleSceneGuid, new[] { RuinsAdventureLevel.RuinsLevelSceneGuid });
            var hudA = new HeadlessHudView();
            ulong ticksA = ReplayRunner.RunHeadless(modA, worldA, fullClear, actions, hud: hudA, scenes: scenesA, saves: new MemorySaveStore(),
                componentsManifest: manifest, componentsRootDirectory: rootDir, componentBinders: binders);
            ulong ticksB = ReplayRunner.RunHeadless(modB, worldB, fullClear, actions, scenes: scenesB, saves: new MemorySaveStore(),
                componentsManifest: manifest, componentsRootDirectory: rootDir, componentBinders: binders);

            Assert(ticksA == fullClear.TickCount && ticksB == fullClear.TickCount, $"full_clear tick mismatch: {ticksA}/{ticksB}");
            Assert(modA.VictoriesCount == 1, $"expected 1 victory before Play Again, got {modA.VictoriesCount}");
            Assert(modA.CleanRestartsCount == 1, $"expected 1 clean restart, got {modA.CleanRestartsCount}");
            Assert(modA.Screen == AdventureScreen.Playing && modA.CrystalsCollected == 0 && modA.RetryCount == 0 &&
                   modA.CheckpointId == "checkpoint_a" && !modA.HasSaveSlot,
                $"expected clean 0/10 restart state, got screen={modA.Screen} crystals={modA.CrystalsCollected} retries={modA.RetryCount} cp={modA.CheckpointId}");
            Assert(modA.PlayerPosition == modB.PlayerPosition &&
                   worldA.GetTransform(RuinsAdventureLevel.PlayerEntity) == worldB.GetTransform(RuinsAdventureLevel.PlayerEntity),
                "headless full_clear runs must be bit-identical");
            // Spec 0219 R5: Play Again reactivates all 10 crystals at Y = 0.85 (never -1000).
            for (int i = 0; i < RuinsAdventureLevel.TotalCrystals; ++i)
            {
                EntityGuid c = RuinsAdventureLevel.CrystalEntities[i];
                Assert(worldA.IsActive(c), $"expected crystal {i} active after Play Again");
                Assert(MathF.Abs(worldA.GetTransform(c).Position.Y - RuinsAdventureLevel.CrystalY) < 1e-4f,
                    $"expected crystal {i} Y={RuinsAdventureLevel.CrystalY}, got {worldA.GetTransform(c).Position.Y}");
            }

            // 2. Run save_quit -> continue sharing one MemorySaveStore.
            var sharedSaves = new MemorySaveStore();
            var modSave = new RuinsAdventureModule();
            var scenesSave = new HeadlessSceneManager(RuinsAdventureLevel.TitleSceneGuid, new[] { RuinsAdventureLevel.RuinsLevelSceneGuid });
            ReplayRunner.RunHeadless(modSave, CreateRuinsAdventureWorld(), saveQuit, actions, scenes: scenesSave, saves: sharedSaves,
                componentsManifest: manifest, componentsRootDirectory: rootDir, componentBinders: binders);
            Assert(modSave.Screen == AdventureScreen.Title && modSave.HasSaveSlot && sharedSaves.Exists(RuinsAdventureLevel.SaveSlotName),
                $"save_quit must return to Title with saved slot, got screen={modSave.Screen}");
            SaveLoadResult saved = sharedSaves.Load(RuinsAdventureLevel.SaveSlotName);
            Assert(saved.Status == SaveStatus.Ok && saved.Data!.CollectedEntities.Count == 4 && saved.Data.CheckpointId == "checkpoint_b",
                $"expected 4 crystals & checkpoint_b in save, got {saved.Status} count={saved.Data?.CollectedEntities.Count} cp={saved.Data?.CheckpointId}");

            var modCont = new RuinsAdventureModule();
            var worldCont = CreateRuinsAdventureWorld();
            var scenesCont = new HeadlessSceneManager(RuinsAdventureLevel.TitleSceneGuid, new[] { RuinsAdventureLevel.RuinsLevelSceneGuid });
            ReplayRunner.RunHeadless(modCont, worldCont, cont, actions, scenes: scenesCont, saves: sharedSaves,
                componentsManifest: manifest, componentsRootDirectory: rootDir, componentBinders: binders);
            Assert(modCont.RestoredFromSaveCount == 1, $"expected RestoredFromSaveCount=1, got {modCont.RestoredFromSaveCount}");
            Assert(modCont.CrystalsCollected == 10 && modCont.VictoriesCount == 1 && modCont.Screen == AdventureScreen.Victory,
                $"continue must restore 4 crystals and clear to Victory, got crystals={modCont.CrystalsCollected} screen={modCont.Screen}");
            // Spec 0219 R5: collected crystals are deactivated via SetActive(false) while staying at Y = 0.85.
            for (int i = 0; i < RuinsAdventureLevel.TotalCrystals; ++i)
            {
                EntityGuid c = RuinsAdventureLevel.CrystalEntities[i];
                Assert(!worldCont.IsActive(c), $"expected collected crystal {i} inactive at Victory");
                Assert(MathF.Abs(worldCont.GetTransform(c).Position.Y - RuinsAdventureLevel.CrystalY) < 1e-4f,
                    $"expected collected crystal {i} Y={RuinsAdventureLevel.CrystalY}, got {worldCont.GetTransform(c).Position.Y}");
            }

            // 3. T12 data-only offset experiment: shift Checkpoint B RespawnOffset.Y by +0.25 without changing GameLogic.
            var modBaseFall = new RuinsAdventureModule();
            var scenesBaseFall = new HeadlessSceneManager(RuinsAdventureLevel.TitleSceneGuid, new[] { RuinsAdventureLevel.RuinsLevelSceneGuid });
            ReplayRunner.RunHeadless(modBaseFall, CreateRuinsAdventureWorld(), bFall, actions, scenes: scenesBaseFall, saves: new MemorySaveStore(),
                componentsManifest: manifest, componentsRootDirectory: rootDir, componentBinders: binders);
            Assert(modBaseFall.CheckpointId == "checkpoint_b" && modBaseFall.RetryCount == 1,
                $"expected checkpoint_b fall retry, got cp={modBaseFall.CheckpointId} retries={modBaseFall.RetryCount}");
            Assert(MathF.Abs(modBaseFall.LastRespawnTarget.Y - 0.0f) < 1e-4f,
                $"baseline B respawn Y mismatch: {modBaseFall.LastRespawnTarget}");

            string srcSidecar = File.ReadAllText(Path.Combine(sampleDir, "gameplay", "scenes", "21600000-0000-4000-8000-000000000002.components.json"), Encoding.UTF8);
            int idxB = srcSidecar.IndexOf("21600000-0000-4000-8000-000000000106", StringComparison.Ordinal);
            Assert(idxB > 0, "Checkpoint B GUID not found in sidecar");
            string modSidecar = srcSidecar.Substring(0, idxB) + srcSidecar.Substring(idxB).Replace("[0, -0.05, 0]", "[0, 0.2, 0]");
            string tmpOffset = Path.Combine(tmpStage, "offset");
            var (offsetManifest, offsetRoot, _) = StageRuinsAdventureManifest(sampleDir, tmpOffset, modSidecar);

            var modOffsetFall = new RuinsAdventureModule();
            var scenesOffsetFall = new HeadlessSceneManager(RuinsAdventureLevel.TitleSceneGuid, new[] { RuinsAdventureLevel.RuinsLevelSceneGuid });
            var offsetComps = new ComponentStore();
            ReplayRunner.RunHeadless(modOffsetFall, CreateRuinsAdventureWorld(), bFall, actions, components: offsetComps, scenes: scenesOffsetFall, saves: new MemorySaveStore(),
                componentsManifest: offsetManifest, componentsRootDirectory: offsetRoot, componentBinders: binders);
            Assert(MathF.Abs(modOffsetFall.LastRespawnTarget.Y - 0.25f) < 1e-4f,
                $"offset B respawn Y expected 0.25, got {modOffsetFall.LastRespawnTarget}");
            Assert(offsetComps.TryGet(RuinsAdventureLevel.CheckpointAEntity, out CheckpointConfig cpA) &&
                   MathF.Abs(cpA.RespawnOffset.Y - (-0.05f)) < 1e-4f,
                $"Checkpoint A must remain unchanged, got {cpA.RespawnOffset}");

            // 3b. Spec 0221 R4 data-only platform elevation: raise CrystalPlaza Y by +0.5 in .scene.txt ONLY (unchanged GameLogic & sidecar).
            InputReplay jumpReplay = BuildPlatformJumpReplay();
            var modFlat = new RuinsAdventureModule();
            var scenesFlat = new HeadlessSceneManager(RuinsAdventureLevel.RuinsLevelSceneGuid, new[] { RuinsAdventureLevel.TitleSceneGuid });
            ReplayRunner.RunHeadless(modFlat, CreateRuinsAdventureWorld(), jumpReplay, actions, scenes: scenesFlat, saves: new MemorySaveStore(),
                componentsManifest: manifest, componentsRootDirectory: rootDir, componentBinders: binders);
            Assert(modFlat.PlayerPosition.X > 2.5f && modFlat.PlayerPosition.X < 13.5f && MathF.Abs(modFlat.PlayerPosition.Y - 0.0f) < 1e-4f,
                $"baseline platform jump expected X in (2.5,13.5) and Y=0.0, got {modFlat.PlayerPosition}");

            string baseLevelTxt = File.ReadAllText(Path.Combine(sampleDir, "assets", "scenes", "ruins_level.scene.txt"), Encoding.UTF8);
            const string plazaOld = "guid=21600000-0000-4000-8000-000000000102 parent=none position=8.2 -0.25 0.0";
            const string plazaNew = "guid=21600000-0000-4000-8000-000000000102 parent=none position=8.2 0.25 0.0";
            Assert(baseLevelTxt.Contains(plazaOld, StringComparison.Ordinal), "CrystalPlaza line not found in ruins_level.scene.txt");
            string raisedDir = Path.Combine(tmpStage, "raised_platform");
            Directory.CreateDirectory(raisedDir);
            string raisedScenePath = Path.Combine(raisedDir, "ruins_level.scene.txt");
            File.WriteAllText(raisedScenePath, baseLevelTxt.Replace(plazaOld, plazaNew), new UTF8Encoding(false));
            var (raisedManifest, raisedRoot, _) = StageRuinsAdventureManifest(sampleDir, raisedDir, levelSceneOverridePath: raisedScenePath);

            var modRaised = new RuinsAdventureModule();
            var scenesRaised = new HeadlessSceneManager(RuinsAdventureLevel.RuinsLevelSceneGuid, new[] { RuinsAdventureLevel.TitleSceneGuid });
            ReplayRunner.RunHeadless(modRaised, CreateRuinsAdventureWorld(), jumpReplay, actions, scenes: scenesRaised, saves: new MemorySaveStore(),
                componentsManifest: raisedManifest, componentsRootDirectory: raisedRoot, componentBinders: binders);
            Assert(modRaised.PlayerPosition.X > 2.5f && modRaised.PlayerPosition.X < 13.5f && MathF.Abs(modRaised.PlayerPosition.Y - 0.5f) < 1e-4f,
                $"raised platform jump expected X in (2.5,13.5) and Y=0.5, got {modRaised.PlayerPosition}");

            // 4. Zero-P/Invoke & zero-pointer IL audit on RuinsAdventure GameLogic types (including CheckpointConfig).
            foreach (Type t in new[] { typeof(RuinsAdventureModule), typeof(RuinsAdventureLevel), typeof(AdventureProgress), typeof(AdventureCrystal), typeof(AdventureCheckpoint), typeof(CheckpointConfig) })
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

            // 5. Spec 0289 R5 (T01) + Spec 0315 R1-R3: real RuinsAdventureModule standalone animation package replay,
            //    held prop socket sync, dual-character Walk isolation, and gameplay-layer footstep -> VFX determinism.
            string animPkgDir = Path.Combine(sampleDir, "assets", "animations");
            Assert(File.Exists(Path.Combine(animPkgDir, "anim_package.manifest.json")), "RuinsAdventure animation manifest missing");
            string animVfxPkgDir = Path.Combine(tmpStage, "anim_vfx_pkg");
            StageRuinsAdventureVfxPackage(sampleDir, animVfxPkgDir, opts.TryGetValue("--vfx-cli", out string? animVfxCli) ? animVfxCli : null);
            {
                var animFullView = CreateRuinsHeroAnimationView();
                var vfxFullView = new HeadlessVfxView();
                var modAnimFull = new RuinsAdventureModule(animationPackageDirectory: animPkgDir, vfxPackageDirectory: animVfxPkgDir);
                var scenesAnimFull = new HeadlessSceneManager(RuinsAdventureLevel.TitleSceneGuid, new[] { RuinsAdventureLevel.RuinsLevelSceneGuid });
                ReplayRunner.RunHeadless(modAnimFull, CreateRuinsAdventureWorld(), fullClear, actions,
                    animations: animFullView, scenes: scenesAnimFull, saves: new MemorySaveStore(),
                    componentsManifest: manifest, componentsRootDirectory: rootDir, componentBinders: binders, vfx: vfxFullView);
                Assert(modAnimFull.HeroAnimationPackageLoaded && modAnimFull.GuardianAnimationPackageLoaded,
                    "RuinsAdventureModule must load both Hero and Guardian animation bindings");
                Assert(modAnimFull.HeroPropAttachCount >= 1 && !modAnimFull.HeroPropAttached,
                    "PlayerPropEntity must attach to Hero RightHandSocket during gameplay and detach cleanly on shutdown");
                Assert(modAnimFull.FootstepVfxLoaded, "RuinsAdventureModule must load footstep VFX program via VfxPackageLoader");
                Assert(modAnimFull.HeroOverlayTriggeredCount == 1, $"expected gate-open Celebrate overlay count=1, got {modAnimFull.HeroOverlayTriggeredCount}");
                Assert(modAnimFull.TotalFootstepEventCount > 0 && modAnimFull.TotalFootstepVfxTriggeredCount == modAnimFull.TotalFootstepEventCount &&
                       vfxFullView.Plays.Count >= modAnimFull.TotalFootstepVfxTriggeredCount + 15,
                    $"footstep events must dispatch 1:1 to VFX PlayOneShot alongside gameplay VFX, got events={modAnimFull.TotalFootstepEventCount} vfx={modAnimFull.TotalFootstepVfxTriggeredCount} recorded={vfxFullView.Plays.Count}");
                Assert(modAnimFull.ActiveGuardianAnimationState == "Patrol",
                    $"Guardian must stay in Patrol (1.6 s Walk), got '{modAnimFull.ActiveGuardianAnimationState}'");
                Assert(modAnimFull.PlayerPosition == modA.PlayerPosition, "visual animation package must not perturb gameplay physics determinism");
                Assert(animFullView.TryGetSocketDesc(RuinsAdventureLevel.PlayerEntity, "RightHandSocket", out AnimationSocketDesc sock) && sock.JointIndex == 5u,
                    "RightHandSocket must resolve by bone name onto 8-bone PlayerEntity rig root (RightHand=5)");
                Assert(animFullView.TryGetBoneMask(1u, out float[]? mask) && mask is { Length: 8 } &&
                       mask[0] == 0.0f && mask[1] == 1.0f && mask[5] == 1.0f && mask[6] == 0.0f && mask[7] == 0.0f,
                    "UpperBody bone mask must select Spine subtree while zeroing Hips/LeftFoot/RightFoot");

                // Determinism check: second identical full_clear produces exact same footstep VFX count & seeds.
                var vfxFullViewB = new HeadlessVfxView();
                var modAnimFullB = new RuinsAdventureModule(animationPackageDirectory: animPkgDir, vfxPackageDirectory: animVfxPkgDir);
                var scenesAnimFullB = new HeadlessSceneManager(RuinsAdventureLevel.TitleSceneGuid, new[] { RuinsAdventureLevel.RuinsLevelSceneGuid });
                ReplayRunner.RunHeadless(modAnimFullB, CreateRuinsAdventureWorld(), fullClear, actions,
                    animations: CreateRuinsHeroAnimationView(), scenes: scenesAnimFullB, saves: new MemorySaveStore(),
                    componentsManifest: manifest, componentsRootDirectory: rootDir, componentBinders: binders, vfx: vfxFullViewB);
                Assert(modAnimFullB.TotalFootstepVfxTriggeredCount == modAnimFull.TotalFootstepVfxTriggeredCount &&
                       vfxFullViewB.Plays.Count == vfxFullView.Plays.Count,
                    "footstep VFX dispatch must be deterministic across repeated replays");
                for (int i = 0; i < vfxFullView.Plays.Count; ++i)
                {
                    Assert(vfxFullView.Plays[i].Seed == vfxFullViewB.Plays[i].Seed &&
                           vfxFullView.Plays[i].Position == vfxFullViewB.Plays[i].Position,
                        $"footstep VFX play #{i} diverged between deterministic runs");
                }

                // Dual-character Walk clip duration isolation: Hero Walk = 0.8 s vs Guardian Walk = 1.6 s.
                Assert(animFullView.GetClipInfo(RuinsAdventureLevel.PlayerEntity, 1u).DurationSeconds == 0.8f &&
                       animFullView.GetClipInfo(RuinsAdventureLevel.GuardianVisualEntity, 1u).DurationSeconds == 1.6f,
                    "Hero Walk (0.8s) and Guardian Walk (1.6s) must stay isolated by (SourceGuid, ClipId)");

                var animSaves = new MemorySaveStore();
                var vfxSaveView = new HeadlessVfxView();
                var modAnimSave = new RuinsAdventureModule(animationPackageDirectory: animPkgDir, vfxPackageDirectory: animVfxPkgDir);
                var scenesAnimSave = new HeadlessSceneManager(RuinsAdventureLevel.TitleSceneGuid, new[] { RuinsAdventureLevel.RuinsLevelSceneGuid });
                ReplayRunner.RunHeadless(modAnimSave, CreateRuinsAdventureWorld(), saveQuit, actions,
                    animations: CreateRuinsHeroAnimationView(), scenes: scenesAnimSave, saves: animSaves,
                    componentsManifest: manifest, componentsRootDirectory: rootDir, componentBinders: binders, vfx: vfxSaveView);
                Assert(modAnimSave.HeroAnimationVisitedStates.Contains("Idle") &&
                       modAnimSave.HeroAnimationVisitedStates.Contains("Move") &&
                       modAnimSave.HeroAnimationVisitedStates.Contains("Jump") &&
                       modAnimSave.HeroAnimationVisitedStates.Contains("Land"),
                    $"save_quit replay must visit Idle/Move/Jump/Land, got [{string.Join(", ", modAnimSave.HeroAnimationVisitedStates)}]");
                Assert(modAnimSave.FootstepVfxTriggeredCount > 0, "save_quit replay must emit footstep VFX bursts");
                var saveTickSet = new HashSet<ulong>();
                foreach ((ulong tick, int _) in modAnimSave.FootstepEventLog)
                    Assert(saveTickSet.Add(tick), $"duplicate footstep event on same tick {tick} during save_quit");

                var worldAnimCont = CreateRuinsAdventureWorld();
                var vfxContView = new HeadlessVfxView();
                var modAnimCont = new RuinsAdventureModule(animationPackageDirectory: animPkgDir, vfxPackageDirectory: animVfxPkgDir);
                var scenesAnimCont = new HeadlessSceneManager(RuinsAdventureLevel.TitleSceneGuid, new[] { RuinsAdventureLevel.RuinsLevelSceneGuid });
                ReplayRunner.RunHeadless(modAnimCont, worldAnimCont, cont, actions,
                    animations: CreateRuinsHeroAnimationView(), scenes: scenesAnimCont, saves: animSaves,
                    componentsManifest: manifest, componentsRootDirectory: rootDir, componentBinders: binders, vfx: vfxContView);
                Assert(modAnimCont.RestoredFromSaveCount == 1 && modAnimCont.Screen == AdventureScreen.Victory &&
                       modAnimCont.HeroOverlayTriggeredCount == 1,
                    $"continue replay must restore cleanly and trigger gate-open overlay once, got restore={modAnimCont.RestoredFromSaveCount} ov={modAnimCont.HeroOverlayTriggeredCount}");
                Assert(modAnimCont.HeroPropAttachCount >= 1 && !modAnimCont.HeroPropAttached && modAnimCont.FootstepVfxTriggeredCount > 0,
                    "continue replay must re-attach held prop, emit footstep VFX after save restore, and detach cleanly on shutdown");
                var contTickSet = new HashSet<ulong>();
                foreach ((ulong tick, int _) in modAnimCont.FootstepEventLog)
                {
                    Assert(tick > 0UL, "save restore must not emit spurious footstep on tick 0");
                    Assert(contTickSet.Add(tick), $"duplicate footstep event on same tick {tick} after save restore");
                }
                Assert(modAnimCont.HeroAnimationVisitedStates.Contains("Idle") &&
                       modAnimCont.HeroAnimationVisitedStates.Contains("Move") &&
                       modAnimCont.HeroAnimationVisitedStates.Contains("Jump") &&
                       modAnimCont.HeroAnimationVisitedStates.Contains("Land"),
                    $"continue replay must visit Idle/Move/Jump/Land after save restore, got [{string.Join(", ", modAnimCont.HeroAnimationVisitedStates)}]");
                Assert(worldAnimCont.GetTransform(RuinsAdventureLevel.ExitGateEntity).Position.Y > RuinsAdventureLevel.GateClosedY,
                    "ExitGateEntity single-writer transform must open cleanly alongside PlayerVisualEntity animation");
            }

            // 6. Spec 0312 R3-R4: RuinsAdventureModule runtime VfxPackageLoader replay parity (full_clear + checkpoint_b_fall).
            string vfxPkgStage = Path.Combine(tmpStage, "vfx_pkg");
            StageRuinsAdventureVfxPackage(sampleDir, vfxPkgStage, opts.TryGetValue("--vfx-cli", out string? vfxCliPath) ? vfxCliPath : null);
            {
                var vfxFullView = new HeadlessVfxView();
                var modVfxFull = new RuinsAdventureModule(vfxPackageDirectory: vfxPkgStage);
                var scenesVfxFull = new HeadlessSceneManager(RuinsAdventureLevel.TitleSceneGuid, new[] { RuinsAdventureLevel.RuinsLevelSceneGuid });
                ulong vfxTicks = ReplayRunner.RunHeadless(modVfxFull, CreateRuinsAdventureWorld(), fullClear, actions,
                    scenes: scenesVfxFull, saves: new MemorySaveStore(),
                    componentsManifest: manifest, componentsRootDirectory: rootDir, componentBinders: binders,
                    vfx: vfxFullView);
                Assert(vfxTicks == fullClear.TickCount, $"VFX full_clear tick mismatch: {vfxTicks}/{fullClear.TickCount}");
                Assert(modVfxFull.VfxPackageLoaded == false && modVfxFull.VfxLoadedEffectCount == 0,
                    "OnShutdown must dispose LoadedVfxPackage cleanly");
                Assert(modVfxFull.VfxBurstTriggerCount >= 13,
                    $"expected >= 13 VFX bursts during full_clear (10 crystals + checkpoint B + respawn + victory), got {modVfxFull.VfxBurstTriggerCount}");
                Assert(vfxFullView.Plays.Count >= 15,
                    $"expected >= 15 HeadlessVfxView plays (trail + bursts), got {vfxFullView.Plays.Count}");
                Assert(vfxFullView.TicksStepped == fullClear.TickCount,
                    $"HeadlessVfxView stepped ticks mismatch: {vfxFullView.TicksStepped}/{fullClear.TickCount}");
                Assert(modVfxFull.PlayerPosition == modA.PlayerPosition,
                    "runtime VFX package playback must not perturb gameplay physics determinism");

                var vfxFallView = new HeadlessVfxView();
                var modVfxFall = new RuinsAdventureModule(vfxPackageDirectory: vfxPkgStage);
                var scenesVfxFall = new HeadlessSceneManager(RuinsAdventureLevel.TitleSceneGuid, new[] { RuinsAdventureLevel.RuinsLevelSceneGuid });
                ReplayRunner.RunHeadless(modVfxFall, CreateRuinsAdventureWorld(), bFall, actions,
                    scenes: scenesVfxFall, saves: new MemorySaveStore(),
                    componentsManifest: manifest, componentsRootDirectory: rootDir, componentBinders: binders,
                    vfx: vfxFallView);
                Assert(modVfxFall.VfxBurstTriggerCount >= 2,
                    $"checkpoint_b_fall must fire checkpoint/respawn VFX bursts, got {modVfxFall.VfxBurstTriggerCount}");
                Assert(modVfxFall.PlayerPosition == modBaseFall.PlayerPosition,
                    "checkpoint_b_fall VFX must stay bit-identical to baseline physics");
            }
        }
        finally
        {
            try { Directory.Delete(tmpStage, recursive: true); } catch { }
        }
    }

    private static void TestRuinsAdventureLive(Dictionary<string, string> opts)
    {
        string sampleDir = opts["--sample-dir"];
        string cookerExe = opts["--cooker"];
        string replayPath = Path.Combine(sampleDir, "replays", "full_clear.atlantis-replay.jsonl");
        string bFallPath = Path.Combine(sampleDir, "replays", "checkpoint_b_fall.atlantis-replay.jsonl");
        string audioDir = Path.Combine(sampleDir, "assets", "audio");
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_ruins_adv_live_{Environment.ProcessId}");
        string cookedDir = Path.Combine(tmpDir, "cooked");
        string saveDir = Path.Combine(tmpDir, "saves");
        string timingPath = Path.Combine(tmpDir, "timing.json");
        Directory.CreateDirectory(cookedDir);
        try
        {
            string assetsRoot = Path.Combine(sampleDir, "assets");
            string contentRoot = Path.Combine(sampleDir, "content");
            string catalogSource = Path.Combine(assetsRoot, "asset_catalog.txt");
            string importerExe = opts.TryGetValue("--importer", out string? impOpt) && !string.IsNullOrWhiteSpace(impOpt)
                ? impOpt
                : Path.Combine(Path.GetDirectoryName(cookerExe)!, "..", "..", "gltf_importer", Path.GetFileName(Path.GetDirectoryName(cookerExe)!), "atlantis_gltf_importer.exe");
            Assert(File.Exists(importerExe), $"atlantis_gltf_importer not found at {importerExe}");

            RunCooker(cookerExe, $"--kind=mesh --source=\"{Path.Combine(assetsRoot, "meshes", "block.mesh.txt")}\" --asset-root=\"{assetsRoot}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSource}\"");
            RunCooker(cookerExe, $"--kind=mesh --source=\"{Path.Combine(assetsRoot, "meshes", "relic_torch.mesh.txt")}\" --asset-root=\"{assetsRoot}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSource}\"");
            RunCooker(cookerExe, $"--kind=scene --source=\"{Path.Combine(assetsRoot, "scenes", "ruins_level.scene.txt")}\" --asset-root=\"{assetsRoot}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSource}\"");
            RunCooker(cookerExe, $"--kind=scene --source=\"{Path.Combine(assetsRoot, "scenes", "title.scene.txt")}\" --asset-root=\"{assetsRoot}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSource}\"");

            // Spec 0315 R1/R2: import RuinsHero (+ external appended Celebrate) and RuinsGuardian skinned glTFs.
            string heroImportDir = Path.Combine(cookedDir, "imports", "ruins_hero", "import");
            string heroCookedDir = Path.Combine(cookedDir, "imports", "ruins_hero", "cooked");
            string heroCelDir = Path.Combine(heroImportDir, "_append_ruins_hero_celebrate");
            string guardianImportDir = Path.Combine(cookedDir, "imports", "ruins_guardian", "import");
            string guardianCookedDir = Path.Combine(cookedDir, "imports", "ruins_guardian", "cooked");
            Directory.CreateDirectory(heroImportDir);
            Directory.CreateDirectory(heroCookedDir);
            Directory.CreateDirectory(guardianImportDir);
            Directory.CreateDirectory(guardianCookedDir);

            RunTool(importerExe, $"--input=\"{Path.Combine(contentRoot, "ruins_hero", "ruins_hero.gltf")}\" --output-dir=\"{heroImportDir}\" --name=ruins_hero --content-root=\"{Path.Combine(contentRoot, "ruins_hero")}\" --catalog-source=\"{catalogSource}\"", "atlantis_gltf_importer");
            RunTool(importerExe, $"--input=\"{Path.Combine(contentRoot, "ruins_hero", "ruins_hero_celebrate.anim.gltf")}\" --append-to-library=\"{Path.Combine(heroImportDir, "ruins_hero.animlib.json")}\" --output-dir=\"{heroCelDir}\" --name=ruins_hero_celebrate --content-root=\"{Path.Combine(contentRoot, "ruins_hero")}\" --source-guid=21600000-0000-4000-8000-000000000011", "atlantis_gltf_importer");
            File.Copy(Path.Combine(heroCelDir, "ruins_hero_celebrate.aanim"), Path.Combine(heroImportDir, "ruins_hero_celebrate.aanim"), overwrite: true);
            File.Copy(Path.Combine(heroCelDir, "ruins_hero_celebrate.animlib.json"), Path.Combine(heroImportDir, "ruins_hero.animlib.json"), overwrite: true);
            Directory.Delete(heroCelDir, recursive: true);
            RunCooker(cookerExe, $"--kind=cook-manifest --import-dir=\"{heroImportDir}\" --cooked-dir=\"{heroCookedDir}\" --content-parent=\"{contentRoot}\"");

            RunTool(importerExe, $"--input=\"{Path.Combine(contentRoot, "ruins_guardian", "ruins_guardian.gltf")}\" --output-dir=\"{guardianImportDir}\" --name=ruins_guardian --content-root=\"{Path.Combine(contentRoot, "ruins_guardian")}\" --catalog-source=\"{catalogSource}\"", "atlantis_gltf_importer");
            RunCooker(cookerExe, $"--kind=cook-manifest --import-dir=\"{guardianImportDir}\" --cooked-dir=\"{guardianCookedDir}\" --content-parent=\"{contentRoot}\"");

            string declPath = Path.Combine(cookedDir, "declarations.txt");
            string fragPath = Path.Combine(cookedDir, "fragments.txt");
            string cookedCatalog = Path.Combine(cookedDir, "asset_catalog.txt");
            File.WriteAllText(declPath,
                "mesh\tassets\tmeshes/block.mesh.txt\nmesh\tassets\tmeshes/relic_torch.mesh.txt\nscene\tassets\tscenes/ruins_level.scene.txt\nscene\tassets\tscenes/title.scene.txt\ngltf_import\tcontent\truins_guardian/ruins_guardian.gltf\ngltf_import\tcontent\truins_hero/ruins_hero.gltf\n",
                new UTF8Encoding(false));
            string importsRoot = Path.Combine(cookedDir, "imports");
            var fragList = new List<string>
            {
                Path.Combine(heroImportDir, "import.catalog.txt"),
                Path.Combine(guardianImportDir, "import.catalog.txt"),
            };
            foreach (string f in Directory.GetFiles(cookedDir, "*.catalog.txt", SearchOption.AllDirectories))
            {
                if (!f.StartsWith(importsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    fragList.Add(f);
            }
            fragList.Sort(StringComparer.Ordinal);
            File.WriteAllText(fragPath, string.Join("\n", fragList) + "\n", new UTF8Encoding(false));
            RunCooker(cookerExe, $"--kind=assemble-catalog --catalog-source=\"{catalogSource}\" --declarations=\"{declPath}\" --fragment-list=\"{fragPath}\" --out=\"{cookedCatalog}\"");

            var (manifest, rootDir, manifestPath) = StageRuinsAdventureManifest(sampleDir, tmpDir);
            var binders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry();

            string? liveVfxPkgDir = opts.TryGetValue("--vfx-dir", out string? vd) && !string.IsNullOrWhiteSpace(vd) ? vd : null;
            if (liveVfxPkgDir is null && opts.TryGetValue("--vfx-cli", out string? liveVfxCli) && File.Exists(liveVfxCli))
            {
                liveVfxPkgDir = Path.Combine(cookedDir, "vfx_package");
                RunDotnetTool(liveVfxCli, $"package --dir \"{sampleDir}\" --out \"{liveVfxPkgDir}\" --catalog \"{catalogSource}\" --cooked-catalog \"{cookedCatalog}\" --tier mobile");
            }

            var liveMod = new RuinsAdventureModule(audioDir, animationPackageDirectory: Path.Combine(assetsRoot, "animations"), vfxPackageDirectory: liveVfxPkgDir);
            var liveObserver = new RuinsCrystalActiveObserver(liveMod);
            var liveOpts = new GameHostOptions
            {
                ApplicationName = "RuinsAdventure Live Test",
                CatalogPath = cookedCatalog,
                SceneGuid = RuinsAdventureLevel.TitleSceneGuid,
                ShaderManifestPath = opts["--shader-manifest"],
                DefaultEnvironmentPath = opts["--env"],
                DefaultEnvironmentMetaPath = opts["--env-meta"],
                EnableValidationLayers = true,
                InputActions = RuinsAdventureModule.CreateDefaultInputActions(),
                PlaybackReplayPath = replayPath,
                TimingReportPath = timingPath,
                SaveDirectory = saveDir,
                ComponentsManifestPath = manifestPath,
                ComponentBinders = binders,
            };

            using (var err = new StringWriter())
            {
                int rc = GameHost.Run(liveObserver, liveOpts, out FrameTimingSummary timing, err);
                Assert(rc == GameHost.ExitOk, $"live RuinsAdventure replay failed rc={rc}: {err}");
                Assert(timing.StartupMs > 0.0 && timing.FrameP50Ms > 0.0 && timing.FrameP99Ms >= timing.FrameP50Ms &&
                       timing.PeakWorkingSetBytes > 0, $"invalid additive timing metrics: {timing}");
                Assert(liveObserver.VerifiedAllInactiveAtVictory, "expected all 10 crystals inactive at Victory on live Vulkan");
                Assert(liveObserver.VerifiedAllActiveAfterRestart, "expected all 10 crystals active after Play Again on live Vulkan");
                Assert(liveMod.HeroAnimationPackageLoaded && liveMod.GuardianAnimationPackageLoaded,
                    "live RuinsAdventure must load both Hero and Guardian animation bindings");
                Assert(liveMod.HeroPropAttachCount >= 1 && !liveMod.HeroPropAttached,
                    "live RuinsAdventure must attach PlayerPropEntity to Hero RightHandSocket and detach cleanly on shutdown");
                Assert(liveMod.HeroOverlayTriggeredCount == 1,
                    $"live RuinsAdventure must trigger external Celebrate overlay once, got {liveMod.HeroOverlayTriggeredCount}");
                Assert(liveMod.TotalFootstepEventCount > 0,
                    $"live RuinsAdventure must emit footstep events, got {liveMod.TotalFootstepEventCount}");
                Assert(liveMod.ActiveGuardianAnimationState == "Patrol",
                    $"live RuinsAdventure Guardian must remain in Patrol, got '{liveMod.ActiveGuardianAnimationState}'");
                Assert(liveMod.LastAnimationStats.ActiveRoots >= 2u && liveMod.LastAnimationStats.ActiveSocketAttachments >= 1u,
                    $"live C ABI v1.23 GetStats() must report >=2 skinned roots and >=1 socket attachment, got {liveMod.LastAnimationStats}");
                if (liveVfxPkgDir is not null)
                {
                    Assert(liveObserver.VerifiedVfxLoaded && liveMod.VfxBurstTriggerCount >= 13,
                        $"expected live Vulkan VFX loaded with >=13 bursts, got loaded={liveObserver.VerifiedVfxLoaded} bursts={liveMod.VfxBurstTriggerCount}");
                    Assert(liveMod.FootstepVfxLoaded && liveMod.TotalFootstepVfxTriggeredCount == liveMod.TotalFootstepEventCount,
                        $"live footstep VFX must fire 1:1 with footsteps, got vfx={liveMod.TotalFootstepVfxTriggeredCount} events={liveMod.TotalFootstepEventCount}");
                    Assert(liveObserver.MaxObservedVfxTicksStepped > 0 && liveObserver.MaxObservedVfxCumulativeParticleTicks > 0,
                        $"expected non-zero native Vulkan VfxStats, got ticks={liveObserver.MaxObservedVfxTicksStepped} particleTicks={liveObserver.MaxObservedVfxCumulativeParticleTicks}");
                }
            }

            InputReplay replay = InputReplay.Load(replayPath);
            var headlessMod = new RuinsAdventureModule();
            var headlessScenes = new HeadlessSceneManager(RuinsAdventureLevel.TitleSceneGuid, new[] { RuinsAdventureLevel.RuinsLevelSceneGuid });
            ReplayRunner.RunHeadless(headlessMod, CreateRuinsAdventureWorld(), replay, RuinsAdventureModule.CreateDefaultInputActions(),
                scenes: headlessScenes, componentsManifest: manifest, componentsRootDirectory: rootDir, componentBinders: binders);

            Assert(liveMod.VictoriesCount == 1 && liveMod.CleanRestartsCount == 1 && liveMod.CrystalsCollected == 0 && liveMod.RetryCount == 0,
                $"live RuinsAdventure end state mismatch: victories={liveMod.VictoriesCount} restarts={liveMod.CleanRestartsCount} crystals={liveMod.CrystalsCollected}");
            Assert(liveMod.PlayerPosition == headlessMod.PlayerPosition,
                $"live vs headless RuinsAdventure diverged: live={liveMod.PlayerPosition}, headless={headlessMod.PlayerPosition}");
            Assert(File.Exists(timingPath), "timing json missing");

            // T12 live (child process): modify only Checkpoint B RespawnOffset.Y by +0.25 without changing code, verify +0.25 respawn Y on Vulkan.
            string srcSidecar = File.ReadAllText(Path.Combine(sampleDir, "gameplay", "scenes", "21600000-0000-4000-8000-000000000002.components.json"), Encoding.UTF8);
            int idxB = srcSidecar.IndexOf("21600000-0000-4000-8000-000000000106", StringComparison.Ordinal);
            string modSidecar = srcSidecar.Substring(0, idxB) + srcSidecar.Substring(idxB).Replace("[0, -0.05, 0]", "[0, 0.2, 0]");
            string offsetDir = Path.Combine(tmpDir, "offset_live");
            var (_, _, offsetManifestPath) = StageRuinsAdventureManifest(sampleDir, offsetDir, modSidecar);

            RunChildLiveTest("ruins-adventure-live-offset", new[]
            {
                "--catalog", cookedCatalog,
                "--replay", bFallPath,
                "--audio-dir", audioDir,
                "--components-manifest", offsetManifestPath,
                "--save-dir", Path.Combine(tmpDir, "saves_offset"),
                "--shader-manifest", opts["--shader-manifest"],
                "--env", opts["--env"],
                "--env-meta", opts["--env-meta"],
            });

            // T07 live: tampered sidecar SHA-256 refuses startup before native init or OnStart (GSC006).
            string tamperFile = Path.Combine(offsetDir, "gameplay", "scenes", "21600000-0000-4000-8000-000000000002.components.json");
            File.AppendAllText(tamperFile, " ");
            var tamperProbe = new StartupGuardProbeModule();
            var tamperOpts = new GameHostOptions
            {
                ApplicationName = "RuinsAdventure Tamper Live Test",
                CatalogPath = cookedCatalog,
                SceneGuid = RuinsAdventureLevel.RuinsLevelSceneGuid,
                ShaderManifestPath = opts["--shader-manifest"],
                DefaultEnvironmentPath = opts["--env"],
                DefaultEnvironmentMetaPath = opts["--env-meta"],
                EnableValidationLayers = true,
                MaxFrames = 2,
                ComponentsManifestPath = offsetManifestPath,
                ComponentBinders = binders,
            };
            using (var err = new StringWriter())
            {
                int rc = GameHost.Run(tamperProbe, tamperOpts, err);
                Assert(rc == GameHost.ExitInitOrConfigError, $"expected ExitInitOrConfigError on tampered sidecar, got {rc}");
                Assert(!tamperProbe.StartCalled, "OnStart must not execute when initial component preparation fails");
                Assert(err.ToString().Contains("GSC006", StringComparison.Ordinal), $"expected GSC006 in error output: {err}");
            }

            // T08 live (child process): transition from valid Title -> tampered Level keeps Title scene, generation, and continues ticking (GSC007).
            RunChildLiveTest("ruins-adventure-live-rollback", new[]
            {
                "--catalog", cookedCatalog,
                "--components-manifest", offsetManifestPath,
                "--shader-manifest", opts["--shader-manifest"],
                "--env", opts["--env"],
                "--env-meta", opts["--env-meta"],
            });

            // Spec 0221 R4 live (child process): raise CrystalPlaza Y by +0.5 in .scene.txt ONLY (unchanged GameLogic & sidecar), verify player lands at Y=0.5 on Vulkan.
            string raisedLiveDir = Path.Combine(tmpDir, "raised_live");
            string raisedAssetsRoot = Path.Combine(raisedLiveDir, "assets");
            string raisedCookedDir = Path.Combine(raisedLiveDir, "cooked");
            Directory.CreateDirectory(Path.Combine(raisedAssetsRoot, "meshes"));
            Directory.CreateDirectory(Path.Combine(raisedAssetsRoot, "scenes"));
            Directory.CreateDirectory(raisedCookedDir);
            File.Copy(Path.Combine(assetsRoot, "asset_catalog.txt"), Path.Combine(raisedAssetsRoot, "asset_catalog.txt"), overwrite: true);
            File.Copy(Path.Combine(assetsRoot, "meshes", "block.mesh.txt"), Path.Combine(raisedAssetsRoot, "meshes", "block.mesh.txt"), overwrite: true);
            File.Copy(Path.Combine(assetsRoot, "meshes", "relic_torch.mesh.txt"), Path.Combine(raisedAssetsRoot, "meshes", "relic_torch.mesh.txt"), overwrite: true);
            File.Copy(Path.Combine(assetsRoot, "scenes", "title.scene.txt"), Path.Combine(raisedAssetsRoot, "scenes", "title.scene.txt"), overwrite: true);
            string baseSceneTxt = File.ReadAllText(Path.Combine(assetsRoot, "scenes", "ruins_level.scene.txt"), Encoding.UTF8);
            string raisedSceneTxtPath = Path.Combine(raisedAssetsRoot, "scenes", "ruins_level.scene.txt");
            File.WriteAllText(
                raisedSceneTxtPath,
                baseSceneTxt.Replace(
                    "guid=21600000-0000-4000-8000-000000000102 parent=none position=8.2 -0.25 0.0",
                    "guid=21600000-0000-4000-8000-000000000102 parent=none position=8.2 0.25 0.0"),
                new UTF8Encoding(false));
            string raisedCatalogSource = Path.Combine(raisedAssetsRoot, "asset_catalog.txt");
            RunCooker(cookerExe, $"--kind=mesh --source=\"{Path.Combine(raisedAssetsRoot, "meshes", "block.mesh.txt")}\" --asset-root=\"{raisedAssetsRoot}\" --output-dir=\"{raisedCookedDir}\" --catalog-source=\"{raisedCatalogSource}\"");
            RunCooker(cookerExe, $"--kind=mesh --source=\"{Path.Combine(raisedAssetsRoot, "meshes", "relic_torch.mesh.txt")}\" --asset-root=\"{raisedAssetsRoot}\" --output-dir=\"{raisedCookedDir}\" --catalog-source=\"{raisedCatalogSource}\"");
            RunCooker(cookerExe, $"--kind=scene --source=\"{raisedSceneTxtPath}\" --asset-root=\"{raisedAssetsRoot}\" --output-dir=\"{raisedCookedDir}\" --catalog-source=\"{raisedCatalogSource}\"");
            RunCooker(cookerExe, $"--kind=scene --source=\"{Path.Combine(raisedAssetsRoot, "scenes", "title.scene.txt")}\" --asset-root=\"{raisedAssetsRoot}\" --output-dir=\"{raisedCookedDir}\" --catalog-source=\"{raisedCatalogSource}\"");
            string raisedImportsDir = Path.Combine(raisedCookedDir, "imports");
            foreach (string srcFile in Directory.GetFiles(importsRoot, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(importsRoot, srcFile);
                string dst = Path.Combine(raisedImportsDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(srcFile, dst, overwrite: true);
            }
            RunCooker(cookerExe, $"--kind=cook-manifest --import-dir=\"{Path.Combine(raisedImportsDir, "ruins_hero", "import")}\" --cooked-dir=\"{Path.Combine(raisedImportsDir, "ruins_hero", "cooked")}\" --content-parent=\"{contentRoot}\"");
            RunCooker(cookerExe, $"--kind=cook-manifest --import-dir=\"{Path.Combine(raisedImportsDir, "ruins_guardian", "import")}\" --cooked-dir=\"{Path.Combine(raisedImportsDir, "ruins_guardian", "cooked")}\" --content-parent=\"{contentRoot}\"");
            string raisedDeclPath = Path.Combine(raisedCookedDir, "declarations.txt");
            string raisedFragPath = Path.Combine(raisedCookedDir, "fragments.txt");
            string raisedCookedCatalog = Path.Combine(raisedCookedDir, "asset_catalog.txt");
            File.WriteAllText(raisedDeclPath,
                "mesh\tassets\tmeshes/block.mesh.txt\nmesh\tassets\tmeshes/relic_torch.mesh.txt\nscene\tassets\tscenes/ruins_level.scene.txt\nscene\tassets\tscenes/title.scene.txt\ngltf_import\tcontent\truins_guardian/ruins_guardian.gltf\ngltf_import\tcontent\truins_hero/ruins_hero.gltf\n",
                new UTF8Encoding(false));
            var raisedFrags = new List<string>
            {
                Path.Combine(raisedImportsDir, "ruins_hero", "import", "import.catalog.txt"),
                Path.Combine(raisedImportsDir, "ruins_guardian", "import", "import.catalog.txt"),
            };
            foreach (string f in Directory.GetFiles(raisedCookedDir, "*.catalog.txt", SearchOption.AllDirectories))
            {
                if (!f.StartsWith(raisedImportsDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    raisedFrags.Add(f);
            }
            raisedFrags.Sort(StringComparer.Ordinal);
            File.WriteAllText(raisedFragPath, string.Join("\n", raisedFrags) + "\n", new UTF8Encoding(false));
            RunCooker(cookerExe, $"--kind=assemble-catalog --catalog-source=\"{raisedCatalogSource}\" --declarations=\"{raisedDeclPath}\" --fragment-list=\"{raisedFragPath}\" --out=\"{raisedCookedCatalog}\"");
            var (_, _, raisedManifestPath) = StageRuinsAdventureManifest(sampleDir, raisedLiveDir, levelSceneOverridePath: raisedSceneTxtPath);
            string jumpReplayPath = Path.Combine(raisedLiveDir, "platform_jump.atlantis-replay.jsonl");
            BuildPlatformJumpReplay().Save(jumpReplayPath);

            RunChildLiveTest("ruins-adventure-live-platform-shift", new[]
            {
                "--catalog", raisedCookedCatalog,
                "--replay", jumpReplayPath,
                "--audio-dir", audioDir,
                "--components-manifest", raisedManifestPath,
                "--save-dir", Path.Combine(raisedLiveDir, "saves"),
                "--shader-manifest", opts["--shader-manifest"],
                "--env", opts["--env"],
                "--env-meta", opts["--env-meta"],
            });
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void RunChildLiveTest(string subSuite, string[] extraArgs)
    {
        string assemblyPath = Assembly.GetExecutingAssembly().Location;
        var psi = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add(assemblyPath);
        psi.ArgumentList.Add(subSuite);
        foreach (string a in extraArgs) psi.ArgumentList.Add(a);

        using Process? child = Process.Start(psi);
        Assert(child is not null, $"failed starting {subSuite} child process");
        string childOut = child!.StandardOutput.ReadToEnd();
        string childErr = child.StandardError.ReadToEnd();
        Assert(child.WaitForExit(60_000), $"{subSuite} timed out");
        Assert(child.ExitCode == 0, $"{subSuite} failed rc={child.ExitCode}\nSTDOUT:\n{childOut}\nSTDERR:\n{childErr}");
        Assert(!childOut.Contains("VUID-", StringComparison.Ordinal) &&
               !childErr.Contains("VUID-", StringComparison.Ordinal) &&
               !childOut.Contains("Validation Error", StringComparison.Ordinal) &&
               !childErr.Contains("Validation Error", StringComparison.Ordinal),
            $"VVL error detected in {subSuite}:\n{childOut}\n{childErr}");
    }

    private static void TestRuinsAdventureLiveOffsetChild(Dictionary<string, string> opts)
    {
        var liveOffsetMod = new RuinsAdventureModule(opts["--audio-dir"]);
        var liveOffsetOpts = new GameHostOptions
        {
            ApplicationName = "RuinsAdventure Offset Live Test",
            CatalogPath = opts["--catalog"],
            SceneGuid = RuinsAdventureLevel.TitleSceneGuid,
            ShaderManifestPath = opts["--shader-manifest"],
            DefaultEnvironmentPath = opts["--env"],
            DefaultEnvironmentMetaPath = opts["--env-meta"],
            EnableValidationLayers = true,
            InputActions = RuinsAdventureModule.CreateDefaultInputActions(),
            PlaybackReplayPath = opts["--replay"],
            SaveDirectory = opts["--save-dir"],
            ComponentsManifestPath = opts["--components-manifest"],
            ComponentBinders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry(),
        };
        using (var err = new StringWriter())
        {
            int rc = GameHost.Run(liveOffsetMod, liveOffsetOpts, err);
            Assert(rc == GameHost.ExitOk, $"live offset replay failed rc={rc}: {err}");
        }
        Assert(MathF.Abs(liveOffsetMod.LastRespawnTarget.Y - 0.25f) < 1e-4f,
            $"live offset B respawn Y expected 0.25, got {liveOffsetMod.LastRespawnTarget}");
    }

    private static void TestRuinsAdventureLiveRollbackChild(Dictionary<string, string> opts)
    {
        var rollbackMod = new LiveTransitionRollbackProbeModule(RuinsAdventureLevel.RuinsLevelSceneGuid);
        var rollbackOpts = new GameHostOptions
        {
            ApplicationName = "RuinsAdventure Rollback Live Test",
            CatalogPath = opts["--catalog"],
            SceneGuid = RuinsAdventureLevel.TitleSceneGuid,
            ShaderManifestPath = opts["--shader-manifest"],
            DefaultEnvironmentPath = opts["--env"],
            DefaultEnvironmentMetaPath = opts["--env-meta"],
            EnableValidationLayers = true,
            MaxFrames = 5,
            ComponentsManifestPath = opts["--components-manifest"],
            ComponentBinders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry(),
        };
        using (var err = new StringWriter())
        {
            int rc = GameHost.Run(rollbackMod, rollbackOpts, err);
            Assert(rc == GameHost.ExitOk, $"expected live rollback recovery rc=0, got {rc}: {err}");
            Assert(rollbackMod.ContinuedAfterFailedSwitch, "next tick must continue after failed scene transition");
            Assert(rollbackMod.SceneLoadedCalls == 0, $"OnSceneLoaded must not fire on failed prepare, got {rollbackMod.SceneLoadedCalls}");
            Assert(err.ToString().Contains("GSC007", StringComparison.Ordinal), $"expected GSC007 on failed live transition: {err}");
        }
    }

    private static InputReplay BuildPlatformJumpReplay()
    {
        var writer = new InputReplayWriter(RuinsAdventureLevel.RuinsLevelSceneGuid, 1.0f / 60.0f);
        for (ulong t = 0; t < 95; ++t)
        {
            InputSnapshot snap;
            if (t == 0)
                snap = InputSnapshot.WithKeys(new[] { KeyCode.D }, new[] { KeyCode.D }, Array.Empty<KeyCode>());
            else if (t < 21)
                snap = InputSnapshot.WithKeys(new[] { KeyCode.D }, Array.Empty<KeyCode>(), Array.Empty<KeyCode>());
            else if (t == 21)
                snap = InputSnapshot.WithKeys(new[] { KeyCode.D, KeyCode.Space }, new[] { KeyCode.Space }, Array.Empty<KeyCode>());
            else if (t < 36)
                snap = InputSnapshot.WithKeys(new[] { KeyCode.D, KeyCode.Space }, Array.Empty<KeyCode>(), Array.Empty<KeyCode>());
            else if (t == 36)
                snap = InputSnapshot.WithKeys(new[] { KeyCode.D }, Array.Empty<KeyCode>(), new[] { KeyCode.Space });
            else if (t < 75)
                snap = InputSnapshot.WithKeys(new[] { KeyCode.D }, Array.Empty<KeyCode>(), Array.Empty<KeyCode>());
            else if (t == 75)
                snap = InputSnapshot.WithKeys(Array.Empty<KeyCode>(), Array.Empty<KeyCode>(), new[] { KeyCode.D });
            else
                snap = InputSnapshot.Empty;
            writer.RecordTick(t, in snap);
        }
        return writer.Build();
    }

    private static void TestRuinsAdventureLivePlatformShiftChild(Dictionary<string, string> opts)
    {
        var mod = new RuinsAdventureModule(opts["--audio-dir"]);
        var hostOpts = new GameHostOptions
        {
            ApplicationName = "RuinsAdventure Platform Shift Live Test",
            CatalogPath = opts["--catalog"],
            SceneGuid = RuinsAdventureLevel.RuinsLevelSceneGuid,
            ShaderManifestPath = opts["--shader-manifest"],
            DefaultEnvironmentPath = opts["--env"],
            DefaultEnvironmentMetaPath = opts["--env-meta"],
            EnableValidationLayers = true,
            InputActions = RuinsAdventureModule.CreateDefaultInputActions(),
            PlaybackReplayPath = opts["--replay"],
            SaveDirectory = opts["--save-dir"],
            ComponentsManifestPath = opts["--components-manifest"],
            ComponentBinders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry(),
        };
        using (var err = new StringWriter())
        {
            int rc = GameHost.Run(mod, hostOpts, err);
            Assert(rc == GameHost.ExitOk, $"live platform shift replay failed rc={rc}: {err}");
        }
        Assert(mod.PlayerPosition.X > 2.5f && mod.PlayerPosition.X < 13.5f && MathF.Abs(mod.PlayerPosition.Y - 0.5f) < 1e-4f,
            $"live raised CrystalPlaza expected X in (2.5,13.5) and Y=0.5, got {mod.PlayerPosition}");
    }

    // Spec 0221 R1-R3: built-in BoxCollider/TriggerBox layouts, schema/binder sync, ADR-0050 tight AABB, lifecycle sync, and 0 steady allocs.
    private static void TestScenePhysicsHeadless()
    {
        // 1. Built-in C11 layouts, generated binder auto-registration, and schema merge/collision checks.
        BuiltInComponents.VerifyAllLayouts();
        Assert(BuiltInComponents.BoxColliderLayout.SizeBytes == 32 && BuiltInComponents.BoxColliderLayout.AlignmentBytes == 4,
            $"BoxCollider C11 layout mismatch: size={BuiltInComponents.BoxColliderLayout.SizeBytes} align={BuiltInComponents.BoxColliderLayout.AlignmentBytes}");
        Assert(BuiltInComponents.TriggerBoxLayout.SizeBytes == 36 && BuiltInComponents.TriggerBoxLayout.AlignmentBytes == 4,
            $"TriggerBox C11 layout mismatch: size={BuiltInComponents.TriggerBoxLayout.SizeBytes} align={BuiltInComponents.TriggerBoxLayout.AlignmentBytes}");
        Assert(BuiltInComponents.VfxEmitterLayout.SizeBytes == 40 && BuiltInComponents.VfxEmitterLayout.AlignmentBytes == 4,
            $"VfxEmitter C11 layout mismatch: size={BuiltInComponents.VfxEmitterLayout.SizeBytes} align={BuiltInComponents.VfxEmitterLayout.AlignmentBytes}");

        var genBinders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry();
        Assert(genBinders.TryGet(BuiltInComponents.BoxColliderTypeName, out _, out _), "generated registry missing BoxCollider");
        Assert(genBinders.TryGet(BuiltInComponents.TriggerBoxTypeName, out _, out _), "generated registry missing TriggerBox");
        Assert(genBinders.TryGet(BuiltInComponents.VfxEmitterTypeName, out _, out _), "generated registry missing VfxEmitter");
        BuiltInComponents.RegisterAll(genBinders);

        int expectedBuiltIns = BuiltInComponents.SchemaDocument.Components.Count;
        GameplaySchemaDocument builtInOnly = BuiltInComponents.MergeIntoSchema(null);
        Assert(expectedBuiltIns == 16 && builtInOnly.Components.Count == expectedBuiltIns,
            $"expected {expectedBuiltIns} built-in layouts (3 legacy/VFX + 7 P2 + 1 P3 + 3 P4-A + 2 P4-B 3D physics), got {builtInOnly.Components.Count}");
        GameplaySchemaDocument idempotent = BuiltInComponents.MergeIntoSchema(builtInOnly);
        Assert(idempotent.Components.Count == expectedBuiltIns, "MergeIntoSchema must be idempotent");

        var collidingLayout = ComponentLayout.ComputeC11Layout(
            BuiltInComponents.BoxColliderTypeName,
            new ComponentFieldSpec[] { new("Value", ComponentFieldKind.Int32, 4, 4) });
        bool threwCollision = false;
        try { _ = BuiltInComponents.MergeIntoSchema(new GameplaySchemaDocument(ComponentLayout.SchemaId, new[] { collidingLayout })); }
        catch (InvalidOperationException) { threwCollision = true; }
        Assert(threwCollision, "MergeIntoSchema must reject colliding user layout for built-in name");

        // 2. Sidecar parse, bind, and GSC005 domain validation against built-in-only schema (zero user components).
        AssetGuid sceneId = AssetGuid.Parse("22100000-0000-4000-8000-000000000001");
        EntityGuid ePlat = EntityGuid.Parse("22100000-0000-4000-8000-000000000101");
        EntityGuid eTrig = EntityGuid.Parse("22100000-0000-4000-8000-000000000102");
        var sceneEntities = new HashSet<EntityGuid> { ePlat, eTrig };
        string validSidecar = $$"""
            {
              "schema": "atlantis.scene_components/1",
              "scene": "{{sceneId}}",
              "entities": [
                {
                  "entity": "{{ePlat}}",
                  "components": [
                    {
                      "type": "Atlantis.Engine.BoxCollider",
                      "fields": {
                        "Enabled": 1,
                        "InheritRotation": 1,
                        "InheritScale": 1,
                        "LayerMask": 1,
                        "LocalCenter": [0, 0, 0],
                        "LocalHalfExtents": [0.5, 0.5, 0.5]
                      }
                    }
                  ]
                },
                {
                  "entity": "{{eTrig}}",
                  "components": [
                    {
                      "type": "Atlantis.Engine.TriggerBox",
                      "fields": {
                        "Enabled": 1,
                        "InheritRotation": 0,
                        "InheritScale": 0,
                        "LayerMask": 2,
                        "LocalCenter": [0, 1, 0],
                        "LocalHalfExtents": [0.75, 1, 0.75],
                        "TagId": 7
                      }
                    }
                  ]
                }
              ]
            }
            """;
        SceneComponentParseResult ok = SceneComponents.ParseAndValidate(validSidecar, "gameplay/scenes/p.components.json", builtInOnly, sceneEntities, sceneId);
        Assert(ok.IsOk, $"valid built-in sidecar failed: {string.Join("; ", ok.Diagnostics)}");
        PreparedSceneComponents prep = SceneComponents.PrepareFromDocument(ok.Document!, BuiltInComponents.CreateDefaultRegistry());
        Assert(prep.IsOk && prep.EntityCount == 2 && prep.ComponentCount == 2, "built-in PrepareFromDocument failed");
        var store = new ComponentStore();
        prep.CommitTo(store);
        Assert(store.TryGet(ePlat, out BoxCollider bc) && bc.LocalHalfExtents == new Vector3(0.5f, 0.5f, 0.5f) && bc.Enabled == 1, "bound BoxCollider mismatch");
        Assert(store.TryGet(eTrig, out TriggerBox tb) && tb.TagId == 7u && tb.LocalCenter == new Vector3(0.0f, 1.0f, 0.0f), "bound TriggerBox mismatch");

        static bool HasDiag(IReadOnlyList<SceneComponentDiagnostic> list, string code)
        {
            for (int i = 0; i < list.Count; ++i)
                if (list[i].Code == code) return true;
            return false;
        }

        string negHalfJson = validSidecar.Replace("[0.5, 0.5, 0.5]", "[-0.1, 0.5, 0.5]");
        SceneComponentParseResult negRes = SceneComponents.ParseAndValidate(negHalfJson, "gameplay/scenes/p.components.json", builtInOnly, sceneEntities, sceneId);
        Assert(!negRes.IsOk && HasDiag(negRes.Diagnostics, "GSC005"), "negative LocalHalfExtents must fail GSC005");

        string badFlagJson = validSidecar.Replace("\"Enabled\": 1", "\"Enabled\": 2");
        SceneComponentParseResult flagRes = SceneComponents.ParseAndValidate(badFlagJson, "gameplay/scenes/p.components.json", builtInOnly, sceneEntities, sceneId);
        Assert(!flagRes.IsOk && HasDiag(flagRes.Diagnostics, "GSC005"), "Enabled=2 must fail GSC005");

        // 3. ADR-0050 ComputeWorldAabb math (identity, scaled, negative scale, 90°/45° Y rotation, InheritRotation=false).
        var tId = new TransformData(new Vector3(1.0f, 2.0f, 3.0f), Vector3.Zero, Vector3.One);
        Aabb aId = PhysicsWorld.ComputeWorldAabb(in tId, new Vector3(0.5f, -0.5f, 0.0f), new Vector3(1.0f, 2.0f, 3.0f), true, true);
        Assert(Vector3.Distance(aId.Center, new Vector3(1.5f, 1.5f, 3.0f)) < 1e-5f &&
               Vector3.Distance(aId.HalfExtents, new Vector3(1.0f, 2.0f, 3.0f)) < 1e-5f, $"identity AABB mismatch: {aId}");

        var tScale = new TransformData(new Vector3(8.2f, -0.25f, 0.0f), Vector3.Zero, new Vector3(-12.0f, 0.5f, 3.0f));
        Aabb aScaled = PhysicsWorld.ComputeWorldAabb(in tScale, Vector3.Zero, new Vector3(0.5f, 0.5f, 0.5f), inheritScale: true, inheritRotation: true);
        Assert(Vector3.Distance(aScaled.Min, new Vector3(2.2f, -0.5f, -1.5f)) < 1e-4f &&
               Vector3.Distance(aScaled.Max, new Vector3(14.2f, 0.0f, 1.5f)) < 1e-4f, $"scaled AABB mismatch: {aScaled}");
        Aabb aUnscaled = PhysicsWorld.ComputeWorldAabb(in tScale, Vector3.Zero, new Vector3(0.5f, 0.5f, 0.5f), inheritScale: false, inheritRotation: true);
        Assert(Vector3.Distance(aUnscaled.HalfExtents, new Vector3(0.5f, 0.5f, 0.5f)) < 1e-5f, $"unscaled AABB mismatch: {aUnscaled}");

        var tRot90 = new TransformData(new Vector3(10.0f, 0.0f, 0.0f), new Vector3(0.0f, MathF.PI * 0.5f, 0.0f), Vector3.One);
        Aabb aRot90 = PhysicsWorld.ComputeWorldAabb(in tRot90, new Vector3(2.0f, 0.0f, 0.0f), new Vector3(3.0f, 1.0f, 0.5f), true, true);
        Assert(Vector3.Distance(aRot90.Center, new Vector3(10.0f, 0.0f, -2.0f)) < 1e-4f &&
               Vector3.Distance(aRot90.HalfExtents, new Vector3(0.5f, 1.0f, 3.0f)) < 1e-4f, $"90deg Y rotated AABB mismatch: {aRot90}");

        var tRot45 = new TransformData(Vector3.Zero, new Vector3(0.0f, MathF.PI * 0.25f, 0.0f), Vector3.One);
        Aabb aRot45 = PhysicsWorld.ComputeWorldAabb(in tRot45, Vector3.Zero, new Vector3(1.0f, 0.5f, 1.0f), true, true);
        float sqrt2 = MathF.Sqrt(2.0f);
        Assert(Vector3.Distance(aRot45.HalfExtents, new Vector3(sqrt2, 0.5f, sqrt2)) < 1e-4f, $"45deg Y tight AABB mismatch: {aRot45}");

        var tSpin = new TransformData(new Vector3(3.0f, 1.0f, 0.0f), new Vector3(0.7f, 1.2f, -0.4f), new Vector3(2.0f, 3.0f, 4.0f));
        Aabb aNoRot = PhysicsWorld.ComputeWorldAabb(in tSpin, new Vector3(0.0f, 0.5f, 0.0f), new Vector3(1.0f, 1.0f, 1.0f), inheritScale: false, inheritRotation: false);
        Assert(Vector3.Distance(aNoRot.Center, new Vector3(3.0f, 1.5f, 0.0f)) < 1e-5f &&
               Vector3.Distance(aNoRot.HalfExtents, Vector3.One) < 1e-5f, $"InheritRotation=false must ignore spin: {aNoRot}");

        // 4. SyncFromScene via IGameContext.Commands: move, SetActive(false/true) with Exit, Destroy with Exit, dynamic Spawn+SetComponent, and 0 steady allocs.
        var world = new HeadlessWorldView();
        world.SeedEntity(ePlat, new TransformData(new Vector3(0.0f, -0.5f, 0.0f), Vector3.Zero, new Vector3(4.0f, 1.0f, 4.0f)));
        world.SeedEntity(eTrig, new TransformData(new Vector3(0.0f, 0.0f, 0.0f), Vector3.Zero, Vector3.One));

        // Verify Spec 0227 R3 batched GetEntityStates path (<= 2 calls, zero per-entity Exists/IsActive).
        var countingWorld = new CountingPhysicsWorldView(world);
        var batchPhysics = new PhysicsWorld();
        batchPhysics.SyncFromScene(countingWorld, store);
        Assert(countingWorld.GetEntityStatesCalls == 2 && countingWorld.SingleProbeCalls == 0,
            $"Spec 0227 R3 expected 2 batched GetEntityStates calls and 0 single probes, got batch={countingWorld.GetEntityStatesCalls} single={countingWorld.SingleProbeCalls}");

        var probeWriter = new InputReplayWriter(sceneId, 1.0f / 60.0f);
        for (ulong t = 0; t < 6; ++t) probeWriter.RecordTick(t, InputSnapshot.Empty);
        var probeMod = new ScenePhysicsLifecycleProbeModule(ePlat, eTrig);
        ReplayRunner.RunHeadless(probeMod, world, probeWriter.Build(), new InputActionMap(), components: store);
        Assert(probeMod.PassedAllChecks, "ScenePhysicsLifecycleProbeModule did not complete all checks");
    }

    private sealed class CountingPhysicsWorldView : IWorldView
    {
        private readonly IWorldView _inner;
        public int GetEntityStatesCalls;
        public int SingleProbeCalls;

        public CountingPhysicsWorldView(IWorldView inner) => _inner = inner;
        public bool Exists(EntityGuid entity) { SingleProbeCalls++; return _inner.Exists(entity); }
        public bool IsActive(EntityGuid entity) { SingleProbeCalls++; return _inner.IsActive(entity); }
        public TransformData GetTransform(EntityGuid entity) { SingleProbeCalls++; return _inner.GetTransform(entity); }
        public void SetTransform(EntityGuid entity, TransformData transform) => _inner.SetTransform(entity, transform);
        public void GetTransforms(ReadOnlySpan<EntityGuid> entities, Span<TransformData> transforms) => _inner.GetTransforms(entities, transforms);
        public void SetTransforms(ReadOnlySpan<EntityGuid> entities, ReadOnlySpan<TransformData> transforms) => _inner.SetTransforms(entities, transforms);
        public void GetEntityStates(ReadOnlySpan<EntityGuid> entities, Span<byte> flags, Span<TransformData> transforms)
        {
            GetEntityStatesCalls++;
            _inner.GetEntityStates(entities, flags, transforms);
        }
    }

    private sealed class ScenePhysicsLifecycleProbeModule : IGameModule
    {
        private readonly EntityGuid _plat;
        private readonly EntityGuid _trig;
        private readonly EntityGuid _actor = EntityGuid.Parse("22100000-0000-4000-8000-000000000199");
        private readonly PhysicsWorld _physics = new();
        private readonly List<TriggerEvent> _events = new(4);
        private readonly Func<uint, string> _tagResolver = ResolveTestTag;
        private EntityGuid _dynPlat;
        private EntityGuid _dynTrig;
        private int _tick;

        public ScenePhysicsLifecycleProbeModule(EntityGuid plat, EntityGuid trig)
        {
            _plat = plat;
            _trig = trig;
        }

        public bool PassedAllChecks { get; private set; }

        private static string ResolveTestTag(uint id) => id == 7u ? "Zone" : string.Empty;

        public void OnStart(IGameContext context)
        {
            _physics.SyncFromScene(context.World, context.Components, _tagResolver);
            Assert(_physics.StaticColliders.Count == 1 && _physics.Triggers.Count == 1, "initial sync volume counts mismatch");
            Assert(_physics.Raycast(new Vector3(0.0f, 2.0f, 0.0f), -Vector3.UnitY, 5.0f, PhysicsLayers.World, out RaycastHit hit0) &&
                   hit0.Entity == _plat && MathF.Abs(hit0.Point.Y - 0.0f) < 1e-4f, "initial synced platform raycast failed");

            // Move platform up by +1.0 -> raycast hits Y = 1.0.
            context.World.SetTransform(_plat, new TransformData(new Vector3(0.0f, 0.5f, 0.0f), Vector3.Zero, new Vector3(4.0f, 1.0f, 4.0f)));
            _physics.SyncFromScene(context.World, context.Components, _tagResolver);
            Assert(_physics.Raycast(new Vector3(0.0f, 3.0f, 0.0f), -Vector3.UnitY, 5.0f, PhysicsLayers.World, out RaycastHit hit1) &&
                   MathF.Abs(hit1.Point.Y - 1.0f) < 1e-4f, $"moved platform expected hit Y=1.0, got {hit1.Point}");

            Aabb actorBox = Aabb.FromFeetCapsule(new Vector3(0.0f, 0.2f, 0.0f), 0.35f, 1.6f);
            Assert(_physics.EvaluateTriggers(_actor, in actorBox, PhysicsLayers.Player, _events) == 1 &&
                   _events[0].Kind == TriggerEventKind.Enter && _events[0].Tag == "Zone", "synced trigger Enter failed");

            context.Commands.SetActive(_plat, false);
            context.Commands.SetActive(_trig, false);
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            _tick++;
            Aabb actorBox = Aabb.FromFeetCapsule(new Vector3(0.0f, 0.2f, 0.0f), 0.35f, 1.6f);
            if (_tick == 1)
            {
                _physics.SyncFromScene(context.World, context.Components, _tagResolver);
                Assert(!_physics.Raycast(new Vector3(0.0f, 3.0f, 0.0f), -Vector3.UnitY, 5.0f, PhysicsLayers.World, out _),
                    "inactive platform must not block raycast");
                Assert(_physics.EvaluateTriggers(_actor, in actorBox, PhysicsLayers.Player, _events) == 1 &&
                       _events[0].Kind == TriggerEventKind.Exit && _events[0].Tag == "Zone", "inactive trigger must emit Exit");
                context.Commands.SetActive(_trig, true);
            }
            else if (_tick == 2)
            {
                _physics.SyncFromScene(context.World, context.Components, _tagResolver);
                Assert(_physics.EvaluateTriggers(_actor, in actorBox, PhysicsLayers.Player, _events) == 1 &&
                       _events[0].Kind == TriggerEventKind.Enter, "reactivated trigger must emit Enter");
                context.Commands.Destroy(_plat);
                context.Commands.Destroy(_trig);
            }
            else if (_tick == 3)
            {
                _physics.SyncFromScene(context.World, context.Components, _tagResolver);
                Assert(_physics.StaticColliders.Count == 0 && _physics.Triggers.Count == 0, "destroyed entities must be removed from PhysicsWorld");
                Assert(_physics.EvaluateTriggers(_actor, in actorBox, PhysicsLayers.Player, _events) == 1 &&
                       _events[0].Kind == TriggerEventKind.Exit && _events[0].Tag == "Zone", "destroyed trigger must emit Exit");

                _dynPlat = context.Commands.Spawn(new TransformData(new Vector3(5.0f, -0.5f, 0.0f), Vector3.Zero, new Vector3(2.0f, 1.0f, 2.0f)));
                context.Commands.SetComponent(_dynPlat, new BoxCollider
                {
                    LocalCenter = Vector3.Zero,
                    LocalHalfExtents = new Vector3(0.5f, 0.5f, 0.5f),
                    LayerMask = PhysicsLayers.World,
                    InheritScale = 1,
                    InheritRotation = 1,
                    Enabled = 1,
                });
                _dynTrig = context.Commands.Spawn(new TransformData(new Vector3(5.0f, 0.0f, 0.0f), Vector3.Zero, Vector3.One));
                context.Commands.SetComponent(_dynTrig, new TriggerBox
                {
                    LocalCenter = new Vector3(0.0f, 1.0f, 0.0f),
                    LocalHalfExtents = new Vector3(1.0f, 1.0f, 1.0f),
                    LayerMask = PhysicsLayers.Player,
                    TagId = 7u,
                    InheritScale = 0,
                    InheritRotation = 0,
                    Enabled = 1,
                });
                for (int i = 0; i < 4; ++i)
                {
                    EntityGuid p = context.Commands.Spawn(new TransformData(new Vector3(10.0f + i * 3.0f, 0.0f, 0.0f), Vector3.Zero, Vector3.One));
                    context.Commands.SetComponent(p, new BoxCollider { LocalHalfExtents = Vector3.One, LayerMask = PhysicsLayers.World, InheritScale = 1, InheritRotation = 1, Enabled = 1 });
                }
                for (int i = 0; i < 10; ++i)
                {
                    EntityGuid tr = context.Commands.Spawn(new TransformData(new Vector3(10.0f + i * 2.0f, 1.0f, 0.0f), Vector3.Zero, Vector3.One));
                    context.Commands.SetComponent(tr, new TriggerBox { LocalHalfExtents = Vector3.One, LayerMask = PhysicsLayers.Player, TagId = 7u, Enabled = 1 });
                }
            }
            else if (_tick == 4)
            {
                _physics.SyncFromScene(context.World, context.Components, _tagResolver);
                Assert(_physics.Raycast(new Vector3(5.0f, 2.0f, 0.0f), -Vector3.UnitY, 5.0f, PhysicsLayers.World, out RaycastHit dynHit) &&
                       dynHit.Entity == _dynPlat, "dynamically spawned BoxCollider not synced");
                Aabb dynActorBox = Aabb.FromFeetCapsule(new Vector3(5.0f, 0.2f, 0.0f), 0.35f, 1.6f);
                Assert(_physics.EvaluateTriggers(_actor, in dynActorBox, PhysicsLayers.Player, _events) == 1 &&
                       _events[0].TriggerEntity == _dynTrig && _events[0].Kind == TriggerEventKind.Enter, "dynamically spawned TriggerBox not synced");

                // 5. Steady-state SyncFromScene must allocate 0 bytes across 120 ticks.
                for (int i = 0; i < 5; ++i) _physics.SyncFromScene(context.World, context.Components, _tagResolver);
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 120; ++i) _physics.SyncFromScene(context.World, context.Components, _tagResolver);
                long allocAfter = GC.GetAllocatedBytesForCurrentThread();
                Assert(allocAfter - allocBefore == 0, $"steady-state PhysicsWorld.SyncFromScene allocated {allocAfter - allocBefore} bytes across 120 ticks");
                PassedAllChecks = true;
            }
        }

        public void OnShutdown(IGameContext context) { }
    }

    private sealed class StartupGuardProbeModule : IGameModule
    {
        public bool StartCalled { get; private set; }
        public void OnStart(IGameContext context) => StartCalled = true;
        public void OnFixedTick(IGameContext context, float fixedDeltaTime) { }
        public void OnShutdown(IGameContext context) { }
    }

    private sealed class LiveTransitionRollbackProbeModule : IGameModule
    {
        private readonly AssetGuid _badTarget;
        private AssetGuid _startScene;
        private ulong _startGen;
        private ComponentStore? _initialStoreRef;
        private readonly EntityGuid _markerEntity = EntityGuid.Parse("21600000-0000-4000-8000-000000000105");
        private bool _requested;
        public int SceneLoadedCalls { get; private set; }
        public bool ContinuedAfterFailedSwitch { get; private set; }

        public LiveTransitionRollbackProbeModule(AssetGuid badTarget) => _badTarget = badTarget;

        public void OnStart(IGameContext context)
        {
            _startScene = context.Scenes.CurrentSceneGuid;
            _startGen = context.Scenes.SceneGeneration;
            _initialStoreRef = context.Components;
            context.Components.Set(_markerEntity, new CheckpointConfig { Index = 42, RespawnOffset = new Vector3(1, 2, 3) });
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            if (!_requested)
            {
                _requested = true;
                context.Scenes.LoadScene(_badTarget);
                return;
            }
            Assert(context.Scenes.CurrentSceneGuid == _startScene, "current scene changed after failed transition");
            Assert(context.Scenes.SceneGeneration == _startGen, "generation incremented after failed transition");
            Assert(ReferenceEquals(context.Components, _initialStoreRef), "ComponentStore reference changed");
            Assert(context.Components.TryGet(_markerEntity, out CheckpointConfig cfg) && cfg.Index == 42, "old component lost after failed transition");
            ContinuedAfterFailedSwitch = true;
            context.RequestExit();
        }

        public void OnSceneLoaded(IGameContext context, SceneTransitionInfo transition) => SceneLoadedCalls++;
        public void OnShutdown(IGameContext context) { }
    }

    // Comprehensive T01-T10, T14, generator determinism, and 1K/10K scale suite for Spec 0218.
    private static void TestSceneComponentsMatrix()
    {
        // T06: zero-load PE schema read MUST NOT trigger StaticCtorCanaryComponent static constructor.
        string selfAsm = typeof(Program).Assembly.Location;
        GameplaySchemaDocument peSchema = GameplaySchemaReader.ReadFromAssemblyPe(selfAsm);
        Assert(peSchema.Components.Count >= 6, $"expected generated components in PE schema, got {peSchema.Components.Count}");
        Assert(!StaticCtorCanary.Triggered, "T06 violated: GameplaySchemaReader triggered static constructor");

        // Generator determinism snapshot: PE schema matches runtime ExportSchemaJson component names/order.
        var binders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry();
        Assert(binders.TryGet("RuinsAdventure.GameLogic.CheckpointConfig", out _, out _), "CheckpointConfig binder missing");
        Assert(binders.TryGet("Atlantis.Engine.Tests.AllKindsComponent", out _, out _), "AllKindsComponent binder missing");
        Assert(!binders.TryGet("Atlantis.Engine.Tests.NestedStructComponent", out _, out _), "NestedStructComponent must remain runtime-only");

        AssetGuid sceneA = AssetGuid.Parse("21800000-0000-4000-8000-000000000001");
        AssetGuid sceneB = AssetGuid.Parse("21800000-0000-4000-8000-000000000002");
        AssetGuid sceneEmpty = AssetGuid.Parse("21800000-0000-4000-8000-000000000003");
        EntityGuid e1 = EntityGuid.Parse("21800000-0000-4000-8000-000000000101");
        EntityGuid e2 = EntityGuid.Parse("21800000-0000-4000-8000-000000000102");
        EntityGuid eOutside = EntityGuid.Parse("21800000-0000-4000-8000-000000000999");
        AssetGuid assetRef = AssetGuid.Parse("21800000-0000-4000-8000-000000000555");
        var sceneAEntities = new HashSet<EntityGuid> { e1, e2 };

        // T02 & T05: multi-component on e1 + forward EntityGuid ref e1 -> e2 + second CheckpointConfig on e2 + all v1 kinds.
        string shuffledJson = $@"{{
          ""entities"": [
            {{
              ""components"": [
                {{ ""fields"": {{ ""RespawnOffset"": [-0.0, 0.5, -1.25], ""Index"": 1 }}, ""type"": ""RuinsAdventure.GameLogic.CheckpointConfig"" }}
              ],
              ""entity"": ""{e2.ToString().ToUpperInvariant()}""
            }},
            {{
              ""entity"": ""{e1}"",
              ""components"": [
                {{ ""type"": ""RuinsAdventure.GameLogic.CheckpointConfig"", ""fields"": {{ ""Index"": 0, ""RespawnOffset"": [0, -0.05, 0] }} }},
                {{
                  ""type"": ""Atlantis.Engine.Tests.AllKindsComponent"",
                  ""fields"": {{
                    ""Mode"": 2, ""RefAsset"": ""{assetRef}"", ""RefEntity"": ""{e2}"",
                    ""Q"": [0, 0, 0, 1], ""V4"": [1, 2, 3, 4], ""V3"": [-0.0, 2.5, -3.5], ""V2"": [0.25, -0.75],
                    ""F64"": 3.141592653589793, ""F32"": -0.125,
                    ""U64"": 18446744073709551615, ""I64"": -9223372036854775808,
                    ""U32"": 4294967295, ""I32"": -2147483648,
                    ""U16"": 65535, ""I16"": -32768, ""U8"": 255, ""I8"": -128
                  }}
                }}
              ]
            }}
          ],
          ""scene"": ""{sceneA}"",
          ""schema"": ""atlantis.scene_components/1""
        }}";

        SceneComponentParseResult okRes = SceneComponents.ParseAndValidate(shuffledJson, "gameplay/scenes/a.components.json", peSchema, sceneAEntities, sceneA);
        Assert(okRes.IsOk, $"T02 valid document rejected: {string.Join("; ", okRes.Diagnostics)}");
        PreparedSceneComponents prep = SceneComponents.PrepareFromDocument(okRes.Document!, binders);
        Assert(prep.IsOk && prep.EntityCount == 2 && prep.ComponentCount == 3, "T02 prepare counts mismatch");
        var boundStore = new ComponentStore();
        prep.CommitTo(boundStore);
        Assert(boundStore.TryGet(e1, out CheckpointConfig c1) && c1.Index == 0 && MathF.Abs(c1.RespawnOffset.Y - (-0.05f)) < 1e-6f, "T02 e1 CheckpointConfig mismatch");
        Assert(boundStore.TryGet(e2, out CheckpointConfig c2) && c2.Index == 1 && c2.RespawnOffset == new Vector3(0.0f, 0.5f, -1.25f), "T02 e2 CheckpointConfig mismatch");
        Assert(boundStore.TryGet(e1, out AllKindsComponent ak) && ak.I8 == sbyte.MinValue && ak.U8 == byte.MaxValue &&
               ak.I16 == short.MinValue && ak.U16 == ushort.MaxValue && ak.I32 == int.MinValue && ak.U32 == uint.MaxValue &&
               ak.I64 == long.MinValue && ak.U64 == ulong.MaxValue && ak.RefEntity == e2 && ak.RefAsset == assetRef &&
               ak.Mode == SampleComponentMode.Locked, "T02 AllKindsComponent boundary values mismatch");

        // Spec 0227 R4: direct streaming PrepareFromUtf8 matches ParseAndValidate + PrepareFromDocument on shuffled input.
        PreparedSceneComponents directPrep = SceneComponents.PrepareFromUtf8(
            Encoding.UTF8.GetBytes(shuffledJson), "gameplay/scenes/a.components.json", sceneAEntities, binders, sceneA);
        Assert(directPrep.IsOk && directPrep.EntityCount == 2 && directPrep.ComponentCount == 3,
            $"PrepareFromUtf8 failed: {string.Join("; ", directPrep.Diagnostics)}");
        var directStore = new ComponentStore();
        directPrep.CommitTo(directStore);
        Assert(directStore.TryGet(e1, out CheckpointConfig dc1) && dc1.Index == c1.Index && dc1.RespawnOffset == c1.RespawnOffset &&
               directStore.TryGet(e2, out CheckpointConfig dc2) && dc2.Index == c2.Index && dc2.RespawnOffset == c2.RespawnOffset &&
               directStore.TryGet(e1, out AllKindsComponent dak) && dak.U64 == ak.U64 && dak.RefEntity == ak.RefEntity && dak.RefAsset == ak.RefAsset,
            "PrepareFromUtf8 bound values diverged from PrepareFromDocument");

        // T05 entity reference collection.
        var refs = SceneComponents.CollectEntityReferences(okRes.Document!, "gameplay/scenes/a.components.json");
        Assert(refs.Count == 1 && refs[0].OwnerEntity == e1 && refs[0].FieldName == "RefEntity" && refs[0].TargetEntity == e2, "T05 entity ref mismatch");

        // T03: locale & order canonical determinism (dot vs comma decimal separator + double round-trip byte equality, -0 normalized to 0).
        var savedCulture = System.Globalization.CultureInfo.CurrentCulture;
        string canonDot, canonComma, canonTwice;
        try
        {
            var commaCulture = (System.Globalization.CultureInfo)System.Globalization.CultureInfo.InvariantCulture.Clone();
            commaCulture.NumberFormat.NumberDecimalSeparator = ",";
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
            canonDot = SceneComponents.WriteCanonicalJson(okRes.Document!);
            System.Globalization.CultureInfo.CurrentCulture = commaCulture;
            canonComma = SceneComponents.WriteCanonicalJson(okRes.Document!);
            SceneComponentParseResult reparsed = SceneComponents.ParseAndValidate(canonComma, "a.json", peSchema, sceneAEntities, sceneA);
            Assert(reparsed.IsOk, "T03 reparsing canonical JSON failed");
            canonTwice = SceneComponents.WriteCanonicalJson(reparsed.Document!);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = savedCulture;
        }
        Assert(canonDot == canonComma && canonDot == canonTwice, "T03 canonical JSON must be locale- and order-invariant");
        Assert(!canonDot.Contains("[-0,", StringComparison.Ordinal), "T03 negative zero in vector must normalize to 0");

        // T04 & T05 negative validation matrix (GSC001 - GSC005).
        void ExpectCode(string label, string badJson, string code, string? ptrPart = null)
        {
            SceneComponentParseResult r = SceneComponents.ParseAndValidate(badJson, "bad.json", peSchema, sceneAEntities, sceneA);
            Assert(!r.IsOk, $"T04({label}) unexpectedly succeeded");
            bool found = false;
            foreach (var d in r.Diagnostics)
            {
                if (d.Code == code && (ptrPart is null || (d.Pointer?.Contains(ptrPart, StringComparison.Ordinal) ?? false)))
                {
                    found = true;
                    break;
                }
            }
            Assert(found, $"T04({label}) expected {code}({ptrPart}), got: {string.Join("; ", r.Diagnostics)}");
        }

        ExpectCode("duplicate-key", $"{{\"schema\":\"atlantis.scene_components/1\",\"scene\":\"{sceneA}\",\"scene\":\"{sceneA}\",\"entities\":[]}}", "GSC001");
        ExpectCode("comment", $"/* c */ {{\"schema\":\"atlantis.scene_components/1\",\"scene\":\"{sceneA}\",\"entities\":[]}}", "GSC001");
        ExpectCode("trailing-comma", $"{{\"schema\":\"atlantis.scene_components/1\",\"scene\":\"{sceneA}\",\"entities\":[],}}", "GSC001");
        ExpectCode("future-schema", $"{{\"schema\":\"atlantis.scene_components/99\",\"scene\":\"{sceneA}\",\"entities\":[]}}", "GSC001");
        ExpectCode("unknown-root-prop", $"{{\"schema\":\"atlantis.scene_components/1\",\"scene\":\"{sceneA}\",\"entities\":[],\"extra\":1}}", "GSC001");
        ExpectCode("wrong-scene-guid", $"{{\"schema\":\"atlantis.scene_components/1\",\"scene\":\"{sceneB}\",\"entities\":[]}}", "GSC002");
        ExpectCode("unknown-entity", $"{{\"schema\":\"atlantis.scene_components/1\",\"scene\":\"{sceneA}\",\"entities\":[{{\"entity\":\"{eOutside}\",\"components\":[]}}]}}", "GSC002");
        ExpectCode("dup-entity", $"{{\"schema\":\"atlantis.scene_components/1\",\"scene\":\"{sceneA}\",\"entities\":[{{\"entity\":\"{e1}\",\"components\":[]}},{{\"entity\":\"{e1}\",\"components\":[]}}]}}", "GSC003");
        ExpectCode("dup-component", $"{{\"schema\":\"atlantis.scene_components/1\",\"scene\":\"{sceneA}\",\"entities\":[{{\"entity\":\"{e1}\",\"components\":[{{\"type\":\"RuinsAdventure.GameLogic.CheckpointConfig\",\"fields\":{{\"Index\":0,\"RespawnOffset\":[0,0,0]}}}},{{\"type\":\"RuinsAdventure.GameLogic.CheckpointConfig\",\"fields\":{{\"Index\":1,\"RespawnOffset\":[0,0,0]}}}}]}}]}}", "GSC003");
        ExpectCode("unknown-type", $"{{\"schema\":\"atlantis.scene_components/1\",\"scene\":\"{sceneA}\",\"entities\":[{{\"entity\":\"{e1}\",\"components\":[{{\"type\":\"No.Such.Type\",\"fields\":{{}}}}]}}]}}", "GSC004");
        ExpectCode("nested-struct", $"{{\"schema\":\"atlantis.scene_components/1\",\"scene\":\"{sceneA}\",\"entities\":[{{\"entity\":\"{e1}\",\"components\":[{{\"type\":\"Atlantis.Engine.Tests.NestedStructComponent\",\"fields\":{{\"Inner\":0}}}}]}}]}}", "GSC004");
        ExpectCode("missing-field", $"{{\"schema\":\"atlantis.scene_components/1\",\"scene\":\"{sceneA}\",\"entities\":[{{\"entity\":\"{e1}\",\"components\":[{{\"type\":\"RuinsAdventure.GameLogic.CheckpointConfig\",\"fields\":{{\"Index\":0}}}}]}}]}}", "GSC005", "RespawnOffset");
        ExpectCode("unknown-field", $"{{\"schema\":\"atlantis.scene_components/1\",\"scene\":\"{sceneA}\",\"entities\":[{{\"entity\":\"{e1}\",\"components\":[{{\"type\":\"RuinsAdventure.GameLogic.CheckpointConfig\",\"fields\":{{\"Index\":0,\"RespawnOffset\":[0,0,0],\"Extra\":1}}}}]}}]}}", "GSC005", "Extra");
        ExpectCode("float-as-int", $"{{\"schema\":\"atlantis.scene_components/1\",\"scene\":\"{sceneA}\",\"entities\":[{{\"entity\":\"{e1}\",\"components\":[{{\"type\":\"RuinsAdventure.GameLogic.CheckpointConfig\",\"fields\":{{\"Index\":1.5,\"RespawnOffset\":[0,0,0]}}}}]}}]}}", "GSC005", "Index");
        ExpectCode("overflow-int", $"{{\"schema\":\"atlantis.scene_components/1\",\"scene\":\"{sceneA}\",\"entities\":[{{\"entity\":\"{e1}\",\"components\":[{{\"type\":\"RuinsAdventure.GameLogic.CheckpointConfig\",\"fields\":{{\"Index\":99999999999999,\"RespawnOffset\":[0,0,0]}}}}]}}]}}", "GSC005", "Index");
        ExpectCode("short-vec3", $"{{\"schema\":\"atlantis.scene_components/1\",\"scene\":\"{sceneA}\",\"entities\":[{{\"entity\":\"{e1}\",\"components\":[{{\"type\":\"RuinsAdventure.GameLogic.CheckpointConfig\",\"fields\":{{\"Index\":0,\"RespawnOffset\":[1,2]}}}}]}}]}}", "GSC005", "RespawnOffset");
        ExpectCode("nonfinite-float", $"{{\"schema\":\"atlantis.scene_components/1\",\"scene\":\"{sceneA}\",\"entities\":[{{\"entity\":\"{e1}\",\"components\":[{{\"type\":\"RuinsAdventure.GameLogic.CheckpointConfig\",\"fields\":{{\"Index\":0,\"RespawnOffset\":[1e40,0,0]}}}}]}}]}}", "GSC005", "RespawnOffset");
        ExpectCode("cross-scene-ref", shuffledJson.Replace($"\"RefEntity\": \"{e2}\"", $"\"RefEntity\": \"{eOutside}\""), "GSC002", "RefEntity");
        ExpectCode("dup-key-in-skipped-unknown", $"{{\"schema\":\"atlantis.scene_components/1\",\"scene\":\"{sceneA}\",\"extra\":{{\"k\":1,\"k\":2}},\"entities\":[]}}", "GSC001", "/extra/k");
        PreparedSceneComponents directFail = SceneComponents.PrepareFromUtf8(
            Encoding.UTF8.GetBytes($"{{\"schema\":\"atlantis.scene_components/1\",\"scene\":\"{sceneA}\",\"entities\":[{{\"entity\":\"{e1}\",\"components\":[{{\"type\":\"RuinsAdventure.GameLogic.CheckpointConfig\",\"fields\":{{\"Index\":0}}}}]}}]}}"),
            "bad.json", sceneAEntities, binders, sceneA);
        Assert(!directFail.IsOk && directFail.Diagnostics.Count > 0 && directFail.Diagnostics[0].Code == "GSC005",
            "PrepareFromUtf8 must fail atomically with GSC005 on missing field");

        // T01, T07, T08, T09, T10, T14 lifecycle tests via ReplayRunner.
        string tmpRoot = Path.Combine(Path.GetTempPath(), $"atlantis_sc_matrix_{Environment.ProcessId}_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(tmpRoot, "gameplay", "scenes"));
            string sidecarA = $"{{\"schema\":\"atlantis.scene_components/1\",\"scene\":\"{sceneA}\",\"entities\":[{{\"entity\":\"{e1}\",\"components\":[{{\"type\":\"RuinsAdventure.GameLogic.CheckpointConfig\",\"fields\":{{\"Index\":7,\"RespawnOffset\":[0,1,0]}}}}]}}]}}";
            string sidecarB = $"{{\"schema\":\"atlantis.scene_components/1\",\"scene\":\"{sceneB}\",\"entities\":[{{\"entity\":\"{e2}\",\"components\":[{{\"type\":\"RuinsAdventure.GameLogic.CheckpointConfig\",\"fields\":{{\"Index\":9,\"RespawnOffset\":[0,2,0]}}}}]}}]}}";
            string pathA = Path.Combine(tmpRoot, "gameplay", "scenes", $"{sceneA}.components.json");
            string pathB = Path.Combine(tmpRoot, "gameplay", "scenes", $"{sceneB}.components.json");
            byte[] bytesA = Encoding.UTF8.GetBytes(sidecarA);
            byte[] bytesB = Encoding.UTF8.GetBytes(sidecarB);
            File.WriteAllBytes(pathA, bytesA);
            File.WriteAllBytes(pathB, bytesB);
            var used = new[] { "RuinsAdventure.GameLogic.CheckpointConfig" };
            Assert(binders.TryComputeSchemaSignature(used, out string sig, out _), "sig failed");

            var manifest = new SceneComponentsManifest(
                SceneComponentsManifest.SchemaId, sig, used,
                new[]
                {
                    new SceneComponentsManifestScene(sceneA, $"gameplay/scenes/{sceneA}.components.json", SceneComponents.ComputeSha256Hex(bytesA), new[] { new SceneManifestEntityEntry(e1, TransformData.Identity) }),
                    new SceneComponentsManifestScene(sceneB, $"gameplay/scenes/{sceneB}.components.json", SceneComponents.ComputeSha256Hex(bytesB), new[] { new SceneManifestEntityEntry(e2, TransformData.Identity) }),
                    new SceneComponentsManifestScene(sceneEmpty, null, null, Array.Empty<SceneManifestEntityEntry>()),
                });

            // T01: legacy run without manifest works with empty store.
            var legacyMod = new MatrixLifecycleModule(e1, e2, sceneB, sceneEmpty, mode: 0);
            ReplayRunner.RunHeadless(legacyMod, new MockWorld(), new InputReplay(sceneA, 1f / 60f, 3, Array.Empty<InputReplayEvent>()));
            Assert(legacyMod.StartSawEmpty, "T01 legacy must start with empty store");

            // T09: mutate + runtime component -> ReloadCurrentScene restores Index=7 & clears runtime comp -> switch to empty clears all.
            var restartMod = new MatrixLifecycleModule(e1, e2, sceneB, sceneEmpty, mode: 1);
            var restartScenes = new HeadlessSceneManager(sceneA, new[] { sceneB, sceneEmpty });
            ReplayRunner.RunHeadless(restartMod, new MockWorld(), new InputReplay(sceneA, 1f / 60f, 6, Array.Empty<InputReplayEvent>()),
                scenes: restartScenes, componentsManifest: manifest, componentsRootDirectory: tmpRoot, componentBinders: binders);
            Assert(restartMod.VerifiedRestartAndClear, "T09 restart/clear verification failed");

            // T08a: injected native swap failure preserves Scene A, Generation, and ComponentStore.
            var swapFailMod = new MatrixLifecycleModule(e1, e2, sceneB, sceneEmpty, mode: 2);
            var swapFailScenes = new HeadlessSceneManager(sceneA, new[] { sceneB, sceneEmpty });
            using (var swErr = new StringWriter())
            {
                ReplayRunner.RunHeadless(swapFailMod, new MockWorld(), new InputReplay(sceneA, 1f / 60f, 5, Array.Empty<InputReplayEvent>()),
                    scenes: swapFailScenes, componentsManifest: manifest, componentsRootDirectory: tmpRoot, componentBinders: binders,
                    errorWriter: swErr, sceneSwapHook: _ => false);
                Assert(swapFailMod.VerifiedRollback, "T08 swap-failure rollback failed");
                Assert(swErr.ToString().Contains("GSC007", StringComparison.Ordinal), "T08 missing GSC007");
            }

            // T08b: corrupted target sidecar B preserves Scene A, Generation, and ComponentStore.
            File.WriteAllText(pathB, "{corrupt", Encoding.UTF8);
            var prepFailMod = new MatrixLifecycleModule(e1, e2, sceneB, sceneEmpty, mode: 2);
            var prepFailScenes = new HeadlessSceneManager(sceneA, new[] { sceneB, sceneEmpty });
            using (var swErr = new StringWriter())
            {
                ReplayRunner.RunHeadless(prepFailMod, new MockWorld(), new InputReplay(sceneA, 1f / 60f, 5, Array.Empty<InputReplayEvent>()),
                    scenes: prepFailScenes, componentsManifest: manifest, componentsRootDirectory: tmpRoot, componentBinders: binders,
                    errorWriter: swErr);
                Assert(prepFailMod.VerifiedRollback, "T08 corrupt-target rollback failed");
                Assert(swErr.ToString().Contains("GSC007", StringComparison.Ordinal), "T08 corrupt-target missing GSC007");
            }

            // T07: startup on corrupted Scene B refuses before OnStart.
            var startupFailMod = new StartupGuardProbeModule();
            bool threwStartup = false;
            try
            {
                ReplayRunner.RunHeadless(startupFailMod, new MockWorld(), new InputReplay(sceneB, 1f / 60f, 2, Array.Empty<InputReplayEvent>()),
                    scenes: new HeadlessSceneManager(sceneB), componentsManifest: manifest, componentsRootDirectory: tmpRoot, componentBinders: binders);
            }
            catch (InvalidDataException ex)
            {
                threwStartup = ex.Message.Contains("GSC006", StringComparison.Ordinal);
            }
            Assert(threwStartup && !startupFailMod.StartCalled, "T07 startup corruption must throw GSC006 before OnStart");

            // Restore B for T10 & T14.
            File.WriteAllBytes(pathB, bytesB);

            // T10: exception thrown inside OnSceneLoaded after commit propagates cleanly.
            var throwCbMod = new MatrixLifecycleModule(e1, e2, sceneB, sceneEmpty, mode: 3);
            bool caughtUserBoom = false;
            try
            {
                ReplayRunner.RunHeadless(throwCbMod, new MockWorld(), new InputReplay(sceneA, 1f / 60f, 4, Array.Empty<InputReplayEvent>()),
                    scenes: new HeadlessSceneManager(sceneA, new[] { sceneB }), componentsManifest: manifest, componentsRootDirectory: tmpRoot, componentBinders: binders);
            }
            catch (InvalidOperationException ex)
            {
                caughtUserBoom = ex.Message.Contains("IntentionalOnSceneLoadedBoom", StringComparison.Ordinal);
            }
            Assert(caughtUserBoom, "T10 post-commit user exception must propagate");

            // T14: 100x scene switch stability + steady-state zero-alloc check.
            var loopMod = new MatrixLifecycleModule(e1, e2, sceneB, sceneEmpty, mode: 4);
            var loopScenes = new HeadlessSceneManager(sceneA, new[] { sceneB, sceneEmpty });
            ReplayRunner.RunHeadless(loopMod, new MockWorld(), new InputReplay(sceneA, 1f / 60f, 110, Array.Empty<InputReplayEvent>()),
                scenes: loopScenes, componentsManifest: manifest, componentsRootDirectory: tmpRoot, componentBinders: binders);
            Assert(loopMod.SwitchCount == 100 && loopMod.SteadyTickAllocBytes == 0,
                $"T14 expected 100 switches and 0 steady-tick allocs, got switches={loopMod.SwitchCount} alloc={loopMod.SteadyTickAllocBytes}");

            // Scale measurement report: 1K and 10K component instances (Spec 0218 Verification Plan).
            foreach (int n in new[] { 1000, 10000 })
            {
                var scaleEnts = new HashSet<EntityGuid>(n);
                var sb = new StringBuilder(n * 160);
                sb.Append("{\"schema\":\"atlantis.scene_components/1\",\"scene\":\"").Append(sceneA).Append("\",\"entities\":[");
                for (int i = 0; i < n; ++i)
                {
                    if (i > 0) sb.Append(',');
                    EntityGuid eg = EntityGuid.Parse($"21810000-0000-4000-8000-{i + 1:x12}");
                    scaleEnts.Add(eg);
                    sb.Append("{\"entity\":\"").Append(eg).Append("\",\"components\":[{\"type\":\"RuinsAdventure.GameLogic.CheckpointConfig\",\"fields\":{\"Index\":").Append(i).Append(",\"RespawnOffset\":[0,0.25,0]}}]}");
                }
                sb.Append("]}");
                string payload = sb.ToString();
                var swParse = Stopwatch.StartNew();
                SceneComponentParseResult pr = SceneComponents.ParseAndValidate(payload, $"scale_{n}.json", peSchema, scaleEnts, sceneA);
                swParse.Stop();
                Assert(pr.IsOk, $"scale {n} parse failed");
                long memBefore = GC.GetTotalMemory(false);
                PreparedSceneComponents sp = SceneComponents.PrepareFromDocument(pr.Document!, binders);
                long memDelta = Math.Max(0L, GC.GetTotalMemory(false) - memBefore);
                Assert(sp.IsOk && sp.ComponentCount == n, $"scale {n} bind failed");
                Console.WriteLine($"[Spec0218 Scale] count={n} bytes={Encoding.UTF8.GetByteCount(payload)} parseMs={swParse.Elapsed.TotalMilliseconds:F2} bindMs={sp.PrepareMs:F2} memDeltaBytes={memDelta}");
            }
        }
        finally
        {
            try { Directory.Delete(tmpRoot, recursive: true); } catch { }
        }
    }

    private sealed class MatrixLifecycleModule : IGameModule
    {
        private readonly EntityGuid _e1, _e2;
        private readonly AssetGuid _sceneB, _sceneEmpty;
        private readonly int _mode;
        private ComponentStore? _storeRef;
        private AssetGuid _startScene;
        private ulong _startGen;
        private int _step;
        public bool StartSawEmpty { get; private set; }
        public bool VerifiedRestartAndClear { get; private set; }
        public bool VerifiedRollback { get; private set; }
        public int SwitchCount { get; private set; }
        public long SteadyTickAllocBytes { get; private set; }

        public MatrixLifecycleModule(EntityGuid e1, EntityGuid e2, AssetGuid sceneB, AssetGuid sceneEmpty, int mode)
        {
            _e1 = e1; _e2 = e2; _sceneB = sceneB; _sceneEmpty = sceneEmpty; _mode = mode;
        }

        public void OnStart(IGameContext context)
        {
            _storeRef = context.Components;
            _startScene = context.Scenes.CurrentSceneGuid;
            _startGen = context.Scenes.SceneGeneration;
            StartSawEmpty = context.Components.Count<CheckpointConfig>() == 0;
            if (_mode >= 1)
            {
                Assert(context.Components.TryGet(_e1, out CheckpointConfig c) && c.Index == 7, "OnStart missing initial bound component");
            }
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            _step++;
            if (_mode == 1)
            {
                if (_step == 1)
                {
                    context.Components.Set(_e1, new CheckpointConfig { Index = 99, RespawnOffset = Vector3.Zero });
                    context.Components.Set(_e1, new AdventureProgress { RetryCount = 5 });
                    context.Scenes.ReloadCurrentScene();
                }
                else if (_step == 2)
                {
                    Assert(ReferenceEquals(context.Components, _storeRef), "T09 store identity changed on reload");
                    Assert(context.Components.TryGet(_e1, out CheckpointConfig c) && c.Index == 7, "T09 reload must restore Index=7");
                    Assert(!context.Components.Has<AdventureProgress>(_e1), "T09 reload must clear runtime-only components");
                    context.Scenes.LoadScene(_sceneEmpty);
                }
                else if (_step == 3)
                {
                    Assert(context.Components.Count<CheckpointConfig>() == 0, "T09 empty scene must have 0 components");
                    VerifiedRestartAndClear = true;
                }
            }
            else if (_mode == 2)
            {
                if (_step == 1) context.Scenes.LoadScene(_sceneB);
                else if (_step == 2)
                {
                    Assert(context.Scenes.CurrentSceneGuid == _startScene && context.Scenes.SceneGeneration == _startGen, "T08 scene/gen mutated");
                    Assert(ReferenceEquals(context.Components, _storeRef), "T08 store ref mutated");
                    Assert(context.Components.TryGet(_e1, out CheckpointConfig c) && c.Index == 7, "T08 old component lost");
                    VerifiedRollback = true;
                }
            }
            else if (_mode == 3 && _step == 1)
            {
                context.Scenes.LoadScene(_sceneB);
            }
            else if (_mode == 4)
            {
                if (SwitchCount < 100)
                {
                    context.Scenes.LoadScene(SwitchCount % 2 == 0 ? _sceneB : _startScene);
                }
                else if (_step == 105)
                {
                    long b = GC.GetTotalAllocatedBytes(false);
                    _ = context.Components.TryGet(_e1, out CheckpointConfig _);
                    SteadyTickAllocBytes = Math.Max(0L, GC.GetTotalAllocatedBytes(false) - b);
                }
            }
        }

        public void OnSceneLoaded(IGameContext context, SceneTransitionInfo transition)
        {
            if (_mode == 2) Assert(false, "T08 OnSceneLoaded must not run on failed switch");
            if (_mode == 3) throw new InvalidOperationException("IntentionalOnSceneLoadedBoom");
            if (_mode == 4) SwitchCount++;
        }

        public void OnShutdown(IGameContext context) { }
    }

    private sealed class ScriptedHeadlessContext : IGameContext
    {
        private readonly float _fixedDt;
        public ScriptedHeadlessContext(IWorldView world, IAnimationView animations, IHudView hud, IAudioView audio,
            ISceneManager scenes, ISaveStore saves, IInputState input, IInputActions actions, ComponentStore components, float fixedDt)
        {
            World = world; Animations = animations; Hud = hud; Audio = audio;
            Scenes = scenes; Saves = saves; Input = input; Actions = actions; Components = components; _fixedDt = fixedDt;
        }
        public IWorldView World { get; }
        public IEntityCommands Commands { get; } = new NoOpEntityCommands();
        public IAnimationView Animations { get; }
        public IHudView Hud { get; }
        public IAudioView Audio { get; }
        public ISceneManager Scenes { get; }
        public ISaveStore Saves { get; }
        public IInputState Input { get; }
        public IInputActions Actions { get; }
        public ComponentStore Components { get; }
        public ulong TickCount { get; set; }
        public double ElapsedFixedTime => TickCount * (double)_fixedDt;
        public float InterpolationAlpha => 0.0f;
        public bool ExitRequested { get; private set; }
        public void RequestExit() => ExitRequested = true;
        public void LogInfo(string message) { }
        public void LogError(string message) { }
    }

    private sealed class NoOpEntityCommands : IEntityCommands
    {
        private ulong _seq = 1;
        public EntityGuid Spawn(TransformData transform, AssetGuid? meshAsset = null, AssetGuid? materialAsset = null, bool active = true) =>
            EntityGuid.Parse($"21900000-0000-4000-8000-{_seq++:x12}");
        public EntityGuid Spawn(EntityGuid explicitGuid, TransformData transform, AssetGuid? meshAsset = null, AssetGuid? materialAsset = null, bool active = true) =>
            explicitGuid;
        public void Destroy(EntityGuid entity) { }
        public void Destroy(EntityRef entity) { }
        public void SetActive(EntityGuid entity, bool active) { }
        public void SetActive(EntityRef entity, bool active) { }
        public void SetComponent<T>(EntityGuid entity, in T value) where T : unmanaged { }
        public void RemoveComponent<T>(EntityGuid entity) where T : unmanaged { }
    }

    private sealed class RuinsCrystalActiveObserver : IGameModule
    {
        private readonly RuinsAdventureModule _inner;
        public RuinsCrystalActiveObserver(RuinsAdventureModule inner) => _inner = inner;
        public bool VerifiedAllInactiveAtVictory { get; private set; }
        public bool VerifiedAllActiveAfterRestart { get; private set; }
        public bool VerifiedVfxLoaded { get; private set; }
        public ulong MaxObservedVfxTicksStepped { get; private set; }
        public ulong MaxObservedVfxCumulativeParticleTicks { get; private set; }

        public void OnStart(IGameContext context)
        {
            _inner.OnStart(context);
            VerifiedVfxLoaded = _inner.VfxPackageLoaded && _inner.VfxLoadedEffectCount == 6;
        }
        public void OnSceneLoaded(IGameContext context, SceneTransitionInfo transition) => _inner.OnSceneLoaded(context, transition);
        public void OnShutdown(IGameContext context)
        {
            VfxStats st = context.Vfx.GetStats();
            if (st.TotalTicksStepped > MaxObservedVfxTicksStepped) MaxObservedVfxTicksStepped = st.TotalTicksStepped;
            if (st.CumulativeParticleTicks > MaxObservedVfxCumulativeParticleTicks) MaxObservedVfxCumulativeParticleTicks = st.CumulativeParticleTicks;
            _inner.OnShutdown(context);
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            if (_inner.Screen == AdventureScreen.Victory && _inner.VictoriesCount == 1 && !VerifiedAllInactiveAtVictory)
            {
                VfxStats vst = context.Vfx.GetStats();
                if (vst.TotalTicksStepped > MaxObservedVfxTicksStepped) MaxObservedVfxTicksStepped = vst.TotalTicksStepped;
                if (vst.CumulativeParticleTicks > MaxObservedVfxCumulativeParticleTicks) MaxObservedVfxCumulativeParticleTicks = vst.CumulativeParticleTicks;
                for (int i = 0; i < RuinsAdventureLevel.TotalCrystals; ++i)
                {
                    EntityGuid c = RuinsAdventureLevel.CrystalEntities[i];
                    Assert(!context.World.IsActive(c), $"live crystal {i} must be inactive at Victory");
                    Assert(MathF.Abs(context.World.GetTransform(c).Position.Y - RuinsAdventureLevel.CrystalY) < 1e-4f,
                        $"live crystal {i} Y must remain {RuinsAdventureLevel.CrystalY}");
                }
                VerifiedAllInactiveAtVictory = true;
            }
            if (_inner.Screen == AdventureScreen.Playing && _inner.CleanRestartsCount == 1 && !VerifiedAllActiveAfterRestart)
            {
                for (int i = 0; i < RuinsAdventureLevel.TotalCrystals; ++i)
                {
                    EntityGuid c = RuinsAdventureLevel.CrystalEntities[i];
                    Assert(context.World.IsActive(c), $"live crystal {i} must be active after Play Again");
                    Assert(MathF.Abs(context.World.GetTransform(c).Position.Y - RuinsAdventureLevel.CrystalY) < 1e-4f,
                        $"live crystal {i} Y must remain {RuinsAdventureLevel.CrystalY}");
                }
                VerifiedAllActiveAfterRestart = true;
            }
            _inner.OnFixedTick(context, fixedDeltaTime);
        }
    }

    // Spec 0219 R3/R4: headless verification of Spawn, Destroy, SetActive, generation checks, FIFO order, scene discard, and 0 steady allocs.
    private static void TestEntityLifecycleHeadless()
    {
        AssetGuid sceneA = AssetGuid.Parse("21900000-0000-4000-8000-00000000aaaa");
        AssetGuid sceneB = AssetGuid.Parse("21900000-0000-4000-8000-00000000bbbb");
        EntityGuid cameraGuid = EntityGuid.Parse("21900000-0000-4000-8000-00000000ca01");

        var world = new HeadlessWorldView();
        world.SeedEntity(cameraGuid, TransformData.Identity, active: true, isActiveCamera: true);
        var comps = new ComponentStore();
        var scenes = new HeadlessSceneManager(sceneA, new[] { sceneB });
        var mod = new HeadlessLifecycleTestModule(cameraGuid, sceneB);
        var replay = new InputReplay(sceneA, 1.0f / 60.0f, 10UL, Array.Empty<InputReplayEvent>());

        ulong ticks = ReplayRunner.RunHeadless(mod, world, replay, components: comps, scenes: scenes);
        Assert(ticks == 10UL && mod.PassedAllPhases, $"entity-lifecycle-headless failed: ticks={ticks} passed={mod.PassedAllPhases}");

        // Verify steady-state empty command queue performs negligible/zero per-tick allocations.
        var emptyWorld = new HeadlessWorldView();
        var emptyMod = new EmptyLifecycleTickModule();
        var warmupReplay = new InputReplay(sceneA, 1.0f / 60.0f, 4UL, Array.Empty<InputReplayEvent>());
        ReplayRunner.RunHeadless(emptyMod, emptyWorld, warmupReplay);
        var steadyReplay = new InputReplay(sceneA, 1.0f / 60.0f, 120UL, Array.Empty<InputReplayEvent>());
        var steadyWorld = new HeadlessWorldView();
        var steadyComps = new ComponentStore();
        var steadyScenes = new HeadlessSceneManager(sceneA);
        var steadyHud = new HeadlessHudView();
        var steadyAnim = new HeadlessAnimationView();
        var steadyAudio = new HeadlessAudioView();
        var steadySaves = new MemorySaveStore();
        var steadyActions = new InputActionMap();
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        ReplayRunner.RunHeadless(emptyMod, steadyWorld, steadyReplay, steadyActions, steadyComps, steadyAnim, steadyHud, steadyAudio, steadyScenes, steadySaves);
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert(allocAfter - allocBefore < 4096, $"excessive empty-queue headless allocation: {allocAfter - allocBefore} bytes");
    }

    private sealed class EmptyLifecycleTickModule : IGameModule
    {
        public void OnStart(IGameContext context) { }
        public void OnFixedTick(IGameContext context, float fixedDeltaTime) { }
        public void OnShutdown(IGameContext context) { }
    }

    private sealed class HeadlessLifecycleTestModule : IGameModule
    {
        private static readonly EntityGuid ExplicitGuid = EntityGuid.Parse("21900000-0000-4000-8000-00000000e001");
        private static readonly EntityGuid FifoGuid = EntityGuid.Parse("21900000-0000-4000-8000-00000000f001");
        private static readonly EntityGuid DiscardedGuid = EntityGuid.Parse("21900000-0000-4000-8000-00000000d001");

        private readonly EntityGuid _cameraGuid;
        private readonly AssetGuid _sceneB;
        private EntityGuid _autoGuid;
        private EntityRef _autoRef1;
        private EntityRef _autoRef2;
        private bool _switchedToB;

        public HeadlessLifecycleTestModule(EntityGuid cameraGuid, AssetGuid sceneB)
        {
            _cameraGuid = cameraGuid;
            _sceneB = sceneB;
        }

        public bool PassedAllPhases { get; private set; }

        public void OnStart(IGameContext context)
        {
            _autoGuid = context.Commands.Spawn(new TransformData(new Vector3(1, 2, 3), Vector3.Zero, Vector3.One));
            Assert(_autoGuid == EntityGuid.Parse("21900000-0000-4000-8000-000000000001"), $"unexpected auto GUID {_autoGuid}");
            Assert(!context.World.Exists(_autoGuid), "Spawn must be deferred until phase boundary flush");
            context.Commands.SetComponent(_autoGuid, new MixedLayoutComponent { Tag = 7, Flags = 3 });
            context.Commands.Spawn(ExplicitGuid, new TransformData(new Vector3(4, 5, 6), Vector3.Zero, Vector3.One), active: false);
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            ulong t = context.TickCount;
            if (t == 0)
            {
                Assert(context.World.Exists(_autoGuid) && context.World.IsActive(_autoGuid), "auto entity must exist and be active after OnStart flush");
                Assert(context.World.GetTransform(_autoGuid).Position == new Vector3(1, 2, 3), "auto entity transform mismatch");
                Assert(context.Components.TryGet(_autoGuid, out MixedLayoutComponent c) && c.Tag == 7 && c.Flags == 3, "deferred SetComponent mismatch");
                Assert(context.World.Exists(ExplicitGuid) && !context.World.IsActive(ExplicitGuid), "explicit entity must start inactive");

                _autoRef1 = context.World.GetRef(_autoGuid);
                Assert(_autoRef1.IsValid && context.World.IsAlive(_autoRef1) && context.World.IsActive(_autoRef1), "EntityRef must be alive & active");
                context.Commands.SetActive(_autoRef1, false);
                context.Commands.SetActive(ExplicitGuid, true);
                context.Commands.Destroy(_cameraGuid);
            }
            else if (t == 1)
            {
                Assert(context.World.IsAlive(_autoRef1) && !context.World.IsActive(_autoRef1), "auto entity must be inactive yet alive");
                Assert(context.World.IsActive(ExplicitGuid), "explicit entity must now be active");
                Assert(context.World.Exists(_cameraGuid), "active camera must refuse destruction");
                context.Commands.Destroy(_autoRef1);
            }
            else if (t == 2)
            {
                Assert(!context.World.Exists(_autoGuid) && !context.World.IsAlive(_autoRef1) && context.World.GetGeneration(_autoGuid) == 0UL,
                    "destroyed entity must be dead with generation 0");
                Assert(!context.Components.Has<MixedLayoutComponent>(_autoGuid), "Destroy must auto-remove ComponentStore entries");
                context.Commands.Spawn(_autoGuid, new TransformData(new Vector3(9, 8, 7), Vector3.Zero, Vector3.One), active: true);
                context.Commands.SetComponent(_autoGuid, new MixedLayoutComponent { Tag = 42, Flags = 9 });
            }
            else if (t == 3)
            {
                _autoRef2 = context.World.GetRef(_autoGuid);
                Assert(_autoRef2.IsValid && _autoRef2.Generation > _autoRef1.Generation, "re-spawn must strictly increment generation");
                Assert(context.World.IsAlive(_autoRef2) && !context.World.IsAlive(_autoRef1), "stale EntityRef must report dead");
                context.Commands.SetActive(_autoRef1, false);
                context.Commands.Destroy(_autoRef1);
                context.Commands.Spawn(FifoGuid, TransformData.Identity, active: true);
                context.Commands.SetComponent(FifoGuid, new MixedLayoutComponent { Tag = 99 });
                context.Commands.SetActive(FifoGuid, false);
                context.Commands.Destroy(FifoGuid);
            }
            else if (t == 4)
            {
                Assert(context.World.IsAlive(_autoRef2) && context.World.IsActive(_autoRef2), "stale EntityRef must not mutate/destroy new entity");
                Assert(context.Components.TryGet(_autoGuid, out MixedLayoutComponent c) && c.Tag == 42, "new entity component must remain intact");
                Assert(!context.World.Exists(FifoGuid) && !context.Components.Has<MixedLayoutComponent>(FifoGuid), "FIFO Spawn->Destroy must leave no residue");

                context.Commands.Spawn(DiscardedGuid, TransformData.Identity);
                context.Scenes.LoadScene(_sceneB);
            }
            else if (t == 5)
            {
                Assert(_switchedToB, "expected OnSceneLoaded for sceneB");
                Assert(!context.World.Exists(DiscardedGuid), "unflushed Spawn before scene switch must be discarded");
                EntityGuid seqReset = context.Commands.Spawn(TransformData.Identity);
                Assert(seqReset == EntityGuid.Parse("21900000-0000-4000-8000-000000000001"),
                    $"expected spawn sequence reset after scene switch, got {seqReset}");
            }
            else if (t == 6)
            {
                Assert(context.World.Exists(EntityGuid.Parse("21900000-0000-4000-8000-000000000001")), "post-switch spawned entity must exist");
                PassedAllPhases = true;
            }
        }

        public void OnSceneLoaded(IGameContext context, SceneTransitionInfo transition)
        {
            if (transition.CurrentSceneGuid == _sceneB) _switchedToB = true;
        }

        public void OnShutdown(IGameContext context) { }
    }

    // Spec 0219 R1-R4: live Vulkan test of Spawn, SetActive, Destroy, ComponentStore auto-cleanup, stale EntityRef, and active-camera refusal.
    private static void TestLiveEntityLifecycle(Dictionary<string, string> opts)
    {
        var mod = new LiveEntityLifecycleModule();
        var hostOpts = new GameHostOptions
        {
            ApplicationName = "Atlantis Live Entity Lifecycle Test",
            CatalogPath = opts["--catalog"],
            SceneGuid = AssetGuid.Parse(opts["--scene-guid"]),
            ShaderManifestPath = opts["--shader-manifest"],
            DefaultEnvironmentPath = opts["--env"],
            DefaultEnvironmentMetaPath = opts["--env-meta"],
            EnableValidationLayers = true,
            MaxFrames = 12,
        };
        using var err = new StringWriter();
        int rc = GameHost.Run(mod, hostOpts, err);
        Assert(rc == GameHost.ExitOk, $"live-entity-lifecycle failed rc={rc}: {err}");
        Assert(mod.PassedAllChecks, "live-entity-lifecycle did not complete all lifecycle checks");
    }

    private sealed class LiveEntityLifecycleModule : IGameModule
    {
        private static readonly EntityGuid ExistingCube = EntityGuid.Parse("05a37f62-c177-43db-a171-5a974592ae42");
        private static readonly EntityGuid ActiveCamera = EntityGuid.Parse("49cb0605-ee2a-4a3b-a0e7-2e1139d11828");
        private static readonly AssetGuid CubeMesh = AssetGuid.Parse("da09198f-d590-44f3-9049-ba5b43fe76cd");
        private static readonly AssetGuid CubeMaterial = AssetGuid.Parse("1542b95d-74b5-48ba-82be-eddbe2843129");

        private EntityGuid _spawnedGuid;
        private EntityRef _ref1;
        private EntityRef _ref2;
        private int _phase;

        public bool PassedAllChecks { get; private set; }

        public void OnStart(IGameContext context)
        {
            Assert(context.World.Exists(ExistingCube) && context.World.IsActive(ExistingCube), "existing cube must be alive and active");
            Assert(context.World.GetGeneration(ExistingCube) >= 1UL, "existing cube must have generation >= 1");
            _spawnedGuid = context.Commands.Spawn(
                new TransformData(new Vector3(0.0f, 2.2f, 0.0f), Vector3.Zero, Vector3.One),
                meshAsset: CubeMesh,
                materialAsset: CubeMaterial,
                active: true);
            Assert(_spawnedGuid == EntityGuid.Parse("21900000-0000-4000-8000-000000000001"), "deterministic auto spawn GUID mismatch");
            context.Commands.SetComponent(_spawnedGuid, new MixedLayoutComponent { Tag = 11 });
            context.Commands.SetActive(ExistingCube, false);
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            _phase++;
            if (_phase == 1)
            {
                Assert(context.World.Exists(_spawnedGuid) && context.World.IsActive(_spawnedGuid), "spawned entity must be alive & active");
                Assert(context.Components.TryGet(_spawnedGuid, out MixedLayoutComponent c) && c.Tag == 11, "spawned component missing");
                Assert(context.World.Exists(ExistingCube) && !context.World.IsActive(ExistingCube), "existing cube must be inactive yet alive");
                _ref1 = context.World.GetRef(_spawnedGuid);
                Assert(_ref1.IsValid && context.World.IsAlive(_ref1), "ref1 must be valid & alive");
                context.Commands.SetActive(_ref1, false);
                context.Commands.SetActive(ExistingCube, true);
                context.Commands.Destroy(ActiveCamera);
            }
            else if (_phase == 2)
            {
                Assert(context.World.IsAlive(_ref1) && !context.World.IsActive(_ref1), "ref1 must be inactive yet alive");
                Assert(context.World.IsActive(ExistingCube), "existing cube must be restored active");
                Assert(context.World.Exists(ActiveCamera), "active camera destroy must be refused");
                context.Commands.Destroy(_ref1);
            }
            else if (_phase == 3)
            {
                Assert(!context.World.Exists(_spawnedGuid) && !context.World.IsAlive(_ref1), "destroyed entity must be dead");
                Assert(!context.Components.Has<MixedLayoutComponent>(_spawnedGuid), "Destroy must auto-remove ComponentStore entries on live host");
                context.Commands.Spawn(
                    _spawnedGuid,
                    new TransformData(new Vector3(0.5f, 2.5f, 0.0f), Vector3.Zero, Vector3.One),
                    meshAsset: CubeMesh,
                    materialAsset: CubeMaterial,
                    active: true);
                context.Commands.SetComponent(_spawnedGuid, new MixedLayoutComponent { Tag = 77 });
            }
            else if (_phase == 4)
            {
                _ref2 = context.World.GetRef(_spawnedGuid);
                Assert(_ref2.IsValid && _ref2.Generation > _ref1.Generation, "re-spawn must strictly increment native generation");
                Assert(!context.World.IsAlive(_ref1) && context.World.IsAlive(_ref2), "stale ref1 must not match ref2");
                context.Commands.SetActive(_ref1, false);
                context.Commands.Destroy(_ref1);
            }
            else if (_phase == 5)
            {
                Assert(context.World.IsAlive(_ref2) && context.World.IsActive(_ref2), "stale ref1 must not mutate or destroy ref2 on live host");
                Assert(context.Components.TryGet(_spawnedGuid, out MixedLayoutComponent c) && c.Tag == 77, "ref2 component must stay intact");
                PassedAllChecks = true;
                context.RequestExit();
            }
        }

        public void OnShutdown(IGameContext context) { }
    }

    // Spec 0226 R1/R3: standalone TimedRacing headless world, manifest staging, replay generation, and headless/live parity suites.
    private static HeadlessWorldView CreateTimedRacingWorld(string sampleDir)
    {
        var w = new HeadlessWorldView();
        string circuitScene = Path.Combine(sampleDir, "assets", "scenes", "circuit.scene.txt");
        foreach (SceneManifestEntityEntry e in ParseSceneTextEntities(circuitScene))
            w.SeedEntity(e.Guid, e.InitialTransform, isActiveCamera: e.Guid == TimedRacingLevel.CameraEntity);
        return w;
    }

    private static (SceneComponentsManifest Manifest, string RootDir, string ManifestPath) StageTimedRacingManifest(
        string sampleDir, string targetRootDir, string? circuitSidecarOverrideJson = null)
    {
        var binders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry();
        string titleScene = Path.Combine(sampleDir, "assets", "scenes", "title.scene.txt");
        string circuitScene = Path.Combine(sampleDir, "assets", "scenes", "circuit.scene.txt");
        string srcSidecar = Path.Combine(sampleDir, "gameplay", "scenes", "22600000-0000-4000-8000-000000000002.components.json");
        string sidecarText = circuitSidecarOverrideJson ?? File.ReadAllText(srcSidecar, Encoding.UTF8);

        List<SceneManifestEntityEntry> titleEnts = ParseSceneTextEntities(titleScene);
        List<SceneManifestEntityEntry> circuitEnts = ParseSceneTextEntities(circuitScene);

        string relSidecar = "gameplay/scenes/22600000-0000-4000-8000-000000000002.components.json";
        string dstSidecar = Path.Combine(targetRootDir, "gameplay", "scenes", "22600000-0000-4000-8000-000000000002.components.json");
        Directory.CreateDirectory(Path.GetDirectoryName(dstSidecar)!);
        byte[] sidecarBytes = Encoding.UTF8.GetBytes(sidecarText);
        File.WriteAllBytes(dstSidecar, sidecarBytes);
        string sidecarHash = SceneComponents.ComputeSha256Hex(sidecarBytes);

        var usedTypes = new[]
        {
            BuiltInComponents.BoxColliderTypeName,
            BuiltInComponents.TriggerBoxTypeName,
            "TimedRacing.GameLogic.RaceGateConfig",
            "TimedRacing.GameLogic.RacerTuningConfig",
        };
        Assert(binders.TryComputeSchemaSignature(usedTypes, out string sig, out _), "failed to compute TimedRacing schema signature");

        var manifest = new SceneComponentsManifest(
            SceneComponentsManifest.SchemaId,
            sig,
            usedTypes,
            new[]
            {
                new SceneComponentsManifestScene(TimedRacingLevel.TitleSceneGuid, null, null, titleEnts),
                new SceneComponentsManifestScene(TimedRacingLevel.CircuitSceneGuid, relSidecar, sidecarHash, circuitEnts),
            });

        string manifestPath = Path.Combine(targetRootDir, "cooked", "scene_components_manifest.json");
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        File.WriteAllText(manifestPath, SceneComponents.WriteManifestJson(manifest), new UTF8Encoding(false));
        return (manifest, targetRootDir, manifestPath);
    }

    private static InputReplay RecordScriptedTimedRacingRun(
        string sampleDir,
        MemorySaveStore saves,
        Func<TimedRacingModule, ulong, InputSnapshot?> decideInput,
        ulong maxTicks = 2400)
    {
        const float dt = 1.0f / 60.0f;
        string tmpStage = Path.Combine(Path.GetTempPath(), $"atlantis_race_rec_{Environment.ProcessId}_{Guid.NewGuid():N}");
        try
        {
            var (manifest, rootDir, _) = StageTimedRacingManifest(sampleDir, tmpStage);
            var binders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry();
            var world = CreateTimedRacingWorld(sampleDir);
            var scenes = new ScriptedSceneManager(TimedRacingLevel.TitleSceneGuid, TimedRacingLevel.CircuitSceneGuid);
            var hud = new HeadlessHudView();
            var audio = new HeadlessAudioView();
            var comps = new ComponentStore();
            var input = new ScriptedInputState();
            var actions = TimedRacingModule.CreateDefaultInputActions().CreateEvaluator(input);
            var ctx = new ScriptedHeadlessContext(world, new HeadlessAnimationView(), hud, audio, scenes, saves, input, actions, comps, dt);
            var mod = new TimedRacingModule();
            var writer = new InputReplayWriter(TimedRacingLevel.TitleSceneGuid, dt);

            mod.OnStart(ctx);
            FlushScriptedTransitions(mod, ctx, world, scenes, hud, comps, manifest, rootDir, binders);
            try
            {
                for (ulong tick = 0; tick < maxTicks && !ctx.ExitRequested; ++tick)
                {
                    InputSnapshot? next = decideInput(mod, tick);
                    if (!next.HasValue) break;
                    InputSnapshot snap = next.Value;
                    writer.RecordTick(tick, in snap);
                    input.Update(in snap);
                    mod.OnFixedTick(ctx, dt);
                    ctx.TickCount = tick + 1;
                    if (ctx.ExitRequested) break;
                    FlushScriptedTransitions(mod, ctx, world, scenes, hud, comps, manifest, rootDir, binders);
                    if (ctx.ExitRequested) break;
                    ((IGameModule)mod).OnUpdate(ctx, dt);
                    if (ctx.ExitRequested) break;
                    FlushScriptedTransitions(mod, ctx, world, scenes, hud, comps, manifest, rootDir, binders);
                }
            }
            finally
            {
                mod.OnShutdown(ctx);
            }
            return writer.Build();
        }
        finally
        {
            try { Directory.Delete(tmpStage, recursive: true); } catch { }
        }
    }

    private static InputSnapshot DriveCircuitLap(
        TimedRacingModule mod,
        bool coastOnFinalStraight,
        ref bool prevW,
        ref bool prevA,
        ref int stage,
        ref int turnTicksLeft,
        ref int coastTicksLeft)
    {
        Vector3 pos = mod.RacerPosition;
        if (stage == 0 && pos.Z <= -33.5f) { stage = 1; turnTicksLeft = 39; }
        else if (stage == 2 && pos.X <= -25.5f) { stage = 3; turnTicksLeft = 39; }
        else if (stage == 4 && pos.Z >= -2.5f) { stage = 5; turnTicksLeft = 39; }

        bool wantA = false;
        bool wantW = true;
        if (stage is 1 or 3 or 5)
        {
            wantA = true;
            if (--turnTicksLeft <= 0)
            {
                stage++;
                if (stage == 6 && coastOnFinalStraight) coastTicksLeft = 45;
            }
        }
        else if (stage == 6 && coastTicksLeft > 0)
        {
            wantW = false;
            coastTicksLeft--;
        }

        var down = new List<KeyCode>(2);
        var pressed = new List<KeyCode>(2);
        var released = new List<KeyCode>(2);
        if (wantW) down.Add(KeyCode.W);
        if (wantA) down.Add(KeyCode.A);
        if (wantW && !prevW) pressed.Add(KeyCode.W);
        if (!wantW && prevW) released.Add(KeyCode.W);
        if (wantA && !prevA) pressed.Add(KeyCode.A);
        if (!wantA && prevA) released.Add(KeyCode.A);
        prevW = wantW;
        prevA = wantA;
        return InputSnapshot.WithKeys(down.ToArray(), pressed.ToArray(), released.ToArray());
    }

    private static void GenerateTimedRacingReplays(Dictionary<string, string> opts)
    {
        string sampleDir = opts["--sample-dir"];
        string replayDir = Path.Combine(sampleDir, "replays");
        Directory.CreateDirectory(replayDir);

        // 1. complete_lap: Title -> Start -> Gates 0..3 + Boost -> Finish (New Record saved).
        {
            bool prevW = false, prevA = false;
            int stage = 0, turnTicks = 0, coastTicks = 0, postFinishTicks = 0;
            InputReplay completeLap = RecordScriptedTimedRacingRun(sampleDir, new MemorySaveStore(), (mod, tick) =>
            {
                if (mod.Screen == RaceScreen.Title)
                {
                    prevW = false; prevA = false; stage = 0; turnTicks = 0; coastTicks = 0;
                    return tick == 1
                        ? InputSnapshot.WithKeys(new[] { KeyCode.Enter }, pressed: new[] { KeyCode.Enter })
                        : InputSnapshot.Empty;
                }
                if (mod.Screen == RaceScreen.Finished)
                {
                    prevW = false; prevA = false;
                    return ++postFinishTicks <= 3 ? InputSnapshot.Empty : (InputSnapshot?)null;
                }
                return DriveCircuitLap(mod, coastOnFinalStraight: false, ref prevW, ref prevA, ref stage, ref turnTicks, ref coastTicks);
            });
            completeLap.Save(Path.Combine(replayDir, "complete_lap.atlantis-replay.jsonl"));
        }

        // 2. reset_and_beat_record: Gate 0 -> Reset (R) -> Lap 1 (coasted slower) -> Race Again -> Lap 2 (full speed, beats record).
        {
            bool prevW = false, prevA = false, sentReset = false;
            int stage = 0, turnTicks = 0, coastTicks = 0, finishWait = 0, postLap2Ticks = 0;
            InputReplay resetBeat = RecordScriptedTimedRacingRun(sampleDir, new MemorySaveStore(), (mod, tick) =>
            {
                if (mod.Screen == RaceScreen.Title)
                {
                    prevW = false; prevA = false; stage = 0; turnTicks = 0; coastTicks = 0;
                    return tick == 1
                        ? InputSnapshot.WithKeys(new[] { KeyCode.Enter }, pressed: new[] { KeyCode.Enter })
                        : InputSnapshot.Empty;
                }
                if (mod.Screen == RaceScreen.Finished)
                {
                    prevW = false; prevA = false; stage = 0; turnTicks = 0; coastTicks = 0;
                    if (mod.LapsCompleted >= 2)
                        return ++postLap2Ticks <= 3 ? InputSnapshot.Empty : (InputSnapshot?)null;
                    finishWait++;
                    return finishWait == 3
                        ? InputSnapshot.WithKeys(new[] { KeyCode.Enter }, pressed: new[] { KeyCode.Enter })
                        : InputSnapshot.Empty;
                }
                if (!sentReset && mod.NextGateIndex >= 1)
                {
                    sentReset = true;
                    prevW = false; prevA = false; stage = 0; turnTicks = 0; coastTicks = 0;
                    return InputSnapshot.WithKeys(new[] { KeyCode.R }, pressed: new[] { KeyCode.R });
                }
                return DriveCircuitLap(mod, coastOnFinalStraight: mod.LapsCompleted == 0, ref prevW, ref prevA, ref stage, ref turnTicks, ref coastTicks);
            });
            resetBeat.Save(Path.Combine(replayDir, "reset_and_beat_record.atlantis-replay.jsonl"));
        }
        Console.WriteLine($"Generated TimedRacing replays in {replayDir}");
    }

    private static InputReplay BuildOutOfOrderFinishProbeReplay()
    {
        const float dt = 1.0f / 60.0f;
        var writer = new InputReplayWriter(TimedRacingLevel.CircuitSceneGuid, dt);
        bool prevW = false, prevA = false;
        // Turn 90 deg left from StartPad (0,0) and drive straight -X into Finish Gate (-4.5,0) without hitting Gates 0..3.
        for (ulong tick = 0; tick < 80; ++tick)
        {
            bool wantA = tick < 39;
            bool wantW = tick >= 39;
            var down = new List<KeyCode>(2);
            var pressed = new List<KeyCode>(2);
            var released = new List<KeyCode>(2);
            if (wantW) down.Add(KeyCode.W);
            if (wantA) down.Add(KeyCode.A);
            if (wantW && !prevW) pressed.Add(KeyCode.W);
            if (!wantW && prevW) released.Add(KeyCode.W);
            if (wantA && !prevA) pressed.Add(KeyCode.A);
            if (!wantA && prevA) released.Add(KeyCode.A);
            prevW = wantW;
            prevA = wantA;
            InputSnapshot snap = InputSnapshot.WithKeys(down.ToArray(), pressed.ToArray(), released.ToArray());
            writer.RecordTick(tick, in snap);
        }
        return writer.Build();
    }

    private static void TestTimedRacingHeadless(Dictionary<string, string> opts)
    {
        string sampleDir = opts["--sample-dir"];
        string replayDir = Path.Combine(sampleDir, "replays");
        InputReplay completeLap = InputReplay.Load(Path.Combine(replayDir, "complete_lap.atlantis-replay.jsonl"));
        InputReplay resetBeat = InputReplay.Load(Path.Combine(replayDir, "reset_and_beat_record.atlantis-replay.jsonl"));
        InputActionMap actions = TimedRacingModule.CreateDefaultInputActions();
        var binders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry();

        string tmpStage = Path.Combine(Path.GetTempPath(), $"atlantis_race_h_{Environment.ProcessId}_{Guid.NewGuid():N}");
        try
        {
            var (manifest, rootDir, _) = StageTimedRacingManifest(sampleDir, tmpStage);

            // 1. Determinism & complete lap: Gates 0..3 + Boost -> Finish, best_lap persisted, bit-identical across runs.
            var savesA = new MemorySaveStore();
            var modA = new TimedRacingModule();
            var modB = new TimedRacingModule();
            var worldA = CreateTimedRacingWorld(sampleDir);
            var worldB = CreateTimedRacingWorld(sampleDir);
            var scenesA = new HeadlessSceneManager(TimedRacingLevel.TitleSceneGuid, new[] { TimedRacingLevel.CircuitSceneGuid });
            var scenesB = new HeadlessSceneManager(TimedRacingLevel.TitleSceneGuid, new[] { TimedRacingLevel.CircuitSceneGuid });
            ulong ticksA = ReplayRunner.RunHeadless(modA, worldA, completeLap, actions, scenes: scenesA, saves: savesA,
                componentsManifest: manifest, componentsRootDirectory: rootDir, componentBinders: binders);
            ulong ticksB = ReplayRunner.RunHeadless(modB, worldB, completeLap, actions, scenes: scenesB, saves: new MemorySaveStore(),
                componentsManifest: manifest, componentsRootDirectory: rootDir, componentBinders: binders);

            Assert(ticksA == completeLap.TickCount && ticksB == completeLap.TickCount, $"complete_lap tick mismatch: {ticksA}/{ticksB}");
            Assert(modA.Screen == RaceScreen.Finished && modA.LapsCompleted == 1 && modA.NextGateIndex == 4 &&
                   modA.BoostsTriggered >= 1 && modA.IsNewRecord && modA.HasBestLap,
                $"expected completed lap with boost & record, got screen={modA.Screen} laps={modA.LapsCompleted} gates={modA.NextGateIndex} boosts={modA.BoostsTriggered}");
            Assert(modA.LastLapTimeSeconds == modB.LastLapTimeSeconds && modA.RacerPosition == modB.RacerPosition &&
                   modA.RacerYaw == modB.RacerYaw &&
                   worldA.GetTransform(TimedRacingLevel.RacerEntity) == worldB.GetTransform(TimedRacingLevel.RacerEntity),
                "headless complete_lap runs must be bit-identical");
            SaveLoadResult savedBest = savesA.Load(TimedRacingLevel.SaveSlotName);
            Assert(savedBest.Status == SaveStatus.Ok && savedBest.Data!.TryGetFloat("best_lap_seconds", out double persistedBest) &&
                   Math.Abs(persistedBest - modA.BestLapTimeSeconds) < 1e-6,
                $"best_lap save mismatch: status={savedBest.Status}");

            // 2. Out-of-order rejection: crossing Finish Gate directly from Start without Gates 0..3 must be ignored.
            var modOoo = new TimedRacingModule();
            var scenesOoo = new HeadlessSceneManager(TimedRacingLevel.CircuitSceneGuid, new[] { TimedRacingLevel.TitleSceneGuid });
            ReplayRunner.RunHeadless(modOoo, CreateTimedRacingWorld(sampleDir), BuildOutOfOrderFinishProbeReplay(), actions,
                scenes: scenesOoo, saves: new MemorySaveStore(),
                componentsManifest: manifest, componentsRootDirectory: rootDir, componentBinders: binders);
            Assert(modOoo.Screen == RaceScreen.Playing && modOoo.LapsCompleted == 0 && modOoo.NextGateIndex == 0 &&
                   modOoo.IgnoredOutOfOrderHits >= 1,
                $"expected out-of-order finish rejection, got screen={modOoo.Screen} laps={modOoo.LapsCompleted} ignored={modOoo.IgnoredOutOfOrderHits}");

            // 3. Reset & beat best-lap record: Gate 0 -> R reset clears gates -> slow Lap 1 -> Race Again -> faster Lap 2 beats record.
            var resetSaves = new MemorySaveStore();
            var modReset = new TimedRacingModule();
            var scenesReset = new HeadlessSceneManager(TimedRacingLevel.TitleSceneGuid, new[] { TimedRacingLevel.CircuitSceneGuid });
            ReplayRunner.RunHeadless(modReset, CreateTimedRacingWorld(sampleDir), resetBeat, actions,
                scenes: scenesReset, saves: resetSaves,
                componentsManifest: manifest, componentsRootDirectory: rootDir, componentBinders: binders);
            Assert(modReset.Screen == RaceScreen.Finished && modReset.CleanRestartsCount == 2 && modReset.LapsCompleted == 2 &&
                   modReset.IsNewRecord && modReset.HasBestLap &&
                   Math.Abs(modReset.BestLapTimeSeconds - modReset.LastLapTimeSeconds) < 1e-6,
                $"reset_and_beat_record failed: screen={modReset.Screen} restarts={modReset.CleanRestartsCount} laps={modReset.LapsCompleted} newRec={modReset.IsNewRecord}");

            // 4. Data-only tuning (Spec 0226 R3): raise RacerTuningConfig.MaxSpeed 18 -> 24 in sidecar only, verify faster lap with same replay.
            string srcSidecar = File.ReadAllText(Path.Combine(sampleDir, "gameplay", "scenes", "22600000-0000-4000-8000-000000000002.components.json"), Encoding.UTF8);
            string tunedSidecar = srcSidecar.Replace("\"MaxSpeed\": 18,", "\"MaxSpeed\": 24,");
            Assert(tunedSidecar != srcSidecar, "RacerTuningConfig.MaxSpeed token not found in sidecar");
            var (tunedManifest, tunedRoot, _) = StageTimedRacingManifest(sampleDir, Path.Combine(tmpStage, "tuned"), tunedSidecar);
            var modTuned = new TimedRacingModule();
            var scenesTuned = new HeadlessSceneManager(TimedRacingLevel.TitleSceneGuid, new[] { TimedRacingLevel.CircuitSceneGuid });
            ReplayRunner.RunHeadless(modTuned, CreateTimedRacingWorld(sampleDir), completeLap, actions,
                scenes: scenesTuned, saves: new MemorySaveStore(),
                componentsManifest: tunedManifest, componentsRootDirectory: tunedRoot, componentBinders: binders);
            Assert(MathF.Abs(modTuned.ActiveTuning.MaxSpeed - 24.0f) < 1e-4f && modTuned.LapsCompleted == 1 &&
                   modTuned.LastLapTimeSeconds < modA.LastLapTimeSeconds - 0.15,
                $"expected faster tuned lap: base={modA.LastLapTimeSeconds:F4}s tuned={modTuned.LastLapTimeSeconds:F4}s maxSpeed={modTuned.ActiveTuning.MaxSpeed}");

            // 5. Zero-P/Invoke & zero-pointer IL audit on TimedRacing GameLogic types.
            foreach (Type t in new[] { typeof(TimedRacingModule), typeof(TimedRacingLevel), typeof(RaceGateConfig), typeof(RacerTuningConfig) })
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
        finally
        {
            try { Directory.Delete(tmpStage, recursive: true); } catch { }
        }
    }

    private static void TestTimedRacingLive(Dictionary<string, string> opts)
    {
        string sampleDir = opts["--sample-dir"];
        string cookerExe = opts["--cooker"];
        string replayPath = Path.Combine(sampleDir, "replays", "complete_lap.atlantis-replay.jsonl");
        string audioDir = Path.Combine(sampleDir, "assets", "audio");
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_race_live_{Environment.ProcessId}");
        string cookedDir = Path.Combine(tmpDir, "cooked");
        string saveDir = Path.Combine(tmpDir, "saves");
        string timingPath = Path.Combine(tmpDir, "timing.json");
        Directory.CreateDirectory(cookedDir);
        try
        {
            string assetsRoot = Path.Combine(sampleDir, "assets");
            string catalogSource = Path.Combine(assetsRoot, "asset_catalog.txt");
            RunCooker(cookerExe, $"--kind=mesh --source=\"{Path.Combine(assetsRoot, "meshes", "block.mesh.txt")}\" --asset-root=\"{assetsRoot}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSource}\"");
            RunCooker(cookerExe, $"--kind=scene --source=\"{Path.Combine(assetsRoot, "scenes", "circuit.scene.txt")}\" --asset-root=\"{assetsRoot}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSource}\"");
            RunCooker(cookerExe, $"--kind=scene --source=\"{Path.Combine(assetsRoot, "scenes", "title.scene.txt")}\" --asset-root=\"{assetsRoot}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSource}\"");

            string declPath = Path.Combine(cookedDir, "declarations.txt");
            string fragPath = Path.Combine(cookedDir, "fragments.txt");
            string cookedCatalog = Path.Combine(cookedDir, "asset_catalog.txt");
            File.WriteAllText(declPath,
                "mesh\tassets\tmeshes/block.mesh.txt\nscene\tassets\tscenes/circuit.scene.txt\nscene\tassets\tscenes/title.scene.txt\n",
                new UTF8Encoding(false));
            string[] frags = Directory.GetFiles(cookedDir, "*.catalog.txt", SearchOption.AllDirectories);
            Array.Sort(frags, StringComparer.Ordinal);
            File.WriteAllText(fragPath, string.Join("\n", frags) + "\n", new UTF8Encoding(false));
            RunCooker(cookerExe, $"--kind=assemble-catalog --catalog-source=\"{catalogSource}\" --declarations=\"{declPath}\" --fragment-list=\"{fragPath}\" --out=\"{cookedCatalog}\"");

            var (manifest, rootDir, manifestPath) = StageTimedRacingManifest(sampleDir, tmpDir);
            var binders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry();

            var liveMod = new TimedRacingModule(audioDir);
            var liveOpts = new GameHostOptions
            {
                ApplicationName = "TimedRacing Live Test",
                CatalogPath = cookedCatalog,
                SceneGuid = TimedRacingLevel.TitleSceneGuid,
                ShaderManifestPath = opts["--shader-manifest"],
                DefaultEnvironmentPath = opts["--env"],
                DefaultEnvironmentMetaPath = opts["--env-meta"],
                EnableValidationLayers = true,
                InputActions = TimedRacingModule.CreateDefaultInputActions(),
                PlaybackReplayPath = replayPath,
                TimingReportPath = timingPath,
                SaveDirectory = saveDir,
                ComponentsManifestPath = manifestPath,
                ComponentBinders = binders,
            };

            using (var err = new StringWriter())
            {
                int rc = GameHost.Run(liveMod, liveOpts, out FrameTimingSummary timing, err);
                Assert(rc == GameHost.ExitOk, $"live TimedRacing replay failed rc={rc}: {err}");
                Assert(timing.StartupMs > 0.0 && timing.FrameP50Ms > 0.0 && timing.FrameP99Ms >= timing.FrameP50Ms &&
                       timing.PeakWorkingSetBytes > 0, $"invalid timing metrics: {timing}");
            }

            InputReplay replay = InputReplay.Load(replayPath);
            var headlessMod = new TimedRacingModule();
            var headlessScenes = new HeadlessSceneManager(TimedRacingLevel.TitleSceneGuid, new[] { TimedRacingLevel.CircuitSceneGuid });
            ReplayRunner.RunHeadless(headlessMod, CreateTimedRacingWorld(sampleDir), replay, TimedRacingModule.CreateDefaultInputActions(),
                scenes: headlessScenes, componentsManifest: manifest, componentsRootDirectory: rootDir, componentBinders: binders);

            Assert(liveMod.Screen == RaceScreen.Finished && liveMod.LapsCompleted == 1 && liveMod.IsNewRecord,
                $"live TimedRacing end state mismatch: screen={liveMod.Screen} laps={liveMod.LapsCompleted}");
            Assert(liveMod.LastLapTimeSeconds == headlessMod.LastLapTimeSeconds && liveMod.RacerPosition == headlessMod.RacerPosition,
                $"live vs headless TimedRacing diverged: live=({liveMod.LastLapTimeSeconds:F4}s,{liveMod.RacerPosition}) headless=({headlessMod.LastLapTimeSeconds:F4}s,{headlessMod.RacerPosition})");
            Assert(File.Exists(timingPath), "timing json missing");
            Assert(File.Exists(Path.Combine(saveDir, TimedRacingLevel.SaveSlotName + ".json")), "best_lap.json save missing");

            // Child live process: verify data-only RacerTuningConfig.MaxSpeed=24 produces a faster lap on live Vulkan with VVL=0.
            string srcSidecar = File.ReadAllText(Path.Combine(sampleDir, "gameplay", "scenes", "22600000-0000-4000-8000-000000000002.components.json"), Encoding.UTF8);
            string tunedSidecar = srcSidecar.Replace("\"MaxSpeed\": 18,", "\"MaxSpeed\": 24,");
            var (_, _, tunedManifestPath) = StageTimedRacingManifest(sampleDir, Path.Combine(tmpDir, "tuned_live"), tunedSidecar);
            RunChildLiveTest("timed-racing-live-tuned", new[]
            {
                "--catalog", cookedCatalog,
                "--replay", replayPath,
                "--audio-dir", audioDir,
                "--components-manifest", tunedManifestPath,
                "--save-dir", Path.Combine(tmpDir, "saves_tuned"),
                "--baseline-lap", liveMod.LastLapTimeSeconds.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                "--shader-manifest", opts["--shader-manifest"],
                "--env", opts["--env"],
                "--env-meta", opts["--env-meta"],
            });
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void TestTimedRacingLiveTunedChild(Dictionary<string, string> opts)
    {
        double baselineLap = double.Parse(opts["--baseline-lap"], System.Globalization.CultureInfo.InvariantCulture);
        var mod = new TimedRacingModule(opts["--audio-dir"]);
        var hostOpts = new GameHostOptions
        {
            ApplicationName = "TimedRacing Tuned Live Test",
            CatalogPath = opts["--catalog"],
            SceneGuid = TimedRacingLevel.TitleSceneGuid,
            ShaderManifestPath = opts["--shader-manifest"],
            DefaultEnvironmentPath = opts["--env"],
            DefaultEnvironmentMetaPath = opts["--env-meta"],
            EnableValidationLayers = true,
            InputActions = TimedRacingModule.CreateDefaultInputActions(),
            PlaybackReplayPath = opts["--replay"],
            SaveDirectory = opts["--save-dir"],
            ComponentsManifestPath = opts["--components-manifest"],
            ComponentBinders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry(),
        };
        using (var err = new StringWriter())
        {
            int rc = GameHost.Run(mod, hostOpts, err);
            Assert(rc == GameHost.ExitOk, $"live tuned TimedRacing replay failed rc={rc}: {err}");
        }
        Assert(mod.LapsCompleted == 1 && MathF.Abs(mod.ActiveTuning.MaxSpeed - 24.0f) < 1e-4f &&
               mod.LastLapTimeSeconds < baselineLap - 0.15,
            $"live tuned lap expected faster than {baselineLap:F4}s, got {mod.LastLapTimeSeconds:F4}s (MaxSpeed={mod.ActiveTuning.MaxSpeed})");
    }

    // Spec 0229 (M5-2): sparse-set ComponentStore queries, deterministic SystemScheduler, and zero-alloc EventBus.
    private struct QueryCompA { public int Value; }
    private struct QueryCompB { public float Scale; }
    private struct QueryCompC { public int Tag; }
    private struct QueryCompD { public int Weight; }
    private struct QueryFrozenTag { public byte Flag; }
    private struct QueryHiddenTag { public byte Flag; }
    private readonly struct TestTickEvent
    {
        public readonly int Seq;
        public readonly int Delta;
        public TestTickEvent(int seq, int delta) { Seq = seq; Delta = delta; }
    }
    private readonly struct TestNextTickEvent
    {
        public readonly int Token;
        public TestNextTickEvent(int token) => Token = token;
    }

    private static void TestQuerySchedulerAndEventBus()
    {
        // 1. Sparse-set CRUD, GetRef<T>, slot recycling, SwapFrom, and multi-component Query/Without/ForEach.
        var store = new ComponentStore();
        var guids = new EntityGuid[64];
        for (int i = 0; i < guids.Length; ++i)
            guids[i] = EntityGuid.Parse($"22900000-0000-4000-8000-{i + 1:x12}");

        // Slot reuse churn: 2000 add/remove cycles stay consistent.
        for (int cycle = 0; cycle < 2000; ++cycle)
        {
            EntityGuid g = EntityGuid.Parse($"22900001-0000-4000-8000-{cycle + 1:x12}");
            store.Set(g, new QueryCompA { Value = cycle });
            store.Set(g, new QueryCompB { Scale = 2.0f });
            Assert(store.GetRef<QueryCompA>(g).Value == cycle, "GetRef mismatch during churn");
            store.RemoveAll(g);
            Assert(!store.Has<QueryCompA>(g) && !store.Has<QueryCompB>(g), "RemoveAll failed during churn");
        }
        Assert(store.Count<QueryCompA>() == 0 && store.Count<QueryCompB>() == 0, "expected empty pools after churn");

        bool threwMissingRef = false;
        try { _ = store.GetRef<QueryCompA>(guids[0]); }
        catch (KeyNotFoundException) { threwMissingRef = true; }
        Assert(threwMissingRef, "GetRef on missing entity must throw KeyNotFoundException");

        // Populate overlapping pools (64 A, 16 B, 8 C, 4 D, 2 Frozen, 1 Hidden).
        for (int i = 0; i < 64; ++i) store.Set(guids[i], new QueryCompA { Value = i + 1 });
        for (int i = 0; i < 16; ++i) store.Set(guids[i], new QueryCompB { Scale = 0.5f * (i + 1) });
        for (int i = 0; i < 8; ++i) store.Set(guids[i], new QueryCompC { Tag = i + 10 });
        for (int i = 0; i < 4; ++i) store.Set(guids[i], new QueryCompD { Weight = i + 100 });
        store.Set(guids[1], new QueryFrozenTag { Flag = 1 });
        store.Set(guids[3], new QueryFrozenTag { Flag = 1 });
        store.Set(guids[2], new QueryHiddenTag { Flag = 1 });

        // Query<A, B, C, D> mutates in place; Without<Frozen>().Without<Hidden>() leaves only guids[0].
        int q4Count = 0;
        foreach (var row in store.Query<QueryCompA, QueryCompB, QueryCompC, QueryCompD>())
        {
            row.First.Value += row.Fourth.Weight;
            row.Second.Scale += 1.0f;
            row.Third.Tag += 1;
            q4Count++;
        }
        Assert(q4Count == 4 && store.GetRef<QueryCompA>(guids[0]).Value == 101 &&
               store.GetRef<QueryCompC>(guids[0]).Tag == 11, "Query<T1..T4> mutation mismatch");

        int filteredCount = 0;
        EntityGuid onlyMatch = default;
        foreach (var row in store.Query<QueryCompA, QueryCompB, QueryCompC, QueryCompD>().Without<QueryFrozenTag>().Without<QueryHiddenTag>())
        {
            filteredCount++;
            onlyMatch = row.Entity;
        }
        Assert(filteredCount == 1 && onlyMatch == guids[0], $"expected only guids[0] after Without filters, got count={filteredCount}");

        // ForEach<T1, T2> and ForEach<T1, T2, T3> smallest-pool join parity.
        int fe2 = 0;
        store.ForEach((EntityGuid _, ref QueryCompA a, ref QueryCompB b) => { fe2++; a.Value += (int)b.Scale; });
        int fe3 = 0;
        store.ForEach((EntityGuid _, ref QueryCompA a, ref QueryCompB b, ref QueryCompC c) => { fe3++; c.Tag += 2; });
        Assert(fe2 == 16 && fe3 == 8, $"ForEach join counts expected 16/8, got {fe2}/{fe3}");

        // Zero-allocation verification on steady-state multi-component Query iteration.
        for (int warm = 0; warm < 4; ++warm)
        {
            foreach (var row in store.Query<QueryCompA, QueryCompB, QueryCompC>().Without<QueryFrozenTag>())
                row.First.Value ^= row.Third.Tag;
        }
        long qAlloc0 = GC.GetTotalAllocatedBytes(false);
        for (int rep = 0; rep < 100; ++rep)
        {
            foreach (var row in store.Query<QueryCompA, QueryCompB, QueryCompC>().Without<QueryFrozenTag>())
                row.First.Value ^= row.Third.Tag;
        }
        long qAllocDelta = GC.GetTotalAllocatedBytes(false) - qAlloc0;
        Assert(qAllocDelta == 0, $"ComponentStore.Query steady-state allocated {qAllocDelta} B");

        // 2. SystemScheduler topological sort, phase order, access plan, and fail-fast diagnostics.
        var trace = new List<string>();
        var sched = new SystemScheduler();
        sched.Add(new TraceSystem("RenderHud", SystemPhase.RenderUpdate, 0, trace, null));
        sched.Add(new TraceSystem("PostCleanup", SystemPhase.FixedPostPhysics, 0, trace, null));
        sched.Add(new TraceSystem("SimLate", SystemPhase.FixedSimulation, 0, trace, b => b.Read<QueryCompA>().RunAfter("SimCore").ConsumeEvent<TestTickEvent>()));
        sched.Add(new TraceSystem("SimTieB", SystemPhase.FixedSimulation, 5, trace, null));
        sched.Add(new TraceSystem("SimTieA", SystemPhase.FixedSimulation, 5, trace, null));
        sched.Add(new TraceSystem("SimCore", SystemPhase.FixedSimulation, 1, trace, b => b.Write<QueryCompA>().PublishEvent<TestTickEvent>().RunBefore("SimTieA")));
        sched.Add(new TraceSystem("PreInput", SystemPhase.FixedPrePhysics, 0, trace, b => b.ReadWorld().WriteWorld().UseCommands()));
        SystemExecutionPlan plan = sched.Build();

        Assert(plan.Entries.Count == 7, $"expected 7 scheduled entries, got {plan.Entries.Count}");
        Assert(plan.Entries[0].Name == "PreInput" && plan.Entries[0].ReadsWorld && plan.Entries[0].WritesWorld && plan.Entries[0].UsesCommands, "PreInput metadata mismatch");
        var simPhase = plan.GetPhaseEntries(SystemPhase.FixedSimulation);
        Assert(simPhase.Count == 4 && simPhase[0].Name == "SimCore" && simPhase[1].Name == "SimLate" &&
               simPhase[2].Name == "SimTieA" && simPhase[3].Name == "SimTieB",
            $"unexpected FixedSimulation topological order: {string.Join(",", simPhase)}");
        Assert(simPhase[0].WriteComponents.Count == 1 && simPhase[0].WriteComponents[0] == typeof(QueryCompA) &&
               simPhase[0].PublishedEvents.Count == 1 && simPhase[0].PublishedEvents[0] == typeof(TestTickEvent),
            "SimCore access metadata mismatch");

        // Fail-fast negative scheduler validation: duplicate, unknown target, cross-phase, and cycle.
        static void ExpectSchedulerFail(Action action, string expectedSubstr, string label)
        {
            bool failed = false;
            string msg = "";
            try { action(); }
            catch (InvalidOperationException ex) { failed = true; msg = ex.Message; }
            Assert(failed && msg.Contains(expectedSubstr, StringComparison.Ordinal),
                $"Scheduler validation '{label}' expected '{expectedSubstr}', got failed={failed} msg='{msg}'");
        }

        ExpectSchedulerFail(() =>
        {
            var s = new SystemScheduler();
            s.Add(new TraceSystem("Dup", SystemPhase.FixedSimulation, 0, trace, null));
            s.Add(new TraceSystem("Dup", SystemPhase.FixedSimulation, 1, trace, null));
            s.Build();
        }, "Duplicate", "duplicate-name");

        ExpectSchedulerFail(() =>
        {
            var s = new SystemScheduler();
            s.Add(new TraceSystem("A", SystemPhase.FixedSimulation, 0, trace, b => b.RunBefore("Missing")));
            s.Build();
        }, "unknown system", "unknown-target");

        ExpectSchedulerFail(() =>
        {
            var s = new SystemScheduler();
            s.Add(new TraceSystem("Pre", SystemPhase.FixedPrePhysics, 0, trace, b => b.RunBefore("Sim")));
            s.Add(new TraceSystem("Sim", SystemPhase.FixedSimulation, 0, trace, null));
            s.Build();
        }, "Cross-phase", "cross-phase");

        ExpectSchedulerFail(() =>
        {
            var s = new SystemScheduler();
            s.Add(new TraceSystem("C1", SystemPhase.FixedSimulation, 0, trace, b => b.RunBefore("C2")));
            s.Add(new TraceSystem("C2", SystemPhase.FixedSimulation, 0, trace, b => b.RunBefore("C3")));
            s.Add(new TraceSystem("C3", SystemPhase.FixedSimulation, 0, trace, b => b.RunBefore("C1")));
            s.Build();
        }, "Dependency cycle", "3-node-cycle");

        // 3. SystemGameModule + IGameContext.Events FIFO, deferred promotion, OnUpdate visibility, scene clear/rollback, and 0 B steady-state.
        AssetGuid sceneA = AssetGuid.Parse("22900000-0000-4000-8000-000000000001");
        AssetGuid sceneB = AssetGuid.Parse("22900000-0000-4000-8000-000000000002");
        var parityMod = new M52SystemParityModule(sceneB);
        var replay = new InputReplay(sceneA, 1.0f / 60.0f, 80, Array.Empty<InputReplayEvent>());
        var scenes = new HeadlessSceneManager(sceneA, new[] { sceneB });
        ReplayRunner.RunHeadless(parityMod, new HeadlessWorldView(), replay, out FrameTimingSummary timing, scenes: scenes);
        Assert(parityMod.TicksRun == 80 && parityMod.UpdateEventsSeen == 80 && parityMod.DeferredPromotionsSeen == 79 &&
               parityMod.SteadyAllocBytes == 0 && parityMod.ShutdownCount == 4,
            $"M52SystemParityModule failed: ticks={parityMod.TicksRun} updEv={parityMod.UpdateEventsSeen} def={parityMod.DeferredPromotionsSeen} alloc={parityMod.SteadyAllocBytes} shut={parityMod.ShutdownCount}");

        // Scene swap clears active+deferred events atomically; failed swap preserves events.
        var rollbackMod = new EventSceneBoundaryProbeModule(sceneB, failFirstSwap: true);
        var rbScenes = new HeadlessSceneManager(sceneA, new[] { sceneB });
        int swapAttempt = 0;
        ReplayRunner.RunHeadless(rollbackMod, new HeadlessWorldView(), new InputReplay(sceneA, 1.0f / 60.0f, 6, Array.Empty<InputReplayEvent>()),
            scenes: rbScenes, sceneSwapHook: _ => ++swapAttempt > 1);
        Assert(rollbackMod.VerifiedRollbackPreservedEvents && rollbackMod.VerifiedCommitClearedEvents,
            $"EventBus scene boundary check failed: rollback={rollbackMod.VerifiedRollbackPreservedEvents} commit={rollbackMod.VerifiedCommitClearedEvents}");
    }

    private static void TestLiveQuerySchedulerAndEventBus(Dictionary<string, string> opts)
    {
        AssetGuid sceneGuid = AssetGuid.Parse(opts["--scene-guid"]);
        var replay = new InputReplay(sceneGuid, 1.0f / 60.0f, 12, Array.Empty<InputReplayEvent>());
        string tmpReplay = Path.Combine(Path.GetTempPath(), $"atlantis_m52_live_{Environment.ProcessId}.jsonl");
        try
        {
            replay.Save(tmpReplay);
            var headlessMod = new M52SystemParityModule(sceneGuid);
            ReplayRunner.RunHeadless(headlessMod, new HeadlessWorldView(), replay);

            var liveMod = new M52SystemParityModule(sceneGuid);
            var hostOpts = new GameHostOptions
            {
                ApplicationName = "Atlantis M5-2 Live Parity Test",
                CatalogPath = opts["--catalog"],
                SceneGuid = sceneGuid,
                ShaderManifestPath = opts["--shader-manifest"],
                DefaultEnvironmentPath = opts["--env"],
                DefaultEnvironmentMetaPath = opts["--env-meta"],
                EnableValidationLayers = true,
                PlaybackReplayPath = tmpReplay,
                MaxFrames = 16,
            };
            using (var err = new StringWriter())
            {
                int rc = GameHost.Run(liveMod, hostOpts, err);
                string errText = err.ToString();
                Assert(rc == GameHost.ExitOk, $"live M5-2 parity failed rc={rc}: {errText}");
                Assert(!errText.Contains("VUID-", StringComparison.Ordinal) && !errText.Contains("Validation Error", StringComparison.Ordinal),
                    $"Vulkan validation error in M5-2 live test: {errText}");
            }

            Assert(liveMod.TicksRun == headlessMod.TicksRun &&
                   liveMod.EventChecksum == headlessMod.EventChecksum &&
                   liveMod.ComponentChecksum == headlessMod.ComponentChecksum &&
                   liveMod.UpdateEventsSeen == headlessMod.UpdateEventsSeen &&
                   liveMod.DeferredPromotionsSeen == headlessMod.DeferredPromotionsSeen,
                $"Headless vs Live M5-2 divergence: ticks={headlessMod.TicksRun}/{liveMod.TicksRun} ev={headlessMod.EventChecksum}/{liveMod.EventChecksum} comp={headlessMod.ComponentChecksum}/{liveMod.ComponentChecksum}");
        }
        finally
        {
            try { if (File.Exists(tmpReplay)) File.Delete(tmpReplay); } catch { }
        }
    }

    private sealed class TraceSystem : IGameSystem
    {
        private readonly List<string> _trace;
        private readonly Action<SystemAccessBuilder>? _configure;
        public TraceSystem(string name, SystemPhase phase, int order, List<string> trace, Action<SystemAccessBuilder>? configure)
        {
            Name = name;
            Phase = phase;
            Order = order;
            _trace = trace;
            _configure = configure;
        }
        public string Name { get; }
        public SystemPhase Phase { get; }
        public int Order { get; }
        public void ConfigureAccess(SystemAccessBuilder access) => _configure?.Invoke(access);
        public void OnTick(IGameContext context, float deltaTime) => _trace.Add(Name);
    }

    private sealed class M52SystemParityModule : SystemGameModule
    {
        private static readonly EntityGuid E1 = EntityGuid.Parse("22900002-0000-4000-8000-000000000001");
        private static readonly EntityGuid E2 = EntityGuid.Parse("22900002-0000-4000-8000-000000000002");
        private static readonly EntityGuid E3 = EntityGuid.Parse("22900002-0000-4000-8000-000000000003");
        private long _allocBeforeSteady;
        public int TicksRun { get; private set; }
        public int UpdateEventsSeen { get; private set; }
        public int DeferredPromotionsSeen { get; private set; }
        public long EventChecksum { get; private set; }
        public long ComponentChecksum { get; private set; }
        public long SteadyAllocBytes { get; private set; }
        public int ShutdownCount { get; private set; }

        public M52SystemParityModule(AssetGuid unusedScene) { }

        protected override void ConfigureSystems(SystemScheduler scheduler)
        {
            scheduler
                .Add(new RenderObserveSystem(this))
                .Add(new PostChecksumSystem(this))
                .Add(new SimConsumeSystem(this))
                .Add(new PreEmitSystem(this));
        }

        private sealed class PreEmitSystem : IGameSystem
        {
            private readonly M52SystemParityModule _owner;
            public PreEmitSystem(M52SystemParityModule owner) => _owner = owner;
            public string Name => "PreEmit";
            public SystemPhase Phase => SystemPhase.FixedPrePhysics;
            public void ConfigureAccess(SystemAccessBuilder access) => access.Write<QueryCompA>().PublishEvent<TestTickEvent>().PublishEvent<TestNextTickEvent>();
            public void OnStart(IGameContext context)
            {
                context.Components.Set(E1, new QueryCompA { Value = 10 });
                context.Components.Set(E1, new QueryCompB { Scale = 2.0f });
                context.Components.Set(E2, new QueryCompA { Value = 20 });
                context.Components.Set(E2, new QueryCompB { Scale = 3.0f });
                context.Components.Set(E3, new QueryCompA { Value = 30 });
                context.Components.Set(E3, new QueryCompB { Scale = 4.0f });
                context.Components.Set(E3, new QueryFrozenTag { Flag = 1 });
            }
            public void OnTick(IGameContext context, float deltaTime)
            {
                if (_owner.TicksRun == 20) _owner._allocBeforeSteady = GC.GetTotalAllocatedBytes(false);
                ReadOnlySpan<TestNextTickEvent> promoted = context.Events.Read<TestNextTickEvent>();
                for (int i = 0; i < promoted.Length; ++i)
                {
                    _owner.DeferredPromotionsSeen++;
                    _owner.EventChecksum += promoted[i].Token;
                }
                var ev = new TestTickEvent(_owner.TicksRun + 1, 7);
                context.Events.Publish(in ev);
                var next = new TestNextTickEvent(_owner.TicksRun + 100);
                context.Events.PublishDeferred(in next);
            }
            public void OnShutdown(IGameContext context) => _owner.ShutdownCount++;
        }

        private sealed class SimConsumeSystem : IGameSystem
        {
            private readonly M52SystemParityModule _owner;
            public SimConsumeSystem(M52SystemParityModule owner) => _owner = owner;
            public string Name => "SimConsume";
            public SystemPhase Phase => SystemPhase.FixedSimulation;
            public void ConfigureAccess(SystemAccessBuilder access) => access.Write<QueryCompA>().Read<QueryCompB>().ConsumeEvent<TestTickEvent>();
            public void OnTick(IGameContext context, float deltaTime)
            {
                ReadOnlySpan<TestTickEvent> evs = context.Events.Read<TestTickEvent>();
                int deltaSum = 0;
                for (int i = 0; i < evs.Length; ++i)
                {
                    deltaSum += evs[i].Delta;
                    _owner.EventChecksum += evs[i].Seq;
                }
                foreach (var row in context.Components.Query<QueryCompA, QueryCompB>().Without<QueryFrozenTag>())
                    row.First.Value += deltaSum + (int)row.Second.Scale;
            }
            public void OnShutdown(IGameContext context) => _owner.ShutdownCount++;
        }

        private sealed class PostChecksumSystem : IGameSystem
        {
            private readonly M52SystemParityModule _owner;
            public PostChecksumSystem(M52SystemParityModule owner) => _owner = owner;
            public string Name => "PostChecksum";
            public SystemPhase Phase => SystemPhase.FixedPostPhysics;
            public void OnTick(IGameContext context, float deltaTime)
            {
                foreach (var row in context.Components.Query<QueryCompA, QueryCompB>().Without<QueryFrozenTag>())
                    _owner.ComponentChecksum += row.First.Value;
                _owner.TicksRun++;
                if (_owner.TicksRun == 75)
                    _owner.SteadyAllocBytes = GC.GetTotalAllocatedBytes(false) - _owner._allocBeforeSteady;
            }
            public void OnShutdown(IGameContext context) => _owner.ShutdownCount++;
        }

        private sealed class RenderObserveSystem : IGameSystem
        {
            private readonly M52SystemParityModule _owner;
            public RenderObserveSystem(M52SystemParityModule owner) => _owner = owner;
            public string Name => "RenderObserve";
            public SystemPhase Phase => SystemPhase.RenderUpdate;
            public void OnTick(IGameContext context, float deltaTime)
            {
                if (context.Events.Count<TestTickEvent>() == 1) _owner.UpdateEventsSeen++;
            }
            public void OnShutdown(IGameContext context) => _owner.ShutdownCount++;
        }
    }

    private sealed class EventSceneBoundaryProbeModule : IGameModule
    {
        private readonly AssetGuid _targetScene;
        private readonly bool _failFirstSwap;
        private int _tick;
        public bool VerifiedRollbackPreservedEvents { get; private set; }
        public bool VerifiedCommitClearedEvents { get; private set; }

        public EventSceneBoundaryProbeModule(AssetGuid targetScene, bool failFirstSwap)
        {
            _targetScene = targetScene;
            _failFirstSwap = failFirstSwap;
        }

        public void OnStart(IGameContext context) { }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            _tick++;
            if (_tick == 1 && _failFirstSwap)
            {
                var ev = new TestTickEvent(1, 99);
                context.Events.Publish(in ev);
                var def = new TestNextTickEvent(777);
                context.Events.PublishDeferred(in def);
                context.Scenes.LoadScene(_targetScene);
            }
            else if (_tick == 2)
            {
                // Failed swap at end of tick 1 must NOT have cleared deferred event (promoted for tick 2).
                ReadOnlySpan<TestNextTickEvent> promoted = context.Events.Read<TestNextTickEvent>();
                VerifiedRollbackPreservedEvents = promoted.Length == 1 && promoted[0].Token == 777;
                var ev = new TestTickEvent(2, 55);
                context.Events.Publish(in ev);
                var def = new TestNextTickEvent(888);
                context.Events.PublishDeferred(in def);
                context.Scenes.LoadScene(_targetScene);
            }
            else if (_tick == 3)
            {
                // Committed swap at end of tick 2 cleared both active and deferred queues before OnSceneLoaded.
                if (context.Events.Count<TestNextTickEvent>() == 0 && context.Events.Count<TestTickEvent>() == 0)
                    VerifiedCommitClearedEvents = true;
            }
        }

        public void OnSceneLoaded(IGameContext context, SceneTransitionInfo transition)
        {
            Assert(context.Events.Count<TestTickEvent>() == 0 && context.Events.Count<TestNextTickEvent>() == 0,
                "EventBus must be empty when OnSceneLoaded runs");
        }

        public void OnShutdown(IGameContext context) { }
    }

    // Spec 0231 (M5-3): EntityBehaviour lifecycle, batched GetEntityStates, GameplayProfiler & 0 B steady-state checks.
    private static void TestBehaviourAndProfiler()
    {
        AssetGuid sceneA = AssetGuid.Parse("23100000-0000-4000-8000-000000000001");
        AssetGuid sceneB = AssetGuid.Parse("23100000-0000-4000-8000-000000000002");
        EntityGuid e1 = EntityGuid.Parse("23100001-0000-4000-8000-000000000001");
        EntityGuid e2 = EntityGuid.Parse("23100001-0000-4000-8000-000000000002");
        EntityGuid e3 = EntityGuid.Parse("23100001-0000-4000-8000-000000000003");
        EntityGuid e4 = EntityGuid.Parse("23100001-0000-4000-8000-000000000004");

        // 1. Negative validation on BehaviourHost.Attach.
        var guardHost = new BehaviourHost();
        bool threwNil = false;
        try { guardHost.Attach(default, new LifecycleTraceBehaviour("nil", 0, new List<string>())); }
        catch (ArgumentException) { threwNil = true; }
        Assert(threwNil, "Attach with nil EntityGuid must throw ArgumentException");

        bool threwNull = false;
        try { guardHost.Attach<LifecycleTraceBehaviour>(e1, null!); }
        catch (ArgumentNullException) { threwNull = true; }
        Assert(threwNull, "Attach with null behaviour must throw ArgumentNullException");

        var dupBeh = new LifecycleTraceBehaviour("dup", 0, new List<string>());
        guardHost.Attach(e1, dupBeh);
        bool threwDup = false;
        try { guardHost.Attach(e1, dupBeh); }
        catch (InvalidOperationException) { threwDup = true; }
        Assert(threwDup, "Double Attach on same behaviour instance must throw InvalidOperationException");

        // 2. Deterministic lifecycle order, Enabled/SetActive/Destroy sync, mid-tick Attach/Detach, scene transition & shutdown.
        var world = new HeadlessWorldView();
        world.SeedEntity(e1, TransformData.Identity, active: true);
        world.SeedEntity(e2, TransformData.Identity, active: true);
        world.SeedEntity(e3, TransformData.Identity, active: true);
        world.SeedEntity(e4, TransformData.Identity, active: true);
        var scenes = new HeadlessSceneManager(sceneA, new[] { sceneB });
        var lifecycleMod = new BehaviourLifecycleScenarioModule(e1, e2, e3, e4, sceneB);
        var lifecycleReplay = new InputReplay(sceneA, 1.0f / 60.0f, 7, Array.Empty<InputReplayEvent>());
        ReplayRunner.RunHeadless(lifecycleMod, world, lifecycleReplay, scenes: scenes);
        lifecycleMod.VerifyAll();

        // 3. Single batched GetEntityStates call per tick (0 single-entity probes) for 10 behaviours across 5 entities.
        var batchInner = new HeadlessWorldView();
        var batchGuids = new EntityGuid[5];
        for (int i = 0; i < batchGuids.Length; ++i)
        {
            batchGuids[i] = EntityGuid.Parse($"23100002-0000-4000-8000-{i + 1:x12}");
            batchInner.SeedEntity(batchGuids[i], TransformData.Identity, active: true);
        }
        var countingWorld = new CountingPhysicsWorldView(batchInner);
        var batchMod = new BatchedSyncProbeModule(batchGuids, countingWorld);
        ReplayRunner.RunHeadless(batchMod, countingWorld, new InputReplay(sceneA, 1.0f / 60.0f, 11, Array.Empty<InputReplayEvent>()));
        Assert(countingWorld.GetEntityStatesCalls == 10 && countingWorld.SingleProbeCalls == 0,
            $"BehaviourHost batched sync expected 10 GetEntityStates and 0 single probes, got batch={countingWorld.GetEntityStatesCalls} single={countingWorld.SingleProbeCalls}");

        // 4. GameplayProfiler: per-system timings/alloc attribution, slow-frame culprit, JSON/Save/Summary, and 0 B steady state.
        var profWorld = new HeadlessWorldView();
        for (int i = 0; i < 4; ++i)
            profWorld.SeedEntity(EntityGuid.Parse($"23100003-0000-4000-8000-{i + 1:x12}"), TransformData.Identity, active: true);

        var profMod = new ProfilerScenarioModule();
        var profiler = new GameplayProfiler(slowFrameThresholdMs: 1.5, maxSlowFrames: 8);
        profMod.Profiler = profiler;
        var profReplay = new InputReplay(sceneA, 1.0f / 60.0f, 80, Array.Empty<InputReplayEvent>());
        ReplayRunner.RunHeadless(profMod, profWorld, profReplay);

        Assert(profMod.SteadyAllocBytes == 0,
            $"BehaviourHost + GameplayProfiler steady-state allocated {profMod.SteadyAllocBytes} B across 45 ticks (expected 0 B)");

        GameplayProfileReport report = profiler.BuildReport();
        Assert(report.Schema == GameplayProfileReport.SchemaId, $"unexpected schema {report.Schema}");
        Assert(report.FixedTicks == 80 && report.UpdatePasses == 80, $"unexpected counts fixed={report.FixedTicks} upd={report.UpdatePasses}");
        Assert(report.Systems.Count == 5, $"expected 5 profiled systems, got {report.Systems.Count}");

        double pctSum = 0.0;
        GameplaySystemProfile? spikeProfile = null;
        GameplaySystemProfile? behFixedProfile = null;
        for (int i = 0; i < report.Systems.Count; ++i)
        {
            GameplaySystemProfile s = report.Systems[i];
            Assert(s.Invocations == 80, $"system {s.Name} expected 80 invocations, got {s.Invocations}");
            Assert(s.TotalMs >= 0.0 && s.MaxMs >= s.P95Ms && s.P95Ms >= s.P50Ms && s.P50Ms >= 0.0,
                $"system {s.Name} invalid percentile ordering");
            pctSum += s.PercentOfTotal;
            if (s.Name == "SpikeAlloc") spikeProfile = s;
            if (s.Name == "Atlantis.BehaviourFixed") behFixedProfile = s;
        }
        Assert(pctSum >= 99.5 && pctSum <= 100.5, $"PercentOfTotal sum out of bounds: {pctSum}");
        Assert(spikeProfile is not null && spikeProfile.TotalAllocatedBytes >= 8192 && spikeProfile.MaxAllocatedBytes >= 8192,
            $"SpikeAlloc allocation attribution mismatch: total={spikeProfile?.TotalAllocatedBytes} max={spikeProfile?.MaxAllocatedBytes}");
        Assert(behFixedProfile is not null, "Atlantis.BehaviourFixed missing from profile report");

        bool foundSpikeSlowFrame = false;
        for (int i = 0; i < report.SlowFrames.Count; ++i)
        {
            GameplaySlowFrame sf = report.SlowFrames[i];
            if (sf.Tick == 15 && sf.PhaseGroup == "FixedTick" && sf.TotalMs > 1.5 && sf.TopSystemName == "SpikeAlloc")
                foundSpikeSlowFrame = true;
        }
        Assert(foundSpikeSlowFrame, $"SlowFrames failed to attribute tick 15 spike to SpikeAlloc (count={report.SlowFrames.Count})");

        string json = report.ToJson();
        using (JsonDocument doc = JsonDocument.Parse(json))
        {
            JsonElement root = doc.RootElement;
            Assert(root.GetProperty("schema").GetString() == "atlantis.gameplay_profile/1", "JSON schema mismatch");
            Assert(root.GetProperty("fixedTicks").GetUInt64() == 80UL, "JSON fixedTicks mismatch");
            Assert(root.GetProperty("systems").GetArrayLength() == 5, "JSON systems length mismatch");
            Assert(root.GetProperty("slowFrames").GetArrayLength() >= 1, "JSON slowFrames empty");
        }

        string tmpJson = Path.Combine(Path.GetTempPath(), $"atlantis_m53_profile_{Environment.ProcessId}.json");
        try
        {
            report.Save(tmpJson);
            string saved = File.ReadAllText(tmpJson);
            Assert(saved == json, "GameplayProfileReport.Save content mismatch");
        }
        finally
        {
            try { if (File.Exists(tmpJson)) File.Delete(tmpJson); } catch { }
        }

        string md = report.FormatSummary();
        Assert(md.Contains("SpikeAlloc", StringComparison.Ordinal) &&
               md.Contains("Atlantis.BehaviourFixed", StringComparison.Ordinal) &&
               md.Contains("Slow passes", StringComparison.Ordinal),
            "FormatSummary missing expected sections");

        profiler.Reset();
        GameplayProfileReport afterReset = profiler.BuildReport();
        Assert(afterReset.FixedTicks == 0 && afterReset.UpdatePasses == 0 && afterReset.SlowFrames.Count == 0,
            "GameplayProfiler.Reset did not clear metrics");
    }

    private static void TestLiveBehaviourAndProfiler(Dictionary<string, string> opts)
    {
        AssetGuid sceneGuid = AssetGuid.Parse(opts["--scene-guid"]);
        EntityGuid existingCube = EntityGuid.Parse("05a37f62-c177-43db-a171-5a974592ae42");
        var replay = new InputReplay(sceneGuid, 1.0f / 60.0f, 12, Array.Empty<InputReplayEvent>());
        string tmpReplay = Path.Combine(Path.GetTempPath(), $"atlantis_m53_live_{Environment.ProcessId}.jsonl");
        try
        {
            replay.Save(tmpReplay);

            var headlessWorld = new HeadlessWorldView();
            headlessWorld.SeedEntity(existingCube, TransformData.Identity, active: true);
            var headlessMod = new M53LiveParityModule(existingCube);
            var headlessProfiler = new GameplayProfiler(slowFrameThresholdMs: 100.0, maxSlowFrames: 8);
            headlessMod.Profiler = headlessProfiler;
            ReplayRunner.RunHeadless(headlessMod, headlessWorld, replay);

            var liveMod = new M53LiveParityModule(existingCube);
            var liveProfiler = new GameplayProfiler(slowFrameThresholdMs: 100.0, maxSlowFrames: 8);
            liveMod.Profiler = liveProfiler;
            var hostOpts = new GameHostOptions
            {
                ApplicationName = "Atlantis M5-3 Live Behaviour & Profiler Parity Test",
                CatalogPath = opts["--catalog"],
                SceneGuid = sceneGuid,
                ShaderManifestPath = opts["--shader-manifest"],
                DefaultEnvironmentPath = opts["--env"],
                DefaultEnvironmentMetaPath = opts["--env-meta"],
                EnableValidationLayers = true,
                PlaybackReplayPath = tmpReplay,
                MaxFrames = 16,
            };
            using (var err = new StringWriter())
            {
                int rc = GameHost.Run(liveMod, hostOpts, err);
                string errText = err.ToString();
                Assert(rc == GameHost.ExitOk, $"live M5-3 parity failed rc={rc}: {errText}");
                Assert(!errText.Contains("VUID-", StringComparison.Ordinal) && !errText.Contains("Validation Error", StringComparison.Ordinal),
                    $"Vulkan validation error in M5-3 live test: {errText}");
            }

            Assert(liveMod.TicksRun == headlessMod.TicksRun &&
                   liveMod.BehaviourChecksum == headlessMod.BehaviourChecksum &&
                   liveMod.ComponentChecksum == headlessMod.ComponentChecksum &&
                   liveMod.EventChecksum == headlessMod.EventChecksum &&
                   liveMod.LifecycleLog == headlessMod.LifecycleLog,
                $"Headless vs Live M5-3 divergence: ticks={headlessMod.TicksRun}/{liveMod.TicksRun} beh={headlessMod.BehaviourChecksum}/{liveMod.BehaviourChecksum} comp={headlessMod.ComponentChecksum}/{liveMod.ComponentChecksum} ev={headlessMod.EventChecksum}/{liveMod.EventChecksum} log='{headlessMod.LifecycleLog}' vs '{liveMod.LifecycleLog}'");

            GameplayProfileReport liveReport = liveProfiler.BuildReport();
            Assert(liveReport.Schema == GameplayProfileReport.SchemaId && liveReport.FixedTicks == 12 && liveReport.UpdatePasses >= 1,
                $"Live profile report invalid: fixed={liveReport.FixedTicks} upd={liveReport.UpdatePasses}");
            using JsonDocument doc = JsonDocument.Parse(liveReport.ToJson());
            Assert(doc.RootElement.GetProperty("systems").GetArrayLength() >= 4, "Live profile missing expected systems");
        }
        finally
        {
            try { if (File.Exists(tmpReplay)) File.Delete(tmpReplay); } catch { }
        }
    }

    private sealed class LifecycleTraceBehaviour : EntityBehaviour
    {
        private readonly string _tag;
        private readonly int _order;
        private readonly List<string> _log;
        public Action<IGameContext, LifecycleTraceBehaviour>? FixedHook;
        public int EnableCount;
        public int StartCount;
        public int FixedCount;
        public int UpdateCount;
        public int DisableCount;
        public int DestroyCount;

        public LifecycleTraceBehaviour(string tag, int order, List<string> log)
        {
            _tag = tag;
            _order = order;
            _log = log;
        }

        public override int ExecutionOrder => _order;
        public override void OnEnable(IGameContext context) { EnableCount++; _log.Add($"{_tag}:OnEnable"); }
        public override void OnStart(IGameContext context) { StartCount++; _log.Add($"{_tag}:OnStart"); }
        public override void OnFixedUpdate(IGameContext context, float fixedDeltaTime)
        {
            FixedCount++;
            _log.Add($"{_tag}:Fixed@{context.TickCount}");
            FixedHook?.Invoke(context, this);
        }
        public override void OnUpdate(IGameContext context, float deltaTime) { UpdateCount++; _log.Add($"{_tag}:Update@{context.TickCount}"); }
        public override void OnDisable(IGameContext context) { DisableCount++; _log.Add($"{_tag}:OnDisable"); }
        public override void OnDestroy(IGameContext context) { DestroyCount++; _log.Add($"{_tag}:OnDestroy"); }
    }

    private sealed class BehaviourLifecycleScenarioModule : SystemGameModule
    {
        private readonly EntityGuid _e1, _e2, _e3, _e4;
        private readonly AssetGuid _sceneB;
        private readonly BehaviourHost _host = new();
        private readonly List<string> _log = new();
        private readonly LifecycleTraceBehaviour _bLate;
        private readonly LifecycleTraceBehaviour _bEarlyA;
        private readonly LifecycleTraceBehaviour _bEarlyB;
        private readonly LifecycleTraceBehaviour _bSib;
        private readonly LifecycleTraceBehaviour _bMid;
        private readonly LifecycleTraceBehaviour _bPostScene;
        private bool _verifiedGetBehaviours;
        private bool _verifiedReuseRefusal;
        private bool _verifiedSceneCleared;

        public BehaviourLifecycleScenarioModule(EntityGuid e1, EntityGuid e2, EntityGuid e3, EntityGuid e4, AssetGuid sceneB)
        {
            _e1 = e1; _e2 = e2; _e3 = e3; _e4 = e4; _sceneB = sceneB;
            _bLate = new LifecycleTraceBehaviour("Late", 10, _log);
            _bEarlyA = new LifecycleTraceBehaviour("EarlyA", -5, _log);
            _bEarlyB = new LifecycleTraceBehaviour("EarlyB", -5, _log);
            _bSib = new LifecycleTraceBehaviour("Sib", 0, _log);
            _bMid = new LifecycleTraceBehaviour("Mid", 1, _log);
            _bPostScene = new LifecycleTraceBehaviour("Post", 0, _log);
        }

        protected override void ConfigureSystems(SystemScheduler scheduler)
        {
            scheduler.Add(new ScenarioDriverSystem(this));
            scheduler.AddBehaviours(_host, fixedOrder: 10, updateOrder: 10);
        }

        public override void OnStart(IGameContext context)
        {
            base.OnStart(context);
            // Attach out of order to prove deterministic (ExecutionOrder, AttachSequence) sorting.
            _host.Attach(_e1, _bLate);
            _host.Attach(_e4, _bEarlyA);
            _host.Attach(_e2, _bEarlyB);
            _host.Attach(_e1, _bSib);

            _bEarlyA.FixedHook = (ctx, _) =>
            {
                if (ctx.TickCount == 1)
                {
                    // Mid-iteration Attach on e3 and deferred native SetActive(e2, false).
                    _host.Attach(_e3, _bMid);
                    ctx.Commands.SetActive(_e2, false);
                }
                else if (ctx.TickCount == 3)
                {
                    ctx.Commands.SetActive(_e2, true);
                    ctx.Commands.Destroy(_e3);
                    _host.Detach(_bSib);
                }
            };
        }

        public override void OnSceneLoaded(IGameContext context, SceneTransitionInfo transition)
        {
            base.OnSceneLoaded(context, transition);
            _verifiedSceneCleared = _host.Count == 0 && _bEarlyA.IsDestroyed && _bEarlyB.IsDestroyed;
            if (transition.CurrentSceneGuid == _sceneB)
            {
                EntityGuid post = context.Commands.Spawn(TransformData.Identity, active: true);
                _host.Attach(post, _bPostScene);
            }
        }

        public void VerifyAll()
        {
            // Verify tick-0 deterministic order: EarlyA -> EarlyB -> Sib -> Late.
            int idxEA = _log.IndexOf("EarlyA:Fixed@0");
            int idxEB = _log.IndexOf("EarlyB:Fixed@0");
            int idxSib = _log.IndexOf("Sib:Fixed@0");
            int idxLate = _log.IndexOf("Late:Fixed@0");
            Assert(idxEA >= 0 && idxEA < idxEB && idxEB < idxSib && idxSib < idxLate,
                $"Deterministic (Order, AttachSeq) failed: {string.Join(", ", _log)}");
            Assert(_log.IndexOf("EarlyA:OnEnable") < _log.IndexOf("EarlyA:OnStart") &&
                   _log.IndexOf("EarlyA:OnStart") < idxEA &&
                   idxEA < _log.IndexOf("EarlyA:Update@1"),
                $"Lifecycle hook ordering Enable->Start->Fixed->Update violated: {string.Join(", ", _log)}");
            Assert(_bEarlyA.EntityRef.IsValid && _bEarlyA.EntityRef.Generation >= 1UL, "EntityRef generation not populated");

            // bMid attached during tick 1 FixedUpdate must NOT run Update@2 before OnEnable/OnStart on tick 2.
            Assert(_log.IndexOf("Mid:Update@2") < 0 && _log.IndexOf("Mid:OnEnable") >= 0 &&
                   _log.IndexOf("Mid:OnEnable") < _log.IndexOf("Mid:Fixed@2") &&
                   _log.IndexOf("Mid:Fixed@2") < _log.IndexOf("Mid:Update@3"),
                $"Mid-iteration attached behaviour ran prematurely: {string.Join(", ", _log)}");
            // bSib disabled on tick 1, re-enabled on tick 2 (StartCount stays 1), detached on tick 3.
            Assert(_bSib.EnableCount == 2 && _bSib.StartCount == 1 && _bSib.DisableCount == 2 &&
                   _bSib.DestroyCount == 1 && _bSib.IsDestroyed,
                $"bSib lifecycle counts mismatch: en={_bSib.EnableCount} st={_bSib.StartCount} dis={_bSib.DisableCount} des={_bSib.DestroyCount}");
            // bEarlyB deactivated via native SetActive(false) on tick 2, re-activated on tick 4 (StartCount stays 1).
            Assert(_bEarlyB.EnableCount == 2 && _bEarlyB.StartCount == 1 && _bEarlyB.DisableCount == 2 && _bEarlyB.DestroyCount == 1,
                $"bEarlyB native SetActive sync mismatch: en={_bEarlyB.EnableCount} st={_bEarlyB.StartCount} dis={_bEarlyB.DisableCount} des={_bEarlyB.DestroyCount}");
            // bMid torn down automatically on native Destroy(e3).
            Assert(_bMid.DestroyCount == 1 && _bMid.DisableCount == 1 && _bMid.IsDestroyed,
                $"bMid native Destroy teardown mismatch: dis={_bMid.DisableCount} des={_bMid.DestroyCount}");
            // bLate detached by DetachAll(e1) on tick 4.
            Assert(_bLate.DestroyCount == 1 && _bLate.IsDestroyed, "bLate DetachAll teardown failed");
            // Post-scene behaviour torn down cleanly by OnShutdown.
            Assert(_verifiedGetBehaviours && _verifiedReuseRefusal && _verifiedSceneCleared &&
                   _bPostScene.DestroyCount == 1 && _host.Count == 0,
                $"Lifecycle assertions failed: get={_verifiedGetBehaviours} reuse={_verifiedReuseRefusal} sceneClr={_verifiedSceneCleared} postDes={_bPostScene.DestroyCount} count={_host.Count}");
        }

        private sealed class ScenarioDriverSystem : IGameSystem
        {
            private readonly BehaviourLifecycleScenarioModule _m;
            private readonly List<EntityBehaviour> _scratch = new(4);
            public ScenarioDriverSystem(BehaviourLifecycleScenarioModule m) => _m = m;
            public string Name => "ScenarioDriver";
            public SystemPhase Phase => SystemPhase.FixedPrePhysics;
            public void OnTick(IGameContext context, float deltaTime)
            {
                if (context.TickCount == 1)
                {
                    _m._bSib.Enabled = false;
                }
                else if (context.TickCount == 2)
                {
                    _m._bSib.Enabled = true;
                    _m._host.GetBehaviours(_m._e1, _scratch);
                    _m._verifiedGetBehaviours = _scratch.Count == 2 &&
                        ReferenceEquals(_scratch[0], _m._bSib) && ReferenceEquals(_scratch[1], _m._bLate);
                }
                else if (context.TickCount == 4)
                {
                    bool threwReuse = false;
                    try { _m._host.Attach(_m._e4, _m._bSib); }
                    catch (InvalidOperationException) { threwReuse = true; }
                    _m._verifiedReuseRefusal = threwReuse;
                    int detached = _m._host.DetachAll(_m._e1);
                    Assert(detached == 1, $"expected DetachAll(e1) to detach 1 remaining behaviour (bLate), got {detached}");
                }
                else if (context.TickCount == 5)
                {
                    context.Scenes.LoadScene(_m._sceneB);
                }
            }
        }
    }

    private sealed class BatchedSyncProbeModule : SystemGameModule
    {
        private readonly EntityGuid[] _guids;
        private readonly CountingPhysicsWorldView _world;
        private readonly BehaviourHost _host = new();

        public BatchedSyncProbeModule(EntityGuid[] guids, CountingPhysicsWorldView world)
        {
            _guids = guids;
            _world = world;
        }

        protected override void ConfigureSystems(SystemScheduler scheduler)
        {
            scheduler.Add(new CounterResetSystem(_world));
            scheduler.AddBehaviours(_host);
        }

        public override void OnStart(IGameContext context)
        {
            base.OnStart(context);
            for (int i = 0; i < _guids.Length; ++i)
            {
                _host.Attach(_guids[i], new SteadyCounterBehaviour());
                _host.Attach(_guids[i], new SteadyCounterBehaviour());
            }
        }

        private sealed class CounterResetSystem : IGameSystem
        {
            private readonly CountingPhysicsWorldView _world;
            public CounterResetSystem(CountingPhysicsWorldView world) => _world = world;
            public string Name => "CounterReset";
            public SystemPhase Phase => SystemPhase.FixedPrePhysics;
            public void OnTick(IGameContext context, float deltaTime)
            {
                if (context.TickCount == 1)
                {
                    _world.GetEntityStatesCalls = 0;
                    _world.SingleProbeCalls = 0;
                }
            }
        }
    }

    private sealed class SteadyCounterBehaviour : EntityBehaviour
    {
        public int FixedTicks;
        public int UpdateTicks;
        public override void OnFixedUpdate(IGameContext context, float fixedDeltaTime) => FixedTicks++;
        public override void OnUpdate(IGameContext context, float deltaTime) => UpdateTicks++;
    }

    private sealed class ProfilerScenarioModule : SystemGameModule
    {
        private readonly BehaviourHost _host = new();
        private long _allocBeforeSteady;
        public long SteadyAllocBytes { get; private set; }
        public long Sink;

        protected override void ConfigureSystems(SystemScheduler scheduler)
        {
            scheduler.Add(new FastSimSystem(this));
            scheduler.Add(new SpikeAllocSystem(this));
            scheduler.AddBehaviours(_host, fixedOrder: 5, updateOrder: 5);
            scheduler.Add(new SteadyObserverSystem(this));
        }

        public override void OnStart(IGameContext context)
        {
            base.OnStart(context);
            for (int i = 0; i < 4; ++i)
            {
                EntityGuid g = EntityGuid.Parse($"23100003-0000-4000-8000-{i + 1:x12}");
                context.Components.Set(g, new QueryCompA { Value = i + 1 });
                _host.Attach(g, new SteadyComponentMutatorBehaviour());
            }
        }

        private sealed class SteadyComponentMutatorBehaviour : EntityBehaviour
        {
            public override void OnFixedUpdate(IGameContext context, float fixedDeltaTime)
            {
                ref QueryCompA c = ref GetComponentRef<QueryCompA>(context);
                c.Value++;
            }
        }

        private sealed class FastSimSystem : IGameSystem
        {
            private readonly ProfilerScenarioModule _m;
            public FastSimSystem(ProfilerScenarioModule m) => _m = m;
            public string Name => "FastSim";
            public SystemPhase Phase => SystemPhase.FixedPrePhysics;
            public void OnTick(IGameContext context, float deltaTime)
            {
                if (context.TickCount == 30) _m._allocBeforeSteady = GC.GetAllocatedBytesForCurrentThread();
                _m.Sink += (long)context.TickCount;
            }
        }

        private sealed class SpikeAllocSystem : IGameSystem
        {
            private readonly ProfilerScenarioModule _m;
            private byte[]? _keep;
            public SpikeAllocSystem(ProfilerScenarioModule m) => _m = m;
            public string Name => "SpikeAlloc";
            public SystemPhase Phase => SystemPhase.FixedSimulation;
            public void OnTick(IGameContext context, float deltaTime)
            {
                if (context.TickCount == 15)
                {
                    long target = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 0.0025);
                    while (Stopwatch.GetTimestamp() < target) _m.Sink++;
                }
                else if (context.TickCount == 16)
                {
                    _keep = new byte[8192];
                    _m.Sink += _keep.Length;
                }
            }
        }

        private sealed class SteadyObserverSystem : IGameSystem
        {
            private readonly ProfilerScenarioModule _m;
            public SteadyObserverSystem(ProfilerScenarioModule m) => _m = m;
            public string Name => "SteadyObserver";
            public SystemPhase Phase => SystemPhase.RenderUpdate;
            public void OnTick(IGameContext context, float deltaTime)
            {
                if (context.TickCount == 75)
                    _m.SteadyAllocBytes = GC.GetAllocatedBytesForCurrentThread() - _m._allocBeforeSteady;
            }
        }
    }

    private sealed class M53LiveParityModule : SystemGameModule
    {
        private readonly EntityGuid _cubeGuid;
        private readonly BehaviourHost _host = new();
        private readonly StringBuilder _log = new();
        private EntityGuid _spawnedGuid;
        public int TicksRun { get; private set; }
        public long BehaviourChecksum { get; private set; }
        public long ComponentChecksum { get; private set; }
        public long EventChecksum { get; private set; }
        public string LifecycleLog => _log.ToString();

        public M53LiveParityModule(EntityGuid cubeGuid) => _cubeGuid = cubeGuid;

        protected override void ConfigureSystems(SystemScheduler scheduler)
        {
            scheduler.Add(new ParityPrepSystem(this));
            scheduler.AddBehaviours(_host, fixedOrder: 5, updateOrder: 5);
            scheduler.Add(new ParityPostSystem(this));
        }

        public override void OnStart(IGameContext context)
        {
            base.OnStart(context);
            context.Components.Set(_cubeGuid, new QueryCompA { Value = 10 });
            context.Components.Set(_cubeGuid, new QueryCompB { Scale = 2.0f });
            _host.Attach(_cubeGuid, new ParityEntityBehaviour(this, "Cube", 1));

            _spawnedGuid = context.Commands.Spawn(TransformData.Identity, active: true);
            context.Commands.SetComponent(_spawnedGuid, new QueryCompA { Value = 5 });
            context.Commands.SetComponent(_spawnedGuid, new QueryCompB { Scale = 3.0f });
            _host.Attach(_spawnedGuid, new ParityEntityBehaviour(this, "Spawned", 2));
        }

        private sealed class ParityEntityBehaviour : EntityBehaviour
        {
            private readonly M53LiveParityModule _m;
            private readonly string _label;
            private readonly int _order;
            public ParityEntityBehaviour(M53LiveParityModule m, string label, int order)
            {
                _m = m; _label = label; _order = order;
            }
            public override int ExecutionOrder => _order;
            public override void OnEnable(IGameContext context) => _m._log.Append(_label).Append(":En;");
            public override void OnStart(IGameContext context) => _m._log.Append(_label).Append(":St;");
            public override void OnFixedUpdate(IGameContext context, float fixedDeltaTime)
            {
                ref QueryCompA a = ref GetComponentRef<QueryCompA>(context);
                a.Value += _order;
                _m.BehaviourChecksum += a.Value;
                var ev = new TestTickEvent(_order, a.Value);
                context.Events.Publish(in ev);
            }
            public override void OnDisable(IGameContext context) => _m._log.Append(_label).Append(":Dis;");
            public override void OnDestroy(IGameContext context) => _m._log.Append(_label).Append(":Des;");
        }

        private sealed class ParityPrepSystem : IGameSystem
        {
            private readonly M53LiveParityModule _m;
            public ParityPrepSystem(M53LiveParityModule m) => _m = m;
            public string Name => "ParityPrep";
            public SystemPhase Phase => SystemPhase.FixedPrePhysics;
            public void OnTick(IGameContext context, float deltaTime)
            {
                if (context.TickCount == 4) context.Commands.SetActive(_m._spawnedGuid, false);
                else if (context.TickCount == 6) context.Commands.SetActive(_m._spawnedGuid, true);
                else if (context.TickCount == 8) context.Commands.Destroy(_m._spawnedGuid);
            }
        }

        private sealed class ParityPostSystem : IGameSystem
        {
            private readonly M53LiveParityModule _m;
            public ParityPostSystem(M53LiveParityModule m) => _m = m;
            public string Name => "ParityPost";
            public SystemPhase Phase => SystemPhase.FixedPostPhysics;
            public void OnTick(IGameContext context, float deltaTime)
            {
                ReadOnlySpan<TestTickEvent> evs = context.Events.Read<TestTickEvent>();
                for (int i = 0; i < evs.Length; ++i) _m.EventChecksum += evs[i].Seq * 100 + evs[i].Delta;
                foreach (var row in context.Components.Query<QueryCompA, QueryCompB>())
                    _m.ComponentChecksum += row.First.Value * (int)row.Second.Scale;
                _m.TicksRun++;
            }
        }
    }

    // Spec 0232 (M5-4): AnimationStateMachine, AnimationEvent/EventBus, 0 B steady state & HeadlessAssetLoader sequencing.
    private static void TestAnimationStateMachineAndAsyncAssets()
    {
        // 1. Fail-fast AnimationGraphBuilder validation.
        static void ExpectGraphFail(Action a, string label)
        {
            bool threw = false;
            try { a(); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { threw = true; }
            Assert(threw, $"AnimationGraphBuilder '{label}' must fail fast");
        }

        ExpectGraphFail(() => new AnimationGraphBuilder().Build(), "empty-graph");
        ExpectGraphFail(() =>
        {
            var b = new AnimationGraphBuilder();
            b.AddState("Idle", "Idle");
            b.AddState("Idle", "Idle2");
        }, "dup-state");
        ExpectGraphFail(() =>
        {
            var b = new AnimationGraphBuilder();
            AnimationParamId f = b.AddFloat("Speed");
            AnimationStateId s0 = b.AddState("Idle", "Idle");
            AnimationStateId s1 = b.AddState("Run", "Run");
            b.AddTransition(s0, s1, conditions: AnimationCondition.IsTrue(f));
            b.Build();
        }, "op-kind-mismatch");
        ExpectGraphFail(() =>
        {
            var b = new AnimationGraphBuilder();
            b.AddState("Bad", "Bad", events: new[] { new AnimationTimelineEventDef(1.5f, 1) });
        }, "event-out-of-range");

        // 2. Full state-machine transitions, AnyState priority, Trigger consumption, HasExitTime, loop-wrap events & Destroy cleanup.
        var gb = new AnimationGraphBuilder();
        AnimationParamId pSpeed = gb.AddFloat("Speed", 0.0f);
        AnimationParamId pGrounded = gb.AddBool("IsGrounded", true);
        AnimationParamId pCombo = gb.AddInt("Combo", 0);
        AnimationParamId pAttack = gb.AddTrigger("Attack");
        AnimationParamId pHit = gb.AddTrigger("Hit");

        AnimationStateId stIdle = gb.AddState("Idle", "Idle", loop: true, speed: 1.0f,
            events: new[] { new AnimationTimelineEventDef(0.0f, 10, 1), new AnimationTimelineEventDef(0.5f, 11, 2) }, isDefault: true);
        AnimationStateId stRun = gb.AddState("Run", "Run", loop: true, speed: 1.0f,
            events: new[] { new AnimationTimelineEventDef(0.0f, 20, 1), new AnimationTimelineEventDef(0.5f, 21, 2), new AnimationTimelineEventDef(1.0f, 22, 3) });
        AnimationStateId stAttack = gb.AddState("Attack", "Attack", loop: false, speed: 1.0f,
            events: new[] { new AnimationTimelineEventDef(0.5f, 30, 99), new AnimationTimelineEventDef(1.0f, 31, 100) });
        AnimationStateId stHurt = gb.AddState("Hurt", "Hurt", loop: false, speed: 1.0f,
            events: new[] { new AnimationTimelineEventDef(0.0f, 40, 7) });

        gb.AddAnyStateTransition(stHurt, blendDurationSeconds: 0.05f, priority: -10, canTransitionToSelf: false,
            AnimationCondition.Triggered(pHit));
        gb.AddTransition(stIdle, stRun, blendDurationSeconds: 0.1f, priority: 0,
            conditions: new[] { AnimationCondition.Greater(pSpeed, 0.5f), AnimationCondition.IsTrue(pGrounded) });
        gb.AddTransition(stRun, stIdle, blendDurationSeconds: 0.1f, priority: 0,
            conditions: new[] { AnimationCondition.LessOrEqual(pSpeed, 0.5f) });
        gb.AddTransition(stRun, stAttack, blendDurationSeconds: 0.05f, priority: -5,
            conditions: new[] { AnimationCondition.Triggered(pAttack), AnimationCondition.GreaterOrEqual(pCombo, 1) });
        gb.AddTransition(stAttack, stIdle, blendDurationSeconds: 0.08f, hasExitTime: true, exitTimeNormalized: 1.0f, priority: 0);
        gb.AddTransition(stHurt, stIdle, blendDurationSeconds: 0.05f, hasExitTime: true, exitTimeNormalized: 1.0f, priority: 0);
        AnimationGraph graph = gb.Build();

        AssetGuid sceneA = AssetGuid.Parse("23200000-0000-4000-8000-000000000001");
        AssetGuid sceneB = AssetGuid.Parse("23200000-0000-4000-8000-000000000002");
        EntityGuid hero = EntityGuid.Parse("23200001-0000-4000-8000-000000000001");

        var world = new HeadlessWorldView();
        world.SeedEntity(hero, TransformData.Identity, active: true);
        var anims = new HeadlessAnimationView();
        anims.RegisterClip(hero, new AnimationClipInfo("Idle", 0.5f, true, 2u));
        anims.RegisterClip(hero, new AnimationClipInfo("Run", 0.25f, true, 2u));
        anims.RegisterClip(hero, new AnimationClipInfo("Attack", 0.2f, true, 2u));
        anims.RegisterClip(hero, new AnimationClipInfo("Hurt", 0.2f, true, 2u));

        var smMod = new AnimStateMachineScenarioModule(hero, graph, pSpeed, pGrounded, pCombo, pAttack, pHit, stIdle, stRun, stAttack, stHurt);
        ReplayRunner.RunHeadless(smMod, world, new InputReplay(sceneA, 0.05f, 35, Array.Empty<InputReplayEvent>()), animations: anims);
        smMod.Verify();

        // 3. Batched GetEntityStates (1 call/tick, 0 single probes) + 0 B steady-state allocations across transitions & loop wraps.
        var batchInner = new HeadlessWorldView();
        var batchAnims = new HeadlessAnimationView();
        var batchGuids = new EntityGuid[8];
        for (int i = 0; i < batchGuids.Length; ++i)
        {
            batchGuids[i] = EntityGuid.Parse($"23200002-0000-4000-8000-{i + 1:x12}");
            batchInner.SeedEntity(batchGuids[i], TransformData.Identity, active: true);
            batchAnims.RegisterClip(batchGuids[i], new AnimationClipInfo("Idle", 0.5f, true, 2u));
            batchAnims.RegisterClip(batchGuids[i], new AnimationClipInfo("Run", 0.25f, true, 2u));
            batchAnims.RegisterClip(batchGuids[i], new AnimationClipInfo("Attack", 0.2f, true, 2u));
            batchAnims.RegisterClip(batchGuids[i], new AnimationClipInfo("Hurt", 0.2f, true, 2u));
        }
        var countingWorld = new CountingPhysicsWorldView(batchInner);
        var steadyMod = new AnimSteadyAllocModule(batchGuids, countingWorld, graph, pSpeed);
        ReplayRunner.RunHeadless(steadyMod, countingWorld, new InputReplay(sceneA, 0.05f, 80, Array.Empty<InputReplayEvent>()), animations: batchAnims);
        Assert(countingWorld.GetEntityStatesCalls == 50 && countingWorld.SingleProbeCalls == 0,
            $"AnimatorHost batched sync expected 50 GetEntityStates (ticks 30..79) and 0 single probes, got batch={countingWorld.GetEntityStatesCalls} single={countingWorld.SingleProbeCalls}");
        Assert(steadyMod.SteadyAllocBytes == 0,
            $"AnimatorHost + HeadlessAnimationView + EventBus steady-state allocated {steadyMod.SteadyAllocBytes} B (expected 0 B)");
        Assert(steadyMod.SteadyEventsObserved > 0 && steadyMod.SteadyStateChangesObserved > 0,
            $"Expected steady-state animation events and transitions, got ev={steadyMod.SteadyEventsObserved} sc={steadyMod.SteadyStateChangesObserved}");

        // 4. HeadlessAssetLoader sequencing: Pending -> Loading -> Ready, Cancel, RefCount Release, Failed swap rollback & Committed switch auto-cancel.
        AssetGuid meshA = AssetGuid.Parse("23200003-0000-4000-8000-000000000001");
        AssetGuid meshB = AssetGuid.Parse("23200003-0000-4000-8000-000000000002");
        AssetGuid matA = AssetGuid.Parse("23200003-0000-4000-8000-000000000003");
        AssetGuid badMesh = AssetGuid.Parse("23200003-0000-4000-8000-000000000bad");
        AssetGuid cancelSwitchMesh = AssetGuid.Parse("23200003-0000-4000-8000-000000000004");

        var assetLoader = new HeadlessAssetLoader(defaultDelayTicks: 2, requireRegistration: true);
        assetLoader.RegisterAsset(meshA, AssetLoadKind.Mesh, delayTicks: 2);
        assetLoader.RegisterAsset(meshB, AssetLoadKind.Mesh, delayTicks: 3);
        assetLoader.RegisterAsset(matA, AssetLoadKind.Material, delayTicks: 1);
        assetLoader.RegisterAsset(sceneB, AssetLoadKind.Scene, delayTicks: 2);
        assetLoader.RegisterAsset(cancelSwitchMesh, AssetLoadKind.Mesh, delayTicks: 3);
        assetLoader.RegisterAsset(badMesh, AssetLoadKind.Mesh, delayTicks: 1, shouldFail: true);

        var assetScenes = new HeadlessSceneManager(sceneA, new[] { sceneB });
        int swapAttempt = 0;
        var assetMod = new HeadlessAssetSequencingModule(meshA, meshB, matA, badMesh, cancelSwitchMesh, sceneB);
        ReplayRunner.RunHeadless(assetMod, new HeadlessWorldView(), new InputReplay(sceneA, 1.0f / 60.0f, 10, Array.Empty<InputReplayEvent>()),
            scenes: assetScenes, sceneSwapHook: _ => ++swapAttempt > 1, assets: assetLoader);
        Assert(assetMod.PassedAllChecks, "HeadlessAssetSequencingModule did not pass all checks");
    }

    private static void TestLiveAnimationStateMachineAndAsyncAssets(Dictionary<string, string> opts)
    {
        string importerExe = opts["--importer"];
        string cookerExe = opts["--cooker"];
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_m54_live_{Environment.ProcessId}");
        string contentDir = Path.Combine(tmpDir, "content");
        string assetsDir = Path.Combine(tmpDir, "assets");
        string cookedDir = Path.Combine(tmpDir, "cooked");
        string rigImportDir = Path.Combine(cookedDir, "imports", "rigged", "import");
        string rigCookedDir = Path.Combine(cookedDir, "imports", "rigged", "cooked");
        string propImportDir = Path.Combine(cookedDir, "imports", "rigid", "import");
        string propCookedDir = Path.Combine(cookedDir, "imports", "rigid", "cooked");
        string tmpReplay = Path.Combine(tmpDir, "parity.jsonl");

        Directory.CreateDirectory(Path.Combine(contentDir, "rigged"));
        Directory.CreateDirectory(Path.Combine(contentDir, "rigid"));
        Directory.CreateDirectory(Path.Combine(assetsDir, "scenes"));
        Directory.CreateDirectory(rigCookedDir);
        Directory.CreateDirectory(propCookedDir);

        try
        {
            var utf8 = new UTF8Encoding(false);
            string riggedGltf = Path.Combine(contentDir, "rigged", "rigged.gltf");
            string rigidGltf = Path.Combine(contentDir, "rigid", "rigid.gltf");
            File.WriteAllText(riggedGltf, BuildMinimalAnimatedGltf(skinned: true), utf8);
            File.WriteAllText(rigidGltf, BuildMinimalAnimatedGltf(skinned: false), utf8);

            const string sceneAGuidStr = "232b0000-0000-4000-8000-000000000010";
            const string sceneBGuidStr = "232b0000-0000-4000-8000-000000000020";
            AssetGuid sceneAGuid = AssetGuid.Parse(sceneAGuidStr);
            AssetGuid sceneBGuid = AssetGuid.Parse(sceneBGuidStr);

            string catalogSource = Path.Combine(assetsDir, "asset_catalog.txt");
            File.WriteAllText(catalogSource,
                "atlantis_asset_catalog_source_version: 1\n" +
                "entry_count: 4\n" +
                $"asset: guid={sceneAGuidStr} type=scene root=assets path=scenes/scene_a.scene.txt\n" +
                $"asset: guid={sceneBGuidStr} type=scene root=assets path=scenes/scene_b.scene.txt\n" +
                "asset: guid=232b0000-0000-4000-8000-000000000001 type=gltf_import root=content path=rigged/rigged.gltf\n" +
                "asset: guid=232b0000-0000-4000-8000-000000000002 type=gltf_import root=content path=rigid/rigid.gltf\n", utf8);

            RunTool(importerExe, $"--input=\"{riggedGltf}\" --output-dir=\"{rigImportDir}\" --name=rigged --content-root=\"{Path.Combine(contentDir, "rigged")}\" --catalog-source=\"{catalogSource}\"", "atlantis_gltf_importer");
            RunTool(cookerExe, $"--kind=cook-manifest --import-dir=\"{rigImportDir}\" --cooked-dir=\"{rigCookedDir}\" --content-parent=\"{contentDir}\"", "atlantis_asset_cooker");
            RunTool(importerExe, $"--input=\"{rigidGltf}\" --output-dir=\"{propImportDir}\" --name=rigid --content-root=\"{Path.Combine(contentDir, "rigid")}\" --catalog-source=\"{catalogSource}\"", "atlantis_gltf_importer");
            RunTool(cookerExe, $"--kind=cook-manifest --import-dir=\"{propImportDir}\" --cooked-dir=\"{propCookedDir}\" --content-parent=\"{contentDir}\"", "atlantis_asset_cooker");

            string riggedMeshGuidStr = ExtractFirstMeshGuidFromCatalog(Path.Combine(rigImportDir, "import.catalog.txt"));
            string rigidMeshGuidStr = ExtractFirstMeshGuidFromCatalog(Path.Combine(propImportDir, "import.catalog.txt"));
            AssetGuid rigidMeshGuid = AssetGuid.Parse(rigidMeshGuidStr);

            EntityGuid heroEntity = EntityGuid.Parse("232b0000-0000-4000-8000-000000000101");
            EntityGuid propEntity = EntityGuid.Parse("232b0000-0000-4000-8000-000000000102");
            string sceneASrc = Path.Combine(assetsDir, "scenes", "scene_a.scene.txt");
            string sceneBSrc = Path.Combine(assetsDir, "scenes", "scene_b.scene.txt");
            // Scene A references ONLY riggedMeshGuid; rigidMeshGuid is uncached until async-loaded.
            File.WriteAllText(sceneASrc,
                "atlantis_scene_source_version: 7\n" +
                "node_count: 2\n" +
                "active_camera: 2\n" +
                $"node: node_id=1 guid={heroEntity} parent=none position=-0.5 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 mesh={riggedMeshGuidStr}\n" +
                "node: node_id=2 guid=232b0000-0000-4000-8000-000000000103 parent=none position=0.0 0.5 3.2 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 camera_fov_y=1.04719758 camera_near_z=0.1 camera_far_z=100.0\n",
                utf8);
            File.WriteAllText(sceneBSrc,
                "atlantis_scene_source_version: 7\n" +
                "node_count: 2\n" +
                "active_camera: 2\n" +
                $"node: node_id=1 guid={propEntity} parent=none position=0.5 0.0 0.0 rotation=0.0 0.0 0.0 scale=0.8 0.8 0.8 mesh={rigidMeshGuidStr}\n" +
                "node: node_id=2 guid=232b0000-0000-4000-8000-000000000104 parent=none position=0.0 0.5 3.2 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0 camera_fov_y=1.04719758 camera_near_z=0.1 camera_far_z=100.0\n",
                utf8);

            RunCooker(cookerExe, $"--kind=scene --source=\"{sceneASrc}\" --asset-root=\"{assetsDir}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSource}\"");
            RunCooker(cookerExe, $"--kind=scene --source=\"{sceneBSrc}\" --asset-root=\"{assetsDir}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSource}\"");

            string declPath = Path.Combine(cookedDir, "declarations.txt");
            string fragPath = Path.Combine(cookedDir, "fragments.txt");
            string cookedCatalog = Path.Combine(cookedDir, "asset_catalog.txt");
            File.WriteAllText(declPath,
                "gltf_import\tcontent\trigged/rigged.gltf\n" +
                "gltf_import\tcontent\trigid/rigid.gltf\n" +
                "scene\tassets\tscenes/scene_a.scene.txt\n" +
                "scene\tassets\tscenes/scene_b.scene.txt\n", utf8);
            string[] frags = {
                Path.Combine(rigImportDir, "import.catalog.txt"),
                Path.Combine(propImportDir, "import.catalog.txt"),
                Path.Combine(cookedDir, "scenes", "scene_a.ascene.catalog.txt"),
                Path.Combine(cookedDir, "scenes", "scene_b.ascene.catalog.txt"),
            };
            File.WriteAllText(fragPath, string.Join("\n", frags) + "\n", utf8);
            RunCooker(cookerExe, $"--kind=assemble-catalog --catalog-source=\"{catalogSource}\" --declarations=\"{declPath}\" --fragment-list=\"{fragPath}\" --out=\"{cookedCatalog}\"");

            // 1. Run Headless AnimationStateMachine parity reference (30 fixed ticks at dt=0.05s).
            var parityReplay = new InputReplay(sceneAGuid, 0.05f, 30, Array.Empty<InputReplayEvent>());
            var headlessWorld = new HeadlessWorldView();
            headlessWorld.SeedEntity(heroEntity, TransformData.Identity, active: true);
            var headlessAnims = new HeadlessAnimationView();
            headlessAnims.RegisterClip(heroEntity, new AnimationClipInfo("Wave", 1.0f, true, 2u));
            headlessAnims.RegisterClip(heroEntity, new AnimationClipInfo("Idle", 1.0f, true, 2u));
            var headlessParity = new M54AnimParityModule(heroEntity);
            ReplayRunner.RunHeadless(headlessParity, headlessWorld, parityReplay, animations: headlessAnims);

            // 2. Single Live Vulkan GameHost.Run (1 tick/frame via PlaybackReplayPath): ticks 0..29 verify bit-identical Anim SM parity; ticks 30+ verify real async assets + cancel + spawn/animate + release + PreloadSceneAsync + scene switch.
            new InputReplay(sceneAGuid, 0.05f, 120, Array.Empty<InputReplayEvent>()).Save(tmpReplay);
            var liveMod = new M54LiveCombinedModule(heroEntity, rigidMeshGuid, sceneBGuid);
            var liveOpts = new GameHostOptions
            {
                ApplicationName = "Atlantis M5-4 Live Anim SM & Async Assets",
                CatalogPath = cookedCatalog,
                SceneGuid = sceneAGuid,
                ShaderManifestPath = opts["--shader-manifest"],
                DefaultEnvironmentPath = opts["--env"],
                DefaultEnvironmentMetaPath = opts["--env-meta"],
                FixedDeltaTime = 0.05f,
                EnableValidationLayers = true,
                PlaybackReplayPath = tmpReplay,
                MaxFrames = 140,
                MaxAssetCommitsPerFrame = 2,
            };
            using (var err = new StringWriter())
            {
                int rc = GameHost.Run(liveMod, liveOpts, err);
                string errText = err.ToString();
                Assert(rc == GameHost.ExitOk, $"M5-4 live run failed rc={rc}: {errText}");
                Assert(!errText.Contains("VUID-", StringComparison.Ordinal) && !errText.Contains("Validation Error", StringComparison.Ordinal),
                    $"Vulkan validation error in M5-4 live test: {errText}");
            }
            Assert(liveMod.ParityCaptured, "M5-4 live anim parity did not reach tick 29");
            Assert(liveMod.EventLog == headlessParity.EventLog &&
                   liveMod.StateChangeLog == headlessParity.StateChangeLog &&
                   liveMod.FinalSnapshot.StateIndex == headlessParity.FinalSnapshot.StateIndex &&
                   MathF.Abs(liveMod.FinalSnapshot.NormalizedTime - headlessParity.FinalSnapshot.NormalizedTime) < 1e-4f,
                $"Headless vs Live M5-4 anim SM divergence: events='{headlessParity.EventLog}' vs '{liveMod.EventLog}' changes='{headlessParity.StateChangeLog}' vs '{liveMod.StateChangeLog}'");
            Assert(liveMod.PassedAsyncChecks, $"M5-4 live async assets incomplete (phase={liveMod.AsyncPhase})");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private sealed class AnimStateMachineScenarioModule : SystemGameModule
    {
        private readonly EntityGuid _hero;
        private readonly AnimationGraph _graph;
        private readonly AnimationParamId _pSpeed, _pGrounded, _pCombo, _pAttack, _pHit;
        private readonly AnimationStateId _stIdle, _stRun, _stAttack, _stHurt;
        private readonly AnimatorHost _host = new();
        private readonly List<(int From, int To)> _changes = new();
        private readonly List<int> _events = new();
        private int _tick;

        public AnimStateMachineScenarioModule(
            EntityGuid hero, AnimationGraph graph,
            AnimationParamId pSpeed, AnimationParamId pGrounded, AnimationParamId pCombo, AnimationParamId pAttack, AnimationParamId pHit,
            AnimationStateId stIdle, AnimationStateId stRun, AnimationStateId stAttack, AnimationStateId stHurt)
        {
            _hero = hero; _graph = graph;
            _pSpeed = pSpeed; _pGrounded = pGrounded; _pCombo = pCombo; _pAttack = pAttack; _pHit = pHit;
            _stIdle = stIdle; _stRun = stRun; _stAttack = stAttack; _stHurt = stHurt;
        }

        protected override void ConfigureSystems(SystemScheduler scheduler)
        {
            scheduler.Add(new DriverSystem(this));
            scheduler.AddAnimators(_host, order: 0, stepAnimationView: true);
            scheduler.Add(new ObserverSystem(this));
        }

        public override void OnStart(IGameContext context)
        {
            base.OnStart(context);
            _host.Attach(_hero, _graph);
        }

        public void Verify()
        {
            // Expected transitions: Idle->Run, Run->Attack, Attack->Idle (HasExitTime), Idle->Hurt (AnyState), Hurt->Idle (HasExitTime), Idle->Run (ForceState).
            Assert(_changes.Count == 6 &&
                   _changes[0] == (_stIdle.Index, _stRun.Index) &&
                   _changes[1] == (_stRun.Index, _stAttack.Index) &&
                   _changes[2] == (_stAttack.Index, _stIdle.Index) &&
                   _changes[3] == (_stIdle.Index, _stHurt.Index) &&
                   _changes[4] == (_stHurt.Index, _stIdle.Index) &&
                   _changes[5] == (_stIdle.Index, _stRun.Index),
                $"Unexpected state transitions: {string.Join(",", _changes)}");
            // Verify Run loop-wrap emitted start(20), mid(21), end(22) and second start(20), Attack emitted hit(30) & end(31), Hurt emitted 40.
            Assert(_events.Contains(10) && _events.Contains(20) && _events.Contains(21) && _events.Contains(22) &&
                   _events.Contains(30) && _events.Contains(31) && _events.Contains(40),
                $"Missing expected animation timeline events: {string.Join(",", _events)}");
            Assert(_host.Count == 0, $"Destroyed entity animator must auto-detach, got Count={_host.Count}");
        }

        private sealed class DriverSystem : IGameSystem
        {
            private readonly AnimStateMachineScenarioModule _m;
            public DriverSystem(AnimStateMachineScenarioModule m) => _m = m;
            public string Name => "AnimDriver";
            public SystemPhase Phase => SystemPhase.FixedPrePhysics;
            public void OnTick(IGameContext context, float deltaTime)
            {
                int t = _m._tick++;
                if (t == 2)
                {
                    _m._host.SetFloat(_m._hero, _m._pSpeed, 2.0f);
                    _m._host.SetBool(_m._hero, _m._pGrounded, true);
                }
                else if (t == 9)
                {
                    // After Run wrapped at least once (0.25s = 5 ticks at dt=0.05s), trigger Attack with Combo=1.
                    _m._host.SetInt(_m._hero, _m._pCombo, 1);
                    _m._host.SetTrigger(_m._hero, _m._pAttack);
                }
                else if (t == 11)
                {
                    // Drop Speed while Attack is running so returning to Idle via HasExitTime stays in Idle.
                    _m._host.SetFloat(_m._hero, _m._pSpeed, 0.0f);
                }
                else if (t == 15)
                {
                    // Back in Idle after Attack exit time (0.2s = 4 ticks); fire AnyState Hit trigger.
                    _m._host.SetTrigger(_m._hero, _m._pHit);
                }
                else if (t == 22)
                {
                    // Back in Idle after Hurt exit time; test ForceState + SetActive(false/true) + Destroy.
                    _m._host.SetFloat(_m._hero, _m._pSpeed, 2.0f);
                    _m._host.ForceState(_m._hero, _m._stRun, 0.05f);
                }
                else if (t == 24)
                {
                    context.Commands.SetActive(_m._hero, false);
                }
                else if (t == 26)
                {
                    context.Commands.SetActive(_m._hero, true);
                }
                else if (t == 28)
                {
                    context.Commands.Destroy(_m._hero);
                }
            }
        }

        private sealed class ObserverSystem : IGameSystem
        {
            private readonly AnimStateMachineScenarioModule _m;
            public ObserverSystem(AnimStateMachineScenarioModule m) => _m = m;
            public string Name => "AnimObserver";
            public SystemPhase Phase => SystemPhase.FixedPostPhysics;
            public int Order => 10;
            public void OnTick(IGameContext context, float deltaTime)
            {
                ReadOnlySpan<AnimationStateChangedEvent> sc = context.Events.Read<AnimationStateChangedEvent>();
                for (int i = 0; i < sc.Length; ++i) _m._changes.Add((sc[i].FromStateIndex, sc[i].ToStateIndex));
                ReadOnlySpan<AnimationEvent> ev = context.Events.Read<AnimationEvent>();
                for (int i = 0; i < ev.Length; ++i) _m._events.Add(ev[i].EventId);
            }
        }
    }

    private sealed class AnimSteadyAllocModule : SystemGameModule
    {
        private readonly EntityGuid[] _guids;
        private readonly CountingPhysicsWorldView _world;
        private readonly AnimationGraph _graph;
        private readonly AnimationParamId _pSpeed;
        private readonly AnimatorHost _host = new();
        private long _allocBefore;
        public long SteadyAllocBytes { get; private set; }
        public int SteadyEventsObserved { get; private set; }
        public int SteadyStateChangesObserved { get; private set; }

        public AnimSteadyAllocModule(EntityGuid[] guids, CountingPhysicsWorldView world, AnimationGraph graph, AnimationParamId pSpeed)
        {
            _guids = guids; _world = world; _graph = graph; _pSpeed = pSpeed;
        }

        protected override void ConfigureSystems(SystemScheduler scheduler)
        {
            scheduler.Add(new ToggleSystem(this));
            scheduler.AddAnimators(_host, order: 0, stepAnimationView: true);
            scheduler.Add(new CountSystem(this));
        }

        public override void OnStart(IGameContext context)
        {
            base.OnStart(context);
            for (int i = 0; i < _guids.Length; ++i) _host.Attach(_guids[i], _graph);
        }

        private sealed class ToggleSystem : IGameSystem
        {
            private readonly AnimSteadyAllocModule _m;
            public ToggleSystem(AnimSteadyAllocModule m) => _m = m;
            public string Name => "SteadyToggle";
            public SystemPhase Phase => SystemPhase.FixedPrePhysics;
            public void OnTick(IGameContext context, float deltaTime)
            {
                if (context.TickCount == 30)
                {
                    _m._world.GetEntityStatesCalls = 0;
                    _m._world.SingleProbeCalls = 0;
                    _m._allocBefore = GC.GetAllocatedBytesForCurrentThread();
                }
                if (context.TickCount % 10 == 0)
                {
                    float v = (context.TickCount / 10) % 2 == 0 ? 0.0f : 2.0f;
                    for (int i = 0; i < _m._guids.Length; ++i) _m._host.SetFloat(_m._guids[i], _m._pSpeed, v);
                }
            }
        }

        private sealed class CountSystem : IGameSystem
        {
            private readonly AnimSteadyAllocModule _m;
            public CountSystem(AnimSteadyAllocModule m) => _m = m;
            public string Name => "SteadyCount";
            public SystemPhase Phase => SystemPhase.FixedPostPhysics;
            public int Order => 10;
            public void OnTick(IGameContext context, float deltaTime)
            {
                if (context.TickCount >= 30 && context.TickCount < 75)
                {
                    _m.SteadyEventsObserved += context.Events.Count<AnimationEvent>();
                    _m.SteadyStateChangesObserved += context.Events.Count<AnimationStateChangedEvent>();
                }
                if (context.TickCount == 74)
                    _m.SteadyAllocBytes = GC.GetAllocatedBytesForCurrentThread() - _m._allocBefore;
            }
        }
    }

    private sealed class HeadlessAssetSequencingModule : IGameModule
    {
        private readonly AssetGuid _meshA, _meshB, _matA, _badMesh, _cancelSwitchMesh, _sceneB;
        private AssetLoadHandle _hMeshA, _hMeshA2, _hMeshB, _hMatA, _hBad, _hSceneB, _hCancelSwitch;
        public bool PassedAllChecks { get; private set; }

        public HeadlessAssetSequencingModule(AssetGuid meshA, AssetGuid meshB, AssetGuid matA, AssetGuid badMesh, AssetGuid cancelSwitchMesh, AssetGuid sceneB)
        {
            _meshA = meshA; _meshB = meshB; _matA = matA; _badMesh = badMesh; _cancelSwitchMesh = cancelSwitchMesh; _sceneB = sceneB;
        }

        public void OnStart(IGameContext context)
        {
            _hMeshA = context.Assets.LoadMeshAsync(_meshA);
            _hMeshB = context.Assets.LoadMeshAsync(_meshB);
            _hMatA = context.Assets.LoadMaterialAsync(_matA);
            _hBad = context.Assets.LoadMeshAsync(_badMesh);
            _hSceneB = context.Assets.PreloadSceneAsync(_sceneB);
            Assert(context.Assets.GetStatus(_hMeshA) == AssetLoadStatus.Pending, "meshA must start Pending");
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            ulong t = context.TickCount;
            if (t == 0)
            {
                // After 1 tick pump: matA(delay 1) Ready, badMesh(delay 1) Failed, meshA/meshB/sceneB Loading.
                Assert(context.Assets.GetStatus(_hMatA) == AssetLoadStatus.Ready && context.Assets.IsResident(_matA, AssetLoadKind.Material), "matA must be Ready on tick 0");
                Assert(context.Assets.GetStatus(_hBad) == AssetLoadStatus.Failed, "badMesh must be Failed on tick 0");
                Assert(context.Assets.GetStatus(_hMeshB) == AssetLoadStatus.Loading, "meshB must be Loading on tick 0");
                Assert(context.Assets.Cancel(_hMeshB) && context.Assets.GetStatus(_hMeshB) == AssetLoadStatus.Cancelled, "meshB Cancel failed");
            }
            else if (t == 1)
            {
                // After 2 tick pumps: meshA & sceneB Ready; cancelled meshB stays Cancelled & non-resident.
                Assert(context.Assets.GetStatus(_hMeshA) == AssetLoadStatus.Ready && context.Assets.IsResident(_meshA, AssetLoadKind.Mesh), "meshA must be Ready on tick 1");
                Assert(context.Assets.GetStatus(_hSceneB) == AssetLoadStatus.Ready && context.Assets.IsResident(_sceneB, AssetLoadKind.Scene), "sceneB must be Ready on tick 1");
                Assert(context.Assets.GetStatus(_hMeshB) == AssetLoadStatus.Cancelled && !context.Assets.IsResident(_meshB, AssetLoadKind.Mesh), "cancelled meshB leaked residency");

                // Ref-counted second handle on already-resident meshA returns Ready immediately.
                _hMeshA2 = context.Assets.LoadMeshAsync(_meshA);
                Assert(context.Assets.GetStatus(_hMeshA2) == AssetLoadStatus.Ready, "second handle on resident meshA must be Ready immediately");
                Assert(context.Assets.Release(_hMeshA) && context.Assets.GetStatus(_hMeshA) == AssetLoadStatus.Released, "release handle 1 failed");
                Assert(context.Assets.IsResident(_meshA, AssetLoadKind.Mesh), "meshA must remain resident while handle 2 holds a pin");
                Assert(context.Assets.Release(_hMeshA2) && !context.Assets.IsResident(_meshA, AssetLoadKind.Mesh), "meshA must evict once final pin released");

                // Start scene-scoped load and attempt a FAILED scene swap (hook fails attempt 1).
                _hCancelSwitch = context.Assets.LoadMeshAsync(_cancelSwitchMesh, cancelOnSceneSwitch: true);
                context.Scenes.LoadScene(_sceneB);
            }
            else if (t == 2)
            {
                // Failed swap rollback must preserve in-flight scene-scoped load.
                Assert(context.Assets.GetStatus(_hCancelSwitch) == AssetLoadStatus.Loading,
                    $"failed scene swap must NOT cancel in-flight load, got {context.Assets.GetStatus(_hCancelSwitch)}");
                // Now trigger committed swap to sceneB (hook succeeds attempt 2).
                context.Scenes.LoadScene(_sceneB);
            }
            else if (t == 3)
            {
                // Committed swap auto-cancels scene-scoped load, releases old scene-scoped Ready matA, and keeps PreloadSceneAsync(sceneB) Ready.
                Assert(context.Assets.GetStatus(_hCancelSwitch) == AssetLoadStatus.Cancelled && !context.Assets.IsResident(_cancelSwitchMesh, AssetLoadKind.Mesh),
                    "committed scene swap must auto-cancel scene-scoped in-flight load");
                Assert(context.Assets.GetStatus(_hMatA) == AssetLoadStatus.Released, "old scene-scoped Ready matA must transition to Released on swap");
                Assert(context.Assets.GetStatus(_hSceneB) == AssetLoadStatus.Ready && context.Assets.IsResident(_sceneB, AssetLoadKind.Scene),
                    "PreloadSceneAsync(sceneB) must survive scene switch");
                Assert(context.Assets.Release(_hSceneB) && !context.Assets.IsResident(_sceneB, AssetLoadKind.Scene), "final sceneB release failed");
                PassedAllChecks = true;
            }
        }

        public void OnShutdown(IGameContext context) { }
    }

    private sealed class M54AnimParityModule : SystemGameModule
    {
        private readonly EntityGuid _hero;
        private readonly AnimatorHost _host = new();
        private readonly AnimationGraph _graph;
        private readonly AnimationParamId _pWave;
        private readonly StringBuilder _evLog = new();
        private readonly StringBuilder _scLog = new();
        public AnimatorSnapshot FinalSnapshot { get; private set; }
        public string EventLog => _evLog.ToString();
        public string StateChangeLog => _scLog.ToString();

        public M54AnimParityModule(EntityGuid hero)
        {
            _hero = hero;
            var gb = new AnimationGraphBuilder();
            _pWave = gb.AddTrigger("DoWave");
            AnimationStateId idle = gb.AddState("Idle", "Idle", loop: true, speed: 2.0f,
                events: new[] { new AnimationTimelineEventDef(0.0f, 1, 10), new AnimationTimelineEventDef(0.5f, 2, 20) }, isDefault: true);
            AnimationStateId wave = gb.AddState("Wave", "Wave", loop: false, speed: 4.0f,
                events: new[] { new AnimationTimelineEventDef(0.5f, 3, 30), new AnimationTimelineEventDef(1.0f, 4, 40) });
            gb.AddTransition(idle, wave, blendDurationSeconds: 0.05f, conditions: AnimationCondition.Triggered(_pWave));
            gb.AddTransition(wave, idle, blendDurationSeconds: 0.05f, hasExitTime: true, exitTimeNormalized: 1.0f);
            _graph = gb.Build();
        }

        protected override void ConfigureSystems(SystemScheduler scheduler)
        {
            scheduler.Add(new TriggerDriver(this));
            scheduler.AddAnimators(_host, order: 0, stepAnimationView: true);
            scheduler.Add(new LogObserver(this));
        }

        public override void OnStart(IGameContext context)
        {
            base.OnStart(context);
            _host.Attach(_hero, _graph);
        }

        private sealed class TriggerDriver : IGameSystem
        {
            private readonly M54AnimParityModule _m;
            public TriggerDriver(M54AnimParityModule m) => _m = m;
            public string Name => "ParityDriver";
            public SystemPhase Phase => SystemPhase.FixedPrePhysics;
            public void OnTick(IGameContext context, float deltaTime)
            {
                if (context.TickCount == 6 || context.TickCount == 18) _m._host.SetTrigger(_m._hero, _m._pWave);
            }
        }

        private sealed class LogObserver : IGameSystem
        {
            private readonly M54AnimParityModule _m;
            public LogObserver(M54AnimParityModule m) => _m = m;
            public string Name => "ParityObserver";
            public SystemPhase Phase => SystemPhase.FixedPostPhysics;
            public int Order => 10;
            public void OnTick(IGameContext context, float deltaTime)
            {
                ReadOnlySpan<AnimationStateChangedEvent> sc = context.Events.Read<AnimationStateChangedEvent>();
                for (int i = 0; i < sc.Length; ++i)
                    _m._scLog.Append(context.TickCount).Append(':').Append(sc[i].FromStateIndex).Append('>').Append(sc[i].ToStateIndex).Append(';');
                ReadOnlySpan<AnimationEvent> ev = context.Events.Read<AnimationEvent>();
                for (int i = 0; i < ev.Length; ++i)
                    _m._evLog.Append(context.TickCount).Append(':').Append(ev[i].EventId).Append('/').Append(ev[i].Payload).Append(';');
                if (_m._host.TryGetState(_m._hero, out AnimatorSnapshot snap)) _m.FinalSnapshot = snap;
            }
        }
    }

    private sealed class M54LiveCombinedModule : SystemGameModule
    {
        private readonly EntityGuid _hero;
        private readonly AssetGuid _rigidMeshGuid;
        private readonly AssetGuid _sceneBGuid;
        private static readonly AssetGuid MissingGuid = AssetGuid.Parse("232b0000-0000-4000-8000-00000000dead");
        private readonly AnimatorHost _host = new();
        private readonly AnimationGraph _graph;
        private readonly AnimationParamId _pWave;
        private readonly StringBuilder _evLog = new();
        private readonly StringBuilder _scLog = new();
        private AssetLoadHandle _hLoad, _hFail, _hSceneB, _hAutoCancel;
        private EntityGuid _spawnedProp;
        private int _phaseFrames;

        public AnimatorSnapshot FinalSnapshot { get; private set; }
        public string EventLog => _evLog.ToString();
        public string StateChangeLog => _scLog.ToString();
        public bool ParityCaptured { get; private set; }
        public int AsyncPhase { get; private set; }
        public bool PassedAsyncChecks { get; private set; }

        public M54LiveCombinedModule(EntityGuid hero, AssetGuid rigidMeshGuid, AssetGuid sceneBGuid)
        {
            _hero = hero;
            _rigidMeshGuid = rigidMeshGuid;
            _sceneBGuid = sceneBGuid;
            var gb = new AnimationGraphBuilder();
            _pWave = gb.AddTrigger("DoWave");
            AnimationStateId idle = gb.AddState("Idle", "Idle", loop: true, speed: 2.0f,
                events: new[] { new AnimationTimelineEventDef(0.0f, 1, 10), new AnimationTimelineEventDef(0.5f, 2, 20) }, isDefault: true);
            AnimationStateId wave = gb.AddState("Wave", "Wave", loop: false, speed: 4.0f,
                events: new[] { new AnimationTimelineEventDef(0.5f, 3, 30), new AnimationTimelineEventDef(1.0f, 4, 40) });
            gb.AddTransition(idle, wave, blendDurationSeconds: 0.05f, conditions: AnimationCondition.Triggered(_pWave));
            gb.AddTransition(wave, idle, blendDurationSeconds: 0.05f, hasExitTime: true, exitTimeNormalized: 1.0f);
            _graph = gb.Build();
        }

        protected override void ConfigureSystems(SystemScheduler scheduler)
        {
            scheduler.Add(new CombinedDriver(this));
            scheduler.AddAnimators(_host, order: 0, stepAnimationView: true);
            scheduler.Add(new CombinedObserver(this));
        }

        public override void OnStart(IGameContext context)
        {
            base.OnStart(context);
            Assert(!context.Assets.IsResident(_rigidMeshGuid, AssetLoadKind.Mesh), "rigidMesh must NOT be resident at start");
            _host.Attach(_hero, _graph);
        }

        private sealed class CombinedDriver : IGameSystem
        {
            private readonly M54LiveCombinedModule _m;
            public CombinedDriver(M54LiveCombinedModule m) => _m = m;
            public string Name => "CombinedDriver";
            public SystemPhase Phase => SystemPhase.FixedPrePhysics;
            public void OnTick(IGameContext context, float deltaTime)
            {
                if (context.TickCount < 30)
                {
                    if (context.TickCount == 6 || context.TickCount == 18) _m._host.SetTrigger(_m._hero, _m._pWave);
                    return;
                }

                if (context.TickCount == 30)
                {
                    AssetLoadHandle hImmediateCancel = context.Assets.LoadMeshAsync(MissingGuid);
                    _ = context.Assets.Cancel(hImmediateCancel);
                    _m._hLoad = context.Assets.LoadMeshAsync(_m._rigidMeshGuid, cancelOnSceneSwitch: true);
                    _m._hFail = context.Assets.LoadMeshAsync(MissingGuid, cancelOnSceneSwitch: true);
                    _m.AsyncPhase = 1;
                    _m._phaseFrames = 0;
                    return;
                }

                _m._phaseFrames++;
                if (_m.AsyncPhase == 1)
                {
                    if (context.Assets.GetStatus(_m._hLoad) == AssetLoadStatus.Ready &&
                        context.Assets.GetStatus(_m._hFail) == AssetLoadStatus.Failed)
                    {
                        Assert(context.Assets.IsResident(_m._rigidMeshGuid, AssetLoadKind.Mesh), "rigidMesh must be resident when Ready");
                        _m._spawnedProp = context.Commands.Spawn(new TransformData(new Vector3(0.6f, 0.0f, 0.0f), Vector3.Zero, Vector3.One),
                            meshAsset: _m._rigidMeshGuid, active: true);
                        _m.AsyncPhase = 2;
                        _m._phaseFrames = 0;
                    }
                }
                else if (_m.AsyncPhase == 2 && _m._phaseFrames == 1)
                {
                    Assert(context.Animations.GetClipCount(_m._spawnedProp) >= 1u, "async-loaded mesh companion animation missing");
                    context.Animations.Play(_m._spawnedProp, "Slide", loop: true, speed: 1.0f);
                    context.Animations.Step(deltaTime);
                    Assert(context.Animations.GetState(_m._spawnedProp).Playing, "async-loaded mesh animation failed to play");
                    _m.AsyncPhase = 3;
                    _m._phaseFrames = 0;
                }
                else if (_m.AsyncPhase == 3 && _m._phaseFrames >= 2)
                {
                    context.Commands.Destroy(_m._spawnedProp);
                    _m.AsyncPhase = 4;
                    _m._phaseFrames = 0;
                }
                else if (_m.AsyncPhase == 4 && _m._phaseFrames >= 1)
                {
                    Assert(context.Assets.Release(_m._hLoad) && context.Assets.GetStatus(_m._hLoad) == AssetLoadStatus.Released, "live Release(_hLoad) failed");
                    Assert(!context.Assets.IsResident(_m._rigidMeshGuid, AssetLoadKind.Mesh), "unreferenced mesh must evict after final Release");
                    _m._hSceneB = context.Assets.PreloadSceneAsync(_m._sceneBGuid);
                    _m._hAutoCancel = context.Assets.LoadMeshAsync(_m._rigidMeshGuid, cancelOnSceneSwitch: true);
                    _m.AsyncPhase = 5;
                    _m._phaseFrames = 0;
                }
                else if (_m.AsyncPhase == 5)
                {
                    if (context.Assets.GetStatus(_m._hSceneB) == AssetLoadStatus.Ready)
                    {
                        Assert(context.Assets.IsResident(_m._sceneBGuid, AssetLoadKind.Scene), "preloaded sceneB must report resident");
                        context.Scenes.LoadScene(_m._sceneBGuid);
                        _m.AsyncPhase = 6;
                        _m._phaseFrames = 0;
                    }
                }
                else if (_m.AsyncPhase == 6 && _m._phaseFrames >= 2)
                {
                    Assert(context.Scenes.CurrentSceneGuid == _m._sceneBGuid && context.Scenes.SceneGeneration >= 1UL, "sceneB switch did not commit");
                    AssetLoadStatus acSt = context.Assets.GetStatus(_m._hAutoCancel);
                    Assert(acSt == AssetLoadStatus.Cancelled || acSt == AssetLoadStatus.Released,
                        $"scene-scoped handle must be Cancelled or Released after swap, got {acSt}");
                    Assert(context.Assets.GetStatus(_m._hSceneB) == AssetLoadStatus.Ready, "preloaded sceneB handle must stay Ready across switch");
                    Assert(context.Assets.Release(_m._hSceneB), "final release of sceneB handle failed");
                    _m.PassedAsyncChecks = true;
                    context.RequestExit();
                }
            }
        }

        private sealed class CombinedObserver : IGameSystem
        {
            private readonly M54LiveCombinedModule _m;
            public CombinedObserver(M54LiveCombinedModule m) => _m = m;
            public string Name => "CombinedObserver";
            public SystemPhase Phase => SystemPhase.FixedPostPhysics;
            public int Order => 10;
            public void OnTick(IGameContext context, float deltaTime)
            {
                if (context.TickCount >= 30) return;
                ReadOnlySpan<AnimationStateChangedEvent> sc = context.Events.Read<AnimationStateChangedEvent>();
                for (int i = 0; i < sc.Length; ++i)
                    _m._scLog.Append(context.TickCount).Append(':').Append(sc[i].FromStateIndex).Append('>').Append(sc[i].ToStateIndex).Append(';');
                ReadOnlySpan<AnimationEvent> ev = context.Events.Read<AnimationEvent>();
                for (int i = 0; i < ev.Length; ++i)
                    _m._evLog.Append(context.TickCount).Append(':').Append(ev[i].EventId).Append('/').Append(ev[i].Payload).Append(';');
                if (_m._host.TryGetState(_m._hero, out AnimatorSnapshot snap)) _m.FinalSnapshot = snap;
                if (context.TickCount == 29) _m.ParityCaptured = true;
            }
        }
    }

    private static void TestPlaytestTraceAndSdkPolish()
    {
        // 1. EmptyPlaytestTrace is disabled, non-throwing, and allocates 0 B across steady calls.
        IPlaytestTrace empty = EmptyPlaytestTrace.Instance;
        Assert(!empty.IsEnabled && empty.FailedAssertionCount == 0, "EmptyPlaytestTrace defaults invalid");
        Assert(empty.AssertRule("pass", true) && !empty.AssertRule("fail", false), "EmptyPlaytestTrace.AssertRule return mismatch");
        empty.RecordEvent("warm", "x");
        empty.RecordMetric("warm_m", 1.0, "x");
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 500; ++i)
        {
            empty.RecordEvent("noop");
            empty.RecordMetric("noop_m", 2.0);
            _ = empty.AssertRule("noop_r", true);
        }
        long emptyAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert(emptyAlloc == 0, $"EmptyPlaytestTrace must allocate 0 B, got {emptyAlloc} B");

        // 2. PlaytestTrace Phase 02 event ordering, metrics, assertions, JSON + atomic Save/Load round-trip.
        AssetGuid sceneGuid = AssetGuid.Parse("23300000-0000-4000-8000-000000000001");
        var trace = new PlaytestTrace();
        Assert(trace.IsEnabled, "PlaytestTrace.IsEnabled must be true");
        trace.RecordEvent("RunStarted", "level=1");
        trace.RecordMetric("StartHealth", 100.0, "hp");
        Assert(trace.AssertRule("SpawnValid", true, "ok"), "passing assertion must return true");
        Assert(!trace.AssertRule("OutOfBoundsCheck", false, "z=-99"), "failing assertion must return false");
        Assert(trace.FailedAssertionCount == 1, $"expected FailedAssertionCount==1, got {trace.FailedAssertionCount}");

        PlaytestTraceReport rep = trace.BuildReport("M55Unit", sceneGuid, fixedTicks: 10, exitCode: GameHost.ExitGameplayError);
        Assert(rep.Schema == PlaytestTraceReport.SchemaId && !rep.AllAssertionsPassed && rep.FailedAssertionCount == 1 &&
               rep.EventsCount == 1 && rep.AssertionsCount == 2 && rep.MetricsCount == 1 && rep.Entries.Count == 4,
            "PlaytestTraceReport summary mismatch");

        string json1 = rep.ToJson();
        string tmpFile = Path.Combine(Path.GetTempPath(), $"atlantis_m55_trace_{Environment.ProcessId}.json");
        try
        {
            rep.Save(tmpFile);
            PlaytestTraceReport loaded = PlaytestTraceReport.Load(tmpFile);
            Assert(loaded.ToJson() == json1, "PlaytestTraceReport Save/Load round-trip must be byte-identical");
            Assert(loaded.SceneGuid == sceneGuid && loaded.ExitCode == GameHost.ExitGameplayError && loaded.Entries.Count == 4,
                "PlaytestTraceReport loaded fields mismatch");
        }
        finally
        {
            try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
        }

        // 3. Upgraded blank_csharp GameModule derives from SystemGameModule, profiles cleanly, and records trace markers.
        Assert(typeof(GameModule).IsSubclassOf(typeof(SystemGameModule)), "blank_csharp GameModule must inherit SystemGameModule");
        var blankWorld = new HeadlessWorldView();
        blankWorld.SeedEntity(GameModule.CubeEntity, TransformData.Identity, active: true);
        var blankMod = new GameModule();
        var blankProfiler = new GameplayProfiler(slowFrameThresholdMs: 100.0, maxSlowFrames: 4);
        blankMod.Profiler = blankProfiler;
        var blankTrace = new PlaytestTrace();
        var blankReplay = new InputReplay(sceneGuid, 1.0f / 60.0f, 10, Array.Empty<InputReplayEvent>());
        ReplayRunner.RunHeadless(blankMod, blankWorld, blankReplay, GameModule.CreateDefaultInputActions(), trace: blankTrace);

        GameplayProfileReport blankProfRep = blankProfiler.BuildReport();
        Assert(blankProfRep.FixedTicks == 10 && blankProfRep.Systems.Count == 2,
            $"blank_csharp profile expected 2 systems / 10 ticks, got {blankProfRep.Systems.Count} / {blankProfRep.FixedTicks}");
        PlaytestTraceReport blankTraceRep = blankTrace.BuildReport("BlankProject", sceneGuid, 10, 0);
        Assert(blankTraceRep.AllAssertionsPassed && blankTraceRep.AssertionsCount == 1 &&
               blankTraceRep.EventsCount == 2 && blankTraceRep.MetricsCount == 2,
            $"blank_csharp trace mismatch: pass={blankTraceRep.AllAssertionsPassed} a={blankTraceRep.AssertionsCount} e={blankTraceRep.EventsCount} m={blankTraceRep.MetricsCount}");

        // 4. ReplayRunner with trace==null provides disabled EmptyPlaytestTrace with 0 B steady-state allocation.
        var idleMod = new M55IdleTraceAllocModule();
        var idleReplay = new InputReplay(sceneGuid, 1.0f / 60.0f, 30, Array.Empty<InputReplayEvent>());
        ReplayRunner.RunHeadless(idleMod, new HeadlessWorldView(), idleReplay);
        Assert(!idleMod.SawTraceEnabled && idleMod.SteadyAllocBytes == 0,
            $"idle trace path must be disabled and allocate 0 B, enabled={idleMod.SawTraceEnabled} alloc={idleMod.SteadyAllocBytes}");
    }

    private static void TestLivePlaytestTraceAndSdkPolish(Dictionary<string, string> opts)
    {
        AssetGuid sceneGuid = AssetGuid.Parse(opts["--scene-guid"]);
        EntityGuid existingCube = ShowcaseBatchGuids[0];
        var replay = new InputReplay(sceneGuid, 1.0f / 60.0f, 15, Array.Empty<InputReplayEvent>());
        string stamp = $"{Environment.ProcessId}_{Environment.TickCount64}";
        string tmpReplay = Path.Combine(Path.GetTempPath(), $"atlantis_m55_replay_{stamp}.jsonl");
        string tmpProfile = Path.Combine(Path.GetTempPath(), $"atlantis_m55_profile_{stamp}.json");
        string tmpTrace = Path.Combine(Path.GetTempPath(), $"atlantis_m55_trace_{stamp}.json");
        string tmpFailTrace = Path.Combine(Path.GetTempPath(), $"atlantis_m55_fail_trace_{stamp}.json");
        try
        {
            replay.Save(tmpReplay);

            // 1. Headless reference trace.
            var headlessWorld = new HeadlessWorldView();
            headlessWorld.SeedEntity(existingCube, TransformData.Identity, active: true);
            var headlessMod = new M55PlaytestParityModule(existingCube);
            var headlessTrace = new PlaytestTrace();
            ReplayRunner.RunHeadless(headlessMod, headlessWorld, replay, trace: headlessTrace);
            PlaytestTraceReport headlessRep = headlessTrace.BuildReport("Atlantis M5-5 Live Polish", sceneGuid, 15, GameHost.ExitOk);

            // 2. Live Vulkan run with auto-attached GameplayProfiler and auto-exported PlaytestTrace (VVL enabled).
            var liveMod = new M55PlaytestParityModule(existingCube);
            Assert(liveMod.Profiler is null, "liveMod.Profiler must start null to verify GameHost auto-attachment");
            var hostOpts = new GameHostOptions
            {
                ApplicationName = "Atlantis M5-5 Live Polish",
                CatalogPath = opts["--catalog"],
                SceneGuid = sceneGuid,
                ShaderManifestPath = opts["--shader-manifest"],
                DefaultEnvironmentPath = opts["--env"],
                DefaultEnvironmentMetaPath = opts["--env-meta"],
                EnableValidationLayers = true,
                PlaybackReplayPath = tmpReplay,
                ProfileReportPath = tmpProfile,
                PlaytestTracePath = tmpTrace,
                FailOnAssertionFailure = true,
                MaxFrames = 20,
            };
            using (var err = new StringWriter())
            {
                int rc = GameHost.Run(liveMod, hostOpts, err);
                string errText = err.ToString();
                Assert(rc == GameHost.ExitOk, $"live M5-5 polish run failed rc={rc}: {errText}");
                Assert(!errText.Contains("VUID-", StringComparison.Ordinal) && !errText.Contains("Validation Error", StringComparison.Ordinal),
                    $"Vulkan validation error in M5-5 live test: {errText}");
            }

            Assert(File.Exists(tmpProfile), "GameHost must auto-export ProfileReportPath for SystemGameModule");
            using (JsonDocument profDoc = JsonDocument.Parse(File.ReadAllText(tmpProfile)))
            {
                Assert(profDoc.RootElement.GetProperty("schema").GetString() == GameplayProfileReport.SchemaId, "profile schema mismatch");
                Assert(profDoc.RootElement.GetProperty("fixedTicks").GetUInt64() == 15UL, "profile fixedTicks mismatch");
                Assert(profDoc.RootElement.GetProperty("systems").GetArrayLength() == 2, "profile expected 2 systems");
            }

            Assert(File.Exists(tmpTrace), "GameHost must auto-export PlaytestTracePath");
            PlaytestTraceReport liveRep = PlaytestTraceReport.Load(tmpTrace);
            Assert(liveRep.AllAssertionsPassed && liveRep.ExitCode == GameHost.ExitOk, "live trace must pass all assertions");
            Assert(liveRep.ToJson() == headlessRep.ToJson(),
                $"Headless vs Live playtest trace diverged:\nHEADLESS:\n{headlessRep.ToJson()}\nLIVE:\n{liveRep.ToJson()}");

            // Verify Phase 02 event ordering (GoalReached strictly precedes TimerExpired).
            ulong goalTick = ulong.MaxValue, timerTick = 0;
            for (int i = 0; i < liveRep.Entries.Count; ++i)
            {
                if (liveRep.Entries[i].Kind == PlaytestTraceRecordKind.Event && liveRep.Entries[i].Name == "GoalReached")
                    goalTick = liveRep.Entries[i].Tick;
                if (liveRep.Entries[i].Kind == PlaytestTraceRecordKind.Event && liveRep.Entries[i].Name == "TimerExpired")
                    timerTick = liveRep.Entries[i].Tick;
            }
            Assert(goalTick < timerTick, $"expected GoalReached ({goalTick}) before TimerExpired ({timerTick})");

            // 3. Isolated child process verifying FailOnAssertionFailure exits 1 and persists failed trace JSON cleanly.
            string assemblyPath = Assembly.GetExecutingAssembly().Location;
            var psi = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add(assemblyPath);
            psi.ArgumentList.Add("live-playtest-trace-fail-child");
            psi.ArgumentList.Add("--catalog"); psi.ArgumentList.Add(opts["--catalog"]);
            psi.ArgumentList.Add("--scene-guid"); psi.ArgumentList.Add(opts["--scene-guid"]);
            psi.ArgumentList.Add("--shader-manifest"); psi.ArgumentList.Add(opts["--shader-manifest"]);
            psi.ArgumentList.Add("--env"); psi.ArgumentList.Add(opts["--env"]);
            psi.ArgumentList.Add("--env-meta"); psi.ArgumentList.Add(opts["--env-meta"]);
            psi.ArgumentList.Add("--trace-out"); psi.ArgumentList.Add(tmpFailTrace);

            using Process? child = Process.Start(psi);
            Assert(child is not null, "failed starting live-playtest-trace-fail-child");
            string childOut = child!.StandardOutput.ReadToEnd();
            string childErr = child.StandardError.ReadToEnd();
            Assert(child.WaitForExit(60_000), "live-playtest-trace-fail-child timed out");
            Assert(child.ExitCode == 0, $"live-playtest-trace-fail-child failed rc={child.ExitCode}\nSTDOUT:\n{childOut}\nSTDERR:\n{childErr}");
            Assert(!childOut.Contains("VUID-", StringComparison.Ordinal) && !childErr.Contains("VUID-", StringComparison.Ordinal) &&
                   !childOut.Contains("Validation Error", StringComparison.Ordinal) && !childErr.Contains("Validation Error", StringComparison.Ordinal),
                $"VVL error in live-playtest-trace-fail-child:\n{childOut}\n{childErr}");

            PlaytestTraceReport failRep = PlaytestTraceReport.Load(tmpFailTrace);
            Assert(!failRep.AllAssertionsPassed && failRep.FailedAssertionCount == 1 && failRep.ExitCode == GameHost.ExitGameplayError,
                $"failing trace report mismatch: passed={failRep.AllAssertionsPassed} failed={failRep.FailedAssertionCount} exit={failRep.ExitCode}");
        }
        finally
        {
            foreach (string f in new[] { tmpReplay, tmpProfile, tmpTrace, tmpFailTrace })
            {
                try { if (File.Exists(f)) File.Delete(f); } catch { }
            }
        }
    }

    private static void TestLivePlaytestTraceFailChild(Dictionary<string, string> opts)
    {
        AssetGuid sceneGuid = AssetGuid.Parse(opts["--scene-guid"]);
        var hostOpts = new GameHostOptions
        {
            ApplicationName = "Atlantis M5-5 Fail Assertion Child",
            CatalogPath = opts["--catalog"],
            SceneGuid = sceneGuid,
            ShaderManifestPath = opts["--shader-manifest"],
            DefaultEnvironmentPath = opts["--env"],
            DefaultEnvironmentMetaPath = opts["--env-meta"],
            EnableValidationLayers = true,
            PlaytestTracePath = opts["--trace-out"],
            FailOnAssertionFailure = true,
            MaxFrames = 3,
        };
        using var err = new StringWriter();
        int rc = GameHost.Run(new M55FailingAssertionModule(), hostOpts, err);
        string errText = err.ToString();
        Assert(!errText.Contains("VUID-", StringComparison.Ordinal) && !errText.Contains("Validation Error", StringComparison.Ordinal),
            $"VVL error in fail child: {errText}");
        Assert(rc == GameHost.ExitGameplayError, $"expected ExitGameplayError (1) on failed playtest assertion, got {rc}: {errText}");
    }

    private sealed class M55IdleTraceAllocModule : IGameModule
    {
        private long _allocBefore;
        public bool SawTraceEnabled { get; private set; }
        public long SteadyAllocBytes { get; private set; }

        public void OnStart(IGameContext context) => SawTraceEnabled = context.Trace.IsEnabled;

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            if (context.TickCount == 10) _allocBefore = GC.GetAllocatedBytesForCurrentThread();
            context.Trace.RecordEvent("idle");
            context.Trace.RecordMetric("idle_m", 1.0);
            _ = context.Trace.AssertRule("idle_r", true);
            if (context.TickCount == 25) SteadyAllocBytes = GC.GetAllocatedBytesForCurrentThread() - _allocBefore;
        }

        public void OnShutdown(IGameContext context) { }
    }

    private sealed class M55PlaytestParityModule : SystemGameModule
    {
        private readonly EntityGuid _entity;
        public M55PlaytestParityModule(EntityGuid entity) => _entity = entity;

        protected override void ConfigureSystems(SystemScheduler scheduler) =>
            scheduler.Add(new SimSystem(_entity)).Add(new PresentSystem());

        private sealed class SimSystem : IGameSystem
        {
            private readonly EntityGuid _entity;
            public SimSystem(EntityGuid entity) => _entity = entity;
            public string Name => "M55.Simulation";
            public SystemPhase Phase => SystemPhase.FixedSimulation;

            public void OnStart(IGameContext context)
            {
                bool exists = context.World.Exists(_entity);
                context.Trace.AssertRule("EntityPresent", exists, exists ? "present" : "missing");
                context.Trace.RecordEvent("SessionStart", _entity.ToString());
            }

            public void OnTick(IGameContext context, float deltaTime)
            {
                if (context.TickCount == 5)
                {
                    context.Trace.RecordEvent("CheckpointReached", "cp=1");
                    context.Trace.RecordMetric("SpeedMps", 12.5, "cp1");
                }
                else if (context.TickCount == 10)
                {
                    context.Trace.RecordEvent("GoalReached", "lap=1");
                    context.Trace.AssertRule("GoalBeforeTick12", context.TickCount < 12, $"tick={context.TickCount}");
                }
                else if (context.TickCount == 14)
                {
                    context.Trace.RecordEvent("TimerExpired", "limit=15");
                }
            }

            public void OnShutdown(IGameContext context) =>
                context.Trace.RecordEvent("SessionEnd", $"ticks={context.TickCount}");
        }

        private sealed class PresentSystem : IGameSystem
        {
            public ulong Updates { get; private set; }
            public string Name => "M55.Presentation";
            public SystemPhase Phase => SystemPhase.RenderUpdate;
            public void OnTick(IGameContext context, float deltaTime) => Updates++;
        }
    }

    private sealed class M55FailingAssertionModule : SystemGameModule
    {
        protected override void ConfigureSystems(SystemScheduler scheduler) => scheduler.Add(new FailSys());

        private sealed class FailSys : IGameSystem
        {
            public string Name => "M55.FailRule";
            public SystemPhase Phase => SystemPhase.FixedSimulation;
            public void OnStart(IGameContext context) =>
                context.Trace.AssertRule("MustStayInBounds", false, "crossed boundary");
            public void OnTick(IGameContext context, float deltaTime) { }
        }
    }

    private static void TestTouchAndLifecycleHeadless()
    {
        // 1. InputActionMap touch region & virtual 2D stick JSON round-trip and simultaneous multi-touch evaluation.
        InputActionMap map = new InputActionMap()
            .BindAction("Jump", KeyCode.Space)
            .BindTouchAction("Jump", 0.75f, 0.70f, 1.0f, 1.0f)
            .BindAxis2D("Move", KeyCode.A, KeyCode.D, KeyCode.S, KeyCode.W)
            .BindTouchStick2D("Move", 0.20f, 0.75f, 0.15f, 0.10f);

        InputActionMap roundTripped = InputActionMap.FromJson(map.ToJson());
        var touchInput = new M56TouchInputState(new Vector2(1000.0f, 1000.0f));
        IInputActions eval = roundTripped.CreateEvaluator(touchInput);

        // Touch 1 pushes virtual stick right (+X), touch 2 presses Jump button simultaneously.
        touchInput.SetTouches(
            new TouchPoint(1, TouchPhase.Began, new Vector2(350.0f, 750.0f), Vector2.Zero, 1.0f),
            new TouchPoint(2, TouchPhase.Began, new Vector2(850.0f, 850.0f), Vector2.Zero, 1.0f));
        Vector2 stick = eval.ReadAxis2D("Move");
        Assert(stick.X > 0.95f && MathF.Abs(stick.Y) < 0.05f, $"expected +X virtual stick, got {stick}");
        Assert(eval.IsActionPressed("Jump") && eval.WasActionJustPressed("Jump"), "virtual Jump touch press failed");
        Assert(!eval.WasActionJustReleased("Jump"), "Jump should not be released yet");

        // Touch 2 ends while touch 1 moves upward (+Y in game coords -> smaller screen Y).
        touchInput.SetTouches(
            new TouchPoint(1, TouchPhase.Moved, new Vector2(200.0f, 600.0f), new Vector2(-150.0f, -150.0f), 1.0f),
            new TouchPoint(2, TouchPhase.Ended, new Vector2(850.0f, 850.0f), Vector2.Zero, 0.0f));
        Vector2 stickUp = eval.ReadAxis2D("Move");
        Assert(stickUp.Y > 0.95f && MathF.Abs(stickUp.X) < 0.05f, $"expected +Y virtual stick, got {stickUp}");
        Assert(!eval.IsActionPressed("Jump") && eval.WasActionJustReleased("Jump"), "virtual Jump touch release failed");

        // 2. Touch replay JSONL round-trip + headless OnPause/OnResume suspension (0 B steady-state).
        AssetGuid sceneGuid = AssetGuid.Parse("23500000-0000-4000-8000-000000000001");
        var replay = new InputReplay(sceneGuid, 1.0f / 60.0f, 12, new[]
        {
            new InputReplayEvent(2, InputSnapshot.Empty, new[] { new TouchPoint(1, TouchPhase.Began, new Vector2(380.0f, 540.0f), Vector2.Zero, 1.0f) }),
            new InputReplayEvent(3, InputSnapshot.Empty, new[] { new TouchPoint(1, TouchPhase.Moved, new Vector2(380.0f, 540.0f), Vector2.Zero, 1.0f) }),
            new InputReplayEvent(4, InputSnapshot.Empty, new[] { new TouchPoint(1, TouchPhase.Ended, new Vector2(380.0f, 540.0f), Vector2.Zero, 0.0f) }),
        });
        InputReplay parsedReplay = InputReplay.Parse(replay.ToJsonLines());
        Assert(parsedReplay.Events.Count == 3 && parsedReplay.Events[0].Touches is { Length: 1 }, "InputReplay touch JSONL round-trip failed");

        var lifecycleEvents = new (ulong Tick, HostLifecycleEvent Event)[]
        {
            (5, HostLifecycleEvent.Pause),
            (9, HostLifecycleEvent.Resume),
        };
        var mod = new M56TouchLifecycleModule();
        ReplayRunner.RunHeadless(mod, new HeadlessWorldView(), parsedReplay, actions: roundTripped, lifecycleEvents: lifecycleEvents);
        // Ticks 0..4 (5 ticks) + ticks 9..11 (3 ticks) = 8 fixed ticks; paused ticks 5..8 skipped!
        Assert(mod.PauseCount == 1 && mod.ResumeCount == 1, $"expected 1 pause & 1 resume, got {mod.PauseCount}/{mod.ResumeCount}");
        Assert(mod.TicksRun == 8, $"expected 8 ticks (4 paused skipped), got {mod.TicksRun}");
        Assert(mod.MaxStickX > 0.4f, $"expected virtual stick movement during touch replay, got {mod.MaxStickX}");

        // 3. Zero steady-state allocations while polling touches in ReplayRunner.
        var zeroMod = new M56ZeroAllocTouchModule();
        var zeroReplay = new InputReplay(sceneGuid, 1.0f / 60.0f, 30, Array.Empty<InputReplayEvent>());
        ReplayRunner.RunHeadless(zeroMod, new HeadlessWorldView(), zeroReplay, actions: roundTripped);
        Assert(zeroMod.SteadyAllocBytes == 0, $"expected 0 B steady touch eval alloc, got {zeroMod.SteadyAllocBytes} B");
    }

    private static void TestLiveTouchAndLifecycle(Dictionary<string, string> opts)
    {
        AssetGuid sceneGuid = AssetGuid.Parse(opts["--scene-guid"]);
        var map = new InputActionMap()
            .BindTouchAction("ActionA", 0.70f, 0.70f, 1.0f, 1.0f)
            .BindTouchStick2D("Move", 0.20f, 0.75f, 0.15f, 0.10f);

        var mod = new M56LiveTouchLifecycleModule();
        var hostOpts = new GameHostOptions
        {
            ApplicationName = "Atlantis M5-6 Live Touch & Lifecycle Test",
            CatalogPath = opts["--catalog"],
            SceneGuid = sceneGuid,
            ShaderManifestPath = opts["--shader-manifest"],
            DefaultEnvironmentPath = opts["--env"],
            DefaultEnvironmentMetaPath = opts["--env-meta"],
            EnableValidationLayers = true,
            InputActions = map,
            MaxFrames = 300,
        };

        using var err = new StringWriter();
        int rc = GameHost.Run(mod, hostOpts, err);
        string errText = err.ToString();
        Assert(rc == GameHost.ExitOk, $"live M5-6 touch/lifecycle failed rc={rc}: {errText}");
        Assert(!errText.Contains("VUID-", StringComparison.Ordinal) && !errText.Contains("Validation Error", StringComparison.Ordinal),
            $"VVL error in live-touch-lifecycle: {errText}");
        Assert(mod.SawTouchStick && mod.SawTouchAction, $"expected live touch stick & action, stick={mod.SawTouchStick} act={mod.SawTouchAction}");
        Assert(mod.PauseCount == 1 && mod.ResumeCount == 1, $"expected 1 live pause & 1 resume, got {mod.PauseCount}/{mod.ResumeCount}");
        Assert(mod.TicksWhilePaused == 0, $"expected 0 ticks while paused, got {mod.TicksWhilePaused}");
    }

    private sealed class M56TouchInputState : IInputState
    {
        private TouchPoint[] _touches = Array.Empty<TouchPoint>();
        public M56TouchInputState(Vector2 viewportSize) => TouchViewportSize = viewportSize;
        public void SetTouches(params TouchPoint[] touches) => _touches = touches;
        public bool IsKeyDown(KeyCode key) => false;
        public bool WasKeyPressed(KeyCode key) => false;
        public bool WasKeyReleased(KeyCode key) => false;
        public Vector2 PointerPosition { get; set; } = Vector2.Zero;
        public Vector2 PointerDelta => Vector2.Zero;
        public Vector2 WheelDelta { get; set; } = Vector2.Zero;
        public bool IsPointerDown(PointerButton button) => false;
        public bool IsWindowFocused => true;
        public int TouchCount => _touches.Length;
        public ReadOnlySpan<TouchPoint> Touches => _touches;
        public Vector2 TouchViewportSize { get; }
    }

    private sealed class M56TouchLifecycleModule : SystemGameModule
    {
        private readonly ProbeSys _sys = new();
        public int PauseCount => _sys.PauseCount;
        public int ResumeCount => _sys.ResumeCount;
        public int TicksRun => _sys.TicksRun;
        public float MaxStickX => _sys.MaxStickX;
        protected override void ConfigureSystems(SystemScheduler scheduler) => scheduler.Add(_sys);

        private sealed class ProbeSys : IGameSystem
        {
            public int PauseCount { get; private set; }
            public int ResumeCount { get; private set; }
            public int TicksRun { get; private set; }
            public float MaxStickX { get; private set; }
            public string Name => "M56.TouchProbe";
            public SystemPhase Phase => SystemPhase.FixedSimulation;
            public void OnPause(IGameContext context) => PauseCount++;
            public void OnResume(IGameContext context) => ResumeCount++;
            public void OnTick(IGameContext context, float deltaTime)
            {
                TicksRun++;
                Vector2 move = context.Actions.ReadAxis2D("Move");
                if (move.X > MaxStickX) MaxStickX = move.X;
            }
        }
    }

    private sealed class M56ZeroAllocTouchModule : IGameModule
    {
        private long _allocBefore;
        public long SteadyAllocBytes { get; private set; }
        public void OnStart(IGameContext context) { }
        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            if (context.TickCount == 10) _allocBefore = GC.GetAllocatedBytesForCurrentThread();
            _ = context.Input.TouchCount;
            _ = context.Input.Touches.Length;
            _ = context.Actions.ReadAxis2D("Move");
            _ = context.Actions.IsActionPressed("Jump");
            if (context.TickCount == 25) SteadyAllocBytes = GC.GetAllocatedBytesForCurrentThread() - _allocBefore;
        }
        public void OnShutdown(IGameContext context) { }
    }

    private sealed class M56LiveTouchLifecycleModule : SystemGameModule
    {
        private readonly LiveSys _sys = new();
        public bool SawTouchStick => _sys.SawTouchStick;
        public bool SawTouchAction => _sys.SawTouchAction;
        public int PauseCount => _sys.PauseCount;
        public int ResumeCount => _sys.ResumeCount;
        public int TicksWhilePaused => _sys.TicksWhilePaused;
        protected override void ConfigureSystems(SystemScheduler scheduler) => scheduler.Add(_sys);

        private sealed class LiveSys : IGameSystem
        {
            private bool _paused;
            private bool _injectedTouch;
            private bool _triggeredPause;
            public bool SawTouchStick { get; private set; }
            public bool SawTouchAction { get; private set; }
            public int PauseCount { get; private set; }
            public int ResumeCount { get; private set; }
            public int TicksWhilePaused { get; private set; }
            public string Name => "M56.LiveTouchLifecycle";
            public SystemPhase Phase => SystemPhase.FixedSimulation;

            public void OnPause(IGameContext context)
            {
                _paused = true;
                PauseCount++;
                // Schedule resume on a background timer to verify real GameHost sleep/wake and clock reset.
                Task.Run(async () =>
                {
                    await Task.Delay(50);
                    AndroidRuntimeHostBridge.NotifyLifecycle(HostLifecycleEvent.Resume);
                });
            }

            public void OnResume(IGameContext context)
            {
                _paused = false;
                ResumeCount++;
            }

            public void OnTick(IGameContext context, float deltaTime)
            {
                if (_paused) TicksWhilePaused++;
                if (!_injectedTouch && context.TickCount >= 1)
                {
                    _injectedTouch = true;
                    Vector2 vp = context.Input.TouchViewportSize;
                    AndroidRuntimeHostBridge.InjectTouch(1, TouchPhase.Began, vp.X * 0.32f, vp.Y * 0.75f, 1.0f);
                    AndroidRuntimeHostBridge.InjectTouch(2, TouchPhase.Began, vp.X * 0.85f, vp.Y * 0.85f, 1.0f);
                    return;
                }
                if (context.Actions.ReadAxis2D("Move").X > 0.3f) SawTouchStick = true;
                if (context.Actions.IsActionPressed("ActionA")) SawTouchAction = true;
                if (SawTouchStick && SawTouchAction && !_triggeredPause)
                {
                    _triggeredPause = true;
                    AndroidRuntimeHostBridge.NotifyLifecycle(HostLifecycleEvent.Pause);
                }
                if (ResumeCount >= 1 && context.TickCount >= 5)
                {
                    context.RequestExit();
                }
            }
        }
    }

    private static void TestUiDocumentHudProbe()
    {
        // Spec 0237 R4: minimal M1 tracer loading a saved atlantis.ui/1 timer HUD into legacy IHudView.
        string tempPath = Path.Combine(Path.GetTempPath(), $"atlantis_ui_probe_{Guid.NewGuid():N}.ui.json");
        try
        {
            const string json = """
                {
                  "schema": "atlantis.ui/1",
                  "id": "race-timer-probe",
                  "canvas": { "reference": [1920, 1080], "fit": "contain", "respectSafeArea": true },
                  "root": {
                    "id": "root",
                    "type": "Panel",
                    "children": [
                      {
                        "id": "timer_text",
                        "type": "Text",
                        "props": { "anchor": "topRight", "inset": [24, 24], "size": [180, 32], "text": "00.00S", "fontSize": 16 },
                        "bindings": { "text": "race.lapSeconds" }
                      }
                    ]
                  }
                }
                """;
            File.WriteAllText(tempPath, json, new UTF8Encoding(false));
            var probe = UiDocumentHudProbe.LoadFromFile(tempPath);
            var hud = new HeadlessHudView(1280, 720);
            probe.Draw(hud, port => port == "race.lapSeconds" ? "TIME 12.35S" : null);

            if (hud.Commands.Count != 1)
                throw new InvalidOperationException($"Expected 1 HUD command, got {hud.Commands.Count}.");
            HudCommand cmd = hud.Commands[0];
            if (cmd.Kind != HudCommandKind.Text || cmd.Text != "TIME 12.35S" || MathF.Abs(cmd.X - (1280f - 180f - 24f)) > 0.01f)
                throw new InvalidOperationException($"Unexpected probe command: {cmd}");
            Console.WriteLine("PASS engine ui-hud-probe");
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    private static void TestUiReplayAndSafeAreaHeadless()
    {
        // Spec 0238 R3: InputReplay uiEnv round-trip, PlaytestTrace hit-node action logging, and HeadlessUiView.
        var sceneGuid = AssetGuid.Parse("11111111-2222-3333-4444-555555555555");
        var uiEnv = new UiReplayEnvironment(2340, 1080, 88f, 0f, 88f, 34f, "zh-CN", 1.0f, "sha-font", "sha-pkg");
        var replay = new InputReplay(sceneGuid, 1f / 60f, 10, Array.Empty<InputReplayEvent>(), uiEnv);
        string text = replay.ToJsonLines();
        InputReplay parsed = InputReplay.Parse(text);
        if (!parsed.UiEnvironment.HasValue || parsed.UiEnvironment.Value.ViewportWidth != 2340 ||
            parsed.UiEnvironment.Value.SafeLeft != 88f || parsed.UiEnvironment.Value.Locale != "zh-CN")
            throw new InvalidOperationException("InputReplay uiEnv round-trip mismatch.");

        var trace = new PlaytestTrace();
        trace.RecordUiAction("race.pause", "btn_pause", "viewport=2340x1080");
        if (trace.Entries.Count != 1 || trace.Entries[0].Name != "ui.action:race.pause" ||
            !trace.Entries[0].Detail.Contains("hit=btn_pause", StringComparison.Ordinal))
            throw new InvalidOperationException("PlaytestTrace.RecordUiAction did not record hit node.");

        var headless = new HeadlessUiView(2340, 1080, new Atlantis.Ui.Core.Layout.SafeAreaInsets(88f, 0f, 88f, 34f));
        uint tex = headless.UploadTextureRgba8(2, 2, new byte[16]);
        if (tex == 0 || !headless.ReleaseTexture(tex))
            throw new InvalidOperationException("HeadlessUiView texture handle failed.");

        var frame = new Atlantis.Ui.Core.Runtime.UiBatchFrame();
        frame.Clear(2340, 1080);
        frame.AddQuad(100, 100, 200, 50, 0, 0, 1, 1, 1, 1, 1, 1, 0, Atlantis.Ui.Core.Runtime.UiBlendMode.AlphaBlend,
            new Atlantis.Ui.Core.Layout.UiRect(0, 0, 2340, 1080));
        headless.Submit(frame);
        if (headless.LastBatchCount != 1 || headless.LastVertexCount != 4)
            throw new InvalidOperationException("HeadlessUiView did not record batch counts.");
        Console.WriteLine("PASS engine ui-replay-safe-area");
    }

    private static void TestLiveUiBatches(Dictionary<string, string> opts)
    {
        // Spec 0238 R4 & Spec 0275 (P1-11): real cross-frame Vulkan VVL=0 before/after PNG captures across all 3 official packages + cross-frame 200-reload GPU lifecycle.
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_ui_batches_live_{Environment.ProcessId}_{Guid.NewGuid():N}");
        string sessionPath = Path.Combine(tmpDir, "session.json");
        string[] captureNames =
        {
            "ui_off", "ui_on",
            "ruins_before", "ruins_after",
            "racing_before", "racing_after",
            "rpg_before", "rpg_after",
            "m8_overlays",
        };
        const int reloadFrameBatches = 20;
        int totalStages = captureNames.Length + reloadFrameBatches;
        string[] capturePaths = captureNames.Select(n => Path.Combine(tmpDir, n + ".png")).ToArray();
        ulong[] capturedFrames = new ulong[totalStages];
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            var stageReady = new ManualResetEventSlim[totalStages];
            var stageDone = new ManualResetEventSlim[totalStages];
            for (int i = 0; i < totalStages; ++i)
            {
                stageReady[i] = new ManualResetEventSlim(false);
                stageDone[i] = new ManualResetEventSlim(false);
            }

            Task captureTask = Task.Run(() =>
            {
                stageReady[0].Wait(cts.Token);
                SessionInfo session = SessionFile.Read(sessionPath);
                using RemoteSession remote = RemoteSession.Connect(session);
                for (int s = 0; s < totalStages; ++s)
                {
                    if (s > 0) stageReady[s].Wait(cts.Token);
                    string? pngPath = s < captureNames.Length ? capturePaths[s] : null;
                    StepResult r = remote.Control.Step(new StepRequest(1u, pngPath));
                    Assert(r.IsOk, $"live-ui-batches stage {s} ({(s < captureNames.Length ? captureNames[s] : $"reload_{s}")}) step failed: {r.Error}");
                    if (pngPath is not null)
                        Assert(r.Report?.Image is not null, $"live-ui-batches stage {s} ({captureNames[s]}) produced no capture image.");
                    capturedFrames[s] = r.Report?.Frame ?? (ulong)(s + 1);
                    stageDone[s].Set();
                }
            }, cts.Token);

            var mod = new LiveUiBatchesModule(sessionPath, stageReady, stageDone, captureNames.Length, reloadFrameBatches);
            var liveOpts = BuildLiveOptions(opts, "Atlantis Live UI Batches Test", 600);
            liveOpts.RemotePort = 0;
            liveOpts.SessionFilePath = sessionPath;

            try
            {
                using var err = new StringWriter();
                int rc = GameHost.Run(mod, liveOpts, err);
                Assert(rc == GameHost.ExitOk, $"live-ui-batches failed rc={rc}: {err}");
            }
            finally
            {
                cts.Cancel();
            }

            captureTask.GetAwaiter().GetResult();
            Assert(mod.Completed && mod.TotalGpuReloads == 200, $"live-ui-batches did not complete cleanly (completed={mod.Completed}, reloads={mod.TotalGpuReloads}).");

            // Verify advancing Vulkan frame indices, valid non-blank PNGs, and visible before/after pixel deltas across all 3 official packages.
            for (int s = 1; s < captureNames.Length; ++s)
                Assert(capturedFrames[s] > capturedFrames[s - 1], $"Frame index must advance between {captureNames[s - 1]} ({capturedFrames[s - 1]}) and {captureNames[s]} ({capturedFrames[s]}).");

            var decodedPixels = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            for (int i = 0; i < captureNames.Length; ++i)
            {
                byte[] pngBytes = File.ReadAllBytes(capturePaths[i]);
                byte[] rgba = Array.Empty<byte>();
                bool decoded = pngBytes.Length > 100 && UiPngDecoder.TryDecodeRgba8(pngBytes, out int pw, out int ph, out rgba) && pw > 0 && ph > 0;
                Assert(decoded, $"Captured Vulkan PNG '{captureNames[i]}' failed decode or is unexpectedly small ({pngBytes.Length} B).");
                decodedPixels[captureNames[i]] = rgba;
                if (i > 0)
                    Assert(CountNonUniformPixels(rgba) > 100, $"Captured Vulkan PNG '{captureNames[i]}' appears blank/uniform.");
            }

            Assert(CountDifferingPixels(decodedPixels["ui_off"], decodedPixels["ui_on"]) > 100, "ui_on must visibly differ from ui_off.");
            Assert(CountDifferingPixels(decodedPixels["ruins_before"], decodedPixels["ruins_after"]) > 50, "RuinsAdventure before/after Vulkan captures must visibly differ.");
            Assert(CountDifferingPixels(decodedPixels["racing_before"], decodedPixels["racing_after"]) > 50, "TimedRacing before/after Vulkan captures must visibly differ.");
            Assert(CountDifferingPixels(decodedPixels["rpg_before"], decodedPixels["rpg_after"]) > 100, "RpgInventory before/after Vulkan captures must visibly differ.");

            for (int i = 0; i < totalStages; ++i) { stageReady[i].Dispose(); stageDone[i].Dispose(); }
            Console.WriteLine($"PASS engine live-ui-batches (captures={captureNames.Length} frames={capturedFrames[0]}..{capturedFrames[^1]} gpuReloads={mod.TotalGpuReloads} VVL=0)");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static int CountNonUniformPixels(byte[] rgba)
    {
        if (rgba.Length < 8) return 0;
        byte r0 = rgba[0], g0 = rgba[1], b0 = rgba[2];
        int diff = 0;
        for (int i = 4; i + 3 < rgba.Length; i += 4)
            if (Math.Abs(rgba[i] - r0) + Math.Abs(rgba[i + 1] - g0) + Math.Abs(rgba[i + 2] - b0) > 8) diff++;
        return diff;
    }

    private static int CountDifferingPixels(byte[] a, byte[] b)
    {
        int len = Math.Min(a.Length, b.Length);
        int diff = 0;
        for (int i = 0; i + 3 < len; i += 4)
            if (Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]) > 8) diff++;
        return diff;
    }

    // Cross-frame Vulkan GPU verification state machine covering all 3 official packages + 200-reload lifecycle (Spec 0275 R5).
    private sealed class LiveUiBatchesModule : IGameModule
    {
        private readonly string _sessionPath;
        private readonly ManualResetEventSlim[] _stageReady;
        private readonly ManualResetEventSlim[] _stageDone;
        private readonly int _captureCount;
        private readonly int _reloadBatches;
        private int _stage;
        private uint _tex;
        private uint _activeReloadTex;
        private Atlantis.Ui.Core.Runtime.UiInstance? _ui;
        private UiAssetTextureResolver? _ruinsTex;
        private Atlantis.Ui.Core.Runtime.UiInstance? _ruinsUi;
        private UiAssetTextureResolver? _racingTex;
        private Atlantis.Ui.Core.Bindings.UiDataContext? _racingData;
        private Atlantis.Ui.Core.Bindings.UiPortId _raceRemPort, _raceLapPort, _raceProgPort;
        private Atlantis.Ui.Core.Runtime.UiInstance? _racingUi;
        private RpgInventoryModule? _rpgMod;
        private Atlantis.Ui.Core.UiDocument? _reloadDoc;
        private byte[] _reloadRgba = Array.Empty<byte>();
        public bool Completed { get; private set; }
        public int TotalGpuReloads { get; private set; }

        public LiveUiBatchesModule(string sessionPath, ManualResetEventSlim[] ready, ManualResetEventSlim[] done, int captureCount, int reloadBatches)
        {
            _sessionPath = sessionPath;
            _stageReady = ready;
            _stageDone = done;
            _captureCount = captureCount;
            _reloadBatches = reloadBatches;
        }

        public void OnStart(IGameContext context)
        {
            byte[] rgba = new byte[8 * 8 * 4];
            for (int i = 0; i < 64; ++i) { rgba[i * 4 + 0] = 64; rgba[i * 4 + 1] = 210; rgba[i * 4 + 2] = 250; rgba[i * 4 + 3] = 255; }
            _tex = context.Ui.UploadTextureRgba8(8, 8, rgba);
            _reloadRgba = new byte[4 * 4 * 4];
            for (int i = 0; i < _reloadRgba.Length; i += 4) { _reloadRgba[i] = 90; _reloadRgba[i + 1] = 200; _reloadRgba[i + 2] = 240; _reloadRgba[i + 3] = 255; }
            _reloadDoc = new Atlantis.Ui.Core.UiDocument
            {
                Id = "gpu-stress-200",
                Canvas = new Atlantis.Ui.Core.UiCanvas(1280, 720, Atlantis.Ui.Core.UiCanvasFit.Contain, false),
                Root = new Atlantis.Ui.Core.UiNode
                {
                    Id = "root", Type = "Panel", Props = { ["anchor"] = Atlantis.Ui.Core.UiPropValue.FromString("stretch") },
                    Children =
                    {
                        new Atlantis.Ui.Core.UiNode { Id = "vl", Type = "ScrollView", Props = { ["anchor"] = Atlantis.Ui.Core.UiPropValue.FromString("topLeft"), ["inset"] = Atlantis.Ui.Core.UiPropValue.FromVec2(20, 20), ["size"] = Atlantis.Ui.Core.UiPropValue.FromVec2(320, 200), ["clipContent"] = Atlantis.Ui.Core.UiPropValue.FromBool(true) } },
                    },
                },
            };

            var doc = new Atlantis.Ui.Core.UiDocument
            {
                Id = "live-ui-test",
                Canvas = new Atlantis.Ui.Core.UiCanvas(1920, 1080, Atlantis.Ui.Core.UiCanvasFit.Contain, true),
                Root = new Atlantis.Ui.Core.UiNode
                {
                    Id = "root", Type = "Panel",
                    Children =
                    {
                        new Atlantis.Ui.Core.UiNode
                        {
                            Id = "card", Type = "Panel",
                            Props =
                            {
                                ["anchor"] = Atlantis.Ui.Core.UiPropValue.FromString("topLeft"),
                                ["inset"] = Atlantis.Ui.Core.UiPropValue.FromVec2(32, 32),
                                ["size"] = Atlantis.Ui.Core.UiPropValue.FromVec2(420, 140),
                                ["backgroundColor"] = Atlantis.Ui.Core.UiPropValue.FromVec4(0.08, 0.1, 0.14, 0.92),
                                ["borderColor"] = Atlantis.Ui.Core.UiPropValue.FromVec4(0.2, 0.82, 0.96, 1.0),
                                ["borderWidth"] = Atlantis.Ui.Core.UiPropValue.FromDouble(3.0),
                            },
                            Children =
                            {
                                new Atlantis.Ui.Core.UiNode
                                {
                                    Id = "bar", Type = "ProgressBar",
                                    Props =
                                    {
                                        ["anchor"] = Atlantis.Ui.Core.UiPropValue.FromString("bottomLeft"),
                                        ["inset"] = Atlantis.Ui.Core.UiPropValue.FromVec2(16, 16),
                                        ["size"] = Atlantis.Ui.Core.UiPropValue.FromVec2(388, 24),
                                        ["value"] = Atlantis.Ui.Core.UiPropValue.FromDouble(0.75),
                                    },
                                },
                            },
                        },
                    },
                },
            };
            _ui = new Atlantis.Ui.Core.Runtime.UiInstance(doc);
            context.Ui.SetSafeAreaOverride(new Atlantis.Ui.Core.Layout.SafeAreaInsets(64f, 16f, 64f, 24f));
            Assert(MathF.Abs(context.Ui.SafeArea.Left - 64f) < 0.01f, "Live SafeArea override mismatch.");
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime) { }

        public void OnUpdate(IGameContext context, float deltaTime)
        {
            if (_ui is null) return;
            if (_stage == 0)
            {
                if (!File.Exists(_sessionPath)) return;
                context.Ui.Clear();
                _stageReady[0].Set();
                _stage = 1;
                return;
            }

            if (!_stageDone[_stage - 1].IsSet) return;

            int s = _stage;
            if (s == 1)
            {
                _ui.AttachViewport(context.Ui.ViewportWidth, context.Ui.ViewportHeight, context.Ui.SafeArea);
                var frame = _ui.BuildBatches();
                frame.AddQuad(120f, 120f, 96f, 96f, 0f, 0f, 1f, 1f, 1f, 1f, 1f, 0.9f, _tex,
                    Atlantis.Ui.Core.Runtime.UiBlendMode.PremultipliedAlpha,
                    new Atlantis.Ui.Core.Layout.UiRect(0, 0, context.Ui.ViewportWidth, context.Ui.ViewportHeight));
                context.Ui.Submit(frame);
                _stageReady[1].Set();
                _stage = 2;
            }
            else if (s == 2)
            {
                // Real RuinsAdventure title menu (EN, saveState=hasSave).
                context.Ui.SetSafeAreaOverride(null);
                string ruinsDir = RequireSampleUiDir("RuinsAdventure");
                var (cat, _) = Atlantis.Ui.Core.Bindings.UiProjectCatalog.LoadFromDirectory(ruinsDir);
                var doc = Atlantis.Ui.Core.UiDocumentCodec.Parse(File.ReadAllText(Path.Combine(ruinsDir, "title_menu.ui.json"))).Document!;
                _ruinsTex = new UiAssetTextureResolver(context.Ui, cat, ruinsDir);
                _ruinsUi = new Atlantis.Ui.Core.Runtime.UiInstance(doc, cat!.Fonts, _ruinsTex, cat, locale: "en");
                _ruinsUi.AttachViewport(context.Ui.ViewportWidth, context.Ui.ViewportHeight, context.Ui.SafeArea);
                _ruinsUi.SetControllerPage("saveState", "hasSave");
                _ruinsUi.UpdateLayout();
                var f = _ruinsUi.BuildBatches();
                Assert(f.VertexCount > 0, "RuinsAdventure before frame must emit vertices.");
                context.Ui.Submit(f);
                _stageReady[2].Set();
                _stage = 3;
            }
            else if (s == 3)
            {
                // Real RuinsAdventure after controller & zh-CN locale interaction.
                _ruinsUi!.SetControllerPage("saveState", "noSave");
                _ruinsUi.SetLocale("zh-CN");
                _ruinsUi.UpdateLayout();
                var f = _ruinsUi.BuildBatches();
                Assert(f.VertexCount > 0, "RuinsAdventure after frame must emit vertices.");
                context.Ui.Submit(f);
                _stageReady[3].Set();
                _stage = 4;
            }
            else if (s == 4)
            {
                // Release RuinsAdventure after GPU frame completed; mount TimedRacing HUD before telemetry change.
                _ruinsUi?.Dispose(); _ruinsUi = null;
                _ruinsTex?.Dispose(); _ruinsTex = null;
                string raceDir = RequireSampleUiDir("TimedRacing");
                var (cat, _) = Atlantis.Ui.Core.Bindings.UiProjectCatalog.LoadFromDirectory(raceDir);
                var doc = Atlantis.Ui.Core.UiDocumentCodec.Parse(File.ReadAllText(Path.Combine(raceDir, "race_hud.ui.json"))).Document!;
                _racingData = new Atlantis.Ui.Core.Bindings.UiDataContext();
                _raceRemPort = _racingData.RegisterPort("race.remainingGates", Atlantis.Ui.Core.UiPropKind.Int);
                _raceLapPort = _racingData.RegisterPort("race.lapSeconds", Atlantis.Ui.Core.UiPropKind.Double);
                _raceProgPort = _racingData.RegisterPort("race.progress", Atlantis.Ui.Core.UiPropKind.Double);
                _racingData.SetInt(_raceRemPort, 4);
                _racingData.SetFloat(_raceLapPort, 12.5);
                _racingData.SetFloat(_raceProgPort, 0.25);
                _racingTex = new UiAssetTextureResolver(context.Ui, cat, raceDir);
                _racingUi = new Atlantis.Ui.Core.Runtime.UiInstance(doc, cat!.Fonts, _racingTex, cat, _racingData, locale: "en");
                _racingUi.AttachViewport(context.Ui.ViewportWidth, context.Ui.ViewportHeight, context.Ui.SafeArea);
                _racingUi.SyncBindings();
                _racingUi.UpdateLayout();
                var f = _racingUi.BuildBatches();
                Assert(f.VertexCount > 0, "TimedRacing before frame must emit vertices.");
                context.Ui.Submit(f);
                _stageReady[4].Set();
                _stage = 5;
            }
            else if (s == 5)
            {
                // TimedRacing after bound telemetry update.
                _racingData!.SetInt(_raceRemPort, 1);
                _racingData.SetFloat(_raceLapPort, 48.2);
                _racingData.SetFloat(_raceProgPort, 0.90);
                _racingUi!.SyncBindings();
                _racingUi.UpdateLayout();
                var f = _racingUi.BuildBatches();
                Assert(f.VertexCount > 0, "TimedRacing after frame must emit vertices.");
                context.Ui.Submit(f);
                _stageReady[5].Set();
                _stage = 6;
            }
            else if (s == 6)
            {
                // Release TimedRacing; mount RpgInventory 1,000-item templated screen with OFL CJK atlas.
                _racingUi?.Dispose(); _racingUi = null;
                _racingTex?.Dispose(); _racingTex = null;
                string rpgDir = RequireSampleUiDir("RpgInventory");
                _rpgMod = new RpgInventoryModule(rpgDir, RpgDatasetPreset.Full1000);
                _rpgMod.OnStart(context);
                Assert(_rpgMod.ActiveUiInstance is not null && _rpgMod.State.AllItems.Count == 1000, "RpgInventory must mount 1,000 items.");
                var f = _rpgMod.ActiveUiInstance!.BuildBatches();
                Assert(f.VertexCount > 0 && f.IndexCount > 0, "RpgInventory before frame must emit vertices.");
                context.Ui.Submit(f);
                _stageReady[6].Set();
                _stage = 7;
            }
            else if (s == 7)
            {
                // RpgInventory after tooltip + ConfirmDialog modal interaction.
                _rpgMod!.ActiveUiInstance!.ShowTooltip("ItemTooltip", text: "Astral Blade (Legendary)");
                _rpgMod.ActiveUiInstance.OpenOverlay("ConfirmDialog");
                _rpgMod.ActiveUiInstance.AdvanceAnimations(0.12f);
                var f = _rpgMod.ActiveUiInstance.BuildBatches();
                Assert(f.VertexCount > 0 && f.IndexCount > 0, "RpgInventory after frame must emit vertices.");
                context.Ui.Submit(f);
                _stageReady[7].Set();
                _stage = 8;
            }
            else if (s == 8)
            {
                // Release RpgInventory; render M8.4/M8.6 layered overlays + drag ghost on a real presented Vulkan frame.
                _rpgMod?.OnShutdown(context);
                _rpgMod = null;
                var m8Data = new Atlantis.Ui.Core.Bindings.UiDataContext();
                var items = new List<Atlantis.Ui.Core.Bindings.UiCollectionItem>(200);
                for (int i = 0; i < 200; ++i) items.Add(new($"k{i}", $"Item {i}"));
                m8Data.SetItems("inv.items", items);
                var m8Doc = Atlantis.Ui.Core.UiDocumentCodec.Parse("""
                {
                  "schema":"atlantis.ui/1","id":"live-m8-overlays",
                  "canvas":{"reference":[1280,720],"fit":"contain","respectSafeArea":false},
                  "root":{"id":"root","type":"Panel","props":{"anchor":"stretch","backgroundColor":[0.06,0.07,0.10,1]},"children":[
                    {"id":"bag","type":"Grid","props":{"anchor":"topLeft","inset":[24,24],"size":[480,320],"columns":3,"cellSize":[140,72],"dataSource":"inv.items","selectionMode":"multiple","draggable":true,"dragPayloadType":"item"}},
                    {"id":"slot","type":"Button","props":{"anchor":"topLeft","inset":[560,24],"size":[200,88],"label":"Equip","dropAcceptTypes":["item"]},"events":{"drop":{"action":"eq.drop"}}},
                    {"id":"dlg","type":"Modal","props":{"anchor":"center","size":[400,180],"title":"Confirm","open":true,"backdropColor":[0.02,0.03,0.06,0.55]}}
                  ]}
                }
                """).Document!;
                using var m8Ui = new Atlantis.Ui.Core.Runtime.UiInstance(m8Doc, data: m8Data);
                m8Ui.AttachViewport(context.Ui.ViewportWidth, context.Ui.ViewportHeight, context.Ui.SafeArea);
                m8Ui.UpdateLayout();
                var fM8 = m8Ui.BuildBatches();
                Assert(fM8.VertexCount > 0, "M8 overlays Vulkan frame must emit vertices.");
                context.Ui.Submit(fM8);
                _stageReady[8].Set();
                _stage = 9;
            }
            else if (s < _captureCount + _reloadBatches)
            {
                // Real cross-frame GPU 200-reload lifecycle (20 presented Vulkan frames x 10 reloads each; previous presented texture released after GPU frame completes).
                if (_activeReloadTex != 0u)
                {
                    context.Ui.ReleaseTexture(_activeReloadTex);
                    _activeReloadTex = 0u;
                }
                int batchIdx = s - _captureCount;
                for (int r = 0; r < 10; ++r)
                {
                    int cycle = batchIdx * 10 + r;
                    uint tex = context.Ui.UploadTextureRgba8(4, 4, _reloadRgba);
                    Assert(tex != 0, $"Cross-frame GPU reload cycle {cycle}: texture upload returned 0.");
                    using var inst = new Atlantis.Ui.Core.Runtime.UiInstance(_reloadDoc!);
                    inst.AttachViewport(context.Ui.ViewportWidth, context.Ui.ViewportHeight, context.Ui.SafeArea);
                    inst.UpdateLayout();
                    var vlist = new Atlantis.Ui.Core.Layout.UiVirtualList(inst, inst.FindNode("vl")!, 40f, 1000,
                        static (row, idx) => row.SetVirtualRowContent($"Row {idx}", $"k{idx}"),
                        gap: 0f, rowWidgetType: "Button", rowClickAction: "stress.pick");
                    vlist.FocusIndex((cycle * 5) % 1000);
                    var stressFrame = inst.BuildBatches();
                    stressFrame.AddQuad(16f, 16f, 24f, 24f, 0f, 0f, 1f, 1f, 1f, 1f, 1f, 1f, tex,
                        Atlantis.Ui.Core.Runtime.UiBlendMode.AlphaBlend,
                        new Atlantis.Ui.Core.Layout.UiRect(0, 0, context.Ui.ViewportWidth, context.Ui.ViewportHeight));
                    context.Ui.Submit(stressFrame);
                    TotalGpuReloads++;
                    if (r < 9) context.Ui.ReleaseTexture(tex);
                    else _activeReloadTex = tex;
                }
                _stageReady[s].Set();
                _stage = s + 1;
            }
            else
            {
                if (_activeReloadTex != 0u)
                {
                    context.Ui.ReleaseTexture(_activeReloadTex);
                    _activeReloadTex = 0u;
                }
                context.Ui.Clear();
                context.Ui.SetSafeAreaOverride(null);
                Completed = true;
                context.RequestExit();
            }
        }

        private static string RequireSampleUiDir(string sampleName)
        {
            foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            {
                string? dir = start;
                for (int depth = 0; depth < 8 && dir is not null; ++depth)
                {
                    string cand = Path.Combine(dir, "examples", "csharp", sampleName, "assets", "ui");
                    if (Directory.Exists(cand)) return cand;
                    dir = Directory.GetParent(dir)?.FullName;
                }
            }
            throw new DirectoryNotFoundException($"Sample UI directory not found: examples/csharp/{sampleName}/assets/ui");
        }

        public void OnShutdown(IGameContext context)
        {
            _rpgMod?.OnShutdown(context);
            _ruinsUi?.Dispose();
            _ruinsTex?.Dispose();
            _racingUi?.Dispose();
            _racingTex?.Dispose();
            _ui?.Dispose();
            if (_activeReloadTex != 0u) context.Ui.ReleaseTexture(_activeReloadTex);
            if (_tex != 0u) context.Ui.ReleaseTexture(_tex);
        }
    }

    // Spec 0242 M5 (T02/T03/T08): verifies migrated RuinsAdventure & TimedRacing UI screens, EN/CJK wrap, focus recovery, and single renderer.
    private static void TestUiSamplesT02T03(Dictionary<string, string> opts)
    {
        string repo = opts.TryGetValue("--repo", out string? r) ? r : Directory.GetCurrentDirectory();
        string ruinsUiDir = Path.Combine(repo, "examples", "csharp", "RuinsAdventure", "assets", "ui");
        string raceUiDir = Path.Combine(repo, "examples", "csharp", "TimedRacing", "assets", "ui");
        Assert(Directory.Exists(ruinsUiDir) && Directory.Exists(raceUiDir), "Sample assets/ui directories must exist.");

        // T02: RuinsAdventure title subtitle wrap (EN + zh-CN), saveState controller reflow & focus recovery, zero legacy HUD draw.
        var (ruinsCat, ruinsCatDiags) = Atlantis.Ui.Core.Bindings.UiProjectCatalog.LoadFromDirectory(ruinsUiDir);
        Assert(ruinsCat is not null && ruinsCatDiags.Count == 0, "RuinsAdventure ui_catalog.json must load cleanly.");
        var titleDoc = Atlantis.Ui.Core.UiDocumentCodec.Parse(File.ReadAllText(Path.Combine(ruinsUiDir, "title_menu.ui.json"))).Document!;
        using var titleUi = new Atlantis.Ui.Core.Runtime.UiInstance(titleDoc, catalog: ruinsCat, locale: "en");
        titleUi.AttachViewport(1280, 720);
        titleUi.SetControllerPage("saveState", "hasSave");
        titleUi.UpdateLayout();

        var card = titleUi.FindNode("card")!;
        var subtitle = titleUi.FindNode("subtitle")!;
        Assert(subtitle.GetEffectiveText() == "COLLECT 10 CRYSTALS TO UNLOCK EXIT", "EN subtitle resolved via textKey.");
        Assert(subtitle.CanvasRect.Right <= card.CanvasRect.Right, $"EN subtitle overflowed card: {subtitle.CanvasRect.Right} > {card.CanvasRect.Right}");

        titleUi.SetLocale("zh-CN");
        titleUi.UpdateLayout();
        Assert(subtitle.GetEffectiveText() == "收集 10 颗水晶以开启出口", "zh-CN subtitle resolved via localization.");
        Assert(subtitle.CanvasRect.Right <= card.CanvasRect.Right, "zh-CN subtitle must stay within card width.");

        float quitYHasSave = titleUi.FindNode("quitBtn")!.CanvasRect.Y;
        Assert(titleUi.SetFocus("continueBtn"), "Focus can target continueBtn when save exists.");
        Assert(titleUi.SetControllerPage("saveState", "noSave"), "Switch saveState to noSave.");
        Assert(!titleUi.FindNode("continueBtn")!.IsVisible, "continueBtn hidden when noSave.");
        Assert(titleUi.FindNode("quitBtn")!.CanvasRect.Y < quitYHasSave, "Stack reflowed quitBtn upward after hiding continueBtn.");
        Assert(titleUi.FocusedNodeId is not null && titleUi.FocusedNodeId != "continueBtn", "Focus moved cleanly off hidden continueBtn.");

        // T03 & T08: TimedRacing RaceHUD@1.2.0 + Counter@1.0.0 (4 -> 2 -> 0) across 1280x720, 1920x1080, 2340x1080 safe area.
        var (raceCat, raceCatDiags) = Atlantis.Ui.Core.Bindings.UiProjectCatalog.LoadFromDirectory(raceUiDir);
        Assert(raceCat is not null && raceCatDiags.Count == 0, "TimedRacing ui_catalog.json must load cleanly.");
        var hudDoc = Atlantis.Ui.Core.UiDocumentCodec.Parse(File.ReadAllText(Path.Combine(raceUiDir, "race_hud.ui.json"))).Document!;
        var raceData = new Atlantis.Ui.Core.Bindings.UiDataContext();
        var pRem = raceData.RegisterPort("race.remainingGates", Atlantis.Ui.Core.UiPropKind.Int);
        var pTime = raceData.RegisterPort("race.lapSeconds", Atlantis.Ui.Core.UiPropKind.Double);
        var pProg = raceData.RegisterPort("race.progress", Atlantis.Ui.Core.UiPropKind.Double);

        using var raceUi = new Atlantis.Ui.Core.Runtime.UiInstance(hudDoc, catalog: raceCat, data: raceData, locale: "en");
        foreach (var (w, h, sa) in new[]
        {
            (1280f, 720f, Atlantis.Ui.Core.Layout.SafeAreaInsets.Zero),
            (1920f, 1080f, Atlantis.Ui.Core.Layout.SafeAreaInsets.Zero),
            (2340f, 1080f, new Atlantis.Ui.Core.Layout.SafeAreaInsets(120f, 40f, 120f, 48f)),
        })
        {
            raceUi.AttachViewport(w, h, sa);
            raceUi.UpdateLayout();
            var pauseRect = raceUi.FindNode("race/pause")!.ScreenRect;
            Assert(pauseRect.X >= sa.Left && pauseRect.Right <= w - sa.Right + 0.5f && pauseRect.Y >= sa.Top,
                $"RaceHUD pause button must respect safe area on {w}x{h}.");
        }

        foreach (int rem in new[] { 4, 2, 0 })
        {
            raceData.SetInt(pRem, rem);
            raceData.SetFloat(pTime, (4 - rem) * 3.15);
            raceData.SetFloat(pProg, (4 - rem) / 4.0);
            raceUi.UpdateLayout();
            Assert(raceUi.FindNode("remainingCounter/value")!.GetEffectiveText() == $"REMAINING {rem}", $"Expected REMAINING {rem}.");
        }
        raceUi.SetLocale("zh-CN");
        raceUi.UpdateLayout();
        Assert(raceUi.FindNode("remainingCounter/value")!.GetEffectiveText() == "剩余 0", "Expected zh-CN remaining counter.");

        // Pause button click emits race.pause cleanly without bleeding through.
        var pr = raceUi.FindNode("race/pause")!.ScreenRect;
        float cx = pr.X + pr.Width * 0.5f, cy = pr.Y + pr.Height * 0.5f;
        var downRes = raceUi.ProcessInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(cx, cy, true, true), 1);
        var upRes = raceUi.ProcessInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(cx, cy, false, true), 2);
        Assert(downRes.ConsumedPointer && upRes.ConsumedPointer, "Pause button consumes pointer click.");
        Assert(raceUi.Actions.TryDequeue(out var act) && act.ActionId == "race.pause" && !raceUi.Actions.TryDequeue(out _),
            "Pause button emits exactly one race.pause action.");

        Console.WriteLine("Atlantis.Engine.Tests [ui-samples-t02-t03]: PASS");
    }

    // Spec 0249 M7 (P0-01, P1-07, T09): real OFL .afont TextureHandle>0, MissingGlyph=0, 200-reload zero texture leaks, and UiInputAdapter wheel->UiVirtualList.
    private static void TestUiM7Runtime(Dictionary<string, string> opts)
    {
        string repo = opts.TryGetValue("--repo", out string? r) ? r : Directory.GetCurrentDirectory();
        string ruinsUiDir = Path.Combine(repo, "examples", "csharp", "RuinsAdventure", "assets", "ui");
        string raceUiDir = Path.Combine(repo, "examples", "csharp", "TimedRacing", "assets", "ui");

        // 1. P0-01: Verify both RuinsAdventure & TimedRacing load baked SIL OFL 1.1 .afont atlases with TextureHandle > 0 and 0 MissingGlyph on EN & zh-CN.
        var countingUi = new CountingMockUiView();
        foreach (var (name, uiDir, screenFile) in new[]
        {
            ("RuinsAdventure", ruinsUiDir, "title_menu.ui.json"),
            ("TimedRacing", raceUiDir, "title_menu.ui.json"),
        })
        {
            var (cat, catDiags) = Atlantis.Ui.Core.Bindings.UiProjectCatalog.LoadFromDirectory(uiDir);
            bool catHasError = false;
            foreach (var d in catDiags) if (d.Severity == Atlantis.Ui.Core.UiDiagnosticSeverity.Error) catHasError = true;
            Assert(cat is not null && cat.HasBakedFonts && !catHasError,
                $"{name} must load baked OFL .afont catalog cleanly.");
            var doc = Atlantis.Ui.Core.UiDocumentCodec.Parse(File.ReadAllText(Path.Combine(uiDir, screenFile))).Document!;
            using var resolver = new UiAssetTextureResolver(countingUi, cat!, uiDir);
            foreach (string locale in new[] { "en", "zh-CN" })
            {
                using var inst = new Atlantis.Ui.Core.Runtime.UiInstance(doc, cat!.Fonts, resolver, cat, locale: locale);
                inst.AttachViewport(1280, 720);
                inst.UpdateLayout();
                bool hasMissingGlyph = false;
                foreach (var d in inst.Diagnostics) if (d.Code == Atlantis.Ui.Core.UiErrorCode.MissingGlyph) hasMissingGlyph = true;
                Assert(!hasMissingGlyph, $"{name} ({locale}) reported MissingGlyph.");
                var frame = inst.BuildBatches();
                bool hasTexturedGlyphBatch = false;
                foreach (var b in frame.Batches)
                {
                    if (b.TextureHandle > 0u) hasTexturedGlyphBatch = true;
                }
                Assert(hasTexturedGlyphBatch, $"{name} ({locale}) must emit glyph batches with TextureHandle > 0.");
                Assert(resolver.ActiveTextureCount >= 1, $"{name} resolver must cache uploaded glyph atlas.");
            }
            resolver.Dispose();
            Assert(resolver.ActiveTextureCount == 0 && countingUi.LiveTextures == 0, $"{name} resolver must release all GPU textures on dispose.");
        }

        // 2. T09 200-reload stability: 200 consecutive create -> update -> build -> dispose cycles leak zero GPU texture handles.
        var (ruinsCat, _) = Atlantis.Ui.Core.Bindings.UiProjectCatalog.LoadFromDirectory(ruinsUiDir);
        var ruinsTitleDoc = Atlantis.Ui.Core.UiDocumentCodec.Parse(File.ReadAllText(Path.Combine(ruinsUiDir, "title_menu.ui.json"))).Document!;
        for (int iter = 0; iter < 200; ++iter)
        {
            using var res = new UiAssetTextureResolver(countingUi, ruinsCat, ruinsUiDir);
            using var inst = new Atlantis.Ui.Core.Runtime.UiInstance(ruinsTitleDoc, ruinsCat!.Fonts, res, ruinsCat, locale: (iter & 1) == 0 ? "en" : "zh-CN");
            inst.AttachViewport(1280, 720);
            inst.UpdateLayout();
            _ = inst.BuildBatches();
        }
        Assert(countingUi.LiveTextures == 0, $"200 reload cycles leaked {countingUi.LiveTextures} GPU textures.");

        // 3. P1-07: UiInputAdapter forwards IInputState.WheelDelta (-3 -> 120px) into 1000-row UiVirtualList (40px height, 0 gap -> FirstVisibleIndex 0 -> 3).
        var listDoc = new Atlantis.Ui.Core.UiDocument
        {
            Id = "m7-wheel",
            Canvas = new Atlantis.Ui.Core.UiCanvas(1280, 720, Atlantis.Ui.Core.UiCanvasFit.Contain, false),
            Root = new Atlantis.Ui.Core.UiNode
            {
                Id = "root", Type = "Panel", Props = { ["anchor"] = Atlantis.Ui.Core.UiPropValue.FromString("stretch") },
                Children =
                {
                    new Atlantis.Ui.Core.UiNode { Id = "sv", Type = "ScrollView", Props = { ["anchor"] = Atlantis.Ui.Core.UiPropValue.FromString("topLeft"), ["inset"] = Atlantis.Ui.Core.UiPropValue.FromVec2(50, 50), ["size"] = Atlantis.Ui.Core.UiPropValue.FromVec2(320, 200), ["clipContent"] = Atlantis.Ui.Core.UiPropValue.FromBool(true) } },
                },
            },
        };
        using var listUi = new Atlantis.Ui.Core.Runtime.UiInstance(listDoc);
        listUi.AttachViewport(1280, 720);
        listUi.UpdateLayout();
        var vlist = new Atlantis.Ui.Core.Layout.UiVirtualList(listUi, listUi.FindNode("sv")!, 40f, 1000,
            (row, idx) => row.SetVirtualRowContent($"Item {idx}", $"k_{idx}"), gap: 0f);
        var adapter = new UiInputAdapter();
        var mockIn = new MockInput { PointerPosition = new Vector2(120f, 120f), WheelDelta = new Vector2(0f, -3f) };
        var snap = adapter.Capture(mockIn);
        Assert(MathF.Abs(snap.WheelDeltaY - (-3f)) < 1e-4f, "UiInputAdapter must forward WheelDelta.Y.");
        listUi.ProcessInput(in snap, 1);
        Assert(vlist.FirstVisibleIndex == 3 && MathF.Abs(vlist.ScrollOffsetY - 120f) < 0.1f,
            $"Wheel scroll 120px must set FirstVisibleIndex=3 (got {vlist.FirstVisibleIndex}, offset={vlist.ScrollOffsetY}).");

        // 4. Spec 0252 C5: 200 warmup + 1000 forced UiBatchBuilder rebuilds with real UiAssetTextureResolver must allocate 0 B/rebuild.
        foreach (var (label, uiDir, screenFile) in new[]
        {
            ("TimedRacing", raceUiDir, "race_hud.ui.json"),
            ("RuinsAdventure", ruinsUiDir, "title_menu.ui.json"),
        })
        {
            var (cat, _) = Atlantis.Ui.Core.Bindings.UiProjectCatalog.LoadFromDirectory(uiDir);
            var doc = Atlantis.Ui.Core.UiDocumentCodec.Parse(File.ReadAllText(Path.Combine(uiDir, screenFile))).Document!;
            using var res = new UiAssetTextureResolver(countingUi, cat!, uiDir);
            using var inst = new Atlantis.Ui.Core.Runtime.UiInstance(doc, cat!.Fonts, res, cat, locale: "en");
            inst.AttachViewport(1280, 720);
            inst.UpdateLayout();
            var scratchFrame = new Atlantis.Ui.Core.Runtime.UiBatchFrame();
            for (int w = 0; w < 200; ++w)
                Atlantis.Ui.Core.Runtime.UiBatchBuilder.Build(inst.Root, inst.ViewportTransform, res, scratchFrame);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int rep = 0; rep < 1000; ++rep)
                Atlantis.Ui.Core.Runtime.UiBatchBuilder.Build(inst.Root, inst.ViewportTransform, res, scratchFrame);
            long allocBytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert(allocBytes == 0, $"Spec 0252 C5: {label} 1000 forced batch rebuilds with real atlas allocated {allocBytes} B (expected 0 B).");
        }

        // 5. Spec 0255 (UI-M8.1): steady-state 0 B/rebuild on settings_inventory.ui.json (1,000-item virtual Grid + List + form controls).
        string m81Fixture = Path.Combine(repo, "tests", "csharp", "Atlantis.Ui.Tests", "Fixtures", "settings_inventory.ui.json");
        if (File.Exists(m81Fixture))
        {
            var m81Doc = Atlantis.Ui.Core.UiDocumentCodec.Parse(File.ReadAllText(m81Fixture)).Document!;
            var m81Data = new Atlantis.Ui.Core.Bindings.UiDataContext();
            var m81Items = new List<Atlantis.Ui.Core.Bindings.UiCollectionItem>(1000);
            for (int i = 0; i < 1000; ++i) m81Items.Add(new($"inv_{i:D4}", $"Item #{i}"));
            m81Data.SetItems("inventory.items", m81Items);
            m81Data.SetItems("inventory.recent", m81Items.GetRange(0, 64));
            using var m81Inst = new Atlantis.Ui.Core.Runtime.UiInstance(m81Doc, data: m81Data);
            m81Inst.AttachViewport(1280, 720);
            m81Inst.UpdateLayout();
            var m81Frame = new Atlantis.Ui.Core.Runtime.UiBatchFrame();
            for (int w = 0; w < 200; ++w)
                Atlantis.Ui.Core.Runtime.UiBatchBuilder.Build(m81Inst.Root, m81Inst.ViewportTransform, Atlantis.Ui.Core.Runtime.NullUiTextureResolver.Instance, m81Frame);
            long beforeM81 = GC.GetAllocatedBytesForCurrentThread();
            for (int rep = 0; rep < 1000; ++rep)
                Atlantis.Ui.Core.Runtime.UiBatchBuilder.Build(m81Inst.Root, m81Inst.ViewportTransform, Atlantis.Ui.Core.Runtime.NullUiTextureResolver.Instance, m81Frame);
            long m81Alloc = GC.GetAllocatedBytesForCurrentThread() - beforeM81;
            Assert(m81Alloc == 0, $"Spec 0255 M8.1: 1000 forced batch rebuilds on settings_inventory.ui.json allocated {m81Alloc} B (expected 0 B).");
        }

        // 6. Spec 0258 (UI-M8.2): steady-state 0 B/rebuild on responsive_inventory.ui.json across narrow & wide viewports.
        string m82Fixture = Path.Combine(repo, "tests", "csharp", "Atlantis.Ui.Tests", "Fixtures", "responsive_inventory.ui.json");
        if (File.Exists(m82Fixture))
        {
            var m82Doc = Atlantis.Ui.Core.UiDocumentCodec.Parse(File.ReadAllText(m82Fixture)).Document!;
            var m82Data = new Atlantis.Ui.Core.Bindings.UiDataContext();
            var m82Items = new List<Atlantis.Ui.Core.Bindings.UiCollectionItem>(1000);
            for (int i = 0; i < 1000; ++i) m82Items.Add(new($"inv_{i:D4}", $"Relic #{i}"));
            m82Data.SetItems("inventory.items", m82Items);
            using var m82Inst = new Atlantis.Ui.Core.Runtime.UiInstance(m82Doc, data: m82Data);
            m82Inst.AttachViewport(800, 600);
            m82Inst.UpdateLayout();
            m82Inst.AttachViewport(2340, 1080, new Atlantis.Ui.Core.Layout.SafeAreaInsets(60f, 0f, 60f, 24f));
            m82Inst.UpdateLayout();
            var m82Frame = new Atlantis.Ui.Core.Runtime.UiBatchFrame();
            for (int w = 0; w < 200; ++w)
                Atlantis.Ui.Core.Runtime.UiBatchBuilder.Build(m82Inst.Root, m82Inst.ViewportTransform, Atlantis.Ui.Core.Runtime.NullUiTextureResolver.Instance, m82Frame);
            long beforeM82 = GC.GetAllocatedBytesForCurrentThread();
            for (int rep = 0; rep < 1000; ++rep)
                Atlantis.Ui.Core.Runtime.UiBatchBuilder.Build(m82Inst.Root, m82Inst.ViewportTransform, Atlantis.Ui.Core.Runtime.NullUiTextureResolver.Instance, m82Frame);
            long m82Alloc = GC.GetAllocatedBytesForCurrentThread() - beforeM82;
            Assert(m82Alloc == 0, $"Spec 0258 M8.2: 1000 forced batch rebuilds on responsive_inventory.ui.json allocated {m82Alloc} B (expected 0 B).");
        }

        // 7. Spec 0259 (UI-M8.3): steady-state 0 B/rebuild on inventory_equipment_m83.ui.json with expanded ItemSlot components & active state controllers.
        string m83Dir = Path.Combine(repo, "tests", "csharp", "Atlantis.Ui.Tests", "Fixtures", "m83_components");
        if (Directory.Exists(m83Dir))
        {
            var (m83Cat, _) = Atlantis.Ui.Core.Bindings.UiProjectCatalog.LoadFromDirectory(m83Dir);
            var m83Doc = Atlantis.Ui.Core.UiDocumentCodec.Parse(File.ReadAllText(Path.Combine(m83Dir, "inventory_equipment_m83.ui.json"))).Document!;
            var m83Data = new Atlantis.Ui.Core.Bindings.UiDataContext();
            m83Data.SetString("bag.slot0State", "selected");
            m83Data.SetString("bag.slot1State", "disabled");
            m83Data.SetString("equip.weaponState", "equipped");
            m83Data.SetString("equip.armorState", "empty");
            using var m83Inst = new Atlantis.Ui.Core.Runtime.UiInstance(m83Doc, catalog: m83Cat, data: m83Data);
            m83Inst.AttachViewport(1280, 720);
            m83Inst.UpdateLayout();
            var m83Frame = new Atlantis.Ui.Core.Runtime.UiBatchFrame();
            for (int w = 0; w < 200; ++w)
                Atlantis.Ui.Core.Runtime.UiBatchBuilder.Build(m83Inst.Root, m83Inst.ViewportTransform, Atlantis.Ui.Core.Runtime.NullUiTextureResolver.Instance, m83Frame);
            long beforeM83 = GC.GetAllocatedBytesForCurrentThread();
            for (int rep = 0; rep < 1000; ++rep)
                Atlantis.Ui.Core.Runtime.UiBatchBuilder.Build(m83Inst.Root, m83Inst.ViewportTransform, Atlantis.Ui.Core.Runtime.NullUiTextureResolver.Instance, m83Frame);
            long m83Alloc = GC.GetAllocatedBytesForCurrentThread() - beforeM83;
            Assert(m83Alloc == 0, $"Spec 0259 M8.3: 1000 forced batch rebuilds on inventory_equipment_m83.ui.json allocated {m83Alloc} B (expected 0 B).");
        }

        // 8. Spec 0260 (UI-M8.4): steady-state 0 B/rebuild on item_detail_modal_m84.ui.json with active Window, Popup, Modal & Tooltip layers.
        string m84Dir = Path.Combine(repo, "tests", "csharp", "Atlantis.Ui.Tests", "Fixtures", "m84_overlays");
        if (Directory.Exists(m84Dir))
        {
            var (m84Cat, _) = Atlantis.Ui.Core.Bindings.UiProjectCatalog.LoadFromDirectory(m84Dir);
            var m84Doc = Atlantis.Ui.Core.UiDocumentCodec.Parse(File.ReadAllText(Path.Combine(m84Dir, "item_detail_modal_m84.ui.json"))).Document!;
            using var m84Inst = new Atlantis.Ui.Core.Runtime.UiInstance(m84Doc, catalog: m84Cat);
            m84Inst.AttachViewport(1280, 720);
            m84Inst.UpdateLayout();
            m84Inst.OpenOverlay("pop_item_actions");
            m84Inst.OpenOverlay("dlg_confirm_destroy");
            var m84Frame = new Atlantis.Ui.Core.Runtime.UiBatchFrame();
            for (int w = 0; w < 200; ++w)
                Atlantis.Ui.Core.Runtime.UiBatchBuilder.Build(m84Inst.Root, m84Inst.ViewportTransform, Atlantis.Ui.Core.Runtime.NullUiTextureResolver.Instance, m84Frame);
            long beforeM84 = GC.GetAllocatedBytesForCurrentThread();
            for (int rep = 0; rep < 1000; ++rep)
                Atlantis.Ui.Core.Runtime.UiBatchBuilder.Build(m84Inst.Root, m84Inst.ViewportTransform, Atlantis.Ui.Core.Runtime.NullUiTextureResolver.Instance, m84Frame);
            long m84Alloc = GC.GetAllocatedBytesForCurrentThread() - beforeM84;
            Assert(m84Alloc == 0, $"Spec 0260 M8.4: 1000 forced batch rebuilds on item_detail_modal_m84.ui.json allocated {m84Alloc} B (expected 0 B).");
        }

        // 9. Spec 0262 (UI-M8.5): steady-state 0 B/frame AdvanceAnimations + BuildBatches on multi-keyframe looping timeline.
        string m85Dir = Path.Combine(repo, "tests", "csharp", "Atlantis.Ui.Tests", "Fixtures", "m85_transitions");
        if (Directory.Exists(m85Dir))
        {
            var (m85Cat, _) = Atlantis.Ui.Core.Bindings.UiProjectCatalog.LoadFromDirectory(m85Dir);
            var m85Doc = Atlantis.Ui.Core.UiDocumentCodec.Parse(File.ReadAllText(Path.Combine(m85Dir, "transitions_timeline_m85.ui.json"))).Document!;
            using var m85Inst = new Atlantis.Ui.Core.Runtime.UiInstance(m85Doc, catalog: m85Cat);
            m85Inst.AttachViewport(1280, 720);
            m85Inst.UpdateLayout();
            Assert(m85Inst.PlayAnimation("pulseLoop"), "Spec 0262 M8.5: pulseLoop must start");
            var m85Frame = new Atlantis.Ui.Core.Runtime.UiBatchFrame();
            for (int w = 0; w < 120; ++w)
            {
                m85Inst.AdvanceAnimations(1f / 60f);
                Atlantis.Ui.Core.Runtime.UiBatchBuilder.Build(m85Inst.Root, m85Inst.ViewportTransform, Atlantis.Ui.Core.Runtime.NullUiTextureResolver.Instance, m85Frame);
            }
            long beforeM85 = GC.GetAllocatedBytesForCurrentThread();
            for (int rep = 0; rep < 600; ++rep)
            {
                m85Inst.AdvanceAnimations(1f / 60f);
                Atlantis.Ui.Core.Runtime.UiBatchBuilder.Build(m85Inst.Root, m85Inst.ViewportTransform, Atlantis.Ui.Core.Runtime.NullUiTextureResolver.Instance, m85Frame);
            }
            long m85Alloc = GC.GetAllocatedBytesForCurrentThread() - beforeM85;
            Assert(m85Alloc == 0, $"Spec 0262 M8.5: 600 frames of multi-keyframe AdvanceAnimations + BuildBatches allocated {m85Alloc} B (expected 0 B).");
        }

        // Spec 0264 (UI-M8.6): steady-state drag movement + gamepad focus + UiInputAdapter.Capture + BuildBatches allocates 0 B across 600 frames!
        string m86Dir = Path.Combine(repo, "tests", "csharp", "Atlantis.Ui.Tests", "Fixtures", "m86_complex_input");
        if (Directory.Exists(m86Dir))
        {
            var (m86Cat, _) = Atlantis.Ui.Core.Bindings.UiProjectCatalog.LoadFromDirectory(m86Dir);
            var m86Doc = Atlantis.Ui.Core.UiDocumentCodec.Parse(File.ReadAllText(Path.Combine(m86Dir, "complex_input_m86.ui.json"))).Document!;
            var m86Data = new Atlantis.Ui.Core.Bindings.UiDataContext();
            var m86Items = new List<Atlantis.Ui.Core.Bindings.UiCollectionItem>(200);
            for (int i = 0; i < 200; ++i) m86Items.Add(new($"inv_{i:D4}", $"Sword #{i}"));
            m86Data.SetItems("inventory.items", m86Items);
            using var m86Inst = new Atlantis.Ui.Core.Runtime.UiInstance(m86Doc, catalog: m86Cat, data: m86Data);
            m86Inst.AttachViewport(1280, 720);
            m86Inst.UpdateLayout();
            var m86Cell = m86Inst.GetVirtualCollection("bagGrid")!.FindVisibleItemByKey("inv_0000")!;
            var m86Slot = m86Inst.FindNode("equipWeaponSlot")!;
            float bx = m86Cell.ScreenRect.X + 20f, by = m86Cell.ScreenRect.Y + 20f;
            float sx = m86Slot.ScreenRect.X + 40f, sy = m86Slot.ScreenRect.Y + 30f;
            m86Inst.ProcessInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(bx, by, true, true), 1);
            m86Inst.ProcessInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(sx, sy, true, true), 2);
            Assert(m86Inst.DragState.IsActive, "Spec 0264 M8.6: drag must be active for zero-alloc loop");
            var m86Adapter = new UiInputAdapter();
            var m86InputState = new ZeroAllocInputStateStub();
            var m86Gp = new Atlantis.Ui.Core.Runtime.UiGamepadState(DeviceName: "ZeroAlloc-Pad");
            for (int w = 0; w < 60; ++w)
            {
                _ = m86Adapter.Capture(m86InputState, gamepad: m86Gp, deltaTimeSeconds: 1f / 60f);
                m86Inst.ProcessInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(sx + (w & 1), sy, true, true), (ulong)(10 + w));
                m86Inst.BuildBatches();
            }
            long beforeM86 = GC.GetAllocatedBytesForCurrentThread();
            for (int rep = 0; rep < 600; ++rep)
            {
                _ = m86Adapter.Capture(m86InputState, gamepad: m86Gp, deltaTimeSeconds: 1f / 60f);
                m86Inst.ProcessInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(sx + (rep & 1), sy, true, true), (ulong)(100 + rep));
                m86Inst.BuildBatches();
            }
            long m86Alloc = GC.GetAllocatedBytesForCurrentThread() - beforeM86;
            Assert(m86Alloc == 0, $"Spec 0264 M8.6: 600 frames of steady-state drag + UiInputAdapter + BuildBatches allocated {m86Alloc} B (expected 0 B).");
        }

        // 10. Spec 0267 (UI-M9): Official RPG Inventory & Equipment project — 0/1/1000 datasets, source vs cooked/ui_package parity replay, 0 B/frame, 200-reload X-2.
        TestRpgInventoryM9RuntimeAndPackage(repo);

        // 11. Spec 0275 (P1-11): All 3 official standalone packages (RuinsAdventure, TimedRacing, RpgInventory) build-package + offline source-vs-package parity.
        TestThreeStandaloneUiPackages(repo);

        Console.WriteLine("Atlantis.Engine.Tests [ui-m7-runtime]: PASS");
    }

    // Verifies build-package manifest, zero authoring/CLI/MCP binaries, 0 MissingGlyph, and offline source-vs-package replay parity for all 3 samples (Spec 0275 R5).
    private static void TestThreeStandaloneUiPackages(string repo)
    {
        string? uiCliDll = FindUiCliDll(repo);
        Assert(uiCliDll is not null, "Spec 0275 P1-11: Atlantis.Ui.Cli.dll not found.");
        string tmpRoot = Path.Combine(Path.GetTempPath(), $"atlantis_ui_3pkg_{Environment.ProcessId}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpRoot);
        try
        {
            var specs = new (string Name, string ScreenFile)[]
            {
                ("RuinsAdventure", "title_menu.ui.json"),
                ("TimedRacing", "race_hud.ui.json"),
                ("RpgInventory", "inventory_screen.ui.json"),
            };

            foreach (var (name, screenFile) in specs)
            {
                string srcUiDir = Path.Combine(repo, "examples", "csharp", name, "assets", "ui");
                string pkgDir = Path.Combine(tmpRoot, name);
                Assert(Directory.Exists(srcUiDir), $"P1-11: missing source UI dir {srcUiDir}");

                var psi = new ProcessStartInfo("dotnet")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add(uiCliDll!);
                psi.ArgumentList.Add("build-package");
                psi.ArgumentList.Add("--ui-dir");
                psi.ArgumentList.Add(srcUiDir);
                psi.ArgumentList.Add("--out");
                psi.ArgumentList.Add(pkgDir);
                using var proc = Process.Start(psi)!;
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                Assert(proc.WaitForExit(30000) && proc.ExitCode == 0, $"P1-11 build-package failed for {name}: {stdout} {stderr}");

                string manifestPath = Path.Combine(pkgDir, "ui_package_manifest.json");
                Assert(File.Exists(manifestPath), $"P1-11: missing manifest in {name} package.");
                using (JsonDocument mDoc = JsonDocument.Parse(File.ReadAllText(manifestPath)))
                {
                    Assert(mDoc.RootElement.GetProperty("schema").GetString() == "atlantis.ui_package/1", $"P1-11: bad manifest schema in {name}.");
                    Assert(mDoc.RootElement.GetProperty("files").GetArrayLength() > 0, $"P1-11: empty manifest file list in {name}.");
                }

                // Standalone runtime package must never ship Authoring/CLI/MCP/Editor binaries or source files.
                foreach (string f in Directory.GetFiles(pkgDir, "*", SearchOption.AllDirectories))
                {
                    string ext = Path.GetExtension(f);
                    string fn = Path.GetFileName(f);
                    Assert(!ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
                           !ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
                           !ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase) &&
                           !ext.Equals(".cs", StringComparison.OrdinalIgnoreCase) &&
                           !fn.Contains("Authoring", StringComparison.OrdinalIgnoreCase) &&
                           !fn.Contains("Mcp", StringComparison.OrdinalIgnoreCase) &&
                           !fn.Contains("Cli", StringComparison.OrdinalIgnoreCase) &&
                           !fn.Equals("ui-session.json", StringComparison.OrdinalIgnoreCase),
                        $"P1-11: forbidden authoring/tool file found in standalone {name} package: {f}");
                }

                // Verify offline standalone load + source-vs-package batch & glyph parity.
                string srcSig = EvaluateOfflineSampleParitySignature(srcUiDir, name, screenFile);
                string pkgSig = EvaluateOfflineSampleParitySignature(pkgDir, name, screenFile);
                Assert(string.Equals(srcSig, pkgSig, StringComparison.Ordinal),
                    $"P1-11 offline parity mismatch for {name}:\n  source:  {srcSig}\n  package: {pkgSig}");
            }
            Console.WriteLine("Atlantis.Engine.Tests [ui-three-packages]: PASS (RuinsAdventure, TimedRacing, RpgInventory standalone packages + offline parity)");
        }
        finally
        {
            try { Directory.Delete(tmpRoot, recursive: true); } catch { }
        }
    }

    private static string EvaluateOfflineSampleParitySignature(string uiDir, string sampleName, string screenFile)
    {
        var (cat, catDiags) = Atlantis.Ui.Core.Bindings.UiProjectCatalog.LoadFromDirectory(uiDir);
        Assert(cat is not null && !catDiags.Any(static d => d.Severity == Atlantis.Ui.Core.UiDiagnosticSeverity.Error),
            $"P1-11: failed to load standalone catalog from {uiDir}.");
        var doc = Atlantis.Ui.Core.UiDocumentCodec.Parse(File.ReadAllText(Path.Combine(uiDir, screenFile))).Document!;
        var data = new Atlantis.Ui.Core.Bindings.UiDataContext();
        if (sampleName == "TimedRacing")
        {
            data.SetInt(data.RegisterPort("race.remainingGates", Atlantis.Ui.Core.UiPropKind.Int), 2);
            data.SetFloat(data.RegisterPort("race.lapSeconds", Atlantis.Ui.Core.UiPropKind.Double), 31.4);
            data.SetFloat(data.RegisterPort("race.progress", Atlantis.Ui.Core.UiPropKind.Double), 0.5);
        }
        var sb = new StringBuilder();
        foreach (string loc in new[] { "en", "zh-CN" })
        {
            using var ui = new Atlantis.Ui.Core.Runtime.UiInstance(doc, cat!.Fonts, catalog: cat, data: data, locale: loc);
            ui.AttachViewport(1280f, 720f, Atlantis.Ui.Core.Layout.SafeAreaInsets.Zero);
            if (sampleName == "RuinsAdventure") ui.SetControllerPage("saveState", loc == "en" ? "hasSave" : "noSave");
            ui.SyncBindings();
            ui.UpdateLayout();
            var frame = ui.BuildBatches();
            int missingGlyphs = ui.Diagnostics.Count(static d => d.Code == Atlantis.Ui.Core.UiErrorCode.MissingGlyph);
            Assert(missingGlyphs == 0, $"P1-11: {sampleName} ({loc}) in {uiDir} reported {missingGlyphs} MissingGlyph diagnostics.");
            Assert(frame.VertexCount > 0 && frame.BatchCount > 0, $"P1-11: {sampleName} ({loc}) produced empty batches.");
            sb.Append($"{loc}:B={frame.BatchCount},V={frame.VertexCount},I={frame.IndexCount};");
        }
        return sb.ToString();
    }

    private static void TestRpgInventoryM9RuntimeAndPackage(string repo)
    {
        string uiDir = Path.Combine(repo, "examples", "csharp", "RpgInventory", "assets", "ui");
        Assert(Directory.Exists(uiDir), $"Spec 0267 M9: missing {uiDir}");

        // Deterministic 0 / 1 / 1,000 dataset verification & SHA-256 digests.
        var emptyA = RpgInventoryDataset.CreateSnapshot(RpgDatasetPreset.Empty);
        var emptyB = RpgInventoryDataset.CreateSnapshot(RpgDatasetPreset.Empty);
        var singleA = RpgInventoryDataset.CreateSnapshot(RpgDatasetPreset.Single);
        var fullA = RpgInventoryDataset.CreateSnapshot(RpgDatasetPreset.Full1000);
        var fullB = RpgInventoryDataset.CreateSnapshot(RpgDatasetPreset.Full1000);
        Assert(emptyA.Items.Count == 0 && emptyA.Digest == emptyB.Digest, "M9 Empty dataset must be deterministic with 0 items.");
        Assert(singleA.Items.Count == 1 && !string.IsNullOrEmpty(singleA.Digest), "M9 Single dataset must have 1 item.");
        Assert(fullA.Items.Count == 1000 && fullA.Digest == fullB.Digest, "M9 Full1000 dataset must be deterministic with 1,000 items.");
        Assert(fullA.Items[1].Name == fullA.Items[2].Name && fullA.Items[1].Id != fullA.Items[2].Id, "M9 must include duplicate-name distinct-ID items.");
        Assert(fullA.Items[3].Disabled, "M9 must include a disabled item (rpg_0003).");
        Assert(fullA.Items[4].Name.Length > 40, "M9 must include an ultra-long bilingual item name (rpg_0004).");

        // Build standalone cooked/ui_package via Atlantis.Ui.Cli without referencing Atlantis.Ui.Authoring from Atlantis.Engine.Tests (ADR 0278).
        string? uiCliDll = FindUiCliDll(repo);
        Assert(uiCliDll is not null, "Spec 0267 M9-5: Atlantis.Ui.Cli.dll not found for build-package.");
        string pkgDir = Path.Combine(Path.GetTempPath(), $"atlantis_m9_pkg_{Environment.ProcessId}_{Guid.NewGuid():N}");
        try
        {
            var psi = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add(uiCliDll!);
            psi.ArgumentList.Add("build-package");
            psi.ArgumentList.Add("--ui-dir");
            psi.ArgumentList.Add(uiDir);
            psi.ArgumentList.Add("--out");
            psi.ArgumentList.Add(pkgDir);
            using var proc = Process.Start(psi)!;
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            Assert(proc.WaitForExit(30000) && proc.ExitCode == 0, $"M9 build-package failed (exit={proc.ExitCode}): {stdout} {stderr}");
            Assert(File.Exists(Path.Combine(pkgDir, "ui_package_manifest.json")), "M9 cooked/ui_package must emit ui_package_manifest.json.");

            // Run identical multi-device M9-4 gameplay replay against source assets/ui and standalone cooked/ui_package.
            var srcTrace = RunRpgInventoryGameplayReplay(uiDir, expectPackaged: false);
            var pkgTrace = RunRpgInventoryGameplayReplay(pkgDir, expectPackaged: true);
            Assert(srcTrace == pkgTrace, $"Spec 0267 M9-5 parity mismatch:\n  source:  {srcTrace}\n  package: {pkgTrace}");

            // Spec 0272 (P1-05): Separated raw multi-run allocation profiles on 1,000-item templated packaged UI + 200-reload X-2 leak check.
            var view = new CountingMockUiView();
            var ctx = new RpgHeadlessContext(view);
            var steadyMod = new RpgInventoryModule(pkgDir, RpgDatasetPreset.Full1000, recordActionHistory: false);
            steadyMod.OnStart(ctx);
            Assert(steadyMod.LoadedFromPackage && view.LiveTextures == 1, $"M9 packaged startup expected 1 live atlas texture (got {view.LiveTextures}).");
            Assert(steadyMod.ActiveUiInstance!.FocusedNodeId is not null, "P1-06: cold-start RpgInventoryModule must initialize default focus.");
            var steadyGrid = steadyMod.ActiveUiInstance.GetVirtualCollection("InventoryGrid")!;
            int poolCap = steadyGrid.PoolCapacity;
            Assert(steadyGrid.UsesComponentTemplate && steadyGrid.ItemTemplateSpecifier == "ItemSlot@1.0.0", "P1-03: packaged InventoryGrid must use ItemSlot@1.0.0.");
            Assert(poolCap > 0 && poolCap < 40, $"M9 1,000-item Grid pool must stay O(visible) < 40 (got {poolCap}).");

            // 1. Idle steady-state: 3 raw runs x 600 frames (assert median == 0 B while reporting all 3 raw runs to avoid .NET Tier-1 promotion flakes).
            for (int w = 0; w < 200; ++w)
            {
                steadyMod.OnFixedTick(ctx, 1f / 60f);
                steadyMod.OnUpdate(ctx, 1f / 60f);
            }
            Assert(steadyMod.ActiveUiInstance.LastInputSourceKind == Atlantis.Ui.Core.Runtime.UiInputSourceKind.NativeHost,
                "P1-06: OnFixedTick via UiInputAdapter.Capture must tag NativeHost.");
            long[] idleRuns = new long[3];
            for (int run = 0; run < 3; ++run)
            {
                long b0 = GC.GetAllocatedBytesForCurrentThread();
                for (int f = 0; f < 600; ++f)
                {
                    steadyMod.OnFixedTick(ctx, 1f / 60f);
                    steadyMod.OnUpdate(ctx, 1f / 60f);
                }
                idleRuns[run] = GC.GetAllocatedBytesForCurrentThread() - b0;
            }
            long[] idleSorted = (long[])idleRuns.Clone();
            Array.Sort(idleSorted);
            Assert(idleSorted[1] == 0, $"Spec 0272 P1-05: idle steady-state median allocated {idleSorted[1]} B (raw=[{idleRuns[0]},{idleRuns[1]},{idleRuns[2]}] B, expected 0 B).");

            // 2. Dynamic alternating scroll (+-3 rows, 1,000 frames after 200 warmup).
            const float scrollStep = 3f * 80f;
            for (int w = 0; w < 200; ++w)
            {
                steadyGrid.SetScrollOffset((w & 1) == 0 ? scrollStep : 0f);
                steadyMod.OnFixedTick(ctx, 1f / 60f);
                steadyMod.OnUpdate(ctx, 1f / 60f);
            }
            long beforeScroll = GC.GetAllocatedBytesForCurrentThread();
            for (int f = 0; f < 1000; ++f)
            {
                steadyGrid.SetScrollOffset((f & 1) == 0 ? scrollStep : 0f);
                steadyMod.OnFixedTick(ctx, 1f / 60f);
                steadyMod.OnUpdate(ctx, 1f / 60f);
            }
            long scrollAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeScroll;
            Assert(scrollAlloc < 1024L * 1000L, $"Spec 0272 P1-05: 1,000 alternating scroll frames allocated {scrollAlloc} B ({scrollAlloc / 1000.0:F1} B/frame, budget < 1024 B/frame).");

            // 3. Dynamic drag-hover loop (300 frames after 60 warmup).
            steadyGrid.SetScrollOffset(0f);
            steadyMod.OnUpdate(ctx, 1f / 60f);
            var dragCell = steadyGrid.FindVisibleItemByKey("rpg_0004")!;
            float dcx = dragCell.ScreenRect.X + 20f, dcy = dragCell.ScreenRect.Y + 20f;
            steadyMod.ActiveUiInstance.ProcessInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(dcx, dcy, true, true), 10000);
            steadyMod.ActiveUiInstance.ProcessInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(dcx + 30f, dcy, true, true), 10001);
            for (int w = 0; w < 60; ++w)
            {
                steadyMod.ActiveUiInstance.ProcessInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(dcx + 40f + (w & 1) * 4f, dcy, true, true), (ulong)(10100 + w));
                steadyMod.OnUpdate(ctx, 1f / 60f);
            }
            long beforeDrag = GC.GetAllocatedBytesForCurrentThread();
            for (int f = 0; f < 300; ++f)
            {
                steadyMod.ActiveUiInstance.ProcessInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(dcx + 40f + (f & 1) * 4f, dcy, true, true), (ulong)(10200 + f));
                steadyMod.OnUpdate(ctx, 1f / 60f);
            }
            long dragAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeDrag;
            steadyMod.ActiveUiInstance.CancelActiveDrag();
            Assert(dragAlloc < 256L * 300L, $"Spec 0272 P1-05: 300 drag frames allocated {dragAlloc} B ({dragAlloc / 300.0:F1} B/frame).");

            // 4. Dynamic modal animation loop (120 frames after 30 warmup).
            steadyMod.ActiveUiInstance.OpenOverlay("ConfirmDialog");
            for (int w = 0; w < 30; ++w)
            {
                steadyMod.ActiveUiInstance.SampleAnimation("modalPop", (w % 15) * (1f / 60f));
                steadyMod.OnUpdate(ctx, 1f / 60f);
            }
            long beforeAnim = GC.GetAllocatedBytesForCurrentThread();
            for (int f = 0; f < 120; ++f)
            {
                steadyMod.ActiveUiInstance.SampleAnimation("modalPop", (f % 15) * (1f / 60f));
                steadyMod.OnUpdate(ctx, 1f / 60f);
            }
            long animAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeAnim;
            steadyMod.ActiveUiInstance.CloseOverlay("ConfirmDialog", cancelled: true);
            Assert(animAlloc < 256L * 120L, $"Spec 0272 P1-05: 120 animation frames allocated {animAlloc} B ({animAlloc / 120.0:F1} B/frame).");

            // 5. Data refresh profile (60 frames alternating category All <-> Weapon after 10 warmup).
            for (int w = 0; w < 10; ++w)
            {
                steadyMod.State.SetCategory((w & 1) == 0 ? RpgItemCategory.Weapon : RpgItemCategory.All);
                steadyMod.OnFixedTick(ctx, 1f / 60f);
                steadyMod.OnUpdate(ctx, 1f / 60f);
            }
            long beforeRefresh = GC.GetAllocatedBytesForCurrentThread();
            for (int f = 0; f < 60; ++f)
            {
                steadyMod.State.SetCategory((f & 1) == 0 ? RpgItemCategory.Weapon : RpgItemCategory.All);
                steadyMod.OnFixedTick(ctx, 1f / 60f);
                steadyMod.OnUpdate(ctx, 1f / 60f);
            }
            long refreshAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeRefresh;

            for (int r = 0; r < 200; ++r)
            {
                steadyMod.ReloadUi(ctx);
                Assert(view.LiveTextures == 1, $"Spec 0267 X-2: reload #{r + 1} expected 1 live texture (got {view.LiveTextures}).");
            }
            Assert(steadyMod.UiReloadCount == 200, "M9 reload counter must reach 200.");
            steadyMod.OnShutdown(ctx);
            Assert(view.LiveTextures == 0, $"Spec 0267 X-2: shutdown leaked {view.LiveTextures} GPU textures.");

            Console.WriteLine($"Atlantis.Engine.Tests [ui-m9-rpg-inventory]: PASS (empty={emptyA.Digest} single={singleA.Digest} full1000={fullA.Digest} poolCap={poolCap} idleRuns=[{idleRuns[0]},{idleRuns[1]},{idleRuns[2]}]B scroll1000={scrollAlloc}B({scrollAlloc / 1000.0:F1}B/f) drag300={dragAlloc}B anim120={animAlloc}B refresh60={refreshAlloc}B reloads=200)");
        }
        finally
        {
            try { if (Directory.Exists(pkgDir)) Directory.Delete(pkgDir, recursive: true); } catch { }
        }
    }

    private static string RunRpgInventoryGameplayReplay(string uiDir, bool expectPackaged)
    {
        var view = new CountingMockUiView();
        var ctx = new RpgHeadlessContext(view);
        var mod = new RpgInventoryModule(uiDir, RpgDatasetPreset.Empty, recordActionHistory: true);
        mod.OnStart(ctx);
        try
        {
            Assert(mod.LoadedFromPackage == expectPackaged, $"Expected LoadedFromPackage={expectPackaged}, got {mod.LoadedFromPackage}");
            var ui = mod.ActiveUiInstance!;
            Assert(mod.State.AllItems.Count == 0 && ui.GetVirtualCollection("InventoryGrid")!.ItemCount == 0, "Empty state must render 0 bag items.");

            // Switch live 0 -> 1 -> 1,000 items without recreating UI document; verify P0-06 empty-category refusal on Single preset.
            mod.SwitchDatasetPreset(RpgDatasetPreset.Single);
            Assert(mod.State.AllItems.Count == 1 && ui.GetVirtualCollection("InventoryGrid")!.ItemCount == 1, "Single state must render 1 bag item.");
            mod.State.SetCategory(RpgItemCategory.Armor);
            Assert(mod.State.SelectedItemId is null && !mod.State.ActivateSelectedItem(out _) && mod.State.EquipMutationCount == 0,
                "P0-06: switching Single weapon to empty Armor category must clear selection and refuse equip.");

            mod.SwitchDatasetPreset(RpgDatasetPreset.Full1000);
            Assert(mod.State.AllItems.Count == 1000 && ui.GetVirtualCollection("InventoryGrid")!.ItemCount == 1000, "Full1000 state must render 1,000 bag items.");
            int poolCap = ui.GetVirtualCollection("InventoryGrid")!.PoolCapacity;
            Assert(poolCap < 40, $"1,000-item grid pool must stay O(visible) (got {poolCap}).");

            // P0-06: hidden consumable refusal when switching Consumable -> Weapon.
            Assert(mod.State.SelectItem("rpg_0005") && mod.State.SelectedItemId == "rpg_0005", "Select consumable rpg_0005 in All.");
            mod.State.SetCategory(RpgItemCategory.Weapon);
            Assert(mod.State.SelectedItemId != "rpg_0005" && !mod.State.SelectItem("rpg_0005") && mod.State.ConsumeMutationCount == 0,
                "P0-06: switching away from consumable must reconcile selection and refuse hidden consumable.");
            mod.State.SetCategory(RpgItemCategory.All);
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(-1f, -1f, false, true));

            // P0-05: 800x600 narrow behind-panel drag counterexample (260,380) -> (600,365) must emit 0 drops/equips on source & package!
            view.ViewportWidth = 800u;
            view.ViewportHeight = 600u;
            ui.AttachViewport(800f, 600f);
            ui.UpdateLayout();
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(260f, 380f, true, true));
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(600f, 365f, true, true));
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(600f, 365f, false, true));
            Assert(mod.State.EquipMutationCount == 0 && mod.State.GetEquippedItemId(RpgEquipSlot.Accessory) is null,
                "P0-05: 800x600 drag from (260,380) to ItemDetailPanel (600,365) must trigger 0 equip mutations.");
            view.ViewportWidth = 1280u;
            view.ViewportHeight = 720u;
            ui.AttachViewport(1280f, 720f);
            ui.UpdateLayout();

            // P0-06 & P0-07: modal survival across breakpoint + stale ConfirmDialog invalidation when equipped slot mutates.
            Assert(mod.State.RequestEquip("rpg_0004", RpgEquipSlot.Weapon, out bool reqConf) && reqConf, "Open replacement confirm for weapon.");
            ui.OpenOverlay("ConfirmDialog");
            ui.SetControllerPage("category", "weapon");
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(-1f, -1f, false, true));
            ui.AttachViewport(800f, 600f);
            Assert(ui.IsOverlayOpen("ConfirmDialog") && ui.Controllers.GetPage("category") == "weapon",
                "P0-07: ConfirmDialog and category controller page must survive narrow breakpoint crossing.");
            ui.AttachViewport(1280f, 720f);
            Assert(mod.State.ReplaceItemKeyLive("rpg_0000", new RpgItemRecord("rpg_0000_rev", "Traveler's Blade", RpgItemCategory.Weapon, RpgItemRarity.Common, 12, 1, 1, false, "Reforged")),
                "ReplaceItemKeyLive on equipped starter weapon must succeed.");
            Assert(mod.State.GetEquippedItemId(RpgEquipSlot.Weapon) is null && mod.State.PendingReplace is null && !mod.State.ConfirmPendingReplace() && mod.State.EquipMutationCount == 0,
                "P0-06: ReplaceItemKeyLive on equipped item must clear slot and invalidate pending confirmation with 0 mutations.");
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(-1f, -1f, false, true));
            Assert(!ui.IsOverlayOpen("ConfirmDialog"), "P0-06: ConfirmDialog must close automatically when PendingReplace clears.");
            // Reset Full1000 cleanly for the main 3-device parity replay sequence.
            mod.SwitchDatasetPreset(RpgDatasetPreset.Full1000);
            ui.SetControllerPage("category", "all");

            // Disabled item cannot be equipped.
            Assert(!mod.State.RequestEquip("rpg_0003", RpgEquipSlot.Weapon, out _) && mod.State.EquipMutationCount == 0, "Disabled item rpg_0003 must reject equip.");

            // Click Weapons category tab via MouseKeyboard.
            var tabWeapon = ui.FindNode("tabWeapon")!;
            float twx = tabWeapon.ScreenRect.X + 20f, twy = tabWeapon.ScreenRect.Y + 14f;
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(twx, twy, true, true));
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(twx, twy, false, true));
            Assert(mod.State.ActiveCategory == RpgItemCategory.Weapon, "tabWeapon click must filter Weapons.");

            // Select ultra-long item rpg_0004 -> tooltip visible, then drag to occupied Weapon slot -> ConfirmDialog opens -> Cancel restores focus with 0 equips.
            var grid = ui.GetVirtualCollection("InventoryGrid")!;
            var cell4 = grid.FindVisibleItemByKey("rpg_0004")!;
            float c4x = cell4.ScreenRect.X + 20f, c4y = cell4.ScreenRect.Y + 20f;
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(c4x, c4y, true, true));
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(c4x, c4y, false, true));
            Assert(mod.State.SelectedItemId == "rpg_0004" && ui.IsOverlayOpen("ItemTooltip"), "Selecting rpg_0004 must update detail & tooltip.");

            var weaponFrame = ui.FindNode("equipWeaponSlot/frame")!;
            float wfx = weaponFrame.ScreenRect.X + 40f, wfy = weaponFrame.ScreenRect.Y + 28f;
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(c4x, c4y, true, true));
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(wfx, wfy, true, true));
            Assert(ui.DragState.IsActive && ui.DragState.ItemKey == "rpg_0004", "Mouse drag of rpg_0004 must activate.");
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(wfx, wfy, false, true));
            Assert(ui.IsOverlayOpen("ConfirmDialog") && mod.State.PendingReplace is { ItemId: "rpg_0004" }, "Dropping over occupied Weapon slot must open ConfirmDialog.");

            var cancelBtn = ui.FindNode("confirmCancelBtn")!;
            float cbx = cancelBtn.ScreenRect.X + 24f, cby = cancelBtn.ScreenRect.Y + 14f;
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(cbx, cby, true, true));
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(cbx, cby, false, true));
            Assert(!ui.IsOverlayOpen("ConfirmDialog") && mod.State.EquipMutationCount == 0 && mod.State.GetEquippedItemId(RpgEquipSlot.Weapon) == "rpg_0000",
                "Cancel ConfirmDialog must leave starter weapon equipped with 0 mutations.");

            // Drag rpg_0004 again and Accept Replace -> 1 equip mutation.
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(c4x, c4y, true, true));
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(wfx, wfy, true, true));
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(wfx, wfy, false, true));
            Assert(ui.IsOverlayOpen("ConfirmDialog"), "Second weapon drop must open ConfirmDialog.");
            var acceptBtn = ui.FindNode("confirmOkBtn")!;
            float abx = acceptBtn.ScreenRect.X + 24f, aby = acceptBtn.ScreenRect.Y + 14f;
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(abx, aby, true, true));
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(abx, aby, false, true));
            Assert(!ui.IsOverlayOpen("ConfirmDialog") && mod.State.EquipMutationCount == 1 && mod.State.GetEquippedItemId(RpgEquipSlot.Weapon) == "rpg_0004",
                "ConfirmDialog accept must equip rpg_0004.");

            // Anti-mis-equip 1: remove rpg_0001 live mid-drag -> drag cancels cleanly with 0 mis-equips.
            var cell1 = grid.FindVisibleItemByKey("rpg_0001")!;
            float c1x = cell1.ScreenRect.X + 20f, c1y = cell1.ScreenRect.Y + 20f;
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(c1x, c1y, true, true));
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(wfx, wfy, true, true));
            Assert(ui.DragState.IsActive && ui.DragState.ItemKey == "rpg_0001", "Drag of rpg_0001 must start.");
            Assert(mod.State.RemoveItemLive("rpg_0001"), "RemoveItemLive(rpg_0001) must succeed.");
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(wfx, wfy, false, true));
            Assert(mod.State.EquipMutationCount == 1 && mod.State.GetEquippedItemId(RpgEquipSlot.Weapon) == "rpg_0004",
                "Mid-drag item removal must never mis-equip.");

            // Anti-mis-equip 2: swap business key of rpg_0002 mid-drag -> 0 mis-equips.
            var cell2 = grid.FindVisibleItemByKey("rpg_0002")!;
            float c2x = cell2.ScreenRect.X + 20f, c2y = cell2.ScreenRect.Y + 20f;
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(c2x, c2y, true, true));
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(wfx, wfy, true, true));
            Assert(ui.DragState.IsActive && ui.DragState.ItemKey == "rpg_0002", "Drag of rpg_0002 must start.");
            Assert(mod.State.ReplaceItemKeyLive("rpg_0002", new RpgItemRecord("rpg_swapped", "Swapped Blade", RpgItemCategory.Weapon, RpgItemRarity.Rare, 70, 5, 1, false, "Swapped key")),
                "ReplaceItemKeyLive(rpg_0002) must succeed.");
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(wfx, wfy, false, true));
            Assert(mod.State.EquipMutationCount == 1 && mod.State.GetEquippedItemId(RpgEquipSlot.Weapon) == "rpg_0004",
                "Mid-drag business-key swap must never mis-equip.");

            // Switch back to All via Touch tap, then Touch drag Armor (rpg_0006) onto empty Armor slot (immediate equip, no modal).
            var tabAll = ui.FindNode("tabAll")!;
            float tax = tabAll.ScreenRect.X + 20f, tay = tabAll.ScreenRect.Y + 14f;
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new Atlantis.Ui.Core.Runtime.UiTouchSample(1, Atlantis.Ui.Core.Runtime.UiTouchPhase.Began, tax, tay) }));
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new Atlantis.Ui.Core.Runtime.UiTouchSample(1, Atlantis.Ui.Core.Runtime.UiTouchPhase.Ended, tax, tay) }));
            Assert(mod.State.ActiveCategory == RpgItemCategory.All && ui.ActiveInputDevice == Atlantis.Ui.Core.Runtime.UiInputDeviceKind.Touch,
                "Touch tap on tabAll must switch category and ActiveInputDevice=Touch.");

            var cell6 = grid.FindVisibleItemByKey("rpg_0006")!;
            var armorFrame = ui.FindNode("equipArmorSlot/frame")!;
            float c6x = cell6.ScreenRect.X + 20f, c6y = cell6.ScreenRect.Y + 20f;
            float afx = armorFrame.ScreenRect.X + 40f, afy = armorFrame.ScreenRect.Y + 28f;
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new Atlantis.Ui.Core.Runtime.UiTouchSample(2, Atlantis.Ui.Core.Runtime.UiTouchPhase.Began, c6x, c6y) }));
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new Atlantis.Ui.Core.Runtime.UiTouchSample(2, Atlantis.Ui.Core.Runtime.UiTouchPhase.Moved, c6x + 36f, c6y) }));
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new Atlantis.Ui.Core.Runtime.UiTouchSample(2, Atlantis.Ui.Core.Runtime.UiTouchPhase.Moved, afx, afy) }));
            Assert(ui.DragState.IsActive && ui.DragState.ItemKey == "rpg_0006", "Touch horizontal drag of rpg_0006 must enter drag mode.");
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(-1f, -1f, false, true, Touches: new[] { new Atlantis.Ui.Core.Runtime.UiTouchSample(2, Atlantis.Ui.Core.Runtime.UiTouchPhase.Ended, afx, afy) }));
            Assert(mod.State.EquipMutationCount == 2 && mod.State.GetEquippedItemId(RpgEquipSlot.Armor) == "rpg_0006",
                "Touch drop of rpg_0006 on empty Armor slot must equip immediately.");

            // Gamepad navigation + North pick-and-South drop Accessory (rpg_0007) onto empty Accessory slot.
            Assert(grid.FocusKey("rpg_0007"), "Gamepad test must focus rpg_0007 in InventoryGrid.");
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(-1f, -1f, false, true, Gamepad: new Atlantis.Ui.Core.Runtime.UiGamepadState(NorthPressed: true, DeviceName: "M9-Xbox-Pad")));
            Assert(ui.ActiveInputDevice == Atlantis.Ui.Core.Runtime.UiInputDeviceKind.Gamepad && ui.DragState.IsActive && ui.DragState.ItemKey == "rpg_0007",
                "Gamepad North must pick up rpg_0007.");
            for (int step = 0; step < 5 && ui.FocusedNodeId != "equipWeaponSlot/frame"; ++step)
                mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(-1f, -1f, false, true, Gamepad: new Atlantis.Ui.Core.Runtime.UiGamepadState(DpadRight: true, DeviceName: "M9-Xbox-Pad")));
            Assert(ui.FocusedNodeId == "equipWeaponSlot/frame", $"Gamepad DpadRight across grid edge must reach equipWeaponSlot/frame (got {ui.FocusedNodeId}).");
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(-1f, -1f, false, true, Gamepad: new Atlantis.Ui.Core.Runtime.UiGamepadState(DpadDown: true, DeviceName: "M9-Xbox-Pad")));
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(-1f, -1f, false, true, Gamepad: new Atlantis.Ui.Core.Runtime.UiGamepadState(DpadDown: true, DeviceName: "M9-Xbox-Pad")));
            Assert(ui.FocusedNodeId == "equipAccessorySlot/frame", $"Gamepad DpadDown x2 must reach equipAccessorySlot/frame (got {ui.FocusedNodeId}).");
            mod.ProcessReplayInput(new Atlantis.Ui.Core.Runtime.UiInputSnapshot(-1f, -1f, false, true, Gamepad: new Atlantis.Ui.Core.Runtime.UiGamepadState(SouthPressed: true, DeviceName: "M9-Xbox-Pad")));
            Assert(mod.State.EquipMutationCount == 3 && mod.State.GetEquippedItemId(RpgEquipSlot.Accessory) == "rpg_0007",
                "Gamepad pick-and-drop must equip rpg_0007 into Accessory slot.");

            return $"eq={mod.State.EquipMutationCount}|w={mod.State.GetEquippedItemId(RpgEquipSlot.Weapon)}|a={mod.State.GetEquippedItemId(RpgEquipSlot.Armor)}|c={mod.State.GetEquippedItemId(RpgEquipSlot.Accessory)}|pool={poolCap}|dev={ui.ActiveInputDevice}|actions={string.Join(",", mod.ActionHistory)}";
        }
        finally
        {
            mod.OnShutdown(ctx);
            Assert(view.LiveTextures == 0, "Replay shutdown must release all GPU UI textures.");
        }
    }

    private static string? FindUiCliDll(string repo)
    {
        string? parent = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName;
        if (parent is not null)
        {
            string sibling = Path.Combine(parent, "Atlantis.Ui.Cli", "Atlantis.Ui.Cli.dll");
            if (File.Exists(sibling)) return sibling;
        }
        string dbg = Path.Combine(repo, "build", "csharp", "Debug", "Atlantis.Ui.Cli", "Atlantis.Ui.Cli.dll");
        if (File.Exists(dbg)) return dbg;
        string rel = Path.Combine(repo, "build", "csharp", "Release", "Atlantis.Ui.Cli", "Atlantis.Ui.Cli.dll");
        return File.Exists(rel) ? rel : null;
    }

    private sealed class RpgHeadlessContext : IGameContext
    {
        private readonly IUiView _ui;
        private readonly ZeroAllocInputStateStub _input = new();
        public RpgHeadlessContext(IUiView ui) => _ui = ui;
        public IWorldView World => null!;
        public IEntityCommands Commands => null!;
        public IAnimationView Animations => null!;
        public IHudView Hud => null!;
        public IUiView Ui => _ui;
        public IAudioView Audio => null!;
        public ISceneManager Scenes => null!;
        public ISaveStore Saves => null!;
        public IInputState Input => _input;
        public IInputActions Actions => null!;
        public ComponentStore Components => null!;
        public ulong TickCount => 0;
        public double ElapsedFixedTime => 0;
        public float InterpolationAlpha => 0;
        public void RequestExit() { }
        public void LogInfo(string message) { }
        public void LogError(string message) { }
    }

    private sealed class ZeroAllocInputStateStub : IInputState
    {
        public bool IsKeyDown(KeyCode key) => false;
        public bool WasKeyPressed(KeyCode key) => false;
        public bool WasKeyReleased(KeyCode key) => false;
        public System.Numerics.Vector2 PointerPosition => System.Numerics.Vector2.Zero;
        public System.Numerics.Vector2 PointerDelta => System.Numerics.Vector2.Zero;
        public System.Numerics.Vector2 WheelDelta => System.Numerics.Vector2.Zero;
        public bool IsPointerDown(PointerButton button) => false;
        public bool IsWindowFocused => true;
        public int TouchCount => 0;
        public ReadOnlySpan<TouchPoint> Touches => ReadOnlySpan<TouchPoint>.Empty;
        public System.Numerics.Vector2 TouchViewportSize => new(1280f, 720f);
    }

    private sealed class CountingMockUiView : IUiView
    {
        private uint _nextId = 1u;
        private readonly HashSet<uint> _live = new();
        public int LiveTextures => _live.Count;
        public uint ViewportWidth { get; set; } = 1280u;
        public uint ViewportHeight { get; set; } = 720u;
        public Atlantis.Ui.Core.Layout.SafeAreaInsets SafeArea => Atlantis.Ui.Core.Layout.SafeAreaInsets.Zero;
        public uint UploadTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool nearestFilter = false)
        {
            Assert(width > 0 && height > 0 && rgbaPixels.Length == (int)(width * height * 4), "Invalid RGBA8 upload dimensions.");
            uint id = _nextId++;
            _live.Add(id);
            return id;
        }
        public bool ReleaseTexture(uint handle) => _live.Remove(handle);
        public void Submit(Atlantis.Ui.Core.Runtime.UiBatchFrame frame) { }
        public void Clear() { }
        public void SetSafeAreaOverride(Atlantis.Ui.Core.Layout.SafeAreaInsets? insets) { }
    }

    private static void TestRenderDiagnosticsHeadless()
    {
        // Spec 0243 R4: EmptyRenderDiagnostics defaults and additive atlantis.game_timing/1 JSON formatting (null GPU fields when invalid).
        IRenderDiagnostics empty = EmptyRenderDiagnostics.Instance;
        Assert(empty.LastFrameStats == RenderFrameStats.Empty, "expected empty render stats");
        Assert(empty.PreferredPresentMode == PresentMode.Fifo, "expected default Fifo present mode");
        empty.SetPresentMode(PresentMode.Immediate);
        Assert(!empty.CaptureFramePng("unused.png", out uint w, out uint h) && w == 0u && h == 0u,
            "EmptyRenderDiagnostics.CaptureFramePng must return false");

        var noGpuSummary = new FrameTimingSummary(10, 10, 1.0, 0.5, 0.2, 20, 5.0, 0)
        {
            PresentMode = "immediate",
            LastMainPassDraws = 42,
            PeakMainPassDraws = 45,
            LastSubmittedDrawItems = 50,
            PeakSubmittedDrawItems = 50,
        };
        using (var doc = JsonDocument.Parse(noGpuSummary.ToJson()))
        {
            var root = doc.RootElement;
            Assert(root.GetProperty("schema").GetString() == FrameTimingSummary.SchemaId, "bad timing schema");
            Assert(root.GetProperty("presentMode").GetString() == "immediate", "bad presentMode");
            Assert(root.GetProperty("gpuFrameMeanMs").ValueKind == JsonValueKind.Null, "expected null gpuFrameMeanMs");
            Assert(root.GetProperty("gpuFrameP50Ms").ValueKind == JsonValueKind.Null, "expected null gpuFrameP50Ms");
            Assert(root.GetProperty("gpuFrameP95Ms").ValueKind == JsonValueKind.Null, "expected null gpuFrameP95Ms");
            Assert(root.GetProperty("lastMainPassDraws").GetUInt32() == 42u, "bad lastMainPassDraws");
            Assert(root.GetProperty("peakMainPassDraws").GetUInt32() == 45u, "bad peakMainPassDraws");
        }

        var withGpuSummary = noGpuSummary with { GpuFrameMeanMs = 1.25, GpuFrameP50Ms = 1.20, GpuFrameP95Ms = 1.80 };
        using (var doc = JsonDocument.Parse(withGpuSummary.ToJson()))
        {
            var root = doc.RootElement;
            Assert(Math.Abs(root.GetProperty("gpuFrameMeanMs").GetDouble() - 1.25) < 1e-3, "bad numeric gpuFrameMeanMs");
            Assert(Math.Abs(root.GetProperty("gpuFrameP95Ms").GetDouble() - 1.80) < 1e-3, "bad numeric gpuFrameP95Ms");
        }
        Console.WriteLine("PASS engine render-diagnostics");
    }

    private static void TestLiveRenderDiagnostics(Dictionary<string, string> opts)
    {
        // Spec 0243 R1-R4: live Vulkan uncapped Immediate mode, GPU+draw telemetry, direct in-process CaptureFramePng, and atlantis.game_timing/1.
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_render_diag_live_{Environment.ProcessId}_{Guid.NewGuid():N}");
        string timingPath = Path.Combine(tmpDir, "timing.json");
        string capBasePath = Path.Combine(tmpDir, "captures", "base.png");
        string capHudPath = Path.Combine(tmpDir, "captures", "hud.png");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var mod = new LiveRenderDiagnosticsModule(capBasePath, capHudPath);
            var liveOpts = BuildLiveOptions(opts, "Atlantis Live Render Diagnostics Test", 40);
            liveOpts.PresentMode = PresentMode.Immediate;
            liveOpts.EnableGpuTiming = true;
            liveOpts.TimingReportPath = timingPath;

            using var err = new StringWriter();
            int rc = GameHost.Run(mod, liveOpts, out FrameTimingSummary timing, err);
            Assert(rc == GameHost.ExitOk, $"live-render-diagnostics failed rc={rc}: {err}");
            Assert(mod.Completed, "LiveRenderDiagnosticsModule did not complete all checks.");
            Assert(timing.LastMainPassDraws > 0u, $"expected LastMainPassDraws > 0, got {timing.LastMainPassDraws}");
            Assert(timing.PeakSubmittedDrawItems >= timing.LastMainPassDraws, "PeakSubmittedDrawItems < LastMainPassDraws");
            Assert(File.Exists(timingPath), "timing.json not written");

            using (var doc = JsonDocument.Parse(File.ReadAllText(timingPath)))
            {
                var root = doc.RootElement;
                Assert(root.GetProperty("schema").GetString() == FrameTimingSummary.SchemaId, "bad timing schema");
                Assert(root.GetProperty("lastMainPassDraws").GetUInt32() > 0u, "missing lastMainPassDraws");
                Assert(root.GetProperty("presentMode").GetString() == "fifo", $"expected final fifo presentMode after switch, got {root.GetProperty("presentMode")}");
                if (mod.ObservedGpuTimingSupported)
                {
                    Assert(root.GetProperty("gpuFrameMeanMs").ValueKind == JsonValueKind.Number, "expected numeric gpuFrameMeanMs");
                    Assert(root.GetProperty("gpuFrameP50Ms").GetDouble() >= 0.0, "negative gpuFrameP50Ms");
                }
            }

            byte[] baseBytes = File.ReadAllBytes(capBasePath);
            byte[] hudBytes = File.ReadAllBytes(capHudPath);
            Assert(baseBytes.Length > 100 && hudBytes.Length > 100, "captured PNGs too small");
            Assert(baseBytes[0] == 0x89 && baseBytes[1] == (byte)'P' && baseBytes[2] == (byte)'N' && baseBytes[3] == (byte)'G', "invalid PNG header");
            Assert(!baseBytes.AsSpan().SequenceEqual(hudBytes), "HUD capture pixels must differ from clean capture");
            Console.WriteLine("PASS engine live-render-diagnostics");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private sealed class LiveRenderDiagnosticsModule : IGameModule
    {
        private readonly string _capBasePath;
        private readonly string _capHudPath;
        private int _updates;
        private bool _capturedBase;
        private bool _capturedHud;
        public bool ObservedGpuTimingSupported { get; private set; }
        public bool Completed { get; private set; }

        public LiveRenderDiagnosticsModule(string capBasePath, string capHudPath)
        {
            _capBasePath = capBasePath;
            _capHudPath = capHudPath;
        }

        public void OnStart(IGameContext context)
        {
            Assert(context.Diagnostics.PreferredPresentMode == PresentMode.Immediate, "expected initial PreferredPresentMode == Immediate");
            Assert(!context.Diagnostics.CaptureFramePng(_capBasePath, out _, out _), "capture before frame 0 must return false");
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime) { }

        public void OnUpdate(IGameContext context, float deltaTime)
        {
            _updates++;
            RenderFrameStats s = context.Diagnostics.LastFrameStats;
            if (s.GpuTimingSupported) ObservedGpuTimingSupported = true;
            if (!_capturedBase && s.FrameIndex >= 3)
            {
                Assert(s.MainPassDraws > 0u && s.SubmittedDrawItems > 0u, $"expected draws > 0, got {s}");
                Assert(s.ViewportWidth > 0u && s.ViewportHeight > 0u, "expected positive viewport size");
                Assert(context.Diagnostics.CaptureFramePng(_capBasePath, out uint w, out uint h), "base CaptureFramePng failed");
                Assert(w == s.ViewportWidth && h == s.ViewportHeight, "base capture size mismatch");
                _capturedBase = true;
                context.Hud.Clear();
                context.Hud.DrawRect(40f, 40f, 300f, 120f, new HudColor(0.95f, 0.25f, 0.15f, 1.0f));
                return;
            }
            if (_capturedBase && !_capturedHud && s.FrameIndex >= 5)
            {
                Assert(s.HudCommandCount >= 1u, $"expected HudCommandCount >= 1, got {s.HudCommandCount}");
                Assert(context.Diagnostics.CaptureFramePng(_capHudPath, out uint w, out uint h), "hud CaptureFramePng failed");
                Assert(w == s.ViewportWidth && h == s.ViewportHeight, "hud capture size mismatch");
                _capturedHud = true;
                context.Hud.Clear();
                context.Diagnostics.SetPresentMode(PresentMode.Fifo);
                return;
            }
            if (_capturedHud && s.FrameIndex >= 8)
            {
                Assert(s.ActivePresentMode == PresentMode.Fifo, $"expected active Fifo after switch, got {s.ActivePresentMode}");
                if (s.GpuTimingSupported)
                {
                    Assert(s.GpuTimingValid && s.GpuFrameMs.HasValue && s.GpuFrameMs.Value >= 0.0f, $"expected valid GPU time, got {s}");
                }
                Completed = true;
                context.RequestExit();
            }
        }

        public void OnShutdown(IGameContext context) { }
    }

    private sealed class DummyNoOpModule : IGameModule
    {
        public void OnStart(IGameContext context) { }
        public void OnFixedTick(IGameContext context, float fixedDeltaTime) { }
        public void OnUpdate(IGameContext context, float deltaTime) { }
        public void OnShutdown(IGameContext context) { }
    }

    private static void TestRenderOptionsHeadless()
    {
        // Specs 0286/0313/0317: GameHostOptions defaults, enum ordinals, and early invalid-config rejection.
        var defaults = new GameHostOptions();
        Assert(defaults.RenderPath == RenderPath.Default, "expected default RenderPath.Default");
        Assert(defaults.DiffuseGiMode == DiffuseGiMode.Legacy, "expected default DiffuseGiMode.Legacy");
        Assert(defaults.SpecularGiMode == SpecularGiMode.Off, "expected default SpecularGiMode.Off");
        Assert((uint)RenderPath.Default == 0u && (uint)RenderPath.Forward == 1u && (uint)RenderPath.Deferred == 2u,
            "RenderPath ordinal mismatch");
        Assert((uint)DiffuseGiMode.Legacy == 0u && (uint)DiffuseGiMode.ProbeWorld == 1u &&
               (uint)DiffuseGiMode.ProbeHybrid == 2u && (uint)DiffuseGiMode.ProbeSurfel == 3u,
            "DiffuseGiMode ordinal mismatch");
        Assert((uint)SpecularGiMode.Off == 0u && (uint)SpecularGiMode.Hybrid == 1u,
            "SpecularGiMode ordinal mismatch");

        var module = new DummyNoOpModule();
        var validScene = AssetGuid.Parse("05a37f62-c177-43db-a171-5a974592ae42");

        void ExpectConfigFailure(RenderPath rp, DiffuseGiMode gi, SpecularGiMode specGi, string expectedSubstring)
        {
            var opts = new GameHostOptions
            {
                CatalogPath = "nonexistent_catalog.txt",
                SceneGuid = validScene,
                RenderPath = rp,
                DiffuseGiMode = gi,
                SpecularGiMode = specGi,
            };
            using var err = new StringWriter();
            int rc = GameHost.Run(module, opts, err);
            Assert(rc == GameHost.ExitInitOrConfigError, $"expected ExitInitOrConfigError for ({rp}, {gi}, {specGi}), got {rc}");
            Assert(err.ToString().Contains(expectedSubstring, StringComparison.Ordinal),
                $"expected '{expectedSubstring}' in error output, got: {err}");
        }

        void ExpectAdmittedConfig(RenderPath rp, DiffuseGiMode gi, SpecularGiMode specGi, GiQualityTier tier)
        {
            var opts = new GameHostOptions
            {
                CatalogPath = "nonexistent_catalog.txt",
                SceneGuid = validScene,
                RenderPath = rp,
                DiffuseGiMode = gi,
                SpecularGiMode = specGi,
                GiQualityTier = tier,
                PlaybackReplayPath = "nonexistent_replay_after_validation.bin",
            };
            using var err = new StringWriter();
            int rc = GameHost.Run(module, opts, err);
            Assert(rc == GameHost.ExitInitOrConfigError,
                $"expected ExitInitOrConfigError for admitted ({rp}, {gi}, {specGi}, {tier}), got {rc}");
            Assert(err.ToString().Contains("Failed to load replay 'nonexistent_replay_after_validation.bin'",
                StringComparison.Ordinal),
                $"expected admitted options ({rp}, {gi}, {specGi}, {tier}) to pass validation and reach replay load, got: {err}");
        }

        ExpectConfigFailure((RenderPath)99u, DiffuseGiMode.Legacy, SpecularGiMode.Off, "Invalid options.RenderPath");
        ExpectConfigFailure(RenderPath.Deferred, (DiffuseGiMode)99u, SpecularGiMode.Off, "Invalid options.DiffuseGiMode");
        ExpectConfigFailure(RenderPath.Deferred, (DiffuseGiMode)4u, SpecularGiMode.Off, "Invalid options.DiffuseGiMode");
        // Spec 0345 R3: ProbeWorld (Low) is admitted on Forward/Default; ProbeHybrid/ProbeSurfel/SpecularHybrid require Deferred.
        ExpectAdmittedConfig(RenderPath.Default, DiffuseGiMode.ProbeWorld, SpecularGiMode.Off, GiQualityTier.Default);
        ExpectAdmittedConfig(RenderPath.Forward, DiffuseGiMode.ProbeWorld, SpecularGiMode.Off, GiQualityTier.Default);
        ExpectConfigFailure(RenderPath.Forward, DiffuseGiMode.ProbeHybrid, SpecularGiMode.Off, "requires RenderPath.Deferred");
        ExpectConfigFailure(RenderPath.Default, DiffuseGiMode.ProbeSurfel, SpecularGiMode.Off, "requires RenderPath.Deferred");
        ExpectConfigFailure(RenderPath.Forward, DiffuseGiMode.ProbeSurfel, SpecularGiMode.Off, "requires RenderPath.Deferred");
        ExpectConfigFailure(RenderPath.Deferred, DiffuseGiMode.Legacy, (SpecularGiMode)2u, "Invalid options.SpecularGiMode");
        ExpectConfigFailure(RenderPath.Deferred, DiffuseGiMode.Legacy, (SpecularGiMode)99u, "Invalid options.SpecularGiMode");
        ExpectConfigFailure(RenderPath.Default, DiffuseGiMode.Legacy, SpecularGiMode.Hybrid, "requires RenderPath.Deferred");
        ExpectConfigFailure(RenderPath.Forward, DiffuseGiMode.Legacy, SpecularGiMode.Hybrid, "requires RenderPath.Deferred");

        // Spec 0338 R5: GiQualityTier defaults, enum ordinals, mutual exclusion, and Deferred gating.
        Assert(defaults.GiQualityTier == GiQualityTier.Default, "expected default GiQualityTier.Default");
        Assert((uint)GiQualityTier.Default == 0u && (uint)GiQualityTier.Off == 1u &&
               (uint)GiQualityTier.Low == 2u && (uint)GiQualityTier.Medium == 3u && (uint)GiQualityTier.High == 4u,
            "GiQualityTier ordinal mismatch");
        Assert(EmptyRenderDiagnostics.Instance.ActiveGiQualityTier == GiQualityTier.Default &&
               !EmptyRenderDiagnostics.Instance.SetGiQualityTier(GiQualityTier.Medium),
            "EmptyRenderDiagnostics GiQualityTier defaults");
        void ExpectTierFailure(RenderPath rp, DiffuseGiMode gi, SpecularGiMode specGi, GiQualityTier tier,
                               string expectedSubstring)
        {
            var opts = new GameHostOptions
            {
                CatalogPath = "nonexistent_catalog.txt",
                SceneGuid = validScene,
                RenderPath = rp,
                DiffuseGiMode = gi,
                SpecularGiMode = specGi,
                GiQualityTier = tier,
            };
            using var err = new StringWriter();
            int rc = GameHost.Run(module, opts, err);
            Assert(rc == GameHost.ExitInitOrConfigError, $"expected ExitInitOrConfigError for tier={tier}, got {rc}");
            Assert(err.ToString().Contains(expectedSubstring, StringComparison.Ordinal),
                $"expected '{expectedSubstring}' in error for tier={tier}, got: {err}");
        }
        ExpectTierFailure(RenderPath.Deferred, DiffuseGiMode.Legacy, SpecularGiMode.Off, (GiQualityTier)5u,
            "Invalid options.GiQualityTier");
        ExpectAdmittedConfig(RenderPath.Default, DiffuseGiMode.Legacy, SpecularGiMode.Off, GiQualityTier.Low);
        ExpectAdmittedConfig(RenderPath.Forward, DiffuseGiMode.Legacy, SpecularGiMode.Off, GiQualityTier.Low);
        ExpectTierFailure(RenderPath.Default, DiffuseGiMode.Legacy, SpecularGiMode.Off, GiQualityTier.Medium,
            "requires RenderPath.Deferred");
        ExpectTierFailure(RenderPath.Forward, DiffuseGiMode.Legacy, SpecularGiMode.Off, GiQualityTier.High,
            "requires RenderPath.Deferred");
        ExpectTierFailure(RenderPath.Deferred, DiffuseGiMode.ProbeWorld, SpecularGiMode.Off, GiQualityTier.Low,
            "cannot be combined");
        ExpectTierFailure(RenderPath.Deferred, DiffuseGiMode.Legacy, SpecularGiMode.Hybrid, GiQualityTier.Medium,
            "cannot be combined");

        // Spec 0340 R3: IWorldView default per-entity emissive override methods (backward compatible with mocks/v1.29).
        {
            IWorldView dummyWorld = new MockEmissiveWorld();
            var e = EntityGuid.Parse("11111111-2222-3333-4444-555555555555");
            dummyWorld.SetEntityEmissive(e, new Vector3(4.0f, 0.5f, 0.2f));
            Assert(dummyWorld.GetEntityEmissive(e) is null, "default IWorldView.GetEntityEmissive must return null");
            dummyWorld.SetEntityEmissive(e, null);
        }

        // Spec 0327 R8: Headless GameHostOptions defaults and early invalid-config rejection.
        Assert(!defaults.Headless && defaults.HeadlessWidth == 0u && defaults.HeadlessHeight == 0u,
            "expected default Headless=false and 0x0 dimensions");
        {
            var opts = new GameHostOptions
            {
                CatalogPath = "nonexistent_catalog.txt",
                SceneGuid = validScene,
                Headless = true,
                ParentWindowHandle = 1234ul,
            };
            using var err = new StringWriter();
            int rc = GameHost.Run(module, opts, err);
            Assert(rc == GameHost.ExitInitOrConfigError && err.ToString().Contains("ParentWindowHandle", StringComparison.Ordinal),
                $"expected ParentWindowHandle headless rejection, got rc={rc} err={err}");
        }
        {
            var opts = new GameHostOptions
            {
                CatalogPath = "nonexistent_catalog.txt",
                SceneGuid = validScene,
                Headless = true,
                HeadlessWidth = 640u,
                HeadlessHeight = 0u,
            };
            using var err = new StringWriter();
            int rc = GameHost.Run(module, opts, err);
            Assert(rc == GameHost.ExitInitOrConfigError && err.ToString().Contains("Headless dimensions", StringComparison.Ordinal),
                $"expected Headless dimensions rejection, got rc={rc} err={err}");
        }

        Console.WriteLine("PASS engine render-options");
    }

    // Spec 0287 R4: Headless IVfxView contract, EmptyVfxView default, HeadlessVfxView recording & validation.
    private static void TestVfxHeadless()
    {
        // EmptyVfxView safe no-ops
        IVfxView empty = EmptyVfxView.Instance;
        Assert(!empty.RegisterProgramAvfx(ReadOnlySpan<byte>.Empty).IsValid, "EmptyVfxView returns invalid handle");
        Assert(empty.GetStats() == VfxStats.Empty, "EmptyVfxView stats are empty");

        // HeadlessVfxView validates .avfx magic header and records batched commands deterministically.
        var vfx = new HeadlessVfxView();
        bool threwOnBadMagic = false;
        try { vfx.RegisterProgramAvfx(new byte[] { 1, 2, 3, 4 }); }
        catch (ArgumentException) { threwOnBadMagic = true; }
        Assert(threwOnBadMagic, "HeadlessVfxView rejects invalid .avfx bytes");

        byte[] fakeAvfx = new byte[48];
        fakeAvfx[0] = (byte)'A'; fakeAvfx[1] = (byte)'V'; fakeAvfx[2] = (byte)'F'; fakeAvfx[3] = (byte)'X';
        VfxProgramHandle prog = vfx.RegisterProgramAvfx(fakeAvfx);
        Assert(prog.IsValid, "HeadlessVfxView accepts valid .avfx magic");

        VfxTextureHandle tex = vfx.UploadTextureRgba8(2, 2, new byte[16]);
        Assert(tex.IsValid, "HeadlessVfxView uploads 2x2 RGBA8 texture");

        VfxInstanceHandle inst = vfx.PlayOneShot(prog, new Vector3(1, 2, 3), Vector3.UnitY, 1.5f, seed: 42u);
        Assert(inst.IsValid && vfx.Plays.Count == 1 && vfx.Plays[0].Seed == 42u, "PlayOneShot recorded");
        var hostEntity = new EntityGuid(Guid.Parse("f4e02900-0001-4a2b-8c3d-100000000001"));
        vfx.AttachToEntity(inst, hostEntity, new Vector3(0, 1.5f, 0), scale: 1.25f, followRotation: true, autoDrainOnDestroy: true);
        Assert(vfx.Attachments.TryGetValue(inst.Value, out VfxEmitterBinding binding) && binding.Entity == hostEntity && binding.LocalOffset.Y == 1.5f,
            "AttachToEntity recorded on HeadlessVfxView");
        vfx.DetachFromEntity(inst);
        Assert(!vfx.Attachments.ContainsKey(inst.Value), "DetachFromEntity cleared attachment");
        vfx.StepTicks(10u);
        Assert(vfx.TicksStepped == 10UL, "StepTicks recorded");
        vfx.Stop(inst, VfxStopMode.Drain);
        Assert(vfx.Stops.Count == 1 && vfx.Stops[0].Mode == VfxStopMode.Drain, "Stop Drain recorded");
        Assert(vfx.GetStats().ActiveInstances == 0u, "Stopped instance removed from active count");
        Assert(vfx.ReleaseTexture(tex) && !vfx.ReleaseTexture(tex), "Texture release is single-use");
        Assert(vfx.ReleaseProgram(prog) && !vfx.ReleaseProgram(prog), "Program release is single-use");

        // Spec 0312 R1: Pure-Engine VfxPackageLoader (zero Authoring reference) manifest + SHA-256 + Dispose.
        string pkgTmp = Path.Combine(Path.GetTempPath(), $"atlantis_engine_vfx_pkg_{Environment.ProcessId}_{Guid.NewGuid():N}");
        try
        {
            StageSyntheticVfxPackage(pkgTmp, new[] { "fx.test.burst", "fx.test.trail" });
            using LoadedVfxPackage loaded = VfxPackageLoader.LoadAndRegister(vfx, pkgTmp);
            Assert(loaded.EffectCount == 2, "VfxPackageLoader expected 2 synthetic effects");
            VfxProgramHandle bH = loaded.GetProgram("fx.test.burst");
            Assert(bH.IsValid, "VfxPackageLoader registers synthetic .avfx v5 package cleanly");
            VfxInstanceHandle played = loaded.PlayOneShot("fx.test.burst", Vector3.Zero, Vector3.UnitY);
            Assert(played.IsValid, "LoadedVfxPackage.PlayOneShot dispatches valid handle");

            // Spec 0314 R1: Built-in VfxEmitter sidecar validation/binding + SceneVfxEmitterHost lifecycle.
            AssetGuid burstGuid = VfxPackageLoader.DeriveEffectGuid("fx.test.burst");
            AssetGuid trailGuid = VfxPackageLoader.DeriveEffectGuid("fx.test.trail");
            Assert(loaded.TryGetProgram(burstGuid, out VfxProgramHandle bGuidH) && bGuidH == bH,
                "LoadedVfxPackage resolves DeriveEffectGuid(documentId) identically");

            AssetGuid vfxScene = AssetGuid.Parse("31300000-0000-4000-8000-000000000001");
            EntityGuid eTrail = EntityGuid.Parse("31300000-0000-4000-8000-000000000101");
            EntityGuid eManual = EntityGuid.Parse("31300000-0000-4000-8000-000000000102");
            var entSet = new HashSet<EntityGuid> { eTrail, eManual };
            string badVfxSidecar = $$"""
                {
                  "schema": "atlantis.scene_components/1",
                  "scene": "{{vfxScene}}",
                  "entities": [
                    {
                      "entity": "{{eTrail}}",
                      "components": [
                        {
                          "type": "Atlantis.Engine.VfxEmitter",
                          "fields": {
                            "AutoPlay": 2,
                            "EffectAsset": "{{trailGuid}}",
                            "Enabled": 1,
                            "FollowRotation": 0,
                            "LocalOffset": [0, 0.5, 0],
                            "Loop": 1,
                            "Scale": 0.0,
                            "Seed": 7
                          }
                        }
                      ]
                    }
                  ]
                }
                """;
            SceneComponentParseResult badRes = SceneComponents.ParseAndValidate(badVfxSidecar, "bad_vfx.components.json", BuiltInComponents.SchemaDocument, entSet, vfxScene);
            Assert(!badRes.IsOk && badRes.Diagnostics.Any(d => d.Code == "GSC005" && d.Pointer?.EndsWith("/Scale", StringComparison.Ordinal) == true) &&
                   badRes.Diagnostics.Any(d => d.Code == "GSC005" && d.Pointer?.EndsWith("/AutoPlay", StringComparison.Ordinal) == true),
                "VfxEmitter GSC005 validation rejects Scale<=0 and AutoPlay>1");

            string okVfxSidecar = badVfxSidecar.Replace("\"AutoPlay\": 2", "\"AutoPlay\": 1").Replace("\"Scale\": 0.0", "\"Scale\": 1.25");
            PreparedSceneComponents prepVfx = SceneComponents.PrepareFromUtf8(Encoding.UTF8.GetBytes(okVfxSidecar), "ok_vfx.components.json", entSet, BuiltInComponents.CreateDefaultRegistry(), vfxScene);
            Assert(prepVfx.IsOk, "valid VfxEmitter sidecar binds via BuiltInComponents");
            var compStore = new ComponentStore();
            prepVfx.CommitTo(compStore);
            compStore.Set(eManual, new VfxEmitter
            {
                EffectAsset = burstGuid,
                LocalOffset = new Vector3(0f, 1f, 0f),
                Scale = 1.0f,
                Seed = 99u,
                AutoPlay = 0,
                Loop = 0,
                FollowRotation = 1,
                Enabled = 1,
            });

            var hWorld = new HeadlessWorldView();
            hWorld.SeedEntity(eTrail, TransformData.Identity);
            hWorld.SeedEntity(eManual, TransformData.Identity);
            using var emitterHost = new SceneVfxEmitterHost();
            emitterHost.Sync(hWorld, compStore, vfx, loaded);
            Assert(emitterHost.ActiveBindingCount == 1 && emitterHost.TryGetInstance(eTrail, out VfxInstanceHandle trailInst) &&
                   vfx.Attachments.TryGetValue(trailInst.Value, out VfxEmitterBinding tb) && tb.Entity == eTrail && tb.Scale == 1.25f,
                "SceneVfxEmitterHost auto-spawns AutoPlay=1 attached VfxEmitter and skips AutoPlay=0");

            VfxInstanceHandle manualInst = emitterHost.Trigger(eManual, hWorld, compStore, vfx, loaded);
            Assert(manualInst.IsValid && emitterHost.ActiveBindingCount == 2, "SceneVfxEmitterHost.Trigger spawns manual AutoPlay=0 emitter");

            // Disabling emitter drains and detaches automatically on next Sync.
            compStore.GetRef<VfxEmitter>(eTrail).Enabled = 0;
            emitterHost.Sync(hWorld, compStore, vfx, loaded);
            Assert(emitterHost.ActiveBindingCount == 0 && !emitterHost.TryGetInstance(eTrail, out _),
                "SceneVfxEmitterHost drains disabled/non-autoplay emitters cleanly on Sync");

            // Spec 0316 R3: Pure-Engine VfxTextureDecoder (.atex v3 RGBA8 + BC7 reject), .avfx v5 RebindAvfxTextureSlots,
            // auto-upload, transactional rollback on failure, and idempotent Dispose releasing textures + programs.
            byte[] atexV3 = BuildSyntheticAtexV3(16u, 8u, dataLayout: 0u, mipCount: 2u);
            Assert(VfxTextureDecoder.TryDecodeRgba8(atexV3, "atlas.atex", out int aw, out int ah, out byte[] argba, out _) &&
                   aw == 16 && ah == 8 && argba.Length == 16 * 8 * 4 && argba[0] == 210 && argba[3] == 255,
                "Spec 0316: VfxTextureDecoder decodes multi-mip .atex v3 RGBA8 Level 0");
            byte[] atexBc7 = BuildSyntheticAtexV3(16u, 16u, dataLayout: 1u, mipCount: 1u);
            Assert(!VfxTextureDecoder.TryDecodeRgba8(atexBc7, "bc7.atex", out _, out _, out _, out string? bc7Err) &&
                   bc7Err is not null && bc7Err.Contains("UnsupportedAtexDataLayout", StringComparison.Ordinal),
                "Spec 0316: VfxTextureDecoder rejects BC7 .atex with UnsupportedAtexDataLayout");

            byte[] twoEmAvfx = BuildSyntheticFullAvfxV5("fx.tex.rebind", new (string, uint, byte)[] { ("em0", 1u, 1), ("em1", 2u, 0) });
            var genMap = new Dictionary<uint, VfxTextureHandle>
            {
                [1u] = new VfxTextureHandle(0x0001_0005u),
                [2u] = new VfxTextureHandle(0x0002_000Au),
            };
            byte[] rebound = VfxPackageLoader.RebindAvfxTextureSlots(twoEmAvfx, genMap, "fx.tex.rebind");
            Assert(rebound.Length == twoEmAvfx.Length, "Spec 0316: RebindAvfxTextureSlots preserves exact byte length");
            Assert(ReadAvfxEmitterSlot(rebound, 0) == 0x0001_0005u && ReadAvfxEmitterSlot(rebound, 1) == 0x0002_000Au,
                "Spec 0316: RebindAvfxTextureSlots patches emitter 0 (with 1 sub-emitter) and emitter 1 textureSlotIndex to generational handles");

            bool threwOnTruncated = false;
            try { _ = VfxPackageLoader.RebindAvfxTextureSlots(twoEmAvfx.AsSpan(0, twoEmAvfx.Length - 4), genMap, "trunc"); }
            catch (InvalidDataException) { threwOnTruncated = true; }
            Assert(threwOnTruncated, "Spec 0316: RebindAvfxTextureSlots rejects truncated .avfx v5 bytes");

            string texPkgDir = Path.Combine(pkgTmp, "tex_pkg");
            Directory.CreateDirectory(Path.Combine(texPkgDir, "textures"));
            File.WriteAllBytes(Path.Combine(texPkgDir, "textures", "tex_01.atex"), atexV3);
            File.WriteAllBytes(Path.Combine(texPkgDir, "textures", "tex_02.atex"), BuildSyntheticAtexV3(8u, 8u, dataLayout: 0u, mipCount: 1u));
            File.WriteAllBytes(Path.Combine(texPkgDir, "fx_tex_rebind.avfx"), twoEmAvfx);
            string shaTex1 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(atexV3));
            byte[] atex2 = File.ReadAllBytes(Path.Combine(texPkgDir, "textures", "tex_02.atex"));
            string shaTex2 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(atex2));
            string shaAvfx = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(twoEmAvfx));
            string texManifest = $$"""
                {
                  "schema": "atlantis.vfx_package/1",
                  "avfxVersion": 5,
                  "targetTier": "mobile",
                  "dependencyDigest": "0000000000000000000000000000000000000000000000000000000000000002",
                  "effects": [
                    {
                      "documentId": "fx.tex.rebind",
                      "relativeAvfxPath": "fx_tex_rebind.avfx",
                      "avfxBytes": {{twoEmAvfx.Length}},
                      "avfxSha256": "{{shaAvfx}}",
                      "semanticHash": "{{shaAvfx}}",
                      "emitterCount": 2,
                      "desktopBudgetPass": true,
                      "mobileBudgetPass": true,
                      "customMeshGuids": [],
                      "textureSlots": [1, 2]
                    }
                  ],
                  "textures": [
                    {
                      "slotIndex": 1,
                      "relativeTexturePath": "textures/tex_01.atex",
                      "format": "atex",
                      "textureBytes": {{atexV3.Length}},
                      "textureSha256": "{{shaTex1}}",
                      "width": 16,
                      "height": 8,
                      "nearestFilter": false
                    },
                    {
                      "slotIndex": 2,
                      "relativeTexturePath": "textures/tex_02.atex",
                      "format": "atex",
                      "textureBytes": {{atex2.Length}},
                      "textureSha256": "{{shaTex2}}",
                      "width": 8,
                      "height": 8,
                      "nearestFilter": true
                    }
                  ]
                }
                """;
            File.WriteAllText(Path.Combine(texPkgDir, VfxPackageLoader.PackageManifestFileName), texManifest, new UTF8Encoding(false));

            var texVfxView = new HeadlessVfxView();
            using (LoadedVfxPackage texLoaded = VfxPackageLoader.LoadAndRegister(texVfxView, texPkgDir))
            {
                bool got1 = texLoaded.TryGetTexture(1u, out VfxTextureHandle th1);
                bool got2 = texLoaded.TryGetTexture(2u, out VfxTextureHandle th2);
                Assert(texLoaded.EffectCount == 1 && texLoaded.TextureCount == 2 &&
                       got1 && th1.IsValid && got2 && th2.IsValid,
                    "Spec 0316: VfxPackageLoader auto-uploads both staged textures and registers rebound .avfx");
                texLoaded.Dispose();
                texLoaded.Dispose(); // idempotent
                Assert(!texVfxView.ReleaseTexture(th1) && !texVfxView.ReleaseTexture(th2),
                    "Spec 0316: LoadedVfxPackage.Dispose releases all uploaded VfxTextureHandles cleanly");
            }

            // Fault injection: corrupt .avfx SHA-256 -> LoadAndRegister must roll back uploaded textures (zero leaked handles).
            var faultVfx = new TrackingVfxView();
            File.WriteAllText(Path.Combine(texPkgDir, VfxPackageLoader.PackageManifestFileName),
                texManifest.Replace(shaAvfx, "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff"),
                new UTF8Encoding(false));
            bool threwOnBadAvfx = false;
            try { _ = VfxPackageLoader.LoadAndRegister(faultVfx, texPkgDir); }
            catch (InvalidDataException) { threwOnBadAvfx = true; }
            Assert(threwOnBadAvfx && faultVfx.LiveTextureCount == 0 && faultVfx.LiveProgramCount == 0 && faultVfx.TotalTexturesUploaded == 2,
                $"Spec 0316: transactional rollback released all {faultVfx.TotalTexturesUploaded} uploaded textures on .avfx verification failure");
        }
        finally
        {
            try { Directory.Delete(pkgTmp, recursive: true); } catch { }
        }
    }

    private sealed class TrackingVfxView : IVfxView
    {
        private readonly HeadlessVfxView _inner = new();
        private readonly HashSet<uint> _liveProgs = new();
        private readonly HashSet<uint> _liveTex = new();
        public int LiveProgramCount => _liveProgs.Count;
        public int LiveTextureCount => _liveTex.Count;
        public int TotalTexturesUploaded { get; private set; }
        public VfxProgramHandle RegisterProgramAvfx(ReadOnlySpan<byte> avfxBytes)
        {
            VfxProgramHandle h = _inner.RegisterProgramAvfx(avfxBytes);
            if (h.IsValid) _liveProgs.Add(h.Value);
            return h;
        }
        public bool ReleaseProgram(VfxProgramHandle handle) { _liveProgs.Remove(handle.Value); return _inner.ReleaseProgram(handle); }
        public VfxTextureHandle UploadTextureRgba8(uint width, uint height, ReadOnlySpan<byte> rgbaPixels, bool nearestFilter = false)
        {
            VfxTextureHandle h = _inner.UploadTextureRgba8(width, height, rgbaPixels, nearestFilter);
            if (h.IsValid) { _liveTex.Add(h.Value); TotalTexturesUploaded++; }
            return h;
        }
        public bool ReleaseTexture(VfxTextureHandle handle) { _liveTex.Remove(handle.Value); return _inner.ReleaseTexture(handle); }
        public VfxInstanceHandle PlayOneShot(VfxProgramHandle p, Vector3 pos, Vector3 n, float s = 1f, uint? seed = null) => _inner.PlayOneShot(p, pos, n, s, seed);
        public VfxInstanceHandle PlayLooping(VfxProgramHandle p, Vector3 pos, Vector3 n, float s = 1f, uint? seed = null) => _inner.PlayLooping(p, pos, n, s, seed);
        public void SetTransform(VfxInstanceHandle i, Vector3 p, Vector3 n, float s = 1f) => _inner.SetTransform(i, p, n, s);
        public void AttachToEntity(VfxInstanceHandle i, EntityGuid e, Vector3 o = default, float s = 1f, bool fr = true, bool ad = true) => _inner.AttachToEntity(i, e, o, s, fr, ad);
        public void DetachFromEntity(VfxInstanceHandle i) => _inner.DetachFromEntity(i);
        public void SetFloat(VfxInstanceHandle i, string k, float v) => _inner.SetFloat(i, k, v);
        public void SetColor(VfxInstanceHandle i, string k, Vector3 rgb) => _inner.SetColor(i, k, rgb);
        public void Stop(VfxInstanceHandle i, VfxStopMode m = VfxStopMode.Drain) => _inner.Stop(i, m);
        public void ClearAll() => _inner.ClearAll();
        public void StepTicks(uint ticks) => _inner.StepTicks(ticks);
        public VfxStats GetStats() => _inner.GetStats();
    }

    private static byte[] BuildSyntheticAtexV3(uint width, uint height, uint dataLayout, uint mipCount)
    {
        ulong payloadBytes = 0UL;
        for (uint i = 0u; i < mipCount; ++i)
        {
            uint mw = Math.Max(1u, width >> (int)i);
            uint mh = Math.Max(1u, height >> (int)i);
            payloadBytes += dataLayout == 1u
                ? (((ulong)mw + 3UL) / 4UL) * (((ulong)mh + 3UL) / 4UL) * 16UL
                : (ulong)mw * mh * 4UL;
        }
        byte[] buf = new byte[40 + (int)payloadBytes];
        buf[0] = (byte)'A'; buf[1] = (byte)'T'; buf[2] = (byte)'L'; buf[3] = (byte)'T';
        buf[4] = (byte)'E'; buf[5] = (byte)'X'; buf[6] = 0; buf[7] = 0;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), 3u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), width);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), height);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), 1u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24, 4), mipCount);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28, 4), 40u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(32, 4), (uint)payloadBytes);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(36, 4), dataLayout);
        for (int i = 40; i + 3 < buf.Length; i += 4)
        {
            buf[i] = 210; buf[i + 1] = 160; buf[i + 2] = 90; buf[i + 3] = 255;
        }
        return buf;
    }

    private static byte[] BuildSyntheticFullAvfxV5(string docId, (string Id, uint Slot, byte SubCount)[] emitters)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write((byte)'A'); w.Write((byte)'V'); w.Write((byte)'F'); w.Write((byte)'X');
        w.Write(5u); w.Write(60u); w.Write(42u); w.Write(1u); w.Write((uint)emitters.Length); w.Write(0u); w.Write(0u);
        byte[] docBytes = Encoding.UTF8.GetBytes(docId);
        w.Write((uint)docBytes.Length); w.Write(docBytes);
        w.Write(new byte[24]); // bounds
        // 1 parameter ("intensity")
        byte[] pBytes = Encoding.UTF8.GetBytes("intensity");
        w.Write((uint)pBytes.Length); w.Write(pBytes);
        w.Write(new byte[28]);
        foreach (var (id, slot, subCount) in emitters)
        {
            byte[] idBytes = Encoding.UTF8.GetBytes(id);
            w.Write((uint)idBytes.Length); w.Write(idBytes);
            w.Write(new byte[480]);
            w.Write(slot);
            w.Write(new byte[16 + 32]); // tail + F2
            w.Write((byte)0); w.Write(subCount); w.Write((byte)0); w.Write((byte)0);
            w.Write(new byte[12 + subCount * 20]); // rest of F3
            w.Write(new byte[64 + 24]); // F4 + F5
        }
        w.Flush();
        return ms.ToArray();
    }

    private static uint ReadAvfxEmitterSlot(byte[] avfx, int targetEmitter)
    {
        int pos = 32;
        uint paramCount = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(avfx.AsSpan(16, 4));
        pos += 4 + (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(avfx.AsSpan(pos, 4)) + 24;
        for (uint p = 0; p < paramCount; ++p)
            pos += 4 + (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(avfx.AsSpan(pos, 4)) + 28;
        for (int e = 0; e <= targetEmitter; ++e)
        {
            pos += 4 + (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(avfx.AsSpan(pos, 4));
            int slotOff = pos + 480;
            if (e == targetEmitter)
                return System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(avfx.AsSpan(slotOff, 4));
            int f3Off = slotOff + 4 + 16 + 32;
            byte sub = avfx[f3Off + 1];
            pos = f3Off + 16 + sub * 20 + 64 + 24;
        }
        return 0u;
    }

    private static void StageRuinsAdventureVfxPackage(string sampleDir, string outDir, string? vfxCliDll)
    {
        if (!string.IsNullOrWhiteSpace(vfxCliDll) && File.Exists(vfxCliDll))
        {
            string srcCat = Path.Combine(sampleDir, "assets", "asset_catalog.txt");
            RunDotnetTool(vfxCliDll, $"package --dir \"{sampleDir}\" --out \"{outDir}\" --catalog \"{srcCat}\" --tier mobile");
            return;
        }
        StageSyntheticVfxPackage(outDir, new[]
        {
            RuinsAdventureLevel.VfxCrystalPickupId,
            RuinsAdventureLevel.VfxCheckpointActivateId,
            RuinsAdventureLevel.VfxPlayerTrailId,
            RuinsAdventureLevel.VfxHazardRespawnId,
            RuinsAdventureLevel.VfxVictoryFireworksId,
            RuinsAdventureLevel.VfxFootstepDustId,
        });
    }

    private static void StageSyntheticVfxPackage(string outDir, IReadOnlyList<string> effectIds)
    {
        Directory.CreateDirectory(outDir);
        var entriesJson = new StringBuilder();
        for (int i = 0; i < effectIds.Count; ++i)
        {
            string id = effectIds[i];
            string safe = id.Replace('.', '_') + ".avfx";
            byte[] bytes = new byte[48];
            bytes[0] = (byte)'A'; bytes[1] = (byte)'V'; bytes[2] = (byte)'F'; bytes[3] = (byte)'X';
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), 5u);   // version = 5
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), 60u);  // tickHz = 60
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20, 4), 1u);  // emitterCount = 1
            bytes[32] = (byte)(i + 1);
            File.WriteAllBytes(Path.Combine(outDir, safe), bytes);
            string sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            if (i > 0) entriesJson.Append(',');
            entriesJson.Append($"{{\"documentId\":\"{id}\",\"relativeAvfxPath\":\"{safe}\",\"avfxBytes\":{bytes.Length},\"avfxSha256\":\"{sha}\",\"semanticHash\":\"{sha}\",\"emitterCount\":1,\"desktopBudgetPass\":true,\"mobileBudgetPass\":true,\"customMeshGuids\":[],\"textureSlots\":[]}}");
        }
        string manifest = $"{{\"schema\":\"atlantis.vfx_package/1\",\"avfxVersion\":5,\"targetTier\":\"mobile\",\"dependencyDigest\":\"0000000000000000000000000000000000000000000000000000000000000001\",\"effects\":[{entriesJson}]}}";
        File.WriteAllText(Path.Combine(outDir, VfxPackageLoader.PackageManifestFileName), manifest, new UTF8Encoding(false));
    }

    private static void RunDotnetTool(string toolDll, string arguments)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{toolDll}\" {arguments}")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to launch dotnet {toolDll}");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(30000);
        Assert(proc.ExitCode == 0, $"dotnet {Path.GetFileName(toolDll)} failed (exit={proc.ExitCode}): {stdout}\n{stderr}");
    }

    // Spec 0312 R3-R4: Live Vulkan (VVL=0) verification of packaged mobile-tier RuinsAdventure VFX
    // (all 5 effects incl. StaticMesh shards + entity-attached Ribbon + OnDeath sub-emitters, plus real RuinsAdventureModule replay parity).
    private static void TestLiveVfxPackage(Dictionary<string, string> opts)
    {
        string sampleDir = opts["--sample-dir"];
        string cookerExe = opts["--cooker"];
        string vfxCliDll = opts["--vfx-cli"];
        Assert(File.Exists(vfxCliDll), $"missing --vfx-cli: {vfxCliDll}");

        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_vfx_live_{Environment.ProcessId}_{Guid.NewGuid():N}");
        string cookedDir = Path.Combine(tmpDir, "cooked");
        string isolatedRuntimeDir = Path.Combine(tmpDir, "isolated_runtime");
        string isolatedCookedDir = Path.Combine(isolatedRuntimeDir, "cooked");
        Directory.CreateDirectory(cookedDir);
        try
        {
            string assetsRoot = Path.Combine(sampleDir, "assets");
            string contentRoot = Path.Combine(sampleDir, "content");
            string catalogSource = Path.Combine(assetsRoot, "asset_catalog.txt");
            string importerExe = opts.TryGetValue("--importer", out string? impOpt) && !string.IsNullOrWhiteSpace(impOpt)
                ? impOpt
                : Path.Combine(Path.GetDirectoryName(cookerExe)!, "..", "..", "gltf_importer", Path.GetFileName(Path.GetDirectoryName(cookerExe)!), "atlantis_gltf_importer.exe");
            Assert(File.Exists(importerExe), $"atlantis_gltf_importer not found at {importerExe}");

            RunCooker(cookerExe, $"--kind=mesh --source=\"{Path.Combine(assetsRoot, "meshes", "block.mesh.txt")}\" --asset-root=\"{assetsRoot}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSource}\"");
            RunCooker(cookerExe, $"--kind=mesh --source=\"{Path.Combine(assetsRoot, "meshes", "relic_torch.mesh.txt")}\" --asset-root=\"{assetsRoot}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSource}\"");
            RunCooker(cookerExe, $"--kind=scene --source=\"{Path.Combine(assetsRoot, "scenes", "ruins_level.scene.txt")}\" --asset-root=\"{assetsRoot}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSource}\"");
            RunCooker(cookerExe, $"--kind=scene --source=\"{Path.Combine(assetsRoot, "scenes", "title.scene.txt")}\" --asset-root=\"{assetsRoot}\" --output-dir=\"{cookedDir}\" --catalog-source=\"{catalogSource}\"");

            string heroImportDir = Path.Combine(cookedDir, "imports", "ruins_hero", "import");
            string heroCookedDir = Path.Combine(cookedDir, "imports", "ruins_hero", "cooked");
            string guardianImportDir = Path.Combine(cookedDir, "imports", "ruins_guardian", "import");
            string guardianCookedDir = Path.Combine(cookedDir, "imports", "ruins_guardian", "cooked");
            Directory.CreateDirectory(heroImportDir);
            Directory.CreateDirectory(heroCookedDir);
            Directory.CreateDirectory(guardianImportDir);
            Directory.CreateDirectory(guardianCookedDir);
            RunTool(importerExe, $"--input=\"{Path.Combine(contentRoot, "ruins_hero", "ruins_hero.gltf")}\" --output-dir=\"{heroImportDir}\" --name=ruins_hero --content-root=\"{Path.Combine(contentRoot, "ruins_hero")}\" --catalog-source=\"{catalogSource}\"", "atlantis_gltf_importer");
            RunCooker(cookerExe, $"--kind=cook-manifest --import-dir=\"{heroImportDir}\" --cooked-dir=\"{heroCookedDir}\" --content-parent=\"{contentRoot}\"");
            RunTool(importerExe, $"--input=\"{Path.Combine(contentRoot, "ruins_guardian", "ruins_guardian.gltf")}\" --output-dir=\"{guardianImportDir}\" --name=ruins_guardian --content-root=\"{Path.Combine(contentRoot, "ruins_guardian")}\" --catalog-source=\"{catalogSource}\"", "atlantis_gltf_importer");
            RunCooker(cookerExe, $"--kind=cook-manifest --import-dir=\"{guardianImportDir}\" --cooked-dir=\"{guardianCookedDir}\" --content-parent=\"{contentRoot}\"");

            string declPath = Path.Combine(cookedDir, "declarations.txt");
            string fragPath = Path.Combine(cookedDir, "fragments.txt");
            string cookedCatalog = Path.Combine(cookedDir, "asset_catalog.txt");
            File.WriteAllText(declPath,
                "mesh\tassets\tmeshes/block.mesh.txt\nmesh\tassets\tmeshes/relic_torch.mesh.txt\nscene\tassets\tscenes/ruins_level.scene.txt\nscene\tassets\tscenes/title.scene.txt\ngltf_import\tcontent\truins_guardian/ruins_guardian.gltf\ngltf_import\tcontent\truins_hero/ruins_hero.gltf\n",
                new UTF8Encoding(false));
            string importsRoot = Path.Combine(cookedDir, "imports");
            var fragList = new List<string>
            {
                Path.Combine(heroImportDir, "import.catalog.txt"),
                Path.Combine(guardianImportDir, "import.catalog.txt"),
            };
            foreach (string f in Directory.GetFiles(cookedDir, "*.catalog.txt", SearchOption.AllDirectories))
            {
                if (!f.StartsWith(importsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    fragList.Add(f);
            }
            fragList.Sort(StringComparer.Ordinal);
            File.WriteAllText(fragPath, string.Join("\n", fragList) + "\n", new UTF8Encoding(false));
            RunCooker(cookerExe, $"--kind=assemble-catalog --catalog-source=\"{catalogSource}\" --declarations=\"{declPath}\" --fragment-list=\"{fragPath}\" --out=\"{cookedCatalog}\"");

            string vfxOutDir = Path.Combine(cookedDir, "vfx_package");
            RunDotnetTool(vfxCliDll, $"package --dir \"{sampleDir}\" --out \"{vfxOutDir}\" --catalog \"{catalogSource}\" --cooked-catalog \"{cookedCatalog}\" --tier mobile");

            // Copy ONLY cooked/ into an isolated directory (zero .vfx.json sources present) + stage scene components manifest.
            CopyDirectoryRecursive(cookedDir, isolatedCookedDir);
            Assert(Directory.GetFiles(isolatedRuntimeDir, "*.vfx.json", SearchOption.AllDirectories).Length == 0,
                "isolated runtime dir must contain zero .vfx.json source files");
            var (manifest, rootDir, manifestPath) = StageRuinsAdventureManifest(sampleDir, isolatedRuntimeDir);
            string isolatedCatalog = Path.Combine(isolatedCookedDir, "asset_catalog.txt");
            string isolatedVfxPkg = Path.Combine(isolatedCookedDir, "vfx_package");

            // Pass A: Exercise all 5 real mobile-tier .avfx effects on live Vulkan (VVL=0).
            RunChildLiveTest("live-vfx-package-all-child", new[]
            {
                "--catalog", isolatedCatalog,
                "--vfx-package", isolatedVfxPkg,
                "--shader-manifest", opts["--shader-manifest"],
                "--env", opts["--env"],
                "--env-meta", opts["--env-meta"],
            });

            // Pass B: Run real RuinsAdventureModule platform-jump replay on live Vulkan with packaged VFX and assert bit-identical headless parity.
            InputReplay jumpReplay = BuildPlatformJumpReplay();
            string jumpReplayPath = Path.Combine(isolatedRuntimeDir, "platform_jump.atlantis-replay.jsonl");
            jumpReplay.Save(jumpReplayPath);
            var binders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry();
            var headlessVfx = new HeadlessVfxView();
            var headlessMod = new RuinsAdventureModule(vfxPackageDirectory: isolatedVfxPkg);
            var headlessScenes = new HeadlessSceneManager(RuinsAdventureLevel.RuinsLevelSceneGuid, new[] { RuinsAdventureLevel.TitleSceneGuid });
            ReplayRunner.RunHeadless(headlessMod, CreateRuinsAdventureWorld(), jumpReplay, RuinsAdventureModule.CreateDefaultInputActions(),
                scenes: headlessScenes, saves: new MemorySaveStore(),
                componentsManifest: manifest, componentsRootDirectory: rootDir, componentBinders: binders,
                vfx: headlessVfx);
            Assert(headlessMod.VfxBurstTriggerCount >= 1,
                $"expected headless jump replay to collect >= 1 crystal with VFX burst, got {headlessMod.VfxBurstTriggerCount}");

            RunChildLiveTest("live-vfx-package-ruins-child", new[]
            {
                "--catalog", isolatedCatalog,
                "--vfx-package", isolatedVfxPkg,
                "--replay", jumpReplayPath,
                "--components-manifest", manifestPath,
                "--save-dir", Path.Combine(isolatedRuntimeDir, "saves"),
                "--expected-x", headlessMod.PlayerPosition.X.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                "--expected-y", headlessMod.PlayerPosition.Y.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                "--expected-z", headlessMod.PlayerPosition.Z.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                "--expected-bursts", headlessMod.VfxBurstTriggerCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--shader-manifest", opts["--shader-manifest"],
                "--env", opts["--env"],
                "--env-meta", opts["--env-meta"],
            });

            Console.WriteLine("PASS engine live-vfx-package (all 5 RuinsAdventure mobile-tier .avfx + RuinsAdventureModule live Vulkan VVL=0)");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (string file in Directory.GetFiles(sourceDir))
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        foreach (string sub in Directory.GetDirectories(sourceDir))
            CopyDirectoryRecursive(sub, Path.Combine(destDir, Path.GetFileName(sub)));
    }

    private sealed class LiveAllFiveVfxModule : IGameModule
    {
        private readonly string _vfxPkgDir;
        private LoadedVfxPackage? _pkg;
        private readonly SceneVfxEmitterHost _emitterHost = new();
        private int _tick;

        public uint PeakLiveParticles { get; private set; }
        public uint PeakActiveInstances { get; private set; }
        public ulong MaxTicksStepped { get; private set; }
        public ulong MaxCumulativeParticleTicks { get; private set; }
        public bool DisposedCleanly { get; private set; }

        public LiveAllFiveVfxModule(string vfxPkgDir) => _vfxPkgDir = vfxPkgDir;

        public void OnStart(IGameContext context)
        {
            _pkg = VfxPackageLoader.LoadAndRegister(context.Vfx, _vfxPkgDir);
            Assert(_pkg.EffectCount == 6, $"expected 6 packaged effects, got {_pkg.EffectCount}");
            Assert(_pkg.TextureCount == 2, $"Spec 0316: expected 2 staged RuinsAdventure VFX textures, got {_pkg.TextureCount}");
            Assert(_pkg.TryGetTexture(1u, out VfxTextureHandle liveTex1) && liveTex1.IsValid &&
                   _pkg.TryGetTexture(2u, out VfxTextureHandle liveTex2) && liveTex2.IsValid &&
                   liveTex1 != liveTex2,
                "Spec 0316: VfxPackageLoader uploaded 2 distinct generational VfxTextureHandles to live Vulkan VfxHost");
            Assert(string.Equals(_pkg.Catalog.TargetTier, "mobile", StringComparison.Ordinal),
                $"expected mobile tier manifest, got {_pkg.Catalog.TargetTier}");
            Assert(_pkg.TryGetProgram(RuinsAdventureLevel.VfxCrystalPickupId, out _), "missing crystal_pickup");
            Assert(_pkg.TryGetProgram(RuinsAdventureLevel.VfxCheckpointActivateId, out _), "missing checkpoint_activate");
            Assert(_pkg.TryGetProgram(RuinsAdventureLevel.VfxPlayerTrailId, out _), "missing player_trail");
            Assert(_pkg.TryGetProgram(RuinsAdventureLevel.VfxHazardRespawnId, out _), "missing hazard_respawn");
            Assert(_pkg.TryGetProgram(RuinsAdventureLevel.VfxVictoryFireworksId, out _), "missing victory_fireworks");
            Assert(_pkg.TryGetProgram(RuinsAdventureLevel.VfxFootstepDustId, out _), "missing footstep_dust");

            // Spec 0314 R1: Declaratively attach player_trail via built-in VfxEmitter component + SceneVfxEmitterHost!
            AssetGuid trailGuid = VfxPackageLoader.DeriveEffectGuid(RuinsAdventureLevel.VfxPlayerTrailId);
            context.Components.Set(RuinsAdventureLevel.PlayerEntity, new VfxEmitter
            {
                EffectAsset = trailGuid,
                LocalOffset = new Vector3(0f, 0.5f, 0f),
                Scale = 1.0f,
                Seed = 0u,
                AutoPlay = 1,
                Loop = 1,
                FollowRotation = 0,
                Enabled = 1,
            });
            _emitterHost.Sync(context.World, context.Components, context.Vfx, _pkg);
            Assert(_emitterHost.ActiveBindingCount == 1 && _emitterHost.TryGetInstance(RuinsAdventureLevel.PlayerEntity, out VfxInstanceHandle boundTrail) && boundTrail.IsValid,
                "SceneVfxEmitterHost failed to attach declarative VfxEmitter player_trail on live Vulkan");

            // Fire all 4 one-shot effects (including StaticMesh shards + OnDeath sub-emitter fireworks).
            Assert(_pkg.PlayOneShot(VfxPackageLoader.DeriveEffectGuid(RuinsAdventureLevel.VfxCrystalPickupId), new Vector3(-2.0f, 1.0f, 0.0f), Vector3.UnitY).IsValid, "crystal_pickup failed");
            Assert(_pkg.PlayOneShot(RuinsAdventureLevel.VfxCheckpointActivateId, new Vector3(0.0f, 0.5f, 0.0f), Vector3.UnitY).IsValid, "checkpoint_activate failed");
            Assert(_pkg.PlayOneShot(RuinsAdventureLevel.VfxHazardRespawnId, new Vector3(2.0f, 0.5f, 0.0f), Vector3.UnitY).IsValid, "hazard_respawn failed");
            Assert(_pkg.PlayOneShot(RuinsAdventureLevel.VfxVictoryFireworksId, new Vector3(0.0f, 2.2f, 0.0f), Vector3.UnitY).IsValid, "victory_fireworks failed");
            Assert(_pkg.PlayOneShot(RuinsAdventureLevel.VfxFootstepDustId, new Vector3(-1.0f, 0.0f, 0.0f), Vector3.UnitY).IsValid, "footstep_dust failed");
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            _tick++;
            if (context.World.Exists(RuinsAdventureLevel.PlayerEntity))
            {
                float x = -2.5f + _tick * 0.08f;
                context.World.SetTransform(RuinsAdventureLevel.PlayerEntity,
                    new TransformData(new Vector3(x, 0.8f, 0f), Vector3.Zero, new Vector3(0.7f, 1.6f, 0.7f)));
            }
            _emitterHost.Sync(context.World, context.Components, context.Vfx, _pkg);
            if (_tick == 30 && _pkg is not null)
            {
                // Re-trigger StaticMesh burst + fireworks mid-run to guarantee live particle overlap during frame stepping.
                _pkg.PlayOneShot(RuinsAdventureLevel.VfxCrystalPickupId, new Vector3(0.0f, 1.0f, 0.0f), Vector3.UnitY);
                _pkg.PlayOneShot(RuinsAdventureLevel.VfxVictoryFireworksId, new Vector3(1.0f, 2.0f, 0.0f), Vector3.UnitY);
            }
            SampleStats(context);
        }

        public void OnUpdate(IGameContext context, float deltaTime) => SampleStats(context);

        private void SampleStats(IGameContext context)
        {
            VfxStats st = context.Vfx.GetStats();
            if (st.PeakLiveParticles > PeakLiveParticles) PeakLiveParticles = st.PeakLiveParticles;
            if (st.ActiveInstances > PeakActiveInstances) PeakActiveInstances = st.ActiveInstances;
            if (st.TotalTicksStepped > MaxTicksStepped) MaxTicksStepped = st.TotalTicksStepped;
            if (st.CumulativeParticleTicks > MaxCumulativeParticleTicks) MaxCumulativeParticleTicks = st.CumulativeParticleTicks;
        }

        public void OnShutdown(IGameContext context)
        {
            SampleStats(context);
            _emitterHost.Dispose();
            context.Vfx.ClearAll();
            if (_pkg is not null)
            {
                _pkg.Dispose();
                DisposedCleanly = _pkg.IsDisposed && _emitterHost.ActiveBindingCount == 0;
                _pkg = null;
            }
        }
    }

    private sealed class LiveRuinsVfxObserver : IGameModule
    {
        private readonly RuinsAdventureModule _inner;
        public LiveRuinsVfxObserver(RuinsAdventureModule inner) => _inner = inner;
        public bool ObservedPackageLoaded { get; private set; }
        public bool ObservedTrailActive { get; private set; }
        public uint PeakLiveParticles { get; private set; }
        public ulong MaxTicksStepped { get; private set; }
        public ulong MaxCumulativeParticleTicks { get; private set; }

        public void OnStart(IGameContext context)
        {
            _inner.OnStart(context);
            ObservedPackageLoaded = _inner.VfxPackageLoaded && _inner.VfxLoadedEffectCount == 6;
            ObservedTrailActive = _inner.VfxPlayerTrailActive;
        }

        public void OnSceneLoaded(IGameContext context, SceneTransitionInfo transition) => _inner.OnSceneLoaded(context, transition);

        public void OnFixedTick(IGameContext context, float fixedDeltaTime)
        {
            _inner.OnFixedTick(context, fixedDeltaTime);
            if (_inner.VfxPlayerTrailActive) ObservedTrailActive = true;
            Sample(context);
        }

        public void OnUpdate(IGameContext context, float deltaTime)
        {
            ((IGameModule)_inner).OnUpdate(context, deltaTime);
            Sample(context);
        }

        public void OnShutdown(IGameContext context)
        {
            Sample(context);
            _inner.OnShutdown(context);
        }

        private void Sample(IGameContext context)
        {
            VfxStats st = context.Vfx.GetStats();
            if (st.PeakLiveParticles > PeakLiveParticles) PeakLiveParticles = st.PeakLiveParticles;
            if (st.TotalTicksStepped > MaxTicksStepped) MaxTicksStepped = st.TotalTicksStepped;
            if (st.CumulativeParticleTicks > MaxCumulativeParticleTicks) MaxCumulativeParticleTicks = st.CumulativeParticleTicks;
        }
    }

    private static void TestLiveVfxPackageAllChild(Dictionary<string, string> opts)
    {
        var mod = new LiveAllFiveVfxModule(opts["--vfx-package"]);
        var hostOpts = new GameHostOptions
        {
            ApplicationName = "Atlantis Live VFX Package All-5 Test",
            CatalogPath = opts["--catalog"],
            SceneGuid = RuinsAdventureLevel.RuinsLevelSceneGuid,
            ShaderManifestPath = opts["--shader-manifest"],
            DefaultEnvironmentPath = opts["--env"],
            DefaultEnvironmentMetaPath = opts["--env-meta"],
            EnableValidationLayers = true,
            MaxFrames = 90,
            PresentMode = PresentMode.Immediate,
            ComponentBinders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry(),
        };
        using var err = new StringWriter();
        int rc = GameHost.Run(mod, hostOpts, out _, err);
        Assert(rc == GameHost.ExitOk, $"live-vfx-package-all-child failed rc={rc}: {err}");
        Assert(mod.DisposedCleanly, "LoadedVfxPackage must dispose cleanly on shutdown");
        Assert(mod.MaxTicksStepped > 0 && mod.MaxCumulativeParticleTicks > 0 && mod.PeakLiveParticles > 0,
            $"expected non-zero native Vulkan VFX stats, got ticks={mod.MaxTicksStepped} particleTicks={mod.MaxCumulativeParticleTicks} peak={mod.PeakLiveParticles}");
        Console.WriteLine($"PASS live-vfx-package-all-child ticks={mod.MaxTicksStepped} particleTicks={mod.MaxCumulativeParticleTicks} peak={mod.PeakLiveParticles} peakInst={mod.PeakActiveInstances}");
    }

    private static void TestLiveVfxPackageRuinsChild(Dictionary<string, string> opts)
    {
        var inner = new RuinsAdventureModule(vfxPackageDirectory: opts["--vfx-package"]);
        var observer = new LiveRuinsVfxObserver(inner);
        var hostOpts = new GameHostOptions
        {
            ApplicationName = "RuinsAdventure Live VFX Parity Test",
            CatalogPath = opts["--catalog"],
            SceneGuid = RuinsAdventureLevel.RuinsLevelSceneGuid,
            ShaderManifestPath = opts["--shader-manifest"],
            DefaultEnvironmentPath = opts["--env"],
            DefaultEnvironmentMetaPath = opts["--env-meta"],
            EnableValidationLayers = true,
            InputActions = RuinsAdventureModule.CreateDefaultInputActions(),
            PlaybackReplayPath = opts["--replay"],
            SaveDirectory = opts["--save-dir"],
            ComponentsManifestPath = opts["--components-manifest"],
            ComponentBinders = Atlantis.Generated.AtlantisGeneratedComponents.CreateBinderRegistry(),
            PresentMode = PresentMode.Immediate,
        };
        using var err = new StringWriter();
        int rc = GameHost.Run(observer, hostOpts, out _, err);
        Assert(rc == GameHost.ExitOk, $"live-vfx-package-ruins-child failed rc={rc}: {err}");
        Assert(observer.ObservedPackageLoaded, "RuinsAdventureModule must load all 5 VFX effects on live Vulkan");
        Assert(observer.ObservedTrailActive, "RuinsAdventureModule must attach player trail ribbon on live Vulkan");
        Assert(!inner.VfxPackageLoaded && inner.VfxLoadedEffectCount == 0, "OnShutdown must dispose LoadedVfxPackage");
        int expectedBursts = int.Parse(opts["--expected-bursts"], System.Globalization.CultureInfo.InvariantCulture);
        Assert(inner.VfxBurstTriggerCount == expectedBursts,
            $"live vs headless VFX burst count mismatch: live={inner.VfxBurstTriggerCount} headless={expectedBursts}");
        Assert(observer.MaxTicksStepped > 0 && observer.MaxCumulativeParticleTicks > 0 && observer.PeakLiveParticles > 0,
            $"expected non-zero native Vulkan VfxStats during RuinsAdventure replay, got ticks={observer.MaxTicksStepped} particleTicks={observer.MaxCumulativeParticleTicks} peak={observer.PeakLiveParticles}");
        var expectedPos = new Vector3(
            float.Parse(opts["--expected-x"], System.Globalization.CultureInfo.InvariantCulture),
            float.Parse(opts["--expected-y"], System.Globalization.CultureInfo.InvariantCulture),
            float.Parse(opts["--expected-z"], System.Globalization.CultureInfo.InvariantCulture));
        Assert(inner.PlayerPosition == expectedPos,
            $"live vs headless RuinsAdventure position diverged with VFX: live={inner.PlayerPosition} headless={expectedPos}");
        Console.WriteLine($"PASS live-vfx-package-ruins-child bursts={inner.VfxBurstTriggerCount} ticks={observer.MaxTicksStepped} particleTicks={observer.MaxCumulativeParticleTicks} peak={observer.PeakLiveParticles}");
    }

    private static void TestLightsAndWindHeadless()
    {
        // Spec 0298 R5: C ABI v1.20 managed struct layout parity, Empty/Headless contracts, and 0 B steady-state allocation across 120 frames.
        Assembly engineAsm = typeof(GameHost).Assembly;
        static int NativeSizeOf(Assembly asm, string fullName)
        {
            Type? t = asm.GetType(fullName);
            Assert(t is not null, $"Missing native interop type {fullName}");
            return System.Runtime.InteropServices.Marshal.SizeOf(t!);
        }
        Assert(NativeSizeOf(engineAsm, "Atlantis.Engine.Native.NativeDynamicLight") == 64, "NativeDynamicLight must be 64 bytes");
        Assert(NativeSizeOf(engineAsm, "Atlantis.Engine.Native.NativeAtmosphereOverride") == 64, "NativeAtmosphereOverride must be 64 bytes");
        Assert(NativeSizeOf(engineAsm, "Atlantis.Engine.Native.NativeGlobalWind") == 36, "NativeGlobalWind must be 36 bytes");
        Assert(NativeSizeOf(engineAsm, "Atlantis.Engine.Native.NativeMeshWindProfile") == 32, "NativeMeshWindProfile must be 32 bytes");
        Assert(NativeSizeOf(engineAsm, "Atlantis.Engine.Native.NativeAnimationStats") == 72, "NativeAnimationStats must be 72 bytes (C ABI v1.23)");
        Assert(NativeSizeOf(engineAsm, "Atlantis.Engine.Native.NativeWaterSurfaceV2") == 168, "NativeWaterSurfaceV2 must be 168 bytes (C ABI v1.25)");
        Assert(NativeSizeOf(engineAsm, "Atlantis.Engine.Native.NativeWaterSurfaceV3") == 232, "NativeWaterSurfaceV3 must be 232 bytes (C ABI v1.27)");
        Assert(NativeSizeOf(engineAsm, "Atlantis.Engine.Native.NativeContactShadowSettings") == 24, "NativeContactShadowSettings must be 24 bytes (C ABI v1.25)");
        Assert(NativeSizeOf(engineAsm, "Atlantis.Engine.Native.NativeAreaLight") == 80, "NativeAreaLight must be 80 bytes (C ABI v1.32)");

        // Spec 0314 R4 & Spec 0335 R6: WaterSurface presets, defaults & texture handles.
        WaterSurface legacyEstuary = WaterSurface.CreateCoastalEstuary(Vector3.Zero, new Vector2(10f, 10f));
        Assert(legacyEstuary.ReflectionStrength == 0.0f && legacyEstuary.ReflectionMaxDistance == 60.0f &&
               legacyEstuary.NormalMapStrength == 0.0f && legacyEstuary.PlanarReflectionStrength == 0.0f &&
               legacyEstuary.WetnessHeightMeters == 0.0f && legacyEstuary.CausticsStrength == 0.0f,
            "CreateCoastalEstuary must preserve legacy 0.0 defaults");
        WaterSurface riverMirror = WaterSurface.CreateRiverMirror(new Vector3(0f, -0.5f, 0f), new Vector2(20f, 40f), timeSeconds: 2.0f);
        Assert(MathF.Abs(riverMirror.ReflectionStrength - 0.85f) < 1e-6f && riverMirror.ReflectionMaxDistance > 0f && riverMirror.FresnelBias > 0.1f,
            "CreateRiverMirror must populate tuned reflection parameters");
        WaterSurface realisticRiver = WaterSurface.CreateRealisticRiver(new Vector3(0f, -0.4f, 0f), new Vector2(40f, 90f), timeSeconds: 1.5f);
        Assert(realisticRiver.NormalMapStrength > 0.2f && realisticRiver.PlanarReflectionStrength > 0.5f &&
               realisticRiver.WetnessHeightMeters > 0.2f && realisticRiver.CausticsStrength > 0.1f,
            "CreateRealisticRiver must enable ripple normals, planar reflection, shore wetness, and caustics");
        var headlessWater = new HeadlessWaterView();
        uint texHandle = headlessWater.RegisterTextureRgba8(2u, 2u, new byte[16]);
        Assert(texHandle != 0u && headlessWater.ReleaseTexture(texHandle) && !headlessWater.ReleaseTexture(texHandle),
            "HeadlessWaterView texture register/release lifecycle mismatch");

        // Spec 0311 R4: HeadlessAnimationView.GetStats() reports live counts with 0 B steady allocation.
        var hAnim = new HeadlessAnimationView();
        EntityGuid animHero = EntityGuid.Parse("30900001-0000-4000-8000-000000000001");
        EntityGuid animProp = EntityGuid.Parse("30900001-0000-4000-8000-000000000002");
        hAnim.RegisterClip(animHero, new AnimationClipInfo("Run", 1.0f, true, 4u));
        hAnim.Play(animHero, "Run");
        hAnim.SetSocket(new AnimationSocketDesc(animHero, "Hand", 0u));
        hAnim.AttachEntityToSocket(animHero, "Hand", animProp);
        AnimationRuntimeStats hAnimStats = hAnim.GetStats();
        Assert(hAnimStats.ActiveRoots == 1u && hAnimStats.RegisteredSockets == 1u && hAnimStats.ActiveSocketAttachments == 1u,
            "HeadlessAnimationView.GetStats() must report active roots, sockets, and attachments");
        long animStatsBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int k = 0; k < 64; ++k) _ = hAnim.GetStats();
        Assert(GC.GetAllocatedBytesForCurrentThread() - animStatsBefore == 0L,
            "IAnimationView.GetStats() must allocate 0 B in steady state");

        // Empty views are inert defaults.
        ILightView emptyLights = EmptyLightView.Instance;
        Assert(emptyLights.MaxLights == 64 && emptyLights.Count == 0, "EmptyLightView defaults mismatch");
        DynamicLight samplePoint = DynamicLight.Point(new Vector3(1f, 2f, 3f), 8f, new Vector3(1f, 0.5f, 0.2f), 3f);
        emptyLights.Submit(in samplePoint);
        Assert(emptyLights.Count == 0, "EmptyLightView must remain empty");
        IWindView emptyWind = EmptyWindView.Instance;
        AssetGuid meshA = AssetGuid.Parse("11111111-1111-4111-8111-111111111111");
        var profA = new MeshWindProfile(meshA, 0.35f, 0.4f, 1.2f);
        Assert(!emptyWind.RegisterMeshProfile(in profA), "EmptyWindView.RegisterMeshProfile must return false");
        Assert(!emptyWind.UnregisterMeshProfile(meshA), "EmptyWindView.UnregisterMeshProfile must return false");

        // HeadlessLightView deterministic capture & 64-light cap.
        var lights = new HeadlessLightView();
        for (int i = 0; i < 70; ++i)
        {
            var pt = DynamicLight.Point(new Vector3(i, 1f, 0f), 6f, Vector3.One, 2f, priority: i);
            lights.Submit(in pt);
        }
        Assert(lights.Count == 64 && lights.Lights.Count == 64, $"Expected 64 cap, got {lights.Count}");
        // Spec 0342 R3: AreaLight factory helpers, EmptyLightView no-op, and HeadlessLightView 16-light cap.
        var rectA = AreaLight.Rect(new Vector3(0f, 3f, 0f), Vector3.UnitX, 1.0f, -Vector3.UnitZ, 0.5f, new Vector3(1f, 0.9f, 0.8f), 6.0f, 12.0f);
        var cardA = AreaLight.EmissiveCard(new Vector3(-2f, 1.5f, 0f), Vector3.UnitZ, 0.8f, Vector3.UnitY, 0.8f, new Vector3(0.2f, 1f, 0.3f), 8.0f);
        Assert(rectA.Flags == (AreaLightFlags.AffectDirect | AreaLightFlags.AffectGi), "AreaLight.Rect default flags mismatch");
        Assert(cardA.Flags == (AreaLightFlags.AffectGi | AreaLightFlags.TwoSided), "AreaLight.EmissiveCard default flags mismatch");
        emptyLights.SetAreaLights(new[] { rectA });
        emptyLights.ClearAreaLights();
        var manyAreas = new AreaLight[20];
        for (int i = 0; i < manyAreas.Length; ++i) manyAreas[i] = (i % 2 == 0) ? rectA : cardA;
        lights.SetAreaLights(manyAreas);
        Assert(lights.AreaLights.Count == 16, $"Expected 16 area-light cap, got {lights.AreaLights.Count}");
        lights.ClearAreaLights();
        Assert(lights.AreaLights.Count == 0, "Expected ClearAreaLights to empty list");
        var atmo = new AtmosphereOverride(
            OverrideSunColorIntensity: true, SunColor: new Vector3(1f, 0.85f, 0.6f), SunIntensity: 2.5f,
            OverrideSunDirection: true, SunDirection: new Vector3(0.2f, -1f, -0.3f),
            OverrideFog: true, FogColor: new Vector3(0.3f, 0.45f, 0.6f), FogDensity: 0.04f, FogHeight: 4f, FogHeightFalloff: 0.1f, FogMaxOpacity: 0.7f);
        lights.SetAtmosphereOverride(in atmo);
        Assert(lights.CurrentAtmosphereOverride.HasValue && Math.Abs(lights.CurrentAtmosphereOverride.Value.SunIntensity - 2.5f) < 1e-5f,
            "HeadlessLightView did not record AtmosphereOverride");
        lights.ClearAtmosphereOverride();
        Assert(!lights.CurrentAtmosphereOverride.HasValue, "ClearAtmosphereOverride must clear override");
        ContactShadowSettings csPreset = ContactShadowSettings.TacticalOutdoor;
        Assert(csPreset.Strength > 0.5f && ContactShadowSettings.Off.Strength == 0.0f, "ContactShadowSettings presets mismatch");
        lights.SetContactShadows(in csPreset);
        Assert(MathF.Abs(lights.CurrentContactShadows.Strength - csPreset.Strength) < 1e-6f,
            "HeadlessLightView did not record ContactShadowSettings");
        lights.ClearContactShadows();
        Assert(lights.CurrentContactShadows.Strength == 0.0f, "ClearContactShadows must reset to Off");
        lights.SetContactShadows(in csPreset);
        lights.ClearAll();
        Assert(lights.Count == 0 && lights.CurrentContactShadows.Strength == 0.0f, "ClearAll must clear lights and contact shadows");

        // HeadlessWindView validation & CRUD.
        var wind = new HeadlessWindView();
        var validWind = new GlobalWind(new Vector2(1f, 0.5f), Strength: 1.2f, TimeSeconds: 0.5f);
        wind.SetGlobal(in validWind);
        Assert(Math.Abs(wind.CurrentGlobalWind.Strength - 1.2f) < 1e-5f, "HeadlessWindView did not store GlobalWind");
        bool threwInvalidWind = false;
        try
        {
            var invalidWind = new GlobalWind(Vector2.Zero, Strength: 1.0f);
            wind.SetGlobal(in invalidWind);
        }
        catch (ArgumentOutOfRangeException) { threwInvalidWind = true; }
        Assert(threwInvalidWind, "HeadlessWindView must reject active wind with zero DirectionXZ");

        Assert(!wind.RegisterMeshProfile(new MeshWindProfile(default, 0.3f)), "Nil GUID profile must fail");
        Assert(!wind.RegisterMeshProfile(new MeshWindProfile(meshA, -0.1f)), "Negative amplitude must fail");
        Assert(!wind.RegisterMeshProfile(new MeshWindProfile(meshA, 0.3f, 0.2f, 0.0f)), "Non-positive frequency must fail");
        Assert(wind.RegisterMeshProfile(in profA), "Valid MeshWindProfile must register");
        Assert(wind.RegisteredProfiles.Count == 1, "Expected 1 registered profile");
        Assert(wind.UnregisterMeshProfile(meshA), "First unregister must return true");
        Assert(!wind.UnregisterMeshProfile(meshA), "Second unregister must return false");

        // 0 B steady-state managed allocation across 120 frames (Spec 0298 R5 / Plan 0298 verification).
        void RunOneSteadyFrame(int frame)
        {
            lights.Clear();
            for (int i = 0; i < 16; ++i)
            {
                DynamicLight l = (i & 1) == 0
                    ? DynamicLight.Point(new Vector3(i * 0.5f, 1.5f, 0f), 8f, new Vector3(1f, 0.7f, 0.3f), 4f, i)
                    : DynamicLight.Spot(new Vector3(i * 0.5f, 2.5f, 1f), new Vector3(0f, -1f, 0f), 10f, new Vector3(0.3f, 0.6f, 1f), 6f, 0.25f, 0.5f, i);
                lights.Submit(in l);
            }
            var frameAtmo = new AtmosphereOverride(
                OverrideSunColorIntensity: true, SunColor: new Vector3(1f, 0.9f, 0.75f), SunIntensity: 2.0f + (frame & 1) * 0.05f,
                OverrideFog: true, FogColor: new Vector3(0.25f, 0.35f, 0.45f), FogDensity: 0.02f, FogHeight: 3f, FogHeightFalloff: 0.1f, FogMaxOpacity: 0.6f);
            lights.SetAtmosphereOverride(in frameAtmo);
            var frameWind = new GlobalWind(new Vector2(0.8f, 0.6f), Strength: 1.1f, TimeSeconds: frame * (1f / 60f));
            wind.SetGlobal(in frameWind);
        }

        for (int w = 0; w < 5; ++w) RunOneSteadyFrame(w);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int f = 0; f < 120; ++f) RunOneSteadyFrame(f);
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        long deltaBytes = allocAfter - allocBefore;
        Assert(deltaBytes == 0L, $"Expected 0 B steady-state allocation across 120 frames, observed {deltaBytes} B");

        Console.WriteLine("PASS engine lights-and-wind (0 B steady-state alloc across 120 frames)");
    }

    private sealed class LiveLightsAndWindModule : IGameModule
    {
        private readonly string _basePng;
        private readonly string _litPng;
        private int _frame;
        private long _steadyAllocStart;
        public long SteadyAllocBytes { get; private set; } = -1;
        public bool Completed { get; private set; }

        public LiveLightsAndWindModule(string basePng, string litPng)
        {
            _basePng = basePng;
            _litPng = litPng;
        }

        public void OnStart(IGameContext context)
        {
            Assert(context.Lights.MaxLights == 64, "LiveLightView.MaxLights must be 64");
        }

        public void OnFixedTick(IGameContext context, float fixedDeltaTime) { }

        public void OnUpdate(IGameContext context, float deltaTime)
        {
            _frame++;
            if (_frame == 2)
            {
                Assert(context.Diagnostics.CaptureFramePng(_basePng, out _, out _), "base capture failed");
                return;
            }
            if (_frame == 3)
            {
                SubmitFrameLightsAndWind(context, _frame);
                return;
            }
            if (_frame == 4)
            {
                Assert(context.Diagnostics.CaptureFramePng(_litPng, out _, out _), "lit+atmo capture failed");
                // Warm up steady-state P/Invoke buffers.
                SubmitFrameLightsAndWind(context, _frame);
                return;
            }
            if (_frame == 6)
            {
                _steadyAllocStart = GC.GetAllocatedBytesForCurrentThread();
            }
            if (_frame >= 6 && _frame < 126)
            {
                SubmitFrameLightsAndWind(context, _frame);
                return;
            }
            if (_frame == 126)
            {
                SteadyAllocBytes = GC.GetAllocatedBytesForCurrentThread() - _steadyAllocStart;
                context.Lights.Clear();
                context.Lights.ClearAtmosphereOverride();
                GlobalWind calm = GlobalWind.Calm;
                context.Wind.SetGlobal(in calm);
                Completed = true;
                context.RequestExit();
            }
        }

        private static void SubmitFrameLightsAndWind(IGameContext context, int frame)
        {
            context.Lights.Clear();
            for (int i = 0; i < 8; ++i)
            {
                DynamicLight l = (i & 1) == 0
                    ? DynamicLight.Point(new Vector3(-2f + i * 0.5f, 1.2f, 1.5f), 10f, new Vector3(1.0f, 0.35f, 0.1f), 14f, i)
                    : DynamicLight.Spot(new Vector3(2f - i * 0.3f, 2.2f, 1.5f), new Vector3(0f, -1f, -0.3f), 12f, new Vector3(0.15f, 0.45f, 1.0f), 18f, 0.25f, 0.55f, i);
                context.Lights.Submit(in l);
            }
            var atmo = new AtmosphereOverride(
                OverrideSunColorIntensity: true, SunColor: new Vector3(1.0f, 0.75f, 0.4f), SunIntensity: 3.0f,
                OverrideFog: true, FogColor: new Vector3(0.15f, 0.65f, 0.75f), FogDensity: 0.12f, FogHeight: 6f, FogHeightFalloff: 0.05f, FogMaxOpacity: 0.8f);
            context.Lights.SetAtmosphereOverride(in atmo);
            var wind = new GlobalWind(new Vector2(1.0f, 0.25f), Strength: 1.0f, TimeSeconds: frame * (1f / 60f));
            context.Wind.SetGlobal(in wind);
        }

        public void OnShutdown(IGameContext context) { }
    }

    private static void TestLiveLightsAndWind(Dictionary<string, string> opts)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"atlantis_lights_wind_live_{Environment.ProcessId}_{Guid.NewGuid():N}");
        string basePng = Path.Combine(tmpDir, "base.png");
        string litPng = Path.Combine(tmpDir, "lit.png");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var mod = new LiveLightsAndWindModule(basePng, litPng);
            var liveOpts = BuildLiveOptions(opts, "Atlantis Live Lights & Wind Test", 140);
            liveOpts.PresentMode = PresentMode.Immediate;
            using var err = new StringWriter();
            int rc = GameHost.Run(mod, liveOpts, out _, err);
            Assert(rc == GameHost.ExitOk, $"live-lights-and-wind failed rc={rc}: {err}");
            Assert(mod.Completed, "LiveLightsAndWindModule did not complete");
            Assert(mod.SteadyAllocBytes == 0L, $"Expected 0 B live P/Invoke steady-state allocation across 120 frames, got {mod.SteadyAllocBytes} B");
            byte[] baseBytes = File.ReadAllBytes(basePng);
            byte[] litBytes = File.ReadAllBytes(litPng);
            Assert(baseBytes.Length > 100 && litBytes.Length > 100, "Captured PNGs too small");
            Assert(!baseBytes.AsSpan().SequenceEqual(litBytes), "Dynamic lights + atmosphere override capture must visually differ from baseline");
            Console.WriteLine("PASS engine live-lights-and-wind (0 B live P/Invoke steady-state alloc across 120 frames)");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void TestTerrainBlendAndSplineHeadless()
    {
        var view = new HeadlessTerrainBlendView();
        Assert(!view.IsActive, "Expected inactive initially");
        var cfg = TerrainBaseBlend.Create(new Vector2(-100f, -100f), new Vector2(100f, 100f), -4f, 12f, 4u, 4u,
            blendHeightMeters: 0.7f, blendStrength: 0.85f, noiseScale: 0.3f, contactDarkening: 0.25f);
        byte[] hMap = new byte[4 * 4 * 4];
        byte[] aMap = new byte[4 * 4 * 4];
        TerrainSplineUtility.EncodeHeightMaskRgba8(4.0f, -4f, 12f, 1.0f, hMap.AsSpan(0, 4));
        int decodedQ = (hMap[0] << 8) | hMap[1];
        Assert(Math.Abs(decodedQ - 32768) <= 1, $"Expected mid height ~32768, got {decodedQ}");
        Assert(hMap[3] == 255, "Expected full mask");
        view.SetBaseBlend(in cfg, hMap, aMap);
        Assert(view.IsActive && view.LastHeightMaskBytes == 64 && view.LastAlbedoBytes == 64, "Expected active blend view");
        view.Clear();
        Assert(!view.IsActive, "Expected cleared blend view");

        ReadOnlySpan<Vector2> ctrl = stackalloc Vector2[]
        {
            new(-10f, 0f), new(0f, 0f), new(10f, 4f), new(20f, 4f)
        };
        Span<Vector2> sampled = stackalloc Vector2[3 * 8 + 1];
        int count = TerrainSplineUtility.SampleCatmullRom(ctrl, 8, sampled);
        Assert(count == 25, $"Expected 25 spline samples, got {count}");
        Assert(Vector2.Distance(sampled[0], ctrl[0]) < 1e-4f && Vector2.Distance(sampled[count - 1], ctrl[3]) < 1e-4f,
            "Spline endpoints must interpolate control endpoints");

        // Warm up and verify 0 B steady-state allocation over 10,000 queries.
        _ = TerrainSplineUtility.DistanceToPolyline(new Vector2(0f, 1f), sampled.Slice(0, count));
        _ = TerrainSplineUtility.SmoothBandWeight(1.5f, 1.0f, 2.0f);
        long allocStart = GC.GetAllocatedBytesForCurrentThread();
        float acc = 0f;
        for (int i = 0; i < 10_000; ++i)
        {
            float d = TerrainSplineUtility.DistanceToPolyline(new Vector2(-5f + (i & 15), 1.25f), sampled.Slice(0, count));
            acc += TerrainSplineUtility.SmoothBandWeight(d, 1.5f, 2.0f);
        }
        long allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocStart;
        Assert(acc > 0f && allocBytes == 0L, $"Expected 0 B steady-state spline alloc, got {allocBytes} B");
        Console.WriteLine("PASS engine terrain-blend-spline (0 B steady-state alloc across 10,000 spline queries)");
    }

    private static void TestFoliageScatterHeadless()
    {
        var view = new HeadlessFoliageFieldView();
        Assert(!view.IsActive, "Expected inactive initially");
        var s0 = FoliageSpecies.Create(new Vector3(0.08f, 0.14f, 0.05f), new Vector3(0.20f, 0.28f, 0.10f), bladeStyle: FoliageBladeStyle.MeadowTuft);
        var s1 = FoliageSpecies.Create(new Vector3(0.07f, 0.12f, 0.06f), new Vector3(0.24f, 0.26f, 0.14f), heightMinMeters: 0.7f, heightMaxMeters: 1.35f, bladeStyle: FoliageBladeStyle.RiverbankReed);
        var s2 = FoliageSpecies.Create(new Vector3(0.11f, 0.13f, 0.06f), new Vector3(0.22f, 0.21f, 0.11f), bladeStyle: FoliageBladeStyle.RoadsideWeed);
        var s3 = FoliageSpecies.Create(new Vector3(0.26f, 0.21f, 0.09f), new Vector3(0.42f, 0.34f, 0.14f), bladeStyle: FoliageBladeStyle.WheatStalk);
        var cfg = FoliageFieldConfig.Create(new Vector2(-112f, -88f), new Vector2(112f, 88f), -3f, 12f, 4u, 4u, in s0, in s1, in s2, in s3);
        byte[] map = new byte[4 * 4 * 4];
        Array.Fill(map, (byte)200);
        view.SetFoliageField(in cfg, map, map, map);
        Assert(view.IsActive && view.LastHeightMaskBytes == 64 && view.LastDensityBytes == 64 && view.LastAlbedoBytes == 64, "Expected active foliage field");
        bool threw = false;
        try { view.SetFoliageField(in cfg, map.AsSpan(0, 8), map, map); } catch (ArgumentException) { threw = true; }
        Assert(threw, "Expected mismatched foliage buffer size to throw");
        // Verify 0 B steady-state allocation across repeated headless field updates.
        long allocStart = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; ++i) view.SetFoliageField(in cfg, map, map, map);
        long allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocStart;
        Assert(allocBytes == 0L, $"Expected 0 B steady-state alloc in HeadlessFoliageFieldView, got {allocBytes} B");
        view.Clear();
        Assert(!view.IsActive, "Expected cleared foliage field");
        Console.WriteLine("PASS engine foliage-scatter (0 B steady-state alloc across 1,000 field updates)");
    }

    private static void TestColorGradingHeadless()
    {
        var view = new HeadlessLightView();
        Assert(view.CurrentColorGrading == ColorGradingSettings.Default, "Expected Reinhard default grading");
        ColorGradingSettings aces = ColorGradingSettings.FilmicAces with
        {
            Temperature = 0.15f,
            FogSunInscatter = 0.55f,
            LiftRgb = new Vector3(-0.02f, 0.0f, 0.02f),
        };
        view.SetColorGrading(in aces);
        Assert(view.CurrentColorGrading.ToneMapOperator == ToneMapOperator.AcesFitted, "Expected ACES");
        Assert(MathF.Abs(view.CurrentColorGrading.FogSunInscatter - 0.55f) < 1e-5f, "Expected fog sun inscatter");

        ColorGradingSettings agx = ColorGradingSettings.FilmicAgx;
        long allocStart = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; ++i)
        {
            view.SetColorGrading(in agx);
        }
        long allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocStart;
        Assert(allocBytes == 0L, $"Expected 0 B steady-state alloc in HeadlessLightView.SetColorGrading, got {allocBytes} B");

        view.ClearColorGrading();
        Assert(view.CurrentColorGrading == ColorGradingSettings.Default, "Expected reset to Default");
        view.SetColorGrading(in aces);
        view.ClearAll();
        Assert(view.CurrentColorGrading == ColorGradingSettings.Default, "Expected ClearAll to reset ColorGrading");
        Console.WriteLine("PASS engine color-grading (0 B steady-state alloc across 1,000 updates)");
    }

    private static void TestPbrDecalsHeadless()
    {
        var view = new HeadlessDecalView();
        byte[] px = { 128, 128, 255, 255 };
        var alb = view.UploadTextureRgba8(1u, 1u, px, false, DecalColorSpace.Srgb);
        var nrm = view.UploadTextureRgba8(1u, 1u, px, false, DecalColorSpace.Linear);
        var arm = view.UploadTextureRgba8(1u, 1u, px, false, DecalColorSpace.Linear);
        Assert(alb.IsValid && nrm.IsValid && arm.IsValid, "Expected valid PBR decal handles");

        view.DrawPbrQuad(Vector3.Zero, new Vector3(2f, 0.5f, 2f), 0.25f, DecalColor.White,
            roughness: 0.15f, metallic: 0.0f, albedoTexture: alb, normalTexture: nrm, armTexture: arm,
            receiverMask: DecalReceiverMask.Terrain, sortOrder: 3);
        Assert(view.PbrCount == 1 && view.PbrDecals[0].ReceiverMask == DecalReceiverMask.Terrain, "Expected PBR decal recorded");
        view.ClearPbr();
        Assert(view.PbrCount == 0, "Expected cleared PBR decals");

        bool threw = false;
        try
        {
            view.DrawPbrQuad(Vector3.Zero, Vector3.One, 0f, DecalColor.White, normalTexture: new DecalTextureHandle(9999u));
        }
        catch (ArgumentException) { threw = true; }
        Assert(threw, "Expected invalid normal texture handle to throw");

        // Warm backing list capacity then assert 0 B steady-state managed allocation across 1,000 submit+clear cycles.
        var decal = new PbrDecal(Vector3.Zero, Vector3.Zero, new Vector3(1f, 0.5f, 1f), DecalColor.White,
            Roughness: 0.25f, AlbedoTexture: alb, NormalTexture: nrm, ArmTexture: arm);
        view.DrawPbr(in decal);
        view.ClearPbr();
        long allocStart = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; ++i)
        {
            view.DrawPbr(in decal);
            view.ClearPbr();
        }
        long allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocStart;
        Assert(allocBytes == 0L, $"Expected 0 B steady-state alloc in HeadlessDecalView.DrawPbr/ClearPbr, got {allocBytes} B");
        Assert(view.ReleaseTexture(alb) && view.ReleaseTexture(nrm) && view.ReleaseTexture(arm), "Expected clean release");
        Console.WriteLine("PASS engine pbr-decals (136 B layout, 0 B steady-state alloc across 1,000 cycles)");
    }

    private static void TestVolumetricFogHeadless()
    {
        var view = new HeadlessLightView();
        Assert(view.CurrentVolumetricFog == VolumetricFogSettings.Off, "Expected VolumetricFog Off default");
        VolumetricFogSettings shafts = VolumetricFogSettings.SunShafts with
        {
            Density = 0.06f,
            GiContribution = 1.4f,
            AmbientEmissionRgb = new Vector3(0.01f, 0.02f, 0.03f),
        };
        view.SetVolumetricFog(in shafts);
        Assert(view.CurrentVolumetricFog.Enabled, "Expected Enabled");
        Assert(MathF.Abs(view.CurrentVolumetricFog.Density - 0.06f) < 1e-5f, "Expected Density 0.06");
        Assert(MathF.Abs(view.CurrentVolumetricFog.GiContribution - 1.4f) < 1e-5f, "Expected GiContribution 1.4");

        VolumetricFogSettings def = VolumetricFogSettings.Default;
        long allocStart = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; ++i)
        {
            view.SetVolumetricFog(in def);
        }
        long allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocStart;
        Assert(allocBytes == 0L, $"Expected 0 B steady-state alloc in HeadlessLightView.SetVolumetricFog, got {allocBytes} B");

        view.ClearVolumetricFog();
        Assert(view.CurrentVolumetricFog == VolumetricFogSettings.Off, "Expected reset to Off");
        view.SetVolumetricFog(in shafts);
        view.ClearAll();
        Assert(view.CurrentVolumetricFog == VolumetricFogSettings.Off, "Expected ClearAll to reset VolumetricFog");
        Console.WriteLine("PASS engine volumetric-fog (0 B steady-state alloc across 1,000 updates)");
    }

    private static void TestSkyAtmosphereHeadless()
    {
        var view = new HeadlessLightView();
        Assert(view.CurrentSkyAtmosphere == SkyAtmosphereSettings.Off, "Expected SkyAtmosphere Off default");
        SkyAtmosphereSettings dusk = SkyAtmosphereSettings.GoldenDusk with
        {
            DriveAmbientSh = true,
            CloudWindOffsetXZ = new Vector2(18.5f, -9.25f),
        };
        view.SetSkyAtmosphere(in dusk);
        Assert(view.CurrentSkyAtmosphere.Enabled && view.CurrentSkyAtmosphere.DriveAmbientSh, "Expected Dusk Enabled+SH");
        Assert(MathF.Abs(view.CurrentSkyAtmosphere.CloudWindOffsetXZ.X - 18.5f) < 1e-5f, "Expected WindOffsetX");

        SkyAtmosphereSettings clear = SkyAtmosphereSettings.ClearDay;
        SkyAtmosphereSettings storm = SkyAtmosphereSettings.StormOvercast;
        Assert(storm.CloudCoverage > clear.CloudCoverage, "Expected Storm higher cloud coverage than ClearDay");
        long allocStart = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; ++i)
        {
            SkyAtmosphereSettings drifted = clear with { CloudWindOffsetXZ = new Vector2(i * 0.25f, i * -0.1f) };
            view.SetSkyAtmosphere(in drifted);
        }
        long allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocStart;
        Assert(allocBytes == 0L, $"Expected 0 B steady-state alloc in HeadlessLightView.SetSkyAtmosphere, got {allocBytes} B");

        view.ClearSkyAtmosphere();
        Assert(view.CurrentSkyAtmosphere == SkyAtmosphereSettings.Off, "Expected reset to Off");
        view.SetSkyAtmosphere(in storm);
        view.ClearAll();
        Assert(view.CurrentSkyAtmosphere == SkyAtmosphereSettings.Off, "Expected ClearAll to reset SkyAtmosphere");
        Console.WriteLine("PASS engine sky-atmosphere (112 B layout, 0 B steady-state alloc across 1,000 updates)");
    }

    private static void TestSurfaceRealismHeadless()
    {
        var view = new HeadlessLightView();
        Assert(view.CurrentSurfaceRealism == SurfaceRealismSettings.Off, "Expected SurfaceRealism Off default");
        SurfaceRealismSettings dusk = SurfaceRealismSettings.GoldenDusk;
        SurfaceRealismSettings storm = SurfaceRealismSettings.StormRain;
        Assert(dusk.ShadowSoftnessTan > 0.0f && dusk.FoliageTranslucency > 0.5f && dusk.WaterRainIntensity == 0.0f,
            "Expected GoldenDusk PCSS+SSS without rain");
        Assert(storm.WaterRainIntensity > 1.0f && storm.ShadowSoftnessTan > dusk.ShadowSoftnessTan,
            "Expected StormRain active water ripples and soft storm penumbra");

        view.SetSurfaceRealism(in dusk);
        Assert(view.CurrentSurfaceRealism == dusk, "Expected GoldenDusk stored");

        long allocStart = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; ++i)
        {
            SurfaceRealismSettings s = storm with { WaterRainIntensity = 0.8f + (i % 10) * 0.05f };
            view.SetSurfaceRealism(in s);
        }
        long allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocStart;
        Assert(allocBytes == 0L, $"Expected 0 B steady-state alloc in HeadlessLightView.SetSurfaceRealism, got {allocBytes} B");

        view.ClearSurfaceRealism();
        Assert(view.CurrentSurfaceRealism == SurfaceRealismSettings.Off, "Expected reset to Off");
        view.SetSurfaceRealism(in storm);
        view.ClearAll();
        Assert(view.CurrentSurfaceRealism == SurfaceRealismSettings.Off, "Expected ClearAll to reset SurfaceRealism");
        Console.WriteLine("PASS engine surface-realism (24 B layout, 0 B steady-state alloc across 1,000 updates)");
    }

    private sealed class MockEmissiveWorld : IWorldView
    {
        public bool Exists(EntityGuid entity) => false;
        public TransformData GetTransform(EntityGuid entity) => TransformData.Identity;
        public void SetTransform(EntityGuid entity, TransformData transform) { }
    }
}
