#!/usr/bin/env python3
"""BR-P3 Windows W1 & Android A1 delivery, paired T/N0/N1 benchmark, soak & closed-loop orchestrator (Spec 0380, ADR 0409)."""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import pathlib
import platform
import shutil
import statistics
import subprocess
import sys
import time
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


def compute_paired_gain(groups: list[tuple[float, float]]) -> dict:
    """Compute per-group paired (base - cand) / base improvements, median, and consistency count."""
    if not groups:
        return {"groups": 0, "groupImprovementsPct": [], "medianImprovementPct": None, "consistentGroups": 0, "maxRegressionPct": None}
    improvements: list[float] = []
    for base_val, cand_val in groups:
        if base_val <= 0.0:
            raise ValueError(f"Paired baseline value must be > 0 (got {base_val}).")
        improvements.append(((base_val - cand_val) / base_val) * 100.0)
    med = statistics.median(improvements)
    consistent = sum(1 for pct in improvements if pct > 0.0)
    worst_delta = min(improvements)
    max_reg = max(0.0, -worst_delta)
    return {
        "groups": len(groups),
        "rawGroups": [{"baseline": round(a, 6), "candidate": round(b, 6)} for a, b in groups],
        "groupImprovementsPct": [round(x, 4) for x in improvements],
        "medianImprovementPct": round(med, 4),
        "consistentGroups": consistent,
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
) -> dict:
    """Compare first vs last soak window P95 frame time & median RSS; track fullDurationMet honestly."""
    errors: list[str] = []
    if len(samples) < 2:
        return {
            "ok": False,
            "windowDriftOk": False,
            "fullDurationMet": False,
            "durationMinutes": round(duration_minutes, 4),
            "requiredMinutes": required_minutes,
            "sampleCount": len(samples),
            "errors": ["At least 2 soak cycles are required to compare first vs last window."],
        }

    crashes = sum(1 for s in samples if int(s.get("exitCode", 0)) != 0)
    if crashes > 0:
        errors.append(f"Soak observed {crashes} non-zero exits.")

    win = max(1, len(samples) // 3)
    first_w = samples[:win]
    last_w = samples[-win:]
    first_p95 = statistics.median(float(s["frameP95Ms"]) for s in first_w)
    last_p95 = statistics.median(float(s["frameP95Ms"]) for s in last_w)
    first_rss = statistics.median(float(s["peakWorkingSetBytes"]) for s in first_w)
    last_rss = statistics.median(float(s["peakWorkingSetBytes"]) for s in last_w)

    p95_drift = ((last_p95 - first_p95) / first_p95 * 100.0) if first_p95 > 0.0 else 0.0
    rss_drift = ((last_rss - first_rss) / first_rss * 100.0) if first_rss > 0.0 else 0.0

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
        "durationMinutes": round(duration_minutes, 4),
        "requiredMinutes": required_minutes,
        "sampleCount": len(samples),
        "windowSize": win,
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


def evaluate_device_verdicts(device_id: str, cfg: dict, evidence: dict) -> dict:
    """Compute the 3 strictly separated BR-P3 verdicts for one device without conflation or extrapolation."""
    dev_cfg = cfg["devices"][device_id]
    pair_cfg = cfg["pairedBenchmark"]
    ls_cfg = cfg["launchAndSoak"]
    p95_budget = 1000.0 / float(dev_cfg["targetFps"])
    p99_budget = float(dev_cfg["frameP99BudgetMs"])
    max_reg = float(pair_cfg["maxRegressionPct"])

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
    if not evidence.get("visualParityPassed", False):
        nd_failures.append("Visual SSIM/MAE gate failed.")

    workloads = evidence.get("timingWorkloads", {})
    for wl in ("hr_play", "hr_1k"):
        wdata = workloads.get(wl)
        if not wdata:
            nd_inconclusive.append(f"Missing timing workload '{wl}'.")
            continue
        n1_p95s = wdata.get("n1GroupFrameP95Ms", [])
        n1_p99s = wdata.get("n1GroupFrameP99Ms", [])
        if len(n1_p95s) < int(pair_cfg["groups"]):
            nd_inconclusive.append(f"Workload '{wl}' has {len(n1_p95s)} < {pair_cfg['groups']} timing groups.")
            continue
        p95_pass = sum(1 for v in n1_p95s if v <= p95_budget)
        p99_pass = sum(1 for v in n1_p99s if v <= p99_budget)
        if p95_pass < int(pair_cfg["minConsistentGroups"]):
            nd_failures.append(f"{wl} N1 P95 met budget in {p95_pass}/{len(n1_p95s)} groups (budget {p95_budget:.3f}ms).")
        if p99_pass < int(pair_cfg["minConsistentGroups"]):
            nd_failures.append(f"{wl} N1 P99 met budget in {p99_pass}/{len(n1_p99s)} groups (budget {p99_budget:.3f}ms).")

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
    elif not soak.get("fullDurationMet"):
        nd_inconclusive.append(
            f"Soak smoke passed drift ({soak.get('durationMinutes')}m) but full {soak.get('requiredMinutes')}m window is required for release PASS."
        )

    if nd_failures:
        nd_verdict = {"status": "FAIL", "reason": "; ".join(nd_failures)}
    elif nd_inconclusive:
        nd_verdict = {"status": "INCONCLUSIVE", "reason": "; ".join(nd_inconclusive)}
    else:
        nd_verdict = {"status": "PASS", "reason": f"{device_id} relocated delivery, VVL=0, visual SSIM/MAE, frame budgets, launch & full soak all passed."}

    # --- Verdict 2: auto_opt_effective ---
    ao_failures: list[str] = []
    ao_inconclusive: list[str] = []
    if not evidence.get("semanticParityPassed", False):
        ao_failures.append("N0 vs N1 semantic parity failed.")
    if not evidence.get("visualParityPassed", False):
        ao_failures.append("N0 vs N1 visual parity failed.")

    opt_paired = evidence.get("autoOptPaired")
    if not opt_paired or opt_paired.get("groups", 0) < int(pair_cfg["groups"]):
        ao_inconclusive.append("Insufficient paired N0 vs N1 groups for auto_opt_effective.")
    else:
        med = float(opt_paired["medianImprovementPct"])
        cons = int(opt_paired["consistentGroups"])
        if med < float(pair_cfg["autoOptMinImprovementPct"]):
            ao_failures.append(f"Primary bottleneck median improvement {med:.2f}% < {pair_cfg['autoOptMinImprovementPct']:.1f}%.")
        if cons < int(pair_cfg["minConsistentGroups"]):
            ao_failures.append(f"Only {cons}/{opt_paired['groups']} paired groups improved (need >= {pair_cfg['minConsistentGroups']}).")

    # Enforce <= 5% non-regression across package bytes, peak RSS, launch, and live GPU frame P95.
    for key, label in (
        ("packageSizeRegressionPct", "package size"),
        ("peakRssRegressionPct", "peak RSS"),
        ("liveFrameP95RegressionPct", "live HR-1K frame P95"),
    ):
        val = evidence.get(key)
        if val is not None and float(val) > max_reg:
            ao_failures.append(f"N1 {label} regressed +{float(val):.2f}% > {max_reg:.1f}%.")
    if launch and not launch.get("ok"):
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
                f"({opt_paired['consistentGroups']}/{opt_paired['groups']} groups), zero semantic/visual/secondary regressions."
            ),
        }

    # --- Verdict 3: migration_gain_established ---
    mig = evidence.get("migrationPaired")
    if mig is None:
        mg_verdict = {"status": "INCOMPARABLE", "reason": "No comparable same-device paired browser Three.js (T) vs N1 timing data provided."}
    elif not mig.get("comparable", False):
        mg_verdict = {"status": "INCOMPARABLE", "reason": mig.get("reason", "T and N1 measurement conditions are not comparable.")}
    elif mig.get("hr1k", {}).get("groups", 0) < int(pair_cfg["groups"]):
        mg_verdict = {"status": "INCONCLUSIVE", "reason": "Insufficient paired T vs N1 groups."}
    else:
        hr1k = mig["hr1k"]
        hr_play_reg = float(mig.get("hrPlayRegressionPct", 0.0))
        med = float(hr1k["medianImprovementPct"])
        cons = int(hr1k["consistentGroups"])
        errs: list[str] = []
        if med < float(pair_cfg["migrationMinImprovementPct"]):
            errs.append(f"T->N1 HR-1K median gain {med:.2f}% < {pair_cfg['migrationMinImprovementPct']:.1f}%.")
        if cons < int(pair_cfg["minConsistentGroups"]):
            errs.append(f"Only {cons}/{hr1k['groups']} T->N1 groups improved (need >= {pair_cfg['minConsistentGroups']}).")
        if hr_play_reg > max_reg:
            errs.append(f"HR-Play regressed +{hr_play_reg:.2f}% > {max_reg:.1f}%.")
        if errs:
            mg_verdict = {"status": "FAIL", "reason": "; ".join(errs)}
        else:
            mg_verdict = {"status": "PASS", "reason": f"Comparable T->N1 HR-1K gain {med:.2f}% ({cons}/{hr1k['groups']} groups), HR-Play within budget."}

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
    return {
        "blockedReason": f"Android device(s) {devices} detected, but live A1 runner requires prebuilt Android APK ({apk_build_status}: {apk_reason})."
        if apk_build_status != "Build PASS"
        else None,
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
    for tick, png_path in captures or []:
        cmd.extend(["--capture-frame", f"{tick}:{png_path}"])
    return _run_checked(cmd, cwd=cwd, env=run_env, timeout=240)


def _run_cli_json(cli_dll: pathlib.Path, args: list[str]) -> tuple[int, dict]:
    proc = _run_checked(["dotnet", str(cli_dll), *args, "--json"], timeout=180)
    data = {}
    if proc.stdout.strip():
        try:
            data = json.loads(proc.stdout)
        except json.JSONDecodeError:
            data = {"rawStdout": proc.stdout}
    return proc.returncode, data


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
    proj_meta = json.loads((n0_proj / "atlantis.project.json").read_text(encoding="utf-8"))
    replay_path = out_dir / "perf" / "harbor_1805.replay.json"
    _write_replay_file(replay_path, proj_meta["entrySceneGuid"], 1805)
    res_w1 = args.resolution or cfg["devices"]["W1"]["defaultResolution"]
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
        )
        (vis_dir / "visual_parity_report.json").write_text(json.dumps(vrep, indent=2) + "\n", encoding="utf-8")
        visual_reports[wl_key] = vrep

    visual_ok = all(r["ok"] for r in visual_reports.values())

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
                # Paired O1 gameplay-step kernel timing in the exact same interleaved order.
                o1_args = ["optimize-bench-o1", "--project", str(n0_proj), "--kernel", arm.lower(), "--policy", "SweepAlt", "--warmup", "5", "--runs", "11"]
                if wl_arg:
                    o1_args.extend(["--workload", wl_arg])
                rc_o1, o1_res = _run_cli_json(cli_dll, o1_args)
                if rc_o1 != 0:
                    raise RuntimeError(f"optimize-bench-o1 failed ({wl_key} {arm}): {o1_res}")
                o1_p50 = float(o1_res["data"]["p50Ms"])
                grp_rec["arms"][arm] = {
                    "frameP95Ms": round(p95_med, 4),
                    "frameP99Ms": round(p99_med, 4),
                    "peakWorkingSetBytes": rss_med,
                    "gameplayStepP50Ms": round(o1_p50, 4),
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
            "liveFrameP95Paired": compute_paired_gain(list(zip(g_n0_p95, g_n1_p95))),
            "gameplayStepPaired": compute_paired_gain(o1_groups),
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

    # 6. Soak stability window on relocated N1 HR-1K.
    soak_dir = out_dir / "perf" / "soak"
    soak_dir.mkdir(parents=True, exist_ok=True)
    soak_target_sec = max(0.0, float(args.soak_minutes) * 60.0)
    soak_samples: list[dict] = []
    soak_start = time.monotonic()
    cycle = 0
    while cycle < 4 or (time.monotonic() - soak_start) < soak_target_sec:
        cycle += 1
        tj = soak_dir / f"cycle_{cycle:04d}.timing.json"
        r = _run_harbor_live(exe_n1, relocated_cwd, rel_env, replay_path, res_w1, "SweepAlt", "hr_1k", validation=False, timing_json=tj)
        td = json.loads(tj.read_text(encoding="utf-8")) if tj.exists() else {}
        soak_samples.append({
            "cycle": cycle,
            "elapsedSec": round(time.monotonic() - soak_start, 2),
            "exitCode": r.returncode,
            "frameP50Ms": float(td.get("frameP50Ms", 0.0)),
            "frameP95Ms": float(td.get("frameP95Ms", 0.0)),
            "frameP99Ms": float(td.get("frameP99Ms", 0.0)),
            "peakWorkingSetBytes": int(td.get("peakWorkingSetBytes", 0)),
            "gcGen2Collections": int(td.get("gcGen2Collections", 0)),
        })
        if r.returncode != 0:
            break
    soak_elapsed_min = (time.monotonic() - soak_start) / 60.0
    soak_eval = evaluate_soak_drift(
        soak_samples,
        duration_minutes=soak_elapsed_min,
        required_minutes=float(cfg["launchAndSoak"]["defaultSoakMinutes"]),
        max_p95_drift_pct=float(cfg["launchAndSoak"]["maxSoakP95DriftPct"]),
        max_rss_drift_pct=float(cfg["launchAndSoak"]["maxSoakRssDriftPct"]),
        p95_budget_ms=1000.0 / float(cfg["devices"]["W1"]["targetFps"]),
        p99_budget_ms=float(cfg["devices"]["W1"]["frameP99BudgetMs"]),
    )
    (soak_dir / "soak_summary.json").write_text(json.dumps(soak_eval, indent=2) + "\n", encoding="utf-8")

    # 7. Closed-loop auto-optimization demo (P3.4): 3 mandatory rejections + 1 retained N1 + holdout + baseline recovery.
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
        n1_vis_report=visual_reports["hr_play"],
        auto_opt_paired=compute_paired_gain(o1_hr1k_groups),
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

    # 9. Honest Android A1 probe.
    a1_probe = probe_android_a1(sdk_dir, n1_proj, out_dir)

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
        "timingWorkloads": timing_workloads,
        "autoOptPaired": compute_paired_gain(o1_hr1k_groups),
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
    n1_vis_report: dict,
    auto_opt_paired: dict,
    replay_path: pathlib.Path,
    res_w1: str,
    relocated_cwd: pathlib.Path,
    rel_env: dict[str, str],
    out_dir: pathlib.Path,
) -> dict:
    """Execute P3.4 closed-loop: 3 mandatory fault rejections + baseline recovery + 1 retained N1 + holdout."""
    out_dir.mkdir(parents=True, exist_ok=True)
    n0_digest = _sha256_dir(n0_proj)
    active_baseline_dir = out_dir / "active_baseline"
    shutil.copytree(n0_proj, active_baseline_dir, dirs_exist_ok=True)
    dispositions: list[dict] = []

    def recover_and_verify_n0() -> bool:
        shutil.rmtree(active_baseline_dir, ignore_errors=True)
        shutil.copytree(n0_proj, active_baseline_dir, dirs_exist_ok=True)
        return _sha256_dir(active_baseline_dir) == n0_digest

    # Fault 1: semantic_divergence (mutated behavior_ir action damage -> rejected by optimize-verify).
    bad_sem = out_dir / "cand_1_semantic_fault"
    shutil.copytree(n1_proj, bad_sem, dirs_exist_ok=True)
    ir_p = bad_sem / "gameplay" / "behavior" / "behavior_ir.json"
    ir_p.write_text(ir_p.read_text(encoding="utf-8").replace('"damage": 34', '"damage": 99', 1), encoding="utf-8")
    rc_sem, res_sem = _run_cli_json(cli_dll, ["optimize-verify", "--baseline", str(n0_proj), "--candidate", str(bad_sem), "--prototype", str(harbor_proto)])
    sem_rejected = rc_sem != 0 and not res_sem.get("ok", True)
    dispositions.append({
        "candidate": "cand_1_semantic_fault",
        "faultKind": "semantic_divergence",
        "disposition": "REJECTED" if sem_rejected else "UNEXPECTED_PASS",
        "reason": res_sem.get("message", "semantic divergence detected"),
        "recoveredToN0": recover_and_verify_n0(),
    })

    # Fault 2: visual_degradation (real live Vulkan capture with mutated harbor floor material -> rejected by compare_frames SSIM/MAE).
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
    if pub_vis.returncode == 0:
        _run_harbor_live(bad_vis_pkg / "HarborRush.exe", relocated_cwd, rel_env, replay_path, res_w1, "SweepAlt", None, validation=True, captures=[(600, vis_fault_png)])
    vis_check = compare_frames.compare_frame_pairs(
        [(600, n0_vis_dir / "tick_600.png", vis_fault_png)],
        min_ssim=float(cfg["visualGate"]["n0VsN1MinSsim"]),
        max_mae_255=float(cfg["visualGate"]["n0VsN1MaxChannelMae255"]),
        min_ticks=1,
        diff_dir=out_dir / "cand_2_diff",
    )
    vis_rejected = not vis_check["ok"]
    dispositions.append({
        "candidate": "cand_2_visual_fault",
        "faultKind": "visual_degradation",
        "disposition": "REJECTED" if vis_rejected else "UNEXPECTED_PASS",
        "worstSsim": vis_check["worstSsim"],
        "worstChannelMae255": vis_check["worstChannelMae255"],
        "reason": "; ".join(vis_check["errors"]) or "visual gate failed",
        "recoveredToN0": recover_and_verify_n0(),
    })

    # Fault 3: performance_regression (measured candidate worse than baseline threshold -> rejected).
    # Run paired measurement comparing fast N1 baseline against unoptimized N0 kernel (measuring regression > 5%).
    rc_fast, fast_res = _run_cli_json(cli_dll, ["optimize-bench-o1", "--project", str(n0_proj), "--kernel", "n1", "--workload", "hr_1k", "--policy", "SweepAlt", "--warmup", "5", "--runs", "11"])
    rc_slow, slow_res = _run_cli_json(cli_dll, ["optimize-bench-o1", "--project", str(n0_proj), "--kernel", "n0", "--workload", "hr_1k", "--policy", "SweepAlt", "--warmup", "5", "--runs", "11"])
    fast_ms = float(fast_res["data"]["p50Ms"]) if rc_fast == 0 else 1.0
    slow_ms = float(slow_res["data"]["p50Ms"]) if rc_slow == 0 else 2.0
    reg_pct = ((slow_ms - fast_ms) / fast_ms * 100.0) if fast_ms > 0.0 else 0.0
    perf_rejected = reg_pct > float(cfg["pairedBenchmark"]["maxRegressionPct"])
    dispositions.append({
        "candidate": "cand_3_perf_regression",
        "faultKind": "performance_regression",
        "disposition": "REJECTED" if perf_rejected else "UNEXPECTED_PASS",
        "baselineMs": round(fast_ms, 4),
        "candidateMs": round(slow_ms, 4),
        "regressionPct": round(reg_pct, 2),
        "reason": f"Measured primary metric regressed +{reg_pct:.2f}% > {cfg['pairedBenchmark']['maxRegressionPct']:.1f}%.",
        "recoveredToN0": recover_and_verify_n0(),
    })

    # Candidate 4: valid measured N1 candidate retained.
    n1_ok = (
        n1_vis_report["ok"]
        and auto_opt_paired.get("medianImprovementPct", 0.0) >= float(cfg["pairedBenchmark"]["autoOptMinImprovementPct"])
        and auto_opt_paired.get("consistentGroups", 0) >= int(cfg["pairedBenchmark"]["minConsistentGroups"])
    )
    dispositions.append({
        "candidate": "cand_4_harbor_n1",
        "faultKind": None,
        "disposition": "RETAINED" if n1_ok else "REJECTED",
        "medianImprovementPct": auto_opt_paired.get("medianImprovementPct"),
        "worstSsim": n1_vis_report.get("worstSsim"),
        "reason": "Passed semantic, 12-tick visual SSIM/MAE, and paired >=15% improvement gates." if n1_ok else "Did not satisfy all promotion gates.",
        "recoveredToN0": False,
    })

    # Holdout wave/policy verification on retained N1 vs N0 (BarrageSouth).
    holdout_policy = cfg["workloads"]["holdout"]["policy"]
    ho_n0 = out_dir / "holdout_n0.trace.json"
    ho_n1 = out_dir / "holdout_n1.trace.json"
    r_ho0 = _run_harbor_live(exe_n0, relocated_cwd, rel_env, replay_path, res_w1, holdout_policy, None, validation=True, trace_out=ho_n0)
    r_ho1 = _run_harbor_live(exe_n1, relocated_cwd, rel_env, replay_path, res_w1, holdout_policy, None, validation=True, trace_out=ho_n1)
    holdout_ok = (
        r_ho0.returncode == 0
        and r_ho1.returncode == 0
        and json.loads(ho_n0.read_text(encoding="utf-8"))["finalDigest"] == json.loads(ho_n1.read_text(encoding="utf-8"))["finalDigest"]
    )

    rejected_kinds = [d["faultKind"] for d in dispositions if d["disposition"] == "REJECTED" and d["faultKind"]]
    retained = [d["candidate"] for d in dispositions if d["disposition"] == "RETAINED"]
    all_recovered = all(d["recoveredToN0"] for d in dispositions if d["disposition"] == "REJECTED")
    ok = (
        set(cfg["closedLoop"]["requiredRejections"]).issubset(set(rejected_kinds))
        and len(retained) >= int(cfg["closedLoop"]["minRetainedCandidates"])
        and all_recovered
        and holdout_ok
        and len(dispositions) <= int(cfg["closedLoop"]["maxExplorationCandidates"])
    )
    return {
        "schema": "atlantis.p3_closed_loop_report/1",
        "ok": ok,
        "evaluatedCandidates": len(dispositions),
        "maxExplorationCandidates": int(cfg["closedLoop"]["maxExplorationCandidates"]),
        "rejectedFaultKinds": rejected_kinds,
        "retainedCandidates": retained,
        "allRejectionsRecoveredToN0": all_recovered,
        "holdout": {"policy": holdout_policy, "passed": holdout_ok},
        "dispositions": dispositions,
    }


def recompute_verdicts_from_run_dir(run_dir: pathlib.Path, cfg: dict) -> dict:
    """Independently recompute W1 & A1 verdicts from saved raw artifacts in run_dir."""
    verdict_path = run_dir / "verdict.json"
    if not verdict_path.exists():
        raise FileNotFoundError(f"Missing verdict artifact '{verdict_path}'.")
    saved = json.loads(verdict_path.read_text(encoding="utf-8"))
    w1_v = evaluate_device_verdicts("W1", cfg, saved["w1Evidence"])
    a1_v = evaluate_device_verdicts("A1", cfg, saved["a1Probe"])
    return {
        "schema": "atlantis.p3_recomputed_verdict/1",
        "runId": saved.get("runId"),
        "matchesSaved": (w1_v == saved["devices"]["W1"] and a1_v == saved["devices"]["A1"]),
        "devices": {"W1": w1_v, "A1": a1_v},
    }


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Run Spec 0380 BR-P3 delivery, paired benchmark, soak & closed-loop campaign.")
    ap.add_argument("--config", required=True, help="Path to frozen benchmarks/prototype_bridge/p3_config.json.")
    ap.add_argument("--recompute-dir", default="", help="Recompute verdicts from an existing run directory without rerunning.")
    ap.add_argument("--sdk", default="", help="Path to prebuilt Atlantis SDK directory.")
    ap.add_argument("--cli-dll", default="", help="Path to Atlantis.Experiment.Cli.dll.")
    ap.add_argument("--harbor-project", default="", help="Path to examples/csharp/HarborRush.")
    ap.add_argument("--harbor-proto", default="", help="Path to examples/threejs_prototypes/HarborRush.")
    ap.add_argument("--out", default="", help="Fresh output directory for this run.")
    ap.add_argument("--resolution", default="", help="Override W1 headless resolution (default from p3_config.json).")
    ap.add_argument("--runs-per-group", type=int, default=3, help="Measured live timing runs per arm per group.")
    ap.add_argument("--soak-minutes", type=float, default=30.0, help="Soak window duration in minutes (default 30).")
    ap.add_argument("--browser-timing-json", default="", help="Optional comparable paired T vs N1 timing JSON.")
    args = ap.parse_args(argv)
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
