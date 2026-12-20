# Spec 0245: UI Animations, Virtualized Scroll Lists, Incremental Project Pipeline & Standalone Publish (UI-M6)

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0245](../plans/0245-ui-animations-scroll-lists-incremental-build-and-publish.md)
- **Approval:** slmao, 2026-12-20 (joint M5+M6 human sign-off authorizing implementation; renumbered `0244→0245` / `ADR 0285→0286` after PR #652 claimed `0243`/`0284`)
- **Related ADR(s):** [ADR 0259](../adr/0259-scene-component-sidecar-and-prepare-commit-binding.md), [ADR 0264](../adr/0264-incremental-project-cache-and-structured-iteration-diagnostics.md), [ADR 0278](../adr/0278-ui-managed-assembly-boundary-and-single-writer-session.md), [ADR 0279](../adr/0279-ui-afont-baking-rendergraph-batching-and-capi-v1-9.md), [ADR 0283](../adr/0283-ui-component-overrides-state-controllers-and-zero-load-data-catalog.md), [ADR 0286](../adr/0286-ui-visual-animations-virtual-scroll-and-sdk-ui-tool-pipeline.md) (Accepted)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver **UI-M6** (production readiness): visual-channel UI animations with `ReducedMotion`, `O(visible)` virtualized scroll lists, resource/reload stability (`T09`), SDK-staged `Atlantis.Ui.Cli` (`sdk/dotnet/ui_tool/`) integrated into `atlantis_project check|build|run|test|publish` with UI-only incremental caching, and zero-SDK standalone game publishing verified on `RuinsAdventure` and `TimedRacing` (`T10`).

## Problem & Goals

- After UI-M1..M5, screens have layout, components, bindings, desktop editing, and AI MCP co-editing, but production games still need smooth visual animations, large scrollable lists without `O(N)` batch explosion, incremental UI-only rebuilds that skip `GameLogic` compilation, and verified zero-SDK standalone delivery without shipping authoring assemblies.
- **Goals:** Ship `0 B/frame` visual-channel animations & virtualized scrolling in `Atlantis.Ui.Core`; wire `atlantis_project check|build|publish` to validate, incrementally package (`atlantis.ui_package/1`), and exclude `Atlantis.Ui.Authoring`/`Atlantis.Ui.Cli` from published games; keep no-UI / legacy-HUD projects free of UI overhead (`T09`); and pass `T10` standalone execution for both official samples with `ATLANTIS_SDK_ROOT` unset.

## Non-Goals

- No timeline keyframe curve editor UI, skeletal/Lottie vector animation, or GPU-driven UI rendering.
- No online UGC marketplace, map packages, player permissions, or untrusted-script sandboxing.
- No C++ Renderer, Vulkan Backend, Shader System, or C ABI v1.9 changes (performance gate N/A).

## Requirements

- **R1 — Visual-Channel UI Animations (`Atlantis.Ui.Core/Animations/`):**
  - Additive optional `animations` dictionary on `UiDocument` (omitted when empty so existing `.ui.json` stays byte-identical): `UiAnimationDefinition` (`durationSeconds`, `loop`, `tracks` targeting `nodeId` + visual property `opacity|offsetX|offsetY|scale|color`, `from`, `to`, `easing: linear|easeOutCubic|easeInOutCubic`).
  - `UiInstance.PlayAnimation(name)`, `StopAnimation(name)`, `AdvanceAnimations(dtSeconds)`, and `ReducedMotion` property: runs strictly on the transient visual channel (`OnUpdate` cadence), never mutates `.ui.json` or layout constraints, skips directly to terminal values when `ReducedMotion = true`, never triggers duplicate gameplay actions on skip/interrupt, restores computed base visual values on stop, and allocates `0 B/frame` in steady state.

- **R2 — Virtualized Scroll Lists & `T09` Stability (`Atlantis.Ui.Core/Layout/`, `Runtime/`):**
  - `ScrollView` runtime scrolling (`scrollOffsetY`, `contentHeight`, pointer wheel/drag scroll, keyboard focus auto-scroll) + `UiVirtualList` (`itemHeight`, `itemCount`, visible window `[firstIndex..lastIndex]` culling, stable `ItemKey` recycling): a 1,000-row list lays out, clips, hit-tests, and emits draw batches strictly proportional to visible rows (`O(visible)`), allocating `0 B/frame` during steady-state scrolling.
  - `T09` compatibility & stability: empty UI skips Vulkan pass with zero cost, legacy `IHudView`/`MenuScreen` remain intact, and 200-cycle UI create/update/reload/dispose retains zero residual callbacks/subscriptions or unbounded heap growth.

- **R3 — Offline `Atlantis.Ui.Cli` Package Builder & SDK Staging (`ADR 0286`):**
  - Add offline `check-project --ui-dir <dir> [--json]` (validates `ui_catalog.json`, all `.ui.json`, `.ui_component.json`, `.ui_theme.json`, cycles/digests/slots, required ports, and font/image file refs; read-only) and `build-package --ui-dir <dir> --out <outDir> [--json]` (validates and writes deterministic `ui_package_manifest.json` `atlantis.ui_package/1` recording tool/schema/component/asset SHA-256 hashes + runtime-only `assets/ui/` payload; zero authoring history/locks/AI prompts; atomic swap preserving previous valid package on failure).
  - Stage `Atlantis.Ui.Cli` (and its required `Atlantis.Ui.Authoring.dll`/`Atlantis.Ui.Core.dll` dependencies) under isolated `sdk/dotnet/ui_tool/` in `stage_windows_sdk.cmake` and expose optional `"uiTool": "sdk/dotnet/ui_tool/Atlantis.Ui.Cli.dll"` in `sdk_manifest.json` (`SdkToolsPaths::uiTool`, backward-compatible). `sdk/dotnet/` stays runtime-only (`Atlantis.Ui.Core.dll`).

- **R4 — `atlantis_project` UI Integration & Zero-SDK Standalone Delivery (`T10`):**
  - **No-UI projects (`T09`):** when `<project>/assets/ui/` does not exist, `check`/`build`/`run`/`test`/`publish` skip all UI steps and emit zero UI artifacts or dependencies.
  - **`check`:** runs `uiTool check-project --json`, surfacing structured `kind: "ui"` diagnostics without modifying sources; fails on broken bindings, missing refs, or component errors.
  - **`build` / `run` / `test`:** computes deterministic `.atlantis_ui_stamp` over `assets/ui/**` + `sdk.engineVersion` + `uiTool`; builds runtime UI package into `<stage>/assets/ui` + `ui_package_manifest.json` (preserving last valid package on failure); records additive `uiMs` / `uiCached` in `atlantis.iteration_report/1`. Changing only `.ui.json`/theme assets refreshes the UI package while keeping `buildCached = true` (skipping redundant `dotnet build` of `GameLogic`).
  - **`publish`:** runs fresh validated `uiTool build-package` into `<publish_out>/assets/ui`, refuses to emit a new package if required UI bindings/assets fail validation, and guarantees **zero** `Atlantis.Ui.Authoring*` or `Atlantis.Ui.Cli*` files in the published directory.
  - **`T10` Verification:** Publish `RuinsAdventure` and `TimedRacing` from the staged Windows SDK into isolated directories, clear `ATLANTIS_SDK_ROOT`, assert no authoring binaries exist, and run both published standalone launchers verifying menus and HUDs function cleanly.

## Architectural Impact

**Yes** — [ADR 0286](../adr/0286-ui-visual-animations-virtual-scroll-and-sdk-ui-tool-pipeline.md) (Accepted): visual-channel animation & virtual scroll contracts in `Atlantis.Ui.Core`, isolated `sdk/dotnet/ui_tool/` staging (`sdk_manifest.json` optional `tools.uiTool`), and `atlantis_project` incremental UI caching + zero-authoring standalone publish.

## Alternatives Considered

- **Stage `Atlantis.Ui.Authoring.dll` directly in `sdk/dotnet/`:** Rejected — risks accidental `GameLogic` reference; isolating under `sdk/dotnet/ui_tool/` enforces [ADR 0278](../adr/0278-ui-managed-assembly-boundary-and-single-writer-session.md) by directory layout.
- **Reimplement JSON UI schema/component validation in C++ inside `atlantis_project`:** Rejected — duplicates `Atlantis.Ui.Core` validation and risks schema drift; delegating to staged `uiTool` matches the proven `Atlantis.ComponentsCli` pattern ([ADR 0259](../adr/0259-scene-component-sidecar-and-prepare-commit-binding.md)).

## Verification Plan

1. `Atlantis.Ui.Tests` (`AnimationsAndVirtualListTests.cs`): animation easing, `ReducedMotion`, interrupt/stop restore, `0 B/frame`; 1,000-row virtualized scroll list `O(visible)` batches, wheel/keyboard focus scroll, `ItemKey` recycling, `0 B/frame`; 200-cycle reload stability (`T09`).
2. `atlantis_project_model_tests` & `atlantis_project_cli_tests`: `sdk_manifest.json` optional `uiTool`, UI-only incremental rebuild skipping `GameLogic` build, broken binding fails `check`/`publish` while keeping prior package, no-UI project skips cleanly (`T09`).
3. End-to-end `T10` standalone publish test: stage `atlantis_windows_sdk_dist`, publish `RuinsAdventure` & `TimedRacing`, verify zero `Atlantis.Ui.Authoring*`/`Atlantis.Ui.Cli*` binaries, and launch both standalone executables with `ATLANTIS_SDK_ROOT` unset.
4. Full regression (`ctest -L csharp`, `editor_app` tests, `mcp` tests, `VVL_HITS=0`, `csharp: rules`); performance gate N/A (zero renderer/shader/runtime C++ paths touched).

## Risks & Future Work

- Android APK UI package bundling (`--target android`) inherits the same validated `assets/ui/` payload; full on-device Android smoke stays scoped to Android device runs.
- Completes all six roadmap milestones (`UI-M1` through `UI-M6`) and acceptance criteria `T01`–`T10` in the UI System Blueprint.
