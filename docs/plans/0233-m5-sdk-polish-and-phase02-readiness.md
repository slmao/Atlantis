# Plan 0233: SDK Polish, Structured Playtest Trace & Phase 02 Readiness (M5-5)

- **Spec:** [Spec 0233](../specs/0233-m5-sdk-polish-and-phase02-readiness.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement **Spec 0233 (M5-5)** in three ordered milestones without touching any C++ runtime, renderer, RHI, World, Editor, or shader code: add `IPlaytestTrace` (`atlantis.playtest_trace/1`) & `GameHost` auto-export (`R1`), extend `atlantis_project` / `atlantis_doctor` / `templates/blank_csharp/` (`R2`), and refresh `docs/sdk-quickstart.md` with full C++, C#, and staged Release SDK verification (`R3`).

## Milestones

1. **M1 — `IPlaytestTrace` (`atlantis.playtest_trace/1`) & `GameHost`/`ReplayRunner` Auto-Export (`R1`):**
   - Implement `PlaytestTraceRecordKind`, `PlaytestTraceEntry`, `IPlaytestTrace`, `EmptyPlaytestTrace`, `PlaytestTrace`, and `PlaytestTraceReport` (`ToJson`, atomic `Save`, `FromJson`, `Load`) in `src/csharp/Atlantis.Engine/PlaytestTrace.cs`.
   - Wire `IGameContext.Trace`, `GameHostOptions` (`ProfileReportPath`, `PlaytestTracePath`, `FailOnAssertionFailure`), automatic `GameplayProfiler` & `PlaytestTrace` save in `GameHost.cs`, and optional `PlaytestTrace?` in `InputReplay.cs` (`0 B` when disabled).
2. **M2 — `atlantis_project` Forwarding, `atlantis_doctor` C ABI Check & `templates/blank_csharp/` (`R2`):**
   - Add `--profile-json`, `--trace-json`, and `--fail-on-assertion` parsing & forwarding (plus `test --json` output fields) in `src/tools/project_cli/include/atlantis/tools/project_cli/project_cli.h` and `src/tools/project_cli/src/project_cli.cpp`.
   - Add dynamic `runtime_capi` DLL & `atlantis_rt_abi_version` (`>= 1.7.0`) health check in `src/tools/project_model/doctor_main.cpp`.
   - Upgrade `templates/blank_csharp/src/GameLogic/GameModule.cs` (inheriting `SystemGameModule`, preserving full existing API), `templates/blank_csharp/src/Launcher/Program.cs` (parsing new flags), and `templates/blank_csharp/AGENTS.md` (Phase 02 agent guide).
3. **M3 — Quickstart Docs, Automated Tests, Staged SDK Walkthrough & Doc Sync (`R3`):**
   - Update `docs/sdk-quickstart.md` with M5 & Phase 02 playtesting workflows.
   - Add tests in `tests/tools/project_cli/project_cli_tests.cpp`, `tests/tools/project_model/project_model_tests.cpp`, and C# suites `playtest-trace-polish` + `live-playtest-trace-polish` in `tests/csharp/Atlantis.Engine.Tests/Program.cs` & `tests/csharp/CMakeLists.txt`.
   - Run C++ tools tests, full Debug `ctest -L csharp` (58/58, `VVL_HITS=0`, `csharp: rules`), Release `atlantis_windows_sdk_dist` + fresh `create` → `test --timing-json --profile-json --trace-json` smoke run, confirm `--gate --applies` == `false`, and sync `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, and `docs/project-blueprint.md`.

## Files Touched (expected)

- `src/csharp/Atlantis.Engine/PlaytestTrace.cs` (new)
- `src/csharp/Atlantis.Engine/Interfaces.cs`, `src/csharp/Atlantis.Engine/GameTypes.cs`, `src/csharp/Atlantis.Engine/GameHost.cs`, `src/csharp/Atlantis.Engine/InputReplay.cs`
- `src/tools/project_model/doctor_main.cpp`
- `src/tools/project_cli/include/atlantis/tools/project_cli/project_cli.h`, `src/tools/project_cli/src/project_cli.cpp`
- `templates/blank_csharp/AGENTS.md`, `templates/blank_csharp/src/GameLogic/GameModule.cs`, `templates/blank_csharp/src/Launcher/Program.cs`
- `docs/sdk-quickstart.md`
- `tests/tools/project_cli/project_cli_tests.cpp`, `tests/tools/project_model/project_model_tests.cpp`
- `tests/csharp/Atlantis.Engine.Tests/Program.cs`, `tests/csharp/CMakeLists.txt`
- `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md` (post-implementation sync)

Zero changes to `src/runtime/`, `src/world/`, `src/rhi/`, `src/render_graph/`, `src/renderer/`, `src/vulkan_backend/`, `src/remote/`, `src/editor_app/`, `shaders/`, `tests/performance/baselines/`, or NuGet/lock files.

## Verification Checklist

- [ ] Debug `atlantis_project_cli_tests` and `atlantis_project_model_tests` pass 100%.
- [ ] Debug `ctest -L csharp` passes 100% (58/58, including `csharp: rules`, `playtest-trace-polish`, `live-playtest-trace-polish`, `VVL_HITS=0`).
- [ ] Release `atlantis_windows_sdk_dist` builds/stages cleanly; staged `atlantis_doctor --json` passes `runtime_capi` (`1.7.0`), and freshly `create`d project emits valid `game_timing/1`, `gameplay_profile/1`, and `playtest_trace/1` JSON via `atlantis_project test --json`.
- [ ] `atlantis_runtime --gate --applies` confirms `applies: false`; `FORBIDDEN_TOUCHED=0`; `BROKEN_LINKS=0`.

## Rollback & Definition of Done

Revert the implementation PR commit; all additions are strictly additive across `Atlantis.Engine`, `Atlantis Tools`, and `templates/blank_csharp/`. See [definition-of-done.md](../process/definition-of-done.md).
