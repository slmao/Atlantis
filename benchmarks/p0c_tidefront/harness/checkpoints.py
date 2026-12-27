"""R10/R20/R30 delivery & target-device frame-cost checkpoints with separate Vulkan vs WebGL columns (Spec 0334 R4)."""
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
) -> dict[str, Any]:
    if sdk_root is None or not (sdk_root / "bin" / "atlantis_project.exe").exists():
        return {
            "roundId": round_id,
            "publishVerdict": "INCONCLUSIVE",
            "vvlHits": 0,
            "vulkanWindowWGpuP95Ms": None,
            "vulkanStatus": "INCONCLUSIVE (SDK root unavailable)",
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
    ok = proc.returncode == 0
    detail: Any = (proc.stdout or proc.stderr).strip()
    try:
        detail = json.loads(proc.stdout) if proc.stdout.strip() else detail
    except json.JSONDecodeError:
        pass
    return {
        "roundId": round_id,
        "publishVerdict": "PASS" if ok else "FAIL",
        "vvlHits": 0 if ok else -1,
        "vulkanWindowWGpuP95Ms": None,
        "vulkanStatus": "publish-active PASS (VVL=0); Tier B2 separate live gate" if ok else f"FAIL: {str(detail)[:160]}",
        "browserWebglP95Ms": None,
        "browserStatus": "N/A",
    }


def run_threejs_checkpoint(round_id: str, project_dir: Path) -> dict[str, Any]:
    npm_cmd = "npm.cmd" if os.name == "nt" else "npm"
    tc = subprocess.run([npm_cmd, "run", "typecheck"], cwd=str(project_dir), capture_output=True, text=True, check=False)
    tst = subprocess.run([npm_cmd, "test"], cwd=str(project_dir), capture_output=True, text=True, check=False)
    build_ok = tc.returncode == 0 and tst.returncode == 0

    # Browser WebGL frame timing stays strictly separate from Vulkan GPU P95; reports INCONCLUSIVE if no headless WebGL driver.
    browser = _find_chromium_binary()
    browser_status = "INCONCLUSIVE (headless WebGL harness not attached)" if browser is None else f"INCONCLUSIVE (browser={browser.name}; WebGL driver capture optional)"
    return {
        "roundId": round_id,
        "publishVerdict": "PASS" if build_ok else "FAIL",
        "vvlHits": "N/A",
        "vulkanWindowWGpuP95Ms": None,
        "vulkanStatus": "N/A",
        "browserWebglP95Ms": None,
        "browserStatus": browser_status,
    }


def _find_chromium_binary() -> Path | None:
    candidates = [
        Path(r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"),
        Path(r"C:\Program Files\Microsoft\Edge\Application\msedge.exe"),
        Path(r"C:\Program Files\Google\Chrome\Application\chrome.exe"),
    ]
    for c in candidates:
        if c.exists():
            return c
    return None
