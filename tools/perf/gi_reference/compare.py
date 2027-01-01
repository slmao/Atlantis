#!/usr/bin/env python3
"""Spec 0369 / ADR 0401: Stdlib Python validator & linear HDR comparator for atlantis.gi_capture/1."""
from __future__ import annotations

import argparse
import array
import json
import math
import pathlib
import sys
from typing import Any

CAPTURE_SCHEMA = "atlantis.gi_capture/1"
SEMANTIC_DIFFUSE = "diffuse_indirect_outgoing"
SEMANTIC_SURFEL_WEIGHTED = "surfel_weighted_contribution"
VARIANT_ORDER = ["W-DDA", "W-ROMA", "S-ROMA", "S-ADAPT", "S-DDA"]

MASK_SOLID_HIT = 1 << 0
MASK_EMITTER = 1 << 1
MASK_VALID_RECEIVER = 1 << 2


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


def load_manifest(dir_path: pathlib.Path) -> tuple[dict[str, Any], list[str]]:
    errors: list[str] = []
    mpath = dir_path / "manifest.json"
    if not mpath.is_file():
        return {}, [f"Missing manifest.json in {dir_path}"]
    try:
        m = json.loads(mpath.read_text(encoding="utf-8"))
    except Exception as exc:
        return {}, [f"Invalid JSON in {mpath}: {exc}"]
    if m.get("schema") != CAPTURE_SCHEMA:
        errors.append(f"Unsupported schema '{m.get('schema')}' in {mpath}")
    if not m.get("input_id"):
        errors.append(f"Missing input_id in {mpath}")
    return m, errors


def read_checked_array(
    dir_path: pathlib.Path, manifest: dict[str, Any], filename: str, expected_dtype: str, expected_channels: int,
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
    gi_a: array.array, gi_b: array.array, mask_bytes: bytes, surface_ids: array.array, region_ids: dict[str, int]
) -> tuple[list[float], dict[str, Any]]:
    n = len(mask_bytes)
    avg = [0.0] * (n * 3)
    diff_sq = 0.0
    ref_sq = 0.0
    sum_ya = 0.0
    sum_yb = 0.0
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
        sum_ya += ya
        sum_yb += yb
        sid = int(surface_ids[i])
        for rname, rid in region_ids.items():
            if rid >= 0 and sid == rid:
                reg_sums[rname][0] += ya
                reg_sums[rname][1] += yb
                reg_sums[rname][2] += 1.0

    u_val = (math.sqrt(diff_sq) / (2.0 * math.sqrt(ref_sq))) if ref_sq > 0.0 else None
    lum_diff = (2.0 * abs(sum_ya - sum_yb) / (sum_ya + sum_yb)) if (sum_ya + sum_yb) > 0.0 else None
    region_diffs: dict[str, float | None] = {}
    for rname, (sa, sb, cnt) in reg_sums.items():
        if cnt < 8:
            region_diffs[rname] = None
        elif (sa + sb) > 0.0:
            region_diffs[rname] = 2.0 * abs(sa - sb) / (sa + sb)
        else:
            region_diffs[rname] = 0.0

    if ref_sq == 0.0:
        status = "black_reference"
    elif u_val is not None and lum_diff is not None and u_val <= 0.05 and lum_diff <= 0.01:
        status = "converged"
    else:
        status = "inconclusive_reference"

    return avg, {
        "status": status,
        "valid_pixels": valid,
        "U": u_val,
        "full_lum_rel_diff": lum_diff,
        "region_lum_rel_diff": region_diffs,
    }


def compute_metrics(
    ref_rgb: list[float] | array.array,
    gpu_rgb: array.array,
    mask_bytes: bytes,
    surface_ids: array.array,
    w: int,
    h: int,
    region_ids: dict[str, int],
    ws: array.array | None,
    ww: array.array | None,
) -> tuple[dict[str, Any], list[str]]:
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

    if valid_n > 0 and min_gpu_channel < -1e-5:
        invariants.append(f"Negative GPU linear radiance below -1e-5: min={min_gpu_channel:.6g}")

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
        if bad_w > 0:
            invariants.append(f"Weight bounds violated on {bad_w} pixels (ws/ww outside [-0.002,1.002] or sum>1.002)")
        coverage = {
            "ws_gt_0_05_pixels": ws_cov,
            "ws_gt_0_05_ratio": (ws_cov / valid_n) if valid_n > 0 else 0.0,
            "mean_ws": (ws_sum / valid_n) if valid_n > 0 else 0.0,
            "mean_ww": (ww_sum / valid_n) if valid_n > 0 else 0.0,
            "uncovered_pixels": uncovered,
        }

    metrics = {
        "valid_pixels": valid_n,
        "white_point_W": white_point,
        "white_point_fallback_max": white_fallback_max,
        "ref_mean_Y": (sum_yr / valid_n) if valid_n > 0 else 0.0,
        "gpu_mean_Y": (sum_yg / valid_n) if valid_n > 0 else 0.0,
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
    return metrics, invariants


def fmt_opt(val: float | None, pct: bool = False, digits: int = 4) -> str:
    if val is None:
        return "N/A"
    if pct:
        return f"{val * 100.0:.2f}%"
    return f"{val:.{digits}f}"


def evaluate_root(input_root: pathlib.Path, out_dir: pathlib.Path) -> tuple[dict[str, Any], int]:
    data_errors: list[str] = []
    invariant_failures: list[str] = []
    uncertainty_failures: list[str] = []
    rows: list[dict[str, Any]] = []

    if not input_root.is_dir():
        return {"error": f"Input root not found: {input_root}"}, 2

    # Discover <case>/<camera> pairs containing ref/.
    cam_dirs = sorted({p.parent for p in input_root.glob("*/*/ref") if p.is_dir()})
    if not cam_dirs:
        return {"error": f"No <case>/<camera>/ref directories found under {input_root}"}, 2

    for cam_dir in cam_dirs:
        case_name = cam_dir.parent.name
        camera_name = cam_dir.name
        ref_seed_dirs = sorted([d for d in (cam_dir / "ref").iterdir() if d.is_dir()])
        if not ref_seed_dirs:
            data_errors.append(f"{case_name}/{camera_name}: no seed folders under ref/")
            continue

        refs: list[tuple[pathlib.Path, dict[str, Any], array.array, array.array, bytes]] = []
        for sdir in ref_seed_dirs:
            m, errs = load_manifest(sdir)
            if errs:
                data_errors.extend(errs)
                continue
            if m.get("generation", {}).get("kind") != "ref":
                data_errors.append(f"{sdir}: manifest generation.kind != 'ref'")
                continue
            gi_arr, e1 = read_checked_array(sdir, m, "gi.f32.bin", "f32", 3, SEMANTIC_DIFFUSE)
            sid_arr, e2 = read_checked_array(sdir, m, "surface_id.i32.bin", "i32", 1, "surface_id")
            msk_bytes, e3 = read_checked_array(sdir, m, "mask.u8.bin", "u8", 1, "pixel_mask")
            if e1 or e2 or e3:
                data_errors.extend(e1 + e2 + e3)
                continue
            assert isinstance(gi_arr, array.array) and isinstance(sid_arr, array.array) and isinstance(msk_bytes, bytes)
            refs.append((sdir, m, gi_arr, sid_arr, msk_bytes))

        if not refs:
            continue

        ref0_dir, ref0_m, ref0_gi, ref0_sid, ref0_mask = refs[0]
        ref_input_id = ref0_m["input_id"]
        w = int(ref0_m["input"]["width"])
        h = int(ref0_m["input"]["height"])
        region_ids: dict[str, int] = ref0_m.get("input", {}).get("region_ids", {})

        if len(refs) >= 2:
            _, ref1_m, ref1_gi, ref1_sid, ref1_mask = refs[1]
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
            if unc["status"] == "inconclusive_reference":
                uncertainty_failures.append(
                    f"{case_name}/{camera_name}: reference uncertainty U={fmt_opt(unc['U'], True)} exceeds 5%"
                )
        else:
            ref_rgb = ref0_gi
            unc = {"status": "single_seed", "U": None, "full_lum_rel_diff": None, "region_lum_rel_diff": {}}
            ref_seeds = [ref0_m["generation"].get("seed")]

        # Optional alignment verification.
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
            continue

        variant_dirs = [d for d in gpu_root.iterdir() if d.is_dir()]
        variant_dirs.sort(key=lambda d: (VARIANT_ORDER.index(d.name) if d.name in VARIANT_ORDER else 999, d.name))

        prev_by_cam: dict[str, Any] | None = None
        for vdir in variant_dirs:
            frame_dirs = sorted([d for d in vdir.iterdir() if d.is_dir() and d.name.startswith("f")])
            if not frame_dirs:
                data_errors.append(f"{vdir}: no fNNNN frame directories found")
                continue
            # Score the final captured frame (never cherry-picking minimum error).
            fdir = frame_dirs[-1]
            gm, gerrs = load_manifest(fdir)
            if gerrs:
                data_errors.extend(gerrs)
                continue
            if gm.get("input_id") != ref_input_id:
                data_errors.append(f"{fdir}: input_id '{gm.get('input_id')}' != ref '{ref_input_id}'")
                continue
            if gm.get("generation", {}).get("primary_semantic") != SEMANTIC_DIFFUSE:
                data_errors.append(
                    f"{fdir}: primary_semantic '{gm.get('generation', {}).get('primary_semantic')}' != '{SEMANTIC_DIFFUSE}'"
                )
                continue

            gpu_gi, e_gi = read_checked_array(fdir, gm, "gi.f32.bin", "f32", 3, SEMANTIC_DIFFUSE)
            if e_gi:
                data_errors.extend(e_gi)
                continue
            assert isinstance(gpu_gi, array.array)

            ws_arr: array.array | None = None
            ww_arr: array.array | None = None
            file_names = {f.get("name") for f in gm.get("files", [])}
            if "ws.f32.bin" in file_names and "ww.f32.bin" in file_names:
                ws_res, e_ws = read_checked_array(fdir, gm, "ws.f32.bin", "f32", 1, "surfel_weight")
                ww_res, e_ww = read_checked_array(fdir, gm, "ww.f32.bin", "f32", 1, "world_probe_weight")
                if e_ws or e_ww:
                    data_errors.extend(e_ws + e_ww)
                    continue
                assert isinstance(ws_res, array.array) and isinstance(ww_res, array.array)
                ws_arr, ww_arr = ws_res, ww_res
            if "surfel_gi.f32.bin" in file_names:
                _, e_sg = read_checked_array(fdir, gm, "surfel_gi.f32.bin", "f32", 3, SEMANTIC_SURFEL_WEIGHTED)
                if e_sg:
                    data_errors.extend(e_sg)
                    continue

            metrics, inv_errs = compute_metrics(ref_rgb, gpu_gi, ref0_mask, ref0_sid, w, h, region_ids, ws_arr, ww_arr)
            for e in inv_errs:
                invariant_failures.append(f"{case_name}/{camera_name}/{vdir.name}/{fdir.name}: {e}")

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

            row = {
                "input_id": ref_input_id,
                "case": case_name,
                "camera": camera_name,
                "resolution": f"{w}x{h}",
                "variant": vdir.name,
                "frame": int(gm["generation"].get("frame", 0)),
                "ref_seeds": ref_seeds,
                "ref_spp": ref0_m["generation"].get("spp"),
                "effective_config": gm["generation"],
                "alignment": align_info,
                "uncertainty": unc,
                "metrics": metrics,
                "delta_from_prev": delta_prev,
                "status": "invariant_fail" if inv_errs else "unbaselined",
            }
            rows.append(row)
            prev_by_cam = row

    if data_errors:
        exit_code = 2
    elif invariant_failures:
        exit_code = 1
    elif uncertainty_failures:
        exit_code = 3
    else:
        exit_code = 0

    summary = {
        "schema": "atlantis.gi_compare/1",
        "profile": "partial",
        "tool_status": "fail" if (data_errors or invariant_failures) else "pass",
        "reference_status": "inconclusive_reference" if uncertainty_failures else "ok",
        "quality_status": "unbaselined",
        "exit_code": exit_code,
        "cases": rows,
        "failures": {
            "data_errors": data_errors,
            "invariant_failures": invariant_failures,
            "uncertainty_failures": uncertainty_failures,
        },
    }

    out_dir.mkdir(parents=True, exist_ok=True)
    (out_dir / "summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")

    md = [
        "# GI Algorithm Reference Comparison Summary (Wave 21A)",
        f"- Profile: `partial` | Tool: `{summary['tool_status']}` | Reference: `{summary['reference_status']}` | "
        f"Quality: `{summary['quality_status']}` | Exit: `{exit_code}`",
        "",
        "| Case / Camera | Res | Variant | Frame | Valid px | Ref Y | GPU Y | NRMSE | Bias | Contact MAE/W | Dark Exc | ws>0.05 | U (2-seed) |",
        "|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|",
    ]
    for r in rows:
        m = r["metrics"]
        cov = m["coverage"]
        ws_str = fmt_opt(cov["ws_gt_0_05_ratio"], pct=True) if cov else "N/A"
        md.append(
            f"| `{r['case']}/{r['camera']}` | `{r['resolution']}` | `{r['variant']}` | {r['frame']} | "
            f"{m['valid_pixels']} | {m['ref_mean_Y']:.5f} | {m['gpu_mean_Y']:.5f} | "
            f"{fmt_opt(m['rgb_nrmse'], pct=True)} | {fmt_opt(m['luminance_bias'], pct=True)} | "
            f"{fmt_opt(m['contact_mae_over_W'], pct=True)} | {fmt_opt(m['dark_excess_mean'], pct=True)} | "
            f"{ws_str} | {fmt_opt(r['uncertainty']['U'], pct=True)} |"
        )
    if data_errors or invariant_failures or uncertainty_failures:
        md.append("")
        md.append("## Failures / Warnings")
        for tag, items in [
            ("DataError", data_errors),
            ("InvariantFail", invariant_failures),
            ("Uncertainty", uncertainty_failures),
        ]:
            for item in items:
                md.append(f"- **[{tag}]** {item}")
    md_text = "\n".join(md) + "\n"
    (out_dir / "summary.md").write_text(md_text, encoding="utf-8")
    print(md_text)
    return summary, exit_code


def main() -> int:
    parser = argparse.ArgumentParser(description="Validate and compare atlantis.gi_capture/1 outputs (Wave 21A)")
    parser.add_argument("--input", required=True, help="Run root directory containing <case>/<camera>/ref and gpu")
    parser.add_argument("--out", required=True, help="Output directory for summary.json and summary.md")
    args = parser.parse_args()
    _, rc = evaluate_root(pathlib.Path(args.input), pathlib.Path(args.out))
    return rc


if __name__ == "__main__":
    raise SystemExit(main())
