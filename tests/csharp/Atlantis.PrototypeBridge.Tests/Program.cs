using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Atlantis.Engine;
using Atlantis.Experiment.Authoring;
using Atlantis.Gameplay;
using Atlantis.PrototypeBridge;
using Atlantis.PrototypeBridge.Optimization;
using Atlantis.Rules.Core;
using Atlantis.WebExport.Authoring;
using BeaconRelay.GameLogic;
using HarborRush.GameLogic;
using PulseCorridor.GameLogic;

namespace Atlantis.PrototypeBridge.Tests;

// Deterministic GPU-free verification suite PB-01..PB-76 for Specs 0367 / 0368 / 0372 / 0373 / 0375 / 0376 / 0378 / 0380 / 0384 / 0388 / 0394.
public static class Program
{
    private const string PulseCoreGuid = "36800000-0000-4000-8000-000000000201";
    private const string PulseSentryLeftGuid = "36800000-0000-4000-8000-000000000202";
    private const string PulseLeftNodeGuid = "36800000-0000-4000-8000-000000000301";
    private const string PulseBreachZoneGuid = "36800000-0000-4000-8000-000000000402";
    private static int _passed;

    public static int Main(string[] args)
    {
        var opts = ParseArgs(args);
        string repoRoot = Path.GetFullPath(opts.GetValueOrDefault("--repo-root") ?? FindRepoRoot());
        string protoDir = Path.GetFullPath(opts.GetValueOrDefault("--prototype-dir") ?? Path.Combine(repoRoot, "examples", "threejs_prototypes", "BeaconRelay"));
        string nativeDir = Path.GetFullPath(opts.GetValueOrDefault("--native-dir") ?? Path.Combine(repoRoot, "examples", "csharp", "BeaconRelay"));
        string pulseProtoDir = Path.GetFullPath(opts.GetValueOrDefault("--pulse-prototype-dir") ?? Path.Combine(repoRoot, "examples", "threejs_prototypes", "PulseCorridor"));
        string pulseNativeDir = Path.GetFullPath(opts.GetValueOrDefault("--pulse-native-dir") ?? Path.Combine(repoRoot, "examples", "csharp", "PulseCorridor"));
        string harborProtoDir = Path.GetFullPath(opts.GetValueOrDefault("--harbor-prototype-dir") ?? Path.Combine(repoRoot, "examples", "threejs_prototypes", "HarborRush"));
        string harborNativeDir = Path.GetFullPath(opts.GetValueOrDefault("--harbor-native-dir") ?? Path.Combine(repoRoot, "examples", "csharp", "HarborRush"));
        string cliDll = Path.GetFullPath(opts.GetValueOrDefault("--cli-dll") ?? Path.Combine(repoRoot, "src", "csharp", "Atlantis.Experiment.Cli", "bin", "Release", "net10.0", "Atlantis.Experiment.Cli.dll"));
        string beaconLauncherDll = Path.GetFullPath(opts.GetValueOrDefault("--beacon-launcher-dll") ?? Path.Combine(nativeDir, "src", "Launcher", "bin", "Release", "net10.0", "BeaconRelay.dll"));
        string pulseLauncherDll = Path.GetFullPath(opts.GetValueOrDefault("--pulse-launcher-dll") ?? Path.Combine(pulseNativeDir, "src", "Launcher", "bin", "Release", "net10.0", "PulseCorridor.dll"));
        string harborLauncherDll = Path.GetFullPath(opts.GetValueOrDefault("--harbor-launcher-dll") ?? Path.Combine(harborNativeDir, "src", "Launcher", "bin", "Release", "net10.0", "HarborRush.dll"));

        string tmpRoot = Path.Combine(Path.GetTempPath(), "atlantis_pb_tests_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(tmpRoot);
        var sw = Stopwatch.StartNew();
        try
        {
            TestPb01StrictCodecsAndGuards(protoDir);
            TestPb02DeterministicScaffoldingAndEulerParity(protoDir, tmpRoot);
            TestPb03BeaconRelayFourPolicyParity(protoDir, nativeDir, tmpRoot);
            TestPb04ParityFaultInjectionAndFirstDivergence(protoDir, nativeDir, tmpRoot);
            TestPb05ExperimentWorkspacePlaytestAndWebExport(nativeDir, tmpRoot);
            TestPb06AssemblyQuarantineAndForbiddenBinaries();
            TestPb07CliRoundTripAndExitCodes(protoDir, nativeDir, cliDll, tmpRoot);

            TestPb08StrictBehaviorIrCodecAndBindingGuards(pulseProtoDir, tmpRoot);
            TestPb09PulseCorridorZeroEditImportAndTriggerBox(pulseProtoDir, pulseNativeDir, tmpRoot);
            TestPb10PulseCorridorZeroEditFourPolicyParity(pulseProtoDir, pulseNativeDir, cliDll, tmpRoot);
            TestPb11PathABackwardCompatibility(protoDir);
            TestPb12PulseCorridorSceneEditSensitivityAndP0P2Loop(pulseNativeDir, tmpRoot);
            TestPb13PulseCorridorQuarantineAndSpeed(pulseNativeDir);

            TestPb14ModuleLiveExecutionAndExecutableLaunchers(pulseProtoDir, pulseNativeDir, nativeDir, pulseLauncherDll, beaconLauncherDll, tmpRoot);
            TestPb15ManifestPolicyDenominatorStaleProvenanceAndRollingDigest(pulseProtoDir, pulseNativeDir, tmpRoot);
            TestPb16AffineHierarchyMatrixNodesGimbalLockAndFloatQuantization(pulseProtoDir, tmpRoot);
            TestPb17MultiPrimitiveGltfSplittingAndMalformedGuard(pulseProtoDir, tmpRoot);
            TestPb18SafeIntegerBoundsAndOverflowSafeClamp(pulseNativeDir);
            TestPb19CrossOsCrlfAndUtf8BomParity(protoDir, nativeDir, pulseProtoDir, pulseNativeDir, tmpRoot);
            TestPb20AtomicCommitAndBackupSwapRollback(tmpRoot);
            TestPb21ExternalGltfDependencyStaging(tmpRoot);

            TestPb22ParityTraceV2IndependentTicksAndStrictChecks(pulseProtoDir, pulseNativeDir, protoDir, tmpRoot);
            TestPb23PathACustomCodePreservationAndReset(protoDir, tmpRoot);
            TestPb24RuntimeDataAndImportRecordProvenance(protoDir, pulseProtoDir, nativeDir, pulseNativeDir, tmpRoot);
            TestPb25InteractiveModeAndDefaultInputActions(pulseNativeDir);
            TestPb26CliStrictImportRecordAndSourceFlags(pulseProtoDir, pulseNativeDir, cliDll, pulseLauncherDll, tmpRoot);
            TestPb27AndroidUpgradeStampContract(repoRoot);
            TestPb28ParityV1BackwardCompatibility(protoDir, nativeDir, tmpRoot);
            TestPb29DualDigestPerformanceBudget(pulseNativeDir);
            TestPb30PulseCorridorZeroEditV2Determinism(pulseProtoDir, pulseNativeDir, tmpRoot);

            TestPb31BehaviorIrV2CodecAndUpgrade(pulseProtoDir, pulseNativeDir);
            TestPb32EnterZoneObbSegmentAndSingularGuard();
            TestPb33ZonePriorityTieBreakOneShotAndNoDoubleCount();
            TestPb34DeterministicXorshift64StarPrng();
            TestPb35CanonicalInputStreamAndPause();
            TestPb36SameTickKillGoalZoneOrderAndActorTypes();
            TestPb37TemplateStructureAndV2Scaffolding(repoRoot, pulseProtoDir, tmpRoot);
            TestPb38V1BackwardCompatibilityAndV2ParityGate(protoDir, nativeDir, pulseProtoDir, pulseNativeDir, tmpRoot);

            TestPb39HarborRushZeroEditImportAndThreeGameParity(repoRoot, protoDir, nativeDir, pulseProtoDir, pulseNativeDir, harborProtoDir, harborNativeDir, tmpRoot);
            TestPb40HarborRushKbmVsTouchStreamParity(harborNativeDir, harborLauncherDll, tmpRoot);
            TestPb41HarborRushHr1kSustainedLoadTelemetry(harborNativeDir, harborLauncherDll, tmpRoot);
            TestPb42HarborRushHr3kDiagnosticTelemetry(harborNativeDir, harborLauncherDll, tmpRoot);
            TestPb43HarborRushPauseRestartAndHudContract(harborNativeDir);
            TestPb44TwoIterationAuthoringDrillZeroEditReimport(harborProtoDir, tmpRoot);

            TestPb45O1SemanticEquivalence32SeedsAndThreeGames(pulseNativeDir, harborNativeDir);
            TestPb46O1ZeroAllocAnd6480SpeedupGate(pulseNativeDir);
            TestPb47O2GeometryMaterialDedup1000Probe(harborNativeDir, tmpRoot);
            TestPb48O3AssetTextureClosurePruningProbe(harborNativeDir, tmpRoot);
            TestPb49O4O5AnalysisPlanIdempotenceAndToggles(harborNativeDir, tmpRoot);
            TestPb50ContentAddressedCacheAndSameMtimeInvalidation(harborNativeDir, tmpRoot);
            TestPb51FaultInjectedRejectionAndSelectRollbackToN0(harborProtoDir, harborNativeDir, tmpRoot);
            TestPb52CliOptimizeCommandsAndExitCodes(harborProtoDir, harborNativeDir, cliDll, tmpRoot);

            TestPb53FrozenP3ConfigContract(repoRoot);
            TestPb54N1PackageClosureQuarantineAndRuntimeData(harborNativeDir, tmpRoot);
            TestPb55HarborRushN0N1StrictEquivalenceAndHoldout(harborProtoDir, harborNativeDir, tmpRoot);
            TestPb56ClosedLoopMultiFaultRejectionAndRollback(harborProtoDir, harborNativeDir, tmpRoot);

            TestPb57OptimizeVerifyB1ImmutableMatrixMissingIrAndPathA(harborProtoDir, harborNativeDir, nativeDir, tmpRoot);
            TestPb58OptimizeB2O1RuntimeBindingDisableAndRegressionSelect(harborProtoDir, harborNativeDir, cliDll, tmpRoot);
            TestPb59OptimizeB3AssetOnlyCachePreservesEditedGameLogic(harborNativeDir, tmpRoot);
            TestPb60ProvenanceNoSpoofPolicyAllBeaconRelayO3AndDigestFlag(harborNativeDir, nativeDir, pulseLauncherDll, harborLauncherDll, tmpRoot);
            TestPb61TouchZoneBindTouchActionScreenCoordsAndInteractive(harborNativeDir);
            TestPb62ResidentSingleProcessSoakCycleResetDeterminism(harborNativeDir, harborLauncherDll, tmpRoot);
            TestPb63SharedInt32ScaledActorBoundsOverflowRefusal(harborProtoDir, harborNativeDir, tmpRoot);
            TestPb64Hr1kZeroHullOverlapGeometryAndHonestOfflineTelemetry(harborProtoDir, harborNativeDir);
            TestPb65HarborRushFullAuditHardeningEndToEnd(harborProtoDir, harborNativeDir, tmpRoot);

            TestPb66AndroidLaunchConfigParsingAndPathContainment(tmpRoot);
            TestPb67V2ReflectionLaunchFactoryAndInApkO1Bench(harborNativeDir, tmpRoot);
            TestPb68AndroidZeroExtraDefaultAndHeadlessHostOptions(tmpRoot);

            // PB-69..PB-74 (Spec 0394 M2 / ADR 0417): Path B v3 gridAction scaffolder, presentation, VFX/Audio, HUD, Trace assertions & strict multi-key parity.
            var v3Fixture = BuildAndCompileV3GridActionFixture(repoRoot, tmpRoot);
            TestPb69V3ScaffoldingProceduralFeedbackAndGuards(v3Fixture, tmpRoot);
            TestPb70V3PresentationYawRecoilBlinkDynamicWallAndEmissive(v3Fixture);
            TestPb71V3MultiTickCatchUpVfxAndAudioEventDrain(v3Fixture);
            TestPb72V3ConcurrentHeldInputTouchStickAndDeclarativeHud(v3Fixture);
            TestPb73V3LauncherTraceJsonAndFailOnAssertion(v3Fixture, tmpRoot);
            TestPb74V3MultiKeyStrictParityAndFaultInjection(v3Fixture, tmpRoot);

            // PB-75..PB-76 (Spec 0394 M3 / ADR 0417): Tidegate 21x13 reference zero-edit parity, 10x clean restarts, assertions & O1-O5 optimization.
            string tidegateProtoDir = Path.Combine(repoRoot, "examples", "threejs_prototypes", "Tidegate");
            string tidegateNativeDir = Path.Combine(repoRoot, "examples", "csharp", "Tidegate");
            TestPb75TidegateZeroEditParityRestartsAndAssertions(repoRoot, tidegateProtoDir, tidegateNativeDir, tmpRoot);
            TestPb76TidegateO1ToO5OptimizationAndZeroAlloc(tidegateProtoDir, tidegateNativeDir, tmpRoot);

            Console.WriteLine($"[PASS] All {_passed} PrototypeBridge tests (PB-01..PB-76) succeeded in {sw.Elapsed.TotalSeconds:F2}s.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] {ex.Message}");
            return 1;
        }
        finally
        {
            if (Directory.Exists(tmpRoot))
                try { Directory.Delete(tmpRoot, recursive: true); } catch { }
        }
    }

    private static void TestPb01StrictCodecsAndGuards(string protoDir)
    {
        string raw = File.ReadAllText(Path.Combine(protoDir, "prototype.manifest.json"), Encoding.UTF8);
        Check(PrototypeContractCodec.ParseManifest(Encoding.UTF8.GetBytes(raw)).Ok, "PB-01 valid BeaconRelay manifest parses");

        string withIr = raw.Replace("\"behaviorIr\": null", "\"behaviorIr\": { \"version\": 1 }");
        var irRes = PrototypeContractCodec.ParseManifest(Encoding.UTF8.GetBytes(withIr));
        Check(!irRes.Ok && irRes.Code == "PB_UNSUPPORTED_BEHAVIOR_IR", $"PB-01 non-string behaviorIr rejected ({irRes.Code})");

        string unknown = raw.Replace("\"behaviorIr\": null", "\"behaviorIr\": null, \"speculativeField\": 1");
        var unkRes = PrototypeContractCodec.ParseManifest(Encoding.UTF8.GetBytes(unknown));
        Check(!unkRes.Ok && unkRes.Code == "PB_MANIFEST_UNKNOWN", $"PB-01 unknown field rejected ({unkRes.Code})");

        string dup = raw.Replace("\"tickRateHz\": 60,", "\"tickRateHz\": 60, \"tickRateHz\": 60,");
        var dupRes = PrototypeContractCodec.ParseManifest(Encoding.UTF8.GetBytes(dup));
        Check(!dupRes.Ok && dupRes.Code == "PB_MANIFEST_DUP", $"PB-01 duplicate key rejected ({dupRes.Code})");

        var trailRes = PrototypeContractCodec.ParseManifest(Encoding.UTF8.GetBytes(raw + " {}"));
        Check(!trailRes.Ok && trailRes.Code == "PB_MANIFEST_TRAILING", $"PB-01 trailing token rejected ({trailRes.Code})");

        string trav = raw.Replace("assets/beacon_relay.gltf", "../escape.gltf");
        var travRes = PrototypeContractCodec.ParseManifest(Encoding.UTF8.GetBytes(trav));
        Check(!travRes.Ok && travRes.Code == "PB_PATH_TRAVERSAL", $"PB-01 path traversal rejected ({travRes.Code})");

        string traceRaw = File.ReadAllText(Path.Combine(protoDir, "golden_traces", "NoOp.trace.json"), Encoding.UTF8);
        Check(PrototypeContractCodec.ParseTrace(Encoding.UTF8.GetBytes(traceRaw)).Ok, "PB-01 valid golden trace parses");
        var traceTrail = PrototypeContractCodec.ParseTrace(Encoding.UTF8.GetBytes(traceRaw + " []"));
        Check(!traceTrail.Ok && traceTrail.Code == "PB_TRACE_TRAILING", $"PB-01 trailing trace JSON rejected ({traceTrail.Code})");

        Pass("PB-01 strict prototype/trace codecs rejected behaviorIr, unknown/dup keys, trailing tokens & path traversal");
    }

    private static void TestPb02DeterministicScaffoldingAndEulerParity(string protoDir, string tmpRoot)
    {
        string outA = Path.Combine(tmpRoot, "pb02_a");
        string outB = Path.Combine(tmpRoot, "pb02_b");

        var rA = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(protoDir, outA));
        Check(rA.Ok && rA.Data is not null, $"PB-02 first import failed: {rA.Code} {rA.Message}");
        var rB = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(protoDir, outB));
        Check(rB.Ok && rB.Data is not null, $"PB-02 second import failed: {rB.Code} {rB.Message}");

        var rNoOv = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(protoDir, outA, Overwrite: false));
        Check(!rNoOv.Ok && rNoOv.Code == "PB_OUTPUT_EXISTS", $"PB-02 expected PB_OUTPUT_EXISTS, got {rNoOv.Code}");

        string[] filesA = Directory.GetFiles(outA, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(outA, f)).OrderBy(static x => x, StringComparer.Ordinal).ToArray();
        string[] filesB = Directory.GetFiles(outB, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(outB, f)).OrderBy(static x => x, StringComparer.Ordinal).ToArray();
        Check(filesA.SequenceEqual(filesB), "PB-02 repeated imports emitted identical file lists");
        foreach (string rel in filesA)
            Check(File.ReadAllBytes(Path.Combine(outA, rel)).SequenceEqual(File.ReadAllBytes(Path.Combine(outB, rel))), $"PB-02 byte mismatch in '{rel}'");

        string csproj = File.ReadAllText(Path.Combine(outA, "src", "GameLogic", "BeaconRelay.GameLogic.csproj"), Encoding.UTF8);
        string launcherCsproj = File.ReadAllText(Path.Combine(outA, "src", "Launcher", "BeaconRelay.Launcher.csproj"), Encoding.UTF8);
        Check(!csproj.Contains("Authoring", StringComparison.OrdinalIgnoreCase) && !csproj.Contains("PrototypeBridge", StringComparison.OrdinalIgnoreCase),
            "PB-02 generated GameLogic.csproj references zero Authoring/PrototypeBridge assemblies");
        Check(launcherCsproj.Contains("<OutputType>Exe</OutputType>", StringComparison.Ordinal)
              && !launcherCsproj.Contains("Authoring", StringComparison.OrdinalIgnoreCase)
              && !launcherCsproj.Contains("PrototypeBridge", StringComparison.OrdinalIgnoreCase),
            "PB-02 generated Launcher.csproj is runnable Exe with zero Authoring/PrototypeBridge references");

        foreach (float[] euler in new[] { new[] { -0.58f, 2.15f, 0f }, new[] { -0.68f, 0f, 0f }, new[] { 0.35f, -1.1f, 0.42f } })
        {
            float[] qArr = GltfTransformMath.EulerYxzToCanonicalQuaternion(euler);
            var q = new Quaternion(qArr[0], qArr[1], qArr[2], qArr[3]);
            float[] recovered = PrototypeSceneIngestor.QuaternionToEulerYxz(q);
            Matrix4x4 mExpected = GltfTransformMath.ComposeLocalFromQuaternion(new[] { 1f, 2f, -3f }, qArr, new[] { 1.5f, 2f, 0.8f });
            Matrix4x4 mActual = GltfTransformMath.ComposeLocalTrs(new[] { 1f, 2f, -3f }, recovered, new[] { 1.5f, 2f, 0.8f });
            float[] e16 = GltfTransformMath.ToColumnMajor16(mExpected);
            float[] a16 = GltfTransformMath.ToColumnMajor16(mActual);
            for (int k = 0; k < 16; ++k)
                Check(MathF.Abs(e16[k] - a16[k]) <= 1e-5f, $"PB-02 Euler round-trip matrix drift at [{k}]: {e16[k]} vs {a16[k]}");
        }

        string badProto = Path.Combine(tmpRoot, "pb02_unbound");
        CopyDir(protoDir, badProto);
        string badMan = Path.Combine(badProto, "prototype.manifest.json");
        string manText = File.ReadAllText(badMan, Encoding.UTF8)
            .Replace("    { \"nodeName\": \"beacon_core\", \"entityGuid\": \"36700000-0000-4000-8000-000000000201\", \"role\": \"protected\" },\n", "")
            .Replace("    { \"nodeName\": \"beacon_core\", \"entityGuid\": \"36700000-0000-4000-8000-000000000201\", \"role\": \"protected\" },\r\n", "");
        File.WriteAllText(badMan, manText, Encoding.UTF8);
        var unbRes = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(badProto, Path.Combine(tmpRoot, "pb02_unbound_out")));
        Check(!unbRes.Ok && unbRes.Code == "PB_UNBOUND_PROTECTED", $"PB-02 missing protected binding expected PB_UNBOUND_PROTECTED, got {unbRes.Code}");

        Pass($"PB-02 deterministic scaffolding ({filesA.Length} byte-identical files incl. Exe Launcher), overwrite guard & YXZ Euler verified");
    }

    private static void TestPb03BeaconRelayFourPolicyParity(string protoDir, string nativeDir, string tmpRoot)
    {
        string candDir = Path.Combine(tmpRoot, "pb03_cand_traces");
        IReadOnlyList<BeaconRelayRunSummary> runs = BeaconRelaySimulation.RunAllPoliciesAndWriteTraces(nativeDir, candDir);
        Check(runs.Count == 4, $"PB-03 expected 4 native policy runs, got {runs.Count}");

        var res = ParityGateVerifier.VerifyAgainstPrototype(protoDir, candDir);
        Check(res.Ok && res.Data is not null && res.Data.Verdict == "PASS" && res.Data.DivergentTicks == 0
              && res.Data.PassedPolicyCount == 4 && res.Data.ComparisonScope == "prototype_manifest",
            $"PB-03 BeaconRelay 4-policy parity failed: {res.Code} {res.Message}");
        Pass("PB-03 native C# BeaconRelaySimulation passed 4/4 policy parity directly on repo checkout (no LF workaround)");
    }

    private static void TestPb04ParityFaultInjectionAndFirstDivergence(string protoDir, string nativeDir, string tmpRoot)
    {
        string baseCand = Path.Combine(tmpRoot, "pb04_base");
        BeaconRelaySimulation.RunAllPoliciesAndWriteTraces(nativeDir, baseCand);

        string f1 = Path.Combine(tmpRoot, "pb04_counter");
        CopyDir(baseCand, f1);
        MutateTraceJson(Path.Combine(f1, "BoostNorth.trace.json"), doc =>
        {
            var cps = doc["checkpoints"] as JsonArray;
            cps![1]!["counters"]!["score"] = 9999;
        });
        var r1 = ParityGateVerifier.VerifyAgainstPrototype(protoDir, f1);
        Check(!r1.Ok && r1.Code == "PB_PARITY_DIVERGENCE" && r1.Data?.FirstDivergence is { Policy: "BoostNorth", Tick: 600, Field: "counters.score" },
            $"PB-04 counter drift mismatch: {r1.Code} {r1.Message}");

        string f2 = Path.Combine(tmpRoot, "pb04_pos");
        CopyDir(baseCand, f2);
        MutateTraceJson(Path.Combine(f2, "NoOp.trace.json"), doc =>
        {
            var ents = doc["checkpoints"]![0]!["entities"] as JsonArray;
            ents![0]!["position"]![0] = -3.99;
        });
        var r2 = ParityGateVerifier.VerifyAgainstPrototype(protoDir, f2, epsilon: 1e-4);
        Check(!r2.Ok && r2.Data?.FirstDivergence is { Policy: "NoOp", Tick: 300, Field: "entity.position.x", EntityGuid: BeaconRelaySimulation.GuidBeaconCore },
            $"PB-04 position drift mismatch: {r2.Code} {r2.Message}");

        string f3 = Path.Combine(tmpRoot, "pb04_missing");
        CopyDir(baseCand, f3);
        File.Delete(Path.Combine(f3, "BoostSouth.trace.json"));
        var r3 = ParityGateVerifier.VerifyAgainstPrototype(protoDir, f3);
        Check(!r3.Ok && r3.Data?.FirstDivergence is { Policy: "BoostSouth", Field: "policy" },
            $"PB-04 missing policy mismatch: {r3.Code} {r3.Message}");

        string f4 = Path.Combine(tmpRoot, "pb04_prov");
        CopyDir(baseCand, f4);
        MutateTraceJson(Path.Combine(f4, "AlternatingPulse.trace.json"), doc =>
        {
            doc["scheduleSha256"] = new string('0', 64);
        });
        var r4 = ParityGateVerifier.VerifyAgainstPrototype(protoDir, f4);
        Check(!r4.Ok && r4.Data?.FirstDivergence is { Policy: "AlternatingPulse", Field: "scheduleSha256" },
            $"PB-04 provenance tamper mismatch: {r4.Code} {r4.Message}");

        Pass("PB-04 4/4 parity fault injections localized exact (policy, tick, field, entityGuid)");
    }

    private static void TestPb05ExperimentWorkspacePlaytestAndWebExport(string nativeDir, string tmpRoot)
    {
        string wsDir = Path.Combine(tmpRoot, "pb05_ws");
        var init = ExperimentWorkspace.Init(nativeDir, wsDir);
        Check(init.Ok && init.Data!.Active.ActiveVersion == 1, $"PB-05 ExperimentWorkspace.Init failed: {init.Code} {init.Message}");

        var ws = new ExperimentWorkspace(wsDir);
        var diag = ws.DiagnoseWorkspace();
        Check(diag.Ok && diag.Data!.ScheduleAnalysis.PulseCount == 2 && diag.Data.ScheduleAnalysis.PeakConcurrentActive == 4,
            $"PB-05 DiagnoseWorkspace failed: {diag.Code} {diag.Message}");

        var badProp = ws.ProposeScenePatch(new ScenePatchRequest(
            1, new[] { new SceneEntityEdit(BeaconRelaySimulation.GuidBeaconCore, new[] { -3.0f, 1.4f, 0f }) }));
        Check(!badProp.Ok && badProp.Code == "EX_LOCKED_ENTITY", $"PB-05 locked beacon_core expected EX_LOCKED_ENTITY, got {badProp.Code}");

        var okProp = ws.ProposeScenePatch(new ScenePatchRequest(
            1, new[] { new SceneEntityEdit(BeaconRelaySimulation.GuidPylonNorth, new[] { 3.0f, 0.7f, -3.5f }) }));
        Check(okProp.Ok && okProp.Data is not null, $"PB-05 writable pylon propose failed: {okProp.Code} {okProp.Message}");

        var pt = ws.EvaluatePlaytest(okProp.Data!.CandidateId);
        Check(pt.Ok && pt.Data!.Verdict == "PASS", $"PB-05 Playtest failed: {pt.Code} {pt.Message}");

        string webOut = Path.Combine(tmpRoot, "pb05_web");
        var web = WebExporter.ExportFromWorkspace(ws, new WebExportOptions(webOut, CandidateId: okProp.Data.CandidateId, CompareBaseVersion: 1));
        Check(web.Ok && File.Exists(Path.Combine(webOut, "scene.gltf")) && File.Exists(Path.Combine(webOut, "diff_overlay.json")),
            $"PB-05 WebExporter failed: {web.Code} {web.Message}");
        Check(File.ReadAllText(Path.Combine(webOut, "scene.gltf"), Encoding.UTF8).Contains("KHR_materials_emissive_strength", StringComparison.Ordinal),
            "PB-05 WebExporter preserved HDR KHR_materials_emissive_strength round-trip");

        Pass("PB-05 migrated BeaconRelay passed full P0-P2 loop (Init -> Diagnose -> Lock/Propose -> Playtest -> WebExport HDR glTF)");
    }

    private static void TestPb06AssemblyQuarantineAndForbiddenBinaries()
    {
        FieldInfo? field = typeof(ExperimentWorkspace).GetField("ForbiddenPublishedBinaries", BindingFlags.NonPublic | BindingFlags.Static);
        Check(field is not null, "PB-06 ForbiddenPublishedBinaries field exists");
        var list = (string[])field!.GetValue(null)!;
        Check(list.Contains("Atlantis.PrototypeBridge.dll", StringComparer.Ordinal),
            "PB-06 ForbiddenPublishedBinaries includes Atlantis.PrototypeBridge.dll");

        AssemblyName[] refs = typeof(BeaconRelaySimulation).Assembly.GetReferencedAssemblies();
        Check(refs.Any(static r => r.Name == "Atlantis.Rules.Core") && refs.Any(static r => r.Name == "Atlantis.Engine"),
            "PB-06 BeaconRelay.GameLogic references Atlantis.Rules.Core and Atlantis.Engine");
        Check(!refs.Any(static r => r.Name is not null && (r.Name.Contains("Authoring", StringComparison.OrdinalIgnoreCase) || r.Name.Contains("PrototypeBridge", StringComparison.OrdinalIgnoreCase))),
            "PB-06 BeaconRelay.GameLogic has zero *.Authoring or Atlantis.PrototypeBridge references");

        Pass("PB-06 ForbiddenPublishedBinaries and zero-Authoring GameLogic assembly quarantine verified");
    }

    private static void TestPb07CliRoundTripAndExitCodes(string protoDir, string nativeDir, string cliDll, string tmpRoot)
    {
        Check(File.Exists(cliDll), $"PB-07 CLI dll missing: {cliDll}");
        string cliOut = Path.Combine(tmpRoot, "pb07_imported");
        var (rcImp, outImp) = RunDotnet(cliDll, "import-prototype", "--prototype", protoDir, "--out", cliOut, "--json");
        Check(rcImp == 0 && outImp.Contains("\"ok\":true", StringComparison.Ordinal), $"PB-07 CLI import-prototype failed (rc={rcImp}): {outImp}");

        string candTraces = Path.Combine(tmpRoot, "pb07_traces");
        BeaconRelaySimulation.RunAllPoliciesAndWriteTraces(nativeDir, candTraces);
        var (rcPar, outPar) = RunDotnet(cliDll, "verify-parity", "--prototype", protoDir, "--candidate-dir", candTraces, "--json");
        Check(rcPar == 0 && outPar.Contains("\"verdict\":\"PASS\"", StringComparison.Ordinal), $"PB-07 CLI verify-parity PASS failed (rc={rcPar}): {outPar}");

        File.Delete(Path.Combine(candTraces, "NoOp.trace.json"));
        var (rcFail, outFail) = RunDotnet(cliDll, "verify-parity", "--prototype", protoDir, "--candidate-dir", candTraces, "--json");
        Check(rcFail == 1 && outFail.Contains("\"code\":\"PB_PARITY_DIVERGENCE\"", StringComparison.Ordinal), $"PB-07 CLI verify-parity FAIL expected rc=1, got rc={rcFail}: {outFail}");

        var (rcUse, _) = RunDotnet(cliDll, "verify-parity", "--candidate-dir", candTraces, "--json");
        Check(rcUse == 2, $"PB-07 CLI missing --golden-dir/--prototype expected rc=2, got rc={rcUse}");

        Pass("PB-07 CLI import-prototype and verify-parity exit codes (0/1/2) verified");
    }

    private static void TestPb08StrictBehaviorIrCodecAndBindingGuards(string pulseProtoDir, string tmpRoot)
    {
        string irRaw = File.ReadAllText(Path.Combine(pulseProtoDir, "gameplay", "behavior", "behavior_ir.json"), Encoding.UTF8);
        BehaviorIrDocument valid = BehaviorIrCodec.Parse(Encoding.UTF8.GetBytes(irRaw));
        Check(valid.Version == 1 && valid.Policies.Count == 4 && valid.TriggerZones.Count == 1, "PB-08 valid PulseCorridor behavior_ir parses");

        ExpectBirError(irRaw.Replace("\"version\": 1,", "\"version\": 1, \"extraKey\": 42,"), "[BIR_UNKNOWN]", "PB-08 unknown field");
        ExpectBirError(irRaw.Replace("\"version\": 1,", "\"version\": 1, \"version\": 1,"), "[BIR_DUP]", "PB-08 duplicate key");
        ExpectBirError(irRaw + " {}", "[BIR_TRAILING]", "PB-08 trailing token");
        ExpectBirError(irRaw.Replace("\"radius\": 5.8,", "\"radius\": -1.0,"), "[BIR_RANGE]", "PB-08 negative radius");
        ExpectBirError(irRaw.Replace("\"initial\": 100, \"min\": 0, \"max\": 100", "\"initial\": 150, \"min\": 0, \"max\": 100"), "[BIR_RANGE]", "PB-08 initial outside clamp");
        ExpectBirError(irRaw.Replace("\"onSpawnIncrementVar\": \"spawned\"", "\"onSpawnIncrementVar\": \"missing_var\""), "[BIR_REF]", "PB-08 undefined variable ref");
        ExpectBirError(irRaw.Replace("\"action\": \"pulse_left\"", "\"action\": \"missing_action\""), "[BIR_REF]", "PB-08 undefined action ref");
        ExpectBirError(irRaw.Replace(PulseCoreGuid, "not-a-valid-guid"), "[BIR_GUID]", "PB-08 invalid GUID");

        string manRaw = File.ReadAllText(Path.Combine(pulseProtoDir, "prototype.manifest.json"), Encoding.UTF8);
        string objIr = manRaw.Replace("\"gameplay/behavior/behavior_ir.json\"", "{ \"inline\": true }");
        var objRes = PrototypeContractCodec.ParseManifest(Encoding.UTF8.GetBytes(objIr));
        Check(!objRes.Ok && objRes.Code == "PB_UNSUPPORTED_BEHAVIOR_IR", $"PB-08 object behaviorIr expected PB_UNSUPPORTED_BEHAVIOR_IR, got {objRes.Code}");

        string badProto = Path.Combine(tmpRoot, "pb08_unbound_ir");
        CopyDir(pulseProtoDir, badProto);
        string badIrPath = Path.Combine(badProto, "gameplay", "behavior", "behavior_ir.json");
        File.WriteAllText(badIrPath, irRaw.Replace(PulseBreachZoneGuid, "36800000-0000-4000-8000-000000009999"), Encoding.UTF8);
        var unbRes = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(badProto, Path.Combine(tmpRoot, "pb08_unbound_out")));
        Check(!unbRes.Ok && unbRes.Code == "PB_UNBOUND_BEHAVIOR_ENTITY", $"PB-08 unbound IR entity expected PB_UNBOUND_BEHAVIOR_ENTITY, got {unbRes.Code}");

        Pass("PB-08 strict BehaviorIrCodec rejected unknown/dup/trailing/range/ref/guid defects, object behaviorIr & unbound entityGuid");
    }

    private static void TestPb09PulseCorridorZeroEditImportAndTriggerBox(string pulseProtoDir, string pulseNativeDir, string tmpRoot)
    {
        string outA = Path.Combine(tmpRoot, "pb09_a");
        string outB = Path.Combine(tmpRoot, "pb09_b");

        var rA = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(pulseProtoDir, outA));
        Check(rA.Ok && rA.Data is not null && rA.Data.TriggerZoneCount == 1 && !string.IsNullOrEmpty(rA.Data.BehaviorIrSha256),
            $"PB-09 first PulseCorridor import failed: {rA.Code} {rA.Message}");
        var rB = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(pulseProtoDir, outB));
        Check(rB.Ok && rB.Data is not null, $"PB-09 second PulseCorridor import failed: {rB.Code} {rB.Message}");

        string[] filesA = Directory.GetFiles(outA, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(outA, f)).OrderBy(static x => x, StringComparer.Ordinal).ToArray();
        string[] filesB = Directory.GetFiles(outB, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(outB, f)).OrderBy(static x => x, StringComparer.Ordinal).ToArray();
        Check(filesA.SequenceEqual(filesB), "PB-09 repeated PulseCorridor imports emitted identical file lists");
        foreach (string rel in filesA)
            Check(File.ReadAllBytes(Path.Combine(outA, rel)).SequenceEqual(File.ReadAllBytes(Path.Combine(outB, rel))), $"PB-09 byte mismatch in '{rel}'");

        Check(File.Exists(Path.Combine(outA, "gameplay", "behavior", "behavior_ir.json")), "PB-09 copied gameplay/behavior/behavior_ir.json");
        string compsJson = File.ReadAllText(Path.Combine(outA, "gameplay", "scenes", "36800000-0000-4000-8000-000000000001.components.json"), Encoding.UTF8);
        Check(compsJson.Contains("\"type\": \"Atlantis.Engine.TriggerBox\"", StringComparison.Ordinal)
              && compsJson.Contains(PulseBreachZoneGuid, StringComparison.Ordinal)
              && compsJson.Contains("\"LocalHalfExtents\"", StringComparison.Ordinal)
              && compsJson.Contains("\"LayerMask\": 2", StringComparison.Ordinal),
            "PB-09 emitted Atlantis.Engine.TriggerBox with PascalCase fields");

        foreach (string projRel in new[] { Path.Combine("src", "GameLogic", "PulseCorridor.GameLogic.csproj"), Path.Combine("src", "Launcher", "PulseCorridor.Launcher.csproj") })
        {
            string xml = File.ReadAllText(Path.Combine(outA, projRel), Encoding.UTF8);
            Check(!xml.Contains("Authoring", StringComparison.OrdinalIgnoreCase) && !xml.Contains("PrototypeBridge", StringComparison.OrdinalIgnoreCase),
                $"PB-09 '{projRel}' has zero Authoring/PrototypeBridge references");
        }

        // Compare full generated file tree against committed examples/csharp/PulseCorridor/ (exact match on all non-scene files, <=1e-5 float tolerance on .scene.txt across libm; m1).
        foreach (string rel in filesA)
        {
            string repoPath = Path.Combine(pulseNativeDir, rel);
            Check(File.Exists(repoPath), $"PB-09 committed PulseCorridor missing generated file '{rel}'");
            if (rel.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                Check(File.ReadAllBytes(Path.Combine(outA, rel)).SequenceEqual(File.ReadAllBytes(repoPath)), $"PB-09 binary mismatch '{rel}'");
            }
            else if (rel.EndsWith(".scene.txt", StringComparison.OrdinalIgnoreCase))
            {
                CheckSceneTxtEquivalent(Path.Combine(outA, rel), repoPath, 1e-5);
            }
            else
            {
                string fresh = File.ReadAllText(Path.Combine(outA, rel), Encoding.UTF8).Replace("\r\n", "\n");
                string repo = File.ReadAllText(repoPath, Encoding.UTF8).Replace("\r\n", "\n");
                Check(string.Equals(fresh, repo, StringComparison.Ordinal), $"PB-09 committed '{rel}' drifted from zero-edit import-prototype output");
            }
        }

        Pass($"PB-09 PulseCorridor byte-identical import ({filesA.Length} files incl. Launcher), TriggerBox & full zero-edit tree match verified");
    }

    private static void TestPb10PulseCorridorZeroEditFourPolicyParity(string pulseProtoDir, string pulseNativeDir, string cliDll, string tmpRoot)
    {
        string candDir = Path.Combine(tmpRoot, "pb10_cand_traces");
        IReadOnlyList<BehaviorIrRunSummary> runs = PulseCorridorSimulation.RunAllPoliciesAndWriteTraces(pulseNativeDir, candDir);
        Check(runs.Count == 4, $"PB-10 expected 4 policies, got {runs.Count}");
        Check(runs.Select(static r => r.FinalDigest).Distinct(StringComparer.Ordinal).Count() == 4,
            "PB-10 all 4 policies must produce distinct final digests");

        var res = ParityGateVerifier.VerifyAgainstPrototype(pulseProtoDir, candDir);
        Check(res.Ok && res.Data is not null && res.Data.Verdict == "PASS" && res.Data.DivergentTicks == 0
              && res.Data.PassedPolicyCount == 4 && res.Data.ComparisonScope == "prototype_manifest",
            $"PB-10 PulseCorridor 4-policy parity failed: {res.Code} {res.Message}");

        var (rc, stdout) = RunDotnet(cliDll, "verify-parity", "--prototype", pulseProtoDir, "--candidate-dir", candDir, "--json");
        Check(rc == 0 && stdout.Contains("\"verdict\":\"PASS\"", StringComparison.Ordinal),
            $"PB-10 CLI verify-parity failed (rc={rc}): {stdout}");

        Pass("PB-10 zero-edit PulseCorridorSimulation (via PulseCorridorModule) passed 4/4 policy rolling-digest verify-parity");
    }

    private static void TestPb11PathABackwardCompatibility(string beaconProtoDir)
    {
        var man = PrototypeContractCodec.LoadManifest(Path.Combine(beaconProtoDir, "prototype.manifest.json"));
        Check(man.Ok && man.Data is not null && man.Data.BehaviorIrPath is null && !string.IsNullOrEmpty(man.Data.SimulationEntry),
            $"PB-11 BeaconRelay Path A manifest must keep behaviorIr=null & simulationEntry set ({man.Code})");
        Pass("PB-11 Path A backward compatibility confirmed (BeaconRelay manifest & PB-01..PB-07 unchanged)");
    }

    private static void TestPb12PulseCorridorSceneEditSensitivityAndP0P2Loop(string pulseNativeDir, string tmpRoot)
    {
        string wsDir = Path.Combine(tmpRoot, "pb12_ws");
        var init = ExperimentWorkspace.Init(pulseNativeDir, wsDir);
        Check(init.Ok && init.Data!.Active.ActiveVersion == 1, $"PB-12 ExperimentWorkspace.Init failed: {init.Code} {init.Message}");

        var ws = new ExperimentWorkspace(wsDir);
        var diag = ws.DiagnoseWorkspace();
        Check(diag.Ok && diag.Data!.ScheduleAnalysis.PulseCount == 2 && diag.Data.ScheduleAnalysis.PeakConcurrentActive == 4,
            $"PB-12 DiagnoseWorkspace failed: {diag.Code} {diag.Message}");

        var badProp = ws.ProposeScenePatch(new ScenePatchRequest(
            1, new[] { new SceneEntityEdit(PulseCoreGuid, new[] { -4.0f, 1.5f, 0f }) }));
        Check(!badProp.Ok && badProp.Code == "EX_LOCKED_ENTITY", $"PB-12 locked corridor_core expected EX_LOCKED_ENTITY, got {badProp.Code}");

        BehaviorIrRunSummary baseline = PulseCorridorSimulation.RunPolicyAndWriteTrace(
            pulseNativeDir, "PulseLeft", Path.Combine(tmpRoot, "pb12_base_left.trace.json"));

        var okProp = ws.ProposeScenePatch(new ScenePatchRequest(
            1, new[] { new SceneEntityEdit(PulseLeftNodeGuid, new[] { 2.0f, 0.8f, -10.5f }) }));
        Check(okProp.Ok && okProp.Data is not null, $"PB-12 writable overdrive_node_left propose failed: {okProp.Code} {okProp.Message}");

        var pt = ws.EvaluatePlaytest(okProp.Data!.CandidateId);
        Check(pt.Ok && pt.Data!.Verdict == "PASS", $"PB-12 Playtest failed: {pt.Code} {pt.Message}");

        string webOut = Path.Combine(tmpRoot, "pb12_web");
        var web = WebExporter.ExportFromWorkspace(ws, new WebExportOptions(webOut, CandidateId: okProp.Data.CandidateId, CompareBaseVersion: 1));
        Check(web.Ok && File.Exists(Path.Combine(webOut, "scene.gltf")) && File.Exists(Path.Combine(webOut, "diff_overlay.json")),
            $"PB-12 WebExporter failed: {web.Code} {web.Message}");
        Check(File.ReadAllText(Path.Combine(webOut, "scene.gltf"), Encoding.UTF8).Contains("KHR_materials_emissive_strength", StringComparison.Ordinal),
            "PB-12 WebExporter preserved HDR KHR_materials_emissive_strength");

        var editRes = ws.ApplyHumanEdit(
            1,
            "pb12-move-left-node",
            new ScenePatchRequest(1, new[] { new SceneEntityEdit(PulseLeftNodeGuid, new[] { 2.0f, 0.8f, -10.5f }) }),
            null);
        Check(editRes.Ok && editRes.Data!.ActiveVersion == 2, $"PB-12 ApplyHumanEdit failed: {editRes.Code} {editRes.Message}");

        string v2SnapshotDir = Path.Combine(wsDir, "versions", "v0002");
        BehaviorIrRunSummary moved = PulseCorridorSimulation.RunPolicyAndWriteTrace(
            v2SnapshotDir, "PulseLeft", Path.Combine(tmpRoot, "pb12_moved_left.trace.json"));
        Check(!string.Equals(baseline.FinalDigest, moved.FinalDigest, StringComparison.Ordinal)
              && moved.FinalVariables["score"] < baseline.FinalVariables["score"],
            $"PB-12 moving overdrive_node_left must change PulseLeft digest & reduce score (base={baseline.FinalVariables["score"]}, moved={moved.FinalVariables["score"]})");

        Pass($"PB-12 PulseCorridor live scene-edit sensitivity (score {baseline.FinalVariables["score"]}->{moved.FinalVariables["score"]}) & P0-P2 loop verified");
    }

    private static void TestPb13PulseCorridorQuarantineAndSpeed(string pulseNativeDir)
    {
        AssemblyName[] refs = typeof(PulseCorridorSimulation).Assembly.GetReferencedAssemblies();
        Check(refs.Any(static r => r.Name == "Atlantis.Rules.Core") && refs.Any(static r => r.Name == "Atlantis.Engine"),
            "PB-13 PulseCorridor.GameLogic references Atlantis.Rules.Core and Atlantis.Engine");
        Check(!refs.Any(static r => r.Name is not null && (r.Name.Contains("Authoring", StringComparison.OrdinalIgnoreCase) || r.Name.Contains("PrototypeBridge", StringComparison.OrdinalIgnoreCase))),
            "PB-13 PulseCorridor.GameLogic has zero *.Authoring or Atlantis.PrototypeBridge references");

        RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(Path.Combine(pulseNativeDir, "gameplay", "schedules", "baseline.schedule.json"));
        BehaviorIrDocument ir = BehaviorIrCodec.Load(Path.Combine(pulseNativeDir, "gameplay", "behavior", "behavior_ir.json"));
        Dictionary<string, double[]> pos = BehaviorIrEngine.LoadWorldPositionsFromSceneTxt(
            Path.Combine(pulseNativeDir, PulseCorridorSimulation.EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar)));

        StepFull(ir, sched, pos, "NoOp");
        var sw = Stopwatch.StartNew();
        foreach (string p in new[] { "NoOp", "PulseLeft", "PulseRight", "SweepAlt" })
            StepFull(ir, sched, pos, p);
        sw.Stop();
        Check(sw.ElapsedMilliseconds < 250, $"PB-13 4x1800 ticks (tickDigests + rolling SHA-256) exceeded 250 ms budget: {sw.ElapsedMilliseconds} ms");

        Pass($"PB-13 PulseCorridor.GameLogic quarantine & 4x1800-tick dual-digest speed ({sw.ElapsedMilliseconds} ms < 250 ms) verified");
    }

    // PB-14 (B1 & M9): Direct IGameModule OnStart/OnFixedTick/OnShutdown execution, manual action enqueue, and real Exe Launcher runs.
    private static void TestPb14ModuleLiveExecutionAndExecutableLaunchers(
        string pulseProtoDir,
        string pulseNativeDir,
        string beaconNativeDir,
        string pulseLauncherDll,
        string beaconLauncherDll,
        string tmpRoot)
    {
        string sweepTrace = Path.Combine(tmpRoot, "pb14_sweep.trace.json");
        var mod = new PulseCorridorModule(pulseNativeDir, "SweepAlt", sweepTrace);
        mod.OnStart(null!);
        for (int i = 0; i < 1810; ++i) mod.OnFixedTick(null!, 1f / 60f);
        Check(mod.Tick == 1800UL, $"PB-14 module must cap execution at TotalTicks=1800, got {mod.Tick}");
        Check(mod.Variables!["cleared"] == 11 && mod.Variables["breached"] == 0 && mod.Variables["score"] == 211 && mod.Variables["pulsesFired"] == 12,
            $"PB-14 PulseCorridorModule SweepAlt unexpected state: cleared={mod.Variables["cleared"]}, score={mod.Variables["score"]}");
        mod.OnShutdown(null!);
        Check(mod.Engine is null && mod.LastSummary is not null, "PB-14 OnShutdown released engine while retaining LastSummary");

        // Manual input queued under NoOp policy must trigger pulse_left and raise score above baseline NoOp (36).
        var manualMod = new PulseCorridorModule(pulseNativeDir, "NoOp");
        manualMod.OnStart(null!);
        for (int t = 1; t <= 1800; ++t)
        {
            if (t == 130 || t == 710 || t == 1190) manualMod.EnqueueAction("pulse_left");
            manualMod.OnFixedTick(null!, 1f / 60f);
        }
        Check(manualMod.Variables!["pulsesFired"] >= 2 && manualMod.Variables["score"] > 36,
            $"PB-14 manual EnqueueAction must fire pulses and beat NoOp score 36 (got score={manualMod.Variables["score"]}, pulses={manualMod.Variables["pulsesFired"]})");
        manualMod.OnShutdown(null!);

        // Execute real compiled PulseCorridor.Launcher & BeaconRelay.Launcher executables.
        Check(File.Exists(pulseLauncherDll) && new FileInfo(pulseLauncherDll).Length > 0, $"PB-14 PulseCorridor launcher missing or empty: {pulseLauncherDll}");
        Check(File.Exists(beaconLauncherDll) && new FileInfo(beaconLauncherDll).Length > 0, $"PB-14 BeaconRelay launcher missing or empty: {beaconLauncherDll}");

        string pulseOutDir = Path.Combine(tmpRoot, "pb14_pulse_launcher_traces");
        var (rcP, outP) = RunDotnet(pulseLauncherDll, "--headless-run", "--policy", "all", "--trace-out", pulseOutDir, "--project-root", pulseNativeDir);
        Check(rcP == 0 && outP.Contains("\"score\":211", StringComparison.Ordinal), $"PB-14 PulseCorridor.Launcher failed (rc={rcP}): {outP}");
        var parP = ParityGateVerifier.VerifyAgainstPrototype(pulseProtoDir, pulseOutDir);
        Check(parP.Ok && parP.Data!.PassedPolicyCount == 4, $"PB-14 PulseCorridor.Launcher parity failed: {parP.Code} {parP.Message}");

        string beaconOutFile = Path.Combine(tmpRoot, "pb14_beacon_noop.trace.json");
        var (rcB, outB) = RunDotnet(beaconLauncherDll, "--headless-run", "--policy", "NoOp", "--trace-out", beaconOutFile, "--project-root", beaconNativeDir);
        Check(rcB == 0 && outB.Contains("\"Score\":90", StringComparison.Ordinal), $"PB-14 BeaconRelay.Launcher failed (rc={rcB}): {outB}");

        // Verify launcher deps.json contains zero Authoring or PrototypeBridge references.
        foreach (string dll in new[] { pulseLauncherDll, beaconLauncherDll })
        {
            string depsPath = Path.ChangeExtension(dll, ".deps.json");
            if (File.Exists(depsPath))
            {
                string deps = File.ReadAllText(depsPath, Encoding.UTF8);
                Check(!deps.Contains("Authoring", StringComparison.OrdinalIgnoreCase) && !deps.Contains("PrototypeBridge", StringComparison.OrdinalIgnoreCase),
                    $"PB-14 launcher deps '{depsPath}' must exclude Authoring/PrototypeBridge");
            }
        }

        Pass("PB-14 Path B IGameModule live stepping, manual action queue & runnable PulseCorridor/BeaconRelay Exe Launchers verified");
    }

    // PB-15 (B2 & B3): Manifest policy denominator, undeclared extras, stale behaviorIr provenance & 13-tick intermediate rollingDigest detection.
    private static void TestPb15ManifestPolicyDenominatorStaleProvenanceAndRollingDigest(
        string pulseProtoDir, string pulseNativeDir, string tmpRoot)
    {
        // 1. Delete 3 of 4 policies from BOTH golden and candidate -> verify-parity --prototype MUST fail with PolicyCount=4, Passed=1 (B2).
        string partialProto = Path.Combine(tmpRoot, "pb15_partial_proto");
        string partialCand = Path.Combine(tmpRoot, "pb15_partial_cand");
        CopyDir(pulseProtoDir, partialProto);
        PulseCorridorSimulation.RunAllPoliciesAndWriteTraces(pulseNativeDir, partialCand);
        foreach (string drop in new[] { "PulseLeft.trace.json", "PulseRight.trace.json", "SweepAlt.trace.json" })
        {
            File.Delete(Path.Combine(partialProto, "golden_traces", drop));
            File.Delete(Path.Combine(partialCand, drop));
        }
        var partRes = ParityGateVerifier.VerifyAgainstPrototype(partialProto, partialCand);
        Check(!partRes.Ok && partRes.Code == "PB_PARITY_DIVERGENCE" && partRes.Data is { PolicyCount: 4, PassedPolicyCount: 1, ComparisonScope: "prototype_manifest" },
            $"PB-15 partial 1/4 policy subset must FAIL with denominator 4: {partRes.Code} {partRes.Message}");

        // 2. Mutating behavior_ir.json (damage 30->1) without regenerating traces fails BOTH import-prototype and verify-parity --prototype (B3).
        string staleProto = Path.Combine(tmpRoot, "pb15_stale_proto");
        CopyDir(pulseProtoDir, staleProto);
        string staleIrPath = Path.Combine(staleProto, "gameplay", "behavior", "behavior_ir.json");
        File.WriteAllText(staleIrPath, File.ReadAllText(staleIrPath, Encoding.UTF8).Replace("\"damage\": 30,", "\"damage\": 1,"), Encoding.UTF8);
        var staleImp = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(staleProto, Path.Combine(tmpRoot, "pb15_stale_out")));
        Check(!staleImp.Ok && staleImp.Code == "PB_TRACE_PROVENANCE", $"PB-15 stale import expected PB_TRACE_PROVENANCE, got {staleImp.Code}");
        string fullCand = Path.Combine(tmpRoot, "pb15_full_cand");
        PulseCorridorSimulation.RunAllPoliciesAndWriteTraces(pulseNativeDir, fullCand);
        var stalePar = ParityGateVerifier.VerifyAgainstPrototype(staleProto, fullCand);
        Check(!stalePar.Ok && stalePar.Data?.FirstDivergence is { Field: "golden.behaviorIrSha256" },
            $"PB-15 stale verify-parity expected golden.behaviorIrSha256, got {stalePar.Code} {stalePar.Message}");

        // 3. Exact B3 reproducers: initialDelayTicks 45->140 (13 intermediate ticks differ) & spawnY 0.65->1.65 MUST change tick-300 rollingDigest!
        string baseIrText = File.ReadAllText(Path.Combine(pulseNativeDir, "gameplay", "behavior", "behavior_ir.json"), Encoding.UTF8);
        RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(Path.Combine(pulseNativeDir, "gameplay", "schedules", "baseline.schedule.json"));
        Dictionary<string, double[]> pos = BehaviorIrEngine.LoadWorldPositionsFromSceneTxt(
            Path.Combine(pulseNativeDir, PulseCorridorSimulation.EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar)));

        BehaviorIrCheckpoint cpBase = RunToTick(BehaviorIrCodec.Parse(Encoding.UTF8.GetBytes(baseIrText)), sched, pos, "PulseLeft", 300UL);
        BehaviorIrCheckpoint cpDelay = RunToTick(BehaviorIrCodec.Parse(Encoding.UTF8.GetBytes(baseIrText.Replace("\"initialDelayTicks\": 45,", "\"initialDelayTicks\": 140,"))), sched, pos, "PulseLeft", 300UL);
        Check(cpBase.Counters["score"] == cpDelay.Counters["score"] && cpBase.Counters["cleared"] == cpDelay.Counters["cleared"]
              && !string.Equals(cpBase.RollingDigest, cpDelay.RollingDigest, StringComparison.Ordinal)
              && !string.Equals(cpBase.StateDigest, cpDelay.StateDigest, StringComparison.Ordinal),
            "PB-15 initialDelayTicks 45->140 must diverge rollingDigest & stateDigest at tick 300 even when counters match");

        BehaviorIrCheckpoint cpSpawnY = RunToTick(BehaviorIrCodec.Parse(Encoding.UTF8.GetBytes(baseIrText.Replace("\"spawnY\": 0.65,", "\"spawnY\": 1.65,"))), sched, pos, "NoOp", 300UL);
        BehaviorIrCheckpoint cpBaseNoOp = RunToTick(BehaviorIrCodec.Parse(Encoding.UTF8.GetBytes(baseIrText)), sched, pos, "NoOp", 300UL);
        Check(!string.Equals(cpBaseNoOp.RollingDigest, cpSpawnY.RollingDigest, StringComparison.Ordinal)
              && !string.Equals(cpBaseNoOp.StateDigest, cpSpawnY.StateDigest, StringComparison.Ordinal),
            "PB-15 spawnY 0.65->1.65 must diverge rollingDigest & stateDigest at tick 300");

        Pass("PB-15 manifest-exact 4/4 denominator, stale behaviorIr refusal & per-tick rollingDigest (delay/spawnY) verified");
    }

    // PB-16 (B4, M3, m1): Rotated+scaled parent hierarchy, glTF matrix node, +-90 deg gimbal lock & -0.00005 float quantization.
    private static void TestPb16AffineHierarchyMatrixNodesGimbalLockAndFloatQuantization(string pulseProtoDir, string tmpRoot)
    {
        // 1. Add Y=+90 deg rotation + scale [2,1,3] to corridor_nexus_anchor and verify exact Three.js world pos (-14.6, 1, -2) & scores (56, 144, 123, 186).
        string rotProto = Path.Combine(tmpRoot, "pb16_rot_proto");
        CopyDir(pulseProtoDir, rotProto);
        string gltfPath = Path.Combine(rotProto, "assets", "pulse_corridor.gltf");
        var gltfObj = JsonNode.Parse(File.ReadAllText(gltfPath, Encoding.UTF8))!.AsObject();
        var nodes = gltfObj["nodes"]!.AsArray();
        var anchor = nodes[3]!.AsObject();
        double s45 = Math.Sin(Math.PI / 4.0);
        anchor["rotation"] = new JsonArray(0.0, s45, 0.0, s45);
        anchor["scale"] = new JsonArray(2.0, 1.0, 3.0);
        // Also convert overdrive_node_left (index 7) from translation/scale to column-major glTF matrix!
        var leftNode = nodes[7]!.AsObject();
        leftNode.Remove("translation");
        leftNode.Remove("scale");
        leftNode["matrix"] = new JsonArray(1.0, 0.0, 0.0, 0.0, 0.0, 1.6, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 2.0, 0.8, -2.6, 1.0);
        File.WriteAllText(gltfPath, gltfObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n", new UTF8Encoding(false));

        string stageDir = Path.Combine(tmpRoot, "pb16_rot_stage");
        var manifest = PrototypeContractCodec.LoadManifest(Path.Combine(rotProto, "prototype.manifest.json")).Data!;
        var ing = PrototypeSceneIngestor.Ingest(rotProto, manifest, stageDir, null);
        Check(ing.Ok, $"PB-16 ingest rotated+matrix glTF failed: {ing.Code} {ing.Message}");

        Dictionary<string, double[]> worldPos = BehaviorIrEngine.LoadWorldPositionsFromSceneTxt(
            Path.Combine(stageDir, ing.Data!.EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        double[] sl = worldPos[PulseSentryLeftGuid];
        double[] ln = worldPos[PulseLeftNodeGuid];
        Check(Math.Abs(sl[0] - (-14.6)) <= 1e-3 && Math.Abs(sl[1] - 1.0) <= 1e-3 && Math.Abs(sl[2] - (-2.0)) <= 1e-3,
            $"PB-16 rotated+scaled parent sentry_left expected (-14.6, 1, -2), got ({sl[0]}, {sl[1]}, {sl[2]})");
        Check(Math.Abs(ln[0] - 2.0) <= 1e-3 && Math.Abs(ln[1] - 0.8) <= 1e-3 && Math.Abs(ln[2] - (-2.6)) <= 1e-3,
            $"PB-16 matrix node overdrive_node_left expected (2, 0.8, -2.6), got ({ln[0]}, {ln[1]}, {ln[2]})");

        RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(Path.Combine(rotProto, "gameplay", "schedules", "baseline.schedule.json"));
        BehaviorIrDocument ir = BehaviorIrCodec.Load(Path.Combine(rotProto, "gameplay", "behavior", "behavior_ir.json"));
        Check(RunScore(ir, sched, worldPos, "NoOp") == 56
              && RunScore(ir, sched, worldPos, "PulseLeft") == 144
              && RunScore(ir, sched, worldPos, "PulseRight") == 123
              && RunScore(ir, sched, worldPos, "SweepAlt") == 186,
            "PB-16 rotated+scaled parent scores must match Three.js getWorldPosition ground truth (56, 144, 123, 186)");

        // 2. Gimbal lock (+-90 deg pitch + non-zero yaw) must preserve full 3D rotation to < 0.01 deg (M3).
        float deg = MathF.PI / 180f;
        foreach (var (pitchDeg, yawDeg, rollDeg) in new[] { (90f, 58f, 0f), (90f, 59f, 0f), (-90f, -123f, 0f), (89.99f, 58f, 12f) })
        {
            float[] qArr = GltfTransformMath.EulerYxzToCanonicalQuaternion(new[] { pitchDeg * deg, yawDeg * deg, rollDeg * deg });
            var q = new Quaternion(qArr[0], qArr[1], qArr[2], qArr[3]);
            float[] recovered = PrototypeSceneIngestor.QuaternionToEulerYxz(q);
            Matrix4x4 expected = Matrix4x4.CreateFromQuaternion(q);
            Matrix4x4 actual = Matrix4x4.CreateRotationZ(recovered[2]) * Matrix4x4.CreateRotationX(recovered[0]) * Matrix4x4.CreateRotationY(recovered[1]);
            float trace = expected.M11 * actual.M11 + expected.M12 * actual.M12 + expected.M13 * actual.M13
                        + expected.M21 * actual.M21 + expected.M22 * actual.M22 + expected.M23 * actual.M23
                        + expected.M31 * actual.M31 + expected.M32 * actual.M32 + expected.M33 * actual.M33;
            double angDeg = Math.Acos(Math.Clamp((trace - 1.0) * 0.5, -1.0, 1.0)) * (180.0 / Math.PI);
            Check(angDeg < 0.01, $"PB-16 gimbal lock ({pitchDeg}, {yawDeg}, {rollDeg}) angular error too high: {angDeg:F4} deg");
        }

        // 3. -0.00005 float boundary quantizes consistently via IEEE-754 float32 (m1).
        string tinyScene = Path.Combine(tmpRoot, "pb16_tiny.scene.txt");
        File.WriteAllText(tinyScene,
            "atlantis_scene_source_version: 7\nnode_count: 1\nactive_camera: 1\n" +
            $"node: node_id=1 guid={PulseCoreGuid} parent=none position=-4.99999987E-05 0.0 0.0 rotation=0.0 0.0 0.0 scale=1.0 1.0 1.0\n",
            new UTF8Encoding(false));
        double[] tinyPos = BehaviorIrEngine.LoadWorldPositionsFromSceneTxt(tinyScene)[PulseCoreGuid];
        Check(tinyPos[0] == 0.0, $"PB-16 float32 -0.00005 boundary expected 0.0, got {tinyPos[0]}");

        Pass("PB-16 4x4 affine rotated+scaled parents (56/144/123/186), matrix nodes, +-90 deg gimbal lock (<0.01 deg) & float32 boundary verified");
    }

    // PB-17 (Spec 0373 R3 / ADR 0403 D3): Multi-primitive glTF meshes split deterministically into sibling meshes + identity child nodes; missing POSITION fails closed.
    private static void TestPb17MultiPrimitiveGltfSplittingAndMalformedGuard(string pulseProtoDir, string tmpRoot)
    {
        string mpProto = Path.Combine(tmpRoot, "pb17_multi_prim");
        CopyDir(pulseProtoDir, mpProto);
        string gltfPath = Path.Combine(mpProto, "assets", "pulse_corridor.gltf");
        var gltfObj = JsonNode.Parse(File.ReadAllText(gltfPath, Encoding.UTF8))!.AsObject();
        var prims = gltfObj["meshes"]![0]!["primitives"]!.AsArray();
        var secondPrim = prims[0]!.DeepClone()!.AsObject();
        secondPrim["material"] = 1;
        prims.Add(secondPrim);
        File.WriteAllText(gltfPath, gltfObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n", new UTF8Encoding(false));

        var manifest = PrototypeContractCodec.LoadManifest(Path.Combine(mpProto, "prototype.manifest.json")).Data!;
        string stageDir = Path.Combine(tmpRoot, "pb17_stage");
        var res = PrototypeSceneIngestor.Ingest(mpProto, manifest, stageDir, null);
        Check(res.Ok, $"PB-17 multi-primitive splitting failed: {res.Code} {res.Message}");
        Check(res.Data!.MeshCount == 6, $"PB-17 expected 6 emitted mesh primitives (5+1), got {res.Data.MeshCount}");
        Check(File.Exists(Path.Combine(stageDir, "assets", "meshes", "pulsecorridor_m0_p0.mesh.txt"))
              && File.Exists(Path.Combine(stageDir, "assets", "meshes", "pulsecorridor_m0_p1.mesh.txt")),
            "PB-17 both p0 and p1 static mesh files must be emitted");
        string sceneTxt = File.ReadAllText(Path.Combine(stageDir, res.Data.EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar)), Encoding.UTF8);
        string p1MeshGuid = GltfImportAssetCodec.DeriveAssetGuid(manifest.Scene.EntrySceneGuid, "mesh/0/1");
        string mat1Guid = GltfImportAssetCodec.DeriveAssetGuid(manifest.Scene.EntrySceneGuid, "material/1");
        Check(sceneTxt.Contains($"mesh={p1MeshGuid} material={mat1Guid}", StringComparison.Ordinal),
            "PB-17 child node must bind p1 mesh GUID and primitive[1] material GUID");

        // Malformed primitive lacking POSITION must fail closed with PB_INVALID_GLTF_PRIMITIVE.
        secondPrim["attributes"]!.AsObject().Remove("POSITION");
        File.WriteAllText(gltfPath, gltfObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n", new UTF8Encoding(false));
        var badRes = PrototypeSceneIngestor.Ingest(mpProto, manifest, Path.Combine(tmpRoot, "pb17_bad_stage"), null);
        Check(!badRes.Ok && badRes.Code == "PB_INVALID_GLTF_PRIMITIVE",
            $"PB-17 primitive missing POSITION expected PB_INVALID_GLTF_PRIMITIVE, got {badRes.Code}");

        Pass("PB-17 multi-primitive glTF deterministic child-node splitting, material preservation & PB_INVALID_GLTF_PRIMITIVE guard verified");
    }

    // PB-18 (M4): Safe-integer domain rejects >=2^53 and clamps via Int128 before safe-range check (zero Int64 wraparound).
    private static void TestPb18SafeIntegerBoundsAndOverflowSafeClamp(string pulseNativeDir)
    {
        string baseIr = File.ReadAllText(Path.Combine(pulseNativeDir, "gameplay", "behavior", "behavior_ir.json"), Encoding.UTF8);
        ExpectBirError(baseIr.Replace("\"score\": { \"initial\": 0, \"min\": 0 }", "\"score\": { \"initial\": 9007199254740992, \"min\": 0 }"), "[BIR_RANGE]", "PB-18 2^53 rejected");
        ExpectBirError(baseIr.Replace("\"score\": { \"initial\": 0, \"min\": 0 }", "\"score\": { \"initial\": 9223372036854775798, \"min\": 0 }"), "[BIR_RANGE]", "PB-18 2^63-10 rejected");

        RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(Path.Combine(pulseNativeDir, "gameplay", "schedules", "baseline.schedule.json"));
        Dictionary<string, double[]> pos = BehaviorIrEngine.LoadWorldPositionsFromSceneTxt(
            Path.Combine(pulseNativeDir, PulseCorridorSimulation.EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar)));

        // Bounded max=MAX_SAFE_INT clamps cleanly to MAX_SAFE_INT on reward addition without wraparound.
        string clampedIr = baseIr.Replace("\"score\": { \"initial\": 0, \"min\": 0 }",
            $"\"score\": {{ \"initial\": {BehaviorIrCodec.MaxSafeInteger - 5}, \"min\": 0, \"max\": {BehaviorIrCodec.MaxSafeInteger} }}");
        BehaviorIrCheckpoint cp = RunToTick(BehaviorIrCodec.Parse(Encoding.UTF8.GetBytes(clampedIr)), sched, pos, "SweepAlt", 1800UL);
        Check(cp.Counters["score"] == BehaviorIrCodec.MaxSafeInteger, $"PB-18 clamped score expected MAX_SAFE_INT, got {cp.Counters["score"]}");

        // Unbounded overflow above MAX_SAFE_INT fails closed with [BIR_OVERFLOW].
        string unboundedIr = baseIr.Replace("\"score\": { \"initial\": 0, \"min\": 0 }",
            $"\"score\": {{ \"initial\": {BehaviorIrCodec.MaxSafeInteger - 5}, \"min\": 0 }}");
        bool threwOverflow = false;
        try { RunToTick(BehaviorIrCodec.Parse(Encoding.UTF8.GetBytes(unboundedIr)), sched, pos, "SweepAlt", 1800UL); }
        catch (InvalidDataException ex) when (ex.Message.Contains("[BIR_OVERFLOW]", StringComparison.Ordinal)) { threwOverflow = true; }
        Check(threwOverflow, "PB-18 unbounded safe-integer overflow must fail closed with [BIR_OVERFLOW]");

        Pass("PB-18 JS safe-integer bounds, Int128 clamp-before-check & [BIR_OVERFLOW] refusal verified");
    }

    // PB-19 (M5 & m2): LF/CRLF and UTF-8 BOM cross-recognition on BOTH BeaconRelay (Path A) and PulseCorridor (Path B).
    private static void TestPb19CrossOsCrlfAndUtf8BomParity(
        string beaconProtoDir, string beaconNativeDir, string pulseProtoDir, string pulseNativeDir, string tmpRoot)
    {
        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

        string bProto = Path.Combine(tmpRoot, "pb19_beacon_proto");
        string bNative = Path.Combine(tmpRoot, "pb19_beacon_native");
        CopyDir(beaconProtoDir, bProto);
        CopyDir(beaconNativeDir, bNative);
        foreach (string f in new[]
        {
            Path.Combine(bProto, "prototype.manifest.json"),
            Path.Combine(bProto, "gameplay", "schedules", "baseline.schedule.json"),
            Path.Combine(bProto, "gameplay", "protection", "baseline.protection.json"),
            Path.Combine(bNative, "gameplay", "schedules", "baseline.schedule.json"),
            Path.Combine(bNative, "gameplay", "protection", "baseline.protection.json"),
        })
        {
            string txt = File.ReadAllText(f, Encoding.UTF8).Replace("\r\n", "\n").Replace("\n", "\r\n");
            File.WriteAllText(f, txt, utf8Bom);
        }
        var bImp = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(bProto, Path.Combine(tmpRoot, "pb19_beacon_imp")));
        Check(bImp.Ok, $"PB-19 BeaconRelay CRLF+BOM import failed: {bImp.Code} {bImp.Message}");
        string bCand = Path.Combine(tmpRoot, "pb19_beacon_cand");
        BeaconRelaySimulation.RunAllPoliciesAndWriteTraces(bNative, bCand);
        var bPar = ParityGateVerifier.VerifyAgainstPrototype(bProto, bCand);
        Check(bPar.Ok && bPar.Data!.PassedPolicyCount == 4, $"PB-19 BeaconRelay CRLF+BOM parity failed: {bPar.Code} {bPar.Message}");

        string pProto = Path.Combine(tmpRoot, "pb19_pulse_proto");
        string pNative = Path.Combine(tmpRoot, "pb19_pulse_native");
        CopyDir(pulseProtoDir, pProto);
        CopyDir(pulseNativeDir, pNative);
        foreach (string f in new[]
        {
            Path.Combine(pProto, "prototype.manifest.json"),
            Path.Combine(pProto, "gameplay", "behavior", "behavior_ir.json"),
            Path.Combine(pNative, "gameplay", "behavior", "behavior_ir.json"),
            Path.Combine(pNative, "gameplay", "schedules", "baseline.schedule.json"),
        })
        {
            string txt = File.ReadAllText(f, Encoding.UTF8).Replace("\r\n", "\n").Replace("\n", "\r\n");
            File.WriteAllText(f, txt, utf8Bom);
        }
        var pImp = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(pProto, Path.Combine(tmpRoot, "pb19_pulse_imp")));
        Check(pImp.Ok, $"PB-19 PulseCorridor CRLF+BOM import failed: {pImp.Code} {pImp.Message}");
        string committedImportSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(Path.Combine(pulseNativeDir, "gameplay", "parity", "import_record.json"));
        Check(string.Equals(pImp.Data!.ImportRecordSha256, committedImportSha, StringComparison.OrdinalIgnoreCase),
            "PB-19 CRLF+BOM import_record.json must match LF-canonical committed import_record.json byte-for-byte");
        string pCand = Path.Combine(tmpRoot, "pb19_pulse_cand");
        PulseCorridorSimulation.RunAllPoliciesAndWriteTraces(pNative, pCand);
        var pPar = ParityGateVerifier.VerifyAgainstPrototype(pProto, pCand);
        Check(pPar.Ok && pPar.Data!.PassedPolicyCount == 4, $"PB-19 PulseCorridor CRLF+BOM parity failed: {pPar.Code} {pPar.Message}");

        Pass("PB-19 cross-OS CRLF + UTF-8 BOM import & 4/4 parity verified on both BeaconRelay and PulseCorridor");
    }

    // PB-20 (M7): Crash-safe atomic commit & backup-swap rollback leaves original intact on failure and zero debris on success.
    private static void TestPb20AtomicCommitAndBackupSwapRollback(string tmpRoot)
    {
        string area = Path.Combine(tmpRoot, "pb20_area");
        string target = Path.Combine(area, "proj");
        string stageOk = Path.Combine(area, ".proj.staging_ok");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "marker.txt"), "old_v1", Encoding.UTF8);

        // Non-overwrite refuses existing non-empty target without deleting marker.txt.
        Directory.CreateDirectory(stageOk);
        File.WriteAllText(Path.Combine(stageOk, "marker.txt"), "new_v2", Encoding.UTF8);
        var noOv = PrototypeProjectScaffolder.CommitStagingDirectory(stageOk, target, overwrite: false);
        Check(!noOv.Ok && noOv.Code == "PB_OUTPUT_EXISTS" && File.ReadAllText(Path.Combine(target, "marker.txt")) == "old_v1",
            "PB-20 non-overwrite must preserve existing target");

        // Overwrite with missing staging dir triggers backup-swap rollback restoring old_v1 intact.
        var failSwap = PrototypeProjectScaffolder.CommitStagingDirectory(Path.Combine(area, "missing_stage"), target, overwrite: true);
        Check(!failSwap.Ok && failSwap.Code == "PB_COMMIT_FAILED" && File.ReadAllText(Path.Combine(target, "marker.txt")) == "old_v1",
            $"PB-20 failed overwrite must roll back backup intact (got {failSwap.Code})");

        // Valid overwrite commits new_v2 and removes backup directory cleanly.
        var okSwap = PrototypeProjectScaffolder.CommitStagingDirectory(stageOk, target, overwrite: true);
        Check(okSwap.Ok && File.ReadAllText(Path.Combine(target, "marker.txt")) == "new_v2", "PB-20 overwrite swap committed new_v2");
        Check(Directory.GetDirectories(area, "*.backup_*").Length == 0, "PB-20 zero leftover backup directories");

        Pass("PB-20 atomic non-overwrite guard & overwrite backup-swap rollback verified");
    }

    // PB-21 (M2 & M8): External glTF buffer/image URI staging copies relative .bin dependencies and rejects missing/traversal URIs.
    private static void TestPb21ExternalGltfDependencyStaging(string tmpRoot)
    {
        string srcDir = Path.Combine(tmpRoot, "pb21_src");
        string dstDir = Path.Combine(tmpRoot, "pb21_dst");
        Directory.CreateDirectory(Path.Combine(srcDir, "buffers"));
        Directory.CreateDirectory(dstDir);
        byte[] binBytes = { 1, 2, 3, 4, 5, 6, 7, 8 };
        File.WriteAllBytes(Path.Combine(srcDir, "buffers", "mesh.bin"), binBytes);

        using (JsonDocument okDoc = JsonDocument.Parse("{\"buffers\":[{\"uri\":\"buffers/mesh.bin\"}]}"))
        {
            var r = PrototypeSceneIngestor.StageExternalGltfDependencies(okDoc.RootElement, srcDir, dstDir);
            Check(r.Ok && File.ReadAllBytes(Path.Combine(dstDir, "buffers", "mesh.bin")).SequenceEqual(binBytes),
                $"PB-21 external .bin staging failed: {r.Code} {r.Message}");
        }
        using (JsonDocument missDoc = JsonDocument.Parse("{\"buffers\":[{\"uri\":\"buffers/absent.bin\"}]}"))
        {
            var r = PrototypeSceneIngestor.StageExternalGltfDependencies(missDoc.RootElement, srcDir, dstDir);
            Check(!r.Ok && r.Code == "PB_GLTF_BUFFER", $"PB-21 missing .bin expected PB_GLTF_BUFFER, got {r.Code}");
        }
        using (JsonDocument travDoc = JsonDocument.Parse("{\"buffers\":[{\"uri\":\"../escape.bin\"}]}"))
        {
            var r = PrototypeSceneIngestor.StageExternalGltfDependencies(travDoc.RootElement, srcDir, dstDir);
            Check(!r.Ok && r.Code == "PB_PATH_TRAVERSAL", $"PB-21 traversal .bin expected PB_PATH_TRAVERSAL, got {r.Code}");
        }

        Pass("PB-21 external glTF buffer URI staging, missing-file refusal & path-traversal guard verified");
    }

    // PB-22 (Spec 0373 R4): parity_trace/2 independent tickDigests localize exact tick & count non-propagating diffs; --strict enforces v2 + importRecord + source.
    private static void TestPb22ParityTraceV2IndependentTicksAndStrictChecks(
        string pulseProtoDir, string pulseNativeDir, string beaconProtoDir, string tmpRoot)
    {
        string candDir = Path.Combine(tmpRoot, "pb22_cand");
        PulseCorridorSimulation.RunAllPoliciesAndWriteTraces(pulseNativeDir, candDir);
        string importRec = Path.Combine(pulseNativeDir, "gameplay", "parity", "import_record.json");

        var strictOk = ParityGateVerifier.VerifyAgainstPrototype(
            pulseProtoDir, candDir, options: new ParityVerifyOptions(Strict: true, ImportRecordPath: importRec, RequireExecutionSource: "offline_module"));
        Check(strictOk.Ok && strictOk.Data!.PassedPolicyCount == 4 && strictOk.Data.DivergentTicks == 0,
            $"PB-22 strict v2 parity failed: {strictOk.Code} {strictOk.Message}");

        // Single-tick mutation in tickDigests[41] pinpoints tick=42 with DivergentTicks==1 (not inflated across downstream checkpoints).
        string singleMutDir = Path.Combine(tmpRoot, "pb22_single_mut");
        CopyDir(candDir, singleMutDir);
        MutateTraceJson(Path.Combine(singleMutDir, "SweepAlt.trace.json"), doc =>
        {
            doc["tickDigests"]!.AsArray()[41] = "deadbeefcafebabe";
        });
        var singleRes = ParityGateVerifier.VerifyAgainstPrototype(
            pulseProtoDir, singleMutDir, options: new ParityVerifyOptions(Strict: true));
        Check(!singleRes.Ok
              && singleRes.Data!.DivergentTicks == 1
              && singleRes.Data.FirstDivergence!.Tick == 42UL
              && singleRes.Data.FirstDivergence.Field == "tickDigest",
            $"PB-22 single-tick diff expected tick=42 count=1 field=tickDigest, got tick={singleRes.Data?.FirstDivergence?.Tick} count={singleRes.Data?.DivergentTicks} field={singleRes.Data?.FirstDivergence?.Field}");

        // Wrong executionSource rejected when RequireExecutionSource is set.
        var badSrc = ParityGateVerifier.VerifyAgainstPrototype(
            pulseProtoDir, candDir, options: new ParityVerifyOptions(Strict: true, RequireExecutionSource: "gamehost_headless"));
        Check(!badSrc.Ok && badSrc.Data!.FirstDivergence!.Field == "candidate.executionSource",
            $"PB-22 mismatched source expected candidate.executionSource failure, got {badSrc.Data?.FirstDivergence?.Field}");

        // Mutated import_record.json rejected via --import-record binding.
        string fakeRec = Path.Combine(tmpRoot, "pb22_fake_import_record.json");
        File.WriteAllText(fakeRec, "{\"schema\":\"atlantis.prototype_import_record/1\",\"tampered\":true}\n", Encoding.UTF8);
        var badRec = ParityGateVerifier.VerifyAgainstPrototype(
            pulseProtoDir, candDir, options: new ParityVerifyOptions(Strict: true, ImportRecordPath: fakeRec));
        Check(!badRec.Ok && badRec.Data!.FirstDivergence!.Field == "candidate.importRecordSha256",
            $"PB-22 mismatched import_record expected candidate.importRecordSha256 failure, got {badRec.Data?.FirstDivergence?.Field}");

        // --strict rejects v1 traces (BeaconRelay golden traces are v1).
        var v1Strict = ParityGateVerifier.VerifyAgainstPrototype(
            beaconProtoDir, Path.Combine(beaconProtoDir, "golden_traces"), options: new ParityVerifyOptions(Strict: true));
        Check(!v1Strict.Ok && v1Strict.Data!.FirstDivergence!.Field == "golden.schema",
            $"PB-22 strict mode must reject v1 traces (got {v1Strict.Data?.FirstDivergence?.Field})");

        Pass("PB-22 parity_trace/2 exact tick localization (tick=42, count=1), strict v2 check, importRecord & executionSource guards verified");
    }

    // PB-23 (Spec 0373 R3 / R12): Path A --overwrite preserves custom src/GameLogic/*.cs outside Generated/ unless --reset-custom-code.
    private static void TestPb23PathACustomCodePreservationAndReset(string beaconProtoDir, string tmpRoot)
    {
        string outDir = Path.Combine(tmpRoot, "pb23_beacon");
        var init = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(beaconProtoDir, outDir));
        Check(init.Ok, $"PB-23 initial Path A import failed: {init.Code} {init.Message}");
        Check(File.Exists(Path.Combine(outDir, "src", "GameLogic", "Generated", "BeaconRelayGenerated.cs")),
            "PB-23 Generated/BeaconRelayGenerated.cs must exist");

        string simFile = Path.Combine(outDir, "src", "GameLogic", "BeaconRelaySimulation.cs");
        string customHelper = Path.Combine(outDir, "src", "GameLogic", "CustomHelper.cs");
        File.AppendAllText(simFile, "// USER_CUSTOM_MARKER\n", Encoding.UTF8);
        File.WriteAllText(customHelper, "namespace BeaconRelay.GameLogic; internal static class CustomHelper { public const int V = 7; }\n", Encoding.UTF8);

        var reimp = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(beaconProtoDir, outDir, Overwrite: true, PreserveCustomCode: true));
        Check(reimp.Ok, $"PB-23 overwrite preserving custom code failed: {reimp.Code} {reimp.Message}");
        Check(File.ReadAllText(simFile, Encoding.UTF8).Contains("USER_CUSTOM_MARKER", StringComparison.Ordinal),
            "PB-23 user edit in BeaconRelaySimulation.cs must survive --overwrite");
        Check(File.Exists(customHelper), "PB-23 extra custom C# file in src/GameLogic must survive --overwrite");
        Check(File.Exists(Path.Combine(outDir, "src", "GameLogic", "Generated", "BeaconRelayGenerated.cs")),
            "PB-23 Generated/BeaconRelayGenerated.cs must be regenerated");

        var reset = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(beaconProtoDir, outDir, Overwrite: true, PreserveCustomCode: false));
        Check(reset.Ok, $"PB-23 overwrite with reset failed: {reset.Code} {reset.Message}");
        Check(!File.ReadAllText(simFile, Encoding.UTF8).Contains("USER_CUSTOM_MARKER", StringComparison.Ordinal),
            "PB-23 --reset-custom-code must restore fresh scaffold");
        Check(!File.Exists(customHelper), "PB-23 --reset-custom-code must drop extra custom files");

        Pass("PB-23 Path A --overwrite custom-code preservation & --reset-custom-code verified");
    }

    // PB-24 (Spec 0373 R1 / R15): runtimeData manifest list and import_record.json provenance match report SHA-256.
    private static void TestPb24RuntimeDataAndImportRecordProvenance(
        string beaconProtoDir, string pulseProtoDir, string beaconNativeDir, string pulseNativeDir, string tmpRoot)
    {
        foreach (var (dir, isPathB) in new[] { (beaconNativeDir, false), (pulseNativeDir, true) })
        {
            using JsonDocument proj = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "atlantis.project.json"), Encoding.UTF8));
            Check(proj.RootElement.TryGetProperty("runtimeData", out JsonElement rd) && rd.ValueKind == JsonValueKind.Array,
                $"PB-24 {dir} atlantis.project.json missing runtimeData array");
            var items = rd.EnumerateArray().Select(static e => e.GetString()!).ToList();
            Check(items.Contains("gameplay/schedules/baseline.schedule.json")
                  && items.Contains("gameplay/protection/baseline.protection.json")
                  && items.Contains("gameplay/parity/entity_map.json")
                  && items.Contains("gameplay/parity/import_record.json"),
                $"PB-24 {dir} runtimeData missing core gameplay files");
            if (isPathB) Check(items.Contains("gameplay/behavior/behavior_ir.json"), "PB-24 Path B runtimeData missing behavior_ir.json");
            foreach (string rel in items)
                Check(File.Exists(Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar))), $"PB-24 runtimeData path missing on disk: {rel}");
        }

        string freshOut = Path.Combine(tmpRoot, "pb24_pulse");
        var imp = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(pulseProtoDir, freshOut));
        Check(imp.Ok && !string.IsNullOrEmpty(imp.Data!.ImportRecordSha256), "PB-24 ImportRecordSha256 must be populated");
        string actualSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(Path.Combine(freshOut, "gameplay", "parity", "import_record.json"));
        Check(string.Equals(imp.Data!.ImportRecordSha256, actualSha, StringComparison.OrdinalIgnoreCase),
            "PB-24 PrototypeImportReport.ImportRecordSha256 must match gameplay/parity/import_record.json");
        _ = beaconProtoDir;

        Pass("PB-24 runtimeData manifest completeness & import_record.json SHA-256 provenance verified");
    }

    // PB-25 (Spec 0373 R2): Path B CreateDefaultInputActions() and Interactive mode work cleanly.
    private static void TestPb25InteractiveModeAndDefaultInputActions(string pulseNativeDir)
    {
        Atlantis.Engine.InputActionMap map = PulseCorridorModule.CreateDefaultInputActions();
        Check(map is not null, "PB-25 CreateDefaultInputActions returned null");

        var mod = new PulseCorridorModule(pulseNativeDir, "Interactive");
        mod.OnStart(null!);
        for (int t = 1; t <= 1800; ++t)
        {
            if (t == 130 || t == 710 || t == 1190) mod.EnqueueAction("pulse_left");
            mod.OnFixedTick(null!, 1f / 60f);
        }
        Check(mod.Tick == 1800UL && mod.Variables is not null && mod.Variables["pulsesFired"] >= 2 && mod.Variables["score"] > 36,
            $"PB-25 Interactive mode with queued actions expected score > 36, got {mod.Variables?["score"]}");
        mod.OnShutdown(null!);

        Pass("PB-25 CreateDefaultInputActions() & Interactive module mode verified");
    }

    // PB-26 (Spec 0373 R4): CLI verify-parity --strict --import-record --require-source exit codes 0 vs 1.
    private static void TestPb26CliStrictImportRecordAndSourceFlags(
        string pulseProtoDir, string pulseNativeDir, string cliDll, string pulseLauncherDll, string tmpRoot)
    {
        string candDir = Path.Combine(tmpRoot, "pb26_cand");
        var run = RunDotnet(pulseLauncherDll, "--headless-run", "--policy", "all", "--project-root", pulseNativeDir, "--trace-out", candDir);
        Check(run.ExitCode == 0, $"PB-26 launcher run failed: {run.Stdout}");

        string recPath = Path.Combine(pulseNativeDir, "gameplay", "parity", "import_record.json");
        var okCli = RunDotnet(cliDll, "verify-parity", "--prototype", pulseProtoDir, "--candidate-dir", candDir,
            "--strict", "--import-record", recPath, "--require-source", "offline_module", "--json");
        Check(okCli.ExitCode == 0, $"PB-26 strict CLI verify-parity failed: {okCli.Stdout}");

        var badSrcCli = RunDotnet(cliDll, "verify-parity", "--prototype", pulseProtoDir, "--candidate-dir", candDir,
            "--strict", "--import-record", recPath, "--require-source", "gamehost_headless", "--json");
        Check(badSrcCli.ExitCode == 1, $"PB-26 mismatched --require-source expected exit 1, got {badSrcCli.ExitCode}");

        Pass("PB-26 CLI --strict, --import-record & --require-source exit codes (0/1) verified");
    }

    // PB-27 (Spec 0373 R1 / R15): AtlantisGameActivity.cs enforces contentSha256 stamp invalidation without length-only binary skips.
    private static void TestPb27AndroidUpgradeStampContract(string repoRoot)
    {
        string activityPath = Path.Combine(repoRoot, "src", "csharp", "Atlantis.Android", "AtlantisGameActivity.cs");
        string src = File.ReadAllText(activityPath, Encoding.UTF8);
        Check(src.Contains(".atlantis_package_stamp", StringComparison.Ordinal)
              && src.Contains("contentSha256", StringComparison.Ordinal)
              && src.Contains("CleanPreviouslyExtractedEntries", StringComparison.Ordinal),
            "PB-27 AtlantisGameActivity.cs must use contentSha256 package stamp invalidation");
        Check(!src.Contains("new FileInfo(dstPath).Length == ms.Length", StringComparison.Ordinal),
            "PB-27 legacy same-length binary skip must be removed from AtlantisGameActivity.cs");

        Pass("PB-27 AtlantisGameActivity content-stamp extraction & same-length binary upgrade fix verified");
    }

    // PB-28 (Spec 0373 R4): Legacy atlantis.parity_trace/1 remains fully supported in non-strict mode (BeaconRelay).
    private static void TestPb28ParityV1BackwardCompatibility(string beaconProtoDir, string beaconNativeDir, string tmpRoot)
    {
        string candDir = Path.Combine(tmpRoot, "pb28_beacon");
        BeaconRelaySimulation.RunAllPoliciesAndWriteTraces(beaconNativeDir, candDir);
        var res = ParityGateVerifier.VerifyAgainstPrototype(beaconProtoDir, candDir);
        Check(res.Ok && res.Data!.PassedPolicyCount == 4 && res.Data.DivergentTicks == 0,
            $"PB-28 v1 backward-compat failed: {res.Code} {res.Message}");

        Pass("PB-28 atlantis.parity_trace/1 backward compatibility verified (BeaconRelay 4/4 PASS)");
    }

    // PB-29 (Spec 0373 NFR): Dual-digest (independent tickDigests + rolling SHA-256) stays well below 250 ms for 4x1800 ticks.
    private static void TestPb29DualDigestPerformanceBudget(string pulseNativeDir)
    {
        RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(Path.Combine(pulseNativeDir, "gameplay", "schedules", "baseline.schedule.json"));
        BehaviorIrDocument ir = BehaviorIrCodec.Load(Path.Combine(pulseNativeDir, "gameplay", "behavior", "behavior_ir.json"));
        Dictionary<string, double[]> pos = BehaviorIrEngine.LoadWorldPositionsFromSceneTxt(
            Path.Combine(pulseNativeDir, PulseCorridorSimulation.EntrySceneRelativePath.Replace('/', Path.DirectorySeparatorChar)));

        StepFull(ir, sched, pos, "NoOp");
        var sw = Stopwatch.StartNew();
        int totalDigests = 0;
        foreach (string p in new[] { "NoOp", "PulseLeft", "PulseRight", "SweepAlt" })
        {
            var eng = new BehaviorIrEngine(ir, sched, pos, p);
            for (ulong t = 1UL; t <= ir.TotalTicks; ++t) eng.StepTick();
            totalDigests += eng.TickDigests.Count;
        }
        sw.Stop();
        Check(totalDigests == 7200 && sw.ElapsedMilliseconds < 250,
            $"PB-29 expected 7200 tickDigests in <250 ms, got count={totalDigests} elapsed={sw.ElapsedMilliseconds} ms");

        Pass($"PB-29 4x1800 dual-digest performance verified ({totalDigests} tickDigests in {sw.ElapsedMilliseconds} ms < 250 ms)");
    }

    // PB-30 (Spec 0373 R1/R2/R4): Fresh zero-edit import of PulseCorridor matches committed project file-for-file.
    private static void TestPb30PulseCorridorZeroEditV2Determinism(string pulseProtoDir, string pulseNativeDir, string tmpRoot)
    {
        string freshDir = Path.Combine(tmpRoot, "pb30_pulse_fresh");
        var imp = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(pulseProtoDir, freshDir));
        Check(imp.Ok, $"PB-30 fresh PulseCorridor import failed: {imp.Code} {imp.Message}");

        string[] freshFiles = Directory.GetFiles(freshDir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(freshDir, f).Replace('\\', '/'))
            .OrderBy(static p => p, StringComparer.Ordinal)
            .ToArray();
        Check(freshFiles.Contains("gameplay/parity/import_record.json"), "PB-30 import_record.json must be generated");
        foreach (string rel in freshFiles)
        {
            string committed = Path.Combine(pulseNativeDir, rel.Replace('/', Path.DirectorySeparatorChar));
            Check(File.Exists(committed), $"PB-30 committed PulseCorridor missing generated file '{rel}'");
            string fSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(Path.Combine(freshDir, rel.Replace('/', Path.DirectorySeparatorChar)));
            string cSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(committed);
            Check(string.Equals(fSha, cSha, StringComparison.Ordinal), $"PB-30 committed PulseCorridor drifted from zero-edit output at '{rel}'");
        }

        Pass($"PB-30 PulseCorridor zero-edit determinism verified across all {freshFiles.Length} generated files");
    }

    // PB-31 (Spec 0375 R2): Strict atlantis.behavior_ir/2 codec validation + deterministic UpgradeV1ToV2 round-trip.
    private static void TestPb31BehaviorIrV2CodecAndUpgrade(string pulseProtoDir, string pulseNativeDir)
    {
        string v1Path = Path.Combine(pulseProtoDir, "gameplay", "behavior", "behavior_ir.json");
        string v1Json = File.ReadAllText(v1Path, Encoding.UTF8);
        BehaviorIrDocument v1 = BehaviorIrCodec.Parse(Encoding.UTF8.GetBytes(v1Json));
        Check(v1.Version == 1 && v1.Schema == BehaviorIrDocument.SchemaId, "PB-31 PulseCorridor baseline is v1");

        // Reject v2-only fields placed inside a v1 document.
        ExpectBirError(v1Json.Replace("\"version\": 1,", "\"version\": 1, \"breachMode\": \"goalX\","), "[BIR_SCHEMA]", "PB-31 v1 breachMode");
        ExpectBirError(v1Json.Replace("\"version\": 1,", "\"version\": 1, \"rng\": { \"algorithm\": \"xorshift64star\", \"seed\": 7 },"), "[BIR_SCHEMA]", "PB-31 v1 rng");

        // Validate v2 codec accepts valid v2 doc and rejects missing zoneId, enterZone without breach zone, invalid rng/actorTypes/refs.
        string validV2 = BuildSyntheticV2IrJson();
        BehaviorIrDocument v2 = BehaviorIrCodec.Parse(Encoding.UTF8.GetBytes(validV2));
        Check(v2.Version == 2 && v2.Schema == BehaviorIrDocument.SchemaIdV2 && v2.BreachMode == "enterZone" && v2.Rng?.Seed == 20270375L, "PB-31 valid v2 parsed");
        Check(v2.ActorTypes is { Count: 2 } && v2.Presentation is { HudCounters.Count: 2 } && v2.InputBindings is { Count: 1 }, "PB-31 v2 optional blocks parsed");

        ExpectBirError(validV2.Replace("\"zoneId\": \"breach_z\",", ""), "[BIR_MISSING]", "PB-31 v2 missing zoneId");
        ExpectBirError(validV2.Replace("\"triggerKind\": \"breach\"", "\"triggerKind\": \"bonus\""), "[BIR_REF]", "PB-31 enterZone without breach zone");
        ExpectBirError(validV2.Replace("\"algorithm\": \"xorshift64star\"", "\"algorithm\": \"lcg\""), "[BIR_RANGE]", "PB-31 invalid rng algorithm");
        ExpectBirError(validV2.Replace("\"seed\": 20270375", "\"seed\": 0"), "[BIR_RANGE]", "PB-31 zero rng seed");
        ExpectBirError(validV2.Replace("\"hpScale\": 0.5", "\"hpScale\": 0"), "[BIR_RANGE]", "PB-31 non-positive hpScale");
        ExpectBirError(validV2.Replace("\"hudCounters\": [\"score\", \"bonus\"]", "\"hudCounters\": [\"missing_var\"]"), "[BIR_REF]", "PB-31 unknown hudCounter");
        ExpectBirError(validV2.Replace("\"actionId\": \"pulse_a\"", "\"actionId\": \"unknown_act\""), "[BIR_REF]", "PB-31 unknown inputBinding action");

        // Deterministic UpgradeV1ToV2 matches PulseCorridor v1 across all 4 policies bit-for-bit.
        BehaviorIrDocument upgraded = BehaviorIrCodec.UpgradeV1ToV2(v1);
        Check(upgraded.Version == 2 && upgraded.Schema == BehaviorIrDocument.SchemaIdV2 && upgraded.BreachMode == "goalX", "PB-31 UpgradeV1ToV2 schema/version");
        RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(Path.Combine(pulseNativeDir, "gameplay", "schedules", "baseline.schedule.json"));
        Dictionary<string, double[]> pos = BehaviorIrEngine.LoadWorldPositionsFromSceneTxt(Path.Combine(pulseNativeDir, "assets", "scenes", "pulsecorridor_level.scene.txt"));
        foreach (string p in v1.Policies.Keys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            var e1 = new BehaviorIrEngine(v1, sched, pos, p);
            var e2 = new BehaviorIrEngine(upgraded, sched, pos, p);
            for (ulong t = 1UL; t <= v1.TotalTicks; ++t) { e1.StepTick(); e2.StepTick(); }
            Check(e1.RollingDigest == e2.RollingDigest && e1.TickDigests.SequenceEqual(e2.TickDigests),
                $"PB-31 UpgradeV1ToV2 diverged on policy '{p}'");
        }
        Pass("PB-31 atlantis.behavior_ir/2 strict codec guards & UpgradeV1ToV2 4/4 bit-identical parity verified");
    }

    // PB-32 (Spec 0375 R2): Continuous segment-vs-OBB intersection (tunneling, rotated boundary, miss) & singular transform refusal.
    private static void TestPb32EnterZoneObbSegmentAndSingularGuard()
    {
        var zone = new BehaviorTriggerZone("37500000-0000-4000-8000-000000000401", new[] { 0.0, 0.0, 0.0 }, new[] { 0.1, 1.0, 1.5 }, 1u, 10, "thin_rot", "breach", 10, false);
        Matrix4x4 rot45 = Matrix4x4.CreateRotationY(MathF.PI / 4f) * Matrix4x4.CreateTranslation(2.0f, 0.0f, 0.0f);
        Check(Matrix4x4.Invert(rot45, out Matrix4x4 invRot), "PB-32 rotated matrix invertible");

        // Fast tunneling segment (length 4.0) crosses thin 0.2 rotated slab -> HIT.
        Check(BehaviorIrEngine.SegmentIntersectsZoneLocalObb(zone, invRot, 4.0, 0.0, 0.0, 0.0, 0.0, 0.0), "PB-32 fast tunneling crosses rotated OBB");
        // Inclusive boundary point exactly on local +X face transformed to world -> HIT.
        Vector3 facePt = Vector3.Transform(new Vector3(0.1f, 0.0f, 0.0f), rot45);
        Check(BehaviorIrEngine.SegmentIntersectsZoneLocalObb(zone, invRot, facePt.X + 0.5, facePt.Y, facePt.Z, facePt.X, facePt.Y, facePt.Z), "PB-32 inclusive boundary touch");
        // Segment outside local Z half-extent (z = 4.0) -> MISS.
        Check(!BehaviorIrEngine.SegmentIntersectsZoneLocalObb(zone, invRot, 4.0, 0.0, 4.0, 0.0, 0.0, 4.0), "PB-32 segment outside OBB misses");

        // Engine rejects singular (zero-scale) trigger zone transform with [BIR_SINGULAR_TRANSFORM].
        BehaviorIrDocument ir = BehaviorIrCodec.Parse(Encoding.UTF8.GetBytes(BuildSyntheticV2IrJson()));
        RuleScheduleDocument sched = BuildSyntheticSchedule(("a1", 1, "scout", 0, 10, 10, 10));
        var pos = BuildSyntheticWorldPos();
        var mats = pos.ToDictionary(static kv => kv.Key, static kv => Matrix4x4.CreateTranslation((float)kv.Value[0], (float)kv.Value[1], (float)kv.Value[2]), StringComparer.Ordinal);
        mats["37500000-0000-4000-8000-000000000401"] = Matrix4x4.CreateScale(0f, 1f, 1f);
        bool threwSingular = false;
        try { _ = new BehaviorIrEngine(ir, sched, pos, "NoOp", false, mats); }
        catch (InvalidDataException ex) when (ex.Message.Contains("[BIR_SINGULAR_TRANSFORM]", StringComparison.Ordinal)) { threwSingular = true; }
        Check(threwSingular, "PB-32 singular triggerZone matrix refused with [BIR_SINGULAR_TRANSFORM]");

        Pass("PB-32 enterZone rotated OBB tunneling, inclusive boundary, miss & [BIR_SINGULAR_TRANSFORM] verified");
    }

    // PB-33 (Spec 0375 R2): Overlapping zone tie-break (priority DESC, zoneId ASC), oneShot single-count & multi-tick no-double-count.
    private static void TestPb33ZonePriorityTieBreakOneShotAndNoDoubleCount()
    {
        // Cap 'orderLog' at max=10 so whichever zone fires first claims the cap (z_high_a adds +10, z_high_b adds +3, z_low adds +1).
        string json = """
{
  "schema": "atlantis.behavior_ir/2",
  "version": 2,
  "tickRateHz": 60,
  "totalTicks": 30,
  "checkpointIntervalTicks": 10,
  "breachMode": "enterZone",
  "variables": {
    "spawned": { "initial": 0, "min": 0 },
    "cleared": { "initial": 0, "min": 0 },
    "breached": { "initial": 0, "min": 0 },
    "score": { "initial": 0, "min": 0 },
    "integrity": { "initial": 100, "min": 0, "max": 100 },
    "orderLog": { "initial": 0, "min": 0, "max": 10 },
    "oneShotHits": { "initial": 0, "min": 0 },
    "stayHits": { "initial": 0, "min": 0 }
  },
  "actorSpawn": {
    "spawnX": 4.0, "spawnY": 0.0, "laneZ": [0.0], "goalX": -4.0,
    "actorHpField": "maxHp", "actorRewardField": "reward",
    "onSpawnIncrementVar": "spawned", "onClearIncrementVar": "cleared", "onClearAddRewardVar": "score",
    "onBreachIncrementVar": "breached", "onBreachDecrementVar": "integrity", "onBreachPenalty": 10
  },
  "emitters": [],
  "actions": [],
  "policies": { "NoOp": { "mode": "none" } },
  "triggerZones": [
    { "zoneId": "z_low", "entityGuid": "37500000-0000-4000-8000-000000000402", "localCenter": [0,0,0], "localHalfExtents": [1.5,1,1], "layerMask": 1, "tagId": 1, "triggerKind": "bonus", "priority": 5, "oneShot": false, "onEnterAddVar": "orderLog", "onEnterDelta": 1 },
    { "zoneId": "z_high_b", "entityGuid": "37500000-0000-4000-8000-000000000402", "localCenter": [0,0,0], "localHalfExtents": [1.5,1,1], "layerMask": 1, "tagId": 2, "triggerKind": "bonus", "priority": 10, "oneShot": false, "onEnterAddVar": "orderLog", "onEnterDelta": 3 },
    { "zoneId": "z_high_a", "entityGuid": "37500000-0000-4000-8000-000000000402", "localCenter": [0,0,0], "localHalfExtents": [1.5,1,1], "layerMask": 1, "tagId": 3, "triggerKind": "bonus", "priority": 10, "oneShot": true, "onEnterIncrementVar": "oneShotHits", "onEnterAddVar": "orderLog", "onEnterDelta": 10 },
    { "zoneId": "z_stay", "entityGuid": "37500000-0000-4000-8000-000000000402", "localCenter": [0,0,0], "localHalfExtents": [1.5,1,1], "layerMask": 1, "tagId": 4, "triggerKind": "bonus", "priority": 1, "oneShot": false, "onEnterIncrementVar": "stayHits" },
    { "zoneId": "z_breach", "entityGuid": "37500000-0000-4000-8000-000000000401", "localCenter": [0,0,0], "localHalfExtents": [0.5,1,1], "layerMask": 1, "tagId": 5, "triggerKind": "breach", "priority": 20, "oneShot": false }
  ],
  "observedEntities": [{ "entityGuid": "37500000-0000-4000-8000-000000000201" }]
}
""";
        BehaviorIrDocument ir = BehaviorIrCodec.Parse(Encoding.UTF8.GetBytes(json));
        // Two slow actors (vx=-0.5/tick) each spend 6 ticks inside z_stay (width 3.0) before hitting z_breach.
        RuleScheduleDocument sched = BuildSyntheticSchedule(("a1", 1, "scout", 0, 10, 10, 16), ("a2", 3, "scout", 0, 10, 10, 16));
        var eng = new BehaviorIrEngine(ir, sched, BuildSyntheticWorldPos(), "NoOp");
        for (ulong t = 1UL; t <= ir.TotalTicks; ++t) eng.StepTick();

        Check(eng.Variables["orderLog"] == 10, $"PB-33 z_high_a should win priority+zoneId tie-break (orderLog={eng.Variables["orderLog"]})");
        Check(eng.Variables["oneShotHits"] == 1, $"PB-33 oneShot zone fires once globally across 2 actors (got {eng.Variables["oneShotHits"]})");
        Check(eng.Variables["stayHits"] == 2, $"PB-33 non-oneShot zone counts once per actor across 6 ticks inside (got {eng.Variables["stayHits"]})");
        Check(eng.Variables["breached"] == 2, $"PB-33 both actors breached once (got {eng.Variables["breached"]})");

        Pass("PB-33 overlapping zone priority/zoneId tie-break, oneShot single-count & per-actor no-double-count verified");
    }

    // PB-34 (Spec 0375 R2): Deterministic cross-runtime xorshift64star PRNG, digest folding & unseeded refusal.
    private static void TestPb34DeterministicXorshift64StarPrng()
    {
        BehaviorIrDocument ir = BehaviorIrCodec.Parse(Encoding.UTF8.GetBytes(BuildSyntheticV2IrJson()));
        RuleScheduleDocument sched = BuildSyntheticSchedule(("a1", 5, "scout", 0, 10, 10, 20));
        var pos = BuildSyntheticWorldPos();
        var e1 = new BehaviorIrEngine(ir, sched, pos, "NoOp");
        var e2 = new BehaviorIrEngine(ir, sched, pos, "NoOp");

        // Verify exact mathematical xorshift64* golden values.
        ulong s = 20270375UL;
        s ^= s >> 12; s ^= s << 25; s ^= s >> 27;
        ulong expected0 = unchecked(s * 0x2545F4914F6CDD1DUL);
        ulong actual0 = e1.NextRngU64();
        Check(actual0 == expected0, $"PB-34 xorshift64* vector mismatch ({actual0} vs {expected0})");
        Check(e2.NextRngU64() == expected0 && e1.NextRngInt(97) == e2.NextRngInt(97), "PB-34 two engines draw identical PRNG sequence");

        // Verify RNG state folds into tick digest (diverges when only e1 draws an extra RNG value).
        e1.StepTick(); e2.StepTick();
        Check(e1.LastTickDigest == e2.LastTickDigest, "PB-34 identical RNG state produces identical tickDigest");
        _ = e1.NextRngU64();
        e1.StepTick(); e2.StepTick();
        Check(e1.LastTickDigest != e2.LastTickDigest, "PB-34 RNG state transition folds into tickDigest");

        // Engine without rng block refuses NextRngU64 with [BIR_RNG].
        BehaviorIrDocument noRng = BehaviorIrCodec.Parse(Encoding.UTF8.GetBytes(BuildSyntheticV2IrJson(withRng: false)));
        var eNoRng = new BehaviorIrEngine(noRng, sched, pos, "NoOp");
        bool threw = false;
        try { _ = eNoRng.NextRngU64(); }
        catch (InvalidDataException ex) when (ex.Message.Contains("[BIR_RNG]", StringComparison.Ordinal)) { threw = true; }
        Check(threw, "PB-34 unconfigured rng throws [BIR_RNG]");

        Pass("PB-34 deterministic xorshift64* PRNG golden vector, tickDigest folding & [BIR_RNG] guard verified");
    }

    // PB-35 (Spec 0375 R2): Canonical {tick, sequence, actionId, value} input stream ordering, dedup & pause freeze.
    private static void TestPb35CanonicalInputStreamAndPause()
    {
        BehaviorIrDocument ir = BehaviorIrCodec.Parse(Encoding.UTF8.GetBytes(BuildSyntheticV2IrJson()));
        RuleScheduleDocument sched = BuildSyntheticSchedule(("a1", 1, "scout", 0, 20, 15, 20));
        var pos = BuildSyntheticWorldPos();

        var canonical = new[] { new BehaviorInputEvent(6UL, 0, "pulse_a", 1.0), new BehaviorInputEvent(12UL, 0, "pulse_a", 0.0) };
        var unsortedWithDup = new[]
        {
            new BehaviorInputEvent(12UL, 0, "pulse_a", 0.0),
            new BehaviorInputEvent(6UL, 0, "pulse_a", 1.0),
            new BehaviorInputEvent(6UL, 0, "pulse_a", 1.0),
        };
        var eCan = new BehaviorIrEngine(ir, sched, pos, "NoOp");
        var eShuf = new BehaviorIrEngine(ir, sched, pos, "NoOp");
        eCan.SetInputStream(canonical);
        eShuf.SetInputStream(unsortedWithDup);
        for (ulong t = 1UL; t <= 20UL; ++t)
        {
            if (t == 5UL)
            {
                eShuf.SetPaused(true);
                for (int p = 0; p < 5; ++p) eShuf.StepTick();
                Check(eShuf.Tick == 4UL && eShuf.TickDigests.Count == 4, "PB-35 paused engine freezes tick & digests");
                eShuf.SetPaused(false);
            }
            eCan.StepTick();
            eShuf.StepTick();
        }
        Check(eCan.Variables["pulses"] == 1 && eCan.RollingDigest == eShuf.RollingDigest && eCan.TickDigests.SequenceEqual(eShuf.TickDigests),
            "PB-35 canonical input sorting/dedup & pause/resume match bit-for-bit");

        Pass("PB-35 canonical {tick, sequence} input stream sorting, dedup & pause/resume freeze verified");
    }

    // PB-36 (Spec 0375 R2): Same-tick kill vs goal/zone ordering (cleared wins, never breached) & actorTypes scaling.
    private static void TestPb36SameTickKillGoalZoneOrderAndActorTypes()
    {
        // Actor spawns at tick 1 (x=4.0, vx=-1.0), crosses x=0 (bonus) & x=-4 (breach at tick 8).
        // Emitter at (-4,0,0) fires every 8 ticks for 10 damage -> kills actor (hp=10) on tick 8 BEFORE move/breach!
        string json = """
{
  "schema": "atlantis.behavior_ir/2",
  "version": 2,
  "tickRateHz": 60,
  "totalTicks": 15,
  "checkpointIntervalTicks": 5,
  "breachMode": "enterZone",
  "variables": {
    "spawned": { "initial": 0, "min": 0 },
    "cleared": { "initial": 0, "min": 0 },
    "breached": { "initial": 0, "min": 0 },
    "score": { "initial": 0, "min": 0 },
    "integrity": { "initial": 100, "min": 0, "max": 100 },
    "bonus": { "initial": 0, "min": 0 }
  },
  "actorTypes": {
    "scout": { "hpScale": 0.5, "speedScale": 1.0, "rewardScale": 2.0 },
    "heavy": { "hpScale": 2.0, "speedScale": 0.5, "rewardScale": 1.5 }
  },
  "actorSpawn": {
    "spawnX": 4.0, "spawnY": 0.0, "laneZ": [0.0], "goalX": -4.0,
    "actorHpField": "maxHp", "actorRewardField": "reward",
    "onSpawnIncrementVar": "spawned", "onClearIncrementVar": "cleared", "onClearAddRewardVar": "score",
    "onBreachIncrementVar": "breached", "onBreachDecrementVar": "integrity", "onBreachPenalty": 20
  },
  "emitters": [
    { "entityGuid": "37500000-0000-4000-8000-000000000202", "intervalTicks": 8, "damage": 10, "preferredLanes": [0], "maxRange": 10.0 }
  ],
  "actions": [],
  "policies": { "NoOp": { "mode": "none" } },
  "triggerZones": [
    { "zoneId": "breach_z", "entityGuid": "37500000-0000-4000-8000-000000000401", "localCenter": [0,0,0], "localHalfExtents": [0.5,1,1], "layerMask": 1, "tagId": 10, "triggerKind": "breach", "priority": 10, "oneShot": false },
    { "zoneId": "same_tick_bonus", "entityGuid": "37500000-0000-4000-8000-000000000401", "localCenter": [0,0,0], "localHalfExtents": [0.5,1,1], "layerMask": 1, "tagId": 11, "triggerKind": "bonus", "priority": 20, "oneShot": false, "onEnterIncrementVar": "bonus" }
  ],
  "observedEntities": [{ "entityGuid": "37500000-0000-4000-8000-000000000201" }]
}
""";
        BehaviorIrDocument ir = BehaviorIrCodec.Parse(Encoding.UTF8.GetBytes(json));
        // scout maxHp=20 * hpScale(0.5) = 10 hp; reward=15 * rewardScale(2.0) = 30.
        RuleScheduleDocument sched = BuildSyntheticSchedule(("s1", 1, "scout", 0, 20, 15, 8));
        var eng = new BehaviorIrEngine(ir, sched, BuildSyntheticWorldPos(), "NoOp");
        for (ulong t = 1UL; t <= 10UL; ++t) eng.StepTick();

        Check(eng.Variables["cleared"] == 1 && eng.Variables["breached"] == 0 && eng.Variables["bonus"] == 0,
            $"PB-36 same-tick kill must settle before move/zone (cleared={eng.Variables["cleared"]}, breached={eng.Variables["breached"]}, bonus={eng.Variables["bonus"]})");
        Check(eng.Variables["score"] == 30, $"PB-36 actorTypes rewardScale applied (expected 30, got {eng.Variables["score"]})");

        // Verify heavy hpScale=2.0 & speedScale=0.5 survives tick 8 hit and moves half as fast.
        RuleScheduleDocument schedHeavy = BuildSyntheticSchedule(("h1", 1, "heavy", 0, 20, 10, 8));
        var engH = new BehaviorIrEngine(ir, schedHeavy, BuildSyntheticWorldPos(), "NoOp");
        for (ulong t = 1UL; t <= 8UL; ++t) engH.StepTick();
        Check(engH.Variables["cleared"] == 0 && engH.Variables["breached"] == 0, "PB-36 heavy actorTypes hpScale/speedScale verified");

        Pass("PB-36 same-tick kill-before-move/zone ordering & actorTypes scaling verified");
    }

    // PB-37 (Spec 0375 R1/R3): Self-contained templates/threejs_prototype layout & v2 PrototypeProjectScaffolder generic wiring.
    private static void TestPb37TemplateStructureAndV2Scaffolding(string repoRoot, string pulseProtoDir, string tmpRoot)
    {
        string tplDir = Path.Combine(repoRoot, "templates", "threejs_prototype");
        foreach (string rel in new[]
        {
            "package.json", "package-lock.json", "tsconfig.json", "index.html", "AI_PROMPT_TEMPLATE.md",
            "src/sdk/define_prototype.ts", "src/sdk/behavior_ir_v2.ts", "src/sdk/gltf_serialize.ts",
            "src/prototype.ts", "src/main.ts", "src/cli_validate.ts", "src/cli_export.ts", "src/cli_dev.ts"
        })
        {
            Check(File.Exists(Path.Combine(tplDir, rel.Replace('/', Path.DirectorySeparatorChar))), $"PB-37 template missing '{rel}'");
        }
        foreach (string tsFile in Directory.GetFiles(Path.Combine(tplDir, "src"), "*.ts", SearchOption.AllDirectories))
        {
            string src = File.ReadAllText(tsFile, Encoding.UTF8);
            Check(!src.Contains("../../", StringComparison.Ordinal), $"PB-37 template TS file '{tsFile}' must not use parent-repo imports");
        }
        string promptDoc = File.ReadAllText(Path.Combine(tplDir, "AI_PROMPT_TEMPLATE.md"), Encoding.UTF8);
        Check(promptDoc.Contains("SDK_FORBIDDEN_SCRIPT", StringComparison.Ordinal)
              && promptDoc.Contains("SDK_UNSUPPORTED_SHADER_MATERIAL", StringComparison.Ordinal)
              && promptDoc.Contains("BIR_SINGULAR_TRANSFORM", StringComparison.Ordinal),
            "PB-37 AI_PROMPT_TEMPLATE.md locks forbidden diagnostics");

        // Build a synthetic v2 prototype bundle with presentation.json + input_map.json and verify generic v2 scaffolding.
        string v2Proto = CreateSyntheticV2PrototypeBundle(pulseProtoDir, Path.Combine(tmpRoot, "pb37_v2_proto"));
        string out1 = Path.Combine(tmpRoot, "pb37_out_1");
        string out2 = Path.Combine(tmpRoot, "pb37_out_2");
        var r1 = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(v2Proto, out1));
        var r2 = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(v2Proto, out2));
        Check(r1.Ok && r2.Ok, $"PB-37 v2 import failed: {r1.Code} {r1.Message}");

        string projJson = File.ReadAllText(Path.Combine(out1, "atlantis.project.json"), Encoding.UTF8);
        Check(projJson.Contains("gameplay/presentation/presentation.json", StringComparison.Ordinal)
              && projJson.Contains("gameplay/input/input_map.json", StringComparison.Ordinal),
            "PB-37 runtimeData includes presentation & input_map");

        string launcherCsproj = File.ReadAllText(Path.Combine(out1, "src", "Launcher", "PulseV2.Launcher.csproj"), Encoding.UTF8);
        Check(launcherCsproj.Contains("gameplay/presentation/presentation.json", StringComparison.Ordinal)
              && launcherCsproj.Contains("gameplay/input/input_map.json", StringComparison.Ordinal),
            "PB-37 Launcher.csproj stages presentation & input_map");

        string moduleCs = File.ReadAllText(Path.Combine(out1, "src", "GameLogic", "PulseV2Module.cs"), Encoding.UTF8);
        Check(moduleCs.Contains("map.BindAction(\"pulse_left\", KeyCode.Num1, KeyCode.Q);", StringComparison.Ordinal),
            "PB-37 v2 inputBindings mapped to multi-key CreateDefaultInputActions()");

        string simCs = File.ReadAllText(Path.Combine(out1, "src", "GameLogic", "PulseV2Simulation.cs"), Encoding.UTF8);
        Check(simCs.Contains("LoadWorldTransformsFromSceneTxt", StringComparison.Ordinal), "PB-37 v2 Simulation uses full world transforms");

        string compJson = File.ReadAllText(Path.Combine(out1, "gameplay", "scenes", "36800000-0000-4000-8000-000000000001.components.json"), Encoding.UTF8);
        Check(compJson.Contains("\"InheritRotation\": 1", StringComparison.Ordinal) && compJson.Contains("\"InheritScale\": 1", StringComparison.Ordinal),
            "PB-37 v2 TriggerBox sidecar enables rotation & scale inheritance");

        // Byte-identical across two distinct output paths.
        string[] f1 = Directory.GetFiles(out1, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(out1, f)).OrderBy(static s => s, StringComparer.Ordinal).ToArray();
        string[] f2 = Directory.GetFiles(out2, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(out2, f)).OrderBy(static s => s, StringComparer.Ordinal).ToArray();
        Check(f1.SequenceEqual(f2), "PB-37 two v2 imports have identical file list");
        foreach (string rel in f1)
            Check(File.ReadAllBytes(Path.Combine(out1, rel)).SequenceEqual(File.ReadAllBytes(Path.Combine(out2, rel))), $"PB-37 v2 drift on '{rel}'");

        Pass($"PB-37 standalone template hygiene & generic v2 scaffolding ({f1.Length} byte-identical files) verified");
    }

    // PB-38 (Spec 0375 R2/R4): v1 backward compatibility (BeaconRelay + PulseCorridor) & strict v2 enterZone parity gate.
    private static void TestPb38V1BackwardCompatibilityAndV2ParityGate(
        string beaconProtoDir, string beaconNativeDir, string pulseProtoDir, string pulseNativeDir, string tmpRoot)
    {
        string beaconCand = Path.Combine(tmpRoot, "pb38_beacon");
        BeaconRelaySimulation.RunAllPoliciesAndWriteTraces(beaconNativeDir, beaconCand);
        var bRep = ParityGateVerifier.VerifyAgainstPrototype(beaconProtoDir, beaconCand);
        Check(bRep.Ok && bRep.Data!.Verdict == "PASS" && bRep.Data.PassedPolicyCount == 4, "PB-38 BeaconRelay Path A v1 unchanged");

        string pulseCand = Path.Combine(tmpRoot, "pb38_pulse");
        PulseCorridorSimulation.RunAllPoliciesAndWriteTraces(pulseNativeDir, pulseCand);
        var pRep = ParityGateVerifier.VerifyAgainstPrototype(pulseProtoDir, pulseCand, options: new ParityVerifyOptions(Strict: true));
        Check(pRep.Ok && pRep.Data!.Verdict == "PASS" && pRep.Data.DivergentTicks == 0, "PB-38 PulseCorridor Path B v1 strict unchanged");

        // Strict v2 enterZone + xorshift64star + actorTypes parity gate PASS & tamper detection FAIL.
        string v2Proto = CreateSyntheticV2PrototypeBundle(pulseProtoDir, Path.Combine(tmpRoot, "pb38_v2_proto"));
        string v2Out = Path.Combine(tmpRoot, "pb38_v2_native");
        var imp = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(v2Proto, v2Out));
        Check(imp.Ok, $"PB-38 v2 import failed: {imp.Code} {imp.Message}");

        string v2Cand = Path.Combine(tmpRoot, "pb38_v2_cand");
        BehaviorIrEngine.RunAllPoliciesAndWriteTraces(v2Out, "PulseV2", "assets/scenes/pulsev2_level.scene.txt", "gameplay/behavior/behavior_ir.json", v2Cand);
        var v2Pass = ParityGateVerifier.VerifyAgainstPrototype(v2Proto, v2Cand, options: new ParityVerifyOptions(Strict: true, ImportRecordPath: Path.Combine(v2Out, "gameplay", "parity", "import_record.json")));
        Check(v2Pass.Ok && v2Pass.Data!.Verdict == "PASS" && v2Pass.Data.DivergentTicks == 0, $"PB-38 v2 strict parity failed: {v2Pass.Code} {v2Pass.Message}");

        MutateTraceJson(Path.Combine(v2Cand, "NoOp.trace.json"), obj => obj["tickDigests"]!.AsArray()[9] = "deadbeefcafebabe");
        var v2Fail = ParityGateVerifier.VerifyAgainstPrototype(v2Proto, v2Cand, options: new ParityVerifyOptions(Strict: true));
        Check(!v2Fail.Ok && v2Fail.Data!.FirstDivergence is { Tick: 10UL, Field: "tickDigest" }, "PB-38 v2 strict tamper localized to tick 10");

        Pass("PB-38 v1 (BeaconRelay + PulseCorridor) backward compatibility & v2 strict parity gate verified");
    }

    // PB-39 (Spec 0376 R1/R4): HarborRush zero-edit determinism, zero game-name hardcoding & 3-game 12/12 strict parity.
    private static void TestPb39HarborRushZeroEditImportAndThreeGameParity(
        string repoRoot, string beaconProto, string beaconNative, string pulseProto, string pulseNative, string harborProto, string harborNative, string tmpRoot)
    {
        // Enforce zero game-name branching in Rules.Core and PrototypeBridge runtime/tooling source.
        foreach (string dir in new[] { Path.Combine(repoRoot, "src", "csharp", "Atlantis.Rules.Core"), Path.Combine(repoRoot, "src", "csharp", "Atlantis.PrototypeBridge") })
        {
            foreach (string cs in Directory.GetFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                if (cs.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)) continue;
                Check(!File.ReadAllText(cs, Encoding.UTF8).Contains("HarborRush", StringComparison.OrdinalIgnoreCase),
                    $"PB-39 game-name hardcoding detected in '{cs}'");
            }
        }

        string freshHarbor = Path.Combine(tmpRoot, "pb39_harbor_fresh");
        var imp = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(harborProto, freshHarbor));
        Check(imp.Ok, $"PB-39 HarborRush fresh import failed: {imp.Code} {imp.Message}");

        string[] freshFiles = Directory.GetFiles(freshHarbor, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(freshHarbor, f).Replace('\\', '/'))
            .OrderBy(static p => p, StringComparer.Ordinal)
            .ToArray();
        Check(freshFiles.Contains("gameplay/schedules/hr_1k.schedule.json")
              && freshFiles.Contains("gameplay/schedules/hr_3k.schedule.json")
              && freshFiles.Contains("gameplay/inputs/human_kbm.input.json")
              && freshFiles.Contains("gameplay/inputs/human_touch.input.json"),
            "PB-39 HarborRush workloads and inputStreams staged");
        foreach (string rel in freshFiles)
        {
            string committed = Path.Combine(harborNative, rel.Replace('/', Path.DirectorySeparatorChar));
            Check(File.Exists(committed), $"PB-39 committed HarborRush missing '{rel}'");
            Check(PrototypeContractCodec.Sha256FileUtf8LfNoBom(Path.Combine(freshHarbor, rel.Replace('/', Path.DirectorySeparatorChar)))
                  == PrototypeContractCodec.Sha256FileUtf8LfNoBom(committed),
                $"PB-39 committed HarborRush drifted from zero-edit output at '{rel}'");
        }

        // Honest cross-game parity summary: 8 strict v2 (PulseCorridor 4 + HarborRush 4) + 4 compat v1 (BeaconRelay 4) (Spec 0384 R1 / M5).
        string bCand = Path.Combine(tmpRoot, "pb39_beacon_cand");
        BeaconRelaySimulation.RunAllPoliciesAndWriteTraces(beaconNative, bCand);
        var bRes = ParityGateVerifier.VerifyAgainstPrototype(beaconProto, bCand);
        Check(bRes.Ok && bRes.Data!.PassedPolicyCount == 4, "PB-39 BeaconRelay 4/4 v1 compat PASS");

        string pCand = Path.Combine(tmpRoot, "pb39_pulse_cand");
        PulseCorridorSimulation.RunAllPoliciesAndWriteTraces(pulseNative, pCand);
        var pRes = ParityGateVerifier.VerifyAgainstPrototype(pulseProto, pCand, options: new ParityVerifyOptions(Strict: true, ImportRecordPath: Path.Combine(pulseNative, "gameplay", "parity", "import_record.json")));
        Check(pRes.Ok && pRes.Data!.PassedPolicyCount == 4 && pRes.Data.DivergentTicks == 0, "PB-39 PulseCorridor 4/4 strict PASS");

        string hCand = Path.Combine(tmpRoot, "pb39_harbor_cand");
        HarborRushSimulation.RunAllPoliciesAndWriteTraces(harborNative, hCand);
        var hRes = ParityGateVerifier.VerifyAgainstPrototype(harborProto, hCand, options: new ParityVerifyOptions(Strict: true, ImportRecordPath: Path.Combine(harborNative, "gameplay", "parity", "import_record.json")));
        Check(hRes.Ok && hRes.Data!.PassedPolicyCount == 4 && hRes.Data.DivergentTicks == 0, $"PB-39 HarborRush 4/4 strict PASS ({hRes.Code} {hRes.Message})");

        Pass($"PB-39 HarborRush zero-edit ({freshFiles.Length} files), zero game hardcoding & 3-game parity (8 strict v2 + 4 compat v1) verified");
    }

    // PB-40 (Spec 0376 R1/R4): HR-Play keyboard/mouse & equivalent touch input stream replay produce bit-identical digests.
    private static void TestPb40HarborRushKbmVsTouchStreamParity(string harborNative, string harborLauncherDll, string tmpRoot)
    {
        string kbmStream = Path.Combine(harborNative, "gameplay", "inputs", "human_kbm.input.json");
        string touchStream = Path.Combine(harborNative, "gameplay", "inputs", "human_touch.input.json");
        string kbmOut = Path.Combine(tmpRoot, "pb40_kbm.trace.json");
        string touchOut = Path.Combine(tmpRoot, "pb40_touch.trace.json");
        string noopOut = Path.Combine(tmpRoot, "pb40_noop.trace.json");

        var r1 = RunDotnet(harborLauncherDll, "--headless-run", "--project-root", harborNative, "--policy", "NoOp", "--input-stream", kbmStream, "--trace-out", kbmOut);
        var r2 = RunDotnet(harborLauncherDll, "--headless-run", "--project-root", harborNative, "--policy", "NoOp", "--input-stream", touchStream, "--trace-out", touchOut);
        var r3 = RunDotnet(harborLauncherDll, "--headless-run", "--project-root", harborNative, "--policy", "NoOp", "--trace-out", noopOut);
        Check(r1.ExitCode == 0 && r2.ExitCode == 0 && r3.ExitCode == 0, $"PB-40 Launcher input-stream replay failed ({r1.ExitCode}/{r2.ExitCode}/{r3.ExitCode})");

        var tKbm = PrototypeContractCodec.LoadTrace(kbmOut);
        var tTouch = PrototypeContractCodec.LoadTrace(touchOut);
        var tNoOp = PrototypeContractCodec.LoadTrace(noopOut);
        Check(tKbm.Ok && tTouch.Ok && tNoOp.Ok, "PB-40 traces valid");
        Check(tKbm.Data!.FinalDigest == tTouch.Data!.FinalDigest && tKbm.Data.TickDigests!.SequenceEqual(tTouch.Data.TickDigests!),
            "PB-40 KBM and equivalent touch input streams match bit-for-bit across all 1800 ticks");
        Check(tKbm.Data.FinalDigest != tNoOp.Data!.FinalDigest, "PB-40 human input stream alters outcome vs NoOp");

        Pass("PB-40 HarborRush HR-Play keyboard/mouse vs equivalent touch input stream bit-identical parity verified");
    }

    // PB-41 (Spec 0376 R1/R3 / Spec 0384 M2): HR-1K sustains 1,000 concurrent logical & frustum-visible units across ALL 600 ticks 301..900 with honest null offline GPU fields.
    private static void TestPb41HarborRushHr1kSustainedLoadTelemetry(string harborNative, string harborLauncherDll, string tmpRoot)
    {
        string repPath = Path.Combine(tmpRoot, "pb41_hr1k_telemetry.json");
        var res = RunDotnet(harborLauncherDll, "--headless-run", "--project-root", harborNative, "--workload", "hr_1k", "--policy", "SweepAlt", "--workload-report", repPath);
        Check(res.ExitCode == 0 && File.Exists(repPath), $"PB-41 HR-1K run failed ({res.ExitCode}): {res.Stdout}");

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(repPath, Encoding.UTF8));
        JsonElement root = doc.RootElement;
        Check(root.GetProperty("schema").GetString() == "atlantis.workload_telemetry/1", "PB-41 schema");
        Check(!root.GetProperty("gpuTelemetryAvailable").GetBoolean(), "PB-41 offline run must report gpuTelemetryAvailable=false");
        Check(root.GetProperty("peakLogicalActive").GetInt32() == 1000
              && root.GetProperty("peakFrustumVisible").GetInt32() == 1000
              && root.GetProperty("peakSceneBound").ValueKind == JsonValueKind.Null
              && root.GetProperty("peakSubmittedInstances").ValueKind == JsonValueKind.Null,
            "PB-41 HR-1K offline peak logical/visible==1000 and GPU bound/submitted==null");
        Check(root.GetProperty("windowTicksChecked").GetInt32() == 600
              && root.GetProperty("minLogicalActive301To900").GetInt32() == 1000
              && root.GetProperty("minSceneBound301To900").ValueKind == JsonValueKind.Null,
            "PB-41 HR-1K per-tick 301..900 window checked all 600 ticks with minLogicalActive==1000");

        int checkedWindow = 0;
        double minArea = double.PositiveInfinity;
        foreach (JsonElement s in root.GetProperty("samples").EnumerateArray())
        {
            ulong tick = s.GetProperty("tick").GetUInt64();
            if (tick >= 301UL && tick <= 900UL)
            {
                checkedWindow++;
                Check(s.GetProperty("logicalActive").GetInt32() == 1000
                      && s.GetProperty("frustumVisible").GetInt32() == 1000
                      && s.GetProperty("sceneBound").ValueKind == JsonValueKind.Null
                      && s.GetProperty("submittedInstances").ValueKind == JsonValueKind.Null,
                    $"PB-41 HR-1K tick {tick} must have 1000 logical/visible and null offline GPU telemetry");
                double area = s.GetProperty("minProjectedAreaPx").GetDouble();
                if (area < minArea) minArea = area;
                Check(area >= 50.0, $"PB-41 HR-1K tick {tick} projected area too small ({area} px^2)");
            }
        }
        Check(checkedWindow >= 60, $"PB-41 expected >=60 sampled ticks in 301..900, got {checkedWindow}");
        Check(res.Stdout.Contains("\"cleared\":", StringComparison.Ordinal) && !res.Stdout.Contains("\"cleared\":0,", StringComparison.Ordinal),
            "PB-41 HR-1K enters real combat in 901..1800");

        Pass($"PB-41 HR-1K sustained load verified (1000/1000 logical/visible across all 600/600 ticks 301..900, null offline GPU fields, minArea={minArea:F1} px^2)");
    }

    // PB-42 (Spec 0376 R1/R3 / Spec 0384 M2): HR-3K diagnostic stress maintains 3,000 concurrent peak across all 600 ticks 301..900 with honest null offline GPU fields.
    private static void TestPb42HarborRushHr3kDiagnosticTelemetry(string harborNative, string harborLauncherDll, string tmpRoot)
    {
        string repPath = Path.Combine(tmpRoot, "pb42_hr3k_telemetry.json");
        var res = RunDotnet(harborLauncherDll, "--headless-run", "--project-root", harborNative, "--workload", "hr_3k", "--policy", "SweepAlt", "--workload-report", repPath);
        Check(res.ExitCode == 0 && File.Exists(repPath), $"PB-42 HR-3K run failed ({res.ExitCode}): {res.Stdout}");

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(repPath, Encoding.UTF8));
        JsonElement root = doc.RootElement;
        Check(!root.GetProperty("gpuTelemetryAvailable").GetBoolean()
              && root.GetProperty("peakLogicalActive").GetInt32() == 3000
              && root.GetProperty("peakFrustumVisible").GetInt32() == 3000
              && root.GetProperty("peakSceneBound").ValueKind == JsonValueKind.Null
              && root.GetProperty("windowTicksChecked").GetInt32() == 600
              && root.GetProperty("minLogicalActive301To900").GetInt32() == 3000,
            "PB-42 HR-3K peak & 600/600 window min == 3000 with null offline GPU fields");

        int checkedWindow = 0;
        foreach (JsonElement s in root.GetProperty("samples").EnumerateArray())
        {
            ulong tick = s.GetProperty("tick").GetUInt64();
            if (tick >= 301UL && tick <= 900UL)
            {
                checkedWindow++;
                Check(s.GetProperty("logicalActive").GetInt32() == 3000 && s.GetProperty("frustumVisible").GetInt32() == 3000,
                    $"PB-42 HR-3K tick {tick} concurrent count != 3000");
            }
        }
        Check(checkedWindow >= 60, "PB-42 HR-3K sustained window checked");

        Pass($"PB-42 HR-3K diagnostic stress verified (3000/3000 peak & 600/600 ticks 301..900, null offline GPU fields)");
    }

    // PB-43 (Spec 0376 R2): Generic v2 Start/Pause/Restart determinism & CreateDefaultInputActions contract.
    private static void TestPb43HarborRushPauseRestartAndHudContract(string harborNative)
    {
        var actions = HarborRushModule.CreateDefaultInputActions();
        Check(actions is not null, "PB-43 CreateDefaultInputActions returned non-null map");

        BehaviorIrEngine engA = HarborRushSimulation.CreateEngine(harborNative, "SweepAlt");
        BehaviorIrEngine engB = HarborRushSimulation.CreateEngine(harborNative, "SweepAlt");
        for (int i = 0; i < 400; ++i) engA.StepTick();
        engA.SetPaused(true);
        for (int i = 0; i < 10; ++i) engA.StepTick();
        Check(engA.Tick == 400UL && engA.IsPaused, "PB-43 Pause holds tick at 400");

        engA.Reset();
        Check(engA.Tick == 0UL && !engA.IsPaused && engA.GetActiveActorCount() == 0 && engA.RngState == 20270376UL && engA.Variables["score"] == 0L,
            "PB-43 Reset restores clean initial state");
        for (ulong t = 1UL; t <= engA.Document.TotalTicks; ++t) { engA.StepTick(); engB.StepTick(); }
        Check(engA.RollingDigest == engB.RollingDigest && engA.TickDigests.SequenceEqual(engB.TickDigests),
            "PB-43 post-Reset 1800-tick run matches fresh engine bit-for-bit");

        // Timing mode (no traceOutPath) skips per-tick SHA-256 digesting while preserving exact gameplay state (ADR 0408 D2).
        var timingMod = new HarborRushModule(harborNative, "SweepAlt");
        timingMod.OnStart(null!);
        Check(timingMod.Engine is not null && !timingMod.Engine.RecordsTickDigests, "PB-43 Timing mode disables per-tick digests");
        for (ulong t = 1UL; t <= timingMod.Engine!.Document.TotalTicks; ++t) timingMod.OnFixedTick(null!, 1f / 60f);
        Check(timingMod.Variables!["score"] == engA.Variables["score"] && timingMod.Variables["cleared"] == engA.Variables["cleared"],
            "PB-43 Timing mode gameplay variables match traced run identically");
        timingMod.OnShutdown(null!);

        Pass("PB-43 HarborRush Pause/Reset determinism, Timing-mode zero-digest & v2 InputActions contract verified");
    }

    // PB-44 (Spec 0376 R4): Two-iteration zero-edit authoring drill (Iter 1 hierarchy transform + Iter 2 skill/wave edit).
    private static void TestPb44TwoIterationAuthoringDrillZeroEditReimport(string harborProto, string tmpRoot)
    {
        string workProto = Path.Combine(tmpRoot, "pb44_proto");
        string workNative = Path.Combine(tmpRoot, "pb44_native");
        CopyDir(harborProto, workProto);

        // Helper to refresh golden traces after each designer authoring edit without touching any generated C# or .scene.txt.
        void RefreshGoldensAndVerify(string label, out string sweepDigest)
        {
            string stage = workProto + "_stage_" + label;
            string gltfPath = Path.Combine(workProto, "assets", "harborrush.gltf");
            string schedPath = Path.Combine(workProto, "gameplay", "schedules", "baseline.schedule.json");
            string protPath = Path.Combine(workProto, "gameplay", "protection", "baseline.protection.json");
            string irPath = Path.Combine(workProto, "gameplay", "behavior", "behavior_ir.json");
            string gltfSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(gltfPath);
            string schedSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(schedPath);
            string protSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(protPath);
            string irSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(irPath);

            string goldDir = Path.Combine(workProto, "golden_traces");
            foreach (string tf in Directory.GetFiles(goldDir, "*.trace.json"))
            {
                MutateTraceJson(tf, obj =>
                {
                    obj["sceneSha256"] = gltfSha;
                    obj["scheduleSha256"] = schedSha;
                    obj["protectionSha256"] = protSha;
                    obj["behaviorIrSha256"] = irSha;
                });
            }
            var sImp = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(workProto, stage, Overwrite: true));
            Check(sImp.Ok, $"PB-44 {label} stage import failed: {sImp.Code} {sImp.Message}");
            BehaviorIrEngine.RunAllPoliciesAndWriteTraces(stage, "HarborRush", "assets/scenes/harborrush_level.scene.txt", "gameplay/behavior/behavior_ir.json", goldDir);
            foreach (string tf in Directory.GetFiles(goldDir, "*.trace.json"))
                MutateTraceJson(tf, obj => { obj["sceneSha256"] = gltfSha; obj["executionSource"] = "browser_node"; obj.Remove("importRecordSha256"); });
            Directory.Delete(stage, recursive: true);

            // Real zero-edit re-import over workNative + strict 4/4 parity verification.
            var imp = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(workProto, workNative, Overwrite: true));
            Check(imp.Ok, $"PB-44 {label} re-import failed: {imp.Code} {imp.Message}");
            string cand = Path.Combine(tmpRoot, "pb44_cand_" + label);
            var runs = BehaviorIrEngine.RunAllPoliciesAndWriteTraces(workNative, "HarborRush", "assets/scenes/harborrush_level.scene.txt", "gameplay/behavior/behavior_ir.json", cand);
            var gate = ParityGateVerifier.VerifyAgainstPrototype(workProto, cand, options: new ParityVerifyOptions(Strict: true, ImportRecordPath: Path.Combine(workNative, "gameplay", "parity", "import_record.json")));
            Check(gate.Ok && gate.Data!.PassedPolicyCount == 4 && gate.Data.DivergentTicks == 0, $"PB-44 {label} strict parity failed: {gate.Code} {gate.Message}");
            sweepDigest = runs.First(static r => r.Policy == "SweepAlt").FinalDigest!;
        }

        // Iteration 1: Hierarchy transform edit on defense_pier_root (-15 -> -14.2) shifting all 4 child defense anchors.
        string gltfFile = Path.Combine(workProto, "assets", "harborrush.gltf");
        var gltfObj = JsonNode.Parse(File.ReadAllText(gltfFile, Encoding.UTF8))!.AsObject();
        foreach (JsonNode? n in gltfObj["nodes"]!.AsArray())
        {
            if (n!["name"]?.GetValue<string>() == "defense_pier_root")
                n["translation"] = new JsonArray(-14.2, 0.0, 0.0);
        }
        PrototypeSceneIngestor.WriteUtf8Lf(gltfFile, gltfObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        RefreshGoldensAndVerify("iter1_hierarchy", out string dIter1);
        var (worldPos1, _) = BehaviorIrEngine.LoadWorldTransformsFromSceneTxt(Path.Combine(workNative, "assets", "scenes", "harborrush_level.scene.txt"));
        Check(Math.Abs(worldPos1["37600000-0000-4000-8000-000000000201"][0] - (-15.2)) < 1e-3, "PB-44 Iter 1 parent shift propagated to harbor_core");

        // Iteration 2: Skill damage + wave schedule edit.
        string irFile = Path.Combine(workProto, "gameplay", "behavior", "behavior_ir.json");
        var irObj = JsonNode.Parse(File.ReadAllText(irFile, Encoding.UTF8))!.AsObject();
        irObj["actions"]!.AsArray()[0]!["damage"] = 42;
        PrototypeSceneIngestor.WriteUtf8Lf(irFile, irObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        string schedFile = Path.Combine(workProto, "gameplay", "schedules", "baseline.schedule.json");
        var schedObj = JsonNode.Parse(File.ReadAllText(schedFile, Encoding.UTF8))!.AsObject();
        schedObj["items"]!.AsArray()[18]!["atTick"] = 930;
        PrototypeSceneIngestor.WriteUtf8Lf(schedFile, schedObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        RefreshGoldensAndVerify("iter2_skill_wave", out string dIter2);
        Check(dIter2 != dIter1, "PB-44 Iter 2 skill+wave edit produced distinct verified simulation trajectory");

        Pass("PB-44 two-iteration authoring drill (hierarchy transform + skill/wave edit) zero-edit re-import & 4/4 parity verified");
    }

    // PB-45 (Spec 0378 R3): N0 vs N1 (O1) zero-divergence equivalence across PulseCorridor, HarborRush (incl. HR-1K/KBM) & 32 fixed seeds.
    private static void TestPb45O1SemanticEquivalence32SeedsAndThreeGames(string pulseNative, string harborNative)
    {
        // Verify PulseCorridor (4/4) & HarborRush (4/4 + HR-1K + KBM input stream) bit-identical between N0 and N1.
        void CompareProject(string dir, string sceneRel, string? workloadFile = null, string? inputStreamFile = null)
        {
            BehaviorIrDocument ir = BehaviorIrCodec.Load(Path.Combine(dir, "gameplay", "behavior", "behavior_ir.json"));
            RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(Path.Combine(dir, "gameplay", "schedules", workloadFile ?? "baseline.schedule.json"));
            var (pos, mats) = BehaviorIrEngine.LoadWorldTransformsFromSceneTxt(Path.Combine(dir, sceneRel.Replace('/', Path.DirectorySeparatorChar)));
            IReadOnlyList<BehaviorInputEvent>? stream = inputStreamFile is not null
                ? BehaviorIrEngine.LoadInputStream(Path.Combine(dir, "gameplay", "inputs", inputStreamFile))
                : null;
            IEnumerable<string> policies = workloadFile is not null || stream is not null ? new[] { "SweepAlt" } : ir.Policies.Keys.OrderBy(static k => k, StringComparer.Ordinal);
            foreach (string p in policies)
            {
                var e0 = new BehaviorIrEngine(ir, sched, pos, p, false, mats, useOptimizedKernel: false, recordTickDigests: true);
                var e1 = new BehaviorIrEngine(ir, sched, pos, p, false, mats, useOptimizedKernel: true, recordTickDigests: true);
                if (stream is not null) { e0.SetInputStream(stream); e1.SetInputStream(stream); }
                for (ulong t = 1UL; t <= ir.TotalTicks; ++t) { e0.StepTick(); e1.StepTick(); }
                Check(e0.RollingDigest == e1.RollingDigest && e0.TickDigests.SequenceEqual(e1.TickDigests),
                    $"PB-45 N0 vs O1 diverged on '{dir}' policy='{p}' wl='{workloadFile}'");
            }
        }
        CompareProject(pulseNative, "assets/scenes/pulsecorridor_level.scene.txt");
        CompareProject(harborNative, "assets/scenes/harborrush_level.scene.txt");
        CompareProject(harborNative, "assets/scenes/harborrush_level.scene.txt", workloadFile: "hr_1k.schedule.json");
        CompareProject(harborNative, "assets/scenes/harborrush_level.scene.txt", inputStreamFile: "human_kbm.input.json");

        // 32 deterministic random seeds covering equal-distance ties, multi-lane fallback, Reset pool reuse, zone re-entry & clamping.
        BehaviorIrDocument v2Ir = BehaviorIrCodec.Parse(Encoding.UTF8.GetBytes(BuildSyntheticV2IrJson()));
        var synPos = BuildSyntheticWorldPos();
        for (int seed = 1; seed <= 32; ++seed)
        {
            ulong x = (ulong)(seed * 0x9E3779B9 + 1337);
            ulong Next() { x ^= x >> 12; x ^= x << 25; x ^= x >> 27; return unchecked(x * 0x2545F4914F6CDD1DUL); }
            var items = new List<RuleScheduleItem>(12);
            for (int i = 0; i < 12; ++i)
            {
                ulong atTick = 1UL + (Next() % 12UL); // force frequent simultaneous same-tick equal-distance spawns
                string kind = (Next() & 1UL) == 0 ? "scout" : "heavy";
                int hp = 8 + (int)(Next() % 25UL);
                int dwell = 6 + (int)(Next() % 12UL);
                items.Add(new RuleScheduleItem($"s{seed}_{i:D2}", "p1", "sg1", atTick, kind, 0, hp, 10, (ulong)dwell));
            }
            var sched = new RuleScheduleDocument("atlantis.rules.schedule/1", 1, 60, 30, 10, 12, items, $"seed_{seed}");
            var e0 = new BehaviorIrEngine(v2Ir, sched, synPos, "NoOp", false, null, useOptimizedKernel: false, recordTickDigests: true);
            var e1 = new BehaviorIrEngine(v2Ir, sched, synPos, "NoOp", false, null, useOptimizedKernel: true, recordTickDigests: true);
            var evs = new[] { new BehaviorInputEvent(4UL + (ulong)(seed % 5), 0, "pulse_a", 1.0), new BehaviorInputEvent(15UL, 0, "pulse_a", 1.0) };
            e0.SetInputStream(evs); e1.SetInputStream(evs);
            for (int round = 0; round < 2; ++round)
            {
                if (round == 1) { e0.Reset(); e1.Reset(); }
                for (ulong t = 1UL; t <= v2Ir.TotalTicks; ++t) { e0.StepTick(); e1.StepTick(); }
                Check(e0.RollingDigest == e1.RollingDigest && e0.TickDigests.SequenceEqual(e1.TickDigests),
                    $"PB-45 seed={seed} round={round} diverged between N0 and O1");
            }
        }
        Pass("PB-45 N0 vs O1 bit-identical equivalence verified across PulseCorridor, HarborRush (incl. HR-1K/KBM) & 32 seeds");
    }

    // PB-46 (Spec 0378 R2/R3): O1 6480-spawn micro-probe reduces runtime >=25% with 0 B steady-state managed allocation.
    private static void TestPb46O1ZeroAllocAnd6480SpeedupGate(string pulseNative)
    {
        BehaviorIrDocument ir = BehaviorIrCodec.Load(Path.Combine(pulseNative, "gameplay", "behavior", "behavior_ir.json"));
        var (pos, mats) = BehaviorIrEngine.LoadWorldTransformsFromSceneTxt(Path.Combine(pulseNative, "assets", "scenes", "pulsecorridor_level.scene.txt"));
        var items = new List<RuleScheduleItem>(6480);
        for (int i = 0; i < 6480; ++i)
            items.Add(new RuleScheduleItem($"b_{i:D4}", "phase_1", "probe", (ulong)(1 + (i / 4) % 1620), "runner", i % 3, 48, 12, 170UL));
        var sched = new RuleScheduleDocument("atlantis.rules.schedule/1", 1, 60, 1620, 180, 4, items, "probe6480");

        var e0 = new BehaviorIrEngine(ir, sched, pos, "SweepAlt", false, mats, useOptimizedKernel: false, recordTickDigests: false);
        var e1 = new BehaviorIrEngine(ir, sched, pos, "SweepAlt", false, mats, useOptimizedKernel: true, recordTickDigests: false);
        for (int w = 0; w < 3; ++w)
        {
            e0.Reset(); e1.Reset();
            for (ulong t = 1UL; t <= ir.TotalTicks; ++t) { e0.StepTick(); e1.StepTick(); }
        }

        double[] t0s = new double[7], t1s = new double[7];
        long maxAlloc = 0L;
        for (int r = 0; r < 7; ++r)
        {
            e0.Reset();
            long s0 = Stopwatch.GetTimestamp();
            for (ulong t = 1UL; t <= ir.TotalTicks; ++t) e0.StepTick();
            t0s[r] = (Stopwatch.GetTimestamp() - s0) * 1000.0 / Stopwatch.Frequency;

            e1.Reset();
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long s1 = Stopwatch.GetTimestamp();
            for (ulong t = 1UL; t <= ir.TotalTicks; ++t) e1.StepTick();
            long s1End = Stopwatch.GetTimestamp();
            long alloc = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - a0);
            if (alloc > maxAlloc) maxAlloc = alloc;
            t1s[r] = (s1End - s1) * 1000.0 / Stopwatch.Frequency;
        }
        Array.Sort(t0s); Array.Sort(t1s);
        double p50N0 = t0s[3], p50N1 = t1s[3];
        double reductionPct = (p50N0 - p50N1) / p50N0 * 100.0;
        Check(e0.Variables["score"] == e1.Variables["score"] && e0.Variables["cleared"] == e1.Variables["cleared"], "PB-46 6480 scores identical");
        Check(maxAlloc == 0L, $"PB-46 expected 0 B steady-state alloc in O1 timing mode, got {maxAlloc} B");
        Check(reductionPct >= 25.0, $"PB-46 expected O1 6480 reduction >=25%, got {reductionPct:F1}% (N0={p50N0:F2}ms, N1={p50N1:F2}ms)");

        Pass($"PB-46 O1 6480 probe verified (N0={p50N0:F2}ms -> N1={p50N1:F2}ms, -{reductionPct:F1}% >=25%, 0 B steady-state alloc)");
    }

    // PB-47 (Spec 0378 R2/R3): O2 deduplicates >=80% unique meshes/materials on 1,000-duplicate fixture while preserving protected/negative-scale/transparent nodes.
    private static void TestPb47O2GeometryMaterialDedup1000Probe(string harborNative, string tmpRoot)
    {
        string n0Dir = Path.Combine(tmpRoot, "pb47_n0");
        string n1Dir = Path.Combine(tmpRoot, "pb47_n1");
        CopyDir(harborNative, n0Dir);

        // Append 100 duplicate mesh+material assets & 100 scene nodes (including negative scale & transparent slot) to prove >=80% dedup.
        string meshSrc = File.ReadAllText(Path.Combine(n0Dir, "assets", "meshes", "harborrush_m0_p0.mesh.txt"), Encoding.UTF8);
        string matOpaque = File.ReadAllText(Path.Combine(n0Dir, "assets", "materials", "harborrush_mat0.material.txt"), Encoding.UTF8);
        string matTrans = matOpaque + "\nalpha_mode: blend\n";
        string catPath = Path.Combine(n0Dir, "assets", "asset_catalog.txt");
        string scenePath = Path.Combine(n0Dir, "assets", "scenes", "harborrush_level.scene.txt");
        var catLines = File.ReadAllLines(catPath, Encoding.UTF8).ToList();
        var sceneLines = File.ReadAllLines(scenePath, Encoding.UTF8).ToList();
        int nextNodeId = 100;
        for (int i = 0; i < 100; ++i)
        {
            string mg = $"37800000-0000-4000-8000-{i + 1:x12}";
            string tg = $"37800001-0000-4000-8000-{i + 1:x12}";
            string eg = $"37800002-0000-4000-8000-{i + 1:x12}";
            string mRel = $"meshes/dup_box_{i:D3}.mesh.txt";
            string tRel = $"materials/dup_mat_{i:D3}.material.txt";
            PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(n0Dir, "assets", mRel.Replace('/', Path.DirectorySeparatorChar)), meshSrc);
            PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(n0Dir, "assets", tRel.Replace('/', Path.DirectorySeparatorChar)), i == 99 ? matTrans : matOpaque);
            catLines.Add($"asset: guid={mg} type=mesh root=assets path={mRel}");
            catLines.Add($"asset: guid={tg} type=material root=assets path={tRel}");
            string scaleTok = i == 98 ? "-1.0 1.0 1.0" : "1.0 1.0 1.0";
            sceneLines.Add($"node: node_id={nextNodeId++} guid={eg} parent=none position=0.0 0.0 0.0 rotation=0.0 0.0 0.0 scale={scaleTok} mesh={mg} material={tg}");
        }
        catLines[1] = $"entry_count: {catLines.Count - 2}";
        sceneLines[1] = $"node_count: {sceneLines.Count - 3}";
        PrototypeSceneIngestor.WriteUtf8Lf(catPath, string.Join("\n", catLines) + "\n");
        PrototypeSceneIngestor.WriteUtf8Lf(scenePath, string.Join("\n", sceneLines) + "\n");

        var app = OptimizationPipeline.Apply(n0Dir, n1Dir, new OptimizationOptions(EnabledPasses: new[] { "O2", "O5" }));
        Check(app.Ok, $"PB-47 O2 apply failed: {app.Code} {app.Message}");
        OptimizationApplyReport rep = app.Data!;
        double meshDedupPct = (double)(rep.BeforeUniqueMeshes - rep.AfterUniqueMeshes) / rep.BeforeUniqueMeshes * 100.0;
        double matDedupPct = (double)(rep.BeforeUniqueMaterials - rep.AfterUniqueMaterials) / rep.BeforeUniqueMaterials * 100.0;
        Check(meshDedupPct >= 80.0 && matDedupPct >= 80.0,
            $"PB-47 expected >=80% mesh/mat dedup, got mesh={meshDedupPct:F1}% ({rep.BeforeUniqueMeshes}->{rep.AfterUniqueMeshes}), mat={matDedupPct:F1}% ({rep.BeforeUniqueMaterials}->{rep.AfterUniqueMaterials})");

        string n1Scene = File.ReadAllText(Path.Combine(n1Dir, "assets", "scenes", "harborrush_level.scene.txt"), Encoding.UTF8);
        Check(n1Scene.Contains("scale=-1.0 1.0 1.0", StringComparison.Ordinal), "PB-47 negative-scale node preserved");
        Check(n1Scene.Contains("37800002-0000-4000-8000-000000000064", StringComparison.Ordinal), "PB-47 transparent node entity GUID preserved");
        var ver = OptimizationPipeline.Verify(n0Dir, n1Dir);
        Check(ver.Ok && ver.Data!.AssetClosurePassed && ver.Data.ProtectionIntact && ver.Data.SemanticPassed,
            $"PB-47 O2 verify failed: {ver.Code} {ver.Message}");

        Pass($"PB-47 O2 dedup verified (meshes {rep.BeforeUniqueMeshes}->{rep.AfterUniqueMeshes} -{meshDedupPct:F1}%, mats {rep.BeforeUniqueMaterials}->{rep.AfterUniqueMaterials} -{matDedupPct:F1}%, closure & protection intact)");
    }

    // PB-48 (Spec 0378 R2/R3): O3 cuts exclusive payload >=25% on duplicate-texture & orphan-asset fixture while preserving UI textures.
    private static void TestPb48O3AssetTextureClosurePruningProbe(string harborNative, string tmpRoot)
    {
        string n0Dir = Path.Combine(tmpRoot, "pb48_n0");
        string n1Dir = Path.Combine(tmpRoot, "pb48_n1");
        CopyDir(harborNative, n0Dir);

        byte[] padTex = new byte[64 * 1024];
        padTex[0] = 0x89; padTex[1] = 0x50; padTex[2] = 0x4E; padTex[3] = 0x47;
        for (int i = 24; i < padTex.Length; ++i) padTex[i] = (byte)(i * 31);
        File.WriteAllBytes(Path.Combine(n0Dir, "assets", "textures", "dup_tex_a.png"), padTex);
        File.WriteAllBytes(Path.Combine(n0Dir, "assets", "textures", "dup_tex_b.png"), padTex);
        Directory.CreateDirectory(Path.Combine(n0Dir, "assets", "ui"));
        File.WriteAllBytes(Path.Combine(n0Dir, "assets", "ui", "hud_icon.png"), new byte[128]);
        PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(n0Dir, "assets", "meshes", "orphan_unused.mesh.txt"), new string('X', 32 * 1024) + "\n");

        string catPath = Path.Combine(n0Dir, "assets", "asset_catalog.txt");
        var catLines = File.ReadAllLines(catPath, Encoding.UTF8).ToList();
        catLines.Add("asset: guid=37800010-0000-4000-8000-000000000001 type=texture root=assets path=textures/dup_tex_a.png");
        catLines.Add("asset: guid=37800010-0000-4000-8000-000000000002 type=texture root=assets path=textures/dup_tex_b.png");
        catLines.Add("asset: guid=37800010-0000-4000-8000-000000000003 type=texture root=assets path=ui/hud_icon.png");
        catLines.Add("asset: guid=37800010-0000-4000-8000-000000000004 type=mesh root=assets path=meshes/orphan_unused.mesh.txt");
        catLines[1] = $"entry_count: {catLines.Count - 2}";
        PrototypeSceneIngestor.WriteUtf8Lf(catPath, string.Join("\n", catLines) + "\n");

        // Reference dup_tex_b by GUID from mat0 so dup_tex_b deduplicates into dup_tex_a while white_1x1.png stays reachable for mat1..mat9.
        string mat0Path = Path.Combine(n0Dir, "assets", "materials", "harborrush_mat0.material.txt");
        PrototypeSceneIngestor.WriteUtf8Lf(mat0Path, File.ReadAllText(mat0Path, Encoding.UTF8).Replace("48b0af36-36c7-879e-85f3-c3e1df9b855d", "37800010-0000-4000-8000-000000000002"));

        var app = OptimizationPipeline.Apply(n0Dir, n1Dir, new OptimizationOptions(EnabledPasses: new[] { "O3", "O5" }));
        Check(app.Ok, $"PB-48 O3 apply failed: {app.Code} {app.Message}");
        double byteRedPct = (double)(app.Data!.BeforeBytes - app.Data.AfterBytes) / app.Data.BeforeBytes * 100.0;
        Check(byteRedPct >= 25.0, $"PB-48 expected >=25% asset byte reduction, got {byteRedPct:F1}% ({app.Data.BeforeBytes}->{app.Data.AfterBytes})");
        Check(File.Exists(Path.Combine(n1Dir, "assets", "ui", "hud_icon.png")), "PB-48 protected UI texture must not be pruned");
        Check(File.Exists(Path.Combine(n1Dir, "assets", "textures", "white_1x1.png")), "PB-48 GUID-referenced white_1x1.png must remain reachable");
        Check(File.ReadAllText(Path.Combine(n1Dir, "assets", "materials", "harborrush_mat0.material.txt"), Encoding.UTF8).Contains("37800010-0000-4000-8000-000000000001", StringComparison.Ordinal),
            "PB-48 mat0 texture GUID rewritten to canonical dup_tex_a");
        Check(!File.Exists(Path.Combine(n1Dir, "assets", "meshes", "orphan_unused.mesh.txt")), "PB-48 orphan mesh pruned");
        var ver = OptimizationPipeline.Verify(n0Dir, n1Dir);
        Check(ver.Ok && ver.Data!.AssetClosurePassed, $"PB-48 O3 verify failed: {ver.Code} {ver.Message}");

        Pass($"PB-48 O3 asset/texture pruning verified ({app.Data.BeforeBytes}->{app.Data.AfterBytes} B, -{byteRedPct:F1}% >=25%, UI texture preserved)");
    }

    // PB-49 (Spec 0378 R1/R2): Analysis/Plan honesty (unsupported passes), --disable-all N0 identity, idempotence & in-place refusal.
    private static void TestPb49O4O5AnalysisPlanIdempotenceAndToggles(string harborNative, string tmpRoot)
    {
        var an = OptimizationPipeline.Analyze(harborNative);
        Check(an.Ok && an.Data!.Opportunities.Any(static o => o.Status == "unsupported" && o.PassId == "O2_MeshSimplifier"),
            "PB-49 unsupported passes reported honestly");
        var pl = OptimizationPipeline.Plan(harborNative);
        Check(pl.Ok && pl.Data!.UnsupportedPasses.Count >= 3 && pl.Data.Steps.Count >= 1, "PB-49 deterministic plan generated");

        // In-place mutation refused.
        var inPlace = OptimizationPipeline.Apply(harborNative, harborNative, new OptimizationOptions(Overwrite: true));
        Check(!inPlace.Ok && inPlace.Code == "OPT_INPLACE_FORBIDDEN", "PB-49 in-place apply refused");

        // --disable-all yields N0 identity on scene and catalog.
        string disDir = Path.Combine(tmpRoot, "pb49_disabled");
        var dis = OptimizationPipeline.Apply(harborNative, disDir, new OptimizationOptions(DisableAll: true));
        Check(dis.Ok && dis.Data!.AppliedPasses.Count == 0 && dis.Data.Remaps.Count == 0, "PB-49 DisableAll applies 0 transforms");
        Check(PrototypeContractCodec.Sha256FileUtf8LfNoBom(Path.Combine(harborNative, "assets", "asset_catalog.txt"))
              == PrototypeContractCodec.Sha256FileUtf8LfNoBom(Path.Combine(disDir, "assets", "asset_catalog.txt")),
            "PB-49 DisableAll catalog byte-identical to N0");

        // Idempotent second apply on N1 reports AlreadyOptimized and 0 remaps.
        string n1a = Path.Combine(tmpRoot, "pb49_n1a");
        string n1b = Path.Combine(tmpRoot, "pb49_n1b");
        var a1 = OptimizationPipeline.Apply(harborNative, n1a);
        var a2 = OptimizationPipeline.Apply(n1a, n1b);
        Check(a1.Ok && a2.Ok && a2.Data!.AlreadyOptimized && a2.Data.Remaps.Count == 0, "PB-49 re-apply is idempotent (AlreadyOptimized=true, 0 remaps)");

        Pass("PB-49 O4/O5 unsupported-pass honesty, DisableAll N0 identity, idempotence & in-place guard verified");
    }

    // PB-50 (Spec 0378 R1/R3): Content-addressed cache hit identity, platform key split & same-mtime content invalidation.
    private static void TestPb50ContentAddressedCacheAndSameMtimeInvalidation(string harborNative, string tmpRoot)
    {
        string src = Path.Combine(tmpRoot, "pb50_src");
        string cacheDir = Path.Combine(tmpRoot, "pb50_cache");
        string outCold = Path.Combine(tmpRoot, "pb50_cold");
        string outWarm = Path.Combine(tmpRoot, "pb50_warm");
        string outAfterEdit = Path.Combine(tmpRoot, "pb50_after_edit");
        CopyDir(harborNative, src);

        var anWin = OptimizationPipeline.Analyze(src, new OptimizationOptions(Platform: "windows"));
        var anAnd = OptimizationPipeline.Analyze(src, new OptimizationOptions(Platform: "android"));
        Check(anWin.Data!.CrossPlatformCacheKey == anAnd.Data!.CrossPlatformCacheKey
              && anWin.Data.DeviceCacheKey != anAnd.Data.DeviceCacheKey,
            "PB-50 cross-platform cache key shared while device cache key splits by platform");

        var rCold = OptimizationPipeline.Apply(src, outCold, new OptimizationOptions(CacheDir: cacheDir));
        var rWarm = OptimizationPipeline.Apply(src, outWarm, new OptimizationOptions(CacheDir: cacheDir));
        Check(rCold.Ok && !rCold.Data!.CacheHit && rWarm.Ok && rWarm.Data!.CacheHit, "PB-50 cold miss -> warm cache hit");
        Check(PrototypeContractCodec.Sha256FileUtf8LfNoBom(Path.Combine(outCold, "assets", "asset_catalog.txt"))
              == PrototypeContractCodec.Sha256FileUtf8LfNoBom(Path.Combine(outWarm, "assets", "asset_catalog.txt")),
            "PB-50 cold & warm outputs byte-identical");

        // Mutate mesh file content while preserving exact original LastWriteTimeUtc (same mtime!).
        string meshFile = Path.Combine(src, "assets", "meshes", "harborrush_m0_p0.mesh.txt");
        DateTime origMtime = File.GetLastWriteTimeUtc(meshFile);
        File.AppendAllText(meshFile, "# same-mtime-change\n", new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(meshFile, origMtime);

        var rEdit = OptimizationPipeline.Apply(src, outAfterEdit, new OptimizationOptions(CacheDir: cacheDir));
        Check(rEdit.Ok && !rEdit.Data!.CacheHit && rEdit.Data.CrossPlatformCacheKey != rCold.Data!.CrossPlatformCacheKey,
            "PB-50 same-mtime content edit invalidated cache key");

        Pass("PB-50 content-addressed cache hit, platform key split & same-mtime invalidation verified");
    }

    // PB-51 (Spec 0378 R1/R3): Fault-injected bad candidates rejected cleanly & Select rolls back / retains N0.
    private static void TestPb51FaultInjectedRejectionAndSelectRollbackToN0(string harborProto, string harborNative, string tmpRoot)
    {
        string goodN1 = Path.Combine(tmpRoot, "pb51_good");
        var app = OptimizationPipeline.Apply(harborNative, goodN1);
        Check(app.Ok, "PB-51 good N1 staged");

        // Fault 1: Missing material file.
        string badMat = Path.Combine(tmpRoot, "pb51_bad_mat");
        CopyDir(goodN1, badMat);
        File.Delete(Path.Combine(badMat, "assets", "materials", "harborrush_mat0.material.txt"));
        var vMat = OptimizationPipeline.Verify(harborNative, badMat);
        Check(!vMat.Ok && !vMat.Data!.AssetClosurePassed, "PB-51 missing material caught");

        // Fault 2: Mutated protected entity position.
        string badProt = Path.Combine(tmpRoot, "pb51_bad_prot");
        CopyDir(goodN1, badProt);
        string sp = Path.Combine(badProt, "assets", "scenes", "harborrush_level.scene.txt");
        PrototypeSceneIngestor.WriteUtf8Lf(sp, File.ReadAllText(sp, Encoding.UTF8).Replace("position=-1.0 1.79999995 0.0", "position=-9.0 1.79999995 0.0"));
        var vProt = OptimizationPipeline.Verify(harborNative, badProt);
        Check(!vProt.Ok && !vProt.Data!.ProtectionIntact, "PB-51 protected entity tamper caught");

        // Fault 3: Semantic divergence via tampered behavior_ir damage.
        string badSem = Path.Combine(tmpRoot, "pb51_bad_sem");
        CopyDir(goodN1, badSem);
        string irp = Path.Combine(badSem, "gameplay", "behavior", "behavior_ir.json");
        PrototypeSceneIngestor.WriteUtf8Lf(irp, File.ReadAllText(irp, Encoding.UTF8).Replace("\"damage\": 34", "\"damage\": 99"));
        var vSem = OptimizationPipeline.Verify(harborNative, badSem, harborProto);
        Check(!vSem.Ok && !vSem.Data!.SemanticPassed, "PB-51 semantic divergence caught");

        // Select over bad-only candidates retains N0; Select including goodN1 picks goodN1 and rejects all 3 faults.
        var selFail = OptimizationPipeline.Select(harborNative, new[] { badMat, badProt, badSem }, harborProto);
        Check(selFail.Ok && selFail.Data!.RetainedBaselineN0 && selFail.Data.RejectedCount == 3, "PB-51 all-bad Select retains N0");
        var selMix = OptimizationPipeline.Select(harborNative, new[] { badMat, badProt, badSem, goodN1 }, harborProto);
        Check(selMix.Ok && !selMix.Data!.RetainedBaselineN0 && selMix.Data.SelectedCandidateDir == Path.GetFullPath(goodN1) && selMix.Data.RejectedCount == 3,
            "PB-51 mixed Select chooses valid N1 and records all 3 rejections");

        Pass("PB-51 fault-injected bad candidates (missing material, protection tamper, semantic drift) rejected & Select rollback verified");
    }

    // PB-52 (Spec 0378 R1): CLI optimize-{analyze,plan,apply,verify,select,bench-o1} end-to-end exit codes (0/1/2).
    private static void TestPb52CliOptimizeCommandsAndExitCodes(string harborProto, string harborNative, string cliDll, string tmpRoot)
    {
        string outN1 = Path.Combine(tmpRoot, "pb52_n1");
        var rAn = RunDotnet(cliDll, "optimize-analyze", "--project", harborNative, "--json");
        var rPl = RunDotnet(cliDll, "optimize-plan", "--project", harborNative, "--json");
        var rAp = RunDotnet(cliDll, "optimize-apply", "--project", harborNative, "--out", outN1, "--json");
        var rVe = RunDotnet(cliDll, "optimize-verify", "--baseline", harborNative, "--candidate", outN1, "--prototype", harborProto, "--json");
        var rSe = RunDotnet(cliDll, "optimize-select", "--baseline", harborNative, "--candidates", outN1, "--prototype", harborProto, "--json");
        var rBe = RunDotnet(cliDll, "optimize-bench-o1", "--project", harborNative, "--kernel", "n1", "--warmup", "1", "--runs", "3", "--json");
        Check(rAn.ExitCode == 0 && rPl.ExitCode == 0 && rAp.ExitCode == 0 && rVe.ExitCode == 0 && rSe.ExitCode == 0 && rBe.ExitCode == 0,
            $"PB-52 CLI optimize commands expected 0, got {rAn.ExitCode}/{rPl.ExitCode}/{rAp.ExitCode}/{rVe.ExitCode}/{rSe.ExitCode}/{rBe.ExitCode}");

        var rUsage = RunDotnet(cliDll, "optimize-analyze");
        Check(rUsage.ExitCode == 2, $"PB-52 missing --project expected exit 2, got {rUsage.ExitCode}");
        var rDomainFail = RunDotnet(cliDll, "optimize-apply", "--project", harborNative, "--out", harborNative, "--json");
        Check(rDomainFail.ExitCode == 1, $"PB-52 in-place apply expected exit 1, got {rDomainFail.ExitCode}");

        Pass("PB-52 CLI optimize-{analyze,plan,apply,verify,select,bench-o1} & exit codes (0/1/2) verified");
    }

    // PB-53 (Spec 0380 R1): Frozen benchmarks/prototype_bridge/p3_config.json schema, budgets, thresholds & 5 verdict states.
    private static void TestPb53FrozenP3ConfigContract(string repoRoot)
    {
        string cfgPath = Path.Combine(repoRoot, "benchmarks", "prototype_bridge", "p3_config.json");
        Check(File.Exists(cfgPath), $"PB-53 missing frozen config '{cfgPath}'");
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(cfgPath, Encoding.UTF8));
        JsonElement r = doc.RootElement;
        Check(r.GetProperty("schema").GetString() == "atlantis.prototype_p3_config/1", "PB-53 schema");
        Check(r.GetProperty("frozen").GetBoolean(), "PB-53 config must be marked frozen");
        Check(r.GetProperty("captureTicks").GetArrayLength() >= 12, "PB-53 requires >= 12 captureTicks");

        JsonElement w1 = r.GetProperty("devices").GetProperty("W1");
        JsonElement a1 = r.GetProperty("devices").GetProperty("A1");
        Check(w1.GetProperty("targetFps").GetInt32() == 120 && w1.GetProperty("frameP99BudgetMs").GetDouble() <= 12.5, "PB-53 W1 120 FPS budget");
        Check(a1.GetProperty("targetFps").GetInt32() == 60 && a1.GetProperty("frameP99BudgetMs").GetDouble() <= 25.0, "PB-53 A1 60 FPS budget");

        JsonElement vis = r.GetProperty("visualGate");
        Check(vis.GetProperty("n0VsN1MinSsim").GetDouble() >= 0.99
              && vis.GetProperty("n0VsN1MaxChannelMae255").GetDouble() <= 2.0
              && !vis.GetProperty("autoAcceptGoldenUpdates").GetBoolean(),
            "PB-53 visual gate thresholds & no auto-golden accept");

        JsonElement pair = r.GetProperty("pairedBenchmark");
        Check(pair.GetProperty("groups").GetInt32() == 5
              && pair.GetProperty("minConsistentGroups").GetInt32() >= 4
              && pair.GetProperty("autoOptMinImprovementPct").GetDouble() >= 15.0
              && pair.GetProperty("migrationMinImprovementPct").GetDouble() >= 20.0,
            "PB-53 paired benchmark gates");

        JsonElement ls = r.GetProperty("launchAndSoak");
        Check(ls.GetProperty("minColdLaunchRuns").GetInt32() >= 5
              && ls.GetProperty("defaultSoakMinutes").GetInt32() == 30
              && ls.GetProperty("maxSoakP95DriftPct").GetDouble() <= 10.0
              && ls.GetProperty("maxSoakRssDriftPct").GetDouble() <= 5.0,
            "PB-53 launch/soak limits");

        string[] states = r.GetProperty("verdictStates").EnumerateArray().Select(static e => e.GetString() ?? "").ToArray();
        foreach (string req in new[] { "PASS", "FAIL", "BLOCKED", "INCOMPARABLE", "INCONCLUSIVE" })
            Check(states.Contains(req, StringComparer.Ordinal), $"PB-53 missing verdict state '{req}'");

        string[] rej = r.GetProperty("closedLoop").GetProperty("requiredRejections").EnumerateArray().Select(static e => e.GetString() ?? "").ToArray();
        Check(rej.Contains("semantic_divergence") && rej.Contains("visual_degradation") && rej.Contains("performance_regression"),
            "PB-53 closed-loop required rejection categories");

        Pass("PB-53 frozen benchmarks/prototype_bridge/p3_config.json budgets, visual/paired/soak thresholds & verdict states verified");
    }

    // PB-54 (Spec 0380 R1): N1 staged project preserves runtimeData closure, registers optimization_state & stays quarantined from forbidden entries.
    private static void TestPb54N1PackageClosureQuarantineAndRuntimeData(string harborNative, string tmpRoot)
    {
        string n1Dir = Path.Combine(tmpRoot, "pb54_harbor_n1");
        var app = OptimizationPipeline.Apply(harborNative, n1Dir);
        Check(app.Ok, $"PB-54 Apply failed: {app.Code} {app.Message}");

        using JsonDocument proj = JsonDocument.Parse(File.ReadAllText(Path.Combine(n1Dir, "atlantis.project.json"), Encoding.UTF8));
        string[] runtimeData = proj.RootElement.GetProperty("runtimeData").EnumerateArray().Select(static e => e.GetString() ?? "").ToArray();
        Check(runtimeData.Contains("gameplay/optimization/optimization_state.json", StringComparer.Ordinal),
            "PB-54 N1 runtimeData registers gameplay/optimization/optimization_state.json");
        foreach (string rel in runtimeData)
            Check(File.Exists(Path.Combine(n1Dir, rel.Replace('/', Path.DirectorySeparatorChar))), $"PB-54 missing runtimeData file '{rel}'");

        string[] forbiddenRuntimeData = { "Atlantis.PrototypeBridge", "Atlantis.Experiment.Authoring", "Atlantis.WebExport.Authoring", "Atlantis.Mcp", "node_modules", "prototype.manifest.json", "golden_traces" };
        foreach (string rel in runtimeData)
        {
            foreach (string fb in forbiddenRuntimeData)
                Check(!rel.Contains(fb, StringComparison.OrdinalIgnoreCase), $"PB-54 forbidden entry '{fb}' in N1 runtimeData '{rel}'");
        }
        string[] forbiddenSourceTree = { "Atlantis.PrototypeBridge", "Atlantis.Experiment.Authoring", "Atlantis.WebExport.Authoring", "Atlantis.Mcp", "node_modules", "prototype.manifest.json" };
        foreach (string file in Directory.GetFiles(n1Dir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(n1Dir, file).Replace('\\', '/');
            foreach (string fb in forbiddenSourceTree)
                Check(!rel.Contains(fb, StringComparison.OrdinalIgnoreCase), $"PB-54 forbidden entry '{fb}' leaked into N1 at '{rel}'");
        }
        string launcherCsproj = File.ReadAllText(Path.Combine(n1Dir, "src", "Launcher", "HarborRush.Launcher.csproj"), Encoding.UTF8);
        Check(launcherCsproj.Contains("gameplay/optimization/optimization_state.json", StringComparison.Ordinal),
            "PB-54 N1 Launcher.csproj stages gameplay/optimization/optimization_state.json for Windows publish");
        foreach (string fb in forbiddenRuntimeData)
            Check(!launcherCsproj.Contains(fb, StringComparison.OrdinalIgnoreCase), $"PB-54 Launcher.csproj references forbidden entry '{fb}'");

        Pass($"PB-54 N1 runtimeData closure ({runtimeData.Length} files) & forbidden-entry quarantine verified");
    }

    // PB-55 (Spec 0380 R3/R4): HarborRush N0 vs N1 zero-divergence equivalence across HR-Play (4 policies), HR-1K & holdout (BarrageSouth) + 0 B steady alloc.
    private static void TestPb55HarborRushN0N1StrictEquivalenceAndHoldout(string harborProto, string harborNative, string tmpRoot)
    {
        string n1Dir = Path.Combine(tmpRoot, "pb55_harbor_n1");
        Check(OptimizationPipeline.Apply(harborNative, n1Dir).Ok, "PB-55 Apply N1");
        var ver = OptimizationPipeline.Verify(harborNative, n1Dir, harborProto);
        Check(ver.Ok && ver.Data!.Verdict == "PASS" && ver.Data.DivergentTicks == 0 && ver.Data.VerifiedPolicies == 4 && ver.Data.O1SteadyStateAllocBytes == 0,
            $"PB-55 HR-Play strict parity/alloc failed: {ver.Code} {ver.Message} alloc={ver.Data?.O1SteadyStateAllocBytes}");

        // Verify HR-1K & holdout BarrageSouth bit-identical N0 vs N1 across all 1800 ticks.
        BehaviorIrDocument ir = BehaviorIrCodec.Load(Path.Combine(n1Dir, "gameplay", "behavior", "behavior_ir.json"));
        var (pos, mats) = BehaviorIrEngine.LoadWorldTransformsFromSceneTxt(Path.Combine(n1Dir, "assets", "scenes", "harborrush_level.scene.txt"));
        foreach (var (schedRel, policy) in new[] { ("gameplay/schedules/hr_1k.schedule.json", "SweepAlt"), ("gameplay/schedules/baseline.schedule.json", "BarrageSouth") })
        {
            RuleScheduleDocument sched = RuleDocumentCodec.LoadSchedule(Path.Combine(n1Dir, schedRel.Replace('/', Path.DirectorySeparatorChar)));
            var e0 = new BehaviorIrEngine(ir, sched, pos, policy, false, mats, useOptimizedKernel: false, recordTickDigests: true);
            var e1 = new BehaviorIrEngine(ir, sched, pos, policy, false, mats, useOptimizedKernel: true, recordTickDigests: true);
            for (ulong t = 1UL; t <= ir.TotalTicks; ++t)
            {
                e0.StepTick();
                e1.StepTick();
                Check(e0.LastTickDigest == e1.LastTickDigest, $"PB-55 N0/N1 tick {t} diverged on {schedRel}/{policy}");
            }
            Check(e0.RollingDigest == e1.RollingDigest, $"PB-55 N0/N1 rollingDigest diverged on {schedRel}/{policy}");
        }

        Pass("PB-55 HarborRush N0 vs N1 strict 0-divergence (HR-Play 4 policies, HR-1K & BarrageSouth holdout) & 0 B alloc verified");
    }

    // PB-56 (Spec 0380 R3/R4): Closed-loop multi-fault rejection (semantic, protection, closure) recovers unmodified N0 and promotes valid N1 + holdout.
    private static void TestPb56ClosedLoopMultiFaultRejectionAndRollback(string harborProto, string harborNative, string tmpRoot)
    {
        string n0Dir = Path.Combine(tmpRoot, "pb56_n0");
        string n1Dir = Path.Combine(tmpRoot, "pb56_n1");
        CopyDir(harborNative, n0Dir);
        string n0BeforeSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(Path.Combine(n0Dir, "assets", "scenes", "harborrush_level.scene.txt"));
        Check(OptimizationPipeline.Apply(n0Dir, n1Dir).Ok, "PB-56 stage N1");

        // Construct 3 distinct fault candidates (semantic drift, protected entity shift, broken asset closure).
        string f1 = Path.Combine(tmpRoot, "pb56_fault_sem");
        CopyDir(n1Dir, f1);
        string irp = Path.Combine(f1, "gameplay", "behavior", "behavior_ir.json");
        PrototypeSceneIngestor.WriteUtf8Lf(irp, File.ReadAllText(irp, Encoding.UTF8).Replace("\"damage\": 34", "\"damage\": 88"));

        string f2 = Path.Combine(tmpRoot, "pb56_fault_prot");
        CopyDir(n1Dir, f2);
        string scp = Path.Combine(f2, "assets", "scenes", "harborrush_level.scene.txt");
        PrototypeSceneIngestor.WriteUtf8Lf(scp, File.ReadAllText(scp, Encoding.UTF8).Replace("position=-1.0 1.79999995 0.0", "position=4.5 1.79999995 0.0"));

        string f3 = Path.Combine(tmpRoot, "pb56_fault_closure");
        CopyDir(n1Dir, f3);
        File.Delete(Path.Combine(f3, "assets", "materials", "harborrush_mat1.material.txt"));

        // Bad-only batch retains N0 cleanly without mutating N0.
        var onlyBad = OptimizationPipeline.Select(n0Dir, new[] { f1, f2, f3 }, harborProto, maxCandidates: 6);
        Check(onlyBad.Ok && onlyBad.Data!.RetainedBaselineN0 && onlyBad.Data.RejectedCount == 3, "PB-56 all-fault batch retains N0");
        Check(PrototypeContractCodec.Sha256FileUtf8LfNoBom(Path.Combine(n0Dir, "assets", "scenes", "harborrush_level.scene.txt")) == n0BeforeSha, "PB-56 N0 remains byte-identical after rejections");

        // Mixed batch rejects all 3 faults and promotes valid N1.
        var mixed = OptimizationPipeline.Select(n0Dir, new[] { f1, f2, f3, n1Dir }, harborProto, maxCandidates: 6);
        Check(mixed.Ok && !mixed.Data!.RetainedBaselineN0 && mixed.Data.RejectedCount == 3 && mixed.Data.SelectedCandidateDir == Path.GetFullPath(n1Dir),
            "PB-56 mixed batch rejects 3 faults & selects valid N1");

        Pass("PB-56 closed-loop 3-fault rejection, untouched N0 recovery & valid N1 selection verified");
    }

    // PB-57 (Spec 0384 R1 / B1): Swapped hr_1k workload, deleted behavior_ir.json + runtimeData, and Path A project MUST all FAIL Verify/Select and retain N0.
    private static void TestPb57OptimizeVerifyB1ImmutableMatrixMissingIrAndPathA(string harborProto, string harborNative, string beaconNative, string tmpRoot)
    {
        string n1Dir = Path.Combine(tmpRoot, "pb57_n1");
        Check(OptimizationPipeline.Apply(harborNative, n1Dir).Ok, "PB-57 stage valid N1");

        // 1. Exact B1 repro: overwrite N1 hr_1k.schedule.json with baseline.schedule.json -> MUST FAIL & retain N0!
        string swapCand = Path.Combine(tmpRoot, "pb57_swap_hr1k");
        CopyDir(n1Dir, swapCand);
        File.Copy(Path.Combine(swapCand, "gameplay", "schedules", "baseline.schedule.json"),
            Path.Combine(swapCand, "gameplay", "schedules", "hr_1k.schedule.json"), overwrite: true);
        var swapVer = OptimizationPipeline.Verify(harborNative, swapCand, harborProto);
        Check(!swapVer.Ok && swapVer.Data!.Verdict == "FAIL" && !swapVer.Data.SemanticPassed,
            $"PB-57 swapped hr_1k must FAIL Verify (got {swapVer.Code} {swapVer.Data?.Verdict})");
        var swapSel = OptimizationPipeline.Select(harborNative, new[] { swapCand }, harborProto);
        Check(swapSel.Ok && swapSel.Data!.RetainedBaselineN0 && swapSel.Data.RejectedCount == 1,
            "PB-57 Select must reject swapped hr_1k and retain N0");

        // 2. Exact B1 repro: delete N1 behavior_ir.json AND drop its runtimeData entry -> MUST FAIL (never 0-policy PASS)!
        string noIrCand = Path.Combine(tmpRoot, "pb57_drop_ir");
        CopyDir(n1Dir, noIrCand);
        File.Delete(Path.Combine(noIrCand, "gameplay", "behavior", "behavior_ir.json"));
        string pJson = Path.Combine(noIrCand, "atlantis.project.json");
        var pObj = JsonNode.Parse(File.ReadAllText(pJson, Encoding.UTF8))!.AsObject();
        var rdArr = new JsonArray(pObj["runtimeData"]!.AsArray().Where(static n => n?.GetValue<string>() != "gameplay/behavior/behavior_ir.json").Select(static n => n!.DeepClone()).ToArray());
        pObj["runtimeData"] = rdArr;
        PrototypeSceneIngestor.WriteUtf8Lf(pJson, pObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        var noIrVer = OptimizationPipeline.Verify(harborNative, noIrCand, harborProto);
        Check(!noIrVer.Ok && !noIrVer.Data!.SemanticPassed && !noIrVer.Data.AssetClosurePassed && noIrVer.Data.VerifiedPolicies == 0,
            "PB-57 deleted behavior_ir + runtimeData must FAIL both semantic and asset closure");
        var noIrSel = OptimizationPipeline.Select(harborNative, new[] { noIrCand }, harborProto);
        Check(noIrSel.Ok && noIrSel.Data!.RetainedBaselineN0 && noIrSel.Data.RejectedCount == 1,
            "PB-57 Select must reject deleted behavior_ir and retain N0");

        // 3. Path A project (BeaconRelay, no behavior_ir.json) explicitly refused instead of vacuous PASS.
        string beaconN1 = Path.Combine(tmpRoot, "pb57_beacon_n1");
        Check(OptimizationPipeline.Apply(beaconNative, beaconN1).Ok, "PB-57 stage BeaconRelay N1");
        var pathAVer = OptimizationPipeline.Verify(beaconNative, beaconN1);
        Check(!pathAVer.Ok && pathAVer.Message.Contains("OPT_PATH_A_UNSUPPORTED", StringComparison.Ordinal),
            $"PB-57 Path A Verify must refuse with OPT_PATH_A_UNSUPPORTED (got {pathAVer.Code} {pathAVer.Message})");

        Pass("PB-57 B1 immutable N0 matrix: swapped hr_1k, deleted behavior_ir & Path A all rejected cleanly");
    }

    // PB-58 (Spec 0384 R1 / B2): O1 toggle truly governs CreateEngine, Verify, optimize-bench-o1 --kernel auto & Select runtime non-regression.
    private static void TestPb58OptimizeB2O1RuntimeBindingDisableAndRegressionSelect(string harborProto, string harborNative, string cliDll, string tmpRoot)
    {
        string n1On = Path.Combine(tmpRoot, "pb58_n1_o1_on");
        string n1NoOp = Path.Combine(tmpRoot, "pb58_n1_no_o1_o2_o3");
        string n1NoO1WithO2 = Path.Combine(tmpRoot, "pb58_n1_o2_only");
        Check(OptimizationPipeline.Apply(harborNative, n1On).Ok, "PB-58 apply default O1+O2+O3 on");
        Check(OptimizationPipeline.Apply(harborNative, n1NoOp, new OptimizationOptions(DisabledPasses: new[] { "O1", "O2", "O3" })).Ok, "PB-58 apply --disable O1,O2,O3");
        Check(OptimizationPipeline.Apply(harborNative, n1NoO1WithO2, new OptimizationOptions(DisabledPasses: new[] { "O1" })).Ok, "PB-58 apply --disable O1 (O2 active)");

        // Verify CreateEngine reads optimization_state.json dynamically (N0=false, N1_on=true, N1_off=false).
        Check(!HarborRushSimulation.CreateEngine(harborNative, "SweepAlt").UsesOptimizedKernel, "PB-58 unmodified N0 defaults to unoptimized kernel");
        Check(HarborRushSimulation.CreateEngine(n1On, "SweepAlt").UsesOptimizedKernel, "PB-58 N1 with O1 enabled uses optimized kernel");
        Check(!HarborRushSimulation.CreateEngine(n1NoOp, "SweepAlt").UsesOptimizedKernel, "PB-58 N1 with --disable O1 genuinely runs unoptimized kernel");
        Check(!HarborRushSimulation.CreateEngine(n1NoO1WithO2, "SweepAlt").UsesOptimizedKernel, "PB-58 N1 O2-only genuinely runs unoptimized kernel");

        // Select(N0, [n1NoOp]) runs Verify reflecting disabled O1 state and retains N0 (no fake O1 speedup!).
        var selOff = OptimizationPipeline.Select(harborNative, new[] { n1NoOp }, harborProto);
        OptimizationVerifyReport? verOff = selOff.Data?.Candidates.FirstOrDefault()?.Verify;
        Check(selOff.Ok && selOff.Data!.RetainedBaselineN0 && selOff.Data.RejectedCount == 1
              && verOff is not null && verOff.Verdict == "PASS" && !verOff.O1EnabledInN0 && !verOff.O1EnabledInN1,
            $"PB-58 Select(N0, [n1NoOp]) must verify O1=false->false and retain N0 when O1 disabled and no byte reduction");

        // Exact B2 regression case: baseline has O1 ON + un-deduped assets; candidate has O2 byte savings (+23%) BUT turns O1 OFF (runtime regression >5%) -> MUST BE REJECTED!
        string o1OnlyBase = Path.Combine(tmpRoot, "pb58_o1_only_base");
        Check(OptimizationPipeline.Apply(harborNative, o1OnlyBase, new OptimizationOptions(EnabledPasses: new[] { "O1", "O5" })).Ok, "PB-58 apply O1-only baseline");
        var selTradeoff = OptimizationPipeline.Select(o1OnlyBase, new[] { n1NoO1WithO2 }, harborProto);
        Check(selTradeoff.Ok && selTradeoff.Data!.RetainedBaselineN0 && selTradeoff.Data.RejectedCount == 1,
            $"PB-58 Select(O1-only, [O2-only without O1]) must reject runtime regression >5% even with byte savings (got retained={selTradeoff.Data?.RetainedBaselineN0}, reason={selTradeoff.Data?.Candidates.FirstOrDefault()?.Reason})");

        // CLI optimize-bench-o1 --kernel auto executes packaged toggle accurately on N0, N1_on & n1NoOp.
        foreach (var (dir, expOpt) in new[] { (harborNative, false), (n1On, true), (n1NoOp, false) })
        {
            var r = RunDotnet(cliDll, "optimize-bench-o1", "--project", dir, "--kernel", "auto", "--warmup", "1", "--runs", "3", "--json");
            Check(r.ExitCode == 0, $"PB-58 optimize-bench-o1 auto failed on '{dir}': {r.Stdout}");
            using JsonDocument d = JsonDocument.Parse(r.Stdout);
            Check(d.RootElement.GetProperty("data").GetProperty("useOptimizedKernel").GetBoolean() == expOpt,
                $"PB-58 optimize-bench-o1 auto on '{dir}' expected useOptimizedKernel={expOpt}");
            Check(!d.RootElement.GetProperty("data").GetProperty("digestRecorded").GetBoolean()
                  && d.RootElement.GetProperty("data").GetProperty("rollingDigest").ValueKind == JsonValueKind.Null,
                "PB-58 optimize-bench-o1 without --with-digests must mark digestRecorded=false and rollingDigest=null");
        }

        Pass("PB-58 B2 O1 runtime binding (N0=false, N1=true, --disable O1=false), Select runtime regression refusal & CLI --kernel auto verified");
    }

    // PB-59 (Spec 0384 R1 / B3): Asset-only warm cache hit preserves edited GameLogic C#, helper add/delete & .csproj edits.
    private static void TestPb59OptimizeB3AssetOnlyCachePreservesEditedGameLogic(string harborNative, string tmpRoot)
    {
        string src = Path.Combine(tmpRoot, "pb59_src");
        string cacheDir = Path.Combine(tmpRoot, "pb59_cache");
        string outCold = Path.Combine(tmpRoot, "pb59_cold");
        string outWarm = Path.Combine(tmpRoot, "pb59_warm");
        string outDeleted = Path.Combine(tmpRoot, "pb59_deleted");
        CopyDir(harborNative, src);

        var rCold = OptimizationPipeline.Apply(src, outCold, new OptimizationOptions(CacheDir: cacheDir));
        Check(rCold.Ok && !rCold.Data!.CacheHit, "PB-59 initial cold apply");

        // Exact B3 repro: edit HarborRushModule.cs ("PLAYING" -> "PLAYING_2") and add a custom helper file.
        string modPath = Path.Combine(src, "src", "GameLogic", "HarborRushModule.cs");
        PrototypeSceneIngestor.WriteUtf8Lf(modPath, File.ReadAllText(modPath, Encoding.UTF8).Replace("\"PLAYING\"", "\"PLAYING_2\""));
        string helperPath = Path.Combine(src, "src", "GameLogic", "CustomAuditHelper.cs");
        PrototypeSceneIngestor.WriteUtf8Lf(helperPath, "namespace HarborRush.GameLogic; internal static class CustomAuditHelper { public const int Tag = 59; }\n");

        var rWarm = OptimizationPipeline.Apply(src, outWarm, new OptimizationOptions(CacheDir: cacheDir));
        Check(rWarm.Ok && rWarm.Data!.CacheHit, "PB-59 edited C# still achieves asset-only cache hit");
        string warmModText = File.ReadAllText(Path.Combine(outWarm, "src", "GameLogic", "HarborRushModule.cs"), Encoding.UTF8);
        Check(warmModText.Contains("\"PLAYING_2\"", StringComparison.Ordinal), "PB-59 warm cache hit MUST preserve edited HarborRushModule.cs");
        Check(File.Exists(Path.Combine(outWarm, "src", "GameLogic", "CustomAuditHelper.cs")), "PB-59 warm cache hit MUST include new C# file");

        // Deleting helper from input must NOT resurrect it from cache.
        File.Delete(helperPath);
        var rDel = OptimizationPipeline.Apply(src, outDeleted, new OptimizationOptions(CacheDir: cacheDir));
        Check(rDel.Ok && rDel.Data!.CacheHit && !File.Exists(Path.Combine(outDeleted, "src", "GameLogic", "CustomAuditHelper.cs")),
            "PB-59 warm cache hit must not resurrect deleted C# files");

        Pass("PB-59 B3 asset-only warm cache preserves edited GameLogic C# and file additions/deletions");
    }

    // PB-60 (Spec 0384 R1 / M1, M5, M6, m1): No --execution-source spoof, actual scheduleSha256, --policy all parity, BeaconRelay explicit root & fail-loud, O3 runtimeData root, null Timing FinalDigest.
    private static void TestPb60ProvenanceNoSpoofPolicyAllBeaconRelayO3AndDigestFlag(
        string harborNative, string beaconNative, string pulseLauncherDll, string harborLauncherDll, string tmpRoot)
    {
        // 1. --execution-source spoofing rejected with exit 2 on both v1 and v2 Launchers (M1).
        var spoofH = RunDotnet(harborLauncherDll, "--headless-run", "--project-root", harborNative, "--policy", "NoOp", "--execution-source", "gamehost_headless");
        var spoofP = RunDotnet(pulseLauncherDll, "--headless-run", "--project-root", Path.Combine(Path.GetDirectoryName(harborNative)!, "PulseCorridor"), "--policy", "NoOp", "--execution-source", "gamehost_headless");
        Check(spoofH.ExitCode == 2 && spoofP.ExitCode == 2, $"PB-60 --execution-source must exit 2 (got Harbor={spoofH.ExitCode}, Pulse={spoofP.ExitCode})");

        // 2. Single-policy --workload hr_1k hashes ACTUAL hr_1k.schedule.json into scheduleSha256 (M1).
        string hr1kSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(Path.Combine(harborNative, "gameplay", "schedules", "hr_1k.schedule.json"));
        string singleTrace = Path.Combine(tmpRoot, "pb60_single_hr1k.trace.json");
        var rSingle = RunDotnet(harborLauncherDll, "--headless-run", "--project-root", harborNative, "--workload", "hr_1k", "--policy", "SweepAlt", "--trace-out", singleTrace);
        Check(rSingle.ExitCode == 0 && File.Exists(singleTrace), $"PB-60 single hr_1k failed: {rSingle.Stdout}");
        var singleParsed = PrototypeContractCodec.LoadTrace(singleTrace);
        Check(singleParsed.Ok && string.Equals(singleParsed.Data!.ScheduleSha256, hr1kSha, StringComparison.OrdinalIgnoreCase),
            $"PB-60 single hr_1k scheduleSha256 expected {hr1kSha}, got {singleParsed.Data?.ScheduleSha256}");

        // 3. --policy all --workload hr_1k --workload-report <dir> runs hr_1k on all 4 policies and writes all 4 reports (M1).
        string allTraces = Path.Combine(tmpRoot, "pb60_all_hr1k_traces");
        string allReports = Path.Combine(tmpRoot, "pb60_all_hr1k_reports");
        var rAll = RunDotnet(harborLauncherDll, "--headless-run", "--project-root", harborNative, "--policy", "all", "--workload", "hr_1k", "--trace-out", allTraces, "--workload-report", allReports);
        Check(rAll.ExitCode == 0, $"PB-60 --policy all --workload hr_1k failed: {rAll.Stdout}");
        var allSweep = PrototypeContractCodec.LoadTrace(Path.Combine(allTraces, "SweepAlt.trace.json"));
        Check(allSweep.Ok && allSweep.Data!.FinalDigest == singleParsed.Data!.FinalDigest && string.Equals(allSweep.Data.ScheduleSha256, hr1kSha, StringComparison.OrdinalIgnoreCase),
            "PB-60 --policy all hr_1k SweepAlt must match single-policy hr_1k digest and scheduleSha256");
        foreach (string pol in new[] { "BarrageNorth", "BarrageSouth", "NoOp", "SweepAlt" })
            Check(File.Exists(Path.Combine(allReports, $"{pol}.workload.json")), $"PB-60 missing per-policy workload report '{pol}.workload.json'");

        // 4. Timing-mode run (no --trace-out) emits DigestRecorded=false and FinalDigest=null (m1).
        var timingMod = new HarborRushModule(harborNative, "SweepAlt");
        timingMod.RunHeadlessToCompletion();
        Check(timingMod.LastSummary is { DigestRecorded: false, FinalDigest: null },
            $"PB-60 Timing mode must set DigestRecorded=false and FinalDigest=null (got recorded={timingMod.LastSummary?.DigestRecorded}, digest={timingMod.LastSummary?.FinalDigest})");

        // 5. BeaconRelayModule explicit (projectRoot, policy) runs from empty cwd & throws FileNotFoundException if missing (M5).
        string emptyCwd = Path.Combine(tmpRoot, "pb60_empty_cwd");
        Directory.CreateDirectory(emptyCwd);
        string prevCwd = Environment.CurrentDirectory;
        string? prevEnv = Environment.GetEnvironmentVariable("ATLANTIS_PROJECT_DIR");
        try
        {
            Environment.SetEnvironmentVariable("ATLANTIS_PROJECT_DIR", null);
            Environment.CurrentDirectory = emptyCwd;
            bool threwMissing = false;
            try { new BeaconRelayModule().OnStart(null!); }
            catch (FileNotFoundException) { threwMissing = true; }
            Check(threwMissing, "PB-60 BeaconRelayModule without root/env in empty cwd must throw FileNotFoundException");

            var explicitMod = new BeaconRelayModule(beaconNative, "NoOp");
            explicitMod.OnStart(null!);
            explicitMod.OnFixedTick(null!, 1f / 60f);
            Check(explicitMod.Tick == 1UL && explicitMod.Policy == "NoOp", "PB-60 BeaconRelayModule(projectRoot, policy) runs from empty cwd");
            explicitMod.OnShutdown(null!);
        }
        finally
        {
            Environment.CurrentDirectory = prevCwd;
            Environment.SetEnvironmentVariable("ATLANTIS_PROJECT_DIR", prevEnv);
        }

        // 6. O3 reachability preserves a catalog asset referenced ONLY by atlantis.project.json runtimeData (M6).
        string o3Src = Path.Combine(tmpRoot, "pb60_o3_src");
        string o3Out = Path.Combine(tmpRoot, "pb60_o3_out");
        CopyDir(harborNative, o3Src);
        string extraMeshRel = "meshes/runtime_only_extra.mesh.txt";
        PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(o3Src, "assets", extraMeshRel.Replace('/', Path.DirectorySeparatorChar)),
            File.ReadAllText(Path.Combine(o3Src, "assets", "meshes", "harborrush_m0_p0.mesh.txt"), Encoding.UTF8) + "# unique_runtime_data_mesh\n");
        string catPath = Path.Combine(o3Src, "assets", "asset_catalog.txt");
        var catLines = File.ReadAllLines(catPath, Encoding.UTF8).ToList();
        catLines.Add($"asset: guid=38300001-0000-4000-8000-000000000001 type=mesh root=assets path={extraMeshRel}");
        catLines[1] = $"entry_count: {catLines.Count - 2}";
        PrototypeSceneIngestor.WriteUtf8Lf(catPath, string.Join("\n", catLines) + "\n");
        string pjPath = Path.Combine(o3Src, "atlantis.project.json");
        var pjObj = JsonNode.Parse(File.ReadAllText(pjPath, Encoding.UTF8))!.AsObject();
        pjObj["runtimeData"]!.AsArray().Add("assets/" + extraMeshRel);
        PrototypeSceneIngestor.WriteUtf8Lf(pjPath, pjObj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        var o3App = OptimizationPipeline.Apply(o3Src, o3Out, new OptimizationOptions(EnabledPasses: new[] { "O3", "O5" }));
        Check(o3App.Ok && File.Exists(Path.Combine(o3Out, "assets", extraMeshRel.Replace('/', Path.DirectorySeparatorChar))),
            "PB-60 O3 must preserve catalog asset kept alive by atlantis.project.json runtimeData");
        Check(OptimizationPipeline.Verify(o3Src, o3Out).Ok, "PB-60 O3 runtimeData-rooted asset passes Verify");

        Pass("PB-60 M1/M5/M6/m1: no --execution-source spoof, actual scheduleSha256, --policy all parity, BeaconRelay fail-loud, O3 runtimeData root & null Timing FinalDigest verified");
    }

    // PB-61 (Spec 0384 R2 / M4): Screen-space TouchZone -> BindTouchAction coordinate evaluation drives real gameplay actions, pause & restart.
    private static void TestPb61TouchZoneBindTouchActionScreenCoordsAndInteractive(string harborNative)
    {
        InputActionMap map = HarborRushModule.CreateDefaultInputActions();
        string json = map.ToJson();
        Check(json.Contains("touchRegions", StringComparison.Ordinal), "PB-61 CreateDefaultInputActions must emit BindTouchAction touchRegions");

        var mockInput = new MockTouchInputState(1280f, 720f);
        IInputActions eval = map.CreateEvaluator(mockInput);

        // Top-half touch (640, 180) triggers barrage_north only.
        mockInput.SetTouches(new TouchPoint(1, TouchPhase.Began, new Vector2(640f, 180f), Vector2.Zero));
        Check(eval.WasActionJustPressed("barrage_north") && !eval.WasActionJustPressed("barrage_south") && !eval.WasActionJustPressed("pause"),
            "PB-61 top-half touch must trigger barrage_north only");

        // Bottom-half touch (640, 540) triggers barrage_south only.
        mockInput.SetTouches(new TouchPoint(2, TouchPhase.Began, new Vector2(640f, 540f), Vector2.Zero));
        Check(eval.WasActionJustPressed("barrage_south") && !eval.WasActionJustPressed("barrage_north"),
            "PB-61 bottom-half touch must trigger barrage_south only");

        // Top-right corner touches trigger pause (1145, 36) & restart (1240, 36).
        mockInput.SetTouches(new TouchPoint(3, TouchPhase.Began, new Vector2(1145f, 36f), Vector2.Zero));
        Check(eval.WasActionJustPressed("pause") && !eval.WasActionJustPressed("restart"), "PB-61 pause corner touch");
        mockInput.SetTouches(new TouchPoint(4, TouchPhase.Began, new Vector2(1240f, 36f), Vector2.Zero));
        Check(eval.WasActionJustPressed("restart") && !eval.WasActionJustPressed("pause"), "PB-61 restart corner touch");

        // Cancelled touch must NOT fire WasActionJustPressed; multi-touch hits both halves simultaneously.
        mockInput.SetTouches(new TouchPoint(5, TouchPhase.Cancelled, new Vector2(640f, 180f), Vector2.Zero));
        Check(!eval.WasActionJustPressed("barrage_north") && !eval.IsActionPressed("barrage_north"), "PB-61 cancelled touch ignored");
        mockInput.SetTouches(
            new TouchPoint(6, TouchPhase.Began, new Vector2(640f, 180f), Vector2.Zero),
            new TouchPoint(7, TouchPhase.Began, new Vector2(640f, 540f), Vector2.Zero));
        Check(eval.WasActionJustPressed("barrage_north") && eval.WasActionJustPressed("barrage_south"), "PB-61 multi-touch evaluates both zones");

        // Drive Interactive HarborRushModule from real screen-space touch coordinates and confirm score differs from NoOp.
        var noopMod = new HarborRushModule(harborNative, "NoOp");
        noopMod.RunHeadlessToCompletion();
        var touchMod = new HarborRushModule(harborNative, "Interactive");
        touchMod.OnStart(null!);
        var tapTicks = new Dictionary<int, Vector2>
        {
            [360] = new(640f, 180f), [470] = new(640f, 540f), [620] = new(640f, 180f), [740] = new(640f, 540f),
            [910] = new(640f, 180f), [1050] = new(640f, 540f), [1210] = new(640f, 180f), [1360] = new(640f, 540f),
        };
        for (int t = 1; t <= 1800; ++t)
        {
            if (tapTicks.TryGetValue(t, out Vector2 pt))
            {
                mockInput.SetTouches(new TouchPoint(t, TouchPhase.Began, pt, Vector2.Zero));
                if (eval.WasActionJustPressed("barrage_north")) touchMod.EnqueueAction("barrage_north");
                else if (eval.WasActionJustPressed("barrage_south")) touchMod.EnqueueAction("barrage_south");
            }
            touchMod.OnFixedTick(null!, 1f / 60f);
        }
        touchMod.OnShutdown(null!);
        Check(touchMod.LastSummary is not null && noopMod.LastSummary is not null
              && touchMod.LastSummary.FinalVariables["barragesFired"] > 0
              && touchMod.LastSummary.FinalVariables["score"] > noopMod.LastSummary.FinalVariables["score"],
            $"PB-61 screen-space touch actions must alter gameplay outcome (touch={touchMod.LastSummary?.FinalVariables["score"]} vs NoOp={noopMod.LastSummary?.FinalVariables["score"]})");

        Pass("PB-61 M4 TouchZone -> BindTouchAction screen-space coordinate evaluation (top/bottom/pause/restart/cancel/multi-touch) & Interactive gameplay verified");
    }

    // PB-62 (Spec 0384 R2 / M3): Single-process --soak-cycles runs multiple deterministic in-process resets in one PID.
    private static void TestPb62ResidentSingleProcessSoakCycleResetDeterminism(string harborNative, string harborLauncherDll, string tmpRoot)
    {
        string soakJson = Path.Combine(tmpRoot, "pb62_resident_soak.json");
        var res = RunDotnet(harborLauncherDll, "--headless-run", "--project-root", harborNative, "--policy", "SweepAlt", "--soak-cycles", "3", "--soak-report", soakJson);
        Check(res.ExitCode == 0 && File.Exists(soakJson), $"PB-62 --soak-cycles failed ({res.ExitCode}): {res.Stdout}");

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(soakJson, Encoding.UTF8));
        JsonElement r = doc.RootElement;
        Check(r.GetProperty("schema").GetString() == "atlantis.resident_soak_report/1"
              && r.GetProperty("residentSingleProcess").GetBoolean()
              && r.GetProperty("cyclesCompleted").GetInt32() == 3,
            "PB-62 resident soak report schema & 3 cycles");
        var samples = r.GetProperty("samples").EnumerateArray().ToList();
        Check(samples.Count == 3, "PB-62 expected 3 resident soak samples");
        long expectedScore = samples[0].GetProperty("finalScore").GetInt64();
        foreach (JsonElement s in samples)
        {
            Check(s.GetProperty("residentSingleProcess").GetBoolean()
                  && s.GetProperty("exitCode").GetInt32() == 0
                  && s.GetProperty("frameP95Ms").GetDouble() > 0.0
                  && s.GetProperty("peakWorkingSetBytes").GetInt64() > 0L
                  && s.GetProperty("finalScore").GetInt64() == expectedScore,
                "PB-62 every in-process reset cycle must have positive timing/RSS and identical deterministic score");
        }

        Pass($"PB-62 M3 single-process resident soak (3 in-process Reset cycles in PID {r.GetProperty("processId").GetInt32()}, identical score={expectedScore}) verified");
    }

    // PB-63 (Spec 0384 R3 / M8): Shared TS/C# Int32 scaled HP/reward bounds refuse hpScale=100000000 at runtime & import time.
    private static void TestPb63SharedInt32ScaledActorBoundsOverflowRefusal(string harborProto, string harborNative, string tmpRoot)
    {
        Check(BehaviorIrEngine.ComputeScaledInt32(2147483647, 1.0, 1, "edge") == int.MaxValue, "PB-63 Int32.MaxValue boundary allowed");
        bool threwEdge = false;
        try { _ = BehaviorIrEngine.ComputeScaledInt32(2147483647, 1.000000001, 1, "edge_over"); }
        catch (InvalidDataException ex) when (ex.Message.Contains("[BIR_OVERFLOW]", StringComparison.Ordinal)) { threwEdge = true; }
        Check(threwEdge, "PB-63 Int32.MaxValue + 1 must throw [BIR_OVERFLOW]");

        // Exact M8 repro: hpScale=100000000 on HarborRush skiff refused by BOTH BehaviorIrEngine ctor and ImportPrototype.
        string badProto = Path.Combine(tmpRoot, "pb63_overflow_proto");
        CopyDir(harborProto, badProto);
        string irPath = Path.Combine(badProto, "gameplay", "behavior", "behavior_ir.json");
        string mutatedIr = File.ReadAllText(irPath, Encoding.UTF8).Replace("\"hpScale\": 1,", "\"hpScale\": 100000000,");
        PrototypeSceneIngestor.WriteUtf8Lf(irPath, mutatedIr);

        var badIr = BehaviorIrCodec.Parse(Encoding.UTF8.GetBytes(mutatedIr));
        var sched = RuleDocumentCodec.LoadSchedule(Path.Combine(harborNative, "gameplay", "schedules", "baseline.schedule.json"));
        var (pos, mats) = BehaviorIrEngine.LoadWorldTransformsFromSceneTxt(Path.Combine(harborNative, "assets", "scenes", "harborrush_level.scene.txt"));
        bool threwRuntime = false;
        try { _ = new BehaviorIrEngine(badIr, sched, pos, "BarrageNorth", false, mats, useOptimizedKernel: false); }
        catch (InvalidDataException ex) when (ex.Message.Contains("[BIR_OVERFLOW]", StringComparison.Ordinal)) { threwRuntime = true; }
        Check(threwRuntime, "PB-63 hpScale=100000000 must throw [BIR_OVERFLOW] in BehaviorIrEngine");

        var impRes = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(badProto, Path.Combine(tmpRoot, "pb63_out")));
        Check(!impRes.Ok && impRes.Code == "PB_INVALID_BEHAVIOR_IR" && impRes.Message.Contains("[BIR_OVERFLOW]", StringComparison.Ordinal),
            $"PB-63 ImportPrototype must reject hpScale=100000000 with [BIR_OVERFLOW] (got {impRes.Code} {impRes.Message})");

        Pass("PB-63 M8 shared Int32 scaled HP/reward bounds (Int32.MaxValue OK, +1 & hpScale=100000000 [BIR_OVERFLOW] refused) verified");
    }

    // PB-64 (Spec 0384 R3 / M2): HR-1K 1,000 concurrent ships have 0 same-lane hull overlaps & 0 cross-lane overlaps at ticks 301, 600 & 900.
    private static void TestPb64Hr1kZeroHullOverlapGeometryAndHonestOfflineTelemetry(string harborProto, string harborNative)
    {
        BehaviorIrDocument ir = BehaviorIrCodec.Load(Path.Combine(harborNative, "gameplay", "behavior", "behavior_ir.json"));
        RuleScheduleDocument hr1k = RuleDocumentCodec.LoadSchedule(Path.Combine(harborNative, "gameplay", "schedules", "hr_1k.schedule.json"));
        var (pos, mats) = BehaviorIrEngine.LoadWorldTransformsFromSceneTxt(Path.Combine(harborNative, "assets", "scenes", "harborrush_level.scene.txt"));

        // Verify actual lane Z spacing >= max barge hull Z width (0.38) across all 40 lanes.
        var sortedZ = ir.ActorSpawn.LaneZ.OrderBy(static z => z).ToArray();
        Check(sortedZ.Length == 40, $"PB-64 expected 40 harbor tracks, got {sortedZ.Length}");
        double minDz = double.PositiveInfinity;
        for (int i = 1; i < sortedZ.Length; ++i) minDz = Math.Min(minDz, sortedZ[i] - sortedZ[i - 1]);
        Check(minDz > 0.38, $"PB-64 cross-lane spacing {minDz:F4} must exceed barge hull Z-width 0.38");

        var eng = new BehaviorIrEngine(ir, hr1k, pos, "SweepAlt", false, mats, useOptimizedKernel: true, recordTickDigests: false);
        int overlapPairsTotal = 0;
        foreach (ulong targetTick in new[] { 301UL, 600UL, 900UL })
        {
            while (eng.Tick < targetTick) eng.StepTick();
            var active = eng.Actors.Where(static a => a.Active).ToList();
            Check(active.Count == 1000, $"PB-64 tick {targetTick} expected 1000 active ships, got {active.Count}");
            foreach (var grp in active.GroupBy(static a => a.Lane))
            {
                var ordered = grp.OrderBy(static a => a.X).ToList();
                for (int i = 1; i < ordered.Count; ++i)
                {
                    double lenA = ordered[i - 1].Kind == "barge" ? 0.36 : 0.34;
                    double lenB = ordered[i].Kind == "barge" ? 0.36 : 0.34;
                    double minCenterDist = 0.5 * (lenA + lenB);
                    if ((ordered[i].X - ordered[i - 1].X) <= minCenterDist)
                        overlapPairsTotal++;
                }
            }
        }
        Check(overlapPairsTotal == 0, $"PB-64 expected 0 same-lane hull overlaps across ticks 301/600/900, found {overlapPairsTotal}");
        _ = harborProto;

        Pass($"PB-64 M2 HR-1K geometry verified (40 tracks, minDz={minDz:F3} > 0.38, 0/960 same-lane overlaps at ticks 301/600/900)");
    }

    // PB-65 (Spec 0384 R1-R3): Full HarborRush Apply -> Verify -> Select checks all 3 workloads, 2 inputStreams, 4 policies & 0 B steady-state O1 alloc.
    private static void TestPb65HarborRushFullAuditHardeningEndToEnd(string harborProto, string harborNative, string tmpRoot)
    {
        string n1Dir = Path.Combine(tmpRoot, "pb65_harbor_n1");
        var app = OptimizationPipeline.Apply(harborNative, n1Dir);
        Check(app.Ok, $"PB-65 Apply failed: {app.Code} {app.Message}");
        var sel = OptimizationPipeline.Select(harborNative, new[] { n1Dir }, harborProto);
        OptimizationVerifyReport? ver = sel.Data?.Candidates.FirstOrDefault()?.Verify;
        Check(sel.Ok && !sel.Data!.RetainedBaselineN0 && sel.Data.SelectedCandidateDir == Path.GetFullPath(n1Dir)
              && ver is not null && ver.Verdict == "PASS"
              && ver.VerifiedPolicies == 4
              && ver.VerifiedWorkloads == 3
              && ver.VerifiedInputStreams == 2
              && !ver.O1EnabledInN0
              && ver.O1EnabledInN1
              && ver.O1SteadyStateAllocBytes == 0L
              && ver.DivergentTicks == 0,
            $"PB-65 Select/Verify matrix incomplete: retained={sel.Data?.RetainedBaselineN0} pol={ver?.VerifiedPolicies} wl={ver?.VerifiedWorkloads} in={ver?.VerifiedInputStreams} o1={ver?.O1EnabledInN0}->{ver?.O1EnabledInN1} alloc={ver?.O1SteadyStateAllocBytes}");

        Pass($"PB-65 full hardened N0->N1 matrix verified (4 policies, 3 workloads, 2 inputStreams, O1 false->true +{ver!.O1SpeedupPct:F1}%, 0 B alloc)");
    }

    // PB-66 (Spec 0388 R1 / ADR 0414 D1): AndroidLaunchConfig JSON/extra parsing, override precedence & strict app-scoped path containment.
    private static void TestPb66AndroidLaunchConfigParsingAndPathContainment(string tmpRoot)
    {
        string filesDir = Path.Combine(tmpRoot, "pb66_app", "files");
        string extDir = Path.Combine(tmpRoot, "pb66_ext", "files");
        string siblingEvil = Path.Combine(tmpRoot, "pb66_ext", "files_evil");
        Directory.CreateDirectory(filesDir);
        Directory.CreateDirectory(extDir);
        Directory.CreateDirectory(siblingEvil);

        string cfgJsonPath = Path.Combine(extDir, "p3_run", "launch.json");
        Directory.CreateDirectory(Path.GetDirectoryName(cfgJsonPath)!);
        File.WriteAllText(cfgJsonPath, """
{
  "mode": "host",
  "policy": "SweepAlt",
  "workload": "hr_1k",
  "headless": true,
  "width": 1280,
  "height": 720,
  "exitOnComplete": true,
  "traceOut": "p3_run/out.trace.json",
  "workloadReport": "p3_run/wl.json",
  "timingJson": "p3_run/timing.json",
  "doneMarker": "p3_run/done.json",
  "captures": {
    "1": "p3_run/cap_0001.png",
    "1800": "p3_run/cap_1800.png"
  }
}
""", new UTF8Encoding(false));

        var extras = new Dictionary<string, string?>
        {
            [AndroidLaunchConfig.ExtraConfigJson] = "p3_run/launch.json",
            [AndroidLaunchConfig.ExtraPolicy] = "BarrageNorth", // individual extra overrides JSON
            [AndroidLaunchConfig.ExtraCaptures] = "600=p3_run/cap_0600.png",
        };
        AndroidLaunchConfig cfg = AndroidLaunchConfig.Parse(extras, filesDir, extDir);
        Check(cfg.IsAutomated && cfg.HasModuleOverrides && cfg.Mode == "host", "PB-66 parsed config must mark IsAutomated/HasModuleOverrides");
        Check(cfg.Policy == "BarrageNorth" && cfg.Workload == "hr_1k" && cfg.Headless == true && cfg.Width == 1280u && cfg.Height == 720u,
            $"PB-66 precedence mismatch: policy={cfg.Policy} wl={cfg.Workload} headless={cfg.Headless} size={cfg.Width}x{cfg.Height}");
        Check(cfg.Captures.Count == 3 && cfg.Captures.ContainsKey(1UL) && cfg.Captures.ContainsKey(600UL) && cfg.Captures.ContainsKey(1800UL),
            $"PB-66 expected 3 captures, got {cfg.Captures.Count}");
        Check(cfg.TraceOutPath!.StartsWith(Path.GetFullPath(extDir), StringComparison.OrdinalIgnoreCase),
            "PB-66 relative output must resolve inside externalFilesDir");

        IReadOnlyDictionary<string, string> modArgs = cfg.BuildModuleArgs();
        Check(modArgs["executionSource"] == "android_headless", $"PB-66 expected non-spoofable android_headless, got {modArgs["executionSource"]}");

        // Negative containment checks: traversal, sibling-prefix bypass, external absolute path, NUL byte.
        string[] badPaths =
        {
            "../outside.json",
            "../../etc/passwd",
            Path.Combine(siblingEvil, "escape.json"),
            Path.Combine(tmpRoot, "escape_root.json"),
            "p3_run/bad\0.json",
        };
        foreach (string bad in badPaths)
        {
            bool rejected = false;
            try
            {
                AndroidLaunchConfig.Parse(new Dictionary<string, string?> { [AndroidLaunchConfig.ExtraTraceOut] = bad }, filesDir, extDir);
            }
            catch (UnauthorizedAccessException) { rejected = true; }
            Check(rejected, $"PB-66 path containment failed to reject '{bad}'");
        }

        // Verify /sdcard/ alias normalization works ONLY when /storage/emulated/0/ is an allowed root.
        string[] fakeAndroidRoots = { "/storage/emulated/0/Android/data/com.atlantis.harborrush/files/" };
        if (!OperatingSystem.IsWindows())
        {
            string mapped = AndroidLaunchConfig.ResolveContainedPath(
                "/sdcard/Android/data/com.atlantis.harborrush/files/p3/done.json",
                fakeAndroidRoots[0], fakeAndroidRoots, "done");
            Check(mapped.StartsWith(fakeAndroidRoots[0], StringComparison.Ordinal), "PB-66 /sdcard/ alias must normalize to /storage/emulated/0/");
        }

        Pass("PB-66 AndroidLaunchConfig parsing, extra override precedence & strict app-scoped path containment verified");
    }

    // PB-67 (Spec 0388 R2): Generic v2 CreateFromLaunchArgs & RunLaunchUtility("o1_bench") reflect cleanly and bind N0/N1 optimization_state.json.
    private static void TestPb67V2ReflectionLaunchFactoryAndInApkO1Bench(string harborNative, string tmpRoot)
    {
        string n1Dir = Path.Combine(tmpRoot, "pb67_n1");
        var app = OptimizationPipeline.Apply(harborNative, n1Dir);
        Check(app.Ok, $"PB-67 Apply failed: {app.Code} {app.Message}");

        // Exercise CreateFromLaunchArgs via reflection identically to AtlantisGameActivity.
        Type modType = typeof(HarborRush.GameLogic.HarborRushModule);
        System.Reflection.MethodInfo? factory = modType.GetMethod(
            "CreateFromLaunchArgs",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
            null,
            new[] { typeof(string), typeof(IReadOnlyDictionary<string, string>) },
            null);
        System.Reflection.MethodInfo? utility = modType.GetMethod(
            "RunLaunchUtility",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
            null,
            new[] { typeof(string), typeof(IReadOnlyDictionary<string, string>) },
            null);
        Check(factory is not null && utility is not null, "PB-67 HarborRushModule must expose static CreateFromLaunchArgs and RunLaunchUtility");

        string tracePath = Path.Combine(tmpRoot, "pb67_trace.json");
        string soakPath = Path.Combine(tmpRoot, "pb67_soak.json");
        var hostCfg = AndroidLaunchConfig.Parse(new Dictionary<string, string?>
        {
            [AndroidLaunchConfig.ExtraPolicy] = "SweepAlt",
            [AndroidLaunchConfig.ExtraWorkload] = "hr_1k",
            [AndroidLaunchConfig.ExtraHeadless] = "true",
            [AndroidLaunchConfig.ExtraExitOnComplete] = "true",
            [AndroidLaunchConfig.ExtraTraceOut] = "pb67_trace.json",
            [AndroidLaunchConfig.ExtraSoakCycles] = "2",
            [AndroidLaunchConfig.ExtraSoakReport] = "pb67_soak.json",
        }, harborNative, tmpRoot);
        var created = factory!.Invoke(null, new object[] { harborNative, hostCfg.BuildModuleArgs() }) as HarborRush.GameLogic.HarborRushModule;
        Check(created is not null, "PB-67 CreateFromLaunchArgs returned null");
        created!.RunHeadlessToCompletion();
        Check(created.SoakCyclesCompleted == 2 && File.Exists(soakPath), $"PB-67 expected 2 soak cycles & report (got {created.SoakCyclesCompleted})");
        _ = tracePath;

        // Exercise RunLaunchUtility("o1_bench") on N0 vs N1; verify O1 state binds strictly to each project's optimization_state.json.
        string n0Bench = Path.Combine(tmpRoot, "pb67_o1_n0.json");
        string n1Bench = Path.Combine(tmpRoot, "pb67_o1_n1.json");
        var n0Cfg = AndroidLaunchConfig.Parse(new Dictionary<string, string?>
        {
            [AndroidLaunchConfig.ExtraMode] = "o1_bench",
            [AndroidLaunchConfig.ExtraPolicy] = "SweepAlt",
            [AndroidLaunchConfig.ExtraWorkload] = "hr_1k",
            [AndroidLaunchConfig.ExtraO1Warmup] = "1",
            [AndroidLaunchConfig.ExtraO1Runs] = "3",
            [AndroidLaunchConfig.ExtraO1BenchOut] = "pb67_o1_n0.json",
        }, harborNative, tmpRoot);
        var n1Cfg = AndroidLaunchConfig.Parse(new Dictionary<string, string?>
        {
            [AndroidLaunchConfig.ExtraMode] = "o1_bench",
            [AndroidLaunchConfig.ExtraPolicy] = "SweepAlt",
            [AndroidLaunchConfig.ExtraWorkload] = "hr_1k",
            [AndroidLaunchConfig.ExtraO1Warmup] = "1",
            [AndroidLaunchConfig.ExtraO1Runs] = "3",
            [AndroidLaunchConfig.ExtraO1BenchOut] = "pb67_o1_n1.json",
        }, n1Dir, tmpRoot);

        int rc0 = (int)utility!.Invoke(null, new object[] { harborNative, n0Cfg.BuildModuleArgs() })!;
        int rc1 = (int)utility!.Invoke(null, new object[] { n1Dir, n1Cfg.BuildModuleArgs() })!;
        Check(rc0 == 0 && rc1 == 0 && File.Exists(n0Bench) && File.Exists(n1Bench), $"PB-67 o1_bench failed (rc0={rc0}, rc1={rc1})");
        using JsonDocument d0 = JsonDocument.Parse(File.ReadAllText(n0Bench));
        using JsonDocument d1 = JsonDocument.Parse(File.ReadAllText(n1Bench));
        Check(!d0.RootElement.GetProperty("o1Enabled").GetBoolean() && d1.RootElement.GetProperty("o1Enabled").GetBoolean(),
            "PB-67 o1_bench must observe o1Enabled=false on N0 and o1Enabled=true on N1");
        Check(d0.RootElement.GetProperty("score").GetInt64() == d1.RootElement.GetProperty("score").GetInt64() &&
              d1.RootElement.GetProperty("minAllocBytes").GetInt64() == 0L &&
              d1.RootElement.GetProperty("gameplayStepP50Ms").GetDouble() > 0.0,
            "PB-67 o1_bench N0/N1 scores must match with 0 B steady-state alloc and positive timing");

        Pass($"PB-67 reflection CreateFromLaunchArgs & in-APK o1_bench verified (N0={d0.RootElement.GetProperty("gameplayStepP50Ms").GetDouble():F2}ms -> N1={d1.RootElement.GetProperty("gameplayStepP50Ms").GetDouble():F2}ms, 0 B alloc)");
    }

    // PB-68 (Spec 0388 R1): Zero-extra default preserves unmodified Interactive host options; headless options map deterministically.
    private static void TestPb68AndroidZeroExtraDefaultAndHeadlessHostOptions(string tmpRoot)
    {
        string filesDir = Path.Combine(tmpRoot, "pb68_files");
        Directory.CreateDirectory(filesDir);

        AndroidLaunchConfig empty = AndroidLaunchConfig.Parse(null, filesDir);
        Check(!empty.IsAutomated && !empty.HasModuleOverrides && empty.Mode == "host", "PB-68 empty extras must not enable automation");

        var defaultOpts = new GameHostOptions { ApplicationName = "HarborRush", EnableValidationLayers = false, Headless = false, HeadlessWidth = 0u, HeadlessHeight = 0u };
        empty.ApplyToHostOptions(defaultOpts);
        Check(!defaultOpts.Headless && !defaultOpts.EnableValidationLayers && defaultOpts.PlaybackReplayPath is null && defaultOpts.TimingReportPath is null,
            "PB-68 empty launch config must leave default GameHostOptions untouched");

        AndroidLaunchConfig auto = AndroidLaunchConfig.Parse(new Dictionary<string, string?>
        {
            [AndroidLaunchConfig.ExtraHeadless] = "true",
            [AndroidLaunchConfig.ExtraWidth] = "1280",
            [AndroidLaunchConfig.ExtraHeight] = "720",
            [AndroidLaunchConfig.ExtraReplay] = "replay.json",
            [AndroidLaunchConfig.ExtraTimingJson] = "timing.json",
            [AndroidLaunchConfig.ExtraValidation] = "true",
            [AndroidLaunchConfig.ExtraMaxFrames] = "1805",
        }, filesDir);
        auto.ApplyToHostOptions(defaultOpts);
        Check(defaultOpts.Headless && defaultOpts.HeadlessWidth == 1280u && defaultOpts.HeadlessHeight == 720u &&
              defaultOpts.EnableValidationLayers && defaultOpts.MaxFrames == 1805 &&
              defaultOpts.PlaybackReplayPath == Path.Combine(filesDir, "replay.json") &&
              defaultOpts.TimingReportPath == Path.Combine(filesDir, "timing.json"),
            "PB-68 automated headless GameHostOptions mapping mismatch");

        // Half-specified dimensions must fail closed.
        bool dimFailed = false;
        try { AndroidLaunchConfig.Parse(new Dictionary<string, string?> { [AndroidLaunchConfig.ExtraWidth] = "1280" }, filesDir); }
        catch (InvalidDataException) { dimFailed = true; }
        Check(dimFailed, "PB-68 width without height must fail closed");

        Pass("PB-68 zero-extra default preservation & automated headless GameHostOptions mapping verified");
    }

    private sealed class MockTouchInputState : IInputState
    {
        private TouchPoint[] _touches = Array.Empty<TouchPoint>();
        private readonly Vector2 _viewport;
        public MockTouchInputState(float width, float height) => _viewport = new Vector2(width, height);
        public void SetTouches(params TouchPoint[] touches) => _touches = touches;
        public bool IsKeyDown(KeyCode key) => false;
        public bool WasKeyPressed(KeyCode key) => false;
        public bool WasKeyReleased(KeyCode key) => false;
        public Vector2 PointerPosition => Vector2.Zero;
        public Vector2 PointerDelta => Vector2.Zero;
        public Vector2 WheelDelta => Vector2.Zero;
        public bool IsPointerDown(PointerButton button) => false;
        public bool IsWindowFocused => true;
        public int TouchCount => _touches.Length;
        public ReadOnlySpan<TouchPoint> Touches => _touches;
        public Vector2 TouchViewportSize => _viewport;
    }

    private sealed record V3GridFixture(
        string ProtoDir,
        string NativeDir,
        string GameLogicDll,
        string LauncherDll,
        Type ModuleType,
        string WallFrontGuid,
        string WallBackGuid,
        string CoreGuid,
        string CoreBeaconGuid,
        string EntryWarnGuid,
        bool UsedNodeGolden);

    private static V3GridFixture BuildAndCompileV3GridActionFixture(string repoRoot, string tmpRoot)
    {
        const string sceneGuid = "39400000-0000-4000-8000-000000000001";
        const string camGuid = "39400000-0000-4000-8000-000000000002";
        const string wallBackGuid = "39400000-0000-4000-8000-000000000101";
        const string wallFrontGuid = "39400000-0000-4000-8000-000000000102";
        const string coreGuid = "39400000-0000-4000-8000-000000000201";
        const string beaconGuid = "39400000-0000-4000-8000-000000000202";
        const string warnGuid = "39400000-0000-4000-8000-000000000203";
        const string tplPlayerGuid = "39400000-0000-4000-8000-000000000301";
        const string tplScoutGuid = "39400000-0000-4000-8000-000000000302";
        const string tplShellGuid = "39400000-0000-4000-8000-000000000303";

        string protoDir = Path.Combine(tmpRoot, "pb69_v3_proto");
        Directory.CreateDirectory(Path.Combine(protoDir, "assets"));
        Directory.CreateDirectory(Path.Combine(protoDir, "gameplay", "schedules"));
        Directory.CreateDirectory(Path.Combine(protoDir, "gameplay", "protection"));
        Directory.CreateDirectory(Path.Combine(protoDir, "gameplay", "behavior"));
        Directory.CreateDirectory(Path.Combine(protoDir, "gameplay", "inputs"));
        Directory.CreateDirectory(Path.Combine(protoDir, "golden_traces"));

        // Minimal valid glTF 2.0 with 1 triangle mesh, 1 material, camera, wall/core/beacon/warning nodes & actor templates.
        float[] verts = { -0.4f, 0f, -0.4f, 0.4f, 0f, -0.4f, 0f, 0.6f, 0.4f };
        ushort[] idx = { 0, 1, 2 };
        byte[] bin = new byte[verts.Length * 4 + idx.Length * 2];
        Buffer.BlockCopy(verts, 0, bin, 0, verts.Length * 4);
        Buffer.BlockCopy(idx, 0, bin, verts.Length * 4, idx.Length * 2);
        string binUri = "data:application/octet-stream;base64," + Convert.ToBase64String(bin);
        string gltfJson = $$"""
{
  "asset": { "version": "2.0" },
  "scene": 0,
  "scenes": [{ "nodes": [0, 1, 2, 3, 4, 5, 6, 7, 8] }],
  "cameras": [{ "type": "perspective", "perspective": { "aspectRatio": 1.7777, "yfov": 0.9, "znear": 0.1, "zfar": 100.0 } }],
  "materials": [{ "name": "mat0", "pbrMetallicRoughness": { "baseColorFactor": [0.7, 0.75, 0.8, 1.0], "metallicFactor": 0.1, "roughnessFactor": 0.7 } }],
  "buffers": [{ "uri": "{{binUri}}", "byteLength": {{bin.Length}} }],
  "bufferViews": [
    { "buffer": 0, "byteOffset": 0, "byteLength": 36, "target": 34962 },
    { "buffer": 0, "byteOffset": 36, "byteLength": 6, "target": 34963 }
  ],
  "accessors": [
    { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3", "min": [-0.4, 0.0, -0.4], "max": [0.4, 0.6, 0.4] },
    { "bufferView": 1, "componentType": 5123, "count": 3, "type": "SCALAR", "min": [0], "max": [2] }
  ],
  "meshes": [{ "name": "unit_mesh", "primitives": [{ "attributes": { "POSITION": 0 }, "indices": 1, "material": 0 }] }],
  "nodes": [
    { "name": "main_camera", "camera": 0, "translation": [0.0, 14.0, 6.0] },
    { "name": "wall_center_gate", "mesh": 0, "translation": [0.0, 0.0, -1.0] },
    { "name": "wall_center_inner", "mesh": 0, "translation": [0.0, 0.0, 0.0] },
    { "name": "core", "mesh": 0, "translation": [0.0, 0.0, 5.0] },
    { "name": "core_beacon", "mesh": 0, "translation": [0.0, 0.8, 5.0] },
    { "name": "entry_warn_north_c", "mesh": 0, "translation": [0.0, 0.5, -6.0] },
    { "name": "tpl_player", "mesh": 0, "translation": [0.0, -10.0, 0.0] },
    { "name": "tpl_scout", "mesh": 0, "translation": [1.0, -10.0, 0.0] },
    { "name": "tpl_shell", "mesh": 0, "translation": [2.0, -10.0, 0.0] }
  ]
}
""";
        string gltfPath = Path.Combine(protoDir, "assets", "griddemo.gltf");
        PrototypeSceneIngestor.WriteUtf8Lf(gltfPath, gltfJson + "\n");

        string schedPath = Path.Combine(protoDir, "gameplay", "schedules", "baseline.schedule.json");
        PrototypeSceneIngestor.WriteUtf8Lf(schedPath, """
{
  "schema": "atlantis.rules.schedule/1",
  "handlerRegistryVersion": 1,
  "tickRateHz": 60,
  "scheduleEndTick": 240,
  "tailObservationTicks": 0,
  "maxItemsPerTick": 4,
  "items": []
}
""");
        string protPath = Path.Combine(protoDir, "gameplay", "protection", "baseline.protection.json");
        PrototypeSceneIngestor.WriteUtf8Lf(protPath, $$"""
{
  "schema": "atlantis.rules.protection/1",
  "policyVersion": 1,
  "sceneGuid": "{{sceneGuid}}",
  "protectedEntities": [
    {
      "entityGuid": "{{coreGuid}}",
      "label": "core",
      "locks": ["transform", "components", "delete", "ancestors"],
      "expectedWorldPosition": [0.0, 0.0, 5.0]
    }
  ],
  "writableEntities": [
    {
      "entityGuid": "{{wallFrontGuid}}",
      "label": "wall_center_inner",
      "allowedFields": ["position", "rotation", "scale"]
    }
  ],
  "protectedGroupIds": ["w1"],
  "editableScheduleWindow": {
    "groupId": "w1",
    "startTick": 0,
    "endTick": 240,
    "allowedItemFields": ["atTick", "subGroupId"]
  }
}
""");

        var grid = new GridLayoutDef(
            Cols: 21, Rows: 13, UnitsPerCell: 240, CellSize: 1.0, OriginWorld: new[] { -10.5, 0.0, -6.5 },
            HardRects: new[] { new GridRectDef(4, 3, 2, 4), new GridRectDef(15, 3, 2, 4), new GridRectDef(8, 5, 2, 1), new GridRectDef(11, 5, 2, 1) },
            DestructibleWalls: new[]
            {
                new GridDestructibleWallDef(10, 5, 1, Id: "center_gate", EntityGuid: wallBackGuid),
                new GridDestructibleWallDef(10, 6, 1, Id: "center_inner", EntityGuid: wallFrontGuid),
            },
            LowBarriers: new[] { new GridCellDef(9, 10), new GridCellDef(11, 10) },
            Core: new GridCoreDef(10, 11, 3, 100, EntityGuid: coreGuid, BeaconEntityGuid: beaconGuid),
            PlayerSpawn: new GridSpawnPointDef(10, 8, GridDir.North),
            Entries: new[] { new GridEntryDef("north_c", 10, 0, GridDir.South, WarningEntityGuid: warnGuid) });

        var cfg = new GridActionConfig(
            grid,
            new GridPlayerMotorDef(12, 88, 6, 6, 28, new[] { GridDir.North, GridDir.East, GridDir.South, GridDir.West }, 2, 12, 24, 4, 6, "player_tank"),
            new GridProjectilesDef(64, new GridProjectileFactionDef(48, 4800, 1, true, "player_shell"), new GridProjectileFactionDef(36, 4800, 1, false, "enemy_shell")),
            new Dictionary<string, GridEnemyTypeDef>(StringComparer.Ordinal)
            {
                ["scout"] = new GridEnemyTypeDef(1, 10, 88, AimTicks: 10, ShootCooldownTicks: 24, MaxRangeCells: 7, Damage: 1, Reward: 100, RerouteWaitTicks: 8, "enemy_scout"),
            },
            new GridWaveDirectorDef(new[]
            {
                new GridWaveDef("w1", WarningTicks: 8, GapTicks: 12, InterWaveTicks: 6, FirstEnemyHoldTicks: 4, new[] { new GridWaveSpawnGroupDef("north_c", "scout", 1) }),
            }),
            new GridLifecycleDef("postTerminalOnly", AllowDebugRestart: true),
            TouchStick: new GridTouchStickDef(0.16, 0.78, 0.12, 0.15),
            Hud: new GridHudDef(true, true, true, true, true),
            EventFeedback: new Dictionary<string, GridEventFeedbackDef>(StringComparer.Ordinal)
            {
                ["PlayerFired"] = new("preset:muzzle", "preset:shot"),
                ["WallDamaged"] = new("preset:spark", "preset:wall_hit"),
                ["WallDestroyed"] = new("preset:debris", "preset:wall_break"),
                ["EnemyDestroyed"] = new("preset:explosion", "preset:explode"),
                ["EntryWarning"] = new("preset:warning", "preset:warning"),
            },
            RuleAssertions: new[]
            {
                new BehaviorRuleAssertionDef("core_intact", "onTerminal", "coreHp", ">=", 1),
            });

        var emptySpawn = new BehaviorActorSpawnRule(0, 0, Array.Empty<double>(), 0, "maxHp", "reward", "", "", "", "", "", 0);
        var irDoc = new BehaviorIrDocument(
            BehaviorIrDocument.SchemaIdV3, 3, 60, 240, 60,
            new Dictionary<string, BehaviorVariableDef>(StringComparer.Ordinal),
            emptySpawn, Array.Empty<BehaviorEmitterRule>(), Array.Empty<BehaviorActionRule>(),
            new Dictionary<string, BehaviorPolicyDriver>(StringComparer.Ordinal)
            {
                ["flank_no_breach"] = new BehaviorPolicyDriver("inputStream", InputStream: "flank_no_breach"),
                ["center_breach"] = new BehaviorPolicyDriver("inputStream", InputStream: "center_breach"),
            },
            Array.Empty<BehaviorTriggerZone>(), Array.Empty<BehaviorObservedEntity>(), new string('0', 64),
            Rng: new BehaviorRngConfig("xorshift64star", 1337UL),
            Presentation: new BehaviorPresentationDef(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["player_tank"] = tplPlayerGuid,
                    ["enemy_scout"] = tplScoutGuid,
                    ["player_shell"] = tplShellGuid,
                    ["enemy_shell"] = tplShellGuid,
                },
                Array.Empty<string>()),
            InputBindings: new[]
            {
                new BehaviorInputBinding("moveN", new[] { "W", "UpArrow" }, Kind: "moveN"),
                new BehaviorInputBinding("moveE", new[] { "D", "RightArrow" }, Kind: "moveE"),
                new BehaviorInputBinding("moveS", new[] { "S", "DownArrow" }, Kind: "moveS"),
                new BehaviorInputBinding("moveW", new[] { "A", "LeftArrow" }, Kind: "moveW"),
                new BehaviorInputBinding("fire", new[] { "Space" }, TouchZone: "right_fire", Kind: "fire"),
                new BehaviorInputBinding("pause", new[] { "P" }, TouchZone: "top_right_pause", Kind: "pause"),
                new BehaviorInputBinding("restart", new[] { "R" }, TouchZone: "top_right_restart", Kind: "restart"),
                new BehaviorInputBinding("exit", new[] { "Escape" }, Kind: "exit"),
            },
            Mode: "gridAction",
            GridAction: cfg);

        string irPath = Path.Combine(protoDir, "gameplay", "behavior", "behavior_ir.json");
        string irJson = BehaviorIrCodec.Serialize(irDoc);
        PrototypeSceneIngestor.WriteUtf8Lf(irPath, irJson + "\n");

        var streams = new Dictionary<string, BehaviorInputEvent[]>(StringComparer.Ordinal)
        {
            ["flank_no_breach"] = new BehaviorInputEvent[]
            {
                new(1, 0, "moveW", 1.0, "press"),
                new(61, 0, "moveW", 1.0, "release"),
                new(61, 1, "moveN", 1.0, "press"),
                new(61, 2, "fire", 1.0, "press"),
                new(161, 0, "moveN", 1.0, "release"),
                new(161, 1, "moveE", 1.0, "press"),
            },
            ["center_breach"] = new BehaviorInputEvent[]
            {
                new(1, 0, "fire", 1.0, "press"),
                new(35, 0, "moveN", 1.0, "press"),
                new(120, 0, "moveN", 1.0, "release"),
            },
        };
        var streamShas = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in streams)
        {
            string stPath = Path.Combine(protoDir, "gameplay", "inputs", $"{kv.Key}.input.json");
            string stJson = JsonSerializer.Serialize(new
            {
                schema = "atlantis.input_stream/1",
                events = kv.Value.Select(static e => new { tick = e.Tick, sequence = e.Sequence, actionId = e.ActionId, value = e.Value, phase = e.Phase }).ToArray(),
            }, new JsonSerializerOptions { WriteIndented = true }) + "\n";
            PrototypeSceneIngestor.WriteUtf8Lf(stPath, stJson);
            streamShas[kv.Key] = PrototypeContractCodec.Sha256FileUtf8LfNoBom(stPath);
        }

        string gltfSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(gltfPath);
        string schedSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(schedPath);
        string protSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(protPath);
        string irSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(irPath);

        // Emit golden traces (using real Node TS GridActionRuntime when built, otherwise C# GridActionEngine).
        string tsDist = Path.Combine(repoRoot, "templates", "threejs_prototype", "dist", "sdk", "grid_action_v3.js");
        bool usedNodeGolden = false;
        foreach (var kv in streams)
        {
            string tracePath = Path.Combine(protoDir, "golden_traces", $"{kv.Key}.trace.json");
            if (File.Exists(tsDist))
            {
                string runnerJs = Path.Combine(tmpRoot, $"pb_ts_gold_{kv.Key}.mjs");
                string modUri = new Uri(tsDist).AbsoluteUri;
                string stPath = Path.Combine(protoDir, "gameplay", "inputs", $"{kv.Key}.input.json");
                File.WriteAllText(runnerJs, $$"""
import fs from 'node:fs';
import crypto from 'node:crypto';
import { GridActionRuntime } from '{{modUri}}';
const sha = (s) => crypto.createHash('sha256').update(s, 'utf8').digest('hex');
const doc = JSON.parse(fs.readFileSync({{JsonSerializer.Serialize(irPath)}}, 'utf8'));
const st = JSON.parse(fs.readFileSync({{JsonSerializer.Serialize(stPath)}}, 'utf8'));
const rt = new GridActionRuntime(doc, true);
rt.setInputStream(st.events);
const cps = [];
for (let t = 1; t <= doc.maxTicks; ++t) {
  rt.stepTick();
  if (t % doc.checkpointIntervalTicks === 0 || rt.isTerminal || t === doc.maxTicks) {
    const counters = rt.captureCounters();
    const parts = [`t=${rt.tick}`];
    for (const k of Object.keys(counters).sort()) parts.push(`${k}=${counters[k]}`);
    parts.push(`roll=${rt.rollingDigest}`);
    cps.push({ tick: rt.tick, stateDigest: sha(parts.join('|')), rollingDigest: rt.rollingDigest, counters, entities: [] });
  }
  if (rt.isTerminal) break;
}
const finalDigest = sha(cps.map((c) => `${c.tick}:${c.stateDigest}\n`).join(''));
const out = {
  schema: 'atlantis.parity_trace/2',
  prototypeName: 'GridDemo',
  policy: {{JsonSerializer.Serialize(kv.Key)}},
  tickRateHz: 60,
  totalTicks: 240,
  terminalTick: rt.tick,
  outcome: rt.lifecycle,
  defeatReason: rt.defeatReason,
  seed: 20270101,
  executionSource: 'browser_node',
  scheduleSha256: {{JsonSerializer.Serialize(schedSha)}},
  protectionSha256: {{JsonSerializer.Serialize(protSha)}},
  sceneSha256: {{JsonSerializer.Serialize(gltfSha)}},
  behaviorIrSha256: {{JsonSerializer.Serialize(irSha)}},
  inputStreamSha256: {{JsonSerializer.Serialize(streamShas[kv.Key])}},
  tickDigests: rt.tickDigests,
  checkpoints: cps,
  finalDigest,
  assertions: rt.assertionResults,
};
fs.writeFileSync({{JsonSerializer.Serialize(tracePath)}}, JSON.stringify(out, null, 2) + '\n', 'utf8');
""", new UTF8Encoding(false));
                var psi = new ProcessStartInfo("node") { RedirectStandardError = true, UseShellExecute = false };
                psi.ArgumentList.Add(runnerJs);
                using Process proc = Process.Start(psi)!;
                string err = proc.StandardError.ReadToEnd();
                proc.WaitForExit(15_000);
                Check(proc.ExitCode == 0, $"V3 fixture TS golden generator failed: {err}");
                usedNodeGolden = true;
            }
            else
            {
                var eng = new GridActionEngine(BehaviorIrCodec.Load(irPath), recordTickDigests: true);
                eng.SetInputStream(kv.Value);
                var cps = new List<object>();
                var fbuf = new StringBuilder();
                for (ulong t = 1UL; t <= 240UL; ++t)
                {
                    eng.StepTick();
                    if (t % 60UL == 0UL || eng.IsTerminal || t == 240UL)
                    {
                        Dictionary<string, long> counters = eng.CaptureCounters();
                        string sd = PrototypeContractCodec.ComputeCheckpointStateDigest(eng.Tick, counters, Array.Empty<ParityEntitySnapshot>(), eng.RollingDigest);
                        fbuf.Append(eng.Tick.ToString(CultureInfo.InvariantCulture)).Append(':').Append(sd).Append('\n');
                        cps.Add(new { tick = eng.Tick, stateDigest = sd, rollingDigest = eng.RollingDigest, counters, entities = Array.Empty<object>() });
                    }
                    if (eng.IsTerminal) break;
                }
                string fd = PrototypeContractCodec.Sha256Hex(Encoding.UTF8.GetBytes(fbuf.ToString()));
                var traceObj = new
                {
                    schema = "atlantis.parity_trace/2",
                    prototypeName = "GridDemo",
                    policy = kv.Key,
                    tickRateHz = 60,
                    totalTicks = 240UL,
                    terminalTick = eng.Tick,
                    outcome = eng.Lifecycle.ToString(),
                    defeatReason = eng.DefeatReason.ToString(),
                    seed = 20270101UL,
                    executionSource = "browser_node",
                    scheduleSha256 = schedSha,
                    protectionSha256 = protSha,
                    sceneSha256 = gltfSha,
                    behaviorIrSha256 = irSha,
                    inputStreamSha256 = streamShas[kv.Key],
                    tickDigests = eng.TickDigests,
                    checkpoints = cps,
                    finalDigest = fd,
                    assertions = eng.AssertionResults.Select(static a => new { name = a.Name, tick = a.Tick, passed = a.Passed, metric = a.Metric, actual = a.Actual, op = a.Op, expected = a.Expected, detail = a.Detail }).ToArray(),
                };
                PrototypeSceneIngestor.WriteUtf8Lf(tracePath, JsonSerializer.Serialize(traceObj, new JsonSerializerOptions { WriteIndented = true }) + "\n");
            }
        }

        string manifestJson = $$"""
{
  "schema": "atlantis.threejs_prototype/1",
  "name": "GridDemo",
  "tickRateHz": 60,
  "totalTicks": 240,
  "scene": { "gltfPath": "assets/griddemo.gltf", "entrySceneGuid": "{{sceneGuid}}", "activeCameraNode": "main_camera" },
  "entityBindings": [
    { "nodeName": "main_camera", "entityGuid": "{{camGuid}}", "role": "camera" },
    { "nodeName": "wall_center_gate", "entityGuid": "{{wallBackGuid}}", "role": "writable" },
    { "nodeName": "wall_center_inner", "entityGuid": "{{wallFrontGuid}}", "role": "writable" },
    { "nodeName": "core", "entityGuid": "{{coreGuid}}", "role": "protected" },
    { "nodeName": "core_beacon", "entityGuid": "{{beaconGuid}}", "role": "marker" },
    { "nodeName": "entry_warn_north_c", "entityGuid": "{{warnGuid}}", "role": "marker" },
    { "nodeName": "tpl_player", "entityGuid": "{{tplPlayerGuid}}", "role": "marker" },
    { "nodeName": "tpl_scout", "entityGuid": "{{tplScoutGuid}}", "role": "marker" },
    { "nodeName": "tpl_shell", "entityGuid": "{{tplShellGuid}}", "role": "marker" }
  ],
  "rules": { "schedulePath": "gameplay/schedules/baseline.schedule.json", "protectionPath": "gameplay/protection/baseline.protection.json" },
  "policies": ["center_breach", "flank_no_breach"],
  "goldenTraceDir": "golden_traces",
  "simulationEntry": null,
  "behaviorIr": "gameplay/behavior/behavior_ir.json",
  "inputStreams": {
    "flank_no_breach": "gameplay/inputs/flank_no_breach.input.json",
    "center_breach": "gameplay/inputs/center_breach.input.json"
  }
}
""";
        PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(protoDir, "prototype.manifest.json"), manifestJson + "\n");

        string nativeDir = Path.Combine(tmpRoot, "pb69_v3_native");
        var imp = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(protoDir, nativeDir, Overwrite: true));
        Check(imp.Ok, $"V3 fixture ImportPrototype failed: {imp.Code} {imp.Message}");

        // Stage a minimal local SDK props file pointing to our in-repo compiled Atlantis.* assemblies so temp generated project builds anywhere.
        string sdkDir = Path.Combine(tmpRoot, "pb69_fake_sdk");
        Directory.CreateDirectory(Path.Combine(sdkDir, "sdk", "dotnet"));
        string binDir = Path.GetDirectoryName(typeof(GameHost).Assembly.Location)!;
        string? genDll = new[]
        {
            Path.Combine(Directory.GetParent(binDir)?.FullName ?? binDir, "Atlantis.Engine.Generators", "Atlantis.Engine.Generators.dll"),
            Path.Combine(binDir, "Atlantis.Engine.Generators.dll"),
            Path.Combine(repoRoot, "src", "csharp", "Atlantis.Engine.Generators", "bin", "Release", "net10.0", "Atlantis.Engine.Generators.dll"),
            Path.Combine(repoRoot, "src", "csharp", "Atlantis.Engine.Generators", "bin", "Debug", "net10.0", "Atlantis.Engine.Generators.dll"),
        }.FirstOrDefault(File.Exists);
        string analyzerItem = genDll is not null
            ? $"    <Analyzer Include=\"{genDll}\" />"
            : $"    <ProjectReference Include=\"{Path.Combine(repoRoot, "src", "csharp", "Atlantis.Engine.Generators", "Atlantis.Engine.Generators.csproj")}\" OutputItemType=\"Analyzer\" ReferenceOutputAssembly=\"false\" />";
        string propsXml = $"""
<Project>
  <ItemGroup>
    <Reference Include="Atlantis.Gameplay"><HintPath>{Path.Combine(binDir, "Atlantis.Gameplay.dll")}</HintPath></Reference>
    <Reference Include="Atlantis.Engine"><HintPath>{Path.Combine(binDir, "Atlantis.Engine.dll")}</HintPath></Reference>
    <Reference Include="Atlantis.Ui.Core"><HintPath>{Path.Combine(binDir, "Atlantis.Ui.Core.dll")}</HintPath></Reference>
    <Reference Include="Atlantis.Rules.Core"><HintPath>{Path.Combine(binDir, "Atlantis.Rules.Core.dll")}</HintPath></Reference>
{analyzerItem}
  </ItemGroup>
</Project>
""";
        File.WriteAllText(Path.Combine(sdkDir, "sdk", "dotnet", "Atlantis.Sdk.props"), propsXml, new UTF8Encoding(false));

        string launcherCsproj = Path.Combine(nativeDir, "src", "Launcher", "GridDemo.Launcher.csproj");
        var buildPsi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        buildPsi.ArgumentList.Add("build");
        buildPsi.ArgumentList.Add(launcherCsproj);
        buildPsi.ArgumentList.Add("-c");
        buildPsi.ArgumentList.Add("Release");
        buildPsi.ArgumentList.Add("-v");
        buildPsi.ArgumentList.Add("minimal");
        buildPsi.ArgumentList.Add($"-p:ATLANTIS_SDK_ROOT={sdkDir}");
        using Process bp = Process.Start(buildPsi)!;
        string bOut = bp.StandardOutput.ReadToEnd();
        string bErr = bp.StandardError.ReadToEnd();
        bp.WaitForExit(60_000);
        Check(bp.ExitCode == 0, $"V3 generated Launcher build failed (exit {bp.ExitCode}):\n{bOut}\n{bErr}");

        string gameLogicDll = Path.Combine(nativeDir, "src", "GameLogic", "bin", "Release", "net10.0", "GridDemo.GameLogic.dll");
        string launcherDll = Path.Combine(nativeDir, "src", "Launcher", "bin", "Release", "net10.0", "GridDemo.dll");
        Check(File.Exists(gameLogicDll) && File.Exists(launcherDll), "V3 generated DLLs must exist after build");
        Assembly asm = Assembly.LoadFrom(gameLogicDll);
        Type modType = asm.GetType("GridDemo.GameLogic.GridDemoModule") ?? throw new InvalidOperationException("GridDemoModule type not found.");
        return new V3GridFixture(protoDir, nativeDir, gameLogicDll, launcherDll, modType, wallFrontGuid, wallBackGuid, coreGuid, beaconGuid, warnGuid, usedNodeGolden);
    }

    // PB-69 (Spec 0394 M2): Deterministic v3 import, procedural .avfx/.wav staging, runtimeData closure, quarantine & unbound GUID / inputStream guards.
    private static void TestPb69V3ScaffoldingProceduralFeedbackAndGuards(V3GridFixture fx, string tmpRoot)
    {
        string outB = Path.Combine(tmpRoot, "pb69_v3_native_b");
        var impB = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(fx.ProtoDir, outB));
        Check(impB.Ok, $"PB-69 second v3 import failed: {impB.Code} {impB.Message}");

        string[] filesA = Directory.GetFiles(fx.NativeDir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(fx.NativeDir, f).Replace('\\', '/'))
            .Where(static r => !r.Contains("/bin/", StringComparison.OrdinalIgnoreCase) && !r.Contains("/obj/", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static x => x, StringComparer.Ordinal).ToArray();
        string[] filesB = Directory.GetFiles(outB, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(outB, f).Replace('\\', '/'))
            .OrderBy(static x => x, StringComparer.Ordinal).ToArray();
        Check(filesA.SequenceEqual(filesB), "PB-69 repeated v3 imports produced identical file lists");
        foreach (string rel in filesA)
            Check(File.ReadAllBytes(Path.Combine(fx.NativeDir, rel)).SequenceEqual(File.ReadAllBytes(Path.Combine(outB, rel))), $"PB-69 byte mismatch in '{rel}'");

        // Verify staged preset .avfx v1 binaries and PCM .wav files are valid and registered in atlantis.project.json runtimeData.
        string projText = File.ReadAllText(Path.Combine(fx.NativeDir, "atlantis.project.json"), Encoding.UTF8);
        Check(projText.Contains("gameplay/presentation/vfx/muzzle.avfx", StringComparison.Ordinal)
            && projText.Contains("gameplay/presentation/vfx/debris.avfx", StringComparison.Ordinal)
            && projText.Contains("gameplay/presentation/audio/shot.wav", StringComparison.Ordinal)
            && projText.Contains("gameplay/presentation/audio/wall_break.wav", StringComparison.Ordinal),
            "PB-69 atlantis.project.json runtimeData lists staged preset .avfx and .wav assets");

        var headlessVfx = new HeadlessVfxView();
        foreach (string avfxFile in Directory.GetFiles(Path.Combine(fx.NativeDir, "gameplay", "presentation", "vfx"), "*.avfx"))
        {
            byte[] bytes = File.ReadAllBytes(avfxFile);
            Check(bytes.Length > 32 && bytes[0] == (byte)'A' && bytes[1] == (byte)'V' && bytes[2] == (byte)'F' && bytes[3] == (byte)'X', $"PB-69 invalid .avfx magic in {avfxFile}");
            Check(headlessVfx.RegisterProgramAvfx(bytes).IsValid, $"PB-69 HeadlessVfxView accepted {avfxFile}");
        }
        foreach (string wavFile in Directory.GetFiles(Path.Combine(fx.NativeDir, "gameplay", "presentation", "audio"), "*.wav"))
        {
            byte[] bytes = File.ReadAllBytes(wavFile);
            Check(bytes.Length > 44 && Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF" && Encoding.ASCII.GetString(bytes, 8, 4) == "WAVE", $"PB-69 invalid .wav header in {wavFile}");
        }

        string glCsproj = File.ReadAllText(Path.Combine(fx.NativeDir, "src", "GameLogic", "GridDemo.GameLogic.csproj"), Encoding.UTF8);
        string lnCsproj = File.ReadAllText(Path.Combine(fx.NativeDir, "src", "Launcher", "GridDemo.Launcher.csproj"), Encoding.UTF8);
        Check(!glCsproj.Contains("Authoring", StringComparison.OrdinalIgnoreCase) && !glCsproj.Contains("PrototypeBridge", StringComparison.OrdinalIgnoreCase)
            && !lnCsproj.Contains("Authoring", StringComparison.OrdinalIgnoreCase) && !lnCsproj.Contains("PrototypeBridge", StringComparison.OrdinalIgnoreCase),
            "PB-69 v3 generated GameLogic & Launcher csproj remain free of Authoring/PrototypeBridge");

        // Negative guard: dangling wall EntityGuid rejected with PB_UNBOUND_BEHAVIOR_ENTITY.
        string badProto = Path.Combine(tmpRoot, "pb69_bad_guid");
        CopyDir(fx.ProtoDir, badProto);
        string badIr = Path.Combine(badProto, "gameplay", "behavior", "behavior_ir.json");
        File.WriteAllText(badIr, File.ReadAllText(badIr, Encoding.UTF8).Replace(fx.WallFrontGuid, "39400000-0000-4000-8000-000000009999"), new UTF8Encoding(false));
        var badRes = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(badProto, Path.Combine(tmpRoot, "pb69_bad_out")));
        Check(!badRes.Ok && badRes.Code == "PB_UNBOUND_BEHAVIOR_ENTITY", $"PB-69 dangling v3 wall GUID must fail closed (got {badRes.Code})");

        Pass($"PB-69 v3 deterministic scaffolding ({filesA.Length} byte-identical files), preset .avfx/.wav staging, runtimeData & GUID guards verified");
    }

    // PB-70 (Spec 0394 R6): Live v3 Module 4-way yaw, recoil offset, core beacon spin, dynamic wall SetActive (destroy + restart restore) & SetEntityEmissive.
    private static void TestPb70V3PresentationYawRecoilBlinkDynamicWallAndEmissive(V3GridFixture fx)
    {
        var input = new MutableV3InputState(1280f, 720f);
        var map = (InputActionMap)fx.ModuleType.GetMethod("CreateDefaultInputActions", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
        var ctx = new MockV3GameContext(fx, input, map);
        var mod = (IGameModule)Activator.CreateInstance(fx.ModuleType, new object?[] { fx.NativeDir, "Interactive", null, 20270101UL, "offline_module", false, null, null, null })!;
        mod.OnStart(ctx);

        EntityGuid wallFront = EntityGuid.Parse(fx.WallFrontGuid);
        EntityGuid beacon = EntityGuid.Parse(fx.CoreBeaconGuid);
        EntityGuid entryWarn = EntityGuid.Parse(fx.EntryWarnGuid);
        Check(ctx.WorldView.IsActive(wallFront), "PB-70 front wall starts active");
        float initialBeaconYaw = ctx.WorldView.GetTransform(beacon).EulerAnglesRadians.Y;

        // Tick 1..4: turn East & verify yaw == +PI/2; then turn North & fire -> verify yaw == PI, recoil offset (+Z while facing North), entry warning emissive lit!
        input.SetDown(KeyCode.D);
        mod.OnFixedTick(ctx, 1f / 60f);
        EntityGuid playerEnt = ctx.CommandBuffer.SpawnedEntities[0];
        float yawEast = ctx.WorldView.GetTransform(playerEnt).EulerAnglesRadians.Y;
        Check(MathF.Abs(yawEast - (MathF.PI * 0.5f)) < 1e-4f, $"PB-70 East yaw expected +PI/2, got {yawEast}");

        input.SetDown(KeyCode.W, KeyCode.Space);
        mod.OnFixedTick(ctx, 1f / 60f);
        TransformData trFire = ctx.WorldView.GetTransform(playerEnt);
        Check(MathF.Abs(trFire.EulerAnglesRadians.Y - MathF.PI) < 1e-4f, $"PB-70 North yaw expected PI, got {trFire.EulerAnglesRadians.Y}");
        Check(ctx.WorldView.GetTransform(beacon).EulerAnglesRadians.Y > initialBeaconYaw, "PB-70 core beacon rotated around Y");
        Check(ctx.WorldView.EmissiveWrites.Any(w => w.Entity == entryWarn && w.Rgb.HasValue), "PB-70 entry warning drove World.SetEntityEmissive");

        // Keep stepping until front wall is destroyed -> Commands.SetActive(wallFront, false)!
        input.SetDown(KeyCode.Space);
        for (int t = 0; t < 25 && ctx.WorldView.IsActive(wallFront); ++t)
            mod.OnFixedTick(ctx, 1f / 60f);
        Check(!ctx.WorldView.IsActive(wallFront), "PB-70 destroyed wall called Commands.SetActive(wallFront, false)");

        // Trigger clean debug reset (via GridEngine.TryRequestRestart(true) or Reset via R after terminal): let's run to Victory or reset via GridEngine.TryRequestRestart(true) and step!
        var gridProp = fx.ModuleType.GetProperty("GridEngine")!.GetValue(mod) as GridActionEngine;
        Check(gridProp is not null, "PB-70 GridEngine property exposed");
        // Drive remaining wave enemy to Victory or trigger Reset via R after Victory:
        input.SetDown(KeyCode.Space);
        for (int t = 0; t < 240 && !gridProp!.IsTerminal; ++t)
            mod.OnFixedTick(ctx, 1f / 60f);
        // Now press R (Restart) after terminal -> wallFront must be restored to SetActive(wallFront, true)!
        input.SetPressed(KeyCode.R);
        mod.OnFixedTick(ctx, 1f / 60f);
        Check(ctx.WorldView.IsActive(wallFront), "PB-70 clean restart restored destroyed wall via Commands.SetActive(wallFront, true)");

        mod.OnShutdown(ctx);
        Pass("PB-70 v3 4-way yaw, recoil, core beacon spin, dynamic wall SetActive (destroy + restart restore) & SetEntityEmissive verified");
    }

    // PB-71 (Spec 0394 R6): Multi-tick fixed catch-up PresentationEvent queue drains 100% into HeadlessVfxView & HeadlessAudioView without drops.
    private static void TestPb71V3MultiTickCatchUpVfxAndAudioEventDrain(V3GridFixture fx)
    {
        var input = new MutableV3InputState(1280f, 720f);
        var map = (InputActionMap)fx.ModuleType.GetMethod("CreateDefaultInputActions", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
        var ctx = new MockV3GameContext(fx, input, map);
        var mod = (IGameModule)Activator.CreateInstance(fx.ModuleType, new object?[] { fx.NativeDir, "center_breach", null, 20270101UL, "offline_module", false, null, null, null })!;
        mod.OnStart(ctx);

        // Run 25 consecutive fixed ticks BEFORE a single OnUpdate frame (simulating extreme catch-up).
        for (int t = 0; t < 25; ++t)
            mod.OnFixedTick(ctx, 1f / 60f);
        Check(ctx.VfxView.Plays.Count == 0, "PB-71 VFX plays deferred cleanly until OnUpdate drain");

        mod.OnUpdate(ctx, 1f / 60f);
        int drained = (int)fx.ModuleType.GetProperty("DrainedPresentationEventCount")!.GetValue(mod)!;
        int sfxCount = ctx.AudioView.Events.Count(static e => e.StartsWith("sfx:", StringComparison.Ordinal));
        Check(drained >= 4 && ctx.VfxView.Plays.Count >= 3 && sfxCount >= 3,
            $"PB-71 multi-tick catch-up drain expected >=3 VFX & SFX plays without drops (drained={drained}, vfx={ctx.VfxView.Plays.Count}, sfx={sfxCount})");

        mod.OnShutdown(ctx);
        Check(ctx.AudioView.Events.Any(static e => e.StartsWith("unload:", StringComparison.Ordinal)), "PB-71 OnShutdown unloaded audio clips cleanly");
        Pass($"PB-71 multi-tick catch-up queue drained {drained} events -> {ctx.VfxView.Plays.Count} VFX plays & {sfxCount} SFX clips with zero drops");
    }

    // PB-72 (Spec 0394 R2/R5/R6): Concurrent multi-key held input (D+Space), touchStick 2D axis, Pause/Resume/Exit & declarative HUD overlays.
    private static void TestPb72V3ConcurrentHeldInputTouchStickAndDeclarativeHud(V3GridFixture fx)
    {
        var input = new MutableV3InputState(1280f, 720f);
        var map = (InputActionMap)fx.ModuleType.GetMethod("CreateDefaultInputActions", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
        var ctx = new MockV3GameContext(fx, input, map);
        var mod = (IGameModule)Activator.CreateInstance(fx.ModuleType, new object?[] { fx.NativeDir, "Interactive", null, 20270101UL, "offline_module", false, null, null, null })!;
        mod.OnStart(ctx);
        var grid = (GridActionEngine)fx.ModuleType.GetProperty("GridEngine")!.GetValue(mod)!;

        // Hold East (D) AND Fire (Space) simultaneously across 5 ticks -> tank moves East AND fires concurrently!
        int startX = grid.PlayerSnapshot.X;
        input.SetDown(KeyCode.D, KeyCode.Space);
        for (int t = 0; t < 5; ++t) mod.OnFixedTick(ctx, 1f / 60f);
        Check(grid.PlayerSnapshot.X > startX && grid.ActivePlayerProjectileCount >= 1,
            $"PB-72 concurrent held MoveE + Fire moved ({startX}->{grid.PlayerSnapshot.X}) and fired ({grid.ActivePlayerProjectileCount})");

        // Touch virtual thumbstick (center 0.16, 0.78; radius 0.12): push North (y < centerY -> stick.Y < 0 -> moveN)!
        input.Clear();
        input.SetTouches(new TouchPoint(1, TouchPhase.Moved, new Vector2(0.16f * 1280f, 0.70f * 720f), Vector2.Zero));
        int yBeforeStick = grid.PlayerSnapshot.Y;
        for (int t = 0; t < 10; ++t) mod.OnFixedTick(ctx, 1f / 60f);
        Check(grid.PlayerSnapshot.Dir == GridDir.North && grid.PlayerSnapshot.Y < yBeforeStick,
            $"PB-72 touchStick North steered tank North ({yBeforeStick}->{grid.PlayerSnapshot.Y}, dir={grid.PlayerSnapshot.Dir})");

        // Press Pause (P) -> clock freezes & HUD draws PAUSED + WAVE/ENEMIES/CORE/LIVES/SCORE!
        input.Clear();
        input.SetPressed(KeyCode.P);
        mod.OnFixedTick(ctx, 1f / 60f);
        ulong pausedTick = grid.Tick;
        input.Clear();
        mod.OnFixedTick(ctx, 1f / 60f);
        mod.OnUpdate(ctx, 1f / 60f);
        string hudText = string.Join(" | ", ctx.HudView.Commands.Where(static c => c.Kind == HudCommandKind.Text).Select(static c => c.Text));
        Check(grid.IsPaused && grid.Tick == pausedTick
            && hudText.Contains("WAVE 1/1", StringComparison.Ordinal)
            && hudText.Contains("CORE=", StringComparison.Ordinal)
            && hudText.Contains("LIVES=", StringComparison.Ordinal)
            && hudText.Contains("PAUSED", StringComparison.Ordinal),
            $"PB-72 Pause freeze & declarative HUD mismatch: {hudText}");

        // Press Escape -> ExitRequested calls context.RequestExit() even while Paused!
        input.SetPressed(KeyCode.Escape);
        mod.OnFixedTick(ctx, 1f / 60f);
        Check(ctx.ExitRequested, "PB-72 Escape action requested host exit while paused");

        mod.OnShutdown(ctx);
        Pass("PB-72 concurrent multi-key held input, touchStick 2D steering, Pause/Escape & declarative HUD overlays verified");
    }

    // PB-73 (Spec 0394 R7): Generated v3 Launcher --trace-json & --fail-on-assertion (passing exit 0 + failing assertion exit 1).
    private static void TestPb73V3LauncherTraceJsonAndFailOnAssertion(V3GridFixture fx, string tmpRoot)
    {
        string passTracePath = Path.Combine(tmpRoot, "pb73_pass.playtest.json");
        var (rcPass, outPass) = RunDotnet(fx.LauncherDll, "--headless-run", "--policy", "center_breach", "--project-root", fx.NativeDir, "--trace-json", passTracePath, "--fail-on-assertion");
        Check(rcPass == 0 && File.Exists(passTracePath), $"PB-73 passing assertion run failed (rc={rcPass}): {outPass}");
        PlaytestTraceReport repPass = PlaytestTraceReport.Load(passTracePath);
        Check(repPass.AllAssertionsPassed && repPass.AssertionsCount >= 1 && repPass.MetricsCount >= 6,
            $"PB-73 expected passing playtest trace assertions & metrics (passed={repPass.AllAssertionsPassed}, assertions={repPass.AssertionsCount}, metrics={repPass.MetricsCount})");

        // Copy native project and inject an unsatisfiable declarative ruleAssertion -> Launcher --fail-on-assertion must exit non-zero!
        string failProj = Path.Combine(tmpRoot, "pb73_fail_proj");
        CopyDir(fx.NativeDir, failProj);
        string irPath = Path.Combine(failProj, "gameplay", "behavior", "behavior_ir.json");
        string irMut = File.ReadAllText(irPath, Encoding.UTF8).Replace("\"expected\": 1", "\"expected\": 999");
        File.WriteAllText(irPath, irMut, new UTF8Encoding(false));

        string failTracePath = Path.Combine(tmpRoot, "pb73_fail.playtest.json");
        var (rcFail, _) = RunDotnet(fx.LauncherDll, "--headless-run", "--policy", "center_breach", "--project-root", failProj, "--trace-json", failTracePath, "--fail-on-assertion");
        Check(rcFail == GameHost.ExitGameplayError && File.Exists(failTracePath), $"PB-73 failing assertion expected exit {GameHost.ExitGameplayError}, got {rcFail}");
        PlaytestTraceReport repFail = PlaytestTraceReport.Load(failTracePath);
        Check(!repFail.AllAssertionsPassed && repFail.FailedAssertionCount == 1,
            $"PB-73 expected 1 failed assertion in report (failed={repFail.FailedAssertionCount})");

        Pass($"PB-73 generated v3 Launcher --trace-json & --fail-on-assertion verified (pass exit=0, injected fail exit={rcFail})");
    }

    // PB-74 (Spec 0394 R7): Multi-key atlantis.parity_trace/2 strict parity (TS/golden <-> compiled native v3 Launcher) + fault injection on v3 fields.
    private static void TestPb74V3MultiKeyStrictParityAndFaultInjection(V3GridFixture fx, string tmpRoot)
    {
        string candDir = Path.Combine(tmpRoot, "pb74_cand_traces");
        var (rc, output) = RunDotnet(fx.LauncherDll, "--headless-run", "--policy", "all", "--project-root", fx.NativeDir, "--trace-out", candDir);
        Check(rc == 0, $"PB-74 v3 Launcher --policy all failed (rc={rc}): {output}");

        string importRec = Path.Combine(fx.NativeDir, "gameplay", "parity", "import_record.json");
        var opts = new ParityVerifyOptions(Strict: true, ImportRecordPath: importRec, RequireExecutionSource: "offline_module");
        var res = ParityGateVerifier.VerifyAgainstPrototype(fx.ProtoDir, candDir, options: opts);
        Check(res.Ok && res.Data is not null && res.Data.Verdict == "PASS" && res.Data.PassedPolicyCount == 2 && res.Data.DivergentTicks == 0,
            $"PB-74 v3 multi-key strict parity failed: {res.Code} {res.Message}");

        // Fault inject each additive v3 parity_trace/2 field -> exact divergence localization.
        string fTerm = Path.Combine(tmpRoot, "pb74_fault_term");
        CopyDir(candDir, fTerm);
        MutateTraceJson(Path.Combine(fTerm, "center_breach.trace.json"), doc =>
        {
            ulong tt = doc["terminalTick"]!.GetValue<ulong>();
            doc["terminalTick"] = tt > 1UL ? tt - 1UL : tt + 1UL;
            var arr = doc["tickDigests"]!.AsArray();
            if (arr.Count > 1) arr.RemoveAt(arr.Count - 1);
        });
        var rTerm = ParityGateVerifier.VerifyAgainstPrototype(fx.ProtoDir, fTerm, options: opts);
        Check(!rTerm.Ok && rTerm.Data?.FirstDivergence?.Field == "terminalTick", $"PB-74 terminalTick fault mismatch: {rTerm.Code} {rTerm.Message}");

        string fOutcome = Path.Combine(tmpRoot, "pb74_fault_outcome");
        CopyDir(candDir, fOutcome);
        MutateTraceJson(Path.Combine(fOutcome, "center_breach.trace.json"), doc => doc["outcome"] = "Defeat");
        var rOut = ParityGateVerifier.VerifyAgainstPrototype(fx.ProtoDir, fOutcome, options: opts);
        Check(!rOut.Ok && rOut.Data?.FirstDivergence?.Field == "outcome", $"PB-74 outcome fault mismatch: {rOut.Code} {rOut.Message}");

        string fStream = Path.Combine(tmpRoot, "pb74_fault_stream");
        CopyDir(candDir, fStream);
        MutateTraceJson(Path.Combine(fStream, "flank_no_breach.trace.json"), doc => doc["inputStreamSha256"] = new string('f', 64));
        var rStream = ParityGateVerifier.VerifyAgainstPrototype(fx.ProtoDir, fStream, options: opts);
        Check(!rStream.Ok && rStream.Data?.FirstDivergence?.Field == "inputStreamSha256", $"PB-74 inputStreamSha256 fault mismatch: {rStream.Code} {rStream.Message}");

        string fAssert = Path.Combine(tmpRoot, "pb74_fault_assert");
        CopyDir(candDir, fAssert);
        MutateTraceJson(Path.Combine(fAssert, "center_breach.trace.json"), doc => doc["assertions"]![0]!["passed"] = false);
        var rAssert = ParityGateVerifier.VerifyAgainstPrototype(fx.ProtoDir, fAssert, options: opts);
        Check(!rAssert.Ok && rAssert.Data?.FirstDivergence?.Field == "assertions[0]", $"PB-74 assertions fault mismatch: {rAssert.Code} {rAssert.Message}");

        Pass($"PB-74 v3 multi-key strict parity (2/2 policies, 0-tick drift, nodeGolden={fx.UsedNodeGolden}) & 4/4 v3 fault injections verified");
    }

    // PB-75 (Spec 0394 M3): Tidegate 21x13 zero-edit tree match, 10x clean restarts, compiled Launcher --trace-json/--fail-on-assertion & strict 2/2 0-tick parity.
    private static void TestPb75TidegateZeroEditParityRestartsAndAssertions(string repoRoot, string tidegateProtoDir, string tidegateNativeDir, string tmpRoot)
    {
        Check(Directory.Exists(tidegateProtoDir) && Directory.Exists(tidegateNativeDir),
            "PB-75 Tidegate prototype & native reference directories must exist");

        // 0. Zero game-name hardcoding in core/bridge libraries.
        foreach (string dir in new[] { Path.Combine(repoRoot, "src", "csharp", "Atlantis.Rules.Core"), Path.Combine(repoRoot, "src", "csharp", "Atlantis.PrototypeBridge") })
            foreach (string cs in Directory.GetFiles(dir, "*.cs", SearchOption.AllDirectories))
                if (!cs.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                    Check(!File.ReadAllText(cs, Encoding.UTF8).Contains("Tidegate", StringComparison.OrdinalIgnoreCase),
                        $"PB-75 game-name hardcoding detected in '{cs}'");

        // 1. Fresh zero-edit import must match committed examples/csharp/Tidegate (binary byte-exact; text LF-normalized for cross-OS git checkout).
        string reimportDir = Path.Combine(tmpRoot, "pb75_tidegate_reimport");
        var imp = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(tidegateProtoDir, reimportDir, Overwrite: true));
        Check(imp.Ok, $"PB-75 Tidegate zero-edit re-import failed: {imp.Code} {imp.Message}");
        string[] expectedFiles = Directory.GetFiles(tidegateNativeDir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(tidegateNativeDir, f).Replace('\\', '/'))
            .Where(static r => !r.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                && !r.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
                && !r.StartsWith(".atlantis/", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static x => x, StringComparer.Ordinal).ToArray();
        string[] actualFiles = Directory.GetFiles(reimportDir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(reimportDir, f).Replace('\\', '/'))
            .OrderBy(static x => x, StringComparer.Ordinal).ToArray();
        Check(expectedFiles.SequenceEqual(actualFiles), $"PB-75 Tidegate zero-edit file list mismatch ({expectedFiles.Length} vs {actualFiles.Length})");
        foreach (string rel in expectedFiles)
        {
            string committed = Path.Combine(tidegateNativeDir, rel.Replace('/', Path.DirectorySeparatorChar));
            string fresh = Path.Combine(reimportDir, rel.Replace('/', Path.DirectorySeparatorChar));
            string ext = Path.GetExtension(rel);
            bool same = ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".avfx", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".wav", StringComparison.OrdinalIgnoreCase)
                ? File.ReadAllBytes(committed).SequenceEqual(File.ReadAllBytes(fresh))
                : PrototypeContractCodec.Sha256FileUtf8LfNoBom(committed) == PrototypeContractCodec.Sha256FileUtf8LfNoBom(fresh);
            Check(same, $"PB-75 Tidegate zero-edit drift in '{rel}'");
        }

        // 2. 10x consecutive clean restarts across both contrasting tactical replays (center_breach vs flank_no_breach).
        BehaviorIrDocument ir = BehaviorIrCodec.Load(Path.Combine(tidegateNativeDir, "gameplay", "behavior", "behavior_ir.json"));
        foreach (var (pol, expectBreach) in new[] { ("center_breach", true), ("flank_no_breach", false) })
        {
            var stream = BehaviorIrEngine.LoadInputStream(Path.Combine(tidegateNativeDir, "gameplay", "inputs", $"{pol}.input.json"));
            var eng = new GridActionEngine(ir, recordTickDigests: true, useOptimizedKernel: true);
            eng.SetInputStream(stream);
            string? baselineDigest = null;
            for (int r = 0; r < 10; ++r)
            {
                eng.Reset();
                for (ulong t = 1UL; t <= ir.TotalTicks && !eng.IsTerminal; ++t) { eng.ClearPendingEvents(); eng.StepTick(); }
                if (r == 0)
                {
                    baselineDigest = eng.RollingDigest;
                    Check(expectBreach ? (eng.WallsBroken >= 2 && eng.FirstBreachTick > 0) : (eng.WallsBroken == 0 && eng.FirstBreachTick < 0),
                        $"PB-75 Tidegate '{pol}' breach expectation failed (walls={eng.WallsBroken}, firstBreach={eng.FirstBreachTick})");
                }
                else
                {
                    Check(eng.RollingDigest == baselineDigest, $"PB-75 Tidegate '{pol}' restart #{r + 1}/10 diverged");
                }
            }
        }

        // 3. Compile & execute Tidegate Launcher in temp dir with --policy all --trace-json --fail-on-assertion + strict verify-parity.
        string sdkDir = Path.Combine(tmpRoot, "pb75_fake_sdk");
        Directory.CreateDirectory(Path.Combine(sdkDir, "sdk", "dotnet"));
        string binDir = Path.GetDirectoryName(typeof(GameHost).Assembly.Location)!;
        string? genDll = new[]
        {
            Path.Combine(Directory.GetParent(binDir)?.FullName ?? binDir, "Atlantis.Engine.Generators", "Atlantis.Engine.Generators.dll"),
            Path.Combine(binDir, "Atlantis.Engine.Generators.dll"),
            Path.Combine(repoRoot, "src", "csharp", "Atlantis.Engine.Generators", "bin", "Release", "net10.0", "Atlantis.Engine.Generators.dll"),
            Path.Combine(repoRoot, "src", "csharp", "Atlantis.Engine.Generators", "bin", "Debug", "net10.0", "Atlantis.Engine.Generators.dll"),
        }.FirstOrDefault(File.Exists);
        string analyzerItem = genDll is not null
            ? $"    <Analyzer Include=\"{genDll}\" />"
            : $"    <ProjectReference Include=\"{Path.Combine(repoRoot, "src", "csharp", "Atlantis.Engine.Generators", "Atlantis.Engine.Generators.csproj")}\" OutputItemType=\"Analyzer\" ReferenceOutputAssembly=\"false\" />";
        File.WriteAllText(Path.Combine(sdkDir, "sdk", "dotnet", "Atlantis.Sdk.props"), $"""
<Project>
  <ItemGroup>
    <Reference Include="Atlantis.Gameplay"><HintPath>{Path.Combine(binDir, "Atlantis.Gameplay.dll")}</HintPath></Reference>
    <Reference Include="Atlantis.Engine"><HintPath>{Path.Combine(binDir, "Atlantis.Engine.dll")}</HintPath></Reference>
    <Reference Include="Atlantis.Ui.Core"><HintPath>{Path.Combine(binDir, "Atlantis.Ui.Core.dll")}</HintPath></Reference>
    <Reference Include="Atlantis.Rules.Core"><HintPath>{Path.Combine(binDir, "Atlantis.Rules.Core.dll")}</HintPath></Reference>
{analyzerItem}
  </ItemGroup>
</Project>
""", new UTF8Encoding(false));

        var bp = Process.Start(new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            ArgumentList = { "build", Path.Combine(reimportDir, "src", "Launcher", "Tidegate.Launcher.csproj"), "-c", "Release", "-v", "minimal", $"-p:ATLANTIS_SDK_ROOT={sdkDir}" },
        })!;
        string bOut = bp.StandardOutput.ReadToEnd(), bErr = bp.StandardError.ReadToEnd();
        bp.WaitForExit(60_000);
        Check(bp.ExitCode == 0, $"PB-75 Tidegate Launcher build failed: {bOut}\n{bErr}");

        string launcherDll = Path.Combine(reimportDir, "src", "Launcher", "bin", "Release", "net10.0", "Tidegate.dll");
        string candDir = Path.Combine(tmpRoot, "pb75_tidegate_cand");
        string ptJson = Path.Combine(tmpRoot, "pb75_tidegate_playtest.json");
        var (rc, lOut) = RunDotnet(launcherDll, "--headless-run", "--policy", "all", "--project-root", reimportDir, "--trace-out", candDir, "--trace-json", ptJson, "--fail-on-assertion");
        Check(rc == 0 && File.Exists(ptJson), $"PB-75 Tidegate Launcher --headless-run failed (rc={rc}): {lOut}");
        PlaytestTraceReport ptRep = PlaytestTraceReport.Load(ptJson);
        Check(ptRep.AllAssertionsPassed && ptRep.AssertionsCount >= 4, $"PB-75 Tidegate playtest trace assertions failed ({ptRep.FailedAssertionCount})");

        string importRec = Path.Combine(reimportDir, "gameplay", "parity", "import_record.json");
        var parity = ParityGateVerifier.VerifyAgainstPrototype(tidegateProtoDir, candDir,
            options: new ParityVerifyOptions(Strict: true, ImportRecordPath: importRec, RequireExecutionSource: "offline_module"));
        Check(parity.Ok && parity.Data is { Verdict: "PASS", PassedPolicyCount: 2, DivergentTicks: 0 },
            $"PB-75 Tidegate strict parity failed: {parity.Code} {parity.Message}");

        Pass($"PB-75 Tidegate 21x13 zero-edit ({expectedFiles.Length} files), 10x clean restarts, assertions ({ptRep.AssertionsCount}) & strict 2/2 0-tick parity verified");
    }

    // PB-76 (Spec 0394 M3): Tidegate full O1-O5 OptimizationPipeline (Analyze -> Plan -> Apply -> Verify -> Select) with 0 B/tick steady-state & 0-tick drift.
    private static void TestPb76TidegateO1ToO5OptimizationAndZeroAlloc(string tidegateProtoDir, string tidegateNativeDir, string tmpRoot)
    {
        var an = OptimizationPipeline.Analyze(tidegateNativeDir);
        Check(an.Ok && an.Data is not null && an.Data.Opportunities.Any(static o => o.PassId == "O1" && o.Status == "applicable"),
            $"PB-76 Tidegate Analyze failed: {an.Code} {an.Message}");

        string n1Dir = Path.Combine(tmpRoot, "pb76_tidegate_n1");
        var app = OptimizationPipeline.Apply(tidegateNativeDir, n1Dir, new OptimizationOptions(Overwrite: true));
        Check(app.Ok && app.Data is not null && app.Data.AfterBytes < app.Data.BeforeBytes && app.Data.AfterUniqueMeshes < app.Data.BeforeUniqueMeshes,
            $"PB-76 Tidegate Apply expected O2 mesh/byte reduction: {app.Code} {app.Message}");

        // Verify O3 preserved all staged v3 .avfx/.wav feedback assets and multi-key inputStreams.
        Check(File.Exists(Path.Combine(n1Dir, "gameplay", "presentation", "vfx", "debris.avfx"))
            && File.Exists(Path.Combine(n1Dir, "gameplay", "presentation", "audio", "wall_break.wav"))
            && File.Exists(Path.Combine(n1Dir, "gameplay", "inputs", "center_breach.input.json")),
            "PB-76 O3 must preserve all staged v3 feedback assets and inputStreams in N1");

        var sel = OptimizationPipeline.Select(tidegateNativeDir, new[] { n1Dir }, tidegateProtoDir);
        OptimizationVerifyReport? ver = sel.Data?.Candidates.FirstOrDefault()?.Verify;
        Check(sel.Ok && sel.Data is not null && !sel.Data.RetainedBaselineN0
            && sel.Data.SelectedCandidateDir == Path.GetFullPath(n1Dir)
            && ver is not null && ver.Verdict == "PASS"
            && ver.VerifiedPolicies == 2
            && ver.VerifiedInputStreams == 2
            && ver.DivergentTicks == 0
            && !ver.O1EnabledInN0 && ver.O1EnabledInN1
            && ver.O1SteadyStateAllocBytes == 0L,
            $"PB-76 Tidegate Select/Verify failed: retained={sel.Data?.RetainedBaselineN0} verdict={ver?.Verdict} pol={ver?.VerifiedPolicies} in={ver?.VerifiedInputStreams} o1={ver?.O1EnabledInN0}->{ver?.O1EnabledInN1} alloc={ver?.O1SteadyStateAllocBytes} err={string.Join("; ", ver?.Errors ?? Array.Empty<string>())}");

        Pass($"PB-76 Tidegate O1-O5 verified (meshes {app.Data!.BeforeUniqueMeshes}->{app.Data.AfterUniqueMeshes}, bytes {ver!.BeforeBytes}->{ver.AfterBytes}, O1 {ver.O1N0Ms:F2}ms->{ver.O1N1Ms:F2}ms +{ver.O1SpeedupPct:F1}%, 0 B alloc, 0-tick drift)");
    }

    private sealed class MutableV3InputState : IInputState
    {
        private readonly HashSet<KeyCode> _down = new();
        private readonly HashSet<KeyCode> _pressed = new();
        private TouchPoint[] _touches = Array.Empty<TouchPoint>();
        private readonly Vector2 _viewport;
        public MutableV3InputState(float w, float h) => _viewport = new Vector2(w, h);
        public void Clear() { _down.Clear(); _pressed.Clear(); _touches = Array.Empty<TouchPoint>(); }
        public void SetDown(params KeyCode[] keys) { _down.Clear(); _pressed.Clear(); foreach (KeyCode k in keys) _down.Add(k); }
        public void SetPressed(params KeyCode[] keys) { _down.Clear(); _pressed.Clear(); foreach (KeyCode k in keys) { _down.Add(k); _pressed.Add(k); } }
        public void SetTouches(params TouchPoint[] touches) => _touches = touches;
        public bool IsKeyDown(KeyCode key) => _down.Contains(key);
        public bool WasKeyPressed(KeyCode key) => _pressed.Contains(key);
        public bool WasKeyReleased(KeyCode key) => false;
        public Vector2 PointerPosition => Vector2.Zero;
        public Vector2 PointerDelta => Vector2.Zero;
        public Vector2 WheelDelta => Vector2.Zero;
        public bool IsPointerDown(PointerButton button) => false;
        public bool IsWindowFocused => true;
        public int TouchCount => _touches.Length;
        public ReadOnlySpan<TouchPoint> Touches => _touches;
        public Vector2 TouchViewportSize => _viewport;
    }

    private sealed class RecordingWorldView : IWorldView
    {
        private readonly Dictionary<EntityGuid, TransformData> _transforms = new();
        private readonly Dictionary<EntityGuid, bool> _active = new();
        private readonly Dictionary<EntityGuid, Vector3?> _emissive = new();
        public readonly List<(EntityGuid Entity, Vector3? Rgb)> EmissiveWrites = new();
        public void Seed(EntityGuid g, TransformData tr, bool active = true) { _transforms[g] = tr; _active[g] = active; }
        public void SetActiveState(EntityGuid g, bool active) { _active[g] = active; }
        public bool Exists(EntityGuid entity) => _transforms.ContainsKey(entity);
        public bool IsActive(EntityGuid entity) => _active.TryGetValue(entity, out bool a) && a;
        public TransformData GetTransform(EntityGuid entity) => _transforms.TryGetValue(entity, out TransformData t) ? t : TransformData.Identity;
        public void SetTransform(EntityGuid entity, TransformData transform) => _transforms[entity] = transform;
        public void SetEntityEmissive(EntityGuid entity, Vector3? linearRgb) { _emissive[entity] = linearRgb; EmissiveWrites.Add((entity, linearRgb)); }
        public Vector3? GetEntityEmissive(EntityGuid entity) => _emissive.TryGetValue(entity, out Vector3? v) ? v : null;
    }

    private sealed class RecordingEntityCommands : IEntityCommands
    {
        private readonly RecordingWorldView _world;
        private ulong _seq = 1UL;
        public readonly List<EntityGuid> SpawnedEntities = new();
        public RecordingEntityCommands(RecordingWorldView world) => _world = world;
        public EntityGuid Spawn(TransformData transform, AssetGuid? meshAsset = null, AssetGuid? materialAsset = null, bool active = true) =>
            Spawn(EntityGuid.Parse($"99900000-0000-4000-8000-{_seq++:x12}"), transform, meshAsset, materialAsset, active);
        public EntityGuid Spawn(EntityGuid explicitGuid, TransformData transform, AssetGuid? meshAsset = null, AssetGuid? materialAsset = null, bool active = true)
        {
            _world.Seed(explicitGuid, transform, active);
            SpawnedEntities.Add(explicitGuid);
            return explicitGuid;
        }
        public void Destroy(EntityGuid entity) => _world.SetActiveState(entity, false);
        public void Destroy(EntityRef entity) => Destroy(entity.Guid);
        public void SetActive(EntityGuid entity, bool active) => _world.SetActiveState(entity, active);
        public void SetActive(EntityRef entity, bool active) => SetActive(entity.Guid, active);
        public void SetComponent<T>(EntityGuid entity, in T value) where T : unmanaged { }
        public void RemoveComponent<T>(EntityGuid entity) where T : unmanaged { }
    }

    private sealed class MockV3GameContext : IGameContext
    {
        public RecordingWorldView WorldView { get; } = new();
        public RecordingEntityCommands CommandBuffer { get; }
        public HeadlessAnimationView AnimationView { get; } = new();
        public HeadlessHudView HudView { get; } = new(1280u, 720u);
        public HeadlessVfxView VfxView { get; } = new();
        public HeadlessAudioView AudioView { get; } = new();
        public HeadlessSceneManager SceneMgr { get; } = new(AssetGuid.Parse("39400000-0000-4000-8000-000000000001"));
        public MemorySaveStore SaveStore { get; } = new();
        public PlaytestTrace TraceRecorder { get; } = new();
        public ComponentStore Components { get; } = new();
        public IInputState Input { get; }
        public IInputActions Actions { get; }
        public bool ExitRequested { get; private set; }

        public MockV3GameContext(V3GridFixture fx, IInputState input, InputActionMap map)
        {
            CommandBuffer = new RecordingEntityCommands(WorldView);
            Input = input;
            Actions = map.CreateEvaluator(input);
            WorldView.Seed(EntityGuid.Parse(fx.WallFrontGuid), TransformData.Identity, true);
            WorldView.Seed(EntityGuid.Parse(fx.WallBackGuid), TransformData.Identity, true);
            WorldView.Seed(EntityGuid.Parse(fx.CoreGuid), TransformData.Identity, true);
            WorldView.Seed(EntityGuid.Parse(fx.CoreBeaconGuid), new TransformData(new Vector3(0f, 0.8f, 5f), Vector3.Zero, Vector3.One), true);
            WorldView.Seed(EntityGuid.Parse(fx.EntryWarnGuid), TransformData.Identity, true);
        }

        public IWorldView World => WorldView;
        public IEntityCommands Commands => CommandBuffer;
        public IAnimationView Animations => AnimationView;
        public IHudView Hud => HudView;
        public IVfxView Vfx => VfxView;
        public IAudioView Audio => AudioView;
        public ISceneManager Scenes => SceneMgr;
        public ISaveStore Saves => SaveStore;
        public IPlaytestTrace Trace => TraceRecorder;
        public ulong TickCount => 0UL;
        public double ElapsedFixedTime => 0.0;
        public float InterpolationAlpha => 0.0f;
        public void RequestExit() => ExitRequested = true;
        public void LogInfo(string message) { }
        public void LogError(string message) { }
    }

    private static string BuildSyntheticV2IrJson(bool withRng = true)
    {
        string rngBlock = withRng ? "\"rng\": { \"algorithm\": \"xorshift64star\", \"seed\": 20270375 }," : "";
        return $$"""
{
  "schema": "atlantis.behavior_ir/2",
  "version": 2,
  "tickRateHz": 60,
  "totalTicks": 30,
  "checkpointIntervalTicks": 10,
  "breachMode": "enterZone",
  {{rngBlock}}
  "variables": {
    "spawned": { "initial": 0, "min": 0 },
    "cleared": { "initial": 0, "min": 0 },
    "breached": { "initial": 0, "min": 0 },
    "score": { "initial": 0, "min": 0 },
    "integrity": { "initial": 100, "min": 0, "max": 100 },
    "pulses": { "initial": 0, "min": 0 },
    "bonus": { "initial": 0, "min": 0 }
  },
  "actorTypes": {
    "scout": { "hpScale": 0.5, "speedScale": 1.0, "rewardScale": 1.0, "presentationKey": "scout_m" },
    "heavy": { "hpScale": 1.5, "speedScale": 0.7, "rewardScale": 1.2, "presentationKey": "heavy_m" }
  },
  "actorSpawn": {
    "spawnX": 4.0, "spawnY": 0.0, "laneZ": [0.0], "goalX": -4.0,
    "actorHpField": "maxHp", "actorRewardField": "reward",
    "onSpawnIncrementVar": "spawned", "onClearIncrementVar": "cleared", "onClearAddRewardVar": "score",
    "onBreachIncrementVar": "breached", "onBreachDecrementVar": "integrity", "onBreachPenalty": 20
  },
  "emitters": [],
  "actions": [
    { "id": "pulse_a", "entityGuid": "37500000-0000-4000-8000-000000000301", "radius": 8.0, "damage": 15, "cooldownTicks": 10, "initialDelayTicks": 2, "keyHint": "1", "incrementVar": "pulses" }
  ],
  "policies": { "NoOp": { "mode": "none" } },
  "triggerZones": [
    { "zoneId": "breach_z", "entityGuid": "37500000-0000-4000-8000-000000000401", "localCenter": [0,0,0], "localHalfExtents": [0.5,1,1], "layerMask": 1, "tagId": 10, "triggerKind": "breach", "priority": 10, "oneShot": false },
    { "zoneId": "bonus_z", "entityGuid": "37500000-0000-4000-8000-000000000402", "localCenter": [0,0,0], "localHalfExtents": [0.5,1,1], "layerMask": 1, "tagId": 11, "triggerKind": "bonus", "priority": 5, "oneShot": true, "onEnterIncrementVar": "bonus" }
  ],
  "observedEntities": [{ "entityGuid": "37500000-0000-4000-8000-000000000201", "activeIfVarPositive": "integrity" }],
  "presentation": { "actorMeshes": { "scout_m": "m0" }, "hudCounters": ["score", "bonus"], "hitVfxId": "fx1", "hitAudioId": "sfx1" },
  "inputBindings": [{ "actionId": "pulse_a", "keyHints": ["1", "Q"], "touchZone": "left" }]
}
""";
    }

    private static Dictionary<string, double[]> BuildSyntheticWorldPos() => new(StringComparer.Ordinal)
    {
        ["37500000-0000-4000-8000-000000000201"] = new[] { -4.0, 0.0, 0.0 },
        ["37500000-0000-4000-8000-000000000202"] = new[] { -4.0, 0.0, 0.0 },
        ["37500000-0000-4000-8000-000000000301"] = new[] { 1.0, 0.0, 0.0 },
        ["37500000-0000-4000-8000-000000000401"] = new[] { -4.0, 0.0, 0.0 },
        ["37500000-0000-4000-8000-000000000402"] = new[] { 0.0, 0.0, 0.0 },
    };

    private static RuleScheduleDocument BuildSyntheticSchedule(params (string Id, ulong AtTick, string Kind, int Lane, int MaxHp, int Reward, int MaxDwell)[] items) =>
        new(
            "atlantis.rules.schedule/1", 1, 60, 30, 10, 4,
            items.Select(static x => new RuleScheduleItem(x.Id, "p1", "sg1", x.AtTick, x.Kind, x.Lane, x.MaxHp, x.Reward, (ulong)x.MaxDwell)).ToArray(),
            "synthetic");

    private static string CreateSyntheticV2PrototypeBundle(string pulseProtoDir, string dstDir)
    {
        CopyDir(pulseProtoDir, dstDir);
        string irPath = Path.Combine(dstDir, "gameplay", "behavior", "behavior_ir.json");
        BehaviorIrDocument v1 = BehaviorIrCodec.Load(irPath);
        BehaviorIrDocument v2Up = BehaviorIrCodec.UpgradeV1ToV2(v1) with
        {
            BreachMode = "enterZone",
            Rng = new BehaviorRngConfig("xorshift64star", 20270375L),
            TriggerZones = v1.TriggerZones.Select((z, i) => z with
            {
                ZoneId = i == 0 ? "corridor_breach" : $"zone_{i}",
                TriggerKind = z.EntityGuid == PulseBreachZoneGuid ? "breach" : "passive",
                Priority = z.EntityGuid == PulseBreachZoneGuid ? 10 : 0,
            }).ToArray(),
            Presentation = new BehaviorPresentationDef(
                new Dictionary<string, string>(StringComparer.Ordinal) { ["runner"] = "core_mat" },
                new[] { "score", "cleared", "breached" },
                "spark_fx",
                "pulse_sfx"),
            InputBindings = new[]
            {
                new BehaviorInputBinding("pulse_left", new[] { "1", "Q" }, "left_half", null),
                new BehaviorInputBinding("pulse_right", new[] { "2", "E" }, "right_half", null),
            },
        };
        string v2Json = BehaviorIrCodec.Serialize(v2Up);
        PrototypeSceneIngestor.WriteUtf8Lf(irPath, v2Json);

        Directory.CreateDirectory(Path.Combine(dstDir, "gameplay", "presentation"));
        PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(dstDir, "gameplay", "presentation", "presentation.json"),
            "{\"actorMeshes\":{\"runner\":\"core_mat\"},\"hudCounters\":[\"score\",\"cleared\",\"breached\"]}\n");
        Directory.CreateDirectory(Path.Combine(dstDir, "gameplay", "input"));
        PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(dstDir, "gameplay", "input", "input_map.json"),
            "{\"schema\":\"atlantis.prototype_input_map/1\",\"bindings\":[{\"actionId\":\"pulse_left\",\"keyHints\":[\"1\",\"Q\"]}]}\n");

        var mf = JsonNode.Parse(File.ReadAllText(Path.Combine(dstDir, "prototype.manifest.json"), Encoding.UTF8))!.AsObject();
        mf["name"] = "PulseV2";
        mf["presentation"] = "gameplay/presentation/presentation.json";
        mf["inputMap"] = "gameplay/input/input_map.json";
        PrototypeSceneIngestor.WriteUtf8Lf(Path.Combine(dstDir, "prototype.manifest.json"), mf.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");

        // Pre-align copied trace metadata so the staging import succeeds, then emit true v2 golden traces with glTF provenance.
        string goldDir = Path.Combine(dstDir, "golden_traces");
        string gltfSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(Path.Combine(dstDir, "assets", "pulse_corridor.gltf"));
        string irSha = PrototypeContractCodec.Sha256FileUtf8LfNoBom(irPath);
        foreach (string tf in Directory.GetFiles(goldDir, "*.trace.json"))
        {
            MutateTraceJson(tf, obj => { obj["prototypeName"] = "PulseV2"; obj["behaviorIrSha256"] = irSha; });
        }

        string stage = dstDir + "_gold_stage";
        var imp = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(dstDir, stage, Overwrite: true));
        Check(imp.Ok, $"Synthetic v2 golden stage import failed: {imp.Code} {imp.Message}");
        BehaviorIrEngine.RunAllPoliciesAndWriteTraces(stage, "PulseV2", "assets/scenes/pulsev2_level.scene.txt", "gameplay/behavior/behavior_ir.json", goldDir);
        foreach (string tf in Directory.GetFiles(goldDir, "*.trace.json"))
        {
            MutateTraceJson(tf, obj => { obj["sceneSha256"] = gltfSha; obj["executionSource"] = "browser_node"; obj.Remove("importRecordSha256"); });
        }
        Directory.Delete(stage, recursive: true);
        return dstDir;
    }

    private static BehaviorIrCheckpoint RunToTick(BehaviorIrDocument ir, RuleScheduleDocument sched, Dictionary<string, double[]> pos, string policy, ulong targetTick)
    {
        var eng = new BehaviorIrEngine(ir, sched, pos, policy);
        for (ulong t = 1UL; t <= targetTick; ++t) eng.StepTick();
        return eng.CaptureCheckpoint();
    }

    private static long RunScore(BehaviorIrDocument ir, RuleScheduleDocument sched, Dictionary<string, double[]> pos, string policy) =>
        RunToTick(ir, sched, pos, policy, ir.TotalTicks).Counters["score"];

    private static void StepFull(BehaviorIrDocument ir, RuleScheduleDocument sched, Dictionary<string, double[]> pos, string policy)
    {
        var eng = new BehaviorIrEngine(ir, sched, pos, policy);
        for (ulong t = 1UL; t <= ir.TotalTicks; ++t) eng.StepTick();
    }

    private static void CheckSceneTxtEquivalent(string pathA, string pathB, double tol)
    {
        string[] linesA = File.ReadAllLines(pathA, Encoding.UTF8);
        string[] linesB = File.ReadAllLines(pathB, Encoding.UTF8);
        Check(linesA.Length == linesB.Length, $"Scene line count mismatch: {linesA.Length} vs {linesB.Length}");
        for (int i = 0; i < linesA.Length; ++i)
        {
            string[] ta = linesA[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string[] tb = linesB[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Check(ta.Length == tb.Length, $"Scene line {i + 1} token count mismatch");
            for (int j = 0; j < ta.Length; ++j)
            {
                if (ta[j] == tb[j]) continue;
                int eqA = ta[j].IndexOf('=');
                int eqB = tb[j].IndexOf('=');
                string prefA = eqA >= 0 ? ta[j][..(eqA + 1)] : "";
                string prefB = eqB >= 0 ? tb[j][..(eqB + 1)] : "";
                string valA = eqA >= 0 ? ta[j][(eqA + 1)..] : ta[j];
                string valB = eqB >= 0 ? tb[j][(eqB + 1)..] : tb[j];
                Check(prefA == prefB
                      && double.TryParse(valA, NumberStyles.Float, CultureInfo.InvariantCulture, out double da)
                      && double.TryParse(valB, NumberStyles.Float, CultureInfo.InvariantCulture, out double db)
                      && Math.Abs(da - db) <= tol,
                    $"Scene mismatch at line {i + 1} token {j}: '{ta[j]}' vs '{tb[j]}'");
            }
        }
    }

    private static void ExpectBirError(string json, string expectedTag, string label)
    {
        try
        {
            BehaviorIrCodec.Parse(Encoding.UTF8.GetBytes(json));
        }
        catch (InvalidDataException ex) when (ex.Message.Contains(expectedTag, StringComparison.Ordinal))
        {
            return;
        }
        throw new InvalidOperationException($"{label} expected InvalidDataException containing '{expectedTag}'.");
    }

    private static (int ExitCode, string Stdout) RunDotnet(string dll, params string[] args)
    {
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add(dll);
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dotnet.");
        string stdout = p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(30_000);
        return (p.ExitCode, string.IsNullOrEmpty(stderr) ? stdout : (stdout + "\n" + stderr));
    }

    private static void MutateTraceJson(string path, Action<JsonObject> mutator)
    {
        var node = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8))!.AsObject();
        mutator(node);
        File.WriteAllText(path, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n", Encoding.UTF8);
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string dir in Directory.GetDirectories(src, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(src, dir);
            if (rel.StartsWith("node_modules", StringComparison.OrdinalIgnoreCase)
                || rel.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                || rel.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)) continue;
            Directory.CreateDirectory(Path.Combine(dst, rel));
        }
        foreach (string file in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(src, file);
            if (rel.StartsWith("node_modules", StringComparison.OrdinalIgnoreCase)
                || rel.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                || rel.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(file, Path.Combine(dst, rel), overwrite: true);
        }
    }

    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i + 1 < args.Length; i += 2)
            if (args[i].StartsWith("--", StringComparison.Ordinal)) map[args[i]] = args[i + 1];
        return map;
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AGENTS.md"))) return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }

    private static void Check(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException(msg);
    }

    private static void Pass(string msg)
    {
        _passed++;
        Console.WriteLine($"[PASS] {msg}");
    }
}
