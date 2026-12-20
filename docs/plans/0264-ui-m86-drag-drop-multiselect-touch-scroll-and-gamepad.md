# Plan 0264: UI-M8.6 Drag-and-Drop, Multi-Select, Touch-Scroll Arbitration, Gamepad Navigation & Device Switching

- **Spec:** [Spec 0264](../specs/0264-ui-m86-drag-drop-multiselect-touch-scroll-and-gamepad.md)
- **Status:** Approved
- **Author:** AI Agent (directed by slmao)
- **Joint Human Review:** slmao, 2026-12-21 (approved Spec 0264, ADR 0301, and Plan 0264 for implementation, verification, and PR)

Authoring/lifecycle rules: [AGENTS.md](../../AGENTS.md#documentation-and-code-comments).

## Objective

Implement declarative drag-and-drop with strict anti-misdrop safety guards, business-key single/multi-select, axis-aware touch-scroll vs drag arbitration, 2D spatial + explicit-link gamepad navigation, and MouseKeyboard/Touch/Gamepad device switching + recording across Core, Engine, Authoring/MCP, and Editor on branch `feat/0264-ui-m86-drag-drop-multiselect-touch-scroll-and-gamepad` with zero C++/shader/C ABI/NuGet changes and closed 9-tool MCP tier preserved.

## Milestones / Task Breakdown

1. **Core Schema, Validation & Node Runtime State (`Atlantis.Ui.Core`):**
   - Extend `UiWidgetCatalog.cs` with `draggable`, `dragPayloadType`, `dropAcceptTypes`, `dragThreshold`, `dragPreviewNode`, `navUp`/`navDown`/`navLeft`/`navRight`, `selectionMode` (`List`/`Grid`), `touchScrollArbitration` (`ScrollView`/`List`/`Grid`), and events `dragStart`/`dragCancel`/`drop` (R1–R4).
   - Extend `UiDocumentValidator.cs` to validate drag/drop events, `dragPreviewNode` refs, and `nav*` target warnings (R1, R4).
   - Extend `UiRuntimeNode` in `UiLayoutEngine.cs` with multi-select keys, drag source/drop highlight flags, and transient drag-preview offset fields (R1, R2).
2. **Business-Key Multi-Select, Drag-Drop, Touch Arbitration & Gamepad Router (`Atlantis.Ui.Core`, `Atlantis.Engine`):**
   - Upgrade `UiVirtualGrid.cs` with `UiSelectionMode`, reused `SelectedItemKeys`, `Ctrl` toggle / `Shift` range / business-key reconciliation on `SetItems`, logical 2D grid navigation helper, and drag-cancellation callback when dragged business key disappears or changes (R1, R2, R4).
   - Upgrade `UiInputRouter.cs` with `UiInputDeviceKind`, `UiGamepadState`, additive `UiNavKeys`/`UiInputSnapshot` fields, unified `UiDragState` (mouse/touch/gamepad pick-and-drop + all anti-misdrop safety guards), sticky per-`TouchId` axis-aware scroll/tap/drag arbitrator, 2D spatial + explicit `nav*` directional focus solver, and `ActiveInputDevice`/`LastInputDeviceName` tracking (R1–R4).
   - Wire `UiInstance.cs` (`DragState`, `ActiveInputDevice`, `LastInputDeviceName`, `InputDeviceChanged`, `GetSelectedKeys`/`SetSelectedKeys`, breakpoint multi-select preservation, `dragPreviewNode` positioning, data-replacement drag cancellation) and `UiBatchBuilder.cs` (zero-alloc drop-target highlights & floating drag ghost) (R1–R4).
   - Extend `UiInputAdapter` in `src/csharp/Atlantis.Engine/UiRuntimeHost.cs` to pass `Ctrl`/`Shift`/`RightDown`, `deltaTimeSeconds`, and optional `UiGamepadState` at `0 B/frame` (R4).
3. **Authoring & Editor Shared Schema Surface (`Atlantis.Ui.Authoring`, `Atlantis.Editor.Model`, `Atlantis.Editor`):**
   - Extend `UiAuthoringServer.HandleDescribe` additively with `selectionModes`, `touchScrollArbitrationModes`, and `inputDevices` (closed 9-tool MCP tier unchanged) (R5).
   - Extend `UiEditorWorkspaceModel.cs` (`PreviewInputDevice` helper) and `UiInspectorPanel.cs` (`Interaction & Navigation` property grouping) so designers edit drag/drop, selection mode, touch arbitration, and `nav*` links directly in Inspector (R5).
4. **M8.6 Sample Fixture, 3-Way Parity Tests & Verification Gate:**
   - Add `Fixtures/m86_complex_input/` (`ui_catalog.json`, `complex_input_m86.ui.json`) and `UiM86ComplexInputTests.cs` (wired into `Program.cs` under `ui-m7-stability` and `ui-m86-complex-input`) (R1–R5).
   - Add Editor & MCP M8.6 tests (`UiEditorTests.cs`, `UiMcpTests.cs`) and Release `0 B` + live Vulkan drag/multi-select tests (`Atlantis.Engine.Tests`) (R5).
   - Run full CTest gate, Release `0 B`, live Vulkan `live-ui-batches` (`VVL=0`), Avalonia `--ui-smoke`, `--gate --applies`, and open PR.

## Files / Modules Touched (expected)

- **Core (`src/csharp/Atlantis.Ui.Core/`):**
  - `UiWidgetCatalog.cs`, `UiDocumentValidator.cs`
  - `Layout/UiLayoutEngine.cs`, `Layout/UiVirtualGrid.cs`
  - `Runtime/UiInputRouter.cs`, `Runtime/UiInstance.cs`, `Runtime/UiBatchBuilder.cs`
- **Engine (`src/csharp/Atlantis.Engine/`):**
  - `UiRuntimeHost.cs`
- **Authoring (`src/csharp/Atlantis.Ui.Authoring/`):**
  - `UiAuthoringServer.cs`
- **Editor (`src/editor_app/`):**
  - `Atlantis.Editor.Model/UiEditor/UiEditorWorkspaceModel.cs`
  - `Atlantis.Editor/UiEditor/UiInspectorPanel.cs`
- **Tests & Docs:**
  - `tests/csharp/Atlantis.Ui.Tests/UiM86ComplexInputTests.cs` (new), `Program.cs`, `Fixtures/m86_complex_input/*` (new)
  - `src/editor_app/tests/Atlantis.Editor.Tests/UiEditorTests.cs`
  - `src/mcp/tests/Atlantis.Mcp.Tests/UiMcpTests.cs`
  - `tests/csharp/Atlantis.Engine.Tests/Program.cs`
  - `docs/specs/0264-ui-m86-drag-drop-multiselect-touch-scroll-and-gamepad.md`, `docs/adr/0301-ui-m86-drag-drop-multiselect-touch-arbitration-and-gamepad-navigation.md`, `docs/plans/0264-ui-m86-drag-drop-multiselect-touch-scroll-and-gamepad.md`, `docs/specs/README.md`

## Sequencing & Dependencies

1. Schema, validator, and `UiRuntimeNode` state land first.
2. `UiVirtualGrid` multi-select/navigation, `UiInputRouter` drag/touch-arbitration/gamepad/device-switch, `UiInstance`, `UiBatchBuilder`, and `UiInputAdapter` land second.
3. Authoring `ui.describe` metadata and Editor Inspector/model hooks consume the finalized Core APIs.
4. Fixture set, unit/Editor/MCP tests, Release `0 B`, live Vulkan, and Avalonia smoke gates run last.

## Verification Checklist

- [x] Unit tests (`Atlantis.Ui.Tests`): valid drag-drop emits exactly 1 request; invalid target, cancel, mid-drag data replacement/removal, overlay transition, and window focus loss emit 0 drops; single/multi-select (`Ctrl`/`Shift`/gamepad) keeps business keys across 1,000 filtered items; touch-scroll vs tap vs drag arbitration & 2-finger isolation; 2D spatial + `nav*` gamepad navigation; identical equip transfer across MouseKeyboard/Touch/Gamepad recording `LastInputDeviceName`; `T01` round-trip (`csharp: ui-m7-stability` + standalone `ui-m86-complex-input` PASS).
- [x] Headless integration tests (`Atlantis.Editor.Tests`, `Atlantis.Mcp.Tests`): manual Editor authoring & runtime preview of M8.6 props/events, MCP `ui.describe` M8.6 schemas + closed 9-tool tier, AI editing drop/nav props + locked-slot refusal, human handoff on same slot, save/reopen parity (`editor_app: camera convention` PASS 43.06s; `mcp: ui authoring tools` PASS 2.35s).
- [x] Live Vulkan & Release zero-alloc (`Atlantis.Engine.Tests`): Release `0 B/frame` steady-state drag + `UiInputAdapter` + `BuildBatches` on `complex_input_m86.ui.json` (`Atlantis.Engine.Tests [ui-m7-runtime]: PASS` in Release), live Vulkan `live-ui-batches` (`VVL=0`, PASS 1.22s), plus Avalonia `--ui-smoke` (`exit=0`).
- [x] Rules & regressions: `csharp: rules`, `editor_app: package policy*`, `mcp: package policy*`, all `csharp: ui-*`, `editor_app:*` (`camera convention`, `headless smoke`, `integration on the default scene`), `mcp: ui` (24/24 CTests PASS), and `--gate --applies` (`{"applies":false,"matched":[]}`).

## Rollback Plan

Revert the PR commit(s); zero C++, shader, C ABI, or NuGet changes.

## Definition of Done

See [docs/process/definition-of-done.md](../process/definition-of-done.md). No deltas.
