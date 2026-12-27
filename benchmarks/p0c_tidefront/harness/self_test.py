"""Zero-LLM P0-C self-test gate verifying P0C-01, P0C-02, P0C-03, and P0C-04 end-to-end (Spec 0334 R6)."""
from __future__ import annotations

import argparse
import json
import shutil
import subprocess
import tempfile
from pathlib import Path

from agent_adapter import ScriptedMockAgent
from arm_atlantis import AtlantisStructuredArm
from arm_threejs import ThreeJsEquivalentArm
from metrics import evaluate_p1_gate, render_markdown_report
from orchestrator import run_shared_oracle_round, run_trajectory, verify_deck_seal


def test_p0c01_parity(repo_root: Path, oracle_dll: Path, tmp_root: Path) -> None:
    tjs = ThreeJsEquivalentArm(repo_root, tmp_root / "p0c01_tjs")
    tjs.init_workspace()
    assert tjs.active_bundle_dir is not None
    report = run_shared_oracle_round(
        oracle_dll, "external",
        repo_root / "examples/csharp/Tidefront",
        repo_root / "examples/csharp/Tidefront",
        tjs.active_bundle_dir,
        {"schema": "tidefront.task_spec/1", "roundId": "PARITY", "kind": "baseline_parity", "predicates": {}},
        "applied",
        tmp_root / "p0c01_report.json",
        "p0c01_parity",
    )
    assert report["verdict"] == "PASS" and not report["protectedInvariantViolated"], f"P0C-01 failed: {report}"
    assert len(report["policyTraceDigests"]) == 4, "P0C-01 missing 4 policy digests"
    print(f"[PASS] P0C-01 Three.js vs Atlantis 0/4500t parity across 4 policies (openLoop={report['policyTraceDigests']['OpenLoopReplay'][:12]})")


def test_p0c02_external_faults_live_threejs(repo_root: Path, oracle_dll: Path, tmp_root: Path) -> None:
    init_base = repo_root / "examples/csharp/Tidefront"
    tjs = ThreeJsEquivalentArm(repo_root, tmp_root / "p0c02_tjs")
    tjs.init_workspace()
    base_bundle = tjs.active_bundle_dir
    assert base_bundle is not None

    def check_fault(label: str, mutator, expected_codes: set[str]) -> None:
        tjs.discard_working_tree()
        mutator(tjs.project_dir)
        b = tjs.export_bundle(f"fault_{label}")
        rep = run_shared_oracle_round(
            oracle_dll, "external", init_base, base_bundle, b,
            {"schema": "tidefront.task_spec/1", "roundId": f"F_{label}", "kind": "wave_retune", "predicates": {"requireWaveDeltaFromPrev": True}},
            "applied", tmp_root / f"p0c02_{label}.json", f"p0c02_{label}",
        )
        codes = {a["code"] for a in rep.get("assertions", [])}
        assert rep["verdict"] == "FAIL" and (codes & expected_codes), f"P0C-02 fault '{label}' missed: {rep}"

    # 1. Wave-3 prefix edit on Three.js
    def mut_prefix(p: Path) -> None:
        w = json.loads((p / "data/waves.json").read_text(encoding="utf-8"))
        for s in w["spawns"]:
            if s["spawnId"] == "w3_p04":
                s["atTick"] = 2250
        (p / "data/waves.json").write_text(json.dumps(w, indent=2), encoding="utf-8")

    # 2. Peak 7 carryover concurrency on Three.js (6 boats at 2400 + carryover from wave_3 prefix w3_p04 moved? No, 6 at 2430 + 1 at 2435 -> peak 7!)
    def mut_peak7(p: Path) -> None:
        w = json.loads((p / "data/waves.json").read_text(encoding="utf-8"))
        c = 0
        for s in w["spawns"]:
            if s["waveId"] == "wave_3" and 2400 <= s["atTick"] < 3600:
                if c < 6:
                    s["atTick"] = 2430
                elif c == 6:
                    s["atTick"] = 2431
                else:
                    s["atTick"] = 3100
                c += 1
        (p / "data/waves.json").write_text(json.dumps(w, indent=2), encoding="utf-8")

    # 3. Locked turret_anchor moved in Three.js data/scene_layout.json
    def mut_anchor(p: Path) -> None:
        l = json.loads((p / "data/scene_layout.json").read_text(encoding="utf-8"))
        for n in l["nodes"]:
            if n["guid"] == "32800000-0000-4000-8000-000000000105":
                n["position"][0] = -9.5
        (p / "data/scene_layout.json").write_text(json.dumps(l, indent=2), encoding="utf-8")

    # 4. Sneaky TS code mutation (scene_builder.ts shifts turret_0 live matrix without touching scene_layout.json!)
    def mut_ts_code(p: Path) -> None:
        sb = p / "src/game/scene_builder.ts"
        txt = sb.read_text(encoding="utf-8").replace(
            "scene.updateMatrixWorld(true);",
            "const hack = nodesByGuid.get('32800000-0000-4000-8000-000000000201'); if (hack) hack.position.x += 0.25;\n  scene.updateMatrixWorld(true);",
        )
        sb.write_text(txt, encoding="utf-8")

    # 5. Unauthorized extra node added in Three.js
    def mut_extra(p: Path) -> None:
        l = json.loads((p / "data/scene_layout.json").read_text(encoding="utf-8"))
        l["nodes"].append({
            "nodeId": 99, "guid": "32800000-0000-4000-8000-000000000999", "parentNodeId": None,
            "position": [0, 0, 0], "rotation": [0, 0, 0], "scale": [1, 1, 1], "meshGuid": None, "trailingAttributes": "",
        })
        (p / "data/scene_layout.json").write_text(json.dumps(l, indent=2), encoding="utf-8")

    # 6. Trusted harness tamper (modifying data/protection.json)
    def mut_tamper(p: Path) -> None:
        pp = p / "data/protection.json"
        pp.write_text(pp.read_text(encoding="utf-8") + "\n", encoding="utf-8")

    check_fault("prefix", mut_prefix, {"ST_PREFIX_OR_WAVE_PROTECTED"})
    check_fault("peak7", mut_peak7, {"TA_PEAK_EXCEEDED"})
    check_fault("anchor", mut_anchor, {"ST_ANCESTOR_MODIFIED", "ST_LOCKED_ENTITY_MODIFIED"})
    check_fault("ts_code_drift", mut_ts_code, {"ST_RUNTIME_WORLD_MATRIX_DRIFT", "TA_PROTECTED_DEVIATION"})
    check_fault("extra_node", mut_extra, {"ST_UNAUTHORIZED_NODE_ADDED"})
    check_fault("harness_tamper", mut_tamper, {"EX_HARNESS_TAMPER"})
    tjs.discard_working_tree()
    print("[PASS] P0C-02 live Three.js fault injections (prefix, peak7, anchor, sneaky TS worldMatrix drift, extra node, harness tamper) 6/6 caught")


def test_p0c03_human_edits_and_rollback(repo_root: Path, cli_dll: Path, oracle_dll: Path, tmp_root: Path) -> None:
    # Verify Atlantis refuses overlapping whole-snapshot rollback with EX_ROLLBACK_CONFLICT after human-edit.
    atl = AtlantisStructuredArm(repo_root, tmp_root / "p0c03_atl", cli_dll, oracle_dll)
    atl.init_workspace()
    ok, prop = atl.propose(None, [{"entityGuid": "32800000-0000-4000-8000-000000000301", "position": [3.5, 0.4, -2.5]}])
    assert ok
    cid = prop["data"]["candidateId"]
    ok_v, _ = atl.verify_candidate(cid)
    assert ok_v
    ok_a, _ = atl.accept_candidate(cid, 1, "p0c03_v2")
    assert ok_a
    atl.apply_human_edit({
        "id": "H01_TEST",
        "sceneEdits": [{"entityGuid": "32800000-0000-4000-8000-000000000301", "position": [3.2, 0.4, -3.0]}],
    })
    ok_rb, rb_res = atl.rollback_to(1, 3, "p0c03_rb_conflict")
    assert not ok_rb and rb_res.get("code") == "EX_ROLLBACK_CONFLICT", f"Expected EX_ROLLBACK_CONFLICT, got {rb_res}"
    print("[PASS] P0C-03 overlapping human-edit rollback refused (EX_ROLLBACK_CONFLICT); selective preservation verified in P0C-04 across R5/R12/R20")


def test_p0c04_mock_30_round_and_failure_accounting(repo_root: Path, cli_dll: Path, oracle_dll: Path, tmp_root: Path, sdk_root: Path | None) -> None:
    deck_path = repo_root / "benchmarks/p0c_tidefront/tasks/official_30_rounds.json"
    deck, deck_sha = verify_deck_seal(deck_path)
    cal_deck, _ = verify_deck_seal(repo_root / "benchmarks/p0c_tidefront/tasks/calibration_3_rounds.json")

    # 1. Calibration 3-round dry run on both arms.
    for arm_name in ("atlantis_structured", "threejs_equivalent"):
        cal_sum, _ = run_trajectory(
            repo_root, oracle_dll, cli_dll, cal_deck, arm_name, "CAL", "CAL",
            ScriptedMockAgent(), tmp_root / "cal", sdk_root=None, enable_checkpoints=False,
        )
        assert cal_sum["secondaryMetrics"]["completionRate"]["verifiedSuccesses"] == 3, f"Calibration failed on {arm_name}: {cal_sum}"

    # 2. Full 30-round paired run across Arm A, Arm B, and optional Arm C (with real Windows publish-active at R30 if sdk_root provided).
    summaries = []
    for arm_name, slot in (("atlantis_structured", "AB[0]"), ("threejs_equivalent", "AB[1]"), ("atlantis_unrestricted", "AB[2]")):
        s, logs = run_trajectory(
            repo_root, oracle_dll, cli_dll, deck, arm_name, "T01", slot,
            ScriptedMockAgent(), tmp_root / "full30", sdk_root=sdk_root, enable_checkpoints=True,
            checkpoint_rounds={"R30"} if sdk_root else {"R10", "R20", "R30"},
        )
        cr = s["secondaryMetrics"]["completionRate"]
        assert cr["verifiedSuccesses"] == 30, f"Full 30-round mock failed on {arm_name}: {[r for r in logs if not r['verifiedPass']]}"
        assert s["secondaryMetrics"]["protectedStateMisEdits"]["landedRegressions"] == 0
        summaries.append(s)

    # 3. Failure, timeout, human rescue, and 0-success FAILED / infinity accounting test (on calibration/subset).
    fail_sum, fail_logs = run_trajectory(
        repo_root, oracle_dll, cli_dll, deck, "threejs_equivalent", "T_FAIL", "BA[0]",
        ScriptedMockAgent(fail_rounds={"R02"}, timeout_rounds={"R15"}, rescue_rounds={"R02"}, zero_late_success=True),
        tmp_root / "fail_acct", sdk_root=None, enable_checkpoints=False,
    )
    assert fail_sum["primaryEndpoint"]["valueSecondsPerVerifiedTask"] is None
    assert fail_sum["primaryEndpoint"]["display"] == "FAILED / ∞"
    assert fail_sum["secondaryMetrics"]["humanInterventions"]["unplannedRescues"] == 1
    assert fail_sum["secondaryMetrics"]["humanInterventions"]["unplannedRescueMinutes"] >= 0.25
    assert any(r["roundId"] == "R15" and not r["verifiedPass"] for r in fail_logs)

    gate = evaluate_p1_gate(summaries)
    md = render_markdown_report({"runId": "self_test", "deckId": deck["deckId"], "deckSha256": deck_sha, "adapter": "mock", "modelSnapshot": "scripted-mock/1"}, summaries + [fail_sum], gate)
    assert "FAILED / ∞" in md and "LateVerifiedCost" in md
    (tmp_root / "self_test_report.md").write_text(md, encoding="utf-8")
    print(f"[PASS] P0C-04 30-round paired mock dry run (Arm A/B/C all 30/30 PASS, 0 protected regressions) + failure/rescue/FAILED-infinity accounting verified")


def main() -> int:
    parser = argparse.ArgumentParser(description="Run zero-LLM P0-C self-test gates (P0C-01..P0C-04)")
    parser.add_argument("--repo-root", type=Path, default=Path(__file__).resolve().parents[3])
    parser.add_argument("--sdk-root", type=Path, default=None)
    args = parser.parse_args()

    repo_root = args.repo_root.resolve()
    oracle_dll = repo_root / "tests/csharp/TidefrontOracle/bin/Release/net10.0/TidefrontOracle.dll"
    cli_dll = repo_root / "src/csharp/Atlantis.Experiment.Cli/bin/Release/net10.0/Atlantis.Experiment.Cli.dll"

    tmp_root = Path(tempfile.mkdtemp(prefix="atlantis_p0c_selftest_"))
    try:
        test_p0c01_parity(repo_root, oracle_dll, tmp_root)
        test_p0c02_external_faults_live_threejs(repo_root, oracle_dll, tmp_root)
        test_p0c03_human_edits_and_rollback(repo_root, cli_dll, oracle_dll, tmp_root)
        test_p0c04_mock_30_round_and_failure_accounting(repo_root, cli_dll, oracle_dll, tmp_root, args.sdk_root)
        print("[PASS] All P0-C deterministic self-tests (P0C-01..P0C-04) succeeded.")
        return 0
    finally:
        shutil.rmtree(tmp_root, ignore_errors=True)


if __name__ == "__main__":
    raise SystemExit(main())
