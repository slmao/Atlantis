#!/usr/bin/env python3
"""Spec 0371/0374 / ADR 0401: Pure-stdlib PNG & offline HTML report generator decoupled from compare.py metrics."""
from __future__ import annotations

import argparse
import array
import html
import json
import math
import pathlib
import shutil
import struct
import sys
import zlib
from typing import Any

SCRIPT_DIR = pathlib.Path(__file__).resolve().parent
if str(SCRIPT_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPT_DIR))

from compare import (  # noqa: E402
    SEMANTIC_DIFFUSE,
    compute_contact_mask,
    is_primary_mask,
    load_manifest,
    lum,
    read_checked_array,
    write_text_atomic,
)

MASK_BG_RGB = (30, 34, 42)
HEAT_STOPS = [
    (0.00, (18, 22, 38)),
    (0.25, (64, 38, 128)),
    (0.50, (168, 50, 121)),
    (0.75, (238, 118, 52)),
    (1.00, (252, 244, 168)),
]


def write_png_rgb(path: pathlib.Path, width: int, height: int, rgb: bytes) -> None:
    """Encodes an 8-bit RGB PNG using only Python stdlib struct + zlib."""
    assert len(rgb) == width * height * 3
    path.parent.mkdir(parents=True, exist_ok=True)
    raw = bytearray()
    stride = width * 3
    for y in range(height):
        raw.append(0)
        raw.extend(rgb[y * stride : (y + 1) * stride])

    def chunk(tag: bytes, payload: bytes) -> bytes:
        crc = zlib.crc32(tag + payload) & 0xFFFFFFFF
        return struct.pack(">I", len(payload)) + tag + payload + struct.pack(">I", crc)

    ihdr = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    data = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", ihdr) + chunk(b"IDAT", zlib.compress(bytes(raw), 6)) + chunk(b"IEND", b"")
    path.write_bytes(data)


def lin_to_srgb_u8(v: float) -> int:
    x = max(0.0, min(1.0, v))
    s = 12.92 * x if x <= 0.0031308 else 1.055 * (x ** (1.0 / 2.4)) - 0.055
    return max(0, min(255, int(round(s * 255.0))))


def sample_heat_lut(t: float) -> tuple[int, int, int]:
    u = max(0.0, min(1.0, t))
    for idx in range(len(HEAT_STOPS) - 1):
        t0, c0 = HEAT_STOPS[idx]
        t1, c1 = HEAT_STOPS[idx + 1]
        if u <= t1:
            f = (u - t0) / max(t1 - t0, 1e-9)
            return (
                int(round(c0[0] + f * (c1[0] - c0[0]))),
                int(round(c0[1] + f * (c1[1] - c0[1]))),
                int(round(c0[2] + f * (c1[2] - c0[2]))),
            )
    return HEAT_STOPS[-1][1]


def sample_diverging_rgb(v: float) -> tuple[int, int, int]:
    """Maps [-1, +1] -> Blue (under-bright) .. Light Neutral (0) .. Red (over-bright)."""
    u = max(-1.0, min(1.0, v))
    mid = (238, 240, 244)
    if u >= 0.0:
        hi = (220, 38, 38)
        return tuple(int(round(mid[c] + u * (hi[c] - mid[c]))) for c in range(3))  # type: ignore[return-value]
    lo = (37, 99, 235)
    f = -u
    return tuple(int(round(mid[c] + f * (lo[c] - mid[c]))) for c in range(3))  # type: ignore[return-value]


def sanitize_tag(text: str) -> str:
    return "".join(ch if (ch.isalnum() or ch in "-_") else "_" for ch in text)


def load_ref_buffers(
    report_dir: pathlib.Path, ref_dirs_rel: list[str]
) -> tuple[list[float], array.array, bytes, int, int] | None:
    if not ref_dirs_rel:
        return None
    loaded = []
    w = h = 0
    sid_out: array.array | None = None
    mask_out: bytes | None = None
    for rel in ref_dirs_rel:
        d = (report_dir / rel).resolve()
        m, errs = load_manifest(d)
        if errs:
            return None
        w = int(m["input"]["width"])
        h = int(m["input"]["height"])
        gi, e1 = read_checked_array(d, m, "gi.f32.bin", "f32", 3, SEMANTIC_DIFFUSE)
        sid, e2 = read_checked_array(d, m, "surface_id.i32.bin", "i32", 1, "surface_id")
        msk, e3 = read_checked_array(d, m, "mask.u8.bin", "u8", 1, "pixel_mask")
        if e1 or e2 or e3 or not isinstance(gi, array.array) or not isinstance(sid, array.array) or not isinstance(msk, bytes):
            return None
        loaded.append(gi)
        sid_out = sid
        mask_out = msk

    assert sid_out is not None and mask_out is not None
    n3 = w * h * 3
    if len(loaded) >= 2:
        ref_rgb = [0.5 * (float(loaded[0][i]) + float(loaded[1][i])) for i in range(n3)]
    else:
        ref_rgb = [float(loaded[0][i]) for i in range(n3)]
    return ref_rgb, sid_out, mask_out, w, h


def encode_linear_preview(
    rgb: list[float] | array.array, mask_bytes: bytes, w: int, h: int, white_point: float, exposure: float
) -> tuple[bytes, float]:
    out = bytearray(w * h * 3)
    inv_w = exposure / max(white_point, 1e-6)
    sat = 0
    valid = 0
    for i in range(w * h):
        if not is_primary_mask(mask_bytes[i]):
            out[3 * i : 3 * i + 3] = bytes(MASK_BG_RGB)
            continue
        valid += 1
        r = float(rgb[3 * i]) * inv_w
        g = float(rgb[3 * i + 1]) * inv_w
        b = float(rgb[3 * i + 2]) * inv_w
        if r > 1.0 or g > 1.0 or b > 1.0:
            sat += 1
        out[3 * i] = lin_to_srgb_u8(r)
        out[3 * i + 1] = lin_to_srgb_u8(g)
        out[3 * i + 2] = lin_to_srgb_u8(b)
    return bytes(out), (sat / valid) if valid > 0 else 0.0


def encode_scalar_map(
    vals: list[float | None],
    w: int,
    h: int,
    vmax: float,
    diverging: bool = False,
) -> tuple[bytes, float]:
    out = bytearray(w * h * 3)
    sat = 0
    valid = 0
    scale = max(vmax, 1e-9)
    for i, v in enumerate(vals):
        if v is None:
            out[3 * i : 3 * i + 3] = bytes(MASK_BG_RGB)
            continue
        valid += 1
        norm = v / scale
        if (abs(norm) > 1.0) if diverging else (norm > 1.0):
            sat += 1
        rgb = sample_diverging_rgb(norm) if diverging else sample_heat_lut(norm)
        out[3 * i : 3 * i + 3] = bytes(rgb)
    return bytes(out), (sat / valid) if valid > 0 else 0.0


def encode_contact_overlay(
    ref_rgb: list[float], mask_bytes: bytes, contact: list[bool], w: int, h: int, white_point: float, exposure: float
) -> bytes:
    base, _ = encode_linear_preview(ref_rgb, mask_bytes, w, h, white_point, exposure)
    out = bytearray(base)
    for i, is_c in enumerate(contact):
        if is_c:
            out[3 * i] = int(round(out[3 * i] * 0.35 + 34 * 0.65))
            out[3 * i + 1] = int(round(out[3 * i + 1] * 0.35 + 211 * 0.65))
            out[3 * i + 2] = int(round(out[3 * i + 2] * 0.35 + 238 * 0.65))
    return bytes(out)


def _render_frame_maps(
    summary_dir: pathlib.Path,
    out_dir: pathlib.Path,
    gpu_rel: str,
    case_name: str,
    camera_name: str,
    variant: str,
    frame_num: int,
    ref_rgb: list[float],
    ref_mask: bytes,
    w: int,
    h: int,
    shared_w: float,
    exposure: float,
    ref_png_rel: str,
    contact_png_rel: str,
    ref_sat: float,
) -> dict[str, Any]:
    gdir = (summary_dir / gpu_rel).resolve()
    gm, gerrs = load_manifest(gdir)
    if gerrs:
        return {}
    gpu_gi, e_gi = read_checked_array(gdir, gm, "gi.f32.bin", "f32", 3, SEMANTIC_DIFFUSE)
    if e_gi or not isinstance(gpu_gi, array.array):
        return {}

    tag = sanitize_tag(f"{case_name}_{camera_name}_{variant}_f{frame_num}")
    gpu_png = f"assets/gpu_{tag}.png"
    g_bytes, g_sat = encode_linear_preview(gpu_gi, ref_mask, w, h, shared_w, exposure)
    write_png_rgb(out_dir / gpu_png, w, h, g_bytes)

    abs_vals: list[float | None] = [None] * (w * h)
    signed_vals: list[float | None] = [None] * (w * h)
    rel_vals: list[float | None] = [None] * (w * h)
    dark_vals: list[float | None] = [None] * (w * h)
    for i in range(w * h):
        if not is_primary_mask(ref_mask[i]):
            continue
        rr, rg, rb = ref_rgb[3 * i], ref_rgb[3 * i + 1], ref_rgb[3 * i + 2]
        gr, gg, gb = float(gpu_gi[3 * i]), float(gpu_gi[3 * i + 1]), float(gpu_gi[3 * i + 2])
        yr = lum(rr, rg, rb)
        yg = lum(gr, gg, gb)
        abs_vals[i] = (abs(gr - rr) + abs(gg - rg) + abs(gb - rb)) / (3.0 * shared_w)
        signed_vals[i] = (yg - yr) / shared_w
        rel_vals[i] = abs(yg - yr) / max(yr, 0.01 * shared_w)
        if yr <= 0.05 * shared_w:
            dark_vals[i] = max(yg - yr, 0.0) / shared_w

    abs_png = f"assets/abs_{tag}.png"
    abs_b, abs_sat = encode_scalar_map(abs_vals, w, h, 0.5, diverging=False)
    write_png_rgb(out_dir / abs_png, w, h, abs_b)

    sig_png = f"assets/signed_{tag}.png"
    sig_b, sig_sat = encode_scalar_map(signed_vals, w, h, 0.5, diverging=True)
    write_png_rgb(out_dir / sig_png, w, h, sig_b)

    rel_png = f"assets/rel_{tag}.png"
    rel_b, rel_sat = encode_scalar_map(rel_vals, w, h, 1.0, diverging=False)
    write_png_rgb(out_dir / rel_png, w, h, rel_b)

    dark_png = f"assets/dark_{tag}.png"
    dark_b, dark_sat = encode_scalar_map(dark_vals, w, h, 0.25, diverging=False)
    write_png_rgb(out_dir / dark_png, w, h, dark_b)

    maps: dict[str, Any] = {
        "ref": {"src": ref_png_rel, "label": "CPU Reference (shared W)", "range": f"0 .. {shared_w / max(exposure, 1e-6):.5f} lin", "sat": ref_sat},
        "gpu": {"src": gpu_png, "label": f"GPU {variant} f{frame_num} (shared W)", "range": f"0 .. {shared_w / max(exposure, 1e-6):.5f} lin", "sat": g_sat},
        "signed": {"src": sig_png, "label": "Signed Luminance (Y_G - Y_R)/W (Blue=dark, Red=bright)", "range": "-0.50W .. +0.50W", "sat": sig_sat},
        "abs": {"src": abs_png, "label": "Absolute RGB MAE / W", "range": "0 .. 0.50W", "sat": abs_sat},
        "rel": {"src": rel_png, "label": "Stabilized Relative |Y_G - Y_R| / max(Y_R, 0.01W)", "range": "0 .. 100%", "sat": rel_sat},
        "dark": {"src": dark_png, "label": "Dark-Region Excess max(Y_G - Y_R, 0)/W on Y_R <= 0.05W", "range": "0 .. 0.25W", "sat": dark_sat},
        "contact": {"src": contact_png_rel, "label": "Contact Band C (cyan, 2 px radius across surface_id)", "range": "binary overlay", "sat": 0.0},
    }

    fnames = {f.get("name") for f in gm.get("files", []) if isinstance(f, dict)}
    if "ws.f32.bin" in fnames:
        ws_a, e_ws = read_checked_array(gdir, gm, "ws.f32.bin", "f32", 1, "surfel_weight")
        if not e_ws and isinstance(ws_a, array.array):
            ws_vals = [float(ws_a[i]) if is_primary_mask(ref_mask[i]) else None for i in range(w * h)]
            ws_png = f"assets/ws_{tag}.png"
            ws_b, ws_sat = encode_scalar_map(ws_vals, w, h, 1.0, diverging=False)
            write_png_rgb(out_dir / ws_png, w, h, ws_b)
            maps["ws"] = {"src": ws_png, "label": "Surfel Weight (ws)", "range": "0.0 .. 1.0", "sat": ws_sat}
    if "ww.f32.bin" in fnames:
        ww_a, e_ww = read_checked_array(gdir, gm, "ww.f32.bin", "f32", 1, "world_probe_weight")
        if not e_ww and isinstance(ww_a, array.array):
            ww_vals = [float(ww_a[i]) if is_primary_mask(ref_mask[i]) else None for i in range(w * h)]
            ww_png = f"assets/ww_{tag}.png"
            ww_b, ww_sat = encode_scalar_map(ww_vals, w, h, 1.0, diverging=False)
            write_png_rgb(out_dir / ww_png, w, h, ww_b)
            maps["ww"] = {"src": ww_png, "label": "World Probe Weight (ww)", "range": "0.0 .. 1.0", "sat": ww_sat}
    return maps


def generate_report(
    summary_path: pathlib.Path,
    out_dir: pathlib.Path,
    repro_path: pathlib.Path | None = None,
    exposure: float = 1.0,
) -> pathlib.Path:
    summary = json.loads(summary_path.read_text(encoding="utf-8"))
    summary_dir = summary_path.resolve().parent
    out_dir.mkdir(parents=True, exist_ok=True)
    assets_dir = out_dir / "assets"
    # Clear stale PNG assets before regenerating so missing/corrupt captures never retain old images (P2-4).
    if assets_dir.exists():
        shutil.rmtree(assets_dir)
    assets_dir.mkdir(parents=True, exist_ok=True)

    repro_data: dict[str, Any] | None = None
    if repro_path is not None and repro_path.is_file():
        repro_data = json.loads(repro_path.read_text(encoding="utf-8"))
    elif (summary_dir / "repro.json").is_file():
        repro_data = json.loads((summary_dir / "repro.json").read_text(encoding="utf-8"))

    ref_cache: dict[tuple[str, str], tuple[list[float], array.array, bytes, int, int, str, str, float]] = {}
    visual_rows: list[dict[str, Any]] = []

    for row in summary.get("cases", []):
        case_name = str(row["case"])
        camera_name = str(row["camera"])
        variant = str(row["variant"])
        arts = row.get("artifacts", {})
        w_pt = float(row.get("metrics", {}).get("white_point_W", 0.0) or 0.0)
        shared_w = w_pt if w_pt > 1e-8 else 1.0

        cam_key = (case_name, camera_name)
        if cam_key not in ref_cache:
            loaded_ref = load_ref_buffers(summary_dir, arts.get("ref_dirs", []))
            if loaded_ref is not None:
                ref_rgb, ref_sid, ref_mask, w, h = loaded_ref
                cam_tag = sanitize_tag(f"{case_name}_{camera_name}")
                ref_png_rel = f"assets/ref_{cam_tag}.png"
                ref_bytes, ref_sat = encode_linear_preview(ref_rgb, ref_mask, w, h, shared_w, exposure)
                write_png_rgb(out_dir / ref_png_rel, w, h, ref_bytes)

                contact = compute_contact_mask(ref_mask, ref_sid, w, h)
                contact_png_rel = f"assets/contact_{cam_tag}.png"
                write_png_rgb(out_dir / contact_png_rel, w, h, encode_contact_overlay(ref_rgb, ref_mask, contact, w, h, shared_w, exposure))
                ref_cache[cam_key] = (ref_rgb, ref_sid, ref_mask, w, h, ref_png_rel, contact_png_rel, ref_sat)

        frame_maps: dict[str, dict[str, Any]] = {}
        final_frame = int(row.get("frame", 0) or 0)
        if cam_key in ref_cache:
            ref_rgb, _, ref_mask, w, h, ref_png_rel, contact_png_rel, ref_sat = ref_cache[cam_key]
            gpu_frame_dirs = arts.get("gpu_frame_dirs")
            if isinstance(gpu_frame_dirs, dict) and gpu_frame_dirs:
                for f_str, rel_dir in sorted(gpu_frame_dirs.items(), key=lambda kv: int(kv[0])):
                    f_i = int(f_str)
                    m_out = _render_frame_maps(
                        summary_dir, out_dir, rel_dir, case_name, camera_name, variant, f_i,
                        ref_rgb, ref_mask, w, h, shared_w, exposure, ref_png_rel, contact_png_rel, ref_sat,
                    )
                    if m_out:
                        frame_maps[str(f_i)] = m_out
            elif arts.get("gpu_dir"):
                m_out = _render_frame_maps(
                    summary_dir, out_dir, arts["gpu_dir"], case_name, camera_name, variant, final_frame,
                    ref_rgb, ref_mask, w, h, shared_w, exposure, ref_png_rel, contact_png_rel, ref_sat,
                )
                if m_out:
                    frame_maps[str(final_frame)] = m_out

        default_maps = frame_maps.get(str(final_frame), next(iter(frame_maps.values()), {}))
        visual_rows.append(
            {
                "case": case_name,
                "camera": camera_name,
                "variant": variant,
                "frame": final_frame,
                "frames": sorted([int(k) for k in frame_maps.keys()]),
                "resolution": row.get("resolution"),
                "white_point_W": shared_w,
                "metrics": row.get("metrics"),
                "temporal": row.get("temporal"),
                "uncertainty": row.get("uncertainty"),
                "delta_from_prev": row.get("delta_from_prev"),
                "status": row.get("status"),
                "maps": default_maps,
                "frame_maps": frame_maps,
            }
        )

    worst_row = None
    worst_nrmse = -1.0
    for r in summary.get("cases", []):
        nrmse = r.get("metrics", {}).get("rgb_nrmse")
        if nrmse is not None and nrmse > worst_nrmse:
            worst_nrmse = nrmse
            worst_row = r

    payload = {
        "summary": summary,
        "visual_rows": visual_rows,
        "repro": repro_data,
        "preview_exposure": exposure,
        "worst": {
            "label": f"{worst_row['case']}/{worst_row['camera']} ({worst_row['variant']})" if worst_row else "N/A",
            "nrmse": worst_nrmse if worst_row else None,
        },
    }
    json_blob = json.dumps(payload).replace("</", "<\\/")

    html_text = f"""<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>Atlantis GI Algorithm Reference Report — {html.escape(str(summary.get("run_id", "")))}</title>
<style>
  :root {{ --bg:#0f1218; --panel:#171c26; --border:#2a3242; --text:#e6edf7; --muted:#9aa6bc; --ok:#22c55e; --warn:#f59e0b; --fail:#ef4444; --accent:#38bdf8; }}
  * {{ box-sizing:border-box; }}
  body {{ margin:0; padding:20px; background:var(--bg); color:var(--text); font:14px/1.5 -apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,sans-serif; }}
  h1,h2,h3 {{ margin:0 0 10px 0; }}
  .panel {{ background:var(--panel); border:1px solid var(--border); border-radius:10px; padding:16px; margin-bottom:16px; }}
  .badges {{ display:flex; flex-wrap:wrap; gap:8px; margin:8px 0 12px; }}
  .badge {{ padding:4px 10px; border-radius:999px; font-size:12px; font-weight:600; background:#232b3a; border:1px solid var(--border); }}
  .b-pass,.b-ok {{ border-color:var(--ok); color:#86efac; }}
  .b-warn,.b-unbaselined,.b-smoke_only,.b-inconclusive_reference {{ border-color:var(--warn); color:#fcd34d; }}
  .b-fail {{ border-color:var(--fail); color:#fca5a5; }}
  .controls {{ display:flex; flex-wrap:wrap; gap:12px; align-items:center; margin-bottom:12px; }}
  select,button,input[type=range] {{ background:#11151d; color:var(--text); border:1px solid var(--border); border-radius:6px; padding:6px 10px; }}
  .split-wrap {{ position:relative; width:400px; height:300px; border:1px solid var(--border); overflow:hidden; background:#1e222a; user-select:none; }}
  .split-wrap img {{ position:absolute; inset:0; width:100%; height:100%; object-fit:contain; image-rendering:pixelated; }}
  .split-top {{ clip-path:inset(0 50% 0 0); }}
  .split-line {{ position:absolute; top:0; bottom:0; left:50%; width:2px; background:var(--accent); pointer-events:none; }}
  .img-grid {{ display:flex; flex-wrap:wrap; gap:16px; align-items:flex-start; }}
  .card {{ background:#11151d; border:1px solid var(--border); border-radius:8px; padding:10px; }}
  .card img.preview {{ width:320px; height:240px; display:block; image-rendering:pixelated; background:#1e222a; border:1px solid #222938; }}
  .caption {{ font-size:12px; color:var(--muted); margin-top:6px; max-width:320px; }}
  .legend-bar {{ height:10px; border-radius:4px; margin:6px 0 4px; }}
  .leg-heat {{ background:linear-gradient(90deg,#121626,#402680,#a83279,#ee7634,#fcf4a8); }}
  .leg-div {{ background:linear-gradient(90deg,#2563eb,#eef0f4,#dc2626); }}
  table {{ width:100%; border-collapse:collapse; font-size:13px; }}
  th,td {{ padding:6px 8px; border-bottom:1px solid var(--border); text-align:right; white-space:nowrap; }}
  th:first-child,td:first-child,th:nth-child(2),td:nth-child(2),th:nth-child(3),td:nth-child(3) {{ text-align:left; }}
  th {{ color:var(--muted); font-weight:600; }}
  code {{ background:#11151d; padding:2px 6px; border-radius:4px; font-family:ui-monospace,Consolas,monospace; font-size:12px; }}
  pre {{ background:#11151d; padding:10px; border-radius:6px; overflow:auto; font-size:12px; color:#cbd5e1; }}
  .note {{ color:var(--muted); font-size:12px; }}
  .banner-warn {{ margin-top:10px; padding:10px 12px; border-radius:6px; font-size:13px; font-weight:600; background:#3b1820; border:1px solid #dc2626; color:#fecaca; }}
  .banner-info {{ margin-top:10px; padding:10px 12px; border-radius:6px; font-size:13px; background:#232838; border:1px solid #f59e0b; color:#fde68a; }}
</style>
</head>
<body>
<div class="panel">
  <h1>Atlantis GI Algorithm Reference Report</h1>
  <div id="header-badges" class="badges"></div>
  <div id="header-banner" style="display:none"></div>
  <div id="header-meta" class="note"></div>
</div>

<div class="panel">
  <h2>Interactive Visual Inspector (Shared White Point W)</h2>
  <div class="controls">
    <label>Case / Camera: <select id="sel-case"></select></label>
    <label>Variant: <select id="sel-variant"></select></label>
    <label>Frame: <select id="sel-frame"></select></label>
    <label>Split: <input id="rng-split" type="range" min="0" max="100" value="50"></label>
    <label>Display Exposure (preview only):
      <select id="sel-exp">
        <option value="0.5">0.5x</option>
        <option value="1" selected>1.0x</option>
        <option value="2">2.0x</option>
        <option value="4">4.0x</option>
      </select>
    </label>
  </div>
  <div class="note" style="margin-bottom:10px;">Display-only preview scaling; linear HDR metrics in <code>summary.json</code> are untouched. Mask / background pixels shown in neutral slate (<code>#1e222a</code>).</div>
  <div class="img-grid">
    <div class="card">
      <div class="note" style="margin-bottom:4px;"><strong>Split Compare</strong> (Left: CPU Ref | Right: GPU)</div>
      <div class="split-wrap" id="split-box">
        <img id="img-split-gpu" alt="GPU">
        <img id="img-split-ref" class="split-top" alt="Ref">
        <div class="split-line" id="split-line"></div>
      </div>
      <div id="split-caption" class="caption"></div>
    </div>
    <div id="diag-cards" class="img-grid"></div>
  </div>
</div>

<div class="panel">
  <h2>Quantitative Metrics &amp; Ablation Deltas</h2>
  <div style="overflow-x:auto;">
    <table id="tbl-metrics"></table>
  </div>
</div>

<div class="panel" id="panel-kl" style="display:none">
  <h2>Known Limitations</h2>
  <div id="kl-content"></div>
</div>

<div class="panel" id="panel-temporal">
  <h2>Temporal Convergence &amp; T90 Step Response</h2>
  <div id="temporal-content" class="img-grid"></div>
</div>

<div class="panel" id="panel-controls">
  <h2>Controls, Failures &amp; Repro Provenance</h2>
  <div id="controls-content"></div>
  <pre id="repro-cmds"></pre>
</div>

<script id="report-data" type="application/json">{json_blob}</script>
<script>
(function() {{
  const data = JSON.parse(document.getElementById("report-data").textContent);
  const s = data.summary;
  const rows = data.visual_rows || [];

  function badge(label, val) {{
    const cls = "badge b-" + String(val).replace(/[^a-zA-Z0-9_-]/g, "_");
    return `<span class="${{cls}}">${{label}}: ${{val}}</span>`;
  }}
  const signoff = s.signoff_status || (s.exit_code === 0 ? "diagnostic_only" : "fail");
  document.getElementById("header-badges").innerHTML =
    badge("Sign-off", signoff) +
    badge("Profile", s.profile) +
    badge("Tool", s.tool_status) +
    badge("Reference", s.reference_status) +
    badge("Quality", s.quality_status) +
    (s.baseline_approved !== undefined && s.baseline_approved !== null ? badge("Approved Baseline", s.baseline_approved) : "") +
    badge("Exit", s.exit_code);
  const banner = document.getElementById("header-banner");
  if (s.exit_code !== 0) {{
    banner.className = "banner-warn";
    banner.textContent = `NON-PASS RUN (exit=${{s.exit_code}}, signoff=${{signoff}}): Do not treat partial/local green badges as sign-off; inspect failures below.`;
    banner.style.display = "";
  }} else if (signoff !== "pass") {{
    banner.className = "banner-info";
    banner.textContent = `DIAGNOSTIC / NON-SIGNOFF RUN (profile=${{s.profile}}, signoff=${{signoff}}, approved_baseline=${{s.baseline_approved}}): Valid diagnostic output, not an approved full hardware sign-off.`;
    banner.style.display = "";
  }}
  const worstTxt = data.worst && data.worst.nrmse !== null
    ? `${{data.worst.label}} NRMSE=${{(data.worst.nrmse * 100).toFixed(2)}}%` : "N/A";
  document.getElementById("header-meta").innerHTML =
    `Run <code>${{s.run_id}}</code> | Rev <code>${{s.revision}}</code> | Worst Case: <code>${{worstTxt}}</code> | Schema: <code>${{s.schema}}</code>`;

  function fmtPct(v) {{ return (v === null || v === undefined) ? "N/A" : (v * 100).toFixed(2) + "%"; }}
  function fmtNum(v, d=5) {{ return (v === null || v === undefined) ? "N/A" : Number(v).toFixed(d); }}
  function fmtDelta(v) {{
    if (v === null || v === undefined) return "";
    const sign = v >= 0 ? "+" : "";
    return ` (${{sign}}${{(v * 100).toFixed(2)}}%)`;
  }}

  const bomText = (b) => {{
    if (!b || !b.roma_resolution) return "N/A";
    const vxyz = b.voxel_size_xyz;
    if (Array.isArray(vxyz) && vxyz.length === 3) {{
      const lo = Math.min(...vxyz), hi = Math.max(...vxyz);
      return hi - lo <= 5e-4
        ? `${{b.roma_resolution}}^3 / ${{vxyz[0].toFixed(3)}} m`
        : `${{b.roma_resolution}}^3 / ${{vxyz[0].toFixed(3)}}x${{vxyz[1].toFixed(3)}}x${{vxyz[2].toFixed(3)}} m`;
    }}
    return `${{b.roma_resolution}}^3` + (b.nominal_voxel_m ? ` / ${{b.nominal_voxel_m.toFixed(3)}} m` : "");
  }};
  const klList = s.known_limitations || [];
  if (klList.length) {{
    const klBox = document.getElementById("kl-content");
    for (const kl of klList) {{
      const p = document.createElement("div");
      p.className = "note";
      p.textContent = `${{kl.text}} Applies to: ${{kl.applies_to.join(", ")}}.`;
      klBox.appendChild(p);
    }}
    document.getElementById("panel-kl").style.display = "";
  }}

  const tbl = document.getElementById("tbl-metrics");
  let th = "<thead><tr><th>Case / Camera</th><th>BOM</th><th>Variant</th><th>Frame</th><th>Valid px</th><th>Ref Y</th><th>GPU Y</th><th>NRMSE (Δprev)</th><th>Bias</th><th>Contact MAE/W</th><th>Dark Exc</th><th>Jitter/W</th><th>ws&gt;0.05</th><th>U (2-seed)</th><th>Status</th></tr></thead><tbody>";
  for (const r of (s.cases || [])) {{
    const m = r.metrics || {{}};
    const cov = m.coverage;
    const t = r.temporal || {{}};
    const dp = r.delta_from_prev || {{}};
    th += `<tr>
      <td><code>${{r.case}}/${{r.camera}}</code></td>
      <td><code>${{bomText(r.bom)}}</code></td>
      <td><code>${{r.variant}}</code></td>
      <td>${{r.frame}}</td>
      <td>${{m.valid_pixels}}</td>
      <td>${{fmtNum(m.ref_mean_Y)}}</td>
      <td>${{fmtNum(m.gpu_mean_Y)}}</td>
      <td>${{fmtPct(m.rgb_nrmse)}}${{fmtDelta(dp.delta_nrmse)}}</td>
      <td>${{fmtPct(m.luminance_bias)}}</td>
      <td>${{fmtPct(m.contact_mae_over_W)}}</td>
      <td>${{fmtPct(m.dark_excess_mean)}}</td>
      <td>${{fmtPct(t.static_jitter_over_W)}}</td>
      <td>${{cov ? fmtPct(cov.ws_gt_0_05_ratio) : "N/A"}}</td>
      <td>${{fmtPct(r.uncertainty && r.uncertainty.U)}}</td>
      <td><code>${{r.status}}</code></td>
    </tr>`;
  }}
  tbl.innerHTML = th + "</tbody>";

  const selCase = document.getElementById("sel-case");
  const selVar = document.getElementById("sel-variant");
  const selFrame = document.getElementById("sel-frame");
  const rngSplit = document.getElementById("rng-split");
  const selExp = document.getElementById("sel-exp");
  const caseKeys = [...new Set(rows.map(r => r.case + "/" + r.camera))];
  for (const k of caseKeys) {{
    const opt = document.createElement("option");
    opt.value = k; opt.textContent = k; selCase.appendChild(opt);
  }}
  function populateFrames() {{
    const ck = selCase.value;
    const vr = selVar.value;
    const row = rows.find(x => (x.case + "/" + x.camera) === ck && x.variant === vr);
    selFrame.innerHTML = "";
    const frames = (row && row.frames && row.frames.length) ? row.frames : (row ? [row.frame] : []);
    for (const f of frames) {{
      const opt = document.createElement("option");
      opt.value = String(f); opt.textContent = "f" + String(f); selFrame.appendChild(opt);
    }}
    if (row && frames.length) selFrame.value = String(frames[frames.length - 1]);
    renderInspector();
  }}
  function populateVariants() {{
    const ck = selCase.value;
    selVar.innerHTML = "";
    for (const r of rows.filter(x => (x.case + "/" + x.camera) === ck)) {{
      const opt = document.createElement("option");
      opt.value = r.variant; opt.textContent = `${{r.variant}} (f${{r.frame}})`; selVar.appendChild(opt);
    }}
    populateFrames();
  }}
  function updateSplit() {{
    const p = rngSplit.value;
    document.getElementById("img-split-ref").style.clipPath = `inset(0 ${{100 - p}}% 0 0)`;
    document.getElementById("split-line").style.left = p + "%";
  }}
  function renderInspector() {{
    const ck = selCase.value;
    const vr = selVar.value;
    const fr = selFrame.value;
    const row = rows.find(x => (x.case + "/" + x.camera) === ck && x.variant === vr);
    const diag = document.getElementById("diag-cards");
    const rImg = document.getElementById("img-split-ref");
    const gImg = document.getElementById("img-split-gpu");
    diag.innerHTML = "";
    const maps = row && ((row.frame_maps && row.frame_maps[fr]) || row.maps);
    if (!row || !maps || !maps.ref) {{
      rImg.removeAttribute("src");
      gImg.removeAttribute("src");
      document.getElementById("split-caption").textContent = "No rendered visual assets available for this selection.";
      return;
    }}
    const exp = parseFloat(selExp.value || "1");
    const filt = exp === 1 ? "none" : `brightness(${{exp}})`;
    rImg.src = maps.ref.src; rImg.style.filter = filt;
    gImg.src = maps.gpu.src; gImg.style.filter = filt;
    document.getElementById("split-caption").textContent =
      `Frame f${{fr}} | Shared W=${{row.white_point_W.toFixed(5)}} | Ref sat=${{fmtPct(maps.ref.sat)}} | GPU sat=${{fmtPct(maps.gpu.sat)}}`;

    const order = ["signed", "abs", "rel", "dark", "contact", "ws", "ww"];
    for (const key of order) {{
      const info = maps[key];
      if (!info) continue;
      const legCls = key === "signed" ? "legend-bar leg-div" : (key === "contact" ? "" : "legend-bar leg-heat");
      const legHtml = legCls ? `<div class="${{legCls}}"></div>` : "";
      const card = document.createElement("div");
      card.className = "card";
      card.innerHTML = `<img class="preview" src="${{info.src}}" alt="${{key}}">${{legHtml}}<div class="caption"><strong>${{info.label}}</strong><br>Range: ${{info.range}} | Saturated: ${{fmtPct(info.sat)}}</div>`;
      diag.appendChild(card);
    }}
  }}
  selCase.addEventListener("change", populateVariants);
  selVar.addEventListener("change", populateFrames);
  selFrame.addEventListener("change", renderInspector);
  rngSplit.addEventListener("input", updateSplit);
  selExp.addEventListener("change", renderInspector);
  if (caseKeys.length) populateVariants();
  updateSplit();

  function makeSvgLine(title, pts, xKey, yKey, refLines) {{
    if (!pts || !pts.length) return "";
    const W = 420, H = 190, pad = 34;
    const xs = pts.map(p => p[xKey]);
    const ys = pts.map(p => p[yKey]).concat((refLines || []).map(l => l.y));
    const xmin = Math.min(...xs), xmax = Math.max(...xs, xmin + 1);
    const ymin = Math.min(0, ...ys), ymax = Math.max(...ys, ymin + 1e-5) * 1.1;
    const sx = x => pad + (x - xmin) / (xmax - xmin) * (W - 2 * pad);
    const sy = y => H - pad - (y - ymin) / (ymax - ymin) * (H - 2 * pad);
    const poly = pts.map(p => `${{sx(p[xKey]).toFixed(1)}},${{sy(p[yKey]).toFixed(1)}}`).join(" ");
    let extras = "";
    for (const rl of (refLines || [])) {{
      const yy = sy(rl.y).toFixed(1);
      extras += `<line x1="${{pad}}" y1="${{yy}}" x2="${{W-pad}}" y2="${{yy}}" stroke="${{rl.color}}" stroke-dasharray="4,3" stroke-width="1"/>`;
      extras += `<text x="${{W-pad-2}}" y="${{Number(yy)-3}}" fill="${{rl.color}}" font-size="10" text-anchor="end">${{rl.label}}</text>`;
    }}
    return `<div class="card"><div class="note"><strong>${{title}}</strong></div>
      <svg width="${{W}}" height="${{H}}" viewBox="0 0 ${{W}} ${{H}}">
        <rect x="${{pad}}" y="${{pad}}" width="${{W-2*pad}}" height="${{H-2*pad}}" fill="#0f1218" stroke="#2a3242"/>
        ${{extras}}
        <polyline fill="none" stroke="#38bdf8" stroke-width="2" points="${{poly}}"/>
        <text x="${{pad}}" y="${{H-8}}" fill="#9aa6bc" font-size="10">x: ${{xmin}}..${{xmax}}</text>
        <text x="${{W-pad}}" y="${{H-8}}" fill="#9aa6bc" font-size="10" text-anchor="end">max Y=${{ymax.toFixed(4)}}</text>
      </svg></div>`;
  }}
  let svgHtml = "";
  for (const t of (s.t90_experiments || [])) {{
    const tol = 0.1 * Math.abs(t.Y1 - t.Y0);
    svgHtml += makeSvgLine(
      `T90 Step (${{t.case}} / ${{t.variant}}): T90=${{t.t90_display}}, status=${{t.status}}`,
      t.step_series, "step", "mean_Y",
      [{{y: t.Y1, color: "#22c55e", label: "Y1"}}, {{y: t.Y1 - tol, color: "#64748b", label: "-10%"}}, {{y: t.Y1 + tol, color: "#64748b", label: "+10%"}}]
    );
  }}
  for (const r of (s.cases || [])) {{
    if (r.temporal && r.temporal.frame_series && r.temporal.frame_series.length >= 4) {{
      svgHtml += makeSvgLine(
        `Temporal Y (${{r.case}}/${{r.camera}} ${{r.variant}})`,
        r.temporal.frame_series, "frame", "mean_Y",
        [{{y: r.metrics.ref_mean_Y, color: "#f59e0b", label: "Ref Y"}}]
      );
    }}
  }}
  document.getElementById("temporal-content").innerHTML = svgHtml || '<div class="note">No multi-frame temporal series present in this profile.</div>';

  let ctrlHtml = "";
  if ((s.controls || []).length) {{
    ctrlHtml += "<ul>" + s.controls.map(c => `<li><code>${{c.kind}}</code> (${{c.case}} / ${{c.variant}}): <code>${{c.status}}</code></li>`).join("") + "</ul>";
  }}
  const failPairs = Object.entries(s.failures || {{}}).filter(([, arr]) => arr && arr.length);
  if (failPairs.length) {{
    ctrlHtml += "<h3>Failures / Warnings</h3><ul>";
    for (const [k, arr] of failPairs) {{
      for (const msg of arr) ctrlHtml += `<li><strong>[${{k}}]</strong> ${{msg}}</li>`;
    }}
    ctrlHtml += "</ul>";
  }} else {{
    ctrlHtml += '<div class="note">Zero data/invariant/regression/uncertainty failures recorded.</div>';
  }}
  document.getElementById("controls-content").innerHTML = ctrlHtml;

  if (data.repro && data.repro.commands) {{
    document.getElementById("repro-cmds").textContent =
      "Repro commands (" + data.repro.commands.length + " invocations):\\n" +
      data.repro.commands.map(c => `[rc=${{c.returncode}}, ${{c.elapsed_s.toFixed(2)}}s] ` + c.argv.join(" ")).join("\\n");
  }} else {{
    document.getElementById("repro-cmds").textContent = "Offline report generated directly from summary.json.";
  }}
}})();
</script>
</body>
</html>
"""
    index_path = out_dir / "index.html"
    write_text_atomic(index_path, html_text)
    return index_path


def main() -> int:
    parser = argparse.ArgumentParser(description="Generate offline HTML/PNG visual report from atlantis.gi_compare/1 summary.json")
    parser.add_argument("--summary", required=True, help="Path to summary.json generated by compare.py")
    parser.add_argument("--out", default=None, help="Output directory for index.html and assets/ (defaults to summary dir)")
    parser.add_argument("--repro", default=None, help="Optional repro.json path")
    parser.add_argument("--exposure", type=float, default=1.0, help="Display-only preview exposure multiplier (>0)")
    args = parser.parse_args()
    if args.exposure <= 0.0 or not math.isfinite(args.exposure):
        print("report.py error: --exposure must be finite and > 0", file=sys.stderr)
        return 2
    spath = pathlib.Path(args.summary)
    if not spath.is_file():
        print(f"report.py error: summary.json not found: {spath}", file=sys.stderr)
        return 2
    out_dir = pathlib.Path(args.out) if args.out else spath.resolve().parent
    idx = generate_report(spath, out_dir, pathlib.Path(args.repro) if args.repro else None, args.exposure)
    print(f"Generated offline GI visual report: {idx}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
