# Plan 0259: UI-M8.3 Component Parameters, Slots, Instance Overrides, State Controllers & Safe Upgrade

- **Spec:** [Spec 0259](../specs/0259-ui-m83-components-controllers-and-upgrades.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-21 (approved Spec 0259, ADR 0296, and Plan 0259 for implementation, verification, and PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement full component parameter serialization & `$param:` substitution, component-scoped controller bindings & border/opacity/disabled state gears, diff-based `UiComponentUpgrader` + undoable `UpgradeComponent`/`SetController`/`RemoveController` authoring ops, full Editor visual cards (Parameters, Slots, Overrides, Controllers, Upgrade Diff Preview), shared MCP projection (9-tool tier unchanged), and 3-way `ItemSlot` Inventory/Equipment parity tests on branch `feat/0259-ui-m83-components-controllers-and-upgrades` with zero C++/shader/C ABI/NuGet changes.

## Milestones / Task Breakdown

1. **Core Component Params, Controller Gears & Safe Upgrader (`Atlantis.Ui.Core`):**
   - Extend `UiComponentDefinition.cs` (`params` min/max/enums + digest inclusion when non-empty) and `UiComponentResolver.cs` (`params`/`controllers` serialization, `$param:<name>` substitution across template tree, component-scoped `controller.<name>` binding routing) (R1).
   - Add `RuntimeBorderColorOverride` / `RuntimeBorderWidthOverride` in `UiLayoutEngine.cs` + `UiBatchBuilder.cs`; extend `UiControllerDefinition.cs` (`opacity`, `borderColor`, `borderWidth`, `setDisabled` callback), `UiBindingEvaluator.cs`, and `UiInstance.cs` (R2).
   - Extend `UiComponentUpgrader.cs` (parameter/binding/event/required-binding checks + rich diff fields on `UiUpgradeReport`) and `UiDocumentValidator.cs` (component-scoped controller bindings + controller gear validation) (R1, R2, R3).
2. **Authoring Ops & MCP Shared Context (`Atlantis.Ui.Authoring`):**
   - Add `UiOpKind.UpgradeComponent`, `UiOpKind.SetController`, `UiOpKind.RemoveController` to `UiOperations.cs`, `UiAuthoringSession.cs` (atomic upgrade validation + exact Undo/Redo inverses + lock/scope checks), and `UiAuthoringProtocol.cs` (R2, R3).
   - Enrich `UiAuthoringServer.HandleDescribe` `componentDetails` with `version`, `digest`, `parameters`, `controllers`, and `availableUpgrades` while keeping the closed 9-tool MCP tier unchanged (R4).
3. **Editor Model & Visual Component/State Panels (`Atlantis.Editor.Model`, `Atlantis.Editor`):**
   - Extend `UiInspectorProjection.cs` (`UiInspectorSnapshot` component parameters, slots, part overrides, controllers, specifier/digest, upgrade previews) and `UiEditorWorkspaceModel.cs` (`PreviewComponentUpgrade`, `UpgradeComponentInstance`, `SaveComponentTemplate`, `InsertIntoSlot`, undoable controller ops) (R4).
   - Upgrade `UiInspectorPanel.cs` with visual Parameters, Slots, Instance Overrides (`↺` reset), State Controllers (live page switcher), and Component Upgrade Diff Preview cards; upgrade `UiEditorWindow.cs` controller dialog for multi-gear editing via undoable ops (R4).
4. **Sample Fixture Set, 3-Way Parity Tests & Verification Gate:**
   - Add `m83_components/` fixture (`ItemSlot@1.0.0`, safe `ItemSlot@2.0.0`, breaking `ItemSlot@3.0.0`, `ui_catalog.json`, `inventory_equipment_m83.ui.json`) and `UiM83ComponentsAndStatesTests.cs` (R1–R5).
   - Add Editor & MCP M8.3 tests (`UiEditorTests.cs`, `UiMcpTests.cs`) and Release `0 B` + live Vulkan multi-state `ItemSlot` checks (`Atlantis.Engine.Tests`) (R5).
   - Run full CTest gate, Release `0 B`, live Vulkan `live-ui-batches` (`VVL=0`), Avalonia `--ui-smoke`, `--gate --applies`, and open PR.

## Files / Modules Touched (expected)

- **Core (`src/csharp/Atlantis.Ui.Core/`):**
  - `Components/UiComponentDefinition.cs`, `Components/UiComponentResolver.cs`, `Components/UiComponentUpgrader.cs`
  - `Controllers/UiControllerDefinition.cs`, `Bindings/UiBindingEvaluator.cs`
  - `Layout/UiLayoutEngine.cs`, `Runtime/UiBatchBuilder.cs`, `Runtime/UiInstance.cs`
  - `UiDocumentValidator.cs`
- **Authoring (`src/csharp/Atlantis.Ui.Authoring/`):**
  - `UiOperations.cs`, `UiAuthoringSession.cs`, `UiAuthoringProtocol.cs`, `UiAuthoringServer.cs`
- **Editor (`src/editor_app/`):**
  - `Atlantis.Editor.Model/UiEditor/UiInspectorProjection.cs`, `UiEditorWorkspaceModel.cs`
  - `Atlantis.Editor/UiEditor/UiInspectorPanel.cs`, `UiEditorWindow.cs`
- **Tests & Docs:**
  - `tests/csharp/Atlantis.Ui.Tests/UiM83ComponentsAndStatesTests.cs` (new), `Program.cs`, `Fixtures/m83_components/*` (new)
  - `src/editor_app/tests/Atlantis.Editor.Tests/UiEditorTests.cs`
  - `src/mcp/tests/Atlantis.Mcp.Tests/UiMcpTests.cs`
  - `tests/csharp/Atlantis.Engine.Tests/Program.cs`
  - `docs/specs/0259-ui-m83-components-controllers-and-upgrades.md`, `docs/adr/0296-ui-m83-component-param-substitution-state-gears-and-atomic-upgrade.md`, `docs/plans/0259-ui-m83-components-controllers-and-upgrades.md`, `docs/specs/README.md`

## Sequencing & Dependencies

1. Core component/controller/upgrader contracts land first (unblocks validation, authoring ops, Editor projection, and MCP).
2. Authoring operations (`UpgradeComponent`, `SetController`, `RemoveController`) and `ui.describe` enrichment land next.
3. Editor headless model (`UiInspectorProjection`, `UiEditorWorkspaceModel`) and Avalonia visual panels (`UiInspectorPanel`, `UiEditorWindow`) consume the finalized contracts.
4. Fixture set, unit/Editor/MCP tests, Release `0 B`, live Vulkan, and Avalonia smoke gates run last.

## Verification Checklist

- [x] Unit tests (`Atlantis.Ui.Tests`): `ItemSlot@1.0.0` shared across Inventory & Equipment, `$param:` substitution, instance override isolation (template untouched), 4 states (`empty`/`selected`/`disabled`/`equipped`) with disabled click blocking, safe v1→v2 upgrade preserving overrides/slots/bindings + Undo/Redo, breaking v2→v3 refusal keeping v2 intact, and `T01` byte-identical round-trip (`10/10` UI + rules CTests PASS).
- [x] Headless integration tests (`Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests`): Inspector parameter/slot/override/controller/upgrade projection, separate template save vs instance override vs upgrade commit, MCP `ui.describe` component metadata, AI `ui.preview_diff` + `ui.commit` for `setController`/`upgradeComponent`, conflict field parity between Editor & MCP, and human handoff (9-tool tier preserved; Editor `5/5` non-bistro CTests PASS, MCP `4/4` UI/mapping/policy CTests PASS).
- [x] Live Vulkan & Release zero-alloc (`Atlantis.Engine.Tests`): Release `0 B/frame` steady-state verification on `inventory_equipment_m83.ui.json` + existing samples (`0 B` over 1,000 forced rebuilds), live Vulkan `live-ui-batches` (`VVL=0`, `1.18s`), plus Avalonia `--ui-smoke` (`exit=0`).
- [x] Rules & regressions: `csharp: rules`, `editor_app: package policy*`, `mcp: package policy*`, all `csharp: ui-*`, `editor_app:*`, `mcp: ui`, and `--gate --applies` (`{"applies":false,"matched":[]}`).

## Rollback Plan

Revert the PR commit(s); zero C++, shader, C ABI, or NuGet changes.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas.
