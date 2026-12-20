# Spec 0241: Reusable UI Components, Themes, State Controllers, Typed Data Bindings & Sample Migrations (UI-M4)

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0241](../plans/0241-ui-components-themes-controllers-bindings-and-samples.md)
- **Approval:** slmao, 2026-12-20 (joint M3+M4 human sign-off authorizing implementation; renumbered `0240→0241` / `ADR 0281→0282` after PR #648 claimed `0239`/`0280`)
- **Related ADR(s):** [ADR 0251](../adr/0251-editor-project-workflow-zero-load-schema-and-isolated-playtest.md), [ADR 0254](../adr/0254-hud-rendergraph-overlay-and-xaudio2-audio-host.md), [ADR 0278](../adr/0278-ui-managed-assembly-boundary-and-single-writer-session.md), [ADR 0279](../adr/0279-ui-afont-baking-rendergraph-batching-and-capi-v1-9.md), [ADR 0281](../adr/0281-ui-editor-model-boundary-combined-undo-and-preview-parity.md), [ADR 0282](../adr/0282-ui-component-overrides-state-controllers-and-zero-load-data-catalog.md) (Accepted)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Deliver **UI-M4**: reusable versioned UI components with stable-part overrides & safe upgrade checks, semantic themes & responsive breakpoints, visual state controllers (with focus recovery), zero-load static UI data/action catalogs (`atlantis.ui_catalog/1`) + zero-alloc runtime bindings, Editor catalog integration, and end-to-end migration of both official samples (`RuinsAdventure` and `TimedRacing`) onto `IGameContext.Ui` with full replay compatibility.

## Problem & Goals

- After UI-M1..M3, documents can hold raw base widgets, and the desktop editor can edit them, but reusable components (`RaceHUD@1.2.0`, `Counter@1.0.0`, `MenuButton@1.0.0`), semantic themes (`Circuit@2.0.0`), visual state controllers (`hasSave`/`noSave`, `normal`/`hover`/`pressed`/`disabled`), and zero-alloc typed gameplay data/action bindings are not yet wired into `Atlantis.Ui.Core` or proven on the two real games.
- **Goals:** Resolve component templates, overrides, themes, breakpoints, controllers, and typed bindings deterministically in `Atlantis.Ui.Core`; keep Editor authoring zero-load via `atlantis.ui_catalog/1`; migrate `RuinsAdventure` (`T02`) and `TimedRacing` (`T03`) with zero duplicate `Hud`+`Ui` drawing and 100% passing existing replays; and prove manual vs. programmatic authoring equivalence (`T05` manual path).

## Non-Goals

- No MCP server (`Atlantis.Mcp`, UI-M5) or LLM prompt orchestration.
- No tween animations, virtualized scroll lists, `atlantis_project` incremental UI cook/publish steps, or zero-SDK standalone UI packaging tests (UI-M6).
- No C++, shader, RHI, Vulkan Backend, or C ABI v1.9 modifications (pure managed + sample assets).

## Requirements

- **R1 — Reusable Components, Stable-Part Overrides & Safe Upgrade (`Atlantis.Ui.Core/Components/`):**
  - `UiComponentDefinition` (`schema: "atlantis.ui_component/1"`): `id`, exact SemVer `version`, canonical SHA-256 `digest`, typed `params` (with defaults), named `slots` (`allowedTypes`, `maxItems`), `parts` (stable part IDs with `exposedProps`), optional `controllers`, and internal `root` tree.
  - `UiComponentRegistry` + `UiComponentResolver`: resolves `component: "Name@x.y.z"` nodes recursively with cycle detection (`CyclicComponentReference`), digest verification (`ComponentDigestMismatch`), slot type/capacity enforcement (`SlotUnknown`, `SlotTypeMismatch`, `SlotOccupied`), deterministic runtime IDs (`"<instanceId>/<partId>"`), and `UiNode.ItemKey` (`itemKey`) list-row identity preservation.
  - Value precedence chain: `Default → Theme → ComponentDefault → InstanceOverride → BreakpointOverride → ControllerVisual`, exposing per-property provenance so `ClearOverride` restores inherited values cleanly.
  - `CheckComponentUpgrade(doc, instanceId, targetDef)`: validates existing overrides and slots against a new template version; preserves compatible overrides or reports `UpgradePartRemoved` / `UpgradePropTypeChanged` / `UpgradeSlotRemoved` without modifying the document.

- **R2 — Semantic Themes, Breakpoints & Visual State Controllers (`Atlantis.Ui.Core/Themes/`, `Controllers/`):**
  - `UiThemeDefinition` (`schema: "atlantis.ui_theme/1"`): `id@version`, semantic tokens (`colors`, `fonts`, `fontSizes`, `spacing`, `radii`), optional `fallbackTheme`. Props referencing `"$token:<Name>"` resolve without mutating source JSON; unknown tokens report `MissingThemeToken` with safe fallback.
  - Responsive `breakpoints` (`id`, `minWidth?`, `maxWidth?`, `overrides`) evaluated against viewport width; breakpoint-scoped edits target only the active breakpoint.
  - `UiControllerDefinition`: named pages (`normal|hover|pressed|disabled`, `noSave|hasSave`) with per-node visual/visibility gears. `UiInputRouter` auto-syncs pointer hover/press/disabled to visual state; `UiInstance.SetControllerPage(name, page)` updates visibility, marks layout dirty, reflows `Stack` children, and shifts focus to the next focusable visible node if the focused node becomes hidden/disabled (`T02`).

- **R3 — Zero-Load `atlantis.ui_catalog/1` & Zero-Alloc Runtime Bindings (`Atlantis.Ui.Core/Bindings/`, `Atlantis.Engine`):**
  - `UiProjectCatalog` (`schema: "atlantis.ui_catalog/1"`, e.g. `assets/ui/ui_catalog.json`): declares typed `dataPorts` (`Float|Int|Bool|String|Enum`, `format`, `sampleValue`, `required`), `actions`, `components`, `themes`, and `localization` tables (`en`, `zh-CN`) — readable by `Atlantis.Editor` & `Atlantis.Ui.Authoring` without loading `GameLogic.dll`.
  - `UiDataContext` + `UiBindingEvaluator`: handle-keyed (`UiPortId`) `SetInt`/`SetFloat`/`SetBool`/`SetString` API (`0 B/frame` steady state for numeric/bool updates), `InvariantCulture` formatting & localization `{0}` substitution, `visibleWhen` conditional visibility, enum-to-controller mapping, optional placeholder fallback, and `MissingBinding` validation for required ports.
  - Update `Atlantis.Ui.Authoring` (`UiAuthoringSession` component/slot/override/port validation + `ClearOverride`) and `Atlantis.Editor.Model` (`UiEditorWorkspaceModel` loading `ui_catalog.json` components, themes, controller pages, data ports, and actions).

- **R4 — Official Sample Migrations (`RuinsAdventure` & `TimedRacing`):**
  - **`RuinsAdventure` (`T02`):** Author `assets/ui/` (`ui_catalog.json`, `MenuButton@1.0.0`, `Ruins@1.0.0`, `title_menu.ui.json`, `gameplay_hud.ui.json`, `pause_menu.ui.json`, `victory_menu.ui.json`, deterministic `.afont` font asset). Subtitle `"COLLECT 10 CRYSTALS TO UNLOCK EXIT"` (and `"收集 10 颗水晶以开启出口"`) wraps inside panel width with zero overflow; `saveState` controller (`hasSave`/`noSave`) toggles `CONTINUE` button, auto-reflows `Stack`, and preserves valid keyboard focus.
  - **`TimedRacing` (`T03`):** Author `assets/ui/` (`ui_catalog.json`, `RaceHUD@1.2.0`, `Counter@1.0.0`, `MenuButton@1.0.0`, `Circuit@2.0.0`, `race_hud.ui.json`, `title_menu.ui.json`, `pause_menu.ui.json`, `finished_menu.ui.json`). Bind `race.lapSeconds`, `race.passedGates`, `race.totalGates`, `race.remainingGates` (`4 → 2 → 0`), speed/boost, best lap, and `race.pause` (deduplicated with `Esc`). Scene switch & clean restart destroy old `UiInstance` cleanly with zero residual callbacks.
  - Single active renderer per page: while `IGameContext.Ui` renders a migrated screen, `context.Hud.Clear()` guarantees zero duplicate legacy HUD drawing; legacy `IHudView`/`MenuScreen` remain intact for `RuinsPrototype` and `live-hud-audio`.
  - All existing `RuinsAdventure` (`full_clear`, `save_quit`, `continue`, `checkpoint_b_fall`) and `TimedRacing` (`complete_lap`, `reset_and_beat_record`) headless & live Vulkan replays pass 100%.

## Architectural Impact

**Yes** — [ADR 0282](../adr/0282-ui-component-overrides-state-controllers-and-zero-load-data-catalog.md) (Accepted): component expansion/precedence/upgrade rules, FairyGUI-style visual state controllers, zero-load `atlantis.ui_catalog/1`, and zero-alloc `UiDataContext` bindings.

## Alternatives Considered

- **Reflect `GameLogic.dll` in Editor to discover UI data bindings:** Rejected — violates zero-load safety ([ADR 0251](../adr/0251-editor-project-workflow-zero-load-schema-and-isolated-playtest.md)) and couples UI authoring to C# compilation.
- **Mutate component template JSON in place on instance edit:** Rejected — breaks instance isolation and Blueprint §04 upgrade safety.
- **Code-generate a C# view class per `.ui.json`:** Rejected — violates Blueprint §07 ("文档可直接实例化，不依赖为每个界面重新生成代码").

## Verification Plan

1. `Atlantis.Ui.Tests` (`ComponentsThemesBindingsTests.cs`): component expansion, cycle/digest/slot errors, override precedence & `ClearOverride`, safe upgrade conflict reporting, theme tokens, responsive breakpoints, controller focus recovery, `0 B/frame` binding updates, and `T05` manual-vs-programmatic counter insertion equivalence.
2. `Atlantis.Editor.Tests`: `UiEditorWorkspaceModel` loads `TimedRacing`/`RuinsAdventure` `ui_catalog.json` (zero `GameLogic.dll` load), inserts `Counter@1.0.0` into `RaceHUD@1.2.0`'s `stats` slot, binds `race.remainingGates`, and matches runtime `UiInstance` rects (`T05`/`T08`).
3. `Atlantis.Engine.Tests` (`ruins-adventure-headless/live`, `timed-racing-headless/live`, plus new `ui-samples-t02-t03`): verify `T02` (subtitle wrap EN/CJK, `hasSave`/`noSave` reflow & focus), `T03` (`4 → 2 → 0` remaining gates, clean restart/scene-switch teardown, `Esc`/pause button de-dup), `T08` (`1280×720`/`1920×1080`/`2340×1080` safe area), `live-hud-audio` compatibility, and `VVL_HITS=0`.
4. `csharp: rules` & `editor_app: package policy` pass 100%; performance gate N/A (zero C++/shader/runtime paths touched).

## Risks & Future Work

- Keeping committed replay files (`*.atlantis-replay.jsonl`) green requires preserving exact keyboard menu navigation (`Up`/`Down`/`Enter`/`Esc`) and zero-frame delay on screen transitions in migrated `RuinsAdventure`/`TimedRacing` UI.
- Unblocks UI-M5 (`Atlantis.Mcp` AI authoring tools over `atlantis.ui_catalog/1` + `atlantis.ui_authoring/1`) and UI-M6 (animations, scroll lists, `atlantis_project` UI build/publish).
