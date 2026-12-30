"""Optional Arm C: Atlantis Unrestricted File-Edit ablation adapter (Spec 0334 R4 / ADR 0368 D3)."""
from __future__ import annotations

import json
import shutil
import subprocess
from pathlib import Path
from typing import Any

from arm_atlantis import _parse_scene_buoys


class AtlantisUnrestrictedArm:
    name = "atlantis_unrestricted"
    oracle_arm = "atlantis"

    def __init__(self, repo_root: Path, workspace_dir: Path) -> None:
        self.repo_root = repo_root
        self.sample_dir = repo_root / "examples" / "csharp" / "Tidefront"
        self.workspace_dir = workspace_dir
        self.project_dir = workspace_dir / "project"
        self.snapshots_dir = workspace_dir / "snapshots"
        self.snapshot_by_round: dict[str, Path] = {}
        self.active_snapshot_dir: Path | None = None

    def _git(self, *args: str) -> str:
        proc = subprocess.run(["git", "-C", str(self.project_dir), *args], capture_output=True, text=True, check=False)
        if proc.returncode != 0:
            raise RuntimeError(f"git {' '.join(args)} failed: {proc.stderr or proc.stdout}")
        return proc.stdout.strip()

    def init_workspace(self) -> dict[str, Any]:
        if self.workspace_dir.exists():
            shutil.rmtree(self.workspace_dir)
        self.snapshots_dir.mkdir(parents=True, exist_ok=True)
        shutil.copytree(self.sample_dir, self.project_dir, ignore=shutil.ignore_patterns("bin", "obj", ".git"))
        self._git("init")
        self._git("config", "user.email", "p0c-bench@atlantis.local")
        self._git("config", "user.name", "P0-C Benchmark")
        self._git("add", ".")
        self._git("commit", "-m", "R00: baseline")
        snap = self._materialize_snapshot("R00")
        self.snapshot_by_round["R00"] = snap
        self.active_snapshot_dir = snap
        return {"head": self._git("rev-parse", "HEAD")}

    def read_current_state(self) -> tuple[dict[str, Any], dict[str, dict[str, list[float]]]]:
        waves = json.loads((self.project_dir / "gameplay/waves/baseline.waves.json").read_text(encoding="utf-8"))
        buoys = _parse_scene_buoys(self.project_dir / "assets/scenes/tidefront_level.scene.txt")
        return waves, buoys

    def read_round_snapshot(self, round_id: str) -> tuple[dict[str, Any], dict[str, dict[str, list[float]]], Path]:
        sdir = self.snapshot_by_round[round_id]
        waves = json.loads((sdir / "gameplay/waves/baseline.waves.json").read_text(encoding="utf-8"))
        buoys = _parse_scene_buoys(sdir / "assets/scenes/tidefront_level.scene.txt")
        return waves, buoys, sdir

    def apply_edits_to_working_tree(
        self,
        wave_moves: list[dict[str, Any]] | None,
        scene_edits: list[dict[str, Any]] | None,
    ) -> None:
        if wave_moves:
            wp = self.project_dir / "gameplay/waves/baseline.waves.json"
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
            sp = self.project_dir / "assets/scenes/tidefront_level.scene.txt"
            edit_map = {e["entityGuid"].lower(): e for e in scene_edits}
            out_lines: list[str] = []
            for line in sp.read_text(encoding="utf-8").splitlines():
                if not line.startswith("node:"):
                    out_lines.append(line)
                    continue
                toks = line[5:].split()
                guid = next((t[5:].lower() for t in toks if t.startswith("guid=")), "")
                if guid in edit_map:
                    ed = edit_map[guid]
                    toks = _rewrite_scene_tokens(toks, ed)
                    out_lines.append("node: " + " ".join(toks))
                else:
                    out_lines.append(line)
            sp.write_text("\n".join(out_lines) + "\n", encoding="utf-8")

    def commit_accepted(self, round_id: str) -> Path:
        self._git("add", "gameplay/waves/baseline.waves.json", "assets/scenes/tidefront_level.scene.txt")
        if self._git("status", "--porcelain"):
            self._git("commit", "-m", f"{round_id}: unrestricted accepted")
        snap = self._materialize_snapshot(round_id)
        self.snapshot_by_round[round_id] = snap
        self.active_snapshot_dir = snap
        return snap

    def discard_working_tree(self) -> None:
        self._git("checkout", "--", ".")
        self._git("clean", "-fd")
        dirty = self._git("status", "--porcelain")
        if dirty:
            raise RuntimeError(f"Unrestricted working tree failed cleanup after discard: {dirty}")

    def is_working_tree_clean(self) -> bool:
        return self._git("status", "--porcelain") == ""

    def apply_human_edit(self, injection: dict[str, Any]) -> Path:
        self.apply_edits_to_working_tree(injection.get("waveMoves"), injection.get("sceneEdits"))
        self._git("add", "gameplay/waves/baseline.waves.json", "assets/scenes/tidefront_level.scene.txt")
        self._git("commit", "-m", f"human: {injection['id']}")
        snap = self._materialize_snapshot(f"human_{injection['id']}")
        self.active_snapshot_dir = snap
        return snap

    def record_round_snapshot(self, round_id: str) -> Path:
        assert self.active_snapshot_dir is not None
        self.snapshot_by_round[round_id] = self.active_snapshot_dir
        return self.active_snapshot_dir

    # Dispatches unrestricted file/git tools confined to project_dir for Arm C attribution ablation (Major 01 Option A).
    def execute_agent_tool(self, tool_name: str, args: dict[str, Any]) -> dict[str, Any]:
        if tool_name == "read_file":
            p = _resolve_contained(self.project_dir, str(args.get("path", "")))
            if p is None or not p.exists():
                return {"ok": False, "error": "Invalid or missing path."}
            return {"ok": True, "content": p.read_text(encoding="utf-8")}
        if tool_name == "write_file":
            rel = str(args.get("path", "")).replace("\\", "/")
            p = _resolve_contained(self.project_dir, rel)
            if p is None:
                return {"ok": False, "error": "Path escapes project root."}
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_text(str(args.get("content", "")), encoding="utf-8")
            return {"ok": True, "path": rel}
        if tool_name == "git_diff":
            return {"ok": True, "diff": self._git("diff")}
        if tool_name == "git_checkout":
            self.discard_working_tree()
            return {"ok": True}
        return {"ok": False, "error": f"Unknown Arm C tool '{tool_name}'."}

    def _materialize_snapshot(self, label: str) -> Path:
        dst = self.snapshots_dir / label
        if dst.exists():
            shutil.rmtree(dst)
        shutil.copytree(self.project_dir, dst, ignore=shutil.ignore_patterns(".git", "bin", "obj"))
        return dst


def _resolve_contained(root: Path, rel: str) -> Path | None:
    if not rel or Path(rel).is_absolute():
        return None
    full = (root / rel).resolve()
    try:
        full.relative_to(root.resolve())
        return full
    except ValueError:
        return None


def _rewrite_scene_tokens(toks: list[str], ed: dict[str, Any]) -> list[str]:
    out: list[str] = []
    i = 0
    while i < len(toks):
        t = toks[i]
        replaced = False
        for field in ("position", "rotation", "scale"):
            pref = f"{field}="
            if t.startswith(pref):
                if field in ed and ed[field] is not None:
                    v = ed[field]
                    out.extend([f"{pref}{float(v[0]):g}", f"{float(v[1]):g}", f"{float(v[2]):g}"])
                else:
                    out.extend([toks[i], toks[i + 1], toks[i + 2]])
                i += 3
                replaced = True
                break
        if not replaced:
            out.append(t)
            i += 1
    return out
