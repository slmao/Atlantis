# Plan 0223: Fast Incremental Iteration, Structured Script/Runtime Diagnostics & Timing Report (M4-5)

- **Spec:** [Spec 0223](../specs/0223-m4-fast-iteration-and-script-diagnostics.md)
- **Status:** Draft
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** pending

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement Spec 0223 R1–R4 (M4-5) strictly inside `src/tools/project_cli/` and `src/editor_app/`: incremental dev cook/component stamp caching, fast `--no-restore` C# incremental builds with fallback, structured `atlantis.iteration_report/1` timing & compiler/runtime diagnostics in `atlantis_project`, and actionable script/Playtest diagnostics in `Atlantis.Editor`.

## Milestones

1. **M1 — Incremental Dev Caching & Fast `--no-restore` Build (`R1`):**
   - Extend `src/tools/project_cli/include/atlantis/tools/project_cli/project_cli.h` and `src/tools/project_cli/src/project_cli.cpp` with `--force-cook`, `.atlantis_cook_stamp` incremental cook skip (preserving fresh cook on `publish`/`import-gltf`), `--no-restore` detection + `NETSDK1004` automatic fallback in `buildManagedProject`, and `.atlantis_components_stamp` skip when catalog, `GameLogic.dll`, tool DLL, and sidecars are unchanged.
2. **M2 — Structured Diagnostics & `atlantis.iteration_report/1` (`R2`):**
   - Add `ScriptDiagnostic`, `IterationTimingReport`, `parseScriptDiagnostics(...)`, `build --json`, and `--iteration-timing-json <path>` in `project_cli.{h,cpp}`; surface first compiler/runtime diagnostic inside `test` stage details and emit additive `diagnostics[]` + `timing` in `test --json`.
3. **M3 — Editor Script Diagnostics & Iteration Timing UI (`R3`):**
   - Extend `src/editor_app/Atlantis.Editor.Model/ProjectPlaytestModel.cs` with structured `ScriptDiagnostic` and `ProjectIterationReport` parsing.
   - Update `src/editor_app/Atlantis.Editor/{ProjectWorkflowRunner.cs,ProjectIssuesPanel.cs,MainWindow.ProjectWorkflow.cs}` to consume `atlantis_project build --json`, display structured compiler/Playtest diagnostics + iteration timing summary in `ProjectIssuesPanel` with Copy `file:line` and safe Open File actions, and auto-open on script errors (keeping all `MainWindow*.cs` `<= 1,500` lines).
4. **M4 — Tests, Relocated-SDK Fault-Injection / P50-P95 Benchmark & Doc Sync (`R4`):**
   - Add C++ unit tests in `tests/tools/project_cli/project_cli_tests.cpp` and managed tests in `src/editor_app/tests/Atlantis.Editor.Tests/ProjectWorkflowTests.cs`.
   - Build Release SDK (`atlantis_windows_sdk_dist`), run `ctest -R project_cli` + `ctest -L editor_app`, run relocated-SDK `RuinsAdventure` fault-injection (`CS1002` + runtime exception) and 5+5 warm P50/P95 iteration timing benchmark (`VVL_HITS=0`), confirm `atlantis_runtime --gate --applies` is `applies:false`, and sync `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, and `docs/project-blueprint.md`.

## Files Touched (expected)

- `src/tools/project_cli/include/atlantis/tools/project_cli/project_cli.h` (modified)
- `src/tools/project_cli/src/project_cli.cpp` (modified)
- `tests/tools/project_cli/project_cli_tests.cpp` (modified)
- `src/editor_app/Atlantis.Editor.Model/ProjectPlaytestModel.cs` (modified)
- `src/editor_app/Atlantis.Editor/{ProjectWorkflowRunner.cs,ProjectIssuesPanel.cs,MainWindow.ProjectWorkflow.cs}` (modified)
- `src/editor_app/tests/Atlantis.Editor.Tests/ProjectWorkflowTests.cs` (modified)
- `docs/architecture/module_boundaries.md`, `docs/specs/README.md`, `docs/project-blueprint.md` (post-implementation sync)

Zero changes to engine/runtime/rendering C++ source (`src/core/`, `src/platform/`, `src/rhi/`, `src/vulkan_backend/`, `src/render_graph/`, `src/renderer/`, `src/asset_system/`, `src/world/`, `src/connection/`, `src/remote/`, `src/authoring/`, `src/runtime/`, `src/editor/`), `src/csharp/`, `shaders/`, `templates/`, `examples/`, `.github/`, `tests/performance/baselines/`, or any NuGet/lock file. Zero new dependencies.

## Verification Checklist

- [ ] `ctest -R project_cli` passes 100% (incremental cook/component cache hit & invalidation, `--no-restore`, MSBuild/runtime diagnostic extraction, `atlantis.iteration_report/1`).
- [ ] `ctest -L editor_app` passes 100% (structured `ScriptDiagnostic` & `ProjectIterationReport` parsing, `package policy`, `EditorArchitectureGuardChecks`).
- [ ] Relocated Release SDK `RuinsAdventure` copy passes fault-injection (`CS1002` + runtime exception `file:line` localization & fix recovery) and 5 warm `.cs`-edit + 5 warm sidecar-edit iteration timings are recorded with machine specs & P50/P95/max (`VVL_HITS=0`).
- [ ] `atlantis_runtime --gate --applies` confirms `applies:false` (zero native C++ runtime/rendering files touched).

## Rollback & Definition of Done

Revert the implementation PR commit; all changes are additive CLI caching/diagnostics + Editor UI presentation with zero runtime/ABI/engine modifications. See [definition-of-done.md](../process/definition-of-done.md).
