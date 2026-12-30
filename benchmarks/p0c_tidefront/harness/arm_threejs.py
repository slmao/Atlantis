"""Arm B: Equivalent Three.js git-backed project adapter with real file/TS/git tools (Spec 0334 R1, R4)."""
from __future__ import annotations

import hashlib
import json
import os
import shutil
import subprocess
from pathlib import Path
from typing import Any

TRUSTED_REL_PATHS = (
    "observer/export_bundle.ts",
    "data/protection.json",
    "data/components.json",
    "data/replay.jsonl",
)


class ThreeJsEquivalentArm:
    name = "threejs_equivalent"
    oracle_arm = "external"

    def __init__(self, repo_root: Path, workspace_dir: Path) -> None:
        self.repo_root = repo_root
        self.baseline_src = repo_root / "benchmarks" / "p0c_tidefront" / "threejs_baseline"
        self.workspace_dir = workspace_dir
        self.project_dir = workspace_dir / "project"
        self.bundles_dir = workspace_dir / "bundles"
        self.trusted_hashes_path = workspace_dir / "trusted_hashes.json"
        self.commit_by_round: dict[str, str] = {}
        self.bundle_by_round: dict[str, Path] = {}
        self.active_bundle_dir: Path | None = None

    def _git(self, *args: str) -> str:
        proc = subprocess.run(["git", "-C", str(self.project_dir), *args], capture_output=True, text=True, check=False)
        if proc.returncode != 0:
            raise RuntimeError(f"git {' '.join(args)} failed: {proc.stderr or proc.stdout}")
        return proc.stdout.strip()

    def init_workspace(self) -> dict[str, Any]:
        if self.workspace_dir.exists():
            shutil.rmtree(self.workspace_dir)
        self.bundles_dir.mkdir(parents=True, exist_ok=True)
        shutil.copytree(
            self.baseline_src,
            self.project_dir,
            ignore=shutil.ignore_patterns("node_modules", "dist", ".p0c_tmp", ".git"),
        )
        src_nm = self.baseline_src / "node_modules"
        dst_nm = self.project_dir / "node_modules"
        if src_nm.exists() and not dst_nm.exists():
            if os.name == "nt":
                subprocess.run(["cmd", "/c", "mklink", "/J", str(dst_nm), str(src_nm)], capture_output=True, check=True)
            else:
                os.symlink(src_nm, dst_nm, target_is_directory=True)

        hashes = {
            rel: hashlib.sha256((self.project_dir / rel).read_bytes()).hexdigest()
            for rel in TRUSTED_REL_PATHS
        }
        self.trusted_hashes_path.write_text(json.dumps(hashes, indent=2), encoding="utf-8")

        self._git("init")
        self._git("config", "user.email", "p0c-bench@atlantis.local")
        self._git("config", "user.name", "P0-C Benchmark")
        self._git("add", "package.json", "package-lock.json", "tsconfig.json", "tsconfig.build.json", ".gitignore", "index.html", "data", "src", "observer", "tests")
        self._git("commit", "-m", "R00: baseline")
        self.commit_by_round["R00"] = self._git("rev-parse", "HEAD")
        self.active_bundle_dir = self.export_bundle("R00")
        self.bundle_by_round["R00"] = self.active_bundle_dir
        return {"head": self.commit_by_round["R00"], "bundle": str(self.active_bundle_dir)}

    def head_commit(self) -> str:
        return self._git("rev-parse", "HEAD")

    def read_current_state(self) -> tuple[dict[str, Any], dict[str, dict[str, list[float]]]]:
        waves = json.loads((self.project_dir / "data/waves.json").read_text(encoding="utf-8"))
        layout = json.loads((self.project_dir / "data/scene_layout.json").read_text(encoding="utf-8"))
        buoys = _extract_layout_buoys(layout)
        return waves, buoys

    def read_round_snapshot(self, round_id: str) -> tuple[dict[str, Any], dict[str, dict[str, list[float]]], Path]:
        bdir = self.bundle_by_round[round_id]
        waves = json.loads((bdir / "waves.json").read_text(encoding="utf-8"))
        snap = json.loads((bdir / "scene_snapshot.json").read_text(encoding="utf-8"))
        buoys = _extract_layout_buoys(snap)
        return waves, buoys, bdir

    def apply_edits_to_working_tree(
        self,
        wave_moves: list[dict[str, Any]] | None,
        scene_edits: list[dict[str, Any]] | None,
    ) -> None:
        if wave_moves:
            wp = self.project_dir / "data/waves.json"
            waves = json.loads(wp.read_text(encoding="utf-8"))
            by_id = {s["spawnId"]: s for s in waves["spawns"]}
            for mv in wave_moves:
                if mv["spawnId"] in by_id:
                    by_id[mv["spawnId"]]["atTick"] = int(mv["atTick"])
                    if mv.get("groupId"):
                        by_id[mv["spawnId"]]["groupId"] = mv["groupId"]
            waves["spawns"].sort(key=lambda s: (int(s["atTick"]), s["spawnId"]))
            wp.write_text(json.dumps(waves, indent=2) + "\n", encoding="utf-8")

        if scene_edits:
            lp = self.project_dir / "data/scene_layout.json"
            layout = json.loads(lp.read_text(encoding="utf-8"))
            by_guid = {n["guid"].lower(): n for n in layout["nodes"]}
            for ed in scene_edits:
                node = by_guid.get(ed["entityGuid"].lower())
                if node is None:
                    continue
                for field in ("position", "rotation", "scale"):
                    if field in ed and ed[field] is not None:
                        node[field] = [float(x) for x in ed[field]]
            lp.write_text(json.dumps(layout, indent=2) + "\n", encoding="utf-8")

    def run_local_checks(self) -> tuple[bool, str]:
        for script in ("typecheck", "test"):
            cmd = ["npm.cmd" if os.name == "nt" else "npm", "run", script]
            proc = subprocess.run(cmd, cwd=str(self.project_dir), capture_output=True, text=True, check=False)
            if proc.returncode != 0:
                return False, f"npm run {script} failed: {proc.stderr or proc.stdout}"
        return True, "ok"

    def export_bundle(self, label: str) -> Path:
        out_dir = self.bundles_dir / label
        if out_dir.exists():
            shutil.rmtree(out_dir)
        proc = subprocess.run(
            [
                "node", "--experimental-strip-types",
                str(self.project_dir / "observer/export_bundle.ts"),
                "--project-dir", str(self.project_dir),
                "--out-dir", str(out_dir),
                "--trusted-hashes", str(self.trusted_hashes_path),
            ],
            cwd=str(self.project_dir),
            capture_output=True,
            text=True,
            check=False,
        )
        if proc.returncode != 0:
            raise RuntimeError(f"Three.js observer export failed ({label}): {proc.stderr or proc.stdout}")
        return out_dir

    def commit_accepted(self, round_id: str, bundle_dir: Path) -> Path:
        self._git("add", "data/waves.json", "data/scene_layout.json", "src")
        status = self._git("status", "--porcelain")
        if status:
            self._git("commit", "-m", f"{round_id}: agent accepted")
        self.commit_by_round[round_id] = self.head_commit()
        self.bundle_by_round[round_id] = bundle_dir
        self.active_bundle_dir = bundle_dir
        return bundle_dir

    def discard_working_tree(self) -> None:
        self._git("checkout", "--", ".")
        self._git("clean", "-fd", "data", "src")
        dirty = self._git("status", "--porcelain", "--", "data", "src")
        if dirty:
            raise RuntimeError(f"Three.js working tree failed cleanup after discard: {dirty}")

    def is_working_tree_clean(self) -> bool:
        return self._git("status", "--porcelain", "--", "data", "src") == ""

    def apply_human_edit(self, injection: dict[str, Any]) -> Path:
        self.apply_edits_to_working_tree(injection.get("waveMoves"), injection.get("sceneEdits"))
        self._git("add", "data/waves.json", "data/scene_layout.json")
        self._git("commit", "-m", f"human: {injection['id']}")
        bundle = self.export_bundle(f"human_{injection['id']}")
        self.active_bundle_dir = bundle
        return bundle

    # Dispatches real Three.js file/TS/git engineering tools for live multi-step M5 agents (Major 01 Option A).
    def execute_agent_tool(self, tool_name: str, args: dict[str, Any]) -> dict[str, Any]:
        if tool_name == "read_file":
            p = _resolve_contained(self.project_dir, str(args.get("path", "")))
            if p is None or not p.exists():
                return {"ok": False, "error": "Invalid or missing path."}
            return {"ok": True, "content": p.read_text(encoding="utf-8")}
        if tool_name == "write_file":
            rel = str(args.get("path", "")).replace("\\", "/")
            if not (rel in ("data/waves.json", "data/scene_layout.json") or rel.startswith("src/game/")):
                return {"ok": False, "error": f"Write outside editable Three.js scope denied: '{rel}'."}
            p = _resolve_contained(self.project_dir, rel)
            if p is None:
                return {"ok": False, "error": "Path escapes project root."}
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_text(str(args.get("content", "")), encoding="utf-8")
            return {"ok": True, "path": rel}
        if tool_name == "run_local_checks":
            ok, msg = self.run_local_checks()
            return {"ok": ok, "output": msg}
        if tool_name == "git_diff":
            return {"ok": True, "diff": self._git("diff", "--", "data", "src")}
        if tool_name == "git_checkout":
            self.discard_working_tree()
            return {"ok": True}
        return {"ok": False, "error": f"Unknown Arm B tool '{tool_name}'."}

    def record_round_snapshot(self, round_id: str) -> Path:
        assert self.active_bundle_dir is not None
        self.commit_by_round[round_id] = self.head_commit()
        self.bundle_by_round[round_id] = self.active_bundle_dir
        return self.active_bundle_dir


def _resolve_contained(root: Path, rel: str) -> Path | None:
    if not rel or Path(rel).is_absolute():
        return None
    full = (root / rel).resolve()
    root_res = root.resolve()
    try:
        full.relative_to(root_res)
        return full
    except ValueError:
        return None


def _extract_layout_buoys(doc: dict[str, Any]) -> dict[str, dict[str, list[float]]]:
    buoys: dict[str, dict[str, list[float]]] = {}
    for n in doc.get("nodes", []):
        g = str(n.get("guid", "")).lower()
        if g in ("32800000-0000-4000-8000-000000000301", "32800000-0000-4000-8000-000000000302"):
            buoys[g] = {
                "position": [float(x) for x in n["position"]],
                "rotation": [float(x) for x in n["rotation"]],
                "scale": [float(x) for x in n["scale"]],
            }
    return buoys
