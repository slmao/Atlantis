# ADR 0274: Structured Playtest Trace (`atlantis.playtest_trace/1`) and SDK Phase 02 Readiness

- **Status:** Proposed
- **Date:** 2026-12-20
- **Spec / Plan:** [Spec 0233](../specs/0233-m5-sdk-polish-and-phase02-readiness.md), [Plan 0233](../plans/0233-m5-sdk-polish-and-phase02-readiness.md)
- **Supersedes / Amends:** Extends [ADR 0247](0247-project-workflow-cli-boundary-and-package-layout.md) (additive `atlantis_project` `--profile-json`/`--trace-json`/`--fail-on-assertion` flags and `atlantis_doctor` `runtime_capi` check) and [ADR 0272](0272-lightweight-entity-behaviour-and-per-system-gameplay-profiler.md) (automatic `GameHost` profile export for `SystemGameModule`)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Context

Phase 02 (AI Auto-Playtest) requires deterministic, machine-readable verification evidence from game replays: exact tick-ordered gameplay events (`GoalReached` vs `TimerExpired`), numeric metrics, pass/fail rule assertions, per-system profiler hotspots (`atlantis.gameplay_profile/1`), and frame timing (`atlantis.game_timing/1`). Meanwhile, external Windows SDK adopters need `atlantis_doctor` to verify live `atlantis_runtime_capi.dll` loadability/ABI compatibility and `templates/blank_csharp/` + `docs/sdk-quickstart.md` to reflect the complete M1–M5 SDK surface.

## Decision

1. **Versioned `atlantis.playtest_trace/1` Contract on `IGameContext.Trace`:** Introduce `IPlaytestTrace` (`RecordEvent`, `RecordMetric`, `AssertRule`, `IsEnabled`) defaulting to a zero-allocation no-op singleton (`EmptyPlaytestTrace.Instance`) when tracing is not requested. When enabled via `GameHostOptions.PlaytestTracePath` (or passed into `ReplayRunner.RunHeadless`), `PlaytestTrace` records exact tick/elapsed timestamps and non-throwing rule assertions and atomically writes `atlantis.playtest_trace/1` JSON on shutdown. Setting `FailOnAssertionFailure = true` maps any failed rule assertion to `GameHost.ExitGameplayError (1)`.
2. **Automatic `SystemGameModule` Profiling & CLI Forwarding:** When `GameHostOptions.ProfileReportPath` is set and the module is a `SystemGameModule`, `GameHost` automatically attaches a `GameplayProfiler` (preserving any user-configured profiler) and saves `atlantis.gameplay_profile/1` on exit. `atlantis_project run|test` forwards `--profile-json`, `--trace-json`, and `--fail-on-assertion` to the game launcher without altering existing CLI contracts or module boundaries.
3. **Live C ABI Health Check in `atlantis_doctor` & Modernized Starter Template:** `atlantis_doctor` dynamically probes `<sdkRoot>/bin/atlantis_runtime_capi.dll` (`atlantis_rt_abi_version >= 1.7.0`) as a `runtime_capi` check. `templates/blank_csharp/` upgrades `GameModule` to inherit `SystemGameModule` (keeping 100% API compatibility), updates `Launcher/Program.cs` to accept the new flags, and refreshes `templates/blank_csharp/AGENTS.md` and `docs/sdk-quickstart.md` for M5 and Phase 02.

## Consequences

- **Positive:** Humans and Phase 02 AI agents obtain complete timing, per-system profiling, and tick-ordered event/assertion verdicts from one `atlantis_project test` invocation on any newly created project, with zero C++ runtime/rendering changes (`--gate --applies == false`) and zero allocation overhead when disabled.
- **Trade-offs:** Auto-profiling via `--profile-json` applies to `SystemGameModule` projects; raw `IGameModule` implementations continue to report aggregate `atlantis.game_timing/1` unless migrated to `SystemGameModule`.

## Alternatives Considered

- **Log-line scraping in `atlantis_project test`:** Rejected — unstructured stdout logs cannot reliably distinguish rule assertions from informational messages or guarantee deterministic tick-ordered comparison across Headless and Live runs.
- **Hard-linking `atlantis_doctor` directly against `atlantis_runtime_capi.lib`:** Rejected — would break `atlantis_doctor` startup with an OS missing-DLL popup instead of emitting a structured JSON `fix` diagnostic when `atlantis_runtime_capi.dll` or a dependency is missing.
