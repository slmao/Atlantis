"""R10/R20/R30 delivery & target-device checkpoints with separated build/publish, VVL activation, and frame-timing fields (M04)."""
from __future__ import annotations

import json
import os
import shutil
import subprocess
from pathlib import Path
from typing import Any


def run_atlantis_checkpoint(
    round_id: str,
    workspace_dir: Path,
    cli_dll: Path,
    out_dir: Path,
    sdk_root: Path | None,
    tier_b2_report_path: Path | None = None,
) -> dict[str, Any]:
    if sdk_root is None or not (sdk_root / "bin" / "atlantis_project.exe").exists():
        return {
            "roundId": round_id,
            "buildVerdict": "INCONCLUSIVE",
            "publishVerdict": "INCONCLUSIVE",
            "publishExitCode": None,
            "provenanceVerified": False,
            "vvlEnabled": None,
            "vvlEventCount": None,
            "vvlHits": None,
            "vvlStatus": "NOT_COLLECTED (SDK root unavailable)",
            "vulkanWindowWGpuP95Ms": None,
            "vulkanSampleCount": None,
            "vulkanAttribution": None,
            "vulkanStatus": "INCONCLUSIVE (SDK root unavailable)",
            "browserWebglP50Ms": None,
            "browserWebglP95Ms": None,
            "browserStatus": "N/A",
        }

    stage_out = out_dir / f"publish_{round_id}"
    if stage_out.exists():
        shutil.rmtree(stage_out)
    proc = subprocess.run(
        [
            "dotnet", str(cli_dll), "publish-active",
            "--workspace", str(workspace_dir),
            "--out", str(stage_out),
            "--sdk", str(sdk_root),
            "--json",
        ],
        capture_output=True,
        text=True,
        check=False,
    )
    parsed: dict[str, Any] = {}
    try:
        parsed = json.loads(proc.stdout) if proc.stdout.strip() else {}
    except json.JSONDecodeError:
        parsed = {"raw": (proc.stdout or proc.stderr).strip()}

    data = parsed.get("data") or {}
    prov_ok = bool(data.get("provenanceVerified")) and bool(data.get("closureClean"))
    ok = proc.returncode == 0 and bool(parsed.get("ok")) and prov_ok
    content_digest = data.get("contentDigest")

    # Never synthesize VVL=0 or Vulkan P95 from CPU publish-active alone; attach only digest-matched Tier B2 evidence (M04).
    vvl_enabled: bool | None = None
    vvl_events: int | None = None
    vvl_hits: int | None = None
    vvl_status = "NOT_COLLECTED (requires attached Tier B2 Vulkan/VVL evidence)" if ok else "FAIL (publish-active failed)"
    gpu_p95: float | None = None
    gpu_samples: int | None = None
    gpu_attr: str | None = None
    vulkan_status = "INCONCLUSIVE (no digest-matched Tier B2 evidence attached)" if ok else f"FAIL (rc={proc.returncode}): {str(parsed)[:160]}"

    if ok and tier_b2_report_path is not None and tier_b2_report_path.exists():
        try:
            b2 = json.loads(tier_b2_report_path.read_text(encoding="utf-8"))
            digest_match = content_digest is not None and b2.get("contentDigest") == content_digest
            if digest_match:
                vvl_enabled = bool(b2.get("vvlEnabled"))
                raw_hits = b2.get("vvlHits")
                vvl_events = int(b2["vvlEventCount"]) if isinstance(b2.get("vvlEventCount"), int) else (raw_hits if isinstance(raw_hits, int) else None)
                if vvl_enabled and isinstance(raw_hits, int) and not isinstance(raw_hits, bool):
                    vvl_hits = raw_hits
                    vvl_status = "PASS" if raw_hits == 0 else f"FAIL ({raw_hits} VVL hit(s))"
                else:
                    vvl_status = "INCONCLUSIVE (VVL layer not enabled in Tier B2 report)"
                gpu_samples = b2.get("sampleCount") if isinstance(b2.get("sampleCount"), int) else None
                gpu_attr = str(b2.get("gpuAttribution")) if b2.get("gpuAttribution") is not None else None
                if gpu_attr == "exact" and isinstance(b2.get("windowWGpuP95Ms"), (int, float)):
                    gpu_p95 = float(b2["windowWGpuP95Ms"])
                    vulkan_status = "PASS"
                else:
                    vulkan_status = f"INCONCLUSIVE (attribution={gpu_attr or 'unknown'}, samples={gpu_samples})"
            else:
                vulkan_status = "INCONCLUSIVE (Tier B2 report contentDigest mismatch)"
                vvl_status = "INCONCLUSIVE (Tier B2 report contentDigest mismatch)"
        except (OSError, json.JSONDecodeError) as ex:
            vulkan_status = f"INCONCLUSIVE (unreadable Tier B2 report: {ex})"

    return {
        "roundId": round_id,
        "buildVerdict": "PASS" if ok else "FAIL",
        "publishVerdict": "PASS" if ok else "FAIL",
        "publishExitCode": proc.returncode,
        "activeVersion": data.get("activeVersion"),
        "contentDigest": content_digest,
        "waveSha256": data.get("waveSha256"),
        "sceneSha256": data.get("sceneSha256"),
        "protectionSha256": data.get("protectionSha256"),
        "provenanceVerified": prov_ok,
        "vvlEnabled": vvl_enabled,
        "vvlEventCount": vvl_events,
        "vvlHits": vvl_hits,
        "vvlStatus": vvl_status,
        "vulkanWindowWGpuP95Ms": gpu_p95,
        "vulkanSampleCount": gpu_samples,
        "vulkanAttribution": gpu_attr,
        "vulkanStatus": vulkan_status,
        "browserWebglP50Ms": None,
        "browserWebglP95Ms": None,
        "browserStatus": "N/A",
    }


def run_threejs_checkpoint(
    round_id: str,
    project_dir: Path,
    browser_timing_path: Path | None = None,
) -> dict[str, Any]:
    npm_cmd = "npm.cmd" if os.name == "nt" else "npm"
    tc = subprocess.run([npm_cmd, "run", "typecheck"], cwd=str(project_dir), capture_output=True, text=True, check=False)
    bld = subprocess.run([npm_cmd, "run", "build"], cwd=str(project_dir), capture_output=True, text=True, check=False)
    tst = subprocess.run([npm_cmd, "test"], cwd=str(project_dir), capture_output=True, text=True, check=False)

    entry_js = project_dir / "dist" / "src" / "browser" / "main.js"
    sim_js = project_dir / "dist" / "src" / "game" / "simulation.js"
    index_html = project_dir / "index.html"
    entry_exists = entry_js.exists() and sim_js.exists() and index_html.exists()
    html_links_entry = entry_exists and ("dist/src/browser/main.js" in index_html.read_text(encoding="utf-8"))
    build_ok = tc.returncode == 0 and bld.returncode == 0 and tst.returncode == 0 and entry_exists and html_links_entry

    browser = _find_chromium_binary()
    p50: float | None = None
    p95: float | None = None
    samples: int | None = None
    if not build_ok:
        browser_status = f"FAIL (buildRc={bld.returncode}, entryExists={entry_exists})"
    elif browser_timing_path is not None and browser_timing_path.exists():
        try:
            bt = json.loads(browser_timing_path.read_text(encoding="utf-8"))
            if isinstance(bt.get("p95Ms"), (int, float)) and isinstance(bt.get("samples"), int) and bt["samples"] > 0:
                p50 = float(bt["p50Ms"]) if isinstance(bt.get("p50Ms"), (int, float)) else None
                p95 = float(bt["p95Ms"])
                samples = int(bt["samples"])
                browser_status = f"PASS (samples={samples})"
            else:
                browser_status = "INCONCLUSIVE (browser timing file missing valid samples/p95Ms)"
        except (OSError, json.JSONDecodeError) as ex:
            browser_status = f"INCONCLUSIVE (unreadable browser timing file: {ex})"
    elif browser is None:
        browser_status = "INCONCLUSIVE (no Chromium/Edge binary available for headless WebGL capture)"
    else:
        browser_status = f"INCONCLUSIVE (browser={browser.name} found; headless WebGL timing capture not run)"

    return {
        "roundId": round_id,
        "buildVerdict": "PASS" if build_ok else "FAIL",
        "publishVerdict": "PASS" if build_ok else "FAIL",
        "buildExitCode": bld.returncode,
        "entryExists": entry_exists,
        "browserFound": browser.name if browser is not None else None,
        "vvlEnabled": None,
        "vvlEventCount": None,
        "vvlHits": "N/A",
        "vvlStatus": "N/A",
        "vulkanWindowWGpuP95Ms": None,
        "vulkanSampleCount": None,
        "vulkanAttribution": None,
        "vulkanStatus": "N/A",
        "browserWebglSamples": samples,
        "browserWebglP50Ms": p50,
        "browserWebglP95Ms": p95,
        "browserStatus": browser_status,
    }


def _find_chromium_binary() -> Path | None:
    candidates = [
        Path(r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"),
        Path(r"C:\Program Files\Microsoft\Edge\Application\msedge.exe"),
        Path(r"C:\Program Files\Google\Chrome\Application\chrome.exe"),
        Path("/usr/bin/chromium"),
        Path("/usr/bin/chromium-browser"),
        Path("/usr/bin/google-chrome"),
    ]
    for c in candidates:
        if c.exists():
            return c
    return None
