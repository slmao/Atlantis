# Spec 0255: UI-M8.1 Inventory & Settings Widgets (`Grid`, `List`, `Toggle`, `Slider`, `Dropdown`, `InputField`)

- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Created:** 2026-12-20
- **Related Plan(s):** [Plan 0255](../plans/0255-ui-m81-inventory-and-settings-widgets.md)
- **Approval:** slmao, 2026-12-20 (joint Spec 0255 + ADR 0293 + Plan 0255 sign-off)
- **Related ADR(s):** [ADR 0293](../adr/0293-ui-m81-widget-contracts-data-collections-and-ime-input.md)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Summary

Extends Atlantis UI from its initial 7 layout/display widgets to 13 first-class core widgets by adding **`Grid`**, **`List`**, **`Toggle`**, **`Slider`**, **`Dropdown`**, and **`InputField`** (`atlantis.ui/1`, zero C++/shader/C ABI/NuGet changes). All 6 widgets share one canonical schema across `Atlantis.Ui.Core`, `Atlantis.Ui.Authoring`, `Atlantis.Editor`, and `Atlantis.Mcp`, reuse `UiVirtualList` / `ScrollView` virtualization with business-key selection across 1,000-item filtering, and define deterministic mouse/keyboard/IME input semantics.

## Motivation / Problem Statement

Following M7.2 (`PR #666`), designers and AI can safely co-edit menus and HUDs, but complex game screens (RPG inventories, equipment panels, audio/graphics settings) lack native collection (`Grid`, `List`) and form-input (`Toggle`, `Slider`, `Dropdown`, `InputField`) primitives. Per Blueprint Chapter 21 (M8.1), these 6 widgets must land first with shared schema projection, 1,000-item business-key virtualization, and Chinese IME commit semantics before M8.2–M8.6 and M9 RPG Inventory.

## Goals

- Add 6 core widgets to `UiWidgetCatalog.Default` (`Grid`, `List`, `Toggle`, `Slider`, `Dropdown`, `InputField`) with canonical defaults, constraints, bindable ports, and structured diagnostics.
- Add typed collection data ports (`UiCollectionItem`) in `UiDataContext` and `O(visible)` virtualized `List` / `Grid` rendering & selection bound by stable business `ItemKey` across filtering/resorting of 1,000+ items.
- Implement deterministic mouse, touch, keyboard, and Chinese IME composition (`ImePreedit` / `ImeCommit`) input routing plus canonical value payloads on `UiActionEvent`.
- Surface all 6 widgets identically in Editor palette/inspector (`StringList` editor for `Dropdown.options`), Core-parity preview/batching (including late-overlay `Dropdown` popup), and existing MCP `ui.describe` (closed 9-tool tier unchanged).
- Verify 3-way parity on a saveable Settings + 1,000-item Inventory sample: manual Editor build, independent MCP build, and human handoff edit + runtime/Vulkan validation.

## Non-Goals

- Auto-sizing/responsive breakpoints & column auto-fit (`M8.2`), visual component parameter/controller editors (`M8.3`), standalone `Window`/`Popup`/`Modal`/`Tooltip` manager (`M8.4`), timeline transitions (`M8.5`), drag-and-drop/multi-select/gamepad (`M8.6`), or native C++/OS IME hook plumbing.

## Requirements

### Functional

- **R1 (Widget Schemas & Validation):** Register `Toggle`, `Slider`, `Dropdown`, `InputField`, `List`, and `Grid` in `UiWidgetCatalog.Default` (`atlantis.ui/1`) and `UiBindableProperties`. Validate `Slider.min <= max`, `InputField.maxLength >= 0`, `Dropdown.selectedIndex` bounds, `Grid.columns >= 1`, `List`/`Grid` `itemTemplate` existence (widget or registered component when non-empty), and port type compatibility; emit clear diagnostics on invalid configs or unavailable templates.
- **R2 (Typed Collection Data & Virtualized `List`/`Grid`):** Extend `UiDataContext` with versioned `IReadOnlyList<UiCollectionItem>` ports (`Key`, `Label`, `Subtitle`, `Icon`, `Disabled`, `Badge`). `UiInstance` binds `List`/`Grid` nodes declaring `dataSource` (or `bindings["items"]`) to an `O(visible)` pooled virtualizer (`UiVirtualList` / `UiVirtualGrid`) while arranging static children cleanly when unbound. Filtering/reordering 1,000 items preserves selection & focus by `ItemKey` (clearing cleanly if removed) and cancels stale press/touch captures on key swap.
- **R3 (Form Controls & IME Input Contract):** Extend `UiInputSnapshot` additively (`TextInput`, `BackspacePressed`, `ImePreedit`, `ImeCommit`) and `UiActionEvent` additively (`Value`):
  - `Toggle`: mouse/touch/keyboard `Submit` flips checked state and emits `change` (`"true"`/`"false"`).
  - `Slider`: pointer click/drag and `Left`/`Right` keys update value clamped to `[min, max]` snapped to `step` and emit `change`.
  - `Dropdown`: click/`Submit` toggles late-overlay option list; clicking an item or `Up`/`Down`+`Submit` commits `selectedIndex` and emits `change`; `Cancel`/outside click closes without emitting.
  - `InputField`: honors `readOnly`, `disabled`, and `maxLength`; `TextInput`/`BackspacePressed` emit `change`; active `ImePreedit` renders inline composition without mutating committed value or firing `change`/`submit`, and swallows `Submit` until composition ends; `ImeCommit` appends once, clears preedit, and emits exactly ONE `change`.
- **R4 (Shared Rendering, Editor & MCP Projection):** `UiBatchBuilder` renders all 6 widgets using existing quad/text batches with a late overlay pass for open `Dropdown` popups (0 shader/C ABI changes). `UiHierarchyPalettePanel`, `UiEditorWorkspaceModel`, `UiInspectorPanel` (including `StringList` editing), and `UiAuthoringServer.HandleDescribe` project all 13 widgets from `UiWidgetCatalog.Default` without expanding the 9-tool `ui.*` MCP surface.
- **R5 (3-Way Authoring & Runtime Parity):** Provide a saveable Settings + Inventory sample (`settings_inventory.ui.json`) verified across (a) manual Editor workspace authoring, (b) independent AI MCP authoring, (c) human handoff + save/reopen byte-identical round-trip (`T01`), and (d) `UiInstance` + live Vulkan batched rendering (`VVL=0`).

### Non-functional

- **Performance:** Steady-state `UiInstance.BuildBatches()` and virtual `List`/`Grid` scrolling stay `0 B/frame` in Release (`O(visible)` pool size independent of 1,000-item count).
- **Memory:** Fixed growth-only batch buffers and bounded virtual pool; `Dispose()` releases all subscriptions cleanly.
- **Portability:** Pure managed C#20/.NET 10 (`Atlantis.Ui.Core`, `Authoring`, `Editor`, `Mcp`), zero NuGet additions, zero C++/Vulkan shader/C ABI changes; Windows & Android compatible.

## Proposed Design

1. **Core Schema & Bindings (`Atlantis.Ui.Core`):** Add the 6 widget schemas in `UiWidgetCatalog.cs`, add `Bool`/`Int`/`Collection` apply modes in `UiBindableProperties.cs` & `UiBindingEvaluator.cs`, add `UiCollectionItem` + collection slots on `UiDataContext.cs`, and add runtime state fields (`RuntimeBoolOverride`, `RuntimeIntOverride`, `DropdownOpen`, `ImePreeditText`, `SelectedItemKey`) on `UiRuntimeNode`.
2. **Layout, Virtual Grid & Rendering (`Atlantis.Ui.Core`):** Add `Grid`/`List` static + virtual layout in `UiLayoutEngine.cs`, add `UiVirtualGrid.cs` sharing the M7.2 business-key capture/focus semantics of `UiVirtualList.cs`, auto-attach virtualizers in `UiInstance.cs`, and emit widget visuals + late-pass `Dropdown` popup quads in `UiBatchBuilder.cs`.
3. **Input & IME Routing (`Atlantis.Ui.Core`):** Extend `UiInputSnapshot` / `UiActionEvent` additively and route pointer/touch/keyboard/IME interactions for `Toggle`, `Slider`, `Dropdown`, `InputField`, `List`, and `Grid` inside `UiInputRouter.cs` (including `Slider` drag capture and `Dropdown` top-most hit-testing when open).
4. **Authoring, Editor & MCP (`Atlantis.Ui.Authoring`, `Atlantis.Editor.*`, `Atlantis.Mcp`):** Add M8.1 schema validation rules in `UiDocumentValidator.cs`, enrich `ui.describe` widget metadata in `UiAuthoringServer.cs`, add the 6 widgets to `UiHierarchyPalettePanel.cs` + `UiEditorTheme.cs` + `UiEditorWorkspaceModel.cs`, and add `StringList` editing in `UiInspectorPanel.cs`.

## Architectural Impact

Yes — adds 6 public core widget contracts, typed collection ports (`UiCollectionItem`) on `UiDataContext`, and additive value/IME input contracts (`UiInputSnapshot`, `UiActionEvent`). Recorded in [ADR 0293](../adr/0293-ui-m81-widget-contracts-data-collections-and-ime-input.md). No native/C++/C ABI/NuGet/MCP-tool-count changes.

## Alternatives Considered

- **Composite prefabs only (no core `Toggle`/`Slider`/`Dropdown`/`InputField`/`Grid`):** Rejected — prevents unified schema validation, IME composition state, slider drag capture, and late-pass dropdown hit-testing across Editor, AI, and Runtime.
- **New MCP tools per widget:** Rejected — violates ADR 0285 closed 9-tool tier; schema-driven `ui.describe` + existing `insert`/`setProp`/`bind` ops cover all 13 widgets uniformly.

## Testing & Verification Plan

- **Unit tests (`Atlantis.Ui.Tests`):** New `UiM81WidgetsTests.cs` covering all 6 schemas, validation diagnostics, 1,000-item `List` & `Grid` filtering/selection by `ItemKey`, `Toggle`/`Slider`/`Dropdown` mouse+keyboard+touch interaction, `InputField` `readOnly`/`maxLength`/Chinese IME `Preedit`+`Commit` (1 commit = 1 change, no preedit submit), and `T01` byte-identical round-trip.
- **Editor & MCP tests (`Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests`):** Manual Editor creation, independent MCP creation, human handoff edit on `settings_inventory.ui.json`, Inspector `StringList` editing, and `ui.describe` 13-widget schema projection.
- **Runtime / Vulkan / Zero-Alloc (`Atlantis.Engine.Tests`):** Release `0 B/frame` steady-state verification with active `Grid` + form widgets, live Vulkan `live-ui-batches` (`VVL=0`), and full existing M1–M7.2 regression suite (`csharp: rules`, `ui-*`, `editor_app:*`, `mcp:*`, `--gate --applies`).

## Risks & Open Questions

- **Dropdown overlay clipping:** Mitigated by rendering open `Dropdown` popups in a dedicated late pass using root screen clip (with full `Window`/`Modal`/`Popup` z-layer manager deferred cleanly to M8.4).
- **Host OS IME forwarding:** M8.1 defines the engine-level `UiInputSnapshot` IME contract (`ImePreedit`/`ImeCommit`) tested deterministically; Win32/Android native WM_IME / InputConnection forwarding plugs directly into these fields when native text-input host wiring is added.

## Out of Scope / Future Work

M8.2 responsive multi-size layout, M8.3 visual component/controller editors, M8.4 modal/tooltip manager, M8.5 timeline transitions, M8.6 drag-and-drop/gamepad, and M9 full RPG Inventory sample.
