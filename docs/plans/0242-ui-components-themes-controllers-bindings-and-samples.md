# Plan 0242: Reusable UI Components, Themes, State Controllers, Typed Data Bindings & Sample Migrations (UI-M4)

- **Spec:** [Spec 0242](../specs/0242-ui-components-themes-controllers-bindings-and-samples.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-20 (approved Spec 0241 + Plan 0241 + ADR 0282 and Spec 0242 + Plan 0242 + ADR 0283 jointly for continuous M3+M4 implementation; renumbered after PR #648/#649)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement [Spec 0242](../specs/0242-ui-components-themes-controllers-bindings-and-samples.md) across five ordered pure-managed milestones: components/overrides/upgrade, themes/breakpoints/controllers, zero-load `ui_catalog.json` + zero-alloc bindings, Authoring/Editor wiring, and `RuinsAdventure` + `TimedRacing` migration & verification (`T02`, `T03`, `T05` manual, `T08`).

## Milestones

1. **M1 — Component Registry, Expansion, Overrides & Upgrade (`R1`):** Add `Atlantis.Ui.Core/Components/` (`UiComponentDefinition.cs`, `UiComponentRegistry.cs`, `UiComponentResolver.cs`, `UiComponentUpgrader.cs`) + `UiNode.ItemKey`, provenance tracking, and cycle/digest/slot checks.
2. **M2 — Themes, Breakpoints & Visual State Controllers (`R2`):** Add `Atlantis.Ui.Core/Themes/` (`UiThemeDefinition.cs`, `UiThemeResolver.cs`) and `Atlantis.Ui.Core/Controllers/` (`UiControllerDefinition.cs`, `UiControllerState.cs`), wiring hover/press/disabled + `SetControllerPage` + focus recovery into `UiInstance` & `UiInputRouter`.
3. **M3 — `atlantis.ui_catalog/1` & Zero-Alloc Data Bindings (`R3`):** Add `Atlantis.Ui.Core/Bindings/` (`UiProjectCatalog.cs`, `UiDataContext.cs`, `UiBindingEvaluator.cs`), integrate into `UiInstance` + `Atlantis.Engine` (`IUiView` data context / controller / catalog helpers), and update `Atlantis.Ui.Authoring` + `Atlantis.Editor.Model` to read `ui_catalog.json` with zero `GameLogic.dll` loading.
4. **M4 — Migrate `RuinsAdventure` & `TimedRacing` (`R4`):** Author `assets/ui/` catalogs, components (`MenuButton@1.0.0`, `RaceHUD@1.2.0`, `Counter@1.0.0`), themes (`Ruins@1.0.0`, `Circuit@2.0.0`), `.ui.json` screens, and deterministic `.afont` assets; switch both `RuinsAdventureModule` and `TimedRacingModule` to `IGameContext.Ui` (`context.Hud.Clear()`, zero duplicate draw) while keeping all committed replays green.
5. **M5 — Verification & Docs (`R1`–`R4`):** Add `ComponentsThemesBindingsTests.cs` (`Atlantis.Ui.Tests`), Editor catalog/slot tests (`Atlantis.Editor.Tests`), and sample `T02`/`T03`/`T05`/`T08` assertions (`Atlantis.Engine.Tests`); run `ctest -L csharp`, `editor_app` tests, `VVL_HITS=0`, and sync `docs/specs/README.md` + `docs/architecture/module_boundaries.md`.

## Files Touched (expected)

- `src/csharp/Atlantis.Ui.Core/`: `UiNode.cs`, `UiDocument.cs`, `UiDocumentCodec.cs`, `Runtime/UiInstance.cs`, `Runtime/UiInputRouter.cs`, `Components/` (new), `Themes/` (new), `Controllers/` (new), `Bindings/` (new)
- `src/csharp/Atlantis.Ui.Authoring/`: `UiAuthoringSession.cs`, `UiOperations.cs`
- `src/csharp/Atlantis.Engine/`: `UiRuntimeHost.cs`, `GameHost.cs`
- `src/editor_app/Atlantis.Editor.Model/UiEditor/`: `UiEditorWorkspaceModel.cs`, `UiInspectorProjection.cs`
- `examples/csharp/RuinsAdventure/`: `assets/ui/` (new), `src/GameLogic/RuinsAdventureModule.cs`
- `examples/csharp/TimedRacing/`: `assets/ui/` (new), `src/GameLogic/TimedRacingModule.cs`
- `tests/csharp/Atlantis.Ui.Tests/`: `ComponentsThemesBindingsTests.cs` (new), `Program.cs`, `tests/csharp/CMakeLists.txt`
- `tests/csharp/Atlantis.Engine.Tests/Program.cs`, `src/editor_app/tests/Atlantis.Editor.Tests/UiEditorTests.cs`
- `docs/specs/README.md`, `docs/architecture/module_boundaries.md`

Zero changes to C++ modules, `shaders/`, `src/runtime/capi/`, `src/mcp/`, `NuGet.config`, `allowed_packages.txt`, or `tests/performance/`.

## Sequencing

Requires [Spec 0241](../specs/0241-ui-desktop-editor-workspace-and-preview.md) (M3) for Editor catalog wiring; M1 → M2 → M3 → M4 → M5.

## Verification Checklist

- [x] `csharp: ui-components-themes-bindings`: component resolution, cycle/digest/slot errors, override precedence/reset, upgrade conflicts, theme tokens, breakpoints, controller focus recovery, `0 B/frame` data binding updates, and `T05` manual-vs-programmatic equivalence.
- [x] `Atlantis.Editor.Tests`: zero-load `ui_catalog.json` inspection, `RaceHUD@1.2.0` `stats` slot editing, and runtime layout parity.
- [x] `Atlantis.Engine.Tests`: `ruins-adventure-headless/live` (`T02` EN/CJK wrap, `hasSave`/`noSave` reflow & focus), `timed-racing-headless/live` (`T03` `4 → 2 → 0`, restart/scene-switch teardown, pause de-dup), `live-hud-audio` intact, `ctest -L csharp` 100% green (`70/70`), `VVL_HITS=0`.
- [x] `csharp: rules` & `editor_app: package policy` pass 100%; performance gate N/A (zero C++/shader/runtime paths touched).

## Rollback & Definition of Done

Revert the PR commit (legacy `IHudView`/`MenuScreen` untouched). See [definition-of-done.md](../process/definition-of-done.md).
