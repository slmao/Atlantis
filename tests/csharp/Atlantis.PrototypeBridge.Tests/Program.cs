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
using Atlantis.Experiment.Authoring;
using Atlantis.PrototypeBridge;
using Atlantis.Rules.Core;
using Atlantis.WebExport.Authoring;
using BeaconRelay.GameLogic;
using PulseCorridor.GameLogic;

namespace Atlantis.PrototypeBridge.Tests;

// Deterministic GPU-free, Node-free verification suite PB-01..PB-30 for Specs 0367 / 0368 / 0372 / 0373.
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
        string cliDll = Path.GetFullPath(opts.GetValueOrDefault("--cli-dll") ?? Path.Combine(repoRoot, "src", "csharp", "Atlantis.Experiment.Cli", "bin", "Release", "net10.0", "Atlantis.Experiment.Cli.dll"));
        string beaconLauncherDll = Path.GetFullPath(opts.GetValueOrDefault("--beacon-launcher-dll") ?? Path.Combine(nativeDir, "src", "Launcher", "bin", "Release", "net10.0", "BeaconRelay.dll"));
        string pulseLauncherDll = Path.GetFullPath(opts.GetValueOrDefault("--pulse-launcher-dll") ?? Path.Combine(pulseNativeDir, "src", "Launcher", "bin", "Release", "net10.0", "PulseCorridor.dll"));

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

            Console.WriteLine($"[PASS] All {_passed} PrototypeBridge tests (PB-01..PB-30) succeeded in {sw.Elapsed.TotalSeconds:F2}s.");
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
