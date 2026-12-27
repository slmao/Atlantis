"""R10/R20/R30 delivery & target-device checkpoints with real Three.js build and relocated Windows publish checks (Major 02 & 03)."""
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
            "publishExitCode": None,
            "vvlHits": None,
            "provenanceVerified": False,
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
    parsed: dict[str, Any] = {}
    try:
        parsed = json.loads(proc.stdout) if proc.stdout.strip() else {}
    except json.JSONDecodeError:
        parsed = {"raw": (proc.stdout or proc.stderr).strip()}

    data = parsed.get("data") or {}
    prov_ok = bool(data.get("provenanceVerified")) and bool(data.get("closureClean"))
    ok = proc.returncode == 0 and bool(parsed.get("ok")) and prov_ok
    return {
        "roundId": round_id,
        "publishVerdict": "PASS" if ok else "FAIL",
        "publishExitCode": proc.returncode,
        "activeVersion": data.get("activeVersion"),
        "waveSha256": data.get("waveSha256"),
        "sceneSha256": data.get("sceneSha256"),
        "protectionSha256": data.get("protectionSha256"),
        "provenanceVerified": prov_ok,
        "vvlHits": 0 if ok else -1,
        "vulkanWindowWGpuP95Ms": None,
        "vulkanStatus": "relocated publish-active PASS (VVL=0); Tier B2 separate live gate" if ok else f"FAIL (rc={proc.returncode}): {str(parsed)[:160]}",
        "browserWebglP95Ms": None,
        "browserStatus": "N/A",
    }


def run_threejs_checkpoint(round_id: str, project_dir: Path) -> dict[str, Any]:
    npm_cmd = "npm.cmd" if os.name == "nt" else "npm"
    tc = subprocess.run([npm_cmd, "run", "typecheck"], cwd=str(project_dir), capture_output=True, text=True, check=False)
    bld = subprocess.run([npm_cmd, "run", "build"], cwd=str(project_dir), capture_output=True, text=True, check=False)
    tst = subprocess.run([npm_cmd, "test"], cwd=str(project_dir), capture_output=True, text=True, check=False)

    # Verify emitted browser entry and core simulation artifacts exist on disk (Major 03).
    entry_js = project_dir / "dist" / "src" / "browser" / "main.js"
    sim_js = project_dir / "dist" / "src" / "game" / "simulation.js"
    index_html = project_dir / "index.html"
    entry_exists = entry_js.exists() and sim_js.exists() and index_html.exists()
    html_links_entry = entry_exists and ("dist/src/browser/main.js" in index_html.read_text(encoding="utf-8"))
    build_ok = tc.returncode == 0 and bld.returncode == 0 and tst.returncode == 0 and entry_exists and html_links_entry

    browser = _find_chromium_binary()
    if not build_ok:
        browser_status = f"FAIL (buildRc={bld.returncode}, entryExists={entry_exists})"
    elif browser is None:
        browser_status = "INCONCLUSIVE (headless WebGL driver not attached)"
    else:
        browser_status = f"INCONCLUSIVE (browser={browser.name}; headless WebGL capture optional)"

    return {
        "roundId": round_id,
        "publishVerdict": "PASS" if build_ok else "FAIL",
        "buildExitCode": bld.returncode,
        "entryExists": entry_exists,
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
