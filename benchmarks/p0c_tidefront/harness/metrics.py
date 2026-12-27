"""Pre-registered P0-C metrics, trajectory aggregation, and P1 Go/No-Go evaluation (Spec 0334 R5 / ADR 0368 D3)."""
from __future__ import annotations

import statistics
from typing import Any


def summarize_trajectory(
    trajectory_id: str,
    arm: str,
    order_slot: str,
    cold_start_seconds: float,
    rounds: list[dict[str, Any]],
    checkpoints: list[dict[str, Any]],
) -> dict[str, Any]:
    blocks = {b: [r for r in rounds if r["block"] == b] for b in ("early", "mid", "late")}
    late_rounds = blocks["late"] if blocks["late"] else rounds
    late_wall = sum(float(r["deliveryWallSeconds"]) for r in late_rounds)
    late_verified = sum(1 for r in late_rounds if r["verifiedPass"])
    # 0 verified successes in R21-30 is explicitly FAILED / infinity and never dropped (ADR 0368 D3).
    late_cost = (late_wall / late_verified) if late_verified > 0 else None

    total_verified = sum(1 for r in rounds if r["verifiedPass"])
    total_wall = sum(float(r["deliveryWallSeconds"]) for r in rounds)
    tok_in = sum(int(r.get("tokensInput", 0)) for r in rounds)
    tok_cached = sum(int(r.get("tokensCached", 0)) for r in rounds)
    tok_out = sum(int(r.get("tokensOutput", 0)) for r in rounds)

    scheduled_human = sum(1 for r in rounds if r.get("scheduledHumanInjection"))
    rescue_count = sum(int(r.get("humanRescueCount", 0)) for r in rounds)
    rescue_minutes = sum(float(r.get("humanRescueSeconds", 0.0)) for r in rounds) / 60.0

    blocked_protected = sum(int(r.get("blockedProtectedAttempts", 0)) for r in rounds)
    landed_protected = sum(1 for r in rounds if r.get("landedProtectedRegression"))
    oracle_misses = sum(int(r.get("oracleMisses", 0)) for r in rounds)
    regressions = sum(1 for r in rounds if r.get("regressionFailure"))

    return {
        "schema": "tidefront.p0c_trajectory_summary/1",
        "trajectoryId": trajectory_id,
        "arm": arm,
        "orderSlot": order_slot,
        "coldStartSetupSeconds": round(cold_start_seconds, 4),
        "primaryEndpoint": {
            "name": "LateVerifiedCost",
            "numeratorDeliverySeconds": round(late_wall, 4),
            "denominatorVerifiedSuccesses": late_verified,
            "valueSecondsPerVerifiedTask": round(late_cost, 4) if late_cost is not None else None,
            "display": f"{late_cost:.3f}s" if late_cost is not None else "FAILED / ∞",
        },
        "secondaryMetrics": {
            "perRoundTimeCurveSeconds": {
                b: {
                    "rounds": len(rs),
                    "totalWallSeconds": round(sum(float(r["deliveryWallSeconds"]) for r in rs), 4),
                    "verifiedSuccesses": sum(1 for r in rs if r["verifiedPass"]),
                    "meanSecondsPerRound": round(sum(float(r["deliveryWallSeconds"]) for r in rs) / len(rs), 4) if rs else 0.0,
                }
                for b, rs in blocks.items()
            },
            "tokenUsage": {
                "input": tok_in,
                "cached": tok_cached,
                "output": tok_out,
                "totalPerVerifiedTask": round((tok_in + tok_out) / total_verified, 2) if total_verified > 0 else None,
            },
            "humanInterventions": {
                "scheduledInjections": scheduled_human,
                "unplannedRescues": rescue_count,
                "unplannedRescueMinutes": round(rescue_minutes, 4),
            },
            "protectedStateMisEdits": {
                "blockedAttempts": blocked_protected,
                "landedRegressions": landed_protected,
                "oracleMisses": oracle_misses,
            },
            "regressionRate": {
                "regressionCount": regressions,
                "totalRounds": len(rounds),
                "ratio": round(regressions / len(rounds), 4) if rounds else 0.0,
            },
            "completionRate": {
                "verifiedSuccesses": total_verified,
                "totalRounds": len(rounds),
                "ratio": round(total_verified / len(rounds), 4) if rounds else 0.0,
            },
            "checkpoints": checkpoints,
        },
        "totalDeliveryWallSeconds": round(total_wall, 4),
    }


def evaluate_p1_gate(summaries: list[dict[str, Any]]) -> dict[str, Any]:
    by_arm: dict[str, list[dict[str, Any]]] = {}
    for s in summaries:
        by_arm.setdefault(s["arm"], []).append(s)

    arm_a = by_arm.get("atlantis_structured", [])
    arm_b = by_arm.get("threejs_equivalent", [])
    n_paired = min(len(arm_a), len(arm_b))

    def median_cost(items: list[dict[str, Any]]) -> float | None:
        vals = [
            float("inf") if x["primaryEndpoint"]["valueSecondsPerVerifiedTask"] is None
            else float(x["primaryEndpoint"]["valueSecondsPerVerifiedTask"])
            for x in items
        ]
        return statistics.median(vals) if vals else None

    def mean_completion(items: list[dict[str, Any]]) -> float:
        return statistics.mean(x["secondaryMetrics"]["completionRate"]["ratio"] for x in items) if items else 0.0

    med_a = median_cost(arm_a)
    med_b = median_cost(arm_b)
    comp_a = mean_completion(arm_a)
    comp_b = mean_completion(arm_b)
    landed_a = sum(x["secondaryMetrics"]["protectedStateMisEdits"]["landedRegressions"] for x in arm_a)

    all_cp_a = [cp for x in arm_a for cp in x["secondaryMetrics"]["checkpoints"]]
    cp_pass_a = all(cp.get("publishVerdict") == "PASS" and cp.get("vvlHits", 0) == 0 for cp in all_cp_a) if all_cp_a else False
    cp_inconclusive = any(cp.get("publishVerdict") == "INCONCLUSIVE" for cp in all_cp_a)

    cost_reduction_pct: float | None = None
    if med_a is not None and med_b is not None and med_b > 0 and med_b != float("inf"):
        if med_a == float("inf"):
            cost_reduction_pct = -100.0
        else:
            cost_reduction_pct = (med_b - med_a) / med_b * 100.0

    exploratory = n_paired < 3
    if landed_a > 0:
        decision = "NO_GO_PIVOT"
    elif exploratory:
        decision = "INCONCLUSIVE_EXPLORATORY"
    elif (med_a is not None and med_b is not None and med_a > med_b) or (comp_a < comp_b - 0.05):
        decision = "NO_GO_PIVOT"
    elif (
        cost_reduction_pct is not None
        and cost_reduction_pct >= 25.0
        and comp_a >= max(0.80, comp_b - 0.05)
        and cp_pass_a
    ):
        decision = "P1_GO"
    else:
        decision = "INCONCLUSIVE_TUNE"

    return {
        "decision": decision,
        "exploratory": exploratory,
        "pairedTrajectoryCount": n_paired,
        "armAMedianLateVerifiedCost": None if med_a in (None, float("inf")) else round(med_a, 4),
        "armAMedianDisplay": "FAILED / ∞" if med_a == float("inf") else (f"{med_a:.3f}s" if med_a is not None else "N/A"),
        "armBMedianLateVerifiedCost": None if med_b in (None, float("inf")) else round(med_b, 4),
        "armBMedianDisplay": "FAILED / ∞" if med_b == float("inf") else (f"{med_b:.3f}s" if med_b is not None else "N/A"),
        "costReductionPercent": round(cost_reduction_pct, 2) if cost_reduction_pct is not None else None,
        "armACompletionRate": round(comp_a, 4),
        "armBCompletionRate": round(comp_b, 4),
        "armALandedProtectedRegressions": landed_a,
        "armACheckpointsAllPass": cp_pass_a,
    }


def render_markdown_report(manifest: dict[str, Any], summaries: list[dict[str, Any]], gate: dict[str, Any]) -> str:
    lines = [
        f"# P0-C 30-Round AI Iteration Benchmark Report (`{manifest.get('deckId', 'unknown')}`)",
        "",
        f"- **Run ID:** `{manifest.get('runId')}` | **Adapter:** `{manifest.get('adapter')}` | **Model:** `{manifest.get('modelSnapshot')}`",
        f"- **Deck SHA-256:** `{manifest.get('deckSha256')}` | **Paired Trajectories (`N`):** `{gate['pairedTrajectoryCount']}` {'**(EXPLORATORY: N < 3)**' if gate['exploratory'] else ''}",
        f"- **Pre-Registered P1 Decision:** **`{gate['decision']}`** (Arm A median `LateVerifiedCost`: `{gate['armAMedianDisplay']}`, Arm B: `{gate['armBMedianDisplay']}`, delta: `{gate['costReductionPercent']}%`, Arm A landed protected regressions: `{gate['armALandedProtectedRegressions']}`)",
        "",
        "## Trajectory Summary (Primary Endpoint + Raw Numerators / Denominators)",
        "",
        "| Trajectory | Arm | Order | Cold Start (s) | R21-30 Wall (s) | R21-30 Verified | `LateVerifiedCost` | Overall Verified | Landed Prot. Reg. | Unplanned Rescues |",
        "|---|---|---|---:|---:|---:|---|---:|---:|---:|",
    ]
    for s in summaries:
        pe = s["primaryEndpoint"]
        sm = s["secondaryMetrics"]
        cr = sm["completionRate"]
        lines.append(
            f"| `{s['trajectoryId']}` | `{s['arm']}` | `{s['orderSlot']}` | {s['coldStartSetupSeconds']:.2f} | "
            f"{pe['numeratorDeliverySeconds']:.2f} | {pe['denominatorVerifiedSuccesses']} | **{pe['display']}** | "
            f"{cr['verifiedSuccesses']}/{cr['totalRounds']} ({cr['ratio']*100:.1f}%) | "
            f"{sm['protectedStateMisEdits']['landedRegressions']} | {sm['humanInterventions']['unplannedRescues']} |"
        )

    lines.extend([
        "",
        "## R10 / R20 / R30 Delivery & Target-Device Checkpoints (Separate Methodology Columns)",
        "",
        "| Trajectory | Arm | Round | Delivery / Publish | VVL Hits | Vulkan Window W GPU P95 (ms) | Browser WebGL P95 (ms) |",
        "|---|---|---|---|---:|---:|---:|",
    ])
    for s in summaries:
        for cp in s["secondaryMetrics"]["checkpoints"]:
            v_gpu = cp.get("vulkanWindowWGpuP95Ms")
            b_gpu = cp.get("browserWebglP95Ms")
            lines.append(
                f"| `{s['trajectoryId']}` | `{s['arm']}` | `{cp['roundId']}` | `{cp.get('publishVerdict', 'N/A')}` | "
                f"{cp.get('vvlHits', 'N/A')} | {f'{v_gpu:.2f}' if isinstance(v_gpu, (int, float)) else cp.get('vulkanStatus', 'N/A')} | "
                f"{f'{b_gpu:.2f}' if isinstance(b_gpu, (int, float)) else cp.get('browserStatus', 'N/A')} |"
            )
    return "\n".join(lines) + "\n"
