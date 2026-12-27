"""Arm A: Atlantis Structured P0-B offline snapshot workspace adapter with tool interface (Spec 0334 R4)."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path
from typing import Any


class AtlantisStructuredArm:
    name = "atlantis_structured"
    oracle_arm = "atlantis"

    def __init__(self, repo_root: Path, workspace_dir: Path, cli_dll: Path, oracle_dll: Path) -> None:
        self.repo_root = repo_root
        self.sample_dir = repo_root / "examples" / "csharp" / "Tidefront"
        self.workspace_dir = workspace_dir
        self.cli_dll = cli_dll
        self.oracle_dll = oracle_dll
        self.version_by_round: dict[str, int] = {}

    def _cli(self, *args: str) -> tuple[int, dict[str, Any] | str]:
        cmd = ["dotnet", str(self.cli_dll), *args, "--json"]
        proc = subprocess.run(cmd, capture_output=True, text=True, check=False)
        out = (proc.stdout or "").strip()
        try:
            return proc.returncode, json.loads(out) if out else {"ok": proc.returncode == 0, "stderr": proc.stderr}
        except json.JSONDecodeError:
            return proc.returncode, out or proc.stderr

    def init_workspace(self) -> dict[str, Any]:
        rc, res = self._cli("init", "--source", str(self.sample_dir), "--workspace", str(self.workspace_dir))
        if rc != 0:
            raise RuntimeError(f"Atlantis workspace init failed: {res}")
        self.version_by_round["R00"] = 1
        return res if isinstance(res, dict) else {"raw": res}

    def status(self) -> dict[str, Any]:
        rc, res = self._cli("status", "--workspace", str(self.workspace_dir))
        if rc != 0 or not isinstance(res, dict):
            raise RuntimeError(f"Atlantis status failed: {res}")
        return res["data"]

    def describe_scope(self) -> dict[str, Any]:
        rc, res = self._cli("describe", "--workspace", str(self.workspace_dir))
        if rc != 0 or not isinstance(res, dict):
            raise RuntimeError(f"Atlantis describe failed: {res}")
        return res["data"]

    def active_version(self) -> int:
        return int(self.status()["active"]["activeVersion"])

    def active_version_dir(self) -> Path:
        return self.workspace_dir / "versions" / f"v{self.active_version():04d}"

    def candidate_dir(self, candidate_id: str) -> Path:
        return self.workspace_dir / "candidates" / candidate_id

    def version_dir(self, version: int) -> Path:
        return self.workspace_dir / "versions" / f"v{version:04d}"

    def read_current_state(self) -> tuple[dict[str, Any], dict[str, dict[str, list[float]]]]:
        vdir = self.active_version_dir()
        waves = json.loads((vdir / "gameplay/waves/baseline.waves.json").read_text(encoding="utf-8"))
        buoys = _parse_scene_buoys(vdir / "assets/scenes/tidefront_level.scene.txt")
        return waves, buoys

    def read_round_snapshot(self, round_id: str) -> tuple[dict[str, Any], dict[str, dict[str, list[float]]], Path]:
        v = self.version_by_round[round_id]
        vdir = self.version_dir(v)
        waves = json.loads((vdir / "gameplay/waves/baseline.waves.json").read_text(encoding="utf-8"))
        buoys = _parse_scene_buoys(vdir / "assets/scenes/tidefront_level.scene.txt")
        return waves, buoys, vdir

    def propose(
        self,
        wave_moves: list[dict[str, Any]] | None,
        scene_edits: list[dict[str, Any]] | None,
        base_version: int | None = None,
    ) -> tuple[bool, dict[str, Any]]:
        bv = base_version if base_version is not None else self.active_version()
        tmp = self.workspace_dir / ".p0c_patch_tmp"
        tmp.mkdir(parents=True, exist_ok=True)
        has_w = bool(wave_moves)
        has_s = bool(scene_edits)
        if has_w and has_s:
            cp = tmp / "combined.json"
            cp.write_text(json.dumps({
                "baseVersion": bv,
                "wavePatch": {"schema": "tidefront.wave_patch/1", "baseVersion": bv, "waveId": "wave_3", "moves": wave_moves},
                "scenePatch": {"schema": "tidefront.scene_patch/1", "baseVersion": bv, "edits": scene_edits},
            }), encoding="utf-8")
            rc, res = self._cli("propose-combined", "--workspace", str(self.workspace_dir), "--patch", str(cp))
        elif has_w:
            wp = tmp / "wave.json"
            wp.write_text(json.dumps({"schema": "tidefront.wave_patch/1", "baseVersion": bv, "waveId": "wave_3", "moves": wave_moves}), encoding="utf-8")
            rc, res = self._cli("propose-wave", "--workspace", str(self.workspace_dir), "--patch", str(wp))
        elif has_s:
            sp = tmp / "scene.json"
            sp.write_text(json.dumps({"schema": "tidefront.scene_patch/1", "baseVersion": bv, "edits": scene_edits}), encoding="utf-8")
            rc, res = self._cli("propose-scene", "--workspace", str(self.workspace_dir), "--patch", str(sp))
        else:
            return False, {"ok": False, "code": "NO_EFFECTIVE_CHANGE"}
        return rc == 0, res if isinstance(res, dict) else {"raw": res}

    # Checks CLI exit code AND receipt verdict/oracleExitCode so failed candidates never appear verified (Major 06).
    def verify_candidate(self, candidate_id: str) -> tuple[bool, dict[str, Any]]:
        rc, res = self._cli("verify", "--workspace", str(self.workspace_dir), "--candidate", candidate_id, "--oracle", str(self.oracle_dll))
        parsed = res if isinstance(res, dict) else {"ok": False, "raw": res}
        data = parsed.get("data") or {}
        verified_pass = (
            rc == 0
            and bool(parsed.get("ok"))
            and data.get("verdict") == "PASS"
            and data.get("oracleExitCode") == 0
        )
        return verified_pass, parsed

    def accept_candidate(self, candidate_id: str, expected_version: int, request_key: str) -> tuple[bool, dict[str, Any]]:
        rc, res = self._cli(
            "accept", "--workspace", str(self.workspace_dir),
            "--candidate", candidate_id, "--expected-version", str(expected_version), "--request-key", request_key,
        )
        return rc == 0, res if isinstance(res, dict) else {"raw": res}

    def rollback_to(self, target_version: int, expected_version: int, request_key: str) -> tuple[bool, dict[str, Any]]:
        rc, res = self._cli(
            "rollback", "--workspace", str(self.workspace_dir),
            "--to", str(target_version), "--expected-version", str(expected_version), "--request-key", request_key,
        )
        return rc == 0, res if isinstance(res, dict) else {"raw": res}

    def apply_human_edit(self, injection: dict[str, Any]) -> dict[str, Any]:
        v = self.active_version()
        tmp = self.workspace_dir / ".p0c_human_tmp"
        tmp.mkdir(parents=True, exist_ok=True)
        payload: dict[str, Any] = {"baseVersion": v}
        if injection.get("sceneEdits"):
            payload["scenePatch"] = {"schema": "tidefront.scene_patch/1", "baseVersion": v, "edits": injection["sceneEdits"]}
        if injection.get("waveMoves"):
            payload["wavePatch"] = {"schema": "tidefront.wave_patch/1", "baseVersion": v, "waveId": "wave_3", "moves": injection["waveMoves"]}
        hp = tmp / f"{injection['id']}.json"
        hp.write_text(json.dumps(payload), encoding="utf-8")
        rc, res = self._cli(
            "human-edit", "--workspace", str(self.workspace_dir),
            "--expected-version", str(v), "--request-key", f"human_{injection['id']}", "--patch", str(hp),
        )
        if rc != 0:
            raise RuntimeError(f"Atlantis human-edit {injection['id']} failed: {res}")
        return res if isinstance(res, dict) else {"raw": res}

    # Dispatches real structured P0-B tools for live multi-step M5 agents (Major 01 Option A).
    def execute_agent_tool(self, tool_name: str, args: dict[str, Any]) -> dict[str, Any]:
        if tool_name == "experiment_status":
            return {"ok": True, "data": self.status()}
        if tool_name == "experiment_describe_scope":
            return {"ok": True, "data": self.describe_scope()}
        if tool_name == "experiment_propose_wave":
            ok, res = self.propose(args.get("moves") or [], None, args.get("baseVersion"))
            return {"ok": ok, "result": res}
        if tool_name == "experiment_propose_scene":
            ok, res = self.propose(None, args.get("edits") or [], args.get("baseVersion"))
            return {"ok": ok, "result": res}
        if tool_name == "experiment_propose_combined":
            ok, res = self.propose(args.get("waveMoves") or [], args.get("sceneEdits") or [], args.get("baseVersion"))
            return {"ok": ok, "result": res}
        if tool_name == "experiment_verify":
            ok, res = self.verify_candidate(str(args.get("candidateId", "")))
            return {"ok": ok, "verifiedPass": ok, "result": res}
        return {"ok": False, "code": "EX_UNKNOWN_TOOL", "message": f"Unknown Arm A tool '{tool_name}'."}

    def record_round_snapshot(self, round_id: str) -> Path:
        self.version_by_round[round_id] = self.active_version()
        return self.active_version_dir()


def _parse_scene_buoys(scene_path: Path) -> dict[str, dict[str, list[float]]]:
    buoys: dict[str, dict[str, list[float]]] = {}
    for line in scene_path.read_text(encoding="utf-8").splitlines():
        if not line.startswith("node:"):
            continue
        toks = line[5:].split()
        guid = None
        pos = [0.0, 0.0, 0.0]
        rot = [0.0, 0.0, 0.0]
        scl = [1.0, 1.0, 1.0]
        i = 0
        while i < len(toks):
            t = toks[i]
            if t.startswith("guid="):
                guid = t[5:].lower()
            elif t.startswith("position="):
                pos = [float(t[9:]), float(toks[i + 1]), float(toks[i + 2])]
                i += 2
            elif t.startswith("rotation="):
                rot = [float(t[9:]), float(toks[i + 1]), float(toks[i + 2])]
                i += 2
            elif t.startswith("scale="):
                scl = [float(t[6:]), float(toks[i + 1]), float(toks[i + 2])]
                i += 2
            i += 1
        if guid in ("32800000-0000-4000-8000-000000000301", "32800000-0000-4000-8000-000000000302"):
            buoys[guid] = {"position": pos, "rotation": rot, "scale": scl}
    return buoys
