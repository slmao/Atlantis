"""Pre-registered P0-C metrics, strict paired trajectory eligibility, and P1 Go/No-Go gate (Blocker 05 / Major 04-05)."""
from __future__ import annotations

import statistics
from typing import Any

REQUIRED_ATLANTIS_CHECKPOINTS = frozenset({"R10", "R20", "R30"})


def summarize_trajectory(
    trajectory_id: str,
    arm: str,
    order_slot: str,
    cold_start_seconds: float,
    rounds: list[dict[str, Any]],
    checkpoints: list[dict[str, Any]],
    deck_id: str = "official_30_rounds",
    adapter: str = "live",
    mode: str = "official",
) -> dict[str, Any]:
    blocks = {b: [r for r in rounds if r["block"] == b] for b in ("early", "mid", "late")}
    late_rounds = blocks["late"]
    expected_ids = [f"R{i:02d}" for i in range(1, 31)]
    round_ids = [r.get("roundId") for r in rounds]
    has_full_blocks = (
        round_ids == expected_ids
        and len(blocks["early"]) == 10
        and len(blocks["mid"]) == 10
        and len(blocks["late"]) == 10
    )

    # Never fall back to all rounds when late block is missing (Major 05).
    if not late_rounds:
        late_wall = 0.0
        late_verified = 0
        late_cost = None
        late_display = "INELIGIBLE (missing late block)"
    else:
        late_wall = sum(float(r["deliveryWallSeconds"]) for r in late_rounds)
        late_verified = sum(1 for r in late_rounds if r["verifiedPass"])
        late_cost = (late_wall / late_verified) if late_verified > 0 else None
        late_display = f"{late_cost:.3f}s" if late_cost is not None else "FAILED / ∞"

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
    miss_values = [r.get("oracleMisses") for r in rounds if r.get("oracleMisses") is not None]
    oracle_misses: int | None = sum(int(x) for x in miss_values) if miss_values else None
    regressions = sum(1 for r in rounds if r.get("regressionFailure"))

    return {
        "schema": "tidefront.p0c_trajectory_summary/1",
        "trajectoryId": trajectory_id,
        "arm": arm,
        "orderSlot": order_slot,
        "deckId": deck_id,
        "adapter": adapter,
        "mode": mode,
        "full30RoundStructure": has_full_blocks,
        "distinctRoundCount": len(set(round_ids)),
        "coldStartSetupSeconds": round(cold_start_seconds, 4),
        "primaryEndpoint": {
            "name": "LateVerifiedCost",
            "numeratorDeliverySeconds": round(late_wall, 4),
            "denominatorVerifiedSuccesses": late_verified,
            "valueSecondsPerVerifiedTask": round(late_cost, 4) if late_cost is not None else None,
            "display": late_display,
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
            "timingBreakdownSeconds": {
                "modelSeconds": round(sum(float(r.get("modelSeconds", 0.0)) for r in rounds), 4),
                "toolSeconds": round(sum(float(r.get("toolSeconds", 0.0)) for r in rounds), 4),
                "verifySeconds": round(sum(float(r.get("verifySeconds", 0.0)) for r in rounds), 4),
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


def _trajectory_has_all_atlantis_checkpoints(summary: dict[str, Any]) -> bool:
    cps = summary.get("secondaryMetrics", {}).get("checkpoints") or []
    by_round: dict[str, dict[str, Any]] = {}
    for cp in cps:
        rid = cp.get("roundId")
        if rid in by_round:
            return False  # Duplicate checkpoint for the same round is invalid.
        by_round[rid] = cp
    if not REQUIRED_ATLANTIS_CHECKPOINTS.issubset(by_round.keys()):
        return False
    for rid in REQUIRED_ATLANTIS_CHECKPOINTS:
        cp = by_round[rid]
        vvl = cp.get("vvlHits")
        if cp.get("publishVerdict") != "PASS":
            return False
        # Require explicit integer vvlHits == 0 (never default missing vvlHits to 0, Blocker 05).
        if not isinstance(vvl, int) or isinstance(vvl, bool) or vvl != 0:
            return False
    return True


def evaluate_p1_gate(
    summaries: list[dict[str, Any]],
    manifest: dict[str, Any] | None = None,
) -> dict[str, Any]:
    arm_a_map: dict[str, dict[str, Any]] = {}
    arm_b_map: dict[str, dict[str, Any]] = {}
    duplicate_ids = False

    for s in summaries:
        tid = s.get("trajectoryId")
        arm = s.get("arm")
        if not tid:
            continue
        if arm == "atlantis_structured":
            if tid in arm_a_map:
                duplicate_ids = True
            arm_a_map[tid] = s
        elif arm == "threejs_equivalent":
            if tid in arm_b_map:
                duplicate_ids = True
            arm_b_map[tid] = s

    # Strict 1:1 inner join on trajectoryId; track unpaired trajectories so incomplete pairs cannot silently pass (M03).
    paired_ids = sorted(set(arm_a_map.keys()) & set(arm_b_map.keys()))
    unpaired_a = sorted(set(arm_a_map.keys()) - set(arm_b_map.keys()))
    unpaired_b = sorted(set(arm_b_map.keys()) - set(arm_a_map.keys()))
    excluded = (
        [{"trajectoryId": tid, "arm": "atlantis_structured", "reason": "unpaired_missing_arm_b"} for tid in unpaired_a]
        + [{"trajectoryId": tid, "arm": "threejs_equivalent", "reason": "unpaired_missing_arm_a"} for tid in unpaired_b]
    )
    paired_a = [arm_a_map[tid] for tid in paired_ids]
    paired_b = [arm_b_map[tid] for tid in paired_ids]
    n_paired = len(paired_ids)
    expected_n = manifest.get("trajectories") if manifest is not None else None
    has_unpaired_or_missing = bool(excluded) or (isinstance(expected_n, int) and n_paired != expected_n)

    # Check whether all paired trajectories are complete 30-round official live trajectories.
    all_complete_30 = n_paired > 0 and all(
        s.get("secondaryMetrics", {}).get("completionRate", {}).get("totalRounds", 0) == 30
        and s.get("distinctRoundCount", 30) == 30
        and s.get("full30RoundStructure", False)
        for s in paired_a + paired_b
    )
    is_formal_live = True
    if manifest is not None:
        is_formal_live = (
            manifest.get("adapter") == "live"
            and manifest.get("mode", "official") == "official"
            and manifest.get("deckId") == "official_30_rounds"
        )
    elif any(s.get("adapter") == "mock" or s.get("mode") in ("calibration", "debug") for s in paired_a + paired_b):
        is_formal_live = False

    def median_cost(items: list[dict[str, Any]]) -> float | None:
        vals: list[float] = []
        for x in items:
            pe = x["primaryEndpoint"]
            if pe.get("display", "").startswith("INELIGIBLE"):
                return None
            v = pe.get("valueSecondsPerVerifiedTask")
            vals.append(float("inf") if v is None else float(v))
        return statistics.median(vals) if vals else None

    def mean_completion(items: list[dict[str, Any]]) -> float:
        return statistics.mean(x["secondaryMetrics"]["completionRate"]["ratio"] for x in items) if items else 0.0

    med_a = median_cost(paired_a)
    med_b = median_cost(paired_b)
    comp_a = mean_completion(paired_a)
    comp_b = mean_completion(paired_b)
    landed_a = sum(x["secondaryMetrics"]["protectedStateMisEdits"]["landedRegressions"] for x in arm_a_map.values())
    cp_pass_a = n_paired > 0 and all(_trajectory_has_all_atlantis_checkpoints(x) for x in paired_a)

    cost_reduction_pct: float | None = None
    if med_a is not None and med_b is not None and med_b > 0 and med_b != float("inf"):
        cost_reduction_pct = -100.0 if med_a == float("inf") else ((med_b - med_a) / med_b * 100.0)

    budget_exhausted = bool(manifest is not None and manifest.get("budgetExhausted"))
    exploratory = n_paired < 3
    if not is_formal_live:
        decision = "DRY_RUN_ONLY"
    elif landed_a > 0:
        decision = "NO_GO_PIVOT"
    elif budget_exhausted:
        decision = "INCONCLUSIVE_BUDGET_EXHAUSTED"
    elif duplicate_ids or has_unpaired_or_missing or not all_complete_30:
        decision = "INELIGIBLE_SAMPLE"
    elif exploratory:
        decision = "INCONCLUSIVE_EXPLORATORY"
    elif (med_a is not None and med_b is not None and med_a > med_b) or (comp_a < comp_b - 0.05):
        decision = "NO_GO_PIVOT"
    elif not cp_pass_a:
        decision = "INCONCLUSIVE_CHECKPOINTS"
    elif cost_reduction_pct is not None and cost_reduction_pct >= 25.0 and comp_a >= max(0.80, comp_b - 0.05):
        decision = "P1_GO"
    else:
        decision = "INCONCLUSIVE_TUNE"

    return {
        "decision": decision,
        "formalLiveEligible": is_formal_live and not budget_exhausted and all_complete_30 and not duplicate_ids and not has_unpaired_or_missing,
        "budgetExhausted": budget_exhausted,
        "exploratory": exploratory,
        "pairedTrajectoryCount": n_paired,
        "pairedTrajectoryIds": paired_ids,
        "excludedTrajectories": excluded,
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
        f"- **Run ID:** `{manifest.get('runId')}` | **Mode:** `{manifest.get('mode', 'debug')}` | **Adapter:** `{manifest.get('adapter')}` | **Model:** `{manifest.get('modelSnapshot')}`",
        f"- **Deck SHA-256:** `{manifest.get('deckSha256')}` | **Matched Paired Trajectories (`N`):** `{gate['pairedTrajectoryCount']}` {'**(EXPLORATORY: N < 3)**' if gate['exploratory'] else ''}",
        f"- **Pre-Registered P1 Decision:** **`{gate['decision']}`** (Arm A median `LateVerifiedCost`: `{gate['armAMedianDisplay']}`, Arm B: `{gate['armBMedianDisplay']}`, delta: `{gate['costReductionPercent']}%`, Arm A landed protected regressions: `{gate['armALandedProtectedRegressions']}`, all A R10/R20/R30 checkpoints verified: `{gate['armACheckpointsAllPass']}`)",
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
        "## R10 / R20 / R30 Delivery, Validation Layer & Target-Device Checkpoints (Separate Methodology Columns)",
        "",
        "| Trajectory | Arm | Round | Build / Publish | VVL Status / Hits | Vulkan Tier B2 GPU P95 (ms) | Browser WebGL P95 (ms) |",
        "|---|---|---|---|---|---:|---:|",
    ])
    for s in summaries:
        for cp in s["secondaryMetrics"]["checkpoints"]:
            v_gpu = cp.get("vulkanWindowWGpuP95Ms")
            b_gpu = cp.get("browserWebglP95Ms")
            vvl_disp = cp.get("vvlStatus") or str(cp.get("vvlHits", "N/A"))
            lines.append(
                f"| `{s['trajectoryId']}` | `{s['arm']}` | `{cp['roundId']}` | `{cp.get('publishVerdict', 'N/A')}` | "
                f"{vvl_disp} | {f'{v_gpu:.2f}' if isinstance(v_gpu, (int, float)) else cp.get('vulkanStatus', 'N/A')} | "
                f"{f'{b_gpu:.2f}' if isinstance(b_gpu, (int, float)) else cp.get('browserStatus', 'N/A')} |"
            )
    return "\n".join(lines) + "\n"
