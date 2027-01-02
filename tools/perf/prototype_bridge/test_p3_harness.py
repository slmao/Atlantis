#!/usr/bin/env python3
"""Self-tests for Spec 0380 / ADR 0409 visual comparator, 3-verdict separation, soak/launch drift & closed-loop rules."""
from __future__ import annotations

import json
import pathlib
import struct
import subprocess
import sys
import tempfile
import zlib
from unittest import mock

SCRIPT_DIR = pathlib.Path(__file__).resolve().parent
REPO_ROOT = SCRIPT_DIR.parents[2]
sys.path.insert(0, str(SCRIPT_DIR))

import compare_frames  # noqa: E402
import run_p3_campaign  # noqa: E402


def _make_filtered_png(width: int, height: int, rgb: bytes, filter_type: int, color_type: int = 2) -> bytes:
    """Encode an 8-bit PNG using a specific PNG filter (0..4) and color_type (0/2/4/6) to exercise the decoder."""
    if color_type == 2:
        bpp = 3
        pixels = rgb
    elif color_type == 6:
        bpp = 4
        buf = bytearray(width * height * 4)
        for i in range(width * height):
            buf[i * 4 : i * 4 + 3] = rgb[i * 3 : i * 3 + 3]
            buf[i * 4 + 3] = 255
        pixels = bytes(buf)
    elif color_type == 0:
        bpp = 1
        pixels = bytes(rgb[0::3])
    elif color_type == 4:
        bpp = 2
        buf = bytearray(width * height * 2)
        for i in range(width * height):
            buf[i * 2] = rgb[i * 3]
            buf[i * 2 + 1] = 255
        pixels = bytes(buf)
    else:
        raise ValueError(color_type)

    stride = width * bpp
    raw = bytearray()
    prev = bytes(stride)
    for y in range(height):
        row = pixels[y * stride : (y + 1) * stride]
        raw.append(filter_type)
        if filter_type == 0:
            raw.extend(row)
        elif filter_type == 1:
            for i in range(stride):
                left = row[i - bpp] if i >= bpp else 0
                raw.append((row[i] - left) & 0xFF)
        elif filter_type == 2:
            for i in range(stride):
                raw.append((row[i] - prev[i]) & 0xFF)
        elif filter_type == 3:
            for i in range(stride):
                left = row[i - bpp] if i >= bpp else 0
                raw.append((row[i] - ((left + prev[i]) >> 1)) & 0xFF)
        elif filter_type == 4:
            for i in range(stride):
                left = row[i - bpp] if i >= bpp else 0
                up = prev[i]
                ul = prev[i - bpp] if i >= bpp else 0
                raw.append((row[i] - compare_frames._paeth(left, up, ul)) & 0xFF)
        prev = row

    ihdr = struct.pack(">IIBBBBB", width, height, 8, color_type, 0, 0, 0)
    idat = zlib.compress(bytes(raw))
    return (
        compare_frames.PNG_SIG
        + compare_frames._png_chunk(b"IHDR", ihdr)
        + compare_frames._png_chunk(b"IDAT", idat)
        + compare_frames._png_chunk(b"IEND", b"")
    )


def _gradient_rgb(w: int, h: int, delta: int = 0) -> bytes:
    buf = bytearray(w * h * 3)
    for y in range(h):
        for x in range(w):
            off = (y * w + x) * 3
            r = min(255, max(0, (x * 7 + y * 3) % 240 + delta))
            g = min(255, max(0, (x * 5 + y * 11) % 240))
            b = min(255, max(0, (x * 13 + y * 2) % 240))
            buf[off : off + 3] = bytes((r, g, b))
    return bytes(buf)


def test_png_filters_and_visual_gate(tmp: pathlib.Path) -> None:
    w, h = 32, 24
    rgb = _gradient_rgb(w, h)
    # Exercise all 5 PNG scanline filters (0..4) and RGB/RGBA color types.
    for flt in range(5):
        for ct in (2, 6):
            p = tmp / f"flt_{flt}_ct_{ct}.png"
            p.write_bytes(_make_filtered_png(w, h, rgb, flt, ct))
            dec = compare_frames.read_png_rgb(p)
            assert dec.width == w and dec.height == h and dec.rgb == rgb, f"PNG decode mismatch for flt={flt}, ct={ct}"

    # Grayscale & Gray+Alpha round-trip.
    gray_rgb = bytes(v for i in range(w * h) for v in ((i * 17) % 256,) * 3)
    for ct in (0, 4):
        p = tmp / f"gray_{ct}.png"
        p.write_bytes(_make_filtered_png(w, h, gray_rgb, 4, ct))
        assert compare_frames.read_png_rgb(p).rgb == gray_rgb

    # Identical pair -> SSIM=1.0, MAE=0.0; subtle 1/255 perturbation passes; visible shift fails.
    base = tmp / "base.png"
    same = tmp / "same.png"
    tiny = tmp / "tiny.png"
    bad = tmp / "bad.png"
    small = tmp / "small.png"
    compare_frames.write_png_rgb(base, w, h, rgb)
    compare_frames.write_png_rgb(same, w, h, rgb)
    compare_frames.write_png_rgb(tiny, w, h, _gradient_rgb(w, h, delta=1))
    compare_frames.write_png_rgb(bad, w, h, _gradient_rgb(w, h, delta=40))
    compare_frames.write_png_rgb(small, 16, 16, _gradient_rgb(16, 16))

    rep_same = compare_frames.compare_frame_pairs([(1, base, same)], 0.99, 2.0, min_ticks=1, diff_dir=tmp / "diffs")
    assert rep_same["ok"] and rep_same["worstSsim"] == 1.0 and rep_same["worstChannelMae255"] == 0.0
    assert (tmp / "diffs" / "diff_tick_1.png").exists()

    rep_tiny = compare_frames.compare_frame_pairs([(1, base, tiny)], 0.99, 2.0, min_ticks=1)
    assert rep_tiny["ok"] and rep_tiny["worstSsim"] >= 0.99 and rep_tiny["worstChannelMae255"] <= 1.0

    rep_bad = compare_frames.compare_frame_pairs([(1, base, bad)], 0.99, 2.0, min_ticks=1)
    assert not rep_bad["ok"] and rep_bad["verdict"] == "FAIL" and rep_bad["worstChannelMae255"] > 2.0

    # Fail-closed on dimension mismatch, missing file, insufficient ticks, duplicate tick/path reuse, and missing expected ticks (m2).
    assert not compare_frames.compare_frame_pairs([(1, base, small)], 0.99, 2.0, min_ticks=1)["ok"]
    assert not compare_frames.compare_frame_pairs([(1, base, tmp / "missing.png")], 0.99, 2.0, min_ticks=1)["ok"]
    assert not compare_frames.compare_frame_pairs([(1, base, same)], 0.99, 2.0, min_ticks=12)["ok"]

    # m2 repro: passing the exact same PNG file path 12 times MUST fail closed.
    dup_path_pairs = [(t, base, same) for t in range(1, 13)]
    rep_dup_path = compare_frames.compare_frame_pairs(dup_path_pairs, 0.99, 2.0, min_ticks=12)
    assert not rep_dup_path["ok"] and any("duplicate" in e.lower() for e in rep_dup_path["errors"])

    # Distinct per-tick PNG files whose pixels happen to be identical MUST pass when expected_ticks matches.
    distinct_pairs = []
    for t in (1, 60, 180):
        bp = tmp / f"base_t{t}.png"
        cp = tmp / f"cand_t{t}.png"
        compare_frames.write_png_rgb(bp, w, h, rgb)
        compare_frames.write_png_rgb(cp, w, h, rgb)
        distinct_pairs.append((t, bp, cp))
    assert compare_frames.compare_frame_pairs(distinct_pairs, 0.99, 2.0, min_ticks=3, expected_ticks=[1, 60, 180])["ok"]
    assert not compare_frames.compare_frame_pairs(distinct_pairs, 0.99, 2.0, min_ticks=3, expected_ticks=[1, 60, 301])["ok"]
    assert not compare_frames.compare_frame_pairs([(1, distinct_pairs[0][1], distinct_pairs[0][2]), (1, distinct_pairs[1][1], distinct_pairs[1][2])], 0.99, 2.0, min_ticks=2)["ok"]
    print("[PASS] test_png_filters_and_visual_gate")


def test_paired_launch_soak_and_closure(tmp: pathlib.Path) -> None:
    g = run_p3_campaign.compute_paired_gain([(10.0, 6.0), (10.0, 5.5), (10.0, 6.5), (10.0, 5.0), (10.0, 6.2)])
    assert g["groups"] == 5 and g["consistentGroups"] == 5 and abs(g["medianImprovementPct"] - 40.0) < 1e-6

    launch_ok = run_p3_campaign.evaluate_launch_drift([100, 102, 101, 99, 100], [101, 102, 100, 101, 100], [50, 51, 50, 49, 50], [50, 51, 50, 50, 51])
    assert launch_ok["ok"]
    launch_reg = run_p3_campaign.evaluate_launch_drift([100, 100, 100, 100, 100], [112, 112, 112, 112, 112], [50, 50, 50, 50, 50], [50, 50, 50, 50, 50])
    assert not launch_reg["ok"] and "Cold launch regressed" in launch_reg["errors"][0]

    soak_samples = [
        {"cycle": i + 1, "elapsedSec": float((i + 1) * 300), "exitCode": 0, "residentSingleProcess": True, "frameP95Ms": 2.0 + 0.01 * i, "frameP99Ms": 3.0, "peakWorkingSetBytes": 100_000_000 + i * 200_000}
        for i in range(6)
    ]
    soak_full = run_p3_campaign.evaluate_soak_drift(soak_samples, duration_minutes=30.0, required_minutes=30.0, p95_budget_ms=8.3333, p99_budget_ms=12.5)
    assert soak_full["ok"] and soak_full["windowDriftOk"] and soak_full["fullDurationMet"]
    soak_short = run_p3_campaign.evaluate_soak_drift(soak_samples, duration_minutes=1.0, required_minutes=30.0, p95_budget_ms=8.3333, p99_budget_ms=12.5)
    assert not soak_short["ok"] and soak_short["windowDriftOk"] and not soak_short["fullDurationMet"]

    # M3 repro: all-zero P95/P99/RSS samples and non-resident restart samples MUST fail closed.
    zero_samples = [
        {"cycle": i + 1, "exitCode": 0, "residentSingleProcess": True, "frameP95Ms": 0.0, "frameP99Ms": 0.0, "peakWorkingSetBytes": 0}
        for i in range(4)
    ]
    assert not run_p3_campaign.evaluate_soak_drift(zero_samples, duration_minutes=30.0)["windowDriftOk"]
    non_res = [
        {"cycle": i + 1, "exitCode": 0, "residentSingleProcess": False, "frameP95Ms": 2.0, "frameP99Ms": 3.0, "peakWorkingSetBytes": 100_000_000}
        for i in range(4)
    ]
    assert not run_p3_campaign.evaluate_soak_drift(non_res, duration_minutes=30.0)["windowDriftOk"]

    # Soak RSS leak > 5% fails closed.
    leaky = [
        {"cycle": 1, "exitCode": 0, "residentSingleProcess": True, "frameP95Ms": 2.0, "frameP99Ms": 3.0, "peakWorkingSetBytes": 100_000_000},
        {"cycle": 2, "exitCode": 0, "residentSingleProcess": True, "frameP95Ms": 2.0, "frameP99Ms": 3.0, "peakWorkingSetBytes": 100_000_000},
        {"cycle": 3, "exitCode": 0, "residentSingleProcess": True, "frameP95Ms": 2.0, "frameP99Ms": 3.0, "peakWorkingSetBytes": 120_000_000},
        {"cycle": 4, "exitCode": 0, "residentSingleProcess": True, "frameP95Ms": 2.0, "frameP99Ms": 3.0, "peakWorkingSetBytes": 120_000_000},
    ]
    assert not run_p3_campaign.evaluate_soak_drift(leaky, duration_minutes=30.0)["windowDriftOk"]

    # Package closure rejects forbidden assemblies & missing runtimeData.
    pkg = tmp / "pkg"
    (pkg / "cooked").mkdir(parents=True)
    (pkg / "HarborRush.exe").write_bytes(b"exe")
    (pkg / "cooked" / "asset_catalog.txt").write_text("ok\n", encoding="utf-8")
    assert run_p3_campaign.check_package_closure(pkg, ["Atlantis.PrototypeBridge.dll"], ["HarborRush.exe", "cooked/asset_catalog.txt"])["ok"]
    (pkg / "Atlantis.PrototypeBridge.dll").write_bytes(b"forbidden")
    clos_bad = run_p3_campaign.check_package_closure(pkg, ["Atlantis.PrototypeBridge.dll"], ["HarborRush.exe", "cooked/asset_catalog.txt"])
    assert not clos_bad["ok"] and "Atlantis.PrototypeBridge.dll" in clos_bad["forbiddenHits"]
    print("[PASS] test_paired_launch_soak_and_closure")


def test_three_verdict_separation_and_recompute(tmp: pathlib.Path) -> None:
    cfg = run_p3_campaign.load_p3_config(REPO_ROOT / "benchmarks" / "prototype_bridge" / "p3_config.json")

    # 1. Blocked A1 remains BLOCKED even if apkBuildStatus == Build PASS (zero extrapolation from W1).
    a1_v = run_p3_campaign.evaluate_device_verdicts(
        "A1", cfg, {"blockedReason": "No physical A1 attached", "apkBuildStatus": "Build PASS"}
    )
    assert a1_v["apkBuildStatus"] == "Build PASS"
    assert a1_v["native_deliverable"]["status"] == "BLOCKED"
    assert a1_v["auto_opt_effective"]["status"] == "BLOCKED"
    assert a1_v["migration_gain_established"]["status"] == "BLOCKED"

    # 2. W1 with full resident soak PASS, VVL confirmed, HR-1K telemetry PASS, paired auto-opt PASS, but no browser T -> migration INCOMPARABLE.
    good_ev = {
        "semanticParityPassed": True,
        "packageClosurePassed": True,
        "vvlErrors": 0,
        "vvlLoadedConfirmed": True,
        "visualParityPassed": True,
        "hr1kWorkloadPassed": True,
        "o1EnabledInN1": True,
        "timingWorkloads": {
            "hr_play": {"n1GroupFrameP95Ms": [2.0] * 5, "n1GroupFrameP99Ms": [3.0] * 5},
            "hr_1k": {"n1GroupFrameP95Ms": [3.5] * 5, "n1GroupFrameP99Ms": [5.0] * 5},
        },
        "autoOptPaired": run_p3_campaign.compute_paired_gain([(10.0, 6.0)] * 5, min_improvement_pct=15.0),
        "packageSizeRegressionPct": 0.0,
        "peakRssRegressionPct": 0.5,
        "liveFrameP95RegressionPct": 0.2,
        "launch": run_p3_campaign.evaluate_launch_drift([100] * 5, [100] * 5, [50] * 5, [50] * 5),
        "soak": run_p3_campaign.evaluate_soak_drift(
            [{"cycle": i + 1, "elapsedSec": float((i + 1) * 300), "exitCode": 0, "residentSingleProcess": True, "frameP95Ms": 3.5, "frameP99Ms": 5.0, "peakWorkingSetBytes": 100_000_000} for i in range(6)],
            duration_minutes=30.0,
            required_minutes=30.0,
        ),
        "migrationPaired": None,
    }
    w1_v = run_p3_campaign.evaluate_device_verdicts("W1", cfg, good_ev)
    assert w1_v["native_deliverable"]["status"] == "PASS", w1_v
    assert w1_v["auto_opt_effective"]["status"] == "PASS", w1_v
    assert w1_v["migration_gain_established"]["status"] == "INCOMPARABLE", w1_v

    # 3. Short 1-min soak smoke yields INCONCLUSIVE on native_deliverable while auto_opt_effective stays independently PASS.
    smoke_ev = dict(good_ev)
    smoke_ev["soak"] = run_p3_campaign.evaluate_soak_drift(
        [{"cycle": i + 1, "elapsedSec": float((i + 1) * 10), "exitCode": 0, "residentSingleProcess": True, "frameP95Ms": 3.5, "frameP99Ms": 5.0, "peakWorkingSetBytes": 100_000_000} for i in range(6)],
        duration_minutes=1.0,
        required_minutes=30.0,
    )
    w1_smoke = run_p3_campaign.evaluate_device_verdicts("W1", cfg, smoke_ev)
    assert w1_smoke["native_deliverable"]["status"] == "INCONCLUSIVE"
    assert w1_smoke["auto_opt_effective"]["status"] == "PASS"

    # 4. B5 strict negative reproducers: every single missing/partial evidence bypass MUST NOT PASS!
    # 4a. vvlLoadedConfirmed=False -> native FAIL.
    ev_no_vvl = dict(good_ev, vvlLoadedConfirmed=False)
    assert run_p3_campaign.evaluate_device_verdicts("W1", cfg, ev_no_vvl)["native_deliverable"]["status"] == "FAIL"
    # 4b. Missing HR-1K workload telemetry -> native INCONCLUSIVE; failed -> FAIL.
    assert run_p3_campaign.evaluate_device_verdicts("W1", cfg, dict(good_ev, hr1kWorkloadPassed=None))["native_deliverable"]["status"] == "INCONCLUSIVE"
    assert run_p3_campaign.evaluate_device_verdicts("W1", cfg, dict(good_ev, hr1kWorkloadPassed=False))["native_deliverable"]["status"] == "FAIL"
    # 4c. Missing ANY secondary metric -> auto_opt INCONCLUSIVE (never PASS).
    for miss_key in ("packageSizeRegressionPct", "peakRssRegressionPct", "liveFrameP95RegressionPct", "launch"):
        assert run_p3_campaign.evaluate_device_verdicts("W1", cfg, dict(good_ev, **{miss_key: None}))["auto_opt_effective"]["status"] == "INCONCLUSIVE"
    # 4d. Only 3/5 groups meeting >=15% threshold (20%, 20%, 20%, 1%, 1%) -> auto_opt FAIL.
    ev_3of5 = dict(good_ev, autoOptPaired=run_p3_campaign.compute_paired_gain([(10.0, 8.0), (10.0, 8.0), (10.0, 8.0), (10.0, 9.9), (10.0, 9.9)], min_improvement_pct=15.0))
    assert run_p3_campaign.evaluate_device_verdicts("W1", cfg, ev_3of5)["auto_opt_effective"]["status"] == "FAIL"
    # 4e. Disjoint P95/P99 budget failures (group 1 P95>8.333, group 2 P99>12.5 => joint 3/5 < 4) -> native FAIL.
    ev_disjoint = dict(
        good_ev,
        timingWorkloads={
            "hr_play": {"n1GroupFrameP95Ms": [2.0] * 5, "n1GroupFrameP99Ms": [3.0] * 5},
            "hr_1k": {"n1GroupFrameP95Ms": [9.0, 3.0, 3.0, 3.0, 3.0], "n1GroupFrameP99Ms": [10.0, 14.0, 5.0, 5.0, 5.0]},
        },
    )
    assert run_p3_campaign.evaluate_device_verdicts("W1", cfg, ev_disjoint)["native_deliverable"]["status"] == "FAIL"
    # 4f. o1EnabledInN1=False -> auto_opt FAIL.
    assert run_p3_campaign.evaluate_device_verdicts("W1", cfg, dict(good_ev, o1EnabledInN1=False))["auto_opt_effective"]["status"] == "FAIL"

    # 5. Comparable browser T vs N1 >= 20% gain yields PASS; semantic/visual False, missing rawGroups or missing hrPlayRegressionPct cannot PASS.
    mig_pass_ev = dict(good_ev)
    mig_pass_ev["migrationPaired"] = {
        "comparable": True,
        "hr1k": run_p3_campaign.compute_paired_gain([(16.0, 4.0)] * 5, min_improvement_pct=20.0),
        "hrPlayRegressionPct": 0.0,
    }
    assert run_p3_campaign.evaluate_device_verdicts("W1", cfg, mig_pass_ev)["migration_gain_established"]["status"] == "PASS"
    assert run_p3_campaign.evaluate_device_verdicts("W1", cfg, dict(mig_pass_ev, semanticParityPassed=False))["migration_gain_established"]["status"] == "FAIL"
    assert run_p3_campaign.evaluate_device_verdicts("W1", cfg, dict(mig_pass_ev, visualParityPassed=False))["migration_gain_established"]["status"] == "FAIL"
    assert run_p3_campaign.evaluate_device_verdicts("W1", cfg, dict(good_ev, migrationPaired={"comparable": True, "hr1k": {"groups": 5, "medianImprovementPct": 25.0, "consistentGroups": 5}}))["migration_gain_established"]["status"] == "INCONCLUSIVE"
    assert run_p3_campaign.evaluate_device_verdicts("W1", cfg, dict(good_ev, migrationPaired={"comparable": True, "hr1k": run_p3_campaign.compute_paired_gain([(16.0, 4.0)] * 5)}))["migration_gain_established"]["status"] == "INCONCLUSIVE"

    mig_fail_ev = dict(good_ev)
    mig_fail_ev["migrationPaired"] = {
        "comparable": True,
        "hr1k": run_p3_campaign.compute_paired_gain([(10.0, 9.0)] * 5, min_improvement_pct=20.0),
        "hrPlayRegressionPct": 0.0,
    }
    assert run_p3_campaign.evaluate_device_verdicts("W1", cfg, mig_fail_ev)["migration_gain_established"]["status"] == "FAIL"

    # 6. B5 raw-artifact recompute: verdict.json-only directory MUST fail closed; complete raw dir passes; deleting any raw file fails!
    only_verdict_dir = tmp / "run_only_verdict"
    only_verdict_dir.mkdir()
    (only_verdict_dir / "verdict.json").write_text(
        json.dumps({"runId": "synthetic", "devices": {"W1": w1_v, "A1": a1_v}, "w1Evidence": good_ev, "a1Probe": {"blockedReason": "No physical A1 attached", "apkBuildStatus": "Build PASS"}}),
        encoding="utf-8",
    )
    threw_missing = False
    try:
        run_p3_campaign.recompute_verdicts_from_run_dir(only_verdict_dir, cfg)
    except FileNotFoundError:
        threw_missing = True
    assert threw_missing, "recompute_verdicts_from_run_dir must fail closed when raw artifacts are absent"

    full_dir = tmp / "run_full_raw"
    for sub in ("packages", "optimizer", "parity", "visual/hr_play", "visual/hr_1k", "perf/hr_play", "perf/hr_1k", "perf/launch", "perf/soak"):
        (full_dir / sub).mkdir(parents=True, exist_ok=True)
    (full_dir / "packages" / "closure.json").write_text(json.dumps({"n0": {"ok": True, "totalBytes": 1000}, "n1": {"ok": True, "totalBytes": 1000}}), encoding="utf-8")
    (full_dir / "optimizer" / "verify.json").write_text(json.dumps({"ok": True, "data": {"o1EnabledInN1": True}}), encoding="utf-8")
    (full_dir / "parity" / "vvl_summary.json").write_text(json.dumps({"vvlErrors": 0, "vvlLoadedConfirmed": True, "goldenHrPlaySweepDigest": "abc"}), encoding="utf-8")
    for fn in ("hr_play_n0.trace.json", "hr_play_n1.trace.json", "hr_1k_n0.trace.json", "hr_1k_n1.trace.json"):
        (full_dir / "parity" / fn).write_text(json.dumps({"finalDigest": "abc", "tickDigests": ["t1", "t2"]}), encoding="utf-8")
    (full_dir / "parity" / "hr_1k_n1.workload.json").write_text(
        json.dumps({"schema": "atlantis.workload_telemetry/1", "gpuTelemetryAvailable": True, "windowTicksChecked": 600, "minLogicalActive301To900": 1000, "minSceneBound301To900": 1000, "minSubmittedActors301To900": 1000}),
        encoding="utf-8",
    )
    vis_ok_doc = {"ok": True, "comparedFrames": 12, "frames": [{"tick": i, "ok": True} for i in range(12)]}
    (full_dir / "visual" / "hr_play" / "visual_parity_report.json").write_text(json.dumps(vis_ok_doc), encoding="utf-8")
    (full_dir / "visual" / "hr_1k" / "visual_parity_report.json").write_text(json.dumps(vis_ok_doc), encoding="utf-8")
    raw_groups_play = [{"arms": {"N0": {"frameP95Ms": 2.0, "frameP99Ms": 3.0, "peakWorkingSetBytes": 100_000_000, "gameplayStepP50Ms": 1.0}, "N1": {"frameP95Ms": 2.0, "frameP99Ms": 3.0, "peakWorkingSetBytes": 100_000_000, "gameplayStepP50Ms": 0.6}}} for _ in range(5)]
    raw_groups_1k = [{"arms": {"N0": {"frameP95Ms": 3.5, "frameP99Ms": 5.0, "peakWorkingSetBytes": 100_000_000, "gameplayStepP50Ms": 10.0}, "N1": {"frameP95Ms": 3.5, "frameP99Ms": 5.0, "peakWorkingSetBytes": 100_500_000, "gameplayStepP50Ms": 6.0}}} for _ in range(5)]
    (full_dir / "perf" / "hr_play" / "summary.json").write_text(json.dumps({"n1GroupFrameP95Ms": [2.0] * 5, "n1GroupFrameP99Ms": [3.0] * 5, "groups": raw_groups_play}), encoding="utf-8")
    (full_dir / "perf" / "hr_1k" / "summary.json").write_text(json.dumps({"n1GroupFrameP95Ms": [3.5] * 5, "n1GroupFrameP99Ms": [5.0] * 5, "groups": raw_groups_1k}), encoding="utf-8")
    (full_dir / "perf" / "launch" / "launch_summary.json").write_text(json.dumps(good_ev["launch"]), encoding="utf-8")
    (full_dir / "perf" / "soak" / "resident_soak_raw.json").write_text(json.dumps({"durationSeconds": 1800.0, "samples": good_ev["soak"]["samples"]}), encoding="utf-8")
    (full_dir / "a1_probe.json").write_text(json.dumps({"blockedReason": "No physical A1 attached", "apkBuildStatus": "Build PASS"}), encoding="utf-8")
    (full_dir / "verdict.json").write_text(json.dumps({"runId": "full_raw", "devices": {"W1": w1_v, "A1": a1_v}}), encoding="utf-8")

    rec_full = run_p3_campaign.recompute_verdicts_from_run_dir(full_dir, cfg)
    assert rec_full["matchesSaved"] and rec_full["recomputedFromRawArtifacts"]
    # Deleting one raw artifact breaks recompute immediately.
    (full_dir / "parity" / "hr_1k_n1.workload.json").unlink()
    threw_deleted = False
    try:
        run_p3_campaign.recompute_verdicts_from_run_dir(full_dir, cfg)
    except FileNotFoundError:
        threw_deleted = True
    assert threw_deleted, "Deleting raw hr_1k_n1.workload.json must fail recompute"
    print("[PASS] test_three_verdict_separation_and_recompute")


def test_b4_infra_separation_and_m4_a1_blocked(tmp: pathlib.Path) -> None:
    cfg = run_p3_campaign.load_p3_config(REPO_ROOT / "benchmarks" / "prototype_bridge" / "p3_config.json")

    # M4 repro: online adb device + Build PASS with no executed adb runner MUST stay BLOCKED (never empty-evidence FAIL).
    fake_sdk = tmp / "fake_sdk"
    (fake_sdk / "android" / "arm64-v8a").mkdir(parents=True)
    (fake_sdk / "android" / "arm64-v8a" / "libatlantis_runtime_capi.so").write_bytes(b"so")
    with mock.patch.object(run_p3_campaign, "_detect_adb", return_value="adb"), mock.patch.object(
        run_p3_campaign,
        "_run_checked",
        side_effect=[
            subprocess.CompletedProcess(["publish"], 0, stdout="ok", stderr=""),
            subprocess.CompletedProcess(["adb", "devices"], 0, stdout="List of devices attached\nemulator-5554\tdevice\n", stderr=""),
        ],
    ):
        probe = run_p3_campaign.probe_android_a1(fake_sdk, tmp / "proj", tmp / "work")
        assert probe["apkBuildStatus"] == "Build PASS"
        assert probe["onlineDevices"] == ["emulator-5554"]
        assert probe["blockedReason"] is not None
        a1_v = run_p3_campaign.evaluate_device_verdicts("A1", cfg, probe)
        assert a1_v["native_deliverable"]["status"] == "BLOCKED"
        assert a1_v["auto_opt_effective"]["status"] == "BLOCKED"
        assert a1_v["migration_gain_established"]["status"] == "BLOCKED"

    # B4 repro: visual publish failure (missing PNG) + optimize-bench-o1 exit 1 MUST yield INFRA_ERROR & ok=False!
    n0 = tmp / "b4_n0"
    n1 = tmp / "b4_n1"
    for d in (n0, n1):
        (d / "gameplay" / "behavior").mkdir(parents=True)
        (d / "assets" / "materials").mkdir(parents=True)
        (d / "gameplay" / "behavior" / "behavior_ir.json").write_text('{"damage": 34}\n', encoding="utf-8")
        (d / "assets" / "materials" / "harborrush_mat0.material.txt").write_text("base_color_factor: 0.1 0.2 0.3 1.0\n", encoding="utf-8")
    vis_dir = tmp / "b4_vis"
    vis_dir.mkdir()
    compare_frames.write_png_rgb(vis_dir / "tick_600.png", 16, 16, _gradient_rgb(16, 16))

    def fake_cli(_cli, args_list):
        cmd = args_list[0]
        if cmd == "optimize-verify":
            return 1, {"ok": False, "code": "OPT_VERIFY_FAILED", "data": {"semanticPassed": False}, "message": "sem fail"}
        if cmd == "optimize-apply":
            return 1, {"ok": False, "message": "apply crashed"}
        if cmd == "optimize-bench-o1":
            return 1, {"ok": False, "message": "bench crashed"}
        return 0, {"ok": True, "data": {"retainedBaselineN0": False}}

    def fake_checked(cmd, **_kw):
        return subprocess.CompletedProcess(cmd, 1, stdout="", stderr="publish failed")

    def fake_live(_exe, _cwd, _env, _rep, _res, _pol, _wl=None, trace_out=None, **_kw):
        if trace_out is not None:
            trace_out.parent.mkdir(parents=True, exist_ok=True)
            trace_out.write_text(json.dumps({"finalDigest": "d0", "tickDigests": ["a"]}), encoding="utf-8")
        return subprocess.CompletedProcess(["exe"], 0, stdout="", stderr="")

    with mock.patch.object(run_p3_campaign, "_run_cli_json", side_effect=fake_cli), \
         mock.patch.object(run_p3_campaign, "_run_checked", side_effect=fake_checked), \
         mock.patch.object(run_p3_campaign, "_run_harbor_live", side_effect=fake_live):
        cl = run_p3_campaign.run_closed_loop_demo(
            cfg=cfg,
            cli_dll=tmp / "cli.dll",
            proj_tool=tmp / "proj.exe",
            sdk_dir=tmp / "sdk",
            n0_proj=n0,
            n1_proj=n1,
            harbor_proto=tmp / "proto",
            exe_n0=tmp / "n0.exe",
            exe_n1=tmp / "n1.exe",
            n0_vis_dir=vis_dir,
            n1_vis_reports={"hr_play": {"ok": True, "worstSsim": 1.0}, "hr_1k": {"ok": True, "worstSsim": 1.0}},
            n0_hr_play_digest="d0",
            auto_opt_paired=run_p3_campaign.compute_paired_gain([(10.0, 6.0)] * 5, min_improvement_pct=15.0),
            replay_path=tmp / "r.json",
            res_w1="1280x720",
            relocated_cwd=tmp,
            rel_env={},
            out_dir=tmp / "b4_out",
        )
        assert not cl["ok"], "B4 closed-loop must NOT pass when publish/perf subprocesses fail"
        by_cand = {d["candidate"]: d for d in cl["dispositions"]}
        assert by_cand["cand_2_visual_fault"]["disposition"] == "INFRA_ERROR"
        assert by_cand["cand_3_perf_regression"]["disposition"] == "INFRA_ERROR"
        assert by_cand["cand_3_perf_regression"]["regressionPct"] is None
    print("[PASS] test_b4_infra_separation_and_m4_a1_blocked")


def test_a1_apk_closure_and_raw_artifact_recompute(tmp: pathlib.Path) -> None:
    """Verify Spec 0388 R3/R4: APK ZIP closure, A1 raw-artifact recompute, <30m INCONCLUSIVE, VVL-unconfirmed FAIL & holdout guard."""
    import zipfile

    cfg = run_p3_campaign.load_p3_config(REPO_ROOT / "benchmarks" / "prototype_bridge" / "p3_config.json")

    # 1. APK ZIP closure check (pass vs forbidden entry vs missing runtimeData).
    apk_ok = tmp / "n1_ok.apk"
    req_entries = [
        "lib/arm64-v8a/libatlantis_runtime_capi.so",
        "assets/atlantis/package_manifest.json",
        "assets/atlantis/gameplay/optimization/optimization_state.json",
    ]
    with zipfile.ZipFile(apk_ok, "w") as zf:
        for e in req_entries:
            zf.writestr(e, b"ok")
    c_ok = run_p3_campaign.check_apk_closure(apk_ok, cfg["forbiddenPackageEntries"], req_entries)
    assert c_ok["ok"] and c_ok["totalBytes"] > 0

    apk_bad = tmp / "n1_bad.apk"
    with zipfile.ZipFile(apk_bad, "w") as zf:
        zf.writestr(req_entries[0], b"ok")
        zf.writestr("assets/atlantis/Atlantis.PrototypeBridge.dll", b"forbidden")
    c_bad = run_p3_campaign.check_apk_closure(apk_bad, cfg["forbiddenPackageEntries"], req_entries)
    assert not c_bad["ok"] and len(c_bad["forbiddenHits"]) == 1 and len(c_bad["missing"]) == 2

    # 2. A1-only run dir raw-artifact recompute (PASS at 30 min, INCOMPARABLE migration without browser JSON).
    a1_run = tmp / "run_a1_only"
    a1_base = a1_run / "a1"
    for sub in ("packages", "parity", "visual/hr_play", "visual/hr_1k", "perf/hr_play", "perf/hr_1k", "perf/launch", "perf/soak"):
        (a1_base / sub).mkdir(parents=True, exist_ok=True)
    (a1_run / "optimizer").mkdir(parents=True, exist_ok=True)
    (a1_run / "optimizer" / "verify.json").write_text(json.dumps({"ok": True, "data": {"o1EnabledInN1": True}}), encoding="utf-8")
    (a1_run / "w1_probe.json").write_text(json.dumps({"blockedReason": "W1 skipped (--a1-only)."}), encoding="utf-8")
    (a1_base / "packages" / "closure.json").write_text(json.dumps({"n0": {"ok": True, "totalBytes": 26_000_000}, "n1": {"ok": True, "totalBytes": 26_010_000}}), encoding="utf-8")
    (a1_base / "parity" / "vvl_summary.json").write_text(json.dumps({"vvlErrors": 0, "vvlLoadedConfirmed": True, "goldenHrPlaySweepDigest": "abc"}), encoding="utf-8")
    for fn in ("hr_play_n0.trace.json", "hr_play_n1.trace.json", "hr_1k_n0.trace.json", "hr_1k_n1.trace.json", "holdout_n0.trace.json", "holdout_n1.trace.json"):
        (a1_base / "parity" / fn).write_text(json.dumps({"finalDigest": "abc", "tickDigests": ["t1", "t2"]}), encoding="utf-8")
    (a1_base / "parity" / "hr_1k_n1.workload.json").write_text(
        json.dumps({"schema": "atlantis.workload_telemetry/1", "gpuTelemetryAvailable": True, "windowTicksChecked": 600, "minLogicalActive301To900": 1000, "minSceneBound301To900": 1000, "minSubmittedActors301To900": 1000}),
        encoding="utf-8",
    )
    vis_ok_doc = {"ok": True, "comparedFrames": 12, "frames": [{"tick": i, "ok": True} for i in range(12)]}
    (a1_base / "visual" / "hr_play" / "visual_parity_report.json").write_text(json.dumps(vis_ok_doc), encoding="utf-8")
    (a1_base / "visual" / "hr_1k" / "visual_parity_report.json").write_text(json.dumps(vis_ok_doc), encoding="utf-8")
    groups_play = [{"arms": {"N0": {"frameP95Ms": 6.0, "frameP99Ms": 9.0, "peakWorkingSetBytes": 220_000_000, "gameplayStepP50Ms": 4.0, "useOptimizedKernel": False}, "N1": {"frameP95Ms": 5.8, "frameP99Ms": 8.8, "peakWorkingSetBytes": 220_000_000, "gameplayStepP50Ms": 2.4, "useOptimizedKernel": True}}} for _ in range(5)]
    groups_1k = [{"arms": {"N0": {"frameP95Ms": 11.0, "frameP99Ms": 16.0, "peakWorkingSetBytes": 240_000_000, "gameplayStepP50Ms": 32.0, "useOptimizedKernel": False}, "N1": {"frameP95Ms": 10.5, "frameP99Ms": 15.5, "peakWorkingSetBytes": 241_000_000, "gameplayStepP50Ms": 18.0, "useOptimizedKernel": True}}} for _ in range(5)]
    (a1_base / "perf" / "hr_play" / "summary.json").write_text(json.dumps({"n1GroupFrameP95Ms": [5.8] * 5, "n1GroupFrameP99Ms": [8.8] * 5, "groups": groups_play}), encoding="utf-8")
    (a1_base / "perf" / "hr_1k" / "summary.json").write_text(json.dumps({"n1GroupFrameP95Ms": [10.5] * 5, "n1GroupFrameP99Ms": [15.5] * 5, "groups": groups_1k}), encoding="utf-8")
    launch_doc = run_p3_campaign.evaluate_launch_drift([312.0] * 5, [316.0] * 5, [32.0] * 5, [32.0] * 5, 5.0, 5)
    (a1_base / "perf" / "launch" / "launch_summary.json").write_text(json.dumps(launch_doc), encoding="utf-8")
    soak_samples = [
        {"cycle": i + 1, "elapsedSec": float((i + 1) * 300), "exitCode": 0, "residentSingleProcess": True, "frameP95Ms": 10.6, "frameP99Ms": 15.8, "peakWorkingSetBytes": 240_000_000}
        for i in range(6)
    ]
    (a1_base / "perf" / "soak" / "resident_soak_raw.json").write_text(json.dumps({"durationSeconds": 1800.0, "samples": soak_samples}), encoding="utf-8")

    # Compute expected saved verdicts and verify recompute matchesSaved == True.
    w1_saved = run_p3_campaign.evaluate_device_verdicts("W1", cfg, {"blockedReason": "W1 skipped (--a1-only)."})
    a1_rebuilt = run_p3_campaign._recompute_device_from_dir("A1", a1_base, cfg, {"ok": True, "data": {"o1EnabledInN1": True}})
    assert a1_rebuilt["native_deliverable"]["status"] == "PASS", a1_rebuilt
    assert a1_rebuilt["auto_opt_effective"]["status"] == "PASS", a1_rebuilt
    assert a1_rebuilt["migration_gain_established"]["status"] == "INCOMPARABLE", a1_rebuilt
    (a1_run / "verdict.json").write_text(json.dumps({"runId": "a1_test", "devices": {"W1": w1_saved, "A1": a1_rebuilt}}), encoding="utf-8")

    rec = run_p3_campaign.recompute_verdicts_from_run_dir(a1_run, cfg)
    assert rec["matchesSaved"] and rec["devices"]["W1"]["native_deliverable"]["status"] == "BLOCKED"
    assert rec["devices"]["A1"]["apkBuildStatus"] == "Build PASS"
    assert rec["devices"]["A1"]["native_deliverable"]["status"] == "PASS"

    # 3. < 30 min soak MUST downgrade A1 native_deliverable to INCONCLUSIVE.
    (a1_base / "perf" / "soak" / "resident_soak_raw.json").write_text(json.dumps({"durationSeconds": 120.0, "samples": soak_samples[:2]}), encoding="utf-8")
    rec_short = run_p3_campaign.recompute_verdicts_from_run_dir(a1_run, cfg)
    assert rec_short["devices"]["A1"]["native_deliverable"]["status"] == "INCONCLUSIVE"
    assert not rec_short["matchesSaved"]

    # 4. VVL unconfirmed MUST FAIL A1 native_deliverable.
    (a1_base / "perf" / "soak" / "resident_soak_raw.json").write_text(json.dumps({"durationSeconds": 1800.0, "samples": soak_samples}), encoding="utf-8")
    (a1_base / "parity" / "vvl_summary.json").write_text(json.dumps({"vvlErrors": 0, "vvlLoadedConfirmed": False, "goldenHrPlaySweepDigest": "abc"}), encoding="utf-8")
    rec_vvl = run_p3_campaign.recompute_verdicts_from_run_dir(a1_run, cfg)
    assert rec_vvl["devices"]["A1"]["native_deliverable"]["status"] == "FAIL"

    # 5. Deleting raw holdout trace MUST fail closed on A1 recompute.
    (a1_base / "parity" / "holdout_n1.trace.json").unlink()
    threw = False
    try:
        run_p3_campaign.recompute_verdicts_from_run_dir(a1_run, cfg)
    except FileNotFoundError:
        threw = True
    assert threw, "Deleting A1 holdout_n1.trace.json must fail closed"

    # 6. Parse am start -W TotalTime helper check.
    assert run_p3_campaign._parse_am_start_total_time_ms("Status: ok\nTotalTime: 318\nWaitTime: 325\n") == 318.0
    print("[PASS] test_a1_apk_closure_and_raw_artifact_recompute")


def main() -> int:
    with tempfile.TemporaryDirectory(prefix="atl_p3_test_") as td:
        tmp = pathlib.Path(td)
        test_png_filters_and_visual_gate(tmp)
        test_paired_launch_soak_and_closure(tmp)
        test_three_verdict_separation_and_recompute(tmp)
        test_b4_infra_separation_and_m4_a1_blocked(tmp)
        test_a1_apk_closure_and_raw_artifact_recompute(tmp)
    print("[PASS] All BR-P3 harness self-tests succeeded.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
