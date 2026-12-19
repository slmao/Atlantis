# Spec 0233: SDK Polish, Structured Playtest Trace & Phase 02 Readiness (M5-5)

- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0233](../plans/0233-m5-sdk-polish-and-phase02-readiness.md)
- **Approval:** pending
- **Related ADR(s):** [ADR 0243](../adr/0243-three-phase-game-engine-blueprint-and-managed-csharp-host-direction.md), [ADR 0247](../adr/0247-project-workflow-cli-boundary-and-package-layout.md), [ADR 0272](../adr/0272-lightweight-entity-behaviour-and-per-system-gameplay-profiler.md), [ADR 0274](../adr/0274-structured-playtest-trace-and-sdk-phase02-readiness.md) (Proposed)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver **M5-5 (SDK Polish & Phase 02 Readiness)** strictly inside `Atlantis.Engine`, `Atlantis Tools` (`project_cli` / `atlantis_doctor`), `templates/blank_csharp/`, and `docs/sdk-quickstart.md` (**zero changes to `src/runtime/`, `src/world/`, `src/rhi/`, `src/renderer/`, `src/vulkan_backend/`, `src/remote/`, `src/editor_app/`, `shaders/`, or NuGet/lock files**):

1. **Structured Phase 02 Playtest Trace & Auto-Export (`R1`, `Atlantis.Engine`):** Add `IPlaytestTrace` (`PlaytestTrace` on `IGameContext.Trace`, `0 B/tick` when disabled) emitting deterministic `atlantis.playtest_trace/1` JSON (tick-indexed gameplay events, numeric metrics, and non-throwing pass/fail rule assertions), plus automatic `GameHostOptions.ProfileReportPath` (`atlantis.gameplay_profile/1`), `GameHostOptions.PlaytestTracePath`, and `GameHostOptions.FailOnAssertionFailure` wiring across `GameHost` and `ReplayRunner`.
2. **CLI Forwarding, `atlantis_doctor` C ABI Probe & Modernized `blank_csharp` Template (`R2`, `Atlantis Tools` & `templates/`):**
   - Extend `atlantis_project run|test` with additive `--profile-json <path>`, `--trace-json <path>`, and `--fail-on-assertion` forwarding (reported in `test --json`).
   - Add a live `runtime_capi` check to `atlantis_doctor` dynamically probing `atlantis_runtime_capi.dll` via `atlantis_rt_abi_version` (`>= 1.7.0`).
   - Upgrade `templates/blank_csharp/` so `GameModule` inherits `SystemGameModule` (preserving 100% of its public API while enabling `--profile-json` and `context.Trace` out of the box), `Launcher/Program.cs` parses the new flags, and `templates/blank_csharp/AGENTS.md` serves as a complete M1–M5 Phase 02 agent operating guide.
3. **Complete M5 Public SDK Guide & End-to-End Relocated-SDK Proof (`R3`):** Refresh `docs/sdk-quickstart.md` with M5 workflows (`Query<T1..T4>`, `SystemGameModule`, `EventBus`, `EntityBehaviour`, `GameplayProfiler`, `AnimationGraph`, `IAssetLoader`, `IPlaytestTrace`), add unit/CTest coverage (`project_cli_tests`, `project_model_tests`, `playtest-trace-polish`, `live-playtest-trace-polish`), and verify a freshly `create`d project on the staged Release Windows SDK emitting all three JSON artifacts (`game_timing/1`, `gameplay_profile/1`, `playtest_trace/1`).

## Problem & Goals

- With M5-1..M5-4 landed, the engine has `Query<T1..T4>`, `SystemScheduler`, `EventBus`, `EntityBehaviour`, `GameplayProfiler`, `AnimationGraph`, and `IAssetLoader`, yet `templates/blank_csharp/`, `atlantis_project`, `atlantis_doctor`, and `docs/sdk-quickstart.md` still reflect M1–M4 defaults.
- Phase 02 (AI Auto-Playtest, [project-blueprint.md](../project-blueprint.md)) requires agents to execute deterministic replays and inspect **machine-readable event ordering and rule assertions** alongside frame timing and per-system profiling without scraping unstructured logs.
- **Goals:** Unify M5 developer ergonomics, expose one-command automated timing/profile/trace evidence for humans and Phase 02 agents, validate native `atlantis_runtime_capi.dll` loadability in `atlantis_doctor`, and keep zero C++ runtime/rendering surface touched.

## Non-Goals

- No AI agent runner loop, LLM orchestration, or MCP tool changes (Phase 02 agents consume the CLI & JSON artifacts defined here).
- No C++ engine/runtime/RHI/renderer/shader/C ABI changes and no new NuGet packages.
- No Android C# host work (reserved for M5-6).

## Requirements

- **R1 — `IPlaytestTrace` (`atlantis.playtest_trace/1`) & Host Auto-Export:**
  - Define `PlaytestTraceRecordKind { Event, Assertion, Metric }`, `PlaytestTraceEntry(ulong Tick, double ElapsedSeconds, PlaytestTraceRecordKind Kind, string Name, bool Passed, string Detail, double Value)`, `IPlaytestTrace` (`IsEnabled`, `RecordEvent`, `RecordMetric`, `AssertRule`, `FailedAssertionCount`), `EmptyPlaytestTrace.Instance`, `PlaytestTrace`, and `PlaytestTraceReport` (`SchemaId = "atlantis.playtest_trace/1"`, deterministic `ToJson()`, atomic `Save(string path)`, `FromJson(string)` / `Load(string)`).
  - Expose `IPlaytestTrace Trace => EmptyPlaytestTrace.Instance;` on `IGameContext`. When disabled (no `PlaytestTracePath` / no explicit `PlaytestTrace` passed), `IGameContext.Trace` is `EmptyPlaytestTrace.Instance` (`IsEnabled == false`, `0 B` allocation).
  - Add `GameHostOptions.ProfileReportPath`, `GameHostOptions.PlaytestTracePath`, and `GameHostOptions.FailOnAssertionFailure` (default `false`). When `ProfileReportPath` is set and `module is SystemGameModule sysMod`, `GameHost` auto-attaches a `GameplayProfiler` (reusing `sysMod.Profiler` if already set) and atomically saves `atlantis.gameplay_profile/1` in `finally`. When `PlaytestTracePath` is set, `GameHost` creates an active `PlaytestTrace`, updates its tick/elapsed clock on each fixed step, saves `atlantis.playtest_trace/1` in `finally`, and sets exit code `ExitGameplayError (1)` if `FailOnAssertionFailure && trace.FailedAssertionCount > 0`.
  - Add optional `PlaytestTrace? trace = null` to `ReplayRunner.RunHeadless` (both overloads), keeping Headless and Live Vulkan `atlantis.playtest_trace/1` entries bit-identical for deterministic replays.
- **R2 — `atlantis_project`, `atlantis_doctor`, and `templates/blank_csharp/` Polish:**
  - `atlantis_project run|test`: accept optional `--profile-json <path>`, `--trace-json <path>`, and `--fail-on-assertion`, forwarding them to the launcher process; `test --json` includes `"profileJson"` and `"traceJson"` fields when provided.
  - `atlantis_doctor`: add `runtime_capi` check dynamically loading `<sdkRoot>/bin/atlantis_runtime_capi.dll`, calling `atlantis_rt_abi_version`, asserting `major == 1 && minor >= 7`, and reporting live version (e.g., `atlantis_runtime_capi 1.7.0`).
  - `templates/blank_csharp/`:
    - Refactor `GameModule` to extend `SystemGameModule` while preserving 100% of its existing public surface (`CubeEntity`, `MoveSpeed`, `IdleYawSpeed`, `UpdateCount`, `Describe()`, `CreateDefaultInputActions()`, `OnStart`/`OnFixedTick`/`OnUpdate`/`OnShutdown`) and recording startup/exit trace markers via `context.Trace`.
    - Update `Launcher/Program.cs` to accept `--profile-json`, `--trace-json`, and `--fail-on-assertion`.
    - Refresh `templates/blank_csharp/AGENTS.md` with M1–M5 SDK guidance and exact PowerShell verification commands.
- **R3 — Public Quickstart & End-to-End Verification:**
  - Expand `docs/sdk-quickstart.md` covering M5 gameplay/profiling/animation/async-asset APIs and Phase 02 `--profile-json` / `--trace-json` / `--fail-on-assertion` workflows.
  - Add unit/integration tests in `tests/tools/project_cli/project_cli_tests.cpp`, `tests/tools/project_model/project_model_tests.cpp`, and C# CTests `csharp: engine playtest-trace-polish` (headless) and `csharp: engine live-playtest-trace-polish` (live Vulkan parity + auto-exported profile & trace JSON, `VVL_HITS=0`).
  - Run a clean end-to-end smoke check on the staged Release Windows SDK: `atlantis_doctor --json` (`runtime_capi` passed) → `atlantis_project create` → `atlantis_project test --frames 15 --timing-json ... --profile-json ... --trace-json ... --json` verifying all 3 JSON schemas (`atlantis.game_timing/1`, `atlantis.gameplay_profile/1`, `atlantis.playtest_trace/1`).

## Design

```mermaid
flowchart LR
    CLI["atlantis_project run|test (--timing-json / --profile-json / --trace-json / --fail-on-assertion)"]
    CLI --> LAUNCH["Game Launcher (GameHost.Run)"]
    LAUNCH --> TIMING["atlantis.game_timing/1"]
    LAUNCH --> PROF["GameplayProfiler -> atlantis.gameplay_profile/1"]
    LAUNCH --> TRACE["IPlaytestTrace -> atlantis.playtest_trace/1 (events + metrics + rule assertions)"]
    DOC["atlantis_doctor --json"] --> CAPI["LoadLibrary(atlantis_runtime_capi.dll) -> ABI 1.7.0"]
```

## Architectural Impact

**Yes** — recorded in [ADR 0274](../adr/0274-structured-playtest-trace-and-sdk-phase02-readiness.md) (defining the versioned `atlantis.playtest_trace/1` schema on `IGameContext.Trace`, automatic `GameHost` profile/trace export and assertion-failure exit semantics, `atlantis_project` forwarding flags, and `atlantis_doctor`'s dynamic `atlantis_runtime_capi` ABI probe).

## Alternatives Considered

- **Parse `Console.Out` / `LogInfo` lines for Phase 02 playtest assertions:** Rejected — brittle text scraping breaks on formatting edits and lacks structured tick/elapsed timestamps or machine-checkable pass/fail verdicts.
- **Add a separate second template (`ecs_csharp`) instead of upgrading `blank_csharp`:** Rejected — increases template maintenance surface; upgrading `blank_csharp` to `SystemGameModule` while preserving 100% of its existing API gives every new project per-system profiling and tracing immediately with zero breaking changes.

## Verification Plan

1. **C++ Tools Tests:** `atlantis_project_cli_tests` and `atlantis_project_model_tests` pass 100%.
2. **C# Full Suite (`ctest -L csharp`):** All 58 C# suites pass 100% (`VVL_HITS=0`, `csharp: rules` PASS), including `playtest-trace-polish` and `live-playtest-trace-polish`.
3. **Relocated Release SDK Smoke & Gate:** Release `atlantis_windows_sdk_dist` stages cleanly; `atlantis_doctor --json` + `atlantis_project create` + `atlantis_project test --timing-json --profile-json --trace-json --json` verify all 3 schemas cleanly; `atlantis_runtime --gate --applies` confirms `applies: false`.
