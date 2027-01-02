#!/usr/bin/env python3
"""BR-P3 Windows W1 & Android A1 delivery, paired T/N0/N1 benchmark, soak & closed-loop orchestrator (Spec 0380, ADR 0409)."""
from __future__ import annotations

import argparse
import hashlib
import json
import math
import os
import pathlib
import platform
import re
import shutil
import statistics
import subprocess
import sys
import tempfile
import time
import zipfile
from datetime import datetime, timezone

SCRIPT_DIR = pathlib.Path(__file__).resolve().parent
if str(SCRIPT_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPT_DIR))

import compare_frames  # noqa: E402

EXIT_PASS = 0
EXIT_FAIL = 1
EXIT_USAGE = 2
EXIT_BLOCKED = 3
EXIT_INCOMPARABLE = 5

VVL_ERROR_TOKENS = ("VUID-", "Validation Error", "Validation Warning", "UNASSIGNED-CoreValidation")
VVL_LOADED_TOKENS = ("VK_LAYER_KHRONOS_validation", "validation layer", "Validation layers enabled")


def load_p3_config(path: pathlib.Path) -> dict:
    cfg = json.loads(path.read_text(encoding="utf-8"))
    if cfg.get("schema") != "atlantis.prototype_p3_config/1":
        raise ValueError(f"Unexpected p3_config schema: '{cfg.get('schema')}'.")
    return cfg


def _is_pos_finite(v: object) -> bool:
    try:
        fv = float(v)  # type: ignore[arg-type]
    except (TypeError, ValueError):
        return False
    return math.isfinite(fv) and fv > 0.0


def compute_paired_gain(groups: list[tuple[float, float]], min_improvement_pct: float | None = None) -> dict:
    """Compute per-group paired (base - cand) / base improvements, median, and threshold consistency (Spec 0384 R2 / B5)."""
    if not groups:
        return {
            "groups": 0,
            "rawGroups": [],
            "groupImprovementsPct": [],
            "medianImprovementPct": None,
            "consistentGroups": 0,
            "groupsMeetingThreshold": 0,
            "maxRegressionPct": None,
        }
    improvements: list[float] = []
    for base_val, cand_val in groups:
        if not _is_pos_finite(base_val) or not _is_pos_finite(cand_val):
            raise ValueError(f"Paired values must be positive and finite (got baseline={base_val}, candidate={cand_val}).")
        improvements.append(((float(base_val) - float(cand_val)) / float(base_val)) * 100.0)
    med = statistics.median(improvements)
    consistent = sum(1 for pct in improvements if pct > 0.0)
    thresh = 0.0 if min_improvement_pct is None else float(min_improvement_pct)
    meeting = sum(1 for pct in improvements if pct >= thresh) if min_improvement_pct is not None else consistent
    worst_delta = min(improvements)
    max_reg = max(0.0, -worst_delta)
    return {
        "groups": len(groups),
        "rawGroups": [{"baseline": round(float(a), 6), "candidate": round(float(b), 6)} for a, b in groups],
        "groupImprovementsPct": [round(x, 4) for x in improvements],
        "medianImprovementPct": round(med, 4),
        "consistentGroups": consistent,
        "groupsMeetingThreshold": meeting,
        "maxRegressionPct": round(max_reg, 4),
    }


def evaluate_launch_drift(
    n0_cold_ms: list[float],
    n1_cold_ms: list[float],
    n0_warm_ms: list[float],
    n1_warm_ms: list[float],
    max_regression_pct: float = 5.0,
    min_runs: int = 5,
) -> dict:
    """Evaluate cold & warm launch medians and enforce <= max_regression_pct across >= min_runs samples."""
    errors: list[str] = []
    if len(n0_cold_ms) < min_runs or len(n1_cold_ms) < min_runs:
        errors.append(f"Cold launch requires >= {min_runs} samples per arm (got N0={len(n0_cold_ms)}, N1={len(n1_cold_ms)}).")
    if len(n0_warm_ms) < min_runs or len(n1_warm_ms) < min_runs:
        errors.append(f"Warm launch requires >= {min_runs} samples per arm (got N0={len(n0_warm_ms)}, N1={len(n1_warm_ms)}).")
    if errors:
        return {"ok": False, "errors": errors, "cold": None, "warm": None}

    c0, c1 = statistics.median(n0_cold_ms), statistics.median(n1_cold_ms)
    w0, w1 = statistics.median(n0_warm_ms), statistics.median(n1_warm_ms)
    c_reg = ((c1 - c0) / c0 * 100.0) if c0 > 0.0 else 0.0
    w_reg = ((w1 - w0) / w0 * 100.0) if w0 > 0.0 else 0.0
    if c_reg > max_regression_pct:
        errors.append(f"Cold launch regressed {c_reg:.2f}% > {max_regression_pct:.2f}%.")
    if w_reg > max_regression_pct:
        errors.append(f"Warm launch regressed {w_reg:.2f}% > {max_regression_pct:.2f}%.")
    return {
        "ok": len(errors) == 0,
        "errors": errors,
        "cold": {"n0SamplesMs": n0_cold_ms, "n1SamplesMs": n1_cold_ms, "n0MedianMs": round(c0, 4), "n1MedianMs": round(c1, 4), "regressionPct": round(c_reg, 4)},
        "warm": {"n0SamplesMs": n0_warm_ms, "n1SamplesMs": n1_warm_ms, "n0MedianMs": round(w0, 4), "n1MedianMs": round(w1, 4), "regressionPct": round(w_reg, 4)},
    }


def evaluate_soak_drift(
    samples: list[dict],
    duration_minutes: float,
    required_minutes: float = 30.0,
    max_p95_drift_pct: float = 10.0,
    max_rss_drift_pct: float = 5.0,
    p95_budget_ms: float | None = None,
    p99_budget_ms: float | None = None,
    window_minutes: float = 5.0,
    require_resident: bool = True,
) -> dict:
    """Compare first vs last monotonic soak window P95 & RSS; reject zero/missing/non-resident samples (Spec 0384 R2 / M3)."""
    errors: list[str] = []
    if len(samples) < 2:
        return {
            "ok": False,
            "windowDriftOk": False,
            "fullDurationMet": False,
            "residentSingleProcess": False,
            "durationMinutes": round(duration_minutes, 4),
            "requiredMinutes": required_minutes,
            "sampleCount": len(samples),
            "errors": ["At least 2 soak cycles are required to compare first vs last window."],
        }

    crashes = sum(1 for s in samples if int(s.get("exitCode", 0)) != 0)
    if crashes > 0:
        errors.append(f"Soak observed {crashes} non-zero exits.")

    # Reject zero, negative, or non-finite frameP95Ms/frameP99Ms/peakWorkingSetBytes (M3).
    for idx, s in enumerate(samples):
        if not _is_pos_finite(s.get("frameP95Ms")):
            errors.append(f"Soak sample #{idx + 1} has invalid/non-positive frameP95Ms ({s.get('frameP95Ms')}).")
        if not _is_pos_finite(s.get("frameP99Ms")):
            errors.append(f"Soak sample #{idx + 1} has invalid/non-positive frameP99Ms ({s.get('frameP99Ms')}).")
        if not _is_pos_finite(s.get("peakWorkingSetBytes")):
            errors.append(f"Soak sample #{idx + 1} has invalid/non-positive peakWorkingSetBytes ({s.get('peakWorkingSetBytes')}).")

    resident = all(s.get("residentSingleProcess", False) is True for s in samples)
    if require_resident and not resident:
        errors.append("Soak samples are not from a single-process resident run (residentSingleProcess != true).")

    if errors:
        return {
            "ok": False,
            "windowDriftOk": False,
            "fullDurationMet": duration_minutes + 1e-6 >= required_minutes,
            "residentSingleProcess": resident,
            "durationMinutes": round(duration_minutes, 4),
            "requiredMinutes": required_minutes,
            "sampleCount": len(samples),
            "crashes": crashes,
            "errors": errors,
            "samples": samples,
        }

    # Split first/last windows by monotonic elapsedSec (>= 2*window_minutes) when timestamps exist, else first/last third.
    has_ts = all(_is_pos_finite(s.get("elapsedSec")) for s in samples)
    win_sec = max(1.0, float(window_minutes) * 60.0)
    if has_ts and float(samples[-1]["elapsedSec"]) >= 2.0 * win_sec:
        total_sec = float(samples[-1]["elapsedSec"])
        first_w = [s for s in samples if float(s["elapsedSec"]) <= win_sec] or samples[:1]
        last_w = [s for s in samples if float(s["elapsedSec"]) >= total_sec - win_sec] or samples[-1:]
    else:
        win = max(1, len(samples) // 3)
        first_w = samples[:win]
        last_w = samples[-win:]

    first_p95 = statistics.median(float(s["frameP95Ms"]) for s in first_w)
    last_p95 = statistics.median(float(s["frameP95Ms"]) for s in last_w)
    first_rss = statistics.median(float(s["peakWorkingSetBytes"]) for s in first_w)
    last_rss = statistics.median(float(s["peakWorkingSetBytes"]) for s in last_w)

    p95_drift = (last_p95 - first_p95) / first_p95 * 100.0
    rss_drift = (last_rss - first_rss) / first_rss * 100.0

    if p95_drift > max_p95_drift_pct:
        errors.append(f"Soak P95 drifted +{p95_drift:.2f}% > {max_p95_drift_pct:.2f}%.")
    if rss_drift > max_rss_drift_pct:
        errors.append(f"Soak RSS drifted +{rss_drift:.2f}% > {max_rss_drift_pct:.2f}%.")
    if p95_budget_ms is not None:
        max_p95 = max(float(s["frameP95Ms"]) for s in samples)
        if max_p95 > p95_budget_ms:
            errors.append(f"Soak cycle frameP95Ms {max_p95:.3f}ms exceeded budget {p95_budget_ms:.3f}ms.")
    if p99_budget_ms is not None:
        max_p99 = max(float(s["frameP99Ms"]) for s in samples)
        if max_p99 > p99_budget_ms:
            errors.append(f"Soak cycle frameP99Ms {max_p99:.3f}ms exceeded budget {p99_budget_ms:.3f}ms.")

    window_ok = len(errors) == 0
    full_met = duration_minutes + 1e-6 >= required_minutes
    return {
        "ok": window_ok and full_met,
        "windowDriftOk": window_ok,
        "fullDurationMet": full_met,
        "residentSingleProcess": resident,
        "durationMinutes": round(duration_minutes, 4),
        "requiredMinutes": required_minutes,
        "sampleCount": len(samples),
        "windowSize": len(first_w),
        "firstWindowP95Ms": round(first_p95, 4),
        "lastWindowP95Ms": round(last_p95, 4),
        "p95DriftPct": round(p95_drift, 4),
        "firstWindowRssBytes": int(first_rss),
        "lastWindowRssBytes": int(last_rss),
        "rssDriftPct": round(rss_drift, 4),
        "crashes": crashes,
        "errors": errors,
        "samples": samples,
    }


def check_package_closure(
    pkg_dir: pathlib.Path,
    forbidden_entries: list[str],
    required_rel_paths: list[str],
) -> dict:
    """Verify relocated package has all required runtimeData/cooked/shader files and zero forbidden entries."""
    forbidden_hits: list[str] = []
    missing: list[str] = []
    total_bytes = 0
    file_count = 0

    if not pkg_dir.exists():
        return {"ok": False, "pkgDir": str(pkg_dir), "totalBytes": 0, "fileCount": 0, "forbiddenHits": [], "missing": ["<package_dir_missing>"]}

    for root, dirs, files in os.walk(pkg_dir):
        rel_root = pathlib.Path(root).relative_to(pkg_dir)
        for d in dirs:
            rel_d = (rel_root / d).as_posix()
            for fb in forbidden_entries:
                if fb.lower() == d.lower() or fb.lower() in rel_d.lower():
                    forbidden_hits.append(rel_d)
        for f in files:
            fp = pathlib.Path(root) / f
            rel_f = (rel_root / f).as_posix()
            total_bytes += fp.stat().st_size
            file_count += 1
            for fb in forbidden_entries:
                if fb.lower() == f.lower() or fb.lower() in rel_f.lower():
                    forbidden_hits.append(rel_f)

    for req in required_rel_paths:
        if not (pkg_dir / req).exists():
            missing.append(req)

    return {
        "ok": len(forbidden_hits) == 0 and len(missing) == 0,
        "pkgDir": str(pkg_dir),
        "totalBytes": total_bytes,
        "fileCount": file_count,
        "forbiddenHits": sorted(set(forbidden_hits)),
        "missing": missing,
    }


def check_apk_closure(
    apk_path: pathlib.Path,
    forbidden_entries: list[str],
    required_zip_paths: list[str],
) -> dict:
    """Verify Android APK contains required native/runtimeData entries and zero forbidden entries (Spec 0388 R3)."""
    if not apk_path.is_file():
        return {"ok": False, "apkPath": str(apk_path), "totalBytes": 0, "fileCount": 0, "forbiddenHits": [], "missing": ["<apk_missing>"]}
    forbidden_hits: list[str] = []
    with zipfile.ZipFile(apk_path, "r") as zf:
        names = zf.namelist()
    name_set = set(names)
    for n in names:
        base = n.rsplit("/", 1)[-1]
        for fb in forbidden_entries:
            if fb.lower() == base.lower() or fb.lower() in n.lower():
                forbidden_hits.append(n)
    missing = [req for req in required_zip_paths if req not in name_set]
    return {
        "ok": len(forbidden_hits) == 0 and len(missing) == 0,
        "apkPath": str(apk_path),
        "totalBytes": apk_path.stat().st_size,
        "fileCount": len(names),
        "forbiddenHits": sorted(set(forbidden_hits)),
        "missing": missing,
    }


def evaluate_hr1k_workload_report(doc: dict, required_units: int = 1000) -> tuple[bool, list[str]]:
    """Validate live HR-1K sustained 301..900 window telemetry with real GPU binding (Spec 0384 R2/R3 M2)."""
    errs: list[str] = []
    if doc.get("schema") != "atlantis.workload_telemetry/1":
        errs.append(f"Unexpected workload telemetry schema '{doc.get('schema')}'.")
    if doc.get("gpuTelemetryAvailable") is not True:
        errs.append("HR-1K workload telemetry lacks live GPU context (gpuTelemetryAvailable != true).")
    if int(doc.get("windowTicksChecked", 0)) < 600:
        errs.append(f"HR-1K sustained 301..900 window checked only {doc.get('windowTicksChecked', 0)}/600 ticks.")
    for fld in ("minLogicalActive301To900", "minSceneBound301To900", "minSubmittedActors301To900"):
        val = doc.get(fld)
        if val is None or int(val) < required_units:
            errs.append(f"HR-1K {fld}={val} < required {required_units}.")
    return len(errs) == 0, errs


def evaluate_device_verdicts(device_id: str, cfg: dict, evidence: dict) -> dict:
    """Compute the 3 strictly separated BR-P3 verdicts with zero missing-evidence pass paths (Spec 0384 R2 / B5)."""
    dev_cfg = cfg["devices"][device_id]
    pair_cfg = cfg["pairedBenchmark"]
    p95_budget = 1000.0 / float(dev_cfg["targetFps"])
    p99_budget = float(dev_cfg["frameP99BudgetMs"])
    max_reg = float(pair_cfg["maxRegressionPct"])
    req_groups = int(pair_cfg["groups"])
    min_cons = int(pair_cfg["minConsistentGroups"])
    opt_thresh = float(pair_cfg["autoOptMinImprovementPct"])
    mig_thresh = float(pair_cfg["migrationMinImprovementPct"])

    blocked_reason = evidence.get("blockedReason")
    if blocked_reason:
        return {
            "device": device_id,
            "apkBuildStatus": evidence.get("apkBuildStatus"),
            "native_deliverable": {"status": "BLOCKED", "reason": blocked_reason},
            "auto_opt_effective": {"status": "BLOCKED", "reason": blocked_reason},
            "migration_gain_established": {"status": "BLOCKED", "reason": blocked_reason},
        }

    # --- Verdict 1: native_deliverable ---
    nd_failures: list[str] = []
    nd_inconclusive: list[str] = []
    if not evidence.get("semanticParityPassed", False):
        nd_failures.append("Semantic parity failed.")
    if not evidence.get("packageClosurePassed", False):
        nd_failures.append("Relocated package closure failed.")
    if evidence.get("vvlErrors", 1) != 0:
        nd_failures.append(f"Validation build reported VVL errors ({evidence.get('vvlErrors')}).")
    vvl_confirmed = evidence.get("vvlLoadedConfirmed")
    if vvl_confirmed is False:
        nd_failures.append("Vulkan Validation Layers were not confirmed loaded during Validation run.")
    elif vvl_confirmed is not True:
        nd_inconclusive.append("Missing vvlLoadedConfirmed evidence.")
    if not evidence.get("visualParityPassed", False):
        nd_failures.append("Visual SSIM/MAE gate failed.")

    hr1k_wl_ok = evidence.get("hr1kWorkloadPassed")
    if hr1k_wl_ok is False:
        nd_failures.append("HR-1K sustained 301..900 concurrent unit & live GPU telemetry gate failed.")
    elif hr1k_wl_ok is not True:
        nd_inconclusive.append("Missing live HR-1K 301..900 workload telemetry evidence.")

    workloads = evidence.get("timingWorkloads", {})
    for wl in ("hr_play", "hr_1k"):
        wdata = workloads.get(wl)
        if not wdata:
            nd_inconclusive.append(f"Missing timing workload '{wl}'.")
            continue
        n1_p95s = wdata.get("n1GroupFrameP95Ms", [])
        n1_p99s = wdata.get("n1GroupFrameP99Ms", [])
        if len(n1_p95s) < req_groups or len(n1_p99s) < req_groups or len(n1_p95s) != len(n1_p99s):
            nd_inconclusive.append(f"Workload '{wl}' has incomplete timing groups (P95={len(n1_p95s)}, P99={len(n1_p99s)}, need {req_groups}).")
            continue
        if not all(_is_pos_finite(v) for v in n1_p95s) or not all(_is_pos_finite(v) for v in n1_p99s):
            nd_failures.append(f"Workload '{wl}' contains non-positive or non-finite frame timing samples.")
            continue
        # Per-group joint (P95 <= budget AND P99 <= budget) intersection count (B5).
        joint_pass = sum(1 for p95, p99 in zip(n1_p95s, n1_p99s) if float(p95) <= p95_budget and float(p99) <= p99_budget)
        if joint_pass < min_cons:
            nd_failures.append(
                f"{wl} N1 met joint (P95<={p95_budget:.3f}ms && P99<={p99_budget:.3f}ms) in {joint_pass}/{len(n1_p95s)} groups (need >= {min_cons})."
            )

    launch = evidence.get("launch")
    if not launch:
        nd_inconclusive.append("Launch measurements missing.")
    elif not launch.get("ok"):
        nd_failures.append("Launch regression gate failed: " + "; ".join(launch.get("errors", [])))

    soak = evidence.get("soak")
    if not soak:
        nd_inconclusive.append("Soak measurements missing.")
    elif not soak.get("windowDriftOk"):
        nd_failures.append("Soak stability gate failed: " + "; ".join(soak.get("errors", [])))
    elif soak.get("residentSingleProcess") is not True:
        nd_failures.append("Soak was not executed as a single-process resident run.")
    elif not soak.get("fullDurationMet"):
        nd_inconclusive.append(
            f"Soak smoke passed drift ({soak.get('durationMinutes')}m) but full {soak.get('requiredMinutes')}m window is required for release PASS."
        )

    if nd_failures:
        nd_verdict = {"status": "FAIL", "reason": "; ".join(nd_failures)}
    elif nd_inconclusive:
        nd_verdict = {"status": "INCONCLUSIVE", "reason": "; ".join(nd_inconclusive)}
    else:
        nd_verdict = {"status": "PASS", "reason": f"{device_id} relocated delivery, VVL=0 confirmed, HR-1K telemetry, visual SSIM/MAE, joint frame budgets, launch & full resident soak all passed."}

    # --- Verdict 2: auto_opt_effective ---
    ao_failures: list[str] = []
    ao_inconclusive: list[str] = []
    if not evidence.get("semanticParityPassed", False):
        ao_failures.append("N0 vs N1 semantic parity failed.")
    if not evidence.get("visualParityPassed", False):
        ao_failures.append("N0 vs N1 visual parity failed.")
    if evidence.get("o1EnabledInN1") is False:
        ao_failures.append("O1 optimization toggle is disabled in packaged N1 (o1EnabledInN1=false).")

    opt_paired = evidence.get("autoOptPaired")
    if not opt_paired or opt_paired.get("groups", 0) < req_groups:
        ao_inconclusive.append("Insufficient paired N0 vs N1 groups for auto_opt_effective.")
    else:
        raw_g = opt_paired.get("rawGroups")
        imps = opt_paired.get("groupImprovementsPct")
        if not isinstance(raw_g, list) or len(raw_g) < req_groups:
            ao_inconclusive.append("autoOptPaired missing raw per-group N0/N1 baseline/candidate values.")
        else:
            try:
                re_opt = compute_paired_gain([(float(x["baseline"]), float(x["candidate"])) for x in raw_g], min_improvement_pct=opt_thresh)
                med = float(re_opt["medianImprovementPct"])
                meeting = int(re_opt["groupsMeetingThreshold"])
                if med < opt_thresh:
                    ao_failures.append(f"Primary bottleneck median improvement {med:.2f}% < {opt_thresh:.1f}%.")
                if meeting < min_cons:
                    ao_failures.append(f"Only {meeting}/{re_opt['groups']} paired groups met >= {opt_thresh:.1f}% improvement (need >= {min_cons}).")
            except Exception as exc:
                ao_failures.append(f"Invalid autoOptPaired raw groups: {exc}")
        _ = imps

    # Require ALL secondary metrics explicitly present (None -> INCONCLUSIVE) and <= 5% regression (B5).
    for key, label in (
        ("packageSizeRegressionPct", "package size"),
        ("peakRssRegressionPct", "peak RSS"),
        ("liveFrameP95RegressionPct", "live HR-1K frame P95"),
    ):
        val = evidence.get(key)
        if val is None or not math.isfinite(float(val)):
            ao_inconclusive.append(f"Missing secondary metric '{label}' ({key}).")
        elif float(val) > max_reg:
            ao_failures.append(f"N1 {label} regressed +{float(val):.2f}% > {max_reg:.1f}%.")
    if not launch:
        ao_inconclusive.append("Missing secondary launch regression evidence.")
    elif not launch.get("ok"):
        ao_failures.append("N1 launch regressed > 5%.")

    if ao_failures:
        ao_verdict = {"status": "FAIL", "reason": "; ".join(ao_failures)}
    elif ao_inconclusive:
        ao_verdict = {"status": "INCONCLUSIVE", "reason": "; ".join(ao_inconclusive)}
    else:
        ao_verdict = {
            "status": "PASS",
            "reason": (
                f"Pre-registered {dev_cfg['primaryBottleneckMetric']} improved {opt_paired['medianImprovementPct']:.2f}% "
                f"with >= {min_cons}/{opt_paired['groups']} groups meeting >= {opt_thresh:.1f}%, zero semantic/visual/secondary regressions."
            ),
        }

    # --- Verdict 3: migration_gain_established ---
    mig = evidence.get("migrationPaired")
    if mig is None:
        mg_verdict = {"status": "INCOMPARABLE", "reason": "No comparable same-device paired browser Three.js (T) vs N1 timing data provided."}
    elif not evidence.get("semanticParityPassed", False) or not evidence.get("visualParityPassed", False):
        mg_verdict = {"status": "FAIL", "reason": "Migration gain invalidated because semantic or visual parity failed."}
    elif not mig.get("comparable", False):
        mg_verdict = {"status": "INCOMPARABLE", "reason": mig.get("reason", "T and N1 measurement conditions are not comparable.")}
    else:
        hr1k = mig.get("hr1k") or {}
        raw_g = hr1k.get("rawGroups")
        hr_play_reg = mig.get("hrPlayRegressionPct")
        if hr1k.get("groups", 0) < req_groups or not isinstance(raw_g, list) or len(raw_g) < req_groups:
            mg_verdict = {"status": "INCONCLUSIVE", "reason": "Missing raw per-group T vs N1 timing samples for HR-1K migration verdict."}
        elif hr_play_reg is None or not math.isfinite(float(hr_play_reg)):
            mg_verdict = {"status": "INCONCLUSIVE", "reason": "Missing explicit hrPlayRegressionPct secondary metric for migration verdict."}
        else:
            errs: list[str] = []
            try:
                re_mig = compute_paired_gain([(float(x["baseline"]), float(x["candidate"])) for x in raw_g], min_improvement_pct=mig_thresh)
                med = float(re_mig["medianImprovementPct"])
                meeting = int(re_mig["groupsMeetingThreshold"])
                if med < mig_thresh:
                    errs.append(f"T->N1 HR-1K median gain {med:.2f}% < {mig_thresh:.1f}%.")
                if meeting < min_cons:
                    errs.append(f"Only {meeting}/{re_mig['groups']} T->N1 groups met >= {mig_thresh:.1f}% gain (need >= {min_cons}).")
            except Exception as exc:
                errs.append(f"Invalid migration rawGroups: {exc}")
                med = 0.0
                meeting = 0
            if float(hr_play_reg) > max_reg:
                errs.append(f"HR-Play regressed +{float(hr_play_reg):.2f}% > {max_reg:.1f}%.")
            if errs:
                mg_verdict = {"status": "FAIL", "reason": "; ".join(errs)}
            else:
                mg_verdict = {"status": "PASS", "reason": f"Comparable T->N1 HR-1K gain {med:.2f}% ({meeting}/{len(raw_g)} groups >= {mig_thresh:.1f}%), HR-Play within budget."}

    return {
        "device": device_id,
        "apkBuildStatus": evidence.get("apkBuildStatus"),
        "native_deliverable": nd_verdict,
        "auto_opt_effective": ao_verdict,
        "migration_gain_established": mg_verdict,
    }


def _run_checked(cmd: list[str], cwd: pathlib.Path | None = None, env: dict | None = None, timeout: int = 300) -> subprocess.CompletedProcess:
    return subprocess.run(cmd, cwd=str(cwd) if cwd else None, env=env, capture_output=True, text=True, timeout=timeout, check=False)


def _clean_relocated_env() -> dict[str, str]:
    env = dict(os.environ)
    env.pop("ATLANTIS_SDK_ROOT", None)
    return env


def _sha256_dir(root: pathlib.Path) -> str:
    h = hashlib.sha256()
    for p in sorted(root.rglob("*")):
        if p.is_file():
            rel = p.relative_to(root).as_posix()
            if rel.startswith(".atlantis/") or "/bin/" in f"/{rel}" or "/obj/" in f"/{rel}":
                continue
            h.update(rel.encode("utf-8"))
            h.update(b"\0")
            h.update(p.read_bytes())
            h.update(b"\0")
    return h.hexdigest()


def _detect_adb() -> str | None:
    found = shutil.which("adb")
    if found:
        return found
    candidates = [
        pathlib.Path(os.environ.get("ANDROID_HOME", "")) / "platform-tools" / ("adb.exe" if os.name == "nt" else "adb"),
        pathlib.Path(os.environ.get("ANDROID_SDK_ROOT", "")) / "platform-tools" / ("adb.exe" if os.name == "nt" else "adb"),
        pathlib.Path(os.environ.get("LOCALAPPDATA", "")) / "Android" / "Sdk" / "platform-tools" / "adb.exe",
    ]
    for c in candidates:
        if c.is_file():
            return str(c)
    return None


def probe_android_a1(sdk_dir: pathlib.Path, project_dir: pathlib.Path, work_dir: pathlib.Path) -> dict:
    """Honestly probe Android APK build capability and live adb device presence without extrapolating W1."""
    android_lib = sdk_dir / "android" / "arm64-v8a" / "libatlantis_runtime_capi.so"
    apk_build_status = "Build BLOCKED"
    apk_reason = f"Prebuilt Android native library absent in SDK ('{android_lib}')."
    if android_lib.is_file():
        proj_exe = sdk_dir / "bin" / ("atlantis_project.exe" if os.name == "nt" else "atlantis_project")
        apk_out = work_dir / "packages" / "android_n1"
        res = _run_checked([str(proj_exe), "publish", "--project", str(project_dir), "--out", str(apk_out), "--target", "android", "--config", "Release", "--sdk", str(sdk_dir)], timeout=300)
        if res.returncode == 0:
            apk_build_status = "Build PASS"
            apk_reason = f"Android APK built cleanly at '{apk_out}'."
        else:
            apk_build_status = "Build FAIL"
            apk_reason = f"Android publish exited {res.returncode}: {(res.stderr or res.stdout).strip()[:240]}"

    adb = _detect_adb()
    devices: list[str] = []
    if adb:
        res = _run_checked([adb, "devices"], timeout=15)
        if res.returncode == 0:
            for line in res.stdout.splitlines()[1:]:
                parts = line.strip().split()
                if len(parts) >= 2 and parts[1] == "device":
                    devices.append(parts[0])
    if not devices:
        return {
            "blockedReason": "No online physical or emulator Android A1 device attached via adb.",
            "apkBuildStatus": apk_build_status,
            "apkBuildReason": apk_reason,
            "adbPath": adb,
            "onlineDevices": [],
        }
    # Probe never runs live adb install/launch/capture; always keep A1 explicitly BLOCKED instead of falling into empty-evidence FAIL (M4).
    if apk_build_status != "Build PASS":
        reason = f"Android device(s) {devices} detected, but live A1 runner requires prebuilt Android APK ({apk_build_status}: {apk_reason})."
    else:
        reason = f"Android device(s) {devices} detected and APK {apk_build_status}, but live A1 adb execution runner was not executed."
    return {
        "blockedReason": reason,
        "apkBuildStatus": apk_build_status,
        "apkBuildReason": apk_reason,
        "adbPath": adb,
        "onlineDevices": devices,
    }


def _count_vvl_issues(output: str) -> tuple[int, bool]:
    issues = 0
    loaded = any(tok in output for tok in VVL_LOADED_TOKENS)
    for line in output.splitlines():
        if any(tok in line for tok in VVL_ERROR_TOKENS):
            issues += 1
    return issues, loaded


def _write_replay_file(path: pathlib.Path, scene_guid: str, tick_count: int = 1805) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    payload = {
        "schema": "atlantis.input_replay/1",
        "sceneGuid": scene_guid,
        "fixedDeltaTime": 0.0166666675,
        "tickCount": tick_count,
    }
    path.write_text(json.dumps(payload) + "\n", encoding="utf-8")


def _run_harbor_live(
    exe_path: pathlib.Path,
    cwd: pathlib.Path,
    env: dict[str, str],
    replay_path: pathlib.Path,
    resolution: str,
    policy: str,
    workload: str | None = None,
    validation: bool = False,
    trace_out: pathlib.Path | None = None,
    workload_report: pathlib.Path | None = None,
    timing_json: pathlib.Path | None = None,
    captures: list[tuple[int, pathlib.Path]] | None = None,
    max_frames: int | None = None,
    schedule_path: pathlib.Path | None = None,
    soak_cycles: int | None = None,
    soak_seconds: float | None = None,
    soak_report: pathlib.Path | None = None,
    timeout: int = 240,
) -> subprocess.CompletedProcess:
    cmd = [
        str(exe_path),
        "--headless",
        "--headless-size",
        resolution,
        "--policy",
        policy,
        "--replay",
        str(replay_path),
        "--exit-on-complete",
    ]
    if workload:
        cmd.extend(["--workload", workload])
    if schedule_path is not None:
        cmd.extend(["--schedule", str(schedule_path)])
    run_env = dict(env)
    if validation:
        run_env["VK_LOADER_DEBUG"] = "layer"
    else:
        run_env.pop("VK_LOADER_DEBUG", None)
        cmd.append("--no-validation")
    if trace_out is not None:
        cmd.extend(["--trace-out", str(trace_out)])
    if workload_report is not None:
        cmd.extend(["--workload-report", str(workload_report)])
    if timing_json is not None:
        cmd.extend(["--timing-json", str(timing_json)])
    if max_frames is not None:
        cmd.extend(["--max-frames", str(max_frames)])
    if soak_cycles is not None and soak_cycles > 0:
        cmd.extend(["--soak-cycles", str(soak_cycles)])
    if soak_seconds is not None and soak_seconds > 0.0:
        cmd.extend(["--soak-seconds", f"{soak_seconds:.3f}"])
    if soak_report is not None:
        cmd.extend(["--soak-report", str(soak_report)])
    for tick, png_path in captures or []:
        cmd.extend(["--capture-frame", f"{tick}:{png_path}"])
    return _run_checked(cmd, cwd=cwd, env=run_env, timeout=timeout)


def _run_cli_json(cli_dll: pathlib.Path, args: list[str]) -> tuple[int, dict]:
    proc = _run_checked(["dotnet", str(cli_dll), *args, "--json"], timeout=180)
    data = {}
    if proc.stdout.strip():
        try:
            data = json.loads(proc.stdout)
        except json.JSONDecodeError:
            data = {"rawStdout": proc.stdout}
    return proc.returncode, data


ANDROID_PKG = "com.atlantis.harborrush"
ANDROID_ACTIVITY = f"{ANDROID_PKG}/.MainActivity"
ANDROID_EXT_FILES = f"/sdcard/Android/data/{ANDROID_PKG}/files"


def _adb(adb: str, serial: str, adb_args: list[str], timeout: int = 120) -> subprocess.CompletedProcess:
    return _run_checked([adb, "-s", serial, *adb_args], timeout=timeout)


def _list_online_adb_devices(adb: str) -> list[str]:
    res = _run_checked([adb, "devices"], timeout=15)
    devices: list[str] = []
    if res.returncode == 0:
        for line in res.stdout.splitlines()[1:]:
            parts = line.strip().split()
            if len(parts) >= 2 and parts[1] == "device":
                devices.append(parts[0])
    return devices


def _query_android_device_info(adb: str, serial: str) -> dict:
    def prop(name: str) -> str:
        r = _adb(adb, serial, ["shell", "getprop", name], timeout=15)
        return r.stdout.strip() if r.returncode == 0 else ""

    wm = _adb(adb, serial, ["shell", "wm", "size"], timeout=15)
    return {
        "schema": "atlantis.android_device_info/1",
        "serial": serial,
        "model": prop("ro.product.model"),
        "device": prop("ro.product.device"),
        "manufacturer": prop("ro.product.manufacturer"),
        "boardPlatform": prop("ro.board.platform"),
        "androidRelease": prop("ro.build.version.release"),
        "sdkInt": prop("ro.build.version.sdk"),
        "abi": prop("ro.product.cpu.abi"),
        "wmSize": wm.stdout.strip() if wm.returncode == 0 else "",
    }


def _set_android_vvl_layers(adb: str, serial: str, enabled: bool) -> None:
    if enabled:
        _adb(adb, serial, ["shell", "settings", "put", "global", "enable_gpu_debug_layers", "1"], timeout=15)
        _adb(adb, serial, ["shell", "settings", "put", "global", "gpu_debug_app", ANDROID_PKG], timeout=15)
        _adb(adb, serial, ["shell", "settings", "put", "global", "gpu_debug_layers", "VK_LAYER_KHRONOS_validation"], timeout=15)
    else:
        _adb(adb, serial, ["shell", "settings", "put", "global", "enable_gpu_debug_layers", "0"], timeout=15)
        _adb(adb, serial, ["shell", "settings", "delete", "global", "gpu_debug_app"], timeout=15)
        _adb(adb, serial, ["shell", "settings", "delete", "global", "gpu_debug_layers"], timeout=15)


def _set_android_stayon(adb: str, serial: str, enabled: bool, restore_timeout: str | None = None) -> str | None:
    """Keep screen awake & exempt benchmark package from Doze/App-Freezer during A1 runs; always restore in finally."""
    if enabled:
        old_to_r = _adb(adb, serial, ["shell", "settings", "get", "system", "screen_off_timeout"], timeout=15)
        old_to = old_to_r.stdout.strip() if old_to_r.returncode == 0 and old_to_r.stdout.strip().isdigit() else None
        _adb(adb, serial, ["shell", "svc", "power", "stayon", "usb"], timeout=15)
        _adb(adb, serial, ["shell", "settings", "put", "system", "screen_off_timeout", "3600000"], timeout=15)
        _adb(adb, serial, ["shell", "input", "keyevent", "KEYCODE_WAKEUP"], timeout=15)
        _adb(adb, serial, ["shell", "wm", "dismiss-keyguard"], timeout=15)
        return old_to
    _adb(adb, serial, ["shell", "svc", "power", "stayon", "false"], timeout=15)
    if restore_timeout and restore_timeout.isdigit():
        _adb(adb, serial, ["shell", "settings", "put", "system", "screen_off_timeout", restore_timeout], timeout=15)
    return None


def _exempt_android_pkg_from_freezer(adb: str, serial: str, pkg: str = ANDROID_PKG) -> None:
    _adb(adb, serial, ["shell", "cmd", "deviceidle", "whitelist", f"+{pkg}"], timeout=15)
    _adb(adb, serial, ["shell", "appops", "set", pkg, "RUN_IN_BACKGROUND", "allow"], timeout=15)
    _adb(adb, serial, ["shell", "appops", "set", pkg, "RUN_ANY_IN_BACKGROUND", "allow"], timeout=15)


def _find_published_apk(out_dir: pathlib.Path) -> pathlib.Path:
    apks = sorted(out_dir.rglob("*.apk"))
    signed = [p for p in apks if "signed" in p.name.lower()]
    if signed:
        return signed[0]
    if apks:
        return apks[0]
    raise FileNotFoundError(f"No published APK found under '{out_dir}'.")


def _publish_android_apk(
    proj_tool: pathlib.Path,
    sdk_dir: pathlib.Path,
    project_dir: pathlib.Path,
    out_dir: pathlib.Path,
    config: str,
) -> pathlib.Path:
    """Publish Android APK using a short staging directory on Windows to avoid 260-char MAX_PATH on shader reflection files."""
    out_dir.mkdir(parents=True, exist_ok=True)
    short_tmp: pathlib.Path | None = None
    publish_dst = out_dir
    if os.name == "nt" and len(str(out_dir)) > 48:
        drive_root = pathlib.Path(out_dir.drive + "\\") if out_dir.drive else pathlib.Path("C:\\")
        short_tmp = pathlib.Path(tempfile.mkdtemp(prefix="a1p_", dir=str(drive_root)))
        publish_dst = short_tmp / "o"
    try:
        res = _run_checked(
            [str(proj_tool), "publish", "--project", str(project_dir), "--out", str(publish_dst), "--target", "android", "--config", config, "--sdk", str(sdk_dir)],
            timeout=420,
        )
        if res.returncode != 0:
            raise RuntimeError(f"Android publish ({config}) failed for '{project_dir}': {res.stdout}\n{res.stderr}")
        apk_src = _find_published_apk(publish_dst)
        if short_tmp is not None:
            apk_dst = out_dir / apk_src.name
            shutil.copy2(apk_src, apk_dst)
            return apk_dst
        return apk_src
    finally:
        if short_tmp is not None:
            shutil.rmtree(short_tmp, ignore_errors=True)


def _resolve_android_activity(adb: str, serial: str, pkg: str = ANDROID_PKG) -> str:
    """Resolve the installed launcher Activity component name (handles .NET Android crc64 activity names)."""
    res = _adb(adb, serial, ["shell", "cmd", "package", "resolve-activity", "--brief", pkg], timeout=20)
    if res.returncode == 0:
        for line in reversed(res.stdout.splitlines()):
            s = line.strip()
            if "/" in s and not s.startswith("priority="):
                return s
    return ANDROID_ACTIVITY


def _install_android_apk(adb: str, serial: str, apk_path: pathlib.Path) -> str:
    res = _adb(adb, serial, ["install", "-r", "-d", str(apk_path)], timeout=180)
    if res.returncode != 0:
        # Retry cleanly after uninstall if Debug/Release signing keys differ.
        _adb(adb, serial, ["uninstall", ANDROID_PKG], timeout=60)
        res2 = _adb(adb, serial, ["install", str(apk_path)], timeout=180)
        if res2.returncode != 0:
            raise RuntimeError(f"adb install failed for '{apk_path}': {res2.stdout}\n{res2.stderr}")
    _exempt_android_pkg_from_freezer(adb, serial, ANDROID_PKG)
    return _resolve_android_activity(adb, serial, ANDROID_PKG)


def _sample_android_telemetry(adb: str, serial: str) -> dict:
    pid_r = _adb(adb, serial, ["shell", "pidof", ANDROID_PKG], timeout=15)
    pid_txt = pid_r.stdout.strip().split()
    pid = int(pid_txt[0]) if pid_txt and pid_txt[0].isdigit() else None

    pss_kb: int | None = None
    rss_kb: int | None = None
    mem_r = _adb(adb, serial, ["shell", "dumpsys", "meminfo", ANDROID_PKG], timeout=20)
    if mem_r.returncode == 0:
        m = re.search(r"TOTAL PSS:\s+(\d+)\s+TOTAL RSS:\s+(\d+)", mem_r.stdout)
        if m:
            pss_kb = int(m.group(1))
            rss_kb = int(m.group(2))

    temp_c: float | None = None
    batt_pct: int | None = None
    bat_r = _adb(adb, serial, ["shell", "dumpsys", "battery"], timeout=15)
    if bat_r.returncode == 0:
        mt = re.search(r"temperature:\s*(\d+)", bat_r.stdout)
        if mt:
            temp_c = round(int(mt.group(1)) / 10.0, 1)
        ml = re.search(r"level:\s*(\d+)", bat_r.stdout)
        if ml:
            batt_pct = int(ml.group(1))

    return {
        "pid": pid,
        "pssMb": round(pss_kb / 1024.0, 2) if pss_kb is not None else None,
        "rssMb": round(rss_kb / 1024.0, 2) if rss_kb is not None else None,
        "batteryTempC": temp_c,
        "batteryLevelPct": batt_pct,
    }


def _run_android_intent_job(
    adb: str,
    serial: str,
    run_tag: str,
    config_dict: dict,
    push_files: list[tuple[pathlib.Path, str]],
    pull_files: list[tuple[str, pathlib.Path]],
    work_dir: pathlib.Path,
    timeout: int = 300,
    poll_interval: float = 1.0,
    on_poll=None,
    activity: str = ANDROID_ACTIVITY,
) -> dict:
    """Push JSON config & inputs into app-scoped external storage, run MainActivity via Intent, wait on atomic done marker, and pull outputs."""
    remote_rel_dir = f"p3_run/{run_tag}"
    remote_dir = f"{ANDROID_EXT_FILES}/{remote_rel_dir}"
    done_rel = f"{remote_rel_dir}/done.json"
    done_remote = f"{ANDROID_EXT_FILES}/{done_rel}"
    cfg_rel = f"{remote_rel_dir}/launch.json"
    cfg_remote = f"{ANDROID_EXT_FILES}/{cfg_rel}"

    _adb(adb, serial, ["shell", "am", "force-stop", ANDROID_PKG], timeout=20)
    _adb(adb, serial, ["shell", f"rm -rf '{remote_dir}' && mkdir -p '{remote_dir}'"], timeout=20)

    for local_src, rel_dst in push_files:
        remote_dst = f"{ANDROID_EXT_FILES}/{rel_dst}"
        remote_parent = remote_dst.rsplit("/", 1)[0]
        _adb(adb, serial, ["shell", f"mkdir -p '{remote_parent}'"], timeout=15)
        pr = _adb(adb, serial, ["push", str(local_src), remote_dst], timeout=60)
        if pr.returncode != 0:
            raise RuntimeError(f"adb push '{local_src}' -> '{remote_dst}' failed: {pr.stderr or pr.stdout}")

    full_cfg = dict(config_dict)
    full_cfg["doneMarker"] = done_rel
    local_cfg = work_dir / f"{run_tag}_launch.json"
    local_cfg.parent.mkdir(parents=True, exist_ok=True)
    local_cfg.write_text(json.dumps(full_cfg, indent=2) + "\n", encoding="utf-8")
    pr_cfg = _adb(adb, serial, ["push", str(local_cfg), cfg_remote], timeout=30)
    if pr_cfg.returncode != 0:
        raise RuntimeError(f"adb push launch config failed: {pr_cfg.stderr or pr_cfg.stdout}")
    # Android 17+ FUSE mounts create shell-pushed dirs as 0770 shell:ext_data_rw; grant app UID access to p3_run.
    _adb(adb, serial, ["shell", f"chmod 0777 '{ANDROID_EXT_FILES}' '{ANDROID_EXT_FILES}/p3_run' 2>/dev/null; chmod -R 0777 '{remote_dir}'"], timeout=20)
    _adb(adb, serial, ["shell", "input", "keyevent", "KEYCODE_WAKEUP"], timeout=15)

    start_r = _adb(
        adb,
        serial,
        ["shell", "am", "start", "-W", "-n", activity, "--es", "atlantis_config_json", cfg_rel],
        timeout=60,
    )
    if start_r.returncode != 0 or "Error:" in start_r.stdout or "Error:" in start_r.stderr:
        raise RuntimeError(f"am start failed ({run_tag}): {start_r.stdout}\n{start_r.stderr}")

    t_start = time.monotonic()
    dead_streak = 0
    poll_err_streak = 0
    done_ready = False
    while time.monotonic() - t_start < timeout:
        chk = _adb(adb, serial, ["shell", f"[ -f '{done_remote}' ] && echo READY || echo WAIT"], timeout=20)
        if chk.returncode != 0:
            poll_err_streak += 1
            if poll_err_streak >= 3:
                raise RuntimeError(f"adb poll failed 3 consecutive times on '{run_tag}': {chk.stderr}")
            time.sleep(poll_interval)
            continue
        poll_err_streak = 0
        if "READY" in chk.stdout:
            done_ready = True
            break
        elapsed = time.monotonic() - t_start
        if on_poll is not None:
            on_poll(elapsed)
        if elapsed > 4.0:
            pid_r = _adb(adb, serial, ["shell", "pidof", ANDROID_PKG], timeout=15)
            if pid_r.returncode == 0 and not pid_r.stdout.strip():
                dead_streak += 1
                if dead_streak >= 2:
                    # One final check in case done marker landed right as process exited.
                    chk2 = _adb(adb, serial, ["shell", f"[ -f '{done_remote}' ] && echo READY || echo WAIT"], timeout=15)
                    if "READY" in chk2.stdout:
                        done_ready = True
                        break
                    raise RuntimeError(f"Android process '{ANDROID_PKG}' exited without writing done marker on '{run_tag}'.")
            else:
                dead_streak = 0
        time.sleep(poll_interval)

    if not done_ready:
        _adb(adb, serial, ["shell", "am", "force-stop", ANDROID_PKG], timeout=20)
        raise TimeoutError(f"Timed out after {timeout}s waiting for Android job '{run_tag}'.")

    local_done = work_dir / f"{run_tag}_done.json"
    dl = _adb(adb, serial, ["pull", done_remote, str(local_done)], timeout=30)
    if dl.returncode != 0 or not local_done.exists():
        raise RuntimeError(f"Failed to pull done marker for '{run_tag}': {dl.stderr or dl.stdout}")
    done_doc = json.loads(local_done.read_text(encoding="utf-8"))

    for rel_src, local_dst in pull_files:
        local_dst.parent.mkdir(parents=True, exist_ok=True)
        remote_src = f"{ANDROID_EXT_FILES}/{rel_src}"
        pl = _adb(adb, serial, ["pull", remote_src, str(local_dst)], timeout=120)
        if pl.returncode != 0 or not local_dst.exists():
            raise RuntimeError(f"Failed to pull '{remote_src}' for '{run_tag}': {pl.stderr or pl.stdout}")

    _adb(adb, serial, ["shell", f"rm -rf '{remote_dir}'"], timeout=20)
    if int(done_doc.get("exitCode", 1)) != 0:
        raise RuntimeError(f"Android job '{run_tag}' exited {done_doc.get('exitCode')}: {done_doc.get('error')}")
    return done_doc


def _parse_am_start_total_time_ms(stdout: str) -> float:
    m = re.search(r"TotalTime:\s*(\d+)", stdout)
    if not m:
        raise RuntimeError(f"Unable to parse TotalTime from am start -W output: {stdout!r}")
    return float(int(m.group(1)))


def _measure_android_windowed_launch(adb: str, serial: str, runs: int, activity: str = ANDROID_ACTIVITY) -> tuple[list[float], list[float]]:
    """Measure real windowed cold & warm launch TotalTime (ms) using unmodified zero-extra MainActivity."""
    cold: list[float] = []
    warm: list[float] = []
    for _ in range(runs):
        _adb(adb, serial, ["shell", "am", "force-stop", ANDROID_PKG], timeout=20)
        time.sleep(0.6)
        r = _adb(adb, serial, ["shell", "am", "start", "-W", "-n", activity], timeout=60)
        if r.returncode != 0 or "Error:" in r.stdout:
            raise RuntimeError(f"Android cold launch failed: {r.stdout}\n{r.stderr}")
        cold.append(_parse_am_start_total_time_ms(r.stdout))
        time.sleep(0.8)

    # Process is already resident from last cold launch; return to Home synchronously then measure HOT resume.
    for _ in range(runs):
        _adb(adb, serial, ["shell", "am", "start", "-W", "-a", "android.intent.action.MAIN", "-c", "android.intent.category.HOME"], timeout=30)
        time.sleep(1.2)
        r = _adb(adb, serial, ["shell", "am", "start", "-W", "-n", activity], timeout=60)
        if r.returncode != 0 or "Error:" in r.stdout:
            raise RuntimeError(f"Android warm launch failed: {r.stdout}\n{r.stderr}")
        warm.append(_parse_am_start_total_time_ms(r.stdout))
        time.sleep(0.6)

    _adb(adb, serial, ["shell", "am", "force-stop", ANDROID_PKG], timeout=20)
    return cold, warm


def run_android_a1_live(
    cfg: dict,
    sdk_dir: pathlib.Path,
    proj_tool: pathlib.Path,
    n0_proj: pathlib.Path,
    n1_proj: pathlib.Path,
    harbor_proto: pathlib.Path,
    replay_path: pathlib.Path,
    serial: str,
    runs_per_group: int,
    soak_minutes: float,
    a1_dir: pathlib.Path,
    opt_o1_enabled_in_n1: bool,
    android_browser_timing_json: str = "",
) -> dict:
    """Execute full physical Android A1 delivery, VVL=0, visual SSIM/MAE, HR-1K, holdout, paired N0/N1, launch & resident soak (Spec 0388 R3)."""
    adb = _detect_adb()
    if not adb:
        return {"blockedReason": "adb binary not found on PATH or Android SDK.", "apkBuildStatus": "Build BLOCKED"}
    online = _list_online_adb_devices(adb)
    if not serial:
        if len(online) == 1:
            serial = online[0]
        elif not online:
            return {"blockedReason": "No online physical Android A1 device attached via adb.", "apkBuildStatus": "Build BLOCKED", "onlineDevices": []}
        else:
            raise RuntimeError(f"Multiple adb devices attached ({online}); specify --android-serial explicitly.")
    if serial not in online:
        return {"blockedReason": f"Requested Android serial '{serial}' not online (found {online}).", "apkBuildStatus": "Build BLOCKED", "onlineDevices": online}

    a1_dir.mkdir(parents=True, exist_ok=True)
    scratch_dir = a1_dir / "scratch"
    scratch_dir.mkdir(parents=True, exist_ok=True)

    dev_info = _query_android_device_info(adb, serial)
    (a1_dir / "device_info.json").write_text(json.dumps(dev_info, indent=2) + "\n", encoding="utf-8")

    # 1. Publish N0 Release, N1 Release, and N1 Debug APKs & check ZIP closure quarantine.
    pkg_dir = a1_dir / "packages"
    apk_n0 = _publish_android_apk(proj_tool, sdk_dir, n0_proj, pkg_dir / "apk_n0_release", "Release")
    apk_n1 = _publish_android_apk(proj_tool, sdk_dir, n1_proj, pkg_dir / "apk_n1_release", "Release")
    apk_n1_dbg = _publish_android_apk(proj_tool, sdk_dir, n1_proj, pkg_dir / "apk_n1_debug", "Debug")

    req_apk_entries = [
        "lib/arm64-v8a/libatlantis_runtime_capi.so",
        "assets/atlantis/package_manifest.json",
        "assets/atlantis/cooked/asset_catalog.txt",
        "assets/atlantis/shaders/shader_manifest.json",
        "assets/atlantis/gameplay/behavior/behavior_ir.json",
        "assets/atlantis/gameplay/schedules/baseline.schedule.json",
        "assets/atlantis/gameplay/schedules/hr_1k.schedule.json",
    ]
    clos_n0 = check_apk_closure(apk_n0, cfg["forbiddenPackageEntries"], req_apk_entries)
    clos_n1 = check_apk_closure(apk_n1, cfg["forbiddenPackageEntries"], req_apk_entries + ["assets/atlantis/gameplay/optimization/optimization_state.json"])
    clos_dbg = check_apk_closure(apk_n1_dbg, cfg["forbiddenPackageEntries"], req_apk_entries + ["assets/atlantis/gameplay/optimization/optimization_state.json", "lib/arm64-v8a/libVkLayer_khronos_validation.so"])
    pkg_reg_pct = ((clos_n1["totalBytes"] - clos_n0["totalBytes"]) / clos_n0["totalBytes"] * 100.0) if clos_n0["totalBytes"] > 0 else 0.0
    (pkg_dir / "closure.json").write_text(
        json.dumps({"n0": clos_n0, "n1": clos_n1, "n1Debug": clos_dbg, "packageSizeRegressionPct": round(pkg_reg_pct, 4)}, indent=2) + "\n",
        encoding="utf-8",
    )

    res_a1 = cfg["devices"]["A1"]["defaultResolution"]
    a1_w, a1_h = (int(x) for x in res_a1.lower().split("x", 1))
    ticks = [int(t) for t in cfg["captureTicks"]]
    gold_doc = json.loads((harbor_proto / "golden_traces" / "SweepAlt.trace.json").read_text(encoding="utf-8"))

    # Write unseen holdout schedule locally for pushing to device.
    holdout_cfg = cfg["workloads"]["holdout"]
    holdout_sched_local = scratch_dir / "unseen_holdout_pincer.schedule.json"
    holdout_sched_local.write_text(json.dumps(holdout_cfg["scheduleDocument"], indent=2) + "\n", encoding="utf-8")
    print(f"[A1] 1/6 APKs published & closure-checked (N0={clos_n0['totalBytes']/1e6:.2f}MB, N1={clos_n1['totalBytes']/1e6:.2f}MB, Debug={clos_dbg['totalBytes']/1e6:.2f}MB).", file=sys.stderr, flush=True)

    # Guarantee device settings (gpu_debug_layers + stayon + screen_off_timeout) and scratch cleanup even on failure (ADR 0414 D2).
    saved_screen_timeout = _set_android_stayon(adb, serial, True)
    try:
        # 2. Official VVL=0 verification via N1 Debug APK + Android gpu_debug_layers.
        dbg_activity = _install_android_apk(adb, serial, apk_n1_dbg)
        vvl_errors = 0
        vvl_loaded = False
        _set_android_vvl_layers(adb, serial, True)
        try:
            _adb(adb, serial, ["logcat", "-c"], timeout=15)
            vvl_tag = "vvl_hr_play"
            vvl_trace = a1_dir / "parity" / "vvl_hr_play.trace.json"
            _run_android_intent_job(
                adb, serial, vvl_tag,
                {
                    "mode": "host",
                    "policy": "SweepAlt",
                    "headless": True,
                    "width": a1_w,
                    "height": a1_h,
                    "replay": f"p3_run/{vvl_tag}/replay.json",
                    "exitOnComplete": True,
                    "validation": True,
                    "traceOut": f"p3_run/{vvl_tag}/trace.json",
                },
                push_files=[(replay_path, f"p3_run/{vvl_tag}/replay.json")],
                pull_files=[(f"p3_run/{vvl_tag}/trace.json", vvl_trace)],
                work_dir=scratch_dir,
                timeout=360,
                activity=dbg_activity,
            )
            lc = _adb(adb, serial, ["logcat", "-d", "-s", "vulkan:V", "Validation:V", "AtlantisAndroidHost:V", "AtlantisRuntime:V"], timeout=30)
            vvl_log = lc.stdout
            (a1_dir / "parity").mkdir(parents=True, exist_ok=True)
            (a1_dir / "parity" / "vvl_logcat.txt").write_text(vvl_log, encoding="utf-8")
            vvl_errors, _ = _count_vvl_issues(vvl_log)
            vvl_loaded = "Loaded layer VK_LAYER_KHRONOS_validation" in vvl_log or "VK_LAYER_KHRONOS_validation" in vvl_log
        finally:
            _set_android_vvl_layers(adb, serial, False)
        print(f"[A1] 2/6 VVL complete (vvlLoadedConfirmed={vvl_loaded}, vvlErrors={vvl_errors}).", file=sys.stderr, flush=True)

        # 3. Visual SSIM/MAE (12 ticks), Semantic Parity, HR-1K 301..900 Live Telemetry & Unseen Holdout on N0 & N1 Release.
        installed_arm: str | None = None
        current_activity: str = ANDROID_ACTIVITY

        def ensure_arm(arm: str) -> str:
            nonlocal installed_arm, current_activity
            if installed_arm == arm:
                return current_activity
            current_activity = _install_android_apk(adb, serial, apk_n0 if arm == "N0" else apk_n1)
            installed_arm = arm
            return current_activity

        for arm in ("N0", "N1"):
            act = ensure_arm(arm)
            arm_l = arm.lower()
            for wl_key, wl_arg in (("hr_play", None), ("hr_1k", "hr_1k")):
                tag = f"vis_{wl_key}_{arm_l}"
                cap_map = {str(t): f"p3_run/{tag}/tick_{t}.png" for t in ticks}
                vis_arm_dir = a1_dir / "visual" / wl_key / arm_l
                pulls = [(f"p3_run/{tag}/trace.json", a1_dir / "parity" / f"{wl_key}_{arm_l}.trace.json")]
                pulls.extend((f"p3_run/{tag}/tick_{t}.png", vis_arm_dir / f"tick_{t}.png") for t in ticks)
                jcfg: dict = {
                    "mode": "host",
                    "policy": "SweepAlt",
                    "headless": True,
                    "width": a1_w,
                    "height": a1_h,
                    "replay": f"p3_run/{tag}/replay.json",
                    "exitOnComplete": True,
                    "validation": False,
                    "traceOut": f"p3_run/{tag}/trace.json",
                    "captures": cap_map,
                }
                if wl_arg:
                    jcfg["workload"] = wl_arg
                if arm == "N1" and wl_key == "hr_1k":
                    jcfg["workloadReport"] = f"p3_run/{tag}/workload.json"
                    pulls.append((f"p3_run/{tag}/workload.json", a1_dir / "parity" / "hr_1k_n1.workload.json"))
                _run_android_intent_job(
                    adb, serial, tag, jcfg,
                    push_files=[(replay_path, f"p3_run/{tag}/replay.json")],
                    pull_files=pulls,
                    work_dir=scratch_dir,
                    timeout=360,
                    activity=act,
                )

            # Unseen holdout pincer live ARM64 execution on both N0 and N1.
            htag = f"holdout_{arm_l}"
            _run_android_intent_job(
                adb, serial, htag,
                {
                    "mode": "host",
                    "policy": holdout_cfg["policy"],
                    "schedule": f"p3_run/{htag}/holdout.schedule.json",
                    "headless": True,
                    "width": a1_w,
                    "height": a1_h,
                    "replay": f"p3_run/{htag}/replay.json",
                    "exitOnComplete": True,
                    "validation": False,
                    "traceOut": f"p3_run/{htag}/holdout.trace.json",
                },
                push_files=[
                    (replay_path, f"p3_run/{htag}/replay.json"),
                    (holdout_sched_local, f"p3_run/{htag}/holdout.schedule.json"),
                ],
                pull_files=[(f"p3_run/{htag}/holdout.trace.json", a1_dir / "parity" / f"holdout_{arm_l}.trace.json")],
                work_dir=scratch_dir,
                timeout=300,
                activity=act,
            )

        visual_reports: dict[str, dict] = {}
        parity_ok = True
        for wl_key in ("hr_play", "hr_1k"):
            t0_doc = json.loads((a1_dir / "parity" / f"{wl_key}_n0.trace.json").read_text(encoding="utf-8"))
            t1_doc = json.loads((a1_dir / "parity" / f"{wl_key}_n1.trace.json").read_text(encoding="utf-8"))
            if t0_doc["finalDigest"] != t1_doc["finalDigest"] or t0_doc.get("tickDigests") != t1_doc.get("tickDigests"):
                parity_ok = False
            if wl_key == "hr_play":
                if gold_doc["finalDigest"] != t1_doc["finalDigest"] or gold_doc.get("tickDigests") != t1_doc.get("tickDigests"):
                    parity_ok = False
            vis_dir = a1_dir / "visual" / wl_key
            pairs = [(t, vis_dir / "n0" / f"tick_{t}.png", vis_dir / "n1" / f"tick_{t}.png") for t in ticks]
            vrep = compare_frames.compare_frame_pairs(
                pairs,
                min_ssim=float(cfg["visualGate"]["n0VsN1MinSsim"]),
                max_mae_255=float(cfg["visualGate"]["n0VsN1MaxChannelMae255"]),
                min_ticks=int(cfg["visualGate"]["minCaptureTicks"]),
                window_size=int(cfg["visualGate"]["ssimWindowSize"]),
                diff_dir=vis_dir / "diff",
                diff_gain=int(cfg["visualGate"]["diffAmplifyGain"]),
                expected_ticks=ticks,
            )
            (vis_dir / "visual_parity_report.json").write_text(json.dumps(vrep, indent=2) + "\n", encoding="utf-8")
            visual_reports[wl_key] = vrep

        ho0 = json.loads((a1_dir / "parity" / "holdout_n0.trace.json").read_text(encoding="utf-8"))
        ho1 = json.loads((a1_dir / "parity" / "holdout_n1.trace.json").read_text(encoding="utf-8"))
        holdout_ok = (ho0.get("finalDigest") == ho1.get("finalDigest") and ho0.get("tickDigests") == ho1.get("tickDigests"))
        parity_ok = parity_ok and holdout_ok

        visual_ok = all(r["ok"] for r in visual_reports.values())
        hr1k_wl_doc = json.loads((a1_dir / "parity" / "hr_1k_n1.workload.json").read_text(encoding="utf-8"))
        hr1k_wl_ok, hr1k_wl_errs = evaluate_hr1k_workload_report(
            hr1k_wl_doc, int(cfg["workloads"]["hr_1k"]["requiredConcurrentUnits"])
        )
        (a1_dir / "parity" / "vvl_summary.json").write_text(
            json.dumps(
                {
                    "schema": "atlantis.p3_vvl_summary/1",
                    "vvlErrors": vvl_errors,
                    "vvlLoadedConfirmed": vvl_loaded,
                    "hr1kWorkloadPassed": hr1k_wl_ok,
                    "hr1kWorkloadErrors": hr1k_wl_errs,
                    "goldenHrPlaySweepDigest": gold_doc["finalDigest"],
                    "holdoutParityOk": holdout_ok,
                    "holdoutDigest": ho1.get("finalDigest"),
                },
                indent=2,
            ) + "\n",
            encoding="utf-8",
        )
        print(f"[A1] 3/6 Visual/Parity/HR-1K/Holdout complete (parityOk={parity_ok}, visualOk={visual_ok}, hr1kOk={hr1k_wl_ok}).", file=sys.stderr, flush=True)

        # 4. 5-group interleaved paired N0 vs N1 benchmark on real ARM64 hardware (live 1280x720 + in-APK o1_bench).
        orders = cfg["pairedBenchmark"]["interleaveOrders"]
        timing_workloads: dict[str, dict] = {}
        o1_hr1k_groups: list[tuple[float, float]] = []
        live_hr1k_p95_n0: list[float] = []
        live_hr1k_p95_n1: list[float] = []
        n0_peak_rss: list[int] = []
        n1_peak_rss: list[int] = []
        a1_o1_confirmed_n1 = True

        for wl_key, wl_arg in (("hr_play", None), ("hr_1k", "hr_1k")):
            wl_perf_dir = a1_dir / "perf" / wl_key
            wl_perf_dir.mkdir(parents=True, exist_ok=True)
            g_n0_p95, g_n1_p95, g_n0_p99, g_n1_p99 = [], [], [], []
            o1_groups: list[tuple[float, float]] = []
            raw_groups: list[dict] = []

            for g_idx, order in enumerate(orders):
                grp_rec: dict = {"group": g_idx + 1, "order": order, "arms": {}}
                for arm in order:
                    act = ensure_arm(arm)
                    # Warmup live run.
                    w_tag = f"warm_{wl_key}_g{g_idx+1}_{arm.lower()}"
                    w_cfg: dict = {
                        "mode": "host", "policy": "SweepAlt", "headless": True,
                        "width": a1_w, "height": a1_h, "replay": f"p3_run/{w_tag}/replay.json",
                        "exitOnComplete": True, "validation": False,
                    }
                    if wl_arg:
                        w_cfg["workload"] = wl_arg
                    _run_android_intent_job(adb, serial, w_tag, w_cfg, [(replay_path, f"p3_run/{w_tag}/replay.json")], [], scratch_dir, timeout=300, activity=act)

                    # Measured live runs.
                    run_timings: list[dict] = []
                    for r_idx in range(runs_per_group):
                        r_tag = f"t_{wl_key}_g{g_idx+1}_{arm.lower()}_r{r_idx+1}"
                        tj_local = wl_perf_dir / f"g{g_idx+1}_{arm}_r{r_idx+1}.timing.json"
                        r_cfg: dict = {
                            "mode": "host", "policy": "SweepAlt", "headless": True,
                            "width": a1_w, "height": a1_h, "replay": f"p3_run/{r_tag}/replay.json",
                            "exitOnComplete": True, "validation": False,
                            "timingJson": f"p3_run/{r_tag}/timing.json",
                        }
                        if wl_arg:
                            r_cfg["workload"] = wl_arg
                        _run_android_intent_job(
                            adb, serial, r_tag, r_cfg,
                            [(replay_path, f"p3_run/{r_tag}/replay.json")],
                            [(f"p3_run/{r_tag}/timing.json", tj_local)],
                            scratch_dir, timeout=300, activity=act,
                        )
                        run_timings.append(json.loads(tj_local.read_text(encoding="utf-8")))

                    # In-APK ARM64 real-kernel O1 benchmark reading packaged optimization_state.json.
                    o1_tag = f"o1_{wl_key}_g{g_idx+1}_{arm.lower()}"
                    o1_local = wl_perf_dir / f"g{g_idx+1}_{arm}_o1.json"
                    _run_android_intent_job(
                        adb, serial, o1_tag,
                        {
                            "mode": "o1_bench",
                            "policy": "SweepAlt",
                            "workload": wl_arg or "baseline",
                            "o1Warmup": 3,
                            "o1Runs": 9,
                            "o1BenchOut": f"p3_run/{o1_tag}/o1.json",
                        },
                        [],
                        [(f"p3_run/{o1_tag}/o1.json", o1_local)],
                        scratch_dir, timeout=180, activity=act,
                    )
                    o1_doc = json.loads(o1_local.read_text(encoding="utf-8"))
                    expected_o1 = arm == "N1"
                    if bool(o1_doc.get("o1Enabled")) != expected_o1:
                        a1_o1_confirmed_n1 = False
                        raise RuntimeError(f"Android APK O1 state mismatch on {arm}: expected o1Enabled={expected_o1}, got {o1_doc}")

                    p95_med = statistics.median(float(x["frameP95Ms"]) for x in run_timings)
                    p99_med = statistics.median(float(x["frameP99Ms"]) for x in run_timings)
                    rss_med = int(statistics.median(int(x["peakWorkingSetBytes"]) for x in run_timings))
                    grp_rec["arms"][arm] = {
                        "frameP95Ms": round(p95_med, 4),
                        "frameP99Ms": round(p99_med, 4),
                        "peakWorkingSetBytes": rss_med,
                        "gameplayStepP50Ms": round(float(o1_doc["gameplayStepP50Ms"]), 4),
                        "useOptimizedKernel": bool(o1_doc["o1Enabled"]),
                        "maxAllocBytes": int(o1_doc.get("maxAllocBytes", 0)),
                        "runs": run_timings,
                    }

                g_n0_p95.append(grp_rec["arms"]["N0"]["frameP95Ms"])
                g_n1_p95.append(grp_rec["arms"]["N1"]["frameP95Ms"])
                g_n0_p99.append(grp_rec["arms"]["N0"]["frameP99Ms"])
                g_n1_p99.append(grp_rec["arms"]["N1"]["frameP99Ms"])
                o1_groups.append((grp_rec["arms"]["N0"]["gameplayStepP50Ms"], grp_rec["arms"]["N1"]["gameplayStepP50Ms"]))
                if wl_key == "hr_1k":
                    o1_hr1k_groups.append((grp_rec["arms"]["N0"]["gameplayStepP50Ms"], grp_rec["arms"]["N1"]["gameplayStepP50Ms"]))
                    live_hr1k_p95_n0.append(grp_rec["arms"]["N0"]["frameP95Ms"])
                    live_hr1k_p95_n1.append(grp_rec["arms"]["N1"]["frameP95Ms"])
                    n0_peak_rss.append(grp_rec["arms"]["N0"]["peakWorkingSetBytes"])
                    n1_peak_rss.append(grp_rec["arms"]["N1"]["peakWorkingSetBytes"])
                raw_groups.append(grp_rec)
                print(f"[A1] 4/6 {wl_key} g{g_idx+1}/{len(orders)} done (N0 P95={grp_rec['arms']['N0']['frameP95Ms']}ms, N1 P95={grp_rec['arms']['N1']['frameP95Ms']}ms, O1 {grp_rec['arms']['N0']['gameplayStepP50Ms']}->{grp_rec['arms']['N1']['gameplayStepP50Ms']}ms).", file=sys.stderr, flush=True)

            wl_summary = {
                "n0GroupFrameP95Ms": g_n0_p95,
                "n1GroupFrameP95Ms": g_n1_p95,
                "n0GroupFrameP99Ms": g_n0_p99,
                "n1GroupFrameP99Ms": g_n1_p99,
                "n0GroupPeakRssBytes": [g["arms"]["N0"]["peakWorkingSetBytes"] for g in raw_groups],
                "n1GroupPeakRssBytes": [g["arms"]["N1"]["peakWorkingSetBytes"] for g in raw_groups],
                "liveFrameP95Paired": compute_paired_gain(list(zip(g_n0_p95, g_n1_p95))),
                "gameplayStepPaired": compute_paired_gain(o1_groups, min_improvement_pct=float(cfg["pairedBenchmark"]["autoOptMinImprovementPct"])),
                "groups": raw_groups,
            }
            (wl_perf_dir / "summary.json").write_text(json.dumps(wl_summary, indent=2) + "\n", encoding="utf-8")
            timing_workloads[wl_key] = wl_summary
            print(f"[A1] 4/6 Paired {wl_key} complete (N1 P95={g_n1_p95}, O1 gain={wl_summary['gameplayStepPaired'].get('medianImprovementPct')}%).", file=sys.stderr, flush=True)

        # 5. Windowed cold & warm launch (5x cold + 5x warm per arm via real MainActivity).
        launch_runs = int(cfg["launchAndSoak"]["minColdLaunchRuns"])
        launch_dir = a1_dir / "perf" / "launch"
        launch_dir.mkdir(parents=True, exist_ok=True)
        act_n0 = ensure_arm("N0")
        cold_n0, warm_n0 = _measure_android_windowed_launch(adb, serial, launch_runs, activity=act_n0)
        act_n1 = ensure_arm("N1")
        cold_n1, warm_n1 = _measure_android_windowed_launch(adb, serial, launch_runs, activity=act_n1)
        launch_eval = evaluate_launch_drift(cold_n0, cold_n1, warm_n0, warm_n1, float(cfg["launchAndSoak"]["maxLaunchRegressionPct"]), launch_runs)
        (launch_dir / "launch_summary.json").write_text(json.dumps(launch_eval, indent=2) + "\n", encoding="utf-8")
        print(f"[A1] 5/6 Launch complete (cold N0={statistics.median(cold_n0):.0f}ms N1={statistics.median(cold_n1):.0f}ms, warm N0={statistics.median(warm_n0):.0f}ms N1={statistics.median(warm_n1):.0f}ms).", file=sys.stderr, flush=True)

        # 6. Single-process resident soak on N1 Release HR-1K with periodic host adb PID/PSS/RSS/battery monitoring.
        soak_dir = a1_dir / "perf" / "soak"
        soak_dir.mkdir(parents=True, exist_ok=True)
        soak_target_sec = max(0.0, float(soak_minutes) * 60.0)
        soak_replay = soak_dir / "harbor_resident_soak.replay.json"
        _write_replay_file(soak_replay, json.loads((n0_proj / "atlantis.project.json").read_text(encoding="utf-8"))["entrySceneGuid"], 100_000_000)
        soak_raw_path = soak_dir / "resident_soak_raw.json"
        adb_samples: list[dict] = []
        last_tel_ts = -999.0
        last_log_ts = -999.0

        def poll_soak_telemetry(elapsed_sec: float) -> None:
            nonlocal last_tel_ts, last_log_ts
            if elapsed_sec - last_tel_ts >= 30.0:
                last_tel_ts = elapsed_sec
                rec = _sample_android_telemetry(adb, serial)
                rec["elapsedSec"] = round(elapsed_sec, 2)
                adb_samples.append(rec)
                if elapsed_sec - last_log_ts >= 300.0:
                    last_log_ts = elapsed_sec
                    print(f"[A1] 6/6 soak {elapsed_sec/60.0:.1f}/{soak_minutes:.1f} min (pid={rec['pid']}, pss={rec['pssMb']}MB, rss={rec['rssMb']}MB, temp={rec['batteryTempC']}C, batt={rec['batteryLevelPct']}%).", file=sys.stderr, flush=True)

        act_soak = ensure_arm("N1")
        soak_tag = "resident_soak_n1"
        soak_done = _run_android_intent_job(
            adb, serial, soak_tag,
            {
                "mode": "host",
                "policy": "SweepAlt",
                "workload": "hr_1k",
                "headless": True,
                "width": a1_w,
                "height": a1_h,
                "replay": f"p3_run/{soak_tag}/soak.replay.json",
                "exitOnComplete": True,
                "validation": False,
                "soakCycles": 2,
                "soakSeconds": soak_target_sec,
                "soakReport": f"p3_run/{soak_tag}/resident_soak_raw.json",
            },
            push_files=[(soak_replay, f"p3_run/{soak_tag}/soak.replay.json")],
            pull_files=[(f"p3_run/{soak_tag}/resident_soak_raw.json", soak_raw_path)],
            work_dir=scratch_dir,
            timeout=max(600, int(soak_target_sec) + 360),
            poll_interval=2.0,
            on_poll=poll_soak_telemetry,
            activity=act_soak,
        )
        observed_pids = sorted({int(s["pid"]) for s in adb_samples if s.get("pid") is not None})
        (soak_dir / "adb_telemetry.json").write_text(
            json.dumps({"schema": "atlantis.android_soak_adb_telemetry/1", "doneMarkerPid": soak_done.get("pid"), "observedPids": observed_pids, "samples": adb_samples}, indent=2) + "\n",
            encoding="utf-8",
        )
        soak_raw = json.loads(soak_raw_path.read_text(encoding="utf-8"))
        soak_eval = evaluate_soak_drift(
            soak_raw.get("samples", []),
            duration_minutes=float(soak_raw.get("durationSeconds", 0.0)) / 60.0,
            required_minutes=float(cfg["launchAndSoak"]["defaultSoakMinutes"]),
            max_p95_drift_pct=float(cfg["launchAndSoak"]["maxSoakP95DriftPct"]),
            max_rss_drift_pct=float(cfg["launchAndSoak"]["maxSoakRssDriftPct"]),
            p95_budget_ms=1000.0 / float(cfg["devices"]["A1"]["targetFps"]),
            p99_budget_ms=float(cfg["devices"]["A1"]["frameP99BudgetMs"]),
            window_minutes=float(cfg["launchAndSoak"].get("soakWindowMinutes", 5.0)),
            require_resident=True,
        )
        (soak_dir / "soak_summary.json").write_text(json.dumps(soak_eval, indent=2) + "\n", encoding="utf-8")
        print(f"[A1] 6/6 Resident soak complete (dur={soak_eval.get('durationMinutes')}min, cycles={len(soak_raw.get('samples', []))}, pids={observed_pids}, driftOk={soak_eval.get('windowDriftOk')}).", file=sys.stderr, flush=True)

        # 7. Optional comparable mobile browser timing JSON.
        mig_paired = None
        if android_browser_timing_json:
            bp = pathlib.Path(android_browser_timing_json)
            if bp.exists():
                mig_paired = json.loads(bp.read_text(encoding="utf-8"))
                (a1_dir / "perf" / "browser_migration.json").write_text(json.dumps(mig_paired, indent=2) + "\n", encoding="utf-8")

        med_rss_n0 = statistics.median(n0_peak_rss) if n0_peak_rss else 1
        med_rss_n1 = statistics.median(n1_peak_rss) if n1_peak_rss else 1
        rss_reg_pct = ((med_rss_n1 - med_rss_n0) / med_rss_n0) * 100.0 if med_rss_n0 > 0 else 0.0
        med_live_n0 = statistics.median(live_hr1k_p95_n0) if live_hr1k_p95_n0 else 1.0
        med_live_n1 = statistics.median(live_hr1k_p95_n1) if live_hr1k_p95_n1 else 1.0
        live_reg_pct = ((med_live_n1 - med_live_n0) / med_live_n0) * 100.0 if med_live_n0 > 0 else 0.0
        opt_thresh = float(cfg["pairedBenchmark"]["autoOptMinImprovementPct"])

        return {
            "apkBuildStatus": "Build PASS",
            "deviceInfo": dev_info,
            "semanticParityPassed": parity_ok,
            "packageClosurePassed": clos_n0["ok"] and clos_n1["ok"],
            "vvlErrors": vvl_errors,
            "vvlLoadedConfirmed": vvl_loaded,
            "visualParityPassed": visual_ok,
            "hr1kWorkloadPassed": hr1k_wl_ok,
            "o1EnabledInN1": opt_o1_enabled_in_n1 and a1_o1_confirmed_n1,
            "timingWorkloads": timing_workloads,
            "autoOptPaired": compute_paired_gain(o1_hr1k_groups, min_improvement_pct=opt_thresh),
            "packageSizeRegressionPct": round(pkg_reg_pct, 4),
            "peakRssRegressionPct": round(rss_reg_pct, 4),
            "liveFrameP95RegressionPct": round(live_reg_pct, 4),
            "launch": launch_eval,
            "soak": soak_eval,
            "migrationPaired": mig_paired,
        }
    finally:
        _set_android_vvl_layers(adb, serial, False)
        _set_android_stayon(adb, serial, False, restore_timeout=saved_screen_timeout)
        _adb(adb, serial, ["shell", "cmd", "deviceidle", "whitelist", f"-{ANDROID_PKG}"], timeout=15)
        _adb(adb, serial, ["shell", "am", "force-stop", ANDROID_PKG], timeout=20)
        _adb(adb, serial, ["shell", f"rm -rf '{ANDROID_EXT_FILES}/p3_run'"], timeout=20)


def run_live_campaign(args: argparse.Namespace) -> int:
    cfg = load_p3_config(pathlib.Path(args.config))
    out_dir = pathlib.Path(args.out).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)
    relocated_cwd = out_dir / "relocated_cwd"
    relocated_cwd.mkdir(parents=True, exist_ok=True)

    sdk_dir = pathlib.Path(args.sdk).resolve()
    proj_tool = sdk_dir / "bin" / ("atlantis_project.exe" if os.name == "nt" else "atlantis_project")
    cli_dll = pathlib.Path(args.cli_dll).resolve()
    harbor_src = pathlib.Path(args.harbor_project).resolve()
    harbor_proto = pathlib.Path(args.harbor_proto).resolve()

    run_id = out_dir.name
    started_utc = datetime.now(timezone.utc).isoformat()
    t0 = time.monotonic()

    host_info = {
        "schema": "atlantis.p3_host/1",
        "platform": platform.platform(),
        "machine": platform.machine(),
        "python": sys.version.split()[0],
        "cpuCount": os.cpu_count(),
        "sdkDir": str(sdk_dir),
    }
    (out_dir / "host.json").write_text(json.dumps(host_info, indent=2) + "\n", encoding="utf-8")

    # 1. Stage immutable N0 copy and optimized N1 candidate via offline optimizer.
    n0_proj = out_dir / "staging" / "harbor_n0"
    n1_proj = out_dir / "staging" / "harbor_n1"
    shutil.copytree(harbor_src, n0_proj, ignore=shutil.ignore_patterns(".atlantis", "bin", "obj"), dirs_exist_ok=True)
    rc_an, an_data = _run_cli_json(cli_dll, ["optimize-analyze", "--project", str(n0_proj)])
    rc_pl, pl_data = _run_cli_json(cli_dll, ["optimize-plan", "--project", str(n0_proj)])
    rc_ap, ap_data = _run_cli_json(cli_dll, ["optimize-apply", "--project", str(n0_proj), "--out", str(n1_proj), "--overwrite"])
    rc_ve, ve_data = _run_cli_json(cli_dll, ["optimize-verify", "--baseline", str(n0_proj), "--candidate", str(n1_proj), "--prototype", str(harbor_proto)])
    if not (rc_an == 0 and rc_pl == 0 and rc_ap == 0 and rc_ve == 0):
        raise RuntimeError(f"Optimization pipeline failed (rc={rc_an}/{rc_pl}/{rc_ap}/{rc_ve}): {ve_data}")
    opt_dir = out_dir / "optimizer"
    opt_dir.mkdir(parents=True, exist_ok=True)
    (opt_dir / "analyze.json").write_text(json.dumps(an_data, indent=2) + "\n", encoding="utf-8")
    (opt_dir / "plan.json").write_text(json.dumps(pl_data, indent=2) + "\n", encoding="utf-8")
    (opt_dir / "apply.json").write_text(json.dumps(ap_data, indent=2) + "\n", encoding="utf-8")
    (opt_dir / "verify.json").write_text(json.dumps(ve_data, indent=2) + "\n", encoding="utf-8")

    proj_meta = json.loads((n0_proj / "atlantis.project.json").read_text(encoding="utf-8"))
    replay_path = out_dir / "perf" / "harbor_1805.replay.json"
    _write_replay_file(replay_path, proj_meta["entrySceneGuid"], 1805)
    res_w1 = args.resolution or cfg["devices"]["W1"]["defaultResolution"]

    if getattr(args, "a1_only", False):
        w1_probe = {"blockedReason": "W1 skipped (--a1-only)."}
        (out_dir / "w1_probe.json").write_text(json.dumps(w1_probe, indent=2) + "\n", encoding="utf-8")
        w1_verdicts = evaluate_device_verdicts("W1", cfg, w1_probe)
        a1_evidence = run_android_a1_live(
            cfg=cfg,
            sdk_dir=sdk_dir,
            proj_tool=proj_tool,
            n0_proj=n0_proj,
            n1_proj=n1_proj,
            harbor_proto=harbor_proto,
            replay_path=replay_path,
            serial=getattr(args, "android_serial", ""),
            runs_per_group=int(args.runs_per_group),
            soak_minutes=float(getattr(args, "a1_soak_minutes", 30.0)),
            a1_dir=out_dir / "a1",
            opt_o1_enabled_in_n1=bool(ve_data.get("data", {}).get("o1EnabledInN1", False)),
            android_browser_timing_json=getattr(args, "android_browser_timing_json", ""),
        )
        if a1_evidence.get("blockedReason"):
            (out_dir / "a1_probe.json").write_text(json.dumps(a1_evidence, indent=2) + "\n", encoding="utf-8")
        a1_verdicts = evaluate_device_verdicts("A1", cfg, a1_evidence)
        verdict_doc = {
            "schema": "atlantis.p3_campaign_verdict/1",
            "runId": run_id,
            "startedUtc": started_utc,
            "elapsedSec": round(time.monotonic() - t0, 2),
            "configSchema": cfg["schema"],
            "devices": {"W1": w1_verdicts, "A1": a1_verdicts},
            "closedLoopOk": True,
            "w1Probe": w1_probe,
            "a1Evidence": a1_evidence,
        }
        (out_dir / "verdict.json").write_text(json.dumps(verdict_doc, indent=2) + "\n", encoding="utf-8")
        (out_dir / "run.json").write_text(
            json.dumps(
                {
                    "schema": "atlantis.p3_run_manifest/1",
                    "runId": run_id,
                    "startedUtc": started_utc,
                    "elapsedSec": verdict_doc["elapsedSec"],
                    "a1Only": True,
                    "a1SoakMinutesRequested": float(getattr(args, "a1_soak_minutes", 30.0)),
                    "androidSerial": getattr(args, "android_serial", ""),
                    "verdictPath": str(out_dir / "verdict.json"),
                },
                indent=2,
            ) + "\n",
            encoding="utf-8",
        )
        print(json.dumps({"runId": run_id, "devices": verdict_doc["devices"]}, indent=2))
        any_fail = any(
            a1_verdicts[k]["status"] == "FAIL"
            for k in ("native_deliverable", "auto_opt_effective", "migration_gain_established")
        )
        return EXIT_FAIL if any_fail else EXIT_PASS

    # 2. Publish relocated Windows packages for N0 and N1 & enforce closure quarantine.
    pkg_n0 = out_dir / "packages" / "win_n0"
    pkg_n1 = out_dir / "packages" / "win_n1"
    for src_p, dst_p in ((n0_proj, pkg_n0), (n1_proj, pkg_n1)):
        p_res = _run_checked([str(proj_tool), "publish", "--project", str(src_p), "--out", str(dst_p), "--target", "windows", "--config", "Release", "--sdk", str(sdk_dir)], timeout=300)
        if p_res.returncode != 0:
            raise RuntimeError(f"atlantis_project publish failed for '{src_p}': {p_res.stdout}\n{p_res.stderr}")

    req_files = [
        "HarborRush.exe",
        "atlantis_runtime_capi.dll",
        "cooked/asset_catalog.txt",
        "shaders/shader_manifest.json",
        "gameplay/behavior/behavior_ir.json",
        "gameplay/schedules/baseline.schedule.json",
        "gameplay/schedules/hr_1k.schedule.json",
    ]
    clos_n0 = check_package_closure(pkg_n0, cfg["forbiddenPackageEntries"], req_files)
    clos_n1 = check_package_closure(pkg_n1, cfg["forbiddenPackageEntries"], req_files + ["gameplay/optimization/optimization_state.json"])
    pkg_reg_pct = ((clos_n1["totalBytes"] - clos_n0["totalBytes"]) / clos_n0["totalBytes"] * 100.0) if clos_n0["totalBytes"] > 0 else 0.0
    (out_dir / "packages" / "closure.json").write_text(
        json.dumps({"n0": clos_n0, "n1": clos_n1, "packageSizeRegressionPct": round(pkg_reg_pct, 4)}, indent=2) + "\n",
        encoding="utf-8",
    )

    exe_n0 = pkg_n0 / "HarborRush.exe"
    exe_n1 = pkg_n1 / "HarborRush.exe"
    rel_env = _clean_relocated_env()
    ticks = [int(t) for t in cfg["captureTicks"]]

    # 3. Validation build: VVL=0, live trace parity & 12-tick visual SSIM/MAE for HR-Play and HR-1K.
    vvl_errors = 0
    vvl_loaded_any = False
    visual_reports: dict[str, dict] = {}
    parity_ok = True
    for wl_key, wl_arg in (("hr_play", None), ("hr_1k", "hr_1k")):
        vis_dir = out_dir / "visual" / wl_key
        n0_dir, n1_dir, diff_dir = vis_dir / "n0", vis_dir / "n1", vis_dir / "diff"
        trace_n0 = out_dir / "parity" / f"{wl_key}_n0.trace.json"
        trace_n1 = out_dir / "parity" / f"{wl_key}_n1.trace.json"
        wl_rep = out_dir / "parity" / f"{wl_key}_n1.workload.json"
        caps_n0 = [(t, n0_dir / f"tick_{t}.png") for t in ticks]
        caps_n1 = [(t, n1_dir / f"tick_{t}.png") for t in ticks]

        r0 = _run_harbor_live(exe_n0, relocated_cwd, rel_env, replay_path, res_w1, "SweepAlt", wl_arg, validation=True, trace_out=trace_n0, captures=caps_n0)
        r1 = _run_harbor_live(exe_n1, relocated_cwd, rel_env, replay_path, res_w1, "SweepAlt", wl_arg, validation=True, trace_out=trace_n1, workload_report=wl_rep, captures=caps_n1)
        if r0.returncode != 0 or r1.returncode != 0:
            raise RuntimeError(f"Validation run failed on {wl_key}: N0={r0.returncode} N1={r1.returncode}\n{r0.stderr}\n{r1.stderr}")
        e0, l0 = _count_vvl_issues(r0.stdout + "\n" + r0.stderr)
        e1, l1 = _count_vvl_issues(r1.stdout + "\n" + r1.stderr)
        vvl_errors += e0 + e1
        vvl_loaded_any = vvl_loaded_any or l0 or l1

        t0_doc = json.loads(trace_n0.read_text(encoding="utf-8"))
        t1_doc = json.loads(trace_n1.read_text(encoding="utf-8"))
        if t0_doc["finalDigest"] != t1_doc["finalDigest"] or t0_doc.get("tickDigests") != t1_doc.get("tickDigests"):
            parity_ok = False
        if wl_key == "hr_play":
            gold = json.loads((harbor_proto / "golden_traces" / "SweepAlt.trace.json").read_text(encoding="utf-8"))
            if gold["finalDigest"] != t1_doc["finalDigest"] or gold.get("tickDigests") != t1_doc.get("tickDigests"):
                parity_ok = False

        pairs = [(t, n0_dir / f"tick_{t}.png", n1_dir / f"tick_{t}.png") for t in ticks]
        vrep = compare_frames.compare_frame_pairs(
            pairs,
            min_ssim=float(cfg["visualGate"]["n0VsN1MinSsim"]),
            max_mae_255=float(cfg["visualGate"]["n0VsN1MaxChannelMae255"]),
            min_ticks=int(cfg["visualGate"]["minCaptureTicks"]),
            window_size=int(cfg["visualGate"]["ssimWindowSize"]),
            diff_dir=diff_dir,
            diff_gain=int(cfg["visualGate"]["diffAmplifyGain"]),
            expected_ticks=ticks,
        )
        (vis_dir / "visual_parity_report.json").write_text(json.dumps(vrep, indent=2) + "\n", encoding="utf-8")
        visual_reports[wl_key] = vrep

    visual_ok = all(r["ok"] for r in visual_reports.values())
    hr1k_wl_doc = json.loads((out_dir / "parity" / "hr_1k_n1.workload.json").read_text(encoding="utf-8"))
    hr1k_wl_ok, hr1k_wl_errs = evaluate_hr1k_workload_report(
        hr1k_wl_doc, int(cfg["workloads"]["hr_1k"]["requiredConcurrentUnits"])
    )
    (out_dir / "parity" / "vvl_summary.json").write_text(
        json.dumps(
            {
                "schema": "atlantis.p3_vvl_summary/1",
                "vvlErrors": vvl_errors,
                "vvlLoadedConfirmed": vvl_loaded_any,
                "hr1kWorkloadPassed": hr1k_wl_ok,
                "hr1kWorkloadErrors": hr1k_wl_errs,
                "goldenHrPlaySweepDigest": json.loads((harbor_proto / "golden_traces" / "SweepAlt.trace.json").read_text(encoding="utf-8"))["finalDigest"],
            },
            indent=2,
        )
        + "\n",
        encoding="utf-8",
    )

    # 4. Timing build (--no-validation): paired interleaved N0 vs N1 groups for live GameHost & O1 gameplay kernel.
    orders = cfg["pairedBenchmark"]["interleaveOrders"]
    measured_per_group = int(args.runs_per_group)
    timing_workloads: dict[str, dict] = {}
    o1_hr1k_groups: list[tuple[float, float]] = []
    live_hr1k_p95_n0: list[float] = []
    live_hr1k_p95_n1: list[float] = []
    n0_peak_rss: list[int] = []
    n1_peak_rss: list[int] = []

    for wl_key, wl_arg in (("hr_play", None), ("hr_1k", "hr_1k")):
        wl_perf_dir = out_dir / "perf" / wl_key
        wl_perf_dir.mkdir(parents=True, exist_ok=True)
        g_n0_p95, g_n1_p95, g_n0_p99, g_n1_p99 = [], [], [], []
        o1_groups: list[tuple[float, float]] = []
        raw_groups: list[dict] = []

        for g_idx, order in enumerate(orders):
            grp_rec: dict = {"group": g_idx + 1, "order": order, "arms": {}}
            for arm in order:
                exe = exe_n0 if arm == "N0" else exe_n1
                # Warmup 1 full replay before measured runs.
                w_res = _run_harbor_live(exe, relocated_cwd, rel_env, replay_path, res_w1, "SweepAlt", wl_arg, validation=False)
                if w_res.returncode != 0:
                    raise RuntimeError(f"Timing warmup failed ({wl_key} g{g_idx+1} {arm}): {w_res.stderr}")
                run_timings: list[dict] = []
                for r_idx in range(measured_per_group):
                    tj = wl_perf_dir / f"g{g_idx+1}_{arm}_r{r_idx+1}.timing.json"
                    m_res = _run_harbor_live(exe, relocated_cwd, rel_env, replay_path, res_w1, "SweepAlt", wl_arg, validation=False, timing_json=tj)
                    if m_res.returncode != 0 or not tj.exists():
                        raise RuntimeError(f"Timing run failed ({wl_key} g{g_idx+1} {arm} r{r_idx+1}): {m_res.stderr}")
                    td = json.loads(tj.read_text(encoding="utf-8"))
                    run_timings.append(td)

                p95_med = statistics.median(float(x["frameP95Ms"]) for x in run_timings)
                p99_med = statistics.median(float(x["frameP99Ms"]) for x in run_timings)
                rss_med = int(statistics.median(int(x["peakWorkingSetBytes"]) for x in run_timings))
                # Paired gameplay-step kernel timing against each arm's ACTUAL packaged project (--kernel auto, Spec 0384 R1 / B2).
                arm_proj = n0_proj if arm == "N0" else n1_proj
                o1_args = ["optimize-bench-o1", "--project", str(arm_proj), "--kernel", "auto", "--policy", "SweepAlt", "--warmup", "5", "--runs", "11"]
                if wl_arg:
                    o1_args.extend(["--workload", wl_arg])
                rc_o1, o1_res = _run_cli_json(cli_dll, o1_args)
                if rc_o1 != 0:
                    raise RuntimeError(f"optimize-bench-o1 failed ({wl_key} {arm}): {o1_res}")
                expected_o1 = arm == "N1"
                if bool(o1_res["data"].get("useOptimizedKernel")) != expected_o1:
                    raise RuntimeError(f"Package O1 state mismatch on {arm}: expected useOptimizedKernel={expected_o1}, got {o1_res['data']}")
                o1_p50 = float(o1_res["data"]["p50Ms"])
                grp_rec["arms"][arm] = {
                    "frameP95Ms": round(p95_med, 4),
                    "frameP99Ms": round(p99_med, 4),
                    "peakWorkingSetBytes": rss_med,
                    "gameplayStepP50Ms": round(o1_p50, 4),
                    "useOptimizedKernel": bool(o1_res["data"]["useOptimizedKernel"]),
                    "maxAllocBytes": int(o1_res["data"]["maxAllocBytes"]),
                    "runs": run_timings,
                }
            g_n0_p95.append(grp_rec["arms"]["N0"]["frameP95Ms"])
            g_n1_p95.append(grp_rec["arms"]["N1"]["frameP95Ms"])
            g_n0_p99.append(grp_rec["arms"]["N0"]["frameP99Ms"])
            g_n1_p99.append(grp_rec["arms"]["N1"]["frameP99Ms"])
            o1_groups.append((grp_rec["arms"]["N0"]["gameplayStepP50Ms"], grp_rec["arms"]["N1"]["gameplayStepP50Ms"]))
            if wl_key == "hr_1k":
                o1_hr1k_groups.append((grp_rec["arms"]["N0"]["gameplayStepP50Ms"], grp_rec["arms"]["N1"]["gameplayStepP50Ms"]))
                live_hr1k_p95_n0.append(grp_rec["arms"]["N0"]["frameP95Ms"])
                live_hr1k_p95_n1.append(grp_rec["arms"]["N1"]["frameP95Ms"])
                n0_peak_rss.append(grp_rec["arms"]["N0"]["peakWorkingSetBytes"])
                n1_peak_rss.append(grp_rec["arms"]["N1"]["peakWorkingSetBytes"])
            raw_groups.append(grp_rec)

        wl_summary = {
            "n0GroupFrameP95Ms": g_n0_p95,
            "n1GroupFrameP95Ms": g_n1_p95,
            "n0GroupFrameP99Ms": g_n0_p99,
            "n1GroupFrameP99Ms": g_n1_p99,
            "n0GroupPeakRssBytes": [g["arms"]["N0"]["peakWorkingSetBytes"] for g in raw_groups],
            "n1GroupPeakRssBytes": [g["arms"]["N1"]["peakWorkingSetBytes"] for g in raw_groups],
            "liveFrameP95Paired": compute_paired_gain(list(zip(g_n0_p95, g_n1_p95))),
            "gameplayStepPaired": compute_paired_gain(o1_groups, min_improvement_pct=float(cfg["pairedBenchmark"]["autoOptMinImprovementPct"])),
            "groups": raw_groups,
        }
        (wl_perf_dir / "summary.json").write_text(json.dumps(wl_summary, indent=2) + "\n", encoding="utf-8")
        timing_workloads[wl_key] = wl_summary

    # 5. Cold & Warm launch (5x per arm, interleaved order to cancel thermal/cache drift).
    launch_runs = int(cfg["launchAndSoak"]["minColdLaunchRuns"])
    cold_n0, cold_n1, warm_n0, warm_n1 = [], [], [], []
    launch_dir = out_dir / "perf" / "launch"
    launch_dir.mkdir(parents=True, exist_ok=True)
    for idx in range(launch_runs):
        pair = (("n0", pkg_n0, cold_n0), ("n1", pkg_n1, cold_n1)) if idx % 2 == 0 else (("n1", pkg_n1, cold_n1), ("n0", pkg_n0, cold_n0))
        for arm, src_pkg, bucket in pair:
            # Fresh relocated copy per cold launch to avoid reusing prior run scratch state.
            cold_copy = launch_dir / f"cold_{arm}_{idx+1}"
            shutil.copytree(src_pkg, cold_copy, dirs_exist_ok=True)
            tj = launch_dir / f"cold_{arm}_{idx+1}.timing.json"
            r = _run_harbor_live(cold_copy / "HarborRush.exe", relocated_cwd, rel_env, replay_path, res_w1, "SweepAlt", None, validation=False, timing_json=tj, max_frames=3)
            if r.returncode != 0 or not tj.exists():
                raise RuntimeError(f"Cold launch failed ({arm} #{idx+1}): {r.stderr}")
            bucket.append(round(float(json.loads(tj.read_text(encoding="utf-8"))["startupMs"]), 4))
            shutil.rmtree(cold_copy, ignore_errors=True)
    # Prime warm runs once, then measure 5 interleaved consecutive warm starts.
    _run_harbor_live(exe_n0, relocated_cwd, rel_env, replay_path, res_w1, "SweepAlt", None, validation=False, max_frames=3)
    _run_harbor_live(exe_n1, relocated_cwd, rel_env, replay_path, res_w1, "SweepAlt", None, validation=False, max_frames=3)
    for idx in range(launch_runs):
        pair = (("n0", exe_n0, warm_n0), ("n1", exe_n1, warm_n1)) if idx % 2 == 0 else (("n1", exe_n1, warm_n1), ("n0", exe_n0, warm_n0))
        for arm, exe, bucket in pair:
            tj = launch_dir / f"warm_{arm}_{idx+1}.timing.json"
            r = _run_harbor_live(exe, relocated_cwd, rel_env, replay_path, res_w1, "SweepAlt", None, validation=False, timing_json=tj, max_frames=3)
            if r.returncode != 0 or not tj.exists():
                raise RuntimeError(f"Warm launch failed ({arm} #{idx+1}): {r.stderr}")
            bucket.append(round(float(json.loads(tj.read_text(encoding="utf-8"))["startupMs"]), 4))

    launch_eval = evaluate_launch_drift(cold_n0, cold_n1, warm_n0, warm_n1, float(cfg["launchAndSoak"]["maxLaunchRegressionPct"]), launch_runs)
    (launch_dir / "launch_summary.json").write_text(json.dumps(launch_eval, indent=2) + "\n", encoding="utf-8")

    # 6. Single-process resident soak stability window on relocated N1 HR-1K (Spec 0384 R2 / M3).
    soak_dir = out_dir / "perf" / "soak"
    soak_dir.mkdir(parents=True, exist_ok=True)
    soak_target_sec = max(0.0, float(args.soak_minutes) * 60.0)
    soak_replay = soak_dir / "harbor_resident_soak.replay.json"
    _write_replay_file(soak_replay, proj_meta["entrySceneGuid"], 100_000_000)
    soak_raw_path = soak_dir / "resident_soak_raw.json"
    soak_start = time.monotonic()
    soak_proc = _run_harbor_live(
        exe_n1,
        relocated_cwd,
        rel_env,
        soak_replay,
        res_w1,
        "SweepAlt",
        "hr_1k",
        validation=False,
        soak_cycles=4,
        soak_seconds=soak_target_sec,
        soak_report=soak_raw_path,
        timeout=max(600, int(soak_target_sec) + 300),
    )
    soak_elapsed_min = (time.monotonic() - soak_start) / 60.0
    if soak_proc.returncode != 0 or not soak_raw_path.exists():
        soak_samples = [{"cycle": 1, "exitCode": soak_proc.returncode or 1, "residentSingleProcess": False, "frameP95Ms": 0.0, "frameP99Ms": 0.0, "peakWorkingSetBytes": 0}]
        soak_dur_min = soak_elapsed_min
    else:
        soak_raw = json.loads(soak_raw_path.read_text(encoding="utf-8"))
        soak_samples = soak_raw.get("samples", [])
        soak_dur_min = float(soak_raw.get("durationSeconds", 0.0)) / 60.0
    soak_eval = evaluate_soak_drift(
        soak_samples,
        duration_minutes=soak_dur_min,
        required_minutes=float(cfg["launchAndSoak"]["defaultSoakMinutes"]),
        max_p95_drift_pct=float(cfg["launchAndSoak"]["maxSoakP95DriftPct"]),
        max_rss_drift_pct=float(cfg["launchAndSoak"]["maxSoakRssDriftPct"]),
        p95_budget_ms=1000.0 / float(cfg["devices"]["W1"]["targetFps"]),
        p99_budget_ms=float(cfg["devices"]["W1"]["frameP99BudgetMs"]),
        window_minutes=float(cfg["launchAndSoak"].get("soakWindowMinutes", 5.0)),
        require_resident=True,
    )
    (soak_dir / "soak_summary.json").write_text(json.dumps(soak_eval, indent=2) + "\n", encoding="utf-8")

    # 7. Closed-loop auto-optimization demo (P3.4): 3 mandatory rejections (infra-safe) + live N0 recovery + retained N1 + unseen holdout (B4).
    opt_thresh = float(cfg["pairedBenchmark"]["autoOptMinImprovementPct"])
    hr1k_paired = compute_paired_gain(o1_hr1k_groups, min_improvement_pct=opt_thresh)
    closed_loop = run_closed_loop_demo(
        cfg=cfg,
        cli_dll=cli_dll,
        proj_tool=proj_tool,
        sdk_dir=sdk_dir,
        n0_proj=n0_proj,
        n1_proj=n1_proj,
        harbor_proto=harbor_proto,
        exe_n0=exe_n0,
        exe_n1=exe_n1,
        n0_vis_dir=out_dir / "visual" / "hr_play" / "n0",
        n1_vis_reports=visual_reports,
        n0_hr_play_digest=json.loads((out_dir / "parity" / "hr_play_n0.trace.json").read_text(encoding="utf-8"))["finalDigest"],
        auto_opt_paired=hr1k_paired,
        replay_path=replay_path,
        res_w1=res_w1,
        relocated_cwd=relocated_cwd,
        rel_env=rel_env,
        out_dir=out_dir / "closed_loop",
    )
    (out_dir / "closed_loop.json").write_text(json.dumps(closed_loop, indent=2) + "\n", encoding="utf-8")

    # 8. Optional paired browser T data if supplied externally.
    migration_paired = None
    if args.browser_timing_json:
        bp = pathlib.Path(args.browser_timing_json)
        if bp.exists():
            migration_paired = json.loads(bp.read_text(encoding="utf-8"))
            (out_dir / "perf" / "browser_migration.json").write_text(json.dumps(migration_paired, indent=2) + "\n", encoding="utf-8")

    # 9. Android A1 live execution (--run-a1) or honest probe (BLOCKED by default, ADR 0414 D2).
    if getattr(args, "run_a1", False):
        a1_probe = run_android_a1_live(
            cfg=cfg,
            sdk_dir=sdk_dir,
            proj_tool=proj_tool,
            n0_proj=n0_proj,
            n1_proj=n1_proj,
            harbor_proto=harbor_proto,
            replay_path=replay_path,
            serial=getattr(args, "android_serial", ""),
            runs_per_group=int(args.runs_per_group),
            soak_minutes=float(getattr(args, "a1_soak_minutes", 30.0)),
            a1_dir=out_dir / "a1",
            opt_o1_enabled_in_n1=bool(ve_data.get("data", {}).get("o1EnabledInN1", False)),
            android_browser_timing_json=getattr(args, "android_browser_timing_json", ""),
        )
        if a1_probe.get("blockedReason"):
            (out_dir / "a1_probe.json").write_text(json.dumps(a1_probe, indent=2) + "\n", encoding="utf-8")
    else:
        a1_probe = probe_android_a1(sdk_dir, n1_proj, out_dir)
        (out_dir / "a1_probe.json").write_text(json.dumps(a1_probe, indent=2) + "\n", encoding="utf-8")

    # 10. Compute strictly separated 3 verdicts per device.
    med_rss_n0 = statistics.median(n0_peak_rss) if n0_peak_rss else 1
    med_rss_n1 = statistics.median(n1_peak_rss) if n1_peak_rss else 1
    rss_reg_pct = ((med_rss_n1 - med_rss_n0) / med_rss_n0) * 100.0 if med_rss_n0 > 0 else 0.0
    med_live_n0 = statistics.median(live_hr1k_p95_n0) if live_hr1k_p95_n0 else 1.0
    med_live_n1 = statistics.median(live_hr1k_p95_n1) if live_hr1k_p95_n1 else 1.0
    live_reg_pct = ((med_live_n1 - med_live_n0) / med_live_n0) * 100.0 if med_live_n0 > 0 else 0.0

    w1_evidence = {
        "semanticParityPassed": parity_ok and ve_data.get("ok", False),
        "packageClosurePassed": clos_n0["ok"] and clos_n1["ok"],
        "vvlErrors": vvl_errors,
        "vvlLoadedConfirmed": vvl_loaded_any,
        "visualParityPassed": visual_ok,
        "hr1kWorkloadPassed": hr1k_wl_ok,
        "o1EnabledInN1": bool(ve_data.get("data", {}).get("o1EnabledInN1", False)),
        "timingWorkloads": timing_workloads,
        "autoOptPaired": hr1k_paired,
        "packageSizeRegressionPct": round(pkg_reg_pct, 4),
        "peakRssRegressionPct": round(rss_reg_pct, 4),
        "liveFrameP95RegressionPct": round(live_reg_pct, 4),
        "launch": launch_eval,
        "soak": soak_eval,
        "migrationPaired": migration_paired,
    }
    w1_verdicts = evaluate_device_verdicts("W1", cfg, w1_evidence)
    a1_verdicts = evaluate_device_verdicts("A1", cfg, a1_probe)

    verdict_doc = {
        "schema": "atlantis.p3_campaign_verdict/1",
        "runId": run_id,
        "startedUtc": started_utc,
        "elapsedSec": round(time.monotonic() - t0, 2),
        "configSchema": cfg["schema"],
        "devices": {"W1": w1_verdicts, "A1": a1_verdicts},
        "closedLoopOk": closed_loop["ok"],
        "w1Evidence": w1_evidence,
        "a1Probe": a1_probe,
    }
    (out_dir / "verdict.json").write_text(json.dumps(verdict_doc, indent=2) + "\n", encoding="utf-8")
    (out_dir / "run.json").write_text(
        json.dumps(
            {
                "schema": "atlantis.p3_run_manifest/1",
                "runId": run_id,
                "startedUtc": started_utc,
                "elapsedSec": verdict_doc["elapsedSec"],
                "soakMinutesRequested": float(args.soak_minutes),
                "resolution": res_w1,
                "verdictPath": str(out_dir / "verdict.json"),
                "closedLoopPath": str(out_dir / "closed_loop.json"),
            },
            indent=2,
        )
        + "\n",
        encoding="utf-8",
    )

    print(json.dumps({"runId": run_id, "devices": verdict_doc["devices"], "closedLoopOk": closed_loop["ok"]}, indent=2))
    # Exit code semantics: 1 if any evaluated verdict FAILED or closed-loop FAILED; 0 otherwise.
    any_fail = not closed_loop["ok"]
    for dev in (w1_verdicts, a1_verdicts):
        for k in ("native_deliverable", "auto_opt_effective", "migration_gain_established"):
            if dev[k]["status"] == "FAIL":
                any_fail = True
    return EXIT_FAIL if any_fail else EXIT_PASS


def run_closed_loop_demo(
    cfg: dict,
    cli_dll: pathlib.Path,
    proj_tool: pathlib.Path,
    sdk_dir: pathlib.Path,
    n0_proj: pathlib.Path,
    n1_proj: pathlib.Path,
    harbor_proto: pathlib.Path,
    exe_n0: pathlib.Path,
    exe_n1: pathlib.Path,
    n0_vis_dir: pathlib.Path,
    n1_vis_reports: dict[str, dict],
    n0_hr_play_digest: str,
    auto_opt_paired: dict,
    replay_path: pathlib.Path,
    res_w1: str,
    relocated_cwd: pathlib.Path,
    rel_env: dict[str, str],
    out_dir: pathlib.Path,
) -> dict:
    """Execute P3.4 closed-loop separating infra failures from metric rejections, live N0 recovery & unseen holdout (Spec 0384 R2 / B4)."""
    out_dir.mkdir(parents=True, exist_ok=True)
    n0_digest = _sha256_dir(n0_proj)
    active_baseline_dir = out_dir / "active_baseline"
    shutil.copytree(n0_proj, active_baseline_dir, dirs_exist_ok=True)
    dispositions: list[dict] = []
    infra_errors: list[str] = []

    def recover_and_verify_n0(tag: str) -> bool:
        shutil.rmtree(active_baseline_dir, ignore_errors=True)
        shutil.copytree(n0_proj, active_baseline_dir, dirs_exist_ok=True)
        if _sha256_dir(active_baseline_dir) != n0_digest:
            return False
        rec_trace = out_dir / f"recovery_{tag}.trace.json"
        r_rec = _run_harbor_live(exe_n0, relocated_cwd, rel_env, replay_path, res_w1, "SweepAlt", None, validation=False, trace_out=rec_trace)
        if r_rec.returncode != 0 or not rec_trace.exists():
            return False
        return json.loads(rec_trace.read_text(encoding="utf-8")).get("finalDigest") == n0_hr_play_digest

    # Fault 1: semantic_divergence -> must be rejected by optimize-verify/select (not usage/process crash).
    bad_sem = out_dir / "cand_1_semantic_fault"
    shutil.copytree(n1_proj, bad_sem, dirs_exist_ok=True)
    ir_p = bad_sem / "gameplay" / "behavior" / "behavior_ir.json"
    ir_p.write_text(ir_p.read_text(encoding="utf-8").replace('"damage": 34', '"damage": 99', 1), encoding="utf-8")
    rc_sem, res_sem = _run_cli_json(cli_dll, ["optimize-verify", "--baseline", str(n0_proj), "--candidate", str(bad_sem), "--prototype", str(harbor_proto)])
    sem_valid_domain = rc_sem == 1 and res_sem.get("code") == "OPT_VERIFY_FAILED" and res_sem.get("data", {}).get("semanticPassed") is False
    if rc_sem not in (0, 1) or not isinstance(res_sem, dict) or "ok" not in res_sem:
        sem_disp = "INFRA_ERROR"
        infra_errors.append(f"cand_1_semantic_fault verify infra error (rc={rc_sem}).")
    elif sem_valid_domain:
        sem_disp = "REJECTED"
    else:
        sem_disp = "UNEXPECTED_PASS"
    dispositions.append({
        "candidate": "cand_1_semantic_fault",
        "faultKind": "semantic_divergence",
        "disposition": sem_disp,
        "reason": res_sem.get("message", "semantic divergence check"),
        "recoveredToN0": recover_and_verify_n0("cand1") if sem_disp == "REJECTED" else False,
    })

    # Fault 2: visual_degradation -> publish & capture MUST succeed and produce a decoded PNG failing SSIM/MAE (never INFRA_ERROR as REJECTED).
    bad_vis = out_dir / "cand_2_visual_fault"
    shutil.copytree(n1_proj, bad_vis, dirs_exist_ok=True)
    mat_p = bad_vis / "assets" / "materials" / "harborrush_mat0.material.txt"
    mat_txt = mat_p.read_text(encoding="utf-8")
    mutated_lines = [
        "base_color_factor: 1.0 0.0 1.0 1.0" if ln.startswith("base_color_factor:") else ln
        for ln in mat_txt.splitlines()
        if not ln.startswith("emissive_factor:")
    ]
    mutated_lines.append("emissive_factor: 1.0 0.0 1.0")
    mat_p.write_text("\n".join(mutated_lines) + "\n", encoding="utf-8")
    bad_vis_pkg = out_dir / "cand_2_visual_pkg"
    pub_vis = _run_checked([str(proj_tool), "publish", "--project", str(bad_vis), "--out", str(bad_vis_pkg), "--target", "windows", "--config", "Release", "--sdk", str(sdk_dir)], timeout=300)
    vis_fault_png = out_dir / "cand_2_tick_600.png"
    vis_check: dict = {"ok": False, "worstSsim": None, "worstChannelMae255": None, "errors": []}
    if pub_vis.returncode != 0:
        vis_disp = "INFRA_ERROR"
        vis_reason = f"Visual fault publish failed (rc={pub_vis.returncode})."
        infra_errors.append(vis_reason)
    else:
        cap_proc = _run_harbor_live(bad_vis_pkg / "HarborRush.exe", relocated_cwd, rel_env, replay_path, res_w1, "SweepAlt", None, validation=True, captures=[(600, vis_fault_png)])
        if cap_proc.returncode != 0 or not vis_fault_png.exists():
            vis_disp = "INFRA_ERROR"
            vis_reason = f"Visual fault capture failed (rc={cap_proc.returncode}, pngExists={vis_fault_png.exists()})."
            infra_errors.append(vis_reason)
        else:
            vis_check = compare_frames.compare_frame_pairs(
                [(600, n0_vis_dir / "tick_600.png", vis_fault_png)],
                min_ssim=float(cfg["visualGate"]["n0VsN1MinSsim"]),
                max_mae_255=float(cfg["visualGate"]["n0VsN1MaxChannelMae255"]),
                min_ticks=1,
                diff_dir=out_dir / "cand_2_diff",
            )
            frame0 = vis_check["frames"][0] if vis_check.get("frames") else {}
            if frame0.get("error") or vis_check.get("worstSsim") is None:
                vis_disp = "INFRA_ERROR"
                vis_reason = frame0.get("error", "Visual fault PNG decode error.")
                infra_errors.append(vis_reason)
            elif not vis_check["ok"]:
                vis_disp = "REJECTED"
                vis_reason = "; ".join(vis_check["errors"])
            else:
                vis_disp = "UNEXPECTED_PASS"
                vis_reason = "Visual fault unexpectedly passed SSIM/MAE thresholds."
    dispositions.append({
        "candidate": "cand_2_visual_fault",
        "faultKind": "visual_degradation",
        "disposition": vis_disp,
        "worstSsim": vis_check.get("worstSsim"),
        "worstChannelMae255": vis_check.get("worstChannelMae255"),
        "reason": vis_reason,
        "recoveredToN0": recover_and_verify_n0("cand2") if vis_disp == "REJECTED" else False,
    })

    # Fault 3: performance_regression -> build real --disable O1 candidate, evaluate through production optimize-select AND measured bench (no fallback constants!).
    bad_perf = out_dir / "cand_3_perf_regression"
    rc_bp, bp_res = _run_cli_json(cli_dll, ["optimize-apply", "--project", str(n0_proj), "--out", str(bad_perf), "--disable", "O1", "--overwrite"])
    rc_sel_bp, sel_bp_res = (
        _run_cli_json(cli_dll, ["optimize-select", "--baseline", str(n1_proj), "--candidates", str(bad_perf), "--prototype", str(harbor_proto)])
        if rc_bp == 0
        else (rc_bp, bp_res)
    )
    rc_fast, fast_res = _run_cli_json(cli_dll, ["optimize-bench-o1", "--project", str(n1_proj), "--kernel", "auto", "--workload", "hr_1k", "--policy", "SweepAlt", "--warmup", "5", "--runs", "11"])
    rc_slow, slow_res = (
        _run_cli_json(cli_dll, ["optimize-bench-o1", "--project", str(bad_perf), "--kernel", "auto", "--workload", "hr_1k", "--policy", "SweepAlt", "--warmup", "5", "--runs", "11"])
        if rc_bp == 0
        else (rc_bp, bp_res)
    )
    fast_ms: float | None = None
    slow_ms: float | None = None
    reg_pct: float | None = None
    if rc_bp != 0 or rc_sel_bp != 0 or rc_fast != 0 or rc_slow != 0:
        perf_disp = "INFRA_ERROR"
        perf_reason = f"Performance regression evaluation subprocess failed (rc={rc_bp}/{rc_sel_bp}/{rc_fast}/{rc_slow})."
        infra_errors.append(perf_reason)
    else:
        fast_ms = float(fast_res["data"]["p50Ms"])
        slow_ms = float(slow_res["data"]["p50Ms"])
        sel_rejected = bool(sel_bp_res.get("data", {}).get("retainedBaselineN0", False)) and int(sel_bp_res.get("data", {}).get("rejectedCount", 0)) == 1
        if not (_is_pos_finite(fast_ms) and _is_pos_finite(slow_ms)):
            perf_disp = "INFRA_ERROR"
            perf_reason = f"Non-positive measured timing (fast={fast_ms}, slow={slow_ms})."
            infra_errors.append(perf_reason)
        else:
            reg_pct = ((slow_ms - fast_ms) / fast_ms) * 100.0
            if reg_pct > float(cfg["pairedBenchmark"]["maxRegressionPct"]) and sel_rejected:
                perf_disp = "REJECTED"
                perf_reason = f"Measured primary metric regressed +{reg_pct:.2f}% > {cfg['pairedBenchmark']['maxRegressionPct']:.1f}% and production optimize-select retained baseline."
            else:
                perf_disp = "UNEXPECTED_PASS"
                perf_reason = f"regPct={reg_pct:.2f}%, selRejected={sel_rejected}."
    dispositions.append({
        "candidate": "cand_3_perf_regression",
        "faultKind": "performance_regression",
        "disposition": perf_disp,
        "baselineMs": round(fast_ms, 4) if fast_ms is not None else None,
        "candidateMs": round(slow_ms, 4) if slow_ms is not None else None,
        "regressionPct": round(reg_pct, 2) if reg_pct is not None else None,
        "reason": perf_reason,
        "recoveredToN0": recover_and_verify_n0("cand3") if perf_disp == "REJECTED" else False,
    })

    # Candidate 4: valid measured N1 candidate retained only if BOTH hr_play and hr_1k visual + paired threshold + selector pass.
    opt_thresh = float(cfg["pairedBenchmark"]["autoOptMinImprovementPct"])
    min_cons = int(cfg["pairedBenchmark"]["minConsistentGroups"])
    both_vis_ok = bool(n1_vis_reports.get("hr_play", {}).get("ok")) and bool(n1_vis_reports.get("hr_1k", {}).get("ok"))
    rc_sel_n1, sel_n1_res = _run_cli_json(cli_dll, ["optimize-select", "--baseline", str(n0_proj), "--candidates", str(n1_proj), "--prototype", str(harbor_proto)])
    sel_n1_ok = rc_sel_n1 == 0 and sel_n1_res.get("data", {}).get("retainedBaselineN0") is False
    n1_ok = (
        both_vis_ok
        and sel_n1_ok
        and float(auto_opt_paired.get("medianImprovementPct") or 0.0) >= opt_thresh
        and int(auto_opt_paired.get("groupsMeetingThreshold", 0)) >= min_cons
    )
    dispositions.append({
        "candidate": "cand_4_harbor_n1",
        "faultKind": None,
        "disposition": "RETAINED" if n1_ok else "REJECTED",
        "medianImprovementPct": auto_opt_paired.get("medianImprovementPct"),
        "groupsMeetingThreshold": auto_opt_paired.get("groupsMeetingThreshold"),
        "hrPlayWorstSsim": n1_vis_reports.get("hr_play", {}).get("worstSsim"),
        "hr1kWorstSsim": n1_vis_reports.get("hr_1k", {}).get("worstSsim"),
        "selectorAccepted": sel_n1_ok,
        "reason": "Passed production optimize-select, HR-Play + HR-1K 12-tick visual SSIM/MAE, and paired >=15% (4/5 groups) gates." if n1_ok else "Did not satisfy all promotion gates.",
        "recoveredToN0": False,
    })

    # Unseen holdout schedule verification on retained N1 vs N0 (never visible to optimize-select).
    ho_cfg = cfg["workloads"]["holdout"]
    holdout_policy = ho_cfg["policy"]
    holdout_sched_path = out_dir / "unseen_holdout.schedule.json"
    ho_sched_text = json.dumps(ho_cfg["scheduleDocument"], indent=2) + "\n"
    holdout_sched_path.write_text(ho_sched_text, encoding="utf-8")
    ho_sched_sha = hashlib.sha256(ho_sched_text.encode("utf-8")).hexdigest()
    ho_n0 = out_dir / "holdout_n0.trace.json"
    ho_n1 = out_dir / "holdout_n1.trace.json"
    r_ho0 = _run_harbor_live(exe_n0, relocated_cwd, rel_env, replay_path, res_w1, holdout_policy, None, validation=True, trace_out=ho_n0, schedule_path=holdout_sched_path)
    r_ho1 = _run_harbor_live(exe_n1, relocated_cwd, rel_env, replay_path, res_w1, holdout_policy, None, validation=True, trace_out=ho_n1, schedule_path=holdout_sched_path)
    holdout_ok = False
    if r_ho0.returncode == 0 and r_ho1.returncode == 0 and ho_n0.exists() and ho_n1.exists():
        d0 = json.loads(ho_n0.read_text(encoding="utf-8"))
        d1 = json.loads(ho_n1.read_text(encoding="utf-8"))
        holdout_ok = (
            d0.get("finalDigest") == d1.get("finalDigest")
            and d0.get("tickDigests") == d1.get("tickDigests")
            and d0.get("scheduleSha256") == ho_sched_sha
            and d1.get("scheduleSha256") == ho_sched_sha
        )

    rejected_kinds = [d["faultKind"] for d in dispositions if d["disposition"] == "REJECTED" and d["faultKind"]]
    retained = [d["candidate"] for d in dispositions if d["disposition"] == "RETAINED"]
    all_recovered = all(d["recoveredToN0"] for d in dispositions if d["disposition"] == "REJECTED")
    ok = (
        len(infra_errors) == 0
        and set(cfg["closedLoop"]["requiredRejections"]).issubset(set(rejected_kinds))
        and len(retained) >= int(cfg["closedLoop"]["minRetainedCandidates"])
        and all_recovered
        and holdout_ok
        and len(dispositions) <= int(cfg["closedLoop"]["maxExplorationCandidates"])
    )
    return {
        "schema": "atlantis.p3_closed_loop_report/1",
        "ok": ok,
        "infraErrors": infra_errors,
        "evaluatedCandidates": len(dispositions),
        "maxExplorationCandidates": int(cfg["closedLoop"]["maxExplorationCandidates"]),
        "rejectedFaultKinds": rejected_kinds,
        "retainedCandidates": retained,
        "allRejectionsRecoveredToN0": all_recovered,
        "holdout": {"schedule": ho_cfg["schedule"], "policy": holdout_policy, "scheduleSha256": ho_sched_sha, "passed": holdout_ok},
        "dispositions": dispositions,
    }


def _require_json(path: pathlib.Path, label: str) -> dict:
    if not path.exists():
        raise FileNotFoundError(f"Missing required raw artifact '{label}' at '{path}'.")
    return json.loads(path.read_text(encoding="utf-8"))


def _recompute_device_from_dir(device_id: str, base_dir: pathlib.Path, cfg: dict, opt_ver: dict) -> dict:
    """Reconstruct one device's evidence & verdicts strictly from raw disk files under base_dir (Spec 0384 B5 / Spec 0388 R3)."""
    prefix = f"{device_id.lower()}/" if device_id == "A1" else ""
    closure = _require_json(base_dir / "packages" / "closure.json", f"{prefix}packages/closure.json")
    vvl_sum = _require_json(base_dir / "parity" / "vvl_summary.json", f"{prefix}parity/vvl_summary.json")
    tr_play_n0 = _require_json(base_dir / "parity" / "hr_play_n0.trace.json", f"{prefix}parity/hr_play_n0.trace.json")
    tr_play_n1 = _require_json(base_dir / "parity" / "hr_play_n1.trace.json", f"{prefix}parity/hr_play_n1.trace.json")
    tr_1k_n0 = _require_json(base_dir / "parity" / "hr_1k_n0.trace.json", f"{prefix}parity/hr_1k_n0.trace.json")
    tr_1k_n1 = _require_json(base_dir / "parity" / "hr_1k_n1.trace.json", f"{prefix}parity/hr_1k_n1.trace.json")
    wl_1k_n1 = _require_json(base_dir / "parity" / "hr_1k_n1.workload.json", f"{prefix}parity/hr_1k_n1.workload.json")
    vis_play = _require_json(base_dir / "visual" / "hr_play" / "visual_parity_report.json", f"{prefix}visual/hr_play/visual_parity_report.json")
    vis_1k = _require_json(base_dir / "visual" / "hr_1k" / "visual_parity_report.json", f"{prefix}visual/hr_1k/visual_parity_report.json")
    perf_play = _require_json(base_dir / "perf" / "hr_play" / "summary.json", f"{prefix}perf/hr_play/summary.json")
    perf_1k = _require_json(base_dir / "perf" / "hr_1k" / "summary.json", f"{prefix}perf/hr_1k/summary.json")
    launch_raw = _require_json(base_dir / "perf" / "launch" / "launch_summary.json", f"{prefix}perf/launch/launch_summary.json")
    soak_raw = _require_json(base_dir / "perf" / "soak" / "resident_soak_raw.json", f"{prefix}perf/soak/resident_soak_raw.json")

    holdout_ok = True
    ho0_p = base_dir / "parity" / "holdout_n0.trace.json"
    ho1_p = base_dir / "parity" / "holdout_n1.trace.json"
    if device_id == "A1" or ho0_p.exists() or ho1_p.exists():
        ho0 = _require_json(ho0_p, f"{prefix}parity/holdout_n0.trace.json")
        ho1 = _require_json(ho1_p, f"{prefix}parity/holdout_n1.trace.json")
        holdout_ok = ho0.get("finalDigest") == ho1.get("finalDigest") and ho0.get("tickDigests") == ho1.get("tickDigests")

    sem_ok = (
        bool(opt_ver.get("ok"))
        and tr_play_n0.get("finalDigest") == tr_play_n1.get("finalDigest")
        and tr_play_n0.get("tickDigests") == tr_play_n1.get("tickDigests")
        and tr_1k_n0.get("finalDigest") == tr_1k_n1.get("finalDigest")
        and tr_1k_n0.get("tickDigests") == tr_1k_n1.get("tickDigests")
        and holdout_ok
        and (not vvl_sum.get("goldenHrPlaySweepDigest") or tr_play_n1.get("finalDigest") == vvl_sum["goldenHrPlaySweepDigest"])
    )
    min_cap = int(cfg["visualGate"]["minCaptureTicks"])
    vis_ok = (
        bool(vis_play.get("ok"))
        and int(vis_play.get("comparedFrames", 0)) >= min_cap
        and all(f.get("ok") for f in vis_play.get("frames", []))
        and bool(vis_1k.get("ok"))
        and int(vis_1k.get("comparedFrames", 0)) >= min_cap
        and all(f.get("ok") for f in vis_1k.get("frames", []))
    )
    hr1k_wl_ok, _ = evaluate_hr1k_workload_report(wl_1k_n1, int(cfg["workloads"]["hr_1k"]["requiredConcurrentUnits"]))
    clos_ok = bool(closure.get("n0", {}).get("ok")) and bool(closure.get("n1", {}).get("ok"))
    n0_bytes = float(closure.get("n0", {}).get("totalBytes", 0))
    n1_bytes = float(closure.get("n1", {}).get("totalBytes", 0))
    pkg_reg = ((n1_bytes - n0_bytes) / n0_bytes * 100.0) if n0_bytes > 0.0 else 0.0

    opt_thresh = float(cfg["pairedBenchmark"]["autoOptMinImprovementPct"])
    groups_1k = perf_1k.get("groups", [])
    raw_o1_pairs = [(float(g["arms"]["N0"]["gameplayStepP50Ms"]), float(g["arms"]["N1"]["gameplayStepP50Ms"])) for g in groups_1k]
    auto_opt_paired = compute_paired_gain(raw_o1_pairs, min_improvement_pct=opt_thresh)

    n0_rss = [float(g["arms"]["N0"]["peakWorkingSetBytes"]) for g in groups_1k]
    n1_rss = [float(g["arms"]["N1"]["peakWorkingSetBytes"]) for g in groups_1k]
    rss_reg = ((statistics.median(n1_rss) - statistics.median(n0_rss)) / statistics.median(n0_rss) * 100.0) if n0_rss and statistics.median(n0_rss) > 0 else None

    n0_p95 = [float(g["arms"]["N0"]["frameP95Ms"]) for g in groups_1k]
    n1_p95 = [float(g["arms"]["N1"]["frameP95Ms"]) for g in groups_1k]
    live_reg = ((statistics.median(n1_p95) - statistics.median(n0_p95)) / statistics.median(n0_p95) * 100.0) if n0_p95 and statistics.median(n0_p95) > 0 else None

    cold_d = launch_raw.get("cold") or {}
    warm_d = launch_raw.get("warm") or {}
    launch_eval = evaluate_launch_drift(
        [float(x) for x in cold_d.get("n0SamplesMs", [])],
        [float(x) for x in cold_d.get("n1SamplesMs", [])],
        [float(x) for x in warm_d.get("n0SamplesMs", [])],
        [float(x) for x in warm_d.get("n1SamplesMs", [])],
        float(cfg["launchAndSoak"]["maxLaunchRegressionPct"]),
        int(cfg["launchAndSoak"]["minColdLaunchRuns"]),
    )
    soak_eval = evaluate_soak_drift(
        soak_raw.get("samples", []),
        duration_minutes=float(soak_raw.get("durationSeconds", 0.0)) / 60.0,
        required_minutes=float(cfg["launchAndSoak"]["defaultSoakMinutes"]),
        max_p95_drift_pct=float(cfg["launchAndSoak"]["maxSoakP95DriftPct"]),
        max_rss_drift_pct=float(cfg["launchAndSoak"]["maxSoakRssDriftPct"]),
        p95_budget_ms=1000.0 / float(cfg["devices"][device_id]["targetFps"]),
        p99_budget_ms=float(cfg["devices"][device_id]["frameP99BudgetMs"]),
        window_minutes=float(cfg["launchAndSoak"].get("soakWindowMinutes", 5.0)),
        require_resident=True,
    )

    mig_path = base_dir / "perf" / "browser_migration.json"
    mig_paired = json.loads(mig_path.read_text(encoding="utf-8")) if mig_path.exists() else None

    o1_enabled_n1 = bool(opt_ver.get("data", {}).get("o1EnabledInN1", False))
    if device_id == "A1" and groups_1k:
        o1_enabled_n1 = o1_enabled_n1 and all(
            (g["arms"]["N0"].get("useOptimizedKernel") is False) and (g["arms"]["N1"].get("useOptimizedKernel") is True)
            for g in groups_1k
        )

    rebuilt_ev = {
        "apkBuildStatus": "Build PASS" if device_id == "A1" else None,
        "semanticParityPassed": sem_ok,
        "packageClosurePassed": clos_ok,
        "vvlErrors": int(vvl_sum.get("vvlErrors", 1)),
        "vvlLoadedConfirmed": bool(vvl_sum.get("vvlLoadedConfirmed", False)),
        "visualParityPassed": vis_ok,
        "hr1kWorkloadPassed": hr1k_wl_ok,
        "o1EnabledInN1": o1_enabled_n1,
        "timingWorkloads": {"hr_play": perf_play, "hr_1k": perf_1k},
        "autoOptPaired": auto_opt_paired,
        "packageSizeRegressionPct": round(pkg_reg, 4),
        "peakRssRegressionPct": round(rss_reg, 4) if rss_reg is not None else None,
        "liveFrameP95RegressionPct": round(live_reg, 4) if live_reg is not None else None,
        "launch": launch_eval,
        "soak": soak_eval,
        "migrationPaired": mig_paired,
    }
    return evaluate_device_verdicts(device_id, cfg, rebuilt_ev)


def recompute_verdicts_from_run_dir(run_dir: pathlib.Path, cfg: dict) -> dict:
    """Independently reconstruct W1 & A1 verdicts strictly from raw disk artifacts (Spec 0384 B5 / Spec 0388 R3)."""
    saved = _require_json(run_dir / "verdict.json", "verdict.json")
    opt_ver = _require_json(run_dir / "optimizer" / "verify.json", "optimizer/verify.json")

    if (run_dir / "w1_probe.json").exists() and not (run_dir / "packages" / "closure.json").exists():
        w1_v = evaluate_device_verdicts("W1", cfg, _require_json(run_dir / "w1_probe.json", "w1_probe.json"))
    else:
        w1_v = _recompute_device_from_dir("W1", run_dir, cfg, opt_ver)

    if (run_dir / "a1" / "packages" / "closure.json").exists():
        a1_v = _recompute_device_from_dir("A1", run_dir / "a1", cfg, opt_ver)
    else:
        a1_probe = _require_json(run_dir / "a1_probe.json", "a1_probe.json")
        a1_v = evaluate_device_verdicts("A1", cfg, a1_probe)

    return {
        "schema": "atlantis.p3_recomputed_verdict/1",
        "runId": saved.get("runId"),
        "recomputedFromRawArtifacts": True,
        "matchesSaved": (w1_v == saved["devices"]["W1"] and a1_v == saved["devices"]["A1"]),
        "devices": {"W1": w1_v, "A1": a1_v},
    }


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Run Spec 0380/0388 BR-P3 delivery, paired benchmark, soak & live Android A1 campaign.")
    ap.add_argument("--config", required=True, help="Path to frozen benchmarks/prototype_bridge/p3_config.json.")
    ap.add_argument("--recompute-dir", default="", help="Recompute verdicts from an existing run directory without rerunning.")
    ap.add_argument("--sdk", default="", help="Path to prebuilt Atlantis SDK directory.")
    ap.add_argument("--cli-dll", default="", help="Path to Atlantis.Experiment.Cli.dll.")
    ap.add_argument("--harbor-project", default="", help="Path to examples/csharp/HarborRush.")
    ap.add_argument("--harbor-proto", default="", help="Path to examples/threejs_prototypes/HarborRush.")
    ap.add_argument("--out", default="", help="Fresh output directory for this run.")
    ap.add_argument("--resolution", default="", help="Override W1 headless resolution (default from p3_config.json).")
    ap.add_argument("--runs-per-group", type=int, default=3, help="Measured live timing runs per arm per group.")
    ap.add_argument("--soak-minutes", type=float, default=30.0, help="W1 soak window duration in minutes (default 30).")
    ap.add_argument("--browser-timing-json", default="", help="Optional comparable paired W1 T vs N1 timing JSON.")
    ap.add_argument("--run-a1", action="store_true", help="Execute live physical Android A1 benchmark closure over adb.")
    ap.add_argument("--a1-only", action="store_true", help="Run live Android A1 campaign only (marks W1 BLOCKED/skipped).")
    ap.add_argument("--android-serial", default="", help="Explicit adb serial for Android A1 target device.")
    ap.add_argument("--a1-soak-minutes", type=float, default=30.0, help="Android A1 resident soak duration in minutes (default 30).")
    ap.add_argument("--android-browser-timing-json", default="", help="Optional comparable mobile browser A1 T vs N1 timing JSON.")
    args = ap.parse_args(argv)
    if args.a1_only:
        args.run_a1 = True
    try:
        if args.recompute_dir:
            cfg = load_p3_config(pathlib.Path(args.config))
            rec = recompute_verdicts_from_run_dir(pathlib.Path(args.recompute_dir), cfg)
            print(json.dumps(rec, indent=2))
            return EXIT_PASS if rec["matchesSaved"] else EXIT_FAIL
        for req in ("sdk", "cli_dll", "harbor_project", "harbor_proto", "out"):
            if not getattr(args, req):
                print(f"Missing required option '--{req.replace('_', '-')}'.", file=sys.stderr)
                return EXIT_USAGE
        return run_live_campaign(args)
    except Exception as exc:
        print(json.dumps({"ok": False, "error": str(exc)}), file=sys.stderr)
        return EXIT_FAIL


if __name__ == "__main__":
    sys.exit(main())
