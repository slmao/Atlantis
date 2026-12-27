using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using Atlantis.Experiment.Authoring;

namespace Atlantis.Experiment.Tests;

// Automated P0-B resilience & parity test suite covering EX-01..EX-06 and CLI combined cycles (Spec 0331 R7).
public static class Program
{
    private const string Turret0Guid = "32800000-0000-4000-8000-000000000201";
    private const string TurretAnchorGuid = "32800000-0000-4000-8000-000000000105";
    private const string SeaPlaneGuid = "32800000-0000-4000-8000-000000000103";
    private const string BuoyNorthGuid = "32800000-0000-4000-8000-000000000301";
    private const string UnknownNodeGuid = "32800000-0000-4000-8000-000000000999";

    public static int Main(string[] args)
    {
        var opts = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i + 1 < args.Length; i += 2) opts[args[i]] = args[i + 1];

        try
        {
            string sampleDir = Req(opts, "--sample-dir");
            string cliDll = Req(opts, "--cli-dll");
            string oracleDll = Req(opts, "--oracle-dll");

            RunEX01_StaleBaseAfterHumanEdit(sampleDir, oracleDll);
            RunEX02_RequestKeyIdempotencyAndConflict(sampleDir, oracleDll);
            RunEX03_UnverifiedAndPostVerifyTamper(sampleDir, oracleDll);
            RunEX04_MidCommitStagingCrashRecovery(sampleDir, oracleDll);
            RunEX05_RollbackConflictAndCleanMonotonicRollback(sampleDir, oracleDll);
            RunEX06_RestrictedScenePatchAndProtectionTamper(sampleDir, oracleDll);
            RunCliCombinedCycleAndExitCodes(sampleDir, cliDll, oracleDll);

            Console.WriteLine("[PASS] All P0-B workspace tests (EX-01..EX-06 + CLI parity) passed.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            return 1;
        }
    }

    private static void RunEX01_StaleBaseAfterHumanEdit(string sampleDir, string oracleDll)
    {
        WithWorkspace(sampleDir, ws =>
        {
            var candA = ws.ProposeWavePatch(MakeBurstWavePatch(1));
            var candB = ws.ProposeScenePatch(new ScenePatchRequest(1, new[] { new SceneEntityEdit(BuoyNorthGuid, Position: new[] { 3.5f, 0.4f, -2.5f }) }));
            Assert(candA.Ok && candB.Ok && candA.Data!.CandidateId != candB.Data!.CandidateId, "EX-01 parallel proposals must succeed in isolation.");

            var verA = ws.VerifyCandidateWithOracle(candA.Data!.CandidateId, oracleDll);
            Assert(verA.Ok && verA.Data!.Verdict == "PASS", $"EX-01 candA oracle failed: {verA.Data?.Detail}");

            // Human moves locked turret_0 -> bumps active version to v2.
            var human = ws.ApplyHumanEdit(1, "human-turret-shift",
                sceneEdits: new ScenePatchRequest(1, new[] { new SceneEntityEdit(Turret0Guid, Position: new[] { 0.0f, 0.8f, -6.2f }) }));
            Assert(human.Ok && human.Data!.ActiveVersion == 2, $"EX-01 human-edit failed: {human.Code} {human.Message}");

            // Accepting stale candidate from v1 must fail EX_STALE_BASE_VERSION, leaving v2 intact.
            var staleAcc = ws.AcceptCandidate(candA.Data.CandidateId, expectedVersion: 1, requestKey: "acc-stale-a");
            Assert(!staleAcc.Ok && staleAcc.Code == "EX_STALE_BASE_VERSION", $"EX-01 expected EX_STALE_BASE_VERSION, got {staleAcc.Code}");
            var staleAccV2 = ws.AcceptCandidate(candA.Data.CandidateId, expectedVersion: 2, requestKey: "acc-stale-a2");
            Assert(!staleAccV2.Ok && staleAccV2.Code == "EX_STALE_BASE_VERSION", $"EX-01 expected EX_STALE_BASE_VERSION on candBase mismatch, got {staleAccV2.Code}");

            var st = ws.GetStatus();
            Assert(st.Ok && st.Data!.Active.ActiveVersion == 2 && st.Data.Active.SceneSha256 == human.Data!.SceneSha256,
                "EX-01 human edit must remain active and intact.");
            Console.WriteLine("[PASS] EX-01 parallel proposals invalidated by concurrent human-edit (EX_STALE_BASE_VERSION).");
        });
    }

    private static void RunEX02_RequestKeyIdempotencyAndConflict(string sampleDir, string oracleDll)
    {
        WithWorkspace(sampleDir, ws =>
        {
            var c1 = ws.ProposeWavePatch(MakeBurstWavePatch(1));
            var c2 = ws.ProposeWavePatch(MakeStaggeredWavePatch(1));
            Assert(c1.Ok && c2.Ok, "EX-02 proposals must succeed.");
            Assert(ws.VerifyCandidateWithOracle(c1.Data!.CandidateId, oracleDll).Data!.Verdict == "PASS", "EX-02 c1 verify failed.");

            var first = ws.AcceptCandidate(c1.Data.CandidateId, 1, "req-idem-01");
            Assert(first.Ok && first.Data!.ActiveVersion == 2, $"EX-02 first accept failed: {first.Code}");

            // Exact same requestKey + same payload returns cached receipt without bumping version.
            var replay = ws.AcceptCandidate(c1.Data.CandidateId, 1, "req-idem-01");
            Assert(replay.Ok && replay.Data!.ActiveVersion == 2 && replay.Data.ReceiptId == first.Data!.ReceiptId,
                $"EX-02 idempotent replay mismatch: {replay.Code} v={replay.Data?.ActiveVersion}");
            Assert(ws.GetStatus().Data!.Active.ActiveVersion == 2, "EX-02 idempotent replay must not increment activeVersion.");

            // Same requestKey + different payload digest fails EX_REQUEST_CONFLICT.
            var conflict = ws.AcceptCandidate(c2.Data!.CandidateId, 1, "req-idem-01");
            Assert(!conflict.Ok && conflict.Code == "EX_REQUEST_CONFLICT",
                $"EX-02 expected EX_REQUEST_CONFLICT, got {conflict.Code}");
            Console.WriteLine("[PASS] EX-02 durable requestKey idempotency and conflict refusal verified.");
        });
    }

    private static void RunEX03_UnverifiedAndPostVerifyTamper(string sampleDir, string oracleDll)
    {
        WithWorkspace(sampleDir, ws =>
        {
            var c1 = ws.ProposeWavePatch(MakeBurstWavePatch(1));
            Assert(c1.Ok, "EX-03 proposal failed.");

            // Unverified candidate cannot be accepted.
            var unverified = ws.AcceptCandidate(c1.Data!.CandidateId, 1, "req-unver");
            Assert(!unverified.Ok && unverified.Code == "EX_UNVERIFIED_OR_TAMPERED",
                $"EX-03 expected EX_UNVERIFIED_OR_TAMPERED before verify, got {unverified.Code}");

            var ver = ws.VerifyCandidateWithOracle(c1.Data.CandidateId, oracleDll);
            Assert(ver.Ok && ver.Data!.Verdict == "PASS", $"EX-03 oracle failed: {ver.Data?.Detail}");

            // Tamper candidate wave file on disk after oracle PASS -> rejected.
            string candWave = Path.Combine(ws.WorkspaceRoot, "candidates", c1.Data.CandidateId, "gameplay", "waves", "baseline.waves.json");
            byte[] origWave = File.ReadAllBytes(candWave);
            File.AppendAllText(candWave, "\n", new UTF8Encoding(false));
            var tampered = ws.AcceptCandidate(c1.Data.CandidateId, 1, "req-tampered-wave");
            Assert(!tampered.Ok && tampered.Code == "EX_UNVERIFIED_OR_TAMPERED",
                $"EX-03 expected EX_UNVERIFIED_OR_TAMPERED after post-verify wave tamper, got {tampered.Code}");
            File.WriteAllBytes(candWave, origWave);

            // Blocker 03: tamper replay or C# source file on disk after oracle PASS -> must also fail EX_UNVERIFIED_OR_TAMPERED.
            string candReplay = Path.Combine(ws.WorkspaceRoot, "candidates", c1.Data.CandidateId, "replays", "tidefront_baseline.atlantis-replay.jsonl");
            byte[] origReplay = File.ReadAllBytes(candReplay);
            File.AppendAllText(candReplay, "\n", new UTF8Encoding(false));
            var replayTamper = ws.AcceptCandidate(c1.Data.CandidateId, 1, "req-tampered-replay");
            Assert(!replayTamper.Ok && replayTamper.Code == "EX_UNVERIFIED_OR_TAMPERED",
                $"EX-03 expected EX_UNVERIFIED_OR_TAMPERED after replay tamper, got {replayTamper.Code}");
            File.WriteAllBytes(candReplay, origReplay);

            string candCode = Path.Combine(ws.WorkspaceRoot, "candidates", c1.Data.CandidateId, "src", "GameLogic", "TidefrontModule.cs");
            File.AppendAllText(candCode, "\n", new UTF8Encoding(false));
            var codeTamper = ws.AcceptCandidate(c1.Data.CandidateId, 1, "req-tampered-code");
            Assert(!codeTamper.Ok && codeTamper.Code == "EX_UNVERIFIED_OR_TAMPERED",
                $"EX-03 expected EX_UNVERIFIED_OR_TAMPERED after code tamper, got {codeTamper.Code}");
            Console.WriteLine("[PASS] EX-03 unverified and post-verify wave/replay/code tampering rejected.");
        });
    }

    private static void RunEX04_MidCommitStagingCrashRecovery(string sampleDir, string oracleDll)
    {
        WithWorkspace(sampleDir, ws =>
        {
            // Simulate crash leaving partial versions/v0002.staging/ before active_version.json flip.
            string stageDir = Path.Combine(ws.WorkspaceRoot, "versions", "v0002.staging");
            Directory.CreateDirectory(stageDir);
            File.WriteAllText(Path.Combine(stageDir, "partial.tmp"), "crash_leftover", new UTF8Encoding(false));

            var reopened = new ExperimentWorkspace(ws.WorkspaceRoot);
            var st = reopened.GetStatus();
            Assert(st.Ok && st.Data!.Active.ActiveVersion == 1 && st.Data.VersionCount == 1,
                $"EX-04 reopened workspace should stay at intact v1, got v{st.Data?.Active.ActiveVersion}");
            Assert(!Directory.Exists(stageDir), "EX-04 orphaned v0002.staging/ must be cleaned on reopen.");

            var c1 = reopened.ProposeWavePatch(MakeBurstWavePatch(1));
            Assert(reopened.VerifyCandidateWithOracle(c1.Data!.CandidateId, oracleDll).Data!.Verdict == "PASS", "EX-04 verify failed.");
            byte[] activeV1 = File.ReadAllBytes(Path.Combine(ws.WorkspaceRoot, "active_version.json"));
            byte[] ledgerV1 = File.ReadAllBytes(Path.Combine(ws.WorkspaceRoot, "ledger.jsonl"));

            var acc = reopened.AcceptCandidate(c1.Data.CandidateId, 1, "req-post-crash");
            Assert(acc.Ok && acc.Data!.ActiveVersion == 2, $"EX-04 post-crash accept failed: {acc.Code}");

            // Blocker 02a: crash after Directory.Move(v0002) before ledger commit -> orphan v0002 removed, retry commits v2.
            string afterRename = Path.Combine(Path.GetTempPath(), $"atlantis_ex04_rename_{Guid.NewGuid():N}");
            string afterLedger = Path.Combine(Path.GetTempPath(), $"atlantis_ex04_ledger_{Guid.NewGuid():N}");
            try
            {
                CopyDir(ws.WorkspaceRoot, afterRename);
                File.WriteAllBytes(Path.Combine(afterRename, "active_version.json"), activeV1);
                File.WriteAllBytes(Path.Combine(afterRename, "ledger.jsonl"), ledgerV1);
                var wsRename = new ExperimentWorkspace(afterRename);
                Assert(wsRename.GetStatus().Data!.Active.ActiveVersion == 1, "EX-04a expected v1 after orphan v0002 cleanup.");
                var retryRename = wsRename.AcceptCandidate(c1.Data.CandidateId, 1, "req-post-crash");
                Assert(retryRename.Ok && retryRename.Data!.ActiveVersion == 2 && wsRename.GetStatus().Data!.Active.ActiveVersion == 2,
                    $"EX-04a retry after rename crash failed: {retryRename.Code}");

                // Blocker 02b: crash after ledger commit before active_version.json swap -> roll forward to v2, retry ok, next write commits v3.
                CopyDir(ws.WorkspaceRoot, afterLedger);
                File.WriteAllBytes(Path.Combine(afterLedger, "active_version.json"), activeV1);
                var wsLedger = new ExperimentWorkspace(afterLedger);
                var stLedger = wsLedger.GetStatus();
                Assert(stLedger.Ok && stLedger.Data!.Active.ActiveVersion == 2, $"EX-04b expected roll-forward to v2, got v{stLedger.Data?.Active.ActiveVersion}");
                var retryLedger = wsLedger.AcceptCandidate(c1.Data.CandidateId, 1, "req-post-crash");
                Assert(retryLedger.Ok && retryLedger.Data!.ActiveVersion == 2 && wsLedger.GetStatus().Data!.Active.ActiveVersion == 2,
                    $"EX-04b same-key retry mismatch: {retryLedger.Code}");
                var c3 = wsLedger.ProposeWavePatch(MakeStaggeredWavePatch(2));
                Assert(c3.Ok && c3.Data is not null && wsLedger.VerifyCandidateWithOracle(c3.Data.CandidateId, oracleDll).Data!.Verdict == "PASS", "EX-04b v3 verify failed.");
                var accV3 = wsLedger.AcceptCandidate(c3.Data!.CandidateId, 2, "req-v3-after-ledger-crash");
                Assert(accV3.Ok && accV3.Data!.ActiveVersion == 3, $"EX-04b next write v3 failed: {accV3.Code}");
            }
            finally
            {
                try { if (Directory.Exists(afterRename)) Directory.Delete(afterRename, recursive: true); } catch { }
                try { if (Directory.Exists(afterLedger)) Directory.Delete(afterLedger, recursive: true); } catch { }
            }
            Console.WriteLine("[PASS] EX-04 staging, post-rename, and post-ledger crash recovery + subsequent v3 commit verified.");
        });
    }

    private static void RunEX05_RollbackConflictAndCleanMonotonicRollback(string sampleDir, string oracleDll)
    {
        WithWorkspace(sampleDir, ws =>
        {
            // v1 -> human edit turret (v2).
            var v2 = ws.ApplyHumanEdit(1, "human-v2",
                sceneEdits: new ScenePatchRequest(1, new[] { new SceneEntityEdit(Turret0Guid, Position: new[] { 0.0f, 0.8f, -6.3f }) }));
            Assert(v2.Ok && v2.Data!.ActiveVersion == 2, "EX-05 human v2 failed.");

            // Rollback across intervening human edit v2 -> v1 must refuse EX_ROLLBACK_CONFLICT.
            var conflictRb = ws.RollbackTo(targetVersion: 1, expectedVersion: 2, requestKey: "rb-conflict");
            Assert(!conflictRb.Ok && conflictRb.Code == "EX_ROLLBACK_CONFLICT",
                $"EX-05 expected EX_ROLLBACK_CONFLICT, got {conflictRb.Code}");

            // v2 -> agent wave edit (v3).
            var c3 = ws.ProposeWavePatch(MakeBurstWavePatch(2));
            Assert(c3.Ok && ws.VerifyCandidateWithOracle(c3.Data!.CandidateId, oracleDll).Data!.Verdict == "PASS", "EX-05 v3 verify failed.");
            var v3 = ws.AcceptCandidate(c3.Data!.CandidateId, 2, "acc-v3");
            Assert(v3.Ok && v3.Data!.ActiveVersion == 3, "EX-05 v3 accept failed.");

            // Clean rollback v3 -> v2 (no human edit in (2, 3]) produces monotonic v4 matching v2 digests!
            var v4 = ws.RollbackTo(targetVersion: 2, expectedVersion: 3, requestKey: "rb-clean-v2");
            Assert(v4.Ok && v4.Data!.ActiveVersion == 4 &&
                   v4.Data.ContentDigest == v2.Data!.ContentDigest &&
                   v4.Data.SceneSha256 == v2.Data.SceneSha256 &&
                   v4.Data.WaveSha256 == v2.Data.WaveSha256,
                $"EX-05 clean rollback must produce monotonic v4 matching v2 digest, got v={v4.Data?.ActiveVersion}");
            Console.WriteLine("[PASS] EX-05 overlapping human-edit rollback refused (EX_ROLLBACK_CONFLICT) and clean monotonic rollback v4==v2 verified.");
        });
    }

    private static void RunEX06_RestrictedScenePatchAndProtectionTamper(string sampleDir, string oracleDll)
    {
        WithWorkspace(sampleDir, ws =>
        {
            // 1. Locked turret fails EX_LOCKED_ENTITY.
            var rTurret = ws.ProposeScenePatch(new ScenePatchRequest(1, new[] { new SceneEntityEdit(Turret0Guid, Position: new[] { 0.0f, 0.8f, -6.0f }) }));
            Assert(!rTurret.Ok && rTurret.Code == "EX_LOCKED_ENTITY", $"EX-06 expected EX_LOCKED_ENTITY, got {rTurret.Code}");

            // 2. Parent anchor fails EX_LOCKED_ANCESTOR.
            var rAnc = ws.ProposeScenePatch(new ScenePatchRequest(1, new[] { new SceneEntityEdit(TurretAnchorGuid, Position: new[] { -9.5f, 0.0f, 0.0f }) }));
            Assert(!rAnc.Ok && rAnc.Code == "EX_LOCKED_ANCESTOR", $"EX-06 expected EX_LOCKED_ANCESTOR, got {rAnc.Code}");

            // 3. Unlisted/unknown node fails EX_UNKNOWN_ENTITY.
            var rUnknown = ws.ProposeScenePatch(new ScenePatchRequest(1, new[] { new SceneEntityEdit(UnknownNodeGuid, Position: new[] { 1.0f, 0.0f, 0.0f }) }));
            Assert(!rUnknown.Ok && rUnknown.Code == "EX_UNKNOWN_ENTITY", $"EX-06 expected EX_UNKNOWN_ENTITY, got {rUnknown.Code}");

            // 4. Existing non-writable node fails EX_ENTITY_NOT_WRITABLE.
            var rNotWritable = ws.ProposeScenePatch(new ScenePatchRequest(1, new[] { new SceneEntityEdit(SeaPlaneGuid, Position: new[] { 0.0f, -0.4f, 0.0f }) }));
            Assert(!rNotWritable.Ok && rNotWritable.Code == "EX_ENTITY_NOT_WRITABLE", $"EX-06 expected EX_ENTITY_NOT_WRITABLE, got {rNotWritable.Code}");

            // 5. Writable buoy passes propose + oracle verify + accept.
            var rBuoy = ws.ProposeScenePatch(new ScenePatchRequest(1, new[] { new SceneEntityEdit(BuoyNorthGuid, Position: new[] { 3.5f, 0.4f, -2.5f }) }));
            Assert(rBuoy.Ok, $"EX-06 writable buoy failed: {rBuoy.Code} {rBuoy.Message}");
            var verBuoy = ws.VerifyCandidateWithOracle(rBuoy.Data!.CandidateId, oracleDll);
            Assert(verBuoy.Ok && verBuoy.Data!.Verdict == "PASS", $"EX-06 writable buoy oracle failed: {verBuoy.Data?.Detail}");

            // 6. Tampering protection.json on an isolated candidate fails oracle & blocks accept.
            var rProtCand = ws.ProposeScenePatch(new ScenePatchRequest(1, new[] { new SceneEntityEdit(BuoyNorthGuid, Position: new[] { 3.2f, 0.4f, -2.5f }) }));
            Assert(rProtCand.Ok, "EX-06 second buoy cand failed.");
            string candProt = Path.Combine(ws.WorkspaceRoot, "candidates", rProtCand.Data!.CandidateId, "gameplay", "protection", "baseline.protection.json");
            File.WriteAllText(candProt, File.ReadAllText(candProt).Replace("\"policyVersion\": 1", "\"policyVersion\": 2"), new UTF8Encoding(false));
            var verTamper = ws.VerifyCandidateWithOracle(rProtCand.Data.CandidateId, oracleDll);
            Assert(!verTamper.Ok && verTamper.Code == "EX_UNVERIFIED_OR_TAMPERED",
                $"EX-06 protection.json tamper must fail receipt sealing, got ok={verTamper.Ok} code={verTamper.Code}");
            var accTamper = ws.AcceptCandidate(rProtCand.Data.CandidateId, 1, "req-prot-tamper");
            Assert(!accTamper.Ok && accTamper.Code == "EX_UNVERIFIED_OR_TAMPERED", $"EX-06 accept of protection-tampered cand must fail.");

            // Accept clean verified buoy edit -> v2.
            var accBuoy = ws.AcceptCandidate(rBuoy.Data.CandidateId, 1, "req-buoy-ok");
            Assert(accBuoy.Ok && accBuoy.Data!.ActiveVersion == 2, $"EX-06 buoy accept failed: {accBuoy.Code}");
            Console.WriteLine("[PASS] EX-06 writable buoy accepted while locked turret, ancestor, unknown node, and protection tamper rejected.");
        });
    }

    private static void RunCliCombinedCycleAndExitCodes(string sampleDir, string cliDll, string oracleDll)
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"atlantis_ex_cli_{Guid.NewGuid():N}");
        string wsDir = Path.Combine(tmp, "ws");
        Directory.CreateDirectory(tmp);
        try
        {
            // Usage error -> exit 2.
            int badRc = RunCli(cliDll, new[] { "unknown-cmd" }, out _);
            Assert(badRc == 2, $"CLI unknown command expected exit=2, got {badRc}");

            // Init + describe + status -> exit 0.
            Assert(RunCli(cliDll, new[] { "init", "--source", sampleDir, "--workspace", wsDir, "--json" }, out string initOut) == 0, initOut);
            using (JsonDocument d = JsonDocument.Parse(initOut))
                Assert(d.RootElement.GetProperty("ok").GetBoolean() && d.RootElement.GetProperty("data").GetProperty("active").GetProperty("activeVersion").GetInt32() == 1, "CLI init v1");

            Assert(RunCli(cliDll, new[] { "describe", "--workspace", wsDir, "--json" }, out string descOut) == 0, descOut);
            Assert(descOut.Contains(BuoyNorthGuid) && descOut.Contains(Turret0Guid), "CLI describe must list writable and protected entities.");

            // Combined wave + writable buoy proposal via CLI.
            string combJson = $$$"""
            {
              "baseVersion": 1,
              "wavePatch": {
                "waveId": "wave_3",
                "moves": [
                  { "spawnId": "w3_w01", "atTick": 2460, "groupId": "w3_burst_1" },
                  { "spawnId": "w3_w02", "atTick": 2460, "groupId": "w3_burst_1" },
                  { "spawnId": "w3_w03", "atTick": 2460, "groupId": "w3_burst_1" },
                  { "spawnId": "w3_w04", "atTick": 2460, "groupId": "w3_burst_1" },
                  { "spawnId": "w3_w05", "atTick": 2460, "groupId": "w3_burst_1" },
                  { "spawnId": "w3_w06", "atTick": 2460, "groupId": "w3_burst_1" },
                  { "spawnId": "w3_w07", "atTick": 3060, "groupId": "w3_burst_2" },
                  { "spawnId": "w3_w08", "atTick": 3060, "groupId": "w3_burst_2" },
                  { "spawnId": "w3_w09", "atTick": 3060, "groupId": "w3_burst_2" },
                  { "spawnId": "w3_w10", "atTick": 3060, "groupId": "w3_burst_2" },
                  { "spawnId": "w3_w11", "atTick": 3060, "groupId": "w3_burst_2" },
                  { "spawnId": "w3_w12", "atTick": 3060, "groupId": "w3_burst_2" }
                ]
              },
              "scenePatch": {
                "edits": [{ "entityGuid": "{{{BuoyNorthGuid}}}", "position": [3.5, 0.4, -2.5] }]
              }
            }
            """;
            string patchFile = Path.Combine(tmp, "combined.json");
            File.WriteAllText(patchFile, combJson, new UTF8Encoding(false));

            Assert(RunCli(cliDll, new[] { "propose-combined", "--workspace", wsDir, "--patch", patchFile, "--json" }, out string propOut) == 0, propOut);
            string candId;
            using (JsonDocument d = JsonDocument.Parse(propOut))
                candId = d.RootElement.GetProperty("data").GetProperty("candidateId").GetString()!;

            Assert(RunCli(cliDll, new[] { "verify", "--workspace", wsDir, "--candidate", candId, "--oracle", oracleDll, "--json" }, out string verOut) == 0, verOut);
            Assert(verOut.Contains("\"verdict\":\"PASS\""), $"CLI verify expected PASS: {verOut}");

            Assert(RunCli(cliDll, new[] { "accept", "--workspace", wsDir, "--candidate", candId, "--expected-version", "1", "--request-key", "cli-comb-v2", "--json" }, out string accOut) == 0, accOut);
            using (JsonDocument d = JsonDocument.Parse(accOut))
                Assert(d.RootElement.GetProperty("data").GetProperty("activeVersion").GetInt32() == 2, "CLI accept committed v2");

            Assert(RunCli(cliDll, new[] { "rollback", "--workspace", wsDir, "--to", "1", "--expected-version", "2", "--request-key", "cli-rb-v3", "--json" }, out string rbOut) == 0, rbOut);
            using (JsonDocument d = JsonDocument.Parse(rbOut))
                Assert(d.RootElement.GetProperty("data").GetProperty("activeVersion").GetInt32() == 3, "CLI rollback committed monotonic v3");

            Console.WriteLine("[PASS] CLI combined wave+buoy propose/verify/accept/rollback and exit-code contract verified.");
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    private static WavePatchRequest MakeBurstWavePatch(int baseVer) => new(baseVer, "wave_3", new[]
    {
        new WavePatchMove("w3_w01", 2460, "w3_burst_1"),
        new WavePatchMove("w3_w02", 2460, "w3_burst_1"),
        new WavePatchMove("w3_w03", 2460, "w3_burst_1"),
        new WavePatchMove("w3_w04", 2460, "w3_burst_1"),
        new WavePatchMove("w3_w05", 2460, "w3_burst_1"),
        new WavePatchMove("w3_w06", 2460, "w3_burst_1"),
        new WavePatchMove("w3_w07", 3060, "w3_burst_2"),
        new WavePatchMove("w3_w08", 3060, "w3_burst_2"),
        new WavePatchMove("w3_w09", 3060, "w3_burst_2"),
        new WavePatchMove("w3_w10", 3060, "w3_burst_2"),
        new WavePatchMove("w3_w11", 3060, "w3_burst_2"),
        new WavePatchMove("w3_w12", 3060, "w3_burst_2"),
    });

    private static WavePatchRequest MakeStaggeredWavePatch(int baseVer) => new(baseVer, "wave_3", new[]
    {
        new WavePatchMove("w3_w01", 2430, "w3_s1"),
        new WavePatchMove("w3_w02", 2430, "w3_s1"),
        new WavePatchMove("w3_w03", 2520, "w3_s1"),
        new WavePatchMove("w3_w04", 2520, "w3_s1"),
        new WavePatchMove("w3_w05", 2610, "w3_s1"),
        new WavePatchMove("w3_w06", 2610, "w3_s1"),
        new WavePatchMove("w3_w07", 3120, "w3_s2"),
        new WavePatchMove("w3_w08", 3120, "w3_s2"),
        new WavePatchMove("w3_w09", 3210, "w3_s2"),
        new WavePatchMove("w3_w10", 3210, "w3_s2"),
        new WavePatchMove("w3_w11", 3300, "w3_s2"),
        new WavePatchMove("w3_w12", 3300, "w3_s2"),
    });

    private static void WithWorkspace(string sampleDir, Action<ExperimentWorkspace> action)
    {
        string wsDir = Path.Combine(Path.GetTempPath(), $"atlantis_ex_test_{Guid.NewGuid():N}");
        try
        {
            var init = ExperimentWorkspace.Init(sampleDir, wsDir);
            Assert(init.Ok && init.Data!.Active.ActiveVersion == 1, $"Workspace init failed: {init.Code} {init.Message}");
            action(new ExperimentWorkspace(wsDir));
        }
        finally
        {
            try { if (Directory.Exists(wsDir)) Directory.Delete(wsDir, recursive: true); } catch { }
        }
    }

    private static int RunCli(string cliDll, IReadOnlyList<string> args, out string stdout)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(cliDll);
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        stdout = p.StandardOutput.ReadToEnd().Trim();
        string stderr = p.StandardError.ReadToEnd().Trim();
        p.WaitForExit();
        if (string.IsNullOrEmpty(stdout)) stdout = stderr;
        return p.ExitCode;
    }

    private static string Req(Dictionary<string, string> opts, string key) =>
        opts.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v)
            ? v
            : throw new ArgumentException($"Missing required option '{key}'.");

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string f in Directory.EnumerateFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
        foreach (string d in Directory.EnumerateDirectories(src))
            CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException("ASSERTION FAILED: " + msg);
    }
}
