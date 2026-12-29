#!/usr/bin/env python3
"""Spec 0358 R5 / ADR 0392 D4: Automated Mobile & Desktop GI VRAM, Quality & Performance Regression Runner."""
from __future__ import annotations

import argparse
import json
import pathlib
import re
import subprocess
import sys
import tempfile
from datetime import datetime, timezone


def run_cmd(cmd: list[str], cwd: pathlib.Path | None = None) -> tuple[int, str, str]:
    proc = subprocess.run(cmd, cwd=str(cwd) if cwd else None, capture_output=True, text=True)
    return proc.returncode, proc.stdout, proc.stderr


def main() -> int:
    parser = argparse.ArgumentParser(description="Atlantis GI Performance & Quality Regression Runner (Spec 0358)")
    parser.add_argument("--repo", default=".", help="Repository root containing tests/performance/gi_regression_baseline.json")
    parser.add_argument("--build-dir", required=True, help="CMake build directory containing Release/Debug test binaries")
    parser.add_argument("--prof-build-dir", default="", help="Profiling build directory containing atlantis_runtime for --mode full")
    parser.add_argument("--config", default="Release", help="Multi-config subdirectory (Release/Debug) or empty on single-config")
    parser.add_argument("--mode", choices=["headless", "full"], default="headless")
    parser.add_argument("--output-json", default="", help="Optional path to write JSON verdict")
    parser.add_argument("--output-md", default="", help="Optional path to write Markdown summary")
    args = parser.parse_args()

    repo = pathlib.Path(args.repo).resolve()
    baseline_path = repo / "tests" / "performance" / "gi_regression_baseline.json"
    baseline = json.loads(baseline_path.read_text(encoding="utf-8"))
    build_dir = pathlib.Path(args.build_dir).resolve()
    exe_suffix = ".exe" if sys.platform == "win32" else ""
    cfg_part = [args.config] if args.config else []

    gpu_test = build_dir.joinpath("tests", "vulkan_backend", *cfg_part, f"atlantis_vulkan_backend_gpu_tests{exe_suffix}")
    shader_test = build_dir.joinpath("tests", "shader_system", *cfg_part, f"atlantis_shader_system_tests{exe_suffix}")

    checks: list[dict[str, object]] = []
    all_ok = True

    def record(name: str, passed: bool, detail: str) -> None:
        nonlocal all_ok
        if not passed:
            all_ok = False
        checks.append({"name": name, "passed": passed, "detail": detail})
        status = "PASS" if passed else "FAIL"
        print(f"[{status}] {name}: {detail}")

    # 1. Shader & descriptor ceiling verification.
    rc, out, err = run_cmd([str(shader_test)])
    record("shader_system_budgets", rc == 0, f"exit={rc}")

    # 2. Headless GPU GI baseline suite (4x 1080p VRAM budgets + Cornell + 48 m Far-Field + 10 debug views).
    rc, out, err = run_cmd([str(gpu_test), "[gi_baseline]"], cwd=gpu_test.parent)
    record("headless_gi_baseline_gpu", rc == 0, f"exit={rc}")

    bistro_summary: dict[str, object] = {}
    if args.mode == "full":
        prof_dir = pathlib.Path(args.prof_build_dir).resolve() if args.prof_build_dir else build_dir
        rt_exe = prof_dir.joinpath("src", "runtime", *cfg_part, f"atlantis_runtime{exe_suffix}")
        ref = baseline["hardware_reference"]["bistro_deferred_high"]
        vram_lim = baseline["vram_budgets_1080p"]
        with tempfile.TemporaryDirectory(prefix="atlantis_gi_reg_") as td:
            bistro_json = pathlib.Path(td) / "bistro_deferred_high.json"
            rc, out, err = run_cmd(
                [str(rt_exe), "--benchmark", "bistro", "--render-path", "deferred", "--gi-quality", "high",
                 "--resolution", "1920x1080", "--warmup", "120", "--frames", "300", "--json",
                 "--output", str(bistro_json)],
                cwd=repo,
            )
            if rc != 0 or not bistro_json.is_file():
                record("bistro_deferred_high_run", False, f"exit={rc} stderr={err.strip()[:200]}")
            else:
                data = json.loads(bistro_json.read_text(encoding="utf-8"))
                gpu_span_p50 = float(data["metrics"]["gpu_span_ms"]["p50"])
                upload_p50 = float(data["metrics"]["upload_bytes"]["p50"])
                max_allowed = ref["gpu_span_ms_p50"] * (1.0 + ref["gpu_regression_max_pct"] / 100.0)
                max_allowed = max(max_allowed, ref["gpu_span_ms_p50"] + ref["gpu_regression_abs_floor_ms"])
                combined_log = out + "\n" + err
                m_gi = re.search(r"gi_bytes=(\d+)", combined_log)
                m_spec = re.search(r"spec_bytes=(\d+)", combined_log)
                gi_bytes = int(m_gi.group(1)) if m_gi else -1
                spec_bytes = int(m_spec.group(1)) if m_spec else -1
                bistro_summary = {
                    "gpu_span_ms_p50": gpu_span_p50,
                    "baseline_gpu_span_ms_p50": ref["gpu_span_ms_p50"],
                    "max_allowed_gpu_span_ms_p50": max_allowed,
                    "diffuse_gi_vram_bytes": gi_bytes,
                    "specular_gi_vram_bytes": spec_bytes,
                    "steady_state_upload_bytes": upload_p50,
                }
                record("bistro_gpu_span_p50", gpu_span_p50 <= max_allowed,
                       f"{gpu_span_p50:.3f} ms <= {max_allowed:.3f} ms (ref {ref['gpu_span_ms_p50']:.3f} ms)")
                record("bistro_diffuse_vram", 0 < gi_bytes <= vram_lim["desktop_high_deferred_diffuse_max_bytes"],
                       f"{gi_bytes} B <= {vram_lim['desktop_high_deferred_diffuse_max_bytes']} B")
                record("bistro_specular_vram", 0 < spec_bytes <= vram_lim["desktop_high_deferred_specular_max_bytes"],
                       f"{spec_bytes} B <= {vram_lim['desktop_high_deferred_specular_max_bytes']} B")
                record("bistro_steady_upload_zero", upload_p50 == 0.0, f"upload_bytes p50={upload_p50}")

    report = {
        "schema": "atlantis.gi_regression_report/1",
        "timestamp_utc": datetime.now(timezone.utc).isoformat(),
        "mode": args.mode,
        "verdict": "PASS" if all_ok else "FAIL",
        "checks": checks,
        "bistro_deferred_high": bistro_summary,
    }
    if args.output_json:
        out_p = pathlib.Path(args.output_json)
        out_p.parent.mkdir(parents=True, exist_ok=True)
        out_p.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    if args.output_md:
        md_lines = [
            f"# Atlantis GI Regression Report ({report['verdict']})",
            f"- Mode: `{args.mode}` | Baseline: `tests/performance/gi_regression_baseline.json`",
            "",
            "| Check | Status | Detail |",
            "|---|---|---|",
        ]
        for c in checks:
            md_lines.append(f"| `{c['name']}` | {'PASS' if c['passed'] else 'FAIL'} | {c['detail']} |")
        out_m = pathlib.Path(args.output_md)
        out_m.parent.mkdir(parents=True, exist_ok=True)
        out_m.write_text("\n".join(md_lines) + "\n", encoding="utf-8")

    return 0 if all_ok else 1


if __name__ == "__main__":
    raise SystemExit(main())
