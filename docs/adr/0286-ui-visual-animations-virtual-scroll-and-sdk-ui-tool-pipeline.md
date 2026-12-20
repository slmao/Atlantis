# ADR 0286: Visual-Channel UI Animations, `O(visible)` Virtual Scroll & Isolated SDK `ui_tool/` Pipeline

- **Status:** Accepted
- **Date:** 2026-12-20
- **Deciders:** slmao
- **Acceptance:** slmao, 2026-12-20 (joint M5+M6 human sign-off; renumbered `0285→0286` after PR #652)
- **Related Spec:** [Spec 0245](../specs/0245-ui-animations-scroll-lists-incremental-build-and-publish.md)
- **Amends:** [ADR 0259](0259-scene-component-sidecar-and-prepare-commit-binding.md), [ADR 0264](0264-incremental-project-cache-and-structured-iteration-diagnostics.md), [ADR 0278](0278-ui-managed-assembly-boundary-and-single-writer-session.md)

Follow [ADR lifecycle](README.md); after acceptance, changes require a superseding ADR.

## Context

Production games need smooth UI transitions, large scrollable lists without `O(N)` draw/memory scaling, fast UI-only iteration without recompiling C# `GameLogic`, and standalone zero-SDK publishing that never leaks `Atlantis.Ui.Authoring` into shipped games ([ADR 0278](0278-ui-managed-assembly-boundary-and-single-writer-session.md)). `atlantis_project` already delegates managed sidecar checks/builds to SDK-staged `Atlantis.ComponentsCli` via optional `sdk_manifest.json` `tools.componentsTool` ([ADR 0259](0259-scene-component-sidecar-and-prepare-commit-binding.md), [ADR 0264](0264-incremental-project-cache-and-structured-iteration-diagnostics.md)).

## Decision

1. **Transient Visual-Channel Animations:** Animations interpolate visual overrides (`opacity`, `offset`, `scale`, `color`) on `OnUpdate` without mutating layout constraints or `.ui.json`, snap to terminal values under `ReducedMotion`, restore base computed values on stop, and allocate `0 B/frame`.
2. **`O(visible)` Virtualized Scroll Windowing:** `ScrollView` + `UiVirtualList` cull and recycle rows strictly to the clipped viewport window keyed by `ItemKey`, bounding draw batches and steady-state allocation to `O(visible)` (`0 B/frame` during scroll).
3. **Isolated `sdk/dotnet/ui_tool/` Staging & Optional `tools.uiTool`:** `Atlantis.Ui.Cli` (with its authoring dependencies) stages into `sdk/dotnet/ui_tool/` — separated from runtime `sdk/dotnet/` (`Atlantis.Ui.Core.dll` only) — and registers optional `"uiTool"` in `sdk_manifest.json`. `atlantis_project` skips UI steps entirely for projects without `assets/ui/`, caches UI-only builds via `.atlantis_ui_stamp` without triggering `dotnet build` of `GameLogic`, preserves last-known-good packages on failure, and strips all authoring/CLI tools from `publish` outputs.

## Consequences

- **Positive:** Single canonical C# UI validator/packager shared by CLI, Editor, and `atlantis_project`; directory-enforced authoring isolation in the SDK; fast UI-only iteration; verified zero-SDK standalone games (`T10`); zero overhead on non-UI projects (`T09`).
- **Trade-offs:** `sdk_manifest.json` gains optional `tools.uiTool`; `atlantis.iteration_report/1` gains optional `uiMs`/`uiCached` fields.

## Alternatives Considered

- **Put `Atlantis.Ui.Authoring.dll` beside `Atlantis.Ui.Core.dll` in `sdk/dotnet/`:** Rejected — weakens directory-level isolation against accidental `GameLogic` references.
- **Duplicate UI JSON/component validator in C++ inside `atlantis_project`:** Rejected — risks drift against `Atlantis.Ui.Core` and doubles maintenance cost.
