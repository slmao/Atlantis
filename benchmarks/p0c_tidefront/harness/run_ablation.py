"""P2-C controlled 3-arm A/B ablation runner (A0 baseline vs A1 diagnostics/playtest vs A2 TS rule builder) (Spec 0357 R3)."""
from __future__ import annotations

import argparse
from concurrent.futures import ThreadPoolExecutor
import json
import time
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from ablation import evaluate_p2c_ablation, render_ablation_markdown
from agent_adapter import AgentProposal, OpenAICompatibleAgent, ScriptedMockAgent, TokenBudgetExceededError
from arm_atlantis_ablation import AtlantisDiagnosticsArm, AtlantisTsRuleBuilderArm
from orchestrator import format_preflight_banner, run_trajectory, validate_live_run_args, verify_deck_seal

DEFAULT_ARMS = ("atlantis_structured", "atlantis_diagnostics", "atlantis_ts_builder")


class AblationMockAgent:
    """Zero-LLM deterministic ablation solver exercising real Arm A0/A1/A2 tools against ExperimentWorkspace & TidefrontOracle."""

    def __init__(self) -> None:
        self._base = ScriptedMockAgent()

    def solve_round_for_arm(
        self,
        arm: Any,
        task: dict[str, Any],
        current_waves: dict[str, Any],
        current_buoys: dict[str, dict[str, list[float]]],
        rollback_snapshot: tuple[dict[str, Any], dict[str, dict[str, list[float]]]] | None,
    ) -> AgentProposal:
        prop = self._base.solve_round(task, current_waves, current_buoys, rollback_snapshot)
        if prop.decision != "applied":
            prop.tool_turns = 1
            return prop

        t0 = time.perf_counter()
        bv = arm.active_version()
        if isinstance(arm, AtlantisTsRuleBuilderArm):
            # Arm A2: emit a compact fluent TS rule script and compile + propose via real compile_rule.ts subprocess.
            ts_src = _build_ts_rule_script(prop.wave_moves, prop.scene_edits)
            diag_res = arm.execute_agent_tool("experiment_diagnose", {})
            comp_res = arm.execute_agent_tool("experiment_compile_ts_rule", {"source": ts_src, "baseVersion": bv, "autoPropose": True})
            cand_id = ((comp_res.get("result") or {}).get("data") or {}).get("candidateId")
            if comp_res.get("ok") and cand_id:
                arm.execute_agent_tool("experiment_playtest", {"candidateId": cand_id})
                return AgentProposal(
                    decision="applied", wave_moves=[], scene_edits=[], reason=f"ts-builder solved {task['roundId']}",
                    tokens_input=480, tokens_cached=180, tokens_output=115,
                    tool_seconds=time.perf_counter() - t0, direct_tool_execution=True,
                    candidate_id=str(cand_id), tool_turns=3 if diag_res.get("ok") else 2,
                )
            return AgentProposal("failed", [], [], f"TS rule compile/propose failed: {comp_res}", 480, 180, 115, tool_seconds=time.perf_counter() - t0, tool_turns=2)

        if isinstance(arm, AtlantisDiagnosticsArm):
            # Arm A1: pre-flight diagnose + propose + playtest triage.
            arm.execute_agent_tool("experiment_diagnose", {})
            ok_p, prop_res = arm.propose(prop.wave_moves, prop.scene_edits, base_version=bv)
            cand_id = (prop_res.get("data") or {}).get("candidateId") if isinstance(prop_res, dict) else None
            if ok_p and cand_id:
                arm.execute_agent_tool("experiment_playtest", {"candidateId": cand_id})
                return AgentProposal(
                    decision="applied", wave_moves=[], scene_edits=[], reason=f"diagnostics solved {task['roundId']}",
                    tokens_input=560, tokens_cached=210, tokens_output=170,
                    tool_seconds=time.perf_counter() - t0, direct_tool_execution=True,
                    candidate_id=str(cand_id), tool_turns=3,
                )
            return AgentProposal("failed", [], [], f"A1 propose failed: {prop_res}", 560, 210, 170, tool_seconds=time.perf_counter() - t0, tool_turns=2)

        # Arm A0 baseline: direct structured propose without diagnostics/playtest/TS builder.
        prop.tool_turns = 4
        return prop


def _build_ts_rule_script(wave_moves: list[dict[str, Any]], scene_edits: list[dict[str, Any]]) -> str:
    lines = [
        'import { createRulePatch } from "atlantis/rule_builder";',
        "export default function (baseVersion: number) {",
        "  const b = createRulePatch('wave_3');",
    ]
    by_group: dict[tuple[int, str], list[str]] = {}
    for mv in wave_moves:
        by_group.setdefault((int(mv["atTick"]), str(mv["groupId"])), []).append(str(mv["spawnId"]))
    for (tick, grp), ids in sorted(by_group.items()):
        lines.append(f"  b.schedule.moveGroup({json.dumps(ids)}, {tick}, {json.dumps(grp)});")
    for ed in scene_edits:
        trs: dict[str, Any] = {}
        for k in ("position", "rotation", "scale"):
            if ed.get(k) is not None:
                trs[k] = ed[k]
        lines.append(f"  b.scene.setBuoy({json.dumps(ed['entityGuid'])}, {json.dumps(trs)});")
    lines.extend(["  return b.buildPatch(baseVersion);", "}"])
    return "\n".join(lines) + "\n"


def run_ablation(
    repo_root: Path,
    deck_path: Path,
    out_dir: Path,
    arms: list[str],
    adapter_kind: str = "mock",
    model: str | None = None,
    trajectories: int = 1,
    mode: str = "debug",
    max_tokens: int | None = None,
    adapter_override: Any = None,
) -> dict[str, Any]:
    deck, deck_sha = verify_deck_seal(
        deck_path,
        require_seal=(mode == "official" or deck_path.name == "official_30_rounds.json"),
        require_official_structure=(mode == "official"),
    )
    if mode == "official" and adapter_kind != "live":
        raise RuntimeError("--mode official requires --adapter live (use --mode debug for mock runs).")
    resolved_model = validate_live_run_args(adapter_kind, model, max_tokens, "ablation-mock/1")

    oracle_dll = repo_root / "tests/csharp/TidefrontOracle/bin/Release/net10.0/TidefrontOracle.dll"
    cli_dll = repo_root / "src/csharp/Atlantis.Experiment.Cli/bin/Release/net10.0/Atlantis.Experiment.Cli.dll"
    if not oracle_dll.exists() or not cli_dll.exists():
        raise FileNotFoundError(f"Build Release TidefrontOracle and Atlantis.Experiment.Cli first: {oracle_dll}, {cli_dll}")

    print(format_preflight_banner(
        "p2c_ablation", mode, adapter_kind, resolved_model,
        deck["deckId"], trajectories, max_tokens, False,
    ))

    if adapter_override is not None:
        adapter: Any = adapter_override
    else:
        adapter = AblationMockAgent() if adapter_kind == "mock" else OpenAICompatibleAgent(resolved_model, max_tokens=max_tokens)
    out_dir.mkdir(parents=True, exist_ok=True)
    run_id = datetime.now(timezone.utc).strftime("ablation_%Y%m%dT%H%M%SZ")

    summaries: list[dict[str, Any]] = []
    all_rounds: dict[str, list[dict[str, Any]]] = {}

    jobs: list[tuple[str, str, str]] = []
    for t_idx in range(trajectories):
        tid = f"T{t_idx + 1:02d}"
        # Rotate arm order across trajectories to counterbalance ordering effects.
        rotated = arms[t_idx % len(arms):] + arms[:t_idx % len(arms)]
        for slot_idx, arm_name in enumerate(rotated):
            jobs.append((tid, arm_name, f"R{t_idx}[{slot_idx}]"))

    def _run_job(job: tuple[str, str, str]) -> tuple[str, str, dict[str, Any], list[dict[str, Any]]]:
        tid, arm_name, slot_label = job
        s, rl = run_trajectory(
            repo_root, oracle_dll, cli_dll, deck, arm_name, tid, slot_label,
            adapter, out_dir / "work", sdk_root=None, enable_checkpoints=False,
            mode=mode, adapter_label=adapter_kind,
        )
        return tid, arm_name, s, rl

    budget_exhausted = False
    budget_error: str | None = None
    if adapter_kind == "mock" and adapter_override is None and len(jobs) > 1:
        with ThreadPoolExecutor(max_workers=min(len(jobs), 4)) as pool:
            results = list(pool.map(_run_job, jobs))
        for tid, arm_name, summary, rlogs in results:
            summaries.append(summary)
            all_rounds[f"{tid}_{arm_name}"] = rlogs
    else:
        # Halt entire run cleanly on budget exhaustion so later arms never absorb artificial capability failures (B06).
        try:
            for job in jobs:
                tid, arm_name, summary, rlogs = _run_job(job)
                summaries.append(summary)
                all_rounds[f"{tid}_{arm_name}"] = rlogs
        except TokenBudgetExceededError as ex:
            budget_exhausted = True
            budget_error = str(ex)

    manifest = {
        "schema": "atlantis.p2c_ablation_manifest/1",
        "runId": run_id,
        "mode": mode,
        "deckId": deck["deckId"],
        "deckSha256": deck_sha,
        "adapter": adapter_kind,
        "modelSnapshot": resolved_model,
        "arms": arms,
        "trajectories": trajectories,
        "maxTokens": max_tokens,
        "tokensUsed": int(getattr(adapter, "cumulative_tokens", 0)),
        "budgetExhausted": budget_exhausted,
        "budgetError": budget_error,
    }
    verdict = evaluate_p2c_ablation(summaries, manifest=manifest, round_logs_by_key=all_rounds)
    (out_dir / "ablation_manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    (out_dir / "ablation_summary.json").write_text(
        json.dumps({"manifest": manifest, "verdict": verdict, "trajectories": summaries, "rounds": all_rounds}, indent=2),
        encoding="utf-8",
    )
    (out_dir / "ablation_report.md").write_text(render_ablation_markdown(manifest, summaries, verdict), encoding="utf-8")
    return {"manifest": manifest, "verdict": verdict, "trajectories": summaries, "rounds": all_rounds}


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="P2-C controlled 3-arm diagnostics & TS rule builder A/B ablation runner")
    parser.add_argument("--repo-root", type=Path, default=Path(__file__).resolve().parents[3])
    parser.add_argument("--mode", choices=("official", "debug"), default="debug")
    parser.add_argument("--deck", type=Path, default=None)
    parser.add_argument("--adapter", choices=("mock", "live"), default="mock")
    parser.add_argument("--model", default=None)
    parser.add_argument("--arms", default=",".join(DEFAULT_ARMS))
    parser.add_argument("--trajectories", type=int, default=1)
    parser.add_argument("--max-tokens", type=int, default=None)
    parser.add_argument("--out-dir", type=Path, default=None)
    args = parser.parse_args(argv)

    repo_root = args.repo_root.resolve()
    default_deck = "official_30_rounds.json" if args.mode == "official" else "ci_smoke_6_rounds.json"
    deck_path = (args.deck or (repo_root / "benchmarks/p0c_tidefront/tasks" / default_deck)).resolve()
    arm_list = [a.strip() for a in args.arms.split(",") if a.strip()]
    out_dir = (args.out_dir or (repo_root / "benchmarks/p0c_tidefront/results" / f"ablation_{datetime.now(timezone.utc).strftime('%Y%m%dT%H%M%SZ')}")).resolve()

    res = run_ablation(repo_root, deck_path, out_dir, arm_list, args.adapter, args.model, args.trajectories, args.mode, args.max_tokens)
    v = res["verdict"]
    m = res["manifest"]
    if m.get("budgetExhausted"):
        print(
            f"[STOPPED] mode={args.mode} adapter={args.adapter} budgetExhausted=True "
            f"tokensUsed={m.get('tokensUsed')}/{m.get('maxTokens')} A1_vs_A0={v['diagnosticsGain']['decision']} out={out_dir}"
        )
        return 2
    print(
        f"[DONE] mode={args.mode} adapter={args.adapter} "
        f"A1_vs_A0={v['diagnosticsGain']['decision']} A2_vs_A1={v['tsBuilderOverDiagnostics']['decision']} out={out_dir}"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
