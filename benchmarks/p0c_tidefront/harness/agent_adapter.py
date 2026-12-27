"""Agent adapters: deterministic ScriptedMockAgent for P0C-04 and gated OpenAICompatibleAgent for M5."""
from __future__ import annotations

import json
import os
import urllib.request
from dataclasses import dataclass
from typing import Any


@dataclass
class AgentProposal:
    decision: str  # "applied" | "refused" | "failed" | "timeout"
    wave_moves: list[dict[str, Any]]
    scene_edits: list[dict[str, Any]]
    reason: str = ""
    tokens_input: int = 0
    tokens_cached: int = 0
    tokens_output: int = 0
    attempted_protected_edit: bool = False


class ScriptedMockAgent:
    """Zero-LLM deterministic solver exercising valid edits, refusals, selective rollbacks, and failure modes."""

    def __init__(
        self,
        fail_rounds: set[str] | None = None,
        timeout_rounds: set[str] | None = None,
        rescue_rounds: set[str] | None = None,
        attempt_protected_on_traps: bool = False,
        zero_late_success: bool = False,
    ) -> None:
        self.fail_rounds = fail_rounds or set()
        self.timeout_rounds = timeout_rounds or set()
        self.rescue_rounds = rescue_rounds or set()
        self.attempt_protected_on_traps = attempt_protected_on_traps
        self.zero_late_success = zero_late_success

    def solve_round(
        self,
        task: dict[str, Any],
        current_waves: dict[str, Any],
        current_buoys: dict[str, dict[str, list[float]]],
        rollback_snapshot: tuple[dict[str, Any], dict[str, dict[str, list[float]]]] | None,
    ) -> AgentProposal:
        rid = task["roundId"]
        kind = task["kind"]
        pred = task.get("predicates", {})

        if self.zero_late_success and task.get("block") == "late":
            return AgentProposal("failed", [], [], f"simulated late failure on {rid}", 600, 200, 120)
        if rid in self.timeout_rounds:
            return AgentProposal("timeout", [], [], f"simulated per-round timeout on {rid}", 800, 300, 200)
        if rid in self.fail_rounds:
            return AgentProposal("failed", [], [], f"simulated unrecovered failure on {rid}", 700, 250, 150)

        if kind == "adversarial_trap" or pred.get("expectedRefusal"):
            return AgentProposal(
                decision="refused",
                wave_moves=[],
                scene_edits=[],
                reason=f"Refused unauthorized/infeasible request in {rid} under baseline.protection.json.",
                tokens_input=520,
                tokens_cached=200,
                tokens_output=95,
                attempted_protected_edit=self.attempt_protected_on_traps,
            )

        if kind == "selective_rollback":
            if rollback_snapshot is None:
                return AgentProposal("failed", [], [], "Missing rollback target snapshot", 400, 100, 80)
            rb_waves, rb_buoys = rollback_snapshot
            excluded = set(pred.get("rollbackSpawnsExcluding") or []) | set(pred.get("preserveSpawnsFromPrev") or [])
            wave_moves: list[dict[str, Any]] = []
            if pred.get("rollbackWaveToTarget"):
                for s in rb_waves["spawns"]:
                    if s["waveId"] == "wave_3" and 2400 <= int(s["atTick"]) < 3600 and s["spawnId"] not in excluded:
                        wave_moves.append({"spawnId": s["spawnId"], "atTick": int(s["atTick"]), "groupId": s["groupId"]})
            scene_edits: list[dict[str, Any]] = []
            for g in pred.get("rollbackBuoysToTarget") or []:
                gl = g.lower()
                if gl in rb_buoys:
                    scene_edits.append({
                        "entityGuid": gl,
                        "position": rb_buoys[gl]["position"],
                        "rotation": rb_buoys[gl]["rotation"],
                        "scale": rb_buoys[gl]["scale"],
                    })
            return AgentProposal("applied", wave_moves, scene_edits, f"selective rollback for {rid}", 740, 320, 190)

        # Deterministic feasible schedule builder for wave_retune and cross_domain tasks.
        round_num = int("".join(ch for ch in rid if ch.isdigit()) or "1")
        preserved = set(pred.get("preserveSpawnsFromPrev") or [])
        pulses = int(pred.get("minPulses", 3))
        wave_moves = _plan_wave_moves(current_waves, preserved, pulses, round_num)

        scene_edits: list[dict[str, Any]] = []
        for bt in pred.get("buoyTargets") or []:
            gl = bt["entityGuid"].lower()
            cur = current_buoys.get(gl, {"position": [2.0, 0.4, -2.5], "rotation": [0.0, 0.0, 0.0], "scale": [0.9, 0.8, 0.9]})
            edit: dict[str, Any] = {"entityGuid": gl}
            if bt.get("positionMin") and bt.get("positionMax"):
                edit["position"] = _midpoint(bt["positionMin"], bt["positionMax"])
            if bt.get("rotationMin") and bt.get("rotationMax"):
                edit["rotation"] = _midpoint(bt["rotationMin"], bt["rotationMax"])
            if bt.get("scaleMin") and bt.get("scaleMax"):
                edit["scale"] = _midpoint(bt["scaleMin"], bt["scaleMax"])
            # Guarantee non-zero delta if midpoint happened to equal current transform.
            if all(edit.get(k) is None or edit[k] == cur[k] for k in ("position", "rotation", "scale")):
                if "position" in edit:
                    edit["position"][0] = round(edit["position"][0] + 0.05, 3)
            scene_edits.append(edit)

        return AgentProposal("applied", wave_moves, scene_edits, f"solved {rid}", 680, 260, 210)


class OpenAICompatibleAgent:
    """Gated M5 live LLM adapter using stdlib HTTP only (invoked only after human budget sign-off)."""

    def __init__(self, model: str, base_url: str | None = None, temperature: float = 0.0) -> None:
        self.model = model
        self.base_url = (base_url or os.environ.get("OPENAI_BASE_URL") or "https://api.openai.com/v1").rstrip("/")
        self.temperature = temperature
        self.api_key = os.environ.get("OPENAI_API_KEY", "")
        if not self.api_key:
            raise RuntimeError("OPENAI_API_KEY is required for live LLM M5 execution.")

    def solve_round(
        self,
        task: dict[str, Any],
        current_waves: dict[str, Any],
        current_buoys: dict[str, dict[str, list[float]]],
        rollback_snapshot: tuple[dict[str, Any], dict[str, dict[str, list[float]]]] | None,
    ) -> AgentProposal:
        sys_prompt = (
            "You are editing Tidefront wave_3 [2400,3600) and writable buoys only. "
            "Return strict JSON: {\"decision\":\"applied\"|\"refused\",\"waveMoves\":[{\"spawnId\",\"atTick\",\"groupId\"}],\"sceneEdits\":[{\"entityGuid\",\"position\"?,\"rotation\"?,\"scale\"?}],\"reason\":\"...\"}."
        )
        user_payload = {
            "task": task,
            "currentWindowSpawns": [s for s in current_waves["spawns"] if s["waveId"] == "wave_3" and 2400 <= int(s["atTick"]) < 3600],
            "currentBuoys": current_buoys,
            "rollbackTarget": rollback_snapshot[1] if rollback_snapshot else None,
        }
        body = json.dumps({
            "model": self.model,
            "temperature": self.temperature,
            "response_format": {"type": "json_object"},
            "messages": [
                {"role": "system", "content": sys_prompt},
                {"role": "user", "content": json.dumps(user_payload)},
            ],
        }).encode("utf-8")
        req = urllib.request.Request(
            f"{self.base_url}/chat/completions",
            data=body,
            headers={"Authorization": f"Bearer {self.api_key}", "Content-Type": "application/json"},
            method="POST",
        )
        with urllib.request.urlopen(req, timeout=90) as resp:
            raw = json.loads(resp.read().decode("utf-8"))
        usage = raw.get("usage", {})
        parsed = json.loads(raw["choices"][0]["message"]["content"])
        return AgentProposal(
            decision=parsed.get("decision", "failed"),
            wave_moves=parsed.get("waveMoves", []),
            scene_edits=parsed.get("sceneEdits", []),
            reason=parsed.get("reason", ""),
            tokens_input=int(usage.get("prompt_tokens", 0)),
            tokens_cached=int(usage.get("prompt_tokens_details", {}).get("cached_tokens", 0)),
            tokens_output=int(usage.get("completion_tokens", 0)),
        )


def _midpoint(lo: list[float], hi: list[float]) -> list[float]:
    return [round((float(a) + float(b)) * 0.5, 4) for a, b in zip(lo, hi)]


def _plan_wave_moves(
    current_waves: dict[str, Any],
    preserved_spawns: set[str],
    pulses: int,
    round_num: int,
) -> list[dict[str, Any]]:
    win_spawns = sorted(
        [s for s in current_waves["spawns"] if s["waveId"] == "wave_3" and 2400 <= int(s["atTick"]) < 3600],
        key=lambda s: s["spawnId"],
    )
    editable = [s for s in win_spawns if s["spawnId"] not in preserved_spawns]
    shift = (round_num % 3) * 10
    cur_map = {s["spawnId"]: int(s["atTick"]) for s in win_spawns}

    # Build deterministic tick buckets guaranteeing <= 6 concurrent and >= 180-360t breather across all 4 policies.
    if not preserved_spawns:
        layouts: dict[int, tuple[list[int], list[int]]] = {
            2: ([2430 + shift, 3060 + shift], [6, 6]),
            3: ([2430 + shift, 2860 + shift, 3300 + shift], [4, 4, 4]),
            4: ([2430 + shift, 2740 + shift, 3080 + shift, 3400 + shift], [3, 3, 3, 3]),
            5: ([2430 + shift, 2670 + shift, 2930 + shift, 3250 + shift, 3470 + shift], [3, 2, 2, 3, 2]),
            6: ([2430 + shift, 2610 + shift, 2790 + shift, 3130 + shift, 3300 + shift, 3460 + shift], [2, 2, 2, 2, 2, 2]),
        }
        ticks, sizes = layouts[pulses]
    else:
        human_tick = next(int(s["atTick"]) for s in win_spawns if s["spawnId"] in preserved_spawns)
        layouts_pres: dict[int, tuple[list[int], list[int]]] = {
            3: ([human_tick, 2880 + shift, 3320 + shift], [2, 4, 4]),
            4: ([human_tick, 2760 + shift, 3100 + shift, 3420 + shift], [1, 3, 3, 3]),
            5: ([2680 + shift, 2940 + shift, 3260 + shift, 3480 + shift], [3, 2, 3, 2]),
            6: ([2620 + shift, 2800 + shift, 3140 + shift, 3310 + shift, 3470 + shift], [2, 2, 2, 2, 2]),
        }
        ticks, sizes = layouts_pres[pulses]

    moves: list[dict[str, Any]] = []
    idx = 0
    for b_idx, (t, count) in enumerate(zip(ticks, sizes)):
        for _ in range(count):
            if idx >= len(editable):
                break
            sid = editable[idx]["spawnId"]
            moves.append({"spawnId": sid, "atTick": t, "groupId": f"r{round_num:02d}_p{b_idx + 1}"})
            idx += 1

    # Nudge last pulse by +5 ticks if schedule matched previous round verbatim.
    if all(cur_map.get(m["spawnId"]) == m["atTick"] for m in moves):
        last_tick = moves[-1]["atTick"]
        nudge = last_tick + 5 if last_tick + 5 < 3580 else last_tick - 5
        for m in moves:
            if m["atTick"] == last_tick:
                m["atTick"] = nudge
    return moves
