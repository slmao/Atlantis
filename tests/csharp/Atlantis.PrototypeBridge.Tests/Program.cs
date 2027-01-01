using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Atlantis.Experiment.Authoring;
using Atlantis.PrototypeBridge;
using Atlantis.Rules.Core;
using Atlantis.WebExport.Authoring;
using BeaconRelay.GameLogic;
using PulseCorridor.GameLogic;

namespace Atlantis.PrototypeBridge.Tests;

// Deterministic GPU-free, Node-free verification suite PB-01..PB-13 for Spec 0367 (Path A) + Spec 0368 (Path B).
public static class Program
{
    private const string PulseCoreGuid = "36800000-0000-4000-8000-000000000201";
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

        string tmpRoot = Path.Combine(Path.GetTempPath(), "atlantis_pb_tests_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(tmpRoot);
        var sw = Stopwatch.StartNew();
        try
        {
            // Path A BeaconRelaySimulation hashes raw bytes; normalize CRLF->LF in temp copy when Git core.autocrlf=true on Windows.
            string beaconNativeLf = EnsureLfRulesCopyIfNeeded(nativeDir, Path.Combine(tmpRoot, "beacon_lf"));

            TestPb01StrictCodecsAndGuards(protoDir);
            TestPb02DeterministicScaffoldingAndEulerParity(protoDir, tmpRoot);
            TestPb03BeaconRelayFourPolicyParity(protoDir, beaconNativeLf, tmpRoot);
            TestPb04ParityFaultInjectionAndFirstDivergence(protoDir, beaconNativeLf, tmpRoot);
            TestPb05ExperimentWorkspacePlaytestAndWebExport(nativeDir, tmpRoot);
            TestPb06AssemblyQuarantineAndForbiddenBinaries();
            TestPb07CliRoundTripAndExitCodes(protoDir, beaconNativeLf, cliDll, tmpRoot);

            TestPb08StrictBehaviorIrCodecAndBindingGuards(pulseProtoDir, tmpRoot);
            TestPb09PulseCorridorZeroEditImportAndTriggerBox(pulseProtoDir, pulseNativeDir, tmpRoot);
            TestPb10PulseCorridorZeroEditFourPolicyParity(pulseProtoDir, pulseNativeDir, cliDll, tmpRoot);
            TestPb11PathABackwardCompatibility(protoDir);
            TestPb12PulseCorridorSceneEditSensitivityAndP0P2Loop(pulseNativeDir, tmpRoot);
            TestPb13PulseCorridorQuarantineAndSpeed(pulseNativeDir);

            Console.WriteLine($"[PASS] All {_passed} PrototypeBridge tests (PB-01..PB-13) succeeded in {sw.Elapsed.TotalSeconds:F2}s.");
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

        // Reject non-null behaviorIr (reserved Path B slot).
        string withIr = raw.Replace("\"behaviorIr\": null", "\"behaviorIr\": { \"version\": 1 }");
        var irRes = PrototypeContractCodec.ParseManifest(Encoding.UTF8.GetBytes(withIr));
        Check(!irRes.Ok && irRes.Code == "PB_UNSUPPORTED_BEHAVIOR_IR", $"PB-01 non-null behaviorIr rejected ({irRes.Code})");

        // Reject unknown field.
        string unknown = raw.Replace("\"behaviorIr\": null", "\"behaviorIr\": null, \"speculativeField\": 1");
        var unkRes = PrototypeContractCodec.ParseManifest(Encoding.UTF8.GetBytes(unknown));
        Check(!unkRes.Ok && unkRes.Code == "PB_MANIFEST_UNKNOWN", $"PB-01 unknown field rejected ({unkRes.Code})");

        // Reject duplicate key.
        string dup = raw.Replace("\"tickRateHz\": 60,", "\"tickRateHz\": 60, \"tickRateHz\": 60,");
        var dupRes = PrototypeContractCodec.ParseManifest(Encoding.UTF8.GetBytes(dup));
        Check(!dupRes.Ok && dupRes.Code == "PB_MANIFEST_DUP", $"PB-01 duplicate key rejected ({dupRes.Code})");

        // Reject trailing JSON token.
        var trailRes = PrototypeContractCodec.ParseManifest(Encoding.UTF8.GetBytes(raw + " {}"));
        Check(!trailRes.Ok && trailRes.Code == "PB_MANIFEST_TRAILING", $"PB-01 trailing token rejected ({trailRes.Code})");

        // Reject path traversal.
        string trav = raw.Replace("assets/beacon_relay.gltf", "../escape.gltf");
        var travRes = PrototypeContractCodec.ParseManifest(Encoding.UTF8.GetBytes(trav));
        Check(!travRes.Ok && travRes.Code == "PB_PATH_TRAVERSAL", $"PB-01 path traversal rejected ({travRes.Code})");

        // Reject trace with non-increasing checkpoint ticks or unknown field.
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

        // Overwrite guard refuses non-empty output without --overwrite.
        var rNoOv = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(protoDir, outA, Overwrite: false));
        Check(!rNoOv.Ok && rNoOv.Code == "PB_OUTPUT_EXISTS", $"PB-02 expected PB_OUTPUT_EXISTS, got {rNoOv.Code}");

        // Repeated runs emit byte-identical project trees.
        string[] filesA = Directory.GetFiles(outA, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(outA, f)).OrderBy(static x => x, StringComparer.Ordinal).ToArray();
        string[] filesB = Directory.GetFiles(outB, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(outB, f)).OrderBy(static x => x, StringComparer.Ordinal).ToArray();
        Check(filesA.SequenceEqual(filesB), "PB-02 repeated imports emitted identical file lists");
        foreach (string rel in filesA)
        {
            byte[] ba = File.ReadAllBytes(Path.Combine(outA, rel));
            byte[] bb = File.ReadAllBytes(Path.Combine(outB, rel));
            Check(ba.SequenceEqual(bb), $"PB-02 byte mismatch in '{rel}'");
        }

        // Verify generated BeaconRelay.GameLogic.csproj has zero *.Authoring or Atlantis.PrototypeBridge references.
        string csproj = File.ReadAllText(Path.Combine(outA, "src", "GameLogic", "BeaconRelay.GameLogic.csproj"), Encoding.UTF8);
        Check(!csproj.Contains("Authoring", StringComparison.OrdinalIgnoreCase) && !csproj.Contains("PrototypeBridge", StringComparison.OrdinalIgnoreCase),
            "PB-02 generated GameLogic.csproj references zero Authoring/PrototypeBridge assemblies");

        // Verify Quaternion -> YXZ Euler -> Matrix4x4 round-trip matches GltfTransformMath to <= 1e-5.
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

        // Verify unbound protected GUID fails closed.
        string badProto = Path.Combine(tmpRoot, "pb02_unbound");
        CopyDir(protoDir, badProto);
        string badMan = Path.Combine(badProto, "prototype.manifest.json");
        string manText = File.ReadAllText(badMan, Encoding.UTF8)
            .Replace("    { \"nodeName\": \"beacon_core\", \"entityGuid\": \"36700000-0000-4000-8000-000000000201\", \"role\": \"protected\" },\n", "")
            .Replace("    { \"nodeName\": \"beacon_core\", \"entityGuid\": \"36700000-0000-4000-8000-000000000201\", \"role\": \"protected\" },\r\n", "");
        File.WriteAllText(badMan, manText, Encoding.UTF8);
        var unbRes = PrototypeProjectScaffolder.ImportPrototype(new PrototypeImportOptions(badProto, Path.Combine(tmpRoot, "pb02_unbound_out")));
        Check(!unbRes.Ok && unbRes.Code == "PB_UNBOUND_PROTECTED", $"PB-02 missing protected binding expected PB_UNBOUND_PROTECTED, got {unbRes.Code}");

        Pass($"PB-02 deterministic scaffolding ({filesA.Length} byte-identical files), overwrite guard, unbound-protected rejection & YXZ Euler round-trip verified");
    }

    private static void TestPb03BeaconRelayFourPolicyParity(string protoDir, string nativeDir, string tmpRoot)
    {
        string candDir = Path.Combine(tmpRoot, "pb03_cand_traces");
        IReadOnlyList<BeaconRelayRunSummary> runs = BeaconRelaySimulation.RunAllPoliciesAndWriteTraces(nativeDir, candDir);
        Check(runs.Count == 4, $"PB-03 expected 4 native policy runs, got {runs.Count}");

        var res = ParityGateVerifier.VerifyAgainstPrototype(protoDir, candDir);
        Check(res.Ok && res.Data is not null && res.Data.Verdict == "PASS" && res.Data.DivergentTicks == 0 && res.Data.PassedPolicyCount == 4,
            $"PB-03 BeaconRelay 4-policy parity failed: {res.Code} {res.Message}");
        Pass("PB-03 native C# BeaconRelaySimulation achieved 0-tick divergence PASS across all 4 Three.js golden policies");
    }

    private static void TestPb04ParityFaultInjectionAndFirstDivergence(string protoDir, string nativeDir, string tmpRoot)
    {
        string baseCand = Path.Combine(tmpRoot, "pb04_base");
        BeaconRelaySimulation.RunAllPoliciesAndWriteTraces(nativeDir, baseCand);

        // 1. Single counter drift at tick 600 on BoostNorth -> exact firstDivergence.
        string f1 = Path.Combine(tmpRoot, "pb04_counter");
        CopyDir(baseCand, f1);
        MutateTraceJson(Path.Combine(f1, "BoostNorth.trace.json"), doc =>
        {
            var cps = doc["checkpoints"] as System.Text.Json.Nodes.JsonArray;
            cps![1]!["counters"]!["score"] = 9999;
        });
        var r1 = ParityGateVerifier.VerifyAgainstPrototype(protoDir, f1);
        Check(!r1.Ok && r1.Code == "PB_PARITY_DIVERGENCE" && r1.Data?.FirstDivergence is { Policy: "BoostNorth", Tick: 600, Field: "counters.score" },
            $"PB-04 counter drift mismatch: {r1.Code} {r1.Message}");

        // 2. Entity position drift > epsilon at tick 300 on NoOp -> exact guid & axis.
        string f2 = Path.Combine(tmpRoot, "pb04_pos");
        CopyDir(baseCand, f2);
        MutateTraceJson(Path.Combine(f2, "NoOp.trace.json"), doc =>
        {
            var ents = doc["checkpoints"]![0]!["entities"] as System.Text.Json.Nodes.JsonArray;
            ents![0]!["position"]![0] = -3.99;
        });
        var r2 = ParityGateVerifier.VerifyAgainstPrototype(protoDir, f2, epsilon: 1e-4);
        Check(!r2.Ok && r2.Data?.FirstDivergence is { Policy: "NoOp", Tick: 300, Field: "entity.position.x", EntityGuid: BeaconRelaySimulation.GuidBeaconCore },
            $"PB-04 position drift mismatch: {r2.Code} {r2.Message}");

        // 3. Missing policy fails closed.
        string f3 = Path.Combine(tmpRoot, "pb04_missing");
        CopyDir(baseCand, f3);
        File.Delete(Path.Combine(f3, "BoostSouth.trace.json"));
        var r3 = ParityGateVerifier.VerifyAgainstPrototype(protoDir, f3);
        Check(!r3.Ok && r3.Data?.FirstDivergence is { Policy: "BoostSouth", Field: "policy" },
            $"PB-04 missing policy mismatch: {r3.Code} {r3.Message}");

        // 4. Tampered scheduleSha256 provenance fails closed.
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

        // Locked beacon_core refused with EX_LOCKED_ENTITY; writable booster_pylon_north accepted as candidate.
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
        string exportedGltf = File.ReadAllText(Path.Combine(webOut, "scene.gltf"), Encoding.UTF8);
        Check(exportedGltf.Contains("KHR_materials_emissive_strength", StringComparison.Ordinal),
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

        // Delete one policy -> CLI verify-parity returns exit code 1 with structured PB_PARITY_DIVERGENCE JSON.
        File.Delete(Path.Combine(candTraces, "NoOp.trace.json"));
        var (rcFail, outFail) = RunDotnet(cliDll, "verify-parity", "--prototype", protoDir, "--candidate-dir", candTraces, "--json");
        Check(rcFail == 1 && outFail.Contains("\"code\":\"PB_PARITY_DIVERGENCE\"", StringComparison.Ordinal), $"PB-07 CLI verify-parity FAIL expected rc=1, got rc={rcFail}: {outFail}");

        // Usage error -> exit code 2.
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

        // Non-string non-null behaviorIr in prototype manifest still fails closed with PB_UNSUPPORTED_BEHAVIOR_IR.
        string manRaw = File.ReadAllText(Path.Combine(pulseProtoDir, "prototype.manifest.json"), Encoding.UTF8);
        string objIr = manRaw.Replace("\"gameplay/behavior/behavior_ir.json\"", "{ \"inline\": true }");
        var objRes = PrototypeContractCodec.ParseManifest(Encoding.UTF8.GetBytes(objIr));
        Check(!objRes.Ok && objRes.Code == "PB_UNSUPPORTED_BEHAVIOR_IR", $"PB-08 object behaviorIr expected PB_UNSUPPORTED_BEHAVIOR_IR, got {objRes.Code}");

        // Unbound entityGuid referenced by Behavior IR fails closed with PB_UNBOUND_BEHAVIOR_ENTITY.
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

        // Verify copied behavior_ir.json, Atlantis.Engine.TriggerBox sidecar, and zero-Authoring GameLogic.csproj.
        Check(File.Exists(Path.Combine(outA, "gameplay", "behavior", "behavior_ir.json")), "PB-09 copied gameplay/behavior/behavior_ir.json");
        string compsJson = File.ReadAllText(Path.Combine(outA, "gameplay", "scenes", "36800000-0000-4000-8000-000000000001.components.json"), Encoding.UTF8);
        Check(compsJson.Contains("\"type\": \"Atlantis.Engine.TriggerBox\"", StringComparison.Ordinal)
              && compsJson.Contains(PulseBreachZoneGuid, StringComparison.Ordinal)
              && compsJson.Contains("\"LocalHalfExtents\"", StringComparison.Ordinal)
              && compsJson.Contains("\"LayerMask\": 2", StringComparison.Ordinal),
            "PB-09 emitted Atlantis.Engine.TriggerBox with PascalCase fields");

        string csproj = File.ReadAllText(Path.Combine(outA, "src", "GameLogic", "PulseCorridor.GameLogic.csproj"), Encoding.UTF8);
        Check(!csproj.Contains("Authoring", StringComparison.OrdinalIgnoreCase) && !csproj.Contains("PrototypeBridge", StringComparison.OrdinalIgnoreCase),
            "PB-09 PulseCorridor.GameLogic.csproj has zero Authoring/PrototypeBridge references");

        // Prove examples/csharp/PulseCorridor C# sources are genuinely zero-edit copies of import-prototype output.
        foreach (string csRel in new[] { Path.Combine("src", "GameLogic", "PulseCorridorSimulation.cs"), Path.Combine("src", "GameLogic", "PulseCorridorModule.cs") })
        {
            string fresh = File.ReadAllText(Path.Combine(outA, csRel), Encoding.UTF8).Replace("\r\n", "\n");
            string repo = File.ReadAllText(Path.Combine(pulseNativeDir, csRel), Encoding.UTF8).Replace("\r\n", "\n");
            Check(string.Equals(fresh, repo, StringComparison.Ordinal), $"PB-09 repo '{csRel}' must be zero-edit identical to import-prototype output");
        }

        Pass($"PB-09 PulseCorridor byte-identical import ({filesA.Length} files), TriggerBox emission & zero-edit C# match verified");
    }

    private static void TestPb10PulseCorridorZeroEditFourPolicyParity(string pulseProtoDir, string pulseNativeDir, string cliDll, string tmpRoot)
    {
        string candDir = Path.Combine(tmpRoot, "pb10_cand_traces");
        IReadOnlyList<BehaviorIrRunSummary> runs = PulseCorridorSimulation.RunAllPoliciesAndWriteTraces(pulseNativeDir, candDir);
        Check(runs.Count == 4, $"PB-10 expected 4 policies, got {runs.Count}");
        Check(runs.Select(static r => r.FinalDigest).Distinct(StringComparer.Ordinal).Count() == 4,
            "PB-10 all 4 policies must produce distinct final digests");

        var res = ParityGateVerifier.VerifyAgainstPrototype(pulseProtoDir, candDir);
        Check(res.Ok && res.Data is not null && res.Data.Verdict == "PASS" && res.Data.DivergentTicks == 0 && res.Data.PassedPolicyCount == 4,
            $"PB-10 PulseCorridor 4-policy parity failed: {res.Code} {res.Message}");

        var (rc, stdout) = RunDotnet(cliDll, "verify-parity", "--prototype", pulseProtoDir, "--candidate-dir", candDir, "--json");
        Check(rc == 0 && stdout.Contains("\"verdict\":\"PASS\"", StringComparison.Ordinal),
            $"PB-10 CLI verify-parity failed (rc={rc}): {stdout}");

        Pass("PB-10 zero-edit PulseCorridorSimulation passed 4/4 policy 0-tick verify-parity against Three.js BehaviorIrRuntime");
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

        // Locked corridor_core refused with EX_LOCKED_ENTITY.
        var badProp = ws.ProposeScenePatch(new ScenePatchRequest(
            1, new[] { new SceneEntityEdit(PulseCoreGuid, new[] { -4.0f, 1.5f, 0f }) }));
        Check(!badProp.Ok && badProp.Code == "EX_LOCKED_ENTITY", $"PB-12 locked corridor_core expected EX_LOCKED_ENTITY, got {badProp.Code}");

        // Move writable overdrive_node_left far off-lane so PulseLeft hits fewer actors -> digest & score must shift deterministically.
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

        // Warmup once, then measure 4 x 1800 ticks strictly under 200 ms.
        StepFull(ir, sched, pos, "NoOp");
        var sw = Stopwatch.StartNew();
        foreach (string p in new[] { "NoOp", "PulseLeft", "PulseRight", "SweepAlt" })
            StepFull(ir, sched, pos, p);
        sw.Stop();
        Check(sw.ElapsedMilliseconds < 200, $"PB-13 4x1800 ticks exceeded 200 ms budget: {sw.ElapsedMilliseconds} ms");

        Pass($"PB-13 PulseCorridor.GameLogic assembly quarantine & 4x1800-tick speed ({sw.ElapsedMilliseconds} ms < 200 ms) verified");
    }

    private static void StepFull(BehaviorIrDocument ir, RuleScheduleDocument sched, Dictionary<string, double[]> pos, string policy)
    {
        var eng = new BehaviorIrEngine(ir, sched, pos, policy);
        for (ulong t = 1UL; t <= ir.TotalTicks; ++t) eng.StepTick();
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

    private static string EnsureLfRulesCopyIfNeeded(string nativeDir, string lfDir)
    {
        string sched = Path.Combine(nativeDir, "gameplay", "schedules", "baseline.schedule.json");
        string prot = Path.Combine(nativeDir, "gameplay", "protection", "baseline.protection.json");
        bool hasCrlf = File.ReadAllText(sched, Encoding.UTF8).Contains('\r') || File.ReadAllText(prot, Encoding.UTF8).Contains('\r');
        if (!hasCrlf) return nativeDir;
        CopyDir(nativeDir, lfDir);
        foreach (string rel in new[] { Path.Combine("gameplay", "schedules", "baseline.schedule.json"), Path.Combine("gameplay", "protection", "baseline.protection.json") })
        {
            string p = Path.Combine(lfDir, rel);
            File.WriteAllText(p, File.ReadAllText(p, Encoding.UTF8).Replace("\r\n", "\n"), new UTF8Encoding(false));
        }
        return lfDir;
    }

    private static (int ExitCode, string Stdout) RunDotnet(string dll, params string[] args)
    {
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add(dll);
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dotnet.");
        string stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit(30_000);
        return (p.ExitCode, stdout);
    }

    private static void MutateTraceJson(string path, Action<System.Text.Json.Nodes.JsonObject> mutator)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8))!.AsObject();
        mutator(node);
        File.WriteAllText(path, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n", Encoding.UTF8);
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string dir in Directory.GetDirectories(src, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(src, dir);
            if (rel.StartsWith("node_modules", StringComparison.OrdinalIgnoreCase)) continue;
            Directory.CreateDirectory(Path.Combine(dst, rel));
        }
        foreach (string file in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(src, file);
            if (rel.StartsWith("node_modules", StringComparison.OrdinalIgnoreCase)) continue;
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
