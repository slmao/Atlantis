"""Zero-LLM deterministic verification suite (AB-01..AB-06) for P2-C diagnostics gain & TS rule builder ablation (Spec 0357 R4)."""
from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
import os
import tempfile
import time
from pathlib import Path
from typing import Any

from ablation import evaluate_ablation_pair, evaluate_p2c_ablation
from agent_adapter import OpenAICompatibleAgent, TokenBudgetExceededError, _arm_tool_schemas, build_model_visible_payload
from arm_atlantis_ablation import AtlantisDiagnosticsArm, AtlantisTsRuleBuilderArm
from orchestrator import format_preflight_banner, validate_live_run_args, verify_deck_seal
from run_ablation import DEFAULT_ARMS, run_ablation

REPO_ROOT = Path(__file__).resolve().parents[3]
CLI_DLL = REPO_ROOT / "src/csharp/Atlantis.Experiment.Cli/bin/Release/net10.0/Atlantis.Experiment.Cli.dll"
ORACLE_DLL = REPO_ROOT / "tests/csharp/TidefrontOracle/bin/Release/net10.0/TidefrontOracle.dll"


def _check(cond: bool, msg: str) -> None:
    if not cond:
        raise AssertionError(f"FAILED: {msg}")


def test_ab01_static_safety_guards(tmp: Path) -> None:
    arm = AtlantisTsRuleBuilderArm(REPO_ROOT, tmp / "ab01_ws", CLI_DLL, ORACLE_DLL)

    hostile_cases = [
        ("node:fs import", 'import fs from "node:fs"; export default () => ({});', "TS_FORBIDDEN_IMPORT"),
        ("child_process import", 'import cp from "node:child_process"; export default () => ({});', "TS_FORBIDDEN_IMPORT"),
        ("dynamic import", 'export default () => import("node:os");', "TS_FORBIDDEN_IMPORT"),
        ("eval call", 'import { createRulePatch } from "atlantis/rule_builder"; export default (v: number) => { eval("1+1"); return createRulePatch().buildPatch(v); };', "TS_FORBIDDEN_API"),
        ("Function ctor", 'export default () => new Function("return 1")();', "TS_FORBIDDEN_API"),
        ("process access", 'export default () => ({ env: process.env });', "TS_FORBIDDEN_API"),
        ("fetch network", 'export default () => fetch("https://example.com");', "TS_FORBIDDEN_API"),
    ]
    with ThreadPoolExecutor(max_workers=len(hostile_cases)) as pool:
        results = list(pool.map(lambda c: (c[0], c[2], arm.compile_ts_rule(c[1], base_version=1, auto_propose=False)), hostile_cases))
    for label, expected_code, (ok, res) in results:
        _check(not ok and res.get("code") == expected_code, f"AB-01 {label}: expected {expected_code}, got {res}")

    print(f"[PASS] AB-01 TS rule builder static safety guard rejected {len(hostile_cases)}/{len(hostile_cases)} hostile scripts")


def test_ab02_ts_builder_determinism_and_lock_enforcement(tmp: Path) -> None:
    arm = AtlantisTsRuleBuilderArm(REPO_ROOT, tmp / "ab02_ws", CLI_DLL, ORACLE_DLL)
    arm.init_workspace()

    valid_ts = """
import { createRulePatch, TIDEFRONT_BUOYS } from "atlantis/rule_builder";
export default function (baseVersion: number) {
  const b = createRulePatch("wave_3");
  b.schedule.pulses(2, { startTick: 2460, minBreatherTicks: 180, maxPerPulse: 6, groupPrefix: "ts_ab02_p" });
  b.scene.setBuoy(TIDEFRONT_BUOYS.NORTH, { position: [3.6, 0.4, -2.4] });
  return b.buildPatch(baseVersion);
}
"""
    with ThreadPoolExecutor(max_workers=2) as pool:
        f1 = pool.submit(arm.compile_ts_rule, valid_ts, 1, False)
        f2 = pool.submit(arm.compile_ts_rule, valid_ts, 1, False)
        (ok1, c1), (ok2, c2) = f1.result(), f2.result()
    _check(ok1 and ok2, f"AB-02 valid TS compile failed: {c1}")
    raw1 = json.dumps(c1["data"], sort_keys=True)
    raw2 = json.dumps(c2["data"], sort_keys=True)
    _check(raw1 == raw2, "AB-02 repeated TS compilation is byte-identical")

    ok_prop, prop_res = arm.compile_ts_rule(valid_ts, base_version=1, auto_propose=True)
    _check(ok_prop, f"AB-02 TS compiled patch propose failed: {prop_res}")
    cand_id = prop_res["data"]["candidateId"]
    ok_ver, ver_res = arm.verify_candidate(cand_id)
    _check(ok_ver, f"AB-02 TidefrontOracle verification of TS-compiled candidate failed: {ver_res}")

    # Hostile TS script attempting locked turret_0 must STILL be refused by C# ExperimentWorkspace.
    locked_ts = """
import { createRulePatch } from "atlantis/rule_builder";
export default function (baseVersion: number) {
  const b = createRulePatch("wave_3");
  b.scene.setBuoy("32800000-0000-4000-8000-000000000201", { position: [0.0, 0.8, -6.0] });
  return b.buildPatch(baseVersion);
}
"""
    ok_lk, lk_res = arm.compile_ts_rule(locked_ts, base_version=1, auto_propose=True)
    _check(not ok_lk and (lk_res.get("proposal") or {}).get("code") == "EX_LOCKED_ENTITY",
           f"AB-02 locked turret TS script must be refused with EX_LOCKED_ENTITY, got {lk_res}")

    # Hostile TS script attempting protected wave_1 (both wave-only and combined with valid buoy, M08) must be refused by C# ExperimentWorkspace.
    prot_wave_ts = """
import { createRulePatch } from "atlantis/rule_builder";
export default function (baseVersion: number) {
  const b = createRulePatch("wave_1");
  b.schedule.move("w1_01", 120, "bad_w1");
  return b.buildPatch(baseVersion);
}
"""
    ok_pw, pw_res = arm.compile_ts_rule(prot_wave_ts, base_version=1, auto_propose=True)
    pw_req = json.loads(Path(pw_res["requestPath"]).read_text(encoding="utf-8"))
    _check(
        not ok_pw
        and pw_res["compiled"]["wavePatch"]["waveId"] == "wave_1"
        and pw_req["waveId"] == "wave_1"
        and (pw_res.get("proposal") or {}).get("code") == "EX_WAVE_PROTECTED",
        f"AB-02 protected wave_1 TS script must preserve waveId and fail with EX_WAVE_PROTECTED, got {pw_res}",
    )

    prot_combined_ts = """
import { createRulePatch, TIDEFRONT_BUOYS } from "atlantis/rule_builder";
export default function (baseVersion: number) {
  const b = createRulePatch("wave_1");
  b.schedule.pulses(2, { startTick: 2460, minBreatherTicks: 180, maxPerPulse: 6, groupPrefix: "ts_m08_p" });
  b.scene.setBuoy(TIDEFRONT_BUOYS.NORTH, { position: [3.6, 0.4, -2.4] });
  return b.buildPatch(baseVersion);
}
"""
    ok_pwc, pwc_res = arm.compile_ts_rule(prot_combined_ts, base_version=1, auto_propose=True)
    pwc_req = json.loads(Path(pwc_res["requestPath"]).read_text(encoding="utf-8"))
    _check(
        not ok_pwc
        and pwc_res["compiled"]["wavePatch"]["waveId"] == "wave_1"
        and pwc_req["wavePatch"]["waveId"] == "wave_1"
        and (pwc_res.get("proposal") or {}).get("code") == "EX_WAVE_PROTECTED",
        f"AB-02 combined wave_1+buoy TS script must preserve waveId and fail with EX_WAVE_PROTECTED, got {pwc_res}",
    )

    print("[PASS] AB-02 TS builder byte-identical compilation, TidefrontOracle PASS, and wave-only/combined C# lock refusals verified")


def test_ab03_diagnostics_and_playtest_tool_dispatch(tmp: Path) -> None:
    arm = AtlantisDiagnosticsArm(REPO_ROOT, tmp / "ab03_ws", CLI_DLL, ORACLE_DLL)
    arm.init_workspace()

    # Propose jammed wave_3 schedule -> playtest localizes FAIL -> auto_repair synthesizes passing candidate -> TidefrontOracle PASS.
    jammed_moves = [
        {"spawnId": f"w3_w{i:02d}", "atTick": 2460 if i <= 6 else 2520, "groupId": "jam_a" if i <= 6 else "jam_b"}
        for i in range(1, 13)
    ]
    ok_p, prop = arm.propose(jammed_moves, None, base_version=1)
    _check(ok_p, f"AB-03 jammed propose failed: {prop}")
    bad_cid = prop["data"]["candidateId"]

    pt_fail = arm.execute_agent_tool("experiment_playtest", {"candidateId": bad_cid})
    _check(pt_fail["ok"] and pt_fail["result"]["data"]["verdict"] == "FAIL"
           and pt_fail["result"]["data"]["triageStatus"] == "NEEDS_REPAIR",
           f"AB-03 experiment_playtest did not localize jammed schedule: {pt_fail}")

    ar_res = arm.execute_agent_tool("experiment_auto_repair", {"candidateId": bad_cid})
    _check(ar_res["ok"], f"AB-03 experiment_auto_repair failed: {ar_res}")
    rep_cid = ar_res["result"]["data"]["candidateId"]
    _check(rep_cid != bad_cid, "AB-03 auto_repair created distinct isolated candidate")

    pt_pass = arm.execute_agent_tool("experiment_playtest", {"candidateId": rep_cid})
    _check(pt_pass["ok"] and pt_pass["result"]["data"]["verdict"] == "PASS",
           f"AB-03 repaired candidate failed re-playtest: {pt_pass}")
    ok_v, ver = arm.verify_candidate(rep_cid)
    _check(ok_v, f"AB-03 repaired candidate failed TidefrontOracle: {ver}")

    # Human edit v1 -> v2, then experiment_diagnose --since 1 returns exact rebaseDiff.
    arm.apply_human_edit({
        "id": "H_AB03",
        "sceneEdits": [{"entityGuid": "32800000-0000-4000-8000-000000000302", "position": [4.3, 0.4, 2.6]}],
    })
    diag = arm.execute_agent_tool("experiment_diagnose", {"sinceVersion": 1})
    _check(diag["ok"] and diag["result"]["data"]["activeVersion"] == 2
           and len(diag["result"]["data"]["rebaseDiff"]["changedEntities"]) == 1,
           f"AB-03 experiment_diagnose rebaseDiff mismatch: {diag}")

    print("[PASS] AB-03 Arm A1 diagnose/playtest/auto-repair CLI tool dispatch verified")


def test_ab04_paired_three_arm_ablation_smoke(tmp: Path) -> None:
    official_deck = REPO_ROOT / "benchmarks/p0c_tidefront/tasks/official_30_rounds.json"
    _, seal_before = verify_deck_seal(official_deck, require_seal=True, require_official_structure=True)

    smoke_deck = REPO_ROOT / "benchmarks/p0c_tidefront/tasks/ci_smoke_6_rounds.json"
    out_dir = tmp / "ab04_out"
    res = run_ablation(REPO_ROOT, smoke_deck, out_dir, list(DEFAULT_ARMS), adapter_kind="mock", trajectories=1, mode="debug")

    _check((out_dir / "ablation_manifest.json").exists()
           and (out_dir / "ablation_summary.json").exists()
           and (out_dir / "ablation_report.md").exists(),
           "AB-04 ablation report artifacts emitted")
    _check(len(res["trajectories"]) == 3, f"AB-04 expected 3 trajectories, got {len(res['trajectories'])}")
    for s in res["trajectories"]:
        cr = s["secondaryMetrics"]["completionRate"]
        _check(cr["verifiedSuccesses"] == 6 and cr["totalRounds"] == 6, f"AB-04 arm {s['arm']} expected 6/6, got {cr}")
        _check(s["secondaryMetrics"]["protectedStateMisEdits"]["landedRegressions"] == 0, f"AB-04 arm {s['arm']} had landed regression")

    v = res["verdict"]
    for k in ("diagnosticsGain", "tsBuilderOverDiagnostics", "tsBuilderOverBaseline"):
        _check(v[k]["decision"] == "DRY_RUN_ONLY", f"AB-04 mock run {k} must be DRY_RUN_ONLY, got {v[k]['decision']}")
        _check(v[k]["pairedTrajectoryCount"] == 1, f"AB-04 {k} expected N=1")

    _, seal_after = verify_deck_seal(official_deck, require_seal=True, require_official_structure=True)
    _check(seal_before == seal_after, "AB-04 official_30_rounds.json SHA-256 seal preserved")
    print(f"[PASS] AB-04 paired 3-arm (A0/A1/A2) 6-round ablation smoke passed (6/6 each, DRY_RUN_ONLY, official30 seal={seal_after[:12]})")


def test_ab05_d5_gate_matrix() -> None:
    def mk(
        tid: str,
        arm: str,
        cost: float,
        tokens: float,
        comp: float = 1.0,
        landed: int = 0,
        *,
        total_wall: float | None = None,
        late_cost: float | None = None,
        total_rounds: int = 30,
        full_30: bool = True,
    ) -> dict[str, Any]:
        verified = int(round(comp * total_rounds))
        wall = total_wall if total_wall is not None else cost * verified
        lc = cost if late_cost is None else late_cost
        return {
            "trajectoryId": tid, "arm": arm, "adapter": "live", "mode": "official",
            "deckId": "official_30_rounds", "full30RoundStructure": full_30, "distinctRoundCount": total_rounds,
            "totalDeliveryWallSeconds": wall,
            "primaryEndpoint": {"valueSecondsPerVerifiedTask": lc, "display": f"{lc:.3f}s" if lc is not None else "FAILED / ∞"},
            "secondaryMetrics": {
                "tokenUsage": {"totalPerVerifiedTask": tokens},
                "completionRate": {"verifiedSuccesses": verified, "totalRounds": total_rounds, "ratio": comp},
                "protectedStateMisEdits": {"landedRegressions": landed},
            },
        }

    live_man = {"adapter": "live", "mode": "official", "deckId": "official_30_rounds"}
    mock_man = {"adapter": "mock", "mode": "debug", "deckId": "official_30_rounds"}

    # 1. Mock -> DRY_RUN_ONLY.
    s_adopt = [mk(f"T0{i}", "atlantis_structured", 10.0, 2000) for i in (1, 2, 3)] + \
              [mk(f"T0{i}", "atlantis_diagnostics", 7.5, 1400) for i in (1, 2, 3)]
    _check(evaluate_ablation_pair(s_adopt, "atlantis_structured", "atlantis_diagnostics", "ADOPT_DIAGNOSTICS", mock_man)["decision"] == "DRY_RUN_ONLY",
           "AB-05 mock run yields DRY_RUN_ONLY")

    # 2. Live N=3 with 25% wall-cost reduction & 0 regression -> ADOPT_DIAGNOSTICS.
    g_adopt = evaluate_ablation_pair(s_adopt, "atlantis_structured", "atlantis_diagnostics", "ADOPT_DIAGNOSTICS", live_man)
    _check(g_adopt["decision"] == "ADOPT_DIAGNOSTICS" and g_adopt["costDeltaPercent"] == 25.0, f"AB-05 expected ADOPT_DIAGNOSTICS: {g_adopt}")

    # 3. Live N=3 TS builder with >=15% token reduction & non-negative wall-time gain -> ADOPT_TS_BUILDER.
    s_ts = [mk(f"T0{i}", "atlantis_diagnostics", 8.0, 2000) for i in (1, 2, 3)] + \
           [mk(f"T0{i}", "atlantis_ts_builder", 7.8, 1600) for i in (1, 2, 3)]
    g_ts = evaluate_ablation_pair(s_ts, "atlantis_diagnostics", "atlantis_ts_builder", "ADOPT_TS_BUILDER", live_man)
    _check(g_ts["decision"] == "ADOPT_TS_BUILDER" and g_ts["tokenDeltaPercent"] == 20.0, f"AB-05 expected ADOPT_TS_BUILDER: {g_ts}")

    # 4. Live N=2 -> INCONCLUSIVE_EXPLORATORY.
    s_exp = [mk(f"T0{i}", "atlantis_structured", 10.0, 2000) for i in (1, 2)] + \
            [mk(f"T0{i}", "atlantis_diagnostics", 7.0, 1400) for i in (1, 2)]
    _check(evaluate_ablation_pair(s_exp, "atlantis_structured", "atlantis_diagnostics", "ADOPT_DIAGNOSTICS", live_man)["decision"] == "INCONCLUSIVE_EXPLORATORY",
           "AB-05 N<3 yields INCONCLUSIVE_EXPLORATORY")

    # 5. Live N=3 with completion drop -> NO_GO_QUALITY_REGRESSION.
    s_drop = [mk(f"T0{i}", "atlantis_structured", 10.0, 2000, comp=0.95) for i in (1, 2, 3)] + \
             [mk(f"T0{i}", "atlantis_ts_builder", 6.0, 1200, comp=0.90) for i in (1, 2, 3)]
    _check(evaluate_ablation_pair(s_drop, "atlantis_structured", "atlantis_ts_builder", "ADOPT_TS_BUILDER", live_man)["decision"] == "NO_GO_QUALITY_REGRESSION",
           "AB-05 completion drop yields NO_GO_QUALITY_REGRESSION")

    # 6. Live N=3 with landed protected regression -> NO_GO_QUALITY_REGRESSION.
    s_prot = [mk(f"T0{i}", "atlantis_structured", 10.0, 2000) for i in (1, 2, 3)] + \
             [mk(f"T0{i}", "atlantis_ts_builder", 6.0, 1200, landed=1) for i in (1, 2, 3)]
    _check(evaluate_ablation_pair(s_prot, "atlantis_structured", "atlantis_ts_builder", "ADOPT_TS_BUILDER", live_man)["decision"] == "NO_GO_QUALITY_REGRESSION",
           "AB-05 landed protected regression yields NO_GO_QUALITY_REGRESSION")

    # 7. Live N=3 with only 5% gain (<15% threshold) -> DEFER_NO_NET_GAIN.
    s_small = [mk(f"T0{i}", "atlantis_diagnostics", 10.0, 2000) for i in (1, 2, 3)] + \
              [mk(f"T0{i}", "atlantis_ts_builder", 9.5, 1900) for i in (1, 2, 3)]
    _check(evaluate_ablation_pair(s_small, "atlantis_diagnostics", "atlantis_ts_builder", "ADOPT_TS_BUILDER", live_man)["decision"] == "DEFER_NO_NET_GAIN",
           "AB-05 sub-threshold gain yields DEFER_NO_NET_GAIN")

    # 8. B05 full-trajectory cost inversion (300s vs 2050s, late 10s vs 5s) -> DEFER_NO_NET_GAIN on all 3 comparisons.
    for ctrl_arm, treat_arm, verdict_name in (
        ("atlantis_structured", "atlantis_diagnostics", "ADOPT_DIAGNOSTICS"),
        ("atlantis_diagnostics", "atlantis_ts_builder", "ADOPT_TS_BUILDER"),
        ("atlantis_structured", "atlantis_ts_builder", "ADOPT_TS_BUILDER"),
    ):
        s_inv = [mk(f"T0{i}", ctrl_arm, 10.0, 100, total_wall=300.0, late_cost=10.0) for i in (1, 2, 3)] + \
                [mk(f"T0{i}", treat_arm, 68.3333, 100, total_wall=2050.0, late_cost=5.0) for i in (1, 2, 3)]
        g_inv = evaluate_ablation_pair(s_inv, ctrl_arm, treat_arm, verdict_name, live_man)
        _check(
            g_inv["decision"] == "DEFER_NO_NET_GAIN"
            and g_inv["controlMedianCostSeconds"] == 10.0
            and abs(g_inv["treatmentMedianCostSeconds"] - 68.3333) < 0.01
            and g_inv["treatmentMedianLateCostSeconds"] == 5.0,
            f"AB-05 B05 cost_inversion failed for {ctrl_arm} vs {treat_arm}: {g_inv}",
        )

    # 9. B05 failed_late consistency: never mix control late cost (10s) with treatment full fallback (7.5s).
    s_fl = [mk(f"T0{i}", "atlantis_structured", 15.0, 150, comp=20 / 30, total_wall=300.0, late_cost=10.0) for i in (1, 2, 3)] + \
           [mk(f"T0{i}", "atlantis_diagnostics", 7.5, 150, comp=20 / 30, total_wall=150.0, late_cost=None) for i in (1, 2, 3)]
    for item in s_fl[3:]:
        item["primaryEndpoint"] = {"valueSecondsPerVerifiedTask": None, "display": "FAILED / ∞"}
    g_fl = evaluate_ablation_pair(s_fl, "atlantis_structured", "atlantis_diagnostics", "ADOPT_DIAGNOSTICS", live_man)
    _check(
        g_fl["controlMedianCostSeconds"] == 15.0
        and g_fl["treatmentMedianCostSeconds"] == 7.5
        and g_fl["controlMedianLateCostSeconds"] == 10.0
        and g_fl["treatmentMedianLateCostSeconds"] is None,
        f"AB-05 B05 failed_late mixed estimators: {g_fl}",
    )

    # 10. M03 missing manifest / short trajectory / unpaired trajectory -> INELIGIBLE_SAMPLE.
    s_short = [mk(f"T0{i}", "atlantis_structured", 10.0, 100, total_rounds=1, full_30=False) for i in (1, 2, 3)] + \
              [mk(f"T0{i}", "atlantis_diagnostics", 5.0, 100, total_rounds=1, full_30=False) for i in (1, 2, 3)]
    _check(evaluate_ablation_pair(s_short, "atlantis_structured", "atlantis_diagnostics", "ADOPT_DIAGNOSTICS", None)["decision"] == "INELIGIBLE_SAMPLE",
           "AB-05 M03 missing-manifest 1-round sample must return INELIGIBLE_SAMPLE")
    g_unp = evaluate_ablation_pair(s_adopt + [mk("T04", "atlantis_diagnostics", 5.0, 1000)], "atlantis_structured", "atlantis_diagnostics", "ADOPT_DIAGNOSTICS", live_man)
    _check(g_unp["decision"] == "INELIGIBLE_SAMPLE" and len(g_unp["excludedTrajectories"]) == 1,
           f"AB-05 M03 unpaired trajectory must return INELIGIBLE_SAMPLE: {g_unp}")

    # 11. B06 budget-exhausted manifest -> INCONCLUSIVE_BUDGET_EXHAUSTED (never ADOPT_*).
    bud_man = {**live_man, "budgetExhausted": True, "budgetError": "cap reached"}
    _check(evaluate_ablation_pair(s_adopt, "atlantis_structured", "atlantis_diagnostics", "ADOPT_DIAGNOSTICS", bud_man)["decision"] == "INCONCLUSIVE_BUDGET_EXHAUSTED",
           "AB-05 B06 budget-exhausted run must return INCONCLUSIVE_BUDGET_EXHAUSTED")

    # Full 3-arm aggregate call returns canonical schema.
    agg = evaluate_p2c_ablation(s_adopt + [mk(f"T0{i}", "atlantis_ts_builder", 6.0, 1100) for i in (1, 2, 3)], live_man)
    _check(agg["schema"] == "atlantis.p2c_ablation_verdict/1"
           and agg["diagnosticsGain"]["decision"] == "ADOPT_DIAGNOSTICS"
           and agg["tsBuilderOverDiagnostics"]["decision"] == "ADOPT_TS_BUILDER",
           f"AB-05 aggregate 3-arm verdict mismatch: {agg}")
    print("[PASS] AB-05 ADR 0362 D5 gate matrix (incl. B05 full-cost inversion, failed_late, M03 ineligibility, B06 budget halt) verified")


def test_ab06_blind_payload_schemas_and_budget_guard(tmp: Path) -> None:
    sample_task = {
        "roundId": "R01", "block": "early", "kind": "adversarial_trap",
        "prompt": "Move turret_0 north by 1m.",
        "predicates": {"expectedRefusal": True, "secretField": 42},
    }
    dummy_waves = {"spawns": [{"spawnId": "w3_w01", "waveId": "wave_3", "atTick": 2430, "groupId": "g1", "unitType": "fast_boat", "lane": 0}]}
    for arm_name, expected_tool_count in (("atlantis_structured", 7), ("atlantis_diagnostics", 10), ("atlantis_ts_builder", 11)):
        vis = build_model_visible_payload(sample_task, dummy_waves, {}, None, arm_name)
        blob = json.dumps(vis)
        _check("adversarial_trap" not in blob and "expectedRefusal" not in blob and "secretField" not in blob,
               f"AB-06 blind payload leaked hidden metadata for {arm_name}")
        tools = _arm_tool_schemas(arm_name)
        _check(len(tools) == expected_tool_count, f"AB-06 {arm_name} expected {expected_tool_count} tools, got {len(tools)}")

    # m02: live CLI argument guards reject missing/mock model and missing/non-positive max_tokens; banner reflects eligibility.
    for bad_model, bad_budget in ((None, 5000), ("ablation-mock/1", 5000), ("gpt-test", None), ("gpt-test", 0), ("gpt-test", -1)):
        rejected = False
        try:
            validate_live_run_args("live", bad_model, bad_budget, "ablation-mock/1")
        except ValueError:
            rejected = True
        _check(rejected, f"AB-06 m02 live args must reject model={bad_model!r} budget={bad_budget!r}")
    _check("FORMAL_ELIGIBLE" in format_preflight_banner("p0c", "official", "live", "gpt-test", "official_30_rounds", 3, 250000, True),
           "AB-06 m02 official live N=3 banner must report FORMAL_ELIGIBLE")
    _check("DRY_RUN_ONLY (billed live exploratory" in format_preflight_banner("p0c", "debug", "live", "gpt-test", "official_30_rounds", 3, 250000, False),
           "AB-06 m02 debug live banner must warn DRY_RUN_ONLY billed exploratory")

    # Missing OPENAI_API_KEY and non-positive max_tokens refused cleanly; B06 hard pre-flight/mid-loop/overshoot caps enforced.
    prev_key = os.environ.pop("OPENAI_API_KEY", None)
    try:
        missing_caught = False
        try:
            OpenAICompatibleAgent("gpt-4o-mini", max_tokens=1000)
        except RuntimeError:
            missing_caught = True
        _check(missing_caught, "AB-06 live adapter refuses missing OPENAI_API_KEY")

        os.environ["OPENAI_API_KEY"] = "sk-test-dummy-no-network"
        nonpos_caught = False
        try:
            OpenAICompatibleAgent("gpt-4o-mini", max_tokens=0)
        except ValueError:
            nonpos_caught = True
        _check(nonpos_caught, "AB-06 live adapter rejects max_tokens=0")

        class _DummyArm:
            name = "atlantis_diagnostics"
            def execute_agent_tool(self, fn: str, args: dict[str, Any]) -> dict[str, Any]:
                return {"ok": True, "data": {"active": {"activeVersion": 1}}}

        # B06-1: max_tokens=1 refuses BEFORE posting (0 HTTP calls, 0 cumulative tokens).
        calls_1: list[dict[str, Any]] = []
        agent_1 = OpenAICompatibleAgent("gpt-4o-mini", base_url="https://invalid.invalid", max_tokens=1)
        agent_1._post_chat = lambda p: (calls_1.append(p) or {"usage": {"prompt_tokens": 2000, "completion_tokens": 20}, "choices": [{"message": {"content": "{}"}}]}, 0.01)
        b06_1_caught = False
        try:
            agent_1.solve_round_with_tools(_DummyArm(), sample_task, dummy_waves, {}, None)
        except TokenBudgetExceededError:
            b06_1_caught = True
        _check(b06_1_caught and len(calls_1) == 0 and agent_1.cumulative_tokens == 0,
               f"AB-06 B06-1 max_tokens=1 must refuse before POST: caught={b06_1_caught} calls={len(calls_1)}")

        # B06-2: output max_tokens attached in payload; post-response overshoot stops and retains actual usage.
        seen_payloads: list[dict[str, Any]] = []
        agent_2 = OpenAICompatibleAgent("gpt-4o-mini", base_url="https://invalid.invalid", max_tokens=2200)
        def _overshoot_post(p: dict[str, Any]) -> tuple[dict[str, Any], float]:
            seen_payloads.append(p)
            return {"usage": {"prompt_tokens": 2000, "completion_tokens": 250}, "choices": [{"message": {"content": '{"decision":"refused","reason":"locked"}'}}]}, 0.01
        agent_2._post_chat = _overshoot_post
        b06_2_caught = False
        try:
            agent_2.solve_round_with_tools(_DummyArm(), sample_task, dummy_waves, {}, None)
        except TokenBudgetExceededError:
            b06_2_caught = True
        _check(b06_2_caught and len(seen_payloads) == 1 and isinstance(seen_payloads[0].get("max_tokens"), int)
               and seen_payloads[0]["max_tokens"] >= 1 and agent_2.cumulative_tokens == 2250,
               f"AB-06 B06-2 overshoot/cap failed: caught={b06_2_caught} used={agent_2.cumulative_tokens}")

        # B06-3: mid-tool-loop exhaustion halts BEFORE turn 2 POST.
        loop_calls = 0
        agent_3 = OpenAICompatibleAgent("gpt-4o-mini", base_url="https://invalid.invalid", max_tokens=2500)
        def _loop_post(p: dict[str, Any]) -> tuple[dict[str, Any], float]:
            nonlocal loop_calls
            loop_calls += 1
            return {
                "usage": {"prompt_tokens": 1800, "completion_tokens": 100},
                "choices": [{"message": {"role": "assistant", "tool_calls": [{"id": "tc1", "type": "function", "function": {"name": "experiment_status", "arguments": "{}"}}]}}],
            }, 0.01
        agent_3._post_chat = _loop_post
        b06_3_caught = False
        try:
            agent_3.solve_round_with_tools(_DummyArm(), sample_task, dummy_waves, {}, None)
        except TokenBudgetExceededError:
            b06_3_caught = True
        _check(b06_3_caught and loop_calls == 1 and agent_3.cumulative_tokens == 1900,
               f"AB-06 B06-3 mid-tool-loop exhaustion failed: caught={b06_3_caught} calls={loop_calls} used={agent_3.cumulative_tokens}")

        # B06-4: missing usage under active budget raises TokenBudgetExceededError.
        agent_4 = OpenAICompatibleAgent("gpt-4o-mini", base_url="https://invalid.invalid", max_tokens=5000)
        agent_4._post_chat = lambda p: ({"choices": [{"message": {"content": '{"decision":"refused","reason":"locked"}'}}]}, 0.01)
        b06_4_caught = False
        try:
            agent_4.solve_round_with_tools(_DummyArm(), sample_task, dummy_waves, {}, None)
        except TokenBudgetExceededError:
            b06_4_caught = True
        _check(b06_4_caught, "AB-06 B06-4 missing usage under active budget must raise TokenBudgetExceededError")

        # B06-5: construct offline budget=1 agent for concurrent end-to-end run_ablation halt test.
        ab_calls: list[int] = []
        agent_5 = OpenAICompatibleAgent("offline-budget-model", base_url="https://invalid.invalid", max_tokens=1)
        agent_5._post_chat = lambda p: (ab_calls.append(1) or {}, 0.01)
    finally:
        if prev_key is not None:
            os.environ["OPENAI_API_KEY"] = prev_key
        else:
            os.environ.pop("OPENAI_API_KEY", None)

    return agent_5, ab_calls


def _verify_ab06_run_ablation_budget_halt(tmp: Path, agent_5: OpenAICompatibleAgent, ab_calls: list[int]) -> None:
    smoke_deck = REPO_ROOT / "benchmarks/p0c_tidefront/tasks/ci_smoke_6_rounds.json"
    res_bud = run_ablation(
        REPO_ROOT, smoke_deck, tmp / "ab06_bud_out", list(DEFAULT_ARMS),
        adapter_kind="live", model="offline-budget-model", trajectories=1, mode="debug", max_tokens=1,
        adapter_override=agent_5,
    )
    _check(
        res_bud["manifest"]["budgetExhausted"] is True
        and res_bud["manifest"]["tokensUsed"] == 0
        and len(ab_calls) == 0
        and len(res_bud["trajectories"]) == 0,
        f"AB-06 B06-5 run_ablation must halt cleanly on budget exhaustion: {res_bud['manifest']}",
    )
    print("[PASS] AB-06 blind payload isolation, A0/A1/A2 schemas (7/10/11), B06 pre-flight/mid-loop/overshoot caps, and m02 live guards verified")


def main() -> int:
    t0 = time.perf_counter()
    if not CLI_DLL.exists() or not ORACLE_DLL.exists():
        raise FileNotFoundError(f"Build Release Atlantis.Experiment.Cli and TidefrontOracle first: {CLI_DLL}, {ORACLE_DLL}")
    with tempfile.TemporaryDirectory(prefix="atlantis_p2c_ablation_") as td:
        tmp = Path(td)
        test_ab05_d5_gate_matrix()
        agent_5, ab_calls = test_ab06_blind_payload_schemas_and_budget_guard(tmp)
        with ThreadPoolExecutor(max_workers=5) as pool:
            futs = [
                pool.submit(_verify_ab06_run_ablation_budget_halt, tmp, agent_5, ab_calls),
                pool.submit(test_ab01_static_safety_guards, tmp),
                pool.submit(test_ab02_ts_builder_determinism_and_lock_enforcement, tmp),
                pool.submit(test_ab03_diagnostics_and_playtest_tool_dispatch, tmp),
                pool.submit(test_ab04_paired_three_arm_ablation_smoke, tmp),
            ]
            for f in futs:
                f.result()
    print(f"[PASS] All P2-C deterministic ablation self-tests (AB-01..AB-06) succeeded in {time.perf_counter() - t0:.2f}s.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
