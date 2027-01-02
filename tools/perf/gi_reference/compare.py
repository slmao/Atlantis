#!/usr/bin/env python3
"""Spec 0369/0371/0374 / ADR 0401/0404: Stdlib validator & linear HDR comparator (atlantis.gi_compare/1)."""
from __future__ import annotations

import argparse
import array
import datetime
import hashlib
import json
import math
import os
import pathlib
import re
import struct
import sys
import time
from typing import Any

CAPTURE_SCHEMA = "atlantis.gi_capture/1"
COMPARE_SCHEMA = "atlantis.gi_compare/1"
RUN_MANIFEST_SCHEMA = "atlantis.gi_run_manifest/1"
SEMANTIC_DIFFUSE = "diffuse_indirect_outgoing"
SEMANTIC_SURFEL_WEIGHTED = "surfel_weighted_contribution"
VARIANT_ORDER = ["W-DDA", "W-ROMA", "S-ROMA", "S-ADAPT", "S-DDA"]
VALID_DIRECT_MODES = {"analytic", "cornell-grid4", "area-mc"}
PLACEHOLDER_GPU_NAMES = {"", "vulkan_device", "unknown"}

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

FULL_CAPTURE_FRAMES = [1, 4, 8, 16, 25, 26, 27, 28, 29, 30, 31, 32]
TRAILING_FRAMES = [25, 26, 27, 28, 29, 30, 31, 32]
T90_POST_STEP_FRAMES = list(range(17, 51))

SMOKE_EXPECTED: dict[str, Any] = {
    "cases": {
        ("cornell", "front"): {
            "seeds": 1,
            "alignment": True,
            "variants": {
                "W-ROMA": {"frames": [8], "diagnostics": True},
                "S-ADAPT": {"frames": [8], "diagnostics": True},
            },
        },
    },
    "controls": {
        ("zero_light", "cornell_black_smoke", "front", "W-ROMA"),
    },
    "t90": set(),
    "extra_checks": ["bvh_smoke_crosscheck", "corrupt_capture_check"],
}

FULL_EXPECTED: dict[str, Any] = {
    "cases": {
        ("cornell", "front"): {
            "seeds": 2,
            "alignment": True,
            "variants": {v: {"frames": FULL_CAPTURE_FRAMES, "diagnostics": True} for v in ("W-DDA", "W-ROMA", "S-ROMA", "S-ADAPT")},
        },
        ("cornell", "offscreen_red"): {
            "seeds": 2,
            "alignment": True,
            "variants": {v: {"frames": FULL_CAPTURE_FRAMES, "diagnostics": True} for v in ("W-DDA", "W-ROMA", "S-ROMA", "S-ADAPT")},
        },
        ("cornell_partition", "front"): {
            "seeds": 2,
            "alignment": True,
            "variants": {v: {"frames": FULL_CAPTURE_FRAMES, "diagnostics": True} for v in ("W-DDA", "W-ROMA", "S-ROMA", "S-ADAPT")},
        },
        ("mesh_room", "front"): {
            "seeds": 2,
            "alignment": True,
            "variants": {v: {"frames": FULL_CAPTURE_FRAMES, "diagnostics": True} for v in ("W-DDA", "W-ROMA", "S-ROMA", "S-ADAPT")},
        },
        ("pbr_material_demo", "active"): {
            "seeds": 2,
            "alignment": True,
            "variants": {v: {"frames": FULL_CAPTURE_FRAMES, "diagnostics": True} for v in ("W-DDA", "W-ROMA", "S-ROMA", "S-ADAPT")},
        },
    },
    "controls": {
        ("zero_light", "cornell_light0", "front", "W-ROMA"),
        ("light_scale_2x", "cornell_light2", "front", "W-ROMA"),
        ("constant_field", "cornell_const_field", "front", "W-ROMA"),
    },
    "t90": {
        ("cornell_light_step", "front", "S-ADAPT"),
    },
    "extra_checks": [],
}


def is_strict_bool(v: Any) -> bool:
    return type(v) is bool


def is_strict_int(v: Any) -> bool:
    return type(v) is int


def safe_float(v: Any) -> float | None:
    if type(v) not in (int, float):
        return None
    try:
        f = float(v)
    except (OverflowError, ValueError, TypeError):
        return None
    return f if math.isfinite(f) else None


def is_strict_num(v: Any) -> bool:
    return safe_float(v) is not None


def is_nonempty_str(v: Any) -> bool:
    return isinstance(v, str) and len(v.strip()) > 0


# Approved committed baseline snapshots verified by canonical LF SHA-256 (Spec 0387/0389 R2, refreshed Spec 0395).
APPROVED_BASELINES: dict[str, dict[str, Any]] = {
    "amd-radeon-rx-7900-xt-win-x64-release.json": {
        "sha256_lf": "b2fb90aacf5c9b707a713ce634154cdd4c26b049f189dee1dd92962420835e0a",
        "bytes_lf": 208298,
        "revision": "85391916",
        "gpu_name": "AMD Radeon RX 7900 XT",
        "driver_info": "2.0.424 (0x008001a8)",
        "platform": "win-x64",
        "build_config": "Release",
    },
}

RUN_IDENTITY_KEYS: tuple[str, ...] = (
    "gpu_name",
    "driver_info",
    "platform",
    "build_config",
    "compiler",
    "backend",
    "git_sha",
)

SEQ_INVARIANT_KEYS: tuple[str, ...] = (
    "variant",
    "total_frames",
    "light_sequence",
    "reset_policy",
    "diffuse_gi_mode",
    "use_surface_cache",
    "trace_mode",
    "surfel_enabled",
    "screen_probe_enabled",
    "surfel_cosine_supplement",
    "surfel_capacity",
    "roma_resolution",
    "staggered_stride",
    "multi_bounce_beta",
    "probe_dims",
    "probe_spacing",
    "volume_half_extents",
    "voxel_size_xyz",
    "light_shadow_pairing",
    *RUN_IDENTITY_KEYS,
)

GRID_KEYS: tuple[str, ...] = (
    "roma_resolution",
    "probe_dims",
    "probe_spacing",
    "volume_half_extents",
    "voxel_size_xyz",
)

_DRIVE_PATH_RE = re.compile(r"(?:^|[\s\"'(=])[A-Za-z]:[/\\]")
_POSIX_ABS_RE = re.compile(r"(?:^|[\s\"'(=])/(?:home|Users|tmp|var|etc|root|opt|mnt|Volumes)/")
_PATH_FIELD_KEYS = {"gpu_dir", "alignment_dir", "ref_dirs", "gpu_frame_dirs", "artifacts"}


def write_text_atomic(path: pathlib.Path, text: str) -> None:
    """Publishes text atomically on the same filesystem via temp file + os.replace (Spec 0389 R3)."""
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.parent / f".{path.name}.tmp.{os.getpid()}.{time.time_ns()}"
    try:
        with open(tmp, "w", encoding="utf-8", newline="\n") as fh:
            fh.write(text)
            fh.flush()
            os.fsync(fh.fileno())
        os.replace(tmp, path)
    finally:
        if tmp.exists():
            try:
                tmp.unlink()
            except OSError:
                pass


def canonical_lf_sha256(path: pathlib.Path) -> tuple[str, int]:
    """Computes SHA-256 over canonical LF bytes so CRLF Windows checkouts match Linux CI."""
    norm = path.read_bytes().replace(b"\r\n", b"\n")
    return hashlib.sha256(norm).hexdigest(), len(norm)


def verify_approved_baseline_file(path: pathlib.Path) -> tuple[bool, list[str], dict[str, Any] | None]:
    """Verifies canonical LF digest when path matches an approved committed snapshot."""
    spec = APPROVED_BASELINES.get(path.name)
    if spec is None:
        return False, [], None
    try:
        digest, nbytes = canonical_lf_sha256(path)
    except OSError as exc:
        return False, [f"Failed reading approved baseline {path.name}: {exc}"], spec
    errs: list[str] = []
    if digest != spec["sha256_lf"] or nbytes != spec["bytes_lf"]:
        errs.append(
            f"Approved baseline {path.name} integrity mismatch: got sha256={digest} ({nbytes} B), "
            f"expected sha256={spec['sha256_lf']} ({spec['bytes_lf']} B)"
        )
    return (len(errs) == 0), errs, spec


def find_unsafe_paths(
    obj: Any, prefix: str = "", in_path_ctx: bool = False, *, reject_parent_escape: bool = True
) -> list[str]:
    """Recursively flags host absolute paths, UNC paths, and (on formal baselines) parent-escaping relative paths."""
    hits: list[str] = []
    if isinstance(obj, dict):
        for k, v in obj.items():
            ks = str(k)
            child_ctx = in_path_ctx or (ks in _PATH_FIELD_KEYS)
            hits.extend(
                find_unsafe_paths(
                    v, f"{prefix}.{ks}" if prefix else ks, child_ctx, reject_parent_escape=reject_parent_escape
                )
            )
    elif isinstance(obj, list):
        for idx, item in enumerate(obj):
            hits.extend(
                find_unsafe_paths(item, f"{prefix}[{idx}]", in_path_ctx, reject_parent_escape=reject_parent_escape)
            )
    elif isinstance(obj, str):
        if _DRIVE_PATH_RE.search(obj) or obj.startswith("\\\\") or _POSIX_ABS_RE.search(obj):
            hits.append(f"{prefix}: host absolute/UNC path '{obj}'")
        elif in_path_ctx:
            norm = obj.replace("\\", "/")
            if norm.startswith("/") or (reject_parent_escape and ".." in pathlib.PurePosixPath(norm).parts):
                hits.append(f"{prefix}: absolute or escaping artifact path '{obj}'")
    return hits


def load_json_strict(path: pathlib.Path) -> tuple[Any | None, str | None]:
    """Parses JSON rejecting duplicate object keys and NaN/Infinity tokens."""
    def no_dups(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
        out: dict[str, Any] = {}
        for k, v in pairs:
            if k in out:
                raise ValueError(f"Duplicate JSON key '{k}'")
            out[k] = v
        return out

    def reject_const(tok: str) -> Any:
        raise ValueError(f"Non-standard JSON constant '{tok}'")

    try:
        text = path.read_text(encoding="utf-8")
        return json.loads(text, object_pairs_hook=no_dups, parse_constant=reject_const), None
    except Exception as exc:
        return None, f"Invalid JSON in {path}: {exc}"


def fnv1a64_hex(data: bytes) -> str:
    h = 14695981039346656037
    prime = 1099511628211
    mask64 = 0xFFFFFFFFFFFFFFFF
    for b in data:
        h = ((h ^ b) * prime) & mask64
    return f"{h:016x}"


def recompute_input_id(manifest: dict[str, Any]) -> tuple[str | None, str | None]:
    """Recomputes canonical C++ FNV-1a 64 input_id bit-for-bit from manifest['input'] (ADR 0404 D2 / P1-4)."""
    schema = manifest.get("schema")
    inp = manifest.get("input")
    if not isinstance(schema, str) or not isinstance(inp, dict):
        return None, "Manifest missing schema or input object"

    buf = bytearray()

    def add_str(val: Any, label: str) -> str | None:
        if not isinstance(val, str):
            return f"input.{label} must be string"
        raw = val.encode("utf-8")
        buf.extend(struct.pack("<Q", len(raw)))
        buf.extend(raw)
        return None

    def add_i32(val: Any, label: str) -> str | None:
        if not is_strict_int(val) or val < -(1 << 31) or val >= (1 << 31):
            return f"input.{label} must be int32"
        buf.extend(struct.pack("<i", val))
        return None

    def add_u32(val: int) -> None:
        buf.extend(struct.pack("<I", val))

    def add_f32(val: Any, label: str) -> str | None:
        if not is_strict_num(val):
            return f"input.{label} must be finite float"
        f = float(val)
        if f == 0.0:
            f = 0.0
        buf.extend(struct.pack("<f", f))
        return None

    def add_f64(val: Any, label: str) -> str | None:
        if not is_strict_num(val):
            return f"input.{label} must be finite double"
        d = float(val)
        if d == 0.0:
            d = 0.0
        buf.extend(struct.pack("<d", d))
        return None

    def add_vec(val: Any, count: int, fmt: str, label: str) -> str | None:
        if not isinstance(val, list) or len(val) != count:
            return f"input.{label} must be list of {count} numbers"
        fn = add_f32 if fmt == "f" else add_f64
        for idx, item in enumerate(val):
            err = fn(item, f"{label}[{idx}]")
            if err:
                return err
        return None

    for err in (
        add_str(schema, "schema"),
        add_str(inp.get("case"), "case"),
        add_str(inp.get("camera"), "camera"),
        add_i32(inp.get("width"), "width"),
        add_i32(inp.get("height"), "height"),
        add_vec(inp.get("view_matrix"), 16, "f", "view_matrix"),
        add_vec(inp.get("projection_matrix"), 16, "f", "projection_matrix"),
        add_f64(inp.get("near_z"), "near_z"),
        add_f64(inp.get("far_z"), "far_z"),
    ):
        if err:
            return None, err

    for skey in (
        "units",
        "pixel_center",
        "color_space",
        "channel_layout",
        "material_policy",
        "normal_policy",
        "integrator_model",
        "direct_light_policy",
        "geometry_digest",
    ):
        err = add_str(inp.get(skey), skey)
        if err:
            return None, err

    for dkey in ("light_scale", "partition_thickness"):
        err = add_f64(inp.get(dkey), dkey)
        if err:
            return None, err

    lights = inp.get("lights")
    if not isinstance(lights, list):
        return None, "input.lights must be a list"

    areas: list[dict[str, Any]] = []
    dirs: list[dict[str, Any]] = []
    points: list[dict[str, Any]] = []
    for idx, l in enumerate(lights):
        if not isinstance(l, dict):
            return None, f"input.lights[{idx}] must be an object"
        ltype = l.get("type")
        if ltype == "rect_area":
            areas.append(l)
        elif ltype == "directional":
            dirs.append(l)
        elif ltype == "point":
            points.append(l)
        else:
            return None, f"input.lights[{idx}] has unknown type '{ltype}'"

    add_u32(len(areas))
    for idx, l in enumerate(areas):
        for vkey in ("center", "u", "v", "normal"):
            err = add_vec(l.get(vkey), 3, "d", f"lights.rect_area[{idx}].{vkey}")
            if err:
                return None, err
        for dkey in ("half_u", "half_v"):
            err = add_f64(l.get(dkey), f"lights.rect_area[{idx}].{dkey}")
            if err:
                return None, err
        err = add_vec(l.get("radiance"), 3, "d", f"lights.rect_area[{idx}].radiance")
        if err:
            return None, err
        err = add_f64(l.get("range"), f"lights.rect_area[{idx}].range")
        if err:
            return None, err
        ts = l.get("two_sided")
        if not is_strict_bool(ts):
            return None, f"lights.rect_area[{idx}].two_sided must be bool"
        add_u32(1 if ts else 0)

    if dirs or points:
        add_u32(len(dirs))
        for idx, dl in enumerate(dirs):
            for vkey in ("direction", "color"):
                err = add_vec(dl.get(vkey), 3, "d", f"lights.directional[{idx}].{vkey}")
                if err:
                    return None, err
            err = add_f64(dl.get("intensity"), f"lights.directional[{idx}].intensity")
            if err:
                return None, err
        add_u32(len(points))
        for idx, pl in enumerate(points):
            err = add_vec(pl.get("position"), 3, "d", f"lights.point[{idx}].position")
            if err:
                return None, err
            err = add_f64(pl.get("range"), f"lights.point[{idx}].range")
            if err:
                return None, err
            err = add_vec(pl.get("color"), 3, "d", f"lights.point[{idx}].color")
            if err:
                return None, err
            err = add_f64(pl.get("intensity"), f"lights.point[{idx}].intensity")
            if err:
                return None, err

    return fnv1a64_hex(bytes(buf)), None


def canonical_input_comparable(inp: dict[str, Any]) -> dict[str, Any]:
    return {k: v for k, v in inp.items() if k != "region_ids"}


def has_active_lights(inp: dict[str, Any]) -> bool:
    lights = inp.get("lights")
    if not isinstance(lights, list):
        return False
    for l in lights:
        if not isinstance(l, dict):
            continue
        t = l.get("type")
        if t == "rect_area":
            rad = l.get("radiance")
            if isinstance(rad, list) and len(rad) == 3 and any(is_strict_num(c) and float(c) > 0.0 for c in rad):
                return True
        elif t in ("directional", "point"):
            inten = l.get("intensity")
            col = l.get("color")
            if is_strict_num(inten) and float(inten) > 0.0 and isinstance(col, list) and len(col) == 3:
                if any(is_strict_num(c) and float(c) > 0.0 for c in col):
                    return True
    return False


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
    m, jerr = load_json_strict(mpath)
    if jerr or not isinstance(m, dict):
        return {}, [jerr or f"Manifest root is not an object in {mpath}"]
    if m.get("schema") != CAPTURE_SCHEMA:
        errors.append(f"Unsupported schema '{m.get('schema')}' in {mpath}")
    if not is_nonempty_str(m.get("input_id")):
        errors.append(f"Missing or invalid input_id in {mpath}")
    if not isinstance(m.get("input"), dict):
        errors.append(f"Missing or invalid input object in {mpath}")
    if not isinstance(m.get("generation"), dict):
        errors.append(f"Missing or invalid generation object in {mpath}")
    if not isinstance(m.get("files"), list) or not m["files"]:
        errors.append(f"Missing or empty files ledger in {mpath}")
    if not errors:
        recomputed, rerr = recompute_input_id(m)
        if rerr:
            errors.append(f"{mpath}: invalid canonical input ({rerr})")
        elif recomputed != m["input_id"]:
            errors.append(f"{mpath}: input_id mismatch (stored={m['input_id']}, recomputed={recomputed})")
    return m, errors


def verify_all_manifest_files(dir_path: pathlib.Path, manifest: dict[str, Any]) -> list[str]:
    """Verifies existence, byte size, digest, completeness, and finiteness of EVERY file in manifest['files'] (P1-4)."""
    errors: list[str] = []
    inp = manifest.get("input", {})
    w = inp.get("width")
    h = inp.get("height")
    if not is_strict_int(w) or not is_strict_int(h) or w <= 0 or h <= 0:
        return [f"Invalid dimensions {w}x{h} in {dir_path}"]
    files = manifest.get("files")
    if not isinstance(files, list) or not files:
        return [f"Missing files ledger in {dir_path}"]

    seen: set[str] = set()
    for idx, fe in enumerate(files):
        if not isinstance(fe, dict):
            errors.append(f"{dir_path}: manifest.files[{idx}] is not an object")
            continue
        name = fe.get("name")
        dtype = fe.get("dtype")
        channels = fe.get("channels")
        fbytes = fe.get("bytes")
        digest = fe.get("fnv1a64")
        complete = fe.get("complete")
        if not is_nonempty_str(name) or "/" in name or "\\" in name or ".." in name:
            errors.append(f"{dir_path}: invalid file name '{name}' at files[{idx}]")
            continue
        if name in seen:
            errors.append(f"{dir_path}: duplicate file entry '{name}' in manifest")
            continue
        seen.add(name)
        if complete is not True:
            errors.append(f"{dir_path}: file '{name}' marked incomplete")
            continue
        if dtype not in ("f32", "i32", "u8") or not is_strict_int(channels) or channels <= 0:
            errors.append(f"{dir_path}: invalid dtype/channels for '{name}'")
            continue
        itemsize = {"f32": 4, "i32": 4, "u8": 1}[dtype]
        expected_bytes = w * h * channels * itemsize
        if not is_strict_int(fbytes) or fbytes != expected_bytes:
            errors.append(f"{dir_path}: manifest bytes mismatch for '{name}': manifest={fbytes} expected={expected_bytes}")
            continue
        fpath = dir_path / name
        if not fpath.is_file():
            errors.append(f"{dir_path}: missing binary file '{name}' listed in manifest")
            continue
        raw = fpath.read_bytes()
        if len(raw) != expected_bytes:
            errors.append(f"{fpath}: byte size mismatch actual={len(raw)} expected={expected_bytes}")
            continue
        actual_hash = fnv1a64_hex(raw)
        if digest != actual_hash:
            errors.append(f"{fpath}: digest mismatch actual={actual_hash} manifest={digest}")
            continue
        if dtype == "f32":
            arr = array.array("f")
            arr.frombytes(raw)
            if sys.byteorder != "little":
                arr.byteswap()
            for j, val in enumerate(arr):
                if not math.isfinite(val):
                    errors.append(f"{fpath}: non-finite float at index {j}")
                    break
    return errors


def read_checked_array(
    dir_path: pathlib.Path,
    manifest: dict[str, Any],
    filename: str,
    expected_dtype: str,
    expected_channels: int,
    expected_semantic: str | None = None,
) -> tuple[array.array | bytes | None, list[str]]:
    errors: list[str] = []
    inp = manifest.get("input", {})
    w = inp.get("width")
    h = inp.get("height")
    if not is_strict_int(w) or not is_strict_int(h) or w <= 0 or h <= 0:
        return None, [f"Invalid dimensions {w}x{h} in {dir_path}"]

    file_entry = None
    for f in manifest.get("files", []):
        if isinstance(f, dict) and f.get("name") == filename:
            file_entry = f
            break
    if file_entry is None:
        return None, [f"File '{filename}' not listed in manifest {dir_path}"]
    if file_entry.get("complete") is not True:
        return None, [f"File '{filename}' marked incomplete in {dir_path}"]
    ch = file_entry.get("channels")
    if file_entry.get("dtype") != expected_dtype or not is_strict_int(ch) or ch != expected_channels:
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
    mb = file_entry.get("bytes")
    if len(raw) != expected_bytes or not is_strict_int(mb) or mb != expected_bytes:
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
            if is_strict_int(rid) and rid >= 0 and sid == rid:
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
    world_gi_sibling: array.array | None = None,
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
    sum_gr = sum_gg = sum_gb = 0.0
    mae_sum = 0.0
    max_abs = 0.0
    ref_max_abs = 0.0
    gpu_max_abs = 0.0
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
        ref_max_abs = max(ref_max_abs, abs(rr), abs(rg), abs(rb))
        gpu_max_abs = max(gpu_max_abs, abs(gr), abs(gg), abs(gb))
        yr = lum(rr, rg, rb)
        yg = lum(gr, gg, gb)
        yr_list.append(yr)
        sum_yr += yr
        sum_yg += yg
        sum_gr += gr
        sum_gg += gg
        sum_gb += gb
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
    if expect_lit and valid_n > 0 and ref_mean_y <= 1e-8:
        invariants.append(f"Lit scene produced black CPU reference (ref_mean_Y={ref_mean_y:.6g})")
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
            if is_strict_int(rid) and rid >= 0 and sid == rid:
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
        mixed_share_ratios: list[float] = []
        mixed_ws_vals: list[float] = []
        sibling_resid_sum = 0.0
        sibling_g_sum = 0.0
        sibling_n = 0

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
                if world_gi_sibling is not None and yg > max(0.02 * white_point, 1e-4):
                    yw = lum(
                        float(world_gi_sibling[3 * i]),
                        float(world_gi_sibling[3 * i + 1]),
                        float(world_gi_sibling[3 * i + 2]),
                    )
                    sibling_resid_sum += abs((yg - ys) - w_v * yw)
                    sibling_g_sum += yg
                    sibling_n += 1
                elif yg > max(0.02 * white_point, 1e-4):
                    if w_v <= 0.02 and 0.15 <= s_v <= 0.85:
                        pure_surfel_ratios.append(ys / yg)
                        pure_surfel_ws_vals.append(s_v)
                    elif 0.15 <= s_v <= 0.70 and w_v >= 0.15:
                        # Single-variant mixed check: normal E_s == E_w gives (ys/yg)/(ws/(ws+ww)) == 1;
                        # double-weighted ws gives ~ws (P1-5).
                        share = s_v / max(s_v + w_v, 1e-6)
                        mixed_share_ratios.append((ys / yg) / share)
                        mixed_ws_vals.append(s_v)

        if bad_w > 0:
            invariants.append(f"Weight bounds violated on {bad_w} pixels (ws/ww outside [-0.002,1.002] or sum>1.002)")
        if is_surfel_variant and expect_lit and ws_cov == 0:
            invariants.append("Surfel variant produced zero pixels with ws > 0.05")
        if exceed_n > 0 and (exceed_sum / exceed_n) > max(0.05 * white_point, 1e-4):
            invariants.append(
                f"surfel_gi exceeds total gi on weighted pixels (mean excess={exceed_sum / exceed_n:.6g}); "
                "possible double-weighted total GI"
            )
        if sibling_n >= 16 and sibling_g_sum > 1e-6:
            rel_resid = sibling_resid_sum / sibling_g_sum
            if rel_resid > 0.12:
                invariants.append(
                    f"surfel_gi violates G = surfel_gi + ww*W_world energy identity (rel residual={rel_resid:.3f}); "
                    "possible double-multiplied ws"
                )
        elif len(pure_surfel_ratios) >= 16:
            mean_ratio = sum(pure_surfel_ratios) / len(pure_surfel_ratios)
            mean_ws_ps = sum(pure_surfel_ws_vals) / len(pure_surfel_ws_vals)
            if abs(mean_ratio - 1.0) > 0.15 and abs(mean_ratio - mean_ws_ps) < 0.15:
                invariants.append(
                    f"surfel_gi appears double-multiplied by ws (mean surfel_gi/gi={mean_ratio:.3f} vs mean ws={mean_ws_ps:.3f})"
                )
        elif len(mixed_share_ratios) >= 16:
            mean_sr = sum(mixed_share_ratios) / len(mixed_share_ratios)
            mean_ws_m = sum(mixed_ws_vals) / len(mixed_ws_vals)
            if mean_sr < 0.65 and abs(mean_sr - mean_ws_m) < 0.10:
                invariants.append(
                    f"surfel_gi appears double-multiplied by ws on mixed pixels "
                    f"(normalized share ratio={mean_sr:.3f} vs mean ws={mean_ws_m:.3f})"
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
        "gpu_mean_rgb": [sum_gr / valid_n, sum_gg / valid_n, sum_gb / valid_n] if valid_n > 0 else [0.0, 0.0, 0.0],
        "ref_max_abs": ref_max_abs,
        "gpu_max_abs": gpu_max_abs,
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


def validate_variant_effective_config(
    variant: str,
    gen: dict[str, Any],
    *,
    require_active_surfels: bool = True,
    require_frozen_diag: bool = False,
) -> tuple[list[str], list[str]]:
    """Returns (data_type_errors, invariant_failures) for strict GPU generation config validation (Spec 0383/0389 R1)."""
    data_errs: list[str] = []
    inv_errs: list[str] = []

    if variant not in VARIANT_CONTRACTS:
        data_errs.append(f"Unknown GPU variant '{variant}'")
        return data_errs, inv_errs

    if not is_nonempty_str(gen.get("gpu_name")) or str(gen.get("gpu_name")).strip() in PLACEHOLDER_GPU_NAMES:
        data_errs.append(f"Invalid or placeholder gpu_name='{gen.get('gpu_name')}' (ADR 0404 requires real DeviceInfo)")

    for prov_key in ("driver_info", "build_config", "platform", "compiler", "backend", "git_sha"):
        if not is_nonempty_str(gen.get(prov_key)):
            data_errs.append(f"Missing or invalid {prov_key}={gen.get(prov_key)!r} (Spec 0389 R1 requires non-empty provenance)")

    ps = safe_float(gen.get("probe_spacing"))
    if ps is None or ps <= 0.0:
        data_errs.append(f"probe_spacing must be positive finite number, got {gen.get('probe_spacing')!r}")

    pdims = gen.get("probe_dims")
    if not (isinstance(pdims, list) and len(pdims) == 3 and all(is_strict_int(x) and x > 0 for x in pdims)):
        data_errs.append(f"probe_dims must be 3 positive ints, got {pdims!r}")

    frame = gen.get("frame")
    total_frames = gen.get("total_frames")
    if total_frames is not None:
        if not is_strict_int(total_frames) or total_frames <= 0:
            data_errs.append(f"total_frames must be positive int, got {total_frames!r}")
        elif is_strict_int(frame) and frame > total_frames:
            data_errs.append(f"frame={frame} exceeds total_frames={total_frames}")
    elif is_strict_int(frame):
        data_errs.append("Missing required total_frames on GPU capture")

    vhe_vals: list[float] | None = None
    vxyz_vals: list[float] | None = None
    for vec_key in ("volume_half_extents", "voxel_size_xyz"):
        vec_val = gen.get(vec_key)
        if vec_val is not None:
            if not (isinstance(vec_val, list) and len(vec_val) == 3):
                data_errs.append(f"{vec_key} must be 3 positive finite numbers, got {vec_val!r}")
            else:
                parsed = [safe_float(x) for x in vec_val]
                if any(x is None or x <= 0.0 for x in parsed):
                    data_errs.append(f"{vec_key} must be 3 positive finite numbers, got {vec_val!r}")
                else:
                    vals = [float(x) for x in parsed if x is not None]
                    if vec_key == "volume_half_extents":
                        vhe_vals = vals
                    else:
                        vxyz_vals = vals

    fb = gen.get("fallback_or_downgrade")
    if not is_strict_bool(fb):
        data_errs.append(f"fallback_or_downgrade must be bool, got {fb!r}")
    elif fb:
        inv_errs.append("GPU capture reported fallback_or_downgrade=true")

    usc = gen.get("use_surface_cache")
    if not is_strict_bool(usc):
        data_errs.append(f"use_surface_cache must be bool, got {usc!r}")
    elif not usc:
        inv_errs.append("use_surface_cache is false")

    spe = gen.get("screen_probe_enabled")
    if not is_strict_bool(spe):
        data_errs.append(f"screen_probe_enabled must be bool, got {spe!r}")
    elif spe:
        inv_errs.append("screen_probe_enabled is true (must be false)")

    roma = gen.get("roma_resolution")
    if not is_strict_int(roma) or roma <= 0:
        data_errs.append(f"roma_resolution must be positive int, got {roma!r}")
    else:
        if roma != 96:
            inv_errs.append(f"roma_resolution={roma} != 96")
        if vhe_vals is not None and vxyz_vals is not None:
            for axis in range(3):
                expected_h = (2.0 * vhe_vals[axis]) / float(roma)
                if abs(vxyz_vals[axis] - expected_h) > max(1e-8, 1e-6 * abs(expected_h)):
                    data_errs.append(
                        f"voxel_size_xyz[{axis}]={vxyz_vals[axis]:.8g} != 2*volume_half_extents[{axis}]/{roma}={expected_h:.8g}"
                    )

    stride = gen.get("staggered_stride")
    if not is_strict_int(stride):
        data_errs.append(f"staggered_stride must be int, got {stride!r}")
    elif stride != 1:
        inv_errs.append(f"staggered_stride={stride} != 1")

    beta = safe_float(gen.get("multi_bounce_beta"))
    if beta is None:
        data_errs.append(f"multi_bounce_beta must be finite number, got {gen.get('multi_bounce_beta')!r}")
    elif abs(beta) > 1e-6:
        inv_errs.append(f"multi_bounce_beta={beta} != 0")

    diag_mode = gen.get("diagnostics_replay")
    if diag_mode is not None and not isinstance(diag_mode, str):
        data_errs.append(f"diagnostics_replay must be str, got {type(diag_mode).__name__}")
    elif require_frozen_diag:
        if diag_mode is None:
            inv_errs.append("diagnostics frame missing diagnostics_replay='same_state_frozen'")
        elif diag_mode != "same_state_frozen":
            inv_errs.append(f"diagnostics_replay='{diag_mode}' != 'same_state_frozen'")

    contract = VARIANT_CONTRACTS[variant]
    for k, expected in contract.items():
        actual = gen.get(k)
        if type(actual) is not type(expected):
            data_errs.append(f"variant '{variant}' config field '{k}' has invalid type {type(actual).__name__} ({actual!r})")
        elif actual != expected:
            inv_errs.append(f"variant '{variant}' config mismatch: {k}={actual!r}, expected {expected!r}")

    if contract.get("surfel_enabled"):
        act = gen.get("active_surfels")
        ovf = gen.get("surfel_overflow")
        if not is_strict_int(act):
            data_errs.append(f"active_surfels must be int, got {act!r}")
        elif require_active_surfels and act <= 0:
            inv_errs.append(f"Surfel variant '{variant}' has active_surfels={act} <= 0")
        if not is_strict_int(ovf):
            data_errs.append(f"surfel_overflow must be int, got {ovf!r}")
        elif ovf != 0:
            inv_errs.append(f"Surfel variant '{variant}' has surfel_overflow={ovf} != 0")

    return data_errs, inv_errs


def compute_temporal_stats(
    frame_arrays: list[tuple[int, array.array]],
    ref_rgb: list[float] | array.array,
    mask_bytes: bytes,
    white_point: float,
) -> tuple[dict[str, Any], list[str]]:
    """Computes per-frame mean Y plus static jitter & trailing-mean NRMSE/Bias strictly over full frames 25..32 (P1-7)."""
    data_errs: list[str] = []
    primary_idx = [i for i, b in enumerate(mask_bytes) if is_primary_mask(b)]
    series: list[dict[str, Any]] = []
    for fnum, arr in frame_arrays:
        if primary_idx:
            mean_y = sum(lum(float(arr[3 * i]), float(arr[3 * i + 1]), float(arr[3 * i + 2])) for i in primary_idx) / len(primary_idx)
        else:
            mean_y = 0.0
        series.append({"frame": fnum, "mean_Y": mean_y})

    trailing = [(f, a) for (f, a) in frame_arrays if 25 <= f <= 32]
    trailing_nums = [f for f, _ in trailing]
    if trailing and trailing_nums != TRAILING_FRAMES:
        missing = sorted(set(TRAILING_FRAMES) - set(trailing_nums))
        if len(frame_arrays) > 1:
            data_errs.append(f"Incomplete trailing temporal window 25..32 (present={trailing_nums}, missing={missing})")
        return {
            "frames_present": [f for f, _ in frame_arrays],
            "trailing_frame_count": len(trailing),
            "static_jitter_over_W": None,
            "last8_mean_nrmse": None,
            "last8_mean_bias": None,
            "frame_series": series,
        }, data_errs

    if trailing_nums != TRAILING_FRAMES:
        return {
            "frames_present": [f for f, _ in frame_arrays],
            "trailing_frame_count": len(trailing),
            "static_jitter_over_W": None,
            "last8_mean_nrmse": None,
            "last8_mean_bias": None,
            "frame_series": series,
        }, data_errs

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
    }, data_errs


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
    tail_in_tol = any(s in (31, 32) and abs(v - y1) <= tol for s, v in ordered)
    if not effective:
        status = "no_effective_response"
        display = "N/A (no effective response)"
    elif t90_val is not None and t90_val <= 32:
        status = "converged"
        display = str(t90_val)
    elif max_step < 32:
        status = "incomplete"
        display = f"incomplete (max_step={max_step})"
    elif max_step < 34 and tail_in_tol:
        status = "right_censored"
        display = "right_censored (>30)"
    else:
        status = "not_converged"
        display = ">32"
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


def _parse_pos_int3(val: Any) -> tuple[tuple[int, int, int] | None, bool]:
    """Returns (tuple_or_none, is_type_error). None is allowed to be classified by caller as missing vs error."""
    if val is None:
        return None, False
    if isinstance(val, list) and len(val) == 3 and all(is_strict_int(x) and x > 0 for x in val):
        return (int(val[0]), int(val[1]), int(val[2])), False
    return None, True


def _parse_pos_float3(val: Any) -> tuple[tuple[float, float, float] | None, bool]:
    if val is None:
        return None, False
    if isinstance(val, list) and len(val) == 3 and all(is_strict_num(x) and float(x) > 0.0 for x in val):
        return (round(float(val[0]), 5), round(float(val[1]), 5), round(float(val[2]), 5)), False
    return None, True


def _validate_match_key(
    row: dict[str, Any], label: str
) -> tuple[tuple[Any, ...] | None, str | None, str | None]:
    """Strict hashable baseline key builder (Spec 0383 R1); returns (key, data_err, compat_err)."""
    ec = row.get("effective_config")
    if not isinstance(ec, dict):
        return None, f"{label}: missing or non-object effective_config", None

    str_row_fields = ("case", "camera", "resolution", "input_id", "variant", "ref_digest",
                      "integrator_model", "material_policy", "normal_policy")
    str_ec_fields = ("gpu_name", "driver_info", "build_config", "platform", "diffuse_gi_mode")
    row_strs: list[str] = []
    for k in str_row_fields:
        v = row.get(k)
        if v is None:
            return None, None, f"{label}: missing required provenance field '{k}'"
        if not isinstance(v, str):
            return None, f"{label}: field '{k}' must be str, got {type(v).__name__}", None
        if not v.strip():
            return None, None, f"{label}: empty required provenance field '{k}'"
        row_strs.append(v)

    ec_strs: list[str] = []
    for k in str_ec_fields:
        v = ec.get(k)
        if v is None:
            return None, None, f"{label}: missing required effective_config.{k}"
        if not isinstance(v, str):
            return None, f"{label}: effective_config.{k} must be str, got {type(v).__name__}", None
        if not v.strip() or (k == "gpu_name" and v.strip() in PLACEHOLDER_GPU_NAMES):
            return None, None, f"{label}: empty or placeholder effective_config.{k}"
        ec_strs.append(v)

    frame = row.get("frame")
    if not is_strict_int(frame):
        return None, f"{label}: frame must be int, got {type(frame).__name__}", None
    for k in ("trace_mode", "roma_resolution"):
        v = ec.get(k)
        if not is_strict_int(v):
            return None, f"{label}: effective_config.{k} must be int, got {type(v).__name__}", None
    for k in ("surfel_enabled", "surfel_cosine_supplement"):
        v = ec.get(k)
        if not is_strict_bool(v):
            return None, f"{label}: effective_config.{k} must be bool, got {type(v).__name__}", None
    ps = ec.get("probe_spacing")
    if not is_strict_num(ps) or float(ps) <= 0.0:
        return None, f"{label}: effective_config.probe_spacing must be positive number, got {ps!r}", None

    pdims, pdims_err = _parse_pos_int3(ec.get("probe_dims"))
    if pdims_err:
        return None, f"{label}: effective_config.probe_dims must be 3 positive ints, got {ec.get('probe_dims')!r}", None
    if pdims is None:
        return None, None, f"{label}: missing required effective_config.probe_dims"

    vhe, vhe_err = _parse_pos_float3(ec.get("volume_half_extents"))
    if vhe_err:
        return None, f"{label}: effective_config.volume_half_extents must be 3 positive numbers", None

    key = (
        *row_strs,
        int(frame),
        *ec_strs,
        int(ec["trace_mode"]),
        bool(ec["surfel_enabled"]),
        bool(ec["surfel_cosine_supplement"]),
        int(ec["roma_resolution"]),
        round(float(ps), 6),
        pdims,
        vhe,
    )
    return key, None, None


def _validate_t90_key(
    t: dict[str, Any], label: str
) -> tuple[tuple[Any, ...] | None, str | None, str | None]:
    """Strict provenance-bound T90 match key (Spec 0383 R1); returns (key, data_err, compat_err)."""
    ec = t.get("effective_config")
    if ec is None:
        return None, None, f"{label}: missing T90 effective_config provenance"
    if not isinstance(ec, dict):
        return None, f"{label}: T90 effective_config must be object, got {type(ec).__name__}", None

    t_strs: list[str] = []
    for k in ("case", "camera", "variant", "base_case", "resolution", "input_id"):
        v = t.get(k)
        if v is None:
            return None, None, f"{label}: missing T90 provenance field '{k}'"
        if not isinstance(v, str):
            return None, f"{label}: T90 field '{k}' must be str, got {type(v).__name__}", None
        if not v.strip():
            return None, None, f"{label}: empty T90 provenance field '{k}'"
        t_strs.append(v)

    ec_strs: list[str] = []
    for k in ("gpu_name", "driver_info", "build_config", "platform"):
        v = ec.get(k)
        if v is None:
            return None, None, f"{label}: missing T90 effective_config.{k}"
        if not isinstance(v, str):
            return None, f"{label}: T90 effective_config.{k} must be str, got {type(v).__name__}", None
        if not v.strip() or (k == "gpu_name" and v.strip() in PLACEHOLDER_GPU_NAMES):
            return None, None, f"{label}: empty or placeholder T90 effective_config.{k}"
        ec_strs.append(v)

    roma = ec.get("roma_resolution")
    if not is_strict_int(roma) or roma <= 0:
        return None, f"{label}: T90 effective_config.roma_resolution must be positive int", None
    ps = ec.get("probe_spacing")
    if not is_strict_num(ps) or float(ps) <= 0.0:
        return None, f"{label}: T90 effective_config.probe_spacing must be positive number", None
    pdims, pdims_err = _parse_pos_int3(ec.get("probe_dims"))
    if pdims_err:
        return None, f"{label}: T90 effective_config.probe_dims must be 3 positive ints", None
    if pdims is None:
        return None, None, f"{label}: missing T90 effective_config.probe_dims"

    return (*t_strs, *ec_strs, int(roma), round(float(ps), 6), pdims), None, None


def baseline_match_key(row: dict[str, Any]) -> tuple[Any, ...]:
    key, derr, cerr = _validate_match_key(row, "row")
    if key is not None:
        return key
    raise ValueError(derr or cerr or "invalid baseline match key")


def _validate_t90_entry_structure(
    bt: dict[str, Any], label: str, *, require_converged: bool = False, require_full_curve: bool = False
) -> list[str]:
    """Validates T90 entry scalar fields and recomputes curve status/t90_frames when step_series is present."""
    errs: list[str] = []
    valid_t90_statuses = {"converged", "not_converged", "right_censored"}
    b_status = bt.get("status")
    if not isinstance(b_status, str) or b_status not in valid_t90_statuses:
        errs.append(f"{label}: invalid status={b_status!r}")
        return errs
    if require_converged and b_status != "converged":
        errs.append(f"{label}: formal full baseline requires converged T90, got status='{b_status}'")
    b_f = bt.get("t90_frames")
    if b_status == "converged":
        if not is_strict_int(b_f) or b_f < 1 or b_f > 32:
            errs.append(f"{label}: invalid converged t90_frames={b_f!r}")
    elif b_f is not None:
        errs.append(f"{label}: non-converged T90 must have t90_frames=null, got {b_f!r}")

    series_raw = bt.get("step_series")
    if series_raw is None:
        if require_full_curve:
            errs.append(f"{label}: missing required step_series (1..34)")
        return errs
    if not isinstance(series_raw, list):
        errs.append(f"{label}: step_series must be a list, got {type(series_raw).__name__}")
        return errs
    if require_full_curve and len(series_raw) != 34:
        errs.append(f"{label}: step_series must contain exact 34 steps (1..34), got {len(series_raw)}")
        return errs
    if not series_raw:
        errs.append(f"{label}: step_series must not be empty")
        return errs

    parsed_steps: list[tuple[int, float]] = []
    seen_steps: set[int] = set()
    for s_idx, item in enumerate(series_raw):
        if not isinstance(item, dict):
            errs.append(f"{label}: step_series[{s_idx}] must be object")
            return errs
        st = item.get("step")
        my = safe_float(item.get("mean_Y"))
        if not is_strict_int(st) or st < 1 or st > 34:
            errs.append(f"{label}: step_series[{s_idx}].step={st!r} outside 1..34")
            return errs
        if st in seen_steps:
            errs.append(f"{label}: duplicate step_series step={st}")
            return errs
        if my is None:
            errs.append(f"{label}: step_series[{s_idx}].mean_Y must be finite number, got {item.get('mean_Y')!r}")
            return errs
        seen_steps.add(st)
        parsed_steps.append((st, my))

    expected_steps = list(range(1, 35)) if require_full_curve else list(range(1, len(parsed_steps) + 1))
    if sorted(seen_steps) != expected_steps:
        errs.append(f"{label}: step_series steps {sorted(seen_steps)[:6]}.. do not form contiguous {expected_steps[0]}..{expected_steps[-1]}")
        return errs

    y0 = safe_float(bt.get("Y0"))
    y1 = safe_float(bt.get("Y1"))
    w_pt = safe_float(bt.get("white_point_W"))
    y_ref_raw = bt.get("Y_ref_roi")
    y_ref = safe_float(y_ref_raw) if y_ref_raw is not None else None
    if y0 is None or y1 is None or w_pt is None or (y_ref_raw is not None and y_ref is None):
        errs.append(f"{label}: missing/non-finite Y0, Y1, Y_ref_roi, or white_point_W for T90 recomputation")
        return errs

    recomp = compute_t90_metric(y0, y1, parsed_steps, w_pt, y_ref)
    if recomp["status"] != b_status:
        errs.append(f"{label}: status='{b_status}' contradicts recomputed step_series status='{recomp['status']}'")
    if recomp["t90_frames"] != b_f:
        errs.append(f"{label}: t90_frames={b_f!r} contradicts recomputed step_series t90_frames={recomp['t90_frames']!r}")
    amp = safe_float(bt.get("response_amplitude"))
    if amp is None or abs(amp - recomp["response_amplitude"]) > 1e-5:
        errs.append(f"{label}: response_amplitude={bt.get('response_amplitude')!r} != recomputed {recomp['response_amplitude']:.6g}")
    sb_raw = bt.get("steady_bias_vs_ref")
    if recomp["steady_bias_vs_ref"] is None:
        if sb_raw is not None:
            errs.append(f"{label}: steady_bias_vs_ref should be null, got {sb_raw!r}")
    else:
        sb = safe_float(sb_raw)
        if sb is None or abs(sb - recomp["steady_bias_vs_ref"]) > 1e-4:
            errs.append(f"{label}: steady_bias_vs_ref={sb_raw!r} != recomputed {recomp['steady_bias_vs_ref']:.6g}")
    return errs


def validate_full_baseline(
    doc: Any,
    *,
    expected_profile: dict[str, Any] | None = None,
    allow_unbaselined_initial: bool = True,
) -> tuple[list[str], list[str]]:
    """Standalone structural & self-consistency validator for formal full atlantis.gi_compare/1 baselines (Spec 0389 R2).
    Returns (data_errors, compat_errors)."""
    d_errs: list[str] = []
    c_errs: list[str] = []

    if not isinstance(doc, dict):
        return ["Baseline root must be a JSON object"], []
    if doc.get("schema") != COMPARE_SCHEMA:
        d_errs.append(f"Baseline schema={doc.get('schema')!r} != '{COMPARE_SCHEMA}'")
    if doc.get("profile") != "full":
        d_errs.append(f"Formal baseline profile={doc.get('profile')!r} != 'full'")
    if doc.get("tool_status") != "pass":
        d_errs.append(f"Baseline tool_status={doc.get('tool_status')!r} != 'pass'")
    if doc.get("reference_status") != "ok":
        d_errs.append(f"Baseline reference_status={doc.get('reference_status')!r} != 'ok'")
    if not is_strict_int(doc.get("exit_code")) or doc.get("exit_code") != 0:
        d_errs.append(f"Baseline exit_code={doc.get('exit_code')!r} != 0")

    rev = doc.get("revision")
    if not is_nonempty_str(rev) or str(rev).strip().lower() == "unknown":
        d_errs.append(f"Baseline revision must be a real non-empty revision, got {rev!r}")
    elif expected_profile and rev != expected_profile.get("revision"):
        d_errs.append(f"Baseline revision='{rev}' != expected '{expected_profile.get('revision')}'")

    q_st = doc.get("quality_status")
    allowed_q = ("pass", "unbaselined") if allow_unbaselined_initial else ("pass",)
    if q_st not in allowed_q:
        d_errs.append(f"Baseline quality_status={q_st!r} not in {allowed_q}")

    fails = doc.get("failures")
    if not isinstance(fails, dict):
        d_errs.append("Baseline failures must be an object")
    else:
        for fk in ("data_errors", "invariant_failures", "regression_failures", "uncertainty_failures", "baseline_failures"):
            fv = fails.get(fk)
            if not isinstance(fv, list) or len(fv) != 0:
                d_errs.append(f"Baseline failures.{fk} must be empty list, got {fv!r}")

    for hit in find_unsafe_paths(doc):
        d_errs.append(f"Unsafe path in baseline: {hit}")

    cases = doc.get("cases")
    if not isinstance(cases, list):
        d_errs.append("Baseline cases must be a list")
        return d_errs, c_errs

    expected_logical: set[tuple[str, str, str]] = {
        (ck[0], ck[1], vname)
        for ck, cspec in FULL_EXPECTED["cases"].items()
        for vname in cspec["variants"]
    }
    seen_logical: set[tuple[str, str, str]] = set()
    rows_by_logical: dict[tuple[str, str, str], dict[str, Any]] = {}
    run_id_tuple: tuple[str, ...] | None = None
    prev_by_cam: dict[tuple[str, str], dict[str, Any]] = {}

    for idx, row in enumerate(cases):
        lbl = f"baseline cases[{idx}]"
        if not isinstance(row, dict):
            d_errs.append(f"{lbl}: expected object")
            continue
        cname, cam, var = row.get("case"), row.get("camera"), row.get("variant")
        if not (is_nonempty_str(cname) and is_nonempty_str(cam) and is_nonempty_str(var)):
            d_errs.append(f"{lbl}: missing case/camera/variant")
            continue
        lid = (str(cname), str(cam), str(var))
        if lid in seen_logical:
            d_errs.append(f"{lbl}: duplicate logical row {lid}")
            continue
        seen_logical.add(lid)
        rows_by_logical[lid] = row

        if q_st == "unbaselined" and row.get("baseline_delta") is not None:
            d_errs.append(f"{lbl}: unbaselined initial freeze must have baseline_delta=null")

        ec = row.get("effective_config")
        if not isinstance(ec, dict):
            d_errs.append(f"{lbl}: missing effective_config object")
            continue
        ve_d, ve_i = validate_variant_effective_config(
            str(var), ec, require_active_surfels=True, require_frozen_diag=True
        )
        d_errs.extend(f"{lbl}: {m}" for m in ve_d)
        d_errs.extend(f"{lbl}: {m}" for m in ve_i)

        if is_nonempty_str(rev) and ec.get("git_sha") != rev:
            d_errs.append(f"{lbl}: effective_config.git_sha={ec.get('git_sha')!r} != top-level revision={rev!r}")

        cur_run_id = tuple(str(ec.get(k, "")) for k in RUN_IDENTITY_KEYS)
        if run_id_tuple is None:
            run_id_tuple = cur_run_id
        elif cur_run_id != run_id_tuple:
            d_errs.append(f"{lbl}: inconsistent hardware/build provenance across baseline rows")

        if expected_profile:
            for pk in ("gpu_name", "driver_info", "platform", "build_config"):
                if ec.get(pk) != expected_profile.get(pk):
                    d_errs.append(f"{lbl}: effective_config.{pk}={ec.get(pk)!r} != approved '{expected_profile.get(pk)}'")

        w_val, h_val, f_val = row.get("width"), row.get("height"), row.get("frame")
        if not (is_strict_int(w_val) and w_val > 0 and is_strict_int(h_val) and h_val > 0):
            d_errs.append(f"{lbl}: invalid width/height ({w_val!r}, {h_val!r})")
        elif row.get("resolution") != f"{w_val}x{h_val}":
            d_errs.append(f"{lbl}: resolution={row.get('resolution')!r} != '{w_val}x{h_val}'")
        if not is_strict_int(f_val) or f_val != 32:
            d_errs.append(f"{lbl}: full baseline row frame={f_val!r} != 32")

        _, mk_d, mk_c = _validate_match_key(row, lbl)
        if mk_d:
            d_errs.append(mk_d)
        if mk_c:
            c_errs.append(mk_c)

        m = row.get("metrics")
        if not isinstance(m, dict):
            d_errs.append(f"{lbl}: missing metrics object")
            continue
        vp = m.get("valid_pixels")
        if not is_strict_int(vp) or vp <= 0:
            d_errs.append(f"{lbl}: metrics.valid_pixels={vp!r} must be positive int")
        req_pos = ("ref_mean_Y", "white_point_W", "ref_max_abs")
        req_nonneg = ("gpu_mean_Y", "rgb_nrmse", "rgb_mae", "rgb_mae_over_W", "max_abs_err", "gpu_max_abs",
                      "local_lum_err_p50", "local_lum_err_p95", "local_lum_err_p99")
        m_vals: dict[str, float] = {}
        for rk in (*req_pos, *req_nonneg, "luminance_bias"):
            fv = safe_float(m.get(rk))
            if fv is None:
                d_errs.append(f"{lbl}: metrics.{rk} must be finite number, got {m.get(rk)!r}")
            else:
                m_vals[rk] = fv
                if rk in req_pos and fv <= 0.0:
                    d_errs.append(f"{lbl}: metrics.{rk}={fv} must be > 0")
                elif rk in req_nonneg and fv < 0.0:
                    d_errs.append(f"{lbl}: metrics.{rk}={fv} must be >= 0")

        grgb = m.get("gpu_mean_rgb")
        if not (isinstance(grgb, list) and len(grgb) == 3 and all(safe_float(x) is not None for x in grgb)):
            d_errs.append(f"{lbl}: metrics.gpu_mean_rgb must be 3 finite numbers")
        elif "gpu_mean_Y" in m_vals:
            gy_calc = lum(float(grgb[0]), float(grgb[1]), float(grgb[2]))
            if abs(gy_calc - m_vals["gpu_mean_Y"]) > max(1e-5, 1e-4 * abs(m_vals["gpu_mean_Y"])):
                d_errs.append(f"{lbl}: lum(gpu_mean_rgb)={gy_calc:.6g} != gpu_mean_Y={m_vals['gpu_mean_Y']:.6g}")

        if "ref_mean_Y" in m_vals and "gpu_mean_Y" in m_vals and "luminance_bias" in m_vals:
            exp_bias = (m_vals["gpu_mean_Y"] - m_vals["ref_mean_Y"]) / m_vals["ref_mean_Y"]
            if abs(exp_bias - m_vals["luminance_bias"]) > 1e-4:
                d_errs.append(f"{lbl}: luminance_bias={m_vals['luminance_bias']:.6g} != (gpu-ref)/ref={exp_bias:.6g}")

        if "rgb_mae" in m_vals and "white_point_W" in m_vals and "rgb_mae_over_W" in m_vals:
            exp_mw = m_vals["rgb_mae"] / m_vals["white_point_W"]
            if abs(exp_mw - m_vals["rgb_mae_over_W"]) > 1e-4:
                d_errs.append(f"{lbl}: rgb_mae_over_W={m_vals['rgb_mae_over_W']:.6g} != rgb_mae/W={exp_mw:.6g}")

        if all(k in m_vals for k in ("local_lum_err_p50", "local_lum_err_p95", "local_lum_err_p99")):
            if not (m_vals["local_lum_err_p50"] <= m_vals["local_lum_err_p95"] + 1e-9 <= m_vals["local_lum_err_p99"] + 2e-9):
                d_errs.append(f"{lbl}: non-monotone local_lum_err quantiles")

        cpx = m.get("contact_pixels")
        if not is_strict_int(cpx) or cpx < 0:
            d_errs.append(f"{lbl}: metrics.contact_pixels must be int >= 0, got {cpx!r}")
        elif cpx > 0:
            cmae, cmaew = safe_float(m.get("contact_mae")), safe_float(m.get("contact_mae_over_W"))
            if cmae is None or cmaew is None or cmae < 0.0 or cmaew < 0.0:
                d_errs.append(f"{lbl}: contact_pixels={cpx} requires finite non-negative contact_mae and contact_mae_over_W")
            elif "white_point_W" in m_vals and abs(cmae / m_vals["white_point_W"] - cmaew) > 1e-4:
                d_errs.append(f"{lbl}: contact_mae_over_W={cmaew:.6g} != contact_mae/W")
        else:
            if m.get("contact_mae") is not None or m.get("contact_mae_over_W") is not None:
                d_errs.append(f"{lbl}: contact_pixels=0 must have null contact_mae/contact_mae_over_W")

        dpx = m.get("dark_pixels")
        if not is_strict_int(dpx) or dpx < 0:
            d_errs.append(f"{lbl}: metrics.dark_pixels must be int >= 0, got {dpx!r}")
        elif dpx > 0:
            dm, dp95 = safe_float(m.get("dark_excess_mean")), safe_float(m.get("dark_excess_p95"))
            if dm is None or dp95 is None or dm < 0.0 or dp95 < 0.0:
                d_errs.append(f"{lbl}: dark_pixels={dpx} requires finite non-negative dark_excess_mean and dark_excess_p95")
        else:
            if m.get("dark_excess_mean") is not None or m.get("dark_excess_p95") is not None:
                d_errs.append(f"{lbl}: dark_pixels=0 must have null dark_excess_mean/dark_excess_p95")

        cov = m.get("coverage")
        if not isinstance(cov, dict):
            d_errs.append(f"{lbl}: missing metrics.coverage object")
        else:
            ws_px = cov.get("ws_gt_0_05_pixels")
            wsr = safe_float(cov.get("ws_gt_0_05_ratio"))
            mws = safe_float(cov.get("mean_ws"))
            mww = safe_float(cov.get("mean_ww"))
            uncov = cov.get("uncovered_pixels")
            if not is_strict_int(ws_px) or ws_px < 0 or (is_strict_int(vp) and ws_px > vp):
                d_errs.append(f"{lbl}: invalid coverage.ws_gt_0_05_pixels={ws_px!r}")
            if wsr is None or wsr < 0.0 or wsr > 1.0:
                d_errs.append(f"{lbl}: invalid coverage.ws_gt_0_05_ratio={cov.get('ws_gt_0_05_ratio')!r}")
            else:
                if is_strict_int(vp) and vp > 0 and is_strict_int(ws_px) and abs(ws_px / float(vp) - wsr) > 1e-5:
                    d_errs.append(f"{lbl}: coverage.ws_gt_0_05_ratio={wsr:.6g} != ws_gt_0_05_pixels/valid_pixels")
                if str(var).startswith("S-") and wsr <= 0.0:
                    d_errs.append(f"{lbl}: surfel variant must have ws_gt_0_05_ratio > 0")
            if mws is None or mws < 0.0 or mws > 1.005 or mww is None or mww < 0.0 or mww > 1.005:
                d_errs.append(f"{lbl}: invalid coverage mean_ws={cov.get('mean_ws')!r}/mean_ww={cov.get('mean_ww')!r}")
            elif mws + mww > 1.005:
                d_errs.append(f"{lbl}: coverage mean_ws+mean_ww={mws + mww:.6g} > 1.005")
            if not is_strict_int(uncov) or uncov < 0:
                d_errs.append(f"{lbl}: invalid coverage.uncovered_pixels={uncov!r}")

        unc = row.get("uncertainty")
        if not isinstance(unc, dict) or unc.get("status") != "converged":
            st_val = unc.get("status") if isinstance(unc, dict) else None
            d_errs.append(f"{lbl}: uncertainty.status={st_val!r} != 'converged'")
        else:
            uval = safe_float(unc.get("U"))
            ldiff = safe_float(unc.get("full_lum_rel_diff"))
            rfail = unc.get("region_failed")
            if uval is None or uval < 0.0 or uval > 0.05:
                d_errs.append(f"{lbl}: uncertainty.U={unc.get('U')!r} outside [0, 0.05]")
            if ldiff is None or ldiff < 0.0 or ldiff > 0.01:
                d_errs.append(f"{lbl}: uncertainty.full_lum_rel_diff={unc.get('full_lum_rel_diff')!r} outside [0, 0.01]")
            if not isinstance(rfail, list) or len(rfail) != 0:
                d_errs.append(f"{lbl}: uncertainty.region_failed must be empty list, got {rfail!r}")

        aln = row.get("alignment")
        if not isinstance(aln, dict):
            d_errs.append(f"{lbl}: missing alignment object")
        else:
            imr = safe_float(aln.get("interior_match_rate"))
            if imr is None or imr < 0.995 or imr > 1.0:
                d_errs.append(f"{lbl}: alignment.interior_match_rate={aln.get('interior_match_rate')!r} < 0.995")

        temp = row.get("temporal")
        if not isinstance(temp, dict):
            d_errs.append(f"{lbl}: missing temporal object")
        else:
            if temp.get("frames_present") != FULL_CAPTURE_FRAMES:
                d_errs.append(f"{lbl}: temporal.frames_present={temp.get('frames_present')!r} != {FULL_CAPTURE_FRAMES}")
            if temp.get("trailing_frame_count") != len(TRAILING_FRAMES):
                d_errs.append(f"{lbl}: temporal.trailing_frame_count={temp.get('trailing_frame_count')!r} != 8")
            jit = safe_float(temp.get("static_jitter_over_W"))
            if jit is None or jit < 0.0:
                d_errs.append(f"{lbl}: temporal.static_jitter_over_W must be finite >= 0")
            fser = temp.get("frame_series")
            if not isinstance(fser, list) or len(fser) != len(FULL_CAPTURE_FRAMES):
                d_errs.append(f"{lbl}: temporal.frame_series must have {len(FULL_CAPTURE_FRAMES)} frames")
            else:
                ser_frames = []
                ser_ys = []
                ser_ok = True
                for si, entry in enumerate(fser):
                    if not isinstance(entry, dict) or not is_strict_int(entry.get("frame")) or safe_float(entry.get("mean_Y")) is None:
                        d_errs.append(f"{lbl}: malformed temporal.frame_series[{si}]")
                        ser_ok = False
                        break
                    ser_frames.append(int(entry["frame"]))
                    ser_ys.append(float(entry["mean_Y"]))
                if ser_ok:
                    if ser_frames != FULL_CAPTURE_FRAMES:
                        d_errs.append(f"{lbl}: temporal.frame_series frame indices {ser_frames} != {FULL_CAPTURE_FRAMES}")
                    elif "gpu_mean_Y" in m_vals and abs(ser_ys[-1] - m_vals["gpu_mean_Y"]) > max(1e-5, 1e-4 * abs(m_vals["gpu_mean_Y"])):
                        d_errs.append(f"{lbl}: frame_series[-1].mean_Y={ser_ys[-1]:.6g} != gpu_mean_Y={m_vals['gpu_mean_Y']:.6g}")
                    if ser_ok and "ref_mean_Y" in m_vals:
                        trail_ys = [y for f_i, y in zip(ser_frames, ser_ys) if 25 <= f_i <= 32]
                        if len(trail_ys) == 8:
                            l8b = safe_float(temp.get("last8_mean_bias"))
                            exp_l8b = (sum(trail_ys) / 8.0 - m_vals["ref_mean_Y"]) / m_vals["ref_mean_Y"]
                            if l8b is None or abs(l8b - exp_l8b) > 2e-4:
                                d_errs.append(f"{lbl}: temporal.last8_mean_bias={temp.get('last8_mean_bias')!r} != {exp_l8b:.6g}")

        dp = row.get("delta_from_prev")
        prev_row = prev_by_cam.get((str(cname), str(cam)))
        if prev_row is not None and dp is not None:
            if not isinstance(dp, dict) or dp.get("from_variant") != prev_row.get("variant"):
                d_errs.append(f"{lbl}: delta_from_prev.from_variant mismatch")
            else:
                pm = prev_row.get("metrics") or {}
                for dk, mk_name in (("delta_nrmse", "rgb_nrmse"), ("delta_bias", "luminance_bias")):
                    dv = safe_float(dp.get(dk))
                    cv_f, pv_f = safe_float(m.get(mk_name)), safe_float(pm.get(mk_name))
                    if cv_f is not None and pv_f is not None and (dv is None or abs(dv - (cv_f - pv_f)) > 1e-5):
                        d_errs.append(f"{lbl}: delta_from_prev.{dk}={dp.get(dk)!r} != {cv_f - pv_f:.6g}")
        prev_by_cam[(str(cname), str(cam))] = row

    missing_logical = sorted(expected_logical - seen_logical)
    extra_logical = sorted(seen_logical - expected_logical)
    if missing_logical:
        d_errs.append(f"Baseline missing expected full rows: {missing_logical[:5]} (total {len(missing_logical)})")
    if extra_logical:
        d_errs.append(f"Baseline contains unexpected rows: {extra_logical[:5]} (total {len(extra_logical)})")

    kl = doc.get("known_limitations")
    if not isinstance(kl, list) or not any(isinstance(item, dict) and item.get("id") == "KL-1" for item in kl):
        d_errs.append("Full baseline missing required KL-1 entry in known_limitations")

    # Controls validation: exact 3 unique passing controls with recomputed arithmetic.
    ctrls = doc.get("controls")
    if not isinstance(ctrls, list):
        d_errs.append("Baseline controls must be a list")
    else:
        seen_ctrls: set[tuple[str, str, str, str]] = set()
        for idx, c in enumerate(ctrls):
            clbl = f"baseline controls[{idx}]"
            if not isinstance(c, dict):
                d_errs.append(f"{clbl}: expected object")
                continue
            ckey_parts = tuple(c.get(k) for k in ("kind", "case", "camera", "variant"))
            if not all(is_nonempty_str(x) for x in ckey_parts):
                d_errs.append(f"{clbl}: missing kind/case/camera/variant")
                continue
            ckey = (str(ckey_parts[0]), str(ckey_parts[1]), str(ckey_parts[2]), str(ckey_parts[3]))
            if ckey in seen_ctrls:
                d_errs.append(f"{clbl}: duplicate control {ckey}")
                continue
            seen_ctrls.add(ckey)
            if c.get("status") != "pass":
                d_errs.append(f"{clbl}: control status={c.get('status')!r} != 'pass'")
            if ckey[0] == "zero_light":
                for zk in ("max_abs_err", "ref_max_abs", "gpu_max_abs"):
                    zv = safe_float(c.get(zk))
                    if zv is None or zv < 0.0 or zv > 1e-5:
                        d_errs.append(f"{clbl}: {zk}={c.get(zk)!r} outside [0, 1e-5]")
            elif ckey[0] == "constant_field":
                l0 = safe_float(c.get("L0"))
                exp_y = safe_float(c.get("expected_white_Y"))
                obs_y = safe_float(c.get("observed_white_Y"))
                obs_rgb = c.get("observed_white_rgb")
                if l0 is None or abs(l0 - 1.75) > 1e-6:
                    d_errs.append(f"{clbl}: constant_field L0={c.get('L0')!r} != 1.75")
                else:
                    target = 0.73 * l0
                    if exp_y is None or abs(exp_y - target) > 1e-5:
                        d_errs.append(f"{clbl}: expected_white_Y={c.get('expected_white_Y')!r} != 0.73*L0={target:.6g}")
                    if not (isinstance(obs_rgb, list) and len(obs_rgb) == 3 and all(safe_float(x) is not None for x in obs_rgb)):
                        d_errs.append(f"{clbl}: observed_white_rgb must be 3 finite numbers")
                    else:
                        tol_c = max(0.01, 0.02 * target)
                        if max(abs(float(ch) - target) for ch in obs_rgb) > tol_c:
                            d_errs.append(f"{clbl}: observed_white_rgb exceeds tolerance {tol_c:.5f}")
                        if obs_y is None or abs(lum(float(obs_rgb[0]), float(obs_rgb[1]), float(obs_rgb[2])) - obs_y) > 1e-5:
                            d_errs.append(f"{clbl}: observed_white_Y contradicts observed_white_rgb")
            elif ckey[0] == "light_scale_2x":
                g2 = safe_float(c.get("gpu_2x_Y"))
                r2 = safe_float(c.get("ref_2x_Y"))
                gr = safe_float(c.get("gpu_ratio_2x_over_1x"))
                rr = safe_float(c.get("ref_ratio_2x_over_1x"))
                if any(v is None for v in (g2, r2, gr, rr)):
                    d_errs.append(f"{clbl}: missing/non-finite 2x scaling fields")
                else:
                    assert g2 is not None and r2 is not None and gr is not None and rr is not None
                    if abs(gr - 2.0) > 0.15 or abs(rr - 2.0) > 0.15:
                        d_errs.append(f"{clbl}: 2x ratios gpu={gr:.4f}, ref={rr:.4f} outside [1.85, 2.15]")
                    anchor = rows_by_logical.get(("cornell", "front", "W-ROMA"))
                    if anchor and isinstance(anchor.get("metrics"), dict):
                        g1 = safe_float(anchor["metrics"].get("gpu_mean_Y"))
                        r1 = safe_float(anchor["metrics"].get("ref_mean_Y"))
                        if g1 and g1 > 1e-8 and abs((g2 / g1) - gr) > 1e-4:
                            d_errs.append(f"{clbl}: gpu_ratio_2x_over_1x={gr:.6g} != gpu_2x_Y/anchor={g2 / g1:.6g}")
                        if r1 and r1 > 1e-8 and abs((r2 / r1) - rr) > 1e-4:
                            d_errs.append(f"{clbl}: ref_ratio_2x_over_1x={rr:.6g} != ref_2x_Y/anchor={r2 / r1:.6g}")
        missing_c = sorted(FULL_EXPECTED["controls"] - seen_ctrls)
        extra_c = sorted(seen_ctrls - FULL_EXPECTED["controls"])
        if missing_c:
            d_errs.append(f"Baseline missing expected controls: {missing_c}")
        if extra_c:
            d_errs.append(f"Baseline contains unexpected controls: {extra_c}")

    # T90 validation: exact unique cornell_light_step/front/S-ADAPT with recomputed 1..34 curve.
    t90_raw = doc.get("t90_experiments")
    if not isinstance(t90_raw, list):
        d_errs.append("Baseline t90_experiments must be a list")
    else:
        seen_t90: set[tuple[str, str, str]] = set()
        for idx, bt in enumerate(t90_raw):
            tlbl = f"baseline t90_experiments[{idx}]"
            if not isinstance(bt, dict):
                d_errs.append(f"{tlbl}: expected object")
                continue
            tk_parts = (bt.get("case"), bt.get("camera"), bt.get("variant"))
            if not all(is_nonempty_str(x) for x in tk_parts):
                d_errs.append(f"{tlbl}: missing case/camera/variant")
                continue
            t_id = (str(tk_parts[0]), str(tk_parts[1]), str(tk_parts[2]))
            if t_id in seen_t90:
                d_errs.append(f"{tlbl}: duplicate T90 logical entry {t_id}")
                continue
            seen_t90.add(t_id)
            _, tk_d, tk_c = _validate_t90_key(bt, tlbl)
            if tk_d:
                d_errs.append(tk_d)
            if tk_c:
                c_errs.append(tk_c)
            d_errs.extend(_validate_t90_entry_structure(bt, tlbl, require_converged=True, require_full_curve=True))
            ec_t = bt.get("effective_config")
            if isinstance(ec_t, dict) and run_id_tuple is not None:
                t_run_id = tuple(str(ec_t.get(k, "")) for k in RUN_IDENTITY_KEYS)
                if t_run_id != run_id_tuple:
                    d_errs.append(f"{tlbl}: T90 hardware/build provenance does not match case rows")
        missing_t = sorted(FULL_EXPECTED["t90"] - seen_t90)
        extra_t = sorted(seen_t90 - FULL_EXPECTED["t90"])
        if missing_t:
            d_errs.append(f"Baseline missing expected T90 experiments: {missing_t}")
        if extra_t:
            d_errs.append(f"Baseline contains unexpected T90 experiments: {extra_t}")

    return d_errs, c_errs


def compare_against_baseline_detailed(
    rows: list[dict[str, Any]],
    t90_list: list[dict[str, Any]],
    baseline_path: pathlib.Path,
    require_baseline: bool,
    *,
    current_profile: str = "partial",
) -> tuple[str, list[str], list[str], list[str], bool]:
    """Returns (quality_status, data_errors, regression_failures, baseline_compat_failures, baseline_approved)."""
    if not baseline_path.is_file():
        if require_baseline:
            return (
                "baseline_missing_or_incompatible",
                [],
                [],
                [f"Required baseline file not found: {baseline_path}"],
                False,
            )
        return "unbaselined", [], [], [], False

    approved_ok, approved_errs, approved_spec = verify_approved_baseline_file(baseline_path)
    data_errs: list[str] = list(approved_errs)

    bdoc, jerr = load_json_strict(baseline_path)
    if jerr or not isinstance(bdoc, dict) or bdoc.get("schema") != COMPARE_SCHEMA or not isinstance(bdoc.get("cases"), list):
        data_errs.append(jerr or f"Invalid baseline schema/structure in {baseline_path}")
        return "unbaselined", data_errs, [], [], False

    b_t90_raw = bdoc.get("t90_experiments", [])
    if not isinstance(b_t90_raw, list):
        data_errs.append(f"Invalid baseline t90_experiments in {baseline_path}")
        return "unbaselined", data_errs, [], [], False

    compat_fails: list[str] = []
    b_profile = bdoc.get("profile")
    if current_profile == "full" and b_profile != "full":
        compat_fails.append(f"Full run cannot be gated against non-full baseline profile='{b_profile}'")
    if b_profile == "full":
        vf_d, vf_c = validate_full_baseline(bdoc, expected_profile=approved_spec, allow_unbaselined_initial=True)
        data_errs.extend(vf_d)
        compat_fails.extend(vf_c)
    else:
        for hit in find_unsafe_paths(bdoc, reject_parent_escape=False):
            data_errs.append(f"Unsafe path in baseline: {hit}")

    b_rev = bdoc.get("revision", "unknown")
    b_map: dict[tuple[Any, ...], dict[str, Any]] = {}
    seen_logical_b: set[tuple[str, str, str]] = set()
    for idx, br in enumerate(bdoc["cases"]):
        if not isinstance(br, dict):
            data_errs.append(f"Invalid baseline cases[{idx}]: expected object, got {type(br).__name__}")
            continue
        if not isinstance(br.get("effective_config"), dict):
            data_errs.append(f"Invalid baseline cases[{idx}]: missing effective_config object")
            continue
        if not isinstance(br.get("metrics"), dict):
            data_errs.append(f"Invalid baseline cases[{idx}]: missing metrics object")
            continue
        if is_nonempty_str(br.get("case")) and is_nonempty_str(br.get("camera")) and is_nonempty_str(br.get("variant")):
            lid = (str(br["case"]), str(br["camera"]), str(br["variant"]))
            if lid in seen_logical_b:
                data_errs.append(f"Duplicate baseline logical row at cases[{idx}]: {lid}")
                continue
            seen_logical_b.add(lid)
        key, derr, cerr = _validate_match_key(br, f"baseline cases[{idx}]")
        if derr:
            data_errs.append(derr)
            continue
        if cerr or key is None:
            compat_fails.append(cerr or f"baseline cases[{idx}]: incomplete provenance")
            continue
        if key in b_map:
            data_errs.append(f"Duplicate baseline row key at cases[{idx}]: {br.get('case')}/{br.get('camera')}/{br.get('variant')}")
            continue
        b_map[key] = br

    bt90_map: dict[tuple[Any, ...], dict[str, Any]] = {}
    for idx, bt in enumerate(b_t90_raw):
        if not isinstance(bt, dict):
            data_errs.append(f"Invalid baseline t90_experiments[{idx}]: expected object")
            continue
        t_errs = _validate_t90_entry_structure(
            bt, f"baseline t90_experiments[{idx}]", require_converged=False, require_full_curve=(b_profile == "full")
        )
        if t_errs:
            data_errs.extend(t_errs)
            continue
        tk, derr, cerr = _validate_t90_key(bt, f"baseline t90_experiments[{idx}]")
        if derr:
            data_errs.append(derr)
            continue
        if cerr or tk is None:
            compat_fails.append(cerr or f"baseline t90_experiments[{idx}]: incomplete provenance")
            continue
        if tk in bt90_map:
            data_errs.append(f"Duplicate baseline T90 entry at t90_experiments[{idx}]")
            continue
        bt90_map[tk] = bt

    reg_fails: list[str] = []
    matched_case_rows = 0
    matched_t90_rows = 0

    for r in rows:
        key, derr, cerr = _validate_match_key(r, f"{r.get('case')}/{r.get('camera')}/{r.get('variant')}")
        if derr:
            data_errs.append(derr)
            continue
        if cerr or key is None:
            r["baseline_delta"] = {"matched": False, "baseline_revision": b_rev, "reason": "incomplete_current_provenance"}
            compat_fails.append(cerr or f"{r.get('case')}/{r.get('camera')}/{r.get('variant')}: incomplete provenance")
            continue
        br = b_map.get(key)
        if br is None:
            r["baseline_delta"] = {"matched": False, "baseline_revision": b_rev, "reason": "no_matching_baseline_row"}
            compat_fails.append(f"{r['case']}/{r['camera']}/{r['variant']}: no compatible baseline row")
            continue
        matched_case_rows += 1
        cm = r["metrics"]
        bm = br["metrics"]
        ct = r.get("temporal") if isinstance(r.get("temporal"), dict) else {}
        bt = br.get("temporal") if isinstance(br.get("temporal"), dict) else {}
        breaches: list[str] = []
        missing_metrics: list[str] = []

        def check_gt(label: str, cur: Any, base: Any, abs_floor: float, rel_frac: float) -> None:
            if cur is None:
                return
            cf = safe_float(cur)
            bf = safe_float(base)
            if cf is None:
                data_errs.append(f"{r['case']}/{r['camera']}/{r['variant']}: current metric {label}={cur!r} is non-numeric")
                return
            if bf is None:
                missing_metrics.append(label)
                return
            limit = bf + max(abs_floor, rel_frac * bf)
            if cf > limit:
                breaches.append(f"{label} {cf:.6f} > limit {limit:.6f} (base={bf:.6f})")

        check_gt("rgb_nrmse", cm.get("rgb_nrmse"), bm.get("rgb_nrmse"), 0.01, 0.05)
        cb, bb = cm.get("luminance_bias"), bm.get("luminance_bias")
        if cb is not None:
            cbf, bbf = safe_float(cb), safe_float(bb)
            if cbf is None:
                data_errs.append(f"{r['case']}/{r['camera']}/{r['variant']}: current luminance_bias={cb!r} is non-numeric")
            elif bbf is None:
                missing_metrics.append("luminance_bias")
            elif abs(cbf) > abs(bbf) + 0.02:
                breaches.append(f"|luminance_bias| {abs(cbf):.6f} > limit {abs(bbf) + 0.02:.6f} (base={bbf:.6f})")
        check_gt("contact_mae_over_W", cm.get("contact_mae_over_W"), bm.get("contact_mae_over_W"), 0.005, 0.10)
        check_gt("dark_excess_mean", cm.get("dark_excess_mean"), bm.get("dark_excess_mean"), 0.005, 0.10)
        check_gt("static_jitter_over_W", ct.get("static_jitter_over_W"), bt.get("static_jitter_over_W"), 0.002, 0.10)

        # Preserve every confirmed regression even when a sibling metric is missing on the same row (Spec 0383/0389).
        for bmsg in breaches:
            reg_fails.append(f"{r['case']}/{r['camera']}/{r['variant']}: {bmsg}")

        if missing_metrics:
            compat_fails.append(f"{r['case']}/{r['camera']}/{r['variant']}: baseline missing required metrics {missing_metrics}")
            r["baseline_delta"] = {
                "matched": False,
                "baseline_revision": b_rev,
                "reason": f"baseline_missing_metrics:{','.join(missing_metrics)}",
                "breaches": breaches,
            }
            if breaches:
                r["status"] = "quality_fail"
                r["reason"] = "; ".join(breaches)
            continue

        r["baseline_delta"] = {
            "matched": True,
            "baseline_revision": b_rev,
            "baseline_approved": approved_ok,
            "delta_nrmse": (float(cm["rgb_nrmse"]) - float(bm["rgb_nrmse"]))
            if (is_strict_num(cm.get("rgb_nrmse")) and is_strict_num(bm.get("rgb_nrmse")))
            else None,
            "delta_bias": (float(cb) - float(bb)) if (is_strict_num(cb) and is_strict_num(bb)) else None,
            "delta_contact_mae_over_W": (float(cm["contact_mae_over_W"]) - float(bm["contact_mae_over_W"]))
            if (is_strict_num(cm.get("contact_mae_over_W")) and is_strict_num(bm.get("contact_mae_over_W")))
            else None,
            "delta_dark_excess": (float(cm["dark_excess_mean"]) - float(bm["dark_excess_mean"]))
            if (is_strict_num(cm.get("dark_excess_mean")) and is_strict_num(bm.get("dark_excess_mean")))
            else None,
            "breaches": breaches,
        }
        if breaches:
            r["status"] = "quality_fail"
            r["reason"] = "; ".join(breaches)
        elif r["status"] == "unbaselined":
            r["status"] = "pass"

    for t in t90_list:
        tk, derr, cerr = _validate_t90_key(t, f"T90 {t.get('case')}/{t.get('camera')}/{t.get('variant')}")
        if derr:
            data_errs.append(derr)
            continue
        if cerr or tk is None:
            compat_fails.append(cerr or f"T90 {t.get('case')}/{t.get('camera')}/{t.get('variant')}: incomplete provenance")
            continue
        bt = bt90_map.get(tk)
        if bt is None:
            compat_fails.append(f"T90 {t.get('case')}/{t.get('camera')}/{t.get('variant')}: no compatible baseline T90 entry")
            continue
        matched_t90_rows += 1
        b_status = bt["status"]
        b_f = bt.get("t90_frames")
        c_status = t.get("status")
        c_f = t.get("t90_frames")
        if b_status == "converged":
            assert is_strict_int(b_f)
            if c_status != "converged" or not is_strict_int(c_f):
                reg_fails.append(
                    f"T90 {t.get('case')}: regressed from {b_f} frames to {c_status} ({t.get('t90_display')})"
                )
            elif c_f > b_f + 2:
                reg_fails.append(f"T90 {t.get('case')}: {c_f} frames > limit {b_f + 2} (base={b_f})")
        elif c_status != "converged":
            compat_fails.append(
                f"T90 {t.get('case')}: non-converged baseline ({b_status}) cannot sign off non-converged run ({c_status})"
            )

    # Zero-match guard (Spec 0389 R1 / A04): require_baseline cannot succeed with zero matched normal case rows.
    if require_baseline and matched_case_rows == 0 and not compat_fails:
        compat_fails.append("No comparable GPU case rows matched baseline under --require-baseline")

    if data_errs:
        q_out = "fail" if reg_fails else ("baseline_missing_or_incompatible" if (compat_fails and require_baseline) else "unbaselined")
        return q_out, data_errs, reg_fails, (compat_fails if require_baseline else []), approved_ok
    if reg_fails:
        return "fail", [], reg_fails, (compat_fails if require_baseline else []), approved_ok
    if compat_fails and require_baseline:
        return "baseline_missing_or_incompatible", [], [], compat_fails, approved_ok
    if (matched_case_rows > 0 or matched_t90_rows > 0) and not compat_fails:
        return "pass", [], [], [], approved_ok
    return "unbaselined", [], [], [], approved_ok


def compare_against_baseline(
    rows: list[dict[str, Any]],
    t90_list: list[dict[str, Any]],
    baseline_path: pathlib.Path,
    require_baseline: bool,
    *,
    current_profile: str = "partial",
) -> tuple[str, list[str], list[str], list[str]]:
    """Returns (quality_status, data_errors, regression_failures, baseline_compat_failures) (Spec 0374/0383/0389)."""
    q_st, d_err, r_err, c_err, _ = compare_against_baseline_detailed(
        rows, t90_list, baseline_path, require_baseline, current_profile=current_profile
    )
    return q_st, d_err, r_err, c_err


def fmt_opt(val: float | None, pct: bool = False, digits: int = 4) -> str:
    if val is None:
        return "N/A"
    if pct:
        return f"{val * 100.0:.2f}%"
    return f"{val:.{digits}f}"


KL1_DOC = "docs/architecture/gi_reference_known_limitations.md"
KL1_TEXT = (
    "KL-1 (Spec 0379/0383): conservative BOM voxel shells (cell centers up to h*sqrt(3)/2 from the surface, outer voxel corners "
    "< h*sqrt(3)) inflate hit solid angle on curved, sparsely lit geometry ({kl1_numbers}); observed on `S-ADAPT` and on "
    "`pbr_material_demo` `W-ROMA`/`W-DDA`/`S-ROMA` under uniform Fibonacci axes (jointly with probe-grid interpolation). "
    "Informational only; does not alter exit codes or waive regressions. See `{doc}`."
)
KL1_NUMBERS = "CPU model E_vox/E_ana: 48^3 ~1.4, 96^3 ~1.18, 192^3 ~1.1"


def bom_info(gen: dict[str, Any]) -> dict[str, Any]:
    """Row-level BOM annotation (Spec 0379/0383); exports exact voxel_size_xyz when available alongside nominal_voxel_m."""
    roma = gen.get("roma_resolution")
    roma_ok = is_strict_int(roma) and roma > 0
    dims, spacing = gen.get("probe_dims"), safe_float(gen.get("probe_spacing"))
    voxel = None
    if roma_ok and isinstance(dims, list) and dims and is_strict_num(dims[0]) and spacing is not None and spacing > 0.0:
        voxel = round(float(dims[0]) * spacing / roma, 4)
    out: dict[str, Any] = {"roma_resolution": roma if roma_ok else None, "nominal_voxel_m": voxel}

    vhe, vhe_err = _parse_pos_float3(gen.get("volume_half_extents"))
    vxyz, vxyz_err = _parse_pos_float3(gen.get("voxel_size_xyz"))
    if vhe is not None and not vhe_err:
        out["volume_half_extents"] = [round(x, 4) for x in vhe]
        if vxyz is None and not vxyz_err and roma_ok:
            vxyz = (2.0 * vhe[0] / roma, 2.0 * vhe[1] / roma, 2.0 * vhe[2] / roma)
    if vxyz is not None and not vxyz_err:
        out["voxel_size_xyz"] = [round(x, 5) for x in vxyz]
        out["max_voxel_m"] = round(max(vxyz), 4)
    return out


def bom_label(bom: dict[str, Any] | None) -> str:
    bom = bom or {}
    n = bom.get("roma_resolution")
    if n is None:
        return "N/A"
    vxyz = bom.get("voxel_size_xyz")
    if isinstance(vxyz, list) and len(vxyz) == 3 and all(is_strict_num(x) for x in vxyz):
        if max(vxyz) - min(vxyz) <= 5e-4:
            return f"{n}^3 / {float(vxyz[0]):.3f} m"
        return f"{n}^3 / {float(vxyz[0]):.3f}x{float(vxyz[1]):.3f}x{float(vxyz[2]):.3f} m"
    h = bom.get("nominal_voxel_m")
    return f"{n}^3 / {h:.3f} m" if h is not None else f"{n}^3"


def known_limitations(rows: list[dict[str, Any]]) -> list[dict[str, Any]]:
    variants_set: set[str] = set()
    for r in rows:
        ec = r.get("effective_config") or {}
        v = r.get("variant")
        if not isinstance(v, str):
            continue
        if ec.get("surfel_cosine_supplement") is True:
            variants_set.add(v)
        elif r.get("case") == "pbr_material_demo" and v in ("W-DDA", "W-ROMA", "S-ROMA"):
            variants_set.add(v)
    variants = sorted(variants_set, key=lambda v: VARIANT_ORDER.index(v) if v in VARIANT_ORDER else len(VARIANT_ORDER))
    if not variants:
        return []
    return [{"id": "KL-1", "applies_to": variants, "doc": KL1_DOC,
             "text": KL1_TEXT.format(kl1_numbers=KL1_NUMBERS, doc=KL1_DOC)}]


def _parse_expected_spec(
    input_root: pathlib.Path, profile: str, data_errors: list[str]
) -> tuple[dict[tuple[str, str], dict[str, Any]], set[tuple[str, str, str, str]], set[tuple[str, str, str]], list[str]]:
    exp_cases: dict[tuple[str, str], dict[str, Any]] = {}
    exp_controls: set[tuple[str, str, str, str]] = set()
    exp_t90: set[tuple[str, str, str]] = set()
    exp_extra: list[str] = []

    if profile == "smoke":
        exp_cases = {k: dict(v) for k, v in SMOKE_EXPECTED["cases"].items()}
        exp_controls = set(SMOKE_EXPECTED["controls"])
        exp_t90 = set(SMOKE_EXPECTED["t90"])
        exp_extra = list(SMOKE_EXPECTED["extra_checks"])
    elif profile == "full":
        exp_cases = {k: dict(v) for k, v in FULL_EXPECTED["cases"].items()}
        exp_controls = set(FULL_EXPECTED["controls"])
        exp_t90 = set(FULL_EXPECTED["t90"])
        exp_extra = list(FULL_EXPECTED["extra_checks"])

    rm_path = input_root / "run_manifest.json"
    if rm_path.is_file():
        rm, rerr = load_json_strict(rm_path)
        if rerr or not isinstance(rm, dict) or rm.get("schema") != RUN_MANIFEST_SCHEMA:
            data_errors.append(rerr or f"Invalid run_manifest.json in {input_root}")
        else:
            rm_profile = rm.get("profile")
            if profile in ("smoke", "full") and rm_profile != profile:
                data_errors.append(f"Run manifest declares profile='{rm_profile}', cannot evaluate under --profile {profile}")
            if profile == "partial":
                for idx_c, item in enumerate(rm.get("cases", [])):
                    if isinstance(item, dict) and is_nonempty_str(item.get("case")) and is_nonempty_str(item.get("camera")):
                        variants_map = item.get("variants", {})
                        seeds_val = item.get("seeds", 1)
                        if not is_strict_int(seeds_val) or seeds_val < 1:
                            data_errors.append(f"Invalid run_manifest.json cases[{idx_c}].seeds={seeds_val!r}")
                            continue
                        if isinstance(variants_map, dict):
                            exp_cases[(item["case"], item["camera"])] = {
                                "seeds": seeds_val,
                                "alignment": bool(item.get("alignment", False)),
                                "variants": variants_map,
                            }
                for c in rm.get("controls", []):
                    if isinstance(c, dict) and all(is_nonempty_str(c.get(k)) for k in ("kind", "case", "camera", "variant")):
                        exp_controls.add((c["kind"], c["case"], c["camera"], c["variant"]))
                for t in rm.get("t90", []):
                    if isinstance(t, dict) and all(is_nonempty_str(t.get(k)) for k in ("case", "camera", "variant")):
                        exp_t90.add((t["case"], t["camera"], t["variant"]))

    return exp_cases, exp_controls, exp_t90, exp_extra


def evaluate_root(
    input_root: pathlib.Path,
    out_dir: pathlib.Path,
    profile: str = "partial",
    run_id: str | None = None,
    revision: str | None = None,
    baseline_path: pathlib.Path | None = None,
    require_baseline: bool = False,
    repro_path: pathlib.Path | None = None,
    external_failures: list[str] | None = None,
    external_invariant_failures: list[str] | None = None,
    quiet: bool = False,
) -> tuple[dict[str, Any], int]:
    data_errors: list[str] = list(external_failures or [])
    invariant_failures: list[str] = list(external_invariant_failures or [])
    uncertainty_failures: list[str] = []
    baseline_compat_failures: list[str] = []
    rows: list[dict[str, Any]] = []
    controls: list[dict[str, Any]] = []
    t90_experiments: list[dict[str, Any]] = []

    out_dir.mkdir(parents=True, exist_ok=True)
    exp_cases, exp_controls, exp_t90, exp_extra = _parse_expected_spec(input_root, profile, data_errors)

    # Validate --repro (or implicit input_root/repro.json) if provided or required (P1-10).
    effective_repro = repro_path if repro_path is not None else (input_root / "repro.json" if (input_root / "repro.json").is_file() else None)
    if repro_path is not None and not repro_path.is_file():
        data_errors.append(f"Specified --repro file not found: {repro_path}")
    elif effective_repro is not None and effective_repro.is_file():
        rdoc, rerr = load_json_strict(effective_repro)
        if rerr or not isinstance(rdoc, dict):
            data_errors.append(rerr or f"Invalid repro.json: {effective_repro}")
        else:
            ec = rdoc.get("extra_checks", {})
            if not isinstance(ec, dict):
                data_errors.append(f"Invalid extra_checks in {effective_repro}")
            else:
                for ck in exp_extra:
                    info = ec.get(ck)
                    if not isinstance(info, dict) or info.get("passed") is not True:
                        invariant_failures.append(f"Required {profile} check '{ck}' failed or missing in repro.json: {info}")
            cmds = rdoc.get("commands", [])
            if not isinstance(cmds, list):
                data_errors.append(f"Invalid commands list in {effective_repro}")
            else:
                for idx, cmd in enumerate(cmds):
                    if not isinstance(cmd, dict) or not is_strict_int(cmd.get("returncode")):
                        data_errors.append(f"Malformed command entry commands[{idx}] in {effective_repro}")

    cam_dirs: list[pathlib.Path] = []
    if not input_root.is_dir():
        data_errors.append(f"Input root not found: {input_root}")
    else:
        ref_parents = {
            p.parent
            for p in input_root.glob("*/*/ref")
            if p.is_dir() and not p.parent.parent.name.startswith("_")
        }
        gpu_parents = {
            p.parent
            for p in input_root.glob("*/*/gpu")
            if p.is_dir() and not p.parent.parent.name.startswith("_")
        }
        for orphan in sorted(gpu_parents - ref_parents):
            data_errors.append(f"{orphan.parent.name}/{orphan.name}: orphan gpu/ directory without ref/")
        cam_dirs = sorted(ref_parents)
        if not cam_dirs:
            data_errors.append(f"No <case>/<camera>/ref directories found under {input_root}")

    steady_cache: dict[tuple[str, str, str], dict[str, Any]] = {}
    deferred_light_steps: list[dict[str, Any]] = []
    deferred_scale2: list[dict[str, Any]] = []
    detected_revision = revision or "unknown"
    run_identity: dict[str, str] | None = None

    observed_cases: dict[tuple[str, str], dict[str, Any]] = {}

    for cam_dir in cam_dirs:
        case_name = cam_dir.parent.name
        camera_name = cam_dir.name
        exp_cam = exp_cases.get((case_name, camera_name))
        ref_seed_dirs = sorted([d for d in (cam_dir / "ref").iterdir() if d.is_dir() and not d.name.startswith(".tmp_")])
        if not ref_seed_dirs:
            data_errors.append(f"{case_name}/{camera_name}: no seed folders under ref/")
            continue

        refs: list[tuple[pathlib.Path, dict[str, Any], array.array, array.array, bytes, str, int, str]] = []
        for sdir in ref_seed_dirs:
            m, errs = load_manifest(sdir)
            if errs:
                data_errors.extend(errs)
                continue
            gen_r = m["generation"]
            if gen_r.get("kind") != "ref":
                data_errors.append(f"{sdir}: manifest generation.kind != 'ref'")
                continue
            seed_val = gen_r.get("seed")
            if not is_strict_int(seed_val) or str(seed_val) != sdir.name:
                data_errors.append(f"{sdir}: generation.seed={seed_val!r} does not match directory name '{sdir.name}'")
                continue
            direct_mode = gen_r.get("direct_mode")
            if not is_nonempty_str(direct_mode) or direct_mode not in VALID_DIRECT_MODES:
                data_errors.append(f"{sdir}: missing or invalid generation.direct_mode={direct_mode!r}")
                continue
            file_errs = verify_all_manifest_files(sdir, m)
            if file_errs:
                data_errors.extend(file_errs)
                continue
            if detected_revision == "unknown" and is_nonempty_str(gen_r.get("git_sha")):
                detected_revision = str(gen_r["git_sha"])
            gi_arr, e1 = read_checked_array(sdir, m, "gi.f32.bin", "f32", 3, SEMANTIC_DIFFUSE)
            sid_arr, e2 = read_checked_array(sdir, m, "surface_id.i32.bin", "i32", 1, "surface_id")
            msk_bytes, e3 = read_checked_array(sdir, m, "mask.u8.bin", "u8", 1, "pixel_mask")
            if e1 or e2 or e3:
                data_errors.extend(e1 + e2 + e3)
                continue
            assert isinstance(gi_arr, array.array) and isinstance(sid_arr, array.array) and isinstance(msk_bytes, bytes)
            gi_digest = next((f.get("fnv1a64", "") for f in m["files"] if f.get("name") == "gi.f32.bin"), "")
            refs.append((sdir, m, gi_arr, sid_arr, msk_bytes, gi_digest, seed_val, str(direct_mode)))

        if not refs:
            continue

        ref0_dir, ref0_m, ref0_gi, ref0_sid, ref0_mask, ref0_digest, ref0_seed, ref0_dmode = refs[0]
        ref_input = ref0_m["input"]
        ref_input_comp = canonical_input_comparable(ref_input)
        ref_input_id = ref0_m["input_id"]
        w = int(ref_input["width"])
        h = int(ref_input["height"])
        light_scale = float(ref_input["light_scale"])
        lit_scene = light_scale > 0.0 and has_active_lights(ref_input)
        raw_regions = ref_input.get("region_ids", {})
        region_ids: dict[str, int] = raw_regions if isinstance(raw_regions, dict) else {}

        if len(refs) >= 2:
            ref1_dir, ref1_m, ref1_gi, ref1_sid, ref1_mask, ref1_digest, ref1_seed, ref1_dmode = refs[1]
            if ref1_seed == ref0_seed:
                data_errors.append(f"{case_name}/{camera_name}: dual-seed captures share identical seed {ref0_seed}")
                continue
            if ref1_m["input_id"] != ref_input_id or canonical_input_comparable(ref1_m["input"]) != ref_input_comp:
                data_errors.append(f"{case_name}/{camera_name}: dual-seed input mismatch")
                continue
            if ref1_m["generation"].get("backend") != ref0_m["generation"].get("backend"):
                data_errors.append(f"{case_name}/{camera_name}: dual-seed backend mismatch")
                continue
            if ref1_dmode != ref0_dmode:
                data_errors.append(f"{case_name}/{camera_name}: dual-seed direct_mode mismatch ({ref0_dmode} vs {ref1_dmode})")
                continue
            if ref1_m["generation"].get("spp") != ref0_m["generation"].get("spp"):
                data_errors.append(f"{case_name}/{camera_name}: dual-seed spp mismatch")
                continue
            if ref1_mask != ref0_mask or ref1_sid != ref0_sid:
                data_errors.append(f"{case_name}/{camera_name}: dual-seed geometry/mask mismatch")
                continue
            ref_rgb, unc = compute_dual_seed_uncertainty(ref0_gi, ref1_gi, ref0_mask, ref0_sid, region_ids)
            if lit_scene and unc["status"] != "black_reference" and ref1_digest == ref0_digest:
                data_errors.append(f"{case_name}/{camera_name}: dual-seed gi.f32.bin digests are byte-identical on lit scene (copied seed)")
                continue
            ref_seeds = [ref0_seed, ref1_seed]
            ref_digest = f"{ref0_digest}+{ref1_digest}"
            ref_dirs_rel = [rel_posix(ref0_dir, out_dir), rel_posix(ref1_dir, out_dir)]
            if lit_scene and unc["status"] == "black_reference":
                invariant_failures.append(f"{case_name}/{camera_name}: lit scene dual-seed reference is all black")
            elif profile != "smoke" and lit_scene and unc["status"] == "inconclusive_reference":
                uncertainty_failures.append(
                    f"{case_name}/{camera_name}: reference uncertainty U={fmt_opt(unc['U'], True)}, "
                    f"lum_diff={fmt_opt(unc['full_lum_rel_diff'], True)}, failed_regions={unc.get('region_failed', [])}"
                )
        else:
            ref_rgb = ref0_gi
            unc = {
                "status": "smoke_only" if profile == "smoke" else "single_seed",
                "U": None,
                "full_lum_rel_diff": None,
                "region_lum_rel_diff": {},
            }
            ref_seeds = [ref0_seed]
            ref_digest = ref0_digest
            ref_dirs_rel = [rel_posix(ref0_dir, out_dir)]
            if exp_cam is not None and exp_cam.get("seeds", 1) >= 2:
                data_errors.append(f"{case_name}/{camera_name}: expected 2 distinct reference seeds, found {len(refs)}")

        align_info: dict[str, Any] | None = None
        align_dir = cam_dir / "alignment"
        if align_dir.is_dir():
            am, aerrs = load_manifest(align_dir)
            if aerrs:
                data_errors.extend(aerrs)
            elif am["generation"].get("kind") != "alignment":
                data_errors.append(f"{align_dir}: manifest generation.kind != 'alignment'")
            elif am["input_id"] != ref_input_id or canonical_input_comparable(am["input"]) != ref_input_comp:
                data_errors.append(f"{align_dir}: input mismatch vs ref")
            else:
                a_file_errs = verify_all_manifest_files(align_dir, am)
                if a_file_errs:
                    data_errors.extend(a_file_errs)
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
        elif exp_cam is not None and exp_cam.get("alignment", False):
            data_errors.append(f"{case_name}/{camera_name}: missing required alignment/ directory")

        gpu_root = cam_dir / "gpu"
        if not gpu_root.is_dir():
            data_errors.append(f"{case_name}/{camera_name}: missing gpu/ captures (CPU ref alone cannot pass)")
            continue

        variant_dirs = [d for d in gpu_root.iterdir() if d.is_dir() and not d.name.startswith(".tmp_")]
        if not variant_dirs:
            data_errors.append(f"{case_name}/{camera_name}: no variant directories under gpu/")
            continue
        variant_dirs.sort(key=lambda d: (VARIANT_ORDER.index(d.name) if d.name in VARIANT_ORDER else 999, d.name))

        obs_cam = observed_cases.setdefault((case_name, camera_name), {"seeds": len(refs), "alignment": align_info is not None, "variants": {}})
        world_gi_by_trace: dict[int, array.array] = {}
        prev_by_cam: dict[str, Any] | None = None
        cam_grid_ref: dict[str, Any] | None = None

        for vdir in variant_dirs:
            if vdir.name not in VARIANT_CONTRACTS:
                data_errors.append(f"{vdir}: unrecognized GPU variant directory '{vdir.name}'")
                continue
            frame_dirs = sorted([d for d in vdir.iterdir() if d.is_dir() and d.name.startswith("f") and not d.name.startswith(".tmp_")])
            if not frame_dirs:
                data_errors.append(f"{vdir}: no fNNNN frame directories found")
                continue

            loaded_frames: list[tuple[int, pathlib.Path, dict[str, Any], array.array]] = []
            frame_failed = False
            seen_frame_nums: set[int] = set()
            for fdir in frame_dirs:
                if len(fdir.name) < 2 or not fdir.name[1:].isdigit():
                    data_errors.append(f"{fdir}: invalid frame directory name '{fdir.name}'")
                    frame_failed = True
                    continue
                dir_fnum = int(fdir.name[1:])
                gm, gerrs = load_manifest(fdir)
                if gerrs:
                    data_errors.extend(gerrs)
                    frame_failed = True
                    continue
                ggen = gm["generation"]
                if ggen.get("kind") != "gpu":
                    data_errors.append(f"{fdir}: manifest generation.kind={ggen.get('kind')!r} != 'gpu'")
                    frame_failed = True
                    continue
                if ggen.get("variant") != vdir.name:
                    data_errors.append(f"{fdir}: generation.variant={ggen.get('variant')!r} != directory '{vdir.name}'")
                    frame_failed = True
                    continue
                fnum = ggen.get("frame")
                if not is_strict_int(fnum) or fnum != dir_fnum:
                    data_errors.append(f"{fdir}: generation.frame={fnum!r} != directory frame {dir_fnum}")
                    frame_failed = True
                    continue
                if fnum in seen_frame_nums:
                    data_errors.append(f"{fdir}: duplicate frame number {fnum}")
                    frame_failed = True
                    continue
                seen_frame_nums.add(fnum)
                if gm["input_id"] != ref_input_id or canonical_input_comparable(gm["input"]) != ref_input_comp:
                    data_errors.append(f"{fdir}: input mismatch vs ref")
                    frame_failed = True
                    continue
                if ggen.get("primary_semantic") != SEMANTIC_DIFFUSE:
                    data_errors.append(f"{fdir}: primary_semantic '{ggen.get('primary_semantic')}' != '{SEMANTIC_DIFFUSE}'")
                    frame_failed = True
                    continue
                f_all_errs = verify_all_manifest_files(fdir, gm)
                if f_all_errs:
                    data_errors.extend(f_all_errs)
                    frame_failed = True
                    continue
                gpu_gi, e_gi = read_checked_array(fdir, gm, "gi.f32.bin", "f32", 3, SEMANTIC_DIFFUSE)
                if e_gi:
                    data_errors.extend(e_gi)
                    frame_failed = True
                    continue
                assert isinstance(gpu_gi, array.array)
                loaded_frames.append((fnum, fdir, gm, gpu_gi))

            if frame_failed or not loaded_frames:
                continue
            loaded_frames.sort(key=lambda x: x[0])

            # Validate effective_config & 4-layer consistency on EVERY captured frame (Spec 0389 R1 / P0-1).
            final_fnum, final_dir, final_m, final_gi = loaded_frames[-1]
            gen = final_m["generation"]
            seq_kind = gen.get("light_sequence", "static")
            exp_var_cfg = exp_cam["variants"].get(vdir.name) if (exp_cam and isinstance(exp_cam.get("variants"), dict)) else None
            all_frame_data_errs: list[str] = []
            all_frame_inv_errs: list[str] = []
            seq_anchor_gen: dict[str, Any] | None = None
            seq_anchor_name = ""
            for fnum, fdir, fm, _ in loaded_frames:
                fg = fm["generation"]
                fnames = {f["name"] for f in fm.get("files", []) if isinstance(f, dict) and "name" in f}
                frame_has_diag = bool({"ws.f32.bin", "ww.f32.bin", "surfel_gi.f32.bin"} & fnames)
                is_final_frame = (fnum == final_fnum)
                need_frozen_diag = frame_has_diag or (
                    is_final_frame
                    and seq_kind != "light-step"
                    and fg.get("constant_field_override") is None
                    and light_scale > 0.0
                    and (
                        (exp_var_cfg is not None and bool(exp_var_cfg.get("diagnostics", False)))
                        or vdir.name.startswith("S-")
                    )
                )
                d_e, i_e = validate_variant_effective_config(
                    vdir.name, fg, require_active_surfels=is_final_frame, require_frozen_diag=need_frozen_diag
                )
                for msg in d_e:
                    all_frame_data_errs.append(f"{fdir.name}: {msg}")
                for msg in i_e:
                    all_frame_inv_errs.append(f"{fdir.name}: {msg}")

                # Layer 2: Per-sequence invariance across all frames in this variant directory.
                if seq_anchor_gen is None:
                    seq_anchor_gen = fg
                    seq_anchor_name = fdir.name
                else:
                    for skey in SEQ_INVARIANT_KEYS:
                        if (skey in seq_anchor_gen or skey in fg) and fg.get(skey) != seq_anchor_gen.get(skey):
                            all_frame_data_errs.append(
                                f"{fdir.name}: sequence mismatch on '{skey}' ({fg.get(skey)!r} != {seq_anchor_name} {seq_anchor_gen.get(skey)!r})"
                            )

                # Layer 1: Per-run hardware/build/revision consistency across all rows, controls, and light-step.
                cur_id = {k: str(fg.get(k, "")) for k in RUN_IDENTITY_KEYS}
                if all(is_nonempty_str(v) for v in cur_id.values()):
                    if run_identity is None:
                        run_identity = cur_id
                    else:
                        for rk in RUN_IDENTITY_KEYS:
                            if cur_id[rk] != run_identity[rk]:
                                all_frame_data_errs.append(
                                    f"{fdir.name}: per-run mismatch on '{rk}' ({cur_id[rk]!r} != run {run_identity[rk]!r})"
                                )

            # Layer 3: Per-case/camera grid consistency across variants under the same (case, camera).
            if not all_frame_data_errs:
                cur_grid = {gk: gen.get(gk) for gk in GRID_KEYS if gk in gen}
                if cam_grid_ref is None:
                    cam_grid_ref = cur_grid
                else:
                    for gk in GRID_KEYS:
                        if (gk in cam_grid_ref or gk in cur_grid) and cur_grid.get(gk) != cam_grid_ref.get(gk):
                            all_frame_data_errs.append(
                                f"{final_dir.name}: per-case/camera grid mismatch on '{gk}' ({cur_grid.get(gk)!r} != {cam_grid_ref.get(gk)!r})"
                            )

            if all_frame_data_errs:
                for msg in all_frame_data_errs:
                    data_errors.append(f"{case_name}/{camera_name}/{vdir.name}/{msg}")
                continue

            if detected_revision == "unknown" and is_nonempty_str(gen.get("git_sha")):
                detected_revision = str(gen["git_sha"])

            # Standalone T90 light-step sequence.
            if seq_kind == "light-step":
                for msg in all_frame_inv_errs:
                    invariant_failures.append(f"{case_name}/{camera_name}/{vdir.name}/{msg}")
                deferred_light_steps.append(
                    {
                        "case": case_name,
                        "camera": camera_name,
                        "variant": vdir.name,
                        "input_id": ref_input_id,
                        "ref_input": ref_input,
                        "resolution": f"{w}x{h}",
                        "width": w,
                        "height": h,
                        "effective_config": gen,
                        "frames": [(f, arr) for f, _, _, arr in loaded_frames],
                        "mask": ref0_mask,
                        "surface_ids": ref0_sid,
                        "region_ids": region_ids,
                        "ref_rgb": ref_rgb,
                        "gpu_dir": rel_posix(final_dir, out_dir),
                    }
                )
                continue

            # Constant-field control: strict per-channel RGB validation (P1-6).
            const_override = gen.get("constant_field_override")
            if const_override is not None:
                if not is_strict_num(const_override) or float(const_override) < 0.0:
                    data_errors.append(f"{final_dir}: invalid constant_field_override={const_override!r}")
                    continue
                l0 = float(const_override)
                inv_c = list(all_frame_inv_errs)
                bw_id = region_ids.get("back_wall", -1)
                if not is_strict_int(bw_id) or bw_id < 0:
                    inv_c.append("constant_field requires valid back_wall region_id")
                rgb_sums = [0.0, 0.0, 0.0]
                bw_cnt = 0
                for i in range(w * h):
                    if not is_primary_mask(ref0_mask[i]):
                        continue
                    if is_strict_int(bw_id) and bw_id >= 0 and int(ref0_sid[i]) != bw_id:
                        continue
                    rgb_sums[0] += float(final_gi[3 * i + 0])
                    rgb_sums[1] += float(final_gi[3 * i + 1])
                    rgb_sums[2] += float(final_gi[3 * i + 2])
                    bw_cnt += 1
                if bw_cnt == 0:
                    inv_c.append("constant_field back_wall ROI has zero valid pixels")
                    obs_rgb = [0.0, 0.0, 0.0]
                else:
                    obs_rgb = [c / bw_cnt for c in rgb_sums]
                mean_bw = lum(obs_rgb[0], obs_rgb[1], obs_rgb[2])
                expected = 0.73 * l0
                tol_c = max(0.01, 0.02 * expected)
                max_ch_err = max(abs(c - expected) for c in obs_rgb)
                rel_err = max_ch_err / max(expected, 1e-6)
                if max_ch_err > tol_c:
                    inv_c.append(
                        f"constant_field L0={l0}: back_wall RGB={[round(c, 5) for c in obs_rgb]} "
                        f"vs expected {expected:.5f} (max_ch_err={max_ch_err:.5f} > tol={tol_c:.5f})"
                    )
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
                        "observed_white_rgb": obs_rgb,
                        "rel_err": rel_err,
                        "status": "fail" if inv_c else "pass",
                        "artifacts": {"gpu_dir": rel_posix(final_dir, out_dir)},
                    }
                )
                continue

            # Diagnostics validation on final frame (P1-5).
            is_surfel = vdir.name.startswith("S-")
            file_names = {f["name"] for f in final_m["files"] if isinstance(f, dict) and "name" in f}
            has_any_diag = bool({"ws.f32.bin", "ww.f32.bin", "surfel_gi.f32.bin"} & file_names)
            exp_var = exp_cam["variants"].get(vdir.name) if (exp_cam and isinstance(exp_cam.get("variants"), dict)) else None
            need_diag = has_any_diag or (exp_var is not None and exp_var.get("diagnostics", False)) or (is_surfel and light_scale > 0.0)

            ws_arr: array.array | None = None
            ww_arr: array.array | None = None
            surfel_gi_arr: array.array | None = None
            if need_diag:
                missing_diag = [fn for fn in ("ws.f32.bin", "ww.f32.bin") if fn not in file_names]
                if is_surfel and "surfel_gi.f32.bin" not in file_names:
                    missing_diag.append("surfel_gi.f32.bin")
                if missing_diag:
                    data_errors.append(f"{final_dir}: missing required diagnostic files {missing_diag}")
                    continue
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

            # Zero-light black control: BOTH ref and gpu must be <= 1e-5 with valid config (P1-6).
            if light_scale == 0.0:
                metrics_z, _, inv_z = compute_metrics(
                    ref_rgb, final_gi, ref0_mask, ref0_sid, w, h, region_ids, ws_arr, ww_arr, surfel_gi_arr,
                    expect_lit=False, is_surfel_variant=is_surfel,
                )
                inv_z = list(all_frame_inv_errs) + inv_z
                if metrics_z["ref_max_abs"] > 1e-5:
                    inv_z.append(f"Zero-light black control ref_max_abs={metrics_z['ref_max_abs']:.6g} > 1e-5")
                if metrics_z["gpu_max_abs"] > 1e-5:
                    inv_z.append(f"Zero-light black control gpu_max_abs={metrics_z['gpu_max_abs']:.6g} > 1e-5")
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
                        "ref_max_abs": metrics_z["ref_max_abs"],
                        "gpu_max_abs": metrics_z["gpu_max_abs"],
                        "ref_mean_Y": metrics_z["ref_mean_Y"],
                        "gpu_mean_Y": metrics_z["gpu_mean_Y"],
                        "status": "fail" if inv_z else "pass",
                        "artifacts": {"gpu_dir": rel_posix(final_dir, out_dir)},
                    }
                )
                continue

            tmode = int(gen["trace_mode"])
            if not is_surfel:
                world_gi_by_trace[tmode] = final_gi
            sibling_world = world_gi_by_trace.get(tmode) if is_surfel else None

            metrics, mask_counts, inv_errs = compute_metrics(
                ref_rgb, final_gi, ref0_mask, ref0_sid, w, h, region_ids, ws_arr, ww_arr, surfel_gi_arr,
                expect_lit=lit_scene, is_surfel_variant=is_surfel, world_gi_sibling=sibling_world,
            )
            inv_errs = list(all_frame_inv_errs) + inv_errs

            # Required ROI checks on canonical Cornell cases (C-07) & offscreen_red bleed check (P1-6).
            if case_name in ("cornell", "cornell_partition") and camera_name == "front":
                if metrics["contact_pixels"] == 0:
                    inv_errs.append(f"Required contact band C is empty on {case_name}/front")
                for req_reg in ("red_wall", "floor", "back_wall"):
                    if metrics["regions"].get(req_reg) is None:
                        inv_errs.append(f"Required ROI '{req_reg}' is empty on {case_name}/front")
            if case_name == "cornell" and camera_name == "offscreen_red":
                gr, gg, gb = metrics["gpu_mean_rgb"]
                if not (gr > gg and gr > gb):
                    inv_errs.append(f"offscreen_red missing red bleed: gpu_mean_rgb=({gr:.5f}, {gg:.5f}, {gb:.5f})")

            for e in inv_errs:
                invariant_failures.append(f"{case_name}/{camera_name}/{vdir.name}/{final_dir.name}: {e}")

            temporal, temp_data_errs = compute_temporal_stats(
                [(f, arr) for f, _, _, arr in loaded_frames], ref_rgb, ref0_mask, metrics["white_point_W"]
            )
            for msg in temp_data_errs:
                data_errors.append(f"{case_name}/{camera_name}/{vdir.name}: {msg}")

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

            frame_dirs_rel = {f: rel_posix(fd, out_dir) for f, fd, _, _ in loaded_frames}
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
                "ref_direct_mode": ref0_dmode,
                "ref_digest": ref_digest,
                "integrator_model": ref_input.get("integrator_model"),
                "material_policy": ref_input.get("material_policy"),
                "normal_policy": ref_input.get("normal_policy"),
                "effective_config": gen,
                "bom": bom_info(gen),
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
                    "gpu_frame_dirs": {str(f): p for f, p in frame_dirs_rel.items()},
                    "alignment_dir": rel_posix(align_dir, out_dir) if align_dir.is_dir() else None,
                },
            }

            if light_scale == 2.0 and case_name.endswith("_light2"):
                deferred_scale2.append(
                    {
                        "row": row,
                        "ref_input": ref_input,
                        "mask": ref0_mask,
                        "surface_ids": ref0_sid,
                    }
                )
                continue

            obs_cam["variants"][vdir.name] = {"frames": [f for f, _, _, _ in loaded_frames], "diagnostics": ws_arr is not None and ww_arr is not None}
            rows.append(row)
            prev_by_cam = row
            if light_scale == 1.0:
                steady_cache[(case_name, camera_name, vdir.name)] = {
                    "row": row,
                    "ref_input": ref_input,
                    "frames": [(f, arr) for f, _, _, arr in loaded_frames],
                    "ref_rgb": ref_rgb,
                    "mask": ref0_mask,
                    "surface_ids": ref0_sid,
                    "region_ids": region_ids,
                }

    def _check_anchor_compat(
        label: str,
        exp_inp: dict[str, Any],
        exp_ec: dict[str, Any],
        exp_mask: bytes,
        exp_sid: array.array,
        st_entry: dict[str, Any],
    ) -> list[str]:
        """Layer 4: Cross-experiment anchor compatibility (device, projection, geometry, mask, policies, grid)."""
        errs: list[str] = []
        anc_inp = st_entry["ref_input"]
        anc_ec = st_entry["row"]["effective_config"]
        for ik in ("width", "height", "view_matrix", "projection_matrix", "near_z", "far_z",
                   "geometry_digest", "material_policy", "normal_policy", "integrator_model", "direct_light_policy"):
            if exp_inp.get(ik) != anc_inp.get(ik):
                errs.append(f"{label}: anchor mismatch on input.{ik}")
        if exp_mask != st_entry["mask"] or exp_sid != st_entry["surface_ids"]:
            errs.append(f"{label}: anchor geometry/mask/surface_id pixel mismatch")
        for ek in (*RUN_IDENTITY_KEYS, *GRID_KEYS):
            if (ek in exp_ec or ek in anc_ec) and exp_ec.get(ek) != anc_ec.get(ek):
                errs.append(f"{label}: anchor mismatch on effective_config.{ek} ({exp_ec.get(ek)!r} != {anc_ec.get(ek)!r})")
        return errs

    # Evaluate deferred 2x light-scale controls: MUST have paired 1x anchor at matching frame & compatible geometry/grid (Spec 0389 R1).
    for item2 in deferred_scale2:
        row2 = item2["row"]
        base_case = row2["case"][: -len("_light2")]
        st = steady_cache.get((base_case, row2["camera"], row2["variant"]))
        ctrl: dict[str, Any] = {
            "kind": "light_scale_2x",
            "case": row2["case"],
            "camera": row2["camera"],
            "variant": row2["variant"],
            "frame": row2["frame"],
            "gpu_2x_Y": row2["metrics"]["gpu_mean_Y"],
            "ref_2x_Y": row2["metrics"]["ref_mean_Y"],
            "status": "fail",
            "artifacts": row2["artifacts"],
        }
        if st is None:
            invariant_failures.append(f"{row2['case']}/{row2['camera']}/{row2['variant']}: missing paired 1x anchor '{base_case}'")
        else:
            anc_errs = _check_anchor_compat(
                f"{row2['case']}/{row2['camera']}/{row2['variant']}",
                item2["ref_input"],
                row2["effective_config"],
                item2["mask"],
                item2["surface_ids"],
                st,
            )
            if anc_errs:
                data_errors.extend(anc_errs)
                controls.append(ctrl)
                continue
            st_frames = dict(st["frames"])
            target_f = row2["frame"]
            anchor_arr = st_frames.get(target_f)
            if anchor_arr is None:
                invariant_failures.append(
                    f"{row2['case']}/{row2['camera']}/{row2['variant']}: 1x anchor '{base_case}' missing matching frame f{target_f:04d}"
                )
            else:
                msk1 = st["mask"]
                p_idx = [i for i, b in enumerate(msk1) if is_primary_mask(b)]
                y1_g = sum(lum(float(anchor_arr[3 * i]), float(anchor_arr[3 * i + 1]), float(anchor_arr[3 * i + 2])) for i in p_idx) / max(len(p_idx), 1)
                y1_r = st["row"]["metrics"]["ref_mean_Y"]
                gpu_ratio = (row2["metrics"]["gpu_mean_Y"] / y1_g) if y1_g > 1e-8 else None
                ref_ratio = (row2["metrics"]["ref_mean_Y"] / y1_r) if y1_r > 1e-8 else None
                ctrl["gpu_ratio_2x_over_1x"] = gpu_ratio
                ctrl["ref_ratio_2x_over_1x"] = ref_ratio
                if gpu_ratio is None or abs(gpu_ratio - 2.0) > 0.15:
                    invariant_failures.append(f"{row2['case']}: 2x GPU scaling ratio={gpu_ratio} outside [1.85, 2.15]")
                elif ref_ratio is None or abs(ref_ratio - 2.0) > 0.15:
                    invariant_failures.append(f"{row2['case']}: 2x Ref scaling ratio={ref_ratio} outside [1.85, 2.15]")
                else:
                    ctrl["status"] = "pass"
        controls.append(ctrl)

    # Evaluate deferred T90 light-step experiments: require complete post-step frames 17..48 & paired steady Y1 (P1-7).
    for ls in deferred_light_steps:
        base_case = ls["case"][: -len("_light_step")] if ls["case"].endswith("_light_step") else ls["case"]
        st = steady_cache.get((base_case, ls["camera"], ls["variant"]))
        roi_id = ls["region_ids"].get("back_wall", -1)
        msk = ls["mask"]
        sids = ls["surface_ids"]
        if not is_strict_int(roi_id) or roi_id < 0:
            invariant_failures.append(f"{ls['case']}: missing back_wall region_id for T90 ROI")
            continue
        roi_idx = [i for i, b in enumerate(msk) if is_primary_mask(b) and int(sids[i]) == roi_id]
        if not roi_idx:
            invariant_failures.append(f"{ls['case']}: empty T90 back_wall ROI")
            continue

        def roi_mean(arr: list[float] | array.array) -> float:
            return sum(lum(float(arr[3 * i]), float(arr[3 * i + 1]), float(arr[3 * i + 2])) for i in roi_idx) / len(roi_idx)

        frame_map = {f: arr for f, arr in ls["frames"]}
        if 16 not in frame_map:
            data_errors.append(f"{ls['case']}: missing warmup frame f0016 for T90 Y0")
            continue
        missing_post = [f for f in T90_POST_STEP_FRAMES if f not in frame_map]
        if missing_post:
            data_errors.append(
                f"{ls['case']}: incomplete T90 post-step frames 17..50 (missing {len(missing_post)} frames, e.g. {missing_post[:5]})"
            )
            continue

        y0 = roi_mean(frame_map[16])
        step_series = [(f - 16, roi_mean(frame_map[f])) for f in T90_POST_STEP_FRAMES]

        if st is None:
            invariant_failures.append(f"{ls['case']}/{ls['camera']}/{ls['variant']}: missing paired steady-state 1x anchor '{base_case}' for T90 Y1")
            t90_experiments.append(
                {
                    "case": ls["case"],
                    "base_case": base_case,
                    "camera": ls["camera"],
                    "variant": ls["variant"],
                    "resolution": ls["resolution"],
                    "input_id": ls["input_id"],
                    "effective_config": ls["effective_config"],
                    "Y0": y0,
                    "Y1": 0.0,
                    "Y_ref_roi": roi_mean(ls["ref_rgb"]),
                    "steady_bias_vs_ref": None,
                    "response_amplitude": 0.0,
                    "white_point_W": 0.0,
                    "t90_frames": None,
                    "t90_display": "N/A (missing steady Y1)",
                    "status": "missing_steady_state",
                    "roi_pixels": len(roi_idx),
                    "step_series": [{"step": s, "mean_Y": v} for s, v in step_series],
                    "artifacts": {"gpu_dir": ls["gpu_dir"]},
                }
            )
            continue

        st_map = dict(st["frames"])
        anc_errs = _check_anchor_compat(
            f"{ls['case']}/{ls['camera']}/{ls['variant']}",
            ls["ref_input"],
            ls["effective_config"],
            msk,
            sids,
            st,
        )
        st_roi_id = st["region_ids"].get("back_wall", -1)
        if st_roi_id != roi_id:
            anc_errs.append(f"{ls['case']}: back_wall region_id={roi_id} != anchor {st_roi_id}")
        if anc_errs:
            data_errors.extend(anc_errs)
            continue
        if not all(f in st_map for f in TRAILING_FRAMES):
            data_errors.append(f"{ls['case']}: steady-state anchor '{base_case}' missing full trailing frames 25..32 for T90 Y1")
            continue
        y1 = sum(roi_mean(st_map[f]) for f in TRAILING_FRAMES) / float(len(TRAILING_FRAMES))
        w_pt = st["row"]["metrics"]["white_point_W"]
        y_ref_roi = roi_mean(st["ref_rgb"])

        t90_res = compute_t90_metric(y0, y1, step_series, w_pt, y_ref_roi)
        t90_res.update(
            {
                "case": ls["case"],
                "base_case": base_case,
                "camera": ls["camera"],
                "variant": ls["variant"],
                "resolution": ls["resolution"],
                "input_id": ls["input_id"],
                "effective_config": ls["effective_config"],
                "roi_pixels": len(roi_idx),
                "artifacts": {"gpu_dir": ls["gpu_dir"]},
            }
        )
        if t90_res["status"] == "no_effective_response":
            invariant_failures.append(f"{ls['case']}: T90 no_effective_response (|Y1-Y0| < 0.01W)")
        t90_experiments.append(t90_res)

    # Enforce expected completeness matrix for smoke / full / run_manifest (P0-2).
    for ck, cspec in sorted(exp_cases.items()):
        obs = observed_cases.get(ck)
        if obs is None:
            data_errors.append(f"Missing expected {profile} case '{ck[0]}/{ck[1]}'")
            continue
        if obs["seeds"] < cspec.get("seeds", 1):
            data_errors.append(f"{ck[0]}/{ck[1]}: expected {cspec['seeds']} reference seeds, found {obs['seeds']}")
        if cspec.get("alignment", False) and not obs["alignment"]:
            data_errors.append(f"{ck[0]}/{ck[1]}: missing required alignment pass")
        for vname, vspec in sorted(cspec.get("variants", {}).items()):
            ov = obs["variants"].get(vname)
            if ov is None:
                data_errors.append(f"{ck[0]}/{ck[1]}: missing expected variant '{vname}'")
                continue
            exp_frames = vspec.get("frames", [])
            missing_f = sorted(set(exp_frames) - set(ov["frames"]))
            if missing_f:
                data_errors.append(f"{ck[0]}/{ck[1]}/{vname}: missing expected frames {missing_f}")
            if vspec.get("diagnostics", False) and not ov["diagnostics"]:
                data_errors.append(f"{ck[0]}/{ck[1]}/{vname}: missing required diagnostics (ws/ww)")

    obs_controls = {(c["kind"], c["case"], c["camera"], c["variant"]) for c in controls}
    for req_ctrl in sorted(exp_controls - obs_controls):
        data_errors.append(f"Missing expected {profile} control {req_ctrl}")
    obs_t90 = {(t["case"], t["camera"], t["variant"]) for t in t90_experiments}
    for req_t90 in sorted(exp_t90 - obs_t90):
        data_errors.append(f"Missing expected {profile} T90 experiment {req_t90}")

    if profile == "full":
        exp_row_ids = {(ck[0], ck[1], vn) for ck, cs in exp_cases.items() for vn in cs.get("variants", {})}
        seen_row_ids: set[tuple[str, str, str]] = set()
        for r in rows:
            rid = (r["case"], r["camera"], r["variant"])
            if rid in seen_row_ids:
                data_errors.append(f"Duplicate full row identity: {rid}")
            seen_row_ids.add(rid)
        for extra_rid in sorted(seen_row_ids - exp_row_ids):
            data_errors.append(f"Unexpected extra row in full profile: {extra_rid}")
        for extra_ctrl in sorted(obs_controls - exp_controls):
            data_errors.append(f"Unexpected extra control in full profile: {extra_ctrl}")
        for extra_t90 in sorted(obs_t90 - exp_t90):
            data_errors.append(f"Unexpected extra T90 in full profile: {extra_t90}")

    if not rows and not controls and not t90_experiments and not data_errors:
        data_errors.append("No valid GPU comparison rows produced")

    # Baseline comparison (if supplied or required).
    quality_status = "unbaselined"
    regression_failures: list[str] = []
    baseline_approved: bool | None = None
    if baseline_path is not None:
        quality_status, b_data, regression_failures, baseline_compat_failures, b_ok = compare_against_baseline_detailed(
            rows, t90_experiments, baseline_path, require_baseline, current_profile=profile
        )
        baseline_approved = b_ok
        data_errors.extend(b_data)
    elif require_baseline:
        quality_status = "baseline_missing_or_incompatible"
        baseline_compat_failures.append("--require-baseline specified without --baseline <path>")

    # Exit-code priority strictly 2 -> 1 -> 3 -> 0 (Spec 0371/0374/0389 R3).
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

    if exit_code == 2:
        signoff_status = "error"
    elif exit_code == 1:
        signoff_status = "fail"
    elif exit_code == 3:
        signoff_status = "not_qualified"
    elif profile == "smoke":
        signoff_status = "smoke_only"
    elif profile == "partial":
        signoff_status = "partial_only"
    elif quality_status == "pass" and baseline_approved is True:
        signoff_status = "pass"
    else:
        signoff_status = "diagnostic_only"

    summary = {
        "schema": COMPARE_SCHEMA,
        "run_id": run_id or datetime.datetime.now(datetime.timezone.utc).strftime("%Y%m%dT%H%M%SZ"),
        "revision": detected_revision,
        "profile": profile,
        "tool_status": "fail" if (data_errors or invariant_failures) else "pass",
        "reference_status": ref_status,
        "quality_status": quality_status,
        "baseline_approved": baseline_approved,
        "signoff_status": signoff_status,
        "exit_code": exit_code,
        "cases": rows,
        "known_limitations": known_limitations(rows),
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

    md = [
        f"# GI Algorithm Reference Comparison Summary ({profile})",
        f"- Run: `{summary['run_id']}` | Rev: `{summary['revision']}` | Profile: `{profile}` | "
        f"Sign-off: `{signoff_status}` | Tool: `{summary['tool_status']}` | Reference: `{ref_status}` | "
        f"Quality: `{quality_status}` | Approved Baseline: `{baseline_approved}` | Exit: `{exit_code}`",
        "",
        "| Case / Camera | Res | BOM | Variant | Frame | Valid px | Ref Y | GPU Y | NRMSE | Bias | Contact MAE/W | Dark Exc | Jitter/W | ws>0.05 | U (2-seed) |",
        "|---|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|",
    ]
    for r in rows:
        m = r["metrics"]
        cov = m["coverage"]
        temp = r.get("temporal") or {}
        ws_str = fmt_opt(cov["ws_gt_0_05_ratio"], pct=True) if cov else "N/A"
        md.append(
            f"| `{r['case']}/{r['camera']}` | `{r['resolution']}` | `{bom_label(r.get('bom'))}` | `{r['variant']}` | {r['frame']} | "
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

    if summary["known_limitations"]:
        md.extend(["", "## Known Limitations"])
        for kl in summary["known_limitations"]:
            md.append(f"- {kl['text']} Applies to: `{'`, `'.join(kl['applies_to'])}`.")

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
    # Atomic publish with summary.json committed last so interrupted runs never leave a stale pass summary (Spec 0389 R3).
    write_text_atomic(out_dir / "summary.md", md_text)
    write_text_atomic(out_dir / "summary.json", json.dumps(summary, indent=2) + "\n")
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
    parser.add_argument("--repro", default=None, help="Optional repro.json path for check verification")
    parser.add_argument("--baseline", default=None, help="Optional approved summary.json baseline path")
    parser.add_argument("--require-baseline", action="store_true", help="Exit 3 if baseline missing or incompatible")
    args = parser.parse_args()
    try:
        _, rc = evaluate_root(
            pathlib.Path(args.input),
            pathlib.Path(args.out),
            profile=args.profile,
            run_id=args.run_id,
            revision=args.revision,
            repro_path=pathlib.Path(args.repro) if args.repro else None,
            baseline_path=pathlib.Path(args.baseline) if args.baseline else None,
            require_baseline=args.require_baseline,
        )
    except OSError as exc:
        print(f"compare.py I/O error: {exc}", file=sys.stderr)
        return 2
    return rc


if __name__ == "__main__":
    raise SystemExit(main())
