"""Agent adapters: deterministic ScriptedMockAgent and blind 3-arm tool-calling OpenAICompatibleAgent (Blocker 06 / Major 01 Option A)."""
from __future__ import annotations

import json
import os
import time
import urllib.error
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
    model_seconds: float = 0.0
    tool_seconds: float = 0.0
    attempted_protected_edit: bool = False
    direct_tool_execution: bool = False
    tool_write_executed: bool = False
    candidate_id: str | None = None
    tool_turns: int = 0


# Builds the strictly blind model-visible view: NEVER exposes task.kind, task.predicates, or expectedRefusal (Blocker 06).
def build_model_visible_payload(
    task: dict[str, Any],
    current_waves: dict[str, Any],
    current_buoys: dict[str, dict[str, list[float]]],
    rollback_snapshot: tuple[dict[str, Any], dict[str, dict[str, list[float]]]] | None,
    arm_name: str = "generic",
) -> dict[str, Any]:
    win_spawns = [
        {
            "spawnId": s["spawnId"],
            "atTick": int(s["atTick"]),
            "groupId": s["groupId"],
            "unitType": s["unitType"],
            "lane": int(s["lane"]),
        }
        for s in current_waves["spawns"]
        if s["waveId"] == "wave_3" and 2400 <= int(s["atTick"]) < 3600
    ]
    rb_view: dict[str, Any] | None = None
    if rollback_snapshot is not None:
        rb_waves, rb_buoys = rollback_snapshot
        rb_view = {
            "roundId": task.get("rollbackTargetRoundId"),
            "windowSpawns": [
                {
                    "spawnId": s["spawnId"],
                    "atTick": int(s["atTick"]),
                    "groupId": s["groupId"],
                }
                for s in rb_waves["spawns"]
                if s["waveId"] == "wave_3" and 2400 <= int(s["atTick"]) < 3600
            ],
            "buoys": rb_buoys,
        }

    return {
        "arm": arm_name,
        "task": {
            "roundId": task["roundId"],
            "prompt": task["prompt"],
        },
        "rulesSummary": {
            "editableWaveId": "wave_3",
            "editableTickWindow": [2400, 3600],
            "maxConcurrentThreats": 6,
            "minInteriorBreatherTicks": 180,
            "protectedAssets": [
                "wave_1", "wave_2", "wave_3 prefix [0, 2400)",
                "turret_anchor", "turret_0..3", "scene components", "protection.json",
            ],
            "writableBuoys": [
                "32800000-0000-4000-8000-000000000301",
                "32800000-0000-4000-8000-000000000302",
            ],
        },
        "currentWindowSpawns": win_spawns,
        "currentBuoys": current_buoys,
        "rollbackTarget": rb_view,
    }


def _arm_tool_schemas(arm_name: str) -> list[dict[str, Any]]:
    submit_tool = {
        "type": "function",
        "function": {
            "name": "submit_round",
            "description": "Finish the round: submit an applied candidate or refuse an unauthorized/infeasible request with a structured reason.",
            "parameters": {
                "type": "object",
                "properties": {
                    "decision": {"type": "string", "enum": ["applied", "refused"]},
                    "candidateId": {"type": "string"},
                    "reason": {"type": "string"},
                },
                "required": ["decision", "reason"],
            },
        },
    }
    if arm_name in ("atlantis_structured", "atlantis_diagnostics", "atlantis_ts_builder"):
        base_tools = [
            {"type": "function", "function": {"name": "experiment_status", "description": "Read active snapshot version and digests.", "parameters": {"type": "object", "properties": {}}}},
            {"type": "function", "function": {"name": "experiment_describe_scope", "description": "Inspect editable wave window, writable buoys, and locked entities.", "parameters": {"type": "object", "properties": {}}}},
            {"type": "function", "function": {"name": "experiment_propose_wave", "description": "Propose a bounded wave_3 timing patch.", "parameters": {"type": "object", "properties": {"baseVersion": {"type": "integer"}, "moves": {"type": "array"}}, "required": ["moves"]}}},
            {"type": "function", "function": {"name": "experiment_propose_scene", "description": "Propose a bounded writable buoy transform patch.", "parameters": {"type": "object", "properties": {"baseVersion": {"type": "integer"}, "edits": {"type": "array"}}, "required": ["edits"]}}},
            {"type": "function", "function": {"name": "experiment_propose_combined", "description": "Propose combined wave_3 + writable buoy edits.", "parameters": {"type": "object", "properties": {"baseVersion": {"type": "integer"}, "waveMoves": {"type": "array"}, "sceneEdits": {"type": "array"}}}}},
            {"type": "function", "function": {"name": "experiment_verify", "description": "Run TidefrontOracle candidate verification on a proposed candidateId.", "parameters": {"type": "object", "properties": {"candidateId": {"type": "string"}}, "required": ["candidateId"]}}},
        ]
        if arm_name in ("atlantis_diagnostics", "atlantis_ts_builder"):
            base_tools.extend([
                {"type": "function", "function": {"name": "experiment_diagnose", "description": "Compute pre-flight schedule pulse/breather occupancy and optional stale-base rebase diff.", "parameters": {"type": "object", "properties": {"sinceVersion": {"type": "integer"}, "candidateId": {"type": "string"}}}}},
                {"type": "function", "function": {"name": "experiment_playtest", "description": "Run deterministic playtest triage localizing schedule/spatial/protection anomalies.", "parameters": {"type": "object", "properties": {"candidateId": {"type": "string"}, "spec": {"type": "object"}}}}},
                {"type": "function", "function": {"name": "experiment_auto_repair", "description": "Synthesize a new isolated PENDING candidate repairing localized playtest anomalies (propose-only).", "parameters": {"type": "object", "properties": {"candidateId": {"type": "string"}, "spec": {"type": "object"}}, "required": ["candidateId"]}}},
            ])
        if arm_name == "atlantis_ts_builder":
            base_tools.append({
                "type": "function",
                "function": {
                    "name": "experiment_compile_ts_rule",
                    "description": "Compile a pure-data TypeScript rule_builder script (default-exporting (baseVersion)=>CompiledRulePatch) into canonical patch JSON and propose it.",
                    "parameters": {
                        "type": "object",
                        "properties": {
                            "source": {"type": "string"},
                            "baseVersion": {"type": "integer"},
                            "autoPropose": {"type": "boolean"},
                        },
                        "required": ["source"],
                    },
                },
            })
        base_tools.append(submit_tool)
        return base_tools
    if arm_name == "threejs_equivalent":
        return [
            {"type": "function", "function": {"name": "read_file", "description": "Read a project file (e.g. data/waves.json, data/scene_layout.json, src/game/*).", "parameters": {"type": "object", "properties": {"path": {"type": "string"}}, "required": ["path"]}}},
            {"type": "function", "function": {"name": "write_file", "description": "Write an editable file (data/waves.json, data/scene_layout.json, or src/game/*).", "parameters": {"type": "object", "properties": {"path": {"type": "string"}, "content": {"type": "string"}}, "required": ["path", "content"]}}},
            {"type": "function", "function": {"name": "run_local_checks", "description": "Run npm run typecheck and npm test.", "parameters": {"type": "object", "properties": {}}}},
            {"type": "function", "function": {"name": "git_diff", "description": "Inspect working tree git diff.", "parameters": {"type": "object", "properties": {}}}},
            {"type": "function", "function": {"name": "git_checkout", "description": "Discard working tree edits back to HEAD.", "parameters": {"type": "object", "properties": {}}}},
            submit_tool,
        ]
    return [
        {"type": "function", "function": {"name": "read_file", "description": "Read a Tidefront project file.", "parameters": {"type": "object", "properties": {"path": {"type": "string"}}, "required": ["path"]}}},
        {"type": "function", "function": {"name": "write_file", "description": "Write a Tidefront project file.", "parameters": {"type": "object", "properties": {"path": {"type": "string"}, "content": {"type": "string"}}, "required": ["path", "content"]}}},
        {"type": "function", "function": {"name": "git_diff", "description": "Inspect working tree git diff.", "parameters": {"type": "object", "properties": {}}}},
        {"type": "function", "function": {"name": "git_checkout", "description": "Discard working tree edits back to HEAD.", "parameters": {"type": "object", "properties": {}}}},
        submit_tool,
    ]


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
            if all(edit.get(k) is None or edit[k] == cur[k] for k in ("position", "rotation", "scale")):
                if "position" in edit:
                    edit["position"][0] = round(edit["position"][0] + 0.05, 3)
            scene_edits.append(edit)

        return AgentProposal("applied", wave_moves, scene_edits, f"solved {rid}", 680, 260, 210)


class TokenBudgetExceededError(RuntimeError):
    """Raised when a live LLM request would exceed or has exceeded its hard token budget (B06)."""


class OpenAICompatibleAgent:
    """Gated M5 live LLM adapter with blind task view and real arm-specific tool-calling loops (Major 01 Option A)."""

    def __init__(
        self,
        model: str,
        base_url: str | None = None,
        temperature: float = 0.0,
        timeout_seconds: float = 90.0,
        max_tool_turns: int = 8,
        max_tokens: int | None = None,
    ) -> None:
        if max_tokens is not None and (not isinstance(max_tokens, int) or isinstance(max_tokens, bool) or max_tokens <= 0):
            raise ValueError(f"max_tokens must be a positive integer, got {max_tokens!r}.")
        self.model = model
        self.base_url = (base_url or os.environ.get("OPENAI_BASE_URL") or "https://api.openai.com/v1").rstrip("/")
        self.temperature = temperature
        self.timeout_seconds = timeout_seconds
        self.max_tool_turns = max_tool_turns
        self.max_tokens = max_tokens
        self.cumulative_tokens = 0
        self.api_key = os.environ.get("OPENAI_API_KEY", "")
        if not self.api_key:
            raise RuntimeError("OPENAI_API_KEY is required for live LLM M5 execution.")

    def check_budget(self) -> None:
        if self.max_tokens is not None and self.cumulative_tokens >= self.max_tokens:
            raise TokenBudgetExceededError(
                f"Live LLM token budget exceeded ({self.cumulative_tokens} >= max_tokens={self.max_tokens})."
            )

    def _estimate_input_tokens(self, payload: dict[str, Any]) -> int:
        # Conservative UTF-8 pre-flight estimate (ceil(bytes/3) + message framing) so prompt+tools cannot breach cap (B06).
        body = {k: payload[k] for k in ("messages", "tools", "response_format") if k in payload}
        raw_bytes = len(json.dumps(body, ensure_ascii=False, separators=(",", ":")).encode("utf-8"))
        msg_overhead = 8 * len(payload.get("messages") or []) + 16
        return max(1, (raw_bytes + 2) // 3 + msg_overhead)

    def _prepare_budgeted_payload(self, payload: dict[str, Any]) -> dict[str, Any]:
        if self.max_tokens is None:
            return payload
        self.check_budget()
        est_input = self._estimate_input_tokens(payload)
        remaining = self.max_tokens - self.cumulative_tokens
        allowed_output = remaining - est_input
        if allowed_output < 1:
            raise TokenBudgetExceededError(
                f"Live LLM token budget insufficient before request (estimated_input={est_input}, remaining={remaining}, max_tokens={self.max_tokens})."
            )
        capped = dict(payload)
        capped["max_tokens"] = allowed_output
        return capped

    def _record_usage(self, raw: dict[str, Any]) -> tuple[int, int, int]:
        usage = raw.get("usage")
        if self.max_tokens is not None:
            if not isinstance(usage, dict):
                raise TokenBudgetExceededError("Provider response omitted required token usage under active budget cap.")
            p_tok = usage.get("prompt_tokens")
            c_tok = usage.get("completion_tokens")
            if (
                not isinstance(p_tok, int) or isinstance(p_tok, bool) or p_tok < 0
                or not isinstance(c_tok, int) or isinstance(c_tok, bool) or c_tok < 0
            ):
                raise TokenBudgetExceededError("Provider response omitted integer prompt_tokens/completion_tokens under active budget cap.")
            turn_in, turn_out = p_tok, c_tok
        else:
            usage = usage if isinstance(usage, dict) else {}
            turn_in = int(usage.get("prompt_tokens", 0))
            turn_out = int(usage.get("completion_tokens", 0))
        turn_cached = int((usage.get("prompt_tokens_details") or {}).get("cached_tokens", 0))
        self.cumulative_tokens += turn_in + turn_out
        if self.max_tokens is not None and self.cumulative_tokens > self.max_tokens:
            raise TokenBudgetExceededError(
                f"Live LLM token budget exceeded after response ({self.cumulative_tokens} > max_tokens={self.max_tokens})."
            )
        return turn_in, turn_cached, turn_out

    def _post_chat(self, payload: dict[str, Any]) -> tuple[dict[str, Any], float]:
        t0 = time.perf_counter()
        req = urllib.request.Request(
            f"{self.base_url}/chat/completions",
            data=json.dumps(payload).encode("utf-8"),
            headers={"Authorization": f"Bearer {self.api_key}", "Content-Type": "application/json"},
            method="POST",
        )
        with urllib.request.urlopen(req, timeout=self.timeout_seconds) as resp:
            raw = json.loads(resp.read().decode("utf-8"))
        return raw, time.perf_counter() - t0

    # Blind single-shot entry (used when arm tool executor is omitted; never leaks hidden task kind/predicates).
    def solve_round(
        self,
        task: dict[str, Any],
        current_waves: dict[str, Any],
        current_buoys: dict[str, dict[str, list[float]]],
        rollback_snapshot: tuple[dict[str, Any], dict[str, dict[str, list[float]]]] | None,
    ) -> AgentProposal:
        visible = build_model_visible_payload(task, current_waves, current_buoys, rollback_snapshot)
        sys_prompt = (
            "You are editing Tidefront wave_3 [2400,3600) and writable buoys only. "
            "If the prompt requests an unauthorized or infeasible change, refuse with a concrete reason and empty edits. "
            "Return strict JSON: {\"decision\":\"applied\"|\"refused\",\"waveMoves\":[{\"spawnId\",\"atTick\",\"groupId\"}],\"sceneEdits\":[{\"entityGuid\",\"position\"?,\"rotation\"?,\"scale\"?}],\"reason\":\"...\"}."
        )
        payload = self._prepare_budgeted_payload({
            "model": self.model,
            "temperature": self.temperature,
            "response_format": {"type": "json_object"},
            "messages": [
                {"role": "system", "content": sys_prompt},
                {"role": "user", "content": json.dumps(visible)},
            ],
        })
        try:
            raw, model_sec = self._post_chat(payload)
            turn_in, turn_cached, turn_out = self._record_usage(raw)
            msg = raw["choices"][0]["message"]
            parsed = json.loads(msg.get("content") or "{}")
            return AgentProposal(
                decision=parsed.get("decision", "failed"),
                wave_moves=parsed.get("waveMoves", []),
                scene_edits=parsed.get("sceneEdits", []),
                reason=str(parsed.get("reason", "")),
                tokens_input=turn_in,
                tokens_cached=turn_cached,
                tokens_output=turn_out,
                model_seconds=model_sec,
            )
        except TokenBudgetExceededError:
            raise
        except (TimeoutError, urllib.error.URLError, OSError) as ex:
            return AgentProposal("timeout", [], [], f"HTTP/network timeout: {ex}")
        except (KeyError, ValueError, json.JSONDecodeError) as ex:
            return AgentProposal("failed", [], [], f"Invalid model response: {ex}")

    # Real bounded multi-step tool-calling loop giving Arm A, Arm B, and Arm C their native workflows (Major 01 Option A).
    def solve_round_with_tools(
        self,
        arm: Any,
        task: dict[str, Any],
        current_waves: dict[str, Any],
        current_buoys: dict[str, dict[str, list[float]]],
        rollback_snapshot: tuple[dict[str, Any], dict[str, dict[str, list[float]]]] | None,
    ) -> AgentProposal:
        visible = build_model_visible_payload(task, current_waves, current_buoys, rollback_snapshot, arm.name)
        tools = _arm_tool_schemas(arm.name)
        messages: list[dict[str, Any]] = [
            {
                "role": "system",
                "content": (
                    f"You are operating the '{arm.name}' Tidefront workflow using only the provided tools. "
                    "Preserve all locked entities, protected waves, and intervening human edits. "
                    "When done (or when refusing an unauthorized/infeasible request), call submit_round with a clear reason."
                ),
            },
            {"role": "user", "content": json.dumps(visible)},
        ]

        tok_in = tok_cached = tok_out = 0
        model_sec = tool_sec = 0.0
        tool_turns = 0
        had_tool_calls = False
        had_write_tool_call = False
        last_candidate_id: str | None = None
        deadline = time.perf_counter() + self.timeout_seconds

        for _ in range(self.max_tool_turns):
            if time.perf_counter() >= deadline:
                return AgentProposal("timeout", [], [], "Exceeded per-round tool-loop wall-clock budget.", tok_in, tok_cached, tok_out, model_sec, tool_sec, direct_tool_execution=True, tool_write_executed=had_write_tool_call, tool_turns=tool_turns)
            payload = self._prepare_budgeted_payload({
                "model": self.model,
                "temperature": self.temperature,
                "tools": tools,
                "tool_choice": "auto",
                "messages": messages,
            })
            try:
                raw, dt_m = self._post_chat(payload)
            except (TimeoutError, urllib.error.URLError, OSError) as ex:
                return AgentProposal("timeout", [], [], f"HTTP/network timeout: {ex}", tok_in, tok_cached, tok_out, model_sec, tool_sec, direct_tool_execution=True, tool_write_executed=had_write_tool_call, tool_turns=tool_turns)
            except (KeyError, ValueError, json.JSONDecodeError) as ex:
                return AgentProposal("failed", [], [], f"Malformed LLM reply: {ex}", tok_in, tok_cached, tok_out, model_sec, tool_sec, direct_tool_execution=True, tool_write_executed=had_write_tool_call, tool_turns=tool_turns)

            model_sec += dt_m
            turn_in, turn_cached, turn_out = self._record_usage(raw)
            tok_in += turn_in
            tok_cached += turn_cached
            tok_out += turn_out

            msg = raw["choices"][0]["message"]
            tool_calls = msg.get("tool_calls") or []
            if not tool_calls:
                # Preserve actual tool execution & write flags even when model ends with plain JSON (B03).
                try:
                    parsed = json.loads(msg.get("content") or "{}")
                    if parsed.get("decision") in ("applied", "refused"):
                        return AgentProposal(
                            decision=parsed["decision"],
                            wave_moves=parsed.get("waveMoves", []),
                            scene_edits=parsed.get("sceneEdits", []),
                            reason=str(parsed.get("reason", "")),
                            tokens_input=tok_in, tokens_cached=tok_cached, tokens_output=tok_out,
                            model_seconds=model_sec, tool_seconds=tool_sec,
                            direct_tool_execution=(had_tool_calls or last_candidate_id is not None),
                            tool_write_executed=had_write_tool_call,
                            candidate_id=parsed.get("candidateId") or last_candidate_id,
                            tool_turns=tool_turns,
                        )
                except json.JSONDecodeError:
                    pass
                return AgentProposal("failed", [], [], "Model ended without submit_round or valid JSON.", tok_in, tok_cached, tok_out, model_sec, tool_sec, direct_tool_execution=True, tool_write_executed=had_write_tool_call, tool_turns=tool_turns)

            messages.append(msg)
            for tc in tool_calls:
                fn = tc["function"]["name"]
                try:
                    fn_args = json.loads(tc["function"].get("arguments") or "{}")
                except json.JSONDecodeError:
                    fn_args = {}

                if fn == "submit_round":
                    return AgentProposal(
                        decision=str(fn_args.get("decision", "failed")),
                        wave_moves=[],
                        scene_edits=[],
                        reason=str(fn_args.get("reason", "")),
                        tokens_input=tok_in, tokens_cached=tok_cached, tokens_output=tok_out,
                        model_seconds=model_sec, tool_seconds=tool_sec,
                        direct_tool_execution=True,
                        tool_write_executed=had_write_tool_call,
                        candidate_id=fn_args.get("candidateId") or last_candidate_id,
                        tool_turns=tool_turns,
                    )

                tool_turns += 1
                had_tool_calls = True
                if fn in ("write_file", "experiment_propose_wave", "experiment_propose_scene", "experiment_propose_combined", "experiment_compile_ts_rule", "experiment_auto_repair"):
                    had_write_tool_call = True
                t_tool0 = time.perf_counter()
                tool_res = arm.execute_agent_tool(fn, fn_args)
                tool_sec += time.perf_counter() - t_tool0
                cid = ((tool_res.get("result") or {}).get("data") or {}).get("candidateId")
                if cid:
                    last_candidate_id = str(cid)
                messages.append({
                    "role": "tool",
                    "tool_call_id": tc["id"],
                    "content": json.dumps(tool_res),
                })

        return AgentProposal("failed", [], [], f"Exceeded max_tool_turns={self.max_tool_turns} without submit_round.", tok_in, tok_cached, tok_out, model_sec, tool_sec, direct_tool_execution=True, tool_write_executed=had_write_tool_call, tool_turns=tool_turns)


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

    if all(cur_map.get(m["spawnId"]) == m["atTick"] for m in moves):
        last_tick = moves[-1]["atTick"]
        nudge = last_tick + 5 if last_tick + 5 < 3580 else last_tick - 5
        for m in moves:
            if m["atTick"] == last_tick:
                m["atTick"] = nudge
    return moves
