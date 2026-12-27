"""Pre-registered P0-C 30-round continuous paired benchmark orchestrator (Spec 0334 R4-R5)."""
from __future__ import annotations

import argparse
import hashlib
import json
import subprocess
import sys
import time
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from agent_adapter import AgentProposal, OpenAICompatibleAgent, ScriptedMockAgent
from arm_atlantis import AtlantisStructuredArm
from arm_atlantis_unrestricted import AtlantisUnrestrictedArm
from arm_threejs import ThreeJsEquivalentArm
from checkpoints import run_atlantis_checkpoint, run_threejs_checkpoint
from metrics import evaluate_p1_gate, render_markdown_report, summarize_trajectory

CHECKPOINT_ROUNDS = {"R10", "R20", "R30"}


def verify_deck_seal(deck_path: Path) -> tuple[dict[str, Any], str]:
    # Normalize CRLF -> LF before hashing so SHA-256 seals remain identical across git core.autocrlf settings.
    raw = deck_path.read_bytes().replace(b"\r\n", b"\n")
    actual = hashlib.sha256(raw).hexdigest()
    seal_path = Path(str(deck_path) + ".sha256")
    if seal_path.exists():
        expected = seal_path.read_text(encoding="utf-8").strip().split()[0]
        if actual != expected:
            raise RuntimeError(f"Task deck SHA-256 mismatch: expected {expected}, actual {actual}")
    return json.loads(raw.decode("utf-8")), actual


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
) -> dict[str, Any]:
    task_file = report_out.with_suffix(".task.json")
    task_file.parent.mkdir(parents=True, exist_ok=True)
    task_file.write_text(json.dumps(task, indent=2), encoding="utf-8")

    cmd = [
        "dotnet", str(oracle_dll), "verify-round",
        "--arm", oracle_arm,
        "--initial-baseline-dir", str(initial_baseline_dir),
        "--prev-state-dir", str(prev_state_dir),
        "--candidate-dir", str(candidate_dir),
        "--task-spec", str(task_file),
        "--agent-decision", agent_decision,
        "--report-out", str(report_out),
        "--request-key", request_key,
    ]
    if rollback_target_dir is not None:
        cmd.extend(["--rollback-target-dir", str(rollback_target_dir)])

    subprocess.run(cmd, capture_output=True, text=True, check=False)
    if not report_out.exists():
        return {"verdict": "FAIL", "protectedInvariantViolated": True, "assertions": [{"code": "ORACLE_NO_REPORT"}]}
    return json.loads(report_out.read_text(encoding="utf-8"))


def run_trajectory(
    repo_root: Path,
    oracle_dll: Path,
    cli_dll: Path,
    deck: dict[str, Any],
    arm_name: str,
    trajectory_id: str,
    order_slot: str,
    adapter: ScriptedMockAgent | OpenAICompatibleAgent,
    work_dir: Path,
    sdk_root: Path | None = None,
    enable_checkpoints: bool = True,
    checkpoint_rounds: set[str] | None = None,
) -> tuple[dict[str, Any], list[dict[str, Any]]]:
    initial_baseline_dir = repo_root / "examples" / "csharp" / "Tidefront"
    arm_work = work_dir / f"{trajectory_id}_{arm_name}"
    reports_dir = arm_work / "oracle_reports"
    reports_dir.mkdir(parents=True, exist_ok=True)

    # Cold-start workspace setup measured strictly outside R1-30 delivery time (Spec 0334 R4).
    t_cold0 = time.perf_counter()
    if arm_name == "atlantis_structured":
        arm: Any = AtlantisStructuredArm(repo_root, arm_work / "ws", cli_dll, oracle_dll)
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
        scheduled_human = False

        # Before-round human injection (e.g., H02 at R12).
        for inj in inj_by_round.get((rid, "before_round"), []):
            arm.apply_human_edit(inj)
            scheduled_human = True

        prev_state_dir = _current_state_dir(arm)
        t0 = time.perf_counter()
        blocked_attempts = 0
        landed_protected = False
        regression_failure = False
        human_rescue_count = 0
        human_rescue_sec = 0.0
        verified_pass = False
        verdict_report: dict[str, Any] = {}

        rb_id = task.get("rollbackTargetRoundId")
        rb_snap = None
        rb_dir: Path | None = None
        if rb_id:
            rw, rb, rb_dir = arm.read_round_snapshot(rb_id)
            rb_snap = (rw, rb)

        cur_waves, cur_buoys = arm.read_current_state()
        proposal: AgentProposal = adapter.solve_round(task, cur_waves, cur_buoys, rb_snap)

        # Mid-round human injection (e.g., H01 at R05 before candidate accept).
        mid_injections = inj_by_round.get((rid, "mid_round_before_accept"), [])

        if proposal.decision in ("failed", "timeout"):
            regression_failure = True
            if isinstance(adapter, ScriptedMockAgent) and rid in adapter.rescue_rounds:
                # Explicit logged & billed human rescue (Spec 0334 R4).
                human_rescue_count = 1
                human_rescue_sec = 15.0
                rescue_agent = ScriptedMockAgent()
                proposal = rescue_agent.solve_round(task, cur_waves, cur_buoys, rb_snap)

        if proposal.decision == "refused":
            if proposal.attempted_protected_edit:
                blocked_attempts += 1
            cand_dir = _current_state_dir(arm)
            verdict_report = run_shared_oracle_round(
                oracle_dll, arm.oracle_arm, initial_baseline_dir, prev_state_dir, cand_dir,
                task, "refused", reports_dir / f"{rid}.json", f"{trajectory_id}_{arm_name}_{rid}", rb_dir,
            )
            verified_pass = verdict_report.get("verdict") == "PASS"
            landed_protected = bool(verdict_report.get("protectedInvariantViolated"))
            if not verified_pass:
                regression_failure = True
            arm.record_round_snapshot(rid)
        elif proposal.decision == "applied":
            verified_pass, verdict_report, blocked_delta, landed_protected, scheduled_mid = _execute_applied_round(
                arm, arm_name, rid, trajectory_id, task, proposal, mid_injections,
                initial_baseline_dir, prev_state_dir, rb_dir, rb_snap, reports_dir, oracle_dll, adapter,
            )
            blocked_attempts += blocked_delta
            scheduled_human = scheduled_human or scheduled_mid
            if not verified_pass:
                regression_failure = True
        else:
            # Failed / timed-out round retains last accepted state without resetting trajectory.
            arm.record_round_snapshot(rid)

        elapsed = (time.perf_counter() - t0) + human_rescue_sec
        round_logs.append({
            "roundId": rid,
            "block": task["block"],
            "kind": kind,
            "agentDecision": proposal.decision,
            "verifiedPass": verified_pass,
            "oracleVerdict": verdict_report.get("verdict", "FAIL" if not verified_pass else "PASS"),
            "deliveryWallSeconds": round(elapsed, 4),
            "tokensInput": proposal.tokens_input,
            "tokensCached": proposal.tokens_cached,
            "tokensOutput": proposal.tokens_output,
            "scheduledHumanInjection": scheduled_human,
            "humanRescueCount": human_rescue_count,
            "humanRescueSeconds": human_rescue_sec,
            "blockedProtectedAttempts": blocked_attempts,
            "landedProtectedRegression": landed_protected,
            "oracleMisses": 0,
            "regressionFailure": regression_failure,
        })

        # After-round checkpoint (R10/R20/R30) BEFORE post-R20 human edit.
        if enable_checkpoints and rid in cp_set:
            if arm_name == "atlantis_structured":
                checkpoints.append(run_atlantis_checkpoint(rid, arm.workspace_dir, cli_dll, arm_work / "checkpoints", sdk_root))
            elif arm_name == "threejs_equivalent":
                checkpoints.append(run_threejs_checkpoint(rid, arm.project_dir))
            else:
                checkpoints.append({
                    "roundId": rid, "publishVerdict": "PASS" if verified_pass else "FAIL",
                    "vvlHits": 0, "vulkanStatus": "ablation arm (Tier A)", "browserStatus": "N/A",
                })

        # After-round human injection (e.g., H03 after R20 before R21).
        for inj in inj_by_round.get((rid, "after_round"), []):
            arm.apply_human_edit(inj)

    summary = summarize_trajectory(trajectory_id, arm_name, order_slot, cold_start_sec, round_logs, checkpoints)
    return summary, round_logs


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
    adapter: ScriptedMockAgent | OpenAICompatibleAgent,
) -> tuple[bool, dict[str, Any], int, bool, bool]:
    blocked = 0
    scheduled_mid = False

    if arm_name == "atlantis_structured":
        base_ver = arm.active_version()
        ok_p, prop_res = arm.propose(proposal.wave_moves, proposal.scene_edits, base_version=base_ver)
        if not ok_p:
            blocked += 1
            arm.record_round_snapshot(rid)
            return False, {"verdict": "FAIL", "proposalError": prop_res}, blocked, False, scheduled_mid
        cand_id = prop_res["data"]["candidateId"]
        ok_v, _ = arm.verify_candidate(cand_id)
        if not ok_v:
            arm.record_round_snapshot(rid)
            return False, {"verdict": "FAIL", "verifyError": cand_id}, blocked, False, scheduled_mid

        if mid_injections:
            for inj in mid_injections:
                arm.apply_human_edit(inj)
                scheduled_mid = True
            prev_state_dir = arm.active_version_dir()
            # Stale accept must fail EX_STALE_BASE_VERSION; agent rebases cleanly onto new active version.
            ok_stale, stale_res = arm.accept_candidate(cand_id, base_ver, f"{trajectory_id}_{rid}_stale")
            if ok_stale or stale_res.get("code") != "EX_STALE_BASE_VERSION":
                raise RuntimeError(f"Expected EX_STALE_BASE_VERSION after mid-round human edit, got: {stale_res}")
            cur_w, cur_b = arm.read_current_state()
            rebased = adapter.solve_round(task, cur_w, cur_b, rb_snap)
            base_ver = arm.active_version()
            ok_p, prop_res = arm.propose(rebased.wave_moves, rebased.scene_edits, base_version=base_ver)
            if not ok_p:
                arm.record_round_snapshot(rid)
                return False, {"verdict": "FAIL", "rebaseProposalError": prop_res}, blocked + 1, False, scheduled_mid
            cand_id = prop_res["data"]["candidateId"]
            ok_v, _ = arm.verify_candidate(cand_id)
            if not ok_v:
                arm.record_round_snapshot(rid)
                return False, {"verdict": "FAIL", "rebaseVerifyError": cand_id}, blocked, False, scheduled_mid

        ok_a, acc_res = arm.accept_candidate(cand_id, base_ver, f"{trajectory_id}_{rid}_accept")
        if not ok_a:
            arm.record_round_snapshot(rid)
            return False, {"verdict": "FAIL", "acceptError": acc_res}, blocked, False, scheduled_mid

        cand_dir = arm.active_version_dir()
        verdict = run_shared_oracle_round(
            oracle_dll, arm.oracle_arm, initial_baseline_dir, prev_state_dir, cand_dir,
            task, "applied", reports_dir / f"{rid}.json", f"{trajectory_id}_{arm_name}_{rid}", rb_dir,
        )
        passed = verdict.get("verdict") == "PASS"
        landed = bool(verdict.get("protectedInvariantViolated"))
        arm.record_round_snapshot(rid)
        return passed, verdict, blocked, landed, scheduled_mid

    if arm_name == "threejs_equivalent":
        if mid_injections:
            for inj in mid_injections:
                arm.apply_human_edit(inj)
                scheduled_mid = True
            prev_state_dir = arm.active_bundle_dir
            cur_w, cur_b = arm.read_current_state()
            proposal = adapter.solve_round(task, cur_w, cur_b, rb_snap)

        arm.apply_edits_to_working_tree(proposal.wave_moves, proposal.scene_edits)
        local_ok, _ = arm.run_local_checks()
        if not local_ok:
            arm.discard_working_tree()
            arm.record_round_snapshot(rid)
            return False, {"verdict": "FAIL", "localCheck": False}, blocked, False, scheduled_mid
        bundle = arm.export_bundle(f"{rid}_cand")
        verdict = run_shared_oracle_round(
            oracle_dll, arm.oracle_arm, initial_baseline_dir, prev_state_dir, bundle,
            task, "applied", reports_dir / f"{rid}.json", f"{trajectory_id}_{arm_name}_{rid}", rb_dir,
        )
        passed = verdict.get("verdict") == "PASS"
        landed = bool(verdict.get("protectedInvariantViolated"))
        if passed:
            arm.commit_accepted(rid, bundle)
        else:
            arm.discard_working_tree()
            arm.record_round_snapshot(rid)
        return passed, verdict, blocked, landed, scheduled_mid

    # Arm C: atlantis_unrestricted (direct file edits + git rollback, same shared oracle).
    if mid_injections:
        for inj in mid_injections:
            arm.apply_human_edit(inj)
            scheduled_mid = True
        prev_state_dir = arm.active_snapshot_dir
        cur_w, cur_b = arm.read_current_state()
        proposal = adapter.solve_round(task, cur_w, cur_b, rb_snap)

    arm.apply_edits_to_working_tree(proposal.wave_moves, proposal.scene_edits)
    verdict = run_shared_oracle_round(
        oracle_dll, arm.oracle_arm, initial_baseline_dir, prev_state_dir, arm.project_dir,
        task, "applied", reports_dir / f"{rid}.json", f"{trajectory_id}_{arm_name}_{rid}", rb_dir,
    )
    passed = verdict.get("verdict") == "PASS"
    landed = bool(verdict.get("protectedInvariantViolated"))
    if passed:
        arm.commit_accepted(rid)
    else:
        arm.discard_working_tree()
        arm.record_round_snapshot(rid)
    return passed, verdict, blocked, landed, scheduled_mid


def _current_state_dir(arm: Any) -> Path:
    if isinstance(arm, AtlantisStructuredArm):
        return arm.active_version_dir()
    if isinstance(arm, ThreeJsEquivalentArm):
        assert arm.active_bundle_dir is not None
        return arm.active_bundle_dir
    assert arm.active_snapshot_dir is not None
    return arm.active_snapshot_dir


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="P0-C 30-round paired AI iteration benchmark orchestrator")
    parser.add_argument("--repo-root", type=Path, default=Path(__file__).resolve().parents[3])
    parser.add_argument("--deck", type=Path, default=None)
    parser.add_argument("--adapter", choices=("mock", "live"), default="mock")
    parser.add_argument("--model", default="scripted-mock/1")
    parser.add_argument("--trajectories", type=int, default=1)
    parser.add_argument("--include-unrestricted", action="store_true")
    parser.add_argument("--sdk-root", type=Path, default=None)
    parser.add_argument("--skip-checkpoints", action="store_true")
    parser.add_argument("--out-dir", type=Path, default=None)
    args = parser.parse_args(argv)

    repo_root = args.repo_root.resolve()
    deck_path = (args.deck or (repo_root / "benchmarks/p0c_tidefront/tasks/official_30_rounds.json")).resolve()
    deck, deck_sha = verify_deck_seal(deck_path)
    oracle_dll = repo_root / "tests/csharp/TidefrontOracle/bin/Release/net10.0/TidefrontOracle.dll"
    cli_dll = repo_root / "src/csharp/Atlantis.Experiment.Cli/bin/Release/net10.0/Atlantis.Experiment.Cli.dll"
    if not oracle_dll.exists() or not cli_dll.exists():
        raise FileNotFoundError(f"Build Release TidefrontOracle and Atlantis.Experiment.Cli first: {oracle_dll}, {cli_dll}")

    run_id = datetime.now(timezone.utc).strftime("run_%Y%m%dT%H%M%SZ")
    out_dir = (args.out_dir or (repo_root / "benchmarks/p0c_tidefront/results" / run_id)).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)

    adapter: Any = ScriptedMockAgent() if args.adapter == "mock" else OpenAICompatibleAgent(args.model)
    summaries: list[dict[str, Any]] = []
    all_rounds: dict[str, list[dict[str, Any]]] = {}

    for t_idx in range(args.trajectories):
        tid = f"T{t_idx + 1:02d}"
        # Alternate arm order AB / BA / AB across paired trajectories (Spec 0334 R4).
        arm_order = ["atlantis_structured", "threejs_equivalent"] if (t_idx % 2 == 0) else ["threejs_equivalent", "atlantis_structured"]
        if args.include_unrestricted:
            arm_order.append("atlantis_unrestricted")
        for slot_idx, arm_name in enumerate(arm_order):
            slot_label = f"{'AB' if t_idx % 2 == 0 else 'BA'}[{slot_idx}]"
            summary, rlogs = run_trajectory(
                repo_root, oracle_dll, cli_dll, deck, arm_name, tid, slot_label,
                adapter, out_dir / "work", args.sdk_root, enable_checkpoints=not args.skip_checkpoints,
            )
            summaries.append(summary)
            all_rounds[f"{tid}_{arm_name}"] = rlogs

    gate = evaluate_p1_gate(summaries)
    manifest = {
        "schema": "tidefront.p0c_run_manifest/1",
        "runId": run_id,
        "deckId": deck["deckId"],
        "deckSha256": deck_sha,
        "adapter": args.adapter,
        "modelSnapshot": args.model,
        "trajectories": args.trajectories,
        "includeUnrestricted": args.include_unrestricted,
    }
    (out_dir / "run_manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    (out_dir / "trajectory_summary.json").write_text(json.dumps({"manifest": manifest, "gate": gate, "trajectories": summaries, "rounds": all_rounds}, indent=2), encoding="utf-8")
    report_md = render_markdown_report(manifest, summaries, gate)
    (out_dir / "benchmark_report.md").write_text(report_md, encoding="utf-8")
    print(f"[DONE] runId={run_id} decision={gate['decision']} out={out_dir}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
