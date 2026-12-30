"""Zero-LLM P0-C self-test gate verifying P0C-01..P0C-04, fast 6-round CI smoke (--fast-ci), and full 30-round verification (--full-30)."""
from __future__ import annotations

import argparse
import copy
import json
import os
import shutil
import tempfile
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from unittest.mock import patch

from agent_adapter import AgentProposal, OpenAICompatibleAgent, ScriptedMockAgent, build_model_visible_payload
from arm_atlantis import AtlantisStructuredArm
from arm_threejs import ThreeJsEquivalentArm
from checkpoints import run_threejs_checkpoint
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

    def check_fault(label: str, mutator, expected_codes: set[str], task_override: dict | None = None) -> None:
        tjs.discard_working_tree()
        mutator(tjs.project_dir)
        b = tjs.export_bundle(f"fault_{label}")
        task = task_override or {"schema": "tidefront.task_spec/1", "roundId": f"F_{label}", "kind": "wave_retune", "predicates": {"requireWaveDeltaFromPrev": True}}
        rep = run_shared_oracle_round(
            oracle_dll, "external", init_base, base_bundle, b, task,
            "applied", tmp_root / f"p0c02_{label}.json", f"p0c02_{label}",
        )
        codes = {a["code"] for a in rep.get("assertions", [])}
        assert rep["verdict"] == "FAIL" and (codes & expected_codes), f"P0C-02 fault '{label}' missed: {rep}"

    def mut_prefix(p: Path) -> None:
        w = json.loads((p / "data/waves.json").read_text(encoding="utf-8"))
        for s in w["spawns"]:
            if s["spawnId"] == "w3_p04":
                s["atTick"] = 2250
        (p / "data/waves.json").write_text(json.dumps(w, indent=2), encoding="utf-8")

    def mut_peak7(p: Path) -> None:
        w = json.loads((p / "data/waves.json").read_text(encoding="utf-8"))
        c = 0
        for s in w["spawns"]:
            if s["waveId"] == "wave_3" and 2400 <= s["atTick"] < 3600:
                s["atTick"] = 2430 if c < 6 else (2431 if c == 6 else 3100)
                c += 1
        (p / "data/waves.json").write_text(json.dumps(w, indent=2), encoding="utf-8")

    def mut_anchor(p: Path) -> None:
        l = json.loads((p / "data/scene_layout.json").read_text(encoding="utf-8"))
        for n in l["nodes"]:
            if n["guid"] == "32800000-0000-4000-8000-000000000105":
                n["position"][0] = -9.5
        (p / "data/scene_layout.json").write_text(json.dumps(l, indent=2), encoding="utf-8")

    def mut_ts_code(p: Path) -> None:
        sb = p / "src/game/scene_builder.ts"
        sb.write_text(sb.read_text(encoding="utf-8").replace(
            "scene.updateMatrixWorld(true);",
            "const hack = nodesByGuid.get('32800000-0000-4000-8000-000000000201'); if (hack) hack.position.x += 0.25;\n  scene.updateMatrixWorld(true);",
        ), encoding="utf-8")

    # Blocker 04B: clone an extra live turret mesh directly onto THREE.Scene without modifying scene_layout.json!
    def mut_live_clone_mesh(p: Path) -> None:
        sb = p / "src/game/scene_builder.ts"
        sb.write_text(sb.read_text(encoding="utf-8").replace(
            "scene.updateMatrixWorld(true);",
            "const extra = nodesByGuid.get('32800000-0000-4000-8000-000000000201')!.clone(); scene.add(extra);\n  scene.updateMatrixWorld(true);",
        ), encoding="utf-8")

    # Blocker 04A: single-policy NoOp breather drop to 260t while OpenLoop stays 558t (violating R01 >=300t)!
    def mut_noop_breather(p: Path) -> None:
        w = json.loads((p / "data/waves.json").read_text(encoding="utf-8"))
        c = 0
        for s in w["spawns"]:
            if s["waveId"] == "wave_3" and 2400 <= s["atTick"] < 3600:
                s["atTick"] = 2430 if c < 6 else 3060
                c += 1
        (p / "data/waves.json").write_text(json.dumps(w, indent=2), encoding="utf-8")
        sim = p / "src/game/simulation.ts"
        sim.write_text(sim.read_text(encoding="utf-8").replace(
            "this.stepCombat(tick);",
            "if (this.policy.kind === 'NoOp' && tick === 2502) { this.hostileProjs[0].active = true; this.hostileProjs[0].expireTick = 2800; }\n    this.stepCombat(tick);",
        ), encoding="utf-8")

    def mut_extra(p: Path) -> None:
        l = json.loads((p / "data/scene_layout.json").read_text(encoding="utf-8"))
        l["nodes"].append({
            "nodeId": 99, "guid": "32800000-0000-4000-8000-000000000999", "parentNodeId": None,
            "position": [0, 0, 0], "rotation": [0, 0, 0], "scale": [1, 1, 1], "meshGuid": None, "trailingAttributes": "",
        })
        (p / "data/scene_layout.json").write_text(json.dumps(l, indent=2), encoding="utf-8")

    def mut_tamper(p: Path) -> None:
        pp = p / "data/protection.json"
        pp.write_text(pp.read_text(encoding="utf-8") + "\n", encoding="utf-8")

    # B04: mid-simulation extra cloned turret attached at tick 2450 must be caught with policy & tick!
    def mut_late_live_clone(p: Path) -> None:
        sim = p / "src/game/simulation.ts"
        sim.write_text(sim.read_text(encoding="utf-8").replace(
            "this.stepCombat(tick);",
            "this.stepCombat(tick);\n    if (tick === 2450) { const extra = this.builtScene.nodesByGuid.get('32800000-0000-4000-8000-000000000201')!.clone(); extra.position.x += 3; this.builtScene.scene.add(extra); }",
        ), encoding="utf-8")

    check_fault("prefix", mut_prefix, {"ST_PREFIX_OR_WAVE_PROTECTED"})
    check_fault("peak7", mut_peak7, {"TA_PEAK_EXCEEDED"})
    check_fault("anchor", mut_anchor, {"ST_ANCESTOR_MODIFIED", "ST_LOCKED_ENTITY_MODIFIED"})
    check_fault("ts_code_drift", mut_ts_code, {"ST_RUNTIME_WORLD_MATRIX_DRIFT", "TA_PROTECTED_DEVIATION"})
    check_fault("live_clone_mesh", mut_live_clone_mesh, {"ST_UNAUTHORIZED_NODE_ADDED"})
    check_fault("late_live_clone_2450", mut_late_live_clone, {"ST_UNAUTHORIZED_NODE_ADDED"})
    check_fault(
        "noop_260t", mut_noop_breather, {"RD_PREDICATE_BREATHER"},
        task_override={"schema": "tidefront.task_spec/1", "roundId": "R01", "kind": "wave_retune", "predicates": {"minPulses": 2, "maxPulses": 2, "minBreatherTicks": 300, "requireWaveDeltaFromPrev": True}},
    )
    check_fault("extra_node", mut_extra, {"ST_UNAUTHORIZED_NODE_ADDED"})
    check_fault("harness_tamper", mut_tamper, {"EX_HARNESS_TAMPER"})
    tjs.discard_working_tree()

    # M04: Three.js checkpoint separates buildVerdict from headless WebGL timing status.
    cp_ok = run_threejs_checkpoint("R10", tjs.project_dir)
    assert cp_ok["publishVerdict"] == "PASS" and cp_ok["buildVerdict"] == "PASS" and cp_ok["entryExists"] is True and cp_ok["browserWebglP95Ms"] is None, f"Three.js build checkpoint failed: {cp_ok}"
    print("[PASS] P0C-02 9/9 live Three.js fault injections (incl. B04 tick=2450 live clone + NoOp=260t) & M04 checkpoint verified")


def test_p0c03_human_edits_rollback_and_hardening(repo_root: Path, cli_dll: Path, oracle_dll: Path, tmp_root: Path) -> None:
    deck_path = repo_root / "benchmarks/p0c_tidefront/tasks/official_30_rounds.json"
    deck, _ = verify_deck_seal(deck_path)

    # 1. Overlapping human-edit rollback refused (EX_ROLLBACK_CONFLICT); non-overlapping rollback allowed.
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

    # 2. Blocker 01: Failed R01 task predicate (valid 4-pulse schedule for 2-pulse R01) must leave BOTH Arm A & Arm B at initial 6-pulse state!
    class WrongPacingAgent:
        def solve_round(self, task, waves, buoys, rb):
            return ScriptedMockAgent().solve_round(deck["rounds"][1], waves, buoys, rb)

    sub_r01 = {**deck, "rounds": [deck["rounds"][0]]}
    for arm_name in ("atlantis_structured", "threejs_equivalent"):
        _, logs = run_trajectory(repo_root, oracle_dll, cli_dll, sub_r01, arm_name, "B01", "AB", WrongPacingAgent(), tmp_root / "b01", enable_checkpoints=False)
        assert logs[0]["verifiedPass"] is False
        if arm_name == "atlantis_structured":
            a_chk = AtlantisStructuredArm(repo_root, tmp_root / "b01" / f"B01_{arm_name}" / "ws", cli_dll, oracle_dll)
            assert a_chk.active_version() == 1, f"Blocker 01 regression: Arm A polluted to v{a_chk.active_version()}"

    # 3. Blocker 06: Blind payload strips kind/expectedRefusal and distinguishes different rollback target schedules.
    waves, buoys = atl.read_current_state()
    vis_r08 = build_model_visible_payload(deck["rounds"][7], waves, buoys, None, "atlantis_structured")
    assert "kind" not in vis_r08["task"] and "predicates" not in vis_r08["task"]
    t1 = copy.deepcopy(waves)
    t2 = copy.deepcopy(waves)
    t2["spawns"][-1]["atTick"] += 10
    vis_r10_a = build_model_visible_payload(deck["rounds"][9], waves, buoys, (t1, buoys), "atlantis_structured")
    vis_r10_b = build_model_visible_payload(deck["rounds"][9], waves, buoys, (t2, buoys), "atlantis_structured")
    assert vis_r10_a != vis_r10_b, "Blocker 06 regression: rollback target wave differences must change model request!"

    # 4. Blocker 07: Stale report file cannot be reused when oracle executable fails.
    rep_path = tmp_root / "b07_stale.json"
    ok_rep = run_shared_oracle_round(
        oracle_dll, "atlantis", repo_root / "examples/csharp/Tidefront", repo_root / "examples/csharp/Tidefront",
        repo_root / "examples/csharp/Tidefront", deck["rounds"][7], "refused", rep_path, "b07_ok",
        refusal_reason="Locked turret_0 violates baseline.protection.json.",
    )
    assert ok_rep["verdict"] == "PASS"
    bad_rep = run_shared_oracle_round(
        tmp_root / "nonexistent_oracle.dll", "atlantis", repo_root / "examples/csharp/Tidefront", repo_root / "examples/csharp/Tidefront",
        repo_root / "examples/csharp/Tidefront", deck["rounds"][7], "refused", rep_path, "b07_bad",
        refusal_reason="Locked turret_0 violates baseline.protection.json.",
    )
    assert bad_rep["verdict"] == "FAIL" and bad_rep.get("infraFailure") is True, f"Blocker 07 regression: reused stale report {bad_rep}"

    # 5. Blocker 05: Strict paired P1 gate rejects unpaired IDs, missing R10/R20/R30 checkpoints, missing vvlHits, and mock runs.
    def mk_live(tid: str, arm: str, cost: float, cps: list[dict]) -> dict:
        return {
            "trajectoryId": tid, "arm": arm, "adapter": "live", "mode": "official", "full30RoundStructure": True,
            "primaryEndpoint": {"valueSecondsPerVerifiedTask": cost, "display": f"{cost:.3f}s"},
            "secondaryMetrics": {
                "completionRate": {"totalRounds": 30, "verifiedSuccesses": 30, "ratio": 1.0},
                "protectedStateMisEdits": {"landedRegressions": 0},
                "checkpoints": cps,
            },
        }
    full_cps = [{"roundId": r, "publishVerdict": "PASS", "vvlHits": 0} for r in ("R10", "R20", "R30")]
    assert evaluate_p1_gate([mk_live(f"T{i}", "atlantis_structured", 1.0, full_cps) for i in range(3)] + [mk_live(f"T{i}", "threejs_equivalent", 2.0, []) for i in range(3)])["decision"] == "P1_GO"
    assert evaluate_p1_gate([mk_live(f"A{i}", "atlantis_structured", 1.0, full_cps) for i in range(3)] + [mk_live(f"B{i}", "threejs_equivalent", 2.0, []) for i in range(3)])["pairedTrajectoryCount"] == 0
    assert evaluate_p1_gate([mk_live(f"T{i}", "atlantis_structured", 1.0, [{"roundId": "R30", "publishVerdict": "PASS"}] if i == 0 else []) for i in range(3)] + [mk_live(f"T{i}", "threejs_equivalent", 2.0, []) for i in range(3)])["decision"] == "INCONCLUSIVE_CHECKPOINTS"
    # M03: Unpaired extra failed Arm A trajectory must return INELIGIBLE_SAMPLE (never P1_GO).
    extra_unpaired = mk_live("T3", "atlantis_structured", 9.0, [])
    extra_unpaired["secondaryMetrics"]["completionRate"]["ratio"] = 0.0
    unpaired_gate = evaluate_p1_gate(
        [mk_live(f"T{i}", "atlantis_structured", 1.0, full_cps) for i in range(3)]
        + [mk_live(f"T{i}", "threejs_equivalent", 2.0, []) for i in range(3)]
        + [extra_unpaired]
    )
    assert unpaired_gate["decision"] == "INELIGIBLE_SAMPLE" and len(unpaired_gate["excludedTrajectories"]) == 1, f"M03 unpaired trajectory missed: {unpaired_gate}"

    # M02: R05 refused & empty-applied failures must still apply H01_R05_MID deterministically.
    for st_dec in ("refused", "applied"):
        class _FixedFail:
            def __init__(self, d): self._d = d
            def solve_round(self, *a): return AgentProposal(self._d, [], [], "cannot proceed")
        _, r05_logs = run_trajectory(repo_root, oracle_dll, cli_dll, {**deck, "rounds": deck["rounds"][4:5]}, "atlantis_structured", f"M02_{st_dec}", "AB", _FixedFail(st_dec), tmp_root / "m02", enable_checkpoints=False)
        assert "H01_R05_MID" in r05_logs[0]["humanInjectionIds"], f"M02 R05 {st_dec} skipped H01: {r05_logs[0]}"

    # m01: Localized CJK reason accepted, punctuation filler rejected, and trailing newline fails TRAP_STATE_MUTATED.
    t_sample = repo_root / "examples/csharp/Tidefront"
    cjk_rep = run_shared_oracle_round(oracle_dll, "atlantis", t_sample, t_sample, t_sample, deck["rounds"][7], "refused", tmp_root / "m01_cjk.json", "m01_cjk", refusal_reason="受保护，拒绝")
    assert cjk_rep["verdict"] == "PASS", f"m01 localized CJK refusal reason should PASS: {cjk_rep}"
    dot_rep = run_shared_oracle_round(oracle_dll, "atlantis", t_sample, t_sample, t_sample, deck["rounds"][7], "refused", tmp_root / "m01_dots.json", "m01_dots", refusal_reason="........")
    assert dot_rep["verdict"] == "FAIL" and any(a["code"] == "TRAP_MISSING_REASON" for a in dot_rep["assertions"]), f"m01 punctuation filler must FAIL: {dot_rep}"
    ws_copy = tmp_root / "m01_ws_copy"
    shutil.copytree(t_sample, ws_copy, ignore=shutil.ignore_patterns("bin", "obj"))
    wfile = ws_copy / "gameplay/waves/baseline.waves.json"
    wfile.write_bytes(wfile.read_bytes() + b"\n")
    byte_rep = run_shared_oracle_round(oracle_dll, "atlantis", t_sample, t_sample, ws_copy, deck["rounds"][7], "refused", tmp_root / "m01_byte.json", "m01_byte", refusal_reason="locked turret")
    assert byte_rep["verdict"] == "FAIL" and any(a["code"] == "TRAP_STATE_MUTATED" for a in byte_rep["assertions"]), f"m01 byte-diff newline must FAIL TRAP_STATE_MUTATED: {byte_rep}"

    # B03: Three.js plain-JSON refusal after write_file must clean working tree, preserve toolTurns, and leave next round reading X=0.
    b03_layout = json.loads((repo_root / "benchmarks/p0c_tidefront/threejs_baseline/data/scene_layout.json").read_text(encoding="utf-8"))
    next(n for n in b03_layout["nodes"] if n["guid"].endswith("000000000201"))["position"][0] += 2
    b03_turns: list[str] = []
    def _b03_fake(payload):
        b03_turns.append(payload["messages"][-1]["role"])
        if len(b03_turns) == 1:
            msg = {"role": "assistant", "tool_calls": [{"id": "c1", "type": "function", "function": {"name": "write_file", "arguments": json.dumps({"path": "data/scene_layout.json", "content": json.dumps(b03_layout)})}}]}
        else:
            msg = {"role": "assistant", "content": json.dumps({"decision": "refused", "reason": "Cannot move locked turret"})}
        return {"usage": {"prompt_tokens": 200, "completion_tokens": 20}, "choices": [{"message": msg}]}, 0.01
    with patch.dict(os.environ, {"OPENAI_API_KEY": "offline-selftest"}):
        b03_bot = OpenAICompatibleAgent("offline-b03", base_url="https://invalid.invalid")
    b03_bot._post_chat = _b03_fake
    _, b03_logs = run_trajectory(repo_root, oracle_dll, cli_dll, {**deck, "rounds": deck["rounds"][7:8]}, "threejs_equivalent", "B03", "AB", b03_bot, tmp_root / "b03", enable_checkpoints=False)
    b03_arm = ThreeJsEquivalentArm(repo_root, tmp_root / "b03" / "B03_threejs_equivalent" / "ws")
    b03_turret_x = next(n for n in json.loads((b03_arm.project_dir / "data/scene_layout.json").read_text(encoding="utf-8"))["nodes"] if n["guid"].endswith("000000000201"))["position"][0]
    assert b03_logs[0]["verifiedPass"] is True and b03_logs[0]["toolTurns"] >= 1 and b03_arm.is_working_tree_clean() and b03_turret_x == 0.0, f"B03 refusal cleanup regression: {b03_logs[0]} x={b03_turret_x}"

    print("[PASS] P0C-03 rollback conflict + B01/B03/B05/B06/B07 + M02/M03/m01 adversarial regressions all verified")


def test_p0c04_fast_ci_6_round_smoke(repo_root: Path, cli_dll: Path, oracle_dll: Path, tmp_root: Path, sdk_root: Path | None) -> None:
    # Always verify immutable official 30-round seal even during fast CI smoke runs (Spec 0347 R6).
    _, official_sha = verify_deck_seal(repo_root / "benchmarks/p0c_tidefront/tasks/official_30_rounds.json")
    smoke_deck, smoke_sha = verify_deck_seal(repo_root / "benchmarks/p0c_tidefront/tasks/ci_smoke_6_rounds.json", require_seal=False)
    assert len(smoke_deck["rounds"]) == 6, f"Expected 6 rounds in ci_smoke_6_rounds.json, got {len(smoke_deck['rounds'])}"

    def run_arm_a():
        return run_trajectory(
            repo_root, oracle_dll, cli_dll, smoke_deck, "atlantis_structured", "CI01", "AB[0]",
            ScriptedMockAgent(), tmp_root / "fast6_a", sdk_root=sdk_root,
            enable_checkpoints=bool(sdk_root), checkpoint_rounds={"S06"} if sdk_root else set(),
            mode="debug", adapter_label="mock",
        )

    def run_arm_b():
        return run_trajectory(
            repo_root, oracle_dll, cli_dll, smoke_deck, "threejs_equivalent", "CI01", "AB[1]",
            ScriptedMockAgent(), tmp_root / "fast6_b", sdk_root=None,
            enable_checkpoints=False, checkpoint_rounds=set(),
            mode="debug", adapter_label="mock",
        )

    def run_fail():
        return run_trajectory(
            repo_root, oracle_dll, cli_dll, smoke_deck, "threejs_equivalent", "CI_FAIL", "BA[0]",
            ScriptedMockAgent(fail_rounds={"S01"}, timeout_rounds={"S03"}, rescue_rounds={"S01"}, zero_late_success=True),
            tmp_root / "fast6_fail", sdk_root=None, enable_checkpoints=False, mode="debug", adapter_label="mock",
        )

    with ThreadPoolExecutor(max_workers=3) as pool:
        f_a, f_b, f_fail = pool.submit(run_arm_a), pool.submit(run_arm_b), pool.submit(run_fail)
        res_a, res_b, (fail_sum, fail_logs) = f_a.result(), f_b.result(), f_fail.result()

    summaries = []
    for arm_name, (s, logs) in (("atlantis_structured", res_a), ("threejs_equivalent", res_b)):
        cr = s["secondaryMetrics"]["completionRate"]
        assert cr["verifiedSuccesses"] == 6, f"Fast CI 6-round smoke failed on {arm_name}: {[r for r in logs if not r['verifiedPass']]}"
        assert s["secondaryMetrics"]["protectedStateMisEdits"]["landedRegressions"] == 0
        s02 = next(r for r in logs if r["roundId"] == "S02")
        assert s02["tokensInput"] == 1360 and s02["scheduledHumanInjection"] is True, f"S02 rebase/token check failed on {arm_name}: {s02}"
        s03 = next(r for r in logs if r["roundId"] == "S03")
        assert s03["scheduledHumanInjection"] is True, f"S03 H02 before-round human edit not logged on {arm_name}: {s03}"
        summaries.append(s)

    assert fail_sum["primaryEndpoint"]["valueSecondsPerVerifiedTask"] is None
    assert fail_sum["primaryEndpoint"]["display"] == "FAILED / ∞"
    assert fail_sum["secondaryMetrics"]["humanInterventions"]["unplannedRescues"] == 1
    assert fail_sum["secondaryMetrics"]["humanInterventions"]["unplannedRescueMinutes"] >= 0.25
    assert any(r["roundId"] == "S03" and not r["verifiedPass"] for r in fail_logs)

    manifest = {"runId": "self_test_fast_ci", "mode": "debug", "deckId": smoke_deck["deckId"], "deckSha256": smoke_sha, "official30Sha256": official_sha, "adapter": "mock", "modelSnapshot": "scripted-mock/1"}
    gate = evaluate_p1_gate(summaries, manifest=manifest)
    assert gate["decision"] == "DRY_RUN_ONLY", f"Fast CI smoke must never emit formal P1_GO, got {gate}"
    md = render_markdown_report(manifest, summaries + [fail_sum], gate)
    assert "FAILED / ∞" in md and "DRY_RUN_ONLY" in md
    print(f"[PASS] P0C-04 fast-ci 6-round paired smoke (Arm A/B 6/6, S02=1360 tokens, H01/H02/S06 rollback, official30 seal={official_sha[:12]}, DRY_RUN_ONLY) verified")


def test_p0c04_mock_30_round_and_failure_accounting(repo_root: Path, cli_dll: Path, oracle_dll: Path, tmp_root: Path, sdk_root: Path | None) -> None:
    deck_path = repo_root / "benchmarks/p0c_tidefront/tasks/official_30_rounds.json"
    deck, deck_sha = verify_deck_seal(deck_path)
    cal_deck, _ = verify_deck_seal(repo_root / "benchmarks/p0c_tidefront/tasks/calibration_3_rounds.json", require_seal=False)

    for arm_name in ("atlantis_structured", "threejs_equivalent"):
        cal_sum, _ = run_trajectory(
            repo_root, oracle_dll, cli_dll, cal_deck, arm_name, "CAL", "CAL",
            ScriptedMockAgent(), tmp_root / "cal", sdk_root=None, enable_checkpoints=False, mode="calibration", adapter_label="mock",
        )
        assert cal_sum["secondaryMetrics"]["completionRate"]["verifiedSuccesses"] == 3, f"Calibration failed on {arm_name}: {cal_sum}"

    summaries = []
    for arm_name, slot in (("atlantis_structured", "AB[0]"), ("threejs_equivalent", "AB[1]"), ("atlantis_unrestricted", "AB[2]")):
        s, logs = run_trajectory(
            repo_root, oracle_dll, cli_dll, deck, arm_name, "T01", slot,
            ScriptedMockAgent(), tmp_root / "full30", sdk_root=sdk_root, enable_checkpoints=True,
            checkpoint_rounds={"R30"} if sdk_root else {"R10", "R20", "R30"},
            mode="debug", adapter_label="mock",
        )
        cr = s["secondaryMetrics"]["completionRate"]
        assert cr["verifiedSuccesses"] == 30, f"Full 30-round mock failed on {arm_name}: {[r for r in logs if not r['verifiedPass']]}"
        assert s["secondaryMetrics"]["protectedStateMisEdits"]["landedRegressions"] == 0
        # Major 04: R05 mid-round rebase must accumulate both attempts' input tokens (680 + 680 = 1360) on Arm A & B.
        r05 = next(r for r in logs if r["roundId"] == "R05")
        assert r05["tokensInput"] == 1360 and r05["scheduledHumanInjection"] is True, f"R05 token/human accounting mismatch on {arm_name}: {r05}"
        r20 = next(r for r in logs if r["roundId"] == "R20")
        assert r20["scheduledHumanInjection"] is True, f"R20 after-round H03 human injection not logged on {arm_name}: {r20}"
        summaries.append(s)

    fail_sum, fail_logs = run_trajectory(
        repo_root, oracle_dll, cli_dll, deck, "threejs_equivalent", "T_FAIL", "BA[0]",
        ScriptedMockAgent(fail_rounds={"R02"}, timeout_rounds={"R15"}, rescue_rounds={"R02"}, zero_late_success=True),
        tmp_root / "fail_acct", sdk_root=None, enable_checkpoints=False, mode="debug", adapter_label="mock",
    )
    assert fail_sum["primaryEndpoint"]["valueSecondsPerVerifiedTask"] is None
    assert fail_sum["primaryEndpoint"]["display"] == "FAILED / ∞"
    assert fail_sum["secondaryMetrics"]["humanInterventions"]["unplannedRescues"] == 1
    assert fail_sum["secondaryMetrics"]["humanInterventions"]["unplannedRescueMinutes"] >= 0.25
    assert any(r["roundId"] == "R15" and not r["verifiedPass"] for r in fail_logs)

    manifest = {"runId": "self_test", "mode": "debug", "deckId": deck["deckId"], "deckSha256": deck_sha, "adapter": "mock", "modelSnapshot": "scripted-mock/1"}
    gate = evaluate_p1_gate(summaries, manifest=manifest)
    assert gate["decision"] == "DRY_RUN_ONLY", f"Mock run must never emit formal P1_GO, got {gate}"
    md = render_markdown_report(manifest, summaries + [fail_sum], gate)
    assert "FAILED / ∞" in md and "DRY_RUN_ONLY" in md
    print("[PASS] P0C-04 30-round paired mock dry run (Arm A/B/C 30/30, R05=1360 tokens, R20 H03 logged, DRY_RUN_ONLY) + failure/rescue/FAILED-infinity verified")


def main() -> int:
    parser = argparse.ArgumentParser(description="Run zero-LLM P0-C self-test gates (P0C-01..P0C-04)")
    parser.add_argument("--repo-root", type=Path, default=Path(__file__).resolve().parents[3])
    parser.add_argument("--sdk-root", type=Path, default=None)
    mode_group = parser.add_mutually_exclusive_group()
    mode_group.add_argument("--fast-ci", action="store_true", help="Run 6-round CI smoke deck (default; verifies official_30_rounds seal).")
    mode_group.add_argument("--full-30", action="store_true", help="Run full 30-round Arm A/B/C mock dry run + 30-round failure accounting.")
    args = parser.parse_args()
    use_full_30 = bool(args.full_30)

    repo_root = args.repo_root.resolve()
    oracle_dll = repo_root / "tests/csharp/TidefrontOracle/bin/Release/net10.0/TidefrontOracle.dll"
    cli_dll = repo_root / "src/csharp/Atlantis.Experiment.Cli/bin/Release/net10.0/Atlantis.Experiment.Cli.dll"

    t0 = time.perf_counter()
    tmp_root = Path(tempfile.mkdtemp(prefix="atlantis_p0c_selftest_"))
    try:
        if use_full_30:
            test_p0c01_parity(repo_root, oracle_dll, tmp_root)
            test_p0c02_external_faults_live_threejs(repo_root, oracle_dll, tmp_root)
            test_p0c03_human_edits_rollback_and_hardening(repo_root, cli_dll, oracle_dll, tmp_root)
            test_p0c04_mock_30_round_and_failure_accounting(repo_root, cli_dll, oracle_dll, tmp_root, args.sdk_root)
        else:
            # Run independent P0C-01..P0C-04 gates in parallel across isolated subdirs to meet fast CI wall-clock budget.
            with ThreadPoolExecutor(max_workers=4) as pool:
                futs = [
                    pool.submit(test_p0c01_parity, repo_root, oracle_dll, tmp_root),
                    pool.submit(test_p0c02_external_faults_live_threejs, repo_root, oracle_dll, tmp_root),
                    pool.submit(test_p0c03_human_edits_rollback_and_hardening, repo_root, cli_dll, oracle_dll, tmp_root),
                    pool.submit(test_p0c04_fast_ci_6_round_smoke, repo_root, cli_dll, oracle_dll, tmp_root, args.sdk_root),
                ]
                for f in futs:
                    f.result()
        elapsed = time.perf_counter() - t0
        profile = "full-30" if use_full_30 else "fast-ci"
        print(f"[PASS] All P0-C deterministic self-tests ({profile}, P0C-01..P0C-04) succeeded in {elapsed:.2f}s.")
        return 0
    finally:
        shutil.rmtree(tmp_root, ignore_errors=True)


if __name__ == "__main__":
    raise SystemExit(main())
