"""Pre-registered P2-C A/B ablation evaluator implementing ADR 0362 D5 Go/No-Go evidence gates (Spec 0357 R3 / ADR 0391 D3)."""
from __future__ import annotations

import statistics
from typing import Any

NET_GAIN_THRESHOLD_PCT = 15.0


def evaluate_ablation_pair(
    summaries: list[dict[str, Any]],
    control_arm: str,
    treatment_arm: str,
    adopt_verdict: str,
    manifest: dict[str, Any] | None = None,
    round_logs_by_key: dict[str, list[dict[str, Any]]] | None = None,
) -> dict[str, Any]:
    ctrl_map: dict[str, dict[str, Any]] = {}
    treat_map: dict[str, dict[str, Any]] = {}
    for s in summaries:
        tid = s.get("trajectoryId")
        arm = s.get("arm")
        if not tid:
            continue
        if arm == control_arm:
            ctrl_map[tid] = s
        elif arm == treatment_arm:
            treat_map[tid] = s

    paired_ids = sorted(set(ctrl_map.keys()) & set(treat_map.keys()))
    paired_c = [ctrl_map[tid] for tid in paired_ids]
    paired_t = [treat_map[tid] for tid in paired_ids]
    n_paired = len(paired_ids)

    is_formal_live = True
    if manifest is not None:
        is_formal_live = manifest.get("adapter") == "live" and manifest.get("mode", "official") == "official"
    elif any(s.get("adapter") == "mock" or s.get("mode") in ("calibration", "debug") for s in paired_c + paired_t):
        is_formal_live = False

    def cost_per_verified(item: dict[str, Any]) -> float:
        pe = item.get("primaryEndpoint", {})
        if pe.get("valueSecondsPerVerifiedTask") is not None:
            return float(pe["valueSecondsPerVerifiedTask"])
        sec = item.get("secondaryMetrics", {})
        verified = int(sec.get("completionRate", {}).get("verifiedSuccesses", 0))
        wall = float(item.get("totalDeliveryWallSeconds", 0.0))
        return (wall / verified) if verified > 0 else float("inf")

    def tokens_per_verified(item: dict[str, Any]) -> float:
        v = item.get("secondaryMetrics", {}).get("tokenUsage", {}).get("totalPerVerifiedTask")
        return float(v) if v is not None else float("inf")

    def mean_tool_turns(arm_name: str, tids: list[str]) -> float:
        if not round_logs_by_key:
            return 0.0
        vals: list[float] = []
        for tid in tids:
            logs = round_logs_by_key.get(f"{tid}_{arm_name}") or []
            verified = [r for r in logs if r.get("verifiedPass")]
            if verified:
                vals.append(sum(int(r.get("toolTurns", 0)) for r in verified) / len(verified))
        return round(statistics.mean(vals), 3) if vals else 0.0

    med_cost_c = statistics.median([cost_per_verified(x) for x in paired_c]) if paired_c else None
    med_cost_t = statistics.median([cost_per_verified(x) for x in paired_t]) if paired_t else None
    med_tok_c = statistics.median([tokens_per_verified(x) for x in paired_c]) if paired_c else None
    med_tok_t = statistics.median([tokens_per_verified(x) for x in paired_t]) if paired_t else None

    comp_c = statistics.mean([x["secondaryMetrics"]["completionRate"]["ratio"] for x in paired_c]) if paired_c else 0.0
    comp_t = statistics.mean([x["secondaryMetrics"]["completionRate"]["ratio"] for x in paired_t]) if paired_t else 0.0
    landed_t = sum(int(x["secondaryMetrics"]["protectedStateMisEdits"]["landedRegressions"]) for x in paired_t)

    turns_c = mean_tool_turns(control_arm, paired_ids)
    turns_t = mean_tool_turns(treatment_arm, paired_ids)

    cost_delta_pct: float | None = None
    if med_cost_c is not None and med_cost_t is not None and med_cost_c > 0 and med_cost_c != float("inf"):
        cost_delta_pct = -100.0 if med_cost_t == float("inf") else ((med_cost_c - med_cost_t) / med_cost_c * 100.0)

    token_delta_pct: float | None = None
    if med_tok_c is not None and med_tok_t is not None and med_tok_c > 0 and med_tok_c != float("inf"):
        token_delta_pct = -100.0 if med_tok_t == float("inf") else ((med_tok_c - med_tok_t) / med_tok_c * 100.0)

    # Enforce strict 5-branch ADR 0362 D5 gate: zero quality regression + live N>=3 + >=15% net cost/token gain.
    if not is_formal_live:
        decision = "DRY_RUN_ONLY"
    elif landed_t > 0 or comp_t < comp_c:
        decision = "NO_GO_QUALITY_REGRESSION"
    elif n_paired < 3:
        decision = "INCONCLUSIVE_EXPLORATORY"
    elif (
        (cost_delta_pct is not None and cost_delta_pct >= NET_GAIN_THRESHOLD_PCT)
        or (
            token_delta_pct is not None
            and token_delta_pct >= NET_GAIN_THRESHOLD_PCT
            and cost_delta_pct is not None
            and cost_delta_pct >= 0.0
        )
    ):
        decision = adopt_verdict
    else:
        decision = "DEFER_NO_NET_GAIN"

    return {
        "controlArm": control_arm,
        "treatmentArm": treatment_arm,
        "decision": decision,
        "pairedTrajectoryCount": n_paired,
        "pairedTrajectoryIds": paired_ids,
        "controlMedianCostSeconds": None if med_cost_c in (None, float("inf")) else round(med_cost_c, 4),
        "treatmentMedianCostSeconds": None if med_cost_t in (None, float("inf")) else round(med_cost_t, 4),
        "costDeltaPercent": round(cost_delta_pct, 2) if cost_delta_pct is not None else None,
        "controlMedianTokensPerVerified": None if med_tok_c in (None, float("inf")) else round(med_tok_c, 2),
        "treatmentMedianTokensPerVerified": None if med_tok_t in (None, float("inf")) else round(med_tok_t, 2),
        "tokenDeltaPercent": round(token_delta_pct, 2) if token_delta_pct is not None else None,
        "controlMeanToolTurns": turns_c,
        "treatmentMeanToolTurns": turns_t,
        "toolTurnDelta": round(turns_t - turns_c, 3),
        "controlCompletionRate": round(comp_c, 4),
        "treatmentCompletionRate": round(comp_t, 4),
        "completionRateDelta": round(comp_t - comp_c, 4),
        "treatmentLandedProtectedRegressions": landed_t,
    }


def evaluate_p2c_ablation(
    summaries: list[dict[str, Any]],
    manifest: dict[str, Any] | None = None,
    round_logs_by_key: dict[str, list[dict[str, Any]]] | None = None,
) -> dict[str, Any]:
    return {
        "schema": "atlantis.p2c_ablation_verdict/1",
        "diagnosticsGain": evaluate_ablation_pair(
            summaries, "atlantis_structured", "atlantis_diagnostics", "ADOPT_DIAGNOSTICS", manifest, round_logs_by_key
        ),
        "tsBuilderOverDiagnostics": evaluate_ablation_pair(
            summaries, "atlantis_diagnostics", "atlantis_ts_builder", "ADOPT_TS_BUILDER", manifest, round_logs_by_key
        ),
        "tsBuilderOverBaseline": evaluate_ablation_pair(
            summaries, "atlantis_structured", "atlantis_ts_builder", "ADOPT_TS_BUILDER", manifest, round_logs_by_key
        ),
    }


def render_ablation_markdown(manifest: dict[str, Any], summaries: list[dict[str, Any]], verdict: dict[str, Any]) -> str:
    lines = [
        f"# P2-C Controlled A/B Ablation Report (`{manifest.get('deckId', 'unknown')}`)",
        "",
        f"- **Run ID:** `{manifest.get('runId')}` | **Mode:** `{manifest.get('mode')}` | **Adapter:** `{manifest.get('adapter')}` | **Model:** `{manifest.get('modelSnapshot')}`",
        f"- **Deck SHA-256:** `{manifest.get('deckSha256')}` | **Max Tokens Budget:** `{manifest.get('maxTokens')}`",
        "",
        "## ADR 0362 D5 Pairwise Gate Verdicts",
        "",
        "| Comparison | Decision | N | Wall Cost Delta | Token Delta | Tool Turn Delta | Completion Delta | Landed Protected |",
        "|---|---|---:|---:|---:|---:|---:|---:|",
    ]
    for label, key in (
        ("Diagnostics Gain (`A1 vs A0`)", "diagnosticsGain"),
        ("TS Builder vs Diagnostics (`A2 vs A1`)", "tsBuilderOverDiagnostics"),
        ("TS Builder vs Baseline (`A2 vs A0`)", "tsBuilderOverBaseline"),
    ):
        g = verdict[key]
        lines.append(
            f"| {label} | **{g['decision']}** | {g['pairedTrajectoryCount']} | {g['costDeltaPercent']}% | "
            f"{g['tokenDeltaPercent']}% | {g['toolTurnDelta']:+.2f} | {g['completionRateDelta']:+.4f} | {g['treatmentLandedProtectedRegressions']} |"
        )
    lines.extend([
        "",
        "## Trajectory Details",
        "",
        "| Trajectory | Arm | Verified | Wall (s) | Tokens/Verified | Landed Protected |",
        "|---|---|---|---:|---:|---:|",
    ])
    for s in summaries:
        sec = s["secondaryMetrics"]
        cr = sec["completionRate"]
        lines.append(
            f"| {s['trajectoryId']} | `{s['arm']}` | {cr['verifiedSuccesses']}/{cr['totalRounds']} | "
            f"{s['totalDeliveryWallSeconds']:.3f} | {sec['tokenUsage']['totalPerVerifiedTask']} | "
            f"{sec['protectedStateMisEdits']['landedRegressions']} |"
        )
    return "\n".join(lines) + "\n"
