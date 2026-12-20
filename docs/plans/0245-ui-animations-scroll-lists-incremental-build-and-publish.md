# Plan 0245: UI Animations, Virtualized Scroll Lists, Incremental Project Pipeline & Standalone Publish (UI-M6)

- **Spec:** [Spec 0245](../specs/0245-ui-animations-scroll-lists-incremental-build-and-publish.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-20 (approved Spec 0244 + Plan 0244 + ADR 0285 and Spec 0245 + Plan 0245 + ADR 0286 jointly for continuous M5+M6 implementation; renumbered `+1` after PR #652)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement [Spec 0245](../specs/0245-ui-animations-scroll-lists-incremental-build-and-publish.md) across five ordered milestones: visual-channel animations, `O(visible)` virtualized scroll lists, offline `Atlantis.Ui.Cli` check/build-package + SDK `ui_tool/` staging, `atlantis_project` incremental UI build & publish integration, and full `T09`/`T10` standalone zero-SDK verification.

## Milestones

1. **M1 — Visual-Channel Animations (`R1`):** Add `src/csharp/Atlantis.Ui.Core/Animations/` (`UiAnimationDefinition.cs`, `UiAnimationPlayer.cs`), optional `UiDocument.Animations` codec support, and `UiInstance` (`PlayAnimation`, `StopAnimation`, `AdvanceAnimations`, `ReducedMotion`) + `UiBatchBuilder` visual-channel offsets/opacity/scale/color.
2. **M2 — Virtualized Scroll Lists & `T09` Stability (`R2`):** Add `ScrollView` scroll state, wheel/drag/focus auto-scroll, and `UiVirtualList` (`O(visible)` window culling + `ItemKey` recycling) in `Atlantis.Ui.Core/Layout/` & `Runtime/`, plus `AnimationsAndVirtualListTests.cs` (`0 B/frame`, 1,000 rows, 200-cycle reload).
3. **M3 — `Atlantis.Ui.Cli` `check-project` / `build-package` & SDK `ui_tool/` Staging (`R3`):** Extend `Atlantis.Ui.Cli` with offline project validation and atomic `atlantis.ui_package/1` manifest/package builder; stage under `sdk/dotnet/ui_tool/` in `cmake/stage_windows_sdk.cmake` & `cmake/AtlantisDistribution.cmake`; add optional `SdkToolsPaths::uiTool` in `src/tools/project_model/`.
4. **M4 — `atlantis_project` Incremental UI Pipeline (`R4`):** Wire `check`, `build` (`.atlantis_ui_stamp`, UI-only cache skipping `GameLogic` compile, last-good retention, `uiMs`/`uiCached` report fields), `run`/`test`, and `publish` (fresh validated package, zero authoring DLLs, no-UI skip) in `src/tools/project_cli/`.
5. **M5 — `T09`/`T10` Verification & Docs (`R1`–`R4`):** Add `atlantis_project_model_tests` + `atlantis_project_cli_tests` UI pipeline cases, run staged Windows SDK `publish` + zero-SDK execution of `RuinsAdventure` & `TimedRacing` (`T10`), run full regression (`ctest -L csharp`, `editor_app`, `mcp`, `VVL_HITS=0`), and sync `docs/specs/README.md` + `docs/architecture/module_boundaries.md`.

## Files Touched (expected)

- `src/csharp/Atlantis.Ui.Core/`: `Animations/` (new: `UiAnimationDefinition.cs`, `UiAnimationPlayer.cs`), `UiDocument.cs`, `UiDocumentCodec.cs`, `Layout/UiLayoutEngine.cs`, `Layout/UiVirtualList.cs` (new), `Runtime/UiBatchBuilder.cs`, `Runtime/UiInputRouter.cs`, `Runtime/UiInstance.cs`
- `src/csharp/Atlantis.Ui.Cli/`: `Program.cs`, `UiProjectPackager.cs` (new)
- `cmake/`: `AtlantisDistribution.cmake`, `stage_windows_sdk.cmake`
- `src/tools/project_model/`: `include/atlantis/tools/project_model/sdk_manifest.h`, `src/sdk_manifest.cpp`
- `src/tools/project_cli/`: `include/atlantis/tools/project_cli/project_cli.h`, `src/project_cli.cpp`
- `tests/csharp/Atlantis.Ui.Tests/`: `AnimationsAndVirtualListTests.cs` (new), `Program.cs`, `tests/csharp/CMakeLists.txt`
- `tests/tools/project_model/` & `tests/tools/project_cli/project_cli_tests.cpp`
- `docs/specs/README.md`, `docs/architecture/module_boundaries.md`

Zero changes to C++ Renderer/Vulkan/RHI/Shader/Runtime C ABI modules, `shaders/`, `NuGet.config`, `allowed_packages.txt`, or `tests/performance/`.

## Sequencing

M1 → M2 → M3 → M4 → M5 (independent of M5 MCP, shipped sequentially after M5 on one reviewed PR or separate commit sequence).

## Verification Checklist

- [x] `csharp: ui-animations-virtual-list`: easing, `ReducedMotion`, interrupt restore, `0 B/frame`; 1,000-row virtual list `O(visible)` batches, wheel/focus scroll, `ItemKey` stability, `0 B/frame`; 200-cycle reload stability (`T09`).
- [x] `atlantis_project_model_tests` & `atlantis_project_cli_tests`: `sdk_manifest.json` optional `uiTool`, UI-only incremental build skips `GameLogic`, broken binding refuses `check`/`publish` & retains last good package, no-UI project emits zero UI artifacts (`T09`).
- [x] Zero-SDK standalone delivery (`T10`): staged `atlantis_windows_sdk_dist` publishes `RuinsAdventure` & `TimedRacing`, zero `Atlantis.Ui.Authoring*`/`Atlantis.Ui.Cli*` binaries in output, both standalone `.exe` launchers run cleanly with `ATLANTIS_SDK_ROOT` unset.
- [x] Full `ctest -L csharp` (`72/72`), `editor_app` (`3/3` + `--ui-smoke`), `mcp` (`4/4`), `csharp: rules`, `VVL_HITS=0`; performance gate N/A.

## Rollback & Definition of Done

Revert the PR commit (strictly additive animations, virtual list, optional `uiTool`, and no-UI-safe project steps). See [definition-of-done.md](../process/definition-of-done.md).
