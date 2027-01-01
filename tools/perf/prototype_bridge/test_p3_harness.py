#!/usr/bin/env python3
"""Self-tests for Spec 0380 / ADR 0409 visual comparator, 3-verdict separation, soak/launch drift & closed-loop rules."""
from __future__ import annotations

import json
import pathlib
import struct
import sys
import tempfile
import zlib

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

    # Fail-closed on dimension mismatch, missing file, and insufficient tick count.
    assert not compare_frames.compare_frame_pairs([(1, base, small)], 0.99, 2.0, min_ticks=1)["ok"]
    assert not compare_frames.compare_frame_pairs([(1, base, tmp / "missing.png")], 0.99, 2.0, min_ticks=1)["ok"]
    assert not compare_frames.compare_frame_pairs([(1, base, same)], 0.99, 2.0, min_ticks=12)["ok"]
    print("[PASS] test_png_filters_and_visual_gate")


def test_paired_launch_soak_and_closure(tmp: pathlib.Path) -> None:
    g = run_p3_campaign.compute_paired_gain([(10.0, 6.0), (10.0, 5.5), (10.0, 6.5), (10.0, 5.0), (10.0, 6.2)])
    assert g["groups"] == 5 and g["consistentGroups"] == 5 and abs(g["medianImprovementPct"] - 40.0) < 1e-6

    launch_ok = run_p3_campaign.evaluate_launch_drift([100, 102, 101, 99, 100], [101, 102, 100, 101, 100], [50, 51, 50, 49, 50], [50, 51, 50, 50, 51])
    assert launch_ok["ok"]
    launch_reg = run_p3_campaign.evaluate_launch_drift([100, 100, 100, 100, 100], [112, 112, 112, 112, 112], [50, 50, 50, 50, 50], [50, 50, 50, 50, 50])
    assert not launch_reg["ok"] and "Cold launch regressed" in launch_reg["errors"][0]

    soak_samples = [
        {"cycle": i + 1, "exitCode": 0, "frameP95Ms": 2.0 + 0.01 * i, "frameP99Ms": 3.0, "peakWorkingSetBytes": 100_000_000 + i * 200_000}
        for i in range(6)
    ]
    soak_full = run_p3_campaign.evaluate_soak_drift(soak_samples, duration_minutes=30.0, required_minutes=30.0, p95_budget_ms=8.3333, p99_budget_ms=12.5)
    assert soak_full["ok"] and soak_full["windowDriftOk"] and soak_full["fullDurationMet"]
    soak_short = run_p3_campaign.evaluate_soak_drift(soak_samples, duration_minutes=1.0, required_minutes=30.0, p95_budget_ms=8.3333, p99_budget_ms=12.5)
    assert not soak_short["ok"] and soak_short["windowDriftOk"] and not soak_short["fullDurationMet"]

    # Soak RSS leak > 5% fails closed.
    leaky = [
        {"cycle": 1, "exitCode": 0, "frameP95Ms": 2.0, "frameP99Ms": 3.0, "peakWorkingSetBytes": 100_000_000},
        {"cycle": 2, "exitCode": 0, "frameP95Ms": 2.0, "frameP99Ms": 3.0, "peakWorkingSetBytes": 100_000_000},
        {"cycle": 3, "exitCode": 0, "frameP95Ms": 2.0, "frameP99Ms": 3.0, "peakWorkingSetBytes": 120_000_000},
        {"cycle": 4, "exitCode": 0, "frameP95Ms": 2.0, "frameP99Ms": 3.0, "peakWorkingSetBytes": 120_000_000},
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

    # 2. W1 with full soak PASS, paired auto-opt PASS, but no browser T -> migration is INCOMPARABLE (not PASS!).
    good_ev = {
        "semanticParityPassed": True,
        "packageClosurePassed": True,
        "vvlErrors": 0,
        "visualParityPassed": True,
        "timingWorkloads": {
            "hr_play": {"n1GroupFrameP95Ms": [2.0] * 5, "n1GroupFrameP99Ms": [3.0] * 5},
            "hr_1k": {"n1GroupFrameP95Ms": [3.5] * 5, "n1GroupFrameP99Ms": [5.0] * 5},
        },
        "autoOptPaired": run_p3_campaign.compute_paired_gain([(10.0, 6.0)] * 5),
        "packageSizeRegressionPct": 0.0,
        "peakRssRegressionPct": 0.5,
        "liveFrameP95RegressionPct": 0.2,
        "launch": run_p3_campaign.evaluate_launch_drift([100] * 5, [100] * 5, [50] * 5, [50] * 5),
        "soak": run_p3_campaign.evaluate_soak_drift(
            [{"cycle": i, "exitCode": 0, "frameP95Ms": 3.5, "frameP99Ms": 5.0, "peakWorkingSetBytes": 100_000_000} for i in range(6)],
            duration_minutes=30.0,
            required_minutes=30.0,
        ),
        "migrationPaired": None,
    }
    w1_v = run_p3_campaign.evaluate_device_verdicts("W1", cfg, good_ev)
    assert w1_v["native_deliverable"]["status"] == "PASS"
    assert w1_v["auto_opt_effective"]["status"] == "PASS"
    assert w1_v["migration_gain_established"]["status"] == "INCOMPARABLE"

    # 3. Short 1-min soak smoke yields INCONCLUSIVE on native_deliverable while auto_opt_effective stays independently PASS.
    smoke_ev = dict(good_ev)
    smoke_ev["soak"] = run_p3_campaign.evaluate_soak_drift(
        [{"cycle": i, "exitCode": 0, "frameP95Ms": 3.5, "frameP99Ms": 5.0, "peakWorkingSetBytes": 100_000_000} for i in range(6)],
        duration_minutes=1.0,
        required_minutes=30.0,
    )
    w1_smoke = run_p3_campaign.evaluate_device_verdicts("W1", cfg, smoke_ev)
    assert w1_smoke["native_deliverable"]["status"] == "INCONCLUSIVE"
    assert w1_smoke["auto_opt_effective"]["status"] == "PASS"

    # 4. Comparable browser T vs N1 >= 20% gain yields PASS on migration_gain_established; <20% yields FAIL.
    mig_pass_ev = dict(good_ev)
    mig_pass_ev["migrationPaired"] = {
        "comparable": True,
        "hr1k": run_p3_campaign.compute_paired_gain([(16.0, 4.0)] * 5),
        "hrPlayRegressionPct": 0.0,
    }
    assert run_p3_campaign.evaluate_device_verdicts("W1", cfg, mig_pass_ev)["migration_gain_established"]["status"] == "PASS"

    mig_fail_ev = dict(good_ev)
    mig_fail_ev["migrationPaired"] = {
        "comparable": True,
        "hr1k": run_p3_campaign.compute_paired_gain([(10.0, 9.0)] * 5),
        "hrPlayRegressionPct": 0.0,
    }
    assert run_p3_campaign.evaluate_device_verdicts("W1", cfg, mig_fail_ev)["migration_gain_established"]["status"] == "FAIL"

    # 5. Recompute from saved run dir matches identically.
    rdir = tmp / "run_recompute"
    rdir.mkdir()
    (rdir / "verdict.json").write_text(
        json.dumps({"runId": "synthetic", "devices": {"W1": w1_v, "A1": a1_v}, "w1Evidence": good_ev, "a1Probe": {"blockedReason": "No physical A1 attached", "apkBuildStatus": "Build PASS"}}),
        encoding="utf-8",
    )
    rec = run_p3_campaign.recompute_verdicts_from_run_dir(rdir, cfg)
    assert rec["matchesSaved"]
    print("[PASS] test_three_verdict_separation_and_recompute")


def main() -> int:
    with tempfile.TemporaryDirectory(prefix="atl_p3_test_") as td:
        tmp = pathlib.Path(td)
        test_png_filters_and_visual_gate(tmp)
        test_paired_launch_soak_and_closure(tmp)
        test_three_verdict_separation_and_recompute(tmp)
    print("[PASS] All BR-P3 harness self-tests succeeded.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
