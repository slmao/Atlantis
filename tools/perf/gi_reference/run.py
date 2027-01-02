#!/usr/bin/env python3
"""Spec 0371/0374 / ADR 0401/0404: Batch orchestrator for GI Algorithm Reference smoke and full profiles."""
from __future__ import annotations

import argparse
import array
import datetime
import json
import os
import pathlib
import platform
import shutil
import subprocess
import sys
import time
from typing import Any

SCRIPT_DIR = pathlib.Path(__file__).resolve().parent
REPO_ROOT = SCRIPT_DIR.parents[2]
if str(SCRIPT_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPT_DIR))

from compare import (  # noqa: E402
    FULL_CAPTURE_FRAMES,
    RUN_MANIFEST_SCHEMA,
    SEMANTIC_DIFFUSE,
    compute_alignment,
    compute_dual_seed_uncertainty,
    compute_metrics,
    evaluate_root,
    is_primary_mask,
    load_manifest,
    read_checked_array,
    write_text_atomic,
)
from report import generate_report  # noqa: E402


class OutputDirLockError(RuntimeError):
    """Raised when exclusive cross-process ownership of --out cannot be acquired."""


class OutputDirLock:
    """Exclusive cross-process lock placed beside --out so concurrent runs never interleave (Spec 0389 R3)."""

    def __init__(self, out_root: pathlib.Path, run_id: str) -> None:
        self.out_root = out_root.resolve()
        self.run_id = run_id
        self.lock_path = self.out_root.parent / f".{self.out_root.name}.atlantis_gi_ref.lock"
        self.owner_payload = json.dumps({"pid": os.getpid(), "run_id": run_id, "target": str(self.out_root)}) + "\n"
        self._acquired = False

    def acquire(self) -> None:
        self.lock_path.parent.mkdir(parents=True, exist_ok=True)
        try:
            fd = os.open(str(self.lock_path), os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o644)
        except FileExistsError as exc:
            holder = ""
            try:
                holder = self.lock_path.read_text(encoding="utf-8").strip()
            except OSError:
                pass
            raise OutputDirLockError(
                f"--out directory is locked by another active run ({self.lock_path}): {holder or 'lock exists'}"
            ) from exc
        except OSError as exc:
            raise OutputDirLockError(f"cannot create output lock {self.lock_path}: {exc}") from exc
        try:
            os.write(fd, self.owner_payload.encode("utf-8"))
            os.fsync(fd)
        finally:
            os.close(fd)
        self._acquired = True

    def release(self) -> None:
        if not self._acquired:
            return
        self._acquired = False
        try:
            if self.lock_path.is_file() and self.lock_path.read_text(encoding="utf-8") == self.owner_payload:
                self.lock_path.unlink()
        except OSError:
            pass

    def __enter__(self) -> OutputDirLock:
        self.acquire()
        return self

    def __exit__(self, exc_type: Any, exc: Any, tb: Any) -> None:
        self.release()

PBR_MATERIAL_DEMO_GUID = "780ac134-4b99-423c-a89c-3b4f19b73b85"
SEED_A = 20261220
SEED_B = 249083
MAX_LOG_CHARS = 65536

VALID_CASE_TOKENS = {
    "cornell",
    "cornell/front",
    "cornell/offscreen_red",
    "cornell_partition",
    "cornell_partition/front",
    "mesh_room",
    "mesh_room/front",
    "pbr_material_demo",
    "pbr_material_demo/active",
    "controls",
}


def detect_git_sha() -> str:
    try:
        out = subprocess.check_output(["git", "rev-parse", "--short", "HEAD"], cwd=REPO_ROOT, text=True, stderr=subprocess.DEVNULL)
        return out.strip() or "unknown"
    except Exception:
        return "unknown"


def resolve_binary(build_dir: pathlib.Path, config: str, name: str) -> pathlib.Path | None:
    ext = ".exe" if os.name == "nt" else ""
    candidates: list[pathlib.Path] = []
    if config:
        candidates.append(build_dir / "tests" / "runtime" / config / f"{name}{ext}")
    candidates.append(build_dir / "tests" / "runtime" / f"{name}{ext}")
    if not config and os.name == "nt":
        for cfg in ("Release", "Debug"):
            candidates.append(build_dir / "tests" / "runtime" / cfg / f"{name}{ext}")
    for c in candidates:
        if c.is_file():
            return c.resolve()
    return None


def _clip_stream(text: str) -> str:
    if len(text) <= MAX_LOG_CHARS:
        return text
    return text[: MAX_LOG_CHARS // 2] + "\n... [truncated] ...\n" + text[-(MAX_LOG_CHARS // 2) :]


def run_cmd(argv: list[str], records: list[dict[str, Any]], label: str) -> tuple[int, str, str]:
    t0 = time.monotonic()
    try:
        proc = subprocess.run(argv, capture_output=True, text=True, check=False)
        rc = proc.returncode
        out_s = proc.stdout
        err_s = proc.stderr
    except OSError as exc:
        rc = 127
        out_s = ""
        err_s = str(exc)
    elapsed = time.monotonic() - t0
    records.append(
        {
            "label": label,
            "argv": argv,
            "returncode": rc,
            "elapsed_s": round(elapsed, 4),
            "stdout": _clip_stream(out_s) if out_s else "",
            "stderr": _clip_stream(err_s) if err_s else "",
        }
    )
    return rc, out_s, err_s


def run_dual_seed_adaptive_ref(
    ref_bin: pathlib.Path,
    base_args: list[str],
    out_root: pathlib.Path,
    case_name: str,
    camera_name: str,
    start_spp: int,
    max_spp: int,
    threads: int,
    git_sha: str,
    records: list[dict[str, Any]],
    data_failures: list[str],
    invariant_failures: list[str],
) -> bool:
    spp = start_spp
    while True:
        ok_both = True
        for seed in (SEED_A, SEED_B):
            argv = [
                str(ref_bin),
                *base_args,
                "--spp", str(spp),
                "--seed", str(seed),
                "--threads", str(threads),
                "--git-sha", git_sha,
                "--out", str(out_root),
            ]
            rc, _, err = run_cmd(argv, records, f"ref:{case_name}/{camera_name}:spp{spp}:s{seed}")
            if rc != 0:
                data_failures.append(f"ref {case_name}/{camera_name} seed={seed} spp={spp} failed (rc={rc}): {err.strip()}")
                ok_both = False
        if not ok_both:
            return False

        dir_a = out_root / case_name / camera_name / "ref" / str(SEED_A)
        dir_b = out_root / case_name / camera_name / "ref" / str(SEED_B)
        ma, ea = load_manifest(dir_a)
        mb, eb = load_manifest(dir_b)
        if ea or eb:
            data_failures.extend(ea + eb)
            return False
        ga, e1 = read_checked_array(dir_a, ma, "gi.f32.bin", "f32", 3, SEMANTIC_DIFFUSE)
        gb, e2 = read_checked_array(dir_b, mb, "gi.f32.bin", "f32", 3, SEMANTIC_DIFFUSE)
        sid, e3 = read_checked_array(dir_a, ma, "surface_id.i32.bin", "i32", 1, "surface_id")
        msk, e4 = read_checked_array(dir_a, ma, "mask.u8.bin", "u8", 1, "pixel_mask")
        if e1 or e2 or e3 or e4:
            data_failures.extend(e1 + e2 + e3 + e4)
            return False
        assert isinstance(ga, array.array) and isinstance(gb, array.array) and isinstance(sid, array.array) and isinstance(msk, bytes)
        _, unc = compute_dual_seed_uncertainty(ga, gb, msk, sid, ma.get("input", {}).get("region_ids", {}))
        if unc["status"] == "black_reference":
            invariant_failures.append(f"ref {case_name}/{camera_name} produced all-black reference on lit scene (spp={spp})")
            return False
        if unc["status"] == "converged" or spp >= max_spp:
            return True
        spp = min(spp * 2, max_spp)


def run_bvh_smoke_crosscheck(
    ref_bin: pathlib.Path, out_root: pathlib.Path, threads: int, git_sha: str, records: list[dict[str, Any]]
) -> tuple[bool, dict[str, Any]]:
    """Pure-CPU analytic vs triangle-BVH smoke cross-check (full M + interior, 40x30 @ 128 spp, P1-3)."""
    tmp = out_root / "_bvh_crosscheck"
    if tmp.exists():
        shutil.rmtree(tmp)
    for backend, case_tag, extra in [
        ("analytic", "analytic_40x30", []),
        ("bvh", "bvh_40x30", ["--direct-mode", "cornell-grid4"]),
    ]:
        argv = [
            str(ref_bin),
            "--scene", "cornell",
            "--case", case_tag,
            "--camera", "front",
            "--backend", backend,
            *extra,
            "--width", "40",
            "--height", "30",
            "--spp", "128",
            "--seed", str(SEED_A),
            "--threads", str(threads),
            "--git-sha", git_sha,
            "--out", str(tmp),
        ]
        rc, _, err = run_cmd(argv, records, f"smoke_bvh_crosscheck:{backend}")
        if rc != 0:
            return False, {"error": f"{backend} exited {rc}: {err.strip()}"}

    da = tmp / "analytic_40x30" / "front" / "ref" / str(SEED_A)
    db = tmp / "bvh_40x30" / "front" / "ref" / str(SEED_A)
    ma, ea = load_manifest(da)
    mb, eb = load_manifest(db)
    if ea or eb:
        return False, {"error": "; ".join(ea + eb)}
    ga, e1 = read_checked_array(da, ma, "gi.f32.bin", "f32", 3, SEMANTIC_DIFFUSE)
    gb, e2 = read_checked_array(db, mb, "gi.f32.bin", "f32", 3, SEMANTIC_DIFFUSE)
    sid_a, e3 = read_checked_array(da, ma, "surface_id.i32.bin", "i32", 1, "surface_id")
    sid_b, e4 = read_checked_array(db, mb, "surface_id.i32.bin", "i32", 1, "surface_id")
    msk_a, e5 = read_checked_array(da, ma, "mask.u8.bin", "u8", 1, "pixel_mask")
    msk_b, e6 = read_checked_array(db, mb, "mask.u8.bin", "u8", 1, "pixel_mask")
    if (
        e1 or e2 or e3 or e4 or e5 or e6
        or not isinstance(ga, array.array) or not isinstance(gb, array.array)
        or not isinstance(sid_a, array.array) or not isinstance(sid_b, array.array)
        or not isinstance(msk_a, bytes) or not isinstance(msk_b, bytes)
    ):
        return False, {"error": "; ".join(e1 + e2 + e3 + e4 + e5 + e6)}

    align = compute_alignment(sid_a, sid_b, 40, 30)
    reg_ids = ma.get("input", {}).get("region_ids", {})
    full_metrics, _, _ = compute_metrics(ga, gb, msk_a, sid_a, 40, 30, reg_ids, None, None)

    interior_mask = bytearray(40 * 30)
    for y in range(30):
        for x in range(40):
            i = y * 40 + x
            if not (is_primary_mask(msk_a[i]) and is_primary_mask(msk_b[i]) and sid_a[i] == sid_b[i]):
                continue
            is_bound = any(
                0 <= x + dx < 40 and 0 <= y + dy < 30 and sid_a[(y + dy) * 40 + (x + dx)] != sid_a[i]
                for dy in (-1, 0, 1)
                for dx in (-1, 0, 1)
            )
            if not is_bound:
                interior_mask[i] = msk_a[i]
    int_metrics, _, _ = compute_metrics(ga, gb, bytes(interior_mask), sid_a, 40, 30, reg_ids, None, None)

    full_nrmse = full_metrics["rgb_nrmse"]
    full_bias = full_metrics["luminance_bias"]
    int_nrmse = int_metrics["rgb_nrmse"]
    int_bias = int_metrics["luminance_bias"]
    id_rate = align["interior_match_rate"]
    full_id_match = (align["total_pixels"] - align["full_mismatch_count"]) / max(align["total_pixels"], 1)
    ok = (
        id_rate >= 0.999
        and align["full_mismatch_count"] <= max(4, int(0.005 * align["total_pixels"]))
        and full_nrmse is not None
        and full_nrmse <= 0.02
        and full_bias is not None
        and abs(full_bias) <= 0.01
    )
    return ok, {
        "full_id_match": full_id_match,
        "interior_id_match": id_rate,
        "full_rgb_nrmse": full_nrmse,
        "full_luminance_bias": full_bias,
        "interior_rgb_nrmse": int_nrmse,
        "interior_luminance_bias": int_bias,
        "passed": ok,
    }


def run_corrupt_capture_self_check(out_root: pathlib.Path) -> tuple[bool, str]:
    """Tamper with a temporary copy of cornell capture and verify compare.py rejects it with exit 2."""
    src_cam = out_root / "cornell" / "front"
    if not src_cam.is_dir():
        return False, "Missing cornell/front capture for corrupt-capture check"
    tmp = out_root / "_corrupt_check"
    if tmp.exists():
        shutil.rmtree(tmp)
    dst_cam = tmp / "cornell" / "front"
    shutil.copytree(src_cam, dst_cam)
    gi_bins = list((dst_cam / "gpu").glob("*/*/gi.f32.bin"))
    if not gi_bins:
        shutil.rmtree(tmp, ignore_errors=True)
        return False, "No GPU gi.f32.bin found to tamper"
    target = gi_bins[0]
    raw = bytearray(target.read_bytes())
    raw[0] ^= 0xFF
    target.write_bytes(bytes(raw))

    _, rc = evaluate_root(tmp, tmp / "_report", profile="partial", quiet=True)
    shutil.rmtree(tmp, ignore_errors=True)
    if rc != 2:
        return False, f"Corrupt-capture negative check returned rc={rc}, expected 2"
    return True, "ok (corrupt digest rejected with exit 2)"


def main() -> int:
    parser = argparse.ArgumentParser(description="Orchestrate GI Algorithm Reference smoke or full runs (Spec 0371/0374)")
    parser.add_argument("--build-dir", required=True, help="CMake build directory containing atlantis_gi_reference/capture")
    parser.add_argument("--config", default="", help="Multi-config subdirectory (e.g. Release, Debug; '' on single-config Linux)")
    parser.add_argument("--profile", choices=["smoke", "full"], default="smoke", help="Execution profile")
    parser.add_argument("--width", type=int, default=80, help="Primary image width (default: 80)")
    parser.add_argument("--height", type=int, default=60, help="Primary image height (default: 60)")
    parser.add_argument("--threads", type=int, default=0, help="CPU reference worker threads (0 = auto)")
    parser.add_argument("--max-spp", type=int, default=8192, help="Adaptive dual-seed SPP ceiling in full profile")
    parser.add_argument("--cases", default=None, help="Optional comma-separated case filter (forces profile=partial)")
    parser.add_argument("--baseline", default=None, help="Optional approved summary.json baseline path")
    parser.add_argument("--require-baseline", action="store_true", help="Exit 3 if baseline missing or incompatible")
    parser.add_argument("--out", required=True, help="Empty or new output root directory")
    args = parser.parse_args()

    out_root = pathlib.Path(args.out).resolve()
    if args.width <= 0 or args.height <= 0 or args.width * args.height > 67_108_864:
        print(f"run.py error: invalid dimensions {args.width}x{args.height}", file=sys.stderr)
        return 2
    if args.max_spp <= 0 or args.threads < 0:
        print("run.py error: --max-spp must be > 0 and --threads >= 0", file=sys.stderr)
        return 2

    case_filter: set[str] | None = None
    if args.cases is not None:
        if args.profile == "smoke":
            print("run.py error: --cases is only supported with --profile full", file=sys.stderr)
            return 2
        tokens = [c.strip() for c in args.cases.split(",") if c.strip()]
        if not tokens:
            print("run.py error: --cases list is empty", file=sys.stderr)
            return 2
        unknown = sorted(set(tokens) - VALID_CASE_TOKENS)
        if unknown:
            print(f"run.py error: unknown --cases token(s): {unknown}. Valid: {sorted(VALID_CASE_TOKENS)}", file=sys.stderr)
            return 2
        case_filter = set(tokens)

    run_id = datetime.datetime.now(datetime.timezone.utc).strftime("%Y%m%dT%H%M%SZ") + f"-p{os.getpid()}"
    lock = OutputDirLock(out_root, run_id)
    try:
        lock.acquire()
    except OutputDirLockError as exc:
        print(f"run.py error: {exc}", file=sys.stderr)
        return 2

    try:
        return _run_locked(args, out_root, run_id, case_filter)
    except OSError as exc:
        print(f"run.py I/O error: {exc}", file=sys.stderr)
        return 2
    finally:
        lock.release()


def _run_locked(args: argparse.Namespace, out_root: pathlib.Path, run_id: str, case_filter: set[str] | None) -> int:
    if out_root.exists():
        if not out_root.is_dir():
            print(f"run.py error: --out is not a directory: {out_root}", file=sys.stderr)
            return 2
        if any(out_root.iterdir()):
            print(f"run.py error: --out directory must be empty to prevent stale-artifact contamination: {out_root}", file=sys.stderr)
            return 2

    out_root.mkdir(parents=True, exist_ok=True)
    build_dir = pathlib.Path(args.build_dir).resolve()
    git_sha = detect_git_sha()
    effective_profile = "partial" if case_filter is not None else args.profile

    records: list[dict[str, Any]] = []
    data_failures: list[str] = []
    invariant_failures: list[str] = []
    extra_checks: dict[str, Any] = {}

    ref_bin = resolve_binary(build_dir, args.config, "atlantis_gi_reference")
    cap_bin = resolve_binary(build_dir, args.config, "atlantis_gi_capture")
    if ref_bin is None or cap_bin is None:
        msg = f"Missing GI reference binaries under {build_dir} (config='{args.config}'): ref={ref_bin}, cap={cap_bin}"
        data_failures.append(msg)
        print(f"run.py error: {msg}", file=sys.stderr)
        repro = {
            "run_id": run_id,
            "revision": git_sha,
            "profile": effective_profile,
            "build_dir": str(build_dir),
            "config": args.config,
            "commands": records,
            "errors": data_failures,
        }
        write_text_atomic(out_root / "repro.json", json.dumps(repro, indent=2) + "\n")
        evaluate_root(out_root, out_root, profile=effective_profile, run_id=run_id, revision=git_sha, external_failures=data_failures)
        return 2

    def run_capture(label: str, cap_args: list[str]) -> bool:
        argv = [str(cap_bin), *cap_args, "--git-sha", git_sha, "--out", str(out_root)]
        rc, _, err = run_cmd(argv, records, label)
        if rc == 0:
            return True
        msg = f"{label} failed (rc={rc}): {err.strip()}"
        if rc == 1:
            invariant_failures.append(msg)
        else:
            data_failures.append(msg)
        return False

    run_manifest: dict[str, Any] = {
        "schema": RUN_MANIFEST_SCHEMA,
        "run_id": run_id,
        "revision": git_sha,
        "profile": effective_profile,
        "requested_profile": args.profile,
        "cases": [],
        "controls": [],
        "t90": [],
    }

    if args.profile == "smoke":
        run_manifest["cases"].append(
            {
                "case": "cornell",
                "camera": "front",
                "seeds": 1,
                "alignment": True,
                "variants": {
                    "W-ROMA": {"frames": [8], "diagnostics": True},
                    "S-ADAPT": {"frames": [8], "diagnostics": True},
                },
            }
        )
        run_manifest["controls"].append(
            {"kind": "zero_light", "case": "cornell_black_smoke", "camera": "front", "variant": "W-ROMA"}
        )
        (out_root / "run_manifest.json").write_text(json.dumps(run_manifest, indent=2) + "\n", encoding="utf-8")

        rc, _, err = run_cmd(
            [
                str(ref_bin), "--scene", "cornell", "--camera", "front", "--backend", "analytic",
                "--width", str(args.width), "--height", str(args.height), "--spp", "32",
                "--seed", str(SEED_A), "--threads", str(args.threads), "--git-sha", git_sha, "--out", str(out_root),
            ],
            records, "smoke:ref:cornell/front",
        )
        if rc != 0:
            data_failures.append(f"smoke ref cornell/front failed (rc={rc}): {err.strip()}")
        run_capture("smoke:align:cornell/front", ["--scene", "cornell", "--camera", "front", "--width", str(args.width), "--height", str(args.height), "--alignment-only"])
        for v in ("W-ROMA", "S-ADAPT"):
            run_capture(
                f"smoke:gpu:cornell/front:{v}",
                ["--scene", "cornell", "--camera", "front", "--variant", v, "--width", str(args.width), "--height", str(args.height), "--frames", "8", "--capture-frames", "8", "--diagnostics"],
            )

        bvh_ok, bvh_info = run_bvh_smoke_crosscheck(ref_bin, out_root, args.threads, git_sha, records)
        extra_checks["bvh_smoke_crosscheck"] = bvh_info
        if not bvh_ok:
            invariant_failures.append(f"BVH smoke cross-check failed: {bvh_info}")

        rc_z, _, err_z = run_cmd(
            [
                str(ref_bin), "--scene", "cornell", "--case", "cornell_black_smoke", "--camera", "front",
                "--backend", "analytic", "--width", "40", "--height", "30", "--spp", "8", "--seed", str(SEED_A),
                "--light-scale", "0", "--threads", str(args.threads), "--git-sha", git_sha, "--out", str(out_root),
            ],
            records, "smoke:ref:cornell_black_smoke",
        )
        if rc_z != 0:
            data_failures.append(f"smoke black ref failed (rc={rc_z}): {err_z.strip()}")
        run_capture(
            "smoke:gpu:cornell_black_smoke",
            ["--scene", "cornell", "--case", "cornell_black_smoke", "--camera", "front", "--variant", "W-ROMA",
             "--width", "40", "--height", "30", "--frames", "4", "--capture-frames", "4", "--light-scale", "0"],
        )

        corr_ok, corr_msg = run_corrupt_capture_self_check(out_root)
        extra_checks["corrupt_capture_check"] = {"passed": corr_ok, "detail": corr_msg}
        if not corr_ok:
            invariant_failures.append(corr_msg)

    else:
        planned = [
            ("cornell", "front", ["--scene", "cornell", "--camera", "front", "--backend", "analytic", "--width", str(args.width), "--height", str(args.height)],
             ["--scene", "cornell", "--camera", "front"], ["W-DDA", "W-ROMA", "S-ROMA", "S-ADAPT"], 1024),
            ("cornell", "offscreen_red", ["--scene", "cornell", "--camera", "offscreen_red", "--backend", "analytic", "--width", str(args.width), "--height", str(args.height)],
             ["--scene", "cornell", "--camera", "offscreen_red"], ["W-DDA", "W-ROMA", "S-ROMA", "S-ADAPT"], 1024),
            ("cornell_partition", "front", ["--scene", "cornell_partition", "--camera", "front", "--backend", "analytic", "--width", str(args.width), "--height", str(args.height)],
             ["--scene", "cornell_partition", "--camera", "front"], ["W-DDA", "W-ROMA", "S-ROMA", "S-ADAPT"], 1024),
            ("mesh_room", "front", ["--scene", "mesh_room", "--camera", "front", "--backend", "bvh", "--direct-mode", "area-mc", "--width", str(args.width), "--height", str(args.height)],
             ["--scene", "mesh_room", "--camera", "front"], ["W-DDA", "W-ROMA", "S-ROMA", "S-ADAPT"], 1024),
            ("pbr_material_demo", "active", ["--scene-guid", PBR_MATERIAL_DEMO_GUID, "--case", "pbr_material_demo", "--camera", "active", "--backend", "bvh", "--width", str(args.width), "--height", str(args.height)],
             ["--scene-guid", PBR_MATERIAL_DEMO_GUID, "--case", "pbr_material_demo", "--camera", "active"], ["W-DDA", "W-ROMA", "S-ROMA", "S-ADAPT"], 2048),
        ]

        selected_cases: list[tuple[str, str, list[str], list[str], list[str], int]] = []
        for entry in planned:
            case_name, cam_name = entry[0], entry[1]
            if case_filter is None or case_name in case_filter or f"{case_name}/{cam_name}" in case_filter:
                selected_cases.append(entry)

        want_controls = case_filter is None or "controls" in case_filter
        # If --cases controls was requested without cornell/front, auto-add paired 1x anchor (W-ROMA & S-ADAPT) (P1-6, P1-7).
        has_cornell_front = any(c[0] == "cornell" and c[1] == "front" for c in selected_cases)
        if want_controls and not has_cornell_front:
            selected_cases.insert(
                0,
                ("cornell", "front", ["--scene", "cornell", "--camera", "front", "--backend", "analytic", "--width", str(args.width), "--height", str(args.height)],
                 ["--scene", "cornell", "--camera", "front"], ["W-ROMA", "S-ADAPT"], 1024),
            )

        for case_name, cam_name, _, _, variants, _ in selected_cases:
            run_manifest["cases"].append(
                {
                    "case": case_name,
                    "camera": cam_name,
                    "seeds": 2,
                    "alignment": True,
                    "variants": {v: {"frames": FULL_CAPTURE_FRAMES, "diagnostics": True} for v in variants},
                }
            )
        if want_controls:
            run_manifest["controls"].extend(
                [
                    {"kind": "zero_light", "case": "cornell_light0", "camera": "front", "variant": "W-ROMA"},
                    {"kind": "light_scale_2x", "case": "cornell_light2", "camera": "front", "variant": "W-ROMA"},
                    {"kind": "constant_field", "case": "cornell_const_field", "camera": "front", "variant": "W-ROMA"},
                ]
            )
            run_manifest["t90"].append({"case": "cornell_light_step", "camera": "front", "variant": "S-ADAPT"})
        (out_root / "run_manifest.json").write_text(json.dumps(run_manifest, indent=2) + "\n", encoding="utf-8")

        for case_name, cam_name, ref_args, cap_base, variants, start_spp in selected_cases:
            run_dual_seed_adaptive_ref(
                ref_bin, ref_args, out_root, case_name, cam_name,
                min(start_spp, args.max_spp), args.max_spp, args.threads, git_sha, records, data_failures, invariant_failures,
            )
            run_capture(
                f"full:align:{case_name}/{cam_name}",
                [*cap_base, "--width", str(args.width), "--height", str(args.height), "--alignment-only"],
            )
            for v in variants:
                run_capture(
                    f"full:gpu:{case_name}/{cam_name}:{v}",
                    [
                        *cap_base, "--variant", v, "--width", str(args.width), "--height", str(args.height),
                        "--frames", "32", "--capture-frames", "1,4,8,16,25-32", "--diagnostics",
                    ],
                )

        if want_controls:
            rc, _, err = run_cmd(
                [str(ref_bin), "--scene", "cornell", "--case", "cornell_light0", "--camera", "front", "--backend", "analytic",
                 "--width", str(args.width), "--height", str(args.height), "--spp", "16", "--seed", str(SEED_A),
                 "--light-scale", "0", "--threads", str(args.threads), "--git-sha", git_sha, "--out", str(out_root)],
                records, "full:ctrl:light0:ref",
            )
            if rc != 0:
                data_failures.append(f"cornell_light0 ref failed (rc={rc}): {err.strip()}")
            run_capture("full:ctrl:light0:gpu", ["--scene", "cornell", "--case", "cornell_light0", "--camera", "front", "--variant", "W-ROMA",
                                                  "--width", str(args.width), "--height", str(args.height), "--frames", "8", "--capture-frames", "8", "--light-scale", "0"])

            # 2x light-scale control matched to cornell/front W-ROMA f0032 (P1-6).
            rc, _, err = run_cmd(
                [str(ref_bin), "--scene", "cornell", "--case", "cornell_light2", "--camera", "front", "--backend", "analytic",
                 "--width", str(args.width), "--height", str(args.height), "--spp", "512", "--seed", str(SEED_A),
                 "--light-scale", "2", "--threads", str(args.threads), "--git-sha", git_sha, "--out", str(out_root)],
                records, "full:ctrl:light2:ref",
            )
            if rc != 0:
                data_failures.append(f"cornell_light2 ref failed (rc={rc}): {err.strip()}")
            run_capture("full:ctrl:light2:gpu", ["--scene", "cornell", "--case", "cornell_light2", "--camera", "front", "--variant", "W-ROMA",
                                                  "--width", str(args.width), "--height", str(args.height), "--frames", "32", "--capture-frames", "32", "--light-scale", "2"])

            rc, _, err = run_cmd(
                [str(ref_bin), "--scene", "cornell", "--case", "cornell_const_field", "--camera", "front", "--backend", "analytic",
                 "--width", str(args.width), "--height", str(args.height), "--spp", "16", "--seed", str(SEED_A),
                 "--threads", str(args.threads), "--git-sha", git_sha, "--out", str(out_root)],
                records, "full:ctrl:const_field:ref",
            )
            if rc != 0:
                data_failures.append(f"cornell_const_field ref failed (rc={rc}): {err.strip()}")
            run_capture("full:ctrl:const_field:gpu", ["--scene", "cornell", "--case", "cornell_const_field", "--camera", "front", "--variant", "W-ROMA",
                                                       "--width", str(args.width), "--height", str(args.height), "--frames", "8", "--capture-frames", "8", "--constant-field", "1.75"])

            rc, _, err = run_cmd(
                [str(ref_bin), "--scene", "cornell", "--case", "cornell_light_step", "--camera", "front", "--backend", "analytic",
                 "--width", str(args.width), "--height", str(args.height), "--spp", "64", "--seed", str(SEED_A),
                 "--threads", str(args.threads), "--git-sha", git_sha, "--out", str(out_root)],
                records, "full:ctrl:t90:ref",
            )
            if rc != 0:
                data_failures.append(f"cornell_light_step ref failed (rc={rc}): {err.strip()}")
            run_capture(
                "full:ctrl:t90:gpu",
                ["--scene", "cornell", "--case", "cornell_light_step", "--camera", "front", "--variant", "S-ADAPT",
                 "--width", str(args.width), "--height", str(args.height), "--frames", "50", "--capture-frames", "16,17-50", "--sequence", "light-step"],
            )

    repro = {
        "run_id": run_id,
        "revision": git_sha,
        "profile": effective_profile,
        "platform": platform.platform(),
        "python": sys.version.split()[0],
        "build_dir": str(build_dir),
        "config": args.config,
        "env": {"ATLANTIS_VVL_FATAL": os.environ.get("ATLANTIS_VVL_FATAL", "")},
        "extra_checks": extra_checks,
        "commands": records,
    }
    repro_path = out_root / "repro.json"
    write_text_atomic(repro_path, json.dumps(repro, indent=2) + "\n")

    summary, rc = evaluate_root(
        out_root,
        out_root,
        profile=effective_profile,
        run_id=run_id,
        revision=git_sha,
        repro_path=repro_path,
        baseline_path=pathlib.Path(args.baseline) if args.baseline else None,
        require_baseline=args.require_baseline,
        external_failures=data_failures,
        external_invariant_failures=invariant_failures,
    )
    generate_report(out_root / "summary.json", out_root, repro_path=repro_path)
    # Re-publish summary.json atomically last so consumers observe a completed artifact set (Spec 0389 R3).
    write_text_atomic(out_root / "summary.json", json.dumps(summary, indent=2) + "\n")
    signoff = summary.get("signoff_status", "unknown")
    print(f"GI reference run finished: profile={effective_profile} signoff={signoff} exit={rc} report={out_root / 'index.html'}")
    return rc


if __name__ == "__main__":
    raise SystemExit(main())
