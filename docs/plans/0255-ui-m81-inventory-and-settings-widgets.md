# Plan 0255: UI-M8.1 Inventory & Settings Widgets (`Grid`, `List`, `Toggle`, `Slider`, `Dropdown`, `InputField`)

- **Spec:** [Spec 0255](../specs/0255-ui-m81-inventory-and-settings-widgets.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-20 (approved Spec 0255, ADR 0293, and Plan 0255 for implementation, verification, and PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement all 6 M8.1 widgets (`Grid`, `List`, `Toggle`, `Slider`, `Dropdown`, `InputField`), typed 1,000-item collection virtualization, deterministic keyboard/mouse/IME input routing, shared Editor/MCP schema projection, and 3-way parity tests on branch `feat/0255-ui-m81-inventory-and-settings-widgets` with zero C++/shader/C ABI/NuGet changes.

## Milestones / Task Breakdown

1. **Core Schemas, Bindings & Typed Collections (`Atlantis.Ui.Core`):**
   - Register `Toggle`, `Slider`, `Dropdown`, `InputField`, `List`, `Grid` in `UiWidgetCatalog.Default` (R1).
   - Extend `UiBindableProperties`, `UiBindingEvaluator`, `UiDataContext` (`UiCollectionItem` + collection ports), and `UiRuntimeNode` state fields (R1, R2).
2. **Layout, Virtual Grid/List & Batch Rendering (`Atlantis.Ui.Core`):**
   - Implement static & virtual layout for `List`/`Grid` and text/control measure for `Toggle`/`Slider`/`Dropdown`/`InputField` in `UiLayoutEngine` (R2, R4).
   - Add `UiVirtualGrid` and wire automatic `dataSource` virtualizer binding + `ItemKey` selection preservation across filtering in `UiInstance` (R2).
   - Render all 6 widgets and late-overlay open `Dropdown` popup in `UiBatchBuilder` (`0 B/frame` steady state) (R4).
3. **Interactive Input & IME Routing (`Atlantis.Ui.Core`):**
   - Extend `UiInputSnapshot` (`TextInput`, `BackspacePressed`, `ImePreedit`, `ImeCommit`) and `UiActionEvent` (`Value`) additively (R3).
   - Implement `Toggle`, `Slider` (click/drag/keys), `Dropdown` (open/select/cancel overlay hit-test), `InputField` (typing/backspace/`maxLength`/`readOnly`/IME preedit+commit), and `List`/`Grid` `select` routing in `UiInputRouter` (R3).
4. **Authoring Validation, MCP Context & Editor Tooling (`Atlantis.Ui.Authoring`, `Atlantis.Editor.*`):**
   - Add M8.1 validation rules (`Slider.min <= max`, `Dropdown.selectedIndex`, `Grid.columns`, `itemTemplate` check) in `UiDocumentValidator` and widget schema details in `UiAuthoringServer.HandleDescribe` (R1, R4).
   - Add all 6 widgets to `UiHierarchyPalettePanel`, `UiEditorTheme`, `UiEditorWorkspaceModel.DefaultInsertProps`, and add `StringList` editing in `UiInspectorPanel` (R4).
5. **Sample, 3-Way Parity Tests & Verification Gate:**
   - Add saveable `settings_inventory.ui.json` + catalog fixture and `UiM81WidgetsTests.cs` (1,000-item filter `ItemKey` parity, mouse/keyboard/IME tests, diagnostics, `T01` round-trip) (R1–R5).
   - Add Editor manual + MCP independent + human handoff tests (`UiEditorTests.cs`, `UiMcpTests.cs`) and Release `0 B` + live Vulkan GPU check (`Atlantis.Engine.Tests`) (R5).
   - Run full CTest gate, Release `0 B`, `--gate --applies`, live Avalonia `--ui-smoke`, and open PR.

## Files / Modules Touched (expected)

- **Core (`src/csharp/Atlantis.Ui.Core/`):**
  - `UiWidgetCatalog.cs`
  - `Bindings/UiBindableProperties.cs`, `Bindings/UiBindingEvaluator.cs`, `Bindings/UiDataContext.cs`
  - `Layout/UiLayoutEngine.cs`, `Layout/UiVirtualList.cs`, `Layout/UiVirtualGrid.cs` (new)
  - `Runtime/UiActionQueue.cs`, `Runtime/UiInputRouter.cs`, `Runtime/UiBatchBuilder.cs`, `Runtime/UiInstance.cs`
- **Authoring (`src/csharp/Atlantis.Ui.Authoring/`):**
  - `UiDocumentValidator.cs`, `UiAuthoringServer.cs`
- **Editor (`src/editor_app/`):**
  - `Atlantis.Editor.Model/UiEditor/UiEditorWorkspaceModel.cs`, `Atlantis.Editor.Model/UiEditor/UiInspectorProjection.cs`
  - `Atlantis.Editor/UiEditor/UiEditorTheme.cs`, `UiHierarchyPalettePanel.cs`, `UiInspectorPanel.cs`
- **Tests & Docs:**
  - `tests/csharp/Atlantis.Ui.Tests/UiM81WidgetsTests.cs` (new), `Program.cs`, `Fixtures/settings_inventory.ui.json` (new)
  - `src/editor_app/tests/Atlantis.Editor.Tests/UiEditorTests.cs`
  - `src/mcp/tests/Atlantis.Mcp.Tests/UiMcpTests.cs`
  - `tests/csharp/Atlantis.Engine.Tests/Program.cs`
  - `docs/specs/0255-ui-m81-inventory-and-settings-widgets.md`, `docs/adr/0293-ui-m81-widget-contracts-data-collections-and-ime-input.md`, `docs/plans/0255-ui-m81-inventory-and-settings-widgets.md`, `docs/specs/README.md`

## Sequencing & Dependencies

1. Schema & `UiDataContext` collection contract land first (unblocks validation, layout, bindings, Editor, MCP).
2. `UiLayoutEngine` + `UiVirtualGrid` + `UiBatchBuilder` land next, followed by `UiInputRouter` interaction/IME routing.
3. Authoring validator + Editor palette/inspector + MCP `ui.describe` consume the finalized Core contracts.
4. Comprehensive tests and full Debug/Release/Vulkan gates run last.

## Verification Checklist

- [x] Unit tests (`Atlantis.Ui.Tests`): all 6 widgets' schema/validation diagnostics, 1,000-item filtered `List` & `Grid` `ItemKey` selection/focus parity, `Toggle`/`Slider`/`Dropdown` mouse+keyboard+touch interaction, Chinese IME `Preedit`+`Commit` (1 commit = 1 change, no preedit submit), and `T01` byte-identical round-trip (`10/10` UI + rules CTests PASS).
- [x] Headless integration tests (`Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests`): manual Editor creation, independent MCP creation, human handoff edit on `settings_inventory.ui.json`, `StringList` inspector editing, `ui.describe` 13-widget schema projection, and closed 9-tool tier preserved (`Atlantis.Editor.Tests` `1554/1554`, `editor_app` headless/integration `5/5`, `mcp` UI/mapping/policy `4/4` PASS).
- [x] Live Vulkan & Release zero-alloc (`Atlantis.Engine.Tests`): Release `0 B/frame` steady-state verification with M8.1 widgets (`settings_inventory.ui.json` + `TimedRacing` + `RuinsAdventure` over 1,000 forced rebuilds) + `live-ui-batches` (`VVL=0`, `1.13s`), plus Avalonia `--ui-smoke` (`exit=0`).
- [x] Rules & regressions: `csharp: rules`, `editor_app: package policy*`, `mcp: package policy*`, all `csharp: ui-*`, `editor_app:*`, `mcp: ui`, and `--gate --applies` (`{"applies":false,"matched":[]}`).

## Rollback Plan

Revert the PR commit(s); zero C++, shader, C ABI, or NuGet changes.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas.
