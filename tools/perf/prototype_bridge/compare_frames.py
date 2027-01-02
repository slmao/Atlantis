#!/usr/bin/env python3
"""Zero-dependency PNG luminance SSIM & RGB MAE visual regression gate (Spec 0380 R2, ADR 0409 D2)."""
from __future__ import annotations

import argparse
import json
import pathlib
import struct
import sys
import zlib
from dataclasses import dataclass

PNG_SIG = b"\x89PNG\r\n\x1a\n"
SSIM_C1 = (0.01 * 255.0) ** 2
SSIM_C2 = (0.03 * 255.0) ** 2


@dataclass(frozen=True)
class RgbImage:
    width: int
    height: int
    rgb: bytes


def _paeth(a: int, b: int, c: int) -> int:
    p = a + b - c
    pa = abs(p - a)
    pb = abs(p - b)
    pc = abs(p - c)
    if pa <= pb and pa <= pc:
        return a
    return b if pb <= pc else c


def _unfilter_scanlines(raw: bytes, width: int, height: int, bpp: int) -> bytearray:
    stride = width * bpp
    expected = height * (stride + 1)
    if len(raw) < expected:
        raise ValueError(f"Truncated PNG IDAT payload: got {len(raw)} bytes, expected {expected}.")
    out = bytearray(height * stride)
    prev = bytearray(stride)
    src_off = 0
    dst_off = 0
    for _ in range(height):
        flt = raw[src_off]
        src_off += 1
        row_src = raw[src_off : src_off + stride]
        src_off += stride
        if flt == 0:
            cur = bytearray(row_src)
        elif flt == 1:
            cur = bytearray(stride)
            for i in range(stride):
                left = cur[i - bpp] if i >= bpp else 0
                cur[i] = (row_src[i] + left) & 0xFF
        elif flt == 2:
            cur = bytearray((row_src[i] + prev[i]) & 0xFF for i in range(stride))
        elif flt == 3:
            cur = bytearray(stride)
            for i in range(stride):
                left = cur[i - bpp] if i >= bpp else 0
                cur[i] = (row_src[i] + ((left + prev[i]) >> 1)) & 0xFF
        elif flt == 4:
            cur = bytearray(stride)
            paeth = _paeth
            for i in range(stride):
                left = cur[i - bpp] if i >= bpp else 0
                up = prev[i]
                ul = prev[i - bpp] if i >= bpp else 0
                cur[i] = (row_src[i] + paeth(left, up, ul)) & 0xFF
        else:
            raise ValueError(f"Unsupported PNG scanline filter type: {flt}.")
        out[dst_off : dst_off + stride] = cur
        dst_off += stride
        prev = cur
    return out


def read_png_rgb(path: pathlib.Path) -> RgbImage:
    """Decode an 8-bit non-interlaced PNG (Gray/GrayA/RGB/RGBA) into tightly packed RGB bytes."""
    data = path.read_bytes()
    if len(data) < 33 or data[:8] != PNG_SIG:
        raise ValueError(f"Not a valid PNG file: '{path}'.")
    pos = 8
    width = height = bit_depth = color_type = interlace = -1
    idat_parts: list[bytes] = []
    while pos + 12 <= len(data):
        length, ctype = struct.unpack(">I4s", data[pos : pos + 8])
        pos += 8
        chunk = data[pos : pos + length]
        pos += length + 4  # Skip trailing CRC (validated via zlib & bounds).
        if ctype == b"IHDR":
            width, height, bit_depth, color_type, comp, flt, interlace = struct.unpack(">IIBBBBB", chunk)
            if comp != 0 or flt != 0:
                raise ValueError(f"Unsupported PNG compression/filter method in '{path}'.")
        elif ctype == b"IDAT":
            idat_parts.append(chunk)
        elif ctype == b"IEND":
            break
    if width <= 0 or height <= 0:
        raise ValueError(f"Missing or invalid IHDR in '{path}'.")
    if bit_depth != 8 or interlace != 0:
        raise ValueError(f"Only 8-bit non-interlaced PNGs are supported (got depth={bit_depth}, interlace={interlace}).")

    bpp_map = {0: 1, 2: 3, 4: 2, 6: 4}
    if color_type not in bpp_map:
        raise ValueError(f"Unsupported PNG color_type {color_type} in '{path}'.")
    bpp = bpp_map[color_type]
    raw = zlib.decompress(b"".join(idat_parts))
    pixels = _unfilter_scanlines(raw, width, height, bpp)

    if color_type == 2:
        return RgbImage(width, height, bytes(pixels))
    if color_type == 6:
        # Strip alpha channel via C-level slice assignment into RGB buffer.
        rgb = bytearray(width * height * 3)
        rgb[0::3] = pixels[0::4]
        rgb[1::3] = pixels[1::4]
        rgb[2::3] = pixels[2::4]
        return RgbImage(width, height, bytes(rgb))
    if color_type == 0:
        rgb = bytearray(width * height * 3)
        rgb[0::3] = pixels
        rgb[1::3] = pixels
        rgb[2::3] = pixels
        return RgbImage(width, height, bytes(rgb))
    # color_type == 4 (Gray + Alpha)
    gray = pixels[0::2]
    rgb = bytearray(width * height * 3)
    rgb[0::3] = gray
    rgb[1::3] = gray
    rgb[2::3] = gray
    return RgbImage(width, height, bytes(rgb))


def _png_chunk(ctype: bytes, payload: bytes) -> bytes:
    crc = zlib.crc32(ctype + payload) & 0xFFFFFFFF
    return struct.pack(">I4s", len(payload), ctype) + payload + struct.pack(">I", crc)


def write_png_rgb(path: pathlib.Path, width: int, height: int, rgb: bytes) -> None:
    """Write tightly packed 8-bit RGB bytes as a standard PNG (filter type 0)."""
    stride = width * 3
    if len(rgb) != stride * height:
        raise ValueError(f"RGB buffer size mismatch: got {len(rgb)}, expected {stride * height}.")
    raw = bytearray(height * (stride + 1))
    mv = memoryview(rgb)
    for y in range(height):
        dst = y * (stride + 1)
        raw[dst] = 0
        raw[dst + 1 : dst + 1 + stride] = mv[y * stride : (y + 1) * stride]
    ihdr = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    idat = zlib.compress(bytes(raw), level=1)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(PNG_SIG + _png_chunk(b"IHDR", ihdr) + _png_chunk(b"IDAT", idat) + _png_chunk(b"IEND", b""))


def compute_metrics(img_a: RgbImage, img_b: RgbImage, window_size: int = 8, diff_gain: int = 8) -> tuple[dict, bytes]:
    """Compute exact 8x8 block luminance SSIM, per-channel RGB MAE, and amplified RGB diff bytes."""
    if img_a.width != img_b.width or img_a.height != img_b.height:
        raise ValueError(f"Dimension mismatch: baseline {img_a.width}x{img_a.height} vs candidate {img_b.width}x{img_b.height}.")
    w, h = img_a.width, img_a.height
    n_pix = w * h
    a, b = img_a.rgb, img_b.rgb

    # Fast exact path when decoded RGB bytes are identical (zero approximation).
    if a == b:
        metrics = {
            "width": w,
            "height": h,
            "luminanceSsim": 1.0,
            "maeR255": 0.0,
            "maeG255": 0.0,
            "maeB255": 0.0,
            "maxChannelMae255": 0.0,
            "maxChannelMae": 0.0,
            "identicalPixels": True,
        }
        return metrics, bytes(n_pix * 3)

    sum_r = sum_g = sum_b = 0
    lum_a = [0.0] * n_pix
    lum_b = [0.0] * n_pix
    diff = bytearray(n_pix * 3)
    for i in range(n_pix):
        off = i * 3
        ar, ag, ab = a[off], a[off + 1], a[off + 2]
        br, bg, bb = b[off], b[off + 1], b[off + 2]
        dr = ar - br if ar >= br else br - ar
        dg = ag - bg if ag >= bg else bg - ag
        db = ab - bb if ab >= bb else bb - ab
        sum_r += dr
        sum_g += dg
        sum_b += db
        diff[off] = 255 if dr * diff_gain > 255 else dr * diff_gain
        diff[off + 1] = 255 if dg * diff_gain > 255 else dg * diff_gain
        diff[off + 2] = 255 if db * diff_gain > 255 else db * diff_gain
        lum_a[i] = 0.299 * ar + 0.587 * ag + 0.114 * ab
        lum_b[i] = 0.299 * br + 0.587 * bg + 0.114 * bb

    mae_r = sum_r / n_pix
    mae_g = sum_g / n_pix
    mae_b = sum_b / n_pix
    max_mae_255 = max(mae_r, mae_g, mae_b)

    # Non-overlapping block luminance SSIM (standard Wang et al. constants C1/C2 on 0..255 luma).
    ws = max(1, min(window_size, w, h))
    ssim_sum = 0.0
    blocks = 0
    for by in range(0, h, ws):
        ye = min(h, by + ws)
        for bx in range(0, w, ws):
            xe = min(w, bx + ws)
            cnt = (ye - by) * (xe - bx)
            sa = sb = sa2 = sb2 = sab = 0.0
            for y in range(by, ye):
                row_base = y * w
                for x in range(bx, xe):
                    idx = row_base + x
                    va = lum_a[idx]
                    vb = lum_b[idx]
                    sa += va
                    sb += vb
                    sa2 += va * va
                    sb2 += vb * vb
                    sab += va * vb
            ma = sa / cnt
            mb = sb / cnt
            va_var = max(0.0, (sa2 / cnt) - ma * ma)
            vb_var = max(0.0, (sb2 / cnt) - mb * mb)
            cov = (sab / cnt) - ma * mb
            num = (2.0 * ma * mb + SSIM_C1) * (2.0 * cov + SSIM_C2)
            den = (ma * ma + mb * mb + SSIM_C1) * (va_var + vb_var + SSIM_C2)
            ssim_sum += num / den if den > 0.0 else 1.0
            blocks += 1

    mean_ssim = ssim_sum / blocks if blocks > 0 else 1.0
    metrics = {
        "width": w,
        "height": h,
        "luminanceSsim": round(mean_ssim, 6),
        "maeR255": round(mae_r, 6),
        "maeG255": round(mae_g, 6),
        "maeB255": round(mae_b, 6),
        "maxChannelMae255": round(max_mae_255, 6),
        "maxChannelMae": round(max_mae_255 / 255.0, 8),
        "identicalPixels": False,
    }
    return metrics, bytes(diff)


def compare_frame_pairs(
    pairs: list[tuple[int, pathlib.Path, pathlib.Path]],
    min_ssim: float,
    max_mae_255: float,
    min_ticks: int,
    window_size: int = 8,
    diff_dir: pathlib.Path | None = None,
    diff_gain: int = 8,
    expected_ticks: list[int] | None = None,
) -> dict:
    """Compare ordered (tick, baseline_png, candidate_png) pairs and return atlantis.visual_parity_report/1 (Spec 0380 / 0384 m2)."""
    frames: list[dict] = []
    errors: list[str] = []
    if len(pairs) < min_ticks:
        errors.append(f"Insufficient captured ticks: got {len(pairs)}, required >= {min_ticks}.")

    # Enforce unique ticks, expected tick set, distinct resolved PNG paths per tick, and uniform resolution (m2).
    seen_ticks: set[int] = set()
    dup_ticks: list[int] = []
    seen_base_paths: set[str] = set()
    seen_cand_paths: set[str] = set()
    for tick, base_path, cand_path in pairs:
        if tick in seen_ticks:
            dup_ticks.append(tick)
        else:
            seen_ticks.add(tick)
        b_key = str(base_path.resolve())
        c_key = str(cand_path.resolve())
        if b_key in seen_base_paths:
            errors.append(f"Tick {tick}: duplicate baseline PNG path '{base_path}' reused across multiple ticks.")
        else:
            seen_base_paths.add(b_key)
        if c_key in seen_cand_paths:
            errors.append(f"Tick {tick}: duplicate candidate PNG path '{cand_path}' reused across multiple ticks.")
        else:
            seen_cand_paths.add(c_key)
    if dup_ticks:
        errors.append(f"Duplicate tick IDs in capture pairs: {sorted(set(dup_ticks))}.")
    if expected_ticks is not None:
        exp_set = set(expected_ticks)
        if len(exp_set) != len(expected_ticks):
            errors.append("Expected tick list contains duplicate entries.")
        missing_ticks = sorted(exp_set - seen_ticks)
        extra_ticks = sorted(seen_ticks - exp_set)
        if missing_ticks:
            errors.append(f"Missing expected capture ticks: {missing_ticks}.")
        if extra_ticks:
            errors.append(f"Unexpected extra capture ticks: {extra_ticks}.")

    worst_ssim: float | None = None
    worst_mae_255: float | None = None
    worst_tick: int | None = None
    expected_res: tuple[int, int] | None = None
    for tick, base_path, cand_path in pairs:
        entry: dict = {
            "tick": tick,
            "baselinePng": str(base_path),
            "candidatePng": str(cand_path),
            "diffPng": None,
            "ok": False,
        }
        if not base_path.exists():
            msg = f"Tick {tick}: missing baseline PNG '{base_path}'."
            entry["error"] = msg
            errors.append(msg)
            frames.append(entry)
            continue
        if not cand_path.exists():
            msg = f"Tick {tick}: missing candidate PNG '{cand_path}'."
            entry["error"] = msg
            errors.append(msg)
            frames.append(entry)
            continue
        try:
            img_a = read_png_rgb(base_path)
            img_b = read_png_rgb(cand_path)
            if expected_res is None:
                expected_res = (img_a.width, img_a.height)
            elif (img_a.width, img_a.height) != expected_res:
                raise ValueError(f"Resolution changed from {expected_res[0]}x{expected_res[1]} to {img_a.width}x{img_a.height}.")
            m, diff_bytes = compute_metrics(img_a, img_b, window_size=window_size, diff_gain=diff_gain)
            entry.update(m)
            if diff_dir is not None:
                dp = diff_dir / f"diff_tick_{tick}.png"
                write_png_rgb(dp, img_a.width, img_a.height, diff_bytes)
                entry["diffPng"] = str(dp)
            frame_ok = m["luminanceSsim"] >= min_ssim and m["maxChannelMae255"] <= max_mae_255
            entry["ok"] = frame_ok
            if (
                worst_ssim is None
                or m["luminanceSsim"] < worst_ssim
                or (m["luminanceSsim"] == worst_ssim and m["maxChannelMae255"] >= (worst_mae_255 or 0.0))
            ):
                worst_ssim = m["luminanceSsim"]
                worst_mae_255 = m["maxChannelMae255"]
                worst_tick = tick
            if not frame_ok:
                errors.append(
                    f"Tick {tick}: visual gate failed (SSIM={m['luminanceSsim']:.6f} < {min_ssim} or MAE255={m['maxChannelMae255']:.4f} > {max_mae_255})."
                )
        except Exception as exc:
            msg = f"Tick {tick}: decode/compare error: {exc}"
            entry["error"] = msg
            errors.append(msg)
        frames.append(entry)

    passed = len(errors) == 0 and len(frames) >= min_ticks and all(f.get("ok") for f in frames)
    return {
        "schema": "atlantis.visual_parity_report/1",
        "verdict": "PASS" if passed else "FAIL",
        "ok": passed,
        "thresholds": {
            "minSsim": min_ssim,
            "maxChannelMae255": max_mae_255,
            "maxChannelMae": round(max_mae_255 / 255.0, 8),
            "minCaptureTicks": min_ticks,
            "ssimWindowSize": window_size,
        },
        "comparedFrames": len(frames),
        "passedFrames": sum(1 for f in frames if f.get("ok")),
        "worstTick": worst_tick,
        "worstSsim": round(worst_ssim, 6) if worst_ssim is not None else None,
        "worstChannelMae255": round(worst_mae_255, 6) if worst_mae_255 is not None else None,
        "errors": errors,
        "frames": frames,
    }


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Pure-stdlib PNG luminance SSIM & RGB MAE visual regression gate (Spec 0380).")
    ap.add_argument("--config", default="", help="Optional p3_config.json path supplying default thresholds and ticks.")
    ap.add_argument("--baseline-png", default="", help="Single baseline PNG (pair mode).")
    ap.add_argument("--candidate-png", default="", help="Single candidate PNG (pair mode).")
    ap.add_argument("--diff-out", default="", help="Optional amplified diff PNG path (pair mode).")
    ap.add_argument("--baseline-dir", default="", help="Baseline PNG directory (tick-set mode).")
    ap.add_argument("--candidate-dir", default="", help="Candidate PNG directory (tick-set mode).")
    ap.add_argument("--ticks", default="", help="Comma-separated tick list (overrides config captureTicks).")
    ap.add_argument("--pattern", default="tick_{tick}.png", help="Filename pattern inside baseline/candidate dirs.")
    ap.add_argument("--diff-dir", default="", help="Directory to write per-tick amplified diff PNGs.")
    ap.add_argument("--min-ssim", type=float, default=None)
    ap.add_argument("--max-mae-255", type=float, default=None)
    ap.add_argument("--min-ticks", type=int, default=None)
    ap.add_argument("--window-size", type=int, default=None)
    ap.add_argument("--out", default="", help="Optional output JSON report path.")
    args = ap.parse_args(argv)

    cfg_vis: dict = {}
    cfg_ticks: list[int] = []
    if args.config:
        cfg_path = pathlib.Path(args.config)
        if not cfg_path.exists():
            print(json.dumps({"ok": False, "error": f"Config not found: '{cfg_path}'."}), file=sys.stderr)
            return 2
        cfg = json.loads(cfg_path.read_text(encoding="utf-8"))
        cfg_vis = cfg.get("visualGate", {})
        cfg_ticks = [int(t) for t in cfg.get("captureTicks", [])]

    min_ssim = args.min_ssim if args.min_ssim is not None else float(cfg_vis.get("n0VsN1MinSsim", 0.99))
    max_mae_255 = args.max_mae_255 if args.max_mae_255 is not None else float(cfg_vis.get("n0VsN1MaxChannelMae255", 2.0))
    window_size = args.window_size if args.window_size is not None else int(cfg_vis.get("ssimWindowSize", 8))
    diff_gain = int(cfg_vis.get("diffAmplifyGain", 8))

    if args.baseline_png or args.candidate_png:
        if not (args.baseline_png and args.candidate_png):
            print("Pair mode requires both --baseline-png and --candidate-png.", file=sys.stderr)
            return 2
        base_p = pathlib.Path(args.baseline_png)
        cand_p = pathlib.Path(args.candidate_png)
        diff_dir = pathlib.Path(args.diff_out).parent if args.diff_out else None
        report = compare_frame_pairs([(0, base_p, cand_p)], min_ssim, max_mae_255, min_ticks=1, window_size=window_size, diff_dir=diff_dir, diff_gain=diff_gain)
        if args.diff_out and report["frames"] and report["frames"][0].get("diffPng"):
            gen = pathlib.Path(report["frames"][0]["diffPng"])
            dst = pathlib.Path(args.diff_out)
            if gen.resolve() != dst.resolve():
                gen.replace(dst)
                report["frames"][0]["diffPng"] = str(dst)
    elif args.baseline_dir and args.candidate_dir:
        ticks = [int(x.strip()) for x in args.ticks.split(",") if x.strip()] if args.ticks else cfg_ticks
        if not ticks:
            print("Directory mode requires --ticks or --config with captureTicks.", file=sys.stderr)
            return 2
        min_ticks = args.min_ticks if args.min_ticks is not None else int(cfg_vis.get("minCaptureTicks", len(ticks)))
        bdir, cdir = pathlib.Path(args.baseline_dir), pathlib.Path(args.candidate_dir)
        pairs = [(t, bdir / args.pattern.format(tick=t), cdir / args.pattern.format(tick=t)) for t in ticks]
        diff_dir = pathlib.Path(args.diff_dir) if args.diff_dir else None
        report = compare_frame_pairs(pairs, min_ssim, max_mae_255, min_ticks=min_ticks, window_size=window_size, diff_dir=diff_dir, diff_gain=diff_gain, expected_ticks=ticks)
    else:
        print("Specify either (--baseline-png & --candidate-png) or (--baseline-dir & --candidate-dir).", file=sys.stderr)
        return 2

    text = json.dumps(report, indent=2) + "\n"
    if args.out:
        op = pathlib.Path(args.out)
        op.parent.mkdir(parents=True, exist_ok=True)
        op.write_text(text, encoding="utf-8")
    print(text)
    return 0 if report["ok"] else 1


if __name__ == "__main__":
    sys.exit(main())
