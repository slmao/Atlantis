#!/usr/bin/env python3
"""Spec 0369/0371 / ADR 0401: Stdlib Python validator & linear HDR comparator (atlantis.gi_compare/1)."""
from __future__ import annotations

import argparse
import array
import datetime
import json
import math
import os
import pathlib
import sys
from typing import Any

CAPTURE_SCHEMA = "atlantis.gi_capture/1"
COMPARE_SCHEMA = "atlantis.gi_compare/1"
SEMANTIC_DIFFUSE = "diffuse_indirect_outgoing"
SEMANTIC_SURFEL_WEIGHTED = "surfel_weighted_contribution"
VARIANT_ORDER = ["W-DDA", "W-ROMA", "S-ROMA", "S-ADAPT", "S-DDA"]

MASK_SOLID_HIT = 1 << 0
MASK_EMITTER = 1 << 1
MASK_VALID_RECEIVER = 1 << 2

VARIANT_CONTRACTS: dict[str, dict[str, Any]] = {
    "W-DDA": {"diffuse_gi_mode": "ProbeWorld", "trace_mode": 1, "surfel_enabled": False},
    "W-ROMA": {"diffuse_gi_mode": "ProbeWorld", "trace_mode": 0, "surfel_enabled": False},
    "S-ROMA": {
        "diffuse_gi_mode": "ProbeSurfel",
        "trace_mode": 0,
        "surfel_enabled": True,
        "surfel_cosine_supplement": False,
    },
    "S-ADAPT": {
        "diffuse_gi_mode": "ProbeSurfel",
        "trace_mode": 0,
        "surfel_enabled": True,
        "surfel_cosine_supplement": True,
    },
    "S-DDA": {"diffuse_gi_mode": "ProbeSurfel", "trace_mode": 1, "surfel_enabled": True},
}


def fnv1a64_hex(data: bytes) -> str:
    h = 14695981039346656037
    prime = 1099511628211
    mask64 = 0xFFFFFFFFFFFFFFFF
    for b in data:
        h = ((h ^ b) * prime) & mask64
    return f"{h:016x}"


def lum(r: float, g: float, b: float) -> float:
    return 0.2126 * r + 0.7152 * g + 0.0722 * b


def is_primary_mask(m: int) -> bool:
    return (m & MASK_SOLID_HIT) != 0 and (m & MASK_VALID_RECEIVER) != 0 and (m & MASK_EMITTER) == 0


def percentile_sorted(vals: list[float], p: float) -> float:
    if not vals:
        return 0.0
    idx = max(0, min(len(vals) - 1, math.ceil(p * len(vals)) - 1))
    return vals[idx]


def rel_posix(path: pathlib.Path, base: pathlib.Path) -> str:
    return pathlib.Path(os.path.relpath(path.resolve(), base.resolve())).as_posix()


def load_manifest(dir_path: pathlib.Path) -> tuple[dict[str, Any], list[str]]:
    errors: list[str] = []
    mpath = dir_path / "manifest.json"
    if not mpath.is_file():
        return {}, [f"Missing manifest.json in {dir_path}"]
    try:
        m = json.loads(mpath.read_text(encoding="utf-8"))
    except Exception as exc:
        return {}, [f"Invalid JSON in {mpath}: {exc}"]
    if not isinstance(m, dict):
        return {}, [f"Manifest root is not an object in {mpath}"]
    if m.get("schema") != CAPTURE_SCHEMA:
        errors.append(f"Unsupported schema '{m.get('schema')}' in {mpath}")
    if not m.get("input_id"):
        errors.append(f"Missing input_id in {mpath}")
    return m, errors


def read_checked_array(
    dir_path: pathlib.Path,
    manifest: dict[str, Any],
    filename: str,
    expected_dtype: str,
    expected_channels: int,
    expected_semantic: str | None = None,
) -> tuple[array.array | bytes | None, list[str]]:
    errors: list[str] = []
    w = int(manifest.get("input", {}).get("width", 0))
    h = int(manifest.get("input", {}).get("height", 0))
    if w <= 0 or h <= 0:
        return None, [f"Invalid dimensions {w}x{h} in {dir_path}"]

    file_entry = None
    for f in manifest.get("files", []):
        if f.get("name") == filename:
            file_entry = f
            break
    if file_entry is None:
        return None, [f"File '{filename}' not listed in manifest {dir_path}"]
    if not file_entry.get("complete", False):
        return None, [f"File '{filename}' marked incomplete in {dir_path}"]
    if file_entry.get("dtype") != expected_dtype or int(file_entry.get("channels", -1)) != expected_channels:
        return None, [f"Dtype/channels mismatch for {filename} in {dir_path}"]
    if expected_semantic is not None and file_entry.get("semantic") != expected_semantic:
        return None, [
            f"Semantic mismatch for {filename} in {dir_path}: got '{file_entry.get('semantic')}', "
            f"expected '{expected_semantic}'"
        ]

    fpath = dir_path / filename
    if not fpath.is_file():
        return None, [f"Missing binary file {fpath}"]
    raw = fpath.read_bytes()
    itemsize = {"f32": 4, "i32": 4, "u8": 1}[expected_dtype]
    expected_bytes = w * h * expected_channels * itemsize
    if len(raw) != expected_bytes or int(file_entry.get("bytes", -1)) != expected_bytes:
        return None, [f"Byte size mismatch for {fpath}: actual={len(raw)} expected={expected_bytes}"]
    actual_hash = fnv1a64_hex(raw)
    if file_entry.get("fnv1a64") != actual_hash:
        return None, [f"Digest mismatch for {fpath}: actual={actual_hash} manifest={file_entry.get('fnv1a64')}"]

    if expected_dtype == "u8":
        return raw, errors
    typecode = "f" if expected_dtype == "f32" else "i"
    arr = array.array(typecode)
    arr.frombytes(raw)
    if sys.byteorder != "little":
        arr.byteswap()
    if expected_dtype == "f32":
        for idx, val in enumerate(arr):
            if not math.isfinite(val):
                errors.append(f"Non-finite float at index {idx} in {fpath}")
                break
    return arr, errors


def compute_alignment(ref_ids: array.array, gpu_ids: array.array, w: int, h: int) -> dict[str, Any]:
    total = w * h
    full_mis = 0
    boundary = 0
    interior = 0
    interior_mis = 0
    first_mis: list[dict[str, int]] = []
    for y in range(h):
        row = y * w
        for x in range(w):
            idx = row + x
            rid = ref_ids[idx]
            gid = gpu_ids[idx]
            is_bound = False
            for dy in (-1, 0, 1):
                ny = y + dy
                if ny < 0 or ny >= h:
                    continue
                nrow = ny * w
                for dx in (-1, 0, 1):
                    if dx == 0 and dy == 0:
                        continue
                    nx = x + dx
                    if 0 <= nx < w and ref_ids[nrow + nx] != rid:
                        is_bound = True
                        break
                if is_bound:
                    break
            mis = rid != gid
            if mis:
                full_mis += 1
                if len(first_mis) < 8:
                    first_mis.append({"x": x, "y": y, "ref_id": int(rid), "gpu_id": int(gid)})
            if is_bound:
                boundary += 1
            else:
                interior += 1
                if mis:
                    interior_mis += 1
    rate = ((interior - interior_mis) / interior) if interior > 0 else 0.0
    return {
        "total_pixels": total,
        "full_mismatch_count": full_mis,
        "boundary_pixels": boundary,
        "interior_pixels": interior,
        "interior_mismatch_count": interior_mis,
        "interior_match_rate": rate,
        "first_mismatches": first_mis,
    }


def compute_contact_mask(mask_bytes: bytes, surface_ids: array.array, w: int, h: int) -> list[bool]:
    primary = [is_primary_mask(b) for b in mask_bytes]
    contact = [False] * (w * h)
    for y in range(h):
        for x in range(w):
            idx = y * w + x
            if not primary[idx]:
                continue
            sid = surface_ids[idx]
            if sid < 0:
                continue
            found = False
            for dy in range(-2, 3):
                ny = y + dy
                if ny < 0 or ny >= h:
                    continue
                nrow = ny * w
                for dx in range(-2, 3):
                    if dx == 0 and dy == 0:
                        continue
                    nx = x + dx
                    if 0 <= nx < w:
                        nidx = nrow + nx
                        if primary[nidx] and surface_ids[nidx] >= 0 and surface_ids[nidx] != sid:
                            found = True
                            break
                if found:
                    break
            contact[idx] = found
    return contact


def compute_dual_seed_uncertainty(
    gi_a: array.array,
    gi_b: array.array,
    mask_bytes: bytes,
    surface_ids: array.array,
    region_ids: dict[str, int],
) -> tuple[list[float], dict[str, Any]]:
    n = len(mask_bytes)
    avg = [0.0] * (n * 3)
    diff_sq = 0.0
    ref_sq = 0.0
    sum_ya = 0.0
    sum_yb = 0.0
    yr_vals: list[float] = []
    valid = 0
    reg_sums: dict[str, list[float]] = {k: [0.0, 0.0, 0.0] for k in region_ids}
    for i in range(n):
        r0, g0, b0 = float(gi_a[3 * i]), float(gi_a[3 * i + 1]), float(gi_a[3 * i + 2])
        r1, g1, b1 = float(gi_b[3 * i]), float(gi_b[3 * i + 1]), float(gi_b[3 * i + 2])
        rm, gm, bm = 0.5 * (r0 + r1), 0.5 * (g0 + g1), 0.5 * (b0 + b1)
        avg[3 * i], avg[3 * i + 1], avg[3 * i + 2] = rm, gm, bm
        if not is_primary_mask(mask_bytes[i]):
            continue
        valid += 1
        diff_sq += (r0 - r1) ** 2 + (g0 - g1) ** 2 + (b0 - b1) ** 2
        ref_sq += rm * rm + gm * gm + bm * bm
        ya = lum(r0, g0, b0)
        yb = lum(r1, g1, b1)
        yr_vals.append(0.5 * (ya + yb))
        sum_ya += ya
        sum_yb += yb
        sid = int(surface_ids[i])
        for rname, rid in region_ids.items():
            if rid >= 0 and sid == rid:
                reg_sums[rname][0] += ya
                reg_sums[rname][1] += yb
                reg_sums[rname][2] += 1.0

    yr_vals.sort()
    w_pt = percentile_sorted(yr_vals, 0.95)
    if w_pt == 0.0 and yr_vals and yr_vals[-1] > 0.0:
        w_pt = yr_vals[-1]

    u_val = (math.sqrt(diff_sq) / (2.0 * math.sqrt(ref_sq))) if ref_sq > 0.0 else None
    lum_diff = (2.0 * abs(sum_ya - sum_yb) / (sum_ya + sum_yb)) if (sum_ya + sum_yb) > 0.0 else None
    region_diffs: dict[str, float | None] = {}
    region_failed: list[str] = []
    for rname, (sa, sb, cnt) in reg_sums.items():
        if cnt < 8:
            region_diffs[rname] = None
            continue
        mean_r = 0.5 * (sa + sb) / cnt
        abs_diff = abs(sa - sb) / cnt
        if w_pt > 0.0 and mean_r < 0.001 * w_pt:
            # Dark region fallback: absolute luminance diff <= 0.1% of W.
            region_diffs[rname] = abs_diff / w_pt
            if abs_diff > 0.001 * w_pt:
                region_failed.append(rname)
        elif (sa + sb) > 0.0:
            rel = 2.0 * abs(sa - sb) / (sa + sb)
            region_diffs[rname] = rel
            if rel > 0.03:
                region_failed.append(rname)
        else:
            region_diffs[rname] = 0.0

    if ref_sq == 0.0:
        status = "black_reference"
    elif u_val is not None and lum_diff is not None and u_val <= 0.05 and lum_diff <= 0.01 and not region_failed:
        status = "converged"
    else:
        status = "inconclusive_reference"

    return avg, {
        "status": status,
        "valid_pixels": valid,
        "U": u_val,
        "full_lum_rel_diff": lum_diff,
        "region_lum_rel_diff": region_diffs,
        "region_failed": region_failed,
    }


def compute_mask_counts(mask_bytes: bytes, contact: list[bool], dark_count: int) -> dict[str, int]:
    total = len(mask_bytes)
    solid = 0
    emitter = 0
    valid = 0
    pure_metal = 0
    for b in mask_bytes:
        is_s = (b & MASK_SOLID_HIT) != 0
        is_e = (b & MASK_EMITTER) != 0
        is_v = (b & MASK_VALID_RECEIVER) != 0
        if is_s:
            solid += 1
        if is_e:
            emitter += 1
        if is_s and is_v and not is_e:
            valid += 1
        elif is_s and not is_e and not is_v:
            pure_metal += 1
    return {
        "total": total,
        "solid_hit": solid,
        "valid": valid,
        "emitter": emitter,
        "pure_metal_or_excluded": pure_metal,
        "background": total - solid,
        "contact": sum(1 for c in contact if c),
        "dark": dark_count,
    }


def compute_metrics(
    ref_rgb: list[float] | array.array,
    gpu_rgb: list[float] | array.array,
    mask_bytes: bytes,
    surface_ids: array.array,
    w: int,
    h: int,
    region_ids: dict[str, int],
    ws: array.array | None,
    ww: array.array | None,
    surfel_gi: array.array | None = None,
    expect_lit: bool = True,
    is_surfel_variant: bool = False,
) -> tuple[dict[str, Any], dict[str, int], list[str]]:
    invariants: list[str] = []
    n = w * h
    primary = [is_primary_mask(b) for b in mask_bytes]
    contact = compute_contact_mask(mask_bytes, surface_ids, w, h)

    yr_list: list[float] = []
    ref_sq = 0.0
    diff_sq = 0.0
    sum_yr = 0.0
    sum_yg = 0.0
    mae_sum = 0.0
    max_abs = 0.0
    contact_mae_sum = 0.0
    contact_n = 0
    valid_n = 0
    min_gpu_channel = float("inf")

    for i in range(n):
        if not primary[i]:
            continue
        valid_n += 1
        rr, rg, rb = float(ref_rgb[3 * i]), float(ref_rgb[3 * i + 1]), float(ref_rgb[3 * i + 2])
        gr, gg, gb = float(gpu_rgb[3 * i]), float(gpu_rgb[3 * i + 1]), float(gpu_rgb[3 * i + 2])
        min_gpu_channel = min(min_gpu_channel, gr, gg, gb)
        yr = lum(rr, rg, rb)
        yg = lum(gr, gg, gb)
        yr_list.append(yr)
        sum_yr += yr
        sum_yg += yg
        dr, dg, db = gr - rr, gg - rg, gb - rb
        diff_sq += dr * dr + dg * dg + db * db
        ref_sq += rr * rr + rg * rg + rb * rb
        abs_sum = abs(dr) + abs(dg) + abs(db)
        mae_sum += abs_sum
        max_abs = max(max_abs, abs(dr), abs(dg), abs(db))
        if contact[i]:
            contact_n += 1
            contact_mae_sum += abs_sum

    if valid_n == 0:
        invariants.append("Primary scoring mask M has zero valid pixels")
    if valid_n > 0 and min_gpu_channel < -1e-5:
        invariants.append(f"Negative GPU linear radiance below -1e-5: min={min_gpu_channel:.6g}")

    ref_mean_y = (sum_yr / valid_n) if valid_n > 0 else 0.0
    gpu_mean_y = (sum_yg / valid_n) if valid_n > 0 else 0.0
    if expect_lit and ref_mean_y > 1e-4 and gpu_mean_y <= 1e-6:
        invariants.append(f"Lit scene produced black GPU output (gpu_mean_Y={gpu_mean_y:.6g}, ref_mean_Y={ref_mean_y:.6g})")

    yr_sorted = sorted(yr_list)
    white_point = percentile_sorted(yr_sorted, 0.95)
    white_fallback_max = False
    if white_point == 0.0 and yr_sorted and yr_sorted[-1] > 0.0:
        white_point = yr_sorted[-1]
        white_fallback_max = True

    dark_excess_vals: list[float] = []
    local_errs: list[float] = []
    reg_gpu: dict[str, list[float]] = {k: [0.0, 0.0, 0.0, 0.0] for k in region_ids}
    reg_ref: dict[str, list[float]] = {k: [0.0, 0.0, 0.0, 0.0] for k in region_ids}

    for i in range(n):
        if not primary[i]:
            continue
        rr, rg, rb = float(ref_rgb[3 * i]), float(ref_rgb[3 * i + 1]), float(ref_rgb[3 * i + 2])
        gr, gg, gb = float(gpu_rgb[3 * i]), float(gpu_rgb[3 * i + 1]), float(gpu_rgb[3 * i + 2])
        yr = lum(rr, rg, rb)
        yg = lum(gr, gg, gb)
        if white_point > 0.0:
            if yr <= 0.05 * white_point:
                dark_excess_vals.append(max(yg - yr, 0.0) / white_point)
            local_errs.append(abs(yg - yr) / max(yr, 0.01 * white_point))
        sid = int(surface_ids[i])
        for rname, rid in region_ids.items():
            if rid >= 0 and sid == rid:
                reg_gpu[rname][0] += gr
                reg_gpu[rname][1] += gg
                reg_gpu[rname][2] += gb
                reg_gpu[rname][3] += 1.0
                reg_ref[rname][0] += rr
                reg_ref[rname][1] += rg
                reg_ref[rname][2] += rb
                reg_ref[rname][3] += 1.0

    dark_excess_vals.sort()
    local_errs.sort()

    nrmse = math.sqrt(diff_sq / ref_sq) if ref_sq > 0.0 else None
    bias = ((sum_yg - sum_yr) / sum_yr) if sum_yr > 0.0 else None
    rgb_mae = (mae_sum / (3.0 * valid_n)) if valid_n > 0 else None
    contact_mae = (contact_mae_sum / (3.0 * contact_n)) if contact_n > 0 else None

    regions_out: dict[str, Any] = {}
    for rname in region_ids:
        cnt = int(reg_gpu[rname][3])
        if cnt == 0:
            regions_out[rname] = None
            continue
        gmean = [reg_gpu[rname][c] / cnt for c in range(3)]
        rmean = [reg_ref[rname][c] / cnt for c in range(3)]
        regions_out[rname] = {
            "pixels": cnt,
            "gpu_rgb": gmean,
            "ref_rgb": rmean,
            "gpu_r_over_g": (gmean[0] / gmean[1]) if gmean[1] > 1e-8 else None,
            "gpu_g_over_r": (gmean[1] / gmean[0]) if gmean[0] > 1e-8 else None,
        }

    coverage: dict[str, Any] | None = None
    if ws is not None and ww is not None:
        ws_cov = 0
        ws_sum = 0.0
        ww_sum = 0.0
        uncovered = 0
        bad_w = 0
        exceed_sum = 0.0
        exceed_n = 0
        pure_surfel_ratios: list[float] = []
        pure_surfel_ws_vals: list[float] = []

        for i in range(n):
            if not primary[i]:
                continue
            s_v = float(ws[i])
            w_v = float(ww[i])
            if s_v < -0.002 or s_v > 1.002 or w_v < -0.002 or w_v > 1.002 or (s_v + w_v) > 1.002:
                bad_w += 1
            if s_v > 0.05:
                ws_cov += 1
            if s_v + w_v <= 0.05:
                uncovered += 1
            ws_sum += s_v
            ww_sum += w_v

            if surfel_gi is not None and s_v > 0.05:
                yg = lum(float(gpu_rgb[3 * i]), float(gpu_rgb[3 * i + 1]), float(gpu_rgb[3 * i + 2]))
                ys = lum(float(surfel_gi[3 * i]), float(surfel_gi[3 * i + 1]), float(surfel_gi[3 * i + 2]))
                if ys > yg:
                    exceed_sum += ys - yg
                exceed_n += 1
                if w_v <= 0.02 and 0.15 <= s_v <= 0.85 and yg > max(0.02 * white_point, 1e-4):
                    pure_surfel_ratios.append(ys / yg)
                    pure_surfel_ws_vals.append(s_v)

        if bad_w > 0:
            invariants.append(f"Weight bounds violated on {bad_w} pixels (ws/ww outside [-0.002,1.002] or sum>1.002)")
        if is_surfel_variant and expect_lit and ws_cov == 0:
            invariants.append("Surfel variant produced zero pixels with ws > 0.05")
        if exceed_n > 0 and (exceed_sum / exceed_n) > max(0.05 * white_point, 1e-4):
            invariants.append(
                f"surfel_gi exceeds total gi on weighted pixels (mean excess={exceed_sum / exceed_n:.6g}); "
                "possible double-weighted total GI"
            )
        if len(pure_surfel_ratios) >= 16:
            mean_ratio = sum(pure_surfel_ratios) / len(pure_surfel_ratios)
            mean_ws_ps = sum(pure_surfel_ws_vals) / len(pure_surfel_ws_vals)
            if abs(mean_ratio - 1.0) > 0.15 and abs(mean_ratio - mean_ws_ps) < 0.15:
                invariants.append(
                    f"surfel_gi appears double-multiplied by ws (mean surfel_gi/gi={mean_ratio:.3f} vs mean ws={mean_ws_ps:.3f})"
                )

        coverage = {
            "ws_gt_0_05_pixels": ws_cov,
            "ws_gt_0_05_ratio": (ws_cov / valid_n) if valid_n > 0 else 0.0,
            "mean_ws": (ws_sum / valid_n) if valid_n > 0 else 0.0,
            "mean_ww": (ww_sum / valid_n) if valid_n > 0 else 0.0,
            "uncovered_pixels": uncovered,
        }

    mask_counts = compute_mask_counts(mask_bytes, contact, len(dark_excess_vals))
    metrics = {
        "valid_pixels": valid_n,
        "white_point_W": white_point,
        "white_point_fallback_max": white_fallback_max,
        "ref_mean_Y": ref_mean_y,
        "gpu_mean_Y": gpu_mean_y,
        "max_abs_err": max_abs,
        "rgb_nrmse": nrmse,
        "luminance_bias": bias,
        "rgb_mae": rgb_mae,
        "rgb_mae_over_W": (rgb_mae / white_point) if (rgb_mae is not None and white_point > 0.0) else None,
        "contact_pixels": contact_n,
        "contact_mae": contact_mae,
        "contact_mae_over_W": (contact_mae / white_point) if (contact_mae is not None and white_point > 0.0) else None,
        "dark_pixels": len(dark_excess_vals),
        "dark_excess_mean": (sum(dark_excess_vals) / len(dark_excess_vals)) if dark_excess_vals else None,
        "dark_excess_p95": percentile_sorted(dark_excess_vals, 0.95) if dark_excess_vals else None,
        "local_lum_err_p50": percentile_sorted(local_errs, 0.50) if local_errs else None,
        "local_lum_err_p95": percentile_sorted(local_errs, 0.95) if local_errs else None,
        "local_lum_err_p99": percentile_sorted(local_errs, 0.99) if local_errs else None,
        "regions": regions_out,
        "coverage": coverage,
    }
    return metrics, mask_counts, invariants


def validate_variant_effective_config(variant: str, gen: dict[str, Any]) -> list[str]:
    errs: list[str] = []
    if gen.get("fallback_or_downgrade", False):
        errs.append("GPU capture reported fallback_or_downgrade=true")
    if not gen.get("use_surface_cache", False):
        errs.append("use_surface_cache is false")
    if int(gen.get("staggered_stride", 0)) != 1:
        errs.append(f"staggered_stride={gen.get('staggered_stride')} != 1")
    if abs(float(gen.get("multi_bounce_beta", 0.0))) > 1e-6:
        errs.append(f"multi_bounce_beta={gen.get('multi_bounce_beta')} != 0")

    contract = VARIANT_CONTRACTS.get(variant)
    if contract is None:
        return errs
    for k, expected in contract.items():
        actual = gen.get(k)
        if actual != expected:
            errs.append(f"variant '{variant}' config mismatch: {k}={actual!r}, expected {expected!r}")
    if contract.get("surfel_enabled"):
        if int(gen.get("active_surfels", 0)) <= 0:
            errs.append(f"Surfel variant '{variant}' has active_surfels={gen.get('active_surfels')} <= 0")
        if int(gen.get("surfel_overflow", 0)) != 0:
            errs.append(f"Surfel variant '{variant}' has surfel_overflow={gen.get('surfel_overflow')} != 0")
    return errs


def compute_temporal_stats(
    frame_arrays: list[tuple[int, array.array]],
    ref_rgb: list[float] | array.array,
    mask_bytes: bytes,
    white_point: float,
) -> dict[str, Any]:
    """Computes per-frame mean Y plus static jitter & trailing-mean NRMSE/Bias over frames 25..32."""
    n = len(mask_bytes)
    primary_idx = [i for i, b in enumerate(mask_bytes) if is_primary_mask(b)]
    series: list[dict[str, Any]] = []
    for fnum, arr in frame_arrays:
        if primary_idx:
            mean_y = sum(lum(float(arr[3 * i]), float(arr[3 * i + 1]), float(arr[3 * i + 2])) for i in primary_idx) / len(primary_idx)
        else:
            mean_y = 0.0
        series.append({"frame": fnum, "mean_Y": mean_y})

    trailing = [(f, a) for (f, a) in frame_arrays if 25 <= f <= 32]
    if len(trailing) < 2:
        return {
            "frames_present": [f for f, _ in frame_arrays],
            "trailing_frame_count": len(trailing),
            "static_jitter_over_W": None,
            "last8_mean_nrmse": None,
            "last8_mean_bias": None,
            "frame_series": series,
        }

    k = float(len(trailing))
    std_sum = 0.0
    diff_sq = 0.0
    ref_sq = 0.0
    sum_yg = 0.0
    sum_yr = 0.0
    for i in primary_idx:
        ys = []
        mr = mg = mb = 0.0
        for _, arr in trailing:
            r, g, b = float(arr[3 * i]), float(arr[3 * i + 1]), float(arr[3 * i + 2])
            ys.append(lum(r, g, b))
            mr += r
            mg += g
            mb += b
        mr /= k
        mg /= k
        mb /= k
        ym = sum(ys) / k
        var = sum((v - ym) ** 2 for v in ys) / k
        std_sum += math.sqrt(max(var, 0.0))

        rr, rg, rb = float(ref_rgb[3 * i]), float(ref_rgb[3 * i + 1]), float(ref_rgb[3 * i + 2])
        diff_sq += (mr - rr) ** 2 + (mg - rg) ** 2 + (mb - rb) ** 2
        ref_sq += rr * rr + rg * rg + rb * rb
        sum_yg += lum(mr, mg, mb)
        sum_yr += lum(rr, rg, rb)

    mean_std = (std_sum / len(primary_idx)) if primary_idx else 0.0
    return {
        "frames_present": [f for f, _ in frame_arrays],
        "trailing_frame_count": len(trailing),
        "static_jitter_over_W": (mean_std / white_point) if white_point > 0.0 else None,
        "last8_mean_nrmse": math.sqrt(diff_sq / ref_sq) if ref_sq > 0.0 else None,
        "last8_mean_bias": ((sum_yg - sum_yr) / sum_yr) if sum_yr > 0.0 else None,
        "frame_series": series,
    }


def compute_t90_metric(
    y0: float,
    y1: float,
    step_series: list[tuple[int, float]],
    white_point: float,
    y_ref_roi: float | None,
) -> dict[str, Any]:
    """C3 T90 step-response: first step index (1 = frame 17) starting 3 consecutive frames within 10% of |Y1-Y0|."""
    delta = abs(y1 - y0)
    effective = (white_point <= 0.0 and delta > 1e-6) or (white_point > 0.0 and delta >= 0.01 * white_point)
    tol = 0.1 * delta
    ordered = sorted(step_series, key=lambda kv: kv[0])
    t90_val: int | None = None
    if effective and len(ordered) >= 3:
        for idx in range(len(ordered) - 2):
            f0, v0 = ordered[idx]
            f1, v1 = ordered[idx + 1]
            f2, v2 = ordered[idx + 2]
            if f1 == f0 + 1 and f2 == f1 + 1:
                if abs(v0 - y1) <= tol and abs(v1 - y1) <= tol and abs(v2 - y1) <= tol:
                    t90_val = f0
                    break
    max_step = ordered[-1][0] if ordered else 0
    if not effective:
        status = "no_effective_response"
        display = "N/A (no effective response)"
    elif t90_val is not None and t90_val <= 32:
        status = "converged"
        display = str(t90_val)
    else:
        status = "not_converged"
        display = f">{max(32, max_step)}"
    steady_bias = ((y1 - y_ref_roi) / y_ref_roi) if (y_ref_roi is not None and y_ref_roi > 1e-8) else None
    return {
        "Y0": y0,
        "Y1": y1,
        "Y_ref_roi": y_ref_roi,
        "steady_bias_vs_ref": steady_bias,
        "response_amplitude": delta,
        "white_point_W": white_point,
        "t90_frames": t90_val if (t90_val is not None and t90_val <= 32) else None,
        "t90_display": display,
        "status": status,
        "step_series": [{"step": s, "mean_Y": v} for s, v in ordered],
    }


def baseline_match_key(row: dict[str, Any]) -> tuple[Any, ...]:
    ec = row.get("effective_config", {})
    return (
        row.get("case"),
        row.get("camera"),
        row.get("resolution"),
        row.get("input_id"),
        row.get("variant"),
        row.get("frame"),
        row.get("ref_digest"),
        row.get("integrator_model"),
        row.get("material_policy"),
        row.get("normal_policy"),
        ec.get("gpu_name"),
    )


def compare_against_baseline(
    rows: list[dict[str, Any]],
    t90_list: list[dict[str, Any]],
    baseline_path: pathlib.Path,
    require_baseline: bool,
) -> tuple[str, list[str], list[str], list[str]]:
    """Returns (quality_status, data_errors, regression_failures, baseline_compat_failures)."""
    if not baseline_path.is_file():
        if require_baseline:
            return (
                "baseline_missing_or_incompatible",
                [],
                [],
                [f"Required baseline file not found: {baseline_path}"],
            )
        return "unbaselined", [], [], []

    try:
        bdoc = json.loads(baseline_path.read_text(encoding="utf-8"))
    except Exception as exc:
        return "unbaselined", [f"Corrupted baseline JSON {baseline_path}: {exc}"], [], []
    if not isinstance(bdoc, dict) or bdoc.get("schema") != COMPARE_SCHEMA or not isinstance(bdoc.get("cases"), list):
        return "unbaselined", [f"Invalid baseline schema/structure in {baseline_path}"], [], []

    b_rev = bdoc.get("revision", "unknown")
    b_map: dict[tuple[Any, ...], dict[str, Any]] = {}
    for br in bdoc["cases"]:
        b_map[baseline_match_key(br)] = br

    reg_fails: list[str] = []
    compat_fails: list[str] = []
    matched_any = False

    for r in rows:
        key = baseline_match_key(r)
        br = b_map.get(key)
        if br is None:
            r["baseline_delta"] = {"matched": False, "baseline_revision": b_rev, "reason": "no_matching_baseline_row"}
            compat_fails.append(f"{r['case']}/{r['camera']}/{r['variant']}: no compatible baseline row")
            continue
        matched_any = True
        cm = r["metrics"]
        bm = br.get("metrics", {})
        ct = r.get("temporal") or {}
        bt = br.get("temporal") or {}
        breaches: list[str] = []

        def check_gt(label: str, cur: float | None, base: float | None, abs_floor: float, rel_frac: float) -> None:
            if cur is None or base is None:
                return
            limit = base + max(abs_floor, rel_frac * base)
            if cur > limit + 1e-12:
                breaches.append(f"{label} {cur:.6f} > limit {limit:.6f} (base={base:.6f})")

        check_gt("rgb_nrmse", cm.get("rgb_nrmse"), bm.get("rgb_nrmse"), 0.01, 0.05)
        cb, bb = cm.get("luminance_bias"), bm.get("luminance_bias")
        if cb is not None and bb is not None and abs(cb) > abs(bb) + 0.02 + 1e-12:
            breaches.append(f"|luminance_bias| {abs(cb):.6f} > limit {abs(bb) + 0.02:.6f} (base={bb:.6f})")
        check_gt("contact_mae_over_W", cm.get("contact_mae_over_W"), bm.get("contact_mae_over_W"), 0.005, 0.10)
        check_gt("dark_excess_mean", cm.get("dark_excess_mean"), bm.get("dark_excess_mean"), 0.005, 0.10)
        check_gt("static_jitter_over_W", ct.get("static_jitter_over_W"), bt.get("static_jitter_over_W"), 0.002, 0.10)

        r["baseline_delta"] = {
            "matched": True,
            "baseline_revision": b_rev,
            "delta_nrmse": (cm["rgb_nrmse"] - bm["rgb_nrmse"])
            if (cm.get("rgb_nrmse") is not None and bm.get("rgb_nrmse") is not None)
            else None,
            "delta_bias": (cb - bb) if (cb is not None and bb is not None) else None,
            "delta_contact_mae_over_W": (cm["contact_mae_over_W"] - bm["contact_mae_over_W"])
            if (cm.get("contact_mae_over_W") is not None and bm.get("contact_mae_over_W") is not None)
            else None,
            "delta_dark_excess": (cm["dark_excess_mean"] - bm["dark_excess_mean"])
            if (cm.get("dark_excess_mean") is not None and bm.get("dark_excess_mean") is not None)
            else None,
            "breaches": breaches,
        }
        if breaches:
            r["status"] = "quality_fail"
            r["reason"] = "; ".join(breaches)
            for bmsg in breaches:
                reg_fails.append(f"{r['case']}/{r['camera']}/{r['variant']}: {bmsg}")
        elif r["status"] == "unbaselined":
            r["status"] = "pass"

    # Match optional T90 baselines.
    bt90_map = {(t.get("case"), t.get("camera"), t.get("variant")): t for t in bdoc.get("t90_experiments", [])}
    for t in t90_list:
        bt = bt90_map.get((t.get("case"), t.get("camera"), t.get("variant")))
        if bt is None:
            continue
        b_f = bt.get("t90_frames")
        c_f = t.get("t90_frames")
        if b_f is not None:
            if c_f is None:
                reg_fails.append(f"T90 {t.get('case')}: regressed from {b_f} frames to non-convergent ({t.get('t90_display')})")
            elif c_f > b_f + 2:
                reg_fails.append(f"T90 {t.get('case')}: {c_f} frames > limit {b_f + 2} (base={b_f})")

    if reg_fails:
        return "fail", [], reg_fails, compat_fails if require_baseline else []
    if compat_fails and require_baseline:
        return "baseline_missing_or_incompatible", [], [], compat_fails
    if matched_any and not compat_fails:
        return "pass", [], [], []
    return "unbaselined", [], [], []


def fmt_opt(val: float | None, pct: bool = False, digits: int = 4) -> str:
    if val is None:
        return "N/A"
    if pct:
        return f"{val * 100.0:.2f}%"
    return f"{val:.{digits}f}"


def evaluate_root(
    input_root: pathlib.Path,
    out_dir: pathlib.Path,
    profile: str = "partial",
    run_id: str | None = None,
    revision: str | None = None,
    baseline_path: pathlib.Path | None = None,
    require_baseline: bool = False,
    external_failures: list[str] | None = None,
    quiet: bool = False,
) -> tuple[dict[str, Any], int]:
    data_errors: list[str] = list(external_failures or [])
    invariant_failures: list[str] = []
    uncertainty_failures: list[str] = []
    baseline_compat_failures: list[str] = []
    rows: list[dict[str, Any]] = []
    controls: list[dict[str, Any]] = []
    t90_experiments: list[dict[str, Any]] = []

    out_dir.mkdir(parents=True, exist_ok=True)
    if not input_root.is_dir():
        data_errors.append(f"Input root not found: {input_root}")
        cam_dirs: list[pathlib.Path] = []
    else:
        cam_dirs = sorted(
            {
                p.parent
                for p in input_root.glob("*/*/ref")
                if p.is_dir() and not p.parent.parent.name.startswith("_")
            }
        )
        if not cam_dirs:
            data_errors.append(f"No <case>/<camera>/ref directories found under {input_root}")

    # Cached steady-state GPU & ref info for cross-case controls (2x scaling, T90).
    steady_cache: dict[tuple[str, str, str], dict[str, Any]] = {}
    deferred_light_steps: list[dict[str, Any]] = []
    deferred_scale2: list[dict[str, Any]] = []
    detected_revision = revision or "unknown"

    for cam_dir in cam_dirs:
        case_name = cam_dir.parent.name
        camera_name = cam_dir.name
        ref_seed_dirs = sorted([d for d in (cam_dir / "ref").iterdir() if d.is_dir()])
        if not ref_seed_dirs:
            data_errors.append(f"{case_name}/{camera_name}: no seed folders under ref/")
            continue

        refs: list[tuple[pathlib.Path, dict[str, Any], array.array, array.array, bytes, str]] = []
        for sdir in ref_seed_dirs:
            m, errs = load_manifest(sdir)
            if errs:
                data_errors.extend(errs)
                continue
            if m.get("generation", {}).get("kind") != "ref":
                data_errors.append(f"{sdir}: manifest generation.kind != 'ref'")
                continue
            if detected_revision == "unknown" and m.get("generation", {}).get("git_sha"):
                detected_revision = str(m["generation"]["git_sha"])
            gi_arr, e1 = read_checked_array(sdir, m, "gi.f32.bin", "f32", 3, SEMANTIC_DIFFUSE)
            sid_arr, e2 = read_checked_array(sdir, m, "surface_id.i32.bin", "i32", 1, "surface_id")
            msk_bytes, e3 = read_checked_array(sdir, m, "mask.u8.bin", "u8", 1, "pixel_mask")
            if e1 or e2 or e3:
                data_errors.extend(e1 + e2 + e3)
                continue
            assert isinstance(gi_arr, array.array) and isinstance(sid_arr, array.array) and isinstance(msk_bytes, bytes)
            gi_digest = next((f.get("fnv1a64", "") for f in m.get("files", []) if f.get("name") == "gi.f32.bin"), "")
            refs.append((sdir, m, gi_arr, sid_arr, msk_bytes, gi_digest))

        if not refs:
            continue

        ref0_dir, ref0_m, ref0_gi, ref0_sid, ref0_mask, ref0_digest = refs[0]
        ref_input = ref0_m.get("input", {})
        ref_input_id = ref0_m["input_id"]
        w = int(ref_input["width"])
        h = int(ref_input["height"])
        light_scale = float(ref_input.get("light_scale", 1.0))
        region_ids: dict[str, int] = ref_input.get("region_ids", {})

        if len(refs) >= 2:
            ref1_dir, ref1_m, ref1_gi, ref1_sid, ref1_mask, ref1_digest = refs[1]
            if ref1_m["input_id"] != ref_input_id:
                data_errors.append(f"{case_name}/{camera_name}: dual-seed input_id mismatch")
                continue
            if ref1_m["generation"].get("spp") != ref0_m["generation"].get("spp"):
                data_errors.append(f"{case_name}/{camera_name}: dual-seed spp mismatch")
                continue
            if ref1_mask != ref0_mask or ref1_sid != ref0_sid:
                data_errors.append(f"{case_name}/{camera_name}: dual-seed geometry/mask mismatch")
                continue
            ref_rgb, unc = compute_dual_seed_uncertainty(ref0_gi, ref1_gi, ref0_mask, ref0_sid, region_ids)
            ref_seeds = [ref0_m["generation"].get("seed"), ref1_m["generation"].get("seed")]
            ref_digest = f"{ref0_digest}+{ref1_digest}"
            ref_dirs_rel = [rel_posix(ref0_dir, out_dir), rel_posix(ref1_dir, out_dir)]
            if profile != "smoke" and light_scale > 0.0 and unc["status"] == "inconclusive_reference":
                uncertainty_failures.append(
                    f"{case_name}/{camera_name}: reference uncertainty U={fmt_opt(unc['U'], True)}, "
                    f"lum_diff={fmt_opt(unc['full_lum_rel_diff'], True)}, failed_regions={unc.get('region_failed', [])}"
                )
        else:
            ref_rgb = ref0_gi
            unc = {"status": "smoke_only" if profile == "smoke" else "single_seed", "U": None, "full_lum_rel_diff": None, "region_lum_rel_diff": {}}
            ref_seeds = [ref0_m["generation"].get("seed")]
            ref_digest = ref0_digest
            ref_dirs_rel = [rel_posix(ref0_dir, out_dir)]
            if profile == "full" and light_scale > 0.0 and not case_name.endswith(("_light2", "_const_field", "_light_step")):
                uncertainty_failures.append(f"{case_name}/{camera_name}: full profile requires 2 independent reference seeds")

        align_info: dict[str, Any] | None = None
        align_dir = cam_dir / "alignment"
        if align_dir.is_dir():
            am, aerrs = load_manifest(align_dir)
            if aerrs:
                data_errors.extend(aerrs)
            elif am.get("input_id") != ref_input_id:
                data_errors.append(f"{align_dir}: input_id mismatch vs ref")
            else:
                gpu_ids, gerrs = read_checked_array(align_dir, am, "surface_id.i32.bin", "i32", 1, "surface_id")
                if gerrs:
                    data_errors.extend(gerrs)
                else:
                    assert isinstance(gpu_ids, array.array)
                    align_info = compute_alignment(ref0_sid, gpu_ids, w, h)
                    if align_info["interior_match_rate"] < 0.995:
                        invariant_failures.append(
                            f"{case_name}/{camera_name}: alignment interior match "
                            f"{align_info['interior_match_rate'] * 100.0:.2f}% < 99.5%"
                        )

        gpu_root = cam_dir / "gpu"
        if not gpu_root.is_dir():
            data_errors.append(f"{case_name}/{camera_name}: missing gpu/ captures (CPU ref alone cannot pass)")
            continue

        variant_dirs = [d for d in gpu_root.iterdir() if d.is_dir()]
        if not variant_dirs:
            data_errors.append(f"{case_name}/{camera_name}: no variant directories under gpu/")
            continue
        variant_dirs.sort(key=lambda d: (VARIANT_ORDER.index(d.name) if d.name in VARIANT_ORDER else 999, d.name))

        prev_by_cam: dict[str, Any] | None = None
        for vdir in variant_dirs:
            frame_dirs = sorted([d for d in vdir.iterdir() if d.is_dir() and d.name.startswith("f")])
            if not frame_dirs:
                data_errors.append(f"{vdir}: no fNNNN frame directories found")
                continue

            loaded_frames: list[tuple[int, pathlib.Path, dict[str, Any], array.array]] = []
            frame_failed = False
            for fdir in frame_dirs:
                gm, gerrs = load_manifest(fdir)
                if gerrs:
                    data_errors.extend(gerrs)
                    frame_failed = True
                    continue
                if gm.get("input_id") != ref_input_id:
                    data_errors.append(f"{fdir}: input_id '{gm.get('input_id')}' != ref '{ref_input_id}'")
                    frame_failed = True
                    continue
                if gm.get("generation", {}).get("primary_semantic") != SEMANTIC_DIFFUSE:
                    data_errors.append(
                        f"{fdir}: primary_semantic '{gm.get('generation', {}).get('primary_semantic')}' != '{SEMANTIC_DIFFUSE}'"
                    )
                    frame_failed = True
                    continue
                gpu_gi, e_gi = read_checked_array(fdir, gm, "gi.f32.bin", "f32", 3, SEMANTIC_DIFFUSE)
                if e_gi:
                    data_errors.extend(e_gi)
                    frame_failed = True
                    continue
                assert isinstance(gpu_gi, array.array)
                fnum = int(gm.get("generation", {}).get("frame", 0))
                loaded_frames.append((fnum, fdir, gm, gpu_gi))

            if frame_failed or not loaded_frames:
                continue
            loaded_frames.sort(key=lambda x: x[0])

            final_fnum, final_dir, final_m, final_gi = loaded_frames[-1]
            gen = final_m.get("generation", {})
            if detected_revision == "unknown" and gen.get("git_sha"):
                detected_revision = str(gen["git_sha"])

            # Check light-step T90 sequence separately from static scoring.
            if gen.get("light_sequence") == "light-step":
                deferred_light_steps.append(
                    {
                        "case": case_name,
                        "camera": camera_name,
                        "variant": vdir.name,
                        "frames": [(f, arr) for f, _, _, arr in loaded_frames],
                        "mask": ref0_mask,
                        "surface_ids": ref0_sid,
                        "region_ids": region_ids,
                        "ref_rgb": ref_rgb,
                        "gpu_dir": rel_posix(final_dir, out_dir),
                    }
                )
                continue

            # Check constant-field control separately.
            const_override = gen.get("constant_field_override")
            if const_override is not None:
                l0 = float(const_override)
                inv_c = validate_variant_effective_config(vdir.name, gen)
                bw_id = region_ids.get("back_wall", -1)
                vals = []
                for i in range(w * h):
                    if not is_primary_mask(ref0_mask[i]):
                        continue
                    if bw_id >= 0 and int(ref0_sid[i]) != bw_id:
                        continue
                    vals.append(lum(float(final_gi[3 * i]), float(final_gi[3 * i + 1]), float(final_gi[3 * i + 2])))
                mean_bw = (sum(vals) / len(vals)) if vals else 0.0
                expected = 0.73 * l0
                rel_err = abs(mean_bw - expected) / max(expected, 1e-6)
                if rel_err > 0.05:
                    inv_c.append(f"constant_field {l0}: back_wall Y={mean_bw:.5f} vs expected 0.73*L0={expected:.5f} (rel={rel_err:.3f})")
                for e in inv_c:
                    invariant_failures.append(f"{case_name}/{camera_name}/{vdir.name}: {e}")
                controls.append(
                    {
                        "kind": "constant_field",
                        "case": case_name,
                        "camera": camera_name,
                        "variant": vdir.name,
                        "L0": l0,
                        "expected_white_Y": expected,
                        "observed_white_Y": mean_bw,
                        "rel_err": rel_err,
                        "status": "fail" if inv_c else "pass",
                        "artifacts": {"gpu_dir": rel_posix(final_dir, out_dir)},
                    }
                )
                continue

            # Read optional diagnostics on final frame.
            ws_arr: array.array | None = None
            ww_arr: array.array | None = None
            surfel_gi_arr: array.array | None = None
            file_names = {f.get("name") for f in final_m.get("files", [])}
            if "ws.f32.bin" in file_names and "ww.f32.bin" in file_names:
                ws_res, e_ws = read_checked_array(final_dir, final_m, "ws.f32.bin", "f32", 1, "surfel_weight")
                ww_res, e_ww = read_checked_array(final_dir, final_m, "ww.f32.bin", "f32", 1, "world_probe_weight")
                if e_ws or e_ww:
                    data_errors.extend(e_ws + e_ww)
                    continue
                assert isinstance(ws_res, array.array) and isinstance(ww_res, array.array)
                ws_arr, ww_arr = ws_res, ww_res
            if "surfel_gi.f32.bin" in file_names:
                sg_res, e_sg = read_checked_array(final_dir, final_m, "surfel_gi.f32.bin", "f32", 3, SEMANTIC_SURFEL_WEIGHTED)
                if e_sg:
                    data_errors.extend(e_sg)
                    continue
                assert isinstance(sg_res, array.array)
                surfel_gi_arr = sg_res

            # Zero-light black control.
            if light_scale == 0.0:
                metrics_z, _, inv_z = compute_metrics(
                    ref_rgb, final_gi, ref0_mask, ref0_sid, w, h, region_ids, ws_arr, ww_arr, surfel_gi_arr,
                    expect_lit=False, is_surfel_variant=vdir.name.startswith("S-"),
                )
                if metrics_z["max_abs_err"] > 1e-5:
                    inv_z.append(f"Zero-light black control max_abs_err={metrics_z['max_abs_err']:.6g} > 1e-5")
                for e in inv_z:
                    invariant_failures.append(f"{case_name}/{camera_name}/{vdir.name}: {e}")
                controls.append(
                    {
                        "kind": "zero_light",
                        "case": case_name,
                        "camera": camera_name,
                        "variant": vdir.name,
                        "max_abs_err": metrics_z["max_abs_err"],
                        "ref_mean_Y": metrics_z["ref_mean_Y"],
                        "gpu_mean_Y": metrics_z["gpu_mean_Y"],
                        "status": "fail" if inv_z else "pass",
                        "artifacts": {"gpu_dir": rel_posix(final_dir, out_dir)},
                    }
                )
                continue

            is_surfel = vdir.name.startswith("S-")
            cfg_errs = validate_variant_effective_config(vdir.name, gen)
            metrics, mask_counts, inv_errs = compute_metrics(
                ref_rgb, final_gi, ref0_mask, ref0_sid, w, h, region_ids, ws_arr, ww_arr, surfel_gi_arr,
                expect_lit=True, is_surfel_variant=is_surfel,
            )
            inv_errs = cfg_errs + inv_errs

            # Required ROI checks on canonical Cornell cases (C-07).
            if case_name in ("cornell", "cornell_partition") and camera_name == "front":
                if metrics["contact_pixels"] == 0:
                    inv_errs.append(f"Required contact band C is empty on {case_name}/front")
                for req_reg in ("red_wall", "floor", "back_wall"):
                    if metrics["regions"].get(req_reg) is None:
                        inv_errs.append(f"Required ROI '{req_reg}' is empty on {case_name}/front")

            for e in inv_errs:
                invariant_failures.append(f"{case_name}/{camera_name}/{vdir.name}/{final_dir.name}: {e}")

            temporal = compute_temporal_stats(
                [(f, arr) for f, _, _, arr in loaded_frames], ref_rgb, ref0_mask, metrics["white_point_W"]
            )

            delta_prev: dict[str, Any] | None = None
            if prev_by_cam is not None:
                pm = prev_by_cam["metrics"]
                def sub(a: float | None, b: float | None) -> float | None:
                    return (a - b) if (a is not None and b is not None) else None
                delta_prev = {
                    "from_variant": prev_by_cam["variant"],
                    "delta_nrmse": sub(metrics["rgb_nrmse"], pm["rgb_nrmse"]),
                    "delta_bias": sub(metrics["luminance_bias"], pm["luminance_bias"]),
                    "delta_contact_mae_over_W": sub(metrics["contact_mae_over_W"], pm["contact_mae_over_W"]),
                    "delta_dark_excess": sub(metrics["dark_excess_mean"], pm["dark_excess_mean"]),
                }

            row: dict[str, Any] = {
                "input_id": ref_input_id,
                "case": case_name,
                "camera": camera_name,
                "resolution": f"{w}x{h}",
                "width": w,
                "height": h,
                "variant": vdir.name,
                "frame": final_fnum,
                "light_scale": light_scale,
                "ref_seeds": ref_seeds,
                "ref_spp": ref0_m["generation"].get("spp"),
                "ref_backend": ref0_m["generation"].get("backend"),
                "ref_digest": ref_digest,
                "integrator_model": ref_input.get("integrator_model"),
                "material_policy": ref_input.get("material_policy"),
                "normal_policy": ref_input.get("normal_policy"),
                "effective_config": gen,
                "mask_counts": mask_counts,
                "alignment": align_info,
                "uncertainty": unc,
                "metrics": metrics,
                "temporal": temporal,
                "delta_from_prev": delta_prev,
                "baseline_delta": None,
                "status": "invariant_fail" if inv_errs else "unbaselined",
                "reason": "; ".join(inv_errs) if inv_errs else "",
                "artifacts": {
                    "ref_dirs": ref_dirs_rel,
                    "gpu_dir": rel_posix(final_dir, out_dir),
                    "alignment_dir": rel_posix(align_dir, out_dir) if align_dir.is_dir() else None,
                },
            }

            if light_scale == 2.0 and case_name.endswith("_light2"):
                deferred_scale2.append(row)
                continue

            rows.append(row)
            prev_by_cam = row
            if light_scale == 1.0:
                steady_cache[(case_name, camera_name, vdir.name)] = {
                    "row": row,
                    "frames": [(f, arr) for f, _, _, arr in loaded_frames],
                    "ref_rgb": ref_rgb,
                    "mask": ref0_mask,
                    "surface_ids": ref0_sid,
                    "region_ids": region_ids,
                }

    # Evaluate deferred 2x light-scale proportionality controls.
    for row2 in deferred_scale2:
        base_case = row2["case"][: -len("_light2")]
        st = steady_cache.get((base_case, row2["camera"], row2["variant"]))
        ctrl: dict[str, Any] = {
            "kind": "light_scale_2x",
            "case": row2["case"],
            "camera": row2["camera"],
            "variant": row2["variant"],
            "gpu_2x_Y": row2["metrics"]["gpu_mean_Y"],
            "ref_2x_Y": row2["metrics"]["ref_mean_Y"],
            "status": "pass",
            "artifacts": row2["artifacts"],
        }
        if st is not None:
            r1 = st["row"]
            y1_g = r1["metrics"]["gpu_mean_Y"]
            y1_r = r1["metrics"]["ref_mean_Y"]
            gpu_ratio = (row2["metrics"]["gpu_mean_Y"] / y1_g) if y1_g > 1e-8 else None
            ref_ratio = (row2["metrics"]["ref_mean_Y"] / y1_r) if y1_r > 1e-8 else None
            ctrl["gpu_ratio_2x_over_1x"] = gpu_ratio
            ctrl["ref_ratio_2x_over_1x"] = ref_ratio
            if gpu_ratio is None or abs(gpu_ratio - 2.0) > 0.15:
                ctrl["status"] = "fail"
                invariant_failures.append(f"{row2['case']}: 2x GPU scaling ratio={gpu_ratio} outside [1.85, 2.15]")
        controls.append(ctrl)

    # Evaluate deferred T90 light-step experiments.
    for ls in deferred_light_steps:
        base_case = ls["case"][: -len("_light_step")] if ls["case"].endswith("_light_step") else ls["case"]
        st = steady_cache.get((base_case, ls["camera"], ls["variant"]))
        roi_id = ls["region_ids"].get("back_wall", -1)
        msk = ls["mask"]
        sids = ls["surface_ids"]
        roi_idx = [
            i for i, b in enumerate(msk)
            if is_primary_mask(b) and (roi_id < 0 or int(sids[i]) == roi_id)
        ]
        if not roi_idx:
            invariant_failures.append(f"{ls['case']}: empty T90 back_wall ROI")
            continue

        def roi_mean(arr: list[float] | array.array) -> float:
            return sum(lum(float(arr[3 * i]), float(arr[3 * i + 1]), float(arr[3 * i + 2])) for i in roi_idx) / len(roi_idx)

        frame_map = {f: arr for f, arr in ls["frames"]}
        if 16 not in frame_map:
            data_errors.append(f"{ls['case']}: missing warmup frame f0016 for T90 Y0")
            continue
        y0 = roi_mean(frame_map[16])
        step_series = [(f - 16, roi_mean(arr)) for f, arr in ls["frames"] if f >= 17]

        if st is not None:
            st_trailing = [arr for f, arr in st["frames"] if 25 <= f <= 32]
            if not st_trailing:
                st_trailing = [st["frames"][-1][1]]
            y1 = sum(roi_mean(a) for a in st_trailing) / len(st_trailing)
            w_pt = st["row"]["metrics"]["white_point_W"]
            y_ref_roi = roi_mean(st["ref_rgb"])
        else:
            # Fallback to final captured step frame if steady-state case was omitted in partial/unit run.
            y1 = step_series[-1][1] if step_series else y0
            y_ref_roi = roi_mean(ls["ref_rgb"])
            w_pt = max(y1, y_ref_roi, 1e-6)

        t90_res = compute_t90_metric(y0, y1, step_series, w_pt, y_ref_roi)
        t90_res.update(
            {
                "case": ls["case"],
                "base_case": base_case,
                "camera": ls["camera"],
                "variant": ls["variant"],
                "roi_pixels": len(roi_idx),
                "artifacts": {"gpu_dir": ls["gpu_dir"]},
            }
        )
        t90_experiments.append(t90_res)

    if not rows and not controls and not data_errors:
        data_errors.append("No valid GPU comparison rows produced")

    # Baseline comparison (if supplied or required).
    quality_status = "unbaselined"
    regression_failures: list[str] = []
    if baseline_path is not None:
        quality_status, b_data, regression_failures, baseline_compat_failures = compare_against_baseline(
            rows, t90_experiments, baseline_path, require_baseline
        )
        data_errors.extend(b_data)
    elif require_baseline:
        quality_status = "baseline_missing_or_incompatible"
        baseline_compat_failures.append("--require-baseline specified without --baseline <path>")

    # Exit-code priority strictly 2 -> 1 -> 3 -> 0 (Spec 0371 R1 / C5).
    if data_errors:
        exit_code = 2
    elif invariant_failures or regression_failures:
        exit_code = 1
    elif uncertainty_failures or baseline_compat_failures:
        exit_code = 3
    else:
        exit_code = 0

    if profile == "smoke":
        ref_status = "smoke_only"
    elif uncertainty_failures:
        ref_status = "inconclusive_reference"
    else:
        ref_status = "ok"

    summary = {
        "schema": COMPARE_SCHEMA,
        "run_id": run_id or datetime.datetime.now(datetime.timezone.utc).strftime("%Y%m%dT%H%M%SZ"),
        "revision": detected_revision,
        "profile": profile,
        "tool_status": "fail" if (data_errors or invariant_failures) else "pass",
        "reference_status": ref_status,
        "quality_status": quality_status,
        "exit_code": exit_code,
        "cases": rows,
        "controls": controls,
        "t90_experiments": t90_experiments,
        "failures": {
            "data_errors": data_errors,
            "invariant_failures": invariant_failures,
            "regression_failures": regression_failures,
            "uncertainty_failures": uncertainty_failures,
            "baseline_failures": baseline_compat_failures,
        },
    }

    (out_dir / "summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")

    md = [
        f"# GI Algorithm Reference Comparison Summary ({profile})",
        f"- Run: `{summary['run_id']}` | Rev: `{summary['revision']}` | Profile: `{profile}` | "
        f"Tool: `{summary['tool_status']}` | Reference: `{ref_status}` | Quality: `{quality_status}` | Exit: `{exit_code}`",
        "",
        "| Case / Camera | Res | Variant | Frame | Valid px | Ref Y | GPU Y | NRMSE | Bias | Contact MAE/W | Dark Exc | Jitter/W | ws>0.05 | U (2-seed) |",
        "|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|",
    ]
    for r in rows:
        m = r["metrics"]
        cov = m["coverage"]
        temp = r.get("temporal") or {}
        ws_str = fmt_opt(cov["ws_gt_0_05_ratio"], pct=True) if cov else "N/A"
        md.append(
            f"| `{r['case']}/{r['camera']}` | `{r['resolution']}` | `{r['variant']}` | {r['frame']} | "
            f"{m['valid_pixels']} | {m['ref_mean_Y']:.5f} | {m['gpu_mean_Y']:.5f} | "
            f"{fmt_opt(m['rgb_nrmse'], pct=True)} | {fmt_opt(m['luminance_bias'], pct=True)} | "
            f"{fmt_opt(m['contact_mae_over_W'], pct=True)} | {fmt_opt(m['dark_excess_mean'], pct=True)} | "
            f"{fmt_opt(temp.get('static_jitter_over_W'), pct=True)} | {ws_str} | {fmt_opt(r['uncertainty']['U'], pct=True)} |"
        )
    if t90_experiments:
        md.extend(["", "## T90 Step Response", "| Case | Variant | Y0 | Y1 | T90 | Steady Bias vs Ref | Status |", "|---|---|---:|---:|---:|---:|---|"])
        for t in t90_experiments:
            md.append(
                f"| `{t['case']}` | `{t['variant']}` | {t['Y0']:.5f} | {t['Y1']:.5f} | `{t['t90_display']}` | "
                f"{fmt_opt(t['steady_bias_vs_ref'], pct=True)} | `{t['status']}` |"
            )
    if controls:
        md.extend(["", "## Control Experiments", "| Kind | Case | Variant | Status | Detail |", "|---|---|---|---|---|"])
        for c in controls:
            detail = ""
            if c["kind"] == "zero_light":
                detail = f"max_abs_err={c['max_abs_err']:.6g}"
            elif c["kind"] == "constant_field":
                detail = f"L0={c['L0']} obs={c['observed_white_Y']:.5f} exp={c['expected_white_Y']:.5f}"
            elif c["kind"] == "light_scale_2x":
                detail = f"gpu_ratio={fmt_opt(c.get('gpu_ratio_2x_over_1x'), digits=3)}"
            md.append(f"| `{c['kind']}` | `{c['case']}` | `{c['variant']}` | `{c['status']}` | {detail} |")

    all_fail_groups = [
        ("DataError", data_errors),
        ("InvariantFail", invariant_failures),
        ("RegressionFail", regression_failures),
        ("Uncertainty", uncertainty_failures),
        ("Baseline", baseline_compat_failures),
    ]
    if any(items for _, items in all_fail_groups):
        md.append("")
        md.append("## Failures / Warnings")
        for tag, items in all_fail_groups:
            for item in items:
                md.append(f"- **[{tag}]** {item}")
    md_text = "\n".join(md) + "\n"
    (out_dir / "summary.md").write_text(md_text, encoding="utf-8")
    if not quiet:
        print(md_text)
    return summary, exit_code


def main() -> int:
    parser = argparse.ArgumentParser(description="Validate and compare atlantis.gi_capture/1 outputs (atlantis.gi_compare/1)")
    parser.add_argument("--input", required=True, help="Run root directory containing <case>/<camera>/ref and gpu")
    parser.add_argument("--out", required=True, help="Output directory for summary.json and summary.md")
    parser.add_argument("--profile", choices=["partial", "smoke", "full"], default="partial", help="Evaluation profile")
    parser.add_argument("--run-id", default=None, help="Optional run identifier")
    parser.add_argument("--revision", default=None, help="Optional git SHA override")
    parser.add_argument("--baseline", default=None, help="Optional approved summary.json baseline path")
    parser.add_argument("--require-baseline", action="store_true", help="Exit 3 if baseline missing or incompatible")
    args = parser.parse_args()
    _, rc = evaluate_root(
        pathlib.Path(args.input),
        pathlib.Path(args.out),
        profile=args.profile,
        run_id=args.run_id,
        revision=args.revision,
        baseline_path=pathlib.Path(args.baseline) if args.baseline else None,
        require_baseline=args.require_baseline,
    )
    return rc


if __name__ == "__main__":
    raise SystemExit(main())
