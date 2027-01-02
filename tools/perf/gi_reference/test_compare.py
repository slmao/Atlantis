#!/usr/bin/env python3
"""Spec 0371/0374 / ADR 0401/0404: Synthetic unit, negative-case & adversarial audit suite (C-01..C-07, D-04)."""
from __future__ import annotations

import array
import json
import pathlib
import shutil
import subprocess
import sys
import tempfile
import unittest
from typing import Any

SCRIPT_DIR = pathlib.Path(__file__).resolve().parent
if str(SCRIPT_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPT_DIR))

from compare import (  # noqa: E402
    CAPTURE_SCHEMA,
    MASK_SOLID_HIT,
    MASK_VALID_RECEIVER,
    SEMANTIC_DIFFUSE,
    SEMANTIC_SURFEL_WEIGHTED,
    compute_t90_metric,
    evaluate_root,
    fnv1a64_hex,
    recompute_input_id,
)
from report import generate_report  # noqa: E402


def _to_le_bytes(arr: array.array) -> bytes:
    out = array.array(arr.typecode, arr)
    if sys.byteorder != "little":
        out.byteswap()
    return out.tobytes()


def _write_array_file(
    d: pathlib.Path, name: str, data: bytes, dtype: str, channels: int, semantic: str, complete: bool = True
) -> dict[str, Any]:
    d.mkdir(parents=True, exist_ok=True)
    (d / name).write_bytes(data)
    return {
        "name": name,
        "dtype": dtype,
        "channels": channels,
        "bytes": len(data),
        "fnv1a64": fnv1a64_hex(data),
        "semantic": semantic,
        "complete": complete,
    }


def _make_manifest(
    case: str,
    camera: str,
    w: int,
    h: int,
    kind: str,
    files: list[dict[str, Any]],
    *,
    light_scale: float = 1.0,
    region_ids: dict[str, int] | None = None,
    gen_overrides: dict[str, Any] | None = None,
    input_overrides: dict[str, Any] | None = None,
) -> dict[str, Any]:
    gen: dict[str, Any] = {
        "kind": kind,
        "git_sha": "testsha",
        "build_config": "Release",
        "platform": "windows",
        "compiler": "msvc",
        "backend": "analytic" if kind == "ref" else "vulkan_deferred_probe_gi",
        "direct_mode": "analytic" if kind == "ref" else "",
        "seed": 20261220 if kind == "ref" else 0,
        "spp": 1024 if kind == "ref" else 0,
        "gpu_name": "synthetic_gpu" if kind != "ref" else "",
        "driver_info": "1.0.0 (0x00400000)" if kind != "ref" else "",
        "variant": "W-ROMA" if kind == "gpu" else "",
        "frame": 32 if kind == "gpu" else 0,
        "total_frames": 32 if kind == "gpu" else 0,
        "diffuse_gi_mode": "ProbeWorld" if kind == "gpu" else "",
        "use_surface_cache": True if kind == "gpu" else False,
        "roma_resolution": 96 if kind == "gpu" else 0,
        "probe_dims": [11, 11, 11] if kind == "gpu" else [0, 0, 0],
        "probe_spacing": 0.5 if kind == "gpu" else 0.0,
        "staggered_stride": 1 if kind == "gpu" else 0,
        "multi_bounce_beta": 0.0,
        "trace_mode": 0,
        "surfel_enabled": False,
        "screen_probe_enabled": False,
        "surfel_cosine_supplement": False,
        "active_surfels": 0,
        "surfel_overflow": 0,
        "fallback_or_downgrade": False,
        "light_sequence": "static",
        "primary_semantic": SEMANTIC_DIFFUSE,
    }
    if gen_overrides:
        gen.update(gen_overrides)
    inp: dict[str, Any] = {
        "case": case,
        "camera": camera,
        "width": w,
        "height": h,
        "view_matrix": [1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, -5.0, 1.0],
        "projection_matrix": [1.0, 0.0, 0.0, 0.0, 0.0, -1.0, 0.0, 0.0, 0.0, 0.0, -1.0, -1.0, 0.0, 0.0, -0.1, 0.0],
        "near_z": 0.05,
        "far_z": 30.0,
        "units": "meters",
        "pixel_center": "top_left_half_pixel",
        "color_space": "linear_rgb",
        "channel_layout": "rgb_interleaved_f32_le",
        "material_policy": "canonical_lambert_v1",
        "normal_policy": "analytic_plane_normal",
        "integrator_model": "single_bounce_diffuse_black_sky_v1",
        "direct_light_policy": "cornell_rect_area_v1",
        "geometry_digest": "0123456789abcdef",
        "light_scale": light_scale,
        "partition_thickness": 0.0,
        "lights": [
            {
                "type": "rect_area",
                "center": [0.0, 2.75, 0.0],
                "u": [1.0, 0.0, 0.0],
                "v": [0.0, 0.0, 1.0],
                "normal": [0.0, -1.0, 0.0],
                "half_u": 0.65,
                "half_v": 0.525,
                "radiance": [17.0, 12.0, 4.0],
                "range": 1024.0,
                "two_sided": False,
            }
        ],
        "region_ids": region_ids or {"red_wall": 1, "green_wall": 2, "floor": 3, "back_wall": 0},
    }
    if input_overrides:
        inp.update(input_overrides)
    man = {
        "schema": CAPTURE_SCHEMA,
        "input_id": "",
        "input": inp,
        "generation": gen,
        "files": files,
    }
    iid, err = recompute_input_id(man)
    assert err is None and iid is not None, err
    man["input_id"] = iid
    return man


def _build_synthetic_bundle(
    root: pathlib.Path,
    *,
    case: str = "synth",
    camera: str = "front",
    w: int = 12,
    h: int = 10,
    ref_fn: Any = None,
    gpu_fn: Any = None,
    variant: str = "W-ROMA",
    frames: list[int] | None = None,
    frame_scale_fn: Any = None,
    surface_fn: Any = None,
    mask_fn: Any = None,
    align_gpu_sid_fn: Any = None,
    ws_fn: Any = None,
    ww_fn: Any = None,
    surfel_gi_fn: Any = None,
    include_default_surfel_diag: bool = True,
    gen_overrides: dict[str, Any] | None = None,
    gi_semantic: str = SEMANTIC_DIFFUSE,
    primary_semantic: str = SEMANTIC_DIFFUSE,
    dual_seed: bool = True,
    light_scale: float = 1.0,
    include_aux_normal: bool = False,
) -> pathlib.Path:
    n = w * h
    if ref_fn is None:
        ref_fn = lambda x, y: (0.4, 0.3, 0.2)
    if gpu_fn is None:
        gpu_fn = ref_fn
    if surface_fn is None:
        surface_fn = lambda x, y: 0 if x < w // 2 else (1 if y < h // 2 else 3)
    if mask_fn is None:
        mask_fn = lambda x, y: MASK_SOLID_HIT | MASK_VALID_RECEIVER

    sids = array.array("i", [0] * n)
    msk = bytearray(n)
    for y in range(h):
        for x in range(w):
            i = y * w + x
            sids[i] = surface_fn(x, y)
            msk[i] = mask_fn(x, y)

    seeds = [20261220, 249083] if dual_seed else [20261220]
    for s_idx, seed in enumerate(seeds):
        ref_gi = array.array("f", [0.0] * (n * 3))
        for y in range(h):
            for x in range(w):
                i = y * w + x
                r, g, b = ref_fn(x, y)
                # Tiny deterministic +/-1e-7 seed jitter keeps A!=B digests distinct on lit scenes while (A+B)/2 == exact.
                eps = (1e-7 if s_idx == 0 else -1e-7) if (dual_seed and light_scale > 0.0 and i == 0 and r > 0.0) else 0.0
                ref_gi[3 * i], ref_gi[3 * i + 1], ref_gi[3 * i + 2] = r + eps, g, b
        rdir = root / case / camera / "ref" / str(seed)
        rfiles = [
            _write_array_file(rdir, "gi.f32.bin", _to_le_bytes(ref_gi), "f32", 3, SEMANTIC_DIFFUSE),
            _write_array_file(rdir, "surface_id.i32.bin", _to_le_bytes(sids), "i32", 1, "surface_id"),
            _write_array_file(rdir, "mask.u8.bin", bytes(msk), "u8", 1, "pixel_mask"),
        ]
        if include_aux_normal:
            nrm = array.array("f", [0.0, 0.0, 1.0] * n)
            rfiles.append(_write_array_file(rdir, "normal.f32.bin", _to_le_bytes(nrm), "f32", 3, "world_normal"))
        rman = _make_manifest(case, camera, w, h, "ref", rfiles, light_scale=light_scale, gen_overrides={"seed": seed})
        (rdir / "manifest.json").write_text(json.dumps(rman), encoding="utf-8")

    if align_gpu_sid_fn is not None:
        adir = root / case / camera / "alignment"
        gsids = array.array("i", [align_gpu_sid_fn(x, y) for y in range(h) for x in range(w)])
        afiles = [_write_array_file(adir, "surface_id.i32.bin", _to_le_bytes(gsids), "i32", 1, "surface_id")]
        aman = _make_manifest(case, camera, w, h, "alignment", afiles, light_scale=light_scale)
        (adir / "manifest.json").write_text(json.dumps(aman), encoding="utf-8")

    f_list = frames or [32]
    is_surfel = variant.startswith("S-")
    is_step = bool(gen_overrides and gen_overrides.get("light_sequence") == "light-step")
    eff_ws_fn = ws_fn if ws_fn is not None else ((lambda x, y: 0.75) if (is_surfel and include_default_surfel_diag and not is_step) else None)
    eff_ww_fn = ww_fn if ww_fn is not None else ((lambda x, y: 0.25) if (is_surfel and include_default_surfel_diag and not is_step) else None)
    eff_sg_fn = surfel_gi_fn if surfel_gi_fn is not None else (
        (lambda x, y: tuple(c * 0.75 for c in gpu_fn(x, y))) if (is_surfel and include_default_surfel_diag and not is_step) else None
    )

    for fnum in f_list:
        fdir = root / case / camera / "gpu" / variant / f"f{fnum:04d}"
        g_gi = array.array("f", [0.0] * (n * 3))
        scale = frame_scale_fn(fnum) if frame_scale_fn else 1.0
        for y in range(h):
            for x in range(w):
                i = y * w + x
                r, g, b = gpu_fn(x, y)
                g_gi[3 * i], g_gi[3 * i + 1], g_gi[3 * i + 2] = r * scale, g * scale, b * scale
        gfiles = [_write_array_file(fdir, "gi.f32.bin", _to_le_bytes(g_gi), "f32", 3, gi_semantic)]
        if fnum == f_list[-1]:
            if eff_ws_fn is not None:
                ws_arr = array.array("f", [eff_ws_fn(x, y) for y in range(h) for x in range(w)])
                gfiles.append(_write_array_file(fdir, "ws.f32.bin", _to_le_bytes(ws_arr), "f32", 1, "surfel_weight"))
            if eff_ww_fn is not None:
                ww_arr = array.array("f", [eff_ww_fn(x, y) for y in range(h) for x in range(w)])
                gfiles.append(_write_array_file(fdir, "ww.f32.bin", _to_le_bytes(ww_arr), "f32", 1, "world_probe_weight"))
            if eff_sg_fn is not None:
                sg = array.array("f", [0.0] * (n * 3))
                for y in range(h):
                    for x in range(w):
                        i = y * w + x
                        sr, sgb, sb = eff_sg_fn(x, y)
                        sg[3 * i], sg[3 * i + 1], sg[3 * i + 2] = sr, sgb, sb
                gfiles.append(_write_array_file(fdir, "surfel_gi.f32.bin", _to_le_bytes(sg), "f32", 3, SEMANTIC_SURFEL_WEIGHTED))

        g_ovr: dict[str, Any] = {
            "variant": variant,
            "frame": fnum,
            "total_frames": max(f_list),
            "primary_semantic": primary_semantic,
        }
        if is_surfel:
            g_ovr.update(
                {
                    "diffuse_gi_mode": "ProbeSurfel",
                    "surfel_enabled": True,
                    "surfel_cosine_supplement": (variant == "S-ADAPT"),
                    "active_surfels": 32,
                    "surfel_overflow": 0,
                }
            )
        if variant in ("W-DDA", "S-DDA"):
            g_ovr["trace_mode"] = 1
        if gen_overrides:
            g_ovr.update(gen_overrides)
        gman = _make_manifest(case, camera, w, h, "gpu", gfiles, light_scale=light_scale, gen_overrides=g_ovr)
        (fdir / "manifest.json").write_text(json.dumps(gman), encoding="utf-8")
    return root


class GiCompareWave21Tests(unittest.TestCase):
    def test_c01_exact_synthetic_metrics(self) -> None:
        """C-01: G=R -> 0, G=1.1R -> NRMSE=0.1 Bias=+0.1, G=0 -> NRMSE=1 Bias=-1 (tol 1e-6)."""
        with tempfile.TemporaryDirectory() as td:
            base = pathlib.Path(td)
            for tag, scale, exp_nrmse, exp_bias, expect_rc in [
                ("eq", 1.0, 0.0, 0.0, 0),
                ("up10", 1.1, 0.1, 0.1, 0),
                ("zero", 0.0, 1.0, -1.0, 1),
            ]:
                run_root = base / tag
                _build_synthetic_bundle(
                    run_root,
                    ref_fn=lambda x, y: (0.5, 0.4, 0.3),
                    gpu_fn=lambda x, y, s=scale: (0.5 * s, 0.4 * s, 0.3 * s),
                )
                summary, rc = evaluate_root(run_root, run_root / "out", profile="partial", quiet=True)
                self.assertEqual(rc, expect_rc)
                m = summary["cases"][0]["metrics"]
                self.assertAlmostEqual(m["rgb_nrmse"], exp_nrmse, delta=1e-6)
                self.assertAlmostEqual(m["luminance_bias"], exp_bias, delta=1e-6)

    def test_c02_targeted_perturbations_and_t90(self) -> None:
        """C-02: Dark-only excess, contact blur, single-frame jitter, and T90 3-consecutive / >32 / <0.01W."""
        with tempfile.TemporaryDirectory() as td:
            base = pathlib.Path(td)
            r_dark = base / "dark"
            _build_synthetic_bundle(
                r_dark,
                ref_fn=lambda x, y: (0.005, 0.005, 0.005) if (x < 4 and y < 4) else (1.0, 1.0, 1.0),
                gpu_fn=lambda x, y: (0.105, 0.105, 0.105) if (x < 4 and y < 4) else (1.0, 1.0, 1.0),
            )
            s_dark, rc = evaluate_root(r_dark, r_dark / "out", quiet=True)
            self.assertEqual(rc, 0)
            self.assertAlmostEqual(s_dark["cases"][0]["metrics"]["dark_excess_mean"], 0.1, delta=1e-5)

            r_con = base / "contact"
            _build_synthetic_bundle(
                r_con,
                ref_fn=lambda x, y: (0.5, 0.5, 0.5),
                gpu_fn=lambda x, y: (0.8, 0.8, 0.8) if x in (5, 6) else (0.5, 0.5, 0.5),
            )
            s_con, rc = evaluate_root(r_con, r_con / "out", quiet=True)
            self.assertEqual(rc, 0)
            m_con = s_con["cases"][0]["metrics"]
            self.assertGreater(m_con["contact_mae_over_W"], m_con["rgb_mae_over_W"])

            r_jit = base / "jitter"
            _build_synthetic_bundle(
                r_jit,
                frames=list(range(25, 33)),
                frame_scale_fn=lambda f: 1.8 if f == 28 else 1.0,
            )
            s_jit, rc = evaluate_root(r_jit, r_jit / "out", quiet=True)
            self.assertEqual(rc, 0)
            self.assertGreater(s_jit["cases"][0]["temporal"]["static_jitter_over_W"], 0.1)

            series_hit = [(1, 0.2), (2, 0.95), (3, 0.6), (4, 0.7), (5, 0.92), (6, 0.96), (7, 1.00), (8, 1.00)]
            t_ok = compute_t90_metric(0.0, 1.0, series_hit, 1.0, 1.0)
            self.assertEqual(t_ok["t90_frames"], 5)
            self.assertEqual(t_ok["status"], "converged")

            series_slow = [(s, 0.5) for s in range(1, 33)]
            t_slow = compute_t90_metric(0.0, 1.0, series_slow, 1.0, 1.0)
            self.assertIsNone(t_slow["t90_frames"])
            self.assertEqual(t_slow["status"], "not_converged")
            self.assertEqual(t_slow["t90_display"], ">32")

            t_inc = compute_t90_metric(0.0, 1.0, [(1, 0.5), (2, 0.5)], 1.0, 1.0)
            self.assertEqual(t_inc["status"], "incomplete")

            t_flat = compute_t90_metric(0.0, 0.005, [(1, 0.005), (2, 0.005), (3, 0.005)], 1.0, 0.005)
            self.assertEqual(t_flat["status"], "no_effective_response")

    def test_c03_negative_data_and_semantic_corruption(self) -> None:
        """C-03: Truncated bytes, NaN/Inf, Y-flip, camera mismatch, missing frame, swapped semantic, double ws."""
        with tempfile.TemporaryDirectory() as td:
            base = pathlib.Path(td)

            r_trunc = base / "trunc"
            _build_synthetic_bundle(r_trunc)
            gbin = r_trunc / "synth/front/gpu/W-ROMA/f0032/gi.f32.bin"
            gbin.write_bytes(gbin.read_bytes()[:-4])
            _, rc = evaluate_root(r_trunc, r_trunc / "out", quiet=True)
            self.assertEqual(rc, 2)

            r_nan = base / "nan"
            _build_synthetic_bundle(r_nan, gpu_fn=lambda x, y: (float("nan"), 0.2, 0.2) if (x == 0 and y == 0) else (0.4, 0.3, 0.2))
            _, rc = evaluate_root(r_nan, r_nan / "out", quiet=True)
            self.assertEqual(rc, 2)

            r_flip = base / "yflip"
            _build_synthetic_bundle(
                r_flip,
                surface_fn=lambda x, y: 0 if y < 5 else 1,
                align_gpu_sid_fn=lambda x, y: 1 if y < 5 else 0,
            )
            _, rc = evaluate_root(r_flip, r_flip / "out", quiet=True)
            self.assertEqual(rc, 1)

            r_cam = base / "cam"
            _build_synthetic_bundle(r_cam)
            gm_path = r_cam / "synth/front/gpu/W-ROMA/f0032/manifest.json"
            gm = json.loads(gm_path.read_text(encoding="utf-8"))
            gm["input_id"] = "deadbeefcafebabe"
            gm_path.write_text(json.dumps(gm), encoding="utf-8")
            _, rc = evaluate_root(r_cam, r_cam / "out", quiet=True)
            self.assertEqual(rc, 2)

            r_miss = base / "miss"
            _build_synthetic_bundle(r_miss)
            shutil.rmtree(r_miss / "synth/front/gpu/W-ROMA/f0032")
            _, rc = evaluate_root(r_miss, r_miss / "out", quiet=True)
            self.assertEqual(rc, 2)

            r_sem = base / "sem"
            _build_synthetic_bundle(r_sem, variant="S-ADAPT", gi_semantic=SEMANTIC_SURFEL_WEIGHTED, primary_semantic=SEMANTIC_SURFEL_WEIGHTED)
            _, rc = evaluate_root(r_sem, r_sem / "out", quiet=True)
            self.assertEqual(rc, 2)

            r_dw = base / "double_ws"
            _build_synthetic_bundle(
                r_dw,
                variant="S-ADAPT",
                ref_fn=lambda x, y: (0.4, 0.4, 0.4),
                gpu_fn=lambda x, y: (0.4, 0.4, 0.4),
                ws_fn=lambda x, y: 0.5,
                ww_fn=lambda x, y: 0.0,
                surfel_gi_fn=lambda x, y: (0.2, 0.2, 0.2),
            )
            s_dw, rc = evaluate_root(r_dw, r_dw / "out", quiet=True)
            self.assertEqual(rc, 1)
            self.assertTrue(any("double-multiplied" in e for e in s_dw["failures"]["invariant_failures"]))

    def test_c04_offline_recompute_report_independence_and_clean_assets(self) -> None:
        """C-04 & P2-4: Offline recompute matches bit-for-bit, multi-frame HTML offline, stale PNGs cleared."""
        with tempfile.TemporaryDirectory() as td:
            base = pathlib.Path(td)
            run_root = base / "run"
            _build_synthetic_bundle(
                run_root,
                variant="S-ADAPT",
                ws_fn=lambda x, y: 0.75,
                ww_fn=lambda x, y: 0.25,
                surfel_gi_fn=lambda x, y: (0.3, 0.225, 0.15),
                frames=[1, 4, 8, 16, 25, 26, 27, 28, 29, 30, 31, 32],
            )
            s1, rc1 = evaluate_root(run_root, base / "rep1", run_id="fixed", revision="abc1234", quiet=True)
            s2, rc2 = evaluate_root(run_root, base / "rep2", run_id="fixed", revision="abc1234", quiet=True)
            self.assertEqual(rc1, 0)
            self.assertEqual(rc2, 0)
            self.assertEqual(s1["cases"][0]["metrics"], s2["cases"][0]["metrics"])
            self.assertEqual(s1["cases"][0]["temporal"], s2["cases"][0]["temporal"])

            # Plant a stale PNG in rep1/assets to verify generate_report removes stale assets (P2-4).
            stale = base / "rep1/assets/stale_leftover.png"
            stale.parent.mkdir(parents=True, exist_ok=True)
            stale.write_bytes(b"stale")
            idx1 = generate_report(base / "rep1/summary.json", base / "rep1", exposure=1.0)
            idx2 = generate_report(base / "rep2/summary.json", base / "rep2", exposure=3.0)
            self.assertFalse(stale.exists())
            self.assertTrue(idx1.is_file() and idx2.is_file())
            self.assertEqual(
                json.loads((base / "rep1/summary.json").read_text(encoding="utf-8"))["cases"][0]["metrics"],
                json.loads((base / "rep2/summary.json").read_text(encoding="utf-8"))["cases"][0]["metrics"],
            )
            html_txt = idx1.read_text(encoding="utf-8")
            self.assertNotIn("http://", html_txt)
            self.assertNotIn("https://", html_txt)
            self.assertIn("sel-frame", html_txt)
            pngs = list((base / "rep1/assets").glob("*.png"))
            self.assertGreaterEqual(len(pngs), 15)
            for p in pngs:
                self.assertTrue(p.read_bytes().startswith(b"\x89PNG\r\n\x1a\n"))

    def test_c05_baseline_strict_thresholds_and_compat(self) -> None:
        """C-05, P0-4 & P2-1: Strict thresholds (no +1e-12 slack), missing/stale/corrupt/duplicate baselines."""
        with tempfile.TemporaryDirectory() as td:
            base = pathlib.Path(td)
            run_root = base / "run"
            _build_synthetic_bundle(run_root, ref_fn=lambda x, y: (0.5, 0.5, 0.5), gpu_fn=lambda x, y: (0.55, 0.55, 0.55))
            base_summary, rc = evaluate_root(run_root, base / "base_out", revision="base_sha", quiet=True)
            self.assertEqual(rc, 0)
            bpath = base / "approved_baseline.json"
            cur_nrmse = base_summary["cases"][0]["metrics"]["rgb_nrmse"]
            cur_bias = base_summary["cases"][0]["metrics"]["luminance_bias"]

            # 1. Exactly at threshold (cur == b + 0.01) -> PASS (0)
            b_exact = json.loads(json.dumps(base_summary))
            b_exact["cases"][0]["metrics"]["rgb_nrmse"] = cur_nrmse - 0.01
            b_exact["cases"][0]["metrics"]["luminance_bias"] = cur_bias - 0.02
            bpath.write_text(json.dumps(b_exact), encoding="utf-8")
            s_eq, rc_eq = evaluate_root(run_root, base / "out_eq", revision="new_sha", baseline_path=bpath, require_baseline=True, quiet=True)
            self.assertEqual(rc_eq, 0)
            self.assertEqual(s_eq["quality_status"], "pass")

            # 2. Strictly above threshold by 1e-13 (P2-1: no +1e-12 slack) -> FAIL (1)
            b_tiny = json.loads(json.dumps(base_summary))
            b_tiny["cases"][0]["metrics"]["rgb_nrmse"] = cur_nrmse - 0.01 - 1e-13
            bpath.write_text(json.dumps(b_tiny), encoding="utf-8")
            s_t, rc_t = evaluate_root(run_root, base / "out_tiny", baseline_path=bpath, require_baseline=True, quiet=True)
            self.assertEqual(rc_t, 1)
            self.assertEqual(s_t["quality_status"], "fail")

            # 3. Missing metrics object -> exit 2 (P0-4)
            b_nomet = json.loads(json.dumps(base_summary))
            b_nomet["cases"][0].pop("metrics")
            bpath.write_text(json.dumps(b_nomet), encoding="utf-8")
            _, rc_nm = evaluate_root(run_root, base / "out_nm", baseline_path=bpath, require_baseline=True, quiet=True)
            self.assertEqual(rc_nm, 2)

            # 4. Missing single required metric inside metrics dict -> exit 3 incompatible (P0-4)
            b_part = json.loads(json.dumps(base_summary))
            b_part["cases"][0]["metrics"].pop("rgb_nrmse")
            bpath.write_text(json.dumps(b_part), encoding="utf-8")
            s_p, rc_p = evaluate_root(run_root, base / "out_p", baseline_path=bpath, require_baseline=True, quiet=True)
            self.assertEqual(rc_p, 3)
            self.assertEqual(s_p["quality_status"], "baseline_missing_or_incompatible")

            # 5. Stale driver_info / probe_spacing / gpu_name -> exit 3 (P0-4)
            for field, val in [("gpu_name", "other_gpu"), ("driver_info", "9.9.9"), ("probe_spacing", 300.0)]:
                b_inc = json.loads(json.dumps(base_summary))
                b_inc["cases"][0]["effective_config"][field] = val
                bpath.write_text(json.dumps(b_inc), encoding="utf-8")
                s_in, rc_in = evaluate_root(run_root, base / f"out_{field}", baseline_path=bpath, require_baseline=True, quiet=True)
                self.assertEqual(rc_in, 3)
                self.assertEqual(s_in["quality_status"], "baseline_missing_or_incompatible")

            # 6. Malformed cases: [null] -> exit 2 without traceback (P0-4, P1-10)
            b_null = json.loads(json.dumps(base_summary))
            b_null["cases"] = [None]
            bpath.write_text(json.dumps(b_null), encoding="utf-8")
            _, rc_null = evaluate_root(run_root, base / "out_null", baseline_path=bpath, require_baseline=True, quiet=True)
            self.assertEqual(rc_null, 2)

            # 7. Duplicate JSON keys & duplicate baseline rows -> exit 2
            bpath.write_text('{"schema": "atlantis.gi_compare/1", "schema": "atlantis.gi_compare/1", "cases": []}', encoding="utf-8")
            _, rc_dup = evaluate_root(run_root, base / "out_dup", baseline_path=bpath, require_baseline=True, quiet=True)
            self.assertEqual(rc_dup, 2)

    def test_c07_anti_false_pass_guards(self) -> None:
        """C-07: Black GPU on lit scene, inactive surfel, wrong DDA flag, empty ROI, placeholder GPU name."""
        with tempfile.TemporaryDirectory() as td:
            base = pathlib.Path(td)

            r_blk = base / "black_gpu"
            _build_synthetic_bundle(r_blk, gpu_fn=lambda x, y: (0.0, 0.0, 0.0))
            _, rc = evaluate_root(r_blk, r_blk / "out", quiet=True)
            self.assertEqual(rc, 1)

            r_nosurf = base / "nosurf"
            _build_synthetic_bundle(r_nosurf, variant="S-ADAPT", gen_overrides={"active_surfels": 0})
            _, rc = evaluate_root(r_nosurf, r_nosurf / "out", quiet=True)
            self.assertEqual(rc, 1)

            r_dda = base / "bad_dda"
            _build_synthetic_bundle(r_dda, variant="W-DDA", gen_overrides={"trace_mode": 0})
            _, rc = evaluate_root(r_dda, r_dda / "out", quiet=True)
            self.assertEqual(rc, 1)

            r_roi = base / "empty_roi"
            _build_synthetic_bundle(r_roi, case="cornell", camera="front", surface_fn=lambda x, y: 0)
            s_roi, rc = evaluate_root(r_roi, r_roi / "out", quiet=True)
            self.assertEqual(rc, 1)
            self.assertTrue(any("empty" in e.lower() for e in s_roi["failures"]["invariant_failures"]))

            # Placeholder "vulkan_device" gpu_name rejected (P0-4).
            r_ph = base / "placeholder_gpu"
            _build_synthetic_bundle(r_ph, gen_overrides={"gpu_name": "vulkan_device"})
            _, rc = evaluate_root(r_ph, r_ph / "out", quiet=True)
            self.assertEqual(rc, 2)

    def test_d04_wave21d_adversarial_audit_counterexamples(self) -> None:
        """Spec 0374 D-04: Covers every counterexample from audit_compare.py and real_compare.py."""
        with tempfile.TemporaryDirectory() as td:
            base = pathlib.Path(td)

            # 1. Partial subset evaluated as --profile full -> exit 2 (P0-2)
            r_sub = base / "subset_full"
            _build_synthetic_bundle(r_sub)
            _, rc = evaluate_root(r_sub, r_sub / "out", profile="full", quiet=True)
            self.assertEqual(rc, 2)

            # 2. Copied seed (same_seed) -> exit 2 (P0-3)
            r_ss = base / "same_seed"
            _build_synthetic_bundle(r_ss)
            shutil.rmtree(r_ss / "synth/front/ref/249083")
            shutil.copytree(r_ss / "synth/front/ref/20261220", r_ss / "synth/front/ref/249083")
            _, rc = evaluate_root(r_ss, r_ss / "out", quiet=True)
            self.assertEqual(rc, 2)

            # 3. Mutated camera view_matrix while keeping old input_id -> exit 2 (P1-4)
            r_vm = base / "view_tamper"
            _build_synthetic_bundle(r_vm)
            mp = r_vm / "synth/front/gpu/W-ROMA/f0032/manifest.json"
            m = json.loads(mp.read_text(encoding="utf-8"))
            m["input"]["view_matrix"][14] = 123.0
            mp.write_text(json.dumps(m), encoding="utf-8")
            _, rc = evaluate_root(r_vm, r_vm / "out", quiet=True)
            self.assertEqual(rc, 2)

            # 4. Deleted auxiliary binary listed in manifest (normal.f32.bin) -> exit 2 (P1-4)
            r_aux = base / "aux_missing"
            _build_synthetic_bundle(r_aux, include_aux_normal=True)
            (r_aux / "synth/front/ref/249083/normal.f32.bin").unlink()
            _, rc = evaluate_root(r_aux, r_aux / "out", quiet=True)
            self.assertEqual(rc, 2)

            # 5. Early frame fallback + missing f0029 in trailing window 25..32 -> exit 2 (P1-5, P1-7)
            r_hist = base / "history"
            _build_synthetic_bundle(r_hist, frames=list(range(25, 33)))
            p25 = r_hist / "synth/front/gpu/W-ROMA/f0025/manifest.json"
            m25 = json.loads(p25.read_text(encoding="utf-8"))
            m25["generation"]["fallback_or_downgrade"] = True
            p25.write_text(json.dumps(m25), encoding="utf-8")
            shutil.rmtree(r_hist / "synth/front/gpu/W-ROMA/f0029")
            s_h, rc = evaluate_root(r_hist, r_hist / "out", quiet=True)
            self.assertEqual(rc, 2)
            self.assertTrue(s_h["failures"]["invariant_failures"])

            # 6. Orphan gpu/ dir without ref/ -> exit 2 (P0-2)
            r_orp = base / "orphan"
            _build_synthetic_bundle(r_orp)
            shutil.copytree(r_orp / "synth/front/gpu", r_orp / "lost/front/gpu")
            _, rc = evaluate_root(r_orp, r_orp / "out", quiet=True)
            self.assertEqual(rc, 2)

            # 7. Unknown variant dir, wrong variant/kind/frame metadata, invalid None/bool types -> exit 2 (P1-5, P1-10, P2-8)
            r_unk = base / "unknown_var"
            _build_synthetic_bundle(r_unk)
            (r_unk / "synth/front/gpu/W-ROMA").rename(r_unk / "synth/front/gpu/UNKNOWN")
            _, rc = evaluate_root(r_unk, r_unk / "out", quiet=True)
            self.assertEqual(rc, 2)

            r_badt = base / "bad_type"
            _build_synthetic_bundle(r_badt, gen_overrides={"staggered_stride": None})
            _, rc = evaluate_root(r_badt, r_badt / "out", quiet=True)
            self.assertEqual(rc, 2)

            r_bool = base / "bool_as_int"
            _build_synthetic_bundle(r_bool, gen_overrides={"staggered_stride": True})
            _, rc = evaluate_root(r_bool, r_bool / "out", quiet=True)
            self.assertEqual(rc, 2)

            r_sp = base / "screen_probe_on"
            _build_synthetic_bundle(r_sp, gen_overrides={"screen_probe_enabled": True})
            _, rc = evaluate_root(r_sp, r_sp / "out", quiet=True)
            self.assertEqual(rc, 1)

            # 8. Surfel missing ws/ww diagnostics -> exit 2 (P1-5)
            r_nows = base / "no_ws"
            _build_synthetic_bundle(r_nows, variant="S-ADAPT", include_default_surfel_diag=False)
            _, rc = evaluate_root(r_nows, r_nows / "out", quiet=True)
            self.assertEqual(rc, 2)

            # 9. Mixed ws=0.5, ww=0.5 double-weighted surfel_gi -> exit 1 (P1-5)
            r_dwm = base / "double_weight_mixed"
            _build_synthetic_bundle(
                r_dwm,
                variant="S-ADAPT",
                ws_fn=lambda x, y: 0.5,
                ww_fn=lambda x, y: 0.5,
                surfel_gi_fn=lambda x, y: (0.1, 0.075, 0.05),
            )
            _, rc = evaluate_root(r_dwm, r_dwm / "out", quiet=True)
            self.assertEqual(rc, 1)

            # 10. Zero-light both bright + fallback -> exit 1 (P1-6)
            r_zb = base / "zero_bright"
            _build_synthetic_bundle(r_zb, light_scale=0.0, gen_overrides={"fallback_or_downgrade": True})
            s_zb, rc = evaluate_root(r_zb, r_zb / "out", quiet=True)
            self.assertEqual(rc, 1)
            self.assertEqual(s_zb["controls"][0]["status"], "fail")

            # 11. Unpaired 2x scaling -> exit 1 (P1-6)
            r_u2 = base / "unpaired_2x"
            _build_synthetic_bundle(r_u2, case="synth_light2", light_scale=2.0)
            s_u2, rc = evaluate_root(r_u2, r_u2 / "out", quiet=True)
            self.assertEqual(rc, 1)
            self.assertEqual(s_u2["controls"][0]["status"], "fail")

            # 12. Constant-field single-channel tint corruption (same luminance Y, wrong RGB) -> exit 1 (P1-6)
            r_cf = base / "const_tint"
            l0 = 1.0
            exp = 0.73 * l0
            # Make R high, B low while keeping Y == 0.73 exact!
            _build_synthetic_bundle(
                r_cf,
                gpu_fn=lambda x, y: (exp + 0.10, exp - 0.029726, exp),
                gen_overrides={"constant_field_override": l0},
            )
            s_cf, rc = evaluate_root(r_cf, r_cf / "out", quiet=True)
            self.assertEqual(rc, 1)
            self.assertEqual(s_cf["controls"][0]["status"], "fail")

            # 13. offscreen_red missing red bleed -> exit 1 (P1-6)
            r_or = base / "offscreen_no_red"
            _build_synthetic_bundle(r_or, case="cornell", camera="offscreen_red", gpu_fn=lambda x, y: (0.1, 0.2, 0.2))
            _, rc = evaluate_root(r_or, r_or / "out", quiet=True)
            self.assertEqual(rc, 1)

            # 14. T90 step_only_f16 (missing post-step frames & active_surfels=0) -> exit 2 (P1-7)
            r_st = base / "step_only_f16"
            _build_synthetic_bundle(
                r_st,
                case="synth_light_step",
                variant="S-ADAPT",
                frames=[16],
                gen_overrides={"light_sequence": "light-step", "active_surfels": 0},
            )
            _, rc = evaluate_root(r_st, r_st / "out", quiet=True)
            self.assertEqual(rc, 2)

            # 15. Lit scene all-black CPU + all-black GPU -> exit 1 (P0-3)
            r_bl = base / "black_lit_both"
            _build_synthetic_bundle(r_bl, ref_fn=lambda x, y: (0.0, 0.0, 0.0), gpu_fn=lambda x, y: (0.0, 0.0, 0.0))
            _, rc = evaluate_root(r_bl, r_bl / "out", quiet=True)
            self.assertEqual(rc, 1)

            # 16. run.py rejects --cases typo and non-empty --out with exit 2 (P0-2)
            out_nonempty = base / "nonempty_out"
            out_nonempty.mkdir()
            (out_nonempty / "stale.txt").write_text("old", encoding="utf-8")
            p_ne = subprocess.run(
                [sys.executable, str(SCRIPT_DIR / "run.py"), "--build-dir", str(base), "--profile", "full", "--out", str(out_nonempty)],
                capture_output=True, text=True, check=False,
            )
            self.assertEqual(p_ne.returncode, 2)

            p_typo = subprocess.run(
                [sys.executable, str(SCRIPT_DIR / "run.py"), "--build-dir", str(base), "--profile", "full", "--cases", "typo", "--out", str(base / "typo_out")],
                capture_output=True, text=True, check=False,
            )
            self.assertEqual(p_typo.returncode, 2)

            # 17. compare.py CLI accepts --repro and rejects missing --repro with exit 2 (P1-10)
            p_rep = subprocess.run(
                [sys.executable, str(SCRIPT_DIR / "compare.py"), "--input", str(r_sub), "--out", str(base / "cli_out"), "--repro", str(base / "missing_repro.json")],
                capture_output=True, text=True, check=False,
            )
            self.assertEqual(p_rep.returncode, 2)


    def test_e01_bom_annotation_and_known_limitations(self) -> None:
        """Spec 0379 R1/R2/R5: BOM annotation on every row; KL-1 only with the cosine supplement; gating unchanged."""
        with tempfile.TemporaryDirectory() as td:
            base = pathlib.Path(td)
            geom = {"probe_dims": [11, 11, 11], "probe_spacing": 0.56}

            r_adapt = base / "adapt"
            _build_synthetic_bundle(r_adapt, variant="S-ADAPT", gen_overrides=geom)
            s_adapt, rc_adapt = evaluate_root(r_adapt, r_adapt / "out", quiet=True)
            self.assertEqual(rc_adapt, 0)
            self.assertEqual(s_adapt["cases"][0]["bom"], {"roma_resolution": 96, "nominal_voxel_m": 0.0642})
            self.assertEqual([kl["id"] for kl in s_adapt["known_limitations"]], ["KL-1"])
            self.assertEqual(s_adapt["known_limitations"][0]["applies_to"], ["S-ADAPT"])
            md = (r_adapt / "out" / "summary.md").read_text(encoding="utf-8")
            self.assertIn("| BOM |", md)
            self.assertIn("`96^3 / 0.064 m`", md)
            self.assertIn("## Known Limitations", md)
            self.assertIn("KL-1", md)
            html_text = generate_report(r_adapt / "out" / "summary.json", r_adapt / "report").read_text(encoding="utf-8")
            self.assertIn("panel-kl", html_text)
            self.assertIn("KL-1", html_text)

            r_w = base / "world"
            _build_synthetic_bundle(r_w, variant="W-ROMA", gen_overrides=geom)
            s_w, rc_w = evaluate_root(r_w, r_w / "out", quiet=True)
            self.assertEqual(rc_w, 0)
            self.assertEqual(s_w["known_limitations"], [])
            md_w = (r_w / "out" / "summary.md").read_text(encoding="utf-8")
            self.assertIn("| BOM |", md_w)
            self.assertNotIn("## Known Limitations", md_w)

            # Missing probe_dims degrades to a null voxel size in unbaselined runs, never a data error.
            r_nodims = base / "nodims"
            _build_synthetic_bundle(r_nodims, variant="S-ADAPT", gen_overrides={"probe_dims": None})
            s_nd, rc_nd = evaluate_root(r_nodims, r_nodims / "out", quiet=True)
            self.assertEqual(rc_nd, 0)
            self.assertEqual(s_nd["cases"][0]["bom"], {"roma_resolution": 96, "nominal_voxel_m": None})
            self.assertIn("`96^3`", (r_nodims / "out" / "summary.md").read_text(encoding="utf-8"))

            # Exact volume_half_extents / voxel_size_xyz export and PBR W-ROMA KL-1 annotation (Spec 0383 R3).
            r_pbr = base / "pbr_w"
            _build_synthetic_bundle(
                r_pbr,
                case="pbr_material_demo",
                camera="active",
                variant="W-ROMA",
                gen_overrides={"probe_dims": [11, 11, 11], "probe_spacing": 0.56, "volume_half_extents": [2.8, 2.8, 2.8]},
            )
            s_pbr, rc_pbr = evaluate_root(r_pbr, r_pbr / "out", quiet=True)
            self.assertEqual(rc_pbr, 0)
            self.assertAlmostEqual(s_pbr["cases"][0]["bom"]["voxel_size_xyz"][0], 5.6 / 96.0, delta=1e-4)
            self.assertIn("`96^3 / 0.058 m`", (r_pbr / "out" / "summary.md").read_text(encoding="utf-8"))
            self.assertEqual(s_pbr["known_limitations"][0]["applies_to"], ["W-ROMA"])

    def test_f01_wave22_spec0383_gate_hardening(self) -> None:
        """Spec 0383 R1/R2: P0-1 provenance/T90, P0-2 same-row breach preservation, P2-4 T90 window, P2-5 bad types."""
        from compare import compare_against_baseline

        with tempfile.TemporaryDirectory() as td:
            base = pathlib.Path(td)

            # P0-1a: Driverless GPU manifest is rejected with exit 2 (never passes --require-baseline).
            r_drv = base / "driverless"
            _build_synthetic_bundle(r_drv, ref_fn=lambda x, y: (0.5, 0.5, 0.5), gpu_fn=lambda x, y: (0.55, 0.55, 0.55))
            for mp in r_drv.rglob("manifest.json"):
                doc = json.loads(mp.read_text(encoding="utf-8"))
                if doc["generation"]["kind"] == "gpu":
                    doc["generation"].pop("driver_info", None)
                    mp.write_text(json.dumps(doc), encoding="utf-8")
            _, rc_drv = evaluate_root(r_drv, base / "drv_out", quiet=True)
            self.assertEqual(rc_drv, 2)

            # Build valid baseline bundle.
            r_ok = base / "valid"
            _build_synthetic_bundle(r_ok, ref_fn=lambda x, y: (0.5, 0.5, 0.5), gpu_fn=lambda x, y: (0.55, 0.55, 0.55))
            orig, rc_ok = evaluate_root(r_ok, base / "valid_out", quiet=True)
            self.assertEqual(rc_ok, 0)
            bpath = base / "approved.json"

            # P0-1b: probe_dims mismatch -> incompatible (exit 3 under --require-baseline).
            b_dims = json.loads(json.dumps(orig))
            b_dims["cases"][0]["effective_config"]["probe_dims"] = [21, 21, 21]
            bpath.write_text(json.dumps(b_dims), encoding="utf-8")
            s_dims, rc_dims = evaluate_root(r_ok, base / "dims_out", baseline_path=bpath, require_baseline=True, quiet=True)
            self.assertEqual(rc_dims, 3)
            self.assertEqual(s_dims["quality_status"], "baseline_missing_or_incompatible")

            # P2-5: Non-hashable list in baseline driver_info -> exit 2 (no TypeError).
            b_type = json.loads(json.dumps(orig))
            b_type["cases"][0]["effective_config"]["driver_info"] = []
            bpath.write_text(json.dumps(b_type), encoding="utf-8")
            _, rc_type = evaluate_root(r_ok, base / "type_out", baseline_path=bpath, require_baseline=True, quiet=True)
            self.assertEqual(rc_type, 2)

            # P0-1c: Missing baseline T90 status/provenance + current timeout -> data error (never pass).
            b_t90 = json.loads(json.dumps(orig))
            b_t90["t90_experiments"] = [{"case": "cornell_light_step", "camera": "front", "variant": "S-ADAPT"}]
            bpath.write_text(json.dumps(b_t90), encoding="utf-8")
            q_st, d_err, r_err, c_err = compare_against_baseline(
                orig["cases"],
                [{"case": "cornell_light_step", "camera": "front", "variant": "S-ADAPT", "status": "not_converged", "t90_frames": None, "t90_display": ">32"}],
                bpath,
                True,
            )
            self.assertNotEqual(q_st, "pass")
            self.assertTrue(d_err or c_err or r_err)

            # P0-2: Same-row NRMSE breach + missing luminance_bias -> regression FAIL (exit 1) regardless of require_baseline.
            b_mix = json.loads(json.dumps(orig))
            b_mix["cases"][0]["metrics"]["rgb_nrmse"] = 0.0
            b_mix["cases"][0]["metrics"]["luminance_bias"] = None
            bpath.write_text(json.dumps(b_mix), encoding="utf-8")
            for req in (False, True):
                s_mix, rc_mix = evaluate_root(
                    r_ok, base / f"mix_{req}", baseline_path=bpath, require_baseline=req, quiet=True
                )
                self.assertEqual(rc_mix, 1)
                self.assertEqual(s_mix["quality_status"], "fail")
                self.assertTrue(s_mix["cases"][0]["baseline_delta"]["breaches"])

            # P2-4: T90 step 31 convergence on 34-step window vs right-censored on 32-step window.
            t32 = compute_t90_metric(0.0, 1.0, [(s, float(s >= 31)) for s in range(1, 33)], 1.0, 1.0)
            self.assertEqual(t32["status"], "right_censored")
            self.assertIsNone(t32["t90_frames"])
            t34 = compute_t90_metric(0.0, 1.0, [(s, float(s >= 31)) for s in range(1, 35)], 1.0, 1.0)
            self.assertEqual(t34["status"], "converged")
            self.assertEqual(t34["t90_frames"], 31)
            t34_late = compute_t90_metric(0.0, 1.0, [(s, float(s >= 33)) for s in range(1, 35)], 1.0, 1.0)
            self.assertEqual(t34_late["status"], "not_converged")
            self.assertEqual(t34_late["t90_display"], ">32")

            # P2-5: Non-int seeds in run_manifest.json partial mode -> exit 2 (no crash).
            r_rm = base / "bad_rm"
            _build_synthetic_bundle(r_rm)
            (r_rm / "run_manifest.json").write_text(
                json.dumps({"schema": "atlantis.gi_run_manifest/1", "profile": "partial",
                            "cases": [{"case": "synth", "camera": "front", "seeds": "two", "variants": {}}]}),
                encoding="utf-8",
            )
            _, rc_rm = evaluate_root(r_rm, base / "bad_rm_out", profile="partial", quiet=True)
            self.assertEqual(rc_rm, 2)

    def test_e02_voxel_shell_bias_scales_with_voxel_size(self) -> None:
        """Spec 0379 R4/R5: conservative shell over-reads, more at coarser BOM (deterministic seed)."""
        from voxel_shell_model import shell_bias

        coarse = shell_bias(resolution=48, surfels=24, rays=400, seed=7)
        shipped = shell_bias(resolution=96, surfels=24, rays=400, seed=7)
        for sid in (0, 1):
            self.assertGreater(shipped[sid], 1.0)
            self.assertLess(shipped[sid], 1.5)
        self.assertGreater(sum(coarse.values()), sum(shipped.values()))

    def test_g01_committed_gi_reference_baselines_valid(self) -> None:
        """Spec 0387 R2: every committed GI Reference baseline JSON is strict, host-path-free, and self-consistent."""
        from compare import COMPARE_SCHEMA, compare_against_baseline, load_json_strict

        baselines_dir = SCRIPT_DIR.parents[2] / "tests" / "performance" / "gi_reference_baselines"
        baselines = sorted(baselines_dir.glob("*.json"))
        self.assertGreaterEqual(len(baselines), 1, f"No baseline JSON found under {baselines_dir}")
        host_tokens = ("C:/", "C:\\", "D:/", "D:\\", "/home/", "/Users/")
        for bpath in baselines:
            raw_text = bpath.read_text(encoding="utf-8")
            for tok in host_tokens:
                self.assertNotIn(tok, raw_text, f"Host path token {tok!r} leaked into {bpath.name}")
            doc, err = load_json_strict(bpath)
            self.assertIsNone(err, f"{bpath.name}: {err}")
            assert isinstance(doc, dict)
            self.assertEqual(doc.get("schema"), COMPARE_SCHEMA)
            self.assertEqual(doc.get("profile"), "full")
            self.assertEqual(doc.get("tool_status"), "pass")
            self.assertEqual(doc.get("reference_status"), "ok")
            self.assertEqual(doc.get("exit_code"), 0)
            cases = doc.get("cases")
            t90 = doc.get("t90_experiments")
            self.assertIsInstance(cases, list)
            self.assertEqual(len(cases), 20)
            self.assertIsInstance(t90, list)
            self.assertGreaterEqual(len(t90), 1)
            q_st, d_err, r_err, c_err = compare_against_baseline(
                json.loads(json.dumps(cases)), json.loads(json.dumps(t90)), bpath, True
            )
            self.assertEqual(q_st, "pass", f"{bpath.name}: data={d_err} reg={r_err} compat={c_err}")
            self.assertEqual(d_err, [])
            self.assertEqual(r_err, [])
            self.assertEqual(c_err, [])


if __name__ == "__main__":
    unittest.main()
