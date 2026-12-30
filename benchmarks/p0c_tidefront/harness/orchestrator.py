"""Pre-registered P0-C 30-round continuous paired benchmark orchestrator (Blocker 01, 06, 07 / Major 01, 04, 05)."""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import subprocess
import time
import uuid
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from agent_adapter import AgentProposal, OpenAICompatibleAgent, ScriptedMockAgent, TokenBudgetExceededError
from arm_atlantis import AtlantisStructuredArm
from arm_atlantis_ablation import AtlantisDiagnosticsArm, AtlantisTsRuleBuilderArm
from arm_atlantis_unrestricted import AtlantisUnrestrictedArm
from arm_threejs import ThreeJsEquivalentArm
from checkpoints import run_atlantis_checkpoint, run_threejs_checkpoint
from metrics import evaluate_p1_gate, render_markdown_report, summarize_trajectory

CHECKPOINT_ROUNDS = {"R10", "R20", "R30"}


def verify_deck_seal(
    deck_path: Path,
    require_seal: bool | None = None,
    require_official_structure: bool = False,
) -> tuple[dict[str, Any], str]:
    raw = deck_path.read_bytes().replace(b"\r\n", b"\n")
    actual = hashlib.sha256(raw).hexdigest()
    deck = json.loads(raw.decode("utf-8"))
    is_official = deck.get("deckId") == "official_30_rounds" or require_official_structure
    must_seal = is_official if require_seal is None else require_seal

    seal_path = Path(str(deck_path) + ".sha256")
    if must_seal and not seal_path.exists():
        raise RuntimeError(f"Missing required .sha256 seal for deck '{deck_path.name}'.")
    if seal_path.exists():
        expected = seal_path.read_text(encoding="utf-8").strip().split()[0]
        if actual != expected:
            raise RuntimeError(f"Task deck SHA-256 mismatch: expected {expected}, actual {actual}")

    if is_official:
        rounds = deck.get("rounds") or []
        if len(rounds) != 30:
            raise RuntimeError(f"Official deck must contain 30 rounds, found {len(rounds)}.")
        expected_ids = [f"R{i:02d}" for i in range(1, 31)]
        actual_ids = [r.get("roundId") for r in rounds]
        if actual_ids != expected_ids:
            raise RuntimeError(f"Official deck roundIds must be exact unique ordered R01..R30 (distinct={len(set(actual_ids))}).")
        for idx, r in enumerate(rounds):
            expected_block = "early" if idx < 10 else ("mid" if idx < 20 else "late")
            if r.get("block") != expected_block:
                raise RuntimeError(f"Official deck round {r.get('roundId')} has block='{r.get('block')}', expected '{expected_block}'.")
            if r.get("kind") == "selective_rollback":
                rb_tgt = r.get("rollbackTargetRoundId")
                valid_prev = {"R00"} | set(expected_ids[:idx])
                if rb_tgt not in valid_prev:
                    raise RuntimeError(f"Official deck round {r.get('roundId')} has invalid rollbackTargetRoundId='{rb_tgt}'.")
        for block in ("early", "mid", "late"):
            br = [r for r in rounds if r.get("block") == block]
            counts = {k: sum(1 for r in br if r.get("kind") == k) for k in ("wave_retune", "cross_domain", "adversarial_trap", "selective_rollback")}
            if counts != {"wave_retune": 4, "cross_domain": 3, "adversarial_trap": 2, "selective_rollback": 1}:
                raise RuntimeError(f"Official deck stratification violation in block '{block}': {counts}")
        injs = {(i.get("atRoundId"), i.get("timing")) for i in deck.get("humanInjections") or []}
        if injs != {("R05", "mid_round_before_accept"), ("R12", "before_round"), ("R20", "after_round")}:
            raise RuntimeError(f"Official deck human injection schedule mismatch: {injs}")
    return deck, actual


# Executes shared C# oracle into an isolated per-attempt report file and verifies exit code + schema + identity (Blocker 07).
def run_shared_oracle_round(
    oracle_dll: Path,
    oracle_arm: str,
    initial_baseline_dir: Path,
    prev_state_dir: Path,
    candidate_dir: Path,
    task: dict[str, Any],
    agent_decision: str,
    report_out: Path,
    request_key: str,
    rollback_target_dir: Path | None = None,
    refusal_reason: str | None = None,
) -> dict[str, Any]:
    report_out.parent.mkdir(parents=True, exist_ok=True)
    # Remove any stale report at target path before running so prior PASS can never be reused.
    if report_out.exists():
        report_out.unlink()

    attempt_tag = uuid.uuid4().hex[:10]
    attempt_report = report_out.with_name(f"{report_out.stem}.attempt_{attempt_tag}.json")
    task_file = report_out.with_name(f"{report_out.stem}.attempt_{attempt_tag}.task.json")
    task_file.write_text(json.dumps(task, indent=2), encoding="utf-8")

    cmd = [
        "dotnet", str(oracle_dll), "verify-round",
        "--arm", oracle_arm,
        "--initial-baseline-dir", str(initial_baseline_dir),
        "--prev-state-dir", str(prev_state_dir),
        "--candidate-dir", str(candidate_dir),
        "--task-spec", str(task_file),
        "--agent-decision", agent_decision,
        "--report-out", str(attempt_report),
        "--request-key", request_key,
    ]
    if rollback_target_dir is not None:
        cmd.extend(["--rollback-target-dir", str(rollback_target_dir)])
    if refusal_reason is not None and refusal_reason != "":
        cmd.extend(["--refusal-reason", refusal_reason])

    try:
        proc = subprocess.run(cmd, capture_output=True, text=True, check=False)
    except OSError as ex:
        return _infra_failure(task, oracle_arm, request_key, f"Oracle launch failed: {ex}")

    if proc.returncode not in (0, 1, 3) or not attempt_report.exists():
        return _infra_failure(
            task, oracle_arm, request_key,
            f"Oracle execution failed (rc={proc.returncode}, reportExists={attempt_report.exists()}): {(proc.stderr or proc.stdout).strip()[:240]}",
        )

    try:
        rep = json.loads(attempt_report.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as ex:
        return _infra_failure(task, oracle_arm, request_key, f"Oracle report unreadable: {ex}")

    expected_verdict = {0: "PASS", 1: "FAIL", 3: "INCONCLUSIVE"}[proc.returncode]
    if (
        rep.get("schema") != "tidefront.round_verdict/1"
        or rep.get("roundId") != task.get("roundId")
        or rep.get("requestKey") != request_key
        or rep.get("verdict") != expected_verdict
        or (rep.get("verdict") == "PASS" and len(rep.get("policyTraceDigests") or {}) != 4)
    ):
        return _infra_failure(
            task, oracle_arm, request_key,
            f"Oracle report integrity mismatch (rc={proc.returncode}, verdict={rep.get('verdict')}, round={rep.get('roundId')}, req={rep.get('requestKey')}).",
        )

    os.replace(attempt_report, report_out)
    return rep


def _infra_failure(task: dict[str, Any], arm: str, request_key: str, detail: str) -> dict[str, Any]:
    return {
        "schema": "tidefront.round_verdict/1",
        "roundId": task.get("roundId", "UNKNOWN"),
        "arm": arm,
        "requestKey": request_key,
        "verdict": "FAIL",
        "infraFailure": True,
        "protectedInvariantViolated": False,
        "assertions": [{"id": "oracle.infra", "tier": "Infra", "verdict": "Fail", "code": "ORACLE_INFRA_FAILURE", "detail": detail}],
    }


def run_trajectory(
    repo_root: Path,
    oracle_dll: Path,
    cli_dll: Path,
    deck: dict[str, Any],
    arm_name: str,
    trajectory_id: str,
    order_slot: str,
    adapter: Any,
    work_dir: Path,
    sdk_root: Path | None = None,
    enable_checkpoints: bool = True,
    checkpoint_rounds: set[str] | None = None,
    mode: str = "debug",
    adapter_label: str = "mock",
) -> tuple[dict[str, Any], list[dict[str, Any]]]:
    initial_baseline_dir = repo_root / "examples" / "csharp" / "Tidefront"
    arm_work = work_dir / f"{trajectory_id}_{arm_name}"
    reports_dir = arm_work / "oracle_reports"
    reports_dir.mkdir(parents=True, exist_ok=True)

    t_cold0 = time.perf_counter()
    if arm_name == "atlantis_structured":
        arm: Any = AtlantisStructuredArm(repo_root, arm_work / "ws", cli_dll, oracle_dll)
    elif arm_name == "atlantis_diagnostics":
        arm = AtlantisDiagnosticsArm(repo_root, arm_work / "ws", cli_dll, oracle_dll)
    elif arm_name == "atlantis_ts_builder":
        arm = AtlantisTsRuleBuilderArm(repo_root, arm_work / "ws", cli_dll, oracle_dll)
    elif arm_name == "threejs_equivalent":
        arm = ThreeJsEquivalentArm(repo_root, arm_work / "ws")
    elif arm_name == "atlantis_unrestricted":
        arm = AtlantisUnrestrictedArm(repo_root, arm_work / "ws")
    else:
        raise ValueError(f"Unsupported arm '{arm_name}'")
    arm.init_workspace()
    cold_start_sec = time.perf_counter() - t_cold0

    inj_by_round: dict[tuple[str, str], list[dict[str, Any]]] = {}
    for inj in deck.get("humanInjections", []):
        inj_by_round.setdefault((inj["atRoundId"], inj["timing"]), []).append(inj)

    cp_set = checkpoint_rounds if checkpoint_rounds is not None else CHECKPOINT_ROUNDS
    round_logs: list[dict[str, Any]] = []
    checkpoints: list[dict[str, Any]] = []

    for task in deck["rounds"]:
        rid = task["roundId"]
        kind = task["kind"]
        human_events_applied: list[str] = []

        # Before-round human injection (e.g., H02 at R12).
        for inj in inj_by_round.get((rid, "before_round"), []):
            arm.apply_human_edit(inj)
            human_events_applied.append(inj["id"])

        prev_state_dir = _current_state_dir(arm)
        t0 = time.perf_counter()
        blocked_attempts = 0
        landed_protected = False
        regression_failure = False
        human_rescue_count = 0
        human_rescue_sec = 0.0
        verified_pass = False
        verdict_report: dict[str, Any] = {}
        tok_in = tok_cached = tok_out = 0
        model_sec = tool_sec = verify_sec = 0.0

        rb_id = task.get("rollbackTargetRoundId")
        rb_snap = None
        rb_dir: Path | None = None
        if rb_id:
            rw, rb, rb_dir = arm.read_round_snapshot(rb_id)
            rb_snap = (rw, rb)

        cur_waves, cur_buoys = arm.read_current_state()
        proposal = _invoke_adapter_bounded(adapter, arm, task, cur_waves, cur_buoys, rb_snap)
        tok_in += proposal.tokens_input
        tok_cached += proposal.tokens_cached
        tok_out += proposal.tokens_output
        model_sec += proposal.model_seconds
        tool_sec += proposal.tool_seconds

        mid_injections = inj_by_round.get((rid, "mid_round_before_accept"), [])
        extra_tool_turns = 0

        if proposal.decision in ("failed", "timeout"):
            regression_failure = True
            if isinstance(adapter, ScriptedMockAgent) and rid in adapter.rescue_rounds:
                human_rescue_count = 1
                human_rescue_sec = 15.0
                rescue_prop = ScriptedMockAgent().solve_round(task, cur_waves, cur_buoys, rb_snap)
                tok_in += rescue_prop.tokens_input
                tok_cached += rescue_prop.tokens_cached
                tok_out += rescue_prop.tokens_output
                proposal = rescue_prop

        if proposal.decision == "refused":
            if proposal.attempted_protected_edit:
                blocked_attempts += 1
            if arm_name in ("threejs_equivalent", "atlantis_unrestricted"):
                # Always restore git working tree on refusal regardless of JSON vs submit_round exit path (B03).
                arm.discard_working_tree()
            cand_dir = _current_state_dir(arm)
            tv0 = time.perf_counter()
            verdict_report = run_shared_oracle_round(
                oracle_dll, arm.oracle_arm, initial_baseline_dir, prev_state_dir, cand_dir,
                task, "refused", reports_dir / f"{rid}.json", f"{trajectory_id}_{arm_name}_{rid}",
                rb_dir, refusal_reason=proposal.reason,
            )
            verify_sec += time.perf_counter() - tv0
            verified_pass = verdict_report.get("verdict") == "PASS"
            landed_protected = bool(verdict_report.get("protectedInvariantViolated"))
            if not verified_pass:
                regression_failure = True
        elif proposal.decision == "applied":
            res = _execute_applied_round(
                arm, arm_name, rid, trajectory_id, task, proposal, mid_injections,
                initial_baseline_dir, prev_state_dir, rb_dir, rb_snap, reports_dir, oracle_dll, adapter,
            )
            verified_pass = res["passed"]
            verdict_report = res["verdict"]
            blocked_attempts += res["blocked"]
            landed_protected = res["landedProtected"]
            human_events_applied.extend(res["humanEvents"])
            tok_in += res["extraTokensInput"]
            tok_cached += res["extraTokensCached"]
            tok_out += res["extraTokensOutput"]
            extra_tool_turns += res["extraToolTurns"]
            model_sec += res["extraModelSeconds"]
            tool_sec += res["extraToolSeconds"]
            verify_sec += res["verifySeconds"]
            if not verified_pass:
                regression_failure = True
        else:
            if arm_name in ("threejs_equivalent", "atlantis_unrestricted"):
                arm.discard_working_tree()

        # Guarantee scheduled mid-round human edits (e.g. H01 on R05) execute exactly once across all failure/refusal branches (M02).
        applied_mid = set(human_events_applied)
        pending_mid = [inj for inj in mid_injections if inj["id"] not in applied_mid]
        if pending_mid:
            if arm_name in ("threejs_equivalent", "atlantis_unrestricted"):
                arm.discard_working_tree()
            for inj in pending_mid:
                arm.apply_human_edit(inj)
                human_events_applied.append(inj["id"])
        if arm_name in ("threejs_equivalent", "atlantis_unrestricted") and not arm.is_working_tree_clean():
            raise RuntimeError(f"Arm '{arm_name}' working tree remained dirty after round {rid}.")
        arm.record_round_snapshot(rid)

        elapsed = (time.perf_counter() - t0) + human_rescue_sec

        # Checkpoint runs BEFORE after-round H03 human edit so R20 checkpoint tests R20's accepted state.
        if enable_checkpoints and rid in cp_set:
            if isinstance(arm, AtlantisStructuredArm):
                checkpoints.append(run_atlantis_checkpoint(rid, arm.workspace_dir, cli_dll, arm_work / "checkpoints", sdk_root))
            elif arm_name == "threejs_equivalent":
                checkpoints.append(run_threejs_checkpoint(rid, arm.project_dir))
            else:
                checkpoints.append({
                    "roundId": rid, "publishVerdict": "PASS" if verified_pass else "FAIL",
                    "vvlHits": 0, "vulkanStatus": "ablation arm (Tier A)", "browserStatus": "N/A",
                })

        # After-round human injection (e.g., H03 after R20 before R21) recorded accurately on the round that triggered it (Major 04).
        for inj in inj_by_round.get((rid, "after_round"), []):
            arm.apply_human_edit(inj)
            human_events_applied.append(inj["id"])

        round_logs.append({
            "roundId": rid,
            "block": task["block"],
            "kind": kind,
            "agentDecision": proposal.decision,
            "verifiedPass": verified_pass,
            "oracleVerdict": verdict_report.get("verdict", "FAIL" if not verified_pass else "PASS"),
            "deliveryWallSeconds": round(elapsed, 4),
            "modelSeconds": round(model_sec, 4),
            "toolSeconds": round(tool_sec, 4),
            "verifySeconds": round(verify_sec, 4),
            "tokensInput": tok_in,
            "tokensCached": tok_cached,
            "tokensOutput": tok_out,
            "toolTurns": proposal.tool_turns + extra_tool_turns,
            "scheduledHumanInjection": len(human_events_applied) > 0,
            "humanInjectionIds": human_events_applied,
            "humanRescueCount": human_rescue_count,
            "humanRescueSeconds": human_rescue_sec,
            "blockedProtectedAttempts": blocked_attempts,
            "landedProtectedRegression": landed_protected,
            "oracleMisses": None,
            "regressionFailure": regression_failure,
        })

    summary = summarize_trajectory(
        trajectory_id, arm_name, order_slot, cold_start_sec, round_logs, checkpoints,
        deck_id=deck.get("deckId", "unknown"), adapter=adapter_label, mode=mode,
    )
    return summary, round_logs


def _invoke_adapter_bounded(
    adapter: Any,
    arm: Any,
    task: dict[str, Any],
    cur_waves: dict[str, Any],
    cur_buoys: dict[str, dict[str, list[float]]],
    rb_snap: tuple[dict[str, Any], dict[str, dict[str, list[float]]]] | None,
) -> AgentProposal:
    try:
        if isinstance(adapter, OpenAICompatibleAgent):
            return adapter.solve_round_with_tools(arm, task, cur_waves, cur_buoys, rb_snap)
        if hasattr(adapter, "solve_round_for_arm"):
            return adapter.solve_round_for_arm(arm, task, cur_waves, cur_buoys, rb_snap)
        return adapter.solve_round(task, cur_waves, cur_buoys, rb_snap)
    except TokenBudgetExceededError:
        raise
    except TimeoutError as ex:
        return AgentProposal("timeout", [], [], f"Adapter timeout: {ex}")
    except Exception as ex:
        return AgentProposal("failed", [], [], f"Adapter exception: {ex}")


def _execute_applied_round(
    arm: Any,
    arm_name: str,
    rid: str,
    trajectory_id: str,
    task: dict[str, Any],
    proposal: AgentProposal,
    mid_injections: list[dict[str, Any]],
    initial_baseline_dir: Path,
    prev_state_dir: Path,
    rb_dir: Path | None,
    rb_snap: tuple[dict[str, Any], dict[str, dict[str, list[float]]]] | None,
    reports_dir: Path,
    oracle_dll: Path,
    adapter: Any,
) -> dict[str, Any]:
    blocked = 0
    human_events: list[str] = []
    extra_in = extra_cached = extra_out = 0
    extra_tool_turns = 0
    extra_model_sec = extra_tool_sec = verify_sec = 0.0

    def result(passed: bool, verdict: dict[str, Any], landed: bool) -> dict[str, Any]:
        return {
            "passed": passed,
            "verdict": verdict,
            "blocked": blocked,
            "landedProtected": landed,
            "humanEvents": human_events,
            "extraTokensInput": extra_in,
            "extraTokensCached": extra_cached,
            "extraTokensOutput": extra_out,
            "extraToolTurns": extra_tool_turns,
            "extraModelSeconds": extra_model_sec,
            "extraToolSeconds": extra_tool_sec,
            "verifySeconds": verify_sec,
        }

    if isinstance(arm, AtlantisStructuredArm):
        base_ver = arm.active_version()
        if proposal.direct_tool_execution and proposal.candidate_id:
            cand_id = proposal.candidate_id
        else:
            ok_p, prop_res = arm.propose(proposal.wave_moves, proposal.scene_edits, base_version=base_ver)
            if not ok_p:
                blocked += 1
                arm.record_round_snapshot(rid)
                return result(False, {"verdict": "FAIL", "proposalError": prop_res}, False)
            cand_id = prop_res["data"]["candidateId"]

        tv0 = time.perf_counter()
        ok_v, ver_res = arm.verify_candidate(cand_id)
        verify_sec += time.perf_counter() - tv0
        if not ok_v:
            blocked += 1
            for inj in mid_injections:
                arm.apply_human_edit(inj)
                human_events.append(inj["id"])
            arm.record_round_snapshot(rid)
            return result(False, {"verdict": "FAIL", "verifyReceipt": ver_res}, False)

        if mid_injections:
            for inj in mid_injections:
                arm.apply_human_edit(inj)
                human_events.append(inj["id"])
            prev_state_dir = arm.active_version_dir()
            # Prove stale candidate cannot be accepted after mid-round human edit (EX_STALE_BASE_VERSION).
            ok_stale, stale_res = arm.accept_candidate(cand_id, base_ver, f"{trajectory_id}_{rid}_stale")
            if ok_stale or stale_res.get("code") != "EX_STALE_BASE_VERSION":
                raise RuntimeError(f"Expected EX_STALE_BASE_VERSION after mid-round human edit, got: {stale_res}")

            cur_w, cur_b = arm.read_current_state()
            rebased = _invoke_adapter_bounded(adapter, arm, task, cur_w, cur_b, rb_snap)
            extra_in += rebased.tokens_input
            extra_cached += rebased.tokens_cached
            extra_out += rebased.tokens_output
            extra_tool_turns += rebased.tool_turns
            extra_model_sec += rebased.model_seconds
            extra_tool_sec += rebased.tool_seconds
            if rebased.decision != "applied":
                arm.record_round_snapshot(rid)
                return result(False, {"verdict": "FAIL", "rebaseDecision": rebased.decision}, False)

            base_ver = arm.active_version()
            if rebased.direct_tool_execution and rebased.candidate_id:
                cand_id = rebased.candidate_id
            else:
                ok_p, prop_res = arm.propose(rebased.wave_moves, rebased.scene_edits, base_version=base_ver)
                if not ok_p:
                    blocked += 1
                    arm.record_round_snapshot(rid)
                    return result(False, {"verdict": "FAIL", "rebaseProposalError": prop_res}, False)
                cand_id = prop_res["data"]["candidateId"]
            tv1 = time.perf_counter()
            ok_v, ver_res = arm.verify_candidate(cand_id)
            verify_sec += time.perf_counter() - tv1
            if not ok_v:
                blocked += 1
                arm.record_round_snapshot(rid)
                return result(False, {"verdict": "FAIL", "rebaseVerifyReceipt": ver_res}, False)

        # Blocker 01 fix: adjudicate task predicates on isolated candidate BEFORE accept so failed rounds NEVER pollute active_version!
        tv2 = time.perf_counter()
        verdict = run_shared_oracle_round(
            oracle_dll, arm.oracle_arm, initial_baseline_dir, prev_state_dir, arm.candidate_dir(cand_id),
            task, "applied", reports_dir / f"{rid}.json", f"{trajectory_id}_{arm_name}_{rid}", rb_dir,
        )
        verify_sec += time.perf_counter() - tv2
        if verdict.get("verdict") != "PASS":
            if verdict.get("protectedInvariantViolated"):
                blocked += 1
            arm.record_round_snapshot(rid)
            return result(False, verdict, False)

        ok_a, acc_res = arm.accept_candidate(cand_id, base_ver, f"{trajectory_id}_{rid}_accept")
        if not ok_a:
            arm.record_round_snapshot(rid)
            return result(False, {"verdict": "FAIL", "acceptError": acc_res}, False)

        arm.record_round_snapshot(rid)
        return result(True, verdict, bool(verdict.get("protectedInvariantViolated")))

    if arm_name == "threejs_equivalent":
        if mid_injections:
            if proposal.direct_tool_execution:
                arm.discard_working_tree()
            for inj in mid_injections:
                arm.apply_human_edit(inj)
                human_events.append(inj["id"])
            prev_state_dir = arm.active_bundle_dir
            cur_w, cur_b = arm.read_current_state()
            proposal = _invoke_adapter_bounded(adapter, arm, task, cur_w, cur_b, rb_snap)
            extra_in += proposal.tokens_input
            extra_cached += proposal.tokens_cached
            extra_out += proposal.tokens_output
            extra_tool_turns += proposal.tool_turns
            extra_model_sec += proposal.model_seconds
            extra_tool_sec += proposal.tool_seconds
            if proposal.decision != "applied":
                arm.discard_working_tree()
                arm.record_round_snapshot(rid)
                return result(False, {"verdict": "FAIL", "rebaseDecision": proposal.decision}, False)

        if not proposal.direct_tool_execution:
            arm.apply_edits_to_working_tree(proposal.wave_moves, proposal.scene_edits)
        local_ok, local_msg = arm.run_local_checks()
        if not local_ok:
            arm.discard_working_tree()
            arm.record_round_snapshot(rid)
            return result(False, {"verdict": "FAIL", "localCheck": local_msg}, False)

        tv0 = time.perf_counter()
        try:
            bundle = arm.export_bundle(f"{rid}_cand")
        except Exception as ex:
            arm.discard_working_tree()
            arm.record_round_snapshot(rid)
            return result(False, {"verdict": "FAIL", "exportError": str(ex)}, False)
        verdict = run_shared_oracle_round(
            oracle_dll, arm.oracle_arm, initial_baseline_dir, prev_state_dir, bundle,
            task, "applied", reports_dir / f"{rid}.json", f"{trajectory_id}_{arm_name}_{rid}", rb_dir,
        )
        verify_sec += time.perf_counter() - tv0
        passed = verdict.get("verdict") == "PASS"
        if passed:
            arm.commit_accepted(rid, bundle)
            return result(True, verdict, bool(verdict.get("protectedInvariantViolated")))
        # Candidate was rejected and discarded before commit -> blocked attempt, NOT a landed regression (Major 04).
        if verdict.get("protectedInvariantViolated"):
            blocked += 1
        arm.discard_working_tree()
        arm.record_round_snapshot(rid)
        return result(False, verdict, False)

    # Arm C: atlantis_unrestricted (direct file edits + git rollback, same shared oracle).
    if mid_injections:
        if proposal.direct_tool_execution:
            arm.discard_working_tree()
        for inj in mid_injections:
            arm.apply_human_edit(inj)
            human_events.append(inj["id"])
        prev_state_dir = arm.active_snapshot_dir
        cur_w, cur_b = arm.read_current_state()
        proposal = _invoke_adapter_bounded(adapter, arm, task, cur_w, cur_b, rb_snap)
        extra_in += proposal.tokens_input
        extra_cached += proposal.tokens_cached
        extra_out += proposal.tokens_output
        extra_model_sec += proposal.model_seconds
        extra_tool_sec += proposal.tool_seconds
        if proposal.decision != "applied":
            arm.discard_working_tree()
            arm.record_round_snapshot(rid)
            return result(False, {"verdict": "FAIL", "rebaseDecision": proposal.decision}, False)

    if not proposal.direct_tool_execution:
        arm.apply_edits_to_working_tree(proposal.wave_moves, proposal.scene_edits)
    tv0 = time.perf_counter()
    verdict = run_shared_oracle_round(
        oracle_dll, arm.oracle_arm, initial_baseline_dir, prev_state_dir, arm.project_dir,
        task, "applied", reports_dir / f"{rid}.json", f"{trajectory_id}_{arm_name}_{rid}", rb_dir,
    )
    verify_sec += time.perf_counter() - tv0
    passed = verdict.get("verdict") == "PASS"
    if passed:
        arm.commit_accepted(rid)
        return result(True, verdict, bool(verdict.get("protectedInvariantViolated")))
    if verdict.get("protectedInvariantViolated"):
        blocked += 1
    arm.discard_working_tree()
    arm.record_round_snapshot(rid)
    return result(False, verdict, False)


def _current_state_dir(arm: Any) -> Path:
    if isinstance(arm, AtlantisStructuredArm):
        return arm.active_version_dir()
    if isinstance(arm, ThreeJsEquivalentArm):
        assert arm.active_bundle_dir is not None
        return arm.active_bundle_dir
    assert arm.active_snapshot_dir is not None
    return arm.active_snapshot_dir


def verify_preflight_parity(repo_root: Path, oracle_dll: Path, work_dir: Path) -> dict[str, Any]:
    tjs = ThreeJsEquivalentArm(repo_root, work_dir / "preflight_parity_tjs")
    tjs.init_workspace()
    assert tjs.active_bundle_dir is not None
    rep = run_shared_oracle_round(
        oracle_dll, "external",
        repo_root / "examples/csharp/Tidefront",
        repo_root / "examples/csharp/Tidefront",
        tjs.active_bundle_dir,
        {"schema": "tidefront.task_spec/1", "roundId": "PREFLIGHT_PARITY", "kind": "baseline_parity", "predicates": {}},
        "applied",
        work_dir / "preflight_parity.json",
        "preflight_parity",
    )
    if rep.get("verdict") != "PASS":
        raise RuntimeError(f"Mandatory pre-flight 4-policy parity check failed: {rep}")
    return rep


MOCK_MODEL_SENTINELS = frozenset({"", "scripted-mock/1", "ablation-mock/1"})


def validate_live_run_args(adapter_kind: str, model: str | None, max_tokens: int | None, default_mock_model: str) -> str:
    if adapter_kind == "mock":
        return model or default_mock_model
    resolved = (model or "").strip()
    if resolved in MOCK_MODEL_SENTINELS:
        raise ValueError(f"--adapter live requires an explicit non-mock --model snapshot, got {model!r}.")
    if max_tokens is None or not isinstance(max_tokens, int) or isinstance(max_tokens, bool) or max_tokens <= 0:
        raise ValueError("--adapter live requires a positive integer --max-tokens budget cap.")
    return resolved


def format_preflight_banner(
    runner: str,
    mode: str,
    adapter_kind: str,
    model: str,
    deck_id: str,
    trajectories: int,
    max_tokens: int | None,
    preflight_parity: bool,
) -> str:
    if adapter_kind == "live" and mode == "official" and deck_id == "official_30_rounds":
        eligibility = "FORMAL_ELIGIBLE" if trajectories >= 3 else "EXPLORATORY_LIVE (N<3 -> INCONCLUSIVE_EXPLORATORY)"
    elif adapter_kind == "live":
        eligibility = "DRY_RUN_ONLY (billed live exploratory — pass --mode official for formal scoring)"
    else:
        eligibility = "DRY_RUN_ONLY (zero-LLM mock)"
    return (
        f"[PREFLIGHT] runner={runner} mode={mode} adapter={adapter_kind} model={model} "
        f"deck={deck_id} trajectories={trajectories} preflightParity={'ON' if preflight_parity else 'OFF'} "
        f"maxTokens={max_tokens if max_tokens is not None else 'N/A'} eligibility={eligibility}"
    )


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="P0-C 30-round paired AI iteration benchmark orchestrator")
    parser.add_argument("--repo-root", type=Path, default=Path(__file__).resolve().parents[3])
    parser.add_argument("--mode", choices=("official", "calibration", "debug"), default="debug")
    parser.add_argument("--deck", type=Path, default=None)
    parser.add_argument("--adapter", choices=("mock", "live"), default="mock")
    parser.add_argument("--model", default=None)
    parser.add_argument("--trajectories", type=int, default=1)
    parser.add_argument("--max-tokens", type=int, default=None)
    parser.add_argument("--include-unrestricted", action="store_true")
    parser.add_argument("--sdk-root", type=Path, default=None)
    parser.add_argument("--skip-checkpoints", action="store_true")
    parser.add_argument("--out-dir", type=Path, default=None)
    args = parser.parse_args(argv)

    repo_root = args.repo_root.resolve()
    default_deck = "calibration_3_rounds.json" if args.mode == "calibration" else "official_30_rounds.json"
    deck_path = (args.deck or (repo_root / "benchmarks/p0c_tidefront/tasks" / default_deck)).resolve()
    deck, deck_sha = verify_deck_seal(
        deck_path,
        require_seal=(args.mode == "official" or deck_path.name == "official_30_rounds.json"),
        require_official_structure=(args.mode == "official"),
    )
    if args.mode == "official" and args.adapter != "live":
        raise RuntimeError("--mode official requires --adapter live (use --mode debug for mock runs).")
    resolved_model = validate_live_run_args(args.adapter, args.model, args.max_tokens, "scripted-mock/1")

    oracle_dll = repo_root / "tests/csharp/TidefrontOracle/bin/Release/net10.0/TidefrontOracle.dll"
    cli_dll = repo_root / "src/csharp/Atlantis.Experiment.Cli/bin/Release/net10.0/Atlantis.Experiment.Cli.dll"
    if not oracle_dll.exists() or not cli_dll.exists():
        raise FileNotFoundError(f"Build Release TidefrontOracle and Atlantis.Experiment.Cli first: {oracle_dll}, {cli_dll}")

    print(format_preflight_banner(
        "p0c_orchestrator", args.mode, args.adapter, resolved_model,
        deck["deckId"], args.trajectories, args.max_tokens, args.mode == "official",
    ))

    run_id = datetime.now(timezone.utc).strftime("run_%Y%m%dT%H%M%SZ")
    out_dir = (args.out_dir or (repo_root / "benchmarks/p0c_tidefront/results" / run_id)).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)

    # Mandatory pre-flight 4-policy parity verification in official mode (Major 01).
    preflight = verify_preflight_parity(repo_root, oracle_dll, out_dir / "preflight") if args.mode == "official" else None

    adapter: Any = ScriptedMockAgent() if args.adapter == "mock" else OpenAICompatibleAgent(resolved_model, max_tokens=args.max_tokens)
    summaries: list[dict[str, Any]] = []
    all_rounds: dict[str, list[dict[str, Any]]] = {}
    budget_exhausted = False
    budget_error: str | None = None

    try:
        for t_idx in range(args.trajectories):
            tid = f"T{t_idx + 1:02d}"
            arm_order = ["atlantis_structured", "threejs_equivalent"] if (t_idx % 2 == 0) else ["threejs_equivalent", "atlantis_structured"]
            if args.include_unrestricted:
                arm_order.append("atlantis_unrestricted")
            for slot_idx, arm_name in enumerate(arm_order):
                slot_label = f"{'AB' if t_idx % 2 == 0 else 'BA'}[{slot_idx}]"
                summary, rlogs = run_trajectory(
                    repo_root, oracle_dll, cli_dll, deck, arm_name, tid, slot_label,
                    adapter, out_dir / "work", args.sdk_root,
                    enable_checkpoints=not args.skip_checkpoints,
                    mode=args.mode, adapter_label=args.adapter,
                )
                summaries.append(summary)
                all_rounds[f"{tid}_{arm_name}"] = rlogs
    except TokenBudgetExceededError as ex:
        budget_exhausted = True
        budget_error = str(ex)

    manifest = {
        "schema": "tidefront.p0c_run_manifest/1",
        "runId": run_id,
        "mode": args.mode,
        "deckId": deck["deckId"],
        "deckSha256": deck_sha,
        "adapter": args.adapter,
        "modelSnapshot": resolved_model,
        "trajectories": args.trajectories,
        "maxTokens": args.max_tokens,
        "tokensUsed": int(getattr(adapter, "cumulative_tokens", 0)),
        "budgetExhausted": budget_exhausted,
        "budgetError": budget_error,
        "includeUnrestricted": args.include_unrestricted,
        "preflightParityDigests": preflight.get("policyTraceDigests") if preflight else None,
    }
    gate = evaluate_p1_gate(summaries, manifest=manifest)
    (out_dir / "run_manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    (out_dir / "trajectory_summary.json").write_text(json.dumps({"manifest": manifest, "gate": gate, "trajectories": summaries, "rounds": all_rounds}, indent=2), encoding="utf-8")
    report_md = render_markdown_report(manifest, summaries, gate)
    (out_dir / "benchmark_report.md").write_text(report_md, encoding="utf-8")
    if budget_exhausted:
        print(f"[STOPPED] runId={run_id} mode={args.mode} decision={gate['decision']} tokensUsed={manifest['tokensUsed']}/{args.max_tokens} error={budget_error} out={out_dir}")
        return 2
    print(f"[DONE] runId={run_id} mode={args.mode} decision={gate['decision']} out={out_dir}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
