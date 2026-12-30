"""P2-C controlled ablation arms: Arm A1 (diagnostics + playtest triage) and Arm A2 (sandboxed TS rule builder) (Spec 0357 R2)."""
from __future__ import annotations

import json
import subprocess
import uuid
from pathlib import Path
from typing import Any

from arm_atlantis import AtlantisStructuredArm


class AtlantisDiagnosticsArm(AtlantisStructuredArm):
    """Arm A1: Arm A0 structured workspace + P1-C diagnose + P2-A playtest/auto-repair tools."""

    name = "atlantis_diagnostics"
    oracle_arm = "atlantis"

    def diagnose(self, since_version: int | None = None, candidate_id: str | None = None) -> tuple[bool, dict[str, Any]]:
        args = ["diagnose", "--workspace", str(self.workspace_dir)]
        if since_version is not None:
            args.extend(["--since", str(since_version)])
        if candidate_id:
            args.extend(["--candidate", candidate_id])
        rc, res = self._cli(*args)
        return rc == 0, res if isinstance(res, dict) else {"ok": False, "raw": res}

    def playtest(self, candidate_id: str | None = None, spec: dict[str, Any] | None = None) -> tuple[bool, dict[str, Any]]:
        args = ["playtest", "--workspace", str(self.workspace_dir)]
        if candidate_id:
            args.extend(["--candidate", candidate_id])
        if spec is not None:
            tmp = self.workspace_dir / ".p0c_patch_tmp"
            tmp.mkdir(parents=True, exist_ok=True)
            sp = tmp / f"pt_spec_{uuid.uuid4().hex[:8]}.json"
            sp.write_text(json.dumps(spec), encoding="utf-8")
            args.extend(["--spec", str(sp)])
        rc, res = self._cli(*args)
        return rc == 0, res if isinstance(res, dict) else {"ok": False, "raw": res}

    def auto_repair(self, candidate_id: str, spec: dict[str, Any] | None = None) -> tuple[bool, dict[str, Any]]:
        args = ["auto-repair", "--workspace", str(self.workspace_dir), "--candidate", candidate_id]
        if spec is not None:
            tmp = self.workspace_dir / ".p0c_patch_tmp"
            tmp.mkdir(parents=True, exist_ok=True)
            sp = tmp / f"ar_spec_{uuid.uuid4().hex[:8]}.json"
            sp.write_text(json.dumps(spec), encoding="utf-8")
            args.extend(["--spec", str(sp)])
        rc, res = self._cli(*args)
        return rc == 0, res if isinstance(res, dict) else {"ok": False, "raw": res}

    def execute_agent_tool(self, tool_name: str, args: dict[str, Any]) -> dict[str, Any]:
        if tool_name == "experiment_diagnose":
            since_v = args.get("sinceVersion")
            ok, res = self.diagnose(int(since_v) if since_v is not None else None, args.get("candidateId"))
            return {"ok": ok, "result": res}
        if tool_name == "experiment_playtest":
            ok, res = self.playtest(args.get("candidateId"), args.get("spec"))
            return {"ok": ok, "result": res}
        if tool_name == "experiment_auto_repair":
            ok, res = self.auto_repair(str(args.get("candidateId", "")), args.get("spec"))
            return {"ok": ok, "result": res}
        return super().execute_agent_tool(tool_name, args)


class AtlantisTsRuleBuilderArm(AtlantisDiagnosticsArm):
    """Arm A2: Arm A1 + offline pure-data TypeScript rule builder compiled strictly through ExperimentWorkspace validators."""

    name = "atlantis_ts_builder"
    oracle_arm = "atlantis"

    def compile_ts_rule(
        self,
        ts_source: str,
        base_version: int | None = None,
        auto_propose: bool = True,
    ) -> tuple[bool, dict[str, Any]]:
        bv = base_version if base_version is not None else self.active_version()
        compiler = self.repo_root / "benchmarks" / "p0c_tidefront" / "ts_rule_builder" / "compile_rule.ts"
        tmp = self.workspace_dir / ".p0c_ts_tmp"
        tmp.mkdir(parents=True, exist_ok=True)
        script_file = tmp / f"rule_{uuid.uuid4().hex[:8]}.ts"
        script_file.write_text(ts_source, encoding="utf-8")

        try:
            proc = subprocess.run(
                ["node", "--experimental-strip-types", str(compiler), "--script", str(script_file), "--base-version", str(bv)],
                capture_output=True, text=True, timeout=5.0, check=False,
            )
        except subprocess.TimeoutExpired:
            return False, {"ok": False, "code": "TS_COMPILE_TIMEOUT", "message": "TS rule script exceeded 5s timeout."}
        finally:
            script_file.unlink(missing_ok=True)

        out = (proc.stdout or "").strip()
        try:
            compiled = json.loads(out) if out else {"ok": False, "code": "TS_EMPTY_OUTPUT", "message": (proc.stderr or "").strip()}
        except json.JSONDecodeError:
            return False, {"ok": False, "code": "TS_MALFORMED_OUTPUT", "message": (out or proc.stderr).strip()[:240]}

        if proc.returncode != 0 or not compiled.get("ok"):
            return False, compiled

        patch = compiled["data"]
        if not auto_propose:
            return True, compiled

        wave_patch = patch.get("wavePatch")
        scene_patch = patch.get("scenePatch")
        patch_bv = patch.get("baseVersion", bv)
        req_id = uuid.uuid4().hex[:8]
        req_file: Path | None = None
        # Forward validated compiled patch verbatim so waveId and baseVersion are never rewritten on combined paths (M08).
        if wave_patch and scene_patch:
            req_file = tmp / f"combined_{req_id}.json"
            req_file.write_text(json.dumps({
                "baseVersion": patch_bv,
                "wavePatch": wave_patch,
                "scenePatch": scene_patch,
            }), encoding="utf-8")
            rc_p, prop_res = self._cli("propose-combined", "--workspace", str(self.workspace_dir), "--patch", str(req_file))
            ok_p = rc_p == 0
        elif wave_patch:
            req_file = tmp / f"wave_{req_id}.json"
            req_file.write_text(json.dumps(wave_patch), encoding="utf-8")
            rc_p, prop_res = self._cli("propose-wave", "--workspace", str(self.workspace_dir), "--patch", str(req_file))
            ok_p = rc_p == 0
        elif scene_patch:
            req_file = tmp / f"scene_{req_id}.json"
            req_file.write_text(json.dumps(scene_patch), encoding="utf-8")
            rc_p, prop_res = self._cli("propose-scene", "--workspace", str(self.workspace_dir), "--patch", str(req_file))
            ok_p = rc_p == 0
        else:
            ok_p, prop_res = False, {"ok": False, "code": "NO_EFFECTIVE_CHANGE"}
        return ok_p, {
            "ok": ok_p,
            "compiled": patch,
            "requestPath": str(req_file) if req_file is not None else None,
            "proposal": prop_res,
            "data": prop_res.get("data") if isinstance(prop_res, dict) else None,
        }

    def execute_agent_tool(self, tool_name: str, args: dict[str, Any]) -> dict[str, Any]:
        if tool_name == "experiment_compile_ts_rule":
            bv = args.get("baseVersion")
            auto_prop = bool(args.get("autoPropose", True))
            ok, res = self.compile_ts_rule(str(args.get("source", "")), int(bv) if bv is not None else None, auto_propose=auto_prop)
            return {"ok": ok, "result": res}
        return super().execute_agent_tool(tool_name, args)
