#!/usr/bin/env python3
"""Spec 0371 / ADR 0401: Synthetic unit & negative-case tests (C-01 through C-05 and C-07)."""
from __future__ import annotations

import array
import json
import math
import pathlib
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
    input_id: str,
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
) -> dict[str, Any]:
    gen: dict[str, Any] = {
        "kind": kind,
        "git_sha": "testsha",
        "backend": "analytic" if kind == "ref" else "vulkan_deferred_probe_gi",
        "seed": 20261220 if kind == "ref" else 0,
        "spp": 1024 if kind == "ref" else 0,
        "gpu_name": "synthetic_gpu",
        "variant": "W-ROMA" if kind == "gpu" else "",
        "frame": 32 if kind == "gpu" else 0,
        "total_frames": 32 if kind == "gpu" else 0,
        "diffuse_gi_mode": "ProbeWorld" if kind == "gpu" else "",
        "use_surface_cache": True if kind == "gpu" else False,
        "roma_resolution": 96 if kind == "gpu" else 0,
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
    return {
        "schema": CAPTURE_SCHEMA,
        "input_id": input_id,
        "input": {
            "case_name": case,
            "camera_name": camera,
            "width": w,
            "height": h,
            "light_scale": light_scale,
            "integrator_model": "single_bounce_diffuse_black_sky_v1",
            "material_policy": "canonical_lambert_v1",
            "normal_policy": "analytic_plane_normal",
            "region_ids": region_ids or {"red_wall": 1, "green_wall": 2, "floor": 3, "back_wall": 0},
        },
        "generation": gen,
        "files": files,
    }


def _build_synthetic_bundle(
    root: pathlib.Path,
    *,
    case: str = "synth",
    camera: str = "front",
    w: int = 12,
    h: int = 10,
    input_id: str = "0123456789abcdef",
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
    gen_overrides: dict[str, Any] | None = None,
    gi_semantic: str = SEMANTIC_DIFFUSE,
    primary_semantic: str = SEMANTIC_DIFFUSE,
    dual_seed: bool = True,
    light_scale: float = 1.0,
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

    ref_gi = array.array("f", [0.0] * (n * 3))
    sids = array.array("i", [0] * n)
    msk = bytearray(n)
    for y in range(h):
        for x in range(w):
            i = y * w + x
            r, g, b = ref_fn(x, y)
            ref_gi[3 * i], ref_gi[3 * i + 1], ref_gi[3 * i + 2] = r, g, b
            sids[i] = surface_fn(x, y)
            msk[i] = mask_fn(x, y)

    seeds = [20261220, 249083] if dual_seed else [20261220]
    for seed in seeds:
        rdir = root / case / camera / "ref" / str(seed)
        rfiles = [
            _write_array_file(rdir, "gi.f32.bin", _to_le_bytes(ref_gi), "f32", 3, SEMANTIC_DIFFUSE),
            _write_array_file(rdir, "surface_id.i32.bin", _to_le_bytes(sids), "i32", 1, "surface_id"),
            _write_array_file(rdir, "mask.u8.bin", bytes(msk), "u8", 1, "pixel_mask"),
        ]
        rman = _make_manifest(
            input_id, case, camera, w, h, "ref", rfiles,
            light_scale=light_scale, gen_overrides={"seed": seed},
        )
        (rdir / "manifest.json").write_text(json.dumps(rman), encoding="utf-8")

    if align_gpu_sid_fn is not None:
        adir = root / case / camera / "alignment"
        gsids = array.array("i", [align_gpu_sid_fn(x, y) for y in range(h) for x in range(w)])
        afiles = [_write_array_file(adir, "surface_id.i32.bin", _to_le_bytes(gsids), "i32", 1, "surface_id")]
        aman = _make_manifest(input_id, case, camera, w, h, "alignment", afiles, light_scale=light_scale)
        (adir / "manifest.json").write_text(json.dumps(aman), encoding="utf-8")

    f_list = frames or [32]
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
            if ws_fn is not None and ww_fn is not None:
                ws_arr = array.array("f", [ws_fn(x, y) for y in range(h) for x in range(w)])
                ww_arr = array.array("f", [ww_fn(x, y) for y in range(h) for x in range(w)])
                gfiles.append(_write_array_file(fdir, "ws.f32.bin", _to_le_bytes(ws_arr), "f32", 1, "surfel_weight"))
                gfiles.append(_write_array_file(fdir, "ww.f32.bin", _to_le_bytes(ww_arr), "f32", 1, "world_probe_weight"))
            if surfel_gi_fn is not None:
                sg = array.array("f", [0.0] * (n * 3))
                for y in range(h):
                    for x in range(w):
                        i = y * w + x
                        sr, sgb, sb = surfel_gi_fn(x, y)
                        sg[3 * i], sg[3 * i + 1], sg[3 * i + 2] = sr, sgb, sb
                gfiles.append(_write_array_file(fdir, "surfel_gi.f32.bin", _to_le_bytes(sg), "f32", 3, SEMANTIC_SURFEL_WEIGHTED))

        g_ovr = {
            "variant": variant,
            "frame": fnum,
            "total_frames": max(f_list),
            "primary_semantic": primary_semantic,
        }
        if variant.startswith("S-"):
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
        gman = _make_manifest(input_id, case, camera, w, h, "gpu", gfiles, light_scale=light_scale, gen_overrides=g_ovr)
        (fdir / "manifest.json").write_text(json.dumps(gman), encoding="utf-8")
    return root


class GiCompareWave21CTests(unittest.TestCase):
    def test_c01_exact_synthetic_metrics(self) -> None:
        """C-01: G=R -> 0, G=1.1R -> NRMSE=0.1 Bias=+0.1, G=0 -> NRMSE=1 Bias=-1 (tol 1e-6)."""
        with tempfile.TemporaryDirectory() as td:
            base = pathlib.Path(td)
            for tag, scale, exp_nrmse, exp_bias, expect_rc in [
                ("eq", 1.0, 0.0, 0.0, 0),
                ("up10", 1.1, 0.1, 0.1, 0),
                ("zero", 0.0, 1.0, -1.0, 1),  # G=0 triggers lit-black invariant (rc=1) while computing exact math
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
            # Dark-only excess: top-left 4x4 dark (0.005), rest bright (1.0). Add +0.1 ONLY to dark pixels.
            r_dark = base / "dark"
            _build_synthetic_bundle(
                r_dark,
                ref_fn=lambda x, y: (0.005, 0.005, 0.005) if (x < 4 and y < 4) else (1.0, 1.0, 1.0),
                gpu_fn=lambda x, y: (0.105, 0.105, 0.105) if (x < 4 and y < 4) else (1.0, 1.0, 1.0),
            )
            s_dark, rc = evaluate_root(r_dark, r_dark / "out", quiet=True)
            self.assertEqual(rc, 0)
            self.assertAlmostEqual(s_dark["cases"][0]["metrics"]["dark_excess_mean"], 0.1, delta=1e-5)

            # Contact-only perturbation: perturb pixels right along x=5..6 seam (surface_id 0 vs 1/3).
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

            # Single-frame spike in frames 25..32 increases static_jitter_over_W.
            r_jit = base / "jitter"
            _build_synthetic_bundle(
                r_jit,
                frames=list(range(25, 33)),
                frame_scale_fn=lambda f: 1.8 if f == 28 else 1.0,
            )
            s_jit, rc = evaluate_root(r_jit, r_jit / "out", quiet=True)
            self.assertEqual(rc, 0)
            self.assertGreater(s_jit["cases"][0]["temporal"]["static_jitter_over_W"], 0.1)

            # T90: 3-consecutive rule (isolated hit at step 2 ignored; consecutive hit at steps 5,6,7 -> T90=5).
            series_hit = [(1, 0.2), (2, 0.95), (3, 0.6), (4, 0.7), (5, 0.92), (6, 0.96), (7, 1.00), (8, 1.00)]
            t_ok = compute_t90_metric(0.0, 1.0, series_hit, 1.0, 1.0)
            self.assertEqual(t_ok["t90_frames"], 5)
            self.assertEqual(t_ok["status"], "converged")

            # T90 timeout (>32)
            series_slow = [(s, 0.5) for s in range(1, 33)]
            t_slow = compute_t90_metric(0.0, 1.0, series_slow, 1.0, 1.0)
            self.assertIsNone(t_slow["t90_frames"])
            self.assertEqual(t_slow["status"], "not_converged")
            self.assertEqual(t_slow["t90_display"], ">32")

            # T90 amplitude < 0.01 W -> no_effective_response
            t_flat = compute_t90_metric(0.0, 0.005, [(1, 0.005), (2, 0.005), (3, 0.005)], 1.0, 0.005)
            self.assertEqual(t_flat["status"], "no_effective_response")

    def test_c03_negative_data_and_semantic_corruption(self) -> None:
        """C-03: Truncated bytes, NaN/Inf, Y-flip, camera mismatch, missing frame, swapped semantic, double ws."""
        with tempfile.TemporaryDirectory() as td:
            base = pathlib.Path(td)

            # 1. Truncated binary -> exit 2
            r_trunc = base / "trunc"
            _build_synthetic_bundle(r_trunc)
            gbin = r_trunc / "synth/front/gpu/W-ROMA/f0032/gi.f32.bin"
            gbin.write_bytes(gbin.read_bytes()[:-4])
            _, rc = evaluate_root(r_trunc, r_trunc / "out", quiet=True)
            self.assertEqual(rc, 2)

            # 2. NaN inside GPU HDR (even if manifest digest matches!) -> exit 2
            r_nan = base / "nan"
            _build_synthetic_bundle(r_nan, gpu_fn=lambda x, y: (float("nan"), 0.2, 0.2) if (x == 0 and y == 0) else (0.4, 0.3, 0.2))
            _, rc = evaluate_root(r_nan, r_nan / "out", quiet=True)
            self.assertEqual(rc, 2)

            # 3. Y-flipped alignment IDs -> interior match < 99.5% -> exit 1
            r_flip = base / "yflip"
            _build_synthetic_bundle(
                r_flip,
                surface_fn=lambda x, y: 0 if y < 5 else 1,
                align_gpu_sid_fn=lambda x, y: 1 if y < 5 else 0,
            )
            _, rc = evaluate_root(r_flip, r_flip / "out", quiet=True)
            self.assertEqual(rc, 1)

            # 4. Mutated camera / input_id mismatch -> exit 2
            r_cam = base / "cam"
            _build_synthetic_bundle(r_cam)
            gm_path = r_cam / "synth/front/gpu/W-ROMA/f0032/manifest.json"
            gm = json.loads(gm_path.read_text(encoding="utf-8"))
            gm["input_id"] = "deadbeefcafebabe"
            gm_path.write_text(json.dumps(gm), encoding="utf-8")
            _, rc = evaluate_root(r_cam, r_cam / "out", quiet=True)
            self.assertEqual(rc, 2)

            # 5. Missing GPU frame dir -> exit 2
            r_miss = base / "miss"
            _build_synthetic_bundle(r_miss)
            for p in (r_miss / "synth/front/gpu/W-ROMA/f0032").iterdir():
                p.unlink()
            (r_miss / "synth/front/gpu/W-ROMA/f0032").rmdir()
            _, rc = evaluate_root(r_miss, r_miss / "out", quiet=True)
            self.assertEqual(rc, 2)

            # 6. SurfelGiOnly semantic fed as primary GI -> exit 2
            r_sem = base / "sem"
            _build_synthetic_bundle(r_sem, variant="S-ADAPT", gi_semantic=SEMANTIC_SURFEL_WEIGHTED, primary_semantic=SEMANTIC_SURFEL_WEIGHTED)
            _, rc = evaluate_root(r_sem, r_sem / "out", quiet=True)
            self.assertEqual(rc, 2)

            # 7. Double-weighted ws anomaly (surfel_gi = ws * gi instead of == gi when ww == 0) -> exit 1
            r_dw = base / "double_ws"
            _build_synthetic_bundle(
                r_dw,
                variant="S-ADAPT",
                ref_fn=lambda x, y: (0.4, 0.4, 0.4),
                gpu_fn=lambda x, y: (0.4, 0.4, 0.4),
                ws_fn=lambda x, y: 0.5,
                ww_fn=lambda x, y: 0.0,
                surfel_gi_fn=lambda x, y: (0.2, 0.2, 0.2),  # 0.5 * gi => ratio 0.5 == ws => double-weighted!
            )
            s_dw, rc = evaluate_root(r_dw, r_dw / "out", quiet=True)
            self.assertEqual(rc, 1)
            self.assertTrue(any("double-multiplied" in e for e in s_dw["failures"]["invariant_failures"]))

    def test_c04_offline_recompute_and_report_independence(self) -> None:
        """C-04: Offline recompute matches bit-for-bit; preview exposure changes never alter metrics; HTML offline."""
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

            idx1 = generate_report(base / "rep1/summary.json", base / "rep1", exposure=1.0)
            idx2 = generate_report(base / "rep2/summary.json", base / "rep2", exposure=3.0)
            self.assertTrue(idx1.is_file() and idx2.is_file())
            # Preview exposure must NOT alter summary.json metrics.
            j1 = json.loads((base / "rep1/summary.json").read_text(encoding="utf-8"))
            j2 = json.loads((base / "rep2/summary.json").read_text(encoding="utf-8"))
            self.assertEqual(j1["cases"][0]["metrics"], j2["cases"][0]["metrics"])
            # Offline HTML must contain zero external http/https links.
            html_txt = idx1.read_text(encoding="utf-8")
            self.assertNotIn("http://", html_txt)
            self.assertNotIn("https://", html_txt)
            # PNG signature verified.
            pngs = list((base / "rep1/assets").glob("*.png"))
            self.assertGreaterEqual(len(pngs), 7)
            for p in pngs:
                self.assertTrue(p.read_bytes().startswith(b"\x89PNG\r\n\x1a\n"))

    def test_c05_baseline_thresholds_and_compat(self) -> None:
        """C-05: At threshold -> exit 0, above threshold -> exit 1, incompatible -> exit 3, corrupt -> exit 2."""
        with tempfile.TemporaryDirectory() as td:
            base = pathlib.Path(td)
            run_root = base / "run"
            _build_synthetic_bundle(run_root, ref_fn=lambda x, y: (0.5, 0.5, 0.5), gpu_fn=lambda x, y: (0.55, 0.55, 0.55))
            base_summary, rc = evaluate_root(run_root, base / "base_out", revision="base_sha", quiet=True)
            self.assertEqual(rc, 0)
            bpath = base / "approved_baseline.json"

            # 1. Exact threshold (cur == b + max(0.01, 0.05*b) and |cur_bias| == |b| + 0.02) -> PASS (0)
            b_exact = json.loads(json.dumps(base_summary))
            cur_nrmse = b_exact["cases"][0]["metrics"]["rgb_nrmse"]
            cur_bias = b_exact["cases"][0]["metrics"]["luminance_bias"]
            b_exact["cases"][0]["metrics"]["rgb_nrmse"] = cur_nrmse - 0.01
            b_exact["cases"][0]["metrics"]["luminance_bias"] = cur_bias - 0.02
            bpath.write_text(json.dumps(b_exact), encoding="utf-8")
            s_eq, rc_eq = evaluate_root(run_root, base / "out_eq", revision="new_sha", baseline_path=bpath, require_baseline=True, quiet=True)
            self.assertEqual(rc_eq, 0)
            self.assertEqual(s_eq["quality_status"], "pass")

            # 2. Exceeds threshold (baseline NRMSE = cur - 0.02 -> limit < cur) -> FAIL (1)
            b_over = json.loads(json.dumps(base_summary))
            b_over["cases"][0]["metrics"]["rgb_nrmse"] = cur_nrmse - 0.02
            bpath.write_text(json.dumps(b_over), encoding="utf-8")
            s_ov, rc_ov = evaluate_root(run_root, base / "out_over", revision="new_sha", baseline_path=bpath, require_baseline=True, quiet=True)
            self.assertEqual(rc_ov, 1)
            self.assertEqual(s_ov["quality_status"], "fail")

            # 3. Incompatible GPU hardware in baseline with --require-baseline -> exit 3
            b_inc = json.loads(json.dumps(base_summary))
            b_inc["cases"][0]["effective_config"]["gpu_name"] = "different_gpu_model"
            bpath.write_text(json.dumps(b_inc), encoding="utf-8")
            s_in, rc_in = evaluate_root(run_root, base / "out_inc", baseline_path=bpath, require_baseline=True, quiet=True)
            self.assertEqual(rc_in, 3)
            self.assertEqual(s_in["quality_status"], "baseline_missing_or_incompatible")

            # 4. Corrupted baseline JSON -> exit 2
            bpath.write_text("{not valid json", encoding="utf-8")
            _, rc_bad = evaluate_root(run_root, base / "out_bad", baseline_path=bpath, require_baseline=True, quiet=True)
            self.assertEqual(rc_bad, 2)

    def test_c07_anti_false_pass_guards(self) -> None:
        """C-07: Black GPU on lit scene, inactive surfel / zero ws, wrong DDA flag, and empty required ROI fail cleanly."""
        with tempfile.TemporaryDirectory() as td:
            base = pathlib.Path(td)

            # 1. Black GPU on lit scene -> exit 1
            r_blk = base / "black_gpu"
            _build_synthetic_bundle(r_blk, gpu_fn=lambda x, y: (0.0, 0.0, 0.0))
            _, rc = evaluate_root(r_blk, r_blk / "out", quiet=True)
            self.assertEqual(rc, 1)

            # 2. Surfel variant with active_surfels = 0 -> exit 1
            r_nosurf = base / "nosurf"
            _build_synthetic_bundle(r_nosurf, variant="S-ADAPT", gen_overrides={"active_surfels": 0})
            _, rc = evaluate_root(r_nosurf, r_nosurf / "out", quiet=True)
            self.assertEqual(rc, 1)

            # 3. W-DDA variant with wrong trace_mode=0 -> exit 1
            r_dda = base / "bad_dda"
            _build_synthetic_bundle(r_dda, variant="W-DDA", gen_overrides={"trace_mode": 0})
            _, rc = evaluate_root(r_dda, r_dda / "out", quiet=True)
            self.assertEqual(rc, 1)

            # 4. Empty required ROI on cornell/front (all surface_id = 0 -> missing red_wall/floor & contact C=0) -> exit 1
            r_roi = base / "empty_roi"
            _build_synthetic_bundle(r_roi, case="cornell", camera="front", surface_fn=lambda x, y: 0)
            s_roi, rc = evaluate_root(r_roi, r_roi / "out", quiet=True)
            self.assertEqual(rc, 1)
            self.assertTrue(any("empty" in e.lower() for e in s_roi["failures"]["invariant_failures"]))


if __name__ == "__main__":
    unittest.main()
